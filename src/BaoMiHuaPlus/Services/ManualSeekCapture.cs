namespace BaoMiHuaPlus.Services;

// One recorder per playback item. A Position setter by itself is never evidence
// of intent: require a seek-bar gesture or the host's right-arrow accelerator.
internal sealed class ManualSeekCapture
{
    private const int CommitWindowMs = 500;
    private const int KeyBurstMs = 1500;
    private const int SettleMs = 2000;
    private readonly object _gate = new();
    private enum Phase { Idle, Dragging, Released, Forward }
    private Phase _phase;
    private double _from, _duration;
    private double? _target, _landed;
    private long _at, _landedAt;
    private bool _committed;
    private int _advances;
    private double _lastPosition;

    internal void Cancel()
    {
        lock (_gate) _phase = Phase.Idle;
    }

    internal void Begin(double position, double duration, bool keyboard, long now)
    {
        lock (_gate)
        {
            // Treat quick repeated advances as one jump from the initial position.
            bool extend = keyboard && _phase == Phase.Forward && now - _at is >= 0 and <= KeyBurstMs &&
                Math.Abs(duration - _duration) < 1 && position >= _from;
            if (!extend)
            {
                _from = position;
                _duration = duration;
            }
            _phase = keyboard ? Phase.Forward : Phase.Dragging;
            _at = now;
            _landed = _target = null;
            _committed = false;
        }
    }

    internal void Release(long now)
    {
        lock (_gate)
        {
            if (_phase != Phase.Dragging) return;
            _phase = now - _at is >= 0 and <= 15000 ? Phase.Released : Phase.Idle;
            _at = now;
        }
    }

    internal void Target(double target, long now)
    {
        lock (_gate)
        {
            if (_phase == Phase.Idle) return;
            // The host can defer the final Position assignment until after release.
            if ((_phase != Phase.Dragging && now - _at > CommitWindowMs) ||
                (_committed && _target != target) ||
                !double.IsFinite(target) || target < 0 || target > _duration)
            {
                _phase = Phase.Idle;
                return;
            }
            // One commit per key or released drag. Another distinct write without
            // a new input might be a host seek, even within the debounce window.
            _committed = _phase != Phase.Dragging;
            _landed = null;
            _target = target;
        }
    }

    internal SkipSample? Observe(int episode, double position, double duration, bool playing, long now)
    {
        lock (_gate)
        {
            if (_phase == Phase.Idle) return null;
            long elapsed = now - _at;
            if (elapsed < 0 || elapsed > 15000 || !double.IsFinite(position) || !double.IsFinite(duration) ||
                Math.Abs(duration - _duration) >= 1 || position < 0 || position > duration ||
                (_phase != Phase.Dragging && _target == null && elapsed > CommitWindowMs))
            {
                _phase = Phase.Idle;
                return null;
            }
            if (_phase == Phase.Dragging || _target is not double target) return null;
            if (!playing)
            {
                _landed = null;
                return null;
            }
            // Wait for the media clock, not the slider preview. A failed or quickly
            // corrected seek must not leave a learned marker.
            if (_landed is not double landed)
            {
                if (Math.Abs(position - target) <= 3)
                {
                    _landed = position;
                    _lastPosition = position;
                    _advances = 0;
                    _landedAt = now;
                }
                return null;
            }
            long delta = now - _landedAt;
            if (position < _lastPosition - 0.5 || position - landed > delta * 0.004 + 1)
            {
                _phase = Phase.Idle;
                return null;
            }
            if (position > _lastPosition) _advances++;
            _lastPosition = position;
            // A fast player can finish the five-second tail before two real
            // seconds pass. Require several advancing samples for that case.
            bool fastTail = duration - target <= 10 && delta >= 750 && _advances >= 3 && position - landed >= 2;
            if (!fastTail && (delta < SettleMs || position - landed < 1)) return null;
            _phase = Phase.Idle;
            return SkipLearning.FromSeek(episode, _from, target, _duration);
        }
    }
}
