using UnityEngine;
using UnityEngine.UI;

namespace FanChenModManager.InGame.UI;

/// <summary>
/// Zero-MonoBehaviour, zero-GC UI micro-interaction &amp; fluid physics engine driven from a single
/// ModManagerModalHost.Update() tick using clamped unscaledDeltaTime.
/// Provides:
/// 1. UiTweenEngine (128-slot fixed struct pool): interruptible exponential decay, exact critically damped spring,
///    and sub-stepped underdamped release bounce with automatic sleep and IL2CPP WasCollected pruning.
/// 2. UiHoverPressTracker (256-slot fixed struct pool): crisp color-only hover highlight (zero hover scale blur),
///    proportional press depression (0.97 button / 0.985 card), and spring release bounce.
/// 3. SmoothWheelScroller (16-slot fixed struct pool): pixel-space smooth wheel lerp with rapid-flick combo stacking,
///    instant reverse braking, drag/scrollbar handoff, and scrollbar idle fade.
/// </summary>
public static class UiMotionKit
{
    public enum TweenProp : byte
    {
        CanvasAlpha = 0,
        LocalScale = 1,
        AnchoredPosX = 2,
        AnchoredPosY = 3,
        GraphicColor = 4,
    }

    public enum MotionModel : byte
    {
        ExpDecay = 0,
        CriticalSpring = 1,
        UnderdampedSpring = 2,
    }

    private struct TweenSlot
    {
        public int TargetId;
        public TweenProp Prop;
        public MotionModel Model;
        public UnityEngine.Object? Target;
        public GameObject? TargetGo;
        public Vector4 Current;
        public Vector4 Goal;
        public Vector4 Velocity;
        public float Param1; // lambda (ExpDecay) or omega (Spring)
        public float Param2; // zeta (UnderdampedSpring)
        public bool DeactivateOnComplete;
    }

    private struct InteractiveWidget
    {
        public int KeyId;
        public RectTransform? HitRect;
        public RectTransform? ClipViewport;
        public RectTransform? ScaleTarget;
        public Image? BorderImg;
        public Image? FillImg;
        public Button? ButtonRef;
        public Color NormalBorder;
        public Color HoverBorder;
        public Color NormalFill;
        public Color HoverFill;
        public float PressScale;
        public bool IsOverlayWidget;
        public bool IsHovered;
        public bool IsPressed;
        public bool IsSelected;
    }

    private struct ScrollerSlot
    {
        public int ScrollId;
        public ScrollRect? Scroll;
        public RectTransform? Viewport;
        public RectTransform? Content;
        public CanvasGroup? ScrollbarGroup;
        public RectTransform? ScrollbarRect;
        public float TargetY;
        public bool HasActiveTarget;
        public float LastWheelTime;
        public int LastWheelSign;
        public int Combo;
        public float LastActivityTime;
        public float ScrollbarTargetAlpha;
        public bool IsDragging;
    }

    private const int MaxTweens = 128;
    private const int MaxWidgets = 1024;
    private const int MaxScrollers = 32;

    private static readonly TweenSlot[] Tweens = new TweenSlot[MaxTweens];
    private static int _tweenCount;

    private static readonly InteractiveWidget[] Widgets = new InteractiveWidget[MaxWidgets];
    private static int _widgetCount;

    private static readonly ScrollerSlot[] Scrollers = new ScrollerSlot[MaxScrollers];
    private static int _scrollerCount;

    // Hover/press idle dirty-checking + per-frame ClipViewport hit cache (0ms when pointer is stationary)
    private static Vector2 _lastHoverPointerPos;
    private static bool _lastHoverPointerValid;
    private static bool _lastHoverLeftHeld;
    private static bool _lastHoverOverlayActive;
    private static bool _hoverStateInitialized;
    private static bool _hoverDirtyForced = true;

    private static Vector2 _lastScrollerPointerPos;
    private static bool _lastScrollerPointerValid;
    private static bool _scrollerPointerInitialized;

    private const int MaxClipCache = 16;
    private static readonly int[] ClipCacheIds = new int[MaxClipCache];
    private static readonly bool[] ClipCacheHits = new bool[MaxClipCache];
    private static int _clipCacheCount;

    public static void MarkHoverDirty()
    {
        _hoverDirtyForced = true;
    }

    public static int ActiveTweenCount => _tweenCount;

    public static int RegisteredWidgetCount
    {
        get
        {
            PruneDeadWidgets();
            return _widgetCount;
        }
    }

