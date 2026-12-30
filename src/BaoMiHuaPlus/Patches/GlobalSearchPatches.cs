using System.Reflection;
using BaoMiHuaPlus.Helpers;
using BaoMiHuaPlus.Services;
using Filmly.Views;
using HarmonyLib;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace BaoMiHuaPlus.Patches;

internal static class GlobalSearchPatches
{
    internal static void Install(Harmony harmony) =>
        PatchGroup.Install(harmony, typeof(GlobalSearchPatches), "global_search", "全局搜索 Ctrl+K",
            group => group.Add(typeof(ShellPage).GetConstructors(BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault(), postfix: nameof(Attach)));

    private static void Attach(ShellPage __instance)
    {
        try
        {
            var key = new KeyboardAccelerator { Key = VirtualKey.K, Modifiers = VirtualKeyModifiers.Control };
            key.Invoked += async (_, args) =>
            {
                if (!__instance.IsLoaded || __instance.XamlRoot == null) return;
                args.Handled = true;
                await GlobalSearchDialog.ShowAsync(__instance);
            };
            __instance.KeyboardAccelerators.Add(key);
        }
        catch (Exception ex) { ModLog.Warn($"Search shortcut unavailable ({ex.GetType().Name})"); }
    }
}
