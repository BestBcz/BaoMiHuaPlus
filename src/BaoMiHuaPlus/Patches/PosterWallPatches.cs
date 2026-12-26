using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BaoMiHuaPlus.Services;
using Filmly.Services;
using HarmonyLib;

namespace BaoMiHuaPlus.Patches;

public static class PosterWallPatches
{
    private static readonly Regex NetEaseSignedRegex = new(
        @"^(?<filename>[^?]+)\?key1=(?<key1>[a-fA-F0-9]{32})&key2=(?<key2>[a-fA-F0-9]+)",
        RegexOptions.Compiled);

    private static readonly Regex DoubanHostRegex = new(
        @"^img\d+\.doubanio\.com$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DoubanWebpRegex = new(
        @"\.webp(?=\?|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] DoubanMirrors = ["img2.doubanio.com", "img3.doubanio.com", "img1.doubanio.com", "img9.doubanio.com"];

    private static readonly object DownloadLock = new();
    private static CancellationTokenSource _directory = new();
    private static readonly Dictionary<string, InflightState> Inflight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, FailedPosterEntry> FailedEntries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long Size, DateTime Modified)> Verified = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> HostSemaphores = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, int> DoubanMirrorScore = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim GlobalDownloadGate = new(24, 24);
    private static readonly SemaphoreSlim ManualRetryGate = new(1, 1);

    private static readonly MethodInfo? M_IsStoreCodec = AccessTools.Method(typeof(ImageCacheService), "A", new[] { typeof(byte[]) });
    private static readonly MethodInfo? M_TranscodeStoreCodec = AccessTools.Method(typeof(ImageCacheService), "a", new[] { typeof(byte[]) });

    private static readonly HttpClient ProxyClient = CreatePosterHttpClient(useProxy: true);
    private static readonly HttpClient DirectClient = CreatePosterHttpClient(useProxy: false);

    private static volatile bool _wicWebpUnavailable;
    private static int _autoRetryScheduled;

    private static long _statCacheHits;
    private static long _statDownloaded;
    private static long _statFailed;
    private static long _statCorruptDeleted;
    private static long _statRetryRecovered;

    public static event Action? StatsChanged;

    private sealed class InflightState
    {
        public Task<bool> Completion = null!;
        public readonly List<Action<string>> OnSuccess = new();
        public readonly List<Action> OnFail = new();
    }

