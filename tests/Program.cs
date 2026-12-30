using System.Reflection;
using System.Runtime.Loader;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using HarmonyLib;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows10.0.17763.0")]

internal static partial class Program
{
    private static int _count;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
        _count++;
    }

    public static async Task<int> Main(string[] args)
    {
        try { await Run(args); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static async Task Run(string[] args)
    {
        var path = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "HostPath").Value!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var file = Path.Combine(path, name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
        Check(Path.GetFullPath(ModConfig.ModRootDir) == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            "isolated test directory");
        ModConfig.Current.CacheDirectory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        ModConfig.Current.FixPosterWall = false;
        if (args is ["--native", var fixtureDir, var variant])
        {
            NativeSmoke(path, fixtureDir, variant);
            return;
        }
        VerifyHost();
        await RunTests();
        Console.WriteLine($"All {_count} checks passed");
    }

    private static void VerifyHost()
    {
        var harmony = new Harmony("local.baomihua.tests");
        var host = typeof(NetDiskHelper).Assembly;
        Console.WriteLine("Host " + host.GetName().Version);
        PlaybackCachePatches.Install(harmony, host);
        PreparationPatches.Install(harmony);
        SmartSkipPatches.Install(harmony);
        CachePathPatches.Install(harmony);
        PosterWallPatches.Install(harmony);
        PosterBadgePatches.Install(harmony);
        PosterLayoutPatches.Install(harmony);
        ActorFilmographyPatches.Install(harmony);
        GlobalSearchPatches.Install(harmony);
        ThemeSurfacePatches.Install(harmony);
        SettingsUiPatches.Install(harmony);
        UpdateBannerPatches.Install(harmony);
        foreach (var item in PatchHealthTracker.GetSnapshot())
            Console.WriteLine($"{item.Id} {item.Ok} {item.Detail}");
        Check(!PatchHealthTracker.HasFailures, "Harmony hook compatibility");
    }

    private static async Task RunTests()
    {
        TestConfigRecovery();
        SmartSkipPolicyTests();
        SmartSkipConfigTests();
        SmartSkipResolverTests();
        SkipLearningTests();
        SkipHistoryTests();
        ManualSeekCaptureTests();
        PosterBadgeTests();
        PosterDataTests();
        PosterLayoutTests();
        LibraryAnalysisTests();
        await LibraryCatalogTests();
        await LibraryPerformanceTests();
        SearchMatcherTests();
        await DriveSearchTests();
        await OnlineSearchTests();
        await SearchSessionTests();
        TestPosterHandlers();
        await TestUpdateCheckRecovery();
        await TestUpdater();
        await TestThemes();
        TestPolicy();
        TestMetrics();
        PlaybackRefreshTests();
        await TestPreparation();
        await TestsOnDisk();
        await TestPosters();
    }
}
