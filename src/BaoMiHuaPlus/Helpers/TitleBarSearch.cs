using BaoMiHuaPlus.Patches;
using Filmly.Views;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Graphics;

namespace BaoMiHuaPlus.Helpers;

// Reuse the bound AutoSuggestBox. Its original owner keeps the native Ctrl+F accelerator.
internal sealed class TitleBarSearch
{
    private const double MinimumWidth = 840;
    private const NonClientRegionKind Caption = NonClientRegionKind.Caption;
    private readonly ShellPage _shell;
    private readonly AutoSuggestBox _box;
    private readonly Grid _title, _slot;
    private readonly NavigationViewItem _item;
    private readonly NavigationViewItem? _spacer;
    private readonly NavigationView _navigation;
    private readonly Thickness _margin;
    private readonly int _index;
    private readonly double _height;
    private readonly double _spacerHeight;
    private readonly bool _tabStop;
    private InputNonClientPointerSource? _source;
    private RectInt32[]? _nativeCaption, _splitCaption;
    private XamlRoot? _root;
    private bool _queued, _failed;

    internal static void Attach(ShellPage shell, AutoSuggestBox box)
    {
        if (shell.FindName("TitleBarArea") is Grid title &&
            shell.FindName("NavigationViewControl") is NavigationView navigation &&
            shell.FindName("SearchNavViewItem") is NavigationViewItem { Content: Grid slot } item &&
            slot.Children.Contains(box))
            _ = new TitleBarSearch(shell, box, title, navigation, item, slot);
    }

