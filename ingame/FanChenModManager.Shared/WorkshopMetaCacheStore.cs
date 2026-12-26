using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

public sealed class WorkshopCachedMetaEntry
{
    public string PublishedFileId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string PreviewUrl { get; set; } = "";
    public string Category { get; set; } = "";
    public int StarRating { get; set; } = -1;
    public int TotalVotes { get; set; } = 0;
    public long Subscriptions { get; set; } = 0;
    public long TimeUpdated { get; set; } = 0;
}

/// <summary>
/// Thread-safe persistent Steam Workshop metadata cache shared by Python Desktop,
/// In-Game SteamWorkshopService, and StandaloneModScanner.
/// Reads & mirrors <manager_data_dir>/workshop_meta_cache.json and
/// <game_dir>/BepInEx/cache/FanChenModManager/workshop_meta_cache.json.
/// </summary>
public static class WorkshopMetaCacheStore
{
    private static readonly object SyncLock = new();
    private static readonly Regex NumericSteamIdRegex = new(@"^\d{15,20}$", RegexOptions.Compiled);

    private static Dictionary<string, WorkshopCachedMetaEntry>? _cachedSnapshot;
    private static string _cachedFingerprint = "";

    public static bool IsNumericSteamId(string? author)
    {
        if (string.IsNullOrWhiteSpace(author))
        {
            return false;
        }
        return NumericSteamIdRegex.IsMatch(author!.Trim());
    }

    public static Dictionary<string, WorkshopCachedMetaEntry> LoadMerged(StandalonePaths? paths)
    {
        return LoadMerged(paths?.GameDir, paths?.EffectiveManagerDataDir);
    }

    public static Dictionary<string, WorkshopCachedMetaEntry> LoadMerged(string? gameDir, string? managerDataDir)
    {
        List<string> files = GetCandidateCachePaths(gameDir, managerDataDir);
        string fp = BuildFilesFingerprint(files);

        lock (SyncLock)
        {
            if (_cachedSnapshot != null && string.Equals(_cachedFingerprint, fp, StringComparison.Ordinal))
            {
                return CloneDictionary(_cachedSnapshot);
            }

            var merged = new Dictionary<string, WorkshopCachedMetaEntry>(StringComparer.Ordinal);
            foreach (string file in files)
            {
                if (!File.Exists(file))
                {
                    continue;
                }
                JsonObject? root = StandaloneJsonHelper.TryParseJsonObjectFile(file);
                if (root == null)
                {
                    continue;
                }
                MergeJsonObjectIntoMap(root, merged);
            }

            _cachedSnapshot = merged;
            _cachedFingerprint = fp;
            return CloneDictionary(merged);
        }
    }

    public static void UpsertBatch(
        StandalonePaths? paths,
        IEnumerable<WorkshopCachedMetaEntry> entries)
    {
        UpsertBatch(paths?.GameDir, paths?.EffectiveManagerDataDir, entries);
    }

