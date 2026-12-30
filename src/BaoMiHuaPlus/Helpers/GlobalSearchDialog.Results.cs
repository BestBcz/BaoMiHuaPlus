using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace BaoMiHuaPlus.Helpers;

internal sealed partial class GlobalSearchDialog
{
    private bool _revealSelection;
    private int _shownPage = -1;
    private bool _showingDetail;
    private readonly Dictionary<int, Button> _visibleCards = [];

    private void Back()
    {
        _details = null;
        _revealSelection = true;
        Refresh();
        _text.Focus(FocusState.Programmatic);
    }

    private void Select(int index)
    {
        int previous = _current;
        _current = Math.Clamp(index, 0, Math.Max(0, _items.Length - 1));
        _anchored = true;
        if (_visibleCards.TryGetValue(previous, out var old) &&
            _visibleCards.TryGetValue(_current, out var current))
        {
            if (previous == _current) return;
            old.ClearValue(Control.BackgroundProperty);
            old.ClearValue(Control.BorderBrushProperty);
            Highlight(current);
            current.StartBringIntoView();
            if (_preview.Visibility == Visibility.Visible) ShowPreview();
            return;
        }
        _revealSelection = true;
        Render();
    }

    private static void Highlight(Button button)
    {
        button.BorderBrush = new SolidColorBrush(Color.FromArgb(210, 226, 125, 43));
        button.Background = new SolidColorBrush(Color.FromArgb(28, 226, 125, 43));
    }

    private void ShowPreview()
    {
        _preview.Content = Details(_items[_current], false);
        _preview.ChangeView(null, 0, null, true);
    }

    private void OpenDetails(SearchHit item)
    {
        Remember(_text.Text.Trim());
        _anchored = true;
        _details = item;
        _filters.Visibility = Visibility.Collapsed;
        Refresh();
    }

