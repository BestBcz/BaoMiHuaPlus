using System.Text.Json;
using System.Text.Json.Serialization;
using SkipHistory = System.Collections.Generic.Dictionary<string, BaoMiHuaPlus.Services.SkipSample[]>;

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
    private int _enabled;
    public bool Enabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set => SetConsent(ref _enabled, value);
    }
    public bool AutoSeries { get; set; }
    public bool MovieIntro { get; set; }

    private int _learnSeries;
    private long _learningRevision;
    internal long LearningRevision => Interlocked.Read(ref _learningRevision);
    public bool LearnSeries
    {
        get => Volatile.Read(ref _learnSeries) != 0;
        set => SetConsent(ref _learnSeries, value);
    }

    private void SetConsent(ref int field, bool value)
    {
        int next = value ? 1 : 0;
        if (Interlocked.Exchange(ref field, next) != next)
            Interlocked.Increment(ref _learningRevision);
    }

    [JsonInclude]
    internal Dictionary<string, SkipRule> Rules { get; private set; } = new();

    // Only the config writer sees a pending edit. Playback reads the last committed
    // snapshot without waiting for disk I/O or observing a failed write.
    private volatile SkipHistory _history = new();
    private SkipHistory? _pendingHistory;
    [JsonInclude, JsonConverter(typeof(HistoryConverter))]
    private SkipHistory History
    {
        get => _pendingHistory ?? _history;
        set => _history = value ?? new();
    }

    internal bool HasHistory => _history.Count != 0;

    internal SkipSample[] GetSamples(string seasonKey) =>
        seasonKey != null && _history.TryGetValue(seasonKey, out var samples) ? [.. samples] : [];

    private static bool ValidSeason(string key) =>
        ValidKey(key) && key.Split(':') is ["season", var id, var index] &&
        long.TryParse(id, out _) && int.TryParse(index, out _);

    // Keep oldest to newest. Re-recording a segment refreshes both its position
    // and that season's position in the bounded history.
    private static SkipSample[] RecentSamples(IEnumerable<SkipSample> samples) =>
        samples.Reverse().DistinctBy(s => (s.Episode, s.Part)).Take(SkipLearning.MaxSamples).Reverse().ToArray();

    private static SkipHistory RecentSeasons(IEnumerable<KeyValuePair<string, SkipSample[]>> seasons) =>
        seasons.Reverse().DistinctBy(pair => pair.Key).Take(50).Reverse().ToDictionary(p => p.Key, p => p.Value);

    // Called under ModConfig's write lock. A null sample clears a season or all seasons.
    internal bool TryChangeHistory(string? seasonKey, SkipSample? sample, Func<bool> save)
    {
        if (seasonKey != null && !ValidSeason(seasonKey)) return false;
        if (sample != null)
        {
            if (seasonKey == null || !sample.IsValid) return false;
            var samples = RecentSamples((_history.GetValueOrDefault(seasonKey) ?? []).Append(sample));
            _pendingHistory = RecentSeasons(_history.Append(new KeyValuePair<string, SkipSample[]>(seasonKey, samples)));
        }
        else
        {
            _pendingHistory = seasonKey == null ? new() : new(_history);
            if (seasonKey != null) _pendingHistory.Remove(seasonKey);
        }

        try
        {
            if (!save()) return false;
            _history = _pendingHistory;
            Interlocked.Increment(ref _learningRevision);
            return true;
        }
        finally { _pendingHistory = null; }
    }

    // A malformed observation must not disable all preferences or erase manual rules.
    private sealed class HistoryConverter : JsonConverter<SkipHistory>
    {
        public override SkipHistory Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new();
            var seasons = new List<KeyValuePair<string, SkipSample[]>>();
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                if (!ValidSeason(entry.Name) || entry.Value.ValueKind != JsonValueKind.Array) continue;
                var samples = RecentSamples(entry.Value.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.Object)
                    .Select(e => new SkipSample(Number(e, nameof(SkipSample.Episode)), (SkipPart)Number(e, nameof(SkipSample.Part)),
                        Number(e, nameof(SkipSample.Start)), Number(e, nameof(SkipSample.End))))
                    .Where(s => s.IsValid));
                if (samples.Length != 0) seasons.Add(new(entry.Name, samples));
            }
            return RecentSeasons(seasons);
        }

        private static int Number(JsonElement entry, string field) =>
            entry.TryGetProperty(field, out var e) && e.ValueKind == JsonValueKind.Number &&
            e.TryGetInt32(out int value) ? value : -1;

        public override void Write(Utf8JsonWriter writer, SkipHistory value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, options);
    }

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
