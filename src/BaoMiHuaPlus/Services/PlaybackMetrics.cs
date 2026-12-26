namespace BaoMiHuaPlus.Services;

// Monotonic times. A seek is complete only after a real position notification and Playing.
internal sealed class PlaybackMetrics(long loadAt, long startAt)
{
    internal long LoadMs { get; private set; } = -1;
    internal long StartupMs { get; private set; } = -1;
    internal long LoadToPlayingMs { get; private set; } = -1;
    internal long BeforeLoadMs => loadAt - startAt;
    internal int CompletedSeeks { get; private set; }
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
        if (StartupMs < 0)
        {
            StartupMs = now - startAt;
            LoadToPlayingMs = now - loadAt;
        }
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
        CompletedSeeks++;
        _seekAt = -1;
    }
}