    private TitleBarSearch(ShellPage shell, AutoSuggestBox box, Grid title, NavigationView navigation,
        NavigationViewItem item, Grid slot)
    {
        _shell = shell;
        _box = box;
        _title = title;
        _navigation = navigation;
        _item = item;
        _spacer = shell.FindName("InvalidViewItem") as NavigationViewItem;
        _spacerHeight = _spacer?.Height ?? double.NaN;
        _slot = slot;
        _margin = box.Margin;
        _index = slot.Children.IndexOf(box);
        _height = item.Height;
        _tabStop = item.IsTabStop;
        shell.Loaded += (_, _) =>
        {
            _root = shell.XamlRoot;
            _root.Changed += RootChanged;
            shell.ViewModel.PropertyChanged += LoginChanged;
            Schedule();
        };
        shell.Unloaded += (_, _) =>
        {
            if (_root != null) _root.Changed -= RootChanged;
            shell.ViewModel.PropertyChanged -= LoginChanged;
            _root = null;
            Restore();
        };
        title.SizeChanged += (_, _) => Schedule();
        box.SizeChanged += (_, _) => Schedule();
        item.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Schedule());
        // The host's x:Bind normally hides the field when the pane collapses.
        box.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (_source != null && box.Visibility != Visibility.Visible) box.Visibility = Visibility.Visible;
        });
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Schedule();
    private void RegionsChanged(InputNonClientPointerSource sender, NonClientRegionsChangedEventArgs args) => Schedule();
    private void LoginChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_shell.ViewModel.IsUserLoggedIn)) Schedule();
    }

    private void Schedule()
    {
        if (_queued || _failed || _root == null) return;
        _queued = _title.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _queued = false;
            try { Update(); }
            catch (Exception ex)
            {
                _failed = true;
                LibrarySearchPatches.Warn(ex);
                Restore();
            }
        });
    }

    private void Update()
    {
        if (_root == null || !_shell.IsLoaded || !_shell.ViewModel.IsUserLoggedIn ||
            _item.Visibility != Visibility.Visible || _title.ActualWidth < MinimumWidth || _title.ActualHeight < 36)
        {
            Restore();
            return;
        }
        double width = Math.Min(440, Math.Round(_title.ActualWidth * .36));
        if (_source == null)
        {
            _source = InputNonClientPointerSource.GetForWindowId(_root.ContentIslandEnvironment.AppWindowId);
            _source.RegionsChanged += RegionsChanged;
            bool focused = _box.FocusState != FocusState.Unfocused;
            _slot.Children.Remove(_box);
            _item.Height = 0;
            if (_spacer != null) _spacer.Height = 0;
            _item.IsTabStop = false;
            _slot.Visibility = Visibility.Collapsed;
            _box.Margin = new Thickness(0);
            _box.HorizontalAlignment = HorizontalAlignment.Center;
            _box.VerticalAlignment = VerticalAlignment.Center;
            _box.Visibility = Visibility.Visible;
            _box.Width = width;
            _title.Children.Add(_box);
            if (focused) _box.Focus(FocusState.Programmatic);
        }
        if (_box.Width != width) _box.Width = width;
        if (!_box.IsLoaded || _box.ActualWidth <= 0 || _box.ActualHeight <= 0) return;
        var bounds = _box.TransformToVisual(null).TransformBounds(new Rect(0, 0, _box.ActualWidth, _box.ActualHeight));
        double scale = _root.RasterizationScale;
        int Pixels(double n) => (int)Math.Round(n * scale);
        SplitCaption(Pixels(bounds.Left), Pixels(bounds.Right), Pixels(bounds.Top + bounds.Height / 2));
    }

    // On resize WinUI can append the new native caption to our last pair.
    // Keep that new caption and discard the stale pair before splitting again.
    private RectInt32[] NativeCaption(RectInt32[] current)
    {
        if (_splitCaption == null) return current;
        var native = current.Except(_splitCaption).ToArray();
        return native.Length > 0 ? native : _nativeCaption!;
    }

    // 1.2.8 calls Window.SetTitleBar. Its explicit caption takes precedence over
    // passthrough rectangles, so leave the search field out of the drag region.
    private void SplitCaption(int left, int right, int centerY)
    {
        var current = _source!.GetRegionRects(Caption);
        if (current == null) return;
        _nativeCaption = NativeCaption(current);
        var regions = new List<RectInt32>();
        foreach (var r in _nativeCaption)
        {
            int end = r.X + r.Width;
            if (r.Y > centerY || r.Y + r.Height <= centerY || end <= left || r.X >= right)
            {
                regions.Add(r);
                continue;
            }
            if (r.X < left) regions.Add(new RectInt32(r.X, r.Y, left - r.X, r.Height));
            if (end > right) regions.Add(new RectInt32(right, r.Y, end - right, r.Height));
        }
        if (regions.Count == 0 || current.SequenceEqual(regions)) return;
        _splitCaption = regions.ToArray();
        _source.SetRegionRects(Caption, _splitCaption);
    }

    private void Restore()
    {
        if (_source == null) return;
        try
        {
            _source.RegionsChanged -= RegionsChanged;
            if (_splitCaption != null && _source.GetRegionRects(Caption) is { Length: > 0 } current)
            {
                var native = NativeCaption(current);
                if (!native.SequenceEqual(current)) _source.SetRegionRects(Caption, native);
            }
        }
        catch (Exception ex) { LibrarySearchPatches.Warn(ex); }
        _source = null;
        _nativeCaption = _splitCaption = null;
        bool focused = _box.FocusState != FocusState.Unfocused;
        _title.Children.Remove(_box);
        _box.Width = double.NaN;
        _box.Margin = _margin;
        _box.HorizontalAlignment = HorizontalAlignment.Stretch;
        _box.VerticalAlignment = VerticalAlignment.Stretch;
        _box.Visibility = _navigation.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        _slot.Visibility = Visibility.Visible;
        _item.Height = _height;
        if (_spacer != null) _spacer.Height = _spacerHeight;
        _item.IsTabStop = _tabStop;
        if (!_slot.Children.Contains(_box)) _slot.Children.Insert(_index, _box);
        if (focused && _navigation.IsPaneOpen) _box.Focus(FocusState.Programmatic);
    }
}
