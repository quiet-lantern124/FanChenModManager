using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FanChenModManager.InGame.Hooks;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace FanChenModManager.InGame.Services;

public sealed class HarmonyCollisionEntry
{
    public string MethodSignature { get; set; } = "";
    public string Severity { get; set; } = "warning"; // "error" | "warning" | "info"
    public List<string> Owners { get; set; } = new(); // Prefer "Plugin Display Name (GUID)"
    public string Reason { get; set; } = "";
    public string Advice { get; set; } = "";
}

public sealed class HarmonyRuntimeAuditSummary
{
    public bool Available { get; set; }
    public int TotalPatchedMethods { get; set; }
    public int DistinctPluginOwners { get; set; }
    public int FilteredBenignCount { get; set; }
    public List<HarmonyCollisionEntry> Collisions { get; set; } = new();
}

public sealed class NativeActiveAvatarInfo
{
    public int NpcId { get; init; }
    public ulong PublishedFileId { get; init; }
    public string NativeModId { get; init; } = "";
    public string UnitId { get; init; } = "";
    public string PackageTitle { get; init; } = "";
}

/// <summary>
/// Zero-hard-dependency IL2CPP soft-reflection bridge into native WorldApart game systems:
/// 1. Game.Mod.ModRegistry + Game.Mod.ModOverlayCoordinator (live zero-restart avatar switching & UGC package toggle)
/// 2. Game.SettingsManager + Game.AinpcCustomConfig (live zero-restart AI settings hot reload)
/// 3. Game.SoundSystem.WwiseAudioService / A1.UPF.Runtime.Inputs.UPFSfxBus (runtime-harvested native UI SFX)
/// Degrades gracefully with zero exceptions in offline/unit-test environments.
/// </summary>
public static class NativeGameBridgeService
{
    private static readonly string[] GameAssemblyHints = { "Game", "Assembly-CSharp", "A1Game", "A1GUI" };
    private static readonly string[] UiButtonAssemblyHints = { "Atom.UI.Runtime", "A1GUI", "Game", "Assembly-CSharp" };
    private static readonly string[] SoundAssemblyHints = { "A1SoundSystem", "JNGame.SoundSystem", "Game", "Assembly-CSharp" };
    private static readonly string[] UpfAssemblyHints = { "A1.UPF.Runtime", "Game", "Assembly-CSharp" };
    private static readonly Regex NpcIdRegex = new(@"npc_(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DigitsOnlyRegex = new(@"^\d+$", RegexOptions.Compiled);

    private const float ClickSfxThrottleSeconds = 0.04f;

    private static uint _nativeClickActionId;
    private static uint _nativeOpenActionId;
    private static uint _nativeCloseActionId;
    private static bool _lazyAudioHarvestAttempted;
    private static float _lastClickSfxUnscaledTime = -10f;

    // Cached reflection handles for native UI SFX harvesting & playback (resolved once)
    private static bool _audioHarvestTypesProbed;
    private static Type? _atomUiButtonType;
    private static MethodInfo? _atomUiButtonGetClickActionIdMethod;
    private static Type? _baseUiType;
    private static Type? _escapeMenuPanelType;
    private static Type? _mainMenuPanelType;

    private static bool _wwiseReflectionProbed;
    private static Type? _wwiseServiceType;
    private static PropertyInfo? _wwiseCurrentProp;
    private static FieldInfo? _wwiseCurrentField;
    private static MethodInfo? _wwiseIsInitedMethod;
    private static PropertyInfo? _wwiseGlobal2DGoIdProp;
    private static FieldInfo? _wwiseGlobal2DGoIdField;
    private static MethodInfo? _wwiseDoActionMethod;

    private static bool _upfSfxReflectionProbed;
    private static MethodInfo? _upfSfxBusPlayMethod;

    private sealed class ReflectedPackage
    {
        public object Raw { get; init; } = null!;
        public string ModId { get; init; } = "";
        public ulong PublishedFileId { get; init; }
        public string Title { get; init; } = "";
        public string RootDir { get; init; } = "";
        public List<ReflectedUnit> Units { get; init; } = new();
    }

    private sealed class ReflectedUnit
    {
        public object Raw { get; init; } = null!;
        public string UnitId { get; init; } = "";
        public string RootDir { get; init; } = "";
        public int TargetNpcId { get; init; }
        public string KindName { get; init; } = "";
    }

    public static bool IsNativeModRegistryAvailable()
    {
        return TryResolveModRegistry(out _, out _);
    }

    public static int GetNativePackageCount()
    {
        try
        {
            if (!TryResolveModRegistry(out Type? regType, out object? regTarget) || regType == null)
            {
                return 0;
            }
            return ReadPackages(regType, regTarget).Count;
        }
        catch
        {
            return 0;
        }
    }

    public static bool IsSettingsManagerAvailable()
    {
        Type? settingsType = SafeReflection.FindType("Game.SettingsManager", GameAssemblyHints);
        return settingsType != null && ResolveSingletonInstance(settingsType) != null;
    }

    /// <summary>
    /// Reads currently equipped avatars from Game.Mod.ModRegistry across all registered packages.
    /// </summary>
    public static Dictionary<int, NativeActiveAvatarInfo> GetActiveAvatarsByNpcId()
    {
        var result = new Dictionary<int, NativeActiveAvatarInfo>();
        try
        {
            if (!TryResolveModRegistry(out Type? regType, out object? regTarget) || regType == null)
            {
                return result;
            }

            List<ReflectedPackage> packages = ReadPackages(regType, regTarget);
            if (packages.Count == 0)
            {
                return result;
            }

            var knownNpcIds = new HashSet<int>();
            var pkgByModId = new Dictionary<string, ReflectedPackage>(StringComparer.OrdinalIgnoreCase);
            foreach (ReflectedPackage pkg in packages)
            {
                if (!string.IsNullOrWhiteSpace(pkg.ModId))
                {
                    pkgByModId[pkg.ModId] = pkg;
                }
                foreach (ReflectedUnit unit in pkg.Units)
                {
                    if (unit.TargetNpcId > 0)
                    {
                        knownNpcIds.Add(unit.TargetNpcId);
                    }
                }
            }

            // Primary path: query ModRegistry.ActiveAvatarFor(npcId) for every known NPC
            foreach (int npcId in knownNpcIds)
            {
                if (TryQueryActiveAvatarForNpc(regType, regTarget, npcId, pkgByModId, out NativeActiveAvatarInfo? info) &&
                    info != null)
                {
                    result[npcId] = info;
                }
            }

            // Secondary path: scan IsEntryEnabled for any NPC not yet resolved by ActiveAvatarFor
            foreach (ReflectedPackage pkg in packages)
            {
                if (string.IsNullOrWhiteSpace(pkg.ModId))
                {
                    continue;
                }
                foreach (ReflectedUnit unit in pkg.Units)
                {
                    if (unit.TargetNpcId <= 0 || result.ContainsKey(unit.TargetNpcId) || string.IsNullOrWhiteSpace(unit.UnitId))
                    {
                        continue;
                    }
                    if (!IsLikelyAvatarUnit(unit))
                    {
                        continue;
                    }
                    if (IsEntryEnabledNative(regType, regTarget, pkg.ModId, unit.UnitId, unit.TargetNpcId))
                    {
                        result[unit.TargetNpcId] = new NativeActiveAvatarInfo
                        {
                            NpcId = unit.TargetNpcId,
                            PublishedFileId = pkg.PublishedFileId,
                            NativeModId = pkg.ModId,
                            UnitId = unit.UnitId,
                            PackageTitle = pkg.Title,
                        };
                    }
                }
            }
            if (result.Count == 0)
            {
                Plugin.LogSource?.LogInfo(
                    $"[NativeBridge] GetActiveAvatarsByNpcId returned 0 (packages={packages.Count}, knownNpcs={knownNpcIds.Count}).");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"NativeGameBridgeService.GetActiveAvatarsByNpcId failed: {ex.Message}");
        }

        return result;
    }

    /// <summary>
    /// Live zero-restart avatar switch via Game.Mod.ModRegistry.SetEntryEnabled(pkg.ModId, unit.UnitId, npcId, true).
    /// </summary>
    public static bool ApplyNpcAvatarSelectionLive(
        ulong publishedFileId,
        string? nativeModId,
        string slotRelPath,
        int npcId,
        out string detail)
    {
        detail = "";
        try
        {
            if (!TryResolveModRegistry(out Type? regType, out object? regTarget) || regType == null)
            {
                detail = "游戏原生 ModRegistry 当前未就绪，已写入偏好将在重启后生效";
                return false;
            }

            List<ReflectedPackage> packages = ReadPackages(regType, regTarget);
            ReflectedPackage? pkg = FindMatchingPackage(packages, publishedFileId, nativeModId);
            if (pkg == null || string.IsNullOrWhiteSpace(pkg.ModId))
            {
                detail = "未在游戏 ModRegistry 中找到对应外观包（可能尚未完成工坊加载）";
                return false;
            }

            int resolvedNpcId = npcId > 0 ? npcId : ExtractNpcIdFromText(slotRelPath);
            if (resolvedNpcId <= 0)
            {
                detail = "未能识别目标角色编号 (npcId)";
                return false;
            }

            ReflectedUnit? unit = FindBestMatchingUnit(pkg, resolvedNpcId, slotRelPath);
            if (unit == null || string.IsNullOrWhiteSpace(unit.UnitId))
            {
                detail = $"外观包「{pkg.Title}」中未找到角色 {resolvedNpcId} 的立绘单元";
                return false;
            }

            // Ensure parent package is enabled before enabling the avatar entry
            TryInvokeSetPackageEnabled(regType, regTarget, pkg.ModId, true);

            if (!TryInvokeSetEntryEnabled(regType, regTarget, pkg.ModId, unit.UnitId, resolvedNpcId, true))
            {
                detail = "调用 ModRegistry.SetEntryEnabled 失败";
                return false;
            }

            TrySavePrefsAndSync(regType, regTarget);
            detail = $"已即时换装（{pkg.Title} / {unit.UnitId}，免重启生效）";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"即时换装异常：{ex.Message}";
            Plugin.LogSource?.LogWarning($"NativeGameBridgeService.ApplyNpcAvatarSelectionLive failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Live zero-restart reset of one NPC back to vanilla default appearance.
    /// </summary>
    public static bool ClearNpcAvatarToVanillaLive(int npcId, out string detail)
    {
        detail = "";
        if (npcId <= 0)
        {
            detail = "无效的角色编号";
            return false;
        }

        try
        {
            if (!TryResolveModRegistry(out Type? regType, out object? regTarget) || regType == null)
            {
                detail = "游戏原生 ModRegistry 当前未就绪";
                return false;
            }

            List<ReflectedPackage> packages = ReadPackages(regType, regTarget);
            int cleared = 0;

            foreach (ReflectedPackage pkg in packages)
            {
                if (string.IsNullOrWhiteSpace(pkg.ModId))
                {
                    continue;
                }
                foreach (ReflectedUnit unit in pkg.Units)
                {
                    if (unit.TargetNpcId != npcId || string.IsNullOrWhiteSpace(unit.UnitId) || !IsLikelyAvatarUnit(unit))
                    {
                        continue;
                    }
                    if (IsEntryEnabledNative(regType, regTarget, pkg.ModId, unit.UnitId, npcId))
                    {
                        if (TryInvokeSetEntryEnabled(regType, regTarget, pkg.ModId, unit.UnitId, npcId, false))
                        {
                            cleared++;
                        }
                    }
                }
            }

            TrySavePrefsAndSync(regType, regTarget);
            detail = cleared > 0
                ? $"已停用该角色 {cleared} 项化身条目，即时恢复官方默认外观（免重启生效）"
                : "该角色当前已是官方默认外观";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"恢复默认外观失败：{ex.Message}";
            Plugin.LogSource?.LogWarning($"NativeGameBridgeService.ClearNpcAvatarToVanillaLive failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Batch-applies avatar winners for all characters using explicitWinners first and priorityModIds fallback,
    /// also syncing native ModRegistry mod order via SetModOrder.
    /// </summary>
    public static bool ApplyAllPriorityAvatarsLive(
        IReadOnlyList<string> priorityModIds,
        IReadOnlyDictionary<string, string> explicitWinners,
        out int appliedCount,
        out string summary)
    {
        return ApplyAllPriorityAvatarsLive(
            priorityModIds,
            explicitWinners,
            modResolver: null,
            out appliedCount,
            out summary);
    }

    public static bool ApplyAllPriorityAvatarsLive(
        IReadOnlyList<string> priorityModIds,
        IReadOnlyDictionary<string, string> explicitWinners,
        Func<string, (ulong PublishedFileId, string? NativeModId)>? modResolver,
        out int appliedCount,
        out string summary)
    {
        appliedCount = 0;
        summary = "";

        try
        {
            if (!TryResolveModRegistry(out Type? regType, out object? regTarget) || regType == null)
            {
                summary = "游戏原生 ModRegistry 未就绪，已保存偏好将在重启后生效";
                return false;
            }

            List<ReflectedPackage> packages = ReadPackages(regType, regTarget);
            if (packages.Count == 0)
            {
                summary = "游戏 ModRegistry 中暂无已注册的外观包";
                return false;
            }

            // 1. Resolve priority order into native packages
            var orderedPackages = new List<ReflectedPackage>();
            var seenModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string catalogOrNativeId in priorityModIds)
            {
                ReflectedPackage? pkg = ResolveCatalogModIdToPackage(packages, catalogOrNativeId, modResolver);
                if (pkg != null && !string.IsNullOrWhiteSpace(pkg.ModId) && seenModIds.Add(pkg.ModId))
                {
                    orderedPackages.Add(pkg);
                }
            }

            // Sync native ModOrder (priority packs first, remaining packs preserved after)
            var fullOrderNativeIds = orderedPackages.Select(p => p.ModId).ToList();
            foreach (ReflectedPackage pkg in packages)
            {
                if (!string.IsNullOrWhiteSpace(pkg.ModId) && seenModIds.Add(pkg.ModId))
                {
                    fullOrderNativeIds.Add(pkg.ModId);
                }
            }
            TryInvokeSetModOrder(regType, regTarget, fullOrderNativeIds);

            // 2. Parse explicit winners by npcId -> (slotRelPath, catalogOrNativeId)
            var explicitByNpc = new Dictionary<int, (string SlotKey, string WinnerId)>();
            foreach (var kv in explicitWinners)
            {
                int nid = ExtractNpcIdFromText(kv.Key);
                if (nid > 0)
                {
                    explicitByNpc[nid] = (kv.Key, kv.Value ?? "");
                }
            }

            // 3. Collect all NPCs covered by priority packages or explicit winners
            var allNpcIds = new HashSet<int>(explicitByNpc.Keys);
            foreach (ReflectedPackage pkg in orderedPackages)
            {
                foreach (ReflectedUnit unit in pkg.Units)
                {
                    if (unit.TargetNpcId > 0 && IsLikelyAvatarUnit(unit))
                    {
                        allNpcIds.Add(unit.TargetNpcId);
                    }
                }
            }

            int resetToVanillaCount = 0;

            // 4. Equip winning avatar per NPC
            foreach (int npcId in allNpcIds.OrderBy(x => x))
            {
                if (explicitByNpc.TryGetValue(npcId, out var explicitRule))
                {
                    if (string.IsNullOrWhiteSpace(explicitRule.WinnerId))
                    {
                        if (ClearNpcAvatarToVanillaInternal(regType, regTarget, packages, npcId) > 0)
                        {
                            resetToVanillaCount++;
                        }
                        continue;
                    }

                    ReflectedPackage? explicitPkg = ResolveCatalogModIdToPackage(packages, explicitRule.WinnerId, modResolver);
                    if (explicitPkg != null && !string.IsNullOrWhiteSpace(explicitPkg.ModId))
                    {
                        ReflectedUnit? explicitUnit = FindBestMatchingUnit(explicitPkg, npcId, explicitRule.SlotKey);
                        if (explicitUnit != null && !string.IsNullOrWhiteSpace(explicitUnit.UnitId))
                        {
                            TryInvokeSetPackageEnabled(regType, regTarget, explicitPkg.ModId, true);
                            if (TryInvokeSetEntryEnabled(regType, regTarget, explicitPkg.ModId, explicitUnit.UnitId, npcId, true))
                            {
                                appliedCount++;
                                continue;
                            }
                        }
                    }
                }

                // Fallback to highest-priority enabled package containing this npcId
                foreach (ReflectedPackage pkg in orderedPackages)
                {
                    ReflectedUnit? unit = FindBestMatchingUnit(pkg, npcId, "");
                    if (unit != null && !string.IsNullOrWhiteSpace(unit.UnitId))
                    {
                        TryInvokeSetPackageEnabled(regType, regTarget, pkg.ModId, true);
                        if (TryInvokeSetEntryEnabled(regType, regTarget, pkg.ModId, unit.UnitId, npcId, true))
                        {
                            appliedCount++;
                        }
                        break;
                    }
                }
            }

            TrySavePrefsAndSync(regType, regTarget);

            if (appliedCount == 0 && resetToVanillaCount == 0)
            {
                summary = "当前已启用的外观包中没有可应用的角色立绘";
                return true;
            }

            summary = resetToVanillaCount > 0
                ? $"已按优先级即时应用 {appliedCount} 位角色立绘，并将 {resetToVanillaCount} 位角色恢复默认（免重启生效）"
                : $"已按优先级即时应用 {appliedCount} 位角色立绘（免重启生效）";
            return true;
        }
        catch (Exception ex)
        {
            summary = $"批量应用角色立绘失败：{ex.Message}";
            Plugin.LogSource?.LogWarning($"NativeGameBridgeService.ApplyAllPriorityAvatarsLive failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Live zero-restart enable/disable of a pure native UGC package (Avatar/Cine/Asset).
    /// When disabling, calls DisableAllEntriesOf(pkg.ModId) alongside SetPackageEnabled(pkg.ModId, false).
    /// </summary>
    public static bool SetUgcPackageEnabledLive(
        ulong publishedFileId,
        string? nativeModId,
        bool enabled,
        out string detail)
    {
        detail = "";
        try
        {
            if (!TryResolveModRegistry(out Type? regType, out object? regTarget) || regType == null)
            {
                detail = "游戏原生 ModRegistry 未就绪，已加入待重启队列";
                return false;
            }

            List<ReflectedPackage> packages = ReadPackages(regType, regTarget);
            ReflectedPackage? pkg = FindMatchingPackage(packages, publishedFileId, nativeModId);
            if (pkg == null || string.IsNullOrWhiteSpace(pkg.ModId))
            {
                detail = "未在游戏 ModRegistry 中定位到该外观/影像包，已加入待重启队列";
                return false;
            }

            if (!enabled)
            {
                TryInvokeStaticOrInstance(regType, regTarget, "DisableAllEntriesOf", new object?[] { pkg.ModId }, out _);
            }

            bool setOk = TryInvokeSetPackageEnabled(regType, regTarget, pkg.ModId, enabled);
            if (!setOk)
            {
                detail = "调用 ModRegistry.SetPackageEnabled 失败，已回退至待重启队列";
                return false;
            }

            TrySavePrefsAndSync(regType, regTarget);
            detail = enabled
                ? $"已即时启用「{pkg.Title}」（免重启生效）"
                : $"已即时停用「{pkg.Title}」并撤下对应化身（免重启生效）";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"即时启停外观包异常：{ex.Message}";
            Plugin.LogSource?.LogWarning($"NativeGameBridgeService.SetUgcPackageEnabledLive failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Live zero-restart reload of WorldApart AI settings:
    /// calls Game.SettingsManager singleton Load() and Game.AinpcCustomConfig.Refresh().
    /// </summary>
    public static bool ReloadGameAiSettingsLive(out string detail)
    {
        bool settingsReloaded = false;
        bool customRefreshed = false;

        try
        {
            Type? settingsType = SafeReflection.FindType("Game.SettingsManager", GameAssemblyHints);
            if (settingsType != null)
            {
                object? settingsInst = ResolveSingletonInstance(settingsType);
                if (TryInvokeStaticOrInstance(settingsType, settingsInst, "Load", Array.Empty<object?>(), out _) ||
                    TryInvokeStaticOrInstance(settingsType, settingsInst, "Reload", Array.Empty<object?>(), out _))
                {
                    settingsReloaded = true;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"SettingsManager.Load hot reload skipped: {ex.Message}");
        }

        try
        {
            Type? customType = SafeReflection.FindType("Game.AinpcCustomConfig", GameAssemblyHints);
            if (customType != null)
            {
                object? customInst = ResolveSingletonInstance(customType);
                if (TryInvokeStaticOrInstance(customType, customInst, "Refresh", Array.Empty<object?>(), out _) ||
                    TryInvokeStaticOrInstance(customType, customInst, "Reload", Array.Empty<object?>(), out _) ||
                    TryInvokeStaticOrInstance(customType, customInst, "Load", Array.Empty<object?>(), out _))
                {
                    customRefreshed = true;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"AinpcCustomConfig.Refresh hot reload skipped: {ex.Message}");
        }

        if (settingsReloaded || customRefreshed)
        {
            detail = "已热同步至运行中的游戏（无需重启）";
            return true;
        }

        detail = "已写入游戏配置（当前未检测到游戏配置热重载入口）";
        return false;
    }

    public static int ExtractNpcIdFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }
        Match m = NpcIdRegex.Match(text);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed) && parsed > 0)
        {
            return parsed;
        }
        string trimmed = text.Trim();
        if (DigitsOnlyRegex.IsMatch(trimmed) && int.TryParse(trimmed, out int raw) && raw > 0)
        {
            return raw;
        }
        return 0;
    }

    // =========================================================================
    // Internal Reflection Helpers (IL2CPP-Safe)
    // =========================================================================

    private static bool TryResolveModRegistry(out Type? regType, out object? regTarget)
    {
        regTarget = null;
        regType = SafeReflection.FindType("Game.Mod.ModRegistry", GameAssemblyHints);
        if (regType == null)
        {
            return false;
        }
        regTarget = ResolveSingletonInstance(regType);
        if (regTarget != null)
        {
            TryEnsureModRegistryInitialized(regType, regTarget);
        }
        return true;
    }

    private static void TryEnsureModRegistryInitialized(Type regType, object regTarget)
    {
        try
        {
            bool needsInit = false;
            object? initObj = TryGetStaticOrInstanceMember(regType, regTarget, "_initialized", "IsInitialized", "Initialized");
            if (initObj is bool isInit && !isInit)
            {
                needsInit = true;
            }

            if (!needsInit)
            {
                object? pkgsObj = TryGetStaticOrInstanceMember(regType, regTarget, "_packages", "Packages");
                if (pkgsObj == null)
                {
                    needsInit = true;
                }
                else
                {
                    PropertyInfo? countProp = pkgsObj.GetType().GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
                    if (countProp != null && Convert.ToInt32(countProp.GetValue(pkgsObj)) == 0)
                    {
                        needsInit = true;
                    }
                }
            }

            if (needsInit)
            {
                TryInvokeStaticOrInstance(regType, regTarget, "EnsureInitialized", Array.Empty<object?>(), out _);
            }
        }
        catch
        {
            // Safe best-effort pre-initialization on title screen
        }
    }

    private static object? ResolveSingletonInstance(Type type)
    {
        const BindingFlags staticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        string[] candidateNames = { "Instance", "Current", "Shared", "_instance", "s_Instance", "instance" };

        for (Type? cursor = type; cursor != null && cursor != typeof(object); cursor = cursor.BaseType)
        {
            foreach (string name in candidateNames)
            {
                try
                {
                    PropertyInfo? prop = cursor.GetProperty(name, staticFlags);
                    if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0)
                    {
                        object? val = prop.GetValue(null);
                        if (val != null)
                        {
                            return val;
                        }
                    }
                    FieldInfo? field = cursor.GetField(name, staticFlags);
                    if (field != null)
                    {
                        object? val = field.GetValue(null);
                        if (val != null)
                        {
                            return val;
                        }
                    }
                }
                catch
                {
                    // Ignore getter exceptions during probing
                }
            }
        }
        return null;
    }

    private static List<ReflectedPackage> ReadPackages(Type regType, object? regTarget)
    {
        var result = new List<ReflectedPackage>();
        // Prioritize backing List<ModPackage> (_packages) over IReadOnlyList<ModPackage> (Packages)
        // because Il2CppSystem.Collections.Generic.IReadOnlyList<T> proxy lacks Count & GetEnumerator.
        object? pkgsObj = TryGetStaticOrInstanceMember(regType, regTarget, "_packages", "Packages", "AllPackages", "packages");
        if (pkgsObj == null)
        {
            TryInvokeStaticOrInstance(regType, regTarget, "GetPackages", Array.Empty<object?>(), out pkgsObj);
        }
        if (pkgsObj == null)
        {
            return result;
        }

        foreach (object? rawPkg in EnumerateAnyCollection(pkgsObj))
        {
            if (rawPkg == null)
            {
                continue;
            }

            string modId = ReadStringMember(rawPkg, "ModId", "modId", "Id", "id");
            string rootDir = ReadStringMember(rawPkg, "RootDir", "RootPath", "Directory", "FolderPath", "Path");
            string title = ReadStringMember(rawPkg, "Title", "Name", "DisplayName");
            if (string.IsNullOrWhiteSpace(title))
            {
                title = modId;
            }

            ulong pubId = ReadUlongMember(rawPkg, "PublishedFileId", "publishedFileId", "WorkshopId", "SteamWorkshopId");
            if (pubId == 0UL && !string.IsNullOrWhiteSpace(rootDir))
            {
                pubId = TryExtractWorkshopIdFromPath(rootDir);
            }

            var units = new List<ReflectedUnit>();
            object? unitsObj = SafeReflection.TryGetMemberValue(rawPkg, "_units", "Units", "units", "Entries", "entries");
            if (unitsObj != null)
            {
                foreach (object? rawUnit in EnumerateAnyCollection(unitsObj))
                {
                    if (rawUnit == null)
                    {
                        continue;
                    }
                    string unitId = ReadStringMember(rawUnit, "UnitId", "unitId", "Id", "id");
                    string uRoot = ReadStringMember(rawUnit, "RootDir", "RelPath", "RelativePath", "Path");
                    int targetNpcId = ReadIntMember(rawUnit, "TargetNpcId", "NpcId", "npcId");
                    if (targetNpcId <= 0)
                    {
                        targetNpcId = ExtractNpcIdFromText(unitId);
                    }
                    if (targetNpcId <= 0)
                    {
                        targetNpcId = ExtractNpcIdFromText(uRoot);
                    }
                    string kindName = ReadStringMember(rawUnit, "Kind", "UnitKind", "Type");
                    units.Add(new ReflectedUnit
                    {
                        Raw = rawUnit,
                        UnitId = unitId,
                        RootDir = uRoot,
                        TargetNpcId = targetNpcId,
                        KindName = kindName,
                    });
                }
            }

            result.Add(new ReflectedPackage
            {
                Raw = rawPkg,
                ModId = modId,
                PublishedFileId = pubId,
                Title = title,
                RootDir = rootDir,
                Units = units,
            });
        }

        return result;
    }

    private static bool TryQueryActiveAvatarForNpc(
        Type regType,
        object? regTarget,
        int npcId,
        Dictionary<string, ReflectedPackage> pkgByModId,
        out NativeActiveAvatarInfo? info)
    {
        info = null;
        if (!TryInvokeStaticOrInstance(regType, regTarget, "ActiveAvatarFor", new object?[] { npcId }, out object? activeObj) ||
            activeObj == null)
        {
            return false;
        }

        if (activeObj is string rawStr)
        {
            return TryParseActiveEntryString(rawStr, npcId, pkgByModId, out info);
        }

        string modId = "";
        string unitId = "";
        ulong pubIdFromObj = 0UL;
        string titleFromObj = "";

        // Handle Il2CppSystem.ValueTuple<ModPackage, ModUnit> and CLR ValueTuple<ModPackage/string, ModUnit/string>
        Type activeType = activeObj.GetType();
        const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        bool hasTupleItem1 = activeType.GetProperty("Item1", instFlags) != null || activeType.GetField("Item1", instFlags) != null;
        bool hasTupleItem2 = activeType.GetProperty("Item2", instFlags) != null || activeType.GetField("Item2", instFlags) != null;

        if (hasTupleItem1 || hasTupleItem2)
        {
            object? item1 = SafeReflection.TryGetMemberValue(activeObj, "Item1");
            object? item2 = SafeReflection.TryGetMemberValue(activeObj, "Item2");
            if (item1 == null && item2 == null)
            {
                return false;
            }

            if (item1 is string s1)
            {
                modId = s1.Trim();
            }
            else if (item1 != null)
            {
                modId = ReadStringMember(item1, "ModId", "modId", "Id", "id");
                titleFromObj = ReadStringMember(item1, "Title", "Name", "DisplayName");
                pubIdFromObj = ReadUlongMember(item1, "PublishedFileId", "publishedFileId", "WorkshopId", "SteamWorkshopId");
                if (pubIdFromObj == 0UL)
                {
                    string rDir = ReadStringMember(item1, "RootDir", "RootPath", "Directory", "FolderPath", "Path");
                    if (!string.IsNullOrWhiteSpace(rDir))
                    {
                        pubIdFromObj = TryExtractWorkshopIdFromPath(rDir);
                    }
                }
            }

            if (item2 is string s2)
            {
                unitId = s2.Trim();
            }
            else if (item2 != null)
            {
                unitId = ReadStringMember(item2, "UnitId", "unitId", "Id", "id");
            }

            if (string.IsNullOrWhiteSpace(modId))
            {
                return false;
            }
        }
        else
        {
            modId = ReadStringMember(activeObj, "ModId", "modId", "PackageId");
            unitId = ReadStringMember(activeObj, "UnitId", "unitId");
            if (string.IsNullOrWhiteSpace(modId))
            {
                object? pkgObj = SafeReflection.TryGetMemberValue(activeObj, "Package", "Pkg", "Mod");
                if (pkgObj != null)
                {
                    modId = ReadStringMember(pkgObj, "ModId", "modId", "Id");
                    titleFromObj = ReadStringMember(pkgObj, "Title", "Name", "DisplayName");
                    pubIdFromObj = ReadUlongMember(pkgObj, "PublishedFileId", "publishedFileId", "WorkshopId", "SteamWorkshopId");
                }
            }
            if (string.IsNullOrWhiteSpace(unitId))
            {
                object? unitObj = SafeReflection.TryGetMemberValue(activeObj, "Unit", "Entry");
                if (unitObj != null)
                {
                    unitId = ReadStringMember(unitObj, "UnitId", "unitId", "Id");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(modId) && string.IsNullOrWhiteSpace(unitId))
        {
            return TryParseActiveEntryString(activeObj.ToString() ?? "", npcId, pkgByModId, out info);
        }

        pkgByModId.TryGetValue(modId, out ReflectedPackage? matchedPkg);
        info = new NativeActiveAvatarInfo
        {
            NpcId = npcId,
            PublishedFileId = matchedPkg?.PublishedFileId ?? pubIdFromObj,
            NativeModId = modId,
            UnitId = unitId,
            PackageTitle = !string.IsNullOrWhiteSpace(matchedPkg?.Title)
                ? matchedPkg!.Title
                : (!string.IsNullOrWhiteSpace(titleFromObj) ? titleFromObj : modId),
        };
        return true;
    }

    private static bool TryParseActiveEntryString(
        string raw,
        int npcId,
        Dictionary<string, ReflectedPackage> pkgByModId,
        out NativeActiveAvatarInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        int colon = raw.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }
        string modId = raw.Substring(0, colon).Trim();
        string rest = raw.Substring(colon + 1).Trim();
        int hash = rest.IndexOf('#');
        string unitId = hash >= 0 ? rest.Substring(0, hash).Trim() : rest;
        if (string.IsNullOrWhiteSpace(modId))
        {
            return false;
        }
        pkgByModId.TryGetValue(modId, out ReflectedPackage? matchedPkg);
        info = new NativeActiveAvatarInfo
        {
            NpcId = npcId,
            PublishedFileId = matchedPkg?.PublishedFileId ?? 0UL,
            NativeModId = modId,
            UnitId = unitId,
            PackageTitle = matchedPkg?.Title ?? modId,
        };
        return true;
    }

    private static bool IsEntryEnabledNative(Type regType, object? regTarget, string modId, string unitId, int npcId)
    {
        if (TryInvokeStaticOrInstance(regType, regTarget, "IsEntryEnabled", new object?[] { modId, unitId, npcId }, out object? r3) &&
            r3 is bool b3)
        {
            return b3;
        }
        if (TryInvokeStaticOrInstance(regType, regTarget, "IsEntryEnabled", new object?[] { modId, unitId }, out object? r2) &&
            r2 is bool b2)
        {
            return b2;
        }
        string combined = $"{modId}:{unitId}#{npcId}";
        if (TryInvokeStaticOrInstance(regType, regTarget, "IsEntryEnabled", new object?[] { combined }, out object? r1) &&
            r1 is bool b1)
        {
            return b1;
        }
        return false;
    }

    private static bool TryInvokeSetEntryEnabled(Type regType, object? regTarget, string modId, string unitId, int npcId, bool enabled)
    {
        if (TryInvokeStaticOrInstance(regType, regTarget, "SetEntryEnabled", new object?[] { modId, unitId, npcId, enabled }, out _))
        {
            return true;
        }
        if (TryInvokeStaticOrInstance(regType, regTarget, "SetEntryEnabled", new object?[] { modId, unitId, enabled }, out _))
        {
            return true;
        }
        string combined = $"{modId}:{unitId}#{npcId}";
        if (TryInvokeStaticOrInstance(regType, regTarget, "SetEntryEnabled", new object?[] { combined, enabled }, out _))
        {
            return true;
        }
        return false;
    }

    private static bool TryInvokeSetPackageEnabled(Type regType, object? regTarget, string modId, bool enabled)
    {
        return TryInvokeStaticOrInstance(regType, regTarget, "SetPackageEnabled", new object?[] { modId, enabled }, out _);
    }

    private static void TryInvokeSetModOrder(Type regType, object? regTarget, List<string> orderedNativeModIds)
    {
        if (orderedNativeModIds.Count == 0)
        {
            return;
        }

        const BindingFlags flags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        foreach (MethodInfo m in regType.GetMethods(flags))
        {
            if (!string.Equals(m.Name, "SetModOrder", StringComparison.Ordinal))
            {
                continue;
            }
            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length != 1)
            {
                continue;
            }
            object? invokeTarget = m.IsStatic ? null : regTarget;
            if (!m.IsStatic && invokeTarget == null)
            {
                continue;
            }

            object? arg = ConvertStringListToParameterType(orderedNativeModIds, ps[0].ParameterType);
            if (arg == null)
            {
                continue;
            }
            try
            {
                m.Invoke(invokeTarget, new[] { arg });
                return;
            }
            catch
            {
                // Try next overload
            }
        }
    }

    private static object? ConvertStringListToParameterType(List<string> items, Type targetType)
    {
        if (targetType.IsAssignableFrom(typeof(List<string>)))
        {
            return new List<string>(items);
        }
        if (targetType.IsAssignableFrom(typeof(string[])))
        {
            return items.ToArray();
        }

        // Explicit IL2CPP generic interface/list conversions:
        // In Il2Cppmscorlib, IEnumerable<string> is an Il2CppObjectBase proxy (IsInterface == false),
        // so Il2CppSystem.Collections.Generic.List<string>.Cast<T>() is required!
        try
        {
            if (targetType == typeof(Il2CppSystem.Collections.Generic.IEnumerable<string>) ||
                targetType == typeof(Il2CppSystem.Collections.Generic.List<string>) ||
                targetType == typeof(Il2CppSystem.Collections.Generic.IReadOnlyList<string>) ||
                targetType == typeof(Il2CppSystem.Collections.Generic.IList<string>) ||
                typeof(Il2CppObjectBase).IsAssignableFrom(targetType))
            {
                var ilList = new Il2CppSystem.Collections.Generic.List<string>();
                foreach (string s in items)
                {
                    ilList.Add(s);
                }

                if (targetType == typeof(Il2CppSystem.Collections.Generic.List<string>) || targetType.IsInstanceOfType(ilList))
                {
                    return ilList;
                }
                if (targetType == typeof(Il2CppSystem.Collections.Generic.IEnumerable<string>))
                {
                    return ilList.Cast<Il2CppSystem.Collections.Generic.IEnumerable<string>>();
                }
                if (targetType == typeof(Il2CppSystem.Collections.Generic.IReadOnlyList<string>))
                {
                    return ilList.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<string>>();
                }
                if (targetType == typeof(Il2CppSystem.Collections.Generic.IList<string>))
                {
                    return ilList.Cast<Il2CppSystem.Collections.Generic.IList<string>>();
                }

                // Generic Cast<targetType>() fallback for any other Il2CppObjectBase interface proxy
                MethodInfo? castDef = typeof(Il2CppObjectBase)
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "Cast" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                if (castDef != null)
                {
                    MethodInfo closedCast = castDef.MakeGenericMethod(targetType);
                    object? casted = closedCast.Invoke(ilList, null);
                    if (casted != null)
                    {
                        return casted;
                    }
                }
            }
        }
        catch
        {
            // Ignore in offline / non-IL2CPP unit test runtime
        }

        // Generic CLR collection fallback
        try
        {
            if (!targetType.IsInterface && !targetType.IsAbstract)
            {
                object? inst = Activator.CreateInstance(targetType);
                if (inst != null)
                {
                    MethodInfo? addMethod = targetType.GetMethod("Add", new[] { typeof(string) });
                    if (addMethod != null)
                    {
                        foreach (string s in items)
                        {
                            addMethod.Invoke(inst, new object[] { s });
                        }
                        return inst;
                    }
                }
            }
        }
        catch
        {
            // Ignore conversion fallback failure
        }

        return null;
    }

    private static void TrySavePrefsAndSync(Type regType, object? regTarget)
    {
        try
        {
            TryInvokeStaticOrInstance(regType, regTarget, "SavePrefs", Array.Empty<object?>(), out _);
        }
        catch
        {
            // Best-effort
        }

        try
        {
            Type? coordType = SafeReflection.FindType("Game.Mod.ModOverlayCoordinator", GameAssemblyHints);
            if (coordType != null)
            {
                object? coordInst = ResolveSingletonInstance(coordType);
                TryInvokeStaticOrInstance(coordType, coordInst, "Sync", Array.Empty<object?>(), out _);
            }
        }
        catch
        {
            // Best-effort
        }
    }

    private static int ClearNpcAvatarToVanillaInternal(
        Type regType,
        object? regTarget,
        List<ReflectedPackage> packages,
        int npcId)
    {
        int cleared = 0;
        foreach (ReflectedPackage pkg in packages)
        {
            if (string.IsNullOrWhiteSpace(pkg.ModId))
            {
                continue;
            }
            foreach (ReflectedUnit unit in pkg.Units)
            {
                if (unit.TargetNpcId != npcId || string.IsNullOrWhiteSpace(unit.UnitId) || !IsLikelyAvatarUnit(unit))
                {
                    continue;
                }
                if (IsEntryEnabledNative(regType, regTarget, pkg.ModId, unit.UnitId, npcId))
                {
                    if (TryInvokeSetEntryEnabled(regType, regTarget, pkg.ModId, unit.UnitId, npcId, false))
                    {
                        cleared++;
                    }
                }
            }
        }
        return cleared;
    }

    private static ReflectedPackage? ResolveCatalogModIdToPackage(
        List<ReflectedPackage> packages,
        string catalogOrNativeId,
        Func<string, (ulong PublishedFileId, string? NativeModId)>? modResolver)
    {
        if (string.IsNullOrWhiteSpace(catalogOrNativeId))
        {
            return null;
        }

        ulong wid = 0UL;
        string? nativeModId = null;
        if (modResolver != null)
        {
            (wid, nativeModId) = modResolver(catalogOrNativeId);
        }

        if (wid == 0UL && catalogOrNativeId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            ulong.TryParse(catalogOrNativeId.Substring("workshop:".Length).Trim(), out wid);
        }
        else if (wid == 0UL && ulong.TryParse(catalogOrNativeId.Trim(), out ulong rawWid))
        {
            wid = rawWid;
        }

        return FindMatchingPackage(packages, wid, nativeModId ?? catalogOrNativeId);
    }

    private static ReflectedPackage? FindMatchingPackage(
        List<ReflectedPackage> packages,
        ulong publishedFileId,
        string? nativeModId)
    {
        if (!string.IsNullOrWhiteSpace(nativeModId))
        {
            ReflectedPackage? byModId = packages.FirstOrDefault(p =>
                string.Equals(p.ModId, nativeModId, StringComparison.OrdinalIgnoreCase));
            if (byModId != null)
            {
                return byModId;
            }
        }

        if (publishedFileId > 0UL)
        {
            ReflectedPackage? byPub = packages.FirstOrDefault(p => p.PublishedFileId == publishedFileId);
            if (byPub != null)
            {
                return byPub;
            }

            string idText = publishedFileId.ToString();
            ReflectedPackage? byDir = packages.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.RootDir) &&
                string.Equals(
                    Path.GetFileName(p.RootDir.TrimEnd('\\', '/')),
                    idText,
                    StringComparison.OrdinalIgnoreCase));
            if (byDir != null)
            {
                return byDir;
            }
        }

        return null;
    }

    private static ReflectedUnit? FindBestMatchingUnit(ReflectedPackage pkg, int npcId, string slotRelPath)
    {
        List<ReflectedUnit> candidates = pkg.Units
            .Where(u => u.TargetNpcId == npcId && !string.IsNullOrWhiteSpace(u.UnitId) && IsLikelyAvatarUnit(u))
            .ToList();

        if (candidates.Count == 0)
        {
            candidates = pkg.Units
                .Where(u => u.TargetNpcId == npcId && !string.IsNullOrWhiteSpace(u.UnitId))
                .ToList();
        }

        if (candidates.Count == 0)
        {
            return null;
        }
        if (candidates.Count == 1 || string.IsNullOrWhiteSpace(slotRelPath))
        {
            return candidates[0];
        }

        string normDot = slotRelPath.Replace('\\', '/').Trim('/').Replace('/', '.');
        string normSlash = slotRelPath.Replace('\\', '/').Trim('/');

        ReflectedUnit? exact = candidates.FirstOrDefault(u =>
            string.Equals(u.UnitId, normDot, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(u.RootDir.Replace('\\', '/').Trim('/'), normSlash, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        ReflectedUnit? partial = candidates.FirstOrDefault(u =>
            u.UnitId.EndsWith(normDot, StringComparison.OrdinalIgnoreCase) ||
            normDot.EndsWith(u.UnitId, StringComparison.OrdinalIgnoreCase) ||
            u.RootDir.Replace('\\', '/').Contains(normSlash, StringComparison.OrdinalIgnoreCase));
        return partial ?? candidates[0];
    }

    private static bool IsLikelyAvatarUnit(ReflectedUnit unit)
    {
        if (string.IsNullOrWhiteSpace(unit.KindName))
        {
            return unit.TargetNpcId > 0;
        }
        // Game.Mod.ModUnitType: Unknown = 0, NpcAvatar = 1, TablePatch = 2, AssetOverride = 3, CineVideo = 4
        return unit.KindName.Contains("Avatar", StringComparison.OrdinalIgnoreCase) ||
               unit.KindName.Equals("1", StringComparison.Ordinal);
    }

    private static ulong TryExtractWorkshopIdFromPath(string path)
    {
        try
        {
            string leaf = Path.GetFileName(path.TrimEnd('\\', '/'));
            if (ulong.TryParse(leaf, out ulong parsed) && parsed >= 100000UL)
            {
                return parsed;
            }
        }
        catch
        {
            // Ignore
        }
        return 0UL;
    }

    private static object? TryGetStaticOrInstanceMember(Type type, object? instance, params string[] names)
    {
        const BindingFlags staticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        const BindingFlags instFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

        foreach (string name in names)
        {
            try
            {
                PropertyInfo? sp = type.GetProperty(name, staticFlags);
                if (sp != null && sp.CanRead && sp.GetIndexParameters().Length == 0)
                {
                    object? v = sp.GetValue(null);
                    if (v != null) return v;
                }
                FieldInfo? sf = type.GetField(name, staticFlags);
                if (sf != null)
                {
                    object? v = sf.GetValue(null);
                    if (v != null) return v;
                }

                if (instance != null)
                {
                    PropertyInfo? ip = type.GetProperty(name, instFlags);
                    if (ip != null && ip.CanRead && ip.GetIndexParameters().Length == 0)
                    {
                        object? v = ip.GetValue(instance);
                        if (v != null) return v;
                    }
                    FieldInfo? fi = type.GetField(name, instFlags);
                    if (fi != null)
                    {
                        object? v = fi.GetValue(instance);
                        if (v != null) return v;
                    }
                }
            }
            catch
            {
                // Try next candidate
            }
        }
        return null;
    }

    private static bool TryInvokeStaticOrInstance(
        Type type,
        object? instance,
        string methodName,
        object?[] args,
        out object? result)
    {
        result = null;
        const BindingFlags flags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

        foreach (MethodInfo m in type.GetMethods(flags))
        {
            if (!string.Equals(m.Name, methodName, StringComparison.Ordinal))
            {
                continue;
            }
            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length != args.Length)
            {
                continue;
            }
            object? target = m.IsStatic ? null : instance;
            if (!m.IsStatic && target == null)
            {
                continue;
            }

            object?[] coerced = new object?[args.Length];
            bool match = true;
            for (int i = 0; i < ps.Length; i++)
            {
                if (!TryCoerceArg(args[i], ps[i].ParameterType, out coerced[i]))
                {
                    match = false;
                    break;
                }
            }
            if (!match)
            {
                continue;
            }

            try
            {
                result = m.Invoke(target, coerced);
                return true;
            }
            catch
            {
                // Try next overload
            }
        }

        return false;
    }

    private static bool TryCoerceArg(object? value, Type paramType, out object? converted)
    {
        converted = value;
        if (value == null)
        {
            return !paramType.IsValueType || Nullable.GetUnderlyingType(paramType) != null;
        }
        if (paramType.IsInstanceOfType(value))
        {
            return true;
        }
        try
        {
            Type underlying = Nullable.GetUnderlyingType(paramType) ?? paramType;
            if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(ulong) || underlying == typeof(uint))
            {
                converted = Convert.ChangeType(value, underlying);
                return true;
            }
            if (underlying == typeof(bool) && value is bool)
            {
                converted = value;
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    private static IEnumerable<object?> EnumerateAnyCollection(object? collection)
    {
        if (collection == null)
        {
            yield break;
        }

        if (collection is IEnumerable clrEnum and not string)
        {
            foreach (object? item in clrEnum)
            {
                yield return item;
            }
            yield break;
        }

        // IL2CPP List<T> / IReadOnlyList<T> / Array: Count + get_Item(int)
        Type t = collection.GetType();
        PropertyInfo? countProp = t.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance)
                                  ?? t.GetProperty("Length", BindingFlags.Public | BindingFlags.Instance);
        MethodInfo? getItem = t.GetMethod("get_Item", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
        if (countProp != null && getItem != null)
        {
            int count = 0;
            try
            {
                count = Convert.ToInt32(countProp.GetValue(collection));
            }
            catch
            {
                yield break;
            }

            for (int i = 0; i < count; i++)
            {
                object? item = null;
                try
                {
                    item = getItem.Invoke(collection, new object[] { i });
                }
                catch
                {
                    continue;
                }
                yield return item;
            }
            yield break;
        }

        // Fallback: reflected GetEnumerator() -> MoveNext() / Current
        MethodInfo? getEnum = t.GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (getEnum == null)
        {
            yield break;
        }
        object? enumerator = null;
        try
        {
            enumerator = getEnum.Invoke(collection, null);
        }
        catch
        {
            yield break;
        }
        if (enumerator == null)
        {
            yield break;
        }

        Type enumType = enumerator.GetType();
        MethodInfo? moveNext = enumType.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        PropertyInfo? currentProp = enumType.GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
        if (moveNext == null || currentProp == null)
        {
            yield break;
        }

        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = moveNext.Invoke(enumerator, null) is bool b && b;
            }
            catch
            {
                yield break;
            }
            if (!hasNext)
            {
                yield break;
            }
            object? cur = null;
            try
            {
                cur = currentProp.GetValue(enumerator);
            }
            catch
            {
                continue;
            }
            yield return cur;
        }
    }

    private static string ReadStringMember(object target, params string[] names)
    {
        object? v = SafeReflection.TryGetMemberValue(target, names);
        return v?.ToString()?.Trim() ?? "";
    }

    private static int ReadIntMember(object target, params string[] names)
    {
        object? v = SafeReflection.TryGetMemberValue(target, names);
        if (v == null) return 0;
        try
        {
            return Convert.ToInt32(v);
        }
        catch
        {
            return int.TryParse(v.ToString(), out int parsed) ? parsed : 0;
        }
    }

    private static ulong ReadUlongMember(object target, params string[] names)
    {
        object? v = SafeReflection.TryGetMemberValue(target, names);
        if (v == null) return 0UL;
        try
        {
            return Convert.ToUInt64(v);
        }
        catch
        {
            return ulong.TryParse(v.ToString(), out ulong parsed) ? parsed : 0UL;
        }
    }

    // =========================================================================
    // Native Wwise UI SFX Runtime Harvesting & Zero-Crash Playback
    // =========================================================================

    /// <summary>
    /// Dynamically harvests Wwise UI SFX action IDs at runtime from native MainMenuPanel / EscapeMenuPanel
    /// (zero hardcoded magic IDs):
    /// - Atom.UI.Runtime.Components.UIButton.GetClickActionId() -> ClickId
    /// - Game.BaseUI.AudioConfig.Items (OnShow=0 / OnHide=1) -> OpenId / CloseId
    /// </summary>
    public static void HarvestNativeUiAudioFromPanel(GameObject? panelRoot)
    {
        try
        {
            if (panelRoot == null || panelRoot.WasCollected)
            {
                return;
            }

            if (_nativeClickActionId > 0 && _nativeOpenActionId > 0 && _nativeCloseActionId > 0)
            {
                return;
            }

            EnsureAudioHarvestTypesProbed();

            uint prevClick = _nativeClickActionId;
            uint prevOpen = _nativeOpenActionId;
            uint prevClose = _nativeCloseActionId;

            if (_nativeClickActionId == 0 && _atomUiButtonType != null)
            {
                List<object> uiButtons = SafeReflection.GetIl2CppComponentsInChildren(
                    panelRoot,
                    _atomUiButtonType,
                    includeInactive: true);

                foreach (object btn in uiButtons)
                {
                    uint candidate = TryReadUiButtonClickActionId(btn);
                    if (candidate > 0)
                    {
                        _nativeClickActionId = candidate;
                        break;
                    }
                }
            }

            if (_nativeOpenActionId == 0 || _nativeCloseActionId == 0)
            {
                HarvestBaseUiAudioConfig(panelRoot);
            }

            if (_nativeClickActionId != prevClick ||
                _nativeOpenActionId != prevOpen ||
                _nativeCloseActionId != prevClose)
            {
                Plugin.LogSource?.LogInfo(
                    $"[FanChenModManager] Harvested native Wwise UI SFX: click={_nativeClickActionId}, open={_nativeOpenActionId}, close={_nativeCloseActionId}");
            }
        }
        catch
        {
            // Silent degradation if game UI structure changes or runs in offline tests
        }
    }

    public static (uint ClickId, uint OpenId, uint CloseId) GetHarvestedNativeUiSfxIds()
    {
        return (_nativeClickActionId, _nativeOpenActionId, _nativeCloseActionId);
    }

    /// <summary>
    /// Plays the harvested native Wwise button click SFX with a 0.04s unscaled throttle
    /// to prevent rapid double-fire distortion. Safe no-op when uninitialized or ID == 0.
    /// </summary>
    public static void PlayNativeUiClickSfx()
    {
        try
        {
            if (_nativeClickActionId == 0)
            {
                TryLazyHarvestNativeUiAudioOnce();
            }
            if (_nativeClickActionId == 0)
            {
                return;
            }

            float now = GetSafeUnscaledTime();
            if (now - _lastClickSfxUnscaledTime < ClickSfxThrottleSeconds)
            {
                return;
            }
            _lastClickSfxUnscaledTime = now;

            PlayWwiseActionId(_nativeClickActionId);
        }
        catch
        {
            // Silent fallback
        }
    }

    /// <summary>
    /// Plays the harvested native Wwise panel OnShow SFX. Safe no-op when uninitialized or ID == 0.
    /// </summary>
    public static void PlayNativeUiOpenSfx()
    {
        try
        {
            if (_nativeOpenActionId == 0)
            {
                TryLazyHarvestNativeUiAudioOnce();
            }
            if (_nativeOpenActionId == 0)
            {
                return;
            }
            PlayWwiseActionId(_nativeOpenActionId);
        }
        catch
        {
            // Silent fallback
        }
    }

    /// <summary>
    /// Plays the harvested native Wwise panel OnHide SFX. Safe no-op when uninitialized or ID == 0.
    /// </summary>
    public static void PlayNativeUiCloseSfx()
    {
        try
        {
            if (_nativeCloseActionId == 0)
            {
                TryLazyHarvestNativeUiAudioOnce();
            }
            if (_nativeCloseActionId == 0)
            {
                return;
            }
            PlayWwiseActionId(_nativeCloseActionId);
        }
        catch
        {
            // Silent fallback
        }
    }

    private static void EnsureAudioHarvestTypesProbed()
    {
        if (_audioHarvestTypesProbed)
        {
            return;
        }
        _audioHarvestTypesProbed = true;

        _atomUiButtonType = SafeReflection.FindType("Atom.UI.Runtime.Components.UIButton", UiButtonAssemblyHints);
        if (_atomUiButtonType != null)
        {
            const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _atomUiButtonGetClickActionIdMethod = _atomUiButtonType.GetMethod(
                "GetClickActionId",
                instFlags,
                binder: null,
                Type.EmptyTypes,
                modifiers: null);
        }

        _baseUiType = SafeReflection.FindType("Game.BaseUI", GameAssemblyHints);
        _escapeMenuPanelType = SafeReflection.FindType("Game.EscapeMenuPanel", GameAssemblyHints);
        _mainMenuPanelType = SafeReflection.FindType("Game.MainMenuPanel", GameAssemblyHints);
    }

    private static uint TryReadUiButtonClickActionId(object uiButton)
    {
        try
        {
            if (_atomUiButtonGetClickActionIdMethod != null)
            {
                object? raw = _atomUiButtonGetClickActionIdMethod.Invoke(uiButton, null);
                if (TryExtractPositiveUint(raw, out uint id))
                {
                    return id;
                }
            }
            else
            {
                object? raw = SafeReflection.TryInvokeMethod(uiButton, "GetClickActionId");
                if (TryExtractPositiveUint(raw, out uint id))
                {
                    return id;
                }
            }
        }
        catch
        {
            // Ignore button without audio config
        }
        return 0u;
    }

    private static void HarvestBaseUiAudioConfig(GameObject panelRoot)
    {
        object? baseUiComp = null;
        if (_baseUiType != null)
        {
            baseUiComp = SafeReflection.GetIl2CppComponent(panelRoot, _baseUiType);
        }
        if (baseUiComp == null && _escapeMenuPanelType != null)
        {
            baseUiComp = SafeReflection.GetIl2CppComponent(panelRoot, _escapeMenuPanelType);
        }
        if (baseUiComp == null && _mainMenuPanelType != null)
        {
            baseUiComp = SafeReflection.GetIl2CppComponent(panelRoot, _mainMenuPanelType);
        }
        if (baseUiComp == null && _baseUiType != null)
        {
            List<object> nested = SafeReflection.GetIl2CppComponentsInChildren(panelRoot, _baseUiType, includeInactive: true);
            if (nested.Count > 0)
            {
                baseUiComp = nested[0];
            }
        }

        if (baseUiComp == null)
        {
            return;
        }

        object? audioConfig = SafeReflection.TryGetMemberValue(
            baseUiComp,
            "_audioConfig",
            "AudioConfig",
            "audioConfig",
            "m_AudioConfig");
        if (audioConfig == null)
        {
            return;
        }

        // Prioritize backing IL2CPP List fields over IReadOnlyList property proxies
        object? itemsObj = SafeReflection.TryGetMemberValue(
            audioConfig,
            "_items",
            "items",
            "m_Items",
            "Items",
            "_audioItems",
            "AudioItems");
        if (itemsObj == null)
        {
            return;
        }

        foreach (object? entry in EnumerateAnyCollection(itemsObj))
        {
            if (entry == null)
            {
                continue;
            }

            object? eventTypeObj = SafeReflection.TryGetMemberValue(
                entry,
                "EventType",
                "eventType",
                "_eventType",
                "m_EventType");
            if (eventTypeObj == null)
            {
                continue;
            }

            int eventCode;
            try
            {
                eventCode = Convert.ToInt32(eventTypeObj);
            }
            catch
            {
                continue;
            }

            if (eventCode != 0 && eventCode != 1)
            {
                continue;
            }

            object? actionIdObj = SafeReflection.TryGetMemberValue(
                entry,
                "WwiseActionIdValue",
                "wwiseActionIdValue",
                "_wwiseActionIdValue",
                "ActionIdValue",
                "ActionId",
                "actionId",
                "WwiseActionId",
                "wwiseActionId");

            if (!TryExtractPositiveUint(actionIdObj, out uint actionId))
            {
                continue;
            }

            if (eventCode == 0 && _nativeOpenActionId == 0)
            {
                _nativeOpenActionId = actionId;
            }
            else if (eventCode == 1 && _nativeCloseActionId == 0)
            {
                _nativeCloseActionId = actionId;
            }

            if (_nativeOpenActionId > 0 && _nativeCloseActionId > 0)
            {
                break;
            }
        }
    }

    private static bool TryExtractPositiveUint(object? raw, out uint value)
    {
        value = 0u;
        if (raw == null)
        {
            return false;
        }

        try
        {
            if (raw is uint u)
            {
                value = u;
                return u > 0u;
            }
            if (raw is int i && i > 0)
            {
                value = (uint)i;
                return true;
            }
            if (raw is ulong ul && ul > 0UL && ul <= uint.MaxValue)
            {
                value = (uint)ul;
                return true;
            }
            if (raw is long l && l > 0L && l <= uint.MaxValue)
            {
                value = (uint)l;
                return true;
            }

            // Handle lightweight wrapper objects/structs exposing Value / Id / RawValue
            object? inner = SafeReflection.TryGetMemberValue(raw, "Value", "value", "Id", "id", "RawValue", "ActionId");
            if (inner != null && !ReferenceEquals(inner, raw))
            {
                return TryExtractPositiveUint(inner, out value);
            }

            if (uint.TryParse(raw.ToString(), out uint parsed) && parsed > 0u)
            {
                value = parsed;
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static void TryLazyHarvestNativeUiAudioOnce()
    {
        if (_lazyAudioHarvestAttempted)
        {
            return;
        }
        _lazyAudioHarvestAttempted = true;

        try
        {
            string[] candidatePanelNames =
            {
                "EscapeMenuPanel",
                "EscapeMenuPanel(Clone)",
                "MainMenuPanel",
                "MainMenuPanel(Clone)",
            };

            foreach (string panelName in candidatePanelNames)
            {
                GameObject? go = GameObject.Find(panelName);
                if (go != null && !go.WasCollected)
                {
                    HarvestNativeUiAudioFromPanel(go);
                    if (_nativeClickActionId > 0 && _nativeOpenActionId > 0 && _nativeCloseActionId > 0)
                    {
                        return;
                    }
                }
            }
        }
        catch
        {
            // Safe fallback outside Unity runtime
        }
    }

    private static void PlayWwiseActionId(uint actionId)
    {
        if (actionId == 0u)
        {
            return;
        }

        if (TryPlayViaWwiseAudioService(actionId))
        {
            return;
        }

        TryPlayViaUpfSfxBus(actionId);
    }

    private static bool TryPlayViaWwiseAudioService(uint actionId)
    {
        try
        {
            EnsureWwiseReflectionProbed();
            if (_wwiseServiceType == null || _wwiseDoActionMethod == null)
            {
                return false;
            }

            object? serviceInst = null;
            if (_wwiseCurrentProp != null)
            {
                serviceInst = _wwiseCurrentProp.GetValue(null);
            }
            else if (_wwiseCurrentField != null)
            {
                serviceInst = _wwiseCurrentField.GetValue(null);
            }
            else
            {
                serviceInst = ResolveSingletonInstance(_wwiseServiceType);
            }

            if (serviceInst == null)
            {
                return false;
            }

            if (_wwiseIsInitedMethod != null)
            {
                object? initObj = _wwiseIsInitedMethod.Invoke(serviceInst, null);
                if (initObj is bool isInited && !isInited)
                {
                    return false;
                }
            }

            ulong goId = 0UL;
            if (_wwiseGlobal2DGoIdProp != null)
            {
                object? goVal = _wwiseGlobal2DGoIdProp.GetValue(serviceInst);
                if (goVal != null)
                {
                    goId = Convert.ToUInt64(goVal);
                }
            }
            else if (_wwiseGlobal2DGoIdField != null)
            {
                object? goVal = _wwiseGlobal2DGoIdField.GetValue(serviceInst);
                if (goVal != null)
                {
                    goId = Convert.ToUInt64(goVal);
                }
            }

            // Pure primitive (ulong, uint) invocation: zero IL2CPP struct boxing!
            _wwiseDoActionMethod.Invoke(serviceInst, new object[] { goId, actionId });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureWwiseReflectionProbed()
    {
        if (_wwiseReflectionProbed)
        {
            return;
        }
        _wwiseReflectionProbed = true;

        _wwiseServiceType = SafeReflection.FindType("Game.SoundSystem.WwiseAudioService", SoundAssemblyHints);
        if (_wwiseServiceType == null)
        {
            return;
        }

        const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        _wwiseCurrentProp = _wwiseServiceType.GetProperty("Current", staticFlags)
                            ?? _wwiseServiceType.GetProperty("Instance", staticFlags);
        if (_wwiseCurrentProp == null)
        {
            _wwiseCurrentField = _wwiseServiceType.GetField("Current", staticFlags)
                                 ?? _wwiseServiceType.GetField("Instance", staticFlags);
        }

        _wwiseIsInitedMethod = _wwiseServiceType.GetMethod("IsInited", instFlags, null, Type.EmptyTypes, null);

        _wwiseGlobal2DGoIdProp = _wwiseServiceType.GetProperty("Global2DWwiseGoId", instFlags);
        if (_wwiseGlobal2DGoIdProp == null)
        {
            _wwiseGlobal2DGoIdField = _wwiseServiceType.GetField("Global2DWwiseGoId", instFlags)
                                      ?? _wwiseServiceType.GetField("_global2DWwiseGoId", instFlags);
        }

        // Strictly select DoWwiseAction(ulong, uint) overload to avoid struct-boxing overloads
        _wwiseDoActionMethod = _wwiseServiceType.GetMethod(
            "DoWwiseAction",
            instFlags,
            binder: null,
            new[] { typeof(ulong), typeof(uint) },
            modifiers: null);
    }

    private static void TryPlayViaUpfSfxBus(uint actionId)
    {
        try
        {
            if (!_upfSfxReflectionProbed)
            {
                _upfSfxReflectionProbed = true;
                Type? busType = SafeReflection.FindType("A1.UPF.Runtime.Inputs.UPFSfxBus", UpfAssemblyHints);
                if (busType != null)
                {
                    _upfSfxBusPlayMethod = busType.GetMethod(
                        "Play",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                        binder: null,
                        new[] { typeof(int) },
                        modifiers: null);
                }
            }

            if (_upfSfxBusPlayMethod != null)
            {
                _upfSfxBusPlayMethod.Invoke(null, new object[] { unchecked((int)actionId) });
            }
        }
        catch
        {
            // Silent fallback
        }
    }

    private static float GetSafeUnscaledTime()
    {
        try
        {
            return Time.unscaledTime;
        }
        catch
        {
            return (float)(Environment.TickCount64 / 1000.0);
        }
    }

    // =========================================================================
    // Runtime Harmony Code Hook Collision Audit (v1.4.0)
    // =========================================================================

    /// <summary>
    /// Scans all active Harmony patches in the current process and detects multi-plugin hook collisions:
    /// - High risk ("error"): >= 2 distinct owners attach Prefix patches to the same method and at least
    ///   one Prefix returns bool (can skip original execution and break other plugins).
    /// - Medium risk ("warning"): >= 2 distinct owners attach Transpiler/ILManipulator patches, or >= 2
    ///   distinct owners attach Prefix patches (even if all void).
    /// Ignores single-owner multi-patches and Postfix-only benign stacking to minimize false-positive noise.
    /// Safe zero-crash execution inside both IL2CPP game runtime and offline .NET CLR unit tests.
    /// </summary>
    public static HarmonyRuntimeAuditSummary ScanRuntimeHarmonyCollisions()
    {
        try
        {
            Dictionary<string, string> pluginNamesByGuid = LoadChainloaderPluginNamesSafe();
            return ScanRuntimeHarmonyCollisionsCore(pluginNamesByGuid);
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"NativeGameBridgeService.ScanRuntimeHarmonyCollisions failed: {ex.Message}");
            return new HarmonyRuntimeAuditSummary { Available = false };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static HarmonyRuntimeAuditSummary ScanRuntimeHarmonyCollisionsCore(
        Dictionary<string, string> pluginNamesByGuid)
    {
        var summary = new HarmonyRuntimeAuditSummary();
        IEnumerable<MethodBase>? rawMethods;
        try
        {
            rawMethods = Harmony.GetAllPatchedMethods();
        }
        catch
        {
            summary.Available = false;
            return summary;
        }

        summary.Available = true;
        if (rawMethods == null)
        {
            return summary;
        }

        var distinctAllOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenMethods = new HashSet<MethodBase>();
        int patchedMethodCount = 0;

        foreach (MethodBase? method in rawMethods)
        {
            if (method == null || !seenMethods.Add(method))
            {
                continue;
            }

            Patches? patchInfo;
            try
            {
                patchInfo = Harmony.GetPatchInfo(method);
            }
            catch
            {
                continue;
            }

            if (patchInfo == null)
            {
                continue;
            }

            patchedMethodCount++;

            try
            {
                if (patchInfo.Owners != null)
                {
                    foreach (string? owner in patchInfo.Owners)
                    {
                        if (!string.IsNullOrWhiteSpace(owner))
                        {
                            distinctAllOwners.Add(owner.Trim());
                        }
                    }
                }
            }
            catch
            {
                // Ignore owner collection errors
            }

            var prefixOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasBoolReturningPrefix = false;
            if (patchInfo.Prefixes != null)
            {
                foreach (Patch? p in patchInfo.Prefixes)
                {
                    if (p == null)
                    {
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(p.owner))
                    {
                        string trimmed = p.owner.Trim();
                        prefixOwners.Add(trimmed);
                        distinctAllOwners.Add(trimmed);
                    }
                    try
                    {
                        if (p.PatchMethod != null && p.PatchMethod.ReturnType == typeof(bool))
                        {
                            hasBoolReturningPrefix = true;
                        }
                    }
                    catch
                    {
                        // Ignore reflection failure on PatchMethod
                    }
                }
            }

            var transpilerOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (patchInfo.Transpilers != null)
            {
                foreach (Patch? p in patchInfo.Transpilers)
                {
                    if (p != null && !string.IsNullOrWhiteSpace(p.owner))
                    {
                        string trimmed = p.owner.Trim();
                        transpilerOwners.Add(trimmed);
                        distinctAllOwners.Add(trimmed);
                    }
                }
            }

            if (patchInfo.ILManipulators != null)
            {
                foreach (Patch? p in patchInfo.ILManipulators)
                {
                    if (p != null && !string.IsNullOrWhiteSpace(p.owner))
                    {
                        string trimmed = p.owner.Trim();
                        transpilerOwners.Add(trimmed);
                        distinctAllOwners.Add(trimmed);
                    }
                }
            }

            if (patchInfo.Postfixes != null)
            {
                foreach (Patch? p in patchInfo.Postfixes)
                {
                    if (p != null && !string.IsNullOrWhiteSpace(p.owner))
                    {
                        distinctAllOwners.Add(p.owner.Trim());
                    }
                }
            }

            if (patchInfo.Finalizers != null)
            {
                foreach (Patch? p in patchInfo.Finalizers)
                {
                    if (p != null && !string.IsNullOrWhiteSpace(p.owner))
                    {
                        distinctAllOwners.Add(p.owner.Trim());
                    }
                }
            }

            // Classify multi-owner collisions (ignore single-owner patches and Postfix-only benign stacking)
            if (prefixOwners.Count >= 2 && hasBoolReturningPrefix)
            {
                var involved = new HashSet<string>(prefixOwners, StringComparer.OrdinalIgnoreCase);
                foreach (string to in transpilerOwners)
                {
                    involved.Add(to);
                }
                string methodSig = FormatHarmonyMethodSignature(method);
                if (IsBenignSelfModalCoexistenceCollision(methodSig, involved))
                {
                    summary.FilteredBenignCount++;
                    continue;
                }
                summary.Collisions.Add(new HarmonyCollisionEntry
                {
                    MethodSignature = methodSig,
                    Severity = "error",
                    Owners = FormatHarmonyOwnerLabels(involved, pluginNamesByGuid),
                    Reason = "多个功能插件同时前置拦截同一游戏函数（且存在跳过原逻辑的补丁），可能导致某款插件功能失效",
                    Advice = "如游戏中出现相关功能异常，建议在「已装模组」中保留其中一款插件并停用另一款后重启测试",
                });
            }
            else if (transpilerOwners.Count >= 2)
            {
                var involved = new HashSet<string>(transpilerOwners, StringComparer.OrdinalIgnoreCase);
                if (prefixOwners.Count >= 2)
                {
                    foreach (string po in prefixOwners)
                    {
                        involved.Add(po);
                    }
                }
                string methodSig = FormatHarmonyMethodSignature(method);
                if (IsBenignSelfModalCoexistenceCollision(methodSig, involved))
                {
                    summary.FilteredBenignCount++;
                    continue;
                }
                summary.Collisions.Add(new HarmonyCollisionEntry
                {
                    MethodSignature = methodSig,
                    Severity = "warning",
                    Owners = FormatHarmonyOwnerLabels(involved, pluginNamesByGuid),
                    Reason = prefixOwners.Count >= 2
                        ? "多个功能插件同时修改同一游戏函数的 IL 指令与前置钩子，可能产生不可预期的交互"
                        : "多个功能插件同时通过 Transpiler 修改同一游戏函数的 IL 指令，可能发生指令偏移或功能冲突",
                    Advice = "若遇到异常报错或功能失效，请尝试停用其中一款插件并重启游戏排查",
                });
            }
            else if (prefixOwners.Count >= 2)
            {
                string methodSig = FormatHarmonyMethodSignature(method);
                if (IsBenignSelfModalCoexistenceCollision(methodSig, prefixOwners))
                {
                    summary.FilteredBenignCount++;
                    continue;
                }
                summary.Collisions.Add(new HarmonyCollisionEntry
                {
                    MethodSignature = methodSig,
                    Severity = "warning",
                    Owners = FormatHarmonyOwnerLabels(prefixOwners, pluginNamesByGuid),
                    Reason = "多个功能插件同时在同一游戏函数上挂载了前置补丁，可能互相覆盖入参或状态",
                    Advice = "通常可正常共存；若出现数值异常或按钮失灵，建议逐个停用排查",
                });
            }
        }

        summary.TotalPatchedMethods = patchedMethodCount;
        summary.DistinctPluginOwners = distinctAllOwners.Count;
        summary.Collisions.Sort((a, b) =>
        {
            int rankDiff = GetHarmonySeverityRank(a.Severity).CompareTo(GetHarmonySeverityRank(b.Severity));
            if (rankDiff != 0)
            {
                return rankDiff;
            }
            return string.Compare(a.MethodSignature, b.MethodSignature, StringComparison.OrdinalIgnoreCase);
        });

        return summary;
    }

    private const string SelfManagerHarmonyOwnerId = "com.fanchen.modmanager.ingame";

    private static bool IsBenignSelfModalCoexistenceCollision(
        string methodSignature,
        IReadOnlyCollection<string> involvedOwners)
    {
        if (string.IsNullOrWhiteSpace(methodSignature) || involvedOwners == null || involvedOwners.Count < 2)
        {
            return false;
        }

        bool isModalOrInputSuppressionMethod =
            methodSignature.Contains("EscapeMenuPanel.", StringComparison.OrdinalIgnoreCase) ||
            methodSignature.Contains("MainMenuPanel.", StringComparison.OrdinalIgnoreCase) ||
            methodSignature.Contains("ButtonInputHandler.InvokePerformed", StringComparison.OrdinalIgnoreCase) ||
            methodSignature.Contains("EventSystem.Update", StringComparison.OrdinalIgnoreCase);

        if (!isModalOrInputSuppressionMethod)
        {
            return false;
        }

        bool hasSelfOwner = false;
        int otherPluginCount = 0;
        foreach (string owner in involvedOwners)
        {
            if (string.Equals(owner, SelfManagerHarmonyOwnerId, StringComparison.OrdinalIgnoreCase) ||
                owner.StartsWith(SelfManagerHarmonyOwnerId + ".", StringComparison.OrdinalIgnoreCase))
            {
                hasSelfOwner = true;
            }
            else if (!string.IsNullOrWhiteSpace(owner))
            {
                otherPluginCount++;
            }
        }

        return hasSelfOwner && otherPluginCount == 1;
    }

    private static int GetHarmonySeverityRank(string? severity)
    {
        if (string.Equals(severity, "error", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (string.Equals(severity, "warning", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }
        return 2;
    }

    private static Dictionary<string, string> LoadChainloaderPluginNamesSafe()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Type? chainloaderType = SafeReflection.FindType(
                "BepInEx.Unity.IL2CPP.IL2CPPChainloader",
                "BepInEx.Unity.IL2CPP");
            if (chainloaderType == null)
            {
                return map;
            }

            object? instance = ResolveSingletonInstance(chainloaderType);
            if (instance == null)
            {
                return map;
            }

            object? pluginsObj = TryGetStaticOrInstanceMember(chainloaderType, instance, "Plugins", "_plugins");
            if (pluginsObj == null)
            {
                return map;
            }

            foreach (object? entry in EnumerateAnyCollection(pluginsObj))
            {
                if (entry == null)
                {
                    continue;
                }

                string keyGuid = ReadStringMember(entry, "Key");
                object? pluginInfo = SafeReflection.TryGetMemberValue(entry, "Value") ?? entry;
                object? metadata = SafeReflection.TryGetMemberValue(pluginInfo, "Metadata");

                string metaGuid = metadata != null ? ReadStringMember(metadata, "GUID", "Guid") : "";
                string metaName = metadata != null ? ReadStringMember(metadata, "Name") : "";

                string resolvedGuid = !string.IsNullOrWhiteSpace(metaGuid) ? metaGuid : keyGuid;
                if (!string.IsNullOrWhiteSpace(resolvedGuid) && !string.IsNullOrWhiteSpace(metaName))
                {
                    map[resolvedGuid] = metaName;
                }
            }
        }
        catch
        {
            // Safe degradation in offline / non-BepInEx test environments
        }

        return map;
    }

    private static List<string> FormatHarmonyOwnerLabels(
        IEnumerable<string> rawOwners,
        Dictionary<string, string> pluginNamesByGuid)
    {
        var labels = new List<string>();
        foreach (string rawOwner in rawOwners.OrderBy(o => o, StringComparer.OrdinalIgnoreCase))
        {
            labels.Add(FormatSingleHarmonyOwnerLabel(rawOwner, pluginNamesByGuid));
        }
        return labels;
    }

    private static string FormatSingleHarmonyOwnerLabel(
        string ownerGuid,
        Dictionary<string, string> pluginNamesByGuid)
    {
        if (string.IsNullOrWhiteSpace(ownerGuid))
        {
            return "";
        }

        string trimmed = ownerGuid.Trim();
        if (pluginNamesByGuid.TryGetValue(trimmed, out string? exactName) &&
            !string.IsNullOrWhiteSpace(exactName) &&
            !string.Equals(exactName, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return $"{exactName} ({trimmed})";
        }

        // Prefix fallback for sub-Harmony IDs like "<PluginGUID>.SubFeature"
        string? bestPrefixName = null;
        int bestPrefixLen = 0;
        foreach (var kv in pluginNamesByGuid)
        {
            string guid = kv.Key;
            if (guid.Length > bestPrefixLen &&
                trimmed.Length > guid.Length &&
                trimmed.StartsWith(guid, StringComparison.OrdinalIgnoreCase) &&
                (trimmed[guid.Length] == '.' || trimmed[guid.Length] == '_' || trimmed[guid.Length] == ':'))
            {
                bestPrefixLen = guid.Length;
                bestPrefixName = kv.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(bestPrefixName) &&
            !string.Equals(bestPrefixName, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return $"{bestPrefixName} ({trimmed})";
        }

        return trimmed;
    }

    private static string FormatHarmonyMethodSignature(MethodBase method)
    {
        try
        {
            string typeName = method.DeclaringType?.FullName ?? method.DeclaringType?.Name ?? "Global";
            string methodName = method.Name ?? "UnknownMethod";

            ParameterInfo[] parameters;
            try
            {
                parameters = method.GetParameters();
            }
            catch
            {
                parameters = Array.Empty<ParameterInfo>();
            }

            if (parameters.Length == 0)
            {
                return $"{typeName}.{methodName}()";
            }

            var paramNames = new List<string>(parameters.Length);
            foreach (ParameterInfo p in parameters)
            {
                paramNames.Add(p.ParameterType?.Name ?? "Object");
            }
            return $"{typeName}.{methodName}({string.Join(", ", paramNames)})";
        }
        catch
        {
            return method.ToString() ?? "UnknownMethod";
        }
    }
}
