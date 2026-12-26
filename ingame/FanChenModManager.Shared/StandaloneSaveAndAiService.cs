using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

/// <summary>
/// Pure C# StorageV1 + settings.json + ainpc_custom.json snapshot backup vault
/// and BOM-preserving AI settings / Gemini 2026 model catalog / gateway health & launcher service.
/// </summary>
public static class StandaloneSaveAndAiService
{
    private const string MetaEntryName = "_fanchen_backup_meta.json";
    private static readonly Regex SafeBackupIdRegex = new(@"^[A-Za-z0-9_.\-]+$", RegexOptions.Compiled);

    private static readonly HashSet<string> ValidReasoningEfforts = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "minimal", "low", "medium", "high", "xhigh",
    };

    private static readonly IReadOnlyList<StandaloneAiModelOption> GeminiModelsCatalog = new List<StandaloneAiModelOption>
    {
        new()
        {
            Id = "gemini-3.5-flash-lite",
            Name = "gemini-3.5-flash-lite",
            Tag = "极速省钱",
            Pricing = "$0.30 / $2.50",
            RecommendedReasoningEffort = "minimal",
            Description = "极速省钱 $0.30/$2.50，默认 minimal 思考，日常高频刷对话首选。",
        },
        new()
        {
            Id = "gemini-helium",
            Name = "gemini-helium",
            Tag = "高速高频",
            Pricing = "$1.50 / $7.50",
            RecommendedReasoningEffort = "minimal",
            Description = "高速高频 $1.50/$7.50，1M 超长上下文，响应快且稳定性高。",
        },
        new()
        {
            Id = "gemini-4-hydrogen",
            Name = "gemini-4-hydrogen",
            Tag = "均衡主力",
            Pricing = "$1.50 / $7.50",
            RecommendedReasoningEffort = "low",
            Description = "均衡主力 $1.50/$7.50，综合角色扮演质量与性价比均衡。",
        },
        new()
        {
            Id = "gemini-4-neon",
            Name = "gemini-4-neon",
            Tag = "高端文笔",
            Pricing = "$3.00 / $15.00",
            RecommendedReasoningEffort = "medium",
            Description = "高端文笔 $3.00/$15.00，修仙古风文采与人物情绪演绎更细腻。",
        },
        new()
        {
            Id = "gemini-4-carbon",
            Name = "gemini-4-carbon",
            Tag = "顶级旗舰",
            Pricing = "$4.00 / $20.00",
            RecommendedReasoningEffort = "medium",
            Description = "顶级旗舰 $4.00/$20.00，最强复杂设定遵循与长线剧情推演能力。",
        },
        new()
        {
            Id = "gemini-3.8-flash",
            Name = "gemini-3.8-flash",
            Tag = "高速 Flash",
            Pricing = "Flash 档",
            RecommendedReasoningEffort = "minimal",
            Description = "高速 Flash 模型，适合需要极快流式吐字的对话场景。",
        },
    };

    private static readonly IReadOnlyList<StandaloneReasoningEffortOption> ReasoningEffortCatalog = new List<StandaloneReasoningEffortOption>
    {
        new() { Value = "", Label = "默认不覆盖", Description = "使用模型或游戏默认行为，不写入 reasoning_effort" },
        new() { Value = "none", Label = "关闭思考 (none)", Description = "最低延迟，适合纯快速响应" },
        new() { Value = "minimal", Label = "极速 (minimal)", Description = "推荐搭配 gemini-3.5-flash-lite / gemini-helium" },
        new() { Value = "low", Label = "低 (low)", Description = "推荐搭配 gemini-helium / gemini-4-hydrogen" },
        new() { Value = "medium", Label = "标准 (medium)", Description = "推荐搭配 gemini-4-neon / gemini-4-carbon" },
        new() { Value = "high", Label = "高 (high)", Description = "复杂剧情推理，响应较慢、消耗更高" },
    };

    // =========================================================================
    // 1. Save Snapshot Backup Vault (StorageV1 + saves + settings.json + ainpc_custom.json)
    // =========================================================================

    public static string GetBackupsDirectory(StandalonePaths paths)
    {
        paths.FillFallbacks();
        string dir = Path.Combine(paths.EffectiveManagerDataDir, "backups");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static List<StandaloneBackupInfo> ListBackups(StandalonePaths paths)
    {
        string bdir = GetBackupsDirectory(paths);
        var items = new List<StandaloneBackupInfo>();

        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(bdir, "*.zip");
        }
        catch
        {
            return items;
        }

        foreach (string zp in candidates)
        {
            StandaloneBackupInfo? info = TryReadBackupMeta(zp);
            if (info != null)
            {
                items.Add(info);
            }
        }

        items.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(b.CreatedAt, a.CreatedAt);
            return c != 0 ? c : string.CompareOrdinal(b.Filename, a.Filename);
        });
        return items;
    }

    public static StandaloneBackupResult CreateBackup(
        StandalonePaths paths,
        string note = "",
        string profileName = "",
        bool autoCreated = false,
        int maxAutoBackups = 10,
        bool allowWhileGameRunning = true)
    {
        paths.FillFallbacks();
        if (!allowWhileGameRunning && IsGameProcessRunningForDir(paths.GameDir))
        {
            return new StandaloneBackupResult
            {
                Ok = false,
                GameRunning = true,
                Message = "检测到游戏 WorldApart.exe 正在运行，请关闭游戏后再创建快照。",
            };
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string ts = now.ToString("yyyyMMdd_HHmmss");
        string tag = autoCreated ? "auto" : "manual";
        string shortUid = Guid.NewGuid().ToString("N").Substring(0, 6);
        string backupId = $"backup_{ts}_{tag}_{shortUid}";

        string bdir = GetBackupsDirectory(paths);
        string finalZip = Path.Combine(bdir, $"{backupId}.zip");
        string tmpZip = Path.Combine(bdir, $".{backupId}.zip.tmp");

        if (string.IsNullOrWhiteSpace(profileName))
        {
            JsonObject? st = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath);
            profileName = StandaloneJsonHelper.GetString(st, "active_profile") ?? "默认方案";
        }

        int fileCount = 0;
        bool hasSaves = false;

        try
        {
            using (var outFs = new FileStream(tmpZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var za = new ZipArchive(outFs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                if (!string.IsNullOrWhiteSpace(paths.AppDataDir) && Directory.Exists(paths.AppDataDir))
                {
                    string appDataRoot = paths.AppDataDir!;
                    foreach (string saveFolderName in new[] { "StorageV1", "saves" })
                    {
                        string saveRoot = Path.Combine(appDataRoot, saveFolderName);
                        if (!Directory.Exists(saveRoot))
                        {
                            continue;
                        }
                        foreach (string srcFile in Directory.EnumerateFiles(saveRoot, "*", SearchOption.AllDirectories))
                        {
                            string relToAppData = Path.GetRelativePath(appDataRoot, srcFile).Replace('\\', '/');
                            if (IsExcludedSaveRelPath(relToAppData))
                            {
                                continue;
                            }
                            if (TryAddFileToArchiveSharedRead(za, srcFile, $"appdata/{relToAppData}"))
                            {
                                fileCount++;
                                hasSaves = true;
                            }
                        }
                    }

                    foreach (string cfgName in new[] { "settings.json", "ainpc_custom.json" })
                    {
                        string cfgFile = Path.Combine(appDataRoot, cfgName);
                        if (File.Exists(cfgFile) && TryAddFileToArchiveSharedRead(za, cfgFile, $"appdata/{cfgName}"))
                        {
                            fileCount++;
                        }
                    }
                }

                string statePath = paths.EffectiveStatePath;
                if (File.Exists(statePath) && TryAddFileToArchiveSharedRead(za, statePath, "manager_data/manager_state.json"))
                {
                    fileCount++;
                }

                var meta = new JsonObject
                {
                    ["schema"] = "fanchen_backup_v1",
                    ["id"] = backupId,
                    ["created_at"] = now.ToString("yyyy-MM-ddTHH:mm:ss+00:00"),
                    ["note"] = (note ?? "").Trim(),
                    ["profile_name"] = string.IsNullOrWhiteSpace(profileName) ? "默认方案" : profileName.Trim(),
                    ["auto_created"] = autoCreated,
                    ["file_count"] = fileCount,
                    ["has_saves"] = hasSaves,
                };
                ZipArchiveEntry metaEntry = za.CreateEntry(MetaEntryName, CompressionLevel.Optimal);
                using Stream metaStream = metaEntry.Open();
                byte[] metaBytes = Encoding.UTF8.GetBytes(meta.ToJsonString(new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }));
                metaStream.Write(metaBytes, 0, metaBytes.Length);
            }

            File.Move(tmpZip, finalZip, overwrite: true);
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(tmpZip))
                {
                    File.Delete(tmpZip);
                }
            }
            catch
            {
                // Ignore cleanup failure
            }
            return new StandaloneBackupResult
            {
                Ok = false,
                Message = $"创建存档备份失败：{ex.Message}",
            };
        }

        if (autoCreated)
        {
            RotateAutoBackups(paths, maxAutoBackups);
        }

        StandaloneBackupInfo? createdInfo = TryReadBackupMeta(finalZip);
        return new StandaloneBackupResult
        {
            Ok = true,
            Backup = createdInfo,
            Message = $"已创建存档与配置备份（共 {fileCount} 个文件）。",
        };
    }

    public static StandaloneBackupResult RestoreBackup(
        StandalonePaths paths,
        string backupIdOrZipPath,
        bool createSafetySnapshot = true,
        bool requireGameClosed = true)
    {
        paths.FillFallbacks();
        if (requireGameClosed && IsGameProcessRunningForDir(paths.GameDir))
        {
            return new StandaloneBackupResult
            {
                Ok = false,
                GameRunning = true,
                Message = "检测到游戏 WorldApart.exe 正在运行，请先关闭游戏（或点击恢复并重启）再恢复备份。",
            };
        }

        string zipPath;
        try
        {
            zipPath = ResolveBackupZipPath(paths, backupIdOrZipPath);
        }
        catch (Exception ex)
        {
            return new StandaloneBackupResult
            {
                Ok = false,
                Message = ex.Message,
            };
        }

        // 1. Validate archive integrity & path safety before touching disk
        var validEntries = new List<string>();
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
            foreach (ZipArchiveEntry entry in za.Entries)
            {
                string norm = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(norm) || norm.EndsWith("/", StringComparison.Ordinal) || norm == MetaEntryName)
                {
                    continue;
                }
                if (!norm.StartsWith("appdata/", StringComparison.Ordinal) &&
                    !norm.StartsWith("manager_data/", StringComparison.Ordinal))
                {
                    return new StandaloneBackupResult
                    {
                        Ok = false,
                        Message = $"备份包内存在未知前缀条目：{norm}",
                    };
                }
                if (norm.Split('/').Any(seg => seg == ".." || seg.Contains(':')))
                {
                    return new StandaloneBackupResult
                    {
                        Ok = false,
                        Message = $"备份包内存在越界路径：{norm}",
                    };
                }
                validEntries.Add(norm);
            }
        }
        catch (Exception ex)
        {
            return new StandaloneBackupResult
            {
                Ok = false,
                Message = $"校验备份压缩包失败：{ex.Message}",
            };
        }

        // 2. Create pre-restore safety backup
        string? safetyId = null;
        if (createSafetySnapshot && !string.IsNullOrWhiteSpace(paths.AppDataDir) && Directory.Exists(paths.AppDataDir))
        {
            string appDir = paths.AppDataDir!;
            bool hasExisting = Directory.Exists(Path.Combine(appDir, "StorageV1")) ||
                               Directory.Exists(Path.Combine(appDir, "saves")) ||
                               File.Exists(Path.Combine(appDir, "settings.json")) ||
                               File.Exists(Path.Combine(appDir, "ainpc_custom.json"));
            if (hasExisting)
            {
                StandaloneBackupResult safetyRes = CreateBackup(
                    paths,
                    note: $"恢复 {Path.GetFileNameWithoutExtension(zipPath)} 前自动保护快照",
                    autoCreated: true,
                    allowWhileGameRunning: true);
                if (safetyRes.Ok && safetyRes.Backup != null)
                {
                    safetyId = safetyRes.Backup.Id;
                }
            }
        }

        // 3. Clean target save directories & extract entries safely
        bool hasStorageV1 = validEntries.Any(n => n.StartsWith("appdata/StorageV1/", StringComparison.Ordinal));
        bool hasSavesDir = validEntries.Any(n => n.StartsWith("appdata/saves/", StringComparison.Ordinal));

        int restoredFiles = 0;
        try
        {
            if (!string.IsNullOrWhiteSpace(paths.AppDataDir))
            {
                Directory.CreateDirectory(paths.AppDataDir!);
                if (hasStorageV1)
                {
                    string sv1 = Path.Combine(paths.AppDataDir!, "StorageV1");
                    if (Directory.Exists(sv1))
                    {
                        Directory.Delete(sv1, recursive: true);
                    }
                }
                if (hasSavesDir)
                {
                    string sv = Path.Combine(paths.AppDataDir!, "saves");
                    if (Directory.Exists(sv))
                    {
                        Directory.Delete(sv, recursive: true);
                    }
                }
            }

            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);

            foreach (ZipArchiveEntry entry in za.Entries)
            {
                string norm = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(norm) || norm.EndsWith("/", StringComparison.Ordinal) || norm == MetaEntryName)
                {
                    continue;
                }

                if (norm.StartsWith("appdata/", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(paths.AppDataDir))
                {
                    string rel = norm.Substring("appdata/".Length).TrimStart('/');
                    if (IsExcludedSaveRelPath(rel))
                    {
                        continue;
                    }
                    SafeExtractEntry(entry, rel, paths.AppDataDir!);
                    restoredFiles++;
                }
                else if (norm.StartsWith("manager_data/", StringComparison.Ordinal))
                {
                    string rel = norm.Substring("manager_data/".Length).TrimStart('/');
                    SafeExtractEntry(entry, rel, paths.EffectiveManagerDataDir);
                    restoredFiles++;
                }
            }
        }
        catch (Exception ex)
        {
            return new StandaloneBackupResult
            {
                Ok = false,
                SafetyBackupId = safetyId,
                Message = $"恢复备份过程中发生异常：{ex.Message}",
            };
        }

        return new StandaloneBackupResult
        {
            Ok = true,
            SafetyBackupId = safetyId,
            RestoredFiles = restoredFiles,
            Message = $"已成功恢复备份快照（共还原 {restoredFiles} 个文件）。",
        };
    }

    public static bool DeleteBackup(StandalonePaths paths, string backupIdOrZipPath, out string message)
    {
        try
        {
            string zipPath = ResolveBackupZipPath(paths, backupIdOrZipPath);
            File.Delete(zipPath);
            message = "已删除指定备份快照。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"删除备份失败：{ex.Message}";
            return false;
        }
    }

    public static bool IsExcludedSaveRelPath(string relPosix)
    {
        string norm = relPosix.Replace('\\', '/').TrimStart('/');
        string[] parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string p in parts)
        {
            if (p.Equals("operation.lock", StringComparison.OrdinalIgnoreCase) ||
                p.Equals(".new-game", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (parts.Any(p => p.Equals(".save-transaction", StringComparison.OrdinalIgnoreCase)) &&
            norm.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    // =========================================================================
    // 2. AI Config Manager (settings.json + ainpc_custom.json + Gemini 2026 + :18765)
    // =========================================================================

    public static IReadOnlyList<StandaloneAiModelOption> GetModelsCatalog() => GeminiModelsCatalog;

    public static IReadOnlyList<StandaloneReasoningEffortOption> GetReasoningEffortOptions() => ReasoningEffortCatalog;

    public static string MaskApiKey(string? rawToken)
    {
        string raw = (rawToken ?? "").Trim();
        if (raw.Length == 0)
        {
            return "";
        }
        if (raw.Length <= 4)
        {
            return "***";
        }
        if (raw.Length <= 10)
        {
            return $"{raw[..2]}***{raw[^2..]}";
        }
        return $"{raw[..6]}...{raw[^4..]}";
    }

    public static string? NormalizeGeminiReasoningEffort(string? model, string? effort)
    {
        string cleanEffort = (effort ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(cleanEffort) || cleanEffort is "off" or "default")
        {
            return null;
        }

        string cleanModel = (model ?? "").Trim().ToLowerInvariant();
        if (cleanModel.StartsWith("models/", StringComparison.Ordinal))
        {
            cleanModel = cleanModel.Substring("models/".Length);
        }

        if (cleanModel.StartsWith("gemini-4", StringComparison.Ordinal))
        {
            return cleanEffort is "none" or "minimal" ? "low" : cleanEffort;
        }
        if (cleanModel.StartsWith("gemini-3", StringComparison.Ordinal) ||
            cleanModel.StartsWith("gemini-helium", StringComparison.Ordinal))
        {
            return cleanEffort == "none" ? "minimal" : cleanEffort;
        }
        return cleanEffort;
    }

    public static StandaloneAiSettingsSnapshot ReadAiSettings(StandalonePaths paths)
    {
        paths.FillFallbacks();
        string appData = paths.AppDataDir ?? StandalonePaths.DefaultAppDataDir();
        string settingsPath = Path.Combine(appData, "settings.json");
        string customPath = Path.Combine(appData, "ainpc_custom.json");

        var snap = new StandaloneAiSettingsSnapshot
        {
            SettingsPath = settingsPath,
            CustomPath = customPath,
            SettingsExists = File.Exists(settingsPath),
            CustomExists = File.Exists(customPath),
        };

        if (snap.SettingsExists)
        {
            JsonObject? data = StandaloneJsonHelper.TryParseJsonObjectFile(settingsPath);
            if (data == null)
            {
                snap.Error = "读取 settings.json 失败：JSON 格式无效";
            }
            else
            {
                (JsonObject? parentNode, JsonObject? fieldsNode) = LocateAiNpcNodes(data, createIfMissing: false);
                string rawUrl = StandaloneJsonHelper.GetString(fieldsNode, "url")
                                ?? StandaloneJsonHelper.GetString(data, "customApiUrl")
                                ?? StandaloneJsonHelper.GetString(data, "apiUrl")
                                ?? "";
                string trimmedUrl = rawUrl.Trim();
                string rawApiKey = StandaloneJsonHelper.GetString(fieldsNode, "apiKey") ?? "";
                string model = StandaloneJsonHelper.GetString(fieldsNode, "model")
                               ?? StandaloneJsonHelper.GetString(data, "customModelName")
                               ?? "";
                int ctxSize = StandaloneJsonHelper.GetInt(fieldsNode, "contextSize",
                    StandaloneJsonHelper.GetInt(fieldsNode, "context_size", 65536));
                int mode = StandaloneJsonHelper.GetInt(parentNode, "mode",
                    StandaloneJsonHelper.GetInt(fieldsNode, "mode", 1));
                int timeout = StandaloneJsonHelper.GetInt(fieldsNode, "timeout",
                    StandaloneJsonHelper.GetInt(parentNode, "timeout", 60));

                snap.Mode = mode;
                snap.Url = rawUrl;
                snap.UrlTrimmed = trimmedUrl;
                snap.UrlHasWhitespace = !string.Equals(rawUrl, trimmedUrl, StringComparison.Ordinal);
                snap.Model = model;
                snap.ContextSize = ctxSize;
                snap.HasApiKey = !string.IsNullOrWhiteSpace(rawApiKey);
                snap.ApiKeyMasked = MaskApiKey(rawApiKey);
                snap.ResponseTimeoutSeconds = timeout > 0 ? timeout : 60;
            }
        }

        if (snap.CustomExists)
        {
            JsonObject? cdata = StandaloneJsonHelper.TryParseJsonObjectFile(customPath);
            if (cdata != null)
            {
                if (cdata.ContainsKey("max_tokens") && cdata["max_tokens"] != null)
                {
                    snap.MaxTokens = StandaloneJsonHelper.GetInt(cdata, "max_tokens", 0);
                }
                if (cdata.ContainsKey("structured_output") && cdata["structured_output"] != null)
                {
                    snap.StructuredOutput = StandaloneJsonHelper.GetBool(cdata, "structured_output", false);
                }
                if (cdata["extra_body"] is JsonObject eb)
                {
                    snap.ReasoningEffort = StandaloneJsonHelper.GetString(eb, "reasoning_effort") ?? "";
                }
                int customTimeout = StandaloneJsonHelper.GetInt(cdata, "timeout", 0);
                if (customTimeout > 0)
                {
                    snap.ResponseTimeoutSeconds = customTimeout;
                }
            }
        }

        return snap;
    }

    public static StandaloneAiSettingsSnapshot UpdateAiSettings(
        StandalonePaths paths,
        string? url = null,
        string? model = null,
        int? contextSize = null,
        string? apiKey = null,
        int? mode = null,
        string? reasoningEffort = null,
        int? maxTokens = null,
        int? responseTimeoutSeconds = null,
        bool trimUrl = true)
    {
        paths.FillFallbacks();
        string appData = paths.AppDataDir ?? StandalonePaths.DefaultAppDataDir();
        Directory.CreateDirectory(appData);
        string settingsPath = Path.Combine(appData, "settings.json");
        string customPath = Path.Combine(appData, "ainpc_custom.json");

        try
        {
            bool touchSettings = url != null || model != null || contextSize.HasValue ||
                                 !string.IsNullOrWhiteSpace(apiKey) || mode.HasValue ||
                                 responseTimeoutSeconds.HasValue || (trimUrl && File.Exists(settingsPath));

            if (touchSettings)
            {
                JsonObject data = File.Exists(settingsPath)
                    ? (StandaloneJsonHelper.TryParseJsonObjectFile(settingsPath)
                       ?? throw new InvalidOperationException("settings.json 格式损坏，已拒绝覆盖以保护现有配置"))
                    : new JsonObject();

                (JsonObject? parentNode, JsonObject? fieldsNode) = LocateAiNpcNodes(data, createIfMissing: true);
                JsonObject pNode = parentNode!;
                JsonObject fNode = fieldsNode!;

                if (url != null)
                {
                    fNode["url"] = trimUrl ? url.Trim() : url;
                }
                else if (trimUrl && fNode["url"] is JsonValue uv && uv.TryGetValue<string>(out string? existingUrl) && existingUrl != null)
                {
                    fNode["url"] = existingUrl.Trim();
                }

                if (model != null)
                {
                    fNode["model"] = model.Trim();
                }

                if (contextSize.HasValue && contextSize.Value > 0)
                {
                    fNode["contextSize"] = contextSize.Value;
                }

                if (mode.HasValue)
                {
                    pNode["mode"] = mode.Value;
                }

                if (!string.IsNullOrWhiteSpace(apiKey) && !apiKey!.Contains("***", StringComparison.Ordinal) && !apiKey.Contains("...", StringComparison.Ordinal))
                {
                    fNode["apiKey"] = apiKey.Trim();
                }

                if (responseTimeoutSeconds.HasValue && responseTimeoutSeconds.Value > 0)
                {
                    fNode["timeout"] = responseTimeoutSeconds.Value;
                }

                StandaloneJsonHelper.AtomicWriteJson(settingsPath, data, preserveExistingBom: true);
            }

            bool touchCustom = reasoningEffort != null || maxTokens.HasValue || responseTimeoutSeconds.HasValue;
            if (touchCustom)
            {
                JsonObject cdata = File.Exists(customPath)
                    ? (StandaloneJsonHelper.TryParseJsonObjectFile(customPath)
                       ?? throw new InvalidOperationException("ainpc_custom.json 格式损坏，已拒绝覆盖以保护 _examples"))
                    : new JsonObject();

                if (maxTokens.HasValue)
                {
                    if (maxTokens.Value <= 0)
                    {
                        cdata.Remove("max_tokens");
                    }
                    else
                    {
                        cdata["max_tokens"] = maxTokens.Value;
                    }
                }

                if (reasoningEffort != null)
                {
                    string eff = reasoningEffort.Trim().ToLowerInvariant();
                    JsonObject eb = cdata["extra_body"] is JsonObject existingEb
                        ? existingEb
                        : new JsonObject();

                    if (string.IsNullOrEmpty(eff) || eff is "default" or "off")
                    {
                        eb.Remove("reasoning_effort");
                        if (eb.Count > 0 || cdata.ContainsKey("extra_body"))
                        {
                            cdata["extra_body"] = eb;
                        }
                    }
                    else
                    {
                        if (!ValidReasoningEfforts.Contains(eff))
                        {
                            throw new ArgumentException($"无效的思考等级: {eff}");
                        }
                        eb["reasoning_effort"] = eff;
                        cdata["extra_body"] = eb;
                    }
                }

                if (responseTimeoutSeconds.HasValue && responseTimeoutSeconds.Value > 0)
                {
                    cdata["timeout"] = responseTimeoutSeconds.Value;
                }

                StandaloneJsonHelper.AtomicWriteJson(customPath, cdata, preserveExistingBom: true);
            }
        }
        catch (Exception ex)
        {
            StandaloneAiSettingsSnapshot errSnap = ReadAiSettings(paths);
            errSnap.Error = ex.Message;
            return errSnap;
        }

        return ReadAiSettings(paths);
    }

    public static StandaloneAiSettingsSnapshot ApplyRecommendedTimeout90s(StandalonePaths paths)
    {
        // Also opportunistically update BuWenFanChen.cfg timeout key if present on disk
        if (!string.IsNullOrWhiteSpace(paths.BepInExConfigDir) && Directory.Exists(paths.BepInExConfigDir))
        {
            foreach (string cfgName in new[] { "BuWenFanChen.cfg", "org.buwenfanchen.mod.cfg" })
            {
                string cfgPath = Path.Combine(paths.BepInExConfigDir!, cfgName);
                if (File.Exists(cfgPath))
                {
                    TryUpdateExistingCfgTimeoutKey(cfgPath, 90);
                }
            }
        }
        return UpdateAiSettings(paths, responseTimeoutSeconds: 90, trimUrl: true);
    }

    public static StandaloneAiSettingsSnapshot SyncToLocalGateway(
        StandalonePaths paths,
        string? gatewayUrl = null,
        string? model = null)
    {
        string targetUrl = string.IsNullOrWhiteSpace(gatewayUrl)
            ? (string.IsNullOrWhiteSpace(paths.AiGatewayUrl) ? "http://127.0.0.1:18765/v1" : paths.AiGatewayUrl)
            : gatewayUrl!;
        return UpdateAiSettings(
            paths,
            url: targetUrl.Trim(),
            model: string.IsNullOrWhiteSpace(model) ? null : model,
            mode: 1,
            trimUrl: true);
    }

    public static async Task<bool> CheckGatewayHealthAsync(string? gatewayUrl = null, int timeoutMs = 600)
    {
        int port = ExtractPort(gatewayUrl, 18765);
        try
        {
            using var client = new TcpClient();
            Task connectTask = client.ConnectAsync("127.0.0.1", port);
            Task completed = await Task.WhenAny(connectTask, Task.Delay(Math.Max(100, timeoutMs))).ConfigureAwait(false);
            return completed == connectTask && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsGatewayOnline(string? gatewayUrl = null, int timeoutMs = 450)
    {
        return CheckGatewayHealthAsync(gatewayUrl, timeoutMs).GetAwaiter().GetResult();
    }

    public static bool TryStartBackgroundGateway(StandalonePaths paths, out string message)
    {
        paths.FillFallbacks();
        if (IsGatewayOnline(paths.AiGatewayUrl, 350))
        {
            message = "本地 AI 统一网关已处于在线运行状态 (:18765)。";
            return true;
        }

        string? appPy = ResolveAppPyPath(paths);
        if (string.IsNullOrWhiteSpace(appPy) || !File.Exists(appPy))
        {
            message = "未找到凡尘模组盒子桌面端入口 (app.py)，请先从桌面端启动一次以建立路径桥接。";
            return false;
        }

        string? pythonRunner = ResolveSilentPythonExecutable(paths.PythonExe);
        if (string.IsNullOrWhiteSpace(pythonRunner))
        {
            message = "未检测到可用的 Python 运行环境，请手动打开凡尘模组盒子桌面端。";
            return false;
        }

        try
        {
            string workDir = Path.GetDirectoryName(Path.GetFullPath(appPy!)) ?? Environment.CurrentDirectory;
            var psi = new ProcessStartInfo
            {
                FileName = pythonRunner!,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            psi.ArgumentList.Add(appPy!);
            psi.ArgumentList.Add("--no-browser");
            if (!string.IsNullOrWhiteSpace(paths.BridgeFilePath) && File.Exists(paths.BridgeFilePath))
            {
                psi.ArgumentList.Add("--bridge");
                psi.ArgumentList.Add(paths.BridgeFilePath!);
                psi.Environment["FANCHEN_BRIDGE_PATH"] = paths.BridgeFilePath!;
            }
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            Process? proc = Process.Start(psi);
            if (proc == null)
            {
                message = "启动后台本地网关进程失败。";
                return false;
            }

            message = "已在后台静默拉起本地 AI 统一网关 (:18765)，约 1-2 秒后就绪。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动后台网关异常：{ex.Message}";
            return false;
        }
    }

    // =========================================================================
    // Internal Helpers
    // =========================================================================

    private static (JsonObject? ParentAiNpc, JsonObject? FieldsNode) LocateAiNpcNodes(JsonObject root, bool createIfMissing)
    {
        if (root["ainpc"] is JsonObject ainpc)
        {
            if (ainpc["custom"] is JsonObject custom &&
                (custom.ContainsKey("url") || custom.ContainsKey("apiKey") || custom.ContainsKey("model") || custom.ContainsKey("contextSize")))
            {
                return (ainpc, custom);
            }
            return (ainpc, ainpc);
        }

        if (root.ContainsKey("url") || root.ContainsKey("apiKey") || root.ContainsKey("model") || root.ContainsKey("contextSize"))
        {
            return (root, root);
        }

        if (createIfMissing)
        {
            var created = new JsonObject { ["mode"] = 1 };
            root["ainpc"] = created;
            return (created, created);
        }

        return (null, null);
    }

    private static void TryUpdateExistingCfgTimeoutKey(string cfgPath, int timeoutSec)
    {
        try
        {
            string text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(cfgPath));
            string currentSec = "General";
            foreach (string rawLine in text.Split('\n'))
            {
                string s = rawLine.Trim();
                if (s.StartsWith("[", StringComparison.Ordinal) && s.EndsWith("]", StringComparison.Ordinal))
                {
                    currentSec = s.Substring(1, s.Length - 2).Trim();
                    continue;
                }
                if (s.Length == 0 || s.StartsWith("#", StringComparison.Ordinal) || s.StartsWith(";", StringComparison.Ordinal))
                {
                    continue;
                }
                int eq = s.IndexOf('=');
                if (eq > 0)
                {
                    string key = s.Substring(0, eq).Trim();
                    if (key.Equals("Timeout", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("TimeoutSeconds", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("RequestTimeout", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("ApiTimeout", StringComparison.OrdinalIgnoreCase))
                    {
                        StandaloneConflictEngine.LosslessUpdateOrInsertCfgValue(cfgPath, currentSec, key, timeoutSec.ToString());
                        return;
                    }
                }
            }
        }
        catch
        {
            // Ignore optional cfg timeout sync failure
        }
    }

    private static string? ResolveAppPyPath(StandalonePaths paths)
    {
        if (!string.IsNullOrWhiteSpace(paths.AppPy) && File.Exists(paths.AppPy))
        {
            return paths.AppPy;
        }
        if (!string.IsNullOrWhiteSpace(paths.ManagerRoot))
        {
            string cand = Path.Combine(paths.ManagerRoot!, "app.py");
            if (File.Exists(cand))
            {
                return cand;
            }
        }
        if (!string.IsNullOrWhiteSpace(paths.ManagerDataDir))
        {
            try
            {
                DirectoryInfo? parent = Directory.GetParent(paths.ManagerDataDir!.TrimEnd('\\', '/'));
                if (parent != null)
                {
                    string cand = Path.Combine(parent.FullName, "app.py");
                    if (File.Exists(cand))
                    {
                        return cand;
                    }
                }
            }
            catch
            {
                // Ignore parent lookup failure
            }
        }
        return null;
    }

    private static string? ResolveSilentPythonExecutable(string? configuredPythonExe)
    {
        if (!string.IsNullOrWhiteSpace(configuredPythonExe))
        {
            if (Path.IsPathRooted(configuredPythonExe))
            {
                string? dir = Path.GetDirectoryName(configuredPythonExe!);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    string pywSibling = Path.Combine(dir, "pythonw.exe");
                    if (File.Exists(pywSibling))
                    {
                        return pywSibling;
                    }
                }
                if (File.Exists(configuredPythonExe))
                {
                    return configuredPythonExe;
                }
            }
            else
            {
                return configuredPythonExe;
            }
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string exeName in new[] { "pythonw.exe", "python.exe", "pyw.exe" })
        {
            foreach (string seg in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string cand = Path.Combine(seg.Trim(), exeName);
                    if (File.Exists(cand))
                    {
                        return cand;
                    }
                }
                catch
                {
                    // Skip malformed PATH segment
                }
            }
        }

        return null;
    }

    private static int ExtractPort(string? url, int fallbackPort)
    {
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url!.Trim(), UriKind.Absolute, out Uri? uri) && uri.Port > 0)
        {
            return uri.Port;
        }
        return fallbackPort;
    }

    private static bool TryAddFileToArchiveSharedRead(ZipArchive za, string srcPath, string entryName)
    {
        try
        {
            using var srcFs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            ZipArchiveEntry entry = za.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream dst = entry.Open();
            srcFs.CopyTo(dst);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static StandaloneBackupInfo? TryReadBackupMeta(string zipPath)
    {
        if (!File.Exists(zipPath) || !zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        try
        {
            var fi = new FileInfo(zipPath);
            JsonObject? meta = null;
            int fileCount = 0;
            bool hasSaves = false;

            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                foreach (ZipArchiveEntry entry in za.Entries)
                {
                    string norm = entry.FullName.Replace('\\', '/');
                    if (norm == MetaEntryName)
                    {
                        using Stream s = entry.Open();
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        meta = JsonNode.Parse(StandaloneJsonHelper.DecodeTextBytes(ms.ToArray())) as JsonObject;
                        continue;
                    }
                    if (!norm.EndsWith("/", StringComparison.Ordinal))
                    {
                        fileCount++;
                        if (norm.StartsWith("appdata/StorageV1/", StringComparison.Ordinal) ||
                            norm.StartsWith("appdata/saves/", StringComparison.Ordinal))
                        {
                            hasSaves = true;
                        }
                    }
                }
            }

            string id = StandaloneJsonHelper.GetString(meta, "id") ?? Path.GetFileNameWithoutExtension(fi.Name);
            string createdAt = StandaloneJsonHelper.GetString(meta, "created_at")
                               ?? new DateTimeOffset(fi.LastWriteTimeUtc).ToString("yyyy-MM-ddTHH:mm:ss+00:00");

            return new StandaloneBackupInfo
            {
                Id = id,
                Filename = fi.Name,
                ZipPath = fi.FullName,
                CreatedAt = createdAt,
                SizeBytes = fi.Length,
                Note = StandaloneJsonHelper.GetString(meta, "note") ?? "",
                ProfileName = StandaloneJsonHelper.GetString(meta, "profile_name") ?? "",
                AutoCreated = StandaloneJsonHelper.GetBool(meta, "auto_created", false),
                FileCount = StandaloneJsonHelper.GetInt(meta, "file_count", fileCount),
                HasSaves = StandaloneJsonHelper.GetBool(meta, "has_saves", hasSaves),
            };
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveBackupZipPath(StandalonePaths paths, string backupIdOrZipPath)
    {
        string raw = (backupIdOrZipPath ?? "").Trim();
        if (string.IsNullOrEmpty(raw))
        {
            throw new ArgumentException("未指定备份标识或路径。");
        }

        // Allow direct full path to a .zip file (e.g. passed via FanChenRestartHelper --restore-backup <zipPath>)
        if (Path.IsPathRooted(raw) && raw.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(raw))
        {
            return Path.GetFullPath(raw);
        }

        if (raw.Contains("..") || raw.Contains('/') || raw.Contains('\\') || !SafeBackupIdRegex.IsMatch(raw))
        {
            throw new ArgumentException($"无效的备份标识：{backupIdOrZipPath}");
        }

        string bdir = Path.GetFullPath(GetBackupsDirectory(paths));
        string directName = raw.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? raw : $"{raw}.zip";
        string directPath = Path.GetFullPath(Path.Combine(bdir, directName));
        if (!directPath.StartsWith(bdir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("非法的备份文件路径");
        }
        if (File.Exists(directPath))
        {
            return directPath;
        }

        foreach (string zp in Directory.GetFiles(bdir, "*.zip"))
        {
            StandaloneBackupInfo? meta = TryReadBackupMeta(zp);
            if (meta != null &&
                (string.Equals(meta.Id, raw, StringComparison.Ordinal) ||
                 string.Equals(meta.Filename, raw, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Path.GetFileNameWithoutExtension(zp), raw, StringComparison.OrdinalIgnoreCase)))
            {
                return Path.GetFullPath(zp);
            }
        }

        throw new FileNotFoundException($"未找到指定的备份快照：{raw}");
    }

    private static void SafeExtractEntry(ZipArchiveEntry entry, string relPath, string targetRoot)
    {
        if (string.IsNullOrWhiteSpace(relPath) || relPath.Split('/').Any(seg => seg == ".." || seg.Contains(':')))
        {
            throw new InvalidOperationException($"备份包内包含越界路径：{entry.FullName}");
        }
        string resolvedRoot = Path.GetFullPath(targetRoot).TrimEnd('\\') + "\\";
        string dest = Path.GetFullPath(Path.Combine(targetRoot, relPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!dest.StartsWith(resolvedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"备份解压目标越界：{entry.FullName}");
        }

        string? parent = Path.GetDirectoryName(dest);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }
        using Stream src = entry.Open();
        using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private static void RotateAutoBackups(StandalonePaths paths, int maxAutoBackups)
    {
        if (maxAutoBackups < 1)
        {
            return;
        }
        List<StandaloneBackupInfo> autoItems = ListBackups(paths).Where(b => b.AutoCreated).ToList();
        if (autoItems.Count <= maxAutoBackups)
        {
            return;
        }
        foreach (StandaloneBackupInfo stale in autoItems.Skip(maxAutoBackups))
        {
            try
            {
                if (File.Exists(stale.ZipPath))
                {
                    File.Delete(stale.ZipPath);
                }
            }
            catch
            {
                // Best effort auto-backup rotation
            }
        }
    }

    public static bool IsGameProcessRunningForDir(string? gameDir)
    {
        try
        {
            Process[] procs = Process.GetProcessesByName("WorldApart");
            if (procs.Length == 0)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(gameDir))
            {
                foreach (Process p in procs) p.Dispose();
                return true;
            }

            string targetRoot = Path.GetFullPath(gameDir!).TrimEnd('\\');
            bool matched = false;
            foreach (Process p in procs)
            {
                try
                {
                    string? exeFile = p.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(exeFile))
                    {
                        matched = true;
                    }
                    else
                    {
                        string? parent = Path.GetDirectoryName(Path.GetFullPath(exeFile));
                        if (string.Equals(parent?.TrimEnd('\\'), targetRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = true;
                        }
                    }
                }
                catch
                {
                    // Elevated or inaccessible process info -> conservatively only match if no fake gameDir
                }
                finally
                {
                    p.Dispose();
                }
            }
            return matched;
        }
        catch
        {
            return false;
        }
    }
}
