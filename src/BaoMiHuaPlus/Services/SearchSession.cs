using System.Globalization;

namespace BaoMiHuaPlus.Services;

// A session belongs to one dialog. State changes and observer calls run on
// the caller's UI context. Each source owns its request so another tab can
// start or cancel work without draining a slow provider first.
internal sealed class SearchSession : IDisposable
{
    internal delegate Task<SearchBatch> Provider(SearchQuery query, CancellationToken ct);
    internal delegate Task<SearchBatch> PageProvider(SearchQuery query, int page, CancellationToken ct);
    private const int MaxOnlinePage = 5;
    private readonly Dictionary<SearchSource, Provider> _providers;
    private readonly PageProvider? _onlinePage;
    private readonly Dictionary<SearchSource, SearchBatch> _batches = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lazy<Task<SearchHit[]>>? _catalog;
    private readonly Dictionary<SearchSource, CancellationTokenSource> _active = [];
    private (SearchSource Scope, SearchSort Sort, SearchHit[] Items)? _lastResults;
    internal SearchSource Pending { get; private set; }
    internal SearchSource Cancelled { get; private set; }
    internal SearchQuery? Query { get; private set; }
    internal SearchBatch? Batch(SearchSource source) => _batches.GetValueOrDefault(source);

    internal SearchSession(ModConfig config)
    {
        var token = _lifetime.Token;
        _catalog = new(() => Task.Run(() => SearchMatcher.Build(ActorIndexService.SearchSnapshot(),
            config.FavoriteSnapshot(), token), token));
        _onlinePage = (q, page, ct) => OnlineSearch.FindPageAsync(config.TmdbApiKey, q, page, ct);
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

    internal SearchSession(Provider library, Provider drive, Provider online, PageProvider? onlinePage = null)
    {
        _onlinePage = onlinePage;
        _providers = new()
        {
            [SearchSource.Library] = library, [SearchSource.Drive] = drive, [SearchSource.Online] = online
        };
    }

    internal static SearchSource Targets(SearchQuery q, SearchSource scope, bool explicitSearch)
    {
        var targets = scope & (explicitSearch ? SearchSource.All : SearchSource.Library);
        if (q.LocalOnly || string.IsNullOrWhiteSpace(q.Text)) targets &= SearchSource.Library;
        if (q.Type == 1) targets &= SearchSource.Drive;
        if (q.Type is 2 or 3 || q.Year.Length > 0 || q.Field is SearchField.Director or SearchField.Actor)
            targets &= ~SearchSource.Drive;
        return targets;
    }

    internal void Cancel(bool clear = false)
    {
        lock (_active)
        {
            Cancel(SearchSource.All);
            if (clear) { Query = null; Cancelled = 0; _batches.Clear(); _lastResults = null; }
        }
    }

    internal static string UnavailableReason(SearchQuery query, SearchSource scope)
    {
        if (Targets(query, scope, true) != 0) return "";
        if (query.LocalOnly) return "这些条件只适用于本地索引，请切换到媒体库。";
        if (query.Type == 1 && (scope & SearchSource.Drive) == 0)
            return "查找视频文件请切换到网盘。";
        if (scope == SearchSource.Drive && (query.Year.Length > 0 || query.Type is 2 or 3 ||
            query.Field is SearchField.Actor or SearchField.Director))
            return "网盘搜索不支持年份、影视类型或演职员筛选，请清除这些条件。";
        if (scope == SearchSource.Drive || query.Type == 1) return "请输入视频文件名或其中的关键词。";
        return "请输入片名或人名后查询 TMDB。";
    }

    internal void Cancel(SearchSource scope, bool byUser = false)
    {
        lock (_active)
        {
            if (byUser) Cancelled |= Pending & scope;
            foreach (var source in _providers.Keys)
            {
                if ((source & scope) == 0 || !_active.Remove(source, out var request)) continue;
                Pending &= ~source;
                request.Cancel();
            }
        }
    }

    internal void SetIncludeLinkedFiles(bool value)
    {
        lock (_active)
        {
            if (Query is not { } query || query.IncludeLinkedFiles == value) return;
            Query = query with { IncludeLinkedFiles = value };
            Cancel(SearchSource.Drive);
            Cancelled &= ~SearchSource.Drive;
            _batches.Remove(SearchSource.Drive);
            _lastResults = null;
        }
    }

    internal Task RunAsync(SearchQuery query, SearchSource scope, bool explicitSearch, Action changed) =>
        RunCoreAsync(query, scope, explicitSearch, changed, null);

    internal Task LoadMoreOnlineAsync(Action changed)
    {
        lock (_active)
        {
            if (_onlinePage == null || Query is not { } query || (Pending & SearchSource.Online) != 0 ||
                Batch(SearchSource.Online) is not { NextPage: >= 2 and <= MaxOnlinePage } previous)
                return Task.CompletedTask;
            return RunCoreAsync(query, SearchSource.Online, true, changed, previous);
        }
    }

    private async Task RunCoreAsync(SearchQuery query, SearchSource scope, bool explicitSearch, Action changed,
        SearchBatch? appendTo)
    {
        var started = new Dictionary<SearchSource, CancellationTokenSource>();
        try
        {
            lock (_active)
            {
                if (Query != query) Cancel(clear: true);
                Query = query;
                var targets = Targets(query, scope, explicitSearch);
                // The library snapshot is fixed for this dialog. Reuse successful
                // searches, including empty results, but allow failed ones to retry.
                if (Batch(SearchSource.Library) is { Partial: false } ||
                    !explicitSearch && (Pending & SearchSource.Library) != 0)
                    targets &= ~SearchSource.Library;
                Cancel(targets);
                Cancelled &= ~targets;
                foreach (var source in _providers.Keys)
                {
                    if ((targets & source) == 0) continue;
                    if (appendTo == null && _batches.Remove(source)) _lastResults = null;
                    _active[source] = started[source] = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    Pending |= source;
                }
                changed();
            }
            var requests = started.Select(pair => Fetch(pair.Key, pair.Value.Token)).ToList();
            while (requests.Count > 0)
            {
                var finished = await Task.WhenAny(requests);
                requests.Remove(finished);
                var (source, batch) = await finished;
                // Distinct RunAsync calls can complete together without a UI
                // synchronization context. Publish one complete update at a time.
                lock (_active)
                {
                    if (_active.GetValueOrDefault(source) != started[source]) continue;
                    _active.Remove(source);
                    Pending &= ~source;
                    _batches[source] = source == SearchSource.Online ? OnlineBatch(appendTo, batch) : batch;
                    _lastResults = null;
                    changed();
                }
            }
        }
        finally
        {
            lock (_active)
            {
                foreach (var (source, request) in started)
                {
                    if (_active.GetValueOrDefault(source) == request) Cancel(source);
                    request.Dispose();
                }
            }
        }

        async Task<(SearchSource, SearchBatch)> Fetch(SearchSource source, CancellationToken token)
        {
            SearchBatch batch;
            try
            {
                batch = await Task.Run(() => appendTo == null ? _providers[source](query, token)
                    : _onlinePage!(query, appendTo.NextPage, token), token).WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return (source, new([])); }
            catch (Exception ex)
            {
                // Provider diagnostics can contain an access token, path or search text.
                ModLog.Warn($"Search {source} unavailable ({ex.GetType().Name})");
                batch = new([], "暂时无法查询，请重试。", true, appendTo?.NextPage ?? 0);
            }
            return (source, batch);
        }
    }

    private static SearchBatch OnlineBatch(SearchBatch? previous, SearchBatch batch)
    {
        int page = previous?.NextPage ?? 1;
        // Only the next consecutive page is valid. A failed follow-up can
        // offer its own page again, including a retry of the final page.
        bool retry = previous != null && batch.Partial && batch.NextPage == page;
        if (!retry && (page >= MaxOnlinePage || batch.NextPage != page + 1) && batch.NextPage != 0)
            batch = batch with { NextPage = 0 };
        if (previous == null) return batch;
        if (batch.Items.Length == 0) return batch with { Items = previous.Items };
        var seen = new HashSet<(int, string)>();
        var items = previous.Items.Concat(batch.Items)
            .Where(hit => !LibraryCatalog.ValidKey($"{hit.Type}:{hit.Id}") || seen.Add((hit.Type, hit.Id)))
            .ToArray();
        return batch with { Items = items };
    }

    // Consumers treat returned arrays as read-only. Keep just the last view,
    // invalidating it whenever a source batch is removed, replaced or cleared.
    internal SearchHit[] Results(SearchSource scope, SearchSort sort)
    {
        lock (_active)
        {
            if (_lastResults is { } cached && cached.Scope == scope && cached.Sort == sort) return cached.Items;
            var items = Combine(Batch(SearchSource.Library)?.Items ?? [], Batch(SearchSource.Drive)?.Items ?? [],
                Batch(SearchSource.Online)?.Items ?? [], scope, sort);
            _lastResults = (scope, sort, items);
            return items;
        }
    }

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
            SearchSort.Rating => visible.OrderByDescending(Rating),
            SearchSort.FavoriteFirst => visible.OrderByDescending(r => r.Favorite != null),
            _ => visible.OrderBy(r => (r.Source & SearchSource.Library) != 0 ? 0 : r.Source == SearchSource.Drive ? 1 : 2)
        }).ToArray();

        // TMDB uses an invariant decimal point. Index entries can be formatted
        // with the user's culture. Nullable values sort below every numeric vote.
        static decimal? Rating(SearchHit hit) =>
            decimal.TryParse(hit.Vote, NumberStyles.Float, CultureInfo.InvariantCulture, out var vote) ||
            decimal.TryParse(hit.Vote, NumberStyles.Float, CultureInfo.CurrentCulture, out vote) ? vote : null;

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
