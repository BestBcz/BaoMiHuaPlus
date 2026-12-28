using System.Text.Json;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Services;
using FetchResult = BaoMiHuaPlus.Services.UpdateService.FetchResult;

internal static partial class Program
{
    private static void TestConfigRecovery()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "配置 " + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "config.json");
        var cfg = ModConfig.Load(path);
        Check(cfg.SaveWarning == null && JsonSerializer.Deserialize<ModConfig>(File.ReadAllText(path)) != null,
            "create missing preferences");
        cfg.AutoCheckUpdates = false;
        Check(cfg.TrySave() && !ModConfig.Load(path).AutoCheckUpdates, "round-trip saved preferences");

        var original = File.ReadAllBytes(path);
        cfg.AutoCheckUpdates = true;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!cfg.TrySave() && cfg.SaveWarning != null, "locked replacement reports failure");
        }
        Check(original.SequenceEqual(File.ReadAllBytes(path)) && !Directory.EnumerateFiles(dir, "*.tmp").Any(),
            "failed write leaves original intact and removes temporary file");
        Check(cfg.TrySave() && cfg.SaveWarning == null && ModConfig.Load(path).AutoCheckUpdates,
            "save recovers after lock release");

        ModConfig unreadable;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            unreadable = ModConfig.Load(path);
        unreadable.AutoCheckUpdates = false;
        Check(unreadable.SaveWarning != null && !unreadable.TrySave() && ModConfig.Load(path).AutoCheckUpdates,
            "unreadable preferences never overwritten with defaults");

        string[] Backups() => Directory.GetFiles(dir, "config.json.corrupt.*.bak");
        var truncated = original[..^1];
        File.WriteAllBytes(path, truncated);
        var recovered = ModConfig.Load(path);
        Check(recovered.SaveWarning != null && recovered.AutoCheckUpdates && truncated.SequenceEqual(File.ReadAllBytes(path)),
            "truncated config preserved with in-memory defaults");
        var backup = Backups().Single();
        Check(truncated.SequenceEqual(File.ReadAllBytes(backup)) && ModConfig.Load(path).SaveWarning != null &&
            Backups().Length == 1, "unchanged corrupt file backed up once, byte for byte");
        Check(recovered.TrySave() && recovered.SaveWarning == null && ModConfig.Load(path).SaveWarning == null &&
            truncated.SequenceEqual(File.ReadAllBytes(backup)), "explicit save repairs config and retains backup");

        var nullPath = Path.Combine(dir, "null", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(nullPath)!);
        File.WriteAllText(nullPath, "null");
        Check(ModConfig.Load(nullPath).SaveWarning != null && File.ReadAllText(nullPath) == "null",
            "JSON null is not treated as missing preferences");
        var conflicting = Directory.GetFiles(Path.GetDirectoryName(nullPath)!, "*.bak").Single();
        File.WriteAllText(conflicting, "existing backup");
        Check(!ModConfig.Load(nullPath).TrySave() && File.ReadAllText(nullPath) == "null" &&
            File.ReadAllText(conflicting) == "existing backup", "backup conflict protects both files");
    }

    private static void TestPosterHandlers()
    {
        foreach (bool proxy in new[] { false, true })
        {
            using var handler = PosterHttp.CreateHandler(proxy);
            Check(handler.SslOptions.RemoteCertificateValidationCallback == null &&
                handler.UseProxy == proxy && (handler.ConnectCallback == null) == proxy,
                $"poster handler uses OS certificate validation and keeps routing (proxy={proxy})");
        }
    }

    private static async Task TestUpdateCheckRecovery()
    {
        // Exercise the real gate, state file and events. No requests to GitHub.
        static Task<UpdateCheckSnapshot> Run(Func<CancellationToken, Task<FetchResult>> fetch, CancellationToken ct = default)
            => UpdateService.CheckForUpdatesCoreAsync(fetch, force: true, isStartupAuto: false, ct);
        static Task<FetchResult> NoRelease(CancellationToken _) =>
            Task.FromResult(new FetchResult(UpdateStatusKind.NoRelease, null, null));
        var stable = await Run(NoRelease);
        var state = File.ReadAllBytes(UpdateService.StatePath);
        using var cancel = new CancellationTokenSource();
        var events = new List<UpdateStatusKind>();
        void Observe(UpdateCheckSnapshot snapshot)
        {
            events.Add(snapshot.Status);
            if (snapshot.Status == UpdateStatusKind.Checking) cancel.Cancel();
        }
        UpdateService.StateChanged += Observe;
        try
        {
            var result = await UpdateService.CheckForUpdatesAsync(force: true, ct: cancel.Token);
            Check(result == stable && UpdateService.CurrentSnapshot == stable &&
                events.SequenceEqual([UpdateStatusKind.Checking, UpdateStatusKind.NoRelease]),
                "cancelling at Checking republishes the last completed result");
        }
        finally { UpdateService.StateChanged -= Observe; }

        using var owner = new CancellationTokenSource();
        using var queued = new CancellationTokenSource();
        var active = Run(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await NoRelease(token);
        }, owner.Token);
        try
        {
            var waiter = Run(NoRelease, queued.Token);
            queued.Cancel();
            try { await waiter.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { }
            Check(waiter.IsCanceled && UpdateService.CurrentSnapshot.Status == UpdateStatusKind.Checking,
                "cancelled waiter does not interrupt active check");
        }
        finally { owner.Cancel(); }
        Check(await active.WaitAsync(TimeSpan.FromSeconds(2)) == stable && UpdateService.CurrentSnapshot == stable,
            "cancelling in-flight fetch restores the prior result");
        var timeout = await Run(_ => Task.FromException<FetchResult>(new TaskCanceledException("HTTP timeout")));
        Check(timeout.Status == UpdateStatusKind.Error && timeout.ErrorMessage.Contains("超时") &&
            UpdateService.CurrentSnapshot == timeout, "timeout publishes a retryable error");
        Check(state.SequenceEqual(File.ReadAllBytes(UpdateService.StatePath)), "cancellation and timeout leave update cache unchanged");
        Check((await Run(NoRelease).WaitAsync(TimeSpan.FromSeconds(2))).Status == UpdateStatusKind.NoRelease,
            "retry succeeds after timeout");
    }
}
