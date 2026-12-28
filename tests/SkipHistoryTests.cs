using System.Text.Json;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static void SkipHistoryTests()
    {
        // Isolated config and deterministic inputs for the storage boundaries.
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        string path = Path.Combine(dir.FullName, "config.json");
        const string first = "season:1:1", second = "season:1:2";
        var intro = new SkipSample(1, SkipPart.Intro, 0, 90);
        var outro = new SkipSample(1, SkipPart.Outro, 120, 5);
        var adjusted = intro with { End = 91 };
        var rule = new SkipRule(0, 90, 0, 0);
        File.WriteAllText(path, """{"SmartSkip":{"Enabled":true,"AutoSeries":true}}""");
        var original = File.ReadAllBytes(path);
        var cfg = ModConfig.Load(path);
        var settings = cfg.SmartSkip;
        Check(!settings.LearnSeries && !settings.HasHistory && !cfg.TryRecordSkip(first, intro),
            "upgrading an existing automatic skip configuration does not opt into learning");
        long revision = settings.LearningRevision;
        settings.LearnSeries = true;
        settings.Enabled = false;
        Check(!cfg.TryRecordSkip(first, intro) && !settings.HasHistory && original.SequenceEqual(File.ReadAllBytes(path)),
            "both the master switch and learning consent are required to record skips");
        settings.Enabled = true;
        long beforeToggle = settings.LearningRevision;
        settings.Enabled = false;
        settings.Enabled = true;
        Check(!cfg.TryRecordSkip(first, intro, beforeToggle),
            "cycling the master switch also rejects a queued observation");
        Check(settings.LearningRevision > revision && !cfg.TryRecordSkip(first, intro, revision) &&
              !cfg.TryRecordSkip("movie:1", intro) && !cfg.TryRecordSkip("episode:1:1:1", intro) &&
              !cfg.TryRecordSkip("season:0:1", intro) && !cfg.TryRecordSkip("season:1:2147483648", intro) &&
              !cfg.TryRecordSkip(path, intro) && !cfg.TryRecordSkip(first, intro with { Episode = 0 }) &&
              !cfg.TryRecordSkip(first, intro with { Part = (SkipPart)42 }) && !cfg.TryClearSkipHistory("") &&
              original.SequenceEqual(File.ReadAllBytes(path)), "reject stale, malformed and unscoped observations without writing");

        revision = settings.LearningRevision;
        Check(cfg.TrySaveSkipRule(first, rule) && cfg.TryRecordSkip(first, intro, revision) &&
              !cfg.TryRecordSkip(second, outro, revision) && cfg.TryRecordSkip(first, outro) &&
              cfg.TryRecordSkip(first, adjusted) && cfg.TryRecordSkip(second, intro),
            "recording increments the revision and allows separate episode segments");
        cfg = ModConfig.Load(path);
        settings = cfg.SmartSkip;
        Check(settings.LearnSeries && settings.AutoSeries && settings.GetSamples(first).SequenceEqual([outro, adjusted]) &&
              settings.GetSamples(second).SequenceEqual([intro]) && settings.GetRule(first) == rule,
            "latest observation per episode and segment survives reload independently of manual rules");
        settings.GetSamples(first)[0] = adjusted;
        Check(settings.GetSamples(first)[0] == outro, "history returns a detached snapshot");

        revision = settings.LearningRevision;
        original = File.ReadAllBytes(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!cfg.TryRecordSkip(first, intro) && !cfg.TryClearSkipHistory(first) && !cfg.TryClearSkipHistory() &&
                  cfg.SaveWarning != null && settings.LearningRevision == revision &&
                  settings.GetSamples(first).SequenceEqual([outro, adjusted]) && settings.GetSamples(second).Length == 1 &&
                  original.SequenceEqual(File.ReadAllBytes(path)), "failed writes keep both history and revision intact");
        }
        Check(cfg.TryClearSkipHistory(first) && cfg.SaveWarning == null && !cfg.TryRecordSkip(first, intro, revision) &&
              settings.GetSamples(first).Length == 0 && ModConfig.Load(path).SmartSkip.GetSamples(second).Length == 1,
            "clearing a season invalidates queued samples without losing another season");
        revision = settings.LearningRevision;
        settings.LearnSeries = false;
        settings.Enabled = false;
        Check(settings.LearningRevision > revision && settings.HasHistory && cfg.TryClearSkipHistory() &&
              !settings.HasHistory && !ModConfig.Load(path).SmartSkip.HasHistory && ModConfig.Load(path).SmartSkip.GetRule(first) == rule,
            "clearing all learning data also works while disabled and never deletes manual markers");

        var history = new Dictionary<string, object?>();
        for (int i = 0; i <= 50; i++) history[$"season:1:{i}"] = new[] { intro };
        history["season:1:50"] = Enumerable.Range(1, 25).Select(i => intro with { Episode = i });
        File.WriteAllText(path, JsonSerializer.Serialize(new { SmartSkip = new { Enabled = true, LearnSeries = true, History = history } }));
        cfg = ModConfig.Load(path);
        settings = cfg.SmartSkip;
        Check(settings.GetSamples("season:1:0").Length == 0 && settings.GetSamples(first).Length == 1 &&
              settings.GetSamples("season:1:50").Select(s => s.Episode).SequenceEqual(Enumerable.Range(2, 24)),
            "load retains the newest fifty seasons and twenty-four observations per season");
        Check(cfg.TryRecordSkip(first, adjusted) && cfg.TryRecordSkip("season:1:50", outro) &&
              cfg.TryRecordSkip("season:1:51", intro), "refresh season recency before adding a fifty-first season");
        settings = ModConfig.Load(path).SmartSkip;
        var latest = settings.GetSamples("season:1:50");
        Check(settings.GetSamples(first).SequenceEqual([adjusted]) && settings.GetSamples(second).Length == 0 &&
              latest.Length == 24 && latest[0].Episode == 3 && latest[^1] == outro,
            "recording evicts the oldest untouched season and oldest sample only");

        history.Clear();
        history["movie:1"] = history["file:invalid"] = new[] { intro };
        history[second] = null;
        history[first] = new object?[] { null, false, "invalid", new { Episode = 2, End = 91 },
            new { Episode = 3, Start = "0", End = 90, Part = 0 }, intro, adjusted, outro with { Start = 0 } };
        File.WriteAllText(path, JsonSerializer.Serialize(new { FastSeekMode = false, SmartSkip = new { History = history } }));
        cfg = ModConfig.Load(path);
        Check(!cfg.FastSeekMode && cfg.SaveWarning == null && cfg.SmartSkip.GetSamples(first).SequenceEqual([adjusted]) &&
              cfg.SmartSkip.GetSamples(second).Length == 0 && cfg.SmartSkip.GetSamples("movie:1").Length == 0 &&
              cfg.TrySave() && !File.ReadAllText(path).Contains("invalid"),
            "bad history entries cannot reset unrelated preferences or contaminate valid history");
        File.WriteAllText(path, """{"SmartSkip":{"History":null,"Enabled":true}}""");
        settings = ModConfig.Load(path).SmartSkip;
        Check(settings.Enabled && !settings.HasHistory, "null history starts empty");
    }
}
