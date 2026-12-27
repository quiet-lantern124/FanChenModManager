using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

public sealed class ShareCodeWorkshopModItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public long UpdatedAt { get; set; }
}

public sealed class ShareCodeLocalModHint
{
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class ShareCodePayload
{
    public int Schema { get; set; } = 1;
    public string AppVersion { get; set; } = "1.2.0";
    public string Name { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public List<ShareCodeWorkshopModItem> WorkshopMods { get; set; } = new();
    public List<ShareCodeLocalModHint> LocalModsHint { get; set; } = new();
    public List<string> AppearancePriority { get; set; } = new();
    public Dictionary<string, string> AppearanceWinners { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, Dictionary<string, string>>> CfgOverrides { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public int CountCfgOverrideEntries()
    {
        int total = 0;
        foreach (var fileKv in CfgOverrides)
        {
            foreach (var secKv in fileKv.Value)
            {
                total += secKv.Value.Count;
            }
        }
        return total;
    }
}

public sealed class ShareCodeExportResult
{
    public bool Ok { get; set; }
    public string ShareCode { get; set; } = "";
    public string ShortPreview { get; set; } = "";
    public int CharCount { get; set; }
    public ShareCodePayload? Payload { get; set; }
    public string Message { get; set; } = "";
    public int ExportedCfgEntries { get; set; }
    public int SkippedSensitiveCfgEntries { get; set; }
}

public sealed class ShareCodePreflightItem
{
    public string WorkshopId { get; set; } = "";
    public ulong PublishedFileId { get; set; }
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public long ExportedUpdatedAt { get; set; }
    public long RemoteUpdatedAt { get; set; }
    public string LocalModId { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class ShareCodePreflightReport
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public ShareCodePayload? Payload { get; set; }
    public List<ShareCodePreflightItem> Installed { get; set; } = new();
    public List<ShareCodePreflightItem> ToSubscribe { get; set; } = new();
    public List<ShareCodePreflightItem> UnavailableOrPrivateSkip { get; set; } = new();
    public List<ShareCodePreflightItem> UpdatedVersionHint { get; set; } = new();
    public List<ShareCodeLocalModHint> LocalModsHint { get; set; } = new();
    public List<ulong> MissingWorkshopIds { get; set; } = new();
    public int CfgOverrideFileCount { get; set; }
    public int CfgOverrideEntryCount { get; set; }
}

public sealed class ShareCodeImportResult
{
    public bool Ok { get; set; }
    public string ProfileName { get; set; } = "";
    public string Message { get; set; } = "";
    public int EnabledWorkshopCount { get; set; }
    public List<ulong> MissingWorkshopIds { get; set; } = new();
    public int AppliedUgcWinners { get; set; }
    public int AppliedCfgEntries { get; set; }
    public int SkippedCfgEntries { get; set; }
}

/// <summary>
/// Cross-language (100% Python & C# byte-level interoperable) profile share-code codec & preflight/import engine.
/// Default encoder emits compact binary FCMM2:&lt;unpadded base64url(mode + raw/deflate payload)&gt;;
/// decoder transparently accepts both FCMM2: and legacy FCMM1:&lt;unpadded base64url(gzip(json))&gt;.
/// Hardened against decompression bombs (max 128KB encoded / 256KB decoded) and sensitive secret/path leakage.
/// </summary>
public static class StandaloneShareCode
{
    public const string Prefix = "FCMM1:";
    public const string PrefixV2 = "FCMM2:";
    public const string CurrentAppVersion = "1.2.0";
    public const long EpochBase = 1_767_225_600L;          // 2026-01-01T00:00:00Z
    public const int MaxEncodedBase64Chars = 131_072;      // 128 KB
    public const int MaxDecompressedBytes = 262_144;       // 256 KB
    public const int MaxWorkshopMods = 500;
    public const int MaxLocalModsHint = 200;
    public const int MaxAppearancePriority = 700;
    public const int MaxAppearanceWinners = 2_000;
    public const int MaxCfgOverrideEntries = 200;
    public const int MaxSingleStringBytes = 4_096;

    private const byte WireVersionV2 = 0x02;
    private const byte ModePlain = 0x00;
    private const byte ModeRawDeflate = 0x01;
    private const byte FlagHasCfgOverrides = 0x01;
    private const byte FlagHasGameVersion = 0x02;
    private const byte FlagHasCreatedAt = 0x04;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions CompactJsonOptions = new() { WriteIndented = false };

    private static readonly Regex SafeCfgNameRegex = new(
        @"^[A-Za-z0-9_.\-\u4e00-\u9fff]+\.cfg$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SensitiveKeyRegex = new(
        @"(key|token|secret|password|passwd|auth|cookie|credential|proxy|path|dir|folder|url|endpoint|host)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DrivePathRegex = new(
        @"(?:[A-Za-z]:[\\/]|\\\\|Users[\\/]|/home/|https?://)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DefaultValueCommentRegex = new(
        @"^#\s*Default\s+value\s*:\s*(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StructuredWinnerKeyRegex = new(
        @"^spaces/(\d+)/npc_(\d+)$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> BlacklistedConfigFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx.cfg",
        "com.fanchen.modmanager.ingame.cfg",
        "settings.json",
        "ainpc_custom.json",
        "ai_provider_keys.json",
    };

    public static bool IsBlacklistedConfigFile(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return true;
        }
        string clean = Path.GetFileName(filename.Trim());
        if (!string.Equals(clean, filename.Trim(), StringComparison.Ordinal) ||
            clean.Contains("..", StringComparison.Ordinal))
        {
            return true;
        }
        return BlacklistedConfigFiles.Contains(clean);
    }

    public static bool IsSensitiveCfgEntry(string? key, string? value, string? section = null)
    {
        string k = (key ?? "").Trim();
        string v = (value ?? "").Trim();
        string s = (section ?? "").Trim();
        if (string.IsNullOrEmpty(k) || SensitiveKeyRegex.IsMatch(k))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(s) && SensitiveKeyRegex.IsMatch(s))
        {
            return true;
        }
        if (v.Length > 128)
        {
            return true;
        }
        if (v.Contains("sk-", StringComparison.OrdinalIgnoreCase) ||
            v.Contains("AIza", StringComparison.Ordinal) ||
            v.Contains("AQ.", StringComparison.Ordinal) ||
            v.Contains("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (DrivePathRegex.IsMatch(v))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Encodes a ShareCodePayload using the default compact binary FCMM2: wire format.
    /// </summary>
    public static string EncodePayload(ShareCodePayload payload) => EncodePayloadV2(payload);

    public static string EncodePayloadV2(ShareCodePayload payload)
    {
        byte[] rawPayload = SerializeV2PayloadBytes(payload);
        byte[] deflated;
        using (var ms = new MemoryStream())
        {
            using (var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                ds.Write(rawPayload, 0, rawPayload.Length);
            }
            deflated = ms.ToArray();
        }

        byte[] frame;
        if (deflated.Length < rawPayload.Length)
        {
            frame = new byte[1 + deflated.Length];
            frame[0] = ModeRawDeflate;
            Buffer.BlockCopy(deflated, 0, frame, 1, deflated.Length);
        }
        else
        {
            frame = new byte[1 + rawPayload.Length];
            frame[0] = ModePlain;
            Buffer.BlockCopy(rawPayload, 0, frame, 1, rawPayload.Length);
        }

        string b64Url = Convert.ToBase64String(frame)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return PrefixV2 + b64Url;
    }

    public static string EncodePayloadV1(ShareCodePayload payload)
    {
        JsonObject root = BuildJsonObjectFromPayload(payload);
        string compactJson = root.ToJsonString(CompactJsonOptions);
        byte[] utf8Bytes = Utf8NoBom.GetBytes(compactJson);

        byte[] gzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                gz.Write(utf8Bytes, 0, utf8Bytes.Length);
            }
            gzBytes = ms.ToArray();
        }

        string b64Url = Convert.ToBase64String(gzBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return Prefix + b64Url;
    }

    public static bool TryDecodeShareCode(
        string? rawCode,
        out ShareCodePayload? payload,
        out string error)
    {
        payload = null;
        error = "";

        if (string.IsNullOrWhiteSpace(rawCode))
        {
            error = "分享码为空，请先复制以 FCMM2: 或 FCMM1: 开头的分享码。";
            return false;
        }

        string cleaned = StripAllWhitespace(rawCode!);
        if (cleaned.StartsWith(PrefixV2, StringComparison.Ordinal))
        {
            return TryDecodeShareCodeV2(cleaned.Substring(PrefixV2.Length), out payload, out error);
        }
        if (cleaned.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return TryDecodeShareCodeV1(cleaned.Substring(Prefix.Length), out payload, out error);
        }

        error = "分享码格式无效：必须以 FCMM2: 或 FCMM1: 开头。";
        return false;
    }

    private static bool TryDecodeShareCodeV2(
        string b64Url,
        out ShareCodePayload? payload,
        out string error)
    {
        payload = null;
        error = "";

        if (!TryDecodeBase64Url(b64Url, out byte[] frameBytes, out error))
        {
            return false;
        }
        if (frameBytes.Length < 2)
        {
            error = "分享码数据不完整，请确认已完整复制。";
            return false;
        }

        byte mode = frameBytes[0];
        byte[] payloadBytes;

        if (mode == ModePlain)
        {
            int rawLen = frameBytes.Length - 1;
            if (rawLen > MaxDecompressedBytes)
            {
                error = "分享码解压体积超过 256 KB 安全上限，已拒绝导入。";
                return false;
            }
            payloadBytes = new byte[rawLen];
            Buffer.BlockCopy(frameBytes, 1, payloadBytes, 0, rawLen);
        }
        else if (mode == ModeRawDeflate)
        {
            try
            {
                using var inMs = new MemoryStream(frameBytes, 1, frameBytes.Length - 1, writable: false);
                using var ds = new DeflateStream(inMs, CompressionMode.Decompress, leaveOpen: false);
                using var outMs = new MemoryStream();
                byte[] buf = new byte[4096];
                int total = 0;
                while (true)
                {
                    int read = ds.Read(buf, 0, buf.Length);
                    if (read <= 0)
                    {
                        break;
                    }
                    total += read;
                    if (total > MaxDecompressedBytes)
                    {
                        error = "分享码解压体积超过 256 KB 安全上限，已拒绝导入。";
                        return false;
                    }
                    outMs.Write(buf, 0, read);
                }
                payloadBytes = outMs.ToArray();
            }
            catch
            {
                error = "分享码压缩数据损坏或格式不受支持。";
                return false;
            }
        }
        else
        {
            error = $"不支持的分享码压缩模式：0x{mode:X2}。";
            return false;
        }

        return TryParseV2PayloadBytes(payloadBytes, out payload, out error);
    }

    private static bool TryDecodeShareCodeV1(
        string b64Url,
        out ShareCodePayload? payload,
        out string error)
    {
        payload = null;
        error = "";

        if (!TryDecodeBase64Url(b64Url, out byte[] gzBytes, out error))
        {
            return false;
        }

        byte[] jsonBytes;
        try
        {
            using var inMs = new MemoryStream(gzBytes, writable: false);
            using var gz = new GZipStream(inMs, CompressionMode.Decompress, leaveOpen: false);
            using var outMs = new MemoryStream();
            byte[] buf = new byte[4096];
            int total = 0;
            while (true)
            {
                int read = gz.Read(buf, 0, buf.Length);
                if (read <= 0)
                {
                    break;
                }
                total += read;
                if (total > MaxDecompressedBytes)
                {
                    error = "分享码解压体积超过 256 KB 安全上限，已拒绝导入。";
                    return false;
                }
                outMs.Write(buf, 0, read);
            }
            jsonBytes = outMs.ToArray();
        }
        catch
        {
            error = "分享码压缩数据损坏或格式不受支持。";
            return false;
        }

        JsonObject? root;
        try
        {
            string jsonText = Encoding.UTF8.GetString(jsonBytes);
            root = JsonNode.Parse(jsonText) as JsonObject;
        }
        catch
        {
            error = "分享码 JSON 解析失败。";
            return false;
        }

        if (root == null)
        {
            error = "分享码根结构必须为 JSON 对象。";
            return false;
        }

        int schema = StandaloneJsonHelper.GetInt(root, "schema", 0);
        if (schema != 1)
        {
            error = $"不支持的分享码协议版本：{schema}（当前仅支持 schema=1）。";
            return false;
        }

        var parsed = new ShareCodePayload
        {
            Schema = schema,
            AppVersion = (StandaloneJsonHelper.GetString(root, "app_version") ?? "").Trim(),
            Name = (StandaloneJsonHelper.GetString(root, "name") ?? "").Trim(),
            CreatedAt = (StandaloneJsonHelper.GetString(root, "created_at") ?? "").Trim(),
            GameVersion = (StandaloneJsonHelper.GetString(root, "game_version") ?? "").Trim(),
        };

        if (root["workshop_mods"] is JsonArray wsArr)
        {
            if (wsArr.Count > MaxWorkshopMods)
            {
                error = $"分享码工坊模组数量超过上限（最多 {MaxWorkshopMods} 项）。";
                return false;
            }
            var seenWs = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonNode? item in wsArr)
            {
                if (item is JsonObject wo)
                {
                    string id = (StandaloneJsonHelper.GetString(wo, "id") ?? "").Trim();
                    if (string.IsNullOrEmpty(id) || !id.All(char.IsDigit) || !seenWs.Add(id))
                    {
                        continue;
                    }
                    parsed.WorkshopMods.Add(new ShareCodeWorkshopModItem
                    {
                        Id = id,
                        Title = (StandaloneJsonHelper.GetString(wo, "title") ?? "").Trim(),
                        UpdatedAt = StandaloneJsonHelper.GetLong(wo, "updated_at", 0),
                    });
                }
                else if (item is JsonValue sv && sv.TryGetValue<string>(out string? rawId))
                {
                    string id = (rawId ?? "").Trim();
                    if (!string.IsNullOrEmpty(id) && id.All(char.IsDigit) && seenWs.Add(id))
                    {
                        parsed.WorkshopMods.Add(new ShareCodeWorkshopModItem { Id = id });
                    }
                }
            }
        }

        if (root["local_mods_hint"] is JsonArray lmArr)
        {
            if (lmArr.Count > MaxLocalModsHint)
            {
                error = $"分享码本地提示模组数量超过上限（最多 {MaxLocalModsHint} 项）。";
                return false;
            }
            foreach (JsonNode? item in lmArr)
            {
                if (item is JsonObject lo)
                {
                    string slug = (StandaloneJsonHelper.GetString(lo, "slug") ?? "").Trim();
                    string name = (StandaloneJsonHelper.GetString(lo, "name") ?? "").Trim();
                    if (!string.IsNullOrEmpty(slug) || !string.IsNullOrEmpty(name))
                    {
                        parsed.LocalModsHint.Add(new ShareCodeLocalModHint
                        {
                            Slug = slug,
                            Name = string.IsNullOrEmpty(name) ? slug : name,
                        });
                    }
                }
            }
        }

        if (root["appearance_priority"] is JsonArray prioArr)
        {
            if (prioArr.Count > MaxAppearancePriority)
            {
                error = $"分享码外观顺位数量超过上限（最多 {MaxAppearancePriority} 项）。";
                return false;
            }
            foreach (string s in StandaloneJsonHelper.ReadStringList(prioArr))
            {
                if (!parsed.AppearancePriority.Contains(s, StringComparer.Ordinal))
                {
                    parsed.AppearancePriority.Add(s);
                }
            }
        }

        if (root["appearance_winners"] is JsonObject winObj)
        {
            if (winObj.Count > MaxAppearanceWinners)
            {
                error = $"分享码外观胜者条目超过上限（最多 {MaxAppearanceWinners} 项）。";
                return false;
            }
            foreach (var kv in winObj)
            {
                string key = kv.Key.Replace('\\', '/').Trim('/');
                string val = (StandaloneJsonHelper.GetString(winObj, kv.Key) ?? "").Trim();
                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val) && !key.Contains("..", StringComparison.Ordinal))
                {
                    parsed.AppearanceWinners[key] = val;
                }
            }
        }

        if (root["cfg_overrides"] is JsonObject cfgObj)
        {
            int cfgCount = 0;
            foreach (var fileKv in cfgObj)
            {
                string cfgFile = fileKv.Key.Trim();
                if (IsBlacklistedConfigFile(cfgFile) || !SafeCfgNameRegex.IsMatch(cfgFile))
                {
                    continue;
                }
                if (fileKv.Value is not JsonObject secMap)
                {
                    continue;
                }
                var cleanSecs = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var secKv in secMap)
                {
                    string secName = secKv.Key.Trim();
                    if (string.IsNullOrEmpty(secName) || secKv.Value is not JsonObject keyMap)
                    {
                        continue;
                    }
                    var cleanKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var keyKv in keyMap)
                    {
                        cfgCount++;
                        if (cfgCount > MaxCfgOverrideEntries)
                        {
                            error = $"分享码参数覆写项数超过上限（最多 {MaxCfgOverrideEntries} 项）。";
                            return false;
                        }
                        string keyName = keyKv.Key.Trim();
                        string valStr = (StandaloneJsonHelper.GetString(keyMap, keyKv.Key) ?? "").Trim();
                        if (IsSensitiveCfgEntry(keyName, valStr, secName))
                        {
                            continue;
                        }
                        cleanKeys[keyName] = valStr;
                    }
                    if (cleanKeys.Count > 0)
                    {
                        cleanSecs[secName] = cleanKeys;
                    }
                }
                if (cleanSecs.Count > 0)
                {
                    parsed.CfgOverrides[cfgFile] = cleanSecs;
                }
            }
        }

        payload = parsed;
        return true;
    }

