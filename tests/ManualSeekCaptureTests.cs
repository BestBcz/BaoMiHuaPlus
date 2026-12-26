using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void ManualSeekCaptureTests()
    {
        // Deterministic player clock / gesture sequences. No real viewing history is used.
        const int duration = 1800;
        var capture = new ManualSeekCapture();
        void Drag(double from = 12, double to = 92)
        {
            capture.Begin(from, duration, false, 0);
            capture.Target(to, 200);
            capture.Release(300);
        }
        SkipSample? Finish(double target = 92, int episode = 1, int time = 500)
        {
            capture.Observe(episode, target, duration, true, time);
            return capture.Observe(episode, target + 2, duration, true, time + 2000);
        }
        var expected = new SkipSample(1, SkipPart.Intro, 12, 92);
        capture.Target(92, 100);
        Check(Finish() == null, "resume and programmatic Position writes alone teach nothing");
        Drag();
        Check(Finish() == expected && Finish(time: 3000) == null, "one observation per completed manual drag");
        capture.Begin(12, duration, false, 0);
        capture.Target(59, 120);
        capture.Release(200);
        capture.Target(92, 260);
        Check(Finish() == expected, "deferred slider commit supersedes preview positions");
        capture.Begin(12, duration, false, 0);
        capture.Release(150);
        capture.Target(22, 200);
        capture.Target(92, 300);
        Check(Finish() == null, "second unrelated seek cannot replace a completed slider commit");
        capture.Begin(12, duration, true, 0);
        capture.Target(22, 100);
        capture.Target(92, 200);
        Check(Finish() == null, "programmatic jump after a short key tap cannot borrow that tap");
        capture.Begin(12, duration, false, 0);
        capture.Release(200);
        capture.Target(92, 701);
        Check(Finish() == null, "late position assignment does not borrow prior gesture");
        capture.Begin(12, duration, false, 0);
        capture.Target(92, 200);
        Check(Finish() == null, "unreleased pointer cannot train");
        capture.Release(16000);
        Check(Finish(time: 17000) == null, "stale pointer release cannot train");
        Drag();
        capture.Cancel();
        Check(Finish() == null, "native or plugin skip, edit and item switch cancel capture");
        Drag();
        capture.Observe(1, 92, duration, true, 500);
        capture.Target(80, 1200);
        Check(Finish(time: 1300) == null, "corrective seek rejects provisional landing");
        Drag();
        Check(Finish(20) == null, "failed seek does not record the requested position");
        Drag();
        capture.Observe(1, 92, duration, true, 500);
        Check(capture.Observe(1, 92, duration, true, 2600) == null &&
            capture.Observe(1, 93, duration, false, 2800) == null &&
            capture.Observe(1, 94, duration, true, 3100) == null &&
            capture.Observe(1, 95, duration, true, 4000) == null,
            "clock stall and pause do not count as settled playback");
        Drag();
        capture.Observe(1, 92, duration + 1, true, 500);
        Check(Finish(time: 800) == null, "changing duration invalidates pending gesture");
        Drag();
        capture.Observe(1, 92, duration + 0.5, true, 500);
        Check(capture.Observe(1, 94, duration, true, 2500) == expected,
            "sub-second duration jitter does not cancel a gesture");
        Drag(1690, 1790);
        Check(Finish(1790) == new SkipSample(1, SkipPart.Outro, 110, 10),
            "outro capture stores only end-relative offsets");
        Drag(1690, 1795);
        Check(capture.Observe(1, 1795, duration, true, 500) == null &&
            capture.Observe(1, 1795.75, duration, true, 750) == null &&
            capture.Observe(1, 1796.5, duration, true, 1000) == null &&
            capture.Observe(1, 1797.25, duration, true, 1250) == new SkipSample(1, SkipPart.Outro, 110, 5),
            "fast outro can settle after multiple advances before the next item starts");
        for (int i = 0; i < 8; i++)
        {
            capture.Begin(12 + 10 * i, duration, true, i * 300);
            capture.Target(22 + 10 * i, i * 300 + 10);
        }
        Check(Finish(time: 2400) == expected, "continuous forward key burst combines into one interval");
        capture.Begin(12, duration, true, 0);
        capture.Target(22, 100);
        capture.Begin(22, duration, true, 1600);
        capture.Target(32, 1700);
        Check(Finish(32, time: 1900) == null, "isolated short key taps do not accumulate");

        // Exercise the complete local path, through reload, opt-in and explicit confirmation.
        var path = Path.Combine(AppContext.BaseDirectory, "capture-" + Guid.NewGuid().ToString("N") + ".json");
        var cfg = ModConfig.Load(path);
        cfg.SmartSkip.Enabled = cfg.SmartSkip.LearnSeries = true;
        const string season = "season:1:1";
        var scope = new SkipScope(true, "episode:1:1:4", season);
        for (int episode = 1; episode <= 3; episode++)
        {
            Drag(12 + episode, 92 + episode);
            var observation = Finish(92 + episode, episode);
            Check(observation != null && cfg.TryRecordSkip(season, observation, cfg.SmartSkip.LearningRevision),
                $"gesture from episode {episode} is accepted as a local sample");
        }
        cfg = ModConfig.Load(path);
        var guess = SkipLearning.Suggest(cfg.SmartSkip.GetSamples(season), duration, null);
        Check(guess == new SkipRule(14, 94, 0, 0) &&
            SmartSkipResolver.Resolve(cfg.SmartSkip, scope, 20, duration, false, null) == null,
            "learning survives restart but never creates an active rule without consent");
        Check(cfg.TrySaveSkipRule(season, guess) && cfg.TryClearSkipHistory(season) &&
            SmartSkipResolver.Resolve(cfg.SmartSkip, scope, 20, duration, false, null) ==
                new SkipOffer(new SkipRange(SkipPart.Intro, 14, 94), false, false),
            "confirmed rule stays manual after learning history is cleared");
    }
}
