using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FanChenModManager.Shared;

/// <summary>
/// Pure .NET 6 cross-project path context shared by InGame, Preloader Patcher, and RestartHelper.
/// Zero Unity or BepInEx assembly dependency.
/// </summary>
public sealed class StandalonePaths
{
    public string SteamAppId { get; set; } = "4209920";
    public string? SteamRoot { get; set; }
    public string? GameDir { get; set; }
    public string? WorkshopDir { get; set; }
    public string? AppDataDir { get; set; }
    public string? ManagerRoot { get; set; }
    public string? ManagerDataDir { get; set; }
    public string? PythonExe { get; set; }
    public string? AppPy { get; set; }
    public string? CatalogPath { get; set; }
    public string? StatePath { get; set; }
    public string? PendingOpsPath { get; set; }
    public string? RestartHelperDir { get; set; }
    public string? BridgeFilePath { get; set; }
    public string WebPanelUrl { get; set; } = "http://127.0.0.1:18760";
    public string AiGatewayUrl { get; set; } = "http://127.0.0.1:18765/v1";

    public string EffectiveManagerDataDir
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ManagerDataDir))
            {
                return ManagerDataDir!;
            }
            if (!string.IsNullOrWhiteSpace(ManagerRoot))
            {
                return Path.Combine(ManagerRoot!, "data");
            }
            if (!string.IsNullOrWhiteSpace(GameDir))
            {
                return Path.Combine(GameDir!, "BepInEx", "cache", "FanChenModManagerData");
            }
            return Path.Combine(DefaultAppDataDir(), "FanChenModManagerData");
        }
    }

    public string EffectiveStatePath =>
        !string.IsNullOrWhiteSpace(StatePath)
            ? StatePath!
            : Path.Combine(EffectiveManagerDataDir, "manager_state.json");

    public string EffectiveManifestPath =>
        Path.Combine(EffectiveManagerDataDir, "deploy_manifest.json");

    public string EffectiveCatalogPath =>
        !string.IsNullOrWhiteSpace(CatalogPath)
            ? CatalogPath!
            : Path.Combine(EffectiveManagerDataDir, "ingame_catalog.json");

    public string EffectivePendingOpsPath =>
        !string.IsNullOrWhiteSpace(PendingOpsPath)
            ? PendingOpsPath!
            : Path.Combine(EffectiveManagerDataDir, "pending_ops.json");

    public string? BepInExConfigDir =>
        !string.IsNullOrWhiteSpace(GameDir)
            ? Path.Combine(GameDir!, "BepInEx", "config")
            : (!string.IsNullOrWhiteSpace(BridgeFilePath) ? Path.GetDirectoryName(Path.GetFullPath(BridgeFilePath!)) : null);

    public static string DefaultAppDataDir()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            userProfile = Environment.GetEnvironmentVariable("USERPROFILE") ?? ".";
        }
        return Path.Combine(userProfile, "AppData", "LocalLow", "Nuverse", "WorldApart");
    }

    public static StandalonePaths FromBridgeFile(string bridgeJsonPath)
    {
        var paths = new StandalonePaths
        {
            BridgeFilePath = string.IsNullOrWhiteSpace(bridgeJsonPath) ? null : Path.GetFullPath(bridgeJsonPath),
        };

        if (!string.IsNullOrWhiteSpace(bridgeJsonPath) && File.Exists(bridgeJsonPath))
        {
            try
            {
                string raw = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(bridgeJsonPath));
                if (JsonNode.Parse(raw) is JsonObject obj)
                {
                    paths.SteamAppId = StandaloneJsonHelper.GetString(obj, "steam_app_id") ?? "4209920";
                    paths.SteamRoot = EmptyToNull(StandaloneJsonHelper.GetString(obj, "steam_root"));
                    paths.GameDir = EmptyToNull(StandaloneJsonHelper.GetString(obj, "game_dir"));
                    paths.WorkshopDir = EmptyToNull(StandaloneJsonHelper.GetString(obj, "workshop_dir"));
                    paths.AppDataDir = EmptyToNull(StandaloneJsonHelper.GetString(obj, "appdata_dir"));
                    paths.ManagerRoot = EmptyToNull(StandaloneJsonHelper.GetString(obj, "manager_root"));
                    paths.ManagerDataDir = EmptyToNull(StandaloneJsonHelper.GetString(obj, "manager_data_dir"));
                    paths.PythonExe = EmptyToNull(StandaloneJsonHelper.GetString(obj, "python_exe"));
                    paths.AppPy = EmptyToNull(StandaloneJsonHelper.GetString(obj, "app_py"));
                    paths.CatalogPath = EmptyToNull(StandaloneJsonHelper.GetString(obj, "catalog_path"));
                    paths.StatePath = EmptyToNull(StandaloneJsonHelper.GetString(obj, "state_path"));
                    paths.PendingOpsPath = EmptyToNull(StandaloneJsonHelper.GetString(obj, "pending_ops_path"));
                    paths.RestartHelperDir = EmptyToNull(StandaloneJsonHelper.GetString(obj, "restart_helper_dir"));
                    paths.WebPanelUrl = StandaloneJsonHelper.GetString(obj, "web_panel_url") ?? paths.WebPanelUrl;
                    paths.AiGatewayUrl = StandaloneJsonHelper.GetString(obj, "ai_gateway_url") ?? paths.AiGatewayUrl;
                }
            }
            catch
            {
                // Keep discovered fallbacks below
            }
        }

        paths.FillFallbacks();
        return paths;
    }

    public static StandalonePaths FromGameRoot(
        string? gameRootPath,
        string? appDataDir = null,
        string? workshopDir = null,
        string? managerRoot = null,
        string? managerDataDir = null)
    {
        if (!string.IsNullOrWhiteSpace(gameRootPath))
        {
            string candidateBridge = Path.Combine(gameRootPath!, "BepInEx", "config", "FanChenModManager.bridge.json");
            if (File.Exists(candidateBridge))
            {
                StandalonePaths loaded = FromBridgeFile(candidateBridge);
                if (!string.IsNullOrWhiteSpace(appDataDir))
                {
                    loaded.AppDataDir = appDataDir;
                }
                if (!string.IsNullOrWhiteSpace(workshopDir))
                {
                    loaded.WorkshopDir = workshopDir;
                }
                if (!string.IsNullOrWhiteSpace(managerRoot))
                {
                    loaded.ManagerRoot = managerRoot;
                }
                if (!string.IsNullOrWhiteSpace(managerDataDir))
                {
                    loaded.ManagerDataDir = managerDataDir;
                }
                loaded.FillFallbacks();
                return loaded;
            }
        }

        var paths = new StandalonePaths
        {
            GameDir = EmptyToNull(gameRootPath),
            AppDataDir = EmptyToNull(appDataDir),
            WorkshopDir = EmptyToNull(workshopDir),
            ManagerRoot = EmptyToNull(managerRoot),
            ManagerDataDir = EmptyToNull(managerDataDir),
        };
        if (!string.IsNullOrWhiteSpace(paths.GameDir))
        {
            paths.BridgeFilePath = Path.Combine(paths.GameDir!, "BepInEx", "config", "FanChenModManager.bridge.json");
        }
        paths.FillFallbacks();
        return paths;
    }

    public void FillFallbacks()
    {
        if (string.IsNullOrWhiteSpace(GameDir) && !string.IsNullOrWhiteSpace(BridgeFilePath))
        {
            try
            {
                DirectoryInfo? cfgDir = Directory.GetParent(Path.GetFullPath(BridgeFilePath!));
                DirectoryInfo? bepDir = cfgDir?.Parent;
                DirectoryInfo? rootDir = bepDir?.Parent;
                if (bepDir != null &&
                    bepDir.Name.Equals("BepInEx", StringComparison.OrdinalIgnoreCase) &&
                    rootDir != null)
                {
                    GameDir = rootDir.FullName;
                }
            }
            catch
            {
                // Ignore parent traversal error
            }
        }

        if (string.IsNullOrWhiteSpace(WorkshopDir) && !string.IsNullOrWhiteSpace(GameDir))
        {
            try
            {
                DirectoryInfo? commonDir = Directory.GetParent(GameDir!.TrimEnd('\\', '/'));
                DirectoryInfo? steamappsDir = commonDir?.Parent;
                if (steamappsDir != null && steamappsDir.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                {
                    SteamRoot ??= steamappsDir.Parent?.FullName;
                    string ws = Path.Combine(steamappsDir.FullName, "workshop", "content", SteamAppId);
                    if (Directory.Exists(ws))
                    {
                        WorkshopDir = ws;
                    }
                }
            }
            catch
            {
                // Ignore directory probe failure
            }
        }

        if (string.IsNullOrWhiteSpace(ManagerRoot) && !string.IsNullOrWhiteSpace(ManagerDataDir))
        {
            try
            {
                DirectoryInfo? parent = Directory.GetParent(ManagerDataDir!.TrimEnd('\\', '/'));
                if (parent != null && File.Exists(Path.Combine(parent.FullName, "rules", "rules.json")))
                {
                    ManagerRoot = parent.FullName;
                }
            }
            catch
            {
                // Ignore parent probe failure
            }
        }

        if (string.IsNullOrWhiteSpace(ManagerDataDir) && !string.IsNullOrWhiteSpace(ManagerRoot))
        {
            ManagerDataDir = Path.Combine(ManagerRoot!, "data");
        }

        if (string.IsNullOrWhiteSpace(AppDataDir))
        {
            AppDataDir = DefaultAppDataDir();
        }

        if (string.IsNullOrWhiteSpace(RestartHelperDir) && !string.IsNullOrWhiteSpace(GameDir))
        {
            RestartHelperDir = Path.Combine(GameDir!, "BepInEx", "cache", "FanChenRestartHelper");
        }
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
}

public sealed class StandaloneNpcSlotItem
{
    public string TargetKey { get; set; } = "";
    public string SpaceId { get; set; } = "";
    public string NpcId { get; set; } = "";
    public string BaseNpcId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string RawLabel { get; set; } = "";
    public bool HasPortrait { get; set; }
    public string? PortraitUrl { get; set; }
    public string? PortraitFile { get; set; }
    public bool HasCustomPersona { get; set; }
    public bool HasVoice { get; set; }
    public bool HasVideo { get; set; }
    public bool IsWinner { get; set; } = true;

    public JsonObject ToJsonObject()
    {
        return new JsonObject
        {
            ["target_key"] = TargetKey,
            ["space_id"] = SpaceId,
            ["npc_id"] = NpcId,
            ["base_npc_id"] = BaseNpcId,
            ["display_name"] = DisplayName,
            ["subtitle"] = Subtitle,
            ["raw_label"] = RawLabel,
            ["has_portrait"] = HasPortrait,
            ["portrait_url"] = PortraitUrl,
            ["portrait_file"] = PortraitFile,
            ["has_custom_persona"] = HasCustomPersona,
            ["has_voice"] = HasVoice,
            ["has_video"] = HasVideo,
            ["is_winner"] = IsWinner,
        };
    }
}

public sealed class StandaloneCompanionAction
{
    public string Kind { get; set; } = "";
    public string Action { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Url { get; set; }
    public int? Port { get; set; }
    public string? Target { get; set; }
    public string? WorkshopId { get; set; }
    public bool? Deployed { get; set; }

    public JsonObject ToJsonObject()
    {
        var obj = new JsonObject
        {
            ["kind"] = Kind,
            ["action"] = string.IsNullOrEmpty(Action) ? Kind : Action,
            ["label"] = Label,
        };
        if (!string.IsNullOrEmpty(Url))
        {
            obj["url"] = Url;
        }
        if (Port.HasValue)
        {
            obj["port"] = Port.Value;
        }
        if (!string.IsNullOrEmpty(Target))
        {
            obj["target"] = Target;
        }
        if (!string.IsNullOrEmpty(WorkshopId))
        {
            obj["workshop_id"] = WorkshopId;
        }
        if (Deployed.HasValue)
        {
            obj["deployed"] = Deployed.Value;
        }
        return obj;
    }
}

public enum DllPeClassification
{
    NonBepInExRuntime = 0,
    BepInExIl2Cpp = 1,
    MelonLoader = 2,
    SyntheticStub = 3,
}

public sealed class StandaloneModRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Source { get; set; } = "workshop";
    public string? WorkshopId { get; set; }
    public string ModType { get; set; } = "unknown";
    public string CategoryLabel { get; set; } = "功能扩展";
    public string Version { get; set; } = "";
    public string Author { get; set; } = "";
    public int Priority { get; set; }
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public string SourcePath { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Deployed { get; set; }
    public bool Dirty { get; set; }
    public bool RequiresFullDeploy { get; set; }
    public string? Component { get; set; }
    public string? RuleId { get; set; }
    public string? BepInExGuid { get; set; }
    public string Summary { get; set; } = "";
    public string? CoverUrl { get; set; }
    public string? CoverFile { get; set; }
    public bool HasReadme { get; set; }
    public bool HasBundledBepInEx { get; set; }
    public string? ZipPath { get; set; }
    public string? ZipRootPrefix { get; set; }
    public string? MirrorRoot { get; set; }
    public bool IsDisabledOnDisk { get; set; }
    public bool IsUgcDisabledOnDisk { get; set; }
    public string NativeModId { get; set; } = "";
    public List<string> UgcSubtypes { get; set; } = new();
    public bool AffectsSave { get; set; }
    public string? ArchivePasswordHint { get; set; }

    public List<string> UgcTargets { get; set; } = new();
    public List<string> PluginDirs { get; set; } = new();
    public List<string> Contracts { get; set; } = new();
    public List<string> DllFiles { get; set; } = new();
    public List<string> CfgFiles { get; set; } = new();
    public List<int> Ports { get; set; } = new();
    public List<string> Hotkeys { get; set; } = new();
    public List<StandaloneNpcSlotItem> NpcItems { get; set; } = new();
    public List<StandaloneCompanionAction> CompanionActions { get; set; } = new();

    public bool IsNativeUgc => ModType.Equals("native_ugc", StringComparison.OrdinalIgnoreCase);
    public bool IsCodeMod =>
        ModType.Equals("bepinex_mirror", StringComparison.OrdinalIgnoreCase) ||
        ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) ||
        ModType.Equals("bepinex_direct", StringComparison.OrdinalIgnoreCase) ||
        ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase);
    public bool Deployable => IsCodeMod || IsNativeUgc;

    public JsonObject ToCatalogJsonObject()
    {
        var webConsoles = new JsonArray();
        foreach (StandaloneCompanionAction act in CompanionActions)
        {
            if (act.Kind.Equals("open_url", StringComparison.OrdinalIgnoreCase))
            {
                webConsoles.Add(act.ToJsonObject());
            }
        }

        var npcArr = new JsonArray();
        foreach (StandaloneNpcSlotItem npc in NpcItems)
        {
            npcArr.Add(npc.ToJsonObject());
        }

        var compArr = new JsonArray();
        foreach (StandaloneCompanionAction act in CompanionActions)
        {
            compArr.Add(act.ToJsonObject());
        }

        return new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["source"] = Source,
            ["workshop_id"] = WorkshopId,
            ["mod_type"] = ModType,
            ["category_label"] = CategoryLabel,
            ["version"] = Version,
            ["author"] = Author,
            ["priority"] = Priority,
            ["size_bytes"] = SizeBytes,
            ["file_count"] = FileCount,
            ["source_path"] = SourcePath,
            ["enabled"] = Enabled,
            ["deployed"] = Deployed,
            ["dirty"] = Dirty,
            ["requires_full_deploy"] = RequiresFullDeploy,
            ["component"] = Component,
            ["rule_id"] = RuleId,
            ["bepinex_guid"] = BepInExGuid,
            ["summary"] = Summary,
            ["cover_url"] = CoverUrl,
            ["cover_file"] = CoverFile,
            ["has_readme"] = HasReadme,
            ["has_bundled_bepinex"] = HasBundledBepInEx,
            ["zip_path"] = ZipPath,
            ["zip_root_prefix"] = ZipRootPrefix,
            ["mirror_root"] = MirrorRoot,
            ["is_disabled_on_disk"] = IsDisabledOnDisk,
            ["is_ugc_disabled_on_disk"] = IsUgcDisabledOnDisk,
            ["native_mod_id"] = NativeModId,
            ["ugc_subtypes"] = StandaloneJsonHelper.ToJsonArray(UgcSubtypes),
            ["affects_save"] = AffectsSave,
            ["deployable"] = Deployable,
            ["archive_password_hint"] = ArchivePasswordHint,
            ["ugc_targets"] = StandaloneJsonHelper.ToJsonArray(UgcTargets),
            ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(PluginDirs),
            ["contracts"] = StandaloneJsonHelper.ToJsonArray(Contracts),
            ["dll_files"] = StandaloneJsonHelper.ToJsonArray(DllFiles),
            ["cfg_files"] = StandaloneJsonHelper.ToJsonArray(CfgFiles),
            ["ports"] = StandaloneJsonHelper.ToJsonIntArray(Ports),
            ["hotkeys"] = StandaloneJsonHelper.ToJsonArray(Hotkeys),
            ["npc_items"] = npcArr,
            ["companion_actions"] = compArr,
            ["web_consoles"] = webConsoles,
        };
    }
}