    public static string BuildShortPreview(string shareCode, ShareCodePayload? payload)
    {
        string clean = StripAllWhitespace(shareCode ?? "");
        string head = clean.Length <= 16 ? clean : clean.Substring(0, 14) + "...";
        int wsCount = payload?.WorkshopMods.Count ?? 0;
        int cfgCount = payload?.CountCfgOverrideEntries() ?? 0;
        if (cfgCount > 0)
        {
            return $"{head}（共 {clean.Length} 字符，含 {wsCount} 个工坊模组，{cfgCount} 项参数）";
        }
        return $"{head}（共 {clean.Length} 字符，含 {wsCount} 个工坊模组）";
    }

    public static ShareCodeExportResult ExportShareCode(
        StandalonePaths paths,
        string? profileName = null,
        bool includeCfgOverrides = false)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        List<StandaloneModRecord> allMods = StandaloneModScanner.ScanAllMods(paths, state, rules);
        Dictionary<string, WorkshopCachedMetaEntry> metaCache =
            WorkshopMetaCacheStore.LoadMerged(paths.GameDir, paths.EffectiveManagerDataDir);

        string activeName = !string.IsNullOrWhiteSpace(profileName)
            ? profileName!.Trim()
            : (StandaloneJsonHelper.GetString(state, "active_profile") ?? "默认方案");

