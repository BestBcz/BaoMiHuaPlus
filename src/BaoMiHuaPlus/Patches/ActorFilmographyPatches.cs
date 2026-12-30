using System.Diagnostics;
using System.Reflection;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly;
using Filmly.Helpers;
using Filmly.Services;
using Filmly.ViewModels;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace BaoMiHuaPlus.Patches;

public static class ActorFilmographyPatches
{
    // 1.2.8 reused both former ListBox names for ScrollViewers. A name match
    // alone must not mark the actor UI as working.
    private static readonly FieldInfo? F_FilmActorListBox = DetailField<FilmVideoDetailPage, ListBox>("GV", "Gv");
    private static readonly FieldInfo? F_FilmDetailData =
        DetailField<FilmVideoDetailPage, NtHelperRecord.Movies_Detail_RES.Data>("GJ", "Gj");
    private static readonly FieldInfo? F_TvActorListBox = DetailField<TVSeriesVideoDetailPage, ListBox>("np", "nQ");
    private static readonly FieldInfo? F_TvDetailData =
        DetailField<TVSeriesVideoDetailPage, NtHelperRecord.TVSeries_Detail_RES.Data>("Nu", "NV");

    private static FieldInfo? DetailField<TPage, TValue>(string legacy, string current)
    {
        var field = AccessTools.DeclaredField(typeof(TPage), ModMetadata.IsClient128 ? current : legacy);
        return field is { IsStatic: false } && field.FieldType == typeof(TValue) ? field : null;
    }

    private static bool _dialogOpen;

    public static void Install(Harmony harmony)
    {
        try
        {
            // 1. Auto-index movie & TV details whenever loaded
            var mMovie = AccessTools.Method(typeof(NtHelper), nameof(NtHelper.Query_MoviesDetails));
            bool movieApiOk = mMovie != null;
            if (mMovie != null)
            {
                harmony.Patch(mMovie, postfix: new HarmonyMethod(typeof(ActorFilmographyPatches), nameof(PostfixQueryMoviesDetails)));
            }

            var mTv = AccessTools.Method(typeof(NtHelper), nameof(NtHelper.Query_TVSeriesDetails));
            bool tvApiOk = mTv != null;
            if (mTv != null)
            {
                harmony.Patch(mTv, postfix: new HarmonyMethod(typeof(ActorFilmographyPatches), nameof(PostfixQueryTVSeriesDetails)));
            }

            // 2. Hook FilmVideoDetailPage..ctor -> make actor ListBox clickable
            var filmCtor = AccessTools.Constructor(typeof(FilmVideoDetailPage), Type.EmptyTypes);
            bool filmUiOk = filmCtor != null && F_FilmActorListBox != null && F_FilmDetailData != null;
            if (filmCtor != null)
            {
                harmony.Patch(filmCtor, postfix: new HarmonyMethod(typeof(ActorFilmographyPatches), nameof(PostfixFilmDetailCtor)));
            }

            // 3. Hook TVSeriesVideoDetailPage..ctor -> make actor ListBox clickable
            var tvCtor = AccessTools.Constructor(typeof(TVSeriesVideoDetailPage), Type.EmptyTypes);
            bool tvUiOk = tvCtor != null && F_TvActorListBox != null && F_TvDetailData != null;
            if (tvCtor != null)
            {
                harmony.Patch(tvCtor, postfix: new HarmonyMethod(typeof(ActorFilmographyPatches), nameof(PostfixTvDetailCtor)));
            }

            PatchHealthTracker.Record("actor_index", "媒体库演员索引", movieApiOk && tvApiOk);
            PatchHealthTracker.Record("actor_ui", "详情页演员点击", filmUiOk && tvUiOk);
        }
        catch (Exception ex)
        {
            PatchHealthTracker.Record("actor_ui", "详情页演员关联", false, ex.Message);
            ModLog.Error("ActorFilmographyPatches.Install failed", ex);
        }
    }

