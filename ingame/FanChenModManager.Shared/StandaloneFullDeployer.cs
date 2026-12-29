using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

public sealed class StandalonePreloaderDeployResult
{
    public List<string> DeployedModIds { get; } = new();
    public List<string> FailedModIds { get; } = new();
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Full native C# deployment engine for FanChenModManager v1.3.0.
/// Extracts bepinex_zip (GB18030/UTF-8), deploys bepinex_mirror/direct/payload while stripping bundled BepInEx core,
/// protects shared *.Contracts.dll/*.Abstractions.dll with reference counting, copies UI skin PNGs & companion GUI tools,
/// syncs native WorldApart PlayerPrefs registry keys (MOD_ENABLED_ENTRIES_V2 / MOD_ORDER_V1 / MOD_DISABLED_PACKAGES_V1),
/// auto-heals legacy mod.json.fanchen_disabled & cleans legacy _fanchen_override directories,
/// supports reversible plugin toggles & RescueToVanilla, and writes 100% Python-compatible state/manifest/catalog JSON.
/// </summary>
public static class StandaloneFullDeployer
{
    private const string DefaultBepInExVersion = "6.0.0-be.788";
    private const string BaselineCfgRelPath = "bepinex/config/bepinex.cfg";
    public const string InteropRebuiltNoticeFileName = "interop_rebuilt_notice.json";

    public const string NativeRegistrySubKey = @"Software\Nuverse\WorldApart";
    public const string PrefKeyModEnabledEntriesV2 = "MOD_ENABLED_ENTRIES_V2_h2913630511";
    public const string PrefKeyModOrderV1 = "MOD_ORDER_V1_h2735767082";
    public const string PrefKeyModDisabledPackagesV1 = "MOD_DISABLED_PACKAGES_V1_h2297876066";

    private static readonly Regex NpcDigitsRegex = new(@"npc_(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x80000001));
    private const uint KeyWrite = 0x20006;
    private const uint RegBinary = 3;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        IntPtr lpSecurityAttributes,
        out IntPtr phkResult,
        out uint lpdwDisposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(
        IntPtr hKey,
        string lpValueName,
        uint reserved,
        uint dwType,
        byte[] lpData,
        uint cbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> BaselineRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "winhttp.dll",
        "doorstop_config.ini",
        ".doorstop_version",
    };

    private static readonly string[] BaselinePrefixes =
    {
        "dotnet/",
        "bepinex/core/",
        "bepinex/unity-libs/",
    };

    private static readonly HashSet<string> IgnoredInstallerRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "安装.bat",
        "install.bat",
        "install.ps1",
        "卸载.bat",
        "uninstall.bat",
        "uninstall.ps1",
        "component.txt",
        "一键安装.bat",
        "一键修复.bat",
        "安装到bepinex.bat",
        "changelog.txt",
        "fanchen_manager_self.json",
    };

    private static readonly HashSet<string> TopLevelClutterDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "source",
        "src",
        "05-源码",
        "源码",
        "源代码",
        "03-工具",
        "02-素材模板",
        "tool",
        "tools",
        "internal",
        "bepinexbootstrap",
        "安装文件",
        "环境前置",
        "loader",
        "runtime",
        "steam直启",
        "worldknowledge-archiverepair",
        "tts-engines",
        "backup",
        "backups",
        ".git",
        ".github",
        "docs",
        "licenses",
    };

