using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;

internal static partial class Program
{
    private static void LibraryAnalysisTests()
    {
        // Boundary fixtures in client DTOs. These are not a user's library.
        const string token = "0123456789abcdef0123456789abcdef";
        static MediaFile FileInfoForTest(string id, string evidence = "", ulong size = 1024) => new()
        {
            id = id, size = size, resolution_width = 1920, resolution_height = 1080,
            drive_path_info = new() { md5 = evidence, file_path = "private-path", drive_user_id = "private-user" }
        };
        static LibraryAnalysis Movie(params MediaFile[] files) =>
            LibraryAnalysis.ForMovie(new NtHelperRecord.Movies_Detail_RES.Data { files = files });
        static Series.Episodes Episode(int index, params MediaFile[] files) => new() { index = index, files = files };
        static Series.Versions Version(params Series.Episodes[] episodes) =>
            new() { episodes = episodes, matched_episode_count = episodes.Length };
        static Series.Seasons Season(int index, int count, params Series.Versions[] versions) =>
            new() { index = index, season_episodes = count, versions = versions };
        static LibraryAnalysis Analyze(params Series.Seasons[] seasons) =>
            LibraryAnalysis.ForSeries(new Series.Data { seasons = seasons });

        var first = FileInfoForTest("private-id-a", token);
        var second = FileInfoForTest("private-id-b", token.ToUpperInvariant());
        var third = FileInfoForTest("private-id-c");
        var movie = Movie(first, first, second, third, null!);
        Check(movie is { FileCount: 3, VersionGroups: 1, DuplicateGroups: 1, MissingCount: 0 } &&
              movie.Lines[0].Contains("疑似重复"), "movie groups distinct files and reports equal size plus matching metadata");
        Check(movie.Lines.All(line => !line.Contains("private-") && !line.Contains(token, StringComparison.OrdinalIgnoreCase)),
            "analysis excludes provider identifiers, paths and fingerprints");
        var uhd = FileInfoForTest("ultra");
        uhd.resolution_width = 3840;
        uhd.resolution_height = 1600;
        var measured = Movie(first, second, uhd, FileInfoForTest(""));
        Check(measured.Qualities is { Length: 2 } labels && labels.Contains("1080p") && labels.Contains("4K") &&
            Movie(FileInfoForTest(""), new() { id = "no-resolution" }).Qualities is { Length: 0 },
            "movie quality labels are distinct and require both file identity and measured pixel dimensions");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<LibraryAnalysis>(
            """{"FileCount":1,"Lines":["1920×1080"]}""");
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<LibraryAnalysis>(
            System.Text.Json.JsonSerializer.Serialize(measured));
        Check(legacy is { FileCount: 1, Qualities: null } && roundTrip?.Qualities?.Contains("4K") == true,
            "new measured qualities survive JSON reload while an older index remains readable and unclassified");
        Check(Movie(first, first, FileInfoForTest("", token)) is { FileCount: 1, VersionGroups: 0, DuplicateGroups: 0 },
            "repeated or unidentified file references do not inflate versions");
        Check(Movie(first, third, FileInfoForTest("x", token, 512), FileInfoForTest("y", "na"),
                FileInfoForTest("z", "na")).DuplicateGroups == 0 &&
              Movie(FileInfoForTest("x", token, 0), FileInfoForTest("y", token, 0)).DuplicateGroups == 0,
            "size alone, invalid evidence or a missing size cannot establish a duplicate candidate");

        var e1 = Episode(1, first);
        var e3 = Episode(3, third);
        var split = Analyze(Season(1, 5, Version(e1, e3), Version(Episode(2, second))));
        Check(split is { FileCount: 3, VersionGroups: 0, DuplicateGroups: 0, MissingCount: 0 },
            "combine versions for coverage without comparing different episodes as duplicates");
        var gap = Analyze(Season(1, 5, Version(e1, e3), Version(Episode(1, first, second))));
        Check(gap is { FileCount: 3, VersionGroups: 1, DuplicateGroups: 1, MissingCount: 1 } &&
              gap.Lines.Any(line => line.Contains("第 2 集未见文件")),
            "deduplicate episode versions and report only an internal gap");
        Check(Analyze(Season(1, 10, Version(Episode(3, first), Episode(7, third)))).MissingCount == 3 &&
              Analyze(Season(1, 5, Version(e1)), Season(2, 5, Version(e3))).MissingCount == 0,
            "ignore unobserved season edges and never bridge seasons");
        var conflict = Season(1, 5, Version(e1, e3));
        conflict.total_episodes = 6;
        var partial = Version(e1, e3);
        partial.matched_episode_count = 3;
        Check(Analyze(conflict).MissingCount == 0 && Analyze(Season(0, 5, Version(e1, e3))).MissingCount == 0 &&
              Analyze(Season(1, 0, Version(e1, e3))).MissingCount == 0 &&
              Analyze(Season(1, 5, partial)).MissingCount == 0 &&
              Analyze(Season(1, 2, Version(e1, e3))).MissingCount == 0 &&
              Analyze(Season(1, 5, Version(e1, e3), new Series.Versions())).MissingCount == 0,
            "specials, inconsistent totals, partial versions and missing metadata suppress gap warnings");
        var many = Enumerable.Range(1, 30).Select(i => Episode(i, FileInfoForTest(i.ToString()))).ToList();
        var lateQuality = Analyze(Season(1, 31, Version([.. many, Episode(31, uhd)])));
        Check(lateQuality.Lines.Length == 20 && lateQuality.Qualities?.Contains("4K") == true &&
            !lateQuality.Lines.Any(line => line.Contains("3840")),
            "episode quality index covers files beyond the visible summary limit");
        many.Add(Episode(32, first, second));
        var large = Analyze(Season(1, 32, Version(many.ToArray())));
        Check(large.FileCount == 32 && large.Lines.Length == 20 && large.Lines[^1].Contains("未展示") &&
              large.Lines.Take(2).Any(line => line.Contains("疑似重复")) &&
              large.Lines.Take(2).Any(line => line.Contains("疑似缺集")) && large.Lines.All(line => line.Length <= 120),
            "large reports preserve totals and prioritize issues within a bounded summary");
        Check(Analyze(null!, new Series.Seasons()).FileCount == 0 &&
              LibraryAnalysis.ForMovie(new NtHelperRecord.Movies_Detail_RES.Data()).Lines.Length == 0,
            "empty detail responses do not fabricate files");
    }
}
