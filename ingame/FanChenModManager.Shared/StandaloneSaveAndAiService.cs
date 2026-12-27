using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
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
            RecommendedReasoningEffort = "low",
            Description = "高速 Flash 模型，推荐 low 思考档位，适合需要极快流式吐字的对话场景。",
        },
    };

    private static readonly Regex SecretBearerRegex = new(@"(Bearer\s+)([A-Za-z0-9_\-\.]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SecretQueryKeyRegex = new(@"([?&]key=)([^&\s""']+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SecretAIzaRegex = new(@"\b(AIza[A-Za-z0-9_\-]{12,})\b", RegexOptions.Compiled);
    private static readonly Regex SecretAqRegex = new(@"\b(AQ\.[A-Za-z0-9_\-\.]{10,})\b", RegexOptions.Compiled);
    private static readonly Regex SecretSkRegex = new(@"\b(sk-[A-Za-z0-9_\-]{12,})\b", RegexOptions.Compiled);
    private static readonly Regex ModelVersionNumberRegex = new(@"(?:^|[-_/a-z])(\d+)(?:\.(\d+))?(?=$|[-_a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] NonChatModelKeywords =
    {
        "embedding",
        "whisper",
        "tts",
        "dall-e",
        "moderation",
        "rerank",
        "bge-",
        "imagen",
        "veo",
        "aqa",
        "audio",
        "transcribe",
        "-image",
        "nano-banana",
        "lyria",
        "genie-",
        "robotics",
        "computer-use",
        "deep-research",
        "-live",
        "live-translate",
        "gemini-decision",
        "antigravity",
        "-customtools",
        "video",
        "cogvideo",
        "wan2",
        "wan-",
        "cosyvoice",
        "fish-speech",
        "sensevoice",
        "funasr",
        "index-tts",
        "asr",
    };

    private static readonly IReadOnlyList<StandaloneAiProviderPreset> ProviderPresetsCatalog = new List<StandaloneAiProviderPreset>
    {
        new()
        {
            Id = "deepseek",
            DisplayName = "DeepSeek 官方",
            DefaultBaseUrl = "https://api.deepseek.com/v1",
            SupportsReasoningEffort = false,
            Hint = "国内直连稳定，推荐 deepseek-flash (V4.1-Flash · 1M 上下文) 作为日常对话主力。",
            Models = new List<StandaloneAiModelOption>
            {
                new()
                {
                    Id = "deepseek-flash",
                    Name = "deepseek-flash",
                    Tag = "高速主力",
                    Pricing = "V4.1-Flash · 1M",
                    RecommendedReasoningEffort = "",
                    Description = "DeepSeek V4.1-Flash 高速主力，1M 超长上下文，国内直连低延迟首选。",
                },
                new()
                {
                    Id = "deepseek-v4-pro",
                    Name = "deepseek-v4-pro",
                    Tag = "深度旗舰",
                    Pricing = "V4-Pro",
                    RecommendedReasoningEffort = "",
                    Description = "DeepSeek V4-Pro 深度旗舰模型，适合复杂剧情与长线设定推演。",
                },
            },
        },
        new()
        {
            Id = "gemini",
            DisplayName = "Google Gemini",
            DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
            SupportsReasoningEffort = true,
            Hint = "支持官方 OpenAI 兼容端点或配合本地 AI 统一网关 (:18765) 使用思考等级控制。",
            Models = GeminiModelsCatalog,
        },
        new()
        {
            Id = "qwen",
            DisplayName = "通义千问 (阿里云)",
            DefaultBaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1",
            SupportsReasoningEffort = false,
            Hint = "阿里云百炼 OpenAI 兼容接口，国内低延迟直连，推荐 qwen3.8-flash 或 qwen3.7-plus。",
            Models = new List<StandaloneAiModelOption>
            {
                new()
                {
                    Id = "qwen3.8-flash",
                    Name = "qwen3.8-flash",
                    Tag = "高速经济",
                    Pricing = "百万上下文",
                    RecommendedReasoningEffort = "",
                    Description = "通义千问 3.8 Flash，百万上下文与极速响应兼备，日常高频对话优选。",
                },
                new()
                {
                    Id = "qwen3.7-plus",
                    Name = "qwen3.7-plus",
                    Tag = "均衡主力",
                    Pricing = "均衡档",
                    RecommendedReasoningEffort = "",
                    Description = "通义千问 3.7 Plus 均衡主力，中文角色扮演与语感自然稳定。",
                },
                new()
                {
                    Id = "qwen4-max",
                    Name = "qwen4-max",
                    Tag = "旗舰文笔",
                    Pricing = "旗舰档",
                    RecommendedReasoningEffort = "",
                    Description = "通义千问 4 Max 旗舰模型，修仙古风文采与复杂设定推演力强。",
                },
                new()
                {
                    Id = "qwen-plus",
                    Name = "qwen-plus",
                    Tag = "经典兼容",
                    Pricing = "稳定别名",
                    RecommendedReasoningEffort = "",
                    Description = "阿里云百炼官方常青兼容别名，自动指向现役 Plus 稳定版。",
                },
            },
        },
        new()
        {
            Id = "siliconflow",
            DisplayName = "硅基流动",
            DefaultBaseUrl = "https://api.siliconflow.cn/v1",
            SupportsReasoningEffort = false,
            Hint = "国内多模型聚合平台，模型名通常带组织前缀（如 deepseek-ai/DeepSeek-V4-Flash）。",
            Models = new List<StandaloneAiModelOption>
            {
                new()
                {
                    Id = "deepseek-ai/DeepSeek-V4-Flash",
                    Name = "deepseek-ai/DeepSeek-V4-Flash",
                    Tag = "高速主力",
                    Pricing = "V4-Flash",
                    RecommendedReasoningEffort = "",
                    Description = "硅基流动托管 DeepSeek V4 Flash，响应快、性价比高。",
                },
                new()
                {
                    Id = "deepseek-ai/DeepSeek-V4-Pro",
                    Name = "deepseek-ai/DeepSeek-V4-Pro",
                    Tag = "深度旗舰",
                    Pricing = "V4-Pro",
                    RecommendedReasoningEffort = "",
                    Description = "硅基流动托管 DeepSeek V4 Pro，擅长复杂人物设定与长线剧情。",
                },
                new()
                {
                    Id = "Qwen/Qwen3.6-35B-A3B",
                    Name = "Qwen/Qwen3.6-35B-A3B",
                    Tag = "轻量优选",
                    Pricing = "MoE 轻量",
                    RecommendedReasoningEffort = "",
                    Description = "轻量高性价比 MoE 模型，吞吐快且中文对话连贯自然。",
                },
                new()
                {
                    Id = "Qwen/Qwen3.5-122B-A10B",
                    Name = "Qwen/Qwen3.5-122B-A10B",
                    Tag = "古风大参",
                    Pricing = "122B MoE",
                    RecommendedReasoningEffort = "",
                    Description = "大参数开源主力，中文古风文采与角色扮演表现出色。",
                },
            },
        },
        new()
        {
            Id = "doubao",
            DisplayName = "火山豆包 (方舟)",
            DefaultBaseUrl = "https://ark.cn-beijing.volces.com/api/v3",
            SupportsReasoningEffort = false,
            UsesCustomEndpointHint = true,
            Hint = "火山方舟常使用自定义推理接入点 ID（如 ep-2026xxxx）或官方模型 ID，支持直接保留自定义模型名。",
            Models = new List<StandaloneAiModelOption>
            {
                new()
                {
                    Id = "doubao-seed-2.1-turbo",
                    Name = "doubao-seed-2.1-turbo",
                    Tag = "性价比主力",
                    Pricing = "Seed 2.1 Turbo",
                    RecommendedReasoningEffort = "",
                    Description = "豆包 Seed 2.1 Turbo 性价比主力，中文口语与修仙古风自然。",
                },
                new()
                {
                    Id = "doubao-seed-2.1-pro",
                    Name = "doubao-seed-2.1-pro",
                    Tag = "旗舰推理",
                    Pricing = "Seed 2.1 Pro",
                    RecommendedReasoningEffort = "",
                    Description = "豆包 Seed 2.1 Pro 旗舰推理模型，复杂多角色剧情演绎更稳。",
                },
                new()
                {
                    Id = "doubao-seed-2.1-lite",
                    Name = "doubao-seed-2.1-lite",
                    Tag = "极速轻量",
                    Pricing = "Seed 2.1 Lite",
                    RecommendedReasoningEffort = "",
                    Description = "极速轻量对话档，低延迟高频闲聊优选。",
                },
            },
        },
        new()
        {
            Id = "openai_compat",
            DisplayName = "OpenAI 兼容 / 自定义",
            DefaultBaseUrl = "https://api.openai.com/v1",
            SupportsReasoningEffort = false,
            UsesCustomEndpointHint = true,
            Hint = "适配任何 OpenAI 协议中转站、第三方聚合站或本地模型服务，支持自动拉取或直接填写模型名。",
            Models = new List<StandaloneAiModelOption>
            {
                new()
                {
                    Id = "gpt-6.2-sol",
                    Name = "gpt-6.2-sol",
                    Tag = "均衡主力",
                    Pricing = "Sol 主力",
                    RecommendedReasoningEffort = "",
                    Description = "GPT-6.2 Sol 均衡主力，指令遵循与长上下文对话稳定性优异。",
                },
                new()
                {
                    Id = "gpt-6.3-astra",
                    Name = "gpt-6.3-astra",
                    Tag = "旗舰推理",
                    Pricing = "Astra 旗舰",
                    RecommendedReasoningEffort = "",
                    Description = "GPT-6.3 Astra 旗舰推理模型，擅长复杂世界观设定与长线推演。",
                },
                new()
                {
                    Id = "gpt-5.4-mini",
                    Name = "gpt-5.4-mini",
                    Tag = "轻量省钱",
                    Pricing = "经济档",
                    RecommendedReasoningEffort = "",
                    Description = "轻量省钱档，适合高频快速日常对话场景。",
                },
            },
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

        bool hasSteamCloud = false;
        if (!string.IsNullOrWhiteSpace(paths.AppDataDir))
        {
            string vdfPath = Path.Combine(paths.AppDataDir!, "StorageV1", "steam_autocloud.vdf");
            hasSteamCloud = File.Exists(vdfPath) ||
                            validEntries.Any(n => n.Equals("appdata/StorageV1/steam_autocloud.vdf", StringComparison.OrdinalIgnoreCase));
        }

        string baseMsg = $"已成功恢复备份快照（共还原 {restoredFiles} 个文件）。";
        if (hasSteamCloud)
        {
            baseMsg += "下次启动若 Steam 提示云存档冲突，请选择上传本地文件以保留本次回滚结果。";
        }

        return new StandaloneBackupResult
        {
            Ok = true,
            SafetyBackupId = safetyId,
            RestoredFiles = restoredFiles,
            Message = baseMsg,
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

    public static IReadOnlyList<StandaloneAiProviderPreset> GetProviderPresets() => ProviderPresetsCatalog;

    public static StandaloneAiProviderPreset GetProviderPreset(string? providerId)
    {
        string target = (providerId ?? "").Trim();
        foreach (StandaloneAiProviderPreset p in ProviderPresetsCatalog)
        {
            if (p.Id.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }
        return ProviderPresetsCatalog[^1];
    }

    public static bool IsLocalGatewayUrl(string? baseUrl)
    {
        string clean = (baseUrl ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
        {
            return false;
        }
        if (Uri.TryCreate(clean, UriKind.Absolute, out Uri? uri))
        {
            string host = uri.Host.ToLowerInvariant();
            return host is "127.0.0.1" or "localhost" or "::1";
        }
        string low = clean.ToLowerInvariant();
        return low.Contains("127.0.0.1", StringComparison.Ordinal) ||
               low.Contains("localhost", StringComparison.Ordinal);
    }

    public static bool IsGeminiModel(string? modelName)
    {
        string m = (modelName ?? "").Trim().ToLowerInvariant();
        if (m.StartsWith("models/", StringComparison.Ordinal))
        {
            m = m.Substring("models/".Length);
        }
        return m.StartsWith("gemini-", StringComparison.Ordinal);
    }

    /// <summary>
    /// Detects provider ID with strict priority:
    /// 1) URL host/domain match (googleapis -> gemini, deepseek -> deepseek, dashscope/aliyuncs -> qwen,
    ///    siliconflow -> siliconflow, volces/volcengine -> doubao);
    /// 2) Local gateway (127.0.0.1/localhost) disambiguated by model prefix;
    /// 3) Fallback to "openai_compat".
    /// </summary>
    public static string DetectProvider(string? baseUrl, string? modelName)
    {
        string cleanUrl = (baseUrl ?? "").Trim();
        string cleanModel = (modelName ?? "").Trim();
        string host = "";

        if (!string.IsNullOrEmpty(cleanUrl) && Uri.TryCreate(cleanUrl, UriKind.Absolute, out Uri? uri))
        {
            host = uri.Host.ToLowerInvariant();
        }
        else
        {
            host = cleanUrl.ToLowerInvariant();
        }

        // Priority 1: URL domain match (always beats model prefix so siliconflow.cn + deepseek-ai/... -> siliconflow!)
        if (!string.IsNullOrEmpty(host))
        {
            if (host.Contains("googleapis.com", StringComparison.Ordinal))
            {
                return "gemini";
            }
            if (host.Contains("deepseek.com", StringComparison.Ordinal))
            {
                return "deepseek";
            }
            if (host.Contains("dashscope.aliyuncs.com", StringComparison.Ordinal) ||
                host.Contains("aliyuncs.com", StringComparison.Ordinal))
            {
                return "qwen";
            }
            if (host.Contains("siliconflow.cn", StringComparison.Ordinal) ||
                host.Contains("siliconflow.com", StringComparison.Ordinal))
            {
                return "siliconflow";
            }
            if (host.Contains("volces.com", StringComparison.Ordinal) ||
                host.Contains("volcengine.com", StringComparison.Ordinal))
            {
                return "doubao";
            }
        }

        // Priority 2: Local gateway (127.0.0.1 / localhost / ::1) or empty URL -> infer by model prefix
        if (IsLocalGatewayUrl(cleanUrl) || string.IsNullOrEmpty(cleanUrl))
        {
            string mLow = cleanModel.ToLowerInvariant();
            if (IsGeminiModel(mLow))
            {
                return "gemini";
            }
            if (mLow.StartsWith("deepseek-ai/", StringComparison.Ordinal) ||
                mLow.StartsWith("pro/deepseek-ai/", StringComparison.Ordinal) ||
                mLow.StartsWith("qwen/", StringComparison.Ordinal))
            {
                return "siliconflow";
            }
            if (mLow.StartsWith("deepseek", StringComparison.Ordinal))
            {
                return "deepseek";
            }
            if (mLow.StartsWith("qwen", StringComparison.Ordinal))
            {
                return "qwen";
            }
            if (mLow.StartsWith("doubao", StringComparison.Ordinal) ||
                mLow.StartsWith("ep-", StringComparison.Ordinal))
            {
                return "doubao";
            }
        }

        // Priority 3: Generic OpenAI-compatible relay / custom endpoint
        return "openai_compat";
    }

    public static string NormalizeChatCompletionsUrl(string? rawBaseUrl)
    {
        string raw = (rawBaseUrl ?? "").Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return "";
        }

        string query = "";
        int qIdx = raw.IndexOf('?');
        if (qIdx >= 0)
        {
            query = raw.Substring(qIdx);
            raw = raw.Substring(0, qIdx);
        }

        string trimmed = raw.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + query;
        }

        return $"{trimmed}/chat/completions{query}";
    }

    public static string NormalizeModelsListUrl(string? rawBaseUrl)
    {
        string raw = (rawBaseUrl ?? "").Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return "";
        }

        string query = "";
        int qIdx = raw.IndexOf('?');
        if (qIdx >= 0)
        {
            query = raw.Substring(qIdx);
            raw = raw.Substring(0, qIdx);
        }

        string trimmed = raw.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(0, trimmed.Length - "/chat/completions".Length).TrimEnd('/');
        }
        else if (trimmed.EndsWith("/completions", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(0, trimmed.Length - "/completions".Length).TrimEnd('/');
        }

        if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + query;
        }

        return $"{trimmed}/models{query}";
    }

    public static string SanitizeSecretText(string? text, string? rawApiKey = null, int maxLen = 320)
    {
        string cleaned = text ?? "";
        if (!string.IsNullOrWhiteSpace(rawApiKey))
        {
            string trimmedKey = rawApiKey!.Trim();
            if (trimmedKey.Length >= 4)
            {
                cleaned = cleaned.Replace(trimmedKey, MaskApiKey(trimmedKey), StringComparison.Ordinal);
            }
        }

        cleaned = SecretBearerRegex.Replace(cleaned, m => m.Groups[1].Value + MaskApiKey(m.Groups[2].Value));
        cleaned = SecretQueryKeyRegex.Replace(cleaned, m => m.Groups[1].Value + MaskApiKey(m.Groups[2].Value));
        cleaned = SecretAIzaRegex.Replace(cleaned, m => MaskApiKey(m.Groups[1].Value));
        cleaned = SecretAqRegex.Replace(cleaned, m => MaskApiKey(m.Groups[1].Value));
        cleaned = SecretSkRegex.Replace(cleaned, m => MaskApiKey(m.Groups[1].Value));
        cleaned = cleaned.Trim();

        if (maxLen > 0 && cleaned.Length > maxLen)
        {
            return cleaned.Substring(0, maxLen) + "...";
        }
        return cleaned;
    }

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

        if (cleanModel.StartsWith("gemini-4", StringComparison.Ordinal) ||
            cleanModel.StartsWith("gemini-3.8", StringComparison.Ordinal) ||
            cleanModel.StartsWith("gemini-3.9", StringComparison.Ordinal) ||
            (cleanModel.StartsWith("gemini-", StringComparison.Ordinal) &&
             cleanModel.Contains("-pro", StringComparison.Ordinal)))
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

    public const string ProviderKeysFileName = "ai_provider_keys.json";

    public static string GetProviderKeysFilePath(StandalonePaths paths)
    {
        paths.FillFallbacks();
        return Path.Combine(paths.EffectiveManagerDataDir, ProviderKeysFileName);
    }

    public static bool IsMaskedOrInvalidApiKey(string? rawApiKey)
    {
        string trimmed = (rawApiKey ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }
        if (trimmed.Contains("...", StringComparison.Ordinal) ||
            trimmed.Contains("***", StringComparison.Ordinal))
        {
            return true;
        }
        bool allStars = true;
        foreach (char c in trimmed)
        {
            if (c != '*')
            {
                allStars = false;
                break;
            }
        }
        return allStars;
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

        string currentRawApiKey = "";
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
                currentRawApiKey = rawApiKey.Trim();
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
                snap.HasApiKey = !string.IsNullOrWhiteSpace(currentRawApiKey);
                snap.ApiKeyMasked = MaskApiKey(currentRawApiKey);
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
                    bool thinkingDisabledObj = eb["thinking"] is JsonObject thObj &&
                                               string.Equals(StandaloneJsonHelper.GetString(thObj, "type"), "disabled", StringComparison.OrdinalIgnoreCase);
                    bool enableThinkingFalse = eb.ContainsKey("enable_thinking") &&
                                               eb["enable_thinking"] != null &&
                                               !StandaloneJsonHelper.GetBool(eb, "enable_thinking", true);
                    snap.DisableThinking = thinkingDisabledObj || enableThinkingFalse;
                }
                int customTimeout = StandaloneJsonHelper.GetInt(cdata, "timeout", 0);
                if (customTimeout > 0)
                {
                    snap.ResponseTimeoutSeconds = customTimeout;
                }
            }
        }

        string detectedProvider = NormalizeProviderId(DetectProvider(snap.UrlTrimmed, snap.Model));
        StandaloneAiProviderPreset preset = GetProviderPreset(detectedProvider);
        snap.ProviderId = detectedProvider;
        snap.ProviderDisplayName = preset.DisplayName;
        snap.IsLocalGateway = IsLocalGatewayUrl(snap.UrlTrimmed);
        snap.SupportsReasoningEffort = detectedProvider.Equals("gemini", StringComparison.OrdinalIgnoreCase);

        Dictionary<string, string> vault = LoadProviderKeysMap(paths);
        if (vault.TryGetValue(detectedProvider, out string? savedForCurrent) && !IsMaskedOrInvalidApiKey(savedForCurrent))
        {
            snap.HasDedicatedKeyForProvider = true;
        }
        else if (!snap.HasApiKey || IsMaskedOrInvalidApiKey(currentRawApiKey))
        {
            snap.HasDedicatedKeyForProvider = false;
        }
        else
        {
            bool belongsToOtherProvider = vault.Any(kv =>
                !kv.Key.Equals(detectedProvider, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(kv.Value, currentRawApiKey, StringComparison.Ordinal));
            snap.HasDedicatedKeyForProvider = !belongsToOtherProvider;
        }

        return snap;
    }

    /// <summary>
    /// Saves a real (non-empty, non-masked) API key into both game settings.json (preserving all other fields)
    /// and the local per-provider vault data/ai_provider_keys.json[normalizedProviderId].
    /// </summary>
    public static StandaloneAiSettingsSnapshot SaveProviderApiKey(
        StandalonePaths paths,
        string providerId,
        string rawApiKey)
    {
        paths.FillFallbacks();
        if (IsMaskedOrInvalidApiKey(rawApiKey))
        {
            StandaloneAiSettingsSnapshot errSnap = ReadAiSettings(paths);
            errSnap.Error = "API Key 不能为空或包含脱敏占位符，请粘贴真实密钥后保存。";
            return errSnap;
        }

        string trimmedKey = rawApiKey.Trim();
        string normProvider = NormalizeProviderId(
            string.IsNullOrWhiteSpace(providerId) ? ReadAiSettings(paths).ProviderId : providerId);

        Dictionary<string, string> vault = LoadProviderKeysMap(paths);
        vault[normProvider] = trimmedKey;
        SaveProviderKeysMap(paths, vault);

        return UpdateAiSettings(paths, apiKey: trimmedKey, trimUrl: true);
    }

    public static StandaloneAiSettingsSnapshot SwitchProviderPreset(
        StandalonePaths paths,
        string providerId,
        string? model = null)
    {
        paths.FillFallbacks();
        StandaloneAiSettingsSnapshot beforeSnap = ReadAiSettings(paths);
        string currentProvider = NormalizeProviderId(beforeSnap.ProviderId);
        string currentRawKey = ReadRawApiKeyInMemory(paths);

        StandaloneAiProviderPreset preset = GetProviderPreset(providerId);
        string targetProvider = NormalizeProviderId(preset.Id);
        string? chosenModel = !string.IsNullOrWhiteSpace(model)
            ? model!.Trim()
            : preset.Models.FirstOrDefault()?.Id;

        Dictionary<string, string> vault = LoadProviderKeysMap(paths);
        bool vaultChanged = false;

        // 1. Archive current provider's real key before switching away (avoiding mis-attributing another provider's key)
        if (!IsMaskedOrInvalidApiKey(currentRawKey) && !string.IsNullOrEmpty(currentProvider))
        {
            bool ownedByAnotherProvider = !vault.ContainsKey(currentProvider) && vault.Any(kv =>
                !kv.Key.Equals(currentProvider, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(kv.Value, currentRawKey, StringComparison.Ordinal));
            if (!ownedByAnotherProvider)
            {
                if (!vault.TryGetValue(currentProvider, out string? existingArchived) ||
                    !string.Equals(existingArchived, currentRawKey, StringComparison.Ordinal))
                {
                    vault[currentProvider] = currentRawKey;
                    vaultChanged = true;
                }
            }
        }

        if (vaultChanged)
        {
            SaveProviderKeysMap(paths, vault);
        }

        // 2. Restore target provider's dedicated key if saved; otherwise NEVER clear existing key in settings.json
        string? restoredTargetKey = null;
        if (vault.TryGetValue(targetProvider, out string? savedTarget) && !IsMaskedOrInvalidApiKey(savedTarget))
        {
            restoredTargetKey = savedTarget;
        }

        return UpdateAiSettings(
            paths,
            url: preset.DefaultBaseUrl,
            model: chosenModel,
            apiKey: restoredTargetKey,
            mode: 1,
            reasoningEffort: null,
            trimUrl: true);
    }

    private static string NormalizeProviderId(string? providerId)
    {
        string raw = (providerId ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw))
        {
            return "openai_compat";
        }
        return raw;
    }

    private static Dictionary<string, string> LoadProviderKeysMap(StandalonePaths paths)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string keyPath = GetProviderKeysFilePath(paths);
            if (!File.Exists(keyPath))
            {
                return map;
            }
            JsonObject? root = StandaloneJsonHelper.TryParseJsonObjectFile(keyPath);
            if (root == null)
            {
                return map;
            }

            JsonObject sourceObj = root["providers"] is JsonObject provObj ? provObj : root;
            foreach (var kv in sourceObj)
            {
                if (kv.Key.Equals("schema_version", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals("updated_at", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals("providers", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string val = (StandaloneJsonHelper.GetString(sourceObj, kv.Key) ?? "").Trim();
                if (!IsMaskedOrInvalidApiKey(val))
                {
                    map[NormalizeProviderId(kv.Key)] = val;
                }
            }
        }
        catch
        {
            // Never throw or leak secrets on unreadable vault
        }
        return map;
    }

    private static void SaveProviderKeysMap(StandalonePaths paths, Dictionary<string, string> keys)
    {
        string keyPath = GetProviderKeysFilePath(paths);
        var provObj = new JsonObject();
        foreach (var kv in keys.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsMaskedOrInvalidApiKey(kv.Value))
            {
                provObj[NormalizeProviderId(kv.Key)] = kv.Value.Trim();
            }
        }
        var root = new JsonObject
        {
            ["schema_version"] = 1,
            ["updated_at"] = StandaloneJsonHelper.NowIsoUtc(),
            ["providers"] = provObj,
        };
        StandaloneJsonHelper.AtomicWriteJson(keyPath, root, preserveExistingBom: false);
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
        bool trimUrl = true,
        bool? disableThinking = null)
    {
        paths.FillFallbacks();
        string appData = paths.AppDataDir ?? StandalonePaths.DefaultAppDataDir();
        Directory.CreateDirectory(appData);
        string settingsPath = Path.Combine(appData, "settings.json");
        string customPath = Path.Combine(appData, "ainpc_custom.json");

        try
        {
            string effectiveUrl = url != null ? (trimUrl ? url.Trim() : url) : "";
            string effectiveModel = model != null ? model.Trim() : "";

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

                if (!IsMaskedOrInvalidApiKey(apiKey))
                {
                    fNode["apiKey"] = apiKey!.Trim();
                }

                if (responseTimeoutSeconds.HasValue && responseTimeoutSeconds.Value > 0)
                {
                    fNode["timeout"] = responseTimeoutSeconds.Value;
                }

                effectiveUrl = StandaloneJsonHelper.GetString(fNode, "url") ?? effectiveUrl;
                effectiveModel = StandaloneJsonHelper.GetString(fNode, "model") ?? effectiveModel;

                StandaloneJsonHelper.AtomicWriteJson(settingsPath, data, preserveExistingBom: true);
            }
            else if (File.Exists(settingsPath))
            {
                StandaloneAiSettingsSnapshot curSnap = ReadAiSettings(paths);
                effectiveUrl = string.IsNullOrEmpty(effectiveUrl) ? curSnap.UrlTrimmed : effectiveUrl;
                effectiveModel = string.IsNullOrEmpty(effectiveModel) ? curSnap.Model : effectiveModel;
            }

            string effectiveProvider = DetectProvider(effectiveUrl, effectiveModel);
            bool effectiveIsGemini = effectiveProvider.Equals("gemini", StringComparison.OrdinalIgnoreCase) ||
                                     IsGeminiModel(effectiveModel);
            bool effectiveIsQwen = effectiveProvider.Equals("qwen", StringComparison.OrdinalIgnoreCase) ||
                                   effectiveModel.Trim().StartsWith("qwen", StringComparison.OrdinalIgnoreCase);
            bool effectiveIsDeepSeekOrDoubao = effectiveProvider.Equals("deepseek", StringComparison.OrdinalIgnoreCase) ||
                                               effectiveProvider.Equals("doubao", StringComparison.OrdinalIgnoreCase) ||
                                               effectiveModel.Trim().StartsWith("deepseek", StringComparison.OrdinalIgnoreCase) ||
                                               effectiveModel.Trim().StartsWith("doubao", StringComparison.OrdinalIgnoreCase);

            // Always sanitize cross-provider stale extra_body fields when provider/URL/model changes!
            bool shouldSanitizeCrossProviderFields = (url != null || model != null) && File.Exists(customPath);

            bool touchCustom = reasoningEffort != null || maxTokens.HasValue || responseTimeoutSeconds.HasValue ||
                               disableThinking.HasValue || shouldSanitizeCrossProviderFields;
            if (touchCustom)
            {
                JsonObject cdata = File.Exists(customPath)
                    ? (StandaloneJsonHelper.TryParseJsonObjectFile(customPath)
                       ?? throw new InvalidOperationException("ainpc_custom.json 格式损坏，已拒绝覆盖以保护 _examples"))
                    : new JsonObject();

                bool customChanged = false;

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
                    customChanged = true;
                }

                // Cross-provider cleanup inside extra_body (prevents HTTP 400 when switching Gemini <-> DeepSeek/Qwen/Doubao)
                if (shouldSanitizeCrossProviderFields && cdata["extra_body"] is JsonObject existingCleanEb)
                {
                    if (!effectiveIsGemini && existingCleanEb.Remove("reasoning_effort"))
                    {
                        customChanged = true;
                    }
                    if (effectiveIsGemini)
                    {
                        if (existingCleanEb.Remove("thinking")) customChanged = true;
                        if (existingCleanEb.Remove("enable_thinking")) customChanged = true;
                    }
                    else if (effectiveIsQwen)
                    {
                        if (existingCleanEb.Remove("thinking")) customChanged = true;
                    }
                    else if (effectiveIsDeepSeekOrDoubao)
                    {
                        if (existingCleanEb.Remove("enable_thinking")) customChanged = true;
                    }
                    else
                    {
                        if (existingCleanEb.Remove("thinking")) customChanged = true;
                        if (existingCleanEb.Remove("enable_thinking")) customChanged = true;
                    }
                }

                if (reasoningEffort != null)
                {
                    string eff = reasoningEffort.Trim().ToLowerInvariant();
                    JsonObject eb = cdata["extra_body"] is JsonObject existingEb
                        ? existingEb
                        : new JsonObject();

                    if (string.IsNullOrEmpty(eff) || eff is "default" or "off" || !effectiveIsGemini)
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
                        string? normEff = NormalizeGeminiReasoningEffort(effectiveModel, eff);
                        if (string.IsNullOrEmpty(normEff))
                        {
                            eb.Remove("reasoning_effort");
                        }
                        else
                        {
                            eb["reasoning_effort"] = normEff;
                        }
                        eb.Remove("thinking");
                        eb.Remove("enable_thinking");
                        cdata["extra_body"] = eb;
                    }
                    customChanged = true;
                }

                if (disableThinking.HasValue)
                {
                    JsonObject eb = cdata["extra_body"] is JsonObject existingEb
                        ? existingEb
                        : new JsonObject();

                    if (disableThinking.Value)
                    {
                        if (effectiveIsQwen)
                        {
                            eb["enable_thinking"] = false;
                            eb.Remove("thinking");
                            eb.Remove("reasoning_effort");
                        }
                        else if (effectiveIsDeepSeekOrDoubao)
                        {
                            eb["thinking"] = new JsonObject { ["type"] = "disabled" };
                            eb.Remove("enable_thinking");
                            eb.Remove("reasoning_effort");
                        }
                    }
                    else
                    {
                        eb.Remove("thinking");
                        eb.Remove("enable_thinking");
                    }

                    cdata["extra_body"] = eb;
                    customChanged = true;
                }

                if (responseTimeoutSeconds.HasValue && responseTimeoutSeconds.Value > 0)
                {
                    cdata["timeout"] = responseTimeoutSeconds.Value;
                    customChanged = true;
                }

                if (customChanged)
                {
                    StandaloneJsonHelper.AtomicWriteJson(customPath, cdata, preserveExistingBom: true);
                }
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
            psi.ArgumentList.Add("--parent-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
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

            message = "已在后台静默拉起本地 AI 统一网关 (:18765)，正在等待就绪...";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动后台网关异常：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Thread-safe, non-blocking live AI connection test reading the real API key strictly in memory.
    /// Never leaks plaintext apiKey in results/errors, and never sends reasoning_effort to non-Gemini endpoints.
    /// </summary>
    public static async Task<StandaloneAiTestResult> TestAiConnectionAsync(
        StandalonePaths paths,
        string? overrideUrl = null,
        string? overrideModel = null,
        string? overrideApiKey = null,
        string? overrideReasoningEffort = null,
        int timeoutSeconds = 15,
        CancellationToken cancellationToken = default)
    {
        paths.FillFallbacks();
        var sw = Stopwatch.StartNew();

        StandaloneAiSettingsSnapshot snap = ReadAiSettings(paths);
        string rawUrl = !string.IsNullOrWhiteSpace(overrideUrl) ? overrideUrl!.Trim() : snap.UrlTrimmed;
        string model = !string.IsNullOrWhiteSpace(overrideModel) ? overrideModel!.Trim() : snap.Model.Trim();
        string rawApiKey = (!string.IsNullOrWhiteSpace(overrideApiKey) &&
                            !overrideApiKey!.Contains("***", StringComparison.Ordinal) &&
                            !overrideApiKey.Contains("...", StringComparison.Ordinal))
            ? overrideApiKey.Trim()
            : ReadRawApiKeyInMemory(paths);

        string providerId = DetectProvider(rawUrl, model);
        bool isLocalGateway = IsLocalGatewayUrl(rawUrl);

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new StandaloneAiTestResult
            {
                Ok = false,
                ProviderId = providerId,
                Model = model,
                Message = "未配置 AI 接口地址，请先选择服务商或填写 Base URL。",
            };
        }
        if (string.IsNullOrWhiteSpace(model))
        {
            return new StandaloneAiTestResult
            {
                Ok = false,
                ProviderId = providerId,
                EndpointUrl = NormalizeChatCompletionsUrl(rawUrl),
                Message = "未配置模型名称，请先选择预设模型或输入模型名。",
            };
        }

        string endpointUrl = NormalizeChatCompletionsUrl(rawUrl);
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out Uri? targetUri) ||
            (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
        {
            return new StandaloneAiTestResult
            {
                Ok = false,
                ProviderId = providerId,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Model = model,
                Message = "接口地址格式无效，请确认以 http:// 或 https:// 开头。",
            };
        }

        var bodyObj = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "Reply OK",
                },
            },
            ["max_tokens"] = 16,
            ["temperature"] = 0,
        };

        // Guardrail: ONLY attach reasoning_effort for Gemini or local gateway forwarding to Gemini.
        bool allowReasoningEffort = providerId.Equals("gemini", StringComparison.OrdinalIgnoreCase) ||
                                    (isLocalGateway && IsGeminiModel(model));
        string? sentEffort = null;
        if (allowReasoningEffort)
        {
            string rawEffort = overrideReasoningEffort != null ? overrideReasoningEffort : snap.ReasoningEffort;
            string? normEffort = NormalizeGeminiReasoningEffort(model, rawEffort);
            if (!string.IsNullOrEmpty(normEffort))
            {
                bodyObj["reasoning_effort"] = normEffort;
                sentEffort = normEffort;
            }
        }

        int clampedTimeoutSec = Math.Clamp(timeoutSeconds, 3, 60);

        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = !isLocalGateway,
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(clampedTimeoutSec),
            };

            async Task<(bool IsSuccess, int StatusCode, string RespText)> SendOnceAsync(JsonObject payloadObj)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, targetUri)
                {
                    Content = new StringContent(payloadObj.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrWhiteSpace(rawApiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawApiKey);
                }
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
                string text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return (resp.IsSuccessStatusCode, (int)resp.StatusCode, text);
            }

            (bool isSuccess, int statusCode, string respText) = await SendOnceAsync(bodyObj).ConfigureAwait(false);
            bool autoAdaptedLow = false;

            if (!isSuccess &&
                statusCode == 400 &&
                string.Equals(sentEffort, "minimal", StringComparison.OrdinalIgnoreCase) &&
                respText.Contains("Thinking level MINIMAL is not supported", StringComparison.OrdinalIgnoreCase))
            {
                bodyObj["reasoning_effort"] = "low";
                (isSuccess, statusCode, respText) = await SendOnceAsync(bodyObj).ConfigureAwait(false);
                autoAdaptedLow = isSuccess;
            }

            sw.Stop();

            if (isSuccess)
            {
                string reply = ExtractChatReplyPreview(respText);
                string cleanReply = SanitizeSecretText(reply, rawApiKey, 120);
                string adaptSuffix = autoAdaptedLow ? "（已自动适配 low 思考档位）" : "";
                return new StandaloneAiTestResult
                {
                    Ok = true,
                    HttpStatus = statusCode,
                    ElapsedMs = (int)sw.ElapsedMilliseconds,
                    ProviderId = providerId,
                    EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                    Model = model,
                    ReplyPreview = cleanReply,
                    Message = string.IsNullOrEmpty(cleanReply)
                        ? $"连接成功（HTTP {statusCode}，耗时 {sw.ElapsedMilliseconds} ms）{adaptSuffix}"
                        : $"连接成功（HTTP {statusCode}，耗时 {sw.ElapsedMilliseconds} ms）{adaptSuffix}：{cleanReply}",
                };
            }

            string errDetail = SanitizeSecretText(ExtractApiErrorPreview(respText), rawApiKey, 180);
            string diagnosis = statusCode switch
            {
                401 or 403 => "鉴权失败：请检查 API Key 是否有效、余额是否充足，或切换服务商后是否已更换对应密钥。",
                400 => "请求参数被上游拒绝：请检查模型名称是否正确或接口协议是否兼容。",
                404 => "接口路径未找到：请检查 Base URL 是否包含正确版本路径（如 /v1）。",
                429 => "请求频率受限或额度已耗尽。",
                >= 500 => "上游服务端暂时异常，请稍后重试。",
                _ => "上游返回错误。",
            };

            return new StandaloneAiTestResult
            {
                Ok = false,
                HttpStatus = statusCode,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                ProviderId = providerId,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Model = model,
                Message = string.IsNullOrEmpty(errDetail)
                    ? $"连接失败（HTTP {statusCode}，{sw.ElapsedMilliseconds} ms）：{diagnosis}"
                    : $"连接失败（HTTP {statusCode}，{sw.ElapsedMilliseconds} ms）：{diagnosis}（{errDetail}）",
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new StandaloneAiTestResult
            {
                Ok = false,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                ProviderId = providerId,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Model = model,
                Message = isLocalGateway
                    ? $"连接超时（>{clampedTimeoutSec}s）：请确认本地网关 (:18765) 已启动且上游网络通畅。"
                    : $"连接超时（>{clampedTimeoutSec}s）：请检查网络连通性或系统代理设置。",
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            string cleanErr = SanitizeSecretText(ex.InnerException?.Message ?? ex.Message, rawApiKey, 180);
            return new StandaloneAiTestResult
            {
                Ok = false,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                ProviderId = providerId,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Model = model,
                Message = isLocalGateway
                    ? $"无法连接本地网关（{cleanErr}），请先点击「启动本地网关」。"
                    : $"网络连接失败：{cleanErr}",
            };
        }
    }

    /// <summary>
    /// Thread-safe, evergreen online chat model list fetcher calling OpenAI-compatible GET .../models.
    /// Reads the real API key strictly in memory, bypasses system proxy for loopback, sanitizes all errors,
    /// filters out non-chat models, deduplicates, sorts newest-first, and caps at 12 models.
    /// </summary>
    public static async Task<StandaloneAiModelsFetchResult> FetchAvailableModelsAsync(
        StandalonePaths paths,
        string? overrideUrl = null,
        string? overrideApiKey = null,
        int timeoutSeconds = 10,
        CancellationToken cancellationToken = default)
    {
        paths.FillFallbacks();
        var sw = Stopwatch.StartNew();

        StandaloneAiSettingsSnapshot snap = ReadAiSettings(paths);
        string rawUrl = !string.IsNullOrWhiteSpace(overrideUrl) ? overrideUrl!.Trim() : snap.UrlTrimmed;
        string rawApiKey = (!string.IsNullOrWhiteSpace(overrideApiKey) &&
                            !overrideApiKey!.Contains("***", StringComparison.Ordinal) &&
                            !overrideApiKey.Contains("...", StringComparison.Ordinal))
            ? overrideApiKey.Trim()
            : ReadRawApiKeyInMemory(paths);

        bool isLocalGateway = IsLocalGatewayUrl(rawUrl);

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new StandaloneAiModelsFetchResult
            {
                Ok = false,
                Message = "未配置 AI 接口地址，请先选择服务商或填写 Base URL。",
            };
        }

        string endpointUrl = NormalizeModelsListUrl(rawUrl);
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out Uri? targetUri) ||
            (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
        {
            return new StandaloneAiModelsFetchResult
            {
                Ok = false,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Message = "接口地址格式无效，请确认以 http:// 或 https:// 开头。",
            };
        }

        int clampedTimeoutSec = Math.Clamp(timeoutSeconds, 3, 30);

        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = !isLocalGateway,
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(clampedTimeoutSec),
            };
            using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
            if (!string.IsNullOrWhiteSpace(rawApiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawApiKey);
            }

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            string respText = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            sw.Stop();
            int statusCode = (int)resp.StatusCode;

            if (resp.IsSuccessStatusCode)
            {
                (List<string> models, int totalChatCount) = ParseChatModelIdsFromModelsResponse(respText, maxCount: 24);
                if (models.Count == 0)
                {
                    return new StandaloneAiModelsFetchResult
                    {
                        Ok = false,
                        HttpStatus = statusCode,
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                        Message = "接口未返回可用对话模型列表，请直接在下方输入框手填模型名。",
                    };
                }

                string msg = totalChatCount > models.Count
                    ? $"已在线拉取 {models.Count} / 共 {totalChatCount} 个对话模型（按最新优先，耗时 {sw.ElapsedMilliseconds} ms）。"
                    : $"已在线拉取 {models.Count} 个可用对话模型（耗时 {sw.ElapsedMilliseconds} ms）。";

                return new StandaloneAiModelsFetchResult
                {
                    Ok = true,
                    HttpStatus = statusCode,
                    ElapsedMs = (int)sw.ElapsedMilliseconds,
                    EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                    Models = models,
                    Message = msg,
                };
            }

            if (statusCode is 404 or 405 or 501)
            {
                return new StandaloneAiModelsFetchResult
                {
                    Ok = false,
                    HttpStatus = statusCode,
                    ElapsedMs = (int)sw.ElapsedMilliseconds,
                    EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                    Message = "该接口不支持自动拉取模型列表，请直接在下方输入框手填模型名。",
                };
            }

            string errDetail = SanitizeSecretText(ExtractApiErrorPreview(respText), rawApiKey, 180);
            string diagnosis = statusCode switch
            {
                401 or 403 => "鉴权失败：请检查 API Key 是否有效，或切换服务商后是否已更换对应密钥。",
                429 => "请求频率受限或额度不足。",
                >= 500 => "上游服务端暂时异常，请稍后重试。",
                _ => "该接口暂未返回模型列表，请直接在下方输入框手填模型名。",
            };

            return new StandaloneAiModelsFetchResult
            {
                Ok = false,
                HttpStatus = statusCode,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Message = string.IsNullOrEmpty(errDetail)
                    ? $"拉取模型失败（HTTP {statusCode}，{sw.ElapsedMilliseconds} ms）：{diagnosis}"
                    : $"拉取模型失败（HTTP {statusCode}，{sw.ElapsedMilliseconds} ms）：{diagnosis}（{errDetail}）",
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new StandaloneAiModelsFetchResult
            {
                Ok = false,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Message = isLocalGateway
                    ? $"拉取模型超时（>{clampedTimeoutSec}s）：请确认本地网关 (:18765) 已启动且网络通畅。"
                    : $"拉取模型超时（>{clampedTimeoutSec}s）：请检查网络或代理设置。",
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            string cleanErr = SanitizeSecretText(ex.InnerException?.Message ?? ex.Message, rawApiKey, 180);
            return new StandaloneAiModelsFetchResult
            {
                Ok = false,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
                EndpointUrl = SanitizeSecretText(endpointUrl, rawApiKey),
                Message = isLocalGateway
                    ? $"无法连接本地网关（{cleanErr}），请先点击「启动本地网关」。"
                    : $"拉取模型列表失败：{cleanErr}",
            };
        }
    }

    private static (List<string> Models, int TotalChatCount) ParseChatModelIdsFromModelsResponse(string respText, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(respText))
        {
            return (new List<string>(), 0);
        }

        try
        {
            JsonNode? root = JsonNode.Parse(respText);
            JsonArray? items = null;
            if (root is JsonObject obj)
            {
                items = obj["data"] as JsonArray ?? obj["models"] as JsonArray;
            }
            else if (root is JsonArray arr)
            {
                items = arr;
            }

            if (items == null || items.Count == 0)
            {
                return (new List<string>(), 0);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<(string Id, long Created, int Index)>();
            bool anyCreated = false;

            for (int i = 0; i < items.Count; i++)
            {
                JsonNode? node = items[i];
                string rawId = "";
                long created = 0;

                if (node is JsonObject itemObj)
                {
                    rawId = (StandaloneJsonHelper.GetString(itemObj, "id")
                             ?? StandaloneJsonHelper.GetString(itemObj, "name")
                             ?? "").Trim();
                    if (itemObj["created"] is JsonValue cv && cv.TryGetValue<long>(out long ts) && ts > 0)
                    {
                        created = ts;
                        anyCreated = true;
                    }
                }
                else if (node is JsonValue strVal && strVal.TryGetValue<string>(out string? s))
                {
                    rawId = (s ?? "").Trim();
                }

                if (rawId.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                {
                    rawId = rawId.Substring("models/".Length).Trim();
                }

                if (string.IsNullOrWhiteSpace(rawId) || IsNonChatModelId(rawId))
                {
                    continue;
                }
                if (seen.Add(rawId))
                {
                    candidates.Add((rawId, created, i));
                }
            }

            if (anyCreated)
            {
                candidates.Sort((a, b) =>
                {
                    int cmp = b.Created.CompareTo(a.Created);
                    if (cmp != 0) return cmp;
                    cmp = CompareModelRecencyDesc(a.Id, b.Id);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });
            }
            else
            {
                candidates.Sort((a, b) =>
                {
                    int cmp = CompareModelRecencyDesc(a.Id, b.Id);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });
            }

            int totalChat = candidates.Count;
            List<string> top = candidates.Take(Math.Max(1, maxCount)).Select(c => c.Id).ToList();
            return (top, totalChat);
        }
        catch
        {
            return (new List<string>(), 0);
        }
    }

    private static int CompareModelRecencyDesc(string idA, string idB)
    {
        var keyA = ComputeModelRecencyKey(idA);
        var keyB = ComputeModelRecencyKey(idB);
        int c = keyB.FamilyTier.CompareTo(keyA.FamilyTier);
        if (c != 0) return c;
        c = keyB.VersionScore.CompareTo(keyA.VersionScore);
        if (c != 0) return c;
        return keyB.SubRank.CompareTo(keyA.SubRank);
    }

    private static (int FamilyTier, int VersionScore, int SubRank) ComputeModelRecencyKey(string modelId)
    {
        string low = (modelId ?? "").Trim().ToLowerInvariant();
        if (low.StartsWith("models/", StringComparison.Ordinal))
        {
            low = low.Substring("models/".Length);
        }

        int subRank = ComputeModelSubRank(low);

        // Gemma models always sort AFTER Gemini models
        if (low.StartsWith("gemma", StringComparison.Ordinal))
        {
            return (10, ExtractVersionScore(low), subRank);
        }

        if (low.StartsWith("gemini-", StringComparison.Ordinal))
        {
            if (low.StartsWith("gemini-4", StringComparison.Ordinal))
            {
                int vs = ExtractVersionScore(low);
                return (100, vs > 0 ? vs : 400, subRank);
            }
            if (low.StartsWith("gemini-helium", StringComparison.Ordinal))
            {
                return (95, 395, subRank);
            }
            int gemVer = ExtractVersionScore(low);
            if (gemVer > 0)
            {
                return (80, gemVer, subRank);
            }
            if (low.EndsWith("-latest", StringComparison.Ordinal))
            {
                // Place gemini-*-latest right after gemini-3-* (300) and ahead of gemini-2.5-* (250)
                return (80, 290, subRank);
            }
            return (70, 0, subRank);
        }

        // Generic providers (DeepSeek / Qwen / Doubao / OpenAI / custom)
        return (50, ExtractVersionScore(low), subRank);
    }

    private static int ExtractVersionScore(string lowModelId)
    {
        Match m = ModelVersionNumberRegex.Match(lowModelId);
        if (!m.Success)
        {
            return 0;
        }
        int major = int.TryParse(m.Groups[1].Value, out int maj) ? Math.Min(maj, 99) : 0;
        int minor = 0;
        if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out int min))
        {
            minor = Math.Min(min, 99);
        }
        return major * 100 + minor;
    }

    private static int ComputeModelSubRank(string lowModelId)
    {
        int score = 0;
        if (lowModelId.Contains("carbon", StringComparison.Ordinal)) score += 60;
        else if (lowModelId.Contains("neon", StringComparison.Ordinal)) score += 50;
        else if (lowModelId.Contains("hydrogen", StringComparison.Ordinal)) score += 40;
        else if (lowModelId.Contains("astra", StringComparison.Ordinal) || lowModelId.Contains("max", StringComparison.Ordinal)) score += 45;
        else if (lowModelId.Contains("-pro", StringComparison.Ordinal)) score += 35;
        else if (lowModelId.Contains("sol", StringComparison.Ordinal) || lowModelId.Contains("plus", StringComparison.Ordinal)) score += 30;
        else if (lowModelId.Contains("flash-lite", StringComparison.Ordinal)) score += 15;
        else if (lowModelId.Contains("flash", StringComparison.Ordinal) || lowModelId.Contains("turbo", StringComparison.Ordinal)) score += 25;
        else if (lowModelId.Contains("mini", StringComparison.Ordinal) || lowModelId.Contains("lite", StringComparison.Ordinal)) score += 10;

        if (!lowModelId.Contains("preview", StringComparison.Ordinal) && !lowModelId.Contains("exp", StringComparison.Ordinal))
        {
            score += 5;
        }
        return score;
    }

    private static bool IsNonChatModelId(string modelId)
    {
        string low = modelId.ToLowerInvariant();
        foreach (string kw in NonChatModelKeywords)
        {
            if (low.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static string ReadRawApiKeyInMemory(StandalonePaths paths)
    {
        try
        {
            string appData = paths.AppDataDir ?? StandalonePaths.DefaultAppDataDir();
            string settingsPath = Path.Combine(appData, "settings.json");
            if (!File.Exists(settingsPath))
            {
                return "";
            }
            JsonObject? data = StandaloneJsonHelper.TryParseJsonObjectFile(settingsPath);
            if (data == null)
            {
                return "";
            }
            (_, JsonObject? fieldsNode) = LocateAiNpcNodes(data, createIfMissing: false);
            return (StandaloneJsonHelper.GetString(fieldsNode, "apiKey") ?? "").Trim();
        }
        catch
        {
            return "";
        }
    }

    private static string ExtractChatReplyPreview(string respText)
    {
        if (string.IsNullOrWhiteSpace(respText))
        {
            return "";
        }
        try
        {
            if (JsonNode.Parse(respText) is JsonObject obj &&
                obj["choices"] is JsonArray choices &&
                choices.Count > 0 &&
                choices[0] is JsonObject firstChoice)
            {
                if (firstChoice["message"] is JsonObject msg)
                {
                    string content = (StandaloneJsonHelper.GetString(msg, "content") ?? "").Trim();
                    if (!string.IsNullOrEmpty(content))
                    {
                        return content.Replace('\r', ' ').Replace('\n', ' ');
                    }
                }
                string text = (StandaloneJsonHelper.GetString(firstChoice, "text") ?? "").Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    return text.Replace('\r', ' ').Replace('\n', ' ');
                }
            }
        }
        catch
        {
            // Ignore non-JSON preview
        }
        return "";
    }

    private static string ExtractApiErrorPreview(string respText)
    {
        if (string.IsNullOrWhiteSpace(respText))
        {
            return "";
        }
        try
        {
            if (JsonNode.Parse(respText) is JsonObject obj)
            {
                if (obj["error"] is JsonObject errObj)
                {
                    string msg = (StandaloneJsonHelper.GetString(errObj, "message") ?? "").Trim();
                    if (!string.IsNullOrEmpty(msg))
                    {
                        return msg;
                    }
                }
                string topMsg = (StandaloneJsonHelper.GetString(obj, "message") ?? StandaloneJsonHelper.GetString(obj, "detail") ?? "").Trim();
                if (!string.IsNullOrEmpty(topMsg))
                {
                    return topMsg;
                }
            }
        }
        catch
        {
            // Fallback to plain snippet
        }
        return respText.Replace('\r', ' ').Replace('\n', ' ').Trim();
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
