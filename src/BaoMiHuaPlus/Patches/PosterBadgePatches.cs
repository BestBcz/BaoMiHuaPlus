using System.ComponentModel;
using System.Runtime.CompilerServices;
using BaoMiHuaPlus.Services;
using Filmly.Controls;
using Filmly.Helpers;
using HarmonyLib;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BaoMiHuaPlus.Patches;

internal static class PosterBadgePatches
{
    private static readonly ConditionalWeakTable<UserControl, Card> Live = new();
    private static readonly ConditionalWeakTable<ListViewBase, object> Watched = new();

    // Some compiled templates bind straight to the item and leave DataContext
    // and Content empty. The container mapping is valid even in those grids.
    private static ImageFileInfo? CurrentItem(UserControl view)
    {
        for (DependencyObject? parent = view; parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not SelectorItem slot) continue;
            if (ItemsControl.ItemsControlFromItemContainer(slot) is not ListViewBase list) break;
            if (!ReferenceEquals(slot.ContentTemplateRoot, view)) break;
            Watched.GetValue(list, static owner =>
            {
                owner.ContainerContentChanging += ContainerChanged;
                return new object();
            });
            return list.ItemFromContainer(slot) as ImageFileInfo;
        }
        return view.DataContext as ImageFileInfo;
    }

    private static void ContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not UserControl view || !Live.TryGetValue(view, out var card)) return;
        if (args.InRecycleQueue) card.Reset();
        // The host can already have advanced Phase by registering its callback.
        else card.Bind(args.Item as ImageFileInfo);
    }

    internal static void Install(Harmony harmony)
    {
        PosterAlbumPatches.Install(harmony);
        foreach (var type in new[] { typeof(FilmGridViewItem), typeof(MediaGridViewItem) })
            PatchGroup.Install(harmony, typeof(PosterBadgePatches), "poster_badge_" + type.Name,
                "海报角标 " + type.Name, group =>
                {
                    group.Add(AccessTools.Constructor(type, Type.EmptyTypes), postfix: nameof(AfterCreate));
                });
    }

    internal static void Refresh()
    {
        foreach (var pair in Live) pair.Value.Refresh();
    }

    private static void AfterCreate(UserControl __instance)
    {
        try
        {
            // The WinRT delegates must not retain a recycled control via its Card.
            __instance.Loaded += static (sender, _) =>
            {
                if (sender is not UserControl view) return;
                Live.GetValue(view, static control => new Card(control)).Bind();
            };
            __instance.Unloaded += static (sender, _) =>
            {
                if (sender is not UserControl view || !Live.TryGetValue(view, out var card)) return;
                Live.Remove(view);
                card.Reset();
            };
            __instance.DataContextChanged += static (sender, _) =>
            {
                if (sender is UserControl view && Live.TryGetValue(view, out var card)) card.Bind();
            };
            // Nested Base_File_Info can change in place without a notification.
            __instance.PointerEntered += static (sender, _) =>
            {
                if (sender is UserControl view && Live.TryGetValue(view, out var card)) card.Schedule();
            };
            __instance.EffectiveViewportChanged += static (sender, args) =>
            {
                if (sender is UserControl view && Live.TryGetValue(view, out var card))
                    card.ViewportChanged(args.EffectiveViewport);
            };
        }
        catch (Exception ex) { ModLog.Warn($"Poster badge unavailable ({ex.GetType().Name})"); }
    }

    // TVSeriesImageFileInfo inherits FilmImageFileInfo. A file linked to a series
    // does not tell us how much of the series has been watched.
    private static bool SingleFile(ImageFileInfo item) => item switch
    {
        TVSeriesImageFileInfo => false,
        FilmImageFileInfo => true,
        RecentPlayImageFileInfo recent => recent.MediaType == EmMediaType.EmMediaType_FILM ||
            (recent.MediaType == EmMediaType.EmMediaType_TVEPISODE && recent.EpisodeIndex > 0),
        EmbyImageFileInfo emby => emby.MediaType == EmMediaType.EmMediaType_FILM,
        JellyfinImageFileInfo jelly => jelly.MediaType == EmMediaType.EmMediaType_FILM,
        FnosImageFileInfo fnos => fnos.MediaType == EmMediaType.EmMediaType_FILM,
        UgreenImageFileInfo ugreen => ugreen.MediaType == EmMediaType.EmMediaType_FILM,
        ZspaceImageFileInfo zspace => zspace.MediaType == EmMediaType.EmMediaType_FILM,
        _ => false
    };

    private sealed class Card(UserControl view)
    {
        private readonly DispatcherQueue _dispatcher = view.DispatcherQueue;
        private ImageFileInfo? _item;
        private Grid? _root;
        private Border? _badge;
        private Border? _progress;
        private ToolTip? _tip;
        private PosterFacts.RenderKey? _last;
        private CancellationTokenSource? _lookup;
        private PosterData? _detail;
        private long _retryAfter;
        private bool? _visible;
        private int _queued;

        internal void Refresh()
        {
            if (_dispatcher.HasThreadAccess) Bind();
            else _dispatcher.TryEnqueue(() =>
            {
                if (Live.TryGetValue(view, out var card) && ReferenceEquals(card, this)) Bind();
            });
        }

        internal void Bind(ImageFileInfo? incoming = null)
        {
            if (incoming != null && ReferenceEquals(incoming, _item)) { Schedule(); return; }
            Reset();
            try
            {
                if (ModConfig.Current.PosterWall is { ShowQuality: false, ShowProgress: false, ShowFileInfo: false }) return;
                _item = incoming ?? CurrentItem(view);
                if (_item == null) return;
                _item.PropertyChanged += OnChanged;
                Schedule();
            }
            catch (Exception ex) { ModLog.Warn($"Poster binding unavailable ({ex.GetType().Name})"); }
        }

        internal void Reset()
        {
            _lookup?.Cancel();
            _lookup?.Dispose();
            _lookup = null;
            _detail = null;
            _retryAfter = 0;
            if (_item != null) _item.PropertyChanged -= OnChanged;
            _item = null;
            Clear();
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs args) => Schedule();

        internal void ViewportChanged(Windows.Foundation.Rect rect)
        {
            bool visible = rect.Right > 0 && rect.Bottom > 0 &&
                rect.Left < view.ActualWidth && rect.Top < view.ActualHeight;
            if (_visible == visible) return;
            _visible = visible;
            if (visible) Schedule();
        }

        private bool OnScreen()
        {
            if (_visible == false || !view.IsLoaded || view.Visibility != Visibility.Visible ||
                view.ActualWidth <= 0 || view.ActualHeight <= 0 || view.XamlRoot?.Content is not FrameworkElement root)
                return false;
            var point = view.TransformToVisual(root).TransformPoint(default);
            return point.X < root.ActualWidth && point.Y < root.ActualHeight &&
                point.X + view.ActualWidth > 0 && point.Y + view.ActualHeight > 0;
        }

        private async Task LoadDetail(ImageFileInfo item, string? fileId, CancellationToken token)
        {
            try
            {
                bool Visible() => !token.IsCancellationRequested && OnScreen() && ReferenceEquals(item, CurrentItem(view));
                var result = await PosterDetails.Find(item.ImageTmdbId, item is TVSeriesImageFileInfo, fileId, Visible, token);
                if (token.IsCancellationRequested || !ReferenceEquals(_item, item)) return;
                // A later hover or scroll can retry incomplete/failed responses.
                // No timer or polling is needed while the wall is idle.
                if (result != null || OnScreen())
                    _retryAfter = Environment.TickCount64 + PosterDetails.CacheMilliseconds;
                if (result != null)
                {
                    _detail = result;
                    Schedule();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { ModLog.Warn($"Poster details unavailable ({ex.GetType().Name})"); }
            finally
            {
                if (_lookup?.Token == token)
                {
                    _lookup.Dispose();
                    _lookup = null;
                }
            }
        }

        internal void Schedule()
        {
            if (_item == null || Interlocked.Exchange(ref _queued, 1) != 0) return;
            if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Render))
                Interlocked.Exchange(ref _queued, 0);
        }

        private void Clear()
        {
            _last = null;
            try
            {
                if (_root != null && _badge != null) _root.Children.Remove(_badge);
                if (_root != null && _progress != null) _root.Children.Remove(_progress);
                if (_tip != null && ReferenceEquals(view.ReadLocalValue(ToolTipService.ToolTipProperty), _tip))
                    view.ClearValue(ToolTipService.ToolTipProperty);
            }
            catch (Exception ex) { ModLog.Warn($"Poster cleanup skipped ({ex.GetType().Name})"); }
            _tip = null;
            _root = null;
            _badge = null;
            _progress = null;
        }

        // In both 1.2.6 templates row 0 holds the poster, followed by the title.
        // Leave the host's rating visible at bottom right.
        private void UpdateBadge(ref Border? badge, Grid? root, string text, bool progress)
        {
            if (badge != null && (text.Length == 0 || !ReferenceEquals(root, _root) ||
                !ReferenceEquals(badge.Parent, root)))
            {
                _root?.Children.Remove(badge);
                badge = null;
            }
            if (root == null || text.Length == 0) return;
            if (badge?.Child is TextBlock label)
            {
                if (label.Text != text) label.Text = text;
                return;
            }
            badge = new Border
            {
                IsHitTestVisible = false,
                HorizontalAlignment = progress ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = progress ? VerticalAlignment.Bottom : VerticalAlignment.Top,
                Margin = new Thickness(5), Padding = new Thickness(5, 2, 5, 2),
                Background = new SolidColorBrush(Color.FromArgb(210, 16, 23, 32)),
                CornerRadius = new CornerRadius(4),
                Child = new TextBlock
                {
                    Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold,
                    TextAlignment = TextAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 247, 250, 255))
                }
            };
            Grid.SetColumnSpan(badge, Math.Max(1, root.ColumnDefinitions.Count));
            Canvas.SetZIndex(badge, progress ? 21 : 20);
            root.Children.Add(badge);
        }

        private void Render()
        {
            Interlocked.Exchange(ref _queued, 0);
            try
            {
                // Resolve the current data again after dispatch. A recycled slot
                // must not display the previous film's progress or tooltip.
                if (_item == null || !view.IsLoaded || !ReferenceEquals(_item, CurrentItem(view))) return;
                var settings = ModConfig.Current.PosterWall;
                var data = PosterData.Resolve(_item.Base_File_Info, PosterAlbumPatches.Get(_item), _detail);
                var file = data.File;
                bool single = SingleFile(_item);
                var root = view.Content as Grid ?? (view.Content as Border)?.Child as Grid;
                var local = view.ReadLocalValue(ToolTipService.ToolTipProperty);
                if (_tip != null && !ReferenceEquals(local, _tip))
                {
                    _tip = null;
                    _last = null;
                }
                bool available = _tip != null || (local == DependencyProperty.UnsetValue &&
                    ToolTipService.GetToolTip(view) == null);
                if (_lookup == null && Environment.TickCount64 >= _retryAfter && _item is FilmImageFileInfo &&
                    data.NeedsDetail(!single, settings, available) && OnScreen())
                {
                    _lookup = new();
                    _ = LoadDetail(_item, data.FileId, _lookup.Token);
                }
                var key = PosterFacts.Key(file, settings, single, available, data.LastEpisode, data.Tags);
                if (key == _last && ReferenceEquals(root, _root) &&
                    (_badge == null || ReferenceEquals(_badge.Parent, root)) &&
                    (_progress == null || ReferenceEquals(_progress.Parent, root))) return;
                string details = key.Details ? PosterFacts.Describe(file, data.Tags) : "";
                if (details.Length > 0 && !single) details = "关联文件 · " + details;
                // A progress change should not tear down the existing controls.
                // Never overwrite a tooltip or binding supplied by the host.
                if (details.Length == 0 && _tip != null)
                {
                    view.ClearValue(ToolTipService.ToolTipProperty);
                    _tip = null;
                }
                else if (details.Length > 0 && _tip == null)
                {
                    _tip = new ToolTip { Content = details };
                    ToolTipService.SetToolTip(view, _tip);
                }
                else if (_tip != null && _tip.Content as string != details) _tip.Content = details;
                UpdateBadge(ref _badge, root, PosterFacts.QualityBadge(file, key), progress: false);
                UpdateBadge(ref _progress, root, key.Progress ? PosterFacts.Progress(file) : key.Episode ?? "", progress: true);
                _root = root;
                _last = key;
            }
            catch (Exception ex)
            {
                Clear();
                ModLog.Warn($"Poster badge skipped ({ex.GetType().Name})");
            }
        }
    }
}