    public static int ActiveScrollerCount
    {
        get
        {
            PruneDeadScrollers();
            return _scrollerCount;
        }
    }

    /// <summary>
    /// Prunes destroyed/collected targets across all 3 pools (call before or after ClearChildren).
    /// </summary>
    public static void PruneAllDead()
    {
        PruneDeadTweens();
        PruneDeadWidgets();
        PruneDeadScrollers();
        _hoverDirtyForced = true;
    }

    /// <summary>
    /// Unified single-frame tick called from ModManagerModalHost.Update().
    /// </summary>
    public static void Tick(
        float rawUnscaledDeltaTime,
        Vector2 pointerScreenPos,
        bool pointerValid,
        bool leftMouseHeld,
        float wheelDeltaY,
        bool isOverlayActive)
    {
        float dt = Mathf.Clamp(rawUnscaledDeltaTime, 0.0001f, 0.0333f);
        bool anyScrollerMoved = TickScrollers(dt, pointerScreenPos, pointerValid, leftMouseHeld, wheelDeltaY, isOverlayActive);
        TickHoverPress(pointerScreenPos, pointerValid, leftMouseHeld, isOverlayActive, anyScrollerMoved);
        TickTweens(dt);
    }

    // =========================================================================
    // 1. UiTweenEngine (128-slot Interruptible Physics Pool)
    // =========================================================================

    public static void TweenAlphaExp(
        CanvasGroup? cg,
        float targetAlpha,
        float lambda = 28f,
        bool deactivateOnComplete = false)
    {
        if (!IsAlive(cg))
        {
            return;
        }
        UpsertTween(
            cg!,
            cg!.gameObject,
            TweenProp.CanvasAlpha,
            MotionModel.ExpDecay,
            new Vector4(cg.alpha, 0f, 0f, 0f),
            new Vector4(Mathf.Clamp01(targetAlpha), 0f, 0f, 0f),
            lambda,
            1f,
            deactivateOnComplete);
    }

    public static void TweenScaleExp(RectTransform? rt, float targetScale, float lambda = 40f)
    {
        if (!IsAlive(rt))
        {
            return;
        }
        UpsertTween(
            rt!,
            rt!.gameObject,
            TweenProp.LocalScale,
            MotionModel.ExpDecay,
            new Vector4(rt.localScale.x, rt.localScale.y, rt.localScale.z, 0f),
            new Vector4(targetScale, targetScale, 1f, 0f),
            lambda,
            1f,
            deactivateOnComplete: false);
    }

    public static void TweenScaleSpring(RectTransform? rt, float targetScale, float omega = 30f, float zeta = 1.0f)
    {
        if (!IsAlive(rt))
        {
            return;
        }
        MotionModel model = zeta < 0.99f ? MotionModel.UnderdampedSpring : MotionModel.CriticalSpring;
        UpsertTween(
            rt!,
            rt!.gameObject,
            TweenProp.LocalScale,
            model,
            new Vector4(rt.localScale.x, rt.localScale.y, rt.localScale.z, 0f),
            new Vector4(targetScale, targetScale, 1f, 0f),
            omega,
            zeta,
            deactivateOnComplete: false);
    }

    public static void TweenAnchoredXSpring(RectTransform? rt, float targetX, float omega = 34f)
    {
        if (!IsAlive(rt))
        {
            return;
        }
        UpsertTween(
            rt!,
            rt!.gameObject,
            TweenProp.AnchoredPosX,
            MotionModel.CriticalSpring,
            new Vector4(rt.anchoredPosition.x, 0f, 0f, 0f),
            new Vector4(targetX, 0f, 0f, 0f),
            omega,
            1f,
            deactivateOnComplete: false);
    }

    public static void TweenAnchoredYExp(RectTransform? rt, float targetY, float lambda = 16f)
    {
        if (!IsAlive(rt))
        {
            return;
        }
        UpsertTween(
            rt!,
            rt!.gameObject,
            TweenProp.AnchoredPosY,
            MotionModel.ExpDecay,
            new Vector4(rt.anchoredPosition.y, 0f, 0f, 0f),
            new Vector4(targetY, 0f, 0f, 0f),
            lambda,
            1f,
            deactivateOnComplete: false);
    }

