using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BepInEx;
using FanChenModManager.InGame.Hooks;
using FanChenModManager.InGame.Models;
using FanChenModManager.Shared;
using UnityEngine;

namespace FanChenModManager.InGame.Services;

/// <summary>
/// Result payload for one-click subscribed Workshop batch update check &amp; optional FIFO auto-queueing (v1.4.0).
/// </summary>
public sealed class WorkshopBatchUpdateCheckResult
{
    public bool Ok { get; set; }
    public int CheckedCount { get; set; }
    public int UpdatableCount { get; set; }
    public int QueuedCount { get; set; }
    public List<ulong> UpdatableIds { get; set; } = new();
    public string SummaryMessage { get; set; } = "";
}

/// <summary>
/// In-Game Steam Workshop Browse, Search, Category/Heat/Star Sorting, BBCode Detail Service,
/// Native-First Fast-Path + Three-Domain Circuit Breaker + Disk SWR Cache, Share-Code Batch Preflight
/// &amp; Throttled Batch Subscribe Engine (v1.2.0).
/// </summary>
public sealed class SteamWorkshopService
{
    private const string SteamBrowseBaseUrl =
        "https://steamcommunity.com/workshop/browse/?appid=4209920&section=readytouseitems&l=schinese";

    private const string SteamPublishedFileDetailsUrl =
        "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    public const int UnifiedPageSize = 30;
    public const int NativeMinVotesForFallbackStarRating = 25;
    public const double BrowseCacheTtlSeconds = 180.0;
    public const double DiskSwrMaxAgeHours = 24.0;
    public const int MaxDiskBrowseCacheKeys = 40;
    public const float BatchSubscribeIntervalSeconds = 0.15f;
    public const int PreflightChunkSize = 50;

