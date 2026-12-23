using System.Reflection;
using BaoMiHuaPlus.Services;
using Filmly.Services;
using HarmonyLib;

namespace BaoMiHuaPlus.Patches;

public static class CachePathPatches
{
    private static WeakReference<ImageCacheService>? _imageCacheSvcRef;

    private static readonly FieldInfo? F_Root = AccessTools.Field(typeof(ImageCacheService), "tS");
    private static readonly FieldInfo? F_Recent = AccessTools.Field(typeof(ImageCacheService), "ts");
    private static readonly FieldInfo? F_Emby = AccessTools.Field(typeof(ImageCacheService), "tT");
    private static readonly FieldInfo? F_Jellyfin = AccessTools.Field(typeof(ImageCacheService), "tt");
    private static readonly FieldInfo? F_Fnos = AccessTools.Field(typeof(ImageCacheService), "tU");
    private static readonly FieldInfo? F_Film = AccessTools.Field(typeof(ImageCacheService), "tu");
    private static readonly FieldInfo? F_TVSeries = AccessTools.Field(typeof(ImageCacheService), "tV");
    private static readonly FieldInfo? F_TVFilmCover = AccessTools.Field(typeof(ImageCacheService), "tv");
    private static readonly FieldInfo? F_ActorHead = AccessTools.Field(typeof(ImageCacheService), "tW");
    private static readonly FieldInfo? F_SeasonEp = AccessTools.Field(typeof(ImageCacheService), "tw");
    private static readonly FieldInfo? F_Others = AccessTools.Field(typeof(ImageCacheService), "tX");
    private static readonly FieldInfo? F_DirMap = AccessTools.Field(typeof(ImageCacheService), "Ui");
    private static readonly FieldInfo? F_UrlMap = AccessTools.Field(typeof(ImageCacheService), "Uj");
    private static readonly FieldInfo? F_FailMap = AccessTools.Field(typeof(ImageCacheService), "UE");

    public static void Install(Harmony harmony)
    {
        var ctor = AccessTools.Constructor(typeof(ImageCacheService), Type.EmptyTypes);
        bool fieldsOk = F_Root != null && F_DirMap != null;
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
        ApplyImageCacheDirectory(__instance, rescan: false);
    }

    public static string GetCurrentImgCacheRoot()
    {
        var custom = ModConfig.GetEffectiveImgCacheDir();
        if (!string.IsNullOrEmpty(custom)) return custom;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BaoMiHua", "ImgCache");
    }

    public static void ApplyAllCachePaths(bool rescanImgCache = true)
    {
        ModConfig.ApplyTempRedirect();
        PosterWallPatches.ClearMemoryCache();
        if (_imageCacheSvcRef != null && _imageCacheSvcRef.TryGetTarget(out var svc))
        {
            ApplyImageCacheDirectory(svc, rescan: rescanImgCache);
        }
    }

    private static void ApplyImageCacheDirectory(ImageCacheService svc, bool rescan)
    {
        try
        {
            string root = GetCurrentImgCacheRoot();
            string dRecent = Path.Combine(root, "Recent");
            string dEmby = Path.Combine(root, "Emby");
            string dJellyfin = Path.Combine(root, "Jellyfin");
            string dFnos = Path.Combine(root, "Fnos");
            string dFilm = Path.Combine(root, "Film");
            string dTVSeries = Path.Combine(root, "TVSeries");
            string dTVFilmCover = Path.Combine(root, "TVFilmCover");
            string dActorHead = Path.Combine(root, "ActorHead");
            string dSeasonEp = Path.Combine(root, "SeasonEpisode");
            string dOthers = Path.Combine(root, "Others");

            foreach (var d in new[] { root, dRecent, dEmby, dJellyfin, dFnos, dFilm, dTVSeries, dTVFilmCover, dActorHead, dSeasonEp, dOthers })
            {
                Directory.CreateDirectory(d);
            }

            F_Root?.SetValue(svc, root);
            F_Recent?.SetValue(svc, dRecent);
            F_Emby?.SetValue(svc, dEmby);
            F_Jellyfin?.SetValue(svc, dJellyfin);
            F_Fnos?.SetValue(svc, dFnos);
            F_Film?.SetValue(svc, dFilm);
            F_TVSeries?.SetValue(svc, dTVSeries);
            F_TVFilmCover?.SetValue(svc, dTVFilmCover);
            F_ActorHead?.SetValue(svc, dActorHead);
            F_SeasonEp?.SetValue(svc, dSeasonEp);
            F_Others?.SetValue(svc, dOthers);

            if (F_DirMap?.GetValue(svc) is Dictionary<ImageCacheService.ImageCacheType, string> dirMap)
            {
                dirMap[ImageCacheService.ImageCacheType.EmRecentImageCache] = dRecent;
                dirMap[ImageCacheService.ImageCacheType.EmEmbyImageCache] = dEmby;
                dirMap[ImageCacheService.ImageCacheType.EmJellyfinImageCache] = dJellyfin;
                dirMap[ImageCacheService.ImageCacheType.EmFnosImageCache] = dFnos;
                dirMap[ImageCacheService.ImageCacheType.EmFilmImageCache] = dFilm;
                dirMap[ImageCacheService.ImageCacheType.EmTVSeriesImageCache] = dTVSeries;
                dirMap[ImageCacheService.ImageCacheType.EmTVFilmCoverImageCache] = dTVFilmCover;
                dirMap[ImageCacheService.ImageCacheType.EmActorHeadImageCache] = dActorHead;
                dirMap[ImageCacheService.ImageCacheType.EmSeasonEpisodeImageCache] = dSeasonEp;
                dirMap[ImageCacheService.ImageCacheType.EmOthersImageCache] = dOthers;
            }

            if (rescan)
            {
                if (F_UrlMap?.GetValue(svc) is Dictionary<string, string> urlMap)
                {
                    lock (urlMap) urlMap.Clear();
                }
                if (F_FailMap?.GetValue(svc) is System.Collections.IDictionary failMap)
                {
                    failMap.Clear();
                }
                _ = Task.Run(() => svc.TraversalCacheDirItemsTask());
            }

            ModLog.Info($"ImageCacheService directory set to: {root} (rescan={rescan})");
        }
        catch (Exception ex)
        {
            ModLog.Error("ApplyImageCacheDirectory failed", ex);
        }
    }

    public static long GetDirectorySizeBytes(string? dir, string searchPattern = "*")
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, searchPattern, SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    public static long GetFreeSpaceBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return -1;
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
