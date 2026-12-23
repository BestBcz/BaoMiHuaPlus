using System.Text;

namespace BaoMiHuaPlus;

public static class ModLog
{
    public static readonly string LogPath = Path.Combine(ModConfig.ModRootDir, "BaoMiHuaPlus.log");
    private static readonly object _lock = new();

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null)
        => Write("ERR ", ex == null ? msg : $"{msg} | {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    private static void Write(string level, string msg)
    {
        try
        {
            Directory.CreateDirectory(ModConfig.ModRootDir);
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [T{Environment.CurrentManagedThreadId}] {msg}{Environment.NewLine}";
            lock (_lock)
            {
                File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
        }
        catch { }
    }
}
