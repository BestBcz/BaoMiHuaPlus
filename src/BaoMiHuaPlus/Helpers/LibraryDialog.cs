using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.ViewModels;
using Filmly.Views;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BaoMiHuaPlus.Helpers;

internal sealed class LibraryDialog
{
    private const int PageSize = 12;
    private readonly ModConfig _config = ModConfig.Current;
    private readonly ContentDialog _dialog;
    private readonly TextBox _search = new() { PlaceholderText = "搜索片名、年份、分类或标签" };
    private readonly ComboBox _filter = new(), _folder = new(), _tag = new();
    private readonly Button _scan = new() { Content = "扫描更新" };
    private readonly Button _previous = new() { Content = "上一页" }, _next = new() { Content = "下一页" };
    private readonly TextBlock _status = Note("本地索引保留已浏览和扫描过的作品，可能包含已移出媒体库的条目。");
    private readonly TextBlock _count = Note("");
    private readonly StackPanel _rows = new() { Spacing = 6 };
    private readonly ScrollViewer _scroll;
    private readonly Dictionary<string, (string Folder, string Tags)> _drafts = new();
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private LibraryEntry[] _entries = [];
    private LibraryCatalog.Row[] _all = [], _filtered = [];
    private LibraryEntry? _selected;
    private CancellationTokenSource? _scanning;
    private bool _changing, _closed;
    private int _page;

    internal static async Task ShowAsync(SettingsPage page)
    {
        if (page.XamlRoot == null) return;
        try
        {
            var root = page.XamlRoot;
            var browser = new LibraryDialog(root);
            void Resize(XamlRoot sender, XamlRootChangedEventArgs args) => browser.Resize(sender);
            root.Changed += Resize;
            try { await ThemeUiHelper.ShowDialogAsync(browser._dialog); }
            finally { root.Changed -= Resize; }
            if (browser._selected is not { } entry || !page.IsLoaded) return;
            OpenEntry(page, entry);
        }
        catch (Exception ex)
        {
            ModLog.Warn($"Library view unavailable ({ex.GetType().Name})");
            if (page.XamlRoot != null)
                await UpdateUiHelper.ShowSimpleDialogAsync(page.XamlRoot, "媒体库", "暂时无法打开，请检查本地索引或重新扫描。");
        }
    }

    internal static void OpenEntry(Page page, LibraryEntry entry, NtHelperRecord.Base_File_Info? source = null)
    {
        var file = source ?? new NtHelperRecord.Base_File_Info();
        if (entry.Type == 2)
            ShellPage.ShellNavigateToPage(page, typeof(FilmVideoDetailViewModel).FullName!,
                new FilmImageFileInfo(entry.Label, entry.Poster, entry.Id, entry.Year, entry.Vote, file),
                isNavigateNoCheck: true);
        else
            ShellPage.ShellNavigateToPage(page, typeof(TVSeriesVideoDetailViewModel).FullName!,
                new TVSeriesImageFileInfo(entry.Label, entry.Poster, entry.Id, entry.Year, entry.Vote, file),
                isNavigateNoCheck: true);
    }

    private LibraryDialog(XamlRoot root)
    {
        var body = new Grid { RowSpacing = 8 };
        void Add(FrameworkElement child, bool fill = false)
        {
            Grid.SetRow(child, body.RowDefinitions.Count);
            body.RowDefinitions.Add(new RowDefinition { Height = fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            body.Children.Add(child);
        }
        _dialog = new ContentDialog { Title = "媒体库", Content = body, CloseButtonText = "关闭", XamlRoot = root };
        Resize(root);
        _dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        _dialog.Closed += (_, _) =>
        {
            _closed = true;
            _searchDelay.Stop();
            _searchDelay.Tick -= SearchReady;
            _scanning?.Cancel();
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_search, "搜索媒体库");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_filter, "作品筛选");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_folder, "收藏分类");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_tag, "收藏标签");
        Add(Row(_search, _scan));
        foreach (string label in new[] { "全部作品", "电影", "剧集", "本地收藏", "多版本", "疑似重复", "缺集线索", "资料不全" })
            _filter.Items.Add(label);
        _filter.SelectedIndex = 0;
        var filters = new Grid { ColumnSpacing = 6 };
        foreach (var combo in new[] { _filter, _folder, _tag })
        {
            Grid.SetColumn(combo, filters.ColumnDefinitions.Count);
            filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
            filters.Children.Add(combo);
            combo.SelectionChanged += (_, _) => Filter();
        }
        Add(filters);
        _status.MaxLines = 2;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        Add(_status);
        _scroll = new ScrollViewer { Content = _rows, MinHeight = 74, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Add(_scroll, true);
        var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        pager.Children.Add(_previous);
        pager.Children.Add(_next);
        Add(Row(_count, pager));
        _previous.Click += (_, _) => { _page--; Render(); };
        _next.Click += (_, _) => { _page++; Render(); };
        _searchDelay.Tick += SearchReady;
        _search.TextChanged += (_, _) =>
        {
            if (_closed) return;
            _searchDelay.Stop();
            if (_search.Text.Length == 0) Filter();
            else _searchDelay.Start();
        };
        _scan.Click += async (_, _) => await ScanAsync();
        _previous.IsEnabled = _next.IsEnabled = _scan.IsEnabled = false;
        _count.Text = "正在读取本地索引…";
        _dialog.Opened += async (_, _) =>
        {
            try { await ReloadAsync(); }
            catch (Exception ex)
            {
                if (!_closed) _count.Text = "读取索引失败，可尝试扫描更新。";
                ModLog.Warn($"Library load interrupted ({ex.GetType().Name})");
            }
            finally { if (!_closed) _scan.IsEnabled = true; }
        };
    }

