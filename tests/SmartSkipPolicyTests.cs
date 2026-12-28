using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void SmartSkipPolicyTests()
    {
        // Deterministic boundary inputs, in seconds of media and milliseconds of wall time.
        const double duration = 120;
        var opening = new SkipRange(SkipPart.Intro, 0, 12);
        var intro = new SkipRange(SkipPart.Intro, 10, 20);
        var outro = new SkipRange(SkipPart.Outro, 100, 119);
        Check(opening.IsValid(duration) && outro.IsValid(duration) &&
            !(outro with { End = 119.01 }).IsValid(duration) &&
            !(outro with { End = duration }).IsValid(duration), "skip never targets the final second");
        Check(!opening.IsValid(double.NaN) && !opening.IsValid(double.PositiveInfinity) &&
            !opening.IsValid(0) && !(intro with { Start = -1 }).IsValid(duration) &&
            !(intro with { End = intro.Start }).IsValid(duration) &&
            !(intro with { End = 9 }).IsValid(duration) &&
            !(intro with { End = double.NaN }).IsValid(duration) &&
            !(intro with { Part = (SkipPart)99 }).IsValid(duration), "skip rejects malformed ranges and durations");

        var policy = new SmartSkipPolicy();
        SkipDecision At(double position, long ms, SkipRange? range, bool auto = true,
            bool playing = true, bool seeking = false, bool native = false) =>
            policy.Tick(position, duration, range, auto, playing, seeking, ms, native);
        var manual = new SkipDecision(true, false, false, 0);

        Check(At(0, 0, opening).Countdown == 3 && At(1, 999, opening).Countdown == 3 &&
            At(1, 1000, opening).Countdown == 2 && At(2, 2000, opening).Countdown == 1 &&
            At(2.99, 2999, opening).Countdown == 1 && At(3, 3000, opening).Execute,
            "opening from zero allows three full seconds to cancel");
        Check(!At(3.1, 3100, opening).Show && !At(7, 7000, opening).Execute,
            "automatic request issued once even if the host rejects the jump");

        policy = new();
        Check(!At(9.8, 0, null).Show && At(10, 200, intro).Countdown == 3,
            "natural entry works even if the caller supplies no range outside the marker");
        policy.Cancel();
        policy.Rebind();
        Check(At(13, 3300, intro) == default && At(9, 3500, null, seeking: true) == default &&
            At(10, 4500, intro) == default, "cancel survives reload and manual replay");
        At(99, 94000, null);
        Check(At(100, 95000, outro).Countdown == 3 && At(101, 96000, outro).Countdown == 2 &&
            At(102, 97000, outro).Countdown == 1 && At(103, 98000, outro).Execute,
            "cancelling the intro leaves the outro independent");
        policy.MarkSkipped(103, 98000);
        Check(At(119, 98100, null, seeking: true) == new SkipDecision(false, false, true, 0) &&
            At(119.5, 105999, null).CanUndo && policy.TakeUndo(105999) == 103 &&
            policy.TakeUndo(105999) == null, "undo returns the pre-seek position just once, even outside the range");
        Check(At(103, 106000, outro, seeking: true) == default &&
            At(106, 109000, outro) == default, "undo cannot trigger another skip");

        policy = new();
        Check(At(0, 0, opening, auto: false) == manual && At(4, 4000, opening) == manual,
            "prompt-only entry never starts counting down mid-range");
        policy.MarkSkipped(4, 4000);
        Check(!At(19, 12000, null).CanUndo && policy.TakeUndo(12000) == null,
            "manual skip undo expires at eight seconds");
        policy.Rebind();
        Check(At(0, 13000, opening) == default, "completed skip remains handled after reload");

        policy = new();
        Check(At(12, 0, intro) == manual && At(15, 3000, intro) == manual &&
            At(20, 8000, intro) == default, "resume inside a marker prompts only and the end is exclusive");
        At(8, 8500, null, seeking: true);
        At(9, 9500, null);
        Check(At(10, 10500, intro) == manual, "replaying a watched section cannot re-arm automation");
        policy = new();
        At(9.9, 0, null);
        Check(At(10, 100, intro, seeking: true) == manual && At(13, 3100, intro) == manual,
            "a short manual seek across a boundary is not natural playback");
        policy = new();
        At(2, 0, null);
        Check(At(15, 100, intro) == manual, "an unreported position jump cannot start automatic skip");

        policy = new();
        At(0, 0, opening);
        Check(At(2, 3000, opening, playing: false) == manual &&
            At(2, 15000, opening).Countdown == 3, "pause prevents execution and restarts the countdown");
        Check(At(6, 18000, opening, seeking: true) == manual && At(9, 21000, opening) == manual,
            "seek at countdown expiry wins over automatic skip");
        policy = new();
        At(0, 0, opening);
        Check(At(6, 6000, opening) == new SkipDecision(true, false, false, 3) &&
            At(7, 7000, opening).Countdown == 2 &&
            At(8, 8000, opening).Countdown == 1 && At(9, 9000, opening).Execute,
            "blocked UI must offer three new seconds before automatic skip");
        foreach (int gap in new[] { 1500, 3000, 4000, 5000 })
        {
            policy = new();
            At(0, 0, opening);
            double resumed = gap / 1000d;
            Check(At(resumed, gap, opening) == new SkipDecision(true, false, false, 3) &&
                At(resumed + 1, gap + 1000, opening).Countdown == 2 &&
                At(resumed + 2, gap + 2000, opening).Countdown == 1 &&
                At(resumed + 3, gap + 3000, opening).Execute,
                $"UI gap of {gap} ms with an advancing clock restarts the cancel window");
        }
        policy = new();
        At(0, 0, opening);
        At(1, 1000, opening);
        At(4, 4000, opening);
        policy.Cancel();
        Check(At(5, 5000, opening) == default, "cancel still works after the UI resumes");
        policy = new();
        At(0, 0, opening);
        Check(At(0, 6000, opening) == manual && At(0.2, 6200, opening).Countdown == 3,
            "a blocked UI and a frozen clock wait for motion before restarting");
        policy = new();
        At(0, 0, opening);
        Check(At(0, 500, opening).Countdown == 3 && At(0, 1500, opening) == manual &&
            At(0, 3000, opening) == manual && At(0, 5000, opening) == manual &&
            At(0.2, 5200, opening).Countdown == 3 && At(1.2, 6200, opening).Countdown == 2 &&
            At(2.2, 7200, opening).Countdown == 1 && At(3.2, 8200, opening).Execute,
            "a frozen media clock in Playing waits for motion and restarts the countdown");
        policy = new();
        At(0, 0, opening);
        At(1, 1000, opening);
        Check(At(1, 3000, opening) == manual && At(1.2, 3200, opening).Countdown == 3,
            "progress before a stall cannot trigger an expired countdown");
        policy = new();
        At(0, 0, opening);
        policy.Rebind();
        Check(At(0, 1000, opening) == manual && At(3, 4000, opening) == manual,
            "retry from zero cannot restart an interrupted countdown");
        policy = new();
        At(0, 0, opening);
        Check(At(3, 3000, null) == default && At(4, 4000, opening) == manual,
            "a missing or host-owned range interrupts the countdown");
        Check(At(double.NaN, 5000, opening) == default &&
            At(6, 6000, opening with { End = duration }) == default, "invalid samples stay hidden");

        policy = new();
        policy.Suspend();
        At(0, 0, null, auto: false);
        Check(At(0.25, 250, opening, native: true).Countdown == 3 &&
            At(1.25, 1250, opening, native: true).Countdown == 2 &&
            At(2.25, 2250, opening, native: true).Countdown == 1 &&
            At(3, 3000, opening, native: true).Countdown == 1 &&
            At(3.25, 3250, opening, native: true).Execute,
            "initial loading and a delayed native button still allow three full seconds to cancel");
        policy.MarkSkipped(3.25, 3250);
        policy.Suspend();
        Check(At(12, 3500, null).CanUndo && policy.TakeUndo(3500) == 3.25,
            "temporary loss of seekability preserves undo");

        void StartWithoutMarker()
        {
            policy = new();
            At(0, 0, null, playing: false);
            At(0, 250, null);
            At(0.5, 750, null);
        }
        StartWithoutMarker();
        At(1, 1250, null);
        Check(At(1.75, 2000, opening, native: true).Countdown == 3,
            "loading at zero preserves the first eligible second plus UI grace");
        policy.Cancel();
        Check(At(2, 2250, opening, native: true) == default, "cancel a delayed native opening");
        StartWithoutMarker();
        At(1, 1250, null);
        Check(At(1.751, 2001, opening, native: true) == manual,
            "a native intro arriving after the eligibility grace stays manual");
        StartWithoutMarker();
        At(0.6, 1000, null, playing: false);
        Check(At(1, 1500, opening, native: true) == manual, "pause clears evidence of a natural start");
        StartWithoutMarker();
        At(0.75, 1000, null, seeking: true);
        Check(At(1, 1250, opening, native: true) == manual, "a seek before one second cannot arm a native intro");
        StartWithoutMarker();
        policy.Rebind();
        Check(At(1, 1250, opening, native: true) == manual, "a reloaded opening stays manual");
        StartWithoutMarker();
        policy.Suspend();
        Check(At(1, 1250, opening, native: true) == manual, "suspend discards unconfirmed opening evidence");
        StartWithoutMarker();
        Check(At(1, 1250, opening) == manual, "the first-second exception never arms a late local rule");
        StartWithoutMarker();
        Check(At(1, 2750, opening, native: true) == manual, "an interrupted initial clock stays manual");
        policy = new();
        for (int ms = 0; ms < 2000; ms += 250) At(ms / 2000d, ms, null);
        Check(At(1, 2000, opening, native: true).Countdown == 3,
            "at half speed the native opening still waits for one second of media");

        void BeforeDelayedMarker()
        {
            policy = new();
            At(9.75, 0, null, auto: false);
            At(10, 250, null, auto: false);
        }
        BeforeDelayedMarker();
        Check(At(10.25, 500, intro, native: true).Countdown == 3,
            "natural crossing before the official button appears is remembered");
        BeforeDelayedMarker();
        At(10.25, 500, null, auto: false);
        At(10.5, 750, null, auto: false);
        Check(At(10.75, 1000, intro, native: true).Countdown == 3,
            "native marker grace covers three polling intervals");
        BeforeDelayedMarker();
        Check(At(10.75, 1001, intro, native: true) == manual,
            "no native automatic skip after the grace period");
        BeforeDelayedMarker();
        Check(At(10.25, 500, intro) == manual, "late local markers have no grace period");
        BeforeDelayedMarker();
        At(10, 500, null, auto: false, playing: false);
        Check(At(10.25, 750, intro, native: true) == manual, "pause clears native crossing evidence");
        BeforeDelayedMarker();
        At(10.1, 500, null, auto: false, seeking: true);
        Check(At(10.25, 750, intro, native: true) == manual, "seek clears native crossing evidence");
        BeforeDelayedMarker();
        policy.Suspend();
        Check(At(10.25, 500, intro, native: true) == manual, "suspension clears native crossing evidence");
        BeforeDelayedMarker();
        policy.Rebind();
        Check(At(10.25, 500, intro, native: true) == manual, "reload clears native crossing evidence");
        policy = new();
        At(13, 0, null, auto: false);
        Check(At(13.25, 250, intro, native: true) == manual, "resuming inside a native marker cannot arm it");
    }
}
