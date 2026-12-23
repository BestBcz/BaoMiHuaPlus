using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Services;
using HarmonyLib;

namespace BaoMiHuaPlus.Patches;

public static class PosterWallPatches
{
    private static readonly Regex NetEaseSignedRegex = new(
        @"^(?<filename>[^?]+)\?key1=(?<key1>[a-fA-F0-9]{32})&key2=(?<key2>[a-fA-F0-9]+)",
        RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, string> MemoryUrlToPath = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, InflightState> Inflight = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> HostSemaphores = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim GlobalDownloadGate = new(32, 32);

    private static readonly FieldInfo? F_LazyHttp = AccessTools.Field(typeof(ImageCacheService), "UH");
    private static readonly MethodInfo? M_IsStoreCodec = AccessTools.Method(typeof(ImageCacheService), "A", new[] { typeof(byte[]) });
    private static readonly MethodInfo? M_TranscodeStoreCodec = AccessTools.Method(typeof(ImageCacheService), "a", new[] { typeof(byte[]) });

    private static long _statCacheHits;
    private static long _statDownloaded;
    private static long _statFailed;
    private static long _statCorruptDeleted;

    public static (long hits, long downloaded, long failed, long corruptDeleted) GetStats()
        => (Interlocked.Read(ref _statCacheHits),
            Interlocked.Read(ref _statDownloaded),
            Interlocked.Read(ref _statFailed),
            Interlocked.Read(ref _statCorruptDeleted));

    private sealed class InflightState
    {
        public readonly object Gate = new();
        public readonly List<Action<string>> OnSuccess = new();
        public readonly List<Action> OnFail = new();
    }

    public static void Install(Harmony harmony)
    {
        var getImageFile = AccessTools.Method(typeof(ImageCacheService), nameof(ImageCacheService.GetImageFileAsync));
        if (getImageFile == null)
        {
            PatchHealthTracker.Record("poster_wall", "海报墙修复", false, "GetImageFileAsync not found");
            return;
        }

        harmony.Patch(getImageFile, prefix: new HarmonyMethod(typeof(PosterWallPatches), nameof(PrefixGetImageFileAsync)));
        PatchHealthTracker.Record("poster_wall", "海报墙修复", true);

        // Scrub any pre-existing 0-byte or HTML-corrupted cache files in background
        if (ModConfig.Current.FixPosterWall)
        {
            _ = Task.Run(() => ScrubCorruptCacheFiles(CachePathPatches.GetCurrentImgCacheRoot()));
        }
    }

    public static void ClearMemoryCache()
    {
        MemoryUrlToPath.Clear();
    }

    public static int ScrubCorruptCacheFiles(string rootDir)
    {
        int removed = 0;
        try
        {
            if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir)) return 0;
            foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (file.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(file);
                        removed++;
                        continue;
                    }
                    if (!IsValidCachedImageFile(file))
                    {
                        File.Delete(file);
                        removed++;
                        Interlocked.Increment(ref _statCorruptDeleted);
                    }
                }
                catch { }
            }
            if (removed > 0)
            {
                MemoryUrlToPath.Clear();
                ModLog.Info($"PosterWallPatches: scrubbed {removed} corrupt/temp image cache file(s) in {rootDir}");
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("ScrubCorruptCacheFiles failed", ex);
        }
        return removed;
    }

    private static bool PrefixGetImageFileAsync(
        ImageCacheService __instance,
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        ImageCacheService.ImageCacheType imageCacheType,
        bool useCache,
        bool needDebug,
        Action<string>? onDownloadCompleted,
        Action? onDownloadFailed,
        ref Task<string?> __result)
    {
        if (!ModConfig.Current.FixPosterWall)
        {
            return true; // fall back to original implementation
        }

        __result = FixedGetImageFileAsync(__instance, url, extraHeaders, imageCacheType, useCache, onDownloadCompleted, onDownloadFailed);
        return false;
    }

    private static Task<string?> FixedGetImageFileAsync(
        ImageCacheService svc,
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        ImageCacheService.ImageCacheType cacheType,
        bool useCache,
        Action<string>? onDownloadCompleted,
        Action? onDownloadFailed)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult<string?>(null);
        }

        string cachePath = ComputeCachePath(url, cacheType);

        if (useCache)
        {
            if (MemoryUrlToPath.TryGetValue(url, out string? memPath))
            {
                if (File.Exists(memPath))
                {
                    Interlocked.Increment(ref _statCacheHits);
                    return Task.FromResult<string?>(memPath);
                }
                MemoryUrlToPath.TryRemove(url, out _);
            }

            if (File.Exists(cachePath))
            {
                if (IsValidCachedImageFile(cachePath))
                {
                    MemoryUrlToPath[url] = cachePath;
                    Interlocked.Increment(ref _statCacheHits);
                    return Task.FromResult<string?>(cachePath);
                }
                else
                {
                    // Corrupt file (0 bytes or HTML error response) -> delete and re-download
                    try { File.Delete(cachePath); Interlocked.Increment(ref _statCorruptDeleted); } catch { }
                    ModLog.Warn($"[PosterFix] Deleted corrupt cached image and re-downloading: {TruncateUrl(url)}");
                }
            }
        }

        bool isOwner = false;
        var state = Inflight.GetOrAdd(url, _ =>
        {
            isOwner = true;
            return new InflightState();
        });

        lock (state.Gate)
        {
            if (onDownloadCompleted != null) state.OnSuccess.Add(onDownloadCompleted);
            if (onDownloadFailed != null) state.OnFail.Add(onDownloadFailed);
        }

        if (!isOwner)
        {
            return Task.FromResult<string?>(null);
        }

        _ = Task.Run(async () =>
        {
            bool ok = false;
            try
            {
                ok = await DownloadAndStoreAsync(svc, url, extraHeaders, cachePath, useCache).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ModLog.Warn($"[PosterFix] Unhandled download error for {TruncateUrl(url)}: {ex.GetType().Name}: {ex.Message}");
                ok = false;
            }

            Inflight.TryRemove(url, out _);

            List<Action<string>> successCallbacks;
            List<Action> failCallbacks;
            lock (state.Gate)
            {
                successCallbacks = new List<Action<string>>(state.OnSuccess);
                failCallbacks = new List<Action>(state.OnFail);
            }

            if (ok)
            {
                Interlocked.Increment(ref _statDownloaded);
                foreach (var cb in successCallbacks)
                {
                    try { cb(cachePath); }
                    catch (Exception ex)
                    {
                        ModLog.Warn($"[PosterFix] onDownloadCompleted callback error: {ex.Message}");
                    }
                }
            }
            else
            {
                Interlocked.Increment(ref _statFailed);
                foreach (var cb in failCallbacks)
                {
                    try { cb(); }
                    catch { }
                }
            }
        });

        return Task.FromResult<string?>(null);
    }

    private static async Task<bool> DownloadAndStoreAsync(
        ImageCacheService svc,
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        string cachePath,
        bool useCache)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        string hostKey = $"{uri.Scheme}://{uri.Authority}";
        var hostGate = HostSemaphores.GetOrAdd(hostKey, _ => new SemaphoreSlim(10, 10));

        await hostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await GlobalDownloadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                byte[]? bytes = await FetchValidImageBytesAsync(svc, uri, extraHeaders).ConfigureAwait(false);
                if (bytes == null || bytes.Length < 32)
                {
                    return false;
                }

                // Transcode WebP / AVIF / HEIC via BaoMiHua's own WIC transcoder if needed
                bool needsTranscode = false;
                try
                {
                    needsTranscode = M_IsStoreCodec?.Invoke(null, new object[] { bytes }) is bool b && b;
                }
                catch { }

                if (needsTranscode && M_TranscodeStoreCodec != null)
                {
                    try
                    {
                        if (M_TranscodeStoreCodec.Invoke(null, new object[] { bytes }) is Task<byte[]?> transTask)
                        {
                            byte[]? transcoded = await transTask.ConfigureAwait(false);
                            if (transcoded != null && transcoded.Length >= 32)
                            {
                                bytes = transcoded;
                            }
                            else
                            {
                                ModLog.Warn($"[PosterFix] Store-codec transcode returned null for {TruncateUrl(url)}");
                                return false;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ModLog.Warn($"[PosterFix] Store-codec transcode failed for {TruncateUrl(url)}: {ex.Message}");
                        return false;
                    }
                }

                if (!useCache) return false;

                string? dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string tmpPath = $"{cachePath}.tmp.{Environment.CurrentManagedThreadId}.{Environment.TickCount64}";
                try
                {
                    await File.WriteAllBytesAsync(tmpPath, bytes).ConfigureAwait(false);
                    File.Move(tmpPath, cachePath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }

                MemoryUrlToPath[url] = cachePath;
                return true;
            }
            finally
            {
                GlobalDownloadGate.Release();
            }
        }
        finally
        {
            hostGate.Release();
        }
    }

    private static async Task<byte[]?> FetchValidImageBytesAsync(
        ImageCacheService svc,
        Uri uri,
        IReadOnlyDictionary<string, string>? extraHeaders)
    {
        HttpClient client = GetSharedHttpClient();
        bool isDouban = uri.Host.EndsWith("doubanio.com", StringComparison.OrdinalIgnoreCase);

        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (extraHeaders != null)
                {
                    foreach (var kv in extraHeaders)
                    {
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                // Standard hotlink Referer header for Douban poster CDN (all img1/img2/img3/img9 subdomains)
                if (isDouban && req.Headers.Referrer == null && !req.Headers.Contains("Referer"))
                {
                    req.Headers.Referrer = new Uri("https://movie.douban.com/");
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
                {
                    ModLog.Warn($"[PosterFix] HTTP {(int)resp.StatusCode} (permanent) for {TruncateUrl(uri.AbsoluteUri)}");
                    return null;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    ModLog.Warn($"[PosterFix] HTTP {(int)resp.StatusCode} attempt {attempt}/{maxAttempts} for {TruncateUrl(uri.AbsoluteUri)}");
                    if (attempt < maxAttempts)
                    {
                        await Task.Delay(500 * attempt).ConfigureAwait(false);
                        continue;
                    }
                    return null;
                }

                var ct = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (ct.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                {
                    ModLog.Warn($"[PosterFix] Non-image Content-Type '{ct}' for {TruncateUrl(uri.AbsoluteUri)} (skipping cache write)");
                    return null;
                }

                byte[] data = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                if (!HasValidImageMagic(data))
                {
                    ModLog.Warn($"[PosterFix] Invalid image magic ({data.Length}B, ct={ct}) for {TruncateUrl(uri.AbsoluteUri)}");
                    return null;
                }

                return data;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                ModLog.Warn($"[PosterFix] Attempt {attempt}/{maxAttempts} error for {TruncateUrl(uri.AbsoluteUri)}: {ex.GetType().Name}: {ex.Message}");
                await Task.Delay(600 * attempt).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ModLog.Warn($"[PosterFix] Failed after {maxAttempts} attempts for {TruncateUrl(uri.AbsoluteUri)}: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        return null;
    }

    private static HttpClient? _fallbackHttpClient;

    private static HttpClient GetSharedHttpClient()
    {
        try
        {
            if (F_LazyHttp?.GetValue(null) is Lazy<FilmlyHttpClient> lazy)
            {
                return lazy.Value;
            }
        }
        catch { }

        if (_fallbackHttpClient == null)
        {
            var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
                "image/png,image/jpeg,image/gif,image/bmp,image/svg+xml;q=0.9,*/*;q=0.8");
            _fallbackHttpClient = c;
        }
        return _fallbackHttpClient;
    }

    private static string ComputeCachePath(string url, ImageCacheService.ImageCacheType cacheType)
    {
        string keySource = url;
        if (url.IndexOf("image.filmly.netease.com", StringComparison.OrdinalIgnoreCase) > 0)
        {
            var m = NetEaseSignedRegex.Match(url);
            if (m.Success)
            {
                keySource = Path.GetFileName(m.Groups["filename"].Value);
            }
        }

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(keySource));
        string hashHex = Convert.ToHexString(hashBytes).ToLowerInvariant();

        string subFolder = cacheType switch
        {
            ImageCacheService.ImageCacheType.EmRecentImageCache => "Recent",
            ImageCacheService.ImageCacheType.EmEmbyImageCache => "Emby",
            ImageCacheService.ImageCacheType.EmJellyfinImageCache => "Jellyfin",
            ImageCacheService.ImageCacheType.EmFnosImageCache => "Fnos",
            ImageCacheService.ImageCacheType.EmFilmImageCache => "Film",
            ImageCacheService.ImageCacheType.EmTVSeriesImageCache => "TVSeries",
            ImageCacheService.ImageCacheType.EmTVFilmCoverImageCache => "TVFilmCover",
            ImageCacheService.ImageCacheType.EmActorHeadImageCache => "ActorHead",
            ImageCacheService.ImageCacheType.EmSeasonEpisodeImageCache => "SeasonEpisode",
            _ => "Others"
        };

        return Path.Combine(CachePathPatches.GetCurrentImgCacheRoot(), subFolder, hashHex);
    }

    private static bool IsValidCachedImageFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < 32) return false;
            byte[] head = new byte[16];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int n = fs.Read(head, 0, head.Length);
            if (n < 12) return false;
            return HasValidImageMagic(head);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasValidImageMagic(byte[] data)
    {
        if (data == null || data.Length < 12) return false;
        // JPEG: FF D8 FF
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return true;
        // GIF: GIF8
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38) return true;
        // BMP: BM
        if (data[0] == 0x42 && data[1] == 0x4D) return true;
        // WebP: RIFF....WEBP
        if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46
            && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50) return true;
        // ISOBMFF (AVIF / HEIC / HEIF / JXL): ....ftyp
        if (data[4] == 0x66 && data[5] == 0x74 && data[6] == 0x79 && data[7] == 0x70) return true;
        // ICO: 00 00 01 00
        if (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && data[3] == 0x00) return true;
        // Reject HTML / XML / JSON / plain text
        return false;
    }

    private static string TruncateUrl(string url)
    {
        int q = url.IndexOf('?');
        string clean = q > 0 ? url[..q] + "?..." : url;
        return clean.Length > 100 ? clean[..100] + "..." : clean;
    }
}
