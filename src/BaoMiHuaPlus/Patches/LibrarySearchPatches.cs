using System.Reflection;
using System.Runtime.CompilerServices;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.ViewModels;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace BaoMiHuaPlus.Patches;

internal static class LibrarySearchPatches
{
    private static readonly ConditionalWeakTable<ShellPage, Suggestions> Shells = new();
    private static readonly ConditionalWeakTable<SearchVideoPage, LibraryResults> Pages = new();
    private static readonly FieldInfo? SearchBox = AccessTools.DeclaredField(typeof(ShellPage), "mf");
    private static readonly FieldInfo? Keyword = AccessTools.DeclaredField(typeof(SearchVideoPage), "LX");

    internal static void Install(Harmony harmony) =>
        PatchGroup.Install(harmony, typeof(LibrarySearchPatches), "library_search", "媒体库搜索与片名联想", group =>
        {
            if (typeof(ShellPage).Assembly.GetName().Version != new Version(1, 2, 8, 0) ||
                SearchBox?.FieldType != typeof(AutoSuggestBox) || Keyword?.FieldType != typeof(string))
                throw new MissingFieldException("1.2.8 search controls");
            var shell = typeof(ShellPage);
            group.Add(AccessTools.Constructor(shell, [typeof(ShellViewModel)]), postfix: nameof(Attach));
            group.Add(AccessTools.DeclaredMethod(shell, nameof(ShellPage.NavViewSearchBoxKeyboardAcceleratorFocus_OnInvoked)),
                nameof(FocusSearch));
            group.Add(AccessTools.DeclaredMethod(shell, "A", [typeof(AutoSuggestBox),
                typeof(AutoSuggestBoxTextChangedEventArgs)]), nameof(TextChanged));
            group.Add(AccessTools.DeclaredMethod(shell, "A", [typeof(AutoSuggestBox),
                typeof(AutoSuggestBoxSuggestionChosenEventArgs)]), nameof(Choose));
            group.Add(AccessTools.DeclaredMethod(shell, "A", [typeof(AutoSuggestBox),
                typeof(AutoSuggestBoxQuerySubmittedEventArgs)]), nameof(Submit));
            var search = AccessTools.DeclaredMethod(typeof(SearchVideoPage),
                nameof(SearchVideoPage.OnSearchAllVideoList), Type.EmptyTypes);
            if (search?.ReturnType != typeof(Task)) throw new MissingMethodException("OnSearchAllVideoList");
            group.Add(search, nameof(ShowResults));
        });

    private static void Attach(ShellPage __instance)
    {
        try
        {
            if (SearchBox?.GetValue(__instance) is not AutoSuggestBox box) return;
            Shells.Add(__instance, new Suggestions(__instance, box));
            TitleBarSearch.Attach(__instance, box);
        }
        catch (Exception ex) { Warn(ex); }
    }

    // Ctrl+F should not open the sidebar when the shared input is already in the title bar.
    private static bool FocusSearch(ShellPage __instance, KeyboardAcceleratorInvokedEventArgs? __1)
    {
        if (SearchBox?.GetValue(__instance) is not AutoSuggestBox { Parent: Grid { Name: "TitleBarArea" } } box ||
            !box.Focus(FocusState.Keyboard)) return true;
        if (__1 != null) __1.Handled = true;
        return false;
    }

    private static bool TextChanged(ShellPage __instance, AutoSuggestBoxTextChangedEventArgs __1)
    {
        if (!Shells.TryGetValue(__instance, out var state)) return true;
        if (__1.Reason == AutoSuggestionBoxTextChangeReason.UserInput) state.Refresh();
        else if (__1.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange) state.StopIfChanged();
        return false;
    }

    // Arrow navigation raises SuggestionChosen. Only QuerySubmitted commits a click/Enter.
    private static bool Choose(ShellPage __instance, AutoSuggestBoxSuggestionChosenEventArgs __1) =>
        !Shells.TryGetValue(__instance, out var state) || !state.IsTitle(__1.SelectedItem);

    private static bool Submit(ShellPage __instance, AutoSuggestBoxQuerySubmittedEventArgs __1)
    {
        try
        {
            if (Shells.TryGetValue(__instance, out var state)) return state.Submit(__1);
        }
        catch (Exception ex) { Warn(ex); }
        return true;
    }

