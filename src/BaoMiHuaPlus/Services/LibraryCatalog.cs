using System.Globalization;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;

namespace BaoMiHuaPlus.Services;

internal sealed record LibraryFavorite(string Folder, string[] Tags)
{
    internal bool IsValid => Folder is { Length: <= 32 } && !Folder.Any(char.IsControl) &&
        Tags is { Length: <= 12 } && Tags.All(t => !string.IsNullOrWhiteSpace(t) && t.Length <= 24 && !t.Any(char.IsControl));

    internal static LibraryFavorite Parse(string folder, string tags) => new(folder.Trim(),
        tags.Split(new[] { ',', '，', '、' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
}

internal enum LibraryFilter { All, Movies, Series, Favorites, Versions, Duplicates, Gaps, Unchecked }

internal sealed record LibraryEntry(int Type, string Id, string Title, string Year, string Poster, string Vote,
    LibraryAnalysis? Analysis, long CheckedAt, bool Partial)
{
    internal string Key => $"{Type}:{Id}";
    internal string Label => string.IsNullOrWhiteSpace(Title) ? $"TMDB {Id}" : Title;
}

internal static class LibraryCatalog
{
    // Only pair entries when the index or favorites change. Searching never
    // locks the configuration or formats a new key for each item.
    internal readonly record struct Row(LibraryEntry Item, LibraryFavorite? Favorite);

    internal static Row[] Rows(LibraryEntry[] items, IReadOnlyDictionary<string, LibraryFavorite> favorites)
    {
        var rows = new Row[items.Length];
        for (int i = 0; i < items.Length; i++)
            rows[i] = new(items[i], favorites.Count == 0 ? null : favorites.GetValueOrDefault(items[i].Key));
        return rows;
    }

    internal static Row[] Filter(Row[] rows, LibraryFilter filter, string query,
        string? folder = null, string? tag = null) =>
        filter == LibraryFilter.All && query.Length == 0 && folder == null && tag == null
            ? rows
            : Array.FindAll(rows, row => Matches(row.Item, row.Favorite, filter, query, folder, tag));

    internal static bool ValidKey(string key) => key is { Length: >= 3 and <= 21 } &&
        key[0] is '2' or '3' && key[1] == ':' && key[2] != '0' &&
        long.TryParse(key.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;

    internal static bool Matches(LibraryEntry item, LibraryFavorite? favorite, LibraryFilter filter,
        string search, string? folder = null, string? tag = null)
    {
        if (folder != null && !string.Equals(folder, favorite?.Folder, StringComparison.OrdinalIgnoreCase)) return false;
        if (tag != null && favorite?.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) != true) return false;
        bool include = filter switch
        {
            LibraryFilter.Movies => item.Type == 2,
            LibraryFilter.Series => item.Type == 3,
            LibraryFilter.Favorites => favorite != null,
            LibraryFilter.Versions => item.Analysis?.VersionGroups > 0,
            LibraryFilter.Duplicates => item.Analysis?.DuplicateGroups > 0,
            LibraryFilter.Gaps => item.Analysis?.MissingCount > 0,
            LibraryFilter.Unchecked => item.Partial || item.Analysis == null,
            _ => true
        };
        if (!include) return false;
        if (search.Length == 0 || item.Title?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
            item.Year?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
            item.Id.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        if (favorite == null) return false;
        if (favorite.Folder.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string value in favorite.Tags)
            if (value.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool Loaded(Series.Seasons season) =>
        season.versions is { Count: > 0 } && season.versions.All(LoadedVersion);

    private static bool LoadedVersion(Series.Versions? version)
    {
        if (version?.episodes is not { Count: > 0 }) return false;
        var found = new HashSet<int>();
        foreach (var episode in version.episodes)
        {
            if (episode is not { index: > 0, files: not null } || !episode.files.All(LibraryAnalysis.Identified))
                return false;
            if (episode.files.Count > 0) found.Add(episode.index);
        }
        return found.Count > 0 && (version.matched_episode_count == 0 || version.matched_episode_count == found.Count);
    }

    internal static int[] PendingSeasons(Series.Data data)
    {
        var loaded = (data.seasons ?? []).Where(s => s != null).GroupBy(s => s.index)
            .Where(g => g.All(Loaded)).Select(g => g.Key).ToHashSet();
        return (data.season_index_list ?? []).Concat((data.seasons ?? []).Where(s => s != null).Select(s => s.index))
            .Where(index => index > 0 && !loaded.Contains(index)).Distinct().Order().ToArray();
    }

    // Only an explicit library refresh requests lazy season directories. Do not
    // mutate the shared client DTO or treat failed requests as missing episodes.
    internal static async Task<(LibraryAnalysis Analysis, bool Partial)> InspectSeriesAsync(Series.Data data,
        Func<string, int, Task<Series?>> load, CancellationToken cancellation)
    {
        var seasons = (data.seasons ?? []).Where(s => s != null).ToList();
        bool partial = false;
        foreach (int index in PendingSeasons(data))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var result = await load(data.tmdb_id, index).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var detail = result?.data;
                var matches = (detail?.seasons ?? []).Where(s => s?.index == index).ToArray();
                if (matches.Length == 0 || !matches.All(Loaded) ||
                    (!string.IsNullOrEmpty(detail?.tmdb_id) && detail.tmdb_id != data.tmdb_id))
                {
                    partial = true;
                    continue;
                }
                // A complete response supersedes older copies of the same version.
                // Compare opaque IDs only within this season. Anonymous versions
                // cannot establish that an old file is a separate copy.
                var original = seasons.Where(s => s.index == index).ToArray();
                var totals = original.Concat(matches).SelectMany(s => new[] { s.season_episodes, s.total_episodes })
                    .Where(n => n > 0).Distinct().ToArray();
                bool uncertain = totals.Length > 1;
                var versions = matches.SelectMany(s => s.versions).ToList();
                static bool HasId(string? id) => !string.IsNullOrWhiteSpace(id) && id != "0" && id == id.Trim();
                var currentIds = versions.Select(v => v.id).Where(HasId).ToHashSet(StringComparer.Ordinal);
                bool anonymous = versions.Any(v => !HasId(v.id));
                foreach (var old in original.SelectMany(s => s.versions ?? []))
                {
                    if (old == null || currentIds.Contains(old.id)) continue;
                    if (anonymous || !HasId(old.id))
                    {
                        uncertain = true;
                        continue;
                    }
                    if (!LoadedVersion(old)) uncertain = true;
                    versions.Add(old);
                }
                partial |= uncertain;
                seasons.RemoveAll(s => s.index == index);
                seasons.Add(new Series.Seasons { index = index, versions = versions,
                    season_episodes = !uncertain && totals.Length == 1 ? totals[0] : 0 });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception) { partial = true; }
        }
        var analysis = LibraryAnalysis.ForSeries(new Series.Data { seasons = seasons });
        return (analysis, partial || analysis.FileCount == 0);
    }
}
