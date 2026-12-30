using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BaoMiHuaPlus.Services;

internal static class SearchMatcher
{
    internal static SearchHit[] Build(IndexedMedia[] media, IReadOnlyDictionary<string, LibraryFavorite> favorites,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var hits = new List<SearchHit>(media.Length);
        foreach (var item in media)
        {
            ct.ThrowIfCancellationRequested();
            if (item == null || !LibraryCatalog.ValidKey($"{item.MediaType}:{item.TmdbId}")) continue;
            var entry = new LibraryEntry(item.MediaType, item.TmdbId, item.Title ?? "", item.Year ?? "",
                item.PosterUrl ?? "", item.Vote ?? "", item.Analysis, item.CheckedAt, item.Partial);
            string[] People(int role) => (item.Crew ?? [])
                .Where(c => c?.Rule == role && !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => c.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            hits.Add(new(SearchSource.Library, entry.Type, entry.Label, entry.Id, entry.Year, entry.Poster, entry.Vote,
                Directors: People(1), Actors: People(2), Entry: entry, Favorite: favorites.GetValueOrDefault(entry.Key)));
        }
        return hits.ToArray();
    }

    internal static SearchBatch Find(SearchHit[] catalog, SearchQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var terms = Parse(query.Text);
        if (terms.Length == 0 && !string.IsNullOrWhiteSpace(query.Text)) return new([], "请输入片名、姓名或编号。");
        var director = Parse(query.Director);
        var actor = Parse(query.Actor);
        bool missingQuality = false;
        string condition = query.Quality.Length > 0 ? $"含 {query.Quality} 文件" :
            director.Length > 0 ? "导演" : actor.Length > 0 ? "演员" : "";
        var matches = new List<(SearchHit Hit, int Score, string Reason)>();
        foreach (var hit in catalog)
        {
            ct.ThrowIfCancellationRequested();
            if (query.Type != 0 && query.Type != hit.Type || query.Year.Length != 0 && query.Year != hit.Year) continue;
            if (query.Favorite.HasValue && query.Favorite.Value != (hit.Favorite != null)) continue;
            if (!PersonMatches(hit.Directors, director) || !PersonMatches(hit.Actors, actor)) continue;
            var labels = hit.Entry?.Analysis?.Qualities;
            if (query.Quality.Length != 0 && labels != null &&
                !labels.Contains(query.Quality, StringComparer.OrdinalIgnoreCase)) continue;
            int score = 0;
            string reason = "";
            foreach (var term in terms)
            {
                var match = Rank(hit, term, query.Field);
                if (match.Score == 0) { score = -1; break; }
                score += match.Score;
                if (reason.Length == 0 || match.Reason == "近似片名") reason = match.Reason;
            }
            if (score < 0) continue;
            // Only a candidate that matched every other condition could
            // change the result after refreshing an older index.
            if (query.Quality.Length != 0 && labels == null) { missingQuality = true; continue; }
            matches.Add((hit, score, reason.Length > 0 ? reason : condition));
        }
        ct.ThrowIfCancellationRequested();
        var results = matches.OrderByDescending(x => x.Score)
            .ThenBy(x => x.Hit.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(x => x.Hit.Year, StringComparer.Ordinal)
            .ThenBy(x => x.Hit.Id, StringComparer.Ordinal)
            .Select(x => x.Reason.Length == 0 ? x.Hit : x.Hit with { Match = x.Reason }).ToArray();
        ct.ThrowIfCancellationRequested();
        return missingQuality ? new(results, "部分索引缺少画质，请扫描更新。", true) : new(results);
    }

    private static bool PersonMatches(string[]? people, Term[] terms)
    {
        if (terms.Length == 0) return true;
        // All parts of a quoted name must belong to a single credit.
        foreach (string name in people ?? [])
        {
            bool match = true;
            foreach (var term in terms)
                if (TextScore(name, term) == 0) { match = false; break; }
            if (match) return true;
        }
        return false;
    }

    private readonly record struct Term(string Text, bool Roman);

    private static Term[] Parse(string query) => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(Compact).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(s => new Term(s, s.Length >= 2 && s.All(char.IsAsciiLetter))).ToArray();

    private static string Compact(string text)
    {
        int length = 0;
        foreach (var rune in text.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) length += rune.Utf16SequenceLength;
        if (length == text.Length) return text;
        return string.Create(length, text, static (dest, value) =>
        {
            int written = 0;
            foreach (var rune in value.EnumerateRunes())
                if (Rune.IsLetterOrDigit(rune)) written += rune.EncodeToUtf16(dest[written..]);
        });
    }

    // Compile the query once for an entire directory walk. Never inspect a parent path.
    internal static Func<string, bool> FilePredicate(string query)
    {
        var terms = Parse(query);
        return name =>
        {
            if (terms.Length == 0 || string.IsNullOrWhiteSpace(name)) return false;
            foreach (var term in terms)
                if (TextScore(name, term) == 0) return false;
            return true;
        };
    }

    internal static bool MatchesFile(string name, string query) => FilePredicate(query)(name);

    private static (int Score, string Reason) Rank(SearchHit item, Term term, SearchField field)
    {
        bool titles = field is SearchField.All or SearchField.Title;
        if (titles)
        {
            int score = TextScore(item.Title, term);
            if (score < 4 && item.Original.Length > 0) score = Math.Max(score, TextScore(item.Original, term));
            if (score > 0) return (60 + score * 10, score == 1 ? "片名拼音" : "片名");
        }
        if (field is SearchField.All or SearchField.Director)
            foreach (var person in item.Directors ?? [])
                if (TextScore(person, term) > 0) return (60, "导演");
        if (field is SearchField.All or SearchField.Actor)
            foreach (var person in item.Actors ?? [])
                if (TextScore(person, term) > 0) return (60, "演员");
        if (field == SearchField.All)
        {
            if (item.Year == term.Text) return (50, "年份");
            if (item.Id == term.Text) return (50, "TMDB");
            if (item.Favorite is { } fav)
            {
                if (TextScore(fav.Folder, term) > 0) return (40, "分类");
                foreach (var tag in fav.Tags)
                    if (TextScore(tag, term) > 0) return (40, "标签");
            }
        }
        return titles && CloseTitle(item.Title, term.Text) ? (10, "近似片名") : default;
    }

    private static int TextScore(string name, Term term)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        var compact = Compact(name);
        int pos = compact.IndexOf(term.Text, StringComparison.OrdinalIgnoreCase);
        if (pos >= 0) return pos != 0 ? 2 : compact.Length == term.Text.Length ? 4 : 3;
        if (!term.Roman || !name.AsSpan().ContainsAnyInRange('\u3400', '\u9fff')) return 0;
        var spelling = Spellings.GetValue(name, static text => Transliterator.Convert(text));
        return spelling.Full.Contains(term.Text, StringComparison.OrdinalIgnoreCase) ||
            spelling.Initials.Contains(term.Text, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    // One substitution, insertion, deletion or adjacent swap. Do not fuzz sequel numbers or identifiers.
    private static bool CloseTitle(string title, string query)
    {
        if (query.Length is < 4 or > 64 || Math.Abs(title.Length - query.Length) > 1 ||
            title.Length < 4 || !query.All(char.IsLetter) || !title.All(char.IsLetter)) return false;
        var a = title.AsSpan();
        var b = query.AsSpan();
        if (a.Length < b.Length) { a = query; b = title; }
        int i = 0;
        while (i < b.Length && char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[i])) i++;
        if (i == b.Length) return a.Length != b.Length;
        if (a.Length != b.Length) return a[(i + 1)..].Equals(b[i..], StringComparison.OrdinalIgnoreCase);
        return a[(i + 1)..].Equals(b[(i + 1)..], StringComparison.OrdinalIgnoreCase) ||
            i + 1 < b.Length && char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[i + 1]) &&
            char.ToUpperInvariant(a[i + 1]) == char.ToUpperInvariant(b[i]) &&
            a[(i + 2)..].Equals(b[(i + 2)..], StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Spelling(string Full, string Initials);
    // Cache only for the lifetime of the source string. A closed search must not retain cloud filenames.
    private static readonly ConditionalWeakTable<string, Spelling> Spellings = new();

    // Use Windows' own ICU data. No dictionary to ship, no network lookup.
    private sealed class Transliterator : SafeHandleZeroOrMinusOneIsInvalid
    {
        // icuin.dll predates the combined icu.dll and is available on Windows 10 1809.
        private const string Icu = "icuin.dll";
        private Transliterator(nint ptr) : base(true) => SetHandle(ptr);
        private static readonly Lazy<Transliterator?> Instance = new(Open);
        private static readonly Spelling Empty = new("", "");

        private static Transliterator? Open()
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                const string id = "Han-Latin; Latin-ASCII; Lower";
                int error = 0;
                var ptr = utrans_openU(id, id.Length, 0, 0, 0, 0, ref error);
                if (ptr == 0) return null;
                if (error <= 0) return new(ptr);
                utrans_close(ptr);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
            return null;
        }

        internal static Spelling Convert(string name)
        {
            if (name.Length > 512 || Instance.Value is not { } instance) return Empty;
            var buffer = new char[name.Length * 10 + 16];
            name.CopyTo(0, buffer, 0, name.Length);
            int error = 0, length = name.Length, limit = length;
            lock (instance)
                utrans_transUChars(instance, buffer, ref length, buffer.Length, 0, ref limit, ref error);
            if (error > 0 || length <= 0 || length > buffer.Length) return Empty;
            var initials = new StringBuilder(name.Length);
            bool first = true;
            for (int i = 0; i < length; i++)
            {
                bool letter = char.IsAsciiLetter(buffer[i]);
                if (letter && first) initials.Append(buffer[i]);
                first = !letter;
            }
            return new(Compact(new string(buffer, 0, length)), initials.ToString());
        }

        protected override bool ReleaseHandle() { utrans_close(handle); return true; }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Icu, CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern nint utrans_openU(string id, int size, int direction, nint rules, int rulesSize,
            nint parseError, ref int error);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Icu, CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern void utrans_transUChars(Transliterator handle, [In, Out] char[] text,
            ref int length, int capacity, int start, ref int limit, ref int error);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Icu, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern void utrans_close(nint handle);
    }
}