public sealed class StandaloneUgcCandidate
{
    public string ModId { get; set; } = "";
    public string ModName { get; set; } = "";
    public int Priority { get; set; }
    public string Subtitle { get; set; } = "";
    public string? PortraitUrl { get; set; }
    public string? PortraitFile { get; set; }
    public bool IsWinner { get; set; }
    public bool HasCustomPersona { get; set; }
    public bool HasVoice { get; set; }

    public JsonObject ToJsonObject() => new()
    {
        ["mod_id"] = ModId,
        ["mod_name"] = ModName,
        ["priority"] = Priority,
        ["subtitle"] = Subtitle,
        ["portrait_url"] = PortraitUrl,
        ["portrait_file"] = PortraitFile,
        ["is_winner"] = IsWinner,
        ["has_custom_persona"] = HasCustomPersona,
        ["has_voice"] = HasVoice,
    };
}

public sealed class StandaloneUgcOverlap
{
    public string TargetKey { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string SpaceId { get; set; } = "";
    public string NpcId { get; set; } = "";
    public string BaseNpcId { get; set; } = "";
    public string EffectiveWinnerModId { get; set; } = "";
    public string EffectiveWinnerModName { get; set; } = "";
    public string ResolutionMode { get; set; } = "priority_order";
    public List<StandaloneUgcCandidate> Candidates { get; set; } = new();

    public JsonObject ToJsonObject()
    {
        var cands = new JsonArray();
        foreach (StandaloneUgcCandidate c in Candidates)
        {
            cands.Add(c.ToJsonObject());
        }
        return new JsonObject
        {
            ["target_key"] = TargetKey,
            ["display_name"] = DisplayName,
            ["subtitle"] = Subtitle,
            ["space_id"] = SpaceId,
            ["npc_id"] = NpcId,
            ["base_npc_id"] = BaseNpcId,
            ["effective_winner_mod_id"] = EffectiveWinnerModId,
            ["effective_winner_mod_name"] = EffectiveWinnerModName,
            ["resolution_mode"] = ResolutionMode,
            ["candidates"] = cands,
        };
    }
}

public sealed class StandaloneUgcOverlapsResult
{
    public List<string> PriorityOrder { get; set; } = new();
    public Dictionary<string, string> PerNpcOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> EffectiveWinners { get; set; } = new(StringComparer.Ordinal);
    public List<StandaloneUgcOverlap> Overlaps { get; set; } = new();

