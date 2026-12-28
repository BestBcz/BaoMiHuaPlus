using System.Reflection;
using System.Runtime.CompilerServices;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly.Controls;
using Filmly.Helpers;
using Filmly.Playback;
using Filmly.Services;
using Filmly.ViewModels;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Playback;
using Windows.UI;

namespace BaoMiHuaPlus.Patches;

internal static partial class SmartSkipPatches
{
    private sealed class SeekTracker
    {
        internal long Version;
        internal volatile LearningState? Active;
    }
    private static readonly ConditionalWeakTable<MediaPlayerKitPlayer, SeekTracker> Seeks = new();
    private static PropertyInfo? _model;
    private static FieldInfo? _player, _service;

    private static FieldInfo UniqueField<T, TValue>() => typeof(T)
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single(f => f.FieldType == typeof(TValue));

    internal static void Install(Harmony harmony)
    {
        bool installed = PatchGroup.Install(harmony, typeof(SmartSkipPatches), "smart_skip", "智能跳过片头片尾", group =>
        {
            _model = typeof(PlayerPage)
                .GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Single(p => p.PropertyType == typeof(PlayerPageViewModel) && p.CanRead);
            _player = UniqueField<PlayerPageViewModel, IMediaPlayer>();
            _service = UniqueField<PlayerPageViewModel, PlaybackSkipService>();
            group.Add(AccessTools.PropertySetter(typeof(MediaPlayerKitPlayer), nameof(MediaPlayerKitPlayer.Position)),
                prefix: nameof(BeforeSeek));
            group.Add(AccessTools.Constructor(typeof(PlayerPage), Type.EmptyTypes), postfix: nameof(AfterPage));
        });
        if (installed) InstallLearning(harmony);
    }

    // Includes keyboard and programmatic seeks, even when the pointer is up.
    private static void BeforeSeek(MediaPlayerKitPlayer __instance, TimeSpan __0)
    {
        if (!Seeks.TryGetValue(__instance, out var tracker)) return;
        Interlocked.Increment(ref tracker.Version);
        tracker.Active?.Capture.Target(__0.TotalSeconds, Environment.TickCount64);
    }

    private static void AfterPage(PlayerPage __instance)
    {
        Overlay? overlay = null;
        __instance.Loaded += (_, _) =>
        {
            try
            {
                if (overlay != null || !ModConfig.Current.SmartSkip.Enabled) return;
                var grid = __instance.Content as Grid ?? UniqueField<PlayerPage, CursorGrid>().GetValue(__instance) as Grid;
                if (grid == null || _model?.GetValue(__instance) is not PlayerPageViewModel vm)
                {
                    ModLog.Warn("Smart skip: unsupported player layout");
                    return;
                }
                overlay = new Overlay(grid, vm);
            }
            catch (Exception ex) { ModLog.Warn($"Smart skip unavailable ({ex.GetType().Name})"); }
        };
        __instance.Unloaded += (_, _) =>
        {
            overlay?.Dispose();
            overlay = null;
        };
    }

    private sealed class Viewing(MediaPlayerKitPlayer player, PlaybackItem item, PlayRelatedInfo info,
        SkipScope scope, SmartSkipPolicy policy)
    {
        internal readonly MediaPlayerKitPlayer Player = player;
        internal readonly PlaybackItem Item = item;
        internal readonly PlayRelatedInfo Info = info;
        internal readonly SkipScope Scope = scope;
        internal readonly SkipDraft Draft = new();
        internal readonly SmartSkipPolicy Policy = policy;
        internal readonly SeekTracker Tracker = Seeks.GetValue(player, _ => new());
        internal LearningState? Learning;
        internal void StopLearning()
        {
            if (Learning == null) return;
            if (Tracker.Active == Learning) Tracker.Active = null;
            Learning.Capture.Cancel();
            Learning = null;
        }
        internal long LastSeek;
        internal bool Moved => LastSeek != Interlocked.Read(ref Tracker.Version);
    }

    // All reads of the WinUI controls and execution of seeks run on the page dispatcher.
    private sealed class Overlay : IDisposable
    {
        private readonly Grid _root;
        private readonly PlayerPageViewModel _vm;
        private readonly DispatcherQueueTimer _timer;
        private readonly StackPanel _bar;
        private readonly Button _skip = new(), _cancel = new(), _undo = new() { Content = "撤销跳过" };
        private readonly Button _edit = new() { Content = "片头片尾" };
        private Viewing? _view;
        private SkipOffer? _shown;
        private bool _editing, _disposed;

