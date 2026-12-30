using Filmly.Helpers;
using VideoPage = Filmly.Helpers.NtHelperRecord.Search_Video_RES;

namespace BaoMiHuaPlus.Services;

internal static class DriveSearch
{
    private const int Limit = 200, PageSize = 50, PageLimit = 10, EntryLimit = 50000;
    private static readonly SemaphoreSlim FolderWorker = new(1, 1);
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".ts", ".mts", ".m2ts",
        ".mpg", ".mpeg", ".mpe", ".vob", ".rm", ".rmvb", ".asf", ".3gp", ".3g2", ".f4v", ".ogv", ".divx"
    };

    internal delegate Task<VideoPage?> ReadPage(string text, int page, int size, int[] types);

    internal static Task<SearchBatch> FindAsync(string root, SearchQuery query, CancellationToken ct) =>
        FindAsync(root, query, ct, static async (text, page, size, types) =>
            await NtHelper.Query_SearchVideo(text, page, size, types).ConfigureAwait(false));

    // The two scopes are exclusive. A disconnected mount must never cause a
    // filename typed for a local search to be sent to the client's service.
    internal static async Task<SearchBatch> FindAsync(string root, SearchQuery query, CancellationToken ct, ReadPage read)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query.Text)) return new([], "请输入文件名");
        if (query.Type is not (0 or 1) || query.Field is not (SearchField.All or SearchField.Title) ||
            !string.IsNullOrWhiteSpace(query.Year))
            return new([], "文件名搜索不适用当前筛选条件");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        string text = query.Text.Trim();
        var matches = SearchMatcher.FilePredicate(text);
        if (string.IsNullOrEmpty(root))
            return await SearchClientAsync(text, matches, read, token, ct).ConfigureAwait(false);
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

    private static async Task<SearchBatch> SearchClientAsync(string text, Func<string, bool> matches,
        ReadPage read, CancellationToken token, CancellationToken caller)
    {
        var results = new List<SearchHit>();
        var seen = new HashSet<(string? Drive, string? User, string? Volume, string? File, string Path)>();
        int scanned = 0;
        bool omitted = false;
        SearchBatch Finish(string? warning = null) => new(results.ToArray(),
            "客户端可见视频 · " + (warning ?? (omitted ? "部分条目没有可核实的文件名" : "仅匹配返回的文件名")),
            warning != null || omitted);
        try
        {
            for (int page = 1; page <= PageLimit; page++)
            {
                token.ThrowIfCancellationRequested();
                var response = await read(text, page, PageSize, [1, 2, 3]).WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (response == null || response.code is not (0 or 200) || response.data?.list is not { } items)
                    return Finish("查询未完成，请检查客户端登录和连接");
                if (items.Count == 0)
                    return Finish(response.data.total_count > scanned ? "客户端未返回全部结果" : null);
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (item == null || item.source != 0 || item.media_type is not (1 or 2 or 3)) continue;
                    // A work title, even one ending in .mp4, is not a filename.
                    var file = item.file;
                    var location = file?.drive_path_info;
                    string? path = location?.file_path;
                    if (file == null || location == null || string.IsNullOrWhiteSpace(path) ||
                        path.Any(char.IsControl) || path.Contains("://", StringComparison.Ordinal) || path.Contains('?'))
                    {
                        omitted = true;
                        continue;
                    }
                    string name = Path.GetFileName(path);
                    if (!VideoExtensions.Contains(Path.GetExtension(name)) || !matches(name)) continue;
                    if (!seen.Add((location.drive_type, location.drive_user_id, location.drive_id,
                        location.file_id ?? file.id, path))) continue;
                    results.Add(new(SearchSource.Drive, 1, name, FilePath: path,
                        Bytes: file.size is > 0 and <= long.MaxValue ? (long)file.size : null, Match: "客户端文件名"));
                    if (results.Count == Limit) return Finish($"已达到 {Limit} 条上限");
                }
                scanned += items.Count;
                if (response.data.total_count > 0 ? scanned >= response.data.total_count : items.Count < PageSize)
                    return Finish();
            }
            return Finish($"仅查询前 {PageLimit} 页");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Finish("客户端查询超时"); }
        catch (Exception) { return Finish("查询中断，请检查客户端登录和连接"); }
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
