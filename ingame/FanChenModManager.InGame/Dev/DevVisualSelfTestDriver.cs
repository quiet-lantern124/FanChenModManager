using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FanChenModManager.InGame.Hooks;
using FanChenModManager.InGame.Services;
using FanChenModManager.InGame.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace FanChenModManager.InGame.Dev;

/// <summary>
/// Developer-only automated in-game visual and functional self-test driver.
/// Dormant with zero overhead unless environment variable FANCHEN_UI_SELFTEST=1 is explicitly set.
/// Strictly read-only / non-destructive: never mutates player mods, never invokes paid AI endpoints,
/// never writes API keys or local secrets.
/// </summary>
internal sealed class DevVisualSelfTestDriver
{
    private enum Step
    {
        WaitForTitleReady = 0,
        CaptureTitle = 1,
        OpenModalTab0Top = 2,
        CaptureTab0Top = 3,
        ScrollTab0ToBottom = 4,
        ClickLastModAtBottom = 5,
        VerifyScrollAndWaitWorkshopDesc = 6,
        CaptureTab0BottomClick = 7,
        OpenTab1Workshop = 8,
        WaitAndCaptureTab1Workshop = 9,
        OpenTab2Appearance = 10,
        CaptureTab2Appearance = 11,
        SwitchBackToWorkshopForKeepAlive = 12,
        VerifyTabKeepAliveReturnToWorkshop = 13,
        VerifyAppearanceThumbnailsAfterRoundTrip = 14,
        OpenTab3Config = 15,
        CaptureTab3Config = 16,
        OpenTab4Diagnostics = 17,
        CaptureTab4Diagnostics = 18,
        OpenTab5AiChat = 19,
        CaptureTab5AiChat = 20,
        OpenTab6SaveAndShare = 21,
        CaptureTab6SaveAndShare = 22,
        SwitchBackToTab0ForIdle = 23,
        BeginOpenIdleSample = 24,
        EndOpenIdleSampleAndClose = 25,
        BeginClosedSample = 26,
        EndClosedSampleAndWarmReopen = 27,
        FlushAndWriteReport = 28,
        Completed = 29,
    }

    private readonly string _outputDir;
    private readonly float _startedAt;
    private Step _step = Step.WaitForTitleReady;
    private int _waitFrames;
    private float _stepEnterTime;
    private float _workshopWaitStart;
    private float _workshopReadyAt = -1f;

    // Collected assertions for selftest_report.json
    private bool _titleL1ButtonInjected;
    private bool _titlePendingRestart;
    private int _titlePendingRestartCount;
    private int _installedModCount;
    private float _scrollSensitivityActual = -1f;
    private float _scrollBeforeClick = -1f;
    private float _scrollAfterClick = -1f;
    private bool _scrollPreservationPassed;
    private int _modListScrollIdBefore;
    private bool _partialCardClickPreservedList;
    private int _workshopScrollIdBeforeLeave;
    private bool _tabKeepAliveCacheHit;
    private int _auditedThumbnailCount;
    private int _brokenThumbnailCount;
    private int _smoothWheelScrollerCount;
    private int _motionRegisteredWidgets;
    private uint _nativeSfxClickId;
    private uint _nativeSfxOpenId;
    private uint _nativeSfxCloseId;
    private string _bottomSelectedModId = "";
    private string _bottomSelectedModName = "";
    private int _bottomSelectedDescLength;
    private int _workshopItemCount;
    private bool _modRegistryReady;
    private bool _settingsManagerReady;
    private int _modRegistryPackageCount;
    private int _activeNativeAvatarCount;
    private int _overlapCharacterCount;
    private int _actionableConflictCount;
    private int _harmonyPatchedMethods;
    private int _harmonyCollisionCount;
    private bool _shareCodePrefixValid;
    private int _shareCodeLength;
    private ModManagerModalHost.OpenModalBreakdownMetrics _firstOpenBreakdown;
    private ModManagerModalHost.FirstOpenRefreshBreakdownMetrics _firstOpenRefreshBreakdown;
    private double _secondOpenModalMs;
    private ModManagerModalHost.UpdateBreakdownMetrics _openIdleBreakdown;
    private ModManagerModalHost.UpdateBreakdownMetrics _closedBreakdown;
    private int _subCanvasCount;
    private int _cachedThumbMaxDim;
    private bool _hasSelfUninstallButton;
    private int _legacyInputExceptionCount;

