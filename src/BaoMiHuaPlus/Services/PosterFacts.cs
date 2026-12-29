using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;

namespace BaoMiHuaPlus.Services;

internal static class PosterFacts
{
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    internal readonly record struct RenderKey(uint Width, uint Height, ulong Bytes, uint Duration,
        uint Watched, bool Single, bool Quality, bool Progress, bool Details, string? Episode, PosterTags Tags);

    // The host mutates the same file object as playback advances. Snapshot only
    // values used by visible fields, including whether the host owns the hint.
    internal static RenderKey Key(MediaFile? file, PosterWallSettings settings, bool single, bool tipAvailable,
        string? lastEpisode = null, PosterTags? tags = null)
    {
        bool details = settings.ShowFileInfo && tipAvailable;
        bool progress = single && settings.ShowProgress;
        bool info = details || settings.ShowQuality;
        return new(info ? file?.resolution_width ?? 0 : 0, info ? file?.resolution_height ?? 0 : 0,
            info ? file?.size ?? 0 : 0, info || progress ? file?.display_total_duration ?? 0 : 0,
            progress ? file?.watched_duration ?? 0 : 0, single, settings.ShowQuality, progress, details,
            !single && settings.ShowProgress ? lastEpisode : null,
            info ? tags ?? PosterTags.FromPath(file?.drive_path_info?.file_path) : default);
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

    private static string? AverageRate(MediaFile? file, bool compact = false)
    {
        if (file == null || file.display_total_duration == 0 || file.size == 0) return null;
        // Includes audio, subtitles and container overhead, not just video.
        double rate = file.size * 8d / file.display_total_duration / 1_000_000d;
        if (rate < 0.01) return null;
        if (compact && rate >= 100) return FormattableString.Invariant($"{rate:0} Mbps");
        if (compact && rate >= 10) return FormattableString.Invariant($"{rate:0.#} Mbps");
        return FormattableString.Invariant($"{rate:0.##} Mbps");
    }

    internal static string QualityBadge(MediaFile? file, RenderKey key)
    {
        if (!key.Quality || file == null) return "";
        var lines = new List<string>(4);
        string quality = Quality(file);
        if (quality.Length > 0) lines.Add(key.Single ? quality : "文件 " + quality);
        string? source = key.Tags.Source;
        if (key.Single && quality.Length is > 0 and <= 5 && key.Tags.Imax != true && source != null)
        {
            lines[0] += " " + source;
            source = null;
        }
        if (key.Tags.Imax == true)
        {
            if (key.Single && quality.Length is > 0 and <= 5) lines[0] += " · IMAX";
            else lines.Add("IMAX");
        }
        else if (key.Tags.Imax == null && PosterTags.ImaxRatio(key.Width, key.Height) != null)
            lines.Add("疑似 IMAX");
        if (source != null) lines.Add(source);
        if (AverageRate(file, compact: true) is { } rate) lines.Add(rate);
        return string.Join("\n", lines);
    }

    internal static string Describe(MediaFile? file, PosterTags? tags = null)
    {
        if (file == null) return "";
        var parts = new List<string>(6);
        var name = tags ?? PosterTags.FromPath(file.drive_path_info?.file_path);
        if (name.Source != null) parts.Add(name.Source);
        string dimensions = Pixels(file);
        if (dimensions.Length > 0) parts.Add(dimensions);
        if (name.Imax == true) parts.Add("IMAX（文件名标注）");
        if (PosterTags.ImaxRatio(file.resolution_width, file.resolution_height) is { } ratio)
            parts.Add($"画幅约 {ratio}" + (name.Imax == null ? "（疑似 IMAX）" : ""));
        if (file.size > 0)
        {
            double size = file.size;
            int index = 0;
            while (size >= 1024 && index < SizeUnits.Length - 1) { size /= 1024; index++; }
            parts.Add(FormattableString.Invariant($"{size:0.##} {SizeUnits[index]}"));
        }
        uint seconds = file.display_total_duration;
        if (seconds > 0) parts.Add($"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}");
        if (AverageRate(file) is { } rate) parts.Add("平均总码率约 " + rate);
        return string.Join(" · ", parts);
    }
}