    // The shell still owns the route, back stack, header and the search text.
    private static bool ShowResults(SearchVideoPage __instance, ref Task __result)
    {
        try
        {
            if (Keyword?.GetValue(__instance) is not string text || string.IsNullOrWhiteSpace(text)) return true;
            var view = Pages.GetValue(__instance, static page => new LibraryResults(page));
            __result = view.SearchAsync(text);
            return false;
        }
        catch (Exception ex) { Warn(ex); return true; }
    }

    internal static void Open(Page page, SearchHit hit)
    {
        if (hit is { Type: 1, Native: { } v })
        {
            var item = new OtherVideosFileInfo(hit.Title, hit.Poster, v.id, v.file ?? new(), v.id);
            ShellPage.ShellNavigateToPage(page, typeof(OtherVideoDetailViewModel).FullName!, item, isNavigateNoCheck: true);
        }
        else if (hit.Entry is { } entry)
            LibraryDialog.OpenEntry(page, entry, hit.Native?.file);
    }

    internal static void Warn(Exception ex) => ModLog.Warn($"Library search ({ex.GetType().Name})");

    private sealed class Suggestions
    {
        private readonly ShellPage _shell;
        private readonly AutoSuggestBox _box;
        private readonly Dictionary<string, SearchHit> _titles = new();
        private CancellationTokenSource? _pending;
        private TextBox? _input;
        private bool _composing;
        private string _term = "";