    private void Resize(XamlRoot root)
    {
        if (_closed || _dialog.Content is not Grid body) return;
        body.Width = Math.Clamp(root.Size.Width - 110, 250, 650);
        body.Height = Math.Clamp(root.Size.Height - 210, 260, 550);
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Grid Row(FrameworkElement fill, FrameworkElement right)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(right, 1);
        row.Children.Add(fill);
        row.Children.Add(right);
        return row;
    }

    private void SearchReady(object? sender, object args) => Filter();

    private async Task ReloadAsync()
    {
        // The scan button stays disabled until the first read completes. Further
        // reloads are serialized by ScanAsync, including after cancellation.
        var entries = await Task.Run(() => ActorIndexService.LibrarySnapshot()
            .OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(item => item.Year).ToArray());
        if (_closed) return;
        _entries = entries;
        RefreshFavorites();
    }

    private void RefreshFavorites()
    {
        _all = LibraryCatalog.Rows(_entries, _config.FavoriteSnapshot());
        var favorites = _all.Select(row => row.Favorite).OfType<LibraryFavorite>().ToArray();
        static void Populate(ComboBox box, string title, IEnumerable<string> values)
        {
            var selected = box.SelectedIndex > 0 ? box.SelectedItem as string : null;
            box.Items.Clear();
            box.Items.Add(title);
            int index = 0;
            foreach (var value in values.Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order())
            {
                box.Items.Add(value);
                if (value == selected) index = box.Items.Count - 1;
            }
            box.SelectedIndex = index;
        }
        _changing = true;
        try
        {
            Populate(_folder, "全部分类", favorites.Select(f => f.Folder));
            Populate(_tag, "全部标签", favorites.SelectMany(f => f.Tags));
        }
        finally { _changing = false; }
        Filter(reset: _searchDelay.IsEnabled);
    }

    private void Filter(bool reset = true)
    {
        if (_changing || _closed) return;
        _searchDelay.Stop();
        if (reset) _page = 0;
        var query = _search.Text.Trim();
        var kind = (LibraryFilter)_filter.SelectedIndex;
        var folder = _folder.SelectedIndex > 0 ? _folder.SelectedItem as string : null;
        var tag = _tag.SelectedIndex > 0 ? _tag.SelectedItem as string : null;
        _filtered = LibraryCatalog.Filter(_all, kind, query, folder, tag);
        Render(keepOffset: !reset);
    }

