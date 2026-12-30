using Filmly.Helpers;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;
using Movie = Filmly.Helpers.NtHelperRecord.Movies_Detail_RES;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;
using VideoPage = Filmly.Helpers.NtHelperRecord.Search_Video_RES;

namespace BaoMiHuaPlus.Services;

internal static class DriveSearch
{
    private const int Limit = 200, PageSize = 30, PageLimit = 10, DetailLimit = 5, EntryLimit = 50000;
    private static readonly AsyncLocal<bool> DetailRequest = new();
    internal static bool IsDetailRequest => DetailRequest.Value;
    private static readonly SemaphoreSlim FolderWorker = new(1, 1);
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".ts", ".mts", ".m2ts",
        ".mpg", ".mpeg", ".mpe", ".vob", ".rm", ".rmvb", ".asf", ".3gp", ".3g2", ".f4v", ".ogv", ".divx"
    };

    internal delegate Task<VideoPage?> ReadPage(string text, int page, int size, int[] types);
    private readonly record struct Lookup(int Type, string Id, string Title, int Season = 0, string? SeasonId = null);
    private readonly record struct RowKey(int Source, int Type, string? Id, string? Name, string? FileId,
        string? Drive, string? User, string? Volume, string? Path);

    private static RowKey Identity(VideoPage.SearchVideoInfo? item)
    {
        var location = item?.file?.drive_path_info;
        return new(item?.source ?? -1, item?.media_type ?? -1, item?.id, item?.name, location?.file_id ?? item?.file?.id,
            location?.drive_type, location?.drive_user_id, location?.drive_id, location?.file_path);
    }

    internal static Task<SearchBatch> FindAsync(string root, SearchQuery query, CancellationToken ct) =>
        FindAsync(root, query, ct, static async (text, page, size, types) =>
            await NtHelper.Query_SearchVideo(text, page, size, types).ConfigureAwait(false),
            static async id => await NtHelper.Query_MoviesDetails(id).ConfigureAwait(false),
            static async id => await NtHelper.Query_TVSeriesDetails(id).ConfigureAwait(false),
            static async (id, index) => await NtHelper.Query_TVSeriesSeasonEpisodeList(id, index).ConfigureAwait(false));

    // The two scopes are exclusive. A disconnected mount must never cause a
    // filename typed for a local search to be sent to the client's service.
    internal static async Task<SearchBatch> FindAsync(string root, SearchQuery query, CancellationToken ct, ReadPage read,
        Func<string, Task<Movie?>>? movie = null, Func<string, Task<Series?>>? series = null,
        Func<string, int, Task<Series?>>? season = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query.Text)) return new([], "请输入文件名");
        if (query.LocalOnly || query.Type is not (0 or 1) || query.Field is not (SearchField.All or SearchField.Title) ||
            !string.IsNullOrWhiteSpace(query.Year))
            return new([], "文件名搜索不适用当前筛选条件");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        string text = query.Text.Trim();
        var matches = SearchMatcher.FilePredicate(text);
        if (string.IsNullOrEmpty(root))
            return await SearchClientAsync(text, matches, query.IncludeLinkedFiles, read, movie, series, season,
                token, ct).ConfigureAwait(false);
        try
        {
            // An unavailable network share may block inside a single OS call.
            // Stop waiting promptly and never queue multiple blocked workers.
            return await SearchFolderAsync(root, matches, token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new([], "挂载目录响应超时，请检查连接或选择更小的目录", true);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return new([], "无法读取所选目录，请检查路径、挂载状态和权限", true);
        }
    }

    private static bool SafeClientPath(string path)
    {
        if (path.Any(c => char.IsControl(c) || c is '?' or '#' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') ||
            path.Split('/', '\\').Any(part => part is "." or "..") ||
            path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        // Allow a normal drive prefix but no URI schemes or alternate streams.
        int colon = path.IndexOf(':');
        return colon < 0 || (colon == 1 && char.IsAsciiLetter(path[0]) && path.Length > 2 &&
            path[2] is '/' or '\\' && !path.Contains("://", StringComparison.Ordinal) && path.LastIndexOf(':') == 1);
    }

    private static bool TryClientName(string path, Func<string, bool> matches, out string name, out bool direct)
    {
        name = "";
        direct = false;
        if (!SafeClientPath(path)) return false;
        string decoded = path.Contains('%') ? Uri.UnescapeDataString(path) : path;
        // Never let a decoded separator change the segment being searched.
        // Check a second layer for hidden URLs/controls but never use it for a match.
        static int Separators(string s) => s.Count(c => c is '/' or '\\');
        if (decoded != path)
        {
            if (!SafeClientPath(decoded) || Separators(path) != Separators(decoded)) return false;
            if (decoded.Contains('%'))
            {
                string probe = Uri.UnescapeDataString(decoded);
                if (!SafeClientPath(probe) || Separators(decoded) != Separators(probe)) return false;
            }
        }

        string literal = Path.GetFileName(path);
        // The provider may return literal '%' text. Prefer the unmodified
        // name and only use one decoded spelling as a fallback for matching.
        static bool Video(string s) => VideoExtensions.Contains(Path.GetExtension(s)) &&
            !string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(s));
        if (Video(literal))
        {
            name = literal;
            direct = matches(literal);
        }
        if (!direct && decoded != path)
        {
            string alternative = Path.GetFileName(decoded);
            if (Video(alternative))
            {
                direct = matches(alternative);
                if (direct || name.Length == 0) name = alternative;
            }
        }
        return name.Length != 0;
    }

    private static async Task<SearchBatch> SearchClientAsync(string text, Func<string, bool> matches, bool includeLinked,
        ReadPage read, Func<string, Task<Movie?>>? movie, Func<string, Task<Series?>>? series,
        Func<string, int, Task<Series?>>? season, CancellationToken token, CancellationToken caller)
    {
        var results = new List<SearchHit>();
        var related = new List<SearchHit>();
        var seen = new HashSet<(string? Drive, string? User, string? Volume, string? File, string Path)>();
        var details = new Dictionary<(int Type, string Id), string>();
        var warnings = new HashSet<string>();
        bool omitted = false;
        string LinkedTitle(string? name) => includeLinked && !string.IsNullOrWhiteSpace(name) &&
            !name.Any(char.IsControl) && !name.Contains("://", StringComparison.Ordinal) && matches(name)
                ? name.Trim() : "";
        void AddFile(MediaFile? file, string title)
        {
            token.ThrowIfCancellationRequested();
            var location = file?.drive_path_info;
            string? path = location?.file_path;
            if (file == null || location == null || string.IsNullOrWhiteSpace(path) ||
                !TryClientName(path, matches, out var name, out bool direct))
            {
                omitted = true;
                return;
            }
            if (!direct && (title.Length == 0 || results.Count + related.Count == Limit)) return;
            if (!seen.Add((location.drive_type, location.drive_user_id, location.drive_id, location.file_id ?? file.id, path))) return;
            // Even a large associated series cannot displace filename matches.
            if (results.Count + related.Count == Limit) related.RemoveAt(related.Count - 1);
            (direct ? results : related).Add(new(SearchSource.Drive, 1, name, FilePath: path,
                Bytes: file.size is > 0 and <= long.MaxValue ? (long)file.size : null,
                Match: direct ? "客户端文件名" : "关联作品", LinkedTitle: direct ? "" : title));
        }

        SearchBatch Finish()
        {
            caller.ThrowIfCancellationRequested();
            int count = results.Count + related.Count;
            if (count == Limit) warnings.Add($"已达到 {Limit} 条上限");
            if (omitted) warnings.Add("已略过无法核实视频文件名的条目");
            string status = includeLinked ? $"文件名 {results.Count} 项，关联作品 {related.Count} 项" : "仅按文件名匹配";
            if (count == 0)
                status = includeLinked ? "未返回匹配的文件或关联视频，可切换到挂载目录"
                    : "未返回匹配的视频文件名，可勾选「关联作品」再搜或切换到挂载目录";
            if (warnings.Count > 0) status += " · " + string.Join("，", warnings);
            return new([.. results, .. related], "客户端可见视频 · " + status, warnings.Count > 0);
        }

        // 1.2.6 rejects a mixed [1, 2, 3] request. Alternate the two
        // independently paged groups so neither can consume the entire budget.
        var pages = new Queue<(bool Works, int Number, int Scanned)>();
        var seenPages = new List<(bool Works, RowKey[] Keys)>();
        pages.Enqueue((false, 1, 0));
        pages.Enqueue((true, 1, 0));
        var requestTimeout = TimeSpan.FromSeconds(4);
        try
        {
            for (int i = 0; i < PageLimit && pages.TryDequeue(out var page); i++)
            {
                token.ThrowIfCancellationRequested();
                string scope = page.Works ? "影视作品" : "其他视频";
                VideoPage? response;
                try
                {
                    response = await read(text, page.Number, PageSize, page.Works ? [2, 3] : [1])
                        .WaitAsync(requestTimeout, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (TimeoutException) { warnings.Add(scope + "查询超时"); continue; }
                catch (Exception) { warnings.Add(scope + "查询中断"); continue; }
                token.ThrowIfCancellationRequested();
                if (response != null && response.code is not (0 or 200))
                {
                    warnings.Add($"{scope}返回码 {response.code}");
                    continue;
                }
                if (response?.data?.list is not { } items)
                {
                    warnings.Add(scope + "未返回列表");
                    continue;
                }
                if (items.Count == 0)
                {
                    if (response.data.total_count > page.Scanned) warnings.Add(scope + "未返回全部结果");
                    continue;
                }
                // Some providers return a previous page past their last page.
                // Retire only that group and preserve the other group's budget.
                var keys = items.Select(Identity).ToArray();
                if (seenPages.Any(p => p.Works == page.Works && p.Keys.SequenceEqual(keys)))
                {
                    warnings.Add(scope + "重复返回同一页，已停止该组翻页");
                    continue;
                }
                seenPages.Add((page.Works, keys));
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (item == null || item.source != 0 ||
                        (page.Works ? item.media_type is not (2 or 3) : item.media_type != 1)) continue;
                    // A work title, even one ending in .mp4, is not a filename.
                    string title = page.Works ? LinkedTitle(item.name) : "";
                    if (page.Works && string.IsNullOrWhiteSpace(item.file?.drive_path_info?.file_path) &&
                        LibraryCatalog.ValidKey($"{item.media_type}:{item.id}"))
                    {
                        var key = (item.media_type, item.id);
                        if (!details.TryAdd(key, title) && title.Length > 0) details[key] = title;
                        continue;
                    }
                    AddFile(item.file, title);
                    if (results.Count == Limit) return Finish();
                }
                int scanned = page.Scanned + items.Count;
                if (response.data.total_count > 0 ? scanned < response.data.total_count : items.Count >= PageSize)
                    pages.Enqueue((page.Works, page.Number + 1, scanned));
            }
            if (pages.Count > 0) warnings.Add($"两组共查询前 {PageLimit} 页");

            // Favor exact title evidence in linked mode. Distinct works take
            // priority over season supplements, sharing the same five calls.
            if (details.Count > DetailLimit) warnings.Add($"仅补查 {DetailLimit} 部作品");
            var pending = new Queue<Lookup>(details.OrderByDescending(pair => pair.Value.Length > 0)
                .Take(DetailLimit).Select(pair => new Lookup(pair.Key.Type, pair.Key.Id, pair.Value)));
            for (int used = 0; used < DetailLimit && pending.TryDequeue(out var request); used++)
            {
                token.ThrowIfCancellationRequested();
                var (type, id, title, index, seasonId) = request;
                DetailRequest.Value = true;
                try
                {
                    IEnumerable<MediaFile> files;
                    bool supplementPending = false;
                    if (type == 2 && movie != null)
                    {
                        var detail = await movie(id).WaitAsync(requestTimeout, token).ConfigureAwait(false);
                        if (detail != null && detail.code is not (0 or 200))
                        {
                            warnings.Add($"电影详情返回码 {detail.code}");
                            continue;
                        }
                        if (detail?.data?.tmdb_id != id) { omitted = true; continue; }
                        if (title.Length == 0) title = LinkedTitle(detail.data.name);
                        files = detail.data.files ?? [];
                    }
                    else if (type == 3 && series != null)
                    {
                        var fetch = index == 0 ? series(id) : season!(id, index);
                        var detail = await fetch.WaitAsync(requestTimeout, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (detail != null && detail.code is not (0 or 200))
                        {
                            warnings.Add($"剧集详情返回码 {detail.code}");
                            continue;
                        }
                        if (detail?.data?.tmdb_id != id) { omitted = true; continue; }
                        var data = detail.data;
                        var seasons = (data.seasons ?? []).Where(s => s != null);
                        if (index > 0)
                        {
                            // Only accept the requested season under the confirmed
                            // series. Reject conflicting season IDs even at the same index.
                            seasons = seasons.Where(s => s.index == index && (string.IsNullOrEmpty(seasonId) ||
                                string.IsNullOrEmpty(s.tmdb_id) || s.tmdb_id == seasonId));
                        }
                        else
                        {
                            if (title.Length == 0) title = LinkedTitle(data.name);
                            foreach (int number in LibraryCatalog.PendingSeasons(data))
                            {
                                token.ThrowIfCancellationRequested();
                                if (title.Length == 0 || season == null || used + 1 + pending.Count >= DetailLimit)
                                {
                                    warnings.Add("部分季未补查");
                                    break;
                                }
                                var ids = seasons.Where(s => s.index == number).Select(s => s.tmdb_id)
                                    .Where(value => !string.IsNullOrWhiteSpace(value) && value != "0")
                                    .Distinct(StringComparer.Ordinal).Take(2).ToArray();
                                if (ids.Length > 1) { warnings.Add("季编号存在冲突"); continue; }
                                pending.Enqueue(new(3, id, title, number, ids.FirstOrDefault()));
                                supplementPending = true;
                            }
                        }
                        files = seasons.SelectMany(s => s?.versions ?? [])
                            .SelectMany(v => v?.episodes ?? []).SelectMany(e => e?.files ?? []);
                    }
                    else { omitted = true; continue; }
                    bool found = false;
                    foreach (var file in files)
                    {
                        found = true;
                        AddFile(file, title);
                        if (results.Count == Limit) return Finish();
                    }
                    if (!found && !supplementPending) omitted = true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (TimeoutException) { warnings.Add("作品详情超时"); }
                catch (Exception) { warnings.Add("作品详情查询中断"); }
                finally { DetailRequest.Value = false; }
            }
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { warnings.Add("客户端查询超时"); }
        return Finish();
    }

    private static async Task<SearchBatch> SearchFolderAsync(string path, Func<string, bool> matches, CancellationToken token)
    {
        await FolderWorker.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => ScanFolder(path, matches, token), token).ConfigureAwait(false); }
        finally { FolderWorker.Release(); }
    }

    private static bool IsPathError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static SearchBatch ScanFolder(string path, Func<string, bool> matches, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || path.Replace('/', '\\').StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.Replace('/', '\\').StartsWith(@"\\.\", StringComparison.Ordinal))
            return new([], "请选择有效的绝对目录路径", true);
        var root = new DirectoryInfo(path);
        string prefix = Path.EndsInDirectorySeparator(root.FullName) ? root.FullName : root.FullName + Path.DirectorySeparatorChar;
        var ancestors = new Stack<DirectoryInfo>();
        for (DirectoryInfo? part = root; part != null; part = part.Parent) ancestors.Push(part);
        foreach (var part in ancestors)
        {
            token.ThrowIfCancellationRequested();
            if (!part.Exists) return new([], "目录不可用，请检查挂载状态和读取权限", true);
            if (IsLink(part)) return new([], "所选目录或上级目录为链接，请选择实际目录", true);
        }

        var results = new List<SearchHit>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        int examined = 0, skipped = 0;
        SearchBatch Finish(string? warning = null) => new(results.ToArray(),
            "所选目录 · " + (warning ?? (skipped == 0 ? "仅匹配视频文件名" : "已跳过链接或不可读取的条目")),
            warning != null || skipped > 0);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                directory.Refresh();
                if (!directory.Exists || IsLink(directory)) { skipped++; continue; }
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++examined > EntryLimit) return Finish($"仅检查前 {EntryLimit} 个目录项");
                    try
                    {
                        if (!item.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || IsLink(item))
                        {
                            skipped++;
                            continue;
                        }
                        if (item is DirectoryInfo subfolder) pending.Push(subfolder);
                        else if (item is FileInfo file && VideoExtensions.Contains(file.Extension) && matches(file.Name))
                        {
                            results.Add(new(SearchSource.Drive, 1, file.Name, FilePath: file.FullName,
                                Bytes: file.Length, Match: "挂载目录文件名"));
                            if (results.Count == Limit) return Finish($"已达到 {Limit} 条上限");
                        }
                    }
                    catch (Exception ex) when (IsPathError(ex)) { skipped++; }
                }
            }
            catch (Exception ex) when (IsPathError(ex)) { skipped++; }
        }
        return Finish();
    }
}
