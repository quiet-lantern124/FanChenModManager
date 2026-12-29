using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Configuration;
using FanChenModManager.InGame.Hooks;
using FanChenModManager.InGame.Services;
using FanChenModManager.InGame.UI;
using HarmonyLib;
using UnityEngine;

namespace FanChenModManager.InGame;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class Plugin : BasePlugin
{
    public const string PluginGuid = "com.fanchen.modmanager.ingame";
    public const string PluginName = "凡尘模组盒子";
    public const string PluginVersion = "1.4.2";

    public static Plugin? Instance { get; private set; }
    public static ManualLogSource? LogSource { get; private set; }

    public static ConfigEntry<KeyboardShortcut>? ToggleHotkey { get; private set; }
    public static ConfigEntry<bool>? EnableTitleButton { get; private set; }
    public static ConfigEntry<bool>? EnableEscapeMenuEntry { get; private set; }
    public static ConfigEntry<int>? UiScalePercent { get; private set; }

    private Harmony? _harmony;

    public override void Load()
    {
        Instance = this;
        LogSource = Log;

        BindConfiguration();

        _harmony = new Harmony(PluginGuid);
        TitleAndEscapeEntryHooks.Install(_harmony);
        InputShieldHooks.Install(_harmony);

        ModManagerModalHost.EnsureInstance();
        InGameStateStore.Instance.ReloadAll();

        Log.LogInfo($"{PluginName} ({PluginGuid} v{PluginVersion}) initialized. Hotkey: {ToggleHotkey?.Value}");
    }

    public override bool Unload()
    {
        try
        {
            _harmony?.UnpatchSelf();
        }
        catch
        {
            // Safe cleanup
        }
        return base.Unload();
    }

    public void ReloadOwnConfig()
    {
        try
        {
            Config.Reload();
        }
        catch
        {
            // Ignore reload race
        }
    }

    private void BindConfiguration()
    {
        ToggleHotkey = Config.Bind(
            "General",
            "ToggleHotkey",
            new KeyboardShortcut(KeyCode.F9),
            "呼出或收起凡尘模组盒子游戏内面板的快捷键（默认 F9，与现有社区扩展零冲突）");

        EnableTitleButton = Config.Bind(
            "General",
            "EnableTitleButton",
            true,
            "是否在游戏标题主菜单自动注入水墨风「模组盒子」入口按钮");

        EnableEscapeMenuEntry = Config.Bind(
            "General",
            "EnableEscapeMenuEntry",
            true,
            "是否在游玩存档内 ESC 暂停菜单显示「模组盒子」快捷入口");

        UiScalePercent = Config.Bind(
            "General",
            "UiScalePercent",
            100,
            new ConfigDescription(
                "游戏内模组盒子界面整体缩放百分比（75 - 175）",
                new AcceptableValueRange<int>(75, 175)));
    }
}
