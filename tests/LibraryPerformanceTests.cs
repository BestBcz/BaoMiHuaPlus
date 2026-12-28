using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static async Task LibraryPerformanceTests()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"search-{Guid.NewGuid():N}.json");
        var config = ModConfig.Load(path);
        LibraryEntry[] items = [
            new(3, "1", "B", "2001", "", "", null, 0, false),
            new(2, "1", "A", "2000", "", "", null, 0, false)
        ];
        var mark = LibraryFavorite.Parse("周末", "Test,旅行");
        Check(config.TrySetFavorite(items[1].Key, mark), "save isolated search fixture");
        var snapshot = config.FavoriteSnapshot();
        var rows = LibraryCatalog.Rows(items, snapshot);
        Check(ReferenceEquals(rows, LibraryCatalog.Filter(rows, LibraryFilter.All, "")),
            "unfiltered library reuses the sorted snapshot");
        Check(LibraryCatalog.Filter(rows, LibraryFilter.All, "1").Select(r => r.Item).SequenceEqual(items) &&
            LibraryCatalog.Filter(rows, LibraryFilter.Favorites, "tesT", "周末", "旅行").Single().Item == items[1] &&
            LibraryCatalog.Filter(rows, LibraryFilter.Series, "", "周末").Length == 0,
            "snapshot filtering preserves order, type and favorite criteria");
        Check(config.TrySetFavorite(items[1].Key, null) && snapshot.Count == 1 &&
            LibraryCatalog.Filter(LibraryCatalog.Rows(items, config.FavoriteSnapshot()), LibraryFilter.Favorites, "").Length == 0 &&
            LibraryCatalog.Filter(rows, LibraryFilter.Favorites, "").Length == 1,
            "favorite changes only affect the next search snapshot");

        Check(ActorIndexService.FlushDelay(1, false) == 5000 &&
            ActorIndexService.FlushDelay(25, false) == 0 && ActorIndexService.FlushDelay(24, false) == null,
            "ordinary index updates retain the original flush policy");
        Check(ActorIndexService.FlushDelay(1, true) == 30000 &&
            Enumerable.Range(2, 248).All(n => ActorIndexService.FlushDelay(n, true) == null) &&
            ActorIndexService.FlushDelay(250, true) == 0,
            "scans schedule one deadline or an earlier checkpoint after 250 changes");

        int consumed = 0, started = 0;
        IEnumerable<int> Catalog()
        {
            for (int i = 0; i < 10000; i++)
            {
                Interlocked.Increment(ref consumed);
                yield return i;
            }
        }
        using var cancellation = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ActorIndexService.ProcessDetailsAsync(Catalog(), cancellation.Token, async (_, token) =>
        {
            if (Interlocked.Increment(ref started) == 3) ready.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(consumed == 3 && started == 3, "only three details pulled while all scan workers are busy");
        }
        finally { cancellation.Cancel(); }
        bool cancelled = false;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && consumed == 3 && started == 3, "cancelled scan never pulls the remaining titles");
        var seen = new int[49];
        await ActorIndexService.ProcessDetailsAsync(Enumerable.Range(0, seen.Length), default, async (i, _) =>
        {
            await Task.Yield();
            Interlocked.Increment(ref seen[i]);
        });
        Check(seen.All(count => count == 1), "bounded scan visits every title exactly once");
    }
}