    private sealed class FailedPosterEntry
    {
        public required CancellationToken DirectoryToken { get; init; }
        public required string Url { get; init; }
        public required string CachePath { get; init; }
        public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }
        public string Host { get; init; } = string.Empty;
        public string LastReason { get; set; } = string.Empty;
        public int AutoRetryPasses { get; set; }
        public readonly List<Action<string>> SuccessCallbacks = new();
    }

    public static (long hits, long downloaded, long failed, long corruptDeleted) GetStats()
        => (Interlocked.Read(ref _statCacheHits),
            Interlocked.Read(ref _statDownloaded),
            FailedEntries.Count,
            Interlocked.Read(ref _statCorruptDeleted));

    public static (long hits, long downloaded, int pendingFailed, long totalFailedAttempts, long retryRecovered, long corruptDeleted) GetDetailedStats()
        => (Interlocked.Read(ref _statCacheHits),
            Interlocked.Read(ref _statDownloaded),
            FailedEntries.Count,
            Interlocked.Read(ref _statFailed),
            Interlocked.Read(ref _statRetryRecovered),
            Interlocked.Read(ref _statCorruptDeleted));

    public static int PendingFailedCount => FailedEntries.Count;

    public static string GetFailureBreakdownText()
    {
        var snapshot = FailedEntries.Values.ToArray();
        if (snapshot.Length == 0) return string.Empty;

        var grouped = snapshot
            .GroupBy(e => $"{e.Host}({e.LastReason})")
            .OrderByDescending(g => g.Count())
            .Take(3)
            .Select(g => $"{g.Key}×{g.Count()}");
        return string.Join("，", grouped);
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

        if (ModConfig.Current.FixPosterWall)
        {
            var token = _directory.Token;
            string root = CachePathPatches.GetCurrentImgCacheRoot();
            _ = Task.Run(async () =>
            {
                await Task.Delay(15000, token).ConfigureAwait(false);
                await ScrubAsync(root, true, token).ConfigureAwait(false);
            }, token);
        }
    }

    public static void ClearMemoryCache()
    {
        CancellationTokenSource previous;
        lock (DownloadLock)
        {
            previous = _directory;
            _directory = new();
            Inflight.Clear();
            FailedEntries.Clear();
            Verified.Clear();
        }
        previous.Cancel();
        NotifyStatsChanged();
    }

    public static Task<int> ScrubCorruptCacheFilesAsync(string root)
    {
        var token = _directory.Token;
        return Task.Run(() => ScrubAsync(root, false, token));
    }

    private static async Task<int> ScrubAsync(string root, bool idle, CancellationToken ct)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            int scanned = 0;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                if (idle && ++scanned % 16 == 0) await Task.Delay(100, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || (idle && !ModConfig.Current.FixPosterWall)) break;
                if (file.Name.Length < 64 || !file.Name.Take(64).All(Uri.IsHexDigit)) continue;
                if (file.Name.Length != 64)
                {
                    if (Regex.IsMatch(file.Name, @"^[0-9a-f]{64}\.tmp\.\d+\.\d+$") && DiskUsage.DeleteExpired(file)) removed++;
                    continue;
                }
                if (Inspect(file.FullName) != ImageState.Invalid) continue;
                lock (DownloadLock)
                {
                    if (ct.IsCancellationRequested || Inflight.ContainsKey(file.FullName)) continue;
                    if (DeleteCorrupt(file.FullName)) removed++;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ModLog.Error("Poster cache scan failed", ex); }
        if (removed > 0) NotifyStatsChanged();
        return removed;
    }

    public static async Task<(int Total, int Succeeded, int Remaining)> RetryAllFailedAsync(
        Action<int, int, int>? onProgress = null,
        CancellationToken ct = default)
    {
        var entries = FailedEntries.Values.ToList();
        if (entries.Count == 0)
        {
            onProgress?.Invoke(0, 0, 0);
            return (0, 0, 0);
        }

        await ManualRetryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            entries = FailedEntries.Values.ToList();
            int total = entries.Count;
            int done = 0;
            int succeeded = 0;

            ModLog.Info($"[PosterFix] Manual retry started for {total} failed poster(s)...");
            onProgress?.Invoke(0, total, 0);

            using var retryPool = new SemaphoreSlim(3, 3);
            var tasks = entries.Select(async entry =>
            {
                await retryPool.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (await RetryAsync(entry).WaitAsync(ct).ConfigureAwait(false))
                        Interlocked.Increment(ref succeeded);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    entry.LastReason = ShortExceptionTag(ex);
                }
                finally
                {
                    retryPool.Release();
                    int curDone = Interlocked.Increment(ref done);
                    onProgress?.Invoke(curDone, total, Volatile.Read(ref succeeded));
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            int remaining = FailedEntries.Count;
            ModLog.Info($"[PosterFix] Manual retry finished: total={total}, succeeded={succeeded}, remaining={remaining}" +
                        (remaining > 0 ? $" ({GetFailureBreakdownText()})" : ""));
            NotifyStatsChanged();
            return (total, succeeded, remaining);
        }
        finally
        {
            ManualRetryGate.Release();
        }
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
        if (!ModConfig.Current.FixPosterWall || !useCache)
        {
            return true;
        }

        try
        {
            __result = FixedGetImageFileAsync(url, extraHeaders, imageCacheType, onDownloadCompleted, onDownloadFailed);
            return false;
        }
        catch (Exception ex)
        {
            ModLog.Warn($"Poster hook skipped ({ex.GetType().Name})");
            return true;
        }
    }

    private static Task<string?> FixedGetImageFileAsync(
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        ImageCacheService.ImageCacheType cacheType,
        Action<string>? onDownloadCompleted,
        Action? onDownloadFailed)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.FromResult<string?>(null);
        var token = _directory.Token;
        string path = ComputeCachePath(url, cacheType);
        if (Verified.ContainsKey(path) && Inspect(path) == ImageState.Valid && !token.IsCancellationRequested)
        {
            Interlocked.Increment(ref _statCacheHits);
            return Task.FromResult<string?>(path);
        }
        var request = new FailedPosterEntry
        {
            Url = url, CachePath = path, ExtraHeaders = extraHeaders,
            DirectoryToken = token, Host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "unknown"
        };
        var task = JoinDownload(request, false, onDownloadCompleted, onDownloadFailed);
        // Official callback consumers expect null on a miss. Await-only consumers need the final path.
        return onDownloadCompleted == null ? WaitForPathAsync(task, path) : Task.FromResult<string?>(null);
    }

    private static async Task<string?> WaitForPathAsync(Task<bool> task, string path) =>
        await task.ConfigureAwait(false) ? path : null;

    private static Task<bool> RetryAsync(FailedPosterEntry entry) => JoinDownload(entry, true, null, null);

    private static Task<bool> JoinDownload(FailedPosterEntry request, bool retry,
        Action<string>? success, Action? failure)
    {
        lock (DownloadLock)
        {
            string path = request.CachePath;
            if (request.DirectoryToken != _directory.Token) return Task.FromResult(false);
            if (!Inflight.TryGetValue(path, out var state))
            {
                if (retry && (!FailedEntries.TryGetValue(path, out var current) || current != request))
                    return Task.FromResult(current == null);
                state = new InflightState();
                Inflight.Add(path, state);
                state.Completion = Task.Run(() => RunDownloadAsync(request, state, retry));
            }
            if (success != null) state.OnSuccess.Add(success);
            if (failure != null) state.OnFail.Add(failure);
            return state.Completion;
        }
    }

    private static async Task<bool> RunDownloadAsync(FailedPosterEntry request, InflightState state, bool retry)
    {
        string path = request.CachePath;
        var ct = request.DirectoryToken;
        bool ok = false;
        string reason = "文件暂不可用";
        try
        {
            ct.ThrowIfCancellationRequested();
            var status = Inspect(path);
            if (status == ImageState.Valid)
            {
                ok = true;
                Interlocked.Increment(ref _statCacheHits);
            }
            else if (status == ImageState.Missing || (status == ImageState.Invalid && DeleteCorrupt(path)))
            {
                (ok, reason) = await DownloadAndStoreAsync(request.Url, request.ExtraHeaders, path, retry, ct).ConfigureAwait(false);
                if (ok) Interlocked.Increment(ref _statDownloaded);
            }
        }
        catch (Exception ex) { reason = ShortExceptionTag(ex); }

        lock (DownloadLock)
        {
            if (ct != _directory.Token) return false;
            Inflight.Remove(path);
            FailedEntries.TryGetValue(path, out var previous);
            if (ok)
            {
                if (FailedEntries.TryRemove(path, out var recovered))
                {
                    Interlocked.Increment(ref _statRetryRecovered);
                    state.OnSuccess.AddRange(recovered.SuccessCallbacks);
                }
            }
            else
            {
                Interlocked.Increment(ref _statFailed);
                request.LastReason = reason;
                if (previous != null && previous != request)
                {
                    request.SuccessCallbacks.AddRange(previous.SuccessCallbacks);
                    request.AutoRetryPasses = previous.AutoRetryPasses;
                }
                request.SuccessCallbacks.AddRange(state.OnSuccess);
                if (request.SuccessCallbacks.Count > 32)
                    request.SuccessCallbacks.RemoveRange(0, request.SuccessCallbacks.Count - 32);
                FailedEntries[path] = request;
            }
        }

        if (!ok) ScheduleGentleAutoRetry();
        if (ok)
        {
            foreach (var cb in state.OnSuccess)
                if (!ct.IsCancellationRequested) try { cb(path); } catch { }
        }
        else
        {
            foreach (var cb in state.OnFail)
                if (!ct.IsCancellationRequested) try { cb(); } catch { }
        }
        NotifyStatsChanged();
        return ok;
    }

    private static void ScheduleGentleAutoRetry()
    {
        if (Interlocked.CompareExchange(ref _autoRetryScheduled, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                var pending = FailedEntries.Values.Where(e => e.AutoRetryPasses < 2).ToList();
                if (pending.Count == 0) return;

                ModLog.Info($"[PosterFix] Auto-retrying {pending.Count} failed poster(s) in background...");
                int recovered = 0;

                using var gate = new SemaphoreSlim(2, 2);
                var tasks = pending.Select(async entry =>
                {
                    entry.AutoRetryPasses++;
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (await RetryAsync(entry).ConfigureAwait(false))
                            Interlocked.Increment(ref recovered);
                    }
                    catch (Exception ex)
                    {
                        entry.LastReason = ShortExceptionTag(ex);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks).ConfigureAwait(false);
                if (recovered > 0)
                {
                    ModLog.Info($"[PosterFix] Background auto-retry recovered {recovered}/{pending.Count} poster(s), remaining failed={FailedEntries.Count}");
                }
                NotifyStatsChanged();
            }
            catch (Exception ex)
            {
                ModLog.Warn($"[PosterFix] Auto-retry error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _autoRetryScheduled, 0);
                // If some entries still have pass 1 remaining, schedule one more gentle pass
                if (FailedEntries.Values.Any(e => e.AutoRetryPasses < 2))
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                        if (FailedEntries.Values.Any(e => e.AutoRetryPasses < 2))
                            ScheduleGentleAutoRetry();
                    });
                }
            }
        });
    }

    private static async Task<(bool Ok, string Reason)> DownloadAndStoreAsync(
        string url,
        IReadOnlyDictionary<string, string>? extraHeaders,
        string cachePath,
        bool isRetry,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return (false, "URL无效");
        }

        bool isDouban = uri.Host.EndsWith("doubanio.com", StringComparison.OrdinalIgnoreCase);
        // Douban residential IPs trigger anti-crawl JS pages if hammered with too many parallel requests
        int perHostLimit = isDouban ? 3 : 6;
        string hostKey = isDouban ? "doubanio.com" : $"{uri.Scheme}://{uri.Authority}";
        var hostGate = HostSemaphores.GetOrAdd(hostKey, _ => new SemaphoreSlim(perHostLimit, perHostLimit));

        await hostGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await GlobalDownloadGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (bytes, reason) = await FetchAndTranscodeWithFallbacksAsync(uri, extraHeaders, isDouban, isRetry, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length < 32)
                {
                    return (false, reason);
                }

                string? dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string tmpPath = $"{cachePath}.tmp.{Environment.CurrentManagedThreadId}.{Environment.TickCount64}";
                try
                {
                    await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
                    lock (DownloadLock)
                    {
                        if (ct != _directory.Token) throw new OperationCanceledException();
                        File.Move(tmpPath, cachePath, overwrite: true);
                        Verified.TryRemove(cachePath, out _);
                    }
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }

                return (true, string.Empty);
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

    private static async Task<(byte[]? Bytes, string LastReason)> FetchAndTranscodeWithFallbacksAsync(
        Uri originalUri,
        IReadOnlyDictionary<string, string>? extraHeaders,
        bool isDouban,
        bool isRetry,
        CancellationToken ct)
    {
        var candidateUris = BuildCandidateUris(originalUri, isDouban);
        string lastReason = "下载失败";

        for (int i = 0; i < candidateUris.Count; i++)
        {
            var candidate = candidateUris[i];
            int attemptsPerUri = isDouban ? 1 : (isRetry ? 2 : 3);

            var (rawBytes, fetchReason, permanent404) = await FetchValidImageBytesAsync(candidate, extraHeaders, isDouban, attemptsPerUri, ct).ConfigureAwait(false);
            if (rawBytes == null || rawBytes.Length < 32)
            {
                lastReason = fetchReason;
                if (isDouban) AdjustDoubanScore(candidate.Host, -2);
                if (permanent404 && !isDouban) return (null, fetchReason);
                continue;
            }

            // Transcode WebP / AVIF / HEIC via BaoMiHua's WIC transcoder if needed
            var (finalBytes, transcodeFailed) = await TryTranscodeStoreCodecAsync(rawBytes, candidate).ConfigureAwait(false);
            if (finalBytes != null && finalBytes.Length >= 32)
            {
                if (isDouban) AdjustDoubanScore(candidate.Host, +2);
                return (finalBytes, string.Empty);
            }

            if (transcodeFailed)
            {
                lastReason = "WebP解码失败";
                _wicWebpUnavailable = true;
                ModLog.Warn($"[PosterFix] WIC WebP/store-codec unavailable on this PC; switching Douban .webp -> .jpg ({TruncateUrl(candidate.AbsoluteUri)})");
                // Continue loop to try .jpg fallback candidates!
            }
        }

        return (null, lastReason);
    }

    private static List<Uri> BuildCandidateUris(Uri originalUri, bool isDouban)
    {
        var list = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(Uri? u)
        {
            if (u != null && seen.Add(u.AbsoluteUri)) list.Add(u);
        }

        if (!isDouban)
        {
            Add(originalUri);
            return list;
        }

        // For Douban posters:
        // 1. If path ends with .webp and WIC WebP is known broken on this PC, prefer .jpg first!
        bool isWebp = DoubanWebpRegex.IsMatch(originalUri.AbsoluteUri);
        Uri? jpgOriginal = isWebp && Uri.TryCreate(DoubanWebpRegex.Replace(originalUri.AbsoluteUri, ".jpg"), UriKind.Absolute, out var ju) ? ju : null;

        // Build clean path without unnecessary query tokens (e.g. ?company_token=...) as secondary fallback
        Uri? cleanJpg = null;
        if (jpgOriginal != null && !string.IsNullOrEmpty(jpgOriginal.Query))
        {
            var ub = new UriBuilder(jpgOriginal) { Query = string.Empty };
            cleanJpg = ub.Uri;
        }
        else if (!isWebp && !string.IsNullOrEmpty(originalUri.Query))
        {
            var ub = new UriBuilder(originalUri) { Query = string.Empty };
            cleanJpg = ub.Uri;
        }

        // Order Douban mirrors dynamically by recent success score (prefer healthy img2/img3 over anti-bot img9)
        var orderedMirrors = DoubanMirrors
            .OrderByDescending(h => DoubanMirrorScore.GetValueOrDefault(h, h is "img2.doubanio.com" or "img3.doubanio.com" ? 1 : 0))
            .ToList();

        if (_wicWebpUnavailable && jpgOriginal != null)
        {
            Add(jpgOriginal);
        }
        else
        {
            Add(originalUri);
            if (jpgOriginal != null) Add(jpgOriginal);
        }

        // Add sibling Douban CDN mirrors (in JPEG form if webp, so even without Store WebP codec they always render!)
        if (DoubanHostRegex.IsMatch(originalUri.Host))
        {
            var templateUri = cleanJpg ?? jpgOriginal ?? originalUri;
            foreach (var mirrorHost in orderedMirrors)
            {
                if (mirrorHost.Equals(templateUri.Host, StringComparison.OrdinalIgnoreCase) && seen.Contains(templateUri.AbsoluteUri))
                    continue;
                var ub = new UriBuilder(templateUri) { Host = mirrorHost };
                Add(ub.Uri);
            }
        }
        else if (cleanJpg != null)
        {
            Add(cleanJpg);
        }

        return list;
    }

    private static void AdjustDoubanScore(string host, int delta)
    {
        DoubanMirrorScore.AddOrUpdate(host, delta, (_, cur) => Math.Clamp(cur + delta, -20, 20));
    }

    private static async Task<(byte[]? Bytes, bool TranscodeFailed)> TryTranscodeStoreCodecAsync(byte[] bytes, Uri uri)
    {
        bool needsTranscode = false;
        try
        {
            needsTranscode = M_IsStoreCodec?.Invoke(null, new object[] { bytes }) is bool b && b;
        }
        catch { }

        if (!needsTranscode || M_TranscodeStoreCodec == null)
        {
            return (bytes, false);
        }

        try
        {
            if (M_TranscodeStoreCodec.Invoke(null, new object[] { bytes }) is Task<byte[]?> transTask)
            {
                byte[]? transcoded = await transTask.ConfigureAwait(false);
                if (transcoded != null && transcoded.Length >= 32)
                {
                    return (transcoded, false);
                }
                ModLog.Warn($"[PosterFix] Store-codec transcode returned null for {TruncateUrl(uri.AbsoluteUri)}");
                return (null, true);
            }
        }
        catch (Exception ex)
        {
            ModLog.Warn($"[PosterFix] Store-codec transcode failed for {TruncateUrl(uri.AbsoluteUri)}: {ex.Message}");
            return (null, true);
        }

        return (bytes, false);
    }

    private static async Task<(byte[]? Bytes, string Reason, bool Permanent404)> FetchValidImageBytesAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? extraHeaders,
        bool isDouban,
        int maxAttempts,
        CancellationToken ct)
    {
        bool hasSystemProxy = HasActiveSystemProxy(uri);
        string lastReason = "请求失败";

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            // Strategy:
            // - If system proxy is active: try ProxyClient first, and on timeout/connect/TLS error immediately fall back to DirectClient!
            // - If no system proxy: use DirectClient (IPv4-first SocketsHttpHandler).
            var clientsToTry = hasSystemProxy
                ? (attempt == 1 ? new[] { (ProxyClient, "proxy"), (DirectClient, "direct") } : new[] { (DirectClient, "direct"), (ProxyClient, "proxy") })
                : new[] { (DirectClient, "direct") };

            foreach (var (client, mode) in clientsToTry)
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

                    if (isDouban && req.Headers.Referrer == null && !req.Headers.Contains("Referer"))
                    {
                        req.Headers.Referrer = new Uri("https://movie.douban.com/");
                    }

                    // Keep proxy probe shorter (8s) so dead/slow home proxy falls back to direct fast
                    int timeoutSec = mode == "proxy" && clientsToTry.Length > 1 ? 8 : 15;
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                    if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone)
                    {
                        ModLog.Warn($"[PosterFix] HTTP {(int)resp.StatusCode} ({mode}) for {TruncateUrl(uri.AbsoluteUri)}");
                        return (null, $"HTTP {(int)resp.StatusCode}", true);
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        lastReason = $"HTTP {(int)resp.StatusCode}";
                        ModLog.Warn($"[PosterFix] {lastReason} ({mode}, try {attempt}/{maxAttempts}) for {TruncateUrl(uri.AbsoluteUri)}");
                        continue;
                    }

                    var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                    if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                    {
                        lastReason = "返回HTML反爬页";
                        ModLog.Warn($"[PosterFix] Non-image Content-Type '{mediaType}' ({mode}) for {TruncateUrl(uri.AbsoluteUri)}");
                        return (null, lastReason, false);
                    }

                    byte[] data = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                    if (!HasValidImageMagic(data))
                    {
                        lastReason = "非图片数据";
                        ModLog.Warn($"[PosterFix] Invalid image magic ({data.Length}B, ct={mediaType}, {mode}) for {TruncateUrl(uri.AbsoluteUri)}");
                        return (null, lastReason, false);
                    }

                    return (data, string.Empty, false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    lastReason = "连接超时";
                    ModLog.Warn($"[PosterFix] Timeout ({mode}, try {attempt}/{maxAttempts}) for {TruncateUrl(uri.AbsoluteUri)}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastReason = ShortExceptionTag(ex);
                    ModLog.Warn($"[PosterFix] {ex.GetType().Name} ({mode}, try {attempt}/{maxAttempts}) for {TruncateUrl(uri.AbsoluteUri)}: {ex.Message}");
                }
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
            }
        }

        return (null, lastReason, false);
    }

    private static HttpClient CreatePosterHttpClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = useProxy,
            Proxy = useProxy ? HttpClient.DefaultProxy : null,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            MaxConnectionsPerServer = 8,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            },
            // IPv4-first connect callback for direct connections: avoids 15-20s IPv6 SYN blackholes on China home broadband
            ConnectCallback = useProxy ? null : ConnectIpv4PreferredAsync
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
            "image/jpeg,image/png,image/gif,image/bmp,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Dest", "image");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        return client;
    }

    private static async ValueTask<Stream> ConnectIpv4PreferredAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
        // Put IPv4 first, IPv6 as fallback
        var ordered = addresses
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        Exception? lastError = null;
        foreach (var ip in ordered)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                using var perIpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perIpCts.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(ip, ctx.DnsEndPoint.Port, perIpCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
                if (ct.IsCancellationRequested) throw;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static bool HasActiveSystemProxy(Uri uri)
    {
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(uri)) return false;
            var pUri = proxy.GetProxy(uri);
            return pUri != null && pUri != uri;
        }
        catch
        {
            return false;
        }
    }

    private static string ShortExceptionTag(Exception ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SocketException se)
            {
                return se.SocketErrorCode switch
                {
                    SocketError.HostNotFound => "DNS解析失败",
                    SocketError.ConnectionRefused => "连接被拒绝",
                    SocketError.ConnectionReset => "连接被重置",
                    SocketError.TimedOut => "连接超时",
                    _ => $"网络错误({se.SocketErrorCode})"
                };
            }
            if (cur is System.Security.Authentication.AuthenticationException) return "SSL握手失败";
        }
        if (ex is TaskCanceledException or OperationCanceledException) return "连接超时";
        return ex.GetType().Name;
    }

    private static void NotifyStatsChanged()
    {
        try { StatsChanged?.Invoke(); } catch { }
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

    private enum ImageState { Missing, Busy, Invalid, Valid }

    private static ImageState Inspect(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return ImageState.Missing;
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return ImageState.Busy;
            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (Verified.TryGetValue(path, out var previous) && previous == stamp) return ImageState.Valid;
            using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!CheckHeader(fs)) return ImageState.Invalid;
            Verified[path] = stamp;
            return ImageState.Valid;
        }
        catch (FileNotFoundException) { return ImageState.Missing; }
        catch { return ImageState.Busy; }
    }

    private static bool CheckHeader(FileStream fs)
    {
        if (fs.Length < 32) return false;
        byte[] head = new byte[16];
        fs.ReadExactly(head);
        return HasValidImageMagic(head);
    }

    private static bool DeleteCorrupt(string path)
    {
        try
        {
            // Recheck with an exclusive reader so an active writer never looks like a truncated image.
            using (var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                if (CheckHeader(fs)) return false;
                File.Delete(path);
            }
            Verified.TryRemove(path, out _);
            Interlocked.Increment(ref _statCorruptDeleted);
            return true;
        }
        catch { return false; }
    }

    private static bool HasValidImageMagic(byte[] data)
    {
        if (data == null || data.Length < 12) return false;
        // JPEG
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        // PNG
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return true;
        // GIF
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38) return true;
        // BMP
        if (data[0] == 0x42 && data[1] == 0x4D) return true;
        // WebP
        if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46
            && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50) return true;
        // ISOBMFF (AVIF / HEIC)
        if (data[4] == 0x66 && data[5] == 0x74 && data[6] == 0x79 && data[7] == 0x70) return true;
        // ICO
        if (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && data[3] == 0x00) return true;
        return false;
    }

    private static string TruncateUrl(string url)
    {
        int q = url.IndexOf('?');
        string clean = q > 0 ? url[..q] + "?..." : url;
        return clean.Length > 100 ? clean[..100] + "..." : clean;
    }
}
