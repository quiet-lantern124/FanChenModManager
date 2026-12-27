using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

/// <summary>
/// Pure C# live disk mod scanner matching Python scanner.py 100%.
/// Scans Workshop, local_mods, AppData/Mods, and BepInEx/plugins in <150ms without Python,
/// including read-only GB18030/UTF-8 ZipArchive inspection and 4-morphology Chinese NPC name resolution.
/// </summary>
public static class StandaloneModScanner
{
    private static readonly string[] CoverPriority =
    {
        "preview.jpg", "preview.png", "preview.webp", "preview.jpeg",
        "cover.png", "cover.jpg", "cover.jpeg", "cover.webp",
        "icon.png", "icon.jpg", "icon.webp",
    };

    private static readonly string[] PortraitPriority =
    {
        "cover.png", "cover.jpg", "cover.jpeg", "cover.webp",
        "portrait.jpg", "portrait.png", "portrait.jpeg", "portrait.webp",
        "preview.png", "preview.jpg", "preview.webp",
    };

    private static readonly string[] ReadmePatterns =
    {
        "安装说明.md",
        "安装说明.txt",
        "使用教程",
        "使用教程.md",
        "使用教程.txt",
        "readme.md",
        "readme.txt",
        "readme",
        "*使用说明*.md",
        "*使用说明*.txt",
        "说明.md",
        "说明.txt",
        "*教程*.md",
        "*教程*.txt",
        "*接入指南*.md",
        "*模型适配说明*",
        "*更新说明*.md",
        "*更新说明*.txt",
        "*更新日志*",
        "third_party_notices.md",
    };

