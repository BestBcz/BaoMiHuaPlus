using System.Reflection;
using BaoMiHuaPlus.Services;
using Filmly.Services;
using HarmonyLib;
using CacheType = Filmly.Services.ImageCacheService.ImageCacheType;

namespace BaoMiHuaPlus.Patches;

public static class CachePathPatches
{
    private static WeakReference<ImageCacheService>? _imageCacheSvcRef;
    private static readonly SemaphoreSlim ChangingDirectory = new(1, 1);
    private static long _imageGeneration;

    private static readonly Version? Host = typeof(ImageCacheService).Assembly.GetName().Version;

    // The 1.2.8 constructor builds each child from Ua. TraversalCacheDirItemsTask
    // explicitly assigns UR[cacheType] from these fields. Ui and Uj are now
    // constants and UE is a directory, so never mix layouts or use field order.
    private static FieldInfo? Field(string v126, string v128, Type? expected = null)
    {
        string? name = Host switch
        {
            { Major: 1, Minor: 2, Build: 6, Revision: 0 } => v126,
            { Major: 1, Minor: 2, Build: 8, Revision: 0 } => v128,
            _ => null
        };
        if (name == null) return null;
        var field = typeof(ImageCacheService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        return field?.FieldType == (expected ?? typeof(string)) ? field : null;
    }

    private static readonly FieldInfo? Root = Field("tS", "Ua");
    private static readonly FieldInfo? Directories = Field("Ui", "UR", typeof(Dictionary<CacheType, string>));
    private static readonly FieldInfo? Urls = Field("Uj", "US", typeof(Dictionary<string, string>));
    private static readonly FieldInfo? Failures = FailureField();
    private static readonly (CacheType Type, string Folder, FieldInfo? Field)[] Paths =
    [
        (CacheType.EmRecentImageCache, "Recent", Field("ts", "UB")),
        (CacheType.EmEmbyImageCache, "Emby", Field("tT", "Ub")),
        (CacheType.EmJellyfinImageCache, "Jellyfin", Field("tt", "UC")),
        (CacheType.EmFnosImageCache, "Fnos", Field("tU", "Uc")),
        (CacheType.EmFilmImageCache, "Film", Field("tu", "UD")),
        (CacheType.EmTVSeriesImageCache, "TVSeries", Field("tV", "Ud")),
        (CacheType.EmTVFilmCoverImageCache, "TVFilmCover", Field("tv", "UE")),
        (CacheType.EmActorHeadImageCache, "ActorHead", Field("tW", "Ue")),
        (CacheType.EmSeasonEpisodeImageCache, "SeasonEpisode", Field("tw", "UF")),
        (CacheType.EmOthersImageCache, "Others", Field("tX", "Uf"))
    ];

    private static FieldInfo? FailureField()
    {
        // The retry table is cleared alongside the URL cache by ClearCacheAsync.
        // Its private value type is not part of the plugin's compile-time API.
        var host = typeof(ImageCacheService);
        string name = Host == new Version(1, 2, 8, 0) ? "Um" : "UE";
        var field = host.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (field == null || !typeof(System.Collections.IDictionary).IsAssignableFrom(field.FieldType)) return null;
        if (Host == new Version(1, 2, 8, 0))
        {
            var entry = host.GetNestedType("B", BindingFlags.NonPublic);
            if (entry == null || field.FieldType != typeof(System.Collections.Concurrent.ConcurrentDictionary<,>)
                .MakeGenericType(typeof(string), entry)) return null;
        }
        return field;
    }

    public static void Install(Harmony harmony)
    {
        var ctor = AccessTools.Constructor(typeof(ImageCacheService), Type.EmptyTypes);
        bool fieldsOk = Root != null && Directories != null && Urls != null && Failures != null &&
            Paths.All(p => p.Field != null) && Enum.GetValues<CacheType>().SequenceEqual(Paths.Select(p => p.Type));
        if (ctor == null || !fieldsOk)
        {
            PatchHealthTracker.Record("cache_path", "缓存目录重定向", false, $"ctor={ctor != null}, fields={fieldsOk}");
            return;
        }
        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(CachePathPatches), nameof(OnImageCacheServiceCtor)));
        PatchHealthTracker.Record("cache_path", "缓存目录重定向", true);
    }

    private static void OnImageCacheServiceCtor(ImageCacheService __instance)
    {
        _imageCacheSvcRef = new WeakReference<ImageCacheService>(__instance);
        _ = ApplyImageCacheDirectory(__instance, null, verifyPlayback: true);
    }

    private static string DefaultImageRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BaoMiHua", "ImgCache");

    public static string GetCurrentImgCacheRoot() => ModConfig.GetEffectiveImgCacheDir() ?? DefaultImageRoot();

    private static void CheckDirectory(string directory)
    {
        // CreateDirectory alone also succeeds on an existing, read-only folder.
        static void CheckWrite(string path)
        {
            Directory.CreateDirectory(path);
            using var probe = File.OpenHandle(Path.Combine(path, $".bmh-check-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
        }
        if (directory.Length > 0)
        {
            if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException();
            CheckWrite(Path.Combine(directory, "PlaybackTemp"));
        }
        var root = directory.Length == 0 ? DefaultImageRoot() : Path.Combine(directory, "ImgCache");
        foreach (var path in Paths) CheckWrite(Path.Combine(root, path.Folder));
    }

    private static bool PlaybackDirectoryApplied() =>
        ModConfig.GetEffectivePlaybackTempDir() is not { } target ||
        (string.Equals(target, Environment.GetEnvironmentVariable("TEMP"), StringComparison.OrdinalIgnoreCase) &&
         string.Equals(target, Environment.GetEnvironmentVariable("TMP"), StringComparison.OrdinalIgnoreCase));

    private static string Failure(string message, Exception? ex = null)
    {
        PatchHealthTracker.Record("cache_path", "缓存目录重定向", false,
            ex == null ? message : $"{message} ({ex.GetType().Name})");
        return message;
    }

    public static void ApplyAllCachePaths(bool rescanImgCache = true) =>
        _ = ChangeDirectoryAsync(ModConfig.Current.CacheDirectory, () => true, rescanImgCache);

    internal static async Task<string?> ChangeDirectoryAsync(string directory, Func<bool> save, bool rescan = true)
    {
        // Do not let another settings page switch the host's dictionaries while
        // the previous traversal is still populating them.
        if (!ChangingDirectory.Wait(0)) return "缓存目录正在切换，请稍后重试。";
        try
        {
            directory = directory.Trim();
            try { await Task.Run(() => CheckDirectory(directory)); }
            catch (Exception ex) { return Failure("无法写入播放或海报缓存目录，设置未更改。", ex); }

            var cfg = ModConfig.Current;
            var previous = cfg.CacheDirectory;
            cfg.CacheDirectory = directory;
            bool saved = false;
            try { saved = save(); }
            finally { if (!saved) cfg.CacheDirectory = previous; }
            if (!saved) return "未能保存设置，缓存目录保持不变。";
            ModConfig.ApplyTempRedirect();
            if (!PlaybackDirectoryApplied())
            {
                cfg.CacheDirectory = previous;
                ModConfig.ApplyTempRedirect();
                return Failure(save() && PlaybackDirectoryApplied()
                    ? "播放缓存切换失败，已恢复原设置。"
                    : "播放缓存切换失败，未能完整恢复原设置，请重新选择目录。");
            }
            PosterWallPatches.ClearMemoryCache();
            if (_imageCacheSvcRef == null || !_imageCacheSvcRef.TryGetTarget(out var svc))
                return Failure("设置已保存，海报缓存服务尚未就绪，请重启客户端后检查。");
            return await ApplyImageCacheDirectory(svc, rescan ? () => Task.Run(() => svc.TraversalCacheDirItemsTask()) : null);
        }
        catch (Exception ex) { return Failure("缓存目录未能完全生效，请重新选择或恢复默认。", ex); }
        finally { ChangingDirectory.Release(); }
    }

    internal static async Task<string?> ApplyImageCacheDirectory(ImageCacheService svc, Func<Task>? rescan,
        bool verifyPlayback = false)
    {
        long generation = Interlocked.Increment(ref _imageGeneration);
        bool applied = false;
        try
        {
            if (Directories?.GetValue(svc) is not Dictionary<CacheType, string> dirMap ||
                Urls?.GetValue(svc) is not Dictionary<string, string> urlMap ||
                Failures?.GetValue(svc) is not System.Collections.IDictionary failMap)
                throw new InvalidOperationException("Image cache tables unavailable");
            var root = GetCurrentImgCacheRoot();
            var targets = Paths.Select(p => (p.Type, Field: p.Field!, Path: Path.Combine(root, p.Folder))).ToArray();
            foreach (var target in targets) Directory.CreateDirectory(target.Path);
            Root!.SetValue(svc, root);
            foreach (var target in targets)
            {
                target.Field.SetValue(svc, target.Path);
                dirMap[target.Type] = target.Path;
            }

            applied = true;
            if (rescan != null)
            {
                lock (urlMap) urlMap.Clear();
                failMap.Clear();
                await rescan();
            }
            if (generation != Interlocked.Read(ref _imageGeneration)) return null;
            if (verifyPlayback && !PlaybackDirectoryApplied())
                return Failure("海报目录已应用，但播放缓存目录未生效，请检查写入权限。");
            PatchHealthTracker.Record("cache_path", "缓存目录重定向", true);
            return null;
        }
        catch (Exception ex)
        {
            if (generation != Interlocked.Read(ref _imageGeneration)) return null;
            return Failure(applied ? "目录已切换，但海报缓存重扫失败，请重新选择目录重试。"
                : "海报缓存目录未生效，请检查目录权限或恢复默认。", ex);
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "未知";
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }
}
