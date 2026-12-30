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
        var ranked = SearchMatcher.Find(many, new("Title"), default);
        Check(!ranked.Partial && ranked.Items.Length == many.Length && ranked.Items[0].Title == "Title" &&
            ranked.Items.Any(x => x.Title == "Title 99"), "preserve every local hit before applying the selected sort");
        static SearchQuery Parsed(string input, int type = 0, string year = "")
        {
            var parsed = SearchSyntax.Parse(new(input, Type: type, Year: year), out var error);
            if (error.Length > 0) throw new InvalidOperationException(error);
            return parsed;
        }
        static bool Invalid(SearchQuery query)
        {
            var parsed = SearchSyntax.Parse(query, out var error);
            return error.Length > 0 && parsed.Text == "";
        }
        var structured = Parsed("星际 类型:电影 年份：2014 导演:诺兰 演员：安妮 收藏:是 科幻");
        Check(structured is { Text: "星际 科幻", Type: 2, Year: "2014", Actor: "安妮", Director: "诺兰",
                Favorite: true, LocalOnly: true } &&
            SearchMatcher.Find(catalog, structured, default).Items.Single().Entry?.Key == "2:1",
            "mixed full-width and ASCII terms intersect fields without sending operators as text");
        Check(SearchMatcher.Find(catalog, structured with { Actor = "诺兰" }, default).Items.Length == 0 &&
            SearchMatcher.Find(catalog, structured with { Director = "安妮" }, default).Items.Length == 0 &&
            SearchMatcher.Find(catalog, structured with { Favorite = false }, default).Items.Length == 0,
            "an independent actor, director or favorite mismatch excludes the title");
        var noText = Parsed("类型 ： 剧集 年份: 2015", 3, "2015");
        Check(noText is { Text: "", Type: 3, Year: "2015" } &&
            SearchMatcher.Find(catalog, noText, default).Items.Single().Entry?.Key == "3:1" &&
            Parsed("类型:文件 电影.mkv") is { Text: "电影.mkv", Type: 1, LocalOnly: false } &&
            Parsed("收藏:否").LocalOnly && SearchMatcher.Find(catalog, Parsed("收藏:否"), default).Items.Length == 2,
            "filter-only queries, consistent UI filters and negative favorites are respected");
        Check(Parsed("片名：副标题 file:part") == new SearchQuery("片名：副标题 file:part") &&
            Parsed("星际 类型:电影") == new SearchQuery("星际", Type: 2) &&
            Parsed("年份:2014 星际") == new SearchQuery("星际", Year: "2014"),
            "ordinary colon text survives while typed year and kind are removed from outbound terms");
        Check(Invalid(new("电影 类型:电影", Type: 3)) && Invalid(new("影片 年份:2014", Year: "2015")) &&
            Invalid(new("收藏:否", Favorite: true)) && Invalid(new("画质:4K", Quality: "720p")) &&
            Invalid(new("演员:安妮 演员:诺兰")) && Invalid(new("类型:文件 年份:2014")),
            "duplicate, incompatible and conflicting UI filters give an error and no outbound text");
        Check(new[] { "类型:纪录片", "年份:abc", "年份:0000", "演员:", "导演: 年份:2014", "导演:？",
            "收藏:也许", "画质:HDR", "导演:“姓名" }.All(s => Invalid(new(s))),
            "invalid operator values, missing names and unclosed quotes never become keywords");
        var quoted = Parsed("导演:“Christopher Nolan” 演员:" + "\"Anne Hathaway\"");
        var credits = catalog[0] with { Directors = ["Christopher Nolan"], Actors = ["Anne Hathaway"] };
        Check(SearchMatcher.Find([credits], quoted, default).Items.Length == 1 &&
            SearchMatcher.Find([credits with { Actors = ["Anne", "Hathaway"] }], quoted, default).Items.Length == 0,
            "quoted names with spaces must match a single actor or director");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            Check(SearchMatcher.Find(catalog, Parsed("导演:nuolan 演员:AN"), default).Items.Single().Id == "1",
                "independent cast and director conditions support full spelling and initials");
        var quality = Parsed("画质:4k");
        var unknown = catalog[0] with { Title = "4K", Entry = catalog[0].Entry! with
            { Analysis = new(1, 0, 0, 0, ["4K 3840×2160"]) } };
        var measured = catalog[1] with { Entry = catalog[1].Entry! with
            { Analysis = new(2, 1, 0, 0, [], ["1080p", "4K"]) } };
        var byQuality = SearchMatcher.Find([unknown, measured], quality, default);
        Check(quality is { LocalOnly: true, Quality: "4K", Text: "" } && byQuality.Partial &&
            byQuality.Items.Single().Entry?.Key == "3:1" &&
            SearchMatcher.Find([measured], Parsed("画质:1080P"), default).Items.Length == 1 &&
            SearchMatcher.Find([measured], Parsed("画质:720p"), default).Items.Length == 0,
            "quality filters require structured measurements, never titles or legacy display strings");
        var exactQuality = SearchMatcher.Find([unknown, measured with { Title = "Measured" }],
            quality with { Text = "Measured", Field = SearchField.Title }, default);
        Check(!exactQuality.Partial && exactQuality.Items.Length == 1,
            "unrelated legacy entries do not trigger a refresh warning for a measured title");
        bool cancelled = false;
        try { SearchMatcher.Find(catalog, new(""), new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancelled local search exits before matching");
    }
}
