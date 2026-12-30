using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static async Task SearchSessionTests()
    {
        const SearchSource library = SearchSource.Library, drive = SearchSource.Drive, online = SearchSource.Online;
        const SearchSource all = SearchSource.All;
        var query = new SearchQuery("Fixture");
        Check(SearchSession.UnavailableReason(new("", Favorite: true), online).Contains("媒体库") &&
            SearchSession.UnavailableReason(new("", Quality: "4K"), drive).Contains("媒体库") &&
            SearchSession.UnavailableReason(new("", Type: 1), all).Contains("文件名") &&
            SearchSession.UnavailableReason(new("Title", Type: 1), library).Contains("网盘") &&
            SearchSession.UnavailableReason(query, all) == "",
            "disabled sources distinguish missing filenames from incompatible local filters");
        var timeout = TimeSpan.FromSeconds(5);
        Check(SearchSession.Targets(query, all, false) == library &&
            SearchSession.Targets(query, online | drive, false) == 0 &&
            SearchSession.Targets(new("  "), all, true) == library,
            "typing and blank queries never contact a remote source");
        Check(SearchSession.Targets(query, all, true) == all &&
            SearchSession.Targets(query, online, true) == online &&
            SearchSession.Targets(query with { Type = 1 }, all, true) == drive &&
            SearchSession.Targets(query with { Type = 1 }, online, true) == 0,
            "explicit submissions respect selected sources and file-only scope");
        foreach (var restricted in new SearchQuery[] { new("Fixture", Type: 2), new("Fixture", Type: 3),
            new("Fixture", Year: "2020"), new("Fixture", SearchField.Actor), new("Fixture", SearchField.Director) })
            Check(SearchSession.Targets(restricted, all, true) == (library | online) &&
                SearchSession.Targets(restricted, drive, true) == 0,
                $"unsupported file search suppressed ({restricted.Field}, type {restricted.Type}, year {restricted.Year})");
        foreach (var localOnly in new[] { query with { Director = "One" }, query with { Actor = "Two" },
            query with { Favorite = true }, query with { Favorite = false }, query with { Quality = "4K" } })
            Check(SearchSession.Targets(localOnly, all, true) == library &&
                SearchSession.Targets(localOnly, drive | online, true) == 0 &&
                SearchSession.Targets(localOnly with { Type = 1 }, all, true) == 0,
                "structured library filters suppress both remote sources even with an explicit keyword");

        // Isolated input records. Identical labels are deliberately ambiguous.
        var entry = new LibraryEntry(2, "42", "Fixture", "2020", "local-poster", "", null, 0, false);
        var favorite = new LibraryFavorite("Tests", ["local"]);
        var local = new SearchHit(library, 2, entry.Title, entry.Id, entry.Year, entry.Poster,
            Directors: ["One"], Actors: ["Two"], Entry: entry, Favorite: favorite);
        var remote = new SearchHit(online, 2, "Original", "42", "2019", "remote-poster", "8.0",
            "Original", "Remote description", ["one", "Three"], ["Four"]);
        var series = new SearchHit(online, 3, "Fixture", "42", "2020");
        var other = new SearchHit(online, 2, "Fixture", "43", "2020");
        var fileA = new SearchHit(drive, 1, "Fixture.mkv", FilePath: "/A/Fixture.mkv");
        var fileB = fileA with { FilePath = "/B/Fixture.mkv" };
        SearchHit[] Combined(SearchSource scope) => SearchSession.Combine([local], [fileA, fileB],
            [remote, series, other, remote], scope, SearchSort.Default);
        var combined = Combined(all);
        Check(combined.Length == 5 && combined[0].Source == (library | online) &&
            combined[0].Entry == entry && combined[0].Favorite == favorite && combined[0].Title == entry.Title &&
            combined[0].Year == entry.Year && combined[0].Poster == entry.Poster &&
            combined[0].Original == remote.Original && combined[0].Overview == remote.Overview &&
            combined[0].Vote == remote.Vote && combined[0].Directors!.SequenceEqual(["One", "Three"]) &&
            combined[0].Actors!.SequenceEqual(["Two", "Four"]),
            "verified identity preserves local navigation and enriches missing metadata without duplicate crew");
        Check(combined[1] == fileA && combined[2] == fileB && combined.Contains(series) && combined.Contains(other) &&
            Combined(online).Length == 3 && Combined(library).Single().Entry == entry &&
            Combined(drive).SequenceEqual([fileA, fileB]),
            "separate files, media types and ids remain distinct across source views");
        var unverified = SearchSession.Combine([local with { Id = "", Entry = null }],
            [fileA with { Title = "Fixture", Id = "42" }],
            [remote with { Title = "Fixture", Id = "" }], all, SearchSort.Default);
        Check(unverified.Length == 3 && unverified.All(x => x.Entry == null) &&
            unverified.Select(x => x.Source).SequenceEqual([library, drive, online]),
            "sharing a title or an unverified file identifier does not prove library membership");
        var old = new SearchHit(online, 2, "A", "1", "1980");
        var recent = new SearchHit(online, 2, "C", "2", "2024");
        var undated = new SearchHit(online, 2, "B", "3");
        SearchHit[] Ordered(SearchSort sort) => SearchSession.Combine([], [], [undated, recent, old], all, sort);
        Check(Ordered(SearchSort.Newest).SequenceEqual([recent, old, undated]) &&
            Ordered(SearchSort.Oldest).SequenceEqual([old, recent, undated]) &&
            Ordered(SearchSort.Title).SequenceEqual([old, undated, recent]),
            "title and year sorting keep unknown years last in both directions");
        var high = recent with { Vote = "10" };
        var low = old with { Vote = "9.5" };
        var invalid = other with { Vote = "NaN" };
        var zero = series with { Vote = "0" };
        Check(SearchSession.Combine([], [], [invalid, low, undated, zero, high], all, SearchSort.Rating)
            .SequenceEqual([high, low, zero, invalid, undated]),
            "numeric ratings descend with zero before invalid and missing values");
        var plain = local with { Id = "44", Favorite = null, Entry = entry with { Id = "44" } };
        var favorites = SearchSession.Combine([plain, local], [fileA], [remote, other], all, SearchSort.FavoriteFirst);
        Check(favorites.Length == 4 && favorites[0].Favorite == favorite && favorites[0].Entry == entry &&
            favorites[0].Source == (library | online) && favorites.Skip(1).All(hit => hit.Favorite == null),
            "favorites sort first after a local result merges with online metadata");

        // Controlled providers substitute for all accounts and requests. Only
        // the test driver completes each provider, with no timing assumptions.
        var requests = new int[3];
        var driveGate = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onlineGate = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var session = new SearchSession(
            (_, _) => { Interlocked.Increment(ref requests[0]); return Task.FromResult(new SearchBatch([local])); },
            (_, _) => { Interlocked.Increment(ref requests[1]); return driveGate.Task; },
            (_, _) => { Interlocked.Increment(ref requests[2]); return onlineGate.Task; }))
        {
            await session.RunAsync(query, all, false, () => { }).WaitAsync(timeout);
            var preview = session.Batch(library);
            Check(requests.SequenceEqual([1, 0, 0]) && session.Pending == 0 &&
                session.Results(all, SearchSort.Default).Single() == local, "local preview invokes only the library provider");
            var run = session.RunAsync(query, all, true, () =>
            {
                if (session.Batch(library) != null && session.Pending == (drive | online)) partial.TrySetResult();
            });
            await partial.Task.WaitAsync(timeout);
            Check(!run.IsCompleted && ReferenceEquals(session.Batch(library), preview) &&
                session.Results(all, SearchSort.Default).Single() == local,
                "submitting the same query keeps the local preview while other providers are blocked");
            driveGate.SetException(new IOException("private-drive-error"));
            onlineGate.SetResult(new([remote]));
            await run.WaitAsync(timeout);
            Check(requests.SequenceEqual([1, 1, 1]) && session.Pending == 0 &&
                session.Batch(drive) is { Partial: true, Items.Length: 0, Status.Length: > 0 } error &&
                !error.Status.Contains("private-drive-error") &&
                session.Results(all, SearchSort.Default).Single().Source == (library | online),
                "a failed provider cannot leak details or erase successful sources");
            await session.RunAsync(query with { Text = "Next" }, all, false, () => { }).WaitAsync(timeout);
            Check(session.Batch(drive) == null && session.Batch(online) == null && requests.SequenceEqual([2, 1, 1]),
                "editing a query clears prior remote results without another request");
        }

        var driveStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onlineStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedDrive = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedOnline = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var session = new SearchSession((_, _) => Task.FromResult(new SearchBatch([local])),
            (_, token) => { driveStarted.SetResult(token); return blockedDrive.Task; },
            (_, token) => { onlineStarted.SetResult(token); return blockedOnline.Task; }))
        {
            var remoteRun = session.RunAsync(query, drive | online, true, () => { });
            var driveToken = await driveStarted.Task.WaitAsync(timeout);
            var onlineToken = await onlineStarted.Task.WaitAsync(timeout);
            await session.RunAsync(query, library, false, () => { }).WaitAsync(timeout);
            Check(!driveToken.IsCancellationRequested && !onlineToken.IsCancellationRequested &&
                session.Pending == (drive | online) && session.Batch(library)?.Items.Single() == local,
                "switching to local results does not wait for or cancel either remote source");
            session.Cancel(drive);
            Check(driveToken.IsCancellationRequested && !onlineToken.IsCancellationRequested && session.Pending == online,
                "cancelling one tab leaves the other tab in progress");
            blockedOnline.SetResult(new([remote]));
            await remoteRun.WaitAsync(timeout);
            blockedDrive.SetResult(new([fileA]));
            Check(session.Pending == 0 && session.Batch(drive) == null &&
                session.Results(all, SearchSort.Default).Single().Source == (library | online),
                "one cancelled provider cannot block its sibling or discard completed results");
        }

        var firstStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResult = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResult = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using (var session = new SearchSession((_, _) => Task.FromResult(new SearchBatch([local])),
            (_, _) => Task.FromResult(new SearchBatch([fileA])), (_, token) =>
            {
                if (Interlocked.Increment(ref attempts) != 1) return secondResult.Task;
                firstStarted.SetResult(token);
                return firstResult.Task;
            }))
        {
            int callbacks = 0;
            var first = session.RunAsync(query, online, true, () => Interlocked.Increment(ref callbacks));
            var firstToken = await firstStarted.Task.WaitAsync(timeout);
            var second = session.RunAsync(query, online, true, () => { });
            await first.WaitAsync(timeout);
            Check(firstToken.IsCancellationRequested && session.Pending == online && callbacks == 1,
                "a repeat submission supersedes only the earlier request even with identical query text");
            secondResult.SetResult(new([other]));
            await second.WaitAsync(timeout);
            firstResult.SetResult(new([remote]));
            Check(attempts == 2 && callbacks == 1 && session.Pending == 0 && session.Batch(online)?.Items.Single() == other,
                "a late response from a replaced request cannot publish or clear newer results");
        }

        int localAttempts = 0;
        using (var session = new SearchSession((_, _) => Task.FromResult(Interlocked.Increment(ref localAttempts) == 1
                ? new SearchBatch([], "retry", true) : new SearchBatch([])),
            (_, _) => Task.FromResult(new SearchBatch([])), (_, _) => Task.FromResult(new SearchBatch([]))))
        {
            await session.RunAsync(query, library, false, () => { }).WaitAsync(timeout);
            await session.RunAsync(query, library, true, () => { }).WaitAsync(timeout);
            await session.RunAsync(query, all, true, () => { }).WaitAsync(timeout);
            Check(localAttempts == 2 && session.Batch(library) is { Partial: false, Items.Length: 0 },
                "failed lookups can retry while successful empty searches remain cached");
        }

        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<SearchBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var session = new SearchSession((_, _) => Task.FromResult(new SearchBatch([local])),
            (_, _) => Task.FromResult(new SearchBatch([fileA])),
            (_, token) => { started.SetResult(token); return delayed.Task; }))
        {
            int callbacks = 0;
            var prior = session.RunAsync(query, online, true, () => Interlocked.Increment(ref callbacks));
            var token = await started.Task.WaitAsync(timeout);
            var replacement = new SearchQuery("newer");
            await session.RunAsync(replacement, library, false, () => { }).WaitAsync(timeout);
            Check(token.IsCancellationRequested && session.Query == replacement, "replacing a query cancels the old provider");
            int before = Volatile.Read(ref callbacks);
            delayed.SetResult(new([remote]));
            await prior.WaitAsync(timeout);
            Check(Volatile.Read(ref callbacks) == before && session.Batch(online) == null && session.Pending == 0 &&
                session.Results(all, SearchSort.Default).Single() == local,
                "a late response never replaces newer results or triggers another render");
            session.Cancel(clear: true);
            Check(session.Query == null && session.Results(all, SearchSort.Default).Length == 0,
                "clearing the dialog discards query state and visible results");
        }

        var path = Path.Combine(AppContext.BaseDirectory, $"search-prefs-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"SmartSkip":{"Enabled":true}}""");
        var cfg = ModConfig.Load(path);
        Check(cfg.Search is { Posters: false, Remember: false, DriveRoot: "", Recent.Length: 0 } &&
            cfg.Search.Record("not-saved").Recent!.Length == 0, "legacy settings default to list view and no history");
        var prefs = cfg.Search with { Posters = true, Remember = true, DriveRoot = AppContext.BaseDirectory };
        for (int i = 1; i <= 10; i++) prefs = prefs.Record($"term{i}");
        prefs = prefs.Record(" TERM5 ").Record(" ").Record("bad\tvalue").Record(new string('x', SearchPreferences.QueryLimit + 1));
        string[] expected = ["TERM5", "term10", "term9", "term8", "term7", "term6", "term4", "term3"];
        Check(prefs.Recent!.SequenceEqual(expected), "history is bounded, most recent first and deduplicated ignoring case");
        Check(cfg.TrySaveSearch(prefs), "search preferences save in an isolated config");
        cfg = ModConfig.Load(path);
        Check(cfg.Search.Posters && cfg.Search.Remember && cfg.Search.DriveRoot == AppContext.BaseDirectory &&
            cfg.Search.Recent!.SequenceEqual(expected) && cfg.SmartSkip.Enabled, "poster view and opted-in history survive restart");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!cfg.TrySaveSearch(cfg.Search with { Posters = false, Remember = false, DriveRoot = "" }) &&
                cfg.Search.Posters && cfg.Search.Remember && cfg.Search.Recent!.SequenceEqual(expected) &&
                cfg.Search.DriveRoot == AppContext.BaseDirectory && ModConfig.Load(path).Search.Posters,
                "locked config keeps the prior search preferences in memory and on disk");
        }
        Check(cfg.TrySaveSearch(cfg.Search with { Posters = false, Remember = false }) &&
            ModConfig.Load(path).Search is { Posters: false, Remember: false, Recent.Length: 0 } &&
            !File.ReadAllText(path).Contains("TERM5"),
            "switching back to list and disabling history clears persisted queries after unlock");
    }
}
