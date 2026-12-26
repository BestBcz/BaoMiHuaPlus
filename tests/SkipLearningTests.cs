using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void SkipLearningTests()
    {
        // Deterministic boundary inputs in seconds. No player, config or viewing history.
        const double duration = 1800;
        static SkipSample Intro(int episode, int start = 0, int end = 90) =>
            new(episode, SkipPart.Intro, start, end);
        static SkipSample Outro(int episode, int start = 120, int end = 5) =>
            new(episode, SkipPart.Outro, start, end);

        Check(SkipLearning.FromSeek(1, 0, 90, duration) == Intro(1) &&
            SkipLearning.FromSeek(2, 1680, 1795, duration) == Outro(2) &&
            SkipLearning.FromSeek(3, 1080, 1195, 1200) == Outro(3),
            "learning stores intros from start and outros from end across different durations");
        Check(SkipLearning.FromSeek(1, 0.5, 90.5, duration) == Intro(1, 1, 91) &&
            SkipLearning.FromSeek(2, 1679.5, 1794.5, duration) == Outro(2, 121, 6),
            "learning rounds elapsed and remaining seconds consistently");
        Check(SkipLearning.FromSeek(1, 90, 120, 600) == Intro(1, 90, 120) &&
            SkipLearning.FromSeek(1, 480, 595, 600) == Outro(1) &&
            SkipLearning.FromSeek(1, 120, 300, duration) == Intro(1, 120, 300) &&
            SkipLearning.FromSeek(1, 1500, 1680, duration) == Outro(1, 300, 120),
            "learning accepts exact duration, window, jump and tail boundaries");
        Check(SkipLearning.FromSeek(0, 0, 90, duration) == null &&
            SkipLearning.FromSeek(1, 0, 90, 599.99) == null &&
            SkipLearning.FromSeek(1, 0, 90, double.PositiveInfinity) == null &&
            SkipLearning.FromSeek(1, double.NaN, 90, duration) == null &&
            SkipLearning.FromSeek(1, 0, double.NaN, duration) == null &&
            SkipLearning.FromSeek(1, -0.01, 90, duration) == null &&
            SkipLearning.FromSeek(1, 1680, 1801, duration) == null,
            "learning rejects invalid episode, duration or positions");
        Check(SkipLearning.FromSeek(1, 90, 0, duration) == null &&
            SkipLearning.FromSeek(1, 0, 29.99, duration) == null &&
            SkipLearning.FromSeek(1, 0, 180.01, duration) == null &&
            SkipLearning.FromSeek(1, 600, 690, duration) == null &&
            SkipLearning.FromSeek(1, 30, 120.01, 600) == null &&
            SkipLearning.FromSeek(1, 1499.99, 1620, duration) == null &&
            SkipLearning.FromSeek(1, 1680, 1795.01, duration) == null,
            "learning filters jumps before rounding, including near the final seconds");
        Check(!Intro(-1).IsValid && !(Intro(1) with { Part = (SkipPart)9 }).IsValid &&
            !Intro(1, int.MinValue, int.MaxValue).IsValid && !Intro(1, 121, 301).IsValid &&
            !Intro(1, 80, 90).IsValid && !Outro(1, 90, 120).IsValid && !Outro(1, 120, 4).IsValid,
            "learning validates persisted observations including bounds and direction");

        SkipSample[] intros = [Intro(1, 10, 106), Intro(2, 18, 100), Intro(3, 12, 104)];
        SkipSample[] outros = [Outro(1, 120, 7), Outro(2, 122, 5), Outro(3, 118, 6)];
        var intro = new SkipRule(12, 104, 0, 0);
        var outro = new SkipRule(0, 0, 120, 6);
        var both = new SkipRule(12, 104, 120, 6);
        Check(SkipLearning.Suggest([.. intros, .. outros], duration, null) == both &&
            SkipLearning.Suggest([.. intros, Outro(1), Outro(2)], duration, null) == intro,
            "learning finds both endpoint medians independently for each part");
        Check(SkipLearning.Suggest([Intro(1), Intro(1), Intro(2)], duration, null) == null &&
            SkipLearning.Suggest([.. intros, Intro(1, 60, 150)], duration, null) == null &&
            SkipLearning.Suggest([.. intros, intros[0], Intro(4, 1, 11)], duration, null) == intro,
            "duplicate or conflicting observations cannot add votes or skew medians");
        Check(SkipLearning.Suggest([.. intros, Intro(4, 80, 160)], duration, null) == intro &&
            SkipLearning.Suggest([.. intros, Intro(4, 13, 101)], duration, null) == new SkipRule(13, 103, 0, 0),
            "learning excludes an outlier and rounds even medians to whole seconds");
        Check(SkipLearning.Suggest([Intro(1), Intro(2), Intro(3, 9)], duration, null) == null &&
            SkipLearning.Suggest([Intro(1), Intro(2), Intro(3, 0, 99), .. outros], duration, null) == outro,
            "disagreement on either endpoint blocks that part alone");
        Check(SkipLearning.Suggest([Intro(1), Intro(2, 4), Intro(3, 8), Intro(4, 12)], duration, null) == null &&
            SkipLearning.Suggest([.. intros, Intro(4, 70, 160), Intro(5, 90, 180)], duration, null) == null,
            "learning rejects tied overlapping clusters and support below two thirds");
        var split = Enumerable.Range(1, 9).Select(i => i <= 6 ? Intro(i) : Intro(i, 80, 160));
        Check(SkipLearning.Suggest(split, duration, null) == null,
            "learning rejects a second distinct three-episode pattern even with a two-thirds majority");

        static IEnumerable<SkipSample> BoundedHistory()
        {
            for (int i = 1; i <= 24; i++) yield return Intro(i);
            throw new InvalidOperationException("Learning read more than 24 observations.");
        }
        Check(SkipLearning.Suggest(BoundedHistory(), duration, null) == new SkipRule(0, 90, 0, 0),
            "learning bounds input enumeration before grouping");
        Check(SkipLearning.Suggest(intros, double.NaN, null) == null &&
            SkipLearning.Suggest(outros, 599, null) == null &&
            SkipLearning.Suggest([Intro(1, 50, 150), Intro(2, 50, 150), Intro(3, 50, 150), .. outros],
                600, null) == outro, "learning rechecks windows for the current episode");

        var manualIntro = new SkipRule(2, 15, 0, 0);
        var manualOutro = new SkipRule(0, 0, 65, 0);
        Check(SkipLearning.Suggest([.. intros, .. outros], duration, manualIntro) == outro &&
            SkipLearning.Suggest([.. intros, .. outros], duration, manualOutro) == intro &&
            SkipLearning.Suggest([.. intros, .. outros], duration, both) == null,
            "learning suggests missing parts only");
        Check(SkipLearning.Merge(manualIntro, both, duration) == new SkipRule(2, 15, 120, 6) &&
            SkipLearning.Merge(manualOutro, both, duration) == new SkipRule(12, 104, 65, 0) &&
            SkipLearning.Merge(manualIntro, intro, duration) == null &&
            SkipLearning.Merge(null, both, duration) == both,
            "merging preserves manual segments exactly, even outside learning limits");
        var overlap = new SkipRule(0, 1700, 0, 0);
        Check(SkipLearning.Suggest(outros, duration, overlap) == null &&
            SkipLearning.Merge(overlap, outro, duration) == null &&
            SkipLearning.Merge(null, new SkipRule(90, 10, 0, 0), duration) == null &&
            SkipLearning.Merge(null, new SkipRule(0, 0, 120, 4), duration) == null &&
            SkipLearning.Merge(null, new SkipRule(0, 160, 0, 0), 600) == null,
            "learning rejects overlap, malformed rules and stale suggestions outside current limits");
    }
}
