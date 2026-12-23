namespace BaoMiHuaPlus.Services;

public sealed record PatchHealthItem(string Id, string DisplayName, bool Ok, bool CriticalUi, string Detail);

public static class PatchHealthTracker
{
    private static readonly object Gate = new();
    private static readonly List<PatchHealthItem> Items = new();

    public static void Record(string id, string displayName, bool ok, string detail = "", bool criticalUi = false)
    {
        lock (Gate)
        {
            Items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            Items.Add(new PatchHealthItem(id, displayName, ok, criticalUi, detail));
        }

        if (ok)
        {
            ModLog.Info($"[PatchHealth] OK   {id} ({displayName}){(string.IsNullOrEmpty(detail) ? "" : " - " + detail)}");
        }
        else
        {
            ModLog.Warn($"[PatchHealth] FAIL {id} ({displayName}){(string.IsNullOrEmpty(detail) ? "" : " - " + detail)}");
        }
    }

    public static IReadOnlyList<PatchHealthItem> GetSnapshot()
    {
        lock (Gate) return Items.ToList();
    }

    public static (int ok, int total, IReadOnlyList<PatchHealthItem> failed) GetSummary()
    {
        lock (Gate)
        {
            var failed = Items.Where(x => !x.Ok).ToList();
            return (Items.Count - failed.Count, Items.Count, failed);
        }
    }

    public static bool HasFailures
    {
        get
        {
            lock (Gate) return Items.Any(x => !x.Ok);
        }
    }

    public static bool HasCriticalUiFailure
    {
        get
        {
            lock (Gate) return Items.Any(x => !x.Ok && x.CriticalUi);
        }
    }

    public static string BuildCompactSummary()
    {
        var (ok, total, failed) = GetSummary();
        if (total == 0) return "补丁初始化中";
        if (failed.Count == 0) return $"补丁 {ok}/{total} 正常";
        return $"补丁 {ok}/{total}（{failed.Count} 项未生效）";
    }

    public static string BuildFailedListText()
    {
        var (_, _, failed) = GetSummary();
        if (failed.Count == 0) return string.Empty;
        return string.Join("、", failed.Select(f => f.DisplayName));
    }
}
