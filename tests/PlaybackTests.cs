using System.Runtime.CompilerServices;
using System.Text.Json;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Playback;
using Filmly.ViewModels;
using HarmonyLib;
using Subtitle = Filmly.Helpers.ResolutionsInfo.ResolutionSubtitle;
using SubtitleResult = (bool Success, System.Collections.Generic.IList<Filmly.Helpers.ResolutionsInfo.ResolutionSubtitle>? List);
using ModelResult = (bool Success, string? Message, Filmly.ViewModels.MediaViewModel? Model);

internal static partial class Program
{
    private static MediaPlayerKitPlayer DetachedPlayer()
    {
        var player = (MediaPlayerKitPlayer)RuntimeHelpers.GetUninitializedObject(typeof(MediaPlayerKitPlayer));
        GC.SuppressFinalize(player);
        return player;
    }

    // Exercise real host option accessors and the installed bindings without
    // constructing a WinUI player, creating a native decoder or opening media.
    private static void TestPlaybackBindings()
    {
        var playerType = typeof(MediaPlayerKitPlayer);
        var hooks = typeof(PlaybackCachePatches);
        var options = playerType.Assembly.GetType("a.aN", true)!;
        var values = RuntimeHelpers.GetUninitializedObject(options);
        object?[] create = [values, null];
        AccessTools.Method(hooks, "PrefixCreateNativePlayer").Invoke(null, create);
        int Read(string name) => (int)AccessTools.DeclaredMethod(options, name, Type.EmptyTypes).Invoke(values, null)!;
        Check(create[1] is BufferPolicy policy && policy == ModConfig.Current.Buffer &&
            (Read("A"), Read("a"), Read("B")) == (policy.Min, policy.Resume, policy.Max),
            "native option getters see minimum, resume and maximum seconds in the correct slots");

        var player = DetachedPlayer();
        void Set(string name, object value) =>
            AccessTools.DeclaredField(playerType, name).SetValue(player, value);
        Set("baS", new object());
        Set("bat", 3_000_000d);
        Set("baU", 1_500_000d);
        Set("baV", 32.5d);
        var sample = ((double, double, double))AccessTools.Method(hooks, "Sample").Invoke(null, [player])!;
        Check(sample == (3_000_000d, 1_500_000d, 32.5d), "network sample separates download, required rate and buffered seconds");
        bool CanDowngrade(bool software)
        {
            Set("bae", software);
            object?[] args = [player, null];
            AccessTools.Method(hooks, "BeforeDowngrade").Invoke(null, args);
            return (bool)args[1]!;
        }
        Check(CanDowngrade(false) && !CanDowngrade(true), "only hardware playback is eligible for fallback");
    }

