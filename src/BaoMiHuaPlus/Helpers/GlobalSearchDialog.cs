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
    private const int PageSize = 12;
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
    private readonly Button _moreOnline = ActionButton("加载更多");
    private readonly CheckBox _linked = new()
    {
        Content = "关联作品", FontSize = 13, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button _options = ActionButton("筛选");
    private readonly Button _view = ActionButton("海报");
    private readonly Button _back = ActionButton("返回");
    private readonly Button _prev = ActionButton("上一页"), _next = ActionButton("下一页");
    private readonly Button[] _tabs = Tabs.Select(t => ActionButton(t.Name)).ToArray();
    private readonly ComboBox _field = Pick("匹配字段", "全部字段", "片名 / 文件名", "导演", "演员");
    private readonly ComboBox _type = Pick("结果类型", "所有类型", "文件", "电影", "剧集");
    private readonly ComboBox _sort = Pick("结果排序", "默认排序", "较新优先", "较早优先", "名称排序", "评分从高到低", "收藏优先");
    private readonly ComboBox _favorite = Pick("本地收藏", "不限收藏", "已收藏", "未收藏");
    private readonly ComboBox _quality = Pick("已核实画质", "所有画质", "8K", "4K", "1440p", "1080p", "720p");
    private readonly TextBox _year = new() { PlaceholderText = "年份", MaxLength = 4, MinWidth = 0 };
    private readonly Grid _filters = new() { ColumnSpacing = 6, RowSpacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = Text("", 12, true), _note = Text("", 12, true);
    private readonly TextBlock _page = Text("", 12, true);
    private readonly ScrollViewer _scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ScrollViewer _preview = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Grid _results = new();
    private readonly Grid _toolbar = new() { ColumnSpacing = 6, RowSpacing = 4 };
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private SearchSource _scope = SearchSource.All;
    private SearchHit[] _items = [];
    private SearchHit? _details;
    private LibraryEntry? _navigate;
    private int _current;
    private bool _posters, _disposed, _ready, _compact, _editingFilters, _composing;
    private string _warning = "";
    private bool _anchored;
    private SearchSource PendingRemote => _session.Pending & _scope & (SearchSource.Drive | SearchSource.Online);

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
        ToolTipService.SetToolTip(_linked, "勾选后重新搜索，也会列出片名匹配且有真实路径的关联视频。");
        AutomationProperties.SetName(_linked, "网盘搜索包含关联作品文件");
        _linked.Click += (_, _) =>
        {
            _session.SetIncludeLinkedFiles(_linked.IsChecked == true);
            ResetSelection();
            _warning = "";
            Refresh();
            _text.Focus(FocusState.Programmatic);
        };
        _moreOnline.Click += async (_, _) =>
        {
            if (_disposed || _composing || _delay.IsEnabled || _details != null ||
                (_scope & SearchSource.Online) == 0 || (_session.Pending & SearchSource.Online) != 0) return;
            _warning = "";
            _text.Focus(FocusState.Programmatic);
            try { await _session.LoadMoreOnlineAsync(Refresh); }
            catch (Exception ex)
            {
                ModLog.Warn($"TMDB page unavailable ({ex.GetType().Name})");
                if (!_disposed) _status.Text = "暂时无法加载更多，请重试。";
            }
        };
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
        _favorite.SelectionChanged += (_, _) => QueueLocal();
        _quality.SelectionChanged += (_, _) => QueueLocal();
        _sort.SelectionChanged += (_, _) => { ResetSelection(); Refresh(); };
        _delay.Tick += Debounced;
        _search.Click += async (_, _) =>
        {
            _text.Focus(FocusState.Programmatic);
            if (PendingRemote != 0)
            {
                _session.Cancel(PendingRemote, byUser: true);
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
            _shownPage = -1;
            _revealSelection = _anchored;
            Save(_config.Search with { Posters = _posters });
            Refresh();
            _text.Focus(FocusState.Programmatic);
        };
        void TurnPage(int step)
        {
            Select((_current / PageSize + step) * PageSize);
            _text.Focus(FocusState.Programmatic);
        }
        _prev.Click += (_, _) => TurnPage(-1);
        _next.Click += (_, _) => TurnPage(1);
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
                ResetSelection();
                _warning = "";
                _delay.Stop();
                Refresh();
                LoadMissingLibrary();
                _text.Focus(FocusState.Programmatic);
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
            _field.SelectedIndex = _type.SelectedIndex = _favorite.SelectedIndex = _quality.SelectedIndex = 0;
            _year.Text = "";
            _editingFilters = false;
            QueueLocal();
        };
        foreach (var element in new FrameworkElement[] { _field, _type, _year, _favorite, _quality, reset })
            _filters.Children.Add(element);
        _note.MaxLines = 2;
        _note.TextTrimming = TextTrimming.CharacterEllipsis;
        _toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var control in new FrameworkElement[] { _note, _sort, _options, _view })
        {
            _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _toolbar.Children.Add(control);
        }
        Add(_toolbar);
        Add(_filters);
        _status.MaxLines = 3;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        Add(Row(_status, _linked, _moreOnline));
        _results.ColumnDefinitions.Add(new ColumnDefinition());
        _results.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(_preview, 1);
        _results.Children.Add(_scroller);
        _results.Children.Add(_preview);
        Add(_results, true);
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
        double height = Math.Clamp(root.Size.Height - 207, 320, 706);
        if (_body.Width == width && _body.Height == height) return;
        _body.Width = width; _body.Height = height;
        _compact = width < 585;
        _sort.Width = _compact ? double.NaN : 155;
        _toolbar.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        Grid.SetColumnSpan(_note, _compact ? 4 : 1);
        for (int i = 1; i <= 3; i++)
        {
            var control = (FrameworkElement)_toolbar.Children[i];
            Grid.SetColumn(control, _compact ? i - 1 : i);
            Grid.SetRow(control, _compact ? 1 : 0);
        }
        int columns = width < 390 ? 2 : width < 700 ? 3 : 6;
        _filters.ColumnDefinitions.Clear();
        _filters.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++)
            _filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 6 / columns; i++) _filters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < 6; i++)
        {
            var element = (FrameworkElement)_filters.Children[i];
            Grid.SetRow(element, i / columns);
            Grid.SetColumn(element, i % columns);
        }
        _body.RowSpacing = height < 450 ? 4 : 9;
        _status.MaxLines = height < 430 ? 2 : 3;
        _note.MaxLines = height < 430 ? 1 : 2;
        if (_ready) Refresh();
    }

    private void Navigate(object sender, KeyRoutedEventArgs e)
    {
        if (_composing || _details != null || _items.Length == 0 || _delay.IsEnabled) return;
        if (e.Key == VirtualKey.Enter) { e.Handled = true; OpenDetails(_items[_current]); }
        if (e.Key is VirtualKey.Down or VirtualKey.Up or VirtualKey.PageUp or VirtualKey.PageDown)
        {
            e.Handled = true;
            Select(_current + (e.Key switch
            {
                VirtualKey.Up => -1, VirtualKey.PageUp => -PageSize, VirtualKey.PageDown => PageSize, _ => 1
            }));
        }
    }

    private SearchQuery ReadQuery(out string error) => SearchSyntax.Parse(new(_text.Text.Trim(),
        (SearchField)Math.Max(0, _field.SelectedIndex), Math.Max(0, _type.SelectedIndex), _year.Text.Trim(),
        Favorite: _favorite.SelectedIndex switch { 1 => true, 2 => false, _ => null },
        Quality: _quality.SelectedIndex > 0 ? (string)_quality.SelectedItem : "",
        IncludeLinkedFiles: _linked.IsChecked == true && string.IsNullOrEmpty(_config.Search.DriveRoot)), out error);

    private void ResetSelection()
    {
        _current = 0; _items = []; _details = null; _anchored = false;
        _shownPage = -1;
    }

    private void QueueLocal()
    {
        if (!_ready || _disposed || _editingFilters || _composing) return;
        _delay.Stop();
        _session.Cancel(clear: true);
        ResetSelection();
        _warning = "";
        Refresh();
        LoadMissingLibrary();
    }

    // The local tab can start immediately, even while remote sources are busy.
    private void LoadMissingLibrary()
    {
        if (_disposed || _composing || (_session.Pending & SearchSource.Library) != 0 ||
            _session.Batch(SearchSource.Library) != null) return;
        var query = ReadQuery(out string error);
        if (error.Length == 0 && SearchSession.Targets(query, _scope, false) == SearchSource.Library)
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
            var query = ReadQuery(out string error);
            _warning = "";
            if (error.Length != 0) { Refresh(); return; }
            if (submitted) Remember(_text.Text.Trim());
            _details = null;
            await _session.RunAsync(query, _scope, submitted, Refresh);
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
        var query = ReadQuery(out string error);
        var target = SearchSession.Targets(query, _scope, true);
        var old = _details ?? (_anchored ? _items.ElementAtOrDefault(_current) : null);
        _items = _session.Results(_scope, (SearchSort)Math.Max(0, _sort.SelectedIndex));
        if (old != null && _items.Length > 0)
        {
            int existing = Array.FindIndex(_items, item => ReferenceEquals(old, item) ||
                old.Type > 1 && old.Id.Length > 0 && old.Type == item.Type && old.Id == item.Id);
            if (existing >= 0)
            {
                if (_details == null && existing != _current) _revealSelection = true;
                _current = existing;
                if (_details != null) _details = _items[existing];
            }
        }
        _current = Math.Clamp(_current, 0, Math.Max(0, _items.Length - 1));
        bool working = PendingRemote != 0;
        var buttonScope = target == 0 || error.Length > 0 ? _scope : target;
        if (_scope == SearchSource.All && query.Type == 1) buttonScope = SearchSource.Drive;
        _search.Content = working ? "取消" : buttonScope switch
        {
            SearchSource.Library => "搜本地",
            SearchSource.Drive => "搜网盘",
            SearchSource.Online => "查 TMDB",
            _ => "综合搜索"
        };
        _search.IsEnabled = working || (error.Length == 0 && target != 0 && _text.Text.Trim().Length > 0);
        bool clientDrive = string.IsNullOrEmpty(_config.Search.DriveRoot);
        bool allowLinked = clientDrive && _details == null && (_scope & SearchSource.Drive) != 0 &&
            error.Length == 0 && !query.LocalOnly && query.Type is 0 or 1 && query.Year.Length == 0 &&
            query.Field is SearchField.All or SearchField.Title;
        _linked.Visibility = allowLinked ? Visibility.Visible : Visibility.Collapsed;
        var online = _session.Batch(SearchSource.Online);
        bool canLoad = _details == null && (_scope & SearchSource.Online) != 0 &&
            online is { NextPage: >= 2 and <= 5 };
        _moreOnline.Visibility = canLoad ? Visibility.Visible : Visibility.Collapsed;
        _moreOnline.IsEnabled = canLoad && (_session.Pending & SearchSource.Online) == 0;
        if (canLoad)
        {
            _moreOnline.Content = _moreOnline.IsEnabled ? $"加载 TMDB 第 {online!.NextPage} 页" : "加载中…";
            ToolTipService.SetToolTip(_moreOnline, "向 TMDB 请求下一页并合并结果，保留已加载的条目。");
        }
        if (_compact && canLoad && _scope == SearchSource.All)
            _linked.Visibility = Visibility.Collapsed;
        _view.Content = _posters ? "切到列表" : "切到海报";
        _options.Content = query.Year.Length > 0 || query.Type != 0 || query.Field != SearchField.All ||
            query.LocalOnly ? "筛选 •" : "筛选";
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
            if (_scope == SearchSource.All && (target & s) == 0) continue;
            string state = (target & s) == 0 ? "不适用" : (_session.Pending & s) != 0 ? "查询中" :
                batch == null ? s == SearchSource.Online && string.IsNullOrWhiteSpace(_config.TmdbApiKey)
                    ? "未配置" : "待查询" : batch.Status.Length > 0
                ? (batch.Items.Length > 0 ? batch.Items.Length + " 项 · " : "") + batch.Status
                : batch.Items.Length + " 项";
            if ((_session.Cancelled & s) != 0)
                state = batch == null ? "已取消" : "已取消加载 · " + state;
            labels.Add(name + " " + state);
        }
        if (_warning.Length > 0) labels.Insert(0, _warning);
        _status.Text = error.Length > 0 ? error : target == 0
            ? SearchSession.UnavailableReason(query, _scope) : string.Join("   /   ", labels);
        ToolTipService.SetToolTip(_status, _status.Text);
        string drive = clientDrive ? "客户端可见视频" : "所选挂载目录";
        if (error.Length > 0)
            _note.Text = "多个条件间请用空格分隔。";
        else if ((_scope == SearchSource.Drive || target == SearchSource.Drive) && query.IncludeLinkedFiles)
            _note.Text = "网盘查文件名，并核对匹配片名下的视频路径。";
        else if (_scope == SearchSource.Drive || target == SearchSource.Drive)
            _note.Text = "按视频文件名查找" + drive + "，点击「搜网盘」查询。";
        else if (_scope == SearchSource.Online)
            _note.Text = "点击「查 TMDB」才发送关键词。凭据可在「演员作品」中配置。";
        else if (allowLinked && query.IncludeLinkedFiles)
            _note.Text = "综合搜索包含网盘关联文件和已配置的 TMDB。";
        else if (query.Text.Length == 0 && !query.LocalOnly)
            _note.Text = "支持拼音和组合条件，如「类型:电影 年份:2025」。";
        else if (target == SearchSource.Library)
            _note.Text = "当前条件只查本地索引。缺少作品时可在媒体库中扫描更新。";
        else
            _note.Text = (target & SearchSource.Drive) != 0
                ? "输入只查本地。「综合搜索」还会查" + drive + "和已配置的 TMDB。"
                : "输入只查本地。「综合搜索」还会查已配置的 TMDB。";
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
