using System.Reflection;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Services;

internal static partial class Program
{
    private static void SmartSkipResolverTests()
    {
        // Boundary inputs only. No account, library entries or media URLs are needed.
        static SkipScope? Scope(EmMediaType type, int episode) => SkipScope.From(
            new PlayRelatedInfo(type, new NtHelperRecord.Base_File_Info(), null!, "", "1", "", "",
                1, episode, false, null!, null!, null!, null!, "", "", "", null!));
        Check(Scope(EmMediaType.EmMediaType_OTHERS, 0) == null, "ignore unsupported media types");
        var scope = Scope(EmMediaType.EmMediaType_TVEPISODE, 1)!.Value;
        Check(scope == new SkipScope(true, "episode:1:1:1", "season:1:1"),
            "TV scope includes both season and episode");
        Check(Scope(EmMediaType.EmMediaType_TVEPISODE, 0)!.Value.SeasonKey == null,
            "unknown episode cannot inherit a season");
        var movie = Scope(EmMediaType.EmMediaType_FILM, 0)!.Value;
        Check(movie == new SkipScope(false, "movie:1", null), "movies do not share TV scope");
        var fileId = Guid.NewGuid().ToString("N");
        var local = new PlayRelatedInfo(EmMediaType.EmMediaType_FILM,
            new NtHelperRecord.Base_File_Info { id = fileId }, null!, "", "", "", "", 0, 0, false,
            null!, null!, null!, null!, "", "", "", null!);
        var fileScope = SkipScope.From(local)!.Value;
        Check(fileScope.SeasonKey == null && fileScope.ItemKey is { Length: 69 } digest &&
            digest.StartsWith("file:") && !digest.Contains(fileId) && fileScope == SkipScope.From(local),
            "file identity without TMDB is a stable digest, never the raw identifier");
        var options = new SmartSkipSettings { AutoSeries = true };
        var rule = new SkipRule(10, 20, 30, 0);
        options.Rules.Add(scope.SeasonKey!, rule);
        SkipOffer? Resolve(double at, double length = 100, bool visible = false, SkipRange? native = null)
            => SmartSkipResolver.Resolve(options, scope, at, length, visible, native);
        Check(Resolve(10) == null, "master switch takes precedence");
        options.Enabled = true;
        Check(Resolve(9.99) == null && Resolve(10) == new SkipOffer(new(SkipPart.Intro, 10, 20), true, false)
            && Resolve(20) == null, "delayed intro preserves opening scene and excludes target");
        Check(Resolve(70)?.Range == new SkipRange(SkipPart.Outro, 70, 95) &&
            Resolve(80, 110)?.Range == new SkipRange(SkipPart.Outro, 80, 105) && Resolve(95) == null,
            "season outro follows duration and leaves room for the host to finish");
        Check(Resolve(10, 50) == null && Resolve(10, double.NaN) == null &&
            !SmartSkipResolver.IsValidRule(new(0, 0, 5, 0), 100) &&
            !SmartSkipResolver.IsValidRule(new(0, 99, 0, 0), 100),
            "ignore overlapping, unknown duration or unsafe ranges");
        options.Rules.Add(scope.ItemKey!, new(0, 4, 0, 0));
        Check(Resolve(0)?.Range.End == 4 && Resolve(10) == null && Resolve(70) == null,
            "episode overrides the entire season rule");
        var marker = new SkipRange(SkipPart.Intro, 1, 15);
        Check(Resolve(2, visible: true) == null &&
            Resolve(2, visible: true, native: marker) == new SkipOffer(marker, true, true) &&
            Resolve(2, visible: true, native: marker with { Start = 3 }) == null &&
            Resolve(2, visible: true, native: marker with { End = 101 }) == null,
            "host owns its manual button and only valid visible markers can arm countdown");
        options.AutoSeries = false;
        Check(Resolve(2, visible: true, native: marker) == null && Resolve(2)?.Automatic == false,
            "prompt mode does not duplicate host action");
        options.AutoSeries = true;
        options.Rules.Add(movie.ItemKey!, rule);
        SkipOffer? Film(double at) => SmartSkipResolver.Resolve(options, movie, at, 100, false, null);
        Check(Film(10) == null && Film(70)?.Automatic == false, "movie default only prompts outro");
        options.MovieIntro = true;
        Check(Film(10)?.Automatic == false &&
            SmartSkipResolver.Resolve(options, movie, 10, 100, true, marker) == null,
            "movie intro remains manual even if TV automation is enabled");

        // Exercise the installed client's time predicates in this isolated test process.
        // Supply only an in-memory boundary fixture, without starting a session or querying a server.
        var service = new PlaybackSkipService(null!);
        Check(SmartSkipResolver.ReadNative(service, 10, 100) == null, "no native marker before metadata arrives");
        var config = new NtHelperRecord.PlaybackSkipConfig
            { intro_start = 10, intro_end = 20, outro_start = 70, outro_end = 95 };
        typeof(PlaybackSkipService).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == config.GetType()).SetValue(service, config);
        Check(service.IntroEndTime == config.intro_end && service.OutroEndTime == config.outro_end,
            "native end times preserve config values");
        // An offline service may have stored markers but decline to offer a skip.
        // The adapter must honor that decision, including when both predicates are false.
        foreach (var time in new double[] { 12, 40, 80 })
        {
            SkipRange? expected = service.IsIntroTime(time) ? new(SkipPart.Intro, 10, 20)
                : service.IsOutroTime(time, 100) ? new(SkipPart.Outro, 70, 95) : null;
            Check(SmartSkipResolver.ReadNative(service, time, 100) == expected,
                $"respect host eligibility at {time} s");
        }
    }
}
