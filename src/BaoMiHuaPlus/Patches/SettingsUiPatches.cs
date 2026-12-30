using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly;
using Filmly.Contracts.Services;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WinRT.Interop;

namespace BaoMiHuaPlus.Patches;

public static class SettingsUiPatches
{
    private static readonly FieldInfo? F_ScrollViewer = SettingsField<ScrollViewer>("Mm", "MN");
    private static readonly FieldInfo? F_AboutExpander = SettingsField<Expander>("Mr", "MS");
    private static readonly FieldInfo? F_HwAccelSwitch = SettingsField<ToggleSwitch>("MT", "MU");

    private static FieldInfo? SettingsField<T>(string legacy, string current)
    {
        var field = AccessTools.DeclaredField(typeof(SettingsPage), ModMetadata.IsClient128 ? current : legacy);
        return field is { IsStatic: false } && field.FieldType == typeof(T) ? field : null;
    }

    public static void Install(Harmony harmony)
    {
        var ctor = AccessTools.Constructor(typeof(SettingsPage), Type.EmptyTypes);
        if (ctor == null)
        {
            PatchHealthTracker.Record("settings_ui", "设置页增强面板", false, "SettingsPage..ctor not found", criticalUi: true);
            return;
        }
        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(SettingsUiPatches), nameof(PostfixSettingsPageCtor)));
        bool anchors = F_ScrollViewer != null && F_AboutExpander != null;
        PatchHealthTracker.Record("settings_ui", "设置页增强面板", anchors,
            anchors ? "" : "SettingsPage ScrollViewer/Expander binding", criticalUi: true);
    }

    private static void PostfixSettingsPageCtor(SettingsPage __instance)
    {
        bool injected = false;
        __instance.Loaded += (_, _) =>
        {
            if (injected) return;
            try
            {
                var host = FindSettingsStackPanel(__instance);
                if (host == null)
                {
                    ModLog.Warn("SettingsUiPatches: could not locate host StackPanel in SettingsPage");
                    return;
                }

                if (host.Children.OfType<FrameworkElement>().Any(e => e.Name == "BaoMiHuaPlusSettingsPanel"))
                {
                    injected = true;
                    return;
                }

                var nativeExpander = F_AboutExpander?.GetValue(__instance) as Expander;
                var panel = BuildModSettingsPanel(__instance, host, nativeExpander);
                host.Children.Add(panel);
                injected = true;
                ModLog.Info($"SettingsUiPatches: injected native collapsible BaoMiHua+ panel (children={host.Children.Count})");
            }
            catch (Exception ex)
            {
                ModLog.Error("SettingsUiPatches: failed to inject panel", ex);
            }
        };
    }

    private static StackPanel? FindSettingsStackPanel(SettingsPage page)
    {
        var sv = F_ScrollViewer?.GetValue(page) as ScrollViewer;

        DependencyObject? anchor = (DependencyObject?)(F_AboutExpander?.GetValue(page) as Expander)
                                ?? (F_HwAccelSwitch?.GetValue(page) as ToggleSwitch);
        if (anchor != null)
        {
            StackPanel? topVerticalSp = null;
            var cur = VisualTreeHelper.GetParent(anchor);
            while (cur != null && !ReferenceEquals(cur, sv) && !ReferenceEquals(cur, page))
            {
                if (cur is StackPanel sp && sp.Orientation == Orientation.Vertical)
                {
                    topVerticalSp = sp;
                }
                cur = VisualTreeHelper.GetParent(cur);
            }
            if (topVerticalSp != null) return topVerticalSp;
        }

        if (sv != null)
        {
            if (sv.Content is StackPanel sp) return sp;
            if (sv.Content is DependencyObject d) return FindFirstVerticalStackPanel(d);
        }
        return null;
    }

    private static StackPanel? FindFirstVerticalStackPanel(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is StackPanel sp && sp.Orientation == Orientation.Vertical && sp.Children.Count >= 2)
                return sp;
            var found = FindFirstVerticalStackPanel(child);
            if (found != null) return found;
        }
        return null;
    }

    private static TextBlock? FindNativeSectionHeaderSample(StackPanel host)
    {
        // Native section titles ("AI 功能扩展", "账号及反馈", "关于") are direct TextBlock children of the host StackPanel
        for (int i = host.Children.Count - 1; i >= 0; i--)
        {
            if (host.Children[i] is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text) && tb.FontSize >= 14 && tb.FontSize <= 22)
            {
                return tb;
            }
        }
        return null;
    }

    private static UIElement BuildModSettingsPanel(
        SettingsPage page,
        StackPanel host,
        Expander? nativeExpander)
    {
        var cfg = ModConfig.Current;
        // Text and card surfaces inherit WinUI's live theme. A brush copied from
        // Application.Resources here would keep the initial theme after a switch.
        var dividerBrush = new SolidColorBrush(Color.FromArgb(46, 128, 128, 128));
        var subtleBg = new SolidColorBrush(Color.FromArgb(28, 128, 128, 128));
        var accentButtonStyle = UpdateUiHelper.TryGetThemeStyle("AccentButtonStyle");

        var container = new StackPanel
        {
            Name = "BaoMiHuaPlusSettingsPanel",
            Spacing = 8,
            Margin = new Thickness(0, 20, 0, 32),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // === Section header matching native "AI 功能扩展" / "账号及反馈" / "关于" ===
        var sampleHeader = FindNativeSectionHeaderSample(host);
        var sectionHeader = new TextBlock
        {
            Text = "扩展插件",
            FontSize = sampleHeader?.FontSize ?? 15,
            FontWeight = sampleHeader?.FontWeight ?? FontWeights.Normal,
            Margin = new Thickness(0, 4, 0, 4)
        };
        container.Children.Add(sectionHeader);

        // === Native-matched collapsible Expander (collapsed by default) ===
        var expander = new Expander
        {
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(20, 14, 20, 18)
        };
        if (nativeExpander?.Style != null) expander.Style = nativeExpander.Style;
        if (nativeExpander != null)
        {
            expander.BorderThickness = nativeExpander.BorderThickness;
            expander.CornerRadius = nativeExpander.CornerRadius;
            expander.MinHeight = nativeExpander.MinHeight;
        }
        else
        {
            expander.BorderThickness = new Thickness(1);
            expander.CornerRadius = new CornerRadius(4);
            expander.MinHeight = 64;
        }

        // --- Expander Header (matches native "网易爆米花 / 版本 1.2.6" row) ---
        var headerGrid = new Grid
        {
            ColumnSpacing = 14,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 6, 4, 6)
        };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var headerIcon = new FontIcon
        {
            Glyph = "\uE9D9",
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0)
        };
        var accentBrush = new SolidColorBrush();
        void RefreshAccent() => accentBrush.Color = container.ActualTheme == ElementTheme.Dark
            ? Color.FromArgb(255, 151, 192, 255)
            : Color.FromArgb(255, 0, 91, 169);
        container.Loaded += (_, _) => RefreshAccent();
        container.ActualThemeChanged += (_, _) => RefreshAccent();
        headerIcon.Foreground = accentBrush;
        Grid.SetColumn(headerIcon, 0);
        headerGrid.Children.Add(headerIcon);

        var headerMid = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = "BaoMiHua+ 增强插件",
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        });

        var versionPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 2),
            Background = subtleBg,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"v{ModMetadata.PluginVersion}",
                FontSize = 11,
                Opacity = 0.78
            }
        };
        titleRow.Children.Add(versionPill);

        var headerBadgeText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var headerBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 1, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = headerBadgeText
        };
        headerMid.Children.Add(titleRow);
        headerMid.Children.Add(headerBadge);

        var headerSummaryText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        headerSummaryText.Opacity = 0.78;

        headerMid.Children.Add(headerSummaryText);
        Grid.SetColumn(headerMid, 1);
        headerGrid.Children.Add(headerMid);

        expander.Header = headerGrid;

        // --- Expander Body ---
        var body = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };

        var configWarning = new InfoBar
        {
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(configWarning);
        void RefreshConfigWarning()
        {
            var warning = cfg.SaveWarning;
            configWarning.Message = warning ?? string.Empty;
            configWarning.Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;
            configWarning.IsOpen = warning != null;
        }
        RefreshConfigWarning();
        expander.Expanding += (_, _) => RefreshConfigWarning();

        bool SaveSettings()
        {
            bool saved = cfg.TrySave();
            RefreshConfigWarning();
            if (!saved && configWarning.IsLoaded) configWarning.StartBringIntoView();
            return saved;
        }

        var toolbar = new Grid { ColumnSpacing = 16, RowSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(toolbar);
        try
        {
            var themes = ThemeUiHelper.CreateSelector(page.ViewModel, App.GetService<IThemeSelectorService>());
            Grid.SetColumn(themes, 1);
            toolbar.Children.Add(themes);
            toolbar.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width == e.PreviousSize.Width) return;
                bool narrow = e.NewSize.Width < 470;
                Grid.SetRow(themes, narrow ? 1 : 0);
                Grid.SetColumn(themes, narrow ? 0 : 1);
                Grid.SetColumnSpan(themes, narrow ? 2 : 1);
                themes.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            };

            PatchHealthTracker.Record("theme", "外观主题", true);
        }
        catch (Exception ex)
        {
            PatchHealthTracker.Record("theme", "外观主题", false, ex.Message);
        }

        void RefreshHeaderSummary()
        {
            var snap = UpdateService.CurrentSnapshot;
            headerSummaryText.Text = $"播放策略 · {BufferPolicy.Names[(int)cfg.PlaybackPreset]} · {snap.PatchSummary}";

            if (!string.IsNullOrEmpty(snap.PendingStagedVersion))
            {
                headerBadge.Visibility = Visibility.Visible;
                headerBadge.Background = new SolidColorBrush(Color.FromArgb(48, 40, 180, 90));
                headerBadgeText.Text = $"待重启更新 v{snap.PendingStagedVersion}";
            }
            else if (snap.HasUpdate && !snap.IsDismissed && snap.Latest != null)
            {
                headerBadge.Visibility = Visibility.Visible;
                headerBadge.Background = new SolidColorBrush(Color.FromArgb(48, 70, 145, 255));
                headerBadgeText.Text = $"有新版本 v{snap.Latest.Version}";
            }
            else if (snap.PatchDegraded || !snap.CurrentSupportsBaoMiHua)
            {
                headerBadge.Visibility = Visibility.Visible;
                headerBadge.Background = new SolidColorBrush(Color.FromArgb(48, 225, 145, 0));
                headerBadgeText.Text = snap.PatchDegraded ? "部分补丁待适配" : "爆米花已升级";
            }
            else
            {
                headerBadge.Visibility = Visibility.Collapsed;
            }
        }

        // ============================================================
        // 1. Version, Compatibility & Auto-Update section
        // ============================================================
        var updateSection = new StackPanel { Spacing = 10 };

        var verMetaText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        verMetaText.Opacity = 0.78;

        var quickActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var btnCheckUpdate = new Button { Content = "检查更新" };
        var btnOpenRepo = new Button { Content = "打开发布页" };
        btnOpenRepo.Click += (_, _) => UpdateService.OpenReleasePage(UpdateService.CurrentSnapshot.Latest?.ReleaseUrl);
        var openLibrary = new Button { Content = "打开媒体库" };
        openLibrary.Click += async (_, _) => await LibraryDialog.ShowAsync(page);
        if (accentButtonStyle != null) openLibrary.Style = accentButtonStyle;
        quickActions.Children.Add(openLibrary);
        quickActions.Children.Add(btnCheckUpdate);
        toolbar.Children.Add(quickActions);
        updateSection.Children.Add(verMetaText);
        updateSection.Children.Add(btnOpenRepo);

        // Dynamic update status callout (hidden unless actionable / message)
        var updateStatusInfoBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var updateProgressBar = new ProgressBar
        {
            Visibility = Visibility.Collapsed,
            Minimum = 0,
            Maximum = 100,
            Height = 3,
            Margin = new Thickness(0, 0, 0, 8)
        };
        var updateActionRow = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        var btnUpdateNow = new Button { Content = "立即更新并重启" };
        if (accentButtonStyle != null) btnUpdateNow.Style = accentButtonStyle;
        var btnUpdateNextLaunch = new Button { Content = "下载并下次启动生效" };
        var btnViewNotes = new Button { Content = "查看更新日志" };
        var btnIgnoreVer = new Button { Content = "忽略此版本" };
        updateActionRow.Children.Add(btnUpdateNow);
        updateActionRow.Children.Add(btnUpdateNextLaunch);
        updateActionRow.Children.Add(btnViewNotes);
        updateActionRow.Children.Add(btnIgnoreVer);

        var updateBarBody = new StackPanel { Spacing = 6 };
        updateBarBody.Children.Add(updateProgressBar);
        updateBarBody.Children.Add(updateActionRow);
        updateStatusInfoBar.Content = updateBarBody;
        body.Children.Add(updateStatusInfoBar);

        bool updateBusy = false;

        void RefreshUpdateUi(UpdateCheckSnapshot snap)
        {
            RefreshHeaderSummary();

            var patchDetails = string.Join("\n", PatchHealthTracker.GetSnapshot().Select(p =>
                $"{(p.Ok ? "✓" : "✗")} {p.DisplayName}{(string.IsNullOrEmpty(p.Detail) ? "" : $" ({p.Detail})")}"));
            ToolTipService.SetToolTip(verMetaText,
                $"插件版本：v{snap.CurrentPluginVersion}\n爆米花构建：{snap.CurrentBaoMiHuaFullVersion}\n支持爆米花：{string.Join(", ", ModMetadata.SupportedBaoMiHuaVersions)}\n\n补丁状态：\n{patchDetails}");

            verMetaText.Text = $"插件 v{snap.CurrentPluginVersion} · 爆米花 v{snap.CurrentBaoMiHuaShortVersion} · {snap.PatchSummary} · 上次检查：{UpdateService.FormatLastChecked(snap.CheckedAtUnixMs)}";

            if (updateBusy) return;

            btnCheckUpdate.IsEnabled = snap.Status != UpdateStatusKind.Checking;
            btnCheckUpdate.Content = snap.Status == UpdateStatusKind.Checking ? "检查中..." : "检查更新";

            if (!string.IsNullOrEmpty(snap.PendingStagedVersion))
            {
                updateStatusInfoBar.Severity = InfoBarSeverity.Success;
                updateStatusInfoBar.Title = $"新版本 v{snap.PendingStagedVersion} 已下载并校验完成";
                updateStatusInfoBar.Message = "点击「立即重启并更新」即可生效，或等待下次打开爆米花时自动完成替换。";
                btnUpdateNow.Content = "立即重启并更新";
                btnUpdateNow.Visibility = Visibility.Visible;
                btnUpdateNextLaunch.Visibility = Visibility.Collapsed;
                btnViewNotes.Visibility = snap.Latest != null ? Visibility.Visible : Visibility.Collapsed;
                btnIgnoreVer.Visibility = Visibility.Collapsed;
                updateActionRow.Visibility = Visibility.Visible;
                updateProgressBar.Visibility = Visibility.Collapsed;
                updateStatusInfoBar.Visibility = Visibility.Visible;
                updateStatusInfoBar.IsOpen = true;
            }
            else if (snap.HasUpdate && snap.Latest != null)
            {
                string compatTag = snap.Latest.SupportedBaoMiHuaVersions.Count > 0
                    ? (snap.LatestSupportsBaoMiHua
                        ? $"已适配当前爆米花 v{snap.CurrentBaoMiHuaShortVersion}"
                        : $"适配爆米花 {string.Join("/", snap.Latest.SupportedBaoMiHuaVersions)}")
                    : "通用增强更新";
                updateStatusInfoBar.Severity = snap.PatchDegraded ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
                updateStatusInfoBar.Title = $"发现新版本 v{snap.Latest.Version}（{compatTag}）";
                updateStatusInfoBar.Message = snap.IsDismissed
                    ? "你此前已忽略此版本的顶部提醒，仍可随时在此更新。"
                    : (snap.Latest.CanInstall
                        ? "已提供 SHA-256 校验包，支持一键重启更新或下载后下次启动自动生效（保留所有个人配置）。"
                        : "此版本未附带校验包，请点击前往发布页手动下载。");
                btnUpdateNow.Content = snap.Latest.CanInstall ? "立即更新并重启" : "前往发布页下载";
                btnUpdateNow.Visibility = Visibility.Visible;
                btnUpdateNextLaunch.Visibility = snap.Latest.CanInstall ? Visibility.Visible : Visibility.Collapsed;
                btnViewNotes.Visibility = Visibility.Visible;
                btnIgnoreVer.Visibility = snap.IsDismissed ? Visibility.Collapsed : Visibility.Visible;
                updateActionRow.Visibility = Visibility.Visible;
                updateProgressBar.Visibility = Visibility.Collapsed;
                updateStatusInfoBar.Visibility = Visibility.Visible;
                updateStatusInfoBar.IsOpen = true;
            }
            else if (snap.Status == UpdateStatusKind.Error || snap.Status == UpdateStatusKind.RateLimited)
            {
                updateStatusInfoBar.Severity = InfoBarSeverity.Warning;
                updateStatusInfoBar.Title = snap.Status == UpdateStatusKind.RateLimited ? "GitHub 暂时限流" : "更新检查未完成";
                updateStatusInfoBar.Message = string.IsNullOrEmpty(snap.ErrorMessage) ? snap.StatusMessage : snap.ErrorMessage;
                updateActionRow.Visibility = Visibility.Collapsed;
                updateProgressBar.Visibility = Visibility.Collapsed;
                updateStatusInfoBar.Visibility = Visibility.Visible;
                updateStatusInfoBar.IsOpen = true;
            }
            else if (snap.PatchDegraded || !snap.CurrentSupportsBaoMiHua)
            {
                updateStatusInfoBar.Severity = InfoBarSeverity.Warning;
                updateStatusInfoBar.Title = snap.PatchDegraded
                    ? $"检测到补丁未完全生效（{snap.FailedPatchList}）"
                    : $"爆米花版本 v{snap.CurrentBaoMiHuaShortVersion} 超出当前插件已验证范围";
                updateStatusInfoBar.Message = "当前暂未检测到更新的插件版本，建议关注 GitHub Releases 获取适配更新。";
                updateActionRow.Visibility = Visibility.Collapsed;
                updateProgressBar.Visibility = Visibility.Collapsed;
                updateStatusInfoBar.Visibility = Visibility.Visible;
                updateStatusInfoBar.IsOpen = true;
            }
            else
            {
                updateStatusInfoBar.IsOpen = false;
                updateStatusInfoBar.Visibility = Visibility.Collapsed;
            }
        }

        async Task ExecuteUpdateDownloadAsync(bool restartNow)
        {
            var snap = UpdateService.CurrentSnapshot;
            if (!string.IsNullOrEmpty(snap.PendingStagedVersion))
            {
                if (restartNow)
                {
                    var (okL, msgL) = await UpdateService.LaunchDetachedUpdaterAndExitAsync();
                    if (!okL) await UpdateUiHelper.ShowSimpleDialogAsync(page.XamlRoot, "启动更新失败", msgL);
                }
                return;
            }
            if (snap.Latest == null) return;
            if (!snap.Latest.CanInstall)
            {
                UpdateService.OpenReleasePage(snap.Latest.ReleaseUrl);
                return;
            }

            updateBusy = true;
            btnCheckUpdate.IsEnabled = false;
            btnUpdateNow.IsEnabled = false;
            btnUpdateNextLaunch.IsEnabled = false;
            btnIgnoreVer.IsEnabled = false;
            updateProgressBar.Visibility = Visibility.Visible;
            updateProgressBar.IsIndeterminate = true;
            updateStatusInfoBar.Visibility = Visibility.Visible;
            updateStatusInfoBar.IsOpen = true;
            updateStatusInfoBar.Severity = InfoBarSeverity.Informational;
            updateStatusInfoBar.Title = $"正在准备 BaoMiHua+ v{snap.Latest.Version}";
            updateStatusInfoBar.Message = "正在连接 GitHub 下载安装包...";

            var (ok, message, _) = await UpdateService.DownloadAndStageUpdateAsync(
                snap.Latest,
                (text, pct) =>
                {
                    page.DispatcherQueue?.TryEnqueue(() =>
                    {
                        updateStatusInfoBar.Message = text;
                        if (pct.HasValue)
                        {
                            updateProgressBar.IsIndeterminate = false;
                            updateProgressBar.Value = pct.Value * 100.0;
                        }
                        else
                        {
                            updateProgressBar.IsIndeterminate = true;
                        }
                    });
                });

            updateBusy = false;
            btnCheckUpdate.IsEnabled = true;
            btnUpdateNow.IsEnabled = true;
            btnUpdateNextLaunch.IsEnabled = true;
            btnIgnoreVer.IsEnabled = true;
            updateProgressBar.Visibility = Visibility.Collapsed;

            if (!ok)
            {
                updateStatusInfoBar.Severity = InfoBarSeverity.Error;
                updateStatusInfoBar.Title = "更新下载失败";
                updateStatusInfoBar.Message = message;
                return;
            }

            if (restartNow)
            {
                updateStatusInfoBar.Severity = InfoBarSeverity.Success;
                updateStatusInfoBar.Title = "正在重启并应用更新...";
                updateStatusInfoBar.Message = "网易爆米花将自动关闭、替换文件并重新启动。";
                var (okL, msgL) = await UpdateService.LaunchDetachedUpdaterAndExitAsync();
                if (!okL)
                {
                    updateStatusInfoBar.Severity = InfoBarSeverity.Warning;
                    updateStatusInfoBar.Title = "未能自动重启";
                    updateStatusInfoBar.Message = msgL;
                }
            }
            else
            {
                RefreshUpdateUi(UpdateService.CurrentSnapshot);
            }
        }

        btnCheckUpdate.Click += async (_, _) =>
        {
            btnCheckUpdate.IsEnabled = false;
            btnCheckUpdate.Content = "检查中...";
            var snap = await UpdateService.CheckForUpdatesAsync(force: true);
            RefreshUpdateUi(snap);
            if (snap.Status == UpdateStatusKind.Current && !snap.PatchDegraded && snap.CurrentSupportsBaoMiHua)
            {
                updateStatusInfoBar.Severity = InfoBarSeverity.Success;
                updateStatusInfoBar.Title = $"当前已是最新版本 v{snap.CurrentPluginVersion}";
                updateStatusInfoBar.Message = $"与当前网易爆米花 v{snap.CurrentBaoMiHuaShortVersion} 兼容正常。";
                updateActionRow.Visibility = Visibility.Collapsed;
                updateStatusInfoBar.Visibility = Visibility.Visible;
                updateStatusInfoBar.IsOpen = true;
            }
        };
        btnUpdateNow.Click += async (_, _) => await ExecuteUpdateDownloadAsync(restartNow: true);
        btnUpdateNextLaunch.Click += async (_, _) => await ExecuteUpdateDownloadAsync(restartNow: false);
        btnViewNotes.Click += async (_, _) => await UpdateUiHelper.ShowReleaseNotesDialogAsync(page.XamlRoot, UpdateService.CurrentSnapshot);
        btnIgnoreVer.Click += (_, _) =>
        {
            var v = UpdateService.CurrentSnapshot.Latest?.Version;
            if (!string.IsNullOrEmpty(v)) UpdateService.DismissVersion(v);
        };

        updateSection.Children.Add(MakeToggleRow(
            "启动时后台自动检查更新",
            "通常每 12 小时检查一次。客户端升级或补丁异常时会提前检查。",
            cfg.AutoCheckUpdates,
            v => { cfg.AutoCheckUpdates = v; SaveSettings(); }));

        var mirrorBox = new TextBox
        {
            Header = "GitHub 下载镜像（可选）", PlaceholderText = "留空直连",
            Text = cfg.UpdateMirrorPrefix,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var mirrorSaveBtn = new Button { Content = "保存镜像" };
        mirrorBox.TextChanged += (_, _) =>
        {
            if (mirrorBox.Text != cfg.UpdateMirrorPrefix) mirrorSaveBtn.Content = "保存镜像";
        };
        mirrorSaveBtn.Click += (_, _) =>
        {
            var previous = cfg.UpdateMirrorPrefix;
            cfg.UpdateMirrorPrefix = mirrorBox.Text?.Trim() ?? string.Empty;
            if (!SaveSettings())
            {
                cfg.UpdateMirrorPrefix = previous;
                mirrorSaveBtn.Content = "保存失败，重试";
                return;
            }
            mirrorBox.Text = cfg.UpdateMirrorPrefix;
            mirrorSaveBtn.Content = string.IsNullOrEmpty(cfg.UpdateMirrorPrefix) ? "已恢复直连" : "已保存";
        };
        updateSection.Children.Add(ActionField(mirrorBox, mirrorSaveBtn));

        // ============================================================
        // 2. Official Shortcut Takeover (Scheme A)
        // ============================================================
        var shortcutRow = new StackPanel { Spacing = 8 };

        var shortcutLeft = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        shortcutLeft.Children.Add(new TextBlock
        {
            Text = "官方快捷方式",
            FontSize = 14,
            FontWeight = FontWeights.Medium
        });
        var shortcutDesc = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        shortcutDesc.Opacity = 0.78;
        shortcutLeft.Children.Add(shortcutDesc);
        shortcutRow.Children.Add(shortcutLeft);

        var shortcutBtnPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var btnShortcutInstall = new Button { Content = "接管官方快捷方式" };
        var btnShortcutUninstall = new Button { Content = "恢复原版" };
        shortcutBtnPanel.Children.Add(btnShortcutInstall);
        shortcutBtnPanel.Children.Add(btnShortcutUninstall);
        shortcutRow.Children.Add(shortcutBtnPanel);

        void RefreshShortcutStatus()
        {
            var (installed, count, summary) = ReadShortcutBackupStatus();
            if (installed)
            {
                shortcutDesc.Text = $"已接管 {count} 个快捷方式（{summary}）。";
                btnShortcutInstall.Content = "重新扫描接管";
                btnShortcutUninstall.Visibility = Visibility.Visible;
            }
            else
            {
                shortcutDesc.Text = "用原有图标启动插件，可随时恢复。";
                btnShortcutInstall.Content = "一键接管官方图标";
                btnShortcutUninstall.Visibility = Visibility.Collapsed;
            }
        }
        RefreshShortcutStatus();

        async Task RunShortcutManagerAsync(string mode)
        {
            string scriptPath = Path.Combine(ModConfig.ModRootDir, "ShortcutManager.ps1");
            if (!File.Exists(scriptPath))
            {
                await UpdateUiHelper.ShowSimpleDialogAsync(page.XamlRoot, "缺少脚本", "未找到 ShortcutManager.ps1，请确认插件目录完整。");
                return;
            }

            btnShortcutInstall.IsEnabled = false;
            btnShortcutUninstall.IsEnabled = false;
            try
            {
                string exePath = Environment.ProcessPath ?? string.Empty;
                var result = await Task.Run(() => RunPowerShellSilent(scriptPath, $"-Mode {mode} -Quiet -ExePath \"{exePath}\""));
                RefreshShortcutStatus();
                if (!result.Ok)
                {
                    await UpdateUiHelper.ShowSimpleDialogAsync(page.XamlRoot, "快捷方式操作提示",
                        string.IsNullOrWhiteSpace(result.Output) ? "操作未完全成功，请查看插件目录或手动运行 Install.cmd。" : result.Output);
                }
                else if (!string.IsNullOrWhiteSpace(result.Output))
                {
                    shortcutDesc.Text = result.Output.Trim();
                }
            }
            finally
            {
                btnShortcutInstall.IsEnabled = true;
                btnShortcutUninstall.IsEnabled = true;
            }
        }

        btnShortcutInstall.Click += async (_, _) => await RunShortcutManagerAsync("Install");
        btnShortcutUninstall.Click += async (_, _) => await RunShortcutManagerAsync("Uninstall");

        updateSection.Children.Add(MakeDivider(dividerBrush));
        updateSection.Children.Add(shortcutRow);

        // ============================================================
        // 3. Cache directory picker
        // ============================================================
        var dirSection = new StackPanel { Spacing = 8 };

        var dirInfoText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var diskUsageText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var cacheNotice = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        dirInfoText.Opacity = 0.8;
        diskUsageText.Opacity = 0.72;

        int dirGeneration = 0;
        async void RefreshDirLabels()
        {
            int generation = ++dirGeneration;
            string tempDir = Environment.GetEnvironmentVariable("TEMP") ?? "";
            string imgDir = CachePathPatches.GetCurrentImgCacheRoot();
            dirInfoText.Text = string.IsNullOrEmpty(cfg.CacheDirectory)
                ? $"默认目录：{imgDir}" : $"设置目录：{cfg.CacheDirectory}";
            if (cacheNotice.Visibility == Visibility.Collapsed &&
                PatchHealthTracker.GetSnapshot().Any(item => item.Id == "cache_path" && !item.Ok))
            {
                cacheNotice.Text = "缓存目录上次应用失败，请检查写入权限后重新选择目录。";
                cacheNotice.Visibility = Visibility.Visible;
            }
            diskUsageText.Text = "正在统计缓存…";
            RefreshHeaderSummary();
            try
            {
                var (disk, images) = await Task.Run(() => (DiskUsage.Measure(tempDir), DiskUsage.Size(imgDir, "*", true)));
                if (generation != dirGeneration) return;
                diskUsageText.Text = $"播放盘可用：{CachePathPatches.FormatBytes(disk.FreeBytes)}  |  播放缓存：{CachePathPatches.FormatBytes(disk.PlaybackBytes)}  |  海报缓存：{CachePathPatches.FormatBytes(images)}{disk.Warning}";
            }
            catch (Exception ex) { ModLog.Error("Cache statistics failed", ex); }
        }

        var btnChoose = new Button { Content = "选择文件夹" };
        var btnReset = new Button { Content = "恢复默认" };
        async Task ChangeCacheDirectory(string directory)
        {
            ++dirGeneration;
            btnChoose.IsEnabled = btnReset.IsEnabled = false;
            cacheNotice.Text = "正在检查缓存目录并刷新海报索引…";
            cacheNotice.Visibility = Visibility.Visible;
            try
            {
                var error = await CachePathPatches.ChangeDirectoryAsync(directory, SaveSettings);
                cacheNotice.Text = error ?? "";
                cacheNotice.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
                RefreshDirLabels();
            }
            finally { btnChoose.IsEnabled = btnReset.IsEnabled = true; }
        }
        btnChoose.Click += async (_, _) =>
        {
            nint hwnd = App.MainWindow != null ? WindowNative.GetWindowHandle(App.MainWindow) : IntPtr.Zero;
            var picked = FolderDialogHelper.PickFolder(hwnd, "选择 BaoMiHua+ 缓存目录", cfg.CacheDirectory);
            if (!string.IsNullOrEmpty(picked)) await ChangeCacheDirectory(picked);
        };

        btnReset.Click += async (_, _) => await ChangeCacheDirectory(string.Empty);

        var btnOpen = new Button { Content = "打开目录" };
        btnOpen.Click += (_, _) =>
        {
            try
            {
                string target = string.IsNullOrEmpty(cfg.CacheDirectory)
                    ? CachePathPatches.GetCurrentImgCacheRoot()
                    : cfg.CacheDirectory;
                Directory.CreateDirectory(target);
                Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
            }
            catch (Exception ex) { ModLog.Error("Open cache dir failed", ex); }
        };

        var btnClean = new Button { Content = "清理残留临时缓存" };
        btnClean.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(cfg.CacheDirectory))
            {
                diskUsageText.Text = "仅清理自选目录中超过 24 小时且未被使用的播放缓存。系统临时目录保持不变。";
                return;
            }
            btnClean.IsEnabled = false;
            await Task.Run(ModConfig.CleanupOrphanPlaybackTemp);
            btnClean.IsEnabled = true;
            RefreshDirLabels();
        };

        var btnScrubPosters = new Button { Content = "清理损坏海报" };
        btnScrubPosters.Click += async (_, _) =>
        {
            btnScrubPosters.IsEnabled = false;
            int n = await PosterWallPatches.ScrubCorruptCacheFilesAsync(CachePathPatches.GetCurrentImgCacheRoot());
            btnScrubPosters.IsEnabled = true;
            RefreshDirLabels();
            btnScrubPosters.Content = n > 0 ? $"已清理 {n} 张损坏海报" : "未发现可清理的海报";
        };

        var btnRetryPosters = new Button { Content = FormatRetryPosterBtn(PosterWallPatches.PendingFailedCount) };

        dirSection.Children.Add(dirInfoText);
        dirSection.Children.Add(cacheNotice);
        dirSection.Children.Add(diskUsageText);
        dirSection.Children.Add(Actions(btnChoose, btnOpen, btnReset));
        dirSection.Children.Add(Actions(btnClean, btnScrubPosters));

        // ============================================================
        // 4. Playback Pre-Buffer Policy
        // ============================================================
        var bufSection = new StackPanel { Spacing = 14 };
        var presetBox = new ComboBox { MinWidth = 132, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(presetBox, "播放策略");
        var editBuffer = new Button { Content = "调整参数" };
        foreach (string label in BufferPolicy.Names) presetBox.Items.Add(label);
        presetBox.SelectedIndex = (int)cfg.PlaybackPreset;
        var maxBufLabel = new TextBlock { FontSize = 14, FontWeight = FontWeights.Medium };
        var maxBufSlider = new Slider
        {
            Minimum = 30, Maximum = 1800, StepFrequency = 30, MaxWidth = 440,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(maxBufSlider, "最大提前缓冲秒数");
        var threshRow = new Grid { ColumnSpacing = 8 };
        var minBox = new NumberBox
        {
            Header = "暂停阈值（秒）", Minimum = 1, Maximum = 30,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var resumeBox = new NumberBox
        {
            Header = "恢复阈值（秒）", Minimum = 1, Maximum = 60,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        bool updatingPolicy = false;
        void RefreshPolicy()
        {
            updatingPolicy = true;
            var policy = cfg.Buffer;
            minBox.Value = policy.Min;
            resumeBox.Value = policy.Resume;
            maxBufSlider.Value = policy.Max;
            maxBufLabel.Text = FormatMaxBufLabel(policy.Max);
            editBuffer.Visibility =
                cfg.PlaybackPreset == BufferPreset.Custom ? Visibility.Visible : Visibility.Collapsed;
            updatingPolicy = false;
            RefreshHeaderSummary();
        }
        void UpdateCustom(Action change)
        {
            if (updatingPolicy || cfg.PlaybackPreset != BufferPreset.Custom) return;
            var previous = cfg.Buffer;
            change();
            if (cfg.Buffer != previous) SaveSettings();
            RefreshPolicy();
        }
        RefreshPolicy();
        presetBox.SelectionChanged += (_, _) =>
        {
            if (presetBox.SelectedIndex < 0 || presetBox.SelectedIndex == (int)cfg.PlaybackPreset) return;
            cfg.PlaybackPreset = (BufferPreset)presetBox.SelectedIndex;
            SaveSettings();
            RefreshPolicy();
        };
        minBox.ValueChanged += (_, args) =>
        {
            if (double.IsFinite(args.NewValue)) UpdateCustom(() => cfg.MinBufferSeconds = (int)Math.Round(args.NewValue));
        };
        resumeBox.ValueChanged += (_, args) =>
        {
            if (double.IsFinite(args.NewValue)) UpdateCustom(() => cfg.ResumeBufferSeconds = (int)Math.Round(args.NewValue));
        };
        maxBufSlider.ValueChanged += (_, args) =>
            UpdateCustom(() => cfg.MaxBufferSeconds = (int)Math.Round(args.NewValue));

        threshRow.ColumnDefinitions.Add(new ColumnDefinition());
        threshRow.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(resumeBox, 1);
        threshRow.Children.Add(minBox);
        threshRow.Children.Add(resumeBox);
        var custom = new StackPanel { Spacing = 8, Width = 260 };
        custom.Children.Add(maxBufLabel);
        custom.Children.Add(maxBufSlider);
        custom.Children.Add(threshRow);
        editBuffer.Flyout = new Flyout { Content = custom };
        var strategy = new StackPanel { Spacing = 6 };
        strategy.Children.Add(new TextBlock { Text = "播放策略", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        choices.Children.Add(presetBox);
        choices.Children.Add(editBuffer);
        strategy.Children.Add(choices);
        strategy.Children.Add(new TextBlock
        {
            Text = "下次创建播放内核时生效。", FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap
        });
        bufSection.Children.Add(strategy);
        bufSection.Children.Add(MakeDivider(dividerBrush));

        // ============================================================
        // 5. Feature Toggles
        // ============================================================
        var skipOptions = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(16, 0, 0, 0),
            Visibility = cfg.SmartSkip.Enabled ? Visibility.Visible : Visibility.Collapsed
        };
        var historyRow = new StackPanel
        {
            Spacing = 4, Margin = skipOptions.Margin,
            Visibility = cfg.SmartSkip.Enabled || cfg.SmartSkip.HasHistory ? Visibility.Visible : Visibility.Collapsed
        };
        var skipSection = new StackPanel { Spacing = 12 };
        skipSection.Children.Add(MakeToggleRow(
            "智能跳过片头片尾",
            "在播放页点「片头片尾」添加标记。",
            cfg.SmartSkip.Enabled, v =>
            {
                cfg.SmartSkip.Enabled = v;
                skipOptions.Visibility = v ? Visibility.Visible : Visibility.Collapsed;
                historyRow.Visibility = v || cfg.SmartSkip.HasHistory ? Visibility.Visible : Visibility.Collapsed;
                SaveSettings();
            }));
        skipOptions.Children.Add(MakeToggleRow(
            "剧集自动跳过",
            "倒计时 3 秒后跳过，可取消或撤销。",
            cfg.SmartSkip.AutoSeries, v => { cfg.SmartSkip.AutoSeries = v; SaveSettings(); }));
        skipOptions.Children.Add(MakeToggleRow(
            "电影片头提示",
            "电影默认只提示片尾，需手动跳过。",
            cfg.SmartSkip.MovieIntro, v => { cfg.SmartSkip.MovieIntro = v; SaveSettings(); }));
        skipOptions.Children.Add(MakeToggleRow(
            "从剧集手动快进中学习",
            "同季至少 3 集快进相似时段后给出建议。关闭后仍保留本机记录。",
            cfg.SmartSkip.LearnSeries, v => { cfg.SmartSkip.LearnSeries = v; SaveSettings(); }));
        skipSection.Children.Add(skipOptions);
        // Users can remove local observations even with the master switch off.
        var historyStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var confirmPanel = new StackPanel { Spacing = 8, MaxWidth = 280 };
        confirmPanel.Children.Add(new TextBlock
        {
            Text = "清空所有剧集的学习记录？已保存的片头片尾标记会保留。",
            TextWrapping = TextWrapping.Wrap
        });
        var confirmButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var cancelClear = new Button { Content = "取消" };
        var confirmClear = new Button { Content = "确认清空" };
        confirmButtons.Children.Add(cancelClear);
        confirmButtons.Children.Add(confirmClear);
        confirmPanel.Children.Add(confirmButtons);
        var clearFlyout = new Flyout { Content = confirmPanel };
        cancelClear.Click += (_, _) => clearFlyout.Hide();
        confirmClear.Click += (_, _) =>
        {
            clearFlyout.Hide();
            bool cleared = cfg.TryClearSkipHistory();
            historyStatus.Text = cleared ? "已清空学习记录，已保存的标记保持不变。" : "清空失败，学习记录已保留。请检查配置文件是否可写后重试。";
            historyStatus.Visibility = Visibility.Visible;
            RefreshConfigWarning();
        };
        historyRow.Children.Add(new Button { Content = "清空全部学习记录", Flyout = clearFlyout });
        historyRow.Children.Add(historyStatus);
        skipSection.Children.Add(historyRow);

        bufSection.Children.Add(MakeToggleRow(
            "极速快进响应",
            "单次跳转立即响应，连续操作合并处理。",
            cfg.FastSeekMode, v => { cfg.FastSeekMode = v; SaveSettings(); }));

        var poolBox = new ComboBox { Header = "百度网盘多连接流池", MinWidth = 185 };
        foreach (string label in BufferPolicy.PoolNames) poolBox.Items.Add(label);
        poolBox.SelectedIndex = (int)cfg.Pool;
        poolBox.SelectionChanged += (_, _) =>
        {
            if (poolBox.SelectedIndex < 0 || poolBox.SelectedIndex == (int)cfg.Pool) return;
            cfg.BaiduStreamPoolMode = (PoolMode)poolBox.SelectedIndex;
            SaveSettings();
            RefreshHeaderSummary();
        };
        var cloudSection = new StackPanel { Spacing = 8 };
        cloudSection.Children.Add(poolBox);
        cloudSection.Children.Add(new TextBlock
        {
            Text = "智能模式仅加速原画直链。持续开启可能触发限流。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap
        });
        cloudSection.Children.Add(MakeToggleRow(
            "合并百度网盘字幕请求（实验性）",
            "同一次起播只查询一次字幕，失败时可重试。",
            cfg.MergeBaiduSubtitleRequests, v => { cfg.MergeBaiduSubtitleRequests = v; SaveSettings(); }));

        bufSection.Children.Add(MakeToggleRow(
            "进度条显示多段缓存",
            "浅灰线标出已观测到的缓冲片段。",
            cfg.ShowBufferBarOnSeekBar,
            v => { cfg.ShowBufferBarOnSeekBar = v; SaveSettings(); }));

        bufSection.Children.Add(MakeToggleRow(
            "播放时显示诊断信息",
            "按 F9 可随时显示或隐藏。",
            cfg.AutoShowStatsHud,
            v => { cfg.AutoShowStatsHud = v; SaveSettings(); }));

        var posterDescTb = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        posterDescTb.Opacity = 0.78;

        void RefreshPosterStatsLabel()
        {
            var (pHits, pDl, pPending, _, pRec, pDel) = PosterWallPatches.GetDetailedStats();
            string breakdown = PosterWallPatches.GetFailureBreakdownText();
            posterDescTb.Text = pPending == 0 ? "按 Ctrl+Shift+R 重试失败的下载。" : $"待重试 {pPending} 张  {breakdown}";
            ToolTipService.SetToolTip(posterDescTb, $"命中 {pHits} · 下载 {pDl} · 恢复 {pRec} · 已清理 {pDel}");
            btnRetryPosters.Content = FormatRetryPosterBtn(pPending);
        }
        RefreshPosterStatsLabel();

        btnRetryPosters.Click += async (_, _) =>
        {
            if (PosterWallPatches.PendingFailedCount == 0)
            {
                btnRetryPosters.Content = "当前无失败海报";
                return;
            }
            btnRetryPosters.IsEnabled = false;
            var (tot, ok, rem) = await PosterWallPatches.RetryAllFailedAsync((done, total, recovered) =>
            {
                page.DispatcherQueue?.TryEnqueue(() =>
                {
                    btnRetryPosters.Content = $"重试中 {done}/{total} (成功 {recovered})";
                });
            });
            btnRetryPosters.IsEnabled = true;
            RefreshPosterStatsLabel();
            btnRetryPosters.Content = rem == 0 ? $"已全部恢复 ({ok} 张)" : $"恢复 {ok}/{tot}，剩余 {rem}";
        };

        var posterRow = new Grid { ColumnSpacing = 16 };
        posterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        posterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var posterLeft = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        posterLeft.Children.Add(new TextBlock
        {
            Text = "修复空白海报",
            FontSize = 14,
            FontWeight = FontWeights.Medium
        });
        posterLeft.Children.Add(posterDescTb);
        Grid.SetColumn(posterLeft, 0);
        var posterToggle = new ToggleSwitch
        {
            IsOn = cfg.FixPosterWall,
            OnContent = "开",
            OffContent = "关",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(posterToggle, "修复空白海报");
        posterToggle.Toggled += (_, _) =>
        {
            if (cfg.FixPosterWall == posterToggle.IsOn) return;
            cfg.FixPosterWall = posterToggle.IsOn;
            SaveSettings();
        };
        Grid.SetColumn(posterToggle, 1);
        posterRow.Children.Add(posterLeft);
        posterRow.Children.Add(posterToggle);
        var posterSection = new StackPanel { Spacing = 12 };
        posterSection.Children.Add(PosterWallPanel.Create(SaveSettings));
        posterSection.Children.Add(MakeDivider(dividerBrush));
        posterSection.Children.Add(posterRow);
        posterSection.Children.Add(btnRetryPosters);

        var actorSection = new StackPanel { Spacing = 10 };
        actorSection.Children.Add(MakeToggleRow(
            "显示演员关联作品",
            "在详情页点演员或导演头像查看作品。",
            cfg.EnableActorFilmography,
            v => { cfg.EnableActorFilmography = v; SaveSettings(); }));

        var idxStatus = new TextBlock
        {
            Text = "正在读取本地演员索引…",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        idxStatus.Opacity = 0.78;
        bool scanStarted = false;
        async void LoadStats(object sender, RoutedEventArgs e)
        {
            idxStatus.Loaded -= LoadStats;
            try
            {
                var (total, crew) = await Task.Run(ActorIndexService.GetIndexStats);
                if (!scanStarted) idxStatus.Text = $"含演职员信息的作品 {crew} / {total} 部";
            }
            catch (Exception ex)
            {
                if (!scanStarted) idxStatus.Text = "暂时无法读取本地演员索引。";
                ModLog.Warn($"Index statistics unavailable ({ex.GetType().Name})");
            }
        }
        idxStatus.Loaded += LoadStats;

        var idxScanBtn = new Button { Content = "扫描媒体库建立演员索引" };
        CancellationTokenSource? scanCancellation = null;
        idxScanBtn.Click += async (_, _) =>
        {
            scanStarted = true;
            if (scanCancellation != null)
            {
                scanCancellation.Cancel();
                idxScanBtn.IsEnabled = false;
                return;
            }
            using var cancellation = new CancellationTokenSource();
            scanCancellation = cancellation;
            idxScanBtn.Content = "取消扫描";
            try
            {
                await ActorIndexService.ScanLibraryAsync(msg =>
                    page.DispatcherQueue?.TryEnqueue(() => idxStatus.Text = msg), cancellation.Token);
            }
            finally
            {
                scanCancellation = null;
                idxScanBtn.Content = "扫描媒体库建立演员索引";
                idxScanBtn.IsEnabled = true;
            }
        };

        var tmdbKeyBox = new PasswordBox
        {
            Header = "TMDB 凭据（可选）", PlaceholderText = "v3 Key 或 v4 Token",
            Password = cfg.TmdbApiKey ?? "",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var tmdbSaveBtn = new Button { Content = "保存凭据" };
        tmdbKeyBox.PasswordChanged += (_, _) => tmdbSaveBtn.Content = "保存凭据";
        tmdbSaveBtn.Click += (_, _) =>
        {
            var credential = tmdbKeyBox.Password.Trim();
            if (OnlineSearch.CredentialError(credential, allowEmpty: true) != null)
            {
                tmdbSaveBtn.Content = "凭据格式有误，未保存";
                return;
            }
            var previous = cfg.TmdbApiKey ?? "";
            cfg.TmdbApiKey = credential;
            if (!SaveSettings())
            {
                cfg.TmdbApiKey = previous;
                tmdbSaveBtn.Content = "保存失败，重试";
                return;
            }
            tmdbSaveBtn.Content = string.IsNullOrEmpty(cfg.TmdbApiKey) ? "已清空" : "已保存";
        };

        actorSection.Children.Add(idxStatus);
        actorSection.Children.Add(idxScanBtn);
        actorSection.Children.Add(ActionField(tmdbKeyBox, tmdbSaveBtn));
        actorSection.Children.Add(new TextBlock
        {
            Text = "凭据保存在本机 config.json 中，请勿分享此文件。保存后可到「全局搜索」测试连接。",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78
        });

        // ============================================================
        // 7. Footer (paths & open mod dir)
        // ============================================================
        var footerRow = new Grid { ColumnSpacing = 12 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var footerText = new TextBlock
        {
            Text = "配置文件与运行日志",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        footerText.Opacity = 0.78;
        Grid.SetColumn(footerText, 0);
        footerRow.Children.Add(footerText);

        var openModDirBtn = new HyperlinkButton
        {
            Content = "打开插件目录",
            FontSize = 12,
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        openModDirBtn.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", ModConfig.ModRootDir) { UseShellExecute = true }); }
            catch { }
        };
        Grid.SetColumn(openModDirBtn, 1);
        footerRow.Children.Add(openModDirBtn);
        updateSection.Children.Add(footerRow);

        body.Children.Add(MakeDivider(dividerBrush));
        body.Children.Add(SettingsNavigation.Create(dividerBrush,
            new("播放与缓冲", "\uE768", bufSection),
            new("片头片尾", "\uE893", skipSection),
            new("海报墙", "\uEB9F", posterSection),
            new("全局搜索", "\uE721", SearchSettingsPanel.Create(page)),
            new("演员作品", "\uE716", actorSection),
            new("百度网盘", "\uE753", cloudSection),
            new("缓存与清理", "\uE8B7", dirSection, RefreshDirLabels),
            new("更新与启动", "\uE895", updateSection)));

        expander.Content = body;
        container.Children.Add(expander);

        // Live sync with UpdateService events
        var weakPage = new WeakReference<SettingsPage>(page);
        void OnUpdateStateChanged(UpdateCheckSnapshot snap)
        {
            if (!weakPage.TryGetTarget(out var target))
            {
                UpdateService.StateChanged -= OnUpdateStateChanged;
                return;
            }
            target.DispatcherQueue?.TryEnqueue(() =>
            {
                try { RefreshUpdateUi(snap); } catch { }
            });
        }
        UpdateService.StateChanged += OnUpdateStateChanged;

        void OnPosterStatsChanged()
        {
            if (!weakPage.TryGetTarget(out var target))
            {
                PosterWallPatches.StatsChanged -= OnPosterStatsChanged;
                return;
            }
            target.DispatcherQueue?.TryEnqueue(() =>
            {
                try { RefreshPosterStatsLabel(); } catch { }
            });
        }
        PosterWallPatches.StatsChanged += OnPosterStatsChanged;

        page.Unloaded += (_, _) =>
        {
            ++dirGeneration;
            UpdateService.StateChanged -= OnUpdateStateChanged;
            PosterWallPatches.StatsChanged -= OnPosterStatsChanged;
        };

        RefreshUpdateUi(UpdateService.CurrentSnapshot);
        return container;
    }

    private static string FormatRetryPosterBtn(int pendingFailed)
        => pendingFailed > 0 ? $"重试失败海报 ({pendingFailed})" : "重试失败海报";

    private static (bool Installed, int Count, string Summary) ReadShortcutBackupStatus()
    {
        try
        {
            string path = Path.Combine(ModConfig.ModRootDir, "shortcut_backup.json");
            if (!File.Exists(path)) return (false, 0, string.Empty);

            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                var locs = new List<string>();
                int count = 0;
                foreach (var it in items.EnumerateArray())
                {
                    string lnkPath = it.TryGetProperty("path", out var p) ? (p.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrEmpty(lnkPath) && File.Exists(lnkPath))
                    {
                        count++;
                        string tag = it.TryGetProperty("location", out var l) ? (l.GetString() ?? string.Empty) : string.Empty;
                        if (!string.IsNullOrEmpty(tag) && !locs.Contains(tag)) locs.Add(tag);
                    }
                }
                if (count > 0) return (true, count, locs.Count > 0 ? string.Join(" / ", locs) : "官方入口");
            }
        }
        catch { }
        return (false, 0, string.Empty);
    }

    private static (bool Ok, string Output) RunPowerShellSilent(string scriptPath, string args)
    {
        try
        {
            string psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";

            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" {args}",
                WorkingDirectory = ModConfig.ModRootDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 PowerShell。");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(20000);
            string merged = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            return (proc.ExitCode == 0, merged.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string FormatMaxBufLabel(int sec)
        => $"最大提前缓冲时长：{sec} 秒（{sec / 60.0:F1} 分钟）";

    private static Grid ActionField(FrameworkElement field, Button action)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(action, 1);
        action.VerticalAlignment = VerticalAlignment.Bottom;
        row.Children.Add(field);
        row.Children.Add(action);
        return row;
    }

    private static StackPanel Actions(params Button[] buttons)
    {
        var row = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal };
        foreach (var button in buttons) row.Children.Add(button);
        row.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width)
                row.Orientation = e.NewSize.Width < 360 ? Orientation.Vertical : Orientation.Horizontal;
        };
        return row;
    }

    private static Border MakeDivider(Brush brush) => new()
    {
        Height = 1,
        Background = brush
    };

    private static Grid MakeToggleRow(string title, string desc, bool initial, Action<bool> onChanged)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontSize = 14, FontWeight = FontWeights.Medium });
        var descTb = new TextBlock { Text = desc, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        descTb.Opacity = 0.78;
        left.Children.Add(descTb);
        Grid.SetColumn(left, 0);

        var toggle = new ToggleSwitch
        {
            IsOn = initial,
            OnContent = "开",
            OffContent = "关",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, title);
        bool lastValue = initial;
        toggle.Toggled += (_, _) =>
        {
            if (lastValue == toggle.IsOn) return;
            lastValue = toggle.IsOn;
            onChanged(lastValue);
        };
        Grid.SetColumn(toggle, 1);

        grid.Children.Add(left);
        grid.Children.Add(toggle);
        return grid;
    }
}
