using Filmly.Helpers;
using Movie = Filmly.Helpers.NtHelperRecord.Movies_Detail_RES;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;

namespace BaoMiHuaPlus.Services;

// Never attach a queried file to the host model. It is also used for playback.
internal sealed record PosterData(MediaFile? File, PosterTags Tags, string? LastEpisode = null)
{
    internal string? FileId => string.IsNullOrWhiteSpace(File?.id) || File.id == "0" ? null : File.id;

    private static bool HasInfo(MediaFile? file) => file != null && (file.size > 0 ||
        file.display_total_duration > 0 || (file.resolution_width > 0 && file.resolution_height > 0) ||
        !string.IsNullOrWhiteSpace(file.drive_path_info?.file_path));

    private static PosterData Snapshot(MediaFile? file, string? episode = null, uint? watched = null) =>
        new(file == null ? null : new()
        {
            id = file.id, size = file.size, resolution_width = file.resolution_width,
            resolution_height = file.resolution_height, total_duration = file.display_total_duration,
            watched_duration = watched is > 0 ? watched.Value : file.watched_duration
        }, PosterTags.FromPath(file?.drive_path_info?.file_path), episode);

    private static string? Episode(int? season, int? episode) =>
        season > 0 && episode > 0 ? $"S{season} E{episode}" : null;

    internal static PosterData FromAlbum(NtHelperRecord.Albums_RES.AlbumInfo row)
    {
        var file = HasInfo(row.file) ? row.file : row.files?.FirstOrDefault(HasInfo) ?? row.file ?? row.files?.FirstOrDefault();
        return Snapshot(file, row.type == 3 ? Episode(row.last_played?.season, row.last_played?.episode) : null);
    }

    internal static PosterData? FromMovie(Movie.Data? movie, string id, string? fileId)
    {
        if (movie?.tmdb_id != id || movie.files == null) return null;
        var file = fileId == null ? movie.files.FirstOrDefault(HasInfo)
            : movie.files.FirstOrDefault(f => f?.id == fileId);
        return file == null ? null : Snapshot(file, watched: movie.watched_duration);
    }

    internal static PosterData? FromSeries(Series.Data series, string id, string? fileId, int season,
        Series.Data? supplement = null)
    {
        if (series.tmdb_id != id || season <= 0 ||
            (!string.IsNullOrEmpty(supplement?.tmdb_id) && supplement.tmdb_id != id)) return null;
        var header = series.seasons?.FirstOrDefault(s => s?.index == season);
        var selected = (supplement ?? series).seasons?.FirstOrDefault(s => s?.index == season);
        if (selected == null) return null;
        var last = series.last_played_season == season ? header?.last_played_episode ?? selected.last_played_episode : null;
        var version = header?.last_played_version_id ?? selected.last_played_version_id;
        var versions = (selected.versions ?? []).Where(v => v != null)
            .OrderByDescending(v => !string.IsNullOrEmpty(v.id) && v.id == version);
        var files = versions.SelectMany(v => (v.episodes ?? []).Where(e => e != null)
            .OrderByDescending(e => e.index == last)).SelectMany(e => e.files ?? []);
        var file = files.FirstOrDefault(f => HasInfo(f) && (fileId == null || f.id == fileId));
        return Snapshot(file, Episode(season, last));
    }

    internal bool NeedsDetail(bool series, PosterWallSettings settings, bool tipAvailable)
    {
        if (settings.ShowProgress && series && LastEpisode == null) return true;
        // A partially populated anonymous file cannot be joined to another edition.
        if (FileId == null && (HasInfo(File) || Tags.HasName)) return false;
        if (settings.ShowProgress && !series &&
            (File == null || File.display_total_duration == 0 || File.watched_duration == 0)) return true;
        return (settings.ShowQuality || (settings.ShowFileInfo && tipAvailable)) &&
            (File == null || File.size == 0 || File.display_total_duration == 0 ||
             File.resolution_width == 0 || File.resolution_height == 0 || !Tags.HasName);
    }

    internal static PosterData Resolve(MediaFile? host, PosterData? album, PosterData? detail)
    {
        var data = new PosterData(host, PosterTags.FromPath(host?.drive_path_info?.file_path));
        return data.Fill(album).Fill(detail);
    }

    // Only combine fields if they refer to the same file. A genuinely empty
    // placeholder can be replaced wholesale by the associated list/detail row.
    private PosterData Fill(PosterData? other)
    {
        if (other == null) return this;
        var episode = LastEpisode ?? other.LastEpisode;
        if (FileId == null && !HasInfo(File) && !Tags.HasName)
            return other with { LastEpisode = episode };
        if (File == null || FileId == null || other.File?.id != FileId)
            return episode == LastEpisode ? this : this with { LastEpisode = episode };
        var detail = other.File;
        bool pixels = File.resolution_width > 0 && File.resolution_height > 0;
        return new(new()
        {
            id = File.id,
            resolution_width = pixels ? File.resolution_width : detail.resolution_width,
            resolution_height = pixels ? File.resolution_height : detail.resolution_height,
            size = File.size > 0 ? File.size : detail.size,
            total_duration = File.display_total_duration > 0 ? File.display_total_duration : detail.display_total_duration,
            watched_duration = File.watched_duration > 0 ? File.watched_duration : detail.watched_duration
        }, Tags.HasName ? Tags : other.Tags, episode);
    }
}
