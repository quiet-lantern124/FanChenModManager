using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BepInEx;
using FanChenModManager.InGame.Hooks;
using FanChenModManager.InGame.Models;
using FanChenModManager.Shared;
using UnityEngine;

namespace FanChenModManager.InGame.Services;

/// <summary>
/// In-Game Steam Workshop Browse, Search, Category/Heat/Star Sorting, BBCode Detail Service,
/// 0ms Warmup Prefetch &amp; Persistent Metadata Cache Sync, and Zero-Crash steam_api64.dll
/// 1-Click Subscribe / Download / Progress / Unsubscribe Engine.
///
/// Dual-Active Query Pipeline:
///   1) Desktop cache proxy (:18760/api/workshop/browse, 1.5s fast timeout if online)
///   2) Direct C# HttpClient Steam React SSR (#valve-ssr-data JSON, 6s timeout, system proxy aware)
///   3) Seamless native SteamNativeApi (ISteamUGC CreateQueryAllUGCRequestPage + TickUpdate polling)
/// </summary>
public sealed class SteamWorkshopService
{
    private const string SteamBrowseBaseUrl =
        "https://steamcommunity.com/workshop/browse/?appid=4209920&section=readytouseitems&l=schinese";

    private const string SteamPublishedFileDetailsUrl =
        "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    private const double BrowseCacheTtlSeconds = 180.0;
    private const float DownloadPollIntervalSeconds = 0.15f;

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

    // Built-in known Workshop IDs from rules.json (augmented dynamically if rules.json exists on disk)
    private static readonly Dictionary<string, string> BuiltinKnownWorkshopRules = new(StringComparer.Ordinal)
    {
        ["3817030666"] = "A1IndexTTSMod",
        ["3821078180"] = "BuWenFanChen",
        ["3837637669"] = "YanLing",
        ["3841847580"] = "FanChenSuite",
        ["3849124280"] = "WorldApartTrainer",
    };

    // Built-in 37 NPC names from rules.json for deterministic Tier-4 appearance classification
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

    private readonly Lazy<HttpClient> _lazyHttpClient;
    private HttpClient Http => _lazyHttpClient.Value;
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private readonly ConcurrentDictionary<string, CachedBrowsePage> _browseCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, WorkshopItemDetails> _detailsCache = new();

    // Background warmup & next-page prefetch throttling
    private readonly SemaphoreSlim _prefetchConcurrency = new(2, 2);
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

    private Dictionary<string, string>? _loadedRulesKnownMods;
    private List<string>? _loadedRulesNpcNames;
    private bool _rulesProbed;

    private int _browseRequestSeq;
    private float _lastDownloadPollTime;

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

    public IReadOnlyCollection<ulong> ActiveDownloadFileIds => _activeDownloads;

    public void ClearCaches()
    {
        _browseCache.Clear();
        _detailsCache.Clear();
        Interlocked.Exchange(ref _warmupStarted, 0);
    }

