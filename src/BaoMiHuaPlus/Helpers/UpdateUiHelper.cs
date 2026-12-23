using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BaoMiHuaPlus.Helpers;

public static class UpdateUiHelper
{
    public static Brush? TryGetThemeBrush(string key)
    {
        try
        {
            if (Application.Current?.Resources != null && Application.Current.Resources.TryGetValue(key, out var val) && val is Brush b)
            {
                return b;
            }
        }
        catch { }
        return null;
    }

    public static Style? TryGetThemeStyle(string key)
    {
        try
        {
            if (Application.Current?.Resources != null && Application.Current.Resources.TryGetValue(key, out var val) && val is Style s)
            {
                return s;
            }
        }
        catch { }
        return null;
    }

    public static async Task ShowReleaseNotesDialogAsync(XamlRoot? xamlRoot, UpdateCheckSnapshot snap)
    {
        if (xamlRoot == null || snap.Latest == null) return;
        var rel = snap.Latest;

        var bodyStack = new StackPanel { Spacing = 10, MaxWidth = 480 };

        var metaParts = new List<string>
        {
            $"当前版本：v{snap.CurrentPluginVersion}  →  目标版本：v{rel.Version}",
            $"当前爆米花：v{snap.CurrentBaoMiHuaShortVersion}"
        };
        if (rel.SupportedBaoMiHuaVersions.Count > 0)
        {
            metaParts.Add($"适配爆米花：{string.Join(" / ", rel.SupportedBaoMiHuaVersions)}");
        }
        if (!string.IsNullOrEmpty(rel.Sha256))
        {
            metaParts.Add($"SHA-256：{rel.Sha256[..Math.Min(16, rel.Sha256.Length)]}...");
        }

        var metaText = new TextBlock
        {
            Text = string.Join("\n", metaParts),
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap
        };
        bodyStack.Children.Add(metaText);

        var notesBox = new ScrollViewer
        {
            MaxHeight = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rel.Notes) ? "（此版本未填写更新日志，可前往 GitHub Release 页面查看详情。）" : rel.Notes,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }
        };

        var notesFrame = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            BorderBrush = TryGetThemeBrush("CardStrokeColorDefaultBrush"),
            Background = TryGetThemeBrush("LayerFillColorDefaultBrush"),
            Child = notesBox
        };
        bodyStack.Children.Add(notesFrame);

        var dlg = new ContentDialog
        {
            Title = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rel.ReleaseName) ? $"BaoMiHua+ v{rel.Version}" : rel.ReleaseName,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            },
            Content = bodyStack,
            PrimaryButtonText = rel.CanInstall ? "打开发布页" : "前往手动下载",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot
        };

        try
        {
            var result = await ContentDialogHelper.ShowAsync(dlg, ContentDialogHelper.ConflictBehavior.ReturnNone);
            if (result == ContentDialogResult.Primary)
            {
                UpdateService.OpenReleasePage(rel.ReleaseUrl);
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("ShowReleaseNotesDialogAsync failed", ex);
        }
    }

    public static async Task ShowSimpleDialogAsync(XamlRoot? xamlRoot, string title, string message, string? openUrl = null)
    {
        if (xamlRoot == null) return;
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420
            },
            CloseButtonText = "知道了",
            PrimaryButtonText = string.IsNullOrEmpty(openUrl) ? null : "打开发布页",
            XamlRoot = xamlRoot
        };

        try
        {
            var res = await ContentDialogHelper.ShowAsync(dlg, ContentDialogHelper.ConflictBehavior.ReturnNone);
            if (res == ContentDialogResult.Primary && !string.IsNullOrEmpty(openUrl))
            {
                UpdateService.OpenReleasePage(openUrl);
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("ShowSimpleDialogAsync failed", ex);
        }
    }
}
