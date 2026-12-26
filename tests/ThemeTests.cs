using System.Reflection;
using BaoMiHuaPlus.Helpers;
using Filmly.Contracts.Services;
using Filmly.Services;
using HarmonyLib;
using Microsoft.UI.Xaml;

internal static partial class Program
{
    // Use the client's real preference reader/writer with an isolated in-memory store.
    public class InMemoryPreferences : DispatchProxy
    {
        private readonly Dictionary<string, string?> _values = new();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var key = (string)args![0]!;
            switch (targetMethod?.Name)
            {
                case nameof(ILocalSettingsService.ReadSettingAsync):
                    return Task.FromResult(_values.GetValueOrDefault(key));
                case nameof(ILocalSettingsService.SaveSettingAsync):
                    _values[key] = (string?)args[1];
                    return Task.CompletedTask;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }

    private static bool SkipWindowUpdate(ref Task __result)
    {
        __result = Task.CompletedTask;
        return false;
    }

    private static async Task TestThemes()
    {
        var options = ThemeUiHelper.Options;
        Check(options.SequenceEqual(new[] { ("跟随系统", ElementTheme.Default), ("浅色", ElementTheme.Light),
            ("深色", ElementTheme.Dark) }), "theme choices use distinct native preferences");

        var harmony = new Harmony("local.baomihua.tests.themes");
        var apply = AccessTools.Method(typeof(ThemeSelectorService), nameof(ThemeSelectorService.SetRequestedThemeAsync));
        var skip = AccessTools.Method(typeof(Program), nameof(SkipWindowUpdate));
        harmony.Patch(apply, prefix: new HarmonyMethod(skip));
        try
        {
            var store = DispatchProxy.Create<ILocalSettingsService, InMemoryPreferences>();
            var current = new ThemeSelectorService(store);
            foreach (var (label, theme) in options.Reverse())
            {
                await current.SetThemeAsync(theme);
                var next = new ThemeSelectorService(store);
                await next.InitializeAsync();
                Check(next.Theme == theme, $"host restores theme {label}");
                current = next;
            }
        }
        finally
        {
            harmony.Unpatch(apply, skip);
        }
    }
}
