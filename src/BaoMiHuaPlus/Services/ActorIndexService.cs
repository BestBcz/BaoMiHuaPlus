using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Filmly.Helpers;

namespace BaoMiHuaPlus.Services;

public sealed class ActorWorkItem
{
    public string TmdbId { get; set; } = string.Empty;
    public int MediaType { get; set; } // 2 = movie, 3 = tv
    public string Title { get; set; } = string.Empty;
    public string PosterUrl { get; set; } = string.Empty;
    public string Year { get; set; } = string.Empty;
    public string Vote { get; set; } = string.Empty;
    public string RoleText { get; set; } = string.Empty;
    public bool InLibrary { get; set; }
    public double Popularity { get; set; }
    public string SourceTag { get; set; } = string.Empty; // "index" | "search" | "tmdb"
}

public sealed class IndexedCrew
{
    public string TmdbId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Rule { get; set; } // 1 = director, 2 = actor
    public string PlayAs { get; set; } = string.Empty;
    public string Avatar { get; set; } = string.Empty;
}

public sealed class IndexedMedia
{
    public string TmdbId { get; set; } = string.Empty;
    public int MediaType { get; set; } // 2 = movie, 3 = tv
    public string Title { get; set; } = string.Empty;
    public string PosterUrl { get; set; } = string.Empty;
    public string Year { get; set; } = string.Empty;
    public string Vote { get; set; } = string.Empty;
    public List<IndexedCrew> Crew { get; set; } = new();
    public long UpdatedUnix { get; set; }
    [JsonInclude] internal LibraryAnalysis? Analysis { get; set; }
    [JsonInclude] internal long CheckedAt { get; set; }
    [JsonInclude] internal bool Partial { get; set; }

    internal void SetAnalysis(LibraryAnalysis analysis, bool partial, IndexedMedia? previous)
    {
        // Never replace a complete scan with a partial page, even after repeated opens.
        partial |= analysis.FileCount == 0;
        bool keep = partial && previous is { Partial: false, Analysis: not null };
        Analysis = keep ? previous!.Analysis : analysis;
        // A partial refresh can still confirm a new version or storage location.
        if (keep && Analysis is { } old)
            Analysis = old with
            {
                Storage = old.Storage | analysis.Storage,
                Qualities = analysis.Qualities is { Length: > 0 } measured
                    ? (old.Qualities ?? []).Union(measured).ToArray() : old.Qualities
            };
        CheckedAt = keep ? previous!.CheckedAt : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Partial = partial && !keep;
    }
}

public sealed class ActorIndexStore
{
    public Dictionary<string, IndexedMedia> Media { get; set; } = new(StringComparer.Ordinal);
}

public static class ActorIndexService
{
    public static readonly string IndexPath = Path.Combine(ModConfig.ModRootDir, "actor_index.json");
    private static readonly object StoreLock = new();
    private static volatile ActorIndexStore? _store;
    private static int _isScanning;
    private static readonly AsyncLocal<bool> ScanContext = new();
    internal static bool IsScanRequest => ScanContext.Value;
    private static readonly object WriterLock = new();
    private static readonly Timer FlushTimer = new(_ => FlushPending(), null, Timeout.Infinite, Timeout.Infinite);
    private static int _dirty;

    static ActorIndexService() => AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushPending();
    private static readonly ConcurrentDictionary<string, List<ActorWorkItem>> TmdbCreditsCache = new(StringComparer.Ordinal);

    public static bool IsScanning => Volatile.Read(ref _isScanning) != 0;

