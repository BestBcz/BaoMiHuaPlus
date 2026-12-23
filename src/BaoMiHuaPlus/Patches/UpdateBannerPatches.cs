using System.Reflection;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BaoMiHuaPlus.Patches;

public static class UpdateBannerPatches
{
    private static readonly FieldInfo? F_ContentGrid = AccessTools.Field(typeof(ShellPage), "mc");
    private static readonly FieldInfo? F_RootGrid = AccessTools.Field(typeof(ShellPage), "MZ");

    public static void Install(Harmony harmony)
    {
        var ctor = typeof(ShellPage)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault();
        if (ctor == null)
        {
            PatchHealthTracker.Record("update_banner", "主界面更新提醒", false, "ShellPage declared ctor not found", criticalUi: true);
            return;
        }

        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(UpdateBannerPatches), nameof(PostfixShellPageCtor)));
        PatchHealthTracker.Record("update_banner", "主界面更新提醒", true, criticalUi: true);
    }

    private static void PostfixShellPageCtor(ShellPage __instance)
    {
        if (__instance == null) return;
        bool mounted = false;
        __instance.Loaded += (_, _) =>
        {
            if (mounted) return;
            mounted = true;

            try
            {
                var hostGrid = (F_ContentGrid?.GetValue(__instance) as Grid)
                            ?? (F_RootGrid?.GetValue(__instance) as Grid);
                if (hostGrid == null)
                {
                    ModLog.Warn("UpdateBannerPatches: could not locate ShellPage host Grid");
                    return;
                }

                MountBanner(__instance, hostGrid);
                ModLog.Info($"UpdateBannerPatches: mounted top update InfoBar into ShellPage ({hostGrid.GetType().Name})");
                UpdateService.ScheduleStartupCheck(delayMs: 3500);
            }
            catch (Exception ex)
            {
                ModLog.Error("UpdateBannerPatches: failed to mount banner", ex);
            }
        };
    }

    private static void MountBanner(ShellPage page, Grid hostGrid)
    {
        if (hostGrid.Children.OfType<FrameworkElement>().Any(e => e.Name == "BaoMiHuaPlusUpdateBannerHost"))
            return;

        bool sessionDismissed = false;
        bool busyDownloading = false;

        var infoBar = new InfoBar
        {
            Name = "BaoMiHuaPlusUpdateInfoBar",
            IsOpen = false,
            IsClosable = true,
            Severity = InfoBarSeverity.Informational,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var progressBar = new ProgressBar
        {
            Visibility = Visibility.Collapsed,
            Minimum = 0,
            Maximum = 100,
            Height = 3,
            Margin = new Thickness(0, 0, 0, 8)
        };

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 10)
        };

        var btnPrimary = new Button { Content = "立即更新并重启" };
        var accentStyle = UpdateUiHelper.TryGetThemeStyle("AccentButtonStyle");
        if (accentStyle != null) btnPrimary.Style = accentStyle;

        var btnStageOnly = new Button { Content = "下次启动更新" };
        var btnNotes = new Button { Content = "更新日志" };
        var btnDismiss = new Button { Content = "忽略此版本" };

        actionRow.Children.Add(btnPrimary);
        actionRow.Children.Add(btnStageOnly);
        actionRow.Children.Add(btnNotes);
        actionRow.Children.Add(btnDismiss);

        var contentStack = new StackPanel { Spacing = 6 };
        contentStack.Children.Add(progressBar);
        contentStack.Children.Add(actionRow);
        infoBar.Content = contentStack;

        // Dock unobtrusively at top of content Grid without shifting layout when hidden
        var hostOverlay = new Border
        {
            Name = "BaoMiHuaPlusUpdateBannerHost",
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(24, 10, 24, 0),
            Visibility = Visibility.Collapsed,
            Child = infoBar
        };
        Canvas.SetZIndex(hostOverlay, 950);
        if (hostGrid.RowDefinitions.Count > 0) Grid.SetRow(hostOverlay, 0);
        if (hostGrid.ColumnDefinitions.Count > 0) Grid.SetColumn(hostOverlay, 0);
        if (hostGrid.ColumnDefinitions.Count > 1) Grid.SetColumnSpan(hostOverlay, hostGrid.ColumnDefinitions.Count);

        hostGrid.Children.Add(hostOverlay);

        void ApplySnapshot(UpdateCheckSnapshot snap)
        {
            if (busyDownloading) return;

            if (sessionDismissed && string.IsNullOrEmpty(snap.PendingStagedVersion))
            {
                infoBar.IsOpen = false;
                hostOverlay.Visibility = Visibility.Collapsed;
                return;
            }

            // 1. Staged update already downloaded -> prompt quick restart
            if (!string.IsNullOrEmpty(snap.PendingStagedVersion))
            {
                infoBar.Severity = InfoBarSeverity.Success;
                infoBar.Title = $"BaoMiHua+ v{snap.PendingStagedVersion} 已准备就绪";
                infoBar.Message = "已通过 SHA-256 校验。可立即重启爆米花生效，或继续观影并在下次启动时自动更新。";
                btnPrimary.Content = "立即重启并更新";
                btnPrimary.Visibility = Visibility.Visible;
                btnPrimary.IsEnabled = true;
                btnStageOnly.Visibility = Visibility.Collapsed;
                btnNotes.Visibility = snap.Latest != null ? Visibility.Visible : Visibility.Collapsed;
                btnDismiss.Visibility = Visibility.Collapsed;
                progressBar.Visibility = Visibility.Collapsed;
                hostOverlay.Visibility = Visibility.Visible;
                infoBar.IsOpen = true;
                return;
            }

            // 2. New plugin release available & not dismissed
            if (snap.HasUpdate && !snap.IsDismissed && snap.Latest != null)
            {
                bool urgent = snap.PatchDegraded || !snap.CurrentSupportsBaoMiHua || snap.BaoMiHuaUpgraded;
                infoBar.Severity = urgent ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;

                if (snap.PatchDegraded)
                {
                    infoBar.Title = $"检测到爆米花 v{snap.CurrentBaoMiHuaShortVersion} 补丁异常，建议升级 BaoMiHua+ v{snap.Latest.Version}";
                    infoBar.Message = $"未生效：{snap.FailedPatchList}。" + (snap.LatestSupportsBaoMiHua
                        ? $"新版本 v{snap.Latest.Version} 已适配当前爆米花。"
                        : $"可更新至 v{snap.Latest.Version} 查看兼容改进。");
                }
                else if (snap.BaoMiHuaUpgraded)
                {
                    infoBar.Title = $"爆米花已更新至 v{snap.CurrentBaoMiHuaShortVersion} · 发现插件新版 v{snap.Latest.Version}";
                    infoBar.Message = $"当前插件 v{snap.CurrentPluginVersion}，点击即可自动下载校验并更新（个人配置不受影响）。";
                }
                else
                {
                    infoBar.Title = $"发现 BaoMiHua+ 新版本 v{snap.Latest.Version}";
                    infoBar.Message = $"当前版本 v{snap.CurrentPluginVersion}，可在不打断观影的情况下预下载并在下次启动自动生效。";
                }

                btnPrimary.Content = snap.Latest.CanInstall ? "立即更新并重启" : "前往发布页下载";
                btnPrimary.Visibility = Visibility.Visible;
                btnPrimary.IsEnabled = true;
                btnStageOnly.Content = "下次启动更新";
                btnStageOnly.Visibility = snap.Latest.CanInstall ? Visibility.Visible : Visibility.Collapsed;
                btnStageOnly.IsEnabled = true;
                btnNotes.Visibility = Visibility.Visible;
                btnDismiss.Visibility = Visibility.Visible;
                progressBar.Visibility = Visibility.Collapsed;
                hostOverlay.Visibility = Visibility.Visible;
                infoBar.IsOpen = true;
                return;
            }

            // 3. Patch degraded or unsupported BaoMiHua version (no newer plugin release yet)
            if (snap.PatchDegraded || !snap.CurrentSupportsBaoMiHua)
            {
                infoBar.Severity = InfoBarSeverity.Warning;
                infoBar.Title = snap.PatchDegraded
                    ? $"爆米花 v{snap.CurrentBaoMiHuaShortVersion} 导致部分插件补丁未生效"
                    : $"爆米花已更新至 v{snap.CurrentBaoMiHuaShortVersion}（当前插件针对 {string.Join("/", ModMetadata.SupportedBaoMiHuaVersions)} 构建）";
                infoBar.Message = snap.PatchDegraded
                    ? $"受影响模块：{snap.FailedPatchList}。暂未检测到已适配的插件新版本，可点击检查或前往发布页关注。"
                    : $"当前补丁状态：{snap.PatchSummary}。如遇功能异常可检查适配更新。";

                btnPrimary.Content = "重新检查更新";
                btnPrimary.Visibility = Visibility.Visible;
                btnPrimary.IsEnabled = true;
                btnStageOnly.Visibility = Visibility.Collapsed;
                btnNotes.Content = "前往发布页";
                btnNotes.Visibility = Visibility.Visible;
                btnDismiss.Visibility = Visibility.Collapsed;
                progressBar.Visibility = Visibility.Collapsed;
                hostOverlay.Visibility = Visibility.Visible;
                infoBar.IsOpen = true;
                return;
            }

            infoBar.IsOpen = false;
            hostOverlay.Visibility = Visibility.Collapsed;
        }

        async Task RunDownloadAsync(bool restartImmediately)
        {
            var snap = UpdateService.CurrentSnapshot;
            if (!string.IsNullOrEmpty(snap.PendingStagedVersion))
            {
                if (restartImmediately)
                {
                    var (okLaunch, msgLaunch) = UpdateService.LaunchDetachedUpdaterAndExit(relaunchAfterApply: true);
                    if (!okLaunch)
                    {
                        await UpdateUiHelper.ShowSimpleDialogAsync(page.XamlRoot, "启动更新失败", msgLaunch);
                    }
                }
                return;
            }

            if (snap.Latest == null) return;
            if (!snap.Latest.CanInstall)
            {
                UpdateService.OpenReleasePage(snap.Latest.ReleaseUrl);
                return;
            }

            busyDownloading = true;
            btnPrimary.IsEnabled = false;
            btnStageOnly.IsEnabled = false;
            btnDismiss.IsEnabled = false;
            progressBar.Visibility = Visibility.Visible;
            progressBar.IsIndeterminate = true;
            infoBar.Message = $"正在下载 BaoMiHua+ v{snap.Latest.Version}...";

            var (ok, message, _) = await UpdateService.DownloadAndStageUpdateAsync(
                snap.Latest,
                (statusText, pct) =>
                {
                    page.DispatcherQueue?.TryEnqueue(() =>
                    {
                        infoBar.Message = statusText;
                        if (pct.HasValue)
                        {
                            progressBar.IsIndeterminate = false;
                            progressBar.Value = pct.Value * 100.0;
                        }
                        else
                        {
                            progressBar.IsIndeterminate = true;
                        }
                    });
                });

            busyDownloading = false;
            btnPrimary.IsEnabled = true;
            btnStageOnly.IsEnabled = true;
            btnDismiss.IsEnabled = true;
            progressBar.Visibility = Visibility.Collapsed;

            if (!ok)
            {
                infoBar.Severity = InfoBarSeverity.Error;
                infoBar.Message = message;
                return;
            }

            if (restartImmediately)
            {
                infoBar.Severity = InfoBarSeverity.Success;
                infoBar.Message = "校验通过，正在重启网易爆米花并应用更新...";
                var (okLaunch, msgLaunch) = UpdateService.LaunchDetachedUpdaterAndExit(relaunchAfterApply: true);
                if (!okLaunch)
                {
                    infoBar.Severity = InfoBarSeverity.Warning;
                    infoBar.Message = msgLaunch;
                }
            }
            else
            {
                ApplySnapshot(UpdateService.CurrentSnapshot);
            }
        }

        btnPrimary.Click += async (_, _) =>
        {
            var snap = UpdateService.CurrentSnapshot;
            if (!string.IsNullOrEmpty(snap.PendingStagedVersion) || (snap.HasUpdate && snap.Latest != null))
            {
                await RunDownloadAsync(restartImmediately: true);
            }
            else
            {
                btnPrimary.IsEnabled = false;
                await UpdateService.CheckForUpdatesAsync(force: true);
                btnPrimary.IsEnabled = true;
            }
        };

        btnStageOnly.Click += async (_, _) =>
        {
            await RunDownloadAsync(restartImmediately: false);
        };

        btnNotes.Click += async (_, _) =>
        {
            var snap = UpdateService.CurrentSnapshot;
            if (snap.HasUpdate && snap.Latest != null)
            {
                await UpdateUiHelper.ShowReleaseNotesDialogAsync(page.XamlRoot, snap);
            }
            else
            {
                UpdateService.OpenReleasePage(snap.Latest?.ReleaseUrl);
            }
        };

        btnDismiss.Click += (_, _) =>
        {
            var ver = UpdateService.CurrentSnapshot.Latest?.Version;
            if (!string.IsNullOrEmpty(ver))
            {
                UpdateService.DismissVersion(ver);
            }
            sessionDismissed = true;
            infoBar.IsOpen = false;
            hostOverlay.Visibility = Visibility.Collapsed;
        };

        infoBar.CloseButtonClick += (_, _) =>
        {
            sessionDismissed = true;
            hostOverlay.Visibility = Visibility.Collapsed;
        };

        var weakPage = new WeakReference<ShellPage>(page);
        void OnUpdateStateChanged(UpdateCheckSnapshot snap)
        {
            if (!weakPage.TryGetTarget(out var target))
            {
                UpdateService.StateChanged -= OnUpdateStateChanged;
                return;
            }
            target.DispatcherQueue?.TryEnqueue(() =>
            {
                try { ApplySnapshot(snap); } catch { }
            });
        }

        UpdateService.StateChanged += OnUpdateStateChanged;
        page.Unloaded += (_, _) => UpdateService.StateChanged -= OnUpdateStateChanged;

        // Render initial state if already available
        ApplySnapshot(UpdateService.CurrentSnapshot);
    }
}
