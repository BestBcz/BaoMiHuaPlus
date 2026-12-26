using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using BaoMiHuaPlus.Services;
using Filmly.Controls;
using Filmly.Controls.Managers;
using Filmly.Playback;
using Filmly.ViewModels;
using HarmonyLib;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI;

namespace BaoMiHuaPlus.Patches;

public static class PlaybackCachePatches
{
    private sealed class PlayerState
    {
        internal MediaPlayerKitPlayer? Player;
        internal volatile Session? Active;
        internal bool SoftwareFallback;
        internal bool Replaying;
        internal TimeSpan LastGoodPosition;
    }

    private sealed class Kernel
    {
        internal BufferPolicy? Policy;
        internal PlayerState? Owner;
    }

    private sealed class Session(PlaybackItem item, long now, long startAt)
    {
        internal readonly PlaybackItem Item = item;
        internal readonly PlaybackMetrics Metrics = new(now, startAt);
        internal readonly BufferRange Range = new();
        internal readonly string Temp = Environment.GetEnvironmentVariable("TEMP") ?? "";
        internal PoolDecision Pool;
        internal long Id;
        internal PreparationPatches.Preparation? Preparation;
        internal bool Closed;
        // The host leaves the old statistics fields populated until the new item reports data.
        internal (double Down, double Need, double Ahead) InitialSample;
        private volatile bool Fresh;
        internal bool HasFreshSample((double Down, double Need, double Ahead) current)
        {
            if (current != InitialSample) Fresh = true;
            return Fresh;
        }
    }

    private sealed class SeekInput { internal long Last; internal bool Dragging; }
    private static readonly ConditionalWeakTable<MediaPlayerKitPlayer, PlayerState> Players = new();
    private static readonly ConditionalWeakTable<object, Kernel> Kernels = new();
    private static readonly ConditionalWeakTable<object, SeekInput> Inputs = new();
    private static PlayerState State(MediaPlayerKitPlayer player) => Players.GetValue(player, _ => new());
    private static Kernel Native(object wrapper) => Kernels.GetValue(wrapper, _ => new());
    private static SeekInput Input(object owner) => Inputs.GetValue(owner, _ => new());

