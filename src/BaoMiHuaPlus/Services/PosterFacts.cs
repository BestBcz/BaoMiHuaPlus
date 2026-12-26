using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;

namespace BaoMiHuaPlus.Services;

internal static class PosterFacts
{
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    internal readonly record struct RenderKey(uint Width, uint Height, ulong Bytes, uint Duration,
        uint Watched, bool Single, bool Quality, bool Progress, bool Details);

    // The host mutates the same file object as playback advances. Snapshot only
    // values used by visible fields, including whether the host owns the hint.
    internal static RenderKey Key(MediaFile? file, PosterWallSettings settings, bool single, bool tipAvailable)
    {
        bool details = settings.ShowFileInfo && tipAvailable;
        bool progress = single && settings.ShowProgress;
        bool pixels = details || settings.ShowQuality;
        return new(pixels ? file?.resolution_width ?? 0 : 0, pixels ? file?.resolution_height ?? 0 : 0,
            details ? file?.size ?? 0 : 0, details || progress ? file?.display_total_duration ?? 0 : 0,
            progress ? file?.watched_duration ?? 0 : 0, single, settings.ShowQuality, progress, details);
    }

    // Cropped UHD cinema frames can have fewer than 2160 lines.
    // Never infer HDR, codec or dynamic range from a filename or poster.
    internal static string Quality(MediaFile? file)
    {
        if (file == null) return "";
        return (file.resolution_width, file.resolution_height) switch
        {
            (7680 or 8192, >= 2560 and <= 4320) => "8K",
            (3840 or 4096, >= 1280 and <= 2160) => "4K",
            (2560, 1440) => "1440p",
            (1920, 1080) => "1080p",
            (1280, 720) => "720p",
            _ => Pixels(file)
        };
    }

    private static string Pixels(MediaFile file) =>
        file.resolution_width is > 0 and <= 32768 && file.resolution_height is > 0 and <= 32768
            ? $"{file.resolution_width}×{file.resolution_height}" : "";

    internal static string Progress(MediaFile? file)
    {
        if (file == null) return "";
        uint watched = file.watched_duration;
        uint duration = file.display_total_duration;
        if (watched == 0 || watched > duration) return "";
        // Only a truly completed file gets a 100% badge.
        ulong percent = 100UL * watched / duration;
        return percent == 0 ? "<1%" : $"{percent}%";
    }

    internal static string Describe(MediaFile? file)
    {
        if (file == null) return "";
        var parts = new List<string>(4);
        string dimensions = Pixels(file);
        if (dimensions.Length > 0) parts.Add(dimensions);
        if (file.size > 0)
        {
            double size = file.size;
            int index = 0;
            while (size >= 1024 && index < SizeUnits.Length - 1) { size /= 1024; index++; }
            parts.Add(FormattableString.Invariant($"{size:0.##} {SizeUnits[index]}"));
        }
        uint seconds = file.display_total_duration;
        if (seconds > 0) parts.Add($"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}");
        if (seconds > 0 && file.size > 0)
        {
            // Whole-file average including audio, subtitles and container overhead.
            double rate = file.size * 8d / seconds / 1_000_000d;
            if (rate >= 0.01) parts.Add(FormattableString.Invariant($"平均总码率约 {rate:0.##} Mbps"));
        }
        return string.Join(" · ", parts);
    }
}
