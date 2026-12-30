using System.Runtime.CompilerServices;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Services;
using Filmly.ViewModels;
using HarmonyLib;
using CacheType = Filmly.Services.ImageCacheService.ImageCacheType;
using ModelResult = (bool Success, string? Message, Filmly.ViewModels.MediaViewModel? Model);
using SubtitleResult = (bool Success, System.Collections.Generic.IList<Filmly.Helpers.ResolutionsInfo.ResolutionSubtitle>? List);

internal static partial class Program
{
    private static async Task CachePreparationTests()
    {
        // Exercise the loaded host layout without its constructor, directory
        // traversal, credentials or network. The test root is isolated by Run.
        var host = typeof(ImageCacheService);
        bool modern = host.Assembly.GetName().Version == new Version(1, 2, 8, 0);
        var service = (ImageCacheService)RuntimeHelpers.GetUninitializedObject(host);
        var directories = new Dictionary<CacheType, string>();
        AccessTools.Field(host, modern ? "UR" : "Ui").SetValue(service, directories);
        var urls = new Dictionary<string, string>();
        AccessTools.Field(host, modern ? "US" : "Uj").SetValue(service, urls);
        var failures = AccessTools.Field(host, modern ? "Um" : "UE");
        failures.SetValue(service, Activator.CreateInstance(failures.FieldType));
        string[] fields = modern ? ["UB", "Ub", "UC", "Uc", "UD", "Ud", "UE", "Ue", "UF", "Uf"]
            : ["ts", "tT", "tt", "tU", "tu", "tV", "tv", "tW", "tw", "tX"];
        string[] names = ["Recent", "Emby", "Jellyfin", "Fnos", "Film", "TVSeries", "TVFilmCover", "ActorHead", "SeasonEpisode", "Others"];
        string previous = ModConfig.Current.CacheDirectory;
        string sandbox = Path.Combine(AppContext.BaseDirectory, $"image-test-{Guid.NewGuid():N}");
        PatchHealthItem Health() => PatchHealthTracker.GetSnapshot().Single(x => x.Id == "cache_path");
        try
        {
            foreach (var folder in new[] { "first", "second" })
            {
                ModConfig.Current.CacheDirectory = Path.Combine(sandbox, folder);
                string root = Path.Combine(ModConfig.Current.CacheDirectory, "ImgCache");
                var status = await CachePathPatches.ApplyImageCacheDirectory(service, null);
                Check(status == null && Health().Ok && (string?)AccessTools.Field(host, modern ? "Ua" : "tS").GetValue(service) == root &&
                    directories.Count == fields.Length && Enumerable.Range(0, fields.Length).All(i =>
                    {
                        string path = Path.Combine(root, names[i]);
                        return Directory.Exists(path) && directories[(CacheType)i] == path &&
                            (string?)AccessTools.Field(host, fields[i]).GetValue(service) == path;
                    }), $"image cache root, all ten enum paths and host fields agree ({folder})");
            }

            var current = ModConfig.Current.CacheDirectory;
            int saves = 0;
            bool RejectSave() { saves++; return false; }
            foreach (string child in new[] { "PlaybackTemp", Path.Combine("ImgCache", "Film") })
            {
                string blocked = Path.Combine(sandbox, Guid.NewGuid().ToString("N"));
                string file = Path.Combine(blocked, child);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "blocked");
                var error = await CachePathPatches.ChangeDirectoryAsync(blocked, RejectSave);
                Check(error?.Contains("无法写入") == true && !Health().Ok && saves == 0 &&
                    ModConfig.Current.CacheDirectory == current && File.ReadAllText(file) == "blocked" &&
                    directories[CacheType.EmFilmImageCache] == Path.Combine(current, "ImgCache", "Film"),
                    "blocked playback or image paths are rejected before changing settings or live mappings");
            }
            var writable = Path.Combine(sandbox, "writable");
            var rejected = await CachePathPatches.ChangeDirectoryAsync(writable, RejectSave);
            Check(rejected?.Contains("保存") == true && saves == 1 && ModConfig.Current.CacheDirectory == current &&
                !Directory.EnumerateFiles(writable, "*", SearchOption.AllDirectories).Any(),
                "failed save preserves the previous setting and preflight leaves no probe files");
            var interrupted = await CachePathPatches.ChangeDirectoryAsync(writable, () => throw new IOException());
            Check(interrupted != null && !Health().Ok && ModConfig.Current.CacheDirectory == current,
                "a throwing save handler cannot leave the requested directory in memory");

            urls.Add("old", "old");
            var failed = await CachePathPatches.ApplyImageCacheDirectory(service,
                () => Task.FromException(new IOException("private-cache-detail")));
            Check(failed?.Contains("重扫失败") == true && urls.Count == 0 && !Health().Ok &&
                !Health().Detail.Contains("private-cache-detail"), "a failed traversal is observed and reported without paths");
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var earlier = CachePathPatches.ApplyImageCacheDirectory(service, () => pending.Task);
            Check(!earlier.IsCompleted, "a cache switch waits for its traversal");
            var recovered = await CachePathPatches.ApplyImageCacheDirectory(service, () => Task.CompletedTask);
            pending.SetException(new IOException());
            await earlier;
            Check(recovered == null && Health().Ok, "a successful retry restores cache health despite an older late failure");
        }
        finally { ModConfig.Current.CacheDirectory = previous; }