    private static void TestPolicy()
    {
        TestPlaybackBindings();
        var timer = RuntimeHelpers.GetUninitializedObject(typeof(Filmly.Controls.Managers.SeekBarTimerManager));
        var schedule = AccessTools.Method(typeof(PlaybackCachePatches), "PrefixScheduleSeek");
        bool Debounce()
        {
            object[] arguments = [timer, true];
            schedule.Invoke(null, arguments);
            return (bool)arguments[1];
        }
        ModConfig.Current.FastSeekMode = true;
        Check(!Debounce() && Debounce(), "single seek immediate, repeated seek debounced");
        ModConfig.Current.FastSeekMode = false;
        Check(Debounce(), "disabled fast seek preserves host debounce");
        var legacy = JsonSerializer.Deserialize<ModConfig>("""{"MinBufferSeconds":2,"ResumeBufferSeconds":8,"EnableBaiduStreamPool":true}""")!;
        legacy.Sanitize();
        Check(legacy.FastSeekMode && legacy.Pool == PoolMode.On && legacy.Buffer == new BufferPolicy(2,8,300), "legacy config + fast seek");
        legacy.BaiduStreamPoolMode = PoolMode.Smart;
        legacy.Sanitize();
        Check(legacy.Pool == PoolMode.Smart && !legacy.EnableBaiduStreamPool, "smart mode disabled on downgrade");
        legacy.PlaybackPreset = BufferPreset.UltraHD;
        Check(legacy.Buffer == new BufferPolicy(3,12,900) && legacy.MinBufferSeconds == 2, "preset preserves custom values");
        legacy.PlaybackPreset = BufferPreset.Stable;
        Check(legacy.Buffer == new BufferPolicy(4,15,600), "stable preset");
        legacy.PlaybackPreset = BufferPreset.Fast;
        Check(legacy.Buffer == new BufferPolicy(1,3,180), "fast preset");
        legacy.PlaybackPreset = BufferPreset.Balanced;
        Check(legacy.Buffer == new BufferPolicy(2,8,300), "balanced preset");
        Check(BufferPolicy.Recommend(1,3,4) == "弱网稳定" && BufferPolicy.Recommend(9e6,7e6,30) == "4K 原盘", "recommendation");
        const string direct = "https://d.pcs.baidu.com/file?test";
        PoolDecision Smart(string url, bool original = true, bool retry = false, bool native = false) =>
            StreamPolicy.Decide(PoolMode.Smart, native, url, "pan.baidu.com", original, retry);
        Check(Smart(direct) == PoolDecision.Smart && Smart(direct, retry:true) == PoolDecision.Fallback, "Baidu fallback on retry");
        Check(Smart(direct, false) == PoolDecision.Off && Smart("https://cdn.115.com/file", native:true) == PoolDecision.Native, "keep transcodes and 115 native");
        Check(StreamPolicy.Decide(PoolMode.On, false, direct, null, false, true) == PoolDecision.Forced
            && StreamPolicy.Decide(PoolMode.Off, false, direct, null, true, false) == PoolDecision.Off, "manual pool modes");
        foreach (var url in new[] { "https://d.pcs.baidu.com/index.M3U8?x", "https://a.baidupcs.com/a.mpd", "https://webdav.local/?baidu.com",
            "https://notbaidu.com/video", "smb://server/video", "file:///test.mkv" })
            Check(Smart(url) == PoolDecision.Off, "skip " + url);
    }

