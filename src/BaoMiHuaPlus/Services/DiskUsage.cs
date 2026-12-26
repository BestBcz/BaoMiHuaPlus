namespace BaoMiHuaPlus.Services;

internal sealed record DiskUsage(string DirectoryPath, long PlaybackBytes, long FreeBytes)
{
    private static DiskUsage? _latest;
    private static long _nextRead;
    private static int _scanning;
    internal string Warning => FreeBytes is >= 0 and < 1073741824 ? " ⚠ 剩余空间不足 1 GB" : "";

    // Called on HUD ticks. File system access happens only on a worker, at most once every 3 s.
    internal static DiskUsage? ReadCached(string path)
    {
        var last = Volatile.Read(ref _latest);
        bool samePath = string.Equals(path, last?.DirectoryPath, StringComparison.OrdinalIgnoreCase);
        if ((!samePath || Environment.TickCount64 >= Interlocked.Read(ref _nextRead))
            && Interlocked.CompareExchange(ref _scanning, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { Volatile.Write(ref _latest, Measure(path)); }
                finally
                {
                    Interlocked.Exchange(ref _nextRead, Environment.TickCount64 + 3000);
                    Volatile.Write(ref _scanning, 0);
                }
            });
        }
        return samePath ? last : null;
    }

    internal static DiskUsage Measure(string path)
    {
        long free = -1;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch { }
        return new(path, Size(path, "ffcache*", false), free);
    }

    internal static long Size(string path, string pattern, bool recursive)
    {
        if (string.IsNullOrEmpty(path)) return -1;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            };
            long total = 0;
            foreach (var file in new DirectoryInfo(path).EnumerateFiles(pattern, options))
            {
                try { total += file.Length; } catch (IOException) { }
            }
            return total;
        }
        catch (DirectoryNotFoundException) { return 0; }
        catch { return -1; }
    }

    internal static bool DeleteExpired(FileInfo file)
    {
        try
        {
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1)) return false;
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch { return false; } // Locked or inaccessible files may still belong to another player.
    }
}