    // ==================================================================
    // 1. 0ms Warmup Prefetch & Main-Thread Browse / Details Entry Points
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
    /// Launches an asynchronous Workshop browse/search query (0ms cache / &lt;10ms local Subscribed fast-path
    /// -> Desktop proxy -> Direct HTTP SSR -> Native ISteamUGC fallback) and delivers <paramref name="onCompleted"/>
    /// strictly on the Unity main thread inside TickUpdate().
    /// </summary>
    public int RequestBrowse(WorkshopQueryOptions? options, Action<WorkshopBrowseResult> onCompleted)
    {
        WorkshopQueryOptions norm = (options ?? new WorkshopQueryOptions()).CloneNormalized();
        int requestId = Interlocked.Increment(ref _browseRequestSeq);

        // Fast-path A (<10ms synchronous): Local "Subscribed" filter NEVER blocks on HTTP!
        if (norm.Category == WorkshopCategoryFilter.Subscribed)
        {
            WorkshopBrowseResult fastSub = BuildSubscribedBrowseResultFast(norm, out List<ulong> missingIds);
            if (missingIds.Count > 0 || norm.ForceRefresh)
            {
                TriggerBackgroundSubscribedMetadataRefresh(missingIds, norm.ForceRefresh);
            }
            EnqueueMainThread(() => onCompleted(fastSub));
            return requestId;
        }

        // Fast-path B (0ms memory hit): Immediate _browseCache check before spawning any Task.Run!
        if (!norm.ForceRefresh && TryGetFreshCachedPage(norm, out WorkshopBrowseResult? instantCached) && instantCached != null)
        {
            if (string.IsNullOrWhiteSpace(norm.SearchQuery) && instantCached.HasNextPage)
            {
                TriggerSilentPagePrefetch(norm.Category, norm.Sort, instantCached.Page + 1, norm.TrendDays);
            }
            EnqueueMainThread(() =>
            {
                EnrichItemsWithLocalState(instantCached.Items);
                onCompleted(instantCached);
            });
            return requestId;
        }

        Task.Run(async () =>
        {
            WorkshopBrowseResult? httpResult = await FetchBrowseOverHttpAsync(norm, allowNextPagePrefetch: true).ConfigureAwait(false);
            if (httpResult != null)
            {
                EnqueueMainThread(() =>
                {
                    EnrichItemsWithLocalState(httpResult.Items);
                    onCompleted(httpResult);
                });
                return;
            }

            // HTTP channels timed out or were blocked: seamlessly fall back to native ISteamUGC on main thread
            EnqueueMainThread(() =>
            {
                StartNativeBrowseFallbackOnMainThread(requestId, norm, onCompleted, tcs: null);
            });
        });

        return requestId;
    }

    /// <summary>
    /// Task-based async browse API (returns in 0ms on cache hit and &lt;10ms on Subscribed view).
    /// </summary>
    public async Task<WorkshopBrowseResult> BrowseAsync(WorkshopQueryOptions? options, CancellationToken ct = default)
    {
        WorkshopQueryOptions norm = (options ?? new WorkshopQueryOptions()).CloneNormalized();

        if (norm.Category == WorkshopCategoryFilter.Subscribed)
        {
            WorkshopBrowseResult fastSub = BuildSubscribedBrowseResultFast(norm, out List<ulong> missingIds);
            if (missingIds.Count > 0 || norm.ForceRefresh)
            {
                TriggerBackgroundSubscribedMetadataRefresh(missingIds, norm.ForceRefresh);
            }
            return fastSub;
        }

        if (!norm.ForceRefresh && TryGetFreshCachedPage(norm, out WorkshopBrowseResult? cachedHit) && cachedHit != null)
        {
            if (string.IsNullOrWhiteSpace(norm.SearchQuery) && cachedHit.HasNextPage)
            {
                TriggerSilentPagePrefetch(norm.Category, norm.Sort, cachedHit.Page + 1, norm.TrendDays);
            }
            return cachedHit;
        }

        WorkshopBrowseResult? httpResult = await FetchBrowseOverHttpAsync(norm, allowNextPagePrefetch: true, ct).ConfigureAwait(false);
        if (httpResult != null)
        {
            return httpResult;
        }

        var tcs = new TaskCompletionSource<WorkshopBrowseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reqId = Interlocked.Increment(ref _browseRequestSeq);
        EnqueueMainThread(() =>
        {
            StartNativeBrowseFallbackOnMainThread(reqId, norm, onCompleted: null, tcs: tcs);
        });

        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Lazily fetches full BBCode-cleaned description &amp; fresh statistics for a Workshop item,
    /// invoking <paramref name="onCompleted"/> strictly on the Unity main thread inside TickUpdate().
    /// Automatically updates <paramref name="targetEntry"/> in place if provided.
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

            // Fallback to native ISteamUGC details request on main thread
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
    // 2. 1-Click Subscribe / Download / Live Progress / Unsubscribe / Overlay
    // ==================================================================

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
        SteamNativeApi.TryDownloadItem(fileId, highPriority: true);

        _activeDownloads.Add(fileId);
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

        message = "已发起一键订阅并启动高速下载";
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

        bool started = SteamNativeApi.TryDownloadItem(fileId, highPriority: true);
        _activeDownloads.Add(fileId);
        message = started ? "已请求 Steam 优先下载或更新模组文件" : "该模组已是最新状态";
        return started;
    }

