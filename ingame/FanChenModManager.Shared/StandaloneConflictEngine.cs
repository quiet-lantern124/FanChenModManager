using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

/// <summary>
/// Pure C# 4-dimensional conflict & overlap analyzer + 1-click ExecuteAutoFix executor.
/// Strictly separates benign UGC character overlaps from actionable warnings/errors.
/// </summary>
public static class StandaloneConflictEngine
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly Regex SafeCfgNameRegex = new(@"^[A-Za-z0-9_.\-\u4e00-\u9fff]+\.cfg$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<StandaloneConflictRecord> AnalyzeConflicts(
        IReadOnlyList<StandaloneModRecord> mods,
        StandalonePaths paths,
        StandaloneNpcAndRulesDb? rules = null)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb resolvedRules = rules ?? StandaloneNpcAndRulesDb.Load(paths);
        var conflicts = new List<StandaloneConflictRecord>();

        List<StandaloneModRecord> enabledMods = mods.Where(m => m.Enabled).ToList();
        List<StandaloneModRecord> activeOrDeployed = mods.Where(m => m.Enabled || m.Deployed).ToList();

        // ------------------------------------------------------------------
        // Dimension 1: Benign UGC Character Overlaps (category="ugc_overlap", severity="info")
        // ------------------------------------------------------------------
        var ugcTargetMap = new SortedDictionary<string, List<StandaloneModRecord>>(StringComparer.Ordinal);
        var ugcCharNameMap = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (StandaloneModRecord mod in enabledMods)
        {
            if (!mod.IsNativeUgc)
            {
                continue;
            }
            Dictionary<string, StandaloneNpcSlotItem> itemMap = mod.NpcItems
                .GroupBy(it => it.TargetKey, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (string target in mod.UgcTargets)
            {
                string normTarget = target.Replace('\\', '/').Trim('/');
                if (!ugcTargetMap.TryGetValue(normTarget, out var touching))
                {
                    touching = new List<StandaloneModRecord>();
                    ugcTargetMap[normTarget] = touching;
                }
                touching.Add(mod);

                if (!ugcCharNameMap.ContainsKey(normTarget) &&
                    itemMap.TryGetValue(normTarget, out StandaloneNpcSlotItem? it) &&
                    !string.IsNullOrWhiteSpace(it.DisplayName))
                {
                    ugcCharNameMap[normTarget] = it.DisplayName;
                }
            }
        }

        foreach (var kv in ugcTargetMap)
        {
            string target = kv.Key;
            List<StandaloneModRecord> touchingMods = kv.Value;
            if (touchingMods.Count < 2)
            {
                continue;
            }

            string npcSlug = target.Split('/')[^1];
            string charName = ugcCharNameMap.TryGetValue(target, out string? mapped)
                ? mapped
                : (resolvedRules.TryGetNpcChineseName(npcSlug) ?? npcSlug);

            StandaloneModRecord winnerMod = touchingMods.FirstOrDefault(m =>
                m.NpcItems.Any(it => it.TargetKey == target && it.IsWinner)) ?? touchingMods[0];

            var fix = new StandaloneAutoFix
            {
                FixId = $"resolve_ugc:{target}",
                Kind = "open_ugc_resolver",
                Label = "挑选生效立绘",
                TargetKey = target,
            };

            conflicts.Add(new StandaloneConflictRecord
            {
                Id = $"ugc_overlap:{target}",
                Category = "ugc_overlap",
                Severity = "info",
                Title = $"角色覆盖：{charName}",
                Description = $"已启用的角色外观包「{string.Join("、", touchingMods.Select(m => m.Name))}」均包含角色「{charName}」，当前生效外观来自「{winnerMod.Name}」。",
                Remediation = "可在「外观裁决」面板中并排对比立绘并点选希望生效的版本。",
                AffectedMods = touchingMods.Select(m => m.Id).ToList(),
                AutoFix = fix,
                AutoFixes = new List<StandaloneAutoFix> { fix },
            });
        }

        // ------------------------------------------------------------------
        // Dimension 2: Mutual Exclusions, Known Startup Crashes, & Hotkey Collisions
        // ------------------------------------------------------------------
        foreach (MutualExclusionRule rule in resolvedRules.MutualExclusions)
        {
            var matchedGroups = new List<List<StandaloneModRecord>>();
            foreach (MutualExclusionMemberRule member in rule.Members)
            {
                List<StandaloneModRecord> hits = enabledMods
                    .Where(m => ModMatchesKeywords(m, member.RuleId, member.Keywords))
                    .ToList();
                if (hits.Count > 0)
                {
                    matchedGroups.Add(hits);
                }
            }

            if (matchedGroups.Count >= 2)
            {
                var flatMods = new List<StandaloneModRecord>();
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (List<StandaloneModRecord> grp in matchedGroups)
                {
                    foreach (StandaloneModRecord m in grp)
                    {
                        if (seenIds.Add(m.Id))
                        {
                            flatMods.Add(m);
                        }
                    }
                }

                var choiceFixes = new List<StandaloneAutoFix>();
                foreach (StandaloneModRecord keepMod in flatMods)
                {
                    List<string> disableOthers = flatMods.Where(m => m.Id != keepMod.Id).Select(m => m.Id).ToList();
                    choiceFixes.Add(new StandaloneAutoFix
                    {
                        FixId = $"keep_only:{keepMod.Id}",
                        Kind = "disable_mod",
                        Label = $"仅保留 {keepMod.Name}",
                        KeepModId = keepMod.Id,
                        ModId = disableOthers.FirstOrDefault() ?? "",
                        DisableModIds = disableOthers,
                    });
                }

                conflicts.Add(new StandaloneConflictRecord
                {
                    Id = $"rule_excl:{rule.Id}",
                    Category = "rule_conflict",
                    Severity = rule.Severity,
                    Title = rule.Title,
                    Description = rule.Description,
                    Remediation = rule.Remediation,
                    AffectedMods = flatMods.Select(m => m.Id).ToList(),
                    AutoFix = choiceFixes.FirstOrDefault(),
                    AutoFixes = choiceFixes,
                });
            }
        }

        string? configDir = paths.BepInExConfigDir;
        foreach (KnownCrashRule crashRule in resolvedRules.KnownCrashes)
        {
            if (crashRule.Type.Equals("bepinex_cfg_value", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(configDir) &&
                Directory.Exists(configDir))
            {
                List<StandaloneModRecord> triggerHits = activeOrDeployed
                    .Where(m => ModMatchesTrigger(m, crashRule.TriggerMods))
                    .ToList();
                if (triggerHits.Count == 0)
                {
                    continue;
                }

                var badSet = new HashSet<string>(
                    crashRule.BadValues.Count > 0 ? crashRule.BadValues : new List<string> { "true" },
                    StringComparer.OrdinalIgnoreCase);

                foreach (string cfgName in crashRule.CfgFiles)
                {
                    string? cfgPath = FindCfgCaseInsensitive(configDir!, cfgName);
                    if (cfgPath == null)
                    {
                        continue;
                    }
                    string? val = ReadBepInExCfgValue(cfgPath, crashRule.Section, crashRule.Key);
                    if (val != null && badSet.Contains(val.Trim()))
                    {
                        string actualFile = Path.GetFileName(cfgPath);
                        var fix = new StandaloneAutoFix
                        {
                            FixId = $"fix_{crashRule.Id}",
                            Kind = "set_cfg_value",
                            Label = crashRule.FixLabel,
                            File = actualFile,
                            Section = crashRule.Section,
                            Key = crashRule.Key,
                            Value = crashRule.FixValue,
                        };
                        conflicts.Add(new StandaloneConflictRecord
                        {
                            Id = $"rule_crash:{crashRule.Id}",
                            Category = "rule_conflict",
                            Severity = crashRule.Severity,
                            Title = crashRule.Title,
                            Description = crashRule.Description,
                            Remediation = crashRule.Remediation,
                            AffectedMods = triggerHits.Select(m => m.Id).ToList(),
                            AutoFix = fix,
                            AutoFixes = new List<StandaloneAutoFix> { fix },
                        });
                        break;
                    }
                }
            }
            else if (crashRule.Type.Equals("mod_keyword_warning", StringComparison.OrdinalIgnoreCase))
            {
                List<StandaloneModRecord> hits = enabledMods
                    .Where(m => ModMatchesKeywords(m, null, crashRule.Keywords))
                    .ToList();
                if (hits.Count > 0)
                {
                    var fix = new StandaloneAutoFix
                    {
                        FixId = $"disable_warn:{hits[0].Id}",
                        Kind = "disable_mod",
                        Label = $"停用 {hits[0].Name}",
                        ModId = hits[0].Id,
                        DisableModIds = hits.Select(m => m.Id).ToList(),
                    };
                    conflicts.Add(new StandaloneConflictRecord
                    {
                        Id = $"rule_warn:{crashRule.Id}",
                        Category = "rule_conflict",
                        Severity = crashRule.Severity,
                        Title = crashRule.Title,
                        Description = crashRule.Description,
                        Remediation = crashRule.Remediation,
                        AffectedMods = hits.Select(m => m.Id).ToList(),
                        AutoFix = fix,
                        AutoFixes = new List<StandaloneAutoFix> { fix },
                    });
                }
            }
        }

        var hotkeyMap = new SortedDictionary<string, List<StandaloneModRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (StandaloneModRecord mod in enabledMods)
        {
            foreach (string hk in mod.Hotkeys)
            {
                string normHk = hk.Trim().ToUpperInvariant();
                if (normHk.Length == 0)
                {
                    continue;
                }
                if (IsHotkeyExplicitlyReboundAwayInCfg(configDir, mod, normHk))
                {
                    continue;
                }
                if (!hotkeyMap.TryGetValue(normHk, out var list))
                {
                    list = new List<StandaloneModRecord>();
                    hotkeyMap[normHk] = list;
                }
                list.Add(mod);
            }
        }

        foreach (var kv in hotkeyMap)
        {
            if (kv.Value.Count < 2)
            {
                continue;
            }
            string hk = kv.Key;
            List<StandaloneModRecord> hkMods = kv.Value;

            HotkeyCfgMatch? located = LocateHotkeyInModConfigs(configDir, hkMods, hk);
            StandaloneModRecord cfgMod = located?.Mod ?? hkMods.FirstOrDefault(m => m.CfgFiles.Count > 0) ?? hkMods[0];
            string cfgFile = located?.CfgFile ?? cfgMod.CfgFiles.FirstOrDefault() ?? "";
            string cfgSection = located?.CfgSection ?? "";
            string cfgKey = located?.CfgKey ?? "";

            var fixParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["mod_id"] = cfgMod.Id,
                ["hotkey"] = hk,
            };
            if (!string.IsNullOrEmpty(cfgFile))
            {
                fixParams["file"] = cfgFile;
                fixParams["cfg_file"] = cfgFile;
            }
            if (!string.IsNullOrEmpty(cfgSection))
            {
                fixParams["section"] = cfgSection;
                fixParams["cfg_section"] = cfgSection;
            }
            if (!string.IsNullOrEmpty(cfgKey))
            {
                fixParams["key"] = cfgKey;
                fixParams["cfg_key"] = cfgKey;
            }

            var fix = new StandaloneAutoFix
            {
                FixId = $"open_cfg_hotkey:{hk}",
                Kind = "open_cfg_hotkey",
                Label = "修改快捷键",
                ModId = cfgMod.Id,
                File = cfgFile,
                Section = cfgSection,
                Key = cfgKey,
                Value = hk,
                CfgFile = cfgFile,
                CfgSection = cfgSection,
                CfgKey = cfgKey,
                Hotkey = hk,
                Params = fixParams,
            };

            string description = (!string.IsNullOrEmpty(cfgFile) && !string.IsNullOrEmpty(cfgSection) && !string.IsNullOrEmpty(cfgKey))
                ? $"已启用的功能扩展「{string.Join("、", hkMods.Select(m => m.Name))}」默认绑定了同一快捷键 {hk}，游戏中按键时会同时弹出多个面板。可在 {cfgFile} 的 [{cfgSection}] -> {cfgKey} 修改为其他按键或设为 None。"
                : $"已启用的功能扩展「{string.Join("、", hkMods.Select(m => m.Name))}」默认绑定了同一快捷键 {hk}，游戏中按键时会同时弹出多个面板。";

            string remediation = (!string.IsNullOrEmpty(cfgFile) && !string.IsNullOrEmpty(cfgSection) && !string.IsNullOrEmpty(cfgKey))
                ? $"点击「修改快捷键」将直接定位至 {cfgFile} 的 [{cfgSection}] -> {cfgKey}，可改为其他空闲按键或设为 None。"
                : $"点击「修改快捷键」在参数配置面板中将其中一个扩展的 {hk} 改为其他空闲按键或设为 None。";

            conflicts.Add(new StandaloneConflictRecord
            {
                Id = $"hotkey:{hk}",
                Category = "rule_conflict",
                Severity = "warning",
                Title = $"快捷键冲突：{hk}",
                Description = description,
                Remediation = remediation,
                AffectedMods = hkMods.Select(m => m.Id).ToList(),
                AutoFix = fix,
                AutoFixes = new List<StandaloneAutoFix> { fix },
            });
        }

        // ------------------------------------------------------------------
        // Dimension 2d: Legacy AIRealityBridge.dll duplicate plugin when YanLing (3837637669) is present
        // ------------------------------------------------------------------
        List<StandaloneModRecord> yanLingHits = activeOrDeployed.Where(IsYanLingMod).ToList();
        if (yanLingHits.Count > 0)
        {
            string? legacyBridgeDllPath = null;
            StandaloneModRecord? legacyBridgeMod = activeOrDeployed.FirstOrDefault(m =>
                !IsYanLingMod(m) &&
                (m.PluginDirs.Any(p => p.Equals("AIRealityBridge", StringComparison.OrdinalIgnoreCase)) ||
                 m.DllFiles.Any(d => StandaloneNpcAndRulesDb.StripDisabledSuffix(d).Equals("AIRealityBridge.dll", StringComparison.OrdinalIgnoreCase))));

            if (!string.IsNullOrWhiteSpace(paths.GameDir))
            {
                string pluginsDir = Path.Combine(paths.GameDir!, "BepInEx", "plugins");
                if (Directory.Exists(pluginsDir))
                {
                    try
                    {
                        legacyBridgeDllPath = Directory.EnumerateFiles(pluginsDir, "AIRealityBridge.dll", SearchOption.AllDirectories)
                            .FirstOrDefault();
                    }
                    catch
                    {
                        legacyBridgeDllPath = null;
                    }
                }
            }

            if (legacyBridgeMod != null || legacyBridgeDllPath != null)
            {
                var affected = new List<string>(yanLingHits.Select(m => m.Id));
                StandaloneAutoFix? fix = null;
                if (legacyBridgeMod != null)
                {
                    if (!affected.Contains(legacyBridgeMod.Id, StringComparer.Ordinal))
                    {
                        affected.Add(legacyBridgeMod.Id);
                    }
                    fix = new StandaloneAutoFix
                    {
                        FixId = "disable_legacy_airealitybridge_mod",
                        Kind = "disable_mod",
                        Label = "停用旧版 AIRealityBridge",
                        ModId = legacyBridgeMod.Id,
                        DisableModIds = new List<string> { legacyBridgeMod.Id },
                    };
                }
                else if (legacyBridgeDllPath != null && !string.IsNullOrWhiteSpace(paths.GameDir))
                {
                    string relToPlugins = Path.GetRelativePath(
                        Path.Combine(paths.GameDir!, "BepInEx", "plugins"),
                        legacyBridgeDllPath).Replace('\\', '/');
                    fix = new StandaloneAutoFix
                    {
                        FixId = "disable_legacy_airealitybridge_dll",
                        Kind = "disable_dll_file",
                        Label = "停用旧版 AIRealityBridge.dll",
                        Filename = relToPlugins,
                    };
                }

                conflicts.Add(new StandaloneConflictRecord
                {
                    Id = "legacy_duplicate:airealitybridge",
                    Category = "rule_conflict",
                    Severity = "warning",
                    Title = "检测到言灵旧版残留插件：AIRealityBridge.dll",
                    Description = "当前已安装《言灵 · 重生怎能没系统》，但 BepInEx/plugins 目录中同时存在旧版前身插件 AIRealityBridge.dll，共存会导致钩子与快捷键重复触发。",
                    Remediation = "建议停用或移除旧版 AIRealityBridge.dll，仅保留新版 YanLing 插件。",
                    AffectedMods = affected,
                    AutoFix = fix,
                    AutoFixes = fix != null ? new List<StandaloneAutoFix> { fix } : new List<StandaloneAutoFix>(),
                });
            }
        }

        // ------------------------------------------------------------------
        // Dimension 2d: Missing Prerequisites (`category = "missing_prereq"`, `severity = "warning"`)
        // Multi-dimensional OR satisfaction (workshop_id / rule_id / plugin_dirs / dll_names / contracts + disk fallback)
        // ------------------------------------------------------------------
        HashSet<string> diskActivePluginDlls = CollectActivePluginDllNames(paths.GameDir);
        var emittedPrereqKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (StandaloneModRecord mod in enabledMods)
        {
            KnownModRule? rule = ResolveKnownRuleForMod(mod, resolvedRules);
            if (rule == null || rule.Requires.Count == 0)
            {
                continue;
            }

            foreach (KnownModPrerequisiteRule req in rule.Requires)
            {
                if (IsPrerequisiteSatisfied(req, enabledMods, activeOrDeployed, diskActivePluginDlls))
                {
                    continue;
                }

                string reqDisplay = !string.IsNullOrWhiteSpace(req.Name)
                    ? req.Name.Trim()
                    : (!string.IsNullOrWhiteSpace(req.RuleId)
                        ? req.RuleId.Trim()
                        : (!string.IsNullOrWhiteSpace(req.WorkshopId)
                            ? $"工坊前置 {req.WorkshopId.Trim()}"
                            : (req.Contracts.FirstOrDefault() ?? req.DllNames.FirstOrDefault() ?? "前置组件")));

                string reqSlug = !string.IsNullOrWhiteSpace(req.WorkshopId)
                    ? req.WorkshopId.Trim()
                    : (!string.IsNullOrWhiteSpace(req.RuleId) ? req.RuleId.Trim() : reqDisplay);

                string dedupKey = $"{mod.Id}:{reqSlug}";
                if (!emittedPrereqKeys.Add(dedupKey))
                {
                    continue;
                }

                StandaloneModRecord? disabledLocalMatch = FindDisabledPrerequisiteMod(req, mods);
                if (disabledLocalMatch != null)
                {
                    var fix = new StandaloneAutoFix
                    {
                        FixId = $"enable_prereq:{disabledLocalMatch.Id}",
                        Kind = "enable_mod",
                        Label = "启用前置模组",
                        ModId = disabledLocalMatch.Id,
                    };
                    fix.Params["mod_id"] = disabledLocalMatch.Id;

                    conflicts.Add(new StandaloneConflictRecord
                    {
                        Id = $"missing_prereq:{mod.Id}:{reqSlug}",
                        Category = "missing_prereq",
                        Severity = "warning",
                        Title = $"前置依赖未启用：{reqDisplay}",
                        Description = $"已启用的「{mod.Name}」依赖前置组件「{reqDisplay}」，该前置已在本地存在但当前处于停用状态。",
                        Remediation = "点击「启用前置模组」开启该前置依赖，然后保存并重启游戏即可生效。",
                        AffectedMods = new List<string> { mod.Id, disabledLocalMatch.Id },
                        AutoFix = fix,
                        AutoFixes = new List<StandaloneAutoFix> { fix },
                    });
                    continue;
                }

                string cleanWid = (req.WorkshopId ?? "").Trim();
                bool hasValidWid = !string.IsNullOrEmpty(cleanWid) && cleanWid.All(char.IsDigit);

                StandaloneAutoFix? subFix = null;
                if (hasValidWid)
                {
                    string wsUrl = $"https://steamcommunity.com/sharedfiles/filedetails/?id={cleanWid}";
                    subFix = new StandaloneAutoFix
                    {
                        FixId = $"subscribe_prereq:{cleanWid}",
                        Kind = "subscribe_workshop",
                        Label = "一键订阅前置",
                    };
                    subFix.Params["workshop_id"] = cleanWid;
                    subFix.Params["url"] = wsUrl;
                }

                conflicts.Add(new StandaloneConflictRecord
                {
                    Id = $"missing_prereq:{mod.Id}:{reqSlug}",
                    Category = "missing_prereq",
                    Severity = "warning",
                    Title = $"缺失前置依赖：{reqDisplay}",
                    Description = hasValidWid
                        ? $"已启用的「{mod.Name}」需要前置组件「{reqDisplay}」（工坊 ID：{cleanWid}），当前本地尚未安装。"
                        : $"已启用的「{mod.Name}」需要前置组件「{reqDisplay}」，当前本地尚未安装。",
                    Remediation = hasValidWid
                        ? "点击「一键订阅前置」自动订阅该工坊条目，待 Steam 下载完成后刷新并重启游戏。"
                        : "请先安装并启用所需前置组件，然后刷新列表并重启游戏。",
                    AffectedMods = new List<string> { mod.Id },
                    AutoFix = subFix,
                    AutoFixes = subFix != null ? new List<StandaloneAutoFix> { subFix } : new List<StandaloneAutoFix>(),
                });
            }
        }

        // ------------------------------------------------------------------
        // Dimension 3: Baseline Security & Stray Root Plugin DLLs (excluding contracts)
        // ------------------------------------------------------------------
        List<StandaloneModRecord> enabledCodeMods = enabledMods.Where(m => m.IsCodeMod).ToList();
        if (!string.IsNullOrWhiteSpace(paths.GameDir) && Directory.Exists(paths.GameDir))
        {
            string gameDir = paths.GameDir!;
            string coreDir = Path.Combine(gameDir, "BepInEx", "core");
            bool bepinexInstalled = File.Exists(Path.Combine(coreDir, "BepInEx.Core.dll")) ||
                                    File.Exists(Path.Combine(coreDir, "BepInEx.Unity.IL2CPP.dll"));
            bool doorstopEnabled = IsDoorstopEnabled(gameDir);

            if (enabledCodeMods.Count > 0 && !bepinexInstalled)
            {
                var fix = new StandaloneAutoFix
                {
                    FixId = "fix_install_baseline",
                    Kind = "deploy_baseline",
                    Label = "安装环境并应用",
                };
                conflicts.Add(new StandaloneConflictRecord
                {
                    Id = "baseline:bepinex_missing",
                    Category = "baseline_security",
                    Severity = "warning",
                    Title = "已启用功能扩展，但尚未安装运行底座",
                    Description = $"当前共有 {enabledCodeMods.Count} 个功能扩展待生效，游戏目录尚未部署运行底座。",
                    Remediation = "点击「保存并重启游戏」或「安装环境并应用」即可自动完成底座部署。",
                    AffectedMods = enabledCodeMods.Select(m => m.Id).ToList(),
                    AutoFix = fix,
                    AutoFixes = new List<StandaloneAutoFix> { fix },
                });
            }
            else if (enabledCodeMods.Count > 0 && bepinexInstalled && !doorstopEnabled)
            {
                var fix = new StandaloneAutoFix
                {
                    FixId = "fix_enable_doorstop",
                    Kind = "deploy_baseline",
                    Label = "恢复扩展加载",
                };
                conflicts.Add(new StandaloneConflictRecord
                {
                    Id = "baseline:doorstop_disabled",
                    Category = "baseline_security",
                    Severity = "warning",
                    Title = "当前处于原版模式（功能扩展未加载）",
                    Description = "先前执行过还原原版操作，当前启动游戏不会加载任何功能扩展。",
                    Remediation = "点击「恢复扩展加载」或「保存并重启游戏」即可重新启用功能扩展。",
                    AffectedMods = enabledCodeMods.Select(m => m.Id).ToList(),
                    AutoFix = fix,
                    AutoFixes = new List<StandaloneAutoFix> { fix },
                });
            }

            if (bepinexInstalled)
            {
                string bepCfgPath = Path.Combine(gameDir, "BepInEx", "config", "BepInEx.cfg");
                if (File.Exists(bepCfgPath))
                {
                    string? consoleEnabled = ReadBepInExCfgValue(bepCfgPath, "Logging.Console", "Enabled");
                    if (string.Equals(consoleEnabled?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                    {
                        var fix = new StandaloneAutoFix
                        {
                            FixId = "disable_bepinex_console",
                            Kind = "set_cfg_value",
                            Label = "禁用启动黑框",
                            File = "BepInEx.cfg",
                            Section = "Logging.Console",
                            Key = "Enabled",
                            Value = "false",
                        };
                        conflicts.Add(new StandaloneConflictRecord
                        {
                            Id = "baseline:bepinex_console_enabled",
                            Category = "baseline_security",
                            Severity = "warning",
                            Title = "BepInEx 启动控制台黑框已开启",
                            Description = "当前 BepInEx.cfg 中 [Logging.Console] Enabled = true，每次启动游戏都会额外弹出命令行黑框窗口（若无需控制台日志调试，建议关闭）。",
                            Remediation = "点击「禁用启动黑框」可将 [Logging.Console] Enabled 设为 false（下次启动游戏生效，不会影响当前运行）。",
                            AffectedMods = new List<string>(),
                            AutoFix = fix,
                            AutoFixes = new List<StandaloneAutoFix> { fix },
                        });
                    }
                }
            }

            string pluginsRoot = Path.Combine(gameDir, "BepInEx", "plugins");
            if (File.Exists(Path.Combine(gameDir, "winhttp.dll")))
            {
                var extraLoaders = new List<string>();
                foreach (string loaderName in new[] { "USERENV.dll", "modprobe.dll", "wastart.exe" })
                {
                    if (File.Exists(Path.Combine(gameDir, loaderName)))
                    {
                        extraLoaders.Add(loaderName);
                    }
                }
                if (extraLoaders.Count > 0)
                {
                    conflicts.Add(new StandaloneConflictRecord
                    {
                        Id = "baseline:multi_loader_conflict",
                        Category = "baseline_security",
                        Severity = "warning",
                        Title = $"检测到多框架引导器共存：{string.Join(" / ", extraLoaders)}",
                        Description = $"游戏根目录同时存在第三方引导文件（{string.Join("、", extraLoaders)}）与标准 Doorstop 引导器 winhttp.dll，多个引导入口并存可能导致 BepInEx 框架重复加载或启动异常。",
                        Remediation = "建议仅保留标准 winhttp.dll 引导方式，将多余的第三方旧版引导文件移出游戏根目录。",
                        AffectedMods = new List<string>(),
                    });
                }
            }

            if (Directory.Exists(pluginsRoot))
            {
                try
                {
                    string[] rootDlls = Directory.GetFiles(pluginsRoot, "*.dll", SearchOption.TopDirectoryOnly);
                    Array.Sort(rootDlls, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
                    foreach (string dllPath in rootDlls)
                    {
                        string fname = Path.GetFileName(dllPath);
                        if (resolvedRules.IsProtectedInternalOrContractDll(dllPath, pluginsRoot))
                        {
                            continue;
                        }
                        string stem = Path.GetFileNameWithoutExtension(fname);
                        var fix = new StandaloneAutoFix
                        {
                            FixId = $"quarantine_dll:{fname.ToLowerInvariant()}",
                            Kind = "quarantine_stray_dll",
                            Label = "归入独立子目录",
                            Filename = fname,
                            TargetSubdir = stem,
                        };
                        conflicts.Add(new StandaloneConflictRecord
                        {
                            Id = $"stray_dll:{fname.ToLowerInvariant()}",
                            Category = "baseline_security",
                            Severity = "warning",
                            Title = $"插件根目录存在散落文件：{fname}",
                            Description = $"{fname} 直接放置在插件根目录且不属于共享契约白名单，容易引发动态库加载污染。",
                            Remediation = $"点击「归入独立子目录」自动将其规整至 BepInEx/plugins/{stem}/。",
                            AffectedMods = new List<string> { $"installed:{stem}" },
                            AutoFix = fix,
                            AutoFixes = new List<StandaloneAutoFix> { fix },
                        });
                    }
                }
                catch
                {
                    // Ignore root plugins scan error
                }
            }
        }

        // ------------------------------------------------------------------
        // Dimension 4: Local Port Collisions & AI settings.json URL Whitespace
        // ------------------------------------------------------------------
        StandaloneAiSettingsSnapshot aiSnap = StandaloneSaveAndAiService.ReadAiSettings(paths);
        if (aiSnap.SettingsExists && aiSnap.UrlHasWhitespace)
        {
            var fix = new StandaloneAutoFix
            {
                FixId = "fix_ai_url_whitespace",
                Kind = "sync_ai_gateway",
                Label = "修复地址空格",
                TrimmedUrl = aiSnap.UrlTrimmed,
            };
            conflicts.Add(new StandaloneConflictRecord
            {
                Id = "ai_url_whitespace",
                Category = "port_ai_config",
                Severity = "error",
                Title = "AI 接口地址包含多余的首尾空格",
                Description = $"检测到游戏 settings.json 中的接口地址为「{aiSnap.Url}」（含首尾空格），会导致游戏对话请求连接失败。",
                Remediation = "点击「修复地址空格」一键清除多余空白字符。",
                AutoFix = fix,
                AutoFixes = new List<StandaloneAutoFix> { fix },
            });
        }

        var portConsumers = new SortedDictionary<int, List<(string Id, string Name)>>();
        foreach (StandaloneModRecord mod in enabledMods)
        {
            foreach (int p in mod.Ports)
            {
                if (!portConsumers.TryGetValue(p, out var list))
                {
                    list = new List<(string, string)>();
                    portConsumers[p] = list;
                }
                list.Add((mod.Id, mod.Name));
            }
        }

        if (!string.IsNullOrWhiteSpace(aiSnap.UrlTrimmed) &&
            Uri.TryCreate(aiSnap.UrlTrimmed, UriKind.Absolute, out Uri? aiUri) &&
            (aiUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
             aiUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) &&
            aiUri.Port > 0)
        {
            if (!portConsumers.TryGetValue(aiUri.Port, out var list))
            {
                list = new List<(string, string)>();
                portConsumers[aiUri.Port] = list;
            }
            list.Add(("ai_gateway", $"本地 AI 网关 ({aiUri.Host}:{aiUri.Port})"));
        }

        foreach (var kv in portConsumers)
        {
            int port = kv.Key;
            List<(string Id, string Name)> consumers = kv.Value;
            if (consumers.Count < 2)
            {
                continue;
            }

            List<string> ids = consumers.Where(c => c.Id != "ai_gateway").Select(c => c.Id).ToList();
            bool hasGateway = consumers.Any(c => c.Id == "ai_gateway");
            StandaloneAutoFix? fix = null;
            if (hasGateway && port != 18765)
            {
                fix = new StandaloneAutoFix
                {
                    FixId = $"fix_gateway_port_collision:{port}",
                    Kind = "sync_ai_gateway",
                    Label = "恢复默认网关端口 (18765)",
                    TrimmedUrl = "http://127.0.0.1:18765/v1",
                };
            }
            else if (ids.Count > 0)
            {
                string lastId = ids[^1];
                string lastName = consumers.Last(c => c.Id == lastId).Name;
                fix = new StandaloneAutoFix
                {
                    FixId = $"disable_port_mod:{lastId}",
                    Kind = "disable_mod",
                    Label = $"停用 {lastName}",
                    ModId = lastId,
                    DisableModIds = new List<string> { lastId },
                };
            }

            conflicts.Add(new StandaloneConflictRecord
            {
                Id = $"port:{port}",
                Category = "port_ai_config",
                Severity = "error",
                Title = $"本地端口占用冲突：{port}",
                Description = $"以下服务或扩展均配置了同一本地端口 {port}：{string.Join("、", consumers.Select(c => c.Name))}，同时运行将导致端口绑定失败或请求错乱。",
                Remediation = "请将其中一方调整至空闲端口（避开 18765 / 8848 / 8892 / 8893）。",
                AffectedMods = ids,
                AutoFix = fix,
                AutoFixes = fix != null ? new List<StandaloneAutoFix> { fix } : new List<StandaloneAutoFix>(),
            });
        }

        foreach (var kv in portConsumers)
        {
            int port = kv.Key;
            List<(string Id, string Name)> consumers = kv.Value;
            if (consumers.Count >= 2)
            {
                continue;
            }
            foreach (ReservedPortRangeRule rrange in resolvedRules.ReservedPortRanges)
            {
                if (port >= rrange.Start && port <= rrange.End)
                {
                    var (cid, cname) = consumers[0];
                    if (!cname.Contains("agent", StringComparison.OrdinalIgnoreCase) &&
                        !cname.Contains("memory", StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new StandaloneConflictRecord
                        {
                            Id = $"port_range:{port}",
                            Category = "port_ai_config",
                            Severity = "info",
                            Title = $"端口 {port} 位于常用本地服务段 ({rrange.Start}-{rrange.End})",
                            Description = $"{cname} 使用了端口 {port}，位于 {rrange.Label} 内。",
                            Remediation = "若同时运行外部本地记忆服务，请留意端口自动顺延情况。",
                            AffectedMods = cid != "ai_gateway" ? new List<string> { cid } : new List<string>(),
                        });
                    }
                }
            }
        }

        conflicts.Sort((a, b) =>
        {
            int c = SeverityRank(a.Severity).CompareTo(SeverityRank(b.Severity));
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Category, b.Category);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        });
        return conflicts;
    }

    public static List<StandaloneConflictRecord> GetActionableConflicts(
        IReadOnlyList<StandaloneConflictRecord> conflicts)
    {
        return conflicts
            .Where(c => !c.IsBenignOverlap && !c.Severity.Equals("info", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static bool ExecuteAutoFix(
        StandalonePaths paths,
        StandaloneAutoFix fix,
        out string message,
        bool gameCurrentlyRunning = false)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);

        if (fix.Kind.Equals("set_cfg_value", StringComparison.OrdinalIgnoreCase))
        {
            string? cfgDir = paths.BepInExConfigDir;
            string cleanFile = Path.GetFileName(fix.File.Trim());
            if (string.IsNullOrWhiteSpace(cfgDir) ||
                string.IsNullOrWhiteSpace(cleanFile) ||
                !SafeCfgNameRegex.IsMatch(cleanFile))
            {
                message = "非法的配置文件路径";
                return false;
            }

            string targetCfg = FindCfgCaseInsensitive(cfgDir!, cleanFile) ?? Path.Combine(cfgDir!, cleanFile);
            if (LosslessUpdateOrInsertCfgValue(targetCfg, fix.Section, fix.Key, fix.Value))
            {
                if (fix.FixId.Equals("disable_bepinex_console", StringComparison.OrdinalIgnoreCase) ||
                    (Path.GetFileName(targetCfg).Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase) &&
                     fix.Section.Equals("Logging.Console", StringComparison.OrdinalIgnoreCase) &&
                     fix.Key.Equals("Enabled", StringComparison.OrdinalIgnoreCase) &&
                     fix.Value.Equals("false", StringComparison.OrdinalIgnoreCase)))
                {
                    message = "已禁用 BepInEx 启动黑框配置（下次启动游戏生效，不影响当前运行）。";
                }
                else
                {
                    message = $"已将 {Path.GetFileName(targetCfg)} 中 [{fix.Section}] {fix.Key} 更新为 {fix.Value}。";
                }
                return true;
            }
            message = $"未能更新配置文件 {cleanFile}";
            return false;
        }

        if (fix.Kind.Equals("quarantine_stray_dll", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(paths.GameDir))
            {
                message = "未找到有效的游戏目录";
                return false;
            }

            string fname = Path.GetFileName(fix.Filename.Trim());
            if (string.IsNullOrWhiteSpace(fname) || fname != fix.Filename.Trim() || rules.IsSharedContract(fname))
            {
                message = $"无法移动受保护的文件：{fname}";
                return false;
            }

            string pluginsRoot = Path.GetFullPath(Path.Combine(paths.GameDir!, "BepInEx", "plugins"));
            string srcDll = Path.GetFullPath(Path.Combine(pluginsRoot, fname));
            if (!File.Exists(srcDll) || !string.Equals(Path.GetDirectoryName(srcDll), pluginsRoot, StringComparison.OrdinalIgnoreCase))
            {
                message = $"未在插件根目录找到散落文件：{fname}";
                return false;
            }

            string subdir = string.IsNullOrWhiteSpace(fix.TargetSubdir)
                ? Path.GetFileNameWithoutExtension(fname)
                : Path.GetFileName(fix.TargetSubdir.Trim());
            if (string.IsNullOrWhiteSpace(subdir) || subdir.Contains(".."))
            {
                message = "非法目标子目录名称";
                return false;
            }

            string destDir = Path.GetFullPath(Path.Combine(pluginsRoot, subdir));
            if (!destDir.StartsWith(pluginsRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            {
                message = "目标路径越界拦截";
                return false;
            }

            try
            {
                Directory.CreateDirectory(destDir);
                File.Move(srcDll, Path.Combine(destDir, fname), overwrite: true);
                message = $"已将 {fname} 规整至独立子目录 BepInEx/plugins/{subdir}/。";
                return true;
            }
            catch (IOException)
            {
                AppendPendingOperation(paths, new JsonObject
                {
                    ["op"] = "quarantine_stray_dll",
                    ["filename"] = fname,
                    ["target_subdir"] = subdir,
                });
                message = $"文件当前正在被游戏占用，已加入重启规整队列（重启后自动移入 BepInEx/plugins/{subdir}/）。";
                return true;
            }
        }

        if (fix.Kind.Equals("sync_ai_gateway", StringComparison.OrdinalIgnoreCase))
        {
            string trimmed = string.IsNullOrWhiteSpace(fix.TrimmedUrl)
                ? "http://127.0.0.1:18765/v1"
                : fix.TrimmedUrl.Trim();
            StandaloneAiSettingsSnapshot updated = StandaloneSaveAndAiService.UpdateAiSettings(
                paths,
                url: trimmed,
                mode: 1,
                trimUrl: true);
            if (string.IsNullOrEmpty(updated.Error))
            {
                message = $"已修正 settings.json 接口地址为 {trimmed}。";
                return true;
            }
            message = updated.Error!;
            return false;
        }

        if (fix.Kind.Equals("enable_mod", StringComparison.OrdinalIgnoreCase))
        {
            string modId = !string.IsNullOrWhiteSpace(fix.ModId)
                ? fix.ModId.Trim()
                : (fix.Params.TryGetValue("mod_id", out string? pMid) ? pMid.Trim() : "");
            if (string.IsNullOrEmpty(modId))
            {
                message = "未指定需要启用的前置模组标识";
                return false;
            }

            JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
            if (state["enabled_mods"] is not JsonObject em)
            {
                em = new JsonObject();
                state["enabled_mods"] = em;
            }
            em[modId] = true;
            StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

            List<StandaloneModRecord> mods = StandaloneModScanner.ScanAllMods(paths, state, rules);
            StandaloneModRecord? modObj = mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.Ordinal));
            if (gameCurrentlyRunning)
            {
                AppendPendingOperation(paths, new JsonObject
                {
                    ["op"] = "set_mod_enabled",
                    ["mod_id"] = modId,
                    ["enabled"] = true,
                    ["mod_type"] = modObj?.ModType ?? "",
                    ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(modObj?.PluginDirs ?? new List<string>()),
                    ["source_path"] = modObj?.SourcePath ?? "",
                });
                message = $"已将前置模组（{modObj?.Name ?? modId}）加入启用队列，保存并重启游戏后生效。";
                return true;
            }

            if (!string.IsNullOrWhiteSpace(paths.GameDir) && modObj != null)
            {
                if (modObj.IsCodeMod)
                {
                    StandaloneFullDeployer.ToggleInstalledPluginDlls(paths.GameDir!, modObj, enable: true, rules);
                }
                else if (modObj.IsNativeUgc && !string.IsNullOrWhiteSpace(modObj.SourcePath))
                {
                    StandaloneFullDeployer.EnableUgcPackOnDisk(modObj.SourcePath);
                }
            }
            message = $"已启用前置模组（{modObj?.Name ?? modId}）。";
            return true;
        }

        if (fix.Kind.Equals("subscribe_workshop", StringComparison.OrdinalIgnoreCase))
        {
            string wid = fix.Params.TryGetValue("workshop_id", out string? rawWid) ? rawWid.Trim() : "";
            if (string.IsNullOrEmpty(wid) || !wid.All(char.IsDigit))
            {
                message = "无效的工坊条目 ID，无法发起订阅。";
                return false;
            }
            string url = $"https://steamcommunity.com/sharedfiles/filedetails/?id={wid}";
            message = $"请前往 Steam 创意工坊订阅前置条目 {wid}（{url}）。";
            return true;
        }

        if (fix.Kind.Equals("disable_mod", StringComparison.OrdinalIgnoreCase))
        {
            var toDisable = new List<string>(fix.DisableModIds);
            if (toDisable.Count == 0 && !string.IsNullOrWhiteSpace(fix.ModId))
            {
                toDisable.Add(fix.ModId.Trim());
            }
            if (toDisable.Count == 0)
            {
                message = "未指定需要停用的模组标识";
                return false;
            }

            JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
            if (state["enabled_mods"] is not JsonObject em)
            {
                em = new JsonObject();
                state["enabled_mods"] = em;
            }
            foreach (string mid in toDisable)
            {
                em[mid] = false;
            }
            if (!string.IsNullOrWhiteSpace(fix.KeepModId))
            {
                em[fix.KeepModId.Trim()] = true;
            }
            StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

            List<StandaloneModRecord> mods = StandaloneModScanner.ScanAllMods(paths, state, rules);
            if (gameCurrentlyRunning)
            {
                foreach (string mid in toDisable)
                {
                    StandaloneModRecord? modObj = mods.FirstOrDefault(m => m.Id == mid);
                    AppendPendingOperation(paths, new JsonObject
                    {
                        ["op"] = "set_mod_enabled",
                        ["mod_id"] = mid,
                        ["enabled"] = false,
                        ["mod_type"] = modObj?.ModType ?? "",
                        ["plugin_dirs"] = StandaloneJsonHelper.ToJsonArray(modObj?.PluginDirs ?? new List<string>()),
                        ["source_path"] = modObj?.SourcePath ?? "",
                    });
                }
                message = $"已将冲突模组（{string.Join(", ", toDisable)}）加入停用队列，重启游戏后生效。";
                return true;
            }

            if (!string.IsNullOrWhiteSpace(paths.GameDir))
            {
                bool touchedUgc = false;
                foreach (string mid in toDisable)
                {
                    StandaloneModRecord? modObj = mods.FirstOrDefault(m => m.Id == mid);
                    if (modObj != null)
                    {
                        if (modObj.IsCodeMod)
                        {
                            StandaloneFullDeployer.ToggleInstalledPluginDlls(paths.GameDir!, modObj, enable: false, rules);
                        }
                        else if (modObj.IsNativeUgc)
                        {
                            if (!string.IsNullOrWhiteSpace(modObj.SourcePath) && Directory.Exists(modObj.SourcePath))
                            {
                                StandaloneFullDeployer.EnableUgcPackOnDisk(modObj.SourcePath);
                            }
                            modObj.Enabled = false;
                            touchedUgc = true;
                        }
                    }
                }
                if (touchedUgc)
                {
                    StandaloneFullDeployer.SynthesizeUgcOverridePack(paths, mods, state);
                }
            }
            message = $"已停用冲突模组（{string.Join(", ", toDisable)}）。";
            return true;
        }

        if (fix.Kind.Equals("deploy_baseline", StringComparison.OrdinalIgnoreCase))
        {
            if (gameCurrentlyRunning)
            {
                AppendPendingOperation(paths, new JsonObject
                {
                    ["op"] = "deploy_baseline",
                });
                message = "已加入启动生效队列，点击底栏保存并重启游戏即可恢复扩展加载。";
                return true;
            }

            StandaloneDeployResult deployRes = StandaloneFullDeployer.DeployMods(
                paths,
                installBepInExIfMissing: true);
            message = deployRes.Message;
            return deployRes.Success;
        }

        if (fix.Kind.Equals("disable_dll_file", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(paths.GameDir) || string.IsNullOrWhiteSpace(fix.Filename))
            {
                message = "未定位到待停用的插件文件。";
                return false;
            }
            string rel = fix.Filename.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (rel.Contains(".."))
            {
                message = "非法插件相对路径。";
                return false;
            }
            string pluginsRoot = Path.GetFullPath(Path.Combine(paths.GameDir!, "BepInEx", "plugins"));
            string targetDll = Path.GetFullPath(Path.Combine(pluginsRoot, rel));
            if (!targetDll.StartsWith(pluginsRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
                rules.IsProtectedInternalOrContractDll(targetDll, pluginsRoot))
            {
                message = "受保护文件不可停用。";
                return false;
            }
            if (!File.Exists(targetDll))
            {
                message = "旧版插件文件已停用或不存在。";
                return true;
            }
            try
            {
                File.Move(targetDll, targetDll + ".disabled", overwrite: true);
                message = $"已停用旧版残留插件 {Path.GetFileName(targetDll)}（重启游戏后完全卸载内存实例）。";
                return true;
            }
            catch (IOException)
            {
                AppendPendingOperation(paths, new JsonObject
                {
                    ["op"] = "disable_plugin_dir",
                    ["plugin_dir"] = Path.GetFileNameWithoutExtension(targetDll),
                });
                message = $"已将 {Path.GetFileName(targetDll)} 加入重启停用队列。";
                return true;
            }
        }

        if (fix.Kind.Equals("clean_interop", StringComparison.OrdinalIgnoreCase))
        {
            AppendPendingOperation(paths, new JsonObject
            {
                ["op"] = "clean_interop",
            });
            message = "已标记刷新运行缓存，重启游戏时将自动校验并更新缓存。";
            return true;
        }

        message = "请在对应面板中完成后续操作。";
        return false;
    }

    public static bool LosslessUpdateOrInsertCfgValue(string cfgPath, string section, string key, string newValue)
    {
        if (string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string secTrim = section.Trim();
        string keyTrim = key.Trim();

        bool hasBom = false;
        string newline = "\r\n";
        bool trailingNewline = true;
        string[] lines = Array.Empty<string>();

        if (File.Exists(cfgPath))
        {
            byte[] raw = File.ReadAllBytes(cfgPath);
            hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            newline = ContainsCrLf(raw) ? "\r\n" : "\n";
            string text = StandaloneJsonHelper.DecodeTextBytes(raw);
            trailingNewline = text.EndsWith("\n", StringComparison.Ordinal);
            lines = text.Replace("\r\n", "\n").Split('\n');
            if (trailingNewline && lines.Length > 0 && lines[^1].Length == 0)
            {
                lines = lines[..^1];
            }
        }

        string currentSection = "";
        bool sawSection = false;
        bool updated = false;
        var outLines = new List<string>(lines.Length + 4);

        void FlushMissingBeforeNextSection()
        {
            if (sawSection && !updated && currentSection.Equals(secTrim, StringComparison.OrdinalIgnoreCase))
            {
                int insertIdx = outLines.Count;
                while (insertIdx > 0 && string.IsNullOrWhiteSpace(outLines[insertIdx - 1]))
                {
                    insertIdx--;
                }
                outLines.Insert(insertIdx, string.IsNullOrEmpty(newValue) ? $"{keyTrim} =" : $"{keyTrim} = {newValue}");
                updated = true;
            }
        }

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                FlushMissingBeforeNextSection();
                currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                if (currentSection.Equals(secTrim, StringComparison.OrdinalIgnoreCase))
                {
                    sawSection = true;
                }
                outLines.Add(line);
                continue;
            }

            if (!updated &&
                (currentSection.Equals(secTrim, StringComparison.OrdinalIgnoreCase) ||
                 (string.IsNullOrEmpty(currentSection) && secTrim.Equals("General", StringComparison.OrdinalIgnoreCase))) &&
                !trimmed.StartsWith("#", StringComparison.Ordinal) &&
                !trimmed.StartsWith(";", StringComparison.Ordinal))
            {
                int eqIdx = line.IndexOf('=');
                if (eqIdx > 0)
                {
                    string lhs = line.Substring(0, eqIdx);
                    if (lhs.Trim().Equals(keyTrim, StringComparison.OrdinalIgnoreCase))
                    {
                        outLines.Add(string.IsNullOrEmpty(newValue) ? $"{lhs.TrimEnd()} =" : $"{lhs.TrimEnd()} = {newValue}");
                        updated = true;
                        continue;
                    }
                }
            }

            outLines.Add(line);
        }

        FlushMissingBeforeNextSection();

        if (!updated)
        {
            if (outLines.Count > 0 && !string.IsNullOrWhiteSpace(outLines[^1]))
            {
                outLines.Add("");
            }
            outLines.Add($"[{secTrim}]");
            outLines.Add(string.IsNullOrEmpty(newValue) ? $"{keyTrim} =" : $"{keyTrim} = {newValue}");
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(cfgPath));
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string joined = string.Join(newline, outLines) + (trailingNewline ? newline : "");
        Encoding enc = hasBom ? Utf8WithBom : Utf8NoBom;
        string tmp = cfgPath + ".tmp";
        File.WriteAllText(tmp, joined, enc);
        File.Move(tmp, cfgPath, overwrite: true);
        return true;
    }

    internal static string? ReadBepInExCfgValue(string cfgPath, string section, string key)
    {
        if (!File.Exists(cfgPath))
        {
            return null;
        }
        string currentSection = "";
        try
        {
            string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(cfgPath));
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
                {
                    continue;
                }
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                {
                    currentSection = line.Substring(1, line.Length - 2).Trim();
                    continue;
                }
                if (currentSection.Equals(section, StringComparison.OrdinalIgnoreCase))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Substring(eq + 1).Trim();
                    }
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    internal static bool IsDoorstopEnabled(string gameDir)
    {
        if (!File.Exists(Path.Combine(gameDir, "winhttp.dll")))
        {
            return false;
        }
        string iniPath = Path.Combine(gameDir, "doorstop_config.ini");
        if (!File.Exists(iniPath))
        {
            return false;
        }
        try
        {
            bool inGeneral = false;
            string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(iniPath));
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
                {
                    continue;
                }
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                {
                    inGeneral = line.Substring(1, line.Length - 2).Trim().Equals("general", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inGeneral)
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim().Equals("enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = line.Substring(eq + 1).Trim();
                        return val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                               val == "1" ||
                               val.Equals("yes", StringComparison.OrdinalIgnoreCase);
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

    private static void AppendPendingOperation(StandalonePaths paths, JsonObject opObj)
    {
        var targets = new List<string> { paths.EffectivePendingOpsPath };
        if (!string.IsNullOrWhiteSpace(paths.BepInExConfigDir))
        {
            string mirror = Path.Combine(paths.BepInExConfigDir!, "FanChenModManager.pending_ops.json");
            if (!targets.Contains(mirror, StringComparer.OrdinalIgnoreCase))
            {
                targets.Add(mirror);
            }
        }

        JsonObject? existing = StandaloneJsonHelper.TryParseJsonObjectFile(targets[0])
                               ?? (targets.Count > 1 ? StandaloneJsonHelper.TryParseJsonObjectFile(targets[1]) : null);

        JsonArray opsArr = existing?["operations"] is JsonArray arr
            ? (JsonArray)JsonNode.Parse(arr.ToJsonString())!
            : new JsonArray();
        opsArr.Add(JsonNode.Parse(opObj.ToJsonString()));

        var payload = new JsonObject
        {
            ["schema_version"] = 2,
            ["created_at"] = StandaloneJsonHelper.NowIsoUtc(),
            ["source"] = "csharp_standalone_autofix",
            ["reason"] = "autofix_deferred",
            ["operations"] = opsArr,
        };

        foreach (string t in targets)
        {
            try
            {
                StandaloneJsonHelper.AtomicWriteJson(t, payload);
            }
            catch
            {
                // Best effort mirror write
            }
        }
    }

    private static string? FindCfgCaseInsensitive(string configDir, string fileName)
    {
        string direct = Path.Combine(configDir, fileName);
        if (File.Exists(direct))
        {
            return direct;
        }
        try
        {
            foreach (string f in Directory.GetFiles(configDir, "*.cfg"))
            {
                if (Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static bool ModMatchesKeywords(StandaloneModRecord mod, string? ruleId, IReadOnlyList<string> keywords)
    {
        if (!string.IsNullOrWhiteSpace(ruleId) &&
            !string.IsNullOrWhiteSpace(mod.RuleId) &&
            mod.RuleId!.Equals(ruleId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var haystacks = new List<string>
        {
            mod.Id,
            mod.Name,
            mod.WorkshopId ?? "",
            mod.RuleId ?? "",
        };
        haystacks.AddRange(mod.PluginDirs);
        haystacks.AddRange(mod.DllFiles);

        foreach (string kw in keywords)
        {
            if (string.IsNullOrWhiteSpace(kw))
            {
                continue;
            }
            if (haystacks.Any(h => h.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ModMatchesTrigger(StandaloneModRecord mod, IReadOnlyList<string> triggers)
    {
        var exactSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            mod.Id,
            mod.WorkshopId ?? "",
            mod.RuleId ?? "",
        };
        foreach (string p in mod.PluginDirs)
        {
            exactSet.Add(p);
        }

        foreach (string trig in triggers)
        {
            if (!string.IsNullOrWhiteSpace(trig) &&
                (exactSet.Contains(trig) || mod.Name.Contains(trig, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class HotkeyCfgMatch
    {
        public StandaloneModRecord Mod { get; init; } = null!;
        public string CfgFile { get; init; } = "";
        public string CfgSection { get; init; } = "";
        public string CfgKey { get; init; } = "";
        public int PriorityTier { get; init; }
    }

    private static bool IsHotkeyLikeKeyName(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }
        string k = key.Trim();
        return k.Contains("hotkey", StringComparison.OrdinalIgnoreCase) ||
               k.Contains("shortcut", StringComparison.OrdinalIgnoreCase) ||
               k.Contains("keybind", StringComparison.OrdinalIgnoreCase) ||
               k.EndsWith("key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValueMatchesHotkeyToken(string value, string targetHotkey)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(targetHotkey))
        {
            return false;
        }
        string trimmed = value.Trim();
        if (trimmed.Equals(targetHotkey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string[] tokens = trimmed.Split(new[] { '+', ',', ' ', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string tok in tokens)
        {
            if (tok.Trim().Equals(targetHotkey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static List<string> ResolveModCfgPathsOnDisk(string? configDir, StandaloneModRecord mod)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(configDir) || !Directory.Exists(configDir))
        {
            return results;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddIfFound(string? fname)
        {
            if (string.IsNullOrWhiteSpace(fname))
            {
                return;
            }
            string? hit = FindCfgCaseInsensitive(configDir!, fname!);
            if (!string.IsNullOrEmpty(hit) && seen.Add(hit!))
            {
                results.Add(hit!);
            }
        }

        foreach (string cf in mod.CfgFiles)
        {
            AddIfFound(cf);
        }
        if (!string.IsNullOrWhiteSpace(mod.BepInExGuid))
        {
            AddIfFound($"{mod.BepInExGuid}.cfg");
        }

        try
        {
            var matchTokens = new List<string>();
            matchTokens.AddRange(mod.PluginDirs);
            if (!string.IsNullOrWhiteSpace(mod.RuleId))
            {
                matchTokens.Add(mod.RuleId!);
            }
            foreach (string dll in mod.DllFiles)
            {
                string stem = Path.GetFileNameWithoutExtension(StandaloneNpcAndRulesDb.StripDisabledSuffix(dll));
                if (!string.IsNullOrWhiteSpace(stem))
                {
                    matchTokens.Add(stem);
                }
            }

            foreach (string path in Directory.GetFiles(configDir!, "*.cfg"))
            {
                string fname = Path.GetFileName(path);
                if (fname.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase) ||
                    fname.Equals("com.fanchen.modmanager.ingame.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string stem = Path.GetFileNameWithoutExtension(fname);
                if (matchTokens.Any(tok => !string.IsNullOrWhiteSpace(tok) &&
                    (stem.Equals(tok, StringComparison.OrdinalIgnoreCase) ||
                     stem.Contains(tok, StringComparison.OrdinalIgnoreCase))))
                {
                    if (seen.Add(path))
                    {
                        results.Add(path);
                    }
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failure
        }

        return results;
    }

    private static bool IsHotkeyExplicitlyReboundAwayInCfg(string? configDir, StandaloneModRecord mod, string targetHotkey)
    {
        List<string> cfgPaths = ResolveModCfgPathsOnDisk(configDir, mod);
        if (cfgPaths.Count == 0)
        {
            return false;
        }

        bool sawAnyHotkeyKey = false;
        bool sawTargetHotkey = false;

        foreach (string cfgPath in cfgPaths)
        {
            try
            {
                string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(cfgPath));
                foreach (string rawLine in text.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal) || line.StartsWith("[", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (IsHotkeyLikeKeyName(k))
                    {
                        sawAnyHotkeyKey = true;
                        if (ValueMatchesHotkeyToken(v, targetHotkey))
                        {
                            sawTargetHotkey = true;
                        }
                    }
                    else if (ValueMatchesHotkeyToken(v, targetHotkey))
                    {
                        sawTargetHotkey = true;
                    }
                }
            }
            catch
            {
                // Ignore unreadable cfg
            }
        }

        return sawAnyHotkeyKey && !sawTargetHotkey;
    }

    private static HotkeyCfgMatch? LocateHotkeyInModConfigs(
        string? configDir,
        IReadOnlyList<StandaloneModRecord> hkMods,
        string targetHotkey)
    {
        if (string.IsNullOrWhiteSpace(configDir) || !Directory.Exists(configDir))
        {
            return null;
        }

        HotkeyCfgMatch? best = null;

        foreach (StandaloneModRecord mod in hkMods)
        {
            foreach (string cfgPath in ResolveModCfgPathsOnDisk(configDir, mod))
            {
                string cfgName = Path.GetFileName(cfgPath);
                string currentSection = "General";
                try
                {
                    string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(cfgPath));
                    foreach (string rawLine in text.Split('\n'))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                        {
                            currentSection = line.Substring(1, line.Length - 2).Trim();
                            continue;
                        }
                        int eq = line.IndexOf('=');
                        if (eq <= 0)
                        {
                            continue;
                        }
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();

                        bool keyIsHotkey = IsHotkeyLikeKeyName(k);
                        bool valMatchesHk = ValueMatchesHotkeyToken(v, targetHotkey);

                        int tier = 0;
                        if (keyIsHotkey && valMatchesHk)
                        {
                            tier = 1;
                        }
                        else if (valMatchesHk)
                        {
                            tier = 2;
                        }
                        else if (keyIsHotkey && (k.Contains("hotkey", StringComparison.OrdinalIgnoreCase) || k.Contains("shortcut", StringComparison.OrdinalIgnoreCase)))
                        {
                            tier = 3;
                        }

                        if (tier > 0 && (best == null || tier < best.PriorityTier))
                        {
                            best = new HotkeyCfgMatch
                            {
                                Mod = mod,
                                CfgFile = cfgName,
                                CfgSection = currentSection,
                                CfgKey = k,
                                PriorityTier = tier,
                            };
                            if (tier == 1)
                            {
                                return best;
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore malformed cfg
                }
            }
        }

        return best;
    }

    private static bool IsYanLingMod(StandaloneModRecord mod)
    {
        if (string.Equals(mod.Id, "3837637669", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mod.WorkshopId, "3837637669", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mod.RuleId, "YanLing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mod.RuleId, "3837637669", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (mod.PluginDirs.Any(p => p.Equals("YanLing", StringComparison.OrdinalIgnoreCase)) ||
            mod.DllFiles.Any(d => StandaloneNpcAndRulesDb.StripDisabledSuffix(d).Equals("YanLing.dll", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return mod.Name.Contains("言灵", StringComparison.Ordinal);
    }

    private static KnownModRule? ResolveKnownRuleForMod(StandaloneModRecord mod, StandaloneNpcAndRulesDb rules)
    {
        if (!string.IsNullOrWhiteSpace(mod.RuleId) &&
            rules.KnownMods.TryGetValue(mod.RuleId!, out KnownModRule? direct))
        {
            return direct;
        }
        return rules.MatchKnownMod(mod.WorkshopId, mod.PluginDirs, mod.DllFiles, mod.Name);
    }

    private static HashSet<string> CollectActivePluginDllNames(string? gameDir)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            return names;
        }
        string pluginsRoot = Path.Combine(gameDir!, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsRoot))
        {
            return names;
        }
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (string file in Directory.EnumerateFiles(pluginsRoot, "*.dll", opts))
            {
                string fname = Path.GetFileName(file);
                if (!string.IsNullOrWhiteSpace(fname))
                {
                    names.Add(fname);
                }
            }
        }
        catch
        {
            // Ignore inaccessible plugin subfolders
        }
        return names;
    }

    private static bool ModMatchesPrerequisite(StandaloneModRecord candidate, KnownModPrerequisiteRule req)
    {
        if (!string.IsNullOrWhiteSpace(req.WorkshopId))
        {
            string wid = req.WorkshopId.Trim();
            if (string.Equals(candidate.WorkshopId, wid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Id, wid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (!string.IsNullOrWhiteSpace(req.RuleId) &&
            string.Equals(candidate.RuleId, req.RuleId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (req.PluginDirs.Count > 0 &&
            candidate.PluginDirs.Any(pd => req.PluginDirs.Any(rp => rp.Equals(pd, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }
        if (req.DllNames.Count > 0)
        {
            var candDlls = new HashSet<string>(
                candidate.DllFiles.Select(d => StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(d))),
                StringComparer.OrdinalIgnoreCase);
            if (req.DllNames.Any(rd => candDlls.Contains(StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(rd)))))
            {
                return true;
            }
        }
        if (req.Contracts.Count > 0)
        {
            var candProvides = new HashSet<string>(
                candidate.Contracts.Concat(candidate.DllFiles)
                    .Select(d => StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(d))),
                StringComparer.OrdinalIgnoreCase);
            if (req.Contracts.All(rc => candProvides.Contains(StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(rc)))))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPrerequisiteSatisfied(
        KnownModPrerequisiteRule req,
        IReadOnlyList<StandaloneModRecord> enabledMods,
        IReadOnlyList<StandaloneModRecord> activeOrDeployed,
        HashSet<string> diskActivePluginDlls)
    {
        foreach (StandaloneModRecord cand in enabledMods)
        {
            if (ModMatchesPrerequisite(cand, req))
            {
                return true;
            }
        }

        if (req.Contracts.Count > 0)
        {
            var allAvailableDlls = new HashSet<string>(diskActivePluginDlls, StringComparer.OrdinalIgnoreCase);
            foreach (StandaloneModRecord cand in activeOrDeployed)
            {
                if (!cand.Enabled && cand.IsDisabledOnDisk)
                {
                    continue;
                }
                foreach (string c in cand.Contracts.Concat(cand.DllFiles))
                {
                    allAvailableDlls.Add(StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(c)));
                }
            }
            if (req.Contracts.All(rc => allAvailableDlls.Contains(StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(rc)))))
            {
                return true;
            }
        }

        if (req.DllNames.Count > 0 &&
            req.DllNames.All(rd => diskActivePluginDlls.Contains(StandaloneNpcAndRulesDb.StripDisabledSuffix(Path.GetFileName(rd)))))
        {
            return true;
        }

        return false;
    }

    private static StandaloneModRecord? FindDisabledPrerequisiteMod(
        KnownModPrerequisiteRule req,
        IReadOnlyList<StandaloneModRecord> allMods)
    {
        foreach (StandaloneModRecord cand in allMods)
        {
            if (cand.Enabled)
            {
                continue;
            }
            if (ModMatchesPrerequisite(cand, req))
            {
                return cand;
            }
        }
        return null;
    }

    private static int SeverityRank(string severity) =>
        severity.ToLowerInvariant() switch
        {
            "error" => 0,
            "warning" => 1,
            _ => 2,
        };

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
}