    private static FieldInfo? _optMinBuf, _optResumeBuf, _optMaxBuf;
    private static MethodInfo? _mNativeGetTime;
    private static readonly FieldInfo? F_NativeWrapper = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BxT");
    private static readonly FieldInfo? F_StatsLock = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYh");
    private static readonly FieldInfo? F_BufferedSec = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYk");
    private static readonly FieldInfo? F_Down = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYJ");
    private static readonly FieldInfo? F_Need = AccessTools.Field(typeof(MediaPlayerKitPlayer), "BYj");
    private static readonly FieldInfo? F_SeekManager = AccessTools.Field(typeof(SeekBarViewModel), "Tc");
    private static readonly FieldInfo? F_SeekPlayer = AccessTools.Field(typeof(SeekBarMediaManager), "adw");
    private static readonly FieldInfo? F_ElementModel = AccessTools.Field(typeof(PlayerElement), "acg");
    private static readonly FieldInfo? F_Software = AccessTools.Field(typeof(MediaPlayerKitPlayer), "Bxu");
    private static bool _eventsReady, _canReplay;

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
        bool Group(string id, string name, Action<PatchGroup> setup) =>
            PatchGroup.Install(harmony, typeof(PlaybackCachePatches), id, name, setup);
        var options = baoMiHuaAsm.GetType("a.aI");
        var native = baoMiHuaAsm.GetType("a.ai");
        var player = typeof(MediaPlayerKitPlayer);
        Group("playback_buffer", "播放预缓冲策略", group =>
        {
            if (options == null || native == null) throw new TypeLoadException("PlayerKit options");
            _optMinBuf = AccessTools.Field(options, "VJ");
            _optResumeBuf = AccessTools.Field(options, "Vj");
            _optMaxBuf = AccessTools.Field(options, "VK");
            if (new[] { _optMinBuf, _optResumeBuf, _optMaxBuf }.Any(f => f?.FieldType != typeof(int)))
                throw new MissingFieldException("Buffer thresholds");
            var method = AccessTools.DeclaredMethod(native, "A", [options]);
            if (method?.ReturnType != native) throw new MissingMethodException("PlayerKit create");
            group.Add(method, nameof(PrefixCreateNativePlayer), nameof(AfterCreate));
        });
        _eventsReady = Group("playback_events", "起播、跳转和卡顿统计", group =>
        {
            if (native == null || F_NativeWrapper?.FieldType != native) throw new MissingFieldException("PlayerKit wrapper");
            group.Add(AccessTools.Constructor(player, Type.EmptyTypes), postfix: nameof(PostfixPlayerCtor));
            group.Add(AccessTools.Method(player, "Play", Type.EmptyTypes), nameof(BeforePlay));
            group.Add(AccessTools.PropertySetter(player, nameof(MediaPlayerKitPlayer.Position)), nameof(PrefixSetPlayerPosition));
            group.Add(AccessTools.Method(player, "Unload", Type.EmptyTypes), nameof(CloseSession));
            group.Add(AccessTools.Method(player, "Dispose", Type.EmptyTypes), nameof(CloseSession));
        });
        Group("baidu_streampool", "网盘流池与加载计时", group =>
        {
            if (native == null) throw new TypeLoadException("PlayerKit");
            group.Add(AccessTools.DeclaredMethod(native, "A", [typeof(string), typeof(string), typeof(string), typeof(bool)]),
                nameof(PrefixLoadMediaEx), nameof(AfterLoad));
        });
        Group("fast_seek", "单次快进免防抖", group =>
            group.Add(AccessTools.Method(typeof(SeekBarTimerManager), "ScheduleSeek", [typeof(Action), typeof(bool)]),
                nameof(PrefixScheduleSeek)));
        Group("stats_hud", "监控浮层与快捷键", group =>
        {
            if (F_HudBorder?.FieldType != typeof(Border) || M_HudStart == null || M_HudStop == null)
                throw new MissingFieldException("HUD");
            var stats = AccessTools.DeclaredMethod(player, "c", Type.EmptyTypes);
            if (stats?.ReturnType != typeof(string)) throw new MissingMethodException("HUD text");
            group.Add(stats, postfix: nameof(PostfixPlayerStatsText));
            group.Add(AccessTools.Constructor(typeof(PlayerElement), Type.EmptyTypes), postfix: nameof(PostfixPlayerElementCtor));
        });
        _canReplay = Group("software_replay", "渲染降级后兼容重播", group =>
        {
            var downgrade = AccessTools.DeclaredMethod(player, "C", Type.EmptyTypes);
            if (!_eventsReady || F_Software?.FieldType != typeof(bool) || F_ElementModel?.FieldType != typeof(PlayerElementViewModel)
                || downgrade?.ReturnType != typeof(void) || !ModMetadata.SupportedBaoMiHuaVersions.Contains(baoMiHuaAsm.GetName().Version?.ToString(3)))
                throw new MissingMethodException("Software rendering fallback");
            group.Add(downgrade, nameof(BeforeDowngrade), nameof(AfterDowngrade));
        });
        Group("seekbar_buffer", "进度条预缓冲条", group =>
        {
            if (!_eventsReady || F_SeekSlider?.FieldType != typeof(Slider) || F_StatsLock == null
                || F_BufferedSec?.FieldType != typeof(double) || F_SeekManager?.FieldType != typeof(SeekBarMediaManager)
                || F_SeekPlayer?.FieldType != typeof(IMediaPlayer)) throw new MissingFieldException("SeekBar binding");
            _mNativeGetTime = AccessTools.DeclaredMethod(native, "P", Type.EmptyTypes);
            group.Add(AccessTools.Method(typeof(SeekBarMediaManager), "OnSeekBarPointerEvent", [typeof(bool)]),
                nameof(PrefixOnSeekBarPointerEvent));
            group.Add(AccessTools.Constructor(typeof(SeekBar), Type.EmptyTypes), postfix: nameof(PostfixSeekBarCtor));
        });
    }

    private static void PrefixCreateNativePlayer(object? __0, out BufferPolicy? __state)
    {
        __state = null;
        if (__0 == null) return;
        try
        {
            var policy = ModConfig.Current.Buffer;
            _optMinBuf!.SetValue(__0, policy.Min);
            _optResumeBuf!.SetValue(__0, policy.Resume);
            _optMaxBuf!.SetValue(__0, policy.Max);
            __state = policy;
        }
        catch (Exception ex) { ModLog.Error("Buffer policy unavailable", ex); }
    }

    private static void AfterCreate(object? __result, BufferPolicy? __state)
    {
        if (__result != null) Native(__result).Policy = __state;
    }

    private static void BeforePlay(MediaPlayerKitPlayer __instance)
    {
        try
        {
            if (F_NativeWrapper?.GetValue(__instance) is { } wrapper)
            {
                var owner = State(__instance);
                owner.Player = __instance;
                Native(wrapper).Owner = owner;
            }
        }
        catch (Exception ex) { ModLog.Error("Playback binding failed", ex); }
    }

    private static void PrefixLoadMediaEx(object __instance, string __0, string? __1, ref bool __3, out Session? __state)
    {
        __state = null;
        try
        {
            var owner = Native(__instance).Owner;
            var item = owner?.Player?.CurPlaybackItem;
            var source = PreparationPatches.Lookup(item);
            var timing = source?.Timing;
            var decision = StreamPolicy.Decide(ModConfig.Current.Pool, __3, __0, __1,
                PreparationPatches.CanDetectRetry && source?.Original == true && timing?.AddressMs >= 0,
                timing?.Fallback == true);
            if (owner != null && item != null)
            {
                var now = Environment.TickCount64;
                bool first = timing != null && Interlocked.Exchange(ref timing.Loaded, 1) == 0;
                var previous = owner.Active;
                if (previous != null) Finish(previous);
                if (previous?.Item != item) owner.LastGoodPosition = TimeSpan.Zero;
                var session = new Session(item, now, first ? timing!.Start : now)
                {
                    Pool = decision, Id = timing?.Id ?? 0, Preparation = first ? timing : null,
                    InitialSample = Sample(owner.Player!)
                };
                owner.Active = __state = session;
                if (timing != null) timing.SmartPoolUsed = decision == PoolDecision.Smart;
            }
            if (decision is PoolDecision.Forced or PoolDecision.Smart) __3 = true;
        }
        catch (Exception ex) { ModLog.Warn($"Stream policy skipped ({ex.GetType().Name})"); }
    }

    private static void AfterLoad(Session? __state)
    {
        if (__state == null) return;
        lock (__state) __state.Metrics.Loaded(Environment.TickCount64);
    }

    private static void PrefixSetPlayerPosition(MediaPlayerKitPlayer __instance, TimeSpan __0)
    {
        try
        {
            var session = State(__instance).Active;
            if (session == null || session.Item != __instance.CurPlaybackItem) return;
            var duration = __instance.NaturalDuration.TotalSeconds;
            var target = Math.Clamp(__0.TotalSeconds, 0, duration > 0 ? duration : double.MaxValue);
            long hits = __instance.KernelCacheHitCount;
            lock (session)
            {
                var now = Environment.TickCount64;
                session.Range.Seek(target, now, hits);
                session.Metrics.Seek(now, target);
            }
        }
        catch { }
    }

    private static void PrefixScheduleSeek(SeekBarTimerManager __instance, ref bool __1)
    {
        if (!ModConfig.Current.FastSeekMode || !__1) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Exchange(ref Input(__instance).Last, now) >= 150) __1 = false;
    }

    private static void PrefixOnSeekBarPointerEvent(SeekBarMediaManager __instance, bool __0) => Input(__instance).Dragging = __0;

    private static void PostfixPlayerCtor(MediaPlayerKitPlayer __instance)
    {
        try
        {
            var owner = State(__instance);
            __instance.OnMediaPlaybackStateChanged += (_, _) => Observe(__instance, owner, "state");
            __instance.OnMediaPositionChanged += (_, _) => Observe(__instance, owner, "position");
            __instance.OnMediaEncounteredError += (_, _) => Observe(__instance, owner, "error");
            __instance.OnMediaEnded += (_, _) => Observe(__instance, owner, "end");
        }
        catch (Exception ex) { ModLog.Warn($"Player events unavailable ({ex.GetType().Name})"); }
    }

    private static void Observe(MediaPlayerKitPlayer player, PlayerState owner, string kind)
    {
        try
        {
            var s = owner.Active;
            if (s == null || player.CurPlaybackItem != s.Item) return;
            long now = Environment.TickCount64;
            lock (s)
            {
                if (s.Closed) return;
                var m = s.Metrics;
                var previousSeek = m.LastSeekMs;
                switch (kind)
                {
                    case "position":
                        m.Position(now, player.Position.TotalSeconds);
                        if (player.PlaybackState == MediaPlaybackState.Playing) owner.LastGoodPosition = player.Position;
                        break;
                    case "error":
                        m.Fail(now);
                        ModLog.Warn($"[Play {s.Id}] errorStage={m.ErrorStage} pool={s.Pool}");
                        break;
                    case "end": Finish(s); break;
                    case "state":
                        if (player.PlaybackState == MediaPlaybackState.Playing)
                        {
                            bool first = m.StartupMs < 0;
                            m.Playing(now);
                            if (first) ModLog.Info($"[Play {s.Id}] loadMs={m.LoadMs} playingMs={m.StartupMs} pool={s.Pool}");
                        }
                        else if (player.PlaybackState == MediaPlaybackState.Buffering) m.Buffering(now);
                        else if (player.PlaybackState is MediaPlaybackState.Paused or MediaPlaybackState.None) m.Pause(now);
                        break;
                }
                if (m.LastSeekMs >= 0 && previousSeek < 0) ModLog.Info($"[Play {s.Id}] seekMs={m.LastSeekMs}");
            }
        }
        catch (Exception ex) { ModLog.Warn($"Player diagnostics skipped ({ex.GetType().Name})"); }
    }

    private static void Finish(Session s)
    {
        lock (s)
        {
            if (s.Closed) return;
            s.Closed = true;
            var m = s.Metrics;
            m.Pause(Environment.TickCount64);
            ModLog.Info($"[Play {s.Id}] stalls={m.Stalls} waitingMs={m.WaitingMs(Environment.TickCount64)} lastSeekMs={m.LastSeekMs}");
        }
    }

    private static void CloseSession(MediaPlayerKitPlayer __instance)
    {
        var state = State(__instance);
        if (state.Active is { } s) Finish(s);
        state.Active = null;
    }

    private static void BeforeDowngrade(MediaPlayerKitPlayer __instance, out bool __state)
    {
        __state = F_Software?.GetValue(__instance) is false;
    }

    private static void AfterDowngrade(MediaPlayerKitPlayer __instance, bool __state)
    {
        if (!__state || F_Software?.GetValue(__instance) is not true) return;
        State(__instance).SoftwareFallback = true;
        ModLog.Warn("PlayerKit switched to software rendering");
    }

    private static void ReplayAfterDowngrade(PlayerElement element, KeyboardAcceleratorInvokedEventArgs args)
    {
        try
        {
            if (!_canReplay || F_ElementModel?.GetValue(element) is not PlayerElementViewModel model
                || model.PlayerKitPlayer is not { } player || player.CurPlaybackItem is not { } item) return;
            var state = State(player);
            if (!state.SoftwareFallback || state.Replaying || state.Active?.Item != item
                || F_Software?.GetValue(player) is not true || state.Active.Closed) return;
            args.Handled = true;
            state.Replaying = true;
            try
            {
                var position = state.LastGoodPosition > TimeSpan.Zero ? state.LastGoodPosition : player.Position;
                player.CurPlaybackItem = null;
                item.StartPosition = position;
                player.CurPlaybackItem = item;
                player.Play();
            }
            finally { state.Replaying = false; }
        }
        catch (Exception ex) { ModLog.Warn($"Software replay failed ({ex.GetType().Name})"); }
    }

    private static string Millis(long ms) => ms < 0 ? "—" : $"{ms} ms";

    private static (double Down, double Need, double Ahead) Sample(MediaPlayerKitPlayer player)
    {
        if (F_StatsLock?.GetValue(player) is not { } gate) return (-1, -1, -1);
        lock (gate)
        {
            return (F_Down?.GetValue(player) is double down ? down : -1,
                    F_Need?.GetValue(player) is double need ? need : -1,
                    F_BufferedSec?.GetValue(player) is double ahead ? ahead : -1);
        }
    }

    private static void PostfixPlayerStatsText(MediaPlayerKitPlayer __instance, ref string __result)
    {
        try
        {
            if (string.IsNullOrEmpty(__result)) return;
            var state = State(__instance);
            if (F_NativeWrapper?.GetValue(__instance) is { } native && Native(native).Policy is { } policy)
                __result = PolicyRegex.Replace(__result,
                    $"已缓存不足 {policy.Min} 秒会暂停等待，重新缓存满 {policy.Resume} 秒后继续播放，最多提前缓存 {policy.Max} 秒");
            var s = state.Active;
            if (s == null || s.Item != __instance.CurPlaybackItem) return;
            var sample = Sample(__instance);
            if (!s.HasFreshSample(sample)) sample = (-1, -1, -1);
            var disk = DiskUsage.ReadCached(s.Temp);
            var ratio = sample.Need > 0 && sample.Down >= 0 ? $"{sample.Down / sample.Need:F2}×" : "—";
            string pool = s.Pool switch
            {
                PoolDecision.Native => "原生开启",
                PoolDecision.Forced => "百度开启",
                PoolDecision.Smart => "智能开启",
                PoolDecision.Fallback => "已降级为单连接",
                _ => "关闭"
            };
            string decoder = __instance.HwaccelEnabled ? "硬解" : "软解";
            string cache = __instance.KernelCacheEnabled ? $"已开启，命中 {__instance.KernelCacheHitCount}" : "未开启";
            var timing = s.Preparation;
            lock (s)
            {
                var m = s.Metrics;
                __result += $"\n--- BaoMiHua+ · {decoder} · 流池 {pool} ---"
                    + $"\n下载/需求 {ratio}  |  建议策略 {BufferPolicy.Recommend(sample.Down, sample.Need, sample.Ahead)}"
                    + $"\n片源准备 {Millis(timing?.ResolveMs ?? -1)}  |  地址 {Millis(timing?.AddressMs ?? -1)}  |  原画字幕 {Millis(timing?.OriginalSubtitleMs ?? -1)}"
                    + $"\n加载调用 {Millis(m.LoadMs)}  |  起播 {Millis(m.StartupMs)}  |  跳转 {Millis(m.LastSeekMs)}"
                    + $"\n卡顿 {m.Stalls} 次，共 {m.WaitingMs(Environment.TickCount64) / 1000d:F1} 秒  |  异常阶段 {m.ErrorStage ?? "无"}"
                    + $"\n内核缓存 {cache}  |  极速快进 {(ModConfig.Current.FastSeekMode ? "开启" : "关闭")}"
                    + $"\n{s.Temp}  ·  缓存 {CachePathPatches.FormatBytes(disk?.PlaybackBytes ?? -1)}  ·  剩余 {CachePathPatches.FormatBytes(disk?.FreeBytes ?? -1)}{disk?.Warning}"
                    + (state.SoftwareFallback ? "\n渲染已降级 · Ctrl+Shift+F 兼容模式重播" : "");
            }
        }
        catch (Exception ex) { ModLog.Warn($"HUD unavailable ({ex.GetType().Name})"); }
    }

    private static void PostfixPlayerElementCtor(PlayerElement __instance)
    {
        try
        {
            if (_canReplay)
            {
                var replay = new KeyboardAccelerator
                {
                    Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
                };
                replay.Invoked += (_, args) => ReplayAfterDowngrade(__instance, args);
                __instance.KeyboardAccelerators.Add(replay);
            }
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

    private static bool TryGetAnchoredCacheRange(SeekBar bar, out double start, out double end, out double duration)
    {
        start = end = duration = 0;
        try
        {
            if (bar.DataContext is not SeekBarViewModel vm ||
                F_SeekManager?.GetValue(vm) is not SeekBarMediaManager manager ||
                F_SeekPlayer?.GetValue(manager) is not MediaPlayerKitPlayer player ||
                State(player).Active is not { } session || player.CurPlaybackItem != session.Item) return false;
            duration = player.NaturalDuration.TotalSeconds;
            if (duration <= 0 || session.Closed) return false;
            var pos = TryGetNativePlayerTime(player, out var clock) ? clock : player.Position.TotalSeconds;
            var sample = Sample(player);
            if (!session.HasFreshSample(sample)) return false;
            var ahead = sample.Ahead;
            long hits = player.KernelCacheHitCount;
            lock (session)
            {
                var range = session.Range.Sample(pos, ahead, duration, Environment.TickCount64, hits, Input(manager).Dragging);
                if (range == null) return false;
                (start, end) = range.Value;
                return true;
            }
        }
        catch { return false; }
    }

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

                if (!TryGetAnchoredCacheRange(__instance, out double startSec, out double endSec, out double durSec)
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
