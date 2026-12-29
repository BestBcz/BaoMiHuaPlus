using System.Reflection;
using System.Runtime.CompilerServices;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Views;
using HarmonyLib;
using Album = Filmly.Helpers.NtHelperRecord.Albums_RES;

namespace BaoMiHuaPlus.Patches;

// The 1.2.6 album pages create a new, empty Base_File_Info for every item.
// Associate the response with that specific image, without rewriting the
// playback object or sharing data across different copies of a title.
internal static class PosterAlbumPatches
{
    private static readonly ConditionalWeakTable<ImageFileInfo, PosterData> Sources = new();

    internal static void Install(Harmony harmony)
    {
        foreach (var type in new[] { typeof(FilmPage), typeof(TVSeriesPage), typeof(TVShowPage),
                     typeof(DocumentaryPage), typeof(MusicPage) })
        {
            PatchGroup.Install(harmony, typeof(PosterAlbumPatches), "poster_album_" + type.Name,
                "海报列表数据 " + type.Name, group =>
                {
                    var add = type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                        .Single(m => m.ReturnType == typeof(void) &&
                            m.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(Album));
                    group.Add(add, prefix: nameof(BeforeAdd), postfix: nameof(AfterAdd));
                });
        }
    }

    private static IList<ImageFileInfo> Images(object page) => page switch
    {
        FilmPage p => p.Images,
        TVSeriesPage p => p.Images,
        TVShowPage p => p.Images,
        DocumentaryPage p => p.Images,
        MusicPage p => p.Images,
        _ => throw new ArgumentException(nameof(page))
    };

    private static void BeforeAdd(object __instance, out int __state) => __state = Images(__instance).Count;

    private static void AfterAdd(object __instance, Album? __0, int __state)
    {
        try
        {
            if (__0?.data?.list is not { } entries) return;
            var images = Images(__instance);
            int index = __state;
            foreach (var entry in entries)
            {
                if (entry?.type is not (2 or 3)) continue;
                if (index >= images.Count) break;
                var image = images[index++];
                if (image is not FilmImageFileInfo || (image is TVSeriesImageFileInfo) != (entry.type == 3) ||
                    entry.tmdb_id != image.ImageTmdbId || entry.title != image.ImageName) continue;
                Sources.AddOrUpdate(image, PosterData.FromAlbum(entry));
            }
        }
        catch (Exception ex) { ModLog.Warn($"Poster album data unavailable ({ex.GetType().Name})"); }
    }

    internal static PosterData? Get(ImageFileInfo item) =>
        Sources.TryGetValue(item, out var data) ? data : null;
}
