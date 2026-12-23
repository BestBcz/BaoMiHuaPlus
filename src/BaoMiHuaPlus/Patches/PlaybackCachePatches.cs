using System.Reflection;
using System.Text.RegularExpressions;
using Filmly.Controls;
using Filmly.Playback;
using HarmonyLib;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;

namespace BaoMiHuaPlus.Patches;

public static class PlaybackCachePatches
{
    private static WeakReference<MediaPlayerKitPlayer>? _activePlayerRef;
    private static volatile bool _lastStreamPoolEnabled;
    private static volatile bool _lastStreamPoolForcedByMod;
    private static string _lastLoadedUrlHost = string.Empty;

    // Reflection caches for a.aI (player creation options)
    private static FieldInfo? _optMinBuf;     // VJ (int)
    private static FieldInfo? _optResumeBuf;  // Vj (int)
    private static FieldInfo? _optMaxBuf;     // VK (int)

    // Reflection caches for MediaPlayerKitPlayer live buffer fields
    private static readonly FieldInfo? F_StatsLock = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYh");
    private static readonly FieldInfo? F_BufferedSec = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYk");
    private static readonly FieldInfo? F_TargetSec = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYL");
    private static readonly FieldInfo? F_TotalBytes = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYl");

    // Reflection caches for PlayerElement HUD
    private static readonly FieldInfo? F_HudBorder = AccessTools.Field(typeof(PlayerElement), "acK");
    private static readonly MethodInfo? M_HudStart = AccessTools.Method(typeof(PlayerElement), "a", Type.EmptyTypes);
    private static readonly MethodInfo? M_HudStop = AccessTools.Method(typeof(PlayerElement), "B", Type.EmptyTypes);

    // Reflection cache for SeekBar Slider
    private static readonly FieldInfo? F_SeekSlider = AccessTools.Field(typeof(SeekBar), "aDP");

    private static readonly Regex PolicyRegex = new(
        @"已缓存不足\s*\d+\s*秒会暂停等待，重新缓存满\s*\d+\s*秒后继续播放，最多提前缓存\s*\d+\s*秒",
        RegexOptions.Compiled);