    private readonly List<string> _capturedScreenshots = new();
    private readonly List<JsonObject> _pageTextAudits = new();
    private readonly List<string> _warnings = new();

    private static MethodInfo? _captureScreenshot1Arg;
    private static MethodInfo? _captureScreenshot2Arg;
    private static bool _captureMethodProbed;

    public static bool IsEnabledByEnv =>
        string.Equals(Environment.GetEnvironmentVariable("FANCHEN_UI_SELFTEST")?.Trim(), "1", StringComparison.Ordinal);

    public DevVisualSelfTestDriver()
    {
        string? envOut = Environment.GetEnvironmentVariable("FANCHEN_SELFTEST_OUT")?.Trim();
        _outputDir = !string.IsNullOrWhiteSpace(envOut)
            ? envOut!
            : Path.Combine(Path.GetTempPath(), "fanchen_ui_selftest");
        Directory.CreateDirectory(_outputDir);
        _startedAt = Time.unscaledTime;
        _stepEnterTime = _startedAt;
        Plugin.LogSource?.LogInfo($"[DevSelfTest] Activated. Output directory: {_outputDir}");
    }

    public void Tick(ModManagerModalHost host)
    {
        if (_step == Step.Completed)
        {
            return;
        }

        if (_waitFrames > 0)
        {
            _waitFrames--;
            return;
        }

        try
        {
            switch (_step)
            {
                case Step.WaitForTitleReady:
                {
                    bool titleReady = TitleAndEscapeEntryHooks.IsL1ButtonAlive();
                    bool timedOut = (Time.unscaledTime - _startedAt) >= 20f;
                    if (!titleReady && !timedOut)
                    {
                        return;
                    }
                    _titleL1ButtonInjected = titleReady;
                    if (!titleReady)
                    {
                        _warnings.Add("Title L1 button not detected within 20s timeout; continuing via direct OpenModal.");
                    }
                    Advance(Step.CaptureTitle, waitFrames: 10);
                    break;
                }

                case Step.CaptureTitle:
                {
                    // Wait 2.5s for title screen fade-in animation to complete before snapping screenshot
                    if ((Time.unscaledTime - _stepEnterTime) < 2.5f)
                    {
                        return;
                    }
                    InGameStateStore store = InGameStateStore.Instance;
                    _titlePendingRestart = store.HasPendingRestartChanges;
                    _titlePendingRestartCount = store.PendingRestartCount;
                    _installedModCount = store.Catalog.Mods.Count;
                    CapturePng("01_title_screen.png");
                    Advance(Step.OpenModalTab0Top, waitFrames: 12);
                    break;
                }

                case Step.OpenModalTab0Top:
                {
                    host.OpenModal(openedFromGameplay: false);
                    _firstOpenBreakdown = host.DevLastOpenBreakdown;
                    _firstOpenRefreshBreakdown = host.DevFirstOpenRefreshBreakdown;
                    host.DevSwitchSection(0);
                    Advance(Step.CaptureTab0Top, waitFrames: 30);
                    break;
                }

                case Step.CaptureTab0Top:
                {
                    // Ensure open spring/fade finishes (alpha == 1.0) before snapping screenshot
                    if ((Time.unscaledTime - _stepEnterTime) < 0.35f)
                    {
                        return;
                    }
                    _subCanvasCount = Math.Max(_subCanvasCount, host.DevCountSubCanvases());
                    if (host.DevTryReadScrollState("ModListScroll", out _, out float sens))
                    {
                        _scrollSensitivityActual = sens;
                    }
                    _smoothWheelScrollerCount = Math.Max(_smoothWheelScrollerCount, UiMotionKit.ActiveScrollerCount);
                    _motionRegisteredWidgets = Math.Max(_motionRegisteredWidgets, UiMotionKit.RegisteredWidgetCount);
                    var sfxIds = NativeGameBridgeService.GetHarvestedNativeUiSfxIds();
                    _nativeSfxClickId = sfxIds.ClickId;
                    _nativeSfxOpenId = sfxIds.OpenId;
                    _nativeSfxCloseId = sfxIds.CloseId;
                    AuditVisibleTmpTexts(host, "02_tab_installed_top");
                    CapturePng("02_tab_installed_top.png");
                    Advance(Step.ScrollTab0ToBottom, waitFrames: 10);
                    break;
                }

                case Step.ScrollTab0ToBottom:
                {
                    host.DevSetScrollPosition("ModListScroll", 0.0f);
                    Advance(Step.ClickLastModAtBottom, waitFrames: 6);
                    break;
                }

                case Step.ClickLastModAtBottom:
                {
                    _modListScrollIdBefore = host.DevGetScrollInstanceId("ModListScroll");
                    host.DevSelectLastInstalledMod(out _scrollBeforeClick, out string? selId, out string? selName);
                    _bottomSelectedModId = selId ?? "";
                    _bottomSelectedModName = selName ?? "";
                    Advance(Step.VerifyScrollAndWaitWorkshopDesc, waitFrames: 12);
                    break;
                }

                case Step.VerifyScrollAndWaitWorkshopDesc:
                {
                    int modListScrollIdAfter = host.DevGetScrollInstanceId("ModListScroll");
                    _partialCardClickPreservedList = _modListScrollIdBefore != 0 && _modListScrollIdBefore == modListScrollIdAfter;

                    if (host.DevTryReadScrollState("ModListScroll", out float posAfter, out float sens2))
                    {
                        _scrollAfterClick = posAfter;
                        if (_scrollSensitivityActual < 0f)
                        {
                            _scrollSensitivityActual = sens2;
                        }
                        // If there are enough items to scroll, normalized position must stay near bottom (< 0.25f)
                        _scrollPreservationPassed = posAfter < 0.25f || _installedModCount <= 6;
                    }
                    else
                    {
                        _scrollPreservationPassed = false;
                        _warnings.Add("ModListScroll not found after clicking bottom item.");
                    }
                    _stepEnterTime = Time.unscaledTime;
                    Advance(Step.CaptureTab0BottomClick, waitFrames: 2);
                    break;
                }

                case Step.CaptureTab0BottomClick:
                {
                    // Wait 1.5s to allow async Workshop description fallback fetch to finish
                    if ((Time.unscaledTime - _stepEnterTime) < 1.55f)
                    {
                        return;
                    }
                    _bottomSelectedDescLength = host.DevGetInstalledDescBodyLength();
                    AuditVisibleTmpTexts(host, "03_tab_installed_bottom_click");
                    CapturePng("03_tab_installed_bottom_click.png");
                    Advance(Step.OpenTab1Workshop, waitFrames: 10);
                    break;
                }

                case Step.OpenTab1Workshop:
                {
                    host.DevSwitchSection(1);
                    _workshopWaitStart = Time.unscaledTime;
                    _workshopReadyAt = -1f;
                    Advance(Step.WaitAndCaptureTab1Workshop, waitFrames: 15);
                    break;
                }

                case Step.WaitAndCaptureTab1Workshop:
                {
                    float elapsed = Time.unscaledTime - _workshopWaitStart;
                    bool ready = host.DevIsWorkshopReady();
                    if (ready && _workshopReadyAt < 0f)
                    {
                        _workshopReadyAt = Time.unscaledTime;
                    }

                    bool settledAfterReady = _workshopReadyAt >= 0f && (Time.unscaledTime - _workshopReadyAt) >= 1.5f;
                    if (!settledAfterReady && elapsed < 5.0f)
                    {
                        return;
                    }

                    _workshopItemCount = host.DevGetWorkshopItemCount();
                    _workshopScrollIdBeforeLeave = host.DevGetScrollInstanceId("WsCardsScroll");
                    AuditVisibleTmpTexts(host, "04_tab_workshop");
                    CapturePng("04_tab_workshop.png");
                    Advance(Step.OpenTab2Appearance, waitFrames: 12);
                    break;
                }

                case Step.OpenTab2Appearance:
                {
                    host.DevSwitchSection(2);
                    Advance(Step.CaptureTab2Appearance, waitFrames: 24);
                    break;
                }

                case Step.CaptureTab2Appearance:
                {
                    if ((Time.unscaledTime - _stepEnterTime) < 0.25f) return;
                    _modRegistryReady = NativeGameBridgeService.IsNativeModRegistryAvailable();
                    _settingsManagerReady = NativeGameBridgeService.IsSettingsManagerAvailable();
                    _modRegistryPackageCount = NativeGameBridgeService.GetNativePackageCount();
                    _activeNativeAvatarCount = NativeGameBridgeService.GetActiveAvatarsByNpcId().Count;
                    _overlapCharacterCount = InGameStateStore.Instance.Catalog.Overlaps.Count;
                    AuditVisibleTmpTexts(host, "05_tab_appearance");
                    CapturePng("05_tab_appearance.png");
                    Advance(Step.SwitchBackToWorkshopForKeepAlive, waitFrames: 6);
                    break;
                }

                case Step.SwitchBackToWorkshopForKeepAlive:
                {
                    host.DevSwitchSection(1);
                    Advance(Step.VerifyTabKeepAliveReturnToWorkshop, waitFrames: 6);
                    break;
                }

                case Step.VerifyTabKeepAliveReturnToWorkshop:
                {
                    int wsScrollIdAfterReturn = host.DevGetScrollInstanceId("WsCardsScroll");
                    _tabKeepAliveCacheHit = _workshopScrollIdBeforeLeave != 0 && _workshopScrollIdBeforeLeave == wsScrollIdAfterReturn;
                    // Complete Workshop -> Appearance -> Workshop -> Appearance round-trip to verify zero LRU white-box evictions
                    host.DevSwitchSection(2);
                    Advance(Step.VerifyAppearanceThumbnailsAfterRoundTrip, waitFrames: 12);
                    break;
                }

                case Step.VerifyAppearanceThumbnailsAfterRoundTrip:
                {
                    if ((Time.unscaledTime - _stepEnterTime) < 0.35f) return;
                    AuditActiveThumbnailsForWhiteBoxes(host);
                    Advance(Step.OpenTab3Config, waitFrames: 4);
                    break;
                }

                case Step.OpenTab3Config:
                {
                    host.DevSwitchSection(3);
                    Advance(Step.CaptureTab3Config, waitFrames: 24);
                    break;
                }

                case Step.CaptureTab3Config:
                {
                    if ((Time.unscaledTime - _stepEnterTime) < 0.25f) return;
                    AuditVisibleTmpTexts(host, "06_tab_config");
                    CapturePng("06_tab_config.png");
                    Advance(Step.OpenTab4Diagnostics, waitFrames: 12);
                    break;
                }

                case Step.OpenTab4Diagnostics:
                {
                    host.DevSwitchSection(4);
                    Advance(Step.CaptureTab4Diagnostics, waitFrames: 24);
                    break;
                }

                case Step.CaptureTab4Diagnostics:
                {
                    if ((Time.unscaledTime - _stepEnterTime) < 0.25f) return;
                    _actionableConflictCount = InGameStateStore.Instance.GetActionableConflicts().Count;
                    HarmonyRuntimeAuditSummary hAudit = NativeGameBridgeService.ScanRuntimeHarmonyCollisions();
                    _harmonyPatchedMethods = hAudit.TotalPatchedMethods;
                    _harmonyCollisionCount = hAudit.Collisions.Count;
                    AuditVisibleTmpTexts(host, "07_tab_diagnostics");
                    CapturePng("07_tab_diagnostics.png");
                    Advance(Step.OpenTab5AiChat, waitFrames: 12);
                    break;
                }

                case Step.OpenTab5AiChat:
                {
                    host.DevSwitchSection(5);
                    Advance(Step.CaptureTab5AiChat, waitFrames: 24);
                    break;
                }

                case Step.CaptureTab5AiChat:
                {
                    if ((Time.unscaledTime - _stepEnterTime) < 0.25f) return;
                    AuditVisibleTmpTexts(host, "08_tab_ai_chat");
                    CapturePng("08_tab_ai_chat.png");
                    Advance(Step.OpenTab6SaveAndShare, waitFrames: 12);
                    break;
                }

                case Step.OpenTab6SaveAndShare:
                {
                    host.DevSwitchSection(6);
                    string exportedCode = host.DevExportShareCodeAndRefresh();
                    _shareCodePrefixValid = exportedCode.StartsWith("FCMM2:", StringComparison.Ordinal);
                    _shareCodeLength = exportedCode.Length;
                    Advance(Step.CaptureTab6SaveAndShare, waitFrames: 24);
                    break;
                }

                case Step.CaptureTab6SaveAndShare:
                {
                    if ((Time.unscaledTime - _stepEnterTime) < 0.25f) return;
                    _hasSelfUninstallButton = host.DevHasSelfUninstallButton();
                    _subCanvasCount = Math.Max(_subCanvasCount, host.DevCountSubCanvases());
                    _cachedThumbMaxDim = WorkshopThumbnailCache.Instance.MaxDecodedTextureDimension;
                    _legacyInputExceptionCount = ModManagerModalHost.DevLegacyInputExceptionCount;
                    AuditVisibleTmpTexts(host, "09_tab_save_and_share");
                    CapturePng("09_tab_save_and_share.png");
                    // Wait 6 frames so Unity end-of-frame ScreenCapture finishes capturing Tab 6 before switching away
                    Advance(Step.SwitchBackToTab0ForIdle, waitFrames: 6);
                    break;
                }

                case Step.SwitchBackToTab0ForIdle:
                {
                    // Switch back to Tab 0 (warm cache) and wait 60 frames for animations & thumbs to settle before 30-frame idle profiling
                    host.DevSwitchSection(0);
                    Advance(Step.BeginOpenIdleSample, waitFrames: 60);
                    break;
                }

                case Step.BeginOpenIdleSample:
                {
                    host.DevBeginUpdateBreakdownSampling();
                    Advance(Step.EndOpenIdleSampleAndClose, waitFrames: 30);
                    break;
                }

                case Step.EndOpenIdleSampleAndClose:
                {
                    _openIdleBreakdown = host.DevEndUpdateBreakdownSampling();
                    host.CloseModal();
                    // Wait 30 frames for close fade-out to settle before sampling closed-modal Update() cost
                    Advance(Step.BeginClosedSample, waitFrames: 30);
                    break;
                }

                case Step.BeginClosedSample:
                {
                    host.DevBeginUpdateBreakdownSampling();
                    Advance(Step.EndClosedSampleAndWarmReopen, waitFrames: 30);
                    break;
                }

                case Step.EndClosedSampleAndWarmReopen:
                {
                    _closedBreakdown = host.DevEndUpdateBreakdownSampling();
                    host.OpenModal(openedFromGameplay: false);
                    _secondOpenModalMs = host.DevLastOpenBreakdown.TotalMs;
                    _legacyInputExceptionCount = ModManagerModalHost.DevLegacyInputExceptionCount;
                    Advance(Step.FlushAndWriteReport, waitFrames: 10);
                    break;
                }

                case Step.FlushAndWriteReport:
                {
                    WriteSelfTestReport();
                    _step = Step.Completed;
                    Plugin.LogSource?.LogInfo("[DevSelfTest] Report written; requesting graceful Application.Quit().");
                    Application.Quit();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _warnings.Add($"Step {_step} exception: {ex.Message}");
            Plugin.LogSource?.LogWarning($"[DevSelfTest] Step {_step} error: {ex}");
            WriteSelfTestReport();
            _step = Step.Completed;
            Application.Quit();
        }
    }

    private void Advance(Step next, int waitFrames)
    {
        _step = next;
        _waitFrames = Math.Max(1, waitFrames);
        _stepEnterTime = Time.unscaledTime;
    }

    private void AuditActiveThumbnailsForWhiteBoxes(ModManagerModalHost host)
    {
        _auditedThumbnailCount = 0;
        _brokenThumbnailCount = 0;

        RectTransform? scope = host.DevGetActiveSectionScope();
        if (scope == null || scope.WasCollected)
        {
            return;
        }

        var images = scope.GetComponentsInChildren<Image>(includeInactive: false);
        if (images == null)
        {
            return;
        }

        foreach (Image? img in images)
        {
            if (img == null || img.WasCollected || !img.gameObject.activeInHierarchy)
            {
                continue;
            }

            string goName = img.gameObject.name ?? "";
            bool isThumbName =
                string.Equals(goName, "AsyncArt", StringComparison.Ordinal) ||
                string.Equals(goName, "Art", StringComparison.Ordinal) ||
                string.Equals(goName, "ThumbImg", StringComparison.Ordinal);

            bool insideThumbBox = false;
            Transform? parent = img.transform.parent;
            if (parent != null)
            {
                string pName = parent.name ?? "";
                string gpName = parent.parent != null ? (parent.parent.name ?? "") : "";
                insideThumbBox = pName.Contains("ThumbBox", StringComparison.Ordinal) ||
                                 gpName.Contains("ThumbBox", StringComparison.Ordinal);
            }

            if (!isThumbName && !(insideThumbBox && img.color == Color.white))
            {
                continue;
            }

            _auditedThumbnailCount++;
            bool isWhiteOpaque = img.color.r > 0.95f && img.color.g > 0.95f && img.color.b > 0.95f && img.color.a > 0.95f;
            if (isWhiteOpaque)
            {
                Sprite? spr = img.sprite;
                if (spr == null || spr.WasCollected || spr.texture == null || spr.texture.WasCollected)
                {
                    _brokenThumbnailCount++;
                    if (_warnings.Count < 16)
                    {
                        _warnings.Add($"Broken white-box thumbnail on '{goName}'");
                    }
                }
            }
            else if (img.sprite != null && (img.sprite.WasCollected || img.sprite.texture == null || img.sprite.texture.WasCollected))
            {
                _brokenThumbnailCount++;
                if (_warnings.Count < 16)
                {
                    _warnings.Add($"Destroyed sprite reference on '{goName}'");
                }
            }
        }
    }

    private void AuditVisibleTmpTexts(ModManagerModalHost host, string pageKey)
    {
        int totalVisible = 0;
        int missingFontCount = 0;
        int forbiddenGlyphHits = 0;
        var sampleIssues = new JsonArray();

        GameObject? modalRoot = host.DevGetModalRootGo();
        if (modalRoot != null && !modalRoot.WasCollected)
        {
            var texts = modalRoot.GetComponentsInChildren<TMP_Text>(includeInactive: false);
            if (texts != null)
            {
                foreach (TMP_Text? tmp in texts)
                {
                    if (tmp == null || tmp.WasCollected || !tmp.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    totalVisible++;
                    if (tmp.font == null)
                    {
                        missingFontCount++;
                        if (sampleIssues.Count < 8)
                        {
                            sampleIssues.Add($"missing_font:{tmp.gameObject.name}");
                        }
                    }

                    string content = tmp.text ?? "";
                    foreach (char ch in content)
                    {
                        int cp = ch;
                        bool isForbidden =
                            cp == 0x25A1 ||
                            cp == 0xFFFD ||
                            (cp >= 0x2190 && cp <= 0x21FF) ||
                            (cp >= 0x2200 && cp <= 0x22FF) ||
                            (cp >= 0x25A0 && cp <= 0x27BF) ||
                            (cp >= 0x2B00 && cp <= 0x2BFF);
                        if (isForbidden)
                        {
                            forbiddenGlyphHits++;
                            if (sampleIssues.Count < 8)
                            {
                                sampleIssues.Add($"forbidden_glyph:U+{cp:X4}@{tmp.gameObject.name}");
                            }
                            break;
                        }
                    }
                }
            }
        }

        _pageTextAudits.Add(new JsonObject
        {
            ["page"] = pageKey,
            ["visible_tmp_count"] = totalVisible,
            ["missing_font_count"] = missingFontCount,
            ["forbidden_glyph_hits"] = forbiddenGlyphHits,
            ["sample_issues"] = sampleIssues,
        });
    }

    private void CapturePng(string fileName)
    {
        string fullPath = Path.Combine(_outputDir, fileName);
        if (TryInvokeUnityScreenCapture(fullPath))
        {
            _capturedScreenshots.Add(fileName);
            return;
        }
        _warnings.Add($"ScreenCapture unavailable for {fileName}");
    }

    private static bool TryInvokeUnityScreenCapture(string fullPath)
    {
        if (!_captureMethodProbed)
        {
            _captureMethodProbed = true;
            Type? scType = SafeReflection.FindType(
                "UnityEngine.ScreenCapture",
                "UnityEngine.ScreenCaptureModule",
                "UnityEngine.CoreModule");
            if (scType != null)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                _captureScreenshot1Arg = scType.GetMethod("CaptureScreenshot", flags, null, new[] { typeof(string) }, null);
                _captureScreenshot2Arg = scType.GetMethod("CaptureScreenshot", flags, null, new[] { typeof(string), typeof(int) }, null);
            }
        }

        try
        {
            if (_captureScreenshot1Arg != null)
            {
                _captureScreenshot1Arg.Invoke(null, new object[] { fullPath });
                return true;
            }
            if (_captureScreenshot2Arg != null)
            {
                _captureScreenshot2Arg.Invoke(null, new object[] { fullPath, 1 });
                return true;
            }
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[DevSelfTest] ScreenCapture invoke failed: {ex.Message}");
        }
        return false;
    }

    private void WriteSelfTestReport()
    {
        try
        {
            int totalMissingFonts = 0;
            int totalForbiddenGlyphs = 0;
            var auditsArr = new JsonArray();
            foreach (JsonObject item in _pageTextAudits)
            {
                totalMissingFonts += item["missing_font_count"]?.GetValue<int>() ?? 0;
                totalForbiddenGlyphs += item["forbidden_glyph_hits"]?.GetValue<int>() ?? 0;
                auditsArr.Add(JsonNode.Parse(item.ToJsonString()));
            }

            var shotsArr = new JsonArray();
            foreach (string s in _capturedScreenshots)
            {
                shotsArr.Add(s);
            }

            var warnArr = new JsonArray();
            foreach (string w in _warnings)
            {
                warnArr.Add(w);
            }

            bool scrollSensOk = _scrollSensitivityActual == 0f && _smoothWheelScrollerCount > 0;
            bool allPassed =
                totalMissingFonts == 0 &&
                totalForbiddenGlyphs == 0 &&
                scrollSensOk &&
                _scrollPreservationPassed &&
                _partialCardClickPreservedList &&
                _tabKeepAliveCacheHit &&
                _brokenThumbnailCount == 0 &&
                _shareCodePrefixValid &&
                _capturedScreenshots.Count >= 9;

            var report = new JsonObject
            {
                ["plugin_version"] = Plugin.PluginVersion,
                ["elapsed_seconds"] = Math.Round(Time.unscaledTime - _startedAt, 2),
                ["all_checks_passed"] = allPassed,
                ["title_l1_button_injected"] = _titleL1ButtonInjected,
                ["title_pending_restart"] = _titlePendingRestart,
                ["title_pending_restart_count"] = _titlePendingRestartCount,
                ["installed_mod_count"] = _installedModCount,
                ["scroll_sensitivity_actual"] = _scrollSensitivityActual,
                ["scroll_sensitivity_ok"] = scrollSensOk,
                ["smooth_wheel_scroller_count"] = _smoothWheelScrollerCount,
                ["motion_registered_widgets"] = _motionRegisteredWidgets,
                ["native_sfx_click_id"] = _nativeSfxClickId,
                ["native_sfx_open_id"] = _nativeSfxOpenId,
                ["native_sfx_close_id"] = _nativeSfxCloseId,
                ["partial_card_click_preserved_list"] = _partialCardClickPreservedList,
                ["tab_keepalive_cache_hit"] = _tabKeepAliveCacheHit,
                ["audited_thumbnail_count"] = _auditedThumbnailCount,
                ["broken_thumbnail_count"] = _brokenThumbnailCount,
                ["scroll_before_bottom_click"] = Math.Round(_scrollBeforeClick, 4),
                ["scroll_after_bottom_click"] = Math.Round(_scrollAfterClick, 4),
                ["scroll_preservation_passed"] = _scrollPreservationPassed,
                ["bottom_selected_mod_id"] = _bottomSelectedModId,
                ["bottom_selected_mod_name"] = _bottomSelectedModName,
                ["bottom_selected_desc_length"] = _bottomSelectedDescLength,
                ["workshop_item_count"] = _workshopItemCount,
                ["mod_registry_ready"] = _modRegistryReady,
                ["settings_manager_ready"] = _settingsManagerReady,
                ["mod_registry_package_count"] = _modRegistryPackageCount,
                ["active_native_avatar_count"] = _activeNativeAvatarCount,
                ["overlap_character_count"] = _overlapCharacterCount,
                ["actionable_conflict_count"] = _actionableConflictCount,
                ["harmony_patched_methods"] = _harmonyPatchedMethods,
                ["harmony_collision_count"] = _harmonyCollisionCount,
                ["share_code_prefix_valid"] = _shareCodePrefixValid,
                ["share_code_length"] = _shareCodeLength,
                ["open_modal_ms"] = Math.Round(_firstOpenBreakdown.TotalMs, 2),
                ["open_ensure_canvas_ms"] = Math.Round(_firstOpenBreakdown.EnsureCanvasMs, 2),
                ["open_warmup_ms"] = Math.Round(_firstOpenBreakdown.WarmupMs, 2),
                ["open_banner_ms"] = Math.Round(_firstOpenBreakdown.BannerMs, 2),
                ["open_refresh_view_ms"] = Math.Round(_firstOpenBreakdown.RefreshViewMs, 2),
                ["first_open_refresh_chrome_ms"] = Math.Round(_firstOpenRefreshBreakdown.ChromeMs, 2),
                ["first_open_refresh_dl_ms"] = Math.Round(_firstOpenRefreshBreakdown.DownloadIndMs, 2),
                ["first_open_refresh_contracts_ms"] = Math.Round(_firstOpenRefreshBreakdown.ContractsMs, 2),
                ["first_open_refresh_upd_ids_ms"] = Math.Round(_firstOpenRefreshBreakdown.UpdatableIdsMs, 2),
                ["first_open_refresh_cards_ms"] = Math.Round(_firstOpenRefreshBreakdown.CardsMs, 2),
                ["first_open_refresh_inspector_ms"] = Math.Round(_firstOpenRefreshBreakdown.InspectorMs, 2),
                ["first_open_refresh_layout_ms"] = Math.Round(_firstOpenRefreshBreakdown.LayoutMs, 2),
                ["open_reload_async_ms"] = Math.Round(_firstOpenBreakdown.ReloadAsyncMs, 2),
                ["second_open_modal_ms"] = Math.Round(_secondOpenModalMs, 2),
                ["sub_canvas_count"] = _subCanvasCount,
                ["cached_thumb_max_dim"] = _cachedThumbMaxDim,
                ["has_self_uninstall_button"] = _hasSelfUninstallButton,
                ["legacy_input_exception_count"] = _legacyInputExceptionCount,
                ["avg_open_idle_update_us"] = Math.Round(_openIdleBreakdown.AvgTotalUs, 1),
                ["upd_max_single_frame_us"] = Math.Round(_openIdleBreakdown.MaxSingleFrameUs, 1),
                ["upd_steam_tick_us"] = Math.Round(_openIdleBreakdown.AvgSteamTickUs, 1),
                ["upd_thumb_tick_us"] = Math.Round(_openIdleBreakdown.AvgThumbTickUs, 1),
                ["upd_ui_queue_us"] = Math.Round(_openIdleBreakdown.AvgUiQueueUs, 1),
                ["upd_input_us"] = Math.Round(_openIdleBreakdown.AvgInputUs, 1),
                ["upd_timers_us"] = Math.Round(_openIdleBreakdown.AvgTimersUs, 1),
                ["upd_motion_us"] = Math.Round(_openIdleBreakdown.AvgMotionUs, 1),
                ["upd_sync_canvas_us"] = Math.Round(_openIdleBreakdown.AvgSyncCanvasUs, 1),
                ["avg_closed_update_us"] = Math.Round(_closedBreakdown.AvgTotalUs, 1),
                ["closed_max_single_frame_us"] = Math.Round(_closedBreakdown.MaxSingleFrameUs, 1),
                ["total_missing_fonts"] = totalMissingFonts,
                ["total_forbidden_glyphs"] = totalForbiddenGlyphs,
                ["screenshots"] = shotsArr,
                ["page_text_audits"] = auditsArr,
                ["warnings"] = warnArr,
            };

            string reportPath = Path.Combine(_outputDir, "selftest_report.json");
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            File.WriteAllText(reportPath, report.ToJsonString(opts), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"[DevSelfTest] Failed to write report: {ex.Message}");
        }
    }
}
