using BaoMiHuaPlus.Services;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;
using Movie = Filmly.Helpers.NtHelperRecord.Movies_Detail_RES;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;
using VideoPage = Filmly.Helpers.NtHelperRecord.Search_Video_RES;

internal static partial class Program
{
    private static async Task DriveSearchTests()
    {
        // Deterministic host DTOs and disposable test folders only. No live
        // client queries, credentials or user media are needed by this suite.
        static VideoPage.SearchVideoInfo FileRow(string path, int type = 1, int source = 0, ulong size = 12) =>
            new()
            {
                media_type = type, source = source, name = "Fixture.mp4",
                file = new() { size = size, drive_path_info = new() { file_path = path } }
            };
        static Task<VideoPage?> Page(int count, params VideoPage.SearchVideoInfo[] items) =>
            Task.FromResult<VideoPage?>(new() { data = new() { total_count = count, list = items.ToList() } });

        int requests = 0;
        Task<VideoPage?> Read(string text, int page, int size, int[] types)
        {
            requests++;
            if (text != "Fixture" || size != 30 || page != 1)
                throw new InvalidOperationException("Unexpected drive request");
            if (types is [1]) return Page(5, FileRow("/A/Fixture.MKV"), FileRow("/A/Fixture.MKV"),
                FileRow(""), FileRow("/Fixture.txt"), FileRow("https://example.invalid/Fixture.mp4"));
            if (types is [2, 3]) return Page(4, FileRow("/Fixture/unrelated.mp4", 2), FileRow("/Fixture.mp4", 2, 1),
                FileRow(@"B\Fixture.MKV", 3, size: ulong.MaxValue), FileRow("/C/Fixture.mp4", 2, size: 0));
            return Task.FromResult<VideoPage?>(new() { code = 10002 });
        }
        var query = new SearchQuery(" Fixture ");
        var batch = await DriveSearch.FindAsync("", query, default, Read);
        Check(requests == 2 && batch.Partial && batch.Items.Length == 3 &&
            batch.Items.All(row => row is { Source: SearchSource.Drive, Type: 1, Id: "", Entry: null }) &&
            batch.Items[0] is { Title: "Fixture.MKV", FilePath: "/A/Fixture.MKV", Bytes: 12 } &&
            batch.Items[1].Bytes == null && batch.Items[2].Bytes == null,
            "drive pages accept only returned video filenames from the user source without guessing file sizes");
        const string encodedPath = "/Folder/%E6%B5%8B%E8%AF%95%20A.mkv";
        var decoded = await DriveSearch.FindAsync("", new("测试"), default, (_, _, _, _) =>
            Page(2, FileRow(encodedPath), FileRow("/%E6%B5%8B%E8%AF%95/unrelated.mp4")));
        Check(!decoded.Partial && decoded.Items is [{ Title: "测试 A.mkv", FilePath: encodedPath }],
            "encoded Chinese names can match without using parent directory names or rewriting the source path");
        var literal = await DriveSearch.FindAsync("", query, default, (_, _, _, _) =>
            Page(3, FileRow("/Fixture100%.mp4"), FileRow("/Fixture%20A.mp4"), FileRow(@"D:\Fixture%25.MKV")));
        Check(!literal.Partial && literal.Items.Select(x => x.Title).SequenceEqual(["Fixture100%.mp4", "Fixture%20A.mp4", "Fixture%25.MKV"]),
            "literal percent signs and ambiguous escapes retain the original spelling when it matches");
        var encodedExtension = await DriveSearch.FindAsync("", query, default, (_, _, _, types) =>
            types is [1] ? Page(1, FileRow("/Fixture%2Emkv")) : Page(0));
        Check(encodedExtension.Items is [{ Title: "Fixture.mkv", FilePath: "/Fixture%2Emkv" }],
            "a safely escaped extension is recognized while preserving the original client path");
        var unsafePaths = await DriveSearch.FindAsync("", query, default, (_, _, _, _) =>
            Page(13, FileRow("/Fixture%0A.mp4"), FileRow("/Fixture%3Ftoken=private.mp4"),
                FileRow("https%3A//example.invalid/Fixture.mp4"), FileRow("/Folder%2FFixture.mp4"),
                FileRow("/Folder%5cFixture.mp4"), FileRow("/Fixture%23token.mp4"),
                FileRow("/%2E%2E/Fixture.mp4"), FileRow("/Fixture%250A.mp4"), FileRow("/Folder%252FFixture.mp4"),
                FileRow("/Fixture%E2%80%AE.mp4"), FileRow("/Fixture%253Ftoken=private.mp4"),
                FileRow("/Fixture/"), FileRow("/Fixture.unknown")));
        Check(unsafePaths.Items.Length == 0 && unsafePaths.Partial &&
            unsafePaths.Status.Contains("挂载目录") && !unsafePaths.Status.Contains("private"),
            "unsafe escapes, directory paths and unknown extensions yield an incomplete result without exposing paths");
        var empty = await DriveSearch.FindAsync("", query, default, (_, _, _, _) => Page(0));
        Check(!empty.Partial && empty.Items.Length == 0 && empty.Status.Contains("未返回匹配的视频文件名"),
            "client returns a scoped no-match message without claiming the drive is empty");
        foreach (var filter in new SearchQuery[] { new(" "), new("Fixture", Type: 2), new("Fixture", Year: "2020"),
            new("Fixture", SearchField.Actor), new("Fixture", SearchField.Director) })
            Check((await DriveSearch.FindAsync("", filter, default, Read)).Items.Length == 0 && requests == 2,
                $"unsupported file filter skipped before any request ({filter.Field}, type {filter.Type}, year {filter.Year})");

        var interrupted = await DriveSearch.FindAsync("", query, default, (_, page, _, _) =>
            page == 1 ? Page(2, FileRow("/Fixture.mp4")) : throw new IOException("private-path"));
        Check(interrupted.Items.Length == 1 && interrupted.Partial && !interrupted.Status.Contains("private-path"),
            "client search keeps previous results without leaking exception text");
        var error = await DriveSearch.FindAsync("", query, default, (_, _, _, _) =>
            Task.FromResult<VideoPage?>(new() { code = 403, message = "private-message" }));
        Check(error.Partial && error.Items.Length == 0 && !error.Status.Contains("private-message"),
            "rejected client search distinguished from a successful empty result");
        var groups = new List<(int Type, int Page)>();
        var capped = await DriveSearch.FindAsync("", query, default, (_, n, size, types) =>
        {
            groups.Add((types[0], n));
            return Page(1000, Enumerable.Range(1, size).Select(i =>
                FileRow($"/Fixture-{types[0]}-{n}-{i}.mp4", types[0])).ToArray());
        });
        Check(capped.Items.Length == 200 && capped.Partial &&
            groups.SequenceEqual([(1, 1), (2, 1), (1, 2), (2, 2), (1, 3), (2, 3), (1, 4)]),
            "client results capped at 200 across independent 30-item pages");
        int reads = 0;
        var limited = await DriveSearch.FindAsync("", query, default, (_, n, _, types) =>
        {
            reads++;
            return Page(1000, FileRow($"/unrelated-{n}.mp4", types[0]));
        });
        Check(reads == 10 && limited.Partial && limited.Items.Length == 0,
            "nonmatching pages share the ten-page request budget across both groups");
        groups.Clear();
        var repeated = await DriveSearch.FindAsync("", query, default, (_, n, _, types) =>
        {
            groups.Add((types[0], n));
            return types is [1] ? Page(100, FileRow("/Fixture.mp4")) : Page(3, FileRow($"/Fixture-{n}.mp4", 2));
        });
        Check(repeated.Partial && repeated.Items.Length == 4 && repeated.Status.Contains("重复") &&
            groups.SequenceEqual([(1, 1), (2, 1), (1, 2), (2, 2), (2, 3)]),
            "a repeated page retires only the affected group without starving the other group");
        var failedGroup = await DriveSearch.FindAsync("", query, default, (_, _, _, types) =>
            types is [1] ? Task.FromResult<VideoPage?>(new() { code = 10002 }) : Page(1, FileRow("Fixture.mp4", 2)));
        Check(failedGroup.Items.Length == 1 && failedGroup.Partial && failedGroup.Status.Contains("10002"),
            "other video failure exposes only the response code and preserves movie results");
        var failedWorks = await DriveSearch.FindAsync("", query, default, (_, _, _, types) =>
            types is [1] ? Page(1, FileRow("Fixture.mp4")) : throw new IOException("private-path"));
        Check(failedWorks.Items.Length == 1 && failedWorks.Partial && !failedWorks.Status.Contains("private-path"),
            "movie group failure keeps returned other videos without exposing diagnostics");

        static VideoPage.SearchVideoInfo Work(string id, int type = 2, int source = 0) =>
            new() { id = id, media_type = type, source = source, name = "Fixture.mp4" };
        static MediaFile Media(string path) =>
            new() { id = path, size = 123, drive_path_info = new() { file_path = path } };
        var lookups = new List<string>();
        Task<Movie?> GetMovie(string id)
        {
            if (!DriveSearch.IsDetailRequest) throw new InvalidOperationException("Unexpected indexable request");
            lookups.Add("movie-" + id);
            if (id == "3") throw new IOException("private-path");
            if (id == "4") return Task.FromResult<Movie?>(new() { code = 403, message = "private-response" });
            return Task.FromResult<Movie?>(new() { data = new()
            {
                tmdb_id = id == "2" ? "99" : id,
                files = [Media($"/Fixture-{id}.mp4"), Media("/unrelated.mp4"), Media($"/Fixture-{id}.mp4")]
            } });
        }
        Task<Series?> GetSeries(string id)
        {
            if (!DriveSearch.IsDetailRequest) throw new InvalidOperationException("Unexpected indexable request");
            lookups.Add("series-" + id);
            return Task.FromResult<Series?>(new() { data = new()
            {
                tmdb_id = id, season_index_list = [1, 2],
                seasons = [new() { index = 1, versions = [new() { episodes =
                    [new() { index = 1, files = [Media("/Fixture-episode.mkv"), Media("/unrelated.mp4")] }] }] }]
            } });
        }
        var supplementary = await DriveSearch.FindAsync("", query, default, (_, _, _, types) =>
            types is [1] ? Page(0) : Page(10, Work("1"), Work("1"), Work("2"), Work("3"), Work("4"),
                Work("1", 3), Work("5"), Work("6", source: 1), Work("../7"), Work("0")), GetMovie, GetSeries);
        Check(lookups.SequenceEqual(["movie-1", "movie-2", "movie-3", "movie-4", "series-1"]) &&
            !DriveSearch.IsDetailRequest && supplementary.Partial && supplementary.Status.Contains("403") &&
            !supplementary.Status.Contains("private") && supplementary.Status.Contains("5 部"),
            "at most five distinct type-qualified lookups preserve privacy and tolerate individual failures");
        Check(supplementary.Items.Select(x => x.Title).SequenceEqual(["Fixture-1.mp4", "Fixture-episode.mkv"]) &&
            supplementary.Items.All(x => x.Bytes == 123),
            "matching genuine paths from movie files and already-loaded episodes only, ignoring mismatched IDs and titles");
        lookups.Clear();
        var skippedWorks = await DriveSearch.FindAsync("", query, default, (_, _, _, types) =>
            types is [1] ? Page(1, Work("8", 1)) : Page(3, Work("1", source: 1), Work("0"), Work("../2")),
            GetMovie, GetSeries);
        Check(lookups.Count == 0 && skippedWorks.Items.Length == 0,
            "external, other and malformed identifiers never trigger detail calls");

        var linkedQuery = query with { IncludeLinkedFiles = true };
        Task<VideoPage?> LinkedRows(string text, int page, int size, int[] types)
        {
            if (types is [1]) return Page(1, FileRow("/name-only.mp4"));
            var episode = FileRow("/S01E02.mkv", 3);
            episode.name = "Fixture Series";
            var unrelated = FileRow("/Fixture/another.mp4", 2);
            unrelated.name = "Different film";
            return Page(7, episode, unrelated, FileRow("/Fixture.mp4", 2), FileRow("/external.mp4", 2, 1),
                FileRow("/invalid%2Fother.mkv", 3), FileRow("/subtitle.srt", 2), Work("0"));
        }
        var strict = await DriveSearch.FindAsync("", query, default, LinkedRows);
        var linked = await DriveSearch.FindAsync("", linkedQuery, default, LinkedRows);
        Check(strict.Items is [{ Title: "Fixture.mp4", LinkedTitle: "" }] && linked.Items is
            [{ Title: "Fixture.mp4", Match: "客户端文件名", LinkedTitle: "" },
             { Title: "S01E02.mkv", Match: "关联作品", LinkedTitle: "Fixture Series", FilePath: "/S01E02.mkv" }],
            "opt-in work matching keeps filenames first and excludes directory matches, unsafe paths and external videos");
        var linkedCap = await DriveSearch.FindAsync("", linkedQuery, default, (_, n, size, types) =>
            types is [1] ? Page(0) : Page(210, Enumerable.Range((n - 1) * size + 1, size)
                .Select(i => FileRow(i == 210 ? "/Fixture-last.mkv" : $"/E{i}.mkv", 3)).ToArray()));
        Check(linkedCap.Partial && linkedCap.Items.Length == 200 &&
            linkedCap.Items[0] is { Title: "Fixture-last.mkv", LinkedTitle: "" } &&
            linkedCap.Items.Skip(1).All(row => row.Match == "关联作品"),
            "an early flood of indirect hits does not displace a later filename hit");
        var linkedDetails = await DriveSearch.FindAsync("", linkedQuery, default, (_, _, _, types) =>
        {
            var work = Work("10");
            work.name = "Alias";
            return types is [1] ? Page(0) : Page(2, work, Work("11"));
        }, id => Task.FromResult<Movie?>(new() { data = new()
        {
            tmdb_id = id, name = "Fixture Movie", files = id == "10" ? [Media("/movie.mkv"), Media("/Fixture.mkv")] : []
        } }));
        Check(linkedDetails.Partial && linkedDetails.Items is
            [{ Title: "Fixture.mkv", LinkedTitle: "" }, { Title: "movie.mkv", LinkedTitle: "Fixture Movie" }],
            "a matching title from verified details can link files but a work without a file never appears");

        var seasonsRequested = new List<int>();
        Task<VideoPage?> OneSeries(string text, int page, int size, int[] types) =>
            types is [1] ? Page(0) : Page(1, Work("25", 3));
        Task<Series?> Header(string id)
        {
            seasonsRequested.Add(0);
            return Task.FromResult<Series?>(new() { data = new()
            {
                tmdb_id = id, season_index_list = [0, 1, 2, 3, 4, 5, 6],
                seasons = [new() { index = 1, tmdb_id = "101" }, new() { index = 4, tmdb_id = "104" }]
            } });
        }
        Task<Series?> Season(string id, int number)
        {
            if (!DriveSearch.IsDetailRequest || id != "25") throw new InvalidOperationException();
            seasonsRequested.Add(number);
            return Task.FromResult<Series?>(new() { data = new()
            {
                tmdb_id = number == 2 ? "99" : id,
                seasons = [new() { index = number == 3 ? 99 : number, tmdb_id = number == 4 ? "999" : $"10{number}",
                    versions = [new() { episodes = [new() { index = 1, files = [Media($"/S{number}E1.mkv")] }] }] }]
            } });
        }
        var strictSeries = await DriveSearch.FindAsync("", query, default, OneSeries, series: Header, season: Season);
        Check(strictSeries.Partial && strictSeries.Items.Length == 0 && seasonsRequested.SequenceEqual([0]),
            "strict filename searches do not request additional season directories");
        seasonsRequested.Clear();
        var linkedSeries = await DriveSearch.FindAsync("", linkedQuery, default, OneSeries, series: Header, season: Season);
        Check(seasonsRequested.SequenceEqual([0, 1, 2, 3, 4]) && !DriveSearch.IsDetailRequest &&
            linkedSeries.Partial && linkedSeries.Status.Contains("部分季") &&
            linkedSeries.Items is [{ Title: "S1E1.mkv", LinkedTitle: "Fixture.mp4", Match: "关联作品" }],
            "season calls share the five-request budget and require matching series ID, season number and nonconflicting ID");
        using var stopSeason = new CancellationTokenSource();
        var slowSeason = new TaskCompletionSource<Series?>(TaskCreationOptions.RunContinuationsAsynchronously);
        seasonsRequested.Clear();
        var loadingSeason = DriveSearch.FindAsync("", linkedQuery, stopSeason.Token, OneSeries,
            series: Header, season: (_, number) => { seasonsRequested.Add(number); return slowSeason.Task; });
        stopSeason.Cancel();
        bool seasonCancelled = false;
        try { await loadingSeason.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) { seasonCancelled = true; }
        finally { slowSeason.TrySetResult(null); }
        Check(seasonCancelled && !DriveSearch.IsDetailRequest && seasonsRequested.SequenceEqual([0, 1]),
            "cancelling a pending season lookup prevents all further requests");

        using var stop = new CancellationTokenSource();
        var slow = new TaskCompletionSource<VideoPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = DriveSearch.FindAsync("", query, stop.Token, (_, _, _, _) => slow.Task);
        stop.Cancel();
        bool cancelled = false;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) { cancelled = true; }
        finally { slow.TrySetResult(null); }
        Check(cancelled, "cancelling drive search stops waiting for an uninterruptible client request");

