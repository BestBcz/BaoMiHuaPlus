using BaoMiHuaPlus.Services;
using Filmly.Views;
using Layout = BaoMiHuaPlus.Patches.PosterLayoutPatches;

internal static partial class Program
{
    private static void PosterLayoutTests()
    {
        foreach (var page in new[] { typeof(FilmPage), typeof(TVSeriesPage) })
            Check(page.GetProperty(nameof(FilmPage.ItemSizeWidth)) is { CanRead: true, CanWrite: true } width &&
                width.PropertyType == typeof(double), $"{page.Name} exposes native poster sizing");

        var settings = new PosterWallSettings();
        Check(Layout.Resolve(settings, 960, 168, 12) == null, "native layout is untouched by default");
        settings.PosterWidth = 160;
        Check(Layout.Resolve(settings, 960, 168, 12) == new Layout.Plan(160, 0) &&
            Layout.Resolve(settings, 132, 168, 12) == new Layout.Plan(120, 0),
            "custom poster width follows narrow viewports and native spacing");
        settings.Columns = 6;
        settings.Gap = 16;
        Check(Layout.Resolve(settings, 960, 168, 12) == new Layout.Plan(144, 6) &&
            Layout.Resolve(settings, 695, 168, 12) == new Layout.Plan(123, 5) &&
            Layout.Resolve(settings, 696, 168, 12) == new Layout.Plan(100, 6) &&
            Layout.Resolve(settings, 90, 168, 12) == new Layout.Plan(74, 1),
            "explicit columns override target width and reduce the count before clipping");
        Check(Layout.Resolve(settings, 0, 168, 12) == null && Layout.Resolve(settings, 16, 168, 12) == null &&
            Layout.Resolve(settings, double.PositiveInfinity, 168, 12) == null &&
            Layout.Resolve(settings, 960, double.NaN, 12) == null && Layout.Resolve(settings, 960, 0, 12) == null,
            "unmeasured and invalid dimensions defer to the client");
        settings.PosterWidth = settings.Columns = settings.Gap = 0;
        Check(Layout.Resolve(settings, 960, 168, 12) == new Layout.Plan(168, 0),
            "zero gap is distinct from native spacing and retains original width");
        settings.ShowProgress = true;
        Check(settings.WithDefaultLayout() is { Columns: 0, PosterWidth: 0, Gap: -1, ShowQuality: false,
            ShowProgress: true, ShowFileInfo: false } && settings.Gap == 0,
            "resetting layout preserves poster choices without changing the original settings");
        settings.Gap = -1;
        Check(Layout.Resolve(settings, 960, 168, 12) == null, "reset releases all layout overrides");
    }
}
