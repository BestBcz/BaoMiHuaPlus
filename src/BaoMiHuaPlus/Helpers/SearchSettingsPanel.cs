using BaoMiHuaPlus.Services;
using Filmly.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace BaoMiHuaPlus.Helpers;

internal static class SearchSettingsPanel
{
    internal static StackPanel Create(SettingsPage page)
    {
        var cfg = ModConfig.Current;
        var panel = new StackPanel { Spacing = 8 };
        var open = new Button { Content = "打开全局搜索" };
        panel.Children.Add(Row(open, Hint("Ctrl + K")));
        panel.Children.Add(Hint("输入时只筛选本地媒体库。「综合」「网盘」「在线」需主动发起查询。"));

        panel.Children.Add(Heading("网盘文件来源"));
        var scope = Hint("");
        scope.IsTextSelectionEnabled = true;
        var choose = new Button { Content = "选择挂载目录" };
        var reset = new Button { Content = "恢复客户端" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(choose);
        actions.Children.Add(reset);
        actions.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width)
                actions.Orientation = e.NewSize.Width < 250 ? Orientation.Vertical : Orientation.Horizontal;
        };
        panel.Children.Add(scope);
        panel.Children.Add(actions);

        var remember = new ToggleSwitch { OnContent = "开", OffContent = "关", MinWidth = 0 };
        AutomationProperties.SetName(remember, "记录最近搜索");
        panel.Children.Add(Row(Heading("记录最近搜索"), remember));
        panel.Children.Add(Hint("最多在本机保存 8 条搜索词。关闭后清空记录。"));
        var clear = new Button { Content = "清空搜索记录" };
        panel.Children.Add(clear);
        var status = Hint("");
        status.Visibility = Visibility.Collapsed;
        panel.Children.Add(status);

