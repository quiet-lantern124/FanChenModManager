using System.Text;

namespace FanChenModManager.InGame.Models;

public sealed class WorkshopActiveDownloadEntry
{
    public ulong PublishedFileId { get; init; }
    public string Title { get; set; } = "";
    public bool IsDownloading { get; init; }
    public bool IsQueued { get; init; }
    public long DownloadedBytes { get; init; }
    public long TotalBytes { get; init; }
    public int ProgressPercent { get; init; }

    public string FormatCompactItem()
    {
        string safeTitle = string.IsNullOrWhiteSpace(Title) ? $"#{PublishedFileId}" : Title;
        if (safeTitle.Length > 14)
        {
            safeTitle = safeTitle.Substring(0, 14) + "...";
        }

        if (IsDownloading)
        {
            if (TotalBytes > 0)
            {
                double doneMb = DownloadedBytes / (1024.0 * 1024.0);
                double totalMb = TotalBytes / (1024.0 * 1024.0);
                string mbStr = totalMb >= 10.0
                    ? $"{doneMb:0}/{totalMb:0} MB"
                    : $"{doneMb:0.0}/{totalMb:0.0} MB";
                return $"{safeTitle} {ProgressPercent}% ({mbStr})";
            }
            return $"{safeTitle} 下载中";
        }
        return $"{safeTitle} 排队中";
    }
}

public enum WorkshopSortMode
{
    Trend = 0,
    TopRated = 1,
    MostSubscribed = 2,
    MostRecent = 3,
}

public enum WorkshopCategoryFilter
{
    All = 0,
    Functional = 1,
    Appearance = 2,
    Subscribed = 3,
}

public enum WorkshopLiveStateKind
{
    NotSubscribed = 0,
    Pending = 1,
    Downloading = 2,
    NeedsUpdate = 3,
    Installed = 4,
}

public enum WorkshopQuerySource
{
    DesktopProxy = 0,
    DirectHttpSsr = 1,
    NativeSteamUgc = 2,
    LocalSubscribedScan = 3,
}

public static class WorkshopFormatting
{
    public static string ToSortApiValue(WorkshopSortMode mode) => mode switch
    {
        WorkshopSortMode.TopRated => "toprated",
        WorkshopSortMode.MostSubscribed => "mostsubscribed",
        WorkshopSortMode.MostRecent => "mostrecent",
        _ => "trend",
    };