    private void Render()
    {
        if (_disposed) return;
        _visibleCards.Clear();
        bool detail = _details != null;
        bool split = !detail && _items.Length > 0 && !_posters && !_compact;
        _results.ColumnSpacing = split ? 14 : 0;
        _results.ColumnDefinitions[0].Width = new GridLength(43, GridUnitType.Star);
        _results.ColumnDefinitions[1].Width = new GridLength(split ? 57 : 0, GridUnitType.Star);
        _preview.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        if (split) ShowPreview();
        else _preview.Content = null;
        int start = _current / PageSize * PageSize;
        _prev.IsEnabled = start > 0;
        _next.IsEnabled = start + PageSize < _items.Length;
        _back.Visibility = detail ? Visibility.Visible : Visibility.Collapsed;
        _prev.Visibility = _next.Visibility = detail || _items.Length <= PageSize
            ? Visibility.Collapsed : Visibility.Visible;
        _page.Text = detail ? "详情" : _items.Length == 0 ? "" :
            $"{_items.Length} 项   ·   {1 + _current / PageSize} / {1 + (_items.Length - 1) / PageSize}" +
            (_compact ? "" : "      ↑ ↓ 选择     Enter 详情" + (_items.Length > PageSize ? "     PgUp / PgDn 翻页" : ""));
        var content = new StackPanel { Spacing = 8 };
        if (!detail && _text.Text.Length == 0 && _config.Search is { Remember: true, Recent.Length: > 0 } prefs)
        {
            var history = Pick("最近搜索", ["最近搜索", .. prefs.Recent]);
            history.SelectionChanged += (_, _) =>
            {
                if (history.SelectedIndex < 1) return;
                _text.Text = (string)history.SelectedItem;
                _text.Focus(FocusState.Programmatic);
                _text.SelectionStart = _text.Text.Length;
            };
            content.Children.Add(history);
        }
        if (_details != null) content.Children.Add(Details(_details, true));
        else if (_items.Length == 0)
        {
            var query = ReadQuery(out string error);
            var target = SearchSession.Targets(query, _scope, true);
            string message = error.Length > 0 ? "修改上方条件后会自动重新筛选。" :
                (_session.Pending & _scope) != 0 ? "正在搜索…" :
                target == 0 ? "" :
                (_session.Cancelled & target) != 0 ? "部分查询已取消。可重新搜索，其他来源的状态见上方。" :
                (target & SearchSource.Online) != 0 &&
                    _session.Batch(SearchSource.Online) is { Items.Length: 0, Status.Length: > 0 }
                    ? "请查看上方在线查询提示。可切换到媒体库或网盘继续查找。" :
                Tabs.Any(t => (t.Item1 & target) != 0 && _session.Batch(t.Item1) is { Partial: true })
                    ? "查询未完整返回。请检查上方提示后重试。" :
                _scope is SearchSource.Drive or SearchSource.Online && _session.Batch(_scope) == null
                    ? query.Text.Length == 0 ? "输入关键词后搜索。" : $"点击「{_search.Content}」开始查询。"
                : _session.Query == null ? "" :
                _scope is SearchSource.Library or SearchSource.All && _text.Text.Length == 0 &&
                    query.Type == 0 && query.Year.Length == 0 && !query.LocalOnly
                    ? "暂无本地记录。请先在媒体库中扫描更新。"
                    : "没有符合条件的结果。请检查上方查询状态或调整条件。";
            var empty = Text(message, 14, true);
            empty.Margin = new Thickness(8, 18, 8, 8);
            content.Children.Add(empty);
        }
        else if (_posters)
        {
            var wall = new Grid { ColumnSpacing = 9, RowSpacing = 10 };
            int columns = PosterColumns;
            for (int c = 0; c < columns; c++)
                wall.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = start; i < Math.Min(start + PageSize, _items.Length); i++)
            {
                int slot = i - start;
                if (slot % columns == 0) wall.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var tile = ResultButton(i, true);
                Grid.SetColumn(tile, slot % columns);
                Grid.SetRow(tile, slot / columns);
                wall.Children.Add(tile);
            }
            content.Children.Add(wall);
        }
        else
        {
            var rows = new StackPanel { Spacing = 5 };
            for (int i = start; i < Math.Min(start + PageSize, _items.Length); i++)
                rows.Children.Add(ResultButton(i, false));
            content.Children.Add(rows);
        }
        int page = _items.Length == 0 ? -1 : start / PageSize;
        double offset = _showingDetail != detail || _shownPage != page || page < 0
            ? 0 : _scroller.VerticalOffset;
        _shownPage = page;
        _showingDetail = detail;
        _revealSelection = false;
        _scroller.Content = content;
        _scroller.ChangeView(null, offset, null, true);
    }

    private int PosterColumns => _body.Width < 440 ? 2 : _body.Width < 650 ? 3 : 4;

    private Button ResultButton(int index, bool poster)
    {
        var item = _items[index];
        var button = ActionButton("");
        _visibleCards[index] = button;
        button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Top;
        button.Padding = new Thickness(poster ? 6 : 8);
        button.CornerRadius = new CornerRadius(9);
        button.BorderThickness = new Thickness(1);
        if (index == _current)
        {
            Highlight(button);
            if (_revealSelection)
                button.Loaded += (_, _) => button.StartBringIntoView();
        }
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        if (poster)
        {
            double width = Math.Clamp((_body.Width - 16 - (PosterColumns - 1) * 9) / PosterColumns - 14, 64, 180);
            text.Children.Add(Cover(item, width, width * 1.43));
        }
        var name = Text((item.Favorite == null ? "" : "★ ") + item.Title, 14);
        name.FontWeight = FontWeights.SemiBold;
        name.MaxLines = poster ? 2 : 1;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(name);
        text.Children.Add(Text(Description(item), 12, true));
        var source = Text(Origin(item), 12, true);
        source.MaxLines = 1;
        source.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(source);
        if (poster) button.Content = text;
        else
        {
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(Cover(item, 43, 62));
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            button.Content = grid;
        }
        AutomationProperties.SetName(button, $"{item.Title}，{Description(item)}，{Origin(item)}");
        ToolTipService.SetToolTip(button, item.Title);
        button.Click += (_, _) =>
        {
            bool open = poster || _compact || index == _current;
            if (open) { _current = index; OpenDetails(item); }
            else { Select(index); _text.Focus(FocusState.Programmatic); }
        };
        return button;
    }

    private FrameworkElement Details(SearchHit item, bool full)
    {
        var body = new StackPanel { Spacing = 9, Padding = new Thickness(12) };
        var heading = Text(item.Title, full ? 20 : 17);
        heading.FontWeight = FontWeights.SemiBold;
        heading.IsTextSelectionEnabled = true;
        var titles = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(heading);
        if (item.Original.Length > 0 && item.Original != item.Title) titles.Children.Add(Text(item.Original, 12, true));
        titles.Children.Add(Text(Description(item), 13, true));
        titles.Children.Add(Text(Origin(item), 12, true));
        if (item.Type == 1 || (_body.Width < 355 && full)) body.Children.Add(titles);
        else
        {
            double w = full && !_compact ? 128 : 82;
            var head = new Grid { ColumnSpacing = 14 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.Children.Add(Cover(item, w, 1.45 * w));
            Grid.SetColumn(titles, 1);
            head.Children.Add(titles);
            body.Children.Add(head);
        }
        if (item.Match.Length > 0 && item.Match != "片名")
            body.Children.Add(Text("匹配 · " + item.Match, 12, true));
        if (item.Source == SearchSource.Drive && item.LinkedTitle.Length > 0)
            body.Children.Add(Text($"来自《{item.LinkedTitle}》的文件，按作品片名匹配。", 13));
        if (item.FilePath.Length > 0)
        {
            var path = Text(item.FilePath, 13);
            path.IsTextSelectionEnabled = true;
            body.Children.Add(path);
        }
        void People(string label, string[]? names)
        {
            if (names is not { Length: > 0 }) return;
            var line = Text(label + "  " + string.Join("、", names.Take(full ? 15 : 3)), 13);
            if (!full) { line.MaxLines = 2; line.TextTrimming = TextTrimming.CharacterEllipsis; }
            body.Children.Add(line);
        }
        People("导演", item.Directors);
        People("演员", item.Actors);
        if (item.Overview.Length > 0)
        {
            var synopsis = Text(item.Overview, 13);
            if (!full) { synopsis.MaxLines = 3; synopsis.TextTrimming = TextTrimming.CharacterEllipsis; }
            body.Children.Add(synopsis);
        }
        if (item.Entry?.Analysis is { } data)
        {
            if (data.Qualities is { Length: > 0 })
                body.Children.Add(Text("已核实画质  " + string.Join(" · ", data.Qualities), 13));
            body.Children.Add(Text($"索引文件 {data.FileCount} 个 · 多版本 {data.VersionGroups} 组", 12, true));
            if (full)
                foreach (var line in data.Lines ?? []) body.Children.Add(Text(line, 12, true));
        }
        if (item.Favorite is { } favorite)
            body.Children.Add(Text(string.Join("  ", new[] { "★ 本地收藏", favorite.Folder }
                .Concat(favorite.Tags.Select(t => "#" + t)).Where(s => s.Length > 0)), 12));
        if (!full)
        {
            var more = ActionButton("查看详情  →");
            more.Click += (_, _) => OpenDetails(item);
            body.Children.Add(more);
        }
        else
        {
            if (item.Entry is { } local)
            {
                var open = ActionButton("打开客户端详情");
                open.Click += (_, _) => { _navigate = local; _dialog.Hide(); };
                body.Children.Add(open);
                body.Children.Add(Text("本地索引可能包含已移出的作品，实际可用性以客户端为准。", 12, true));
            }
            if ((item.Source & SearchSource.Online) != 0)
            {
                body.Children.Add(Text($"在线资料来自 TMDB · {item.Id}。演职员仅展示命中的人物或本地索引记录。", 12, true));
                if (LibraryCatalog.ValidKey($"{item.Type}:{item.Id}"))
                {
                    string kind = item.Type == 2 ? "movie" : "tv";
                    body.Children.Add(new HyperlinkButton
                    {
                        Content = "在 TMDB 查看作品",
                        NavigateUri = new Uri($"https://www.themoviedb.org/{kind}/{item.Id}")
                    });
                }
            }
            AddCopy(item.Type == 1 ? "复制文件名" : "复制片名", item.Title);
            if (item.Source == SearchSource.Drive && item.FilePath.Length > 0)
                AddCopy("复制文件路径", item.FilePath);

            void AddCopy(string label, string value)
            {
                var copy = ActionButton(label);
                copy.Click += (_, _) =>
                {
                    try
                    {
                        var data = new DataPackage();
                        data.SetText(value);
                        Clipboard.SetContent(data);
                        copy.Content = label + " ✓";
                    }
                    catch { copy.Content = "复制失败，可手动选中文字"; }
                };
                body.Children.Add(copy);
            }
        }
        return new Border
        {
            Child = body, Background = new SolidColorBrush(Color.FromArgb(14, 128, 128, 128)),
            CornerRadius = new CornerRadius(11), VerticalAlignment = VerticalAlignment.Top
        };
    }

    private static string Origin(SearchHit item) => item.Source switch
    {
        SearchSource.Library => "本地索引",
        SearchSource.Drive => item.LinkedTitle.Length == 0 ? "网盘文件" : $"关联作品 · {item.LinkedTitle}",
        SearchSource.Online => "TMDB 在线",
        _ => "本地索引 + TMDB"
    };

    private static string Description(SearchHit item)
    {
        string kind = item.Type == 2 ? "电影" : item.Type == 3 ? "剧集" : "视频文件";
        string size = item.Bytes is > 0 ? $"{item.Bytes.Value / 1048576d:0.##} MiB" : "";
        return string.Join(" · ", new[] { item.Year, kind, size, item.Vote.Length > 0 ? "评分 " + item.Vote : "" }
            .Where(s => s.Length > 0));
    }

    private static Border Cover(SearchHit item, double width, double height)
    {
        var grid = new Grid();
        grid.Children.Add(new FontIcon { Glyph = item.Type == 1 ? "\uE8A5" : "\uE8B2", Opacity = 0.48, FontSize = 20 });
        if (Uri.TryCreate(item.Poster, UriKind.Absolute, out var url) && url.Scheme is "https" or "http")
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            grid.Children.Add(image);
            _ = ActorFilmographyPatches.LoadPosterThumbAsync(image, item.Poster, item.Type == 2
                ? ImageCacheService.ImageCacheType.EmFilmImageCache : ImageCacheService.ImageCacheType.EmTVSeriesImageCache);
        }
        return new Border
        {
            Width = width, Height = height, CornerRadius = new CornerRadius(6), Child = grid,
            Background = new SolidColorBrush(Color.FromArgb(32, 128, 128, 128))
        };
    }
}
