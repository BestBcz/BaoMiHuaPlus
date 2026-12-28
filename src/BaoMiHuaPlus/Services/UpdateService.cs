using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Filmly;
using Microsoft.UI.Xaml;

namespace BaoMiHuaPlus.Services;

public enum UpdateStatusKind
{
    Idle,
    Checking,
    Current,
    Available,
    RateLimited,
    NoRelease,
    Error
}

public sealed class LatestReleaseInfo
{
    public string Version { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string ReleaseName { get; set; } = string.Empty;
    public string ReleaseUrl { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string AssetUrl { get; set; } = string.Empty;
    public long AssetSize { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string ChecksumUrl { get; set; } = string.Empty;
    public string ManifestUrl { get; set; } = string.Empty;
    public List<string> SupportedBaoMiHuaVersions { get; set; } = new();
    public bool CanInstall { get; set; }
}

public sealed class UpdateStateFile
{
    public long CheckedAtUnixMs { get; set; }
    public string LastPluginVersion { get; set; } = string.Empty;
    public string LastBaoMiHuaShortVersion { get; set; } = string.Empty;
    public string LastBaoMiHuaFullVersion { get; set; } = string.Empty;
    public string DismissedVersion { get; set; } = string.Empty;
    public int LastPatchFailureCount { get; set; }
    public List<string> LastPatchFailures { get; set; } = new();
    public LatestReleaseInfo? Latest { get; set; }
}

public sealed class PendingUpdateManifest
{
    public int Format { get; set; } = 1;
    public string TargetVersion { get; set; } = string.Empty;
    public string FromVersion { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string PayloadDir { get; set; } = string.Empty;
    public long StagedAtUnixMs { get; set; }
    public List<string> PreserveFiles { get; set; } = new()
    {
        "config.json",
        "actor_index.json",
        "baomihua_path.txt",
        "update_state.json",
        "BaoMiHuaPlus.log"
    };
}

public sealed class UpdateCheckSnapshot
{
    public UpdateStatusKind Status { get; init; } = UpdateStatusKind.Idle;
    public string CurrentPluginVersion { get; init; } = ModMetadata.PluginVersion;
    public string CurrentBaoMiHuaShortVersion { get; init; } = string.Empty;
    public string CurrentBaoMiHuaFullVersion { get; init; } = string.Empty;
    public bool BaoMiHuaUpgraded { get; init; }
    public bool CurrentSupportsBaoMiHua { get; init; } = true;
    public bool LatestSupportsBaoMiHua { get; init; } = true;
    public bool PatchDegraded { get; init; }
    public string PatchSummary { get; init; } = string.Empty;
    public string FailedPatchList { get; init; } = string.Empty;
    public long CheckedAtUnixMs { get; init; }
    public bool FromCache { get; init; }
    public string DismissedVersion { get; init; } = string.Empty;
    public string PendingStagedVersion { get; init; } = string.Empty;
    public LatestReleaseInfo? Latest { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;

    public bool HasUpdate =>
        Status == UpdateStatusKind.Available
        && Latest != null
        && UpdateService.CompareVersions(Latest.Version, CurrentPluginVersion) > 0;

    public bool IsDismissed =>
        HasUpdate
        && Latest != null
        && string.Equals(DismissedVersion, Latest.Version, StringComparison.OrdinalIgnoreCase);

    public bool ShouldNotifyBanner =>
        (HasUpdate && !IsDismissed)
        || PatchDegraded
        || !CurrentSupportsBaoMiHua
        || !string.IsNullOrEmpty(PendingStagedVersion);
}

public static class UpdateService
{
    public static readonly string StatePath = Path.Combine(ModConfig.ModRootDir, "update_state.json");
    public static readonly string StagingDir = Path.Combine(ModConfig.ModRootDir, "update_staging");
    public static readonly string PendingFilePath = Path.Combine(StagingDir, "pending_update.json");

    private static readonly TimeSpan CheckCooldown = TimeSpan.FromHours(12);
    private static readonly TimeSpan UninstallableCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RateLimitBackoff = TimeSpan.FromHours(1);
    // Also bound response body reads after ResponseHeadersRead and mirror fallbacks.
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(1);
    private const long MaxManifestBytes = 64 * 1024;
    private const long MaxChecksumBytes = 4 * 1024;
    private const long MaxPackageBytes = 64L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex SemVerRegex = new(
        @"^v?(?<maj>0|[1-9]\d*)\.(?<min>0|[1-9]\d*)\.(?<pat>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$",
        RegexOptions.Compiled);

    private static readonly Regex Sha256LineRegex = new(
        @"^(?<hash>[a-fA-F0-9]{64})(?:\s+\*?(?<name>[^\r\n]+))?$",
        RegexOptions.Compiled);

    private static readonly Regex TagFromPathRegex = new(
        @"^/(?<owner>[^/]+)/(?<repo>[^/]+)/releases/tag/(?<tag>[^/]+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly SemaphoreSlim CheckGate = new(1, 1);
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);
    private static readonly object StateLock = new();

    private static readonly HttpClient ApiHttp = CreateHttpClient(allowAutoRedirect: true, timeoutSec: 18);
    private static readonly HttpClient NoRedirectHttp = CreateHttpClient(allowAutoRedirect: false, timeoutSec: 15);
    private static readonly HttpClient DownloadHttp = CreateHttpClient(allowAutoRedirect: true, timeoutSec: 120);

    private static int _startupCheckScheduled;
    private static int _fallbackAlertShown;
    private static volatile UpdateCheckSnapshot _lastSnapshot = BuildSnapshotFromState(LoadState(), UpdateStatusKind.Idle, fromCache: true, baoMiHuaUpgraded: false);

    public static event Action<UpdateCheckSnapshot>? StateChanged;

    public static UpdateCheckSnapshot CurrentSnapshot => _lastSnapshot;

    private static HttpClient CreateHttpClient(bool allowAutoRedirect, int timeoutSec)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy = true
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSec)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BaoMiHuaPlus/{ModMetadata.PluginVersion}");
        return client;
    }

    public static void RecordStartupHealthState()
    {
        try
        {
            var state = LoadState();
            var (shortVer, fullVer) = ModMetadata.GetBaoMiHuaVersion();
            var (_, _, failed) = PatchHealthTracker.GetSummary();

            state.LastPluginVersion = ModMetadata.PluginVersion;
            state.LastPatchFailureCount = failed.Count;
            state.LastPatchFailures = failed.Select(f => $"{f.Id}:{f.DisplayName}").ToList();
            // Do not overwrite LastBaoMiHuaFullVersion yet so startup check can detect host upgrade
            if (string.IsNullOrEmpty(state.LastBaoMiHuaFullVersion))
            {
                state.LastBaoMiHuaShortVersion = shortVer;
                state.LastBaoMiHuaFullVersion = fullVer;
            }
            if (!string.IsNullOrEmpty(state.DismissedVersion)
                && CompareVersions(ModMetadata.PluginVersion, state.DismissedVersion) >= 0)
            {
                state.DismissedVersion = string.Empty;
            }
            SaveState(state);

            var snap = BuildSnapshotFromState(state, DeriveStatusFromState(state), fromCache: true,
                baoMiHuaUpgraded: !string.IsNullOrEmpty(state.LastBaoMiHuaFullVersion)
                                  && !string.Equals(state.LastBaoMiHuaFullVersion, fullVer, StringComparison.OrdinalIgnoreCase));
            PublishSnapshot(snap);
        }
        catch (Exception ex)
        {
            ModLog.Error("UpdateService.RecordStartupHealthState failed", ex);
        }
    }

    public static void ScheduleStartupCheck(int delayMs = 3500)
    {
        if (Interlocked.Exchange(ref _startupCheckScheduled, 1) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                var snap = await CheckForUpdatesAsync(force: false, isStartupAuto: true);

                // If SettingsPage/ShellPage UI hooks broke on a newer BaoMiHua build,
                // offer a single native fallback prompt so the user is never locked out of updating.
                if (PatchHealthTracker.HasCriticalUiFailure
                    && Interlocked.Exchange(ref _fallbackAlertShown, 1) == 0)
                {
                    ShowCriticalUiFallbackPrompt(snap);
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("UpdateService.ScheduleStartupCheck failed", ex);
            }
        });
    }

    public static Task<UpdateCheckSnapshot> CheckForUpdatesAsync(
        bool force = false,
        bool isStartupAuto = false,
        CancellationToken ct = default)
        => CheckForUpdatesCoreAsync(FetchLatestReleaseAsync, force, isStartupAuto, ct);

    internal static async Task<UpdateCheckSnapshot> CheckForUpdatesCoreAsync(
        Func<CancellationToken, Task<FetchResult>> fetchLatest,
        bool force, bool isStartupAuto, CancellationToken ct)
    {
        // A cancelled waiter never owned the check or its UI state.
        await CheckGate.WaitAsync(ct);
        var previous = CurrentSnapshot;
        try
        {
            var state = LoadState();
            var (shortVer, fullVer) = ModMetadata.GetBaoMiHuaVersion();
            bool baoMiHuaUpgraded = !string.IsNullOrEmpty(state.LastBaoMiHuaFullVersion)
                                    && !string.Equals(state.LastBaoMiHuaFullVersion, fullVer, StringComparison.OrdinalIgnoreCase);
            bool patchDegraded = PatchHealthTracker.HasFailures;
            bool hostUnsupported = !ModMetadata.IsVersionSupported(shortVer);

            if (!string.IsNullOrEmpty(state.DismissedVersion)
                && CompareVersions(ModMetadata.PluginVersion, state.DismissedVersion) >= 0)
            {
                state.DismissedVersion = string.Empty;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long elapsedMs = state.CheckedAtUnixMs > 0 ? Math.Max(0, nowMs - state.CheckedAtUnixMs) : long.MaxValue;
            long ttlMs = state.Latest != null
                         && CompareVersions(state.Latest.Version, ModMetadata.PluginVersion) > 0
                         && !state.Latest.CanInstall
                ? (long)UninstallableCooldown.TotalMilliseconds
                : (long)CheckCooldown.TotalMilliseconds;

            bool autoEnabled = ModConfig.Current.AutoCheckUpdates;
            bool urgentCompatTrigger = baoMiHuaUpgraded || patchDegraded || hostUnsupported;
            bool shouldFetch = force || (autoEnabled && (state.CheckedAtUnixMs <= 0 || elapsedMs >= ttlMs || urgentCompatTrigger));

            if (!shouldFetch)
            {
                UpdateHostVersionFields(state, shortVer, fullVer);
                SaveState(state);
                var cachedSnap = BuildSnapshotFromState(state, DeriveStatusFromState(state), fromCache: true, baoMiHuaUpgraded: baoMiHuaUpgraded);
                PublishSnapshot(cachedSnap);
                return cachedSnap;
            }

            ModLog.Info($"UpdateService: checking updates (force={force}, auto={isStartupAuto}, hostUpgraded={baoMiHuaUpgraded}, patchDegraded={patchDegraded}, host={fullVer})");
            PublishSnapshot(BuildSnapshotFromState(state, UpdateStatusKind.Checking, fromCache: false, baoMiHuaUpgraded: baoMiHuaUpgraded, statusMsg: "正在检查更新..."));

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(CheckTimeout);
            deadline.Token.ThrowIfCancellationRequested();
            var fetchRes = await fetchLatest(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();

            if (fetchRes.Kind == UpdateStatusKind.Available || fetchRes.Kind == UpdateStatusKind.Current)
            {
                state.CheckedAtUnixMs = nowMs;
                state.Latest = fetchRes.Release;
                UpdateHostVersionFields(state, shortVer, fullVer);
                SaveState(state);

                var nextSnap = BuildSnapshotFromState(state, fetchRes.Kind, fromCache: false, baoMiHuaUpgraded: baoMiHuaUpgraded);
                PublishSnapshot(nextSnap);
                ModLog.Info($"UpdateService: check result={fetchRes.Kind}, latest={fetchRes.Release?.Version}, canInstall={fetchRes.Release?.CanInstall}");
                return nextSnap;
            }

            if (fetchRes.Kind == UpdateStatusKind.RateLimited)
            {
                // Back off for 1 hour without wiping any previously known release
                state.CheckedAtUnixMs = Math.Max(0, nowMs - (long)(CheckCooldown - RateLimitBackoff).TotalMilliseconds);
                UpdateHostVersionFields(state, shortVer, fullVer);
                SaveState(state);
                var snap = BuildSnapshotFromState(state, UpdateStatusKind.RateLimited, fromCache: false, baoMiHuaUpgraded: baoMiHuaUpgraded,
                    errorMsg: "GitHub 接口暂时限流，请稍后再试或配置镜像加速");
                PublishSnapshot(snap);
                return snap;
            }

            if (fetchRes.Kind == UpdateStatusKind.NoRelease)
            {
                state.CheckedAtUnixMs = nowMs;
                UpdateHostVersionFields(state, shortVer, fullVer);
                SaveState(state);
                var snap = BuildSnapshotFromState(state, UpdateStatusKind.NoRelease, fromCache: false, baoMiHuaUpgraded: baoMiHuaUpgraded,
                    statusMsg: "仓库暂无已发布的 Release 版本");
                PublishSnapshot(snap);
                return snap;
            }

            UpdateHostVersionFields(state, shortVer, fullVer);
            SaveState(state);
            var errSnap = BuildSnapshotFromState(state, UpdateStatusKind.Error, fromCache: false, baoMiHuaUpgraded: baoMiHuaUpgraded,
                errorMsg: fetchRes.Error ?? "检查更新失败，请检查网络或代理设置");
            PublishSnapshot(errSnap);
            return errSnap;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Do not undo a dismissal or a completed download published during the check.
            var current = CurrentSnapshot;
            if (current.Status != UpdateStatusKind.Checking) return current;
            PublishSnapshot(previous);
            return previous;
        }
        catch (OperationCanceledException)
        {
            ModLog.Warn("UpdateService: update check timed out");
            var snap = BuildSnapshotFromState(LoadState(), UpdateStatusKind.Error, fromCache: false,
                baoMiHuaUpgraded: CurrentSnapshot.BaoMiHuaUpgraded,
                errorMsg: "检查更新超时，请检查网络或代理设置后重试。");
            PublishSnapshot(snap);
            return snap;
        }
        catch (Exception ex)
        {
            ModLog.Error("UpdateService.CheckForUpdatesAsync error", ex);
            var state = LoadState();
            var snap = BuildSnapshotFromState(state, UpdateStatusKind.Error, fromCache: false, baoMiHuaUpgraded: false,
                errorMsg: $"检查更新失败：{ex.Message}");
            PublishSnapshot(snap);
            return snap;
        }
        finally
        {
            CheckGate.Release();
        }
    }

    public static void DismissVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        var clean = version.Trim().TrimStart('v', 'V');
        var state = LoadState();
        state.DismissedVersion = clean;
        SaveState(state);
        var snap = BuildSnapshotFromState(state, DeriveStatusFromState(state), fromCache: true, baoMiHuaUpgraded: _lastSnapshot.BaoMiHuaUpgraded);
        PublishSnapshot(snap);
        ModLog.Info($"UpdateService: dismissed version v{clean}");
    }

    public static PendingUpdateManifest? GetPendingUpdate()
    {
        try
        {
            if (!File.Exists(PendingFilePath)) return null;
            var json = File.ReadAllText(PendingFilePath, Encoding.UTF8);
            var pending = JsonSerializer.Deserialize<PendingUpdateManifest>(json, JsonOpts);
            if (pending == null || string.IsNullOrWhiteSpace(pending.TargetVersion)) return null;
            if (CompareVersions(pending.TargetVersion, ModMetadata.PluginVersion) <= 0)
            {
                // Already upgraded to or past this staged version; clean up stale staging
                TryDeleteDirectory(StagingDir);
                return null;
            }
            if (string.IsNullOrWhiteSpace(pending.PayloadDir) || !Directory.Exists(pending.PayloadDir))
            {
                return null;
            }
            var stagedDll = Path.Combine(pending.PayloadDir, "dist", "BaoMiHuaPlus.dll");
            if (!File.Exists(stagedDll)) return null;
            return pending;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<(bool Ok, string Message, PendingUpdateManifest? Pending)> DownloadAndStageUpdateAsync(
        LatestReleaseInfo release,
        Action<string, double?>? onProgress = null,
        CancellationToken ct = default)
    {
        if (release == null || string.IsNullOrWhiteSpace(release.AssetUrl))
            return (false, "此版本没有可下载的安装包。", null);

        if (!release.CanInstall || !IsValidSha256(release.Sha256))
            return (false, "此版本缺少 SHA-256 校验信息，已阻止自动安装，请前往发布页手动下载。", null);

        await DownloadGate.WaitAsync(ct);
        try
        {
            // Reuse already-staged matching version if valid
            var existing = GetPendingUpdate();
            if (existing != null
                && string.Equals(existing.TargetVersion, release.Version, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.Sha256, release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                onProgress?.Invoke($"已就绪：v{release.Version}（已通过 SHA-256 校验）", 1.0);
                RefreshSnapshotFromDisk();
                return (true, $"新版本 v{release.Version} 已下载并校验完成。", existing);
            }

            Directory.CreateDirectory(StagingDir);
            string zipPartPath = Path.Combine(StagingDir, "package.zip.part");
            string zipPath = Path.Combine(StagingDir, "package.zip");
            string payloadDir = Path.Combine(StagingDir, "payload");

            TryDeleteFile(zipPartPath);
            TryDeleteFile(zipPath);
            TryDeleteDirectory(payloadDir);

            onProgress?.Invoke($"正在下载 {release.AssetName}...", 0.0);

            var downloadUrls = BuildCandidateDownloadUrls(release.AssetUrl);
            Exception? lastEx = null;
            bool downloaded = false;

            foreach (var candidateUrl in downloadUrls)
            {
                if (!IsAllowedRemoteUrl(candidateUrl)) continue;
                try
                {
                    ModLog.Info($"UpdateService: downloading {candidateUrl}");
                    using var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                    using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");
                    }
                    var finalUri = resp.RequestMessage?.RequestUri?.ToString();
                    if (!string.IsNullOrEmpty(finalUri) && !IsAllowedRemoteUrl(finalUri))
                    {
                        throw new InvalidOperationException("下载跳转地址不在允许域名内");
                    }

                    long? totalBytes = resp.Content.Headers.ContentLength;
                    if (totalBytes.HasValue && totalBytes.Value > MaxPackageBytes)
                    {
                        throw new InvalidOperationException("安装包大小超过安全限制");
                    }

                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = new FileStream(zipPartPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        received += read;
                        if (received > MaxPackageBytes)
                            throw new InvalidOperationException("安装包大小超过安全限制");
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);

                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            double pct = Math.Clamp((double)received / totalBytes.Value, 0.0, 1.0);
                            onProgress?.Invoke($"正在下载 v{release.Version} ({pct * 100:F0}% · {FormatSize(received)}/{FormatSize(totalBytes.Value)})...", pct);
                        }
                        else
                        {
                            onProgress?.Invoke($"正在下载 v{release.Version} ({FormatSize(received)})...", null);
                        }
                    }

                    downloaded = true;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastEx = ex;
                    ModLog.Warn($"UpdateService: download attempt failed ({candidateUrl}): {ex.Message}");
                    TryDeleteFile(zipPartPath);
                }
            }

            if (!downloaded)
            {
                return (false, $"下载失败：{lastEx?.Message ?? "未知网络错误"}", null);
            }

            onProgress?.Invoke("正在校验 SHA-256 完整性...", null);
            string actualSha = await ComputeFileSha256Async(zipPartPath, ct);
            if (!string.Equals(actualSha, release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(zipPartPath);
                ModLog.Warn($"UpdateService: SHA-256 mismatch! expected={release.Sha256}, actual={actualSha}");
                return (false, "安装包 SHA-256 校验失败，已自动删除损坏文件。", null);
            }

            File.Move(zipPartPath, zipPath, overwrite: true);

            onProgress?.Invoke("正在解压并验证文件...", null);
            ExtractZipSafely(zipPath, payloadDir);

            // Support zip either having files at root or wrapped in a single top-level directory
            string effectivePayload = ResolveEffectivePayloadRoot(payloadDir);
            string dllCheck = Path.Combine(effectivePayload, "dist", "BaoMiHuaPlus.dll");
            string harmonyCheck = Path.Combine(effectivePayload, "dist", "0Harmony.dll");
            if (!File.Exists(dllCheck) || new FileInfo(dllCheck).Length < 4096 || !File.Exists(harmonyCheck))
            {
                TryDeleteDirectory(payloadDir);
                TryDeleteFile(zipPath);
                return (false, "安装包结构不完整（缺少 dist\\BaoMiHuaPlus.dll 或 0Harmony.dll）。", null);
            }

            var pending = new PendingUpdateManifest
            {
                Format = 1,
                TargetVersion = release.Version,
                FromVersion = ModMetadata.PluginVersion,
                Sha256 = actualSha,
                AssetName = release.AssetName,
                PayloadDir = effectivePayload,
                StagedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            WriteAtomicJson(PendingFilePath, pending);
            TryDeleteFile(zipPath);

            onProgress?.Invoke($"v{release.Version} 已校验就绪", 1.0);
            ModLog.Info($"UpdateService: staged v{release.Version} in {effectivePayload} (sha256={actualSha})");
            RefreshSnapshotFromDisk();
            return (true, $"新版本 v{release.Version} 已下载并校验完成。", pending);
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消下载。", null);
        }
        catch (Exception ex)
        {
            ModLog.Error("UpdateService.DownloadAndStageUpdateAsync failed", ex);
            return (false, $"更新准备失败：{ex.Message}", null);
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static int _updaterStarting;

    internal static async Task StartRunnerAsync(string modRoot, string runner, int pid, string hostExe, bool relaunch, bool quiet = false)
    {
        // Pass Unicode arguments directly. WScript decodes BOM-less VBS as the system ANSI code page.
        string psExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string eventName = $@"Local\BaoMiHuaPlus_Update_{Guid.NewGuid():N}";
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        var psi = new ProcessStartInfo(psExe)
        {
            WorkingDirectory = modRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.Environment.Remove("DOTNET_STARTUP_HOOKS");
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-WindowStyle", "Hidden", "-File", runner, "-ModRoot", modRoot,
            "-WaitPid", pid.ToString(), "-HostExe", hostExe, "-ReadyEvent", eventName })
            psi.ArgumentList.Add(arg);
        if (relaunch) psi.ArgumentList.Add("-Relaunch");
        if (quiet) psi.ArgumentList.Add("-Quiet");
        using var child = Process.Start(psi) ?? throw new InvalidOperationException("无法启动后台更新程序。");
        var timeout = Stopwatch.StartNew();
        while (!ready.WaitOne(0))
        {
            if (child.HasExited) throw new InvalidOperationException($"更新程序提前退出（{child.ExitCode}），请查看更新日志。");
            if (timeout.ElapsedMilliseconds > 15000) throw new TimeoutException("更新程序未就绪，已保留暂存更新。");
            await Task.Delay(80).ConfigureAwait(false);
        }
    }

    public static async Task<(bool Ok, string Message)> LaunchDetachedUpdaterAndExitAsync(bool relaunchAfterApply = true)
    {
        if (Interlocked.Exchange(ref _updaterStarting, 1) != 0) return (true, "更新程序正在启动。");
        bool exiting = false;
        try
        {
            var pending = GetPendingUpdate();
            if (pending == null)
            {
                return (false, "未找到已暂存的更新包，请先重新下载。");
            }

            // Pick staged ApplyUpdate.ps1 first (newer updater logic), fallback to current root ApplyUpdate.ps1
            string stagedApply = Path.Combine(pending.PayloadDir, "ApplyUpdate.ps1");
            string rootApply = Path.Combine(ModConfig.ModRootDir, "ApplyUpdate.ps1");
            string sourceApply = File.Exists(stagedApply) ? stagedApply : rootApply;

            if (!File.Exists(sourceApply))
            {
                return (false, "未找到更新应用脚本 ApplyUpdate.ps1，下次通过 LaunchBaoMiHua.vbs 启动时将自动完成更新。");
            }

            // Copy runner into staging so updating root ApplyUpdate.ps1 never conflicts with the running script
            string runnerPs1 = Path.Combine(StagingDir, "run_apply.ps1");
            File.Copy(sourceApply, runnerPs1, overwrite: true);

            int pid = Environment.ProcessId;
            await StartRunnerAsync(ModConfig.ModRootDir, runnerPs1, pid, Environment.ProcessPath ?? "", relaunchAfterApply)
                .ConfigureAwait(false);
            exiting = true;
            ModLog.Info($"UpdateService: confirmed updater ready for v{pending.TargetVersion} (waitPid={pid}), exiting BaoMiHua...");

            // Cleanly uninstall tray icon and exit BaoMiHua so DLL locks are immediately released
            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                try
                {
                    App.MainWindow?.DispatcherQueue?.TryEnqueue(() =>
                    {
                        try { if (App.MainWindow is MainWindow mw) mw.UninstallTrayIcon(); } catch { }
                        try { Application.Current?.Exit(); } catch { }
                    });
                }
                catch { }

                await Task.Delay(1200);
                Environment.Exit(0);
            });

            return (true, "正在重启网易爆米花并应用更新...");
        }
        catch (Exception ex)
        {
            ModLog.Error("UpdateService.LaunchDetachedUpdaterAndExit failed", ex);
            return (false, $"启动更新程序失败：{ex.Message}");
        }
        finally
        {
            if (!exiting) Interlocked.Exchange(ref _updaterStarting, 0);
        }
    }

    public static void OpenReleasePage(string? url = null)
    {
        try
        {
            string target = !string.IsNullOrWhiteSpace(url) && IsAllowedRemoteUrl(url)
                ? url
                : ModMetadata.ReleasesUrl;
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ModLog.Error("OpenReleasePage failed", ex);
        }
    }

    public static int CompareVersions(string? left, string? right)
    {
        var a = ParseSemVer(left);
        var b = ParseSemVer(right);
        if (a == null && b == null) return 0;
        if (a == null) return -1;
        if (b == null) return 1;

        int c = a.Value.Major.CompareTo(b.Value.Major);
        if (c != 0) return c;
        c = a.Value.Minor.CompareTo(b.Value.Minor);
        if (c != 0) return c;
        c = a.Value.Patch.CompareTo(b.Value.Patch);
        if (c != 0) return c;

        bool aPre = !string.IsNullOrEmpty(a.Value.Pre);
        bool bPre = !string.IsNullOrEmpty(b.Value.Pre);
        if (!aPre && !bPre) return 0;
        if (!aPre) return 1;
        if (!bPre) return -1;

        var ap = a.Value.Pre.Split('.');
        var bp = b.Value.Pre.Split('.');
        int len = Math.Max(ap.Length, bp.Length);
        for (int i = 0; i < len; i++)
        {
            if (i >= ap.Length) return -1;
            if (i >= bp.Length) return 1;
            if (ap[i] == bp[i]) continue;
            bool an = long.TryParse(ap[i], out long av);
            bool bn = long.TryParse(bp[i], out long bv);
            if (an && bn) return av.CompareTo(bv);
            if (an != bn) return an ? -1 : 1;
            return string.CompareOrdinal(ap[i], bp[i]);
        }
        return 0;
    }

    public static string FormatLastChecked(long unixMs)
    {
        if (unixMs <= 0) return "尚未检查";
        try
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime();
            var span = DateTimeOffset.Now - dt;
            if (span.TotalMinutes < 1) return "刚刚";
            if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟前";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
            return dt.ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return "未知";
        }
    }

    internal sealed record FetchResult(UpdateStatusKind Kind, LatestReleaseInfo? Release, string? Error);

    private static async Task<FetchResult> FetchLatestReleaseAsync(CancellationToken ct)
    {
        string apiUrl = $"https://api.github.com/repos/{ModMetadata.RepoOwner}/{ModMetadata.RepoName}/releases/latest";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await ApiHttp.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new FetchResult(UpdateStatusKind.NoRelease, null, null);
            }

            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
            {
                ModLog.Warn($"UpdateService: GitHub API returned {(int)resp.StatusCode}, falling back to web redirect probe");
                var webFallback = await FetchLatestViaWebRedirectAsync(ct);
                if (webFallback != null) return webFallback;
                return new FetchResult(UpdateStatusKind.RateLimited, null, null);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new FetchResult(UpdateStatusKind.Error, null, $"更新服务器返回 HTTP {(int)resp.StatusCode}");
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            bool isDraft = root.TryGetProperty("draft", out var dEl) && dEl.ValueKind == JsonValueKind.True;
            bool isPre = root.TryGetProperty("prerelease", out var pEl) && pEl.ValueKind == JsonValueKind.True;
            string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;

            if (isDraft || isPre || ParseSemVer(tag) == null)
            {
                return new FetchResult(UpdateStatusKind.NoRelease, null, null);
            }

            string version = tag.TrimStart('v', 'V');
            string releaseName = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? tag) : tag;
            string releaseUrl = root.TryGetProperty("html_url", out var uEl)
                ? (uEl.GetString() ?? $"{ModMetadata.RepoUrl}/releases/tag/{Uri.EscapeDataString(tag)}")
                : $"{ModMetadata.RepoUrl}/releases/tag/{Uri.EscapeDataString(tag)}";
            string notes = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? string.Empty) : string.Empty;
            if (notes.Length > 12000) notes = notes[..12000];

            string assetName = string.Empty;
            string assetUrl = string.Empty;
            long assetSize = 0;
            string sha256 = string.Empty;
            string checksumUrl = string.Empty;
            string manifestUrl = string.Empty;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var an) ? (an.GetString() ?? string.Empty) : string.Empty;
                    string dl = a.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? string.Empty) : string.Empty;
                    string st = a.TryGetProperty("state", out var ast) ? (ast.GetString() ?? "uploaded") : "uploaded";
                    if (!string.Equals(st, "uploaded", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(dl))
                        continue;

                    if (name.Equals("update-manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        manifestUrl = dl;
                    }
                    else if (name.EndsWith(".zip.sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumUrl = dl;
                    }
                    else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(assetName) || name.StartsWith("BaoMiHuaPlus-", StringComparison.OrdinalIgnoreCase))
                        {
                            assetName = name;
                            assetUrl = dl;
                            assetSize = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var l) ? l : 0;
                            if (a.TryGetProperty("digest", out var dig) && dig.ValueKind == JsonValueKind.String)
                            {
                                var digStr = dig.GetString() ?? string.Empty;
                                if (digStr.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                {
                                    var hex = digStr["sha256:".Length..].Trim().ToLowerInvariant();
                                    if (IsValidSha256(hex)) sha256 = hex;
                                }
                            }
                        }
                    }
                }
            }

            var supportedHosts = new List<string>();
            if (!string.IsNullOrEmpty(manifestUrl))
            {
                var manifest = await TryFetchManifestAsync(manifestUrl, ct);
                if (manifest != null)
                {
                    if (manifest.SupportedBaoMiHuaVersions is { Count: > 0 })
                        supportedHosts = manifest.SupportedBaoMiHuaVersions;
                    if (string.IsNullOrEmpty(sha256) && IsValidSha256(manifest.Sha256))
                        sha256 = manifest.Sha256!.ToLowerInvariant();
                }
            }

            if (string.IsNullOrEmpty(sha256) && !string.IsNullOrEmpty(checksumUrl))
            {
                sha256 = await TryFetchChecksumAsync(checksumUrl, assetName, ct) ?? string.Empty;
            }

            // Fallback: parse "bmh1.2.6" from assetName if manifest was not present
            if (supportedHosts.Count == 0 && !string.IsNullOrEmpty(assetName))
            {
                var bmhMatch = Regex.Match(assetName, @"bmh(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
                if (bmhMatch.Success) supportedHosts.Add(bmhMatch.Groups[1].Value);
            }

            bool isNewer = CompareVersions(version, ModMetadata.PluginVersion) > 0;
            bool canInstall = !string.IsNullOrEmpty(assetUrl) && IsValidSha256(sha256) && IsAllowedRemoteUrl(assetUrl);

            var info = new LatestReleaseInfo
            {
                Version = version,
                TagName = tag,
                ReleaseName = releaseName,
                ReleaseUrl = releaseUrl,
                Notes = notes,
                AssetName = assetName,
                AssetUrl = assetUrl,
                AssetSize = assetSize,
                Sha256 = sha256,
                ChecksumUrl = checksumUrl,
                ManifestUrl = manifestUrl,
                SupportedBaoMiHuaVersions = supportedHosts,
                CanInstall = canInstall
            };

            return new FetchResult(isNewer ? UpdateStatusKind.Available : UpdateStatusKind.Current, info, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Try web redirect fallback once if API host failed/blocked
            ModLog.Warn($"UpdateService: API check failed ({ex.Message}), attempting web redirect fallback");
            var webFallback = await FetchLatestViaWebRedirectAsync(ct);
            if (webFallback != null) return webFallback;
            return new FetchResult(UpdateStatusKind.Error, null, ex.Message);
        }
    }

    private static async Task<FetchResult?> FetchLatestViaWebRedirectAsync(CancellationToken ct)
    {
        try
        {
            string latestUrl = $"https://github.com/{ModMetadata.RepoOwner}/{ModMetadata.RepoName}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Head, latestUrl);
            using var resp = await NoRedirectHttp.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new FetchResult(UpdateStatusKind.NoRelease, null, null);

            if ((int)resp.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return null;

            var loc = resp.Headers.Location;
            if (loc == null) return null;
            var target = loc.IsAbsoluteUri ? loc : new Uri(new Uri(latestUrl), loc);
            if (!target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                || !target.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return null;

            var m = TagFromPathRegex.Match(target.AbsolutePath.TrimEnd('/'));
            if (!m.Success
                || !m.Groups["owner"].Value.Equals(ModMetadata.RepoOwner, StringComparison.OrdinalIgnoreCase)
                || !m.Groups["repo"].Value.Equals(ModMetadata.RepoName, StringComparison.OrdinalIgnoreCase))
                return null;

            string tag = Uri.UnescapeDataString(m.Groups["tag"].Value);
            if (ParseSemVer(tag) == null) return null;

            string version = tag.TrimStart('v', 'V');
            string releaseUrl = $"https://github.com/{ModMetadata.RepoOwner}/{ModMetadata.RepoName}/releases/tag/{Uri.EscapeDataString(tag)}";
            bool isNewer = CompareVersions(version, ModMetadata.PluginVersion) > 0;

            var info = new LatestReleaseInfo
            {
                Version = version,
                TagName = tag,
                ReleaseName = $"BaoMiHua+ {tag}",
                ReleaseUrl = releaseUrl,
                Notes = string.Empty
            };

            if (isNewer)
            {
                string manifestUrl = $"https://github.com/{ModMetadata.RepoOwner}/{ModMetadata.RepoName}/releases/download/{Uri.EscapeDataString(tag)}/update-manifest.json";
                var manifest = await TryFetchManifestAsync(manifestUrl, ct);
                if (manifest != null)
                {
                    info.ManifestUrl = manifestUrl;
                    info.AssetName = manifest.AssetName ?? string.Empty;
                    info.Sha256 = manifest.Sha256?.ToLowerInvariant() ?? string.Empty;
                    info.Notes = manifest.Notes ?? string.Empty;
                    if (manifest.SupportedBaoMiHuaVersions is { Count: > 0 })
                        info.SupportedBaoMiHuaVersions = manifest.SupportedBaoMiHuaVersions;

                    if (!string.IsNullOrEmpty(info.AssetName) && !info.AssetName.Contains('/') && !info.AssetName.Contains('\\'))
                    {
                        info.AssetUrl = $"https://github.com/{ModMetadata.RepoOwner}/{ModMetadata.RepoName}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(info.AssetName)}";
                        info.CanInstall = IsValidSha256(info.Sha256) && IsAllowedRemoteUrl(info.AssetUrl);
                    }
                }
            }

            return new FetchResult(isNewer ? UpdateStatusKind.Available : UpdateStatusKind.Current, info, null);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private sealed class RemoteUpdateManifest
    {
        public string? Version { get; set; }
        public string? AssetName { get; set; }
        public string? Sha256 { get; set; }
        public string? Notes { get; set; }
        public List<string>? SupportedBaoMiHuaVersions { get; set; }
    }

    private static async Task<RemoteUpdateManifest?> TryFetchManifestAsync(string url, CancellationToken ct)
    {
        foreach (var candidate in BuildCandidateDownloadUrls(url))
        {
            if (!IsAllowedRemoteUrl(candidate)) continue;
            try
            {
                using var resp = await ApiHttp.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var text = await ReadTextLimitedAsync(resp, MaxManifestBytes, ct);
                if (string.IsNullOrWhiteSpace(text)) continue;
                return JsonSerializer.Deserialize<RemoteUpdateManifest>(text, JsonOpts);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return null;
    }

    private static async Task<string?> TryFetchChecksumAsync(string url, string expectedAssetName, CancellationToken ct)
    {
        foreach (var candidate in BuildCandidateDownloadUrls(url))
        {
            if (!IsAllowedRemoteUrl(candidate)) continue;
            try
            {
                using var resp = await ApiHttp.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var text = await ReadTextLimitedAsync(resp, MaxChecksumBytes, ct);
                if (string.IsNullOrWhiteSpace(text)) continue;
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    var m = Sha256LineRegex.Match(line);
                    if (!m.Success) continue;
                    var name = m.Groups["name"].Value.Trim();
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(expectedAssetName)
                        || string.Equals(name, expectedAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        return m.Groups["hash"].Value.ToLowerInvariant();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return null;
    }

    private static async Task<string?> ReadTextLimitedAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is > 0 and var cl && cl > maxBytes) return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static List<string> BuildCandidateDownloadUrls(string originalUrl)
    {
        var list = new List<string>();
        var mirror = ModConfig.Current.UpdateMirrorPrefix;
        if (!string.IsNullOrWhiteSpace(mirror)
            && Uri.TryCreate(mirror, UriKind.Absolute, out var mirrorUri)
            && mirrorUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(mirror + originalUrl);
        }
        list.Add(originalUrl);
        return list;
    }

    private static bool IsAllowedRemoteUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var host = uri.Host;
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var mirror = ModConfig.Current.UpdateMirrorPrefix;
        if (!string.IsNullOrWhiteSpace(mirror)
            && Uri.TryCreate(mirror, UriKind.Absolute, out var mirrorUri)
            && mirrorUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && host.Equals(mirrorUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool IsValidSha256(string? hex)
        => !string.IsNullOrWhiteSpace(hex) && hex.Length == 64 && hex.All(Uri.IsHexDigit);

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ExtractZipSafely(string zipPath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        string fullDest = Path.GetFullPath(destDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName)) continue;
            string outPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!outPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"压缩包包含非法路径：{entry.FullName}");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(outPath);
            }
            else
            {
                var parent = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(outPath, overwrite: true);
            }
        }
    }

    private static string ResolveEffectivePayloadRoot(string payloadDir)
    {
        if (File.Exists(Path.Combine(payloadDir, "dist", "BaoMiHuaPlus.dll")))
            return payloadDir;

        var dirs = Directory.GetDirectories(payloadDir);
        if (dirs.Length == 1 && File.Exists(Path.Combine(dirs[0], "dist", "BaoMiHuaPlus.dll")))
            return dirs[0];

        return payloadDir;
    }

    private static (long Major, long Minor, long Patch, string Pre)? ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = SemVerRegex.Match(raw.Trim());
        if (!m.Success) return null;
        return (
            long.Parse(m.Groups["maj"].Value),
            long.Parse(m.Groups["min"].Value),
            long.Parse(m.Groups["pat"].Value),
            m.Groups["pre"].Value ?? string.Empty
        );
    }

    private static UpdateStatusKind DeriveStatusFromState(UpdateStateFile state)
    {
        if (state.Latest == null || string.IsNullOrWhiteSpace(state.Latest.Version))
            return UpdateStatusKind.Idle;
        return CompareVersions(state.Latest.Version, ModMetadata.PluginVersion) > 0
            ? UpdateStatusKind.Available
            : UpdateStatusKind.Current;
    }

    private static UpdateCheckSnapshot BuildSnapshotFromState(
        UpdateStateFile state,
        UpdateStatusKind status,
        bool fromCache,
        bool baoMiHuaUpgraded,
        string? statusMsg = null,
        string? errorMsg = null)
    {
        var (shortVer, fullVer) = ModMetadata.GetBaoMiHuaVersion();
        bool currentSupports = ModMetadata.IsVersionSupported(shortVer);
        bool latestSupports = state.Latest?.SupportedBaoMiHuaVersions is { Count: > 0 }
            ? ModMetadata.IsVersionSupported(shortVer, state.Latest.SupportedBaoMiHuaVersions)
            : true;

        var pending = GetPendingUpdate();

        string msg = statusMsg ?? status switch
        {
            UpdateStatusKind.Checking => "正在检查更新...",
            UpdateStatusKind.Available when state.Latest != null => $"发现新版本 v{state.Latest.Version}",
            UpdateStatusKind.Current => $"当前已是最新版本 v{ModMetadata.PluginVersion}",
            UpdateStatusKind.NoRelease => "暂无已发布版本",
            UpdateStatusKind.RateLimited => "GitHub 限流，请稍后再试",
            UpdateStatusKind.Error => errorMsg ?? "检查更新失败",
            _ => $"当前版本 v{ModMetadata.PluginVersion}"
        };

        return new UpdateCheckSnapshot
        {
            Status = status,
            CurrentPluginVersion = ModMetadata.PluginVersion,
            CurrentBaoMiHuaShortVersion = shortVer,
            CurrentBaoMiHuaFullVersion = fullVer,
            BaoMiHuaUpgraded = baoMiHuaUpgraded,
            CurrentSupportsBaoMiHua = currentSupports,
            LatestSupportsBaoMiHua = latestSupports,
            PatchDegraded = PatchHealthTracker.HasFailures,
            PatchSummary = PatchHealthTracker.BuildCompactSummary(),
            FailedPatchList = PatchHealthTracker.BuildFailedListText(),
            CheckedAtUnixMs = state.CheckedAtUnixMs,
            FromCache = fromCache,
            DismissedVersion = state.DismissedVersion,
            PendingStagedVersion = pending?.TargetVersion ?? string.Empty,
            Latest = state.Latest,
            StatusMessage = msg,
            ErrorMessage = errorMsg ?? string.Empty
        };
    }

    private static void RefreshSnapshotFromDisk()
    {
        var state = LoadState();
        var snap = BuildSnapshotFromState(state, DeriveStatusFromState(state), fromCache: true, baoMiHuaUpgraded: _lastSnapshot.BaoMiHuaUpgraded);
        PublishSnapshot(snap);
    }

    private static void PublishSnapshot(UpdateCheckSnapshot snap)
    {
        _lastSnapshot = snap;
        try { StateChanged?.Invoke(snap); } catch (Exception ex) { ModLog.Error("UpdateService.StateChanged handler error", ex); }
    }

    private static void UpdateHostVersionFields(UpdateStateFile state, string shortVer, string fullVer)
    {
        state.LastPluginVersion = ModMetadata.PluginVersion;
        state.LastBaoMiHuaShortVersion = shortVer;
        state.LastBaoMiHuaFullVersion = fullVer;
        var (_, _, failed) = PatchHealthTracker.GetSummary();
        state.LastPatchFailureCount = failed.Count;
        state.LastPatchFailures = failed.Select(f => $"{f.Id}:{f.DisplayName}").ToList();
    }

    private static UpdateStateFile LoadState()
    {
        lock (StateLock)
        {
            try
            {
                if (File.Exists(StatePath))
                {
                    var json = File.ReadAllText(StatePath, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<UpdateStateFile>(json, JsonOpts);
                    if (parsed != null) return parsed;
                }
            }
            catch (Exception ex)
            {
                ModLog.Warn($"UpdateService.LoadState failed: {ex.Message}");
            }
            return new UpdateStateFile();
        }
    }

    private static void SaveState(UpdateStateFile state)
    {
        lock (StateLock)
        {
            try
            {
                WriteAtomicJson(StatePath, state);
            }
            catch (Exception ex)
            {
                ModLog.Warn($"UpdateService.SaveState failed: {ex.Message}");
            }
        }
    }

    private static void WriteAtomicJson<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + $".tmp.{Environment.ProcessId}";
        string json = JsonSerializer.Serialize(value, JsonOpts);
        File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static void ShowCriticalUiFallbackPrompt(UpdateCheckSnapshot snap)
    {
        try
        {
            const uint MB_YESNO = 0x00000004;
            const uint MB_ICONWARNING = 0x00000030;
            const int IDYES = 6;

            string text;
            if (snap.HasUpdate && snap.Latest != null)
            {
                text = $"检测到网易爆米花（v{snap.CurrentBaoMiHuaShortVersion}）导致 BaoMiHua+ 部分界面补丁加载失败（{snap.FailedPatchList}）。\n\n"
                     + $"已检测到插件新版本 v{snap.Latest.Version}，是否立即下载并重启更新？";
            }
            else
            {
                text = $"检测到网易爆米花（v{snap.CurrentBaoMiHuaShortVersion}）导致 BaoMiHua+ 界面补丁加载失败（{snap.FailedPatchList}）。\n\n"
                     + $"当前暂未检测到已适配的插件新版本。是否打开 GitHub 发布页查看更新进度？";
            }

            int res = MessageBoxW(IntPtr.Zero, text, "BaoMiHua+ 兼容性提示", MB_YESNO | MB_ICONWARNING);
            if (res != IDYES) return;

            if (snap.HasUpdate && snap.Latest != null && snap.Latest.CanInstall)
            {
                var (ok, msg, _) = DownloadAndStageUpdateAsync(snap.Latest).GetAwaiter().GetResult();
                if (ok)
                {
                    var result = LaunchDetachedUpdaterAndExitAsync().GetAwaiter().GetResult();
                    if (!result.Ok) MessageBoxW(IntPtr.Zero, result.Message, "BaoMiHua+ 更新失败", 0x00000010);
                }
                else
                {
                    MessageBoxW(IntPtr.Zero, msg, "BaoMiHua+ 更新失败", 0x00000010);
                }
            }
            else
            {
                OpenReleasePage(snap.Latest?.ReleaseUrl);
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("ShowCriticalUiFallbackPrompt failed", ex);
        }
    }
}
