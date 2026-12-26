namespace BaoMiHuaPlus.Services;

public sealed class PosterWallSettings
{
    public int PosterWidth { get; set; }
    public int Columns { get; set; }
    public int Gap { get; set; } = -1;
    public bool ShowQuality { get; set; } = true;
    public bool ShowProgress { get; set; } = true;
    public bool ShowFileInfo { get; set; } = true;

    internal void Sanitize()
    {
        if (PosterWidth is < 100 or > 280) PosterWidth = 0;
        if (Columns is < 2 or > 12) Columns = 0;
        if (Gap is < -1 or > 32) Gap = -1;
    }
}
