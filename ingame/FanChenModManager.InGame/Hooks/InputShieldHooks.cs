using System.Reflection;
using FanChenModManager.InGame.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;

namespace FanChenModManager.InGame.Hooks;

/// <summary>
/// 3-layer New Input System & EventSystem shield preventing click-through, key-through,
/// and underlying ESC menu activation while the In-Game Mod Manager modal is open.
/// </summary>
public static class InputShieldHooks
{
    private static int _lastModalClosedFrame = -100;
    private static bool _savedSendNavEvents;
    private static bool _overrodeNavEvents;

    public static void MarkModalClosedThisFrame()
    {
        _lastModalClosedFrame = Time.frameCount;
    }

    public static bool ShouldBlockGameInput()
    {
        if (ModManagerModalHost.IsModalOpenFast)
        {
            return true;
        }
        if (_lastModalClosedFrame < 0)
        {
            return false;
        }
        if (Time.frameCount <= _lastModalClosedFrame + 1)
        {
            return true;
        }
        _lastModalClosedFrame = -100;
        return false;
    }

    public static void Install(Harmony harmony)
    {
        TryPatchEventSystemUpdate(harmony);
        TryPatchButtonInputHandler(harmony);
    }

    private static void TryPatchEventSystemUpdate(Harmony harmony)
    {
        try
        {
            MethodInfo? updateMethod = typeof(EventSystem).GetMethod(
                "Update",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                Type.EmptyTypes,
                modifiers: null);

            if (updateMethod != null)
            {
                harmony.Patch(
                    updateMethod,
                    prefix: new HarmonyMethod(typeof(InputShieldHooks), nameof(OnEventSystemUpdatePrefix)),
                    postfix: new HarmonyMethod(typeof(InputShieldHooks), nameof(OnEventSystemUpdatePostfix)));
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"EventSystem.Update shield hook skipped: {ex.Message}");
        }
    }

    private static void TryPatchButtonInputHandler(Harmony harmony)
    {
        try
        {
            Type? handlerType = SafeReflection.FindType("Game.InputHandler.ButtonInputHandler", "Game");
            if (handlerType == null)
            {
                return;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            int patched = 0;

            foreach (MethodInfo method in handlerType.GetMethods(flags))
            {
                if (!string.Equals(method.Name, "InvokePerformed", StringComparison.Ordinal))
                {
                    continue;
                }

                harmony.Patch(
                    method,
                    prefix: new HarmonyMethod(typeof(InputShieldHooks), nameof(OnButtonInputInvokePerformedPrefix)));
                patched++;
            }

            if (patched > 0)
            {
                Plugin.LogSource?.LogInfo($"Installed {patched} New Input System shield hook(s) on ButtonInputHandler.InvokePerformed.");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"ButtonInputHandler shield hook skipped: {ex.Message}");
        }
    }

    private static void OnEventSystemUpdatePrefix(EventSystem __instance)
    {
        _overrodeNavEvents = false;
        if (__instance == null)
        {
            return;
        }

        if (ShouldBlockGameInput())
        {
            _savedSendNavEvents = __instance.sendNavigationEvents;
            __instance.sendNavigationEvents = false;
            _overrodeNavEvents = true;
        }
    }

    private static void OnEventSystemUpdatePostfix(EventSystem __instance)
    {
        if (_overrodeNavEvents && __instance != null)
        {
            __instance.sendNavigationEvents = _savedSendNavEvents;
            _overrodeNavEvents = false;
        }
    }

    private static bool OnButtonInputInvokePerformedPrefix()
    {
        if (ShouldBlockGameInput())
        {
            return false;
        }
        return true;
    }
}
