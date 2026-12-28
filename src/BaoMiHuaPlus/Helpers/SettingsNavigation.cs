using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BaoMiHuaPlus.Helpers;

internal static class SettingsNavigation
{
    internal sealed record Section(string Title, string Glyph, StackPanel Content, Action? OnShow = null);

    internal static Grid Create(Brush divider, params Section[] sections)
    {
        var layout = new Grid { RowSpacing = 14, Margin = new Thickness(0, 6, 0, 0) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var list = new ListView
        {
            Name = "BaoMiHuaPlusCategories",
            Width = 150, VerticalAlignment = VerticalAlignment.Top,
            SelectionMode = ListViewSelectionMode.Single, IsTabStop = true
        };
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, "设置分类");
        var compact = new ComboBox
        {
            Name = "BaoMiHuaPlusCategoryPicker", HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(compact, "设置分类");
        foreach (var section in sections)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            label.Children.Add(new FontIcon { Glyph = section.Glyph, FontSize = 16 });
            label.Children.Add(new TextBlock { Text = section.Title, VerticalAlignment = VerticalAlignment.Center });
            var item = new ListViewItem { Content = label };
            AutomationProperties.SetName(item, section.Title);
            list.Items.Add(item);
            compact.Items.Add(section.Title);
        }

        var detail = new Border { Name = "BaoMiHuaPlusOptions", BorderBrush = divider };
        Grid.SetColumnSpan(compact, 2);
        Grid.SetColumn(detail, 1);
        layout.Children.Add(compact);
        layout.Children.Add(list);
        layout.Children.Add(detail);

        // Switch the same panel between widths so edits and selection survive resizing.
        void Resize(bool narrow)
        {
            list.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            compact.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetRow(detail, narrow ? 1 : 0);
            detail.BorderThickness = new Thickness(narrow ? 0 : 1, 0, 0, 0);
            detail.Margin = new Thickness(narrow ? 0 : 12, 0, 0, 0);
            detail.Padding = new Thickness(narrow ? 0 : 22, 0, 0, 0);
        }
        Resize(false);
        layout.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width) Resize(e.NewSize.Width < 560);
        };

        int active = -1;
        void Select(int index)
        {
            if (index < 0 || index == active) return;
            active = index;
            list.SelectedIndex = compact.SelectedIndex = index;
            var section = sections[index];
            detail.Child = section.Content;
            section.OnShow?.Invoke();
        }
        list.SelectionChanged += (_, _) => Select(list.SelectedIndex);
        compact.SelectionChanged += (_, _) => Select(compact.SelectedIndex);
        Select(0);
        return layout;
    }
}