        var payload = new ShareCodePayload
        {
            Schema = 1,
            AppVersion = CurrentAppVersion,
            Name = activeName,
            CreatedAt = StandaloneJsonHelper.NowIsoUtc(),
            GameVersion = StandaloneFullDeployer.ComputeGameAssemblyFingerprint(paths.GameDir) ?? "",
        };

        var enabledCfgFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenWs = new HashSet<string>(StringComparer.Ordinal);
        var seenLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (StandaloneModRecord mod in allMods.OrderBy(m => m.Id, StringComparer.Ordinal))
        {
            if (!mod.Enabled)
            {
                continue;
            }
            foreach (string cf in mod.CfgFiles)
            {
                string cfn = Path.GetFileName(cf.Trim());
                if (!string.IsNullOrEmpty(cfn))
                {
                    enabledCfgFiles.Add(cfn);
                }
            }

            string? wid = !string.IsNullOrWhiteSpace(mod.WorkshopId)
                ? mod.WorkshopId!.Trim()
                : (mod.Source.Equals("workshop", StringComparison.OrdinalIgnoreCase) && mod.Id.All(char.IsDigit) ? mod.Id : null);

            if (!string.IsNullOrWhiteSpace(wid) && wid!.All(char.IsDigit))
            {
                if (seenWs.Add(wid))
                {
                    long updatedAt = 0;
                    string title = mod.Name;
                    if (metaCache.TryGetValue(wid, out WorkshopCachedMetaEntry? meta))
                    {
                        if (meta.TimeUpdated > 0) updatedAt = meta.TimeUpdated;
                        if (!string.IsNullOrWhiteSpace(meta.Title)) title = meta.Title;
                    }
                    payload.WorkshopMods.Add(new ShareCodeWorkshopModItem
                    {
                        Id = wid,
                        Title = title,
                        UpdatedAt = updatedAt,
                    });
                }
            }
            else if (mod.Id.StartsWith("local:", StringComparison.OrdinalIgnoreCase) ||
                     mod.Id.StartsWith("appdata:", StringComparison.OrdinalIgnoreCase) ||
                     mod.Source.Equals("local", StringComparison.OrdinalIgnoreCase))
            {
                string slug = mod.Id.Contains(':', StringComparison.Ordinal)
                    ? mod.Id.Substring(mod.Id.IndexOf(':') + 1)
                    : mod.Id;
                if (seenLocal.Add(slug))
                {
                    payload.LocalModsHint.Add(new ShareCodeLocalModHint
                    {
                        Slug = slug,
                        Name = mod.Name,
                    });
                }
            }
        }

