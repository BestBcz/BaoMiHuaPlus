using BaoMiHuaPlus.Services;
using Album = Filmly.Helpers.NtHelperRecord.Albums_RES;
using Movie = Filmly.Helpers.NtHelperRecord.Movies_Detail_RES;
using Series = Filmly.Helpers.NtHelperRecord.TVSeries_Detail_RES;
using MediaFile = Filmly.Helpers.NtHelperRecord.Base_File_Info;

internal static partial class Program
{
    private static void PosterDataTests()
    {
        var settings = PosterWallSettings.ForNewInstall();
        var file = new MediaFile
        {
            id = "a", resolution_width = 3840, resolution_height = 2160, total_duration = 100,
            size = 225000000, watched_duration = 42, drive_path_info = new() { file_path = "/secret/a.IMAX.WEB-DL.mkv" }
        };
        var blank = new MediaFile();
        var album = new Album.AlbumInfo { type = 2, file = blank, files = [file] };
        var snapshot = PosterData.FromAlbum(album);
        var resolved = PosterData.Resolve(blank, snapshot, null);
        string Badge(PosterData data, bool single = true) => PosterFacts.QualityBadge(data.File,
            PosterFacts.Key(data.File, settings, single, true, data.LastEpisode, data.Tags));
        Check(Badge(resolved) == "4K · IMAX\nWEB-DL\n18 Mbps" && PosterFacts.Progress(resolved.File) == "42%" &&
            !resolved.NeedsDetail(false, settings, true), "use list files when the host discards movie metadata");
        Check(resolved.File?.drive_path_info == null && blank.size == 0 &&
            !PosterFacts.Describe(file).Contains("secret") && !resolved.ToString().Contains("secret"),
            "no private path copied to snapshots, hints or playback objects");

        album.file = file;
        album.files = null;
        album.type = 3;
        album.last_played = new() { season = 2, episode = 3 };
        var series = PosterData.FromAlbum(album);
        Check(series.LastEpisode == "S2 E3" && !Badge(series, false).Contains('%') &&
            !series.NeedsDetail(true, settings, true), "single album file and last episode with no false series percentage");
        settings.ShowQuality = false;
        Check(Badge(resolved) == "" && Badge(series, false) == "" &&
            PosterFacts.Key(series.File, settings, false, true, series.LastEpisode).Episode == "S2 E3", "hide all quality labels independently");
        settings.ShowProgress = false;
        Check(Badge(series, false) == "" && !PosterData.Resolve(blank, null, null).NeedsDetail(false, settings, false),
            "native tooltip and disabled badges require no query");
        Check(PosterData.Resolve(blank, null, null).NeedsDetail(false, settings, true),
            "file hint alone can resolve a blank card");
        settings = PosterWallSettings.ForNewInstall();

        var other = new MediaFile { id = "b", size = 42, drive_path_info = new() { file_path = "b.BluRay.mkv" } };
        var movie = new Movie.Data { tmdb_id = "12", files = [other, file], watched_duration = 35 };
        var detail = PosterData.FromMovie(movie, "12", "a");
        Check(detail?.File?.watched_duration == 35 && file.watched_duration == 42 &&
            PosterData.FromMovie(movie, "13", "a") == null && PosterData.FromMovie(movie, "12", "c") == null,
            "movie-level position, ID and edition checked without mutating host files");
        var partial = new MediaFile { id = "a", watched_duration = 14, total_duration = 100 };
        var filled = PosterData.Resolve(partial, null, detail);
        Check(Badge(filled) == "4K · IMAX\nWEB-DL\n18 Mbps" && PosterFacts.Progress(filled.File) == "14%",
            "fill missing fields without overwriting current playback position");
        Check(Badge(PosterData.Resolve(other, null, detail)) == "Blu-ray" &&
            Badge(PosterData.Resolve(new() { id = "b" }, null, detail)) == "",
            "never combine metadata across editions, even for an ID-only card");

        var tv = new Series.Data { tmdb_id = "23", last_played_season = 2,
            seasons = [new() { index = 2, last_played_episode = 3, last_played_version_id = "v" }] };
        var season = new Series.Data { seasons = [new() { index = 2, versions = [
            new() { id = "x", episodes = [new() { index = 3, files = [other] }] },
            new() { id = "v", episodes = [new() { index = 1, files = [other] }, new() { index = 3, files = [file] }] }
        ] }] };
        Check(PosterData.FromSeries(tv, "23", null, 2, season) is { LastEpisode: "S2 E3", File.id: "a" },
            "lazy season uses header to locate last played episode and version");
        season.tmdb_id = "24";
        Check(PosterData.FromSeries(tv, "23", null, 2, season) == null &&
            PosterData.FromSeries(tv, "23", null, 9) == null, "wrong show or season rejected");

        foreach (string tag in new[] { "web dl", "WEB-DL", "WEB.DL", "Web_DL", "WEBDL" })
            Check(PosterTags.FromPath($"片名.{tag}.mkv").Source == "WEB-DL", "WEB-DL variant " + tag);
        foreach (string tag in new[] { "Blu-ray", "BluRay", "BlueRay", "UHD.Blu.Ray", "BDREMUX" })
            Check(PosterTags.FromPath($"片名[{tag}].mkv").Source == "Blu-ray", "Blu-ray variant " + tag);
        Check(PosterTags.FromPath(@"X:\WEB-DL\IMAX\Climax.mkv") is { Source: null, Imax: null } &&
            PosterTags.FromPath("video.mkv?tag=IMAX.WEB-DL") is { Source: null, Imax: null } &&
            PosterTags.FromPath("unknown.WEB-DL.BluRay.mkv").Source == null,
            "ignore parent folders, title substrings, URL arguments and conflicting sources");
        Check(PosterTags.FromPath("a.WEBRip.mkv").Source == "WEBRip" &&
            PosterTags.FromPath("b.BDRip.mkv").Source == "BDRip" && PosterTags.FromPath("c.REMUX.mkv").Source == null,
            "rips stay distinct and REMUX alone does not prove Blu-ray");
        Check(PosterTags.FromPath("a.imaxenhanced.mkv").Imax == true &&
            PosterTags.FromPath("a.non-IMAX.mkv").Imax == false &&
            PosterTags.FromPath("影片【IMAX版】.mkv").Imax == true, "IMAX filename boundaries and negation");
        Check(PosterTags.ImaxRatio(3840, 2020) == "1.90:1" && PosterTags.ImaxRatio(3088, 2160) == "1.43:1" &&
            PosterTags.ImaxRatio(3840, 2160) == null && PosterTags.ImaxRatio(1920, 800) == null &&
            PosterTags.ImaxRatio(0, 0) == null, "aspect ratio candidates exclude standard frames and invalid sizes");
        file.resolution_height = 2020;
        file.drive_path_info.file_path = "ordinary.mkv";
        var key = PosterFacts.Key(file, settings, true, true);
        Check(PosterFacts.QualityBadge(file, key).Contains("疑似 IMAX") && PosterFacts.Describe(file).Contains("1.90:1"),
            "ratio alone is explicitly uncertain");
        file.drive_path_info.file_path = "film.IMAX.BluRay.mkv";
        Check(key != PosterFacts.Key(file, settings, true, true) && !PosterFacts.Describe(file).Contains("疑似"),
            "filename classification invalidates a rendered label without changing size");
        file.size = 1543250000;
        Check(PosterFacts.QualityBadge(file, PosterFacts.Key(file, settings, true, true)).EndsWith("\n123 Mbps") &&
            PosterFacts.Describe(file).Contains("平均总码率约 123.46 Mbps"),
            "high total rates fit a compact label while keeping precision in the hint");
        file.size = 15000000000;
        Check(PosterFacts.QualityBadge(file, PosterFacts.Key(file, settings, true, true)).EndsWith("\n1200 Mbps"),
            "poster bitrate stays in Mbps without a prefix even above 1000 Mbps");
        file.total_duration = 0;
        Check(!PosterFacts.QualityBadge(file, PosterFacts.Key(file, settings, true, true)).Contains("Mbps") &&
            !PosterFacts.Describe(file).Contains("Mbps"), "no bitrate without duration");
    }
}