    public static void TweenColorExp(Graphic? graphic, Color targetColor, float lambda = 30f)
    {
        if (!IsAlive(graphic))
        {
            return;
        }
        Color cur = graphic!.color;
        UpsertTween(
            graphic,
            graphic.gameObject,
            TweenProp.GraphicColor,
            MotionModel.ExpDecay,
            new Vector4(cur.r, cur.g, cur.b, cur.a),
            new Vector4(targetColor.r, targetColor.g, targetColor.b, targetColor.a),
            lambda,
            1f,
            deactivateOnComplete: false);
    }

    public static void CancelTweensFor(UnityEngine.Object? target)
    {
        if (target == null)
        {
            return;
        }
        int id = target.GetInstanceID();
        for (int i = _tweenCount - 1; i >= 0; i--)
        {
            if (Tweens[i].TargetId == id)
            {
                RemoveTweenAt(i);
            }
        }
    }

    private static void UpsertTween(
        UnityEngine.Object target,
        GameObject? targetGo,
        TweenProp prop,
        MotionModel model,
        Vector4 liveCurrent,
        Vector4 goal,
        float param1,
        float param2,
        bool deactivateOnComplete)
    {
        int id = target.GetInstanceID();
        for (int i = 0; i < _tweenCount; i++)
        {
            if (Tweens[i].TargetId == id && Tweens[i].Prop == prop)
            {
                // Preserve Current and Velocity for seamless mid-flight interruption!
                Tweens[i].Model = model;
                Tweens[i].Goal = goal;
                Tweens[i].Param1 = param1;
                Tweens[i].Param2 = param2;
                Tweens[i].DeactivateOnComplete = deactivateOnComplete;
                Tweens[i].TargetGo = targetGo;
                return;
            }
        }

        if (_tweenCount >= MaxTweens)
        {
            PruneDeadTweens();
            if (_tweenCount >= MaxTweens)
            {
                // Evict oldest slot gracefully if saturated
                RemoveTweenAt(0);
            }
        }

        Tweens[_tweenCount++] = new TweenSlot
        {
            TargetId = id,
            Prop = prop,
            Model = model,
            Target = target,
            TargetGo = targetGo,
            Current = liveCurrent,
            Goal = goal,
            Velocity = Vector4.zero,
            Param1 = param1,
            Param2 = param2,
            DeactivateOnComplete = deactivateOnComplete,
        };
    }

    private static void TickTweens(float dt)
    {
        for (int i = _tweenCount - 1; i >= 0; i--)
        {
            ref TweenSlot slot = ref Tweens[i];
            if (!IsAlive(slot.Target))
            {
                RemoveTweenAt(i);
                continue;
            }

            bool finished = false;
            float posEps = (slot.Prop == TweenProp.AnchoredPosX || slot.Prop == TweenProp.AnchoredPosY) ? 0.25f : 0.002f;
            float velEps = (slot.Prop == TweenProp.AnchoredPosX || slot.Prop == TweenProp.AnchoredPosY) ? 0.5f : 0.01f;

            if (slot.Model == MotionModel.ExpDecay)
            {
                float alpha = 1f - Mathf.Exp(-slot.Param1 * dt);
                slot.Current += (slot.Goal - slot.Current) * alpha;
                if (MaxComponentDiff(slot.Current, slot.Goal) <= posEps)
                {
                    slot.Current = slot.Goal;
                    slot.Velocity = Vector4.zero;
                    finished = true;
                }
            }
            else if (slot.Model == MotionModel.CriticalSpring)
            {
                float omega = slot.Param1;
                float e = Mathf.Exp(-omega * dt);
                Vector4 d = slot.Current - slot.Goal;
                Vector4 c2 = slot.Velocity + omega * d;
                slot.Current = slot.Goal + (d + c2 * dt) * e;
                slot.Velocity = (slot.Velocity - c2 * omega * dt) * e;
                if (MaxComponentDiff(slot.Current, slot.Goal) <= posEps &&
                    MaxComponentAbs(slot.Velocity) <= velEps)
                {
                    slot.Current = slot.Goal;
                    slot.Velocity = Vector4.zero;
                    finished = true;
                }
            }
            else
            {
                // Sub-stepped Semi-Implicit Euler for gentle underdamped bounce (zeta ~ 0.82)
                float omega = slot.Param1;
                float zeta = slot.Param2;
                float stiffness = omega * omega;
                float damping = 2f * zeta * omega;

                int steps = dt > 0.012f ? 2 : 1;
                float subDt = dt / steps;
                for (int s = 0; s < steps; s++)
                {
                    Vector4 force = stiffness * (slot.Goal - slot.Current) - damping * slot.Velocity;
                    slot.Velocity += force * subDt;
                    slot.Current += slot.Velocity * subDt;
                }

                if (MaxComponentDiff(slot.Current, slot.Goal) <= posEps &&
                    MaxComponentAbs(slot.Velocity) <= velEps)
                {
                    slot.Current = slot.Goal;
                    slot.Velocity = Vector4.zero;
                    finished = true;
                }
            }

            ApplyTweenValue(ref slot);

            if (finished)
            {
                bool shouldDeactivate = slot.DeactivateOnComplete;
                GameObject? goToDisable = slot.TargetGo;
                RemoveTweenAt(i);
                if (shouldDeactivate && goToDisable != null && !goToDisable.WasCollected)
                {
                    goToDisable.SetActive(false);
                }
            }
        }
    }

