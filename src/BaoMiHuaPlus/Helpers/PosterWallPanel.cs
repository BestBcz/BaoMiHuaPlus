using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BaoMiHuaPlus.Helpers;

internal static class PosterWallPanel
{
    internal static FrameworkElement Create(SettingsPage page, Func<bool> save)
    {
        var cfg = ModConfig.Current;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "媒体库与海报墙", FontSize = 16, FontWeight = FontWeights.SemiBold });
        var open = new Button { Content = "打开媒体库" };
        open.Click += async (_, _) => await LibraryDialog.ShowAsync(page);
        panel.Children.Add(open);
        panel.Children.Add(Hint("按收藏分类、标签和片名筛选。检查同片多版本、疑似重复文件及剧集缺口。"));
        var quality = new CheckBox { Content = "显示画质角标" };
        var progress = new CheckBox { Content = "显示观看进度" };
        var details = new CheckBox { Content = "悬停显示文件信息" };
        var badges = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal, ItemHeight = 36, ItemWidth = 165
        };
        foreach (var item in new[] { quality, progress, details }) badges.Children.Add(item);
        panel.Children.Add(badges);
        var fields = new Grid { ColumnSpacing = 8 };
        NumberBox Input(string caption, int min, int max, string placeholder)
        {
            var box = new NumberBox
            {
                Header = caption, Minimum = min, Maximum = max, PlaceholderText = placeholder,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
            };
            Grid.SetColumn(box, fields.ColumnDefinitions.Count);
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fields.Children.Add(box);
            return box;
        }
        var width = Input("海报宽度", 100, 280, "原版");
        var columns = Input("每行最多", 2, 12, "自动");
        var gap = Input("海报间距", 0, 32, "原版");
        panel.Children.Add(fields);
        panel.Children.Add(Hint("电影和剧集页适用。宽度 100–280，列数 2–12，间距 0–32。留空沿用原版，指定列数时优先按列数排列，窄窗自动减列。"));
        var apply = new Button { Content = "应用海报设置" };
        var reset = new Button { Content = "恢复默认" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(apply);
        actions.Children.Add(reset);
        panel.Children.Add(actions);
        var status = Hint("");
        panel.Children.Add(status);
        void Read()
        {
            var options = cfg.PosterWall;
            quality.IsChecked = options.ShowQuality;
            progress.IsChecked = options.ShowProgress;
            details.IsChecked = options.ShowFileInfo;
            width.Value = options.PosterWidth == 0 ? double.NaN : options.PosterWidth;
            columns.Value = options.Columns == 0 ? double.NaN : options.Columns;
            gap.Value = options.Gap < 0 ? double.NaN : options.Gap;
        }
        void Commit(PosterWallSettings next)
        {
            var old = cfg.PosterWall;
            cfg.PosterWall = next;
            if (!save())
            {
                cfg.PosterWall = old;
                Read();
                status.Text = "保存失败，已保留原设置。";
                return;
            }
            Read();
            PosterLayoutPatches.Refresh();
            PosterBadgePatches.Refresh();
            status.Text = "设置已保存。返回电影或剧集页查看。";
        }
        static int Value(NumberBox box, int fallback = 0) =>
            double.IsFinite(box.Value) ? (int)Math.Round(box.Value) : fallback;
        apply.Click += (_, _) => Commit(new()
        {
            PosterWidth = Value(width), Columns = Value(columns), Gap = Value(gap, -1),
            ShowQuality = quality.IsChecked == true, ShowProgress = progress.IsChecked == true,
            ShowFileInfo = details.IsChecked == true
        });
        reset.Click += (_, _) => Commit(new());
        Read();
        return panel;
    }

    private static TextBlock Hint(string text) => new()
    {
        Text = text, FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap
    };
}
