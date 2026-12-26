using System.Text.Json.Serialization;

namespace BaoMiHuaPlus.Services;

// Intro points are seconds from the start. Outro points count down to the end.
// A pair of zeros leaves that segment unset. The player checks the actual duration.
public sealed record SkipRule(int IntroStart, int IntroEnd, int OutroStartRemaining, int OutroEndRemaining)
{
    internal bool IsValid =>
        (IntroEnd > 0 || OutroStartRemaining > 0) &&
        ((IntroStart == 0 && IntroEnd == 0) || (IntroStart >= 0 && IntroStart < IntroEnd)) &&
        ((OutroStartRemaining == 0 && OutroEndRemaining == 0) ||
         (OutroEndRemaining >= 0 && OutroEndRemaining < OutroStartRemaining));
}

public sealed class SmartSkipSettings
{
    public bool Enabled { get; set; }
    public bool AutoSeries { get; set; }
    public bool MovieIntro { get; set; }

    [JsonInclude]
    internal Dictionary<string, SkipRule> Rules { get; private set; } = new();

    // Persist only scoped identifiers or a local digest, never a media path or URL.
    private static bool ValidKey(string key)
    {
        if (key is not { Length: > 0 and <= 69 }) return false;
        if (key.StartsWith("file:", StringComparison.Ordinal))
            return key.Length == 69 && key.AsSpan(5).IndexOfAnyExcept("0123456789abcdef") < 0;

        var parts = key.Split(':');
        return (parts is ["movie", _] or ["season", _, _] or ["episode", _, _, _]) &&
               parts[1] != "0" && parts.Skip(1).All(n => n is { Length: > 0 and <= 19 } &&
                   (n.Length == 1 || n[0] != '0') && n.All(char.IsAsciiDigit));
    }

    internal void Sanitize()
    {
        Rules ??= new();
        lock (Rules)
        {
            foreach (var (key, rule) in Rules)
                if (!ValidKey(key) || rule is not { IsValid: true }) Rules.Remove(key);
        }
    }

    public SkipRule? GetRule(string key)
    {
        lock (Rules) return Rules.GetValueOrDefault(key);
    }

    // ModConfig holds its write lock first. Readers cannot see a failed edit.
    internal bool TrySaveRule(string key, SkipRule? rule, Func<bool> save)
    {
        if (!ValidKey(key) || rule is { IsValid: false }) return false;
        lock (Rules)
        {
            void Set(SkipRule? value)
            {
                if (value == null) Rules.Remove(key);
                else Rules[key] = value;
            }

            var previous = Rules.GetValueOrDefault(key);
            Set(rule);
            if (save()) return true;
            Set(previous);
            return false;
        }
    }
}