    private static void ApplyTweenValue(ref TweenSlot slot)
    {
        try
        {
            switch (slot.Prop)
            {
                case TweenProp.CanvasAlpha:
                    if (slot.Target is CanvasGroup cg)
                    {
                        cg.alpha = Mathf.Clamp01(slot.Current.x);
                    }
                    break;

                case TweenProp.LocalScale:
                    if (slot.Target is RectTransform rtScale)
                    {
                        rtScale.localScale = new Vector3(slot.Current.x, slot.Current.y, 1f);
                    }
                    break;

                case TweenProp.AnchoredPosX:
                    if (slot.Target is RectTransform rtX)
                    {
                        rtX.anchoredPosition = new Vector2(slot.Current.x, rtX.anchoredPosition.y);
                    }
                    break;

                case TweenProp.AnchoredPosY:
                    if (slot.Target is RectTransform rtY)
                    {
                        rtY.anchoredPosition = new Vector2(rtY.anchoredPosition.x, slot.Current.x);
                    }
                    break;

                case TweenProp.GraphicColor:
                    if (slot.Target is Graphic g)
                    {
                        g.color = new Color(slot.Current.x, slot.Current.y, slot.Current.z, slot.Current.w);
                    }
                    break;
            }
        }
        catch
        {
            // Swallow transient destroyed-object races safely
        }
    }

    private static void PruneDeadTweens()
    {
        for (int i = _tweenCount - 1; i >= 0; i--)
        {
            if (!IsAlive(Tweens[i].Target))
            {
                RemoveTweenAt(i);
            }
        }
    }

    private static void RemoveTweenAt(int index)
    {
        int last = _tweenCount - 1;
        if (index < last)
        {
            Tweens[index] = Tweens[last];
        }
        Tweens[last] = default;
        _tweenCount = last;
    }

    // =========================================================================
    // 2. UiHoverPressTracker (256-slot Zero-MonoBehaviour Hover & Press Engine)
    // =========================================================================

    public static void RegisterInteractive(
        RectTransform? hitRect,
        Image? borderImg,
        Image? fillImg,
        Color normalBorder,
        Color hoverBorder,
        Color normalFill,
        Color hoverFill,
        float pressScale = 0.97f,
        Button? buttonRef = null,
        RectTransform? clipViewport = null,
        bool isOverlayWidget = false,
        bool isSelected = false)
    {
        if (!IsAlive(hitRect))
        {
            return;
        }

        if (clipViewport == null)
        {
            clipViewport = FindAncestorScrollViewport(hitRect!);
        }

        int keyId = hitRect!.GetInstanceID();
        for (int i = 0; i < _widgetCount; i++)
        {
            if (Widgets[i].KeyId == keyId)
            {
                Widgets[i].HitRect = hitRect;
                Widgets[i].ClipViewport = clipViewport;
                Widgets[i].ScaleTarget = hitRect;
                Widgets[i].BorderImg = borderImg;
                Widgets[i].FillImg = fillImg;
                Widgets[i].ButtonRef = buttonRef;
                Widgets[i].NormalBorder = normalBorder;
                Widgets[i].HoverBorder = hoverBorder;
                Widgets[i].NormalFill = normalFill;
                Widgets[i].HoverFill = hoverFill;
                Widgets[i].PressScale = pressScale;
                Widgets[i].IsOverlayWidget = isOverlayWidget;
                Widgets[i].IsSelected = isSelected;
                return;
            }
        }

        if (_widgetCount >= MaxWidgets - 16)
        {
            PruneDeadWidgets();
        }
        if (_widgetCount >= MaxWidgets)
        {
            RemoveWidgetAt(0);
        }

        Widgets[_widgetCount++] = new InteractiveWidget
        {
            KeyId = keyId,
            HitRect = hitRect,
            ClipViewport = clipViewport,
            ScaleTarget = hitRect,
            BorderImg = borderImg,
            FillImg = fillImg,
            ButtonRef = buttonRef,
            NormalBorder = normalBorder,
            HoverBorder = hoverBorder,
            NormalFill = normalFill,
            HoverFill = hoverFill,
            PressScale = pressScale,
            IsOverlayWidget = isOverlayWidget,
            IsHovered = false,
            IsPressed = false,
            IsSelected = isSelected,
        };
        _hoverDirtyForced = true;
    }

