using System.Diagnostics;
using System.Reflection;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using WinRT.Interop;

namespace BaoMiHuaPlus.Patches;

public static class SettingsUiPatches
{
    private static readonly FieldInfo? F_ScrollViewer = AccessTools.Field(typeof(SettingsPage), "Mm");
    private static readonly FieldInfo? F_AboutExpander = AccessTools.Field(typeof(SettingsPage), "Mr");
    private static readonly FieldInfo? F_HwAccelSwitch = AccessTools.Field(typeof(SettingsPage), "MT");

    public static void Install(Harmony harmony)
    {
        var ctor = AccessTools.Constructor(typeof(SettingsPage), Type.EmptyTypes);
        if (ctor == null)
        {
            ModLog.Warn("SettingsUiPatches: SettingsPage..ctor not found");
            return;
        }
        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(SettingsUiPatches), nameof(PostfixSettingsPageCtor)));
        ModLog.Info("SettingsUiPatches: hooked SettingsPage..ctor");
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

                // Prevent duplicate injection
                if (host.Children.OfType<FrameworkElement>().Any(e => e.Name == "BaoMiHuaPlusSettingsPanel"))
                {
                    injected = true;
                    return;
                }

                var panel = BuildModSettingsPanel(__instance);
                host.Children.Add(panel);
                injected = true;
                ModLog.Info($"SettingsUiPatches: injected BaoMiHua+ settings panel into {host.GetType().Name} (name='{host.Name}', children={host.Children.Count}, margin={host.Margin})");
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

        // 1. Walk UP from a known visible settings control (MT=硬件加速 / Mr=建议反馈) to find the top-level vertical StackPanel inside Mm
        DependencyObject? anchor = (F_AboutExpander?.GetValue(page) as DependencyObject)
                                ?? (F_HwAccelSwitch?.GetValue(page) as DependencyObject);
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
            if (topVerticalSp != null)
            {
                return topVerticalSp;
            }
        }

        // 2. Fallback: direct Mm.Content inspection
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

    private static UIElement BuildModSettingsPanel(SettingsPage page)
    {
        var cfg = ModConfig.Current;

        var container = new StackPanel
        {
            Name = "BaoMiHuaPlusSettingsPanel",
            Spacing = 12,
            Margin = new Thickness(0, 24, 0, 32)
        };

        // Section header
        container.Children.Add(new TextBlock
        {
            Text = "BaoMiHua+ 增强设置",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });

        // Main card
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)),
            Background = new SolidColorBrush(Color.FromArgb(18, 128, 128, 128)),
            Padding = new Thickness(18, 16, 18, 16)
        };

        var cardStack = new StackPanel { Spacing = 16 };
        card.Child = cardStack;
        container.Children.Add(card);

        // === 1. Cache directory picker ===
        var dirSection = new StackPanel { Spacing = 8 };
        dirSection.Children.Add(new TextBlock
        {
            Text = "缓存存储目录（播放临时缓存 + 海报图片缓存）",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold
        });

        var dirInfoText = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap
        };
        var diskUsageText = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap
        };

        void RefreshDirLabels()
        {
            bool isDefault = string.IsNullOrEmpty(cfg.CacheDirectory);
            string tempDir = ModConfig.GetEffectivePlaybackTempDir() ?? (Environment.GetEnvironmentVariable("TEMP") ?? "");
            string imgDir = CachePathPatches.GetCurrentImgCacheRoot();
            long freeBytes = CachePathPatches.GetFreeSpaceBytes(imgDir);
            long ffBytes = CachePathPatches.GetDirectorySizeBytes(tempDir, "ffcache*");
            long imgBytes = CachePathPatches.GetDirectorySizeBytes(imgDir);

            dirInfoText.Text = isDefault
                ? $"当前目录：默认（C 盘系统目录：{imgDir}）"
                : $"当前目录：{cfg.CacheDirectory}";
            diskUsageText.Text = $"目标磁盘可用空间：{CachePathPatches.FormatBytes(freeBytes)}  |  播放缓存：{CachePathPatches.FormatBytes(ffBytes)}  |  海报缓存：{CachePathPatches.FormatBytes(imgBytes)}"
                               + (freeBytes >= 0 && freeBytes < 500L * 1024 * 1024 ? "  ⚠ 空间偏紧，建议改到其他磁盘" : "");
        }
        RefreshDirLabels();

        var dirButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        var btnChoose = new Button { Content = "选择文件夹..." };
        btnChoose.Click += (_, _) =>
        {
            nint hwnd = App.MainWindow != null ? WindowNative.GetWindowHandle(App.MainWindow) : IntPtr.Zero;
            var picked = FolderDialogHelper.PickFolder(hwnd, "选择 BaoMiHua+ 缓存目录", cfg.CacheDirectory);
            if (!string.IsNullOrEmpty(picked))
            {
                cfg.CacheDirectory = picked;
                cfg.Save();
                CachePathPatches.ApplyAllCachePaths(rescanImgCache: true);
                RefreshDirLabels();
            }
        };

        var btnReset = new Button { Content = "恢复默认 (C 盘)" };
        btnReset.Click += (_, _) =>
        {
            cfg.CacheDirectory = string.Empty;
            cfg.Save();
            CachePathPatches.ApplyAllCachePaths(rescanImgCache: true);
            RefreshDirLabels();
        };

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
        btnClean.Click += (_, _) =>
        {
            ModConfig.CleanupOrphanPlaybackTemp();
            RefreshDirLabels();
        };

        var btnScrubPosters = new Button { Content = "清理损坏海报" };
        btnScrubPosters.Click += (_, _) =>
        {
            int n = PosterWallPatches.ScrubCorruptCacheFiles(CachePathPatches.GetCurrentImgCacheRoot());
            RefreshDirLabels();
            btnScrubPosters.Content = n > 0 ? $"已清理 {n} 张损坏海报" : "海报缓存均正常";
        };

        dirButtons.Children.Add(btnChoose);
        dirButtons.Children.Add(btnReset);
        dirButtons.Children.Add(btnOpen);
        dirButtons.Children.Add(btnClean);
        dirButtons.Children.Add(btnScrubPosters);

        dirSection.Children.Add(dirInfoText);
        dirSection.Children.Add(diskUsageText);
        dirSection.Children.Add(dirButtons);
        cardStack.Children.Add(dirSection);

        cardStack.Children.Add(MakeDivider());

        // === 2. Max pre-buffer duration slider ===
        var bufSection = new StackPanel { Spacing = 6 };
        var maxBufLabel = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Text = FormatMaxBufLabel(cfg.MaxBufferSeconds)
        };
        var maxBufSlider = new Slider
        {
            Minimum = 60,
            Maximum = 1200,
            StepFrequency = 30,
            Value = cfg.MaxBufferSeconds,
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        maxBufSlider.ValueChanged += (_, args) =>
        {
            int val = (int)Math.Round(args.NewValue);
            cfg.MaxBufferSeconds = val;
            cfg.Save();
            maxBufLabel.Text = FormatMaxBufLabel(val);
        };

        // Min & Resume thresholds
        var threshRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        var minBox = new NumberBox
        {
            Header = "缓冲不足暂停阈值（秒）",
            Value = cfg.MinBufferSeconds,
            Minimum = 1,
            Maximum = 30,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 175
        };
        var resumeBox = new NumberBox
        {
            Header = "重新缓冲恢复阈值（秒）",
            Value = cfg.ResumeBufferSeconds,
            Minimum = 2,
            Maximum = 60,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 175
        };
        minBox.ValueChanged += (_, args) =>
        {
            if (double.IsNaN(args.NewValue)) return;
            cfg.MinBufferSeconds = (int)Math.Round(args.NewValue);
            if (cfg.ResumeBufferSeconds < cfg.MinBufferSeconds)
            {
                cfg.ResumeBufferSeconds = cfg.MinBufferSeconds;
                resumeBox.Value = cfg.ResumeBufferSeconds;
            }
            cfg.Save();
        };
        resumeBox.ValueChanged += (_, args) =>
        {
            if (double.IsNaN(args.NewValue)) return;
            cfg.ResumeBufferSeconds = Math.Max(cfg.MinBufferSeconds, (int)Math.Round(args.NewValue));
            cfg.Save();
        };
        threshRow.Children.Add(minBox);
        threshRow.Children.Add(resumeBox);

        bufSection.Children.Add(maxBufLabel);
        bufSection.Children.Add(maxBufSlider);
        bufSection.Children.Add(threshRow);
        bufSection.Children.Add(new TextBlock
        {
            Text = "说明：官方默认最多提前缓存 120 秒。修改后对下次打开的视频生效（原盘建议设 300~600 秒，并选空间充足的磁盘）。",
            FontSize = 12,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap
        });
        cardStack.Children.Add(bufSection);

        cardStack.Children.Add(MakeDivider());

        // === 3. Feature toggles ===
        cardStack.Children.Add(MakeToggleRow(
            "百度网盘多线程流池加速（stream_pool）",
            "为百度网盘原画直链开启播放内核的多连接流池（官方仅对 115 网盘开启）。若遇限流断流可随时关闭。",
            cfg.EnableBaiduStreamPool,
            v => { cfg.EnableBaiduStreamPool = v; cfg.Save(); }));

        cardStack.Children.Add(MakeToggleRow(
            "进度条显示已缓冲进度",
            "在播放器进度条轨道上叠加浅蓝色预缓冲条，直观查看当前已提前缓存到哪一秒。",
            cfg.ShowBufferBarOnSeekBar,
            v => { cfg.ShowBufferBarOnSeekBar = v; cfg.Save(); }));

        cardStack.Children.Add(MakeToggleRow(
            "播放时默认展开内置状态监控浮层",
            "显示网速、缓冲秒数、内核磁盘缓存命中与码率。无论开关与否，播放时随时可按 F9 或 Ctrl+Shift+D 切换显示。",
            cfg.AutoShowStatsHud,
            v => { cfg.AutoShowStatsHud = v; cfg.Save(); }));

        var (pHits, pDl, pFail, pDel) = PosterWallPatches.GetStats();
        cardStack.Children.Add(MakeToggleRow(
            "海报墙修复（豆瓣全域名 Referer + 防丢队 + 损坏校验）",
            $"修复豆瓣 img1/2/3/9 缺 Referer、并发队满丢图、字典竞态与 HTML 错写缓存。本次会话：命中 {pHits} / 下载 {pDl} / 失败 {pFail} / 清理损坏 {pDel}。",
            cfg.FixPosterWall,
            v => { cfg.FixPosterWall = v; cfg.Save(); }));

        cardStack.Children.Add(MakeToggleRow(
            "详情页演员点击查看关联作品",
            "点击电影/剧集详情页中的演员或导演头像，弹出其库中关联作品与 TMDB 完整作品列表。",
            cfg.EnableActorFilmography,
            v => { cfg.EnableActorFilmography = v; cfg.Save(); }));

        // Actor index & optional TMDB API Key
        var actorSection = new StackPanel { Spacing = 8 };
        var (idxTotal, idxCrew) = ActorIndexService.GetIndexStats();
        var idxStatus = new TextBlock
        {
            Text = $"本地演员索引：已收录 {idxCrew} / {idxTotal} 部库中影片（不填 TMDB Key 也能查库内作品）",
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap
        };
        var idxScanBtn = new Button { Content = "扫描媒体库建立演员索引" };
        idxScanBtn.Click += async (_, _) =>
        {
            idxScanBtn.IsEnabled = false;
            await ActorIndexService.ScanLibraryAsync(msg =>
            {
                page.DispatcherQueue?.TryEnqueue(() => idxStatus.Text = msg);
            });
            idxScanBtn.IsEnabled = true;
        };

        var tmdbRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var tmdbKeyBox = new TextBox
        {
            PlaceholderText = "可选：TMDB API Key（v3 Key 或 v4 Token，用于展示演员全部作品）",
            Text = cfg.TmdbApiKey,
            Width = 380
        };
        var tmdbSaveBtn = new Button { Content = "保存 Key" };
        tmdbSaveBtn.Click += (_, _) =>
        {
            cfg.TmdbApiKey = tmdbKeyBox.Text?.Trim() ?? string.Empty;
            cfg.Save();
            tmdbSaveBtn.Content = string.IsNullOrEmpty(cfg.TmdbApiKey) ? "已清空" : "已保存";
        };
        tmdbRow.Children.Add(tmdbKeyBox);
        tmdbRow.Children.Add(tmdbSaveBtn);

        actorSection.Children.Add(idxStatus);
        actorSection.Children.Add(idxScanBtn);
        actorSection.Children.Add(tmdbRow);
        cardStack.Children.Add(actorSection);

        // Footer
        cardStack.Children.Add(new TextBlock
        {
            Text = $"配置文件：{ModConfig.ConfigPath}  |  日志：{ModLog.LogPath}",
            FontSize = 11,
            Opacity = 0.55,
            TextWrapping = TextWrapping.Wrap
        });

        return container;
    }

    private static string FormatMaxBufLabel(int sec)
        => $"最大提前缓冲时长：{sec} 秒（{sec / 60.0:F1} 分钟）";

    private static Border MakeDivider() => new()
    {
        Height = 1,
        Background = new SolidColorBrush(Color.FromArgb(30, 128, 128, 128))
    };

    private static Grid MakeToggleRow(string title, string desc, bool initial, Action<bool> onChanged)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.Medium });
        left.Children.Add(new TextBlock { Text = desc, FontSize = 12, Opacity = 0.72, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(left, 0);

        var toggle = new ToggleSwitch
        {
            IsOn = initial,
            OnContent = "开",
            OffContent = "关",
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.Toggled += (_, _) => onChanged(toggle.IsOn);
        Grid.SetColumn(toggle, 1);

        grid.Children.Add(left);
        grid.Children.Add(toggle);
        return grid;
    }
}
