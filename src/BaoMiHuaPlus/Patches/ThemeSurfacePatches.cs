using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using BaoMiHuaPlus.Services;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation.Collections;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace BaoMiHuaPlus.Patches;

// 1.2.6 uses fixed light colors on these four native pages. Never recolor a shared app brush.
internal static class ThemeSurfacePatches
{
    internal enum Surface { Shell, Settings, Detail }

    public static void Install(Harmony harmony)
    {
        foreach (var type in new[] { typeof(ShellPage), typeof(SettingsPage), typeof(FilmVideoDetailPage), typeof(TVSeriesVideoDetailPage) })
        {
            PatchGroup.Install(harmony, typeof(ThemeSurfacePatches), "theme_" + type.Name, "深色适配 " + type.Name, group =>
            {
                var ctor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).Single();
                group.Add(ctor, postfix: nameof(AfterCreate));
            });
        }
    }

    private static void AfterCreate(Page __instance)
    {
        try
        {
            Attach(__instance, __instance switch
            {
                ShellPage => Surface.Shell,
                SettingsPage => Surface.Settings,
                _ => Surface.Detail
            });
        }
        catch (Exception ex) { ModLog.Warn($"Theme attach failed: {ex.Message}"); }
    }

    internal static void Attach(Page page, Surface surface)
    {
        var state = new Overrides(surface);
        page.Loaded += (sender, _) => state.Refresh((Page)sender);
        page.ActualThemeChanged += (sender, _) => state.Refresh((Page)sender);
        page.Unloaded += (_, _) => state.Restore();
    }

    private sealed class Overrides(Surface surface)
    {
        private readonly List<Action> _undo = [];
        private readonly HashSet<FrameworkElement> _watched = [];
        private int _generation;
        private bool _queued;
        private Action? _cancelLayout;
        private static Color Rgb(byte r, byte g, byte b, byte a = 255) => Color.FromArgb(a, r, g, b);

        private static Color DetailBackground(byte alpha = 255) => Rgb(35, 40, 46, alpha);

        // Retain native style and template bindings when returning to light mode.
        private void Set(DependencyObject element, DependencyProperty property, object value)
        {
            if (element is FrameworkElement view && view.GetBindingExpression(property) != null) return;
            var old = element.ReadLocalValue(property);
            element.SetValue(property, value);
            _undo.Add(() =>
            {
                if (!Equals(element.GetValue(property), value)) return;
                if (old == DependencyProperty.UnsetValue) element.ClearValue(property);
                else element.SetValue(property, old);
            });
        }

        internal void Restore()
        {
            _generation++;
            _queued = false;
            _cancelLayout?.Invoke();
            _cancelLayout = null;
            for (int i = _undo.Count - 1; i >= 0; i--)
                try { _undo[i](); } catch { }
            _undo.Clear();
            _watched.Clear();
        }

        internal void Refresh(Page page)
        {
            Restore();
            if (page.IsLoaded && page.ActualTheme == ElementTheme.Dark) Schedule(page);
        }

        private void Schedule(Page page)
        {
            if (_queued) return;
            int generation = _generation;
            _queued = page.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (generation != _generation) return;
                _queued = false;
                try
                {
                    if (!page.IsLoaded || page.ActualTheme != ElementTheme.Dark || new AccessibilitySettings().HighContrast) return;
                    Visit(page, page);
                }
                catch (Exception ex)
                {
                    Restore();
                    ModLog.Warn($"Theme {surface} skipped: {ex.Message}");
                }
            });
        }

        // The host initially collapses the detail content. Only after layout are the
        // cover and the new item templates present in the visual tree.
        private void AfterLayout(Page page)
        {
            if (_cancelLayout != null) return;
            void Ready(object? sender, object args)
            {
                page.LayoutUpdated -= Ready;
                _cancelLayout = null;
                Schedule(page);
            }
            page.LayoutUpdated += Ready;
            _cancelLayout = () => page.LayoutUpdated -= Ready;
        }

        private void WatchDetail(Page page, FrameworkElement element, DependencyProperty property)
        {
            if (!_watched.Add(element)) return;
            void Resized(object sender, SizeChangedEventArgs args)
            {
                if (args.PreviousSize.Width == 0 || args.PreviousSize.Height == 0) Schedule(page);
            }
            void ItemsChanged(IObservableVector<object> sender, IVectorChangedEventArgs args) => AfterLayout(page);
            var token = element.RegisterPropertyChangedCallback(property, (_, _) => AfterLayout(page));
            element.SizeChanged += Resized;
            var items = (element as ItemsControl)?.Items;
            if (items != null) items.VectorChanged += ItemsChanged;
            _undo.Add(() =>
            {
                element.UnregisterPropertyChangedCallback(property, token);
                element.SizeChanged -= Resized;
                if (items != null) items.VectorChanged -= ItemsChanged;
            });
        }

        private void Visit(Page page, DependencyObject node, bool seasonTabs = false)
        {
            if (node is Frame or ContentDialog or ScrollBar || node is FrameworkElement { Name: "BaoMiHuaPlusSettingsPanel" }) return;
            if (surface == Surface.Shell)
            {
                if (node is ImageIcon { Source: SvgImageSource { UriSource: { } uri } } icon
                    && uri.Scheme == "ms-appx" && uri.AbsolutePath.StartsWith("/Assets/shellpage/", StringComparison.OrdinalIgnoreCase)
                    && _watched.Add(icon)) _ = TintIconAsync(icon, uri, _generation);
                if (node is AutoSuggestBox { Name: "NavViewSearchBox" } search)
                {
                    Set(search, Control.BackgroundProperty, new SolidColorBrush(Rgb(48, 55, 64)));
                    Set(search, Control.ForegroundProperty, new SolidColorBrush(Rgb(241, 244, 248)));
                }
            }
            else if (surface == Surface.Detail)
            {
                if (node is ScrollViewer { Name: "PageScrollViewer" } scroll)
                {
                    WatchDetail(page, scroll, UIElement.VisibilityProperty);
                    if (Light(scroll.Background))
                        Set(scroll, Control.BackgroundProperty, new SolidColorBrush(DetailBackground()));
                }
                if (node is ItemsControl items)
                {
                    seasonTabs |= items.Name == "SeasonTabItemsControl";
                    WatchDetail(page, items, ItemsControl.ItemsSourceProperty);
                }
                if (node is Image { Source: BitmapImage { UriSource: { } more } } image &&
                    more.Scheme == "ms-appx" && more.AbsolutePath.Equals("/Assets/Icons/film-info-more-bg-light.png", StringComparison.OrdinalIgnoreCase))
                    StyleDescriptionLink(image);
                if (node is Grid grid)
                {
                    if (grid.Background is LinearGradientBrush gradient &&
                        gradient.GradientStops.Any(s => s.Color is { R: 249, G: 249, B: 249 }))
                    {
                        var fade = new LinearGradientBrush { StartPoint = gradient.StartPoint, EndPoint = gradient.EndPoint };
                        foreach (var stop in gradient.GradientStops)
                        {
                            // Keep light titles legible even on a bright poster.
                            if (stop.Offset == 1 && stop.Color.A == 255 && fade.GradientStops.Count == 1)
                                fade.GradientStops.Add(new GradientStop { Offset = 0.65, Color = DetailBackground(218) });
                            fade.GradientStops.Add(new GradientStop { Offset = stop.Offset, Color = DetailBackground(stop.Color.A) });
                        }
                        Set(grid, Panel.BackgroundProperty, fade);
                    }
                    else if (grid.Background is SolidColorBrush { Color: { R: 249, G: 249, B: 249, A: 255 } })
                        Set(grid, Panel.BackgroundProperty, new SolidColorBrush(DetailBackground()));
                }
                if (node is Border border)
                {
                    if (Dim(border.Background) && (border.Height == 1 || border.Width == 1))
                        Set(border, Border.BackgroundProperty, new SolidColorBrush(Rgb(255, 255, 255, 44)));
                    if (seasonTabs && border.Height == 3 && Dim(border.Background))
                        Set(border, Border.BackgroundProperty, new SolidColorBrush(Rgb(145, 190, 255)));
                }
                if (seasonTabs && node is Button tab && Dim(tab.Foreground))
                    Set(tab, Control.ForegroundProperty, new SolidColorBrush(Rgb(241, 244, 248)));
            }

            if (node is Button button)
            {
                bool arrow = surface == Surface.Detail && button.Content is Image &&
                    button.Name.EndsWith("SwitchArrow", StringComparison.Ordinal);
                if (arrow)
                {
                    Set(button, Control.PaddingProperty, new Thickness(0));
                    Set(button, ContentControl.ContentProperty, new FontIcon
                    {
                        Glyph = button.Name.StartsWith("Left", StringComparison.Ordinal) ? "\uE76B" : "\uE76C",
                        FontSize = 12
                    });
                }
                if (arrow || Light(button.Background))
                    Set(button, Control.BackgroundProperty, new SolidColorBrush(Rgb(61, 69, 79)));
            }
            if (node is TextBlock text && Dim(text.Foreground))
                Set(text, TextBlock.ForegroundProperty, new SolidColorBrush(Rgb(207, 214, 223)));
            if (node is FontIcon glyph && Dim(glyph.Foreground))
                Set(glyph, IconElement.ForegroundProperty, new SolidColorBrush(Rgb(207, 214, 223)));

            for (int i = 0, count = VisualTreeHelper.GetChildrenCount(node); i < count; i++)
                Visit(page, VisualTreeHelper.GetChild(node, i), seasonTabs);
        }

        private void StyleDescriptionLink(Image image)
        {
            // The native "more" link sits on top of a 48x16 white bitmap.
            // Replace just the mask, retaining its visibility binding and the link's click handler.
            var mask = new WriteableBitmap(48, 16);
            var row = new byte[mask.PixelWidth * 4];
            var color = DetailBackground();
            for (int x = 0; x < mask.PixelWidth; x++)
            {
                // Premultiplied BGRA. Leave a 16-pixel fade before the opaque link.
                int a = Math.Min(255, x * 255 / 16);
                row[x * 4] = (byte)(color.B * a / 255);
                row[x * 4 + 1] = (byte)(color.G * a / 255);
                row[x * 4 + 2] = (byte)(color.R * a / 255);
                row[x * 4 + 3] = (byte)a;
            }
            using (var stream = mask.PixelBuffer.AsStream())
                for (int y = 0; y < mask.PixelHeight; y++) stream.Write(row);
            Set(image, Image.SourceProperty, mask);
            if (VisualTreeHelper.GetParent(image) is not Panel panel) return;
            foreach (var link in panel.Children.OfType<TextBlock>().SelectMany(text => text.Inlines.OfType<Hyperlink>()))
                Set(link, TextElement.ForegroundProperty, new SolidColorBrush(Rgb(145, 190, 255)));
        }

        private static bool Light(Brush? brush) => brush is SolidColorBrush { Color: { A: >= 160, R: >= 235, G: >= 235, B: >= 235 } };
        private static bool Dim(Brush? brush) => brush is SolidColorBrush { Color: { A: > 0, R: <= 90, G: <= 90, B: <= 90 } };

        private async Task TintIconAsync(ImageIcon icon, Uri uri, int generation)
        {
            try
            {
                string name = Path.GetFileName(uri.AbsolutePath);
                if (name is not ("shellpage-cartoon.svg" or "shellpage-documentary.svg" or "shellpage-music.svg" or "shellpage-tvshow.svg")) return;
                string path = Path.Combine(AppContext.BaseDirectory, "Assets", "shellpage", name);
                var svg = await File.ReadAllTextAsync(path);
                using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                    svg.Replace("#09090A", "#EDF0F4", StringComparison.OrdinalIgnoreCase))).AsRandomAccessStream();
                var source = new SvgImageSource();
                if (await source.SetSourceAsync(stream) == SvgImageSourceLoadStatus.Success && generation == _generation)
                    Set(icon, ImageIcon.SourceProperty, source);
            }
            catch (Exception ex) { ModLog.Warn($"Theme icon skipped: {ex.Message}"); }
        }
    }
}
