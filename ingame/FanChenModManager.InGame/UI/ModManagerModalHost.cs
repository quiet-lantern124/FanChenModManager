using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using BepInEx;
using BepInEx.Unity.IL2CPP.Configuration;
using FanChenModManager.InGame.Dev;
using FanChenModManager.InGame.Hooks;
using FanChenModManager.InGame.Models;
using FanChenModManager.InGame.Services;
using FanChenModManager.Shared;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace FanChenModManager.InGame.UI;

/// <summary>
/// v1.4.2 Flagship In-Game Mod Manager UI Host:
/// Authentic 《不问凡尘》 Left-Sidebar 7-Section Keep-Alive Workspace (172px fixed rail + spacious content area),
/// Native Live ModRegistry Zero-Restart Avatar &amp; UGC Control, Live AI Hot Reload,
/// One-Click Workshop Batch Update Check, Runtime Harmony Hook Collision Audit, and Honest Non-Deployable Mod Guidance.
/// Zero special Unicode dingbat glyphs; strict zero-stretch LayoutElement constraints on every control.
/// </summary>
public sealed class ModManagerModalHost : MonoBehaviour
{
    private static GameObject? _hostGo;
    private static ModManagerModalHost? _instance;

    private Canvas? _canvas;
    private GraphicRaycaster? _graphicRaycaster;
    private CanvasScaler? _scaler;

    public static volatile bool IsModalOpenFast;
    private static bool _legacyInputDisabled;
    public static int LegacyInputExceptionCount { get; private set; }

    // Cached toggle hotkey (0 per-frame LINQ allocations)
    private string _cachedToggleShortcutRaw = "";
    private KeyCode _cachedToggleMainKey = KeyCode.F9;
    private KeyCode[] _cachedToggleModifiers = Array.Empty<KeyCode>();

    // L2 fallback corner pill & non-blocking Interop-Rebuilt top notice banner (6s auto fade-out)
    private GameObject? _l2PillGo;
    private TextMeshProUGUI? _l2PillLabel;
    private bool _l2PillDirty = true;
    private float _nextL2PillCheckTime;
    private string _lastL2PillText = "";
    private bool _mainMenuEventSubscribed;
    private GameObject? _interopNoticeBannerGo;
    private CanvasGroup? _interopNoticeCanvasGroup;
    private TextMeshProUGUI? _interopNoticeLabel;
    private bool _interopNoticeChecked;
    private float _interopNoticeExpireUnscaledTime;
    private float _hostAwakeUnscaledTime;

    // Unsubscribed self-awareness banner (gentle dismissible amber strip under HeaderBar)
    private GameObject? _selfUnsubBannerGo;
    private bool _dismissedSelfUnsubBanner;

    // Performance self-test telemetry (zero overhead when DevVisualSelfTestDriver is dormant)
    internal struct UpdateBreakdownMetrics
    {
        public int SampleFrames;
        public double AvgTotalUs;
        public double MaxSingleFrameUs;
        public double AvgSteamTickUs;
        public double AvgThumbTickUs;
        public double AvgUiQueueUs;
        public double AvgInputUs;
        public double AvgTimersUs;
        public double AvgMotionUs;
        public double AvgSyncCanvasUs;
    }

    internal struct OpenModalBreakdownMetrics
    {
        public double TotalMs;
        public double EnsureCanvasMs;
        public double WarmupMs;
        public double BannerMs;
        public double RefreshViewMs;
        public double ReloadAsyncMs;
    }

    internal struct FirstOpenRefreshBreakdownMetrics
    {
        public bool Captured;
        public double ChromeMs;
        public double DownloadIndMs;
        public double ContractsMs;
        public double UpdatableIdsMs;
        public double CardsMs;
        public double InspectorMs;
        public double LayoutMs;
    }

    private OpenModalBreakdownMetrics _lastOpenBreakdown;
    private FirstOpenRefreshBreakdownMetrics _firstOpenRefreshBreakdown;
    private bool _profilingFirstOpenRefresh;
    private bool _samplingIdleUpdate;
    private int _idleUpdateSampleCount;
    private double _idleUpdateTotalUs;
    private double _idleUpdateMaxFrameUs;
    private double _idleSteamTickTotalUs;
    private double _idleThumbTickTotalUs;
    private double _idleUiQueueTotalUs;
    private double _idleInputTotalUs;
    private double _idleTimersTotalUs;
    private double _idleMotionTotalUs;
    private double _idleSyncCanvasTotalUs;

    // Modal root, draggable header state, CanvasGroups for fluid motion, & chrome
    private GameObject? _modalBackdropGo;
    private RectTransform? _modalBackdropRect;
    private CanvasGroup? _modalBackdropCg;
    private RectTransform? _modalWindowRect;
    private CanvasGroup? _modalWindowCg;
    private RectTransform? _headerBarRect;
    private readonly List<RectTransform> _headerInteractiveRects = new();
    private bool _isDraggingModal;
    private Vector2 _dragPointerOffset;
    private float _lastHeaderClickUnscaledTime = -10f;
    private Vector2 _lastHeaderClickScreenPos;

    private TextMeshProUGUI? _profileBtnLabel;
    private GameObject? _profileDropdownBarGo;
    private CanvasGroup? _profileDropdownCg;
    private RectTransform? _profileDropdownContainer;

    private GameObject? _headerDownloadPillGo;
    private TextMeshProUGUI? _headerDownloadPillLabel;
    private GameObject? _wsActiveDownloadsBannerGo;
    private TextMeshProUGUI? _wsActiveDownloadsBannerText;
    private int _wsActiveDownloadsRenderedCount;

    private Image? _gatewayPillBorder;
    private Image? _gatewayPillFill;
    private Image? _gatewayDotImg;
    private TextMeshProUGUI? _gatewayStatusLabel;

    private GameObject? _gameplaySafetyBannerGo;
    private GameObject? _toastBannerGo;
    private CanvasGroup? _toastCg;
    private Image? _toastBorderImg;
    private Image? _toastFillImg;
    private TextMeshProUGUI? _toastBannerText;
    private float _toastExpireUnscaledTime;

    // Left vertical navigation rail (172px fixed width) + right 7-tab Keep-Alive workspace
    private RectTransform? _sidebarNavContainer;
    private readonly UguiFactory.SidebarNavButtonHandle?[] _sidebarNavButtons = new UguiFactory.SidebarNavButtonHandle?[7];
    private int _lastGatewayOnlineState = -1;
    private int _lastHeaderDlPillCount = -1;
    private string _lastWsDlBannerText = "";
    private bool _hadActiveDownloads;
    private RectTransform? _sectionWorkspaceContainer;
    private CanvasGroup? _sectionWorkspaceCg;
    private readonly RectTransform?[] _sectionHosts = new RectTransform?[7];
    private readonly CanvasGroup?[] _sectionHostCgs = new CanvasGroup?[7];
    private readonly int[] _sectionBuiltVersion = new int[7];
    private string _section3RenderedCfgPath = "";
    private bool _section3RenderedFocusFiltered;
    private string _section3RenderedFocusSection = "";
    private string _section3RenderedFocusKey = "";
    private int _workspaceDataVersion = 1;
    private int _cachedCfgCount = -1;
    private int _cachedBackupCount = -1;

    // Partial incremental update caches (avoid full-tree destruction on card clicks / toggles / async descriptions)
    private sealed class InstalledCardRuntimeHandle
    {
        public RectTransform Root { get; init; } = null!;
        public Image Border { get; init; } = null!;
        public Image Fill { get; init; } = null!;
        public TextMeshProUGUI NameTmp { get; init; } = null!;
        public GameObject PendingBadgeGo { get; init; } = null!;
        public TextMeshProUGUI PendingBadgeText { get; init; } = null!;
        public UguiFactory.PillSwitchHandle? SwitchHandle { get; init; }
    }

    private readonly Dictionary<string, (RectTransform Root, Image Border, Image Fill)> _installedCardVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InstalledCardRuntimeHandle> _installedCardHandles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextMeshProUGUI> _installedFilterLabels = new(StringComparer.Ordinal);
    private Image? _installedInspectorPaneFill;
    private CanvasGroup? _installedInspectorCg;
    private TextMeshProUGUI? _installedDescBodyTmp;
    private string? _installedDescBodyModId;

    private readonly Dictionary<ulong, (RectTransform Root, Image Border, Image Fill)> _workshopCardVisuals = new();
    private Image? _workshopDetailPaneFill;
    private CanvasGroup? _workshopDetailCg;
    private TextMeshProUGUI? _workshopDescBodyTmp;
    private ulong _workshopDescBodyFileId;

    // Footer dirty bar (54px)
    private Image? _footerDotImg;
    private TextMeshProUGUI? _footerStatusText;
    private Button? _revertBtn;
    private RectTransform? _saveRestartBtnRoot;
    private Image? _saveRestartBorder;
    private Image? _saveRestartFill;
    private TextMeshProUGUI? _saveRestartLabel;
    private bool _saveRestartStyleInitialized;
    private bool _lastSaveRestartDirty;

    // Generic confirmation overlay (supports gameplay restart, save backup restore, and vanilla rescue)
    private GameObject? _confirmOverlayGo;
    private CanvasGroup? _confirmOverlayCg;
    private TextMeshProUGUI? _confirmTitleText;
    private TextMeshProUGUI? _confirmDescText;
    private GameObject? _confirmQueueOnlyBtnGo;
    private TextMeshProUGUI? _confirmPrimaryBtnLabel;
    private Action? _pendingConfirmAction;

    // Dedicated Safe Self-Uninstall confirmation overlay (Section 6)
    private GameObject? _selfUninstallOverlayGo;
    private CanvasGroup? _selfUninstallOverlayCg;
    private bool _selfUninstallCleanupCfg = true;
    private bool _selfUninstallUnsubWorkshop;
    private UguiFactory.PillSwitchHandle? _selfUninstallCleanupCfgSwitch;
    private UguiFactory.PillSwitchHandle? _selfUninstallUnsubSwitch;

    // Navigation & Section 0 (已装模组) + Section 2 (外观裁决) pagination state
    private const int LargeListPageSize = 30;
    private int _activeSectionIndex; // 0:已装模组, 1:创意工坊, 2:外观裁决, 3:参数配置, 4:冲突与诊断, 5:AI对话, 6:存档与自救
    private string _modFilterCategory = "全部";
    private string _modSearchQuery = "";
    private int _installedPage = 1;
    private int _overlapPage = 1;
    private string? _selectedModId;
    private int _modInspectorSubTab; // 0:简介与教程, 1:快捷调参, 2:包含角色
    private bool _batchUpdateCheckInFlight;

    // Section 1 (创意工坊) state
    private WorkshopCategoryFilter _wsCategory = WorkshopCategoryFilter.All;
    private WorkshopSortMode _wsSort = WorkshopSortMode.Trend;
    private string _wsSearchQuery = "";
    private int _wsPage = 1;
    private bool _wsLoading;
    private WorkshopBrowseResult? _wsLastResult;
    private ulong _selectedWorkshopFileId;
    private int _wsActiveRequestTicket;
    private float _nextWorkshopProgressTick;
    private float _nextDownloadSummaryTick;
    private readonly List<(ulong FileId, Image BarFill, TextMeshProUGUI BarLabel)> _liveProgressTrackers = new();
    private readonly Dictionary<string, float> _scrollPosByName = new(StringComparer.Ordinal);
    private bool _needsScrollRestoreNextFrame;
    private bool _needsThumbnailSweepNextFrame;
    private readonly Dictionary<ulong, string> _installedWorkshopDescCache = new();
    private readonly HashSet<ulong> _installedWorkshopDescRequested = new();

    // Section 3 (参数配置) state
    private string? _selectedCfgFilePath;
    private BepInExCfgDocument? _activeCfgDoc;
    private CfgEntryModel? _capturingHotkeyEntry;
    private string? _cfgFocusSection;
    private string? _cfgFocusKey;
    private string? _cfgFocusHotkey;
    private bool _cfgFilterFocusedOnly;
    private ScrollRect? _cfgEntriesScrollRect;
    private bool _cfgNeedsTopScrollReset;

    // Section 4 (冲突与诊断) state
    private bool _showBepInExLogViewer;
    private HarmonyRuntimeAuditSummary? _cachedHarmonyAudit;

    // Section 5 (AI 对话) & Section 6 (存档与自救 / 方案分享码) state & background-to-main-thread UI queue
    private string _newBackupNoteDraft = "";
    private string _newProfileNameDraft = "";
    private string _headerProfileNameDraft = "";
    private string? _selectedAiProviderId;
    private string _customAiModelDraft = "";
    private string _apiKeyDraft = "";
    private bool _gatewayStartPolling;
    private bool _aiTestInFlight;
    private bool _aiModelsFetchInFlight;
    private StandaloneAiTestResult? _lastAiTestResult;
    private List<string> _fetchedOnlineModels = new();
    private string? _fetchedOnlineModelsProviderId;
    private bool _shareIncludeCfgOverrides;
    private ShareCodeExportResult? _lastShareExport;
    private bool _sharePreflightInFlight;
    private ShareCodePayload? _pendingSharePayload;
    private ShareCodePreflightReport? _pendingSharePreflight;
    private Dictionary<ulong, WorkshopPreflightRemoteInfo>? _pendingShareRemoteDetails;
    private bool _shareImportApplyCfg;
    private string? _armedDangerConfirmKey;
    private float _armedDangerConfirmExpireUnscaledTime;
    private readonly ConcurrentQueue<Action> _mainThreadUiQueue = new();

    private bool _isModalOpen;
    private bool _openedFromGameplay;
    private float _nextStatusRefreshTime;
    private int _lastToggleFrame = -10;
    private bool _workshopEventsSubscribed;
    private DevVisualSelfTestDriver? _devSelfTestDriver;

    public ModManagerModalHost(IntPtr ptr) : base(ptr)
    {
    }

    [HideFromIl2Cpp]
    public static ModManagerModalHost? Current => (_instance != null && !_instance.WasCollected) ? _instance : null;

    [HideFromIl2Cpp]
    public bool IsModalOpen => _isModalOpen;

    [HideFromIl2Cpp]
    public bool OpenedFromGameplay => _openedFromGameplay;

    [HideFromIl2Cpp]
    public static ModManagerModalHost EnsureInstance()
    {
        if (_instance != null && !_instance.WasCollected && _hostGo != null && !_hostGo.WasCollected)
        {
            return _instance;
        }

        if (!ClassInjector.IsTypeRegisteredInIl2Cpp<ModManagerModalHost>())
        {
            ClassInjector.RegisterTypeInIl2Cpp<ModManagerModalHost>();
        }

        _hostGo = new GameObject("FanChenModManager.InGameHost");
        _hostGo.hideFlags = HideFlags.HideAndDontSave;
        UnityEngine.Object.DontDestroyOnLoad(_hostGo);
        _instance = _hostGo.AddComponent<ModManagerModalHost>();
        return _instance;
    }

    private void Awake()
    {
        try
        {
            _hostAwakeUnscaledTime = Time.unscaledTime;
            EnsureWorkshopEventsSubscribed();
            EnsureMainMenuEventSubscribed();
            BuildCanvasHierarchy();
            SyncTopCanvasEnabled();
            if (DevVisualSelfTestDriver.IsEnabledByEnv)
            {
                _devSelfTestDriver = new DevVisualSelfTestDriver();
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogError($"Failed to initialize ModManagerModalHost UI hierarchy: {ex}");
        }
    }

    private void Update()
    {
        bool profileFrame = _samplingIdleUpdate;
        double tickToUs = profileFrame ? (1_000_000.0 / Stopwatch.Frequency) : 0.0;
        long frameStart = profileFrame ? Stopwatch.GetTimestamp() : 0L;
        long t0 = frameStart;
        long steamTicks = 0L;
        long thumbTicks = 0L;
        long uiQueueTicks = 0L;
        long inputTicks = 0L;
        long timersTicks = 0L;
        long motionTicks = 0L;
        long syncCanvasTicks = 0L;

        try
        {
            // Mandatory per-frame main-thread pumps for Workshop P/Invoke polling & async texture creation
            SteamWorkshopService.Instance.TickUpdate();
            if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); steamTicks = t1 - t0; t0 = t1; }

            WorkshopThumbnailCache.Instance.TickMainThreadQueue();
            if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); thumbTicks = t1 - t0; t0 = t1; }

            DrainMainThreadUiQueue();
            if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); uiQueueTicks = t1 - t0; t0 = t1; }

            if (_toastBannerGo != null && !_toastBannerGo.WasCollected && _toastBannerGo.activeSelf)
            {
                UpdateToastExpiration();
            }

            if (!_interopNoticeChecked || (_interopNoticeBannerGo != null && !_interopNoticeBannerGo.WasCollected && _interopNoticeBannerGo.activeSelf))
            {
                UpdateInteropRebuiltBanner();
            }

            if (_l2PillDirty || Time.unscaledTime >= _nextL2PillCheckTime)
            {
                _l2PillDirty = false;
                _nextL2PillCheckTime = Time.unscaledTime + 0.5f;
                UpdateL2FallbackPillVisibility();
            }

            if (_capturingHotkeyEntry != null)
            {
                PollHotkeyCapture();
                return;
            }

            if (profileFrame) { t0 = Stopwatch.GetTimestamp(); }
            bool togglePressed = CheckToggleHotkeyPressed();
            if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); inputTicks += (t1 - t0); }

            if (togglePressed)
            {
                if (_isModalOpen)
                {
                    CloseModal();
                }
                else
                {
                    bool onTitle = TitleAndEscapeEntryHooks.IsTitleMainMenuActive();
                    OpenModal(openedFromGameplay: !onTitle);
                }
                return;
            }

            if (_isModalOpen)
            {
                if (profileFrame) { t0 = Stopwatch.GetTimestamp(); }
                bool escPressed = CheckEscapePressed();
                if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); inputTicks += (t1 - t0); }

                if (escPressed)
                {
                    if (_selfUninstallOverlayGo != null && !_selfUninstallOverlayGo.WasCollected && _selfUninstallOverlayGo.activeSelf)
                    {
                        CloseSelfUninstallDialog();
                    }
                    else if (_confirmOverlayGo != null && !_confirmOverlayGo.WasCollected && _confirmOverlayGo.activeSelf)
                    {
                        CloseConfirmDialog();
                    }
                    else
                    {
                        CloseModal();
                    }
                    return;
                }

                if (profileFrame) { t0 = Stopwatch.GetTimestamp(); }
                UpdateModalHeaderDrag();
                if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); inputTicks += (t1 - t0); }

                if (_cfgNeedsTopScrollReset)
                {
                    _cfgNeedsTopScrollReset = false;
                    _needsScrollRestoreNextFrame = false;
                    if (_cfgEntriesScrollRect != null && !_cfgEntriesScrollRect.WasCollected)
                    {
                        if (_cfgEntriesScrollRect.content != null && !_cfgEntriesScrollRect.content.WasCollected)
                        {
                            LayoutRebuilder.ForceRebuildLayoutImmediate(_cfgEntriesScrollRect.content);
                            _cfgEntriesScrollRect.content.anchoredPosition = Vector2.zero;
                        }
                        _cfgEntriesScrollRect.verticalNormalizedPosition = 1f;
                        UiMotionKit.SyncScrollPosition(_cfgEntriesScrollRect);
                    }
                }
                else if (_needsScrollRestoreNextFrame)
                {
                    _needsScrollRestoreNextFrame = false;
                    RestoreSavedScrollPositions();
                }

                if (_needsThumbnailSweepNextFrame)
                {
                    _needsThumbnailSweepNextFrame = false;
                    WorkshopThumbnailCache.Instance.SweepUnreferencedEvictionsOnMainThread();
                }

                if (_armedDangerConfirmKey != null && Time.unscaledTime > _armedDangerConfirmExpireUnscaledTime)
                {
                    ClearArmedDangerAction();
                    RefreshEntireModalView();
                }

                if (profileFrame) { t0 = Stopwatch.GetTimestamp(); }
                if (_activeSectionIndex == 1 && _liveProgressTrackers.Count > 0 && Time.unscaledTime >= _nextWorkshopProgressTick)
                {
                    _nextWorkshopProgressTick = Time.unscaledTime + 0.20f;
                    TickLiveWorkshopDownloadBars();
                }

                if (Time.unscaledTime >= _nextDownloadSummaryTick)
                {
                    RefreshActiveDownloadIndicators(allowSectionRebuild: true);
                    _nextDownloadSummaryTick = Time.unscaledTime + (_hadActiveDownloads ? 0.25f : 2.5f);
                }

                if (Time.unscaledTime >= _nextStatusRefreshTime)
                {
                    _nextStatusRefreshTime = Time.unscaledTime + 2.5f;
                    InGameStateStore.Instance.TriggerAsyncPortProbes();
                    RefreshHeaderGatewayBadge();
                }
                if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); timersTicks += (t1 - t0); }
            }

            // Always tick UiMotionKit while modal (or close fade-out / L2 pill) is active
            bool motionVisible = _isModalOpen ||
                                 (_modalBackdropGo != null && !_modalBackdropGo.WasCollected && _modalBackdropGo.activeSelf) ||
                                 (_l2PillGo != null && !_l2PillGo.WasCollected && _l2PillGo.activeSelf) ||
                                 UiMotionKit.ActiveTweenCount > 0;
            if (motionVisible)
            {
                if (profileFrame) { t0 = Stopwatch.GetTimestamp(); }
                bool ptrValid = TryReadLeftMousePointer(out Vector2 ptrPos, out _, out bool leftHeld, out _);
                float wheelY = _isModalOpen ? ReadMouseWheelY() : 0f;
                bool overlayActive = (_confirmOverlayGo != null && !_confirmOverlayGo.WasCollected && _confirmOverlayGo.activeSelf) ||
                                     (_selfUninstallOverlayGo != null && !_selfUninstallOverlayGo.WasCollected && _selfUninstallOverlayGo.activeSelf);
                UiMotionKit.Tick(Time.unscaledDeltaTime, ptrPos, ptrValid, leftHeld, wheelY, overlayActive);
                if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); motionTicks += (t1 - t0); }
            }

            if (profileFrame) { t0 = Stopwatch.GetTimestamp(); }
            SyncTopCanvasEnabled();
            if (profileFrame) { long t1 = Stopwatch.GetTimestamp(); syncCanvasTicks = t1 - t0; }

            if (profileFrame)
            {
                double frameUs = (Stopwatch.GetTimestamp() - frameStart) * tickToUs;
                _idleUpdateTotalUs += frameUs;
                if (frameUs > _idleUpdateMaxFrameUs)
                {
                    _idleUpdateMaxFrameUs = frameUs;
                }
                _idleSteamTickTotalUs += steamTicks * tickToUs;
                _idleThumbTickTotalUs += thumbTicks * tickToUs;
                _idleUiQueueTotalUs += uiQueueTicks * tickToUs;
                _idleInputTotalUs += inputTicks * tickToUs;
                _idleTimersTotalUs += timersTicks * tickToUs;
                _idleMotionTotalUs += motionTicks * tickToUs;
                _idleSyncCanvasTotalUs += syncCanvasTicks * tickToUs;
                _idleUpdateSampleCount++;
            }

            _devSelfTestDriver?.Tick(this);
        }
        catch
        {
            // Never throw inside Unity Update loop
        }
    }

    [HideFromIl2Cpp]
    private void SyncTopCanvasEnabled()
    {
        bool needCanvas = _isModalOpen ||
                          (_modalBackdropGo != null && !_modalBackdropGo.WasCollected && _modalBackdropGo.activeSelf) ||
                          (_l2PillGo != null && !_l2PillGo.WasCollected && _l2PillGo.activeSelf) ||
                          (_interopNoticeBannerGo != null && !_interopNoticeBannerGo.WasCollected && _interopNoticeBannerGo.activeSelf) ||
                          UiMotionKit.ActiveTweenCount > 0;

        if (_canvas != null && !_canvas.WasCollected && _canvas.enabled != needCanvas)
        {
            _canvas.enabled = needCanvas;
        }
        if (_graphicRaycaster != null && !_graphicRaycaster.WasCollected && _graphicRaycaster.enabled != needCanvas)
        {
            _graphicRaycaster.enabled = needCanvas;
        }
    }

    [HideFromIl2Cpp]
    private void EnsureMainMenuEventSubscribed()
    {
        if (_mainMenuEventSubscribed)
        {
            return;
        }
        TitleAndEscapeEntryHooks.OnMainMenuVisibilityChanged += OnMainMenuVisibilityChanged;
        _mainMenuEventSubscribed = true;
    }

    [HideFromIl2Cpp]
    private void OnMainMenuVisibilityChanged()
    {
        _l2PillDirty = true;
    }

    [HideFromIl2Cpp]
    internal OpenModalBreakdownMetrics DevLastOpenBreakdown => _lastOpenBreakdown;

    [HideFromIl2Cpp]
    internal FirstOpenRefreshBreakdownMetrics DevFirstOpenRefreshBreakdown => _firstOpenRefreshBreakdown;

    [HideFromIl2Cpp]
    internal static int DevLegacyInputExceptionCount => LegacyInputExceptionCount;

    [HideFromIl2Cpp]
    internal void DevBeginUpdateBreakdownSampling()
    {
        _idleUpdateSampleCount = 0;
        _idleUpdateTotalUs = 0.0;
        _idleUpdateMaxFrameUs = 0.0;
        _idleSteamTickTotalUs = 0.0;
        _idleThumbTickTotalUs = 0.0;
        _idleUiQueueTotalUs = 0.0;
        _idleInputTotalUs = 0.0;
        _idleTimersTotalUs = 0.0;
        _idleMotionTotalUs = 0.0;
        _idleSyncCanvasTotalUs = 0.0;
        _samplingIdleUpdate = true;
    }

    [HideFromIl2Cpp]
    internal UpdateBreakdownMetrics DevEndUpdateBreakdownSampling()
    {
        _samplingIdleUpdate = false;
        int n = _idleUpdateSampleCount;
        if (n <= 0)
        {
            return default;
        }
        return new UpdateBreakdownMetrics
        {
            SampleFrames = n,
            AvgTotalUs = _idleUpdateTotalUs / n,
            MaxSingleFrameUs = _idleUpdateMaxFrameUs,
            AvgSteamTickUs = _idleSteamTickTotalUs / n,
            AvgThumbTickUs = _idleThumbTickTotalUs / n,
            AvgUiQueueUs = _idleUiQueueTotalUs / n,
            AvgInputUs = _idleInputTotalUs / n,
            AvgTimersUs = _idleTimersTotalUs / n,
            AvgMotionUs = _idleMotionTotalUs / n,
            AvgSyncCanvasUs = _idleSyncCanvasTotalUs / n,
        };
    }

    [HideFromIl2Cpp]
    internal int DevCountSubCanvases()
    {
        if (_canvas == null || _canvas.WasCollected)
        {
            return 0;
        }
        var all = _canvas.GetComponentsInChildren<Canvas>(includeInactive: true);
        if (all == null)
        {
            return 0;
        }
        int count = 0;
        int rootId = _canvas.GetInstanceID();
        foreach (Canvas? c in all)
        {
            if (c != null && !c.WasCollected && c.GetInstanceID() != rootId)
            {
                count++;
            }
        }
        return count;
    }

    [HideFromIl2Cpp]
    internal bool DevHasSelfUninstallButton()
    {
        RectTransform? scope = GetActiveSectionScope();
        if (scope == null || scope.WasCollected)
        {
            return false;
        }
        var buttons = scope.GetComponentsInChildren<Button>(includeInactive: true);
        if (buttons == null)
        {
            return false;
        }
        foreach (Button? b in buttons)
        {
            if (b != null && !b.WasCollected && b.gameObject != null &&
                string.Equals(b.gameObject.name, "SelfUninstallBtn", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    [HideFromIl2Cpp]
    internal RectTransform? DevGetActiveSectionScope() => GetActiveSectionScope();

    [HideFromIl2Cpp]
    internal GameObject? DevGetModalRootGo() => _modalBackdropGo;

    [HideFromIl2Cpp]
    internal void DevSwitchSection(int index) => SwitchSection(index);

    [HideFromIl2Cpp]
    internal bool DevIsWorkshopReady() => !_wsLoading && _wsLastResult != null;

    [HideFromIl2Cpp]
    internal int DevGetWorkshopItemCount() => _wsLastResult?.Items.Count ?? 0;

    [HideFromIl2Cpp]
    internal bool DevTryReadScrollState(string scrollObjName, out float normalizedPos, out float sensitivity)
    {
        normalizedPos = -1f;
        sensitivity = -1f;
        RectTransform? scope = GetActiveSectionScope();
        if (scope == null || scope.WasCollected)
        {
            return false;
        }
        var scrolls = scope.GetComponentsInChildren<ScrollRect>(true);
        if (scrolls == null)
        {
            return false;
        }
        foreach (ScrollRect? sr in scrolls)
        {
            if (sr != null && !sr.WasCollected && sr.gameObject != null &&
                string.Equals(sr.gameObject.name, scrollObjName, StringComparison.Ordinal))
            {
                normalizedPos = sr.verticalNormalizedPosition;
                sensitivity = sr.scrollSensitivity;
                return true;
            }
        }
        return false;
    }

    [HideFromIl2Cpp]
    internal void DevSetScrollPosition(string scrollObjName, float normalizedPos)
    {
        RectTransform? scope = GetActiveSectionScope();
        if (scope == null || scope.WasCollected)
        {
            return;
        }
        var scrolls = scope.GetComponentsInChildren<ScrollRect>(true);
        if (scrolls == null)
        {
            return;
        }
        foreach (ScrollRect? sr in scrolls)
        {
            if (sr != null && !sr.WasCollected && sr.gameObject != null &&
                string.Equals(sr.gameObject.name, scrollObjName, StringComparison.Ordinal))
            {
                if (sr.content != null && !sr.content.WasCollected)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(sr.content);
                }
                sr.verticalNormalizedPosition = Mathf.Clamp01(normalizedPos);
                _scrollPosByName[scrollObjName] = Mathf.Clamp01(normalizedPos);
                UiMotionKit.SyncScrollPosition(sr);
                return;
            }
        }
    }

    [HideFromIl2Cpp]
    internal int DevGetScrollInstanceId(string scrollObjName)
    {
        RectTransform? scope = GetActiveSectionScope();
        if (scope == null || scope.WasCollected)
        {
            return 0;
        }
        var scrolls = scope.GetComponentsInChildren<ScrollRect>(true);
        if (scrolls == null)
        {
            return 0;
        }
        foreach (ScrollRect? sr in scrolls)
        {
            if (sr != null && !sr.WasCollected && sr.gameObject != null &&
                string.Equals(sr.gameObject.name, scrollObjName, StringComparison.Ordinal))
            {
                return sr.GetInstanceID();
            }
        }
        return 0;
    }

    [HideFromIl2Cpp]
    internal void DevSelectLastInstalledMod(out float scrollBefore, out string? selectedId, out string? selectedName)
    {
        DevTryReadScrollState("ModListScroll", out scrollBefore, out _);
        InGameStateStore store = InGameStateStore.Instance;
        CatalogModEntry? last = store.Catalog.Mods.LastOrDefault();
        selectedId = last?.Id;
        selectedName = last?.Name;
        if (last != null)
        {
            SelectInstalledModIncremental(last.Id);
        }
    }

    [HideFromIl2Cpp]
    internal int DevGetInstalledDescBodyLength()
    {
        if (_sectionWorkspaceContainer == null || _sectionWorkspaceContainer.WasCollected)
        {
            return 0;
        }
        var texts = _sectionWorkspaceContainer.GetComponentsInChildren<TMP_Text>(true);
        if (texts == null)
        {
            return 0;
        }
        foreach (TMP_Text? t in texts)
        {
            if (t != null && !t.WasCollected && t.gameObject != null &&
                string.Equals(t.gameObject.name, "DescBody", StringComparison.Ordinal))
            {
                return (t.text ?? "").Length;
            }
        }
        return 0;
    }

    [HideFromIl2Cpp]
    internal string DevExportShareCodeAndRefresh()
    {
        _lastShareExport = InGameStateStore.Instance.ExportProfileShareCode(includeCfgOverrides: false);
        RefreshEntireModalView();
        return _lastShareExport.ShareCode ?? "";
    }

    private void OnDestroy()
    {
        IsModalOpenFast = false;
        if (_mainMenuEventSubscribed)
        {
            TitleAndEscapeEntryHooks.OnMainMenuVisibilityChanged -= OnMainMenuVisibilityChanged;
            _mainMenuEventSubscribed = false;
        }
        if (_workshopEventsSubscribed)
        {
            SteamWorkshopService.Instance.ItemDownloadCompleted -= OnWorkshopDownloadCompleted;
            SteamWorkshopService.Instance.SubscriptionChanged -= OnWorkshopSubscriptionChanged;
            SteamWorkshopService.Instance.SubscribedMetadataRefreshed -= OnWorkshopSubscribedMetadataRefreshed;
            _workshopEventsSubscribed = false;
        }
        if (ReferenceEquals(_instance, this))
        {
            _instance = null;
        }
    }

    [HideFromIl2Cpp]
    private void EnsureWorkshopEventsSubscribed()
    {
        if (_workshopEventsSubscribed)
        {
            return;
        }
        SteamWorkshopService.Instance.ItemDownloadCompleted += OnWorkshopDownloadCompleted;
        SteamWorkshopService.Instance.SubscriptionChanged += OnWorkshopSubscriptionChanged;
        SteamWorkshopService.Instance.SubscribedMetadataRefreshed += OnWorkshopSubscribedMetadataRefreshed;
        _workshopEventsSubscribed = true;
    }

    [HideFromIl2Cpp]
    private void OnWorkshopSubscribedMetadataRefreshed()
    {
        if (!_isModalOpen)
        {
            return;
        }
        if (_activeSectionIndex == 1 && _wsCategory == WorkshopCategoryFilter.Subscribed && !_wsLoading)
        {
            RequestWorkshopBrowse(forceRefresh: false);
        }
    }

    [HideFromIl2Cpp]
    private void OnWorkshopDownloadCompleted(ulong fileId, string installFolder)
    {
        if (!_isModalOpen)
        {
            return;
        }

        CatalogModEntry? newMod = InGameStateStore.Instance.FindLocalModByIdOrWorkshopId(fileId.ToString(CultureInfo.InvariantCulture));
        if (newMod != null && newMod.IsCodeMod)
        {
            InGameStateStore.Instance.SetModEnabledPending(newMod, true);
            ShowToast($"工坊扩展「{newMod.Name}」已下载并加入启用队列（点击底栏保存并重启后生效）");
        }
        else
        {
            string modTitle = newMod?.Name ?? fileId.ToString(CultureInfo.InvariantCulture);
            ShowToast($"创意工坊模组「{modTitle}」已下载完成并同步至已装列表");
        }

        if (_wsLastResult != null)
        {
            foreach (WorkshopItemEntry item in _wsLastResult.Items)
            {
                if (item.PublishedFileId == fileId)
                {
                    item.IsInstalledLocally = true;
                    item.HasRemoteUpdate = false;
                    if (newMod != null)
                    {
                        item.LocalModId = newMod.Id;
                        item.LocalEnabled = InGameStateStore.Instance.GetEffectiveModEnabled(newMod);
                        item.LocalCoverFile = newMod.CoverFile;
                    }
                }
            }
        }

        RefreshEntireModalView();
    }

    [HideFromIl2Cpp]
    private void OnWorkshopSubscriptionChanged(ulong fileId, bool subscribed, string message)
    {
        if (!_isModalOpen)
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(message))
        {
            ShowToast(message);
        }
        if (_activeSectionIndex == 1)
        {
            RefreshEntireModalView();
        }
    }

    [HideFromIl2Cpp]
    private void TickLiveWorkshopDownloadBars()
    {
        bool anyFinishedTransition = false;
        foreach (var tracker in _liveProgressTrackers)
        {
            if (tracker.BarFill == null || tracker.BarFill.WasCollected ||
                tracker.BarLabel == null || tracker.BarLabel.WasCollected)
            {
                continue;
            }

            WorkshopLiveItemStatus st = SteamWorkshopService.Instance.GetLiveItemStatus(tracker.FileId);
            if (st.IsDownloading || st.State == WorkshopLiveStateKind.Pending)
            {
                RectTransform brt = tracker.BarFill.rectTransform;
                float clamped = Mathf.Clamp01(st.Progress01);
                if (Mathf.Abs(brt.anchorMax.x - clamped) > 0.002f)
                {
                    brt.anchorMax = new Vector2(clamped, 1f);
                }
                if (!string.Equals(tracker.BarLabel.text, st.StatusLabel, StringComparison.Ordinal))
                {
                    tracker.BarLabel.text = st.StatusLabel;
                }
            }
            else if (st.IsInstalled)
            {
                anyFinishedTransition = true;
            }
        }

        if (anyFinishedTransition)
        {
            RefreshEntireModalView();
        }
    }

    [HideFromIl2Cpp]
    private void RefreshActiveDownloadIndicators(bool allowSectionRebuild)
    {
        List<WorkshopActiveDownloadEntry> active = SteamWorkshopService.Instance.GetActiveDownloads();
        int count = active.Count;
        _hadActiveDownloads = count > 0;

        if (_headerDownloadPillGo != null && !_headerDownloadPillGo.WasCollected)
        {
            bool shouldShow = count > 0;
            if (_headerDownloadPillGo.activeSelf != shouldShow)
            {
                _headerDownloadPillGo.SetActive(shouldShow);
            }
            if (shouldShow && _lastHeaderDlPillCount != count &&
                _headerDownloadPillLabel != null && !_headerDownloadPillLabel.WasCollected)
            {
                _lastHeaderDlPillCount = count;
                _headerDownloadPillLabel.text = $"下载中 ({count})";
            }
            else if (!shouldShow)
            {
                _lastHeaderDlPillCount = 0;
            }
        }

        if (allowSectionRebuild)
        {
            bool bannerPresenceChanged = (count > 0) != (_wsActiveDownloadsRenderedCount > 0);
            if (_activeSectionIndex == 1)
            {
                if (bannerPresenceChanged)
                {
                    RebuildSingleSectionHost(1, preserveScroll: true);
                    return;
                }
                if (count > 0 && _wsActiveDownloadsBannerText != null && !_wsActiveDownloadsBannerText.WasCollected)
                {
                    string nextLine = FormatActiveDownloadsBannerLine(active);
                    if (!string.Equals(_lastWsDlBannerText, nextLine, StringComparison.Ordinal))
                    {
                        _lastWsDlBannerText = nextLine;
                        _wsActiveDownloadsBannerText.text = nextLine;
                    }
                }
            }
            else if (bannerPresenceChanged)
            {
                // Precisely invalidate cached Workshop tab only; never disturb current tab
                _sectionBuiltVersion[1] = 0;
            }
        }
    }

    [HideFromIl2Cpp]
    private static string FormatActiveDownloadsBannerLine(List<WorkshopActiveDownloadEntry> active)
    {
        if (active.Count == 0)
        {
            return "";
        }

        List<WorkshopActiveDownloadEntry> downloading = active.Where(a => a.IsDownloading).ToList();
        List<WorkshopActiveDownloadEntry> queued = active.Where(a => !a.IsDownloading).ToList();

        static string ShortTitle(WorkshopActiveDownloadEntry e)
        {
            string t = string.IsNullOrWhiteSpace(e.Title) ? $"#{e.PublishedFileId}" : e.Title;
            return t.Length > 14 ? t.Substring(0, 14) + "..." : t;
        }

        if (downloading.Count > 0 && queued.Count > 0)
        {
            string dlPart = string.Join(" · ", downloading.Take(2).Select(a => a.FormatCompactItem()));
            if (downloading.Count > 2) dlPart += $" 等 {downloading.Count} 项";
            string qPart = string.Join("、", queued.Take(2).Select(ShortTitle));
            if (queued.Count > 2) qPart += $" 等 {queued.Count} 项";
            return $"正在下载 ({downloading.Count}) · 排队 ({queued.Count})：{dlPart} | 排队：{qPart}";
        }

        if (downloading.Count > 0)
        {
            string dlPart = string.Join(" · ", downloading.Take(3).Select(a => a.FormatCompactItem()));
            if (downloading.Count > 3) dlPart += $" 等共 {downloading.Count} 项";
            return $"正在下载 ({downloading.Count})：{dlPart}";
        }

        string onlyQ = string.Join("、", queued.Take(3).Select(ShortTitle));
        if (queued.Count > 3) onlyQ += $" 等共 {queued.Count} 项";
        return $"排队等待 ({queued.Count})：{onlyQ}";
    }

    [HideFromIl2Cpp]
    public void ApplyUiScaleFromConfig()
    {
        if (_scaler == null || _scaler.WasCollected)
        {
            return;
        }

        int pct = Plugin.UiScalePercent?.Value ?? 100;
        float factor = Mathf.Clamp(pct, 75, 175) / 100f;
        _scaler.referenceResolution = new Vector2(1920f / factor, 1080f / factor);
    }

    [HideFromIl2Cpp]
    public void OpenModal(bool openedFromGameplay)
    {
        double tickToMs = 1000.0 / Stopwatch.Frequency;
        long openStart = Stopwatch.GetTimestamp();
        EnsureWorkshopEventsSubscribed();
        EnsureMainMenuEventSubscribed();

        long tCanvas0 = Stopwatch.GetTimestamp();
        EnsureCanvasBuilt();
        double ensureCanvasMs = (Stopwatch.GetTimestamp() - tCanvas0) * tickToMs;

        _openedFromGameplay = openedFromGameplay || !TitleAndEscapeEntryHooks.IsTitleMainMenuActive();
        _isModalOpen = true;
        IsModalOpenFast = true;
        _capturingHotkeyEntry = null;
        _l2PillDirty = true;

        ApplyUiScaleFromConfig();
        InGameStateStore store = InGameStateStore.Instance;
        int prevModCount = store.Catalog.Mods.Count;
        string prevCatalogFp = ComputeCatalogFingerprint(store);

        bool sectionAlreadyWarm = _sectionHosts[_activeSectionIndex] != null &&
                                  !_sectionHosts[_activeSectionIndex]!.WasCollected &&
                                  _sectionHosts[_activeSectionIndex]!.childCount > 0 &&
                                  _sectionBuiltVersion[_activeSectionIndex] == _workspaceDataVersion;

        if (!sectionAlreadyWarm)
        {
            InvalidateSidebarCounts();
        }

        long tWarmup0 = Stopwatch.GetTimestamp();
        SteamWorkshopService.Instance.WarmupPrefetch();
        double warmupMs = (Stopwatch.GetTimestamp() - tWarmup0) * tickToMs;

        if (_modalBackdropGo != null && !_modalBackdropGo.WasCollected)
        {
            UiMotionKit.CancelTweensFor(_modalBackdropCg);
            UiMotionKit.CancelTweensFor(_modalWindowCg);
            UiMotionKit.CancelTweensFor(_modalWindowRect);
            _modalBackdropGo.SetActive(true);
            if (_modalBackdropCg != null && !_modalBackdropCg.WasCollected)
            {
                _modalBackdropCg.blocksRaycasts = true;
                _modalBackdropCg.alpha = 0f;
                UiMotionKit.TweenAlphaExp(_modalBackdropCg, 1f, lambda: 30f);
            }
            if (_modalWindowCg != null && !_modalWindowCg.WasCollected)
            {
                _modalWindowCg.alpha = 0f;
                UiMotionKit.TweenAlphaExp(_modalWindowCg, 1f, lambda: 30f);
            }
            if (_modalWindowRect != null && !_modalWindowRect.WasCollected)
            {
                _modalWindowRect.localScale = new Vector3(0.96f, 0.96f, 1f);
                UiMotionKit.TweenScaleSpring(_modalWindowRect, 1f, omega: 30f, zeta: 1.0f);
            }
        }
        if (_confirmOverlayGo != null && !_confirmOverlayGo.WasCollected)
        {
            _confirmOverlayGo.SetActive(false);
        }
        if (_selfUninstallOverlayGo != null && !_selfUninstallOverlayGo.WasCollected)
        {
            _selfUninstallOverlayGo.SetActive(false);
        }
        if (_l2PillGo != null && !_l2PillGo.WasCollected)
        {
            _l2PillGo.SetActive(false);
        }

        SyncTopCanvasEnabled();
        NativeGameBridgeService.PlayNativeUiOpenSfx();
        TitleAndEscapeEntryHooks.SetUnderlyingPanelsInteractable(false);
        _nextStatusRefreshTime = Time.unscaledTime + 1.0f;
        _nextDownloadSummaryTick = Time.unscaledTime + 0.15f;

        long tBanner0 = Stopwatch.GetTimestamp();
        RefreshSelfUnsubscribedBanner();
        double bannerMs = (Stopwatch.GetTimestamp() - tBanner0) * tickToMs;

        long tView0 = Stopwatch.GetTimestamp();
        if (sectionAlreadyWarm)
        {
            // Keep-Alive warm reopen: preserve all 7 cached tabs (< 5ms instant open!)
            for (int i = 0; i < _sectionHosts.Length; i++)
            {
                RectTransform? h = _sectionHosts[i];
                if (h != null && !h.WasCollected)
                {
                    bool shouldActive = i == _activeSectionIndex;
                    if (h.gameObject.activeSelf != shouldActive)
                    {
                        h.gameObject.SetActive(shouldActive);
                    }
                }
            }
            RefreshChromeSidebarAndFooter();
            RefreshActiveDownloadIndicators(allowSectionRebuild: false);
        }
        else
        {
            bool captureFirstBreakdown = _devSelfTestDriver != null && !_firstOpenRefreshBreakdown.Captured;
            _profilingFirstOpenRefresh = captureFirstBreakdown;
            RefreshEntireModalView();
            _profilingFirstOpenRefresh = false;
            if (captureFirstBreakdown)
            {
                _firstOpenRefreshBreakdown.Captured = true;
                Plugin.LogSource?.LogInfo(
                    $"[DevSelfTest] FirstOpenRefresh breakdown: chrome={_firstOpenRefreshBreakdown.ChromeMs:F1}ms " +
                    $"dl={_firstOpenRefreshBreakdown.DownloadIndMs:F1}ms contracts={_firstOpenRefreshBreakdown.ContractsMs:F1}ms " +
                    $"updIds={_firstOpenRefreshBreakdown.UpdatableIdsMs:F1}ms cards={_firstOpenRefreshBreakdown.CardsMs:F1}ms " +
                    $"inspector={_firstOpenRefreshBreakdown.InspectorMs:F1}ms layout={_firstOpenRefreshBreakdown.LayoutMs:F1}ms");
            }
        }
        double refreshViewMs = (Stopwatch.GetTimestamp() - tView0) * tickToMs;

        // Instant open using in-memory catalog; refresh disk scan asynchronously in background!
        long tAsync0 = Stopwatch.GetTimestamp();
        store.ReloadAllAsync(() => _mainThreadUiQueue.Enqueue(() =>
        {
            if (!_isModalOpen)
            {
                return;
            }
            InvalidateSidebarCounts();
            RefreshSelfUnsubscribedBanner();
            string nextCatalogFp = ComputeCatalogFingerprint(store);
            bool changed = prevModCount == 0 ||
                           !string.Equals(prevCatalogFp, nextCatalogFp, StringComparison.Ordinal);
            if (changed)
            {
                RefreshEntireModalView();
            }
            else
            {
                UpdateInstalledFilterLabels(store);
                RefreshChromeSidebarAndFooter();
            }
        }));
        double reloadAsyncMs = (Stopwatch.GetTimestamp() - tAsync0) * tickToMs;

        double totalMs = (Stopwatch.GetTimestamp() - openStart) * tickToMs;
        _lastOpenBreakdown = new OpenModalBreakdownMetrics
        {
            TotalMs = totalMs,
            EnsureCanvasMs = ensureCanvasMs,
            WarmupMs = warmupMs,
            BannerMs = bannerMs,
            RefreshViewMs = refreshViewMs,
            ReloadAsyncMs = reloadAsyncMs,
        };
    }

    [HideFromIl2Cpp]
    public void CloseModal()
    {
        _isModalOpen = false;
        IsModalOpenFast = false;
        _isDraggingModal = false;
        _capturingHotkeyEntry = null;
        _apiKeyDraft = "";
        _l2PillDirty = true;
        ClearArmedDangerAction();
        InputShieldHooks.MarkModalClosedThisFrame();
        NativeGameBridgeService.PlayNativeUiCloseSfx();

        if (_confirmOverlayGo != null && !_confirmOverlayGo.WasCollected)
        {
            _confirmOverlayGo.SetActive(false);
        }
        if (_selfUninstallOverlayGo != null && !_selfUninstallOverlayGo.WasCollected)
        {
            _selfUninstallOverlayGo.SetActive(false);
        }

        if (_modalBackdropGo != null && !_modalBackdropGo.WasCollected && _modalBackdropGo.activeSelf)
        {
            if (_modalBackdropCg != null && !_modalBackdropCg.WasCollected)
            {
                // Release raycasts immediately so close animation never blocks underlying game!
                _modalBackdropCg.blocksRaycasts = false;
                UiMotionKit.TweenAlphaExp(_modalBackdropCg, 0f, lambda: 34f, deactivateOnComplete: true);
            }
            else
            {
                _modalBackdropGo.SetActive(false);
            }

            if (_modalWindowCg != null && !_modalWindowCg.WasCollected)
            {
                UiMotionKit.TweenAlphaExp(_modalWindowCg, 0f, lambda: 34f);
            }
            if (_modalWindowRect != null && !_modalWindowRect.WasCollected)
            {
                UiMotionKit.TweenScaleExp(_modalWindowRect, 0.97f, lambda: 34f);
            }
        }

        TitleAndEscapeEntryHooks.SetUnderlyingPanelsInteractable(true);
        TitleAndEscapeEntryHooks.RefreshTitleButtonBadge();
        SyncTopCanvasEnabled();
    }

    [HideFromIl2Cpp]
    private void EnsureCanvasBuilt()
    {
        if (_canvas == null || _canvas.WasCollected || _modalBackdropGo == null || _modalBackdropGo.WasCollected)
        {
            BuildCanvasHierarchy();
        }
    }

    [HideFromIl2Cpp]
    private void BuildCanvasHierarchy()
    {
        var canvasGo = new GameObject("FanChenModManager.OverlayCanvas");
        canvasGo.transform.SetParent(transform, worldPositionStays: false);
        canvasGo.hideFlags = HideFlags.HideAndDontSave;

        _canvas = canvasGo.AddComponent<Canvas>();
        _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _canvas.overrideSorting = true;
        _canvas.sortingOrder = 32000;

        _scaler = canvasGo.AddComponent<CanvasScaler>();
        _scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        _scaler.referenceResolution = new Vector2(1920f, 1080f);
        _scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        _scaler.matchWidthOrHeight = 0.5f;
        ApplyUiScaleFromConfig();

        _graphicRaycaster = canvasGo.AddComponent<GraphicRaycaster>();

        BuildL2CornerPill(canvasGo.transform);
        BuildInteropRebuiltNoticeBanner(canvasGo.transform);
        BuildModalWindow(canvasGo.transform);
    }

    [HideFromIl2Cpp]
    private void BuildInteropRebuiltNoticeBanner(Transform canvasRoot)
    {
        var (bannerRoot, _, bannerFill) = UguiFactory.CreateFramedBox(
            "InteropRebuiltNoticeBanner",
            canvasRoot,
            InkGoldTheme.ModalSurface,
            InkGoldTheme.CardBorderGold,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);

        bannerRoot.anchorMin = new Vector2(0.5f, 1f);
        bannerRoot.anchorMax = new Vector2(0.5f, 1f);
        bannerRoot.pivot = new Vector2(0.5f, 1f);
        bannerRoot.anchoredPosition = new Vector2(0f, -24f);
        bannerRoot.sizeDelta = new Vector2(880f, 44f);

        UguiFactory.AddHLayout(bannerFill.gameObject, spacing: 10f, padLeft: 18, padRight: 18, padTop: 6, padBottom: 6, childAlignment: TextAnchor.MiddleCenter);
        UguiFactory.CreateStatusDot("NoticeDot", bannerFill.transform, InkGoldTheme.JadeText, diameter: 8f);
        TextMeshProUGUI msgTmp = UguiFactory.CreateText(
            "NoticeText",
            bannerFill.transform,
            "检测到《不问凡尘》本体已更新，运行底座缓存已自动重建完成，后续启动将恢复秒开。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextGold,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(msgTmp.gameObject, preferredHeight: 30f, flexibleWidth: 1f, flexibleHeight: 0f);

        CanvasGroup cg = bannerRoot.gameObject.AddComponent<CanvasGroup>();
        cg.alpha = 1f;
        cg.interactable = false;
        cg.blocksRaycasts = false;

        _interopNoticeCanvasGroup = cg;
        _interopNoticeLabel = msgTmp;
        _interopNoticeBannerGo = bannerRoot.gameObject;
        _interopNoticeBannerGo.SetActive(false);
    }

    [HideFromIl2Cpp]
    private void BuildL2CornerPill(Transform canvasRoot)
    {
        var (btn, _, _, label) = UguiFactory.CreateOutlinedButton(
            "L2FallbackPill",
            canvasRoot,
            "凡尘模组盒子 · F9",
            width: 210f,
            height: 38f,
            primaryGold: true,
            fontSize: InkGoldTheme.FontBadge,
            onClick: () => OpenModal(openedFromGameplay: false));

        RectTransform rt = btn.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(1f, 1f);
        rt.anchorMax = new Vector2(1f, 1f);
        rt.pivot = new Vector2(1f, 1f);
        rt.anchoredPosition = new Vector2(-28f, -24f);
        rt.sizeDelta = new Vector2(210f, 38f);

        _l2PillLabel = label;
        _l2PillGo = btn.gameObject;
        _l2PillGo.SetActive(false);
    }

    [HideFromIl2Cpp]
    private void BuildModalWindow(Transform canvasRoot)
    {
        Image backdrop = UguiFactory.CreatePanel("ModalBackdrop", canvasRoot, InkGoldTheme.BackdropVeil, raycastTarget: true);
        UguiFactory.StretchFull(backdrop.rectTransform);
        _modalBackdropCg = backdrop.gameObject.AddComponent<CanvasGroup>();
        _modalBackdropCg.alpha = 1f;
        _modalBackdropGo = backdrop.gameObject;
        _modalBackdropRect = backdrop.rectTransform;
        _headerInteractiveRects.Clear();

        // Centered Warm Obsidian Flagship Window (1520 x 860 at 1080p)
        var (windowRoot, _, modalFill) = UguiFactory.CreateFramedBox(
            "ModalWindow",
            backdrop.transform,
            InkGoldTheme.ModalSurface,
            InkGoldTheme.ModalBorder,
            borderThickness: 1f,
            raycastTarget: true,
            rounded: false);

        windowRoot.anchorMin = new Vector2(0.5f, 0.5f);
        windowRoot.anchorMax = new Vector2(0.5f, 0.5f);
        windowRoot.pivot = new Vector2(0.5f, 0.5f);
        windowRoot.sizeDelta = new Vector2(1520f, 860f);
        _modalWindowCg = windowRoot.gameObject.AddComponent<CanvasGroup>();
        _modalWindowCg.alpha = 1f;
        _modalWindowRect = windowRoot;

        modalFill.raycastTarget = true;
        UguiFactory.AddVLayout(modalFill.gameObject, spacing: 0f, expandWidth: true, expandHeight: false);

        // 1. Slim 54px Top Header Chrome Bar (isolated sub-Canvas; draggable across screen; double-click resets center)
        Image headerBar = UguiFactory.CreatePanel("HeaderBar", modalFill.transform, InkGoldTheme.ChromeBarSurface, raycastTarget: false);
        UguiFactory.AttachSubCanvas(headerBar.gameObject, addRaycaster: true);
        UguiFactory.SetLayout(headerBar.gameObject, preferredHeight: 54f, minHeight: 54f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(headerBar.gameObject, spacing: 12f, padLeft: 22, padRight: 18, padTop: 10, padBottom: 10, childAlignment: TextAnchor.MiddleLeft);
        _headerBarRect = headerBar.rectTransform;

        TextMeshProUGUI brandTitle = UguiFactory.CreateText(
            "BrandTitle",
            headerBar.transform,
            "凡尘模组盒子 v1.4.2",
            InkGoldTheme.FontModalTitle,
            InkGoldTheme.TextGold,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(brandTitle.gameObject, preferredWidth: 204f, minWidth: 204f, preferredHeight: 34f, flexibleWidth: 0f, flexibleHeight: 0f);

        var (profBtn, _, _, profLbl) = UguiFactory.CreateOutlinedButton(
            "ProfileSwitcherBtn",
            headerBar.transform,
            "方案：默认方案",
            width: 196f,
            height: 34f,
            onClick: ToggleProfileSelectorBar);
        _profileBtnLabel = profLbl;
        _headerInteractiveRects.Add(profBtn.GetComponent<RectTransform>());

        RectTransform headerSpacer = UguiFactory.CreateRect("Spacer", headerBar.transform);
        UguiFactory.SetLayout(headerSpacer.gameObject, preferredHeight: 10f, flexibleWidth: 1f, flexibleHeight: 0f);

        // Active Download Overview Pill (left of GatewayPill; completely hidden when idle = zero clutter)
        var (dlPillRoot, _, dlPillFill) = UguiFactory.CreateFramedBox(
            "HeaderDownloadPill",
            headerBar.transform,
            InkGoldTheme.AmberFill,
            InkGoldTheme.AmberBorder,
            borderThickness: 1f,
            raycastTarget: true,
            rounded: true);
        UguiFactory.SetLayout(dlPillRoot.gameObject, preferredWidth: 124f, minWidth: 124f, preferredHeight: 30f, minHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(dlPillFill.gameObject, spacing: 6f, padLeft: 10, padRight: 10, padTop: 2, padBottom: 2, childAlignment: TextAnchor.MiddleCenter);
        UguiFactory.CreateStatusDot("DlDot", dlPillFill.transform, InkGoldTheme.AmberText, diameter: 7f);
        _headerDownloadPillLabel = UguiFactory.CreateText(
            "DlPillText",
            dlPillFill.transform,
            "下载中 (0)",
            InkGoldTheme.FontBadge,
            InkGoldTheme.AmberText,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(_headerDownloadPillLabel.gameObject, preferredHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);
        Button dlPillBtn = dlPillRoot.gameObject.AddComponent<Button>();
        dlPillBtn.targetGraphic = dlPillFill;
        dlPillBtn.navigation = new Navigation { mode = Navigation.Mode.None };
        dlPillBtn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() =>
        {
            _wsCategory = WorkshopCategoryFilter.Subscribed;
            _wsPage = 1;
            _scrollPosByName.Remove("WsCardsScroll");
            SwitchSection(1);
            RequestWorkshopBrowse(forceRefresh: false);
        })));
        _headerDownloadPillGo = dlPillRoot.gameObject;
        _headerDownloadPillGo.SetActive(false);
        _headerInteractiveRects.Add(dlPillRoot);

        // Gateway status pill (fixed 188 x 30, procedural circle dot)
        var (gwRoot, gwBorder, gwFill) = UguiFactory.CreateFramedBox(
            "GatewayPill",
            headerBar.transform,
            InkGoldTheme.BtnMutedFill,
            InkGoldTheme.BtnMutedBorder,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(gwRoot.gameObject, preferredWidth: 188f, minWidth: 188f, preferredHeight: 30f, minHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(gwFill.gameObject, spacing: 7f, padLeft: 10, padRight: 10, padTop: 2, padBottom: 2, childAlignment: TextAnchor.MiddleCenter);
        _gatewayPillBorder = gwBorder;
        _gatewayPillFill = gwFill;
        _gatewayDotImg = UguiFactory.CreateStatusDot("Dot", gwFill.transform, InkGoldTheme.TextMuted, diameter: 8f);
        _gatewayStatusLabel = UguiFactory.CreateText(
            "GatewayText",
            gwFill.transform,
            "AI 网关检测中",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            TextAlignmentOptions.MidlineLeft);
        UguiFactory.SetLayout(_gatewayStatusLabel.gameObject, preferredHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);

        var (refreshBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "RefreshBtn",
            headerBar.transform,
            "刷新",
            width: 82f,
            height: 34f,
            onClick: () =>
            {
                StandaloneModScanner.ClearScanCaches();
                WorkshopThumbnailCache.Instance.InvalidateLocalThumbnails();
                InGameStateStore.Instance.ReloadAll();
                InvalidateSidebarCounts();
                _cachedHarmonyAudit = null;
                if (_activeSectionIndex == 1)
                {
                    RequestWorkshopBrowse(forceRefresh: true);
                }
                else
                {
                    ShowToast("已重新扫描本地模组与运行状态");
                    RefreshEntireModalView();
                }
            });
        _headerInteractiveRects.Add(refreshBtn.GetComponent<RectTransform>());

        var (closeModalBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "CloseModalBtn",
            headerBar.transform,
            "关闭 (ESC)",
            width: 114f,
            height: 34f,
            onClick: CloseModal);
        _headerInteractiveRects.Add(closeModalBtn.GetComponent<RectTransform>());

        CreateHorizontalDivider(modalFill.transform);

        // Collapsible Dual-Row Profile Selector & CRUD Bar (fixed 92px height when open, zero horizontal overflow)
        Image profBar = UguiFactory.CreatePanel("ProfileDropdownBar", modalFill.transform, InkGoldTheme.SubPanelSurface, raycastTarget: false);
        UguiFactory.SetLayout(profBar.gameObject, preferredHeight: 92f, minHeight: 92f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(profBar.gameObject, spacing: 6f, padLeft: 22, padRight: 22, padTop: 8, padBottom: 8, expandWidth: true, expandHeight: false);
        _profileDropdownCg = profBar.gameObject.AddComponent<CanvasGroup>();
        _profileDropdownCg.alpha = 1f;
        _profileDropdownContainer = profBar.rectTransform;
        _profileDropdownBarGo = profBar.gameObject;
        _profileDropdownBarGo.SetActive(false);

        // Gentle dismissible Self-Unsubscribed Awareness Banner (when Steam Workshop item 3863786193 is unsubscribed)
        var (selfUnsubRoot, _, selfUnsubFill) = UguiFactory.CreateFramedBox(
            "SelfUnsubscribedBanner",
            modalFill.transform,
            InkGoldTheme.AmberFill,
            InkGoldTheme.AmberBorder,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: false);
        UguiFactory.AttachSubCanvas(selfUnsubRoot.gameObject, addRaycaster: true);
        UguiFactory.SetLayout(selfUnsubRoot.gameObject, preferredHeight: 38f, minHeight: 38f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(selfUnsubFill.gameObject, spacing: 10f, padLeft: 22, padRight: 18, childAlignment: TextAnchor.MiddleLeft);
        UguiFactory.CreateStatusDot("UnsubAmberDot", selfUnsubFill.transform, InkGoldTheme.AmberText, diameter: 8f);
        TextMeshProUGUI selfUnsubTxt = UguiFactory.CreateText(
            "SelfUnsubText",
            selfUnsubFill.transform,
            "检测到您已在 Steam 取消订阅本盒子，如需彻底清理本地组件可点此一键卸载。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.AmberText,
            TextAlignmentOptions.MidlineLeft);
        UguiFactory.SetLayout(selfUnsubTxt.gameObject, preferredHeight: 28f, flexibleWidth: 1f);
        UguiFactory.CreateOutlinedButton(
            "JumpSelfUninstallBtn",
            selfUnsubFill.transform,
            "前往一键卸载",
            width: 124f,
            height: 28f,
            primaryGold: true,
            onClick: () =>
            {
                SwitchSection(6);
                OpenSelfUninstallDialog();
            });
        UguiFactory.CreateOutlinedButton(
            "DismissSelfUnsubBtn",
            selfUnsubFill.transform,
            "关闭提示",
            width: 86f,
            height: 28f,
            onClick: () =>
            {
                _dismissedSelfUnsubBanner = true;
                if (_selfUnsubBannerGo != null && !_selfUnsubBannerGo.WasCollected)
                {
                    _selfUnsubBannerGo.SetActive(false);
                }
            });
        _selfUnsubBannerGo = selfUnsubRoot.gameObject;
        _selfUnsubBannerGo.SetActive(false);

        // Gameplay safety banner (fixed 36px height when opened mid-save)
        var (safetyRoot, _, safetyFill) = UguiFactory.CreateFramedBox(
            "GameplaySafetyBanner",
            modalFill.transform,
            InkGoldTheme.AmberFill,
            InkGoldTheme.AmberBorder,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: false);
        UguiFactory.SetLayout(safetyRoot.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(safetyFill.gameObject, spacing: 8f, padLeft: 22, padRight: 22, childAlignment: TextAnchor.MiddleLeft);
        UguiFactory.CreateStatusDot("AmberDot", safetyFill.transform, InkGoldTheme.AmberText, diameter: 8f);
        TextMeshProUGUI safetyTxt = UguiFactory.CreateText(
            "SafetyText",
            safetyFill.transform,
            "当前处于游玩存档中：参数配置与实时热开关可立即生效；模组启停与外观变更将在保存进度并重启游戏后生效。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.AmberText,
            TextAlignmentOptions.MidlineLeft);
        UguiFactory.SetLayout(safetyTxt.gameObject, preferredHeight: 28f, flexibleWidth: 1f);
        _gameplaySafetyBannerGo = safetyRoot.gameObject;
        _gameplaySafetyBannerGo.SetActive(false);

        // Toast notification strip (isolated sub-Canvas so toast fade never dirties main modal batch)
        var (toastRoot, toastBorder, toastFill) = UguiFactory.CreateFramedBox(
            "ToastBanner",
            modalFill.transform,
            InkGoldTheme.JadeFill,
            InkGoldTheme.JadeBorder,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: false);
        UguiFactory.AttachSubCanvas(toastRoot.gameObject, addRaycaster: false);
        UguiFactory.SetLayout(toastRoot.gameObject, preferredHeight: 34f, minHeight: 34f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(toastFill.gameObject, spacing: 8f, padLeft: 22, padRight: 22, childAlignment: TextAnchor.MiddleLeft);
        _toastBorderImg = toastBorder;
        _toastFillImg = toastFill;
        _toastBannerText = UguiFactory.CreateText(
            "ToastText",
            toastFill.transform,
            "",
            InkGoldTheme.FontBadge,
            InkGoldTheme.JadeText,
            TextAlignmentOptions.MidlineLeft);
        UguiFactory.SetLayout(_toastBannerText.gameObject, preferredHeight: 28f, flexibleWidth: 1f);
        _toastCg = toastRoot.gameObject.AddComponent<CanvasGroup>();
        _toastCg.alpha = 1f;
        _toastBannerGo = toastRoot.gameObject;
        _toastBannerGo.SetActive(false);

        // 2. Main Split Workspace: Left 172px Vertical Navigation Rail (sub-Canvas) + 1px Divider + Right Content Workspace
        RectTransform mainSplit = UguiFactory.CreateRect("MainWorkspaceSplit", modalFill.transform);
        UguiFactory.SetLayout(mainSplit.gameObject, minHeight: 500f, preferredHeight: 680f, flexibleWidth: 1f, flexibleHeight: 1f);
        UguiFactory.AddHLayout(mainSplit.gameObject, spacing: 0f, expandWidth: false, expandHeight: true);

        Image leftRailBg = UguiFactory.CreatePanel("LeftSidebarRail", mainSplit, InkGoldTheme.TabStripSurface, raycastTarget: false);
        UguiFactory.AttachSubCanvas(leftRailBg.gameObject, addRaycaster: true);
        UguiFactory.SetLayout(leftRailBg.gameObject, preferredWidth: 172f, minWidth: 172f, flexibleWidth: 0f, flexibleHeight: 1f);
        UguiFactory.AddVLayout(leftRailBg.gameObject, spacing: 8f, padLeft: 8, padRight: 8, padTop: 14, padBottom: 14, childAlignment: TextAnchor.UpperCenter, expandWidth: false, expandHeight: false);
        _sidebarNavContainer = leftRailBg.rectTransform;
        Array.Clear(_sidebarNavButtons, 0, _sidebarNavButtons.Length);

        Image vDivider = UguiFactory.CreatePanel("SidebarDivider", mainSplit, InkGoldTheme.DividerLine, raycastTarget: false);
        UguiFactory.SetLayout(vDivider.gameObject, preferredWidth: 1f, minWidth: 1f, flexibleWidth: 0f, flexibleHeight: 1f);

        _sectionWorkspaceContainer = UguiFactory.CreateRect("SectionWorkspace", mainSplit);
        UguiFactory.SetLayout(_sectionWorkspaceContainer.gameObject, minWidth: 800f, preferredWidth: 1345f, flexibleWidth: 1f, flexibleHeight: 1f);
        _sectionWorkspaceCg = _sectionWorkspaceContainer.gameObject.AddComponent<CanvasGroup>();
        _sectionWorkspaceCg.alpha = 1f;
        Array.Clear(_sectionHosts, 0, _sectionHosts.Length);
        Array.Clear(_sectionHostCgs, 0, _sectionHostCgs.Length);
        Array.Clear(_sectionBuiltVersion, 0, _sectionBuiltVersion.Length);

        CreateHorizontalDivider(modalFill.transform);

        // 3. Slim 54px Bottom Dirty Action Bar (isolated sub-Canvas)
        Image footerBar = UguiFactory.CreatePanel("FooterBar", modalFill.transform, InkGoldTheme.ChromeBarSurface, raycastTarget: false);
        UguiFactory.AttachSubCanvas(footerBar.gameObject, addRaycaster: true);
        UguiFactory.SetLayout(footerBar.gameObject, preferredHeight: 54f, minHeight: 54f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(footerBar.gameObject, spacing: 12f, padLeft: 22, padRight: 20, padTop: 9, padBottom: 9, childAlignment: TextAnchor.MiddleLeft);

        _footerDotImg = UguiFactory.CreateStatusDot("StatusDot", footerBar.transform, InkGoldTheme.JadeText, diameter: 8f);
        _footerStatusText = UguiFactory.CreateText(
            "FooterStatus",
            footerBar.transform,
            "当前所有模组与角色外观状态已同步",
            InkGoldTheme.FontBody,
            InkGoldTheme.TextSecondary,
            TextAlignmentOptions.MidlineLeft);
        UguiFactory.SetLayout(_footerStatusText.gameObject, preferredHeight: 34f, minWidth: 360f, flexibleWidth: 1f, flexibleHeight: 0f);

        var (revBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "RevertChangesBtn",
            footerBar.transform,
            "撤销变更",
            width: 108f,
            height: 36f,
            onClick: () =>
            {
                InGameStateStore.Instance.RevertPendingChanges();
                ShowToast("已撤销本次未保存的启停与外观变更");
                RefreshEntireModalView();
            });
        _revertBtn = revBtn;

        UguiFactory.CreateOutlinedButton(
            "OpenDesktopBtn",
            footerBar.transform,
            "打开桌面盒子",
            width: 136f,
            height: 36f,
            onClick: () =>
            {
                InGameStateStore.Instance.OpenDesktopManager(out string msg);
                ShowToast(msg);
            });

        var (srBtn, srBorder, srFill, srLbl) = UguiFactory.CreateOutlinedButton(
            "SaveAndRestartBtn",
            footerBar.transform,
            "保存并重启游戏",
            width: 176f,
            height: 36f,
            primaryGold: true,
            onClick: OnSaveAndRestartClicked);
        _saveRestartBtnRoot = srBtn.GetComponent<RectTransform>();
        _saveRestartBorder = srBorder;
        _saveRestartFill = srFill;
        _saveRestartLabel = srLbl;
        _saveRestartStyleInitialized = false;

        BuildConfirmOverlay(windowRoot);
        BuildSelfUninstallOverlay(windowRoot);
        _modalBackdropGo.SetActive(false);
    }

    [HideFromIl2Cpp]
    private void RefreshSelfUnsubscribedBanner()
    {
        if (_selfUnsubBannerGo == null || _selfUnsubBannerGo.WasCollected)
        {
            return;
        }
        bool show = !_dismissedSelfUnsubBanner && SteamWorkshopService.Instance.IsSelfWorkshopItemUnsubscribed();
        if (_selfUnsubBannerGo.activeSelf != show)
        {
            _selfUnsubBannerGo.SetActive(show);
        }
    }

    [HideFromIl2Cpp]
    private void BuildSelfUninstallOverlay(Transform modalParent)
    {
        Image veil = UguiFactory.CreatePanel("SelfUninstallOverlay", modalParent, new Color(0.02f, 0.02f, 0.02f, 0.88f), raycastTarget: true);
        UguiFactory.AttachSubCanvas(veil.gameObject, addRaycaster: true);
        UguiFactory.StretchFull(veil.rectTransform);
        _selfUninstallOverlayCg = veil.gameObject.AddComponent<CanvasGroup>();
        _selfUninstallOverlayCg.alpha = 1f;

        var (dialogRoot, _, dialogBody) = UguiFactory.CreateFramedBox(
            "SelfUninstallDialog",
            veil.transform,
            InkGoldTheme.ModalSurface,
            InkGoldTheme.RoseBorder,
            borderThickness: 1f,
            raycastTarget: true,
            rounded: true);

        dialogRoot.anchorMin = new Vector2(0.5f, 0.5f);
        dialogRoot.anchorMax = new Vector2(0.5f, 0.5f);
        dialogRoot.pivot = new Vector2(0.5f, 0.5f);
        dialogRoot.sizeDelta = new Vector2(680f, 344f);

        UguiFactory.AddVLayout(dialogBody.gameObject, spacing: 12f, padLeft: 26, padRight: 26, padTop: 22, padBottom: 22, expandWidth: true, expandHeight: false);

        TextMeshProUGUI titleTmp = UguiFactory.CreateText(
            "SelfUninstallTitle",
            dialogBody.transform,
            "确认卸载凡尘模组盒子？",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.RoseText,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(titleTmp.gameObject, preferredHeight: 28f, minHeight: 28f);

        TextMeshProUGUI descTmp = UguiFactory.CreateText(
            "SelfUninstallDesc",
            dialogBody.transform,
            "即将退出游戏并彻底移除凡尘模组盒子本体组件（Patcher、游戏内插件、重启助手与盒子缓存）。\n与「还原纯净原版」不同：卸载盒子会完整保留您的游戏存档、BepInEx 底座以及所有其他已装模组。",
            InkGoldTheme.FontBody,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.TopLeft,
            wordWrap: true);
        UguiFactory.SetLayout(descTmp.gameObject, preferredHeight: 74f, minHeight: 68f);

        // Option 1: Cleanup box cfg
        var (opt1Root, _, opt1Fill) = UguiFactory.CreateFramedBox("OptCleanupCfgRow", dialogBody.transform, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(opt1Root.gameObject, preferredHeight: 42f, minHeight: 42f);
        UguiFactory.AddHLayout(opt1Fill.gameObject, spacing: 10f, padLeft: 14, padRight: 14, childAlignment: TextAnchor.MiddleLeft);
        TextMeshProUGUI opt1Txt = UguiFactory.CreateText(
            "Opt1Label",
            opt1Fill.transform,
            "同时清理盒子配置文件（com.fanchen.modmanager.ingame.cfg）",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary);
        UguiFactory.SetLayout(opt1Txt.gameObject, preferredHeight: 24f, flexibleWidth: 1f);
        _selfUninstallCleanupCfgSwitch = UguiFactory.CreatePillSwitchWithHandle(
            "OptCleanupCfgSwitch",
            opt1Fill.transform,
            isOn: _selfUninstallCleanupCfg,
            onToggle: () =>
            {
                _selfUninstallCleanupCfg = !_selfUninstallCleanupCfg;
                _selfUninstallCleanupCfgSwitch?.SetState(_selfUninstallCleanupCfg, isPendingRestart: false, animate: true);
            });

        // Option 2: Unsubscribe Steam Workshop self item
        var (opt2Root, _, opt2Fill) = UguiFactory.CreateFramedBox("OptUnsubWorkshopRow", dialogBody.transform, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(opt2Root.gameObject, preferredHeight: 42f, minHeight: 42f);
        UguiFactory.AddHLayout(opt2Fill.gameObject, spacing: 10f, padLeft: 14, padRight: 14, childAlignment: TextAnchor.MiddleLeft);
        TextMeshProUGUI opt2Txt = UguiFactory.CreateText(
            "Opt2Label",
            opt2Fill.transform,
            "同时在 Steam 取消订阅本盒子（防止后续误点工坊安装脚本重装）",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary);
        UguiFactory.SetLayout(opt2Txt.gameObject, preferredHeight: 24f, flexibleWidth: 1f);
        _selfUninstallUnsubSwitch = UguiFactory.CreatePillSwitchWithHandle(
            "OptUnsubWorkshopSwitch",
            opt2Fill.transform,
            isOn: _selfUninstallUnsubWorkshop,
            onToggle: () =>
            {
                _selfUninstallUnsubWorkshop = !_selfUninstallUnsubWorkshop;
                _selfUninstallUnsubSwitch?.SetState(_selfUninstallUnsubWorkshop, isPendingRestart: false, animate: true);
            });

        RectTransform btnRow = UguiFactory.CreateRect("SelfUninstallBtnRow", dialogBody.transform);
        UguiFactory.SetLayout(btnRow.gameObject, preferredHeight: 38f, minHeight: 38f);
        UguiFactory.AddHLayout(btnRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleRight);

        RectTransform sp = UguiFactory.CreateRect("Spacer", btnRow);
        UguiFactory.SetLayout(sp.gameObject, preferredHeight: 10f, flexibleWidth: 1f);

        UguiFactory.CreateOutlinedButton(
            "SelfUninstallCancelBtn",
            btnRow,
            "取消",
            width: 96f,
            height: 36f,
            onClick: CloseSelfUninstallDialog,
            isOverlayWidget: true);

        UguiFactory.CreateOutlinedButton(
            "SelfUninstallAndRelaunchBtn",
            btnRow,
            "卸载并重启游戏",
            width: 150f,
            height: 36f,
            onClick: () => ExecuteSelfUninstallConfirmed(relaunchGame: true),
            isOverlayWidget: true);

        CreateDangerOutlinedButton(
            "SelfUninstallConfirmBtn",
            btnRow,
            "确认卸载并退出",
            width: 156f,
            height: 36f,
            armed: true,
            onClick: () => ExecuteSelfUninstallConfirmed(relaunchGame: false),
            isOverlayWidget: true);

        _selfUninstallOverlayGo = veil.gameObject;
        _selfUninstallOverlayGo.SetActive(false);
    }

    [HideFromIl2Cpp]
    private void OpenSelfUninstallDialog()
    {
        if (_selfUninstallOverlayGo == null || _selfUninstallOverlayGo.WasCollected)
        {
            return;
        }
        _selfUninstallCleanupCfg = true;
        _selfUninstallUnsubWorkshop = !SteamWorkshopService.Instance.IsSelfWorkshopItemUnsubscribed();
        _selfUninstallCleanupCfgSwitch?.SetState(_selfUninstallCleanupCfg, isPendingRestart: false, animate: false);
        _selfUninstallUnsubSwitch?.SetState(_selfUninstallUnsubWorkshop, isPendingRestart: false, animate: false);

        UiMotionKit.CancelTweensFor(_selfUninstallOverlayCg);
        _selfUninstallOverlayGo.SetActive(true);
        if (_selfUninstallOverlayCg != null && !_selfUninstallOverlayCg.WasCollected)
        {
            _selfUninstallOverlayCg.blocksRaycasts = true;
            _selfUninstallOverlayCg.alpha = 0f;
            UiMotionKit.TweenAlphaExp(_selfUninstallOverlayCg, 1f, lambda: 34f);
        }
    }

    [HideFromIl2Cpp]
    private void CloseSelfUninstallDialog()
    {
        if (_selfUninstallOverlayGo == null || _selfUninstallOverlayGo.WasCollected || !_selfUninstallOverlayGo.activeSelf)
        {
            return;
        }
        if (_selfUninstallOverlayCg != null && !_selfUninstallOverlayCg.WasCollected)
        {
            _selfUninstallOverlayCg.blocksRaycasts = false;
            UiMotionKit.TweenAlphaExp(_selfUninstallOverlayCg, 0f, lambda: 36f, deactivateOnComplete: true);
        }
        else
        {
            _selfUninstallOverlayGo.SetActive(false);
        }
    }

    [HideFromIl2Cpp]
    private void ExecuteSelfUninstallConfirmed(bool relaunchGame)
    {
        CloseSelfUninstallDialog();
        bool ok = InGameStateStore.Instance.LaunchSelfUninstall(
            cleanupCfg: _selfUninstallCleanupCfg,
            unsubscribeWorkshop: _selfUninstallUnsubWorkshop,
            relaunchGame: relaunchGame,
            out string msg);
        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg), isWarning: !ok);
    }

    [HideFromIl2Cpp]
    private void BuildConfirmOverlay(Transform modalParent)
    {
        Image veil = UguiFactory.CreatePanel("ConfirmOverlay", modalParent, new Color(0.02f, 0.02f, 0.02f, 0.86f), raycastTarget: true);
        UguiFactory.AttachSubCanvas(veil.gameObject, addRaycaster: true);
        UguiFactory.StretchFull(veil.rectTransform);
        _confirmOverlayCg = veil.gameObject.AddComponent<CanvasGroup>();
        _confirmOverlayCg.alpha = 1f;

        var (dialogRoot, _, dialogBody) = UguiFactory.CreateFramedBox(
            "ConfirmDialog",
            veil.transform,
            InkGoldTheme.ModalSurface,
            InkGoldTheme.CardBorderGold,
            borderThickness: 1f,
            raycastTarget: true,
            rounded: true);

        dialogRoot.anchorMin = new Vector2(0.5f, 0.5f);
        dialogRoot.anchorMax = new Vector2(0.5f, 0.5f);
        dialogRoot.pivot = new Vector2(0.5f, 0.5f);
        dialogRoot.sizeDelta = new Vector2(650f, 254f);

        UguiFactory.AddVLayout(dialogBody.gameObject, spacing: 14f, padLeft: 26, padRight: 26, padTop: 22, padBottom: 22, expandWidth: true, expandHeight: false);

        _confirmTitleText = UguiFactory.CreateText(
            "Title",
            dialogBody.transform,
            "确认重启游戏？",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.AmberText,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(_confirmTitleText.gameObject, preferredHeight: 28f, minHeight: 28f);

        _confirmDescText = UguiFactory.CreateText(
            "Desc",
            dialogBody.transform,
            "",
            InkGoldTheme.FontBody,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.TopLeft,
            wordWrap: true);
        UguiFactory.SetLayout(_confirmDescText.gameObject, preferredHeight: 98f, minHeight: 86f, flexibleHeight: 1f);

        RectTransform btnRow = UguiFactory.CreateRect("BtnRow", dialogBody.transform);
        UguiFactory.SetLayout(btnRow.gameObject, preferredHeight: 38f, minHeight: 38f);
        UguiFactory.AddHLayout(btnRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleRight);

        RectTransform rowSpacer = UguiFactory.CreateRect("Spacer", btnRow);
        UguiFactory.SetLayout(rowSpacer.gameObject, preferredHeight: 10f, flexibleWidth: 1f);

        UguiFactory.CreateOutlinedButton(
            "CancelBtn",
            btnRow,
            "取消",
            width: 96f,
            height: 36f,
            onClick: CloseConfirmDialog,
            isOverlayWidget: true);

        var (queueBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "QueueOnlyBtn",
            btnRow,
            "仅保存队列（下次启动生效）",
            width: 228f,
            height: 36f,
            onClick: () =>
            {
                CloseConfirmDialog();
                InGameStateStore.Instance.WritePendingOpsQueueToDisk("ingame_queue_for_next_launch", out string msg);
                ShowToast(msg);
                RefreshChromeSidebarAndFooter();
            },
            isOverlayWidget: true);
        _confirmQueueOnlyBtnGo = queueBtn.gameObject;

        var (_, _, _, primaryLbl) = UguiFactory.CreateOutlinedButton(
            "ConfirmPrimaryBtn",
            btnRow,
            "确认立即重启",
            width: 162f,
            height: 36f,
            primaryGold: true,
            onClick: () =>
            {
                CloseConfirmDialog();
                _pendingConfirmAction?.Invoke();
            },
            isOverlayWidget: true);
        _confirmPrimaryBtnLabel = primaryLbl;

        _confirmOverlayGo = veil.gameObject;
        _confirmOverlayGo.SetActive(false);
    }

    [HideFromIl2Cpp]
    private void CloseConfirmDialog()
    {
        if (_confirmOverlayGo == null || _confirmOverlayGo.WasCollected || !_confirmOverlayGo.activeSelf)
        {
            return;
        }
        if (_confirmOverlayCg != null && !_confirmOverlayCg.WasCollected)
        {
            _confirmOverlayCg.blocksRaycasts = false;
            UiMotionKit.TweenAlphaExp(_confirmOverlayCg, 0f, lambda: 36f, deactivateOnComplete: true);
        }
        else
        {
            _confirmOverlayGo.SetActive(false);
        }
    }

    [HideFromIl2Cpp]
    private void OpenConfirmDialog(string title, string description, string primaryLabel, bool showQueueOnlyButton, Action onConfirm)
    {
        if (_confirmOverlayGo == null)
        {
            onConfirm();
            return;
        }

        if (_confirmTitleText != null) _confirmTitleText.text = title;
        if (_confirmDescText != null) _confirmDescText.text = description;
        if (_confirmPrimaryBtnLabel != null) _confirmPrimaryBtnLabel.text = primaryLabel;
        if (_confirmQueueOnlyBtnGo != null) _confirmQueueOnlyBtnGo.SetActive(showQueueOnlyButton);
        _pendingConfirmAction = onConfirm;
        UiMotionKit.CancelTweensFor(_confirmOverlayCg);
        _confirmOverlayGo.SetActive(true);
        if (_confirmOverlayCg != null && !_confirmOverlayCg.WasCollected)
        {
            _confirmOverlayCg.blocksRaycasts = true;
            _confirmOverlayCg.alpha = 0f;
            UiMotionKit.TweenAlphaExp(_confirmOverlayCg, 1f, lambda: 34f);
        }
    }

    [HideFromIl2Cpp]
    private static void CreateHorizontalDivider(Transform parent)
    {
        Image line = UguiFactory.CreatePanel("Divider", parent, InkGoldTheme.DividerLine, raycastTarget: false);
        UguiFactory.SetLayout(line.gameObject, preferredHeight: 1f, minHeight: 1f, flexibleWidth: 1f, flexibleHeight: 0f);
    }

    [HideFromIl2Cpp]
    private void ToggleProfileSelectorBar()
    {
        if (_profileDropdownBarGo == null || _profileDropdownContainer == null)
        {
            return;
        }

        bool nextActive = !_profileDropdownBarGo.activeSelf;
        UiMotionKit.CancelTweensFor(_profileDropdownCg);
        if (nextActive)
        {
            _profileDropdownBarGo.SetActive(true);
            RebuildProfileSelectorButtons();
            if (_profileDropdownCg != null && !_profileDropdownCg.WasCollected)
            {
                _profileDropdownCg.alpha = 0f;
                UiMotionKit.TweenAlphaExp(_profileDropdownCg, 1f, lambda: 34f);
            }
        }
        else if (_profileDropdownCg != null && !_profileDropdownCg.WasCollected)
        {
            UiMotionKit.TweenAlphaExp(_profileDropdownCg, 0f, lambda: 36f, deactivateOnComplete: true);
        }
        else
        {
            _profileDropdownBarGo.SetActive(false);
        }
    }

    [HideFromIl2Cpp]
    private void RebuildProfileSelectorButtons()
    {
        if (_profileDropdownContainer == null)
        {
            return;
        }

        UguiFactory.ClearChildren(_profileDropdownContainer);
        InGameStateStore store = InGameStateStore.Instance;

        // Row 1 (36px): Quick Profile Switcher Pills (capped to avoid exceeding 1520px width)
        RectTransform switchRow = UguiFactory.CreateRect("ProfileSwitchRow", _profileDropdownContainer);
        UguiFactory.SetLayout(switchRow.gameObject, preferredHeight: 34f, minHeight: 34f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(switchRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI hint = UguiFactory.CreateText(
            "Hint",
            switchRow,
            "切换方案：",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            bold: true);
        UguiFactory.SetLayout(hint.gameObject, preferredWidth: 86f, minWidth: 86f, preferredHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);

        List<CatalogProfileEntry> displayProfiles = store.Catalog.Profiles.Take(7).ToList();
        CatalogProfileEntry? activeProfileEntry = store.Catalog.Profiles.FirstOrDefault(p =>
            string.Equals(p.Name, store.EffectiveActiveProfile, StringComparison.Ordinal));
        if (activeProfileEntry != null && displayProfiles.All(p => !string.Equals(p.Name, activeProfileEntry.Name, StringComparison.Ordinal)))
        {
            if (displayProfiles.Count >= 7)
            {
                displayProfiles[displayProfiles.Count - 1] = activeProfileEntry;
            }
            else
            {
                displayProfiles.Add(activeProfileEntry);
            }
        }

        foreach (CatalogProfileEntry prof in displayProfiles)
        {
            CatalogProfileEntry captured = prof;
            bool isCurrent = string.Equals(store.EffectiveActiveProfile, captured.Name, StringComparison.Ordinal);
            UguiFactory.CreateOutlinedButton(
                $"Prof_{captured.Name}",
                switchRow,
                isCurrent ? $"[当前] {captured.Name}" : captured.Name,
                width: 152f,
                height: 32f,
                activeState: isCurrent,
                onClick: () =>
                {
                    store.ApplyProfilePending(captured);
                    bool liveSynced = store.TryApplyProfileAvatarsLive(captured, out int liveAvatars, out _);
                    if (_profileDropdownBarGo != null)
                    {
                        _profileDropdownBarGo.SetActive(false);
                    }
                    if (liveSynced && liveAvatars > 0)
                    {
                        string msg = store.PendingRestartCount > 0
                            ? $"已选用方案「{captured.Name}」：已即时应用 {liveAvatars} 位角色外观，其余功能扩展将在保存并重启后生效"
                            : $"已选用方案「{captured.Name}」：已即时应用 {liveAvatars} 位角色外观（免重启生效）";
                        ShowToast(msg);
                    }
                    else
                    {
                        ShowToast($"已选用方案「{captured.Name}」（点击底栏保存并重启后生效）");
                    }
                    RefreshEntireModalView();
                });
        }

        if (store.Catalog.Profiles.Count > displayProfiles.Count)
        {
            TextMeshProUGUI moreHint = UguiFactory.CreateText(
                "MoreProfilesHint",
                switchRow,
                $"等共 {store.Catalog.Profiles.Count} 个方案",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextMuted);
            UguiFactory.SetLayout(moreHint.gameObject, preferredWidth: 112f, minWidth: 90f, preferredHeight: 28f, flexibleWidth: 0f, flexibleHeight: 0f);
        }

        // Row 2 (36px): Create / Overwrite / Delete Custom Profile Controls (builtin profiles strictly protected)
        RectTransform manageRow = UguiFactory.CreateRect("ProfileManageRow", _profileDropdownContainer);
        UguiFactory.SetLayout(manageRow.gameObject, preferredHeight: 34f, minHeight: 34f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(manageRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI manageLbl = UguiFactory.CreateText(
            "ManageLbl",
            manageRow,
            "管理方案：",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            bold: true);
        UguiFactory.SetLayout(manageLbl.gameObject, preferredWidth: 86f, minWidth: 86f, preferredHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);

        var (_, headerProfInput) = UguiFactory.CreateFramedInputField(
            "HeaderNewProfileInput",
            manageRow,
            _headerProfileNameDraft,
            "输入新方案名称（如：语音沉浸 / 外观精选）...",
            width: 280f,
            height: 32f,
            flexibleWidth: false,
            onValueChanged: v => _headerProfileNameDraft = v);

        UguiFactory.CreateOutlinedButton(
            "HeaderSaveNewProfileBtn",
            manageRow,
            "新建保存",
            width: 108f,
            height: 32f,
            primaryGold: true,
            onClick: () =>
            {
                string rawName = headerProfInput.text?.Trim() ?? "";
                bool ok = store.SaveCurrentAsNewProfile(rawName, out string msg);
                if (ok)
                {
                    _headerProfileNameDraft = "";
                }
                ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg), isWarning: !ok);
                RefreshEntireModalView();
            });

        UguiFactory.CreateOutlinedButton(
            "HeaderShareCodeJumpBtn",
            manageRow,
            "方案分享码",
            width: 112f,
            height: 32f,
            onClick: () =>
            {
                if (_profileDropdownBarGo != null)
                {
                    _profileDropdownBarGo.SetActive(false);
                }
                SwitchSection(6);
            });

        bool isActiveBuiltin = activeProfileEntry == null ||
                               activeProfileEntry.Builtin ||
                               string.Equals(store.EffectiveActiveProfile, "纯净原版", StringComparison.Ordinal);

        if (!isActiveBuiltin)
        {
            string activeName = store.EffectiveActiveProfile;
            UguiFactory.CreateOutlinedButton(
                "HeaderOverwriteProfileBtn",
                manageRow,
                "覆盖更新当前方案",
                width: 156f,
                height: 32f,
                onClick: () =>
                {
                    bool ok = store.SaveCurrentAsNewProfile(activeName, out string msg);
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg), isWarning: !ok);
                    RefreshEntireModalView();
                });

            UguiFactory.CreateOutlinedButton(
                "HeaderDeleteProfileBtn",
                manageRow,
                "删除当前方案",
                width: 126f,
                height: 32f,
                onClick: () =>
                {
                    bool ok = store.DeleteCustomProfile(activeName, out string msg);
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg), isWarning: !ok);
                    RefreshEntireModalView();
                });
        }
        else
        {
            TextMeshProUGUI lockHint = UguiFactory.CreateText(
                "BuiltinProfileLockHint",
                manageRow,
                "当前为内置受保护方案，不可覆盖或删除；输入新名称可另存为自定义方案。",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextMuted);
            UguiFactory.SetLayout(lockHint.gameObject, preferredHeight: 28f, flexibleWidth: 1f, flexibleHeight: 0f);
        }
    }

    [HideFromIl2Cpp]
    private RectTransform? GetActiveSectionScope()
    {
        if (_activeSectionIndex >= 0 && _activeSectionIndex < _sectionHosts.Length)
        {
            RectTransform? host = _sectionHosts[_activeSectionIndex];
            if (host != null && !host.WasCollected)
            {
                return host;
            }
        }
        return _sectionWorkspaceContainer;
    }

    [HideFromIl2Cpp]
    private RectTransform EnsureSectionHost(int index)
    {
        RectTransform? existing = _sectionHosts[index];
        if (existing != null && !existing.WasCollected)
        {
            return existing;
        }

        RectTransform host = UguiFactory.CreateRect($"SectionHost_{index}", _sectionWorkspaceContainer!);
        UguiFactory.StretchFull(host);
        CanvasGroup cg = host.gameObject.AddComponent<CanvasGroup>();
        cg.alpha = 1f;
        _sectionHosts[index] = host;
        _sectionHostCgs[index] = cg;
        return host;
    }

    [HideFromIl2Cpp]
    private void ResetSectionLocalRefs(int index)
    {
        switch (index)
        {
            case 0:
                _installedCardVisuals.Clear();
                _installedCardHandles.Clear();
                _installedFilterLabels.Clear();
                _installedInspectorPaneFill = null;
                _installedInspectorCg = null;
                _installedDescBodyTmp = null;
                _installedDescBodyModId = null;
                break;
            case 1:
                _workshopCardVisuals.Clear();
                _workshopDetailPaneFill = null;
                _workshopDetailCg = null;
                _workshopDescBodyTmp = null;
                _workshopDescBodyFileId = 0UL;
                _liveProgressTrackers.Clear();
                _wsActiveDownloadsBannerGo = null;
                _wsActiveDownloadsBannerText = null;
                _wsActiveDownloadsRenderedCount = 0;
                break;
            case 3:
                _cfgEntriesScrollRect = null;
                break;
        }
    }

    [HideFromIl2Cpp]
    private void PlaySectionFadeIn(int index)
    {
        CanvasGroup? cg = _sectionHostCgs[index];
        if (cg != null && !cg.WasCollected)
        {
            UiMotionKit.CancelTweensFor(cg);
            cg.blocksRaycasts = true;
            cg.alpha = 0.35f;
            UiMotionKit.TweenAlphaExp(cg, 1f, lambda: 32f);
        }
    }

    [HideFromIl2Cpp]
    private void MarkSectionDirty(int index)
    {
        if (index >= 0 && index < _sectionBuiltVersion.Length)
        {
            _sectionBuiltVersion[index] = 0;
        }
    }

    [HideFromIl2Cpp]
    private void SwitchSection(int index)
    {
        int targetIdx = Mathf.Clamp(index, 0, 6);
        int oldIdx = _activeSectionIndex;
        _activeSectionIndex = targetIdx;
        _capturingHotkeyEntry = null;
        ClearArmedDangerAction();

        if (oldIdx != targetIdx && oldIdx >= 0 && oldIdx < _sectionHosts.Length)
        {
            RectTransform? oldHost = _sectionHosts[oldIdx];
            if (oldHost != null && !oldHost.WasCollected)
            {
                oldHost.gameObject.SetActive(false);
            }
        }

        if (targetIdx == 1 && _wsLastResult == null && !_wsLoading)
        {
            _sectionBuiltVersion[1] = 0;
            RequestWorkshopBrowse(forceRefresh: false);
        }

        if (targetIdx == 3)
        {
            bool cfgTargetChanged =
                !string.Equals(_section3RenderedCfgPath, _selectedCfgFilePath ?? "", StringComparison.OrdinalIgnoreCase) ||
                _section3RenderedFocusFiltered != _cfgFilterFocusedOnly ||
                !string.Equals(_section3RenderedFocusSection, _cfgFocusSection ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_section3RenderedFocusKey, _cfgFocusKey ?? "", StringComparison.OrdinalIgnoreCase);
            if (cfgTargetChanged)
            {
                MarkSectionDirty(3);
            }
        }

        if (_sectionWorkspaceContainer == null)
        {
            return;
        }

        RectTransform? cachedHost = _sectionHosts[targetIdx];
        bool isCacheHit = cachedHost != null &&
                          !cachedHost.WasCollected &&
                          cachedHost.childCount > 0 &&
                          _sectionBuiltVersion[targetIdx] == _workspaceDataVersion;

        if (isCacheHit)
        {
            for (int i = 0; i < _sectionHosts.Length; i++)
            {
                RectTransform? h = _sectionHosts[i];
                if (h != null && !h.WasCollected)
                {
                    h.gameObject.SetActive(i == targetIdx);
                }
            }

            RefreshChromeSidebarAndFooter();
            RefreshActiveDownloadIndicators(allowSectionRebuild: false);

            if (targetIdx == 1)
            {
                List<WorkshopActiveDownloadEntry> activeNow = SteamWorkshopService.Instance.GetActiveDownloads();
                bool bannerChanged = (activeNow.Count > 0) != (_wsActiveDownloadsRenderedCount > 0);
                if (bannerChanged)
                {
                    RebuildSingleSectionHost(1, preserveScroll: true);
                }
                else
                {
                    TickLiveWorkshopDownloadBars();
                    if (activeNow.Count > 0 && _wsActiveDownloadsBannerText != null && !_wsActiveDownloadsBannerText.WasCollected)
                    {
                        _wsActiveDownloadsBannerText.text = FormatActiveDownloadsBannerLine(activeNow);
                    }
                }
            }

            PlaySectionFadeIn(targetIdx);
            return;
        }

        RefreshChromeSidebarAndFooter();
        RefreshActiveDownloadIndicators(allowSectionRebuild: false);
        RebuildSingleSectionHost(targetIdx, preserveScroll: false);
        PlaySectionFadeIn(targetIdx);
    }

    [HideFromIl2Cpp]
    private void SaveActiveScrollPositions(RectTransform? scope = null)
    {
        RectTransform? targetScope = scope ?? GetActiveSectionScope();
        if (targetScope == null || targetScope.WasCollected)
        {
            return;
        }
        try
        {
            var scrolls = targetScope.GetComponentsInChildren<ScrollRect>(true);
            if (scrolls == null)
            {
                return;
            }
            foreach (ScrollRect? sr in scrolls)
            {
                if (sr == null || sr.WasCollected || sr.gameObject == null)
                {
                    continue;
                }
                // Only save scroll position when content is genuinely taller than viewport;
                // prevents empty/loading ScrollViews (verticalNormalizedPosition == 0f) from jumping new lists to bottom.
                if (sr.content == null || sr.content.WasCollected ||
                    sr.viewport == null || sr.viewport.WasCollected ||
                    sr.content.rect.height <= sr.viewport.rect.height + 8f)
                {
                    continue;
                }
                string key = sr.gameObject.name;
                if (!string.IsNullOrEmpty(key))
                {
                    _scrollPosByName[key] = Mathf.Clamp01(sr.verticalNormalizedPosition);
                }
            }
        }
        catch
        {
            // Safe best-effort scroll save
        }
    }

    [HideFromIl2Cpp]
    private void RestoreSavedScrollPositions(RectTransform? scope = null)
    {
        RectTransform? targetScope = scope ?? GetActiveSectionScope();
        if (targetScope == null || targetScope.WasCollected)
        {
            return;
        }
        try
        {
            var scrolls = targetScope.GetComponentsInChildren<ScrollRect>(true);
            if (scrolls == null)
            {
                return;
            }
            foreach (ScrollRect? sr in scrolls)
            {
                if (sr == null || sr.WasCollected || sr.gameObject == null)
                {
                    continue;
                }
                if (sr.content != null && !sr.content.WasCollected)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(sr.content);
                }
                if (_scrollPosByName.TryGetValue(sr.gameObject.name, out float savedPos))
                {
                    sr.verticalNormalizedPosition = Mathf.Clamp01(savedPos);
                }
                else
                {
                    // Newly opened / cleared ScrollView must start cleanly at top (1f)
                    sr.verticalNormalizedPosition = 1f;
                }
                UiMotionKit.SyncScrollPosition(sr);
            }
        }
        catch
        {
            // Safe best-effort scroll restore
        }
    }

    [HideFromIl2Cpp]
    private void InvalidateSidebarCounts()
    {
        _cachedCfgCount = -1;
        _cachedBackupCount = -1;
    }

    [HideFromIl2Cpp]
    private void RebuildSingleSectionHost(int index, bool preserveScroll)
    {
        if (_sectionWorkspaceContainer == null || _sectionWorkspaceContainer.WasCollected)
        {
            return;
        }

        RectTransform host = EnsureSectionHost(index);
        for (int i = 0; i < _sectionHosts.Length; i++)
        {
            RectTransform? h = _sectionHosts[i];
            if (h != null && !h.WasCollected)
            {
                h.gameObject.SetActive(i == index);
            }
        }

        if (preserveScroll)
        {
            SaveActiveScrollPositions(host);
        }

        ResetSectionLocalRefs(index);
        bool hadChildren = host.childCount > 0;
        UguiFactory.ClearChildren(host);
        UiMotionKit.PruneAllDead();
        if (hadChildren)
        {
            WorkshopThumbnailCache.Instance.SweepUnreferencedEvictionsOnMainThread();
            _needsThumbnailSweepNextFrame = true;
        }

        switch (index)
        {
            case 0:
                BuildSectionInstalledMods(host);
                break;
            case 1:
                BuildSectionSteamWorkshop(host);
                break;
            case 2:
                BuildSectionUgcOverlaps(host);
                break;
            case 3:
                BuildSectionCfgEditor(host);
                _section3RenderedCfgPath = _selectedCfgFilePath ?? "";
                _section3RenderedFocusFiltered = _cfgFilterFocusedOnly;
                _section3RenderedFocusSection = _cfgFocusSection ?? "";
                _section3RenderedFocusKey = _cfgFocusKey ?? "";
                break;
            case 4:
                BuildSectionDiagnostics(host);
                break;
            case 5:
                BuildSectionAiChat(host);
                break;
            case 6:
                BuildSectionSaveVaultAndRescue(host);
                break;
        }

        _sectionBuiltVersion[index] = _workspaceDataVersion;
        long tLay0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
        RestoreSavedScrollPositions(host);
        if (_profilingFirstOpenRefresh && tLay0 != 0L)
        {
            _firstOpenRefreshBreakdown.LayoutMs = (Stopwatch.GetTimestamp() - tLay0) * (1000.0 / Stopwatch.Frequency);
        }
        _needsScrollRestoreNextFrame = true;
    }

    [HideFromIl2Cpp]
    private void RefreshEntireModalView()
    {
        // Bump global version so the 6 hidden tabs lazily rebuild on next visit without blocking this frame
        _workspaceDataVersion++;

        long tChrome0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
        RefreshChromeSidebarAndFooter();
        if (_profilingFirstOpenRefresh && tChrome0 != 0L)
        {
            _firstOpenRefreshBreakdown.ChromeMs = (Stopwatch.GetTimestamp() - tChrome0) * (1000.0 / Stopwatch.Frequency);
        }

        long tDl0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
        RefreshActiveDownloadIndicators(allowSectionRebuild: false);
        if (_profilingFirstOpenRefresh && tDl0 != 0L)
        {
            _firstOpenRefreshBreakdown.DownloadIndMs = (Stopwatch.GetTimestamp() - tDl0) * (1000.0 / Stopwatch.Frequency);
        }

        if (_profileDropdownBarGo != null && _profileDropdownBarGo.activeSelf)
        {
            RebuildProfileSelectorButtons();
        }

        if (_sectionWorkspaceContainer == null)
        {
            return;
        }

        RebuildSingleSectionHost(_activeSectionIndex, preserveScroll: true);
    }

    [HideFromIl2Cpp]
    private void RefreshChromeSidebarAndFooter()
    {
        InGameStateStore store = InGameStateStore.Instance;

        if (_profileBtnLabel != null)
        {
            string nextProfileText = $"方案：{store.EffectiveActiveProfile}";
            if (!string.Equals(_profileBtnLabel.text, nextProfileText, StringComparison.Ordinal))
            {
                _profileBtnLabel.text = nextProfileText;
            }
        }

        if (_gameplaySafetyBannerGo != null)
        {
            bool inGameplay = _openedFromGameplay || !TitleAndEscapeEntryHooks.IsTitleMainMenuActive();
            if (_gameplaySafetyBannerGo.activeSelf != inGameplay)
            {
                _gameplaySafetyBannerGo.SetActive(inGameplay);
            }
        }

        RefreshHeaderGatewayBadge();

        // Reuse 7-section Left Vertical Navigation Rail buttons in place (zero ClearChildren on tab switches)
        if (_sidebarNavContainer != null && !_sidebarNavContainer.WasCollected)
        {
            if (_cachedCfgCount < 0)
            {
                _cachedCfgCount = store.ListAvailableCfgFiles().Count;
            }
            if (_cachedBackupCount < 0)
            {
                _cachedBackupCount = store.ListSaveBackups().Count;
            }
            int cfgCount = _cachedCfgCount;
            int actionableUnresolved = store.GetActionableConflicts().Count(c => !store.IsLiveConflictResolved(c));
            int backupCount = _cachedBackupCount;
            string wsBadge = _wsLastResult is { TotalCount: > 0 }
                ? (_wsLastResult.TotalCount > 999 ? "999+" : _wsLastResult.TotalCount.ToString(CultureInfo.InvariantCulture))
                : "";

            (string Label, string? Badge, bool Warn)[] navItems =
            {
                ("已装模组", store.Catalog.Mods.Count.ToString(CultureInfo.InvariantCulture), false),
                ("创意工坊", string.IsNullOrEmpty(wsBadge) ? null : wsBadge, false),
                ("外观裁决", store.Catalog.Overlaps.Count.ToString(CultureInfo.InvariantCulture), false),
                ("参数配置", cfgCount.ToString(CultureInfo.InvariantCulture), false),
                ("冲突与诊断", actionableUnresolved.ToString(CultureInfo.InvariantCulture), actionableUnresolved > 0),
                ("AI 对话", null, false),
                ("存档与自救", backupCount > 0 ? backupCount.ToString(CultureInfo.InvariantCulture) : null, false),
            };

            bool needBuildRail = false;
            for (int i = 0; i < navItems.Length; i++)
            {
                if (_sidebarNavButtons[i] == null || !_sidebarNavButtons[i]!.IsAlive)
                {
                    needBuildRail = true;
                    break;
                }
            }

            if (needBuildRail)
            {
                UguiFactory.ClearChildren(_sidebarNavContainer);
                UiMotionKit.PruneAllDead();
                for (int i = 0; i < navItems.Length; i++)
                {
                    int capturedIdx = i;
                    _sidebarNavButtons[i] = UguiFactory.CreateSidebarNavButtonWithHandle(
                        $"Nav_{i}",
                        _sidebarNavContainer,
                        navItems[i].Label,
                        navItems[i].Badge,
                        isActive: _activeSectionIndex == i,
                        highlightWarning: navItems[i].Warn,
                        onClick: () => SwitchSection(capturedIdx));
                }
            }
            else
            {
                for (int i = 0; i < navItems.Length; i++)
                {
                    _sidebarNavButtons[i]!.SetState(
                        isActive: _activeSectionIndex == i,
                        countText: navItems[i].Badge,
                        highlightWarning: navItems[i].Warn);
                }
            }
        }

        int pendingCount = store.PendingRestartCount;
        if (_footerStatusText != null && _footerDotImg != null)
        {
            string nextFooterText = pendingCount > 0
                ? $"有 {pendingCount} 项启停或外观变更待重启游戏后生效"
                : "当前所有模组与角色外观状态已同步";
            if (!string.Equals(_footerStatusText.text, nextFooterText, StringComparison.Ordinal))
            {
                _footerDotImg.color = pendingCount > 0 ? InkGoldTheme.AmberText : InkGoldTheme.JadeText;
                _footerStatusText.text = nextFooterText;
                _footerStatusText.color = pendingCount > 0 ? InkGoldTheme.AmberText : InkGoldTheme.TextSecondary;
            }
        }

        if (_revertBtn != null && _revertBtn.interactable != (pendingCount > 0))
        {
            _revertBtn.interactable = pendingCount > 0;
        }

        if (_saveRestartBorder != null && _saveRestartFill != null && _saveRestartLabel != null)
        {
            bool dirty = pendingCount > 0;
            string nextSrText = dirty ? $"保存并重启游戏 ({pendingCount})" : "保存并重启游戏";
            if (!_saveRestartStyleInitialized ||
                _lastSaveRestartDirty != dirty ||
                !string.Equals(_saveRestartLabel.text, nextSrText, StringComparison.Ordinal))
            {
                _saveRestartStyleInitialized = true;
                _lastSaveRestartDirty = dirty;
                _saveRestartLabel.color = dirty ? InkGoldTheme.BtnPrimaryText : InkGoldTheme.TextSecondary;
                _saveRestartLabel.fontStyle = dirty ? FontStyles.Bold : FontStyles.Normal;
                _saveRestartLabel.text = nextSrText;
                if (_saveRestartBtnRoot != null && !_saveRestartBtnRoot.WasCollected)
                {
                    UiMotionKit.UpdateInteractiveColors(
                        _saveRestartBtnRoot,
                        normalBorder: dirty ? InkGoldTheme.BtnPrimaryBorder : InkGoldTheme.BtnMutedBorder,
                        hoverBorder: dirty ? InkGoldTheme.TextGold : InkGoldTheme.CardBorderGold,
                        normalFill: dirty ? InkGoldTheme.BtnPrimaryFill : InkGoldTheme.BtnNormalFill,
                        hoverFill: dirty ? InkGoldTheme.BtnPrimaryHover : InkGoldTheme.BtnHoverFill,
                        isSelected: dirty,
                        animateNow: false);
                }
                else
                {
                    _saveRestartBorder.color = dirty ? InkGoldTheme.BtnPrimaryBorder : InkGoldTheme.BtnMutedBorder;
                    _saveRestartFill.color = dirty ? InkGoldTheme.BtnPrimaryFill : InkGoldTheme.BtnNormalFill;
                }
            }
        }
    }

    [HideFromIl2Cpp]
    private void RefreshHeaderGatewayBadge()
    {
        if (_gatewayPillBorder == null || _gatewayPillFill == null || _gatewayDotImg == null || _gatewayStatusLabel == null)
        {
            return;
        }

        int nextState = InGameStateStore.Instance.IsAiGatewayOnline ? 1 : 0;
        if (_lastGatewayOnlineState == nextState)
        {
            return;
        }
        _lastGatewayOnlineState = nextState;

        if (nextState == 1)
        {
            _gatewayPillBorder.color = InkGoldTheme.JadeBorder;
            _gatewayPillFill.color = InkGoldTheme.JadeFill;
            _gatewayDotImg.color = InkGoldTheme.JadeText;
            _gatewayStatusLabel.color = InkGoldTheme.JadeText;
            _gatewayStatusLabel.text = "AI 网关 :18765 在线";
        }
        else
        {
            _gatewayPillBorder.color = InkGoldTheme.BtnMutedBorder;
            _gatewayPillFill.color = InkGoldTheme.BtnMutedFill;
            _gatewayDotImg.color = InkGoldTheme.TextMuted;
            _gatewayStatusLabel.color = InkGoldTheme.TextMuted;
            _gatewayStatusLabel.text = "AI 网关 :18765 未启动";
        }
    }

    // =========================================================================
    // SECTION 0: 已装模组 (Live C# Scan + 76px Mod Cards + 356px 3-Tab Inspector)
    // =========================================================================
    [HideFromIl2Cpp]
    private void BuildSectionInstalledMods(RectTransform parent)
    {
        InGameStateStore store = InGameStateStore.Instance;
        long tContracts0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
        store.RefreshLiveContractsAndConfigs();
        if (_profilingFirstOpenRefresh && tContracts0 != 0L)
        {
            _firstOpenRefreshBreakdown.ContractsMs = (Stopwatch.GetTimestamp() - tContracts0) * (1000.0 / Stopwatch.Frequency);
        }

        RectTransform splitRoot = UguiFactory.CreateRect("InstalledModsSplit", parent);
        UguiFactory.StretchFull(splitRoot);
        UguiFactory.AddHLayout(splitRoot.gameObject, spacing: 14f, padLeft: 16, padRight: 16, padTop: 12, padBottom: 12, expandWidth: false, expandHeight: true);

        RectTransform leftCol = UguiFactory.CreateRect("LeftModListCol", splitRoot);
        UguiFactory.SetLayout(leftCol.gameObject, minWidth: 580f, preferredWidth: 940f, flexibleWidth: 1f, flexibleHeight: 1f);
        UguiFactory.AddVLayout(leftCol.gameObject, spacing: 10f, expandWidth: true, expandHeight: false);

        // Top 38px Filter & Search Toolbar
        RectTransform filterRow = UguiFactory.CreateRect("FilterRow", leftCol);
        UguiFactory.SetLayout(filterRow.gameObject, preferredHeight: 38f, minHeight: 38f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(filterRow.gameObject, spacing: 6f, childAlignment: TextAnchor.MiddleLeft);

        int codeCount = store.Catalog.Mods.Count(m => m.IsCodeMod);
        int ugcCount = store.Catalog.Mods.Count(m => m.IsNativeUgc);
        int dirtyCount = store.Catalog.Mods.Count(store.IsModPendingRestart);

        (string Key, string Label, float Width)[] filters =
        {
            ("全部", $"全部 ({store.Catalog.Mods.Count})", 92f),
            ("功能扩展", $"功能扩展 ({codeCount})", 114f),
            ("角色外观", $"角色外观 ({ugcCount})", 114f),
            ("待重启", $"待重启 ({dirtyCount})", 98f),
        };

        _installedFilterLabels.Clear();
        foreach (var f in filters)
        {
            string filterKey = f.Key;
            bool isSelected = _modFilterCategory == filterKey;
            var (_, _, _, filterLbl) = UguiFactory.CreateOutlinedButton(
                $"Filter_{filterKey}",
                filterRow,
                f.Label,
                width: f.Width,
                height: 32f,
                activeState: isSelected,
                onClick: () =>
                {
                    _modFilterCategory = filterKey;
                    _installedPage = 1;
                    _scrollPosByName.Remove("ModListScroll");
                    RefreshEntireModalView();
                });
            _installedFilterLabels[filterKey] = filterLbl;
        }

        var (_, searchBox) = UguiFactory.CreateFramedInputField(
            "ModSearchInput",
            filterRow,
            _modSearchQuery,
            "搜索模组或角色名...",
            width: 140f,
            height: 32f,
            flexibleWidth: true);

        UguiFactory.CreateOutlinedButton(
            "ApplySearchBtn",
            filterRow,
            "筛选",
            width: 60f,
            height: 32f,
            onClick: () =>
            {
                _modSearchQuery = searchBox.text?.Trim() ?? "";
                _installedPage = 1;
                _scrollPosByName.Remove("ModListScroll");
                RefreshEntireModalView();
            });

        if (!string.IsNullOrEmpty(_modSearchQuery))
        {
            UguiFactory.CreateOutlinedButton(
                "ClearSearchBtn",
                filterRow,
                "重置",
                width: 54f,
                height: 32f,
                onClick: () =>
                {
                    _modSearchQuery = "";
                    _installedPage = 1;
                    _scrollPosByName.Remove("ModListScroll");
                    RefreshEntireModalView();
                });
        }

        long tUpdIds0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
        int knownUpdatableCount = SteamWorkshopService.Instance.GetKnownUpdatableWorkshopIds().Count;
        if (_profilingFirstOpenRefresh && tUpdIds0 != 0L)
        {
            _firstOpenRefreshBreakdown.UpdatableIdsMs = (Stopwatch.GetTimestamp() - tUpdIds0) * (1000.0 / Stopwatch.Frequency);
        }
        string updateBtnLabel = _batchUpdateCheckInFlight
            ? "检查中..."
            : (knownUpdatableCount > 0 ? $"一键更新 ({knownUpdatableCount})" : "检查更新");
        var (batchUpdateBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "BatchUpdateModsBtn",
            filterRow,
            updateBtnLabel,
            width: knownUpdatableCount > 0 ? 118f : 90f,
            height: 32f,
            primaryGold: !_batchUpdateCheckInFlight && knownUpdatableCount > 0,
            onClick: TriggerBatchCheckAndUpdateWorkshopMods);
        batchUpdateBtn.interactable = !_batchUpdateCheckInFlight;

        UguiFactory.CreateOutlinedButton(
            "OpenExternalModsDirBtn",
            filterRow,
            "外部目录",
            width: 90f,
            height: 32f,
            onClick: () =>
            {
                bool ok = store.OpenExternalModsFolder(out string msg);
                ShowToast(msg, isWarning: !ok);
            });

        List<CatalogModEntry> visibleMods = store.Catalog.Mods.Where(m =>
        {
            if (_modFilterCategory == "功能扩展" && !m.IsCodeMod) return false;
            if (_modFilterCategory == "角色外观" && !m.IsNativeUgc) return false;
            if (_modFilterCategory == "待重启" && !store.IsModPendingRestart(m)) return false;
            if (!string.IsNullOrWhiteSpace(_modSearchQuery))
            {
                bool hit = m.Name.Contains(_modSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           m.Summary.Contains(_modSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           m.Author.Contains(_modSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                           m.NpcItems.Any(n => n.DisplayName.Contains(_modSearchQuery, StringComparison.OrdinalIgnoreCase));
                if (!hit) return false;
            }
            return true;
        }).ToList();

        int totalInstalledPages = Math.Max(1, (visibleMods.Count + LargeListPageSize - 1) / LargeListPageSize);
        _installedPage = Mathf.Clamp(_installedPage, 1, totalInstalledPages);
        List<CatalogModEntry> pagedMods = visibleMods.Count > LargeListPageSize
            ? visibleMods.Skip((_installedPage - 1) * LargeListPageSize).Take(LargeListPageSize).ToList()
            : visibleMods;

        if (pagedMods.Count > 0 && (_selectedModId == null || pagedMods.All(m => m.Id != _selectedModId)))
        {
            _selectedModId = pagedMods[0].Id;
        }

        var (_, modContent) = UguiFactory.CreateVerticalScrollView("ModListScroll", leftCol, spacing: 8f, padLeft: 2, padRight: 6, padTop: 2, padBottom: 6);

        if (pagedMods.Count == 0)
        {
            RectTransform emptyBox = UguiFactory.CreateRect("EmptyBox", modContent);
            UguiFactory.SetLayout(emptyBox.gameObject, preferredHeight: 120f, minHeight: 120f);
            UguiFactory.AddVLayout(emptyBox.gameObject, spacing: 10f, padTop: 24, childAlignment: TextAnchor.UpperCenter, expandWidth: false);

            TextMeshProUGUI emptyHint = UguiFactory.CreateText(
                "EmptyModsHint",
                emptyBox,
                "当前筛选条件下暂无已安装模组，可前往左侧「创意工坊」一键订阅下载。",
                InkGoldTheme.FontBody,
                InkGoldTheme.TextMuted,
                TextAlignmentOptions.Center);
            UguiFactory.SetLayout(emptyHint.gameObject, preferredWidth: 520f, preferredHeight: 32f);

            UguiFactory.CreateOutlinedButton(
                "GoWorkshopBtn",
                emptyBox,
                "前往创意工坊",
                width: 148f,
                height: 34f,
                primaryGold: true,
                onClick: () => SwitchSection(1));
        }
        else
        {
            long tCards0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
            foreach (CatalogModEntry mod in pagedMods)
            {
                BuildModListItemCard(modContent, mod, store);
            }
            if (_profilingFirstOpenRefresh && tCards0 != 0L)
            {
                _firstOpenRefreshBreakdown.CardsMs = (Stopwatch.GetTimestamp() - tCards0) * (1000.0 / Stopwatch.Frequency);
            }
        }

        // Pagination bar only rendered when > 30 mods (keeps small lists 100% clean, caps large lists < 500 GO)
        if (visibleMods.Count > LargeListPageSize)
        {
            Image modPageBar = UguiFactory.CreatePanel("InstalledPaginationBar", leftCol, InkGoldTheme.SubPanelSurface, raycastTarget: false);
            UguiFactory.SetLayout(modPageBar.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(modPageBar.gameObject, spacing: 14f, padLeft: 12, padRight: 12, childAlignment: TextAnchor.MiddleCenter);

            Button prevBtn = UguiFactory.CreateOutlinedButton(
                "InstalledPrevPageBtn",
                modPageBar.transform,
                "上一页",
                width: 84f,
                height: 30f,
                onClick: () =>
                {
                    if (_installedPage > 1)
                    {
                        _installedPage--;
                        _scrollPosByName.Remove("ModListScroll");
                        RebuildSingleSectionHost(0, preserveScroll: false);
                    }
                }).Btn;
            prevBtn.interactable = _installedPage > 1;

            TextMeshProUGUI pageTxt = UguiFactory.CreateText(
                "InstalledPageInfo",
                modPageBar.transform,
                $"第 {_installedPage} / {totalInstalledPages} 页（共 {visibleMods.Count} 项）",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextPrimary,
                TextAlignmentOptions.Center);
            UguiFactory.SetLayout(pageTxt.gameObject, preferredWidth: 210f, minWidth: 170f, preferredHeight: 28f);

            Button nextBtn = UguiFactory.CreateOutlinedButton(
                "InstalledNextPageBtn",
                modPageBar.transform,
                "下一页",
                width: 84f,
                height: 30f,
                onClick: () =>
                {
                    if (_installedPage < totalInstalledPages)
                    {
                        _installedPage++;
                        _scrollPosByName.Remove("ModListScroll");
                        RebuildSingleSectionHost(0, preserveScroll: false);
                    }
                }).Btn;
            nextBtn.interactable = _installedPage < totalInstalledPages;
        }

        // Right 356px Fixed Inspector Pane (isolated nested sub-Canvas)
        var (inspRoot, _, inspFill) = UguiFactory.CreateFramedBox(
            "RightModInspector",
            splitRoot,
            InkGoldTheme.SubPanelSurface,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.AttachSubCanvas(inspRoot.gameObject, addRaycaster: true);
        UguiFactory.SetLayout(inspRoot.gameObject, preferredWidth: 356f, minWidth: 356f, flexibleWidth: 0f, flexibleHeight: 1f);
        _installedInspectorPaneFill = inspFill;
        _installedInspectorCg = inspRoot.gameObject.AddComponent<CanvasGroup>();
        _installedInspectorCg.alpha = 1f;

        CatalogModEntry? selectedMod = visibleMods.FirstOrDefault(m => m.Id == _selectedModId)
                                       ?? store.Catalog.Mods.FirstOrDefault(m => m.Id == _selectedModId);
        if (selectedMod != null)
        {
            long tInsp0 = _profilingFirstOpenRefresh ? Stopwatch.GetTimestamp() : 0L;
            BuildModDetailInspectorPane(inspFill.transform, selectedMod, store);
            if (_profilingFirstOpenRefresh && tInsp0 != 0L)
            {
                _firstOpenRefreshBreakdown.InspectorMs = (Stopwatch.GetTimestamp() - tInsp0) * (1000.0 / Stopwatch.Frequency);
            }
        }
        else
        {
            TextMeshProUGUI noSel = UguiFactory.CreateText(
                "NoSelection",
                inspFill.transform,
                "请在左侧选择一项模组查看详情与操作。",
                InkGoldTheme.FontBody,
                InkGoldTheme.TextMuted,
                TextAlignmentOptions.Center,
                wordWrap: true);
            UguiFactory.StretchFull(noSel.rectTransform, 18f, 18f, 18f, 18f);
        }
    }

    [HideFromIl2Cpp]
    private void SelectInstalledModIncremental(string nextModId)
    {
        string? prevId = _selectedModId;
        _selectedModId = nextModId;
        _scrollPosByName.Remove("InspectorBodyScroll");

        if (_installedInspectorPaneFill == null || _installedInspectorPaneFill.WasCollected)
        {
            RefreshEntireModalView();
            return;
        }

        if (!string.IsNullOrEmpty(prevId) && prevId != nextModId &&
            _installedCardVisuals.TryGetValue(prevId!, out var prevVis))
        {
            UiMotionKit.UpdateInteractiveColors(
                prevVis.Root,
                normalBorder: InkGoldTheme.CardBorderSubtle,
                hoverBorder: InkGoldTheme.CardBorderGold,
                normalFill: InkGoldTheme.CardNormal,
                hoverFill: InkGoldTheme.CardHover,
                isSelected: false,
                animateNow: true);
        }

        if (_installedCardVisuals.TryGetValue(nextModId, out var nextVis))
        {
            UiMotionKit.UpdateInteractiveColors(
                nextVis.Root,
                normalBorder: InkGoldTheme.CardBorderGold,
                hoverBorder: InkGoldTheme.TextGold,
                normalFill: InkGoldTheme.CardSelected,
                hoverFill: InkGoldTheme.CardSelected,
                isSelected: true,
                animateNow: true);
        }

        RebuildInstalledInspectorOnly();
    }

    [HideFromIl2Cpp]
    private void RebuildInstalledInspectorOnly()
    {
        if (_installedInspectorPaneFill == null || _installedInspectorPaneFill.WasCollected)
        {
            RefreshEntireModalView();
            return;
        }

        InGameStateStore store = InGameStateStore.Instance;
        CatalogModEntry? selectedMod = store.Catalog.Mods.FirstOrDefault(m => m.Id == _selectedModId);

        _installedDescBodyTmp = null;
        _installedDescBodyModId = null;
        bool hadInspChildren = _installedInspectorPaneFill.transform.childCount > 0;
        UguiFactory.ClearChildren(_installedInspectorPaneFill.transform);
        UiMotionKit.PruneAllDead();
        if (hadInspChildren)
        {
            WorkshopThumbnailCache.Instance.SweepUnreferencedEvictionsOnMainThread();
            _needsThumbnailSweepNextFrame = true;
        }

        // Remove existing VerticalLayoutGroup before BuildModDetailInspectorPane adds one
        VerticalLayoutGroup? oldVlg = _installedInspectorPaneFill.gameObject.GetComponent<VerticalLayoutGroup>();
        if (oldVlg != null)
        {
            UnityEngine.Object.DestroyImmediate(oldVlg);
        }

        if (selectedMod != null)
        {
            BuildModDetailInspectorPane(_installedInspectorPaneFill.transform, selectedMod, store);
        }

        if (_installedInspectorCg != null && !_installedInspectorCg.WasCollected)
        {
            _installedInspectorCg.blocksRaycasts = true;
            _installedInspectorCg.alpha = 0.30f;
            UiMotionKit.TweenAlphaExp(_installedInspectorCg, 1f, lambda: 32f);
        }
    }

    [HideFromIl2Cpp]
    private void TriggerBatchCheckAndUpdateWorkshopMods()
    {
        if (_batchUpdateCheckInFlight)
        {
            return;
        }

        _batchUpdateCheckInFlight = true;
        ShowToast("正在检查全部已订阅创意工坊模组更新，请稍候...");
        if (_activeSectionIndex == 0)
        {
            RebuildSingleSectionHost(0, preserveScroll: true);
        }

        SteamWorkshopService.Instance.RequestCheckAllSubscribedUpdatesAsync(
            autoQueueDownloads: true,
            res =>
            {
                _batchUpdateCheckInFlight = false;
                string summary = string.IsNullOrWhiteSpace(res.SummaryMessage)
                    ? (res.Ok ? "已完成创意工坊更新检查" : "检查更新失败，请确认 Steam 客户端在线")
                    : res.SummaryMessage;
                ShowToast(WorkshopFormatting.SanitizeExternalUgcText(summary), isWarning: !res.Ok);

                if (res.QueuedCount > 0)
                {
                    _sectionBuiltVersion[1] = 0;
                    RefreshActiveDownloadIndicators(allowSectionRebuild: false);
                }

                if (_isModalOpen && _activeSectionIndex == 0)
                {
                    RebuildSingleSectionHost(0, preserveScroll: true);
                }
            });
    }

    [HideFromIl2Cpp]
    private static (string Label, Color Fill, Color Border, Color Text, float Width) GetModTypeBadgeStyle(CatalogModEntry mod)
    {
        if (mod.IsMelonLoaderMod)
        {
            return ("MelonLoader 专属", InkGoldTheme.RoseFill, InkGoldTheme.RoseBorder, InkGoldTheme.RoseText, 158f);
        }
        if (mod.IsManualArchive)
        {
            return ("需手动解压", InkGoldTheme.AmberFill, InkGoldTheme.AmberBorder, InkGoldTheme.AmberText, 96f);
        }
        if (mod.IsMediaResourcePack)
        {
            return ("素材资源包", InkGoldTheme.CeladonTagFill, InkGoldTheme.CeladonTagBorder, InkGoldTheme.CeladonTagText, 96f);
        }
        if (mod.IsExternalTool)
        {
            return ("外部工具", InkGoldTheme.BtnMutedFill, InkGoldTheme.BtnMutedBorder, InkGoldTheme.TextSecondary, 82f);
        }
        if (mod.IsNativeUgc)
        {
            return (mod.PreciseTypeBadgeLabel, InkGoldTheme.CeladonTagFill, InkGoldTheme.CeladonTagBorder, InkGoldTheme.CeladonTagText, 82f);
        }
        return (mod.PreciseTypeBadgeLabel, InkGoldTheme.BronzeTagFill, InkGoldTheme.BronzeTagBorder, InkGoldTheme.BronzeTagText, 82f);
    }

    [HideFromIl2Cpp]
    private void BuildModListItemCard(RectTransform parent, CatalogModEntry mod, InGameStateStore store)
    {
        bool isSelected = mod.Id == _selectedModId;
        bool wantEnabled = store.GetEffectiveModEnabled(mod);
        bool pendingRestart = store.IsModPendingRestart(mod);
        ManagedFeatureSnapshot? liveFeature = store.FindManagedFeatureForMod(mod);

        var (cardRoot, cardBorder, cardFill) = UguiFactory.CreateFramedBox(
            $"ModCard_{mod.Id}",
            parent,
            isSelected ? InkGoldTheme.CardSelected : InkGoldTheme.CardNormal,
            isSelected ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(cardRoot.gameObject, preferredHeight: 76f, minHeight: 76f, flexibleWidth: 1f, flexibleHeight: 0f);
        _installedCardVisuals[mod.Id] = (cardRoot, cardBorder, cardFill);

        cardFill.raycastTarget = true;
        UguiFactory.AddHLayout(cardFill.gameObject, spacing: 12f, padLeft: 12, padRight: 16, padTop: 10, padBottom: 10, childAlignment: TextAnchor.MiddleLeft);

        Button selectCardBtn = cardRoot.gameObject.AddComponent<Button>();
        selectCardBtn.targetGraphic = cardFill;
        selectCardBtn.transition = Selectable.Transition.None;
        selectCardBtn.navigation = new Navigation { mode = Navigation.Mode.None };

        UiMotionKit.RegisterInteractive(
            cardRoot,
            cardBorder,
            cardFill,
            normalBorder: isSelected ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle,
            hoverBorder: isSelected ? InkGoldTheme.TextGold : InkGoldTheme.CardBorderGold,
            normalFill: isSelected ? InkGoldTheme.CardSelected : InkGoldTheme.CardNormal,
            hoverFill: isSelected ? InkGoldTheme.CardSelected : InkGoldTheme.CardHover,
            pressScale: 0.985f,
            buttonRef: selectCardBtn,
            isSelected: isSelected);

        string capturedId = mod.Id;
        selectCardBtn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() =>
        {
            NativeGameBridgeService.PlayNativeUiClickSfx();
            SelectInstalledModIncremental(capturedId);
        })));

        BuildCoverThumbnail(cardFill.transform, mod.CoverFile, mod.IsNativeUgc ? "观" : "功", 54f, mod.CoverUrl);

        RectTransform midCol = UguiFactory.CreateRect("MidInfo", cardFill.transform);
        UguiFactory.SetLayout(midCol.gameObject, minWidth: 240f, preferredHeight: 54f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(midCol.gameObject, spacing: 4f, expandWidth: true, expandHeight: false);

        RectTransform titleRow = UguiFactory.CreateRect("TitleRow", midCol);
        UguiFactory.SetLayout(titleRow.gameObject, preferredHeight: 26f, minHeight: 26f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(titleRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI nameTmp = UguiFactory.CreateText(
            "Name",
            titleRow,
            mod.Name,
            InkGoldTheme.FontCardTitle,
            wantEnabled ? InkGoldTheme.TextBright : InkGoldTheme.TextSecondary,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(nameTmp.gameObject, minWidth: 140f, preferredHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);

        var badgeStyle = GetModTypeBadgeStyle(mod);
        UguiFactory.CreateBadge(
            "CatBadge",
            titleRow,
            badgeStyle.Label,
            badgeStyle.Fill,
            badgeStyle.Border,
            badgeStyle.Text,
            width: badgeStyle.Width,
            height: 22f);

        if (mod.AffectsSave)
        {
            UguiFactory.CreateBadge(
                "AffectsSaveBadge",
                titleRow,
                "影响存档",
                InkGoldTheme.AmberFill,
                InkGoldTheme.AmberBorder,
                InkGoldTheme.AmberText,
                width: 78f,
                height: 22f);
        }

        ulong cardWid = 0UL;
        bool isCardUnsubscribedInSession = string.Equals(mod.Source, "workshop", StringComparison.OrdinalIgnoreCase) &&
                                           TryResolveInstalledWorkshopId(mod, out cardWid) &&
                                           SteamWorkshopService.Instance.IsUnsubscribedInSession(cardWid);

        RectTransform pendingBadgeRt = UguiFactory.CreateBadge(
            "PendingBadge",
            titleRow,
            wantEnabled ? "待重启启用" : "待重启停用",
            InkGoldTheme.AmberFill,
            InkGoldTheme.AmberBorder,
            InkGoldTheme.AmberText,
            width: 94f,
            height: 22f);
        TextMeshProUGUI pendingBadgeTmp = pendingBadgeRt.GetComponentInChildren<TextMeshProUGUI>(true);
        pendingBadgeRt.gameObject.SetActive(!isCardUnsubscribedInSession && pendingRestart);

        if (isCardUnsubscribedInSession)
        {
            UguiFactory.CreateBadge(
                "UnsubSessionBadge",
                titleRow,
                "已退订·重启清理",
                InkGoldTheme.RoseFill,
                InkGoldTheme.RoseBorder,
                InkGoldTheme.RoseText,
                width: 122f,
                height: 22f);
        }
        else if (liveFeature != null)
        {
            (Color lFill, Color lBorder, Color lText) = liveFeature.StateCode switch
            {
                2 => (InkGoldTheme.JadeFill, InkGoldTheme.JadeBorder, InkGoldTheme.JadeText),
                4 => (InkGoldTheme.RoseFill, InkGoldTheme.RoseBorder, InkGoldTheme.RoseText),
                1 or 3 => (InkGoldTheme.AmberFill, InkGoldTheme.AmberBorder, InkGoldTheme.AmberText),
                _ => (InkGoldTheme.BtnMutedFill, InkGoldTheme.BtnMutedBorder, InkGoldTheme.TextMuted),
            };
            UguiFactory.CreateBadge("LiveBadge", titleRow, liveFeature.StateBadgeText, lFill, lBorder, lText, width: 88f, height: 22f, withDot: true);
        }

        string summaryLine = string.IsNullOrWhiteSpace(mod.Summary) ? "已就绪模组资源" : mod.Summary;
        TextMeshProUGUI sumTmp = UguiFactory.CreateText(
            "Summary",
            midCol,
            summaryLine,
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            TextAlignmentOptions.MidlineLeft);
        UguiFactory.SetLayout(sumTmp.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);

        UguiFactory.PillSwitchHandle? switchHandle = null;
        if (mod.IsDeployable)
        {
            string capturedModIdForSwitch = mod.Id;
            switchHandle = UguiFactory.CreatePillSwitchWithHandle(
                "ModSwitch",
                cardFill.transform,
                isOn: wantEnabled,
                isPendingRestart: pendingRestart,
                onToggle: () =>
                {
                    CatalogModEntry? liveMod = store.Catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, capturedModIdForSwitch, StringComparison.Ordinal));
                    if (liveMod == null)
                    {
                        RefreshEntireModalView();
                        return;
                    }

                    bool curWant = store.GetEffectiveModEnabled(liveMod);
                    store.ToggleModLiveOrPending(liveMod, !curWant, out bool appliedLive, out string msg);
                    if (appliedLive)
                    {
                        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg));
                    }

                    // Local incremental update: zero full-section rebuild unless filtering by "待重启"
                    if (_modFilterCategory == "待重启")
                    {
                        InvalidateSidebarCounts();
                        RefreshEntireModalView();
                        return;
                    }

                    UpdateInstalledModCardIncremental(liveMod, store);
                    UpdateInstalledFilterLabels(store);
                    InvalidateSidebarCounts();
                    MarkSectionDirty(1);
                    MarkSectionDirty(2);
                    MarkSectionDirty(4);
                    RefreshChromeSidebarAndFooter();
                    if (_selectedModId != liveMod.Id)
                    {
                        SelectInstalledModIncremental(liveMod.Id);
                    }
                    else
                    {
                        RebuildInstalledInspectorOnly();
                    }
                });
        }

        _installedCardHandles[mod.Id] = new InstalledCardRuntimeHandle
        {
            Root = cardRoot,
            Border = cardBorder,
            Fill = cardFill,
            NameTmp = nameTmp,
            PendingBadgeGo = pendingBadgeRt.gameObject,
            PendingBadgeText = pendingBadgeTmp,
            SwitchHandle = switchHandle,
        };
    }

    [HideFromIl2Cpp]
    private void UpdateInstalledModCardIncremental(CatalogModEntry mod, InGameStateStore store)
    {
        if (!_installedCardHandles.TryGetValue(mod.Id, out InstalledCardRuntimeHandle? h))
        {
            return;
        }
        bool nowEnabled = store.GetEffectiveModEnabled(mod);
        bool nowPending = store.IsModPendingRestart(mod);
        if (h.NameTmp != null && !h.NameTmp.WasCollected)
        {
            h.NameTmp.color = nowEnabled ? InkGoldTheme.TextBright : InkGoldTheme.TextSecondary;
        }
        if (h.PendingBadgeGo != null && !h.PendingBadgeGo.WasCollected)
        {
            if (h.PendingBadgeGo.activeSelf != nowPending)
            {
                h.PendingBadgeGo.SetActive(nowPending);
            }
            if (nowPending && h.PendingBadgeText != null && !h.PendingBadgeText.WasCollected)
            {
                h.PendingBadgeText.text = nowEnabled ? "待重启启用" : "待重启停用";
            }
        }
        h.SwitchHandle?.SetState(nowEnabled, nowPending, animate: true);
    }

    [HideFromIl2Cpp]
    private void BuildModDetailInspectorPane(Transform paneRoot, CatalogModEntry mod, InGameStateStore store)
    {
        UguiFactory.AddVLayout(paneRoot.gameObject, spacing: 0f, expandWidth: true, expandHeight: false);

        // Inspector Sub-Tab Bar (38px locked height: 简介与教程 | 快捷调参 | 包含角色)
        Image subTabBar = UguiFactory.CreatePanel("InspSubTabBar", paneRoot, InkGoldTheme.ChromeBarSurface);
        UguiFactory.SetLayout(subTabBar.gameObject, preferredHeight: 38f, minHeight: 38f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(subTabBar.gameObject, spacing: 6f, padLeft: 10, padRight: 10, padTop: 4, padBottom: 4, childAlignment: TextAnchor.MiddleLeft);

        string? matchingCfg = FindCfgFileForMod(mod, store);
        string npcTabTitle = mod.NpcItems.Count > 0 ? $"包含角色 ({mod.NpcItems.Count})" : "包含角色";

        (int Idx, string Title, float Width)[] subTabs =
        {
            (0, "简介与教程", 108f),
            (1, "快捷调参", 96f),
            (2, npcTabTitle, 118f),
        };

        foreach (var st in subTabs)
        {
            int capturedSub = st.Idx;
            UguiFactory.CreateOutlinedButton(
                $"SubTab_{st.Idx}",
                subTabBar.transform,
                st.Title,
                width: st.Width,
                height: 30f,
                activeState: _modInspectorSubTab == capturedSub,
                onClick: () =>
                {
                    _modInspectorSubTab = capturedSub;
                    _scrollPosByName.Remove("InspectorBodyScroll");
                    RebuildInstalledInspectorOnly();
                });
        }

        CreateHorizontalDivider(paneRoot);

        var (_, inspContent) = UguiFactory.CreateVerticalScrollView("InspectorBodyScroll", paneRoot, spacing: 10f, padLeft: 14, padRight: 14, padTop: 14, padBottom: 14);

        if (_modInspectorSubTab == 1)
        {
            BuildModQuickConfigSubTab(inspContent, mod, matchingCfg);
            return;
        }

        if (_modInspectorSubTab == 2)
        {
            BuildModNpcListSubTab(inspContent, mod);
            return;
        }

        // Sub-tab 0: 简介与教程 (Header + Hot Toggle + Startup Switch + Companion Actions + Full Scrollable README)
        bool wantEnabled = store.GetEffectiveModEnabled(mod);
        bool pendingRestart = store.IsModPendingRestart(mod);
        ManagedFeatureSnapshot? liveFeature = store.FindManagedFeatureForMod(mod);

        bool isMultiLineTitle = EstimateVisualUnits(mod.Name) > 12.0f;
        float titleHeight = isMultiLineTitle ? 50f : 28f;
        float metaColHeight = titleHeight + 6f + 22f;
        float headerHeight = Mathf.Max(74f, metaColHeight + 8f);

        RectTransform topRow = UguiFactory.CreateRect("DetailHeader", inspContent);
        UguiFactory.SetLayout(topRow.gameObject, preferredHeight: headerHeight, minHeight: headerHeight, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(topRow.gameObject, spacing: 12f, childAlignment: TextAnchor.MiddleLeft);

        BuildCoverThumbnail(topRow, mod.CoverFile, mod.IsNativeUgc ? "观" : "功", 68f, mod.CoverUrl);

        RectTransform metaCol = UguiFactory.CreateRect("MetaCol", topRow);
        UguiFactory.SetLayout(metaCol.gameObject, preferredHeight: metaColHeight, minHeight: metaColHeight, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(metaCol.gameObject, spacing: 6f, expandWidth: true, expandHeight: false);

        TextMeshProUGUI titleTmp = UguiFactory.CreateText(
            "Title",
            metaCol,
            mod.Name,
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            alignment: isMultiLineTitle ? TextAlignmentOptions.TopLeft : TextAlignmentOptions.MidlineLeft,
            bold: true,
            wordWrap: true);
        titleTmp.overflowMode = TextOverflowModes.Ellipsis;
        titleTmp.maxVisibleLines = 2;
        UguiFactory.SetLayout(titleTmp.gameObject, preferredHeight: titleHeight, minHeight: titleHeight, flexibleWidth: 1f, flexibleHeight: 0f);

        string sizeTag = !string.IsNullOrEmpty(mod.FormattedSize) ? $" · {mod.FormattedSize}" : "";
        string verAuthor = $"v{mod.Version}{sizeTag}" + (string.IsNullOrWhiteSpace(mod.Author) ? "" : $" · {mod.Author}");
        TextMeshProUGUI verTmp = UguiFactory.CreateText("VerAuthor", metaCol, verAuthor, InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(verTmp.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);

        if (mod.AffectsSave || mod.IsNativeUgc || mod.IsNonDeployableSpecial)
        {
            RectTransform metaTagRow = UguiFactory.CreateRect("MetaTagRow", inspContent);
            UguiFactory.SetLayout(metaTagRow.gameObject, preferredHeight: 24f, minHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(metaTagRow.gameObject, spacing: 6f, childAlignment: TextAnchor.MiddleLeft);

            var detailBadge = GetModTypeBadgeStyle(mod);
            UguiFactory.CreateBadge(
                "DetailTypeBadge",
                metaTagRow,
                detailBadge.Label,
                detailBadge.Fill,
                detailBadge.Border,
                detailBadge.Text,
                width: detailBadge.Width,
                height: 22f);

            if (mod.AffectsSave)
            {
                UguiFactory.CreateBadge(
                    "DetailAffectsSaveBadge",
                    metaTagRow,
                    "影响存档",
                    InkGoldTheme.AmberFill,
                    InkGoldTheme.AmberBorder,
                    InkGoldTheme.AmberText,
                    width: 80f,
                    height: 22f);
            }
            else if (mod.IsPureLiveToggleableUgc)
            {
                UguiFactory.CreateBadge(
                    "DetailLiveUgcBadge",
                    metaTagRow,
                    "免重启生效",
                    InkGoldTheme.JadeFill,
                    InkGoldTheme.JadeBorder,
                    InkGoldTheme.JadeText,
                    width: 104f,
                    height: 22f);
            }
        }

        // Clear Auto-Deploy / Non-Deployable Honest Guidance Card (v1.4.0)
        if (mod.IsNonDeployableSpecial)
        {
            Color gFill;
            Color gBorder;
            Color gTitleColor;
            string gTitle;
            string gBody;

            if (mod.IsMelonLoaderMod)
            {
                gFill = InkGoldTheme.RoseFill;
                gBorder = InkGoldTheme.RoseBorder;
                gTitleColor = InkGoldTheme.RoseText;
                gTitle = "框架不兼容警告（不会自动生效）";
                gBody = "该模组基于 MelonLoader，与当前 BepInEx 底座冲突：切勿同时安装两套框架，混装极易导致游戏启动闪退！如需使用请先还原纯净原版，或改选支持 BepInEx 底座的同类模组。";
            }
            else if (mod.IsManualArchive)
            {
                gFill = InkGoldTheme.AmberFill;
                gBorder = InkGoldTheme.AmberBorder;
                gTitleColor = InkGoldTheme.AmberText;
                gTitle = "需手动解压（不会自动生效）";
                gBody = !string.IsNullOrWhiteSpace(mod.Summary)
                    ? mod.Summary
                    : "该条目包含加密或分卷压缩包，请点击下方「打开目录」按作者说明手动解压。";
            }
            else if (mod.IsMediaResourcePack)
            {
                gFill = InkGoldTheme.CeladonTagFill;
                gBorder = InkGoldTheme.CeladonTagBorder;
                gTitleColor = InkGoldTheme.CeladonTagText;
                gTitle = "手动素材包（不会自动生效）";
                gBody = !string.IsNullOrWhiteSpace(mod.Summary)
                    ? mod.Summary
                    : "该条目为素材资源或嵌套外观包，请点击下方「打开目录」按作者说明使用。";
            }
            else if (mod.IsExternalTool)
            {
                gFill = new Color(0.106f, 0.122f, 0.145f, 0.96f);
                gBorder = new Color(0.310f, 0.388f, 0.482f, 0.92f);
                gTitleColor = new Color(0.710f, 0.812f, 0.918f, 1.00f);
                gTitle = "独立外部工具（无需注入游戏）";
                gBody = !string.IsNullOrWhiteSpace(mod.Summary)
                    ? mod.Summary
                    : "该条目为独立外部程序或脚本工具，无需注入游戏进程，请点击下方「打开目录」按作者说明使用。";
            }
            else
            {
                gFill = InkGoldTheme.CardNormal;
                gBorder = InkGoldTheme.CardBorderGold;
                gTitleColor = InkGoldTheme.TextGold;
                gTitle = "特殊模组（不会自动生效）";
                gBody = !string.IsNullOrWhiteSpace(mod.Summary)
                    ? mod.Summary
                    : "该条目不可自动部署到 BepInEx/plugins，请点击下方「打开目录」按作者说明使用。";
            }

            string? extractedPwd = mod.IsManualArchive ? mod.TryExtractArchivePassword() : null;
            CreateAdaptiveGuidanceCard(
                "SpecialModGuidanceCard",
                inspContent,
                gFill,
                gBorder,
                gTitleColor,
                gTitle,
                gBody,
                unitsPerLine: 18.5f,
                copyPassword: extractedPwd,
                onCopyPassword: pwd => ShowToast($"已复制解压密码：{pwd}"));
        }
        else if (mod.IsCodeMod && mod.IsDeployable)
        {
            CreateAdaptiveGuidanceCard(
                "AutoDeployGuidanceCard",
                inspContent,
                InkGoldTheme.JadeFill,
                InkGoldTheme.JadeBorder,
                InkGoldTheme.JadeText,
                "盒子可自动部署插件文件",
                "开启开关并点击「保存并重启游戏」后，盒子会自动完成插件文件部署，通常无需手动复制 DLL；但模组内的快捷键、参数配置或配套素材，仍请留意下方作者说明。",
                unitsPerLine: 18.5f);
        }

        ulong detailWidCheck = 0UL;
        bool isDetailUnsubscribedInSession = string.Equals(mod.Source, "workshop", StringComparison.OrdinalIgnoreCase) &&
                                             TryResolveInstalledWorkshopId(mod, out detailWidCheck) &&
                                             SteamWorkshopService.Instance.IsUnsubscribedInSession(detailWidCheck);
        if (isDetailUnsubscribedInSession)
        {
            RectTransform unsubRow = UguiFactory.CreateRect("UnsubSessionRow", inspContent);
            UguiFactory.SetLayout(unsubRow.gameObject, preferredHeight: 26f, minHeight: 26f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(unsubRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);
            UguiFactory.CreateBadge(
                "DetailUnsubSessionBadge",
                unsubRow,
                "已退订·重启清理",
                InkGoldTheme.RoseFill,
                InkGoldTheme.RoseBorder,
                InkGoldTheme.RoseText,
                width: 126f,
                height: 22f);
            TextMeshProUGUI unsubTip = UguiFactory.CreateText("UnsubTip", unsubRow, "可点下方「重新订阅」撤销", InkGoldTheme.FontBadge, InkGoldTheme.RoseText);
            UguiFactory.SetLayout(unsubTip.gameObject, preferredHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);
        }

        // Zero-Restart Live Hot Toggle Card (IManagedFeaturePlugin)
        if (liveFeature != null)
        {
            bool hasMsg = !string.IsNullOrWhiteSpace(liveFeature.StatusMessage);
            float hotHeight = hasMsg ? 124f : 88f;

            var (hotRoot, _, hotFill) = UguiFactory.CreateFramedBox(
                "HotToggleCard",
                inspContent,
                InkGoldTheme.CardNormal,
                InkGoldTheme.CardBorderSubtle,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(hotRoot.gameObject, preferredHeight: hotHeight, minHeight: hotHeight);
            UguiFactory.AddVLayout(hotFill.gameObject, spacing: 6f, padLeft: 12, padRight: 12, padTop: 8, padBottom: 8, expandWidth: true, expandHeight: false);

            RectTransform hotHeader = UguiFactory.CreateRect("HotHeader", hotFill.transform);
            UguiFactory.SetLayout(hotHeader.gameObject, preferredHeight: 24f, minHeight: 24f);
            UguiFactory.AddHLayout(hotHeader.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

            TextMeshProUGUI hotTitle = UguiFactory.CreateText(
                "HotTitle",
                hotHeader,
                $"实时控制：{liveFeature.DisplayName}",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextPrimary,
                bold: true);
            UguiFactory.SetLayout(hotTitle.gameObject, preferredHeight: 22f, flexibleWidth: 1f);

            (Color sFill, Color sBorder, Color sText) = liveFeature.StateCode switch
            {
                2 => (InkGoldTheme.JadeFill, InkGoldTheme.JadeBorder, InkGoldTheme.JadeText),
                4 => (InkGoldTheme.RoseFill, InkGoldTheme.RoseBorder, InkGoldTheme.RoseText),
                _ => (InkGoldTheme.BtnMutedFill, InkGoldTheme.BtnMutedBorder, InkGoldTheme.TextSecondary),
            };
            UguiFactory.CreateBadge("StateBadge", hotHeader, liveFeature.StateBadgeText, sFill, sBorder, sText, width: 88f, height: 22f, withDot: true);

            if (hasMsg)
            {
                TextMeshProUGUI stMsg = UguiFactory.CreateText(
                    "StatusMsg",
                    hotFill.transform,
                    SteamWorkshopService.SanitizeForInGameFont(liveFeature.StatusMessage),
                    InkGoldTheme.FontBadge,
                    liveFeature.StateCode == 4 ? InkGoldTheme.RoseText : InkGoldTheme.TextSecondary,
                    wordWrap: true);
                UguiFactory.SetLayout(stMsg.gameObject, preferredHeight: 34f, minHeight: 22f);
            }

            RectTransform hotBtnRow = UguiFactory.CreateRect("HotBtnRow", hotFill.transform);
            UguiFactory.SetLayout(hotBtnRow.gameObject, preferredHeight: 32f, minHeight: 32f);
            UguiFactory.AddHLayout(hotBtnRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

            bool nextHotState = !liveFeature.DesiredEnabled;
            UguiFactory.CreateOutlinedButton(
                "HotToggleExecBtn",
                hotBtnRow,
                nextHotState ? "实时启用（免重启）" : "实时停用（免重启）",
                width: 174f,
                height: 32f,
                primaryGold: nextHotState,
                onClick: () =>
                {
                    if (liveFeature.TrySetEnabled(nextHotState, out string err))
                    {
                        store.RefreshLiveContractsAndConfigs();
                        ShowToast(nextHotState
                            ? $"已实时启用「{liveFeature.DisplayName}」"
                            : $"已实时停用「{liveFeature.DisplayName}」");
                    }
                    else
                    {
                        ShowToast($"实时切换失败：{err}", isWarning: true);
                    }
                    RefreshEntireModalView();
                });
        }

        // Startup Switch Row (only for deployable code / native UGC mods)
        if (mod.IsDeployable)
        {
            var (stRowRoot, _, stRowFill) = UguiFactory.CreateFramedBox(
                "StartupSwitchRow",
                inspContent,
                InkGoldTheme.CardNormal,
                InkGoldTheme.CardBorderSubtle,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(stRowRoot.gameObject, preferredHeight: 44f, minHeight: 44f);
            UguiFactory.AddHLayout(stRowFill.gameObject, spacing: 10f, padLeft: 12, padRight: 12, childAlignment: TextAnchor.MiddleLeft);

            string stLabel = pendingRestart
                ? (wantEnabled ? "下次启动加载（待重启启用）" : "下次启动加载（待重启停用）")
                : (wantEnabled
                    ? (mod.IsPureLiveToggleableUgc ? "当前已启用（免重启即时生效）" : "下次启动正常加载")
                    : "当前已停用");

            TextMeshProUGUI stTxt = UguiFactory.CreateText(
                "StartupLabel",
                stRowFill.transform,
                stLabel,
                InkGoldTheme.FontBadge,
                pendingRestart ? InkGoldTheme.AmberText : InkGoldTheme.TextPrimary);
            UguiFactory.SetLayout(stTxt.gameObject, preferredHeight: 26f, flexibleWidth: 1f);

            string detailModIdForSwitch = mod.Id;
            UguiFactory.CreatePillSwitch(
                "DetailPillSwitch",
                stRowFill.transform,
                isOn: wantEnabled,
                isPendingRestart: pendingRestart,
                onToggle: () =>
                {
                    CatalogModEntry? liveMod = store.Catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, detailModIdForSwitch, StringComparison.Ordinal));
                    if (liveMod == null)
                    {
                        RefreshEntireModalView();
                        return;
                    }
                    bool curWant = store.GetEffectiveModEnabled(liveMod);
                    store.ToggleModLiveOrPending(liveMod, !curWant, out bool appliedLive, out string msg);
                    if (appliedLive)
                    {
                        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg));
                    }
                    if (_modFilterCategory == "待重启")
                    {
                        InvalidateSidebarCounts();
                        RefreshEntireModalView();
                        return;
                    }
                    UpdateInstalledModCardIncremental(liveMod, store);
                    UpdateInstalledFilterLabels(store);
                    InvalidateSidebarCounts();
                    MarkSectionDirty(1);
                    MarkSectionDirty(2);
                    MarkSectionDirty(4);
                    RefreshChromeSidebarAndFooter();
                    RebuildInstalledInspectorOnly();
                });
        }

        // Companion Action Buttons (with 5s two-click confirmed Unsubscribe / Remove Local Mod)
        bool hasFolder = !string.IsNullOrWhiteSpace(mod.SourcePath) && Directory.Exists(mod.SourcePath);
        bool hasMemoryConsole = mod.RuleId == "BuWenFanChen" ||
                                mod.Name.Contains("记忆", StringComparison.OrdinalIgnoreCase) ||
                                mod.WebConsoles.Any(u => u.Contains("8848", StringComparison.Ordinal));
        ulong installedWid = 0UL;
        bool isWorkshopMod = string.Equals(mod.Source, "workshop", StringComparison.OrdinalIgnoreCase) &&
                             TryResolveInstalledWorkshopId(mod, out installedWid) &&
                             installedWid != SteamWorkshopService.SelfManagerWorkshopId;
        bool isLocalMod = string.Equals(mod.Source, "local", StringComparison.OrdinalIgnoreCase) ||
                          mod.Id.StartsWith("local:", StringComparison.OrdinalIgnoreCase);

        bool hasCfgBtn = !string.IsNullOrWhiteSpace(matchingCfg);
        if (hasCfgBtn || hasFolder || isWorkshopMod || isLocalMod)
        {
            RectTransform quickRow1 = UguiFactory.CreateRect("QuickRow1", inspContent);
            UguiFactory.SetLayout(quickRow1.gameObject, preferredHeight: 34f, minHeight: 34f);
            UguiFactory.AddHLayout(quickRow1.gameObject, spacing: 6f, childAlignment: TextAnchor.MiddleLeft);

            if (hasCfgBtn)
            {
                string targetCfg = matchingCfg!;
                UguiFactory.CreateOutlinedButton(
                    "JumpCfgBtn",
                    quickRow1,
                    "完整参数页",
                    width: (isWorkshopMod || isLocalMod) ? 96f : 112f,
                    height: 32f,
                    onClick: () =>
                    {
                        ClearCfgHotkeyFocus();
                        _selectedCfgFilePath = targetCfg;
                        _activeCfgDoc = BepInExCfgDocument.Load(targetCfg);
                        _scrollPosByName.Remove("CfgEntriesScroll");
                        MarkSectionDirty(3);
                        SwitchSection(3);
                    });
            }

            if (hasFolder)
            {
                string folder = mod.SourcePath;
                UguiFactory.CreateOutlinedButton(
                    "OpenModFolderBtn",
                    quickRow1,
                    "打开目录",
                    width: (hasCfgBtn && (isWorkshopMod || isLocalMod)) ? 86f : 104f,
                    height: 32f,
                    onClick: () => InGameStateStore.OpenFolderInExplorer(folder));
            }

            if (isWorkshopMod)
            {
                string capturedModId = mod.Id;
                string capturedModName = mod.Name;
                ulong capturedWid = installedWid;
                if (SteamWorkshopService.Instance.IsUnsubscribedInSession(capturedWid))
                {
                    UguiFactory.CreateOutlinedButton(
                        "InstalledResubBtn",
                        quickRow1,
                        "重新订阅",
                        width: 108f,
                        height: 32f,
                        primaryGold: true,
                        onClick: () =>
                        {
                            ClearArmedDangerAction();
                            bool subOk = SteamWorkshopService.Instance.SubscribeItem(capturedWid, out string subMsg);
                            if (subOk)
                            {
                                CatalogModEntry? liveMod = store.Catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, capturedModId, StringComparison.Ordinal));
                                if (liveMod != null)
                                {
                                    store.SetModEnabledPending(liveMod, true);
                                }
                                ShowToast($"已撤销退订并重新订阅「{capturedModName}」");
                            }
                            else
                            {
                                ShowToast(WorkshopFormatting.SanitizeExternalUgcText(subMsg), isWarning: true);
                            }
                            RefreshEntireModalView();
                        });
                }
                else
                {
                    string armKey = $"installed_unsub:{capturedModId}";
                    bool armed = IsDangerActionArmed(armKey);
                    CreateDangerOutlinedButton(
                        "InstalledUnsubBtn",
                        quickRow1,
                        armed ? "确认取消订阅？" : "取消订阅",
                        width: armed ? 128f : 102f,
                        height: 32f,
                        armed: armed,
                        onClick: () =>
                        {
                            if (!IsDangerActionArmed(armKey))
                            {
                                ArmDangerAction(armKey);
                                ShowToast("再次点击「确认取消订阅？」将向 Steam 退订并停用该模组（5 秒内有效）", isWarning: true);
                                RefreshEntireModalView();
                                return;
                            }

                            ClearArmedDangerAction();
                            CatalogModEntry? liveMod = store.Catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, capturedModId, StringComparison.Ordinal));
                            if (liveMod != null)
                            {
                                store.PrepareModRemovalCleanup(liveMod);
                            }
                            SteamWorkshopService.Instance.UnsubscribeItem(capturedWid, out _);
                            _selectedModId = null;
                            ShowToast("已向 Steam 取消订阅并停用该模组；如文件正在使用，退出或重启游戏后将自动清理");
                            RefreshEntireModalView();
                        });
                }
            }
            else if (isLocalMod)
            {
                string capturedLocalModId = mod.Id;
                string armKey = $"installed_remove_local:{capturedLocalModId}";
                bool armed = IsDangerActionArmed(armKey);
                CreateDangerOutlinedButton(
                    "InstalledRemoveLocalBtn",
                    quickRow1,
                    armed ? "确认移除？" : "移除本地模组",
                    width: armed ? 112f : 128f,
                    height: 32f,
                    armed: armed,
                    onClick: () =>
                    {
                        if (!IsDangerActionArmed(armKey))
                        {
                            ArmDangerAction(armKey);
                            ShowToast("再次点击「确认移除？」将停用并删除 local_mods/ 中对应目录（5 秒内有效）", isWarning: true);
                            RefreshEntireModalView();
                            return;
                        }

                        ClearArmedDangerAction();
                        CatalogModEntry? liveLocal = store.Catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, capturedLocalModId, StringComparison.Ordinal));
                        if (liveLocal == null)
                        {
                            RefreshEntireModalView();
                            return;
                        }
                        bool ok = store.RemoveLocalModSafe(liveLocal, out string remMsg);
                        if (ok)
                        {
                            _selectedModId = null;
                        }
                        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(remMsg), isWarning: !ok);
                        RefreshEntireModalView();
                    });
            }
        }

        ulong modWorkshopPageId = mod.TryGetWorkshopUlong();
        if (hasMemoryConsole || modWorkshopPageId > 0UL)
        {
            RectTransform quickRow2 = UguiFactory.CreateRect("QuickRow2", inspContent);
            UguiFactory.SetLayout(quickRow2.gameObject, preferredHeight: 34f, minHeight: 34f);
            UguiFactory.AddHLayout(quickRow2.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

            if (modWorkshopPageId > 0UL)
            {
                ulong pageWid = modWorkshopPageId;
                UguiFactory.CreateOutlinedButton(
                    "OpenWorkshopPageBtn",
                    quickRow2,
                    "工坊页",
                    width: 96f,
                    height: 32f,
                    onClick: () =>
                    {
                        SteamWorkshopService.Instance.OpenWorkshopOverlayOrUrl(pageWid, out string fb);
                        ShowToast(fb);
                    });
            }

            if (hasMemoryConsole)
            {
                UguiFactory.CreateOutlinedButton(
                    "Open8848Btn",
                    quickRow2,
                    "记忆控制台 (:8848)",
                    width: 184f,
                    height: 32f,
                    onClick: () =>
                    {
                        store.OpenMemoryConsole(out string msg);
                        ShowToast(msg);
                    });
            }
        }

        CreateHorizontalDivider(inspContent);

        TextMeshProUGUI descHead = UguiFactory.CreateText("DescHeader", inspContent, "说明与教程", InkGoldTheme.FontBody, InkGoldTheme.TextGold, bold: true);
        UguiFactory.SetLayout(descHead.gameObject, preferredHeight: 24f, minHeight: 24f);

        string readmeBody = store.GetModReadmeText(mod);
        if (!store.HasRealLocalReadme(mod) && modWorkshopPageId > 0UL)
        {
            if (_installedWorkshopDescCache.TryGetValue(modWorkshopPageId, out string? wsDesc) &&
                !string.IsNullOrWhiteSpace(wsDesc))
            {
                readmeBody = wsDesc;
            }
            else if (_installedWorkshopDescRequested.Add(modWorkshopPageId))
            {
                string capturedModIdForDesc = mod.Id;
                ulong capturedWidForDesc = modWorkshopPageId;
                SteamWorkshopService.Instance.RequestItemDetails(capturedWidForDesc, details =>
                {
                    if (details == null || string.IsNullOrWhiteSpace(details.DescriptionText))
                    {
                        return;
                    }
                    string cleanDesc = WorkshopFormatting.SanitizeExternalUgcText(details.DescriptionText);
                    if (cleanDesc.Length > 6000)
                    {
                        cleanDesc = cleanDesc.Substring(0, 6000) + "\n...(简介较长，可点击上方「工坊页」查看完整正文)";
                    }
                    _installedWorkshopDescCache[capturedWidForDesc] = cleanDesc;
                    if (_isModalOpen &&
                        _activeSectionIndex == 0 &&
                        string.Equals(_selectedModId, capturedModIdForDesc, StringComparison.Ordinal))
                    {
                        if (_installedDescBodyTmp != null && !_installedDescBodyTmp.WasCollected &&
                            string.Equals(_installedDescBodyModId, capturedModIdForDesc, StringComparison.Ordinal))
                        {
                            _installedDescBodyTmp.text = cleanDesc;
                        }
                        else
                        {
                            RebuildInstalledInspectorOnly();
                        }
                    }
                });
            }
        }

        TextMeshProUGUI descBody = UguiFactory.CreateText(
            "DescBody",
            inspContent,
            readmeBody,
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.TopLeft,
            wordWrap: true);
        ContentSizeFitter descFit = descBody.gameObject.AddComponent<ContentSizeFitter>();
        descFit.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        descFit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        _installedDescBodyTmp = descBody;
        _installedDescBodyModId = mod.Id;
    }

    [HideFromIl2Cpp]
    private void BuildModQuickConfigSubTab(RectTransform parent, CatalogModEntry mod, string? matchingCfg)
    {
        if (string.IsNullOrWhiteSpace(matchingCfg) || !File.Exists(matchingCfg))
        {
            TextMeshProUGUI empty = UguiFactory.CreateText(
                "NoQuickCfg",
                parent,
                mod.IsNativeUgc
                    ? "角色外观包无需额外参数配置，可在左侧「外观裁决」指定重叠角色立绘。"
                    : "首次保存并重启游戏加载该扩展后，将自动生成可调参数。",
                InkGoldTheme.FontBadge,
                mod.IsNativeUgc ? InkGoldTheme.TextMuted : InkGoldTheme.TextSecondary,
                wordWrap: true);
            UguiFactory.SetLayout(empty.gameObject, preferredHeight: 72f);
            return;
        }

        string cfgPath = matchingCfg!;
        BepInExCfgDocument doc = (_activeCfgDoc != null && _activeCfgDoc.FilePath.Equals(cfgPath, StringComparison.OrdinalIgnoreCase))
            ? _activeCfgDoc
            : (_activeCfgDoc = BepInExCfgDocument.Load(cfgPath));
        _selectedCfgFilePath = cfgPath;

        int totalEntries = doc.Sections.Sum(s => s.Entries.Count);
        if (totalEntries == 0)
        {
            TextMeshProUGUI emptyDoc = UguiFactory.CreateText(
                "EmptyQuickCfg",
                parent,
                "首次保存并重启游戏加载该扩展后，将自动生成可调参数。",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextSecondary,
                wordWrap: true);
            UguiFactory.SetLayout(emptyDoc.gameObject, preferredHeight: 72f);
            return;
        }

        RectTransform topActions = UguiFactory.CreateRect("QuickCfgActions", parent);
        UguiFactory.SetLayout(topActions.gameObject, preferredHeight: 34f, minHeight: 34f);
        UguiFactory.AddHLayout(topActions.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        UguiFactory.CreateOutlinedButton(
            "SaveQuickCfgBtn",
            topActions,
            "保存参数",
            width: 108f,
            height: 32f,
            primaryGold: true,
            onClick: () =>
            {
                if (doc.Save())
                {
                    ShowToast($"已保存 {doc.FileName}");
                    RefreshEntireModalView();
                }
            });

        UguiFactory.CreateOutlinedButton(
            "FullCfgEditorBtn",
            topActions,
            "展开大屏编辑",
            width: 128f,
            height: 32f,
            onClick: () =>
            {
                ClearCfgHotkeyFocus();
                _selectedCfgFilePath = cfgPath;
                _activeCfgDoc = doc;
                _scrollPosByName.Remove("CfgEntriesScroll");
                MarkSectionDirty(3);
                SwitchSection(3);
            });

        int shown = 0;
        foreach (CfgSectionModel sec in doc.Sections)
        {
            foreach (CfgEntryModel entry in sec.Entries)
            {
                if (shown >= 14) break;
                shown++;

                string cleanDesc = WorkshopFormatting.SanitizeExternalUgcText(entry.Description);
                bool hasDesc = !string.IsNullOrWhiteSpace(cleanDesc);
                float rowHeight = hasDesc ? 64f : 46f;

                var (rRoot, _, rFill) = UguiFactory.CreateFramedBox($"QC_{sec.Name}_{entry.Key}", parent, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
                UguiFactory.SetLayout(rRoot.gameObject, preferredHeight: rowHeight, minHeight: rowHeight, flexibleWidth: 1f, flexibleHeight: 0f);
                UguiFactory.AddHLayout(rFill.gameObject, spacing: 8f, padLeft: 10, padRight: 10, padTop: 6, padBottom: 6, childAlignment: TextAnchor.MiddleLeft);

                RectTransform keyCol = UguiFactory.CreateRect("KeyCol", rFill.transform);
                UguiFactory.SetLayout(keyCol.gameObject, minWidth: 150f, preferredHeight: rowHeight - 12f, flexibleWidth: 1f, flexibleHeight: 0f);
                UguiFactory.AddVLayout(keyCol.gameObject, spacing: 2f, expandWidth: true, expandHeight: false);

                string keyHeading = entry.IsModified ? $"{entry.Key} *" : entry.Key;
                TextMeshProUGUI kTxt = UguiFactory.CreateText(
                    "Key",
                    keyCol,
                    keyHeading,
                    InkGoldTheme.FontBadge,
                    entry.IsModified ? InkGoldTheme.AmberText : InkGoldTheme.TextPrimary,
                    bold: true);
                UguiFactory.SetLayout(kTxt.gameObject, preferredHeight: 22f);

                if (hasDesc)
                {
                    TextMeshProUGUI dTxt = UguiFactory.CreateText(
                        "Desc",
                        keyCol,
                        cleanDesc,
                        InkGoldTheme.FontBadge,
                        InkGoldTheme.TextSecondary);
                    UguiFactory.SetLayout(dTxt.gameObject, preferredHeight: 21f);
                }

                if (entry.Widget == CfgWidgetKind.Switch)
                {
                    bool curOn = entry.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    CfgEntryModel captured = entry;
                    UguiFactory.PillSwitchHandle? swHandle = null;
                    swHandle = UguiFactory.CreatePillSwitchWithHandle("Sw", rFill.transform, isOn: curOn, onToggle: () =>
                    {
                        bool nextOn = !captured.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                        captured.Value = nextOn ? "true" : "false";
                        swHandle?.SetState(nextOn, animate: true);
                        kTxt.text = captured.IsModified ? $"{captured.Key} *" : captured.Key;
                        kTxt.color = captured.IsModified ? InkGoldTheme.AmberText : InkGoldTheme.TextPrimary;
                    });
                }
                else
                {
                    TextMeshProUGUI vTxt = UguiFactory.CreateText("Val", rFill.transform, entry.Value, InkGoldTheme.FontBadge, InkGoldTheme.TextGold, TextAlignmentOptions.MidlineRight);
                    UguiFactory.SetLayout(vTxt.gameObject, preferredWidth: 88f, minWidth: 64f, preferredHeight: 24f);
                }
            }
        }
    }

    [HideFromIl2Cpp]
    private static void BuildModNpcListSubTab(RectTransform parent, CatalogModEntry mod)
    {
        if (mod.NpcItems.Count == 0)
        {
            TextMeshProUGUI empty = UguiFactory.CreateText(
                "NoNpcs",
                parent,
                "该模组不包含角色立绘替换条目。",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextMuted);
            UguiFactory.SetLayout(empty.gameObject, preferredHeight: 44f);
            return;
        }

        foreach (ModNpcPreviewItem npc in mod.NpcItems)
        {
            var (rowRoot, _, rowFill) = UguiFactory.CreateFramedBox($"Npc_{npc.SpaceId}_{npc.NpcId}", parent, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
            UguiFactory.SetLayout(rowRoot.gameObject, preferredHeight: 54f, minHeight: 54f);
            UguiFactory.AddHLayout(rowFill.gameObject, spacing: 10f, padLeft: 10, padRight: 10, childAlignment: TextAnchor.MiddleLeft);

            BuildCoverThumbnail(rowFill.transform, npc.PortraitFile, npc.DisplayName.Length > 0 ? npc.DisplayName.Substring(0, 1) : "立", 38f);

            TextMeshProUGUI nameLbl = UguiFactory.CreateText("Name", rowFill.transform, npc.DisplayName, InkGoldTheme.FontBody, InkGoldTheme.TextBright, bold: true);
            UguiFactory.SetLayout(nameLbl.gameObject, preferredHeight: 26f, flexibleWidth: 1f);
        }
    }

    // =========================================================================
    // SECTION 1: 创意工坊 (Flagship In-Game Steam Workshop Storefront!)
    // =========================================================================
    [HideFromIl2Cpp]
    private void RequestWorkshopBrowse(bool forceRefresh)
    {
        _wsLoading = true;
        var opts = new WorkshopQueryOptions
        {
            Category = _wsCategory,
            Sort = _wsSort,
            SearchQuery = _wsSearchQuery,
            Page = Math.Max(1, _wsPage),
            TrendDays = 7,
            ForceRefresh = forceRefresh,
        };

        int ticket = 0;
        ticket = SteamWorkshopService.Instance.RequestBrowse(opts, result =>
        {
            if (ticket != 0 && ticket != _wsActiveRequestTicket && _wsActiveRequestTicket != 0)
            {
                return;
            }
            _wsLoading = false;
            _wsLastResult = result;
            if (result.Items.Count > 0 &&
                (_selectedWorkshopFileId == 0 || result.Items.All(x => x.PublishedFileId != _selectedWorkshopFileId)))
            {
                _selectedWorkshopFileId = result.Items[0].PublishedFileId;
                TriggerLazyWorkshopDetailFetch(result.Items[0]);
            }
            _sectionBuiltVersion[1] = 0;
            if (_isModalOpen && _activeSectionIndex == 1)
            {
                RefreshChromeSidebarAndFooter();
                RebuildSingleSectionHost(1, preserveScroll: false);
            }
            else if (_isModalOpen)
            {
                RefreshChromeSidebarAndFooter();
            }
        });
        _wsActiveRequestTicket = ticket;

        if (_isModalOpen && _activeSectionIndex == 1)
        {
            RebuildSingleSectionHost(1, preserveScroll: false);
        }
    }

    [HideFromIl2Cpp]
    private void TriggerLazyWorkshopDetailFetch(WorkshopItemEntry item)
    {
        if (item.HasFullDescription || item.PublishedFileId == 0)
        {
            return;
        }

        ulong targetId = item.PublishedFileId;
        SteamWorkshopService.Instance.RequestItemDetails(targetId, details =>
        {
            if (details != null && _isModalOpen && _activeSectionIndex == 1 && _selectedWorkshopFileId == targetId)
            {
                if (_workshopDescBodyTmp != null && !_workshopDescBodyTmp.WasCollected && _workshopDescBodyFileId == targetId)
                {
                    string rawDesc = item.EffectiveDescription;
                    if (string.IsNullOrWhiteSpace(rawDesc))
                    {
                        rawDesc = "作者未填写文字简介。";
                    }
                    if (rawDesc.Length > 5500)
                    {
                        rawDesc = rawDesc.Substring(0, 5500) + "\n...(完整图文介绍可点击上方「Steam 详情页」查看)";
                    }
                    _workshopDescBodyTmp.text = SteamWorkshopService.SanitizeForInGameFont(rawDesc);
                }
                else
                {
                    RebuildWorkshopDetailOnly(item);
                }
            }
        }, targetEntry: item);
    }

    [HideFromIl2Cpp]
    private void BuildSectionSteamWorkshop(RectTransform parent)
    {
        InGameStateStore store = InGameStateStore.Instance;

        RectTransform splitRoot = UguiFactory.CreateRect("WorkshopSplit", parent);
        UguiFactory.StretchFull(splitRoot);
        UguiFactory.AddHLayout(splitRoot.gameObject, spacing: 14f, padLeft: 16, padRight: 16, padTop: 12, padBottom: 12, expandWidth: false, expandHeight: true);

        // Left Storefront Column (flexibleWidth = 1)
        RectTransform leftCol = UguiFactory.CreateRect("WsLeftCol", splitRoot);
        UguiFactory.SetLayout(leftCol.gameObject, minWidth: 580f, preferredWidth: 940f, flexibleWidth: 1f, flexibleHeight: 1f);
        UguiFactory.AddVLayout(leftCol.gameObject, spacing: 8f, expandWidth: true, expandHeight: false);

        // Row 1 (locked 36px): Category Pills + Search Box + 搜索 + 刷新
        RectTransform row1 = UguiFactory.CreateRect("WsToolbarRow1", leftCol);
        UguiFactory.SetLayout(row1.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(row1.gameObject, spacing: 6f, childAlignment: TextAnchor.MiddleLeft);

        (WorkshopCategoryFilter Cat, string Label, float Width)[] cats =
        {
            (WorkshopCategoryFilter.All, "全部", 72f),
            (WorkshopCategoryFilter.Functional, "功能扩展", 94f),
            (WorkshopCategoryFilter.Appearance, "角色外观", 94f),
            (WorkshopCategoryFilter.Subscribed, "已订阅", 84f),
        };

        foreach (var c in cats)
        {
            WorkshopCategoryFilter capturedCat = c.Cat;
            UguiFactory.CreateOutlinedButton(
                $"WsCat_{c.Cat}",
                row1,
                c.Label,
                width: c.Width,
                height: 32f,
                activeState: _wsCategory == capturedCat,
                onClick: () =>
                {
                    _wsCategory = capturedCat;
                    _wsPage = 1;
                    _scrollPosByName.Remove("WsCardsScroll");
                    RequestWorkshopBrowse(forceRefresh: false);
                });
        }

        var (_, wsSearchInput) = UguiFactory.CreateFramedInputField(
            "WsSearchInput",
            row1,
            _wsSearchQuery,
            "搜索工坊模组标题或角色...",
            width: 210f,
            height: 32f,
            flexibleWidth: true);

        UguiFactory.CreateOutlinedButton(
            "WsSearchBtn",
            row1,
            "搜索",
            width: 68f,
            height: 32f,
            primaryGold: true,
            onClick: () =>
            {
                _wsSearchQuery = wsSearchInput.text?.Trim() ?? "";
                _wsPage = 1;
                _scrollPosByName.Remove("WsCardsScroll");
                RequestWorkshopBrowse(forceRefresh: false);
            });

        UguiFactory.CreateOutlinedButton(
            "WsRefreshBtn",
            row1,
            "刷新",
            width: 68f,
            height: 32f,
            onClick: () => RequestWorkshopBrowse(forceRefresh: true));

        // Row 2 (locked 34px): Sort Pills + Total Count Status Label
        RectTransform row2 = UguiFactory.CreateRect("WsToolbarRow2", leftCol);
        UguiFactory.SetLayout(row2.gameObject, preferredHeight: 34f, minHeight: 34f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(row2.gameObject, spacing: 6f, childAlignment: TextAnchor.MiddleLeft);

        (WorkshopSortMode Sort, string Label)[] sorts =
        {
            (WorkshopSortMode.Trend, "近期热门"),
            (WorkshopSortMode.TopRated, "好评星级"),
            (WorkshopSortMode.MostSubscribed, "最多订阅"),
            (WorkshopSortMode.MostRecent, "最新发布"),
        };

        foreach (var s in sorts)
        {
            WorkshopSortMode capturedSort = s.Sort;
            UguiFactory.CreateOutlinedButton(
                $"WsSort_{s.Sort}",
                row2,
                s.Label,
                width: 92f,
                height: 30f,
                activeState: _wsSort == capturedSort,
                onClick: () =>
                {
                    _wsSort = capturedSort;
                    _wsPage = 1;
                    _scrollPosByName.Remove("WsCardsScroll");
                    RequestWorkshopBrowse(forceRefresh: false);
                });
        }

        RectTransform row2Spacer = UguiFactory.CreateRect("Spacer", row2);
        UguiFactory.SetLayout(row2Spacer.gameObject, preferredHeight: 10f, flexibleWidth: 1f);

        string statusLine = _wsLoading
            ? "正在加载创意工坊列表..."
            : (_wsLastResult is { Ok: true } okRes
                ? $"共 {okRes.TotalCount} 款模组 · {okRes.SourceLabel}"
                : (_wsLastResult?.ErrorMessage ?? "准备就绪"));

        TextMeshProUGUI countLabel = UguiFactory.CreateText(
            "WsTotalCountLabel",
            row2,
            SteamWorkshopService.SanitizeForInGameFont(statusLine),
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            TextAlignmentOptions.MidlineRight);
        UguiFactory.SetLayout(countLabel.gameObject, preferredWidth: 270f, minWidth: 180f, preferredHeight: 28f);

        // Active Downloads Overview Banner (ONLY visible when downloading/queued; zero vertical space when idle!)
        List<WorkshopActiveDownloadEntry> activeDownloads = SteamWorkshopService.Instance.GetActiveDownloads();
        _wsActiveDownloadsRenderedCount = activeDownloads.Count;
        if (activeDownloads.Count > 0)
        {
            var (dlCardRoot, _, dlCardFill) = UguiFactory.CreateFramedBox(
                "WsActiveDownloadsBanner",
                leftCol,
                InkGoldTheme.AmberFill,
                InkGoldTheme.AmberBorder,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(dlCardRoot.gameObject, preferredHeight: 38f, minHeight: 38f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(dlCardFill.gameObject, spacing: 8f, padLeft: 12, padRight: 12, padTop: 4, padBottom: 4, childAlignment: TextAnchor.MiddleLeft);
            UguiFactory.CreateStatusDot("WsDlDot", dlCardFill.transform, InkGoldTheme.AmberText, diameter: 8f);
            _wsActiveDownloadsBannerText = UguiFactory.CreateText(
                "WsDlSummaryText",
                dlCardFill.transform,
                FormatActiveDownloadsBannerLine(activeDownloads),
                InkGoldTheme.FontBadge,
                InkGoldTheme.AmberText,
                TextAlignmentOptions.MidlineLeft,
                bold: true);
            UguiFactory.SetLayout(_wsActiveDownloadsBannerText.gameObject, preferredHeight: 26f, flexibleWidth: 1f, flexibleHeight: 0f);
            _wsActiveDownloadsBannerGo = dlCardRoot.gameObject;
        }

        // Scrollable Workshop Cards List
        var (_, wsContent) = UguiFactory.CreateVerticalScrollView("WsCardsScroll", leftCol, spacing: 8f, padLeft: 2, padRight: 6, padTop: 2, padBottom: 6);

        if (_wsLoading && (_wsLastResult == null || _wsLastResult.Items.Count == 0))
        {
            TextMeshProUGUI loadingTmp = UguiFactory.CreateText(
                "WsLoadingHint",
                wsContent,
                "正在连接 Steam 创意工坊获取模组目录，请稍候...",
                InkGoldTheme.FontBody,
                InkGoldTheme.TextGold,
                TextAlignmentOptions.Center);
            UguiFactory.SetLayout(loadingTmp.gameObject, preferredHeight: 90f, minHeight: 90f);
        }
        else if (_wsLastResult is { Ok: false } errRes && errRes.Items.Count == 0)
        {
            TextMeshProUGUI errTmp = UguiFactory.CreateText(
                "WsErrorHint",
                wsContent,
                SteamWorkshopService.SanitizeForInGameFont(string.IsNullOrWhiteSpace(errRes.ErrorMessage) ? "暂时无法获取工坊列表，请点击右上角刷新重试。" : errRes.ErrorMessage),
                InkGoldTheme.FontBody,
                InkGoldTheme.RoseText,
                TextAlignmentOptions.Center,
                wordWrap: true);
            UguiFactory.SetLayout(errTmp.gameObject, preferredHeight: 80f, minHeight: 80f);
        }
        else if (_wsLastResult != null)
        {
            if (_wsLastResult.Items.Count == 0)
            {
                TextMeshProUGUI noHits = UguiFactory.CreateText(
                    "WsEmptyHits",
                    wsContent,
                    "未找到符合筛选条件的创意工坊模组。",
                    InkGoldTheme.FontBody,
                    InkGoldTheme.TextMuted,
                    TextAlignmentOptions.Center);
                UguiFactory.SetLayout(noHits.gameObject, preferredHeight: 80f);
            }
            else
            {
                IEnumerable<WorkshopItemEntry> orderedItems = _wsCategory == WorkshopCategoryFilter.Subscribed
                    ? _wsLastResult.Items
                        .OrderByDescending(x => SteamWorkshopService.Instance.IsQueuedOrDownloading(x.PublishedFileId) ? 1 : 0)
                    : _wsLastResult.Items;

                foreach (WorkshopItemEntry item in orderedItems)
                {
                    BuildWorkshopItemCard(wsContent, item, store);
                }
            }
        }

        // Bottom 36px Locked Pagination Bar
        int curPage = _wsLastResult?.Page ?? _wsPage;
        int totalPages = Math.Max(1, _wsLastResult?.TotalPages ?? 1);

        Image pageBar = UguiFactory.CreatePanel("WsPaginationBar", leftCol, InkGoldTheme.SubPanelSurface, raycastTarget: false);
        UguiFactory.SetLayout(pageBar.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(pageBar.gameObject, spacing: 14f, padLeft: 12, padRight: 12, childAlignment: TextAnchor.MiddleCenter);

        Button prevPageBtn = UguiFactory.CreateOutlinedButton(
            "PrevPageBtn",
            pageBar.transform,
            "上一页",
            width: 84f,
            height: 30f,
            onClick: () =>
            {
                if (_wsPage > 1 && !_wsLoading)
                {
                    _wsPage--;
                    _scrollPosByName.Remove("WsCardsScroll");
                    RequestWorkshopBrowse(forceRefresh: false);
                }
            }).Btn;
        prevPageBtn.interactable = !_wsLoading && curPage > 1;

        TextMeshProUGUI pageInfo = UguiFactory.CreateText(
            "PageInfo",
            pageBar.transform,
            $"第 {curPage} / {totalPages} 页",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.Center);
        UguiFactory.SetLayout(pageInfo.gameObject, preferredWidth: 150f, minWidth: 130f, preferredHeight: 28f);

        Button nextPageBtn = UguiFactory.CreateOutlinedButton(
            "NextPageBtn",
            pageBar.transform,
            "下一页",
            width: 84f,
            height: 30f,
            onClick: () =>
            {
                if (!_wsLoading && curPage < totalPages)
                {
                    _wsPage = curPage + 1;
                    _scrollPosByName.Remove("WsCardsScroll");
                    RequestWorkshopBrowse(forceRefresh: false);
                }
            }).Btn;
        nextPageBtn.interactable = !_wsLoading && curPage < totalPages;

        // Right 356px Fixed Workshop Detail Pane (isolated nested sub-Canvas)
        var (detailRoot, _, detailFill) = UguiFactory.CreateFramedBox(
            "WsRightDetailPane",
            splitRoot,
            InkGoldTheme.SubPanelSurface,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.AttachSubCanvas(detailRoot.gameObject, addRaycaster: true);
        UguiFactory.SetLayout(detailRoot.gameObject, preferredWidth: 356f, minWidth: 356f, flexibleWidth: 0f, flexibleHeight: 1f);
        _workshopDetailPaneFill = detailFill;
        _workshopDetailCg = detailRoot.gameObject.AddComponent<CanvasGroup>();
        _workshopDetailCg.alpha = 1f;

        WorkshopItemEntry? selectedWs = _wsLastResult?.Items.FirstOrDefault(x => x.PublishedFileId == _selectedWorkshopFileId)
                                        ?? _wsLastResult?.Items.FirstOrDefault();
        if (selectedWs != null)
        {
            var (dScroll, dContent) = UguiFactory.CreateVerticalScrollView("WsDetailScroll", detailFill.transform, spacing: 10f, padLeft: 14, padRight: 14, padTop: 14, padBottom: 14);
            UguiFactory.StretchFull(dScroll.GetComponent<RectTransform>());
            BuildWorkshopDetailPane(dContent, selectedWs, store);
        }
        else
        {
            TextMeshProUGUI hint = UguiFactory.CreateText(
                "WsDetailHint",
                detailFill.transform,
                "选择左侧任意工坊模组查看预览大图、评分详情与完整介绍。",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextMuted,
                TextAlignmentOptions.Center,
                wordWrap: true);
            UguiFactory.StretchFull(hint.rectTransform, 18f, 18f, 18f, 18f);
        }
    }

    [HideFromIl2Cpp]
    private void SelectWorkshopItemIncremental(WorkshopItemEntry nextItem)
    {
        ulong prevId = _selectedWorkshopFileId;
        _selectedWorkshopFileId = nextItem.PublishedFileId;
        _scrollPosByName.Remove("WsDetailScroll");
        TriggerLazyWorkshopDetailFetch(nextItem);

        if (_workshopDetailPaneFill == null || _workshopDetailPaneFill.WasCollected)
        {
            RefreshEntireModalView();
            return;
        }

        if (prevId != 0UL && prevId != nextItem.PublishedFileId &&
            _workshopCardVisuals.TryGetValue(prevId, out var prevVis))
        {
            UiMotionKit.UpdateInteractiveColors(
                prevVis.Root,
                normalBorder: InkGoldTheme.CardBorderSubtle,
                hoverBorder: InkGoldTheme.CardBorderGold,
                normalFill: InkGoldTheme.CardNormal,
                hoverFill: InkGoldTheme.CardHover,
                isSelected: false,
                animateNow: true);
        }

        if (_workshopCardVisuals.TryGetValue(nextItem.PublishedFileId, out var nextVis))
        {
            UiMotionKit.UpdateInteractiveColors(
                nextVis.Root,
                normalBorder: InkGoldTheme.CardBorderGold,
                hoverBorder: InkGoldTheme.TextGold,
                normalFill: InkGoldTheme.CardSelected,
                hoverFill: InkGoldTheme.CardSelected,
                isSelected: true,
                animateNow: true);
        }

        RebuildWorkshopDetailOnly(nextItem);
    }

    [HideFromIl2Cpp]
    private void RebuildWorkshopDetailOnly(WorkshopItemEntry item)
    {
        if (_workshopDetailPaneFill == null || _workshopDetailPaneFill.WasCollected)
        {
            RefreshEntireModalView();
            return;
        }

        _workshopDescBodyTmp = null;
        _workshopDescBodyFileId = 0UL;
        bool hadDetailChildren = _workshopDetailPaneFill.transform.childCount > 0;
        UguiFactory.ClearChildren(_workshopDetailPaneFill.transform);
        UiMotionKit.PruneAllDead();
        if (hadDetailChildren)
        {
            WorkshopThumbnailCache.Instance.SweepUnreferencedEvictionsOnMainThread();
            _needsThumbnailSweepNextFrame = true;
        }

        var (dScroll, dContent) = UguiFactory.CreateVerticalScrollView("WsDetailScroll", _workshopDetailPaneFill.transform, spacing: 10f, padLeft: 14, padRight: 14, padTop: 14, padBottom: 14);
        UguiFactory.StretchFull(dScroll.GetComponent<RectTransform>());
        BuildWorkshopDetailPane(dContent, item, InGameStateStore.Instance);

        if (_workshopDetailCg != null && !_workshopDetailCg.WasCollected)
        {
            _workshopDetailCg.blocksRaycasts = true;
            _workshopDetailCg.alpha = 0.30f;
            UiMotionKit.TweenAlphaExp(_workshopDetailCg, 1f, lambda: 32f);
        }
    }

    [HideFromIl2Cpp]
    private void BuildWorkshopItemCard(RectTransform parent, WorkshopItemEntry item, InGameStateStore store)
    {
        bool isSelected = item.PublishedFileId == _selectedWorkshopFileId;
        WorkshopLiveItemStatus live = SteamWorkshopService.Instance.GetLiveItemStatus(item.PublishedFileId);
        CatalogModEntry? localMod = store.FindLocalModByIdOrWorkshopId(item.PublishedFileIdString);

        var (cardRoot, cardBorder, cardFill) = UguiFactory.CreateFramedBox(
            $"WsCard_{item.PublishedFileId}",
            parent,
            isSelected ? InkGoldTheme.CardSelected : InkGoldTheme.CardNormal,
            isSelected ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(cardRoot.gameObject, preferredHeight: 84f, minHeight: 84f, flexibleWidth: 1f, flexibleHeight: 0f);
        _workshopCardVisuals[item.PublishedFileId] = (cardRoot, cardBorder, cardFill);

        cardFill.raycastTarget = true;
        UguiFactory.AddHLayout(cardFill.gameObject, spacing: 12f, padLeft: 12, padRight: 14, padTop: 10, padBottom: 10, childAlignment: TextAnchor.MiddleLeft);

        Button selectBtn = cardRoot.gameObject.AddComponent<Button>();
        selectBtn.targetGraphic = cardFill;
        selectBtn.transition = Selectable.Transition.None;
        selectBtn.navigation = new Navigation { mode = Navigation.Mode.None };

        UiMotionKit.RegisterInteractive(
            cardRoot,
            cardBorder,
            cardFill,
            normalBorder: isSelected ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle,
            hoverBorder: isSelected ? InkGoldTheme.TextGold : InkGoldTheme.CardBorderGold,
            normalFill: isSelected ? InkGoldTheme.CardSelected : InkGoldTheme.CardNormal,
            hoverFill: isSelected ? InkGoldTheme.CardSelected : InkGoldTheme.CardHover,
            pressScale: 0.985f,
            buttonRef: selectBtn,
            isSelected: isSelected);

        WorkshopItemEntry capturedItem = item;
        selectBtn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() =>
        {
            NativeGameBridgeService.PlayNativeUiClickSfx();
            SelectWorkshopItemIncremental(capturedItem);
        })));

        // 58x58 Async Preview Thumbnail
        BuildAsyncWorkshopThumbnail(cardFill.transform, item.PreviewUrl, item.LocalCoverFile ?? localMod?.CoverFile, item.IsAppearanceCategory ? "观" : "功", 58f, 58f, 180, 180);

        // Middle Column (Title + Category/Update Badges + Author/5-Star/Stats)
        RectTransform midCol = UguiFactory.CreateRect("WsMidCol", cardFill.transform);
        UguiFactory.SetLayout(midCol.gameObject, minWidth: 240f, preferredHeight: 60f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(midCol.gameObject, spacing: 6f, expandWidth: true, expandHeight: false);

        RectTransform line1 = UguiFactory.CreateRect("Line1", midCol);
        UguiFactory.SetLayout(line1.gameObject, preferredHeight: 26f, minHeight: 26f);
        UguiFactory.AddHLayout(line1.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI titleTmp = UguiFactory.CreateText(
            "Title",
            line1,
            SteamWorkshopService.SanitizeForInGameFont(item.Title),
            InkGoldTheme.FontTab,
            InkGoldTheme.TextBright,
            TextAlignmentOptions.MidlineLeft,
            bold: true);
        UguiFactory.SetLayout(titleTmp.gameObject, minWidth: 140f, preferredHeight: 24f, flexibleWidth: 1f);

        bool isApp = item.IsAppearanceCategory;
        UguiFactory.CreateBadge(
            "CatPill",
            line1,
            isApp ? "角色外观" : item.CategoryLabel,
            isApp ? InkGoldTheme.CeladonTagFill : InkGoldTheme.BronzeTagFill,
            isApp ? InkGoldTheme.CeladonTagBorder : InkGoldTheme.BronzeTagBorder,
            isApp ? InkGoldTheme.CeladonTagText : InkGoldTheme.BronzeTagText,
            width: 78f,
            height: 22f);

        if (item.HasRemoteUpdate || live.NeedsUpdate)
        {
            UguiFactory.CreateBadge("UpdatePill", line1, "有更新", InkGoldTheme.AmberFill, InkGoldTheme.AmberBorder, InkGoldTheme.AmberText, width: 64f, height: 22f);
        }

        RectTransform line2 = UguiFactory.CreateRect("Line2", midCol);
        UguiFactory.SetLayout(line2.gameObject, preferredHeight: 24f, minHeight: 24f);
        UguiFactory.AddHLayout(line2.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

        string authorName = string.IsNullOrWhiteSpace(item.Author) ? "工坊创作者" : SteamWorkshopService.SanitizeForInGameFont(item.Author);
        TextMeshProUGUI authorTmp = UguiFactory.CreateText("Author", line2, authorName, InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(authorTmp.gameObject, preferredWidth: 112f, minWidth: 80f, preferredHeight: 22f);

        // 5 Procedural Gold Star Sprites (ZERO Unicode star characters!) + TotalVotes fallback
        int cardStars = item.HasStarRating ? item.ClampedStarCount : 0;
        UguiFactory.CreateStarRatingRow(
            "Stars",
            line2,
            cardStars,
            starSize: 14f,
            fallbackText: WorkshopFormatting.FormatRatingFallback(cardStars, item.TotalVotes));

        string metaTail = $"订阅 {item.FormattedSubscriptions}";
        if (!string.IsNullOrWhiteSpace(item.FormattedFileSize))
        {
            metaTail += $" · {item.FormattedFileSize}";
        }
        TextMeshProUGUI metaTmp = UguiFactory.CreateText("Stats", line2, metaTail, InkGoldTheme.FontBadge, InkGoldTheme.TextMuted);
        UguiFactory.SetLayout(metaTmp.gameObject, preferredHeight: 22f, flexibleWidth: 1f);

        // Right Fixed Action Area (132px wide, flexibleWidth = 0)
        RectTransform actionArea = UguiFactory.CreateRect("ActionArea", cardFill.transform);
        UguiFactory.SetLayout(actionArea.gameObject, preferredWidth: 132f, minWidth: 132f, preferredHeight: 54f, flexibleWidth: 0f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(actionArea.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleRight);

        if (live.IsDownloading || live.State == WorkshopLiveStateKind.Pending)
        {
            var (_, barFill, barLbl) = UguiFactory.CreateProgressBar(
                "DlProgress",
                actionArea,
                live.Progress01,
                live.StatusLabel,
                width: 126f,
                height: 26f);
            _liveProgressTrackers.Add((item.PublishedFileId, barFill, barLbl));
        }
        else if (localMod != null || item.IsInstalledLocally || live.IsInstalled)
        {
            UguiFactory.CreateBadge("InstalledTag", actionArea, "已装", InkGoldTheme.JadeFill, InkGoldTheme.JadeBorder, InkGoldTheme.JadeText, width: 52f, height: 23f);

            bool curEnabled = localMod != null ? store.GetEffectiveModEnabled(localMod) : item.LocalEnabled;
            bool isDirty = localMod != null && store.IsModPendingRestart(localMod);
            UguiFactory.CreatePillSwitch(
                "WsEnableSwitch",
                actionArea,
                isOn: curEnabled,
                isPendingRestart: isDirty,
                onToggle: () =>
                {
                    if (localMod == null)
                    {
                        store.ReloadAll();
                        localMod = store.FindLocalModByIdOrWorkshopId(capturedItem.PublishedFileIdString);
                    }
                    if (localMod != null)
                    {
                        store.SetModEnabledPending(localMod, !curEnabled);
                        RefreshEntireModalView();
                    }
                    else
                    {
                        ShowToast("已安装模组正在索引，请点击刷新后再试", isWarning: true);
                    }
                });
        }
        else
        {
            UguiFactory.CreateOutlinedButton(
                "SubBtn",
                actionArea,
                "一键订阅",
                width: 112f,
                height: 34f,
                primaryGold: true,
                onClick: () =>
                {
                    _selectedWorkshopFileId = capturedItem.PublishedFileId;
                    bool ok = SteamWorkshopService.Instance.SubscribeItem(capturedItem.PublishedFileId, out string msg);
                    ShowToast(msg, isWarning: !ok);
                    RefreshEntireModalView();
                });
        }
    }

    [HideFromIl2Cpp]
    private void BuildWorkshopDetailPane(RectTransform parent, WorkshopItemEntry item, InGameStateStore store)
    {
        WorkshopLiveItemStatus live = SteamWorkshopService.Instance.GetLiveItemStatus(item.PublishedFileId);
        CatalogModEntry? localMod = store.FindLocalModByIdOrWorkshopId(item.PublishedFileIdString);

        // 324 x 182 (16:9) Preview Banner
        BuildAsyncWorkshopThumbnail(parent, item.PreviewUrl, item.LocalCoverFile ?? localMod?.CoverFile, item.IsAppearanceCategory ? "角色外观" : "功能扩展", 324f, 182f, 360, 202);

        TextMeshProUGUI titleTmp = UguiFactory.CreateText(
            "WsDetailTitle",
            parent,
            SteamWorkshopService.SanitizeForInGameFont(item.Title),
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true,
            wordWrap: true);
        ContentSizeFitter titleFit = titleTmp.gameObject.AddComponent<ContentSizeFitter>();
        titleFit.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        titleFit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        RectTransform ratingRow = UguiFactory.CreateRect("RatingRow", parent);
        UguiFactory.SetLayout(ratingRow.gameObject, preferredHeight: 24f, minHeight: 24f);
        UguiFactory.AddHLayout(ratingRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

        int detailStars = item.HasStarRating ? item.ClampedStarCount : 0;
        UguiFactory.CreateStarRatingRow(
            "DetailStars",
            ratingRow,
            detailStars,
            starSize: 15f,
            fallbackText: WorkshopFormatting.FormatRatingFallback(detailStars, item.TotalVotes));

        string authorClean = string.IsNullOrWhiteSpace(item.Author) ? "" : SteamWorkshopService.SanitizeForInGameFont(item.Author);
        string authorAndVotes = detailStars > 0
            ? ((string.IsNullOrEmpty(authorClean) ? "" : $"作者：{authorClean} · ") + (item.TotalVotes > 0 ? $"{item.TotalVotes} 人评价" : "近期发布"))
            : (string.IsNullOrEmpty(authorClean) ? "近期发布" : $"作者：{authorClean}");
        TextMeshProUGUI avTmp = UguiFactory.CreateText("AuthorVotes", ratingRow, authorAndVotes, InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(avTmp.gameObject, preferredHeight: 22f, flexibleWidth: 1f);

        TextMeshProUGUI statsLine = UguiFactory.CreateText(
            "StatsLine",
            parent,
            SteamWorkshopService.SanitizeForInGameFont(item.FormattedStatsLine),
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            wordWrap: true);
        UguiFactory.SetLayout(statsLine.gameObject, preferredHeight: 24f);

        // Live download progress bar in Detail Pane if downloading
        if (live.IsDownloading || live.State == WorkshopLiveStateKind.Pending)
        {
            var (_, dBar, dLbl) = UguiFactory.CreateProgressBar(
                "DetailDlBar",
                parent,
                live.Progress01,
                live.StatusLabel,
                width: 324f,
                height: 26f);
            _liveProgressTrackers.Add((item.PublishedFileId, dBar, dLbl));
        }

        // Pre-subscription Compatibility / Archive Password Warning (v1.4.0)
        if (TryGetWorkshopPreSubscribeWarning(item, localMod, out bool isWsMelonWarn, out string wsWarnTitle, out string wsWarnBody))
        {
            CreateAdaptiveGuidanceCard(
                isWsMelonWarn ? "WsMelonLoaderWarningCard" : "WsArchivePasswordWarningCard",
                parent,
                isWsMelonWarn ? InkGoldTheme.RoseFill : InkGoldTheme.AmberFill,
                isWsMelonWarn ? InkGoldTheme.RoseBorder : InkGoldTheme.AmberBorder,
                isWsMelonWarn ? InkGoldTheme.RoseText : InkGoldTheme.AmberText,
                wsWarnTitle,
                wsWarnBody,
                unitsPerLine: 19.0f);
        }

        // Action Buttons (2 compact rows of fixed-width buttons)
        RectTransform actRow1 = UguiFactory.CreateRect("WsActRow1", parent);
        UguiFactory.SetLayout(actRow1.gameObject, preferredHeight: 34f, minHeight: 34f);
        UguiFactory.AddHLayout(actRow1.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        bool isSubscribedOrInstalled = live.IsSubscribed || live.IsInstalled || item.IsInstalledLocally || localMod != null;
        if (!isSubscribedOrInstalled)
        {
            UguiFactory.CreateOutlinedButton(
                "DetailSubBtn",
                actRow1,
                "一键订阅并下载",
                width: 156f,
                height: 34f,
                primaryGold: true,
                onClick: () =>
                {
                    bool ok = SteamWorkshopService.Instance.SubscribeItem(item.PublishedFileId, out string msg);
                    ShowToast(msg, isWarning: !ok);
                    RefreshEntireModalView();
                });
        }
        else
        {
            if (live.IsDownloading)
            {
                var (dlBusyBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
                    "RedownloadBtn",
                    actRow1,
                    "下载进行中",
                    width: 148f,
                    height: 34f,
                    primaryGold: false,
                    onClick: () => ShowToast("该模组正在下载中，请等待进度完成"));
                dlBusyBtn.interactable = false;
            }
            else if (live.State == WorkshopLiveStateKind.Pending)
            {
                UguiFactory.CreateOutlinedButton(
                    "RedownloadBtn",
                    actRow1,
                    "排队等待中",
                    width: 148f,
                    height: 34f,
                    primaryGold: false,
                    onClick: () => ShowToast("该模组已在下载队列中，等待当前下载完成后将自动接力下载"));
            }
            else
            {
                UguiFactory.CreateOutlinedButton(
                    "RedownloadBtn",
                    actRow1,
                    (item.HasRemoteUpdate || live.NeedsUpdate) ? "立即拉取更新" : "重新校验下载",
                    width: 148f,
                    height: 34f,
                    primaryGold: item.HasRemoteUpdate || live.NeedsUpdate,
                    onClick: () =>
                    {
                        bool ok = SteamWorkshopService.Instance.TriggerDownloadOrUpdate(item.PublishedFileId, out string msg);
                        ShowToast(msg, isWarning: !ok);
                        RefreshEntireModalView();
                    });
            }

            bool isSelfManager = item.PublishedFileId == SteamWorkshopService.SelfManagerWorkshopId;
            if (isSelfManager)
            {
                var (selfLockBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
                    "UnsubBtn",
                    actRow1,
                    "取消订阅",
                    width: 112f,
                    height: 34f,
                    onClick: () => ShowToast("不可在此取消订阅凡尘模组盒子本体", isWarning: true));
                selfLockBtn.interactable = false;
            }
            else
            {
                ulong capturedWsId = item.PublishedFileId;
                string? capturedLocalId = localMod?.Id;
                string wsArmKey = $"ws_unsub:{capturedWsId}";
                bool wsArmed = IsDangerActionArmed(wsArmKey);
                CreateDangerOutlinedButton(
                    "UnsubBtn",
                    actRow1,
                    wsArmed ? "确认取消订阅？" : "取消订阅",
                    width: wsArmed ? 136f : 112f,
                    height: 34f,
                    armed: wsArmed,
                    onClick: () =>
                    {
                        if (!IsDangerActionArmed(wsArmKey))
                        {
                            ArmDangerAction(wsArmKey);
                            ShowToast("再次点击「确认取消订阅？」将向 Steam 退订并同步停用该模组（5 秒内有效）", isWarning: true);
                            RefreshEntireModalView();
                            return;
                        }

                        ClearArmedDangerAction();
                        CatalogModEntry? liveLocal = !string.IsNullOrEmpty(capturedLocalId)
                            ? store.Catalog.Mods.FirstOrDefault(m => string.Equals(m.Id, capturedLocalId, StringComparison.Ordinal))
                            : store.FindLocalModByIdOrWorkshopId(capturedWsId.ToString(CultureInfo.InvariantCulture));
                        if (liveLocal != null)
                        {
                            store.PrepareModRemovalCleanup(liveLocal);
                        }
                        bool ok = SteamWorkshopService.Instance.UnsubscribeItem(capturedWsId, out string msg);
                        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg), isWarning: !ok);
                        RefreshEntireModalView();
                    });
            }
        }

        RectTransform actRow2 = UguiFactory.CreateRect("WsActRow2", parent);
        UguiFactory.SetLayout(actRow2.gameObject, preferredHeight: 34f, minHeight: 34f);
        UguiFactory.AddHLayout(actRow2.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        UguiFactory.CreateOutlinedButton(
            "SteamOverlayBtn",
            actRow2,
            "Steam 详情页",
            width: 148f,
            height: 32f,
            onClick: () =>
            {
                SteamWorkshopService.Instance.OpenWorkshopOverlayOrUrl(item.PublishedFileId, out string fb);
                ShowToast(fb);
            });

        if (localMod != null)
        {
            string localId = localMod.Id;
            UguiFactory.CreateOutlinedButton(
                "JumpInstalledBtn",
                actRow2,
                "在已装列表定位",
                width: 148f,
                height: 32f,
                onClick: () =>
                {
                    _modFilterCategory = "全部";
                    _modSearchQuery = "";
                    _selectedModId = localId;
                    int idx = store.Catalog.Mods.FindIndex(m => string.Equals(m.Id, localId, StringComparison.Ordinal));
                    _installedPage = idx >= 0 ? (idx / LargeListPageSize) + 1 : 1;
                    _scrollPosByName.Remove("ModListScroll");
                    MarkSectionDirty(0);
                    SwitchSection(0);
                });
        }

        CreateHorizontalDivider(parent);

        TextMeshProUGUI descHeader = UguiFactory.CreateText("WsDescHead", parent, "创意工坊详细介绍", InkGoldTheme.FontBody, InkGoldTheme.TextGold, bold: true);
        UguiFactory.SetLayout(descHeader.gameObject, preferredHeight: 24f);

        string rawDesc = item.EffectiveDescription;
        if (string.IsNullOrWhiteSpace(rawDesc))
        {
            rawDesc = item.HasFullDescription ? "作者未填写文字简介。" : "正在加载完整模组说明...";
        }
        if (rawDesc.Length > 5500)
        {
            rawDesc = rawDesc.Substring(0, 5500) + "\n...(完整图文介绍可点击上方「Steam 详情页」查看)";
        }

        TextMeshProUGUI descBody = UguiFactory.CreateText(
            "WsDescBody",
            parent,
            SteamWorkshopService.SanitizeForInGameFont(rawDesc),
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.TopLeft,
            wordWrap: true);
        ContentSizeFitter bodyFit = descBody.gameObject.AddComponent<ContentSizeFitter>();
        bodyFit.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        bodyFit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        _workshopDescBodyTmp = descBody;
        _workshopDescBodyFileId = item.PublishedFileId;
    }

    [HideFromIl2Cpp]
    private static void BuildAsyncWorkshopThumbnail(
        Transform parent,
        string? previewUrl,
        string? localFallbackPath,
        string fallbackGlyph,
        float width,
        float height,
        int reqW,
        int reqH)
    {
        var (boxRoot, _, boxFill) = UguiFactory.CreateFramedBox(
            "WsThumbBox",
            parent,
            InkGoldTheme.InputFill,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(boxRoot.gameObject, preferredWidth: width, minWidth: width, preferredHeight: height, minHeight: height, flexibleWidth: 0f, flexibleHeight: 0f);

        TextMeshProUGUI glyph = UguiFactory.CreateText(
            "FallbackGlyph",
            boxFill.transform,
            fallbackGlyph,
            Mathf.Clamp(height * 0.28f, 15f, 22f),
            InkGoldTheme.TextMuted,
            TextAlignmentOptions.Center,
            bold: true);
        UguiFactory.StretchFull(glyph.rectTransform);

        Image art = UguiFactory.CreatePanel("AsyncArt", boxFill.transform, WorkshopThumbnailCache.PlaceholderTint, raycastTarget: false, rounded: true);
        UguiFactory.StretchFull(art.rectTransform, 1f, 1f, 1f, 1f);
        art.preserveAspect = true;

        WorkshopThumbnailCache.Instance.BindToImage(
            targetImage: art,
            previewUrl: previewUrl,
            placeholder: UguiFactory.GetRoundedBoxSprite(),
            localFallbackPath: localFallbackPath,
            targetWidth: reqW,
            targetHeight: reqH);
    }

    // =========================================================================
    // SECTION 2: 外观裁决 (Native ModRegistry Live Reconciliation + 1-Click Apply All + Per-NPC Reset)
    // =========================================================================
    [HideFromIl2Cpp]
    private void BuildSectionUgcOverlaps(RectTransform parent)
    {
        InGameStateStore store = InGameStateStore.Instance;
        Dictionary<int, (CatalogModEntry? Mod, NativeActiveAvatarInfo Info)> liveAvatars = store.ReconcileNativeActiveAvatars();
        bool nativeLiveAvailable = NativeGameBridgeService.IsNativeModRegistryAvailable();

        var (scroll, content) = UguiFactory.CreateVerticalScrollView("UgcTabScroll", parent, spacing: 10f, padLeft: 18, padRight: 18, padTop: 14, padBottom: 16);
        UguiFactory.StretchFull(scroll.GetComponent<RectTransform>());

        RectTransform prioHeaderRow = UguiFactory.CreateRect("PrioHeaderRow", content);
        UguiFactory.SetLayout(prioHeaderRow.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(prioHeaderRow.gameObject, spacing: 12f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI prioHead = UguiFactory.CreateText(
            "PrioHeader",
            prioHeaderRow,
            "外观包整体优先级（直通游戏原生化身系统，排在更上方优先穿戴）",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(prioHead.gameObject, preferredHeight: 28f, minHeight: 28f, flexibleWidth: 1f, flexibleHeight: 0f);

        UguiFactory.CreateOutlinedButton(
            "ApplyAllPriorityAvatarsBtn",
            prioHeaderRow,
            "按优先级一键应用全部角色",
            width: 228f,
            height: 34f,
            primaryGold: true,
            onClick: () =>
            {
                bool ok = store.ApplyAllPriorityAvatarsLive(out _, out string sum);
                ShowToast(WorkshopFormatting.SanitizeExternalUgcText(sum), isWarning: !ok);
                RefreshEntireModalView();
            });

        List<string> prioOrder = store.GetEffectiveUgcPriority();
        Dictionary<string, CatalogModEntry> ugcModsById = store.Catalog.Mods
            .Where(m => m.IsNativeUgc)
            .ToDictionary(m => m.Id, StringComparer.Ordinal);

        foreach (CatalogModEntry uMod in ugcModsById.Values)
        {
            if (!prioOrder.Contains(uMod.Id))
            {
                prioOrder.Add(uMod.Id);
            }
        }

        List<string> validPrioIds = prioOrder.Where(ugcModsById.ContainsKey).ToList();

        if (validPrioIds.Count == 0)
        {
            TextMeshProUGUI noUgc = UguiFactory.CreateText("NoUgcMods", content, "当前未检测到角色外观扩展包，可在左侧「创意工坊」按「角色外观」分类订阅。", InkGoldTheme.FontBody, InkGoldTheme.TextMuted);
            UguiFactory.SetLayout(noUgc.gameObject, preferredHeight: 36f);
        }
        else
        {
            for (int i = 0; i < validPrioIds.Count; i++)
            {
                string modId = validPrioIds[i];
                CatalogModEntry uMod = ugcModsById[modId];
                bool enabled = store.GetEffectiveModEnabled(uMod);

                var (rowRoot, _, rowFill) = UguiFactory.CreateFramedBox(
                    $"PrioRow_{modId}",
                    content,
                    InkGoldTheme.CardNormal,
                    InkGoldTheme.CardBorderSubtle,
                    borderThickness: 1f,
                    raycastTarget: false,
                    rounded: true);
                UguiFactory.SetLayout(rowRoot.gameObject, preferredHeight: 52f, minHeight: 52f, flexibleWidth: 1f, flexibleHeight: 0f);
                UguiFactory.AddHLayout(rowFill.gameObject, spacing: 12f, padLeft: 14, padRight: 14, padTop: 7, padBottom: 7, childAlignment: TextAnchor.MiddleLeft);

                UguiFactory.CreateBadge("RankBadge", rowFill.transform, $"顺位 #{i + 1}", InkGoldTheme.BronzeTagFill, InkGoldTheme.BronzeTagBorder, InkGoldTheme.TextGold, width: 84f, height: 24f);
                BuildCoverThumbnail(rowFill.transform, uMod.CoverFile, "观", 36f);

                TextMeshProUGUI title = UguiFactory.CreateText(
                    "PackName",
                    rowFill.transform,
                    enabled ? uMod.Name : $"{uMod.Name} (已停用)",
                    InkGoldTheme.FontBody,
                    enabled ? InkGoldTheme.TextPrimary : InkGoldTheme.TextMuted,
                    bold: true);
                UguiFactory.SetLayout(title.gameObject, preferredHeight: 28f, flexibleWidth: 1f);

                Button upBtn = UguiFactory.CreateOutlinedButton(
                    "MoveUpBtn",
                    rowFill.transform,
                    "上移",
                    width: 78f,
                    height: 32f,
                    onClick: () =>
                    {
                        store.MoveUgcPriority(modId, -1);
                        RefreshEntireModalView();
                    }).Btn;
                upBtn.interactable = i > 0;

                Button downBtn = UguiFactory.CreateOutlinedButton(
                    "MoveDownBtn",
                    rowFill.transform,
                    "下移",
                    width: 78f,
                    height: 32f,
                    onClick: () =>
                    {
                        store.MoveUgcPriority(modId, +1);
                        RefreshEntireModalView();
                    }).Btn;
                downBtn.interactable = i + 1 < validPrioIds.Count;
            }
        }

        CreateHorizontalDivider(content);

        TextMeshProUGUI ovHead = UguiFactory.CreateText(
            "OverlapHeader",
            content,
            $"重叠角色立绘裁决（共 {store.Catalog.Overlaps.Count} 位角色存在多套候选外观）",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(ovHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        if (store.Catalog.Overlaps.Count == 0)
        {
            TextMeshProUGUI cleanOv = UguiFactory.CreateText(
                "ZeroOverlapHint",
                content,
                "当前已启用的角色外观包之间无角色覆盖重叠。",
                InkGoldTheme.FontBody,
                InkGoldTheme.JadeText);
            UguiFactory.SetLayout(cleanOv.gameObject, preferredHeight: 36f);
            return;
        }

        int totalOverlapCount = store.Catalog.Overlaps.Count;
        int totalOverlapPages = Math.Max(1, (totalOverlapCount + LargeListPageSize - 1) / LargeListPageSize);
        _overlapPage = Mathf.Clamp(_overlapPage, 1, totalOverlapPages);
        IEnumerable<UgcOverlapEntry> pagedOverlaps = totalOverlapCount > LargeListPageSize
            ? store.Catalog.Overlaps.Skip((_overlapPage - 1) * LargeListPageSize).Take(LargeListPageSize)
            : store.Catalog.Overlaps;

        foreach (UgcOverlapEntry overlap in pagedOverlaps)
        {
            BuildOverlapCharacterCard(content, overlap, store, liveAvatars, nativeLiveAvailable);
        }

        if (totalOverlapCount > LargeListPageSize)
        {
            Image ovPageBar = UguiFactory.CreatePanel("OverlapPaginationBar", content, InkGoldTheme.SubPanelSurface, raycastTarget: false);
            UguiFactory.SetLayout(ovPageBar.gameObject, preferredHeight: 38f, minHeight: 38f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(ovPageBar.gameObject, spacing: 14f, padLeft: 12, padRight: 12, childAlignment: TextAnchor.MiddleCenter);

            Button ovPrev = UguiFactory.CreateOutlinedButton(
                "OverlapPrevPageBtn",
                ovPageBar.transform,
                "上一页",
                width: 84f,
                height: 30f,
                onClick: () =>
                {
                    if (_overlapPage > 1)
                    {
                        _overlapPage--;
                        _scrollPosByName.Remove("UgcTabScroll");
                        RebuildSingleSectionHost(2, preserveScroll: false);
                    }
                }).Btn;
            ovPrev.interactable = _overlapPage > 1;

            TextMeshProUGUI ovPageTxt = UguiFactory.CreateText(
                "OverlapPageInfo",
                ovPageBar.transform,
                $"第 {_overlapPage} / {totalOverlapPages} 页（共 {totalOverlapCount} 位重叠角色）",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextPrimary,
                TextAlignmentOptions.Center);
            UguiFactory.SetLayout(ovPageTxt.gameObject, preferredWidth: 260f, minWidth: 200f, preferredHeight: 28f);

            Button ovNext = UguiFactory.CreateOutlinedButton(
                "OverlapNextPageBtn",
                ovPageBar.transform,
                "下一页",
                width: 84f,
                height: 30f,
                onClick: () =>
                {
                    if (_overlapPage < totalOverlapPages)
                    {
                        _overlapPage++;
                        _scrollPosByName.Remove("UgcTabScroll");
                        RebuildSingleSectionHost(2, preserveScroll: false);
                    }
                }).Btn;
            ovNext.interactable = _overlapPage < totalOverlapPages;
        }
    }

    [HideFromIl2Cpp]
    private void BuildOverlapCharacterCard(
        RectTransform parent,
        UgcOverlapEntry overlap,
        InGameStateStore store,
        Dictionary<int, (CatalogModEntry? Mod, NativeActiveAvatarInfo Info)> liveAvatars,
        bool nativeLiveAvailable)
    {
        int npcId = NativeGameBridgeService.ExtractNpcIdFromText(overlap.TargetKey);
        (CatalogModEntry? Mod, NativeActiveAvatarInfo Info) liveEntry = default;
        bool hasLiveAvatar = npcId > 0 && liveAvatars.TryGetValue(npcId, out liveEntry);
        string winnerModId = (hasLiveAvatar && liveEntry.Mod != null)
            ? liveEntry.Mod.Id
            : store.GetEffectiveOverlapWinner(overlap);

        var (cardRoot, _, cardFill) = UguiFactory.CreateFramedBox(
            $"Overlap_{overlap.TargetKey}",
            parent,
            InkGoldTheme.CardNormal,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(cardRoot.gameObject, preferredHeight: 236f, minHeight: 236f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(cardFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, padTop: 10, padBottom: 10, expandWidth: true, expandHeight: false);

        RectTransform headerRow = UguiFactory.CreateRect("CharHeader", cardFill.transform);
        UguiFactory.SetLayout(headerRow.gameObject, preferredHeight: 28f, minHeight: 28f);
        UguiFactory.AddHLayout(headerRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI charName = UguiFactory.CreateText(
            "CharName",
            headerRow,
            $"角色：{overlap.DisplayName}",
            InkGoldTheme.FontCardTitle,
            InkGoldTheme.TextBright,
            bold: true);
        UguiFactory.SetLayout(charName.gameObject, preferredWidth: 180f, minWidth: 140f, preferredHeight: 26f);

        UguiFactory.CreateBadge(
            "CandCountBadge",
            headerRow,
            $"{overlap.Candidates.Count} 套候选立绘",
            InkGoldTheme.AmberFill,
            InkGoldTheme.AmberBorder,
            InkGoldTheme.AmberText,
            width: 112f,
            height: 23f);

        RectTransform? statusBadgeRt = null;
        if (hasLiveAvatar)
        {
            string wornName = liveEntry.Mod?.Name ?? liveEntry.Info?.PackageTitle ?? "";
            if (wornName.Length > 12) wornName = wornName.Substring(0, 12) + "...";
            statusBadgeRt = UguiFactory.CreateBadge(
                "LiveWornBadge",
                headerRow,
                $"当前穿戴：{WorkshopFormatting.SanitizeExternalUgcText(wornName)}",
                InkGoldTheme.JadeFill,
                InkGoldTheme.JadeBorder,
                InkGoldTheme.JadeText,
                width: 236f,
                height: 23f,
                withDot: true);
        }
        else if (nativeLiveAvailable)
        {
            statusBadgeRt = UguiFactory.CreateBadge(
                "LiveVanillaBadge",
                headerRow,
                "当前：官方默认",
                InkGoldTheme.BtnMutedFill,
                InkGoldTheme.BtnMutedBorder,
                InkGoldTheme.TextSecondary,
                width: 188f,
                height: 23f);
        }

        TextMeshProUGUI? statusBadgeText = statusBadgeRt != null ? statusBadgeRt.GetComponentInChildren<TextMeshProUGUI>(true) : null;

        RectTransform headerFlexSpacer = UguiFactory.CreateRect("HeaderFlexSpacer", headerRow);
        UguiFactory.SetLayout(headerFlexSpacer.gameObject, preferredHeight: 10f, flexibleWidth: 1f, flexibleHeight: 0f);

        var tileHandles = new List<(string ModId, string ModName, Image TileBorder, Image TileFill, TextMeshProUGUI NameTmp, RectTransform BtnRoot, TextMeshProUGUI BtnLabel)>();

        void ApplyCardWinnerVisuals(string? nextWinnerId)
        {
            string? matchedName = null;
            foreach (var th in tileHandles)
            {
                bool win = !string.IsNullOrEmpty(nextWinnerId) && string.Equals(th.ModId, nextWinnerId, StringComparison.Ordinal);
                if (win) matchedName = th.ModName;
                if (th.TileBorder != null && !th.TileBorder.WasCollected)
                    th.TileBorder.color = win ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle;
                if (th.TileFill != null && !th.TileFill.WasCollected)
                    th.TileFill.color = win ? InkGoldTheme.CardSelected : InkGoldTheme.SubPanelSurface;
                if (th.NameTmp != null && !th.NameTmp.WasCollected)
                {
                    th.NameTmp.color = win ? InkGoldTheme.TextGold : InkGoldTheme.TextPrimary;
                    th.NameTmp.fontStyle = win ? FontStyles.Bold : FontStyles.Normal;
                }
                if (th.BtnLabel != null && !th.BtnLabel.WasCollected)
                {
                    th.BtnLabel.text = win ? "当前穿戴" : "选用此立绘";
                    th.BtnLabel.color = win ? InkGoldTheme.BtnPrimaryText : InkGoldTheme.TextPrimary;
                    th.BtnLabel.fontStyle = win ? FontStyles.Bold : FontStyles.Normal;
                }
                UiMotionKit.UpdateInteractiveColors(
                    th.BtnRoot,
                    normalBorder: win ? InkGoldTheme.BtnPrimaryBorder : InkGoldTheme.BtnBorder,
                    hoverBorder: win ? InkGoldTheme.TextGold : InkGoldTheme.CardBorderGold,
                    normalFill: win ? InkGoldTheme.BtnPrimaryFill : InkGoldTheme.BtnNormalFill,
                    hoverFill: win ? InkGoldTheme.BtnPrimaryHover : InkGoldTheme.BtnHoverFill,
                    isSelected: win,
                    animateNow: true);
            }

            if (statusBadgeText != null && !statusBadgeText.WasCollected)
            {
                if (!string.IsNullOrEmpty(matchedName))
                {
                    string shortN = matchedName!.Length > 12 ? matchedName.Substring(0, 12) + "..." : matchedName;
                    statusBadgeText.text = $"当前穿戴：{WorkshopFormatting.SanitizeExternalUgcText(shortN)}";
                }
                else
                {
                    statusBadgeText.text = "当前：官方默认";
                }
            }
        }

        string capturedOverlapKeyForReset = overlap.TargetKey;
        UguiFactory.CreateOutlinedButton(
            "ResetVanillaBtn",
            headerRow,
            "恢复官方默认",
            width: 124f,
            height: 26f,
            onClick: () =>
            {
                UgcOverlapEntry? liveOv = store.Catalog.Overlaps.FirstOrDefault(o =>
                    string.Equals(o.TargetKey, capturedOverlapKeyForReset, StringComparison.Ordinal));
                if (liveOv == null)
                {
                    RefreshEntireModalView();
                    return;
                }
                bool ok = store.ClearNpcAvatarToVanillaLiveOrPersist(liveOv, out _, out string clearMsg);
                ShowToast(WorkshopFormatting.SanitizeExternalUgcText(clearMsg), isWarning: !ok);
                ApplyCardWinnerVisuals(null);
                MarkSectionDirty(0);
                RefreshChromeSidebarAndFooter();
            });

        RectTransform candidatesRow = UguiFactory.CreateRect("CandidatesRow", cardFill.transform);
        UguiFactory.SetLayout(candidatesRow.gameObject, preferredHeight: 180f, minHeight: 180f);
        UguiFactory.AddHLayout(candidatesRow.gameObject, spacing: 12f, childAlignment: TextAnchor.MiddleLeft);

        foreach (UgcCandidateEntry cand in overlap.Candidates)
        {
            bool isWinner = string.Equals(cand.ModId, winnerModId, StringComparison.Ordinal);
            string capturedOverlapKey = overlap.TargetKey;
            string capturedModId = cand.ModId;

            var (tileRoot, tileBorder, tileFill) = UguiFactory.CreateFramedBox(
                $"Cand_{cand.ModId}",
                candidatesRow,
                isWinner ? InkGoldTheme.CardSelected : InkGoldTheme.SubPanelSurface,
                isWinner ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(tileRoot.gameObject, preferredWidth: 178f, minWidth: 178f, preferredHeight: 178f, minHeight: 178f, flexibleWidth: 0f, flexibleHeight: 0f);
            UguiFactory.AddVLayout(tileFill.gameObject, spacing: 5f, padLeft: 10, padRight: 10, padTop: 8, padBottom: 8, childAlignment: TextAnchor.UpperCenter, expandWidth: true, expandHeight: false);

            BuildCoverThumbnail(tileFill.transform, cand.PortraitFile, overlap.DisplayName.Length > 0 ? overlap.DisplayName.Substring(0, 1) : "立", 96f);

            TextMeshProUGUI candNameTmp = UguiFactory.CreateText(
                "CandModName",
                tileFill.transform,
                cand.ModName,
                InkGoldTheme.FontBadge,
                isWinner ? InkGoldTheme.TextGold : InkGoldTheme.TextPrimary,
                TextAlignmentOptions.Center,
                bold: isWinner);
            UguiFactory.SetLayout(candNameTmp.gameObject, preferredHeight: 21f, minHeight: 21f);

            var (pickBtn, _, _, pickLbl) = UguiFactory.CreateOutlinedButton(
                "PickWinnerBtn",
                tileFill.transform,
                isWinner ? "当前穿戴" : "选用此立绘",
                width: 144f,
                height: 30f,
                primaryGold: isWinner,
                onClick: () =>
                {
                    UgcOverlapEntry? liveOv = store.Catalog.Overlaps.FirstOrDefault(o =>
                        string.Equals(o.TargetKey, capturedOverlapKey, StringComparison.Ordinal));
                    if (liveOv == null)
                    {
                        RefreshEntireModalView();
                        return;
                    }
                    store.SelectUgcWinnerLiveOrPersist(liveOv, capturedModId, out _, out string pickMsg);
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(pickMsg));
                    ApplyCardWinnerVisuals(capturedModId);
                    MarkSectionDirty(0);
                    RefreshChromeSidebarAndFooter();
                });

            tileHandles.Add((cand.ModId, cand.ModName, tileBorder, tileFill, candNameTmp, pickBtn.GetComponent<RectTransform>(), pickLbl));
        }
    }

    // =========================================================================
    // SECTION 3: 参数配置 (300px Fixed File Sidebar + Lossless .cfg Form Rows)
    // =========================================================================
    [HideFromIl2Cpp]
    private void BuildSectionCfgEditor(RectTransform parent)
    {
        List<(string FilePath, string FriendlyTitle)> cfgFiles = InGameStateStore.Instance.ListAvailableCfgFiles();

        RectTransform splitRoot = UguiFactory.CreateRect("CfgSplit", parent);
        UguiFactory.StretchFull(splitRoot);
        UguiFactory.AddHLayout(splitRoot.gameObject, spacing: 14f, padLeft: 16, padRight: 16, padTop: 12, padBottom: 12, expandWidth: false, expandHeight: true);

        var (leftRoot, _, leftFill) = UguiFactory.CreateFramedBox(
            "CfgFileListPane",
            splitRoot,
            InkGoldTheme.SubPanelSurface,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: true,
            rounded: true);
        UguiFactory.SetLayout(leftRoot.gameObject, preferredWidth: 300f, minWidth: 300f, flexibleWidth: 0f, flexibleHeight: 1f);

        var (fileScroll, fileContent) = UguiFactory.CreateVerticalScrollView("CfgFilesScroll", leftFill.transform, spacing: 8f, padLeft: 10, padRight: 10, padTop: 10, padBottom: 10);
        UguiFactory.StretchFull(fileScroll.GetComponent<RectTransform>());

        if (cfgFiles.Count == 0)
        {
            TextMeshProUGUI noCfg = UguiFactory.CreateText("NoCfg", fileContent, "当前尚未生成配置文件。", InkGoldTheme.FontBody, InkGoldTheme.TextMuted);
            UguiFactory.SetLayout(noCfg.gameObject, preferredHeight: 40f);
            return;
        }

        if (string.IsNullOrWhiteSpace(_selectedCfgFilePath) || cfgFiles.All(f => !f.FilePath.Equals(_selectedCfgFilePath, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedCfgFilePath = cfgFiles[0].FilePath;
            _activeCfgDoc = BepInExCfgDocument.Load(_selectedCfgFilePath);
        }
        else if (_activeCfgDoc == null || !_activeCfgDoc.FilePath.Equals(_selectedCfgFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _activeCfgDoc = BepInExCfgDocument.Load(_selectedCfgFilePath);
        }

        foreach (var item in cfgFiles)
        {
            string path = item.FilePath;
            bool selected = path.Equals(_selectedCfgFilePath, StringComparison.OrdinalIgnoreCase);
            var (btn, _, _, lbl) = UguiFactory.CreateOutlinedButton(
                $"CfgFile_{Path.GetFileName(path)}",
                fileContent,
                SteamWorkshopService.SanitizeForInGameFont(item.FriendlyTitle),
                width: 276f,
                height: 44f,
                activeState: selected,
                onClick: () =>
                {
                    ClearCfgHotkeyFocus();
                    _selectedCfgFilePath = path;
                    _activeCfgDoc = BepInExCfgDocument.Load(path);
                    RefreshEntireModalView();
                });
            UguiFactory.SetLayout(btn.gameObject, preferredHeight: 44f, minHeight: 44f, flexibleWidth: 1f, flexibleHeight: 0f);
            lbl.alignment = TextAlignmentOptions.MidlineLeft;
        }

        var (rightRoot, _, rightFill) = UguiFactory.CreateFramedBox(
            "CfgFormPane",
            splitRoot,
            InkGoldTheme.SubPanelSurface,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: true,
            rounded: true);
        UguiFactory.SetLayout(rightRoot.gameObject, minWidth: 560f, flexibleWidth: 1f, flexibleHeight: 1f);
        UguiFactory.AddVLayout(rightFill.gameObject, spacing: 0f, expandWidth: true, expandHeight: false);

        if (_activeCfgDoc == null)
        {
            return;
        }

        Image formHeader = UguiFactory.CreatePanel("FormHeader", rightFill.transform, InkGoldTheme.ChromeBarSurface);
        UguiFactory.SetLayout(formHeader.gameObject, preferredHeight: 48f, minHeight: 48f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(formHeader.gameObject, spacing: 10f, padLeft: 16, padRight: 16, padTop: 7, padBottom: 7, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI fileTitle = UguiFactory.CreateText(
            "CfgFileTitle",
            formHeader.transform,
            $"配置文件：{_activeCfgDoc.FileName}",
            InkGoldTheme.FontCardTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(fileTitle.gameObject, preferredHeight: 32f, flexibleWidth: 1f);

        UguiFactory.CreateOutlinedButton(
            "ReloadCfgBtn",
            formHeader.transform,
            "重新读取",
            width: 104f,
            height: 34f,
            onClick: () =>
            {
                if (_selectedCfgFilePath != null)
                {
                    _activeCfgDoc = BepInExCfgDocument.Load(_selectedCfgFilePath);
                    ShowToast("已重新读取磁盘配置");
                    RefreshEntireModalView();
                }
            });

        UguiFactory.CreateOutlinedButton(
            "SaveCfgBtn",
            formHeader.transform,
            "保存配置",
            width: 124f,
            height: 34f,
            primaryGold: true,
            onClick: () =>
            {
                if (_activeCfgDoc != null && _activeCfgDoc.Save())
                {
                    if (_activeCfgDoc.FileName.Equals("com.fanchen.modmanager.ingame.cfg", StringComparison.OrdinalIgnoreCase))
                    {
                        Plugin.Instance?.ReloadOwnConfig();
                        ApplyUiScaleFromConfig();
                    }
                    InGameStateStore.Instance.ReloadAll();
                    ShowToast($"已保存 {_activeCfgDoc.FileName}");
                    RefreshEntireModalView();
                }
            });

        CreateHorizontalDivider(rightFill.transform);

        var (entriesScroll, entriesContent) = UguiFactory.CreateVerticalScrollView("CfgEntriesScroll", rightFill.transform, spacing: 8f, padLeft: 14, padRight: 14, padTop: 12, padBottom: 14);
        _cfgEntriesScrollRect = entriesScroll;

        CfgEntryModel? focusedEntry = (_cfgFilterFocusedOnly ||
                                       !string.IsNullOrWhiteSpace(_cfgFocusKey) ||
                                       !string.IsNullOrWhiteSpace(_cfgFocusHotkey))
            ? FindFocusedCfgEntry(_activeCfgDoc, _cfgFocusSection, _cfgFocusKey, _cfgFocusHotkey)
            : null;

        if (focusedEntry != null)
        {
            BuildFocusedHotkeyBanner(entriesContent, _activeCfgDoc, focusedEntry);
            BuildCfgEntryRow(entriesContent, focusedEntry, forceHighlight: true);
        }

        if (!_cfgFilterFocusedOnly || focusedEntry == null)
        {
            if (focusedEntry != null)
            {
                CreateHorizontalDivider(entriesContent);
            }

            foreach (CfgSectionModel section in _activeCfgDoc.Sections)
            {
                TextMeshProUGUI secHead = UguiFactory.CreateText(
                    $"Sec_{section.Name}",
                    entriesContent,
                    $"[{section.Name}]",
                    InkGoldTheme.FontCardTitle,
                    InkGoldTheme.TextGold,
                    bold: true);
                UguiFactory.SetLayout(secHead.gameObject, preferredHeight: 30f, minHeight: 30f);

                foreach (CfgEntryModel entry in section.Entries)
                {
                    if (ReferenceEquals(entry, focusedEntry))
                    {
                        continue;
                    }
                    BuildCfgEntryRow(entriesContent, entry);
                }
            }
        }

        // Always reset ScrollRect cleanly to top so long .cfg files (65+ settings) never open at the bottom
        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(entriesContent);
        entriesContent.anchoredPosition = Vector2.zero;
        entriesScroll.verticalNormalizedPosition = 1f;
        _cfgNeedsTopScrollReset = true;
    }

    [HideFromIl2Cpp]
    private void ClearCfgHotkeyFocus()
    {
        _cfgFocusSection = null;
        _cfgFocusKey = null;
        _cfgFocusHotkey = null;
        _cfgFilterFocusedOnly = false;
    }

    [HideFromIl2Cpp]
    private void BuildFocusedHotkeyBanner(RectTransform parent, BepInExCfgDocument doc, CfgEntryModel entry)
    {
        var (bannerRoot, _, bannerFill) = UguiFactory.CreateFramedBox(
            "HotkeyFocusBanner",
            parent,
            InkGoldTheme.AmberFill,
            InkGoldTheme.CardBorderGold,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(bannerRoot.gameObject, preferredHeight: 92f, minHeight: 92f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(bannerFill.gameObject, spacing: 8f, padLeft: 14, padRight: 14, padTop: 10, padBottom: 10, expandWidth: true, expandHeight: false);

        RectTransform topRow = UguiFactory.CreateRect("BannerTopRow", bannerFill.transform);
        UguiFactory.SetLayout(topRow.gameObject, preferredHeight: 30f, minHeight: 30f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(topRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        UguiFactory.CreateStatusDot("BannerDot", topRow, InkGoldTheme.AmberText, diameter: 8f);
        string currentVal = string.IsNullOrWhiteSpace(entry.Value) ? "未设置" : entry.Value.Trim();
        TextMeshProUGUI bannerTitle = UguiFactory.CreateText(
            "BannerTitle",
            topRow,
            $"已定位冲突快捷键：[{entry.Section}] {entry.Key}（当前：{currentVal}）",
            InkGoldTheme.FontBody,
            InkGoldTheme.AmberText,
            bold: true);
        UguiFactory.SetLayout(bannerTitle.gameObject, preferredHeight: 28f, flexibleWidth: 1f, flexibleHeight: 0f);

        UguiFactory.CreateOutlinedButton(
            "ShowAllCfgParamsBtn",
            topRow,
            _cfgFilterFocusedOnly ? "显示全部参数" : "清除定位",
            width: 124f,
            height: 30f,
            onClick: () =>
            {
                ClearCfgHotkeyFocus();
                RefreshEntireModalView();
            });

        RectTransform quickRow = UguiFactory.CreateRect("QuickRebindRow", bannerFill.transform);
        UguiFactory.SetLayout(quickRow.gameObject, preferredHeight: 34f, minHeight: 34f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(quickRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI quickHint = UguiFactory.CreateText(
            "QuickRebindHint",
            quickRow,
            "快捷改键：",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary,
            bold: true);
        UguiFactory.SetLayout(quickHint.gameObject, preferredWidth: 82f, minWidth: 82f, preferredHeight: 28f, flexibleWidth: 0f, flexibleHeight: 0f);

        UguiFactory.CreateOutlinedButton(
            "QuickRebindF10Btn",
            quickRow,
            "改为 F10",
            width: 102f,
            height: 32f,
            primaryGold: true,
            onClick: () => ApplyQuickHotkeyChangeAndSave(doc, entry, "F10"));

        UguiFactory.CreateOutlinedButton(
            "QuickRebindF11Btn",
            quickRow,
            "改为 F11",
            width: 102f,
            height: 32f,
            onClick: () => ApplyQuickHotkeyChangeAndSave(doc, entry, "F11"));

        UguiFactory.CreateOutlinedButton(
            "QuickRebindNoneBtn",
            quickRow,
            "设为 None 禁用",
            width: 144f,
            height: 32f,
            onClick: () => ApplyQuickHotkeyChangeAndSave(doc, entry, "None"));
    }

    [HideFromIl2Cpp]
    private void ApplyQuickHotkeyChangeAndSave(BepInExCfgDocument doc, CfgEntryModel entry, string newValue)
    {
        entry.Value = newValue;
        if (doc.Save())
        {
            if (doc.FileName.Equals("com.fanchen.modmanager.ingame.cfg", StringComparison.OrdinalIgnoreCase))
            {
                Plugin.Instance?.ReloadOwnConfig();
                ApplyUiScaleFromConfig();
            }
            InGameStateStore.Instance.ReloadAll();
            ShowToast($"已将 [{entry.Section}] {entry.Key} 改为 {newValue} 并保存，冲突诊断已刷新");
        }
        else
        {
            ShowToast($"保存 {doc.FileName} 失败，请检查文件权限", isWarning: true);
        }
        RefreshEntireModalView();
    }

    [HideFromIl2Cpp]
    private static bool IsHotkeyLikeEntry(CfgEntryModel entry)
    {
        if (entry.Widget == CfgWidgetKind.Hotkey)
        {
            return true;
        }
        string k = entry.Key ?? "";
        return k.Contains("Hotkey", StringComparison.OrdinalIgnoreCase) ||
               k.Contains("Shortcut", StringComparison.OrdinalIgnoreCase) ||
               k.Contains("KeyCode", StringComparison.OrdinalIgnoreCase) ||
               k.Contains("ToggleKey", StringComparison.OrdinalIgnoreCase);
    }

    [HideFromIl2Cpp]
    private static CfgEntryModel? FindFocusedCfgEntry(
        BepInExCfgDocument doc,
        string? focusSection,
        string? focusKey,
        string? focusHotkey)
    {
        string sec = (focusSection ?? "").Trim();
        string key = (focusKey ?? "").Trim();
        string hk = (focusHotkey ?? "").Trim();

        if (!string.IsNullOrEmpty(key))
        {
            if (!string.IsNullOrEmpty(sec))
            {
                foreach (CfgSectionModel s in doc.Sections)
                {
                    if (!s.Name.Equals(sec, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (CfgEntryModel e in s.Entries)
                    {
                        if (e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) return e;
                    }
                }
            }

            foreach (CfgSectionModel s in doc.Sections)
            {
                foreach (CfgEntryModel e in s.Entries)
                {
                    if (e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) return e;
                }
            }
        }

        if (!string.IsNullOrEmpty(hk))
        {
            foreach (CfgSectionModel s in doc.Sections)
            {
                foreach (CfgEntryModel e in s.Entries)
                {
                    if (IsHotkeyLikeEntry(e) && e.Value.Trim().Equals(hk, StringComparison.OrdinalIgnoreCase))
                    {
                        return e;
                    }
                }
            }

            foreach (CfgSectionModel s in doc.Sections)
            {
                foreach (CfgEntryModel e in s.Entries)
                {
                    if (e.Value.Trim().Equals(hk, StringComparison.OrdinalIgnoreCase))
                    {
                        return e;
                    }
                }
            }
        }

        foreach (CfgSectionModel s in doc.Sections)
        {
            foreach (CfgEntryModel e in s.Entries)
            {
                if (IsHotkeyLikeEntry(e))
                {
                    return e;
                }
            }
        }

        return null;
    }

    [HideFromIl2Cpp]
    private void BuildCfgEntryRow(RectTransform parent, CfgEntryModel entry, bool forceHighlight = false)
    {
        bool hasDesc = !string.IsNullOrWhiteSpace(entry.Description);
        float rowHeight = hasDesc ? 64f : 50f;

        var (rowRoot, rowBorder, rowFill) = UguiFactory.CreateFramedBox(
            $"Entry_{entry.Section}_{entry.Key}",
            parent,
            forceHighlight ? InkGoldTheme.CardSelected : InkGoldTheme.CardNormal,
            (forceHighlight || entry.IsModified) ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(rowRoot.gameObject, preferredHeight: rowHeight, minHeight: rowHeight, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(rowFill.gameObject, spacing: 12f, padLeft: 16, padRight: 16, padTop: 8, padBottom: 8, childAlignment: TextAnchor.MiddleLeft);

        RectTransform labelCol = UguiFactory.CreateRect("LabelCol", rowFill.transform);
        UguiFactory.SetLayout(labelCol.gameObject, minWidth: 240f, preferredHeight: rowHeight - 16f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(labelCol.gameObject, spacing: 3f, expandWidth: true, expandHeight: false);

        string keyHeading = entry.IsModified ? $"{entry.Key} *" : entry.Key;
        TextMeshProUGUI keyTmp = UguiFactory.CreateText(
            "KeyName",
            labelCol,
            keyHeading,
            InkGoldTheme.FontBody,
            entry.IsModified ? InkGoldTheme.AmberText : InkGoldTheme.TextPrimary,
            bold: true);
        UguiFactory.SetLayout(keyTmp.gameObject, preferredHeight: 22f);

        if (hasDesc)
        {
            TextMeshProUGUI descTmp = UguiFactory.CreateText(
                "KeyDesc",
                labelCol,
                SteamWorkshopService.SanitizeForInGameFont(entry.Description),
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextSecondary);
            UguiFactory.SetLayout(descTmp.gameObject, preferredHeight: 21f);
        }

        RectTransform ctrlRow = UguiFactory.CreateRect("ControlRow", rowFill.transform);
        UguiFactory.SetLayout(ctrlRow.gameObject, preferredHeight: 34f, flexibleWidth: 0f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(ctrlRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleRight);

        Action refreshModifiedVisual = () =>
        {
            keyTmp.text = entry.IsModified ? $"{entry.Key} *" : entry.Key;
            keyTmp.color = entry.IsModified ? InkGoldTheme.AmberText : InkGoldTheme.TextPrimary;
            Color targetBorder = (forceHighlight || entry.IsModified) ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle;
            UiMotionKit.TweenColorExp(rowBorder, targetBorder, lambda: 26f);
        };

        UguiFactory.PillSwitchHandle? cfgSwitchHandle = null;
        TextMeshProUGUI? enumValTxt = null;
        TMP_InputField? numOrTextInput = null;

        switch (entry.Widget)
        {
            case CfgWidgetKind.Switch:
            {
                bool initialOn = entry.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                cfgSwitchHandle = UguiFactory.CreatePillSwitchWithHandle(
                    "CfgPillSwitch",
                    ctrlRow,
                    isOn: initialOn,
                    onToggle: () =>
                    {
                        bool nextOn = !entry.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                        entry.Value = nextOn ? "true" : "false";
                        cfgSwitchHandle?.SetState(nextOn, animate: true);
                        refreshModifiedVisual();
                    });
                break;
            }

            case CfgWidgetKind.Select:
            {
                List<string> opts = entry.AcceptableValues;
                UguiFactory.CreateOutlinedButton(
                    "PrevEnum",
                    ctrlRow,
                    "<",
                    width: 36f,
                    height: 32f,
                    onClick: () =>
                    {
                        if (opts.Count == 0) return;
                        int idx = opts.FindIndex(v => v.Equals(entry.Value, StringComparison.OrdinalIgnoreCase));
                        int next = idx <= 0 ? opts.Count - 1 : idx - 1;
                        entry.Value = opts[next];
                        if (enumValTxt != null && !enumValTxt.WasCollected) enumValTxt.text = entry.Value;
                        refreshModifiedVisual();
                    });

                var (valRoot, _, valFill) = UguiFactory.CreateFramedBox("EnumVal", ctrlRow, InkGoldTheme.InputFill, InkGoldTheme.InputBorder, 1f, false, true);
                UguiFactory.SetLayout(valRoot.gameObject, preferredWidth: 148f, minWidth: 148f, preferredHeight: 32f, minHeight: 32f);
                enumValTxt = UguiFactory.CreateText("ValText", valFill.transform, entry.Value, InkGoldTheme.FontBadge, InkGoldTheme.TextGold, TextAlignmentOptions.Center);
                UguiFactory.StretchFull(enumValTxt.rectTransform, 6f, 2f, 6f, 2f);

                UguiFactory.CreateOutlinedButton(
                    "NextEnum",
                    ctrlRow,
                    ">",
                    width: 36f,
                    height: 32f,
                    onClick: () =>
                    {
                        if (opts.Count == 0) return;
                        int idx = opts.FindIndex(v => v.Equals(entry.Value, StringComparison.OrdinalIgnoreCase));
                        int next = (idx < 0 || idx + 1 >= opts.Count) ? 0 : idx + 1;
                        entry.Value = opts[next];
                        if (enumValTxt != null && !enumValTxt.WasCollected) enumValTxt.text = entry.Value;
                        refreshModifiedVisual();
                    });
                break;
            }

            case CfgWidgetKind.Stepper:
            {
                double step = entry.IsFloat ? 0.05 : 1.0;
                if (entry.HasRange && (entry.RangeMax - entry.RangeMin) >= 50 && !entry.IsFloat)
                {
                    step = 5.0;
                }

                UguiFactory.CreateOutlinedButton(
                    "StepDown",
                    ctrlRow,
                    "-",
                    width: 36f,
                    height: 32f,
                    onClick: () =>
                    {
                        StepNumericEntry(entry, -step);
                        if (numOrTextInput != null && !numOrTextInput.WasCollected) numOrTextInput.SetTextWithoutNotify(entry.Value);
                        refreshModifiedVisual();
                    });

                var (_, numInput) = UguiFactory.CreateFramedInputField(
                    "NumInput",
                    ctrlRow,
                    entry.Value,
                    "数值",
                    width: 108f,
                    height: 32f,
                    onValueChanged: newVal =>
                    {
                        entry.Value = newVal.Trim();
                        refreshModifiedVisual();
                    });
                numOrTextInput = numInput;

                UguiFactory.CreateOutlinedButton(
                    "StepUp",
                    ctrlRow,
                    "+",
                    width: 36f,
                    height: 32f,
                    onClick: () =>
                    {
                        StepNumericEntry(entry, step);
                        if (numOrTextInput != null && !numOrTextInput.WasCollected) numOrTextInput.SetTextWithoutNotify(entry.Value);
                        refreshModifiedVisual();
                    });
                break;
            }

            case CfgWidgetKind.Hotkey:
            {
                bool isCapturing = ReferenceEquals(_capturingHotkeyEntry, entry);
                UguiFactory.CreateOutlinedButton(
                    "HotkeyCaptureBtn",
                    ctrlRow,
                    isCapturing ? "请按新键 (ESC取消)" : $"按键：{entry.Value}",
                    width: 172f,
                    height: 32f,
                    primaryGold: isCapturing,
                    onClick: () =>
                    {
                        _capturingHotkeyEntry = entry;
                        RefreshEntireModalView();
                    });
                break;
            }

            default:
            {
                var (_, txtInput) = UguiFactory.CreateFramedInputField(
                    "TextInput",
                    ctrlRow,
                    entry.Value,
                    "输入内容...",
                    width: 240f,
                    height: 32f,
                    onValueChanged: newVal =>
                    {
                        entry.Value = newVal;
                        refreshModifiedVisual();
                    });
                numOrTextInput = txtInput;
                break;
            }
        }

        if (entry.CanResetToDefault && entry.DefaultValue != null)
        {
            string defVal = entry.DefaultValue;
            UguiFactory.CreateOutlinedButton(
                "ResetDefaultBtn",
                ctrlRow,
                "恢复默认",
                width: 88f,
                height: 32f,
                onClick: () =>
                {
                    entry.Value = defVal;
                    if (cfgSwitchHandle != null)
                    {
                        cfgSwitchHandle.SetState(defVal.Equals("true", StringComparison.OrdinalIgnoreCase), animate: true);
                        refreshModifiedVisual();
                    }
                    else if (enumValTxt != null && !enumValTxt.WasCollected)
                    {
                        enumValTxt.text = defVal;
                        refreshModifiedVisual();
                    }
                    else if (numOrTextInput != null && !numOrTextInput.WasCollected)
                    {
                        numOrTextInput.SetTextWithoutNotify(defVal);
                        refreshModifiedVisual();
                    }
                    else
                    {
                        RefreshEntireModalView();
                    }
                });
        }
    }

    [HideFromIl2Cpp]
    private static void StepNumericEntry(CfgEntryModel entry, double delta)
    {
        double.TryParse(entry.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double cur);
        double next = cur + delta;
        if (entry.HasRange)
        {
            next = Math.Clamp(next, entry.RangeMin, entry.RangeMax);
        }
        entry.Value = entry.IsFloat
            ? next.ToString("0.##", CultureInfo.InvariantCulture)
            : ((long)Math.Round(next)).ToString(CultureInfo.InvariantCulture);
    }

    // =========================================================================
    // SECTION 4: 冲突与诊断 (C# Standalone Auto-Fixes + Contracts + Collapsible LogOutput.log)
    // =========================================================================
    [HideFromIl2Cpp]
    private void BuildSectionDiagnostics(RectTransform parent)
    {
        InGameStateStore store = InGameStateStore.Instance;
        store.RefreshLiveContractsAndConfigs();

        var (scroll, content) = UguiFactory.CreateVerticalScrollView("DiagTabScroll", parent, spacing: 10f, padLeft: 18, padRight: 18, padTop: 14, padBottom: 16);
        UguiFactory.StretchFull(scroll.GetComponent<RectTransform>());

        TextMeshProUGUI confHead = UguiFactory.CreateText(
            "ConflictHeader",
            content,
            "冲突检测与一键自动修复",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(confHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        List<StandaloneConflictRecord> actionable = store.GetActionableConflicts();
        if (actionable.Count == 0)
        {
            var (cleanRoot, _, cleanFill) = UguiFactory.CreateFramedBox(
                "CleanHealthCard",
                content,
                InkGoldTheme.JadeFill,
                InkGoldTheme.JadeBorder,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(cleanRoot.gameObject, preferredHeight: 52f, minHeight: 52f);
            UguiFactory.AddHLayout(cleanFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);
            UguiFactory.CreateStatusDot("Dot", cleanFill.transform, InkGoldTheme.JadeText, diameter: 8f);
            TextMeshProUGUI cleanTxt = UguiFactory.CreateText(
                "CleanText",
                cleanFill.transform,
                "未检测到代码插件冲突、高危配置项或散落异常文件，当前运行环境健康。",
                InkGoldTheme.FontBody,
                InkGoldTheme.JadeText);
            UguiFactory.SetLayout(cleanTxt.gameObject, preferredHeight: 32f, flexibleWidth: 1f);
        }
        else
        {
            foreach (StandaloneConflictRecord conflict in actionable)
            {
                bool resolved = store.IsLiveConflictResolved(conflict);
                var (cRoot, _, cFill) = UguiFactory.CreateFramedBox(
                    $"Conflict_{conflict.Id}",
                    content,
                    InkGoldTheme.CardNormal,
                    resolved ? InkGoldTheme.JadeBorder : InkGoldTheme.RoseBorder,
                    borderThickness: 1f,
                    raycastTarget: false,
                    rounded: true);
                UguiFactory.SetLayout(cRoot.gameObject, preferredHeight: 82f, minHeight: 82f);
                UguiFactory.AddHLayout(cFill.gameObject, spacing: 12f, padLeft: 16, padRight: 16, padTop: 10, padBottom: 10, childAlignment: TextAnchor.MiddleLeft);

                RectTransform textCol = UguiFactory.CreateRect("TextCol", cFill.transform);
                UguiFactory.SetLayout(textCol.gameObject, preferredHeight: 58f, flexibleWidth: 1f);
                UguiFactory.AddVLayout(textCol.gameObject, spacing: 4f, expandWidth: true, expandHeight: false);

                RectTransform cTitleRow = UguiFactory.CreateRect("TitleRow", textCol);
                UguiFactory.SetLayout(cTitleRow.gameObject, preferredHeight: 26f, minHeight: 26f);
                UguiFactory.AddHLayout(cTitleRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

                if (resolved)
                {
                    UguiFactory.CreateBadge("ResolvedBadge", cTitleRow, "已修复", InkGoldTheme.JadeFill, InkGoldTheme.JadeBorder, InkGoldTheme.JadeText, width: 88f, height: 22f, withDot: true);
                }
                else
                {
                    bool isErr = conflict.Severity.Equals("error", StringComparison.OrdinalIgnoreCase);
                    UguiFactory.CreateBadge(
                        "SevBadge",
                        cTitleRow,
                        isErr ? "高危配置" : "待处理项",
                        isErr ? InkGoldTheme.RoseFill : InkGoldTheme.AmberFill,
                        isErr ? InkGoldTheme.RoseBorder : InkGoldTheme.AmberBorder,
                        isErr ? InkGoldTheme.RoseText : InkGoldTheme.AmberText,
                        width: 84f,
                        height: 22f);
                }

                TextMeshProUGUI cTitle = UguiFactory.CreateText(
                    "Title",
                    cTitleRow,
                    SteamWorkshopService.SanitizeForInGameFont(conflict.Title),
                    InkGoldTheme.FontCardTitle,
                    InkGoldTheme.TextBright,
                    bold: true);
                UguiFactory.SetLayout(cTitle.gameObject, preferredHeight: 24f, flexibleWidth: 1f);

                TextMeshProUGUI cDesc = UguiFactory.CreateText(
                    "Desc",
                    textCol,
                    SteamWorkshopService.SanitizeForInGameFont(conflict.Description),
                    InkGoldTheme.FontBadge,
                    InkGoldTheme.TextSecondary);
                UguiFactory.SetLayout(cDesc.gameObject, preferredHeight: 24f);

                if (!resolved)
                {
                    List<StandaloneAutoFix> fixes = conflict.AutoFixes.Count > 0
                        ? conflict.AutoFixes
                        : (conflict.AutoFix != null ? new List<StandaloneAutoFix> { conflict.AutoFix } : new List<StandaloneAutoFix>());

                    foreach (StandaloneAutoFix fix in fixes.Take(2))
                    {
                        StandaloneAutoFix capturedFix = fix;
                        StandaloneConflictRecord capturedConflict = conflict;
                        string rawFixKind = capturedFix.Kind ?? "";
                        bool isDisableConsoleFix =
                            string.Equals(capturedFix.FixId, "disable_bepinex_console", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(capturedConflict.Id, "baseline:bepinex_console_enabled", StringComparison.OrdinalIgnoreCase);
                        bool isSubscribePrereqFix = rawFixKind.Equals("subscribe_workshop", StringComparison.OrdinalIgnoreCase);
                        bool isEnablePrereqFix = rawFixKind.Equals("enable_mod", StringComparison.OrdinalIgnoreCase);

                        string fixBtnLabel = isDisableConsoleFix
                            ? "禁用启动黑框"
                            : (isSubscribePrereqFix
                                ? "一键订阅前置"
                                : (isEnablePrereqFix
                                    ? "启用前置模组"
                                    : SteamWorkshopService.SanitizeForInGameFont(fix.Label)));

                        UguiFactory.CreateOutlinedButton(
                            $"Fix_{fix.FixId}",
                            cFill.transform,
                            fixBtnLabel,
                            width: 152f,
                            height: 34f,
                            primaryGold: true,
                            onClick: () =>
                            {
                                string fixKind = capturedFix.Kind ?? "";
                                if (fixKind.Equals("open_cfg_hotkey", StringComparison.OrdinalIgnoreCase) ||
                                    fixKind.Equals("open_cfg", StringComparison.OrdinalIgnoreCase))
                                {
                                    bool isHotkeyFix = fixKind.Equals("open_cfg_hotkey", StringComparison.OrdinalIgnoreCase);
                                    string? targetCfg = ResolveCfgPathForAutoFix(capturedFix, capturedConflict, store);
                                    BepInExCfgDocument? candidateDoc = (!string.IsNullOrWhiteSpace(targetCfg) && File.Exists(targetCfg))
                                        ? BepInExCfgDocument.Load(targetCfg)
                                        : null;

                                    string focusSec = FirstNonEmpty(
                                        capturedFix.CfgSection,
                                        capturedFix.Section,
                                        TryGetParam(capturedFix.Params, "cfg_section"),
                                        TryGetParam(capturedFix.Params, "section"));
                                    string focusKey = FirstNonEmpty(
                                        capturedFix.CfgKey,
                                        capturedFix.Key,
                                        TryGetParam(capturedFix.Params, "cfg_key"),
                                        TryGetParam(capturedFix.Params, "key"));
                                    string focusHk = FirstNonEmpty(
                                        capturedFix.Hotkey,
                                        TryGetParam(capturedFix.Params, "hotkey"),
                                        capturedConflict.Id.StartsWith("hotkey:", StringComparison.OrdinalIgnoreCase)
                                            ? capturedConflict.Id.Substring("hotkey:".Length).Trim()
                                            : "");

                                    string? focusSecOpt = string.IsNullOrEmpty(focusSec) ? null : focusSec;
                                    string? focusKeyOpt = string.IsNullOrEmpty(focusKey) ? null : focusKey;
                                    string? focusHkOpt = string.IsNullOrEmpty(focusHk) ? null : focusHk;

                                    CfgEntryModel? matched = candidateDoc != null
                                        ? FindFocusedCfgEntry(candidateDoc, focusSecOpt, focusKeyOpt, focusHkOpt)
                                        : null;

                                    if (isHotkeyFix && matched == null)
                                    {
                                        ClearCfgHotkeyFocus();
                                        string hkLabel = string.IsNullOrEmpty(focusHk) ? "对应" : focusHk;
                                        ShowToast(
                                            $"未在配置文件中找到可改的 {hkLabel} 按键项（该快捷键可能由作者写死在插件内，暂不支持配置改键）",
                                            isWarning: true);
                                        return;
                                    }

                                    if (candidateDoc != null && !string.IsNullOrWhiteSpace(targetCfg))
                                    {
                                        _selectedCfgFilePath = targetCfg;
                                        _activeCfgDoc = candidateDoc;
                                    }

                                    if (matched != null)
                                    {
                                        _cfgFocusSection = matched.Section;
                                        _cfgFocusKey = matched.Key;
                                        _cfgFocusHotkey = focusHkOpt;
                                        _cfgFilterFocusedOnly = isHotkeyFix;
                                        _scrollPosByName.Remove("CfgEntriesScroll");
                                        MarkSectionDirty(3);
                                        SwitchSection(3);
                                        ShowToast($"已定位冲突快捷键：[{matched.Section}] {matched.Key}（当前：{matched.Value}），可一键改键");
                                    }
                                    else
                                    {
                                        ClearCfgHotkeyFocus();
                                        _scrollPosByName.Remove("CfgEntriesScroll");
                                        MarkSectionDirty(3);
                                        SwitchSection(3);
                                        ShowToast("已打开对应插件配置文件");
                                    }
                                    return;
                                }

                                if (fixKind.Equals("open_ugc_resolver", StringComparison.OrdinalIgnoreCase) ||
                                    fixKind.Equals("navigate_overlaps", StringComparison.OrdinalIgnoreCase))
                                {
                                    SwitchSection(2);
                                    ShowToast("已跳转至外观裁决，请点击候选立绘指定生效版本");
                                    return;
                                }

                                if (fixKind.Equals("subscribe_workshop", StringComparison.OrdinalIgnoreCase))
                                {
                                    string widStr = FirstNonEmpty(
                                        TryGetParam(capturedFix.Params, "workshop_id"),
                                        capturedFix.ModId);
                                    if (ulong.TryParse(widStr, NumberStyles.None, CultureInfo.InvariantCulture, out ulong wid) && wid > 0UL)
                                    {
                                        bool subOk = SteamWorkshopService.Instance.SubscribeItem(wid, out string subMsg);
                                        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(subMsg), isWarning: !subOk);
                                        RefreshEntireModalView();
                                    }
                                    else
                                    {
                                        ShowToast("前置依赖工坊编号无效，无法发起订阅", isWarning: true);
                                    }
                                    return;
                                }

                                bool ok = store.ExecuteStandaloneAutoFix(capturedFix, out string msg);
                                if (ok && isDisableConsoleFix)
                                {
                                    ShowToast("已写入配置，下次启动游戏不再弹出黑框（不影响当前运行）");
                                }
                                else
                                {
                                    ShowToast(SteamWorkshopService.SanitizeForInGameFont(msg), isWarning: !ok);
                                }
                                RefreshEntireModalView();
                            });
                    }
                }
            }
        }

        if (store.Catalog.Overlaps.Count > 0)
        {
            var (ovLinkRoot, _, ovLinkFill) = UguiFactory.CreateFramedBox(
                "OverlapSummaryLinkCard",
                content,
                InkGoldTheme.CardNormal,
                InkGoldTheme.CardBorderSubtle,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(ovLinkRoot.gameObject, preferredHeight: 50f, minHeight: 50f);
            UguiFactory.AddHLayout(ovLinkFill.gameObject, spacing: 12f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

            UguiFactory.CreateBadge("OvInfoBadge", ovLinkFill.transform, "角色覆盖", InkGoldTheme.AmberFill, InkGoldTheme.AmberBorder, InkGoldTheme.AmberText, width: 84f, height: 22f);

            TextMeshProUGUI ovLinkText = UguiFactory.CreateText(
                "OvLinkText",
                ovLinkFill.transform,
                $"当前共有 {store.Catalog.Overlaps.Count} 位角色存在多套外观重叠，可按个人喜好指定胜出立绘。",
                InkGoldTheme.FontBody,
                InkGoldTheme.TextPrimary);
            UguiFactory.SetLayout(ovLinkText.gameObject, preferredHeight: 28f, flexibleWidth: 1f);

            UguiFactory.CreateOutlinedButton(
                "JumpOverlapTabBtn",
                ovLinkFill.transform,
                "前往外观裁决",
                width: 140f,
                height: 32f,
                onClick: () => SwitchSection(2));
        }

        // Feature 4 (v1.4.0): Runtime Harmony Code-Hook Collision Audit Card
        CreateHorizontalDivider(content);

        RectTransform harmonyHeadRow = UguiFactory.CreateRect("HarmonyAuditHeaderRow", content);
        UguiFactory.SetLayout(harmonyHeadRow.gameObject, preferredHeight: 34f, minHeight: 34f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(harmonyHeadRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI harmonyHead = UguiFactory.CreateText(
            "HarmonyAuditHeader",
            harmonyHeadRow,
            "运行时代码钩子检测 (Harmony)",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(harmonyHead.gameObject, preferredHeight: 28f, minHeight: 28f, flexibleWidth: 1f, flexibleHeight: 0f);

        UguiFactory.CreateOutlinedButton(
            "RescanHarmonyBtn",
            harmonyHeadRow,
            "重新检测",
            width: 104f,
            height: 32f,
            onClick: () =>
            {
                _cachedHarmonyAudit = NativeGameBridgeService.ScanRuntimeHarmonyCollisions();
                RebuildSingleSectionHost(4, preserveScroll: true);
                ShowToast($"已完成运行时 Harmony 扫描（共 {_cachedHarmonyAudit.TotalPatchedMethods} 个补丁函数，{_cachedHarmonyAudit.Collisions.Count} 处碰撞）");
            });

        _cachedHarmonyAudit ??= NativeGameBridgeService.ScanRuntimeHarmonyCollisions();
        HarmonyRuntimeAuditSummary hAudit = _cachedHarmonyAudit;

        if (!hAudit.Available)
        {
            var (offRoot, _, offFill) = UguiFactory.CreateFramedBox(
                "HarmonyUnavailableCard",
                content,
                InkGoldTheme.CardNormal,
                InkGoldTheme.CardBorderSubtle,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(offRoot.gameObject, preferredHeight: 48f, minHeight: 48f);
            UguiFactory.AddHLayout(offFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);
            UguiFactory.CreateStatusDot("HDotOff", offFill.transform, InkGoldTheme.TextMuted, diameter: 8f);
            TextMeshProUGUI offTxt = UguiFactory.CreateText(
                "HarmonyOffText",
                offFill.transform,
                "当前运行环境未检测到活跃 Harmony 补丁元数据，无法列出运行时函数钩子。",
                InkGoldTheme.FontBadge,
                InkGoldTheme.TextSecondary);
            UguiFactory.SetLayout(offTxt.gameObject, preferredHeight: 28f, flexibleWidth: 1f);
        }
        else if (hAudit.Collisions.Count == 0)
        {
            var (hOkRoot, _, hOkFill) = UguiFactory.CreateFramedBox(
                "HarmonyCleanCard",
                content,
                InkGoldTheme.JadeFill,
                InkGoldTheme.JadeBorder,
                borderThickness: 1f,
                raycastTarget: false,
                rounded: true);
            UguiFactory.SetLayout(hOkRoot.gameObject, preferredHeight: 52f, minHeight: 52f);
            UguiFactory.AddHLayout(hOkFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);
            UguiFactory.CreateStatusDot("HDotOk", hOkFill.transform, InkGoldTheme.JadeText, diameter: 8f);
            string benignNote = hAudit.FilteredBenignCount > 0
                ? $"（已过滤 {hAudit.FilteredBenignCount} 处良性弹窗共存补丁）"
                : "";
            TextMeshProUGUI hOkTxt = UguiFactory.CreateText(
                "HarmonyOkText",
                hOkFill.transform,
                $"已扫描 {hAudit.TotalPatchedMethods} 个运行中游戏函数补丁（涉及 {hAudit.DistinctPluginOwners} 个插件），未发现多个插件在同一函数上互相拦截{benignNote}",
                InkGoldTheme.FontBody,
                InkGoldTheme.JadeText);
            UguiFactory.SetLayout(hOkTxt.gameObject, preferredHeight: 32f, flexibleWidth: 1f);
        }
        else
        {
            string benignNote = hAudit.FilteredBenignCount > 0
                ? $"（已过滤 {hAudit.FilteredBenignCount} 处良性弹窗共存补丁）"
                : "";
            TextMeshProUGUI hSumTxt = UguiFactory.CreateText(
                "HarmonyWarnSummary",
                content,
                $"已扫描 {hAudit.TotalPatchedMethods} 个运行中游戏函数补丁（涉及 {hAudit.DistinctPluginOwners} 个插件），发现 {hAudit.Collisions.Count} 处多插件代码钩子碰撞{benignNote}：",
                InkGoldTheme.FontBadge,
                InkGoldTheme.AmberText,
                bold: true);
            UguiFactory.SetLayout(hSumTxt.gameObject, preferredHeight: 24f, minHeight: 24f);

            int colIdx = 0;
            foreach (HarmonyCollisionEntry col in hAudit.Collisions.Take(12))
            {
                colIdx++;
                bool isErr = string.Equals(col.Severity, "error", StringComparison.OrdinalIgnoreCase);
                var (hcRoot, _, hcFill) = UguiFactory.CreateFramedBox(
                    $"HarmonyCol_{colIdx}",
                    content,
                    InkGoldTheme.CardNormal,
                    isErr ? InkGoldTheme.RoseBorder : InkGoldTheme.AmberBorder,
                    borderThickness: 1f,
                    raycastTarget: false,
                    rounded: true);
                UguiFactory.SetLayout(hcRoot.gameObject, preferredHeight: 106f, minHeight: 106f);
                UguiFactory.AddVLayout(hcFill.gameObject, spacing: 5f, padLeft: 16, padRight: 16, padTop: 9, padBottom: 9, expandWidth: true, expandHeight: false);

                RectTransform hcTop = UguiFactory.CreateRect("TopRow", hcFill.transform);
                UguiFactory.SetLayout(hcTop.gameObject, preferredHeight: 24f, minHeight: 24f);
                UguiFactory.AddHLayout(hcTop.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

                UguiFactory.CreateBadge(
                    "HSevBadge",
                    hcTop,
                    isErr ? "高危碰撞" : "钩子预警",
                    isErr ? InkGoldTheme.RoseFill : InkGoldTheme.AmberFill,
                    isErr ? InkGoldTheme.RoseBorder : InkGoldTheme.AmberBorder,
                    isErr ? InkGoldTheme.RoseText : InkGoldTheme.AmberText,
                    width: 84f,
                    height: 22f);

                TextMeshProUGUI sigTmp = UguiFactory.CreateText(
                    "MethodSig",
                    hcTop,
                    $"冲突函数：{WorkshopFormatting.SanitizeExternalUgcText(col.MethodSignature)}",
                    InkGoldTheme.FontCardTitle,
                    InkGoldTheme.TextBright,
                    bold: true);
                UguiFactory.SetLayout(sigTmp.gameObject, preferredHeight: 24f, flexibleWidth: 1f);

                string ownersLine = "涉及插件：" + string.Join(" / ", col.Owners.Select(WorkshopFormatting.SanitizeExternalUgcText));
                TextMeshProUGUI ownersTmp = UguiFactory.CreateText(
                    "OwnersLine",
                    hcFill.transform,
                    ownersLine,
                    InkGoldTheme.FontBadge,
                    InkGoldTheme.TextGold);
                UguiFactory.SetLayout(ownersTmp.gameObject, preferredHeight: 22f, minHeight: 20f);

                string reasonAdvice = WorkshopFormatting.SanitizeExternalUgcText(
                    string.IsNullOrWhiteSpace(col.Advice) ? col.Reason : $"{col.Reason} {col.Advice}");
                TextMeshProUGUI raTmp = UguiFactory.CreateText(
                    "ReasonAdvice",
                    hcFill.transform,
                    reasonAdvice,
                    InkGoldTheme.FontBadge,
                    InkGoldTheme.TextSecondary,
                    wordWrap: true);
                UguiFactory.SetLayout(raTmp.gameObject, preferredHeight: 36f, minHeight: 24f);
            }
        }

        CreateHorizontalDivider(content);

        // 2. Live Community Contract Health (BuWenFanChen & A1IndexTTSMod / IManagedFeaturePlugin)
        TextMeshProUGUI contractHead = UguiFactory.CreateText(
            "ContractHeader",
            content,
            "已加载扩展实时契约状态",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(contractHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        BuildKeyValueSettingRow(
            content,
            "记忆增强引擎 (BwfcApi)",
            store.BwfcStatus.FormatSummary(),
            store.BwfcStatus.IsAvailable ? InkGoldTheme.JadeText : InkGoldTheme.TextMuted);

        if (store.ManagedFeatures.Count == 0)
        {
            BuildKeyValueSettingRow(content, "热启停扩展接口", "当前无运行中的热开关扩展实例", InkGoldTheme.TextMuted);
        }
        else
        {
            foreach (ManagedFeatureSnapshot feat in store.ManagedFeatures.Values.GroupBy(f => f.FeatureId).Select(g => g.First()))
            {
                string summary = string.IsNullOrWhiteSpace(feat.StatusMessage)
                    ? $"{feat.StateBadgeText} (v{feat.FeatureVersion})"
                    : $"{feat.StateBadgeText} · {SteamWorkshopService.SanitizeForInGameFont(feat.StatusMessage)}";
                Color col = feat.StateCode == 2 ? InkGoldTheme.JadeText : (feat.StateCode == 4 ? InkGoldTheme.RoseText : InkGoldTheme.TextSecondary);
                BuildKeyValueSettingRow(content, feat.DisplayName, summary, col);
            }
        }

        CreateHorizontalDivider(content);

        // 3. Collapsible BepInEx LogOutput.log Diagnostic Viewer
        BepInExLogSummary logSummary = store.ReadBepInExLogSummary();
        RectTransform logHeaderRow = UguiFactory.CreateRect("LogHeaderRow", content);
        UguiFactory.SetLayout(logHeaderRow.gameObject, preferredHeight: 36f, minHeight: 36f);
        UguiFactory.AddHLayout(logHeaderRow.gameObject, spacing: 12f, childAlignment: TextAnchor.MiddleLeft);

        string logTitle = logSummary.Exists
            ? $"运行日志诊断 (LogOutput.log：共 {logSummary.TotalLines} 行，错误 {logSummary.ErrorCount} 条，警告 {logSummary.WarningCount} 条)"
            : "运行日志诊断 (尚未检测到 LogOutput.log)";
        TextMeshProUGUI logHeadTmp = UguiFactory.CreateText("LogTitle", logHeaderRow, logTitle, InkGoldTheme.FontSectionTitle, InkGoldTheme.TextGold, bold: true);
        UguiFactory.SetLayout(logHeadTmp.gameObject, preferredHeight: 30f, flexibleWidth: 1f);

        if (logSummary.Exists)
        {
            UguiFactory.CreateOutlinedButton(
                "ToggleLogViewerBtn",
                logHeaderRow,
                _showBepInExLogViewer ? "收起日志" : "展开运行日志",
                width: 132f,
                height: 32f,
                onClick: () =>
                {
                    _showBepInExLogViewer = !_showBepInExLogViewer;
                    RefreshEntireModalView();
                });
        }

        UguiFactory.CreateOutlinedButton(
            "OpenMemory8848Btn",
            logHeaderRow,
            "记忆控制台 (:8848)",
            width: 172f,
            height: 32f,
            onClick: () =>
            {
                store.OpenMemoryConsole(out string msg);
                ShowToast(msg);
            });

        if (_showBepInExLogViewer && logSummary.Exists)
        {
            var (logBoxRoot, _, logBoxFill) = UguiFactory.CreateFramedBox("LogViewerBox", content, InkGoldTheme.InputFill, InkGoldTheme.InputBorder, 1f, false, true);
            UguiFactory.SetLayout(logBoxRoot.gameObject, preferredHeight: 230f, minHeight: 230f);

            var (lScroll, lContent) = UguiFactory.CreateVerticalScrollView("LogLinesScroll", logBoxFill.transform, spacing: 4f, padLeft: 12, padRight: 12, padTop: 10, padBottom: 10);
            UguiFactory.StretchFull(lScroll.GetComponent<RectTransform>());

            string combinedLog = logSummary.HighlightLines.Count > 0
                ? string.Join("\n", logSummary.HighlightLines)
                : "日志中无异常记录。";
            TextMeshProUGUI logBody = UguiFactory.CreateText(
                "LogText",
                lContent,
                combinedLog,
                InkGoldTheme.FontBadge,
                logSummary.ErrorCount > 0 ? InkGoldTheme.RoseText : InkGoldTheme.TextSecondary,
                TextAlignmentOptions.TopLeft,
                wordWrap: true);
            ContentSizeFitter lFit = logBody.gameObject.AddComponent<ContentSizeFitter>();
            lFit.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            lFit.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        }

        // 4. Static Note on Official Game Update Interop Cache Rebuild
        var (updNoteRoot, _, updNoteFill) = UguiFactory.CreateFramedBox("InteropRebuildStaticNote", content, InkGoldTheme.SubPanelSurface, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(updNoteRoot.gameObject, preferredHeight: 54f, minHeight: 54f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(updNoteFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, padTop: 6, padBottom: 6, childAlignment: TextAnchor.MiddleLeft);
        UguiFactory.CreateStatusDot("InfoDot", updNoteFill.transform, InkGoldTheme.TextGold, diameter: 8f);
        TextMeshProUGUI updNoteTxt = UguiFactory.CreateText(
            "InteropNoteText",
            updNoteFill.transform,
            "官方更新说明：游戏本体更新后，通过 Steam 直接启动首次可能黑屏或无响应约 1-2 分钟，属运行底座自动重建适配缓存的正常现象，请耐心等待勿强关，之后启动即恢复秒开。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary,
            wordWrap: true);
        UguiFactory.SetLayout(updNoteTxt.gameObject, preferredHeight: 40f, flexibleWidth: 1f, flexibleHeight: 0f);
    }

    // =========================================================================
    // SECTION 5: AI 对话 (Multi-Provider AI Config + Per-Provider API Key Vault + Online Models + Connection Test)
    // =========================================================================
    [HideFromIl2Cpp]
    private void BuildSectionAiChat(RectTransform parent)
    {
        InGameStateStore store = InGameStateStore.Instance;
        StandaloneAiSettingsSnapshot aiSnap = store.ReadAiSettings();

        string activeProviderId = !string.IsNullOrWhiteSpace(_selectedAiProviderId)
            ? _selectedAiProviderId!
            : (string.IsNullOrWhiteSpace(aiSnap.ProviderId)
                ? store.DetectAiProvider(aiSnap.UrlTrimmed, aiSnap.Model)
                : aiSnap.ProviderId);
        if (_fetchedOnlineModelsProviderId != null &&
            !string.Equals(_fetchedOnlineModelsProviderId, activeProviderId, StringComparison.OrdinalIgnoreCase))
        {
            _fetchedOnlineModels.Clear();
            _fetchedOnlineModelsProviderId = null;
        }
        StandaloneAiProviderPreset activePreset = store.GetAiProviderPreset(activeProviderId);
        if (string.IsNullOrEmpty(_customAiModelDraft) && !string.IsNullOrWhiteSpace(aiSnap.Model))
        {
            _customAiModelDraft = aiSnap.Model;
        }

        var (scroll, content) = UguiFactory.CreateVerticalScrollView("AiChatScroll", parent, spacing: 10f, padLeft: 18, padRight: 18, padTop: 14, padBottom: 16);
        UguiFactory.StretchFull(scroll.GetComponent<RectTransform>());

        // 1. Multi-Provider AI Configuration & Live Connection Test
        TextMeshProUGUI aiHead = UguiFactory.CreateText(
            "AiConfigHead",
            content,
            "AI 对话接口配置与多服务商模型切换",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(aiHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        // Current AI Endpoint Summary Card + Connection Test + 90s Timeout
        bool showTestStatusRow = _aiTestInFlight || _lastAiTestResult != null;
        float statusCardH = showTestStatusRow ? 108f : 76f;
        var (statusRoot, _, statusFill) = UguiFactory.CreateFramedBox("AiEndpointStatusCard", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(statusRoot.gameObject, preferredHeight: statusCardH, minHeight: statusCardH, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(statusFill.gameObject, spacing: 6f, padLeft: 16, padRight: 16, padTop: 9, padBottom: 9, expandWidth: true, expandHeight: false);

        RectTransform stLine1 = UguiFactory.CreateRect("StatusLine1", statusFill.transform);
        UguiFactory.SetLayout(stLine1.gameObject, preferredHeight: 32f, minHeight: 32f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(stLine1.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

        UguiFactory.CreateStatusDot("ProviderDot", stLine1, aiSnap.HasDedicatedKeyForProvider ? InkGoldTheme.JadeText : InkGoldTheme.AmberText, diameter: 8f);
        string curModelDisplay = string.IsNullOrWhiteSpace(aiSnap.Model) ? "未设置模型" : WorkshopFormatting.SanitizeExternalUgcText(aiSnap.Model);
        string keyStatusStr = aiSnap.HasDedicatedKeyForProvider
            ? $"专属密钥已记住 ({aiSnap.ApiKeyMasked})"
            : (aiSnap.HasApiKey ? $"尚未保存 {activePreset.DisplayName} 专属密钥" : "尚未填写 API Key");
        string line1Text = $"当前识别：{aiSnap.ProviderDisplayName} · 模型：{curModelDisplay} · {keyStatusStr} · 超时 {aiSnap.ResponseTimeoutSeconds} 秒";
        TextMeshProUGUI stLine1Txt = UguiFactory.CreateText("Summary", stLine1, line1Text, InkGoldTheme.FontBadge, InkGoldTheme.TextPrimary, bold: true);
        UguiFactory.SetLayout(stLine1Txt.gameObject, preferredHeight: 26f, flexibleWidth: 1f, flexibleHeight: 0f);

        var (testBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "TestAiConnectionBtn",
            stLine1,
            _aiTestInFlight ? "测试中..." : "测试连接",
            width: 118f,
            height: 32f,
            primaryGold: true,
            onClick: TriggerInGameAiConnectionTest);
        testBtn.interactable = !_aiTestInFlight;

        UguiFactory.CreateOutlinedButton(
            "Timeout90sBtn",
            stLine1,
            "设响应超时 90 秒",
            width: 148f,
            height: 32f,
            activeState: aiSnap.ResponseTimeoutSeconds == 90,
            onClick: () =>
            {
                store.ApplyRecommendedAiTimeout90s();
                string syncNote = store.LastAiHotReloaded ? "并热同步至游戏（无需重启）" : "";
                ShowToast($"已将游戏与记忆引擎响应超时设为推荐的 90 秒{syncNote}，防止长剧情断线");
                RefreshEntireModalView();
            });

        string endpointLine = string.IsNullOrWhiteSpace(aiSnap.UrlTrimmed)
            ? "当前接口地址：尚未配置（可在下方一键选择服务商并粘贴 API 密钥保存）"
            : $"当前接口地址：{WorkshopFormatting.SanitizeExternalUgcText(aiSnap.UrlTrimmed)}";
        TextMeshProUGUI stLine2Txt = UguiFactory.CreateText("EndpointUrl", statusFill.transform, endpointLine, InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(stLine2Txt.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);

        if (showTestStatusRow)
        {
            RectTransform trRow = UguiFactory.CreateRect("LastTestResultRow", statusFill.transform);
            UguiFactory.SetLayout(trRow.gameObject, preferredHeight: 24f, minHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(trRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

            if (_aiTestInFlight)
            {
                UguiFactory.CreateBadge(
                    "TestResBadge",
                    trRow,
                    "测试中",
                    InkGoldTheme.AmberFill,
                    InkGoldTheme.AmberBorder,
                    InkGoldTheme.AmberText,
                    width: 112f,
                    height: 22f,
                    withDot: true);

                TextMeshProUGUI ingTxt = UguiFactory.CreateText(
                    "TestResMsg",
                    trRow,
                    "正在向当前 AI 接口发送连通性探测，请稍候...",
                    InkGoldTheme.FontBadge,
                    InkGoldTheme.AmberText);
                UguiFactory.SetLayout(ingTxt.gameObject, preferredHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);
            }
            else if (_lastAiTestResult != null)
            {
                StandaloneAiTestResult tr = _lastAiTestResult;
                UguiFactory.CreateBadge(
                    "TestResBadge",
                    trRow,
                    tr.Ok ? "连接成功" : "连接失败",
                    tr.Ok ? InkGoldTheme.JadeFill : InkGoldTheme.RoseFill,
                    tr.Ok ? InkGoldTheme.JadeBorder : InkGoldTheme.RoseBorder,
                    tr.Ok ? InkGoldTheme.JadeText : InkGoldTheme.RoseText,
                    width: 112f,
                    height: 22f,
                    withDot: true);

                string secStr = $"{Math.Max(0.1, tr.ElapsedMs / 1000.0):0.0}s";
                string resDetail = WorkshopFormatting.SanitizeExternalUgcText(
                    tr.Ok
                        ? $"{tr.Message} ({secStr})" + (string.IsNullOrWhiteSpace(tr.ReplyPreview) ? "" : $" · 回复：{tr.ReplyPreview}")
                        : $"{tr.Message} ({secStr})");
                TextMeshProUGUI trTxt = UguiFactory.CreateText(
                    "TestResMsg",
                    trRow,
                    resDetail,
                    InkGoldTheme.FontBadge,
                    tr.Ok ? InkGoldTheme.JadeText : InkGoldTheme.RoseText);
                UguiFactory.SetLayout(trTxt.gameObject, preferredHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);
            }
        }

        // 6-Provider Selector Tab Row (total width <= 890px << 1050px, zero overflow)
        var (provRowRoot, _, provRowFill) = UguiFactory.CreateFramedBox("ProviderSelectRow", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(provRowRoot.gameObject, preferredHeight: 52f, minHeight: 52f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(provRowFill.gameObject, spacing: 8f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI pLbl = UguiFactory.CreateText("Label", provRowFill.transform, "AI 服务商：", InkGoldTheme.FontBody, InkGoldTheme.TextPrimary, bold: true);
        UguiFactory.SetLayout(pLbl.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 28f, flexibleWidth: 0f, flexibleHeight: 0f);

        (string Id, string ShortLabel, float Width)[] providerTabs =
        {
            ("deepseek", "DeepSeek", 112f),
            ("gemini", "Google Gemini", 136f),
            ("qwen", "通义千问", 104f),
            ("siliconflow", "硅基流动", 104f),
            ("doubao", "火山豆包", 104f),
            ("openai_compat", "自定义 OpenAI", 136f),
        };

        foreach (var pt in providerTabs)
        {
            string capturedId = pt.Id;
            bool isSelectedProv = string.Equals(activeProviderId, capturedId, StringComparison.OrdinalIgnoreCase);
            UguiFactory.CreateOutlinedButton(
                $"Provider_{capturedId}",
                provRowFill.transform,
                pt.ShortLabel,
                width: pt.Width,
                height: 32f,
                activeState: isSelectedProv,
                onClick: () =>
                {
                    StandaloneAiProviderPreset chosenPreset = store.GetAiProviderPreset(capturedId);
                    StandaloneAiSettingsSnapshot updated = store.SwitchAiProviderPreset(capturedId);
                    _selectedAiProviderId = capturedId;
                    _customAiModelDraft = updated.Model;
                    _apiKeyDraft = "";
                    _lastAiTestResult = null;
                    _fetchedOnlineModels.Clear();
                    _fetchedOnlineModelsProviderId = null;
                    string syncNote = store.LastAiHotReloaded ? "，并热同步至游戏（无需重启）" : "";
                    if (updated.HasDedicatedKeyForProvider)
                    {
                        ShowToast($"已切换至「{chosenPreset.DisplayName}」，自动切回专属密钥 ({updated.ApiKeyMasked}){syncNote}");
                    }
                    else
                    {
                        ShowToast($"已切换至「{chosenPreset.DisplayName}」{syncNote}，请粘贴专属密钥并点击保存密钥");
                    }
                    RefreshEntireModalView();
                });
        }

        // Per-Provider Password API Key Input & Save Row (never logs or prints raw key!)
        var (keyRowRoot, _, keyRowFill) = UguiFactory.CreateFramedBox("ApiKeyConfigRow", content, InkGoldTheme.CardNormal, aiSnap.HasDedicatedKeyForProvider ? InkGoldTheme.CardBorderSubtle : InkGoldTheme.AmberBorder, 1f, false, true);
        UguiFactory.SetLayout(keyRowRoot.gameObject, preferredHeight: 52f, minHeight: 52f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(keyRowFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI kLbl = UguiFactory.CreateText("ApiKeyLabel", keyRowFill.transform, "API 密钥：", InkGoldTheme.FontBody, InkGoldTheme.TextPrimary, bold: true);
        UguiFactory.SetLayout(kLbl.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 28f, flexibleWidth: 0f, flexibleHeight: 0f);

        UguiFactory.CreateBadge(
            "ApiKeySavedBadge",
            keyRowFill.transform,
            aiSnap.HasDedicatedKeyForProvider ? "已记住" : "未保存",
            aiSnap.HasDedicatedKeyForProvider ? InkGoldTheme.JadeFill : InkGoldTheme.AmberFill,
            aiSnap.HasDedicatedKeyForProvider ? InkGoldTheme.JadeBorder : InkGoldTheme.AmberBorder,
            aiSnap.HasDedicatedKeyForProvider ? InkGoldTheme.JadeText : InkGoldTheme.AmberText,
            width: 88f,
            height: 24f,
            withDot: true);

        string apiKeyPlaceholder = aiSnap.HasDedicatedKeyForProvider
            ? $"已记住当前服务商密钥 ({aiSnap.ApiKeyMasked})，粘贴新密钥点保存可更新..."
            : $"尚未保存 {activePreset.DisplayName} 专属密钥，请粘贴后点击保存密钥...";

        var (_, apiKeyInput) = UguiFactory.CreateFramedInputField(
            "ProviderApiKeyInput",
            keyRowFill.transform,
            _apiKeyDraft,
            apiKeyPlaceholder,
            width: 440f,
            height: 32f,
            flexibleWidth: true,
            onValueChanged: v => _apiKeyDraft = v);
        apiKeyInput.contentType = TMP_InputField.ContentType.Password;
        apiKeyInput.asteriskChar = '*';
        apiKeyInput.UpdateLabel();

        string capturedProvForKey = activeProviderId;
        string capturedProvNameForKey = activePreset.DisplayName;
        UguiFactory.CreateOutlinedButton(
            "SaveProviderApiKeyBtn",
            keyRowFill.transform,
            "保存密钥",
            width: 112f,
            height: 32f,
            primaryGold: !aiSnap.HasDedicatedKeyForProvider,
            onClick: () =>
            {
                string rawKey = apiKeyInput.text?.Trim() ?? "";
                if (StandaloneSaveAndAiService.IsMaskedOrInvalidApiKey(rawKey))
                {
                    ShowToast("请粘贴完整的真实 API 密钥（不支持空白或含省略星号的脱敏串）", isWarning: true);
                    return;
                }

                StandaloneAiSettingsSnapshot savedSnap = store.SaveProviderApiKey(capturedProvForKey, rawKey);
                if (!string.IsNullOrEmpty(savedSnap.Error))
                {
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(savedSnap.Error), isWarning: true);
                    return;
                }

                _apiKeyDraft = "";
                _lastAiTestResult = null;
                string keySyncNote = store.LastAiHotReloaded
                    ? "并热同步至游戏（无需重启）"
                    : "并同步至游戏设置";
                ShowToast($"已保存 {capturedProvNameForKey} API 密钥{keySyncNote}");
                RefreshEntireModalView();
            });

        // Dynamic Preset Models Card + Custom Model Input + Online Fetched Models Chips (up to 24)
        List<StandaloneAiModelOption> presetModels = activePreset.Models.Take(6).ToList();
        int modelRows = Math.Max(1, (presetModels.Count + 2) / 3);
        List<string> onlineModels = _fetchedOnlineModels.Take(24).ToList();
        int onlineRows = onlineModels.Count > 0 ? (onlineModels.Count + 2) / 3 : 0;
        float modelCardH = 74f + modelRows * 40f + (onlineRows > 0 ? (10f + onlineRows * 40f) : 0f);

        var (modelRowRoot, _, modelRowFill) = UguiFactory.CreateFramedBox("ModelSelectRow", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(modelRowRoot.gameObject, preferredHeight: modelCardH, minHeight: modelCardH, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(modelRowFill.gameObject, spacing: 8f, padLeft: 16, padRight: 16, padTop: 10, padBottom: 10, expandWidth: true, expandHeight: false);

        for (int rowIdx = 0; rowIdx < modelRows; rowIdx++)
        {
            List<StandaloneAiModelOption> rowSlice = presetModels.Skip(rowIdx * 3).Take(3).ToList();
            RectTransform mSubRow = UguiFactory.CreateRect($"ModelSubRow_{rowIdx}", modelRowFill.transform);
            UguiFactory.SetLayout(mSubRow.gameObject, preferredHeight: 32f, minHeight: 32f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(mSubRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

            if (rowIdx == 0)
            {
                TextMeshProUGUI mLbl = UguiFactory.CreateText("Label", mSubRow, "预设模型：", InkGoldTheme.FontBody, InkGoldTheme.TextPrimary, bold: true);
                UguiFactory.SetLayout(mLbl.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);
            }
            else
            {
                RectTransform mPad = UguiFactory.CreateRect("LabelPad", mSubRow);
                UguiFactory.SetLayout(mPad.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);
            }

            foreach (StandaloneAiModelOption opt in rowSlice)
            {
                string modelId = opt.Id;
                string recEffort = activePreset.SupportsReasoningEffort ? opt.RecommendedReasoningEffort : "";
                bool isCur = string.Equals(aiSnap.Model, modelId, StringComparison.OrdinalIgnoreCase);
                UguiFactory.CreateOutlinedButton(
                    $"Model_{modelId}",
                    mSubRow,
                    FormatConciseAiModelButtonLabel(opt),
                    width: 288f,
                    height: 32f,
                    activeState: isCur,
                    onClick: () =>
                    {
                        string? effortArg = activePreset.SupportsReasoningEffort && !string.IsNullOrEmpty(recEffort)
                            ? recEffort
                            : null;
                        store.ApplyAiModelAndEffort(model: modelId, reasoningEffort: effortArg);
                        _customAiModelDraft = modelId;
                        _lastAiTestResult = null;
                        string liveSuffix = store.LastAiHotReloaded ? "，已热同步至游戏（无需重启）" : "";
                        string suffix = effortArg != null
                            ? $"（推荐思考档位：{effortArg}，已保留原 API Key{liveSuffix}）"
                            : $"（已保留原 API Key{liveSuffix}）";
                        ShowToast($"已切换模型为 {modelId}{suffix}");
                        RefreshEntireModalView();
                    });
            }
        }

        // Custom Model / Doubao Endpoint ID Input Row + Fetch Online Models Button
        RectTransform customModelRow = UguiFactory.CreateRect("CustomModelRow", modelRowFill.transform);
        UguiFactory.SetLayout(customModelRow.gameObject, preferredHeight: 32f, minHeight: 32f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(customModelRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI cmLbl = UguiFactory.CreateText("CustomModelLabel", customModelRow, "自定义模型：", InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary, bold: true);
        UguiFactory.SetLayout(cmLbl.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 28f, flexibleWidth: 0f, flexibleHeight: 0f);

        var (_, customModelInput) = UguiFactory.CreateFramedInputField(
            "CustomAiModelInput",
            customModelRow,
            _customAiModelDraft,
            activePreset.UsesCustomEndpointHint
                ? "可填写自定义模型或火山接入点 ID（如 ep-2026xxxx）..."
                : "可填写任意自定义模型 ID（保留原 API Key）...",
            width: 380f,
            height: 32f,
            flexibleWidth: false,
            onValueChanged: v => _customAiModelDraft = v);

        UguiFactory.CreateOutlinedButton(
            "ApplyCustomModelBtn",
            customModelRow,
            "应用模型",
            width: 104f,
            height: 32f,
            onClick: () =>
            {
                string targetModel = customModelInput.text?.Trim() ?? "";
                if (string.IsNullOrEmpty(targetModel))
                {
                    ShowToast("请输入有效的模型名称或接入点 ID", isWarning: true);
                    return;
                }
                store.ApplyAiModelAndEffort(model: targetModel, reasoningEffort: null);
                _customAiModelDraft = targetModel;
                _lastAiTestResult = null;
                string liveSuffix = store.LastAiHotReloaded ? "，已热同步至游戏（无需重启）" : "";
                ShowToast($"已将对话模型设为 {targetModel}（已保留原有 API Key{liveSuffix}）");
                RefreshEntireModalView();
            });

        string capturedProvForFetch = activeProviderId;
        var (fetchModelsBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "FetchOnlineModelsBtn",
            customModelRow,
            _aiModelsFetchInFlight ? "拉取模型中..." : "拉取在线模型",
            width: 138f,
            height: 32f,
            primaryGold: false,
            onClick: () => TriggerFetchOnlineAiModels(capturedProvForFetch));
        fetchModelsBtn.interactable = !_aiModelsFetchInFlight;

        if (onlineRows > 0)
        {
            CreateHorizontalDivider(modelRowFill.transform);
            for (int oRow = 0; oRow < onlineRows; oRow++)
            {
                List<string> oSlice = onlineModels.Skip(oRow * 3).Take(3).ToList();
                RectTransform oSubRow = UguiFactory.CreateRect($"OnlineModelSubRow_{oRow}", modelRowFill.transform);
                UguiFactory.SetLayout(oSubRow.gameObject, preferredHeight: 32f, minHeight: 32f, flexibleWidth: 1f, flexibleHeight: 0f);
                UguiFactory.AddHLayout(oSubRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

                if (oRow == 0)
                {
                    TextMeshProUGUI oLbl = UguiFactory.CreateText("OnlineModelsLabel", oSubRow, "在线模型：", InkGoldTheme.FontBadge, InkGoldTheme.TextGold, bold: true);
                    UguiFactory.SetLayout(oLbl.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);
                }
                else
                {
                    RectTransform oPad = UguiFactory.CreateRect("OnlineLabelPad", oSubRow);
                    UguiFactory.SetLayout(oPad.gameObject, preferredWidth: 108f, minWidth: 108f, preferredHeight: 30f, flexibleWidth: 0f, flexibleHeight: 0f);
                }

                foreach (string onlineModelId in oSlice)
                {
                    string capturedOnlineId = onlineModelId;
                    bool isCurOnline = string.Equals(aiSnap.Model, capturedOnlineId, StringComparison.OrdinalIgnoreCase);
                    UguiFactory.CreateOutlinedButton(
                        $"OnlineModel_{capturedOnlineId}",
                        oSubRow,
                        WorkshopFormatting.SanitizeExternalUgcText(capturedOnlineId),
                        width: 288f,
                        height: 32f,
                        activeState: isCurOnline,
                        onClick: () =>
                        {
                            string? adjustedEffort = null;
                            if (StandaloneSaveAndAiService.IsGeminiModel(capturedOnlineId) &&
                                !string.IsNullOrWhiteSpace(aiSnap.ReasoningEffort))
                            {
                                string? normEff = StandaloneSaveAndAiService.NormalizeGeminiReasoningEffort(
                                    capturedOnlineId,
                                    aiSnap.ReasoningEffort);
                                if (!string.Equals(normEff ?? "", aiSnap.ReasoningEffort.Trim(), StringComparison.OrdinalIgnoreCase))
                                {
                                    adjustedEffort = normEff ?? "";
                                }
                            }
                            store.ApplyAiModelAndEffort(model: capturedOnlineId, reasoningEffort: adjustedEffort);
                            _customAiModelDraft = capturedOnlineId;
                            _lastAiTestResult = null;
                            string liveSuffix = store.LastAiHotReloaded ? "，已热同步至游戏（无需重启）" : "";
                            string effNote = !string.IsNullOrEmpty(adjustedEffort)
                                ? $"（已自动适配 {adjustedEffort} 思考档位，保留原 API Key{liveSuffix}）"
                                : $"（已保留原 API Key{liveSuffix}）";
                            ShowToast($"已切换为在线模型 {capturedOnlineId}{effNote}");
                            RefreshEntireModalView();
                        });
                }
            }
        }

        TextMeshProUGUI providerHintTmp = UguiFactory.CreateText(
            "ProviderHint",
            modelRowFill.transform,
            WorkshopFormatting.SanitizeExternalUgcText(activePreset.Hint),
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextMuted);
        UguiFactory.SetLayout(providerHintTmp.gameObject, preferredHeight: 20f, minHeight: 20f, flexibleWidth: 1f, flexibleHeight: 0f);

        // Conditional Thinking / Reasoning Effort Row (ONLY shown for Gemini or Local Gateway + Gemini!)
        bool showThinkingRow = aiSnap.SupportsReasoningEffort ||
                               activePreset.SupportsReasoningEffort ||
                               (aiSnap.IsLocalGateway && StandaloneSaveAndAiService.IsGeminiModel(aiSnap.Model));
        if (showThinkingRow)
        {
            var (effRowRoot, _, effRowFill) = UguiFactory.CreateFramedBox("EffortSelectRow", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
            UguiFactory.SetLayout(effRowRoot.gameObject, preferredHeight: 50f, minHeight: 50f);
            UguiFactory.AddHLayout(effRowFill.gameObject, spacing: 8f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

            TextMeshProUGUI eLbl = UguiFactory.CreateText("Label", effRowFill.transform, "思考延迟档位：", InkGoldTheme.FontBody, InkGoldTheme.TextPrimary, bold: true);
            UguiFactory.SetLayout(eLbl.gameObject, preferredWidth: 124f, minWidth: 124f, preferredHeight: 28f);

            (string Val, string Title, float Width)[] efforts =
            {
                ("minimal", "极速 minimal", 136f),
                ("low", "低延迟 low", 128f),
                ("medium", "标准 medium", 136f),
                ("high", "深度 high", 122f),
                ("", "跟随默认", 108f),
            };

            foreach (var ef in efforts)
            {
                string capturedEf = ef.Val;
                bool isCur = string.Equals(aiSnap.ReasoningEffort ?? "", capturedEf, StringComparison.OrdinalIgnoreCase);
                UguiFactory.CreateOutlinedButton(
                    $"Effort_{ef.Val}",
                    effRowFill.transform,
                    ef.Title,
                    width: ef.Width,
                    height: 32f,
                    activeState: isCur,
                    onClick: () =>
                    {
                        store.ApplyAiModelAndEffort(reasoningEffort: capturedEf);
                        string liveSuffix = store.LastAiHotReloaded ? "并热同步至游戏（无需重启）" : "";
                        ShowToast(string.IsNullOrEmpty(capturedEf)
                            ? $"已恢复模型默认思考档位{liveSuffix}"
                            : $"已将思考档位设为 {capturedEf}{liveSuffix}");
                        RefreshEntireModalView();
                    });
            }
        }

        // Domestic Provider Fast-Chat Row: Disable Deep Thinking (DeepSeek / Qwen / Doubao)
        bool showDisableThinkingRow = string.Equals(activeProviderId, "deepseek", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(activeProviderId, "qwen", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(activeProviderId, "doubao", StringComparison.OrdinalIgnoreCase);
        if (showDisableThinkingRow)
        {
            var (dtRowRoot, _, dtRowFill) = UguiFactory.CreateFramedBox("DisableThinkingRow", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
            UguiFactory.SetLayout(dtRowRoot.gameObject, preferredHeight: 50f, minHeight: 50f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(dtRowFill.gameObject, spacing: 12f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

            TextMeshProUGUI dtLbl = UguiFactory.CreateText("DisableThinkingLabel", dtRowFill.transform, "对话提速：关闭模型深度思考", InkGoldTheme.FontBody, InkGoldTheme.TextPrimary, bold: true);
            UguiFactory.SetLayout(dtLbl.gameObject, preferredWidth: 236f, minWidth: 220f, preferredHeight: 28f, flexibleWidth: 0f, flexibleHeight: 0f);

            TextMeshProUGUI dtHint = UguiFactory.CreateText(
                "DisableThinkingHint",
                dtRowFill.transform,
                aiSnap.DisableThinking
                    ? "已开启极速模式：跳过冗长思考链，显著加快 NPC 对话响应速度"
                    : "关闭深度思考可避免部分模型卡在思考过程，保存后立即热同步生效",
                InkGoldTheme.FontBadge,
                aiSnap.DisableThinking ? InkGoldTheme.JadeText : InkGoldTheme.TextSecondary);
            UguiFactory.SetLayout(dtHint.gameObject, preferredHeight: 26f, flexibleWidth: 1f, flexibleHeight: 0f);

            bool curDisableThinking = aiSnap.DisableThinking;
            UguiFactory.CreatePillSwitch(
                "DisableThinkingSwitch",
                dtRowFill.transform,
                isOn: curDisableThinking,
                onToggle: () =>
                {
                    bool nextVal = !curDisableThinking;
                    store.ApplyAiModelAndEffort(disableThinking: nextVal);
                    string syncNote = store.LastAiHotReloaded ? "并热同步至游戏（无需重启）" : "";
                    ShowToast(nextVal
                        ? $"已开启对话提速（关闭深度思考）{syncNote}"
                        : $"已恢复模型默认思考行为{syncNote}");
                    RefreshEntireModalView();
                });
        }

        // Optional Local AI Proxy Gateway Row (clearly marked optional for Gemini / local relay users)
        var (gwRowRoot, _, gwRowFill) = UguiFactory.CreateFramedBox("GatewayCtrlRow", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(gwRowRoot.gameObject, preferredHeight: 50f, minHeight: 50f);
        UguiFactory.AddHLayout(gwRowFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

        UguiFactory.CreateStatusDot("Dot", gwRowFill.transform, store.IsAiGatewayOnline ? InkGoldTheme.JadeText : InkGoldTheme.TextMuted, diameter: 8f);
        string gwDesc = store.IsAiGatewayOnline
            ? "本地 AI 统一网关 (:18765，可选 · Gemini 加速与代理) · 已在线"
            : (_gatewayStartPolling
                ? "本地 AI 统一网关 (:18765，可选 · Gemini 加速与代理) · 正在后台启动探测..."
                : "本地 AI 统一网关 (:18765，可选 · Gemini 加速与代理) · 未启动（国内直连服务商无需开启）");
        TextMeshProUGUI gwTxt = UguiFactory.CreateText("GwInfo", gwRowFill.transform, gwDesc, InkGoldTheme.FontBadge, store.IsAiGatewayOnline ? InkGoldTheme.JadeText : InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(gwTxt.gameObject, preferredHeight: 28f, flexibleWidth: 1f);

        if (!store.IsAiGatewayOnline)
        {
            var (startGwBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
                "StartGatewayBtn",
                gwRowFill.transform,
                _gatewayStartPolling ? "启动探测中..." : "启动本地网关",
                width: 132f,
                height: 32f,
                primaryGold: true,
                onClick: TriggerStartLocalGatewayWithPolling);
            startGwBtn.interactable = !_gatewayStartPolling;
        }

        UguiFactory.CreateOutlinedButton(
            "SyncLocalGwBtn",
            gwRowFill.transform,
            "指向本地网关",
            width: 124f,
            height: 32f,
            activeState: aiSnap.IsLocalGateway,
            onClick: () =>
            {
                store.SyncAiEndpointToLocalGateway();
                _lastAiTestResult = null;
                string liveSuffix = store.LastAiHotReloaded ? "，已热同步至游戏（无需重启）" : "";
                ShowToast($"已将游戏对话接口同步指向本地网关 http://127.0.0.1:18765/v1（已保留原 API Key{liveSuffix}）");
                RefreshEntireModalView();
            });
    }

    // =========================================================================
    // SECTION 6: 存档与自救 (StorageV1 Save Snapshot Vault + Profile Save + Vanilla Safe Rescue)
    // =========================================================================
    [HideFromIl2Cpp]
    private void BuildSectionSaveVaultAndRescue(RectTransform parent)
    {
        InGameStateStore store = InGameStateStore.Instance;
        List<StandaloneBackupInfo> backups = store.ListSaveBackups();

        var (scroll, content) = UguiFactory.CreateVerticalScrollView("SaveVaultScroll", parent, spacing: 10f, padLeft: 18, padRight: 18, padTop: 14, padBottom: 16);
        UguiFactory.StretchFull(scroll.GetComponent<RectTransform>());

        // 1. In-Game Save Snapshot Backup Vault (StorageV1)
        TextMeshProUGUI saveHead = UguiFactory.CreateText(
            "SaveVaultHeader",
            content,
            $"游戏存档快照库（StorageV1，当前共 {backups.Count} 份备份）",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(saveHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        TextMeshProUGUI saveSubDesc = UguiFactory.CreateText(
            "SaveVaultSubtitle",
            content,
            "装新模组前可一键打包整库只读备份，不影响游戏自带存档。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(saveSubDesc.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);

        var (createBarRoot, _, createBarFill) = UguiFactory.CreateFramedBox("CreateBackupBar", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(createBarRoot.gameObject, preferredHeight: 50f, minHeight: 50f);
        UguiFactory.AddHLayout(createBarFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

        var (_, noteInput) = UguiFactory.CreateFramedInputField(
            "BackupNoteInput",
            createBarFill.transform,
            _newBackupNoteDraft,
            "输入可选快照备注（如：突破金丹前 / 启用新扩展前）...",
            width: 420f,
            height: 34f,
            flexibleWidth: true,
            onValueChanged: v => _newBackupNoteDraft = v);

        UguiFactory.CreateOutlinedButton(
            "CreateSnapshotBtn",
            createBarFill.transform,
            "新建存档快照",
            width: 144f,
            height: 34f,
            primaryGold: true,
            onClick: () =>
            {
                string note = noteInput.text?.Trim() ?? "";
                bool ok = store.CreateSaveBackupNow(note, out string msg);
                if (ok)
                {
                    _newBackupNoteDraft = "";
                    InvalidateSidebarCounts();
                }
                ShowToast(msg, isWarning: !ok);
                RefreshEntireModalView();
            });

        if (backups.Count == 0)
        {
            TextMeshProUGUI noBak = UguiFactory.CreateText("NoBackups", content, "当前尚无存档备份，点击上方「新建存档快照」即可随时保护当前进度。", InkGoldTheme.FontBadge, InkGoldTheme.TextMuted);
            UguiFactory.SetLayout(noBak.gameObject, preferredHeight: 34f);
        }
        else
        {
            foreach (StandaloneBackupInfo bak in backups.Take(12))
            {
                var (bRoot, _, bFill) = UguiFactory.CreateFramedBox($"Bak_{bak.Id}", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
                UguiFactory.SetLayout(bRoot.gameObject, preferredHeight: 58f, minHeight: 58f);
                UguiFactory.AddHLayout(bFill.gameObject, spacing: 12f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

                RectTransform bInfoCol = UguiFactory.CreateRect("Info", bFill.transform);
                UguiFactory.SetLayout(bInfoCol.gameObject, preferredHeight: 44f, flexibleWidth: 1f);
                UguiFactory.AddVLayout(bInfoCol.gameObject, spacing: 2f, expandWidth: true, expandHeight: false);

                string titleLine = string.IsNullOrWhiteSpace(bak.Note)
                    ? (bak.AutoCreated ? $"自动保护快照 ({bak.Id})" : $"手动快照 ({bak.Id})")
                    : SteamWorkshopService.SanitizeForInGameFont(bak.Note);
                TextMeshProUGUI bTitle = UguiFactory.CreateText("Title", bInfoCol, titleLine, InkGoldTheme.FontBody, InkGoldTheme.TextBright, bold: true);
                UguiFactory.SetLayout(bTitle.gameObject, preferredHeight: 22f);

                string sizeStr = CatalogModEntry.FormatBytes(bak.SizeBytes);
                string subLine = $"时间：{bak.CreatedAt} · 方案：{SteamWorkshopService.SanitizeForInGameFont(bak.ProfileName)} · {bak.FileCount} 个文件 ({sizeStr})";
                TextMeshProUGUI bSub = UguiFactory.CreateText("Sub", bInfoCol, subLine, InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary);
                UguiFactory.SetLayout(bSub.gameObject, preferredHeight: 20f);

                StandaloneBackupInfo capturedBak = bak;
                UguiFactory.CreateOutlinedButton(
                    "RestoreBakBtn",
                    bFill.transform,
                    "恢复此存档并重启",
                    width: 158f,
                    height: 32f,
                    primaryGold: true,
                    onClick: () =>
                    {
                        OpenConfirmDialog(
                            "确认恢复此存档快照并重启？",
                            $"即将退出游戏并还原快照「{titleLine}」。\n重启助手在覆盖存档前会自动为当前状态创建一份安全保护快照，防止误操作丢失。",
                            "确认恢复并重启",
                            showQueueOnlyButton: false,
                            onConfirm: () =>
                            {
                                bool ok = store.RestoreSaveBackupAndRestart(capturedBak.ZipPath, out string msg);
                                ShowToast(msg, isWarning: !ok);
                            });
                    });

                UguiFactory.CreateOutlinedButton(
                    "DeleteBakBtn",
                    bFill.transform,
                    "删除",
                    width: 68f,
                    height: 32f,
                    onClick: () =>
                    {
                        bool ok = store.DeleteSaveBackup(capturedBak.Id, out string msg);
                        if (ok) InvalidateSidebarCounts();
                        ShowToast(SteamWorkshopService.SanitizeForInGameFont(msg), isWarning: !ok);
                        RefreshEntireModalView();
                    });
            }
        }

        CreateHorizontalDivider(content);

        // 2. Profile Share Code (Clipboard-First Export / Online Preflight / Batch Subscribe Import)
        BuildShareCodeCard(content, store);

        CreateHorizontalDivider(content);

        // 3. Profile Saving & 1-Click Vanilla Safe Rescue
        TextMeshProUGUI profHead = UguiFactory.CreateText(
            "ProfileRescueHead",
            content,
            "方案另存与纯净原版自救",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(profHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        var (profBoxRoot, _, profBoxFill) = UguiFactory.CreateFramedBox("ProfRescueBar", content, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(profBoxRoot.gameObject, preferredHeight: 54f, minHeight: 54f);
        UguiFactory.AddHLayout(profBoxFill.gameObject, spacing: 10f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

        var (_, profInput) = UguiFactory.CreateFramedInputField(
            "NewProfileInput",
            profBoxFill.transform,
            _newProfileNameDraft,
            "输入新配置方案名称（保存当前启用组合）...",
            width: 340f,
            height: 34f,
            flexibleWidth: true,
            onValueChanged: v => _newProfileNameDraft = v);

        UguiFactory.CreateOutlinedButton(
            "SaveProfileBtn",
            profBoxFill.transform,
            "保存新方案",
            width: 118f,
            height: 34f,
            onClick: () =>
            {
                bool ok = store.SaveCurrentAsNewProfile(profInput.text, out string msg);
                if (ok) _newProfileNameDraft = "";
                ShowToast(msg, isWarning: !ok);
                RefreshEntireModalView();
            });

        UguiFactory.CreateOutlinedButton(
            "VanillaRescueBtn",
            profBoxFill.transform,
            "还原纯净原版并重启",
            width: 176f,
            height: 34f,
            onClick: () =>
            {
                OpenConfirmDialog(
                    "确认还原纯净原版运行环境？",
                    "将安全停用扩展注入层、移除合成外观覆盖层并恢复所有被隐藏的原版外观文件，随后自动重启游戏。\n您的所有游戏存档与参数配置文件均会完好保留（后续在桌面盒子点击应用变更即可随时恢复模组）。",
                    "确认还原并重启",
                    showQueueOnlyButton: false,
                    onConfirm: () =>
                    {
                        bool ok = store.RescueToVanillaAndRestart(out string msg);
                        ShowToast(msg, isWarning: !ok);
                    });
            });

        // 4. Safe One-Click Self-Uninstall Card (removes only FanChenModManager; preserves saves, BepInEx, and all other mods)
        var (suRoot, _, suFill) = UguiFactory.CreateFramedBox("SelfUninstallCard", content, InkGoldTheme.CardNormal, InkGoldTheme.RoseBorder, 1f, false, true);
        UguiFactory.SetLayout(suRoot.gameObject, preferredHeight: 72f, minHeight: 72f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(suFill.gameObject, spacing: 14f, padLeft: 16, padRight: 16, padTop: 10, padBottom: 10, childAlignment: TextAnchor.MiddleLeft);

        RectTransform suInfo = UguiFactory.CreateRect("SelfUninstallInfo", suFill.transform);
        UguiFactory.SetLayout(suInfo.gameObject, preferredHeight: 50f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(suInfo.gameObject, spacing: 4f, expandWidth: true, expandHeight: false);

        TextMeshProUGUI suTitle = UguiFactory.CreateText(
            "SelfUninstallCardTitle",
            suInfo,
            "彻底卸载凡尘模组盒子本体",
            InkGoldTheme.FontBody,
            InkGoldTheme.RoseText,
            bold: true);
        UguiFactory.SetLayout(suTitle.gameObject, preferredHeight: 22f, minHeight: 22f);

        TextMeshProUGUI suSub = UguiFactory.CreateText(
            "SelfUninstallCardDesc",
            suInfo,
            "安全移除盒子 Patcher、游戏内插件、重启助手与运行缓存；完整保留您的存档、BepInEx 底座与其他所有模组。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(suSub.gameObject, preferredHeight: 22f, minHeight: 20f);

        CreateDangerOutlinedButton(
            "SelfUninstallBtn",
            suFill.transform,
            "卸载凡尘模组盒子（保留存档与其他模组）",
            width: 316f,
            height: 36f,
            armed: false,
            onClick: OpenSelfUninstallDialog);
    }

    [HideFromIl2Cpp]
    private void BuildShareCodeCard(RectTransform parent, InGameStateStore store)
    {
        TextMeshProUGUI scHead = UguiFactory.CreateText(
            "ShareCodeHeader",
            parent,
            "方案分享码 / 一键抄作业合集",
            InkGoldTheme.FontSectionTitle,
            InkGoldTheme.TextGold,
            bold: true);
        UguiFactory.SetLayout(scHead.gameObject, preferredHeight: 28f, minHeight: 28f);

        TextMeshProUGUI scSub = UguiFactory.CreateText(
            "ShareCodeSubtitle",
            parent,
            "将当前已启用的模组与角色外观搭配导出为短分享码，或从剪贴板导入他人方案一键套用。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(scSub.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);

        // Export Box
        bool hasExportPreview = _lastShareExport != null && _lastShareExport.Ok && !string.IsNullOrWhiteSpace(_lastShareExport.ShortPreview);
        float exportCardH = hasExportPreview ? 96f : 58f;
        var (expRoot, _, expFill) = UguiFactory.CreateFramedBox("ShareExportCard", parent, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(expRoot.gameObject, preferredHeight: exportCardH, minHeight: exportCardH, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(expFill.gameObject, spacing: 8f, padLeft: 16, padRight: 16, padTop: 10, padBottom: 10, expandWidth: true, expandHeight: false);

        RectTransform expRow = UguiFactory.CreateRect("ExportActionRow", expFill.transform);
        UguiFactory.SetLayout(expRow.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(expRow.gameObject, spacing: 12f, childAlignment: TextAnchor.MiddleLeft);

        UguiFactory.CreateOutlinedButton(
            "ExportCopyShareCodeBtn",
            expRow,
            "导出并复制分享码",
            width: 172f,
            height: 34f,
            primaryGold: true,
            onClick: () =>
            {
                ShareCodeExportResult exp = store.ExportProfileShareCode(includeCfgOverrides: _shareIncludeCfgOverrides);
                _lastShareExport = exp;
                if (exp.Ok)
                {
                    bool copied = TrySetClipboardText(exp.ShareCode);
                    ShowToast(copied
                        ? $"已导出并复制分享码至剪贴板（{exp.CharCount} 字符，可直接粘贴分享）"
                        : $"分享码已生成（{exp.CharCount} 字符），但写入系统剪贴板失败", isWarning: !copied);
                }
                else
                {
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(exp.Message), isWarning: true);
                }
                RefreshEntireModalView();
            });

        UguiFactory.CreatePillSwitch(
            "ShareIncludeCfgSwitch",
            expRow,
            isOn: _shareIncludeCfgOverrides,
            onToggle: () =>
            {
                _shareIncludeCfgOverrides = !_shareIncludeCfgOverrides;
                RefreshEntireModalView();
            });

        TextMeshProUGUI expOptLbl = UguiFactory.CreateText(
            "ShareIncludeCfgLabel",
            expRow,
            "一并分享已修改的模组参数（自动过滤密钥与路径）",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(expOptLbl.gameObject, preferredHeight: 28f, flexibleWidth: 1f, flexibleHeight: 0f);

        if (hasExportPreview && _lastShareExport != null)
        {
            TextMeshProUGUI prevTxt = UguiFactory.CreateText(
                "ShareExportPreviewText",
                expFill.transform,
                $"已复制摘要：{WorkshopFormatting.SanitizeExternalUgcText(_lastShareExport.ShortPreview)}",
                InkGoldTheme.FontBadge,
                InkGoldTheme.JadeText);
            UguiFactory.SetLayout(prevTxt.gameObject, preferredHeight: 26f, minHeight: 26f, flexibleWidth: 1f, flexibleHeight: 0f);
        }

        // Import & Online Preflight Box
        bool hasPreflight = _pendingSharePreflight != null && _pendingSharePayload != null;
        int extraHintLines = 0;
        if (hasPreflight && _pendingSharePreflight != null)
        {
            if (_pendingSharePreflight.ToSubscribe.Count > 0) extraHintLines++;
            if (_pendingSharePreflight.UnavailableOrPrivateSkip.Count > 0) extraHintLines++;
            if (_pendingSharePreflight.LocalModsHint.Count > 0) extraHintLines++;
        }
        bool hasCfgChoices = hasPreflight && _pendingSharePreflight != null && _pendingSharePreflight.CfgOverrideEntryCount > 0;
        float impCardH = hasPreflight
            ? (138f + extraHintLines * 24f + (hasCfgChoices ? 36f : 0f))
            : 58f;

        var (impRoot, _, impFill) = UguiFactory.CreateFramedBox("ShareImportCard", parent, InkGoldTheme.CardNormal, hasPreflight ? InkGoldTheme.CardBorderGold : InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(impRoot.gameObject, preferredHeight: impCardH, minHeight: impCardH, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddVLayout(impFill.gameObject, spacing: 8f, padLeft: 16, padRight: 16, padTop: 10, padBottom: 10, expandWidth: true, expandHeight: false);

        RectTransform impTopRow = UguiFactory.CreateRect("ImportTopRow", impFill.transform);
        UguiFactory.SetLayout(impTopRow.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
        UguiFactory.AddHLayout(impTopRow.gameObject, spacing: 12f, childAlignment: TextAnchor.MiddleLeft);

        var (readClipBtn, _, _, _) = UguiFactory.CreateOutlinedButton(
            "ReadClipboardPreflightBtn",
            impTopRow,
            _sharePreflightInFlight ? "正在在线预检..." : "从剪贴板读取并预检",
            width: 196f,
            height: 34f,
            primaryGold: !hasPreflight,
            onClick: TriggerShareCodeClipboardPreflight);
        readClipBtn.interactable = !_sharePreflightInFlight;

        TextMeshProUGUI impHintLbl = UguiFactory.CreateText(
            "ImportHint",
            impTopRow,
            "先复制以 FCMM2: 或 FCMM1: 开头的分享码，再点击左侧按钮自动在线核验缺失工坊项与下架条目。",
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextSecondary);
        UguiFactory.SetLayout(impHintLbl.gameObject, preferredHeight: 28f, flexibleWidth: 1f, flexibleHeight: 0f);

        if (hasPreflight && _pendingSharePreflight != null && _pendingSharePayload != null)
        {
            ShareCodePreflightReport rep = _pendingSharePreflight;
            ShareCodePayload pl = _pendingSharePayload;
            string planName = string.IsNullOrWhiteSpace(pl.Name) ? "分享导入方案" : WorkshopFormatting.SanitizeExternalUgcText(pl.Name);

            string summaryLine =
                $"方案「{planName}」预检结果：已安装 {rep.Installed.Count} · 待订阅 {rep.ToSubscribe.Count} · 已下架/私有跳过 {rep.UnavailableOrPrivateSkip.Count} · 版本更新提示 {rep.UpdatedVersionHint.Count} · 外部本地模组 {rep.LocalModsHint.Count}";
            TextMeshProUGUI repSum = UguiFactory.CreateText("PreflightSummary", impFill.transform, summaryLine, InkGoldTheme.FontBadge, InkGoldTheme.TextGold, bold: true);
            UguiFactory.SetLayout(repSum.gameObject, preferredHeight: 24f, minHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);

            if (rep.ToSubscribe.Count > 0)
            {
                string subPreview = string.Join("、", rep.ToSubscribe.Take(5).Select(x => WorkshopFormatting.SanitizeExternalUgcText(string.IsNullOrWhiteSpace(x.Title) ? x.WorkshopId : x.Title)));
                if (rep.ToSubscribe.Count > 5) subPreview += $" 等 {rep.ToSubscribe.Count} 项";
                TextMeshProUGUI subLine = UguiFactory.CreateText("PreflightToSub", impFill.transform, $"将自动订阅：{subPreview}", InkGoldTheme.FontBadge, InkGoldTheme.TextPrimary);
                UguiFactory.SetLayout(subLine.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);
            }

            if (rep.UnavailableOrPrivateSkip.Count > 0)
            {
                string skipPreview = string.Join("、", rep.UnavailableOrPrivateSkip.Take(4).Select(x => WorkshopFormatting.SanitizeExternalUgcText(string.IsNullOrWhiteSpace(x.Title) ? x.WorkshopId : x.Title)));
                TextMeshProUGUI skipLine = UguiFactory.CreateText("PreflightSkip", impFill.transform, $"已下架或私有将跳过：{skipPreview}", InkGoldTheme.FontBadge, InkGoldTheme.AmberText);
                UguiFactory.SetLayout(skipLine.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);
            }

            if (rep.LocalModsHint.Count > 0)
            {
                string localPreview = string.Join("、", rep.LocalModsHint.Take(4).Select(x => WorkshopFormatting.SanitizeExternalUgcText(string.IsNullOrWhiteSpace(x.Name) ? x.Slug : x.Name)));
                TextMeshProUGUI localLine = UguiFactory.CreateText("PreflightLocalHint", impFill.transform, $"需自行补充外部本地模组：{localPreview}", InkGoldTheme.FontBadge, InkGoldTheme.TextSecondary);
                UguiFactory.SetLayout(localLine.gameObject, preferredHeight: 22f, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);
            }

            if (hasCfgChoices)
            {
                RectTransform cfgOptRow = UguiFactory.CreateRect("ImportCfgOptRow", impFill.transform);
                UguiFactory.SetLayout(cfgOptRow.gameObject, preferredHeight: 30f, minHeight: 30f, flexibleWidth: 1f, flexibleHeight: 0f);
                UguiFactory.AddHLayout(cfgOptRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

                UguiFactory.CreatePillSwitch(
                    "ShareImportApplyCfgSwitch",
                    cfgOptRow,
                    isOn: _shareImportApplyCfg,
                    onToggle: () =>
                    {
                        _shareImportApplyCfg = !_shareImportApplyCfg;
                        RefreshEntireModalView();
                    });

                TextMeshProUGUI cfgOptLbl = UguiFactory.CreateText(
                    "ImportCfgOptLbl",
                    cfgOptRow,
                    $"同步导入 .cfg 参数覆盖（共 {rep.CfgOverrideEntryCount} 项，绝不修改框架配置与 AI 密钥）",
                    InkGoldTheme.FontBadge,
                    InkGoldTheme.TextPrimary);
                UguiFactory.SetLayout(cfgOptLbl.gameObject, preferredHeight: 24f, flexibleWidth: 1f, flexibleHeight: 0f);
            }

            RectTransform applyRow = UguiFactory.CreateRect("ImportApplyRow", impFill.transform);
            UguiFactory.SetLayout(applyRow.gameObject, preferredHeight: 36f, minHeight: 36f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(applyRow.gameObject, spacing: 10f, childAlignment: TextAnchor.MiddleLeft);

            UguiFactory.CreateOutlinedButton(
                "ApplyShareCodeImportBtn",
                applyRow,
                "一键订阅缺失项并应用方案",
                width: 236f,
                height: 34f,
                primaryGold: true,
                onClick: () =>
                {
                    ShareCodeImportResult imp = store.ApplyImportedShareCode(
                        pl,
                        applyCfgOverrides: _shareImportApplyCfg,
                        remoteDetails: _pendingShareRemoteDetails,
                        isSubscribedInSteam: wid => SteamWorkshopService.Instance.IsItemEffectivelySubscribed(wid));
                    if (!imp.Ok)
                    {
                        ShowToast(WorkshopFormatting.SanitizeExternalUgcText(imp.Message), isWarning: true);
                        return;
                    }

                    int queuedSubs = imp.MissingWorkshopIds.Count > 0
                        ? SteamWorkshopService.Instance.EnqueueBatchSubscribe(imp.MissingWorkshopIds)
                        : 0;

                    CatalogProfileEntry? importedProf = store.Catalog.Profiles.FirstOrDefault(p =>
                        string.Equals(p.Name, imp.ProfileName, StringComparison.Ordinal));
                    int liveAvatars = 0;
                    if (importedProf != null)
                    {
                        store.TryApplyProfileAvatarsLive(importedProf, out liveAvatars, out _);
                    }

                    _pendingSharePayload = null;
                    _pendingSharePreflight = null;
                    _pendingShareRemoteDetails = null;
                    _shareImportApplyCfg = false;

                    string avatarPart = liveAvatars > 0 ? $"，已即时应用 {liveAvatars} 位角色立绘" : "";
                    string toastMsg = queuedSubs > 0
                        ? $"已应用方案「{imp.ProfileName}」{avatarPart}并排队订阅 {queuedSubs} 项缺失工坊模组，待下载完成后请点击底栏「保存并重启游戏」"
                        : (store.PendingRestartCount > 0
                            ? $"已应用方案「{imp.ProfileName}」{avatarPart}，点击底栏「保存并重启游戏」即可生效"
                            : $"已应用方案「{imp.ProfileName}」{avatarPart}（免重启生效）");
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(toastMsg));
                    RefreshEntireModalView();
                });

            UguiFactory.CreateOutlinedButton(
                "CancelSharePreflightBtn",
                applyRow,
                "取消预检",
                width: 104f,
                height: 34f,
                onClick: () =>
                {
                    _pendingSharePayload = null;
                    _pendingSharePreflight = null;
                    _pendingShareRemoteDetails = null;
                    _shareImportApplyCfg = false;
                    RefreshEntireModalView();
                });
        }
    }

    [HideFromIl2Cpp]
    private void TriggerShareCodeClipboardPreflight()
    {
        if (_sharePreflightInFlight)
        {
            return;
        }

        if (!TryGetClipboardText(out string clipText) || string.IsNullOrWhiteSpace(clipText))
        {
            ShowToast("剪贴板为空，请先复制以 FCMM2: 或 FCMM1: 开头的方案分享码", isWarning: true);
            return;
        }

        if (!StandaloneShareCode.TryDecodeShareCode(clipText, out ShareCodePayload? decoded, out string err) || decoded == null)
        {
            ShowToast(WorkshopFormatting.SanitizeExternalUgcText(err), isWarning: true);
            return;
        }

        _sharePreflightInFlight = true;
        _pendingSharePayload = decoded;
        _pendingSharePreflight = null;
        _pendingShareRemoteDetails = null;
        _shareImportApplyCfg = false;
        ShowToast($"已解析方案「{WorkshopFormatting.SanitizeExternalUgcText(decoded.Name)}」，正在在线预检 {decoded.WorkshopMods.Count} 项工坊模组...");
        RefreshEntireModalView();

        var idsToCheck = new List<ulong>();
        foreach (ShareCodeWorkshopModItem item in decoded.WorkshopMods)
        {
            if (ulong.TryParse(item.Id?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong wid) && wid > 0UL)
            {
                idsToCheck.Add(wid);
            }
        }

        ShareCodePayload capturedPayload = decoded;
        Task.Run(async () =>
        {
            Dictionary<ulong, WorkshopPreflightRemoteInfo>? remoteDetails = null;
            try
            {
                if (idsToCheck.Count > 0)
                {
                    remoteDetails = await SteamWorkshopService.Instance.FetchRemotePreflightBatchAsync(idsToCheck).ConfigureAwait(false);
                }
            }
            catch
            {
                // Graceful offline fallback: EvaluateShareCodePreflight works cleanly with null remoteDetails
            }

            ShareCodePreflightReport report = InGameStateStore.Instance.EvaluateShareCodePreflight(
                capturedPayload,
                remoteDetails,
                isSubscribedInSteam: wid => SteamWorkshopService.Instance.IsItemEffectivelySubscribed(wid));

            EnqueueMainThreadUiAction(() =>
            {
                _sharePreflightInFlight = false;
                _pendingSharePayload = capturedPayload;
                _pendingShareRemoteDetails = remoteDetails;
                _pendingSharePreflight = report;
                ShowToast($"预检完成：已装 {report.Installed.Count} · 待订阅 {report.ToSubscribe.Count} · 跳过 {report.UnavailableOrPrivateSkip.Count}");
                if (_isModalOpen && _activeSectionIndex == 6)
                {
                    RefreshEntireModalView();
                }
            });
        });
    }

    [HideFromIl2Cpp]
    private bool IsDangerActionArmed(string key) =>
        string.Equals(_armedDangerConfirmKey, key, StringComparison.Ordinal) &&
        Time.unscaledTime <= _armedDangerConfirmExpireUnscaledTime;

    [HideFromIl2Cpp]
    private void ArmDangerAction(string key)
    {
        _armedDangerConfirmKey = key;
        _armedDangerConfirmExpireUnscaledTime = Time.unscaledTime + 5.0f;
    }

    [HideFromIl2Cpp]
    private void ClearArmedDangerAction()
    {
        _armedDangerConfirmKey = null;
        _armedDangerConfirmExpireUnscaledTime = 0f;
    }

    [HideFromIl2Cpp]
    private static bool TryResolveInstalledWorkshopId(CatalogModEntry mod, out ulong wid)
    {
        wid = 0UL;
        string candidate = !string.IsNullOrWhiteSpace(mod.WorkshopId)
            ? mod.WorkshopId!.Trim()
            : (mod.Id.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)
                ? mod.Id.Substring("workshop:".Length).Trim()
                : mod.Id.Trim());
        return ulong.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out wid) && wid > 0UL;
    }

    [HideFromIl2Cpp]
    private static Button CreateDangerOutlinedButton(
        string name,
        Transform parent,
        string text,
        float width,
        float height,
        bool armed,
        Action onClick,
        bool isOverlayWidget = false)
    {
        var (btn, border, fill, label) = UguiFactory.CreateOutlinedButton(
            name,
            parent,
            text,
            width: width,
            height: height,
            primaryGold: false,
            activeState: false,
            onClick: onClick,
            isOverlayWidget: isOverlayWidget);
        border.color = InkGoldTheme.RoseBorder;
        fill.color = armed ? InkGoldTheme.RoseFill : InkGoldTheme.BtnNormalFill;
        label.color = InkGoldTheme.RoseText;
        label.fontStyle = armed ? FontStyles.Bold : FontStyles.Normal;
        return btn;
    }

    [HideFromIl2Cpp]
    private static bool TrySetClipboardText(string text)
    {
        try
        {
            GUIUtility.systemCopyBuffer = text ?? "";
            return true;
        }
        catch
        {
            return false;
        }
    }

    [HideFromIl2Cpp]
    private static bool TryGetClipboardText(out string text)
    {
        try
        {
            text = GUIUtility.systemCopyBuffer ?? "";
            return true;
        }
        catch
        {
            text = "";
            return false;
        }
    }

    [HideFromIl2Cpp]
    private void UpdateInteropRebuiltBanner()
    {
        if (!_interopNoticeChecked)
        {
            bool readyToCheck = TitleAndEscapeEntryHooks.IsTitleMainMenuActive() ||
                                (Time.unscaledTime - _hostAwakeUnscaledTime) >= 1.5f;
            if (readyToCheck)
            {
                _interopNoticeChecked = true;
                try
                {
                    if (InGameStateStore.Instance.TryConsumeInteropRebuiltNotice(out InteropRebuiltNotice? notice) &&
                        notice != null &&
                        _interopNoticeBannerGo != null &&
                        !_interopNoticeBannerGo.WasCollected)
                    {
                        string msg = string.IsNullOrWhiteSpace(notice.Message)
                            ? "检测到《不问凡尘》本体已更新，运行底座缓存已自动重建完成，后续启动将恢复秒开。"
                            : WorkshopFormatting.SanitizeExternalUgcText(notice.Message);
                        if (_interopNoticeLabel != null && !_interopNoticeLabel.WasCollected)
                        {
                            _interopNoticeLabel.text = msg;
                        }
                        if (_interopNoticeCanvasGroup != null && !_interopNoticeCanvasGroup.WasCollected)
                        {
                            _interopNoticeCanvasGroup.alpha = 1f;
                        }
                        _interopNoticeBannerGo.SetActive(true);
                        _interopNoticeExpireUnscaledTime = Time.unscaledTime + 6.0f;
                    }
                }
                catch
                {
                    // Never disrupt startup frame if notice file is unreadable
                }
            }
        }

        if (_interopNoticeBannerGo != null && !_interopNoticeBannerGo.WasCollected && _interopNoticeBannerGo.activeSelf)
        {
            float remaining = _interopNoticeExpireUnscaledTime - Time.unscaledTime;
            if (remaining <= 0f)
            {
                GameObject toDestroy = _interopNoticeBannerGo;
                _interopNoticeBannerGo = null;
                _interopNoticeCanvasGroup = null;
                _interopNoticeLabel = null;
                UnityEngine.Object.Destroy(toDestroy);
            }
            else if (remaining < 0.8f && _interopNoticeCanvasGroup != null && !_interopNoticeCanvasGroup.WasCollected)
            {
                _interopNoticeCanvasGroup.alpha = Mathf.Clamp01(remaining / 0.8f);
            }
        }
    }

    // =========================================================================
    // Shared Helpers (Thumbnails, Hotkeys, Toast, Save & Restart)
    // =========================================================================
    [HideFromIl2Cpp]
    private static void BuildKeyValueSettingRow(Transform parent, string label, string value, Color valueColor)
    {
        var (rowRoot, _, rowFill) = UguiFactory.CreateFramedBox($"Row_{label}", parent, InkGoldTheme.CardNormal, InkGoldTheme.CardBorderSubtle, 1f, false, true);
        UguiFactory.SetLayout(rowRoot.gameObject, preferredHeight: 48f, minHeight: 48f);
        UguiFactory.AddHLayout(rowFill.gameObject, spacing: 12f, padLeft: 16, padRight: 16, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI lbl = UguiFactory.CreateText("Label", rowFill.transform, label, InkGoldTheme.FontBody, InkGoldTheme.TextPrimary, bold: true);
        UguiFactory.SetLayout(lbl.gameObject, preferredWidth: 200f, minWidth: 180f, preferredHeight: 28f);

        TextMeshProUGUI val = UguiFactory.CreateText("Value", rowFill.transform, SteamWorkshopService.SanitizeForInGameFont(value), InkGoldTheme.FontBadge, valueColor);
        UguiFactory.SetLayout(val.gameObject, preferredHeight: 28f, flexibleWidth: 1f);
    }

    [HideFromIl2Cpp]
    private void EnqueueMainThreadUiAction(Action action)
    {
        if (action != null)
        {
            _mainThreadUiQueue.Enqueue(action);
        }
    }

    [HideFromIl2Cpp]
    private void DrainMainThreadUiQueue()
    {
        int budget = 16;
        while (budget-- > 0 && _mainThreadUiQueue.TryDequeue(out Action? act))
        {
            try
            {
                act?.Invoke();
            }
            catch
            {
                // Never throw inside Unity Update main-thread UI queue
            }
        }
    }

    [HideFromIl2Cpp]
    private void TriggerStartLocalGatewayWithPolling()
    {
        if (_gatewayStartPolling)
        {
            return;
        }

        InGameStateStore store = InGameStateStore.Instance;
        bool ok = store.TryStartLocalAiGateway(out string msg);
        if (!ok)
        {
            ShowToast(WorkshopFormatting.SanitizeExternalUgcText(msg), isWarning: true);
            RefreshEntireModalView();
            return;
        }

        _gatewayStartPolling = true;
        ShowToast("正在后台启动本地 AI 网关 (:18765)，自动探测连接中...");
        RefreshEntireModalView();

        Task.Run(async () =>
        {
            bool online = false;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(700).ConfigureAwait(false);
                online = await InGameStateStore.Instance.ProbeLocalAiGatewayOnceAsync(450).ConfigureAwait(false);
                if (online)
                {
                    break;
                }
            }

            EnqueueMainThreadUiAction(() =>
            {
                _gatewayStartPolling = false;
                RefreshHeaderGatewayBadge();
                if (online)
                {
                    ShowToast("本地 AI 统一网关 (:18765) 已启动并在线！");
                }
                else
                {
                    ShowToast("本地 AI 网关未能及时就绪（14s 超时），请确认已安装 Python 环境或手动运行桌面端", isWarning: true);
                }

                if (_isModalOpen && _activeSectionIndex == 5)
                {
                    RefreshEntireModalView();
                }
            });
        });
    }

    [HideFromIl2Cpp]
    private void TriggerInGameAiConnectionTest()
    {
        if (_aiTestInFlight)
        {
            return;
        }

        _aiTestInFlight = true;
        ShowToast("正在测试当前 AI 接口连接，请稍候...");
        RefreshEntireModalView();

        Task.Run(async () =>
        {
            StandaloneAiTestResult result;
            try
            {
                result = await InGameStateStore.Instance.TestAiConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new StandaloneAiTestResult
                {
                    Ok = false,
                    ElapsedMs = 0,
                    Message = $"测试连接异常：{StandaloneSaveAndAiService.SanitizeSecretText(ex.Message)}",
                };
            }

            result.Message = WorkshopFormatting.SanitizeExternalUgcText(result.Message);
            result.ReplyPreview = WorkshopFormatting.SanitizeExternalUgcText(result.ReplyPreview);

            EnqueueMainThreadUiAction(() =>
            {
                _aiTestInFlight = false;
                _lastAiTestResult = result;
                string secStr = $"{Math.Max(0.1, result.ElapsedMs / 1000.0):0.0}s";
                string toastText = result.Ok
                    ? $"连接成功 ({secStr}) · {result.Message}"
                    : $"测试连接失败 ({secStr})：{result.Message}";
                ShowToast(WorkshopFormatting.SanitizeExternalUgcText(toastText), isWarning: !result.Ok);

                if (_isModalOpen && _activeSectionIndex == 5)
                {
                    RefreshEntireModalView();
                }
            });
        });
    }

    [HideFromIl2Cpp]
    private void TriggerFetchOnlineAiModels(string currentProviderId)
    {
        if (_aiModelsFetchInFlight)
        {
            return;
        }

        _aiModelsFetchInFlight = true;
        ShowToast("正在从当前接口拉取在线模型列表，请稍候...");
        RefreshEntireModalView();

        Task.Run(async () =>
        {
            StandaloneAiModelsFetchResult result;
            try
            {
                result = await InGameStateStore.Instance.FetchAvailableAiModelsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new StandaloneAiModelsFetchResult
                {
                    Ok = false,
                    ElapsedMs = 0,
                    Message = $"拉取在线模型异常：{StandaloneSaveAndAiService.SanitizeSecretText(ex.Message)}",
                };
            }

            result.Message = WorkshopFormatting.SanitizeExternalUgcText(result.Message);

            EnqueueMainThreadUiAction(() =>
            {
                _aiModelsFetchInFlight = false;
                if (result.Ok && result.Models.Count > 0)
                {
                    _fetchedOnlineModels = result.Models
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Take(24)
                        .ToList();
                    _fetchedOnlineModelsProviderId = currentProviderId;
                    string secStr = $"{Math.Max(0.1, result.ElapsedMs / 1000.0):0.0}s";
                    string okSummary = string.IsNullOrWhiteSpace(result.Message)
                        ? $"已拉取 {_fetchedOnlineModels.Count} 个在线模型"
                        : result.Message;
                    ShowToast($"{okSummary} ({secStr})，点击下方模型芯片即可切换");
                }
                else
                {
                    ShowToast(WorkshopFormatting.SanitizeExternalUgcText(result.Message), isWarning: true);
                }

                if (_isModalOpen && _activeSectionIndex == 5)
                {
                    RefreshEntireModalView();
                }
            });
        });
    }

    [HideFromIl2Cpp]
    private static string FormatConciseAiModelButtonLabel(StandaloneAiModelOption opt)
    {
        string id = opt.Id ?? "";
        string shortTag = id.ToLowerInvariant() switch
        {
            "gemini-3.5-flash-lite" => "极速",
            "gemini-3.8-flash" => "轻量",
            "gemini-helium" => "高速",
            "gemini-4-hydrogen" => "均衡",
            "gemini-4-neon" => "文笔",
            "gemini-4-carbon" => "旗舰",
            _ => string.IsNullOrWhiteSpace(opt.Tag) ? "" : opt.Tag.Trim(),
        };
        if (id.Length >= 24 || string.IsNullOrEmpty(shortTag))
        {
            return id;
        }
        return $"{id} · {shortTag}";
    }

    [HideFromIl2Cpp]
    private static void BuildCoverThumbnail(
        Transform parent,
        string? imagePath,
        string fallbackGlyph,
        float size,
        string? remoteCoverUrl = null)
    {
        var (boxRoot, _, boxFill) = UguiFactory.CreateFramedBox(
            "ThumbBox",
            parent,
            InkGoldTheme.InputFill,
            InkGoldTheme.CardBorderSubtle,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        UguiFactory.SetLayout(boxRoot.gameObject, preferredWidth: size, minWidth: size, preferredHeight: size, minHeight: size, flexibleWidth: 0f, flexibleHeight: 0f);

        // Avoid synchronous File.Exists on the main thread during card build loops;
        // WorkshopThumbnailCache verifies and decodes local paths asynchronously off the main thread.
        bool hasLocalPath = !string.IsNullOrWhiteSpace(imagePath);
        bool hasRemoteUrl = !string.IsNullOrWhiteSpace(remoteCoverUrl);

        if (hasLocalPath || hasRemoteUrl)
        {
            TextMeshProUGUI glyph = UguiFactory.CreateText(
                "Glyph",
                boxFill.transform,
                fallbackGlyph,
                Mathf.Max(15f, size * 0.36f),
                InkGoldTheme.TextMuted,
                TextAlignmentOptions.Center,
                bold: true);
            UguiFactory.StretchFull(glyph.rectTransform);

            Image art = UguiFactory.CreatePanel("AsyncArt", boxFill.transform, WorkshopThumbnailCache.PlaceholderTint, raycastTarget: false, rounded: true);
            UguiFactory.StretchFull(art.rectTransform, 1f, 1f, 1f, 1f);
            art.preserveAspect = true;

            int reqPx = Mathf.Clamp((int)Mathf.Round(size * 2.5f), 120, 240);
            WorkshopThumbnailCache.Instance.BindToImage(
                targetImage: art,
                previewUrl: hasRemoteUrl ? remoteCoverUrl : null,
                placeholder: UguiFactory.GetRoundedBoxSprite(),
                localFallbackPath: hasLocalPath ? imagePath : null,
                targetWidth: reqPx,
                targetHeight: reqPx);
        }
        else
        {
            TextMeshProUGUI glyph = UguiFactory.CreateText(
                "Glyph",
                boxFill.transform,
                fallbackGlyph,
                Mathf.Max(15f, size * 0.36f),
                InkGoldTheme.TextGold,
                TextAlignmentOptions.Center,
                bold: true);
            UguiFactory.StretchFull(glyph.rectTransform);
        }
    }

    [HideFromIl2Cpp]
    private static float ReadMouseWheelY()
    {
        try
        {
            Mouse? mouse = Mouse.current;
            if (mouse != null)
            {
                return mouse.scroll.ReadValue().y;
            }
        }
        catch
        {
            // Fallback only when New Input System Mouse.current is unavailable
        }

        if (_legacyInputDisabled)
        {
            return 0f;
        }

        try
        {
            return Input.mouseScrollDelta.y;
        }
        catch (InvalidOperationException)
        {
            _legacyInputDisabled = true;
            LegacyInputExceptionCount++;
            return 0f;
        }
        catch
        {
            return 0f;
        }
    }

    [HideFromIl2Cpp]
    private void UpdateModalHeaderDrag()
    {
        if (_modalBackdropRect == null || _modalBackdropRect.WasCollected ||
            _modalWindowRect == null || _modalWindowRect.WasCollected ||
            _headerBarRect == null || _headerBarRect.WasCollected)
        {
            _isDraggingModal = false;
            return;
        }

        if ((_confirmOverlayGo != null && !_confirmOverlayGo.WasCollected && _confirmOverlayGo.activeSelf) ||
            (_selfUninstallOverlayGo != null && !_selfUninstallOverlayGo.WasCollected && _selfUninstallOverlayGo.activeSelf))
        {
            _isDraggingModal = false;
            return;
        }

        if (!TryReadLeftMousePointer(out Vector2 screenPos, out bool pressedThisFrame, out bool isHeld, out bool releasedThisFrame))
        {
            _isDraggingModal = false;
            return;
        }

        if (pressedThisFrame)
        {
            if (!RectTransformUtility.RectangleContainsScreenPoint(_headerBarRect, screenPos, null))
            {
                return;
            }

            foreach (RectTransform btnRt in _headerInteractiveRects)
            {
                if (btnRt != null && !btnRt.WasCollected &&
                    btnRt.gameObject.activeInHierarchy &&
                    RectTransformUtility.RectangleContainsScreenPoint(btnRt, screenPos, null))
                {
                    return;
                }
            }

            float now = Time.unscaledTime;
            if ((now - _lastHeaderClickUnscaledTime) <= 0.32f &&
                (screenPos - _lastHeaderClickScreenPos).sqrMagnitude <= 196f)
            {
                _modalWindowRect.anchoredPosition = Vector2.zero;
                _isDraggingModal = false;
                _lastHeaderClickUnscaledTime = -10f;
                return;
            }

            _lastHeaderClickUnscaledTime = now;
            _lastHeaderClickScreenPos = screenPos;

            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(_modalBackdropRect, screenPos, null, out Vector2 startLocal))
            {
                _dragPointerOffset = _modalWindowRect.anchoredPosition - startLocal;
                _isDraggingModal = true;
            }
            return;
        }

        if (!_isDraggingModal)
        {
            return;
        }

        if (!isHeld || releasedThisFrame)
        {
            _isDraggingModal = false;
            return;
        }

        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(_modalBackdropRect, screenPos, null, out Vector2 curLocal))
        {
            Vector2 target = curLocal + _dragPointerOffset;
            Rect bgRect = _modalBackdropRect.rect;
            Rect winRect = _modalWindowRect.rect;

            if (bgRect.width > 100f && bgRect.height > 100f && winRect.width > 100f && winRect.height > 100f)
            {
                float bgHalfW = bgRect.width * 0.5f;
                float bgHalfH = bgRect.height * 0.5f;
                float winHalfW = winRect.width * 0.5f;
                float winHalfH = winRect.height * 0.5f;

                float maxOffsetX = Mathf.Max(180f, bgHalfW + winHalfW - 280f);
                float maxY = Mathf.Max(0f, bgHalfH - winHalfH);
                float minY = -bgHalfH - winHalfH + 72f;

                target.x = Mathf.Clamp(target.x, -maxOffsetX, maxOffsetX);
                target.y = Mathf.Clamp(target.y, Mathf.Min(minY, maxY), maxY);
            }

            _modalWindowRect.anchoredPosition = target;
        }
    }

    [HideFromIl2Cpp]
    private static bool TryReadLeftMousePointer(
        out Vector2 screenPos,
        out bool pressedThisFrame,
        out bool isHeld,
        out bool releasedThisFrame)
    {
        screenPos = Vector2.zero;
        pressedThisFrame = false;
        isHeld = false;
        releasedThisFrame = false;

        try
        {
            Mouse? mouse = Mouse.current;
            if (mouse != null)
            {
                screenPos = mouse.position.ReadValue();
                pressedThisFrame = mouse.leftButton.wasPressedThisFrame;
                isHeld = mouse.leftButton.isPressed;
                releasedThisFrame = mouse.leftButton.wasReleasedThisFrame;
                return true;
            }
        }
        catch
        {
            // Fall through to UnityInput fallback
        }

        if (_legacyInputDisabled)
        {
            return false;
        }

        try
        {
            if (UnityInput.Current != null)
            {
                Vector3 mp = UnityInput.Current.mousePosition;
                screenPos = new Vector2(mp.x, mp.y);
                pressedThisFrame = UnityInput.Current.GetMouseButtonDown(0);
                isHeld = UnityInput.Current.GetMouseButton(0);
                releasedThisFrame = false;
                return true;
            }
        }
        catch (InvalidOperationException)
        {
            _legacyInputDisabled = true;
            LegacyInputExceptionCount++;
        }
        catch
        {
            // No pointer available
        }

        return false;
    }

    [HideFromIl2Cpp]
    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                return c!.Trim();
            }
        }
        return "";
    }

    [HideFromIl2Cpp]
    private static string? TryGetParam(Dictionary<string, string>? dict, string key)
    {
        if (dict != null && dict.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
        {
            return val;
        }
        return null;
    }

    [HideFromIl2Cpp]
    private static string? ResolveCfgPathForAutoFix(
        StandaloneAutoFix fix,
        StandaloneConflictRecord conflict,
        InGameStateStore store)
    {
        List<(string FilePath, string FriendlyTitle)> available = store.ListAvailableCfgFiles();
        string cfgFileHint = FirstNonEmpty(
            fix.CfgFile,
            fix.File,
            TryGetParam(fix.Params, "cfg_file"),
            TryGetParam(fix.Params, "file"));

        if (!string.IsNullOrWhiteSpace(cfgFileHint))
        {
            string cleanName = Path.GetFileName(cfgFileHint);
            var directHit = available.FirstOrDefault(x =>
                Path.GetFileName(x.FilePath).Equals(cleanName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(directHit.FilePath))
            {
                return directHit.FilePath;
            }

            string diskCandidate = Path.Combine(Paths.ConfigPath, cleanName);
            if (File.Exists(diskCandidate))
            {
                return diskCandidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(fix.ModId))
        {
            CatalogModEntry? targetMod = store.Catalog.Mods.FirstOrDefault(m => m.Id == fix.ModId);
            if (targetMod != null)
            {
                string? byMod = FindCfgFileForMod(targetMod, store);
                if (!string.IsNullOrWhiteSpace(byMod))
                {
                    return byMod;
                }
            }
        }

        foreach (string affectedId in conflict.AffectedMods)
        {
            CatalogModEntry? mod = store.Catalog.Mods.FirstOrDefault(m => m.Id == affectedId);
            if (mod != null)
            {
                string? byAffected = FindCfgFileForMod(mod, store);
                if (!string.IsNullOrWhiteSpace(byAffected))
                {
                    return byAffected;
                }
            }
        }

        return available.FirstOrDefault().FilePath;
    }

    [HideFromIl2Cpp]
    private static string? FindCfgFileForMod(CatalogModEntry mod, InGameStateStore store)
    {
        List<(string FilePath, string FriendlyTitle)> all = store.ListAvailableCfgFiles();
        foreach (string c in mod.CfgFiles)
        {
            var hit = all.FirstOrDefault(x => Path.GetFileName(x.FilePath).Equals(c, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(hit.FilePath))
            {
                return hit.FilePath;
            }
        }
        if (!string.IsNullOrWhiteSpace(mod.BepInExGuid))
        {
            string target = $"{mod.BepInExGuid}.cfg";
            var hit = all.FirstOrDefault(x => Path.GetFileName(x.FilePath).Equals(target, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(hit.FilePath))
            {
                return hit.FilePath;
            }
        }
        foreach (string pd in mod.PluginDirs)
        {
            var hit = all.FirstOrDefault(x => Path.GetFileNameWithoutExtension(x.FilePath).Contains(pd, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(hit.FilePath))
            {
                return hit.FilePath;
            }
        }
        return null;
    }

    [HideFromIl2Cpp]
    private void OnSaveAndRestartClicked()
    {
        bool inGameplay = _openedFromGameplay || !TitleAndEscapeEntryHooks.IsTitleMainMenuActive();
        if (inGameplay)
        {
            OpenConfirmDialog(
                "确认重启游戏？",
                "当前正处于游玩存档中，立即重启将丢失尚未保存的对话或当前进度。\n建议选择「仅保存队列（下次启动生效）」，先返回游戏正常保存存档。",
                "确认立即重启",
                showQueueOnlyButton: true,
                onConfirm: () =>
                {
                    InGameStateStore.Instance.SaveQueueAndRestartGame(out string msg);
                    ShowToast(msg);
                });
            return;
        }

        InGameStateStore.Instance.SaveQueueAndRestartGame(out string rMsg);
        ShowToast(rMsg);
    }

    [HideFromIl2Cpp]
    private void ShowToast(string message, bool isWarning = false)
    {
        if (_toastBannerGo == null || _toastBannerText == null)
        {
            return;
        }

        if (_toastBorderImg != null && _toastFillImg != null)
        {
            _toastBorderImg.color = isWarning ? InkGoldTheme.AmberBorder : InkGoldTheme.JadeBorder;
            _toastFillImg.color = isWarning ? InkGoldTheme.AmberFill : InkGoldTheme.JadeFill;
        }
        _toastBannerText.color = isWarning ? InkGoldTheme.AmberText : InkGoldTheme.JadeText;
        _toastBannerText.text = SteamWorkshopService.SanitizeForInGameFont(message);
        UiMotionKit.CancelTweensFor(_toastCg);
        _toastBannerGo.SetActive(true);
        if (_toastCg != null && !_toastCg.WasCollected)
        {
            _toastCg.alpha = 0f;
            UiMotionKit.TweenAlphaExp(_toastCg, 1f, lambda: 34f);
        }
        _toastExpireUnscaledTime = Time.unscaledTime + 4.5f;
    }

    [HideFromIl2Cpp]
    private void UpdateToastExpiration()
    {
        if (_toastBannerGo != null && _toastBannerGo.activeSelf && Time.unscaledTime >= _toastExpireUnscaledTime)
        {
            _toastExpireUnscaledTime = float.MaxValue;
            if (_toastCg != null && !_toastCg.WasCollected)
            {
                UiMotionKit.TweenAlphaExp(_toastCg, 0f, lambda: 30f, deactivateOnComplete: true);
            }
            else
            {
                _toastBannerGo.SetActive(false);
            }
        }
    }

    [HideFromIl2Cpp]
    private void UpdateL2FallbackPillVisibility()
    {
        if (_l2PillGo == null || _l2PillGo.WasCollected)
        {
            return;
        }

        bool shouldShow = !_isModalOpen &&
                          (Plugin.EnableTitleButton == null || Plugin.EnableTitleButton.Value) &&
                          TitleAndEscapeEntryHooks.IsTitleMainMenuActive() &&
                          !TitleAndEscapeEntryHooks.IsL1ButtonAlive();

        if (_l2PillGo.activeSelf != shouldShow)
        {
            _l2PillGo.SetActive(shouldShow);
            SyncTopCanvasEnabled();
        }

        if (shouldShow && _l2PillLabel != null && !_l2PillLabel.WasCollected)
        {
            string hk = Plugin.ToggleHotkey?.Value.ToString() ?? "F9";
            string dirtyTag = InGameStateStore.Instance.HasPendingRestartChanges ? " · 待重启" : "";
            string nextText = $"凡尘模组盒子 · {hk}{dirtyTag}";
            if (!string.Equals(_lastL2PillText, nextText, StringComparison.Ordinal))
            {
                _lastL2PillText = nextText;
                _l2PillLabel.text = nextText;
            }
        }
    }

    [HideFromIl2Cpp]
    private void EnsureToggleHotkeyCache(KeyboardShortcut shortcut)
    {
        string raw = shortcut.ToString();
        if (string.Equals(_cachedToggleShortcutRaw, raw, StringComparison.Ordinal))
        {
            return;
        }
        _cachedToggleShortcutRaw = raw;
        _cachedToggleMainKey = shortcut.MainKey;
        var mods = new List<KeyCode>();
        foreach (KeyCode mod in shortcut.Modifiers)
        {
            mods.Add(mod);
        }
        _cachedToggleModifiers = mods.Count == 0 ? Array.Empty<KeyCode>() : mods.ToArray();
    }

    [HideFromIl2Cpp]
    private static bool AreModifiersHeldNewInput(Keyboard kb, KeyCode[] modifiers)
    {
        for (int i = 0; i < modifiers.Length; i++)
        {
            bool held = modifiers[i] switch
            {
                KeyCode.LeftControl => kb.leftCtrlKey.isPressed,
                KeyCode.RightControl => kb.rightCtrlKey.isPressed,
                KeyCode.LeftShift => kb.leftShiftKey.isPressed,
                KeyCode.RightShift => kb.rightShiftKey.isPressed,
                KeyCode.LeftAlt => kb.leftAltKey.isPressed,
                KeyCode.RightAlt => kb.rightAltKey.isPressed,
                _ => false,
            };
            if (!held)
            {
                return false;
            }
        }
        return true;
    }

    [HideFromIl2Cpp]
    private bool CheckToggleHotkeyPressed()
    {
        if (Time.frameCount == _lastToggleFrame)
        {
            return false;
        }

        KeyboardShortcut shortcut = Plugin.ToggleHotkey?.Value ?? new KeyboardShortcut(KeyCode.F9);
        if (shortcut.MainKey == KeyCode.None)
        {
            return false;
        }

        EnsureToggleHotkeyCache(shortcut);

        bool triggered = false;
        Keyboard? kb = null;
        try
        {
            kb = Keyboard.current;
        }
        catch
        {
            kb = null;
        }

        if (kb != null)
        {
            // Zero-exception New Input System fast path (never triggers legacy Input InvalidOperationException)
            if (IsKeyCodePressedThisFrameNewInput(_cachedToggleMainKey) &&
                (_cachedToggleModifiers.Length == 0 || AreModifiersHeldNewInput(kb, _cachedToggleModifiers)))
            {
                triggered = true;
            }
        }
        else if (!_legacyInputDisabled)
        {
            try
            {
                if (shortcut.IsDown())
                {
                    triggered = true;
                }
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
                LegacyInputExceptionCount++;
            }
            catch
            {
                // Ignore transient input error
            }
        }

        if (triggered)
        {
            _lastToggleFrame = Time.frameCount;
            return true;
        }

        return false;
    }

    [HideFromIl2Cpp]
    private static bool CheckEscapePressed()
    {
        try
        {
            Keyboard? kb = Keyboard.current;
            if (kb != null)
            {
                return kb.escapeKey.wasPressedThisFrame;
            }
        }
        catch
        {
            // Fallback to UnityInput only when Keyboard.current is unavailable
        }

        if (_legacyInputDisabled)
        {
            return false;
        }

        try
        {
            return UnityInput.Current != null && UnityInput.Current.GetKeyDown(KeyCode.Escape);
        }
        catch (InvalidOperationException)
        {
            _legacyInputDisabled = true;
            LegacyInputExceptionCount++;
            return false;
        }
        catch
        {
            return false;
        }
    }

    [HideFromIl2Cpp]
    private void PollHotkeyCapture()
    {
        if (_capturingHotkeyEntry == null)
        {
            return;
        }

        if (CheckEscapePressed())
        {
            _capturingHotkeyEntry = null;
            RefreshEntireModalView();
            return;
        }

        KeyCode[] candidateKeys =
        {
            KeyCode.F1, KeyCode.F2, KeyCode.F3, KeyCode.F4,
            KeyCode.F5, KeyCode.F6, KeyCode.F7, KeyCode.F8,
            KeyCode.F9, KeyCode.F10, KeyCode.F11, KeyCode.F12,
            KeyCode.Insert, KeyCode.Delete, KeyCode.Home, KeyCode.End,
            KeyCode.PageUp, KeyCode.PageDown, KeyCode.BackQuote,
        };

        foreach (KeyCode kc in candidateKeys)
        {
            bool down = false;
            try
            {
                down = (UnityInput.Current != null && UnityInput.Current.GetKeyDown(kc)) ||
                       IsKeyCodePressedThisFrameNewInput(kc);
            }
            catch
            {
                // Ignore key check failure
            }

            if (down)
            {
                _capturingHotkeyEntry.Value = kc.ToString();
                _capturingHotkeyEntry = null;
                _lastToggleFrame = Time.frameCount;
                RefreshEntireModalView();
                return;
            }
        }
    }

    [HideFromIl2Cpp]
    private static bool IsKeyCodePressedThisFrameNewInput(KeyCode kc)
    {
        Keyboard? kb = Keyboard.current;
        if (kb == null)
        {
            return false;
        }

        return kc switch
        {
            KeyCode.F1 => kb.f1Key.wasPressedThisFrame,
            KeyCode.F2 => kb.f2Key.wasPressedThisFrame,
            KeyCode.F3 => kb.f3Key.wasPressedThisFrame,
            KeyCode.F4 => kb.f4Key.wasPressedThisFrame,
            KeyCode.F5 => kb.f5Key.wasPressedThisFrame,
            KeyCode.F6 => kb.f6Key.wasPressedThisFrame,
            KeyCode.F7 => kb.f7Key.wasPressedThisFrame,
            KeyCode.F8 => kb.f8Key.wasPressedThisFrame,
            KeyCode.F9 => kb.f9Key.wasPressedThisFrame,
            KeyCode.F10 => kb.f10Key.wasPressedThisFrame,
            KeyCode.F11 => kb.f11Key.wasPressedThisFrame,
            KeyCode.F12 => kb.f12Key.wasPressedThisFrame,
            KeyCode.Insert => kb.insertKey.wasPressedThisFrame,
            KeyCode.Delete => kb.deleteKey.wasPressedThisFrame,
            KeyCode.Home => kb.homeKey.wasPressedThisFrame,
            KeyCode.End => kb.endKey.wasPressedThisFrame,
            KeyCode.PageUp => kb.pageUpKey.wasPressedThisFrame,
            KeyCode.PageDown => kb.pageDownKey.wasPressedThisFrame,
            KeyCode.BackQuote => kb.backquoteKey.wasPressedThisFrame,
            _ => false,
        };
    }

    [HideFromIl2Cpp]
    private static RectTransform CreateAdaptiveGuidanceCard(
        string cardName,
        Transform parent,
        Color fillColor,
        Color borderColor,
        Color titleColor,
        string title,
        string body,
        float unitsPerLine = 18.5f,
        string? copyPassword = null,
        Action<string>? onCopyPassword = null)
    {
        string cleanTitle = WorkshopFormatting.SanitizeExternalUgcText(title);
        string cleanBody = WorkshopFormatting.SanitizeExternalUgcText(body);

        var (gRoot, _, gBoxFill) = UguiFactory.CreateFramedBox(
            cardName,
            parent,
            fillColor,
            borderColor,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);

        // Outer border root uses a 1px-padded VerticalLayoutGroup wrapping gBoxFill so the parent
        // VerticalLayoutGroup always receives the real wrapped card height (never collapsing to ~12px).
        UguiFactory.AddVLayout(gRoot.gameObject, spacing: 0f, padLeft: 1, padRight: 1, padTop: 1, padBottom: 1, expandWidth: true, expandHeight: false);
        UguiFactory.SetLayout(gRoot.gameObject, flexibleWidth: 1f, flexibleHeight: 0f);

        UguiFactory.AddVLayout(gBoxFill.gameObject, spacing: 6f, padLeft: 12, padRight: 12, padTop: 10, padBottom: 10, expandWidth: true, expandHeight: false);
        UguiFactory.SetLayout(gBoxFill.gameObject, flexibleWidth: 1f, flexibleHeight: 0f);

        TextMeshProUGUI gHeadTmp = UguiFactory.CreateText(
            "GuidanceTitle",
            gBoxFill.transform,
            cleanTitle,
            InkGoldTheme.FontBadge,
            titleColor,
            TextAlignmentOptions.TopLeft,
            bold: true,
            wordWrap: true);
        UguiFactory.SetLayout(gHeadTmp.gameObject, minHeight: 22f, flexibleWidth: 1f, flexibleHeight: 0f);

        int estLines = EstimateWrappedTextLines(cleanBody, unitsPerLine: unitsPerLine);
        float minBodyH = Mathf.Max(22f, estLines * 22f);

        TextMeshProUGUI gBodyTmp = UguiFactory.CreateText(
            "GuidanceBody",
            gBoxFill.transform,
            cleanBody,
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.TopLeft,
            wordWrap: true);
        UguiFactory.SetLayout(gBodyTmp.gameObject, minHeight: minBodyH, flexibleWidth: 1f, flexibleHeight: 0f);

        if (!string.IsNullOrEmpty(copyPassword))
        {
            string capturedPwd = copyPassword!;
            RectTransform pwdRow = UguiFactory.CreateRect("PwdBtnRow", gBoxFill.transform);
            UguiFactory.SetLayout(pwdRow.gameObject, preferredHeight: 32f, minHeight: 32f, flexibleWidth: 1f, flexibleHeight: 0f);
            UguiFactory.AddHLayout(pwdRow.gameObject, spacing: 8f, childAlignment: TextAnchor.MiddleLeft);

            UguiFactory.CreateOutlinedButton(
                "CopyArchivePwdBtn",
                pwdRow,
                $"复制密码 ({capturedPwd})",
                width: 186f,
                height: 30f,
                primaryGold: true,
                onClick: () =>
                {
                    GUIUtility.systemCopyBuffer = capturedPwd;
                    onCopyPassword?.Invoke(capturedPwd);
                });
        }

        return gRoot;
    }

    [HideFromIl2Cpp]
    private static bool TryGetWorkshopPreSubscribeWarning(
        WorkshopItemEntry item,
        CatalogModEntry? localMod,
        out bool isMelonLoaderWarning,
        out string title,
        out string body)
    {
        string probe = $"{item.Title}\n{item.EffectiveDescription}";
        if ((localMod != null && localMod.IsMelonLoaderMod) ||
            probe.Contains("melonloader", StringComparison.OrdinalIgnoreCase))
        {
            isMelonLoaderWarning = true;
            title = "框架不兼容预警（订阅前必读）";
            body = "提示：该模组标注基于 MelonLoader，与当前 BepInEx 底座不兼容（同时安装极易闪退），订阅后不会自动生效。";
            return true;
        }

        bool hasArchivePwdHint = (localMod != null && localMod.IsManualArchive) ||
                                 probe.Contains("解压密码", StringComparison.Ordinal) ||
                                 (probe.Contains("密码", StringComparison.Ordinal) &&
                                  (probe.Contains("解压", StringComparison.Ordinal) ||
                                   probe.Contains("压缩", StringComparison.Ordinal) ||
                                   probe.Contains(".zip", StringComparison.OrdinalIgnoreCase) ||
                                   probe.Contains(".rar", StringComparison.OrdinalIgnoreCase) ||
                                   probe.Contains(".7z", StringComparison.OrdinalIgnoreCase) ||
                                   probe.Contains(".ra", StringComparison.OrdinalIgnoreCase) ||
                                   probe.Contains("分卷", StringComparison.Ordinal)));
        if (hasArchivePwdHint)
        {
            isMelonLoaderWarning = false;
            title = "需手动解压提示（订阅前必读）";
            body = "提示：该模组疑似需手动输入密码解压，订阅后请点击「打开目录」按作者说明操作。";
            return true;
        }

        isMelonLoaderWarning = false;
        title = "";
        body = "";
        return false;
    }

    [HideFromIl2Cpp]
    private void UpdateInstalledFilterLabels(InGameStateStore store)
    {
        if (_installedFilterLabels.Count == 0)
        {
            return;
        }
        int allCount = store.Catalog.Mods.Count;
        int codeCount = store.Catalog.Mods.Count(m => m.IsCodeMod);
        int ugcCount = store.Catalog.Mods.Count(m => m.IsNativeUgc);
        int dirtyCount = store.Catalog.Mods.Count(store.IsModPendingRestart);

        void TrySet(string key, string text)
        {
            if (_installedFilterLabels.TryGetValue(key, out TextMeshProUGUI? lbl) &&
                lbl != null && !lbl.WasCollected &&
                !string.Equals(lbl.text, text, StringComparison.Ordinal))
            {
                lbl.text = text;
            }
        }

        TrySet("全部", $"全部 ({allCount})");
        TrySet("功能扩展", $"功能扩展 ({codeCount})");
        TrySet("角色外观", $"角色外观 ({ugcCount})");
        TrySet("待重启", $"待重启 ({dirtyCount})");
    }

    [HideFromIl2Cpp]
    private static string ComputeCatalogFingerprint(InGameStateStore store)
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append(store.EffectiveActiveProfile).Append('|')
          .Append(store.PendingRestartCount).Append('|')
          .Append(store.Catalog.Mods.Count).Append('|')
          .Append(store.Catalog.Overlaps.Count).Append('|')
          .Append(store.Catalog.Conflicts.Count).Append(';');
        foreach (CatalogModEntry m in store.Catalog.Mods)
        {
            sb.Append(m.Id).Append(':')
              .Append(m.Enabled ? '1' : '0')
              .Append(m.Deployed ? '1' : '0')
              .Append(store.IsModPendingRestart(m) ? '1' : '0')
              .Append(m.ModType).Append(',');
        }
        sb.Append(';');
        foreach (UgcOverlapEntry o in store.Catalog.Overlaps)
        {
            sb.Append(o.TargetKey).Append('=').Append(store.GetEffectiveOverlapWinner(o)).Append(',');
        }
        sb.Append(';');
        foreach (StandaloneConflictRecord c in store.GetActionableConflicts())
        {
            sb.Append(c.Id).Append(':').Append(c.Severity).Append(':')
              .Append(store.IsLiveConflictResolved(c) ? '1' : '0').Append(',');
        }
        return sb.ToString();
    }

    [HideFromIl2Cpp]
    private static float EstimateVisualUnits(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        float units = 0f;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r' || ch == '\n')
            {
                continue;
            }
            units += ch > 0x7F ? 1.0f : 0.56f;
        }
        return units;
    }

    [HideFromIl2Cpp]
    private static int EstimateWrappedTextLines(string? text, float unitsPerLine)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 1;
        }

        float safeUnitsPerLine = Mathf.Max(8f, unitsPerLine);
        int totalLines = 0;
        float lineUnits = 0f;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                continue;
            }
            if (ch == '\n')
            {
                totalLines += Math.Max(1, (int)Math.Ceiling(lineUnits / safeUnitsPerLine));
                lineUnits = 0f;
                continue;
            }
            lineUnits += ch > 0x7F ? 1.0f : 0.56f;
        }

        if (lineUnits > 0f || totalLines == 0)
        {
            totalLines += Math.Max(1, (int)Math.Ceiling(lineUnits / safeUnitsPerLine));
        }

        return Math.Max(1, totalLines);
    }
}