    private static ActorIndexStore GetStore()
    {
        if (_store != null) return _store;
        lock (StoreLock)
        {
            if (_store != null) return _store;
            try
            {
                if (File.Exists(IndexPath))
                {
                    using var input = File.OpenRead(IndexPath);
                    var loaded = JsonSerializer.Deserialize<ActorIndexStore>(input);
                    if (loaded?.Media != null)
                    {
                        foreach (var key in loaded.Media.Where(p => p.Value == null).Select(p => p.Key).ToArray())
                            loaded.Media.Remove(key);
                        _store = loaded;
                        ModLog.Info($"ActorIndexService: loaded {_store.Media.Count} indexed media entries.");
                        return _store;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("ActorIndexService: failed to load actor_index.json", ex);
            }
            _store = new ActorIndexStore();
            return _store;
        }
    }

    // During scans keep periodic checkpoints, but avoid rewriting the entire
    // library after every 25 details. Completion, cancellation and exit flush.
    internal static int? FlushDelay(int changes, bool scanning) =>
        changes == 1 ? (scanning ? 30000 : 5000) :
        changes == (scanning ? 250 : 25) ? 0 : null;

    // Caller holds StoreLock. The deadline starts with the first change.
    private static void MarkDirty()
    {
        if (FlushDelay(++_dirty, IsScanRequest) is int delay) FlushTimer.Change(delay, Timeout.Infinite);
    }

    internal static void FlushPending()
    {
        lock (WriterLock)
        {
            ActorIndexStore snapshot;
            lock (StoreLock)
            {
                if (_store == null || _dirty == 0) return;
                snapshot = new() { Media = new(_store.Media, StringComparer.Ordinal) };
                _dirty = 0;
                FlushTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            string tmp = IndexPath + "." + Environment.ProcessId + ".tmp";
            try
            {
                Directory.CreateDirectory(ModConfig.ModRootDir);
                using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(output, snapshot);
                File.Move(tmp, IndexPath, overwrite: true);
            }
            catch (Exception ex)
            {
                lock (StoreLock) MarkDirty();
                ModLog.Error("ActorIndexService: failed to save actor_index.json", ex);
            }
        }
    }

    public static (int mediaCount, int withCrewCount) GetIndexStats()
    {
        var store = GetStore();
        lock (StoreLock)
        {
            int total = store.Media.Count;
            int withCrew = store.Media.Values.Count(m => m.Crew != null && m.Crew.Count > 0);
            return (total, withCrew);
        }
    }

    internal static IndexedMedia[] SearchSnapshot()
    {
        var store = GetStore();
        lock (StoreLock) return store.Media.Values.ToArray();
    }

    internal static LibraryEntry[] LibrarySnapshot()
    {
        var store = GetStore();
        lock (StoreLock)
        {
            return store.Media.Values.Where(m => m != null && LibraryCatalog.ValidKey($"{m.MediaType}:{m.TmdbId}"))
                .Select(m => new LibraryEntry(m.MediaType, m.TmdbId, m.Title, m.Year, m.PosterUrl, m.Vote,
                    m.Analysis, m.CheckedAt, m.Partial)).ToArray();
        }
    }

    public static void IndexMovieDetail(NtHelperRecord.Movies_Detail_RES.Data? data, string? fallbackPoster = null)
    {
        if (data == null || string.IsNullOrWhiteSpace(data.tmdb_id)) return;
        var key = $"2:{data.tmdb_id}";
        var analysis = LibraryAnalysis.ForMovie(data);
        var store = GetStore();
        lock (StoreLock)
        {
            store.Media.TryGetValue(key, out var existing);
            var item = new IndexedMedia
            {
                TmdbId = data.tmdb_id,
                MediaType = 2,
                Title = !string.IsNullOrEmpty(data.name) ? data.name : (existing?.Title ?? string.Empty),
                PosterUrl = !string.IsNullOrEmpty(existing?.PosterUrl) ? existing!.PosterUrl
                          : (!string.IsNullOrEmpty(fallbackPoster) ? fallbackPoster : (data.background_image ?? string.Empty)),
                Year = ExtractYear(data.date) ?? existing?.Year ?? string.Empty,
                Vote = !string.IsNullOrEmpty(data.vote) ? data.vote : (existing?.Vote ?? string.Empty),
                UpdatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Crew = (data.crew ?? Array.Empty<NtHelperRecord.Movies_Detail_RES.Crew>())
                    .Where(c => c != null && !string.IsNullOrWhiteSpace(c.name))
                    .Select(c => new IndexedCrew
                    {
                        TmdbId = c.tmdb_id ?? string.Empty,
                        Name = c.name ?? string.Empty,
                        Rule = c.rule,
                        PlayAs = c.play_as ?? string.Empty,
                        Avatar = c.avatar ?? string.Empty
                    }).ToList()
            };
            item.SetAnalysis(analysis, data.files == null || !data.files.All(LibraryAnalysis.Identified), existing);
            store.Media[key] = item;
            MarkDirty();
        }
    }

    public static void IndexTVSeriesDetail(NtHelperRecord.TVSeries_Detail_RES.Data? data, string? fallbackPoster = null)
    {
        if (data == null || string.IsNullOrWhiteSpace(data.tmdb_id)) return;
        IndexSeries(data, fallbackPoster, LibraryAnalysis.ForSeries(data),
            data.seasons is not { Count: > 0 } || LibraryCatalog.PendingSeasons(data).Length > 0);
    }

    private static void IndexSeries(NtHelperRecord.TVSeries_Detail_RES.Data data, string? fallbackPoster,
        LibraryAnalysis analysis, bool partial)
    {
        var key = $"3:{data.tmdb_id}";
        var crewDict = new Dictionary<string, IndexedCrew>(StringComparer.OrdinalIgnoreCase);

        if (data.seasons != null)
        {
            foreach (var s in data.seasons)
            {
                if (s?.crew == null) continue;
                foreach (var c in s.crew)
                {
                    if (c == null || string.IsNullOrWhiteSpace(c.name)) continue;
                    string ck = !string.IsNullOrWhiteSpace(c.tmdb_id) ? $"id:{c.tmdb_id}" : $"name:{c.name}";
                    // A person can direct and act in the same series.
                    ck += ":" + c.rule;
                    if (!crewDict.ContainsKey(ck))
                    {
                        crewDict[ck] = new IndexedCrew
                        {
                            TmdbId = c.tmdb_id ?? string.Empty,
                            Name = c.name ?? string.Empty,
                            Rule = c.rule,
                            PlayAs = c.play_as ?? string.Empty,
                            Avatar = c.avatar ?? string.Empty
                        };
                    }
                }
            }
        }

        string? year = null;
        string? vote = null;
        if (data.seasons != null)
        {
            var firstSeason = data.seasons.FirstOrDefault(s => s != null);
            year = ExtractYear(firstSeason?.date);
            vote = firstSeason?.vote;
        }

        var store = GetStore();
        lock (StoreLock)
        {
            store.Media.TryGetValue(key, out var existing);
            var item = new IndexedMedia
            {
                TmdbId = data.tmdb_id,
                MediaType = 3,
                Title = !string.IsNullOrEmpty(data.name) ? data.name : (existing?.Title ?? string.Empty),
                PosterUrl = !string.IsNullOrEmpty(data.poster_image) ? data.poster_image
                          : (!string.IsNullOrEmpty(existing?.PosterUrl) ? existing!.PosterUrl
                          : (!string.IsNullOrEmpty(fallbackPoster) ? fallbackPoster : (data.background_image ?? string.Empty))),
                Year = year ?? existing?.Year ?? string.Empty,
                Vote = !string.IsNullOrEmpty(vote) ? vote : (existing?.Vote ?? string.Empty),
                UpdatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Crew = crewDict.Values.ToList()
            };
            item.SetAnalysis(analysis, partial, existing);
            store.Media[key] = item;
            MarkDirty();
        }
    }

    public static bool TryGetLibraryItem(int mediaType, string tmdbId, out IndexedMedia? media)
    {
        var store = GetStore();
        lock (StoreLock)
        {
            return store.Media.TryGetValue($"{mediaType}:{tmdbId}", out media);
        }
    }

    public static async Task<List<ActorWorkItem>> FindLibraryWorksForActorAsync(string? actorTmdbId, string actorName)
    {
        var resultMap = new Dictionary<string, ActorWorkItem>(StringComparer.Ordinal);
        // Copy references under the lock, then search crew lists off the UI
        // thread. Index updates replace records instead of editing crew lists.
        await Task.Run(() =>
        {
            var store = GetStore();
            IndexedMedia[] titles;
            lock (StoreLock) titles = store.Media.Values.ToArray();
            var name = actorName?.Trim();
            bool hasId = !string.IsNullOrWhiteSpace(actorTmdbId);
            foreach (var media in titles)
            {
                if (media.Crew == null || media.Crew.Count == 0) continue;
                var match = media.Crew.FirstOrDefault(c => c != null &&
                    ((hasId && string.Equals(c.TmdbId, actorTmdbId, StringComparison.Ordinal))
                    || (!string.IsNullOrEmpty(name) && string.Equals(c.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))));

                if (match != null)
                {
                    string key = $"{media.MediaType}:{media.TmdbId}";
                    string role = match.Rule == 1
                        ? "导演"
                        : (!string.IsNullOrWhiteSpace(match.PlayAs) ? $"饰 {match.PlayAs}" : "演员");

                    resultMap[key] = new ActorWorkItem
                    {
                        TmdbId = media.TmdbId,
                        MediaType = media.MediaType,
                        Title = media.Title,
                        PosterUrl = media.PosterUrl,
                        Year = media.Year,
                        Vote = media.Vote,
                        RoleText = role,
                        InLibrary = true,
                        SourceTag = "index"
                    };
                }
            }
        });

        // 2. Also query BaoMiHua's own library search API by actor name (some server versions index cast!)
        try
        {
            if (!string.IsNullOrWhiteSpace(actorName))
            {
                var searchRes = await NtHelper.Query_SearchVideo(actorName, 1, 30, new[] { 2, 3 }).ConfigureAwait(false);
                var list = searchRes?.data?.list;
                if (list != null)
                {
                    foreach (var s in list)
                    {
                        if (s == null || s.source != 0 || string.IsNullOrWhiteSpace(s.id)) continue;
                        if (s.media_type != 2 && s.media_type != 3) continue;
                        string key = $"{s.media_type}:{s.id}";
                        if (!resultMap.ContainsKey(key))
                        {
                            resultMap[key] = new ActorWorkItem
                            {
                                TmdbId = s.id,
                                MediaType = s.media_type,
                                Title = s.name ?? string.Empty,
                                PosterUrl = !string.IsNullOrEmpty(s.poster_image) ? s.poster_image! : (s.poster_image_fallback ?? string.Empty),
                                Year = s.release_year ?? string.Empty,
                                Vote = s.vote ?? string.Empty,
                                RoleText = "媒体库搜索匹配",
                                InLibrary = true,
                                SourceTag = "search"
                            };
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ModLog.Warn($"ActorIndexService: Query_SearchVideo fallback failed: {ex.Message}");
        }

        return resultMap.Values
            .OrderByDescending(x => x.SourceTag == "index")
            .ThenByDescending(x => x.Year, StringComparer.Ordinal)
            .ThenBy(x => x.Title, StringComparer.Ordinal)
            .ToList();
    }

    // Pull work only when a slot is available. A large library must not
    // allocate a waiting task and a cancellation callback per title.
    internal static Task ProcessDetailsAsync<T>(IEnumerable<T> items, CancellationToken ct,
        Func<T, CancellationToken, ValueTask> process) =>
        Parallel.ForEachAsync(items, new ParallelOptions
        {
            MaxDegreeOfParallelism = 3, CancellationToken = ct, TaskScheduler = TaskScheduler.Default
        }, process);

    public static async Task<(int totalInLibrary, int newlyIndexed)> ScanLibraryAsync(Action<string>? onProgress = null,
        CancellationToken ct = default, bool refreshLibrary = false)
    {
        if (Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0)
        {
            onProgress?.Invoke("正在扫描中，请稍候...");
            return (0, 0);
        }

        ScanContext.Value = true;
        int totalDiscovered = 0;
        int newlyIndexed = 0;
        int incomplete = 0;

        try
        {
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke("正在获取媒体库列表...");
            var targets = new List<(string albumName, string albumId, string albumType)>();

            try
            {
                var albumListRes = await NtHelper.Query_AlbumsList().ConfigureAwait(false);
                if (albumListRes?.data?.user_list != null)
                {
                    foreach (var a in albumListRes.data.user_list)
                    {
                        if (a == null) continue;
                        string at = a.album_type ?? string.Empty;
                        string aid = a.album_id ?? string.Empty;
                        if (at == "media" || aid is "movie" or "tv" or "tv_series" or "anime" or "documentary" or "tv_show")
                        {
                            targets.Add((string.IsNullOrWhiteSpace(a.album_name) ? aid : a.album_name, aid, at));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLog.Warn($"ScanLibraryAsync: Query_AlbumsList failed: {ex.Message}");
            }

            if (targets.Count == 0)
            {
                incomplete++;
                targets.Add(("movie", "movie", "media"));
                targets.Add(("tv", "tv", "media"));
                targets.Add(("anime", "anime", "media"));
                targets.Add(("documentary", "documentary", "media"));
                targets.Add(("tv_show", "tv_show", "media"));
            }

            var discovered = new Dictionary<string, (int mediaType, string tmdbId, string title, string poster, string year, string vote)>(StringComparer.Ordinal);

            foreach (var (albumName, albumId, albumType) in targets.Distinct())
            {
                if (ct.IsCancellationRequested) break;
                var pages = new HashSet<string>(StringComparer.Ordinal);
                for (int page = 1; ; page++)
                {
                    if (ct.IsCancellationRequested) break;
                    NtHelperRecord.Albums_RES? res = null;
                    try
                    {
                        res = await NtHelper.Query_Albums(albumName, albumId, albumType, page, 50).ConfigureAwait(false);
                    }
                    catch { incomplete++; break; }

                    var list = res?.data?.list;
                    if (list == null) { incomplete++; break; }
                    if (list.Count == 0) break;
                    // Some providers repeat a page instead of returning an empty final page.
                    string signature = string.Join("|", list.Select(i => $"{i?.type}:{i?.media_type}:{i?.tmdb_id}"));
                    if (!pages.Add(signature)) { incomplete++; break; }

                    foreach (var item in list)
                    {
                        if (item == null || string.IsNullOrWhiteSpace(item.tmdb_id)) continue;
                        int mtype = item.type != 0 ? item.type : item.media_type;
                        if (mtype != 2 && mtype != 3) continue;
                        string key = $"{mtype}:{item.tmdb_id}";
                        if (!discovered.ContainsKey(key))
                        {
                            string title = !string.IsNullOrEmpty(item.title) ? item.title : (item.name ?? string.Empty);
                            string poster = !string.IsNullOrEmpty(item.background_image) ? item.background_image : string.Empty;
                            discovered[key] = (mtype, item.tmdb_id, title, poster, ExtractYear(item.subtitle) ?? string.Empty, item.vote ?? string.Empty);
                        }
                    }

                    onProgress?.Invoke($"正在发现媒体库影片：已找到 {discovered.Count} 部...");
                    if (list.Count < 50) break;
                    if (res!.data!.count > 50 && (long)page * 50 >= res.data.count) break;
                    if (res.data.count <= 50 && page >= 20) { incomplete++; break; }
                }
            }

            totalDiscovered = discovered.Count;
            ct.ThrowIfCancellationRequested();
            var store = GetStore();
            var toFetch = new List<(int mediaType, string tmdbId, string title, string poster, string year, string vote)>();

            lock (StoreLock)
            {
                foreach (var kv in discovered)
                {
                    if (store.Media.TryGetValue(kv.Key, out var existing))
                    {
                        // Update poster/title if better
                        if (string.IsNullOrEmpty(existing.PosterUrl) && !string.IsNullOrEmpty(kv.Value.poster))
                        {
                            existing.PosterUrl = kv.Value.poster;
                            MarkDirty();
                        }
                        if (refreshLibrary || existing.Crew == null || existing.Crew.Count == 0)
                            toFetch.Add(kv.Value);
                    }
                    else
                    {
                        store.Media[kv.Key] = new IndexedMedia
                        {
                            TmdbId = kv.Value.tmdbId,
                            MediaType = kv.Value.mediaType,
                            Title = kv.Value.title,
                            PosterUrl = kv.Value.poster,
                            Year = kv.Value.year,
                            Vote = kv.Value.vote
                        };
                        MarkDirty();
                        toFetch.Add(kv.Value);
                    }
                }
            }

            ModLog.Info($"ScanLibraryAsync: discovered={totalDiscovered}, needCrewFetch={toFetch.Count}");

            int done = 0;
            await ProcessDetailsAsync(toFetch, ct, async (item, token) =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (item.mediaType == 2)
                    {
                        var detail = await NtHelper.Query_MoviesDetails(item.tmdbId).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (detail?.data?.tmdb_id == item.tmdbId)
                        {
                            IndexMovieDetail(detail.data, item.poster);
                            Interlocked.Increment(ref newlyIndexed);
                        }
                        else Interlocked.Increment(ref incomplete);
                    }
                    else if (item.mediaType == 3)
                    {
                        var detail = await NtHelper.Query_TVSeriesDetails(item.tmdbId).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (detail?.data?.tmdb_id == item.tmdbId)
                        {
                            if (refreshLibrary)
                            {
                                var result = await LibraryCatalog.InspectSeriesAsync(detail.data, async (id, season) =>
                                {
                                    await Task.Delay(120, token).ConfigureAwait(false);
                                    return await NtHelper.Query_TVSeriesSeasonEpisodeList(id, season).ConfigureAwait(false);
                                }, token).ConfigureAwait(false);
                                IndexSeries(detail.data, item.poster, result.Analysis, result.Partial);
                                if (result.Partial) Interlocked.Increment(ref incomplete);
                            }
                            else IndexTVSeriesDetail(detail.data, item.poster);
                            Interlocked.Increment(ref newlyIndexed);
                        }
                        else Interlocked.Increment(ref incomplete);
                    }
                    await Task.Delay(120, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref incomplete);
                    ModLog.Warn($"ScanLibraryAsync: detail fetch failed for {item.mediaType}:{item.tmdbId}: {ex.Message}");
                }
                finally
                {
                    int cur = Interlocked.Increment(ref done);
                    onProgress?.Invoke(refreshLibrary ? $"检查作品 {cur} / {toFetch.Count}" :
                        $"正在建立演员索引：{cur} / {toFetch.Count}（共 {totalDiscovered} 部影片）...");
                }
            }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string warning = incomplete > 0 ? " 部分目录或详情未完整返回。" : "";
            onProgress?.Invoke($"本次发现 {totalDiscovered} 部，更新 {newlyIndexed} 部详情。{warning}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            onProgress?.Invoke($"扫描已取消，已更新 {newlyIndexed} 部影片");
        }
        catch (Exception ex)
        {
            ModLog.Error("ScanLibraryAsync failed", ex);
            onProgress?.Invoke($"扫描失败：{ex.Message}");
        }
        finally
        {
            ScanContext.Value = false;
            try { await Task.Run(FlushPending).ConfigureAwait(false); }
            finally { Volatile.Write(ref _isScanning, 0); }
        }

        return (totalDiscovered, newlyIndexed);
    }

    public static async Task<(List<ActorWorkItem> items, string? error)> FetchTmdbCreditsAsync(string? personTmdbId, string actorName)
    {
        string apiKey = ModConfig.Current.TmdbApiKey?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(apiKey))
        {
            return (new List<ActorWorkItem>(), "NO_KEY");
        }

        string cacheKey = $"{personTmdbId}|{actorName}";
        if (TmdbCreditsCache.TryGetValue(cacheKey, out var cached))
        {
            // Refresh InLibrary flags against latest store
            foreach (var c in cached)
            {
                c.InLibrary = TryGetLibraryItem(c.MediaType, c.TmdbId, out _);
            }
            return (cached, null);
        }

        try
        {
            using var client = new FilmlyHttpClient { Timeout = TimeSpan.FromSeconds(15) };
            bool isBearer = apiKey.Length > 50 || apiKey.StartsWith("eyJ", StringComparison.Ordinal);

            HttpRequestMessage MakeReq(string pathAndQuery)
            {
                string sep = pathAndQuery.Contains('?') ? "&" : "?";
                string fullUrl = isBearer
                    ? $"https://api.themoviedb.org/3{pathAndQuery}"
                    : $"https://api.themoviedb.org/3{pathAndQuery}{sep}api_key={Uri.EscapeDataString(apiKey)}";
                var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
                if (isBearer)
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return req;
            }

            string pid = personTmdbId?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(pid) && !string.IsNullOrWhiteSpace(actorName))
            {
                using var sReq = MakeReq($"/search/person?query={Uri.EscapeDataString(actorName)}&language=zh-CN");
                using var sResp = await client.SendAsync(sReq).ConfigureAwait(false);
                if (sResp.IsSuccessStatusCode)
                {
                    var sJson = await sResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var sDoc = JsonDocument.Parse(sJson);
                    if (sDoc.RootElement.TryGetProperty("results", out var arr) && arr.GetArrayLength() > 0)
                    {
                        pid = arr[0].GetProperty("id").GetInt64().ToString();
                    }
                }
            }

            if (string.IsNullOrEmpty(pid))
            {
                return (new List<ActorWorkItem>(), "未能匹配到该演员的 TMDB ID");
            }

            using var cReq = MakeReq($"/person/{Uri.EscapeDataString(pid)}/combined_credits?language=zh-CN");
            using var cResp = await client.SendAsync(cReq).ConfigureAwait(false);
            if (!cResp.IsSuccessStatusCode)
            {
                return (new List<ActorWorkItem>(), $"TMDB 接口返回 HTTP {(int)cResp.StatusCode}（请检查 API Key 是否正确）");
            }

            string cJson = await cResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(cJson);

            var map = new Dictionary<string, ActorWorkItem>(StringComparer.Ordinal);

            void ParseArray(string propName, bool isCrew)
            {
                if (!doc.RootElement.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
                foreach (var el in arr.EnumerateArray())
                {
                    string mtypeStr = el.TryGetProperty("media_type", out var mt) ? (mt.GetString() ?? "") : "";
                    int mtype = mtypeStr == "movie" ? 2 : (mtypeStr == "tv" ? 3 : 0);
                    if (mtype == 0) continue;

                    if (isCrew)
                    {
                        string job = el.TryGetProperty("job", out var jb) ? (jb.GetString() ?? "") : "";
                        if (!string.Equals(job, "Director", StringComparison.OrdinalIgnoreCase)) continue;
                    }

                    string id = el.TryGetProperty("id", out var idEl) ? idEl.GetInt64().ToString() : "";
                    if (string.IsNullOrEmpty(id)) continue;

                    string title = mtype == 2
                        ? (el.TryGetProperty("title", out var t1) ? t1.GetString() : null) ?? ""
                        : (el.TryGetProperty("name", out var t2) ? t2.GetString() : null) ?? "";
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    string date = mtype == 2
                        ? (el.TryGetProperty("release_date", out var d1) ? d1.GetString() : null) ?? ""
                        : (el.TryGetProperty("first_air_date", out var d2) ? d2.GetString() : null) ?? "";

                    string posterPath = el.TryGetProperty("poster_path", out var pp) ? (pp.GetString() ?? "") : "";
                    string posterUrl = !string.IsNullOrEmpty(posterPath) ? $"https://image.tmdb.org/t/p/w342{posterPath}" : "";

                    double voteAvg = el.TryGetProperty("vote_average", out var va) && va.ValueKind == JsonValueKind.Number ? va.GetDouble() : 0;
                    double pop = el.TryGetProperty("popularity", out var popEl) && popEl.ValueKind == JsonValueKind.Number ? popEl.GetDouble() : 0;

                    string roleText = isCrew
                        ? "导演"
                        : (el.TryGetProperty("character", out var ch) && !string.IsNullOrWhiteSpace(ch.GetString()) ? $"饰 {ch.GetString()}" : "演员");

                    string key = $"{mtype}:{id}";
                    bool inLib = TryGetLibraryItem(mtype, id, out var libItem);
                    if (inLib && libItem != null && !string.IsNullOrEmpty(libItem.PosterUrl))
                    {
                        posterUrl = libItem.PosterUrl;
                    }

                    if (!map.ContainsKey(key))
                    {
                        map[key] = new ActorWorkItem
                        {
                            TmdbId = id,
                            MediaType = mtype,
                            Title = title,
                            PosterUrl = posterUrl,
                            Year = ExtractYear(date) ?? string.Empty,
                            Vote = voteAvg > 0 ? voteAvg.ToString("F1") : string.Empty,
                            RoleText = roleText,
                            InLibrary = inLib,
                            Popularity = pop,
                            SourceTag = "tmdb"
                        };
                    }
                }
            }

            ParseArray("cast", isCrew: false);
            ParseArray("crew", isCrew: true);

            var sorted = map.Values
                .OrderByDescending(x => x.InLibrary)
                .ThenByDescending(x => x.Popularity)
                .ThenByDescending(x => x.Year, StringComparer.Ordinal)
                .Take(60)
                .ToList();

            TmdbCreditsCache[cacheKey] = sorted;
            return (sorted, null);
        }
        catch (Exception ex)
        {
            ModLog.Warn($"FetchTmdbCreditsAsync failed: {ex.Message}");
            return (new List<ActorWorkItem>(), $"请求 TMDB 失败：{ex.Message}");
        }
    }

    private static string? ExtractYear(string? dateStr)
    {
        if (string.IsNullOrWhiteSpace(dateStr)) return null;
        string s = dateStr.Trim();
        return s.Length >= 4 ? s[..4] : s;
    }
}