    public static void UpsertBatch(
        string? gameDir,
        string? managerDataDir,
        IEnumerable<WorkshopCachedMetaEntry> entries)
    {
        if (entries == null)
        {
            return;
        }

        List<WorkshopCachedMetaEntry> incomingList = entries
            .Where(e => e != null && !string.IsNullOrWhiteSpace(e.PublishedFileId))
            .ToList();
        if (incomingList.Count == 0)
        {
            return;
        }

        lock (SyncLock)
        {
            List<string> files = GetCandidateCachePaths(gameDir, managerDataDir);
            var merged = new Dictionary<string, WorkshopCachedMetaEntry>(StringComparer.Ordinal);

            foreach (string file in files)
            {
                if (!File.Exists(file))
                {
                    continue;
                }
                JsonObject? root = StandaloneJsonHelper.TryParseJsonObjectFile(file);
                if (root != null)
                {
                    MergeJsonObjectIntoMap(root, merged);
                }
            }

            bool anyChanged = false;
            foreach (WorkshopCachedMetaEntry incoming in incomingList)
            {
                string id = incoming.PublishedFileId.Trim();
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                if (merged.TryGetValue(id, out WorkshopCachedMetaEntry? existing))
                {
                    if (MergeEntryInPlace(existing, incoming))
                    {
                        anyChanged = true;
                    }
                }
                else
                {
                    merged[id] = CloneEntry(incoming, id);
                    anyChanged = true;
                }
            }

            if (!anyChanged && files.All(File.Exists))
            {
                _cachedSnapshot = merged;
                _cachedFingerprint = BuildFilesFingerprint(files);
                return;
            }

            JsonObject serialized = SerializeMapToJsonObject(merged);
            foreach (string target in GetWritableCachePaths(gameDir, managerDataDir))
            {
                try
                {
                    StandaloneJsonHelper.AtomicWriteJson(target, serialized);
                }
                catch
                {
                    // Best effort write to mirror/primary cache
                }
            }

            _cachedSnapshot = merged;
            _cachedFingerprint = BuildFilesFingerprint(GetCandidateCachePaths(gameDir, managerDataDir));
        }
    }

    public static void SyncMirrorIfNeeded(string? gameDir, string? managerDataDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return;
        }

