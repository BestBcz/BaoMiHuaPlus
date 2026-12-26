namespace BaoMiHuaPlus.Services;

// Monotonic times. A seek is complete only after a real position notification and Playing.
internal sealed class PlaybackMetrics(long loadAt, long startAt)
{
    internal long LoadMs { get; private set; } = -1;
    internal long StartupMs { get; private set; } = -1;
    internal long LastSeekMs { get; private set; } = -1;
    internal int Stalls { get; private set; }
    internal string? ErrorStage { get; private set; }
    private long _waiting = -1, _waited, _seekAt = -1;
    private double _target;
    private bool _playing, _arrived;
    internal long WaitingMs(long now) => _waited + (_waiting < 0 ? 0 : now - _waiting);
    internal void Loaded(long now) => LoadMs = now - loadAt;

    private void StopWaiting(long now)
    {
        _waited = WaitingMs(now);
        _waiting = -1;
    }

    internal void Playing(long now)
    {
        _playing = true;
        if (StartupMs < 0) StartupMs = now - startAt;
        StopWaiting(now);
        CompleteSeek(now);
    }

    internal void Buffering(long now)
    {
        _playing = false;
        if (_waiting >= 0 || StartupMs < 0 || _seekAt >= 0) return;
        Stalls++;
        _waiting = now;
    }

    internal void Pause(long now)
    {
        _playing = false;
        StopWaiting(now);
        _seekAt = -1;
    }

    internal void Fail(long now)
    {
        ErrorStage = _seekAt >= 0 ? "跳转" : LoadMs < 0 ? "内核加载" :
            StartupMs < 0 ? "起播" : _waiting >= 0 ? "缓冲" : "播放";
        Pause(now);
    }

    internal void Seek(long now, double target)
    {
        StopWaiting(now);
        _target = target;
        _seekAt = now;
        _arrived = false;
        LastSeekMs = -1;
    }

    internal void Position(long now, double position)
    {
        if (_seekAt < 0) return;
        if (Math.Abs(position - _target) <= 3) _arrived = true;
        else if (now - _seekAt > 15000) _seekAt = -1;
        CompleteSeek(now);
    }

    private void CompleteSeek(long now)
    {
        if (_seekAt < 0 || !_playing || !_arrived) return;
        LastSeekMs = now - _seekAt;
        _seekAt = -1;
    }
}

// Tracks one contiguous estimate per load. Cache hits are evidence, not a byte-range map.
internal sealed class BufferRange
{
    private double _start = -1, _end = -1, _duration;
    private double _target = -1;
    private long _seekAt, _hits = -1;
    private bool _inside;

    internal void Seek(double target, long now, long hits)
    {
        _target = target;
        _seekAt = now;
        _hits = hits;
        _inside = _start >= 0 && target >= _start && target < _end - 0.5;
    }

    internal (double Start, double End)? Sample(double pos, double ahead, double duration,
        long now, long hits, bool dragging)
    {
        if (duration <= 0 || pos < 0 || !double.IsFinite(pos + ahead + duration)) return null;
        if (_duration > 0 && Math.Abs(_duration - duration) > 2)
        {
            _start = _end = _target = -1;
        }
        _duration = duration;
        (double, double)? Range() => _start >= 0 && _end > _start + 0.05
            ? (_start, Math.Min(_end, duration)) : null;
        if (dragging) return Range();

        if (_target >= 0)
        {
            long elapsed = now - _seekAt;
            bool arrived = Math.Abs(pos - _target) <= 4;
            bool hit = _inside && _hits >= 0 && hits > _hits;
            if (!arrived && elapsed < 4000) return _inside ? Range() : null;
            if (elapsed < 1200) return _inside ? Range() : null;
            if (!hit || !arrived) _start = _end = -1;
            if (ahead <= 0.05 && hit && elapsed < 2500) return Range();
            _target = -1;
        }
        if (ahead <= 0.05)
        {
            _end = Math.Min(_end, pos);
            return null;
        }

        var liveEnd = Math.Min(pos + ahead, duration);
        if (_start < 0 || pos < _start - 1 || pos > _end + 2)
        {
            _start = pos <= 1 ? 0 : pos;
            _end = liveEnd;
        }
        else
        {
            _start = Math.Min(pos, _start);
            if (liveEnd > _end || liveEnd < _end - 3) _end = liveEnd;
        }
        return Range();
    }
}
