using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using BaoMiHuaPlus.Services;
using Filmly.Controls;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BaoMiHuaPlus.Patches;

internal static class PosterLayoutPatches
{
    private static readonly ConditionalWeakTable<Page, Layout> Active = new();

    internal static void Install(Harmony harmony)
    {
        foreach (var type in new[] { typeof(FilmPage), typeof(TVSeriesPage) })
        {
            PatchGroup.Install(harmony, typeof(PosterLayoutPatches), "poster_layout_" + type.Name,
                type == typeof(FilmPage) ? "电影海报布局" : "剧集海报布局", group =>
                {
                    _ = GridField(type);
                    var width = type.GetProperty(nameof(FilmPage.ItemSizeWidth));
                    if (width?.PropertyType != typeof(double) || !width.CanWrite)
                        throw new MissingMemberException(type.Name, nameof(FilmPage.ItemSizeWidth));
                    group.Add(AccessTools.Constructor(type, Type.EmptyTypes), postfix: nameof(Created));
                });
        }
    }

    private static FieldInfo GridField(Type type) => type
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
        .Single(field => field.FieldType == typeof(GridView));

    private static void Created(Page __instance)
    {
        __instance.Loaded += Loaded;
        __instance.Unloaded += Unloaded;
    }

    private static void Loaded(object sender, RoutedEventArgs args)
    {
        try
        {
            if (sender is not Page page || Active.TryGetValue(page, out _) ||
                GridField(page.GetType()).GetValue(page) is not GridView grid) return;
            var layout = new Layout(page, grid);
            Active.Add(page, layout);
            layout.Attach();
        }
        catch (Exception ex) { ModLog.Warn($"Poster layout attach failed ({ex.GetType().Name})"); }
    }