    public static void UpdateInteractiveColors(
        RectTransform? hitRect,
        Color normalBorder,
        Color hoverBorder,
        Color normalFill,
        Color hoverFill,
        bool isSelected,
        bool animateNow = true)
    {
        if (!IsAlive(hitRect))
        {
            return;
        }
        int keyId = hitRect!.GetInstanceID();
        for (int i = 0; i < _widgetCount; i++)
        {
            if (Widgets[i].KeyId == keyId)
            {
                ref InteractiveWidget w = ref Widgets[i];
                w.NormalBorder = normalBorder;
                w.HoverBorder = hoverBorder;
                w.NormalFill = normalFill;
                w.HoverFill = hoverFill;
                w.IsSelected = isSelected;
                Color targetBorder = w.IsHovered ? hoverBorder : normalBorder;
                Color targetFill = w.IsHovered ? hoverFill : normalFill;
                if (animateNow)
                {
                    TweenColorExp(w.BorderImg, targetBorder, 28f);
                    TweenColorExp(w.FillImg, targetFill, 28f);
                }
                else
                {
                    if (IsAlive(w.BorderImg)) w.BorderImg!.color = targetBorder;
                    if (IsAlive(w.FillImg)) w.FillImg!.color = targetFill;
                }
                return;
            }
        }
    }

    private static void TickHoverPress(
        Vector2 pointerPos,
        bool pointerValid,
        bool leftHeld,
        bool isOverlayActive,
        bool anyScrollerMoved)
    {
        bool pointerChanged = !_hoverStateInitialized ||
                              pointerValid != _lastHoverPointerValid ||
                              leftHeld != _lastHoverLeftHeld ||
                              isOverlayActive != _lastHoverOverlayActive ||
                              (pointerPos - _lastHoverPointerPos).sqrMagnitude > 0.25f;

        if (!pointerChanged && !anyScrollerMoved && !_hoverDirtyForced)
        {
            return;
        }

        _hoverStateInitialized = true;
        _lastHoverPointerPos = pointerPos;
        _lastHoverPointerValid = pointerValid;
        _lastHoverLeftHeld = leftHeld;
        _lastHoverOverlayActive = isOverlayActive;
        _hoverDirtyForced = false;
        _clipCacheCount = 0;

        for (int i = _widgetCount - 1; i >= 0; i--)
        {
            ref InteractiveWidget w = ref Widgets[i];
            if (!IsAlive(w.HitRect))
            {
                RemoveWidgetAt(i);
                continue;
            }

            bool active = w.HitRect!.gameObject.activeInHierarchy;
            if (!active)
            {
                if (w.IsHovered || w.IsPressed)
                {
                    w.IsHovered = false;
                    w.IsPressed = false;
                    if (IsAlive(w.ScaleTarget)) w.ScaleTarget!.localScale = Vector3.one;
                    if (IsAlive(w.BorderImg)) w.BorderImg!.color = w.NormalBorder;
                    if (IsAlive(w.FillImg)) w.FillImg!.color = w.NormalFill;
                }
                continue;
            }

            bool interactable = (w.ButtonRef == null || (!w.ButtonRef.WasCollected && w.ButtonRef.interactable)) &&
                                (!isOverlayActive || w.IsOverlayWidget);

            bool nowHovered = false;
            if (interactable && pointerValid)
            {
                bool clipOk = !IsAlive(w.ClipViewport) ||
                              CheckClipViewportContainsCached(w.ClipViewport!, pointerPos);
                if (clipOk)
                {
                    nowHovered = RectTransformUtility.RectangleContainsScreenPoint(w.HitRect, pointerPos, null);
                }
            }

            if (nowHovered != w.IsHovered)
            {
                w.IsHovered = nowHovered;
                float lambda = nowHovered ? 32f : 22f;
                TweenColorExp(w.BorderImg, nowHovered ? w.HoverBorder : w.NormalBorder, lambda);
                TweenColorExp(w.FillImg, nowHovered ? w.HoverFill : w.NormalFill, lambda);
            }

            bool nowPressed = nowHovered && leftHeld;
            if (nowPressed != w.IsPressed)
            {
                w.IsPressed = nowPressed;
                if (nowPressed)
                {
                    TweenScaleExp(w.ScaleTarget, w.PressScale, 40f);
                }
                else
                {
                    TweenScaleSpring(w.ScaleTarget, 1.0f, omega: 30f, zeta: 0.82f);
                }
            }
        }
    }

