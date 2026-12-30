using System.Reflection;
using System.Runtime.CompilerServices;
using BaoMiHuaPlus.Services;
using Filmly.Helpers;
using Filmly.Playback;
using Filmly.ViewModels;
using HarmonyLib;
using SubtitleResult = (bool Success, System.Collections.Generic.IList<Filmly.Helpers.ResolutionsInfo.ResolutionSubtitle>? List);
using ModelResult = (bool Success, string? Message, Filmly.ViewModels.MediaViewModel? Model);

namespace BaoMiHuaPlus.Patches;

internal static class PreparationPatches
{
    private static long _nextId;
    private static readonly AsyncLocal<Preparation?> Current = new();
    private static readonly AsyncLocal<OriginalCall?> Original = new();
    private static readonly AsyncLocal<PlayRelatedInfo?> Retrying = new();
    private static readonly ConditionalWeakTable<MediaViewModel, Preparation> Models = new();
    private static readonly ConditionalWeakTable<PlaybackItem, Source> Items = new();
    internal static bool CanDetectRetry { get; private set; }

    internal sealed record Source(Preparation? Timing, bool Original);
    private sealed class OriginalCall(Preparation scope)
    {
        internal readonly Preparation Scope = scope;
        internal long SubtitleStart = -1;
    }
    internal sealed class Preparation(PlayRelatedInfo info)
    {
        internal readonly PlayRelatedInfo Info = info;
        internal readonly long Id = Interlocked.Increment(ref _nextId);
        internal readonly long Start = Environment.TickCount64;
        internal readonly bool Fallback = ReferenceEquals(Retrying.Value, info);
        internal volatile bool SmartPoolUsed;
        internal long ResolveMs = -1;
        internal long AddressMs = -1;
        internal long OriginalSubtitleMs = -1;
        internal long SubtitleMs = -1;
        internal int Merged;
        internal TaskCompletionSource<SubtitleResult>? Shared;
        internal int Loaded;
    }

    internal static Source? Lookup(PlaybackItem? item) =>
        item != null && Items.TryGetValue(item, out var source) ? source : null;

    internal static void Install(Harmony harmony)
    {
        bool core = PatchGroup.Install(harmony, typeof(PreparationPatches), "playback_prepare", "片源准备计时", group =>
        {
            var prepare = AccessTools.Method(typeof(NetDiskHelper), nameof(NetDiskHelper.CreateNewMediaViewModelImp), [typeof(PlayRelatedInfo)]);
            if (prepare?.ReturnType != typeof(Task<ModelResult>)) throw new MissingMethodException("CreateNewMediaViewModelImp");
            group.Add(prepare, nameof(Begin), nameof(End));
            var create = AccessTools.DeclaredMethod(typeof(MediaViewModel), "A", Type.EmptyTypes);
            if (create?.ReturnType != typeof(PlaybackItem)) throw new MissingMethodException("PlaybackItem factory");
            group.Add(create, postfix: nameof(Bind));
        });
        if (!core) return;
        CanDetectRetry = PatchGroup.Install(harmony, typeof(PreparationPatches), "pool_retry", "百度流池重试降级", group =>
        {
            var play = AccessTools.DeclaredMethod(typeof(MediaPlayerListViewModel), "A", [typeof(MediaViewModel)]);
            if (play?.ReturnType != typeof(Task)) throw new MissingMethodException("Play command");
            group.Add(play, nameof(BeginPlay), nameof(EndPlay));
        });
        PatchGroup.Install(harmony, typeof(PreparationPatches), "baidu_timing", "百度地址与字幕准备计时", group =>
        {
            var type = typeof(NetDiskHelper).GetNestedType("a", BindingFlags.NonPublic)
                ?? throw new TypeLoadException("Baidu provider");
            var original = AccessTools.DeclaredMethod(type, "CreateNewMediaViewModel", [typeof(PlayRelatedInfo)]);
            if (original?.ReturnType != typeof(Task<ModelResult>) || original.IsStatic)
                throw new MissingMethodException("Baidu original resolution");
            if (type.Assembly.GetName().Version == new Version(1, 2, 8, 0))
            {
                // The 1.2.8 external subtitle loader runs in the background,
                // after the model already exists. It is no longer a start marker.
                var subtitles = SubtitleMethod(type) ?? throw new MissingMethodException("Baidu original subtitles");
                group.Add(subtitles, nameof(MarkOriginalSubtitles));
                group.Add(original, nameof(BeginOriginal), nameof(EndOriginal));
                return;
            }
            var external = AccessTools.DeclaredMethod(type, "A", [typeof(string), typeof(string), typeof(PlayRelatedInfo)]);
            if (type.Assembly.GetName().Version != new Version(1, 2, 6, 0) || external?.IsStatic != true
                || !typeof(Task).IsAssignableFrom(external.ReturnType)) throw new MissingMethodException("Baidu original resolution");
            group.Add(external, nameof(AddressReady));
            group.Add(original, postfix: nameof(ObserveOriginal));
        });
        PatchGroup.Install(harmony, typeof(PreparationPatches), "subtitle_merge", "百度字幕请求合并", group =>
        {
            var type = typeof(NetDiskHelper).GetNestedType("a", BindingFlags.NonPublic);
            group.Add(SubtitleMethod(type), nameof(BeforeSubtitles), nameof(AfterSubtitles));
        });
    }

