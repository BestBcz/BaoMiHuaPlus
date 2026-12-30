using BaoMiHuaPlus.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace BaoMiHuaPlus.Helpers;

internal sealed partial class GlobalSearchDialog
{
    private const int PageSize = 4;
    private static int _open;
    private static readonly (SearchSource Source, string Name)[] Tabs =
    [
        (SearchSource.All, "综合"), (SearchSource.Library, "媒体库"),
        (SearchSource.Drive, "网盘"), (SearchSource.Online, "在线")
    ];

    private readonly ModConfig _config = ModConfig.Current;
    private readonly SearchSession _session = new(ModConfig.Current);
    private readonly ContentDialog _dialog;
    private readonly Grid _body = new() { RowSpacing = 9 };
    private readonly TextBox _text = new()
    {
        PlaceholderText = "片名、演员、导演或文件名", MaxLength = SearchPreferences.QueryLimit,
        FontSize = 16, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
    };
    private readonly Button _search = ActionButton("搜索");
    private readonly Button _options = ActionButton("筛选");
    private readonly Button _view = ActionButton("海报");
    private readonly Button _back = ActionButton("返回");
    private readonly Button _prev = ActionButton("上一页"), _next = ActionButton("下一页");
    private readonly Button[] _tabs = Tabs.Select(t => ActionButton(t.Name)).ToArray();
    private readonly ComboBox _field = Pick("匹配字段", "全部字段", "片名 / 文件名", "导演", "演员");
    private readonly ComboBox _type = Pick("结果类型", "所有类型", "文件", "电影", "剧集");
    private readonly ComboBox _sort = Pick("结果排序", "默认排序", "较新优先", "较早优先", "名称排序");
    private readonly TextBox _year = new() { PlaceholderText = "年份", MaxLength = 4, MinWidth = 0 };
    private readonly Grid _filters = new() { ColumnSpacing = 6, RowSpacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = Text("", 12, true), _note = Text("", 12, true);
    private readonly TextBlock _page = Text("", 12, true);
    private readonly ScrollViewer _scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private SearchSource _scope = SearchSource.All;
    private SearchHit[] _items = [];
    private SearchHit? _details;
    private LibraryEntry? _navigate;
    private int _current;
    private bool _posters, _disposed, _ready, _compact, _editingFilters, _composing;
    private string _warning = "";

    internal static async Task ShowAsync(Page page)
    {
        if (page.XamlRoot is not { } root || Interlocked.Exchange(ref _open, 1) != 0) return;
        try
        {
            var search = new GlobalSearchDialog(root);
            void Resize(XamlRoot sender, XamlRootChangedEventArgs args) => search.Resize(sender);
            root.Changed += Resize;
            try { await ThemeUiHelper.ShowDialogAsync(search._dialog); }
            finally { root.Changed -= Resize; search.Stop(); }
            if (search._navigate is { } entry && page.IsLoaded)
                LibraryDialog.OpenEntry(page, entry);
        }
        catch (Exception ex)
        {
            ModLog.Warn($"Global search unavailable ({ex.GetType().Name})");
            try
            {
                if (page.IsLoaded && page.XamlRoot != null)
                    await UpdateUiHelper.ShowSimpleDialogAsync(page.XamlRoot, "全局搜索", "暂时无法打开，请稍后重试。");
            }
            catch { }
        }
        finally { Volatile.Write(ref _open, 0); }
    }

    private GlobalSearchDialog(XamlRoot root)
    {
        _posters = _config.Search.Posters;
        _dialog = new ContentDialog { XamlRoot = root, Title = "全局搜索", Content = _body, CloseButtonText = "关闭" };
        _dialog.Resources["ContentDialogMaxWidth"] = 880d;
        _dialog.Opened += (_, _) =>
        {
            _ready = true;
            _text.Focus(FocusState.Programmatic);
            QueueLocal();
        };
        _dialog.Closed += (_, _) => Stop();
        AutomationProperties.SetName(_text, "搜索片名、演员、导演或文件名");
        AutomationProperties.SetName(_year, "四位年份，留空不限");
        ToolTipService.SetToolTip(_search, "在当前范围搜索。综合查询包含适用的网盘和在线来源。");
        _text.PreviewKeyDown += Navigate;
        _text.TextCompositionStarted += (_, _) =>
        {
            _composing = true;
            _delay.Stop();
        };
        _text.TextCompositionEnded += (_, _) =>
        {
            _composing = false;
            QueueLocal();
        };
        _dialog.PreviewKeyDown += (_, e) =>
        {
            if (!_composing && e.Key == VirtualKey.Escape && _details != null)
            {
                e.Handled = true;
                Back();
            }
        };
        _text.TextChanged += (_, _) => QueueLocal();
        _year.TextChanged += (_, _) => QueueLocal();
        _field.SelectionChanged += (_, _) => QueueLocal();
        _type.SelectionChanged += (_, _) => QueueLocal();
        _sort.SelectionChanged += (_, _) => { _current = 0; _items = []; _details = null; Refresh(); };
        _delay.Tick += Debounced;
        _search.Click += async (_, _) =>
        {
            if ((_session.Pending & (SearchSource.Drive | SearchSource.Online)) != 0)
            {
                _session.Cancel();
                _warning = "已取消。已返回的结果仍可查看。";
                Refresh();
            }
            else await RunAsync(true);
        };
        _options.Click += (_, _) => _filters.Visibility = _filters.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        _view.Click += (_, _) =>
        {
            _posters = !_posters;
            _details = null;
            Save(_config.Search with { Posters = _posters });
            Refresh();
        };
        _prev.Click += (_, _) => Select((_current / PageSize - 1) * PageSize);
        _next.Click += (_, _) => Select((_current / PageSize + 1) * PageSize);
        _back.Click += (_, _) => Back();

        Add(Row(_text, _search));
        var nav = new Grid { ColumnSpacing = 3 };
        for (int i = 0; i < _tabs.Length; i++)
        {
            var source = Tabs[i].Source;
            var tab = _tabs[i];
            tab.HorizontalAlignment = HorizontalAlignment.Stretch;
            tab.Padding = new Thickness(3, 6, 3, 6);
            tab.Click += (_, _) =>
            {
                if (_scope == source) return;
                _scope = source;
                _details = null; _current = 0; _items = []; _warning = "";
                _delay.Stop();
                Refresh();
                LoadMissingLibrary();
            };
            nav.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(tab, i);
            nav.Children.Add(tab);
        }
        Add(nav);
        var reset = ActionButton("重置");
        reset.Click += (_, _) =>
        {
            _editingFilters = true;
            _field.SelectedIndex = _type.SelectedIndex = 0;
            _year.Text = "";
            _editingFilters = false;
            QueueLocal();
        };
        foreach (var element in new FrameworkElement[] { _field, _type, _year, reset })
            _filters.Children.Add(element);
        Add(_filters);
        _note.MaxLines = 3;
        _note.TextTrimming = TextTrimming.CharacterEllipsis;
        Add(_note);
        Add(Row(_sort, _options, _view));
        _status.MaxLines = 3;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        Add(_status);
        Add(_scroller, true);
        Add(Row(_page, _back, _prev, _next));
        Resize(root);
    }

    private void Add(FrameworkElement control, bool stretch = false)
    {
        Grid.SetRow(control, _body.RowDefinitions.Count);
        _body.RowDefinitions.Add(new RowDefinition { Height = stretch
            ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        _body.Children.Add(control);
    }

    private void Resize(XamlRoot root)
    {
        if (_disposed) return;
        double width = Math.Clamp(root.Size.Width - 110, 248, 788);
        double height = Math.Clamp(root.Size.Height - 207, 373, 620);
        if (_body.Width == width && _body.Height == height) return;
        _body.Width = width; _body.Height = height;
        _compact = width < 585;
        int columns = width < 470 ? 2 : 4;
        _filters.ColumnDefinitions.Clear();
        _filters.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            _filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4 / columns; i++) _filters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < 4; i++)
        {
            var element = (FrameworkElement)_filters.Children[i];
            Grid.SetRow(element, i / columns);
            Grid.SetColumn(element, i % columns);
        }
        _body.RowSpacing = height < 450 ? 4 : 9;
        _note.MaxLines = _status.MaxLines = height < 430 ? 2 : 3;
        if (_ready) Render();
    }

    private void Navigate(object sender, KeyRoutedEventArgs e)
    {
        if (_composing || _details != null || _items.Length == 0 || _delay.IsEnabled) return;
        if (e.Key == VirtualKey.Enter) { e.Handled = true; OpenDetails(_items[_current]); }
        if (e.Key is VirtualKey.Down or VirtualKey.Up)
        {
            e.Handled = true;
            Select(_current + (e.Key == VirtualKey.Up ? -1 : 1));
        }
    }

    private SearchQuery ReadQuery() => new(_text.Text.Trim(), (SearchField)Math.Max(0, _field.SelectedIndex),
        Math.Max(0, _type.SelectedIndex), _year.Text.Trim());

    private void QueueLocal()
    {
        if (!_ready || _disposed || _editingFilters || _composing) return;
        _delay.Stop();
        _session.Cancel(clear: true);
        _current = 0; _items = []; _details = null; _warning = "";
        Refresh();
        if ((_scope & SearchSource.Library) != 0) _delay.Start();
    }

    // Changing tabs must keep completed remote results. If a request is still
    // running, its completion will fill the missing local tab without cancelling it.
    private void LoadMissingLibrary()
    {
        if (_disposed || _composing || _session.Pending != 0 || _session.Batch(SearchSource.Library) != null) return;
        if (SearchSession.Targets(ReadQuery(), _scope, false) == SearchSource.Library)
            _delay.Start();
    }

    private async void Debounced(object? sender, object args)
    {
        _delay.Stop();
        if (!_disposed) await RunAsync(false);
    }

    private async Task RunAsync(bool submitted)
    {
        _delay.Stop();
        if (_disposed) return;
        try
        {
            var query = ReadQuery();
            _warning = "";
            if (query.Year.Length != 0 && (query.Year.Length != 4 || !query.Year.All(char.IsAsciiDigit)))
            {
                _warning = "请输入四位年份，或清空年份。";
                Refresh();
                return;
            }
            if (submitted) Remember(query.Text);
            _current = 0; _details = null;
            var scope = _scope;
            await _session.RunAsync(query, scope, submitted, Refresh);
            if (!_disposed && _scope != scope && _session.Query == query)
                LoadMissingLibrary();
        }
        catch (Exception ex)
        {
            ModLog.Warn($"Search view interrupted ({ex.GetType().Name})");
            if (!_disposed) _status.Text = "查询未完成，请重试。";
        }
    }

    private void Save(SearchPreferences preferences)
    {
        _warning = _config.TrySaveSearch(preferences) ? "" : "设置写入失败，未保存本次更改。";
    }

    private void Remember(string text)
    {
        if (_config.Search.Remember && text.Length > 0 && _config.Search.Recent?.FirstOrDefault() != text)
            Save(_config.Search.Record(text));
    }

    private void Stop()
    {
        if (_disposed) return;
        _disposed = true;
        _delay.Stop();
        _delay.Tick -= Debounced;
        _session.Dispose();
    }

    private void Refresh()
    {
        if (_disposed || !_ready) return;
        var query = ReadQuery();
        var target = SearchSession.Targets(query, _scope, true);
        var old = _details ?? _items.ElementAtOrDefault(_current);
        _items = _session.Results(_scope, (SearchSort)Math.Max(0, _sort.SelectedIndex));
        if (old != null && _items.Length > 0)
        {
            int existing = Array.FindIndex(_items, item => ReferenceEquals(old, item) ||
                old.Type > 1 && old.Id.Length > 0 && old.Type == item.Type && old.Id == item.Id);
            if (existing >= 0)
            {
                _current = existing;
                if (_details != null) _details = _items[existing];
            }
        }
        _current = Math.Clamp(_current, 0, Math.Max(0, _items.Length - 1));
        bool working = (_session.Pending & (SearchSource.Drive | SearchSource.Online)) != 0;
        _search.Content = working ? "取消" : _scope switch
        {
            SearchSource.Library => "搜本地",
            SearchSource.Drive => "搜网盘",
            SearchSource.Online => "查 TMDB",
            _ => "综合搜索"
        };
        _search.IsEnabled = working || (target != 0 && query.Text.Length > 0);
        _view.Content = _posters ? "切到列表" : "切到海报";
        _options.Content = query.Year.Length > 0 || query.Type != 0 || query.Field != SearchField.All ? "筛选 •" : "筛选";
        var labels = new List<string>();
        for (int i = 0; i < Tabs.Length; i++)
        {
            var (s, name) = Tabs[i];
            var tab = _tabs[i];
            tab.FontWeight = s == _scope ? FontWeights.SemiBold : FontWeights.Normal;
            tab.BorderThickness = new Thickness(1, 1, 1, s == _scope ? 3 : 1);
            tab.Content = s == _scope ? "✓ " + name : name;
            AutomationProperties.SetName(tab, s == _scope ? name + "，已选择" : name);
            if (s == SearchSource.All || (s & _scope) == 0) continue;
            var batch = _session.Batch(s);
            string state = (_session.Pending & s) != 0 ? "查询中" :
                batch == null ? "未查询" : batch.Status.Length > 0
                ? (batch.Items.Length > 0 ? batch.Items.Length + " 项 · " : "") + batch.Status
                : batch.Items.Length + " 项";
            labels.Add(name + " " + state);
        }
        _status.Text = _warning.Length > 0 ? _warning : string.Join("   /   ", labels);
        ToolTipService.SetToolTip(_status, _status.Text);
        string drive = string.IsNullOrEmpty(_config.Search.DriveRoot) ? "客户端可见视频" : "所选挂载目录";
        if (target == 0 && query.Text.Length > 0)
            _note.Text = "当前条件不适用于此来源，请调整年份、类型或匹配字段。";
        else if (_scope == SearchSource.Library)
            _note.Text = "只查本地索引，支持拼音、首字母及标签。可在「打开媒体库」中扫描更新。";
        else if (_scope == SearchSource.Drive)
            _note.Text = "点击搜索，仅按视频文件名查找" + drive + "。在全局搜索设置中切换范围。";
        else if (_scope == SearchSource.Online)
            _note.Text = "点击「查 TMDB」才发送关键词。请在「演员作品」配置 TMDB 凭据。";
        else
            _note.Text = "输入只查本地。点击「综合搜索」还会按筛选条件查询" + drive + "和已配置的 TMDB。";
        ToolTipService.SetToolTip(_note, _note.Text);
        Render();
    }

    private static Button ActionButton(string text) => new()
    {
        Content = text, Padding = new Thickness(9, 5, 9, 5), MinWidth = 0, FontSize = 13
    };

    private static TextBlock Text(string value, double size = 14, bool muted = false) => new()
    {
        Text = value, FontSize = size, Opacity = muted ? 0.78 : 1, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static ComboBox Pick(string name, params string[] values)
    {
        var box = new ComboBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 13 };
        AutomationProperties.SetName(box, name);
        foreach (var value in values) box.Items.Add(value);
        box.SelectedIndex = 0;
        return box;
    }

    private static Grid Row(FrameworkElement left, params FrameworkElement[] rest)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(left);
        foreach (var element in rest)
        {
            Grid.SetColumn(element, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(element);
        }
        return grid;
    }
}
