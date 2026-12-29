using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BepInEx;
using FanChenModManager.InGame.Hooks;
using FanChenModManager.InGame.Models;
using FanChenModManager.Shared;
using UnityEngine;

namespace FanChenModManager.InGame.Services;

public sealed class BepInExLogSummary
{
    public bool Exists { get; init; }
    public int TotalLines { get; init; }
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public List<string> HighlightLines { get; init; } = new();
}

/// <summary>
/// v1.4.2 Flagship In-Game State Store powered directly by pure-C# StandaloneModScanner,
/// StandaloneConflictEngine, StandaloneFullDeployer, StandaloneSaveAndAiService, and NativeGameBridgeService.
/// Keeps 100% two-way file &amp; native WorldApart ModRegistry/SettingsManager parity with Desktop Python.
/// </summary>
public sealed class InGameStateStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static InGameStateStore Instance { get; } = new();

    public BridgeConfig Bridge { get; private set; } = new();
    public StandalonePaths StandalonePaths { get; private set; } = new();
    public StandaloneFullScanSnapshot? LiveScan { get; private set; }
    public CatalogSnapshot Catalog { get; private set; } = new();

    public Dictionary<string, ManagedFeatureSnapshot> ManagedFeatures { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public BwfcStatusSnapshot BwfcStatus { get; private set; } = new();

    public bool IsAiGatewayOnline { get; private set; }
    public bool IsDesktopPanelOnline { get; private set; }
    public bool IsMemoryConsoleOnline { get; private set; }
    public bool LastAiHotReloaded { get; private set; }
    public string AppDataAiEndpointSummary { get; private set; } = "未检测到配置";

    private const int MaxLogTailReadBytes = 256 * 1024;

    private readonly Dictionary<string, bool> _pendingModEnabled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pendingUgcWinners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _readmeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _hasLocalReadmeCache = new(StringComparer.Ordinal);
    private List<string>? _pendingUgcPriority;
    private string? _pendingProfileName;
    private bool _wroteDraftPendingFile;
    private int _probeInFlight;
    private StandaloneNpcAndRulesDb? _cachedRulesDb;

    // Mutation epoch (prevents stale ReloadAllAsync from overwriting recent user clicks) & catalog generation counter
    private long _mutationEpoch;
    private long _catalogGeneration;

    // Async background reload coalescing & Unity main-thread callback dispatch
    private readonly object _asyncReloadLock = new();
    private bool _reloadInFlight;
    private bool _reloadPendingAgain;
    private List<Action> _currentReloadCallbacks = new();
    private List<Action> _nextReloadCallbacks = new();
    private readonly ConcurrentQueue<Action> _mainThreadCallbacks = new();

    public long MutationEpoch => Interlocked.Read(ref _mutationEpoch);

    public long CatalogGeneration => Interlocked.Read(ref _catalogGeneration);

    private void BumpMutationEpoch() => Interlocked.Increment(ref _mutationEpoch);

    public bool IsReloadingAsync
    {
        get
        {
            lock (_asyncReloadLock)
            {
                return _reloadInFlight;
            }
        }
    }

    private bool HasInMemoryPendingEdits =>
        _pendingModEnabled.Count > 0 ||
        _pendingUgcWinners.Count > 0 ||
        _pendingUgcPriority != null ||
        _pendingProfileName != null;

    private InGameStateStore()
    {
    }

    public void ReloadAll()
    {
        Bridge = LoadBridgeConfig();
        StandalonePaths = BuildStandalonePaths(Bridge);
        _readmeCache.Clear();
        _hasLocalReadmeCache.Clear();
        _cachedRulesDb = null;

        Catalog = ScanLiveCatalogWithFallback(StandalonePaths, Bridge);
        Interlocked.Increment(ref _catalogGeneration);
        if (HasInMemoryPendingEdits)
        {
            RefreshDerivedOverlapsAndConflictsInMemory();
        }
        RefreshLiveContractsAndConfigs();
        TriggerAsyncPortProbes();
    }

    /// <summary>
    /// Runs full catalog/mod/conflict scanning asynchronously on a background thread and swaps the
    /// Catalog snapshot + invokes <paramref name="onCompleted"/> strictly on the Unity main thread
    /// (drained automatically every frame by SteamWorkshopService.TickUpdate).
    /// Coalesces concurrent calls so rapid events never spawn overlapping disk scans.
    /// </summary>
    public void ReloadAllAsync(Action? onCompleted = null)
    {
        bool shouldStart = false;
        lock (_asyncReloadLock)
        {
            if (_reloadInFlight)
            {
                _reloadPendingAgain = true;
                if (onCompleted != null)
                {
                    _nextReloadCallbacks.Add(onCompleted);
                }
                return;
            }

            _reloadInFlight = true;
            _reloadPendingAgain = false;
            if (onCompleted != null)
            {
                _currentReloadCallbacks.Add(onCompleted);
            }
            shouldStart = true;
        }

        if (shouldStart)
        {
            StartBackgroundReloadWorker();
        }
    }

    /// <summary>
    /// Drains pending main-thread continuations produced by <see cref="ReloadAllAsync"/>.
    /// Called every frame by SteamWorkshopService.TickUpdate() on the Unity main thread.
    /// </summary>
    public void DrainMainThreadCallbacks()
    {
        int drained = 0;
        while (drained < 8 && _mainThreadCallbacks.TryDequeue(out Action? action))
        {
            drained++;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[InGameStateStore] Main-thread callback error: {ex.Message}");
            }
        }
    }

    private void StartBackgroundReloadWorker()
    {
        // Capture mutation epoch & lightweight Bridge/paths BEFORE leaving main thread
        long startEpoch = Interlocked.Read(ref _mutationEpoch);
        BridgeConfig bridgeSnap;
        StandalonePaths pathsSnap;
        try
        {
            bridgeSnap = LoadBridgeConfig();
            pathsSnap = BuildStandalonePaths(bridgeSnap);
        }
        catch
        {
            bridgeSnap = Bridge;
            pathsSnap = StandalonePaths;
        }

        Task.Run(() =>
        {
            StandaloneFullScanSnapshot? scannedLive = null;
            CatalogSnapshot? scannedCatalog = null;
            try
            {
                scannedLive = StandaloneModScanner.ScanFullCatalogSnapshot(pathsSnap);
                scannedCatalog = MapStandaloneSnapshotToCatalog(scannedLive);
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[InGameStateStore] ReloadAllAsync scanner fallback: {ex.Message}");
                scannedLive = null;
                scannedCatalog = LoadFallbackCatalogFromDisk(pathsSnap, bridgeSnap);
            }

            _mainThreadCallbacks.Enqueue(() =>
            {
                bool staleBecauseUserMutated = Interlocked.Read(ref _mutationEpoch) != startEpoch;

                if (!staleBecauseUserMutated)
                {
                    Bridge = bridgeSnap;
                    StandalonePaths = pathsSnap;
                    LiveScan = scannedLive;
                    if (scannedCatalog != null)
                    {
                        Catalog = scannedCatalog;
                        Interlocked.Increment(ref _catalogGeneration);
                    }
                    _readmeCache.Clear();
                    _hasLocalReadmeCache.Clear();
                    _cachedRulesDb = null;

                    if (HasInMemoryPendingEdits)
                    {
                        RefreshDerivedOverlapsAndConflictsInMemory();
                    }

                    try
                    {
                        RefreshLiveContractsAndConfigs();
                    }
                    catch
                    {
                        // Non-fatal contract refresh failure
                    }

                    TriggerAsyncPortProbes();

                    try
                    {
                        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
                    }
                    catch
                    {
                        // Ignore in offline unit test
                    }
                }
                else
                {
                    // Discard stale background scan so user's recent toggle/winner click is NEVER rolled back
                    Plugin.LogSource?.LogInfo(
                        $"[InGameStateStore] Discarded stale ReloadAllAsync snapshot (startEpoch={startEpoch}, currentEpoch={Interlocked.Read(ref _mutationEpoch)}).");
                }

                List<Action> completedCallbacks;
                bool runAgain;
                lock (_asyncReloadLock)
                {
                    completedCallbacks = _currentReloadCallbacks;
                    _currentReloadCallbacks = new List<Action>();

                    if (_reloadPendingAgain)
                    {
                        _reloadPendingAgain = false;
                        _currentReloadCallbacks.AddRange(_nextReloadCallbacks);
                        _nextReloadCallbacks.Clear();
                        runAgain = true;
                    }
                    else
                    {
                        _reloadInFlight = false;
                        runAgain = false;
                    }
                }

                foreach (Action cb in completedCallbacks)
                {
                    try
                    {
                        cb();
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"[InGameStateStore] ReloadAllAsync onCompleted error: {ex.Message}");
                    }
                }

                if (runAgain)
                {
                    StartBackgroundReloadWorker();
                }
            });
        });
    }

    public void RefreshLiveContractsAndConfigs()
    {
        ManagedFeatures = CommunityContractBridge.ScanManagedFeatures();
        BwfcStatus = CommunityContractBridge.QueryBwfcStatus();

        try
        {
            StandaloneAiSettingsSnapshot aiSnap = StandaloneSaveAndAiService.ReadAiSettings(StandalonePaths);
            if (!string.IsNullOrWhiteSpace(aiSnap.UrlTrimmed))
            {
                AppDataAiEndpointSummary = string.IsNullOrWhiteSpace(aiSnap.Model)
                    ? aiSnap.UrlTrimmed
                    : $"{aiSnap.UrlTrimmed} ({aiSnap.Model})";
            }
            else
            {
                AppDataAiEndpointSummary = aiSnap.SettingsExists ? "使用游戏默认接口配置" : "尚未生成 settings.json";
            }
        }
        catch
        {
            AppDataAiEndpointSummary = ReadAppDataAiSettingsSummaryFallback(Bridge.AppDataDir);
        }
    }

    public ManagedFeatureSnapshot? FindManagedFeatureForMod(CatalogModEntry mod)
    {
        if (!string.IsNullOrWhiteSpace(mod.BepInExGuid) &&
            ManagedFeatures.TryGetValue(mod.BepInExGuid!, out ManagedFeatureSnapshot? byGuid))
        {
            return byGuid;
        }
        if (!string.IsNullOrWhiteSpace(mod.RuleId) &&
            ManagedFeatures.TryGetValue(mod.RuleId!, out ManagedFeatureSnapshot? byRule))
        {
            return byRule;
        }
        if (mod.RuleId == "A1IndexTTSMod" && ManagedFeatures.TryGetValue("org.a1indextts.mod", out ManagedFeatureSnapshot? tts))
        {
            return tts;
        }
        return null;
    }

    public CatalogModEntry? FindLocalModByIdOrWorkshopId(string idOrWorkshopId)
    {
        if (string.IsNullOrWhiteSpace(idOrWorkshopId))
        {
            return null;
        }
        return Catalog.Mods.FirstOrDefault(m =>
            string.Equals(m.Id, idOrWorkshopId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Id, $"workshop:{idOrWorkshopId}", StringComparison.OrdinalIgnoreCase));
    }

    public bool HasRealLocalReadme(CatalogModEntry mod)
    {
        if (!_hasLocalReadmeCache.ContainsKey(mod.Id))
        {
            _ = GetModReadmeText(mod);
        }
        return _hasLocalReadmeCache.TryGetValue(mod.Id, out bool hasLocal) && hasLocal;
    }

    public string GetModReadmeText(CatalogModEntry mod)
    {
        if (_readmeCache.TryGetValue(mod.Id, out string? cached))
        {
            return cached;
        }

        string text = "";
        bool hasRealDoc = false;
        try
        {
            StandaloneReadmeResult res = StandaloneModScanner.ReadModReadme(StandalonePaths, mod.Id, LiveScan?.Mods);
            if (res.Ok && !string.IsNullOrWhiteSpace(res.Content))
            {
                text = WorkshopFormatting.SanitizeExternalUgcText(res.Content);
                hasRealDoc = !string.IsNullOrWhiteSpace(text);
            }
        }
        catch
        {
            // Fallback to summary
        }

        _hasLocalReadmeCache[mod.Id] = hasRealDoc;

        if (string.IsNullOrWhiteSpace(text))
        {
            text = string.IsNullOrWhiteSpace(mod.Summary)
                ? "该模组未附带详细说明文档。"
                : WorkshopFormatting.SanitizeExternalUgcText(mod.Summary);
        }

        if (text.Length > 6000)
        {
            text = text.Substring(0, 6000) + "\n...(文档较长，完整内容可点击打开目录查看)";
        }

        _readmeCache[mod.Id] = text;
        return text;
    }

    public string EffectiveActiveProfile => _pendingProfileName ?? Catalog.ActiveProfile;

    public bool GetEffectiveModEnabled(CatalogModEntry mod)
    {
        if (mod.IsNonDeployableSpecial)
        {
            return false;
        }
        if (_pendingModEnabled.TryGetValue(mod.Id, out bool pending))
        {
            return pending;
        }
        return mod.Enabled;
    }

    public bool IsModPendingRestart(CatalogModEntry mod)
    {
        if (mod.IsNonDeployableSpecial)
        {
            return false;
        }
        if (_pendingModEnabled.TryGetValue(mod.Id, out bool pending))
        {
            return pending != mod.Deployed;
        }
        return mod.Enabled != mod.Deployed;
    }

    public List<string> GetEffectiveUgcPriority()
    {
        if (_pendingUgcPriority != null)
        {
            return new List<string>(_pendingUgcPriority);
        }
        if (Catalog.PriorityOrder.Count > 0)
        {
            return new List<string>(Catalog.PriorityOrder);
        }
        return Catalog.Mods.Where(m => m.IsNativeUgc).Select(m => m.Id).ToList();
    }

    public string GetEffectiveOverlapWinner(UgcOverlapEntry overlap)
    {
        if (_pendingUgcWinners.TryGetValue(overlap.TargetKey, out string? manualWinner) &&
            !string.IsNullOrWhiteSpace(manualWinner))
        {
            return manualWinner;
        }
        if (Catalog.PerNpcOverrides.TryGetValue(overlap.TargetKey, out string? savedManual) &&
            !string.IsNullOrWhiteSpace(savedManual))
        {
            return savedManual;
        }
        if (!string.IsNullOrWhiteSpace(overlap.EffectiveWinnerModId))
        {
            return overlap.EffectiveWinnerModId;
        }

        List<string> prio = GetEffectiveUgcPriority();
        foreach (string id in prio)
        {
            if (overlap.Candidates.Any(c => c.ModId == id))
            {
                return id;
            }
        }
        return overlap.Candidates.FirstOrDefault()?.ModId ?? "";
    }

    public int PendingRestartCount
    {
        get
        {
            int count = 0;
            foreach (CatalogModEntry mod in Catalog.Mods)
            {
                if (!mod.IsCodeMod && !mod.IsNativeUgc)
                {
                    continue;
                }
                if (GetEffectiveModEnabled(mod) != mod.Deployed)
                {
                    count++;
                }
            }
            if (_pendingUgcPriority != null)
            {
                count++;
            }
            count += _pendingUgcWinners.Count;
            if (_pendingProfileName != null && count == 0)
            {
                count++;
            }
            return count;
        }
    }

    public bool HasPendingRestartChanges => PendingRestartCount > 0;

    public void SetModEnabledPending(CatalogModEntry mod, bool enabled)
    {
        CatalogModEntry liveMod = FindLiveCatalogModOrFallback(mod);
        if (liveMod.IsNonDeployableSpecial)
        {
            return;
        }
        BumpMutationEpoch();
        if (enabled == liveMod.Deployed && _pendingProfileName == null)
        {
            _pendingModEnabled.Remove(liveMod.Id);
        }
        else
        {
            _pendingModEnabled[liveMod.Id] = enabled;
        }
        RefreshDerivedOverlapsAndConflictsInMemory();
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
    }

    public void ApplyProfilePending(CatalogProfileEntry profile)
    {
        BumpMutationEpoch();
        _pendingProfileName = profile.Name;
        var enabledSet = new HashSet<string>(profile.EnabledIds, StringComparer.Ordinal);
        foreach (CatalogModEntry mod in Catalog.Mods)
        {
            if (mod.IsCodeMod || mod.IsNativeUgc)
            {
                _pendingModEnabled[mod.Id] = enabledSet.Contains(mod.Id);
            }
        }
        RefreshDerivedOverlapsAndConflictsInMemory();
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
    }

    public bool SaveCurrentAsNewProfile(string profileName, out string message)
    {
        string clean = (profileName ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
        {
            message = "请输入有效的方案名称";
            return false;
        }

        try
        {
            BumpMutationEpoch();
            List<string> enabledIds = Catalog.Mods
                .Where(m => (m.IsCodeMod || m.IsNativeUgc) && GetEffectiveModEnabled(m))
                .Select(m => m.Id)
                .ToList();

            if (!StandaloneFullDeployer.TrySaveProfile(
                    StandalonePaths,
                    clean,
                    enabledIds,
                    "由游戏内模组盒子保存",
                    out _,
                    out message))
            {
                return false;
            }

            _pendingProfileName = clean;
            ReloadAll();
            _pendingProfileName = clean;
            message = $"已保存配置方案「{clean}」（共包含 {enabledIds.Count} 项启用模组）";
            return true;
        }
        catch (Exception ex)
        {
            message = $"保存方案失败：{ex.Message}";
            return false;
        }
    }

    public bool DeleteCustomProfile(string profileName, out string message)
    {
        string clean = (profileName ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
        {
            message = "未指定要删除的方案名称";
            return false;
        }

        try
        {
            BumpMutationEpoch();
            if (!StandaloneFullDeployer.DeleteProfile(StandalonePaths, clean, out message))
            {
                return false;
            }

            if (string.Equals(_pendingProfileName, clean, StringComparison.Ordinal))
            {
                _pendingProfileName = null;
            }

            ReloadAll();
            TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
            return true;
        }
        catch (Exception ex)
        {
            message = $"删除方案失败：{ex.Message}";
            return false;
        }
    }

    public void MoveUgcPriority(string modId, int direction)
    {
        List<string> order = GetEffectiveUgcPriority();
        int idx = order.IndexOf(modId);
        if (idx < 0)
        {
            return;
        }
        int targetIdx = idx + direction;
        if (targetIdx < 0 || targetIdx >= order.Count)
        {
            return;
        }
        BumpMutationEpoch();
        (order[idx], order[targetIdx]) = (order[targetIdx], order[idx]);
        _pendingUgcPriority = order;
        RefreshDerivedOverlapsAndConflictsInMemory();
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
    }

    public void SelectUgcWinnerPending(string targetKey, string winnerModId)
    {
        BumpMutationEpoch();
        _pendingUgcWinners[targetKey] = winnerModId;
        RefreshDerivedOverlapsAndConflictsInMemory();
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
    }

    // =========================================================================
    // v1.3.0 Live Zero-Restart Native ModRegistry Bridge Operations
    // =========================================================================

    public Dictionary<int, (CatalogModEntry? Mod, NativeActiveAvatarInfo Info)> ReconcileNativeActiveAvatars()
    {
        var result = new Dictionary<int, (CatalogModEntry? Mod, NativeActiveAvatarInfo Info)>();
        Dictionary<int, NativeActiveAvatarInfo> liveAvatars = NativeGameBridgeService.GetActiveAvatarsByNpcId();
        foreach (var kv in liveAvatars)
        {
            CatalogModEntry? matched = FindCatalogModByNativeInfo(kv.Value.PublishedFileId, kv.Value.NativeModId);
            result[kv.Key] = (matched, kv.Value);
        }
        return result;
    }

    private CatalogModEntry FindLiveCatalogModOrFallback(CatalogModEntry mod)
    {
        if (mod == null || string.IsNullOrWhiteSpace(mod.Id))
        {
            return mod!;
        }
        return Catalog.Mods.FirstOrDefault(m =>
            string.Equals(m.Id, mod.Id, StringComparison.OrdinalIgnoreCase)) ?? mod;
    }

    private UgcOverlapEntry FindLiveOverlapOrFallback(UgcOverlapEntry overlap)
    {
        if (overlap == null || string.IsNullOrWhiteSpace(overlap.TargetKey))
        {
            return overlap!;
        }
        return Catalog.Overlaps.FirstOrDefault(o =>
            string.Equals(o.TargetKey, overlap.TargetKey, StringComparison.OrdinalIgnoreCase)) ?? overlap;
    }

    /// <summary>
    /// Lightweight pure-in-memory recomputation of UGC character overlaps and conflict diagnostics
    /// using effective (including pending) mod enabled states. Performs ZERO mod directory disk scanning.
    /// </summary>
    public void RefreshDerivedOverlapsAndConflictsInMemory()
    {
        if (LiveScan == null || LiveScan.Mods.Count == 0)
        {
            return;
        }

        try
        {
            Dictionary<string, CatalogModEntry> catalogById = new(StringComparer.OrdinalIgnoreCase);
            foreach (CatalogModEntry cm in Catalog.Mods)
            {
                if (!string.IsNullOrWhiteSpace(cm.Id))
                {
                    catalogById[cm.Id] = cm;
                }
            }

            bool[] savedEnabled = new bool[LiveScan.Mods.Count];
            for (int i = 0; i < LiveScan.Mods.Count; i++)
            {
                StandaloneModRecord rec = LiveScan.Mods[i];
                savedEnabled[i] = rec.Enabled;
                if (catalogById.TryGetValue(rec.Id, out CatalogModEntry? cm))
                {
                    rec.Enabled = GetEffectiveModEnabled(cm);
                }
            }

            try
            {
                // Build effective UGC state using canonical "ugc_winners" key
                var effectiveWinners = new JsonObject();
                foreach (var kv in Catalog.PerNpcOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        effectiveWinners[kv.Key] = kv.Value;
                    }
                }
                foreach (var kv in _pendingUgcWinners)
                {
                    if (string.IsNullOrWhiteSpace(kv.Value))
                    {
                        effectiveWinners.Remove(kv.Key);
                    }
                    else
                    {
                        effectiveWinners[kv.Key] = kv.Value;
                    }
                }

                var effectiveStateObj = new JsonObject
                {
                    ["ugc_priority"] = StandaloneJsonHelper.ToJsonArray(GetEffectiveUgcPriority()),
                    ["ugc_winners"] = effectiveWinners,
                };

                StandaloneUgcOverlapsResult recomputedOverlaps =
                    StandaloneModScanner.ComputeUgcOverlaps(LiveScan.Mods, effectiveStateObj);
                LiveScan.UgcOverlaps = recomputedOverlaps;

                Catalog.Overlaps.Clear();
                foreach (StandaloneUgcOverlap ov in recomputedOverlaps.Overlaps)
                {
                    var ovEntry = new UgcOverlapEntry
                    {
                        TargetKey = ov.TargetKey,
                        DisplayName = SteamWorkshopService.SanitizeForInGameFont(ov.DisplayName),
                        SpaceId = ov.SpaceId,
                        EffectiveWinnerModId = ov.EffectiveWinnerModId,
                    };
                    foreach (StandaloneUgcCandidate c in ov.Candidates)
                    {
                        ovEntry.Candidates.Add(new UgcCandidateEntry
                        {
                            ModId = c.ModId,
                            ModName = SteamWorkshopService.SanitizeForInGameFont(c.ModName),
                            PortraitFile = c.PortraitFile,
                        });
                    }
                    Catalog.Overlaps.Add(ovEntry);
                }

                _cachedRulesDb ??= StandaloneNpcAndRulesDb.Load(StandalonePaths);
                List<StandaloneConflictRecord> recomputedConflicts =
                    StandaloneConflictEngine.AnalyzeConflicts(LiveScan.Mods, StandalonePaths, _cachedRulesDb);
                LiveScan.Conflicts = recomputedConflicts;

                Catalog.Conflicts.Clear();
                foreach (StandaloneConflictRecord c in recomputedConflicts)
                {
                    ConflictAutoFixEntry? af = c.AutoFix == null ? null : new ConflictAutoFixEntry
                    {
                        FixId = c.AutoFix.FixId,
                        Kind = c.AutoFix.Kind,
                        Label = SteamWorkshopService.SanitizeForInGameFont(c.AutoFix.Label),
                        File = c.AutoFix.File,
                        Section = c.AutoFix.Section,
                        Key = c.AutoFix.Key,
                        Value = c.AutoFix.Value,
                        ModId = c.AutoFix.ModId,
                    };
                    Catalog.Conflicts.Add(new ConflictEntry
                    {
                        Id = c.Id,
                        Severity = c.Severity,
                        Title = SteamWorkshopService.SanitizeForInGameFont(c.Title),
                        Description = SteamWorkshopService.SanitizeForInGameFont(c.Description),
                        AutoFix = af,
                    });
                }
            }
            finally
            {
                for (int i = 0; i < LiveScan.Mods.Count; i++)
                {
                    LiveScan.Mods[i].Enabled = savedEnabled[i];
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[InGameStateStore] RefreshDerivedOverlapsAndConflictsInMemory skipped: {ex.Message}");
        }
    }

    public bool ToggleModLiveOrPending(CatalogModEntry mod, bool enabled, out bool appliedLive, out string message)
    {
        appliedLive = false;
        message = "";

        // Always re-resolve live entry from current Catalog.Mods (never mutate detached zombie instances!)
        CatalogModEntry liveEntry = FindLiveCatalogModOrFallback(mod);
        if (liveEntry.IsNonDeployableSpecial)
        {
            message = "该条目为不可自动部署的特殊或外部资源，请点击「打开目录」按说明使用";
            return false;
        }

        BumpMutationEpoch();

        if (liveEntry.IsPureLiveToggleableUgc)
        {
            bool liveOk = NativeGameBridgeService.SetUgcPackageEnabledLive(
                liveEntry.TryGetWorkshopUlong(),
                liveEntry.NativeModId,
                enabled,
                out string liveDetail);
            if (liveOk)
            {
                appliedLive = true;
                message = liveDetail;
                _pendingModEnabled.Remove(liveEntry.Id);

                // Pure in-memory incremental update on BOTH live Catalog entry and caller reference
                liveEntry.Enabled = enabled;
                liveEntry.Deployed = enabled;
                if (!ReferenceEquals(mod, liveEntry))
                {
                    mod.Enabled = enabled;
                    mod.Deployed = enabled;
                }
                if (LiveScan != null)
                {
                    StandaloneModRecord? liveMod = LiveScan.Mods.FirstOrDefault(m =>
                        string.Equals(m.Id, liveEntry.Id, StringComparison.OrdinalIgnoreCase));
                    if (liveMod != null)
                    {
                        liveMod.Enabled = enabled;
                        liveMod.Deployed = enabled;
                    }
                }

                PersistLiveUgcStateAndManifest(state =>
                {
                    if (state["enabled_mods"] is not JsonObject em)
                    {
                        em = new JsonObject();
                        state["enabled_mods"] = em;
                    }
                    em[liveEntry.Id] = enabled;
                });
                RefreshDerivedOverlapsAndConflictsInMemory();
                TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
                return true;
            }
        }

        SetModEnabledPending(liveEntry, enabled);
        message = enabled
            ? $"已将「{liveEntry.Name}」加入待重启启用队列"
            : $"已将「{liveEntry.Name}」加入待重启停用队列";
        return true;
    }

    public bool SelectUgcWinnerLiveOrPersist(
        UgcOverlapEntry overlap,
        string winnerModId,
        out bool appliedLive,
        out string message)
    {
        appliedLive = false;
        BumpMutationEpoch();
        UgcOverlapEntry liveOverlap = FindLiveOverlapOrFallback(overlap);
        CatalogModEntry? winnerMod = Catalog.Mods.FirstOrDefault(m =>
            string.Equals(m.Id, winnerModId, StringComparison.OrdinalIgnoreCase));
        int npcId = NativeGameBridgeService.ExtractNpcIdFromText(liveOverlap.TargetKey);

        bool liveOk = NativeGameBridgeService.ApplyNpcAvatarSelectionLive(
            winnerMod?.TryGetWorkshopUlong() ?? 0UL,
            winnerMod?.NativeModId,
            liveOverlap.TargetKey,
            npcId,
            out string liveDetail);

        if (liveOk)
        {
            appliedLive = true;
            _pendingUgcWinners.Remove(liveOverlap.TargetKey);

            // Pure in-memory incremental update (ZERO synchronous full-disk ReloadAll!)
            Catalog.PerNpcOverrides[liveOverlap.TargetKey] = winnerModId;
            liveOverlap.EffectiveWinnerModId = winnerModId;
            if (!ReferenceEquals(overlap, liveOverlap))
            {
                overlap.EffectiveWinnerModId = winnerModId;
            }
            if (LiveScan != null)
            {
                LiveScan.UgcOverlaps.PerNpcOverrides[liveOverlap.TargetKey] = winnerModId;
                StandaloneUgcOverlap? liveOv = LiveScan.UgcOverlaps.Overlaps.FirstOrDefault(o =>
                    string.Equals(o.TargetKey, liveOverlap.TargetKey, StringComparison.OrdinalIgnoreCase));
                if (liveOv != null)
                {
                    liveOv.EffectiveWinnerModId = winnerModId;
                }
            }

            PersistLiveUgcStateAndManifest(state =>
            {
                JsonObject winners = GetCanonicalUgcWinnersObject(state);
                winners[liveOverlap.TargetKey] = winnerModId;
            });
            RefreshDerivedOverlapsAndConflictsInMemory();
            TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
            message = $"已为「{liveOverlap.DisplayName}」即时换装「{winnerMod?.Name ?? winnerModId}」（免重启生效）";
            return true;
        }

        SelectUgcWinnerPending(liveOverlap.TargetKey, winnerModId);
        message = $"已指定「{liveOverlap.DisplayName}」采用「{winnerMod?.Name ?? winnerModId}」立绘（{liveDetail}）";
        return false;
    }

    public bool ClearNpcAvatarToVanillaLiveOrPersist(
        UgcOverlapEntry overlap,
        out bool appliedLive,
        out string message)
    {
        appliedLive = false;
        BumpMutationEpoch();
        UgcOverlapEntry liveOverlap = FindLiveOverlapOrFallback(overlap);
        int npcId = NativeGameBridgeService.ExtractNpcIdFromText(liveOverlap.TargetKey);

        bool liveOk = NativeGameBridgeService.ClearNpcAvatarToVanillaLive(npcId, out string liveDetail);
        if (liveOk)
        {
            appliedLive = true;
            _pendingUgcWinners.Remove(liveOverlap.TargetKey);

            // Pure in-memory incremental update (ZERO synchronous full-disk ReloadAll!)
            Catalog.PerNpcOverrides.Remove(liveOverlap.TargetKey);
            liveOverlap.EffectiveWinnerModId = "";
            if (!ReferenceEquals(overlap, liveOverlap))
            {
                overlap.EffectiveWinnerModId = "";
            }
            if (LiveScan != null)
            {
                LiveScan.UgcOverlaps.PerNpcOverrides.Remove(liveOverlap.TargetKey);
                StandaloneUgcOverlap? liveOv = LiveScan.UgcOverlaps.Overlaps.FirstOrDefault(o =>
                    string.Equals(o.TargetKey, liveOverlap.TargetKey, StringComparison.OrdinalIgnoreCase));
                if (liveOv != null)
                {
                    liveOv.EffectiveWinnerModId = "";
                }
            }

            PersistLiveUgcStateAndManifest(state =>
            {
                JsonObject winners = GetCanonicalUgcWinnersObject(state);
                winners.Remove(liveOverlap.TargetKey);
            });
            RefreshDerivedOverlapsAndConflictsInMemory();
            TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
            message = $"已为「{liveOverlap.DisplayName}」恢复官方默认外观（免重启生效）";
            return true;
        }

        SelectUgcWinnerPending(liveOverlap.TargetKey, "");
        message = $"「{liveOverlap.DisplayName}」{liveDetail}";
        return false;
    }

    public bool ApplyAllPriorityAvatarsLive(out int appliedCount, out string message)
    {
        BumpMutationEpoch();
        List<string> fullPriority = GetEffectiveUgcPriority();
        List<string> enabledPriority = fullPriority
            .Where(id =>
            {
                CatalogModEntry? m = Catalog.Mods.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
                return m != null && m.IsNativeUgc && GetEffectiveModEnabled(m);
            })
            .ToList();

        var mergedWinners = new Dictionary<string, string>(Catalog.PerNpcOverrides, StringComparer.Ordinal);
        foreach (var kv in _pendingUgcWinners)
        {
            mergedWinners[kv.Key] = kv.Value;
        }

        bool liveOk = NativeGameBridgeService.ApplyAllPriorityAvatarsLive(
            enabledPriority,
            mergedWinners,
            ResolveCatalogModNativeIdentity,
            out appliedCount,
            out message);

        if (liveOk)
        {
            _pendingUgcPriority = null;
            _pendingUgcWinners.Clear();

            // Pure in-memory incremental update (ZERO synchronous full-disk ReloadAll!)
            Catalog.PriorityOrder = new List<string>(fullPriority);
            Catalog.PerNpcOverrides.Clear();
            foreach (var kv in mergedWinners)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                {
                    Catalog.PerNpcOverrides[kv.Key] = kv.Value;
                }
            }
            if (LiveScan != null)
            {
                LiveScan.UgcOverlaps.PriorityOrder = new List<string>(fullPriority);
                LiveScan.UgcOverlaps.PerNpcOverrides.Clear();
                foreach (var kv in Catalog.PerNpcOverrides)
                {
                    LiveScan.UgcOverlaps.PerNpcOverrides[kv.Key] = kv.Value;
                }
            }

            PersistLiveUgcStateAndManifest(state =>
            {
                state["ugc_priority"] = StandaloneJsonHelper.ToJsonArray(fullPriority);
                var winnersObj = new JsonObject();
                foreach (var kv in mergedWinners)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        winnersObj[kv.Key] = kv.Value;
                    }
                }
                state["ugc_winners"] = winnersObj;
                state.Remove(LegacyUgcOverridesStateKey);
            });
            RefreshDerivedOverlapsAndConflictsInMemory();
            TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
        }
        return liveOk;
    }

    private static readonly string LegacyUgcOverridesStateKey = string.Concat("ugc_", "per_npc_overrides");

    private static JsonObject GetCanonicalUgcWinnersObject(JsonObject state)
    {
        if (state["ugc_winners"] is not JsonObject winners)
        {
            winners = new JsonObject();
            state["ugc_winners"] = winners;
        }
        if (state[LegacyUgcOverridesStateKey] is JsonObject legacyOverrides)
        {
            foreach (var kv in legacyOverrides)
            {
                string? val = kv.Value?.ToString();
                if (!string.IsNullOrWhiteSpace(kv.Key) &&
                    !string.IsNullOrWhiteSpace(val) &&
                    !winners.ContainsKey(kv.Key))
                {
                    winners[kv.Key] = val!;
                }
            }
            state.Remove(LegacyUgcOverridesStateKey);
        }
        return winners;
    }

    public bool TryApplyProfileAvatarsLive(CatalogProfileEntry profile, out int appliedCount, out string summary)
    {
        appliedCount = 0;
        summary = "";
        if (!NativeGameBridgeService.IsNativeModRegistryAvailable())
        {
            return false;
        }

        var enabledSet = new HashSet<string>(profile.EnabledIds, StringComparer.Ordinal);
        foreach (CatalogModEntry mod in Catalog.Mods)
        {
            if (!mod.IsPureLiveToggleableUgc)
            {
                continue;
            }
            bool want = enabledSet.Contains(mod.Id);
            if (NativeGameBridgeService.SetUgcPackageEnabledLive(mod.TryGetWorkshopUlong(), mod.NativeModId, want, out _))
            {
                _pendingModEnabled.Remove(mod.Id);
            }
        }

        List<string> enabledPriority = GetEffectiveUgcPriority()
            .Where(id => enabledSet.Contains(id))
            .ToList();

        var mergedWinners = new Dictionary<string, string>(Catalog.PerNpcOverrides, StringComparer.Ordinal);
        foreach (var kv in _pendingUgcWinners)
        {
            mergedWinners[kv.Key] = kv.Value;
        }

        bool ok = NativeGameBridgeService.ApplyAllPriorityAvatarsLive(
            enabledPriority,
            mergedWinners,
            ResolveCatalogModNativeIdentity,
            out appliedCount,
            out summary);

        if (ok)
        {
            BumpMutationEpoch();
            PersistLiveUgcStateAndManifest(state =>
            {
                if (state["enabled_mods"] is not JsonObject em)
                {
                    em = new JsonObject();
                    state["enabled_mods"] = em;
                }
                foreach (CatalogModEntry mod in Catalog.Mods)
                {
                    if (mod.IsPureLiveToggleableUgc)
                    {
                        bool want = enabledSet.Contains(mod.Id);
                        em[mod.Id] = want;
                        mod.Enabled = want;
                        mod.Deployed = want;
                    }
                }
            });
            RefreshDerivedOverlapsAndConflictsInMemory();
        }

        return ok;
    }

    private (ulong PublishedFileId, string? NativeModId) ResolveCatalogModNativeIdentity(string catalogId)
    {
        CatalogModEntry? mod = Catalog.Mods.FirstOrDefault(m =>
            string.Equals(m.Id, catalogId, StringComparison.OrdinalIgnoreCase));
        if (mod != null)
        {
            return (mod.TryGetWorkshopUlong(), string.IsNullOrWhiteSpace(mod.NativeModId) ? null : mod.NativeModId);
        }
        if (catalogId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(catalogId.Substring("workshop:".Length).Trim(), out ulong wid))
        {
            return (wid, null);
        }
        return (0UL, catalogId);
    }

    private CatalogModEntry? FindCatalogModByNativeInfo(ulong publishedFileId, string? nativeModId)
    {
        if (!string.IsNullOrWhiteSpace(nativeModId))
        {
            CatalogModEntry? byNative = Catalog.Mods.FirstOrDefault(m =>
                string.Equals(m.NativeModId, nativeModId, StringComparison.OrdinalIgnoreCase));
            if (byNative != null)
            {
                return byNative;
            }
        }
        if (publishedFileId > 0UL)
        {
            return Catalog.Mods.FirstOrDefault(m => m.TryGetWorkshopUlong() == publishedFileId);
        }
        return null;
    }

    private void PersistLiveUgcStateAndManifest(Action<JsonObject> mutateState)
    {
        try
        {
            StandalonePaths.FillFallbacks();
            string statePath = StandalonePaths.EffectiveStatePath;
            JsonObject state = File.Exists(statePath)
                ? (StandaloneJsonHelper.TryParseJsonObjectFile(statePath) ?? new JsonObject())
                : new JsonObject();

            mutateState(state);
            StandaloneJsonHelper.AtomicWriteJson(statePath, state);

            // Keep deploy_manifest.json in sync so ScanAllMods sees live UGC toggles as already deployed
            string manifestPath = StandalonePaths.EffectiveManifestPath;
            JsonObject manifest = File.Exists(manifestPath)
                ? (StandaloneJsonHelper.TryParseJsonObjectFile(manifestPath) ?? new JsonObject())
                : new JsonObject();

            List<StandaloneModRecord> ugcMods = LiveScan?.Mods
                .Where(m => m.IsNativeUgc)
                .ToList() ?? new List<StandaloneModRecord>();

            if (ugcMods.Count > 0)
            {
                NativeRegistryPrefsPayload prefs = StandaloneFullDeployer.BuildNativeRegistryPrefsPayload(ugcMods, state);
                var disabledUgcMap = new JsonObject();
                JsonObject? enabledObj = state["enabled_mods"] as JsonObject;
                foreach (StandaloneModRecord uMod in ugcMods)
                {
                    bool want = enabledObj != null
                        ? StandaloneJsonHelper.GetBool(enabledObj, uMod.Id, uMod.Enabled)
                        : uMod.Enabled;
                    if (!want)
                    {
                        disabledUgcMap[uMod.Id] = uMod.NativeModId;
                    }
                }

                manifest["disabled_ugc_mods"] = disabledUgcMap;
                manifest["native_registry_prefs"] = new JsonObject
                {
                    ["enabled_entries_v2"] = StandaloneJsonHelper.ToJsonArray(prefs.EnabledEntriesV2),
                    ["mod_order_v1"] = StandaloneJsonHelper.ToJsonArray(prefs.ModOrderV1),
                    ["disabled_packages_v1"] = StandaloneJsonHelper.ToJsonArray(prefs.DisabledPackagesV1),
                };
                StandaloneJsonHelper.AtomicWriteJson(manifestPath, manifest);
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"PersistLiveUgcStateAndManifest skipped: {ex.Message}");
        }
    }

    public void PrepareModRemovalCleanup(CatalogModEntry mod)
    {
        if (mod == null || string.IsNullOrWhiteSpace(mod.Id))
        {
            return;
        }

        BumpMutationEpoch();
        _pendingModEnabled[mod.Id] = false;

        List<string> prio = GetEffectiveUgcPriority();
        if (prio.RemoveAll(id => string.Equals(id, mod.Id, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            _pendingUgcPriority = prio;
        }

        var keysToClean = new List<string>();
        foreach (var kv in _pendingUgcWinners)
        {
            if (string.Equals(kv.Value, mod.Id, StringComparison.OrdinalIgnoreCase))
            {
                keysToClean.Add(kv.Key);
            }
        }
        foreach (string k in keysToClean)
        {
            _pendingUgcWinners.Remove(k);
        }

        foreach (var kv in Catalog.PerNpcOverrides)
        {
            if (string.Equals(kv.Value, mod.Id, StringComparison.OrdinalIgnoreCase))
            {
                _pendingUgcWinners[kv.Key] = "";
            }
        }

        RefreshDerivedOverlapsAndConflictsInMemory();
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
    }

    public bool RemoveLocalModSafe(CatalogModEntry mod, out string message)
    {
        if (mod == null || string.IsNullOrWhiteSpace(mod.Id))
        {
            message = "无效的本地模组条目";
            return false;
        }

        StandalonePaths.FillFallbacks();
        bool ok = StandaloneFullDeployer.RemoveLocalModSafe(
            StandalonePaths,
            mod.Id,
            out message,
            gameCurrentlyRunning: true);
        if (ok)
        {
            BumpMutationEpoch();
            _pendingModEnabled.Remove(mod.Id);
            if (_pendingUgcPriority != null)
            {
                _pendingUgcPriority.RemoveAll(id => string.Equals(id, mod.Id, StringComparison.OrdinalIgnoreCase));
            }
            var staleKeys = _pendingUgcWinners
                .Where(kv => string.Equals(kv.Value, mod.Id, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            foreach (string k in staleKeys)
            {
                _pendingUgcWinners.Remove(k);
            }
            ReloadAll();
            TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
        }
        return ok;
    }

    public void RevertPendingChanges()
    {
        BumpMutationEpoch();
        _pendingModEnabled.Clear();
        _pendingUgcWinners.Clear();
        _pendingUgcPriority = null;
        _pendingProfileName = null;

        if (_wroteDraftPendingFile)
        {
            TryDeleteFile(Bridge.PendingOpsPath);
            TryDeleteFile(Path.Combine(Paths.ConfigPath, "FanChenModManager.pending_ops.json"));
            _wroteDraftPendingFile = false;
        }
        RefreshDerivedOverlapsAndConflictsInMemory();
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
    }

    // =========================================================================
    // 4D Conflict Diagnostics & Pure-C# 1-Click Auto-Fix
    // =========================================================================

    public List<StandaloneConflictRecord> GetActionableConflicts()
    {
        if (LiveScan != null)
        {
            return StandaloneConflictEngine.GetActionableConflicts(LiveScan.Conflicts);
        }

        var fallback = new List<StandaloneConflictRecord>();
        foreach (ConflictEntry c in GetLegacyCatalogActionableConflicts())
        {
            StandaloneAutoFix? af = c.AutoFix == null ? null : new StandaloneAutoFix
            {
                FixId = c.AutoFix.FixId,
                Kind = c.AutoFix.Kind,
                Label = c.AutoFix.Label,
                File = c.AutoFix.File,
                Section = c.AutoFix.Section,
                Key = c.AutoFix.Key,
                Value = c.AutoFix.Value,
                ModId = c.AutoFix.ModId,
            };
            fallback.Add(new StandaloneConflictRecord
            {
                Id = c.Id,
                Severity = c.Severity,
                Title = c.Title,
                Description = c.Description,
                AutoFix = af,
                AutoFixes = af != null ? new List<StandaloneAutoFix> { af } : new List<StandaloneAutoFix>(),
            });
        }
        return fallback;
    }

    public List<ConflictEntry> GetLegacyCatalogActionableConflicts()
    {
        return Catalog.Conflicts
            .Where(c =>
                !c.Id.StartsWith("ugc_overlap", StringComparison.OrdinalIgnoreCase) &&
                !c.Severity.Equals("info", StringComparison.OrdinalIgnoreCase) &&
                !(c.AutoFix != null &&
                  (c.AutoFix.Kind.Equals("navigate_overlaps", StringComparison.OrdinalIgnoreCase) ||
                   c.AutoFix.Kind.Equals("open_ugc_resolver", StringComparison.OrdinalIgnoreCase))))
            .ToList();
    }

    public bool IsLiveConflictResolved(StandaloneConflictRecord conflict)
    {
        if (conflict.AutoFix is { Kind: "set_cfg_value" } fix && !string.IsNullOrWhiteSpace(fix.File))
        {
            string cfgPath = Path.Combine(Paths.ConfigPath, Path.GetFileName(fix.File));
            if (BepInExCfgDocument.TryReadKey(cfgPath, fix.Section, fix.Key, out string liveVal))
            {
                return string.Equals(liveVal.Trim(), fix.Value.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
        if (conflict.AutoFix is { Kind: "disable_mod" } disFix)
        {
            List<string> toDisable = disFix.DisableModIds.Count > 0
                ? disFix.DisableModIds
                : (!string.IsNullOrWhiteSpace(disFix.ModId) ? new List<string> { disFix.ModId } : new List<string>());
            if (toDisable.Count > 0 && toDisable.All(id =>
                {
                    CatalogModEntry? m = Catalog.Mods.FirstOrDefault(x => x.Id == id);
                    return m != null && !GetEffectiveModEnabled(m);
                }))
            {
                return true;
            }
        }
        if (conflict.AutoFix is { Kind: "enable_mod" } enFix)
        {
            string targetId = !string.IsNullOrWhiteSpace(enFix.ModId)
                ? enFix.ModId
                : (enFix.Params.TryGetValue("mod_id", out string? pMid) ? pMid : "");
            if (!string.IsNullOrWhiteSpace(targetId))
            {
                CatalogModEntry? m = Catalog.Mods.FirstOrDefault(x => x.Id == targetId);
                if (m != null && GetEffectiveModEnabled(m))
                {
                    return true;
                }
            }
        }
        if (conflict.AffectedMods != null && conflict.AffectedMods.Count >= 2 &&
            (conflict.Category.Equals("mutual_exclusion", StringComparison.OrdinalIgnoreCase) ||
             conflict.Category.Equals("hotkey_collision", StringComparison.OrdinalIgnoreCase) ||
             conflict.Id.StartsWith("mutual_exclusion", StringComparison.OrdinalIgnoreCase) ||
             conflict.Id.StartsWith("hotkey:", StringComparison.OrdinalIgnoreCase)))
        {
            int stillEnabledCount = 0;
            foreach (string modId in conflict.AffectedMods)
            {
                CatalogModEntry? m = Catalog.Mods.FirstOrDefault(x =>
                    string.Equals(x.Id, modId, StringComparison.OrdinalIgnoreCase));
                if (m != null && GetEffectiveModEnabled(m))
                {
                    stillEnabledCount++;
                }
            }
            if (stillEnabledCount < 2)
            {
                return true;
            }
        }
        return false;
    }

    public bool IsConflictAlreadyResolvedOnDisk(ConflictEntry conflict)
    {
        if (conflict.AutoFix is { Kind: "set_cfg_value" } fix && !string.IsNullOrWhiteSpace(fix.File))
        {
            string cfgPath = Path.Combine(Paths.ConfigPath, Path.GetFileName(fix.File));
            if (BepInExCfgDocument.TryReadKey(cfgPath, fix.Section, fix.Key, out string liveVal))
            {
                return string.Equals(liveVal.Trim(), fix.Value.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
        if (conflict.AutoFix is { Kind: "disable_mod" } disFix && !string.IsNullOrWhiteSpace(disFix.ModId))
        {
            CatalogModEntry? mod = Catalog.Mods.FirstOrDefault(m => m.Id == disFix.ModId);
            if (mod != null && !GetEffectiveModEnabled(mod))
            {
                return true;
            }
        }
        return false;
    }

    public bool ExecuteStandaloneAutoFix(StandaloneAutoFix fix, out string message)
    {
        BumpMutationEpoch();
        if (fix.Kind.Equals("disable_mod", StringComparison.OrdinalIgnoreCase))
        {
            List<string> disableIds = fix.DisableModIds.Count > 0
                ? fix.DisableModIds
                : (!string.IsNullOrWhiteSpace(fix.ModId) ? new List<string> { fix.ModId } : new List<string>());

            int queued = 0;
            foreach (string id in disableIds)
            {
                CatalogModEntry? mod = Catalog.Mods.FirstOrDefault(m => m.Id == id);
                if (mod != null)
                {
                    SetModEnabledPending(mod, false);
                    queued++;
                }
            }
            if (!string.IsNullOrWhiteSpace(fix.KeepModId))
            {
                CatalogModEntry? keep = Catalog.Mods.FirstOrDefault(m => m.Id == fix.KeepModId);
                if (keep != null)
                {
                    SetModEnabledPending(keep, true);
                }
            }
            if (queued > 0)
            {
                message = "已将互斥冲突模组加入停用队列（点击底栏保存并重启后生效）";
                return true;
            }
        }

        if (fix.Kind.Equals("enable_mod", StringComparison.OrdinalIgnoreCase))
        {
            string targetId = !string.IsNullOrWhiteSpace(fix.ModId)
                ? fix.ModId
                : (fix.Params.TryGetValue("mod_id", out string? pMid) ? pMid : "");
            CatalogModEntry? targetMod = string.IsNullOrWhiteSpace(targetId)
                ? null
                : Catalog.Mods.FirstOrDefault(m => m.Id == targetId);
            if (targetMod != null)
            {
                SetModEnabledPending(targetMod, true);
                StandaloneConflictEngine.ExecuteAutoFix(StandalonePaths, fix, out _, gameCurrentlyRunning: true);
                message = $"已将前置模组「{targetMod.Name}」加入启用队列（点击底栏保存并重启后生效）";
                return true;
            }
        }

        bool ok = StandaloneConflictEngine.ExecuteAutoFix(StandalonePaths, fix, out message, gameCurrentlyRunning: true);
        if (ok)
        {
            ReloadAll();
        }
        return ok;
    }

    public BepInExLogSummary ReadBepInExLogSummary(int maxHighlightLines = 80)
    {
        string logPath;
        try
        {
            logPath = Path.Combine(Paths.BepInExRootPath, "LogOutput.log");
        }
        catch
        {
            return new BepInExLogSummary { Exists = false };
        }
        return ReadBepInExLogSummaryFromFile(logPath, maxHighlightLines);
    }

    /// <summary>
    /// Reads only the last 256 KB tail of LogOutput.log using FileStream.Seek so 20-100 MB logs never freeze the main thread.
    /// </summary>
    public static BepInExLogSummary ReadBepInExLogSummaryFromFile(string logPath, int maxHighlightLines = 80)
    {
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
        {
            return new BepInExLogSummary { Exists = false };
        }

        try
        {
            var tailLines = new List<string>();
            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bool truncatedHead = false;
                if (fs.Length > MaxLogTailReadBytes)
                {
                    fs.Seek(-MaxLogTailReadBytes, SeekOrigin.End);
                    truncatedHead = true;
                }

                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: !truncatedHead);
                if (truncatedHead)
                {
                    // Drop partial first line at seek boundary
                    _ = sr.ReadLine();
                }

                while (sr.ReadLine() is { } line)
                {
                    tailLines.Add(line);
                }
            }

            int errCount = 0;
            int warnCount = 0;
            var errAndWarnLines = new List<string>();

            foreach (string line in tailLines)
            {
                if (line.Contains("[Error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("[Fatal", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Exception", StringComparison.OrdinalIgnoreCase))
                {
                    errCount++;
                    errAndWarnLines.Add(SteamWorkshopService.SanitizeForInGameFont(line));
                }
                else if (line.Contains("[Warning", StringComparison.OrdinalIgnoreCase))
                {
                    warnCount++;
                }
            }

            List<string> highlights = errAndWarnLines.Count > 0
                ? errAndWarnLines.TakeLast(maxHighlightLines).ToList()
                : tailLines.TakeLast(Math.Min(45, maxHighlightLines)).Select(SteamWorkshopService.SanitizeForInGameFont).ToList();

            return new BepInExLogSummary
            {
                Exists = true,
                TotalLines = tailLines.Count,
                ErrorCount = errCount,
                WarningCount = warnCount,
                HighlightLines = highlights,
            };
        }
        catch
        {
            return new BepInExLogSummary { Exists = false };
        }
    }

    // =========================================================================
    // AI Config & Save Snapshot Vault Operations
    // =========================================================================

    public StandaloneAiSettingsSnapshot ReadAiSettings() =>
        StandaloneSaveAndAiService.ReadAiSettings(StandalonePaths);

    public IReadOnlyList<StandaloneAiModelOption> GetAiModelsCatalog() =>
        StandaloneSaveAndAiService.GetModelsCatalog();

    public IReadOnlyList<StandaloneAiProviderPreset> GetAiProviderPresets() =>
        StandaloneSaveAndAiService.GetProviderPresets();

    public StandaloneAiProviderPreset GetAiProviderPreset(string? providerId) =>
        StandaloneSaveAndAiService.GetProviderPreset(providerId);

    public string DetectAiProvider(string? baseUrl, string? modelName) =>
        StandaloneSaveAndAiService.DetectProvider(baseUrl, modelName);

    public IReadOnlyList<StandaloneReasoningEffortOption> GetReasoningEffortCatalog() =>
        StandaloneSaveAndAiService.GetReasoningEffortOptions();

    public bool TryReloadGameAiSettingsLive(out string detail)
    {
        bool ok = NativeGameBridgeService.ReloadGameAiSettingsLive(out detail);
        LastAiHotReloaded = ok;
        return ok;
    }

    public StandaloneAiSettingsSnapshot SwitchAiProviderPreset(string providerId, string? model = null)
    {
        StandaloneAiSettingsSnapshot snap = StandaloneSaveAndAiService.SwitchProviderPreset(
            StandalonePaths,
            providerId,
            model: model);
        TryReloadGameAiSettingsLive(out _);
        RefreshLiveContractsAndConfigs();
        return snap;
    }

    public StandaloneAiSettingsSnapshot SaveProviderApiKey(string providerId, string rawApiKey)
    {
        StandaloneAiSettingsSnapshot snap = StandaloneSaveAndAiService.SaveProviderApiKey(
            StandalonePaths,
            providerId,
            rawApiKey);
        TryReloadGameAiSettingsLive(out _);
        RefreshLiveContractsAndConfigs();
        return snap;
    }

    public StandaloneAiSettingsSnapshot ApplyAiModelAndEffort(
        string? model = null,
        string? reasoningEffort = null,
        bool? disableThinking = null)
    {
        StandaloneAiSettingsSnapshot snap = StandaloneSaveAndAiService.UpdateAiSettings(
            StandalonePaths,
            model: model,
            apiKey: null,
            reasoningEffort: reasoningEffort,
            trimUrl: true,
            disableThinking: disableThinking);
        TryReloadGameAiSettingsLive(out _);
        RefreshLiveContractsAndConfigs();
        return snap;
    }

    public Task<StandaloneAiTestResult> TestAiConnectionAsync(CancellationToken cancellationToken = default) =>
        StandaloneSaveAndAiService.TestAiConnectionAsync(
            StandalonePaths,
            timeoutSeconds: 15,
            cancellationToken: cancellationToken);

    public Task<StandaloneAiModelsFetchResult> FetchAvailableAiModelsAsync(CancellationToken cancellationToken = default) =>
        StandaloneSaveAndAiService.FetchAvailableModelsAsync(
            StandalonePaths,
            timeoutSeconds: 10,
            cancellationToken: cancellationToken);

    public async Task<bool> ProbeLocalAiGatewayOnceAsync(int timeoutMs = 450)
    {
        int gwPort = ExtractPort(Bridge.AiGatewayUrl, 18765);
        bool online = await ProbeLocalTcpAsync(gwPort, timeoutMs).ConfigureAwait(false);
        IsAiGatewayOnline = online;
        return online;
    }

    public bool OpenExternalModsFolder(out string feedback)
    {
        try
        {
            StandalonePaths.FillFallbacks();
            string localModsDir = Path.Combine(StandalonePaths.EffectiveManagerDataDir, "local_mods");
            Directory.CreateDirectory(localModsDir);
            OpenFolderInExplorer(localModsDir);
            feedback = "已打开外部模组目录：把下载的 .zip 或文件夹放进去，再点右上角刷新即可自动纳管";
            return true;
        }
        catch (Exception ex)
        {
            feedback = $"打开外部模组目录失败：{ex.Message}";
            return false;
        }
    }

    public ShareCodeExportResult ExportProfileShareCode(bool includeCfgOverrides = false)
    {
        StandalonePaths.FillFallbacks();
        return StandaloneShareCode.ExportShareCode(
            StandalonePaths,
            profileName: EffectiveActiveProfile,
            includeCfgOverrides: includeCfgOverrides);
    }

    public ShareCodePreflightReport EvaluateShareCodePreflight(
        ShareCodePayload payload,
        IReadOnlyDictionary<ulong, WorkshopPreflightRemoteInfo>? remoteDetails = null,
        Func<ulong, bool>? isSubscribedInSteam = null)
    {
        StandalonePaths.FillFallbacks();
        return StandaloneShareCode.EvaluatePreflight(
            StandalonePaths,
            payload,
            remoteDetails,
            isSubscribedInSteam);
    }

    public ShareCodeImportResult ApplyImportedShareCode(
        ShareCodePayload payload,
        bool applyCfgOverrides = false,
        string? profileNameOverride = null,
        IReadOnlyDictionary<ulong, WorkshopPreflightRemoteInfo>? remoteDetails = null,
        Func<ulong, bool>? isSubscribedInSteam = null)
    {
        StandalonePaths.FillFallbacks();
        ShareCodeImportResult res = StandaloneShareCode.ApplyImportedShareCode(
            StandalonePaths,
            payload,
            applyCfgOverrides: applyCfgOverrides,
            profileNameOverride: profileNameOverride,
            remoteDetails: remoteDetails,
            isSubscribedInSteam: isSubscribedInSteam);
        if (res.Ok)
        {
            BumpMutationEpoch();
            _pendingProfileName = res.ProfileName;
            ReloadAll();
            CatalogProfileEntry? importedProf = Catalog.Profiles.FirstOrDefault(p =>
                string.Equals(p.Name, res.ProfileName, StringComparison.Ordinal));
            if (importedProf != null)
            {
                ApplyProfilePending(importedProf);
            }
            TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
        }
        return res;
    }

    public bool TryConsumeInteropRebuiltNotice(out InteropRebuiltNotice? notice)
    {
        StandalonePaths.FillFallbacks();
        return StandaloneFullDeployer.TryConsumeInteropRebuiltNotice(StandalonePaths, out notice);
    }

    public StandaloneAiSettingsSnapshot SyncAiEndpointToLocalGateway(string? model = null)
    {
        StandaloneAiSettingsSnapshot snap = StandaloneSaveAndAiService.SyncToLocalGateway(StandalonePaths, model: model);
        TryReloadGameAiSettingsLive(out _);
        RefreshLiveContractsAndConfigs();
        return snap;
    }

    public StandaloneAiSettingsSnapshot ApplyRecommendedAiTimeout90s()
    {
        StandaloneAiSettingsSnapshot snap = StandaloneSaveAndAiService.ApplyRecommendedTimeout90s(StandalonePaths);
        TryReloadGameAiSettingsLive(out _);
        RefreshLiveContractsAndConfigs();
        return snap;
    }

    public bool TryStartLocalAiGateway(out string message)
    {
        bool ok = StandaloneSaveAndAiService.TryStartBackgroundGateway(StandalonePaths, out message);
        TriggerAsyncPortProbes();
        return ok;
    }

    public List<StandaloneBackupInfo> ListSaveBackups() =>
        StandaloneSaveAndAiService.ListBackups(StandalonePaths);

    public bool CreateSaveBackupNow(string note, out string message)
    {
        StandaloneBackupResult res = StandaloneSaveAndAiService.CreateBackup(
            StandalonePaths,
            note: note,
            profileName: EffectiveActiveProfile,
            autoCreated: false,
            allowWhileGameRunning: true);
        message = SteamWorkshopService.SanitizeForInGameFont(res.Message);
        return res.Ok;
    }

    public bool DeleteSaveBackup(string backupIdOrZipPath, out string message) =>
        StandaloneSaveAndAiService.DeleteBackup(StandalonePaths, backupIdOrZipPath, out message);

    public bool RestoreSaveBackupAndRestart(string backupIdOrZipPath, out string message)
    {
        string bridgeFile = EnsureLocalBridgeFileExists();
        if (!SpawnDetachedRestartHelper(bridgeFile, new[] { "--restore-backup", backupIdOrZipPath }, out message))
        {
            return false;
        }
        RequestCleanGameExit();
        message = "正在安全退出游戏并还原所选存档快照...";
        return true;
    }

    public bool RescueToVanillaAndRestart(out string message)
    {
        string bridgeFile = EnsureLocalBridgeFileExists();
        if (!SpawnDetachedRestartHelper(bridgeFile, new[] { "--rescue-vanilla" }, out message))
        {
            return false;
        }
        RequestCleanGameExit();
        message = "正在安全退出游戏并还原纯净原版环境...";
        return true;
    }

    /// <summary>
    /// Safely uninstalls FanChenModManager itself while preserving player saves, BepInEx base, and all other mods:
    /// 1. Optionally triggers Steam Workshop unsubscribe for 3863786193;
    /// 2. Persists enable_ingame_ui = false in manager_state.json if present;
    /// 3. Copies FanChenRestartHelper to %TEMP%\FanChenSelfUninstall_&lt;pid&gt;\ so it holds ZERO locks on BepInEx\cache;
    /// 4. Launches the temp helper with --uninstall-self --game-dir &lt;dir&gt; --wait-pid &lt;pid&gt; [--cleanup-cfg] [--relaunch];
    /// 5. Gracefully exits WorldApart.exe via RequestCleanGameExit().
    /// </summary>
    public bool LaunchSelfUninstall(
        bool cleanupCfg,
        bool unsubscribeWorkshop,
        bool relaunchGame,
        out string message)
    {
        message = "";

        string gameDir = ResolveSelfUninstallGameDir();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            message = "未定位到游戏根目录，请手动双击 BepInEx 目录下的「卸载凡尘模组盒子.bat」完成卸载";
            return false;
        }

        string? helperDir = FindRestartHelperDirectory();
        if (string.IsNullOrWhiteSpace(helperDir))
        {
            message = "未定位到卸载助手组件 (FanChenRestartHelper)，请先关闭游戏后双击「卸载凡尘模组盒子.bat」完成卸载";
            return false;
        }

        if (unsubscribeWorkshop)
        {
            SteamWorkshopService.Instance.TryUnsubscribeSelfWorkshopItem(out _);
        }

        TryDisableInGameUiInStateFileSafe();

        string tempHelperDir;
        try
        {
            tempHelperDir = CopyHelperDirectoryToTempForSelfUninstall(helperDir!);
        }
        catch (Exception ex)
        {
            message = $"准备临时卸载助手失败：{ex.Message}";
            Plugin.LogSource?.LogWarning($"[InGameStateStore] LaunchSelfUninstall temp copy failed: {ex.Message}");
            return false;
        }

        string tempHelperDll = Path.Combine(tempHelperDir, "FanChenRestartHelper.dll");
        string tempHelperExe = Path.Combine(tempHelperDir, "FanChenRestartHelper.exe");
        string bundledDotnet = Path.Combine(gameDir, "dotnet", "dotnet.exe");

        try
        {
            ProcessStartInfo? psi = null;
            if (File.Exists(bundledDotnet) && File.Exists(tempHelperDll))
            {
                psi = new ProcessStartInfo
                {
                    FileName = bundledDotnet,
                    WorkingDirectory = tempHelperDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(tempHelperDll);
            }
            else if (File.Exists(tempHelperExe))
            {
                psi = new ProcessStartInfo
                {
                    FileName = tempHelperExe,
                    WorkingDirectory = tempHelperDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
            }

            if (psi == null)
            {
                message = "临时卸载助手缺少可执行文件，请手动双击「卸载凡尘模组盒子.bat」";
                return false;
            }

            psi.ArgumentList.Add("--uninstall-self");
            psi.ArgumentList.Add("--game-dir");
            psi.ArgumentList.Add(gameDir);
            string appDataDir = !string.IsNullOrWhiteSpace(StandalonePaths.AppDataDir)
                ? StandalonePaths.AppDataDir
                : Bridge.AppDataDir;
            if (!string.IsNullOrWhiteSpace(appDataDir))
            {
                psi.ArgumentList.Add("--appdata-dir");
                psi.ArgumentList.Add(appDataDir);
            }
            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            if (cleanupCfg)
            {
                psi.ArgumentList.Add("--cleanup-cfg");
            }
            if (relaunchGame)
            {
                psi.ArgumentList.Add("--relaunch");
            }

            Process? started = Process.Start(psi);
            if (started == null)
            {
                message = "启动临时卸载助手进程失败";
                return false;
            }

            RequestCleanGameExit();
            message = relaunchGame
                ? "已启动安全自卸助手，正在退出游戏彻底清理盒子组件并重新启动纯游戏..."
                : "已启动安全自卸助手，正在退出游戏彻底清理盒子组件（保留存档、底座与其他模组）...";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动安全卸载助手失败：{ex.Message}";
            Plugin.LogSource?.LogWarning($"[InGameStateStore] LaunchSelfUninstall spawn failed: {ex.Message}");
            return false;
        }
    }

    private string ResolveSelfUninstallGameDir()
    {
        if (!string.IsNullOrWhiteSpace(StandalonePaths.GameDir) && Directory.Exists(StandalonePaths.GameDir))
        {
            return StandalonePaths.GameDir;
        }
        if (!string.IsNullOrWhiteSpace(Bridge.GameDir) && Directory.Exists(Bridge.GameDir))
        {
            return Bridge.GameDir;
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(Paths.GameRootPath) && Directory.Exists(Paths.GameRootPath))
            {
                return Paths.GameRootPath;
            }
        }
        catch
        {
            // Offline test fallback
        }
        return "";
    }

    private void TryDisableInGameUiInStateFileSafe()
    {
        try
        {
            StandalonePaths.FillFallbacks();
            string statePath = StandalonePaths.EffectiveStatePath;
            if (string.IsNullOrWhiteSpace(statePath) || !File.Exists(statePath))
            {
                return;
            }

            JsonObject? state = StandaloneJsonHelper.TryParseJsonObjectFile(statePath);
            if (state == null)
            {
                return;
            }

            state["enable_ingame_ui"] = false;
            StandaloneJsonHelper.AtomicWriteJson(statePath, state);
        }
        catch
        {
            // Best-effort state sync before self-uninstall
        }
    }

    private static string CopyHelperDirectoryToTempForSelfUninstall(string sourceHelperDir)
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"FanChenSelfUninstall_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        foreach (string srcFile in Directory.EnumerateFiles(sourceHelperDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(srcFile);
            string dstFile = Path.Combine(tempDir, name);
            File.Copy(srcFile, dstFile, overwrite: true);
        }

        return tempDir;
    }

    // =========================================================================
    // .cfg Discovery, Pending Queue Serialization, & RestartHelper Spawning
    // =========================================================================

    public List<(string FilePath, string FriendlyTitle)> ListAvailableCfgFiles()
    {
        var list = new List<(string FilePath, string FriendlyTitle)>();
        if (!Directory.Exists(Paths.ConfigPath))
        {
            return list;
        }

        var cfgToModName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["com.fanchen.modmanager.ingame.cfg"] = "凡尘模组盒子 (游戏内界面)",
            ["BepInEx.cfg"] = "运行底座基础配置",
        };

        foreach (CatalogModEntry mod in Catalog.Mods)
        {
            foreach (string c in mod.CfgFiles)
            {
                cfgToModName[c] = mod.Name;
            }
            if (!string.IsNullOrWhiteSpace(mod.BepInExGuid))
            {
                cfgToModName[$"{mod.BepInExGuid}.cfg"] = mod.Name;
            }
        }

        foreach (string file in Directory.GetFiles(Paths.ConfigPath, "*.cfg").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            string fname = Path.GetFileName(file);
            if (!cfgToModName.TryGetValue(fname, out string? friendly))
            {
                string stem = Path.GetFileNameWithoutExtension(fname);
                CatalogModEntry? matched = Catalog.Mods.FirstOrDefault(m =>
                    m.PluginDirs.Any(p => stem.Contains(p, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(m.RuleId) && stem.Contains(m.RuleId, StringComparison.OrdinalIgnoreCase)));
                friendly = matched != null ? matched.Name : stem;
            }
            list.Add((file, $"{friendly} ({fname})"));
        }

        return list;
    }

    public bool WritePendingOpsQueueToDisk(string reason, out string message)
    {
        try
        {
            var opsArray = new JsonArray();

            if (!string.IsNullOrWhiteSpace(_pendingProfileName))
            {
                opsArray.Add(new JsonObject
                {
                    ["op"] = "apply_profile",
                    ["profile_name"] = _pendingProfileName,
                });
            }

            foreach (CatalogModEntry mod in Catalog.Mods)
            {
                if (!mod.IsCodeMod && !mod.IsNativeUgc)
                {
                    continue;
                }
                bool want = GetEffectiveModEnabled(mod);
                if (want != mod.Deployed || _pendingModEnabled.ContainsKey(mod.Id))
                {
                    var pdirs = new JsonArray();
                    foreach (string pd in mod.PluginDirs)
                    {
                        pdirs.Add(pd);
                    }

                    opsArray.Add(new JsonObject
                    {
                        ["op"] = "set_mod_enabled",
                        ["mod_id"] = mod.Id,
                        ["enabled"] = want,
                        ["mod_type"] = mod.ModType,
                        ["requires_full_deploy"] = mod.RequiresFullDeploy,
                        ["plugin_dirs"] = pdirs,
                        ["source_path"] = mod.SourcePath,
                    });
                }
            }

            if (_pendingUgcPriority != null)
            {
                var prioArr = new JsonArray();
                foreach (string id in _pendingUgcPriority)
                {
                    prioArr.Add(id);
                }
                opsArray.Add(new JsonObject
                {
                    ["op"] = "set_ugc_priority",
                    ["priority_order"] = prioArr,
                });
            }

            foreach (var kv in _pendingUgcWinners)
            {
                opsArray.Add(new JsonObject
                {
                    ["op"] = "set_ugc_winner",
                    ["target_key"] = kv.Key,
                    ["winner_mod_id"] = kv.Value,
                });
            }

            var payload = new JsonObject
            {
                ["schema_version"] = 2,
                ["created_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                ["source"] = "ingame_title_ui",
                ["reason"] = reason,
                ["operations"] = opsArray,
            };

            string localMirror = Path.Combine(Paths.ConfigPath, "FanChenModManager.pending_ops.json");
            AtomicWriteJson(localMirror, payload);

            string effectivePending = StandalonePaths.EffectivePendingOpsPath;
            if (!string.IsNullOrWhiteSpace(effectivePending))
            {
                AtomicWriteJson(effectivePending, payload);
            }

            EnsureLocalBridgeFileExists();
            _wroteDraftPendingFile = true;
            message = $"已保存 {opsArray.Count} 项变更至启动生效队列";
            return true;
        }
        catch (Exception ex)
        {
            message = $"保存待执行队列失败：{ex.Message}";
            return false;
        }
    }

    public bool SaveQueueAndRestartGame(out string message)
    {
        if (!WritePendingOpsQueueToDisk("ingame_save_and_restart", out message))
        {
            return false;
        }

        string bridgeFile = EnsureLocalBridgeFileExists();
        SpawnDetachedRestartHelper(bridgeFile, Array.Empty<string>(), out _);

        RequestCleanGameExit();
        message = "正在保存并安全重启游戏...";
        return true;
    }

    private bool SpawnDetachedRestartHelper(string bridgeFile, IReadOnlyList<string> extraArgs, out string error)
    {
        error = "";
        string? helperDir = FindRestartHelperDirectory();
        if (string.IsNullOrWhiteSpace(helperDir))
        {
            error = "未定位到重启助手组件 (FanChenRestartHelper)，请先在桌面端执行一次应用变更";
            return false;
        }

        string helperDll = Path.Combine(helperDir, "FanChenRestartHelper.dll");
        string helperExe = Path.Combine(helperDir, "FanChenRestartHelper.exe");
        string bundledDotnet = Path.Combine(Paths.GameRootPath, "dotnet", "dotnet.exe");
        int currentPid = Environment.ProcessId;
        string appId = string.IsNullOrWhiteSpace(Bridge.SteamAppId) ? "4209920" : Bridge.SteamAppId;

        try
        {
            ProcessStartInfo? psi = null;
            if (File.Exists(bundledDotnet) && File.Exists(helperDll))
            {
                psi = new ProcessStartInfo
                {
                    FileName = bundledDotnet,
                    WorkingDirectory = helperDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(helperDll);
            }
            else if (File.Exists(helperExe))
            {
                psi = new ProcessStartInfo
                {
                    FileName = helperExe,
                    WorkingDirectory = helperDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
            }

            if (psi == null)
            {
                error = "未找到可用的重启助手可执行文件";
                return false;
            }

            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(currentPid.ToString());
            psi.ArgumentList.Add("--bridge");
            psi.ArgumentList.Add(bridgeFile);
            psi.ArgumentList.Add("--relaunch-appid");
            psi.ArgumentList.Add(appId);
            foreach (string extra in extraArgs)
            {
                psi.ArgumentList.Add(extra);
            }

            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = $"启动重启助手失败：{ex.Message}";
            Plugin.LogSource?.LogWarning(error);
            return false;
        }
    }

    private static void RequestCleanGameExit()
    {
        try
        {
            Type? a1MainType = SafeReflection.FindType("Game.A1Main", "Game");
            if (a1MainType != null)
            {
                PropertyInfo? instProp = a1MainType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object? inst = instProp?.GetValue(null);
                if (inst != null)
                {
                    MethodInfo? quitMethod = a1MainType.GetMethod("RequestQuit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    quitMethod?.Invoke(inst, null);
                }
            }
        }
        catch
        {
            // Fall through to Unity Application.Quit()
        }

        Application.Quit();
    }

    private string? FindRestartHelperDirectory()
    {
        string?[] candidates =
        {
            Bridge.RestartHelperDir,
            StandalonePaths.RestartHelperDir,
            Path.Combine(Paths.BepInExRootPath, "cache", "FanChenRestartHelper"),
            !string.IsNullOrWhiteSpace(Bridge.ManagerRoot)
                ? Path.Combine(Bridge.ManagerRoot, "fanchen_mm", "prebuilt", "helper")
                : null,
        };

        foreach (string? dir in candidates)
        {
            if (!string.IsNullOrWhiteSpace(dir) &&
                Directory.Exists(dir) &&
                (File.Exists(Path.Combine(dir, "FanChenRestartHelper.dll")) ||
                 File.Exists(Path.Combine(dir, "FanChenRestartHelper.exe"))))
            {
                return dir;
            }
        }
        return null;
    }

    private string EnsureLocalBridgeFileExists()
    {
        string path = !string.IsNullOrWhiteSpace(Bridge.BridgeFilePath)
            ? Bridge.BridgeFilePath
            : Path.Combine(Paths.ConfigPath, "FanChenModManager.bridge.json");

        if (!File.Exists(path))
        {
            StandaloneFullDeployer.WriteBridgeConfig(StandalonePaths);
        }
        if (!File.Exists(path))
        {
            var obj = new JsonObject
            {
                ["schema_version"] = 1,
                ["updated_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                ["steam_app_id"] = Bridge.SteamAppId,
                ["game_dir"] = Bridge.GameDir,
                ["workshop_dir"] = Bridge.WorkshopDir,
                ["appdata_dir"] = Bridge.AppDataDir,
                ["manager_data_dir"] = StandalonePaths.EffectiveManagerDataDir,
                ["web_panel_url"] = Bridge.WebPanelUrl,
                ["ai_gateway_url"] = Bridge.AiGatewayUrl,
            };
            AtomicWriteJson(path, obj);
        }
        return path;
    }

    public void OpenDesktopManager(out string feedback)
    {
        string url = string.IsNullOrWhiteSpace(Bridge.WebPanelUrl) ? "http://127.0.0.1:18760" : Bridge.WebPanelUrl;
        if (IsDesktopPanelOnline)
        {
            OpenUrlOrFile(url);
            feedback = "已在浏览器打开凡尘模组盒子桌面端";
            return;
        }

        if (!string.IsNullOrWhiteSpace(Bridge.PythonExe) &&
            !string.IsNullOrWhiteSpace(Bridge.AppPy) &&
            File.Exists(Bridge.AppPy) &&
            (!Path.IsPathRooted(Bridge.PythonExe) || File.Exists(Bridge.PythonExe)))
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Bridge.PythonExe,
                    WorkingDirectory = !string.IsNullOrWhiteSpace(Bridge.ManagerRoot) && Directory.Exists(Bridge.ManagerRoot)
                        ? Bridge.ManagerRoot
                        : (Path.GetDirectoryName(Bridge.AppPy) ?? Paths.GameRootPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(Bridge.AppPy);
                psi.ArgumentList.Add("--parent-pid");
                psi.ArgumentList.Add(Environment.ProcessId.ToString());
                Process.Start(psi);
                feedback = "正在后台拉起凡尘模组盒子桌面端并打开浏览器（退出游戏后将自动清理后台进程）...";
                TriggerAsyncPortProbes();
                return;
            }
            catch (Exception ex)
            {
                feedback = $"启动桌面端失败：{ex.Message}";
                return;
            }
        }

        OpenUrlOrFile(url);
        feedback = $"已尝试在浏览器打开 {url}";
    }

    public void OpenMemoryConsole(out string feedback)
    {
        OpenUrlOrFile("http://127.0.0.1:8848");
        feedback = "已在浏览器打开记忆增强控制台 (:8848)";
    }

    public static void OpenFolderInExplorer(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Path.GetFullPath(folderPath)}\"")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // Ignore shell open error
        }
    }

    public static void OpenUrlOrFile(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // Ignore shell open error
        }
    }

    public void TriggerAsyncPortProbes()
    {
        if (Interlocked.Exchange(ref _probeInFlight, 1) != 0)
        {
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                int gwPort = ExtractPort(Bridge.AiGatewayUrl, 18765);
                int webPort = ExtractPort(Bridge.WebPanelUrl, 18760);

                bool gw = await ProbeLocalTcpAsync(gwPort, 350).ConfigureAwait(false);
                bool web = await ProbeLocalTcpAsync(webPort, 350).ConfigureAwait(false);
                bool mem = await ProbeLocalTcpAsync(8848, 350).ConfigureAwait(false);

                IsAiGatewayOnline = gw;
                IsDesktopPanelOnline = web;
                IsMemoryConsoleOnline = mem;
            }
            finally
            {
                Interlocked.Exchange(ref _probeInFlight, 0);
            }
        });
    }

    private static int ExtractPort(string? url, int fallbackPort)
    {
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Port > 0)
        {
            return uri.Port;
        }
        return fallbackPort;
    }

    private static async Task<bool> ProbeLocalTcpAsync(int port, int timeoutMs)
    {
        try
        {
            using var client = new TcpClient();
            Task connectTask = client.ConnectAsync("127.0.0.1", port);
            Task completed = await Task.WhenAny(connectTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
            return completed == connectTask && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static StandalonePaths BuildStandalonePaths(BridgeConfig bridge)
    {
        if (!string.IsNullOrWhiteSpace(bridge.BridgeFilePath) && File.Exists(bridge.BridgeFilePath))
        {
            StandalonePaths p = StandalonePaths.FromBridgeFile(bridge.BridgeFilePath);
            if (string.IsNullOrWhiteSpace(p.GameDir)) p.GameDir = bridge.GameDir;
            if (string.IsNullOrWhiteSpace(p.WorkshopDir) && !string.IsNullOrWhiteSpace(bridge.WorkshopDir)) p.WorkshopDir = bridge.WorkshopDir;
            if (string.IsNullOrWhiteSpace(p.AppDataDir) && !string.IsNullOrWhiteSpace(bridge.AppDataDir)) p.AppDataDir = bridge.AppDataDir;
            p.FillFallbacks();
            return p;
        }

        return StandalonePaths.FromGameRoot(
            gameRootPath: bridge.GameDir,
            appDataDir: bridge.AppDataDir,
            workshopDir: bridge.WorkshopDir,
            managerRoot: bridge.ManagerRoot,
            managerDataDir: bridge.ManagerDataDir);
    }

    private CatalogSnapshot ScanLiveCatalogWithFallback(StandalonePaths sp, BridgeConfig bridge)
    {
        try
        {
            StandaloneFullScanSnapshot live = StandaloneModScanner.ScanFullCatalogSnapshot(sp);
            LiveScan = live;
            return MapStandaloneSnapshotToCatalog(live);
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"StandaloneModScanner fallback to JSON snapshot: {ex.Message}");
            LiveScan = null;
        }

        return LoadFallbackCatalogFromDisk(sp, bridge);
    }

    private static CatalogSnapshot LoadFallbackCatalogFromDisk(StandalonePaths sp, BridgeConfig bridge)
    {
        string? configCatalogPath = null;
        try
        {
            configCatalogPath = Path.Combine(Paths.ConfigPath, "FanChenModManager.catalog.json");
        }
        catch
        {
            // Headless unit test fallback
        }

        string?[] candidates =
        {
            bridge.CatalogPath,
            sp.EffectiveCatalogPath,
            configCatalogPath,
        };

        foreach (string? path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                CatalogSnapshot? parsed = TryParseCatalogFile(path);
                if (parsed != null)
                {
                    return parsed;
                }
            }
        }

        return new CatalogSnapshot
        {
            ActiveProfile = "默认方案",
            Profiles = { new CatalogProfileEntry { Name = "纯净原版", Builtin = true } },
        };
    }

    private static CatalogSnapshot MapStandaloneSnapshotToCatalog(StandaloneFullScanSnapshot live)
    {
        var snap = new CatalogSnapshot
        {
            ActiveProfile = string.IsNullOrWhiteSpace(live.ActiveProfile) ? "默认方案" : live.ActiveProfile,
        };

        foreach (StandaloneProfileRecord p in live.Profiles)
        {
            snap.Profiles.Add(new CatalogProfileEntry
            {
                Name = p.Name,
                Builtin = p.Builtin,
                EnabledIds = new List<string>(p.EnabledIds),
            });
        }

        if (snap.Profiles.Count == 0)
        {
            snap.Profiles.Add(new CatalogProfileEntry { Name = "纯净原版", Builtin = true });
        }

        foreach (StandaloneModRecord m in live.Mods)
        {
            var entry = new CatalogModEntry
            {
                Id = m.Id,
                Source = string.IsNullOrWhiteSpace(m.Source)
                    ? (m.Id.StartsWith("local:", StringComparison.OrdinalIgnoreCase) ? "local" : "workshop")
                    : m.Source,
                WorkshopId = m.WorkshopId,
                RuleId = m.RuleId,
                BepInExGuid = m.BepInExGuid,
                NativeModId = m.NativeModId ?? "",
                Name = WorkshopFormatting.SanitizeExternalUgcText(m.Name),
                ModType = m.ModType,
                CategoryLabel = m.CategoryLabel,
                UgcSubtypes = m.UgcSubtypes != null ? new List<string>(m.UgcSubtypes) : new List<string>(),
                AffectsSave = m.AffectsSave,
                ArchivePasswordHint = m.ArchivePasswordHint,
                Version = string.IsNullOrWhiteSpace(m.Version) ? "1.0.0" : m.Version,
                Author = WorkshopFormatting.SanitizeExternalUgcText(m.Author),
                Summary = WorkshopFormatting.SanitizeExternalUgcText(m.Summary),
                Enabled = m.Enabled,
                Deployed = m.Deployed,
                RequiresFullDeploy = m.RequiresFullDeploy,
                SourcePath = m.SourcePath,
                CoverFile = m.CoverFile,
                CoverUrl = m.CoverUrl,
                SizeBytes = m.SizeBytes,
                PluginDirs = new List<string>(m.PluginDirs),
                CfgFiles = new List<string>(m.CfgFiles),
                Hotkeys = new List<string>(m.Hotkeys),
                WebConsoles = m.CompanionActions
                    .Where(a => !string.IsNullOrWhiteSpace(a.Url))
                    .Select(a => a.Url!)
                    .ToList(),
            };

            foreach (StandaloneNpcSlotItem npc in m.NpcItems)
            {
                entry.NpcItems.Add(new ModNpcPreviewItem
                {
                    SpaceId = npc.SpaceId,
                    NpcId = npc.NpcId,
                    DisplayName = WorkshopFormatting.SanitizeExternalUgcText(npc.DisplayName),
                    PortraitFile = npc.PortraitFile,
                });
            }

            snap.Mods.Add(entry);
        }

        snap.PriorityOrder = new List<string>(live.UgcOverlaps.PriorityOrder);
        foreach (var kv in live.UgcOverlaps.PerNpcOverrides)
        {
            snap.PerNpcOverrides[kv.Key] = kv.Value;
        }

        foreach (StandaloneUgcOverlap ov in live.UgcOverlaps.Overlaps)
        {
            var ovEntry = new UgcOverlapEntry
            {
                TargetKey = ov.TargetKey,
                DisplayName = SteamWorkshopService.SanitizeForInGameFont(ov.DisplayName),
                SpaceId = ov.SpaceId,
                EffectiveWinnerModId = ov.EffectiveWinnerModId,
            };
            foreach (StandaloneUgcCandidate c in ov.Candidates)
            {
                ovEntry.Candidates.Add(new UgcCandidateEntry
                {
                    ModId = c.ModId,
                    ModName = SteamWorkshopService.SanitizeForInGameFont(c.ModName),
                    PortraitFile = c.PortraitFile,
                });
            }
            snap.Overlaps.Add(ovEntry);
        }

        foreach (StandaloneConflictRecord c in live.Conflicts)
        {
            ConflictAutoFixEntry? af = c.AutoFix == null ? null : new ConflictAutoFixEntry
            {
                FixId = c.AutoFix.FixId,
                Kind = c.AutoFix.Kind,
                Label = SteamWorkshopService.SanitizeForInGameFont(c.AutoFix.Label),
                File = c.AutoFix.File,
                Section = c.AutoFix.Section,
                Key = c.AutoFix.Key,
                Value = c.AutoFix.Value,
                ModId = c.AutoFix.ModId,
            };
            snap.Conflicts.Add(new ConflictEntry
            {
                Id = c.Id,
                Severity = c.Severity,
                Title = SteamWorkshopService.SanitizeForInGameFont(c.Title),
                Description = SteamWorkshopService.SanitizeForInGameFont(c.Description),
                AutoFix = af,
            });
        }

        return snap;
    }

    private static BridgeConfig LoadBridgeConfig()
    {
        string bridgePath = Path.Combine(Paths.ConfigPath, "FanChenModManager.bridge.json");
        string gameRoot = Paths.GameRootPath;
        string defaultAppData = Application.persistentDataPath.Replace('/', '\\');
        string defaultWorkshop = "";

        try
        {
            DirectoryInfo? commonDir = Directory.GetParent(gameRoot.TrimEnd('\\', '/'));
            DirectoryInfo? steamappsDir = commonDir?.Parent;
            if (steamappsDir != null)
            {
                string ws = Path.Combine(steamappsDir.FullName, "workshop", "content", "4209920");
                if (Directory.Exists(ws))
                {
                    defaultWorkshop = ws;
                }
            }
        }
        catch
        {
            // Ignore directory walk failure
        }

        var cfg = new BridgeConfig
        {
            BridgeFilePath = bridgePath,
            GameDir = gameRoot,
            WorkshopDir = defaultWorkshop,
            AppDataDir = defaultAppData,
            RestartHelperDir = Path.Combine(Paths.BepInExRootPath, "cache", "FanChenRestartHelper"),
        };

        if (!File.Exists(bridgePath))
        {
            return cfg;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(bridgePath, Encoding.UTF8)) is JsonObject obj)
            {
                cfg.SteamAppId = ReadStr(obj, "steam_app_id") ?? cfg.SteamAppId;
                cfg.GameDir = ReadStr(obj, "game_dir") ?? cfg.GameDir;
                cfg.WorkshopDir = ReadStr(obj, "workshop_dir") ?? cfg.WorkshopDir;
                cfg.AppDataDir = ReadStr(obj, "appdata_dir") ?? cfg.AppDataDir;
                cfg.ManagerRoot = ReadStr(obj, "manager_root") ?? "";
                cfg.ManagerDataDir = ReadStr(obj, "manager_data_dir") ?? "";
                cfg.PythonExe = ReadStr(obj, "python_exe") ?? "";
                cfg.AppPy = ReadStr(obj, "app_py") ?? "";
                cfg.CatalogPath = ReadStr(obj, "catalog_path") ?? "";
                cfg.StatePath = ReadStr(obj, "state_path") ?? "";
                cfg.PendingOpsPath = ReadStr(obj, "pending_ops_path") ?? "";
                cfg.RestartHelperDir = ReadStr(obj, "restart_helper_dir") ?? cfg.RestartHelperDir;
                cfg.WebPanelUrl = ReadStr(obj, "web_panel_url") ?? cfg.WebPanelUrl;
                cfg.AiGatewayUrl = ReadStr(obj, "ai_gateway_url") ?? cfg.AiGatewayUrl;
            }
        }
        catch
        {
            // Keep safe defaults
        }

        return cfg;
    }

    private static CatalogSnapshot? TryParseCatalogFile(string path)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root)
            {
                return null;
            }

            var snap = new CatalogSnapshot
            {
                ActiveProfile = ReadStr(root, "active_profile") ?? "默认方案",
            };

            if (root["profiles"] is JsonArray profArr)
            {
                foreach (JsonNode? n in profArr)
                {
                    if (n is JsonObject p)
                    {
                        snap.Profiles.Add(new CatalogProfileEntry
                        {
                            Name = ReadStr(p, "name") ?? "",
                            Builtin = ReadBool(p, "builtin", false),
                            EnabledIds = ReadStrList(p["enabled_ids"]),
                        });
                    }
                }
            }

            if (root["mods"] is JsonArray modsArr)
            {
                foreach (JsonNode? n in modsArr)
                {
                    if (n is not JsonObject m)
                    {
                        continue;
                    }
                    string id = ReadStr(m, "id") ?? "";
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }
                    string modType = ReadStr(m, "mod_type") ?? "bepinex_mirror";
                    string catLabel = ReadStr(m, "category_label")
                                      ?? (modType == "native_ugc" ? "角色外观"
                                          : (modType == "melonloader_mod" ? "MelonLoader 专属"
                                              : (modType == "manual_archive" ? "需手动解压"
                                                  : (modType == "media_resource_pack" ? "素材资源包"
                                                      : (modType == "external_tool" ? "外部工具" : "功能扩展")))));

                    snap.Mods.Add(new CatalogModEntry
                    {
                        Id = id,
                        Source = ReadStr(m, "source") ?? (id.StartsWith("local:", StringComparison.OrdinalIgnoreCase) ? "local" : "workshop"),
                        WorkshopId = ReadStr(m, "workshop_id"),
                        RuleId = ReadStr(m, "rule_id"),
                        BepInExGuid = ReadStr(m, "bepinex_guid"),
                        NativeModId = ReadStr(m, "native_mod_id") ?? "",
                        Name = WorkshopFormatting.SanitizeExternalUgcText(ReadStr(m, "name") ?? id),
                        ModType = modType,
                        CategoryLabel = catLabel,
                        UgcSubtypes = ReadStrList(m["ugc_subtypes"]),
                        AffectsSave = ReadBool(m, "affects_save", false),
                        ArchivePasswordHint = ReadStr(m, "archive_password_hint"),
                        Version = ReadStr(m, "version") ?? "1.0.0",
                        Author = WorkshopFormatting.SanitizeExternalUgcText(ReadStr(m, "author") ?? ""),
                        Summary = WorkshopFormatting.SanitizeExternalUgcText(ReadStr(m, "summary") ?? ""),
                        Enabled = ReadBool(m, "enabled", true),
                        Deployed = ReadBool(m, "deployed", false),
                        RequiresFullDeploy = ReadBool(m, "requires_full_deploy", false),
                        SourcePath = ReadStr(m, "source_path") ?? "",
                        CoverFile = ReadStr(m, "cover_file"),
                        CoverUrl = ReadStr(m, "cover_url"),
                        PluginDirs = ReadStrList(m["plugin_dirs"]),
                        CfgFiles = ReadStrList(m["cfg_files"]),
                        WebConsoles = ReadStrList(m["web_consoles"]),
                        Hotkeys = ReadStrList(m["hotkeys"]),
                    });
                }
            }

            if (root["ugc_overlaps"] is JsonObject ugcObj)
            {
                snap.PriorityOrder = ReadStrList(ugcObj["priority_order"]);
                if (ugcObj["per_npc_overrides"] is JsonObject perNpc)
                {
                    foreach (var kv in perNpc)
                    {
                        string? val = kv.Value?.ToString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            snap.PerNpcOverrides[kv.Key] = val!;
                        }
                    }
                }
                if (ugcObj["overlaps"] is JsonArray ovArr)
                {
                    foreach (JsonNode? n in ovArr)
                    {
                        if (n is not JsonObject ov)
                        {
                            continue;
                        }
                        var entry = new UgcOverlapEntry
                        {
                            TargetKey = ReadStr(ov, "target_key") ?? "",
                            DisplayName = ReadStr(ov, "display_name") ?? "未知角色",
                            SpaceId = ReadStr(ov, "space_id") ?? "",
                            EffectiveWinnerModId = ReadStr(ov, "effective_winner_mod_id") ?? "",
                        };
                        if (ov["candidates"] is JsonArray candArr)
                        {
                            foreach (JsonNode? cn in candArr)
                            {
                                if (cn is JsonObject cObj)
                                {
                                    entry.Candidates.Add(new UgcCandidateEntry
                                    {
                                        ModId = ReadStr(cObj, "mod_id") ?? "",
                                        ModName = ReadStr(cObj, "mod_name") ?? "",
                                        PortraitFile = ReadStr(cObj, "portrait_file"),
                                    });
                                }
                            }
                        }
                        if (entry.Candidates.Count > 0)
                        {
                            snap.Overlaps.Add(entry);
                        }
                    }
                }
            }

            if (root["conflicts"] is JsonArray confArr)
            {
                foreach (JsonNode? n in confArr)
                {
                    if (n is not JsonObject c)
                    {
                        continue;
                    }
                    ConflictAutoFixEntry? autoFix = null;
                    if (c["auto_fix"] is JsonObject af)
                    {
                        JsonObject? p = af["params"] as JsonObject;
                        autoFix = new ConflictAutoFixEntry
                        {
                            FixId = ReadStr(af, "fix_id") ?? "",
                            Kind = ReadStr(af, "kind") ?? "",
                            Label = ReadStr(af, "label") ?? "一键修复",
                            File = ReadStr(p, "file") ?? ReadStr(af, "file") ?? "",
                            Section = ReadStr(p, "section") ?? ReadStr(af, "section") ?? "",
                            Key = ReadStr(p, "key") ?? ReadStr(af, "key") ?? "",
                            Value = ReadStr(p, "value") ?? ReadStr(af, "value") ?? "",
                            ModId = ReadStr(p, "mod_id") ?? ReadStr(af, "mod_id") ?? "",
                        };
                    }

                    snap.Conflicts.Add(new ConflictEntry
                    {
                        Id = ReadStr(c, "id") ?? "",
                        Severity = ReadStr(c, "severity") ?? "warning",
                        Title = ReadStr(c, "title") ?? "",
                        Description = ReadStr(c, "description") ?? "",
                        AutoFix = autoFix,
                    });
                }
            }

            if (snap.Profiles.Count == 0)
            {
                snap.Profiles.Add(new CatalogProfileEntry { Name = "纯净原版", Builtin = true });
            }

            return snap;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadAppDataAiSettingsSummaryFallback(string appDataDir)
    {
        if (string.IsNullOrWhiteSpace(appDataDir))
        {
            return "未定位到游戏配置目录";
        }
        string settingsPath = Path.Combine(appDataDir, "settings.json");
        if (!File.Exists(settingsPath))
        {
            return "尚未生成 settings.json";
        }
        return "使用游戏内置接口配置";
    }

    private static void AtomicWriteJson(string path, JsonNode node)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, node.ToJsonString(opts), Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore delete failure
        }
    }

    private static string? ReadStr(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? n) || n == null)
        {
            return null;
        }
        if (n is JsonValue v && v.TryGetValue<string>(out string? s))
        {
            return s;
        }
        return n.ToString();
    }

    private static bool ReadBool(JsonObject? obj, string key, bool fallback)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? n) || n == null)
        {
            return fallback;
        }
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out bool b))
            {
                return b;
            }
            if (v.TryGetValue<string>(out string? s) && bool.TryParse(s, out bool parsed))
            {
                return parsed;
            }
        }
        return fallback;
    }

    private static List<string> ReadStrList(JsonNode? node)
    {
        var res = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? n in arr)
            {
                string? s = n?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    res.Add(s!);
                }
            }
        }
        return res;
    }
}