    private void Render(bool keepOffset = false)
    {
        double offset = keepOffset ? _scroll.VerticalOffset : 0;
        int pages = Math.Max(1, (_filtered.Length + PageSize - 1) / PageSize);
        _page = Math.Clamp(_page, 0, pages - 1);
        _count.Text = $"{_filtered.Length} 部 · 第 {_page + 1} / {pages} 页";
        _previous.IsEnabled = _page > 0;
        _next.IsEnabled = _page + 1 < pages;
        _rows.Children.Clear();
        if (_filtered.Length == 0)
            _rows.Children.Add(Note(_all.Length == 0 ? "还没有本地索引。浏览作品详情，或点「扫描更新」从客户端读取媒体库。" :
                "没有符合条件的记录。可更改筛选条件或扫描更新。"));
        foreach (var (item, favorite) in _filtered.Skip(_page * PageSize).Take(PageSize))
        {
            var text = new StackPanel { Spacing = 3 };
            text.Children.Add(new TextBlock
            {
                Text = (favorite == null ? "" : "★ ") + item.Label, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            List<string> summary = [item.Type == 2 ? "电影" : "剧集"];
            if (!string.IsNullOrWhiteSpace(item.Year)) summary.Add(item.Year);
            if (item.Analysis is { } data)
            {
                if (data.FileCount > 0) summary.Add($"文件 {data.FileCount}");
                if (data.VersionGroups > 0) summary.Add($"多版本 {data.VersionGroups} 组");
                if (data.DuplicateGroups > 0) summary.Add($"疑似重复 {data.DuplicateGroups} 组");
                if (data.MissingCount > 0) summary.Add($"缺集线索 {data.MissingCount} 集");
            }
            if (item.Analysis == null || item.Partial) summary.Add("资料不全");
            text.Children.Add(Note(string.Join(" · ", summary)));
            if (favorite != null && (favorite.Folder.Length > 0 || favorite.Tags.Length > 0))
                text.Children.Add(Note(string.Join("  ", new[] { favorite.Folder }.Concat(favorite.Tags.Select(t => "#" + t))).Trim()));
            var expander = new Expander
            {
                Header = text, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            expander.Expanding += (_, _) => expander.Content ??= Details(item, favorite);
            _rows.Children.Add(expander);
        }
        _scroll.ChangeView(null, offset, null, true);
    }

    private StackPanel Details(LibraryEntry entry, LibraryFavorite? favorite)
    {
        var panel = new StackPanel { Spacing = 8 };
        var open = new Button { Content = "打开作品详情" };
        open.Click += (_, _) => { _selected = entry; _dialog.Hide(); };
        panel.Children.Add(open);
        if (entry.CheckedAt is > 0 and <= 253402300799)
            panel.Children.Add(Note($"索引时间 {DateTimeOffset.FromUnixTimeSeconds(entry.CheckedAt).ToLocalTime():yyyy-MM-dd HH:mm} · 文件数仅统计有标识的文件"));
        if (entry.Analysis?.Lines is { Length: > 0 } lines)
            panel.Children.Add(new TextBlock { Text = string.Join("\n", lines), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        else panel.Children.Add(Note("暂无可核对的文件信息。可打开详情或扫描更新。"));
        if (entry.Analysis is { DuplicateGroups: > 0 } or { MissingCount: > 0 })
            panel.Children.Add(Note("仅根据已返回的文件和集号提示核对。不会移动或删除任何文件。"));

        var folder = new TextBox { Header = "本地收藏分类", PlaceholderText = "可留空", MaxLength = 32, Text = favorite?.Folder ?? "" };
        var tags = new TextBox { Header = "标签", PlaceholderText = "用逗号分隔，最多 12 个", Text = string.Join("，", favorite?.Tags ?? []) };
        if (_drafts.TryGetValue(entry.Key, out var draft)) (folder.Text, tags.Text) = draft;
        void Remember(object sender, TextChangedEventArgs args) => _drafts[entry.Key] = (folder.Text, tags.Text);
        folder.TextChanged += Remember;
        tags.TextChanged += Remember;
        var save = new Button { Content = favorite == null ? "加入本地收藏" : "保存分类和标签" };
        var remove = new Button { Content = "取消收藏", Visibility = favorite == null ? Visibility.Collapsed : Visibility.Visible };
        var message = Note("");
        panel.Children.Add(folder);
        panel.Children.Add(tags);
        panel.Children.Add(Row(save, remove));
        panel.Children.Add(message);
        void Commit(LibraryFavorite? mark)
        {
            if (mark is { IsValid: false }) { message.Text = "请使用不超过 12 个标签，每个标签最多 24 个字符。"; return; }
            if (!_config.TrySetFavorite(entry.Key, mark)) { message.Text = "无法保存，请检查插件配置是否可写。"; return; }
            _drafts.Remove(entry.Key);
            _status.Text = mark == null ? "已取消本地收藏。" : "本地收藏已保存，未更改客户端收藏。";
            RefreshFavorites();
        }
        save.Click += (_, _) => Commit(LibraryFavorite.Parse(folder.Text, tags.Text));
        remove.Click += (_, _) => Commit(null);
        return panel;
    }

    private async Task ScanAsync()
    {
        if (_scanning != null) { _scanning.Cancel(); _scan.IsEnabled = false; return; }
        using var cts = new CancellationTokenSource();
        _scanning = cts;
        _scan.Content = "取消扫描";
        try
        {
            var dispatcher = _dialog.DispatcherQueue;
            await ActorIndexService.ScanLibraryAsync(message => dispatcher.TryEnqueue(() =>
            {
                if (!_closed) _status.Text = message;
            }), cts.Token, refreshLibrary: true);
            if (!_closed) await ReloadAsync();
        }
        catch (Exception ex)
        {
            if (!_closed) _status.Text = "扫描未完成，保留已有记录。";
            ModLog.Warn($"Library scan interrupted ({ex.GetType().Name})");
        }
        finally
        {
            _scanning = null;
            if (!_closed) { _scan.IsEnabled = true; _scan.Content = "扫描更新"; }
        }
    }
}
