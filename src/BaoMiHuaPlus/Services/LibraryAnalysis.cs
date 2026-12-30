using Filmly.Helpers;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;

namespace BaoMiHuaPlus.Services;

// Only counts, quality and storage labels and safe display text leave the analyzer. Provider identifiers
// and matching evidence are used temporarily, never included in the report.
internal sealed record LibraryAnalysis(int FileCount, int VersionGroups, int DuplicateGroups,
    int MissingCount, string[] Lines, string[]? Qualities = null, StorageKind Storage = StorageKind.Unknown)
{
    internal static LibraryAnalysis ForMovie(NtHelperRecord.Movies_Detail_RES.Data data)
    {
        var report = new Report();
        report.AddFiles("电影", data.files ?? []);
        return report.Build();
    }

    internal static LibraryAnalysis ForSeries(Series.Data data)
    {
        var report = new Report();
        foreach (var group in (data.seasons ?? []).Where(s => s != null).GroupBy(s => s.index).OrderBy(g => g.Key))
        {
            var byEpisode = new SortedDictionary<int, List<MediaFile>>();
            var totals = group.SelectMany(s => new[] { s.season_episodes, s.total_episodes })
                .Where(n => n != 0).Distinct().ToArray();
            bool reliable = group.Key > 0 && totals is [> 0 and <= 10000];
            foreach (var season in group)
            {
                if (season.versions is not { Count: > 0 }) reliable = false;
                foreach (var version in season.versions ?? [])
                {
                    if (version?.episodes is not { Count: > 0 } list)
                    {
                        reliable = false;
                        continue;
                    }

                    var matched = new HashSet<int>();
                    foreach (var episode in list)
                    {
                        if (episode == null) { reliable = false; continue; }
                        if (episode.index <= 0 || group.Key <= 0)
                        {
                            reliable = false;
                            report.AddFiles("季集号未确认", episode.files ?? [], groupFiles: false);
                            continue;
                        }
                        if (reliable && episode.index > totals[0]) reliable = false;
                        if (episode.files == null || episode.files.Any(f => f == null || FileKey(f) == null))
                            reliable = false;
                        if (episode.files is not { Count: > 0 } files) continue;
                        matched.Add(episode.index);
                        if (!byEpisode.TryGetValue(episode.index, out var combined))
                            byEpisode[episode.index] = combined = [];
                        combined.AddRange(files);
                    }
                    if (version.matched_episode_count != 0 && matched.Count != version.matched_episode_count)
                        reliable = false;
                }
            }

            // Only gaps bracketed by available files. The total cannot establish
            // that later episodes have aired or been imported.
            int previous = 0;
            foreach (var (index, files) in byEpisode)
            {
                if (reliable && previous > 0 && index > previous + 1)
                    report.Gap(group.Key, previous + 1, index - 1);
                report.AddFiles($"第 {group.Key} 季第 {index} 集", files);
                previous = index;
            }
        }
        return report.Build();
    }

    private static bool HasId(string? id) => !string.IsNullOrWhiteSpace(id) && id != "0";

    internal static bool Identified(MediaFile? file) => file != null && FileKey(file) != null;

    private static string? FileKey(MediaFile file)
    {
        if (HasId(file.id)) return "id:" + file.id;
        var path = file.drive_path_info;
        if (path == null || !HasId(path.file_id) || !HasId(path.drive_type) ||
            (!HasId(path.drive_id) && !HasId(path.drive_user_id))) return null;
        return $"drive:{path.drive_type}\0{path.drive_user_id}\0{path.drive_id}\0{path.file_id}";
    }

    private static string? Evidence(MediaFile file)
    {
        var value = file.drive_path_info?.md5?.Trim();
        if (file.size == 0 || value is not { Length: 32 } || !value.All(char.IsAsciiHexDigit) ||
            value.All(c => c == value[0])) return null;
        return value.ToUpperInvariant();
    }

    private sealed class Report
    {
        private const int Limit = 20;
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private StorageKind _storage;
        private readonly HashSet<string> _qualities = new(StringComparer.Ordinal);
        private readonly List<string> _issues = [], _versions = [], _files = [];
        private int _lineCount, _versionsCount, _duplicates, _missing;

        private void Add(List<string> bucket, string line)
        {
            _lineCount++;
            if (bucket.Count < Limit) bucket.Add(line.Length <= 120 ? line : line[..119] + "…");
        }

        internal void Gap(int season, int first, int last)
        {
            _missing += last - first + 1;
            string range = first == last ? $"{first}" : $"{first}–{last}";
            Add(_issues, $"第 {season} 季 · 疑似缺集，第 {range} 集未见文件");
        }

        internal void AddFiles(string label, IEnumerable<MediaFile> files, bool groupFiles = true)
        {
            var unique = new Dictionary<string, MediaFile>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                if (file == null) continue;
                _storage |= LibrarySearch.StorageOf(file.drive_path_info?.drive_type);
                if (FileKey(file) is not { } key)
                {
                    if (PosterFacts.Describe(file) is { Length: > 0 } info)
                        Add(_files, $"{label} · 未核实文件 · {info}");
                    continue;
                }
                _ids.Add(key);
                // Include identified versions even if their display lines are
                // truncated. Never inspect names or paths for resolution.
                var quality = PosterFacts.Quality(file);
                if (quality is "8K" or "4K" or "1440p" or "1080p" or "720p") _qualities.Add(quality);
                unique.TryAdd(key, file);
            }

            bool multiple = groupFiles && unique.Count > 1;
            if (multiple)
            {
                _versionsCount++;
                var matches = unique.Values.Select((file, i) => (file.size, Hash: Evidence(file), Index: i + 1))
                    .Where(x => x.Hash != null).GroupBy(x => (x.size, x.Hash));
                foreach (var match in matches.Where(g => g.Count() > 1))
                {
                    _duplicates++;
                    var indices = string.Join("、", match.Take(5).Select(x => x.Index));
                    if (match.Count() > 5) indices += $" 等 {match.Count()} 个";
                    Add(_issues, $"{label} · 文件 {indices} 疑似重复（大小和 MD5 一致）");
                }
            }

            int index = 0;
            foreach (var file in unique.Values)
            {
                string title = multiple ? $"{label} · 文件 {++index}/{unique.Count}" : label;
                var details = PosterFacts.Describe(file);
                Add(multiple ? _versions : _files, $"{title} · {(details.Length == 0 ? "文件参数未提供" : details)}");
            }
        }

        internal LibraryAnalysis Build()
        {
            var lines = _issues.Concat(_versions).Concat(_files).Take(Limit).ToArray();
            if (_lineCount > Limit) lines[^1] = $"另有 {_lineCount - Limit + 1} 条未展示，请打开作品详情查看。";
            return new(_ids.Count, _versionsCount, _duplicates, _missing, lines, _qualities.ToArray(), _storage);
        }
    }
}