    private static void TestMetrics()
    {
        var m = new PlaybackMetrics(1100, 1000);
        m.Loaded(1150); m.Buffering(1200); m.Playing(1500);
        Check(m.LoadMs == 50 && m.StartupMs == 500 && m.Stalls == 0, "startup not a stall");
        m.Buffering(2000); m.Buffering(2100); m.Playing(2300);
        m.Seek(2500, 120); m.Buffering(2501); m.Position(2510, 20); m.Playing(2600);
        Check(m.LastSeekMs == -1, "stale position ignored");
        m.Position(2750,120);
        Check(m.LastSeekMs == 250 && m.WaitingMs(3000) == 300 && m.Stalls == 1, "seek and stalls separated");
        m.Seek(3500, 35); m.Position(3510, 35); m.Buffering(3520); m.Fail(3600);
        Check(m.ErrorStage == "缓冲", "error stage");
        var longRun = new PlaybackMetrics(0, 0);
        longRun.Playing(0);
        for (int i = 1; i <= 18000; i++)
        {
            long now = i * 100;
            if (i % 3000 == 100) longRun.Buffering(now);
            if (i % 3000 == 120) longRun.Playing(now);
            longRun.Position(now, i / 10d);
        }
        Check(longRun.Stalls == 6 && longRun.WaitingMs(1800000) == 12000, "30 minute simulated event sequence");
        Check(m.LoadToPlayingMs == 400 && m.BeforeLoadMs == 100, "async startup separate from load call");
        m.Seek(4000, 88); m.Pause(4020);
        Check(m.CompletedSeeks == 2 && m.LastSeekMs == 10, "cancelled jump keeps last finished seek");

        var map = new BufferTimeline();
        (double, double)[] Ranges() => map.Segments.Select(r => (r.Start, r.End)).ToArray();
        map.Sample(10, 60, 300, 1000, 1, false);
        map.Seek(40, 2000, 1);
        map.Sample(40, 60, 300, 2200, 1, false);
        Check(Ranges().SequenceEqual([(10d,70d)]), "ignore delayed buffer stats");
        map.Sample(40, 30, 300, 3400, 2, false);
        Check(Ranges().SequenceEqual([(10d,70d)]), "hit preserves range");
        map.Seek(200, 4000, 2);
        map.Sample(200, 30, 300, 5400, 2, false);
        Check(!map.Contains(200), "unchanged old stats not pasted onto seek position");
        map.Sample(200, 15, 300, 5600, 2, false);
        map.Sample(210, 15, 300, 5900, 2, false);
        map.Sample(50, 120, 300, 6000, 2, true);
        Check(Ranges().SequenceEqual([(10d,70d),(200d,225d)]) && !map.Contains(90), "disjoint windows survive drag");
        map.Seek(115, 6100, 2);
        map.Sample(115, 17, 300, 7600, 2, false);
        Check(Ranges().SequenceEqual([(10d,70d),(115d,132d),(200d,225d)]), "backward seek inserts in order");
        map.Sample(68, 139, 300, 7800, 2, false);
        Check(Ranges().SequenceEqual([(10d,225d)]), "bridging windows merge");
        map.Sample(294, 16, 300, 7900, 2, false);
        map.Seek(40, 8000, 2);
        map.Sample(40, 0, 300, 11000, 2, false);
        map.Sample(double.NaN, 50, 300, 11100, 2, false);
        Check(Ranges().SequenceEqual([(10d,40d),(294d,300d)]), "empty miss trims only affected span and clips at end");
        map.Sample(0, 5, 120, 12000, 0, false);
        Check(Ranges().SequenceEqual([(0d,5d)]) && new BufferTimeline().Segments.Count == 0, "duration and session isolation");
        for (int i = 0; i < 90; i++) map.Sample(i, 0.5, 120, 13000+i, 0, false);
        Check(map.Segments.Count == BufferTimeline.Limit && map.Contains(89) && !map.Contains(0), "bounded history");
    }

