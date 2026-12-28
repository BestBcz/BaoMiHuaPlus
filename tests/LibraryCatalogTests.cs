using System.Text.Json;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;

internal static partial class Program
{
    private static async Task LibraryCatalogTests()
    {
        // Isolated files, deterministic DTO boundaries, no signed-in or online sources.
        string path = Path.Combine(AppContext.BaseDirectory, "library-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"SmartSkip":{"Enabled":true},"FixPosterWall":false}""");
        var cfg = ModConfig.Load(path);
        Check(cfg.PosterWall is { Columns: 0, PosterWidth: 0, Gap: -1 } && cfg.SmartSkip.Enabled &&
            !cfg.FixPosterWall && cfg.LibraryFavorites.Count == 0, "upgrade preserves prior playback and poster repair settings");
        cfg.PosterWall = new() { Columns = 6, PosterWidth = 180, Gap = 12, ShowProgress = false };
        var favorite = LibraryFavorite.Parse("  周末 ", " 记录,记录，旅行、Lab,lab");
        Check(favorite.Folder == "周末" && favorite.Tags.SequenceEqual(["记录", "旅行", "Lab"]) &&
            cfg.TrySetFavorite("2:1", favorite), "local collections trim and deduplicate tags");
        cfg = ModConfig.Load(path);
        Check(cfg.PosterWall is { Columns: 6, PosterWidth: 180, Gap: 12, ShowProgress: false } &&
            cfg.Favorite("2:1")?.Tags.SequenceEqual(favorite.Tags) == true && cfg.Favorite("3:1") == null,
            "movie and series identities remain distinct across restarts");
        Check(!cfg.TrySetFavorite("2:0", favorite) && !cfg.TrySetFavorite("2:../", favorite) &&
            !cfg.TrySetFavorite("2:1", new("a", [new string('a', 25)])) &&
            !cfg.TrySetFavorite("2:1", new("", Enumerable.Repeat("x", 13).ToArray())),
            "invalid media identifiers and overlong tags cannot replace saved favorites");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!cfg.TrySetFavorite("2:1", null) && !cfg.TrySetFavorite("3:1", favorite) &&
                cfg.Favorite("2:1") != null && cfg.Favorite("3:1") == null,
                "failed favorites writes restore both removal and insertion");
        }
        Check(cfg.TrySetFavorite("2:1", null) && ModConfig.Load(path).LibraryFavorites.Count == 0,
            "remove a collection entry without touching media");
        File.WriteAllText(path, """{"PosterWall":{"Columns":13,"PosterWidth":99,"Gap":-2},"LibraryFavorites":{"2:0":null,"3:2":{"Folder":"x","Tags":null}}}""");
        cfg = ModConfig.Load(path);
        Check(cfg.PosterWall is { Columns: 0, PosterWidth: 0, Gap: -1 } && cfg.LibraryFavorites.Count == 0,
            "bad layout dimensions and malformed favorites use safe defaults");

        var entry = new LibraryEntry(2, "1", "Test", "2000", "", "", new(2, 1, 1, 0, []), 0, false);
        bool Matches(LibraryFilter filter, string search = "", string? folder = null, string? tag = null) =>
            LibraryCatalog.Matches(entry, favorite, filter, search, folder, tag);
        Check(Matches(LibraryFilter.Favorites, "teST", "周末", "lab") && Matches(LibraryFilter.Movies, "记录") &&
            !Matches(LibraryFilter.Series) && !Matches(LibraryFilter.Favorites, "", "其它") &&
            !LibraryCatalog.Matches(entry, null, LibraryFilter.Favorites, ""), "collection search combines filters");
        Check(Matches(LibraryFilter.Versions) && Matches(LibraryFilter.Duplicates) &&
            !Matches(LibraryFilter.Gaps) && !Matches(LibraryFilter.Unchecked) &&
            LibraryCatalog.Matches(entry with { Analysis = null }, null, LibraryFilter.Unchecked, ""),
            "report filters distinguish missing data from findings");
        var store = new IndexedMedia { TmdbId = "1", Analysis = entry.Analysis, CheckedAt = 10, Partial = true };
        var loaded = JsonSerializer.Deserialize<IndexedMedia>(JsonSerializer.Serialize(store));
        Check(loaded is { CheckedAt: 10, Partial: true, Analysis.DuplicateGroups: 1 } &&
            JsonSerializer.Deserialize<IndexedMedia>("{}")!.Analysis == null, "analysis round trip and legacy actor index");
        var full = new IndexedMedia { Analysis = entry.Analysis, CheckedAt = 42 };
        var firstOpen = new IndexedMedia();
        var secondOpen = new IndexedMedia();
        firstOpen.SetAnalysis(new(1, 0, 0, 0, []), true, full);
        secondOpen.SetAnalysis(new(0, 0, 0, 0, []), false, firstOpen);
        Check(secondOpen is { CheckedAt: 42, Analysis.FileCount: 2, Partial: false },
            "repeated incomplete detail views do not replace a complete library scan");

        static Series.Seasons Season(int n) => new()
        {
            index = n, season_episodes = 3, versions = [new() { matched_episode_count = 2,
                episodes = [new() { index = 1, files = [new() { id = $"{n}-1" }] },
                            new() { index = 3, files = [new() { id = $"{n}-3" }] }] }]
        };
        var data = new Series.Data { tmdb_id = "1", seasons = [Season(1), new() { index = 2 }],
            season_index_list = [0, 1, 2, 2, 3] };
        Check(LibraryCatalog.PendingSeasons(data).SequenceEqual([2, 3]),
            "only distinct known positive seasons without episode lists need a lookup");
        var incomplete = Season(4);
        incomplete.versions[0].episodes[1].files = [];
        Check(LibraryCatalog.PendingSeasons(new Series.Data { seasons = [incomplete] }).SequenceEqual([4]),
            "the episode array length alone does not establish complete file coverage");
        var queries = new List<int>();
        var result = await LibraryCatalog.InspectSeriesAsync(data, (id, season) =>
        {
            queries.Add(season);
            return Task.FromResult<Series?>(new() { data = new() { tmdb_id = id, seasons = [Season(season)] } });
        }, default);
        Check(!result.Partial && queries.SequenceEqual([2, 3]) && result.Analysis is { FileCount: 6, MissingCount: 3 } &&
            data.seasons.Count == 2 && data.seasons[1].versions is not { Count: > 0 },
            "lazy season lookup merges by index without modifying host objects");
        var failed = await LibraryCatalog.InspectSeriesAsync(data, (_, number) => number == 2
            ? Task.FromResult<Series?>(new() { data = new() { tmdb_id = "2", seasons = [Season(2)] } })
            : Task.FromException<Series?>(new IOException()), default);
        Check(failed.Partial && failed.Analysis is { FileCount: 2, MissingCount: 1 },
            "failed lookups and mismatched titles never imply a missing season");
        var split = Season(2);
        split.versions[0].episodes[1].index = 2;
        var merged = await LibraryCatalog.InspectSeriesAsync(
            new Series.Data { tmdb_id = "1", season_index_list = [2] },
            (_, _) => Task.FromResult<Series?>(new() { data = new() { seasons = [Season(2), split] } }), default);
        Check(!merged.Partial && merged.Analysis.MissingCount == 0,
            "alternate copies of a season can fill each other's internal gaps");
        bool cancelled = false;
        try
        {
            await LibraryCatalog.InspectSeriesAsync(data, (_, _) => throw new InvalidOperationException(),
                new CancellationToken(true));
        }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancelled catalog scan avoids starting a new season request");
    }
}
