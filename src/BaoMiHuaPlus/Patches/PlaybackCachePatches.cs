using System.ComponentModel;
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
        internal readonly BufferTimeline Timeline = new();
        internal readonly BufferSampleGate Samples = new();
        internal long NextStatsLog;
        internal readonly long LoadAt = now;
        internal string SeekKind = "unknown";
        internal long SeekHits;
        internal volatile bool Dragging;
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

    // Private names are case-sensitive and can be reused for unrelated types
    // in a new build. Bind only the known layout of the loaded player assembly.
    private static readonly string? PlayerVersion = typeof(MediaPlayerKitPlayer).Assembly.GetName().Version?.ToString(3);
    private static string? HostName(string v126, string v128) => PlayerVersion switch
    {
        "1.2.6" => v126,
        "1.2.8" => v128,
        _ => null
    };

    private static FieldInfo? HostField(Type owner, string v126, string v128) =>
        HostName(v126, v128) is { } name ? owner.GetField(name, BindingFlags.DeclaredOnly |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;

    private static FieldInfo? _optMinBuf, _optResumeBuf, _optMaxBuf;
    private static MethodInfo? _mNativeGetTime;
    private static readonly FieldInfo? F_NativeWrapper = HostField(typeof(MediaPlayerKitPlayer), "BxT", "baD");
    // The network event updates these together. GetTelemetrySnapshot reads
    // download speed under this lock and the HUD compares it to required speed.
    private static readonly FieldInfo? F_StatsLock = HostField(typeof(MediaPlayerKitPlayer), "BYh", "baS");
    private static readonly FieldInfo? F_BufferedSec = HostField(typeof(MediaPlayerKitPlayer), "BYk", "baV");
    private static readonly FieldInfo? F_Down = HostField(typeof(MediaPlayerKitPlayer), "BYJ", "bat");
    private static readonly FieldInfo? F_Need = HostField(typeof(MediaPlayerKitPlayer), "BYj", "baU");
    private static readonly FieldInfo? F_SeekManager = HostField(typeof(SeekBarViewModel), "Tc", "TL");
    private static readonly FieldInfo? F_SeekPlayer = HostField(typeof(SeekBarMediaManager), "adw", "aFN");
    private static readonly FieldInfo? F_ElementModel = HostField(typeof(PlayerElement), "acg", "adX");
    // Initialized from !EnableHardwareDecoding and set by the fallback before recreation.
    private static readonly FieldInfo? F_Software = HostField(typeof(MediaPlayerKitPlayer), "Bxu", "bae");
    private static bool _eventsReady, _canReplay;

    // Reflection caches for PlayerElement HUD
    private static readonly FieldInfo? F_HudBorder = HostField(typeof(PlayerElement), "acK", "aEa");
    private static readonly MethodInfo? M_HudStart = AccessTools.Method(typeof(PlayerElement), "a", Type.EmptyTypes);
    private static readonly MethodInfo? M_HudStop = AccessTools.Method(typeof(PlayerElement), "B", Type.EmptyTypes);

    // Reflection cache for SeekBar Slider
    private static readonly FieldInfo? F_SeekSlider = HostField(typeof(SeekBar), "aDP", "aef");

    private static readonly Regex PolicyRegex = new(
        @"已缓存不足\s*\d+\s*秒会暂停等待，重新缓存满\s*\d+\s*秒后继续播放，最多提前缓存\s*\d+\s*秒",
        RegexOptions.Compiled);

    public static void Install(Harmony harmony, Assembly baoMiHuaAsm)
    {
        bool Group(string id, string name, Action<PatchGroup> setup) =>
            PatchGroup.Install(harmony, typeof(PlaybackCachePatches), id, name, setup);
        var player = typeof(MediaPlayerKitPlayer);
        Type? HostType(string v126, string v128) => baoMiHuaAsm == player.Assembly &&
            HostName(v126, v128) is { } name ? baoMiHuaAsm.GetType(name) : null;
        var options = HostType("a.aI", "a.aN");
        var native = HostType("a.ai", "a.an");
        Group("playback_buffer", "播放预缓冲策略", group =>
        {
            if (options == null || native == null) throw new TypeLoadException("PlayerKit options");
            // A(int), a(int), B(int) receive the host's 2/8/120 second defaults.
            _optMinBuf = HostField(options, "VJ", "vJ");
            _optResumeBuf = HostField(options, "Vj", "vj");
            _optMaxBuf = HostField(options, "VK", "vK");
            if (new[] { _optMinBuf, _optResumeBuf, _optMaxBuf }.Any(f => f == null || f.FieldType != typeof(int) || f.IsInitOnly))
                throw new MissingFieldException("Buffer thresholds");
            var method = AccessTools.DeclaredMethod(native, "A", [options]);
            if (method?.ReturnType != native || !method.IsStatic || F_NativeWrapper?.FieldType != native)
                throw new MissingMethodException("PlayerKit create");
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
            var load = AccessTools.DeclaredMethod(native, "A", [typeof(string), typeof(string), typeof(string), typeof(bool)]);
            if (load?.ReturnType != typeof(void) || load.IsStatic || F_NativeWrapper?.FieldType != native)
                throw new MissingMethodException("PlayerKit load");
            group.Add(load, nameof(PrefixLoadMediaEx), nameof(AfterLoad));
        });
        Group("fast_seek", "单次快进免防抖", group =>
            group.Add(AccessTools.Method(typeof(SeekBarTimerManager), "ScheduleSeek", [typeof(Action), typeof(bool)]),
                nameof(PrefixScheduleSeek)));
        Group("stats_hud", "监控浮层与快捷键", group =>
        {
            if (F_HudBorder?.FieldType != typeof(Border) || M_HudStart?.ReturnType != typeof(void)
                || M_HudStop?.ReturnType != typeof(void) || F_Down?.FieldType != typeof(double)
                || F_Need?.FieldType != typeof(double) || F_StatsLock?.FieldType != typeof(object)
                || F_BufferedSec?.FieldType != typeof(double))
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
            if (!_eventsReady || F_SeekSlider?.FieldType != typeof(Slider) || F_StatsLock?.FieldType != typeof(object)
                || F_BufferedSec?.FieldType != typeof(double) || F_SeekManager?.FieldType != typeof(SeekBarMediaManager)
                || F_SeekPlayer?.FieldType != typeof(IMediaPlayer)) throw new MissingFieldException("SeekBar binding");
            _mNativeGetTime = AccessTools.DeclaredMethod(native, "P", Type.EmptyTypes);
            if (_mNativeGetTime?.ReturnType != typeof(double) || _mNativeGetTime.IsStatic)
                throw new MissingMethodException("PlayerKit clock");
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
                session.SeekKind = session.Metrics.StartupMs < 0 ? "startup" :
                    session.Timeline.Contains(target) ? "observed" : "outside";
                session.SeekHits = hits;
                session.Timeline.Seek(target, now, hits);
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

    private static void PrefixOnSeekBarPointerEvent(SeekBarMediaManager __instance, bool __0)
    {
        Input(__instance).Dragging = __0;
        if (F_SeekPlayer?.GetValue(__instance) is MediaPlayerKitPlayer player && State(player).Active is { } session)
            session.Dragging = __0;
    }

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
            TimeSpan position = default;
            bool playing = false;
            if (kind == "position")
            {
                position = player.Position;
                playing = player.PlaybackState == MediaPlaybackState.Playing;
                // Continue recording when the control bar is hidden or its template has been unloaded.
                if (playing) RecordBuffer(s, player, position.TotalSeconds, now, s.Dragging);
            }
            lock (s)
            {
                if (s.Closed) return;
                var m = s.Metrics;
                var previousSeeks = m.CompletedSeeks;
                switch (kind)
                {
                    case "position":
                        m.Position(now, position.TotalSeconds);
                        if (playing) owner.LastGoodPosition = position;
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
                            if (first)
                            {
                                s.NextStatsLog = 0;
                                ModLog.Info($"[Play {s.Id}] beforeLoadMs={m.BeforeLoadMs} loadCallMs={m.LoadMs} loadToPlayingMs={m.LoadToPlayingMs} playingMs={m.StartupMs} pool={s.Pool}");
                            }
                        }
                        else if (player.PlaybackState == MediaPlaybackState.Buffering) m.Buffering(now);
                        else if (player.PlaybackState is MediaPlaybackState.Paused or MediaPlaybackState.None) m.Pause(now);
                        break;
                }
                if (m.CompletedSeeks != previousSeeks)
                    ModLog.Info($"[Play {s.Id}] seekMs={m.LastSeekMs} kind={s.SeekKind} hitDelta={Math.Max(0, player.KernelCacheHitCount - s.SeekHits)}");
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
            ModLog.Info($"[Play {s.Id}] stalls={m.Stalls} waitingMs={m.WaitingMs(Environment.TickCount64)} lastSeekMs={m.LastSeekMs} seeks={m.CompletedSeeks} segments={s.Timeline.Segments.Count}");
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
                    + $"\n加载至播放 {Millis(m.LoadToPlayingMs)}  |  起播 {Millis(m.StartupMs)}  |  跳转 {Millis(m.LastSeekMs)}"
                    + $"\n卡顿 {m.Stalls} 次，共 {m.WaitingMs(Environment.TickCount64) / 1000d:F1} 秒  |  异常阶段 {m.ErrorStage ?? "无"}"
                    + $"\n内核缓存 {cache} · 估算 {s.Timeline.Segments.Count} 段  |  极速快进 {(ModConfig.Current.FastSeekMode ? "开启" : "关闭")}"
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

    private static void RecordBuffer(Session session, MediaPlayerKitPlayer player, double? position,
        long now, bool dragging)
    {
        bool enabled = ModConfig.Current.ShowBufferBarOnSeekBar;
        if (!session.Samples.TryBegin(now, !position.HasValue, dragging, enabled,
            now >= Interlocked.Read(ref session.NextStatsLog))) return;
        try
        {
            var sample = Sample(player);
            if (!session.HasFreshSample(sample)) return;
            long hits = player.KernelCacheHitCount;
            double pos = position ?? (TryGetNativePlayerTime(player, out var clock) ? clock : player.Position.TotalSeconds);
            double duration = enabled ? player.NaturalDuration.TotalSeconds : 0;
            lock (session)
            {
                if (session.Closed) return;
                if (enabled) session.Timeline.Sample(pos, sample.Ahead, duration, now, hits, session.Dragging);
                if (now >= session.NextStatsLog)
                {
                    bool starting = session.Metrics.StartupMs < 0;
                    session.NextStatsLog = now + (starting ? 5000 : 15000);
                    string ratio = sample.Need > 0 && sample.Down >= 0 ? $"{sample.Down / sample.Need:F2}" : "-";
                    ModLog.Info($"[Play {session.Id}] sinceLoadMs={now - session.LoadAt} starting={starting} aheadSec={sample.Ahead:F1} speedRatio={ratio} cacheEnabled={player.KernelCacheEnabled} hits={hits} segments={session.Timeline.Segments.Count}");
                }
            }
        }
        finally { session.Samples.End(now); }
    }

    private static bool ReadTimeline(SeekBar bar, BufferFrame frame)
    {
        if (bar.DataContext is not SeekBarViewModel vm ||
            F_SeekManager?.GetValue(vm) is not SeekBarMediaManager manager ||
            F_SeekPlayer?.GetValue(manager) is not MediaPlayerKitPlayer player ||
            State(player).Active is not { } session || player.CurPlaybackItem != session.Item) return false;
        RecordBuffer(session, player, null, Environment.TickCount64, session.Dragging || Input(manager).Dragging);
        lock (session)
        {
            if (session.Closed || State(player).Active != session) return false;
            frame.Read(session.Timeline);
        }
        return frame.Ranges.Count > 0;
    }

    internal static Canvas AddTimeline(Grid grid, FrameworkElement track)
    {
        var overlay = new Canvas
        {
            Name = "BaoMiHuaPlusBufferBar", IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center, Height = 2
        };
        Grid.SetRow(overlay, Grid.GetRow(track));
        Grid.SetColumn(overlay, Grid.GetColumn(track));
        Grid.SetRowSpan(overlay, Grid.GetRowSpan(track));
        Grid.SetColumnSpan(overlay, Grid.GetColumnSpan(track));
        // Keep a thin strip on the top edge. The played fill mustn't hide earlier islands.
        var handle = grid.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.Thumb>().FirstOrDefault();
        int thumb = handle == null ? -1 : grid.Children.IndexOf(handle);
        if (thumb >= 0) grid.Children.Insert(thumb, overlay);
        else grid.Children.Add(overlay);
        return overlay;
    }

    internal static void DrawTimeline(Canvas overlay, FrameworkElement track, BufferFrame frame)
    {
        var ranges = frame.Ranges;
        double duration = frame.Duration;
        double width = track.ActualWidth;
        if (width <= 1 || duration <= 0 || ranges.Count == 0)
        {
            frame.Invalidate();
            if (overlay.Visibility != Visibility.Collapsed) overlay.Visibility = Visibility.Collapsed;
            return;
        }
        if (overlay.Visibility != Visibility.Visible) overlay.Visibility = Visibility.Visible;
        var origin = track.TransformToVisual(overlay).TransformPoint(new Windows.Foundation.Point(0, 0));
        double top = track is Slider ? -3 : origin.Y - 1;
        if (!frame.NeedsDraw(width, origin.X, top)) return;
        int count = 0;
        foreach (var range in ranges)
        {
            double start = Math.Clamp(range.Start / duration, 0, 1) * width;
            double end = Math.Clamp(range.End / duration, 0, 1) * width;
            if (end <= start) continue;
            double length = Math.Min(width, Math.Max(1, end - start));
            double left = origin.X + Math.Min(start, width - length);
            if (overlay.Children.Count <= count)
                overlay.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(198, 212, 218, 225)),
                    Height = 2, CornerRadius = new CornerRadius(1), IsHitTestVisible = false
                });
            var piece = (Border)overlay.Children[count++];
            if (double.IsNaN(piece.Width) || Math.Abs(piece.Width - length) >= 0.25) piece.Width = length;
            if (double.IsNaN(Canvas.GetLeft(piece)) || Math.Abs(Canvas.GetLeft(piece) - left) >= 0.25) Canvas.SetLeft(piece, left);
            if (Canvas.GetTop(piece) != top) Canvas.SetTop(piece, top);
            if (piece.Visibility != Visibility.Visible) piece.Visibility = Visibility.Visible;
        }
        for (int i = count; i < overlay.Children.Count; i++)
            if (overlay.Children[i].Visibility != Visibility.Collapsed) overlay.Children[i].Visibility = Visibility.Collapsed;
    }

    private static void PostfixSeekBarCtor(SeekBar __instance)
    {
        Canvas? overlay = null;
        FrameworkElement? track = null;
        PlayerControls? controls = null;
        PlayerPageViewModel? model = null;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
        var frame = new BufferFrame();
        void Hide()
        {
            frame.Invalidate();
            if (overlay?.Visibility == Visibility.Visible) overlay.Visibility = Visibility.Collapsed;
        }

        void UpdateBar()
        {
            try
            {
                // The playback event keeps collecting coverage while controls are hidden.
                // Avoid reading the seek manager, native clock and statistics on those ticks.
                if (!ModConfig.Current.ShowBufferBarOnSeekBar || model?.ControlsPanelHidden == true ||
                    !__instance.IsLoaded || __instance.Visibility != Visibility.Visible || __instance.Opacity <= 0 ||
                    __instance.ActualWidth <= 1 || __instance.XamlRoot?.IsHostVisible != true ||
                    controls is { Visibility: Visibility.Collapsed } or { Opacity: <= 0 } ||
                    !ReadTimeline(__instance, frame))
                {
                    Hide();
                    return;
                }
                if (overlay == null || track?.IsLoaded != true)
                {
                    if (F_SeekSlider?.GetValue(__instance) is not Slider slider) return;
                    track = FindVisualChildByName(slider, "HorizontalTrackRect") as FrameworkElement ?? slider;
                    if (VisualTreeHelper.GetParent(track) is not Grid grid) return;
                    if (overlay != null && VisualTreeHelper.GetParent(overlay) is Grid old) old.Children.Remove(overlay);
                    overlay = AddTimeline(grid, track);
                    frame.Invalidate();
                }
                DrawTimeline(overlay, track, frame);
            }
            catch (Exception ex)
            {
                timer?.Stop();
                Hide();
                ModLog.Warn($"Buffer timeline disabled for this seek bar: {ex.Message}");
            }
        }

        void PanelChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(PlayerPageViewModel.ControlsPanelHidden)) return;
            __instance.DispatcherQueue.TryEnqueue(() =>
            {
                if (timer?.IsRunning == true && ReferenceEquals(sender, model)) UpdateBar();
            });
        }

        __instance.Loaded += (_, _) =>
        {
            if (model != null) model.PropertyChanged -= PanelChanged;
            model = null;
            controls = null;
            try
            {
                for (var node = VisualTreeHelper.GetParent(__instance); node != null; node = VisualTreeHelper.GetParent(node))
                {
                    if (node is PlayerControls panel) controls = panel;
                    if (node is not Filmly.Views.PlayerPage page) continue;
                    model = page.DataContext as PlayerPageViewModel ?? typeof(Filmly.Views.PlayerPage)
                        .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .FirstOrDefault(p => p.PropertyType == typeof(PlayerPageViewModel) && p.CanRead)
                        ?.GetValue(page) as PlayerPageViewModel;
                    break;
                }
            }
            catch { /* A different host template can still use the bar's own visibility. */ }
            if (model != null) model.PropertyChanged += PanelChanged;
            if (timer == null)
            {
                timer = __instance.DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(200);
                timer.Tick += (_, _) => UpdateBar();
            }
            timer.Start();
            UpdateBar();
        };
        __instance.Unloaded += (_, _) =>
        {
            timer?.Stop();
            if (model != null) model.PropertyChanged -= PanelChanged;
            model = null;
            controls = null;
            Hide();
        };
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
