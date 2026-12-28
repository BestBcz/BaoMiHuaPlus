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
        var configField = typeof(PlaybackSkipService).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == config.GetType());
        configField.SetValue(service, config);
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

        // 1.2.6 only offers a relative intro after the first whole second.
        // Use the installed service for eligibility, including the strict outro boundary.
        configField.SetValue(service, PlaybackSkipService.ConvertRelativeToAbsolute(
            new NtHelperRecord.PlaybackSkipConfig { relative_begin = 20, relative_end = 30 }, 100));
        var clean = new SmartSkipSettings { Enabled = true, AutoSeries = true };
        var policy = new SmartSkipPolicy();
        SkipDecision Poll(double position, long now, bool button = true, bool seeking = false)
        {
            var native = SmartSkipResolver.ReadNative(service, position, 100);
            var offer = SmartSkipResolver.Resolve(clean, scope, position, 100, button && native != null, native);
            return policy.Tick(position, 100, offer?.Range, offer?.Automatic == true,
                playing: true, seeking, now, native: offer?.Native == true);
        }
        Check(!service.IsIntroTime(0.99) && service.IsIntroTime(1) &&
            !service.IsOutroTime(70.99, 100) && service.IsOutroTime(71, 100),
            "native service recognizes the first eligible whole seconds");
        for (int ms = 0; ms < 1000; ms += 250)
            Check(Poll(ms / 1000d, ms) == default, "no fabricated skip before the host accepts the intro");
        Check(Poll(1, 1000).Countdown == 3 && Poll(2, 2000).Countdown == 2 &&
            Poll(3, 3000).Countdown == 1 && !Poll(3.99, 3990).Execute && Poll(4, 4000).Execute,
            "zero-based native intro gives three seconds from the first eligible button");
        policy = new();
        for (int ms = 0; ms < 1500; ms += 250) Poll(ms / 1000d, ms, button: false);
        Check(Poll(1.5, 1500).Countdown == 3, "native intro tolerates a delayed UI after eligibility");
        policy = new();
        for (int ms = 0; ms < 2000; ms += 250) Poll(69 + ms / 1000d, ms);
        Check(Poll(71, 2000).Countdown == 3, "native outro counts down at the first eligible second");
        policy = new();
        Poll(20, 0);
        Poll(70.25, 250, seeking: true);
        Poll(70.5, 500);
        Poll(70.75, 750);
        Check(Poll(71, 1000) == new SkipDecision(true, false, false, 0),
            "seeking inside the first second of a native outro must not arm it");
        policy = new();
        policy.Rebind();
        Poll(70.5, 0);
        Poll(70.75, 250);
        Check(Poll(71, 500) == new SkipDecision(true, false, false, 0),
            "resuming inside the first second of a native outro stays manual");
        policy = new();
        for (int ms = 0; ms < 2500; ms += 250) Poll(69 + ms / 1000d, ms, button: false);
        Check(Poll(71.5, 2500).Countdown == 3, "late native outro still recognizes a natural crossing");
    }
}
