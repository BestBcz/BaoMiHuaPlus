using System.Text.RegularExpressions;

namespace BaoMiHuaPlus.Services;

// Keep only the classification, never the drive path, directory names or URL.
internal readonly partial record struct PosterTags(bool HasName, bool? Imax, string? Source)
{
    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<web>WEB[ ._-]*DL)|(?<rip>WEB[ ._-]*Rip)|(?<disc>Blu[e]?[ ._-]*Ray|BDMV|BD[ ._-]*REMUX|BD(?:25|50|66|100))|(?<bd>BD[ ._-]*Rip)|(?<br>BR[ ._-]*Rip))(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceTag();

    [GeneratedRegex(@"(?<![a-z0-9])(?:(?<no>non|not|no|非)[ ._-]*)?IMAX(?:Enhanced)?(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImaxTag();

    internal static PosterTags FromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return default;
        int query = path.IndexOfAny(['?', '#']);
        if (query >= 0) path = path[..query];
        if (path.Contains('%')) path = Uri.UnescapeDataString(path);
        string name = path[(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1)..];
        if (string.IsNullOrWhiteSpace(name)) return default;

        var match = ImaxTag().Match(name);
        bool? imax = match.Success ? !match.Groups["no"].Success : null;
        string? source = null;
        foreach (Match tag in SourceTag().Matches(name))
        {
            string found = tag.Groups["web"].Success ? "WEB-DL" :
                tag.Groups["rip"].Success ? "WEBRip" : tag.Groups["disc"].Success ? "Blu-ray" :
                tag.Groups["bd"].Success ? "BDRip" : "BRRip";
            if (source != null && source != found) return new(true, imax, null);
            source = found;
        }
        return new(true, imax, source);
    }

    // The encoded frame may include letterboxing or alternate aspect ratios.
    // Matching a frame alone does not establish the edition.
    internal static string? ImaxRatio(uint width, uint height)
    {
        if (width is 0 or > 32768 || height is 0 or > 32768) return null;
        double ratio = (double)width / height;
        if (Math.Abs(ratio - 1.90) <= 0.005) return "1.90:1";
        if (Math.Abs(ratio - 1.43) <= 0.005) return "1.43:1";
        return null;
    }
}