    public JsonObject ToCatalogJsonObject()
    {
        var perNpc = new JsonObject();
        foreach (var kv in PerNpcOverrides)
        {
            perNpc[kv.Key] = kv.Value;
        }
        var ovArr = new JsonArray();
        foreach (StandaloneUgcOverlap ov in Overlaps)
        {
            ovArr.Add(ov.ToJsonObject());
        }
        return new JsonObject
        {
            ["priority_order"] = StandaloneJsonHelper.ToJsonArray(PriorityOrder),
            ["per_npc_overrides"] = perNpc,
            ["overlaps"] = ovArr,
        };
    }
}

public sealed class StandaloneAutoFix
{
    public string FixId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "一键修复";
    public string File { get; set; } = "";
    public string Section { get; set; } = "";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string CfgFile { get; set; } = "";
    public string CfgSection { get; set; } = "";
    public string CfgKey { get; set; } = "";
    public string Hotkey { get; set; } = "";
    public string ModId { get; set; } = "";
    public string KeepModId { get; set; } = "";
    public List<string> DisableModIds { get; set; } = new();
    public string Filename { get; set; } = "";
    public string TargetSubdir { get; set; } = "";
    public string TrimmedUrl { get; set; } = "";
    public string TargetKey { get; set; } = "";
    public Dictionary<string, string> Params { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public JsonObject ToJsonObject()
    {
        var p = new JsonObject();
        foreach (var kv in Params)
        {
            if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
            {
                p[kv.Key] = kv.Value;
            }
        }

        string effFile = !string.IsNullOrEmpty(File) ? File : CfgFile;
        string effSection = !string.IsNullOrEmpty(Section) ? Section : CfgSection;
        string effKey = !string.IsNullOrEmpty(Key) ? Key : CfgKey;

        if (!string.IsNullOrEmpty(effFile)) p["file"] = effFile;
        if (!string.IsNullOrEmpty(CfgFile)) p["cfg_file"] = CfgFile;
        if (!string.IsNullOrEmpty(effSection)) p["section"] = effSection;
        if (!string.IsNullOrEmpty(CfgSection)) p["cfg_section"] = CfgSection;
        if (!string.IsNullOrEmpty(effKey)) p["key"] = effKey;
        if (!string.IsNullOrEmpty(CfgKey)) p["cfg_key"] = CfgKey;
        if (!string.IsNullOrEmpty(Value)) p["value"] = Value;
        if (!string.IsNullOrEmpty(Hotkey)) p["hotkey"] = Hotkey;
        if (!string.IsNullOrEmpty(ModId)) p["mod_id"] = ModId;
        if (!string.IsNullOrEmpty(KeepModId)) p["keep_mod_id"] = KeepModId;
        if (DisableModIds.Count > 0) p["disable_mod_ids"] = StandaloneJsonHelper.ToJsonArray(DisableModIds);
        if (!string.IsNullOrEmpty(Filename)) p["filename"] = Filename;
        if (!string.IsNullOrEmpty(TargetSubdir)) p["target_subdir"] = TargetSubdir;
        if (!string.IsNullOrEmpty(TrimmedUrl)) p["trimmed_url"] = TrimmedUrl;
        if (!string.IsNullOrEmpty(TargetKey)) p["target_key"] = TargetKey;

        return new JsonObject
        {
            ["fix_id"] = FixId,
            ["kind"] = Kind,
            ["label"] = Label,
            ["params"] = p,
        };
    }
}

public sealed class StandaloneConflictRecord
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "rule_conflict";
    public string Severity { get; set; } = "warning";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Remediation { get; set; } = "";
    public List<string> AffectedMods { get; set; } = new();
    public StandaloneAutoFix? AutoFix { get; set; }
    public List<StandaloneAutoFix> AutoFixes { get; set; } = new();

