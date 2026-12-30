using System.Runtime.CompilerServices;
using BaoMiHuaPlus;
using BaoMiHuaPlus.Patches;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.ViewModels;
using HarmonyLib;
using ModelResult = (bool Success, string? Message, Filmly.ViewModels.MediaViewModel? Model);
using SubtitleResult = (bool Success, System.Collections.Generic.IList<Filmly.Helpers.ResolutionsInfo.ResolutionSubtitle>? List);

internal static partial class Program
{
    private static async Task OriginalPreparationTests()
    {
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