    public static WorkshopSortMode ParseSortMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "toprated" => WorkshopSortMode.TopRated,
        "mostsubscribed" => WorkshopSortMode.MostSubscribed,
        "mostrecent" => WorkshopSortMode.MostRecent,
        _ => WorkshopSortMode.Trend,
    };

    public static string GetSortDisplayName(WorkshopSortMode mode) => mode switch
    {
        WorkshopSortMode.Trend => "近期热门",
        WorkshopSortMode.TopRated => "好评星级",
        WorkshopSortMode.MostSubscribed => "最多订阅",
        WorkshopSortMode.MostRecent => "最新发布",
        _ => "近期热门",
    };

    public static string ToCategoryApiValue(WorkshopCategoryFilter category) => category switch
    {
        WorkshopCategoryFilter.Functional => "functional",
        WorkshopCategoryFilter.Appearance => "appearance",
        WorkshopCategoryFilter.Subscribed => "subscribed",
        _ => "all",
    };

    public static WorkshopCategoryFilter ParseCategoryFilter(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "functional" => WorkshopCategoryFilter.Functional,
        "appearance" => WorkshopCategoryFilter.Appearance,
        "subscribed" => WorkshopCategoryFilter.Subscribed,
        _ => WorkshopCategoryFilter.All,
    };

    public static string GetCategoryDisplayName(WorkshopCategoryFilter category) => category switch
    {
        WorkshopCategoryFilter.All => "全部",
        WorkshopCategoryFilter.Functional => "功能扩展",
        WorkshopCategoryFilter.Appearance => "角色外观",
        WorkshopCategoryFilter.Subscribed => "已订阅",
        _ => "全部",
    };

    public static string GetSourceDisplayName(WorkshopQuerySource source) => source switch
    {
        WorkshopQuerySource.DesktopProxy => "桌面缓存加速",
        WorkshopQuerySource.DirectHttpSsr => "Steam 社区直连",
        WorkshopQuerySource.NativeSteamUgc => "Steam 原生通道",
        WorkshopQuerySource.LocalSubscribedScan => "本机已订阅列表",
        _ => "创意工坊",
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "未知大小";
        }
        if (bytes < 1024L)
        {
            return $"{bytes} B";
        }
        if (bytes < 1024L * 1024L)
        {
            return $"{bytes / 1024.0:0.#} KB";
        }
        if (bytes < 1024L * 1024L * 1024L)
        {
            double mb = bytes / (1024.0 * 1024.0);
            return mb >= 100.0 ? $"{mb:0} MB" : $"{mb:0.#} MB";
        }
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        return $"{gb:0.00} GB";
    }

    public static string FormatCount(long count)
    {
        if (count <= 0)
        {
            return "0";
        }
        if (count < 10000L)
        {
            return count.ToString();
        }
        if (count < 100000000L)
        {
            return $"{count / 10000.0:0.0}万";
        }
        return $"{count / 100000000.0:0.00}亿";
    }

    public static string FormatUnixDate(long unixSeconds)
    {
        if (unixSeconds <= 0)
        {
            return "";
        }
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("yyyy-MM-dd");
        }
        catch
        {
            return "";
        }
    }

    public static string FormatRatingFallback(int starRating, int totalVotes)
    {
        return FormatRatingFallback(starRating, (long)totalVotes);
    }

    public static string FormatRatingFallback(int starRating, long totalVotes)
    {
        if (starRating >= 1 && starRating <= 5)
        {
            return totalVotes > 0 ? $"{starRating} 星 ({totalVotes})" : $"{starRating} 星";
        }
        return totalVotes > 0 ? $"{totalVotes} 人评价" : "暂无评价";
    }

    private static readonly string[] UpperRomanNumerals =
    {
        "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI", "XII",
    };

    private static readonly string[] LowerRomanNumerals =
    {
        "i", "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x", "xi", "xii",
    };

    /// <summary>
    /// Deep Unicode font sanitizer for external UGC text (titles, authors, descriptions, and READMEs)
    /// rendered inside WorldApart's Chinese SDF TMP_FontAsset:
    /// - Converts enclosed numbers (U+2460..2473 -> 1. .. 20., U+2474..2487 -> (1)..(20), U+2488..249B -> 1. .. 20.)
    /// - Converts readable symbols (TM, (c), (R), C/F, Roman numerals I..XII, box horizontal lines -> '-')
    /// - Strips UTF-16 surrogate pairs (emojis), combining diacritical marks (U+0300..036F), variation selectors
    ///   (U+FE00..FE0F), keycaps (U+20E3), zero-width chars, Private Use Area (U+E000..F8FF), Specials (U+FFF0..FFFF),
    ///   box-drawing/block elements (U+2500..259F), rare symbol/ornament blocks (U+2190..23FF, U+25A0..27FF,
    ///   U+2800..2BFF, U+2E00..2E7F, U+3200..33FF, U+FE30..FE4F), and exotic CJK/general dingbats
    /// - 100% whitelist-preserves visible ASCII, basic CJK ideographs (U+4E00..9FFF), and standard Chinese/English
    ///   punctuation without ever stripping U+3000..303F or U+FF01..FF5E as whole blocks
    /// - Replaces decorative leading bullets with clean middle-dot bullets ("\u00B7 ").
    /// </summary>
    public static string SanitizeExternalUgcText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return "";
        }

        string src = raw!;
        var sb = new StringBuilder(src.Length + 16);
        bool atLineStart = true;

        for (int i = 0; i < src.Length; i++)
        {
            char ch = src[i];

            if (ch == '\r')
            {
                continue;
            }
            if (ch == '\n')
            {
                TrimTrailingHorizontalSpaces(sb);
                sb.Append('\n');
                atLineStart = true;
                continue;
            }

            // 1. Strip UTF-16 surrogate pairs (all astral plane emojis & symbols) and orphan surrogates
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < src.Length && char.IsLowSurrogate(src[i + 1]))
                {
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(ch))
            {
                continue;
            }

            int cp = ch;

            // 2. Strip control chars, combining diacritical marks, variation selectors, zero-width chars, PUA, and Specials (U+FFF0..FFFF)
            if ((cp < 0x0020 && cp != '\t') ||
                (cp >= 0x007F && cp <= 0x009F) ||
                (cp >= 0x0300 && cp <= 0x036F) ||
                (cp >= 0x1AB0 && cp <= 0x1AFF) ||
                (cp >= 0x1DC0 && cp <= 0x1DFF) ||
                (cp >= 0x20D0 && cp <= 0x20FF) ||
                (cp >= 0xFE00 && cp <= 0xFE0F) ||
                (cp >= 0xFE20 && cp <= 0xFE2F) ||
                (cp >= 0x200B && cp <= 0x200F) ||
                (cp >= 0x2028 && cp <= 0x202E) ||
                (cp >= 0x2060 && cp <= 0x206F) ||
                cp == 0xFEFF ||
                (cp >= 0xE000 && cp <= 0xF8FF) ||
                (cp >= 0xFFF0 && cp <= 0xFFFF))
            {
                continue;
            }

            // 3. Normalize special horizontal spaces (NBSP, Unicode spaces, Ideographic space U+3000) to ASCII space
            if (cp == 0x00A0 || cp == 0x3000 || (cp >= 0x2000 && cp <= 0x200A))
            {
                AppendNormalizedSpace(sb, atLineStart);
                continue;
            }

            // 4. Readable ASCII conversions for trademark/copyright/degree/Roman numerals
            if (cp == 0x2122)
            {
                sb.Append("TM");
                atLineStart = false;
                continue;
            }
            if (cp == 0x00A9)
            {
                sb.Append("(c)");
                atLineStart = false;
                continue;
            }
            if (cp == 0x00AE)
            {
                sb.Append("(R)");
                atLineStart = false;
                continue;
            }
            if (cp == 0x2103)
            {
                sb.Append('C');
                atLineStart = false;
                continue;
            }
            if (cp == 0x2109)
            {
                sb.Append('F');
                atLineStart = false;
                continue;
            }
            if (cp == 0x2116)
            {
                sb.Append("No.");
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2160 && cp <= 0x216B)
            {
                sb.Append(UpperRomanNumerals[cp - 0x2160]);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2170 && cp <= 0x217B)
            {
                sb.Append(LowerRomanNumerals[cp - 0x2170]);
                atLineStart = false;
                continue;
            }

            // 5. Convert enclosed numbers to clean ASCII numerals supported by every font (before U+2460/U+2776/U+3200 stripping)
            if (cp == 0x24EA)
            {
                AppendConvertedNumberDot(sb, 0, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2460 && cp <= 0x2473)
            {
                AppendConvertedNumberDot(sb, cp - 0x2460 + 1, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2474 && cp <= 0x2487)
            {
                int n = cp - 0x2474 + 1;
                sb.Append('(').Append(n).Append(')');
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2488 && cp <= 0x249B)
            {
                AppendConvertedNumberDot(sb, cp - 0x2488 + 1, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x24EB && cp <= 0x24F4)
            {
                AppendConvertedNumberDot(sb, cp - 0x24EB + 11, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2776 && cp <= 0x277F)
            {
                AppendConvertedNumberDot(sb, cp - 0x2776 + 1, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x2780 && cp <= 0x2789)
            {
                AppendConvertedNumberDot(sb, cp - 0x2780 + 1, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x278A && cp <= 0x2793)
            {
                AppendConvertedNumberDot(sb, cp - 0x278A + 1, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x3251 && cp <= 0x325F)
            {
                AppendConvertedNumberDot(sb, cp - 0x3251 + 21, src, i);
                atLineStart = false;
                continue;
            }
            if (cp >= 0x32B1 && cp <= 0x32BF)
            {
                AppendConvertedNumberDot(sb, cp - 0x32B1 + 36, src, i);
                atLineStart = false;
                continue;
            }

            // 6. Box-drawing horizontal lines -> '-', all other box-drawing & block elements (U+2500..259F) stripped
            if (cp >= 0x2500 && cp <= 0x259F)
            {
                if (IsHorizontalBoxLineCodePoint(cp))
                {
                    sb.Append('-');
                    atLineStart = false;
                }
                continue;
            }

            // 7. Decorative bullet markers -> clean "\u00B7 " when leading a line, stripped when decorative filler
            if (IsDecorativeBulletCodePoint(cp))
            {
                if (atLineStart)
                {
                    sb.Append('\u00B7').Append(' ');
                    atLineStart = false;
                    // Skip immediate duplicate space after bullet in source
                    while (i + 1 < src.Length && src[i + 1] == ' ')
                    {
                        i++;
                    }
                }
                continue;
            }

            // 8. Rightward arrows & math operators inside symbol blocks
            if (cp == 0x2192 || cp == 0x21D2 || cp == 0x2794 || cp == 0x279C || cp == 0x27A1 || cp == 0x2B95)
            {
                if (!atLineStart)
                {
                    if (sb.Length > 0 && sb[^1] != ' ')
                    {
                        sb.Append(' ');
                    }
                    sb.Append("-> ");
                    while (i + 1 < src.Length && src[i + 1] == ' ')
                    {
                        i++;
                    }
                }
                continue;
            }
            if (cp == 0x2212)
            {
                sb.Append('-');
                atLineStart = false;
                continue;
            }

            // 9. Strip remaining unsupported symbol/ornament blocks while strictly preserving standard Chinese/English punctuation
            if (IsUnsupportedExoticSymbolCodePoint(cp))
            {
                continue;
            }

            // Collapse leading spaces left behind after stripping a leading emoji or ornament
            if (ch == ' ' || ch == '\t')
            {
                AppendNormalizedSpace(sb, atLineStart);
                continue;
            }

            sb.Append(ch);
            atLineStart = false;
        }

        return sb.ToString().Trim();
    }

    internal static string SanitizeSingleLineTitleOrAuthor(string? raw)
    {
        string cleaned = SanitizeExternalUgcText(raw);
        if (cleaned.Contains('\n'))
        {
            cleaned = cleaned.Replace('\n', ' ');
        }
        while (cleaned.StartsWith("\u00B7 ", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..].TrimStart();
        }
        return cleaned.Trim();
    }

    private static void AppendNormalizedSpace(StringBuilder sb, bool atLineStart)
    {
        if (atLineStart)
        {
            return;
        }
        if (sb.Length > 0 && sb[^1] == ' ')
        {
            return;
        }
        sb.Append(' ');
    }

    private static void AppendConvertedNumberDot(StringBuilder sb, int number, string src, int currentIndex)
    {
        sb.Append(number).Append('.');
        if (currentIndex + 1 < src.Length)
        {
            char next = src[currentIndex + 1];
            if (next != ' ' && next != '\t' && next != '\r' && next != '\n')
            {
                sb.Append(' ');
            }
        }
    }

    private static bool IsHorizontalBoxLineCodePoint(int cp)
    {
        return cp == 0x2500 ||
               cp == 0x2501 ||
               cp == 0x2504 ||
               cp == 0x2505 ||
               cp == 0x2508 ||
               cp == 0x2509 ||
               cp == 0x254C ||
               cp == 0x254D ||
               cp == 0x2550;
    }

    private static bool IsUnsupportedExoticSymbolCodePoint(int cp)
    {
        // Remaining Letterlike / Number Forms (after TM/C/F/No./Roman conversions)
        if (cp >= 0x2100 && cp <= 0x218F) return true;
        // Arrows, Math Operators, Misc Technical, Control Pictures, OCR, remaining Enclosed Alphanumerics
        if (cp >= 0x2190 && cp <= 0x24FF) return true;
        // Geometric Shapes, Misc Symbols, Dingbats, Misc Math-A, Supplemental Arrows-A
        if (cp >= 0x25A0 && cp <= 0x27FF) return true;
        // Braille Patterns, Supplemental Arrows-B, Misc Math-B, Supplemental Math Ops, Misc Symbols & Arrows
        if (cp >= 0x2800 && cp <= 0x2BFF) return true;
        // Supplemental Punctuation ornamental brackets (e.g. U+2E22..2E29)
        if (cp >= 0x2E00 && cp <= 0x2E7F) return true;
        // Enclosed CJK Letters & Months, CJK Compatibility (after converted circled numbers)
        if (cp >= 0x3200 && cp <= 0x33FF) return true;
        // Vertical CJK compatibility ornament brackets (U+FE30..FE4F) & ornate parentheses (U+FD3E..FD3F)
        if ((cp >= 0xFE30 && cp <= 0xFE4F) || cp == 0xFD3E || cp == 0xFD3F) return true;

        // Specific rare exotic symbols in General Punctuation (preserves U+2013/2014/2018/2019/201C/201D/2026/2030)
        if (cp == 0x203B || (cp >= 0x203C && cp <= 0x2042) || (cp >= 0x2044 && cp <= 0x205F)) return true;

        // Specific rare exotic symbols in CJK Symbols & Punctuation (NEVER strips whole U+3000..303F!)
        // Preserves standard Chinese punctuation: 、。〈〉《》「」『』【】〔〕〜〇
        if (cp == 0x3004 ||
            cp == 0x3012 ||
            cp == 0x3013 ||
            (cp >= 0x3016 && cp <= 0x301B) ||
            (cp >= 0x301D && cp <= 0x303F))
        {
            return true;
        }

        return false;
    }

    private static bool IsDecorativeBulletCodePoint(int cp)
    {
        return cp == 0x2022 ||
               cp == 0x2023 ||
               cp == 0x2043 ||
               cp == 0x25AA ||
               cp == 0x25AB ||
               cp == 0x25B6 ||
               cp == 0x25B8 ||
               cp == 0x25C6 ||
               cp == 0x25C7 ||
               cp == 0x25C8 ||
               cp == 0x25CB ||
               cp == 0x25CF ||
               cp == 0x25E6;
    }

    private static void TrimTrailingHorizontalSpaces(StringBuilder sb)
    {
        while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\t'))
        {
            sb.Length--;
        }
    }
}

public sealed class WorkshopQueryOptions
{
    public WorkshopSortMode Sort { get; set; } = WorkshopSortMode.Trend;
    public WorkshopCategoryFilter Category { get; set; } = WorkshopCategoryFilter.All;
    public string SearchQuery { get; set; } = "";
    public int Page { get; set; } = 1;
    public int TrendDays { get; set; } = 7;
    public bool ForceRefresh { get; set; }

    public WorkshopQueryOptions CloneNormalized()
    {
        return new WorkshopQueryOptions
        {
            Sort = Sort,
            Category = Category,
            SearchQuery = (SearchQuery ?? "").Trim(),
            Page = Math.Max(1, Page),
            TrendDays = TrendDays <= 0 ? 7 : TrendDays,
            ForceRefresh = ForceRefresh,
        };
    }

    public string BuildCacheKey()
    {
        string q = (SearchQuery ?? "").Trim().ToLowerInvariant();
        int p = Math.Max(1, Page);
        int d = TrendDays <= 0 ? 7 : TrendDays;
        return $"{(int)Sort}|{(int)Category}|{p}|{d}|{q}";
    }
}

public readonly struct WorkshopLiveItemStatus
{
    public ulong PublishedFileId { get; init; }
    public WorkshopLiveStateKind State { get; init; }
    public uint RawStateFlags { get; init; }
    public bool IsSubscribed { get; init; }
    public bool IsInstalled { get; init; }
    public bool NeedsUpdate { get; init; }
    public ulong DownloadedBytes { get; init; }
    public ulong TotalBytes { get; init; }
    public float Progress01 { get; init; }
    public string InstallFolder { get; init; }
    public uint InstallTimestamp { get; init; }

    public bool IsDownloading =>
        State == WorkshopLiveStateKind.Downloading ||
        State == WorkshopLiveStateKind.Pending;

    public int ProgressPercent => (int)Math.Round(Math.Clamp(Progress01, 0f, 1f) * 100.0);

    public string StatusLabel => State switch
    {
        WorkshopLiveStateKind.Downloading => TotalBytes > 0 ? $"下载中 {ProgressPercent}%" : "正在下载...",
        WorkshopLiveStateKind.Pending => "排队下载...",
        WorkshopLiveStateKind.NeedsUpdate => "有更新待下载",
        WorkshopLiveStateKind.Installed => "已安装",
        _ => "未订阅",
    };

    public string DetailedProgressText
    {
        get
        {
            if (State == WorkshopLiveStateKind.Downloading && TotalBytes > 0)
            {
                string dl = WorkshopFormatting.FormatBytes((long)Math.Min(DownloadedBytes, long.MaxValue));
                string tot = WorkshopFormatting.FormatBytes((long)Math.Min(TotalBytes, long.MaxValue));
                return $"下载中 {ProgressPercent}% ({dl} / {tot})";
            }
            return StatusLabel;
        }
    }
}

public sealed class WorkshopItemEntry
{
    private string _rawIdString = "";

    public ulong PublishedFileId { get; set; }

    public string PublishedFileIdString
    {
        get => PublishedFileId > 0 ? PublishedFileId.ToString() : _rawIdString;
        set
        {
            _rawIdString = (value ?? "").Trim();
            if (ulong.TryParse(_rawIdString, out ulong parsed))
            {
                PublishedFileId = parsed;
            }
        }
    }

    public string Title { get; set; } = "";
    public string Author { get; set; } = "Steam 创作者";
    public string CreatorSteamId { get; set; } = "";
    public string CategoryLabel { get; set; } = "功能扩展";
    public string? KnownRuleId { get; set; }
    public string ShortDescription { get; set; } = "";
    public string FullDescriptionText { get; set; } = "";
    public string FullDescriptionBbcode { get; set; } = "";
    public bool HasFullDescription { get; set; }
    public string PreviewUrl { get; set; } = "";

    /// <summary>
    /// File size in bytes, parsed strictly as 64-bit integer to support 2GB+ mods without Int32 overflow.
    /// </summary>
    public long FileSizeBytes { get; set; }

    public long TimeCreated { get; set; }
    public long TimeUpdated { get; set; }
    public long Subscriptions { get; set; }
    public long LifetimeSubscriptions { get; set; }
    public long Favorited { get; set; }
    public long LifetimeFavorited { get; set; }
    public long Views { get; set; }
    public long NumComments { get; set; }

    /// <summary>
    /// Official 1..5 star rating from Steam SSR / ISteamUGC score, or -1 / 0 when insufficient votes exist.
    /// </summary>
    public int StarRating { get; set; } = -1;

    public bool HasStarRating => StarRating >= 1 && StarRating <= 5;
    public int ClampedStarCount => HasStarRating ? StarRating : 0;
    public long TotalVotes { get; set; }

    public List<string> Tags { get; set; } = new();

    public bool IsInstalledLocally { get; set; }
    public string LocalModId { get; set; } = "";
    public bool LocalEnabled { get; set; }
    public bool HasRemoteUpdate { get; set; }
    public string? LocalCoverFile { get; set; }

    public bool IsAppearanceCategory => string.Equals(CategoryLabel, "角色外观", StringComparison.Ordinal);
    public bool IsFunctionalCategory => !IsAppearanceCategory;

    public string WorkshopPageUrl => $"https://steamcommunity.com/sharedfiles/filedetails/?id={PublishedFileIdString}";
    public string SteamProtocolUrl => $"steam://url/CommunityFilePage/{PublishedFileIdString}";

    public string FormattedFileSize => WorkshopFormatting.FormatBytes(FileSizeBytes);
    public string FormattedSubscriptions => WorkshopFormatting.FormatCount(Subscriptions);
    public string FormattedFavorited => WorkshopFormatting.FormatCount(Favorited);
    public string FormattedUpdatedDate => WorkshopFormatting.FormatUnixDate(TimeUpdated);

    public string FormattedStarSummary => WorkshopFormatting.FormatRatingFallback(StarRating, TotalVotes);

    public string FormattedStatsLine =>
        $"订阅 {FormattedSubscriptions}  |  收藏 {FormattedFavorited}  |  {FormattedFileSize}";

    public string EffectiveDescription =>
        HasFullDescription && !string.IsNullOrWhiteSpace(FullDescriptionText)
            ? FullDescriptionText
            : (!string.IsNullOrWhiteSpace(ShortDescription) ? ShortDescription : "暂无模组详细介绍。");
}

public sealed class WorkshopItemDetails
{
    public ulong PublishedFileId { get; set; }
    public string PublishedFileIdString => PublishedFileId > 0 ? PublishedFileId.ToString() : "";
    public string Title { get; set; } = "";
    public string CreatorSteamId { get; set; } = "";
    public string PreviewUrl { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public long TimeCreated { get; set; }
    public long TimeUpdated { get; set; }
    public long Subscriptions { get; set; }
    public long LifetimeSubscriptions { get; set; }
    public long Favorited { get; set; }
    public long Views { get; set; }
    public string DescriptionBbcode { get; set; } = "";
    public string DescriptionText { get; set; } = "";
    public List<string> Tags { get; set; } = new();
}

public sealed class WorkshopBrowseResult
{
    public bool Ok { get; set; }
    public string? ErrorMessage { get; set; }
    public WorkshopQuerySource Source { get; set; } = WorkshopQuerySource.DirectHttpSsr;
    public string SourceLabel => WorkshopFormatting.GetSourceDisplayName(Source);
    public WorkshopSortMode Sort { get; set; } = WorkshopSortMode.Trend;
    public WorkshopCategoryFilter Category { get; set; } = WorkshopCategoryFilter.All;
    public string SearchQuery { get; set; } = "";
    public int Page { get; set; } = 1;
    public int TotalPages { get; set; } = 1;
    public int TotalCount { get; set; }
    public List<WorkshopItemEntry> Items { get; set; } = new();

    public bool HasNextPage => Page < TotalPages;

    public static WorkshopBrowseResult Failure(WorkshopQueryOptions options, string error)
    {
        return new WorkshopBrowseResult
        {
            Ok = false,
            ErrorMessage = error,
            Sort = options.Sort,
            Category = options.Category,
            SearchQuery = options.SearchQuery,
            Page = Math.Max(1, options.Page),
            TotalPages = 1,
            TotalCount = 0,
        };
    }
}