    private static bool CheckClipViewportContainsCached(RectTransform clipViewport, Vector2 pointerPos)
    {
        int vpId = clipViewport.GetInstanceID();
        for (int c = 0; c < _clipCacheCount; c++)
        {
            if (ClipCacheIds[c] == vpId)
            {
                return ClipCacheHits[c];
            }
        }

        bool hit = RectTransformUtility.RectangleContainsScreenPoint(clipViewport, pointerPos, null);
        if (_clipCacheCount < MaxClipCache)
        {
            ClipCacheIds[_clipCacheCount] = vpId;
            ClipCacheHits[_clipCacheCount] = hit;
            _clipCacheCount++;
        }
        return hit;
    }

    private static RectTransform? FindAncestorScrollViewport(Transform child)
    {
        Transform? cursor = child.parent;
        int depth = 0;
        while (cursor != null && depth < 12)
        {
            depth++;
            if (string.Equals(cursor.name, "Viewport", StringComparison.Ordinal))
            {
                if (cursor.parent != null && cursor.parent.GetComponent<ScrollRect>() != null)
                {
                    return cursor.GetComponent<RectTransform>();
                }
            }
            cursor = cursor.parent;
        }
        return null;
    }

    private static void PruneDeadWidgets()
    {
        for (int i = _widgetCount - 1; i >= 0; i--)
        {
            if (!IsAlive(Widgets[i].HitRect))
            {
                RemoveWidgetAt(i);
            }
        }
    }

    private static void RemoveWidgetAt(int index)
    {
        int last = _widgetCount - 1;
        if (index < last)
        {
            Widgets[index] = Widgets[last];
        }
        Widgets[last] = default;
        _widgetCount = last;
    }

    // =========================================================================
    // 3. SmoothWheelScroller (16-slot Pixel-Space Damped Wheel Engine)
    // =========================================================================

    public static void RegisterScrollRect(
        ScrollRect? scroll,
        RectTransform? viewport,
        RectTransform? content,
        CanvasGroup? scrollbarGroup = null,
        RectTransform? scrollbarRect = null)
    {
        if (!IsAlive(scroll) || !IsAlive(viewport) || !IsAlive(content))
        {
            return;
        }

        // Disable Unity's instantaneous jump-scroll; SmoothWheelScroller owns pixel-space wheel lerp!
        scroll!.scrollSensitivity = 0f;

        int id = scroll.GetInstanceID();
        float now = Time.unscaledTime;
        for (int i = 0; i < _scrollerCount; i++)
        {
            if (Scrollers[i].ScrollId == id)
            {
                Scrollers[i].Scroll = scroll;
                Scrollers[i].Viewport = viewport;
                Scrollers[i].Content = content;
                Scrollers[i].ScrollbarGroup = scrollbarGroup;
                Scrollers[i].ScrollbarRect = scrollbarRect;
                Scrollers[i].TargetY = content!.anchoredPosition.y;
                Scrollers[i].HasActiveTarget = false;
                Scrollers[i].LastActivityTime = now;
                return;
            }
        }

        if (_scrollerCount >= MaxScrollers)
        {
            PruneDeadScrollers();
            if (_scrollerCount >= MaxScrollers)
            {
                RemoveScrollerAt(0);
            }
        }

        Scrollers[_scrollerCount++] = new ScrollerSlot
        {
            ScrollId = id,
            Scroll = scroll,
            Viewport = viewport,
            Content = content,
            ScrollbarGroup = scrollbarGroup,
            ScrollbarRect = scrollbarRect,
            TargetY = content!.anchoredPosition.y,
            HasActiveTarget = false,
            LastWheelTime = -10f,
            LastWheelSign = 0,
            Combo = 0,
            LastActivityTime = now,
            ScrollbarTargetAlpha = 0.18f,
            IsDragging = false,
        };
    }

