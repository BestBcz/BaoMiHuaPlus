using System.Globalization;
using Filmly.Helpers;
using Video = Filmly.Helpers.NtHelperRecord.Search_Video_RES.SearchVideoInfo;

namespace BaoMiHuaPlus.Services;

[Flags]
internal enum StorageKind { Unknown = 0, Local = 1, Cloud = 2, Network = 4 }

// A library hit and the location of the underlying file are independent.
// Store only coarse labels, never paths, credentials or provider account IDs.
internal static class LibrarySearch
{
    internal static StorageKind StorageOf(string? drive) => drive?.Trim().ToLowerInvariant() switch
    {
        "local" => StorageKind.Local,
        "baidudrive" or "m115drive" or "m123drive" or "alidrive" or "m139drive" or
            "m189drive" or "guangya" or "wopan" => StorageKind.Cloud,
        "smb" or "webdav" => StorageKind.Network,
        _ => StorageKind.Unknown
    };

    internal static string StorageLabel(StorageKind kind)
    {
        List<string> labels = [];
        if (kind.HasFlag(StorageKind.Local)) labels.Add("本地");
        if (kind.HasFlag(StorageKind.Cloud)) labels.Add("网盘");
        if (kind.HasFlag(StorageKind.Network)) labels.Add("网络共享");
        return labels.Count == 0 ? "媒体库" : string.Join(" / ", labels);
    }

    internal static SearchHit[] Snapshot(CancellationToken ct) =>
        SearchMatcher.Build(ActorIndexService.SearchSnapshot(), ModConfig.Current.FavoriteSnapshot(), ct);

    internal sealed record Page(Video[] Items, bool More, string Error = "");
    internal const int Size = 30;
    internal static bool CanQuery(SearchQuery query) => !query.LocalOnly &&
        query.Field is SearchField.All or SearchField.Title && query.Text.EnumerateRunes().Any(System.Text.Rune.IsLetterOrDigit);

    // Match 1.2.8's own 媒体库 / 其他 requests. No drive enumeration, detail lookups or TMDB calls.
    internal static async Task<Page> RequestAsync(string title, int number, bool other, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(title)) return new([], false);
        try
        {
            var response = await NtHelper.Query_SearchVideo(title, number, Size, other ? [1] : [2, 3])
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            ct.ThrowIfCancellationRequested();
            if (response is not { code: 0, data: { } data }) return new([], false, "媒体库暂时不可用");
            var items = data.list?.Where(v => v != null && v.credentials_id == null &&
                (other ? v.media_type == 1 : v.media_type is 2 or 3) &&
                !string.IsNullOrWhiteSpace(v.id) && !string.IsNullOrWhiteSpace(v.name)).ToArray() ?? [];
            return new(items, data.list is { Count: > 0 } && (long)number * Size < data.total_count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException) { return new([], false, "媒体库响应超时"); }
        catch (Exception ex)
        {
            ModLog.Warn($"Library query unavailable ({ex.GetType().Name})");
            return new([], false, "媒体库暂时不可用");
        }
    }

    internal static SearchHit[] Merge(SearchHit[] index, IEnumerable<Video> videos,
        IReadOnlyDictionary<string, LibraryFavorite> favorites, CancellationToken ct)
    {
        var map = new Dictionary<string, SearchHit>(StringComparer.Ordinal);
        foreach (var hit in index) map[hit.Key] = hit;
        foreach (var v in videos)
        {
            ct.ThrowIfCancellationRequested();
            var key = $"{v.media_type}:{v.id}";
            map.TryGetValue(key, out var known);
            string title = v.name, year = string.IsNullOrWhiteSpace(v.release_year) ? known?.Year ?? "" : v.release_year;
            if (year.Length > 4 && year.Take(4).All(char.IsAsciiDigit)) year = year[..4];
            string poster = !string.IsNullOrEmpty(v.poster_image) ? v.poster_image :
                !string.IsNullOrEmpty(v.poster_image_fallback) ? v.poster_image_fallback : known?.Poster ?? "";
            string vote = string.IsNullOrWhiteSpace(v.vote) ? known?.Vote ?? "" : v.vote;
            var entry = new LibraryEntry(v.media_type, v.id, title, year, poster, vote, known?.Entry?.Analysis,
                known?.Entry?.CheckedAt ?? 0, known?.Entry?.Partial ?? false);
            var quality = PosterFacts.Quality(v.file);
            if (quality is "8K" or "4K" or "1440p" or "1080p" or "720p")
            {
                var analysis = entry.Analysis ?? new LibraryAnalysis(1, 0, 0, 0, []);
                entry = entry with { Analysis = analysis with { Qualities = (analysis.Qualities ?? []).Union([quality]).ToArray() } };
            }
            map[key] = new(v.media_type, title, v.id, year, poster, vote, known?.Directors, known?.Actors,
                entry, favorites.GetValueOrDefault(key), Native: v);
        }
        return map.Values.ToArray();
    }

    internal static double Rating(SearchHit hit) =>
        double.TryParse(hit.Vote, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        value is > 0 and <= 10 ? value : 0;

    private static readonly string[] Resolutions = ["8K", "4K", "1440p", "1080p", "720p"];

    internal static string Quality(SearchHit hit, string filter)
    {
        if (hit.Entry?.Analysis?.Qualities is not { Length: > 0 } measured) return "";
        if (measured.Contains(filter)) return filter;
        return Resolutions.FirstOrDefault(measured.Contains) ?? "";
    }

    internal static SearchHit[] Sort(SearchHit[] hits, SearchSort sort) => sort switch
    {
        SearchSort.Newest => hits.OrderByDescending(h => h.Year, StringComparer.Ordinal).ToArray(),
        SearchSort.Oldest => hits.OrderBy(h => h.Year.Length == 0).ThenBy(h => h.Year, StringComparer.Ordinal).ToArray(),
        SearchSort.Title => hits.OrderBy(h => h.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(),
        SearchSort.Rating => hits.OrderByDescending(Rating).ToArray(),
        SearchSort.FavoriteFirst => hits.OrderByDescending(h => h.Favorite != null).ToArray(),
        _ => hits
    };
}
