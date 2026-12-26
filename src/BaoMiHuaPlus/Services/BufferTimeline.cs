namespace BaoMiHuaPlus.Services;

internal readonly record struct BufferSegment(double Start, double End, long Updated);

// A load owns its own timeline. The kernel exposes a forward duration and a cumulative
// hit counter, not a map of disk extents. Never infer coverage between distant samples.
internal sealed class BufferTimeline
{
    internal const int Limit = 64;
    private readonly List<BufferSegment> _segments = [];
    internal IReadOnlyList<BufferSegment> Segments => _segments;
    internal long Revision { get; private set; }
    internal double Duration => _duration;
    private double _duration, _target = -1, _priorAhead = -1;
    private long _seekAt, _hits;

    internal bool Contains(double seconds) => _segments.Any(s => s.Start <= seconds && seconds < s.End);

    internal void Seek(double target, long now, long hits)
    {
        _target = target;
        _seekAt = now;
        _hits = hits;
    }

    internal void Sample(double pos, double ahead, double duration, long now, long hits, bool dragging)
    {
        if (dragging || duration <= 0 || pos < 0 || pos > duration || ahead < 0 || !double.IsFinite(pos + ahead + duration)) return;
        if (_duration > 0 && Math.Abs(duration - _duration) > 2)
        {
            _segments.Clear();
            Revision++;
            _target = -1;
            _priorAhead = -1;
        }
        _duration = duration;

        if (_target >= 0)
        {
            long elapsed = now - _seekAt;
            // Position and network statistics arrive independently. Don't paste the
            // previous download window at the new playhead during a seek.
            if (elapsed < 1200 || elapsed < 4000 && (Math.Abs(pos - _target) > 4 || ahead == _priorAhead)) return;
            bool hit = _hits >= 0 && hits > _hits;
            if (ahead <= 0.05)
            {
                if (elapsed < 2500) return;
                if (!hit && Math.Abs(pos - _target) <= 4) TrimAt(pos);
            }
            _target = -1;
        }
        _priorAhead = ahead;
        if (ahead <= 0.05) return;
        double start = pos, end = Math.Min(duration, pos + ahead);
        if (end <= start) return;

        int index = 0;
        while (index < _segments.Count && _segments[index].End < start - 0.1) index++;
        if (index < _segments.Count && _segments[index].Start <= start && _segments[index].End >= end)
        {
            // Refresh eviction age without invalidating identical geometry.
            _segments[index] = _segments[index] with { Updated = now };
            return;
        }
        while (index < _segments.Count && _segments[index].Start <= end + 0.1)
        {
            var existing = _segments[index];
            start = Math.Min(start, existing.Start);
            end = Math.Max(end, existing.End);
            _segments.RemoveAt(index);
        }
        _segments.Insert(index, new(start, end, now));
        Revision++;
        if (_segments.Count > Limit)
        {
            int oldest = 0;
            for (int i = 1; i < _segments.Count; i++)
                if (_segments[i].Updated < _segments[oldest].Updated) oldest = i;
            _segments.RemoveAt(oldest);
        }
    }

    private void TrimAt(double pos)
    {
        int i = _segments.FindIndex(s => s.Start <= pos && pos < s.End);
        if (i < 0) return;
        if (pos <= _segments[i].Start + 0.1) _segments.RemoveAt(i);
        else _segments[i] = _segments[i] with { End = pos };
        Revision++;
    }
}

// Both position events and the seek bar share this gate for one playback session.
// Prefer the playback event, but let a visible bar poll while playback is paused.
internal sealed class BufferSampleGate
{
    private long _next;

    internal bool TryBegin(long now, bool fallback, bool dragging, bool enabled, bool statsDue)
    {
        if (dragging || (!enabled && (fallback || !statsDue))) return false;
        long next = Interlocked.Read(ref _next);
        if (now < next || (fallback && next != 0 && now - next < 250)) return false;
        return Interlocked.CompareExchange(ref _next, long.MaxValue, next) == next;
    }

    internal void End(long now) => Interlocked.Exchange(ref _next, now + 500);
}

// The seek bar owns its copy. Timeline and revision are read together under the
// playback lock, while layout, drawing and invalidation stay on the UI thread.
internal sealed class BufferFrame
{
    private BufferTimeline? _source;
    private long _revision;
    private bool _dirty = true;
    private double _width, _left, _top;
    private readonly List<BufferSegment> _ranges = [];
    internal IReadOnlyList<BufferSegment> Ranges => _ranges;
    internal double Duration { get; private set; }

    internal void Read(BufferTimeline source)
    {
        if (!ReferenceEquals(source, _source) || source.Revision != _revision)
        {
            _source = source;
            _revision = source.Revision;
            _ranges.Clear();
            _ranges.AddRange(source.Segments);
            _dirty = true;
        }
        if (Duration != source.Duration)
        {
            Duration = source.Duration;
            _dirty = true;
        }
    }

    internal void Invalidate() => _dirty = true;

    internal bool NeedsDraw(double width, double left, double top)
    {
        if (!_dirty && _width == width && _left == left && _top == top) return false;
        _dirty = false;
        _width = width;
        _left = left;
        _top = top;
        return true;
    }
}
