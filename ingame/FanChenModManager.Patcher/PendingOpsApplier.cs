using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FanChenModManager.Shared;

namespace FanChenModManager.Patcher;

public sealed class PendingOpsResult
{
    public bool Ok { get; set; } = true;
    public int AppliedCount { get; set; }
    public int PreservedCount { get; set; }
    public List<string> Logs { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Atomic, zero-interop pending operations executor shared by Preloader Patcher and RestartHelper fallback.
/// Consumes v1 and v2 pending_ops.json without ever deleting BepInEx/interop or touching shared contracts / bridge DLLs.
/// </summary>
public static class PendingOpsApplier
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex SafeCfgNameRegex = new(@"^[A-Za-z0-9_.\-\u4e00-\u9fff]+\.cfg$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed class CatalogModMeta
    {
        public string Id { get; init; } = "";
        public string ModType { get; init; } = "";
        public string SourcePath { get; init; } = "";
        public bool RequiresFullDeploy { get; init; }
        public List<string> PluginDirs { get; init; } = new();
        public List<string> DllFiles { get; init; } = new();
    }

    public static bool IsProtectedPluginDll(string filePath, string? pluginsRoot = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return true;
        }

        string normalized = filePath.Replace('/', '\\');
        if (!string.IsNullOrWhiteSpace(pluginsRoot))
        {
            string rootNorm = Path.GetFullPath(pluginsRoot).TrimEnd('\\') + "\\";
            string fullFile = Path.GetFullPath(normalized);
            if (fullFile.StartsWith(rootNorm, StringComparison.OrdinalIgnoreCase))
            {
                string rel = fullFile.Substring(rootNorm.Length);
                string firstSeg = rel.Split('\\')[0];
                if (firstSeg.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        string[] segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string fileName = Path.GetFileName(normalized);
        string baseDllName = StripDisabledSuffix(fileName);

        if (baseDllName.Equals("FanChenModManager.InGame.dll", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (baseDllName.EndsWith(".Contracts.dll", StringComparison.OrdinalIgnoreCase) ||
            baseDllName.EndsWith(".Abstractions.dll", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string StripDisabledSuffix(string fileName)
    {
        if (fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.Substring(0, fileName.Length - ".disabled".Length);
        }
        if (fileName.EndsWith(".off", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.Substring(0, fileName.Length - ".off".Length);
        }
        return fileName;
    }

    public static PendingOpsResult ApplyFromBridgeFile(
        string bridgeJsonPath,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        var result = new PendingOpsResult();
        if (string.IsNullOrWhiteSpace(bridgeJsonPath) || !File.Exists(bridgeJsonPath))
        {
            result.Ok = false;
            Warn(result, logWarn, $"Bridge file not found: {bridgeJsonPath}");
            return result;
        }

        JsonObject? bridge = TryParseJsonObject(bridgeJsonPath);
        if (bridge == null)
        {
            result.Ok = false;
            Warn(result, logWarn, $"Invalid JSON in bridge file: {bridgeJsonPath}");
            return result;
        }

        string? gameDir = GetString(bridge, "game_dir");
        string? workshopDir = GetString(bridge, "workshop_dir");
        string? appdataDir = GetString(bridge, "appdata_dir");
        string? managerDataDir = GetString(bridge, "manager_data_dir");
        string? statePath = GetString(bridge, "state_path");
        string? catalogPath = GetString(bridge, "catalog_path");
        string? pendingOpsPath = GetString(bridge, "pending_ops_path");

        if (string.IsNullOrWhiteSpace(statePath) && !string.IsNullOrWhiteSpace(managerDataDir))
        {
            statePath = Path.Combine(managerDataDir, "manager_state.json");
        }
        if (string.IsNullOrWhiteSpace(catalogPath) && !string.IsNullOrWhiteSpace(managerDataDir))
        {
            catalogPath = Path.Combine(managerDataDir, "ingame_catalog.json");
        }
        if (string.IsNullOrWhiteSpace(pendingOpsPath) && !string.IsNullOrWhiteSpace(managerDataDir))
        {
            pendingOpsPath = Path.Combine(managerDataDir, "pending_ops.json");
        }

        string? bepinexConfigDir = !string.IsNullOrWhiteSpace(gameDir)
            ? Path.Combine(gameDir, "BepInEx", "config")
            : Path.GetDirectoryName(Path.GetFullPath(bridgeJsonPath));

        return ExecuteCore(
            gameDir: gameDir,
            bepinexConfigDir: bepinexConfigDir,
            primaryPendingPath: pendingOpsPath,
            statePath: statePath,
            catalogPath: catalogPath,
            workshopDir: workshopDir,
            appdataDir: appdataDir,
            managerDataDir: managerDataDir,
            logInfo: logInfo,
            logWarn: logWarn);
    }

    public static PendingOpsResult ApplyIfPending(
        string gameRootPath,
        string? bepinexConfigDir = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        return ApplyForGameRoot(gameRootPath, bepinexConfigDir, logInfo, logWarn);
    }

    public static PendingOpsResult ApplyForGameRoot(
        string gameRootPath,
        string? bepinexConfigDir = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        string resolvedCfgDir = !string.IsNullOrWhiteSpace(bepinexConfigDir)
            ? bepinexConfigDir
            : Path.Combine(gameRootPath, "BepInEx", "config");

        string bridgePath = Path.Combine(resolvedCfgDir, "FanChenModManager.bridge.json");
        if (File.Exists(bridgePath))
        {
            return ApplyFromBridgeFile(bridgePath, logInfo, logWarn);
        }

        string mirrorPending = Path.Combine(resolvedCfgDir, "FanChenModManager.pending_ops.json");
        string mirrorCatalog = Path.Combine(resolvedCfgDir, "FanChenModManager.catalog.json");
        return ExecuteCore(
            gameDir: gameRootPath,
            bepinexConfigDir: resolvedCfgDir,
            primaryPendingPath: mirrorPending,
            statePath: null,
            catalogPath: File.Exists(mirrorCatalog) ? mirrorCatalog : null,
            workshopDir: null,
            appdataDir: null,
            managerDataDir: null,
            logInfo: logInfo,
            logWarn: logWarn);
    }

    public static PendingOpsResult ApplyPendingFile(
        string pendingOpsPath,
        string? gameDir,
        string? statePath = null,
        string? catalogPath = null,
        string? workshopDir = null,
        string? appdataDir = null,
        string? managerDataDir = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        string? bepinexCfgDir = !string.IsNullOrWhiteSpace(gameDir)
            ? Path.Combine(gameDir, "BepInEx", "config")
            : null;
        return ExecuteCore(
            gameDir: gameDir,
            bepinexConfigDir: bepinexCfgDir,
            primaryPendingPath: pendingOpsPath,
            statePath: statePath,
            catalogPath: catalogPath,
            workshopDir: workshopDir,
            appdataDir: appdataDir,
            managerDataDir: managerDataDir,
            logInfo: logInfo,
            logWarn: logWarn);
    }

    private static PendingOpsResult ExecuteCore(
        string? gameDir,
        string? bepinexConfigDir,
        string? primaryPendingPath,
        string? statePath,
        string? catalogPath,
        string? workshopDir,
        string? appdataDir,
        string? managerDataDir,
        Action<string>? logInfo,
        Action<string>? logWarn)
    {
        var result = new PendingOpsResult();

        // 1. Seamless Steam Workshop self-auto-update on every Preloader boot BEFORE Chainloader loads plugins/
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            WorkshopSelfAutoUpdater.TryAutoUpdateFromWorkshop(
                gameDir: gameDir,
                workshopDir: workshopDir,
                bridgeJsonPath: null,
                isInProcessPreloader: true,
                logInfo: m => Info(result, logInfo, m),
                logWarn: m => Warn(result, logWarn, m));
        }

        // 2. Consume pending_ops.json (if present)
        ApplyPendingOpsFilesCore(
            gameDir: gameDir,
            bepinexConfigDir: bepinexConfigDir,
            primaryPendingPath: primaryPendingPath,
            statePath: statePath,
            catalogPath: catalogPath,
            workshopDir: workshopDir,
            appdataDir: appdataDir,
            managerDataDir: managerDataDir,
            result: result,
            logInfo: logInfo,
            logWarn: logWarn);

        // 3. Hot-sync updated enabled third-party Workshop/local mods on EVERY boot (even when no pending_ops.json!)
        RunPreloaderThirdPartyModSync(
            gameDir: gameDir,
            workshopDir: workshopDir,
            appdataDir: appdataDir,
            managerDataDir: managerDataDir,
            result: result,
            logInfo: logInfo,
            logWarn: logWarn);

        return result;
    }

    private static void RunPreloaderThirdPartyModSync(
        string? gameDir,
        string? workshopDir,
        string? appdataDir,
        string? managerDataDir,
        PendingOpsResult result,
        Action<string>? logInfo,
        Action<string>? logWarn)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return;
        }
        try
        {
            var sp = StandalonePaths.FromGameRoot(gameDir, appdataDir, workshopDir, null, managerDataDir);
            StandaloneFullDeployer.SyncUpdatedModsBeforeChainloader(
                sp,
                logInfo: m => Info(result, logInfo, m),
                logWarn: m => Warn(result, logWarn, m));

            // Record one-shot interop_rebuilt_notice.json if GameAssembly.dll changed & BepInEx recently rebuilt interop
            StandaloneFullDeployer.RecordInteropRebuiltNoticeIfChanged(
                sp,
                logInfo: m => Info(result, logInfo, m));
        }
        catch (Exception ex)
        {
            Warn(result, logWarn, $"Preloader third-party mod hot-sync skipped safely: {ex.Message}");
        }
    }

    private static void ApplyPendingOpsFilesCore(
        string? gameDir,
        string? bepinexConfigDir,
        string? primaryPendingPath,
        string? statePath,
        string? catalogPath,
        string? workshopDir,
        string? appdataDir,
        string? managerDataDir,
        PendingOpsResult result,
        Action<string>? logInfo,
        Action<string>? logWarn)
    {
        var candidatePendingFiles = new List<string>();

        if (!string.IsNullOrWhiteSpace(primaryPendingPath) && File.Exists(primaryPendingPath))
        {
            candidatePendingFiles.Add(Path.GetFullPath(primaryPendingPath));
        }

        if (!string.IsNullOrWhiteSpace(bepinexConfigDir))
        {
            string localPending = Path.GetFullPath(Path.Combine(bepinexConfigDir, "FanChenModManager.pending_ops.json"));
            if (File.Exists(localPending) && !candidatePendingFiles.Contains(localPending, StringComparer.OrdinalIgnoreCase))
            {
                candidatePendingFiles.Add(localPending);
            }
        }

        if (candidatePendingFiles.Count == 0)
        {
            return;
        }

        // Load operations from newest/primary pending_ops.json (and merge if a second file has extra distinct ops)
        var allOps = new List<JsonObject>();
        var seenOpFingerprints = new HashSet<string>(StringComparer.Ordinal);
        JsonObject? templateRoot = null;

        foreach (string pFile in candidatePendingFiles)
        {
            JsonObject? root = TryParseJsonObject(pFile);
            if (root == null)
            {
                continue;
            }
            templateRoot ??= root;
            if (root["operations"] is JsonArray arr)
            {
                foreach (JsonNode? item in arr)
                {
                    if (item is JsonObject opObj)
                    {
                        string fp = opObj.ToJsonString();
                        if (seenOpFingerprints.Add(fp))
                        {
                            allOps.Add(CloneJsonObject(opObj));
                        }
                    }
                }
            }
        }

        if (allOps.Count == 0)
        {
            CleanupPendingFiles(candidatePendingFiles, null, templateRoot);
            return;
        }

        string? mirrorCatalogPath = !string.IsNullOrWhiteSpace(bepinexConfigDir)
            ? Path.Combine(bepinexConfigDir, "FanChenModManager.catalog.json")
            : null;

        JsonObject? catalogObj = null;
        if (!string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
        {
            catalogObj = TryParseJsonObject(catalogPath);
        }
        if (catalogObj == null && !string.IsNullOrWhiteSpace(mirrorCatalogPath) && File.Exists(mirrorCatalogPath))
        {
            catalogObj = TryParseJsonObject(mirrorCatalogPath);
        }

        string? manifestPath = !string.IsNullOrWhiteSpace(managerDataDir)
            ? Path.Combine(managerDataDir, "deploy_manifest.json")
            : null;
        JsonObject? manifestObj = (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
            ? TryParseJsonObject(manifestPath)
            : null;

        Dictionary<string, CatalogModMeta> modLookup = BuildModLookup(catalogObj, manifestObj);

        JsonObject stateObj = (!string.IsNullOrWhiteSpace(statePath) && File.Exists(statePath))
            ? (TryParseJsonObject(statePath) ?? CreateDefaultStateObject())
            : CreateDefaultStateObject();
        bool stateModified = false;

        string? pluginsRoot = !string.IsNullOrWhiteSpace(gameDir)
            ? Path.Combine(gameDir, "BepInEx", "plugins")
            : null;

        var preservedOps = new List<JsonObject>();
        var toggledEnabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (JsonObject opObj in allOps)
        {
            string op = GetString(opObj, "op") ?? "";
            switch (op)
            {
                case "set_mod_enabled":
                {
                    string modId = GetString(opObj, "mod_id") ?? "";
                    bool enable = GetBool(opObj, "enabled", true);
                    ApplySingleModEnableOp(
                        opObj: opObj,
                        modId: modId,
                        enable: enable,
                        pluginsRoot: pluginsRoot,
                        workshopDir: workshopDir,
                        appdataDir: appdataDir,
                        managerDataDir: managerDataDir,
                        modLookup: modLookup,
                        stateObj: stateObj,
                        ref stateModified,
                        toggledEnabledMap: toggledEnabledMap,
                        preservedOps: preservedOps,
                        result: result,
                        logInfo: logInfo,
                        logWarn: logWarn);
                    break;
                }

                case "enable_plugin_dir":
                case "disable_plugin_dir":
                {
                    bool enable = op == "enable_plugin_dir";
                    string pluginDir = GetString(opObj, "plugin_dir") ?? "";
                    string modId = GetString(opObj, "mod_id") ?? "";
                    if (!string.IsNullOrWhiteSpace(pluginsRoot) && !string.IsNullOrWhiteSpace(pluginDir))
                    {
                        TogglePluginDirDlls(pluginsRoot, pluginDir, enable, result, logInfo);
                    }
                    if (!string.IsNullOrWhiteSpace(modId))
                    {
                        SetStateModEnabled(stateObj, modId, enable);
                        stateModified = true;
                        toggledEnabledMap[modId] = enable;
                    }
                    result.AppliedCount++;
                    break;
                }

                case "enable_ugc":
                case "disable_ugc":
                {
                    bool enable = op == "enable_ugc";
                    string modId = GetString(opObj, "mod_id") ?? "";
                    string? srcPath = ResolveUgcSourcePath(
                        explicitSourcePath: GetString(opObj, "source_path"),
                        modId: modId,
                        modLookup: modLookup,
                        workshopDir: workshopDir,
                        appdataDir: appdataDir,
                        managerDataDir: managerDataDir);

                    if (!string.IsNullOrWhiteSpace(srcPath) && Directory.Exists(srcPath))
                    {
                        ToggleUgcPackOnDisk(srcPath, enable, result, logInfo);
                    }
                    if (!string.IsNullOrWhiteSpace(modId))
                    {
                        SetStateModEnabled(stateObj, modId, enable);
                        stateModified = true;
                        toggledEnabledMap[modId] = enable;
                    }
                    result.AppliedCount++;
                    break;
                }

                case "apply_profile":
                {
                    string profileName = GetString(opObj, "profile_name") ?? "";
                    if (!string.IsNullOrWhiteSpace(profileName))
                    {
                        HashSet<string>? enabledSet = LookupProfileEnabledIds(profileName, stateObj, catalogObj);
                        if (enabledSet != null)
                        {
                            stateObj["active_profile"] = profileName;
                            JsonObject enabledModsObj = EnsureJsonObject(stateObj, "enabled_mods");

                            var allKnownIds = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var kv in enabledModsObj)
                            {
                                allKnownIds.Add(kv.Key);
                            }
                            foreach (string k in modLookup.Keys)
                            {
                                allKnownIds.Add(k);
                            }
                            foreach (string eid in enabledSet)
                            {
                                allKnownIds.Add(eid);
                            }

                            foreach (string id in allKnownIds)
                            {
                                bool want = enabledSet.Contains(id);
                                enabledModsObj[id] = want;
                                toggledEnabledMap[id] = want;

                                if (modLookup.TryGetValue(id, out CatalogModMeta? meta))
                                {
                                    var synthOp = new JsonObject
                                    {
                                        ["op"] = "set_mod_enabled",
                                        ["mod_id"] = id,
                                        ["enabled"] = want,
                                        ["mod_type"] = meta.ModType,
                                        ["source_path"] = meta.SourcePath,
                                    };
                                    var pdirsArr = new JsonArray();
                                    foreach (string pd in meta.PluginDirs)
                                    {
                                        pdirsArr.Add(pd);
                                    }
                                    synthOp["plugin_dirs"] = pdirsArr;

                                    ApplySingleModEnableOp(
                                        opObj: synthOp,
                                        modId: id,
                                        enable: want,
                                        pluginsRoot: pluginsRoot,
                                        workshopDir: workshopDir,
                                        appdataDir: appdataDir,
                                        managerDataDir: managerDataDir,
                                        modLookup: modLookup,
                                        stateObj: stateObj,
                                        ref stateModified,
                                        toggledEnabledMap: toggledEnabledMap,
                                        preservedOps: preservedOps,
                                        result: result,
                                        logInfo: logInfo,
                                        logWarn: logWarn,
                                        countAsSeparateOp: false);
                                }
                            }

                            stateModified = true;
                            result.AppliedCount++;
                            Info(result, logInfo, $"Applied profile '{profileName}'.");
                        }
                    }
                    break;
                }

                case "set_cfg_value":
                {
                    string file = GetString(opObj, "file") ?? "";
                    string section = GetString(opObj, "section") ?? "General";
                    string key = GetString(opObj, "key") ?? "";
                    string val = GetScalarAsString(opObj["value"]);
                    if (!string.IsNullOrWhiteSpace(bepinexConfigDir) &&
                        IsSafeCfgFileName(file) &&
                        !string.IsNullOrWhiteSpace(key))
                    {
                        string targetCfg = Path.Combine(bepinexConfigDir, file);
                        if (File.Exists(targetCfg) && LosslessUpdateCfgValue(targetCfg, section, key, val))
                        {
                            result.AppliedCount++;
                            Info(result, logInfo, $"Updated {file} [{section}] {key} = {val}");
                        }
                    }
                    break;
                }

                case "set_ugc_winner":
                {
                    string targetKey = (GetString(opObj, "target_key") ?? "").Replace('\\', '/').Trim('/');
                    string winnerId = (GetString(opObj, "winner_mod_id") ?? "").Trim();
                    if (targetKey.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase) && !targetKey.Contains(".."))
                    {
                        JsonObject winnersObj = EnsureJsonObject(stateObj, "ugc_winners");
                        if (!string.IsNullOrEmpty(winnerId))
                        {
                            winnersObj[targetKey] = winnerId;
                        }
                        else
                        {
                            winnersObj.Remove(targetKey);
                        }
                        stateObj["ugc_configured"] = true;
                        stateModified = true;
                        SynthesizeCleanOverrideViaSharedEngine(gameDir, workshopDir, appdataDir, managerDataDir, stateObj);
                        result.AppliedCount++;
                    }
                    break;
                }

                case "set_ugc_priority":
                {
                    if (opObj["priority_order"] is JsonArray prioArr)
                    {
                        var cleanArr = new JsonArray();
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (JsonNode? n in prioArr)
                        {
                            string s = GetScalarAsString(n).Trim();
                            if (!string.IsNullOrEmpty(s) && seen.Add(s))
                            {
                                cleanArr.Add(s);
                            }
                        }
                        stateObj["ugc_priority"] = cleanArr;
                        stateObj["ugc_configured"] = true;
                        stateModified = true;
                        SynthesizeCleanOverrideViaSharedEngine(gameDir, workshopDir, appdataDir, managerDataDir, stateObj);
                        result.AppliedCount++;
                    }
                    break;
                }

                case "quarantine_stray_dll":
                {
                    string fname = Path.GetFileName((GetString(opObj, "filename") ?? "").Trim());
                    string subdir = Path.GetFileName((GetString(opObj, "target_subdir") ?? "").Trim());
                    if (!string.IsNullOrWhiteSpace(gameDir) && !string.IsNullOrWhiteSpace(fname))
                    {
                        var sp = StandalonePaths.FromGameRoot(gameDir, appdataDir, workshopDir, null, managerDataDir);
                        var fix = new StandaloneAutoFix
                        {
                            Kind = "quarantine_stray_dll",
                            Filename = fname,
                            TargetSubdir = string.IsNullOrWhiteSpace(subdir) ? Path.GetFileNameWithoutExtension(fname) : subdir,
                        };
                        if (StandaloneConflictEngine.ExecuteAutoFix(sp, fix, out string qMsg, gameCurrentlyRunning: false))
                        {
                            result.AppliedCount++;
                            Info(result, logInfo, qMsg);
                        }
                    }
                    break;
                }

                case "clean_interop":
                {
                    // Preloader rule: NEVER delete BepInEx/interop here; Il2CppInteropManager handles assembly-hash automatically.
                    Info(result, logInfo, "Skipped interop cache removal inside C# applier (managed by Il2CppInteropManager).");
                    break;
                }
            }
        }

        if (stateModified && !string.IsNullOrWhiteSpace(statePath))
        {
            string? stateDir = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrWhiteSpace(stateDir) && Directory.Exists(stateDir))
            {
                AtomicWriteJson(statePath, stateObj);
            }
        }

        if (catalogObj != null && (toggledEnabledMap.Count > 0 || stateModified))
        {
            SyncCatalogSnapshot(catalogObj, stateObj, toggledEnabledMap);
            if (!string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath))
            {
                AtomicWriteJson(catalogPath, catalogObj);
            }
            if (!string.IsNullOrWhiteSpace(mirrorCatalogPath) && File.Exists(mirrorCatalogPath))
            {
                AtomicWriteJson(mirrorCatalogPath, catalogObj);
            }
        }

        CleanupPendingFiles(candidatePendingFiles, preservedOps, templateRoot);
    }

    private static void ApplySingleModEnableOp(
        JsonObject opObj,
        string modId,
        bool enable,
        string? pluginsRoot,
        string? workshopDir,
        string? appdataDir,
        string? managerDataDir,
        Dictionary<string, CatalogModMeta> modLookup,
        JsonObject stateObj,
        ref bool stateModified,
        Dictionary<string, bool> toggledEnabledMap,
        List<JsonObject> preservedOps,
        PendingOpsResult result,
        Action<string>? logInfo,
        Action<string>? logWarn,
        bool countAsSeparateOp = true)
    {
        modLookup.TryGetValue(modId, out CatalogModMeta? meta);

        string modType = GetString(opObj, "mod_type") ?? meta?.ModType ?? "";
        bool requiresFullDeploy = GetBool(opObj, "requires_full_deploy", meta?.RequiresFullDeploy ?? false);
        List<string> pluginDirs = ReadStringList(opObj["plugin_dirs"]);
        if (pluginDirs.Count == 0 && meta != null && meta.PluginDirs.Count > 0)
        {
            pluginDirs.AddRange(meta.PluginDirs);
        }
        List<string> dllFiles = meta?.DllFiles ?? new List<string>();

        string? sourcePath = GetString(opObj, "source_path");
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            sourcePath = meta?.SourcePath;
        }

        bool looksLikeUgc = modType.Equals("native_ugc", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeUgc && string.IsNullOrWhiteSpace(modType) && pluginDirs.Count == 0)
        {
            string? probedUgc = ResolveUgcSourcePath(sourcePath, modId, modLookup, workshopDir, appdataDir, managerDataDir);
            if (!string.IsNullOrWhiteSpace(probedUgc) && IsUgcPackDirectory(probedUgc))
            {
                looksLikeUgc = true;
                sourcePath = probedUgc;
            }
        }

        if (looksLikeUgc)
        {
            string? ugcDir = ResolveUgcSourcePath(sourcePath, modId, modLookup, workshopDir, appdataDir, managerDataDir);
            if (!string.IsNullOrWhiteSpace(ugcDir) && Directory.Exists(ugcDir))
            {
                ToggleUgcPackOnDisk(ugcDir, enable, result, logInfo);
            }
            if (!string.IsNullOrWhiteSpace(modId))
            {
                SetStateModEnabled(stateObj, modId, enable);
                stateModified = true;
                toggledEnabledMap[modId] = enable;
            }
            if (countAsSeparateOp)
            {
                result.AppliedCount++;
            }
            return;
        }

        // Code mod handling (bepinex_mirror, bepinex_zip, bepinex_direct)
        if (pluginDirs.Count == 0 && !string.IsNullOrWhiteSpace(modId))
        {
            string candidateFolder = StripModIdPrefix(modId);
            if (!candidateFolder.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pluginsRoot) &&
                Directory.Exists(Path.Combine(pluginsRoot, candidateFolder)))
            {
                pluginDirs.Add(candidateFolder);
            }
        }

        bool deployedOnDisk = !string.IsNullOrWhiteSpace(pluginsRoot) &&
                              HasDeployedPluginFiles(pluginsRoot, pluginDirs, dllFiles);

        if (enable && (!deployedOnDisk || (requiresFullDeploy && !deployedOnDisk)))
        {
            preservedOps.Add(CloneJsonObject(opObj));
            result.PreservedCount++;
            if (!string.IsNullOrWhiteSpace(modId))
            {
                SetStateModEnabled(stateObj, modId, true);
                stateModified = true;
            }
            Warn(result, logWarn, $"Mod '{modId}' requires initial package extraction; preserved in pending_ops.json for full deploy.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(pluginsRoot))
        {
            foreach (string pdir in pluginDirs)
            {
                TogglePluginDirDlls(pluginsRoot, pdir, enable, result, logInfo);
            }
            if (pluginDirs.Count == 0 && dllFiles.Count > 0)
            {
                foreach (string dll in dllFiles)
                {
                    ToggleRootPluginDll(pluginsRoot, dll, enable, result, logInfo);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(modId))
        {
            SetStateModEnabled(stateObj, modId, enable);
            stateModified = true;
            toggledEnabledMap[modId] = enable;
        }
        if (countAsSeparateOp)
        {
            result.AppliedCount++;
        }
    }

    private static bool HasDeployedPluginFiles(string pluginsRoot, List<string> pluginDirs, List<string> dllFiles)
    {
        if (!Directory.Exists(pluginsRoot))
        {
            return false;
        }

        foreach (string pdir in pluginDirs)
        {
            if (string.IsNullOrWhiteSpace(pdir) || pdir.Contains(".."))
            {
                continue;
            }
            string fullDir = Path.Combine(pluginsRoot, pdir);
            if (Directory.Exists(fullDir))
            {
                foreach (string f in Directory.EnumerateFiles(fullDir, "*", SearchOption.AllDirectories))
                {
                    if (IsProtectedPluginDll(f, pluginsRoot))
                    {
                        continue;
                    }
                    if (f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        foreach (string dll in dllFiles)
        {
            string baseName = StripDisabledSuffix(Path.GetFileName(dll));
            string active = Path.Combine(pluginsRoot, baseName);
            string disabled = active + ".disabled";
            if (!IsProtectedPluginDll(active, pluginsRoot) && (File.Exists(active) || File.Exists(disabled)))
            {
                return true;
            }
        }

        return false;
    }

    private static void TogglePluginDirDlls(
        string pluginsRoot,
        string pluginDirRel,
        bool enable,
        PendingOpsResult result,
        Action<string>? logInfo)
    {
        string cleanRel = pluginDirRel.Trim().Trim('/', '\\');
        if (string.IsNullOrWhiteSpace(cleanRel) ||
            cleanRel.Contains("..") ||
            cleanRel.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!Directory.Exists(pluginsRoot))
        {
            return;
        }

        string fullRoot = Path.GetFullPath(pluginsRoot).TrimEnd('\\') + "\\";
        string targetDir = Path.GetFullPath(Path.Combine(pluginsRoot, cleanRel));
        if (!targetDir.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!Directory.Exists(targetDir))
        {
            ToggleRootPluginDll(pluginsRoot, cleanRel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? cleanRel : cleanRel + ".dll", enable, result, logInfo);
            return;
        }

        string[] files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
        foreach (string file in files)
        {
            if (IsProtectedPluginDll(file, pluginsRoot))
            {
                continue;
            }

            if (enable)
            {
                if (file.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = file.LastIndexOf(".dll", StringComparison.OrdinalIgnoreCase);
                    if (idx > 0)
                    {
                        string activePath = file.Substring(0, idx + 4);
                        File.Move(file, activePath, overwrite: true);
                        Info(result, logInfo, $"Enabled DLL: {Path.GetFileName(activePath)}");
                    }
                }
            }
            else
            {
                if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    string disabledPath = file + ".disabled";
                    File.Move(file, disabledPath, overwrite: true);
                    Info(result, logInfo, $"Disabled DLL: {Path.GetFileName(file)}");
                }
            }
        }
    }

    private static void ToggleRootPluginDll(
        string pluginsRoot,
        string dllFileName,
        bool enable,
        PendingOpsResult result,
        Action<string>? logInfo)
    {
        string baseName = StripDisabledSuffix(Path.GetFileName(dllFileName));
        if (!baseName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        string activePath = Path.Combine(pluginsRoot, baseName);
        if (IsProtectedPluginDll(activePath, pluginsRoot))
        {
            return;
        }
        string disabledPath = activePath + ".disabled";
        if (enable && File.Exists(disabledPath))
        {
            File.Move(disabledPath, activePath, overwrite: true);
            Info(result, logInfo, $"Enabled root DLL: {baseName}");
        }
        else if (!enable && File.Exists(activePath))
        {
            File.Move(activePath, disabledPath, overwrite: true);
            Info(result, logInfo, $"Disabled root DLL: {baseName}");
        }
    }

    private static void ToggleUgcPackOnDisk(
        string modDir,
        bool enable,
        PendingOpsResult result,
        Action<string>? logInfo)
    {
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
        {
            return;
        }

        string folderName = Path.GetFileName(modDir.TrimEnd('\\', '/'));
        if (folderName.Equals("_fanchen_override", StringComparison.OrdinalIgnoreCase) ||
            folderName.Equals("__FanChenMergedOverride", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string activeJson = Path.Combine(modDir, "mod.json");
        string activeSpaces = Path.Combine(modDir, "spaces");

        if (enable)
        {
            foreach (string disName in new[] { "mod.json.fanchen_disabled", "mod.json.disabled" })
            {
                string disJson = Path.Combine(modDir, disName);
                if (File.Exists(disJson))
                {
                    if (!File.Exists(activeJson))
                    {
                        File.Move(disJson, activeJson);
                    }
                    else
                    {
                        File.Delete(disJson);
                    }
                    Info(result, logInfo, $"Enabled UGC mod.json in {folderName}");
                }
            }

            foreach (string disSp in new[] { "spaces.fanchen_disabled", "spaces.disabled" })
            {
                string disSpaces = Path.Combine(modDir, disSp);
                if (Directory.Exists(disSpaces) && !Directory.Exists(activeSpaces))
                {
                    Directory.Move(disSpaces, activeSpaces);
                    Info(result, logInfo, $"Enabled UGC spaces/ in {folderName}");
                }
            }
        }
        else
        {
            string disJson = Path.Combine(modDir, "mod.json.fanchen_disabled");
            if (File.Exists(activeJson))
            {
                File.Move(activeJson, disJson, overwrite: true);
                Info(result, logInfo, $"Disabled UGC mod.json in {folderName}");
            }

            string disSpaces = Path.Combine(modDir, "spaces.fanchen_disabled");
            if (Directory.Exists(activeSpaces) && !Directory.Exists(disSpaces))
            {
                Directory.Move(activeSpaces, disSpaces);
                Info(result, logInfo, $"Disabled UGC spaces/ in {folderName}");
            }
        }
    }

    private static void TryCopySingleUgcWinnerSlotFallback(
        string? appdataDir,
        string targetKey,
        string winnerModId,
        Dictionary<string, CatalogModMeta> modLookup,
        string? workshopDir,
        string? managerDataDir)
    {
        if (string.IsNullOrWhiteSpace(appdataDir) || !Directory.Exists(appdataDir))
        {
            return;
        }

        string? srcRoot = ResolveUgcSourcePath(null, winnerModId, modLookup, workshopDir, appdataDir, managerDataDir);
        if (string.IsNullOrWhiteSpace(srcRoot) || !Directory.Exists(srcRoot))
        {
            return;
        }

        string relSlot = targetKey.Replace('/', Path.DirectorySeparatorChar);
        string srcSlot = Path.Combine(srcRoot, relSlot);
        if (!Directory.Exists(srcSlot))
        {
            return;
        }

        string overrideRoot = Path.Combine(appdataDir, "Mods", "_fanchen_override");
        Directory.CreateDirectory(overrideRoot);
        string modJsonPath = Path.Combine(overrideRoot, "mod.json");
        if (!File.Exists(modJsonPath))
        {
            var modJson = new JsonObject
            {
                ["schemaVersion"] = 5,
                ["modId"] = "local.fanchen_override",
                ["title"] = "凡尘模组盒子·角色优选覆盖",
                ["author"] = "FanChenModManager",
                ["version"] = "1.0.0",
                ["priority"] = 9999,
                ["publishedFileId"] = 0,
                ["units"] = new JsonArray(),
            };
            AtomicWriteJson(modJsonPath, modJson);
        }

        string dstSlot = Path.Combine(overrideRoot, relSlot);
        if (Directory.Exists(dstSlot))
        {
            Directory.Delete(dstSlot, recursive: true);
        }
        CopyDirectoryRecursive(srcSlot, dstSlot);
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            string dstFile = Path.Combine(dstDir, Path.GetFileName(file));
            File.Copy(file, dstFile, overwrite: true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
        }
    }

    public static bool LosslessUpdateCfgValue(string cfgPath, string section, string key, string newValue)
    {
        if (!File.Exists(cfgPath) || string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        byte[] raw = File.ReadAllBytes(cfgPath);
        bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string newline = ContainsCrLf(raw) ? "\r\n" : "\n";
        string text = hasBom
            ? Encoding.UTF8.GetString(raw, 3, raw.Length - 3)
            : Encoding.UTF8.GetString(raw);
        bool trailingNewline = text.EndsWith("\n", StringComparison.Ordinal);

        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        if (trailingNewline && lines.Length > 0 && lines[^1].Length == 0)
        {
            lines = lines[..^1];
        }

        string currentSection = "";
        bool updated = false;
        var outLines = new List<string>(lines.Length + 4);

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                outLines.Add(line);
                continue;
            }

            if (!updated &&
                currentSection.Equals(section, StringComparison.OrdinalIgnoreCase) &&
                !trimmed.StartsWith("#", StringComparison.Ordinal) &&
                !trimmed.StartsWith(";", StringComparison.Ordinal))
            {
                int eqIdx = line.IndexOf('=');
                if (eqIdx > 0)
                {
                    string k = line.Substring(0, eqIdx).Trim();
                    if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        outLines.Add($"{k} = {newValue}");
                        updated = true;
                        continue;
                    }
                }
            }

            outLines.Add(line);
        }

        if (!updated)
        {
            return false;
        }

        string joined = string.Join(newline, outLines) + (trailingNewline ? newline : "");
        Encoding outEnc = hasBom ? new UTF8Encoding(true) : Utf8NoBom;
        string tmp = cfgPath + ".tmp";
        File.WriteAllText(tmp, joined, outEnc);
        File.Move(tmp, cfgPath, overwrite: true);
        return true;
    }

    private static bool ContainsCrLf(byte[] raw)
    {
        for (int i = 0; i + 1 < raw.Length; i++)
        {
            if (raw[i] == (byte)'\r' && raw[i + 1] == (byte)'\n')
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSafeCfgFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }
        string clean = fileName.Trim();
        return Path.GetFileName(clean) == clean &&
               !clean.Contains("..") &&
               SafeCfgNameRegex.IsMatch(clean);
    }

    private static Dictionary<string, CatalogModMeta> BuildModLookup(JsonObject? catalogObj, JsonObject? manifestObj)
    {
        var map = new Dictionary<string, CatalogModMeta>(StringComparer.Ordinal);

        if (catalogObj?["mods"] is JsonArray modsArr)
        {
            foreach (JsonNode? item in modsArr)
            {
                if (item is not JsonObject m)
                {
                    continue;
                }
                string id = GetString(m, "id") ?? "";
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }
                map[id] = new CatalogModMeta
                {
                    Id = id,
                    ModType = GetString(m, "mod_type") ?? "",
                    SourcePath = GetString(m, "source_path") ?? "",
                    RequiresFullDeploy = GetBool(m, "requires_full_deploy", false),
                    PluginDirs = ReadStringList(m["plugin_dirs"]),
                    DllFiles = ReadStringList(m["dll_files"]),
                };
            }
        }

        if (manifestObj?["deployed_mods"] is JsonObject depMods)
        {
            foreach (var kv in depMods)
            {
                if (kv.Value is not JsonObject rec || map.ContainsKey(kv.Key))
                {
                    continue;
                }
                map[kv.Key] = new CatalogModMeta
                {
                    Id = kv.Key,
                    ModType = GetString(rec, "mod_type") ?? "bepinex_mirror",
                    PluginDirs = ReadStringList(rec["plugin_dirs"]),
                };
            }
        }

        if (manifestObj?["disabled_ugc_mods"] is JsonObject disUgc)
        {
            foreach (var kv in disUgc)
            {
                if (kv.Value is not JsonObject rec || map.ContainsKey(kv.Key))
                {
                    continue;
                }
                map[kv.Key] = new CatalogModMeta
                {
                    Id = kv.Key,
                    ModType = "native_ugc",
                    SourcePath = GetString(rec, "source_path") ?? "",
                };
            }
        }

        return map;
    }

    private static string? ResolveUgcSourcePath(
        string? explicitSourcePath,
        string modId,
        Dictionary<string, CatalogModMeta> modLookup,
        string? workshopDir,
        string? appdataDir,
        string? managerDataDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitSourcePath) && Directory.Exists(explicitSourcePath))
        {
            return explicitSourcePath;
        }
        if (!string.IsNullOrWhiteSpace(modId) &&
            modLookup.TryGetValue(modId, out CatalogModMeta? meta) &&
            !string.IsNullOrWhiteSpace(meta.SourcePath) &&
            Directory.Exists(meta.SourcePath))
        {
            return meta.SourcePath;
        }

        string bareId = StripModIdPrefix(modId);
        if (string.IsNullOrWhiteSpace(bareId))
        {
            return explicitSourcePath;
        }

        string?[] roots =
        {
            workshopDir,
            !string.IsNullOrWhiteSpace(managerDataDir) ? Path.Combine(managerDataDir, "local_mods") : null,
            !string.IsNullOrWhiteSpace(appdataDir) ? Path.Combine(appdataDir, "Mods") : null,
        };

        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }
            string candidate = Path.Combine(root, bareId);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return explicitSourcePath;
    }

    private static bool IsUgcPackDirectory(string dirPath)
    {
        return File.Exists(Path.Combine(dirPath, "mod.json")) ||
               File.Exists(Path.Combine(dirPath, "mod.json.fanchen_disabled")) ||
               File.Exists(Path.Combine(dirPath, "mod.json.disabled"));
    }

    private static string StripModIdPrefix(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return "";
        }
        int colon = modId.IndexOf(':');
        return colon >= 0 ? modId.Substring(colon + 1) : modId;
    }

    private static HashSet<string>? LookupProfileEnabledIds(string profileName, JsonObject stateObj, JsonObject? catalogObj)
    {
        if (stateObj["profiles"] is JsonObject profMap &&
            profMap[profileName] is JsonObject profObj &&
            profObj["enabled_ids"] is JsonArray stateIds)
        {
            return new HashSet<string>(ReadStringList(stateIds), StringComparer.Ordinal);
        }

        if (catalogObj?["profiles"] is JsonArray catProfiles)
        {
            foreach (JsonNode? item in catProfiles)
            {
                if (item is JsonObject p &&
                    string.Equals(GetString(p, "name"), profileName, StringComparison.Ordinal) &&
                    p["enabled_ids"] is JsonArray catIds)
                {
                    return new HashSet<string>(ReadStringList(catIds), StringComparer.Ordinal);
                }
            }
        }

        return null;
    }

    private static void SyncCatalogSnapshot(
        JsonObject catalogObj,
        JsonObject stateObj,
        Dictionary<string, bool> toggledEnabledMap)
    {
        if (stateObj["active_profile"] is JsonNode apNode)
        {
            catalogObj["active_profile"] = CloneJsonNode(apNode);
        }
        if (catalogObj["mods"] is JsonArray modsArr)
        {
            foreach (JsonNode? n in modsArr)
            {
                if (n is JsonObject m)
                {
                    string id = GetString(m, "id") ?? "";
                    if (toggledEnabledMap.TryGetValue(id, out bool en))
                    {
                        m["enabled"] = en;
                        m["deployed"] = en;
                        if (en)
                        {
                            m["requires_full_deploy"] = false;
                        }
                    }
                }
            }
        }
    }

    private static void CleanupPendingFiles(
        List<string> candidatePendingFiles,
        List<JsonObject>? preservedOps,
        JsonObject? templateRoot)
    {
        if (preservedOps == null || preservedOps.Count == 0)
        {
            foreach (string f in candidatePendingFiles)
            {
                try
                {
                    if (File.Exists(f))
                    {
                        File.Delete(f);
                    }
                }
                catch
                {
                    // Ignore best-effort cleanup race
                }
            }
            return;
        }

        var remainingRoot = new JsonObject
        {
            ["schema_version"] = 2,
            ["created_at"] = GetString(templateRoot, "created_at") ?? DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["source"] = GetString(templateRoot, "source") ?? "csharp_pending_applier",
            ["reason"] = "preserved_requires_full_deploy",
        };
        var opsArr = new JsonArray();
        foreach (JsonObject op in preservedOps)
        {
            opsArr.Add(CloneJsonObject(op));
        }
        remainingRoot["operations"] = opsArr;

        string primary = candidatePendingFiles[0];
        AtomicWriteJson(primary, remainingRoot);
        for (int i = 1; i < candidatePendingFiles.Count; i++)
        {
            try
            {
                if (File.Exists(candidatePendingFiles[i]))
                {
                    File.Delete(candidatePendingFiles[i]);
                }
            }
            catch
            {
                // Ignore mirror cleanup error
            }
        }
    }

    private static JsonObject CreateDefaultStateObject()
    {
        return new JsonObject
        {
            ["schema_version"] = 2,
            ["active_profile"] = "默认方案",
            ["enabled_mods"] = new JsonObject(),
            ["ugc_priority"] = new JsonArray(),
            ["ugc_winners"] = new JsonObject(),
        };
    }

    private static void SetStateModEnabled(JsonObject stateObj, string modId, bool enabled)
    {
        JsonObject enabledMap = EnsureJsonObject(stateObj, "enabled_mods");
        enabledMap[modId] = enabled;
    }

    private static JsonObject EnsureJsonObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
        {
            return existing;
        }
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static JsonObject CloneJsonObject(JsonObject obj)
    {
        return (JsonObject)JsonNode.Parse(obj.ToJsonString())!;
    }

    private static JsonNode CloneJsonNode(JsonNode node)
    {
        return JsonNode.Parse(node.ToJsonString())!;
    }

    private static JsonObject? TryParseJsonObject(string path)
    {
        try
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            return JsonNode.Parse(raw) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public static void AtomicWriteJson(string path, JsonNode node)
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
        string json = node.ToJsonString(opts);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }

    private static string? GetString(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? node) || node == null)
        {
            return null;
        }
        if (node is JsonValue val && val.TryGetValue<string>(out string? s))
        {
            return s;
        }
        return node.ToString();
    }

    private static string GetScalarAsString(JsonNode? node)
    {
        if (node == null)
        {
            return "";
        }
        if (node is JsonValue val)
        {
            if (val.TryGetValue<string>(out string? s))
            {
                return s;
            }
            if (val.TryGetValue<bool>(out bool b))
            {
                return b ? "true" : "false";
            }
        }
        return node.ToString();
    }

    private static bool GetBool(JsonObject? obj, string key, bool defaultValue)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? node) || node == null)
        {
            return defaultValue;
        }
        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out bool b))
            {
                return b;
            }
            if (val.TryGetValue<string>(out string? s) && bool.TryParse(s, out bool parsed))
            {
                return parsed;
            }
        }
        return defaultValue;
    }

    private static List<string> ReadStringList(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                string s = GetScalarAsString(item).Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    list.Add(s);
                }
            }
        }
        return list;
    }

    private static void SynthesizeCleanOverrideViaSharedEngine(
        string? gameDir,
        string? workshopDir,
        string? appdataDir,
        string? managerDataDir,
        JsonObject stateObj)
    {
        try
        {
            var sp = StandalonePaths.FromGameRoot(gameDir, appdataDir, workshopDir, null, managerDataDir);
            StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(sp);
            List<StandaloneModRecord> ugcMods = StandaloneModScanner.ScanAllMods(sp, stateObj, rules)
                .Where(m => m.IsNativeUgc)
                .ToList();
            StandaloneFullDeployer.SynthesizeUgcOverridePack(sp, ugcMods, stateObj);
        }
        catch
        {
            // Non-fatal inside fast Preloader fallback
        }
    }

    private static void Info(PendingOpsResult res, Action<string>? cb, string msg)
    {
        res.Logs.Add(msg);
        cb?.Invoke(msg);
    }

    private static void Warn(PendingOpsResult res, Action<string>? cb, string msg)
    {
        res.Warnings.Add(msg);
        cb?.Invoke(msg);
    }
}
