using System.Reflection;
using System.Text.RegularExpressions;
using BaoMiHuaPlus.Services;
using Filmly.Controls;
using Filmly.Controls.Managers;
using Filmly.Playback;
using HarmonyLib;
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

    // Timeline-anchored cache window state (in media seconds), immune to slider drag/seek jumps
    private static readonly object CacheTrackLock = new();
    private static double _trackedDurationSec;
    private static double _cachedStartSec = -1;
    private static double _cachedEndSec = -1;
    private static double _lastNativePosSec = -1;
    private static long _lastSeekEventTickMs;
    private static double _pendingSeekTargetSec = -1;
    private static bool _seekLandedInCache;
    private static long _lastScheduleSeekTickMs;

    private static volatile bool _isDraggingSeekBar;

    // Reflection caches for a.aI (player creation options) & a.ai (native wrapper)
    private static FieldInfo? _optMinBuf;     // VJ (int)
    private static FieldInfo? _optResumeBuf;  // Vj (int)
    private static FieldInfo? _optMaxBuf;     // VK (int)
    private static MethodInfo? _mNativeGetTime; // a.ai.P() -> pk_player_get_time

    // Reflection caches for MediaPlayerKitPlayer live buffer fields
    private static readonly FieldInfo? F_NativeWrapper = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BxT");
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
        bool bufferPolicyOk = false;
        bool streamPoolOk = false;
        bool statsHudOk = false;
        bool hotkeysOk = false;
        bool seekBarOk = false;

        try
        {
            var typeAI = baoMiHuaAsm.GetType("a.aI", throwOnError: false);
            var typeAi = baoMiHuaAsm.GetType("a.ai", throwOnError: false);

            if (typeAI != null && typeAi != null)
            {
                _optMinBuf = AccessTools.Field(typeAI, "VJ");
                _optResumeBuf = AccessTools.Field(typeAI, "Vj");
                _optMaxBuf = AccessTools.Field(typeAI, "VK");
                _mNativeGetTime = AccessTools.Method(typeAi, "P", Type.EmptyTypes);

                // 1. Patch a.ai.A(a.aI options) -> adjust min / resume / max buffer seconds
                var createMethod = AccessTools.Method(typeAi, "A", new[] { typeAI });
                if (createMethod != null && _optMinBuf != null && _optResumeBuf != null && _optMaxBuf != null)
                {
                    harmony.Patch(createMethod, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixCreateNativePlayer)));
                    bufferPolicyOk = true;
                }

                // 2. Patch a.ai.A(string url, string ua, string headers, bool useStreamPool) -> Baidu stream_pool & TEMP refresh
                var loadExMethod = AccessTools.Method(typeAi, "A", new[] { typeof(string), typeof(string), typeof(string), typeof(bool) });
                if (loadExMethod != null)
                {
                    harmony.Patch(loadExMethod, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixLoadMediaEx)));
                    streamPoolOk = true;
                }
            }

            // 3. Patch MediaPlayerKitPlayer ctor, Play(), Position setter, and c() (HUD stats text)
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

            var posSetter = AccessTools.PropertySetter(typeof(MediaPlayerKitPlayer), nameof(MediaPlayerKitPlayer.Position));
            if (posSetter != null)
            {
                harmony.Patch(posSetter, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixSetPlayerPosition)));
            }

            var statsMethod = AccessTools.Method(typeof(MediaPlayerKitPlayer), "c", Type.EmptyTypes);
            if (statsMethod != null)
            {
                harmony.Patch(statsMethod, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixPlayerStatsText)));
                statsHudOk = true;
            }

            // 4. Patch SeekBarTimerManager.ScheduleSeek -> eliminate 60ms debounce on single click/arrow seek
            var scheduleSeek = AccessTools.Method(typeof(SeekBarTimerManager), nameof(SeekBarTimerManager.ScheduleSeek));
            if (scheduleSeek != null)
            {
                harmony.Patch(scheduleSeek, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixScheduleSeek)));
            }

            // 4b. Patch SeekBarMediaManager.OnSeekBarPointerEvent -> track live drag state cleanly without obfuscated fields
            var ptrEvent = AccessTools.Method(typeof(SeekBarMediaManager), nameof(SeekBarMediaManager.OnSeekBarPointerEvent));
            if (ptrEvent != null)
            {
                harmony.Patch(ptrEvent, prefix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PrefixOnSeekBarPointerEvent)));
            }

            // 5. Patch PlayerElement ctor -> add F9 & Ctrl+Shift+D HUD hotkeys + optional auto-show
            var peCtor = AccessTools.Constructor(typeof(PlayerElement), Type.EmptyTypes);
            if (peCtor != null && F_HudBorder != null)
            {
                harmony.Patch(peCtor, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixPlayerElementCtor)));
                hotkeysOk = true;
            }

            // 6. Patch SeekBar ctor -> overlay timeline-anchored subtle gray buffered track
            var sbCtor = AccessTools.Constructor(typeof(SeekBar), Type.EmptyTypes);
            if (sbCtor != null && F_SeekSlider != null)
            {
                harmony.Patch(sbCtor, postfix: new HarmonyMethod(typeof(PlaybackCachePatches), nameof(PostfixSeekBarCtor)));
                seekBarOk = true;
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("PlaybackCachePatches.Install failed", ex);
        }

        PatchHealthTracker.Record("playback_buffer", "播放预缓冲策略", bufferPolicyOk);
        PatchHealthTracker.Record("baidu_streampool", "网盘流池开关", streamPoolOk);
        PatchHealthTracker.Record("stats_hud", "监控浮层与快捷键", statsHudOk && hotkeysOk);
        PatchHealthTracker.Record("seekbar_buffer", "进度条预缓冲条", seekBarOk);
    }

    private static void ResetTrackedCacheRange()
    {
        lock (CacheTrackLock)
        {
            _trackedDurationSec = 0;
            _cachedStartSec = -1;
            _cachedEndSec = -1;
            _lastNativePosSec = -1;
            _pendingSeekTargetSec = -1;
            _lastSeekEventTickMs = 0;
            _seekLandedInCache = false;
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

            // In FastSeekMode, ensure post-seek min_buffer_sec is at most 1s so playerkit finishes
            // refilling its demux packet queue from ffcache in half the time.
            int effectiveMin = cfg.FastSeekMode ? Math.Min(cfg.MinBufferSeconds, 1) : cfg.MinBufferSeconds;
            int effectiveResume = Math.Max(effectiveMin, cfg.ResumeBufferSeconds);

            _optMinBuf?.SetValue(__0, effectiveMin);
            _optResumeBuf?.SetValue(__0, effectiveResume);
            _optMaxBuf?.SetValue(__0, cfg.MaxBufferSeconds);

            ModLog.Info($"Applied buffer policy to playerkit: min={effectiveMin}s, resume={effectiveResume}s, max={cfg.MaxBufferSeconds}s (fastSeek={cfg.FastSeekMode})");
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
            ResetTrackedCacheRange();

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

    private static void PrefixSetPlayerPosition(TimeSpan value)
    {
        try
        {
            double target = value.TotalSeconds;
            long now = Environment.TickCount64;
            lock (CacheTrackLock)
            {
                _pendingSeekTargetSec = target;
                _lastSeekEventTickMs = now;
                _seekLandedInCache = _cachedStartSec >= 0
                                  && _cachedEndSec > _cachedStartSec
                                  && target >= _cachedStartSec - 1.5
                                  && target <= _cachedEndSec - 0.5;
            }
        }
        catch { }
    }

    private static void PrefixScheduleSeek(ref bool debounce)
    {
        try
        {
            if (!ModConfig.Current.FastSeekMode || !debounce) return;
            long now = Environment.TickCount64;
            long prev = Interlocked.Exchange(ref _lastScheduleSeekTickMs, now);
            // For discrete click / single arrow / first wheel step (>150ms since previous call),
            // fire pk_player_seek immediately without waiting 60ms. Continuous scrubbing keeps debounce.
            if (now - prev >= 150)
            {
                debounce = false;
            }
        }
        catch { }
    }

    private static void PrefixOnSeekBarPointerEvent(bool pressed)
    {
        _isDraggingSeekBar = pressed;
    }

    private static void PostfixPlayerCtor(MediaPlayerKitPlayer __instance)
    {
        _activePlayerRef = new WeakReference<MediaPlayerKitPlayer>(__instance);
        ResetTrackedCacheRange();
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
            int effMin = cfg.FastSeekMode ? Math.Min(cfg.MinBufferSeconds, 1) : cfg.MinBufferSeconds;
            string realPolicy = $"已缓存不足 {effMin} 秒会暂停等待，重新缓存满 {cfg.ResumeBufferSeconds} 秒后继续播放，最多提前缓存 {cfg.MaxBufferSeconds} 秒";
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
                      + $"\n流池加速: {poolStatus}  |  极速快进: {(cfg.FastSeekMode ? "开启" : "关闭")}"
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

    private static bool TryGetNativePlayerTime(MediaPlayerKitPlayer player, out double nativeSec)
    {
        nativeSec = -1;
        try
        {
            var nativeObj = F_NativeWrapper?.GetValue(player);
            if (nativeObj != null && _mNativeGetTime != null)
            {
                if (_mNativeGetTime.Invoke(nativeObj, null) is double t && !double.IsNaN(t) && !double.IsInfinity(t) && t >= 0)
                {
                    nativeSec = t;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public static bool TryGetAnchoredCacheRange(bool isDragging, out double startSec, out double endSec, out double durSec)
    {
        startSec = endSec = durSec = 0;
        if (_activePlayerRef == null || !_activePlayerRef.TryGetTarget(out var player)) return false;

        try
        {
            durSec = player.NaturalDuration.TotalSeconds;
            if (durSec <= 0.1) return false;

            double bufferedAheadSec = 0;
            var lockObj = F_StatsLock?.GetValue(player);
            if (lockObj != null)
            {
                lock (lockObj)
                {
                    bufferedAheadSec = F_BufferedSec?.GetValue(player) is double bk ? bk : 0;
                }
            }

            // Prefer real native playback clock (pk_player_get_time) so optimistic Position.set never shifts our anchor!
            double realPosSec = TryGetNativePlayerTime(player, out double nt) ? nt : player.Position.TotalSeconds;
            long now = Environment.TickCount64;

            lock (CacheTrackLock)
            {
                // Detect media change
                if (Math.Abs(durSec - _trackedDurationSec) > 2.0)
                {
                    _trackedDurationSec = durSec;
                    _cachedStartSec = -1;
                    _cachedEndSec = -1;
                    _pendingSeekTargetSec = -1;
                    _seekLandedInCache = false;
                }

                // While user is dragging the SeekBar thumb, NEVER project or move the cached range!
                if (isDragging)
                {
                    if (_cachedStartSec >= 0 && _cachedEndSec > _cachedStartSec)
                    {
                        startSec = _cachedStartSec;
                        endSec = Math.Min(_cachedEndSec, durSec);
                        return true;
                    }
                    return false;
                }

                // Check whether a recent seek is still settling (native BYk lags ~500-1200ms behind a seek!)
                bool inSeekSettle = _lastSeekEventTickMs > 0 && (now - _lastSeekEventTickMs) < 1600;
                if (inSeekSettle && _pendingSeekTargetSec >= 0)
                {
                    bool nativeArrived = Math.Abs(realPosSec - _pendingSeekTargetSec) <= 4.0;
                    if (!nativeArrived)
                    {
                        // Still waiting for playerkit to finish seeking — freeze bar cleanly at anchored range!
                        if (_cachedStartSec >= 0 && _cachedEndSec > _cachedStartSec)
                        {
                            startSec = _cachedStartSec;
                            endSec = Math.Min(_cachedEndSec, durSec);
                            return true;
                        }
                        return false;
                    }

                    // Native clock arrived near seek target!
                    if (_seekLandedInCache && _cachedStartSec >= 0 && _cachedEndSec > _cachedStartSec)
                    {
                        // User sought INSIDE the already-cached ffcache window:
                        // Do NOT let stale BYk project beyond _cachedEndSec, and do NOT shrink _cachedEndSec while
                        // playerkit briefly refills its demux packet queue from disk cache!
                        double candidateEnd = Math.Clamp(realPosSec + bufferedAheadSec, 0, durSec);
                        // Only extend if the new sample is plausibly fresh (within 8s of prior end or after settle)
                        if ((now - _lastSeekEventTickMs) > 1000 && candidateEnd > _cachedEndSec && candidateEnd <= _cachedEndSec + 12.0)
                        {
                            _cachedEndSec = candidateEnd;
                        }
                        startSec = _cachedStartSec;
                        endSec = Math.Min(_cachedEndSec, durSec);
                        return true;
                    }
                    else
                    {
                        // User sought OUTSIDE previous cached window -> wait until BYk resets cleanly
                        // (if BYk is still suspiciously huge right after an out-of-cache seek, ignore stale spike)
                        if ((now - _lastSeekEventTickMs) < 900 && bufferedAheadSec > 25.0)
                        {
                            startSec = realPosSec;
                            endSec = realPosSec;
                            return false;
                        }
                    }
                }

                if (bufferedAheadSec <= 0.05)
                {
                    if (_cachedStartSec >= 0 && _cachedEndSec > _cachedStartSec
                        && realPosSec >= _cachedStartSec - 1.0 && realPosSec <= _cachedEndSec)
                    {
                        startSec = _cachedStartSec;
                        endSec = Math.Min(_cachedEndSec, durSec);
                        return true;
                    }
                    return false;
                }

                double liveEnd = Math.Clamp(realPosSec + bufferedAheadSec, 0, durSec);
                bool jumpedFar = _lastNativePosSec >= 0 && Math.Abs(realPosSec - _lastNativePosSec) > 8.0;
                _lastNativePosSec = realPosSec;

                if (_cachedStartSec < 0)
                {
                    _cachedStartSec = realPosSec <= 3.0 ? 0.0 : realPosSec;
                    _cachedEndSec = liveEnd;
                }
                else if (realPosSec >= _cachedStartSec - 2.0 && realPosSec <= _cachedEndSec + 2.0)
                {
                    // Inside existing cached span: anchor start and only grow/keep end cleanly
                    double snappedPos = realPosSec <= 3.0 ? 0.0 : realPosSec;
                    _cachedStartSec = Math.Min(_cachedStartSec, snappedPos);
                    if (liveEnd > _cachedEndSec)
                    {
                        // Guard against single stale-BYk jump right after an internal seek
                        if (!jumpedFar || (liveEnd - _cachedEndSec) <= 15.0)
                        {
                            _cachedEndSec = liveEnd;
                        }
                    }
                    else if (!inSeekSettle && !jumpedFar && (liveEnd + 20.0 < _cachedEndSec) && realPosSec > _cachedStartSec + 5.0)
                    {
                        // Real buffer shrink (e.g. playerkit discarded old segment) -> update smoothly
                        _cachedEndSec = liveEnd;
                    }
                }
                else
                {
                    // Jumped outside previous cached span -> anchor cleanly to the new segment
                    _cachedStartSec = Math.Max(0, realPosSec);
                    _cachedEndSec = liveEnd;
                }

                startSec = _cachedStartSec;
                endSec = Math.Min(_cachedEndSec, durSec);
                return endSec > startSec + 0.05;
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSeekBarDragging(SeekBar seekBar) => _isDraggingSeekBar;

    private static void PostfixSeekBarCtor(SeekBar __instance)
    {
        try
        {
            Border? bufferBar = null;
            FrameworkElement? trackRef = null;
            Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
            double lastLeftPx = -1;
            double lastWidthPx = -1;

            // Subtle, understated translucent gray (like YouTube / Bilibili track buffer bar)
            var subtleGrayBrush = new SolidColorBrush(Color.FromArgb(95, 200, 200, 200));

            void EnsureOverlay()
            {
                if (bufferBar != null) return;
                if (F_SeekSlider?.GetValue(__instance) is not Slider slider) return;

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
                        Background = subtleGrayBrush,
                        Visibility = Visibility.Collapsed
                    };
                    Grid.SetRow(bufferBar, Grid.GetRow(trackElem));
                    Grid.SetColumn(bufferBar, Grid.GetColumn(trackElem));
                    Grid.SetRowSpan(bufferBar, Grid.GetRowSpan(trackElem));
                    Grid.SetColumnSpan(bufferBar, Grid.GetColumnSpan(trackElem));

                    // Insert right above the base background track, strictly UNDER the active played-progress bar & thumb
                    int idx = trackGrid.Children.IndexOf(trackElem);
                    if (idx >= 0 && idx + 1 <= trackGrid.Children.Count)
                        trackGrid.Children.Insert(idx + 1, bufferBar);
                    else
                        trackGrid.Children.Add(bufferBar);

                    trackRef = trackElem;
                    ModLog.Info("SeekBar: attached timeline-anchored subtle gray buffer bar above HorizontalTrackRect");
                    return;
                }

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
                        Background = subtleGrayBrush,
                        Visibility = Visibility.Collapsed
                    };
                    Grid.SetRow(bufferBar, Grid.GetRow(slider));
                    Grid.SetColumn(bufferBar, Grid.GetColumn(slider));
                    int idx = parentGrid.Children.IndexOf(slider);
                    parentGrid.Children.Insert(Math.Max(0, idx), bufferBar);
                    trackRef = slider;
                    ModLog.Info("SeekBar: attached timeline-anchored subtle gray buffer bar in parent Grid (fallback)");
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

                bool dragging = IsSeekBarDragging(__instance);
                if (!TryGetAnchoredCacheRange(dragging, out double startSec, out double endSec, out double durSec)
                    || durSec <= 0)
                {
                    bufferBar.Visibility = Visibility.Collapsed;
                    return;
                }

                double trackWidth = trackRef.ActualWidth;
                if (trackWidth <= 1) return;

                double trackHeight = trackRef is Rectangle && trackRef.ActualHeight > 0 ? trackRef.ActualHeight : 4.0;
                if (Math.Abs(bufferBar.Height - trackHeight) > 0.25)
                {
                    bufferBar.Height = trackHeight;
                }

                double leftPx = Math.Clamp(startSec / durSec, 0.0, 1.0) * trackWidth;
                double rightPx = Math.Clamp(endSec / durSec, 0.0, 1.0) * trackWidth;
                double widthPx = Math.Max(0, rightPx - leftPx);

                if (Math.Abs(leftPx - lastLeftPx) > 0.5 || Math.Abs(widthPx - lastWidthPx) > 0.5)
                {
                    bufferBar.Margin = new Thickness(leftPx, 0, 0, 0);
                    bufferBar.Width = widthPx;
                    lastLeftPx = leftPx;
                    lastWidthPx = widthPx;
                }

                bufferBar.Visibility = widthPx > 0.5 ? Visibility.Visible : Visibility.Collapsed;
            }

            __instance.Loaded += (_, _) =>
            {
                EnsureOverlay();
                if (timer == null && __instance.DispatcherQueue != null)
                {
                    timer = __instance.DispatcherQueue.CreateTimer();
                    timer.Interval = TimeSpan.FromMilliseconds(200);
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