    public bool UnsubscribeItem(ulong fileId) => UnsubscribeItem(fileId, out _);

    public bool UnsubscribeItem(ulong fileId, out string message)
    {
        if (fileId == 0UL)
        {
            message = "无效的创意工坊编号";
            return false;
        }

        _activeDownloads.Remove(fileId);
        _pendingSubscribeIds.Remove(fileId);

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

        // Notify native Game.Mod.ModRegistry immediately via SafeReflection
        ForgetUnsubscribedItemInGame(fileId);

        // If this Workshop item is also deployed as a BepInEx plugin locally (including bepinex_payload), queue disable for next restart
        string idStr = fileId.ToString(CultureInfo.InvariantCulture);
        CatalogModEntry? localMod = FindMatchingLocalCatalogMod(idStr);
        if (localMod != null && InGameStateStore.Instance.GetEffectiveModEnabled(localMod))
        {
            InGameStateStore.Instance.SetModEnabledPending(localMod, false);
        }

        if (!nativeOk)
        {
            InGameStateStore.OpenUrlOrFile($"steam://url/CommunityFilePage/{fileId}");
            message = "已标记停用并打开 Steam 工坊页面确认取消订阅";
            return false;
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

        if (SteamNativeApi.TryGetItemState(fileId, out uint flags))
        {
            bool subscribed = (flags & (uint)SteamItemStateFlags.k_EItemStateSubscribed) != 0 ||
                              _pendingSubscribeIds.Contains(fileId);
            bool installed = (flags & (uint)SteamItemStateFlags.k_EItemStateInstalled) != 0;
            bool needsUpdate = (flags & (uint)SteamItemStateFlags.k_EItemStateNeedsUpdate) != 0;
            bool downloading = (flags & (uint)SteamItemStateFlags.k_EItemStateDownloading) != 0;
            bool downloadPending = (flags & (uint)SteamItemStateFlags.k_EItemStateDownloadPending) != 0;

            ulong downloadedBytes = 0UL;
            ulong totalBytes = 0UL;
            float progress01 = 0f;
            string installFolder = "";
            uint installTs = 0u;

            if (downloading || downloadPending || (needsUpdate && _activeDownloads.Contains(fileId)))
            {
                if (SteamNativeApi.TryGetItemDownloadInfo(fileId, out downloadedBytes, out totalBytes) &&
                    totalBytes > 0UL)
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
            else if (downloadPending || (_pendingSubscribeIds.Contains(fileId) && !installed))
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
            }
            else if (subscribed)
            {
                kind = WorkshopLiveStateKind.Pending;
            }
            else
            {
                kind = WorkshopLiveStateKind.NotSubscribed;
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

        // Offline / non-Steam fallback: check local catalog & workshop folder on disk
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
    // 3. TickUpdate() Main-Thread Zero-Delegate Polling Engine
    // ==================================================================

    /// <summary>
    /// Must be called every frame inside ModManagerModalHost.Update() on the Unity main thread.
    /// Drains background HTTP continuations, polls SteamAPICall_t handles (1313, 1315, 3401)
    /// without IL2CPP generic delegates, and detects download completion to rescan ModRegistry.
    /// </summary>
    public void TickUpdate()
    {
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

        // 2) Poll Subscribe (1313) & Unsubscribe (1315) SteamAPICall_t handles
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
                        SteamNativeApi.TryDownloadItem(op.PublishedFileId, highPriority: true);
                        _activeDownloads.Add(op.PublishedFileId);
                        SafeInvokeSubscriptionChanged(op.PublishedFileId, true, "已订阅成功，正在下载创意工坊内容");
                    }
                    else
                    {
                        _activeDownloads.Remove(op.PublishedFileId);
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

        // 3) Poll Native Browse Queries (3401)
        if (_pendingNativeBrowseQueries.Count > 0)
        {
            for (int i = _pendingNativeBrowseQueries.Count - 1; i >= 0; i--)
            {
                PendingNativeBrowseQuery q = _pendingNativeBrowseQueries[i];
                if (now - q.StartedAtRealtime > 18f)
                {
                    _pendingNativeBrowseQueries.RemoveAt(i);
                    SteamNativeApi.TryReleaseQueryHandle(q.QueryHandle);
                    DeliverNativeBrowseResult(
                        q,
                        WorkshopBrowseResult.Failure(q.Options, "创意工坊查询超时，请检查 Steam 网络连接后重试"));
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
                    DeliverNativeBrowseResult(
                        q,
                        WorkshopBrowseResult.Failure(q.Options, "无法读取 Steam 原生创意工坊响应"));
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
                    DeliverNativeBrowseResult(
                        q,
                        WorkshopBrowseResult.Failure(q.Options, $"Steam 创意工坊返回错误码 ({completion.Result})"));
                    continue;
                }

                List<NativeSteamUgcItemRecord> records =
                    SteamNativeApi.ExtractQueryRecordsAndRelease(handleToRead, completion.NumResultsReturned);

                WorkshopBrowseResult built = BuildBrowseResultFromNativeRecords(
                    records,
                    completion.TotalMatchingResults,
                    q.Options);

                _browseCache[q.Options.BuildCacheKey()] = new CachedBrowsePage
                {
                    Result = built,
                    CachedAtUtc = DateTimeOffset.UtcNow,
                };

                DeliverNativeBrowseResult(q, built);
            }
        }

        // 4) Poll Native Details Queries (3401)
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

        // 5) Poll Active Download Progress & Transition to Installed (every 0.15s)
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
                foreach (ulong completedId in finishedNow)
                {
                    _activeDownloads.Remove(completedId);
                    WorkshopLiveItemStatus finalStatus = GetLiveItemStatus(completedId);
                    string folder = !string.IsNullOrWhiteSpace(finalStatus.InstallFolder)
                        ? finalStatus.InstallFolder
                        : TryResolveLocalWorkshopFolder(completedId.ToString(CultureInfo.InvariantCulture));

                    // Rescan native WorldApart ModRegistry so character appearance packs appear immediately!
                    RescanNativeModRegistryInGame();

                    // Refresh InGameStateStore catalog so newly downloaded Workshop mods (including bepinex_payload) register immediately!
                    try
                    {
                        InGameStateStore.Instance.ReloadAll();
                    }
                    catch
                    {
                        // Ignore reload race
                    }

                    try
                    {
                        ItemDownloadCompleted?.Invoke(completedId, folder);
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"[WorkshopService] ItemDownloadCompleted handler error: {ex.Message}");
                    }
                }
            }
        }
    }

    // ==================================================================
    // 4. Trap A & B: #valve-ssr-data Parser, BBCode Cleaner, & 4-Tier Classifier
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
            int totalPages = (int)Math.Max(1L, ReadJsonInt64(browseDataObj["total_pages"], 1L));
            int totalCount = (int)Math.Max(0L, ReadJsonInt64(browseDataObj["total_count"], 0L));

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

        // Remove embedded YouTube previews and inline raw BBCode image URLs
        text = BbcodeStripBlockRegex.Replace(text, "");

        // Format [h1]..[h3] into clean Chinese bracketed headings
        text = BbcodeHeadingRegex.Replace(text, m =>
        {
            string inner = (m.Groups[2].Value ?? "").Trim();
            return string.IsNullOrEmpty(inner) ? "\n" : $"\n【{inner}】\n";
        });

        // Format [url=...]label[/url]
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

        // Convert [*] list markers to clean middle-dot bullets and [hr] dividers
        text = Regex.Replace(text, @"\[\*\]\s*", "\n\u00B7 ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\[hr\]\s*(?:\[/hr\])?", "\n------------------------\n", RegexOptions.IgnoreCase);

        // Strip remaining formatting tags (preserves non-BBCode config sections like [SpeechInput])
        text = BbcodeGenericTagRegex.Replace(text, "");

        // Deep Unicode font sanitization (surrogate emojis, enclosed numbers, PUA, dingbats/arrows)
        text = WorkshopFormatting.SanitizeExternalUgcText(text);

        // Normalize excessive blank lines
        text = MultiBlankLinesRegex.Replace(text, "\n\n");
        return text.Trim();
    }

