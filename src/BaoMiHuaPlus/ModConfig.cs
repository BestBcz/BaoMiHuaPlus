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
    public SmartSkipSettings SmartSkip { get; set; } = new();
    // Keep the old boolean readable by v1.2.0, independent of property order in existing JSON.
    public bool EnableBaiduStreamPool { get; set; }
    public PoolMode? BaiduStreamPoolMode { get; set; }
    [JsonIgnore]
    public PoolMode Pool => BaiduStreamPoolMode ?? (EnableBaiduStreamPool ? PoolMode.On : PoolMode.Off);
    public bool ShowBufferBarOnSeekBar { get; set; } = true;
    public bool AutoShowStatsHud { get; set; } = false;
    public bool FixPosterWall { get; set; } = true;
    public PosterWallSettings PosterWall { get; set; } = new();
    [JsonInclude]
    internal SearchPreferences Search { get; private set; } = new();
    [JsonInclude]
    internal Dictionary<string, LibraryFavorite> LibraryFavorites { get; private set; } = new();
    public bool EnableActorFilmography { get; set; } = true;
    public string TmdbApiKey { get; set; } = string.Empty;
    public bool AutoCheckUpdates { get; set; } = true;
    public string UpdateMirrorPrefix { get; set; } = string.Empty;

    private static ModConfig? _current;
    private static readonly object _lock = new();
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private string _configPath = ConfigPath;
    private bool _writeBlocked;
    internal string? SaveWarning { get; private set; }
    private static string? _originalTemp;
    private static string? _originalTmp;

    public static ModConfig Current
    {
        get
        {
            if (_current != null) return _current;
            lock (_lock)
            {
                _current ??= Load(ConfigPath);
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

    internal static ModConfig Load(string path)
    {
        var fallback = new ModConfig { _configPath = path };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // File.Exists also returns false on access errors. Only create a new
            // config if the file really is missing, and never replace a concurrent one.
            string json;
            try { json = File.ReadAllText(path); }
            catch (FileNotFoundException)
            {
                fallback.PosterWall = PosterWallSettings.ForNewInstall();
                fallback.WriteConfig(overwrite: false);
                return fallback;
            }

            try
            {
                var cfg = JsonSerializer.Deserialize<ModConfig>(json) ?? throw new JsonException("Null config");
                cfg._configPath = path;
                cfg.Sanitize();
                return cfg;
            }
            catch (JsonException)
            {
                // Keep the original untouched until the user explicitly saves a setting.
                // Reuse an existing backup only if its contents are identical.
                var backup = $"{path}.corrupt.{File.GetLastWriteTimeUtc(path):yyyyMMdd-HHmmss-fffffff}.bak";
                if (!File.Exists(backup)) File.Copy(path, backup);
                else if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(backup)))
                    throw new IOException("Existing config backup differs from the original.");
                fallback.SaveWarning = $"config.json 格式无效，暂用默认设置。原文件已备份为 {Path.GetFileName(backup)}。保存设置会替换原文件。";
                ModLog.Warn(fallback.SaveWarning);
            }
        }
        catch (Exception ex)
        {
            // An unreadable file may contain valid settings. Never overwrite it with defaults.
            fallback._writeBlocked = true;
            fallback.SaveWarning = "无法读取或备份 config.json，暂用默认设置。本次修改不会写入磁盘。请检查文件权限和占用情况后重启。";
            ModLog.Error("Failed to read or back up config.json", ex);
        }
        return fallback;
    }

    public void Sanitize()
    {
        if (!Enum.IsDefined(PlaybackPreset)) PlaybackPreset = BufferPreset.Custom;
        if (!Enum.IsDefined(Pool)) BaiduStreamPoolMode = PoolMode.Off;
        EnableBaiduStreamPool = Pool == PoolMode.On;
        MinBufferSeconds = Math.Clamp(MinBufferSeconds, 1, 30);
        ResumeBufferSeconds = Math.Clamp(ResumeBufferSeconds, MinBufferSeconds, 60);
        MaxBufferSeconds = Math.Clamp(MaxBufferSeconds, Math.Max(30, ResumeBufferSeconds), 1800);
        SmartSkip ??= new();
        SmartSkip.Sanitize();
        PosterWall ??= new();
        PosterWall.Sanitize();
        Search = (Search ?? new()).Normalize();
        LibraryFavorites ??= new();
        foreach (var (key, mark) in LibraryFavorites.ToArray())
            if (!LibraryCatalog.ValidKey(key) || mark is not { IsValid: true }) LibraryFavorites.Remove(key);
        CacheDirectory ??= string.Empty;
        TmdbApiKey ??= string.Empty;
        UpdateMirrorPrefix = (UpdateMirrorPrefix ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(UpdateMirrorPrefix) && !UpdateMirrorPrefix.EndsWith('/'))
        {
            UpdateMirrorPrefix += "/";
        }
    }

    public void Save() => TrySave();

    internal bool TrySave() => WriteConfig(overwrite: true);

    internal LibraryFavorite? Favorite(string key)
    {
        lock (_lock) return LibraryFavorites.GetValueOrDefault(key);
    }

    internal Dictionary<string, LibraryFavorite> FavoriteSnapshot()
    {
        lock (_lock) return new(LibraryFavorites, StringComparer.Ordinal);
    }

    internal bool TrySaveSearch(SearchPreferences value)
    {
        lock (_lock)
        {
            var previous = Search;
            Search = value.Normalize();
            if (TrySave()) return true;
            Search = previous;
            return false;
        }
    }

    internal bool TrySetFavorite(string key, LibraryFavorite? value)
    {
        if (!LibraryCatalog.ValidKey(key) || value is { IsValid: false }) return false;
        lock (_lock)
        {
            var previous = LibraryFavorites.GetValueOrDefault(key);
            void Set(LibraryFavorite? mark)
            {
                if (mark == null) LibraryFavorites.Remove(key);
                else LibraryFavorites[key] = mark;
            }
            Set(value);
            if (TrySave()) return true;
            Set(previous);
            return false;
        }
    }

    internal bool TrySaveSkipRule(string key, SkipRule? rule)
    {
        lock (_lock) return SmartSkip.TrySaveRule(key, rule, TrySave);
    }

    internal bool TryRecordSkip(string seasonKey, SkipSample sample, long? expectedRevision = null)
    {
        lock (_lock)
        {
            if (!SmartSkip.Enabled || !SmartSkip.LearnSeries || sample == null ||
                (expectedRevision.HasValue && expectedRevision != SmartSkip.LearningRevision)) return false;
            return SmartSkip.TryChangeHistory(seasonKey, sample, TrySave);
        }
    }

    internal bool TryClearSkipHistory(string? seasonKey = null)
    {
        lock (_lock) return SmartSkip.TryChangeHistory(seasonKey, null, TrySave);
    }

    private bool WriteConfig(bool overwrite)
    {
        lock (_lock)
        {
            Sanitize();
            if (_writeBlocked) return false;

            var temp = $"{_configPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_configPath))!);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(stream, this, WriteOptions);
                File.Move(temp, _configPath, overwrite);
                SaveWarning = null;
                return true;
            }
            catch (Exception ex)
            {
                SaveWarning = "未能保存 config.json。请检查磁盘空间、文件占用和目录写入权限后重试。";
                ModLog.Error("Failed to save config.json", ex);
                try { File.Delete(temp); } catch { }
                return false;
            }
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