    private static readonly HashSet<string> TopLevelClutterExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat",
        ".cmd",
        ".ps1",
        ".md",
        ".txt",
        ".pdf",
        ".doc",
        ".docx",
        ".rtf",
        ".html",
        ".htm",
        ".bak",
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".gif",
        ".csproj",
        ".sln",
        ".pdb",
        ".cs",
    };

    private static readonly HashSet<string> AllowedGameRootRuntimeDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "BwsDualVideo",
        "A1IndexTTSMod",
        "StreamingAssets",
        "WorldApart_Data",
    };

    private static readonly HashSet<string> RootClutterTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "写卡小工具",
        "目前游戏世界书范本",
        "tools",
        "tool",
        "docs",
        "licenses",
        "source",
        "src",
        "05-源码",
        "源码",
        "源代码",
        "03-工具",
        "02-素材模板",
        "bepinexbootstrap",
        "安装文件",
        "环境前置",
        "loader",
        "runtime",
        "steam直启",
        "internal",
        "worldknowledge-archiverepair",
        "tts-engines",
        "backup",
        "backups",
        ".git",
        ".github",
    };

    private static readonly HashSet<string> CoreProtectedGameRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "worldapart.exe",
        "gameassembly.dll",
        "unityplayer.dll",
        "winhttp.dll",
        "doorstop_config.ini",
        ".doorstop_version",
        "baselib.dll",
        "steam_api64.dll",
        "unitycrashhandler64.exe",
        "unitycrashhandler32.exe",
    };

    /// <summary>
    /// v1.4.1 whitelist clutter classifier matching Python deployer._is_root_clutter_relpath:
    /// identifies docs/backups/images/scripts/companion tools outside BepInEx/ that must NEVER pollute game root (A1/).
    /// </summary>
    public static bool IsRootClutterRelPath(string relPosix)
    {
        string norm = (relPosix ?? "").Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(norm))
        {
            return false;
        }
        if (norm.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string fname = Path.GetFileName(norm);
        int slashIdx = norm.IndexOf('/');
        if (slashIdx > 0)
        {
            string topDir = norm.Substring(0, slashIdx);
            if (AllowedGameRootRuntimeDirs.Contains(topDir))
            {
                return false;
            }
            if (RootClutterTopDirs.Contains(topDir) ||
                topDir.StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
                StandaloneModScanner.IsBackupArtifactName(topDir))
            {
                return true;
            }
            string extSub = Path.GetExtension(fname);
            return (!string.IsNullOrEmpty(extSub) && TopLevelClutterExtensions.Contains(extSub)) ||
                   StandaloneModScanner.IsBackupArtifactName(fname);
        }

        // Root-level file directly inside gameDir (A1/)
        if (CoreProtectedGameRootFiles.Contains(fname))
        {
            return false;
        }
        if (fname.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (fname.Equals("mod.json", StringComparison.OrdinalIgnoreCase) ||
            fname.Equals("mod.json.fanchen_disabled", StringComparison.OrdinalIgnoreCase) ||
            fname.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
            fname.Equals("compatibility.json", StringComparison.OrdinalIgnoreCase) ||
            fname.Equals("version.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string ext = Path.GetExtension(fname);
        if (!string.IsNullOrEmpty(ext) && TopLevelClutterExtensions.Contains(ext))
        {
            return true;
        }
        if (StandaloneModScanner.IsBackupArtifactName(fname) ||
            IgnoredInstallerRootFiles.Contains(fname))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// v1.4.1 manifest + tools-mirror legacy self-heal: strictly walks ONLY paths recorded in our own
    /// deploy_manifest.json `deployed_mods[id].files` PLUS exact byte-size-matching duplicates mirrored in
    /// `data/tools/<mod_id>/<rel>` / `BepInEx/config/FanChenModManager/tools/<mod_id>/<rel>` (from legacy v1.0~v1.4.0
    /// DeployFromZip companion-tool hardlinks). NEVER scans arbitrary player files, NEVER touches game core or BepInEx/*,
    /// keeps `tools/` copies intact, prunes empty clutter subdirs, and atomically persists the cleaned manifest.
    /// </summary>
    public static int CleanupLegacyRootClutterFromManifest(
        StandalonePaths paths,
        Action<string>? logInfo = null)
    {
        if (paths == null)
        {
            return 0;
        }
        paths.FillFallbacks();
        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir))
        {
            return 0;
        }

        string resolvedGameRoot = Path.GetFullPath(paths.GameDir!).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        int removedFiles = 0;
        bool manifestChanged = false;
        var candidateEmptyDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectEmptyParentCandidates(string deletedFullPath)
        {
            string? parentDir = Path.GetDirectoryName(deletedFullPath);
            while (!string.IsNullOrWhiteSpace(parentDir))
            {
                string fullParent = Path.GetFullPath(parentDir!).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                if (!fullParent.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fullParent, resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                candidateEmptyDirs.Add(parentDir!);
                parentDir = Path.GetDirectoryName(parentDir!);
            }
        }

        // Pass 1: Manifest-recorded files (deployed_mods / legacy mods)
        string manifestPath = paths.EffectiveManifestPath;
        JsonObject? manifest = (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
            ? StandaloneJsonHelper.TryParseJsonObjectFile(manifestPath)
            : null;

        if (manifest != null)
        {
            var modContainers = new List<JsonObject>();
            if (manifest["deployed_mods"] is JsonObject dmObj)
            {
                modContainers.Add(dmObj);
            }
            if (manifest["mods"] is JsonObject legacyModsObj && !ReferenceEquals(legacyModsObj, manifest["deployed_mods"]))
            {
                modContainers.Add(legacyModsObj);
            }

            foreach (JsonObject modsObj in modContainers)
            foreach (var kv in modsObj)
            {
                if (kv.Value is not JsonObject modRec || modRec["files"] is not JsonArray filesArr)
                {
                    continue;
                }

                List<string> origFiles = StandaloneJsonHelper.ReadStringList(filesArr);
                if (origFiles.Count == 0)
                {
                    continue;
                }

                var keptFiles = new List<string>(origFiles.Count);
                bool modListChanged = false;

                foreach (string rawRel in origFiles)
                {
                    if (string.IsNullOrWhiteSpace(rawRel))
                    {
                        continue;
                    }
                    string norm = rawRel.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrWhiteSpace(norm) ||
                        ContainsTraversalSegment(norm) ||
                        norm.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase) ||
                        norm.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase) ||
                        !IsRootClutterRelPath(norm))
                    {
                        keptFiles.Add(rawRel);
                        continue;
                    }

                    string fname = Path.GetFileName(norm);
                    if (CoreProtectedGameRootFiles.Contains(fname))
                    {
                        keptFiles.Add(rawRel);
                        continue;
                    }

                    try
                    {
                        string fullTarget = Path.GetFullPath(Path.Combine(paths.GameDir!, norm.Replace('/', Path.DirectorySeparatorChar)));
                        if (!fullTarget.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            keptFiles.Add(rawRel);
                            continue;
                        }

                        if (File.Exists(fullTarget))
                        {
                            File.Delete(fullTarget);
                            removedFiles++;
                        }

                        CollectEmptyParentCandidates(fullTarget);
                        modListChanged = true;
                    }
                    catch
                    {
                        // Keep entry in manifest if file is locked so a future launch retries cleanly
                        keptFiles.Add(rawRel);
                    }
                }

                if (modListChanged)
                {
                    modRec["files"] = StandaloneJsonHelper.ToJsonArray(keptFiles);
                    manifestChanged = true;
                }
            }
        }

        // Pass 2 (v1.4.1): Safe fallback for legacy v1.0~v1.4.0 DeployFromZip companion tools mirrored in tools/<mod_id>/<rel>
        // (e.g. A1/诊断.exe, A1/写卡小工具/*) that were hardlinked into A1/ without being recorded in deploy_manifest.json.
        // Strictly deletes gameDir/<rel> ONLY when outside BepInEx/, matching IsRootClutterRelPath, non-core, AND exact byte-size match!
        var toolsRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(paths.EffectiveManagerDataDir))
        {
            toolsRoots.Add(Path.GetFullPath(Path.Combine(paths.EffectiveManagerDataDir, "tools")));
        }
        toolsRoots.Add(Path.GetFullPath(Path.Combine(paths.GameDir!, "BepInEx", "config", "FanChenModManager", "tools")));

        foreach (string toolsRoot in toolsRoots)
        {
            if (!Directory.Exists(toolsRoot))
            {
                continue;
            }
            string[] modToolDirs;
            try
            {
                modToolDirs = Directory.GetDirectories(toolsRoot);
            }
            catch
            {
                continue;
            }

            foreach (string modToolDir in modToolDirs)
            {
                IEnumerable<string> toolFiles;
                try
                {
                    toolFiles = Directory.EnumerateFiles(modToolDir, "*", SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (string toolFile in toolFiles)
                {
                    try
                    {
                        string rel = Path.GetRelativePath(modToolDir, toolFile).Replace('\\', '/').TrimStart('/');
                        if (string.IsNullOrWhiteSpace(rel) ||
                            ContainsTraversalSegment(rel) ||
                            rel.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase) ||
                            rel.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase) ||
                            !IsRootClutterRelPath(rel))
                        {
                            continue;
                        }

                        string fname = Path.GetFileName(rel);
                        if (CoreProtectedGameRootFiles.Contains(fname))
                        {
                            continue;
                        }

                        string fullTarget = Path.GetFullPath(Path.Combine(paths.GameDir!, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (!fullTarget.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase) ||
                            !File.Exists(fullTarget))
                        {
                            continue;
                        }

                        // Guardrail: exact byte-size match required so user-modified files with same name are NEVER deleted!
                        long srcLen = new FileInfo(toolFile).Length;
                        long dstLen = new FileInfo(fullTarget).Length;
                        if (srcLen != dstLen)
                        {
                            continue;
                        }

                        File.Delete(fullTarget);
                        removedFiles++;
                        CollectEmptyParentCandidates(fullTarget);
                    }
                    catch
                    {
                        // Best effort: skip locked/inaccessible files safely
                    }
                }
            }
        }

        // Remove empty clutter subdirectories deepest-first (never removes gameDir itself)
        foreach (string dir in candidateEmptyDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                }
            }
            catch
            {
                // Ignore non-empty or locked dir
            }
        }

        if (manifestChanged && manifest != null)
        {
            try
            {
                StandaloneJsonHelper.AtomicWriteJson(manifestPath, manifest);
            }
            catch
            {
                // Best effort manifest save
            }
        }

        if (removedFiles > 0)
        {
            logInfo?.Invoke($"已按部署清单与工具缓存自动清理 {removedFiles} 个遗留游戏根目录杂物文件。");
        }

        return removedFiles;
    }

    private static readonly string[] TopLevelClutterDocPrefixes =
    {
        "license",
        "readme",
        "changelog",
        "third_party_notices",
    };

    private static readonly string[] TopLevelClutterMediaPrefixes =
    {
        "preview.",
        "cover.",
        "icon.",
    };

    private static readonly EnumerationOptions FingerprintEnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly string[] ZipUiSkinPatterns =
    {
        "console-bg.png",
        "panel_bg*.png",
        "bar_texture.png",
    };

    [DllImport("Kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public static StandaloneDeployResult ApplyPendingAndDeploy(
        StandalonePaths paths,
        bool installBepInExIfMissing = true,
        bool forceReextract = false,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        StandaloneJsonHelper.EnsureCodePagesRegistered();
        paths.FillFallbacks();

        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir))
        {
            return new StandaloneDeployResult
            {
                Success = false,
                Message = "未找到有效的游戏目录，无法执行部署。",
                Errors = { "游戏目录不存在" },
            };
        }

        using IDisposable lockHandle = AcquireDeployLock(paths, TimeSpan.FromSeconds(10));

        // v1.4.1: Self-heal any legacy root clutter recorded in our own deploy_manifest.json before applying ops
        try
        {
            CleanupLegacyRootClutterFromManifest(paths, logInfo);
        }
        catch (Exception ex)
        {
            logWarn?.Invoke($"Legacy root clutter self-heal skipped safely: {ex.Message}");
        }

        (List<JsonObject> operations, List<string> pendingFiles) = SelectPendingOpsPayload(paths);
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);

        int appliedCount = 0;
        var opWarnings = new List<string>();
        bool rescueRequested = false;

        foreach (JsonObject opItem in operations)
        {
            string opCode = (StandaloneJsonHelper.GetString(opItem, "op") ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(opCode))
            {
                continue;
            }

            try
            {
                switch (opCode)
                {
                    case "apply_profile":
                    {
                        string profName = (StandaloneJsonHelper.GetString(opItem, "profile_name")
                                           ?? StandaloneJsonHelper.GetString(opItem, "name")
                                           ?? "").Trim();
                        if (!string.IsNullOrEmpty(profName))
                        {
                            ApplyProfileToStateObject(paths, state, profName, rules);
                            appliedCount++;
                        }
                        break;
                    }

                    case "save_profile":
                    {
                        string profName = (StandaloneJsonHelper.GetString(opItem, "profile_name")
                                           ?? StandaloneJsonHelper.GetString(opItem, "name")
                                           ?? "").Trim();
                        if (!string.IsNullOrEmpty(profName))
                        {
                            List<string> enabledIds = StandaloneJsonHelper.ReadStringList(opItem["enabled_ids"]);
                            string desc = StandaloneJsonHelper.GetString(opItem, "description") ?? "";
                            SaveProfileInStateObject(state, profName, enabledIds, desc);
                            appliedCount++;
                        }
                        break;
                    }

                    case "delete_profile":
                    {
                        string profName = (StandaloneJsonHelper.GetString(opItem, "profile_name")
                                           ?? StandaloneJsonHelper.GetString(opItem, "name")
                                           ?? "").Trim();
                        if (!string.IsNullOrEmpty(profName))
                        {
                            if (DeleteProfileInStateObject(state, profName, out string delMsg))
                            {
                                appliedCount++;
                            }
                            else
                            {
                                opWarnings.Add(delMsg);
                            }
                        }
                        break;
                    }

                    case "set_mod_enabled":
                    {
                        string mid = (StandaloneJsonHelper.GetString(opItem, "mod_id") ?? "").Trim();
                        if (!string.IsNullOrEmpty(mid) &&
                            !mid.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase))
                        {
                            bool en = StandaloneJsonHelper.GetBool(opItem, "enabled", false);
                            EnsureJsonObject(state, "enabled_mods")[mid] = en;
                            appliedCount++;
                        }
                        break;
                    }

                    case "enable_plugin_dir":
                    case "disable_plugin_dir":
                    {
                        bool en = opCode == "enable_plugin_dir";
                        string mid = (StandaloneJsonHelper.GetString(opItem, "mod_id") ?? "").Trim();
                        string pdir = (StandaloneJsonHelper.GetString(opItem, "plugin_dir") ?? "").Trim();
                        if (pdir.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) ||
                            mid.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase))
                        {
                            logInfo?.Invoke("Protected FanChenModManager.InGame from disable_plugin_dir.");
                            break;
                        }
                        if (!string.IsNullOrEmpty(mid))
                        {
                            EnsureJsonObject(state, "enabled_mods")[mid] = en;
                            appliedCount++;
                        }
                        else if (!string.IsNullOrEmpty(pdir) && !string.IsNullOrWhiteSpace(paths.GameDir))
                        {
                            TogglePluginSubdirectoryDlls(Path.Combine(paths.GameDir!, "BepInEx", "plugins"), pdir, en, rules);
                            appliedCount++;
                        }
                        break;
                    }

                    case "enable_ugc":
                    case "disable_ugc":
                    {
                        bool en = opCode == "enable_ugc";
                        string mid = (StandaloneJsonHelper.GetString(opItem, "mod_id") ?? "").Trim();
                        string? srcPath = StandaloneJsonHelper.GetString(opItem, "source_path");
                        if (!string.IsNullOrEmpty(mid))
                        {
                            EnsureJsonObject(state, "enabled_mods")[mid] = en;
                            appliedCount++;
                        }
                        else if (!string.IsNullOrWhiteSpace(srcPath) && Directory.Exists(srcPath))
                        {
                            // v1.3.0: Never rename Workshop mod.json -> mod.json.fanchen_disabled; only heal legacy files.
                            EnableUgcPackOnDisk(srcPath!);
                            appliedCount++;
                        }
                        break;
                    }

                    case "set_ugc_winner":
                    {
                        string targetKey = (StandaloneJsonHelper.GetString(opItem, "target_key") ?? "")
                            .Replace('\\', '/')
                            .Trim('/');
                        string? winnerId = StandaloneJsonHelper.GetString(opItem, "winner_mod_id")?.Trim();
                        if (targetKey.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase) && !targetKey.Contains(".."))
                        {
                            JsonObject winners = EnsureJsonObject(state, "ugc_winners");
                            if (!string.IsNullOrEmpty(winnerId))
                            {
                                winners[targetKey] = winnerId;
                            }
                            else
                            {
                                winners.Remove(targetKey);
                            }
                            state["ugc_configured"] = true;
                            appliedCount++;
                        }
                        break;
                    }

                    case "set_ugc_priority":
                    {
                        List<string> pOrder = StandaloneJsonHelper.ReadStringList(opItem["priority_order"]);
                        var dedup = new List<string>();
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (string x in pOrder)
                        {
                            if (seen.Add(x))
                            {
                                dedup.Add(x);
                            }
                        }
                        state["ugc_priority"] = StandaloneJsonHelper.ToJsonArray(dedup);
                        state["ugc_configured"] = true;
                        appliedCount++;
                        break;
                    }

                    case "set_cfg_value":
                    {
                        string cfgFile = Path.GetFileName((StandaloneJsonHelper.GetString(opItem, "file") ?? "").Trim());
                        string sec = (StandaloneJsonHelper.GetString(opItem, "section") ?? "General").Trim();
                        string key = (StandaloneJsonHelper.GetString(opItem, "key") ?? "").Trim();
                        string val = StandaloneJsonHelper.GetString(opItem, "value") ?? "";
                        if (!string.IsNullOrEmpty(cfgFile) &&
                            !string.IsNullOrEmpty(key) &&
                            !string.IsNullOrWhiteSpace(paths.BepInExConfigDir))
                        {
                            string cfgPath = Path.Combine(paths.BepInExConfigDir!, cfgFile);
                            if (StandaloneConflictEngine.LosslessUpdateOrInsertCfgValue(cfgPath, sec, key, val))
                            {
                                appliedCount++;
                                logInfo?.Invoke($"Updated {cfgFile} [{sec}] {key} = {val}");
                            }
                        }
                        break;
                    }

                    case "quarantine_stray_dll":
                    {
                        string fname = Path.GetFileName((StandaloneJsonHelper.GetString(opItem, "filename") ?? "").Trim());
                        string subdir = Path.GetFileName((StandaloneJsonHelper.GetString(opItem, "target_subdir") ?? "").Trim());
                        if (!string.IsNullOrEmpty(fname))
                        {
                            var fix = new StandaloneAutoFix
                            {
                                Kind = "quarantine_stray_dll",
                                Filename = fname,
                                TargetSubdir = string.IsNullOrEmpty(subdir) ? Path.GetFileNameWithoutExtension(fname) : subdir,
                            };
                            if (StandaloneConflictEngine.ExecuteAutoFix(paths, fix, out string qMsg, gameCurrentlyRunning: false))
                            {
                                appliedCount++;
                                logInfo?.Invoke(qMsg);
                            }
                        }
                        break;
                    }

                    case "rescue_to_vanilla":
                    {
                        rescueRequested = true;
                        appliedCount++;
                        break;
                    }

                    case "set_ingame_ui":
                    {
                        state["enable_ingame_ui"] = StandaloneJsonHelper.GetBool(opItem, "enabled", true);
                        state["ingame_ui_configured"] = true;
                        appliedCount++;
                        break;
                    }

                    case "deploy_baseline":
                    {
                        appliedCount++;
                        logInfo?.Invoke("Queued deploy_baseline operation will ensure BepInEx baseline & Doorstop during DeployMods.");
                        break;
                    }

                    case "clean_interop":
                    {
                        // Never delete BepInEx/interop inside C# deploy/applier; Il2CppInteropManager manages assembly-hash automatically.
                        logInfo?.Invoke("Skipped interop folder removal in C# engine (managed by Il2CppInteropManager).");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                string warn = $"执行队列操作 {opCode} 异常: {ex.Message}";
                opWarnings.Add(warn);
                logWarn?.Invoke(warn);
            }
        }

        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

        if (rescueRequested)
        {
            StandaloneDeployResult rescueRes = RescueToVanilla(paths, logInfo);
            rescueRes.AppliedPendingCount = appliedCount;
            DeletePendingFiles(pendingFiles);
            ExportInGameCatalog(paths, state, rules, syncToGameDir: true);
            return rescueRes;
        }

        if (operations.Count == 0 && pendingFiles.Count == 0 && !forceReextract)
        {
            WorkshopSelfAutoUpdater.TryAutoUpdateFromWorkshop(
                paths,
                isInProcessPreloader: false,
                logInfo: logInfo,
                logWarn: logWarn);
            // Still ensure catalog & bridge are fresh on disk
            ExportInGameCatalog(paths, state, rules, syncToGameDir: true);
            return new StandaloneDeployResult
            {
                Success = true,
                AppliedPendingCount = 0,
                Message = "当前没有待执行的模组变更队列。",
            };
        }

        StandaloneDeployResult deployRes = DeployMods(
            paths,
            stateObj: state,
            rules: rules,
            installBepInExIfMissing: installBepInExIfMissing,
            forceReextract: forceReextract,
            logInfo: logInfo,
            logWarn: logWarn);

        deployRes.AppliedPendingCount = appliedCount;
        deployRes.Warnings.AddRange(opWarnings);

        if (deployRes.Success)
        {
            DeletePendingFiles(pendingFiles);
        }

        return deployRes;
    }

    public static StandaloneDeployResult DeployMods(
        StandalonePaths paths,
        JsonObject? stateObj = null,
        StandaloneNpcAndRulesDb? rules = null,
        bool installBepInExIfMissing = true,
        bool forceReextract = false,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        StandaloneJsonHelper.EnsureCodePagesRegistered();
        paths.FillFallbacks();

        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir))
        {
            return new StandaloneDeployResult
            {
                Success = false,
                Message = "未找到有效的游戏目录，无法执行应用。",
                Errors = { "游戏目录不存在" },
            };
        }

        string gameDir = paths.GameDir!;
        StandaloneNpcAndRulesDb resolvedRules = rules ?? StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = stateObj ?? StandaloneModScanner.LoadStateOrDefault(paths);
        JsonObject manifest = LoadManifestOrDefault(paths);
        List<StandaloneModRecord> mods = StandaloneModScanner.ScanAllMods(paths, state, resolvedRules);

        var enabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (state["enabled_mods"] is JsonObject emObj)
        {
            foreach (var kv in emObj)
            {
                enabledMap[kv.Key] = StandaloneJsonHelper.GetBool(emObj, kv.Key, false);
            }
        }

        List<StandaloneModRecord> codeMods = mods.Where(m => m.IsCodeMod).ToList();
        List<StandaloneModRecord> ugcMods = mods.Where(m => m.IsNativeUgc).ToList();

        var result = new StandaloneDeployResult { Success = true };

        bool anyCodeEnabled = codeMods.Any(m => enabledMap.TryGetValue(m.Id, out bool en) ? en : m.Enabled);
        string coreDir = Path.Combine(gameDir, "BepInEx", "core");
        bool bepinexInstalled = File.Exists(Path.Combine(coreDir, "BepInEx.Core.dll")) ||
                                File.Exists(Path.Combine(coreDir, "BepInEx.Unity.IL2CPP.dll"));

        if (installBepInExIfMissing && anyCodeEnabled && !bepinexInstalled)
        {
            if (TryEnsureBepInExBaseline(paths, mods, manifest, out string baseMsg))
            {
                result.BepInExInstalled = true;
                logInfo?.Invoke(baseMsg);
            }
            else
            {
                result.Warnings.Add(baseMsg);
                logWarn?.Invoke(baseMsg);
            }
        }

        if (anyCodeEnabled)
        {
            RestoreDoorstopIfBackedUp(paths);
        }

        string pluginsRoot = Path.Combine(gameDir, "BepInEx", "plugins");
        Directory.CreateDirectory(pluginsRoot);

        var contractRefs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (manifest["contract_refs"] is JsonObject crObj)
        {
            foreach (var kv in crObj)
            {
                contractRefs[kv.Key] = StandaloneJsonHelper.ReadStringList(kv.Value);
            }
        }

        JsonObject deployedManifestMods = manifest["deployed_mods"] is JsonObject dm
            ? (JsonObject)JsonNode.Parse(dm.ToJsonString())!
            : new JsonObject();

        foreach (StandaloneModRecord mod in codeMods)
        {
            bool wantEnabled = enabledMap.TryGetValue(mod.Id, out bool explicitEn) ? explicitEn : mod.Enabled;

            if (wantEnabled)
            {
                if (mod.Source.Equals("installed", StringComparison.OrdinalIgnoreCase))
                {
                    ToggleInstalledPluginDlls(gameDir, mod, enable: true, resolvedRules);
                    result.DeployedMods.Add(mod.Id);
                    deployedManifestMods[mod.Id] = new JsonObject
                    {
                        ["mod_type"] = mod.ModType,
                        ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                        ["contracts"] = StandaloneJsonHelper.ToJsonArray(mod.Contracts),
                    };
                    continue;
                }

                // Fast path: if already extracted on disk (either active or .dll.disabled) and contracts exist on disk
                bool hasExtractedPlugins = !forceReextract && HasAllPluginDirsAndContractsOnDisk(pluginsRoot, mod);
                if (hasExtractedPlugins)
                {
                    ToggleInstalledPluginDlls(gameDir, mod, enable: true, resolvedRules);
                    foreach (string contract in mod.Contracts)
                    {
                        AddContractRef(contractRefs, result.ProtectedContracts, contract, mod.Id);
                    }
                    JsonObject entryObj = deployedManifestMods[mod.Id] as JsonObject ?? new JsonObject
                    {
                        ["mod_type"] = mod.ModType,
                        ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                        ["contracts"] = StandaloneJsonHelper.ToJsonArray(mod.Contracts),
                    };
                    string? fastFp = ComputeModSourceFingerprint(mod);
                    if (!string.IsNullOrEmpty(fastFp))
                    {
                        entryObj["source_fingerprint"] = fastFp;
                    }
                    deployedManifestMods[mod.Id] = entryObj;
                    result.DeployedMods.Add(mod.Id);
                    logInfo?.Invoke($"Enabled deployed code mod '{mod.Name}' ({mod.Id}).");
                    continue;
                }

                List<string> filesCopied = new();
                List<string> contractsCopied = new();
                try
                {
                    if (mod.ModType.Equals("bepinex_mirror", StringComparison.OrdinalIgnoreCase))
                    {
                        string mirrorSrc = Path.Combine(mod.SourcePath, string.IsNullOrWhiteSpace(mod.MirrorRoot) ? "A1" : mod.MirrorRoot!);
                        (filesCopied, contractsCopied) = DeployFromDirectory(mirrorSrc, gameDir, mod, resolvedRules, result);
                    }
                    else if (mod.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(mod.ZipPath) &&
                             File.Exists(mod.ZipPath))
                    {
                        string toolsDir = Path.Combine(paths.EffectiveManagerDataDir, "tools", mod.Id.Replace(':', '_'));
                        (filesCopied, contractsCopied) = DeployFromZip(
                            mod.ZipPath!,
                            mod.ZipRootPrefix ?? "",
                            gameDir,
                            toolsDir,
                            mod,
                            resolvedRules,
                            result);
                        if (filesCopied.Count == 0)
                        {
                            string zeroWarn = $"模组「{mod.Name}」({mod.Id}) 压缩包剥离 BepInEx 底座后实际部署了 0 个文件，可能是纯底座压缩包或目录结构不规范。";
                            result.Warnings.Add(zeroWarn);
                            logWarn?.Invoke(zeroWarn);
                        }
                    }
                    else if (mod.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase))
                    {
                        (filesCopied, contractsCopied) = DeployFromPayloadDirectory(mod.SourcePath, gameDir, mod, resolvedRules, result);
                    }
                    else if (mod.ModType.Equals("bepinex_direct", StringComparison.OrdinalIgnoreCase))
                    {
                        (filesCopied, contractsCopied) = DeployFromDirectory(mod.SourcePath, gameDir, mod, resolvedRules, result);
                    }

                    logInfo?.Invoke($"Extracted & deployed '{mod.Name}' ({mod.Id}): {filesCopied.Count} files.");
                }
                catch (Exception ex)
                {
                    string err = $"部署 {mod.Name} 失败：{ex.Message}";
                    result.Errors.Add(err);
                    logWarn?.Invoke(err);
                    continue;
                }

                foreach (string contract in contractsCopied)
                {
                    AddContractRef(contractRefs, result.ProtectedContracts, contract, mod.Id);
                }

                var manifestEntry = new JsonObject
                {
                    ["mod_type"] = mod.ModType,
                    ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                    ["files"] = StandaloneJsonHelper.ToJsonArray(filesCopied),
                    ["contracts"] = StandaloneJsonHelper.ToJsonArray(contractsCopied),
                };
                string? deployedFp = ComputeModSourceFingerprint(mod);
                if (!string.IsNullOrEmpty(deployedFp))
                {
                    manifestEntry["source_fingerprint"] = deployedFp;
                }
                deployedManifestMods[mod.Id] = manifestEntry;
                result.DeployedMods.Add(mod.Id);
            }
            else
            {
                JsonObject? prevRecord = deployedManifestMods[mod.Id] as JsonObject;
                bool wasTracked = prevRecord != null || mod.Deployed;
                bool isPayloadMod = mod.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(StandaloneJsonHelper.GetString(prevRecord, "mod_type"), "bepinex_payload", StringComparison.OrdinalIgnoreCase);

                bool removedPayloadFiles = false;
                if (isPayloadMod && prevRecord != null)
                {
                    removedPayloadFiles = RemoveTrackedPayloadPluginFiles(gameDir, prevRecord, resolvedRules);
                }

                bool toggled = ToggleInstalledPluginDlls(gameDir, mod, enable: false, resolvedRules);
                if (wasTracked || toggled || removedPayloadFiles)
                {
                    if (!result.DisabledMods.Contains(mod.Id, StringComparer.Ordinal))
                    {
                        result.DisabledMods.Add(mod.Id);
                    }

                    List<string> prevContracts = prevRecord != null
                        ? StandaloneJsonHelper.ReadStringList(prevRecord["contracts"])
                        : new List<string>();
                    deployedManifestMods.Remove(mod.Id);

                    foreach (string contract in prevContracts)
                    {
                        if (contractRefs.TryGetValue(contract, out List<string>? refs))
                        {
                            refs.RemoveAll(id => string.Equals(id, mod.Id, StringComparison.Ordinal));
                            if (refs.Count > 0)
                            {
                                if (!result.ProtectedContracts.Contains(contract, StringComparer.OrdinalIgnoreCase))
                                {
                                    result.ProtectedContracts.Add(contract);
                                }
                            }
                            else
                            {
                                contractRefs.Remove(contract);
                            }
                        }
                    }
                }
            }
        }

        // Apply Native UGC toggles & synthesize _fanchen_override
        DeployNativeUgcAndOverrides(paths, ugcMods, state, manifest, result, logInfo);

        // Deploy or remove In-Game Title-Screen Bridge binaries to match Python deployer._sync_ingame_bridge_binaries
        SyncInGameBridgeBinaries(paths, state, manifest, logInfo);

        // Save manifest
        var newContractRefsObj = new JsonObject();
        foreach (var kv in contractRefs)
        {
            newContractRefsObj[kv.Key] = StandaloneJsonHelper.ToJsonArray(kv.Value);
        }

        manifest["deployed_mods"] = deployedManifestMods;
        manifest["contract_refs"] = newContractRefsObj;
        string? gaHash = ComputeGameAssemblyHash(gameDir);
        if (!string.IsNullOrEmpty(gaHash))
        {
            manifest["last_game_assembly_hash"] = gaHash;
        }
        string? gaFp = ComputeGameAssemblyFingerprint(gameDir);
        if (!string.IsNullOrEmpty(gaFp))
        {
            manifest["last_game_assembly_fingerprint"] = gaFp;
        }
        manifest["last_deployed_at"] = StandaloneJsonHelper.NowIsoUtc();
        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);
        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

        // Delete consumed pending_ops.json files
        DeletePendingFiles(new[]
        {
            paths.EffectivePendingOpsPath,
            Path.Combine(gameDir, "BepInEx", "config", "FanChenModManager.pending_ops.json"),
        });

        // Write bridge.json & export fresh ingame_catalog.json ONLY when enable_ingame_ui is enabled!
        // When enable_ingame_ui == false, NEVER rewrite FanChenModManager.bridge.json / catalog.json into BepInEx/config/.
        bool wantInGameUiAfterDeploy = StandaloneJsonHelper.GetBool(state, "enable_ingame_ui", true);
        if (wantInGameUiAfterDeploy)
        {
            WriteBridgeConfig(paths);
            ExportInGameCatalog(paths, state, resolvedRules, syncToGameDir: true);
        }
        else
        {
            ExportInGameCatalog(paths, state, resolvedRules, syncToGameDir: false);
        }

        result.PreservedConfigs = result.PreservedConfigs.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        result.ProtectedContracts = result.ProtectedContracts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        result.Success = result.Errors.Count == 0;

        var parts = new List<string> { $"应用完成：已启用 {result.DeployedMods.Count} 个功能扩展" };
        if (result.DisabledMods.Count > 0) parts.Add($"已停用 {result.DisabledMods.Count} 个模组");
        if (result.UgcOverrideSlots > 0) parts.Add($"已合成 {result.UgcOverrideSlots} 个角色优选外观");
        if (result.StrippedBepInExFiles > 0) parts.Add($"已剥离 {result.StrippedBepInExFiles} 个重复底座文件");
        if (result.PreservedConfigs.Count > 0) parts.Add($"已保留 {result.PreservedConfigs.Count} 份用户配置");
        result.Message = string.Join("，", parts) + "。";

        return result;
    }

    public static StandaloneDeployResult RescueToVanilla(StandalonePaths paths, Action<string>? logInfo = null)
    {
        paths.FillFallbacks();
        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir))
        {
            return new StandaloneDeployResult
            {
                Success = false,
                Message = "未找到游戏目录，无法执行还原原版。",
                Errors = { "游戏目录不存在" },
            };
        }

        string gameDir = paths.GameDir!;
        string backupDir = Path.Combine(paths.EffectiveManagerDataDir, "vanilla_backup");
        Directory.CreateDirectory(backupDir);

        string iniPath = Path.Combine(gameDir, "doorstop_config.ini");
        if (File.Exists(iniPath))
        {
            string iniBak = Path.Combine(backupDir, "doorstop_config.ini.bak");
            if (!File.Exists(iniBak))
            {
                File.Copy(iniPath, iniBak, overwrite: false);
            }
            SetDoorstopEnabled(gameDir, enabled: false);
        }

        string winhttpPath = Path.Combine(gameDir, "winhttp.dll");
        if (File.Exists(winhttpPath))
        {
            File.Move(winhttpPath, Path.Combine(backupDir, "winhttp.dll"), overwrite: true);
        }

        RemoveManagedUgcOverridePack(paths);

        JsonObject manifest = LoadManifestOrDefault(paths);
        if (manifest["disabled_ugc_mods"] is JsonObject disUgc)
        {
            foreach (var kv in disUgc)
            {
                if (kv.Value is JsonObject rec)
                {
                    string? sp = StandaloneJsonHelper.GetString(rec, "source_path");
                    if (!string.IsNullOrWhiteSpace(sp) && Directory.Exists(sp))
                    {
                        EnableUgcPackOnDisk(sp!);
                    }
                }
            }
        }

        string?[] ugcRoots =
        {
            paths.WorkshopDir,
            Path.Combine(paths.EffectiveManagerDataDir, "local_mods"),
            !string.IsNullOrWhiteSpace(paths.AppDataDir) ? Path.Combine(paths.AppDataDir!, "Mods") : null,
        };
        foreach (string? root in ugcRoots)
        {
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                try
                {
                    foreach (string child in Directory.GetDirectories(root!))
                    {
                        EnableUgcPackOnDisk(child);
                    }
                }
                catch
                {
                    // Ignore inaccessible folder
                }
            }
        }

        TrySyncNativeRegistryPrefsToWindows(
            new NativeRegistryPrefsPayload(),
            out _,
            allowRegistryWrite: ShouldWriteRealHostRegistry(paths));

        manifest["disabled_ugc_mods"] = new JsonObject();
        manifest["ugc_override_state"] = null;
        manifest["native_registry_prefs"] = null;
        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);

        logInfo?.Invoke("Executed RescueToVanilla cleanly.");
        return new StandaloneDeployResult
        {
            Success = true,
            Message = "已恢复原版启动环境（已停用扩展注入并移除合成外观覆盖层；玩家存档与参数配置完好保留）。",
        };
    }

    public static StandaloneProfileRecord SaveProfile(
        StandalonePaths paths,
        string name,
        IReadOnlyList<string> enabledIds,
        string description = "")
    {
        string cleanName = (name ?? "").Trim();
        if (string.IsNullOrEmpty(cleanName))
        {
            throw new ArgumentException("配置方案名称不能为空。");
        }
        paths.FillFallbacks();
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        StandaloneProfileRecord rec = SaveProfileInStateObject(state, cleanName, enabledIds, description);
        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);
        return rec;
    }

    public static bool TrySaveProfile(
        StandalonePaths paths,
        string name,
        IReadOnlyList<string> enabledIds,
        string description,
        out StandaloneProfileRecord? saved,
        out string message)
    {
        saved = null;
        try
        {
            saved = SaveProfile(paths, name, enabledIds, description);
            message = $"已保存配置方案「{saved.Name}」。";
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    public static JsonObject ApplyProfile(StandalonePaths paths, string name)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        ApplyProfileToStateObject(paths, state, name, rules);
        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);
        return state;
    }

    public static bool DeleteProfile(StandalonePaths paths, string name, out string message)
    {
        paths.FillFallbacks();
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        if (!DeleteProfileInStateObject(state, name, out message))
        {
            return false;
        }
        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);
        return true;
    }

    /// <summary>
    /// Safely removes an external local mod (`local:&lt;slug&gt;`) strictly confined inside `data/local_mods/`.
    /// Never touches Workshop or game directories, cleans enabled/profile/UGC state references,
    /// queues or executes deployed plugin cleanup, and deletes the target folder cleanly.
    /// </summary>
    public static bool RemoveLocalModSafe(
        StandalonePaths paths,
        string modId,
        out string message,
        bool gameCurrentlyRunning = true)
    {
        if (paths == null)
        {
            message = "路径上下文无效，无法移除本地模组。";
            return false;
        }
        paths.FillFallbacks();

        string cleanId = (modId ?? "").Trim();
        if (!cleanId.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
        {
            message = "仅支持移除外部本地模组（local:），工坊模组请使用「取消订阅」。";
            return false;
        }

        string slug = cleanId.Substring("local:".Length).Trim();
        if (string.IsNullOrEmpty(slug) ||
            slug.Contains('/') ||
            slug.Contains('\\') ||
            slug.Contains("..", StringComparison.Ordinal) ||
            slug.Contains(':') ||
            slug.Equals(".", StringComparison.Ordinal) ||
            slug.Equals("_imported_archives", StringComparison.OrdinalIgnoreCase) ||
            slug.StartsWith("_extracting_", StringComparison.OrdinalIgnoreCase))
        {
            message = "非法的本地模组标识，已拒绝删除以保护文件安全。";
            return false;
        }

        string localModsRoot = Path.GetFullPath(Path.Combine(paths.EffectiveManagerDataDir, "local_mods"))
            .TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        string targetDir = Path.GetFullPath(Path.Combine(localModsRoot, slug));
        string? targetParent = Path.GetDirectoryName(targetDir.TrimEnd('\\', '/'));

        if (!targetDir.StartsWith(localModsRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals((targetParent ?? "").TrimEnd('\\', '/') + Path.DirectorySeparatorChar, localModsRoot, StringComparison.OrdinalIgnoreCase))
        {
            message = "目标路径超出外部本地模组目录范围，已拒绝删除。";
            return false;
        }

        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        List<StandaloneModRecord> modsBefore = StandaloneModScanner.ScanAllMods(paths, state, rules);
        StandaloneModRecord? modRec = modsBefore.FirstOrDefault(m =>
            m.Id.Equals(cleanId, StringComparison.OrdinalIgnoreCase));
        string displayName = !string.IsNullOrWhiteSpace(modRec?.Name) ? modRec!.Name : slug;

        // 1. Clean references from manager_state.json (enabled_mods, custom profiles, ugc_priority, ugc_winners)
        if (state["enabled_mods"] is JsonObject em)
        {
            em.Remove(cleanId);
        }

        if (state["profiles"] is JsonObject profs)
        {
            foreach (var kv in profs)
            {
                if (kv.Value is JsonObject profObj &&
                    !StandaloneJsonHelper.GetBool(profObj, "builtin", false) &&
                    profObj["enabled_ids"] is JsonArray eids)
                {
                    var filtered = StandaloneJsonHelper.ReadStringList(eids)
                        .Where(x => !x.Equals(cleanId, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    profObj["enabled_ids"] = StandaloneJsonHelper.ToJsonArray(filtered);
                }
            }
        }

        bool ugcRefChanged = false;
        if (state["ugc_priority"] is JsonArray prioArr)
        {
            List<string> oldPrio = StandaloneJsonHelper.ReadStringList(prioArr);
            List<string> newPrio = oldPrio.Where(x => !x.Equals(cleanId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (newPrio.Count != oldPrio.Count)
            {
                state["ugc_priority"] = StandaloneJsonHelper.ToJsonArray(newPrio);
                ugcRefChanged = true;
            }
        }

        if (state["ugc_winners"] is JsonObject winObj)
        {
            var keysToRemove = new List<string>();
            foreach (var kv in winObj)
            {
                string wv = (StandaloneJsonHelper.GetString(winObj, kv.Key) ?? "").Trim();
                if (wv.Equals(cleanId, StringComparison.OrdinalIgnoreCase))
                {
                    keysToRemove.Add(kv.Key);
                }
            }
            foreach (string k in keysToRemove)
            {
                winObj.Remove(k);
                ugcRefChanged = true;
            }
        }

        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

        // 2. Clean or queue deployed plugin files if this was a code mod
        bool needsRestartCleanup = false;
        if (modRec != null && modRec.IsCodeMod)
        {
            if (gameCurrentlyRunning)
            {
                needsRestartCleanup = true;
                AppendPendingDisableForRemovedMod(paths, cleanId, modRec);
            }
            else if (!string.IsNullOrWhiteSpace(paths.GameDir))
            {
                ToggleInstalledPluginDlls(paths.GameDir!, modRec, enable: false, rules);
            }
        }

        // 3. Remove the local_mods/<slug> directory safely (never following reparse points)
        bool dirExisted = Directory.Exists(targetDir);
        if (dirExisted)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(targetDir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(targetDir, recursive: false);
                }
                else
                {
                    Directory.Delete(targetDir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                message = $"已停用本地模组「{displayName}」，但目录正被占用无法立即删除（{ex.Message}），请退出游戏后重试。";
                return false;
            }
        }

        // 4. Clean stale manifest entries & refresh _fanchen_override when UGC refs changed
        try
        {
            if (File.Exists(paths.EffectiveManifestPath))
            {
                JsonObject? manifest = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveManifestPath);
                if (manifest != null)
                {
                    bool manChanged = false;
                    if (manifest["disabled_ugc_mods"] is JsonObject du && du.Remove(cleanId)) manChanged = true;
                    if (manifest["ugc_source_fingerprints"] is JsonObject uf && uf.Remove(cleanId)) manChanged = true;
                    if (!needsRestartCleanup && manifest["deployed_mods"] is JsonObject dm && dm.Remove(cleanId)) manChanged = true;
                    if (ugcRefChanged)
                    {
                        List<StandaloneModRecord> remainingUgc = StandaloneModScanner.ScanAllMods(paths, state, rules)
                            .Where(m => m.IsNativeUgc).ToList();
                        SynthesizeUgcOverridePack(paths, remainingUgc, state, manifest);
                        manChanged = true;
                    }
                    if (manChanged)
                    {
                        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);
                    }
                }
            }
        }
        catch
        {
            // Non-fatal manifest cleanup
        }

        if (!dirExisted && modRec == null)
        {
            message = $"未在本地模组目录中找到「{slug}」，已清理残留状态记录。";
            return true;
        }

        message = needsRestartCleanup
            ? $"已移除本地模组「{displayName}」，已部署的扩展文件将在下次重启游戏时自动清理。"
            : $"已移除本地模组「{displayName}」。";
        return true;
    }

    private static void AppendPendingDisableForRemovedMod(
        StandalonePaths paths,
        string modId,
        StandaloneModRecord modRec)
    {
        var opObj = new JsonObject
        {
            ["op"] = "set_mod_enabled",
            ["mod_id"] = modId,
            ["enabled"] = false,
            ["mod_type"] = modRec.ModType,
            ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(modRec.PluginDirs),
            ["source_path"] = "",
        };

        var targets = new List<string> { paths.EffectivePendingOpsPath };
        if (!string.IsNullOrWhiteSpace(paths.BepInExConfigDir))
        {
            string mirror = Path.Combine(paths.BepInExConfigDir!, "FanChenModManager.pending_ops.json");
            if (!targets.Contains(mirror, StringComparer.OrdinalIgnoreCase))
            {
                targets.Add(mirror);
            }
        }

        foreach (string target in targets)
        {
            try
            {
                JsonObject root = StandaloneJsonHelper.TryParseJsonObjectFile(target) ?? new JsonObject
                {
                    ["schema_version"] = 2,
                    ["operations"] = new JsonArray(),
                };
                if (root["operations"] is not JsonArray arr)
                {
                    arr = new JsonArray();
                    root["operations"] = arr;
                }
                arr.Add(JsonNode.Parse(opObj.ToJsonString()));
                root["updated_at"] = StandaloneJsonHelper.NowIsoUtc();
                StandaloneJsonHelper.AtomicWriteJson(target, root);
            }
            catch
            {
                // Best effort queue append
            }
        }
    }

    public static string? WriteBridgeConfig(StandalonePaths paths)
    {
        paths.FillFallbacks();
        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir))
        {
            return null;
        }

        string bridgePath = !string.IsNullOrWhiteSpace(paths.BridgeFilePath)
            ? paths.BridgeFilePath!
            : Path.Combine(paths.GameDir!, "BepInEx", "config", "FanChenModManager.bridge.json");

        JsonObject existing = StandaloneJsonHelper.TryParseJsonObjectFile(bridgePath) ?? new JsonObject();

        existing["schema_version"] = 1;
        existing["updated_at"] = StandaloneJsonHelper.NowIsoUtc();
        existing["steam_app_id"] = paths.SteamAppId;
        existing["game_dir"] = paths.GameDir;
        existing["workshop_dir"] = paths.WorkshopDir ?? StandaloneJsonHelper.GetString(existing, "workshop_dir") ?? "";
        existing["appdata_dir"] = paths.AppDataDir ?? StandaloneJsonHelper.GetString(existing, "appdata_dir") ?? "";
        if (!string.IsNullOrWhiteSpace(paths.ManagerRoot))
        {
            existing["manager_root"] = paths.ManagerRoot;
        }
        if (!string.IsNullOrWhiteSpace(paths.ManagerDataDir) || !existing.ContainsKey("manager_data_dir"))
        {
            existing["manager_data_dir"] = paths.EffectiveManagerDataDir;
        }
        if (!string.IsNullOrWhiteSpace(paths.PythonExe))
        {
            existing["python_exe"] = paths.PythonExe;
        }
        if (!string.IsNullOrWhiteSpace(paths.AppPy))
        {
            existing["app_py"] = paths.AppPy;
        }
        existing["catalog_path"] = paths.EffectiveCatalogPath;
        existing["state_path"] = paths.EffectiveStatePath;
        existing["pending_ops_path"] = paths.EffectivePendingOpsPath;
        existing["restart_helper_dir"] = paths.RestartHelperDir ?? Path.Combine(paths.GameDir!, "BepInEx", "cache", "FanChenRestartHelper");
        existing["web_panel_url"] = paths.WebPanelUrl;
        existing["ai_gateway_url"] = paths.AiGatewayUrl;

        StandaloneJsonHelper.AtomicWriteJson(bridgePath, existing);
        return bridgePath;
    }

    public static string ExportInGameCatalog(
        StandalonePaths paths,
        JsonObject? stateObj = null,
        StandaloneNpcAndRulesDb? rules = null,
        bool syncToGameDir = true)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb resolvedRules = rules ?? StandaloneNpcAndRulesDb.Load(paths);
        JsonObject resolvedState = stateObj ?? StandaloneModScanner.LoadStateOrDefault(paths);
        StandaloneFullScanSnapshot snap = StandaloneModScanner.ScanFullCatalogSnapshot(paths, resolvedState, resolvedRules);

        // Disambiguate shared PluginDirs using deploy_manifest.json ownership:
        // If another mod explicitly owns a PluginDir in deploy_manifest.json and `m` is NOT recorded there,
        // do NOT falsely report `m.Deployed = true` in catalog.json (e.g. 3860456011 vs 3849124280 in WorldApartTrainer/).
        JsonObject? manifest = File.Exists(paths.EffectiveManifestPath)
            ? StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveManifestPath)
            : null;
        if (manifest?["deployed_mods"] is JsonObject dmObj && dmObj.Count > 0)
        {
            var pdirOwners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in dmObj)
            {
                if (kv.Value is JsonObject recObj)
                {
                    foreach (string pd in StandaloneJsonHelper.ReadStringList(recObj["plugin_dirs"]))
                    {
                        if (string.IsNullOrWhiteSpace(pd))
                        {
                            continue;
                        }
                        if (!pdirOwners.TryGetValue(pd, out HashSet<string>? owners))
                        {
                            owners = new HashSet<string>(StringComparer.Ordinal);
                            pdirOwners[pd] = owners;
                        }
                        owners.Add(kv.Key);
                    }
                }
            }

            int extraDirty = 0;
            foreach (StandaloneModRecord m in snap.Mods)
            {
                if (!m.IsCodeMod || !m.Deployed || m.PluginDirs.Count == 0 || dmObj[m.Id] != null)
                {
                    continue;
                }
                bool ownedByOther = m.PluginDirs.Any(pd =>
                    pdirOwners.TryGetValue(pd, out HashSet<string>? owners) &&
                    owners.Any(o => !string.Equals(o, m.Id, StringComparison.Ordinal)));
                if (ownedByOther)
                {
                    m.Deployed = false;
                    m.Dirty = m.Enabled;
                    m.RequiresFullDeploy = true;
                    if (m.Dirty)
                    {
                        extraDirty++;
                    }
                }
            }

            if (extraDirty > 0)
            {
                snap.IsDirty = true;
                snap.PendingCount += extraDirty;
            }
        }

        var profilesArr = new JsonArray();
        foreach (StandaloneProfileRecord p in snap.Profiles)
        {
            profilesArr.Add(p.ToJsonObject());
        }

        var modsArr = new JsonArray();
        foreach (StandaloneModRecord m in snap.Mods)
        {
            modsArr.Add(m.ToCatalogJsonObject());
        }

        var conflictsArr = new JsonArray();
        foreach (StandaloneConflictRecord c in snap.Conflicts)
        {
            conflictsArr.Add(c.ToJsonObject());
        }

        var payload = new JsonObject
        {
            ["schema_version"] = 2,
            ["generated_at"] = StandaloneJsonHelper.NowIsoUtc(),
            ["active_profile"] = snap.ActiveProfile,
            ["ingame_ui_enabled"] = snap.InGameUiEnabled,
            ["profiles"] = profilesArr,
            ["dirty_state"] = new JsonObject
            {
                ["is_dirty"] = snap.IsDirty,
                ["pending_count"] = snap.PendingCount,
                ["reasons"] = StandaloneJsonHelper.ToJsonArray(snap.DirtyReasons),
            },
            ["mods"] = modsArr,
            ["ugc_overlaps"] = snap.UgcOverlaps.ToCatalogJsonObject(),
            ["conflicts"] = conflictsArr,
        };

        string catalogPath = paths.EffectiveCatalogPath;
        StandaloneJsonHelper.AtomicWriteJson(catalogPath, payload);

        if (syncToGameDir && !string.IsNullOrWhiteSpace(paths.GameDir) && Directory.Exists(paths.GameDir))
        {
            string mirrorPath = Path.Combine(paths.GameDir!, "BepInEx", "config", "FanChenModManager.catalog.json");
            StandaloneJsonHelper.AtomicWriteJson(mirrorPath, payload);
            WorkshopMetaCacheStore.SyncMirrorIfNeeded(paths.GameDir, paths.EffectiveManagerDataDir);
        }

        return catalogPath;
    }

    public static bool ToggleInstalledPluginDlls(
        string gameDir,
        StandaloneModRecord mod,
        bool enable,
        StandaloneNpcAndRulesDb rules)
    {
        string pluginsRoot = Path.Combine(gameDir, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsRoot))
        {
            return false;
        }

        bool changed = false;
        foreach (string pdirName in mod.PluginDirs)
        {
            if (TogglePluginSubdirectoryDlls(pluginsRoot, pdirName, enable, rules))
            {
                changed = true;
            }
        }

        if (mod.PluginDirs.Count == 0 && mod.DllFiles.Count > 0)
        {
            foreach (string dll in mod.DllFiles)
            {
                if (rules.IsSharedContract(dll))
                {
                    continue;
                }
                string baseDll = StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(dll));
                string activePath = Path.Combine(pluginsRoot, baseDll);
                if (rules.IsProtectedInternalOrContractDll(activePath, pluginsRoot))
                {
                    continue;
                }
                string disabledPath = activePath + ".disabled";
                if (enable && File.Exists(disabledPath))
                {
                    File.Move(disabledPath, activePath, overwrite: true);
                    changed = true;
                }
                else if (!enable && File.Exists(activePath))
                {
                    File.Move(activePath, disabledPath, overwrite: true);
                    changed = true;
                }
            }
        }

        return changed;
    }

    public static bool EnableUgcPackOnDisk(string modDir)
    {
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
        {
            return false;
        }
        bool changed = false;
        string actJson = Path.Combine(modDir, "mod.json");
        foreach (string disName in new[] { "mod.json.fanchen_disabled", "mod.json.disabled" })
        {
            string disJson = Path.Combine(modDir, disName);
            if (File.Exists(disJson))
            {
                if (!File.Exists(actJson))
                {
                    File.Move(disJson, actJson);
                }
                else
                {
                    File.Delete(disJson);
                }
                changed = true;
            }
        }

        string actSpaces = Path.Combine(modDir, "spaces");
        foreach (string disSp in new[] { "spaces.fanchen_disabled", "spaces.disabled" })
        {
            string disSpaces = Path.Combine(modDir, disSp);
            if (Directory.Exists(disSpaces) && !Directory.Exists(actSpaces))
            {
                Directory.Move(disSpaces, actSpaces);
                changed = true;
            }
        }

        return changed;
    }

    public static bool DisableUgcPackOnDisk(string modDir)
    {
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
        {
            return false;
        }
        string folderName = Path.GetFileName(modDir.TrimEnd('\\', '/'));
        if (folderName.Equals("_fanchen_override", StringComparison.OrdinalIgnoreCase) ||
            folderName.Equals("__FanChenMergedOverride", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool changed = false;
        string actJson = Path.Combine(modDir, "mod.json");
        string disJson = Path.Combine(modDir, "mod.json.fanchen_disabled");
        if (File.Exists(actJson))
        {
            File.Move(actJson, disJson, overwrite: true);
            changed = true;
        }

        string actSpaces = Path.Combine(modDir, "spaces");
        string disSpaces = Path.Combine(modDir, "spaces.fanchen_disabled");
        if (Directory.Exists(actSpaces) && !Directory.Exists(disSpaces))
        {
            Directory.Move(actSpaces, disSpaces);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Pure function building the exact WorldApart native Unity PlayerPrefs registry values
    /// (MOD_ENABLED_ENTRIES_V2 / MOD_ORDER_V1 / MOD_DISABLED_PACKAGES_V1) without touching HKCU.
    /// 100% aligned with Python build_native_mod_registry_prefs and safe for isolated unit tests.
    /// </summary>
    public static NativeRegistryPrefsPayload BuildNativeRegistryPrefsPayload(
        IReadOnlyList<StandaloneModRecord> mods,
        JsonObject state)
    {
        var payload = new NativeRegistryPrefsPayload();
        var enabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (state["enabled_mods"] is JsonObject emObj)
        {
            foreach (var kv in emObj)
            {
                enabledMap[kv.Key] = StandaloneJsonHelper.GetBool(emObj, kv.Key, false);
            }
        }

        List<StandaloneModRecord> ugcMods = mods.Where(m => m.IsNativeUgc).ToList();
        var enabledUgcMods = new List<StandaloneModRecord>();
        var disabledSeen = new HashSet<string>(StringComparer.Ordinal);

        foreach (StandaloneModRecord mod in ugcMods)
        {
            bool wantEnabled = enabledMap.TryGetValue(mod.Id, out bool explicitEn) ? explicitEn : mod.Enabled;
            string nativeModId = ResolveNativeModIdForMod(mod);
            if (wantEnabled)
            {
                enabledUgcMods.Add(mod);
            }
            else if (!string.IsNullOrWhiteSpace(nativeModId) && disabledSeen.Add(nativeModId))
            {
                payload.DisabledPackagesV1.Add(nativeModId);
            }
        }

        // Compute ordered mod list (state ugc_priority first, then remaining enabled UGC mods by Priority desc, Id asc)
        var enabledById = enabledUgcMods.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var orderSeen = new HashSet<string>(StringComparer.Ordinal);
        var orderedModRecords = new List<StandaloneModRecord>();

        if (state["ugc_priority"] is JsonArray prioArr)
        {
            foreach (string mid in StandaloneJsonHelper.ReadStringList(prioArr))
            {
                if (enabledById.TryGetValue(mid, out StandaloneModRecord? m) && orderSeen.Add(m.Id))
                {
                    orderedModRecords.Add(m);
                }
            }
        }

        foreach (StandaloneModRecord m in enabledUgcMods
            .OrderByDescending(x => x.Priority)
            .ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            if (orderSeen.Add(m.Id))
            {
                orderedModRecords.Add(m);
            }
        }

        var nativeOrderSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (StandaloneModRecord m in orderedModRecords)
        {
            string nativeId = ResolveNativeModIdForMod(m);
            if (!string.IsNullOrWhiteSpace(nativeId) && nativeOrderSeen.Add(nativeId))
            {
                payload.ModOrderV1.Add(nativeId);
            }
        }

        // Compute effective winner for every NPC slot across enabled UGC mods (both overlapped and unique slots)
        var manualWinners = new Dictionary<string, string>(StringComparer.Ordinal);
        if (state["ugc_winners"] is JsonObject winObj)
        {
            foreach (var kv in winObj)
            {
                string normKey = kv.Key.Replace('\\', '/').Trim('/');
                string wid = (StandaloneJsonHelper.GetString(winObj, kv.Key) ?? "").Trim();
                if (!string.IsNullOrEmpty(normKey) && !string.IsNullOrEmpty(wid))
                {
                    manualWinners[normKey] = wid;
                }
            }
        }

        // Group all enabled UGC slots strictly by npcId so MOD_ENABLED_ENTRIES_V2 emits at most 1 active entry per npcId.
        // Priority per npcId:
        //   1) Winning mod: explicit state["ugc_winners"] match for this npcId (preferring canonical npc_<id> key),
        //      otherwise the highest-priority enabled mod in orderedModRecords.
        //   2) Winning slot within that mod: canonical folder name `npc_<id>` (no `_02`/`_2` variant suffix) first,
        //      then explicit manual winner key, then shortest folder name, then ordinal targetKey.
        var npcCandidates = new SortedDictionary<string, List<(string TargetKey, bool IsCanonical, StandaloneModRecord Mod, int ModRank)>>(StringComparer.Ordinal);
        for (int modRank = 0; modRank < orderedModRecords.Count; modRank++)
        {
            StandaloneModRecord mod = orderedModRecords[modRank];
            foreach (string rawTarget in mod.UgcTargets)
            {
                string normTarget = rawTarget.Replace('\\', '/').Trim('/');
                if (!normTarget.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string leaf = normTarget.Contains('/') ? normTarget[(normTarget.LastIndexOf('/') + 1)..] : normTarget;
                Match npcMatch = NpcDigitsRegex.Match(leaf);
                if (!npcMatch.Success)
                {
                    npcMatch = NpcDigitsRegex.Match(normTarget);
                }
                if (!npcMatch.Success)
                {
                    continue;
                }

                string npcDigits = npcMatch.Groups[1].Value;
                bool isCanonical = leaf.Equals($"npc_{npcDigits}", StringComparison.OrdinalIgnoreCase);

                if (!npcCandidates.TryGetValue(npcDigits, out var list))
                {
                    list = new List<(string, bool, StandaloneModRecord, int)>();
                    npcCandidates[npcDigits] = list;
                }
                if (!list.Any(x => x.TargetKey.Equals(normTarget, StringComparison.Ordinal) &&
                                   x.Mod.Id.Equals(mod.Id, StringComparison.Ordinal)))
                {
                    list.Add((normTarget, isCanonical, mod, modRank));
                }
            }
        }

        // Pre-index manual winners by npcId so explicit ugc_winners always governs the winning mod for that character
        var manualWinnersByNpc = new Dictionary<string, List<(string TargetKey, bool IsCanonical, string WinnerModId)>>(StringComparer.Ordinal);
        foreach (var kv in manualWinners)
        {
            string normKey = kv.Key;
            string leaf = normKey.Contains('/') ? normKey[(normKey.LastIndexOf('/') + 1)..] : normKey;
            Match npcMatch = NpcDigitsRegex.Match(leaf);
            if (!npcMatch.Success)
            {
                npcMatch = NpcDigitsRegex.Match(normKey);
            }
            if (!npcMatch.Success)
            {
                continue;
            }
            string npcDigits = npcMatch.Groups[1].Value;
            bool isCanonical = leaf.Equals($"npc_{npcDigits}", StringComparison.OrdinalIgnoreCase);
            if (!manualWinnersByNpc.TryGetValue(npcDigits, out var wList))
            {
                wList = new List<(string, bool, string)>();
                manualWinnersByNpc[npcDigits] = wList;
            }
            wList.Add((normKey, isCanonical, kv.Value));
        }

        var emittedEntries = new HashSet<string>(StringComparer.Ordinal);

        foreach (var kv in npcCandidates)
        {
            string npcDigits = kv.Key;
            var cands = kv.Value;
            if (cands.Count == 0)
            {
                continue;
            }

            // 1) Resolve winning mod for this npcId
            StandaloneModRecord? winningMod = null;
            string? explicitWinningKey = null;

            if (manualWinnersByNpc.TryGetValue(npcDigits, out var manualList))
            {
                foreach (var mw in manualList
                    .OrderByDescending(x => x.IsCanonical)
                    .ThenBy(x => x.TargetKey, StringComparer.Ordinal))
                {
                    var matchedCand = cands.FirstOrDefault(c => c.Mod.Id.Equals(mw.WinnerModId, StringComparison.Ordinal));
                    if (matchedCand.Mod != null)
                    {
                        winningMod = matchedCand.Mod;
                        explicitWinningKey = mw.TargetKey;
                        break;
                    }
                }
            }

            if (winningMod == null)
            {
                winningMod = cands
                    .OrderBy(c => c.ModRank)
                    .ThenByDescending(c => c.IsCanonical)
                    .ThenBy(c => c.TargetKey, StringComparer.Ordinal)
                    .First().Mod;
            }

            string winnerNativeId = ResolveNativeModIdForMod(winningMod);
            if (string.IsNullOrWhiteSpace(winnerNativeId))
            {
                continue;
            }

            // 2) Among winningMod's slots for this npcId, strictly prefer canonical `npc_<id>` (no _02/_2 suffix)
            var bestSlot = cands
                .Where(c => c.Mod.Id.Equals(winningMod.Id, StringComparison.Ordinal))
                .OrderByDescending(c => c.IsCanonical)
                .ThenByDescending(c => !string.IsNullOrEmpty(explicitWinningKey) &&
                                       c.TargetKey.Equals(explicitWinningKey, StringComparison.Ordinal))
                .ThenBy(c => c.TargetKey.Length)
                .ThenBy(c => c.TargetKey, StringComparer.Ordinal)
                .First();

            string unitId = bestSlot.TargetKey.Replace('/', '.');
            string entryLine = $"{winnerNativeId}:{unitId}#{npcDigits}";
            if (emittedEntries.Add(entryLine))
            {
                payload.EnabledEntriesV2.Add(entryLine);
            }
        }

        return payload;
    }

    public static bool ShouldWriteRealHostRegistry(StandalonePaths? paths = null)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }
        foreach (string envName in new[] { "FANCHEN_DISABLE_REGISTRY_SYNC", "FANCHEN_DISABLE_REGISTRY_WRITE" })
        {
            string? disabledEnv = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(disabledEnv) &&
                (disabledEnv.Trim().Equals("1", StringComparison.Ordinal) ||
                 disabledEnv.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ||
                 disabledEnv.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        // Safety net: never pollute real HKCU when running against synthetic temp workspaces
        string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (paths != null)
        {
            foreach (string? probe in new[] { paths.AppDataDir, paths.GameDir, paths.ManagerDataDir })
            {
                if (!string.IsNullOrWhiteSpace(probe))
                {
                    try
                    {
                        string full = Path.GetFullPath(probe!).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                        if (full.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                    catch
                    {
                        // Ignore malformed path
                    }
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Writes WorldApart's 3 native Unity PlayerPrefs keys as UTF-8 + NUL REG_BINARY values under
    /// HKCU\Software\Nuverse\WorldApart. Strictly gated by allowRegistryWrite and FANCHEN_DISABLE_REGISTRY_SYNC.
    /// </summary>
    public static bool TrySyncNativeRegistryPrefsToWindows(
        NativeRegistryPrefsPayload payload,
        out string message,
        bool allowRegistryWrite = true)
    {
        if (!allowRegistryWrite || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            message = "已跳过写入 Windows 注册表（非生产或非 Windows 环境）。";
            return false;
        }

        foreach (string envName in new[] { "FANCHEN_DISABLE_REGISTRY_SYNC", "FANCHEN_DISABLE_REGISTRY_WRITE" })
        {
            string? disabledEnv = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(disabledEnv) &&
                (disabledEnv.Trim().Equals("1", StringComparison.Ordinal) ||
                 disabledEnv.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ||
                 disabledEnv.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                message = $"已跳过写入 Windows 注册表（{envName}）。";
                return false;
            }
        }

        IntPtr hKey = IntPtr.Zero;
        try
        {
            int rc = RegCreateKeyExW(
                HkeyCurrentUser,
                NativeRegistrySubKey,
                0,
                null,
                0,
                KeyWrite,
                IntPtr.Zero,
                out hKey,
                out _);
            if (rc != 0 || hKey == IntPtr.Zero)
            {
                message = $"打开注册表路径 HKCU\\{NativeRegistrySubKey} 失败（错误码 {rc}）。";
                return false;
            }

            WriteUnityPlayerPrefBinaryString(hKey, PrefKeyModEnabledEntriesV2, payload.EnabledEntriesText);
            WriteUnityPlayerPrefBinaryString(hKey, PrefKeyModOrderV1, payload.ModOrderText);
            WriteUnityPlayerPrefBinaryString(hKey, PrefKeyModDisabledPackagesV1, payload.DisabledPackagesText);

            message = $"已同步原生游戏注册表偏好（{payload.EnabledEntriesV2.Count} 条化身、{payload.ModOrderV1.Count} 个顺序、{payload.DisabledPackagesV1.Count} 个停用包）。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"写入原生注册表偏好异常：{ex.Message}";
            return false;
        }
        finally
        {
            if (hKey != IntPtr.Zero)
            {
                RegCloseKey(hKey);
            }
        }
    }

    private static void WriteUnityPlayerPrefBinaryString(IntPtr hKey, string valueName, string text)
    {
        byte[] utf8 = Utf8NoBom.GetBytes(text ?? "");
        byte[] withNull = new byte[utf8.Length + 1];
        Buffer.BlockCopy(utf8, 0, withNull, 0, utf8.Length);
        withNull[utf8.Length] = 0;

        int rc = RegSetValueExW(hKey, valueName, 0, RegBinary, withNull, (uint)withNull.Length);
        if (rc != 0)
        {
            throw new IOException($"RegSetValueExW({valueName}) failed with code {rc}");
        }
    }

    private static string ResolveNativeModIdForMod(StandaloneModRecord mod)
    {
        if (!string.IsNullOrWhiteSpace(mod.NativeModId))
        {
            return mod.NativeModId.Trim();
        }
        if (!string.IsNullOrWhiteSpace(mod.SourcePath))
        {
            string modJson = Path.Combine(mod.SourcePath, "mod.json");
            if (File.Exists(modJson))
            {
                JsonObject? meta = StandaloneJsonHelper.TryParseJsonObjectFile(modJson);
                string? mid = StandaloneJsonHelper.GetString(meta, "modId");
                if (!string.IsNullOrWhiteSpace(mid))
                {
                    return mid!.Trim();
                }
            }
        }
        return mod.Id;
    }

    /// <summary>
    /// v1.3.0 native integration: NEVER synthesizes fake AppData/Mods/_fanchen_override directories anymore.
    /// Removes any legacy _fanchen_override / __FanChenMergedOverride folders and syncs native WorldApart
    /// PlayerPrefs registry keys (MOD_ENABLED_ENTRIES_V2 / MOD_ORDER_V1 / MOD_DISABLED_PACKAGES_V1).
    /// </summary>
    internal static int SynthesizeUgcOverridePack(
        StandalonePaths paths,
        IReadOnlyList<StandaloneModRecord> ugcMods,
        JsonObject state,
        JsonObject? manifest = null)
    {
        // Always clean legacy pseudo-override directories so the in-game Avatar list stays spotless
        RemoveManagedUgcOverridePack(paths);

        StandaloneUgcOverlapsResult overlapInfo = StandaloneModScanner.ComputeUgcOverlaps(ugcMods, state);
        var winningSlots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (StandaloneUgcOverlap ov in overlapInfo.Overlaps)
        {
            winningSlots[ov.TargetKey] = ov.EffectiveWinnerModId;
        }

        NativeRegistryPrefsPayload prefs = BuildNativeRegistryPrefsPayload(ugcMods, state);
        TrySyncNativeRegistryPrefsToWindows(prefs, out _, allowRegistryWrite: ShouldWriteRealHostRegistry(paths));

        if (manifest != null)
        {
            manifest["ugc_override_state"] = new JsonObject
            {
                ["priority_order"] = StandaloneJsonHelper.ToJsonArray(overlapInfo.PriorityOrder),
                ["per_npc_overrides"] = ToJsonStringMap(overlapInfo.PerNpcOverrides),
                ["winning_slots"] = ToJsonStringMap(winningSlots),
            };
            manifest["native_registry_prefs"] = new JsonObject
            {
                ["enabled_entries_v2"] = StandaloneJsonHelper.ToJsonArray(prefs.EnabledEntriesV2),
                ["mod_order_v1"] = StandaloneJsonHelper.ToJsonArray(prefs.ModOrderV1),
                ["disabled_packages_v1"] = StandaloneJsonHelper.ToJsonArray(prefs.DisabledPackagesV1),
            };
        }

        return prefs.EnabledEntriesV2.Count;
    }

    private static void DeployNativeUgcAndOverrides(
        StandalonePaths paths,
        List<StandaloneModRecord> ugcMods,
        JsonObject state,
        JsonObject manifest,
        StandaloneDeployResult result,
        Action<string>? logInfo)
    {
        var enabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (state["enabled_mods"] is JsonObject emObj)
        {
            foreach (var kv in emObj)
            {
                enabledMap[kv.Key] = StandaloneJsonHelper.GetBool(emObj, kv.Key, false);
            }
        }

        JsonObject ugcSourceFingerprints = manifest["ugc_source_fingerprints"] is JsonObject existingUgcFp
            ? (JsonObject)JsonNode.Parse(existingUgcFp.ToJsonString())!
            : new JsonObject();

        var disabledUgcManifestMap = new JsonObject();
        // v1.3.0: Auto-heal ALL legacy mod.json.fanchen_disabled -> mod.json; NEVER rename Workshop mod.json again!
        foreach (StandaloneModRecord mod in ugcMods)
        {
            if (!string.IsNullOrWhiteSpace(mod.SourcePath) && Directory.Exists(mod.SourcePath))
            {
                if (EnableUgcPackOnDisk(mod.SourcePath))
                {
                    logInfo?.Invoke($"Healed legacy disabled mod.json for '{mod.Name}' ({mod.Id}).");
                }
            }

            bool wantEnabled = enabledMap.TryGetValue(mod.Id, out bool explicitEn) ? explicitEn : mod.Enabled;
            mod.IsUgcDisabledOnDisk = false;
            if (wantEnabled)
            {
                mod.Enabled = true;
                mod.Deployed = true;
                string? ugcFp = ComputeModSourceFingerprint(mod);
                if (!string.IsNullOrEmpty(ugcFp))
                {
                    ugcSourceFingerprints[mod.Id] = ugcFp;
                }
            }
            else
            {
                if (mod.Enabled && !result.DisabledMods.Contains(mod.Id, StringComparer.Ordinal))
                {
                    result.DisabledMods.Add(mod.Id);
                }
                ugcSourceFingerprints.Remove(mod.Id);
                disabledUgcManifestMap[mod.Id] = ResolveNativeModIdForMod(mod);
                mod.Enabled = false;
                mod.Deployed = false;
            }
        }

        manifest["disabled_ugc_mods"] = disabledUgcManifestMap;
        manifest["ugc_source_fingerprints"] = ugcSourceFingerprints;

        int syncedEntries = SynthesizeUgcOverridePack(paths, ugcMods, state, manifest);
        result.UgcOverrideSlots = syncedEntries;
        if (syncedEntries > 0)
        {
            logInfo?.Invoke($"Synced native WorldApart ModRegistry prefs ({syncedEntries} active avatar entries).");
        }
    }

    private static (List<string> DeployedFiles, List<string> DeployedContracts) DeployFromDirectory(
        string sourceRoot,
        string gameDir,
        StandaloneModRecord mod,
        StandaloneNpcAndRulesDb rules,
        StandaloneDeployResult result)
    {
        var deployedFiles = new List<string>();
        var deployedContracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(sourceRoot))
        {
            return (deployedFiles, new List<string>());
        }

        bool isDirectMod = mod.ModType.Equals("bepinex_direct", StringComparison.OrdinalIgnoreCase);
        bool hasRootBepInEx = isDirectMod && FindChildDirCaseInsensitive(sourceRoot, "BepInEx") != null;
        if (isDirectMod && !hasRootBepInEx && IsSubdirDirectPluginMod(sourceRoot, mod))
        {
            return DeploySubdirDirectPlugins(sourceRoot, gameDir, mod, rules, result);
        }

        bool looseDirectMode = isDirectMod && !hasRootBepInEx;
        string defaultDirectSubdir = DeriveDirectPluginSubdir(mod, sourceRoot);

        // Pre-detect any top-level bootstrap/embedded-runtime folders inside a loose direct mod
        // (e.g. BepInExBootstrap/, 安装文件/, 环境前置/, python-3.15-embed-win32/) so they never leak into plugins/
        var skippedTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (looseDirectMode)
        {
            try
            {
                foreach (string child in Directory.GetDirectories(sourceRoot))
                {
                    string cname = Path.GetFileName(child);
                    if (TopLevelClutterDirs.Contains(cname) ||
                        cname.StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
                        StandaloneModScanner.IsBackupArtifactName(cname) ||
                        Directory.Exists(Path.Combine(child, "BepInEx", "core")) ||
                        Directory.Exists(Path.Combine(child, "dotnet")) ||
                        File.Exists(Path.Combine(child, "winhttp.dll")) ||
                        File.Exists(Path.Combine(child, "doorstop_config.ini")))
                    {
                        skippedTopDirs.Add(cname);
                    }
                }
            }
            catch
            {
                // Best effort
            }
        }

        foreach (string srcFile in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            string rawRel = Path.GetRelativePath(sourceRoot, srcFile).Replace('\\', '/');
            string fname = Path.GetFileName(srcFile);

            if (IsBaselineRelPath(rawRel) || IsProtectedPreloaderOrManagerRelPath(rawRel))
            {
                result.StrippedBepInExFiles++;
                continue;
            }
            if (looseDirectMode)
            {
                int slashPos = rawRel.IndexOf('/');
                if (slashPos > 0 && skippedTopDirs.Contains(rawRel.Substring(0, slashPos)))
                {
                    result.StrippedBepInExFiles++;
                    continue;
                }
                if (slashPos < 0 &&
                    (fname.Equals("mod.json", StringComparison.OrdinalIgnoreCase) ||
                     fname.Equals("mod.json.fanchen_disabled", StringComparison.OrdinalIgnoreCase) ||
                     fname.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                {
                    if (StandaloneModScanner.IsPureBaselineZipFileName(fname))
                    {
                        result.StrippedBepInExFiles++;
                    }
                    continue;
                }
            }
            if (isDirectMod &&
                (IsTopLevelClutterRelPath(rawRel) ||
                 StandaloneModScanner.IsPureBaselineZipFileName(fname) ||
                 StandaloneModScanner.IsBackupArtifactName(fname)))
            {
                continue;
            }
            // In loose direct mode, filter out blacklisted runtime DLLs (e.g. LocalModManager.dll, python*.dll, Microsoft.*.dll)
            if (looseDirectMode &&
                fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !rules.IsSharedContract(fname) &&
                !StandaloneModScanner.IsValidBepInExPluginClassification(StandaloneModScanner.ClassifyDllPeFile(srcFile)))
            {
                continue;
            }

            string rel = rawRel;
            if (isDirectMod && !rel.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase))
            {
                if (!rel.Contains('/') && rules.IsSharedContract(fname))
                {
                    rel = $"BepInEx/plugins/{fname}";
                }
                else if (looseDirectMode || fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    string subdir = !string.IsNullOrWhiteSpace(defaultDirectSubdir)
                        ? defaultDirectSubdir
                        : Path.GetFileNameWithoutExtension(fname);
                    rel = $"BepInEx/plugins/{subdir}/{rel}";
                }
            }

            // v1.4.1 Strict Whitelist for gameDir (A1/) root when deploying hasRootBepInEx or bepinex_mirror:
            // Anything outside BepInEx/ MUST belong to AllowedGameRootRuntimeDirs (e.g. A1IndexTTSMod/, BwsDualVideo/,
            // StreamingAssets/, WorldApart_Data/); all root docs, images, backups, scripts & tools are strictly skipped!
            if (!rel.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase))
            {
                int relSlash = rel.IndexOf('/');
                bool allowedRootRuntime = relSlash > 0 &&
                                          AllowedGameRootRuntimeDirs.Contains(rel.Substring(0, relSlash));
                if (!allowedRootRuntime || IsRootClutterRelPath(rel))
                {
                    continue;
                }
            }

            if (IsBaselineRelPath(rel) || IsProtectedPreloaderOrManagerRelPath(rel))
            {
                result.StrippedBepInExFiles++;
                continue;
            }
            if (IsIgnoredModFile(rel))
            {
                continue;
            }

            string dest = Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (IsPreservedUserConfig(rel) && File.Exists(dest))
            {
                result.PreservedConfigs.Add(rel);
                continue;
            }

            string? destParent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(destParent))
            {
                Directory.CreateDirectory(destParent);
            }
            File.Copy(srcFile, dest, overwrite: true);
            deployedFiles.Add(rel);

            if (fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                RemoveStaleDisabledTwins(dest);
            }

            if (rel.StartsWith("bepinex/plugins/", StringComparison.OrdinalIgnoreCase) &&
                CountSlashes(rel) == 2 &&
                rules.IsSharedContract(fname))
            {
                deployedContracts.Add(fname);
            }
        }

        return (deployedFiles, deployedContracts.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    private static bool IsSubdirDirectPluginMod(string sourceRoot, StandaloneModRecord mod)
    {
        if (mod.DllFiles.Any(d => d.Contains('/') || d.Contains('\\')))
        {
            return true;
        }
        try
        {
            bool hasRootDll = Directory.EnumerateFiles(sourceRoot, "*.dll", SearchOption.TopDirectoryOnly)
                .Any(f =>
                {
                    string fn = Path.GetFileName(f);
                    return !fn.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) &&
                           !StandaloneModScanner.IsBackupArtifactName(fn);
                });
            if (hasRootDll)
            {
                return false;
            }
            return Directory.GetDirectories(sourceRoot)
                .Where(d => !StandaloneModScanner.IsExcludedDirectPluginSubdirName(Path.GetFileName(d)))
                .Any(d => Directory.EnumerateFiles(d, "*.dll", SearchOption.TopDirectoryOnly)
                    .Any(f =>
                    {
                        string fn = Path.GetFileName(f);
                        return !fn.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) &&
                               !StandaloneModScanner.IsBackupArtifactName(fn);
                    }));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deploys subdirectory bepinex_direct packages (e.g. 3848562250 with 01-插件/*.dll + 02-素材模板/ + BepInEx-runtime.zip):
    /// - Copies each non-contract DLL to BepInEx/plugins/&lt;dll_stem&gt;/&lt;dll_name&gt; (and shared contracts to BepInEx/plugins/).
    /// - Strictly skips 05-源码/, 03-工具/, pure-baseline zips, *.bak*, *.ps1, *.bat.
    /// - If sibling 02-素材模板/ exists and &lt;game_dir&gt;/&lt;primary_dll_stem&gt;/ does NOT yet exist, initializes it without overwriting!
    /// </summary>
    private static (List<string> DeployedFiles, List<string> DeployedContracts) DeploySubdirDirectPlugins(
        string sourceRoot,
        string gameDir,
        StandaloneModRecord mod,
        StandaloneNpcAndRulesDb rules,
        StandaloneDeployResult result)
    {
        var deployedFiles = new List<string>();
        var deployedContracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string resolvedSourceRoot = Path.GetFullPath(sourceRoot).TrimEnd('\\') + "\\";
        string resolvedGameRoot = Path.GetFullPath(gameDir).TrimEnd('\\') + "\\";
        var sourceDllPaths = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Prefer relative DLL paths already identified by scanner (e.g. "01-插件/DualCultivationVideo.dll")
        foreach (string relDll in mod.DllFiles)
        {
            string norm = relDll.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(norm) || ContainsTraversalSegment(norm))
            {
                continue;
            }
            string full = Path.GetFullPath(Path.Combine(sourceRoot, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (full.StartsWith(resolvedSourceRoot, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(full) &&
                seenPaths.Add(full))
            {
                sourceDllPaths.Add(full);
            }
        }

        // Also pick up any shared contract DLLs residing in the same plugin subfolder(s)
        List<string> pluginParentDirs = sourceDllPaths
            .Select(Path.GetDirectoryName)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pluginParentDirs.Count == 0)
        {
            try
            {
                pluginParentDirs = Directory.GetDirectories(sourceRoot)
                    .Where(d => !StandaloneModScanner.IsExcludedDirectPluginSubdirName(Path.GetFileName(d)))
                    .OrderBy(d => StandaloneModScanner.IsPreferredPluginSubdirName(Path.GetFileName(d)) ? 0 : 1)
                    .ThenBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                pluginParentDirs = new List<string>();
            }
        }

        foreach (string pdir in pluginParentDirs)
        {
            if (string.IsNullOrWhiteSpace(pdir) || !Directory.Exists(pdir))
            {
                continue;
            }
            try
            {
                string[] dlls = Directory.GetFiles(pdir!, "*.dll", SearchOption.TopDirectoryOnly);
                Array.Sort(dlls, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
                bool foundInDir = false;
                foreach (string full in dlls)
                {
                    string fname = Path.GetFileName(full);
                    if (fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
                        StandaloneModScanner.IsBackupArtifactName(fname))
                    {
                        continue;
                    }
                    foundInDir = true;
                    if (seenPaths.Add(full))
                    {
                        sourceDllPaths.Add(full);
                    }
                }
                if (foundInDir && StandaloneModScanner.IsPreferredPluginSubdirName(Path.GetFileName(pdir!)))
                {
                    break;
                }
            }
            catch
            {
                // Ignore inaccessible dir
            }
        }

        // Count pure-baseline zips skipped for transparency
        try
        {
            foreach (string z in Directory.EnumerateFiles(sourceRoot, "*.zip", SearchOption.TopDirectoryOnly))
            {
                if (StandaloneModScanner.IsPureBaselineZipFileName(Path.GetFileName(z)))
                {
                    result.StrippedBepInExFiles++;
                }
            }
        }
        catch
        {
            // Best effort
        }

        string? primaryStem = null;
        foreach (string srcDll in sourceDllPaths)
        {
            string fname = Path.GetFileName(srcDll);
            if (string.IsNullOrWhiteSpace(fname) ||
                fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
                StandaloneModScanner.IsBackupArtifactName(fname))
            {
                continue;
            }

            string relDest;
            if (rules.IsSharedContract(fname))
            {
                relDest = $"BepInEx/plugins/{fname}";
                deployedContracts.Add(fname);
            }
            else
            {
                string stem = Path.GetFileNameWithoutExtension(fname);
                if (string.IsNullOrWhiteSpace(stem))
                {
                    continue;
                }
                primaryStem ??= stem;
                relDest = $"BepInEx/plugins/{stem}/{fname}";
            }

            string dest = Path.GetFullPath(Path.Combine(gameDir, relDest.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string? destParent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(destParent))
            {
                Directory.CreateDirectory(destParent);
            }
            File.Copy(srcDll, dest, overwrite: true);
            RemoveStaleDisabledTwins(dest);
            deployedFiles.Add(relDest);
        }

        // 2. First-time non-destructive template initialization: 02-素材模板/ -> <game_dir>/<dll_stem>/
        string? templateDir = FindChildDirCaseInsensitive(sourceRoot, "02-素材模板");
        if (!string.IsNullOrWhiteSpace(templateDir) &&
            Directory.Exists(templateDir) &&
            !string.IsNullOrWhiteSpace(primaryStem) &&
            !ContainsTraversalSegment(primaryStem!))
        {
            string targetTemplateDir = Path.GetFullPath(Path.Combine(gameDir, primaryStem!));
            if (targetTemplateDir.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase) &&
                !Directory.Exists(targetTemplateDir))
            {
                string effectiveTemplateSrc = templateDir!;
                try
                {
                    string[] topFiles = Directory.GetFiles(templateDir!);
                    string[] topDirs = Directory.GetDirectories(templateDir!);
                    if (topFiles.Length == 0 &&
                        topDirs.Length == 1 &&
                        Path.GetFileName(topDirs[0]).Equals(primaryStem, StringComparison.OrdinalIgnoreCase))
                    {
                        effectiveTemplateSrc = topDirs[0];
                    }
                }
                catch
                {
                    // Fallback to templateDir directly
                }
                CopyTemplateDirectoryFirstTime(effectiveTemplateSrc, targetTemplateDir);
            }
        }

        return (deployedFiles, deployedContracts.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    private static void CopyTemplateDirectoryFirstTime(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string srcFile in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string fname = Path.GetFileName(srcFile);
            if (StandaloneModScanner.IsBackupArtifactName(fname) ||
                fname.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ||
                fname.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string rel = Path.GetRelativePath(srcDir, srcFile);
            string dest = Path.Combine(dstDir, rel);
            string? parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }
            if (!File.Exists(dest))
            {
                File.Copy(srcFile, dest, overwrite: false);
            }
        }
    }

    private static (List<string> DeployedFiles, List<string> DeployedContracts) DeployFromZip(
        string zipPath,
        string zipRootPrefix,
        string gameDir,
        string toolsDir,
        StandaloneModRecord mod,
        StandaloneNpcAndRulesDb rules,
        StandaloneDeployResult result)
    {
        var deployedFiles = new List<string>();
        var deployedContracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string mainPluginDir = mod.PluginDirs.Count > 0 ? mod.PluginDirs[0] : "BuWenFanChen";

        string resolvedGameRoot = Path.GetFullPath(gameDir).TrimEnd('\\') + "\\";
        string resolvedToolsRoot = Path.GetFullPath(toolsDir).TrimEnd('\\') + "\\";

        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: StandaloneJsonHelper.GetGb18030OrFallback());

        foreach (ZipArchiveEntry entry in za.Entries)
        {
            string decoded = StandaloneJsonHelper.NormalizeZipEntryName(entry.FullName);
            if (string.IsNullOrWhiteSpace(decoded) || decoded.EndsWith("/", StringComparison.Ordinal))
            {
                continue;
            }

            string name = decoded.TrimStart('/');
            string rel;
            if (!string.IsNullOrEmpty(zipRootPrefix))
            {
                if (!name.StartsWith(zipRootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                rel = name.Substring(zipRootPrefix.Length).TrimStart('/');
            }
            else
            {
                rel = name;
            }

            if (string.IsNullOrWhiteSpace(rel) || ContainsTraversalSegment(rel))
            {
                continue;
            }

            if (IsBaselineRelPath(rel) || IsProtectedPreloaderOrManagerRelPath(rel))
            {
                result.StrippedBepInExFiles++;
                continue;
            }
            if (IsIgnoredModFile(rel))
            {
                continue;
            }

            // 1. Standard BepInEx tree
            if (rel.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase))
            {
                string dest = Path.GetFullPath(Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsPreservedUserConfig(rel) && File.Exists(dest))
                {
                    result.PreservedConfigs.Add(rel);
                    continue;
                }

                ExtractZipEntryToFile(entry, dest);
                deployedFiles.Add(rel);

                string fname = Path.GetFileName(dest);
                if (fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    RemoveStaleDisabledTwins(dest);
                }

                if (rel.StartsWith("bepinex/plugins/", StringComparison.OrdinalIgnoreCase) &&
                    CountSlashes(rel) == 2 &&
                    rules.IsSharedContract(fname))
                {
                    deployedContracts.Add(fname);
                }
                continue;
            }

            // 2. Root UI background textures (console-bg.png, panel_bg*.png, bar_texture.png)
            if (MatchesUiSkinAsset(rel))
            {
                string fname = Path.GetFileName(rel);
                string skinRel = $"BepInEx/plugins/{mainPluginDir}/config/{fname}";
                string dest = Path.GetFullPath(Path.Combine(gameDir, skinRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (File.Exists(dest))
                {
                    result.PreservedConfigs.Add(skinRel);
                    continue;
                }
                ExtractZipEntryToFile(entry, dest);
                deployedFiles.Add(skinRel);
                continue;
            }

            // 3. Companion GUI tools (写卡小工具/*, 诊断.exe, 目前游戏世界书范本/*)
            // v1.4.1: Extract ONLY into manager toolsDir (data/tools/<mod_id>/); NEVER pollute gameDir (A1/)!
            if (IsCompanionToolRelPath(rel, rules.HeadlessExecutables))
            {
                string relWin = rel.Replace('/', Path.DirectorySeparatorChar);
                string toolDest = Path.GetFullPath(Path.Combine(toolsDir, relWin));
                if (!toolDest.StartsWith(resolvedToolsRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                ExtractZipEntryToFile(entry, toolDest);
            }
        }

        // Mode 2 (v1.4.0): Flat/subdir PE-gated BepInEx plugin zip WITHOUT a `BepInEx/plugins/` prefix
        // (e.g. 3860456011 WorldApartTrainer-1.5.0.zip containing WorldApartTrainer.dll + loader/winhttp.dll + install.ps1).
        // Strictly extracts ONLY PE-valid BepInEx plugin DLLs (+ shared contracts & optional .cfg), NEVER loader/winhttp.dll or scripts!
        if (deployedFiles.Count == 0)
        {
            foreach (ZipArchiveEntry entry in za.Entries)
            {
                string decoded = StandaloneJsonHelper.NormalizeZipEntryName(entry.FullName);
                if (string.IsNullOrWhiteSpace(decoded) || decoded.EndsWith("/", StringComparison.Ordinal))
                {
                    continue;
                }
                string name = decoded.TrimStart('/');
                string rel = (!string.IsNullOrEmpty(zipRootPrefix) && name.StartsWith(zipRootPrefix, StringComparison.OrdinalIgnoreCase))
                    ? name.Substring(zipRootPrefix.Length).TrimStart('/')
                    : name;
                if (string.IsNullOrWhiteSpace(rel) || ContainsTraversalSegment(rel))
                {
                    continue;
                }
                if (IsBaselineRelPath(rel) ||
                    IsProtectedPreloaderOrManagerRelPath(rel) ||
                    StandaloneModScanner.IsZipEntryInExcludedRuntimePath(rel))
                {
                    result.StrippedBepInExFiles++;
                    continue;
                }

                string fname = Path.GetFileName(rel);
                if (string.IsNullOrWhiteSpace(fname) ||
                    StandaloneModScanner.IsBackupArtifactName(fname))
                {
                    continue;
                }

                if (fname.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) &&
                    !fname.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    string cfgRel = $"BepInEx/config/{fname}";
                    if (IsProtectedPreloaderOrManagerRelPath(cfgRel))
                    {
                        result.StrippedBepInExFiles++;
                        continue;
                    }
                    string cfgDest = Path.GetFullPath(Path.Combine(gameDir, cfgRel.Replace('/', Path.DirectorySeparatorChar)));
                    if (cfgDest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(cfgDest))
                        {
                            result.PreservedConfigs.Add(cfgRel);
                        }
                        else
                        {
                            ExtractZipEntryToFile(entry, cfgDest);
                        }
                    }
                    continue;
                }

                if (!fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (rules.IsSharedContract(fname))
                {
                    string cRel = $"BepInEx/plugins/{fname}";
                    if (IsProtectedPreloaderOrManagerRelPath(cRel))
                    {
                        result.StrippedBepInExFiles++;
                        continue;
                    }
                    string cDest = Path.GetFullPath(Path.Combine(gameDir, cRel.Replace('/', Path.DirectorySeparatorChar)));
                    if (cDest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        ExtractZipEntryToFile(entry, cDest);
                        RemoveStaleDisabledTwins(cDest);
                        deployedFiles.Add(cRel);
                        deployedContracts.Add(fname);
                    }
                    continue;
                }

                DllPeClassification peCls = StandaloneModScanner.ClassifyZipEntryPe(entry, fname);
                if (!StandaloneModScanner.IsValidBepInExPluginClassification(peCls))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(fname);
                if (string.IsNullOrWhiteSpace(stem))
                {
                    continue;
                }
                string dllRel = $"BepInEx/plugins/{stem}/{fname}";
                if (IsProtectedPreloaderOrManagerRelPath(dllRel))
                {
                    result.StrippedBepInExFiles++;
                    continue;
                }
                string dllDest = Path.GetFullPath(Path.Combine(gameDir, dllRel.Replace('/', Path.DirectorySeparatorChar)));
                if (dllDest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    ExtractZipEntryToFile(entry, dllDest);
                    RemoveStaleDisabledTwins(dllDest);
                    deployedFiles.Add(dllRel);
                }
            }
        }

        return (deployedFiles, deployedContracts.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    private static (List<string> DeployedFiles, List<string> DeployedContracts) DeployFromPayloadDirectory(
        string modRootDir,
        string gameDir,
        StandaloneModRecord mod,
        StandaloneNpcAndRulesDb rules,
        StandaloneDeployResult result)
    {
        var deployedFiles = new List<string>();
        var deployedContracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? payloadDir = FindChildDirCaseInsensitive(modRootDir, "Payload");
        if (payloadDir == null)
        {
            return (deployedFiles, new List<string>());
        }

        string resolvedGameRoot = Path.GetFullPath(gameDir).TrimEnd('\\') + "\\";

        foreach (string subDir in Directory.GetDirectories(payloadDir))
        {
            string subName = Path.GetFileName(subDir);
            if (subName.Equals("Framework", StringComparison.OrdinalIgnoreCase))
            {
                // Strip bundled Payload/Framework files
                result.StrippedBepInExFiles += Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories).Count();
                continue;
            }

            if (subName.Equals("Config", StringComparison.OrdinalIgnoreCase))
            {
                // Copy Payload/Config/* -> <GameDir>/BepInEx/config/* ONLY when destination file does not already exist!
                // Never overwrite user configs, and do NOT add user configs to deployedFiles so disabling preserves them!
                foreach (string cfgSrc in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
                {
                    string relInsideCfg = Path.GetRelativePath(subDir, cfgSrc).Replace('\\', '/');
                    if (ContainsTraversalSegment(relInsideCfg))
                    {
                        continue;
                    }
                    if (relInsideCfg.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase))
                    {
                        result.StrippedBepInExFiles++;
                        continue;
                    }

                    string rel = $"BepInEx/config/{relInsideCfg}";
                    if (IsProtectedPreloaderOrManagerRelPath(rel))
                    {
                        result.StrippedBepInExFiles++;
                        continue;
                    }
                    string dest = Path.GetFullPath(Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (File.Exists(dest))
                    {
                        result.PreservedConfigs.Add(rel);
                        continue;
                    }

                    string? parent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    File.Copy(cfgSrc, dest, overwrite: false);
                }
                continue;
            }

            if (subName.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) ||
                subName.Equals("FanChenModManager.Patcher", StringComparison.OrdinalIgnoreCase) ||
                subName.Equals("interop", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Sync Payload/<SubDir>/* -> <GameDir>/BepInEx/plugins/<SubDir>/*
            foreach (string srcFile in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
            {
                string relInsideSub = Path.GetRelativePath(subDir, srcFile).Replace('\\', '/');
                if (ContainsTraversalSegment(relInsideSub))
                {
                    continue;
                }

                string fname = Path.GetFileName(srcFile);
                string rel = (!relInsideSub.Contains('/') && rules.IsSharedContract(fname))
                    ? $"BepInEx/plugins/{fname}"
                    : $"BepInEx/plugins/{subName}/{relInsideSub}";

                if (IsProtectedPreloaderOrManagerRelPath(rel))
                {
                    result.StrippedBepInExFiles++;
                    continue;
                }

                string dest = Path.GetFullPath(Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsPreservedUserConfig(rel) && File.Exists(dest))
                {
                    result.PreservedConfigs.Add(rel);
                    continue;
                }

                string? parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                File.Copy(srcFile, dest, overwrite: true);
                deployedFiles.Add(rel);

                if (fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    RemoveStaleDisabledTwins(dest);
                }

                if (rel.StartsWith("bepinex/plugins/", StringComparison.OrdinalIgnoreCase) &&
                    CountSlashes(rel) == 2 &&
                    rules.IsSharedContract(fname))
                {
                    deployedContracts.Add(fname);
                }
            }
        }

        // v1.4.0: Also support flat top-level files directly inside Payload/ (e.g. 3853015218 payload/WorldApartClearScreen.dll
        // + payload/LocalModManager.Abstractions.dll + payload/com.worldapart.clearscreen.cfg, skipping LocalModManager.dll & baseline zips!)
        foreach (string srcFile in Directory.GetFiles(payloadDir, "*", SearchOption.TopDirectoryOnly))
        {
            string fname = Path.GetFileName(srcFile);
            if (string.IsNullOrWhiteSpace(fname) ||
                StandaloneModScanner.IsBackupArtifactName(fname))
            {
                continue;
            }

            if (fname.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (StandaloneModScanner.IsPureBaselineZipFileName(fname))
                {
                    result.StrippedBepInExFiles++;
                }
                continue;
            }

            if (fname.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            {
                if (fname.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    result.StrippedBepInExFiles++;
                    continue;
                }
                string cfgRel = $"BepInEx/config/{fname}";
                string cfgDest = Path.GetFullPath(Path.Combine(gameDir, cfgRel.Replace('/', Path.DirectorySeparatorChar)));
                if (cfgDest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(cfgDest))
                    {
                        result.PreservedConfigs.Add(cfgRel);
                    }
                    else
                    {
                        string? cfgParent = Path.GetDirectoryName(cfgDest);
                        if (!string.IsNullOrWhiteSpace(cfgParent))
                        {
                            Directory.CreateDirectory(cfgParent);
                        }
                        File.Copy(srcFile, cfgDest, overwrite: false);
                    }
                }
                continue;
            }

            if (!fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rules.IsSharedContract(fname))
            {
                string cRel = $"BepInEx/plugins/{fname}";
                string cDest = Path.GetFullPath(Path.Combine(gameDir, cRel.Replace('/', Path.DirectorySeparatorChar)));
                if (cDest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
                {
                    string? parent = Path.GetDirectoryName(cDest);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    File.Copy(srcFile, cDest, overwrite: true);
                    RemoveStaleDisabledTwins(cDest);
                    deployedFiles.Add(cRel);
                    deployedContracts.Add(fname);
                }
                continue;
            }

            DllPeClassification peCls = StandaloneModScanner.ClassifyDllPeFile(srcFile);
            if (!StandaloneModScanner.IsValidBepInExPluginClassification(peCls))
            {
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(fname);
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }
            string dllRel = $"BepInEx/plugins/{stem}/{fname}";
            string dllDest = Path.GetFullPath(Path.Combine(gameDir, dllRel.Replace('/', Path.DirectorySeparatorChar)));
            if (dllDest.StartsWith(resolvedGameRoot, StringComparison.OrdinalIgnoreCase))
            {
                string? parent = Path.GetDirectoryName(dllDest);
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                File.Copy(srcFile, dllDest, overwrite: true);
                RemoveStaleDisabledTwins(dllDest);
                deployedFiles.Add(dllRel);
            }
        }

        return (deployedFiles, deployedContracts.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    private static bool RemoveTrackedPayloadPluginFiles(
        string gameDir,
        JsonObject manifestRecord,
        StandaloneNpcAndRulesDb rules)
    {
        List<string> trackedFiles = StandaloneJsonHelper.ReadStringList(manifestRecord["files"]);
        if (trackedFiles.Count == 0)
        {
            return false;
        }

        string pluginsRoot = Path.GetFullPath(Path.Combine(gameDir, "BepInEx", "plugins"));
        string pluginsPrefix = pluginsRoot.TrimEnd('\\') + "\\";
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool removedAny = false;

        foreach (string rel in trackedFiles)
        {
            string norm = rel.Replace('\\', '/').TrimStart('/');
            // Strictly only remove files inside BepInEx/plugins/ (NEVER delete BepInEx/config/* user configs!)
            if (!norm.StartsWith("bepinex/plugins/", StringComparison.OrdinalIgnoreCase) ||
                ContainsTraversalSegment(norm))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(Path.Combine(gameDir, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullPath.StartsWith(pluginsPrefix, StringComparison.OrdinalIgnoreCase) ||
                rules.IsProtectedInternalOrContractDll(fullPath, pluginsRoot))
            {
                continue;
            }

            foreach (string candidate in new[] { fullPath, fullPath + ".disabled", fullPath + ".off" })
            {
                if (File.Exists(candidate))
                {
                    try
                    {
                        File.Delete(candidate);
                        removedAny = true;
                        string? parent = Path.GetDirectoryName(candidate);
                        if (!string.IsNullOrWhiteSpace(parent))
                        {
                            touchedDirs.Add(parent);
                        }
                    }
                    catch
                    {
                        // Fallback toggle handled by ToggleInstalledPluginDlls
                    }
                }
            }
        }

        foreach (string dir in touchedDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                string fullDir = Path.GetFullPath(dir);
                while (fullDir.StartsWith(pluginsPrefix, StringComparison.OrdinalIgnoreCase) &&
                       Directory.Exists(fullDir) &&
                       !Directory.EnumerateFileSystemEntries(fullDir).Any())
                {
                    Directory.Delete(fullDir, recursive: false);
                    string? parent = Path.GetDirectoryName(fullDir);
                    if (string.IsNullOrWhiteSpace(parent))
                    {
                        break;
                    }
                    fullDir = Path.GetFullPath(parent);
                }
            }
            catch
            {
                // Ignore non-empty dir cleanup race
            }
        }

        return removedAny;
    }

    private static string? FindChildDirCaseInsensitive(string parentDir, string targetName)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return null;
        }
        string direct = Path.Combine(parentDir, targetName);
        if (Directory.Exists(direct))
        {
            return direct;
        }
        try
        {
            foreach (string sub in Directory.GetDirectories(parentDir))
            {
                if (Path.GetFileName(sub).Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return sub;
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static bool TryEnsureBepInExBaseline(
        StandalonePaths paths,
        IReadOnlyList<StandaloneModRecord> mods,
        JsonObject manifest,
        out string message)
    {
        string gameDir = paths.GameDir!;

        string? donorDir = null;
        string? donorZip = null;

        // Priority 1 & 2: Clean prebuilt baseline caches (<GameDir>/BepInEx/cache/FanChenModManager/bepinex_baseline & prebuilt/bepinex_baseline)
        var priorityBaselineDirs = new List<string>
        {
            Path.Combine(gameDir, "BepInEx", "cache", "FanChenModManager", "bepinex_baseline"),
        };
        if (!string.IsNullOrWhiteSpace(paths.ManagerRoot))
        {
            priorityBaselineDirs.Add(Path.Combine(paths.ManagerRoot!, "fanchen_mm", "prebuilt", "bepinex_baseline"));
        }
        string? resolvedPrebuilt = ResolvePrebuiltDirectory(paths);
        if (!string.IsNullOrWhiteSpace(resolvedPrebuilt))
        {
            priorityBaselineDirs.Add(Path.Combine(resolvedPrebuilt!, "bepinex_baseline"));
        }

        foreach (string candBase in priorityBaselineDirs)
        {
            if (IsBaselineDonorDirectory(candBase))
            {
                donorDir = candBase;
                break;
            }
        }

        // Priority 3: Discovered mods (supporting mirror A1/, payload Payload/Framework/, direct, and zip)
        if (donorDir == null)
        {
            List<StandaloneModRecord> donors = mods
                .Where(m => m.HasBundledBepInEx && !string.IsNullOrWhiteSpace(m.SourcePath))
                .OrderBy(m => m.ModType switch
                {
                    "bepinex_mirror" => 0,
                    "bepinex_payload" => 1,
                    "bepinex_direct" => 2,
                    "bepinex_zip" => 3,
                    _ => 9,
                })
                .ToList();

            foreach (StandaloneModRecord d in donors)
            {
                if (d.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(d.ZipPath) &&
                    File.Exists(d.ZipPath))
                {
                    donorZip = d.ZipPath;
                    break;
                }
                if (d.ModType.Equals("bepinex_mirror", StringComparison.OrdinalIgnoreCase))
                {
                    string cand = Path.Combine(d.SourcePath, string.IsNullOrWhiteSpace(d.MirrorRoot) ? "A1" : d.MirrorRoot!);
                    if (IsBaselineDonorDirectory(cand))
                    {
                        donorDir = cand;
                        break;
                    }
                }
                if (d.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase))
                {
                    string? pDir = FindChildDirCaseInsensitive(d.SourcePath, "Payload");
                    string? fwDir = pDir != null ? FindChildDirCaseInsensitive(pDir, "Framework") : null;
                    if (fwDir != null && IsBaselineDonorDirectory(fwDir))
                    {
                        donorDir = fwDir;
                        break;
                    }
                }
                if (IsBaselineDonorDirectory(d.SourcePath))
                {
                    donorDir = d.SourcePath;
                    break;
                }
            }
        }

        // Priority 4: Direct scan of Workshop directories (including Payload/Framework!)
        if (donorDir == null && donorZip == null &&
            !string.IsNullOrWhiteSpace(paths.WorkshopDir) && Directory.Exists(paths.WorkshopDir))
        {
            try
            {
                foreach (string child in Directory.GetDirectories(paths.WorkshopDir!).OrderBy(Path.GetFileName, StringComparer.Ordinal))
                {
                    string? pDir = FindChildDirCaseInsensitive(child, "Payload");
                    string? fwDir = pDir != null ? FindChildDirCaseInsensitive(pDir, "Framework") : null;
                    if (fwDir != null && IsBaselineDonorDirectory(fwDir))
                    {
                        donorDir = fwDir;
                        break;
                    }
                    if (IsBaselineDonorDirectory(child))
                    {
                        donorDir = child;
                        break;
                    }
                    foreach (string sub in Directory.GetDirectories(child))
                    {
                        if (IsBaselineDonorDirectory(sub))
                        {
                            donorDir = sub;
                            break;
                        }
                    }
                    if (donorDir != null)
                    {
                        break;
                    }
                    string? z = Directory.GetFiles(child, "*.zip").FirstOrDefault();
                    if (z != null)
                    {
                        donorZip = z;
                        break;
                    }
                }
            }
            catch
            {
                // Ignore Workshop probe failure
            }
        }

        int extracted = 0;
        if (donorDir != null)
        {
            foreach (string src in Directory.EnumerateFiles(donorDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(donorDir, src).Replace('\\', '/');
                if (IsBaselineRelPath(rel) && !rel.Equals(BaselineCfgRelPath, StringComparison.OrdinalIgnoreCase))
                {
                    string dst = Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    string? parent = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(src, dst, overwrite: true);
                    extracted++;
                }
            }
        }
        else if (donorZip != null)
        {
            using var fs = new FileStream(donorZip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: StandaloneJsonHelper.GetGb18030OrFallback());

            string prefix = "";
            foreach (ZipArchiveEntry e in za.Entries)
            {
                string n = StandaloneJsonHelper.NormalizeZipEntryName(e.FullName).TrimStart('/');
                int idx = n.IndexOf("bepinex/core/", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    prefix = n.Substring(0, idx);
                    break;
                }
                if (n.EndsWith("/winhttp.dll", StringComparison.OrdinalIgnoreCase))
                {
                    prefix = n.Substring(0, n.Length - "winhttp.dll".Length);
                    break;
                }
            }

            foreach (ZipArchiveEntry e in za.Entries)
            {
                string n = StandaloneJsonHelper.NormalizeZipEntryName(e.FullName).TrimStart('/');
                if (string.IsNullOrWhiteSpace(n) || n.EndsWith("/", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(prefix) && !n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string rel = (!string.IsNullOrEmpty(prefix) ? n.Substring(prefix.Length) : n).TrimStart('/');
                if (string.IsNullOrEmpty(rel) || ContainsTraversalSegment(rel))
                {
                    continue;
                }
                if (IsBaselineRelPath(rel) && !rel.Equals(BaselineCfgRelPath, StringComparison.OrdinalIgnoreCase))
                {
                    string dst = Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    ExtractZipEntryToFile(e, dst);
                    extracted++;
                }
            }
        }

        if (extracted == 0)
        {
            message = "未在已订阅模组中找到包含运行底座的源包（如 3817030666 或 3821078180）。";
            return false;
        }

        Directory.CreateDirectory(Path.Combine(gameDir, "BepInEx", "plugins"));
        WriteOfflineBepInExCfg(gameDir);

        manifest["bepinex_managed"] = true;
        manifest["bepinex_version"] = DefaultBepInExVersion;
        string? gaHash = ComputeGameAssemblyHash(gameDir);
        if (!string.IsNullOrEmpty(gaHash))
        {
            manifest["last_game_assembly_hash"] = gaHash;
        }

        message = $"已自动安装托管运行底座 {DefaultBepInExVersion}（共 {extracted} 个文件）。";
        return true;
    }

    private static void WriteOfflineBepInExCfg(string gameDir)
    {
        string cfgDir = Path.Combine(gameDir, "BepInEx", "config");
        Directory.CreateDirectory(cfgDir);
        string cfgPath = Path.Combine(cfgDir, "BepInEx.cfg");

        string unityLibsZip = "2022.3.43.zip";
        string ulibsDir = Path.Combine(gameDir, "BepInEx", "unity-libs");
        if (Directory.Exists(ulibsDir))
        {
            string? firstZip = Directory.GetFiles(ulibsDir, "*.zip").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (firstZip != null)
            {
                unityLibsZip = Path.GetFileName(firstZip);
            }
        }

        if (!File.Exists(cfgPath))
        {
            string content =
                "[Chainloader]\n" +
                "HideManagerGameObject = true\n\n" +
                "[IL2CPP]\n" +
                $"UnityBaseLibrariesSource = {unityLibsZip}\n\n" +
                "[Logging.Console]\n" +
                "Enabled = false\n\n" +
                "[Logging.Disk]\n" +
                "Enabled = true\n";
            File.WriteAllText(cfgPath, content, Utf8NoBom);
            return;
        }

        StandaloneConflictEngine.LosslessUpdateOrInsertCfgValue(cfgPath, "Chainloader", "HideManagerGameObject", "true");
        StandaloneConflictEngine.LosslessUpdateOrInsertCfgValue(cfgPath, "IL2CPP", "UnityBaseLibrariesSource", unityLibsZip);
    }

    private static void RestoreDoorstopIfBackedUp(StandalonePaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir))
        {
            return;
        }
        string gameDir = paths.GameDir!;
        string backedWinhttp = Path.Combine(paths.EffectiveManagerDataDir, "vanilla_backup", "winhttp.dll");
        string targetWinhttp = Path.Combine(gameDir, "winhttp.dll");
        if (File.Exists(backedWinhttp) && !File.Exists(targetWinhttp))
        {
            File.Move(backedWinhttp, targetWinhttp);
        }
        if (File.Exists(Path.Combine(gameDir, "doorstop_config.ini")))
        {
            SetDoorstopEnabled(gameDir, enabled: true);
        }
    }

    private static void SetDoorstopEnabled(string gameDir, bool enabled)
    {
        string iniPath = Path.Combine(gameDir, "doorstop_config.ini");
        if (!File.Exists(iniPath))
        {
            return;
        }
        StandaloneConflictEngine.LosslessUpdateOrInsertCfgValue(iniPath, "General", "enabled", enabled ? "true" : "false");
    }

    private static void SyncInGameBridgeBinaries(
        StandalonePaths paths,
        JsonObject state,
        JsonObject manifest,
        Action<string>? logInfo)
    {
        if (string.IsNullOrWhiteSpace(paths.GameDir) || !Directory.Exists(paths.GameDir))
        {
            return;
        }

        string gameDir = paths.GameDir!;
        bool wantInGameUi = StandaloneJsonHelper.GetBool(state, "enable_ingame_ui", true);

        string patcherTargetDir = Path.Combine(gameDir, "BepInEx", "patchers", "FanChenModManager.Patcher");
        string ingameTargetDir = Path.Combine(gameDir, "BepInEx", "plugins", "FanChenModManager.InGame");
        string helperTargetDir = Path.Combine(gameDir, "BepInEx", "cache", "FanChenRestartHelper");
        string cacheManagerDir = Path.Combine(gameDir, "BepInEx", "cache", "FanChenModManager");
        string cfgDir = Path.Combine(gameDir, "BepInEx", "config");
        string cfgManagerSubdir = Path.Combine(cfgDir, "FanChenModManager");
        string standaloneUninstallBat = Path.Combine(gameDir, "BepInEx", "卸载凡尘模组盒子.bat");
        string destInGameDll = Path.Combine(ingameTargetDir, "FanChenModManager.InGame.dll");

        if (!wantInGameUi)
        {
            // Strict reverse order: Patcher FIRST -> InGame SECOND -> Helper/Cache -> Config -> Uninstall bat
            foreach (string dir in new[] { patcherTargetDir, ingameTargetDir, helperTargetDir, cacheManagerDir, cfgManagerSubdir })
            {
                try
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch
                {
                    // Ignore if currently running helper binary inside helperTargetDir is locked
                }
            }
            try
            {
                string patchersRoot = Path.Combine(gameDir, "BepInEx", "patchers");
                if (Directory.Exists(patchersRoot))
                {
                    foreach (string f in Directory.GetFiles(patchersRoot, "FanChenModManager.Patcher.dll*"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                string pluginsRoot = Path.Combine(gameDir, "BepInEx", "plugins");
                if (Directory.Exists(pluginsRoot))
                {
                    foreach (string f in Directory.GetFiles(pluginsRoot, "FanChenModManager.InGame.dll*"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                if (Directory.Exists(cfgDir))
                {
                    foreach (string f in Directory.GetFiles(cfgDir, "FanChenModManager.*"))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                if (File.Exists(standaloneUninstallBat))
                {
                    File.Delete(standaloneUninstallBat);
                }
            }
            catch
            {
                // Best effort cleanup
            }

            manifest["ingame_bridge_state"] = new JsonObject
            {
                ["enabled"] = false,
                ["installed"] = File.Exists(destInGameDll),
            };
            return;
        }

        string? prebuiltRoot = ResolvePrebuiltDirectory(paths);
        if (!string.IsNullOrWhiteSpace(prebuiltRoot) && Directory.Exists(prebuiltRoot))
        {
            string srcPatcher = Path.Combine(prebuiltRoot!, "patchers", "FanChenModManager.Patcher", "FanChenModManager.Patcher.dll");
            string srcInGame = Path.Combine(prebuiltRoot!, "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll");
            string srcHelperDir = Path.Combine(prebuiltRoot!, "helper");

            if (File.Exists(srcPatcher))
            {
                try
                {
                    Directory.CreateDirectory(patcherTargetDir);
                    string dst = Path.Combine(patcherTargetDir, "FanChenModManager.Patcher.dll");
                    if (!PathsReferToSameFile(srcPatcher, dst))
                    {
                        File.Copy(srcPatcher, dst, overwrite: true);
                    }
                }
                catch
                {
                    // Best effort copy
                }
            }

            if (File.Exists(srcInGame))
            {
                try
                {
                    Directory.CreateDirectory(ingameTargetDir);
                    if (!PathsReferToSameFile(srcInGame, destInGameDll))
                    {
                        File.Copy(srcInGame, destInGameDll, overwrite: true);
                    }
                    RemoveStaleDisabledTwins(destInGameDll);
                }
                catch
                {
                    // Best effort copy
                }
            }

            if (Directory.Exists(srcHelperDir))
            {
                string[] forbiddenPrefixes =
                {
                    "bepinex.", "unityengine.", "unity.", "il2cpp", "0harmony", "semanticversioning", "mono.cecil",
                };
                try
                {
                    Directory.CreateDirectory(helperTargetDir);
                    foreach (string item in Directory.GetFiles(srcHelperDir))
                    {
                        string fname = Path.GetFileName(item);
                        if (forbiddenPrefixes.Any(fp => fname.StartsWith(fp, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        string dst = Path.Combine(helperTargetDir, fname);
                        if (PathsReferToSameFile(item, dst))
                        {
                            continue;
                        }
                        try
                        {
                            File.Copy(item, dst, overwrite: true);
                        }
                        catch
                        {
                            // Skip locked file if RestartHelper is currently executing from helperTargetDir
                        }
                    }
                }
                catch
                {
                    // Best effort helper sync
                }
            }
        }

        bool installed = File.Exists(destInGameDll);
        if (installed)
        {
            string localSelfVersion = ReadLocalSelfVersion(paths);
            string existingInstalledVer = WorkshopSelfAutoUpdater.ReadInstalledSelfVersion(gameDir);
            if (string.IsNullOrWhiteSpace(existingInstalledVer) ||
                WorkshopSelfAutoUpdater.CompareVersions(localSelfVersion, existingInstalledVer) >= 0)
            {
                WorkshopSelfAutoUpdater.WriteInstalledSelfVersion(gameDir, localSelfVersion);
            }

            // If a subscribed Steam Workshop self-package has a strictly newer version, let it upgrade seamlessly
            WorkshopSelfAutoUpdater.TryAutoUpdateFromWorkshop(
                paths,
                isInProcessPreloader: false,
                logInfo: logInfo);
            installed = File.Exists(destInGameDll);
        }

        manifest["ingame_bridge_state"] = new JsonObject
        {
            ["enabled"] = true,
            ["installed"] = installed,
        };
        if (installed)
        {
            WriteStandaloneUninstallBat(gameDir);
            logInfo?.Invoke("Synced In-Game Title-Screen Bridge binaries.");
        }
    }

    /// <summary>
    /// Writes a 100% self-contained, zero-Workshop-dependency uninstaller batch file at
    /// &lt;GameDir&gt;\BepInEx\卸载凡尘模组盒子.bat (strict UTF-8 NO BOM + CRLF \r\n),
    /// aligned 100% with Python deployer.py / install_ingame.ps1 and safe on paths containing spaces,
    /// parentheses (Program Files (x86)), and Chinese characters.
    /// </summary>
    public static string WriteStandaloneUninstallBat(string gameDir)
    {
        string bepDir = Path.Combine(gameDir, "BepInEx");
        Directory.CreateDirectory(bepDir);
        string batPath = Path.Combine(bepDir, "卸载凡尘模组盒子.bat");

        string[] lines =
        {
            "@echo off",
            "chcp 65001 >nul",
            "setlocal EnableExtensions",
            "title FanChenModManager - Uninstall",
            "",
            "set \"SCRIPT_PATH=%~f0\"",
            "set \"SCRIPT_DIR=%~dp0\"",
            "if \"%SCRIPT_DIR:~-1%\"==\"\\\" set \"SCRIPT_DIR=%SCRIPT_DIR:~0,-1%\"",
            "set \"AUTO_YES=0\"",
            "set \"KEEP_SELF=0\"",
            "set \"CUSTOM_GAME_DIR=\"",
            "set \"CUSTOM_APPDATA=\"",
            "",
            ":parse_args",
            "if \"%~1\"==\"\" goto after_args",
            "if /I \"%~1\"==\"--help\" goto usage",
            "if /I \"%~1\"==\"/?\" goto usage",
            "if /I \"%~1\"==\"--yes\" goto arg_yes",
            "if /I \"%~1\"==\"-y\" goto arg_yes",
            "if /I \"%~1\"==\"/y\" goto arg_yes",
            "if /I \"%~1\"==\"--keep-self\" goto arg_keep_self",
            "if /I \"%~1\"==\"--game-dir\" goto arg_game_dir",
            "if /I \"%~1\"==\"--appdata\" goto arg_appdata",
            "shift /1",
            "goto parse_args",
            "",
            ":arg_yes",
            "set \"AUTO_YES=1\"",
            "shift /1",
            "goto parse_args",
            "",
            ":arg_keep_self",
            "set \"KEEP_SELF=1\"",
            "shift /1",
            "goto parse_args",
            "",
            ":arg_game_dir",
            "set \"CUSTOM_GAME_DIR=%~2\"",
            "shift /1",
            "shift /1",
            "goto parse_args",
            "",
            ":arg_appdata",
            "set \"CUSTOM_APPDATA=%~2\"",
            "shift /1",
            "shift /1",
            "goto parse_args",
            "",
            ":after_args",
            "",
            "set \"GAME_DIR=\"",
            "if defined CUSTOM_GAME_DIR set \"GAME_DIR=%CUSTOM_GAME_DIR%\"",
            "if not defined GAME_DIR if exist \"%SCRIPT_DIR%\\WorldApart.exe\" set \"GAME_DIR=%SCRIPT_DIR%\"",
            "if not defined GAME_DIR if exist \"%SCRIPT_DIR%\\A1.exe\" set \"GAME_DIR=%SCRIPT_DIR%\"",
            "if not defined GAME_DIR if exist \"%SCRIPT_DIR%\\BepInEx\" set \"GAME_DIR=%SCRIPT_DIR%\"",
            "if not defined GAME_DIR call :probe_parent_game_dir",
            "",
            "if not defined GAME_DIR goto err_no_game",
            "for %%I in (\"%GAME_DIR%\") do set \"GAME_DIR=%%~fI\"",
            "if \"%GAME_DIR:~-1%\"==\"\\\" set \"GAME_DIR=%GAME_DIR:~0,-1%\"",
            "if not exist \"%GAME_DIR%\\BepInEx\" goto err_no_bepinex",
            "",
            "set \"APPDATA_GAME=\"",
            "if defined CUSTOM_APPDATA set \"APPDATA_GAME=%CUSTOM_APPDATA%\"",
            "if not defined APPDATA_GAME call :resolve_default_appdata",
            "",
            "echo.",
            "echo ==============================================================",
            "echo   凡尘模组盒子 (FanChenModManager) - 独立防丢卸载器",
            "echo ==============================================================",
            "echo   目标游戏目录: %GAME_DIR%",
            "echo   说明: 仅卸载凡尘模组盒子自身组件，完整保留游戏存档、BepInEx 底座与其他模组。",
            "echo.",
            "",
            "if \"%AUTO_YES%\"==\"1\" goto do_check_running",
            "set \"CONFIRM_ANS=\"",
            "set /p \"CONFIRM_ANS=确认彻底卸载游戏内的凡尘模组盒子？输入 Y 回车继续，其他键取消: \"",
            "if /I not \"%CONFIRM_ANS%\"==\"Y\" goto cancelled",
            "",
            ":do_check_running",
            "set \"PS_EXE=%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\"",
            "if not exist \"%PS_EXE%\" set \"PS_EXE=powershell.exe\"",
            "\"%PS_EXE%\" -NoProfile -ExecutionPolicy Bypass -Command \"$g=[System.IO.Path]::GetFullPath($env:GAME_DIR).TrimEnd('\\'); $hit=$false; foreach($n in @('WorldApart','A1','FanChenRestartHelper')){ foreach($p in (Get-Process -Name $n -ErrorAction SilentlyContinue)){ try{ $fp=$p.MainModule.FileName; if($fp -and $fp.StartsWith($g + '\\',[System.StringComparison]::OrdinalIgnoreCase)){ $hit=$true } }catch{} } }; foreach($rel in @('BepInEx\\patchers\\FanChenModManager.Patcher\\FanChenModManager.Patcher.dll','BepInEx\\plugins\\FanChenModManager.InGame\\FanChenModManager.InGame.dll')){ $f=Join-Path $g $rel; if(Test-Path -LiteralPath $f -PathType Leaf){ try{ $fs=[System.IO.File]::Open($f,'Open','ReadWrite','None'); $fs.Close() }catch{ $hit=$true } } }; if($hit){ exit 2 } else { exit 0 }\"",
            "if errorlevel 2 goto err_running",
            "",
            "call :rm_dir \"%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.Patcher\"",
            "call :rm_glob \"%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.*.dll*\"",
            "call :rm_dir \"%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.InGame\"",
            "call :rm_glob \"%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.*.dll*\"",
            "call :rm_dir \"%GAME_DIR%\\BepInEx\\cache\\FanChenRestartHelper\"",
            "call :rm_dir \"%GAME_DIR%\\BepInEx\\cache\\FanChenModManager\"",
            "call :rm_dir \"%GAME_DIR%\\BepInEx\\cache\\FanChenModManagerData\"",
            "call :rm_dir \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager\"",
            "call :rm_file \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.bridge.json\"",
            "call :rm_file \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.catalog.json\"",
            "call :rm_file \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.pending_ops.json\"",
            "call :rm_file \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.rules.json\"",
            "call :rm_file \"%GAME_DIR%\\BepInEx\\config\\com.fanchen.modmanager.ingame.cfg\"",
            "",
            "if not defined APPDATA_GAME goto skip_appdata_rm",
            "call :rm_dir \"%APPDATA_GAME%\\FanChenModManagerData\"",
            "call :rm_dir \"%APPDATA_GAME%\\Mods\\_fanchen_override\"",
            "call :rm_dir \"%APPDATA_GAME%\\Mods\\__FanChenMergedOverride\"",
            ":skip_appdata_rm",
            "",
            "if /I not \"%SCRIPT_PATH%\"==\"%GAME_DIR%\\BepInEx\\卸载凡尘模组盒子.bat\" call :rm_file \"%GAME_DIR%\\BepInEx\\卸载凡尘模组盒子.bat\"",
            "if /I not \"%SCRIPT_PATH%\"==\"%GAME_DIR%\\卸载凡尘模组盒子.bat\" call :rm_file \"%GAME_DIR%\\卸载凡尘模组盒子.bat\"",
            "",
            "set \"REMAINING=0\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.Patcher\"",
            "call :verify_glob_gone \"%GAME_DIR%\\BepInEx\\patchers\\FanChenModManager.*.dll*\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.InGame\"",
            "call :verify_glob_gone \"%GAME_DIR%\\BepInEx\\plugins\\FanChenModManager.*.dll*\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\cache\\FanChenRestartHelper\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\cache\\FanChenModManager\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\cache\\FanChenModManagerData\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.bridge.json\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.catalog.json\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.pending_ops.json\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\config\\FanChenModManager.rules.json\"",
            "call :verify_gone \"%GAME_DIR%\\BepInEx\\config\\com.fanchen.modmanager.ingame.cfg\"",
            "if not defined APPDATA_GAME goto skip_appdata_verify",
            "call :verify_gone \"%APPDATA_GAME%\\FanChenModManagerData\"",
            "call :verify_gone \"%APPDATA_GAME%\\Mods\\_fanchen_override\"",
            "call :verify_gone \"%APPDATA_GAME%\\Mods\\__FanChenMergedOverride\"",
            ":skip_appdata_verify",
            "",
            "if not \"%REMAINING%\"==\"0\" goto err_remnants",
            "",
            "echo.",
            "echo [完成] 已彻底卸载游戏内的凡尘模组盒子！",
            "echo        您的游戏存档、BepInEx 运行底座及其他模组均已完好保留。",
            "echo [提醒] 如您在 Steam 创意工坊订阅了本盒子 (3863786193)，建议顺手在工坊页面点击取消订阅。",
            "echo.",
            "if not \"%AUTO_YES%\"==\"1\" pause",
            "if \"%KEEP_SELF%\"==\"1\" exit /b 0",
            "(goto) 2>nul & del /f /q \"%SCRIPT_PATH%\" >nul 2>nul",
            "",
            ":probe_parent_game_dir",
            "for %%I in (\"%SCRIPT_DIR%\\..\") do set \"PARENT_CAND=%%~fI\"",
            "if exist \"%PARENT_CAND%\\WorldApart.exe\" set \"GAME_DIR=%PARENT_CAND%\"",
            "if not defined GAME_DIR if exist \"%PARENT_CAND%\\A1.exe\" set \"GAME_DIR=%PARENT_CAND%\"",
            "if not defined GAME_DIR if exist \"%PARENT_CAND%\\BepInEx\" set \"GAME_DIR=%PARENT_CAND%\"",
            "exit /b 0",
            "",
            ":resolve_default_appdata",
            "set \"TMP_CHECK=%TEMP%\"",
            "if not defined TMP_CHECK goto use_default_appdata",
            "if \"%TMP_CHECK:~-1%\"==\"\\\" set \"TMP_CHECK=%TMP_CHECK:~0,-1%\"",
            "echo \"%GAME_DIR%\" | findstr /I /C:\"%TMP_CHECK%\" >nul 2>nul",
            "if not errorlevel 1 exit /b 0",
            ":use_default_appdata",
            "set \"APPDATA_GAME=%USERPROFILE%\\AppData\\LocalLow\\Nuverse\\WorldApart\"",
            "exit /b 0",
            "",
            ":rm_dir",
            "if exist \"%~1\" rmdir /s /q \"%~1\" >nul 2>nul",
            "exit /b 0",
            "",
            ":rm_file",
            "if exist \"%~1\" del /f /q \"%~1\" >nul 2>nul",
            "exit /b 0",
            "",
            ":rm_glob",
            "for %%F in (\"%~1\") do call :rm_file \"%%~fF\"",
            "exit /b 0",
            "",
            ":verify_gone",
            "if not exist \"%~1\" exit /b 0",
            "echo [残留] 仍存在: %~1",
            "set /a REMAINING+=1",
            "exit /b 0",
            "",
            ":verify_glob_gone",
            "for %%F in (\"%~1\") do call :verify_gone \"%%~fF\"",
            "exit /b 0",
            "",
            ":usage",
            "echo Usage: 卸载凡尘模组盒子.bat [--yes ^| --keep-self ^| --game-dir \"path\" ^| --appdata \"path\" ^| --help]",
            "exit /b 0",
            "",
            ":cancelled",
            "echo 已取消卸载，未改动任何文件。",
            "if not \"%AUTO_YES%\"==\"1\" pause",
            "exit /b 0",
            "",
            ":err_no_game",
            "echo [错误] 未能定位《不问凡尘》游戏根目录，请确认本脚本位于游戏根目录或 BepInEx 目录内。",
            "if not \"%AUTO_YES%\"==\"1\" pause",
            "exit /b 1",
            "",
            ":err_no_bepinex",
            "echo [错误] 在目标目录中未找到 BepInEx 文件夹: %GAME_DIR%",
            "if not \"%AUTO_YES%\"==\"1\" pause",
            "exit /b 1",
            "",
            ":err_running",
            "echo [错误] 检测到游戏进程或盒子组件正被占用，请先彻底退出《不问凡尘》后再重试卸载。",
            "if not \"%AUTO_YES%\"==\"1\" pause",
            "exit /b 1",
            "",
            ":err_remnants",
            "echo.",
            "echo [失败] 卸载未完全完成，仍有 %REMAINING% 项残留（请关闭游戏或以管理员身份重试）。",
            "if not \"%AUTO_YES%\"==\"1\" pause",
            "exit /b 1",
        };

        string content = string.Join("\r\n", lines) + "\r\n";
        string tmp = batPath + ".tmp";
        File.WriteAllText(tmp, content, Utf8NoBom);
        File.Move(tmp, batPath, overwrite: true);
        return batPath;
    }

    private static string ReadLocalSelfVersion(StandalonePaths paths)
    {
        if (!string.IsNullOrWhiteSpace(paths.ManagerRoot))
        {
            string selfJson = Path.Combine(paths.ManagerRoot!, WorkshopSelfAutoUpdater.SelfMarkerFileName);
            JsonObject? obj = StandaloneJsonHelper.TryParseJsonObjectFile(selfJson);
            string? ver = StandaloneJsonHelper.GetString(obj, "version");
            if (!string.IsNullOrWhiteSpace(ver))
            {
                return ver!.Trim();
            }
        }
        return WorkshopSelfAutoUpdater.DefaultInitialSelfVersion;
    }

    private static string? ResolvePrebuiltDirectory(StandalonePaths paths)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(paths.ManagerRoot))
        {
            candidates.Add(Path.Combine(paths.ManagerRoot!, "fanchen_mm", "prebuilt"));
        }
        if (!string.IsNullOrWhiteSpace(paths.AppPy))
        {
            string? appDir = Path.GetDirectoryName(paths.AppPy!);
            if (!string.IsNullOrWhiteSpace(appDir))
            {
                candidates.Add(Path.Combine(appDir, "fanchen_mm", "prebuilt"));
            }
        }

        try
        {
            string baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                var cur = new DirectoryInfo(baseDir.TrimEnd('\\', '/'));
                for (int depth = 0; depth < 6 && cur != null; depth++, cur = cur.Parent)
                {
                    candidates.Add(cur.FullName);
                    candidates.Add(Path.Combine(cur.FullName, "fanchen_mm", "prebuilt"));
                }
            }
        }
        catch
        {
            // Ignore AppContext traversal error
        }

        foreach (string cand in candidates)
        {
            if (File.Exists(Path.Combine(cand, "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll")))
            {
                return cand;
            }
        }
        return null;
    }

    private static bool IsBaselineDonorDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return false;
        }
        return Directory.Exists(Path.Combine(dir!, "BepInEx", "core")) ||
               File.Exists(Path.Combine(dir!, "winhttp.dll"));
    }

    private static bool PathsReferToSameFile(string pathA, string pathB)
    {
        try
        {
            return string.Equals(Path.GetFullPath(pathA), Path.GetFullPath(pathB), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveManagedUgcOverridePack(StandalonePaths paths)
    {
        if (string.IsNullOrWhiteSpace(paths.AppDataDir))
        {
            return;
        }
        foreach (string folder in new[] { "_fanchen_override", "__FanChenMergedOverride" })
        {
            string ovDir = Path.Combine(paths.AppDataDir!, "Mods", folder);
            if (Directory.Exists(ovDir))
            {
                Directory.Delete(ovDir, recursive: true);
            }
        }
    }

    private static bool TogglePluginSubdirectoryDlls(
        string pluginsRoot,
        string pluginDirName,
        bool enable,
        StandaloneNpcAndRulesDb rules)
    {
        string cleanRel = pluginDirName.Trim().Trim('/', '\\');
        if (string.IsNullOrWhiteSpace(cleanRel) ||
            cleanRel.Contains("..") ||
            cleanRel.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) ||
            cleanRel.Equals("FanChenModManager.Patcher", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string fullRoot = Path.GetFullPath(pluginsRoot).TrimEnd('\\') + "\\";
        string targetDir = Path.GetFullPath(Path.Combine(pluginsRoot, cleanRel));
        if (!targetDir.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(targetDir))
        {
            return false;
        }

        bool changed = false;
        foreach (string file in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
        {
            if (rules.IsProtectedInternalOrContractDll(file, pluginsRoot))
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
                        File.Move(file, file.Substring(0, idx + 4), overwrite: true);
                        changed = true;
                    }
                }
            }
            else if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                File.Move(file, file + ".disabled", overwrite: true);
                changed = true;
            }
        }

        return changed;
    }

    private static bool HasAllPluginDirsAndContractsOnDisk(string pluginsRoot, StandaloneModRecord mod)
    {
        if (!Directory.Exists(pluginsRoot))
        {
            return false;
        }
        if (mod.PluginDirs.Count == 0 && mod.DllFiles.Count == 0)
        {
            return false;
        }

        foreach (string contract in mod.Contracts)
        {
            if (!File.Exists(Path.Combine(pluginsRoot, contract)))
            {
                return false;
            }
        }

        foreach (string pd in mod.PluginDirs)
        {
            string pdir = Path.Combine(pluginsRoot, pd);
            if (!Directory.Exists(pdir))
            {
                return false;
            }
            bool anyDll = Directory.EnumerateFiles(pdir, "*", SearchOption.AllDirectories)
                .Any(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                          f.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                          f.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase));
            if (!anyDll)
            {
                return false;
            }
        }

        if (mod.PluginDirs.Count == 0)
        {
            foreach (string dll in mod.DllFiles)
            {
                string baseName = StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(dll));
                string active = Path.Combine(pluginsRoot, baseName);
                if (!File.Exists(active) && !File.Exists(active + ".disabled"))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void AddContractRef(
        Dictionary<string, List<string>> contractRefs,
        List<string> protectedList,
        string contractName,
        string modId)
    {
        if (!contractRefs.TryGetValue(contractName, out List<string>? refs))
        {
            refs = new List<string>();
            contractRefs[contractName] = refs;
        }
        if (!refs.Contains(modId, StringComparer.Ordinal))
        {
            refs.Add(modId);
        }
        if (!protectedList.Contains(contractName, StringComparer.OrdinalIgnoreCase))
        {
            protectedList.Add(contractName);
        }
    }

    private static void RemoveStaleDisabledTwins(string activeDllPath)
    {
        foreach (string suffix in new[] { ".disabled", ".off" })
        {
            string twin = activeDllPath + suffix;
            if (File.Exists(twin))
            {
                try
                {
                    File.Delete(twin);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }
    }

    private static void ExtractZipEntryToFile(ZipArchiveEntry entry, string destPath)
    {
        string? parent = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }
        using Stream src = entry.Open();
        using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    public static void LinkOrCopyFile(string srcPath, string dstPath)
    {
        string? parent = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }
        if (File.Exists(dstPath))
        {
            File.Delete(dstPath);
        }
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                CreateHardLinkW(dstPath, srcPath, IntPtr.Zero))
            {
                return;
            }
        }
        catch
        {
            // Fallback to File.Copy below
        }
        File.Copy(srcPath, dstPath, overwrite: true);
    }

    private static bool IsBaselineRelPath(string relPosix)
    {
        string norm = relPosix.Replace('\\', '/').TrimStart('/');
        if (BaselineRootFiles.Contains(norm))
        {
            return true;
        }
        if (norm.Equals(BaselineCfgRelPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        foreach (string pref in BaselinePrefixes)
        {
            if (norm.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Strict Preloader / Manager self-protection guard for third-party mod extraction pipelines.
    /// Kept separate from IsBaselineRelPath (which is reused by baseline installation) so third-party
    /// packages that mistakenly bundle a full BepInEx/ tree can NEVER overwrite BepInEx/interop/*,
    /// collide with a file-locked FanChenModManager.Patcher.dll, or clobber FanChenModManager.InGame/data/configs.
    /// </summary>
    private static bool IsProtectedPreloaderOrManagerRelPath(string relPosix)
    {
        string norm = (relPosix ?? "").Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (string.IsNullOrEmpty(norm))
        {
            return false;
        }

        if (norm.StartsWith("bepinex/interop/", StringComparison.Ordinal) ||
            norm.Equals("bepinex/interop", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/patchers/fanchenmodmanager.patcher/", StringComparison.Ordinal) ||
            norm.Equals("bepinex/patchers/fanchenmodmanager.patcher", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/patchers/fanchenmodmanager.patcher.dll", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/plugins/fanchenmodmanager.ingame/", StringComparison.Ordinal) ||
            norm.Equals("bepinex/plugins/fanchenmodmanager.ingame", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/plugins/fanchenmodmanager.ingame.dll", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/cache/fanchenrestarthelper/", StringComparison.Ordinal) ||
            norm.Equals("bepinex/cache/fanchenrestarthelper", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/cache/fanchenmodmanager/", StringComparison.Ordinal) ||
            norm.Equals("bepinex/cache/fanchenmodmanager", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/cache/fanchenmodmanagerdata/", StringComparison.Ordinal) ||
            norm.Equals("bepinex/cache/fanchenmodmanagerdata", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/config/fanchenmodmanager.", StringComparison.Ordinal) ||
            norm.StartsWith("bepinex/config/com.fanchen.modmanager.", StringComparison.Ordinal) ||
            norm.Equals("bepinex/卸载凡尘模组盒子.bat", StringComparison.Ordinal))
        {
            return true;
        }

        if (norm.StartsWith("bepinex/", StringComparison.Ordinal))
        {
            string fname = Path.GetFileName(norm);
            if (fname.StartsWith("fanchenmodmanager.patcher.dll", StringComparison.Ordinal) ||
                fname.StartsWith("fanchenmodmanager.ingame.dll", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPreservedUserConfig(string relPosix)
    {
        string norm = relPosix.Replace('\\', '/').TrimStart('/');
        if (norm.StartsWith("bepinex/config/", StringComparison.OrdinalIgnoreCase) &&
            norm.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string[] parts = norm.Split('/');
        if (parts.Length >= 3 &&
            !parts[0].Equals("bepinex", StringComparison.OrdinalIgnoreCase) &&
            (parts[1].Equals("config", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("references", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("models", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (norm.StartsWith("bepinex/plugins/", StringComparison.OrdinalIgnoreCase) &&
            norm.Contains("/config/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool IsIgnoredModFile(string relPosix)
    {
        string norm = relPosix.Replace('\\', '/').TrimStart('/');
        return !norm.Contains('/') && IgnoredInstallerRootFiles.Contains(norm);
    }

    private static bool IsTopLevelClutterRelPath(string rawSourceRel)
    {
        string norm = rawSourceRel.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(norm))
        {
            return true;
        }
        // Guardrail: NEVER filter anything inside BepInEx/ (e.g. A1IndexTTSMod scripts/*.ps1)!
        if (norm.StartsWith("bepinex/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int slashIdx = norm.IndexOf('/');
        if (slashIdx >= 0)
        {
            string topDir = norm.Substring(0, slashIdx);
            return TopLevelClutterDirs.Contains(topDir);
        }

        if (norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (IgnoredInstallerRootFiles.Contains(norm))
        {
            return true;
        }
        string ext = Path.GetExtension(norm);
        if (!string.IsNullOrEmpty(ext) && TopLevelClutterExtensions.Contains(ext))
        {
            return true;
        }
        foreach (string docPref in TopLevelClutterDocPrefixes)
        {
            if (norm.Equals(docPref, StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(docPref + ".", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(docPref + "_", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(docPref + "-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        foreach (string mediaPref in TopLevelClutterMediaPrefixes)
        {
            if (norm.StartsWith(mediaPref, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string DeriveDirectPluginSubdir(StandaloneModRecord mod, string sourceRoot)
    {
        if (mod.PluginDirs.Count > 0 && !string.IsNullOrWhiteSpace(mod.PluginDirs[0]))
        {
            return mod.PluginDirs[0];
        }
        if (mod.DllFiles.Count > 0 && !string.IsNullOrWhiteSpace(mod.DllFiles[0]))
        {
            return Path.GetFileNameWithoutExtension(StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(mod.DllFiles[0])));
        }
        try
        {
            string? firstDll = Directory.GetFiles(sourceRoot, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstDll))
            {
                return Path.GetFileNameWithoutExtension(firstDll);
            }
        }
        catch
        {
            // Fallback below
        }
        return Path.GetFileName(sourceRoot.TrimEnd('\\', '/'));
    }

    /// <summary>
    /// Cross-language deterministic fast source fingerprint matching Python deployer.py 100%:
    /// SHA256(sorted "posix_rel|size|mtime_int_sec\n")[:24] (UTC integer seconds).
    /// For bepinex_zip, hashes ONLY the target .zip entry "zip_name|size|mtime_int_sec\n" without extracting.
    /// </summary>
    public static string? ComputeModSourceFingerprint(StandaloneModRecord mod)
    {
        if (mod == null)
        {
            return null;
        }
        if (mod.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(mod.ZipPath) &&
            File.Exists(mod.ZipPath))
        {
            return ComputeZipSourceFingerprint(mod.ZipPath!);
        }
        if (!string.IsNullOrWhiteSpace(mod.SourcePath) && Directory.Exists(mod.SourcePath))
        {
            return ComputeDirectorySourceFingerprint(mod.SourcePath);
        }
        return null;
    }

    public static string? ComputeZipSourceFingerprint(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return null;
        }
        try
        {
            var fi = new FileInfo(zipPath);
            long mtimeSec = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
            string payload = $"{fi.Name}|{fi.Length}|{mtimeSec}\n";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 24);
        }
        catch
        {
            return null;
        }
    }

    public static string? ComputeDirectorySourceFingerprint(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return null;
        }
        try
        {
            var di = new DirectoryInfo(directoryPath);
            var entries = new List<(string Rel, string Line)>();
            foreach (FileInfo fi in di.EnumerateFiles("*", FingerprintEnumOptions))
            {
                string posixRel = Path.GetRelativePath(directoryPath, fi.FullName).Replace('\\', '/');
                long mtimeSec = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                entries.Add((posixRel, $"{posixRel}|{fi.Length}|{mtimeSec}\n"));
            }
            if (entries.Count == 0)
            {
                return null;
            }
            entries.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var entry in entries)
            {
                sha.AppendData(Encoding.UTF8.GetBytes(entry.Line));
            }
            byte[] hash = sha.GetHashAndReset();
            return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 24);
        }
        catch
        {
            return null;
        }
    }

    private static (List<string> FilesCopied, List<string> ContractsCopied) DeploySingleCodeModFromSource(
        StandalonePaths paths,
        string gameDir,
        StandaloneModRecord mod,
        StandaloneNpcAndRulesDb rules,
        StandaloneDeployResult deployRes,
        Action<string>? logWarn = null)
    {
        if (mod.ModType.Equals("bepinex_mirror", StringComparison.OrdinalIgnoreCase))
        {
            string mirrorSrc = Path.Combine(mod.SourcePath, string.IsNullOrWhiteSpace(mod.MirrorRoot) ? "A1" : mod.MirrorRoot!);
            if (!Directory.Exists(mirrorSrc))
            {
                return (new List<string>(), new List<string>());
            }
            return DeployFromDirectory(mirrorSrc, gameDir, mod, rules, deployRes);
        }
        if (mod.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(mod.ZipPath) || !File.Exists(mod.ZipPath))
            {
                return (new List<string>(), new List<string>());
            }
            string toolsDir = Path.Combine(paths.EffectiveManagerDataDir, "tools", mod.Id.Replace(':', '_'));
            var zipRes = DeployFromZip(
                mod.ZipPath!,
                mod.ZipRootPrefix ?? "",
                gameDir,
                toolsDir,
                mod,
                rules,
                deployRes);
            if (zipRes.DeployedFiles.Count == 0)
            {
                logWarn?.Invoke($"Preloader deploy warning: '{mod.Name}' ({mod.Id}) zip deployed 0 files after stripping BepInEx baseline.");
            }
            return zipRes;
        }
        if (mod.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase))
        {
            return DeployFromPayloadDirectory(mod.SourcePath, gameDir, mod, rules, deployRes);
        }
        if (mod.ModType.Equals("bepinex_direct", StringComparison.OrdinalIgnoreCase))
        {
            return DeployFromDirectory(mod.SourcePath, gameDir, mod, rules, deployRes);
        }
        return (new List<string>(), new List<string>());
    }

    private static bool IsInternalManagerPluginMod(StandaloneModRecord mod)
    {
        if (mod.Id.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) ||
            mod.Id.Equals("FanChenModManager.Patcher", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return mod.PluginDirs.Any(p =>
            p.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) ||
            p.Equals("FanChenModManager.Patcher", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasAnyActiveDllInTargetPluginDirs(string gameDir, StandaloneModRecord mod, StandaloneNpcAndRulesDb rules, out string? occupiedDirName)
    {
        occupiedDirName = null;
        string pluginsRoot = Path.Combine(gameDir, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsRoot))
        {
            return false;
        }
        try
        {
            foreach (string pdirName in mod.PluginDirs)
            {
                if (string.IsNullOrWhiteSpace(pdirName) || pdirName.Contains(".."))
                {
                    continue;
                }
                string pdir = Path.Combine(pluginsRoot, pdirName);
                if (!Directory.Exists(pdir))
                {
                    continue;
                }
                foreach (string f in Directory.EnumerateFiles(pdir, "*.dll", SearchOption.AllDirectories))
                {
                    if (!rules.IsProtectedInternalOrContractDll(f, pluginsRoot))
                    {
                        occupiedDirName = pdirName;
                        return true;
                    }
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    /// <summary>
    /// Preloader initial code-mod deployment fallback (runs before Chainloader locks BepInEx/plugins/).
    /// Solves the architecture gap where newly enabled Workshop code mods queued for later restart
    /// (or when RestartHelper is blocked/skipped) stay permanently stuck at enabled=true, deployed=false.
    /// Strictly protects BepInEx core/patchers/interop/winhttp/FanChenModManager.InGame and isolates per-mod failures.
    /// </summary>
    public static StandalonePreloaderDeployResult DeployInitialCodeModsBeforeChainloader(
        StandalonePaths paths,
        IReadOnlyCollection<string> targetModIds,
        JsonObject? stateOverride = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        var deployResult = new StandalonePreloaderDeployResult();
        if (paths == null || targetModIds == null || targetModIds.Count == 0)
        {
            return deployResult;
        }

        StandaloneJsonHelper.EnsureCodePagesRegistered();
        paths.FillFallbacks();

        string? gameDir = paths.GameDir;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return deployResult;
        }

        var targets = new List<string>();
        var targetSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawId in targetModIds)
        {
            string clean = (rawId ?? "").Trim();
            if (!string.IsNullOrEmpty(clean) &&
                !clean.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) &&
                !clean.Equals("FanChenModManager.Patcher", StringComparison.OrdinalIgnoreCase) &&
                targetSeen.Add(clean))
            {
                targets.Add(clean);
            }
        }
        if (targets.Count == 0)
        {
            return deployResult;
        }

        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = stateOverride ?? StandaloneModScanner.LoadStateOrDefault(paths);
        StandaloneModScanner.ClearScanCaches();
        List<StandaloneModRecord> allMods = StandaloneModScanner.ScanAllMods(paths, state, rules);

        var modsById = new Dictionary<string, StandaloneModRecord>(StringComparer.Ordinal);
        var modsByBareId = new Dictionary<string, StandaloneModRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (StandaloneModRecord m in allMods)
        {
            if (!string.IsNullOrWhiteSpace(m.Id))
            {
                modsById.TryAdd(m.Id, m);
                int colon = m.Id.IndexOf(':');
                string bare = colon >= 0 ? m.Id.Substring(colon + 1) : m.Id;
                if (!string.IsNullOrWhiteSpace(bare))
                {
                    modsByBareId.TryAdd(bare, m);
                }
            }
            if (!string.IsNullOrWhiteSpace(m.WorkshopId))
            {
                modsByBareId.TryAdd(m.WorkshopId!, m);
            }
        }

        JsonObject manifest = LoadManifestOrDefault(paths);

        JsonObject deployedManifestMods = manifest["deployed_mods"] is JsonObject dm
            ? (JsonObject)JsonNode.Parse(dm.ToJsonString())!
            : new JsonObject();

        var contractRefs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (manifest["contract_refs"] is JsonObject crObj)
        {
            foreach (var kv in crObj)
            {
                contractRefs[kv.Key] = StandaloneJsonHelper.ReadStringList(kv.Value);
            }
        }

        string pluginsRoot = Path.Combine(gameDir!, "BepInEx", "plugins");
        Directory.CreateDirectory(pluginsRoot);

        bool manifestChanged = false;
        var tempDeployRes = new StandaloneDeployResult();

        foreach (string targetId in targets)
        {
            StandaloneModRecord? mod = null;
            if (!modsById.TryGetValue(targetId, out mod))
            {
                string strippedTarget = targetId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)
                    ? targetId.Substring("workshop:".Length)
                    : (targetId.IndexOf(':') is int ci && ci >= 0 ? targetId.Substring(ci + 1) : targetId);
                if (!string.IsNullOrWhiteSpace(strippedTarget))
                {
                    modsById.TryGetValue(strippedTarget, out mod);
                    if (mod == null)
                    {
                        modsByBareId.TryGetValue(strippedTarget, out mod);
                    }
                }
            }

            if (mod == null)
            {
                deployResult.FailedModIds.Add(targetId);
                string w = $"Preloader initial deploy: mod '{targetId}' not found on disk yet (will retry on next launch).";
                deployResult.Warnings.Add(w);
                logWarn?.Invoke(w);
                continue;
            }

            if (!mod.IsCodeMod || !mod.Deployable ||
                mod.Source.Equals("installed", StringComparison.OrdinalIgnoreCase) ||
                IsInternalManagerPluginMod(mod))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(mod.SourcePath) || !Directory.Exists(mod.SourcePath))
            {
                deployResult.FailedModIds.Add(mod.Id);
                string w = $"Preloader initial deploy: source directory missing for '{mod.Name}' ({mod.Id}).";
                deployResult.Warnings.Add(w);
                logWarn?.Invoke(w);
                continue;
            }

            try
            {
                var modPluginDirSet = new HashSet<string>(
                    mod.PluginDirs.Where(d => !string.IsNullOrWhiteSpace(d)),
                    StringComparer.OrdinalIgnoreCase);

                var otherModsSharingDir = new List<StandaloneModRecord>();
                if (modPluginDirSet.Count > 0)
                {
                    foreach (StandaloneModRecord other in allMods)
                    {
                        if (string.Equals(other.Id, mod.Id, StringComparison.Ordinal) || !other.IsCodeMod)
                        {
                            continue;
                        }
                        if (other.PluginDirs.Any(pd => modPluginDirSet.Contains(pd)))
                        {
                            otherModsSharingDir.Add(other);
                        }
                    }
                }

                var otherManifestOwners = new List<string>();
                if (modPluginDirSet.Count > 0)
                {
                    foreach (var kv in deployedManifestMods)
                    {
                        if (string.Equals(kv.Key, mod.Id, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        if (kv.Value is JsonObject otherRec)
                        {
                            List<string> otherPdirs = StandaloneJsonHelper.ReadStringList(otherRec["plugin_dirs"]);
                            if (otherPdirs.Any(pd => modPluginDirSet.Contains(pd)))
                            {
                                otherManifestOwners.Add(kv.Key);
                            }
                        }
                    }
                }

                // Same-plugin-dir collision guard:
                // 1) Never overwrite when another mod sharing PluginDirs is STILL enabled in current state.
                StandaloneModRecord? activeCompetitor = otherModsSharingDir.FirstOrDefault(o => o.Enabled);
                if (activeCompetitor != null)
                {
                    deployResult.FailedModIds.Add(mod.Id);
                    string w = $"Preloader initial deploy skipped '{mod.Name}' ({mod.Id}): shared plugin directory is still occupied by enabled mod '{activeCompetitor.Name}' ({activeCompetitor.Id}).";
                    deployResult.Warnings.Add(w);
                    logWarn?.Invoke(w);
                    continue;
                }

                bool isOwnedInManifest = deployedManifestMods[mod.Id] is JsonObject;
                // 2) Never overwrite when target dir already contains active unmanaged/other DLL(s) and mod is not manifest owner.
                if (!isOwnedInManifest && HasAnyActiveDllInTargetPluginDirs(gameDir!, mod, rules, out string? occupiedDir))
                {
                    deployResult.FailedModIds.Add(mod.Id);
                    string w = $"Preloader initial deploy skipped '{mod.Name}' ({mod.Id}): target plugin dir '{occupiedDir}' already contains active DLL(s).";
                    deployResult.Warnings.Add(w);
                    logWarn?.Invoke(w);
                    continue;
                }

                string? currentFp = ComputeModSourceFingerprint(mod);

                // Anti-impersonation fast-path guard:
                // ONLY allow renaming existing .dll.disabled -> .dll when either:
                //   (a) mod.Id is explicitly recorded in deploy_manifest.json with no other same-dir manifest owner, OR
                //   (b) no other mod / manifest entry shares any of mod.PluginDirs.
                // Otherwise (e.g. switching from disabled 3860456011 to newly enabled 3849124280 sharing WorldApartTrainer/),
                // bypass fast-path and extract mod's real binary from source!
                bool fastPathSafe = (isOwnedInManifest && otherManifestOwners.Count == 0) ||
                                    (otherModsSharingDir.Count == 0 && otherManifestOwners.Count == 0);

                if (fastPathSafe &&
                    HasAllPluginDirsAndContractsOnDisk(pluginsRoot, mod) &&
                    (mod.IsDisabledOnDisk || HasDisabledPluginDllOnDisk(gameDir!, mod, rules)))
                {
                    ToggleInstalledPluginDlls(gameDir!, mod, enable: true, rules);
                    JsonObject entryObj = deployedManifestMods[mod.Id] is JsonObject existing
                        ? (JsonObject)JsonNode.Parse(existing.ToJsonString())!
                        : new JsonObject
                        {
                            ["mod_type"] = mod.ModType,
                            ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                            ["files"] = new JsonArray(),
                            ["contracts"] = StandaloneJsonHelper.ToJsonArray(mod.Contracts),
                        };
                    if (!string.IsNullOrEmpty(currentFp))
                    {
                        entryObj["source_fingerprint"] = currentFp;
                    }
                    deployedManifestMods[mod.Id] = entryObj;
                    manifestChanged = true;
                    deployResult.DeployedModIds.Add(mod.Id);
                    logInfo?.Invoke($"Preloader initial deploy re-enabled '{mod.Name}' ({mod.Id}) via fast path.");
                    continue;
                }

                // If displacing a disabled same-dir competitor, remove its stale .dll.disabled/.dll.off files first
                // so a differently named disabled DLL (e.g. XianGeTrainer.dll.disabled) never lingers next to the new mod.
                if (otherManifestOwners.Count > 0 || otherModsSharingDir.Count > 0)
                {
                    foreach (string pdirName in modPluginDirSet)
                    {
                        if (pdirName.Contains(".."))
                        {
                            continue;
                        }
                        string pdirFull = Path.Combine(pluginsRoot, pdirName);
                        if (!Directory.Exists(pdirFull))
                        {
                            continue;
                        }
                        foreach (string disabledFile in Directory.EnumerateFiles(pdirFull, "*", SearchOption.AllDirectories))
                        {
                            if ((disabledFile.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                                 disabledFile.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase)) &&
                                !rules.IsProtectedInternalOrContractDll(disabledFile, pluginsRoot))
                            {
                                try { File.Delete(disabledFile); } catch { }
                            }
                        }
                    }
                }

                // Full extraction using the same sandbox-verified pipelines (strictly stripping BepInEx core/winhttp/interop/manager/clutter)
                (List<string> filesCopied, List<string> contractsCopied) =
                    DeploySingleCodeModFromSource(paths, gameDir!, mod, rules, tempDeployRes, w =>
                    {
                        deployResult.Warnings.Add(w);
                        logWarn?.Invoke(w);
                    });

                bool landed = filesCopied.Count > 0 || HasAnyActiveDllInTargetPluginDirs(gameDir!, mod, rules, out _);
                if (!landed)
                {
                    deployResult.FailedModIds.Add(mod.Id);
                    string w = $"Preloader initial deploy produced 0 active plugin files for '{mod.Name}' ({mod.Id}).";
                    deployResult.Warnings.Add(w);
                    logWarn?.Invoke(w);
                    continue;
                }

                foreach (string contract in contractsCopied)
                {
                    AddContractRef(contractRefs, tempDeployRes.ProtectedContracts, contract, mod.Id);
                }

                // Remove displaced disabled previous same-dir manifest owner(s) before recording the new owner
                foreach (string oldOwnerId in otherManifestOwners)
                {
                    deployedManifestMods.Remove(oldOwnerId);
                }

                var rec = new JsonObject
                {
                    ["mod_type"] = mod.ModType,
                    ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                    ["files"] = StandaloneJsonHelper.ToJsonArray(filesCopied),
                    ["contracts"] = StandaloneJsonHelper.ToJsonArray(contractsCopied),
                };
                if (!string.IsNullOrEmpty(currentFp))
                {
                    rec["source_fingerprint"] = currentFp;
                }
                deployedManifestMods[mod.Id] = rec;

                manifestChanged = true;
                deployResult.DeployedModIds.Add(mod.Id);
                logInfo?.Invoke($"Preloader initial-deployed '{mod.Name}' ({mod.Id}): {filesCopied.Count} file(s).");
            }
            catch (Exception ex)
            {
                deployResult.FailedModIds.Add(mod.Id);
                string w = $"Preloader initial deploy skipped '{mod.Name}' ({mod.Id}): {ex.Message}";
                deployResult.Warnings.Add(w);
                logWarn?.Invoke(w);
            }
        }

        if (manifestChanged)
        {
            var newContractRefsObj = new JsonObject();
            foreach (var kv in contractRefs)
            {
                newContractRefsObj[kv.Key] = StandaloneJsonHelper.ToJsonArray(kv.Value);
            }
            manifest["deployed_mods"] = deployedManifestMods;
            manifest["contract_refs"] = newContractRefsObj;
            manifest["last_deployed_at"] = StandaloneJsonHelper.NowIsoUtc();
            StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);
            StandaloneModScanner.ClearScanCaches();
        }

        return deployResult;
    }

    /// <summary>
    /// Preloader hot-sync for enabled third-party Workshop/local mods before Chainloader locks plugins/.
    /// Lazily backfills missing v1.0.0 source_fingerprint without recopying, updates changed enabled code mods
    /// in-place while strictly preserving user .cfg / runtime folders, performs one-shot initial self-heal for
    /// legacy v1.4.1 stuck enabled=true/deployed=false code mods (with strict anti-resurrection and same-dir
    /// collision guards), isolates per-mod errors, and refreshes native ModRegistry prefs when a winning UGC pack changes.
    /// </summary>
    public static StandalonePreloaderSyncResult SyncUpdatedModsBeforeChainloader(
        StandalonePaths paths,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        var syncRes = new StandalonePreloaderSyncResult();
        if (paths == null)
        {
            return syncRes;
        }

        StandaloneJsonHelper.EnsureCodePagesRegistered();
        paths.FillFallbacks();

        string? gameDir = paths.GameDir;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return syncRes;
        }

        bool hasManifestFile = File.Exists(paths.EffectiveManifestPath);
        bool hasStateFile = File.Exists(paths.EffectiveStatePath);
        if (!hasManifestFile && !hasStateFile)
        {
            return syncRes;
        }

        JsonObject manifest = LoadManifestOrDefault(paths);

        syncRes.Checked = true;
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        List<StandaloneModRecord> allMods = StandaloneModScanner.ScanAllMods(paths, state, rules);

        var explicitEnabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (state["enabled_mods"] is JsonObject emObj)
        {
            foreach (var kv in emObj)
            {
                explicitEnabledMap[kv.Key] = StandaloneJsonHelper.GetBool(emObj, kv.Key, false);
            }
        }

        JsonObject deployedManifestMods = manifest["deployed_mods"] is JsonObject dm
            ? (JsonObject)JsonNode.Parse(dm.ToJsonString())!
            : new JsonObject();

        var contractRefs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (manifest["contract_refs"] is JsonObject crObj)
        {
            foreach (var kv in crObj)
            {
                contractRefs[kv.Key] = StandaloneJsonHelper.ReadStringList(kv.Value);
            }
        }

        bool manifestChanged = false;
        var tempDeployRes = new StandaloneDeployResult();

        // 1. Enabled third-party code mods
        foreach (StandaloneModRecord mod in allMods)
        {
            if (!mod.IsCodeMod || !mod.Deployable || !mod.Enabled ||
                mod.Source.Equals("installed", StringComparison.OrdinalIgnoreCase) ||
                IsInternalManagerPluginMod(mod))
            {
                continue;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(mod.SourcePath) || !Directory.Exists(mod.SourcePath))
                {
                    continue;
                }
                if (mod.IsDisabledOnDisk || HasDisabledPluginDllOnDisk(gameDir!, mod, rules))
                {
                    // Never resurrect a mod explicitly disabled as .dll.disabled on disk
                    continue;
                }

                string? currentFp = ComputeModSourceFingerprint(mod);
                if (string.IsNullOrEmpty(currentFp))
                {
                    continue;
                }

                JsonObject? rec = deployedManifestMods[mod.Id] as JsonObject;
                if (rec == null)
                {
                    if (mod.Deployed)
                    {
                        // Guard against claiming manifest ownership of a PluginDir already owned by another manifest entry
                        bool claimedByAnotherManifestOwner = false;
                        if (mod.PluginDirs.Count > 0)
                        {
                            var pdirSet = new HashSet<string>(mod.PluginDirs, StringComparer.OrdinalIgnoreCase);
                            foreach (var kv in deployedManifestMods)
                            {
                                if (string.Equals(kv.Key, mod.Id, StringComparison.Ordinal))
                                {
                                    continue;
                                }
                                if (kv.Value is JsonObject otherRec &&
                                    StandaloneJsonHelper.ReadStringList(otherRec["plugin_dirs"]).Any(pd => pdirSet.Contains(pd)))
                                {
                                    claimedByAnotherManifestOwner = true;
                                    break;
                                }
                            }
                        }
                        if (claimedByAnotherManifestOwner)
                        {
                            continue;
                        }

                        // Lazy backfill for already-deployed mod missing manifest entry
                        deployedManifestMods[mod.Id] = new JsonObject
                        {
                            ["mod_type"] = mod.ModType,
                            ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                            ["contracts"] = StandaloneJsonHelper.ToJsonArray(mod.Contracts),
                            ["source_fingerprint"] = currentFp,
                        };
                        manifestChanged = true;
                        syncRes.BackfilledFingerprintsCount++;
                        continue;
                    }

                    // One-shot v1.4.1 stuck-state self-heal (4 ironclad guards):
                    // 1) rec == null (never previously deployed in deploy_manifest.json -> zero resurrection!)
                    // 2) state["enabled_mods"] EXPLICITLY has mod.Id == true
                    // 3) !mod.Deployed && !IsDisabledOnDisk && !HasDisabledPluginDllOnDisk && Deployable
                    // 4) Same-plugin-dir collision guard: never overwrite an occupied target PluginDir!
                    bool explicitlyEnabled = explicitEnabledMap.TryGetValue(mod.Id, out bool exEn) && exEn;
                    if (!explicitlyEnabled)
                    {
                        continue;
                    }
                    if (HasAnyActiveDllInTargetPluginDirs(gameDir!, mod, rules, out string? occupiedDir))
                    {
                        string colWarn = $"Skipped one-shot initial self-heal for '{mod.Name}' ({mod.Id}): target plugin dir '{occupiedDir}' already contains active DLL(s).";
                        syncRes.Warnings.Add(colWarn);
                        logWarn?.Invoke(colWarn);
                        continue;
                    }

                    (List<string> healFiles, List<string> healContracts) =
                        DeploySingleCodeModFromSource(paths, gameDir!, mod, rules, tempDeployRes, w =>
                        {
                            syncRes.Warnings.Add(w);
                            logWarn?.Invoke(w);
                        });

                    if (healFiles.Count == 0)
                    {
                        continue;
                    }

                    foreach (string contract in healContracts)
                    {
                        AddContractRef(contractRefs, tempDeployRes.ProtectedContracts, contract, mod.Id);
                    }

                    deployedManifestMods[mod.Id] = new JsonObject
                    {
                        ["mod_type"] = mod.ModType,
                        ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs),
                        ["files"] = StandaloneJsonHelper.ToJsonArray(healFiles),
                        ["contracts"] = StandaloneJsonHelper.ToJsonArray(healContracts),
                        ["source_fingerprint"] = currentFp,
                    };
                    manifestChanged = true;
                    syncRes.UpdatedCodeModsCount++;
                    syncRes.UpdatedModIds.Add(mod.Id);
                    logInfo?.Invoke($"Preloader self-healed stuck initial code mod '{mod.Name}' ({mod.Id}): {healFiles.Count} file(s).");
                    continue;
                }

                // Guardrail: NEVER resurrect a mod previously recorded in deploy_manifest whose plugin dir was manually deleted!
                if (!mod.Deployed)
                {
                    continue;
                }

                string? prevFp = StandaloneJsonHelper.GetString(rec, "source_fingerprint");
                if (string.IsNullOrWhiteSpace(prevFp))
                {
                    // Backward-compatible v1.0.0 lazy backfill: record fingerprint without recopying
                    rec["source_fingerprint"] = currentFp;
                    manifestChanged = true;
                    syncRes.BackfilledFingerprintsCount++;
                    continue;
                }

                if (string.Equals(prevFp, currentFp, StringComparison.Ordinal))
                {
                    continue;
                }

                // Source changed! Bypass fast-path and hot-sync in-place while preserving user configs & runtime dirs.
                (List<string> filesCopied, List<string> contractsCopied) =
                    DeploySingleCodeModFromSource(paths, gameDir!, mod, rules, tempDeployRes, w =>
                    {
                        syncRes.Warnings.Add(w);
                        logWarn?.Invoke(w);
                    });

                if (filesCopied.Count == 0 && !mod.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string contract in contractsCopied)
                {
                    AddContractRef(contractRefs, tempDeployRes.ProtectedContracts, contract, mod.Id);
                }

                rec["mod_type"] = mod.ModType;
                rec["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(mod.PluginDirs);
                rec["files"] = StandaloneJsonHelper.ToJsonArray(filesCopied);
                rec["contracts"] = StandaloneJsonHelper.ToJsonArray(contractsCopied);
                rec["source_fingerprint"] = currentFp;
                deployedManifestMods[mod.Id] = rec;

                manifestChanged = true;
                syncRes.UpdatedCodeModsCount++;
                syncRes.UpdatedModIds.Add(mod.Id);
                logInfo?.Invoke($"Preloader hot-synced updated mod '{mod.Name}' ({mod.Id}): {filesCopied.Count} file(s).");
            }
            catch (Exception ex)
            {
                // Fault isolation: keep previous source_fingerprint intact so next launch retries cleanly
                string w = $"Skipped preloader hot-sync for '{mod.Name}' ({mod.Id}): {ex.Message}";
                syncRes.Warnings.Add(w);
                logWarn?.Invoke(w);
            }
        }

        // 2. Enabled native_ugc packs (refresh _fanchen_override if a winning pack updated)
        List<StandaloneModRecord> ugcMods = allMods.Where(m => m.IsNativeUgc).ToList();
        JsonObject ugcFps = manifest["ugc_source_fingerprints"] is JsonObject existingUgcFps
            ? (JsonObject)JsonNode.Parse(existingUgcFps.ToJsonString())!
            : new JsonObject();

        var winningModIds = new HashSet<string>(StringComparer.Ordinal);
        if (manifest["ugc_override_state"] is JsonObject uos && uos["winning_slots"] is JsonObject wsObj)
        {
            foreach (var kv in wsObj)
            {
                string wid = (StandaloneJsonHelper.GetString(wsObj, kv.Key) ?? "").Trim();
                if (!string.IsNullOrEmpty(wid))
                {
                    winningModIds.Add(wid);
                }
            }
        }

        bool needRefreshUgcOverride = false;
        foreach (StandaloneModRecord mod in ugcMods)
        {
            if (!mod.Enabled || mod.IsUgcDisabledOnDisk)
            {
                continue;
            }
            try
            {
                if (string.IsNullOrWhiteSpace(mod.SourcePath) || !Directory.Exists(mod.SourcePath))
                {
                    continue;
                }
                string? currentFp = ComputeModSourceFingerprint(mod);
                if (string.IsNullOrEmpty(currentFp))
                {
                    continue;
                }

                string? prevFp = StandaloneJsonHelper.GetString(ugcFps, mod.Id);
                if (string.IsNullOrWhiteSpace(prevFp))
                {
                    ugcFps[mod.Id] = currentFp;
                    manifestChanged = true;
                    syncRes.BackfilledFingerprintsCount++;
                    continue;
                }
                if (string.Equals(prevFp, currentFp, StringComparison.Ordinal))
                {
                    continue;
                }

                ugcFps[mod.Id] = currentFp;
                manifestChanged = true;
                if (winningModIds.Contains(mod.Id))
                {
                    needRefreshUgcOverride = true;
                }
            }
            catch (Exception ex)
            {
                string w = $"Skipped UGC fingerprint check for '{mod.Name}' ({mod.Id}): {ex.Message}";
                syncRes.Warnings.Add(w);
                logWarn?.Invoke(w);
            }
        }

        // Always clean any legacy _fanchen_override / __FanChenMergedOverride & heal legacy mod.json.fanchen_disabled on boot
        RemoveManagedUgcOverridePack(paths);
        foreach (StandaloneModRecord mod in ugcMods)
        {
            if (mod.IsUgcDisabledOnDisk && !string.IsNullOrWhiteSpace(mod.SourcePath) && Directory.Exists(mod.SourcePath))
            {
                try
                {
                    EnableUgcPackOnDisk(mod.SourcePath);
                    mod.IsUgcDisabledOnDisk = false;
                }
                catch
                {
                    // Best effort legacy heal
                }
            }
        }

        if (needRefreshUgcOverride)
        {
            try
            {
                int entries = SynthesizeUgcOverridePack(paths, ugcMods, state, manifest);
                syncRes.RefreshedUgcOverrides = true;
                manifestChanged = true;
                logInfo?.Invoke($"Preloader synced native ModRegistry prefs ({entries} active avatar entries).");
            }
            catch (Exception ex)
            {
                string w = $"Skipped preloader native ModRegistry sync: {ex.Message}";
                syncRes.Warnings.Add(w);
                logWarn?.Invoke(w);
            }
        }

        if (manifestChanged)
        {
            var newContractRefsObj = new JsonObject();
            foreach (var kv in contractRefs)
            {
                newContractRefsObj[kv.Key] = StandaloneJsonHelper.ToJsonArray(kv.Value);
            }
            manifest["deployed_mods"] = deployedManifestMods;
            manifest["contract_refs"] = newContractRefsObj;
            manifest["ugc_source_fingerprints"] = ugcFps;
            StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);
        }

        if (syncRes.UpdatedCodeModsCount > 0 || syncRes.RefreshedUgcOverrides)
        {
            try
            {
                StandaloneModScanner.ClearScanCaches();
                ExportInGameCatalog(paths, state, rules, syncToGameDir: true);
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"Preloader catalog refresh skipped: {ex.Message}");
            }
        }

        return syncRes;
    }

    private static bool HasDisabledPluginDllOnDisk(string gameDir, StandaloneModRecord mod, StandaloneNpcAndRulesDb rules)
    {
        string pluginsRoot = Path.Combine(gameDir, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsRoot))
        {
            return false;
        }
        try
        {
            foreach (string pdirName in mod.PluginDirs)
            {
                string pdir = Path.Combine(pluginsRoot, pdirName);
                if (!Directory.Exists(pdir))
                {
                    continue;
                }
                bool anyActive = false;
                bool anyDisabled = false;
                foreach (string f in Directory.EnumerateFiles(pdir, "*", SearchOption.AllDirectories))
                {
                    if (rules.IsProtectedInternalOrContractDll(f, pluginsRoot))
                    {
                        continue;
                    }
                    string lname = Path.GetFileName(f).ToLowerInvariant();
                    if (lname.EndsWith(".dll", StringComparison.Ordinal))
                    {
                        anyActive = true;
                    }
                    else if (lname.EndsWith(".dll.disabled", StringComparison.Ordinal) ||
                             lname.EndsWith(".dll.off", StringComparison.Ordinal))
                    {
                        anyDisabled = true;
                    }
                }
                if (anyDisabled && !anyActive)
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    private static bool MatchesUiSkinAsset(string relPosix)
    {
        if (relPosix.Contains('/'))
        {
            return false;
        }
        foreach (string pat in ZipUiSkinPatterns)
        {
            if (StandaloneNpcAndRulesDb.WildcardMatch(relPosix, pat))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsCompanionToolRelPath(string relPosix, HashSet<string> headlessExes)
    {
        string norm = relPosix.Replace('\\', '/').TrimStart('/');
        string top = norm.Split('/')[0];
        if (top.Equals("bepinex", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("licenses", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!norm.Contains('/'))
        {
            return norm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !headlessExes.Contains(norm);
        }
        if (top.Equals("写卡小工具", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("目前游戏世界书范本", StringComparison.OrdinalIgnoreCase) ||
            top.Equals("tools", StringComparison.OrdinalIgnoreCase) ||
            top.Contains("工具", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string fname = Path.GetFileName(norm);
        return fname.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !headlessExes.Contains(fname);
    }

    private static bool ContainsTraversalSegment(string relPath)
    {
        foreach (string seg in relPath.Replace('\\', '/').Split('/'))
        {
            if (seg == ".." || seg.Contains(':'))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountSlashes(string s)
    {
        int n = 0;
        foreach (char c in s)
        {
            if (c == '/') n++;
        }
        return n;
    }

    private static StandaloneProfileRecord SaveProfileInStateObject(
        JsonObject state,
        string cleanName,
        IReadOnlyList<string> enabledIds,
        string description)
    {
        StandaloneModScanner.EnsureBuiltinVanillaProfile(state);
        JsonObject profs = EnsureJsonObject(state, "profiles");
        JsonObject? existing = profs[cleanName] as JsonObject;
        if (existing != null && StandaloneJsonHelper.GetBool(existing, "builtin", false))
        {
            throw new InvalidOperationException($"内置方案「{cleanName}」不可覆盖。");
        }
        string now = StandaloneJsonHelper.NowIsoUtc();
        string createdAt = StandaloneJsonHelper.GetString(existing, "created_at") ?? now;
        string desc = !string.IsNullOrEmpty(description)
            ? description
            : (StandaloneJsonHelper.GetString(existing, "description") ?? "");

        List<string> dedup = enabledIds.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var rec = new StandaloneProfileRecord
        {
            Name = cleanName,
            EnabledIds = dedup,
            Description = desc,
            Builtin = false,
            CreatedAt = createdAt,
            UpdatedAt = now,
        };
        profs[cleanName] = rec.ToJsonObject();
        return rec;
    }

    private static bool DeleteProfileInStateObject(JsonObject state, string name, out string message)
    {
        string cleanName = (name ?? "").Trim();
        if (string.IsNullOrEmpty(cleanName))
        {
            message = "配置方案名称不能为空。";
            return false;
        }
        StandaloneModScanner.EnsureBuiltinVanillaProfile(state);
        if (state["profiles"] is not JsonObject profs || profs[cleanName] is not JsonObject target)
        {
            message = $"配置方案「{cleanName}」不存在。";
            return false;
        }
        if (StandaloneJsonHelper.GetBool(target, "builtin", false))
        {
            message = $"内置方案「{cleanName}」不可删除。";
            return false;
        }
        profs.Remove(cleanName);
        if (string.Equals(StandaloneJsonHelper.GetString(state, "active_profile"), cleanName, StringComparison.Ordinal))
        {
            state["active_profile"] = "默认方案";
        }
        message = $"已删除配置方案「{cleanName}」。";
        return true;
    }

    private static void ApplyProfileToStateObject(
        StandalonePaths paths,
        JsonObject state,
        string profileName,
        StandaloneNpcAndRulesDb rules)
    {
        StandaloneModScanner.EnsureBuiltinVanillaProfile(state);
        JsonObject profs = EnsureJsonObject(state, "profiles");
        if (profs[profileName] is not JsonObject prof)
        {
            return;
        }

        var targetEnabled = new HashSet<string>(
            StandaloneJsonHelper.ReadStringList(prof["enabled_ids"]),
            StringComparer.Ordinal);

        var knownIds = new HashSet<string>(StringComparer.Ordinal);
        if (state["enabled_mods"] is JsonObject oldEm)
        {
            foreach (var kv in oldEm)
            {
                knownIds.Add(kv.Key);
            }
        }
        foreach (StandaloneModRecord m in StandaloneModScanner.ScanAllMods(paths, state, rules))
        {
            knownIds.Add(m.Id);
        }
        foreach (string eid in targetEnabled)
        {
            knownIds.Add(eid);
        }

        var newEm = new JsonObject();
        foreach (string mid in knownIds.OrderBy(x => x, StringComparer.Ordinal))
        {
            newEm[mid] = targetEnabled.Contains(mid);
        }
        state["enabled_mods"] = newEm;
        state["active_profile"] = profileName;
    }

    private static JsonObject LoadManifestOrDefault(StandalonePaths paths)
    {
        JsonObject? loaded = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveManifestPath);
        if (loaded != null)
        {
            return loaded;
        }
        return new JsonObject
        {
            ["schema_version"] = 2,
            ["bepinex_managed"] = false,
            ["bepinex_version"] = null,
            ["last_game_assembly_hash"] = null,
            ["last_deployed_at"] = null,
            ["deployed_mods"] = new JsonObject(),
            ["contract_refs"] = new JsonObject(),
            ["disabled_ugc_mods"] = new JsonObject(),
            ["ugc_override_state"] = null,
            ["ingame_bridge_state"] = null,
        };
    }

    private static (List<JsonObject> Operations, List<string> ExistingFiles) SelectPendingOpsPayload(StandalonePaths paths)
    {
        var candidates = new List<string> { paths.EffectivePendingOpsPath };
        if (!string.IsNullOrWhiteSpace(paths.BepInExConfigDir))
        {
            string mirror1 = Path.Combine(paths.BepInExConfigDir!, "FanChenModManager.pending_ops.json");
            string mirror2 = Path.Combine(paths.BepInExConfigDir!, "ModManager.pending.json");
            if (!candidates.Contains(mirror1, StringComparer.OrdinalIgnoreCase)) candidates.Add(mirror1);
            if (!candidates.Contains(mirror2, StringComparer.OrdinalIgnoreCase)) candidates.Add(mirror2);
        }

        var existingFiles = new List<string>();
        var parsedPayloads = new List<(string CreatedAt, DateTime Mtime, List<JsonObject> Ops)>();

        foreach (string p in candidates)
        {
            if (!File.Exists(p))
            {
                continue;
            }
            existingFiles.Add(p);
            JsonObject? data = StandaloneJsonHelper.TryParseJsonObjectFile(p);
            if (data?["operations"] is JsonArray arr)
            {
                var ops = new List<JsonObject>();
                foreach (JsonNode? item in arr)
                {
                    if (item is JsonObject opObj)
                    {
                        ops.Add((JsonObject)JsonNode.Parse(opObj.ToJsonString())!);
                    }
                }
                string createdAt = StandaloneJsonHelper.GetString(data, "created_at") ?? "";
                DateTime mtime = File.GetLastWriteTimeUtc(p);
                parsedPayloads.Add((createdAt, mtime, ops));
            }
        }

        if (parsedPayloads.Count == 0)
        {
            return (new List<JsonObject>(), existingFiles);
        }

        List<(string CreatedAt, DateTime Mtime, List<JsonObject> Ops)> nonEmpty =
            parsedPayloads.Where(x => x.Ops.Count > 0).ToList();
        var pool = nonEmpty.Count > 0 ? nonEmpty : parsedPayloads;
        pool.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(b.CreatedAt, a.CreatedAt);
            return c != 0 ? c : b.Mtime.CompareTo(a.Mtime);
        });

        // Merge distinct extra operations if a secondary mirror has additional ops
        var merged = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in pool)
        {
            foreach (JsonObject op in item.Ops)
            {
                if (seen.Add(op.ToJsonString()))
                {
                    merged.Add(op);
                }
            }
        }

        return (merged, existingFiles);
    }

    private static void DeletePendingFiles(IEnumerable<string> files)
    {
        foreach (string f in files)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(f) && File.Exists(f))
                {
                    File.Delete(f);
                }
            }
            catch
            {
                // Best effort delete
            }
        }
    }

    public static string? ComputeGameAssemblyFingerprint(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return null;
        }
        string gaPath = Path.Combine(gameDir!, "GameAssembly.dll");
        if (!File.Exists(gaPath))
        {
            return null;
        }
        try
        {
            var fi = new FileInfo(gaPath);
            long mtimeSec = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
            return $"{fi.Length}|{mtimeSec}";
        }
        catch
        {
            return null;
        }
    }

    public static bool CheckInteropStale(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return false;
        }
        string coreDir = Path.Combine(gameDir!, "BepInEx", "core");
        bool bepinexInstalled = File.Exists(Path.Combine(coreDir, "BepInEx.Core.dll")) ||
                                File.Exists(Path.Combine(coreDir, "BepInEx.Unity.IL2CPP.dll"));
        if (!bepinexInstalled)
        {
            return false;
        }
        string gaPath = Path.Combine(gameDir!, "GameAssembly.dll");
        if (!File.Exists(gaPath))
        {
            return false;
        }
        string hashPath = Path.Combine(gameDir!, "BepInEx", "interop", "assembly-hash.txt");
        if (!File.Exists(hashPath))
        {
            return true;
        }
        try
        {
            return File.GetLastWriteTimeUtc(gaPath) > File.GetLastWriteTimeUtc(hashPath).AddSeconds(2);
        }
        catch
        {
            return false;
        }
    }

    public static string GetInteropRebuiltNoticePath(StandalonePaths paths)
    {
        paths.FillFallbacks();
        if (!string.IsNullOrWhiteSpace(paths.GameDir))
        {
            return Path.Combine(paths.GameDir!, "BepInEx", "cache", "FanChenModManager", InteropRebuiltNoticeFileName);
        }
        return Path.Combine(paths.EffectiveManagerDataDir, InteropRebuiltNoticeFileName);
    }

    /// <summary>
    /// Called during Preloader Initialize (strictly AFTER BepInEx Il2CppInteropManager finishes).
    /// Silently initializes last_game_assembly_fingerprint on legacy v1.1.1 manifests without false positives;
    /// writes one-shot interop_rebuilt_notice.json only when GameAssembly.dll fingerprint genuinely changed
    /// AND BepInEx/interop/assembly-hash.txt was refreshed within the last 180 seconds.
    /// </summary>
    public static bool RecordInteropRebuiltNoticeIfChanged(
        StandalonePaths paths,
        Action<string>? logInfo = null)
    {
        if (paths == null)
        {
            return false;
        }
        paths.FillFallbacks();
        string? gameDir = paths.GameDir;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return false;
        }

        string? currentFp = ComputeGameAssemblyFingerprint(gameDir);
        if (string.IsNullOrEmpty(currentFp))
        {
            return false;
        }

        try
        {
            JsonObject manifest = LoadManifestOrDefault(paths);
            string? prevFp = StandaloneJsonHelper.GetString(manifest, "last_game_assembly_fingerprint");

            // Upgrade from v1.1.1 (no baseline fingerprint yet): silently initialize without false positive!
            if (string.IsNullOrWhiteSpace(prevFp))
            {
                manifest["last_game_assembly_fingerprint"] = currentFp;
                StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);
                return false;
            }

            if (string.Equals(prevFp, currentFp, StringComparison.Ordinal))
            {
                return false;
            }

            manifest["last_game_assembly_fingerprint"] = currentFp;
            StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveManifestPath, manifest);

            string hashPath = Path.Combine(gameDir!, "BepInEx", "interop", "assembly-hash.txt");
            if (!File.Exists(hashPath))
            {
                return false;
            }

            double ageSec = (DateTime.UtcNow - File.GetLastWriteTimeUtc(hashPath)).TotalSeconds;
            if (ageSec < -30.0 || ageSec > 180.0)
            {
                return false;
            }

            var notice = new InteropRebuiltNotice
            {
                PreviousFingerprint = prevFp!,
                CurrentFingerprint = currentFp!,
                DetectedAtUtc = StandaloneJsonHelper.NowIsoUtc(),
                AssemblyHashAgeSeconds = Math.Max(0L, (long)Math.Round(ageSec)),
                Message = "检测到《不问凡尘》本体已更新，运行底座缓存已自动重建完成，后续启动将恢复秒开。",
            };
            StandaloneJsonHelper.AtomicWriteJson(GetInteropRebuiltNoticePath(paths), notice.ToJsonObject());
            logInfo?.Invoke("Recorded one-shot interop_rebuilt_notice.json after GameAssembly.dll update.");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryConsumeInteropRebuiltNotice(StandalonePaths paths, out InteropRebuiltNotice? notice)
    {
        notice = null;
        if (paths == null)
        {
            return false;
        }
        string noticePath = GetInteropRebuiltNoticePath(paths);
        if (!File.Exists(noticePath))
        {
            return false;
        }
        try
        {
            JsonObject? obj = StandaloneJsonHelper.TryParseJsonObjectFile(noticePath);
            if (obj != null)
            {
                notice = new InteropRebuiltNotice
                {
                    PreviousFingerprint = StandaloneJsonHelper.GetString(obj, "previous_fingerprint") ?? "",
                    CurrentFingerprint = StandaloneJsonHelper.GetString(obj, "current_fingerprint") ?? "",
                    DetectedAtUtc = StandaloneJsonHelper.GetString(obj, "detected_at_utc") ?? "",
                    AssemblyHashAgeSeconds = StandaloneJsonHelper.GetLong(obj, "assembly_hash_age_seconds", 0),
                    Message = StandaloneJsonHelper.GetString(obj, "message")
                              ?? "检测到《不问凡尘》本体已更新，运行底座缓存已自动重建完成，后续启动将恢复秒开。",
                };
            }
        }
        catch
        {
            notice = null;
        }
        finally
        {
            try
            {
                if (File.Exists(noticePath))
                {
                    File.Delete(noticePath);
                }
            }
            catch
            {
                // Best effort delete so notice is one-shot
            }
        }
        return notice != null;
    }

    public static string? ComputeGameAssemblyHash(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return null;
        }
        string? gaFp = ComputeFastFileFingerprint(Path.Combine(gameDir!, "GameAssembly.dll"));
        string? metaFp = ComputeFastFileFingerprint(Path.Combine(gameDir!, "WorldApart_Data", "il2cpp_data", "Metadata", "global-metadata.dat"));
        if (gaFp == null && metaFp == null)
        {
            return null;
        }
        string combined = $"ga={gaFp ?? "none"}|meta={metaFp ?? "none"}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(combined));
        return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 24);
    }

    private static string? ComputeFastFileFingerprint(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }
        try
        {
            var fi = new FileInfo(filePath);
            long size = fi.Length;
            long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
            const int chunk = 65_536;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (size <= chunk * 2)
            {
                byte[] all = new byte[size];
                int read = fs.Read(all, 0, all.Length);
                sha.AppendData(all, 0, read);
            }
            else
            {
                byte[] buf = new byte[chunk];
                int r1 = fs.Read(buf, 0, chunk);
                sha.AppendData(buf, 0, r1);
                fs.Seek(size - chunk, SeekOrigin.Begin);
                int r2 = fs.Read(buf, 0, chunk);
                sha.AppendData(buf, 0, r2);
            }

            string hex16 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant().Substring(0, 16);
            return $"{size}:{mtime}:{hex16}";
        }
        catch
        {
            return null;
        }
    }

    private static IDisposable AcquireDeployLock(StandalonePaths paths, TimeSpan timeout)
    {
        string dataDir = paths.EffectiveManagerDataDir;
        Directory.CreateDirectory(dataDir);
        string lockPath = Path.Combine(dataDir, "deploy.lock");
        Stopwatch sw = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                using (var fs = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] payload = Encoding.UTF8.GetBytes($"{Environment.ProcessId}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}\n");
                    fs.Write(payload, 0, payload.Length);
                }
                return new DeployLockGuard(lockPath);
            }
            catch (IOException)
            {
                try
                {
                    if (File.Exists(lockPath) &&
                        (DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath)).TotalSeconds > 120.0)
                    {
                        File.Delete(lockPath);
                        continue;
                    }
                }
                catch
                {
                    // Retry until deadline
                }

                if (sw.Elapsed >= timeout)
                {
                    throw new TimeoutException("等待部署文件锁 (data/deploy.lock) 超时。");
                }
                Thread.Sleep(100);
            }
        }
    }

    private sealed class DeployLockGuard : IDisposable
    {
        private readonly string _lockPath;
        public DeployLockGuard(string lockPath) => _lockPath = lockPath;

        public void Dispose()
        {
            try
            {
                if (File.Exists(_lockPath))
                {
                    File.Delete(_lockPath);
                }
            }
            catch
            {
                // Best effort lock removal
            }
        }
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

    private static JsonObject ToJsonStringMap(Dictionary<string, string> map)
    {
        var obj = new JsonObject();
        foreach (var kv in map)
        {
            obj[kv.Key] = kv.Value;
        }
        return obj;
    }
}