        if (state["ugc_priority"] is JsonArray prioArr)
        {
            foreach (string pid in StandaloneJsonHelper.ReadStringList(prioArr))
            {
                if (!payload.AppearancePriority.Contains(pid, StringComparer.Ordinal))
                {
                    payload.AppearancePriority.Add(pid);
                }
            }
        }
        if (state["ugc_winners"] is JsonObject winObj)
        {
            foreach (var kv in winObj)
            {
                string wval = (StandaloneJsonHelper.GetString(winObj, kv.Key) ?? "").Trim();
                if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(wval))
                {
                    payload.AppearanceWinners[kv.Key] = wval;
                }
            }
        }

        int exportedCfg = 0;
        int skippedSensitive = 0;
        if (includeCfgOverrides && !string.IsNullOrWhiteSpace(paths.BepInExConfigDir) && Directory.Exists(paths.BepInExConfigDir))
        {
            ExtractSanitizedCfgOverrides(
                paths.BepInExConfigDir!,
                enabledCfgFiles,
                payload.CfgOverrides,
                out exportedCfg,
                out skippedSensitive);
        }

        string code = EncodePayload(payload);
        string preview = BuildShortPreview(code, payload);
        return new ShareCodeExportResult
        {
            Ok = true,
            ShareCode = code,
            ShortPreview = preview,
            CharCount = code.Length,
            Payload = payload,
            ExportedCfgEntries = exportedCfg,
            SkippedSensitiveCfgEntries = skippedSensitive,
            Message = includeCfgOverrides
                ? $"已生成方案分享码（含 {payload.WorkshopMods.Count} 个工坊模组、{exportedCfg} 项已脱敏参数）。"
                : $"已生成方案分享码（含 {payload.WorkshopMods.Count} 个工坊模组）。",
        };
    }

    public static ShareCodePreflightReport EvaluatePreflight(
        StandalonePaths paths,
        ShareCodePayload payload,
        IReadOnlyDictionary<ulong, WorkshopPreflightRemoteInfo>? remoteDetails = null,
        Func<ulong, bool>? isSubscribedInSteam = null)
    {
        paths.FillFallbacks();
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        List<StandaloneModRecord> localMods = StandaloneModScanner.ScanAllMods(paths, state, rules);
        Dictionary<string, WorkshopCachedMetaEntry> metaCache =
            WorkshopMetaCacheStore.LoadMerged(paths.GameDir, paths.EffectiveManagerDataDir);

        var localByWid = new Dictionary<string, StandaloneModRecord>(StringComparer.Ordinal);
        foreach (StandaloneModRecord m in localMods)
        {
            if (!string.IsNullOrWhiteSpace(m.WorkshopId))
            {
                localByWid[m.WorkshopId!.Trim()] = m;
            }
            if (m.Id.All(char.IsDigit))
            {
                localByWid[m.Id] = m;
            }
        }

        var report = new ShareCodePreflightReport
        {
            Ok = true,
            Payload = payload,
            LocalModsHint = new List<ShareCodeLocalModHint>(payload.LocalModsHint),
            CfgOverrideFileCount = payload.CfgOverrides.Count,
            CfgOverrideEntryCount = payload.CountCfgOverrideEntries(),
        };

        foreach (ShareCodeWorkshopModItem item in payload.WorkshopMods)
        {
            if (!ulong.TryParse(item.Id, out ulong pubId) || pubId == 0)
            {
                continue;
            }

            WorkshopPreflightRemoteInfo? remote = null;
            if (remoteDetails != null && remoteDetails.TryGetValue(pubId, out WorkshopPreflightRemoteInfo? rInfo))
            {
                remote = rInfo;
            }

            bool foundOnDisk = localByWid.TryGetValue(item.Id, out StandaloneModRecord? localMatch);
            bool unsubscribedInSteam = foundOnDisk && isSubscribedInSteam != null && !isSubscribedInSteam(pubId);
            bool isInstalled = foundOnDisk && !unsubscribedInSteam;
            metaCache.TryGetValue(item.Id, out WorkshopCachedMetaEntry? cachedMeta);

            // Hydrate empty FCMM2 titles from Steam remote -> local scanner -> workshop cache -> payload -> fallback
            string title = ResolveBestWorkshopTitle(item.Id, remote?.Title, localMatch?.Name, cachedMeta?.Title, item.Title);
            long remoteUpdatedAt = remote?.TimeUpdated ?? 0;

            if (remote != null && !remote.Available && !isInstalled)
            {
                report.UnavailableOrPrivateSkip.Add(new ShareCodePreflightItem
                {
                    WorkshopId = item.Id,
                    PublishedFileId = pubId,
                    Title = title,
                    Status = "unavailable_or_private_skip",
                    ExportedUpdatedAt = item.UpdatedAt,
                    RemoteUpdatedAt = remoteUpdatedAt,
                    Note = "该工坊条目已下架或设为私有，导入时将自动安全跳过。",
                });
                continue;
            }

            if (remote != null && remote.Available && item.UpdatedAt > 0 && remoteUpdatedAt > item.UpdatedAt)
            {
                report.UpdatedVersionHint.Add(new ShareCodePreflightItem
                {
                    WorkshopId = item.Id,
                    PublishedFileId = pubId,
                    Title = title,
                    Status = "updated_version_hint",
                    ExportedUpdatedAt = item.UpdatedAt,
                    RemoteUpdatedAt = remoteUpdatedAt,
                    LocalModId = localMatch?.Id ?? "",
                    Note = "该模组在分享后已有新版更新，建议导入后核对功能或按键配置。",
                });
            }

            if (isInstalled && localMatch != null)
            {
                report.Installed.Add(new ShareCodePreflightItem
                {
                    WorkshopId = item.Id,
                    PublishedFileId = pubId,
                    Title = title,
                    Status = "installed",
                    ExportedUpdatedAt = item.UpdatedAt,
                    RemoteUpdatedAt = remoteUpdatedAt,
                    LocalModId = localMatch.Id,
                    Note = localMatch.Enabled ? "已安装且已启用" : "已安装（导入后自动启用）",
                });
            }
            else
            {
                report.ToSubscribe.Add(new ShareCodePreflightItem
                {
                    WorkshopId = item.Id,
                    PublishedFileId = pubId,
                    Title = title,
                    Status = "to_subscribe",
                    ExportedUpdatedAt = item.UpdatedAt,
                    RemoteUpdatedAt = remoteUpdatedAt,
                    Note = unsubscribedInSteam ? "本局已取消订阅（点击一键应用将重新订阅）" : "待订阅下载",
                });
                report.MissingWorkshopIds.Add(pubId);
            }
        }

        report.Message =
            $"预检完成：已安装 {report.Installed.Count} 项，待订阅 {report.ToSubscribe.Count} 项" +
            (report.UnavailableOrPrivateSkip.Count > 0 ? $"，已下架/私有跳过 {report.UnavailableOrPrivateSkip.Count} 项" : "") +
            (report.UpdatedVersionHint.Count > 0 ? $"，有更新提示 {report.UpdatedVersionHint.Count} 项" : "") +
            "。";
        return report;
    }

    public static ShareCodeImportResult ApplyImportedShareCode(
        StandalonePaths paths,
        ShareCodePayload payload,
        bool applyCfgOverrides = false,
        string? profileNameOverride = null,
        IReadOnlyDictionary<ulong, WorkshopPreflightRemoteInfo>? remoteDetails = null,
        Func<ulong, bool>? isSubscribedInSteam = null)
    {
        paths.FillFallbacks();
        ShareCodePreflightReport preflight = EvaluatePreflight(paths, payload, remoteDetails, isSubscribedInSteam);
        StandaloneNpcAndRulesDb rules = StandaloneNpcAndRulesDb.Load(paths);
        JsonObject state = StandaloneModScanner.LoadStateOrDefault(paths);
        StandaloneModScanner.EnsureBuiltinVanillaProfile(state);

        string rawName = !string.IsNullOrWhiteSpace(profileNameOverride)
            ? profileNameOverride!.Trim()
            : (!string.IsNullOrWhiteSpace(payload.Name) ? payload.Name.Trim() : "导入方案");

        // Guardrail: NEVER overwrite a builtin profile such as 纯净原版
        if (state["profiles"] is JsonObject existingProfs &&
            existingProfs[rawName] is JsonObject existingProf &&
            StandaloneJsonHelper.GetBool(existingProf, "builtin", false))
        {
            rawName += "（导入）";
        }

        var skipIds = new HashSet<string>(
            preflight.UnavailableOrPrivateSkip.Select(x => x.WorkshopId),
            StringComparer.Ordinal);

        var enabledIds = new List<string>();
        foreach (ShareCodeWorkshopModItem item in payload.WorkshopMods)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || skipIds.Contains(item.Id))
            {
                continue;
            }
            if (!enabledIds.Contains(item.Id, StringComparer.Ordinal))
            {
                enabledIds.Add(item.Id);
            }
        }

        // Persist profile & activate enabled_mods cleanly
        StandaloneFullDeployer.SaveProfile(paths, rawName, enabledIds, "通过方案分享码导入");
        state = StandaloneModScanner.LoadStateOrDefault(paths);
        var enabledSet = new HashSet<string>(enabledIds, StringComparer.Ordinal);
        JsonObject enabledMap = state["enabled_mods"] is JsonObject em ? em : new JsonObject();
        foreach (StandaloneModRecord m in StandaloneModScanner.ScanAllMods(paths, state, rules))
        {
            enabledMap[m.Id] = enabledSet.Contains(m.Id) ||
                               (!string.IsNullOrWhiteSpace(m.WorkshopId) && enabledSet.Contains(m.WorkshopId!));
        }
        foreach (string eid in enabledIds)
        {
            enabledMap[eid] = true;
        }
        state["enabled_mods"] = enabledMap;
        state["active_profile"] = rawName;

        // Sync appearance priority & per-NPC winners
        int appliedWinners = 0;
        if (payload.AppearancePriority.Count > 0)
        {
            state["ugc_priority"] = StandaloneJsonHelper.ToJsonArray(payload.AppearancePriority);
            state["ugc_configured"] = true;
        }
        if (payload.AppearanceWinners.Count > 0)
        {
            var winObj = new JsonObject();
            foreach (var kv in payload.AppearanceWinners)
            {
                if (!skipIds.Contains(kv.Value))
                {
                    winObj[kv.Key] = kv.Value;
                    appliedWinners++;
                }
            }
            state["ugc_winners"] = winObj;
            state["ugc_configured"] = true;
        }

        StandaloneJsonHelper.AtomicWriteJson(paths.EffectiveStatePath, state);

        // Optional sanitized .cfg overrides (strictly NEVER touching BepInEx.cfg / settings.json / ai_provider_keys.json)
        int appliedCfg = 0;
        int skippedCfg = 0;
        if (applyCfgOverrides && payload.CfgOverrides.Count > 0 && !string.IsNullOrWhiteSpace(paths.BepInExConfigDir))
        {
            string cfgDir = paths.BepInExConfigDir!;
            Directory.CreateDirectory(cfgDir);
            foreach (var fileKv in payload.CfgOverrides)
            {
                string cfgFile = fileKv.Key.Trim();
                if (IsBlacklistedConfigFile(cfgFile) || !SafeCfgNameRegex.IsMatch(cfgFile))
                {
                    foreach (var secKv in fileKv.Value) skippedCfg += secKv.Value.Count;
                    continue;
                }
                string targetPath = Path.Combine(cfgDir, Path.GetFileName(cfgFile));
                foreach (var secKv in fileKv.Value)
                {
                    foreach (var keyKv in secKv.Value)
                    {
                        if (IsSensitiveCfgEntry(keyKv.Key, keyKv.Value, secKv.Key))
                        {
                            skippedCfg++;
                            continue;
                        }
                        if (StandaloneConflictEngine.LosslessUpdateOrInsertCfgValue(targetPath, secKv.Key, keyKv.Key, keyKv.Value))
                        {
                            appliedCfg++;
                        }
                        else
                        {
                            skippedCfg++;
                        }
                    }
                }
            }
        }

        return new ShareCodeImportResult
        {
            Ok = true,
            ProfileName = rawName,
            EnabledWorkshopCount = enabledIds.Count,
            MissingWorkshopIds = preflight.MissingWorkshopIds,
            AppliedUgcWinners = appliedWinners,
            AppliedCfgEntries = appliedCfg,
            SkippedCfgEntries = skippedCfg,
            Message = $"已导入方案「{rawName}」（共 {enabledIds.Count} 个工坊模组，待订阅 {preflight.MissingWorkshopIds.Count} 项" +
                      (appliedCfg > 0 ? $"，已同步 {appliedCfg} 项配置参数" : "") + "）。",
        };
    }

    // =========================================================================
    // FCMM2 Compact Binary Wire Codec
    // =========================================================================

    private static byte[] SerializeV2PayloadBytes(ShareCodePayload payload)
    {
        // Sanitize cfg_overrides before deciding FlagHasCfgOverrides
        var cleanCfg = FilterAndSortCfgOverrides(payload.CfgOverrides);
        string gameVer = (payload.GameVersion ?? "").Trim();
        bool hasCreatedAt = TryParseCreatedAtMinutes(payload.CreatedAt, out ulong createdAtMins);

        byte flags = 0;
        if (cleanCfg.Count > 0) flags |= FlagHasCfgOverrides;
        if (!string.IsNullOrEmpty(gameVer)) flags |= FlagHasGameVersion;
        if (hasCreatedAt) flags |= FlagHasCreatedAt;

        using var ms = new MemoryStream(256);

        // 1. version (1 byte = 0x02)
        ms.WriteByte(WireVersionV2);
        // 2. flags (1 byte)
        ms.WriteByte(flags);
        // 3. profile_name (str)
        WriteVarString(ms, (payload.Name ?? "").Trim());
        // 4. optional game_version (str)
        if ((flags & FlagHasGameVersion) != 0)
        {
            WriteVarString(ms, gameVer);
        }
        // 5. optional created_at_mins (uvarint)
        if ((flags & FlagHasCreatedAt) != 0)
        {
            WriteUVarint(ms, createdAtMins);
        }

        // 6. Workshop mods sorted strictly ascending by uint64(id)
        var wsSorted = new SortedDictionary<ulong, long>();
        foreach (ShareCodeWorkshopModItem m in payload.WorkshopMods)
        {
            string idStr = (m.Id ?? "").Trim();
            if (ulong.TryParse(idStr, out ulong wid) && wid > 0 && !wsSorted.ContainsKey(wid))
            {
                if (wsSorted.Count >= MaxWorkshopMods)
                {
                    break;
                }
                wsSorted[wid] = m.UpdatedAt;
            }
        }

        var modKeys = new List<string>(wsSorted.Count + payload.LocalModsHint.Count);
        var keyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        WriteUVarint(ms, (ulong)wsSorted.Count);
        ulong prevId = 0;
        foreach (var kv in wsSorted)
        {
            ulong wid = kv.Key;
            ulong delta = wid - prevId;
            prevId = wid;
            ulong updMins = kv.Value < EpochBase ? 0UL : (ulong)((kv.Value - EpochBase) / 60L);

            WriteUVarint(ms, delta);
            WriteUVarint(ms, updMins);

            string bareId = wid.ToString();
            int idx = modKeys.Count;
            modKeys.Add(bareId);
            keyToIndex[bareId] = idx;
            keyToIndex["workshop:" + bareId] = idx;
        }

        // 7. Local mods hint
        var cleanLocals = new List<(string Slug, string Name)>();
        var seenLocalSlugs = new HashSet<string>(StringComparer.Ordinal);
        foreach (ShareCodeLocalModHint lm in payload.LocalModsHint)
        {
            string slug = (lm.Slug ?? "").Trim();
            string name = (lm.Name ?? "").Trim();
            if (string.IsNullOrEmpty(slug) && string.IsNullOrEmpty(name))
            {
                continue;
            }
            if (string.IsNullOrEmpty(slug)) slug = name;
            if (string.IsNullOrEmpty(name)) name = slug;
            if (seenLocalSlugs.Add(slug) && cleanLocals.Count < MaxLocalModsHint)
            {
                cleanLocals.Add((slug, name));
            }
        }

        WriteUVarint(ms, (ulong)cleanLocals.Count);
        foreach (var (slug, name) in cleanLocals)
        {
            WriteVarString(ms, slug);
            WriteVarString(ms, name);

            string localKey = "local:" + slug;
            int idx = modKeys.Count;
            modKeys.Add(localKey);
            if (!keyToIndex.ContainsKey(localKey))
            {
                keyToIndex[localKey] = idx;
            }
        }

        // 8. Appearance priority
        var cleanPrio = new List<string>();
        foreach (string p in payload.AppearancePriority)
        {
            string trimmed = (p ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed) && !cleanPrio.Contains(trimmed, StringComparer.Ordinal))
            {
                cleanPrio.Add(trimmed);
                if (cleanPrio.Count >= MaxAppearancePriority)
                {
                    break;
                }
            }
        }
        WriteUVarint(ms, (ulong)cleanPrio.Count);
        foreach (string p in cleanPrio)
        {
            if (TryResolveModKeyIndex(p, keyToIndex, out int idx))
            {
                WriteUVarint(ms, (ulong)(idx + 1));
            }
            else
            {
                WriteUVarint(ms, 0UL);
                WriteVarString(ms, p);
            }
        }

        // 9 & 10. Split appearance_winners into structured (spaces/<space>/npc_<npc> with indexed value) and other
        var structuredWinners = new List<(ulong SpaceId, ulong NpcId, int ModIdx)>();
        var otherWinners = new List<(string Key, string Value)>();
        int totalWinners = 0;

        foreach (var kv in payload.AppearanceWinners)
        {
            string key = kv.Key.Replace('\\', '/').Trim('/');
            string val = (kv.Value ?? "").Trim();
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val) || key.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }
            if (totalWinners >= MaxAppearanceWinners)
            {
                break;
            }
            totalWinners++;

            Match m = StructuredWinnerKeyRegex.Match(key);
            if (m.Success &&
                ulong.TryParse(m.Groups[1].Value, out ulong spaceId) &&
                ulong.TryParse(m.Groups[2].Value, out ulong npcId) &&
                TryResolveModKeyIndex(val, keyToIndex, out int modIdx))
            {
                structuredWinners.Add((spaceId, npcId, modIdx));
            }
            else
            {
                otherWinners.Add((key, val));
            }
        }

        structuredWinners.Sort((a, b) =>
        {
            int c = a.SpaceId.CompareTo(b.SpaceId);
            return c != 0 ? c : a.NpcId.CompareTo(b.NpcId);
        });
        WriteUVarint(ms, (ulong)structuredWinners.Count);
        ulong prevSpace = 0;
        foreach (var (spaceId, npcId, modIdx) in structuredWinners)
        {
            ulong deltaSpace = spaceId - prevSpace;
            prevSpace = spaceId;
            WriteUVarint(ms, deltaSpace);
            WriteUVarint(ms, npcId);
            WriteUVarint(ms, (ulong)modIdx);
        }

        otherWinners.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        WriteUVarint(ms, (ulong)otherWinners.Count);
        foreach (var (key, val) in otherWinners)
        {
            WriteVarString(ms, key);
            if (TryResolveModKeyIndex(val, keyToIndex, out int idx))
            {
                WriteUVarint(ms, (ulong)(idx + 1));
            }
            else
            {
                WriteUVarint(ms, 0UL);
                WriteVarString(ms, val);
            }
        }

        // 11. Optional cfg_overrides
        if ((flags & FlagHasCfgOverrides) != 0)
        {
            WriteUVarint(ms, (ulong)cleanCfg.Count);
            foreach (var (cfgFile, sections) in cleanCfg)
            {
                WriteVarString(ms, cfgFile);
                WriteUVarint(ms, (ulong)sections.Count);
                foreach (var (secName, kvs) in sections)
                {
                    WriteVarString(ms, secName);
                    WriteUVarint(ms, (ulong)kvs.Count);
                    foreach (var (k, v) in kvs)
                    {
                        WriteVarString(ms, k);
                        WriteVarString(ms, v);
                    }
                }
            }
        }

        return ms.ToArray();
    }

    private static bool TryParseV2PayloadBytes(
        byte[] data,
        out ShareCodePayload? payload,
        out string error)
    {
        payload = null;
        error = "";
        int pos = 0;

        if (data.Length < 2)
        {
            error = "分享码二进制载荷截断。";
            return false;
        }

        byte version = data[pos++];
        if (version != WireVersionV2)
        {
            error = $"不支持的二进制分享码版本：0x{version:X2}。";
            return false;
        }

        byte flags = data[pos++];
        if ((flags & 0xF8) != 0)
        {
            error = $"分享码包含未知标志位：0x{flags:X2}。";
            return false;
        }

        if (!TryReadVarString(data, ref pos, out string profileName, out error))
        {
            return false;
        }

        string gameVersion = "";
        if ((flags & FlagHasGameVersion) != 0)
        {
            if (!TryReadVarString(data, ref pos, out gameVersion, out error))
            {
                return false;
            }
        }

        string createdAt = "";
        if ((flags & FlagHasCreatedAt) != 0)
        {
            if (!TryReadUVarint(data, ref pos, out ulong createdMins, out error))
            {
                return false;
            }
            if (createdMins > 0)
            {
                try
                {
                    long unixSec = checked(EpochBase + (long)createdMins * 60L);
                    createdAt = DateTimeOffset.FromUnixTimeSeconds(unixSec).ToString("yyyy-MM-ddTHH:mm:00Z");
                }
                catch
                {
                    error = "分享码时间戳数值越界。";
                    return false;
                }
            }
        }

        var parsed = new ShareCodePayload
        {
            Schema = 1,
            AppVersion = CurrentAppVersion,
            Name = profileName.Trim(),
            CreatedAt = createdAt,
            GameVersion = gameVersion.Trim(),
        };

        // 6. Workshop mods
        if (!TryReadUVarint(data, ref pos, out ulong wsCountU, out error))
        {
            return false;
        }
        if (wsCountU > MaxWorkshopMods)
        {
            error = $"分享码工坊模组数量超过上限（最多 {MaxWorkshopMods} 项）。";
            return false;
        }
        int wsCount = (int)wsCountU;
        var modKeys = new List<string>(wsCount + 16);

        ulong prevId = 0;
        for (int i = 0; i < wsCount; i++)
        {
            if (!TryReadUVarint(data, ref pos, out ulong deltaId, out error) ||
                !TryReadUVarint(data, ref pos, out ulong updMins, out error))
            {
                return false;
            }
            ulong wid;
            try
            {
                wid = checked(prevId + deltaId);
            }
            catch
            {
                error = "分享码工坊 ID 增量越界。";
                return false;
            }
            if (wid == 0 || (i > 0 && deltaId == 0))
            {
                error = "分享码工坊 ID 序列非法。";
                return false;
            }
            prevId = wid;

            long updatedAt = 0;
            if (updMins > 0)
            {
                try
                {
                    updatedAt = checked(EpochBase + (long)updMins * 60L);
                }
                catch
                {
                    error = "分享码模组更新时间戳越界。";
                    return false;
                }
            }

            string idStr = wid.ToString();
            parsed.WorkshopMods.Add(new ShareCodeWorkshopModItem
            {
                Id = idStr,
                Title = "",
                UpdatedAt = updatedAt,
            });
            modKeys.Add(idStr);
        }

        // 7. Local mods hint
        if (!TryReadUVarint(data, ref pos, out ulong localCountU, out error))
        {
            return false;
        }
        if (localCountU > MaxLocalModsHint)
        {
            error = $"分享码本地提示模组数量超过上限（最多 {MaxLocalModsHint} 项）。";
            return false;
        }
        int localCount = (int)localCountU;
        for (int i = 0; i < localCount; i++)
        {
            if (!TryReadVarString(data, ref pos, out string slug, out error) ||
                !TryReadVarString(data, ref pos, out string name, out error))
            {
                return false;
            }
            string cleanSlug = slug.Trim();
            string cleanName = string.IsNullOrWhiteSpace(name) ? cleanSlug : name.Trim();
            parsed.LocalModsHint.Add(new ShareCodeLocalModHint
            {
                Slug = cleanSlug,
                Name = cleanName,
            });
            modKeys.Add("local:" + cleanSlug);
        }

        // 8. Appearance priority
        if (!TryReadUVarint(data, ref pos, out ulong prioCountU, out error))
        {
            return false;
        }
        if (prioCountU > MaxAppearancePriority)
        {
            error = $"分享码外观顺位数量超过上限（最多 {MaxAppearancePriority} 项）。";
            return false;
        }
        int prioCount = (int)prioCountU;
        for (int i = 0; i < prioCount; i++)
        {
            if (!TryReadUVarint(data, ref pos, out ulong idxPlus1, out error))
            {
                return false;
            }
            string val;
            if (idxPlus1 >= 1)
            {
                if (idxPlus1 > (ulong)modKeys.Count)
                {
                    error = "分享码外观顺位引用索引越界。";
                    return false;
                }
                val = modKeys[(int)(idxPlus1 - 1)];
            }
            else
            {
                if (!TryReadVarString(data, ref pos, out val, out error))
                {
                    return false;
                }
                val = val.Trim();
            }
            if (!string.IsNullOrEmpty(val) && !parsed.AppearancePriority.Contains(val, StringComparer.Ordinal))
            {
                parsed.AppearancePriority.Add(val);
            }
        }

        // 9. Structured appearance winners
        if (!TryReadUVarint(data, ref pos, out ulong swCountU, out error))
        {
            return false;
        }
        if (swCountU > MaxAppearanceWinners)
        {
            error = $"分享码外观胜者条目超过上限（最多 {MaxAppearanceWinners} 项）。";
            return false;
        }
        int swCount = (int)swCountU;
        ulong prevSpace = 0;
        for (int i = 0; i < swCount; i++)
        {
            if (!TryReadUVarint(data, ref pos, out ulong deltaSpace, out error) ||
                !TryReadUVarint(data, ref pos, out ulong npcId, out error) ||
                !TryReadUVarint(data, ref pos, out ulong modIdx, out error))
            {
                return false;
            }
            ulong spaceId;
            try
            {
                spaceId = checked(prevSpace + deltaSpace);
            }
            catch
            {
                error = "分享码外观槽位增量越界。";
                return false;
            }
            prevSpace = spaceId;
            if (modIdx >= (ulong)modKeys.Count)
            {
                error = "分享码外观胜者模组索引越界。";
                return false;
            }
            string slotKey = $"spaces/{spaceId}/npc_{npcId}";
            parsed.AppearanceWinners[slotKey] = modKeys[(int)modIdx];
        }

        // 10. Other appearance winners
        if (!TryReadUVarint(data, ref pos, out ulong owCountU, out error))
        {
            return false;
        }
        if (swCountU + owCountU > MaxAppearanceWinners)
        {
            error = $"分享码外观胜者条目超过上限（最多 {MaxAppearanceWinners} 项）。";
            return false;
        }
        int owCount = (int)owCountU;
        for (int i = 0; i < owCount; i++)
        {
            if (!TryReadVarString(data, ref pos, out string rawKey, out error) ||
                !TryReadUVarint(data, ref pos, out ulong idxPlus1, out error))
            {
                return false;
            }
            string val;
            if (idxPlus1 >= 1)
            {
                if (idxPlus1 > (ulong)modKeys.Count)
                {
                    error = "分享码外观胜者引用索引越界。";
                    return false;
                }
                val = modKeys[(int)(idxPlus1 - 1)];
            }
            else
            {
                if (!TryReadVarString(data, ref pos, out val, out error))
                {
                    return false;
                }
                val = val.Trim();
            }
            string cleanKey = rawKey.Replace('\\', '/').Trim('/');
            if (!string.IsNullOrEmpty(cleanKey) && !string.IsNullOrEmpty(val) && !cleanKey.Contains("..", StringComparison.Ordinal))
            {
                parsed.AppearanceWinners[cleanKey] = val;
            }
        }

        // 11. Optional cfg_overrides
        if ((flags & FlagHasCfgOverrides) != 0)
        {
            if (!TryReadUVarint(data, ref pos, out ulong fileCountU, out error))
            {
                return false;
            }
            if (fileCountU > MaxCfgOverrideEntries)
            {
                error = $"分享码参数文件数量超过上限（最多 {MaxCfgOverrideEntries} 项）。";
                return false;
            }
            int cfgLeafTotal = 0;
            int fileCount = (int)fileCountU;
            for (int f = 0; f < fileCount; f++)
            {
                if (!TryReadVarString(data, ref pos, out string cfgFile, out error) ||
                    !TryReadUVarint(data, ref pos, out ulong secCountU, out error))
                {
                    return false;
                }
                if (secCountU > MaxCfgOverrideEntries)
                {
                    error = $"分享码参数覆写项数超过上限（最多 {MaxCfgOverrideEntries} 项）。";
                    return false;
                }
                string cleanFile = cfgFile.Trim();
                bool fileAllowed = !IsBlacklistedConfigFile(cleanFile) && SafeCfgNameRegex.IsMatch(cleanFile);
                var cleanSecs = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

                int secCount = (int)secCountU;
                for (int s = 0; s < secCount; s++)
                {
                    if (!TryReadVarString(data, ref pos, out string secName, out error) ||
                        !TryReadUVarint(data, ref pos, out ulong kvCountU, out error))
                    {
                        return false;
                    }
                    if (kvCountU > MaxCfgOverrideEntries)
                    {
                        error = $"分享码参数覆写项数超过上限（最多 {MaxCfgOverrideEntries} 项）。";
                        return false;
                    }
                    string cleanSec = secName.Trim();
                    var cleanKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    int kvCount = (int)kvCountU;
                    for (int k = 0; k < kvCount; k++)
                    {
                        if (!TryReadVarString(data, ref pos, out string keyName, out error) ||
                            !TryReadVarString(data, ref pos, out string valStr, out error))
                        {
                            return false;
                        }
                        cfgLeafTotal++;
                        if (cfgLeafTotal > MaxCfgOverrideEntries)
                        {
                            error = $"分享码参数覆写项数超过上限（最多 {MaxCfgOverrideEntries} 项）。";
                            return false;
                        }
                        if (!fileAllowed || string.IsNullOrEmpty(cleanSec))
                        {
                            continue;
                        }
                        string cleanKey = keyName.Trim();
                        string cleanVal = valStr.Trim();
                        if (IsSensitiveCfgEntry(cleanKey, cleanVal, cleanSec))
                        {
                            continue;
                        }
                        cleanKeys[cleanKey] = cleanVal;
                    }
                    if (fileAllowed && !string.IsNullOrEmpty(cleanSec) && cleanKeys.Count > 0)
                    {
                        cleanSecs[cleanSec] = cleanKeys;
                    }
                }
                if (fileAllowed && cleanSecs.Count > 0)
                {
                    parsed.CfgOverrides[cleanFile] = cleanSecs;
                }
            }
        }

        if (pos != data.Length)
        {
            error = "分享码末尾包含多余未解析数据，可能已损坏。";
            return false;
        }

        payload = parsed;
        return true;
    }

    private static bool TryDecodeBase64Url(string b64Url, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = "";
        if (b64Url.Length == 0)
        {
            error = "分享码内容为空。";
            return false;
        }
        if (b64Url.Length > MaxEncodedBase64Chars)
        {
            error = "分享码长度超出 128 KB 安全上限，已拒绝解析。";
            return false;
        }
        try
        {
            string b64 = b64Url.Replace('-', '+').Replace('_', '/');
            int mod = b64.Length % 4;
            if (mod == 1)
            {
                error = "分享码 Base64Url 编码损坏，请确认已完整复制。";
                return false;
            }
            if (mod > 0)
            {
                b64 += new string('=', 4 - mod);
            }
            bytes = Convert.FromBase64String(b64);
            return true;
        }
        catch
        {
            error = "分享码 Base64Url 解码失败，请确认已完整复制。";
            return false;
        }
    }

    private static void WriteUVarint(Stream s, ulong value)
    {
        while (value >= 0x80UL)
        {
            s.WriteByte((byte)((value & 0x7FUL) | 0x80UL));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private static bool TryReadUVarint(byte[] data, ref int pos, out ulong value, out string error)
    {
        value = 0;
        error = "";
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            if (pos >= data.Length)
            {
                error = "分享码数据意外截断（变长整数不完整）。";
                return false;
            }
            byte b = data[pos++];
            if (i == 9 && b > 0x01)
            {
                error = "分享码变长整数溢出。";
                return false;
            }
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }
            shift += 7;
        }
        error = "分享码变长整数超出 10 字节上限。";
        return false;
    }

    private static void WriteVarString(Stream s, string text)
    {
        byte[] utf8 = Utf8NoBom.GetBytes(text ?? "");
        if (utf8.Length > MaxSingleStringBytes)
        {
            throw new InvalidOperationException($"分享码单字段字节长度超出上限（{MaxSingleStringBytes} 字节）。");
        }
        WriteUVarint(s, (ulong)utf8.Length);
        if (utf8.Length > 0)
        {
            s.Write(utf8, 0, utf8.Length);
        }
    }

    private static bool TryReadVarString(byte[] data, ref int pos, out string text, out string error)
    {
        text = "";
        if (!TryReadUVarint(data, ref pos, out ulong lenU, out error))
        {
            return false;
        }
        if (lenU > MaxSingleStringBytes)
        {
            error = $"分享码单字段长度超出安全上限（最多 {MaxSingleStringBytes} 字节）。";
            return false;
        }
        int len = (int)lenU;
        if (len > data.Length - pos)
        {
            error = "分享码字符串数据截断，请确认已完整复制。";
            return false;
        }
        try
        {
            text = len == 0 ? "" : Encoding.UTF8.GetString(data, pos, len);
            pos += len;
            return true;
        }
        catch
        {
            error = "分享码包含非法 UTF-8 字符序列。";
            return false;
        }
    }

    private static bool TryParseCreatedAtMinutes(string? createdAtIso, out ulong mins)
    {
        mins = 0;
        if (string.IsNullOrWhiteSpace(createdAtIso))
        {
            return false;
        }
        if (!DateTimeOffset.TryParse(
                createdAtIso.Trim(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset dto))
        {
            return false;
        }
        long unixSec = dto.ToUnixTimeSeconds();
        mins = unixSec <= EpochBase ? 0UL : (ulong)((unixSec - EpochBase) / 60L);
        return true;
    }

    private static bool TryResolveModKeyIndex(string rawKey, Dictionary<string, int> keyToIndex, out int idx)
    {
        if (keyToIndex.TryGetValue(rawKey, out idx))
        {
            return true;
        }
        if (rawKey.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            string bare = rawKey.Substring("workshop:".Length);
            if (keyToIndex.TryGetValue(bare, out idx))
            {
                return true;
            }
        }
        return false;
    }

    private static List<(string FileName, List<(string Section, List<(string Key, string Value)> Kvs)> Sections)>
        FilterAndSortCfgOverrides(Dictionary<string, Dictionary<string, Dictionary<string, string>>> rawCfg)
    {
        var result = new List<(string, List<(string, List<(string, string)>)>)>();
        int totalLeaves = 0;

        foreach (var fileKv in rawCfg.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            string cfgFile = fileKv.Key.Trim();
            if (IsBlacklistedConfigFile(cfgFile) || !SafeCfgNameRegex.IsMatch(cfgFile))
            {
                continue;
            }
            var secList = new List<(string, List<(string, string)>)>();
            foreach (var secKv in fileKv.Value.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                string secName = secKv.Key.Trim();
                if (string.IsNullOrEmpty(secName))
                {
                    continue;
                }
                var kvList = new List<(string, string)>();
                foreach (var keyKv in secKv.Value.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    if (totalLeaves >= MaxCfgOverrideEntries)
                    {
                        break;
                    }
                    string k = keyKv.Key.Trim();
                    string v = (keyKv.Value ?? "").Trim();
                    if (IsSensitiveCfgEntry(k, v, secName))
                    {
                        continue;
                    }
                    kvList.Add((k, v));
                    totalLeaves++;
                }
                if (kvList.Count > 0)
                {
                    secList.Add((secName, kvList));
                }
                if (totalLeaves >= MaxCfgOverrideEntries)
                {
                    break;
                }
            }
            if (secList.Count > 0)
            {
                result.Add((cfgFile, secList));
            }
            if (totalLeaves >= MaxCfgOverrideEntries)
            {
                break;
            }
        }

        return result;
    }

    private static string ResolveBestWorkshopTitle(
        string workshopId,
        string? remoteTitle,
        string? localName,
        string? cachedTitle,
        string? payloadTitle)
    {
        if (!string.IsNullOrWhiteSpace(remoteTitle)) return remoteTitle!.Trim();
        if (!string.IsNullOrWhiteSpace(localName)) return localName!.Trim();
        if (!string.IsNullOrWhiteSpace(cachedTitle)) return cachedTitle!.Trim();
        if (!string.IsNullOrWhiteSpace(payloadTitle)) return payloadTitle!.Trim();
        return $"工坊模组 #{workshopId}";
    }

    private static JsonObject BuildJsonObjectFromPayload(ShareCodePayload payload)
    {
        var wsArr = new JsonArray();
        foreach (ShareCodeWorkshopModItem m in payload.WorkshopMods)
        {
            wsArr.Add(new JsonObject
            {
                ["id"] = m.Id,
                ["title"] = m.Title,
                ["updated_at"] = m.UpdatedAt,
            });
        }

        var localArr = new JsonArray();
        foreach (ShareCodeLocalModHint lm in payload.LocalModsHint)
        {
            localArr.Add(new JsonObject
            {
                ["slug"] = lm.Slug,
                ["name"] = lm.Name,
            });
        }

        var winnersObj = new JsonObject();
        foreach (var kv in payload.AppearanceWinners.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            winnersObj[kv.Key] = kv.Value;
        }

        var cfgObj = new JsonObject();
        foreach (var (cfgFile, sections) in FilterAndSortCfgOverrides(payload.CfgOverrides))
        {
            var secObj = new JsonObject();
            foreach (var (secName, kvs) in sections)
            {
                var keyObj = new JsonObject();
                foreach (var (k, v) in kvs)
                {
                    keyObj[k] = v;
                }
                if (keyObj.Count > 0)
                {
                    secObj[secName] = keyObj;
                }
            }
            if (secObj.Count > 0)
            {
                cfgObj[cfgFile] = secObj;
            }
        }

        return new JsonObject
        {
            ["schema"] = payload.Schema,
            ["app_version"] = string.IsNullOrEmpty(payload.AppVersion) ? CurrentAppVersion : payload.AppVersion,
            ["name"] = payload.Name,
            ["created_at"] = string.IsNullOrEmpty(payload.CreatedAt) ? StandaloneJsonHelper.NowIsoUtc() : payload.CreatedAt,
            ["game_version"] = payload.GameVersion,
            ["workshop_mods"] = wsArr,
            ["local_mods_hint"] = localArr,
            ["appearance_priority"] = StandaloneJsonHelper.ToJsonArray(payload.AppearancePriority),
            ["appearance_winners"] = winnersObj,
            ["cfg_overrides"] = cfgObj,
        };
    }

    private static void ExtractSanitizedCfgOverrides(
        string cfgDir,
        HashSet<string> enabledCfgFiles,
        Dictionary<string, Dictionary<string, Dictionary<string, string>>> dest,
        out int exportedCount,
        out int skippedSensitive)
    {
        exportedCount = 0;
        skippedSensitive = 0;

        string[] allCfgs;
        try
        {
            allCfgs = Directory.GetFiles(cfgDir, "*.cfg", SearchOption.TopDirectoryOnly);
            Array.Sort(allCfgs, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        foreach (string cfgPath in allCfgs)
        {
            string fname = Path.GetFileName(cfgPath);
            if (IsBlacklistedConfigFile(fname) || !SafeCfgNameRegex.IsMatch(fname))
            {
                continue;
            }
            if (enabledCfgFiles.Count > 0 && !enabledCfgFiles.Contains(fname))
            {
                continue;
            }

            string text;
            try
            {
                text = StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(cfgPath));
            }
            catch
            {
                continue;
            }

            string currentSection = "";
            string? pendingDefault = null;

            foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    pendingDefault = null;
                    continue;
                }
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                {
                    currentSection = line.Substring(1, line.Length - 2).Trim();
                    pendingDefault = null;
                    continue;
                }
                if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal))
                {
                    Match dm = DefaultValueCommentRegex.Match(line);
                    if (dm.Success)
                    {
                        pendingDefault = dm.Groups[1].Value.Trim();
                    }
                    continue;
                }

                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0 || string.IsNullOrEmpty(currentSection))
                {
                    pendingDefault = null;
                    continue;
                }

                string key = line.Substring(0, eqIdx).Trim();
                string val = line.Substring(eqIdx + 1).Trim();
                string? defVal = pendingDefault;
                pendingDefault = null;

                if (defVal == null)
                {
                    continue;
                }
                if (string.Equals(val, defVal, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (IsSensitiveCfgEntry(key, val, currentSection))
                {
                    skippedSensitive++;
                    continue;
                }
                if (exportedCount >= MaxCfgOverrideEntries)
                {
                    return;
                }

                if (!dest.TryGetValue(fname, out var secDict))
                {
                    secDict = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                    dest[fname] = secDict;
                }
                if (!secDict.TryGetValue(currentSection, out var keyDict))
                {
                    keyDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    secDict[currentSection] = keyDict;
                }
                keyDict[key] = val;
                exportedCount++;
            }
        }
    }

    private static string StripAllWhitespace(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c != '\uFEFF' && !char.IsWhiteSpace(c))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
