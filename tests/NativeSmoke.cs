using System.Collections;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using HarmonyLib;

internal static partial class Program
{
    // Isolated process, no WinUI or real accounts. Use only locally generated fixtures.
    private static void NativeSmoke(string path, string dir, string variant)
    {
        var host = typeof(NetDiskHelper).Assembly;
        Environment.SetEnvironmentVariable("PATH", path + ";" + Environment.GetEnvironmentVariable("PATH"));
        bool currentHost = ModMetadata.IsClient128;
        var wrapper = host.GetType(currentHost ? "a.an" : "a.ai", true)!;
        var options = host.GetType(currentHost ? "a.aN" : "a.aI", true)!;
        var harmony = new Harmony("local.baomihua.native-tests");
        var load = wrapper.GetMethod("A", [typeof(string), typeof(string), typeof(string), typeof(bool)])!;
        Type[] seekArgs = currentHost ? [typeof(double), typeof(Action<bool>), typeof(bool)]
            : [typeof(double), typeof(Action<bool>)];
        var seek = wrapper.GetMethod("A", seekArgs)!;
        var start = wrapper.GetMethod("D", Type.EmptyTypes)!;
        var clock = wrapper.GetMethod("P", Type.EmptyTypes)!;
        var create = wrapper.GetMethod("A", [options])!;
        var cfg = ModConfig.Current;
        cfg.MinBufferSeconds = 2;
        cfg.ResumeBufferSeconds = 8;
        cfg.MaxBufferSeconds = 300;
        cfg.FastSeekMode = true;
        if (variant == "current")
        {
            PlaybackCachePatches.Install(harmony, host);
            Check(!PatchHealthTracker.HasFailures, "native playback hooks");
        }
        else if (variant != "stock")
        {
            var oldDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "previous")).FullName;
            string file = Path.Combine(oldDir, "BaoMiHuaPlus.dll");
            using var zip = ZipFile.OpenRead(variant);
            zip.Entries.Single(e => e.FullName.Replace('\\', '/') == "dist/BaoMiHuaPlus.dll").ExtractToFile(file, true);
            File.WriteAllText(Path.Combine(oldDir, "config.json"), """{"MinBufferSeconds":2,"ResumeBufferSeconds":8,"MaxBufferSeconds":300,"FastSeekMode":true}""");
            var context = new AssemblyLoadContext("previous");
            var assembly = context.LoadFromAssemblyPath(file);
            Check(assembly.GetName().Version?.ToString(3) == "1.2.0", "previous plugin version");
            assembly.GetType(typeof(PlaybackCachePatches).FullName!, true)!.GetMethod("Install")!.Invoke(null, [harmony, host]);
        }

        foreach (var codec in new[] { "h264.mkv", "hevc.mkv", "av1.mkv", "stream.m3u8" })
        {
            var opt = Activator.CreateInstance(options)!;
            void Set(string key, object value) => options.GetMethod(key, [value.GetType()])!.Invoke(opt, [value]);
            Set("A", 2); Set("a", 8); Set("B", 120); Set("b", true); Set("D", true); Set("A", 15000000L);
            using var player = (IDisposable)create.Invoke(null, [opt])!;
            int Option(string field) => (int)AccessTools.Field(options, field).GetValue(opt)!;
            Check(Option(currentHost ? "vJ" : "VJ") == (variant is "current" or "stock" ? 2 : 1)
                && Option(currentHost ? "vj" : "Vj") == 8
                && Option(currentHost ? "vK" : "VK") == (variant == "stock" ? 120 : 300), "actual native options");
            double Position() => (double)clock.Invoke(player, null)!;
            var sw = Stopwatch.StartNew();
            load.Invoke(player, [Path.GetFullPath(Path.Combine(dir, codec)), null, null, false]);
            start.Invoke(player, null);
            bool advanced = SpinWait.SpinUntil(() => Position() > 0.05, 10000);
            Console.WriteLine($"{variant} {codec} first clock >50ms at {sw.ElapsedMilliseconds} ms, pos={Position()}");
            Check(advanced, codec + " clock advances");
            var tracks = wrapper.GetProperty(currentHost ? "DGQ" : "DAY")!.GetValue(player)!;
            int Count(string method) => ((IEnumerable)tracks.GetType().GetMethod(method, Type.EmptyTypes)!.Invoke(tracks, null)!).Cast<object>().Count();
            Check(Count("A") == 2 && Count("a") >= 1, "video with two audio tracks");
            tracks.GetType().GetMethod("A", [typeof(string), typeof(bool)])!.Invoke(tracks,
                [Path.GetFullPath(Path.Combine(dir, "external.srt")), true]);
            Check(SpinWait.SpinUntil(() => Count("B") > 0, 4000), "external subtitle registered");
            sw.Restart();
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<bool> callback = ok => { Console.WriteLine($"native seek callback at {sw.ElapsedMilliseconds} ms"); completion.TrySetResult(ok); };
            seek.Invoke(player, currentHost ? [4.0, callback, seek.GetParameters()[2].DefaultValue] : [4.0, callback]);
            Check(completion.Task.Wait(6000) && completion.Task.Result, "native seek completion");
            Check(SpinWait.SpinUntil(() => Position() is > 4.05 and < 6, 6000), "seek clock advances past 4s");
            Console.WriteLine($"seek clock at {sw.ElapsedMilliseconds} ms");
            wrapper.GetMethod("c", Type.EmptyTypes)!.Invoke(player, null);
        }
    }
}