    public bool IsBenignOverlap =>
        Category.Equals("ugc_overlap", StringComparison.OrdinalIgnoreCase) ||
        Id.StartsWith("ugc_overlap:", StringComparison.OrdinalIgnoreCase);

    public JsonObject ToJsonObject()
    {
        var fixesArr = new JsonArray();
        foreach (StandaloneAutoFix f in AutoFixes)
        {
            fixesArr.Add(f.ToJsonObject());
        }
        return new JsonObject
        {
            ["id"] = Id,
            ["category"] = Category,
            ["severity"] = Severity,
            ["title"] = Title,
            ["description"] = Description,
            ["remediation"] = Remediation,
            ["affected_mods"] = StandaloneJsonHelper.ToJsonArray(AffectedMods),
            ["auto_fix"] = AutoFix?.ToJsonObject(),
            ["auto_fixes"] = fixesArr,
            ["auto_fix_options"] = JsonNode.Parse(fixesArr.ToJsonString()),
        };
    }
}

public sealed class StandaloneReadmeResult
{
    public bool Ok { get; set; }
    public string ModId { get; set; } = "";
    public string Filename { get; set; } = "";
    public string Content { get; set; } = "";
}

public sealed class StandaloneProfileRecord
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Builtin { get; set; }
    public List<string> EnabledIds { get; set; } = new();
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    public JsonObject ToJsonObject() => new()
    {
        ["name"] = Name,
        ["enabled_ids"] = StandaloneJsonHelper.ToJsonArray(EnabledIds),
        ["description"] = Description,
        ["builtin"] = Builtin,
        ["created_at"] = CreatedAt,
        ["updated_at"] = UpdatedAt,
    };
}