        var sandbox = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "drive-" + Guid.NewGuid().ToString("N")));
        var root = sandbox.CreateSubdirectory("root");
        var child = root.CreateSubdirectory("Fixture");
        File.WriteAllBytes(Path.Combine(child.FullName, "Fixture.Mp4"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(child.FullName, "unrelated.mp4"), []);
        File.WriteAllText(Path.Combine(root.FullName, "Fixture.srt"), "subtitle");
        File.WriteAllBytes(Path.Combine(sandbox.FullName, "Fixture.mkv"), []);
        var local = await DriveSearch.FindAsync(root.FullName, query with { Type = 1 }, default, Read);
        Check(local.Items is [{ Title: "Fixture.Mp4", Bytes: 3 }] && !local.Partial && requests == 2,
            "selected folder matches filenames only, excludes siblings and never calls the client");
        var localLinked = await DriveSearch.FindAsync(root.FullName, linkedQuery, default, Read);
        Check(localLinked.Items is [{ Title: "Fixture.Mp4", LinkedTitle: "" }] && requests == 2,
            "linked mode never turns a mounted folder name into a work title or triggers client requests");
        foreach (var bad in new[] { ".", "  ", Path.Combine(root.FullName, "absent"), @"\\?\C:\", @"\\.\C:\" })
        {
            var skipped = await DriveSearch.FindAsync(bad, query, default, Read);
            Check(skipped.Partial && skipped.Items.Length == 0 && requests == 2,
                "invalid, unavailable or device folder never falls back to remote search");
        }
        bool folderCancelled = false;
        try { await DriveSearch.FindAsync(root.FullName, query, stop.Token, Read); }
        catch (OperationCanceledException) { folderCancelled = true; }
        Check(folderCancelled && requests == 2, "pre-cancelled mounted drive query does not start work");
    }
}
