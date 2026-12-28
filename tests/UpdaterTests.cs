using System.Diagnostics;
using System.Text.Json;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    private static async Task TestUpdater()
    {
        // No client, credentials or user settings. The fake launcher acknowledges the
        // handoff only if it receives the original Unicode path and the new DLL.
        string root = Path.Combine(AppContext.BaseDirectory, "下载 测试 " + Guid.NewGuid().ToString("N"));
        string stage = Path.Combine(root, "update_staging"), payload = Path.Combine(stage, "payload");
        string launcher = Path.Combine(payload, "LaunchBaoMiHua.ps1");
        string dll = Path.Combine(root, "dist", "BaoMiHuaPlus.dll");
        string pending = Path.Combine(stage, "pending_update.json");
        string runner = Path.Combine(AppContext.BaseDirectory, "ApplyUpdate.ps1");
        string host = Path.Combine(root, "网易 爆米花", "BaoMiHua.exe");
        string log = Path.Combine(root, "BaoMiHuaPlus_update.log");
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        Directory.CreateDirectory(Path.Combine(payload, "dist"));
        File.WriteAllText(dll, "old");
        File.WriteAllText(Path.Combine(root, "config.json"), "keep");
        File.WriteAllText(Path.Combine(payload, "config.json"), "replace");
        File.WriteAllText(Path.Combine(payload, "dist", "BaoMiHuaPlus.dll"), "new");
        File.WriteAllText(pending, JsonSerializer.Serialize(new { PayloadDir = payload, TargetVersion = "1.3.2" }));
        bool rejected = false;
        try { await UpdateService.StartRunnerAsync(root, runner, 0, host, true, quiet: true); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && File.ReadAllText(dll) == "old" && File.Exists(pending), "updater fails before exit on missing launcher");

        File.WriteAllText(launcher, """
            param([string]$ExePath, [switch]$AfterUpdate)
            if (-not $AfterUpdate) { exit 8 }
            $dll = Join-Path $PSScriptRoot 'dist\BaoMiHuaPlus.dll'
            if ([IO.File]::ReadAllText($dll) -ne 'new') { exit 9 }
            [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'started.txt'), $ExePath)
            exit 0
            """);
        using var dummy = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "-NoProfile -NonInteractive -Command [void][Console]::ReadLine()")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        try
        {
            await UpdateService.StartRunnerAsync(root, runner, dummy.Id, host, true, quiet: true);
            Check(File.ReadAllText(dll) == "old" && !dummy.HasExited, "updater ready before host closes");
        }
        finally { dummy.StandardInput.Close(); }
        await dummy.WaitForExitAsync();
        for (int i = 0; i < 100; i++)
        {
            try { if (File.ReadAllText(log).Contains("Relaunch completed.")) break; }
            catch (IOException) { }
            await Task.Delay(100);
        }
        Check(File.ReadAllText(log).Contains("Relaunch completed.") && File.ReadAllText(Path.Combine(root, "started.txt")) == host,
            "update and relaunch with Chinese and spaced paths");
        Check(File.ReadAllText(dll) == "new" && File.ReadAllText(Path.Combine(root, "config.json")) == "keep" &&
            !File.Exists(pending) && Directory.EnumerateFiles(Path.Combine(root, "update_backup"), "BaoMiHuaPlus.dll",
                SearchOption.AllDirectories).Any(p => File.ReadAllText(p) == "old"), "update backup and preserved preferences");
    }
}