    private const float DownloadPollIntervalSeconds = 0.15f;
    private const float DownloadQueuePumpIntervalSeconds = 0.50f;
    private const float PriorityDownloadGraceSeconds = 4.0f;
    private const float PriorityDownloadStallTimeoutSeconds = 8.0f;
    private static readonly TimeSpan SsrCircuitCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WebApiCircuitCooldown = TimeSpan.FromMinutes(2);
    private const int SsrFailureThreshold = 2;
    private const int WebApiFailureThreshold = 3;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly Regex ValveSsrScriptRegex = new(
        @"<script\b[^>]*\bid\s*=\s*[""']valve-ssr-data[""'][^>]*>(.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BbcodeHeadingRegex = new(
        @"\[h([1-3])\](.*?)\[/h\1\]",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BbcodeUrlWithLabelRegex = new(
        @"\[url=([^\]]+)\](.*?)\[/url\]",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BbcodeStripBlockRegex = new(
        @"\[(previewyoutube|img)[^\]]*\].*?\[/\1\]",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BbcodeGenericTagRegex = new(
        @"\[/?(?:b|i|u|strike|spoiler|noparse|code|quote(?:=[^\]]*)?|list|olist|table|tr|th|td|url|hr|color(?:=[^\]]*)?|size(?:=[^\]]*)?)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MultiBlankLinesRegex = new(
        @"\n{3,}",
        RegexOptions.Compiled);

    private static readonly Regex NumericSteamIdRegex = new(
        @"^\d{15,20}$",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, string> BuiltinKnownWorkshopRules = new(StringComparer.Ordinal)
    {
        ["3817030666"] = "A1IndexTTSMod",
        ["3821078180"] = "BuWenFanChen",
        ["3837637669"] = "YanLing",
        ["3841847580"] = "FanChenSuite",
        ["3849124280"] = "WorldApartTrainer",
    };

    private static readonly string[] BuiltinNpcNames =
    {
        "苏倾盏", "柳秀娘", "纪澜之", "纪小蝶", "江楚弦", "章籽梦", "福嫂", "窦苞",
        "谢锦雪", "商挽", "青禾", "莲心", "邵韵秋", "陈沽酒", "柳婵", "叶知秋",
        "何栖棠", "卫琴芷", "顾听鹤", "念乔", "苏枣儿", "唐清漪", "沈夙", "薛如意",
        "李清月", "云嫣", "宓青苓", "苗烬", "赤遥", "灼无衍", "芊儿", "沈桐桐",
        "虞千铃", "沙栖云", "梁兑水", "麦穗", "云游修士",
    };

    private static readonly string[] StrongCodeTitleKeywords =
    {
        "bepinex", ".dll", "修改器", "插件",
    };

    private static readonly string[] FunctionalHeuristicKeywords =
    {
        "bepinex", ".dll", "修改器", "trainer", "插件", "功能", "ai", "语音", "tts",
        "记忆", "人格", "言灵", "qte", "自动", "优化", "qol", "助手", "攻略",
        "图谱", "生图", "编辑器", "系统", "减负", "神器", "倍率", "跳过",
    };

    private static readonly string[] AppearanceHeuristicKeywords =
    {
        "立绘", "外观", "泳装", "清凉", "霓裳", "服饰", "换装", "动态",
        "结缘", "合欢", "双修", "御剑", "化身", "18+", "r18",
    };

    private static readonly string[] ExternalToolOnlyKeywords =
    {
        "写卡工具", "写卡小工具", "存档编辑器", "外部工具",
    };

    public static SteamWorkshopService Instance { get; } = new();

    /// <summary>
    /// Fired strictly on the Unity main thread inside TickUpdate() when an active download transitions to Installed.
    /// Parameters: (ulong publishedFileId, string installFolder).
    /// </summary>
    public event Action<ulong, string>? ItemDownloadCompleted;

    /// <summary>
    /// Fired strictly on the Unity main thread when SubscribeItem / UnsubscribeItem native callback finishes.
    /// Parameters: (ulong publishedFileId, bool isNowSubscribed, string statusMessage).
    /// </summary>
    public event Action<ulong, bool, string>? SubscriptionChanged;

    /// <summary>
    /// Fired strictly on the Unity main thread when background GetPublishedFileDetails hydration finishes
    /// updating uncached items in the local "Subscribed" view.
    /// </summary>
    public event Action? SubscribedMetadataRefreshed;

    private enum PendingApiOpKind
    {
        Subscribe = 0,
        Unsubscribe = 1,
    }

    private sealed class PendingSubApiCall
    {
        public ulong ApiCallHandle { get; init; }
        public ulong PublishedFileId { get; init; }
        public PendingApiOpKind Kind { get; init; }
        public float StartedAtRealtime { get; init; }
    }

    private sealed class PendingNativeBrowseQuery
    {
        public int RequestId { get; init; }
        public WorkshopQueryOptions Options { get; init; } = new();
        public uint NativePage { get; init; } = 1u;
        public int SliceOffset { get; init; }
        public int DesiredCount { get; init; } = UnifiedPageSize;
        public List<NativeSteamUgcItemRecord>? AccumulatedRecords { get; set; }
        public uint TotalMatchingFromFirstPage { get; set; }
        public bool IsSecondBoundaryPage { get; set; }
        public bool DeliveredStaleSwr { get; init; }
        public ulong QueryHandle { get; set; } = SteamNativeApi.InvalidQueryHandle;
        public ulong ApiCallHandle { get; set; } = SteamNativeApi.InvalidApiCall;
        public Action<WorkshopBrowseResult>? OnCompleted { get; init; }
        public TaskCompletionSource<WorkshopBrowseResult>? Tcs { get; init; }
        public float StartedAtRealtime { get; set; }
    }

    private sealed class PendingNativeDetailsQuery
    {
        public ulong[] FileIds { get; init; } = Array.Empty<ulong>();
        public ulong QueryHandle { get; set; } = SteamNativeApi.InvalidQueryHandle;
        public ulong ApiCallHandle { get; set; } = SteamNativeApi.InvalidApiCall;
        public Action<Dictionary<ulong, WorkshopItemDetails>>? OnCompleted { get; init; }
        public float StartedAtRealtime { get; set; }
    }

    private sealed class CachedBrowsePage
    {
        public WorkshopBrowseResult Result { get; init; } = new();
        public DateTimeOffset CachedAtUtc { get; init; }
    }

    private sealed class DomainCircuitBreaker
    {
        private readonly object _lock = new();
        private readonly int _failureThreshold;
        private readonly TimeSpan _cooldown;
        private int _consecutiveFailures;
        private DateTimeOffset _openUntilUtc = DateTimeOffset.MinValue;

        public DomainCircuitBreaker(int failureThreshold, TimeSpan cooldown)
        {
            _failureThreshold = Math.Max(1, failureThreshold);
            _cooldown = cooldown;
        }

        public bool IsOpen(DateTimeOffset utcNow)
        {
            lock (_lock)
            {
                if (_openUntilUtc == DateTimeOffset.MinValue)
                {
                    return false;
                }
                if (utcNow >= _openUntilUtc)
                {
                    // Cooldown expired: allow half-open probe
                    _openUntilUtc = DateTimeOffset.MinValue;
                    _consecutiveFailures = 0;
                    return false;
                }
                return true;
            }
        }

        public void RecordSuccess()
        {
            lock (_lock)
            {
                _consecutiveFailures = 0;
                _openUntilUtc = DateTimeOffset.MinValue;
            }
        }

        public void RecordFailure(DateTimeOffset utcNow, bool tripImmediately = false)
        {
            lock (_lock)
            {
                _consecutiveFailures++;
                if (tripImmediately || _consecutiveFailures >= _failureThreshold)
                {
                    _openUntilUtc = utcNow.Add(_cooldown);
                }
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _consecutiveFailures = 0;
                _openUntilUtc = DateTimeOffset.MinValue;
            }
        }
    }

    private readonly Lazy<HttpClient> _lazyHttpClient;
    private HttpClient Http => _lazyHttpClient.Value;
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private readonly ConcurrentDictionary<string, CachedBrowsePage> _browseCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, WorkshopItemDetails> _detailsCache = new();

    // Independent domain circuit breakers (steamcommunity.com SSR NEVER trips api.steampowered.com or CDN!)
    private readonly DomainCircuitBreaker _ssrBreaker = new(SsrFailureThreshold, SsrCircuitCooldown);
    private readonly DomainCircuitBreaker _webApiBreaker = new(WebApiFailureThreshold, WebApiCircuitCooldown);

    // Background warmup, next-page prefetch, and disk SWR serialization lock
    private readonly SemaphoreSlim _prefetchConcurrency = new(2, 2);
    private readonly SemaphoreSlim _diskBrowseCacheLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _prefetchInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _subscribedRefreshAttemptedAt = new();
    private int _warmupStarted;
    private int _subscribedBgRefreshInFlight;

    // Main-thread state (mutated inside TickUpdate / main-thread UI calls)
    private readonly List<PendingSubApiCall> _pendingSubCalls = new();
    private readonly List<PendingNativeBrowseQuery> _pendingNativeBrowseQueries = new();
    private readonly List<PendingNativeDetailsQuery> _pendingNativeDetailsQueries = new();
    private readonly HashSet<ulong> _activeDownloads = new();
    private readonly HashSet<ulong> _pendingSubscribeIds = new();

    // Anti-preemption FIFO download scheduler & high-water progress cache
    private readonly List<ulong> _downloadQueue = new();
    private ulong _currentPriorityDownloadId;
    private bool _currentPriorityDownloadAccepted;
    private float _currentPriorityStartedAt = -100f;
    private float _currentPriorityLastSeenActiveAt = -100f;
    private float _lastDownloadQueuePumpTime = -100f;
    private readonly Dictionary<ulong, (ulong Downloaded, ulong Total)> _lastKnownDownloadProgress = new();

    // Throttled batch subscribe queue (150ms spacing inside TickUpdate) & in-session unsubscribe tracking
    private readonly Queue<ulong> _batchSubscribeQueue = new();
    private readonly HashSet<ulong> _batchSubscribeQueuedSet = new();
    private readonly ConcurrentDictionary<ulong, byte> _unsubscribedInSession = new();
    private float _lastBatchSubscribeAt = -10f;

    private Dictionary<string, string>? _loadedRulesKnownMods;
    private List<string>? _loadedRulesNpcNames;
    private bool _rulesProbed;

    private int _browseRequestSeq;
    private int _activeBrowseRequestId;
    private float _lastDownloadPollTime;
    private List<ulong> _cachedUpdatableIds = new();
    private bool _cachedUpdatableIdsValid;
    private float _cachedUpdatableIdsAt = -100f;
    private const float UpdatableIdsCacheTtlSeconds = 5.0f;

    private static readonly object MetaCacheMemoLock = new();
    private static Dictionary<string, WorkshopCachedMetaEntry>? _metaCacheMemo;
    private static string _metaCacheMemoFingerprint = "";
    private static long _metaCacheMemoCheckedUtcTicks;
    private static readonly long MetaCacheMemoRecheckIntervalTicks = TimeSpan.FromSeconds(1.5).Ticks;

    /// <summary>
    /// Optional clock override for deterministic unit testing of circuit breakers and TTL expiration.
    /// </summary>
    public Func<DateTimeOffset>? UtcNowProvider { get; set; }

    /// <summary>
    /// Optional explicit browse SWR disk cache file path for isolated unit testing.
    /// </summary>
    public string? BrowseDiskCachePathOverride { get; set; }

    private DateTimeOffset UtcNow => UtcNowProvider != null ? UtcNowProvider() : DateTimeOffset.UtcNow;

    private SteamWorkshopService()
    {
        _lazyHttpClient = new Lazy<HttpClient>(() =>
        {
            var handler = new HttpClientHandler
            {
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(10),
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "Accept-Language",
                "zh-CN,zh;q=0.9,en;q=0.7");
            return client;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public bool IsSteamNativeReady => SteamNativeApi.IsSteamAvailable();

    public bool IsSsrCircuitOpen => _ssrBreaker.IsOpen(UtcNow);

    public bool IsWebApiCircuitOpen => _webApiBreaker.IsOpen(UtcNow);

    public int PendingBatchSubscribeCount => _batchSubscribeQueue.Count;

    public IReadOnlyCollection<ulong> ActiveDownloadFileIds => _activeDownloads;

    public IReadOnlyList<ulong> QueuedDownloadFileIds => _downloadQueue;

    public ulong CurrentPriorityDownloadId => _currentPriorityDownloadId;

    private bool IsTrackedInLocalDownloadQueues(ulong publishedFileId)
    {
        if (publishedFileId == 0UL)
        {
            return false;
        }
        return _activeDownloads.Contains(publishedFileId) ||
               _downloadQueue.Contains(publishedFileId) ||
               _currentPriorityDownloadId == publishedFileId ||
               _pendingSubscribeIds.Contains(publishedFileId) ||
               _batchSubscribeQueuedSet.Contains(publishedFileId);
    }

    public bool IsQueuedOrDownloading(ulong publishedFileId)
    {
        if (IsTrackedInLocalDownloadQueues(publishedFileId))
        {
            return true;
        }
        if (publishedFileId == 0UL)
        {
            return false;
        }
        WorkshopLiveItemStatus st = GetLiveItemStatus(publishedFileId);
        return st.IsDownloading || st.State == WorkshopLiveStateKind.Pending;
    }

    public void InvalidateUpdatableIdsCache()
    {
        _cachedUpdatableIdsValid = false;
    }

    /// <summary>
    /// Returns all Workshop items currently downloading, FIFO download-queued, download-pending,
    /// or queued in batch-subscribe. Actively downloading items appear first, followed by queued items in FIFO order.
    /// Zero allocations / network cost when idle.
    /// </summary>
    public List<WorkshopActiveDownloadEntry> GetActiveDownloads()
    {
        var result = new List<WorkshopActiveDownloadEntry>();
        var candidateIds = new HashSet<ulong>();

        if (_currentPriorityDownloadId != 0UL) candidateIds.Add(_currentPriorityDownloadId);
        foreach (ulong id in _activeDownloads) candidateIds.Add(id);
        foreach (ulong id in _downloadQueue) candidateIds.Add(id);
        foreach (ulong id in _pendingSubscribeIds) candidateIds.Add(id);
        foreach (ulong id in _batchSubscribeQueuedSet) candidateIds.Add(id);

        if (SteamNativeApi.IsSteamAvailable() &&
            SteamNativeApi.TryGetSubscribedItems(out ulong[] subscribedIds, includeLocallyDisabled: false))
        {
            try
            {
                foreach (ulong sid in subscribedIds)
                {
                    if (sid == 0UL || candidateIds.Contains(sid))
                    {
                        continue;
                    }
                    if (SteamNativeApi.TryGetItemState(sid, out uint rawState))
                    {
                        const uint kDownloading = 16;
                        const uint kDownloadPending = 32;
                        if ((rawState & (kDownloading | kDownloadPending)) != 0)
                        {
                            candidateIds.Add(sid);
                        }
                    }
                }
            }
            catch
            {
                // Best-effort native query
            }
        }

        foreach (ulong fileId in candidateIds)
        {
            if (fileId == 0UL)
            {
                continue;
            }
            WorkshopLiveItemStatus st = GetLiveItemStatus(fileId);
            bool inDownloadQueue = _downloadQueue.Contains(fileId);
            bool inSubQueue = _batchSubscribeQueuedSet.Contains(fileId) || _pendingSubscribeIds.Contains(fileId);
            bool isActivelyDownloading = st.State == WorkshopLiveStateKind.Downloading && !inDownloadQueue;
            bool isQueued = !isActivelyDownloading &&
                            (inDownloadQueue || st.State == WorkshopLiveStateKind.Pending || inSubQueue);

            if (!isActivelyDownloading && !isQueued)
            {
                continue;
            }

            int pct = 0;
            if (st.TotalBytes > 0UL)
            {
                pct = (int)Math.Clamp(Math.Round((st.DownloadedBytes * 100.0) / st.TotalBytes), 0.0, 100.0);
            }

            result.Add(new WorkshopActiveDownloadEntry
            {
                PublishedFileId = fileId,
                Title = ResolveKnownWorkshopTitle(fileId),
                IsDownloading = isActivelyDownloading,
                IsQueued = isQueued,
                DownloadedBytes = (long)Math.Min(st.DownloadedBytes, (ulong)long.MaxValue),
                TotalBytes = (long)Math.Min(st.TotalBytes, (ulong)long.MaxValue),
                ProgressPercent = pct,
            });
        }

        result.Sort((a, b) =>
        {
            int dlCmp = b.IsDownloading.CompareTo(a.IsDownloading);
            if (dlCmp != 0) return dlCmp;

            if (a.IsDownloading && b.IsDownloading)
            {
                int pctCmp = b.ProgressPercent.CompareTo(a.ProgressPercent);
                if (pctCmp != 0) return pctCmp;
                return a.PublishedFileId.CompareTo(b.PublishedFileId);
            }

            // Preserve exact FIFO order for items waiting in _downloadQueue
            int qa = _downloadQueue.IndexOf(a.PublishedFileId);
            int qb = _downloadQueue.IndexOf(b.PublishedFileId);
            int qaOrder = qa >= 0 ? qa : int.MaxValue;
            int qbOrder = qb >= 0 ? qb : int.MaxValue;
            int qCmp = qaOrder.CompareTo(qbOrder);
            if (qCmp != 0) return qCmp;

            return a.PublishedFileId.CompareTo(b.PublishedFileId);
        });

        return result;
    }

    private string ResolveKnownWorkshopTitle(ulong fileId)
    {
        if (_detailsCache.TryGetValue(fileId, out WorkshopItemDetails? det) && !string.IsNullOrWhiteSpace(det.Title))
        {
            return WorkshopFormatting.SanitizeExternalUgcText(det.Title);
        }

        foreach (CachedBrowsePage page in _browseCache.Values)
        {
            WorkshopItemEntry? hit = page.Result?.Items.FirstOrDefault(x => x.PublishedFileId == fileId);
            if (hit != null && !string.IsNullOrWhiteSpace(hit.Title))
            {
                return WorkshopFormatting.SanitizeExternalUgcText(hit.Title);
            }
        }

        try
        {
            CatalogModEntry? local = InGameStateStore.Instance.FindLocalModByIdOrWorkshopId(fileId.ToString(CultureInfo.InvariantCulture));
            if (local != null && !string.IsNullOrWhiteSpace(local.Name))
            {
                return WorkshopFormatting.SanitizeExternalUgcText(local.Name);
            }
        }
        catch
        {
            // Ignore store lookup race
        }

        return $"#{fileId}";
    }

    public void RecordSsrOutcome(bool succeeded, bool isTimeout = false)
    {
        if (succeeded)
        {
            _ssrBreaker.RecordSuccess();
        }
        else
        {
            _ssrBreaker.RecordFailure(UtcNow, tripImmediately: isTimeout);
        }
    }

    public void RecordWebApiOutcome(bool succeeded)
    {
        if (succeeded)
        {
            _webApiBreaker.RecordSuccess();
        }
        else
        {
            _webApiBreaker.RecordFailure(UtcNow, tripImmediately: false);
        }
    }

    public void ResetCircuitBreakers()
    {
        _ssrBreaker.Reset();
        _webApiBreaker.Reset();
    }

    public void ClearCaches()
    {
        _browseCache.Clear();
        _detailsCache.Clear();
        Interlocked.Exchange(ref _warmupStarted, 0);
    }

    // ==================================================================
    // 1. 0ms Warmup Prefetch, Disk SWR, & Native-First Fast Browse API
    // ==================================================================

    /// <summary>
    /// Idempotently fires background prefetch (throttled via SemaphoreSlim(2)) for Page 1 of
    /// (All, Trend, ""), (Functional, Trend, ""), and (Appearance, Trend, "") so opening the
    /// Workshop tab or switching category pills hits _browseCache in 0ms.
    /// </summary>
    public void WarmupPrefetch()
    {
        if (Interlocked.CompareExchange(ref _warmupStarted, 1, 0) != 0)
        {
            return;
        }

        WorkshopCategoryFilter[] targets =
        {
            WorkshopCategoryFilter.All,
            WorkshopCategoryFilter.Functional,
            WorkshopCategoryFilter.Appearance,
        };

        foreach (WorkshopCategoryFilter cat in targets)
        {
            TriggerSilentPagePrefetch(cat, WorkshopSortMode.Trend, page: 1, trendDays: 7);
        }
    }

    /// <summary>
    /// Launches an asynchronous Workshop browse/search query:
    ///   - Subscribed: &lt;5ms synchronous local view + non-blocking metadata hydration
    ///   - RAM hit: 0ms immediate delivery + Top-12 thumb prefetch
    ///   - RAM miss: off-thread Disk SWR immediate delivery (if present) + Native ISteamUGC fast-path
    ///     (with 3-tier author / anti-degradation star protection + background SSR enrichment) or HTTP SSR fallback.
    /// Every delayed callback validates request ticket against _activeBrowseRequestId to prevent stale cross-page clobbering.
    /// </summary>
    public int RequestBrowse(WorkshopQueryOptions? options, Action<WorkshopBrowseResult> onCompleted)
    {
        WorkshopQueryOptions norm = (options ?? new WorkshopQueryOptions()).CloneNormalized();
        int requestId = Interlocked.Increment(ref _browseRequestSeq);
        Volatile.Write(ref _activeBrowseRequestId, requestId);

        // Fast-path A (<5ms synchronous): Local "Subscribed" filter NEVER blocks on HTTP!
        if (norm.Category == WorkshopCategoryFilter.Subscribed)
        {
            WorkshopBrowseResult fastSub = BuildSubscribedBrowseResultFast(norm, out List<ulong> missingIds);
            TriggerTopThumbPrefetch(fastSub.Items);
            if (missingIds.Count > 0 || norm.ForceRefresh)
            {
                TriggerBackgroundSubscribedMetadataRefresh(missingIds, norm.ForceRefresh);
            }
            EnqueueMainThread(() =>
            {
                if (!IsCurrentBrowseTicket(requestId)) return;
                onCompleted(fastSub);
            });
            return requestId;
        }

        // Fast-path B (0ms memory hit): Immediate _browseCache check before spawning any Task.Run!
        if (!norm.ForceRefresh && TryGetFreshCachedPage(norm, out WorkshopBrowseResult? instantCached) && instantCached != null)
        {
            TriggerTopThumbPrefetch(instantCached.Items);
            if (string.IsNullOrWhiteSpace(norm.SearchQuery) && instantCached.HasNextPage)
            {
                TriggerSilentPagePrefetch(norm.Category, norm.Sort, instantCached.Page + 1, norm.TrendDays);
            }
            EnqueueMainThread(() =>
            {
                if (!IsCurrentBrowseTicket(requestId)) return;
                EnrichItemsWithLocalState(instantCached.Items);
                onCompleted(instantCached);
            });
            return requestId;
        }

        // Fast-path C (Disk SWR + Native-First Fast-Path / HTTP SSR revalidation)
        bool nativeAvailable = SteamNativeApi.IsSteamAvailable();
        Task.Run(async () =>
        {
            bool deliveredStaleDisk = false;

            // 1. Check persistent Disk SWR cache off-thread (never blocks main thread!)
            if (!norm.ForceRefresh)
            {
                WorkshopBrowseResult? diskCached = await TryLoadBrowseDiskCacheAsync(norm).ConfigureAwait(false);
                if (diskCached is { Ok: true } && diskCached.Items.Count > 0 && IsCurrentBrowseTicket(requestId))
                {
                    deliveredStaleDisk = true;
                    MergeCachedMetadataOntoItems(diskCached.Items);
                    TriggerTopThumbPrefetch(diskCached.Items);
                    EnqueueMainThread(() =>
                    {
                        if (!IsCurrentBrowseTicket(requestId)) return;
                        EnrichItemsWithLocalState(diskCached.Items);
                        onCompleted(diskCached);
                    });
                }
            }

            if (!IsCurrentBrowseTicket(requestId))
            {
                return;
            }

            // 2. If Steam Native ISteamUGC is available, prioritize it for sub-second speed (zero 6s SSR wait!)
            if (nativeAvailable)
            {
                EnqueueMainThread(() =>
                {
                    if (!IsCurrentBrowseTicket(requestId)) return;
                    StartNativeBrowseOnMainThread(requestId, norm, onCompleted, tcs: null, deliveredStaleSwr: deliveredStaleDisk);
                });
                return;
            }

            // 3. Offline / Non-Steam host: use Desktop proxy (1.5s) -> Direct SSR (skipped if SSR circuit open)
            WorkshopBrowseResult? httpResult = await FetchBrowseOverHttpAsync(norm, allowNextPagePrefetch: true).ConfigureAwait(false);
            if (!IsCurrentBrowseTicket(requestId))
            {
                return;
            }

            if (httpResult != null)
            {
                TriggerTopThumbPrefetch(httpResult.Items);
                EnqueueMainThread(() =>
                {
                    if (!IsCurrentBrowseTicket(requestId)) return;
                    EnrichItemsWithLocalState(httpResult.Items);
                    onCompleted(httpResult);
                });
                return;
            }

            // If we already rendered stale disk SWR, keep it visible instead of replacing with an error screen
            if (deliveredStaleDisk)
            {
                return;
            }

            EnqueueMainThread(() =>
            {
                if (!IsCurrentBrowseTicket(requestId)) return;
                string errMsg = IsSsrCircuitOpen
                    ? "Steam 社区页面暂时不可达（冷却保护中），请确认 Steam 客户端在线后重试"
                    : "无法连接 Steam 创意工坊，且当前未处于有效 Steam 游戏会话中";
                onCompleted(WorkshopBrowseResult.Failure(norm, errMsg));
            });
        });

        return requestId;
    }

    /// <summary>
    /// Task-based async browse API (returns in 0ms on cache hit and &lt;5ms on Subscribed view).
    /// </summary>
    public async Task<WorkshopBrowseResult> BrowseAsync(WorkshopQueryOptions? options, CancellationToken ct = default)
    {
        WorkshopQueryOptions norm = (options ?? new WorkshopQueryOptions()).CloneNormalized();

        if (norm.Category == WorkshopCategoryFilter.Subscribed)
        {
            WorkshopBrowseResult fastSub = BuildSubscribedBrowseResultFast(norm, out List<ulong> missingIds);
            TriggerTopThumbPrefetch(fastSub.Items);
            if (missingIds.Count > 0 || norm.ForceRefresh)
            {
                TriggerBackgroundSubscribedMetadataRefresh(missingIds, norm.ForceRefresh);
            }
            return fastSub;
        }

        if (!norm.ForceRefresh && TryGetFreshCachedPage(norm, out WorkshopBrowseResult? cachedHit) && cachedHit != null)
        {
            TriggerTopThumbPrefetch(cachedHit.Items);
            if (string.IsNullOrWhiteSpace(norm.SearchQuery) && cachedHit.HasNextPage)
            {
                TriggerSilentPagePrefetch(norm.Category, norm.Sort, cachedHit.Page + 1, norm.TrendDays);
            }
            return cachedHit;
        }

        if (SteamNativeApi.IsSteamAvailable())
        {
            var tcs = new TaskCompletionSource<WorkshopBrowseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reqId = Interlocked.Increment(ref _browseRequestSeq);
            Volatile.Write(ref _activeBrowseRequestId, reqId);
            EnqueueMainThread(() =>
            {
                StartNativeBrowseOnMainThread(reqId, norm, onCompleted: null, tcs: tcs, deliveredStaleSwr: false);
            });
            using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task.ConfigureAwait(false);
        }

        WorkshopBrowseResult? httpResult = await FetchBrowseOverHttpAsync(norm, allowNextPagePrefetch: true, ct).ConfigureAwait(false);
        if (httpResult != null)
        {
            TriggerTopThumbPrefetch(httpResult.Items);
            return httpResult;
        }

        if (!norm.ForceRefresh)
        {
            WorkshopBrowseResult? diskStale = await TryLoadBrowseDiskCacheAsync(norm).ConfigureAwait(false);
            if (diskStale is { Ok: true })
            {
                return diskStale;
            }
        }

        return WorkshopBrowseResult.Failure(norm, "暂时无法连接 Steam 创意工坊，请检查网络或 Steam 状态");
    }

    public bool IsCurrentBrowseTicket(int requestId)
    {
        return requestId > 0 && requestId == Volatile.Read(ref _activeBrowseRequestId);
    }

    /// <summary>
    /// Lazily fetches full BBCode-cleaned description &amp; fresh statistics for a Workshop item,
    /// invoking <paramref name="onCompleted"/> strictly on the Unity main thread inside TickUpdate().
    /// </summary>
    public void RequestItemDetails(
        ulong publishedFileId,
        Action<WorkshopItemDetails?> onCompleted,
        WorkshopItemEntry? targetEntry = null,
        bool forceRefresh = false)
    {
        if (publishedFileId == 0UL)
        {
            onCompleted(null);
            return;
        }

        if (!forceRefresh && _detailsCache.TryGetValue(publishedFileId, out WorkshopItemDetails? cached))
        {
            ApplyDetailsToEntry(targetEntry, cached);
            onCompleted(cached);
            return;
        }

        Task.Run(async () =>
        {
            Dictionary<ulong, WorkshopItemDetails>? fetched =
                await TryFetchDetailsViaHttpAsync(new[] { publishedFileId }).ConfigureAwait(false);

            if (fetched != null && fetched.TryGetValue(publishedFileId, out WorkshopItemDetails? detail))
            {
                _detailsCache[publishedFileId] = detail;
                PersistDetailsToMetaCacheStore(fetched.Values);
                EnqueueMainThread(() =>
                {
                    ApplyDetailsToEntry(targetEntry, detail);
                    onCompleted(detail);
                });
                return;
            }

            // Fallback to native ISteamUGC details request on main thread (with SetReturnLongDescription(true))
            EnqueueMainThread(() =>
            {
                StartNativeDetailsFallbackOnMainThread(
                    new[] { publishedFileId },
                    map =>
                    {
                        if (map.Count > 0)
                        {
                            PersistDetailsToMetaCacheStore(map.Values);
                        }
                        map.TryGetValue(publishedFileId, out WorkshopItemDetails? natDetail);
                        if (natDetail != null)
                        {
                            _detailsCache[publishedFileId] = natDetail;
                            ApplyDetailsToEntry(targetEntry, natDetail);
                        }
                        onCompleted(natDetail);
                    });
            });
        });
    }

    // ==================================================================
    // 2. Item 3 Share-Code Batch Preflight & Throttled Batch Subscribe APIs
    // ==================================================================

    /// <summary>
    /// Batch preflights Workshop IDs in chunks of 50 via POST ISteamRemoteStorage/GetPublishedFileDetails/v1/
    /// (independent of steamcommunity.com SSR circuit breaker). Returns structured availability, result code,
    /// sanitized title, preview URL, and time_updated for every queried ID. Never throws on network errors.
    /// </summary>
    public async Task<Dictionary<ulong, WorkshopPreflightRemoteInfo>> FetchRemotePreflightBatchAsync(
        IReadOnlyList<ulong>? workshopIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<ulong, WorkshopPreflightRemoteInfo>();
        if (workshopIds == null || workshopIds.Count == 0)
        {
            return result;
        }

        var uniqueIds = new List<ulong>();
        var seen = new HashSet<ulong>();
        foreach (ulong id in workshopIds)
        {
            if (id > 0UL && seen.Add(id))
            {
                uniqueIds.Add(id);
            }
        }

        if (uniqueIds.Count == 0 || IsWebApiCircuitOpen)
        {
            return result;
        }

        var chunks = new List<ulong[]>();
        for (int offset = 0; offset < uniqueIds.Count; offset += PreflightChunkSize)
        {
            int count = Math.Min(PreflightChunkSize, uniqueIds.Count - offset);
            var chunk = new ulong[count];
            for (int j = 0; j < count; j++)
            {
                chunk[j] = uniqueIds[offset + j];
            }
            chunks.Add(chunk);
        }

        using var chunkThrottle = new SemaphoreSlim(3, 3);
        var chunkTasks = new List<Task<Dictionary<ulong, WorkshopPreflightRemoteInfo>?>>(chunks.Count);

        foreach (ulong[] chunk in chunks)
        {
            chunkTasks.Add(Task.Run(async () =>
            {
                await chunkThrottle.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await FetchSinglePreflightChunkAsync(chunk, ct).ConfigureAwait(false);
                }
                catch
                {
                    return null;
                }
                finally
                {
                    chunkThrottle.Release();
                }
            }, ct));
        }

        Dictionary<ulong, WorkshopPreflightRemoteInfo>?[] chunkResults;
        try
        {
            chunkResults = await Task.WhenAll(chunkTasks).ConfigureAwait(false);
        }
        catch
        {
            return result;
        }

        var cacheUpserts = new List<WorkshopCachedMetaEntry>();
        foreach (Dictionary<ulong, WorkshopPreflightRemoteInfo>? map in chunkResults)
        {
            if (map == null) continue;
            foreach (var kv in map)
            {
                result[kv.Key] = kv.Value;
                if (kv.Value.Available && !string.IsNullOrWhiteSpace(kv.Value.Title))
                {
                    cacheUpserts.Add(new WorkshopCachedMetaEntry
                    {
                        PublishedFileId = kv.Key.ToString(CultureInfo.InvariantCulture),
                        Title = kv.Value.Title,
                        PreviewUrl = kv.Value.PreviewUrl,
                        TimeUpdated = kv.Value.TimeUpdated,
                        StarRating = -1,
                    });
                }
            }
        }

        if (cacheUpserts.Count > 0)
        {
            try
            {
                var (gameDir, managerDataDir) = GetMetaCacheDirsSafe();
                if (!string.IsNullOrWhiteSpace(gameDir) || !string.IsNullOrWhiteSpace(managerDataDir))
                {
                    WorkshopMetaCacheStore.UpsertBatch(gameDir, managerDataDir, cacheUpserts);
                    InvalidateMetaCacheMemo();
                }
            }
            catch
            {
                // Non-fatal cache sync
            }
        }

        return result;
    }

    private async Task<Dictionary<ulong, WorkshopPreflightRemoteInfo>?> FetchSinglePreflightChunkAsync(
        ulong[] chunkIds,
        CancellationToken outerCt)
    {
        try
        {
            var formPairs = new List<KeyValuePair<string, string>>(chunkIds.Length + 1)
            {
                new("itemcount", chunkIds.Length.ToString(CultureInfo.InvariantCulture)),
            };
            for (int i = 0; i < chunkIds.Length; i++)
            {
                formPairs.Add(new($"publishedfileids[{i}]", chunkIds[i].ToString(CultureInfo.InvariantCulture)));
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(6000);

            using var content = new FormUrlEncodedContent(formPairs);
            using HttpResponseMessage resp = await Http
                .PostAsync(SteamPublishedFileDetailsUrl, content, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                RecordWebApiOutcome(false);
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            Dictionary<ulong, WorkshopPreflightRemoteInfo>? parsed = ParsePreflightDetailsResponseJson(json);
            RecordWebApiOutcome(parsed != null);
            return parsed;
        }
        catch
        {
            if (!outerCt.IsCancellationRequested)
            {
                RecordWebApiOutcome(false);
            }
            return null;
        }
    }

    public static Dictionary<ulong, WorkshopPreflightRemoteInfo>? ParsePreflightDetailsResponseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject root ||
                root["response"]?["publishedfiledetails"] is not JsonArray arr)
            {
                return null;
            }

            var map = new Dictionary<ulong, WorkshopPreflightRemoteInfo>(arr.Count);
            foreach (JsonNode? node in arr)
            {
                if (node is not JsonObject obj) continue;
                string idStr = ReadJsonString(obj["publishedfileid"]) ?? "";
                if (!ulong.TryParse(idStr, out ulong fid) || fid == 0UL) continue;

                int resCode = (int)ReadJsonInt64(obj["result"], 0L);
                long banned = ReadJsonInt64(obj["banned"], 0L);
                long visibility = ReadJsonInt64(obj["visibility"], 0L);
                string title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(ReadJsonString(obj["title"]) ?? "");
                long updated = ReadJsonInt64(obj["time_updated"], 0L);
                string preview = ReadJsonString(obj["preview_url"]) ?? "";

                // Steam result==1, not banned, not private (visibility==2), and has title -> available
                bool available = resCode == 1 && banned == 0 && visibility != 2 && !string.IsNullOrWhiteSpace(title);

                map[fid] = new WorkshopPreflightRemoteInfo
                {
                    PublishedFileId = fid,
                    Available = available,
                    ResultCode = resCode,
                    Title = title,
                    TimeUpdated = updated,
                    PreviewUrl = preview,
                };
            }

            return map;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Enqueues multiple Workshop IDs for rate-limited batch subscription (1 item every 150ms inside TickUpdate)
    /// to prevent Steam IPC flood drops. Automatically deduplicates and skips invalid / already-subscribed IDs.
    /// Returns the number of newly enqueued items.
    /// </summary>
    public int EnqueueBatchSubscribe(IReadOnlyList<ulong>? workshopIds)
    {
        if (workshopIds == null || workshopIds.Count == 0)
        {
            return 0;
        }

        int added = 0;
        foreach (ulong fileId in workshopIds)
        {
            if (fileId == 0UL || _batchSubscribeQueuedSet.Contains(fileId))
            {
                continue;
            }

            WorkshopLiveItemStatus live = GetLiveItemStatus(fileId);
            if (!IsUnsubscribedInSession(fileId) && (live.IsSubscribed || live.IsDownloading))
            {
                continue;
            }

            _batchSubscribeQueuedSet.Add(fileId);
            _batchSubscribeQueue.Enqueue(fileId);
            added++;
        }

        return added;
    }

    public bool IsUnsubscribedInSession(ulong fileId) =>
        fileId != 0UL && _unsubscribedInSession.ContainsKey(fileId);

    public bool IsItemEffectivelySubscribed(ulong fileId)
    {
        if (fileId == 0UL || _unsubscribedInSession.ContainsKey(fileId))
        {
            return false;
        }

        if (SteamNativeApi.IsSteamAvailable())
        {
            return GetLiveItemStatus(fileId).IsSubscribed;
        }

        return true;
    }

    // ==================================================================
    // 3. 1-Click Subscribe / Anti-Preemption FIFO Download Scheduler / Unsubscribe / Overlay
    // ==================================================================

    /// <summary>
    /// Returns true if any Workshop item other than <paramref name="excludeFileId"/> is currently
    /// actively downloading (or holds the priority download slot within its 4s startup grace window).
    /// Prevents ISteamUGC::DownloadItem(highPriority: true) from preempting and resetting an active download.
    /// </summary>
    public bool HasAnotherActiveDownload(ulong excludeFileId)
    {
        float now = GetSafeUnscaledTime();

        if (_currentPriorityDownloadId != 0UL && _currentPriorityDownloadId != excludeFileId)
        {
            bool curStateKnown = SteamNativeApi.TryGetItemState(_currentPriorityDownloadId, out uint curFlags);
            if (curStateKnown)
            {
                bool curDownloading = (curFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0;
                bool curInstalled = (curFlags & (uint)SteamItemStateFlags.k_EItemStateInstalled) != 0;
                bool curNeedsUpdate = (curFlags & (uint)SteamItemStateFlags.k_EItemStateNeedsUpdate) != 0;
                if (curDownloading)
                {
                    return true;
                }
                if ((now - _currentPriorityStartedAt) < PriorityDownloadGraceSeconds &&
                    (!curInstalled || curNeedsUpdate))
                {
                    return true;
                }
            }
            else if ((now - _currentPriorityStartedAt) < PriorityDownloadGraceSeconds)
            {
                return true;
            }
        }

        foreach (ulong otherId in _activeDownloads)
        {
            if (otherId == 0UL || otherId == excludeFileId)
            {
                continue;
            }
            if (SteamNativeApi.TryGetItemState(otherId, out uint otherFlags) &&
                (otherFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0)
            {
                return true;
            }
        }

        if (SteamNativeApi.IsSteamAvailable() &&
            SteamNativeApi.TryGetSubscribedItems(out ulong[] subscribedIds, includeLocallyDisabled: false))
        {
            try
            {
                foreach (ulong sid in subscribedIds)
                {
                    if (sid == 0UL || sid == excludeFileId)
                    {
                        continue;
                    }
                    if (SteamNativeApi.TryGetItemState(sid, out uint sidFlags) &&
                        (sidFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Best-effort Steam subscribed scan
            }
        }

        return false;
    }

    /// <summary>
    /// Coordinates Steam Workshop downloads through an anti-preemption FIFO queue:
    /// - Never re-invokes TryDownloadItem on an already-downloading item (avoids progress reset)
    /// - Enqueues behind any other active download without calling DownloadItem(highPriority: true)
    /// - Calls DownloadItem(highPriority: true) ONLY when no other item is actively downloading
    /// </summary>
    public bool RequestManagedDownload(ulong fileId, out bool queuedBehindOther)
    {
        queuedBehindOther = false;
        if (fileId == 0UL)
        {
            return false;
        }

        float now = GetSafeUnscaledTime();

        bool selfDownloading = SteamNativeApi.TryGetItemState(fileId, out uint selfFlags) &&
                               (selfFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0;
        bool selfOwnsPriorityGrace = _currentPriorityDownloadId == fileId &&
                                     _currentPriorityDownloadAccepted &&
                                     (now - _currentPriorityStartedAt) < PriorityDownloadGraceSeconds;

        if (selfDownloading || selfOwnsPriorityGrace)
        {
            _downloadQueue.Remove(fileId);
            _activeDownloads.Add(fileId);
            if (_currentPriorityDownloadId == 0UL || _currentPriorityDownloadId == fileId)
            {
                _currentPriorityDownloadId = fileId;
                _currentPriorityLastSeenActiveAt = now;
            }
            return true;
        }

        if (HasAnotherActiveDownload(fileId))
        {
            if (!_downloadQueue.Contains(fileId))
            {
                _downloadQueue.Add(fileId);
            }
            _activeDownloads.Add(fileId);
            InvalidateUpdatableIdsCache();
            queuedBehindOther = true;
            return true;
        }

        _downloadQueue.Remove(fileId);
        _currentPriorityDownloadId = fileId;
        _currentPriorityStartedAt = now;
        _currentPriorityLastSeenActiveAt = now;
        _activeDownloads.Add(fileId);
        InvalidateUpdatableIdsCache();

        bool accepted = SteamNativeApi.TryDownloadItem(fileId, highPriority: true);
        _currentPriorityDownloadAccepted = accepted;

        if (!accepted && !_pendingSubscribeIds.Contains(fileId))
        {
            // Item is already up-to-date or Steam rejected download outside a fresh subscribe callback
            _currentPriorityDownloadId = 0UL;
            _activeDownloads.Remove(fileId);
            return false;
        }

        return true;
    }

    private void PumpDownloadQueue(float now)
    {
        // 1. Check whether current priority download finished, unsubscribed, or stalled > 8s
        if (_currentPriorityDownloadId != 0UL)
        {
            ulong curId = _currentPriorityDownloadId;
            bool clearCurrent = false;

            if (_unsubscribedInSession.ContainsKey(curId))
            {
                clearCurrent = true;
            }
            else if (SteamNativeApi.TryGetItemState(curId, out uint curFlags))
            {
                bool isDl = (curFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0;
                bool isPend = (curFlags & (uint)SteamItemStateFlags.k_EItemStateDownloadPending) != 0;
                bool isSub = (curFlags & (uint)SteamItemStateFlags.k_EItemStateSubscribed) != 0 ||
                             _pendingSubscribeIds.Contains(curId);
                bool isInst = (curFlags & (uint)SteamItemStateFlags.k_EItemStateInstalled) != 0;
                bool needsUpd = (curFlags & (uint)SteamItemStateFlags.k_EItemStateNeedsUpdate) != 0;

                if (isDl || isPend)
                {
                    _currentPriorityLastSeenActiveAt = now;
                }
                else if (!isSub || (isInst && !needsUpd))
                {
                    clearCurrent = true;
                }
                else if ((now - _currentPriorityLastSeenActiveAt) >= PriorityDownloadStallTimeoutSeconds &&
                         (now - _currentPriorityStartedAt) >= PriorityDownloadStallTimeoutSeconds)
                {
                    clearCurrent = true;
                }
            }
            else if ((now - _currentPriorityLastSeenActiveAt) >= PriorityDownloadStallTimeoutSeconds)
            {
                clearCurrent = true;
            }

            if (clearCurrent)
            {
                _currentPriorityDownloadId = 0UL;
                _currentPriorityDownloadAccepted = false;
            }
        }

        // 2. When priority slot is free and no other item is actively downloading, promote FIFO head
        if (_currentPriorityDownloadId != 0UL || _downloadQueue.Count == 0 || HasAnotherActiveDownload(0UL))
        {
            return;
        }

        while (_downloadQueue.Count > 0)
        {
            ulong nextId = _downloadQueue[0];
            _downloadQueue.RemoveAt(0);

            if (nextId == 0UL || _unsubscribedInSession.ContainsKey(nextId))
            {
                _activeDownloads.Remove(nextId);
                _lastKnownDownloadProgress.Remove(nextId);
                continue;
            }

            if (SteamNativeApi.TryGetItemState(nextId, out uint nextFlags))
            {
                bool isDl = (nextFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0;
                bool isPend = (nextFlags & (uint)SteamItemStateFlags.k_EItemStateDownloadPending) != 0;
                bool isInst = (nextFlags & (uint)SteamItemStateFlags.k_EItemStateInstalled) != 0;
                bool needsUpd = (nextFlags & (uint)SteamItemStateFlags.k_EItemStateNeedsUpdate) != 0;

                if (isInst && !needsUpd && !isDl && !isPend && !_pendingSubscribeIds.Contains(nextId))
                {
                    _lastKnownDownloadProgress.Remove(nextId);
                    continue;
                }
            }

            _currentPriorityDownloadId = nextId;
            _currentPriorityStartedAt = now;
            _currentPriorityLastSeenActiveAt = now;
            _activeDownloads.Add(nextId);
            _currentPriorityDownloadAccepted = SteamNativeApi.TryDownloadItem(nextId, highPriority: true);
            break;
        }
    }

    public bool SubscribeItem(ulong fileId) => SubscribeItem(fileId, out _);

    public bool SubscribeItem(ulong fileId, out string message)
    {
        if (fileId == 0UL)
        {
            message = "无效的创意工坊编号";
            return false;
        }

        if (!SteamNativeApi.IsSteamAvailable())
        {
            InGameStateStore.OpenUrlOrFile($"steam://url/CommunityFilePage/{fileId}");
            message = "当前未检测到游戏内 Steam 会话，已拉起 Steam 客户端工坊页面";
            return false;
        }

        bool subOk = SteamNativeApi.TrySubscribeItem(fileId, out ulong apiCall);
        _unsubscribedInSession.TryRemove(fileId, out _);

        if (subOk && apiCall != SteamNativeApi.InvalidApiCall)
        {
            _pendingSubscribeIds.Add(fileId);
            _pendingSubCalls.Add(new PendingSubApiCall
            {
                ApiCallHandle = apiCall,
                PublishedFileId = fileId,
                Kind = PendingApiOpKind.Subscribe,
                StartedAtRealtime = GetSafeUnscaledTime(),
            });
        }

        RequestManagedDownload(fileId, out bool queuedBehindOther);
        message = queuedBehindOther
            ? "已订阅并加入下载队列（等待当前下载完成后自动开始）"
            : "已发起一键订阅并启动高速下载";
        return true;
    }

    public bool TriggerDownloadOrUpdate(ulong fileId, out string message)
    {
        if (fileId == 0UL)
        {
            message = "无效的创意工坊编号";
            return false;
        }

        if (!SteamNativeApi.IsSteamAvailable())
        {
            InGameStateStore.OpenUrlOrFile($"steam://url/CommunityFilePage/{fileId}");
            message = "已拉起 Steam 客户端处理模组更新";
            return false;
        }

        bool alreadyDownloading =
            (SteamNativeApi.TryGetItemState(fileId, out uint curFlags) &&
             (curFlags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0) ||
            (_currentPriorityDownloadId == fileId &&
             _currentPriorityDownloadAccepted &&
             (GetSafeUnscaledTime() - _currentPriorityStartedAt) < PriorityDownloadGraceSeconds);

        if (alreadyDownloading)
        {
            message = "该模组正在下载中，无需重复触发";
            return true;
        }

        bool started = RequestManagedDownload(fileId, out bool queuedBehindOther);
        if (!started)
        {
            message = "该模组已是最新状态";
            return false;
        }

        message = queuedBehindOther
            ? "已加入下载队列（等待当前下载完成后自动开始）"
            : "已请求 Steam 优先下载或更新模组文件";
        return true;
    }

    private const long RemoteUpdateTimestampSlackSeconds = 15L;

    internal static bool IsWorkshopItemUpdatable(
        WorkshopLiveItemStatus live,
        long remoteTimeUpdated,
        bool isQueuedOrDownloading)
    {
        if (isQueuedOrDownloading || live.IsDownloading)
        {
            return false;
        }
        if (live.NeedsUpdate)
        {
            return true;
        }
        return live.InstallTimestamp > 0u &&
               remoteTimeUpdated > 0L &&
               remoteTimeUpdated > (long)live.InstallTimestamp + RemoteUpdateTimestampSlackSeconds;
    }

    private List<ulong> CollectSubscribedWorkshopIdsForUpdateCheck()
    {
        var result = new List<ulong>();
        var seen = new HashSet<ulong>();

        if (SteamNativeApi.IsSteamAvailable() &&
            SteamNativeApi.TryGetSubscribedItems(out ulong[] nativeIds, includeLocallyDisabled: false))
        {
            foreach (ulong id in nativeIds)
            {
                if (id == 0UL || IsUnsubscribedInSession(id) || !seen.Add(id))
                {
                    continue;
                }
                result.Add(id);
            }
        }

        return result;
    }

    private long GetCachedRemoteTimeUpdated(
        ulong fileId,
        IReadOnlyDictionary<string, WorkshopCachedMetaEntry>? metaCache)
    {
        long best = 0L;
        if (_detailsCache.TryGetValue(fileId, out WorkshopItemDetails? det) && det.TimeUpdated > best)
        {
            best = det.TimeUpdated;
        }

        if (metaCache != null &&
            metaCache.TryGetValue(fileId.ToString(CultureInfo.InvariantCulture), out WorkshopCachedMetaEntry? cached) &&
            cached.TimeUpdated > best)
        {
            best = cached.TimeUpdated;
        }

        return best;
    }

    /// <summary>
    /// Fast synchronous scan of subscribed Workshop items (excluding in-session unsubscribed and
    /// currently downloading/queued items) that either report Steam k_EItemStateNeedsUpdate or have a
    /// cached remote TimeUpdated newer than InstallTimestamp + 15s.
    /// Uses mtime-cached metadata and a 5s result cache with single GetLiveItemStatus() per item.
    /// </summary>
    public List<ulong> GetKnownUpdatableWorkshopIds()
    {
        float now = GetSafeUnscaledTime();
        if (_cachedUpdatableIdsValid && (now - _cachedUpdatableIdsAt) < UpdatableIdsCacheTtlSeconds)
        {
            return new List<ulong>(_cachedUpdatableIds);
        }

        var updatable = new List<ulong>();
        List<ulong> subscribedIds = CollectSubscribedWorkshopIdsForUpdateCheck();
        if (subscribedIds.Count > 0)
        {
            IReadOnlyDictionary<string, WorkshopCachedMetaEntry> metaCache = LoadPersistedMetaCacheSafe();
            foreach (ulong fileId in subscribedIds)
            {
                if (fileId == 0UL || IsUnsubscribedInSession(fileId))
                {
                    continue;
                }

                bool trackedInQueue = IsTrackedInLocalDownloadQueues(fileId);
                if (trackedInQueue)
                {
                    continue;
                }

                WorkshopLiveItemStatus live = GetLiveItemStatus(fileId);
                long remoteUpdated = GetCachedRemoteTimeUpdated(fileId, metaCache);
                if (IsWorkshopItemUpdatable(live, remoteUpdated, isQueuedOrDownloading: false))
                {
                    updatable.Add(fileId);
                }
            }
        }

        _cachedUpdatableIds = updatable;
        _cachedUpdatableIdsValid = true;
        _cachedUpdatableIdsAt = now;
        return new List<ulong>(updatable);
    }

    /// <summary>
    /// Asynchronously queries fresh remote metadata (native ISteamUGC batch details with WebAPI fallback)
    /// for all subscribed Workshop items, compares against InstallTimestamp and k_EItemStateNeedsUpdate,
    /// optionally enqueues all updatable items sequentially through the anti-preemption FIFO scheduler,
    /// and delivers the summary strictly on the Unity main thread.
    /// </summary>
    public void RequestCheckAllSubscribedUpdatesAsync(
        bool autoQueueDownloads,
        Action<WorkshopBatchUpdateCheckResult> onCompleted)
    {
        if (!SteamNativeApi.IsSteamAvailable())
        {
            var offlineResult = new WorkshopBatchUpdateCheckResult
            {
                Ok = false,
                CheckedCount = 0,
                UpdatableCount = 0,
                QueuedCount = 0,
                UpdatableIds = new List<ulong>(),
                SummaryMessage = "当前未检测到游戏内 Steam 会话，无法在线检查创意工坊更新",
            };
            EnqueueMainThread(() => SafeInvokeBatchUpdateCallback(onCompleted, offlineResult));
            return;
        }

        List<ulong> subscribedIds = CollectSubscribedWorkshopIdsForUpdateCheck();
        if (subscribedIds.Count == 0)
        {
            var emptyResult = new WorkshopBatchUpdateCheckResult
            {
                Ok = true,
                CheckedCount = 0,
                UpdatableCount = 0,
                QueuedCount = 0,
                UpdatableIds = new List<ulong>(),
                SummaryMessage = "当前暂无已订阅的创意工坊模组",
            };
            EnqueueMainThread(() => SafeInvokeBatchUpdateCallback(onCompleted, emptyResult));
            return;
        }

        // Partition into Steamworks <=50-item native detail query chunks
        var chunks = new List<ulong[]>();
        for (int offset = 0; offset < subscribedIds.Count; offset += PreflightChunkSize)
        {
            int count = Math.Min(PreflightChunkSize, subscribedIds.Count - offset);
            var chunk = new ulong[count];
            for (int j = 0; j < count; j++)
            {
                chunk[j] = subscribedIds[offset + j];
            }
            chunks.Add(chunk);
        }

        var remoteUpdatedById = new Dictionary<ulong, long>(subscribedIds.Count);
        int remainingChunks = chunks.Count;
        bool finalized = false;

        Action onAllNativeChunksFinished = () =>
        {
            if (finalized)
            {
                return;
            }
            finalized = true;

            if (remoteUpdatedById.Count == 0 && !_webApiBreaker.IsOpen(UtcNow))
            {
                // Native query returned empty (e.g., transient Steam IPC timeout): fallback to WebAPI batch details
                Task.Run(async () =>
                {
                    Dictionary<ulong, long> fallbackTimes = new();
                    try
                    {
                        Dictionary<ulong, WorkshopPreflightRemoteInfo> webMap =
                            await FetchRemotePreflightBatchAsync(subscribedIds).ConfigureAwait(false);
                        foreach (var kv in webMap)
                        {
                            if (kv.Value.TimeUpdated > 0L)
                            {
                                fallbackTimes[kv.Key] = kv.Value.TimeUpdated;
                            }
                        }
                    }
                    catch
                    {
                        // Best-effort WebAPI fallback; local Steam flags & meta cache still evaluated
                    }

                    EnqueueMainThread(() => FinalizeSubscribedUpdateCheckOnMainThread(
                        subscribedIds,
                        fallbackTimes,
                        autoQueueDownloads,
                        onCompleted));
                });
                return;
            }

            FinalizeSubscribedUpdateCheckOnMainThread(
                subscribedIds,
                remoteUpdatedById,
                autoQueueDownloads,
                onCompleted);
        };

        foreach (ulong[] chunk in chunks)
        {
            StartNativeDetailsFallbackOnMainThread(chunk, chunkMap =>
            {
                if (chunkMap != null)
                {
                    foreach (var kv in chunkMap)
                    {
                        if (kv.Value != null && kv.Value.TimeUpdated > 0L)
                        {
                            remoteUpdatedById[kv.Key] = kv.Value.TimeUpdated;
                        }
                    }
                }

                remainingChunks--;
                if (remainingChunks <= 0)
                {
                    onAllNativeChunksFinished();
                }
            });
        }
    }

    private void FinalizeSubscribedUpdateCheckOnMainThread(
        List<ulong> subscribedIds,
        IReadOnlyDictionary<ulong, long> freshRemoteTimes,
        bool autoQueueDownloads,
        Action<WorkshopBatchUpdateCheckResult> onCompleted)
    {
        Dictionary<string, WorkshopCachedMetaEntry> metaCache = LoadPersistedMetaCacheSafe();
        var updatableIds = new List<ulong>();
        int checkedCount = 0;
        bool includesSelfManager = false;

        foreach (ulong fileId in subscribedIds)
        {
            if (fileId == 0UL || IsUnsubscribedInSession(fileId))
            {
                continue;
            }
            checkedCount++;
            if (fileId == SelfManagerWorkshopId)
            {
                includesSelfManager = true;
            }

            WorkshopLiveItemStatus live = GetLiveItemStatus(fileId);
            long remoteUpdated = freshRemoteTimes.TryGetValue(fileId, out long freshTs) && freshTs > 0L
                ? freshTs
                : GetCachedRemoteTimeUpdated(fileId, metaCache);

            if (IsWorkshopItemUpdatable(live, remoteUpdated, IsTrackedInLocalDownloadQueues(fileId)))
            {
                updatableIds.Add(fileId);
            }
        }

        int queuedCount = 0;
        if (autoQueueDownloads && updatableIds.Count > 0)
        {
            foreach (ulong fileId in updatableIds)
            {
                if (RequestManagedDownload(fileId, out _))
                {
                    queuedCount++;
                }
            }
        }

        if (autoQueueDownloads && queuedCount > 0)
        {
            InvalidateUpdatableIdsCache();
        }
        else
        {
            _cachedUpdatableIds = new List<ulong>(updatableIds);
            _cachedUpdatableIdsValid = true;
            _cachedUpdatableIdsAt = GetSafeUnscaledTime();
        }

        string checkedScopeText = includesSelfManager
            ? $"检查了 {checkedCount} 个工坊模组（含盒子本体）"
            : $"检查了 {checkedCount} 个工坊模组";

        string summary;
        if (updatableIds.Count == 0)
        {
            summary = $"{checkedScopeText}：全部已是最新版本";
        }
        else if (autoQueueDownloads)
        {
            summary = queuedCount > 0
                ? $"{checkedScopeText}：发现 {updatableIds.Count} 个有新版，已按顺序加入下载队列"
                : $"{checkedScopeText}：发现 {updatableIds.Count} 个有新版（当前均已在队列或无需重复下载）";
        }
        else
        {
            summary = $"{checkedScopeText}：发现 {updatableIds.Count} 个有新版待更新";
        }

        var result = new WorkshopBatchUpdateCheckResult
        {
            Ok = true,
            CheckedCount = checkedCount,
            UpdatableCount = updatableIds.Count,
            QueuedCount = queuedCount,
            UpdatableIds = updatableIds,
            SummaryMessage = summary,
        };

        SafeInvokeBatchUpdateCallback(onCompleted, result);
    }

    private static void SafeInvokeBatchUpdateCallback(
        Action<WorkshopBatchUpdateCheckResult>? onCompleted,
        WorkshopBatchUpdateCheckResult result)
    {
        if (onCompleted == null)
        {
            return;
        }
        try
        {
            onCompleted(result);
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[WorkshopService] RequestCheckAllSubscribedUpdatesAsync callback error: {ex.Message}");
        }
    }

    public const ulong SelfManagerWorkshopId = 3863786193UL;

    /// <summary>
    /// Returns true ONLY when Steam is actively initialized, subscribed items were successfully queried,
    /// the subscription list does NOT contain SelfManagerWorkshopId (3863786193), Steam item state does not
    /// report subscribed, AND the local Workshop directory for 3863786193 does not exist.
    /// Zero false positives when offline or when Steam IPC is unavailable.
    /// </summary>
    public bool IsSelfWorkshopItemUnsubscribed()
    {
        try
        {
            if (!SteamNativeApi.IsSteamAvailable())
            {
                return false;
            }

            if (!SteamNativeApi.TryGetSubscribedItems(out ulong[] subscribedIds, includeLocallyDisabled: false))
            {
                return false;
            }

            for (int i = 0; i < subscribedIds.Length; i++)
            {
                if (subscribedIds[i] == SelfManagerWorkshopId)
                {
                    return false;
                }
            }

            if (SteamNativeApi.TryGetItemState(SelfManagerWorkshopId, out uint stateFlags) &&
                (stateFlags & (uint)SteamItemStateFlags.k_EItemStateSubscribed) != 0)
            {
                return false;
            }

            string selfWorkshopDir = TryResolveLocalWorkshopFolder(
                SelfManagerWorkshopId.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(selfWorkshopDir) && Directory.Exists(selfWorkshopDir))
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Dedicated explicit self-unsubscribe API invoked ONLY from the double-confirmed in-game
    /// self-uninstall flow (normal UnsubscribeItem still protects against accidental self-unsubscribe).
    /// </summary>
    public bool TryUnsubscribeSelfWorkshopItem(out string message)
    {
        if (!SteamNativeApi.IsSteamAvailable())
        {
            message = "当前未检测到游戏内 Steam 会话，请在 Steam 创意工坊手动取消订阅本盒子";
            return false;
        }

        try
        {
            bool nativeOk = SteamNativeApi.TryUnsubscribeItem(SelfManagerWorkshopId, out ulong apiCall);
            if (!nativeOk)
            {
                message = "向 Steam 发送取消订阅请求失败，请稍后在 Steam 创意工坊手动取消订阅";
                return false;
            }

            _unsubscribedInSession[SelfManagerWorkshopId] = 1;
            InvalidateUpdatableIdsCache();

            if (apiCall != SteamNativeApi.InvalidApiCall)
            {
                _pendingSubCalls.Add(new PendingSubApiCall
                {
                    ApiCallHandle = apiCall,
                    PublishedFileId = SelfManagerWorkshopId,
                    Kind = PendingApiOpKind.Unsubscribe,
                    StartedAtRealtime = GetSafeUnscaledTime(),
                });
            }

            ForgetUnsubscribedItemInGame(SelfManagerWorkshopId);
            message = "已向 Steam 发送取消订阅《凡尘模组盒子》请求";
            return true;
        }
        catch (Exception ex)
        {
            message = $"发送 Steam 取消订阅请求异常：{ex.Message}";
            return false;
        }
    }

    public bool UnsubscribeItem(ulong fileId) => UnsubscribeItem(fileId, out _);

    public bool UnsubscribeItem(ulong fileId, out string message)
    {
        if (fileId == SelfManagerWorkshopId)
        {
            message = "不可在此取消订阅凡尘模组盒子本体";
            return false;
        }

        if (fileId == 0UL)
        {
            message = "无效的创意工坊编号";
            return false;
        }

        _activeDownloads.Remove(fileId);
        _pendingSubscribeIds.Remove(fileId);
        _downloadQueue.Remove(fileId);
        _lastKnownDownloadProgress.Remove(fileId);

        bool wasCurrentPriority = _currentPriorityDownloadId == fileId;
        if (wasCurrentPriority)
        {
            _currentPriorityDownloadId = 0UL;
            _currentPriorityDownloadAccepted = false;
        }

        bool nativeOk = false;
        if (SteamNativeApi.IsSteamAvailable())
        {
            nativeOk = SteamNativeApi.TryUnsubscribeItem(fileId, out ulong apiCall);
            if (nativeOk && apiCall != SteamNativeApi.InvalidApiCall)
            {
                _pendingSubCalls.Add(new PendingSubApiCall
                {
                    ApiCallHandle = apiCall,
                    PublishedFileId = fileId,
                    Kind = PendingApiOpKind.Unsubscribe,
                    StartedAtRealtime = GetSafeUnscaledTime(),
                });
            }
        }

        ForgetUnsubscribedItemInGame(fileId);

        string idStr = fileId.ToString(CultureInfo.InvariantCulture);
        CatalogModEntry? localMod = FindMatchingLocalCatalogMod(idStr);
        if (localMod != null && InGameStateStore.Instance.GetEffectiveModEnabled(localMod))
        {
            InGameStateStore.Instance.SetModEnabledPending(localMod, false);
        }

        if (!nativeOk)
        {
            if (wasCurrentPriority)
            {
                PumpDownloadQueue(GetSafeUnscaledTime());
            }
            InGameStateStore.OpenUrlOrFile($"steam://url/CommunityFilePage/{fileId}");
            message = "已标记停用并打开 Steam 工坊页面确认取消订阅";
            return false;
        }

        _unsubscribedInSession[fileId] = 1;
        InvalidateUpdatableIdsCache();

        if (wasCurrentPriority)
        {
            PumpDownloadQueue(GetSafeUnscaledTime());
        }

        bool isLocalCodeMod = localMod != null &&
            (localMod.IsCodeMod || localMod.ModType.Equals("bepinex_payload", StringComparison.OrdinalIgnoreCase));

        message = isLocalCodeMod
            ? "已取消订阅并将本地扩展加入停用队列（重启后彻底清理）"
            : "已取消订阅该创意工坊模组";
        return true;
    }

    public WorkshopLiveItemStatus GetLiveItemStatus(ulong fileId)
    {
        if (fileId == 0UL)
        {
            return new WorkshopLiveItemStatus
            {
                PublishedFileId = 0UL,
                State = WorkshopLiveStateKind.NotSubscribed,
                InstallFolder = "",
            };
        }

        string idStr = fileId.ToString(CultureInfo.InvariantCulture);
        bool inDownloadQueue = _downloadQueue.Contains(fileId);

        if (SteamNativeApi.TryGetItemState(fileId, out uint flags))
        {
            bool subscribed = (flags & (uint)SteamItemStateFlags.k_EItemStateSubscribed) != 0 ||
                              _pendingSubscribeIds.Contains(fileId) ||
                              inDownloadQueue;
            bool installed = (flags & (uint)SteamItemStateFlags.k_EItemStateInstalled) != 0;
            bool needsUpdate = (flags & (uint)SteamItemStateFlags.k_EItemStateNeedsUpdate) != 0;
            bool downloading = (flags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0;
            bool downloadPending = (flags & (uint)SteamItemStateFlags.k_EItemStateDownloadPending) != 0;

            ulong downloadedBytes = 0UL;
            ulong totalBytes = 0UL;
            float progress01 = 0f;
            string installFolder = "";
            uint installTs = 0u;

            if (downloading || downloadPending || inDownloadQueue || (needsUpdate && _activeDownloads.Contains(fileId)))
            {
                SteamNativeApi.TryGetItemDownloadInfo(fileId, out downloadedBytes, out totalBytes);

                // High-water mark cache: prevent transient Steam 0/0 or 0/total reads from flashing progress back to 0%
                if (totalBytes > 0UL)
                {
                    if (downloadedBytes == 0UL &&
                        _lastKnownDownloadProgress.TryGetValue(fileId, out var prev) &&
                        prev.Total == totalBytes &&
                        prev.Downloaded > 0UL)
                    {
                        downloadedBytes = prev.Downloaded;
                    }
                    _lastKnownDownloadProgress[fileId] = (downloadedBytes, totalBytes);
                }
                else if (_lastKnownDownloadProgress.TryGetValue(fileId, out var cached) && cached.Total > 0UL)
                {
                    downloadedBytes = cached.Downloaded;
                    totalBytes = cached.Total;
                }

                if (totalBytes > 0UL)
                {
                    progress01 = (float)Math.Clamp((double)downloadedBytes / totalBytes, 0.0, 1.0);
                }
            }

            if (installed)
            {
                SteamNativeApi.TryGetItemInstallInfo(fileId, out _, out installFolder, out installTs);
            }

            WorkshopLiveStateKind kind;
            if (downloading)
            {
                kind = WorkshopLiveStateKind.Downloading;
            }
            else if (inDownloadQueue || downloadPending || (_pendingSubscribeIds.Contains(fileId) && !installed))
            {
                kind = WorkshopLiveStateKind.Pending;
            }
            else if (needsUpdate)
            {
                kind = _activeDownloads.Contains(fileId) && totalBytes > 0UL
                    ? WorkshopLiveStateKind.Downloading
                    : WorkshopLiveStateKind.NeedsUpdate;
            }
            else if (installed)
            {
                kind = WorkshopLiveStateKind.Installed;
                progress01 = 1f;
                _lastKnownDownloadProgress.Remove(fileId);
            }
            else if (subscribed)
            {
                kind = WorkshopLiveStateKind.Pending;
            }
            else
            {
                kind = WorkshopLiveStateKind.NotSubscribed;
                _lastKnownDownloadProgress.Remove(fileId);
            }

            return new WorkshopLiveItemStatus
            {
                PublishedFileId = fileId,
                State = kind,
                RawStateFlags = flags,
                IsSubscribed = subscribed,
                IsInstalled = installed,
                NeedsUpdate = needsUpdate,
                DownloadedBytes = downloadedBytes,
                TotalBytes = totalBytes,
                Progress01 = progress01,
                InstallFolder = installFolder,
                InstallTimestamp = installTs,
            };
        }

        // Offline / non-Steam fallback: honor in-memory queue state first, then local disk
        if (inDownloadQueue)
        {
            ulong dl = 0UL;
            ulong tot = 0UL;
            float p01 = 0f;
            if (_lastKnownDownloadProgress.TryGetValue(fileId, out var cached) && cached.Total > 0UL)
            {
                dl = cached.Downloaded;
                tot = cached.Total;
                p01 = (float)Math.Clamp((double)dl / tot, 0.0, 1.0);
            }
            return new WorkshopLiveItemStatus
            {
                PublishedFileId = fileId,
                State = WorkshopLiveStateKind.Pending,
                RawStateFlags = (uint)(SteamItemStateFlags.k_EItemStateSubscribed | SteamItemStateFlags.k_EItemStateDownloadPending),
                IsSubscribed = true,
                IsInstalled = false,
                NeedsUpdate = false,
                DownloadedBytes = dl,
                TotalBytes = tot,
                Progress01 = p01,
                InstallFolder = "",
            };
        }

        string diskFolder = TryResolveLocalWorkshopFolder(idStr);
        bool existsLocally = !string.IsNullOrEmpty(diskFolder) || FindMatchingLocalCatalogMod(idStr) != null;

        return new WorkshopLiveItemStatus
        {
            PublishedFileId = fileId,
            State = existsLocally ? WorkshopLiveStateKind.Installed : WorkshopLiveStateKind.NotSubscribed,
            RawStateFlags = existsLocally
                ? (uint)(SteamItemStateFlags.k_EItemStateSubscribed | SteamItemStateFlags.k_EItemStateInstalled)
                : 0u,
            IsSubscribed = existsLocally,
            IsInstalled = existsLocally,
            NeedsUpdate = false,
            Progress01 = existsLocally ? 1f : 0f,
            InstallFolder = diskFolder,
        };
    }

    public void OpenWorkshopOverlayOrUrl(ulong fileId) => OpenWorkshopOverlayOrUrl(fileId, out _);

    public void OpenWorkshopOverlayOrUrl(ulong fileId, out string feedback)
    {
        if (fileId == 0UL)
        {
            feedback = "无效的创意工坊编号";
            return;
        }

        string httpsUrl = $"https://steamcommunity.com/sharedfiles/filedetails/?id={fileId}";
        if (SteamNativeApi.TryOpenOverlayWebPage(httpsUrl))
        {
            feedback = "已在 Steam 游戏内浮层打开模组详情页";
            return;
        }

        string steamProtocol = $"steam://url/CommunityFilePage/{fileId}";
        InGameStateStore.OpenUrlOrFile(steamProtocol);
        feedback = "已在 Steam 客户端打开创意工坊详情页";
    }

    // ==================================================================
    // 4. TickUpdate() Main-Thread Zero-Delegate Polling & Throttled Batch Engine
    // ==================================================================

    /// <summary>
    /// Must be called every frame inside ModManagerModalHost.Update() on the Unity main thread.
    /// Drains background continuations, paces batch subscriptions (150ms interval), polls SteamAPICall_t
    /// handles (1313, 1315, 3401), and detects download completion to rescan ModRegistry.
    /// </summary>
    public void TickUpdate()
    {
        // 0) Drain InGameStateStore async reload main-thread continuations
        try
        {
            InGameStateStore.Instance.DrainMainThreadCallbacks();
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[WorkshopService] StateStore main-thread drain error: {ex.Message}");
        }

        // 1) Drain queued main-thread callbacks (bounded per frame to prevent hitches)
        int drained = 0;
        while (drained < 16 && _mainThreadQueue.TryDequeue(out Action? action))
        {
            drained++;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Plugin.LogSource?.LogWarning($"[WorkshopService] Main-thread callback error: {ex.Message}");
            }
        }

        float now = GetSafeUnscaledTime();

        // 2) Pace throttled batch subscriptions (1 every 150ms to avoid Steam IPC drops)
        if (_batchSubscribeQueue.Count > 0 && (now - _lastBatchSubscribeAt) >= BatchSubscribeIntervalSeconds)
        {
            _lastBatchSubscribeAt = now;
            ulong nextId = _batchSubscribeQueue.Dequeue();
            _batchSubscribeQueuedSet.Remove(nextId);

            WorkshopLiveItemStatus st = GetLiveItemStatus(nextId);
            if (IsUnsubscribedInSession(nextId) || (!st.IsSubscribed && !st.IsDownloading))
            {
                SubscribeItem(nextId, out _);
            }
        }

        // 3) Poll Subscribe (1313) & Unsubscribe (1315) SteamAPICall_t handles
        if (_pendingSubCalls.Count > 0)
        {
            for (int i = _pendingSubCalls.Count - 1; i >= 0; i--)
            {
                PendingSubApiCall op = _pendingSubCalls[i];
                if (now - op.StartedAtRealtime > 25f)
                {
                    _pendingSubCalls.RemoveAt(i);
                    _pendingSubscribeIds.Remove(op.PublishedFileId);
                    continue;
                }

                int expectedCb = op.Kind == PendingApiOpKind.Subscribe
                    ? SteamNativeApi.CallbackIdSubscribePublishedFileResult
                    : SteamNativeApi.CallbackIdUnsubscribePublishedFileResult;

                bool pollValid = SteamNativeApi.TryPollSubscribeOrUnsubscribeCall(
                    op.ApiCallHandle,
                    expectedCb,
                    out bool completed,
                    out int eResult,
                    out _);

                if (!pollValid)
                {
                    _pendingSubCalls.RemoveAt(i);
                    _pendingSubscribeIds.Remove(op.PublishedFileId);
                    continue;
                }

                if (!completed)
                {
                    continue;
                }

                _pendingSubCalls.RemoveAt(i);
                _pendingSubscribeIds.Remove(op.PublishedFileId);

                if (op.Kind == PendingApiOpKind.Subscribe)
                {
                    if (eResult == SteamNativeApi.EResultOK)
                    {
                        RequestManagedDownload(op.PublishedFileId, out bool queuedBehindOther);
                        SafeInvokeSubscriptionChanged(
                            op.PublishedFileId,
                            true,
                            queuedBehindOther
                                ? "已订阅并加入下载队列（等待当前下载完成后自动开始）"
                                : "已订阅成功，正在下载创意工坊内容");
                    }
                    else
                    {
                        _activeDownloads.Remove(op.PublishedFileId);
                        _downloadQueue.Remove(op.PublishedFileId);
                        _lastKnownDownloadProgress.Remove(op.PublishedFileId);
                        if (_currentPriorityDownloadId == op.PublishedFileId)
                        {
                            _currentPriorityDownloadId = 0UL;
                            _currentPriorityDownloadAccepted = false;
                            PumpDownloadQueue(now);
                        }
                        SafeInvokeSubscriptionChanged(op.PublishedFileId, false, $"订阅请求未成功 (状态码 {eResult})");
                    }
                }
                else
                {
                    if (eResult == SteamNativeApi.EResultOK)
                    {
                        ForgetUnsubscribedItemInGame(op.PublishedFileId);
                        SafeInvokeSubscriptionChanged(op.PublishedFileId, false, "已取消订阅该创意工坊模组");
                    }
                }
            }
        }

        // 4) Poll Native Browse Queries (3401) with unified 30-item window alignment
        if (_pendingNativeBrowseQueries.Count > 0)
        {
            for (int i = _pendingNativeBrowseQueries.Count - 1; i >= 0; i--)
            {
                PendingNativeBrowseQuery q = _pendingNativeBrowseQueries[i];
                if (now - q.StartedAtRealtime > 15f)
                {
                    _pendingNativeBrowseQueries.RemoveAt(i);
                    SteamNativeApi.TryReleaseQueryHandle(q.QueryHandle);
                    HandleNativeBrowseFailure(q, "Steam 原生创意工坊查询超时");
                    continue;
                }

                bool pollOk = SteamNativeApi.TryPollUgcQueryCall(
                    q.ApiCallHandle,
                    out bool completed,
                    out NativeUgcQueryCompletion completion);

                if (!pollOk)
                {
                    _pendingNativeBrowseQueries.RemoveAt(i);
                    SteamNativeApi.TryReleaseQueryHandle(q.QueryHandle);
                    HandleNativeBrowseFailure(q, "无法读取 Steam 原生创意工坊响应");
                    continue;
                }

                if (!completed)
                {
                    continue;
                }

                _pendingNativeBrowseQueries.RemoveAt(i);
                ulong handleToRead = completion.QueryHandle != 0UL ? completion.QueryHandle : q.QueryHandle;

                if (completion.Result != SteamNativeApi.EResultOK)
                {
                    SteamNativeApi.TryReleaseQueryHandle(handleToRead);
                    HandleNativeBrowseFailure(q, $"Steam 创意工坊返回错误码 ({completion.Result})");
                    continue;
                }

                List<NativeSteamUgcItemRecord> records =
                    SteamNativeApi.ExtractQueryRecordsAndRelease(handleToRead, completion.NumResultsReturned);

                CompleteNativeBrowseQueryStep(q, records, completion.TotalMatchingResults);
            }
        }

        // 5) Poll Native Details Queries (3401)
        if (_pendingNativeDetailsQueries.Count > 0)
        {
            for (int i = _pendingNativeDetailsQueries.Count - 1; i >= 0; i--)
            {
                PendingNativeDetailsQuery dq = _pendingNativeDetailsQueries[i];
                if (now - dq.StartedAtRealtime > 15f)
                {
                    _pendingNativeDetailsQueries.RemoveAt(i);
                    SteamNativeApi.TryReleaseQueryHandle(dq.QueryHandle);
                    dq.OnCompleted?.Invoke(new Dictionary<ulong, WorkshopItemDetails>());
                    continue;
                }

                bool pollOk = SteamNativeApi.TryPollUgcQueryCall(
                    dq.ApiCallHandle,
                    out bool completed,
                    out NativeUgcQueryCompletion completion);

                if (!pollOk)
                {
                    _pendingNativeDetailsQueries.RemoveAt(i);
                    SteamNativeApi.TryReleaseQueryHandle(dq.QueryHandle);
                    dq.OnCompleted?.Invoke(new Dictionary<ulong, WorkshopItemDetails>());
                    continue;
                }

                if (!completed)
                {
                    continue;
                }

                _pendingNativeDetailsQueries.RemoveAt(i);
                ulong handleToRead = completion.QueryHandle != 0UL ? completion.QueryHandle : dq.QueryHandle;
                var map = new Dictionary<ulong, WorkshopItemDetails>();

                if (completion.Result == SteamNativeApi.EResultOK)
                {
                    List<NativeSteamUgcItemRecord> records =
                        SteamNativeApi.ExtractQueryRecordsAndRelease(handleToRead, completion.NumResultsReturned);
                    foreach (NativeSteamUgcItemRecord rec in records)
                    {
                        var det = ConvertNativeRecordToDetails(rec);
                        map[rec.PublishedFileId] = det;
                        _detailsCache[rec.PublishedFileId] = det;
                    }
                    PersistDetailsToMetaCacheStore(map.Values);
                }
                else
                {
                    SteamNativeApi.TryReleaseQueryHandle(handleToRead);
                }

                try
                {
                    dq.OnCompleted?.Invoke(map);
                }
                catch
                {
                    // Guard UI callback
                }
            }
        }

        // 6) Poll Active Download Progress & Transition to Installed (every 0.15s)
        if (_activeDownloads.Count > 0 && (now - _lastDownloadPollTime) >= DownloadPollIntervalSeconds)
        {
            _lastDownloadPollTime = now;
            List<ulong>? finishedNow = null;

            foreach (ulong fileId in _activeDownloads)
            {
                if (_pendingSubscribeIds.Contains(fileId))
                {
                    continue;
                }

                WorkshopLiveItemStatus status = GetLiveItemStatus(fileId);
                if (status.State == WorkshopLiveStateKind.Installed &&
                    !status.IsDownloading &&
                    !status.NeedsUpdate)
                {
                    finishedNow ??= new List<ulong>();
                    finishedNow.Add(fileId);
                }
            }

            if (finishedNow != null)
            {
                var completedEvents = new List<(ulong Id, string Folder)>(finishedNow.Count);
                foreach (ulong completedId in finishedNow)
                {
                    _activeDownloads.Remove(completedId);
                    _downloadQueue.Remove(completedId);
                    _lastKnownDownloadProgress.Remove(completedId);
                    if (_currentPriorityDownloadId == completedId)
                    {
                        _currentPriorityDownloadId = 0UL;
                        _currentPriorityDownloadAccepted = false;
                    }

                    WorkshopLiveItemStatus finalStatus = GetLiveItemStatus(completedId);
                    string folder = !string.IsNullOrWhiteSpace(finalStatus.InstallFolder)
                        ? finalStatus.InstallFolder
                        : TryResolveLocalWorkshopFolder(completedId.ToString(CultureInfo.InvariantCulture));

                    completedEvents.Add((completedId, folder));
                }

                // Coalesced post-download refresh OUTSIDE the foreach (never block main thread with sync ReloadAll!)
                InvalidateUpdatableIdsCache();
                RescanNativeModRegistryInGame();

                try
                {
                    InGameStateStore.Instance.ReloadAllAsync();
                }
                catch
                {
                    // Ignore reload race
                }

                foreach (var (completedId, folder) in completedEvents)
                {
                    try
                    {
                        ItemDownloadCompleted?.Invoke(completedId, folder);
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"[WorkshopService] ItemDownloadCompleted handler error: {ex.Message}");
                    }
                }

                // Immediately promote next FIFO queued download when a slot frees up
                PumpDownloadQueue(now);
            }
        }

        // 7) Periodic FIFO Download Queue Pump (every 0.50s) to auto-relay queued downloads without preemption
        if ((_downloadQueue.Count > 0 || _currentPriorityDownloadId != 0UL) &&
            (now - _lastDownloadQueuePumpTime) >= DownloadQueuePumpIntervalSeconds)
        {
            _lastDownloadQueuePumpTime = now;
            PumpDownloadQueue(now);
        }
    }

    // ==================================================================
    // 5. #valve-ssr-data Parser, BBCode Cleaner, & 4-Tier Classifier
    // ==================================================================

    public static WorkshopBrowseResult ParseValveSsrHtml(string html, WorkshopQueryOptions? options = null)
    {
        WorkshopQueryOptions opts = (options ?? new WorkshopQueryOptions()).CloneNormalized();
        if (string.IsNullOrWhiteSpace(html))
        {
            return WorkshopBrowseResult.Failure(opts, "Steam 社区页面响应为空");
        }

        Match match = ValveSsrScriptRegex.Match(html);
        if (!match.Success)
        {
            return WorkshopBrowseResult.Failure(opts, "未能在 Steam 创意工坊响应中定位 valve-ssr-data 状态块");
        }

        string rawOuterJson = match.Groups[1].Value.Trim();
        if (string.IsNullOrEmpty(rawOuterJson))
        {
            return WorkshopBrowseResult.Failure(opts, "Steam 创意工坊 SSR 状态数据为空");
        }

        try
        {
            if (JsonNode.Parse(rawOuterJson) is not JsonObject outerObj)
            {
                return WorkshopBrowseResult.Failure(opts, "无法解析 Steam SSR 外层 JSON 对象");
            }

            JsonNode? queryDataNode = outerObj["renderContext"]?["queryData"];
            JsonObject? queryDataObj = null;

            if (queryDataNode is JsonObject directObj)
            {
                queryDataObj = directObj;
            }
            else if (queryDataNode is JsonValue qVal &&
                     qVal.TryGetValue<string>(out string? queryDataJsonStr) &&
                     !string.IsNullOrWhiteSpace(queryDataJsonStr))
            {
                queryDataObj = JsonNode.Parse(queryDataJsonStr) as JsonObject;
            }

            if (queryDataObj?["queries"] is not JsonArray queriesArr)
            {
                return WorkshopBrowseResult.Failure(opts, "Steam SSR queryData 中缺少 queries 数组");
            }

            var authorsBySteamId = new Dictionary<string, string>(StringComparer.Ordinal);
            JsonObject? browseDataObj = null;

            foreach (JsonNode? qNode in queriesArr)
            {
                if (qNode is not JsonObject qObj || qObj["queryKey"] is not JsonArray keyArr || keyArr.Count == 0)
                {
                    continue;
                }

                string keyKind = ReadJsonString(keyArr[0]) ?? "";
                if (string.Equals(keyKind, "PlayerLinkDetails", StringComparison.Ordinal))
                {
                    string steamId = keyArr.Count > 1 ? (ReadJsonString(keyArr[1]) ?? "") : "";
                    JsonObject? pubData = qObj["state"]?["data"]?["public_data"] as JsonObject;
                    if (string.IsNullOrEmpty(steamId))
                    {
                        steamId = ReadJsonString(pubData?["steamid"]) ?? "";
                    }
                    string personaName = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(
                        ReadJsonString(pubData?["persona_name"]) ?? "");
                    if (!string.IsNullOrWhiteSpace(steamId) && !string.IsNullOrWhiteSpace(personaName))
                    {
                        authorsBySteamId[steamId] = personaName;
                    }
                }
                else if (string.Equals(keyKind, "workshop_browse", StringComparison.Ordinal))
                {
                    browseDataObj = qObj["state"]?["data"] as JsonObject;
                }
            }

            if (browseDataObj == null)
            {
                return WorkshopBrowseResult.Failure(opts, "Steam SSR 数据中未包含 workshop_browse 查询结果");
            }

            int currentPage = (int)Math.Max(1L, ReadJsonInt64(browseDataObj["current_page"], opts.Page));
            int totalCount = (int)Math.Max(0L, ReadJsonInt64(browseDataObj["total_count"], 0L));
            int totalPages = (int)Math.Max(1L, ReadJsonInt64(browseDataObj["total_pages"], 1L));

            var items = new List<WorkshopItemEntry>();
            if (browseDataObj["results"] is JsonArray resultsArr)
            {
                foreach (JsonNode? itemNode in resultsArr)
                {
                    if (itemNode is not JsonObject itemObj)
                    {
                        continue;
                    }

                    WorkshopItemEntry? parsedItem = ParseSsrWorkshopItem(itemObj, authorsBySteamId);
                    if (parsedItem != null)
                    {
                        items.Add(parsedItem);
                    }
                }
            }

            if (opts.Sort == WorkshopSortMode.MostSubscribed && items.Count > 1)
            {
                items = items
                    .OrderByDescending(i => i.Subscriptions)
                    .ThenByDescending(i => i.LifetimeSubscriptions)
                    .ToList();
            }

            if (items.Count > UnifiedPageSize)
            {
                items = items.Take(UnifiedPageSize).ToList();
            }

            return new WorkshopBrowseResult
            {
                Ok = true,
                Source = WorkshopQuerySource.DirectHttpSsr,
                Sort = opts.Sort,
                Category = opts.Category,
                SearchQuery = opts.SearchQuery,
                Page = currentPage,
                TotalPages = Math.Max(1, totalPages),
                TotalCount = Math.Max(items.Count, totalCount),
                Items = items,
            };
        }
        catch (Exception ex)
        {
            return WorkshopBrowseResult.Failure(opts, $"解析 Steam 创意工坊 SSR JSON 失败：{ex.Message}");
        }
    }

    public static string StripSteamBbcode(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return "";
        }

        string text = WebUtility.HtmlDecode(rawText) ?? "";
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        text = BbcodeStripBlockRegex.Replace(text, "");

        text = BbcodeHeadingRegex.Replace(text, m =>
        {
            string inner = (m.Groups[2].Value ?? "").Trim();
            return string.IsNullOrEmpty(inner) ? "\n" : $"\n【{inner}】\n";
        });

        text = BbcodeUrlWithLabelRegex.Replace(text, m =>
        {
            string url = (m.Groups[1].Value ?? "").Trim();
            string label = (m.Groups[2].Value ?? "").Trim();
            if (string.IsNullOrEmpty(label) || string.Equals(label, url, StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }
            return $"{label} ({url})";
        });

        text = Regex.Replace(text, @"\[\*\]\s*", "\n\u00B7 ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\[hr\]\s*(?:\[/hr\])?", "\n------------------------\n", RegexOptions.IgnoreCase);

        text = BbcodeGenericTagRegex.Replace(text, "");
        text = WorkshopFormatting.SanitizeExternalUgcText(text);
        text = MultiBlankLinesRegex.Replace(text, "\n\n");
        return text.Trim();
    }

    public static string SanitizeForInGameFont(string? input)
    {
        return WorkshopFormatting.SanitizeExternalUgcText(input);
    }

    public static string ClassifyWorkshopItem(
        string? publishedFileId,
        string? title,
        string? shortDescription,
        IEnumerable<string>? tags,
        out string? matchedKnownRuleId)
    {
        matchedKnownRuleId = null;
        string cleanId = (publishedFileId ?? "").Trim();
        string cleanTitle = (title ?? "").Trim();
        string cleanDesc = (shortDescription ?? "").Trim();

        // Tier 1: Local installed catalog or disk inspection override
        if (!string.IsNullOrEmpty(cleanId))
        {
            CatalogModEntry? localMod = Instance.FindMatchingLocalCatalogMod(cleanId);
            if (localMod != null && !string.IsNullOrWhiteSpace(localMod.CategoryLabel))
            {
                matchedKnownRuleId = localMod.RuleId;
                return localMod.CategoryLabel;
            }

            string diskFolder = Instance.TryResolveLocalWorkshopFolder(cleanId);
            if (!string.IsNullOrEmpty(diskFolder))
            {
                bool hasModJson = File.Exists(Path.Combine(diskFolder, "mod.json")) ||
                                  File.Exists(Path.Combine(diskFolder, "mod.json.fanchen_disabled"));
                bool hasSpaces = Directory.Exists(Path.Combine(diskFolder, "spaces")) ||
                                 Directory.Exists(Path.Combine(diskFolder, "spaces.fanchen_disabled"));
                bool hasCode = Directory.EnumerateFiles(diskFolder, "*.dll", SearchOption.TopDirectoryOnly).Any() ||
                               Directory.EnumerateFiles(diskFolder, "*.zip", SearchOption.TopDirectoryOnly).Any() ||
                               Directory.Exists(Path.Combine(diskFolder, "Payload"));
                if ((hasModJson || hasSpaces) && !hasCode)
                {
                    return "角色外观";
                }
            }
        }

        // Tier 2: rules.json known_mods exact workshop_ids hit
        Instance.EnsureRulesLoaded();
        if (!string.IsNullOrEmpty(cleanId))
        {
            if (Instance._loadedRulesKnownMods != null &&
                Instance._loadedRulesKnownMods.TryGetValue(cleanId, out string? dynRuleId))
            {
                matchedKnownRuleId = dynRuleId;
                return "功能扩展";
            }
            if (BuiltinKnownWorkshopRules.TryGetValue(cleanId, out string? builtinRuleId))
            {
                matchedKnownRuleId = builtinRuleId;
                return "功能扩展";
            }
        }

        // Tier 3: Official Steam Workshop tags (avatar / dual / flying)
        bool hasAppearanceTag = false;
        if (tags != null)
        {
            foreach (string rawTag in tags)
            {
                string t = (rawTag ?? "").Trim().ToLowerInvariant();
                if (t is "avatar" or "dual" or "flying")
                {
                    hasAppearanceTag = true;
                    break;
                }
            }
        }

        bool titleHasStrongCodeWord = ContainsAnyKeyword(cleanTitle, StrongCodeTitleKeywords);
        if (hasAppearanceTag && !titleHasStrongCodeWord)
        {
            return "角色外观";
        }

        // Tier 4: Title & short description heuristics
        string combined = string.IsNullOrEmpty(cleanDesc) ? cleanTitle : $"{cleanTitle}\n{cleanDesc}";

        if (ContainsAnyKeyword(combined, ExternalToolOnlyKeywords) &&
            !ContainsAnyKeyword(combined, StrongCodeTitleKeywords))
        {
            return "辅助工具";
        }

        if (ContainsAnyKeyword(combined, FunctionalHeuristicKeywords))
        {
            return "功能扩展";
        }

        if (ContainsAnyKeyword(combined, AppearanceHeuristicKeywords))
        {
            return "角色外观";
        }

        IReadOnlyList<string> npcNames = (IReadOnlyList<string>?)Instance._loadedRulesNpcNames ?? BuiltinNpcNames;
        foreach (string npc in npcNames)
        {
            if (!string.IsNullOrEmpty(npc) && combined.Contains(npc, StringComparison.Ordinal))
            {
                return "角色外观";
            }
        }

        return "功能扩展";
    }

    // ==================================================================
    // 6. Disk SWR Cache, Prefetch, Native-First, & HTTP Pipeline
    // ==================================================================

    public string? ResolveBrowseDiskCachePath()
    {
        if (!string.IsNullOrWhiteSpace(BrowseDiskCachePathOverride))
        {
            return BrowseDiskCachePathOverride!.Trim();
        }

        try
        {
            string? dataDir = InGameStateStore.Instance.StandalonePaths?.EffectiveManagerDataDir;
            if (string.IsNullOrWhiteSpace(dataDir))
            {
                dataDir = InGameStateStore.Instance.Bridge?.ManagerDataDir;
            }
            if (string.IsNullOrWhiteSpace(dataDir) &&
                !string.IsNullOrWhiteSpace(InGameStateStore.Instance.Bridge?.GameDir))
            {
                dataDir = Path.Combine(
                    InGameStateStore.Instance.Bridge!.GameDir,
                    "BepInEx",
                    "cache",
                    "FanChenModManager");
            }
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                return Path.Combine(dataDir!, "workshop_browse_cache.json");
            }
        }
        catch
        {
            // Headless test fallback
        }

        return null;
    }

    /// <summary>
    /// Reads a cached browse page from workshop_browse_cache.json off-thread (never call on main thread).
    /// </summary>
    public async Task<WorkshopBrowseResult?> TryLoadBrowseDiskCacheAsync(WorkshopQueryOptions options)
    {
        string? cacheFile = ResolveBrowseDiskCachePath();
        if (string.IsNullOrWhiteSpace(cacheFile) || !File.Exists(cacheFile))
        {
            return null;
        }

        string key = options.BuildCacheKey();
        await _diskBrowseCacheLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(cacheFile))
            {
                return null;
            }

            string raw = await File.ReadAllTextAsync(cacheFile!, Encoding.UTF8).ConfigureAwait(false);
            if (JsonNode.Parse(raw) is not JsonObject root ||
                root["pages"] is not JsonObject pagesObj ||
                pagesObj[key] is not JsonObject pageObj)
            {
                return null;
            }

            long savedAtUnix = ReadJsonInt64(pageObj["saved_at_unix"], 0L);
            if (savedAtUnix > 0L)
            {
                double ageHours = (UtcNow.ToUnixTimeSeconds() - savedAtUnix) / 3600.0;
                if (ageHours > DiskSwrMaxAgeHours)
                {
                    return null;
                }
            }

            int pageSize = (int)ReadJsonInt64(pageObj["page_size"], UnifiedPageSize);
            if (pageSize != UnifiedPageSize)
            {
                return null;
            }

            var items = new List<WorkshopItemEntry>();
            if (pageObj["items"] is JsonArray itemsArr)
            {
                foreach (JsonNode? n in itemsArr)
                {
                    if (n is not JsonObject itObj) continue;
                    string idStr = ReadJsonString(itObj["id"]) ?? "";
                    if (!ulong.TryParse(idStr, out ulong fid) || fid == 0UL) continue;

                    items.Add(new WorkshopItemEntry
                    {
                        PublishedFileId = fid,
                        PublishedFileIdString = idStr,
                        Title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(ReadJsonString(itObj["title"]) ?? idStr),
                        Author = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(ReadJsonString(itObj["author"]) ?? "Steam 创作者"),
                        CreatorSteamId = ReadJsonString(itObj["creator"]) ?? "",
                        CategoryLabel = ReadJsonString(itObj["category"]) ?? "功能扩展",
                        ShortDescription = WorkshopFormatting.SanitizeExternalUgcText(ReadJsonString(itObj["desc"]) ?? ""),
                        PreviewUrl = ReadJsonString(itObj["preview"]) ?? "",
                        FileSizeBytes = ReadJsonInt64(itObj["size"], 0L),
                        TimeCreated = ReadJsonInt64(itObj["created"], 0L),
                        TimeUpdated = ReadJsonInt64(itObj["updated"], 0L),
                        Subscriptions = ReadJsonInt64(itObj["subs"], 0L),
                        LifetimeSubscriptions = ReadJsonInt64(itObj["subs"], 0L),
                        Favorited = ReadJsonInt64(itObj["favs"], 0L),
                        Views = ReadJsonInt64(itObj["views"], 0L),
                        StarRating = (int)ReadJsonInt64(itObj["star"], -1L),
                        TotalVotes = ReadJsonInt64(itObj["votes"], 0L),
                        Tags = ParseTagsList(itObj["tags"]),
                    });
                }
            }

            if (items.Count == 0)
            {
                return null;
            }

            int srcInt = (int)ReadJsonInt64(pageObj["source"], (int)WorkshopQuerySource.DirectHttpSsr);
            WorkshopQuerySource srcEnum = Enum.IsDefined(typeof(WorkshopQuerySource), srcInt)
                ? (WorkshopQuerySource)srcInt
                : WorkshopQuerySource.DirectHttpSsr;

            return new WorkshopBrowseResult
            {
                Ok = true,
                Source = srcEnum,
                Sort = options.Sort,
                Category = options.Category,
                SearchQuery = options.SearchQuery,
                Page = (int)Math.Max(1L, ReadJsonInt64(pageObj["page"], options.Page)),
                TotalPages = (int)Math.Max(1L, ReadJsonInt64(pageObj["total_pages"], 1L)),
                TotalCount = (int)Math.Max(items.Count, ReadJsonInt64(pageObj["total_count"], items.Count)),
                Items = items,
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            _diskBrowseCacheLock.Release();
        }
    }

    /// <summary>
    /// Atomically persists a browse page into workshop_browse_cache.json off-thread (max 40 cached keys).
    /// </summary>
    public async Task SaveBrowseDiskCacheAsync(WorkshopQueryOptions options, WorkshopBrowseResult result)
    {
        if (!result.Ok || result.Items.Count == 0 || options.Category == WorkshopCategoryFilter.Subscribed)
        {
            return;
        }

        string? cacheFile = ResolveBrowseDiskCachePath();
        if (string.IsNullOrWhiteSpace(cacheFile))
        {
            return;
        }

        string key = options.BuildCacheKey();
        long nowUnix = UtcNow.ToUnixTimeSeconds();

        await _diskBrowseCacheLock.WaitAsync().ConfigureAwait(false);
        try
        {
            JsonObject root;
            if (File.Exists(cacheFile))
            {
                try
                {
                    string existingRaw = await File.ReadAllTextAsync(cacheFile!, Encoding.UTF8).ConfigureAwait(false);
                    root = JsonNode.Parse(existingRaw) as JsonObject ?? new JsonObject();
                }
                catch
                {
                    root = new JsonObject();
                }
            }
            else
            {
                root = new JsonObject();
            }

            root["schema_version"] = 2;
            if (root["pages"] is not JsonObject pagesObj)
            {
                pagesObj = new JsonObject();
                root["pages"] = pagesObj;
            }

            var itemsArr = new JsonArray();
            foreach (WorkshopItemEntry it in result.Items.Take(UnifiedPageSize))
            {
                var tagsArr = new JsonArray();
                foreach (string t in it.Tags)
                {
                    tagsArr.Add(t);
                }

                itemsArr.Add(new JsonObject
                {
                    ["id"] = it.PublishedFileIdString,
                    ["title"] = it.Title,
                    ["author"] = it.Author,
                    ["creator"] = it.CreatorSteamId,
                    ["category"] = it.CategoryLabel,
                    ["desc"] = it.ShortDescription,
                    ["preview"] = it.PreviewUrl,
                    ["size"] = it.FileSizeBytes,
                    ["created"] = it.TimeCreated,
                    ["updated"] = it.TimeUpdated,
                    ["subs"] = it.Subscriptions,
                    ["favs"] = it.Favorited,
                    ["views"] = it.Views,
                    ["star"] = it.StarRating,
                    ["votes"] = it.TotalVotes,
                    ["tags"] = tagsArr,
                });
            }

            pagesObj[key] = new JsonObject
            {
                ["saved_at_unix"] = nowUnix,
                ["source"] = (int)result.Source,
                ["page_size"] = UnifiedPageSize,
                ["page"] = result.Page,
                ["total_pages"] = result.TotalPages,
                ["total_count"] = result.TotalCount,
                ["items"] = itemsArr,
            };

            // Prune oldest keys if exceeding MaxDiskBrowseCacheKeys
            if (pagesObj.Count > MaxDiskBrowseCacheKeys)
            {
                var orderedKeys = pagesObj
                    .Select(kv => (Key: kv.Key, SavedAt: ReadJsonInt64((kv.Value as JsonObject)?["saved_at_unix"], 0L)))
                    .OrderBy(x => x.SavedAt)
                    .Take(pagesObj.Count - MaxDiskBrowseCacheKeys)
                    .Select(x => x.Key)
                    .ToList();
                foreach (string oldKey in orderedKeys)
                {
                    pagesObj.Remove(oldKey);
                }
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(cacheFile!));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir!);
            }

            string tmpPath = $"{cacheFile}.tmp.{Guid.NewGuid():N}";
            try
            {
                var opts = new JsonSerializerOptions
                {
                    WriteIndented = false,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                };
                await File.WriteAllTextAsync(tmpPath, root.ToJsonString(opts), Utf8NoBom).ConfigureAwait(false);
                File.Move(tmpPath, cacheFile!, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                    // Ignore temp cleanup
                }
            }
        }
        catch
        {
            // Non-fatal disk cache write failure
        }
        finally
        {
            _diskBrowseCacheLock.Release();
        }
    }

    private void TriggerDiskBrowseCacheSaveBackground(WorkshopQueryOptions options, WorkshopBrowseResult result)
    {
        if (!result.Ok || result.Items.Count == 0 || options.Category == WorkshopCategoryFilter.Subscribed)
        {
            return;
        }
        WorkshopQueryOptions optsCopy = options.CloneNormalized();
        WorkshopBrowseResult resCopy = CloneBrowseResult(result);
        Task.Run(() => SaveBrowseDiskCacheAsync(optsCopy, resCopy));
    }

    private static void TriggerTopThumbPrefetch(IReadOnlyList<WorkshopItemEntry>? items)
    {
        if (items == null || items.Count == 0)
        {
            return;
        }
        WorkshopThumbnailCache.Instance.PrefetchThumbnails(
            items.Select(x => x.PreviewUrl),
            maxCount: WorkshopThumbnailCache.DefaultPrefetchCount);
    }

    private bool TryGetFreshCachedPage(WorkshopQueryOptions options, out WorkshopBrowseResult? result)
    {
        result = null;
        string key = options.BuildCacheKey();
        if (_browseCache.TryGetValue(key, out CachedBrowsePage? cached) &&
            (UtcNow - cached.CachedAtUtc).TotalSeconds <= BrowseCacheTtlSeconds)
        {
            result = CloneBrowseResult(cached.Result);
            return true;
        }
        return false;
    }

    private void TriggerSilentPagePrefetch(
        WorkshopCategoryFilter category,
        WorkshopSortMode sort,
        int page,
        int trendDays)
    {
        if (category == WorkshopCategoryFilter.Subscribed || page < 1)
        {
            return;
        }

        var opts = new WorkshopQueryOptions
        {
            Category = category,
            Sort = sort,
            SearchQuery = "",
            Page = page,
            TrendDays = trendDays <= 0 ? 7 : trendDays,
            ForceRefresh = false,
        };

        string key = opts.BuildCacheKey();
        if (_browseCache.TryGetValue(key, out CachedBrowsePage? existing) &&
            (UtcNow - existing.CachedAtUtc).TotalSeconds <= BrowseCacheTtlSeconds)
        {
            return;
        }

        if (!_prefetchInFlight.TryAdd(key, 1))
        {
            return;
        }

        Task.Run(async () =>
        {
            await _prefetchConcurrency.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_browseCache.TryGetValue(key, out CachedBrowsePage? doubleCheck) &&
                    (UtcNow - doubleCheck.CachedAtUtc).TotalSeconds <= BrowseCacheTtlSeconds)
                {
                    return;
                }

                // First warm from disk SWR if present, then refresh via HTTP if SSR circuit is not open
                WorkshopBrowseResult? diskHit = await TryLoadBrowseDiskCacheAsync(opts).ConfigureAwait(false);
                if (diskHit is { Ok: true } && diskHit.Items.Count > 0)
                {
                    MergeCachedMetadataOntoItems(diskHit.Items);
                    _browseCache.TryAdd(key, new CachedBrowsePage
                    {
                        Result = diskHit,
                        CachedAtUtc = UtcNow.AddSeconds(-(BrowseCacheTtlSeconds * 0.5)),
                    });
                    TriggerTopThumbPrefetch(diskHit.Items);
                }

                if (!IsSsrCircuitOpen || InGameStateStore.Instance.IsDesktopPanelOnline)
                {
                    WorkshopBrowseResult? fresh = await FetchBrowseOverHttpAsync(opts, allowNextPagePrefetch: false).ConfigureAwait(false);
                    if (fresh is { Ok: true })
                    {
                        TriggerTopThumbPrefetch(fresh.Items);
                    }
                }
            }
            catch
            {
                // Ignore silent background prefetch failure
            }
            finally
            {
                _prefetchConcurrency.Release();
                _prefetchInFlight.TryRemove(key, out _);
            }
        });
    }

    private async Task<WorkshopBrowseResult?> FetchBrowseOverHttpAsync(
        WorkshopQueryOptions options,
        bool allowNextPagePrefetch,
        CancellationToken ct = default)
    {
        string cacheKey = options.BuildCacheKey();
        if (!options.ForceRefresh && TryGetFreshCachedPage(options, out WorkshopBrowseResult? cachedHit))
        {
            return cachedHit;
        }

        // Channel 1: Desktop (:18760/api/workshop/browse) fast 1.5s proxy
        if (InGameStateStore.Instance.IsDesktopPanelOnline && !options.ForceRefresh)
        {
            WorkshopBrowseResult? desktopRes = await TryFetchFromDesktopProxyAsync(options, ct).ConfigureAwait(false);
            if (desktopRes is { Ok: true })
            {
                PersistItemsToMetaCacheStore(desktopRes.Items);
                MergeCachedMetadataOntoItems(desktopRes.Items);
                _browseCache[cacheKey] = new CachedBrowsePage
                {
                    Result = desktopRes,
                    CachedAtUtc = UtcNow,
                };
                TriggerDiskBrowseCacheSaveBackground(options, desktopRes);
                if (allowNextPagePrefetch && string.IsNullOrWhiteSpace(options.SearchQuery) && desktopRes.HasNextPage)
                {
                    TriggerSilentPagePrefetch(options.Category, options.Sort, desktopRes.Page + 1, options.TrendDays);
                }
                return CloneBrowseResult(desktopRes);
            }
        }

        // Channel 2: Direct C# HttpClient Steam SSR JSON (bypassed immediately during 5-minute SSR circuit cooldown!)
        if (IsSsrCircuitOpen)
        {
            return null;
        }

        WorkshopBrowseResult? directSsr = await TryFetchDirectSteamSsrAsync(options, ct).ConfigureAwait(false);
        if (directSsr is { Ok: true })
        {
            PersistItemsToMetaCacheStore(directSsr.Items);
            MergeCachedMetadataOntoItems(directSsr.Items);
            _browseCache[cacheKey] = new CachedBrowsePage
            {
                Result = directSsr,
                CachedAtUtc = UtcNow,
            };
            TriggerDiskBrowseCacheSaveBackground(options, directSsr);
            if (allowNextPagePrefetch && string.IsNullOrWhiteSpace(options.SearchQuery) && directSsr.HasNextPage)
            {
                TriggerSilentPagePrefetch(options.Category, options.Sort, directSsr.Page + 1, options.TrendDays);
            }
            return CloneBrowseResult(directSsr);
        }

        return null;
    }

    private async Task<WorkshopBrowseResult?> TryFetchFromDesktopProxyAsync(
        WorkshopQueryOptions options,
        CancellationToken outerCt)
    {
        try
        {
            string baseUrl = (InGameStateStore.Instance.Bridge.WebPanelUrl ?? "http://127.0.0.1:18760").TrimEnd('/');
            string sortVal = WorkshopFormatting.ToSortApiValue(options.Sort);
            string catVal = WorkshopFormatting.ToCategoryApiValue(options.Category);
            string qVal = Uri.EscapeDataString(options.SearchQuery);
            string url = $"{baseUrl}/api/workshop/browse?sort={sortVal}&category={catVal}&q={qVal}&page={options.Page}&days={options.TrendDays}";

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(1500);

            using HttpResponseMessage resp = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (JsonNode.Parse(json) is not JsonObject root || !ReadJsonBool(root["ok"], false))
            {
                return null;
            }

            var items = new List<WorkshopItemEntry>();
            if (root["items"] is JsonArray arr)
            {
                foreach (JsonNode? n in arr)
                {
                    if (n is not JsonObject obj) continue;
                    string idStr = ReadJsonString(obj["publishedfileid"]) ?? "";
                    if (!ulong.TryParse(idStr, out ulong fid) || fid == 0UL) continue;

                    List<string> tags = ParseTagsList(obj["tags"]);
                    string title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(ReadJsonString(obj["title"]) ?? idStr);
                    string author = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(ReadJsonString(obj["author"]) ?? "");
                    string shortDesc = StripSteamBbcode(ReadJsonString(obj["short_description"]) ?? "");
                    string? rawCat = ReadJsonString(obj["category_label"]);
                    string resolvedCat = !string.IsNullOrWhiteSpace(rawCat)
                        ? rawCat!
                        : ClassifyWorkshopItem(idStr, title, shortDesc, tags, out _);
                    ClassifyWorkshopItem(idStr, title, shortDesc, tags, out string? ruleId);

                    var entry = new WorkshopItemEntry
                    {
                        PublishedFileId = fid,
                        PublishedFileIdString = idStr,
                        Title = string.IsNullOrWhiteSpace(title) ? $"工坊模组 {idStr}" : title,
                        Author = string.IsNullOrWhiteSpace(author) ? "Steam 创作者" : author,
                        CreatorSteamId = ReadJsonString(obj["creator_steamid"]) ?? "",
                        CategoryLabel = resolvedCat,
                        KnownRuleId = ruleId,
                        ShortDescription = shortDesc,
                        PreviewUrl = ReadJsonString(obj["preview_url"]) ?? "",
                        FileSizeBytes = ReadJsonInt64(obj["file_size_bytes"] ?? obj["file_size"], 0L),
                        TimeCreated = ReadJsonInt64(obj["time_created"], 0L),
                        TimeUpdated = ReadJsonInt64(obj["time_updated"], 0L),
                        Subscriptions = ReadJsonInt64(obj["subscriptions"], 0L),
                        LifetimeSubscriptions = ReadJsonInt64(obj["lifetime_subscriptions"], 0L),
                        Favorited = ReadJsonInt64(obj["favorited"], 0L),
                        Views = ReadJsonInt64(obj["views"], 0L),
                        StarRating = (int)ReadJsonInt64(obj["star_rating"], -1L),
                        TotalVotes = ReadJsonInt64(obj["total_votes"], 0L),
                        Tags = tags,
                        IsInstalledLocally = ReadJsonBool(obj["is_installed_locally"], false),
                        LocalModId = ReadJsonString(obj["local_mod_id"]) ?? "",
                        LocalEnabled = ReadJsonBool(obj["local_enabled"], false),
                        HasRemoteUpdate = ReadJsonBool(obj["has_remote_update"], false),
                    };
                    items.Add(entry);
                }
            }

            if (items.Count > UnifiedPageSize)
            {
                items = items.Take(UnifiedPageSize).ToList();
            }

            return new WorkshopBrowseResult
            {
                Ok = true,
                Source = WorkshopQuerySource.DesktopProxy,
                Sort = options.Sort,
                Category = options.Category,
                SearchQuery = options.SearchQuery,
                Page = (int)Math.Max(1L, ReadJsonInt64(root["page"], options.Page)),
                TotalPages = (int)Math.Max(1L, ReadJsonInt64(root["total_pages"], 1L)),
                TotalCount = (int)Math.Max(items.Count, ReadJsonInt64(root["total_count"], items.Count)),
                Items = items,
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task<WorkshopBrowseResult?> TryFetchDirectSteamSsrAsync(
        WorkshopQueryOptions options,
        CancellationToken outerCt)
    {
        if (IsSsrCircuitOpen)
        {
            return null;
        }

        try
        {
            string primaryUrl = BuildSteamSsrUrl(options, overrideSort: null);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(6000);

            Task<(string? Html, bool TimedOut)> primaryTask = FetchHtmlWithTimeoutFlagAsync(primaryUrl, cts.Token, outerCt);
            Task<(string? Html, bool TimedOut)>? topRatedTask = null;
            if (options.Sort == WorkshopSortMode.MostSubscribed &&
                options.Page == 1 &&
                string.IsNullOrWhiteSpace(options.SearchQuery))
            {
                string topUrl = BuildSteamSsrUrl(options, overrideSort: WorkshopSortMode.TopRated);
                topRatedTask = FetchHtmlWithTimeoutFlagAsync(topUrl, cts.Token, outerCt);
            }

            var (html, timedOut) = await primaryTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html))
            {
                if (!outerCt.IsCancellationRequested)
                {
                    RecordSsrOutcome(succeeded: false, isTimeout: timedOut);
                }
                return null;
            }

            WorkshopBrowseResult parsed = ParseValveSsrHtml(html!, options);
            if (!parsed.Ok)
            {
                RecordSsrOutcome(succeeded: false, isTimeout: false);
                return null;
            }

            RecordSsrOutcome(succeeded: true);

            if (topRatedTask != null)
            {
                var (topHtml, _) = await topRatedTask.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(topHtml))
                {
                    WorkshopBrowseResult topParsed = ParseValveSsrHtml(topHtml!, options);
                    if (topParsed.Ok && topParsed.Items.Count > 0)
                    {
                        var merged = new Dictionary<ulong, WorkshopItemEntry>();
                        foreach (WorkshopItemEntry it in parsed.Items)
                        {
                            if (it.PublishedFileId > 0) merged[it.PublishedFileId] = it;
                        }
                        foreach (WorkshopItemEntry it in topParsed.Items)
                        {
                            if (it.PublishedFileId > 0 && !merged.ContainsKey(it.PublishedFileId))
                            {
                                merged[it.PublishedFileId] = it;
                            }
                        }
                        parsed.Items = merged.Values
                            .OrderByDescending(i => i.Subscriptions)
                            .ThenByDescending(i => i.LifetimeSubscriptions)
                            .Take(UnifiedPageSize)
                            .ToList();
                        parsed.TotalCount = Math.Max(parsed.TotalCount, topParsed.TotalCount);
                        parsed.TotalPages = Math.Max(parsed.TotalPages, topParsed.TotalPages);
                    }
                }
            }

            EnrichItemsWithLocalState(parsed.Items);
            return parsed;
        }
        catch (OperationCanceledException)
        {
            if (!outerCt.IsCancellationRequested)
            {
                RecordSsrOutcome(succeeded: false, isTimeout: true);
            }
            return null;
        }
        catch
        {
            RecordSsrOutcome(succeeded: false, isTimeout: false);
            return null;
        }
    }

    private async Task<(string? Html, bool TimedOut)> FetchHtmlWithTimeoutFlagAsync(
        string url,
        CancellationToken linkedCt,
        CancellationToken outerCt)
    {
        try
        {
            using HttpResponseMessage resp = await Http.GetAsync(url, linkedCt).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, false);
            }
            string body = await resp.Content.ReadAsStringAsync(linkedCt).ConfigureAwait(false);
            return (body, false);
        }
        catch (OperationCanceledException)
        {
            return (null, !outerCt.IsCancellationRequested);
        }
        catch
        {
            return (null, false);
        }
    }

    public static string BuildSteamSsrUrl(WorkshopQueryOptions options, WorkshopSortMode? overrideSort = null)
    {
        var sb = new StringBuilder(256);
        sb.Append(SteamBrowseBaseUrl);

        WorkshopSortMode sort = overrideSort ?? options.Sort;
        switch (sort)
        {
            case WorkshopSortMode.TopRated:
                sb.Append("&browsesort=toprated&actualsort=toprated");
                break;
            case WorkshopSortMode.MostSubscribed:
                sb.Append("&browsesort=trend&actualsort=trend&days=365");
                break;
            case WorkshopSortMode.MostRecent:
                sb.Append("&browsesort=mostrecent&actualsort=mostrecent");
                break;
            default:
                int days = options.TrendDays <= 0 ? 7 : options.TrendDays;
                sb.Append("&browsesort=trend&actualsort=trend&days=").Append(days);
                break;
        }

        switch (options.Category)
        {
            case WorkshopCategoryFilter.Appearance:
                sb.Append("&requiredtags%5B%5D=avatar");
                break;
            case WorkshopCategoryFilter.Functional:
                sb.Append("&excludedtags%5B%5D=avatar&excludedtags%5B%5D=dual&excludedtags%5B%5D=flying");
                break;
        }

        if (!string.IsNullOrWhiteSpace(options.SearchQuery))
        {
            sb.Append("&searchtext=").Append(Uri.EscapeDataString(options.SearchQuery.Trim()));
        }

        sb.Append("&p=").Append(Math.Max(1, options.Page));
        return sb.ToString();
    }

    /// <summary>
    /// Builds the "Subscribed" Workshop view synchronously in &lt;5ms using GetSubscribedItems() +
    /// local Workshop directory listing + WorkshopMetaCacheStore + _detailsCache, zero HTTP blocking!
    /// </summary>
    private WorkshopBrowseResult BuildSubscribedBrowseResultFast(
        WorkshopQueryOptions options,
        out List<ulong> missingMetadataIds)
    {
        missingMetadataIds = new List<ulong>();
        var idOrder = new List<ulong>();
        var seen = new HashSet<ulong>();

        if (SteamNativeApi.TryGetSubscribedItems(out ulong[] nativeIds))
        {
            foreach (ulong id in nativeIds)
            {
                if (id > 0UL && seen.Add(id))
                {
                    idOrder.Add(id);
                }
            }
        }

        try
        {
            foreach (CatalogModEntry mod in InGameStateStore.Instance.Catalog.Mods)
            {
                if (TryExtractWorkshopFileId(mod, out ulong modFid) && seen.Add(modFid))
                {
                    idOrder.Add(modFid);
                }
            }
        }
        catch
        {
            // Headless unit test fallback
        }

        string wsDir = GetSafeWorkshopDir();
        if (!string.IsNullOrWhiteSpace(wsDir) && Directory.Exists(wsDir))
        {
            try
            {
                foreach (string subDir in Directory.GetDirectories(wsDir))
                {
                    string name = Path.GetFileName(subDir);
                    if (ulong.TryParse(name, out ulong folderFid) && folderFid > 0UL && seen.Add(folderFid))
                    {
                        idOrder.Add(folderFid);
                    }
                }
            }
            catch
            {
                // Ignore directory scan error
            }
        }

        if (idOrder.Count == 0)
        {
            return new WorkshopBrowseResult
            {
                Ok = true,
                Source = WorkshopQuerySource.LocalSubscribedScan,
                Sort = options.Sort,
                Category = WorkshopCategoryFilter.Subscribed,
                SearchQuery = options.SearchQuery,
                Page = 1,
                TotalPages = 1,
                TotalCount = 0,
            };
        }

        Dictionary<string, WorkshopCachedMetaEntry> metaMap = LoadPersistedMetaCacheSafe();
        DateTimeOffset nowUtc = UtcNow;

        var entries = new List<WorkshopItemEntry>(idOrder.Count);
        foreach (ulong fid in idOrder)
        {
            string idStr = fid.ToString(CultureInfo.InvariantCulture);
            CatalogModEntry? localMod = FindMatchingLocalCatalogMod(idStr);
            _detailsCache.TryGetValue(fid, out WorkshopItemDetails? det);
            metaMap.TryGetValue(idStr, out WorkshopCachedMetaEntry? meta);

            bool hasCachedTitle = !string.IsNullOrWhiteSpace(meta?.Title) || !string.IsNullOrWhiteSpace(det?.Title);
            bool hasCachedPreview = !string.IsNullOrWhiteSpace(meta?.PreviewUrl) ||
                                    !string.IsNullOrWhiteSpace(det?.PreviewUrl) ||
                                    !string.IsNullOrWhiteSpace(localMod?.CoverFile);

            if (!hasCachedTitle || !hasCachedPreview)
            {
                if (!_subscribedRefreshAttemptedAt.TryGetValue(fid, out DateTimeOffset lastTry) ||
                    (nowUtc - lastTry).TotalSeconds >= 120.0)
                {
                    missingMetadataIds.Add(fid);
                }
            }

            string rawTitle = !string.IsNullOrWhiteSpace(meta?.Title)
                ? meta!.Title
                : (!string.IsNullOrWhiteSpace(det?.Title)
                    ? det!.Title
                    : (localMod?.Name ?? $"已订阅模组 {idStr}"));

            string rawAuthor = !string.IsNullOrWhiteSpace(meta?.Author) && !IsNumericSteamId(meta!.Author)
                ? meta.Author
                : (!string.IsNullOrWhiteSpace(localMod?.Author) && !IsNumericSteamId(localMod!.Author)
                    ? localMod.Author
                    : "Steam 创作者");

            if (rawAuthor == "Steam 创作者" &&
                ulong.TryParse(det?.CreatorSteamId ?? "", out ulong creatorIdU64) &&
                creatorIdU64 > 0UL &&
                SteamNativeApi.TryGetPersonaName(creatorIdU64, out string nativePersona))
            {
                rawAuthor = nativePersona;
            }

            string fullDesc = !string.IsNullOrWhiteSpace(det?.DescriptionText)
                ? det!.DescriptionText
                : (localMod?.Summary ?? "本机已订阅的创意工坊模组");

            List<string> tags = det?.Tags ?? new List<string>();
            string title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(rawTitle);
            string author = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(rawAuthor);
            string cleanDesc = WorkshopFormatting.SanitizeExternalUgcText(fullDesc);

            string catLabel = !string.IsNullOrWhiteSpace(localMod?.CategoryLabel)
                ? localMod!.CategoryLabel
                : (!string.IsNullOrWhiteSpace(meta?.Category)
                    ? meta!.Category
                    : ClassifyWorkshopItem(idStr, title, cleanDesc, tags, out _));
            ClassifyWorkshopItem(idStr, title, cleanDesc, tags, out string? ruleId);

            long sizeBytes = det?.FileSizeBytes ?? 0L;
            if (sizeBytes <= 0L &&
                SteamNativeApi.TryGetItemInstallInfo(fid, out ulong nativeSizeOnDisk, out _, out _) &&
                nativeSizeOnDisk > 0UL &&
                nativeSizeOnDisk <= (ulong)long.MaxValue)
            {
                sizeBytes = (long)nativeSizeOnDisk;
            }

            var item = new WorkshopItemEntry
            {
                PublishedFileId = fid,
                PublishedFileIdString = idStr,
                Title = string.IsNullOrWhiteSpace(title) ? $"已订阅模组 {idStr}" : title,
                Author = string.IsNullOrWhiteSpace(author) ? "Steam 创作者" : author,
                CreatorSteamId = det?.CreatorSteamId ?? "",
                CategoryLabel = catLabel,
                KnownRuleId = ruleId,
                ShortDescription = TruncateSingleParagraph(cleanDesc, 160),
                FullDescriptionText = cleanDesc,
                FullDescriptionBbcode = det?.DescriptionBbcode ?? "",
                HasFullDescription = det != null && !string.IsNullOrWhiteSpace(det.DescriptionText),
                PreviewUrl = !string.IsNullOrWhiteSpace(meta?.PreviewUrl) ? meta!.PreviewUrl : (det?.PreviewUrl ?? ""),
                FileSizeBytes = sizeBytes,
                TimeCreated = det?.TimeCreated ?? 0L,
                TimeUpdated = Math.Max(meta?.TimeUpdated ?? 0L, det?.TimeUpdated ?? 0L),
                Subscriptions = Math.Max(meta?.Subscriptions ?? 0L, det?.Subscriptions ?? 0L),
                LifetimeSubscriptions = det?.LifetimeSubscriptions ?? (meta?.Subscriptions ?? 0L),
                Favorited = det?.Favorited ?? 0L,
                Views = det?.Views ?? 0L,
                StarRating = (meta != null && meta.StarRating > 0) ? meta.StarRating : -1,
                TotalVotes = meta != null && meta.TotalVotes > 0 ? meta.TotalVotes : 0L,
                Tags = tags,
            };

            EnrichSingleItemWithLocalState(item);
            entries.Add(item);
        }

        if (!string.IsNullOrWhiteSpace(options.SearchQuery))
        {
            string q = options.SearchQuery.Trim();
            entries = entries
                .Where(e =>
                    e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.ShortDescription.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.PublishedFileIdString.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        entries = options.Sort switch
        {
            WorkshopSortMode.MostSubscribed => entries
                .OrderByDescending(e => e.Subscriptions)
                .ThenByDescending(e => e.TimeUpdated)
                .ToList(),
            WorkshopSortMode.TopRated => entries
                .OrderByDescending(e => e.StarRating)
                .ThenByDescending(e => e.TotalVotes)
                .ThenByDescending(e => e.Subscriptions)
                .ToList(),
            WorkshopSortMode.MostRecent => entries
                .OrderByDescending(e => e.TimeUpdated)
                .ThenByDescending(e => e.TimeCreated)
                .ToList(),
            _ => entries
                .OrderByDescending(e => e.HasRemoteUpdate)
                .ThenByDescending(e => e.TimeUpdated)
                .ToList(),
        };

        int totalCount = entries.Count;
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)UnifiedPageSize));
        int clampedPage = Math.Clamp(options.Page, 1, totalPages);
        List<WorkshopItemEntry> paged = entries.Skip((clampedPage - 1) * UnifiedPageSize).Take(UnifiedPageSize).ToList();

        return new WorkshopBrowseResult
        {
            Ok = true,
            Source = WorkshopQuerySource.LocalSubscribedScan,
            Sort = options.Sort,
            Category = WorkshopCategoryFilter.Subscribed,
            SearchQuery = options.SearchQuery,
            Page = clampedPage,
            TotalPages = totalPages,
            TotalCount = totalCount,
            Items = paged,
        };
    }

    private void TriggerBackgroundSubscribedMetadataRefresh(List<ulong> missingIds, bool forceAll)
    {
        if (Interlocked.CompareExchange(ref _subscribedBgRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                List<ulong> targetIds = missingIds;
                if (forceAll && targetIds.Count == 0)
                {
                    WorkshopBrowseResult snap = BuildSubscribedBrowseResultFast(
                        new WorkshopQueryOptions { Category = WorkshopCategoryFilter.Subscribed, Page = 1 },
                        out _);
                    targetIds = snap.Items.Select(x => x.PublishedFileId).Where(id => id > 0UL).ToList();
                }

                if (targetIds.Count == 0)
                {
                    return;
                }

                DateTimeOffset stamp = UtcNow;
                foreach (ulong fid in targetIds)
                {
                    _subscribedRefreshAttemptedAt[fid] = stamp;
                }

                bool anyUpdated = false;
                for (int offset = 0; offset < targetIds.Count; offset += PreflightChunkSize)
                {
                    ulong[] chunk = targetIds.Skip(offset).Take(PreflightChunkSize).ToArray();
                    Dictionary<ulong, WorkshopItemDetails>? fetched =
                        await TryFetchDetailsViaHttpAsync(chunk).ConfigureAwait(false);
                    if (fetched != null && fetched.Count > 0)
                    {
                        foreach (var kv in fetched)
                        {
                            _detailsCache[kv.Key] = kv.Value;
                        }
                        PersistDetailsToMetaCacheStore(fetched.Values);
                        anyUpdated = true;
                    }
                }

                if (anyUpdated)
                {
                    EnqueueMainThread(() =>
                    {
                        try
                        {
                            SubscribedMetadataRefreshed?.Invoke();
                        }
                        catch
                        {
                            // Guard UI subscriber
                        }
                    });
                }
            }
            catch
            {
                // Ignore background refresh error
            }
            finally
            {
                Interlocked.Exchange(ref _subscribedBgRefreshInFlight, 0);
            }
        });
    }

    private async Task<Dictionary<ulong, WorkshopItemDetails>?> TryFetchDetailsViaHttpAsync(
        ulong[] fileIds,
        CancellationToken outerCt = default)
    {
        if (fileIds.Length == 0)
        {
            return new Dictionary<ulong, WorkshopItemDetails>();
        }

        // Fast path 1: Desktop (:18760/api/workshop/details) if online
        if (InGameStateStore.Instance.IsDesktopPanelOnline)
        {
            try
            {
                string baseUrl = (InGameStateStore.Instance.Bridge.WebPanelUrl ?? "http://127.0.0.1:18760").TrimEnd('/');
                string idsCsv = string.Join(",", fileIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                cts.CancelAfter(1500);

                using HttpResponseMessage resp = await Http
                    .GetAsync($"{baseUrl}/api/workshop/details?ids={idsCsv}", cts.Token)
                    .ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string raw = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    Dictionary<ulong, WorkshopItemDetails>? parsedDesktop = TryParseDesktopOrSteamDetailsJson(raw);
                    if (parsedDesktop != null && parsedDesktop.Count > 0)
                    {
                        return parsedDesktop;
                    }
                }
            }
            catch
            {
                // Fall through to direct Steam Web API
            }
        }

        if (IsWebApiCircuitOpen)
        {
            return null;
        }

        // Fast path 2: Direct POST https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/
        // (Completely independent of steamcommunity.com SSR circuit breaker!)
        try
        {
            var formPairs = new List<KeyValuePair<string, string>>(fileIds.Length + 1)
            {
                new("itemcount", fileIds.Length.ToString(CultureInfo.InvariantCulture)),
            };
            for (int i = 0; i < fileIds.Length; i++)
            {
                formPairs.Add(new($"publishedfileids[{i}]", fileIds[i].ToString(CultureInfo.InvariantCulture)));
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(6000);

            using var content = new FormUrlEncodedContent(formPairs);
            using HttpResponseMessage resp = await Http
                .PostAsync(SteamPublishedFileDetailsUrl, content, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                RecordWebApiOutcome(false);
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            Dictionary<ulong, WorkshopItemDetails>? parsed = TryParseDesktopOrSteamDetailsJson(json);
            RecordWebApiOutcome(parsed != null);
            return parsed;
        }
        catch
        {
            if (!outerCt.IsCancellationRequested)
            {
                RecordWebApiOutcome(false);
            }
            return null;
        }
    }

    public static Dictionary<ulong, WorkshopItemDetails>? TryParseDesktopOrSteamDetailsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                return null;
            }

            var map = new Dictionary<ulong, WorkshopItemDetails>();

            if (root["response"]?["publishedfiledetails"] is JsonArray steamArr)
            {
                foreach (JsonNode? n in steamArr)
                {
                    if (n is JsonObject dObj && TryParseSingleDetailObject(dObj, out WorkshopItemDetails det))
                    {
                        map[det.PublishedFileId] = det;
                    }
                }
                return map;
            }

            JsonNode? container = root["details"] ?? root["items"];
            if (container is JsonArray deskArr)
            {
                foreach (JsonNode? n in deskArr)
                {
                    if (n is JsonObject dObj && TryParseSingleDetailObject(dObj, out WorkshopItemDetails det))
                    {
                        map[det.PublishedFileId] = det;
                    }
                }
            }
            else if (container is JsonObject deskMap)
            {
                foreach (var kv in deskMap)
                {
                    if (kv.Value is JsonObject dObj)
                    {
                        if (dObj["publishedfileid"] == null)
                        {
                            dObj["publishedfileid"] = kv.Key;
                        }
                        if (TryParseSingleDetailObject(dObj, out WorkshopItemDetails det))
                        {
                            map[det.PublishedFileId] = det;
                        }
                    }
                }
            }

            return map;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseSingleDetailObject(JsonObject obj, out WorkshopItemDetails details)
    {
        details = new WorkshopItemDetails();
        string idStr = ReadJsonString(obj["publishedfileid"]) ?? "";
        if (!ulong.TryParse(idStr, out ulong fid) || fid == 0UL)
        {
            return false;
        }

        if (obj["result"] != null && ReadJsonInt64(obj["result"], 1L) != 1L && obj["title"] == null)
        {
            return false;
        }

        string rawBbcode = ReadJsonString(obj["description_bbcode"] ?? obj["description"]) ?? "";
        string cleanText = ReadJsonString(obj["description_text"]) is { Length: > 0 } preCleaned
            ? WorkshopFormatting.SanitizeExternalUgcText(preCleaned)
            : StripSteamBbcode(rawBbcode);

        details = new WorkshopItemDetails
        {
            PublishedFileId = fid,
            Title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(ReadJsonString(obj["title"]) ?? ""),
            CreatorSteamId = ReadJsonString(obj["creator"] ?? obj["creator_steamid"]) ?? "",
            PreviewUrl = ReadJsonString(obj["preview_url"]) ?? "",
            FileSizeBytes = ReadJsonInt64(obj["file_size_bytes"] ?? obj["file_size"], 0L),
            TimeCreated = ReadJsonInt64(obj["time_created"], 0L),
            TimeUpdated = ReadJsonInt64(obj["time_updated"], 0L),
            Subscriptions = ReadJsonInt64(obj["subscriptions"], 0L),
            LifetimeSubscriptions = ReadJsonInt64(obj["lifetime_subscriptions"], 0L),
            Favorited = ReadJsonInt64(obj["favorited"], 0L),
            Views = ReadJsonInt64(obj["views"], 0L),
            DescriptionBbcode = rawBbcode,
            DescriptionText = cleanText,
            Tags = ParseTagsList(obj["tags"]),
        };
        return true;
    }

    private static WorkshopItemEntry? ParseSsrWorkshopItem(
        JsonObject itemObj,
        Dictionary<string, string> authorsBySteamId)
    {
        string idStr = ReadJsonString(itemObj["publishedfileid"]) ?? "";
        if (!ulong.TryParse(idStr, out ulong fileId) || fileId == 0UL)
        {
            return null;
        }

        string creatorId = ReadJsonString(itemObj["creator"]) ?? "";
        string authorName = !string.IsNullOrEmpty(creatorId) &&
                            authorsBySteamId.TryGetValue(creatorId, out string? mappedAuthor) &&
                            !string.IsNullOrWhiteSpace(mappedAuthor)
            ? mappedAuthor
            : "Steam 创作者";

        string title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(
            WebUtility.HtmlDecode(ReadJsonString(itemObj["title"]) ?? idStr));
        string shortDesc = StripSteamBbcode(ReadJsonString(itemObj["short_description"]) ?? "");
        List<string> tags = ParseTagsList(itemObj["tags"]);

        int rawStar = (int)ReadJsonInt64(itemObj["star_rating"], -1L);
        int normalizedStar = (rawStar >= 1 && rawStar <= 5) ? rawStar : -1;

        string categoryLabel = ClassifyWorkshopItem(idStr, title, shortDesc, tags, out string? ruleId);

        return new WorkshopItemEntry
        {
            PublishedFileId = fileId,
            PublishedFileIdString = idStr,
            Title = string.IsNullOrWhiteSpace(title) ? $"工坊模组 {idStr}" : title,
            Author = string.IsNullOrWhiteSpace(authorName) ? "Steam 创作者" : authorName,
            CreatorSteamId = creatorId,
            CategoryLabel = categoryLabel,
            KnownRuleId = ruleId,
            ShortDescription = shortDesc,
            PreviewUrl = ReadJsonString(itemObj["preview_url"]) ?? "",
            FileSizeBytes = ReadJsonInt64(itemObj["file_size"], 0L),
            TimeCreated = ReadJsonInt64(itemObj["time_created"], 0L),
            TimeUpdated = ReadJsonInt64(itemObj["time_updated"], 0L),
            Subscriptions = ReadJsonInt64(itemObj["subscriptions"], 0L),
            LifetimeSubscriptions = ReadJsonInt64(itemObj["lifetime_subscriptions"], 0L),
            Favorited = ReadJsonInt64(itemObj["favorited"], 0L),
            LifetimeFavorited = ReadJsonInt64(itemObj["lifetime_favorited"], 0L),
            Views = ReadJsonInt64(itemObj["views"], 0L),
            NumComments = ReadJsonInt64(itemObj["num_comments_public"], 0L),
            StarRating = normalizedStar,
            TotalVotes = ReadJsonInt64(itemObj["total_votes"], 0L),
            Tags = tags,
        };
    }

    private void StartNativeBrowseOnMainThread(
        int requestId,
        WorkshopQueryOptions options,
        Action<WorkshopBrowseResult>? onCompleted,
        TaskCompletionSource<WorkshopBrowseResult>? tcs,
        bool deliveredStaleSwr)
    {
        if (!SteamNativeApi.IsSteamAvailable())
        {
            HandleNativeBrowseFailure(new PendingNativeBrowseQuery
            {
                RequestId = requestId,
                Options = options,
                OnCompleted = onCompleted,
                Tcs = tcs,
                DeliveredStaleSwr = deliveredStaleSwr,
            }, "当前未处于有效 Steam 游戏会话中");
            return;
        }

        // Map unified 30-item logical page P to Steam native 50-item page index + offset
        int globalStart = (Math.Max(1, options.Page) - 1) * UnifiedPageSize;
        uint nativePage = (uint)(globalStart / 50 + 1);
        int sliceOffset = globalStart % 50;

        if (!TryDispatchNativeBrowsePage(options, nativePage, out ulong queryHandle, out ulong apiCallHandle))
        {
            HandleNativeBrowseFailure(new PendingNativeBrowseQuery
            {
                RequestId = requestId,
                Options = options,
                OnCompleted = onCompleted,
                Tcs = tcs,
                DeliveredStaleSwr = deliveredStaleSwr,
            }, "发起 Steam 原生创意工坊查询失败");
            return;
        }

        _pendingNativeBrowseQueries.Add(new PendingNativeBrowseQuery
        {
            RequestId = requestId,
            Options = options,
            NativePage = nativePage,
            SliceOffset = sliceOffset,
            DesiredCount = UnifiedPageSize,
            DeliveredStaleSwr = deliveredStaleSwr,
            QueryHandle = queryHandle,
            ApiCallHandle = apiCallHandle,
            OnCompleted = onCompleted,
            Tcs = tcs,
            StartedAtRealtime = GetSafeUnscaledTime(),
        });
    }

    private static bool TryDispatchNativeBrowsePage(
        WorkshopQueryOptions options,
        uint nativePage,
        out ulong queryHandle,
        out ulong apiCallHandle)
    {
        EUGCQuery queryType = options.Sort switch
        {
            WorkshopSortMode.TopRated => EUGCQuery.k_EUGCQuery_RankedByVote,
            WorkshopSortMode.MostSubscribed => EUGCQuery.k_EUGCQuery_RankedByTotalUniqueSubscriptions,
            WorkshopSortMode.MostRecent => EUGCQuery.k_EUGCQuery_RankedByPublicationDate,
            _ => EUGCQuery.k_EUGCQuery_RankedByTrend,
        };

        string[]? reqTags = options.Category == WorkshopCategoryFilter.Appearance
            ? new[] { "avatar" }
            : null;
        string[]? exclTags = options.Category == WorkshopCategoryFilter.Functional
            ? new[] { "avatar", "dual", "flying" }
            : null;

        // Browse list uses SetReturnLongDescription(false) for faster IPC response!
        return SteamNativeApi.TryStartBrowseQuery(
            queryType,
            nativePage,
            options.SearchQuery,
            (uint)Math.Max(1, options.TrendDays),
            reqTags,
            exclTags,
            out queryHandle,
            out apiCallHandle,
            returnLongDescription: false);
    }

    private void CompleteNativeBrowseQueryStep(
        PendingNativeBrowseQuery q,
        List<NativeSteamUgcItemRecord> pageRecords,
        uint totalMatching)
    {
        // Drop stale request immediately if user switched tab/search/page
        if (q.OnCompleted != null && !IsCurrentBrowseTicket(q.RequestId))
        {
            q.Tcs?.TrySetCanceled();
            return;
        }

        List<NativeSteamUgcItemRecord> finalSlice;
        uint effectiveTotalMatching = q.IsSecondBoundaryPage
            ? Math.Max(q.TotalMatchingFromFirstPage, totalMatching)
            : totalMatching;

        if (!q.IsSecondBoundaryPage)
        {
            var firstPart = pageRecords
                .Skip(q.SliceOffset)
                .Take(q.DesiredCount)
                .ToList();

            int stillNeeded = q.DesiredCount - firstPart.Count;
            bool hasMorePagesOnSteam = (long)q.NativePage * 50L < totalMatching && pageRecords.Count >= 50;

            if (stillNeeded > 0 && hasMorePagesOnSteam &&
                TryDispatchNativeBrowsePage(q.Options, q.NativePage + 1u, out ulong nextHandle, out ulong nextCall))
            {
                _pendingNativeBrowseQueries.Add(new PendingNativeBrowseQuery
                {
                    RequestId = q.RequestId,
                    Options = q.Options,
                    NativePage = q.NativePage + 1u,
                    SliceOffset = 0,
                    DesiredCount = stillNeeded,
                    AccumulatedRecords = firstPart,
                    TotalMatchingFromFirstPage = totalMatching,
                    IsSecondBoundaryPage = true,
                    DeliveredStaleSwr = q.DeliveredStaleSwr,
                    QueryHandle = nextHandle,
                    ApiCallHandle = nextCall,
                    OnCompleted = q.OnCompleted,
                    Tcs = q.Tcs,
                    StartedAtRealtime = GetSafeUnscaledTime(),
                });
                return;
            }

            finalSlice = firstPart;
        }
        else
        {
            finalSlice = q.AccumulatedRecords ?? new List<NativeSteamUgcItemRecord>();
            foreach (NativeSteamUgcItemRecord rec in pageRecords.Take(q.DesiredCount))
            {
                finalSlice.Add(rec);
            }
        }

        WorkshopBrowseResult built = BuildBrowseResultFromNativeRecords(
            finalSlice,
            effectiveTotalMatching,
            q.Options);

        _browseCache[q.Options.BuildCacheKey()] = new CachedBrowsePage
        {
            Result = built,
            CachedAtUtc = UtcNow,
        };

        TriggerTopThumbPrefetch(built.Items);
        TriggerDiskBrowseCacheSaveBackground(q.Options, built);
        DeliverNativeBrowseResult(q, built);

        // Background non-blocking SSR enrichment (only when SSR circuit is healthy) to backfill authoritative
        // PlayerLinkDetails nicknames & official 1..5 SSR star ratings into cache and current ticket view!
        if (!IsSsrCircuitOpen || InGameStateStore.Instance.IsDesktopPanelOnline)
        {
            TriggerBackgroundSsrEnrichmentForNativePage(q.RequestId, q.Options, q.OnCompleted);
        }
    }

    private void HandleNativeBrowseFailure(PendingNativeBrowseQuery q, string nativeError)
    {
        if (q.OnCompleted != null && !IsCurrentBrowseTicket(q.RequestId))
        {
            q.Tcs?.TrySetCanceled();
            return;
        }

        // Fall back to HTTP Desktop proxy / Direct SSR if circuit is not open
        if (!IsSsrCircuitOpen || InGameStateStore.Instance.IsDesktopPanelOnline)
        {
            Task.Run(async () =>
            {
                WorkshopBrowseResult? httpRes = await FetchBrowseOverHttpAsync(q.Options, allowNextPagePrefetch: true).ConfigureAwait(false);
                if (httpRes is { Ok: true })
                {
                    TriggerTopThumbPrefetch(httpRes.Items);
                    EnqueueMainThread(() =>
                    {
                        if (q.OnCompleted != null && !IsCurrentBrowseTicket(q.RequestId)) return;
                        EnrichItemsWithLocalState(httpRes.Items);
                        DeliverNativeBrowseResult(q, httpRes);
                    });
                    return;
                }

                if (!q.DeliveredStaleSwr)
                {
                    EnqueueMainThread(() =>
                    {
                        if (q.OnCompleted != null && !IsCurrentBrowseTicket(q.RequestId)) return;
                        DeliverNativeBrowseResult(q, WorkshopBrowseResult.Failure(q.Options, nativeError));
                    });
                }
            });
            return;
        }

        if (!q.DeliveredStaleSwr)
        {
            DeliverNativeBrowseResult(q, WorkshopBrowseResult.Failure(q.Options, nativeError));
        }
    }

    private void TriggerBackgroundSsrEnrichmentForNativePage(
        int requestId,
        WorkshopQueryOptions options,
        Action<WorkshopBrowseResult>? onCompleted)
    {
        WorkshopQueryOptions bgOpts = options.CloneNormalized();
        bgOpts.ForceRefresh = true;

        Task.Run(async () =>
        {
            try
            {
                WorkshopBrowseResult? ssrRes = null;
                if (InGameStateStore.Instance.IsDesktopPanelOnline)
                {
                    ssrRes = await TryFetchFromDesktopProxyAsync(bgOpts, CancellationToken.None).ConfigureAwait(false);
                }
                if (ssrRes == null && !IsSsrCircuitOpen)
                {
                    ssrRes = await TryFetchDirectSteamSsrAsync(bgOpts, CancellationToken.None).ConfigureAwait(false);
                }

                if (ssrRes is not { Ok: true } || ssrRes.Items.Count == 0)
                {
                    return;
                }

                PersistItemsToMetaCacheStore(ssrRes.Items);
                MergeCachedMetadataOntoItems(ssrRes.Items);

                // Refresh cached native/SSR page with authoritative nicknames & star ratings
                string cacheKey = options.BuildCacheKey();
                if (_browseCache.TryGetValue(cacheKey, out CachedBrowsePage? currentPage))
                {
                    MergeCachedMetadataOntoItems(currentPage.Result.Items);
                    TriggerDiskBrowseCacheSaveBackground(options, currentPage.Result);

                    if (onCompleted != null && IsCurrentBrowseTicket(requestId))
                    {
                        WorkshopBrowseResult refreshed = CloneBrowseResult(currentPage.Result);
                        EnqueueMainThread(() =>
                        {
                            if (!IsCurrentBrowseTicket(requestId)) return;
                            EnrichItemsWithLocalState(refreshed.Items);
                            onCompleted(refreshed);
                        });
                    }
                }
            }
            catch
            {
                // Silent best-effort enrichment
            }
        });
    }

    private void StartNativeDetailsFallbackOnMainThread(
        ulong[] fileIds,
        Action<Dictionary<ulong, WorkshopItemDetails>> onCompleted)
    {
        if (!SteamNativeApi.IsSteamAvailable() ||
            !SteamNativeApi.TryStartDetailsQuery(fileIds, out ulong qHandle, out ulong callHandle))
        {
            onCompleted(new Dictionary<ulong, WorkshopItemDetails>());
            return;
        }

        _pendingNativeDetailsQueries.Add(new PendingNativeDetailsQuery
        {
            FileIds = fileIds,
            QueryHandle = qHandle,
            ApiCallHandle = callHandle,
            OnCompleted = onCompleted,
            StartedAtRealtime = GetSafeUnscaledTime(),
        });
    }

    /// <summary>
    /// Converts native ISteamUGC records into unified 30-item WorkshopBrowseResult with strict
    /// anti-degradation guards:
    /// - Author 3-tier fallback: WorkshopMetaCacheStore non-numeric -> SteamNativeApi.TryGetPersonaName -> "Steam 创作者"
    /// - StarRating: preserves cached authoritative SSR StarRating; only falls back to Score*5 when totalVotes &gt;= 25
    /// - Unified TotalPages computed with PageSize = 30
    /// </summary>
    public WorkshopBrowseResult BuildBrowseResultFromNativeRecords(
        List<NativeSteamUgcItemRecord> records,
        uint totalMatching,
        WorkshopQueryOptions options,
        IReadOnlyDictionary<string, WorkshopCachedMetaEntry>? cachedMetaOverride = null,
        Func<ulong, string?>? personaNameResolverOverride = null)
    {
        IReadOnlyDictionary<string, WorkshopCachedMetaEntry> cachedMap =
            cachedMetaOverride ?? LoadPersistedMetaCacheSafe();

        var items = new List<WorkshopItemEntry>(records.Count);
        foreach (NativeSteamUgcItemRecord rec in records.Take(UnifiedPageSize))
        {
            string idStr = rec.PublishedFileId.ToString(CultureInfo.InvariantCulture);
            cachedMap.TryGetValue(idStr, out WorkshopCachedMetaEntry? cachedMeta);

            List<string> tags = string.IsNullOrWhiteSpace(rec.TagsCommaSeparated)
                ? new List<string>()
                : rec.TagsCommaSeparated
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();

            string cleanTitle = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(rec.Title);
            string cleanDesc = StripSteamBbcode(rec.Description);
            string categoryLabel = ClassifyWorkshopItem(idStr, cleanTitle, cleanDesc, tags, out string? ruleId);

            // Author 3-tier anti-degradation resolution:
            // 1) WorkshopMetaCacheStore non-numeric nickname -> 2) ISteamFriends persona name -> 3) "Steam 创作者"
            string resolvedAuthor = "Steam 创作者";
            if (cachedMeta != null &&
                !string.IsNullOrWhiteSpace(cachedMeta.Author) &&
                !IsNumericSteamId(cachedMeta.Author) &&
                SteamNativeApi.IsValidPersonaDisplayName(cachedMeta.Author))
            {
                resolvedAuthor = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(cachedMeta.Author);
            }
            else if (rec.CreatorSteamId > 0UL)
            {
                string? personaCandidate = null;
                if (personaNameResolverOverride != null)
                {
                    personaCandidate = personaNameResolverOverride(rec.CreatorSteamId);
                }
                else if (SteamNativeApi.TryGetPersonaName(rec.CreatorSteamId, out string nativePersona))
                {
                    personaCandidate = nativePersona;
                }

                if (SteamNativeApi.IsValidPersonaDisplayName(personaCandidate))
                {
                    string sanitizedPersona = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(personaCandidate);
                    if (!string.IsNullOrWhiteSpace(sanitizedPersona) && !IsNumericSteamId(sanitizedPersona))
                    {
                        resolvedAuthor = sanitizedPersona;
                    }
                }
            }

            // StarRating anti-degradation protection:
            // Never overwrite valid cached SSR StarRating; only estimate native Score*5 when totalVotes >= 25!
            long nativeVotes = (long)rec.VotesUp + rec.VotesDown;
            long totalVotes = Math.Max(nativeVotes, cachedMeta?.TotalVotes ?? 0);
            int starRating = -1;
            if (cachedMeta != null && cachedMeta.StarRating >= 1 && cachedMeta.StarRating <= 5)
            {
                starRating = cachedMeta.StarRating;
            }
            else if (nativeVotes >= NativeMinVotesForFallbackStarRating && rec.Score > 0.05f)
            {
                starRating = Math.Clamp((int)Math.Round(rec.Score * 5f), 1, 5);
            }

            long subs = rec.NumSubscriptions > 0
                ? (long)rec.NumSubscriptions
                : Math.Max((long)rec.NumUniqueSubscriptions, cachedMeta?.Subscriptions ?? 0L);

            string previewUrl = !string.IsNullOrWhiteSpace(rec.PreviewUrl)
                ? rec.PreviewUrl
                : (cachedMeta?.PreviewUrl ?? "");

            var entry = new WorkshopItemEntry
            {
                PublishedFileId = rec.PublishedFileId,
                PublishedFileIdString = idStr,
                Title = string.IsNullOrWhiteSpace(cleanTitle)
                    ? (!string.IsNullOrWhiteSpace(cachedMeta?.Title)
                        ? WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(cachedMeta!.Title)
                        : $"工坊模组 {idStr}")
                    : cleanTitle,
                Author = string.IsNullOrWhiteSpace(resolvedAuthor) ? "Steam 创作者" : resolvedAuthor,
                CreatorSteamId = rec.CreatorSteamId > 0 ? rec.CreatorSteamId.ToString(CultureInfo.InvariantCulture) : "",
                CategoryLabel = categoryLabel,
                KnownRuleId = ruleId,
                ShortDescription = TruncateSingleParagraph(cleanDesc, 180),
                FullDescriptionText = "",
                FullDescriptionBbcode = "",
                HasFullDescription = false,
                PreviewUrl = previewUrl,
                FileSizeBytes = rec.FileSizeBytes,
                TimeCreated = rec.TimeCreated,
                TimeUpdated = rec.TimeUpdated,
                Subscriptions = subs,
                LifetimeSubscriptions = (long)Math.Max(rec.NumUniqueSubscriptions, rec.NumSubscriptions),
                Favorited = (long)rec.NumFavorites,
                Views = (long)rec.NumWebsiteViews,
                NumComments = (long)rec.NumComments,
                StarRating = starRating,
                TotalVotes = totalVotes,
                Tags = tags,
            };

            items.Add(entry);
        }

        if (cachedMetaOverride == null)
        {
            PersistItemsToMetaCacheStore(items);
            EnrichItemsWithLocalState(items);
        }

        int totalCount = (int)Math.Max((uint)items.Count, totalMatching);
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)UnifiedPageSize));

        return new WorkshopBrowseResult
        {
            Ok = true,
            Source = WorkshopQuerySource.NativeSteamUgc,
            Sort = options.Sort,
            Category = options.Category,
            SearchQuery = options.SearchQuery,
            Page = Math.Max(1, options.Page),
            TotalPages = totalPages,
            TotalCount = totalCount,
            Items = items,
        };
    }

    private static WorkshopItemDetails ConvertNativeRecordToDetails(NativeSteamUgcItemRecord rec)
    {
        List<string> tags = string.IsNullOrWhiteSpace(rec.TagsCommaSeparated)
            ? new List<string>()
            : rec.TagsCommaSeparated
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

        return new WorkshopItemDetails
        {
            PublishedFileId = rec.PublishedFileId,
            Title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(rec.Title),
            CreatorSteamId = rec.CreatorSteamId > 0 ? rec.CreatorSteamId.ToString(CultureInfo.InvariantCulture) : "",
            PreviewUrl = rec.PreviewUrl,
            FileSizeBytes = rec.FileSizeBytes,
            TimeCreated = rec.TimeCreated,
            TimeUpdated = rec.TimeUpdated,
            Subscriptions = (long)rec.NumSubscriptions,
            LifetimeSubscriptions = (long)rec.NumUniqueSubscriptions,
            Favorited = (long)rec.NumFavorites,
            Views = (long)rec.NumWebsiteViews,
            DescriptionBbcode = rec.Description,
            DescriptionText = StripSteamBbcode(rec.Description),
            Tags = tags,
        };
    }

    // ==================================================================
    // 7. Persistent WorkshopMetaCacheStore Sync & Local Catalog Enrichment
    // ==================================================================

    private static (string? GameDir, string? ManagerDataDir) GetMetaCacheDirsSafe()
    {
        string? gameDir = null;
        string? managerDataDir = null;
        try
        {
            BridgeConfig bridge = InGameStateStore.Instance.Bridge;
            gameDir = string.IsNullOrWhiteSpace(bridge.GameDir) ? null : bridge.GameDir;
            managerDataDir = InGameStateStore.Instance.StandalonePaths?.EffectiveManagerDataDir;
            if (string.IsNullOrWhiteSpace(managerDataDir))
            {
                managerDataDir = string.IsNullOrWhiteSpace(bridge.ManagerDataDir) ? null : bridge.ManagerDataDir;
            }
            if (managerDataDir == null && !string.IsNullOrWhiteSpace(bridge.CatalogPath))
            {
                managerDataDir = Path.GetDirectoryName(bridge.CatalogPath);
            }
        }
        catch
        {
            // Headless unit test fallback
        }

        if (gameDir == null)
        {
            try
            {
                string? root = Paths.GameRootPath;
                if (!string.IsNullOrWhiteSpace(root))
                {
                    gameDir = root;
                }
            }
            catch
            {
                // BepInEx.Paths not initialized
            }
        }

        return (gameDir, managerDataDir);
    }

    private static void InvalidateMetaCacheMemo()
    {
        lock (MetaCacheMemoLock)
        {
            _metaCacheMemo = null;
            _metaCacheMemoFingerprint = "";
            _metaCacheMemoCheckedUtcTicks = 0L;
        }
    }

    private static string BuildMetaCacheFilesFingerprint(string? gameDir, string? managerDataDir)
    {
        var sb = new StringBuilder(128);
        AppendFileMtimeStamp(sb, !string.IsNullOrWhiteSpace(managerDataDir)
            ? Path.Combine(managerDataDir!, "workshop_meta_cache.json")
            : null);
        AppendFileMtimeStamp(sb, !string.IsNullOrWhiteSpace(gameDir)
            ? Path.Combine(gameDir!, "BepInEx", "cache", "FanChenModManager", "workshop_meta_cache.json")
            : null);
        return sb.ToString();
    }

    private static void AppendFileMtimeStamp(StringBuilder sb, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }
        try
        {
            if (File.Exists(filePath))
            {
                var fi = new FileInfo(filePath);
                sb.Append(filePath).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
            }
            else
            {
                sb.Append(filePath).Append("|missing;");
            }
        }
        catch
        {
            sb.Append(filePath).Append("|err;");
        }
    }

    private static Dictionary<string, WorkshopCachedMetaEntry> LoadPersistedMetaCacheSafe()
    {
        try
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            lock (MetaCacheMemoLock)
            {
                if (_metaCacheMemo != null &&
                    (nowTicks - _metaCacheMemoCheckedUtcTicks) < MetaCacheMemoRecheckIntervalTicks)
                {
                    return _metaCacheMemo;
                }
            }

            var (gameDir, managerDataDir) = GetMetaCacheDirsSafe();
            string fp = BuildMetaCacheFilesFingerprint(gameDir, managerDataDir);

            lock (MetaCacheMemoLock)
            {
                if (_metaCacheMemo != null &&
                    string.Equals(_metaCacheMemoFingerprint, fp, StringComparison.Ordinal))
                {
                    _metaCacheMemoCheckedUtcTicks = nowTicks;
                    return _metaCacheMemo;
                }
            }

            Dictionary<string, WorkshopCachedMetaEntry> loaded = WorkshopMetaCacheStore.LoadMerged(gameDir, managerDataDir);
            lock (MetaCacheMemoLock)
            {
                _metaCacheMemo = loaded;
                _metaCacheMemoFingerprint = fp;
                _metaCacheMemoCheckedUtcTicks = nowTicks;
                return _metaCacheMemo;
            }
        }
        catch
        {
            return new Dictionary<string, WorkshopCachedMetaEntry>(StringComparer.Ordinal);
        }
    }

    private static void PersistItemsToMetaCacheStore(IEnumerable<WorkshopItemEntry>? items)
    {
        if (items == null)
        {
            return;
        }

        try
        {
            var (gameDir, managerDataDir) = GetMetaCacheDirsSafe();
            if (string.IsNullOrWhiteSpace(gameDir) && string.IsNullOrWhiteSpace(managerDataDir))
            {
                return;
            }

            var batch = new List<WorkshopCachedMetaEntry>();
            foreach (WorkshopItemEntry it in items)
            {
                string idStr = it.PublishedFileIdString;
                if (string.IsNullOrEmpty(idStr))
                {
                    continue;
                }

                string cleanAuthor = it.Author;
                if (string.Equals(cleanAuthor, "Steam 创作者", StringComparison.Ordinal) ||
                    string.Equals(cleanAuthor, "工坊创作者", StringComparison.Ordinal) ||
                    string.Equals(cleanAuthor, "已订阅", StringComparison.Ordinal))
                {
                    cleanAuthor = it.CreatorSteamId;
                }

                batch.Add(new WorkshopCachedMetaEntry
                {
                    PublishedFileId = idStr,
                    Title = it.Title,
                    Author = cleanAuthor,
                    PreviewUrl = it.PreviewUrl,
                    Category = it.CategoryLabel,
                    StarRating = it.HasStarRating ? it.StarRating : -1,
                    TotalVotes = (int)Math.Clamp(it.TotalVotes, 0L, int.MaxValue),
                    Subscriptions = it.Subscriptions,
                    TimeUpdated = it.TimeUpdated,
                });
            }

            if (batch.Count > 0)
            {
                WorkshopMetaCacheStore.UpsertBatch(gameDir, managerDataDir, batch);
                InvalidateMetaCacheMemo();
            }
        }
        catch
        {
            // Non-fatal cache write guard
        }
    }

    private static void PersistDetailsToMetaCacheStore(IEnumerable<WorkshopItemDetails>? detailsList)
    {
        if (detailsList == null)
        {
            return;
        }

        try
        {
            var (gameDir, managerDataDir) = GetMetaCacheDirsSafe();
            if (string.IsNullOrWhiteSpace(gameDir) && string.IsNullOrWhiteSpace(managerDataDir))
            {
                return;
            }

            var batch = new List<WorkshopCachedMetaEntry>();
            foreach (WorkshopItemDetails det in detailsList)
            {
                if (det.PublishedFileId == 0UL)
                {
                    continue;
                }
                string idStr = det.PublishedFileIdString;
                string cat = ClassifyWorkshopItem(idStr, det.Title, det.DescriptionText, det.Tags, out _);

                batch.Add(new WorkshopCachedMetaEntry
                {
                    PublishedFileId = idStr,
                    Title = det.Title,
                    Author = det.CreatorSteamId,
                    PreviewUrl = det.PreviewUrl,
                    Category = cat,
                    StarRating = -1,
                    TotalVotes = 0,
                    Subscriptions = det.Subscriptions,
                    TimeUpdated = det.TimeUpdated,
                });
            }

            if (batch.Count > 0)
            {
                WorkshopMetaCacheStore.UpsertBatch(gameDir, managerDataDir, batch);
                InvalidateMetaCacheMemo();
            }
        }
        catch
        {
            // Non-fatal cache write guard
        }
    }

    private static void MergeCachedMetadataOntoItems(IEnumerable<WorkshopItemEntry>? items)
    {
        if (items == null)
        {
            return;
        }

        Dictionary<string, WorkshopCachedMetaEntry> cachedMap = LoadPersistedMetaCacheSafe();
        if (cachedMap.Count == 0)
        {
            return;
        }

        foreach (WorkshopItemEntry it in items)
        {
            if (!cachedMap.TryGetValue(it.PublishedFileIdString, out WorkshopCachedMetaEntry? meta))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(meta.Title) &&
                (string.IsNullOrWhiteSpace(it.Title) ||
                 it.Title.StartsWith("工坊模组 ", StringComparison.Ordinal) ||
                 it.Title.StartsWith("已订阅模组 ", StringComparison.Ordinal)))
            {
                it.Title = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(meta.Title);
            }

            if (!string.IsNullOrWhiteSpace(meta.Author) &&
                !IsNumericSteamId(meta.Author) &&
                SteamNativeApi.IsValidPersonaDisplayName(meta.Author) &&
                (string.IsNullOrWhiteSpace(it.Author) ||
                 IsNumericSteamId(it.Author) ||
                 string.Equals(it.Author, "Steam 创作者", StringComparison.Ordinal) ||
                 string.Equals(it.Author, "工坊创作者", StringComparison.Ordinal)))
            {
                it.Author = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(meta.Author);
            }

            if (meta.StarRating >= 1 && meta.StarRating <= 5 && it.StarRating <= 0)
            {
                it.StarRating = meta.StarRating;
            }
            if (it.TotalVotes < meta.TotalVotes)
            {
                it.TotalVotes = meta.TotalVotes;
            }
            if (it.Subscriptions <= 0 && meta.Subscriptions > 0)
            {
                it.Subscriptions = meta.Subscriptions;
            }
            if (it.TimeUpdated <= 0 && meta.TimeUpdated > 0)
            {
                it.TimeUpdated = meta.TimeUpdated;
            }
            if (string.IsNullOrWhiteSpace(it.PreviewUrl) && !string.IsNullOrWhiteSpace(meta.PreviewUrl))
            {
                it.PreviewUrl = meta.PreviewUrl;
            }
        }
    }

    private static bool IsNumericSteamId(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) && NumericSteamIdRegex.IsMatch(value!.Trim());
    }

    public void EnrichItemsWithLocalState(IEnumerable<WorkshopItemEntry>? items)
    {
        if (items == null)
        {
            return;
        }
        foreach (WorkshopItemEntry item in items)
        {
            EnrichSingleItemWithLocalState(item);
        }
    }

    public void EnrichSingleItemWithLocalState(WorkshopItemEntry item)
    {
        string idStr = item.PublishedFileIdString;
        if (string.IsNullOrEmpty(idStr))
        {
            return;
        }

        CatalogModEntry? localMod = FindMatchingLocalCatalogMod(idStr);
        string diskFolder = TryResolveLocalWorkshopFolder(idStr);

        bool nativeInstalled = false;
        bool nativeNeedsUpdate = false;
        uint nativeInstallTs = 0u;

        if (item.PublishedFileId > 0UL && SteamNativeApi.TryGetItemState(item.PublishedFileId, out uint stateFlags))
        {
            nativeInstalled = (stateFlags & (uint)SteamItemStateFlags.k_EItemStateInstalled) != 0;
            nativeNeedsUpdate = (stateFlags & (uint)SteamItemStateFlags.k_EItemStateNeedsUpdate) != 0;
            if (nativeInstalled &&
                SteamNativeApi.TryGetItemInstallInfo(item.PublishedFileId, out _, out string steamFolder, out nativeInstallTs))
            {
                if (string.IsNullOrEmpty(diskFolder) && !string.IsNullOrWhiteSpace(steamFolder))
                {
                    diskFolder = steamFolder;
                }
            }
        }

        if (localMod != null)
        {
            item.IsInstalledLocally = true;
            item.LocalModId = localMod.Id;
            item.LocalEnabled = InGameStateStore.Instance.GetEffectiveModEnabled(localMod);
            item.LocalCoverFile = localMod.CoverFile;
            if (!string.IsNullOrWhiteSpace(localMod.CategoryLabel))
            {
                item.CategoryLabel = localMod.CategoryLabel;
            }
        }
        else if (nativeInstalled || !string.IsNullOrEmpty(diskFolder))
        {
            item.IsInstalledLocally = true;
            item.LocalModId = idStr;
            item.LocalEnabled = !string.IsNullOrEmpty(diskFolder) &&
                                File.Exists(Path.Combine(diskFolder, "mod.json"));
            if (!string.IsNullOrEmpty(diskFolder))
            {
                item.LocalCoverFile = FindCoverInDirectory(diskFolder);
            }
        }
        else
        {
            item.IsInstalledLocally = false;
            item.LocalModId = "";
            item.LocalEnabled = false;
        }

        if (nativeNeedsUpdate)
        {
            item.HasRemoteUpdate = true;
        }
        else if (item.IsInstalledLocally && item.TimeUpdated > 0)
        {
            if (nativeInstallTs > 0 && item.TimeUpdated > nativeInstallTs + 60)
            {
                item.HasRemoteUpdate = true;
            }
            else if (!string.IsNullOrEmpty(diskFolder) && Directory.Exists(diskFolder))
            {
                try
                {
                    long localUnix = new DateTimeOffset(Directory.GetLastWriteTimeUtc(diskFolder)).ToUnixTimeSeconds();
                    item.HasRemoteUpdate = item.TimeUpdated > localUnix + 120;
                }
                catch
                {
                    item.HasRemoteUpdate = false;
                }
            }
        }
    }

    public CatalogModEntry? FindMatchingLocalCatalogMod(string workshopId)
    {
        if (string.IsNullOrWhiteSpace(workshopId))
        {
            return null;
        }

        try
        {
            List<CatalogModEntry> mods = InGameStateStore.Instance.Catalog.Mods;
            foreach (CatalogModEntry mod in mods)
            {
                if (string.Equals(mod.Id, workshopId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mod.Id, $"workshop:{workshopId}", StringComparison.OrdinalIgnoreCase))
                {
                    return mod;
                }
                if (!string.IsNullOrWhiteSpace(mod.SourcePath))
                {
                    string folderName = Path.GetFileName(mod.SourcePath.TrimEnd('\\', '/'));
                    if (string.Equals(folderName, workshopId, StringComparison.OrdinalIgnoreCase))
                    {
                        return mod;
                    }
                }
            }
        }
        catch
        {
            // Headless unit test fallback
        }
        return null;
    }

    public static void RescanNativeModRegistryInGame()
    {
        try
        {
            object? registryInstance = GetGameSingletonInstance("Game.Mod.ModRegistry");
            if (registryInstance != null)
            {
                SafeReflection.TryInvokeMethod(registryInstance, "Rescan");
            }

            Type? panelType = SafeReflection.FindType("Game.UgcWorkshopPanel", "Game");
            if (panelType != null)
            {
                MethodInfo? rescanStatic = panelType.GetMethod(
                    "RescanModSources",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                rescanStatic?.Invoke(null, null);
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[WorkshopService] RescanNativeModRegistryInGame soft-reflection skipped: {ex.Message}");
        }
    }

    public static void ForgetUnsubscribedItemInGame(ulong fileId)
    {
        try
        {
            object? registryInstance = GetGameSingletonInstance("Game.Mod.ModRegistry");
            if (registryInstance == null)
            {
                return;
            }

            Type regType = registryInstance.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            foreach (MethodInfo method in regType.GetMethods(flags))
            {
                if (!string.Equals(method.Name, "ForgetUnsubscribedItem", StringComparison.Ordinal))
                {
                    continue;
                }

                ParameterInfo[] pars = method.GetParameters();
                if (pars.Length != 1)
                {
                    continue;
                }

                Type pType = pars[0].ParameterType;
                object? arg = null;
                if (pType == typeof(ulong))
                {
                    arg = fileId;
                }
                else if (pType == typeof(long))
                {
                    arg = (long)fileId;
                }
                else if (pType == typeof(string))
                {
                    arg = fileId.ToString(CultureInfo.InvariantCulture);
                }
                else if (string.Equals(pType.FullName, "Steamworks.PublishedFileId_t", StringComparison.Ordinal))
                {
                    arg = Activator.CreateInstance(pType, fileId);
                }

                if (arg != null)
                {
                    method.Invoke(registryInstance, new[] { arg });
                    break;
                }
            }

            SafeReflection.TryInvokeMethod(registryInstance, "Rescan");
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[WorkshopService] ForgetUnsubscribedItemInGame soft-reflection skipped: {ex.Message}");
        }
    }

    private static object? GetGameSingletonInstance(string fullTypeName)
    {
        Type? targetType = SafeReflection.FindType(fullTypeName, "Game");
        if (targetType == null)
        {
            return null;
        }

        const BindingFlags staticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;

        Type? cursor = targetType;
        while (cursor != null && cursor != typeof(object))
        {
            PropertyInfo? prop = cursor.GetProperty("Instance", staticFlags);
            if (prop != null && prop.CanRead)
            {
                try
                {
                    object? val = prop.GetValue(null);
                    if (val != null) return val;
                }
                catch
                {
                    // Continue walking base hierarchy
                }
            }

            FieldInfo? field = cursor.GetField("Instance", staticFlags) ?? cursor.GetField("s_Instance", staticFlags);
            if (field != null)
            {
                try
                {
                    object? val = field.GetValue(null);
                    if (val != null) return val;
                }
                catch
                {
                    // Continue walking base hierarchy
                }
            }

            cursor = cursor.BaseType;
        }

        return null;
    }

    // ==================================================================
    // 8. Utility & Rules Helpers
    // ==================================================================

    private void EnsureRulesLoaded()
    {
        if (_rulesProbed)
        {
            return;
        }
        _rulesProbed = true;

        string managerRoot = "";
        string? configDir = null;
        string? gameRoot = null;
        try
        {
            managerRoot = InGameStateStore.Instance.Bridge.ManagerRoot ?? "";
            gameRoot = InGameStateStore.Instance.Bridge.GameDir;
        }
        catch
        {
            // Headless unit test environment
        }

        try
        {
            configDir = Paths.ConfigPath;
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                gameRoot = Paths.GameRootPath;
            }
        }
        catch
        {
            // BepInEx.Paths not initialized outside game host
        }

        string?[] candidates =
        {
            !string.IsNullOrWhiteSpace(managerRoot) ? Path.Combine(managerRoot, "rules", "rules.json") : null,
            !string.IsNullOrWhiteSpace(managerRoot) ? Path.Combine(managerRoot, "workshop_rules_db", "rules.json") : null,
            !string.IsNullOrWhiteSpace(gameRoot) ? Path.Combine(gameRoot!, "BepInEx", "cache", "FanChenModManager", "rules.json") : null,
            !string.IsNullOrWhiteSpace(configDir) ? Path.Combine(configDir!, "FanChenModManager.rules.json") : null,
        };

        foreach (string? path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root)
                {
                    continue;
                }

                var knownMap = new Dictionary<string, string>(BuiltinKnownWorkshopRules, StringComparer.Ordinal);
                if (root["known_mods"] is JsonObject kmObj)
                {
                    foreach (var kv in kmObj)
                    {
                        if (kv.Value is JsonObject modDef && modDef["workshop_ids"] is JsonArray wids)
                        {
                            foreach (JsonNode? widNode in wids)
                            {
                                string? wid = ReadJsonString(widNode);
                                if (!string.IsNullOrWhiteSpace(wid))
                                {
                                    knownMap[wid!.Trim()] = kv.Key;
                                }
                            }
                        }
                    }
                }

                var npcList = new List<string>(BuiltinNpcNames);
                if (root["npc_names"] is JsonObject npcObj)
                {
                    foreach (var kv in npcObj)
                    {
                        string? npcName = ReadJsonString(kv.Value);
                        if (!string.IsNullOrWhiteSpace(npcName) && !npcList.Contains(npcName!))
                        {
                            npcList.Add(npcName!);
                        }
                    }
                }

                _loadedRulesKnownMods = knownMap;
                _loadedRulesNpcNames = npcList;
                return;
            }
            catch
            {
                // Keep built-in rules fallback
            }
        }
    }

