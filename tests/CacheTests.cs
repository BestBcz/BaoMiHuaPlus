using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Services;

internal static partial class Program
{
    private static async Task TestsOnDisk()
    {
        var temp = Directory.CreateDirectory(ModConfig.GetEffectivePlaybackTempDir()!).FullName;
        string Make(string name, bool old)
        {
            var path = Path.Combine(temp, name);
            File.WriteAllBytes(path, new byte[32]);
            if (old) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            return path;
        }
        string expired = Make("ffcache-old", true), current = Make("ffcache-recent", false);
        string busy = Make("ffcache-busy", true), unrelated = Make("other", true);
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ModConfig.CleanupOrphanPlaybackTemp();
            Check(!File.Exists(expired) && File.Exists(current) && File.Exists(busy) && File.Exists(unrelated), "clean only idle expired ffcache");
        }
        Check(DiskUsage.Measure(temp).PlaybackBytes == 64, "non-recursive playback size");
        _ = DiskUsage.ReadCached(temp);
        Check(SpinWait.SpinUntil(() => DiskUsage.ReadCached(temp)?.PlaybackBytes == 64, 2000), "asynchronous HUD snapshot");

        string images = Directory.CreateDirectory(ModConfig.GetEffectiveImgCacheDir()!).FullName;
        string corrupt = Path.Combine(images, new string('a',64)), locked = Path.Combine(images, new string('b',64));
        File.WriteAllText(corrupt, "broken");
        File.WriteAllText(locked, "still writing");
        using (File.Open(locked, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            int removed = await PosterWallPatches.ScrubCorruptCacheFilesAsync(images);
            Check(removed == 1 && !File.Exists(corrupt) && File.Exists(locked), "keep locked images");
        }

        var prefix = Guid.NewGuid().ToString("N");
        bool Saved(int id)
        {
            try { return File.ReadAllText(ActorIndexService.IndexPath).Contains(prefix + "-" + id + "#"); }
            catch (IOException) { return false; }
        }
        void Add(int id) => ActorIndexService.IndexMovieDetail(new() { tmdb_id = prefix + "-" + id + "#", name = "Test movie" });
        // Poll metadata only. Opening the old index in a tight loop can block its replacement on Windows.
        static long IndexSize() => new FileInfo(ActorIndexService.IndexPath) is { Exists: true } file ? file.Length : 0;
        bool WaitForSave(int id, int timeoutMs)
        {
            var oldSize = IndexSize();
            Add(id);
            return SpinWait.SpinUntil(() => IndexSize() > oldSize && Saved(id), timeoutMs);
        }
        for (int i = 1; i <= 24; i++) Add(i);
        Check(!Saved(24), "batch defers partial index");
        Check(WaitForSave(25, 2000), "batch threshold");
        Check(WaitForSave(26, 7000), "five second deadline");
        Add(27);
        await ActorIndexService.ScanLibraryAsync(ct: new CancellationToken(true));
        Check(Saved(27) && !ActorIndexService.IsScanning, "cancelled scan flushes remaining changes");
    }

    private static async Task TestPosters()
    {
        ModConfig.Current.FixPosterWall = true;
        var service = (ImageCacheService)RuntimeHelpers.GetUninitializedObject(typeof(ImageCacheService));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/poster";
        async Task RespondOnce(bool fail, TcpClient? pendingClient = null)
        {
            using var client = pendingClient ?? await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(4));
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen:true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            byte[] body = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var status = fail ? "404 Not Found" : "200 OK";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: image/png\r\nContent-Length: {body.Length}\r\n\r\n"));
            await stream.WriteAsync(body);
        }
        Task<string?> Get(string address, Action<string>? cb = null) => service.GetImageFileAsync(address, onDownloadCompleted:cb);
        int notified = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            await Get(url, _ => Interlocked.Increment(ref notified)))).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(4));
        var pending = Get(url);
        await RespondOnce(false);
        var path = await pending.WaitAsync(TimeSpan.FromSeconds(4));
        Check(path != null && File.Exists(path) && notified == 16 && !listener.Pending(), "16 callbacks + await-only share one file");
        var cold = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        for (int i = 0; i < 100; i++)
            if (await Get(url) != path) throw new InvalidOperationException("missing warm poster");
        Check(!listener.Pending(), "100 warm poster lookups without network");
        Console.WriteLine($"Poster loopback cold batch {cold:F2} ms, 100 warm lookups {sw.Elapsed.TotalMilliseconds:F2} ms");
        var fail = Get(url + "2");
        await RespondOnce(true);
        Check(await fail == null && PosterWallPatches.PendingFailedCount == 1, "404 recorded once");
        // Leave the next connection open until a manual and a foreground request join the auto retry.
        using var automatic = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(14));
        var manual = PosterWallPatches.RetryAllFailedAsync();
        var concurrent = Get(url + "2");
        await RespondOnce(false, automatic);
        var result = await manual.WaitAsync(TimeSpan.FromSeconds(4));
        Check(await concurrent != null && result.Succeeded == 1 && result.Remaining == 0 &&
            !listener.Pending() && PosterWallPatches.GetDetailedStats().retryRecovered == 1, "foreground and manual retry join automatic retry");
        var stale = Get(url + "3");
        using var old = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(4));
        ModConfig.Current.CacheDirectory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        PosterWallPatches.ClearMemoryCache();
        Check(await stale.WaitAsync(TimeSpan.FromSeconds(4)) == null && PosterWallPatches.PendingFailedCount == 0, "old directory download cancelled");
        var fresh = Get(url);
        await RespondOnce(false);
        Check((await fresh)?.StartsWith(ModConfig.Current.CacheDirectory) == true, "new folder cache isolated");
    }
}
