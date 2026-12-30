using System.Text.RegularExpressions;

namespace BaoMiHuaPlus.Services;

internal static class SearchSyntax
{
    // Only a complete keyword at the start of a term introduces a filter.
    // A colon in an ordinary title, identifier or path remains part of its text.
    private static readonly Regex Prefix = new(@"(?<!\S)(类型|年份|演员|导演|收藏|画质)\s*[:：]",
        RegexOptions.CultureInvariant);

    internal static SearchQuery Parse(SearchQuery raw, out string error)
    {
        error = "";
        var query = raw with { Year = raw.Year.Trim(), Director = raw.Director.Trim(),
            Actor = raw.Actor.Trim(), Quality = raw.Quality.Trim() };
        string input = raw.Text.Trim();
        var words = new List<string>();
        int cursor = 0;
        while (cursor < input.Length && Prefix.Match(input, cursor) is { Success: true } prefix)
        {
            var key = prefix.Groups[1].Value;
            var before = input[cursor..prefix.Index].Trim();
            if (before.Length > 0) words.Add(before);
            int start = prefix.Index + prefix.Length;
            while (start < input.Length && char.IsWhiteSpace(input[start])) start++;
            if (start == input.Length || Prefix.Match(input, start) is { Success: true } next && next.Index == start)
                return Fail($"请填写「{key}」的值。", out error);

            string value;
            if (input[start] is '"' or '“')
            {
                int end = input.IndexOf(input[start] == '"' ? '"' : '”', start + 1);
                if (end < 0 || end + 1 < input.Length && !char.IsWhiteSpace(input[end + 1]))
                    return Fail($"请补全「{key}」的引号，并用空格分隔条件。", out error);
                value = input[(start + 1)..end].Trim();
                cursor = end + 1;
            }
            else
            {
                cursor = start;
                while (cursor < input.Length && !char.IsWhiteSpace(input[cursor])) cursor++;
                value = input[start..cursor];
            }
            if (value.Length == 0) return Fail($"请填写「{key}」的值。", out error);
            string conflict = $"「{key}」与其他条件或筛选项冲突，请保留一个值。";
            switch (key)
            {
                case "类型":
                    int type = value switch { "电影" => 2, "剧集" or "电视剧" => 3, "文件" => 1, _ => 0 };
                    if (type == 0) return Fail("类型可选电影、剧集或文件。", out error);
                    if (query.Type != 0 && query.Type != type) return Fail(conflict, out error);
                    query = query with { Type = type };
                    break;
                case "年份":
                    if (query.Year.Length > 0 && query.Year != value) return Fail(conflict, out error);
                    query = query with { Year = value };
                    break;
                case "导演":
                case "演员":
                    if (!value.EnumerateRunes().Any(System.Text.Rune.IsLetterOrDigit) || value.Contains(':') || value.Contains('：'))
                        return Fail($"请填写有效的{key}姓名，并用空格分隔条件。", out error);
                    string current = key == "导演" ? query.Director : query.Actor;
                    if (current.Length > 0 && !current.Equals(value, StringComparison.OrdinalIgnoreCase))
                        return Fail(conflict, out error);
                    query = key == "导演" ? query with { Director = value } : query with { Actor = value };
                    break;
                case "收藏":
                    if (value is not ("是" or "否")) return Fail("收藏条件请填写「是」或「否」。", out error);
                    bool favorite = value == "是";
                    if (query.Favorite.HasValue && query.Favorite != favorite) return Fail(conflict, out error);
                    query = query with { Favorite = favorite };
                    break;
                case "画质":
                    if (query.Quality.Length > 0 && !query.Quality.Equals(value, StringComparison.OrdinalIgnoreCase))
                        return Fail(conflict, out error);
                    query = query with { Quality = value };
                    break;
            }
        }
        if (cursor < input.Length) words.Add(input[cursor..].Trim());
        if (query.Year.Length > 0 && (query.Year.Length != 4 || !query.Year.All(char.IsAsciiDigit) || query.Year == "0000"))
            return Fail("年份请填写四位数字。", out error);
        if (query.Quality.Length > 0)
        {
            string quality = query.Quality.ToUpperInvariant() switch
            {
                "8K" => "8K", "4K" => "4K", "1440P" => "1440p", "1080P" => "1080p", "720P" => "720p", _ => ""
            };
            if (quality.Length == 0) return Fail("画质可选 8K、4K、1440p、1080p 或 720p。", out error);
            query = query with { Quality = quality };
        }
        if (query.Type == 1 && (query.LocalOnly || query.Year.Length > 0 ||
            query.Field is SearchField.Director or SearchField.Actor))
            return Fail("文件搜索不支持年份、导演、演员、收藏或画质条件。", out error);
        return query with { Text = string.Join(" ", words) };
    }

    private static SearchQuery Fail(string message, out string error)
    {
        error = message;
        return new("");
    }
}
