namespace BaoMiHuaPlus.Services;

public enum BufferPreset { Custom, Fast, Balanced, Stable, UltraHD }
public enum PoolMode { Off, Smart, On }

internal sealed record BufferPolicy(int Min, int Resume, int Max)
{
    internal static readonly string[] Names = ["自定义", "极速响应", "均衡模式", "弱网稳定", "4K 原盘"];
    internal static readonly string[] PoolNames = ["关闭", "智能", "开启"];

    internal static BufferPolicy Resolve(BufferPreset preset, int min, int resume, int max) => preset switch
    {
        BufferPreset.Fast => new(1, 3, 180),
        BufferPreset.Balanced => new(2, 8, 300),
        BufferPreset.Stable => new(4, 15, 600),
        BufferPreset.UltraHD => new(3, 12, 900),
        _ => new(min, resume, max)
    };

    // PlayerKit reports both rates in bytes per second. Do not change a running player.
    internal static string Recommend(double down, double need, double ahead)
    {
        if (need <= 0 || down < 0 || ahead < 0 || !double.IsFinite(down + need + ahead)) return "采样中";
        if (down < need && ahead < 15) return Names[(int)BufferPreset.Stable];
        if (need >= 6_000_000) return Names[(int)BufferPreset.UltraHD];
        return Names[(int)(down >= 2 * need && ahead >= 10 ? BufferPreset.Fast : BufferPreset.Balanced)];
    }
}

internal enum PoolDecision { Off, Native, Forced, Smart, Fallback }

internal static class StreamPolicy
{
    internal static PoolDecision Decide(PoolMode mode, bool native, string? url, string? agent,
        bool knownOriginal, bool retryAfterError)
    {
        if (native) return PoolDecision.Native;
        if (mode == PoolMode.Off || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")) return PoolDecision.Off;
        var path = uri.AbsolutePath;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)) return PoolDecision.Off;
        string host = uri.IdnHost.TrimEnd('.');
        bool IsDomain(string domain) => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        bool baidu = IsDomain("baidupcs.com") || IsDomain("baidu.com");
        if (mode == PoolMode.On)
            return baidu || string.Equals(agent, "pan.baidu.com", StringComparison.OrdinalIgnoreCase)
                ? PoolDecision.Forced : PoolDecision.Off;
        if (!knownOriginal || !baidu) return PoolDecision.Off;
        return retryAfterError ? PoolDecision.Fallback : PoolDecision.Smart;
    }
}
