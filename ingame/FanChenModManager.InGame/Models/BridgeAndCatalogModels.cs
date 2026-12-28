namespace FanChenModManager.InGame.Models;

public sealed class BridgeConfig
{
    public string SteamAppId { get; set; } = "4209920";
    public string GameDir { get; set; } = "";
    public string WorkshopDir { get; set; } = "";
    public string AppDataDir { get; set; } = "";
    public string ManagerRoot { get; set; } = "";
    public string ManagerDataDir { get; set; } = "";
    public string PythonExe { get; set; } = "";
    public string AppPy { get; set; } = "";
    public string CatalogPath { get; set; } = "";
    public string StatePath { get; set; } = "";
    public string PendingOpsPath { get; set; } = "";
    public string RestartHelperDir { get; set; } = "";
    public string WebPanelUrl { get; set; } = "http://127.0.0.1:18760";
    public string AiGatewayUrl { get; set; } = "http://127.0.0.1:18765/v1";
    public string BridgeFilePath { get; set; } = "";
}

public sealed class CatalogProfileEntry
{
    public string Name { get; set; } = "";
    public bool Builtin { get; set; }
    public List<string> EnabledIds { get; set; } = new();
}

public sealed class ModNpcPreviewItem
{
    public string SpaceId { get; set; } = "";
    public string NpcId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? PortraitFile { get; set; }
}

public sealed class CatalogModEntry
{
    public string Id { get; set; } = "";
    public string Source { get; set; } = "workshop";
    public string? WorkshopId { get; set; }
    public string? RuleId { get; set; }
    public string? BepInExGuid { get; set; }
    public string NativeModId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ModType { get; set; } = "";
    public string CategoryLabel { get; set; } = "功能扩展";
    public List<string> UgcSubtypes { get; set; } = new();
    public bool AffectsSave { get; set; }
    public string? ArchivePasswordHint { get; set; }
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = "";
    public string Summary { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Deployed { get; set; }
    public bool RequiresFullDeploy { get; set; }
    public string SourcePath { get; set; } = "";
    public string? CoverFile { get; set; }
    public string? CoverUrl { get; set; }
    public List<string> PluginDirs { get; set; } = new();
    public List<string> CfgFiles { get; set; } = new();
    public List<string> WebConsoles { get; set; } = new();
    public List<string> Hotkeys { get; set; } = new();
    public List<ModNpcPreviewItem> NpcItems { get; set; } = new();
    public string? ReadmeText { get; set; }
    public long SizeBytes { get; set; }

    public string FormattedSize => FormatBytes(SizeBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "";
        }
        if (bytes >= 1024L * 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
        }
        if (bytes >= 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        }
        return $"{Math.Max(1.0, bytes / 1024.0):0} KB";
    }

