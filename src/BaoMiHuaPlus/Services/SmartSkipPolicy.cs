namespace BaoMiHuaPlus.Services;

internal enum SkipPart { Intro, Outro }

internal readonly record struct SkipRange(SkipPart Part, double Start, double End)
{
    // Leave the host a playable tail. Seeking to EOF can trigger completion or autoplay.
    internal bool IsValid(double duration) =>
        Part is SkipPart.Intro or SkipPart.Outro &&
        double.IsFinite(duration) && double.IsFinite(Start) && double.IsFinite(End) &&
        Start >= 0 && Start < End && End <= duration - 1;
}

internal readonly record struct SkipDecision(bool Show, bool Execute, bool CanUndo, int Countdown);

// One instance per viewing. Rebind the same instance for a retry or quality change.
internal sealed class SmartSkipPolicy
{
    private const int CountdownMs = 3000;
    private const int UndoMs = 8000;
    private const int MaxTickGapMs = 5000;
    private const int StalledMs = 1500;
    private const int NativeGraceMs = 750;
    private readonly HashSet<SkipPart> _handled = [];
    private readonly Queue<(long At, double SeenBefore)> _unmarked = new(4);
    private double? _unmarkedFrom;
    private SkipRange? _active;
    private bool _canAuto;
    private long? _started;
    private double _furthest = -1;
    private double _previous = double.NaN;
    private long _previousAt;
    private long _lastProgressAt;
    private double? _undo;
    private long _skippedAt;

    internal SkipDecision Tick(double position, double duration, SkipRange? range, bool automatic,
        bool playing, bool seeking, long nowMs, bool native = false)
    {
        bool valid = double.IsFinite(position) && double.IsFinite(duration) && duration > 0 &&
            position >= 0 && position <= duration;
        double seen = _furthest;
        long elapsed = nowMs - _previousAt;
        double delta = position - _previous;
        // Ignore small clock jitter. A discontinuity without a seek notification is
        // still not evidence that the viewer played across the boundary.
        bool jump = delta < -0.25 || delta > elapsed * 0.004 + 0.75;
        bool advancing = playing && delta > 0 && elapsed is > 0 and <= MaxTickGapMs && !jump;
        _previous = valid && !seeking ? position : double.NaN;
        _previousAt = nowMs;
        // Loading at zero is not a viewed frame. A real seek or rebind still
        // consumes the initial-start opportunity, even at position zero.
        if (valid && (playing || position > 0)) _furthest = Math.Max(_furthest, position);
        if (seeking) _furthest = Math.Max(0, _furthest);

        if (nowMs - _skippedAt >= UndoMs) _undo = null;
        // The host may show its button a few polls after crossing a marker. Keep
        // only recent, uninterrupted playback evidence, never a resumed position.
        bool starting = valid && seen < 0 && position <= 1;
        if (!valid || !playing || seeking || jump || _undo.HasValue ||
            (!starting && elapsed >= StalledMs))
            ClearEntryEvidence();
        else if (range == null && (starting || advancing))
        {
            _unmarkedFrom ??= seen;
            if (_unmarked.Count == 4) _unmarked.Dequeue();
            _unmarked.Enqueue((nowMs, seen));
        }
        while (_unmarked.TryPeek(out var old) && nowMs - old.At > NativeGraceMs)
            _unmarked.Dequeue();
        bool lateNative = native && range is { } marker && CrossedNativeMarker(marker, seen, advancing);
        if (range.HasValue) ClearEntryEvidence();

        if (_undo.HasValue || !valid || range is not { } part || !part.IsValid(duration) ||
            position < part.Start || position >= part.End || _handled.Contains(part.Part))
        {
            _active = null;
            return new(false, false, _undo.HasValue, 0);
        }

        if (_active != part)
        {
            _active = part;
            _started = null;
            // A late local edit or a rewind must never re-arm the countdown.
            _canAuto = starting || (seen < part.Start && advancing) || lateNative;
        }
        if (!automatic || seeking || jump) _canAuto = false;
        if (!_canAuto || !playing)
        {
            // Paused time must never count towards the three seconds to cancel.
            _started = null;
            return new(true, false, false, 0);
        }

        // Playing can survive a stall. Ignore repeated clock values briefly, then
        // wait for progress. After a stall or a blocked UI, offer a full countdown.
        // Evaluate the gap before recording this tick. The media clock may
        // advance through the entire cancel window while the UI is blocked.
        if (_started.HasValue && nowMs - _lastProgressAt >= StalledMs)
        {
            if (!(delta > 0)) return new(true, false, false, 0);
            _started = null;
        }
        if (!_started.HasValue || advancing) _lastProgressAt = nowMs;
        _started ??= nowMs;
        long remaining = CountdownMs - (nowMs - _started.Value);
        if (remaining > 0) return new(true, false, false, (int)((remaining + 999) / 1000));

        _handled.Add(part.Part);
        return new(true, true, false, 0);
    }

    internal void Cancel()
    {
        if (_active is { } part) _handled.Add(part.Part);
        _active = null;
    }

    // Call after a successful manual or automatic seek with the pre-seek position.
    internal void MarkSkipped(double position, long nowMs)
    {
        if (_active is not { } part || !double.IsFinite(position) ||
            position < part.Start || position >= part.End) return;
        _handled.Add(part.Part);
        _active = null;
        _undo = position;
        _skippedAt = nowMs;
    }

    internal double? TakeUndo(long nowMs)
    {
        var target = _undo;
        _undo = null;
        return nowMs - _skippedAt < UndoMs ? target : null;
    }

    private bool CrossedNativeMarker(SkipRange marker, double seen, bool advancing)
    {
        // Require uninterrupted playback from before the actual marker. Seeking
        // or resuming in the first second of an outro must not count as entry.
        if (_unmarkedFrom is not double from || from >= marker.Start) return false;

        // The host uses whole seconds: intro requires elapsed > 0, outro requires
        // remaining < relative_end. Measure UI latency from eligibility, not
        // from the marker. At half speed these can be two wall seconds apart.
        double eligible = marker.Part == SkipPart.Intro ? Math.Max(1, marker.Start) : marker.Start + 1;
        return (advancing && seen < eligible) ||
            (_unmarked.TryPeek(out var sample) && sample.SeenBefore < eligible);
    }

    private void ClearEntryEvidence()
    {
        _unmarked.Clear();
        _unmarkedFrom = null;
    }

    public void Suspend()
    {
        _active = null;
        _started = null;
        _canAuto = false;
        ClearEntryEvidence();
        _previous = double.NaN;
    }

    internal void Rebind()
    {
        Suspend();
        _undo = null;
        _furthest = Math.Max(0, _furthest);
    }
}