    private static void PostfixQueryMoviesDetails(ref Task<NtHelperRecord.Movies_Detail_RES?> __result)
    {
        if (__result == null || ActorIndexService.IsScanRequest || PosterDetails.IsPosterRequest || DriveSearch.IsDetailRequest) return;
        __result.ContinueWith(t =>
        {
            try
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result?.data != null)
                {
                    ActorIndexService.IndexMovieDetail(t.Result.data);
                }
            }
            catch { }
        }, TaskScheduler.Default);
    }

    private static void PostfixQueryTVSeriesDetails(ref Task<NtHelperRecord.TVSeries_Detail_RES?> __result)
    {
        if (__result == null || ActorIndexService.IsScanRequest || PosterDetails.IsPosterRequest || DriveSearch.IsDetailRequest) return;
        __result.ContinueWith(t =>
        {
            try
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result?.data != null)
                {
                    ActorIndexService.IndexTVSeriesDetail(t.Result.data);
                }
            }
            catch { }
        }, TaskScheduler.Default);
    }

    private static void PostfixFilmDetailCtor(FilmVideoDetailPage __instance)
    {
        bool wired = false;
        __instance.Loaded += (_, _) =>
        {
            if (wired) return;
            wired = true;
            try
            {
                if (F_FilmActorListBox?.GetValue(__instance) is ListBox lb)
                {
                    lb.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, args) =>
                    {
                        if (!ModConfig.Current.EnableActorFilmography) return;
                        HandleFilmActorTap(__instance, lb, args);
                    }), handledEventsToo: true);
                    ModLog.Info("ActorFilmographyPatches: wired Tapped handler on FilmVideoDetailPage actor ListBox");
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("PostfixFilmDetailCtor wiring failed", ex);
            }
        };
    }

    private static void PostfixTvDetailCtor(TVSeriesVideoDetailPage __instance)
    {
        bool wired = false;
        __instance.Loaded += (_, _) =>
        {
            if (wired) return;
            wired = true;
            try
            {
                if (F_TvActorListBox?.GetValue(__instance) is ListBox lb)
                {
                    lb.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, args) =>
                    {
                        if (!ModConfig.Current.EnableActorFilmography) return;
                        HandleTvActorTap(__instance, lb, args);
                    }), handledEventsToo: true);
                    ModLog.Info("ActorFilmographyPatches: wired Tapped handler on TVSeriesVideoDetailPage actor ListBox");
                }
            }
            catch (Exception ex)
            {
                ModLog.Error("PostfixTvDetailCtor wiring failed", ex);
            }
        };
    }

    private static void HandleFilmActorTap(FilmVideoDetailPage page, ListBox lb, TappedRoutedEventArgs args)
    {
        var item = FindClickedItemData(args.OriginalSource as DependencyObject, lb);
        if (item == null) return;

        string name = GetStringProp(item, "Name");
        string identity = GetStringProp(item, "Identity");
        var avatarImg = GetProp(item, "ActorImageSource") as BitmapImage;
        if (string.IsNullOrWhiteSpace(name)) return;

        string tmdbId = string.Empty;
        string avatarUrl = string.Empty;
        if (F_FilmDetailData?.GetValue(page) is NtHelperRecord.Movies_Detail_RES.Data data && data.crew != null)
        {
            var crew = data.crew.FirstOrDefault(c => string.Equals(c?.name, name, StringComparison.OrdinalIgnoreCase));
            if (crew != null)
            {
                tmdbId = crew.tmdb_id ?? string.Empty;
                avatarUrl = crew.avatar ?? string.Empty;
            }
        }

        ModLog.Info($"[ActorClick] Film page -> name='{name}', tmdbId='{tmdbId}', role='{identity}'");
        _ = ShowActorDialogAsync(page, name, identity, tmdbId, avatarUrl, avatarImg);
    }

    private static void HandleTvActorTap(TVSeriesVideoDetailPage page, ListBox lb, TappedRoutedEventArgs args)
    {
        var item = FindClickedItemData(args.OriginalSource as DependencyObject, lb);
        if (item == null) return;

        string name = GetStringProp(item, "Name");
        string identity = GetStringProp(item, "Identity");
        var avatarImg = GetProp(item, "ActorImageSource") as BitmapImage;
        if (string.IsNullOrWhiteSpace(name)) return;

        string tmdbId = string.Empty;
        string avatarUrl = string.Empty;
        if (F_TvDetailData?.GetValue(page) is NtHelperRecord.TVSeries_Detail_RES.Data data && data.seasons != null)
        {
            foreach (var s in data.seasons)
            {
                var crew = s?.crew?.FirstOrDefault(c => string.Equals(c?.name, name, StringComparison.OrdinalIgnoreCase));
                if (crew != null)
                {
                    tmdbId = crew.tmdb_id ?? string.Empty;
                    avatarUrl = crew.avatar ?? string.Empty;
                    break;
                }
            }
        }

        ModLog.Info($"[ActorClick] TV page -> name='{name}', tmdbId='{tmdbId}', role='{identity}'");
        _ = ShowActorDialogAsync(page, name, identity, tmdbId, avatarUrl, avatarImg);
    }

    private static object? FindClickedItemData(DependencyObject? source, ListBox listBox)
    {
        var cur = source;
        while (cur != null && !ReferenceEquals(cur, listBox))
        {
            if (cur is ListBoxItem lbi)
            {
                return lbi.DataContext ?? lbi.Content;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return listBox.SelectedItem;
    }

    private static object? GetProp(object obj, string propName)
        => obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);

    private static string GetStringProp(object obj, string propName)
        => GetProp(obj, propName) as string ?? string.Empty;

    private static async Task ShowActorDialogAsync(
        Page sourcePage,
        string actorName,
        string roleIdentity,
        string personTmdbId,
        string avatarUrl,
        BitmapImage? existingAvatar)
    {
        if (_dialogOpen || sourcePage.XamlRoot == null) return;
        _dialogOpen = true;

        try
        {
            ContentDialog? dialog = null;

            var rootGrid = new Grid
            {
                Width = 680,
                MaxHeight = 560,
                RowSpacing = 12
            };
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Index bar
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Scrollable works

            // === Row 0: Actor Header ===
            var headerGrid = new Grid { ColumnSpacing = 14 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var avatarBorder = new Border
            {
                Width = 64,
                Height = 64,
                CornerRadius = new CornerRadius(32),
                Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128))
            };
            if (existingAvatar != null)
            {
                avatarBorder.Child = new Image { Source = existingAvatar, Stretch = Stretch.UniformToFill };
            }
            else
            {
                avatarBorder.Child = new TextBlock
                {
                    Text = actorName.Length > 0 ? actorName[..1] : "演",
                    FontSize = 24,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            Grid.SetColumn(avatarBorder, 0);

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            titleStack.Children.Add(new TextBlock
            {
                Text = actorName,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold
            });
            string metaLine = string.IsNullOrWhiteSpace(roleIdentity) ? "演职员" : roleIdentity;
            if (!string.IsNullOrWhiteSpace(personTmdbId)) metaLine += $"  ·  TMDB Person #{personTmdbId}";
            titleStack.Children.Add(new TextBlock
            {
                Text = metaLine,
                FontSize = 12,
                Opacity = 0.72
            });
            Grid.SetColumn(titleStack, 1);

            headerGrid.Children.Add(avatarBorder);
            headerGrid.Children.Add(titleStack);
            Grid.SetRow(headerGrid, 0);
            rootGrid.Children.Add(headerGrid);

            // === Row 1: Library Index Status + Scan Button ===
            var indexBar = new Grid
            {
                ColumnSpacing = 10,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(20, 128, 128, 128))
            };
            indexBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            indexBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var (idxTotal, idxWithCrew) = await Task.Run(ActorIndexService.GetIndexStats);
            var indexStatusText = new TextBlock
            {
                Text = $"本地演员索引：已收录 {idxWithCrew} / {idxTotal} 部影片的演职员信息",
                FontSize = 12,
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(indexStatusText, 0);

            var scanBtn = new Button
            {
                Content = "扫描媒体库更新索引",
                FontSize = 12
            };
            Grid.SetColumn(scanBtn, 1);

            indexBar.Children.Add(indexStatusText);
            indexBar.Children.Add(scanBtn);
            Grid.SetRow(indexBar, 1);
            rootGrid.Children.Add(indexBar);

            // === Row 2: Scrollable Content ===
            var contentStack = new StackPanel { Spacing = 14 };
            var scroll = new ScrollViewer
            {
                Content = contentStack,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(0, 0, 8, 0)
            };
            Grid.SetRow(scroll, 2);
            rootGrid.Children.Add(scroll);

            var libHeader = new TextBlock { Text = "我的媒体库中的相关作品", FontSize = 15, FontWeight = FontWeights.SemiBold };
            var libPanel = new StackPanel { Spacing = 8 };
            var tmdbHeader = new TextBlock { Text = "TMDB 全部参演 / 执导作品", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
            var tmdbPanel = new StackPanel { Spacing = 8 };

            contentStack.Children.Add(libHeader);
            contentStack.Children.Add(libPanel);
            contentStack.Children.Add(tmdbHeader);
            contentStack.Children.Add(tmdbPanel);

            void NavigateToWork(ActorWorkItem work)
            {
                try
                {
                    dialog?.Hide();
                    if (work.MediaType == 2)
                    {
                        var info = new FilmImageFileInfo(work.Title, work.PosterUrl, work.TmdbId, work.Year, work.Vote, new NtHelperRecord.Base_File_Info());
                        ShellPage.ShellNavigateToPage(sourcePage, typeof(FilmVideoDetailViewModel).FullName!, info, isNavigateNoCheck: true);
                    }
                    else if (work.MediaType == 3)
                    {
                        var info = new TVSeriesImageFileInfo(work.Title, work.PosterUrl, work.TmdbId, work.Year, work.Vote, new NtHelperRecord.Base_File_Info());
                        ShellPage.ShellNavigateToPage(sourcePage, typeof(TVSeriesVideoDetailViewModel).FullName!, info, isNavigateNoCheck: true);
                    }
                }
                catch (Exception ex)
                {
                    ModLog.Error($"NavigateToWork failed for {work.MediaType}:{work.TmdbId}", ex);
                }
            }

            UIElement BuildWorkCard(ActorWorkItem work)
            {
                var card = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(36, 128, 128, 128)),
                    Background = new SolidColorBrush(Color.FromArgb(14, 128, 128, 128)),
                    Padding = new Thickness(10, 8, 12, 8)
                };

                var g = new Grid { ColumnSpacing = 12 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // Poster thumb
                var thumbBorder = new Border
                {
                    Width = 46,
                    Height = 66,
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Color.FromArgb(30, 128, 128, 128))
                };
                var thumbImg = new Image { Stretch = Stretch.UniformToFill };
                thumbBorder.Child = thumbImg;
                if (!string.IsNullOrEmpty(work.PosterUrl))
                {
                    _ = LoadPosterThumbAsync(thumbImg, work.PosterUrl, work.MediaType == 2
                        ? ImageCacheService.ImageCacheType.EmFilmImageCache
                        : ImageCacheService.ImageCacheType.EmTVSeriesImageCache);
                }
                Grid.SetColumn(thumbBorder, 0);

                // Info stack
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                titleRow.Children.Add(new TextBlock
                {
                    Text = work.Title,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 340
                });
                titleRow.Children.Add(MakeBadge(work.MediaType == 2 ? "电影" : "剧集", Color.FromArgb(40, 100, 160, 255)));
                if (work.InLibrary)
                {
                    titleRow.Children.Add(MakeBadge("库中可播", Color.FromArgb(55, 40, 190, 95)));
                }
                info.Children.Add(titleRow);

                var subParts = new List<string>();
                if (!string.IsNullOrEmpty(work.Year)) subParts.Add(work.Year);
                if (!string.IsNullOrEmpty(work.Vote)) subParts.Add($"★ {work.Vote}");
                if (!string.IsNullOrEmpty(work.RoleText)) subParts.Add(work.RoleText);
                info.Children.Add(new TextBlock
                {
                    Text = string.Join("  ·  ", subParts),
                    FontSize = 12,
                    Opacity = 0.75,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                Grid.SetColumn(info, 1);

                // Action button
                if (work.InLibrary)
                {
                    var openBtn = new Button
                    {
                        Content = "打开详情",
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    openBtn.Click += (_, _) => NavigateToWork(work);
                    Grid.SetColumn(openBtn, 2);
                    g.Children.Add(openBtn);
                }
                else
                {
                    var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var copyBtn = new Button { Content = "复制片名", FontSize = 12 };
                    copyBtn.Click += (_, _) =>
                    {
                        try
                        {
                            var dp = new DataPackage();
                            dp.SetText(work.Title);
                            Clipboard.SetContent(dp);
                            copyBtn.Content = "已复制";
                        }
                        catch { }
                    };
                    var webBtn = new Button { Content = "TMDB", FontSize = 12 };
                    webBtn.Click += (_, _) =>
                    {
                        try
                        {
                            string seg = work.MediaType == 2 ? "movie" : "tv";
                            Process.Start(new ProcessStartInfo($"https://www.themoviedb.org/{seg}/{work.TmdbId}?language=zh-CN") { UseShellExecute = true });
                        }
                        catch { }
                    };
                    rightPanel.Children.Add(copyBtn);
                    rightPanel.Children.Add(webBtn);
                    Grid.SetColumn(rightPanel, 2);
                    g.Children.Add(rightPanel);
                }

                g.Children.Add(thumbBorder);
                g.Children.Add(info);
                card.Child = g;
                return card;
            }

            async Task RefreshListsAsync()
            {
                libPanel.Children.Clear();
                libPanel.Children.Add(new TextBlock { Text = "正在查询媒体库...", Opacity = 0.7, FontSize = 12 });

                var libWorks = await ActorIndexService.FindLibraryWorksForActorAsync(personTmdbId, actorName);
                libPanel.Children.Clear();
                if (libWorks.Count == 0)
                {
                    libPanel.Children.Add(new TextBlock
                    {
                        Text = "暂未在已索引的媒体库中找到该演员的其他作品。点上方「扫描媒体库更新索引」即可索引你的全部网盘影片。",
                        Opacity = 0.72,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    });
                }
                else
                {
                    libHeader.Text = $"我的媒体库中的相关作品（{libWorks.Count} 部）";
                    foreach (var w in libWorks)
                    {
                        libPanel.Children.Add(BuildWorkCard(w));
                    }
                }

                // TMDB section
                tmdbPanel.Children.Clear();
                if (OnlineSearch.CredentialError(ModConfig.Current.TmdbApiKey) != null)
                {
                    var keyBox = new PasswordBox
                    {
                        PlaceholderText = "粘贴免费的 TMDB API Key (v3 或 v4 Token) 后点加载",
                        PasswordRevealMode = PasswordRevealMode.Hidden,
                        Width = 420
                    };
                    var saveKeyBtn = new Button { Content = "保存并加载" };
                    var saveError = new TextBlock
                    {
                        Text = ModConfig.Current.SaveWarning ?? string.Empty,
                        TextWrapping = TextWrapping.Wrap,
                        Visibility = ModConfig.Current.SaveWarning == null ? Visibility.Collapsed : Visibility.Visible
                    };
                    saveKeyBtn.Click += async (_, _) =>
                    {
                        var val = keyBox.Password.Trim();
                        if (OnlineSearch.CredentialError(val) is { } error)
                        {
                            saveError.Text = error;
                            saveError.Visibility = Visibility.Visible;
                            return;
                        }
                        var cfg = ModConfig.Current;
                        var oldKey = cfg.TmdbApiKey;
                        cfg.TmdbApiKey = val;
                        if (!cfg.TrySave())
                        {
                            cfg.TmdbApiKey = oldKey;
                            saveError.Text = cfg.SaveWarning ?? "密钥保存失败，请重试。";
                            saveError.Visibility = Visibility.Visible;
                            return;
                        }
                        keyBox.Password = "";
                        await RefreshListsAsync();
                    };
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    row.Children.Add(keyBox);
                    row.Children.Add(saveKeyBtn);

                    tmdbPanel.Children.Add(new TextBlock
                    {
                        Text = "配置免费的 TMDB API Key 后，可查看该演员在全球的全部影视作品，并自动高亮标记你网盘库中已有的影片（未入库也可一键复制片名去找资源）：",
                        FontSize = 12,
                        Opacity = 0.75,
                        TextWrapping = TextWrapping.Wrap
                    });
                    tmdbPanel.Children.Add(row);
                    tmdbPanel.Children.Add(saveError);
                }
                else
                {
                    tmdbPanel.Children.Add(new TextBlock { Text = "正在从 TMDB 加载完整作品列表...", Opacity = 0.7, FontSize = 12 });
                    var (tmdbItems, err) = await ActorIndexService.FetchTmdbCreditsAsync(personTmdbId, actorName);
                    tmdbPanel.Children.Clear();
                    if (!string.IsNullOrEmpty(err))
                    {
                        tmdbPanel.Children.Add(new TextBlock
                        {
                            Text = err,
                            FontSize = 12,
                            Opacity = 0.8,
                            TextWrapping = TextWrapping.Wrap
                        });
                    }
                    else if (tmdbItems.Count == 0)
                    {
                        tmdbPanel.Children.Add(new TextBlock { Text = "TMDB 未返回相关影视作品。", Opacity = 0.72, FontSize = 12 });
                    }
                    else
                    {
                        int inLibCount = tmdbItems.Count(x => x.InLibrary);
                        tmdbHeader.Text = $"TMDB 全部参演 / 执导作品（显示前 {tmdbItems.Count} 部，库中已有 {inLibCount} 部）";
                        foreach (var w in tmdbItems)
                        {
                            tmdbPanel.Children.Add(BuildWorkCard(w));
                        }
                    }
                }
            }

            scanBtn.Click += async (_, _) =>
            {
                scanBtn.IsEnabled = false;
                await ActorIndexService.ScanLibraryAsync(msg =>
                {
                    sourcePage.DispatcherQueue?.TryEnqueue(() => indexStatusText.Text = msg);
                });
                scanBtn.IsEnabled = true;
                await RefreshListsAsync();
            };

            dialog = new ContentDialog
            {
                Title = null,
                Content = rootGrid,
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = sourcePage.XamlRoot
            };
            // Allow wider dialog than WinUI's default 548px cap
            dialog.Resources["ContentDialogMaxWidth"] = 760.0;
            dialog.Resources["ContentDialogMinWidth"] = 720.0;

            _ = RefreshListsAsync();
            await ThemeUiHelper.ShowDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            ModLog.Error("ShowActorDialogAsync failed", ex);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    internal static async Task LoadPosterThumbAsync(Image img, string url, ImageCacheService.ImageCacheType cacheType)
    {
        try
        {
            var svc = App.AppImageCacheService;
            if (svc == null) return;

            var weak = new WeakReference<Image>(img);
            var dispatcher = img.DispatcherQueue;
            void SetFromPath(string path)
            {
                dispatcher?.TryEnqueue(() =>
                {
                    try
                    {
                        if (weak.TryGetTarget(out var target))
                            target.Source = new BitmapImage { DecodePixelWidth = 360, UriSource = new Uri(path) };
                    }
                    catch { }
                });
            }

            string? path = await svc.GetImageFileAsync(url, null, cacheType, useCache: true, needDebug: false, SetFromPath);
            if (!string.IsNullOrEmpty(path))
            {
                SetFromPath(path);
            }
        }
        catch { }
    }

    private static Border MakeBadge(string text, Color bg) => new()
    {
        CornerRadius = new CornerRadius(4),
        Background = new SolidColorBrush(bg),
        Padding = new Thickness(6, 1, 6, 2),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 11 }
    };
}