public sealed class StandaloneFullScanSnapshot
{
    public string ActiveProfile { get; set; } = "默认方案";
    public bool InGameUiEnabled { get; set; } = true;
    public List<StandaloneProfileRecord> Profiles { get; set; } = new();
    public List<StandaloneModRecord> Mods { get; set; } = new();
    public StandaloneUgcOverlapsResult UgcOverlaps { get; set; } = new();
    public List<StandaloneConflictRecord> Conflicts { get; set; } = new();
    public bool IsDirty { get; set; }
    public int PendingCount { get; set; }
    public List<string> DirtyReasons { get; set; } = new();
}

public sealed class StandaloneDeployResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int AppliedPendingCount { get; set; }
    public bool BepInExInstalled { get; set; }
    public List<string> DeployedMods { get; set; } = new();
    public List<string> DisabledMods { get; set; } = new();
    public List<string> PreservedConfigs { get; set; } = new();
    public List<string> ProtectedContracts { get; set; } = new();
    public int StrippedBepInExFiles { get; set; }
    public int UgcOverrideSlots { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}

public sealed class StandaloneBackupInfo
{
    public string Id { get; set; } = "";
    public string Filename { get; set; } = "";
    public string ZipPath { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Note { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public bool AutoCreated { get; set; }
    public int FileCount { get; set; }
    public bool HasSaves { get; set; }
}

public sealed class StandaloneBackupResult
{
    public bool Ok { get; set; }
    public bool GameRunning { get; set; }
    public string Message { get; set; } = "";
    public StandaloneBackupInfo? Backup { get; set; }
    public string? SafetyBackupId { get; set; }
    public int RestoredFiles { get; set; }
}

public sealed class StandaloneAiModelOption
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Tag { get; init; } = "";
    public string Pricing { get; init; } = "";
    public string RecommendedReasoningEffort { get; init; } = "minimal";
    public string Description { get; init; } = "";
}

public sealed class StandaloneAiProviderPreset
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string DefaultBaseUrl { get; init; } = "";
    public bool SupportsReasoningEffort { get; init; }
    public bool UsesCustomEndpointHint { get; init; }
    public string Hint { get; init; } = "";
    public IReadOnlyList<StandaloneAiModelOption> Models { get; init; } = Array.Empty<StandaloneAiModelOption>();
}

