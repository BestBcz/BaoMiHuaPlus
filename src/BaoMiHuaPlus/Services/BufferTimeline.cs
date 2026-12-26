namespace BaoMiHuaPlus.Services;

internal readonly record struct BufferSegment(double Start, double End, long Updated);

// A load owns its own timeline. The kernel exposes a forward duration and a cumulative
// hit counter, not a map of disk extents. Never infer coverage between distant samples.
internal sealed class BufferTimeline
{
    internal const int Limit = 64;
    private readonly List<BufferSegment> _segments = [];
    internal IReadOnlyList<BufferSegment> Segments => _segments;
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
            _target = -1;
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
        while (index < _segments.Count && _segments[index].Start <= end + 0.1)
        {
            var existing = _segments[index];
            start = Math.Min(start, existing.Start);
            end = Math.Max(end, existing.End);
            _segments.RemoveAt(index);
        }
        _segments.Insert(index, new(start, end, now));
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
    }
}