    private static void Unloaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Page page || !Active.TryGetValue(page, out var layout)) return;
        Active.Remove(page);
        layout.Detach();
    }

    internal static void Refresh()
    {
        foreach (var entry in Active) entry.Value.Schedule();
    }

    internal readonly record struct Plan(double Width, int Columns);

    // Width is the content width. Each item also needs two half-gaps.
    // The native width setter calculates the new image height and preserves the caption area.
    internal static Plan? Resolve(PosterWallSettings settings, double viewport, double nativeWidth, double nativeGap)
    {
        if ((settings.PosterWidth == 0 && settings.Columns == 0 && settings.Gap == -1) ||
            !double.IsFinite(viewport) || viewport < 1 || !double.IsFinite(nativeWidth) || nativeWidth <= 0)
            return null;
        double gap = settings.Gap >= 0 ? settings.Gap : nativeGap;
        if (!double.IsFinite(gap) || gap < 0 || gap >= viewport) return null;
        if (settings.Columns > 0)
        {
            int count = (int)Math.Clamp(Math.Floor(viewport / (100 + gap)), 1, settings.Columns);
            return new(Math.Max(1, Math.Floor(viewport / count - gap)), count);
        }
        double target = settings.PosterWidth > 0 ? settings.PosterWidth : nativeWidth;
        return new(Math.Min(target, Math.Max(1, Math.Floor(viewport - gap))), 0);
    }

    // A local property override is reversible even when the original value came from a style.
    private sealed class Override(FrameworkElement owner, DependencyProperty property)
    {
        private readonly object _original = owner.ReadLocalValue(property);
        private object? _applied;

        internal void Set(object value)
        {
            if (Equals(owner.GetValue(property), value)) return;
            owner.SetValue(property, value);
            _applied = value;
        }

        internal void Restore()
        {
            if (_applied == null || !Equals(owner.GetValue(property), _applied)) return;
            if (_original == DependencyProperty.UnsetValue) owner.ClearValue(property);
            else owner.SetValue(property, _original);
        }
    }

    private sealed class Layout(Page page, GridView grid)
    {
        private readonly Dictionary<FrameworkElement, Override> _margins = [];
        private Override? _columns;
        private ItemsWrapGrid? _panel;
        private double? _nativeWidth, _requestedWidth, _appliedWidth;
        private bool _queued, _applying, _detached;

        private double Width
        {
            get => page is FilmPage film ? film.ItemSizeWidth : ((TVSeriesPage)page).ItemSizeWidth;
            set
            {
                if (page is FilmPage film) film.ItemSizeWidth = value;
                else ((TVSeriesPage)page).ItemSizeWidth = value;
            }
        }

        internal void Attach()
        {
            grid.SizeChanged += Resized;
            grid.ContainerContentChanging += ContainerChanged;
            if (page is FilmPage film) film.PropertyChanged += Changed;
            else ((TVSeriesPage)page).PropertyChanged += Changed;
            Schedule();
        }

        internal void Detach()
        {
            _detached = true;
            grid.SizeChanged -= Resized;
            grid.ContainerContentChanging -= ContainerChanged;
            if (page is FilmPage film) film.PropertyChanged -= Changed;
            else ((TVSeriesPage)page).PropertyChanged -= Changed;
            Restore();
        }

        private void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (_applying || args.PropertyName != nameof(FilmPage.ItemSizeWidth)) return;
            _nativeWidth = _requestedWidth = _appliedWidth = null;
            Schedule();
        }

        private void Resized(object sender, SizeChangedEventArgs args)
        {
            if (args.NewSize.Width != args.PreviousSize.Width) Schedule();
        }

        private void ContainerChanged(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue || _applying) return;
            if (ModConfig.Current.PosterWall.Gap >= 0 || _panel != grid.ItemsPanelRoot) Schedule();
        }

        internal void Schedule()
        {
            if (_queued || _detached) return;
            if (_panel == null && ModConfig.Current.PosterWall is { PosterWidth: 0, Columns: 0, Gap: -1 }) return;
            _queued = grid.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                _queued = false;
                if (_detached || !page.IsLoaded) return;
                _applying = true;
                try { Apply(); }
                catch (Exception ex)
                {
                    Restore();
                    ModLog.Warn($"Poster layout skipped ({ex.GetType().Name})");
                }
                finally { _applying = false; }
            });
        }

        private void Apply()
        {
            if (grid.ItemsPanelRoot is not ItemsWrapGrid panel || panel.Orientation != Orientation.Horizontal)
            {
                Restore();
                return;
            }
            if (panel != _panel)
            {
                Restore();
                _panel = panel;
            }
            var settings = ModConfig.Current.PosterWall;
            double available = grid.ActualWidth - grid.Padding.Left - grid.Padding.Right;
            if (panel.ActualWidth > 0) available = Math.Min(available, panel.ActualWidth);
            double gap = page.Resources.TryGetValue("GridViewItemMargin", out var raw) && raw is Thickness margin
                ? margin.Left + margin.Right : 0;
            _nativeWidth ??= Width;
            if (Resolve(settings, available, _nativeWidth.Value, gap) is not { } plan)
            {
                Restore();
                return;
            }

            if (plan.Columns > 0 && panel.GetBindingExpression(ItemsWrapGrid.MaximumRowsOrColumnsProperty) == null)
            {
                _columns ??= new Override(panel, ItemsWrapGrid.MaximumRowsOrColumnsProperty);
                _columns.Set(plan.Columns);
            }
            else
            {
                _columns?.Restore();
                _columns = null;
            }
            ApplyMargins(panel, settings.Gap);
            // The host can cap the width. Do not keep assigning a capped value
            // every time another row is realized during scrolling.
            if (Width != plan.Width && (_requestedWidth != plan.Width || _appliedWidth != Width))
                Width = plan.Width;
            _requestedWidth = plan.Width;
            _appliedWidth = Width;
        }

        private void ApplyMargins(ItemsWrapGrid panel, int gap)
        {
            if (gap < 0 && _margins.Count == 0) return;
            // Only realized containers are visited. Templates can be recycled as the user scrolls.
            var current = new HashSet<FrameworkElement>();
            if (gap >= 0)
            {
                foreach (var container in panel.Children.OfType<GridViewItem>())
                {
                    var poster = container.ContentTemplateRoot as FilmGridViewItem;
                    FrameworkElement target = poster != null && (_margins.ContainsKey(poster) ||
                        !poster.Margin.Equals(default(Thickness))) ? poster : container;
                    if (target.GetBindingExpression(FrameworkElement.MarginProperty) != null) continue;
                    current.Add(target);
                    if (!_margins.TryGetValue(target, out var entry))
                        _margins[target] = entry = new Override(target, FrameworkElement.MarginProperty);
                    entry.Set(new Thickness(gap / 2.0));
                }
            }
            foreach (var stale in _margins.Keys.Where(k => !current.Contains(k)).ToArray())
            {
                _margins[stale].Restore();
                _margins.Remove(stale);
            }
        }

        private void Restore()
        {
            static void Undo(Override? entry)
            {
                try { entry?.Restore(); }
                catch (Exception ex) { ModLog.Warn($"Poster style reset failed ({ex.GetType().Name})"); }
            }
            Undo(_columns);
            foreach (var margin in _margins.Values) Undo(margin);
            try
            {
                if (_nativeWidth is double width && _appliedWidth == Width) Width = width;
            }
            catch (Exception ex) { ModLog.Warn($"Poster layout reset failed ({ex.GetType().Name})"); }
            _margins.Clear();
            _columns = null;
            _panel = null;
            _nativeWidth = _requestedWidth = _appliedWidth = null;
        }
    }
}