        var detect = AccessTools.DeclaredMethod(host, "A", [typeof(byte[])]);
        var convert = AccessTools.DeclaredMethod(host, "a", [typeof(byte[])]);
        Check(detect?.IsStatic == true && detect.ReturnType == typeof(bool) &&
            convert?.IsStatic == true && convert.ReturnType == typeof(Task<byte[]>),
            "host poster codec detection and conversion signatures");

        // The same AI lookup runs concurrently for the alternate stream. Only
        // the original branch may confirm the address timing in the new layout.
        var harmony = new Harmony("local.baomihua.tests.original-branch");
        void Hook(string name, string before, string? after = null) =>
            harmony.Patch(AccessTools.Method(typeof(Program), name),
                new HarmonyMethod(typeof(PreparationPatches), before),
                after == null ? null : new HarmonyMethod(typeof(PreparationPatches), after));
        Hook(nameof(PrepareProbe), "Begin", "End");
        Hook(nameof(OriginalProbe), "BeginOriginal", "EndOriginal");
        Hook(nameof(SubtitleProbe), "MarkOriginalSubtitles");
        Hook(nameof(SubtitleProbe), "BeforeSubtitles", "AfterSubtitles");
        bool merge = ModConfig.Current.MergeBaiduSubtitleRequests;
        try
        {
            var info = (PlayRelatedInfo)RuntimeHelpers.GetUninitializedObject(typeof(PlayRelatedInfo));
            foreach (bool enabled in new[] { false, true })
            {
                ModConfig.Current.MergeBaiduSubtitleRequests = enabled;
                var cases = Enum.GetValues<OriginalCase>();
                var calls = await Task.WhenAll(cases.Select(c => PrepareProbe(info, c)));
                var timings = calls.Select(r => PreparationPatches.Lookup(r.Model!.PlaybackItem.Value)?.Timing).ToArray();
                Check(timings[0] is { AddressMs: >= 0, OriginalSubtitleMs: >= 0 } valid &&
                    valid.AddressMs + valid.OriginalSubtitleMs <= valid.ResolveMs &&
                    valid.Merged == (enabled ? 1 : 0),
                    $"original address and blocking subtitle phases measured even when merged ({enabled})");
                Check(timings.Skip(1).All(t => t is { AddressMs: -1, OriginalSubtitleMs: -1 }),
                    $"alternate-only, failed and mismatched originals never mark the address ready ({enabled})");
            }
        }
        finally { ModConfig.Current.MergeBaiduSubtitleRequests = merge; }
    }

    private enum OriginalCase { Success, AlternateOnly, Failed, Mismatched }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<SubtitleResult> SubtitleProbe(object _, PlayRelatedInfo info) =>
        Task.FromResult<SubtitleResult>((true, new List<ResolutionsInfo.ResolutionSubtitle>()));

    private static MediaViewModel ProbeModel(PlayRelatedInfo info) =>
        new(new Uri("https://example.invalid/test")) { PlayRelatedInfo = info };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ModelResult> OriginalProbe(PlayRelatedInfo info, OriginalCase mode, Task gate)
    {
        await gate.ConfigureAwait(false);
        if (mode != OriginalCase.AlternateOnly) await SubtitleProbe(new(), info);
        if (mode == OriginalCase.Failed) return (false, null, null);
        if (mode == OriginalCase.Mismatched)
            info = (PlayRelatedInfo)RuntimeHelpers.GetUninitializedObject(typeof(PlayRelatedInfo));
        return (true, null, ProbeModel(info));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ModelResult> PrepareProbe(PlayRelatedInfo info, OriginalCase mode)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = OriginalProbe(info, mode, gate.Task);
        await SubtitleProbe(new(), info);
        gate.SetResult();
        var result = await original;
        return mode == OriginalCase.Success ? result : (true, null, ProbeModel(info));
    }
}
