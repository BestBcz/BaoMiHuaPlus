namespace BaoMiHuaPlus.Services;

// A session belongs to one dialog. State changes and observer calls run on
// the caller's UI context. Each query owns its cancellation source, including
// queries whose client request has not yet acknowledged cancellation.
internal sealed class SearchSession : IDisposable
{
    internal delegate Task<SearchBatch> Provider(SearchQuery query, CancellationToken ct);
    private readonly Dictionary<SearchSource, Provider> _providers;
    private readonly Dictionary<SearchSource, SearchBatch> _batches = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lazy<Task<SearchHit[]>>? _catalog;
    private CancellationTokenSource? _active;
    internal SearchSource Pending { get; private set; }
    internal SearchQuery? Query { get; private set; }
    internal SearchBatch? Batch(SearchSource source) => _batches.GetValueOrDefault(source);

    internal SearchSession(ModConfig config)
    {
        var token = _lifetime.Token;
        _catalog = new(() => Task.Run(() => SearchMatcher.Build(ActorIndexService.SearchSnapshot(),
            config.FavoriteSnapshot(), token), token));
        _providers = new()
        {
            [SearchSource.Library] = async (q, ct) =>
            {
                var data = await _catalog.Value.WaitAsync(ct).ConfigureAwait(false);
                return SearchMatcher.Find(data, q, ct);
            },
            [SearchSource.Drive] = (q, ct) => DriveSearch.FindAsync(config.Search.DriveRoot, q, ct),
            [SearchSource.Online] = (q, ct) => OnlineSearch.FindAsync(config.TmdbApiKey, q, ct)
        };
    }

    internal SearchSession(Provider library, Provider drive, Provider online) =>
        _providers = new()
        {
            [SearchSource.Library] = library, [SearchSource.Drive] = drive, [SearchSource.Online] = online
        };

    internal static SearchSource Targets(SearchQuery q, SearchSource scope, bool explicitSearch)
    {
        var targets = scope & (explicitSearch ? SearchSource.All : SearchSource.Library);
        if (string.IsNullOrWhiteSpace(q.Text)) targets &= SearchSource.Library;
        if (q.Type == 1) targets &= SearchSource.Drive;
        if (q.Type is 2 or 3 || q.Year.Length > 0 || q.Field is SearchField.Director or SearchField.Actor)
            targets &= ~SearchSource.Drive;
        return targets;
    }

    internal void Cancel(bool clear = false)
    {
        var active = _active;
        _active = null;
        Pending = 0;
        if (clear) { Query = null; _batches.Clear(); }
        active?.Cancel();
    }

    internal async Task RunAsync(SearchQuery query, SearchSource scope, bool explicitSearch, Action changed)
    {
        Cancel(clear: Query != query);
        Query = query;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _active = run;
        Pending = Targets(query, scope, explicitSearch);
        var sources = _providers.Keys.Where(s => (Pending & s) != 0).ToArray();
        foreach (var source in sources) _batches.Remove(source);
        try
        {
            changed();
            var requests = sources.Select(Fetch).ToList();
            while (requests.Count > 0)
            {
                var finished = await Task.WhenAny(requests);
                requests.Remove(finished);
                var (source, batch) = await finished;
                if (_active != run || run.IsCancellationRequested) return;
                _batches[source] = batch;
                Pending &= ~source;
                changed();
            }
        }
        finally
        {
            if (_active == run) { _active = null; Pending = 0; }
        }

        async Task<(SearchSource, SearchBatch)> Fetch(SearchSource source)
        {
            SearchBatch batch;
            try
            {
                var token = run.Token;
                batch = await Task.Run(() => _providers[source](query, token), token).WaitAsync(token);
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested) { return (source, new([])); }
            catch (Exception ex)
            {
                // Provider diagnostics can contain an access token, path or search text.
                ModLog.Warn($"Search {source} unavailable ({ex.GetType().Name})");
                batch = new([], "暂时无法查询，请重试。", true);
            }
            return (source, batch);
        }
    }

    internal SearchHit[] Results(SearchSource scope, SearchSort sort) =>
        Combine(Batch(SearchSource.Library)?.Items ?? [], Batch(SearchSource.Drive)?.Items ?? [],
            Batch(SearchSource.Online)?.Items ?? [], scope, sort);

    internal static SearchHit[] Combine(SearchHit[] local, SearchHit[] drive, SearchHit[] online,
        SearchSource scope, SearchSort sort)
    {
        var rows = new List<SearchHit>();
        var positions = new Dictionary<(int, string), int>();
        // Only a valid, type-qualified TMDB ID proves identity. Titles, years
        // and filenames must never be used as evidence of library membership.
        foreach (var hit in local.Concat(online))
        {
            if (!LibraryCatalog.ValidKey($"{hit.Type}:{hit.Id}"))
            {
                rows.Add(hit);
                continue;
            }
            var key = (hit.Type, hit.Id);
            if (!positions.TryGetValue(key, out int index))
            {
                positions[key] = rows.Count;
                rows.Add(hit);
                continue;
            }
            var previous = rows[index];
            if ((previous.Source & hit.Source) != 0) continue;
            rows[index] = previous with
            {
                Source = previous.Source | hit.Source,
                Original = hit.Original, Overview = hit.Overview,
                Poster = First(previous.Poster, hit.Poster), Vote = First(previous.Vote, hit.Vote),
                Year = First(previous.Year, hit.Year),
                Directors = Join(previous.Directors, hit.Directors), Actors = Join(previous.Actors, hit.Actors)
            };
        }
        rows.AddRange(drive);
        var visible = rows.Where(r => (r.Source & scope) != 0);
        return (sort switch
        {
            SearchSort.Title => visible.OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase),
            SearchSort.Newest => visible.OrderByDescending(r => r.Year, StringComparer.Ordinal),
            SearchSort.Oldest => visible.OrderBy(r => r.Year.Length == 0).ThenBy(r => r.Year, StringComparer.Ordinal),
            _ => visible.OrderBy(r => (r.Source & SearchSource.Library) != 0 ? 0 : r.Source == SearchSource.Drive ? 1 : 2)
        }).ToArray();

        static string First(string left, string right) => string.IsNullOrWhiteSpace(left) ? right : left;
        static string[] Join(string[]? a, string[]? b) =>
            (a ?? []).Concat(b ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void Dispose()
    {
        Cancel(true);
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
