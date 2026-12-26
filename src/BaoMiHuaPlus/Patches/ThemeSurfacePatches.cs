using System.Reflection;
using BaoMiHuaPlus.Services;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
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
        private static Color Rgb(byte r, byte g, byte b, byte a = 255) => Color.FromArgb(a, r, g, b);

        // Retain native style and template bindings when returning to light mode.
        private void Set(FrameworkElement element, DependencyProperty property, object value)
        {
            if (element.GetBindingExpression(property) != null) return;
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

        private void Visit(Page page, DependencyObject node)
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
                if (node is ScrollViewer { Name: "PageScrollViewer" } scroll && Light(scroll.Background))
                    Set(scroll, Control.BackgroundProperty, new SolidColorBrush(Rgb(35, 40, 46)));
                if (node is Grid grid)
                {
                    if (grid.Background is LinearGradientBrush gradient &&
                        gradient.GradientStops.Any(s => s.Color is { R: 249, G: 249, B: 249 }))
                    {
                        var fade = new LinearGradientBrush { StartPoint = gradient.StartPoint, EndPoint = gradient.EndPoint };
                        foreach (var stop in gradient.GradientStops)
                            fade.GradientStops.Add(new GradientStop { Offset = stop.Offset, Color = Rgb(35, 40, 46, stop.Color.A) });
                        Set(grid, Panel.BackgroundProperty, fade);
                    }
                    else if (grid.Background is SolidColorBrush { Color: { R: 249, G: 249, B: 249, A: 255 } })
                        Set(grid, Panel.BackgroundProperty, new SolidColorBrush(Rgb(35, 40, 46)));
                }
                if (node is Border separator && Dim(separator.Background) && (separator.Height == 1 || separator.Width == 1))
                    Set(separator, Border.BackgroundProperty, new SolidColorBrush(Rgb(255, 255, 255, 44)));
                if (node is ListBox list && _watched.Add(list))
                {
                    void Changed(object sender, SizeChangedEventArgs args) => Schedule(page);
                    list.SizeChanged += Changed;
                    var token = list.RegisterPropertyChangedCallback(ItemsControl.ItemsSourceProperty, (_, _) => Schedule(page));
                    _undo.Add(() =>
                    {
                        list.SizeChanged -= Changed;
                        list.UnregisterPropertyChangedCallback(ItemsControl.ItemsSourceProperty, token);
                    });
                }
            }

            if (node is Button button && Light(button.Background))
            {
                if (button.Name.EndsWith("SwitchArrow", StringComparison.Ordinal) && button.Content is Image)
                    Set(button, ContentControl.ContentProperty, new FontIcon
                    {
                        Glyph = button.Name.StartsWith("Left", StringComparison.Ordinal) ? "\uE76B" : "\uE76C",
                        FontSize = 11
                    });
                Set(button, Control.BackgroundProperty, new SolidColorBrush(Rgb(61, 69, 79)));
            }
            if (node is TextBlock text && Dim(text.Foreground))
                Set(text, TextBlock.ForegroundProperty, new SolidColorBrush(Rgb(207, 214, 223)));
            if (node is FontIcon glyph && Dim(glyph.Foreground))
                Set(glyph, IconElement.ForegroundProperty, new SolidColorBrush(Rgb(207, 214, 223)));

            for (int i = 0, count = VisualTreeHelper.GetChildrenCount(node); i < count; i++)
                Visit(page, VisualTreeHelper.GetChild(node, i));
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