public sealed class StandaloneAiTestResult
{
    public bool Ok { get; set; }
    public int HttpStatus { get; set; }
    public int ElapsedMs { get; set; }
    public string ProviderId { get; set; } = "openai_compat";
    public string EndpointUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string Message { get; set; } = "";
    public string ReplyPreview { get; set; } = "";
}

public sealed class StandaloneAiModelsFetchResult
{
    public bool Ok { get; set; }
    public int HttpStatus { get; set; }
    public int ElapsedMs { get; set; }
    public string EndpointUrl { get; set; } = "";
    public string Message { get; set; } = "";
    public List<string> Models { get; set; } = new();
}

public sealed class StandalonePreloaderSyncResult
{
    public bool Checked { get; set; }
    public int UpdatedCodeModsCount { get; set; }
    public int BackfilledFingerprintsCount { get; set; }
    public bool RefreshedUgcOverrides { get; set; }
    public List<string> UpdatedModIds { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class InteropRebuiltNotice
{
    public string PreviousFingerprint { get; set; } = "";
    public string CurrentFingerprint { get; set; } = "";
    public string DetectedAtUtc { get; set; } = "";
    public long AssemblyHashAgeSeconds { get; set; }
    public string Message { get; set; } = "检测到《不问凡尘》本体已更新，运行底座缓存已自动重建完成，后续启动将恢复秒开。";

    public JsonObject ToJsonObject() => new()
    {
        ["previous_fingerprint"] = PreviousFingerprint,
        ["current_fingerprint"] = CurrentFingerprint,
        ["detected_at_utc"] = DetectedAtUtc,
        ["assembly_hash_age_seconds"] = AssemblyHashAgeSeconds,
        ["message"] = Message,
    };
}

public sealed class WorkshopPreflightRemoteInfo
{
    public ulong PublishedFileId { get; set; }
    public bool Available { get; set; }
    public int ResultCode { get; set; }
    public string Title { get; set; } = "";
    public long TimeUpdated { get; set; }
    public string PreviewUrl { get; set; } = "";
}

public sealed class StandaloneReasoningEffortOption
{
    public string Value { get; init; } = "";
    public string Label { get; init; } = "";
    public string Description { get; init; } = "";
}

public sealed class StandaloneAiSettingsSnapshot
{
    public bool SettingsExists { get; set; }
    public bool CustomExists { get; set; }
    public string SettingsPath { get; set; } = "";
    public string CustomPath { get; set; } = "";
    public int Mode { get; set; } = 1;
    public string Url { get; set; } = "";
    public string UrlTrimmed { get; set; } = "";
    public bool UrlHasWhitespace { get; set; }
    public string Model { get; set; } = "";
    public int ContextSize { get; set; } = 65536;
    public bool HasApiKey { get; set; }
    public string ApiKeyMasked { get; set; } = "";
    public int? MaxTokens { get; set; }
    public bool? StructuredOutput { get; set; }
    public string ReasoningEffort { get; set; } = "";
    public int ResponseTimeoutSeconds { get; set; } = 60;
    public string ProviderId { get; set; } = "openai_compat";
    public string ProviderDisplayName { get; set; } = "OpenAI 兼容 / 自定义";
    public bool IsLocalGateway { get; set; }
    public bool SupportsReasoningEffort { get; set; }
    public bool HasDedicatedKeyForProvider { get; set; }
    public bool DisableThinking { get; set; }
    public string? Error { get; set; }
}

public sealed class NativeRegistryPrefsPayload
{
    public List<string> EnabledEntriesV2 { get; } = new();
    public List<string> ModOrderV1 { get; } = new();
    public List<string> DisabledPackagesV1 { get; } = new();

    public string EnabledEntriesText => string.Join("\n", EnabledEntriesV2);
    public string ModOrderText => string.Join("\n", ModOrderV1);
    public string DisabledPackagesText => string.Join("\n", DisabledPackagesV1);
}

/// <summary>
/// Encoding, BOM-preserving JSON writer, and text decoding helpers shared across Standalone services.
/// </summary>
public static class StandaloneJsonHelper
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static int _codePagesRegistered;
    private static Encoding? _gb18030Encoding;

    public static void EnsureCodePagesRegistered()
    {
        if (Interlocked.CompareExchange(ref _codePagesRegistered, 1, 0) == 0)
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
            catch
            {
                // Fallback via reflection if needed
                try
                {
                    Type? providerType = Type.GetType("System.Text.CodePagesEncodingProvider, System.Text.Encoding.CodePages", throwOnError: false);
                    object? inst = providerType?.GetProperty("Instance")?.GetValue(null);
                    if (inst is EncodingProvider ep)
                    {
                        Encoding.RegisterProvider(ep);
                    }
                }
                catch
                {
                    // Safe UTF-8 fallback remains active
                }
            }
        }
    }

