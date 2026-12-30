using BaoMiHuaPlus.Services;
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
            if (text != "Fixture" || size != 50 || !types.SequenceEqual([1, 2, 3]))
                throw new InvalidOperationException("Unexpected drive request");
            return page == 1
                ? Page(9, FileRow("/A/Fixture.MKV"), FileRow("/A/Fixture.MKV"),
                    FileRow("/Fixture/unrelated.mp4", 2), FileRow(""), FileRow("/Fixture.txt"),
                    FileRow("/Fixture.mp4", 2, 1), FileRow("https://example.invalid/Fixture.mp4"))
                : Page(9, FileRow(@"B\Fixture.MKV", 3, size: ulong.MaxValue), FileRow("/C/Fixture.mp4", 2, size: 0));
        }
        var query = new SearchQuery(" Fixture ");
        var batch = await DriveSearch.FindAsync("", query, default, Read);
        Check(requests == 2 && batch.Partial && batch.Items.Length == 3 &&
            batch.Items.All(row => row is { Source: SearchSource.Drive, Type: 1, Id: "", Entry: null }) &&
            batch.Items[0] is { Title: "Fixture.MKV", FilePath: "/A/Fixture.MKV", Bytes: 12 } &&
            batch.Items[1].Bytes == null && batch.Items[2].Bytes == null,
            "drive pages accept only returned video filenames from the user source without guessing file sizes");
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
        int pages = 0;
        var capped = await DriveSearch.FindAsync("", query, default, (_, n, _, _) =>
        {
            pages++;
            return Page(1000, Enumerable.Range(1, 50).Select(i => FileRow($"/Fixture-{n}-{i}.mp4")).ToArray());
        });
        Check(capped.Items.Length == 200 && capped.Partial && pages == 4, "client results capped at 200 without another page");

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