        internal Overlay(Grid root, PlayerPageViewModel vm)
        {
            _root = root;
            _vm = vm;
            _bar = new StackPanel
            {
                Name = "BaoMiHuaPlusSmartSkip", Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                RequestedTheme = ElementTheme.Dark, Spacing = 6, Padding = new Thickness(6),
                Background = new SolidColorBrush(Color.FromArgb(208, 22, 24, 28)),
                CornerRadius = new CornerRadius(8), Margin = new Thickness(20, 0, 12, 112),
                Visibility = Visibility.Collapsed
            };
            foreach (var button in new[] { _skip, _cancel, _undo, _edit }) _bar.Children.Add(button);
            ToolTipService.SetToolTip(_edit, "标记本片或本季的片头片尾");
            _skip.Click += (_, _) => Guard(() => { if (_view != null && _shown is { Native: false } offer) Jump(_view, offer); });
            _cancel.Click += (_, _) => Guard(() => { _view?.Policy.Cancel(); Tick(); });
            _undo.Click += (_, _) => Guard(Undo);
            _edit.Click += (_, _) => Guard(Edit);
            Grid.SetColumnSpan(_bar, Math.Max(1, root.ColumnDefinitions.Count));
            Grid.SetRowSpan(_bar, Math.Max(1, root.RowDefinitions.Count));
            Canvas.SetZIndex(_bar, 950);
            _timer = root.DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(250);
            _timer.Tick += OnTick;
            root.Children.Add(_bar);
            _timer.Start();
        }

        private void OnTick(DispatcherQueueTimer sender, object args) => Guard(Tick);