        panel.Children.Add(Heading("在线影视资料"));
        var tmdb = Hint("");
        var test = new Button { Content = "测试 TMDB 连接" };
        var response = Hint("");
        response.IsTextSelectionEnabled = true;
        response.Visibility = Visibility.Collapsed;
        panel.Children.Add(Row(tmdb, test));
        panel.Children.Add(response);
        CancellationTokenSource? checking = null;
        test.Click += async (_, _) =>
        {
            if (checking != null) { checking.Cancel(); return; }
            using var attempt = new CancellationTokenSource();
            checking = attempt;
            string credential = cfg.TmdbApiKey ?? "";
            response.Visibility = Visibility.Visible;
            response.Text = "正在连接 TMDB…";
            test.Content = "取消测试";
            try
            {
                string result = await OnlineSearch.TestConnectionAsync(credential, attempt.Token);
                if (!panel.IsLoaded || checking != attempt) return;
                response.Text = credential == (cfg.TmdbApiKey ?? "") ? result : "凭据已变更，请重新测试。";
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                if (panel.IsLoaded && checking == attempt) response.Text = "已取消测试。";
            }
            catch (Exception ex)
            {
                ModLog.Warn($"TMDB check failed ({ex.GetType().Name})");
                if (panel.IsLoaded && checking == attempt) response.Text = "连接测试失败，请稍后重试。";
            }
            finally
            {
                if (checking == attempt)
                {
                    checking = null;
                    test.Content = "测试 TMDB 连接";
                }
            }
        };
        panel.Unloaded += (_, _) =>
        {
            checking?.Cancel();
            checking = null;
            response.Visibility = Visibility.Collapsed;
            test.Content = "测试 TMDB 连接";
        };
        var attribution = new StackPanel { Spacing = 4 };
        var logo = new Image { Name = "BaoMiHuaPlusTmdbLogo", Width = 76, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(logo, "TMDB");
        attribution.Children.Add(logo);
        attribution.Children.Add(Hint("This product uses the TMDB API but is not endorsed or certified by TMDB."));
        panel.Children.Add(attribution);

        void Refresh(string message = "")
        {
            var settings = cfg.Search;
            bool folder = !string.IsNullOrEmpty(settings.DriveRoot);
            scope.Text = folder
                ? $"只读匹配所选目录及子目录中的视频文件名。目录路径保存在本机，查询词不会发送给客户端。\n{settings.DriveRoot}"
                : "客户端可见视频。默认查文件名，可在搜索窗口勾选「关联作品」补查片名。仅显示有真实路径的视频。";
            reset.Visibility = folder ? Visibility.Visible : Visibility.Collapsed;
            remember.IsOn = settings.Remember;
            clear.IsEnabled = settings.Remember;
            bool configured = OnlineSearch.CredentialError(cfg.TmdbApiKey) == null;
            tmdb.Text = configured
                ? "已配置。测试只验证凭据，主动查询时才发送关键词。"
                : string.IsNullOrWhiteSpace(cfg.TmdbApiKey)
                    ? "在「演员作品」中保存凭据后可在线搜索。未配置时只能测试连通性。"
                    : "请在「演员作品」中检查 TMDB 凭据格式。";
            attribution.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            // Only this visible section may request the public mark. The
            // attribution remains readable if images or the network are blocked.
            if (!configured) logo.Source = null;
            else if (panel.IsLoaded && logo.Source == null)
            {
                try
                {
                    logo.Source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri(
                        "https://www.themoviedb.org/assets/2/v4/logos/v2/blue_short-8e7b30f73a4020692ccca9c88bafe5dcb6f8a62a4c6bc55cd9ba82bb2cd95f6c.svg"));
                }
                catch (Exception ex) { ModLog.Warn($"TMDB logo unavailable ({ex.GetType().Name})"); }
            }
            status.Text = message;
            status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        // Read the latest preferences on each change. The search dialog can
        // update the result layout and history while this panel is mounted.
        void Save(SearchPreferences next, string message) =>
            Refresh(cfg.TrySaveSearch(next) ? message : "保存失败，已保留原设置。请检查插件配置的写入权限。");

        open.Click += async (_, _) =>
        {
            open.IsEnabled = false;
            try
            {
                await GlobalSearchDialog.ShowAsync(page);
                if (panel.IsLoaded) Refresh();
            }
            catch (Exception ex)
            {
                ModLog.Warn($"Search window unavailable ({ex.GetType().Name})");
                if (panel.IsLoaded) Refresh("暂时无法打开搜索，请关闭其他对话框后重试。");
            }
            finally { open.IsEnabled = true; }
        };
        choose.Click += (_, _) =>
        {
            try
            {
                var window = Filmly.App.MainWindow;
                nint owner = window == null ? IntPtr.Zero : WindowNative.GetWindowHandle(window);
                // Do not probe a previously disconnected share on the UI thread.
                var path = FolderDialogHelper.PickFolder(owner, "选择已挂载的网盘目录");
                if (string.IsNullOrWhiteSpace(path)) return;
                if (!Path.IsPathFullyQualified(path)) { Refresh("请选择有效的挂载目录。"); return; }
                Save(cfg.Search with { DriveRoot = path }, "已切换到所选目录。");
            }
            catch (Exception ex)
            {
                ModLog.Warn($"Search directory unavailable ({ex.GetType().Name})");
                Refresh("无法选择目录，已保留原设置。");
            }
        };
        reset.Click += (_, _) => Save(cfg.Search with { DriveRoot = "" }, "已恢复客户端可见视频。");
        remember.Toggled += (_, _) =>
        {
            var current = cfg.Search;
            if (remember.IsOn == current.Remember) return;
            Save(current with { Remember = remember.IsOn, Recent = [] },
                remember.IsOn ? "已开启本地搜索记录。" : "已关闭并清空本地搜索记录。");
        };
        clear.Click += (_, _) => Save(cfg.Search with { Recent = [] }, "本地搜索记录已清空。");
        panel.Loaded += (_, _) => Refresh();
        Refresh();
        return panel;
    }

    private static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 6, 0, 0)
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text, FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap
    };

    private static Grid Row(FrameworkElement left, FrameworkElement right)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(right, 1);
        row.Children.Add(left);
        row.Children.Add(right);
        return row;
    }
}