    public static Encoding GetGb18030OrFallback()
    {
        EnsureCodePagesRegistered();
        if (_gb18030Encoding != null)
        {
            return _gb18030Encoding;
        }
        foreach (string name in new[] { "GB18030", "GBK", "gb2312" })
        {
            try
            {
                _gb18030Encoding = Encoding.GetEncoding(name);
                return _gb18030Encoding;
            }
            catch
            {
                // Try next codepage alias
            }
        }
        try
        {
            _gb18030Encoding = Encoding.GetEncoding(936);
            return _gb18030Encoding;
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    public static string DecodeTextBytes(byte[] raw)
    {
        if (raw == null || raw.Length == 0)
        {
            return "";
        }

        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            try
            {
                return Utf8Strict.GetString(raw, 3, raw.Length - 3);
            }
            catch
            {
                return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            }
        }

        try
        {
            return Utf8Strict.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            Encoding gb = GetGb18030OrFallback();
            try
            {
                return gb.GetString(raw);
            }
            catch
            {
                return Encoding.UTF8.GetString(raw);
            }
        }
    }

    /// <summary>
    /// Normalizes a ZipArchiveEntry.FullName opened with entryNameEncoding = GetGb18030OrFallback().
    /// Handles (1) UTF-8 0x0800 entries, (2) raw GB18030/GBK 0x0000 Windows entries, and
    /// (3) CP437-wrapped GBK entry names produced by Python zipfile synthetic tests.
    /// </summary>
    public static string NormalizeZipEntryName(string entryFullName)
    {
        if (string.IsNullOrEmpty(entryFullName))
        {
            return "";
        }

        bool hasNonAscii = false;
        bool hasCjk = false;
        for (int i = 0; i < entryFullName.Length; i++)
        {
            char ch = entryFullName[i];
            if (ch >= 0x80)
            {
                hasNonAscii = true;
                if ((ch >= '\u4e00' && ch <= '\u9fff') || (ch >= '\u3000' && ch <= '\u303f') || (ch >= '\uff00' && ch <= '\uffef'))
                {
                    hasCjk = true;
                }
            }
        }

        if (hasNonAscii && !hasCjk)
        {
            try
            {
                EnsureCodePagesRegistered();
                Encoding cp437Strict = Encoding.GetEncoding(
                    437,
                    EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback);
                byte[] rawGbk = cp437Strict.GetBytes(entryFullName);
                string recovered = GetGb18030OrFallback().GetString(rawGbk);
                if (!string.IsNullOrEmpty(recovered))
                {
                    return recovered.Replace('\\', '/');
                }
            }
            catch
            {
                // Not CP437-wrapped; keep original decoded string
            }
        }

        return entryFullName.Replace('\\', '/');
    }

    public static JsonObject? TryParseJsonObjectFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }
        try
        {
            string text = DecodeTextBytes(File.ReadAllBytes(path));
            return JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public static bool HasUtf8Bom(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> head = stackalloc byte[3];
            int read = fs.Read(head);
            return read == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
        }
        catch
        {
            return false;
        }
    }

