using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void PlaybackRefreshTests()
    {
        // Deterministic timestamps exercise the admission policy without sleeping.
        var samples = new BufferSampleGate();
        int admitted = 0;
        Parallel.For(0, 16, i =>
        {
            if (samples.TryBegin(0, fallback: i % 2 == 0, dragging: false, enabled: true, statsDue: false))
                Interlocked.Increment(ref admitted);
        });
        Check(admitted == 1 && !samples.TryBegin(1000, false, false, true, false),
            "only one seek bar or playback event can sample a session at a time");
        samples.End(0);
        Check(!samples.TryBegin(499, false, false, true, false) &&
              !samples.TryBegin(500, true, false, true, false) &&
              samples.TryBegin(500, false, false, true, false),
            "playback samples continue at 500 ms without a visible bar and take priority over polling");
        samples.End(500);
        Check(!samples.TryBegin(1249, true, false, true, false) &&
              samples.TryBegin(1250, true, false, true, false),
            "visible bar resumes sampling when playback events stop");
        samples.End(1250);
        Check(!samples.TryBegin(2200, true, true, true, true) &&
              !samples.TryBegin(2200, false, false, false, false) &&
              !samples.TryBegin(2200, true, false, false, true) &&
              samples.TryBegin(2200, false, false, false, true),
            "dragging skips polling and disabled bars only admit due playback diagnostics");
        samples.End(2200);

        var timeline = new BufferTimeline();
        var frame = new BufferFrame();
        timeline.Sample(10, 60, 300, 1000, 1, false);
        frame.Read(timeline);
        Check(frame.NeedsDraw(600, 0, 0) && !frame.NeedsDraw(600, 0, 0),
            "first visible frame draws once");
        timeline.Sample(11, 59, 300, 1500, 1, false);
        frame.Read(timeline);
        Check(timeline.Segments.Single().Updated == 1500 && !frame.NeedsDraw(600, 0, 0),
            "contained samples refresh eviction age without redrawing");
        timeline.Sample(11, 59, 301, 2000, 1, false);
        frame.Read(timeline);
        Check(frame.Duration == 301 && frame.NeedsDraw(600, 0, 0),
            "duration corrections rescale an otherwise unchanged timeline");
        Check(frame.NeedsDraw(800, 0, 0) && frame.NeedsDraw(800, 5, 0) &&
              frame.NeedsDraw(800, 5, 1) && !frame.NeedsDraw(800, 5, 1),
            "track width and transformed origin changes invalidate the frame");
        frame.Invalidate();
        frame.Read(timeline);
        Check(frame.NeedsDraw(800, 5, 1), "reopening or remounting a hidden bar forces an immediate redraw");

        var next = new BufferTimeline();
        next.Sample(100, 20, 301, 2500, 1, false);
        frame.Read(next);
        Check(next.Revision == timeline.Revision && frame.Ranges.Single().Start == 100 &&
              frame.NeedsDraw(800, 5, 1), "switching episodes discards equal-revision frame data");
        next.Sample(100, 50, 301, 3000, 1, false);
        frame.Read(next);
        Check(frame.Ranges.Single().End == 150 && frame.NeedsDraw(800, 5, 1),
            "buffer growth while paused repaints the bar");
        next.Seek(115, 3500, 1);
        next.Sample(115, 0, 301, 6500, 1, false);
        frame.Read(next);
        Check(frame.Ranges.Single().End == 115 && frame.NeedsDraw(800, 5, 1),
            "a confirmed seek miss trims and repaints prior coverage");
        next.Sample(115, 0, 500, 7000, 1, false);
        frame.Read(next);
        Check(frame.Ranges.Count == 0, "a changed media duration clears stale ranges");
    }
}
