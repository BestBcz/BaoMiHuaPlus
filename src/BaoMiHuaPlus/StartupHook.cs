using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using BaoMiHuaPlus;

// CoreCLR DOTNET_STARTUP_HOOKS requires a global-namespace type named StartupHook
// with public static void Initialize().
internal sealed class StartupHook
{
    private static string _modDir = string.Empty;

    public static void Initialize()
    {
        try
        {
            _modDir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location) ?? ModConfig.ModRootDir;

            AssemblyLoadContext.Default.Resolving += (alc, asmName) =>
            {
                if (string.IsNullOrEmpty(asmName.Name)) return null;
                var candidate = Path.Combine(_modDir, asmName.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return alc.LoadFromAssemblyPath(candidate);
                }
                return null;
            };

            ModLog.Info("==================================================");
            ModLog.Info($"BaoMiHuaPlus StartupHook.Initialize() PID={Environment.ProcessId}");
            ModLog.Info($"ProcessPath={Environment.ProcessPath}");
            ModLog.Info($"ModDir={_modDir}");

            // Apply TEMP/TMP redirect as early as possible (before native DLLs load)
            ModConfig.ApplyTempRedirect();
            _ = Task.Run(ModConfig.CleanupOrphanPlaybackTemp);

            // Must be in a separate non-inlined method so JIT resolves 0Harmony AFTER Resolving is registered
            InitBootstrap();
        }
        catch (Exception ex)
        {
            ModLog.Error("StartupHook.Initialize fatal error", ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitBootstrap()
    {
        ModBootstrap.Start();
    }
}