    public static void AtomicWriteJson(string path, JsonNode node, bool preserveExistingBom = false)
    {
        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool emitBom = preserveExistingBom && HasUtf8Bom(fullPath);
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        string serialized = node.ToJsonString(opts).Replace("\r\n", "\n") + "\n";
        Encoding enc = emitBom ? Utf8WithBom : Utf8NoBom;
        string tmp = Path.Combine(dir ?? ".", $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, serialized, enc);
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
                // Ignore cleanup failure
            }
            throw;
        }
    }

    public static string NowIsoUtc() =>
        DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00");

    public static string? GetString(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? n) || n == null)
        {
            return null;
        }
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out string? s))
            {
                return s;
            }
            if (v.TryGetValue<bool>(out bool b))
            {
                return b ? "true" : "false";
            }
        }
        return n.ToString();
    }

    public static bool GetBool(JsonObject? obj, string key, bool fallback)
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

    public static int GetInt(JsonObject? obj, string key, int fallback)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? n) || n == null)
        {
            return fallback;
        }
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out int iv))
            {
                return iv;
            }
            if (v.TryGetValue<long>(out long lv))
            {
                return (int)lv;
            }
            if (v.TryGetValue<string>(out string? s) && int.TryParse(s, out int parsed))
            {
                return parsed;
            }
        }
        return fallback;
    }

    public static long GetLong(JsonObject? obj, string key, long fallback)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out JsonNode? n) || n == null)
        {
            return fallback;
        }
        if (n is JsonValue v)
        {
            if (v.TryGetValue<long>(out long lv))
            {
                return lv;
            }
            if (v.TryGetValue<int>(out int iv))
            {
                return iv;
            }
            if (v.TryGetValue<double>(out double dv))
            {
                return (long)dv;
            }
            if (v.TryGetValue<string>(out string? s) && long.TryParse(s, out long parsed))
            {
                return parsed;
            }
        }
        return fallback;
    }

    public static List<string> ReadStringList(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                string? s = item is JsonValue v && v.TryGetValue<string>(out string? sv) ? sv : item?.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s!.Trim());
                }
            }
        }
        return list;
    }

    public static List<int> ReadIntList(JsonNode? node)
    {
        var list = new List<int>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonValue v)
                {
                    if (v.TryGetValue<int>(out int iv))
                    {
                        list.Add(iv);
                    }
                    else if (v.TryGetValue<string>(out string? sv) && int.TryParse(sv, out int parsed))
                    {
                        list.Add(parsed);
                    }
                }
            }
        }
        return list;
    }

    public static JsonArray ToJsonArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (string item in items)
        {
            arr.Add(item);
        }
        return arr;
    }

    public static JsonArray ToJsonIntArray(IEnumerable<int> items)
    {
        var arr = new JsonArray();
        foreach (int item in items)
        {
            arr.Add(item);
        }
        return arr;
    }
}
