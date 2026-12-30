using System.Diagnostics;
using System.Reflection;

namespace BaoMiHuaPlus;

public static class ModMetadata
{
    public const string PluginName = "BaoMiHua+";
    public const string RepoOwner = "BestBcz";
    public const string RepoName = "BaoMiHuaPlus";
    public const string RepoUrl = "https://github.com/BestBcz/BaoMiHuaPlus";
    public const string ReleasesUrl = "https://github.com/BestBcz/BaoMiHuaPlus/releases";

    public static readonly string[] SupportedBaoMiHuaVersions = ["1.2.6", "1.2.8"];

    // Use the actual client assembly even when hosted by the test runner.
    internal static bool IsClient128 =>
        typeof(Filmly.Helpers.NetDiskHelper).Assembly.GetName().Version is { Major: 1, Minor: 2, Build: 8 };

    public static string PluginVersion { get; } = ResolvePluginVersion();

    private static string? _cachedShortHostVersion;
    private static string? _cachedFullHostVersion;

    private static string ResolvePluginVersion()
    {
        try
        {
            var asm = typeof(ModMetadata).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return (plus > 0 ? info[..plus] : info).Trim().TrimStart('v', 'V');
            }
            var v = asm.GetName().Version;
            if (v != null)
            {
                return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
            }
        }
        catch { }
        return "1.8.0";
    }

    public static (string ShortVersion, string FullVersion) GetBaoMiHuaVersion()
    {
        if (_cachedShortHostVersion != null && _cachedFullHostVersion != null)
        {
            return (_cachedShortHostVersion, _cachedFullHostVersion);
        }

        string shortVer = string.Empty;
        string fullVer = string.Empty;

        try
        {
            var procPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(procPath) && File.Exists(procPath))
            {
                var fvi = FileVersionInfo.GetVersionInfo(procPath);
                fullVer = fvi.ProductVersion?.Trim() ?? string.Empty;
                shortVer = ExtractShortVersion(fullVer);
                if (string.IsNullOrEmpty(shortVer) && !string.IsNullOrEmpty(fvi.FileVersion))
                {
                    shortVer = ExtractShortVersion(fvi.FileVersion);
                    if (string.IsNullOrEmpty(fullVer)) fullVer = fvi.FileVersion.Trim();
                }
            }
        }
        catch { }

        if (string.IsNullOrEmpty(shortVer))
        {
            try
            {
                var entry = Assembly.GetEntryAssembly();
                var v = entry?.GetName().Version;
                if (v != null)
                {
                    shortVer = $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
                    if (string.IsNullOrEmpty(fullVer)) fullVer = shortVer;
                }
            }
            catch { }
        }

        if (string.IsNullOrEmpty(shortVer)) shortVer = "unknown";
        if (string.IsNullOrEmpty(fullVer)) fullVer = shortVer;

        _cachedShortHostVersion = shortVer;
        _cachedFullHostVersion = fullVer;
        return (shortVer, fullVer);
    }

    public static bool IsVersionSupported(string? hostShortVersion, IEnumerable<string>? supportedList = null)
    {
        if (string.IsNullOrWhiteSpace(hostShortVersion) || hostShortVersion == "unknown") return true;
        var list = supportedList ?? SupportedBaoMiHuaVersions;
        bool any = false;
        foreach (var item in list)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            any = true;
            var clean = item.Trim().TrimStart('v', 'V');
            if (string.Equals(clean, hostShortVersion, StringComparison.OrdinalIgnoreCase)) return true;
            if (hostShortVersion.StartsWith(clean + ".", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return !any;
    }

    private static string ExtractShortVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut > 0) s = s[..cut];
        var parts = s.Split('.');
        if (parts.Length >= 3) return $"{parts[0]}.{parts[1]}.{parts[2]}";
        return s;
    }
}
