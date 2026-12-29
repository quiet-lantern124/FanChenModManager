using System.Collections;
using System.Reflection;
using FanChenModManager.InGame.Services;
using FanChenModManager.InGame.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace FanChenModManager.InGame.Hooks;

/// <summary>
/// L1 soft-reflection Harmony hooks for Game.MainMenuPanel (PanelId=1000) and Game.EscapeMenuPanel (PanelId=1001).
/// Never uses parameterless PatchAll; degrades gracefully to L2 corner pill + L3 F9 if game signatures change.
/// </summary>
public static class TitleAndEscapeEntryHooks
{
    public const string MainMenuButtonObjectName = "FanChenModManager.MainMenuBtn";
    public const string EscapeEntryObjectName = "FanChenModManager.EscapeEntry";

    private static Component? _activeMainMenuPanel;
    private static Component? _activeEscapeMenuPanel;
    private static volatile bool _isMainMenuShowing;
    private static float _nextFallbackProbeTime;
    private static bool _fallbackProbeResult;
    private static Type? _cachedMainMenuType;
    private static PropertyInfo? _cachedMainMenuRootProp;
    private static FieldInfo? _cachedMainMenuRootField;
    private static PropertyInfo? _cachedViewStateProp;
    private static FieldInfo? _cachedViewStateField;
    private static GameObject? _injectedMainMenuBtnGo;
    private static object? _injectedMainEntryButton;
    private static GameObject? _injectedEscapeEntryGo;
    private static Image? _escapeHoverSelectImage;
    private static Il2CppSystem.Action? _escapeClickDelegate;
    private static Il2CppSystem.Action<bool>? _escapeHoverDelegate;

    public static event Action? OnMainMenuVisibilityChanged;

    private static readonly List<(CanvasGroup Group, bool WasAdded, bool PrevInteractable, bool PrevBlocksRaycasts)> FrozenGroups = new();

    public static bool MainMenuHooksInstalled { get; private set; }
    public static bool EscapeMenuHooksInstalled { get; private set; }

    public static void Install(Harmony harmony)
    {
        TryInstallMainMenuHooks(harmony);
        TryInstallEscapeMenuHooks(harmony);
    }

