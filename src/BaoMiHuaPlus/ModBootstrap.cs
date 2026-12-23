using System.Reflection;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using HarmonyLib;

namespace BaoMiHuaPlus;

public static class ModBootstrap
{
    private static int _patched;
    public static Harmony? HarmonyInstance { get; private set; }

    public static void Start()
    {
        try
        {
            var entry = Assembly.GetEntryAssembly();
            var (hostShort, hostFull) = ModMetadata.GetBaoMiHuaVersion();
            ModLog.Info($"BaoMiHuaPlus v{ModMetadata.PluginVersion} | Entry={entry?.GetName().Name ?? "(null)"} | Host={hostShort} ({hostFull})");

            var existing = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "BaoMiHua", StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                ApplyPatches(existing);
            }
            else
            {
                ModLog.Info("BaoMiHua assembly not loaded yet; subscribing to AssemblyLoad.");
                AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
                {
                    if (string.Equals(args.LoadedAssembly.GetName().Name, "BaoMiHua", StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyPatches(args.LoadedAssembly);
                    }
                };
            }
        }
        catch (Exception ex)
        {
            ModLog.Error("ModBootstrap.Start failed", ex);
        }
    }

    private static void ApplyPatches(Assembly baoMiHuaAsm)
    {
        if (Interlocked.Exchange(ref _patched, 1) != 0) return;

        try
        {
            ModLog.Info($"BaoMiHua loaded: {baoMiHuaAsm.FullName} @ {baoMiHuaAsm.Location}");
            HarmonyInstance = new Harmony("local.baomihua.plus");

            CachePathPatches.Install(HarmonyInstance);
            PlaybackCachePatches.Install(HarmonyInstance, baoMiHuaAsm);
            PosterWallPatches.Install(HarmonyInstance);
            ActorFilmographyPatches.Install(HarmonyInstance);
            SettingsUiPatches.Install(HarmonyInstance);
            UpdateBannerPatches.Install(HarmonyInstance);

            UpdateService.RecordStartupHealthState();

            // Fallback timer in case ShellPage failed to hook on a newer BaoMiHua version
            UpdateService.ScheduleStartupCheck(PatchHealthTracker.HasCriticalUiFailure ? 5000 : 8000);

            ModLog.Info($"All BaoMiHuaPlus patches processed. {PatchHealthTracker.BuildCompactSummary()}");
        }
        catch (Exception ex)
        {
            ModLog.Error("ApplyPatches failed", ex);
        }
    }
}
