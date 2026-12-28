namespace BaoMiHuaPlus.Services;

// Intro endpoints are elapsed seconds, outro endpoints are remaining seconds.
internal sealed record SkipSample(int Episode, SkipPart Part, int Start, int End)
{
    internal bool IsValid => Episode > 0 && SkipLearning.ValidSegment(Part, Start, End);
}

internal static class SkipLearning
{
    internal const int MaxSamples = 24;
    private const int MinDuration = 600;
    private const int MaxWindow = 300;
    private const int MaxSpread = 8;
    private const int MinEpisodes = 3;

    private static bool ValidJump(double seconds) => seconds is >= 30 and <= 180;

    internal static bool ValidSegment(SkipPart part, int start, int end) =>
        start is >= 0 and <= MaxWindow && end is >= 0 and <= MaxWindow &&
        (part switch
        {
            SkipPart.Intro => ValidJump(end - start),
            SkipPart.Outro => end >= SmartSkipResolver.TailSeconds && ValidJump(start - end),
            _ => false
        });

    private static double Window(double duration) =>
        double.IsFinite(duration) && duration >= MinDuration ? Math.Min(duration / 5, MaxWindow) : 0;

    internal static SkipSample? FromSeek(int episode, double from, double to, double duration)
    {
        double window = Window(duration);
        if (window == 0 || episode <= 0 || !double.IsFinite(from) || !double.IsFinite(to) ||
            from < 0 || to > duration || !ValidJump(to - from)) return null;

        static int Seconds(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
        SkipSample sample;
        if (to <= window)
            sample = new(episode, SkipPart.Intro, Seconds(from), Seconds(to));
        else if (duration - from <= window && duration - to >= SmartSkipResolver.TailSeconds)
            sample = new(episode, SkipPart.Outro, Seconds(duration - from), Seconds(duration - to));
        else
            return null;
        return sample.IsValid && Math.Max(sample.Start, sample.End) <= window ? sample : null;
    }

    internal static SkipRule? Suggest(IEnumerable<SkipSample> samples, double duration, SkipRule? seasonRule)
    {
        double window = Window(duration);
        if (window == 0 || seasonRule is { IntroEnd: > 0, OutroStartRemaining: > 0 }) return null;
        var recent = samples.Take(MaxSamples).Where(s => s is { IsValid: true }).ToArray();
        var intro = seasonRule is { IntroEnd: > 0 } ? default : Consensus(recent, SkipPart.Intro, window);
        var outro = seasonRule is { OutroStartRemaining: > 0 } ? default : Consensus(recent, SkipPart.Outro, window);
        var suggestion = new SkipRule(intro.Start, intro.End, outro.Start, outro.End);
        return Merge(seasonRule, suggestion, duration) == null ? null : suggestion;
    }

    private static (int Start, int End) Consensus(SkipSample[] samples, SkipPart part, double window)
    {
        var episodes = samples.Where(s => s.Part == part).Distinct().GroupBy(s => s.Episode).ToArray();
        // Conflicting observations from one episode cannot vote for either interval.
        var votes = episodes.Where(group => group.Count() == 1).Select(group => group.First()).ToArray();
        if (votes.Length < MinEpisodes) return default;
        var clusters = Clusters(votes).OrderByDescending(group => group.Length).ToArray();
        if (clusters.Length == 0) return default;
        var best = clusters[0];
        if (best.Length * 3 < episodes.Length * 2 ||
            clusters.Any(group => group.Length == best.Length && !group.SequenceEqual(best)) ||
            Clusters(votes.Except(best).ToArray()).Any()) return default;

        static int Median(IEnumerable<int> values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2] + 1) / 2;
        }
        int start = Median(best.Select(s => s.Start));
        int end = Median(best.Select(s => s.End));
        return Math.Max(start, end) <= window ? (start, end) : default;
    }

    // Each possible cluster has a minimum start and minimum end, potentially
    // from different episodes. Bound both spreads to avoid chaining outliers.
    private static IEnumerable<SkipSample[]> Clusters(SkipSample[] votes)
    {
        foreach (int start in votes.Select(s => s.Start).Distinct())
        foreach (int end in votes.Select(s => s.End).Distinct())
        {
            var group = votes.Where(s => s.Start - start is >= 0 and <= MaxSpread &&
                                         s.End - end is >= 0 and <= MaxSpread).ToArray();
            if (group.Length >= MinEpisodes) yield return group;
        }
    }

    internal static SkipRule? Merge(SkipRule? seasonRule, SkipRule suggestion, double duration)
    {
        if (!suggestion.IsValid || seasonRule is { IsValid: false }) return null;
        bool intro = suggestion.IntroEnd > 0 && seasonRule is not { IntroEnd: > 0 };
        bool outro = suggestion.OutroStartRemaining > 0 && seasonRule is not { OutroStartRemaining: > 0 };
        if (!intro && !outro) return null;
        double window = Window(duration);
        if (intro && (suggestion.IntroEnd > window ||
            !ValidSegment(SkipPart.Intro, suggestion.IntroStart, suggestion.IntroEnd))) return null;
        if (outro && (suggestion.OutroStartRemaining > window ||
            !ValidSegment(SkipPart.Outro, suggestion.OutroStartRemaining, suggestion.OutroEndRemaining))) return null;

        var merged = new SkipRule(
            intro ? suggestion.IntroStart : seasonRule?.IntroStart ?? 0,
            intro ? suggestion.IntroEnd : seasonRule?.IntroEnd ?? 0,
            outro ? suggestion.OutroStartRemaining : seasonRule?.OutroStartRemaining ?? 0,
            outro ? suggestion.OutroEndRemaining : seasonRule?.OutroEndRemaining ?? 0);
        return SmartSkipResolver.IsValidRule(merged, duration) ? merged : null;
    }
}
