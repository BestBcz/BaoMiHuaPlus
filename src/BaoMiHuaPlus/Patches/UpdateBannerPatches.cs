using System.Reflection;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace BaoMiHuaPlus.Patches;

public static class UpdateBannerPatches
{
    private static Grid? FindHostGrid(ShellPage page)
    {
        // The generated XAML field names changed in 1.2.8. Prefer the public
        // content slot so both overlays stay clear of the navigation pane.
        var root = page.Content as Grid ?? (page.Content as Border)?.Child as Grid;
        var navigation = page.Content as NavigationView ?? root?.Children.OfType<NavigationView>().FirstOrDefault();
        if (navigation?.Content is Grid content) return content;

        // A wrapped NavigationView can still expose the content grid through
        // the shell's own frames. Never descend into a navigated page.
        foreach (var field in typeof(ShellPage).GetFields(BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (field.FieldType == typeof(Frame) && field.GetValue(page) is Frame { Parent: Grid host })
                return host;
        }
        return root;
    }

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
            try
            {
                var hostGrid = FindHostGrid(__instance);
                if (hostGrid == null)
                {
                    PatchHealthTracker.Record("update_banner", "主界面更新提醒", false,
                        "ShellPage content grid unavailable", criticalUi: true);
                    return;
                }

                MountBanner(__instance, hostGrid);
                MountPosterRetryBanner(__instance, hostGrid);
                mounted = true;
                if (PatchHealthTracker.HasCriticalUiFailure)
                    PatchHealthTracker.Record("update_banner", "主界面更新提醒", true, criticalUi: true);
                ModLog.Info($"UpdateBannerPatches: mounted top update & poster-retry InfoBars into ShellPage ({hostGrid.GetType().Name})");
                UpdateService.ScheduleStartupCheck(delayMs: 3500);
            }
            catch (Exception ex)
            {
                PatchHealthTracker.Record("update_banner", "主界面更新提醒", false, ex.GetType().Name, criticalUi: true);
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
                    var (okLaunch, msgLaunch) = await UpdateService.LaunchDetachedUpdaterAndExitAsync();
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
                var (okLaunch, msgLaunch) = await UpdateService.LaunchDetachedUpdaterAndExitAsync();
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

    private static void MountPosterRetryBanner(ShellPage page, Grid hostGrid)
    {
        if (hostGrid.Children.OfType<FrameworkElement>().Any(e => e.Name == "BaoMiHuaPlusPosterRetryHost"))
            return;

        bool posterDismissed = false;
        bool retrying = false;
        int lastObservedFailed = 0;

        var infoBar = new InfoBar
        {
            Name = "BaoMiHuaPlusPosterRetryInfoBar",
            IsOpen = false,
            IsClosable = true,
            Severity = InfoBarSeverity.Informational,
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 540
        };

        var retryBtn = new Button { Content = "重试失败海报" };
        var accentStyle = UpdateUiHelper.TryGetThemeStyle("AccentButtonStyle");
        if (accentStyle != null) retryBtn.Style = accentStyle;
        infoBar.ActionButton = retryBtn;

        var overlay = new Border
        {
            Name = "BaoMiHuaPlusPosterRetryHost",
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 24, 20),
            Visibility = Visibility.Collapsed,
            Child = infoBar
        };
        Canvas.SetZIndex(overlay, 940);
        if (hostGrid.RowDefinitions.Count > 0) Grid.SetRow(overlay, hostGrid.RowDefinitions.Count - 1);
        if (hostGrid.ColumnDefinitions.Count > 0) Grid.SetColumn(overlay, hostGrid.ColumnDefinitions.Count - 1);
        hostGrid.Children.Add(overlay);

        async Task RunRetryAsync(bool triggeredManually)
        {
            if (retrying) return;
            int count = PosterWallPatches.PendingFailedCount;
            if (count == 0)
            {
                if (triggeredManually)
                {
                    infoBar.Severity = InfoBarSeverity.Success;
                    infoBar.Title = "海报墙状态正常";
                    infoBar.Message = "当前没有下载失败的海报需要重试。";
                    retryBtn.Visibility = Visibility.Collapsed;
                    overlay.Visibility = Visibility.Visible;
                    infoBar.IsOpen = true;
                    await Task.Delay(2600);
                    if (!retrying)
                    {
                        infoBar.IsOpen = false;
                        overlay.Visibility = Visibility.Collapsed;
                    }
                }
                return;
            }

            retrying = true;
            posterDismissed = false;
            retryBtn.IsEnabled = false;
            retryBtn.Visibility = Visibility.Visible;
            retryBtn.Content = "重试中...";
            infoBar.Severity = InfoBarSeverity.Informational;
            infoBar.Title = $"正在重试 {count} 张失败海报...";
            infoBar.Message = "成功后将原地刷新空白海报，无需重启。";
            overlay.Visibility = Visibility.Visible;
            infoBar.IsOpen = true;

            var (total, succeeded, remaining) = await PosterWallPatches.RetryAllFailedAsync((done, tot, ok) =>
            {
                page.DispatcherQueue?.TryEnqueue(() =>
                {
                    infoBar.Title = $"正在重试失败海报 ({done}/{tot})";
                    infoBar.Message = $"已恢复 {ok} 张，成功后会自动刷新显示...";
                });
            });

            retrying = false;
            retryBtn.IsEnabled = true;

            if (remaining == 0)
            {
                infoBar.Severity = InfoBarSeverity.Success;
                infoBar.Title = $"全部 {succeeded} 张海报已恢复显示";
                infoBar.Message = "海报已写入本地缓存并原地刷新。";
                retryBtn.Visibility = Visibility.Collapsed;
                await Task.Delay(3200);
                if (!retrying && PosterWallPatches.PendingFailedCount == 0)
                {
                    infoBar.IsOpen = false;
                    overlay.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                string detail = PosterWallPatches.GetFailureBreakdownText();
                infoBar.Severity = InfoBarSeverity.Warning;
                infoBar.Title = $"已恢复 {succeeded}/{total} 张，仍有 {remaining} 张失败";
                infoBar.Message = string.IsNullOrEmpty(detail)
                    ? "可稍后再次点击重试或按 Ctrl+Shift+R。"
                    : $"主要原因：{detail}（可点击重试或按 Ctrl+Shift+R）";
                retryBtn.Content = $"再次重试 ({remaining})";
                retryBtn.Visibility = Visibility.Visible;
            }
        }

        retryBtn.Click += async (_, _) => await RunRetryAsync(triggeredManually: true);
        infoBar.CloseButtonClick += (_, _) =>
        {
            posterDismissed = true;
            overlay.Visibility = Visibility.Collapsed;
        };

        // Ctrl+Shift+R hotkey anywhere in ShellPage -> retry all failed posters immediately
        try
        {
            var accel = new KeyboardAccelerator
            {
                Key = VirtualKey.R,
                Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
            };
            accel.Invoked += async (_, args) =>
            {
                args.Handled = true;
                await RunRetryAsync(triggeredManually: true);
            };
            page.KeyboardAccelerators.Add(accel);
        }
        catch { }

        var weakPage = new WeakReference<ShellPage>(page);
        void OnPosterStatsChanged()
        {
            if (!weakPage.TryGetTarget(out var target))
            {
                PosterWallPatches.StatsChanged -= OnPosterStatsChanged;
                return;
            }
            target.DispatcherQueue?.TryEnqueue(() =>
            {
                if (retrying) return;
                int failed = PosterWallPatches.PendingFailedCount;
                if (failed == 0)
                {
                    lastObservedFailed = 0;
                    if (infoBar.IsOpen && retryBtn.Visibility == Visibility.Visible)
                    {
                        infoBar.IsOpen = false;
                        overlay.Visibility = Visibility.Collapsed;
                    }
                    return;
                }

                // Re-show subtle bottom-right retry toast when failed count grows noticeably (e.g. >= 3)
                if (posterDismissed && failed <= lastObservedFailed + 4) return;
                if (failed >= 3)
                {
                    posterDismissed = false;
                    lastObservedFailed = failed;
                    string detail = PosterWallPatches.GetFailureBreakdownText();
                    infoBar.Severity = InfoBarSeverity.Warning;
                    infoBar.Title = $"有 {failed} 张海报加载失败";
                    infoBar.Message = string.IsNullOrEmpty(detail)
                        ? "后台将自动温和重试，也可随时点击重试（快捷键 Ctrl+Shift+R）。"
                        : $"{detail} · 可点击重试（Ctrl+Shift+R）";
                    retryBtn.Content = $"重试 ({failed})";
                    retryBtn.Visibility = Visibility.Visible;
                    overlay.Visibility = Visibility.Visible;
                    infoBar.IsOpen = true;
                }
            });
        }

        PosterWallPatches.StatsChanged += OnPosterStatsChanged;
        page.Unloaded += (_, _) => PosterWallPatches.StatsChanged -= OnPosterStatsChanged;
    }
}