    private static readonly HashSet<string> ReservedWrapperDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bepinex",
        "spaces",
        "a1",
        "dotnet",
        "payload",
    };

    private const string ImportedArchivesDirName = "_imported_archives";
    private const string ExtractingTempPrefix = "_extracting_";

    private static readonly HashSet<string> ManagedOverrideDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "_fanchen_override",
        "__fanchenmergedoverride",
    };

    private static readonly HashSet<string> InternalBridgePluginDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "FanChenModManager.InGame",
        "FanChenModManager.Patcher",
    };

    private static readonly HashSet<string> InternalBridgeDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "FanChenModManager.InGame.dll",
        "FanChenModManager.InGame.dll.disabled",
        "FanChenModManager.InGame.dll.off",
        "FanChenModManager.Patcher.dll",
    };

    private static readonly HashSet<string> InternalBridgeCfgs = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.fanchen.modmanager.ingame.cfg",
    };

    private static readonly HashSet<string> ExcludedReadmeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "component.txt", "changelog.txt", "mod.json", "rules.json",
    };

    private static readonly HashSet<string> ExcludedReadmeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".png", ".jpg", ".jpeg", ".webp", ".mp4", ".wav", ".onnx",
        ".zip", ".bat", ".ps1", ".cfg", ".ini", ".json", ".xml",
    };

    private static readonly Regex RemarkNameRegex = new(@"(新增|测试|主线|支线|路线|备用|废弃|\d+$)", RegexOptions.Compiled);
    private static readonly Regex TargetKeyRegex = new(@"^spaces/[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$", RegexOptions.Compiled);

    private static readonly EnumerationOptions FastRecursiveOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public static List<StandaloneModRecord> ScanAllMods(
        StandalonePaths paths,
        JsonObject? stateObj = null,
        StandaloneNpcAndRulesDb? rules = null)
    {
        StandaloneJsonHelper.EnsureCodePagesRegistered();
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb resolvedRules = rules ?? StandaloneNpcAndRulesDb.Load(paths);
        JsonObject resolvedState = stateObj ?? LoadStateOrDefault(paths);

        var enabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (resolvedState["enabled_mods"] is JsonObject emObj)
        {
            foreach (var kv in emObj)
            {
                enabledMap[kv.Key] = StandaloneJsonHelper.GetBool(emObj, kv.Key, false);
            }
        }

        var mods = new List<StandaloneModRecord>();

        // 1. Steam Workshop mods
        if (!string.IsNullOrWhiteSpace(paths.WorkshopDir) && Directory.Exists(paths.WorkshopDir))
        {
            string[] wsDirs;
            try
            {
                wsDirs = Directory.GetDirectories(paths.WorkshopDir!);
                Array.Sort(wsDirs, (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
            }
            catch
            {
                wsDirs = Array.Empty<string>();
            }

            foreach (string modDir in wsDirs)
            {
                string folderName = Path.GetFileName(modDir);
                if (string.IsNullOrWhiteSpace(folderName) ||
                    WorkshopSelfAutoUpdater.IsManagerSelfPackageDirectory(modDir))
                {
                    continue;
                }
                StandaloneModRecord mod = ScanModDirectory(
                    modDir,
                    resolvedRules,
                    modId: folderName,
                    source: "workshop",
                    workshopId: folderName);
                MatchAndEnrichFromRules(mod, resolvedRules);
                mods.Add(mod);
            }
        }

        // 2. Managed local mods (data/local_mods/<slug>), auto-extracting top-level drop-in *.zip archives first
        string localModsRoot = Path.Combine(paths.EffectiveManagerDataDir, "local_mods");
        if (Directory.Exists(localModsRoot))
        {
            AutoExtractLocalModZips(paths);

            string[] localDirs;
            try
            {
                localDirs = Directory.GetDirectories(localModsRoot);
                Array.Sort(localDirs, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            }
            catch
            {
                localDirs = Array.Empty<string>();
            }

            foreach (string ldir in localDirs)
            {
                string slug = Path.GetFileName(ldir);
                if (string.IsNullOrWhiteSpace(slug) ||
                    slug.Equals(ImportedArchivesDirName, StringComparison.OrdinalIgnoreCase) ||
                    slug.StartsWith(ExtractingTempPrefix, StringComparison.OrdinalIgnoreCase) ||
                    slug.StartsWith(".", StringComparison.Ordinal) ||
                    WorkshopSelfAutoUpdater.IsManagerSelfPackageDirectory(ldir))
                {
                    continue;
                }
                StandaloneModRecord mod = ScanModDirectory(
                    ldir,
                    resolvedRules,
                    modId: $"local:{slug}",
                    source: "local",
                    workshopId: null);
                MatchAndEnrichFromRules(mod, resolvedRules);
                mods.Add(mod);
            }
        }

        // 3. User-placed AppData/Mods packs (strictly skipping _fanchen_override & _fanchen_*)
        if (!string.IsNullOrWhiteSpace(paths.AppDataDir))
        {
            string appDataModsRoot = Path.Combine(paths.AppDataDir!, "Mods");
            if (Directory.Exists(appDataModsRoot))
            {
                string[] appDirs;
                try
                {
                    appDirs = Directory.GetDirectories(appDataModsRoot);
                    Array.Sort(appDirs, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
                }
                catch
                {
                    appDirs = Array.Empty<string>();
                }

                foreach (string adir in appDirs)
                {
                    string folder = Path.GetFileName(adir);
                    if (string.IsNullOrWhiteSpace(folder) ||
                        ManagedOverrideDirs.Contains(folder) ||
                        folder.StartsWith("_fanchen_", StringComparison.OrdinalIgnoreCase) ||
                        WorkshopSelfAutoUpdater.IsManagerSelfPackageDirectory(adir))
                    {
                        continue;
                    }
                    StandaloneModRecord mod = ScanModDirectory(
                        adir,
                        resolvedRules,
                        modId: $"appdata:{folder}",
                        source: "local",
                        workshopId: null);
                    if (mod.ModType.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    MatchAndEnrichFromRules(mod, resolvedRules);
                    mods.Add(mod);
                }
            }
        }

        // 4. Reconcile installed BepInEx/plugins/ (strictly excluding FanChenModManager.InGame & contracts)
        List<StandaloneModRecord> extraInstalled = ScanInstalledPlugins(paths, mods, resolvedRules);
        mods.AddRange(extraInstalled);

        // 5. Apply persisted enabled state & reconcile native_ugc Deployed against native_registry_prefs / disabled_ugc_mods
        var manifestDisabledNativeIds = new HashSet<string>(StringComparer.Ordinal);
        JsonObject? manifestObj = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveManifestPath);
        if (manifestObj?["native_registry_prefs"] is JsonObject nrp &&
            nrp["disabled_packages_v1"] is JsonArray disArr)
        {
            foreach (string nid in StandaloneJsonHelper.ReadStringList(disArr))
            {
                manifestDisabledNativeIds.Add(nid);
            }
        }
        if (manifestObj?["disabled_ugc_mods"] is JsonObject disUgcObj)
        {
            foreach (var kv in disUgcObj)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    manifestDisabledNativeIds.Add(kv.Key);
                }
                string? val = StandaloneJsonHelper.GetString(disUgcObj, kv.Key);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    manifestDisabledNativeIds.Add(val!.Trim());
                }
            }
        }

        foreach (StandaloneModRecord mod in mods)
        {
            mod.CategoryLabel = CategoryLabelForMod(mod);
            if (mod.IsNativeUgc)
            {
                string effectiveNativeId = !string.IsNullOrWhiteSpace(mod.NativeModId) ? mod.NativeModId : mod.Id;
                bool disabledInManifest = manifestDisabledNativeIds.Contains(effectiveNativeId) ||
                                          manifestDisabledNativeIds.Contains(mod.Id);
                mod.Deployed = !mod.IsUgcDisabledOnDisk && !disabledInManifest;
            }

            if (enabledMap.TryGetValue(mod.Id, out bool explicitEnabled))
            {
                mod.Enabled = explicitEnabled;
            }
            else if (mod.IsNativeUgc)
            {
                mod.Enabled = mod.Deployed;
            }
            else
            {
                mod.Enabled = mod.Deployed;
            }
        }

        // 6. Enrich UGC NPC Chinese names, portraits, summaries, priority & winners
        EnrichUgcNpcsAndSummaries(mods, paths, resolvedRules);
        ComputeUgcOverlaps(mods, resolvedState);

        // 7. Populate .cfg associations, cover files, & companion actions
        PopulateCfgCoverAndCompanions(mods, paths, resolvedRules);

        // 7b. Enrich Workshop mods from persistent workshop_meta_cache.json (full title with version, author nickname, remote cover_url)
        EnrichModsFromWorkshopMetaCache(mods, paths);

        // 8. Mark per-mod dirty status & M2 requires_full_deploy flag
        foreach (StandaloneModRecord mod in mods)
        {
            if (mod.IsCodeMod)
            {
                mod.Dirty = mod.Enabled != mod.Deployed;
                mod.RequiresFullDeploy = (!mod.Deployed) && (!mod.IsDisabledOnDisk);
            }
            else if (mod.IsNativeUgc)
            {
                mod.Dirty = mod.Enabled != mod.Deployed;
                mod.RequiresFullDeploy = false;
            }
            else
            {
                mod.Dirty = false;
                mod.RequiresFullDeploy = false;
            }
        }

        return mods;
    }

    public static StandaloneFullScanSnapshot ScanFullCatalogSnapshot(
        StandalonePaths paths,
        JsonObject? stateObj = null,
        StandaloneNpcAndRulesDb? rules = null)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb resolvedRules = rules ?? StandaloneNpcAndRulesDb.Load(paths);
        JsonObject resolvedState = stateObj ?? LoadStateOrDefault(paths);

        List<StandaloneModRecord> mods = ScanAllMods(paths, resolvedState, resolvedRules);
        StandaloneUgcOverlapsResult overlaps = ComputeUgcOverlaps(mods, resolvedState);
        List<StandaloneConflictRecord> conflicts = StandaloneConflictEngine.AnalyzeConflicts(mods, paths, resolvedRules);
        List<StandaloneProfileRecord> profiles = ReadProfilesFromState(resolvedState);

        var reasons = new List<string>();
        foreach (StandaloneModRecord m in mods)
        {
            if ((m.IsCodeMod || m.IsNativeUgc) && m.Dirty)
            {
                string word = m.Enabled ? "启用" : "停用";
                reasons.Add($"待{word}「{m.Name}」");
            }
        }

        return new StandaloneFullScanSnapshot
        {
            ActiveProfile = StandaloneJsonHelper.GetString(resolvedState, "active_profile") ?? "默认方案",
            InGameUiEnabled = StandaloneJsonHelper.GetBool(resolvedState, "enable_ingame_ui", true),
            Profiles = profiles,
            Mods = mods,
            UgcOverlaps = overlaps,
            Conflicts = conflicts,
            IsDirty = reasons.Count > 0,
            PendingCount = reasons.Count,
            DirtyReasons = reasons,
        };
    }

    public static StandaloneUgcOverlapsResult ComputeUgcOverlaps(
        IReadOnlyList<StandaloneModRecord> mods,
        JsonObject? stateObj = null)
    {
        var savedPriority = new List<string>();
        var savedOverrides = new Dictionary<string, string>(StringComparer.Ordinal);

        if (stateObj != null)
        {
            savedPriority = StandaloneJsonHelper.ReadStringList(stateObj["ugc_priority"]);
            JsonObject? rawOv = (stateObj["ugc_winners"] as JsonObject) ?? (stateObj["per_npc_overrides"] as JsonObject);
            if (rawOv != null)
            {
                foreach (var kv in rawOv)
                {
                    string key = kv.Key.Replace('\\', '/').Trim('/');
                    string? val = StandaloneJsonHelper.GetString(rawOv, kv.Key);
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
                    {
                        savedOverrides[key] = val!.Trim();
                    }
                }
            }
        }

        List<StandaloneModRecord> ugcMods = mods.Where(m => m.IsNativeUgc).ToList();
        Dictionary<string, StandaloneModRecord> ugcById = ugcMods.ToDictionary(m => m.Id, StringComparer.Ordinal);

        var priorityOrder = new List<string>();
        foreach (string mid in savedPriority)
        {
            if (ugcById.ContainsKey(mid) && !priorityOrder.Contains(mid, StringComparer.Ordinal))
            {
                priorityOrder.Add(mid);
            }
        }
        foreach (StandaloneModRecord m in ugcMods)
        {
            if (!priorityOrder.Contains(m.Id, StringComparer.Ordinal))
            {
                priorityOrder.Add(m.Id);
            }
        }

        var rankMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < priorityOrder.Count; i++)
        {
            rankMap[priorityOrder[i]] = i;
        }
        foreach (StandaloneModRecord m in ugcMods)
        {
            m.Priority = rankMap.TryGetValue(m.Id, out int rank) ? rank : 0;
        }

        List<StandaloneModRecord> enabledUgc = ugcMods
            .Where(m => m.Enabled)
            .OrderBy(m => rankMap.TryGetValue(m.Id, out int r) ? r : 999_999)
            .ToList();
        var enabledIds = new HashSet<string>(enabledUgc.Select(m => m.Id), StringComparer.Ordinal);

        var slotCandidates = new SortedDictionary<string, List<(StandaloneModRecord Mod, StandaloneNpcSlotItem Item)>>(StringComparer.Ordinal);
        foreach (StandaloneModRecord mod in enabledUgc)
        {
            Dictionary<string, StandaloneNpcSlotItem> itemByKey = mod.NpcItems
                .GroupBy(it => it.TargetKey, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (string target in mod.UgcTargets)
            {
                string normKey = target.Replace('\\', '/').Trim('/');
                if (!itemByKey.TryGetValue(normKey, out StandaloneNpcSlotItem? item))
                {
                    string[] parts = normKey.Split('/');
                    string spId = parts.Length >= 2 ? parts[1] : "";
                    string npcId = parts.Length >= 3 ? parts[2] : normKey;
                    item = new StandaloneNpcSlotItem
                    {
                        TargetKey = normKey,
                        SpaceId = spId,
                        NpcId = npcId,
                        BaseNpcId = StandaloneNpcAndRulesDb.ExtractBaseNpcId(npcId),
                        DisplayName = npcId,
                        PortraitFile = ResolveNpcPortraitFilePath(mod, normKey),
                    };
                }

                if (!slotCandidates.TryGetValue(normKey, out var list))
                {
                    list = new List<(StandaloneModRecord, StandaloneNpcSlotItem)>();
                    slotCandidates[normKey] = list;
                }
                list.Add((mod, item));
            }
        }

        var effectiveWinners = new Dictionary<string, string>(StringComparer.Ordinal);
        var cleanOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        var overlaps = new List<StandaloneUgcOverlap>();

        foreach (var kv in slotCandidates)
        {
            string targetKey = kv.Key;
            List<(StandaloneModRecord Mod, StandaloneNpcSlotItem Item)> cands = kv.Value;
            var candModIds = new HashSet<string>(cands.Select(c => c.Mod.Id), StringComparer.Ordinal);

            string winnerId;
            string resolutionMode;
            if (savedOverrides.TryGetValue(targetKey, out string? manualId) &&
                enabledIds.Contains(manualId) &&
                candModIds.Contains(manualId))
            {
                winnerId = manualId;
                resolutionMode = "manual_override";
                cleanOverrides[targetKey] = manualId;
            }
            else
            {
                winnerId = cands[0].Mod.Id;
                resolutionMode = "priority_order";
            }

            effectiveWinners[targetKey] = winnerId;

            foreach (var (m, item) in cands)
            {
                item.IsWinner = string.Equals(m.Id, winnerId, StringComparison.Ordinal);
            }

            if (cands.Count >= 2)
            {
                StandaloneNpcSlotItem primaryItem = cands.FirstOrDefault(c => c.Mod.Id == winnerId).Item ?? cands[0].Item;
                StandaloneModRecord winnerMod = ugcById[winnerId];

                var ov = new StandaloneUgcOverlap
                {
                    TargetKey = targetKey,
                    DisplayName = string.IsNullOrWhiteSpace(primaryItem.DisplayName) ? targetKey : primaryItem.DisplayName,
                    Subtitle = primaryItem.Subtitle,
                    SpaceId = primaryItem.SpaceId,
                    NpcId = primaryItem.NpcId,
                    BaseNpcId = primaryItem.BaseNpcId,
                    EffectiveWinnerModId = winnerId,
                    EffectiveWinnerModName = winnerMod.Name,
                    ResolutionMode = resolutionMode,
                };

                foreach (var (m, it) in cands)
                {
                    ov.Candidates.Add(new StandaloneUgcCandidate
                    {
                        ModId = m.Id,
                        ModName = m.Name,
                        Priority = m.Priority,
                        Subtitle = it.Subtitle,
                        PortraitUrl = it.PortraitUrl,
                        PortraitFile = it.PortraitFile ?? ResolveNpcPortraitFilePath(m, targetKey),
                        IsWinner = string.Equals(m.Id, winnerId, StringComparison.Ordinal),
                        HasCustomPersona = it.HasCustomPersona,
                        HasVoice = it.HasVoice,
                    });
                }

                overlaps.Add(ov);
            }
        }

        foreach (StandaloneModRecord mod in ugcMods)
        {
            if (!mod.Enabled)
            {
                foreach (StandaloneNpcSlotItem it in mod.NpcItems)
                {
                    it.IsWinner = false;
                }
            }
        }

        return new StandaloneUgcOverlapsResult
        {
            PriorityOrder = priorityOrder,
            PerNpcOverrides = cleanOverrides,
            EffectiveWinners = effectiveWinners,
            Overlaps = overlaps,
        };
    }

    public static StandaloneReadmeResult ReadModReadme(
        StandalonePaths paths,
        string modId,
        IReadOnlyList<StandaloneModRecord>? mods = null)
    {
        IReadOnlyList<StandaloneModRecord> list = mods ?? ScanAllMods(paths);
        StandaloneModRecord? mod = list.FirstOrDefault(m => string.Equals(m.Id, modId, StringComparison.Ordinal));
        if (mod == null)
        {
            return new StandaloneReadmeResult { Ok = false, ModId = modId };
        }
        return ReadModReadme(mod);
    }

    public static StandaloneReadmeResult ReadModReadme(StandaloneModRecord mod)
    {
        StandaloneJsonHelper.EnsureCodePagesRegistered();
        if (string.IsNullOrWhiteSpace(mod.SourcePath))
        {
            return new StandaloneReadmeResult { Ok = false, ModId = mod.Id };
        }

        if (Directory.Exists(mod.SourcePath))
        {
            string? docPath = FindBestDirectoryReadme(mod.SourcePath);
            if (!string.IsNullOrWhiteSpace(docPath) && File.Exists(docPath))
            {
                try
                {
                    byte[] raw = ReadFirstBytes(docPath!, 524_288);
                    return new StandaloneReadmeResult
                    {
                        Ok = true,
                        ModId = mod.Id,
                        Filename = Path.GetFileName(docPath!),
                        Content = StandaloneJsonHelper.DecodeTextBytes(raw),
                    };
                }
                catch
                {
                    // Fall through to zip inspection
                }
            }
        }

        if (mod.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(mod.ZipPath) &&
            File.Exists(mod.ZipPath))
        {
            string prefix = mod.ZipRootPrefix ?? "";
            try
            {
                using var fs = new FileStream(mod.ZipPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: StandaloneJsonHelper.GetGb18030OrFallback());

                var candidates = new List<(int Rank, int Depth, string NameLow, ZipArchiveEntry Entry, string CleanName)>();
                foreach (ZipArchiveEntry entry in za.Entries)
                {
                    string decoded = StandaloneJsonHelper.NormalizeZipEntryName(entry.FullName);
                    if (string.IsNullOrWhiteSpace(decoded) || decoded.EndsWith("/", StringComparison.Ordinal) || entry.Length > 1_048_576)
                    {
                        continue;
                    }
                    string norm = decoded.TrimStart('/');
                    string rel = (!string.IsNullOrEmpty(prefix) && norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        ? norm.Substring(prefix.Length).TrimStart('/')
                        : norm;
                    int depth = CountChar(rel, '/');
                    if (depth > 1)
                    {
                        continue;
                    }
                    string fname = Path.GetFileName(rel);
                    int? rank = MatchReadmeFilenameRank(fname);
                    if (rank.HasValue)
                    {
                        candidates.Add((rank.Value, depth, fname.ToLowerInvariant(), entry, fname));
                    }
                }

                if (candidates.Count > 0)
                {
                    candidates.Sort((a, b) =>
                    {
                        int c = a.Rank.CompareTo(b.Rank);
                        if (c != 0) return c;
                        c = a.Depth.CompareTo(b.Depth);
                        return c != 0 ? c : string.CompareOrdinal(a.NameLow, b.NameLow);
                    });

                    var best = candidates[0];
                    using Stream entryStream = best.Entry.Open();
                    using var ms = new MemoryStream();
                    byte[] buffer = new byte[16_384];
                    int total = 0;
                    int read;
                    while (total < 524_288 && (read = entryStream.Read(buffer, 0, Math.Min(buffer.Length, 524_288 - total))) > 0)
                    {
                        ms.Write(buffer, 0, read);
                        total += read;
                    }

                    return new StandaloneReadmeResult
                    {
                        Ok = true,
                        ModId = mod.Id,
                        Filename = best.CleanName,
                        Content = StandaloneJsonHelper.DecodeTextBytes(ms.ToArray()),
                    };
                }
            }
            catch
            {
                // Return not found safely
            }
        }

        return new StandaloneReadmeResult { Ok = false, ModId = mod.Id };
    }

    public static string? ResolveModCoverFilePath(StandaloneModRecord mod)
    {
        if (string.IsNullOrWhiteSpace(mod.SourcePath) || !Directory.Exists(mod.SourcePath))
        {
            return null;
        }
        string? img = FindFirstPriorityFile(mod.SourcePath, CoverPriority);
        if (img == null && !string.IsNullOrWhiteSpace(mod.MirrorRoot))
        {
            img = FindFirstPriorityFile(Path.Combine(mod.SourcePath, mod.MirrorRoot!), CoverPriority);
        }
        if (img == null && mod.IsNativeUgc)
        {
            (_, string? spacesDir, _) = LocateUgcManifestAndSpaces(mod.SourcePath);
            foreach (var (_, _, slotDir) in ScanUgcRawSlots(spacesDir))
            {
                img = FindFirstPriorityFile(slotDir, PortraitPriority);
                if (img != null)
                {
                    break;
                }
            }
        }
        return img != null ? Path.GetFullPath(img) : null;
    }

    public static string? ResolveNpcPortraitFilePath(StandaloneModRecord mod, string targetKey)
    {
        if (string.IsNullOrWhiteSpace(mod.SourcePath) ||
            !TargetKeyRegex.IsMatch(targetKey) ||
            !Directory.Exists(mod.SourcePath))
        {
            return null;
        }
        (_, string? spacesDir, _) = LocateUgcManifestAndSpaces(mod.SourcePath);
        if (string.IsNullOrWhiteSpace(spacesDir) || !Directory.Exists(spacesDir))
        {
            return null;
        }
        string[] parts = targetKey.Split('/');
        if (parts.Length != 3)
        {
            return null;
        }
        string slotDir = Path.Combine(spacesDir!, parts[1], parts[2]);
        string? img = FindFirstPriorityFile(slotDir, PortraitPriority);
        return img != null ? Path.GetFullPath(img) : null;
    }

    public static byte[]? TryReadModCoverBytes(StandaloneModRecord mod)
    {
        string? diskCover = mod.CoverFile ?? ResolveModCoverFilePath(mod);
        if (!string.IsNullOrWhiteSpace(diskCover) && File.Exists(diskCover))
        {
            try
            {
                return File.ReadAllBytes(diskCover!);
            }
            catch
            {
                return null;
            }
        }

        if (mod.ModType.Equals("bepinex_zip", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(mod.ZipPath) &&
            File.Exists(mod.ZipPath))
        {
            string prefix = mod.ZipRootPrefix ?? "";
            var rankMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < CoverPriority.Length; i++)
            {
                rankMap[CoverPriority[i]] = i;
            }

            try
            {
                using var fs = new FileStream(mod.ZipPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: StandaloneJsonHelper.GetGb18030OrFallback());
                ZipArchiveEntry? bestEntry = null;
                int bestRank = int.MaxValue;

                foreach (ZipArchiveEntry entry in za.Entries)
                {
                    string decoded = StandaloneJsonHelper.NormalizeZipEntryName(entry.FullName);
                    if (string.IsNullOrWhiteSpace(decoded) || decoded.EndsWith("/", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string norm = decoded.TrimStart('/');
                    string rel = (!string.IsNullOrEmpty(prefix) && norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        ? norm.Substring(prefix.Length).TrimStart('/')
                        : norm;
                    if (!rel.Contains('/') && rankMap.TryGetValue(rel, out int r) && r < bestRank)
                    {
                        bestRank = r;
                        bestEntry = entry;
                    }
                }

                if (bestEntry != null && bestEntry.Length <= 16 * 1024 * 1024)
                {
                    using Stream s = bestEntry.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    internal static JsonObject LoadStateOrDefault(StandalonePaths paths)
    {
        JsonObject? loaded = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath);
        if (loaded != null)
        {
            EnsureBuiltinVanillaProfile(loaded);
            return loaded;
        }
        return CreateDefaultStateJson();
    }

    internal static JsonObject CreateDefaultStateJson()
    {
        string now = StandaloneJsonHelper.NowIsoUtc();
        var state = new JsonObject
        {
            ["schema_version"] = 2,
            ["active_profile"] = "默认方案",
            ["enable_ingame_ui"] = true,
            ["enabled_mods"] = new JsonObject(),
            ["ugc_priority"] = new JsonArray(),
            ["ugc_winners"] = new JsonObject(),
            ["profiles"] = new JsonObject
            {
                ["纯净原版"] = new JsonObject
                {
                    ["name"] = "纯净原版",
                    ["enabled_ids"] = new JsonArray(),
                    ["description"] = "停用所有功能扩展，保持纯净原版运行环境。",
                    ["builtin"] = true,
                    ["created_at"] = now,
                    ["updated_at"] = now,
                },
            },
        };
        return state;
    }

    internal static void EnsureBuiltinVanillaProfile(JsonObject state)
    {
        if (state["profiles"] is not JsonObject profs)
        {
            profs = new JsonObject();
            state["profiles"] = profs;
        }
        if (profs["纯净原版"] is not JsonObject)
        {
            string now = StandaloneJsonHelper.NowIsoUtc();
            profs["纯净原版"] = new JsonObject
            {
                ["name"] = "纯净原版",
                ["enabled_ids"] = new JsonArray(),
                ["description"] = "停用所有功能扩展，保持纯净原版运行环境。",
                ["builtin"] = true,
                ["created_at"] = now,
                ["updated_at"] = now,
            };
        }
    }

    internal static List<StandaloneProfileRecord> ReadProfilesFromState(JsonObject state)
    {
        EnsureBuiltinVanillaProfile(state);
        var list = new List<StandaloneProfileRecord>();
        if (state["profiles"] is JsonObject profs)
        {
            foreach (var kv in profs)
            {
                if (kv.Value is not JsonObject p)
                {
                    continue;
                }
                list.Add(new StandaloneProfileRecord
                {
                    Name = StandaloneJsonHelper.GetString(p, "name") ?? kv.Key,
                    Description = StandaloneJsonHelper.GetString(p, "description") ?? "",
                    Builtin = StandaloneJsonHelper.GetBool(p, "builtin", false),
                    EnabledIds = StandaloneJsonHelper.ReadStringList(p["enabled_ids"]),
                    CreatedAt = StandaloneJsonHelper.GetString(p, "created_at") ?? "",
                    UpdatedAt = StandaloneJsonHelper.GetString(p, "updated_at") ?? "",
                });
            }
        }
        list.Sort((a, b) =>
        {
            int c = b.Builtin.CompareTo(a.Builtin);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });
        return list;
    }

    private static StandaloneModRecord ScanModDirectory(
        string modDir,
        StandaloneNpcAndRulesDb rules,
        string modId,
        string source,
        string? workshopId)
    {
        (long sizeBytes, int fileCount) = ComputeDirectoryStats(modDir);
        string? component = ReadComponentTxt(modDir);
        string? dirReadme = FindBestDirectoryReadme(modDir);
        string? rootCover = FindFirstPriorityFile(modDir, CoverPriority);
        string quotedId = Uri.EscapeDataString(modId);
        string folderName = Path.GetFileName(modDir.TrimEnd('\\', '/'));

        // 1. Native UGC: active mod.json OR legacy disabled mod.json.fanchen_disabled
        // Guardrail (v1.3.0): Mixed packages like YanLing 1.4.3 that contain Payload/ or BepInEx/ plus an empty
        // `units: []` mod.json (and zero spaces/cine/assets/tables) MUST fall through to code-mod classification!
        (string? modJsonPath, string? spacesDir, bool isUgcDisabled) = LocateUgcManifestAndSpaces(modDir);
        if (modJsonPath != null)
        {
            JsonObject? meta = StandaloneJsonHelper.TryParseJsonObjectFile(modJsonPath);
            bool hasSpaces = !string.IsNullOrWhiteSpace(spacesDir) && Directory.Exists(spacesDir);
            bool hasCine = FindChildCaseInsensitive(modDir, "cine", expectDirectory: true) != null;
            bool hasAssets = FindChildCaseInsensitive(modDir, "assets", expectDirectory: true) != null;
            bool hasTables = FindChildCaseInsensitive(modDir, "tables", expectDirectory: true) != null;
            bool hasDeclaredUnits = meta?["units"] is JsonArray unitsArr && unitsArr.Count > 0;
            bool hasRealUgcContent = hasSpaces || hasCine || hasAssets || hasTables || hasDeclaredUnits;

            bool hasCodeModPayload =
                FindChildCaseInsensitive(modDir, "Payload", expectDirectory: true) != null ||
                FindChildCaseInsensitive(modDir, "BepInEx", expectDirectory: true) != null ||
                HasMirrorBepInExChild(modDir);

            bool validUgc = (hasRealUgcContent || (!hasCodeModPayload && meta != null && (meta.ContainsKey("schemaVersion") || meta.ContainsKey("modId"))));
            if (validUgc)
            {
                List<(string SpaceId, string NpcFolder, string SlotDir)> rawSlots = ScanUgcRawSlots(spacesDir);
                List<string> ugcTargets = rawSlots.Select(s => $"spaces/{s.SpaceId}/{s.NpcFolder}").ToList();
                List<string> ugcSubtypes = DetectUgcSubtypes(hasSpaces, hasCine, hasAssets, hasTables, meta);
                bool affectsSave = ugcSubtypes.Contains("TablePatch", StringComparer.OrdinalIgnoreCase);
                string nativeModId = (StandaloneJsonHelper.GetString(meta, "modId") ?? "").Trim();

                string name = (
                    StandaloneJsonHelper.GetString(meta, "name") ??
                    StandaloneJsonHelper.GetString(meta, "title") ??
                    StandaloneJsonHelper.GetString(meta, "modName") ??
                    nativeModId
                ).Trim();
                if (string.IsNullOrEmpty(name))
                {
                    name = folderName;
                }
                string version = (
                    StandaloneJsonHelper.GetString(meta, "version") ??
                    StandaloneJsonHelper.GetString(meta, "modVersion") ??
                    ""
                ).Trim();
                string author = (StandaloneJsonHelper.GetString(meta, "author") ?? "").Trim();
                string summary = (
                    StandaloneJsonHelper.GetString(meta, "description") ??
                    StandaloneJsonHelper.GetString(meta, "summary") ??
                    ""
                ).Trim();
                int rawPrio = StandaloneJsonHelper.GetInt(meta, "priority", 0);

                string? resolvedCover = rootCover;
                if (resolvedCover == null)
                {
                    foreach (var (_, _, slotPath) in rawSlots)
                    {
                        resolvedCover = FindFirstPriorityFile(slotPath, PortraitPriority);
                        if (resolvedCover != null)
                        {
                            break;
                        }
                    }
                }

                string ugcCatLabel = affectsSave
                    ? "配表修改"
                    : (ugcSubtypes.Contains("CineVideo", StringComparer.OrdinalIgnoreCase) &&
                       !ugcSubtypes.Contains("NpcAvatar", StringComparer.OrdinalIgnoreCase)
                        ? "过场影像"
                        : (ugcSubtypes.Contains("AssetOverride", StringComparer.OrdinalIgnoreCase) &&
                           !ugcSubtypes.Contains("NpcAvatar", StringComparer.OrdinalIgnoreCase)
                            ? "资源替换"
                            : "角色外观"));

                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = name,
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "native_ugc",
                    CategoryLabel = ugcCatLabel,
                    Version = version,
                    Author = author,
                    Priority = rawPrio,
                    SizeBytes = sizeBytes,
                    FileCount = fileCount,
                    SourcePath = modDir,
                    Enabled = !isUgcDisabled,
                    Deployed = !isUgcDisabled,
                    IsUgcDisabledOnDisk = isUgcDisabled,
                    NativeModId = nativeModId,
                    UgcSubtypes = ugcSubtypes,
                    AffectsSave = affectsSave,
                    Component = component,
                    UgcTargets = ugcTargets,
                    CoverFile = resolvedCover,
                    CoverUrl = resolvedCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                    HasReadme = dirReadme != null,
                    Summary = summary,
                };
            }
        }

        // 2. Direct BepInEx: root directly contains BepInEx/plugins/
        string? rootBep = FindChildCaseInsensitive(modDir, "BepInEx", expectDirectory: true);
        if (rootBep != null)
        {
            string? pluginsDir = FindChildCaseInsensitive(rootBep, "plugins", expectDirectory: true);
            if (pluginsDir != null)
            {
                (List<string> pdirs, List<string> contracts, List<string> dlls) = InspectPluginsDirectory(pluginsDir, rules);
                string displayName = pdirs.Count > 0 ? pdirs[0] : folderName;
                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = displayName,
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "bepinex_direct",
                    CategoryLabel = "功能扩展",
                    SizeBytes = sizeBytes,
                    FileCount = fileCount,
                    SourcePath = modDir,
                    Component = component,
                    PluginDirs = pdirs,
                    Contracts = contracts,
                    DllFiles = dlls,
                    HasBundledBepInEx = HasBundledBepInExDirectory(modDir),
                    CoverFile = rootCover,
                    CoverUrl = rootCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                    HasReadme = dirReadme != null,
                };
            }
        }

        // 3. Mirror BepInEx: e.g. A1/BepInEx/plugins/... (like 3817030666)
        try
        {
            string[] children = Directory.GetDirectories(modDir);
            Array.Sort(children, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            foreach (string child in children)
            {
                string? childBep = FindChildCaseInsensitive(child, "BepInEx", expectDirectory: true);
                if (childBep == null)
                {
                    continue;
                }
                string? pluginsDir = FindChildCaseInsensitive(childBep, "plugins", expectDirectory: true);
                if (pluginsDir == null)
                {
                    continue;
                }

                (List<string> pdirs, List<string> contracts, List<string> dlls) = InspectPluginsDirectory(pluginsDir, rules);
                string displayName = pdirs.Count > 0 ? pdirs[0] : folderName;
                string? mirrorCover = rootCover ?? FindFirstPriorityFile(child, CoverPriority);
                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = displayName,
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "bepinex_mirror",
                    CategoryLabel = "功能扩展",
                    SizeBytes = sizeBytes,
                    FileCount = fileCount,
                    SourcePath = modDir,
                    Component = component,
                    PluginDirs = pdirs,
                    Contracts = contracts,
                    DllFiles = dlls,
                    HasBundledBepInEx = HasBundledBepInExDirectory(child),
                    MirrorRoot = Path.GetFileName(child),
                    CoverFile = mirrorCover,
                    CoverUrl = mirrorCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                    HasReadme = dirReadme != null,
                };
            }
        }
        catch
        {
            // Continue classification
        }

        // 3b. Payload BepInEx Installer Package: e.g. 3837637669 (言灵 1.4.3) with Payload/<SubDir>/*.dll
        string? payloadDir = FindChildCaseInsensitive(modDir, "Payload", expectDirectory: true);
        if (payloadDir != null)
        {
            PayloadInspectionInfo? payloadInfo = InspectPayloadDirectory(payloadDir, rules);
            if (payloadInfo != null)
            {
                string displayName = payloadInfo.PluginDirs[0];
                string? payloadCover = rootCover ?? FindFirstPriorityFile(payloadDir, CoverPriority);
                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = displayName,
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "bepinex_payload",
                    CategoryLabel = "功能扩展",
                    SizeBytes = sizeBytes,
                    FileCount = fileCount,
                    SourcePath = modDir,
                    Component = component,
                    PluginDirs = payloadInfo.PluginDirs,
                    Contracts = payloadInfo.Contracts,
                    DllFiles = payloadInfo.DllFiles,
                    CfgFiles = payloadInfo.CfgFiles,
                    HasBundledBepInEx = payloadInfo.HasBundledBepInEx || HasBundledBepInExDirectory(modDir),
                    CoverFile = payloadCover,
                    CoverUrl = payloadCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                    HasReadme = dirReadme != null,
                };
            }
        }

        // 4. Nested Zip BepInEx: e.g. 3821078180 containing .zip with BepInEx/plugins/...
        List<FileInfo> zipCandidates;
        try
        {
            zipCandidates = new DirectoryInfo(modDir)
                .GetFiles("*.zip", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.Length)
                .ToList();
        }
        catch
        {
            zipCandidates = new List<FileInfo>();
        }

        foreach (FileInfo zfi in zipCandidates)
        {
            ZipInspectionInfo? zipInfo = InspectBepInExZip(zfi.FullName, rules);
            if (zipInfo != null)
            {
                string displayName = zipInfo.PluginDirs.Count > 0
                    ? zipInfo.PluginDirs[0]
                    : Path.GetFileNameWithoutExtension(zfi.Name);
                bool hasCover = rootCover != null || zipInfo.HasCover;
                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = displayName,
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "bepinex_zip",
                    CategoryLabel = "功能扩展",
                    SizeBytes = sizeBytes,
                    FileCount = Math.Max(fileCount, zipInfo.FileCount),
                    SourcePath = modDir,
                    Component = component,
                    PluginDirs = zipInfo.PluginDirs,
                    Contracts = zipInfo.Contracts,
                    DllFiles = zipInfo.DllFiles,
                    CfgFiles = zipInfo.CfgFiles,
                    HasBundledBepInEx = zipInfo.HasBundledBepInEx,
                    ZipPath = zipInfo.ZipPath,
                    ZipRootPrefix = zipInfo.ZipRootPrefix,
                    CoverFile = rootCover,
                    CoverUrl = hasCover ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                    HasReadme = dirReadme != null || zipInfo.HasReadme,
                };
            }
        }

        // 5. Direct plugin DLL(s) placed in mod root
        List<string> rootDlls;
        try
        {
            rootDlls = Directory.GetFiles(modDir, "*.dll", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n) &&
                            !n!.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) &&
                            !IsBackupArtifactName(n!))
                .Select(n => n!)
                .ToList();
        }
        catch
        {
            rootDlls = new List<string>();
        }

        if (rootDlls.Count > 0)
        {
            List<string> contracts = rootDlls.Where(rules.IsSharedContract).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            List<string> nonContracts = rootDlls.Where(d => !rules.IsSharedContract(d)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            if (nonContracts.Count > 0)
            {
                string primaryStem = Path.GetFileNameWithoutExtension(nonContracts[0]);
                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = primaryStem,
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "bepinex_direct",
                    CategoryLabel = "功能扩展",
                    SizeBytes = sizeBytes,
                    FileCount = fileCount,
                    SourcePath = modDir,
                    Component = component,
                    PluginDirs = new List<string> { primaryStem },
                    Contracts = contracts,
                    DllFiles = nonContracts,
                    HasBundledBepInEx = HasBundledBepInExDirectory(modDir) || HasPureBaselineZipInRoot(modDir),
                    CoverFile = rootCover,
                    CoverUrl = rootCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                    HasReadme = dirReadme != null,
                };
            }
        }

        // 5b. Direct plugin DLL(s) placed in a first-level plugin subdirectory (e.g. 01-插件/*.dll, plugin/*.dll, plugins/*.dll)
        // Handles real Workshop packages like 3848562250 that bundle BepInEx-runtime.zip + 01-插件/*.dll + 02-素材模板/ + 05-源码/.
        SubdirDirectPluginInfo? subdirDirectInfo = InspectDirectPluginSubdirs(modDir, rules);
        if (subdirDirectInfo != null)
        {
            string primaryStem = subdirDirectInfo.PluginDirs[0];
            return new StandaloneModRecord
            {
                Id = modId,
                Name = primaryStem,
                Source = source,
                WorkshopId = workshopId,
                ModType = "bepinex_direct",
                CategoryLabel = "功能扩展",
                SizeBytes = sizeBytes,
                FileCount = fileCount,
                SourcePath = modDir,
                Component = component,
                PluginDirs = subdirDirectInfo.PluginDirs,
                Contracts = subdirDirectInfo.Contracts,
                DllFiles = subdirDirectInfo.DllFiles,
                HasBundledBepInEx = HasBundledBepInExDirectory(modDir) || HasPureBaselineZipInRoot(modDir),
                CoverFile = rootCover,
                CoverUrl = rootCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                HasReadme = dirReadme != null,
            };
        }

        // 6. External standalone tool: contains .exe without BepInEx/plugins/
        string? firstExe = null;
        try
        {
            firstExe = Directory.EnumerateFiles(modDir, "*.exe", FastRecursiveOptions).FirstOrDefault();
        }
        catch
        {
            firstExe = null;
        }
        if (firstExe != null)
        {
            return new StandaloneModRecord
            {
                Id = modId,
                Name = Path.GetFileNameWithoutExtension(firstExe),
                Source = source,
                WorkshopId = workshopId,
                ModType = "external_tool",
                CategoryLabel = "辅助工具",
                SizeBytes = sizeBytes,
                FileCount = fileCount,
                SourcePath = modDir,
                Component = component,
                CoverFile = rootCover,
                CoverUrl = rootCover != null ? $"/api/media?scope=mod_cover&mod_id={quotedId}" : null,
                HasReadme = dirReadme != null,
                Summary = $"独立桌面辅助程序 ({Path.GetFileName(firstExe)})。",
            };
        }

        // 7. Pure-JSON rules DB
        string? rulesCand = FindChildCaseInsensitive(modDir, "rules.json", expectDirectory: false);
        if (rulesCand != null)
        {
            JsonObject? rdata = StandaloneJsonHelper.TryParseJsonObjectFile(rulesCand);
            if (rdata != null && string.Equals(StandaloneJsonHelper.GetString(rdata, "schema"), "fanchen_mm_rules_v1", StringComparison.Ordinal))
            {
                return new StandaloneModRecord
                {
                    Id = modId,
                    Name = "《不问凡尘》社区规则库",
                    Source = source,
                    WorkshopId = workshopId,
                    ModType = "unknown",
                    CategoryLabel = "辅助工具",
                    Version = StandaloneJsonHelper.GetString(rdata, "version") ?? "",
                    SizeBytes = sizeBytes,
                    FileCount = fileCount,
                    SourcePath = modDir,
                    HasReadme = dirReadme != null,
                    Summary = "纯 JSON 冲突与角色映射规则库（零二进制数据包）。",
                };
            }
        }

        return new StandaloneModRecord
        {
            Id = modId,
            Name = source == "local" ? folderName : $"Workshop {folderName}",
            Source = source,
            WorkshopId = workshopId,
            ModType = "unknown",
            CategoryLabel = "辅助工具",
            SizeBytes = sizeBytes,
            FileCount = fileCount,
            SourcePath = modDir,
            Component = component,
            HasReadme = dirReadme != null,
            Summary = "未识别结构的模组目录。",
        };
    }

    private sealed class SubdirDirectPluginInfo
    {
        public List<string> PluginDirs { get; init; } = new();
        public List<string> Contracts { get; init; } = new();
        public List<string> DllFiles { get; init; } = new();
    }

    internal static bool IsPureBaselineZipFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }
        string low = fileName!.Trim().ToLowerInvariant();
        if (!low.EndsWith(".zip", StringComparison.Ordinal))
        {
            return false;
        }
        return low.StartsWith("bepinex-runtime", StringComparison.Ordinal) ||
               low.StartsWith("bepinex_runtime", StringComparison.Ordinal) ||
               low.StartsWith("unity-libs", StringComparison.Ordinal) ||
               low.StartsWith("unity_libs", StringComparison.Ordinal) ||
               low.StartsWith("bepinex-il2cpp", StringComparison.Ordinal) ||
               low.StartsWith("bepinex_il2cpp", StringComparison.Ordinal) ||
               low.StartsWith("bepinex-unity", StringComparison.Ordinal) ||
               low.StartsWith("bepinex_unity", StringComparison.Ordinal);
    }

    internal static bool IsBackupArtifactName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        string low = name!.Trim().ToLowerInvariant();
        return low.Contains(".bak", StringComparison.Ordinal) ||
               low.EndsWith(".backup", StringComparison.Ordinal) ||
               low.EndsWith(".old", StringComparison.Ordinal);
    }

    internal static bool IsExcludedDirectPluginSubdirName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return true;
        }
        string clean = folderName!.Trim();
        string low = clean.ToLowerInvariant();
        if (clean.StartsWith(".", StringComparison.Ordinal) || IsBackupArtifactName(clean))
        {
            return true;
        }
        if (low is "05-源码" or "源码" or "源代码" or "source" or "src" or "bepinex" or "dotnet" or
            "docs" or "doc" or "licenses" or "03-工具" or "tools" or "tool" or "02-素材模板" or
            "04-说明" or "04-文档" or "backup" or "backups" or "spaces" or "cine" or "assets" or "tables")
        {
            return true;
        }
        if (low.Contains("源码", StringComparison.Ordinal) ||
            low.Contains("source", StringComparison.Ordinal) ||
            low.Contains("素材模板", StringComparison.Ordinal) ||
            low.Contains("工具", StringComparison.Ordinal) ||
            low.Contains("backup", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    internal static bool IsPreferredPluginSubdirName(string folderName)
    {
        string low = (folderName ?? "").Trim().ToLowerInvariant();
        return low is "01-插件" or "插件" or "plugin" or "plugins" ||
               low.Contains("插件", StringComparison.Ordinal) ||
               low.Contains("plugin", StringComparison.Ordinal);
    }

    private static bool HasPureBaselineZipInRoot(string modDir)
    {
        try
        {
            return Directory.EnumerateFiles(modDir, "*.zip", SearchOption.TopDirectoryOnly)
                .Any(f => IsPureBaselineZipFileName(Path.GetFileName(f)));
        }
        catch
        {
            return false;
        }
    }

    private static SubdirDirectPluginInfo? InspectDirectPluginSubdirs(string modDir, StandaloneNpcAndRulesDb rules)
    {
        string[] childDirs;
        try
        {
            childDirs = Directory.GetDirectories(modDir);
        }
        catch
        {
            return null;
        }

        List<string> candidates = childDirs
            .Where(d => !IsExcludedDirectPluginSubdirName(Path.GetFileName(d)))
            .OrderBy(d => IsPreferredPluginSubdirName(Path.GetFileName(d)) ? 0 : 1)
            .ThenBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pluginDirs = new List<string>();
        var pluginDirsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contracts = new List<string>();
        var contractsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dllFiles = new List<string>();

        foreach (string childDir in candidates)
        {
            string childName = Path.GetFileName(childDir);
            string[] dlls;
            try
            {
                dlls = Directory.GetFiles(childDir, "*.dll", SearchOption.TopDirectoryOnly);
                Array.Sort(dlls, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            }
            catch
            {
                continue;
            }

            var localNonContracts = new List<string>();
            var localContracts = new List<string>();
            foreach (string dllPath in dlls)
            {
                string fname = Path.GetFileName(dllPath);
                if (string.IsNullOrWhiteSpace(fname) ||
                    fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
                    IsBackupArtifactName(fname))
                {
                    continue;
                }
                if (rules.IsSharedContract(fname))
                {
                    localContracts.Add(fname);
                }
                else
                {
                    localNonContracts.Add(fname);
                }
            }

            if (localNonContracts.Count == 0)
            {
                continue;
            }

            foreach (string c in localContracts)
            {
                if (contractsSeen.Add(c))
                {
                    contracts.Add(c);
                }
            }

            foreach (string dllName in localNonContracts)
            {
                string rel = $"{childName}/{dllName}";
                dllFiles.Add(rel);
                string stem = Path.GetFileNameWithoutExtension(dllName);
                if (!string.IsNullOrWhiteSpace(stem) && pluginDirsSeen.Add(stem))
                {
                    pluginDirs.Add(stem);
                }
            }

            // If we hit a dedicated plugin subdirectory (like 01-插件 / plugins), stop here so sibling folders don't bleed in
            if (IsPreferredPluginSubdirName(childName))
            {
                break;
            }
        }

        if (dllFiles.Count == 0 || pluginDirs.Count == 0)
        {
            return null;
        }

        return new SubdirDirectPluginInfo
        {
            PluginDirs = pluginDirs,
            Contracts = contracts,
            DllFiles = dllFiles,
        };
    }

    private sealed class PayloadInspectionInfo
    {
        public List<string> PluginDirs { get; init; } = new();
        public List<string> Contracts { get; init; } = new();
        public List<string> DllFiles { get; init; } = new();
        public List<string> CfgFiles { get; init; } = new();
        public bool HasBundledBepInEx { get; init; }
    }

    private static PayloadInspectionInfo? InspectPayloadDirectory(string payloadDir, StandaloneNpcAndRulesDb rules)
    {
        if (!Directory.Exists(payloadDir))
        {
            return null;
        }

        var pluginDirs = new List<string>();
        var contracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dllFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cfgFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasFramework = false;

        try
        {
            string[] subDirs = Directory.GetDirectories(payloadDir);
            Array.Sort(subDirs, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));

            foreach (string subDir in subDirs)
            {
                string subName = Path.GetFileName(subDir);
                if (subName.Equals("Framework", StringComparison.OrdinalIgnoreCase))
                {
                    hasFramework = true;
                    continue;
                }
                if (subName.Equals("Config", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string cfg in Directory.EnumerateFiles(subDir, "*.cfg", FastRecursiveOptions))
                    {
                        string cn = Path.GetFileName(cfg);
                        if (!cn.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase) && !InternalBridgeCfgs.Contains(cn))
                        {
                            cfgFiles.Add(cn);
                        }
                    }
                    continue;
                }
                if (InternalBridgePluginDirs.Contains(subName))
                {
                    continue;
                }

                bool subHasDll = false;
                foreach (string f in Directory.EnumerateFiles(subDir, "*", FastRecursiveOptions))
                {
                    string fn = Path.GetFileName(f);
                    if (fn.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        fn.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                        fn.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
                    {
                        subHasDll = true;
                        if (rules.IsSharedContract(fn))
                        {
                            contracts.Add(StandaloneNpcAndRulesDb.StripDisabledSuffix(fn));
                        }
                        else
                        {
                            dllFiles.Add(fn);
                        }
                    }
                }

                if (subHasDll)
                {
                    pluginDirs.Add(subName);
                }
            }
        }
        catch
        {
            return null;
        }

        if (pluginDirs.Count == 0)
        {
            return null;
        }

        return new PayloadInspectionInfo
        {
            PluginDirs = pluginDirs,
            Contracts = contracts.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            DllFiles = dllFiles.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            CfgFiles = cfgFiles.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            HasBundledBepInEx = hasFramework,
        };
    }

    private static void EnrichModsFromWorkshopMetaCache(
        List<StandaloneModRecord> mods,
        StandalonePaths paths)
    {
        Dictionary<string, WorkshopCachedMetaEntry> wsCache =
            WorkshopMetaCacheStore.LoadMerged(paths.GameDir, paths.EffectiveManagerDataDir);
        if (wsCache.Count == 0)
        {
            return;
        }

        foreach (StandaloneModRecord mod in mods)
        {
            if (!mod.Source.Equals("workshop", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(mod.WorkshopId))
            {
                continue;
            }

            string wsId = !string.IsNullOrWhiteSpace(mod.WorkshopId)
                ? mod.WorkshopId!
                : (mod.Id.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)
                    ? mod.Id.Substring("workshop:".Length)
                    : mod.Id);

            if (!wsCache.TryGetValue(wsId, out WorkshopCachedMetaEntry? cached))
            {
                continue;
            }

            string cleanTitle = WorkshopMetaCacheStore.SanitizeDisplayText(cached.Title);
            if (!string.IsNullOrWhiteSpace(cleanTitle))
            {
                if (string.IsNullOrWhiteSpace(mod.RuleId))
                {
                    if (!mod.IsNativeUgc ||
                        string.IsNullOrWhiteSpace(mod.Name) ||
                        string.Equals(mod.Name, wsId, StringComparison.OrdinalIgnoreCase) ||
                        mod.Name.StartsWith("Workshop ", StringComparison.OrdinalIgnoreCase))
                    {
                        mod.Name = AppendComponentSuffixIfNeeded(cleanTitle, mod.Component);
                    }
                }
                else
                {
                    string basePrefix = ExtractBaseDisplayNamePrefix(mod.Name);
                    if (!string.IsNullOrWhiteSpace(basePrefix) &&
                        cleanTitle.Contains(basePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        mod.Name = AppendComponentSuffixIfNeeded(cleanTitle, mod.Component);
                    }
                }
            }

            string cleanAuthor = WorkshopMetaCacheStore.SanitizeDisplayText(cached.Author);
            if (string.IsNullOrWhiteSpace(mod.Author) &&
                !string.IsNullOrWhiteSpace(cleanAuthor) &&
                !WorkshopMetaCacheStore.IsNumericSteamId(cleanAuthor))
            {
                mod.Author = cleanAuthor;
            }

            if (string.IsNullOrWhiteSpace(mod.CoverUrl) &&
                string.IsNullOrWhiteSpace(mod.CoverFile) &&
                !string.IsNullOrWhiteSpace(cached.PreviewUrl))
            {
                mod.CoverUrl = cached.PreviewUrl;
            }
        }
    }

    private static string ExtractBaseDisplayNamePrefix(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "";
        }
        int cut = displayName.IndexOfAny(new[] { '·', '(', '（', '[' });
        string head = cut > 0 ? displayName.Substring(0, cut) : displayName;
        return head.Trim();
    }

    private static string AppendComponentSuffixIfNeeded(string title, string? component)
    {
        if (!string.IsNullOrWhiteSpace(component) &&
            !component!.Equals("Program", StringComparison.OrdinalIgnoreCase) &&
            !title.Contains(component, StringComparison.OrdinalIgnoreCase))
        {
            return $"{title} [{component}]";
        }
        return title;
    }

    private sealed class ZipInspectionInfo
    {
        public string ZipPath { get; init; } = "";
        public string ZipRootPrefix { get; init; } = "";
        public List<string> PluginDirs { get; init; } = new();
        public List<string> Contracts { get; init; } = new();
        public List<string> DllFiles { get; init; } = new();
        public List<string> CfgFiles { get; init; } = new();
        public bool HasBundledBepInEx { get; init; }
        public bool HasReadme { get; init; }
        public bool HasCover { get; init; }
        public int FileCount { get; init; }
    }

    private static ZipInspectionInfo? InspectBepInExZip(string zipPath, StandaloneNpcAndRulesDb rules)
    {
        var decodedEntries = new List<(string Name, bool IsDir)>();
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: StandaloneJsonHelper.GetGb18030OrFallback());
            foreach (ZipArchiveEntry entry in za.Entries)
            {
                string decoded = StandaloneJsonHelper.NormalizeZipEntryName(entry.FullName);
                bool isDir = decoded.EndsWith("/", StringComparison.Ordinal) || (entry.Length == 0 && string.IsNullOrEmpty(entry.Name));
                decodedEntries.Add((decoded, isDir));
            }
        }
        catch
        {
            return null;
        }

        string? zipRootPrefix = null;
        var pluginDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dllFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cfgFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasBepInExPlugins = false;
        bool hasBundledBepInEx = false;
        bool hasReadme = false;
        bool hasCover = false;
        int fileEntries = 0;

        foreach (var (entryName, isDir) in decodedEntries)
        {
            if (!isDir)
            {
                fileEntries++;
            }
            string norm = entryName.TrimStart('/');
            bool isBaselinePath =
                norm.Contains("bepinex/core/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("bepinex/unity-libs/", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("/dotnet/", StringComparison.OrdinalIgnoreCase);

            int idx = norm.IndexOf("bepinex/plugins/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && !isBaselinePath)
            {
                hasBepInExPlugins = true;
                string prefix = norm.Substring(0, idx);
                zipRootPrefix ??= prefix;
                string relAfter = norm.Substring(idx + "bepinex/plugins/".Length);
                if (!string.IsNullOrEmpty(relAfter))
                {
                    string[] parts = relAfter.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 1 && !isDir)
                    {
                        string fname = parts[0];
                        if (fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                            !fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) &&
                            !IsBackupArtifactName(fname))
                        {
                            if (rules.IsSharedContract(fname))
                            {
                                contracts.Add(fname);
                            }
                            else
                            {
                                dllFiles.Add(fname);
                            }
                        }
                    }
                    else if (parts.Length >= 2)
                    {
                        string fname = parts[^1];
                        if (!isDir &&
                            fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                            !fname.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) &&
                            !IsBackupArtifactName(fname))
                        {
                            pluginDirs.Add(parts[0]);
                            if (rules.IsSharedContract(fname))
                            {
                                contracts.Add(fname);
                            }
                            else
                            {
                                dllFiles.Add(fname);
                            }
                        }
                    }
                }
            }

            if (!isDir &&
                norm.Contains("bepinex/config/", StringComparison.OrdinalIgnoreCase) &&
                norm.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            {
                string cname = Path.GetFileName(norm);
                if (!cname.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    cfgFiles.Add(cname);
                }
            }

            if (norm.EndsWith("/winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase) ||
                norm.EndsWith("/doorstop_config.ini", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("bepinex/core/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("bepinex/unity-libs/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("/dotnet/", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase))
            {
                hasBundledBepInEx = true;
            }
        }

        // Guardrail: Pure-baseline archives (e.g. BepInEx-runtime.zip, unity-libs-*.zip) with an empty
        // BepInEx/plugins/ folder and zero non-baseline plugin DLLs MUST NOT be classified as bepinex_zip!
        if (!hasBepInExPlugins || (dllFiles.Count == 0 && contracts.Count == 0))
        {
            return null;
        }
        if (IsPureBaselineZipFileName(Path.GetFileName(zipPath)) && dllFiles.Count == 0)
        {
            return null;
        }

        string prefixStr = zipRootPrefix ?? "";
        var coverNamesSet = new HashSet<string>(CoverPriority, StringComparer.OrdinalIgnoreCase);

        foreach (var (entryName, isDir) in decodedEntries)
        {
            if (isDir)
            {
                continue;
            }
            string norm = entryName.TrimStart('/');
            string rel = (!string.IsNullOrEmpty(prefixStr) && norm.StartsWith(prefixStr, StringComparison.OrdinalIgnoreCase))
                ? norm.Substring(prefixStr.Length).TrimStart('/')
                : norm;
            if (!rel.Contains('/'))
            {
                if (MatchReadmeFilenameRank(rel).HasValue)
                {
                    hasReadme = true;
                }
                if (coverNamesSet.Contains(rel))
                {
                    hasCover = true;
                }
            }
        }

        return new ZipInspectionInfo
        {
            ZipPath = zipPath,
            ZipRootPrefix = prefixStr,
            PluginDirs = pluginDirs.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Contracts = contracts.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            DllFiles = dllFiles.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            CfgFiles = cfgFiles.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            HasBundledBepInEx = hasBundledBepInEx,
            HasReadme = hasReadme,
            HasCover = hasCover,
            FileCount = fileEntries,
        };
    }

    private sealed class RawUgcSlotRecord
    {
        public string SpaceId { get; init; } = "";
        public string NpcId { get; init; } = "";
        public string BaseNpcId { get; init; } = "";
        public string VariantSuffix { get; init; } = "";
        public string CharName { get; init; } = "";
        public string SkinTag { get; init; } = "";
        public string NpcTitle { get; init; } = "";
        public string RawLabel { get; init; } = "";
        public string? PortraitFile { get; init; }
        public bool HasCustomPersona { get; init; }
        public bool HasVoice { get; init; }
        public bool HasVideo { get; init; }
    }

    private static void EnrichUgcNpcsAndSummaries(
        List<StandaloneModRecord> mods,
        StandalonePaths paths,
        StandaloneNpcAndRulesDb rules)
    {
        List<StandaloneModRecord> ugcMods = mods.Where(m => m.IsNativeUgc && !string.IsNullOrWhiteSpace(m.SourcePath)).ToList();
        if (ugcMods.Count == 0)
        {
            return;
        }

        var knownNames = new Dictionary<string, string>(rules.NpcNames, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in LoadCsvNpcNames(paths, mods))
        {
            if (!knownNames.ContainsKey(kv.Key))
            {
                knownNames[kv.Key] = kv.Value;
            }
        }
        var knownValuesSet = new HashSet<string>(knownNames.Values, StringComparer.Ordinal);

        var perModRawSlots = new Dictionary<string, List<RawUgcSlotRecord>>(StringComparer.Ordinal);

        // Pass 1: inspect all UGC slots and learn cross-mod base_npc_id -> Chinese character name
        foreach (StandaloneModRecord mod in ugcMods)
        {
            (_, string? spacesDir, _) = LocateUgcManifestAndSpaces(mod.SourcePath);
            List<(string SpaceId, string NpcFolder, string SlotDir)> rawSlots = ScanUgcRawSlots(spacesDir);
            var slotRecords = new List<RawUgcSlotRecord>(rawSlots.Count);

            foreach (var (spaceId, npcFolder, slotDir) in rawSlots)
            {
                string baseId = StandaloneNpcAndRulesDb.ExtractBaseNpcId(npcFolder);
                string suffix = npcFolder.StartsWith(baseId, StringComparison.OrdinalIgnoreCase)
                    ? npcFolder.Substring(baseId.Length).TrimStart('_')
                    : "";

                string? npcJsonFile = FindChildCaseInsensitive(slotDir, "npc.json", expectDirectory: false);
                string? nameTxtFile = FindChildCaseInsensitive(slotDir, "name.txt", expectDirectory: false);
                string? portraitFile = FindFirstPriorityFile(slotDir, PortraitPriority);

                string npcJsonName = "";
                string npcJsonTitle = "";
                bool hasPersona = false;
                if (npcJsonFile != null)
                {
                    JsonObject? ndata = StandaloneJsonHelper.TryParseJsonObjectFile(npcJsonFile);
                    if (ndata != null)
                    {
                        npcJsonName = (StandaloneJsonHelper.GetString(ndata, "name") ?? "").Trim();
                        npcJsonTitle = (StandaloneJsonHelper.GetString(ndata, "title") ?? "").Trim();
                        hasPersona = !string.IsNullOrWhiteSpace(StandaloneJsonHelper.GetString(ndata, "background")) ||
                                     !string.IsNullOrWhiteSpace(StandaloneJsonHelper.GetString(ndata, "speakStyle"));
                    }
                }

                string nameTxtVal = "";
                if (nameTxtFile != null)
                {
                    try
                    {
                        string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(nameTxtFile));
                        foreach (string ln in text.Split('\n'))
                        {
                            string trimmed = ln.Trim();
                            if (trimmed.Length > 0)
                            {
                                nameTxtVal = trimmed;
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore unreadable name.txt
                    }
                }

                bool hasVideo = false;
                bool hasVoice = false;
                try
                {
                    foreach (string fn in Directory.EnumerateFiles(slotDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        string ext = Path.GetExtension(fn);
                        if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                        {
                            hasVideo = true;
                        }
                        else if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
                                 ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase))
                        {
                            hasVoice = true;
                        }
                    }
                }
                catch
                {
                    // Ignore directory read error
                }

                string chosenRaw = !string.IsNullOrEmpty(npcJsonName) ? npcJsonName : nameTxtVal;
                string charName = "";
                string skinTag = "";

                if (!string.IsNullOrEmpty(chosenRaw))
                {
                    if (chosenRaw.Contains('·'))
                    {
                        (charName, skinTag) = SplitNpcDisplayAndSkin(chosenRaw, baseId, knownNames, knownValuesSet);
                    }
                    else if (string.IsNullOrEmpty(npcJsonName) &&
                             RemarkNameRegex.IsMatch(chosenRaw) &&
                             knownNames.TryGetValue(baseId, out string? fallbackKnown))
                    {
                        charName = fallbackKnown;
                        skinTag = chosenRaw;
                    }
                    else
                    {
                        charName = chosenRaw;
                    }

                    if (!string.IsNullOrEmpty(charName) &&
                        !knownNames.ContainsKey(baseId) &&
                        !RemarkNameRegex.IsMatch(charName))
                    {
                        knownNames[baseId] = charName;
                        knownValuesSet.Add(charName);
                    }
                }

                slotRecords.Add(new RawUgcSlotRecord
                {
                    SpaceId = spaceId,
                    NpcId = npcFolder,
                    BaseNpcId = baseId,
                    VariantSuffix = suffix,
                    CharName = charName,
                    SkinTag = skinTag,
                    NpcTitle = npcJsonTitle,
                    RawLabel = chosenRaw,
                    PortraitFile = portraitFile != null ? Path.GetFullPath(portraitFile) : null,
                    HasCustomPersona = hasPersona,
                    HasVoice = hasVoice,
                    HasVideo = hasVideo,
                });
            }

            perModRawSlots[mod.Id] = slotRecords;
        }

        // Pass 2: finalize display_name, subtitle, portrait_file/url, and mod Chinese summary
        foreach (StandaloneModRecord mod in ugcMods)
        {
            string quotedModId = Uri.EscapeDataString(mod.Id);
            var items = new List<StandaloneNpcSlotItem>();
            var uniqueNames = new List<string>();
            bool anyVideo = false;
            bool anyVoice = false;
            bool anyPersona = false;

            if (perModRawSlots.TryGetValue(mod.Id, out List<RawUgcSlotRecord>? records))
            {
                foreach (RawUgcSlotRecord rec in records)
                {
                    string displayName = !string.IsNullOrEmpty(rec.CharName)
                        ? rec.CharName
                        : (knownNames.TryGetValue(rec.BaseNpcId, out string? kn)
                            ? kn
                            : $"角色 {(rec.BaseNpcId.StartsWith("npc_", StringComparison.OrdinalIgnoreCase) ? rec.BaseNpcId.Substring(4) : rec.BaseNpcId)}");

                    if (!uniqueNames.Contains(displayName, StringComparer.Ordinal))
                    {
                        uniqueNames.Add(displayName);
                    }

                    var subParts = new List<string>();
                    if (!string.IsNullOrEmpty(rec.SkinTag) && rec.SkinTag != displayName)
                    {
                        subParts.Add(rec.SkinTag);
                    }
                    if (!string.IsNullOrEmpty(rec.NpcTitle) &&
                        rec.NpcTitle != displayName &&
                        !subParts.Contains(rec.NpcTitle, StringComparer.Ordinal))
                    {
                        subParts.Add(rec.NpcTitle);
                    }
                    if (subParts.Count == 0 && !string.IsNullOrEmpty(rec.VariantSuffix))
                    {
                        subParts.Add($"化身 {rec.VariantSuffix}");
                    }

                    string targetKey = $"spaces/{rec.SpaceId}/{rec.NpcId}";
                    string quotedTarget = string.Join("/", targetKey.Split('/').Select(Uri.EscapeDataString));
                    string? portraitUrl = rec.PortraitFile != null
                        ? $"/api/media?scope=npc_portrait&mod_id={quotedModId}&target={quotedTarget}"
                        : null;

                    anyVideo |= rec.HasVideo;
                    anyVoice |= rec.HasVoice;
                    anyPersona |= rec.HasCustomPersona;

                    items.Add(new StandaloneNpcSlotItem
                    {
                        TargetKey = targetKey,
                        SpaceId = rec.SpaceId,
                        NpcId = rec.NpcId,
                        BaseNpcId = rec.BaseNpcId,
                        DisplayName = displayName,
                        Subtitle = string.Join(" · ", subParts),
                        RawLabel = rec.RawLabel,
                        HasPortrait = rec.PortraitFile != null,
                        PortraitUrl = portraitUrl,
                        PortraitFile = rec.PortraitFile,
                        HasCustomPersona = rec.HasCustomPersona,
                        HasVoice = rec.HasVoice,
                        HasVideo = rec.HasVideo,
                        IsWinner = true,
                    });
                }
            }

            mod.NpcItems = items;

            if (uniqueNames.Count > 0)
            {
                string previewNames = string.Join("、", uniqueNames.Take(3));
                string baseSummary = uniqueNames.Count > 3
                    ? $"包含 {previewNames} 等 {uniqueNames.Count} 位角色外观"
                    : $"包含 {previewNames} {uniqueNames.Count} 位角色外观";

                var tags = new List<string>();
                if (anyVideo) tags.Add("动态立绘");
                if (anyVoice) tags.Add("语音");
                if (anyPersona) tags.Add("角色设定");
                if (tags.Count > 0)
                {
                    baseSummary += $"（{string.Join(" / ", tags)}）";
                }

                if (string.IsNullOrWhiteSpace(mod.Summary) || mod.Summary.StartsWith("官方原生 UGC", StringComparison.Ordinal))
                {
                    mod.Summary = baseSummary;
                }
            }
        }
    }

    private static (string CharName, string SkinTag) SplitNpcDisplayAndSkin(
        string rawText,
        string baseNpcId,
        Dictionary<string, string> knownNames,
        HashSet<string> knownValuesSet)
    {
        string cleaned = rawText.Trim();
        int dotIdx = cleaned.IndexOf('·');
        if (dotIdx < 0)
        {
            return (cleaned, "");
        }

        string partA = cleaned.Substring(0, dotIdx).Trim();
        string partB = cleaned.Substring(dotIdx + 1).Trim();

        if (knownNames.TryGetValue(baseNpcId, out string? expected) && !string.IsNullOrEmpty(expected))
        {
            if (partA == expected) return (partA, partB);
            if (partB == expected) return (partB, partA);
        }

        if (knownValuesSet.Contains(partB) && !knownValuesSet.Contains(partA))
        {
            return (partB, partA);
        }
        if (knownValuesSet.Contains(partA) && !knownValuesSet.Contains(partB))
        {
            return (partA, partB);
        }

        if (partA.Length >= 4 && partB.Length is >= 2 and <= 3)
        {
            return (partB, partA);
        }
        if (partA.Length is >= 2 and <= 3 && partB.Length >= 4)
        {
            return (partA, partB);
        }

        return (!string.IsNullOrEmpty(partB) ? partB : partA, !string.IsNullOrEmpty(partB) ? partA : "");
    }

    private static Dictionary<string, string> LoadCsvNpcNames(
        StandalonePaths paths,
        IReadOnlyList<StandaloneModRecord> mods)
    {
        var mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candidateCsvs = new List<string>();

        if (!string.IsNullOrWhiteSpace(paths.GameDir))
        {
            candidateCsvs.Add(Path.Combine(paths.GameDir!, "A1IndexTTSMod", "config", "npc_id_name.csv"));
        }
        foreach (StandaloneModRecord m in mods)
        {
            if (!string.IsNullOrWhiteSpace(m.SourcePath))
            {
                if (!string.IsNullOrWhiteSpace(m.MirrorRoot))
                {
                    candidateCsvs.Add(Path.Combine(m.SourcePath, m.MirrorRoot!, "A1IndexTTSMod", "config", "npc_id_name.csv"));
                }
                candidateCsvs.Add(Path.Combine(m.SourcePath, "A1IndexTTSMod", "config", "npc_id_name.csv"));
            }
        }

        foreach (string csvPath in candidateCsvs)
        {
            if (!File.Exists(csvPath))
            {
                continue;
            }
            try
            {
                string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(csvPath));
                foreach (string rawLine in text.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    int commaIdx = line.IndexOf(',');
                    if (commaIdx <= 0)
                    {
                        continue;
                    }
                    string rawId = line.Substring(0, commaIdx).Trim().Trim('"');
                    string rest = line.Substring(commaIdx + 1);
                    int secondComma = rest.IndexOf(',');
                    string rawName = (secondComma >= 0 ? rest.Substring(0, secondComma) : rest).Trim().Trim('"');
                    if (rawId.Length == 0 || rawName.Length == 0)
                    {
                        continue;
                    }
                    if (rawId.Equals("npcid", StringComparison.OrdinalIgnoreCase) ||
                        rawId.Equals("npc_id", StringComparison.OrdinalIgnoreCase) ||
                        rawId.Equals("id", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string key = rawId.StartsWith("npc_", StringComparison.OrdinalIgnoreCase)
                        ? rawId.ToLowerInvariant()
                        : $"npc_{rawId.ToLowerInvariant()}";
                    if (!mapping.ContainsKey(key))
                    {
                        mapping[key] = rawName;
                    }
                }
            }
            catch
            {
                // Ignore malformed CSV
            }
        }

        return mapping;
    }

    private static void MatchAndEnrichFromRules(StandaloneModRecord mod, StandaloneNpcAndRulesDb rules)
    {
        KnownModRule? matched = rules.MatchKnownMod(mod.WorkshopId, mod.PluginDirs, mod.DllFiles, mod.Name);
        if (matched == null)
        {
            return;
        }

        mod.RuleId = matched.RuleId;
        if (!string.IsNullOrWhiteSpace(matched.DisplayName) && !mod.IsNativeUgc)
        {
            if (!string.IsNullOrWhiteSpace(mod.Component) &&
                !mod.Component!.Equals("Program", StringComparison.OrdinalIgnoreCase))
            {
                mod.Name = $"{matched.DisplayName} [{mod.Component}]";
            }
            else
            {
                mod.Name = matched.DisplayName;
            }
        }

        if (string.IsNullOrWhiteSpace(mod.Summary) && !string.IsNullOrWhiteSpace(matched.Summary))
        {
            mod.Summary = matched.Summary;
        }

        if (matched.Ports.Count > 0)
        {
            mod.Ports = mod.Ports.Union(matched.Ports).OrderBy(p => p).ToList();
        }

        if (matched.Hotkeys.Count > 0)
        {
            mod.Hotkeys = mod.Hotkeys
                .Union(matched.Hotkeys.Select(h => h.ToUpperInvariant()), StringComparer.OrdinalIgnoreCase)
                .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static void PopulateCfgCoverAndCompanions(
        List<StandaloneModRecord> mods,
        StandalonePaths paths,
        StandaloneNpcAndRulesDb rules)
    {
        var deployedCfgsByLower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(paths.GameDir))
        {
            string cfgDir = Path.Combine(paths.GameDir!, "BepInEx", "config");
            if (Directory.Exists(cfgDir))
            {
                try
                {
                    foreach (string p in Directory.GetFiles(cfgDir, "*.cfg"))
                    {
                        string fname = Path.GetFileName(p);
                        if (!fname.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase) &&
                            !InternalBridgeCfgs.Contains(fname))
                        {
                            deployedCfgsByLower[fname] = fname;
                        }
                    }
                }
                catch
                {
                    // Ignore cfg dir read error
                }
            }
        }

        foreach (StandaloneModRecord mod in mods)
        {
            mod.CoverFile ??= ResolveModCoverFilePath(mod);

            var cfgFound = new List<string>(mod.CfgFiles);
            KnownModRule? ruleEntry = (!string.IsNullOrWhiteSpace(mod.RuleId) && rules.KnownMods.TryGetValue(mod.RuleId!, out KnownModRule? r))
                ? r
                : null;

            if (ruleEntry != null)
            {
                foreach (string candCfg in ruleEntry.CfgFiles)
                {
                    if (deployedCfgsByLower.TryGetValue(candCfg, out string? actual))
                    {
                        cfgFound.Add(actual);
                    }
                }
            }

            foreach (string realCfg in deployedCfgsByLower.Values)
            {
                string stemLow = Path.GetFileNameWithoutExtension(realCfg).ToLowerInvariant();
                IEnumerable<string> tokens = mod.PluginDirs.Concat(
                    mod.DllFiles.Select(d => Path.GetFileNameWithoutExtension(d) ?? "").Where(s => s.Length > 0));
                foreach (string tok in tokens)
                {
                    string tl = tok.ToLowerInvariant();
                    if (!string.IsNullOrEmpty(tl) && (tl == stemLow || stemLow.Contains(tl, StringComparison.Ordinal)))
                    {
                        cfgFound.Add(realCfg);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(mod.SourcePath) &&
                (mod.ModType.Equals("bepinex_mirror", StringComparison.OrdinalIgnoreCase) ||
                 mod.ModType.Equals("bepinex_direct", StringComparison.OrdinalIgnoreCase) ||
                 mod.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase)))
            {
                var pkgCfgDirs = new List<string> { Path.Combine(mod.SourcePath, "BepInEx", "config") };
                if (!string.IsNullOrWhiteSpace(mod.MirrorRoot))
                {
                    pkgCfgDirs.Insert(0, Path.Combine(mod.SourcePath, mod.MirrorRoot!, "BepInEx", "config"));
                }
                if (mod.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase))
                {
                    string? pDir = FindChildCaseInsensitive(mod.SourcePath, "Payload", expectDirectory: true);
                    string? pCfg = pDir != null ? FindChildCaseInsensitive(pDir, "Config", expectDirectory: true) : null;
                    if (pCfg != null)
                    {
                        pkgCfgDirs.Insert(0, pCfg);
                    }
                }
                foreach (string pcd in pkgCfgDirs)
                {
                    if (Directory.Exists(pcd))
                    {
                        try
                        {
                            foreach (string p in Directory.EnumerateFiles(pcd, "*.cfg", FastRecursiveOptions))
                            {
                                string fn = Path.GetFileName(p);
                                if (!fn.Equals("BepInEx.cfg", StringComparison.OrdinalIgnoreCase))
                                {
                                    cfgFound.Add(fn);
                                }
                            }
                        }
                        catch
                        {
                            // Ignore package cfg read error
                        }
                    }
                }
            }

            var dedupCfgs = new List<string>();
            var seenCfgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string c in cfgFound)
            {
                if (!InternalBridgeCfgs.Contains(c) && seenCfgs.Add(c))
                {
                    dedupCfgs.Add(c);
                }
            }
            mod.CfgFiles = dedupCfgs;

            if (string.IsNullOrWhiteSpace(mod.BepInExGuid))
            {
                string? knownGuid = StandaloneNpcAndRulesDb.GetKnownBepInExGuid(mod.RuleId);
                if (!string.IsNullOrWhiteSpace(knownGuid))
                {
                    mod.BepInExGuid = knownGuid;
                }
                else if (dedupCfgs.Count > 0)
                {
                    string stem = Path.GetFileNameWithoutExtension(dedupCfgs[0]);
                    if (stem.Contains('.'))
                    {
                        mod.BepInExGuid = stem;
                    }
                }
            }

            var modHeadless = new HashSet<string>(rules.HeadlessExecutables, StringComparer.OrdinalIgnoreCase);
            if (ruleEntry != null)
            {
                foreach (string h in ruleEntry.HeadlessExes)
                {
                    modHeadless.Add(h);
                }
            }

            var actions = new List<StandaloneCompanionAction>();
            if (ruleEntry != null)
            {
                foreach (KnownWebConsoleRule wc in ruleEntry.WebConsoles)
                {
                    actions.Add(new StandaloneCompanionAction
                    {
                        Kind = "open_url",
                        Action = "open_url",
                        Label = wc.Label,
                        Url = wc.Url,
                        Port = wc.Port > 0 ? wc.Port : null,
                    });
                }

                foreach (KnownGuiToolRule gt in ruleEntry.GuiTools)
                {
                    string exeName = Path.GetFileName(gt.RelPath);
                    if (modHeadless.Contains(exeName))
                    {
                        continue;
                    }
                    string relWin = gt.RelPath.Replace('/', Path.DirectorySeparatorChar);
                    var candidates = new List<string>
                    {
                        Path.Combine(paths.EffectiveManagerDataDir, "tools", mod.Id.Replace(':', '_'), relWin),
                    };
                    if (!string.IsNullOrWhiteSpace(paths.GameDir))
                    {
                        candidates.Add(Path.Combine(paths.GameDir!, relWin));
                    }
                    if (!string.IsNullOrWhiteSpace(mod.SourcePath))
                    {
                        candidates.Add(Path.Combine(mod.SourcePath, relWin));
                    }
                    string? existingExe = candidates.FirstOrDefault(File.Exists);
                    actions.Add(new StandaloneCompanionAction
                    {
                        Kind = "open_exe",
                        Action = "open_exe",
                        Label = gt.Label,
                        Target = existingExe ?? gt.RelPath,
                        Deployed = existingExe != null,
                    });
                }
            }

            if (mod.ModType.Equals("external_tool", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(mod.SourcePath) &&
                Directory.Exists(mod.SourcePath))
            {
                try
                {
                    string? exe = Directory.EnumerateFiles(mod.SourcePath, "*.exe", FastRecursiveOptions)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault(p => !modHeadless.Contains(Path.GetFileName(p)));
                    if (exe != null)
                    {
                        actions.Add(new StandaloneCompanionAction
                        {
                            Kind = "open_exe",
                            Action = "open_exe",
                            Label = $"启动 {Path.GetFileNameWithoutExtension(exe)}",
                            Target = exe,
                        });
                    }
                }
                catch
                {
                    // Ignore tool probe error
                }
            }

            if (!string.IsNullOrWhiteSpace(mod.SourcePath) &&
                (Directory.Exists(mod.SourcePath) || File.Exists(mod.SourcePath)))
            {
                actions.Add(new StandaloneCompanionAction
                {
                    Kind = "open_folder",
                    Action = "open_folder",
                    Label = "打开目录",
                    Target = mod.SourcePath,
                });
            }

            if (!string.IsNullOrWhiteSpace(mod.WorkshopId) && mod.WorkshopId!.All(char.IsDigit))
            {
                actions.Add(new StandaloneCompanionAction
                {
                    Kind = "open_workshop",
                    Action = "open_workshop",
                    Label = "工坊页面",
                    Url = $"steam://url/CommunityFilePage/{mod.WorkshopId}",
                    WorkshopId = mod.WorkshopId,
                });
            }

            mod.CompanionActions = actions;
        }
    }

    private static List<StandaloneModRecord> ScanInstalledPlugins(
        StandalonePaths paths,
        List<StandaloneModRecord> knownSourceMods,
        StandaloneNpcAndRulesDb rules)
    {
        var extraInstalled = new List<StandaloneModRecord>();
        if (string.IsNullOrWhiteSpace(paths.GameDir))
        {
            return extraInstalled;
        }

        string pluginsDir = Path.Combine(paths.GameDir!, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsDir))
        {
            return extraInstalled;
        }

        var byPdir = new Dictionary<string, List<StandaloneModRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (StandaloneModRecord wm in knownSourceMods)
        {
            foreach (string pd in wm.PluginDirs)
            {
                if (!byPdir.TryGetValue(pd, out var list))
                {
                    list = new List<StandaloneModRecord>();
                    byPdir[pd] = list;
                }
                list.Add(wm);
            }
        }

        string[] subDirs;
        string[] rootFiles;
        try
        {
            subDirs = Directory.GetDirectories(pluginsDir);
            Array.Sort(subDirs, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            rootFiles = Directory.GetFiles(pluginsDir);
            Array.Sort(rootFiles, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        }
        catch
        {
            return extraInstalled;
        }

        foreach (string entryDir in subDirs)
        {
            string folderName = Path.GetFileName(entryDir);
            if (InternalBridgePluginDirs.Contains(folderName))
            {
                continue;
            }

            var activeDlls = new List<string>();
            var disabledDlls = new List<string>();
            try
            {
                foreach (string sub in Directory.EnumerateFiles(entryDir, "*", FastRecursiveOptions))
                {
                    string fname = Path.GetFileName(sub);
                    if (fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        activeDlls.Add(fname);
                    }
                    else if (fname.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                             fname.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
                    {
                        disabledDlls.Add(fname);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible subfolder
            }

            bool isActive = activeDlls.Count > 0;
            bool isDisabled = (!isActive) && (disabledDlls.Count > 0);

            if (byPdir.TryGetValue(folderName, out List<StandaloneModRecord>? matchedWmods))
            {
                foreach (StandaloneModRecord wm in matchedWmods)
                {
                    wm.Deployed = isActive;
                    wm.IsDisabledOnDisk = isDisabled;
                }
                continue;
            }

            if (!isActive && !isDisabled)
            {
                continue;
            }

            (long sz, int fc) = ComputeDirectoryStats(entryDir);
            var inst = new StandaloneModRecord
            {
                Id = $"installed:{folderName}",
                Name = folderName,
                Source = "installed",
                WorkshopId = null,
                ModType = "bepinex_direct",
                CategoryLabel = "功能扩展",
                SizeBytes = sz,
                FileCount = fc,
                SourcePath = entryDir,
                Enabled = isActive,
                Deployed = isActive,
                PluginDirs = new List<string> { folderName },
                DllFiles = activeDlls.Union(disabledDlls, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                IsDisabledOnDisk = isDisabled,
                Summary = "已在游戏目录安装的本地功能扩展。",
            };
            MatchAndEnrichFromRules(inst, rules);
            extraInstalled.Add(inst);
        }

        foreach (string entryFile in rootFiles)
        {
            string fname = Path.GetFileName(entryFile);
            if (InternalBridgeDlls.Contains(fname))
            {
                continue;
            }
            bool endsDll = fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            bool endsDisabled = fname.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                                fname.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase);
            if (!endsDll && !endsDisabled)
            {
                continue;
            }
            if (rules.IsSharedContract(fname))
            {
                continue;
            }

            bool isActive = endsDll;
            bool isDisabled = !isActive;
            int dllPos = fname.LastIndexOf(".dll", StringComparison.OrdinalIgnoreCase);
            string stem = isDisabled && dllPos > 0 ? fname.Substring(0, dllPos) : Path.GetFileNameWithoutExtension(fname);

            bool matched = false;
            foreach (StandaloneModRecord wm in knownSourceMods)
            {
                if (wm.DllFiles.Any(d =>
                        d.Equals(fname, StringComparison.OrdinalIgnoreCase) ||
                        d.Equals($"{stem}.dll", StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(d).Equals(fname, StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(d).Equals($"{stem}.dll", StringComparison.OrdinalIgnoreCase)))
                {
                    wm.Deployed = isActive;
                    wm.IsDisabledOnDisk = isDisabled;
                    matched = true;
                }
            }
            if (matched)
            {
                continue;
            }

            long fsize = 0;
            try
            {
                fsize = new FileInfo(entryFile).Length;
            }
            catch
            {
                // Ignore stat failure
            }

            var inst = new StandaloneModRecord
            {
                Id = $"installed:{stem}",
                Name = stem,
                Source = "installed",
                WorkshopId = null,
                ModType = "bepinex_direct",
                CategoryLabel = "功能扩展",
                SizeBytes = fsize,
                FileCount = 1,
                SourcePath = entryFile,
                Enabled = isActive,
                Deployed = isActive,
                PluginDirs = new List<string>(),
                DllFiles = new List<string> { fname },
                IsDisabledOnDisk = isDisabled,
                Summary = "位于插件根目录的独立扩展文件（建议归入独立子目录）。",
            };
            MatchAndEnrichFromRules(inst, rules);
            extraInstalled.Add(inst);
        }

        return extraInstalled;
    }

    internal static (string? ModJsonPath, string? SpacesDir, bool IsDisabledOnDisk) LocateUgcManifestAndSpaces(string modDir)
    {
        string? activeJson = FindChildCaseInsensitive(modDir, "mod.json", expectDirectory: false);
        string? disabledJson = FindChildCaseInsensitive(modDir, "mod.json.fanchen_disabled", expectDirectory: false)
                               ?? FindChildCaseInsensitive(modDir, "mod.json.disabled", expectDirectory: false);
        string? activeSpaces = FindChildCaseInsensitive(modDir, "spaces", expectDirectory: true);
        string? disabledSpaces = FindChildCaseInsensitive(modDir, "spaces.fanchen_disabled", expectDirectory: true)
                                 ?? FindChildCaseInsensitive(modDir, "spaces.disabled", expectDirectory: true);

        if (activeJson != null)
        {
            return (activeJson, activeSpaces ?? disabledSpaces, false);
        }
        if (disabledJson != null)
        {
            return (disabledJson, disabledSpaces ?? activeSpaces, true);
        }
        return (null, null, false);
    }

    internal static List<(string SpaceId, string NpcFolder, string SlotDir)> ScanUgcRawSlots(string? spacesDir)
    {
        var slots = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(spacesDir) || !Directory.Exists(spacesDir))
        {
            return slots;
        }
        try
        {
            string[] spaceEntries = Directory.GetDirectories(spacesDir!);
            Array.Sort(spaceEntries, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            foreach (string spDir in spaceEntries)
            {
                string spName = Path.GetFileName(spDir);
                string[] npcEntries = Directory.GetDirectories(spDir);
                Array.Sort(npcEntries, (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
                foreach (string npcDir in npcEntries)
                {
                    slots.Add((spName, Path.GetFileName(npcDir), npcDir));
                }
            }
        }
        catch
        {
            // Return slots collected so far
        }
        return slots;
    }

    private static (List<string> PluginDirs, List<string> Contracts, List<string> DllFiles) InspectPluginsDirectory(
        string pluginsDir,
        StandaloneNpcAndRulesDb rules)
    {
        var pdirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contracts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(pluginsDir))
        {
            return (new List<string>(), new List<string>(), new List<string>());
        }

        try
        {
            foreach (string subDir in Directory.GetDirectories(pluginsDir))
            {
                string name = Path.GetFileName(subDir);
                if (InternalBridgePluginDirs.Contains(name))
                {
                    continue;
                }
                pdirs.Add(name);
                foreach (string file in Directory.EnumerateFiles(subDir, "*", FastRecursiveOptions))
                {
                    string fn = Path.GetFileName(file);
                    if (fn.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                        fn.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                        fn.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
                    {
                        dlls.Add(fn);
                    }
                }
            }

            foreach (string file in Directory.GetFiles(pluginsDir))
            {
                string fn = Path.GetFileName(file);
                if (InternalBridgeDlls.Contains(fn))
                {
                    continue;
                }
                if (fn.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    fn.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase) ||
                    fn.EndsWith(".dll.off", StringComparison.OrdinalIgnoreCase))
                {
                    if (rules.IsSharedContract(fn))
                    {
                        contracts.Add(fn);
                    }
                    else
                    {
                        dlls.Add(fn);
                    }
                }
            }
        }
        catch
        {
            // Ignore IO error
        }

        return (
            pdirs.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            contracts.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            dlls.OrderBy(x => x, StringComparer.Ordinal).ToList()
        );
    }

    private static bool HasBundledBepInExDirectory(string rootDir)
    {
        if (FindChildCaseInsensitive(rootDir, "winhttp.dll", expectDirectory: false) != null ||
            FindChildCaseInsensitive(rootDir, "doorstop_config.ini", expectDirectory: false) != null ||
            FindChildCaseInsensitive(rootDir, "dotnet", expectDirectory: true) != null)
        {
            return true;
        }
        string? bep = FindChildCaseInsensitive(rootDir, "BepInEx", expectDirectory: true);
        if (bep != null)
        {
            if (FindChildCaseInsensitive(bep, "core", expectDirectory: true) != null ||
                FindChildCaseInsensitive(bep, "unity-libs", expectDirectory: true) != null)
            {
                return true;
            }
        }
        return false;
    }

    private static string? ReadComponentTxt(string modDir)
    {
        string? comp = FindChildCaseInsensitive(modDir, "component.txt", expectDirectory: false);
        if (comp == null)
        {
            return null;
        }
        try
        {
            string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(comp));
            foreach (string ln in text.Split('\n'))
            {
                string s = ln.Trim();
                if (s.Length > 0)
                {
                    return s;
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static int? MatchReadmeFilenameRank(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || ExcludedReadmeNames.Contains(fileName))
        {
            return null;
        }
        string ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && ExcludedReadmeExtensions.Contains(ext))
        {
            return null;
        }
        for (int i = 0; i < ReadmePatterns.Length; i++)
        {
            if (StandaloneNpcAndRulesDb.WildcardMatch(fileName, ReadmePatterns[i]))
            {
                return i;
            }
        }
        return null;
    }

    private static string? FindBestDirectoryReadme(string modDir)
    {
        var searchDirs = new List<(string Dir, int Depth)> { (modDir, 0) };
        try
        {
            foreach (string child in Directory.GetDirectories(modDir))
            {
                string name = Path.GetFileName(child);
                if (!name.Equals("spaces", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("spaces.fanchen_disabled", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("bepinex", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("licenses", StringComparison.OrdinalIgnoreCase))
                {
                    searchDirs.Add((child, 1));
                }
            }
        }
        catch
        {
            // Ignore child enumeration error
        }

        var candidates = new List<(int Rank, int Depth, string NameLow, string FullPath)>();
        foreach (var (dir, depth) in searchDirs)
        {
            try
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    string fname = Path.GetFileName(file);
                    int? rank = MatchReadmeFilenameRank(fname);
                    if (rank.HasValue)
                    {
                        candidates.Add((rank.Value, depth, fname.ToLowerInvariant(), file));
                    }
                }
            }
            catch
            {
                // Ignore unreadable subdir
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        candidates.Sort((a, b) =>
        {
            int c = a.Rank.CompareTo(b.Rank);
            if (c != 0) return c;
            c = a.Depth.CompareTo(b.Depth);
            return c != 0 ? c : string.CompareOrdinal(a.NameLow, b.NameLow);
        });
        return candidates[0].FullPath;
    }

    private static string? FindFirstPriorityFile(string folder, IReadOnlyList<string> priorityNames)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return null;
        }
        try
        {
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(folder))
            {
                byName[Path.GetFileName(file)] = file;
            }
            foreach (string candidate in priorityNames)
            {
                if (byName.TryGetValue(candidate, out string? hit))
                {
                    return hit;
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static string? FindChildCaseInsensitive(string parentDir, string targetName, bool expectDirectory)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return null;
        }
        string direct = Path.Combine(parentDir, targetName);
        if (expectDirectory && Directory.Exists(direct))
        {
            return direct;
        }
        if (!expectDirectory && File.Exists(direct))
        {
            return direct;
        }

        try
        {
            string[] entries = expectDirectory ? Directory.GetDirectories(parentDir) : Directory.GetFiles(parentDir);
            foreach (string entry in entries)
            {
                if (Path.GetFileName(entry).Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static (long TotalBytes, int FileCount) ComputeDirectoryStats(string rootDir)
    {
        long totalSize = 0;
        int count = 0;
        try
        {
            var di = new DirectoryInfo(rootDir);
            foreach (FileInfo fi in di.EnumerateFiles("*", FastRecursiveOptions))
            {
                count++;
                totalSize += fi.Length;
            }
        }
        catch
        {
            // Return partial stats safely
        }
        return (totalSize, count);
    }

    private static bool HasMirrorBepInExChild(string modDir)
    {
        try
        {
            foreach (string child in Directory.GetDirectories(modDir))
            {
                string? subBep = FindChildCaseInsensitive(child, "BepInEx", expectDirectory: true);
                if (subBep != null && FindChildCaseInsensitive(subBep, "plugins", expectDirectory: true) != null)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore probe errors
        }
        return false;
    }

    private static List<string> DetectUgcSubtypes(
        bool hasSpaces,
        bool hasCine,
        bool hasAssets,
        bool hasTables,
        JsonObject? meta)
    {
        var subtypes = new List<string>();
        void AddUnique(string s)
        {
            if (!subtypes.Contains(s, StringComparer.OrdinalIgnoreCase))
            {
                subtypes.Add(s);
            }
        }

        if (hasSpaces) AddUnique("NpcAvatar");
        if (hasCine) AddUnique("CineVideo");
        if (hasAssets) AddUnique("AssetOverride");
        if (hasTables) AddUnique("TablePatch");

        if (meta?["units"] is JsonArray unitsArr)
        {
            foreach (JsonNode? n in unitsArr)
            {
                if (n is JsonObject uo)
                {
                    string kind = (StandaloneJsonHelper.GetString(uo, "kind")
                                   ?? StandaloneJsonHelper.GetString(uo, "type")
                                   ?? "").Trim();
                    string relDir = (StandaloneJsonHelper.GetString(uo, "rootDir")
                                     ?? StandaloneJsonHelper.GetString(uo, "path")
                                     ?? "").Replace('\\', '/').TrimStart('/');
                    if (kind.Equals("NpcAvatar", StringComparison.OrdinalIgnoreCase) ||
                        relDir.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase))
                    {
                        AddUnique("NpcAvatar");
                    }
                    else if (kind.Equals("CineVideo", StringComparison.OrdinalIgnoreCase) ||
                             relDir.StartsWith("cine/", StringComparison.OrdinalIgnoreCase))
                    {
                        AddUnique("CineVideo");
                    }
                    else if (kind.Equals("AssetOverride", StringComparison.OrdinalIgnoreCase) ||
                             relDir.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        AddUnique("AssetOverride");
                    }
                    else if (kind.Equals("TablePatch", StringComparison.OrdinalIgnoreCase) ||
                             relDir.StartsWith("tables/", StringComparison.OrdinalIgnoreCase))
                    {
                        AddUnique("TablePatch");
                    }
                }
            }
        }

        return subtypes;
    }

    private static string CategoryLabelForMod(StandaloneModRecord mod)
    {
        if (mod.IsNativeUgc)
        {
            if (mod.AffectsSave || mod.UgcSubtypes.Contains("TablePatch", StringComparer.OrdinalIgnoreCase))
            {
                return "配表修改";
            }
            if (mod.UgcSubtypes.Contains("CineVideo", StringComparer.OrdinalIgnoreCase) &&
                !mod.UgcSubtypes.Contains("NpcAvatar", StringComparer.OrdinalIgnoreCase))
            {
                return "过场影像";
            }
            if (mod.UgcSubtypes.Contains("AssetOverride", StringComparer.OrdinalIgnoreCase) &&
                !mod.UgcSubtypes.Contains("NpcAvatar", StringComparer.OrdinalIgnoreCase))
            {
                return "资源替换";
            }
            return "角色外观";
        }
        return CategoryLabelForType(mod.ModType);
    }

    private static string CategoryLabelForType(string modType)
    {
        if (modType.Equals("native_ugc", StringComparison.OrdinalIgnoreCase))
        {
            return "角色外观";
        }
        if (modType.Equals("external_tool", StringComparison.OrdinalIgnoreCase))
        {
            return "辅助工具";
        }
        return "功能扩展";
    }

    private static byte[] ReadFirstBytes(string filePath, int maxBytes)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int len = (int)Math.Min(maxBytes, fs.Length);
        byte[] buf = new byte[len];
        int offset = 0;
        while (offset < len)
        {
            int r = fs.Read(buf, offset, len - offset);
            if (r <= 0) break;
            offset += r;
        }
        return offset == len ? buf : buf[..offset];
    }

    /// <summary>
    /// Scans ONLY top-level *.zip files inside data/local_mods/, atomically extracts safe archives
    /// (with GB18030/UTF-8 decoding, Zip-Slip defense, and single non-reserved wrapper stripping),
    /// and moves processed archives into data/local_mods/_imported_archives/ to prevent repeat loops.
    /// Never recurses into subdirectories and never throws on corrupt/locked archives.
    /// </summary>
    public static int AutoExtractLocalModZips(StandalonePaths paths)
    {
        if (paths == null)
        {
            return 0;
        }
        StandaloneJsonHelper.EnsureCodePagesRegistered();
        paths.FillFallbacks();

        string localModsRoot = Path.Combine(paths.EffectiveManagerDataDir, "local_mods");
        if (!Directory.Exists(localModsRoot))
        {
            return 0;
        }

        string[] topZips;
        try
        {
            topZips = Directory.GetFiles(localModsRoot, "*.zip", SearchOption.TopDirectoryOnly);
            Array.Sort(topZips, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return 0;
        }

        if (topZips.Length == 0)
        {
            return 0;
        }

        int extractedCount = 0;
        string archivesDir = Path.Combine(localModsRoot, ImportedArchivesDirName);

        foreach (string zipPath in topZips)
        {
            string tempDir = Path.Combine(localModsRoot, ExtractingTempPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                if (!File.Exists(zipPath))
                {
                    continue;
                }

                // 1. Validate archive & all entries against Zip-Slip before touching disk
                var safeEntries = new List<(ZipArchiveEntry Entry, string RelPosix)>();
                bool hasZipSlipViolation = false;

                using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: StandaloneJsonHelper.GetGb18030OrFallback()))
                {
                    foreach (ZipArchiveEntry entry in za.Entries)
                    {
                        string rawFull = entry.FullName ?? "";
                        if (string.IsNullOrWhiteSpace(rawFull))
                        {
                            continue;
                        }
                        if (IsUnsafeZipEntryPath(rawFull))
                        {
                            hasZipSlipViolation = true;
                            break;
                        }

                        string decoded = StandaloneJsonHelper.NormalizeZipEntryName(rawFull);
                        if (string.IsNullOrWhiteSpace(decoded))
                        {
                            continue;
                        }
                        if (IsUnsafeZipEntryPath(decoded))
                        {
                            hasZipSlipViolation = true;
                            break;
                        }

                        string rel = decoded.TrimEnd('/');
                        if (string.IsNullOrWhiteSpace(rel) ||
                            decoded.EndsWith("/", StringComparison.Ordinal) ||
                            rel.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase) ||
                            rel.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        safeEntries.Add((entry, rel));
                    }

                    if (hasZipSlipViolation || safeEntries.Count == 0)
                    {
                        continue;
                    }

                    // 2. Atomically extract into _extracting_<guid>
                    Directory.CreateDirectory(tempDir);
                    string resolvedTempRoot = Path.GetFullPath(tempDir).TrimEnd('\\') + "\\";

                    foreach (var (entry, relPosix) in safeEntries)
                    {
                        string destPath = Path.GetFullPath(Path.Combine(tempDir, relPosix.Replace('/', Path.DirectorySeparatorChar)));
                        if (!destPath.StartsWith(resolvedTempRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            hasZipSlipViolation = true;
                            break;
                        }

                        string? parentDir = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrWhiteSpace(parentDir))
                        {
                            Directory.CreateDirectory(parentDir);
                        }
                        using Stream src = entry.Open();
                        using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                        src.CopyTo(dst);
                    }
                }

                if (hasZipSlipViolation)
                {
                    continue;
                }

                // 3. Single non-reserved wrapper directory stripping (excluding BepInEx/spaces/A1/dotnet/Payload)
                string contentRoot = ResolveUnwrappedSingleDirectory(tempDir);

                // 4. Compute safe unique slug in local_mods/
                string baseSlug = SanitizeLocalModSlug(Path.GetFileNameWithoutExtension(zipPath));
                string targetDir = Path.Combine(localModsRoot, baseSlug);
                int suffix = 2;
                while (Directory.Exists(targetDir) || File.Exists(targetDir))
                {
                    targetDir = Path.Combine(localModsRoot, $"{baseSlug}_{suffix}");
                    suffix++;
                }

                Directory.Move(contentRoot, targetDir);

                // 5. Archive original .zip into local_mods/_imported_archives/ so it is never re-extracted or deleted
                Directory.CreateDirectory(archivesDir);
                string archiveName = Path.GetFileName(zipPath);
                string archiveDest = Path.Combine(archivesDir, archiveName);
                if (File.Exists(archiveDest))
                {
                    string stem = Path.GetFileNameWithoutExtension(archiveName);
                    string ext = Path.GetExtension(archiveName);
                    int aIdx = 2;
                    while (File.Exists(archiveDest))
                    {
                        archiveDest = Path.Combine(archivesDir, $"{stem}_{aIdx}{ext}");
                        aIdx++;
                    }
                }
                File.Move(zipPath, archiveDest);
                extractedCount++;
            }
            catch
            {
                // Corrupt, partial, or locked zip: skip safely without breaking ScanAllMods
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch
                {
                    // Best effort temp dir cleanup
                }
            }
        }

        return extractedCount;
    }

    private static bool IsUnsafeZipEntryPath(string rawPath)
    {
        string normalized = rawPath.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal))
        {
            return true;
        }
        if (Path.IsPathRooted(rawPath))
        {
            return true;
        }
        foreach (string seg in normalized.Split('/'))
        {
            if (seg == ".." || seg.Contains(':'))
            {
                return true;
            }
        }
        return false;
    }

    private static string ResolveUnwrappedSingleDirectory(string extractedRoot)
    {
        try
        {
            string[] topFiles = Directory.GetFiles(extractedRoot, "*", SearchOption.TopDirectoryOnly);
            if (topFiles.Length > 0)
            {
                return extractedRoot;
            }

            string[] topDirs = Directory.GetDirectories(extractedRoot, "*", SearchOption.TopDirectoryOnly)
                .Where(d => !Path.GetFileName(d).Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (topDirs.Length == 1)
            {
                string singleName = Path.GetFileName(topDirs[0]);
                if (!string.IsNullOrWhiteSpace(singleName) && !ReservedWrapperDirs.Contains(singleName))
                {
                    return topDirs[0];
                }
            }
        }
        catch
        {
            // Keep extractedRoot on probe error
        }
        return extractedRoot;
    }

    private static string SanitizeLocalModSlug(string? rawName)
    {
        string s = (rawName ?? "").Trim();
        if (s.Length > 0)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (ch < 0x20 || ch == '/' || ch == '\\' || ch == ':' || Array.IndexOf(invalid, ch) >= 0)
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(ch);
                }
            }
            s = sb.ToString().Trim(' ', '.');
        }

        if (string.IsNullOrWhiteSpace(s) ||
            s.StartsWith("_", StringComparison.Ordinal) ||
            s.Equals(".", StringComparison.Ordinal) ||
            s.Equals("..", StringComparison.Ordinal))
        {
            s = "mod_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }
        return s;
    }

    private static int CountChar(string s, char ch)
    {
        int n = 0;
        foreach (char c in s)
        {
            if (c == ch) n++;
        }
        return n;
    }
}