    private static int _requests;
    private static bool _failFirst;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<SubtitleResult> Fetch(object _, PlayRelatedInfo info)
    {
        int n = Interlocked.Increment(ref _requests);
        await Task.Delay(20);
        return _failFirst && n == 1 ? (false, null) : (true, new List<Subtitle> { new("zh", new Uri("file:///example.srt")) });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<ModelResult> Prepare(PlayRelatedInfo info) => PrepareOriginal(info);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ModelResult> PrepareOriginal(PlayRelatedInfo info)
    {
        var first = Fetch(new(), info);
        await Task.Yield();
        var second = Fetch(new(), info);
        var results = await Task.WhenAll(first, second);
        if (_failFirst)
        {
            Check(!results[0].Success && (await Fetch(new(), info)).Success, "failed subtitles can retry");
        }
        else
        {
            Check(results.All(r => r.Success) && results[0].List![0] != results[1].List![0], "subtitle results independent");
            Check((await Fetch(new(), info)).Success, "sequential subtitle lookup");
        }
        return (true, null, new MediaViewModel(new Uri("https://d.pcs.baidu.com/file")) { PlayRelatedInfo = info });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<ModelResult> Retry(MediaViewModel model) => Prepare(model.PlayRelatedInfo!);

    // This test process has no WinUI dispatcher or host DI container. Only source binding is exercised.
    private static bool SkipTrackSetup() => false;

    // Exercise the same native load prefix as the real hook without sending a network request.
    private static bool Load(PlaybackItem item, bool native = false)
    {
        var player = DetachedPlayer();
        var nativeField = AccessTools.Field(typeof(MediaPlayerKitPlayer), "baD");
        var wrapper = RuntimeHelpers.GetUninitializedObject(nativeField.FieldType);
        GC.SuppressFinalize(wrapper);
        nativeField.SetValue(player, wrapper);
        AccessTools.Field(typeof(MediaPlayerKitPlayer), "bal").SetValue(player, item);
        Check(ReferenceEquals(player.CurPlaybackItem, item), "load prefix uses the active playback item");
        var hooks = typeof(PlaybackCachePatches);
        AccessTools.Method(hooks, "PostfixPlayerCtor").Invoke(null, [player]);
        AccessTools.Method(hooks, "BeforePlay").Invoke(null, [player]);
        object?[] args = [wrapper, item.Mrl, "pan.baidu.com", native, null];
        AccessTools.Method(hooks, "PrefixLoadMediaEx").Invoke(null, args);
        return (bool)args[3]!;
    }

    private static async Task TestPreparation()
    {
        var h = new Harmony("local.baomihua.subtitle-tests");
        foreach (var type in new[] { typeof(Filmly.Playback.MediaAudioTrackList), typeof(Filmly.Playback.MediaSubtitleTrackList) })
            h.Patch(AccessTools.Constructor(type, Type.EmptyTypes), prefix: new HarmonyMethod(typeof(Program), nameof(SkipTrackSetup)));
        void Hook(string name, string before, string after) => h.Patch(AccessTools.Method(typeof(Program), name),
            new HarmonyMethod(typeof(PreparationPatches), before), new HarmonyMethod(typeof(PreparationPatches), after));
        Hook(nameof(Prepare), "Begin", "End");
        Hook(nameof(PrepareOriginal), "BeginOriginal", "EndOriginal");
        h.Patch(AccessTools.Method(typeof(Program), nameof(Fetch)),
            prefix: new HarmonyMethod(typeof(PreparationPatches), "MarkOriginalSubtitles"));
        Hook(nameof(Fetch), "BeforeSubtitles", "AfterSubtitles");
        Hook(nameof(Retry), "BeginPlay", "EndPlay");
        var info = (PlayRelatedInfo)RuntimeHelpers.GetUninitializedObject(typeof(PlayRelatedInfo));
        ModConfig.Current.MergeBaiduSubtitleRequests = true;
        var results = await Task.WhenAll(Prepare(info), Prepare(info));
        var model = results[0].Model!;
        var item = model.PlaybackItem.Value;
        var source = PreparationPatches.Lookup(item);
        Check(_requests == 2 && source?.Timing?.Merged == 2, "one fetch per overlapping preparation");
        ModConfig.Current.BaiduStreamPoolMode = PoolMode.Smart;
        Check(Load(item!) && source!.Timing!.SmartPoolUsed, "native load prefix enables smart pool for original");
        model.IsEncounterFatalError = true;
        var retry = (await Retry(model)).Model!;
        Check(PreparationPatches.Lookup(retry.PlaybackItem.Value)?.Timing?.Fallback == true, "official retry inherits fallback");
        Check(!Load(retry.PlaybackItem.Value!), "smart mode disabled during retry");
        model.IsEncounterFatalError = false;
        var normal = (await Retry(model)).Model!;
        Check(PreparationPatches.Lookup(normal.PlaybackItem.Value)?.Timing?.Fallback == false, "new play resets fallback");
        Check(Load(normal.PlaybackItem.Value!), "fresh play restores smart mode");
        Check(Load(new PlaybackItem("https://115.com/data"), true), "native pool kept at load");
        _requests = 0;
        _failFirst = true;
        await Prepare(info);
        Check(_requests == 2, "only failed group refetched");
        _requests = 0;
        _failFirst = false;
        ModConfig.Current.MergeBaiduSubtitleRequests = false;
        await Prepare(info);
        Check(_requests == 3, "experimental option off");
    }
}