    /// <summary>
    /// Synchronizes targetY immediately when business logic programmatically resets or restores scroll position.
    /// </summary>
    public static void SyncScrollPosition(ScrollRect? scroll)
    {
        if (!IsAlive(scroll))
        {
            return;
        }
        int id = scroll!.GetInstanceID();
        for (int i = 0; i < _scrollerCount; i++)
        {
            if (Scrollers[i].ScrollId == id)
            {
                ref ScrollerSlot slot = ref Scrollers[i];
                slot.HasActiveTarget = false;
                slot.Combo = 0;
                if (IsAlive(slot.Content))
                {
                    slot.TargetY = slot.Content!.anchoredPosition.y;
                }
                return;
            }
        }
    }

    private static bool TickScrollers(
        float dt,
        Vector2 pointerPos,
        bool pointerValid,
        bool leftHeld,
        float wheelDeltaY,
        bool isOverlayActive)
    {
        float now = Time.unscaledTime;
        float notch = Mathf.Abs(wheelDeltaY) > 10f ? (wheelDeltaY / 120f) : wheelDeltaY;
        bool hasWheelInput = !isOverlayActive && pointerValid && Mathf.Abs(notch) > 0.001f;
        bool pointerMoved = !_scrollerPointerInitialized ||
                            pointerValid != _lastScrollerPointerValid ||
                            (pointerPos - _lastScrollerPointerPos).sqrMagnitude > 0.25f;
        _scrollerPointerInitialized = true;
        _lastScrollerPointerPos = pointerPos;
        _lastScrollerPointerValid = pointerValid;

        // Pick topmost active ScrollRect under pointer for wheel input
        int wheelTargetIdx = -1;
        if (hasWheelInput)
        {
            for (int i = _scrollerCount - 1; i >= 0; i--)
            {
                ref ScrollerSlot s = ref Scrollers[i];
                if (!IsAlive(s.Scroll) || !IsAlive(s.Viewport) || !IsAlive(s.Content) || !s.Scroll!.gameObject.activeInHierarchy)
                {
                    continue;
                }
                if (RectTransformUtility.RectangleContainsScreenPoint(s.Viewport!, pointerPos, null) ||
                    (IsAlive(s.ScrollbarRect) && RectTransformUtility.RectangleContainsScreenPoint(s.ScrollbarRect!, pointerPos, null)))
                {
                    wheelTargetIdx = i;
                    break;
                }
            }
        }

        bool anyMoved = false;

        for (int i = _scrollerCount - 1; i >= 0; i--)
        {
            ref ScrollerSlot s = ref Scrollers[i];
            if (!IsAlive(s.Scroll) || !IsAlive(s.Viewport) || !IsAlive(s.Content))
            {
                RemoveScrollerAt(i);
                continue;
            }
            if (!s.Scroll!.gameObject.activeInHierarchy)
            {
                s.HasActiveTarget = false;
                s.IsDragging = false;
                continue;
            }

            // Fast idle skip: when pointer is stationary, no wheel/drag/target, and scrollbar fade settled,
            // avoid per-frame IL2CPP rect + RectangleContainsScreenPoint calls.
            bool settledIdle = !hasWheelInput && !leftHeld && !pointerMoved &&
                               !s.HasActiveTarget && !s.IsDragging &&
                               (now - s.LastActivityTime) >= 1.15f &&
                               (s.ScrollbarTargetAlpha <= 0.19f);
            if (settledIdle)
            {
                continue;
            }

            float maxScrollY = Mathf.Max(0f, s.Content!.rect.height - s.Viewport!.rect.height);
            float curY = s.Content.anchoredPosition.y;

            bool pointerOnScrollbar = !isOverlayActive && pointerValid &&
                                      IsAlive(s.ScrollbarRect) &&
                                      RectTransformUtility.RectangleContainsScreenPoint(s.ScrollbarRect!, pointerPos, null);
            bool pointerInScroll = pointerOnScrollbar ||
                                   (!isOverlayActive && pointerValid &&
                                    RectTransformUtility.RectangleContainsScreenPoint(s.Viewport, pointerPos, null));

            // Drag / Scrollbar handoff: never fight manual pointer drags
            if (leftHeld && (pointerInScroll || s.IsDragging))
            {
                s.IsDragging = true;
                s.HasActiveTarget = false;
                s.TargetY = curY;
                s.Combo = 0;
                s.LastActivityTime = now;
                anyMoved = true;
            }
            else
            {
                s.IsDragging = false;
            }

            // Apply smooth wheel impulse to hit scroller
            if (i == wheelTargetIdx && maxScrollY > 1f)
            {
                int sign = notch > 0f ? 1 : -1;
                if (sign != s.LastWheelSign && s.LastWheelSign != 0)
                {
                    // Instant reverse brake from current pixel position
                    s.Combo = 0;
                    s.TargetY = curY;
                }
                else if ((now - s.LastWheelTime) < 0.12f)
                {
                    s.Combo = Math.Min(s.Combo + 1, 5);
                }
                else
                {
                    s.Combo = 0;
                }

                float stepPx = 104f * (1f + s.Combo * 0.22f);
                float basePos = s.HasActiveTarget ? s.TargetY : curY;
                s.TargetY = Mathf.Clamp(basePos - notch * stepPx, 0f, maxScrollY);
                s.HasActiveTarget = true;
                s.LastWheelTime = now;
                s.LastWheelSign = sign;
                s.LastActivityTime = now;
            }

            // Smooth exponential pixel-space lerp
            if (s.HasActiveTarget)
            {
                s.TargetY = Mathf.Clamp(s.TargetY, 0f, maxScrollY);
                float nextY = curY + (s.TargetY - curY) * (1f - Mathf.Exp(-15f * dt));
                if (Mathf.Abs(s.TargetY - nextY) < 0.25f)
                {
                    nextY = s.TargetY;
                    s.HasActiveTarget = false;
                }
                s.Content.anchoredPosition = new Vector2(s.Content.anchoredPosition.x, nextY);
                s.Scroll.velocity = Vector2.zero;
                s.LastActivityTime = now;
                anyMoved = true;
            }
            else if (s.Scroll.velocity.sqrMagnitude > 4f)
            {
                s.LastActivityTime = now;
                anyMoved = true;
            }

            // Scrollbar idle fade (zero clutter when idle or non-scrollable)
            if (IsAlive(s.ScrollbarGroup))
            {
                float desiredAlpha;
                float fadeLambda;
                if (maxScrollY <= 4f)
                {
                    desiredAlpha = 0f;
                    fadeLambda = 24f;
                }
                else if (pointerOnScrollbar || s.HasActiveTarget || s.IsDragging || (now - s.LastActivityTime) < 1.0f)
                {
                    desiredAlpha = 0.78f;
                    fadeLambda = 20f;
                }
                else
                {
                    desiredAlpha = 0.18f;
                    fadeLambda = 8f;
                }

                if (Mathf.Abs(desiredAlpha - s.ScrollbarTargetAlpha) > 0.01f)
                {
                    s.ScrollbarTargetAlpha = desiredAlpha;
                    TweenAlphaExp(s.ScrollbarGroup, desiredAlpha, fadeLambda);
                }
            }
        }

        return anyMoved;
    }