    /// <summary>
    /// Delegates to <see cref="WorkshopFormatting.SanitizeExternalUgcText"/> so all existing UI call sites
    /// automatically get emoji surrogate, enclosed number, variation selector, PUA, and symbol sanitization.
    /// </summary>
    public static string SanitizeForInGameFont(string? input)
    {
        return WorkshopFormatting.SanitizeExternalUgcText(input);
    }

    /// <summary>
    /// Unified 4-tier deterministic classifier matching docs/STEAM_WORKSHOP_SPEC.md Section 5:
    /// Tier 1: Local installed catalog / disk override
    /// Tier 2: rules.json known_mods exact workshop_ids hit
    /// Tier 3: Official Steam Workshop tags (avatar / dual / flying) without strong code-mod title terms
    /// Tier 4: Title &amp; short description heuristic keywords + 37 NPC true names
    /// </summary>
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
    // 5. Prefetch, Cache, & Dual-Active HTTP / Fast-Subscribed Pipeline
    // ==================================================================

    private bool TryGetFreshCachedPage(WorkshopQueryOptions options, out WorkshopBrowseResult? result)
    {
        result = null;
        string key = options.BuildCacheKey();
        if (_browseCache.TryGetValue(key, out CachedBrowsePage? cached) &&
            (DateTimeOffset.UtcNow - cached.CachedAtUtc).TotalSeconds <= BrowseCacheTtlSeconds)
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
            (DateTimeOffset.UtcNow - existing.CachedAtUtc).TotalSeconds <= BrowseCacheTtlSeconds)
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
                    (DateTimeOffset.UtcNow - doubleCheck.CachedAtUtc).TotalSeconds <= BrowseCacheTtlSeconds)
                {
                    return;
                }
                await FetchBrowseOverHttpAsync(opts, allowNextPagePrefetch: false).ConfigureAwait(false);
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
                    CachedAtUtc = DateTimeOffset.UtcNow,
                };
                if (allowNextPagePrefetch && string.IsNullOrWhiteSpace(options.SearchQuery) && desktopRes.HasNextPage)
                {
                    TriggerSilentPagePrefetch(options.Category, options.Sort, desktopRes.Page + 1, options.TrendDays);
                }
                return CloneBrowseResult(desktopRes);
            }
        }

        // Channel 2: Direct C# HttpClient Steam SSR JSON (6s timeout, system proxy inherited automatically)
        WorkshopBrowseResult? directSsr = await TryFetchDirectSteamSsrAsync(options, ct).ConfigureAwait(false);
        if (directSsr is { Ok: true })
        {
            PersistItemsToMetaCacheStore(directSsr.Items);
            MergeCachedMetadataOntoItems(directSsr.Items);
            _browseCache[cacheKey] = new CachedBrowsePage
            {
                Result = directSsr,
                CachedAtUtc = DateTimeOffset.UtcNow,
            };
            if (allowNextPagePrefetch && string.IsNullOrWhiteSpace(options.SearchQuery) && directSsr.HasNextPage)
            {
                TriggerSilentPagePrefetch(options.Category, options.Sort, directSsr.Page + 1, options.TrendDays);
            }
            return CloneBrowseResult(directSsr);
        }

        // Return null so caller seamlessly falls back to Channel 3 (Native SteamNativeApi ISteamUGC)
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
        try
        {
            string primaryUrl = BuildSteamSsrUrl(options, overrideSort: null);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            cts.CancelAfter(6000);

            // For MostSubscribed Page 1 without search query, concurrently fetch toprated so all-time 35k+ mods never hide behind 365-day trend
            Task<string?> primaryTask = FetchHtmlStringSafeAsync(primaryUrl, cts.Token);
            Task<string?>? topRatedTask = null;
            if (options.Sort == WorkshopSortMode.MostSubscribed &&
                options.Page == 1 &&
                string.IsNullOrWhiteSpace(options.SearchQuery))
            {
                string topUrl = BuildSteamSsrUrl(options, overrideSort: WorkshopSortMode.TopRated);
                topRatedTask = FetchHtmlStringSafeAsync(topUrl, cts.Token);
            }

            string? html = await primaryTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html))
            {
                return null;
            }

            WorkshopBrowseResult parsed = ParseValveSsrHtml(html!, options);
            if (!parsed.Ok)
            {
                return null;
            }

            if (topRatedTask != null)
            {
                string? topHtml = await topRatedTask.ConfigureAwait(false);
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
                            .Take(30)
                            .ToList();
                        parsed.TotalCount = Math.Max(parsed.TotalCount, topParsed.TotalCount);
                        parsed.TotalPages = Math.Max(parsed.TotalPages, topParsed.TotalPages);
                    }
                }
            }

            EnrichItemsWithLocalState(parsed.Items);
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> FetchHtmlStringSafeAsync(string url, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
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
    /// Builds the "Subscribed" Workshop view synchronously in &lt;10ms using GetSubscribedItems() +
    /// local Workshop directory listing + WorkshopMetaCacheStore + _detailsCache, zero HTTP blocking!
    /// Returns any IDs still missing cached title/preview in <paramref name="missingMetadataIds"/>.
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
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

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
                    : (!string.IsNullOrWhiteSpace(meta?.Author)
                        ? meta!.Author
                        : (!string.IsNullOrWhiteSpace(det?.CreatorSteamId) ? det!.CreatorSteamId : "工坊创作者")));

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
                Author = string.IsNullOrWhiteSpace(author) ? "工坊创作者" : author,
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

        const int pageSize = 30;
        int totalCount = entries.Count;
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        int clampedPage = Math.Clamp(options.Page, 1, totalPages);
        List<WorkshopItemEntry> paged = entries.Skip((clampedPage - 1) * pageSize).Take(pageSize).ToList();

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

                DateTimeOffset stamp = DateTimeOffset.UtcNow;
                foreach (ulong fid in targetIds)
                {
                    _subscribedRefreshAttemptedAt[fid] = stamp;
                }

                bool anyUpdated = false;
                for (int offset = 0; offset < targetIds.Count; offset += 50)
                {
                    ulong[] chunk = targetIds.Skip(offset).Take(50).ToArray();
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
                // Fall through to direct Steam API
            }
        }

        // Fast path 2: Direct POST https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/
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
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return TryParseDesktopOrSteamDetailsJson(json);
        }
        catch
        {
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

            // Shape A: Steam official response.publishedfiledetails[]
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

            // Shape B: Desktop /api/workshop/details (either items/details array or details dict keyed by fileId)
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
            : (!string.IsNullOrWhiteSpace(creatorId) ? creatorId : "Steam 创作者");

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

    private void StartNativeBrowseFallbackOnMainThread(
        int requestId,
        WorkshopQueryOptions options,
        Action<WorkshopBrowseResult>? onCompleted,
        TaskCompletionSource<WorkshopBrowseResult>? tcs)
    {
        if (!SteamNativeApi.IsSteamAvailable())
        {
            var err = WorkshopBrowseResult.Failure(
                options,
                "无法连接 Steam 创意工坊页面，且当前未处于有效 Steam 游戏会话中");
            onCompleted?.Invoke(err);
            tcs?.TrySetResult(err);
            return;
        }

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

        bool started = SteamNativeApi.TryStartBrowseQuery(
            queryType,
            (uint)Math.Max(1, options.Page),
            options.SearchQuery,
            (uint)Math.Max(1, options.TrendDays),
            reqTags,
            exclTags,
            out ulong queryHandle,
            out ulong apiCallHandle);

        if (!started)
        {
            var err = WorkshopBrowseResult.Failure(options, "发起 Steam 原生创意工坊查询失败");
            onCompleted?.Invoke(err);
            tcs?.TrySetResult(err);
            return;
        }

        _pendingNativeBrowseQueries.Add(new PendingNativeBrowseQuery
        {
            RequestId = requestId,
            Options = options,
            QueryHandle = queryHandle,
            ApiCallHandle = apiCallHandle,
            OnCompleted = onCompleted,
            Tcs = tcs,
            StartedAtRealtime = GetSafeUnscaledTime(),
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

    private WorkshopBrowseResult BuildBrowseResultFromNativeRecords(
        List<NativeSteamUgcItemRecord> records,
        uint totalMatching,
        WorkshopQueryOptions options)
    {
        var items = new List<WorkshopItemEntry>(records.Count);
        foreach (NativeSteamUgcItemRecord rec in records)
        {
            string idStr = rec.PublishedFileId.ToString(CultureInfo.InvariantCulture);
            List<string> tags = string.IsNullOrWhiteSpace(rec.TagsCommaSeparated)
                ? new List<string>()
                : rec.TagsCommaSeparated
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();

            string cleanTitle = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(rec.Title);
            string cleanDesc = StripSteamBbcode(rec.Description);
            string categoryLabel = ClassifyWorkshopItem(idStr, cleanTitle, cleanDesc, tags, out string? ruleId);

            long totalVotes = (long)rec.VotesUp + rec.VotesDown;
            int starRating = -1;
            if (totalVotes > 0 && rec.Score > 0.05f)
            {
                starRating = Math.Clamp((int)Math.Round(rec.Score * 5f), 1, 5);
            }

            long subs = rec.NumSubscriptions > 0 ? (long)rec.NumSubscriptions : (long)rec.NumUniqueSubscriptions;

            var entry = new WorkshopItemEntry
            {
                PublishedFileId = rec.PublishedFileId,
                PublishedFileIdString = idStr,
                Title = string.IsNullOrWhiteSpace(cleanTitle) ? $"工坊模组 {idStr}" : cleanTitle,
                Author = rec.CreatorSteamId > 0 ? rec.CreatorSteamId.ToString(CultureInfo.InvariantCulture) : "Steam 创作者",
                CreatorSteamId = rec.CreatorSteamId > 0 ? rec.CreatorSteamId.ToString(CultureInfo.InvariantCulture) : "",
                CategoryLabel = categoryLabel,
                KnownRuleId = ruleId,
                ShortDescription = TruncateSingleParagraph(cleanDesc, 180),
                FullDescriptionText = cleanDesc,
                FullDescriptionBbcode = rec.Description,
                HasFullDescription = !string.IsNullOrWhiteSpace(cleanDesc),
                PreviewUrl = rec.PreviewUrl,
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

        PersistItemsToMetaCacheStore(items);
        MergeCachedMetadataOntoItems(items);
        EnrichItemsWithLocalState(items);

        // Native ISteamUGC pages hold up to 50 entries per page
        int totalCount = (int)Math.Max((uint)items.Count, totalMatching);
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / 50.0));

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
    // 6. Persistent WorkshopMetaCacheStore Sync & Local Catalog Enrichment
    // ==================================================================

    private static (string? GameDir, string? ManagerDataDir) GetMetaCacheDirsSafe()
    {
        string? gameDir = null;
        string? managerDataDir = null;
        try
        {
            BridgeConfig bridge = InGameStateStore.Instance.Bridge;
            gameDir = string.IsNullOrWhiteSpace(bridge.GameDir) ? null : bridge.GameDir;
            managerDataDir = string.IsNullOrWhiteSpace(bridge.ManagerDataDir) ? null : bridge.ManagerDataDir;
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

    private static Dictionary<string, WorkshopCachedMetaEntry> LoadPersistedMetaCacheSafe()
    {
        try
        {
            var (gameDir, managerDataDir) = GetMetaCacheDirsSafe();
            return WorkshopMetaCacheStore.LoadMerged(gameDir, managerDataDir);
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

            // Restore cached author nickname over numeric SteamID64 or generic placeholder
            if (!string.IsNullOrWhiteSpace(meta.Author) &&
                !IsNumericSteamId(meta.Author) &&
                (string.IsNullOrWhiteSpace(it.Author) ||
                 IsNumericSteamId(it.Author) ||
                 string.Equals(it.Author, "Steam 创作者", StringComparison.Ordinal) ||
                 string.Equals(it.Author, "工坊创作者", StringComparison.Ordinal)))
            {
                it.Author = WorkshopFormatting.SanitizeSingleLineTitleOrAuthor(meta.Author);
            }

            if (it.StarRating <= 0 && meta.StarRating >= 1 && meta.StarRating <= 5)
            {
                it.StarRating = meta.StarRating;
            }
            if (it.TotalVotes <= 0 && meta.TotalVotes > 0)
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
    // 7. Utility & Rules Helpers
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
