using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void SearchMatcherTests()
    {
        // Isolated input records for ranking and scope checks. No account or library is opened.
        IndexedMedia[] fixture =
        [
            new() { MediaType = 2, TmdbId = "1", Title = "星际穿越", Year = "2014",
                Crew = [new() { Rule = 1, Name = "克里斯托弗·诺兰" }, new() { Rule = 2, Name = "安妮·海瑟薇" },
                    new() { Rule = 2, Name = " 安妮·海瑟薇 " }, null!] },
            new() { MediaType = 3, TmdbId = "1", Title = "星际穿越前缀测试", Year = "2015" },
            new() { MediaType = 2, TmdbId = "2", Title = "测试星际穿越", Year = "2016" },
            new() { MediaType = 2, TmdbId = "0", Title = "invalid" }
        ];
        var catalog = SearchMatcher.Build(fixture,
            new Dictionary<string, LibraryFavorite> { ["2:1"] = new("周末", ["Watch-List", "科幻"]) }, default);
        SearchHit[] Search(string text, SearchField field = SearchField.All, int type = 0, string year = "") =>
            SearchMatcher.Find(catalog, new(text, field, type, year), default).Items;
        Check(catalog.Length == 3 && catalog[0] is { Actors.Length: 1, Directors.Length: 1, Entry.Key: "2:1" } &&
            catalog[1].Favorite == null && catalog[1].Entry?.Key == "3:1",
            "search snapshot isolates media types, invalid ids and duplicate crew");
        Check(Search("星际穿越").Select(x => x.Entry!.Key).SequenceEqual(["2:1", "3:1", "2:2"]),
            "exact titles rank before prefixes and substrings");
        Check(Search("诺兰 2014 周末 科幻").Single().Entry?.Key == "2:1" &&
            Search("watchlist").Single().Match == "标签" && Search("诺兰 2015").Length == 0,
            "all search terms must match the same library item across independent fields");
        Check(Search("诺兰", SearchField.Actor).Length == 0 && Search("安妮", SearchField.Director).Length == 0 &&
            Search("诺兰", SearchField.Director).Single().Match == "导演" &&
            Search("安妮海瑟薇", SearchField.Actor).Single().Match == "演员" &&
            Search("科幻", SearchField.Title).Length == 0, "actor, director and title fields never leak across filters");
        Check(Search("星际", type: 3, year: "2015").Single().Type == 3 &&
            Search("", type: 1).Length == 0 && Search("星际", year: "2020").Length == 0,
            "search year and type filters constrain all matching paths");
        Check(Search("星级穿越").Single().Match == "近似片名" && Search("星际越穿").Single().Match == "近似片名" &&
            Search("星济穿月").Length == 0 && Search("2013").Length == 0 && Search("2017").Length == 0,
            "single-edit title fallback tolerates a typo but never guesses years");
        Check(Search("  ").Length == 3 && Search("...").Length == 0 &&
            !SearchMatcher.MatchesFile("title.mkv", "...") && !SearchMatcher.MatchesFile("title.mkv", ""),
            "empty local browsing is distinct from punctuation and an empty drive request");
        Check(SearchMatcher.MatchesFile("My.Movie-2023.MKV", "mymovie 2023 mkv") &&
            !SearchMatcher.MatchesFile("My.Movie-2023.MKV", "movie 2024"),
            "filename matching normalizes punctuation, casing and multiple terms");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            Check(Search("XJCY").Length == 3 && Search("xingjichuanyue", SearchField.Title).Length == 3 &&
                Search("nuolan", SearchField.Director).Single().Title == "星际穿越" &&
                Search("an ni", SearchField.Actor).Length == 1, "Windows ICU supplies title and crew Pinyin without a dictionary");
            var files = SearchMatcher.FilePredicate("xjcy 1080p");
            Check(files("星际穿越.1080p.mkv") && !files("星际穿越.720p.mkv") &&
                SearchMatcher.MatchesFile("星际穿越.mp4", "XingJiChuanYue"), "filename search supports initials and full Pinyin");
        }
        Check(Search("诺兰").Single().Match == "导演" && catalog[0].Match == "" &&
            fixture[0].Crew.Count == 4, "consecutive searches preserve source records");
        var many = Enumerable.Range(1, 301).Select(i => new SearchHit(SearchSource.Library, 2, "Title " + i))
            .Append(new(SearchSource.Library, 2, "Title")).ToArray();
        var limited = SearchMatcher.Find(many, new("Title"), default);
        Check(limited.Partial && limited.Items.Length == 300 && limited.Items[0].Title == "Title" &&
            limited.Status.Contains("302"), "rank every title before limiting a large result set");
        bool cancelled = false;
        try { SearchMatcher.Find(catalog, new(""), new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancelled local search exits before matching");
    }
}
