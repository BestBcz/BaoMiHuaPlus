using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BaoMiHuaPlus.Services;

namespace BaoMiHuaPlus;

public sealed class ModConfig
{
    public static readonly string ModRootDir = ResolveModRootDir();
    public static readonly string ConfigPath = Path.Combine(ModRootDir, "config.json");

    private static string ResolveModRootDir()
    {
        try
        {
            var asmLoc = typeof(ModConfig).Assembly.Location;
            var dllDir = Path.GetDirectoryName(asmLoc);
            if (!string.IsNullOrEmpty(dllDir))
            {
                var leaf = Path.GetFileName(dllDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var candidate = string.Equals(leaf, "dist", StringComparison.OrdinalIgnoreCase)
                    ? (Directory.GetParent(dllDir)?.FullName ?? dllDir)
                    : dllDir;

                Directory.CreateDirectory(candidate);
                var probe = Path.Combine(candidate, $".bmh_write_test_{Environment.ProcessId}");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return candidate;
            }
        }
        catch { }

        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BaoMiHuaPlus");
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }

    /// <summary>
    /// Empty string = default C:\ behavior (%TEMP% and %LOCALAPPDATA%\BaoMiHua\ImgCache).
    /// Non-empty = user-selected folder where PlaybackTemp and ImgCache are stored.
    /// </summary>
    public string CacheDirectory { get; set; } = string.Empty;

    public int MinBufferSeconds { get; set; } = 1;
    public int ResumeBufferSeconds { get; set; } = 6;
    public int MaxBufferSeconds { get; set; } = 300;
    public BufferPreset PlaybackPreset { get; set; }
    public bool MergeBaiduSubtitleRequests { get; set; }
    [JsonIgnore]
    internal BufferPolicy Buffer => BufferPolicy.Resolve(PlaybackPreset, MinBufferSeconds, ResumeBufferSeconds, MaxBufferSeconds);
    public bool FastSeekMode { get; set; } = true;
    // Keep the old boolean readable by v1.2.0, independent of property order in existing JSON.
    public bool EnableBaiduStreamPool { get; set; }
    public PoolMode? BaiduStreamPoolMode { get; set; }
    [JsonIgnore]
    public PoolMode Pool => BaiduStreamPoolMode ?? (EnableBaiduStreamPool ? PoolMode.On : PoolMode.Off);
    public bool ShowBufferBarOnSeekBar { get; set; } = true;
    public bool AutoShowStatsHud { get; set; } = false;
    public bool FixPosterWall { get; set; } = true;
    public bool EnableActorFilmography { get; set; } = true;
    public string TmdbApiKey { get; set; } = string.Empty;
    public bool AutoCheckUpdates { get; set; } = true;
    public string UpdateMirrorPrefix { get; set; } = string.Empty;

    private static ModConfig? _current;
    private static readonly object _lock = new();
    private static string? _originalTemp;
    private static string? _originalTmp;

    public static ModConfig Current
    {
        get
        {
            if (_current != null) return _current;
            lock (_lock)
            {
                _current ??= Load();
                return _current;
            }
        }
    }

    public static string? GetEffectivePlaybackTempDir()
    {
        var dir = Current.CacheDirectory?.Trim();
        if (string.IsNullOrEmpty(dir)) return null;
        return Path.Combine(dir, "PlaybackTemp");
    }

    public static string? GetEffectiveImgCacheDir()
    {
        var dir = Current.CacheDirectory?.Trim();
        if (string.IsNullOrEmpty(dir)) return null;
        return Path.Combine(dir, "ImgCache");
    }

    private static ModConfig Load()
    {
        try
        {
            Directory.CreateDirectory(ModRootDir);
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<ModConfig>(json);
                if (cfg != null)
                {
                    cfg.Sanitize();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("Failed to load config.json", ex);
        }

        var def = new ModConfig();
        def.Save();
        return def;
    }

    public void Sanitize()
    {
        if (!Enum.IsDefined(PlaybackPreset)) PlaybackPreset = BufferPreset.Custom;
        if (!Enum.IsDefined(Pool)) BaiduStreamPoolMode = PoolMode.Off;
        EnableBaiduStreamPool = Pool == PoolMode.On;
        MinBufferSeconds = Math.Clamp(MinBufferSeconds, 1, 30);
        ResumeBufferSeconds = Math.Clamp(ResumeBufferSeconds, MinBufferSeconds, 60);
        MaxBufferSeconds = Math.Clamp(MaxBufferSeconds, Math.Max(30, ResumeBufferSeconds), 1800);
        CacheDirectory ??= string.Empty;
        TmdbApiKey ??= string.Empty;
        UpdateMirrorPrefix = (UpdateMirrorPrefix ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(UpdateMirrorPrefix) && !UpdateMirrorPrefix.EndsWith('/'))
        {
            UpdateMirrorPrefix += "/";
        }
    }

    public void Save()
    {
        try
        {
            Sanitize();
            Directory.CreateDirectory(ModRootDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch (Exception ex)
        {
            ModLog.Error("Failed to save config.json", ex);
        }
    }

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int _wputenv_s(string varname, string value);

    public static void ApplyTempRedirect()
    {
        try
        {
            _originalTemp ??= Environment.GetEnvironmentVariable("TEMP");
            _originalTmp ??= Environment.GetEnvironmentVariable("TMP");

            var targetTemp = GetEffectivePlaybackTempDir();
            if (!string.IsNullOrEmpty(targetTemp))
            {
                Directory.CreateDirectory(targetTemp);
                SetEnvBoth("TEMP", targetTemp);
                SetEnvBoth("TMP", targetTemp);
                ModLog.Info($"PlaybackTemp redirected to: {targetTemp}");
            }
            else
            {
                if (!string.IsNullOrEmpty(_originalTemp)) SetEnvBoth("TEMP", _originalTemp);
                if (!string.IsNullOrEmpty(_originalTmp)) SetEnvBoth("TMP", _originalTmp);
                ModLog.Info($"PlaybackTemp using default system TEMP: {_originalTemp}");
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("ApplyTempRedirect failed", ex);
        }
    }

    private static void SetEnvBoth(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.Process);
        try { _wputenv_s(name, value); } catch { }
    }

    public static void CleanupOrphanPlaybackTemp()
    {
        try
        {
            var dir = GetEffectivePlaybackTempDir();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || !Path.IsPathFullyQualified(dir)
                || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)
                || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)),
                    Path.TrimEndingDirectorySeparator(_originalTemp ?? ""), StringComparison.OrdinalIgnoreCase)) return;
            int removed = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "ffcache*"))
            {
                if (DiskUsage.DeleteExpired(new FileInfo(f))) removed++;
            }
            if (removed > 0) ModLog.Info($"Cleaned up {removed} orphan ffcache file(s) in {dir}");
        }
        catch (Exception ex)
        {
            ModLog.Error("CleanupOrphanPlaybackTemp failed", ex);
        }
    }
}