    public static void Install(Harmony harmony, Assembly baoMiHuaAsm)
    {
        try
        {
            var typeAI = baoMiHuaAsm.GetType("a.aI", throwOnError: false);
            var typeAi = baoMiHuaAsm.GetType("a.ai", throwOnError: false);

            if (typeAI != null && typeAi != null)
            {
                _optMinBuf = AccessTools.Field(typeAI, "VJ");
                _optResumeBuf = AccessTools.Field(typeAI, "Vj");
                _optMaxBuf = AccessTools.Field(typeAI, "VK");

                // 1. Patch a.ai.A(a.aI options) -> adjust min / resume / max buffer seconds
                var createMethod = AccessTools.Method(typeAi, "A", new[] { typeAI });
                if (createMethod != null)
                {
                    harmony.Patch(createMethod, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixCreateNativePlayer)));
                    ModLog.Info("PlaybackCachePatches: hooked a.ai.A(aI) [buffer policy]");
                }
                else
                {
                    ModLog.Warn("PlaybackCachePatches: a.ai.A(aI) not found");
                }

                // 2. Patch a.ai.A(string url, string ua, string headers, bool useStreamPool) -> Baidu stream_pool & TEMP refresh
                var loadExMethod = AccessTools.Method(typeAi, "A", new[] { typeof(string), typeof(string), typeof(string), typeof(bool) });
                if (loadExMethod != null)
                {
                    harmony.Patch(loadExMethod, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixLoadMediaEx)));
                    ModLog.Info("PlaybackCachePatches: hooked a.ai.A(url, ua, headers, streamPool)");
                }
                else
                {
                    ModLog.Warn("PlaybackCachePatches: a.ai.A(url, ua, headers, bool) not found");
                }
            }
            else
            {
                ModLog.Warn($"PlaybackCachePatches: native wrapper types missing (a.aI={typeAI != null}, a.ai={typeAi != null})");
            }

            // 3. Patch MediaPlayerKitPlayer ctor, Play(), and c() (HUD stats text)
            var playerCtor = AccessTools.Constructor(typeof(MediaPlayerKitPlayer), Type.EmptyTypes);
            if (playerCtor != null)
            {
                harmony.Patch(playerCtor, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixPlayerCtor)));
            }

            var playMethod = AccessTools.Method(typeof(MediaPlayerKitPlayer), nameof(MediaPlayerKitPlayer.Play));
            if (playMethod != null)
            {
                harmony.Patch(playMethod, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixPlayerPlay)));
            }

            var statsMethod = AccessTools.Method(typeof(MediaPlayerKitPlayer), "c", Type.EmptyTypes);
            if (statsMethod != null)
            {
                harmony.Patch(statsMethod, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixPlayerStatsText)));
                ModLog.Info("PlaybackCachePatches: hooked MediaPlayerKitPlayer.c() [stats HUD]");
            }

            // 4. Patch PlayerElement ctor -> add F9 & Ctrl+Shift+D HUD hotkeys + optional auto-show
            var peCtor = AccessTools.Constructor(typeof(PlayerElement), Type.EmptyTypes);
            if (peCtor != null)
            {
                harmony.Patch(peCtor, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixPlayerElementCtor)));
                ModLog.Info("PlaybackCachePatches: hooked PlayerElement..ctor [HUD hotkeys]");
            }

            // 5. Patch SeekBar ctor -> overlay real-time buffered progress bar
            var sbCtor = AccessTools.Constructor(typeof(SeekBar), Type.EmptyTypes);
            if (sbCtor != null)
            {
                harmony.Patch(sbCtor, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixSeekBarCtor)));
                ModLog.Info("PlaybackCachePatches: hooked SeekBar..ctor [buffer bar]");
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("PlaybackCachePatches.Install failed", ex);
        }
    }

    private static void PrefixCreateNativePlayer(object? __0)
    {
        try
        {
            ModConfig.ApplyTempRedirect();
            if (__0 == null) return;

            var cfg = ModConfig.Current;
            cfg.Sanitize();

            _optMinBuf?.SetValue(__0, cfg.MinBufferSeconds);
            _optResumeBuf?.SetValue(__0, cfg.ResumeBufferSeconds);
            _optMaxBuf?.SetValue(__0, cfg.MaxBufferSeconds);

            ModLog.Info($"Applied buffer policy to playerkit: min={cfg.MinBufferSeconds}s, resume={cfg.ResumeBufferSeconds}s, max={cfg.MaxBufferSeconds}s");
        }
        catch (Exception ex)
        {
            ModLog.Error("PrefixCreateNativePlayer failed", ex);
        }
    }

    private static void PrefixLoadMediaEx(string __0, string? __1, string? __2, ref bool __3)
    {
        try
        {
            ModConfig.ApplyTempRedirect();

            string url = __0 ?? string.Empty;
            _lastStreamPoolForcedByMod = false;
            _lastLoadedUrlHost = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : string.Empty;

            bool isHttp = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                       || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            string pathOnly = url.Split('?', '#')[0];
            bool isPlaylist = pathOnly.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                           || pathOnly.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

            bool isBaidu = (!string.IsNullOrEmpty(__1) && __1.Contains("pan.baidu.com", StringComparison.OrdinalIgnoreCase))
                        || url.Contains("baidupcs.com", StringComparison.OrdinalIgnoreCase)
                        || url.Contains("baidu.com", StringComparison.OrdinalIgnoreCase);

            if (ModConfig.Current.EnableBaiduStreamPool && !__3 && isHttp && !isPlaylist && isBaidu)
            {
                __3 = true;
                _lastStreamPoolForcedByMod = true;
                ModLog.Info($"Enabled UseHttpStreamPool for Baidu stream (host={_lastLoadedUrlHost})");
            }

            _lastStreamPoolEnabled = __3;
            ModLog.Info($"pk_player_load_ex host={_lastLoadedUrlHost} isHttp={isHttp} isPlaylist={isPlaylist} isBaidu={isBaidu} streamPool={__3} tempDir={Environment.GetEnvironmentVariable("TEMP")}");
        }
        catch (Exception ex)
        {
            ModLog.Error("PrefixLoadMediaEx failed", ex);
        }
    }

    private static void PostfixPlayerCtor(MediaPlayerKitPlayer __instance)
    {
        _activePlayerRef = new WeakReference<MediaPlayerKitPlayer>(__instance);
    }

    private static void PostfixPlayerPlay(MediaPlayerKitPlayer __instance)
    {
        _activePlayerRef = new WeakReference<MediaPlayerKitPlayer>(__instance);
    }

    private static void PostfixPlayerStatsText(MediaPlayerKitPlayer __instance, ref string __result)
    {
        try
        {
            if (string.IsNullOrEmpty(__result)) return;

            var cfg = ModConfig.Current;
            string realPolicy = $"已缓存不足 {cfg.MinBufferSeconds} 秒会暂停等待，重新缓存满 {cfg.ResumeBufferSeconds} 秒后继续播放，最多提前缓存 {cfg.MaxBufferSeconds} 秒";
            __result = PolicyRegex.Replace(__result, realPolicy);

            bool cacheOn = __instance.KernelCacheEnabled;
            long hitCount = __instance.KernelCacheHitCount;

            string tempDir = Environment.GetEnvironmentVariable("TEMP") ?? string.Empty;
            long ffcacheBytes = 0;
            try
            {
                if (Directory.Exists(tempDir))
                {
                    foreach (var f in Directory.EnumerateFiles(tempDir, "ffcache*"))
                    {
                        try { ffcacheBytes += new FileInfo(f).Length; } catch { }
                    }
                }
            }
            catch { }

            string poolStatus = _lastStreamPoolEnabled
                ? (_lastStreamPoolForcedByMod ? "开启（BaoMiHua+ 百度流池）" : "开启（原生）")
                : "关闭";

            string dirTag = string.IsNullOrEmpty(cfg.CacheDirectory) ? $"默认 C 盘 ({tempDir})" : tempDir;
            long freeBytes = CachePathPatches.GetFreeSpaceBytes(tempDir);

            __result += $"\n--- BaoMiHua+ ---"
                      + $"\n内核磁盘缓存: {(cacheOn ? "开启" : "未启用")} (命中: {hitCount} | ffcache: {CachePathPatches.FormatBytes(ffcacheBytes)})"
                      + $"\n流池加速: {poolStatus}"
                      + $"\n缓存目录: {dirTag} (剩余 {CachePathPatches.FormatBytes(freeBytes)})"
                      + $"\n[F9 / Ctrl+Shift+D 切换面板]";
        }
        catch (Exception ex)
        {
            ModLog.Error("PostfixPlayerStatsText failed", ex);
        }
    }

    private static void PostfixPlayerElementCtor(PlayerElement __instance)
    {
        try
        {
            var f9 = new KeyboardAccelerator { Key = VirtualKey.F9 };
            f9.Invoked += (_, args) =>
            {
                ToggleHud(__instance);
                args.Handled = true;
            };
            __instance.KeyboardAccelerators.Add(f9);

            var ctrlShiftD = new KeyboardAccelerator
            {
                Key = VirtualKey.D,
                Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
            };
            ctrlShiftD.Invoked += (_, args) =>
            {
                ToggleHud(__instance);
                args.Handled = true;
            };
            __instance.KeyboardAccelerators.Add(ctrlShiftD);

            __instance.Loaded += (_, _) =>
            {
                if (ModConfig.Current.AutoShowStatsHud)
                {
                    __instance.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        SetHudVisible(__instance, true);
                    });
                }
            };
        }
        catch (Exception ex)
        {
            ModLog.Error("PostfixPlayerElementCtor failed", ex);
        }
    }

    private static void ToggleHud(PlayerElement pe)
    {
        try
        {
            if (F_HudBorder?.GetValue(pe) is not Border border) return;
            bool show = border.Visibility != Visibility.Visible;
            SetHudVisible(pe, show);
        }
        catch (Exception ex)
        {
            ModLog.Error("ToggleHud failed", ex);
        }
    }

    private static void SetHudVisible(PlayerElement pe, bool show)
    {
        try
        {
            if (F_HudBorder?.GetValue(pe) is not Border border) return;
            border.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                M_HudStart?.Invoke(pe, null);
            }
            else
            {
                M_HudStop?.Invoke(pe, null);
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("SetHudVisible failed", ex);
        }
    }

    public static bool TryGetLiveBufferSnapshot(out double posSec, out double durSec, out double bufferedAheadSec, out double targetSec, out long totalBytes)
    {
        posSec = durSec = bufferedAheadSec = targetSec = 0;
        totalBytes = 0;
        if (_activePlayerRef == null || !_activePlayerRef.TryGetTarget(out var player)) return false;

        try
        {
            posSec = player.Position.TotalSeconds;
            durSec = player.NaturalDuration.TotalSeconds;

            var lockObj = F_StatsLock?.GetValue(player);
            if (lockObj != null)
            {
                lock (lockObj)
                {
                    bufferedAheadSec = F_BufferedSec?.GetValue(player) is double bk ? bk : 0;
                    targetSec = F_TargetSec?.GetValue(player) is double bl ? bl : 0;
                    totalBytes = F_TotalBytes?.GetValue(player) is long bt ? bt : 0;
                }
            }
            return durSec > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void PostfixSeekBarCtor(SeekBar __instance)
    {
        try
        {
            Border? bufferBar = null;
            FrameworkElement? trackRef = null;
            Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;

            void EnsureOverlay()
            {
                if (bufferBar != null) return;
                if (F_SeekSlider?.GetValue(__instance) is not Slider slider) return;

                // Try to locate Slider's HorizontalTrackRect in visual tree
                var trackElem = FindVisualChildByName(slider, "HorizontalTrackRect") as FrameworkElement;
                if (trackElem != null && VisualTreeHelper.GetParent(trackElem) is Grid trackGrid)
                {
                    bufferBar = new Border
                    {
                        Name = "BaoMiHuaPlusBufferBar",
                        IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = trackElem.VerticalAlignment,
                        Height = trackElem.ActualHeight > 0 ? trackElem.ActualHeight : 4.0,
                        Width = 0,
                        CornerRadius = new CornerRadius(2),
                        Background = new SolidColorBrush(Color.FromArgb(140, 120, 205, 255)),
                        Visibility = Visibility.Collapsed
                    };
                    Grid.SetRow(bufferBar, Grid.GetRow(trackElem));
                    Grid.SetColumn(bufferBar, Grid.GetColumn(trackElem));
                    Grid.SetRowSpan(bufferBar, Grid.GetRowSpan(trackElem));
                    Grid.SetColumnSpan(bufferBar, Grid.GetColumnSpan(trackElem));

                    int idx = trackGrid.Children.IndexOf(trackElem);
                    if (idx >= 0 && idx + 1 <= trackGrid.Children.Count)
                        trackGrid.Children.Insert(idx + 1, bufferBar);
                    else
                        trackGrid.Children.Add(bufferBar);

                    trackRef = trackElem;
                    ModLog.Info("SeekBar: attached buffer bar directly above HorizontalTrackRect");
                    return;
                }

                // Fallback: place in Slider's parent Grid
                if (VisualTreeHelper.GetParent(slider) is Grid parentGrid)
                {
                    bufferBar = new Border
                    {
                        Name = "BaoMiHuaPlusBufferBar",
                        IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Height = 4.0,
                        Width = 0,
                        CornerRadius = new CornerRadius(2),
                        Background = new SolidColorBrush(Color.FromArgb(130, 120, 205, 255)),
                        Visibility = Visibility.Collapsed
                    };
                    Grid.SetRow(bufferBar, Grid.GetRow(slider));
                    Grid.SetColumn(bufferBar, Grid.GetColumn(slider));
                    int idx = parentGrid.Children.IndexOf(slider);
                    parentGrid.Children.Insert(Math.Max(0, idx), bufferBar);
                    trackRef = slider;
                    ModLog.Info("SeekBar: attached buffer bar in parent Grid (fallback)");
                }
            }

            void UpdateBar()
            {
                if (!ModConfig.Current.ShowBufferBarOnSeekBar)
                {
                    if (bufferBar != null) bufferBar.Visibility = Visibility.Collapsed;
                    return;
                }

                if (bufferBar == null) EnsureOverlay();
                if (bufferBar == null || trackRef == null) return;

                if (!TryGetLiveBufferSnapshot(out double posSec, out double durSec, out double bufferedAheadSec, out _, out _)
                    || durSec <= 0 || bufferedAheadSec <= 0.05)
                {
                    bufferBar.Visibility = Visibility.Collapsed;
                    return;
                }

                double trackWidth = trackRef.ActualWidth;
                if (trackWidth <= 1) return;

                double trackHeight = trackRef is Rectangle && trackRef.ActualHeight > 0 ? trackRef.ActualHeight : 4.0;
                bufferBar.Height = trackHeight;

                double endSec = Math.Clamp(posSec + bufferedAheadSec, 0, durSec);
                double ratio = endSec / durSec;
                bufferBar.Width = Math.Max(0, trackWidth * ratio);
                bufferBar.Visibility = Visibility.Visible;
            }

            __instance.Loaded += (_, _) =>
            {
                EnsureOverlay();
                if (timer == null && __instance.DispatcherQueue != null)
                {
                    timer = __instance.DispatcherQueue.CreateTimer();
                    timer.Interval = TimeSpan.FromMilliseconds(350);
                    timer.Tick += (_, _) => UpdateBar();
                }
                timer?.Start();
                UpdateBar();
            };

            __instance.Unloaded += (_, _) =>
            {
                timer?.Stop();
            };
        }
        catch (Exception ex)
        {
            ModLog.Error("PostfixSeekBarCtor failed", ex);
        }
    }

    private static DependencyObject? FindVisualChildByName(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == name) return child;
            var found = FindVisualChildByName(child, name);
            if (found != null) return found;
        }
        return null;
    }
}
