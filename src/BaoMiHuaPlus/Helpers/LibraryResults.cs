using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using Video = Filmly.Helpers.NtHelperRecord.Search_Video_RES.SearchVideoInfo;
using CacheType = Filmly.Services.ImageCacheService.ImageCacheType;

namespace BaoMiHuaPlus.Helpers;

// Lives in the client's SearchVideoPage. The shell supplies the title and back navigation.
internal sealed class LibraryResults
{
    private const int PageSize = 12;
    private readonly Page _page;
    private readonly Grid _root = new() { Padding = new Thickness(20, 8, 20, 16), RowSpacing = 12 };
    private readonly Grid _cards = new() { RowSpacing = 12, ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollMode = ScrollMode.Disabled };
    private readonly TextBlock _status = new() { FontSize = 13, Opacity = .78, TextWrapping = TextWrapping.Wrap };
    private readonly ToggleButton _media = Tab("媒体库");
    private readonly ToggleButton _others = Tab("其他");
    private readonly Button _filters = new() { Content = "筛选", CornerRadius = new CornerRadius(7) };
    private readonly ComboBox _sort = Picker("排序", "匹配度", "年份新到旧", "年份旧到新", "片名", "评分从高到低", "收藏优先");
    private readonly Button _more = new() { Content = "加载更多" };
    private readonly Button _prev = new() { Content = "上一页" };
    private readonly Button _next = new() { Content = "下一页" };
    private readonly TextBlock _number = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly List<Video> _videos = [];
    private readonly List<Button> _buttons = [];
    private SearchQuery _filter = new("");
    private SearchHit[] _items = [];
    private CancellationTokenSource? _current;
    private string _text = "";
    private string _quality = "";
    private string? _nativeKeyword;
    private int _index, _columns = 1, _loaded;
    private bool _other, _resume, _hasMore;

