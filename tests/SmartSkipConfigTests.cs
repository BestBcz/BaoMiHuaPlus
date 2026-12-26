using System.Security.Cryptography;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void SmartSkipConfigTests()
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        var path = Path.Combine(dir.FullName, "config.json");
        File.WriteAllText(path, """{"FastSeekMode":false}""");
        var cfg = ModConfig.Load(path);
        Check(!cfg.FastSeekMode && cfg.SmartSkip is { Enabled: false, AutoSeries: false, MovieIntro: false },
            "legacy settings keep smart skip opt-in");

        const string season = "season:1:1", episode = "episode:1:1:1", movie = "movie:1";
        string file = "file:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var intro = new SkipRule(0, 1, 0, 0);
        var outro = new SkipRule(0, 0, 1, 0);
        var both = new SkipRule(1, 2, 2, 1);
        cfg.SmartSkip.Enabled = cfg.SmartSkip.AutoSeries = cfg.SmartSkip.MovieIntro = true;
        Check(cfg.TrySaveSkipRule(season, intro) && cfg.TrySaveSkipRule(episode, both) &&
              cfg.TrySaveSkipRule(movie, outro) && cfg.TrySaveSkipRule(file, both),
            "save scoped smart skip rules including an end-relative outro");
        cfg = ModConfig.Load(path);
        var settings = cfg.SmartSkip;
        Check(settings is { Enabled: true, AutoSeries: true, MovieIntro: true } && !cfg.FastSeekMode &&
              settings.GetRule(season) == intro && settings.GetRule(episode) == both &&
              settings.GetRule(movie) == outro && settings.GetRule(file) == both &&
              settings.GetRule("season:1:2") == null && settings.GetRule("episode:1:1:2") == null,
            "skip options and independent movie, file, season and episode scopes round trip");

        var saved = File.ReadAllBytes(path);
        Check(!cfg.TrySaveSkipRule(path, both) && !cfg.TrySaveSkipRule(file[..^1], intro) &&
              !cfg.TrySaveSkipRule("movie:0", intro) && !cfg.TrySaveSkipRule("episode:1:1", intro) &&
              !cfg.TrySaveSkipRule(season, new(0, 0, 0, 0)) && !cfg.TrySaveSkipRule(season, new(-1, 1, 0, 0)) &&
              !cfg.TrySaveSkipRule(season, new(1, 1, 0, 0)) && !cfg.TrySaveSkipRule(season, new(0, 0, 1, 2)) &&
              settings.GetRule(season) == intro && saved.SequenceEqual(File.ReadAllBytes(path)),
            "reject paths, malformed IDs and empty or reversed skip ranges without writing");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!cfg.TrySaveSkipRule(season, both) && !cfg.TrySaveSkipRule(movie, null) &&
                  !cfg.TrySaveSkipRule("movie:2", intro) && cfg.SaveWarning != null &&
                  settings.GetRule(season) == intro && settings.GetRule(movie) == outro &&
                  settings.GetRule("movie:2") == null && saved.SequenceEqual(File.ReadAllBytes(path)),
                "locked preferences roll back skip rule edits, deletions and additions");
        }
        Check(cfg.TrySaveSkipRule(episode, null) && cfg.SaveWarning == null &&
              ModConfig.Load(path).SmartSkip.GetRule(episode) == null && ModConfig.Load(path).SmartSkip.GetRule(season) == intro,
            "removing an episode override preserves its season");

        File.WriteAllText(path, """
            {"FastSeekMode":false,"SmartSkip":{"Enabled":true,"Rules":{
                "season:1:1":{"IntroEnd":1},"movie:1":null,"episode:1:1:1":{"OutroEndRemaining":1},
                "file:invalid":{"IntroEnd":1}
            }}}
            """);
        cfg = ModConfig.Load(path);
        Check(cfg.SaveWarning == null && !cfg.FastSeekMode && cfg.SmartSkip.Enabled &&
              cfg.SmartSkip.Rules.Count == 1 && cfg.SmartSkip.GetRule(season) == intro,
            "discard invalid entries without losing other skip rules or preferences");
        File.WriteAllText(path, """{"SmartSkip":null}""");
        Check(!ModConfig.Load(path).SmartSkip.Enabled, "null skip settings revert to opt-in");
        File.WriteAllText(path, """{"SmartSkip":{"Rules":null}}""");
        Check(ModConfig.Load(path).TrySaveSkipRule(movie, intro), "null rule map accepts a new rule");
    }
}