    private static string GetSafeWorkshopDir()
    {
        try
        {
            return InGameStateStore.Instance.Bridge.WorkshopDir ?? "";
        }
        catch
        {
            return "";
        }
    }

    private string TryResolveLocalWorkshopFolder(string workshopId)
    {
        if (string.IsNullOrWhiteSpace(workshopId))
        {
            return "";
        }

        string wsRoot = GetSafeWorkshopDir();
        if (!string.IsNullOrWhiteSpace(wsRoot))
        {
            string candidate = Path.Combine(wsRoot, workshopId);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return "";
    }

    private static string? FindCoverInDirectory(string dir)
    {
        string[] names = { "cover.png", "cover.jpg", "preview.png", "preview.jpg", "icon.png" };
        foreach (string name in names)
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p))
            {
                return p;
            }
        }
        return null;
    }

    private static bool TryExtractWorkshopFileId(CatalogModEntry mod, out ulong fileId)
    {
        string cleanId = mod.Id ?? "";
        if (cleanId.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase))
        {
            cleanId = cleanId["workshop:".Length..];
        }
        if (ulong.TryParse(cleanId, out fileId) && fileId > 100000UL)
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(mod.SourcePath))
        {
            string folder = Path.GetFileName(mod.SourcePath.TrimEnd('\\', '/'));
            if (ulong.TryParse(folder, out fileId) && fileId > 100000UL)
            {
                return true;
            }
        }
        fileId = 0UL;
        return false;
    }

    private static void ApplyDetailsToEntry(WorkshopItemEntry? entry, WorkshopItemDetails detail)
    {
        if (entry == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(detail.DescriptionText))
        {
            entry.FullDescriptionText = detail.DescriptionText;
            entry.FullDescriptionBbcode = detail.DescriptionBbcode;
            entry.HasFullDescription = true;
        }
        if (detail.FileSizeBytes > 0)
        {
            entry.FileSizeBytes = detail.FileSizeBytes;
        }
        if (detail.TimeUpdated > 0)
        {
            entry.TimeUpdated = detail.TimeUpdated;
        }
        if (detail.Subscriptions > 0)
        {
            entry.Subscriptions = detail.Subscriptions;
        }
        if (detail.Favorited > 0)
        {
            entry.Favorited = detail.Favorited;
        }
        if (detail.Views > 0)
        {
            entry.Views = detail.Views;
        }
        if (string.IsNullOrWhiteSpace(entry.PreviewUrl) && !string.IsNullOrWhiteSpace(detail.PreviewUrl))
        {
            entry.PreviewUrl = detail.PreviewUrl;
        }
    }

    private static WorkshopBrowseResult CloneBrowseResult(WorkshopBrowseResult src)
    {
        var copy = new WorkshopBrowseResult
        {
            Ok = src.Ok,
            ErrorMessage = src.ErrorMessage,
            Source = src.Source,
            Sort = src.Sort,
            Category = src.Category,
            SearchQuery = src.SearchQuery,
            Page = src.Page,
            TotalPages = src.TotalPages,
            TotalCount = src.TotalCount,
            Items = new List<WorkshopItemEntry>(src.Items.Count),
        };

        foreach (WorkshopItemEntry it in src.Items)
        {
            var clonedItem = new WorkshopItemEntry
            {
                PublishedFileId = it.PublishedFileId,
                PublishedFileIdString = it.PublishedFileIdString,
                Title = it.Title,
                Author = it.Author,
                CreatorSteamId = it.CreatorSteamId,
                CategoryLabel = it.CategoryLabel,
                KnownRuleId = it.KnownRuleId,
                ShortDescription = it.ShortDescription,
                FullDescriptionText = it.FullDescriptionText,
                FullDescriptionBbcode = it.FullDescriptionBbcode,
                HasFullDescription = it.HasFullDescription,
                PreviewUrl = it.PreviewUrl,
                FileSizeBytes = it.FileSizeBytes,
                TimeCreated = it.TimeCreated,
                TimeUpdated = it.TimeUpdated,
                Subscriptions = it.Subscriptions,
                LifetimeSubscriptions = it.LifetimeSubscriptions,
                Favorited = it.Favorited,
                LifetimeFavorited = it.LifetimeFavorited,
                Views = it.Views,
                NumComments = it.NumComments,
                StarRating = it.StarRating,
                TotalVotes = it.TotalVotes,
                Tags = new List<string>(it.Tags),
                IsInstalledLocally = it.IsInstalledLocally,
                LocalModId = it.LocalModId,
                LocalEnabled = it.LocalEnabled,
                HasRemoteUpdate = it.HasRemoteUpdate,
                LocalCoverFile = it.LocalCoverFile,
            };
            Instance.EnrichSingleItemWithLocalState(clonedItem);
            copy.Items.Add(clonedItem);
        }

        return copy;
    }

    private static void DeliverNativeBrowseResult(PendingNativeBrowseQuery query, WorkshopBrowseResult result)
    {
        try
        {
            query.OnCompleted?.Invoke(result);
        }
        catch
        {
            // Guard UI callback
        }
        query.Tcs?.TrySetResult(result);
    }

    private void SafeInvokeSubscriptionChanged(ulong fileId, bool isSubscribed, string message)
    {
        try
        {
            SubscriptionChanged?.Invoke(fileId, isSubscribed, message);
        }
        catch
        {
            // Guard UI listener
        }
    }

    private void EnqueueMainThread(Action action)
    {
        _mainThreadQueue.Enqueue(action);
    }

    private static float GetSafeUnscaledTime()
    {
        try
        {
            return Time.unscaledTime;
        }
        catch
        {
            return (float)(Environment.TickCount64 / 1000.0);
        }
    }

    private static bool ContainsAnyKeyword(string haystack, string[] keywords)
    {
        if (string.IsNullOrEmpty(haystack))
        {
            return false;
        }
        foreach (string kw in keywords)
        {
            if (haystack.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string TruncateSingleParagraph(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        string singleLine = Regex.Replace(text, @"\s+", " ").Trim();
        if (singleLine.Length <= maxChars)
        {
            return singleLine;
        }
        return singleLine[..maxChars].TrimEnd() + "...";
    }

    private static List<string> ParseTagsList(JsonNode? tagsNode)
    {
        var list = new List<string>();
        if (tagsNode is not JsonArray arr)
        {
            return list;
        }

        foreach (JsonNode? elem in arr)
        {
            string? tagVal = null;
            if (elem is JsonObject tObj)
            {
                tagVal = ReadJsonString(tObj["tag"]) ?? ReadJsonString(tObj["display_name"]);
            }
            else
            {
                tagVal = ReadJsonString(elem);
            }

            if (!string.IsNullOrWhiteSpace(tagVal))
            {
                list.Add(tagVal!.Trim());
            }
        }

        return list;
    }

    private static string? ReadJsonString(JsonNode? node)
    {
        if (node == null)
        {
            return null;
        }
        if (node is JsonValue val)
        {
            if (val.TryGetValue<string>(out string? s))
            {
                return s;
            }
            return val.ToString();
        }
        return node.ToString();
    }

    private static long ReadJsonInt64(JsonNode? node, long fallback)
    {
        if (node == null)
        {
            return fallback;
        }
        if (node is JsonValue val)
        {
            if (val.TryGetValue<long>(out long l))
            {
                return l;
            }
            if (val.TryGetValue<ulong>(out ulong ul))
            {
                return ul <= (ulong)long.MaxValue ? (long)ul : long.MaxValue;
            }
            if (val.TryGetValue<int>(out int i))
            {
                return i;
            }
            if (val.TryGetValue<double>(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                return (long)d;
            }
            if (val.TryGetValue<string>(out string? str) &&
                long.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                return parsed;
            }
        }
        string raw = node.ToString().Trim();
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fallbackParsed)
            ? fallbackParsed
            : fallback;
    }

    private static bool ReadJsonBool(JsonNode? node, bool fallback)
    {
        if (node == null)
        {
            return fallback;
        }
        if (node is JsonValue val)
        {
            if (val.TryGetValue<bool>(out bool b))
            {
                return b;
            }
            if (val.TryGetValue<int>(out int i))
            {
                return i != 0;
            }
            if (val.TryGetValue<string>(out string? s) && bool.TryParse(s, out bool parsed))
            {
                return parsed;
            }
        }
        return fallback;
    }
}
