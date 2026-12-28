using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

public sealed class KnownWebConsoleRule
{
    public string Label { get; init; } = "";
    public int Port { get; init; }
    public string Url { get; init; } = "";
}

public sealed class KnownGuiToolRule
{
    public string Label { get; init; } = "";
    public string RelPath { get; init; } = "";
}

public sealed class KnownModPrerequisiteRule
{
    public string WorkshopId { get; init; } = "";
    public string RuleId { get; init; } = "";
    public string Name { get; init; } = "";
    public List<string> PluginDirs { get; init; } = new();
    public List<string> DllNames { get; init; } = new();
    public List<string> Contracts { get; init; } = new();
}

public sealed class KnownModRule
{
    public string RuleId { get; init; } = "";
    public string DisplayName { get; set; } = "";
    public string? BepInExGuid { get; set; }
    public List<string> WorkshopIds { get; set; } = new();
    public List<string> PluginDirs { get; set; } = new();
    public List<string> DllNames { get; set; } = new();
    public List<string> CfgFiles { get; set; } = new();
    public List<string> Aliases { get; set; } = new();
    public List<int> Ports { get; set; } = new();
    public List<string> Hotkeys { get; set; } = new();
    public List<string> Contracts { get; set; } = new();
    public List<string> HeadlessExes { get; set; } = new();
    public List<string> UiAssetPatterns { get; set; } = new();
    public List<KnownWebConsoleRule> WebConsoles { get; set; } = new();
    public List<KnownGuiToolRule> GuiTools { get; set; } = new();
    public List<KnownModPrerequisiteRule> Requires { get; set; } = new();
    public string Summary { get; set; } = "";
}

public sealed class MutualExclusionMemberRule
{
    public string? RuleId { get; init; }
    public List<string> Keywords { get; init; } = new();
}

public sealed class MutualExclusionRule
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Severity { get; init; } = "error";
    public string Description { get; init; } = "";
    public string Remediation { get; init; } = "";
    public List<MutualExclusionMemberRule> Members { get; init; } = new();
}

public sealed class KnownCrashRule
{
    public string Id { get; init; } = "";
    public string Type { get; init; } = "";
    public List<string> CfgFiles { get; init; } = new();
    public string Section { get; init; } = "";
    public string Key { get; init; } = "";
    public List<string> BadValues { get; init; } = new();
    public string FixValue { get; init; } = "false";
    public string FixLabel { get; init; } = "一键修复配置";
    public List<string> TriggerMods { get; init; } = new();
    public List<string> Keywords { get; init; } = new();
    public string Severity { get; init; } = "error";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string Remediation { get; init; } = "";
}

public sealed class ReservedPortRangeRule
{
    public int Start { get; init; }
    public int End { get; init; }
    public string Owner { get; init; } = "";
    public string Label { get; init; } = "";
}

/// <summary>
/// Embedded 37-character Chinese NPC dictionary + default known-mod rules,
/// with dynamic overlay loading from manager_root/rules/rules.json and subscribed Workshop rules packs.
/// </summary>
public sealed class StandaloneNpcAndRulesDb
{
    private static readonly Regex BaseNpcIdRegex = new(@"^(npc_\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".bat", ".ps1", ".cmd",
    };

