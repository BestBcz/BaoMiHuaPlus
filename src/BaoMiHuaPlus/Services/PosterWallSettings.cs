namespace BaoMiHuaPlus.Services;

public sealed class PosterWallSettings
{
    public int PosterWidth { get; set; }
    public int Columns { get; set; }
    public int Gap { get; set; } = -1;
    public bool ShowQuality { get; set; }
    public bool ShowProgress { get; set; }
    public bool ShowFileInfo { get; set; }

    // Missing JSON fields belong to existing installations. Only a genuinely
    // new config opts in, and its explicit values survive the next launch.
    internal static PosterWallSettings ForNewInstall() => new()
    {
        ShowQuality = true, ShowProgress = true, ShowFileInfo = true
    };

    internal PosterWallSettings WithDefaultLayout() => new()
    {
        ShowQuality = ShowQuality, ShowProgress = ShowProgress, ShowFileInfo = ShowFileInfo
    };

    internal void Sanitize()
    {
        if (PosterWidth is < 100 or > 280) PosterWidth = 0;
        if (Columns is < 2 or > 12) Columns = 0;
        if (Gap is < -1 or > 32) Gap = -1;
    }
}