    private static void TryInstallMainMenuHooks(Harmony harmony)
    {
        try
        {
            Type? mainMenuType = SafeReflection.FindType("Game.MainMenuPanel", "Game", "A1GUI");
            if (mainMenuType == null)
            {
                Plugin.LogSource?.LogWarning("Game.MainMenuPanel not found; L2 corner pill & L3 F9 fallback active.");
                return;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            int patched = 0;

            MethodInfo? buildMethod = mainMenuType.GetMethod("BuildMainMenuButtons", flags, null, Type.EmptyTypes, null);
            if (buildMethod != null)
            {
                harmony.Patch(
                    buildMethod,
                    postfix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnMainMenuBuildOrShowPostfix)));
                patched++;
            }

            MethodInfo? onShowMethod = mainMenuType.GetMethod("OnShow", flags, null, Type.EmptyTypes, null);
            if (onShowMethod != null)
            {
                harmony.Patch(
                    onShowMethod,
                    postfix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnMainMenuBuildOrShowPostfix)));
                patched++;
            }

            MethodInfo? onHideMethod = mainMenuType.GetMethod("OnHide", flags, null, Type.EmptyTypes, null);
            if (onHideMethod != null)
            {
                harmony.Patch(
                    onHideMethod,
                    postfix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnMainMenuHidePostfix)));
                patched++;
            }

            MethodInfo? navBackMethod = mainMenuType.GetMethod("NavigateBack", flags, null, Type.EmptyTypes, null);
            if (navBackMethod != null)
            {
                harmony.Patch(
                    navBackMethod,
                    prefix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnPanelNavigateBackPrefix)));
            }

            MainMenuHooksInstalled = patched > 0;
            Plugin.LogSource?.LogInfo($"Installed {patched} L1 hook(s) on Game.MainMenuPanel.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"Failed to install MainMenuPanel hooks (L2/L3 fallback active): {ex.Message}");
        }
    }

    private static void TryInstallEscapeMenuHooks(Harmony harmony)
    {
        try
        {
            Type? escapeType = SafeReflection.FindType("Game.EscapeMenuPanel", "Game", "A1GUI");
            if (escapeType == null)
            {
                return;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            int patched = 0;

            MethodInfo? buildListMethod = escapeType.GetMethod("BuildMenuButtonList", flags, null, Type.EmptyTypes, null);
            if (buildListMethod != null)
            {
                harmony.Patch(
                    buildListMethod,
                    postfix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnEscapeMenuBuildOrShowPostfix)));
                patched++;
            }

            MethodInfo? onShowMethod = escapeType.GetMethod("OnShow", flags, null, Type.EmptyTypes, null);
            if (onShowMethod != null)
            {
                harmony.Patch(
                    onShowMethod,
                    postfix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnEscapeMenuBuildOrShowPostfix)));
                patched++;
            }

            MethodInfo? onHideMethod = escapeType.GetMethod("OnHide", flags, null, Type.EmptyTypes, null);
            if (onHideMethod != null)
            {
                harmony.Patch(
                    onHideMethod,
                    postfix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnEscapeMenuHidePostfix)));
                patched++;
            }

            MethodInfo? navBackMethod = escapeType.GetMethod("NavigateBack", flags, null, Type.EmptyTypes, null);
            if (navBackMethod != null)
            {
                harmony.Patch(
                    navBackMethod,
                    prefix: new HarmonyMethod(typeof(TitleAndEscapeEntryHooks), nameof(OnPanelNavigateBackPrefix)));
            }

            EscapeMenuHooksInstalled = patched > 0;
            Plugin.LogSource?.LogInfo($"Installed {patched} hook(s) on Game.EscapeMenuPanel.");
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"Failed to install EscapeMenuPanel hooks: {ex.Message}");
        }
    }

    public static bool IsTitleMainMenuActive()
    {
        try
        {
            if (!MainMenuHooksInstalled)
            {
                // Low-frequency (2.0s) resilient fallback only if L1 MainMenuPanel hooks failed to install
                float now = Time.unscaledTime;
                if (now >= _nextFallbackProbeTime)
                {
                    _nextFallbackProbeTime = now + 2.0f;
                    GameObject? fallbackGo = GameObject.Find("MainMenuPanel") ?? GameObject.Find("MainMenuPanel(Clone)");
                    _fallbackProbeResult = fallbackGo != null && !fallbackGo.WasCollected && fallbackGo.activeInHierarchy;
                }
                return _fallbackProbeResult;
            }

            if (!_isMainMenuShowing)
            {
                return false;
            }

            Component? panel = _activeMainMenuPanel;
            if (!IsAliveComponent(panel) || !panel!.gameObject.activeInHierarchy)
            {
                // Never clear _isMainMenuShowing inside the getter: sub-panels may toggle SetActive(false)->SetActive(true)
                // without re-invoking OnShow(); OnMainMenuHidePostfix is the authoritative lifecycle signal.
                return false;
            }

            EnsureMainMenuMemberCache(panel.GetType());

            object? mainRootObj = _cachedMainMenuRootProp != null
                ? _cachedMainMenuRootProp.GetValue(panel)
                : _cachedMainMenuRootField?.GetValue(panel);
            if (mainRootObj is GameObject mainRootGo && !mainRootGo.WasCollected)
            {
                return mainRootGo.activeInHierarchy;
            }

            object? viewStateObj = _cachedViewStateProp != null
                ? _cachedViewStateProp.GetValue(panel)
                : _cachedViewStateField?.GetValue(panel);
            if (viewStateObj != null)
            {
                int stateCode = Convert.ToInt32(viewStateObj);
                return stateCode == 0;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureMainMenuMemberCache(Type panelType)
    {
        if (_cachedMainMenuType == panelType)
        {
            return;
        }

        _cachedMainMenuType = panelType;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        _cachedMainMenuRootProp = panelType.GetProperty("MainMenuRoot", flags) ?? panelType.GetProperty("_mainMenuRoot", flags);
        _cachedMainMenuRootField = _cachedMainMenuRootProp == null
            ? (panelType.GetField("_mainMenuRoot", flags) ?? panelType.GetField("MainMenuRoot", flags))
            : null;
        _cachedViewStateProp = panelType.GetProperty("CurrentViewState", flags) ?? panelType.GetProperty("_currentViewState", flags);
        _cachedViewStateField = _cachedViewStateProp == null
            ? (panelType.GetField("_currentViewState", flags) ?? panelType.GetField("CurrentViewState", flags))
            : null;
    }

    public static bool IsL1ButtonAlive()
    {
        try
        {
            return _injectedMainMenuBtnGo != null &&
                   !_injectedMainMenuBtnGo.WasCollected &&
                   _injectedMainMenuBtnGo.activeInHierarchy;
        }
        catch
        {
            return false;
        }
    }

    public static void RefreshTitleButtonBadge()
    {
        try
        {
            if (_injectedMainMenuBtnGo == null || _injectedMainMenuBtnGo.WasCollected || _injectedMainEntryButton == null)
            {
                return;
            }

            string extra = InGameStateStore.Instance.HasPendingRestartChanges ? "待重启" : "";
            SafeReflection.ResetLocalizationIds(_injectedMainMenuBtnGo);
            SafeReflection.TryInvokeMethod(_injectedMainEntryButton, "SetBtnText", "模组盒子");
            SafeReflection.TryInvokeMethod(_injectedMainEntryButton, "SetExtraText", extra);
        }
        catch
        {
            // Ignore transient UI refresh failure
        }
    }

    public static void SetUnderlyingPanelsInteractable(bool interactable)
    {
        try
        {
            if (!interactable)
            {
                RestoreFrozenCanvasGroups();
                TryFreezePanelRoot(_activeMainMenuPanel);
                TryFreezePanelRoot(_activeEscapeMenuPanel);
            }
            else
            {
                RestoreFrozenCanvasGroups();
            }
        }
        catch
        {
            // Best-effort raycast isolation
        }
    }

    private static void TryFreezePanelRoot(Component? panel)
    {
        if (!IsAliveComponent(panel))
        {
            return;
        }

        GameObject targetGo = panel!.gameObject;
        if (SafeReflection.TryGetMemberValue(panel, "_mainMenuRoot", "MainMenuRoot", "menuRoot", "_menuRoot") is GameObject subRoot &&
            !subRoot.WasCollected)
        {
            targetGo = subRoot;
        }

        CanvasGroup? cg = targetGo.GetComponent<CanvasGroup>();
        bool added = false;
        if (cg == null)
        {
            cg = targetGo.AddComponent<CanvasGroup>();
            added = true;
        }

        bool prevInteractable = cg.interactable;
        bool prevBlocks = cg.blocksRaycasts;
        cg.interactable = false;
        cg.blocksRaycasts = false;
        FrozenGroups.Add((cg, added, prevInteractable, prevBlocks));
    }

    private static void RestoreFrozenCanvasGroups()
    {
        foreach (var item in FrozenGroups)
        {
            try
            {
                if (item.Group == null || item.Group.WasCollected)
                {
                    continue;
                }
                item.Group.interactable = item.PrevInteractable;
                item.Group.blocksRaycasts = item.PrevBlocksRaycasts;
                if (item.WasAdded)
                {
                    UnityEngine.Object.Destroy(item.Group);
                }
            }
            catch
            {
                // Ignore destroyed object during scene transition
            }
        }
        FrozenGroups.Clear();
    }

    private static void OnMainMenuBuildOrShowPostfix(object __instance)
    {
        try
        {
            ModManagerModalHost.EnsureInstance();

            if (__instance is Component panelComp)
            {
                _activeMainMenuPanel = panelComp;
                _isMainMenuShowing = true;
                EnsureMainMenuMemberCache(panelComp.GetType());
                NativeGameBridgeService.HarvestNativeUiAudioFromPanel(panelComp.gameObject);
            }
            else
            {
                _isMainMenuShowing = true;
            }

            HarvestFontFromPanel(__instance);

            if (Plugin.EnableTitleButton != null && !Plugin.EnableTitleButton.Value)
            {
                if (_injectedMainMenuBtnGo != null && !_injectedMainMenuBtnGo.WasCollected)
                {
                    _injectedMainMenuBtnGo.SetActive(false);
                }
                OnMainMenuVisibilityChanged?.Invoke();
                return;
            }

            InjectOrUpdateMainMenuButton(__instance);
            OnMainMenuVisibilityChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"MainMenu button injection skipped (L2/L3 fallback active): {ex.Message}");
        }
    }

    private static void OnMainMenuHidePostfix()
    {
        try
        {
            _isMainMenuShowing = false;
            OnMainMenuVisibilityChanged?.Invoke();
            ModManagerModalHost? host = ModManagerModalHost.Current;
            if (host != null && host.IsModalOpen && !host.OpenedFromGameplay)
            {
                host.CloseModal();
            }
        }
        catch
        {
            // Ignore hide cleanup error
        }
    }

    private static void OnEscapeMenuBuildOrShowPostfix(object __instance)
    {
        try
        {
            ModManagerModalHost.EnsureInstance();

            if (__instance is Component escComp)
            {
                _activeEscapeMenuPanel = escComp;
                NativeGameBridgeService.HarvestNativeUiAudioFromPanel(escComp.gameObject);
            }

            HarvestFontFromPanel(__instance);

            if (Plugin.EnableEscapeMenuEntry != null && !Plugin.EnableEscapeMenuEntry.Value)
            {
                return;
            }

            InjectOrUpdateEscapeMenuButton(__instance);
        }
        catch (Exception ex)
        {
            Plugin.LogSource?.LogWarning($"EscapeMenu entry injection skipped: {ex.Message}");
        }
    }

    private static void OnEscapeMenuHidePostfix()
    {
        ResetEscapeHoverVisual();
        _activeEscapeMenuPanel = null;
    }

    private static bool OnPanelNavigateBackPrefix()
    {
        if (InputShieldHooks.ShouldBlockGameInput())
        {
            return false;
        }
        return true;
    }

    private static void HarvestFontFromPanel(object panelInstance)
    {
        try
        {
            if (SafeReflection.TryGetMemberValue(panelInstance, "versionText", "_versionText") is TMP_Text verTmp &&
                verTmp.font != null)
            {
                UguiFactory.RegisterHarvestedFont(verTmp.font, verTmp.fontSharedMaterial);
                return;
            }

            if (panelInstance is Component comp)
            {
                var texts = comp.gameObject.GetComponentsInChildren<TMP_Text>(true);
                if (texts != null)
                {
                    foreach (TMP_Text? t in texts)
                    {
                        if (t?.font != null)
                        {
                            UguiFactory.RegisterHarvestedFont(t.font, t.fontSharedMaterial);
                            return;
                        }
                    }
                }
            }
        }
        catch
        {
            // Font fallback handles this automatically
        }
    }

    private static void InjectOrUpdateMainMenuButton(object mainMenuPanel)
    {
        Type? entryBtnType = SafeReflection.FindType("Game.MainEntryButton", "Game", "A1GUI");
        Transform? container = SafeReflection.TryInvokeMethod(mainMenuPanel, "FindMainMenuButtonContainer") as Transform;

        Component? workshopBtn = null;
        Component? settingsBtn = null;
        Component? anyMenuBtn = null;

        ExtractMainMenuButtonsFromDict(mainMenuPanel, entryBtnType, ref workshopBtn, ref settingsBtn, ref anyMenuBtn);

        if (container == null)
        {
            container = (workshopBtn ?? settingsBtn ?? anyMenuBtn)?.transform.parent;
        }

        Component? templateComp = workshopBtn ?? settingsBtn ?? anyMenuBtn;
        if (templateComp == null)
        {
            templateComp = SafeReflection.TryGetMemberValue(mainMenuPanel, "mainMenuButtonTemplate", "_mainMenuButtonTemplate") as Component;
            if (container == null && templateComp != null)
            {
                container = templateComp.transform.parent;
            }
        }

        if (container == null || templateComp == null)
        {
            return;
        }

        entryBtnType ??= templateComp.GetType();

        Transform? existingTr = container.Find(MainMenuButtonObjectName);
        if (existingTr != null)
        {
            _injectedMainMenuBtnGo = existingTr.gameObject;
            _injectedMainMenuBtnGo.SetActive(true);
            _injectedMainEntryButton = SafeReflection.GetIl2CppComponent(_injectedMainMenuBtnGo, entryBtnType);
            RefreshTitleButtonBadge();
            return;
        }

        GameObject cloneGo = UnityEngine.Object.Instantiate(templateComp.gameObject, container);
        cloneGo.name = MainMenuButtonObjectName;
        cloneGo.SetActive(true);

        if (workshopBtn != null && workshopBtn.transform.parent == container)
        {
            cloneGo.transform.SetSiblingIndex(workshopBtn.transform.GetSiblingIndex() + 1);
        }
        else if (settingsBtn != null && settingsBtn.transform.parent == container)
        {
            cloneGo.transform.SetSiblingIndex(settingsBtn.transform.GetSiblingIndex());
        }

        // Critical: zero out m_LocalizationId = 0 BEFORE setting custom Chinese labels!
        SafeReflection.ResetLocalizationIds(cloneGo);

        object? clonedEntryBtn = SafeReflection.GetIl2CppComponent(cloneGo, entryBtnType);
        if (clonedEntryBtn != null)
        {
            object? atomUiBtn = SafeReflection.TryGetMemberValue(clonedEntryBtn, "button", "_button");
            SafeReflection.ClearAtomUiButtonDelegates(atomUiBtn);

            Button? stdBtn = cloneGo.GetComponentInChildren<Button>(true);
            if (stdBtn != null)
            {
                stdBtn.onClick = new Button.ButtonClickedEvent();
            }

            SafeReflection.TryInvokeMethod(clonedEntryBtn, "SetDisabled", false);
            SafeReflection.TryInvokeMethod(clonedEntryBtn, "SetBtnText", "模组盒子");
            string extra = InGameStateStore.Instance.HasPendingRestartChanges ? "待重启" : "";
            SafeReflection.TryInvokeMethod(clonedEntryBtn, "SetExtraText", extra);

            Il2CppSystem.Action? clickDel = DelegateSupport.ConvertDelegate<Il2CppSystem.Action>((Action)OnTitleModBoxButtonClicked);
            object? bindResult = SafeReflection.TryInvokeMethod(clonedEntryBtn, "AddClickListener", clickDel);
            if (bindResult == null && atomUiBtn != null)
            {
                // Fallback direct property assignment if AddClickListener returned void (which is also null) — AddClickListener is void, so don't double-bind if it exists!
                MethodInfo? addClickMethod = clonedEntryBtn.GetType().GetMethod("AddClickListener", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (addClickMethod == null && !SafeReflection.TrySetMemberValue(atomUiBtn, "OnClick", clickDel) && stdBtn != null)
                {
                    stdBtn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)OnTitleModBoxButtonClicked));
                }
            }

            SafeReflection.TryInvokeMethod(mainMenuPanel, "BindMainMenuHoverEffect", clonedEntryBtn);
        }
        else
        {
            FallbackConfigureStandardClonedButton(cloneGo, "模组盒子", OnTitleModBoxButtonClicked);
        }

        _injectedMainMenuBtnGo = cloneGo;
        _injectedMainEntryButton = clonedEntryBtn;
    }

    private static void ExtractMainMenuButtonsFromDict(
        object mainMenuPanel,
        Type? entryBtnType,
        ref Component? workshopBtn,
        ref Component? settingsBtn,
        ref Component? anyMenuBtn)
    {
        object? dictObj = SafeReflection.TryGetMemberValue(mainMenuPanel, "_menuButtons", "menuButtons");
        if (dictObj == null)
        {
            return;
        }

        // Il2CppSystem.Collections.Generic.Dictionary exposes Entries/Keys or TryGetValue
        try
        {
            PropertyInfo? entriesProp = dictObj.GetType().GetProperty("entries", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                                        ?? dictObj.GetType().GetProperty("_entries", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (entriesProp?.GetValue(dictObj) is IEnumerable entriesEnum)
            {
                foreach (object? entry in entriesEnum)
                {
                    if (entry == null)
                    {
                        continue;
                    }
                    object? hashObj = SafeReflection.TryGetMemberValue(entry, "hashCode");
                    if (hashObj is int hc && hc < 0)
                    {
                        continue;
                    }
                    object? keyObj = SafeReflection.TryGetMemberValue(entry, "key");
                    object? valObj = SafeReflection.TryGetMemberValue(entry, "value");
                    Component? btnComp = valObj as Component;
                    if (btnComp == null && valObj is Il2CppObjectBase il2CppVal && entryBtnType != null)
                    {
                        btnComp = SafeReflection.WrapIl2CppObject(il2CppVal, typeof(Component)) as Component;
                    }
                    if (!IsAliveComponent(btnComp))
                    {
                        continue;
                    }

                    anyMenuBtn ??= btnComp;
                    if (keyObj != null)
                    {
                        int keyCode = Convert.ToInt32(keyObj);
                        string keyName = keyObj.ToString() ?? "";
                        if (keyCode == 7 || keyName.Contains("Workshop", StringComparison.OrdinalIgnoreCase))
                        {
                            workshopBtn = btnComp;
                        }
                        else if (keyCode == 4 || keyName.Contains("Settings", StringComparison.OrdinalIgnoreCase))
                        {
                            settingsBtn = btnComp;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fallback to container child search
        }

        if (anyMenuBtn == null && mainMenuPanel is Component panelComp && entryBtnType != null)
        {
            List<object> children = SafeReflection.GetIl2CppComponentsInChildren(panelComp.gameObject, entryBtnType, includeInactive: false);
            foreach (object child in children)
            {
                if (child is Component c && IsAliveComponent(c) && c.gameObject.name != MainMenuButtonObjectName)
                {
                    anyMenuBtn ??= c;
                    if (c.gameObject.name.Contains("Workshop", StringComparison.OrdinalIgnoreCase))
                    {
                        workshopBtn = c;
                    }
                    else if (c.gameObject.name.Contains("Setting", StringComparison.OrdinalIgnoreCase))
                    {
                        settingsBtn = c;
                    }
                }
            }
        }
    }

    private static void InjectOrUpdateEscapeMenuButton(object escapeMenuPanel)
    {
        Component? templateBtn = SafeReflection.TryGetMemberValue(
            escapeMenuPanel,
            "settingsButton",
            "_settingsButton",
            "loadButton",
            "_loadButton") as Component;

        if (!IsAliveComponent(templateBtn) && escapeMenuPanel is Component escPanelComp)
        {
            Type? atomBtnType = SafeReflection.FindType("Atom.UI.Runtime.Components.UIButton", "Atom.UI.Runtime", "A1GUI", "Game");
            if (atomBtnType != null)
            {
                List<object> btns = SafeReflection.GetIl2CppComponentsInChildren(escPanelComp.gameObject, atomBtnType, includeInactive: false);
                templateBtn = btns.OfType<Component>().FirstOrDefault(c => IsAliveComponent(c) && c.gameObject.name != EscapeEntryObjectName);
            }
            templateBtn ??= escPanelComp.GetComponentInChildren<Button>(false);
        }

        if (!IsAliveComponent(templateBtn) || templateBtn!.transform.parent == null)
        {
            return;
        }

        Transform parent = templateBtn.transform.parent;
        Transform? existing = parent.Find(EscapeEntryObjectName);
        if (existing != null)
        {
            _injectedEscapeEntryGo = existing.gameObject;
            existing.gameObject.SetActive(true);
            SafeReflection.ResetLocalizationIds(existing.gameObject);
            SetPrimaryTmpLabel(existing.gameObject, "模组盒子");
            if (_escapeHoverSelectImage == null || _escapeHoverSelectImage.WasCollected)
            {
                _escapeHoverSelectImage = FindEscapeSelectImageOnClone(escapeMenuPanel, templateBtn, existing.gameObject);
            }
            BindEscapeNativeHoverDelegate(existing.gameObject);
            ResetEscapeHoverVisual();
            return;
        }

        GameObject cloneGo = UnityEngine.Object.Instantiate(templateBtn.gameObject, parent);
        cloneGo.name = EscapeEntryObjectName;
        cloneGo.SetActive(true);
        cloneGo.transform.SetSiblingIndex(templateBtn.transform.GetSiblingIndex() + 1);
        _injectedEscapeEntryGo = cloneGo;

        SafeReflection.ResetLocalizationIds(cloneGo);

        _escapeHoverSelectImage = FindEscapeSelectImageOnClone(escapeMenuPanel, templateBtn, cloneGo);
        _escapeClickDelegate ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action>((Action)OnEscapeModBoxButtonClicked);

        Type? entryBtnType = SafeReflection.FindType("Game.MainEntryButton", "Game", "A1GUI");
        object? entryBtn = entryBtnType != null ? SafeReflection.GetIl2CppComponent(cloneGo, entryBtnType) : null;
        if (entryBtn != null)
        {
            object? atomBtn = SafeReflection.TryGetMemberValue(entryBtn, "button", "_button");
            SafeReflection.ClearAtomUiButtonDelegates(atomBtn);
            SafeReflection.TryInvokeMethod(entryBtn, "SetBtnText", "模组盒子");
            SafeReflection.TryInvokeMethod(entryBtn, "SetExtraText", "");
            SafeReflection.TryInvokeMethod(entryBtn, "AddClickListener", _escapeClickDelegate);
            BindEscapeNativeHoverDelegate(cloneGo, atomBtn);
        }
        else
        {
            FallbackConfigureStandardClonedButton(cloneGo, "模组盒子", OnEscapeModBoxButtonClicked, _escapeClickDelegate);
            BindEscapeNativeHoverDelegate(cloneGo);
        }

        ResetEscapeHoverVisual();
    }

    private static void BindEscapeNativeHoverDelegate(GameObject cloneGo, object? knownAtomBtn = null)
    {
        try
        {
            object? atomBtn = knownAtomBtn;
            if (atomBtn == null)
            {
                Type? atomUiBtnType = SafeReflection.FindType("Atom.UI.Runtime.Components.UIButton", "Atom.UI.Runtime", "A1GUI", "Game");
                if (atomUiBtnType != null)
                {
                    atomBtn = SafeReflection.GetIl2CppComponent(cloneGo, atomUiBtnType);
                }
            }
            if (atomBtn == null)
            {
                return;
            }

            _escapeHoverDelegate ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<bool>>((Action<bool>)OnEscapeModBoxHoverChanged);
            SafeReflection.TrySetMemberValue(atomBtn, "OnMouseHover", _escapeHoverDelegate);
        }
        catch
        {
            // Graceful degradation if UIButton signature shifts
        }
    }

    private static Image? FindEscapeSelectImageOnClone(object escapeMenuPanel, Component templateBtn, GameObject cloneGo)
    {
        try
        {
            object? selectImgsObj = SafeReflection.TryGetMemberValue(
                escapeMenuPanel,
                "_menuButtonSelectImages",
                "menuButtonSelectImages");
            if (selectImgsObj is IEnumerable imgEnum)
            {
                foreach (object? rawItem in imgEnum)
                {
                    Image? nativeImg = rawItem as Image;
                    if (nativeImg == null && rawItem is Il2CppObjectBase il2Obj)
                    {
                        nativeImg = SafeReflection.WrapIl2CppObject(il2Obj, typeof(Image)) as Image;
                    }
                    if (nativeImg == null || nativeImg.WasCollected)
                    {
                        continue;
                    }
                    if (!nativeImg.transform.IsChildOf(templateBtn.transform))
                    {
                        continue;
                    }

                    string? relPath = BuildRelativeTransformPath(templateBtn.transform, nativeImg.transform);
                    if (relPath != null)
                    {
                        Transform? matched = string.IsNullOrEmpty(relPath)
                            ? cloneGo.transform
                            : cloneGo.transform.Find(relPath);
                        Image? clonedImg = matched != null ? matched.GetComponent<Image>() : null;
                        if (clonedImg != null && !clonedImg.WasCollected)
                        {
                            return clonedImg;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through to name-based child search
        }

        try
        {
            var childImages = cloneGo.GetComponentsInChildren<Image>(true);
            if (childImages != null)
            {
                foreach (Image? img in childImages)
                {
                    if (img == null || img.WasCollected || img.gameObject == cloneGo)
                    {
                        continue;
                    }
                    string n = img.gameObject.name ?? "";
                    if (n.Contains("Select", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("Hover", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("Highlight", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("Focus", StringComparison.OrdinalIgnoreCase))
                    {
                        return img;
                    }
                }
            }
        }
        catch
        {
            // Safe fallback
        }

        return null;
    }

    private static string? BuildRelativeTransformPath(Transform root, Transform descendant)
    {
        if (descendant == root)
        {
            return "";
        }

        var parts = new Stack<string>();
        Transform? cur = descendant;
        while (cur != null && cur != root)
        {
            parts.Push(cur.name);
            cur = cur.parent;
        }
        return cur == root ? string.Join("/", parts) : null;
    }

    private static void OnEscapeModBoxHoverChanged(bool isHovered)
    {
        try
        {
            if (InputShieldHooks.ShouldBlockGameInput())
            {
                ResetEscapeHoverVisual();
                return;
            }
            if (isHovered)
            {
                SetEscapeHoverImageVisible(true);
            }
            else
            {
                ResetEscapeHoverVisual();
            }
        }
        catch
        {
            // Never throw inside IL2CPP UI hover callback
        }
    }

    private static void SetEscapeHoverImageVisible(bool visible)
    {
        if (_escapeHoverSelectImage == null || _escapeHoverSelectImage.WasCollected)
        {
            return;
        }

        GameObject imgGo = _escapeHoverSelectImage.gameObject;
        if (imgGo == null || imgGo.WasCollected)
        {
            return;
        }

        if (_injectedEscapeEntryGo != null && !_injectedEscapeEntryGo.WasCollected && imgGo == _injectedEscapeEntryGo)
        {
            _escapeHoverSelectImage.enabled = visible;
        }
        else
        {
            imgGo.SetActive(visible);
            if (visible)
            {
                _escapeHoverSelectImage.enabled = true;
            }
        }
    }

    private static void ResetEscapeHoverVisual()
    {
        try
        {
            SetEscapeHoverImageVisible(false);
        }
        catch
        {
            // Ignore destroyed highlight object
        }
    }

    private static void FallbackConfigureStandardClonedButton(
        GameObject cloneGo,
        string text,
        Action callback,
        Il2CppSystem.Action? rootedClickDelegate = null)
    {
        SetPrimaryTmpLabel(cloneGo, text);

        Type? atomUiBtnType = SafeReflection.FindType("Atom.UI.Runtime.Components.UIButton", "Atom.UI.Runtime", "A1GUI", "Game");
        object? atomBtn = atomUiBtnType != null ? SafeReflection.GetIl2CppComponent(cloneGo, atomUiBtnType) : null;
        if (atomBtn != null)
        {
            SafeReflection.ClearAtomUiButtonDelegates(atomBtn);
            Il2CppSystem.Action? il2cppAct = rootedClickDelegate ?? DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(callback);
            if (SafeReflection.TrySetMemberValue(atomBtn, "OnClick", il2cppAct))
            {
                return;
            }
        }

        Button? uguiBtn = cloneGo.GetComponentInChildren<Button>(true);
        if (uguiBtn != null)
        {
            uguiBtn.onClick = new Button.ButtonClickedEvent();
            uguiBtn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(callback));
        }
    }

    private static void SetPrimaryTmpLabel(GameObject go, string label)
    {
        TMP_Text? tmp = go.GetComponentInChildren<TMP_Text>(true);
        if (tmp != null)
        {
            tmp.text = label;
        }
    }

    private static void OnTitleModBoxButtonClicked()
    {
        ModManagerModalHost.EnsureInstance().OpenModal(openedFromGameplay: false);
    }

    private static void OnEscapeModBoxButtonClicked()
    {
        ResetEscapeHoverVisual();
        ModManagerModalHost.EnsureInstance().OpenModal(openedFromGameplay: true);
    }

    private static bool IsAliveComponent(Component? comp)
    {
        return comp != null && !comp.WasCollected && comp.gameObject != null && !comp.gameObject.WasCollected;
    }
}