    private static readonly IReadOnlyDictionary<string, string> DefaultNpcNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["npc_100000"] = "苏倾盏",
            ["npc_100001"] = "柳秀娘",
            ["npc_100111"] = "纪澜之",
            ["npc_100121"] = "纪小蝶",
            ["npc_100211"] = "江楚弦",
            ["npc_100221"] = "章籽梦",
            ["npc_100521"] = "福嫂",
            ["npc_103112"] = "窦苞",
            ["npc_110032"] = "谢锦雪",
            ["npc_110062"] = "商挽",
            ["npc_110082"] = "青禾",
            ["npc_110201"] = "莲心",
            ["npc_110202"] = "邵韵秋",
            ["npc_110301"] = "陈沽酒",
            ["npc_110402"] = "柳婵",
            ["npc_110501"] = "叶知秋",
            ["npc_120305"] = "何栖棠",
            ["npc_120501"] = "卫琴芷",
            ["npc_150082"] = "顾听鹤",
            ["npc_150101"] = "念乔",
            ["npc_160052"] = "苏枣儿",
            ["npc_170051"] = "唐清漪",
            ["npc_190031"] = "沈夙",
            ["npc_190032"] = "薛如意",
            ["npc_190102"] = "李清月",
            ["npc_190401"] = "云嫣",
            ["npc_190802"] = "宓青苓",
            ["npc_191101"] = "苗烬",
            ["npc_191401"] = "赤遥",
            ["npc_191803"] = "灼无衍",
            ["npc_193401"] = "芊儿",
            ["npc_194401"] = "沈桐桐",
            ["npc_198202"] = "虞千铃",
            ["npc_202203"] = "沙栖云",
            ["npc_202301"] = "梁兑水",
            ["npc_203131"] = "麦穗",
            ["npc_255901"] = "云游修士",
        };

    private static readonly IReadOnlyDictionary<string, string> KnownBepInExGuids =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["A1IndexTTSMod"] = "org.a1indextts.mod",
            ["BuWenFanChen"] = "com.buwenfanchen.mod",
            ["FanChenSuite"] = "com.fanchen.suite",
            ["WorldApartTrainer"] = "com.worldapart.trainer",
            ["YanLing"] = "com.yanling.mod",
            ["3837637669"] = "com.yanling.mod",
        };

    public string Schema { get; private set; } = "fanchen_mm_rules_v1";
    public string Version { get; private set; } = "2026.12.26.2";
    public Dictionary<string, string> NpcNames { get; } = new(DefaultNpcNames, StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SharedContracts { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "LocalModManager.Abstractions.dll",
        "A1Tts.Contracts.dll",
        "BuWenFanChen.Contracts.dll",
    };
    public List<string> SharedContractPatterns { get; } = new()
    {
        "*.Contracts.dll",
        "*.Abstractions.dll",
    };
    public HashSet<string> HeadlessExecutables { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "audiocpp_server.exe",
        "audiocpp_server-vulkan.exe",
        "a1asr.runtime.exe",
        "unitycrashhandler64.exe",
        "unitycrashhandler32.exe",
    };
    public Dictionary<string, KnownModRule> KnownMods { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<MutualExclusionRule> MutualExclusions { get; } = new();
    public List<KnownCrashRule> KnownCrashes { get; } = new();
    public List<ReservedPortRangeRule> ReservedPortRanges { get; } = new();

    private StandaloneNpcAndRulesDb()
    {
        SeedEmbeddedDefaults();
    }

    public static IReadOnlyDictionary<string, string> EmbeddedNpcDictionary => DefaultNpcNames;

    public static StandaloneNpcAndRulesDb CreateEmbeddedDefault() => new();

    public static StandaloneNpcAndRulesDb Load(StandalonePaths? paths = null, string? explicitRulesPath = null)
    {
        var db = new StandaloneNpcAndRulesDb();

        string? localRulesFile = explicitRulesPath;
        if (string.IsNullOrWhiteSpace(localRulesFile) && paths != null)
        {
            if (!string.IsNullOrWhiteSpace(paths.ManagerRoot))
            {
                string cand = Path.Combine(paths.ManagerRoot!, "rules", "rules.json");
                if (File.Exists(cand))
                {
                    localRulesFile = cand;
                }
            }
            if (string.IsNullOrWhiteSpace(localRulesFile) && !string.IsNullOrWhiteSpace(paths.ManagerDataDir))
            {
                try
                {
                    DirectoryInfo? parent = Directory.GetParent(paths.ManagerDataDir!.TrimEnd('\\', '/'));
                    if (parent != null)
                    {
                        string cand = Path.Combine(parent.FullName, "rules", "rules.json");
                        if (File.Exists(cand))
                        {
                            localRulesFile = cand;
                        }
                    }
                }
                catch
                {
                    // Ignore parent probe failure
                }
            }
            if (string.IsNullOrWhiteSpace(localRulesFile) && !string.IsNullOrWhiteSpace(paths.GameDir))
            {
                string cachedRules = Path.Combine(paths.GameDir!, "BepInEx", "cache", "FanChenModManager", "rules.json");
                if (File.Exists(cachedRules))
                {
                    localRulesFile = cachedRules;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(localRulesFile) && File.Exists(localRulesFile))
        {
            JsonObject? localObj = StandaloneJsonHelper.TryParseJsonObjectFile(localRulesFile);
            if (localObj != null)
            {
                db.MergeRulesJsonObject(localObj, replaceListsWhenPresent: true);
            }
        }

        // RimPy-style dual-track Workshop pure-JSON rules pack overlay (workshop/content/4209920/*/rules.json)
        string? workshopDir = paths?.WorkshopDir;
        if (!string.IsNullOrWhiteSpace(workshopDir) && Directory.Exists(workshopDir))
        {
            try
            {
                foreach (string childDir in Directory.GetDirectories(workshopDir))
                {
                    string candRules = Path.Combine(childDir, "rules.json");
                    if (!File.Exists(candRules))
                    {
                        continue;
                    }
                    if (ContainsAnyBinaryFile(childDir))
                    {
                        continue;
                    }

                    JsonObject? wsObj = StandaloneJsonHelper.TryParseJsonObjectFile(candRules);
                    if (wsObj == null)
                    {
                        continue;
                    }
                    string? schema = StandaloneJsonHelper.GetString(wsObj, "schema");
                    if (!string.Equals(schema, "fanchen_mm_rules_v1", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string candVer = StandaloneJsonHelper.GetString(wsObj, "version") ?? "";
                    if (string.CompareOrdinal(candVer, db.Version) > 0)
                    {
                        db.MergeRulesJsonObject(wsObj, replaceListsWhenPresent: true);
                    }
                }
            }
            catch
            {
                // Keep embedded + local rules safely
            }
        }

        return db;
    }

    public static string ExtractBaseNpcId(string npcFolderOrId)
    {
        if (string.IsNullOrWhiteSpace(npcFolderOrId))
        {
            return "";
        }
        string trimmed = npcFolderOrId.Trim();
        Match m = BaseNpcIdRegex.Match(trimmed);
        if (m.Success)
        {
            return m.Groups[1].Value.ToLowerInvariant();
        }
        return trimmed.ToLowerInvariant();
    }

    public string? TryGetNpcChineseName(string npcFolderOrId)
    {
        string baseId = ExtractBaseNpcId(npcFolderOrId);
        if (string.IsNullOrEmpty(baseId))
        {
            return null;
        }
        if (NpcNames.TryGetValue(baseId, out string? name) && !string.IsNullOrWhiteSpace(name))
        {
            return name;
        }
        if (!baseId.StartsWith("npc_", StringComparison.OrdinalIgnoreCase) &&
            NpcNames.TryGetValue("npc_" + baseId, out string? prefixed) &&
            !string.IsNullOrWhiteSpace(prefixed))
        {
            return prefixed;
        }
        return null;
    }

    public bool IsSharedContract(string fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return false;
        }
        string baseName = StripDisabledSuffix(Path.GetFileName(fileNameOrPath));
        if (baseName.EndsWith(".Contracts.dll", StringComparison.OrdinalIgnoreCase) ||
            baseName.EndsWith(".Abstractions.dll", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (SharedContracts.Contains(baseName))
        {
            return true;
        }
        foreach (string pattern in SharedContractPatterns)
        {
            if (WildcardMatch(baseName, pattern))
            {
                return true;
            }
        }
        return false;
    }

    public bool IsProtectedInternalOrContractDll(string filePath, string? pluginsRoot = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return true;
        }

        string norm = filePath.Replace('/', '\\');
        if (!string.IsNullOrWhiteSpace(pluginsRoot))
        {
            try
            {
                string rootNorm = Path.GetFullPath(pluginsRoot!).TrimEnd('\\') + "\\";
                string fullFile = Path.GetFullPath(norm);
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
            catch
            {
                // Fall through to segment check
            }
        }

        foreach (string seg in norm.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg.Equals("FanChenModManager.InGame", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("FanChenModManager.Patcher", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string baseName = StripDisabledSuffix(Path.GetFileName(norm));
        if (baseName.Equals("FanChenModManager.InGame.dll", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("FanChenModManager.Patcher.dll", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsSharedContract(baseName);
    }

    public KnownModRule? MatchKnownMod(
        string? workshopId,
        IReadOnlyList<string> pluginDirs,
        IReadOnlyList<string> dllFiles,
        string modName)
    {
        var pdirsSet = new HashSet<string>(pluginDirs, StringComparer.OrdinalIgnoreCase);
        var dllsSet = new HashSet<string>(
            dllFiles.Select(d => StripDisabledSuffix(Path.GetFileName(d))),
            StringComparer.OrdinalIgnoreCase);
        string nameLow = (modName ?? "").ToLowerInvariant();

        // Pass 1: Global exact workshop_ids scan across ALL rules FIRST so 3860456011 (XianGeTrainer, F8)
        // is NEVER hijacked by 3849124280 (WorldApartTrainer, F6) sharing WorldApartTrainer.dll!
        if (!string.IsNullOrWhiteSpace(workshopId))
        {
            string cleanWsId = workshopId!.Trim();
            foreach (KnownModRule entry in KnownMods.Values)
            {
                if (entry.WorkshopIds.Any(w => w.Equals(cleanWsId, StringComparison.OrdinalIgnoreCase)))
                {
                    return entry;
                }
            }
        }

        // Pass 2: Fallback matching by dll_names / plugin_dirs / aliases
        foreach (KnownModRule entry in KnownMods.Values)
        {
            if (entry.DllNames.Any(dllsSet.Contains))
            {
                return entry;
            }
            if (entry.PluginDirs.Any(pdirsSet.Contains))
            {
                return entry;
            }
            foreach (string alias in entry.Aliases)
            {
                string al = alias.ToLowerInvariant();
                if (!string.IsNullOrEmpty(al) && (al == nameLow || nameLow.Contains(al, StringComparison.Ordinal)))
                {
                    return entry;
                }
            }
        }

        return null;
    }

    public static string? GetKnownBepInExGuid(string? ruleId)
    {
        if (!string.IsNullOrWhiteSpace(ruleId) && KnownBepInExGuids.TryGetValue(ruleId!, out string? guid))
        {
            return guid;
        }
        return null;
    }

    public static string StripDisabledSuffix(string fileName)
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

    public static bool WildcardMatch(string input, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }
        string regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase);
    }

    private static bool ContainsAnyBinaryFile(string rootDir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                if (BinaryExtensions.Contains(Path.GetExtension(file)))
                {
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    private void MergeRulesJsonObject(JsonObject obj, bool replaceListsWhenPresent)
    {
        Schema = StandaloneJsonHelper.GetString(obj, "schema") ?? Schema;
        Version = StandaloneJsonHelper.GetString(obj, "version") ?? Version;

        if (obj["npc_names"] is JsonObject npcObj)
        {
            foreach (var kv in npcObj)
            {
                string? val = kv.Value is JsonValue v && v.TryGetValue<string>(out string? sv) ? sv : kv.Value?.ToString();
                if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(val))
                {
                    NpcNames[kv.Key.Trim().ToLowerInvariant()] = val!.Trim();
                }
            }
        }

        if (obj["shared_contracts"] is JsonArray scArr)
        {
            foreach (string s in StandaloneJsonHelper.ReadStringList(scArr))
            {
                SharedContracts.Add(s);
            }
        }

        if (obj["shared_contract_patterns"] is JsonArray patArr)
        {
            List<string> pats = StandaloneJsonHelper.ReadStringList(patArr);
            if (pats.Count > 0)
            {
                if (replaceListsWhenPresent)
                {
                    SharedContractPatterns.Clear();
                }
                foreach (string p in pats)
                {
                    if (!SharedContractPatterns.Contains(p, StringComparer.OrdinalIgnoreCase))
                    {
                        SharedContractPatterns.Add(p);
                    }
                }
            }
        }

        if (obj["headless_executables"] is JsonArray hlArr)
        {
            foreach (string h in StandaloneJsonHelper.ReadStringList(hlArr))
            {
                HeadlessExecutables.Add(h);
            }
        }

        if (obj["known_mods"] is JsonObject kmObj)
        {
            foreach (var kv in kmObj)
            {
                if (kv.Value is not JsonObject m)
                {
                    continue;
                }
                string ruleId = kv.Key;
                List<string> wsIds = StandaloneJsonHelper.ReadStringList(m["workshop_ids"]);
                if (wsIds.Count == 0 && ruleId.All(char.IsDigit))
                {
                    wsIds.Add(ruleId);
                }

                // If an existing embedded rule already owns this workshop ID (e.g. YanLing <-> 3837637669), merge cleanly
                string targetKey = ruleId;
                foreach (var existingKv in KnownMods)
                {
                    if (wsIds.Count > 0 && existingKv.Value.WorkshopIds.Any(w => wsIds.Contains(w, StringComparer.OrdinalIgnoreCase)))
                    {
                        targetKey = existingKv.Key;
                        break;
                    }
                }

                KnownMods.TryGetValue(targetKey, out KnownModRule? prev);
                List<string> pDirs = StandaloneJsonHelper.ReadStringList(m["plugin_dirs"]);
                List<string> dllNames = StandaloneJsonHelper.ReadStringList(m["dll_names"]);
                List<string> cfgFiles = StandaloneJsonHelper.ReadStringList(m["cfg_files"]);
                List<string> aliases = StandaloneJsonHelper.ReadStringList(m["aliases"]);

                var rule = new KnownModRule
                {
                    RuleId = targetKey,
                    DisplayName = StandaloneJsonHelper.GetString(m, "display_name")
                                  ?? StandaloneJsonHelper.GetString(m, "name")
                                  ?? prev?.DisplayName
                                  ?? ruleId,
                    BepInExGuid = GetKnownBepInExGuid(targetKey) ?? GetKnownBepInExGuid(ruleId) ?? prev?.BepInExGuid,
                    WorkshopIds = wsIds.Count > 0 ? wsIds : (prev?.WorkshopIds ?? new List<string>()),
                    PluginDirs = pDirs.Count > 0 ? pDirs : (prev?.PluginDirs ?? new List<string>()),
                    DllNames = dllNames.Count > 0 ? dllNames : (prev?.DllNames ?? new List<string>()),
                    CfgFiles = cfgFiles.Count > 0 ? cfgFiles : (prev?.CfgFiles ?? new List<string>()),
                    Aliases = aliases.Count > 0 ? aliases : (prev?.Aliases ?? new List<string>()),
                    Ports = StandaloneJsonHelper.ReadIntList(m["ports"]),
                    Hotkeys = StandaloneJsonHelper.ReadStringList(m["hotkeys"]),
                    Contracts = StandaloneJsonHelper.ReadStringList(m["contracts"]),
                    HeadlessExes = StandaloneJsonHelper.ReadStringList(m["headless_exes"]),
                    UiAssetPatterns = StandaloneJsonHelper.ReadStringList(m["ui_asset_patterns"]),
                    Summary = StandaloneJsonHelper.GetString(m, "summary") ?? prev?.Summary ?? "",
                };
                if (rule.Ports.Count == 0 && prev != null) rule.Ports = prev.Ports;
                if (rule.Hotkeys.Count == 0 && prev != null) rule.Hotkeys = prev.Hotkeys;
                if (rule.Contracts.Count == 0 && prev != null) rule.Contracts = prev.Contracts;
                if (rule.HeadlessExes.Count == 0 && prev != null) rule.HeadlessExes = prev.HeadlessExes;
                if (rule.UiAssetPatterns.Count == 0 && prev != null) rule.UiAssetPatterns = prev.UiAssetPatterns;

                if (m["web_consoles"] is JsonArray wcArr)
                {
                    foreach (JsonNode? wn in wcArr)
                    {
                        if (wn is JsonObject wo)
                        {
                            string? url = StandaloneJsonHelper.GetString(wo, "url");
                            if (!string.IsNullOrWhiteSpace(url))
                            {
                                rule.WebConsoles.Add(new KnownWebConsoleRule
                                {
                                    Label = StandaloneJsonHelper.GetString(wo, "label") ?? "打开控制台",
                                    Port = StandaloneJsonHelper.GetInt(wo, "port", 0),
                                    Url = url!,
                                });
                            }
                        }
                    }
                }

                if (m["gui_tools"] is JsonArray gtArr)
                {
                    foreach (JsonNode? gn in gtArr)
                    {
                        if (gn is JsonObject go)
                        {
                            string? rel = StandaloneJsonHelper.GetString(go, "rel_path");
                            if (!string.IsNullOrWhiteSpace(rel))
                            {
                                rule.GuiTools.Add(new KnownGuiToolRule
                                {
                                    Label = StandaloneJsonHelper.GetString(go, "label") ?? Path.GetFileNameWithoutExtension(rel!),
                                    RelPath = rel!,
                                });
                            }
                        }
                    }
                }

                if (m["requires"] is JsonArray reqArr)
                {
                    foreach (JsonNode? rn in reqArr)
                    {
                        if (rn is JsonObject ro)
                        {
                            string wid = (StandaloneJsonHelper.GetString(ro, "workshop_id") ?? "").Trim();
                            string rid = (StandaloneJsonHelper.GetString(ro, "rule_id") ?? "").Trim();
                            string rname = (StandaloneJsonHelper.GetString(ro, "name") ?? "").Trim();
                            List<string> pdirs = StandaloneJsonHelper.ReadStringList(ro["plugin_dirs"]);
                            List<string> dlls = StandaloneJsonHelper.ReadStringList(ro["dll_names"]);
                            List<string> ctr = StandaloneJsonHelper.ReadStringList(ro["contracts"]);
                            if (!string.IsNullOrEmpty(wid) || !string.IsNullOrEmpty(rid) ||
                                pdirs.Count > 0 || dlls.Count > 0 || ctr.Count > 0)
                            {
                                rule.Requires.Add(new KnownModPrerequisiteRule
                                {
                                    WorkshopId = wid,
                                    RuleId = rid,
                                    Name = rname,
                                    PluginDirs = pdirs,
                                    DllNames = dlls,
                                    Contracts = ctr,
                                });
                            }
                        }
                        else if (rn is JsonValue rv && rv.TryGetValue<string>(out string? rawReq) && !string.IsNullOrWhiteSpace(rawReq))
                        {
                            string token = rawReq.Trim();
                            bool isDigits = token.All(char.IsDigit);
                            rule.Requires.Add(new KnownModPrerequisiteRule
                            {
                                WorkshopId = isDigits ? token : "",
                                RuleId = isDigits ? "" : token,
                                Name = token,
                            });
                        }
                    }
                }
                else if (prev != null && prev.Requires.Count > 0)
                {
                    rule.Requires = new List<KnownModPrerequisiteRule>(prev.Requires);
                }

                KnownMods[targetKey] = rule;
            }
        }

        if (obj["mutual_exclusions"] is JsonArray meArr)
        {
            if (replaceListsWhenPresent)
            {
                MutualExclusions.Clear();
            }
            foreach (JsonNode? item in meArr)
            {
                if (item is not JsonObject me)
                {
                    continue;
                }
                var members = new List<MutualExclusionMemberRule>();
                if (me["members"] is JsonArray memArr)
                {
                    foreach (JsonNode? mn in memArr)
                    {
                        if (mn is JsonObject mo)
                        {
                            members.Add(new MutualExclusionMemberRule
                            {
                                RuleId = StandaloneJsonHelper.GetString(mo, "rule_id"),
                                Keywords = StandaloneJsonHelper.ReadStringList(mo["keywords"]),
                            });
                        }
                    }
                }
                MutualExclusions.Add(new MutualExclusionRule
                {
                    Id = StandaloneJsonHelper.GetString(me, "id") ?? "unknown",
                    Title = StandaloneJsonHelper.GetString(me, "title") ?? "互斥模组冲突",
                    Severity = StandaloneJsonHelper.GetString(me, "severity") ?? "error",
                    Description = StandaloneJsonHelper.GetString(me, "description") ?? "",
                    Remediation = StandaloneJsonHelper.GetString(me, "remediation") ?? "请仅启用其中一个互斥版本。",
                    Members = members,
                });
            }
        }

        if (obj["known_crashes"] is JsonArray kcArr)
        {
            if (replaceListsWhenPresent)
            {
                KnownCrashes.Clear();
            }
            foreach (JsonNode? item in kcArr)
            {
                if (item is not JsonObject kc)
                {
                    continue;
                }
                KnownCrashes.Add(new KnownCrashRule
                {
                    Id = StandaloneJsonHelper.GetString(kc, "id") ?? "unknown",
                    Type = StandaloneJsonHelper.GetString(kc, "type") ?? "",
                    CfgFiles = StandaloneJsonHelper.ReadStringList(kc["cfg_files"]),
                    Section = StandaloneJsonHelper.GetString(kc, "section") ?? "",
                    Key = StandaloneJsonHelper.GetString(kc, "key") ?? "",
                    BadValues = StandaloneJsonHelper.ReadStringList(kc["bad_values"]),
                    FixValue = StandaloneJsonHelper.GetString(kc, "fix_value") ?? "false",
                    FixLabel = StandaloneJsonHelper.GetString(kc, "fix_label") ?? "一键修复配置",
                    TriggerMods = StandaloneJsonHelper.ReadStringList(kc["trigger_mods"]),
                    Keywords = StandaloneJsonHelper.ReadStringList(kc["keywords"]),
                    Severity = StandaloneJsonHelper.GetString(kc, "severity") ?? "error",
                    Title = StandaloneJsonHelper.GetString(kc, "title") ?? "已知高危配置",
                    Description = StandaloneJsonHelper.GetString(kc, "description") ?? "",
                    Remediation = StandaloneJsonHelper.GetString(kc, "remediation") ?? "",
                });
            }
        }

        if (obj["reserved_port_ranges"] is JsonArray rpArr)
        {
            if (replaceListsWhenPresent)
            {
                ReservedPortRanges.Clear();
            }
            foreach (JsonNode? item in rpArr)
            {
                if (item is JsonObject rpo)
                {
                    ReservedPortRanges.Add(new ReservedPortRangeRule
                    {
                        Start = StandaloneJsonHelper.GetInt(rpo, "start", 0),
                        End = StandaloneJsonHelper.GetInt(rpo, "end", 0),
                        Owner = StandaloneJsonHelper.GetString(rpo, "owner") ?? "",
                        Label = StandaloneJsonHelper.GetString(rpo, "label") ?? "常用本地服务端口段",
                    });
                }
            }
        }
    }

    private void SeedEmbeddedDefaults()
    {
        KnownMods["A1IndexTTSMod"] = new KnownModRule
        {
            RuleId = "A1IndexTTSMod",
            DisplayName = "仙途有声更有情 (A1IndexTTSMod)",
            BepInExGuid = "org.a1indextts.mod",
            WorkshopIds = new() { "3817030666" },
            PluginDirs = new() { "A1IndexTTSMod" },
            DllNames = new() { "A1IndexTTSMod.dll" },
            CfgFiles = new() { "org.a1indextts.mod.cfg", "a1indextts.mod.cfg" },
            Aliases = new() { "A1IndexTTSMod", "A1IndexTTS", "仙途有声更有情" },
            Ports = new() { 8892, 8893 },
            Hotkeys = new() { "F8" },
            Contracts = new() { "LocalModManager.Abstractions.dll", "A1Tts.Contracts.dll" },
            HeadlessExes = new() { "audiocpp_server.exe", "audiocpp_server-vulkan.exe", "A1Asr.Runtime.exe" },
            Summary = "本地语音合成与语音输入扩展（支持 CosyVoice3 / BreezeTTS2 推理与数字人口型驱动）。",
        };

        KnownMods["BuWenFanChen"] = new KnownModRule
        {
            RuleId = "BuWenFanChen",
            DisplayName = "不问凡尘 · AI 角色记忆与人格增强 (BuWenFanChen)",
            BepInExGuid = "com.buwenfanchen.mod",
            WorkshopIds = new() { "3821078180" },
            PluginDirs = new() { "BuWenFanChen" },
            DllNames = new() { "BuWenFanChen.dll" },
            CfgFiles = new() { "BuWenFanChen.cfg", "org.buwenfanchen.mod.cfg" },
            Aliases = new() { "BuWenFanChen", "不问凡尘AI记忆", "AI角色记忆与人格增强" },
            Ports = new() { 8848 },
            Contracts = new() { "BuWenFanChen.Contracts.dll" },
            UiAssetPatterns = new() { "console-bg.png", "panel_bg*.png", "bar_texture.png" },
            WebConsoles = new()
            {
                new KnownWebConsoleRule { Label = "记忆控制台", Port = 8848, Url = "http://127.0.0.1:8848" },
            },
            GuiTools = new()
            {
                new KnownGuiToolRule { Label = "写卡小工具", RelPath = "写卡小工具/写卡小工具.exe" },
                new KnownGuiToolRule { Label = "兼容诊断工具", RelPath = "诊断.exe" },
            },
            Summary = "内置向量检索与本地记忆控制台 (:8848) 的角色长期记忆与人格增强扩展。",
        };

        KnownMods["FanChenSuite"] = new KnownModRule
        {
            RuleId = "FanChenSuite",
            DisplayName = "凡尘体验优化 (FanChenSuite / WorldApart QoL)",
            BepInExGuid = "com.fanchen.suite",
            WorkshopIds = new() { "3841847580" },
            PluginDirs = new() { "FanChenSuite" },
            DllNames = new() { "FanChenSuite.dll" },
            CfgFiles = new() { "FanChenSuite.cfg", "com.fanchen.suite.cfg" },
            Aliases = new() { "FanChenSuite", "凡尘体验优化", "WorldApart QoL" },
            Hotkeys = new() { "F7" },
            Summary = "六合一体验优化套件（同道上限、炼丹自动收球、低境界跳过、寄拍公平定价、道途重置、天赋图鉴），快捷键 F7。",
        };

        KnownMods["WorldApartTrainer"] = new KnownModRule
        {
            RuleId = "WorldApartTrainer",
            DisplayName = "不问凡尘 · 全能减负修改器 (WorldApartTrainer)",
            BepInExGuid = "com.worldapart.trainer",
            WorkshopIds = new() { "3849124280" },
            PluginDirs = new() { "WorldApartTrainer" },
            DllNames = new() { "WorldApartTrainer.dll" },
            CfgFiles = new() { "WorldApartTrainer.cfg" },
            Aliases = new() { "WorldApartTrainer", "全能减负修改器" },
            Hotkeys = new() { "F6" },
            Summary = "游戏内悬浮减负修改器（属性/修为/突破/自动探索/跳过小游戏），快捷键 F6。",
        };

        KnownMods["XianGeTrainer"] = new KnownModRule
        {
            RuleId = "XianGeTrainer",
            DisplayName = "[贤哥]修改器",
            WorkshopIds = new() { "3860456011" },
            PluginDirs = new() { "WorldApartTrainer" },
            DllNames = new() { "WorldApartTrainer.dll" },
            Aliases = new() { "[贤哥]修改器", "贤哥修改器", "XianGeTrainer" },
            Hotkeys = new() { "F8" },
            Summary = "游戏内多功能修改器（战斗/属性/声望/物品/小游戏/本命法宝），默认快捷键 F8。",
        };

        KnownMods["YanLing"] = new KnownModRule
        {
            RuleId = "YanLing",
            DisplayName = "言灵 · 重生怎能没系统",
            BepInExGuid = "com.yanling.mod",
            WorkshopIds = new() { "3837637669" },
            PluginDirs = new() { "YanLing" },
            DllNames = new() { "YanLing.dll" },
            CfgFiles = new() { "YanLing.cfg", "com.yanling.mod.cfg" },
            Aliases = new() { "YanLing", "言灵", "言灵 · 重生怎能没系统" },
            Hotkeys = new() { "F8" },
            Summary = "游戏内自然语言交互系统扩展（支持存档内对话触发与 F8 反馈导出）。",
        };

        KnownMods["A1GroupChat_Burn"] = new KnownModRule
        {
            RuleId = "A1GroupChat_Burn",
            DisplayName = "不问凡尘场景群聊 · 燃烧版 (A1GroupChat)",
            PluginDirs = new() { "A1GroupChat", "A1GroupChatBurn", "A1GroupChat_Burn" },
            DllNames = new() { "A1GroupChat.Burn.dll", "A1GroupChatBurn.dll" },
            CfgFiles = new() { "A1GroupChat.cfg" },
            Aliases = new() { "A1GroupChat 燃烧版", "场景群聊 燃烧版", "场景群聊(燃烧版)", "A1GroupChat_Burn" },
            Summary = "场景多角色群聊扩展（高频互动燃烧版，与省流版互斥）。",
        };

        KnownMods["A1GroupChat_Lite"] = new KnownModRule
        {
            RuleId = "A1GroupChat_Lite",
            DisplayName = "不问凡尘场景群聊 · 省流版 (A1GroupChat)",
            PluginDirs = new() { "A1GroupChatLite", "A1GroupChat_Lite" },
            DllNames = new() { "A1GroupChat.Lite.dll", "A1GroupChatLite.dll" },
            CfgFiles = new() { "A1GroupChat.cfg" },
            Aliases = new() { "A1GroupChat 省流版", "场景群聊 省流版", "场景群聊(省流版)", "A1GroupChat_Lite" },
            Summary = "场景多角色群聊扩展（低消耗省流版，与燃烧版互斥）。",
        };

        KnownMods["MiniGameQuickPlay"] = new KnownModRule
        {
            RuleId = "MiniGameQuickPlay",
            DisplayName = "小游戏速玩及补遗",
            PluginDirs = new() { "MiniGameQuickPlay", "XiaoYouXiSuWan" },
            DllNames = new() { "MiniGameQuickPlay.dll" },
            CfgFiles = new() { "MiniGameQuickPlay.cfg" },
            Aliases = new() { "小游戏速玩", "小游戏速玩及补遗", "MiniGameQuickPlay" },
            Hotkeys = new() { "F7" },
            Summary = "鉴妖、疏经导脉、留影石等小游戏速通扩展（默认快捷键 F7）。",
        };

        KnownMods["XianTuFangHuaLu"] = new KnownModRule
        {
            RuleId = "XianTuFangHuaLu",
            DisplayName = "仙途芳华录",
            PluginDirs = new() { "XianTuFangHuaLu" },
            DllNames = new() { "XianTuFangHuaLu.dll" },
            CfgFiles = new() { "XianTuFangHuaLu.cfg" },
            Aliases = new() { "仙途芳华录", "XianTuFangHuaLu" },
            Hotkeys = new() { "F8" },
            Summary = "实时榜单与游戏内动态传闻联动扩展（默认快捷键 F8）。",
        };

        KnownMods["BepInExConfigurationManager"] = new KnownModRule
        {
            RuleId = "BepInExConfigurationManager",
            DisplayName = "BepInEx ConfigurationManager",
            PluginDirs = new() { "ConfigurationManager", "BepInEx.ConfigurationManager" },
            DllNames = new() { "ConfigurationManager.dll", "BepInEx.ConfigurationManager.dll" },
            Aliases = new() { "ConfigurationManager", "BepInEx.ConfigurationManager" },
            Hotkeys = new() { "F1" },
            Summary = "通用配置面板扩展（默认快捷键 F1）。",
        };

        KnownMods["SinaiBepInExConfigManager"] = new KnownModRule
        {
            RuleId = "SinaiBepInExConfigManager",
            DisplayName = "sinai-dev BepInExConfigManager",
            PluginDirs = new() { "BepInExConfigManager" },
            DllNames = new() { "BepInExConfigManager.IL2CPP.dll", "BepInExConfigManager.dll" },
            Aliases = new() { "BepInExConfigManager", "sinai-dev" },
            Hotkeys = new() { "F5" },
            Summary = "基于 UniverseLib 的配置面板（默认快捷键 F5）。",
        };

        MutualExclusions.Add(new MutualExclusionRule
        {
            Id = "worldaparttrainer_xiange_conflict",
            Title = "修改器插件同名冲突（[贤哥]修改器 vs 全能减负修改器）",
            Severity = "error",
            Description = "两款修改器（3860456011 [贤哥]修改器 与 3849124280 全能减负修改器）均使用同名 WorldApartTrainer.dll，同时启用会导致插件互相覆盖。",
            Remediation = "请仅保留其中一款修改器，停用另一款后应用变更。",
            Members = new()
            {
                new MutualExclusionMemberRule
                {
                    RuleId = "XianGeTrainer",
                    Keywords = new() { "贤哥修改器", "[贤哥]修改器", "3860456011" },
                },
                new MutualExclusionMemberRule
                {
                    RuleId = "WorldApartTrainer",
                    Keywords = new() { "全能减负修改器", "3849124280" },
                },
            },
        });

        MutualExclusions.Add(new MutualExclusionRule
        {
            Id = "a1groupchat_variant_conflict",
            Title = "A1GroupChat 场景群聊版本互斥（燃烧版 vs 省流版）",
            Severity = "error",
            Description = "检测到同时启用了《场景群聊》的燃烧版与省流版，两者注册相同方法钩子与标识，会导致重复回复或启动报错。",
            Remediation = "请仅保留「燃烧版」或「省流版」其中一个，禁用另一个后应用变更。",
            Members = new()
            {
                new MutualExclusionMemberRule
                {
                    RuleId = "A1GroupChat_Burn",
                    Keywords = new() { "燃烧版", "a1groupchatburn", "a1groupchat_burn" },
                },
                new MutualExclusionMemberRule
                {
                    RuleId = "A1GroupChat_Lite",
                    Keywords = new() { "省流版", "a1groupchatlite", "a1groupchat_lite" },
                },
            },
        });

        MutualExclusions.Add(new MutualExclusionRule
        {
            Id = "fanchensuite_legacy_conflict",
            Title = "凡尘体验优化 (FanChenSuite) 与早期独立子模块冲突",
            Severity = "warning",
            Description = "凡尘体验优化已整合多个早期独立子模块，同时启用会造成同方法重复注入。",
            Remediation = "建议停用旧版独立子模块，统一使用凡尘体验优化并在 F7 面板中按需开关功能。",
            Members = new()
            {
                new MutualExclusionMemberRule
                {
                    RuleId = "FanChenSuite",
                    Keywords = new() { "fanchensuite", "凡尘体验优化" },
                },
                new MutualExclusionMemberRule
                {
                    RuleId = "FanChenSuite_Legacy",
                    Keywords = new() { "炼丹自动收球", "同道上限独立版", "寄拍公平定价独立版" },
                },
            },
        });

        KnownCrashes.Add(new KnownCrashRule
        {
            Id = "a1indextts_speech_input_crash",
            Type = "bepinex_cfg_value",
            CfgFiles = new() { "org.a1indextts.mod.cfg", "a1indextts.mod.cfg" },
            Section = "SpeechInput",
            Key = "Enabled",
            BadValues = new() { "true", "1", "yes" },
            FixValue = "false",
            FixLabel = "一键关闭语音输入",
            TriggerMods = new() { "A1IndexTTSMod", "3817030666", "BuWenFanChen", "3821078180" },
            Severity = "error",
            Title = "高危启动崩溃配置：语音输入 [SpeechInput] 已开启",
            Description = "检测到 org.a1indextts.mod.cfg 中 [SpeechInput] Enabled 为 true。部分音频驱动或与记忆增强扩展共存时开启麦克风语音输入会引发原生内存访问冲突导致启动闪退。",
            Remediation = "点击「一键关闭语音输入」或在参数配置中将 [SpeechInput] Enabled 设为 false。",
        });

        KnownCrashes.Add(new KnownCrashRule
        {
            Id = "fanchen_chuanyin_version_pin",
            Type = "mod_keyword_warning",
            Keywords = new() { "凡尘传音", "fanchenchuanyin" },
            Severity = "warning",
            Title = "版本硬绑定提醒：凡尘传音旧版易随依赖更新失效",
            Description = "社区反馈旧版《凡尘传音》(如 0.3.15) 硬绑定主模块版本号，在依赖模组升级后可能加载失败。",
            Remediation = "请确认已更新至适配当前主模块的最新版本，或在异常时先暂时停用该模块排查。",
        });

        ReservedPortRanges.Add(new ReservedPortRangeRule
        {
            Start = 8790,
            End = 8809,
            Owner = "Community Local Memory Agent",
            Label = "社区本地记忆服务自动顺延端口段 (8790-8809)",
        });
    }
}