        private void Guard(Action action)
        {
            if (_disposed) return;
            try { action(); }
            catch (Exception ex)
            {
                ModLog.Warn($"Smart skip stopped for this page ({ex.GetType().Name})");
                Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _view?.StopLearning();
            _view = null;
            _timer.Stop();
            _timer.Tick -= OnTick;
            _root.Children.Remove(_bar);
        }

        private bool IsCurrent(Viewing view) =>
            !_disposed && ModConfig.Current.SmartSkip.Enabled && _root.IsLoaded &&
            _root.Visibility == Visibility.Visible && ReferenceEquals(view, _view) &&
            ReferenceEquals(_player?.GetValue(_vm), view.Player) &&
            ReferenceEquals(_vm.Media?.PlayRelatedInfo, view.Info) &&
            ReferenceEquals(view.Player.CurPlaybackItem, view.Item) &&
            _vm.Media.PlaybackItem is { IsValueCreated: true } lazy && ReferenceEquals(lazy.Value, view.Item);

        private Viewing? Bind()
        {
            if (_view != null && IsCurrent(_view)) return _view;
            _view?.StopLearning();
            if (_player?.GetValue(_vm) is not MediaPlayerKitPlayer player ||
                player.CurPlaybackItem is not { } item || _vm.Media?.PlayRelatedInfo is not { } info ||
                _vm.Media.PlaybackItem is not { IsValueCreated: true } lazy ||
                !ReferenceEquals(lazy.Value, item) || SkipScope.From(info) is not { } scope) return null;

            var policy = new SmartSkipPolicy();
            if (_view != null && (ReferenceEquals(info, _view.Info) ||
                (scope.ItemKey != null && scope.ItemKey == _view.Scope.ItemKey)))
            {
                policy = _view.Policy;
                policy.Rebind();
            }
            var view = new Viewing(player, item, info, scope, policy);
            view.LastSeek = Interlocked.Read(ref view.Tracker.Version);
            if (item.IsFromChangeResolution || item.StartPosition > TimeSpan.Zero) policy.Rebind();
            _view = view;
            return view;
        }

        private SkipOffer? Offer(Viewing view, double position, double duration)
        {
            // Observe the host's actual offer. Never load config, change its flags or
            // issue a second manual action when the official button is on screen.
            bool visible = _vm.SkipButtonVisible;
            var settings = ModConfig.Current.SmartSkip;
            var native = visible && view.Scope.Series && settings.AutoSeries &&
                _service?.GetValue(_vm) is PlaybackSkipService service
                ? SmartSkipResolver.ReadNative(service, position, duration) : null;
            return SmartSkipResolver.Resolve(settings, view.Scope, position, duration, visible, native);
        }

        private void Tick()
        {
            if (!ModConfig.Current.SmartSkip.Enabled) { Dispose(); return; }
            if (Bind() is not { } view || !IsCurrent(view) || !view.Player.IsMediaSeekable ||
                view.Player.NaturalDuration.TotalSeconds <= SmartSkipResolver.TailSeconds)
            {
                _view?.Policy.Suspend();
                _view?.StopLearning();
                _bar.Visibility = Visibility.Collapsed;
                return;
            }

            var player = view.Player;
            double position = player.Position.TotalSeconds, duration = player.NaturalDuration.TotalSeconds;
            long version = Interlocked.Read(ref view.Tracker.Version);
            bool seeking = _vm.SeekBarPointerInteracting || view.LastSeek != version;
            view.LastSeek = version;
            UpdateLearning(view, position, duration, _editing || _vm.SkipButtonVisible);
            _shown = _editing ? null : Offer(view, position, duration);
            var decision = view.Policy.Tick(position, duration, _shown?.Range, _shown?.Automatic == true,
                player.PlaybackState == MediaPlaybackState.Playing, seeking, Environment.TickCount64,
                native: _shown?.Native == true);
            if (decision.Execute && _shown is { } offer)
            {
                // If the page never laid out the cancel button, do not seek automatically.
                if (_cancel.IsLoaded && _cancel.ActualWidth > 0 && _cancel.Visibility == Visibility.Visible &&
                    player.PlaybackState == MediaPlaybackState.Playing)
                    Jump(view, offer);
                return;
            }

            bool show = !_editing && !seeking && decision.Show && _shown != null;
            bool native = _shown?.Native == true;
            string label = _shown?.Range.Part == SkipPart.Intro ? "跳过片头" : "跳过片尾";
            bool countdown = decision.Countdown > 0;
            Set(_skip, show && !native, countdown ? $"{label}（{decision.Countdown} 秒）" : label);
            Set(_cancel, show && (!native || countdown), native
                ? $"{decision.Countdown} 秒后{label} · 取消" : countdown ? "取消" : "本次不跳");
            Set(_undo, decision.CanUndo && !_editing && !_vm.SeekBarPointerInteracting);
            Set(_edit, view.Scope.ItemKey != null && (_editing || !_vm.ControlsPanelHidden),
                view.Learning?.Suggestion == null ? "片头片尾" : "片头片尾 · 有建议");
            _bar.Visibility = _bar.Children.Any(c => c.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void Set(Button button, bool visible, string? text = null)
        {
            if (visible && text != null && !Equals(button.Content, text)) button.Content = text;
            button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private bool CanAct(Viewing view) => IsCurrent(view) && !view.Moved &&
            !_editing && !_vm.SeekBarPointerInteracting && view.Player.IsMediaSeekable;

        private void Jump(Viewing view, SkipOffer offer)
        {
            if (!CanAct(view)) return;
            double position = view.Player.Position.TotalSeconds;
            if (Offer(view, position, view.Player.NaturalDuration.TotalSeconds) != offer) return;
            view.Learning?.Capture.Cancel();
            view.Player.Position = TimeSpan.FromSeconds(offer.Range.End);
            view.Policy.MarkSkipped(position, Environment.TickCount64);
            _shown = null;
            _bar.Visibility = Visibility.Collapsed;
        }

        private void Undo()
        {
            if (_view is not { } view || !CanAct(view)) return;
            view.Learning?.Capture.Cancel();
            if (view.Policy.TakeUndo(Environment.TickCount64) is double target &&
                target >= 0 && target < view.Player.NaturalDuration.TotalSeconds)
                view.Player.Position = TimeSpan.FromSeconds(target);
            Tick();
        }

        private void Edit()
        {
            if (_editing || _view is not { } view || !IsCurrent(view) || view.Scope.ItemKey is not { } key) return;
            double duration = view.Player.NaturalDuration.TotalSeconds;
            _editing = true;
            view.Policy.Rebind();
            UpdateLearning(view, view.Player.Position.TotalSeconds, duration, blocked: true);
            SmartSkipEditor.Open(_edit, view.Scope.SeasonKey, key, view.Scope.Series, view.Draft,
                view.Learning?.Suggestion,
                () => view.Player.Position.TotalSeconds, duration,
                () => IsCurrent(view) && Math.Abs(view.Player.NaturalDuration.TotalSeconds - duration) < 1,
                () => _editing = false);
        }
    }
}