    public bool IsNativeUgc => ModType.Equals("native_ugc", StringComparison.OrdinalIgnoreCase);
    public bool IsCodeMod =>
        ModType.Equals("bepinex_mirror", StringComparison.OrdinalIgnoreCase) ||
        ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) ||
        ModType.Equals("bepinex_direct", StringComparison.OrdinalIgnoreCase) ||
        ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase);

    public bool IsMelonLoaderMod => ModType.Equals("melonloader_mod", StringComparison.OrdinalIgnoreCase);
    public bool IsManualArchive => ModType.Equals("manual_archive", StringComparison.OrdinalIgnoreCase);
    public bool IsMediaResourcePack => ModType.Equals("media_resource_pack", StringComparison.OrdinalIgnoreCase);
    public bool IsExternalTool => ModType.Equals("external_tool", StringComparison.OrdinalIgnoreCase);
    public bool IsNonDeployableSpecial => IsMelonLoaderMod || IsManualArchive || IsMediaResourcePack || IsExternalTool || (!IsCodeMod && !IsNativeUgc);
    public bool IsDeployable => !IsNonDeployableSpecial;

    public bool IsPureLiveToggleableUgc => IsNativeUgc && !AffectsSave;

    public string PreciseTypeBadgeLabel
    {
        get
        {
            if (IsMelonLoaderMod)
            {
                return "MelonLoader 专属";
            }
            if (IsManualArchive)
            {
                return "需手动解压";
            }
            if (IsMediaResourcePack)
            {
                return "素材资源包";
            }
            if (IsExternalTool)
            {
                return "外部工具";
            }
            if (IsCodeMod)
            {
                return "功能扩展";
            }
            if (IsNativeUgc)
            {
                bool hasTable = UgcSubtypes.Any(s => string.Equals(s, "TablePatch", StringComparison.OrdinalIgnoreCase));
                bool hasAvatar = UgcSubtypes.Any(s => string.Equals(s, "NpcAvatar", StringComparison.OrdinalIgnoreCase));
                bool hasCine = UgcSubtypes.Any(s => string.Equals(s, "CineVideo", StringComparison.OrdinalIgnoreCase));
                if (hasTable && !hasAvatar && !hasCine) return "配表修改";
                if (hasCine && !hasAvatar && !hasTable) return "过场影像";
                if (hasAvatar) return "角色外观";
                if (hasTable) return "配表修改";
                if (hasCine) return "过场影像";
                return "角色外观";
            }
            return string.IsNullOrWhiteSpace(CategoryLabel) ? "功能扩展" : CategoryLabel;
        }
    }

    public string? TryExtractArchivePassword()
    {
        if (!string.IsNullOrWhiteSpace(ArchivePasswordHint))
        {
            return ArchivePasswordHint!.Trim();
        }
        string combined = $"{Summary} {Name}";
        if (string.IsNullOrWhiteSpace(combined))
        {
            return null;
        }
        var m = System.Text.RegularExpressions.Regex.Match(
            combined,
            @"密码[:：\s]*([A-Za-z0-9_\u4e00-\u9fff]+)");
        if (m.Success)
        {
            string pwd = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(pwd))
            {
                return pwd;
            }
        }
        return null;
    }

    public ulong TryGetWorkshopUlong()
    {
        if (!string.IsNullOrWhiteSpace(WorkshopId) && ulong.TryParse(WorkshopId.Trim(), out ulong w) && w > 0UL)
        {
            return w;
        }
        if (Id.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(Id.Substring("workshop:".Length).Trim(), out ulong idW) &&
            idW > 0UL)
        {
            return idW;
        }
        return 0UL;
    }
}

public sealed class UgcCandidateEntry
{
    public string ModId { get; set; } = "";
    public string ModName { get; set; } = "";
    public string? PortraitFile { get; set; }
}

public sealed class UgcOverlapEntry
{
    public string TargetKey { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string SpaceId { get; set; } = "";
    public string EffectiveWinnerModId { get; set; } = "";
    public List<UgcCandidateEntry> Candidates { get; set; } = new();
}

public sealed class ConflictAutoFixEntry
{
    public string FixId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "一键修复";
    public string File { get; set; } = "";
    public string Section { get; set; } = "";
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string ModId { get; set; } = "";
}

public sealed class ConflictEntry
{
    public string Id { get; set; } = "";
    public string Severity { get; set; } = "warning";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public ConflictAutoFixEntry? AutoFix { get; set; }
}

public sealed class CatalogSnapshot
{
    public string ActiveProfile { get; set; } = "默认方案";
    public List<CatalogProfileEntry> Profiles { get; set; } = new();
    public List<CatalogModEntry> Mods { get; set; } = new();
    public List<string> PriorityOrder { get; set; } = new();
    public Dictionary<string, string> PerNpcOverrides { get; set; } = new(StringComparer.Ordinal);
    public List<UgcOverlapEntry> Overlaps { get; set; } = new();
    public List<ConflictEntry> Conflicts { get; set; } = new();
}