    private static void PruneDeadScrollers()
    {
        for (int i = _scrollerCount - 1; i >= 0; i--)
        {
            if (!IsAlive(Scrollers[i].Scroll) || !IsAlive(Scrollers[i].Viewport) || !IsAlive(Scrollers[i].Content))
            {
                RemoveScrollerAt(i);
            }
        }
    }

    private static void RemoveScrollerAt(int index)
    {
        int last = _scrollerCount - 1;
        if (index < last)
        {
            Scrollers[index] = Scrollers[last];
        }
        Scrollers[last] = default;
        _scrollerCount = last;
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static bool IsAlive(UnityEngine.Object? obj) => obj != null && !obj.WasCollected;

    private static float MaxComponentDiff(Vector4 a, Vector4 b)
    {
        float dx = Mathf.Abs(a.x - b.x);
        float dy = Mathf.Abs(a.y - b.y);
        float dz = Mathf.Abs(a.z - b.z);
        float dw = Mathf.Abs(a.w - b.w);
        return Mathf.Max(Mathf.Max(dx, dy), Mathf.Max(dz, dw));
    }

    private static float MaxComponentAbs(Vector4 v) =>
        Mathf.Max(Mathf.Max(Mathf.Abs(v.x), Mathf.Abs(v.y)), Mathf.Max(Mathf.Abs(v.z), Mathf.Abs(v.w)));
}
