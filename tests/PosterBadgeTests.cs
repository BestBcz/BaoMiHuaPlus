using BaoMiHuaPlus.Services;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;

internal static partial class Program
{
    private static void PosterBadgeTests()
    {
        // Exercise the installed host model with boundary inputs, without a media account or WinUI.
        var file = new MediaFile();
        Check(PosterFacts.Describe(null) == "" && PosterFacts.Describe(file) == "" &&
            PosterFacts.Progress(file) == "" && PosterFacts.Quality(null) == "",
            "empty metadata never creates a poster badge or tooltip");

        string Quality(uint width, uint height)
        {
            file.resolution_width = width;
            file.resolution_height = height;
            return PosterFacts.Quality(file);
        }

        Check(Quality(3840, 1600) == "4K" && Quality(4096, 2160) == "4K" &&
            Quality(7680, 4320) == "8K", "recognize cropped UHD and standard 4K and 8K frame sizes");
        Check(Quality(1920, 1080) == "1080p" && Quality(2560, 1440) == "1440p" &&
            Quality(1280, 720) == "720p", "standard resolution labels match source dimensions");
        Check(Quality(1920, 800) == "1920×800" && Quality(1080, 1920) == "1080×1920" &&
            Quality(0, 1080) == "" && Quality(uint.MaxValue, 2160) == "",
            "nonstandard aspect ratios retain exact pixels and missing dimensions stay hidden");

        file.watched_duration = 1100;
        Check(PosterFacts.Progress(file) == "", "missing total duration suppresses progress");
        file.total_duration = 3600;
        Check(PosterFacts.Progress(file) == "30%", "poster progress uses completed whole percent");
        file.real_total_duration = 2200;
        Check(PosterFacts.Progress(file) == "50%", "poster uses the host's preferred real duration");
        file.watched_duration = 1;
        Check(PosterFacts.Progress(file) == "<1%", "a started film never reports zero percent");
        file.watched_duration = 2199;
        Check(PosterFacts.Progress(file) == "99%", "near completion cannot round up to watched");
        file.watched_duration = 2201;
        Check(PosterFacts.Progress(file) == "", "stale position beyond the duration stays hidden");
        file.watched_duration = uint.MaxValue;
        file.real_total_duration = uint.MaxValue;
        Check(PosterFacts.Progress(file) == "100%", "progress arithmetic cannot overflow");

        file = new MediaFile
        {
            id = Guid.NewGuid().ToString("N"), resolution_width = 3840, resolution_height = 1600,
            total_duration = 5400, size = 1536UL * 1024 * 1024
        };
        Check(PosterFacts.Describe(file) == "3840×1600 · 1.5 GiB · 01:30:00 · 平均总码率约 2.39 Mbps",
            "file hints include dimensions, size, time and the computed all-stream average rate");
        var settings = PosterWallSettings.ForNewInstall();
        var initial = PosterFacts.Key(file, settings, true, false);
        file.size++;
        Check(initial != PosterFacts.Key(file, settings, true, false) &&
            !initial.Details && PosterFacts.Key(file, settings, true, true).Details,
            "bitrate uses file size even when the native tooltip has priority");
        initial = PosterFacts.Key(file, settings, true, false);
        file.watched_duration = 10;
        Check(initial != PosterFacts.Key(file, settings, true, false),
            "in-place playback updates invalidate poster progress");
        var series = PosterFacts.Key(file, settings, false, true);
        file.watched_duration++;
        Check(series == PosterFacts.Key(file, settings, false, true) && !series.Progress,
            "episode progress does not redraw the series card");
        settings.ShowQuality = false;
        Check(series != PosterFacts.Key(file, settings, false, true), "poster settings invalidate cached content");
        Check(PosterFacts.Describe(new MediaFile { size = 1 }) == "1 B" &&
            PosterFacts.Describe(new MediaFile { total_duration = 90001 }) == "25:00:01",
            "partial media metadata needs no placeholders and long durations do not wrap");
    }
}
