using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Video = Filmly.Helpers.NtHelperRecord.Search_Video_RES.SearchVideoInfo;

internal static partial class Program
{
    private static void LibrarySearchTests()
    {
        Check(ModMetadata.IsVersionSupported("1.2.8.0") && !ModMetadata.IsVersionSupported("1.2.6"),
            "only target the forced 1.2.8 client");
        var history = new SearchPreferences(true);
        for (int i = 0; i < 10; i++) history = history.Record("Film" + i);
        history = history.Record(" film6 ").Record("  ").Record("x\ty").Record(new string('x', 121));
        Check(history.Recent is ["film6", "Film9", "Film8", "Film7", "Film5", "Film4", "Film3", "Film2"],
            "recent titles are unique, bounded and validated");
        string path = Path.Combine(AppContext.BaseDirectory, $"search-{Guid.NewGuid():N}.json");
        try
        {
            var cfg = ModConfig.Load(path);
            Check(!cfg.Search.Remember && cfg.Search.Record("off").Normalize().Recent!.Length == 0 &&
                cfg.TrySaveSearch(history) && ModConfig.Load(path).Search.Recent!.Length == 8,
                "search history defaults off and round trips only after opt-in");
            Check(cfg.TrySaveSearch(history with { Remember = false }) && ModConfig.Load(path).Search.Recent!.Length == 0,
                "disabling history clears persisted terms");
        }
        finally { File.Delete(path); }

        var known = new IndexedMedia { MediaType = 2, Title = "测试电影", Year = "2019", TmdbId = "43",
            Crew = [new() { Rule = 1, Name = "测试导演" }],
            Analysis = new(1, 0, 0, 0, [], ["1080p"], StorageKind.Local) };
        var favorites = new Dictionary<string, LibraryFavorite> { ["2:43"] = new("电影", []) };
        var snapshot = SearchMatcher.Build([known], favorites, default);
        Video movie = new() { media_type = 2, id = "43", name = "测试电影", release_year = "2019-11-02",
            vote = "8.6", file = new() { resolution_width = 3840, resolution_height = 1600,
                drive_path_info = new() { drive_type = "baidudrive", file_path = "/private/name.mkv" } } };
        Video show = new() { media_type = 3, id = "43", name = "测试剧集", vote = "9.4" };
        var merged = LibrarySearch.Merge(snapshot, [movie, show, movie], favorites, default);
        Check(merged.Length == 2 && merged[0] is { Year: "2019", Directors.Length: 1, Favorite: not null } &&
            merged[1].Favorite == null && LibrarySearch.StorageLabel(merged[0].Storage) == "本地 / 网盘",
            "merge by type and id, keeping credits, source evidence and year from a full release date");
        Check(merged[1].Storage == StorageKind.Unknown && LibrarySearch.StorageLabel(merged[1].Storage) == "媒体库" &&
            LibrarySearch.StorageOf("mystery") == StorageKind.Unknown && LibrarySearch.StorageOf("smb") == StorageKind.Network,
            "unknown location is never inferred from the local index or a filesystem path");
        Check(LibrarySearch.Quality(merged[0], "") == "4K" && LibrarySearch.Quality(merged[0], "1080p") == "1080p" &&
            known.Analysis!.Qualities is ["1080p"], "a filter shows the matching version, leaving the index intact");
        Check(SearchMatcher.Find(merged, new("测试", Type: 2, Year: "2019", Quality: "4K"), default).Items.Length == 1 &&
            SearchMatcher.Find(merged, new("原片名"), default, "原片名").Items.Length == 2 &&
            SearchMatcher.Find(merged, new("新片名"), default, "原片名").Items.Length == 0 &&
            SearchMatcher.Find(merged, new("原片名", SearchField.Title), default, "原片名").Items.Length == 0,
            "native alternate-title matches respect explicit field and quality filters");
        Check(LibrarySearch.Sort(merged, SearchSort.Rating)[0].Type == 3 &&
            LibrarySearch.Sort(merged.Reverse().ToArray(), SearchSort.FavoriteFirst)[0].Type == 2 &&
            LibrarySearch.Sort(merged, SearchSort.Oldest)[0].Year == "2019" &&
            LibrarySearch.Rating(merged[0] with { Vote = "NaN" }) == 0, "rating, favorite and missing-year order");
        Check(LibrarySearch.CanQuery(new("星际")) && !LibrarySearch.CanQuery(new("星际", Actor: "张")) &&
            !LibrarySearch.CanQuery(new("", Quality: "4K")) && !LibrarySearch.CanQuery(new("张", SearchField.Actor)),
            "local search criteria are not sent to the client");
        var partial = new IndexedMedia();
        partial.SetAnalysis(new(1, 0, 0, 0, [], ["4K"], StorageKind.Cloud), true, known);
        Check(partial.Analysis?.Qualities is ["1080p", "4K"] &&
            partial.Analysis.Storage == (StorageKind.Cloud | StorageKind.Local), "partial scan retains newly verified versions");
        var analysis = LibraryAnalysis.ForMovie(new() { files = [movie.file!] });
        Check(analysis.Storage == StorageKind.Cloud && !System.Text.Json.JsonSerializer.Serialize(analysis).Contains("/private/"),
            "store a source category without any path");
    }
}
