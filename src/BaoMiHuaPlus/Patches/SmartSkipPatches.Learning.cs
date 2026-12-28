using System.Reflection;
using BaoMiHuaPlus.Services;
using Filmly.Controls.Managers;
using Filmly.Playback;
using Filmly.ViewModels;
using HarmonyLib;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Playback;
using Windows.System;

namespace BaoMiHuaPlus.Patches;

internal static partial class SmartSkipPatches
{
    private static FieldInfo? _seekManager, _seekPlayer;
    private static bool _canLearn;

    // Host compatibility for learning is independent of existing skip controls.
    private static void InstallLearning(Harmony harmony)
    {
        _canLearn = PatchGroup.Install(harmony, typeof(SmartSkipPatches), "skip_learning", "片头片尾学习", group =>
        {
            _seekManager = UniqueField<SeekBarInteractionManager, SeekBarMediaManager>();
            _seekPlayer = UniqueField<SeekBarMediaManager, IMediaPlayer>();
            var input = typeof(SeekBarInteractionManager);
            group.Add(AccessTools.DeclaredMethod(input, nameof(SeekBarInteractionManager.HandlePointerPressed),
                Type.EmptyTypes), nameof(DragStarted));
            group.Add(AccessTools.DeclaredMethod(input, nameof(SeekBarInteractionManager.HandlePointerReleased),
                Type.EmptyTypes), nameof(DragFinished));
            group.Add(AccessTools.DeclaredMethod(typeof(PlayerPageViewModel),
                nameof(PlayerPageViewModel.OnKeyboardSeekAcceleratorInvoked),
                [typeof(KeyboardAccelerator), typeof(KeyboardAcceleratorInvokedEventArgs)]), nameof(KeyboardSeek));
        });
    }

    private sealed class LearningState(PlaybackItem item)
    {
        internal readonly PlaybackItem Item = item;
        internal readonly ManualSeekCapture Capture = new();
        internal long Revision = -1;
        internal double Duration;
        internal SkipRule? SeasonRule, Suggestion;
    }

    private static void DragStarted(SeekBarInteractionManager __instance) => PointerInput(__instance, false);
    private static void DragFinished(SeekBarInteractionManager __instance) => PointerInput(__instance, true);

    private static void PointerInput(SeekBarInteractionManager input, bool released)
    {
        try
        {
            if (_seekManager?.GetValue(input) is SeekBarMediaManager manager &&
                _seekPlayer?.GetValue(manager) is MediaPlayerKitPlayer player)
                CaptureInput(player, released, keyboard: false);
        }
        catch (Exception ex) { ModLog.Warn($"Skip learning input unavailable ({ex.GetType().Name})"); }
    }

    private static void KeyboardSeek(PlayerPageViewModel __instance, KeyboardAccelerator __0,
        KeyboardAcceleratorInvokedEventArgs __1)
    {
        try
        {
            if (_player?.GetValue(__instance) is not MediaPlayerKitPlayer player) return;
            if (__0.Key == VirtualKey.Right && !__1.Handled && !__instance.SkipButtonVisible)
                CaptureInput(player, released: false, keyboard: true);
            else if (Seeks.TryGetValue(player, out var tracker)) tracker.Active?.Capture.Cancel();
        }
        catch (Exception ex) { ModLog.Warn($"Skip learning key unavailable ({ex.GetType().Name})"); }
    }

    private static void CaptureInput(MediaPlayerKitPlayer player, bool released, bool keyboard)
    {
        if (!Seeks.TryGetValue(player, out var tracker) || tracker.Active is not { } state) return;
        if (!ReferenceEquals(state.Item, player.CurPlaybackItem) || !player.IsMediaSeekable)
        {
            state.Capture.Cancel();
            return;
        }
        long now = Environment.TickCount64;
        if (released) state.Capture.Release(now);
        else if (player.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Paused ||
                 (keyboard && player.PlaybackState == MediaPlaybackState.Buffering))
            state.Capture.Begin(player.Position.TotalSeconds, player.NaturalDuration.TotalSeconds, keyboard, now);
        else state.Capture.Cancel();
    }

    private static void UpdateLearning(Viewing view, double position, double duration, bool blocked)
    {
        var settings = ModConfig.Current.SmartSkip;
        if (!_canLearn || !settings.LearnSeries || !view.Scope.Series ||
            view.Scope.SeasonKey is not { } season || view.Scope.ItemKey is not { } episode)
        {
            view.StopLearning();
            return;
        }

        var state = view.Learning ??= new LearningState(view.Item);
        var rule = settings.GetRule(season);
        long revision = settings.LearningRevision;
        if (state.Revision != revision || Math.Abs(state.Duration - duration) >= 1 || state.SeasonRule != rule)
        {
            state.Capture.Cancel();
            state.Revision = revision;
            state.Duration = duration;
            state.SeasonRule = rule;
            state.Suggestion = SkipLearning.Suggest(settings.GetSamples(season), duration, rule);
        }

        // A special cut with its own override should not teach the rest of the season.
        if (blocked || settings.GetRule(episode) != null || rule is { IntroEnd: > 0, OutroStartRemaining: > 0 })
        {
            view.Tracker.Active = null;
            state.Capture.Cancel();
            return;
        }
        view.Tracker.Active = state;
        var sample = state.Capture.Observe(view.Info.EpisodeIndex, position, duration,
            view.Player.PlaybackState == MediaPlaybackState.Playing, Environment.TickCount64);
        if (sample == null || (sample.Part == SkipPart.Intro ? rule?.IntroEnd > 0 : rule?.OutroStartRemaining > 0))
            return;

        // Only pass the scoped number and timings to the worker, never the player.
        _ = Task.Run(() => StoreSample(season, sample, revision));
    }

    private static void StoreSample(string season, SkipSample sample, long revision)
    {
        try
        {
            var config = ModConfig.Current;
            if (!config.TryRecordSkip(season, sample, revision) && config.SaveWarning != null)
                ModLog.Warn("Could not save a skip learning sample");
        }
        catch (Exception ex) { ModLog.Warn($"Skip learning save failed ({ex.GetType().Name})"); }
    }
}