        lock (SyncLock)
        {
            List<string> files = GetCandidateCachePaths(gameDir, managerDataDir);
            if (!files.Any(File.Exists))
            {
                return;
            }

            var merged = new Dictionary<string, WorkshopCachedMetaEntry>(StringComparer.Ordinal);
            foreach (string file in files)
            {
                if (File.Exists(file))
                {
                    JsonObject? root = StandaloneJsonHelper.TryParseJsonObjectFile(file);
                    if (root != null)
                    {
                        MergeJsonObjectIntoMap(root, merged);
                    }
                }
            }

            if (merged.Count == 0)
            {
                return;
            }

            JsonObject serialized = SerializeMapToJsonObject(merged);
            foreach (string target in GetWritableCachePaths(gameDir, managerDataDir))
            {
                try
                {
                    StandaloneJsonHelper.AtomicWriteJson(target, serialized);
                }
                catch
                {
                    // Best effort mirror sync
                }
            }

            _cachedSnapshot = merged;
            _cachedFingerprint = BuildFilesFingerprint(GetCandidateCachePaths(gameDir, managerDataDir));
        }
    }

    /// <summary>
    /// Cleans external UGC titles/authors of surrogate-pair emojis, enclosed numbers, and unsupported symbol blocks
    /// so WorldApart's Chinese SDF font never renders missing-glyph tofu boxes.
    /// </summary>
    public static string SanitizeDisplayText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var sb = new StringBuilder(raw!.Length + 8);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            int cp = c;
            // Variation selectors, zero-width joiners, Private Use Area
            if ((cp >= 0xFE00 && cp <= 0xFE0F) ||
                (cp >= 0x200B && cp <= 0x200F) ||
                cp == 0xFEFF ||
                (cp >= 0xE000 && cp <= 0xF8FF))
            {
                continue;
            }

            // Enclosed numbers: 0x2460..0x2473 -> "1.".."20.", 0x2474..0x2487 -> "(1)".."(20)", 0x2488..0x249B -> "1.".."20."
            if (cp >= 0x2460 && cp <= 0x2473)
            {
                sb.Append(cp - 0x2460 + 1).Append(". ");
                continue;
            }
            if (cp >= 0x2474 && cp <= 0x2487)
            {
                sb.Append('(').Append(cp - 0x2474 + 1).Append(')');
                continue;
            }
            if (cp >= 0x2488 && cp <= 0x249B)
            {
                sb.Append(cp - 0x2488 + 1).Append(". ");
                continue;
            }

            // Unsupported arrows, math operators, geometric shapes, dingbats, misc symbols
            if ((cp >= 0x2190 && cp <= 0x23FF) ||
                (cp >= 0x25A0 && cp <= 0x27BF) ||
                (cp >= 0x2B00 && cp <= 0x2BFF))
            {
                continue;
            }

            sb.Append(c);
        }

        return Regex.Replace(sb.ToString(), @"\s{2,}", " ").Trim();
    }

    private static List<string> GetCandidateCachePaths(string? gameDir, string? managerDataDir)
    {
        var list = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            list.Add(Path.Combine(gameDir!, "BepInEx", "cache", "FanChenModManager", "workshop_meta_cache.json"));
        }
        if (!string.IsNullOrWhiteSpace(managerDataDir))
        {
            string p = Path.Combine(managerDataDir!, "workshop_meta_cache.json");
            if (!list.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(p);
            }
        }
        return list;
    }

    private static List<string> GetWritableCachePaths(string? gameDir, string? managerDataDir)
    {
        var list = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(managerDataDir))
        {
            list.Add(Path.Combine(managerDataDir!, "workshop_meta_cache.json"));
        }
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            string mirror = Path.Combine(gameDir!, "BepInEx", "cache", "FanChenModManager", "workshop_meta_cache.json");
            if (!list.Contains(mirror, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(mirror);
            }
        }
        return list;
    }

    private static void MergeJsonObjectIntoMap(
        JsonObject root,
        Dictionary<string, WorkshopCachedMetaEntry> map)
    {
        JsonObject container = root["items"] is JsonObject itemsNode ? itemsNode : root;
        foreach (var kv in container)
        {
            if (kv.Value is not JsonObject itemObj)
            {
                continue;
            }
            string id = (StandaloneJsonHelper.GetString(itemObj, "publishedfileid")
                         ?? StandaloneJsonHelper.GetString(itemObj, "id")
                         ?? kv.Key).Trim();
            if (string.IsNullOrEmpty(id) || id.Equals("schema_version", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parsed = new WorkshopCachedMetaEntry
            {
                PublishedFileId = id,
                Title = StandaloneJsonHelper.GetString(itemObj, "title") ?? "",
                Author = StandaloneJsonHelper.GetString(itemObj, "author") ?? "",
                PreviewUrl = StandaloneJsonHelper.GetString(itemObj, "preview_url") ?? "",
                Category = StandaloneJsonHelper.GetString(itemObj, "category")
                           ?? StandaloneJsonHelper.GetString(itemObj, "category_label")
                           ?? "",
                StarRating = StandaloneJsonHelper.GetInt(itemObj, "star_rating", -1),
                TotalVotes = StandaloneJsonHelper.GetInt(itemObj, "total_votes", 0),
                Subscriptions = GetLong(itemObj, "subscriptions", 0),
                TimeUpdated = GetLong(itemObj, "time_updated", 0),
            };

            if (map.TryGetValue(id, out WorkshopCachedMetaEntry? existing))
            {
                MergeEntryInPlace(existing, parsed);
            }
            else
            {
                map[id] = CloneEntry(parsed, id);
            }
        }
    }

    private static bool MergeEntryInPlace(WorkshopCachedMetaEntry target, WorkshopCachedMetaEntry incoming)
    {
        bool changed = false;

        string inTitle = (incoming.Title ?? "").Trim();
        if (!string.IsNullOrEmpty(inTitle) && !string.Equals(target.Title, inTitle, StringComparison.Ordinal))
        {
            target.Title = inTitle;
            changed = true;
        }

        string inAuthor = (incoming.Author ?? "").Trim();
        if (!string.IsNullOrEmpty(inAuthor))
        {
            bool incomingIsNumeric = IsNumericSteamId(inAuthor);
            bool existingHasRealName = !string.IsNullOrWhiteSpace(target.Author) && !IsNumericSteamId(target.Author);
            if (!incomingIsNumeric || !existingHasRealName)
            {
                if (!string.Equals(target.Author, inAuthor, StringComparison.Ordinal))
                {
                    target.Author = inAuthor;
                    changed = true;
                }
            }
        }

        string inPreview = (incoming.PreviewUrl ?? "").Trim();
        if (!string.IsNullOrEmpty(inPreview) && !string.Equals(target.PreviewUrl, inPreview, StringComparison.Ordinal))
        {
            target.PreviewUrl = inPreview;
            changed = true;
        }

        string inCat = (incoming.Category ?? "").Trim();
        if (!string.IsNullOrEmpty(inCat) && !string.Equals(target.Category, inCat, StringComparison.Ordinal))
        {
            target.Category = inCat;
            changed = true;
        }

        if (incoming.StarRating > 0 && target.StarRating != incoming.StarRating)
        {
            target.StarRating = incoming.StarRating;
            changed = true;
        }

        if (incoming.TotalVotes > 0 && incoming.TotalVotes != target.TotalVotes)
        {
            int nextVotes = Math.Max(target.TotalVotes, incoming.TotalVotes);
            if (nextVotes != target.TotalVotes)
            {
                target.TotalVotes = nextVotes;
                changed = true;
            }
        }

        if (incoming.Subscriptions > 0 && incoming.Subscriptions != target.Subscriptions)
        {
            target.Subscriptions = incoming.Subscriptions;
            changed = true;
        }

        if (incoming.TimeUpdated > target.TimeUpdated)
        {
            target.TimeUpdated = incoming.TimeUpdated;
            changed = true;
        }

        return changed;
    }

    private static JsonObject SerializeMapToJsonObject(Dictionary<string, WorkshopCachedMetaEntry> map)
    {
        var root = new JsonObject();
        foreach (var kv in map.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            WorkshopCachedMetaEntry e = kv.Value;
            root[kv.Key] = new JsonObject
            {
                ["title"] = e.Title,
                ["author"] = e.Author,
                ["preview_url"] = e.PreviewUrl,
                ["category"] = e.Category,
                ["star_rating"] = e.StarRating,
                ["total_votes"] = e.TotalVotes,
                ["subscriptions"] = e.Subscriptions,
                ["time_updated"] = e.TimeUpdated,
            };
        }
        return root;
    }

    private static WorkshopCachedMetaEntry CloneEntry(WorkshopCachedMetaEntry src, string? overrideId = null)
    {
        return new WorkshopCachedMetaEntry
        {
            PublishedFileId = overrideId ?? src.PublishedFileId,
            Title = (src.Title ?? "").Trim(),
            Author = (src.Author ?? "").Trim(),
            PreviewUrl = (src.PreviewUrl ?? "").Trim(),
            Category = (src.Category ?? "").Trim(),
            StarRating = src.StarRating > 0 ? src.StarRating : -1,
            TotalVotes = Math.Max(0, src.TotalVotes),
            Subscriptions = Math.Max(0L, src.Subscriptions),
            TimeUpdated = Math.Max(0L, src.TimeUpdated),
        };
    }

    private static Dictionary<string, WorkshopCachedMetaEntry> CloneDictionary(
        Dictionary<string, WorkshopCachedMetaEntry> src)
    {
        var copy = new Dictionary<string, WorkshopCachedMetaEntry>(src.Count, StringComparer.Ordinal);
        foreach (var kv in src)
        {
            copy[kv.Key] = CloneEntry(kv.Value);
        }
        return copy;
    }

    private static string BuildFilesFingerprint(List<string> files)
    {
        var sb = new StringBuilder();
        foreach (string f in files)
        {
            sb.Append(f).Append('=');
            if (File.Exists(f))
            {
                try
                {
                    var fi = new FileInfo(f);
                    sb.Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks);
                }
                catch
                {
                    sb.Append("err");
                }
            }
            else
            {
                sb.Append("none");
            }
            sb.Append('|');
        }
        return sb.ToString();
    }

    private static long GetLong(JsonObject obj, string key, long fallback)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? n) || n == null)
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
            if (v.TryGetValue<string>(out string? sv) && long.TryParse(sv, out long parsed))
            {
                return parsed;
            }
        }
        return fallback;
    }
}
