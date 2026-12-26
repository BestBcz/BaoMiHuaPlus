using System.Reflection;
using HarmonyLib;

namespace BaoMiHuaPlus.Services;

// Related prefixes and postfixes must be installed together. A changed host signature only
// disables its own feature, and cannot leave half a feature intercepting official calls.
internal sealed class PatchGroup(Harmony harmony, Type hooks)
{
    private readonly List<(MethodBase Target, MethodInfo Hook)> _installed = [];

    internal static bool Install(Harmony harmony, Type hooks, string id, string name, Action<PatchGroup> install)
    {
        var group = new PatchGroup(harmony, hooks);
        try
        {
            install(group);
            PatchHealthTracker.Record(id, name, true);
            return true;
        }
        catch (Exception ex)
        {
            foreach (var (target, hook) in group._installed.AsEnumerable().Reverse())
                try { harmony.Unpatch(target, hook); } catch { }
            PatchHealthTracker.Record(id, name, false, ex.Message);
            return false;
        }
    }

    internal void Add(MethodBase? target, string? prefix = null, string? postfix = null)
    {
        if (target == null) throw new MissingMethodException(prefix ?? postfix);
        HarmonyMethod? Hook(string? method)
        {
            if (method == null) return null;
            var info = AccessTools.DeclaredMethod(hooks, method) ?? throw new MissingMethodException(method);
            _installed.Add((target, info));
            return new HarmonyMethod(info);
        }
        harmony.Patch(target, prefix: Hook(prefix), postfix: Hook(postfix));
    }
}
