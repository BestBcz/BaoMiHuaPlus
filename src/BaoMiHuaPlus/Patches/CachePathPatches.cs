using System.Reflection;
using BaoMiHuaPlus.Services;
using Filmly.Services;
using HarmonyLib;

namespace BaoMiHuaPlus.Patches;

public static class CachePathPatches
{
    private static WeakReference<ImageCacheService>? _imageCacheSvcRef;

    private static readonly FieldInfo? F_Root = AccessTools.DeclaredField(typeof(ImageCacheService), "Ua");
    private static readonly FieldInfo? F_Recent = AccessTools.DeclaredField(typeof(ImageCacheService), "UB");
    private static readonly FieldInfo? F_Emby = AccessTools.DeclaredField(typeof(ImageCacheService), "Ub");
    private static readonly FieldInfo? F_Jellyfin = AccessTools.DeclaredField(typeof(ImageCacheService), "UC");
    private static readonly FieldInfo? F_Fnos = AccessTools.DeclaredField(typeof(ImageCacheService), "Uc");
    private static readonly FieldInfo? F_Film = AccessTools.DeclaredField(typeof(ImageCacheService), "UD");
    private static readonly FieldInfo? F_TVSeries = AccessTools.DeclaredField(typeof(ImageCacheService), "Ud");
    private static readonly FieldInfo? F_TVFilmCover = AccessTools.DeclaredField(typeof(ImageCacheService), "UE");
    private static readonly FieldInfo? F_ActorHead = AccessTools.DeclaredField(typeof(ImageCacheService), "Ue");
    private static readonly FieldInfo? F_SeasonEp = AccessTools.DeclaredField(typeof(ImageCacheService), "UF");
    private static readonly FieldInfo? F_Others = AccessTools.DeclaredField(typeof(ImageCacheService), "Uf");
    private static readonly FieldInfo? F_DirMap = AccessTools.DeclaredField(typeof(ImageCacheService), "UR");
    private static readonly FieldInfo? F_UrlMap = AccessTools.DeclaredField(typeof(ImageCacheService), "US");
    private static readonly FieldInfo? F_FailMap = AccessTools.DeclaredField(typeof(ImageCacheService), "Um");

    public static void Install(Harmony harmony)
    {
        var ctor = AccessTools.Constructor(typeof(ImageCacheService), Type.EmptyTypes);
        bool fieldsOk = typeof(ImageCacheService).Assembly.GetName().Version == new Version(1, 2, 8, 0) &&
            new[] { F_Root, F_Recent, F_Emby, F_Jellyfin, F_Fnos, F_Film, F_TVSeries, F_TVFilmCover, F_ActorHead,
                F_SeasonEp, F_Others }.All(f => f is { IsStatic: false } && f.FieldType == typeof(string)) &&
            F_DirMap?.FieldType == typeof(Dictionary<ImageCacheService.ImageCacheType, string>) &&
            F_UrlMap?.FieldType == typeof(Dictionary<string, string>) && F_FailMap != null &&
            typeof(System.Collections.IDictionary).IsAssignableFrom(F_FailMap.FieldType);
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