    private static MethodInfo? SubtitleMethod(Type? type) =>
        type?.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly).SingleOrDefault(m =>
            m.ReturnType == typeof(Task<SubtitleResult>) &&
            m.GetParameters().Select(p => p.ParameterType).SequenceEqual(
                [typeof(NtHelperRecord.GetDriveAllTokens_RES.Baidu_credentials), typeof(PlayRelatedInfo)]));

    // The host starts the original and alternate resolution tasks in this async context.
    // Restoring the previous value immediately after Task creation isolates overlapping plays.
    private static void Begin(PlayRelatedInfo __0, out Preparation? __state)
    {
        __state = Current.Value;
        Current.Value = __0 == null ? null : new(__0);
    }

    private static void End(Preparation? __state, ref Task<ModelResult> __result)
    {
        var scope = Current.Value;
        Current.Value = __state;
        if (scope != null && __result != null) __result = ObserveModel(__result, scope);
    }

    // In 1.2.6 the first external subtitle lookup follows successful dlink resolution.
    // Never inspect the path, credentials or URL. Resolution enumeration runs concurrently.
    private static void AddressReady(PlayRelatedInfo __2)
    {
        if (Current.Value is { } scope && ReferenceEquals(scope.Info, __2))
            Interlocked.CompareExchange(ref scope.AddressMs, Environment.TickCount64 - scope.Start, -1);
    }

    private static void ObserveOriginal(PlayRelatedInfo __0, ref Task<ModelResult> __result)
    {
        if (Current.Value is { } scope && ReferenceEquals(scope.Info, __0) && __result != null)
            __result = TimeOriginal(__result, scope);
    }

    private static async Task<ModelResult> TimeOriginal(Task<ModelResult> task, Preparation scope)
    {
        try { return await task.ConfigureAwait(false); }
        finally
        {
            if (scope.AddressMs >= 0)
                scope.OriginalSubtitleMs = Environment.TickCount64 - scope.Start - scope.AddressMs;
        }
    }

    // 1.2.8 checks the address response and file list, awaits AI subtitles,
    // constructs the original model, then schedules external subtitles. Both
    // original and alternate streams call the same AI method with the same info.
    // Capture the original task's execution context only, even on a merged call.
    private static void BeginOriginal(PlayRelatedInfo __0, out OriginalCall? __state)
    {
        __state = Original.Value;
        Original.Value = Current.Value is { } scope && ReferenceEquals(scope.Info, __0) ? new(scope) : null;
    }

    private static void MarkOriginalSubtitles(PlayRelatedInfo __1)
    {
        if (Original.Value is { } call && ReferenceEquals(Current.Value, call.Scope) &&
            ReferenceEquals(call.Scope.Info, __1))
            Interlocked.CompareExchange(ref call.SubtitleStart, Environment.TickCount64, -1);
    }

    private static void EndOriginal(OriginalCall? __state, ref Task<ModelResult> __result)
    {
        var call = Original.Value;
        Original.Value = __state;
        if (call != null && __result != null) __result = ConfirmOriginal(__result, call);
    }

    private static async Task<ModelResult> ConfirmOriginal(Task<ModelResult> task, OriginalCall call)
    {
        var result = await task.ConfigureAwait(false);
        long marker = Interlocked.Read(ref call.SubtitleStart);
        var scope = call.Scope;
        // A successful model confirms the returned address was usable. A
        // failed original branch must never qualify another stream for pooling.
        if (marker >= scope.Start && result.Success && result.Model != null &&
            ReferenceEquals(result.Model.PlayRelatedInfo, scope.Info) &&
            Interlocked.CompareExchange(ref scope.AddressMs, marker - scope.Start, -1) == -1)
            scope.OriginalSubtitleMs = Environment.TickCount64 - marker;
        return result;
    }

    private static async Task<ModelResult> ObserveModel(Task<ModelResult> task, Preparation scope)
    {
        bool success = false;
        string outcome = "exception";
        try
        {
            var result = await task.ConfigureAwait(false);
            success = result.Success && result.Model != null;
            outcome = success ? "ready" : !result.Success ? "provider-failed" : "no-model";
            if (result.Model != null) Models.AddOrUpdate(result.Model, scope);
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception ex)
        {
            // The provider's raw message can include signed URLs or file paths.
            outcome = ex.GetType().Name;
            throw;
        }
        finally
        {
            scope.ResolveMs = Environment.TickCount64 - scope.Start;
            scope.Shared = null;
            ModLog.Info($"[Play {scope.Id}] resolveMs={scope.ResolveMs} addressMs={scope.AddressMs} originalSubMs={scope.OriginalSubtitleMs} queryMs={scope.SubtitleMs} merged={scope.Merged} success={success} outcome={outcome}");
        }
    }

    private static void Bind(MediaViewModel __instance, PlaybackItem? __result)
    {
        if (__result == null) return;
        try
        {
            Models.TryGetValue(__instance, out var timing);
            Items.AddOrUpdate(__result, new(timing, __instance.CurrentResolutionIndex == EmResolutionID.Em_ORIGIN_RES));
        }
        catch (Exception ex) { ModLog.Warn($"Playback source unavailable ({ex.GetType().Name})"); }
    }

    private static void BeginPlay(MediaViewModel? __0, out PlayRelatedInfo? __state)
    {
        __state = Retrying.Value;
        Retrying.Value = __0?.IsEncounterFatalError == true && Models.TryGetValue(__0, out var prior)
            && (prior.SmartPoolUsed || prior.Fallback) ? __0.PlayRelatedInfo : null;
    }

    private static void EndPlay(PlayRelatedInfo? __state) => Retrying.Value = __state;

    private sealed record SubtitleCall(Preparation Scope, long Start, TaskCompletionSource<SubtitleResult>? Owner);

    private static bool BeforeSubtitles(PlayRelatedInfo __1, out SubtitleCall? __state, ref Task<SubtitleResult> __result)
    {
        __state = null;
        var scope = Current.Value;
        if (scope == null || !ReferenceEquals(scope.Info, __1)) return true;
        if (!ModConfig.Current.MergeBaiduSubtitleRequests)
        {
            __state = new(scope, Environment.TickCount64, null);
            return true;
        }
        lock (scope)
        {
            if (scope.Shared != null)
            {
                scope.Merged++;
                __result = CopyAsync(scope.Shared.Task);
                return false;
            }
            scope.Shared = new(TaskCreationOptions.RunContinuationsAsynchronously);
            __state = new(scope, Environment.TickCount64, scope.Shared);
            return true;
        }
    }

    private static void AfterSubtitles(SubtitleCall? __state, ref Task<SubtitleResult> __result)
    {
        if (__state == null) return;
        var measured = ObserveSubtitles(__result, __state);
        __result = __state.Owner == null ? measured : CopyAsync(measured);
    }

    private static async Task<SubtitleResult> CopyAsync(Task<SubtitleResult> task)
    {
        var (ok, list) = await task.ConfigureAwait(false);
        return (ok, list?.Select(s => new ResolutionsInfo.ResolutionSubtitle(s.displayName, s.uri, s.downlocalpath)).ToList());
    }

    private static async Task<SubtitleResult> ObserveSubtitles(Task<SubtitleResult> task, SubtitleCall call)
    {
        var scope = call.Scope;
        bool reusable = false;
        try
        {
            var result = await task.ConfigureAwait(false);
            reusable = result.Success && result.List != null;
            call.Owner?.TrySetResult(result);
            return result;
        }
        catch (OperationCanceledException ex)
        {
            call.Owner?.TrySetCanceled(ex.CancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            call.Owner?.TrySetException(ex);
            if (call.Owner != null) _ = call.Owner.Task.Exception;
            throw;
        }
        finally
        {
            lock (scope)
            {
                scope.SubtitleMs = Math.Max(scope.SubtitleMs, Environment.TickCount64 - call.Start);
                if (!reusable && call.Owner == scope.Shared) scope.Shared = null;
            }
        }
    }
}