    internal LibraryResults(Page page)
    {
        _page = page;
        _root.Name = "BaoMiHuaPlusSearchResults";
        _media.IsChecked = true;
        for (int i = 0; i < 4; i++)
            _root.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var top = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tabs = Row(_media, _others);
        var controls = Row(_filters, _sort);
        Grid.SetColumn(controls, 1);
        top.Children.Add(tabs);
        top.Children.Add(controls);
        top.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 440;
            Grid.SetRow(controls, narrow ? 1 : 0);
            Grid.SetColumn(controls, narrow ? 0 : 1);
            Grid.SetColumnSpan(controls, narrow ? 2 : 1);
        };
        _root.Children.Add(top);
        Grid.SetRow(_status, 1);
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _root.Children.Add(_status);
        _scroll.Content = _cards;
        Grid.SetRow(_scroll, 2);
        _root.Children.Add(_scroll);
        var footer = Row(_prev, _number, _next);
        footer.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetRow(footer, 3);
        _root.Children.Add(footer);
        _media.Click += (_, _) => Switch(false);
        _others.Click += (_, _) => Switch(true);
        _prev.Click += (_, _) => Turn(-1);
        _next.Click += (_, _) => Turn(1);
        _more.Click += async (_, _) => await RefreshAsync(append: true);
        _sort.SelectionChanged += async (_, _) => await RefreshAsync(reuse: true);
        _filters.Click += (_, _) => ShowFilters();
        _cards.SizeChanged += (_, e) =>
        {
            int columns = Math.Clamp((int)((e.NewSize.Width + 12) / 368), 1, 4);
            if (_columns != columns) { _columns = columns; Arrange(); }
        };
        _root.ActualThemeChanged += (_, _) => Theme();
        _root.Loaded += async (_, _) =>
        {
            Theme();
            if (_resume) { _resume = false; await RefreshAsync(); }
        };
        _root.Unloaded += (_, _) =>
        {
            _resume = _current != null;
            _current?.Cancel();
        };
        _page.Content = _root;
    }

    private static ToggleButton Tab(string text) => new()
    {
        Content = text, FontWeight = FontWeights.Medium, CornerRadius = new CornerRadius(16),
        Padding = new Thickness(16, 6, 16, 7)
    };

    private static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static ComboBox Picker(string label, params string[] values)
    {
        var picker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(7) };
        AutomationProperties.SetName(picker, label);
        foreach (var value in values) picker.Items.Add(value);
        picker.SelectedIndex = 0;
        return picker;
    }

    private void Theme()
    {
        bool dark = _root.ActualTheme == ElementTheme.Dark;
        _root.Background = new AccessibilitySettings().HighContrast ? null : new SolidColorBrush(dark
            ? Color.FromArgb(255, 28, 31, 36) : Color.FromArgb(255, 248, 249, 251));
    }

    internal Task SearchAsync(string text)
    {
        _resume = false;
        if (_text != text)
        {
            _text = text;
            _filter = new("");
            _other = false;
            _filters.Content = "筛选";
        }
        return RefreshAsync();
    }

    private async void Switch(bool other)
    {
        _media.IsChecked = !other;
        _others.IsChecked = other;
        if (_other == other) return;
        _other = other;
        await RefreshAsync();
    }

    private async Task RefreshAsync(bool append = false, bool reuse = false)
    {
        _current?.Cancel();
        using var pending = new CancellationTokenSource();
        _current = pending;
        var ct = pending.Token;
        try
        {
            _media.IsChecked = !_other;
            _others.IsChecked = _other;
            _sort.Visibility = _filters.Visibility = _other ? Visibility.Collapsed : Visibility.Visible;
            var query = SearchSyntax.Parse((_other ? new SearchQuery("") : _filter) with { Text = _text }, out var error);
            _quality = query.Quality;
            if (!append) _index = 0;
            if (!reuse && !append) { _videos.Clear(); _loaded = 0; _nativeKeyword = null; }
            _more.Visibility = Visibility.Collapsed;
            if (error.Length != 0 || _other && query.Text.Length == 0)
            {
                Render([], error.Length > 0 ? error : "请在搜索框输入视频名称");
                return;
            }
            bool other = _other;
            SearchSort sort = other ? SearchSort.Default : (SearchSort)_sort.SelectedIndex;
            bool request = other || LibrarySearch.CanQuery(query);
            if (!append && !reuse) Render([], "正在查找…");
            else _status.Text = "正在更新…";
            var favorites = ModConfig.Current.FavoriteSnapshot();
            var local = other ? [] : await Task.Run(() =>
                SearchMatcher.Build(ActorIndexService.SearchSnapshot(), favorites, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (request && !reuse && !append && local.Length != 0)
            {
                var first = await Task.Run(() => LibrarySearch.Sort(SearchMatcher.Find(local, query, ct).Items, sort), ct);
                ct.ThrowIfCancellationRequested();
                if (first.Length > 0) Render(first, "正在核对媒体库…");
            }
            if (request && (!reuse || _loaded == 0))
            {
                var page = await LibrarySearch.RequestAsync(query.Text, _loaded + 1, other, ct);
                ct.ThrowIfCancellationRequested();
                error = page.Error;
                if (error.Length == 0)
                {
                    _nativeKeyword = query.Text;
                    _videos.AddRange(page.Items);
                    _loaded++;
                }
                _hasMore = page.More || error.Length > 0;
            }
            var videos = _videos.ToArray();
            string? keyword = _nativeKeyword;
            var batch = await Task.Run(() =>
            {
                var catalog = LibrarySearch.Merge(local, videos, favorites, ct);
                if (other) return new SearchBatch(catalog);
                var result = SearchMatcher.Find(catalog, query, ct, keyword);
                return result with { Items = LibrarySearch.Sort(result.Items, sort) };
            }, ct);
            ct.ThrowIfCancellationRequested();
            _more.Visibility = request && _hasMore ? Visibility.Visible : Visibility.Collapsed;
            _more.Content = error.Length > 0 ? "重试" : "加载更多";
            Render(batch.Items, error.Length > 0 ? error : batch.Status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LibrarySearchPatches.Warn(ex);
            _status.Text = "暂时无法更新搜索结果";
            _more.Content = "重试";
            _more.Visibility = Visibility.Visible;
        }
        finally { if (_current == pending) _current = null; }
    }

    private void Render(SearchHit[] hits, string message)
    {
        _items = hits;
        string count = hits.Length > 0 ? $"已找到 {hits.Length} 项" :
            message.Length != 0 ? "" : "没有匹配的作品，试试更短的片名或放宽筛选条件";
        _status.Text = string.Join("  ·  ", new[] { count, message }.Where(s => s.Length > 0));
        Draw();
    }

    private void Turn(int delta, bool focus = false)
    {
        int next = _index + delta;
        if (next < 0 || next * PageSize >= _items.Length) return;
        _index = next;
        Draw();
        if (focus) _buttons.FirstOrDefault()?.Focus(FocusState.Keyboard);
    }

    private void Draw()
    {
        int pages = (_items.Length + PageSize - 1) / PageSize;
        _index = Math.Clamp(_index, 0, Math.Max(0, pages - 1));
        _prev.Visibility = _next.Visibility = _number.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        _prev.IsEnabled = _index > 0;
        _next.IsEnabled = _index + 1 < pages;
        _number.Text = $"{_index + 1} / {pages}";
        _cards.Children.Clear();
        _buttons.Clear();
        foreach (var hit in _items.Skip(_index * PageSize).Take(PageSize))
        {
            var button = Card(hit);
            _cards.Children.Add(button);
            _buttons.Add(button);
        }
        _cards.Children.Add(_more);
        Arrange();
        _scroll.ChangeView(null, 0, null, true);
        if (_buttons.Count > 0 && _root.IsLoaded && new UISettings().AnimationsEnabled)
        {
            var fade = new DoubleAnimation { From = .82, To = 1, Duration = TimeSpan.FromMilliseconds(115), FillBehavior = FillBehavior.Stop };
            Storyboard.SetTarget(fade, _cards);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var story = new Storyboard();
            story.Children.Add(fade);
            story.Begin();
        }
    }

    private void Arrange()
    {
        _cards.ColumnDefinitions.Clear();
        _cards.RowDefinitions.Clear();
        for (int c = 0; c < _columns; c++) _cards.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < _buttons.Count; i++)
        {
            if (i % _columns == 0) _cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_buttons[i], i / _columns);
            Grid.SetColumn(_buttons[i], i % _columns);
        }
        Grid.SetRow(_more, _cards.RowDefinitions.Count);
        Grid.SetColumnSpan(_more, _columns);
        _more.HorizontalAlignment = HorizontalAlignment.Center;
        _cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    }

    private Button Card(SearchHit hit)
    {
        string kind = hit.Type switch { 2 => "电影", 3 => "剧集", _ => "其他视频" };
        string date = !string.IsNullOrWhiteSpace(hit.Native?.release_year) ? hit.Native.release_year : hit.Year;
        string region = string.Join(" / ", hit.Native?.origin_country ?? []);
        string meta = string.Join(" · ", new[] { kind, date, region }
            .Where(s => s.Length > 0));
        double score = LibrarySearch.Rating(hit);
        string rating = score > 0 ? $"★ {score:0.0}" : "";
        string detail = string.Join("   ", new[] { LibrarySearch.StorageLabel(hit.Storage), hit.Favorite == null ? "" : "已收藏",
            LibrarySearch.Quality(hit, _quality),
            hit.Match is "演员" or "导演" or "近似片名" ? hit.Match + "匹配" : "" }.Where(s => s.Length > 0));
        var body = new Grid { ColumnSpacing = 16 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var poster = new Image { Stretch = Stretch.UniformToFill };
        var art = new Grid { Width = 76, Height = 114, CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromArgb(30, 128, 128, 128)) };
        art.Children.Add(new FontIcon { Glyph = "\uE714", FontSize = 18, Opacity = .55 });
        art.Children.Add(poster);
        body.Children.Add(art);
        if (hit.Poster.Length > 0)
            _ = ActorFilmographyPatches.LoadPosterThumbAsync(poster, hit.Poster,
                hit.Type switch { 2 => CacheType.EmFilmImageCache, 3 => CacheType.EmTVSeriesImageCache, _ => CacheType.EmOthersImageCache });
        var info = new StackPanel { Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = hit.Title, FontSize = 17, FontWeight = FontWeights.SemiBold,
            MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Text = meta, Opacity = .75, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        var tags = new Grid { ColumnSpacing = 10 };
        tags.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tags.ColumnDefinitions.Add(new ColumnDefinition());
        if (score > 0)
        {
            var star = new TextBlock { Text = rating, FontSize = 13, FontWeight = FontWeights.SemiBold };
            void UpdateScore()
            {
                if (new AccessibilitySettings().HighContrast) star.ClearValue(TextBlock.ForegroundProperty);
                else star.Foreground = new SolidColorBrush(star.ActualTheme == ElementTheme.Dark
                    ? Color.FromArgb(255, 255, 203, 112) : Color.FromArgb(255, 141, 83, 7));
            }
            star.ActualThemeChanged += (_, _) => UpdateScore();
            star.Loaded += (_, _) => UpdateScore();
            tags.Children.Add(star);
        }
        var storage = new TextBlock { Text = detail, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(storage, score > 0 ? 1 : 0);
        if (score == 0) Grid.SetColumnSpan(storage, 2);
        tags.Children.Add(storage);
        info.Children.Add(tags);
        Grid.SetColumn(info, 1);
        body.Children.Add(info);
        var button = new Button { Content = body, Padding = new Thickness(12), CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(button, $"{hit.Title} {meta} {rating} {detail}");
        ToolTipService.SetToolTip(button, $"{hit.Title}  {meta}");
        button.Click += (_, _) => LibrarySearchPatches.Open(_page, hit);
        button.KeyDown += Navigate;
        return button;
    }

    private void Navigate(object sender, KeyRoutedEventArgs e)
    {
        int i = _buttons.IndexOf((Button)sender);
        if (i < 0) return;
        switch (e.Key)
        {
            case VirtualKey.PageUp: Turn(-1, true); break;
            case VirtualKey.PageDown: Turn(1, true); break;
            case VirtualKey.Left: Focus(i - 1); break;
            case VirtualKey.Right: Focus(i + 1); break;
            case VirtualKey.Up: Focus(i - _columns); break;
            case VirtualKey.Down: Focus(i + _columns); break;
            default: return;
        }
        e.Handled = true;
        void Focus(int index)
        {
            if (index >= 0 && index < _buttons.Count) _buttons[index].Focus(FocusState.Keyboard);
        }
    }

    private void ShowFilters()
    {
        var flyout = new Flyout();
        var panel = new StackPanel { Spacing = 9, Width = 244, RequestedTheme = _root.ActualTheme };
        var fields = Picker("匹配字段", "全部字段", "片名", "导演", "演员");
        var types = Picker("作品类型", "电影和剧集", "电影", "剧集");
        var year = new TextBox { PlaceholderText = "年份", MaxLength = 4, Text = _filter.Year };
        AutomationProperties.SetName(year, "年份");
        var mark = Picker("本地收藏", "全部收藏状态", "已收藏", "未收藏");
        var quality = Picker("画质", "全部画质", "8K", "4K", "1440p", "1080p", "720p");
        types.SelectedIndex = _filter.Type == 0 ? 0 : _filter.Type - 1;
        fields.SelectedIndex = (int)_filter.Field;
        mark.SelectedIndex = _filter.Favorite switch { true => 1, false => 2, _ => 0 };
        if (_filter.Quality.Length > 0) quality.SelectedItem = _filter.Quality;
        var split = new Grid { ColumnSpacing = 8 };
        split.ColumnDefinitions.Add(new ColumnDefinition());
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        split.Children.Add(types);
        Grid.SetColumn(year, 1);
        split.Children.Add(year);
        panel.Children.Add(fields);
        panel.Children.Add(split);
        panel.Children.Add(quality);
        panel.Children.Add(mark);
        var history = new CheckBox { Content = "记住最近 8 次搜索", IsChecked = ModConfig.Current.Search.Remember };
        var clear = new Button { Content = "清空" };
        var hint = new TextBlock { FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap,
            Text = "也可以输入「导演:诺兰 年份:2010」。关闭记录会清空历史。" };
        clear.Click += (_, _) =>
        {
            var config = ModConfig.Current;
            hint.Text = config.TrySaveSearch(config.Search with { Recent = [] }) ? "已清空最近搜索" : "清空失败";
        };
        panel.Children.Add(Row(history, clear));
        panel.Children.Add(hint);
        var reset = new Button { Content = "重置筛选" };
        reset.Click += (_, _) =>
        {
            year.Text = "";
            fields.SelectedIndex = types.SelectedIndex = quality.SelectedIndex = mark.SelectedIndex = 0;
        };
        var apply = new Button { Content = "应用" };
        apply.Click += async (_, _) =>
        {
            var next = new SearchQuery("", (SearchField)fields.SelectedIndex, types.SelectedIndex == 0 ? 0 : types.SelectedIndex + 1,
                year.Text.Trim(), Favorite: mark.SelectedIndex == 0 ? null : mark.SelectedIndex == 1,
                Quality: quality.SelectedIndex == 0 ? "" : (string)quality.SelectedItem);
            SearchSyntax.Parse(next with { Text = _text }, out var error);
            if (error.Length > 0) { hint.Text = error; return; }
            var config = ModConfig.Current;
            bool remember = history.IsChecked == true;
            if (config.Search.Remember != remember && !config.TrySaveSearch(config.Search with { Remember = remember }))
            { hint.Text = "搜索记录设置保存失败"; return; }
            _filter = next;
            _filters.Content = next == new SearchQuery("") ? "筛选" : "已筛选";
            flyout.Hide();
            await RefreshAsync(reuse: true);
        };
        panel.Children.Add(Row(apply, reset));
        flyout.Content = new ScrollViewer { Content = panel, MaxHeight = Math.Max(160, _root.ActualHeight - 72),
            RequestedTheme = _root.ActualTheme };
        flyout.ShowAt(_filters);
    }
}
