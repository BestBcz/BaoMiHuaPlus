using System.ComponentModel;
using Filmly.Contracts.Services;
using Filmly.Helpers;
using Filmly.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace BaoMiHuaPlus.Helpers;

internal static class ThemeUiHelper
{
    internal static readonly (string Label, ElementTheme Theme)[] Options =
    [
        ("跟随系统", ElementTheme.Default),
        ("浅色", ElementTheme.Light),
        ("深色", ElementTheme.Dark)
    ];

    public static Grid CreateSelector(SettingsViewModel model, IThemeSelectorService service)
    {
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = "外观主题", FontSize = 14, FontWeight = FontWeights.Medium });
        var status = new TextBlock { Visibility = Visibility.Collapsed, MaxWidth = 135, FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        labels.Children.Add(status);
        row.Children.Add(labels);

        var picker = new ComboBox { Name = "BaoMiHuaPlusTheme", MinWidth = 132, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(picker, "外观主题");
        foreach (var option in Options) picker.Items.Add(option.Label);
        Grid.SetColumn(picker, 1);
        row.Children.Add(picker);

        // Read the requested mode, not ActualTheme. The latter loses the distinction
        // between an explicit choice and the same color selected by Windows.
        void SyncSelection() => picker.SelectedIndex = Array.FindIndex(Options, o => o.Theme == model.ElementTheme);
        void OnThemeChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(model.ElementTheme)) SyncSelection();
        }

        void OnLoaded(object sender, RoutedEventArgs args)
        {
            SyncSelection();
            model.PropertyChanged += OnThemeChanged;
            picker.SelectionChanged += OnSelectionChanged;
        }
        picker.Loaded += OnLoaded;
        picker.Unloaded += (_, _) =>
        {
            model.PropertyChanged -= OnThemeChanged;
            picker.SelectionChanged -= OnSelectionChanged;
        };
        async void OnSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            int index = picker.SelectedIndex;
            if (index < 0 || index >= Options.Length || !picker.IsEnabled) return;
            var theme = Options[index].Theme;
            if (theme == model.ElementTheme) return;

            picker.IsEnabled = false;
            try
            {
                // Keep native bindings in sync and await the host's own persistence operation.
                model.ElementTheme = theme;
                await service.SetThemeAsync(theme);
                status.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                ModLog.Error("Theme switch failed", ex);
                status.Text = "主题切换或保存失败，请重试。";
                status.Visibility = Visibility.Visible;
            }
            finally
            {
                model.ElementTheme = service.Theme;
                SyncSelection();
                picker.IsEnabled = true;
            }
        }
        return row;
    }

    // WinUI popups can inherit the application default instead of the window's override.
    public static async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        var root = dialog.XamlRoot?.Content as FrameworkElement;
        void ApplyTheme(FrameworkElement sender, object args) => dialog.RequestedTheme = sender.ActualTheme;
        if (root != null)
        {
            dialog.RequestedTheme = root.ActualTheme;
            root.ActualThemeChanged += ApplyTheme;
        }
        try
        {
            return await ContentDialogHelper.ShowAsync(dialog, ContentDialogHelper.ConflictBehavior.ReturnNone);
        }
        finally
        {
            if (root != null) root.ActualThemeChanged -= ApplyTheme;
        }
    }
}