        internal Suggestions(ShellPage shell, AutoSuggestBox box)
        {
            _shell = shell;
            _box = box;
            box.UpdateTextOnSelect = false;
            box.PlaceholderText = "搜片名、演员";
            ToolTipService.SetToolTip(box, "搜索媒体库  ·  Ctrl+F");
            ToolTipService.SetPlacement(box, PlacementMode.Bottom);
            box.CornerRadius = new CornerRadius(8);
            box.GotFocus += (_, _) =>
            {
                BindInput();
                if (string.IsNullOrWhiteSpace(box.Text)) Refresh();
            };
            box.Loaded += (_, _) => BindInput();
            // WinUI can stop delivering the field's own theme event after reparenting.
            shell.ActualThemeChanged += (_, _) => box.DispatcherQueue.TryEnqueue(ApplyTheme);
            box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Escape && !_composing) Stop();
            };
            box.Unloaded += (_, _) => Stop();
            box.LostFocus += (_, _) =>
            {
                if (!Focused) Stop();
            };
        }

        private static T? Find<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent is T match) return match;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (Find<T>(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
            return null;
        }

        private void BindInput()
        {
            var input = Find<TextBox>(_box);
            if (input == null) return;
            if (input == _input) { ApplyTheme(); return; }
            if (_input != null)
            {
                _input.TextCompositionStarted -= Composing;
                _input.TextCompositionEnded -= Composed;
            }
            _input = input;
            _input.TextCompositionStarted += Composing;
            _input.TextCompositionEnded += Composed;
            ApplyTheme();
        }

        // The pane can be created after the initial shell theme pass. In 1.2.8
        // its template also paints a white TextBox inside the AutoSuggestBox.
        private void ApplyTheme()
        {
            if (_input == null) return;
            bool dark = _box.ActualTheme == ElementTheme.Dark;
            if (new AccessibilitySettings().HighContrast)
            {
                foreach (Control control in new Control[] { _box, _input })
                {
                    control.ClearValue(Control.ForegroundProperty);
                    control.ClearValue(Control.BackgroundProperty);
                }
                _input.ClearValue(TextBox.PlaceholderForegroundProperty);
                _box.QueryIcon?.ClearValue(IconElement.ForegroundProperty);
                return;
            }
            var background = new SolidColorBrush(dark ? Color.FromArgb(255, 48, 55, 64) : Color.FromArgb(255, 253, 253, 253));
            var text = new SolidColorBrush(dark ? Color.FromArgb(255, 241, 244, 248) : Color.FromArgb(255, 35, 39, 46));
            _box.Background = _input.Background = background;
            _box.Foreground = _input.Foreground = text;
            if (_box.QueryIcon is { } icon) icon.Foreground = text;
            _input.PlaceholderForeground = new SolidColorBrush(dark
                ? Color.FromArgb(255, 191, 201, 214) : Color.FromArgb(255, 93, 98, 104));
            if (Find<Popup>(_box)?.Child is FrameworkElement popup)
            {
                popup.RequestedTheme = _box.ActualTheme;
                popup.MinWidth = Math.Min(330, Math.Max(0, (_box.XamlRoot?.Size.Width ?? 360) - 40));
            }
        }

        private bool Focused => _box.FocusState != FocusState.Unfocused ||
            _input is { FocusState: not FocusState.Unfocused };

        private void Composing(TextBox sender, TextCompositionStartedEventArgs args)
        {
            _composing = true;
            Stop();
            _box.IsSuggestionListOpen = false;
        }

        private void Composed(TextBox sender, TextCompositionEndedEventArgs args)
        {
            _composing = false;
            Refresh();
        }

        internal void Stop()
        {
            _pending?.Cancel();
            _pending = null;
        }

        // WinUI may report an x:Bind echo after the user event for the very same text.
        internal void StopIfChanged()
        {
            if (_box.Text.Trim() == _term) return;
            Stop();
            _titles.Clear();
            _shell.ViewModel.SearchSuggestions.Clear();
        }

        internal bool IsTitle(object? value) => value is string key && _titles.ContainsKey(key);

        internal bool Submit(AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (_composing) return false;
            Stop();
            var hit = args.ChosenSuggestion is string key ? _titles.GetValueOrDefault(key) : null;
            string text = hit == null ? args.QueryText?.Trim() ?? "" : _term;
            var config = ModConfig.Current;
            if (text.Length > 0 && config.Search.Remember)
                config.TrySaveSearch(config.Search.Record(text));
            if (hit == null) return true;
            _box.IsSuggestionListOpen = false;
            _shell.ViewModel.SearchSuggestions.Clear();
            _titles.Clear();
            Open(_shell, hit);
            return false;
        }

        internal async void Refresh()
        {
            Stop();
            if (_composing) return;
            using var pending = new CancellationTokenSource();
            _pending = pending;
            var ct = pending.Token;
            try
            {
                var text = _term = _box.Text.Trim();
                var list = _shell.ViewModel.SearchSuggestions;
                _titles.Clear();
                list.Clear();
                if (text.Length == 0)
                {
                    foreach (var item in ModConfig.Current.Search.Recent ?? []) list.Add(item);
                    _box.IsSuggestionListOpen = list.Count != 0;
                    return;
                }
                var query = SearchSyntax.Parse(new(text), out var error);
                if (error.Length > 0) return;
                await Task.Delay(150, ct);
                var local = await Task.Run(() => SearchMatcher.Find(LibrarySearch.Snapshot(ct), query, ct).Items, ct);
                void Add(IEnumerable<SearchHit> hits)
                {
                    if (ct.IsCancellationRequested || !_box.IsLoaded || _box.Text.Trim() != text ||
                        !Focused || _titles.Count == 6) return;
                    foreach (var hit in hits)
                    {
                        if (_titles.Values.Any(h => h.Key == hit.Key)) continue;
                        var kind = hit.Type == 2 ? "电影" : "剧集";
                        var label = string.Join(" · ", new[] { hit.Title, hit.Year, kind,
                            LibrarySearch.StorageLabel(hit.Storage) }.Where(v => v.Length > 0));
                        if (!_titles.TryAdd(label, hit)) continue;
                        list.Add(label);
                        if (list.Count >= 6) break;
                    }
                    _box.IsSuggestionListOpen = list.Count > 0;
                }
                Add(local);
                if (local.Length >= 6 || !LibrarySearch.CanQuery(query)) return;
                await Task.Delay(250, ct);
                if (!Focused || _box.Text.Trim() != text) return;
                var page = await LibrarySearch.RequestAsync(query.Text, 1, false, ct);
                var native = LibrarySearch.Merge(local, page.Items, ModConfig.Current.FavoriteSnapshot(), ct);
                Add(SearchMatcher.Find(native, query, ct, query.Text).Items);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Warn(ex); }
            finally { if (_pending == pending) _pending = null; }
        }
    }
}
