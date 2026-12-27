using FanChenModManager.InGame.Services;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace FanChenModManager.InGame.UI;

/// <summary>
/// Pure-code IL2CPP UGUI construction kit with strict zero-stretch LayoutElement rules,
/// procedural anti-aliased circle/pill/rounded-rect Sprites, native 1px bronze-framed controls,
/// and native-style sliding pill toggle switches.
/// </summary>
public static class UguiFactory
{
    private static TMP_FontAsset? _cachedTmpFont;
    private static Material? _cachedTmpMaterial;

    private static Sprite? _whiteSprite;
    private static Sprite? _circleSprite;
    private static Sprite? _pillSprite;
    private static Sprite? _roundedBoxSprite;
    private static Sprite? _starSprite;

    private static readonly Dictionary<string, Sprite?> DiskSpriteCache = new(StringComparer.OrdinalIgnoreCase);

    public static void RegisterHarvestedFont(TMP_FontAsset? font, Material? sharedMaterial = null)
    {
        if (font != null && !font.WasCollected)
        {
            _cachedTmpFont = font;
            if (sharedMaterial != null && !sharedMaterial.WasCollected)
            {
                _cachedTmpMaterial = sharedMaterial;
            }
        }
    }

    public static TMP_FontAsset? ResolveChineseTmpFont()
    {
        if (_cachedTmpFont != null && !_cachedTmpFont.WasCollected)
        {
            return _cachedTmpFont;
        }

        try
        {
            var allTmpFonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            if (allTmpFonts != null && allTmpFonts.Length > 0)
            {
                TMP_FontAsset? best = null;
                int bestScore = -1;

                foreach (TMP_FontAsset? asset in allTmpFonts)
                {
                    if (asset == null || asset.WasCollected)
                    {
                        continue;
                    }
                    string n = asset.name ?? "";
                    int score = 1;
                    if (n.Contains("FZ", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("SourceHan", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("NotoSans", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("YaHei", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("PingFang", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("Chinese", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("CJK", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("Sim", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 50;
                    }
                    if (asset.fallbackFontAssetTable != null && asset.fallbackFontAssetTable.Count > 0)
                    {
                        score += 15;
                    }
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = asset;
                    }
                }

                if (best != null)
                {
                    _cachedTmpFont = best;
                    return _cachedTmpFont;
                }
            }
        }
        catch
        {
            // Fall through to OS font
        }

        try
        {
            var osFontNames = new Il2CppStringArray(new[]
            {
                "Microsoft YaHei UI",
                "Microsoft YaHei",
                "SimHei",
                "SimSun",
            });
            Font? osFont = Font.CreateDynamicFontFromOSFont(osFontNames, 20);
            if (osFont != null)
            {
                _cachedTmpFont = TMP_FontAsset.CreateFontAsset(osFont);
                return _cachedTmpFont;
            }
        }
        catch
        {
            // Default TMP fallback
        }

        return _cachedTmpFont;
    }

    public static Sprite GetWhiteSprite()
    {
        if (_whiteSprite != null && !_whiteSprite.WasCollected)
        {
            return _whiteSprite;
        }

        var tex = new Texture2D(4, 4, TextureFormat.RGBA32, mipChain: false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        var pixels = new Il2CppStructArray<Color>(16);
        for (int i = 0; i < 16; i++)
        {
            pixels[i] = Color.white;
        }
        tex.SetPixels(pixels);
        tex.Apply();

        _whiteSprite = Sprite.Create(tex, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 100f);
        _whiteSprite.hideFlags = HideFlags.HideAndDontSave;
        return _whiteSprite;
    }

    /// <summary>
    /// Procedural anti-aliased 32x32 circle Sprite for status dots and switch knobs (zero missing font glyph boxes).
    /// </summary>
    public static Sprite GetCircleSprite()
    {
        if (_circleSprite != null && !_circleSprite.WasCollected)
        {
            return _circleSprite;
        }

        const int size = 32;
        float center = (size - 1) * 0.5f;
        float radius = size * 0.5f - 1.0f;

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        var pixels = new Il2CppStructArray<Color>(size * size);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - center;
                float dy = y - center;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);
                float alpha = Mathf.Clamp01(radius + 0.6f - dist);
                pixels[y * size + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        tex.SetPixels(pixels);
        tex.Apply();

        _circleSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
        _circleSprite.hideFlags = HideFlags.HideAndDontSave;
        return _circleSprite;
    }

    /// <summary>
    /// Procedural anti-aliased 9-sliced capsule/pill Sprite (48x24, 12px end-caps) for native toggle switch tracks.
    /// </summary>
    public static Sprite GetPillSprite()
    {
        if (_pillSprite != null && !_pillSprite.WasCollected)
        {
            return _pillSprite;
        }

        const int w = 48;
        const int h = 24;
        float r = (h - 1) * 0.5f;

        var tex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        var pixels = new Il2CppStructArray<Color>(w * h);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float cx = Mathf.Clamp(x, r, w - 1 - r);
                float dx = x - cx;
                float dy = y - r;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);
                float alpha = Mathf.Clamp01((r - 0.35f) + 0.6f - dist);
                pixels[y * w + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        tex.SetPixels(pixels);
        tex.Apply();

        _pillSprite = Sprite.Create(
            tex,
            new Rect(0, 0, w, h),
            new Vector2(0.5f, 0.5f),
            100f,
            0,
            SpriteMeshType.FullRect,
            new Vector4(12f, 12f, 12f, 12f));
        _pillSprite.hideFlags = HideFlags.HideAndDontSave;
        return _pillSprite;
    }

    /// <summary>
    /// Procedural 9-sliced subtle rounded rectangle Sprite (24x24, 4px corner radius) for cards and antique buttons.
    /// </summary>
    public static Sprite GetRoundedBoxSprite()
    {
        if (_roundedBoxSprite != null && !_roundedBoxSprite.WasCollected)
        {
            return _roundedBoxSprite;
        }

        const int s = 24;
        const float cornerR = 3.5f;

        var tex = new Texture2D(s, s, TextureFormat.RGBA32, mipChain: false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        var pixels = new Il2CppStructArray<Color>(s * s);
        for (int y = 0; y < s; y++)
        {
            for (int x = 0; x < s; x++)
            {
                float cx = Mathf.Clamp(x, cornerR, s - 1 - cornerR);
                float cy = Mathf.Clamp(y, cornerR, s - 1 - cornerR);
                float dx = x - cx;
                float dy = y - cy;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);
                float alpha = Mathf.Clamp01(cornerR + 0.5f - dist);
                pixels[y * s + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        tex.SetPixels(pixels);
        tex.Apply();

        _roundedBoxSprite = Sprite.Create(
            tex,
            new Rect(0, 0, s, s),
            new Vector2(0.5f, 0.5f),
            100f,
            0,
            SpriteMeshType.FullRect,
            new Vector4(6f, 6f, 6f, 6f));
        _roundedBoxSprite.hideFlags = HideFlags.HideAndDontSave;
        return _roundedBoxSprite;
    }

    /// <summary>
    /// Procedural 16x-supersampled anti-aliased 5-pointed star Sprite (32x32).
    /// Eliminates any need for Unicode star glyphs that cause missing-glyph tofu boxes in the game's SDF font.
    /// </summary>
    public static Sprite GetStarSprite()
    {
        if (_starSprite != null && !_starSprite.WasCollected)
        {
            return _starSprite;
        }

        const int size = 32;
        const float cx = (size - 1) * 0.5f;
        const float cy = (size - 1) * 0.5f;
        const float outerR = 14.2f;
        const float innerR = 5.8f;

        Span<float> vx = stackalloc float[10];
        Span<float> vy = stackalloc float[10];
        for (int k = 0; k < 10; k++)
        {
            float angle = MathF.PI * 0.5f + k * (MathF.PI / 5f);
            float r = (k % 2 == 0) ? outerR : innerR;
            vx[k] = cx + r * MathF.Cos(angle);
            vy[k] = cy + r * MathF.Sin(angle);
        }

        var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false);
        tex.hideFlags = HideFlags.HideAndDontSave;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        var pixels = new Il2CppStructArray<Color>(size * size);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int hits = 0;
                for (int sy = 0; sy < 4; sy++)
                {
                    float py = y - 0.375f + sy * 0.25f;
                    for (int sx = 0; sx < 4; sx++)
                    {
                        float px = x - 0.375f + sx * 0.25f;
                        if (IsPointInPolygon10(px, py, vx, vy))
                        {
                            hits++;
                        }
                    }
                }
                pixels[y * size + x] = new Color(1f, 1f, 1f, hits / 16f);
            }
        }

        tex.SetPixels(pixels);
        tex.Apply();

        _starSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
        _starSprite.hideFlags = HideFlags.HideAndDontSave;
        return _starSprite;
    }

    private static bool IsPointInPolygon10(float px, float py, ReadOnlySpan<float> vx, ReadOnlySpan<float> vy)
    {
        bool inside = false;
        for (int i = 0, j = 9; i < 10; j = i++)
        {
            float yi = vy[i];
            float yj = vy[j];
            if (((yi > py) != (yj > py)) &&
                (px < (vx[j] - vx[i]) * (py - yi) / (yj - yi) + vx[i]))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    public static Sprite? LoadDiskSpriteCached(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        if (DiskSpriteCache.TryGetValue(filePath, out Sprite? cached))
        {
            if (cached == null || !cached.WasCollected)
            {
                return cached;
            }
        }

        if (!File.Exists(filePath))
        {
            DiskSpriteCache[filePath] = null;
            return null;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            if (bytes.Length == 0 || bytes.Length > 18 * 1024 * 1024)
            {
                DiskSpriteCache[filePath] = null;
                return null;
            }

            var il2cppBytes = new Il2CppStructArray<byte>(bytes);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            if (!ImageConversion.LoadImage(tex, il2cppBytes, markNonReadable: true))
            {
                UnityEngine.Object.Destroy(tex);
                DiskSpriteCache[filePath] = null;
                return null;
            }

            Sprite spr = Sprite.Create(
                tex,
                new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f);
            spr.hideFlags = HideFlags.HideAndDontSave;
            DiskSpriteCache[filePath] = spr;
            return spr;
        }
        catch
        {
            DiskSpriteCache[filePath] = null;
            return null;
        }
    }

    public static RectTransform CreateRect(string name, Transform parent)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, worldPositionStays: false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.localScale = Vector3.one;
        return rt;
    }

    public static void StretchFull(RectTransform rt, float left = 0f, float bottom = 0f, float right = 0f, float top = 0f)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(left, bottom);
        rt.offsetMax = new Vector2(-right, -top);
    }

    public static Image CreatePanel(string name, Transform parent, Color color, bool raycastTarget = true, bool rounded = false)
    {
        RectTransform rt = CreateRect(name, parent);
        Image img = rt.gameObject.AddComponent<Image>();
        img.sprite = rounded ? GetRoundedBoxSprite() : GetWhiteSprite();
        img.type = rounded ? Image.Type.Sliced : Image.Type.Simple;
        img.color = color;
        img.raycastTarget = raycastTarget;
        return img;
    }

    /// <summary>
    /// Creates an authentic 1px bronze-outlined box (outer border Image + inner fill Image stretched with 1px inset).
    /// Returns (OuterRootRect, OuterBorderImage, InnerFillImage) so children are parented to InnerFillImage.transform.
    /// </summary>
    public static (RectTransform Root, Image Border, Image Fill) CreateFramedBox(
        string name,
        Transform parent,
        Color fillColor,
        Color borderColor,
        float borderThickness = 1f,
        bool raycastTarget = true,
        bool rounded = true)
    {
        Image border = CreatePanel(name, parent, borderColor, raycastTarget: raycastTarget, rounded: rounded);
        Image fill = CreatePanel("Fill", border.transform, fillColor, raycastTarget: false, rounded: rounded);
        StretchFull(fill.rectTransform, borderThickness, borderThickness, borderThickness, borderThickness);
        return (border.rectTransform, border, fill);
    }

    public static Image CreateStatusDot(string name, Transform parent, Color dotColor, float diameter = 8f)
    {
        RectTransform rt = CreateRect(name, parent);
        Image img = rt.gameObject.AddComponent<Image>();
        img.sprite = GetCircleSprite();
        img.color = dotColor;
        img.raycastTarget = false;
        SetLayout(rt.gameObject, preferredWidth: diameter, minWidth: diameter, preferredHeight: diameter, minHeight: diameter);
        return img;
    }

    public static TextMeshProUGUI CreateText(
        string name,
        Transform parent,
        string content,
        float fontSize,
        Color color,
        TextAlignmentOptions alignment = TextAlignmentOptions.MidlineLeft,
        bool bold = false,
        bool wordWrap = false)
    {
        RectTransform rt = CreateRect(name, parent);
        TextMeshProUGUI tmp = rt.gameObject.AddComponent<TextMeshProUGUI>();
        TMP_FontAsset? font = ResolveChineseTmpFont();
        if (font != null)
        {
            tmp.font = font;
            if (_cachedTmpMaterial != null && !_cachedTmpMaterial.WasCollected)
            {
                tmp.fontSharedMaterial = _cachedTmpMaterial;
            }
        }
        tmp.text = content;
        tmp.fontSize = Mathf.Max(15f, fontSize);
        tmp.color = color;
        tmp.alignment = alignment;
        tmp.fontStyle = bold ? FontStyles.Bold : FontStyles.Normal;
        tmp.enableWordWrapping = wordWrap;
        tmp.overflowMode = wordWrap ? TextOverflowModes.Overflow : TextOverflowModes.Ellipsis;
        tmp.raycastTarget = false;
        return tmp;
    }

    /// <summary>
    /// Strict HorizontalLayoutGroup: childForceExpandWidth = FALSE, childForceExpandHeight = FALSE by default!
    /// Prevents buttons, filter bars, and badges from ever stretching wildly.
    /// </summary>
    public static HorizontalLayoutGroup AddHLayout(
        GameObject go,
        float spacing = 10f,
        int padLeft = 0,
        int padRight = 0,
        int padTop = 0,
        int padBottom = 0,
        TextAnchor childAlignment = TextAnchor.MiddleLeft,
        bool expandWidth = false,
        bool expandHeight = false)
    {
        HorizontalLayoutGroup hlg = go.AddComponent<HorizontalLayoutGroup>();
        hlg.spacing = spacing;
        hlg.padding = new RectOffset(padLeft, padRight, padTop, padBottom);
        hlg.childAlignment = childAlignment;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;
        hlg.childForceExpandWidth = expandWidth;
        hlg.childForceExpandHeight = expandHeight;
        return hlg;
    }

    /// <summary>
    /// Strict VerticalLayoutGroup: childForceExpandHeight = FALSE, childForceExpandWidth = TRUE by default!
    /// </summary>
    public static VerticalLayoutGroup AddVLayout(
        GameObject go,
        float spacing = 8f,
        int padLeft = 0,
        int padRight = 0,
        int padTop = 0,
        int padBottom = 0,
        TextAnchor childAlignment = TextAnchor.UpperLeft,
        bool expandWidth = true,
        bool expandHeight = false)
    {
        VerticalLayoutGroup vlg = go.AddComponent<VerticalLayoutGroup>();
        vlg.spacing = spacing;
        vlg.padding = new RectOffset(padLeft, padRight, padTop, padBottom);
        vlg.childAlignment = childAlignment;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = expandWidth;
        vlg.childForceExpandHeight = expandHeight;
        return vlg;
    }

    /// <summary>
    /// Explicit LayoutElement helper that ALWAYS pins flexibleWidth = 0 and flexibleHeight = 0 unless explicitly passed &gt; 0!
    /// Eliminates Unity LayoutGroup's implicit flexible=1 propagation bug.
    /// </summary>
    public static LayoutElement SetLayout(
        GameObject go,
        float preferredWidth = -1f,
        float preferredHeight = -1f,
        float minWidth = -1f,
        float minHeight = -1f,
        float flexibleWidth = 0f,
        float flexibleHeight = 0f)
    {
        LayoutElement le = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
        if (preferredWidth >= 0f) le.preferredWidth = preferredWidth;
        if (preferredHeight >= 0f) le.preferredHeight = preferredHeight;
        if (minWidth >= 0f) le.minWidth = minWidth;
        if (minHeight >= 0f) le.minHeight = minHeight;
        le.flexibleWidth = Mathf.Max(0f, flexibleWidth);
        le.flexibleHeight = Mathf.Max(0f, flexibleHeight);
        return le;
    }

    /// <summary>
    /// Creates an authentic 1px antique-gold outlined button with strict fixed dimensions (flexibleWidth=0, flexibleHeight=0).
    /// Matches 《不问凡尘》's native 检查连接 / 恢复默认 / 应用 buttons.
    /// </summary>
    public sealed class PillSwitchHandle
    {
        public Button Button { get; init; } = null!;
        public Image OuterImg { get; init; } = null!;
        public Image InnerImg { get; init; } = null!;
        public RectTransform KnobRt { get; init; } = null!;
        public Image KnobImg { get; init; } = null!;

        public void SetState(bool isOn, bool isPendingRestart = false, bool animate = true)
        {
            UpdatePillSwitchVisual(OuterImg, InnerImg, KnobRt, KnobImg, isOn, isPendingRestart, animate);
        }
    }

    public static (Button Btn, Image Border, Image Fill, TextMeshProUGUI Label) CreateOutlinedButton(
        string name,
        Transform parent,
        string text,
        float width,
        float height = 34f,
        bool primaryGold = false,
        bool activeState = false,
        float fontSize = InkGoldTheme.FontBadge,
        Action? onClick = null,
        bool isOverlayWidget = false)
    {
        Color fillCol = primaryGold
            ? InkGoldTheme.BtnPrimaryFill
            : (activeState ? InkGoldTheme.CardSelected : InkGoldTheme.BtnNormalFill);
        Color hoverCol = primaryGold ? InkGoldTheme.BtnPrimaryHover : InkGoldTheme.BtnHoverFill;
        Color borderCol = primaryGold
            ? InkGoldTheme.BtnPrimaryBorder
            : (activeState ? InkGoldTheme.CardBorderGold : InkGoldTheme.BtnBorder);
        Color hoverBorderCol = primaryGold ? InkGoldTheme.TextGold : InkGoldTheme.CardBorderGold;
        Color textCol = primaryGold
            ? InkGoldTheme.BtnPrimaryText
            : (activeState ? InkGoldTheme.TextGold : InkGoldTheme.TextPrimary);

        var (root, border, fill) = CreateFramedBox(name, parent, fillCol, borderCol, borderThickness: 1f, raycastTarget: true, rounded: true);
        SetLayout(root.gameObject, preferredWidth: width, minWidth: width, preferredHeight: height, minHeight: height, flexibleWidth: 0f, flexibleHeight: 0f);

        fill.raycastTarget = true;
        Button btn = root.gameObject.AddComponent<Button>();
        btn.targetGraphic = fill;
        btn.transition = Selectable.Transition.None;
        btn.navigation = new Navigation { mode = Navigation.Mode.None };

        UiMotionKit.RegisterInteractive(
            root,
            border,
            fill,
            normalBorder: borderCol,
            hoverBorder: hoverBorderCol,
            normalFill: fillCol,
            hoverFill: hoverCol,
            pressScale: 0.97f,
            buttonRef: btn,
            isOverlayWidget: isOverlayWidget,
            isSelected: activeState);

        TextMeshProUGUI label = CreateText(
            "Label",
            fill.transform,
            text,
            fontSize,
            textCol,
            TextAlignmentOptions.Center,
            bold: primaryGold || activeState);
        StretchFull(label.rectTransform, left: 8f, bottom: 2f, right: 8f, top: 2f);

        if (onClick != null)
        {
            Action wrappedClick = () =>
            {
                NativeGameBridgeService.PlayNativeUiClickSfx();
                onClick();
            };
            btn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(wrappedClick));
        }

        return (btn, border, fill, label);
    }

    public static void UpdatePillSwitchVisual(
        Image outerImg,
        Image innerImg,
        RectTransform knobRt,
        Image knobImg,
        bool isOn,
        bool isPendingRestart = false,
        bool animate = false)
    {
        const float knobSize = 18f;
        Color borderTarget = isOn
            ? InkGoldTheme.SwitchBorderOn
            : (isPendingRestart ? InkGoldTheme.AmberBorder : InkGoldTheme.SwitchBorderOff);
        Color trackTarget = isOn ? InkGoldTheme.SwitchTrackOn : InkGoldTheme.SwitchTrackOff;
        Color knobTarget = isOn ? InkGoldTheme.SwitchKnobOn : InkGoldTheme.SwitchKnobOff;
        float targetX = isOn ? 37f : 13f;

        // Always keep fixed left-middle anchor (0, 0.5) so AnchoredPosX slides cleanly between 13 and 37
        knobRt.anchorMin = new Vector2(0f, 0.5f);
        knobRt.anchorMax = new Vector2(0f, 0.5f);
        knobRt.pivot = new Vector2(0.5f, 0.5f);
        knobRt.sizeDelta = new Vector2(knobSize, knobSize);

        if (animate)
        {
            UiMotionKit.TweenAnchoredXSpring(knobRt, targetX, omega: 34f);
            UiMotionKit.TweenColorExp(outerImg, borderTarget, lambda: 26f);
            UiMotionKit.TweenColorExp(innerImg, trackTarget, lambda: 26f);
            UiMotionKit.TweenColorExp(knobImg, knobTarget, lambda: 26f);
        }
        else
        {
            outerImg.color = borderTarget;
            innerImg.color = trackTarget;
            knobImg.color = knobTarget;
            knobRt.anchoredPosition = new Vector2(targetX, 0f);
        }
    }

    /// <summary>
    /// Procedural high-contrast Jade-Emerald Pill Toggle Switch (50x26 track + 18x18 sliding circular knob).
    /// </summary>
    public static Button CreatePillSwitch(
        string name,
        Transform parent,
        bool isOn,
        bool isPendingRestart = false,
        Action? onToggle = null)
    {
        return CreatePillSwitchWithHandle(name, parent, isOn, isPendingRestart, onToggle).Button;
    }

    public static PillSwitchHandle CreatePillSwitchWithHandle(
        string name,
        Transform parent,
        bool isOn,
        bool isPendingRestart = false,
        Action? onToggle = null)
    {
        const float trackW = 50f;
        const float trackH = 26f;

        RectTransform outerRt = CreateRect(name, parent);
        SetLayout(outerRt.gameObject, preferredWidth: trackW, minWidth: trackW, preferredHeight: trackH, minHeight: trackH, flexibleWidth: 0f, flexibleHeight: 0f);

        Image outerImg = outerRt.gameObject.AddComponent<Image>();
        outerImg.sprite = GetPillSprite();
        outerImg.type = Image.Type.Sliced;
        outerImg.raycastTarget = true;

        RectTransform innerRt = CreateRect("TrackFill", outerRt);
        StretchFull(innerRt, 1.5f, 1.5f, 1.5f, 1.5f);
        Image innerImg = innerRt.gameObject.AddComponent<Image>();
        innerImg.sprite = GetPillSprite();
        innerImg.type = Image.Type.Sliced;
        innerImg.raycastTarget = false;

        RectTransform knobRt = CreateRect("Knob", outerRt);
        Image knobImg = knobRt.gameObject.AddComponent<Image>();
        knobImg.sprite = GetCircleSprite();
        knobImg.raycastTarget = false;

        UpdatePillSwitchVisual(outerImg, innerImg, knobRt, knobImg, isOn, isPendingRestart, animate: false);

        Button btn = outerRt.gameObject.AddComponent<Button>();
        btn.targetGraphic = outerImg;
        btn.transition = Selectable.Transition.None;
        btn.navigation = new Navigation { mode = Navigation.Mode.None };

        if (onToggle != null)
        {
            Action wrappedToggle = () =>
            {
                NativeGameBridgeService.PlayNativeUiClickSfx();
                onToggle();
            };
            btn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(wrappedToggle));
        }

        return new PillSwitchHandle
        {
            Button = btn,
            OuterImg = outerImg,
            InnerImg = innerImg,
            KnobRt = knobRt,
            KnobImg = knobImg,
        };
    }

    /// <summary>
    /// Creates a crisp fixed-height 1px-bordered badge with optional procedural circle dot (zero Unicode symbols).
    /// </summary>
    public static RectTransform CreateBadge(
        string name,
        Transform parent,
        string text,
        Color fillColor,
        Color borderColor,
        Color textColor,
        float width = 88f,
        float height = 24f,
        bool withDot = false)
    {
        var (root, _, fill) = CreateFramedBox(name, parent, fillColor, borderColor, borderThickness: 1f, raycastTarget: false, rounded: true);
        SetLayout(root.gameObject, preferredWidth: width, minWidth: width, preferredHeight: height, minHeight: height, flexibleWidth: 0f, flexibleHeight: 0f);

        if (withDot)
        {
            AddHLayout(fill.gameObject, spacing: 5f, padLeft: 7, padRight: 6, padTop: 1, padBottom: 1, childAlignment: TextAnchor.MiddleCenter);
            CreateStatusDot("Dot", fill.transform, textColor, diameter: 7f);
            TextMeshProUGUI lbl = CreateText("Text", fill.transform, text, InkGoldTheme.FontBadge, textColor, TextAlignmentOptions.MidlineLeft, bold: false);
            SetLayout(lbl.gameObject, flexibleWidth: 1f, preferredHeight: height - 4f);
        }
        else
        {
            TextMeshProUGUI lbl = CreateText("Text", fill.transform, text, InkGoldTheme.FontBadge, textColor, TextAlignmentOptions.Center, bold: false);
            StretchFull(lbl.rectTransform, left: 6f, bottom: 1f, right: 6f, top: 1f);
        }

        return root;
    }

    public static (ScrollRect Scroll, RectTransform Content) CreateVerticalScrollView(
        string name,
        Transform parent,
        float spacing = 8f,
        int padLeft = 4,
        int padRight = 8,
        int padTop = 4,
        int padBottom = 8)
    {
        RectTransform rootRt = CreateRect(name, parent);
        SetLayout(rootRt.gameObject, minHeight: 200f, preferredHeight: 240f, flexibleWidth: 1f, flexibleHeight: 1f);

        Image rootImg = rootRt.gameObject.AddComponent<Image>();
        rootImg.sprite = GetWhiteSprite();
        rootImg.color = new Color(0f, 0f, 0f, 0.005f);
        rootImg.raycastTarget = true;

        ScrollRect scroll = rootRt.gameObject.AddComponent<ScrollRect>();
        scroll.horizontal = false;
        scroll.vertical = true;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 0f;
        scroll.inertia = true;
        scroll.decelerationRate = 0.12f;

        RectTransform viewportRt = CreateRect("Viewport", rootRt);
        StretchFull(viewportRt, left: 0f, bottom: 0f, right: 10f, top: 0f);
        viewportRt.gameObject.AddComponent<RectMask2D>();
        Image vpImg = viewportRt.gameObject.AddComponent<Image>();
        vpImg.sprite = GetWhiteSprite();
        vpImg.color = new Color(0f, 0f, 0f, 0.005f);
        vpImg.raycastTarget = true;

        RectTransform contentRt = CreateRect("Content", viewportRt);
        contentRt.anchorMin = new Vector2(0f, 1f);
        contentRt.anchorMax = new Vector2(1f, 1f);
        contentRt.pivot = new Vector2(0.5f, 1f);
        contentRt.anchoredPosition = Vector2.zero;
        contentRt.sizeDelta = Vector2.zero;

        AddVLayout(contentRt.gameObject, spacing: spacing, padLeft: padLeft, padRight: padRight, padTop: padTop, padBottom: padBottom, expandWidth: true, expandHeight: false);
        ContentSizeFitter fitter = contentRt.gameObject.AddComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        // 6px antique-gold thin vertical Scrollbar with idle fade CanvasGroup
        RectTransform sbRoot = CreateRect("VScrollbar", rootRt);
        sbRoot.anchorMin = new Vector2(1f, 0f);
        sbRoot.anchorMax = new Vector2(1f, 1f);
        sbRoot.pivot = new Vector2(1f, 0.5f);
        sbRoot.anchoredPosition = new Vector2(-2f, 0f);
        sbRoot.sizeDelta = new Vector2(6f, -8f);
        CanvasGroup sbCg = sbRoot.gameObject.AddComponent<CanvasGroup>();
        sbCg.alpha = 0.18f;

        Image sbTrack = sbRoot.gameObject.AddComponent<Image>();
        sbTrack.sprite = GetPillSprite();
        sbTrack.type = Image.Type.Sliced;
        sbTrack.color = new Color(0.08f, 0.07f, 0.06f, 0.45f);
        sbTrack.raycastTarget = true;

        RectTransform slidingArea = CreateRect("SlidingArea", sbRoot);
        StretchFull(slidingArea, 0f, 2f, 0f, 2f);

        RectTransform handleRt = CreateRect("Handle", slidingArea);
        StretchFull(handleRt);
        Image handleImg = handleRt.gameObject.AddComponent<Image>();
        handleImg.sprite = GetPillSprite();
        handleImg.type = Image.Type.Sliced;
        handleImg.color = InkGoldTheme.CardBorderGold;
        handleImg.raycastTarget = true;

        Scrollbar sb = sbRoot.gameObject.AddComponent<Scrollbar>();
        sb.handleRect = handleRt;
        sb.targetGraphic = handleImg;
        sb.direction = Scrollbar.Direction.BottomToTop;
        sb.transition = Selectable.Transition.None;
        sb.navigation = new Navigation { mode = Navigation.Mode.None };

        scroll.viewport = viewportRt;
        scroll.content = contentRt;
        scroll.verticalScrollbar = sb;
        scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;

        UiMotionKit.RegisterScrollRect(scroll, viewportRt, contentRt, sbCg, sbRoot);
        return (scroll, contentRt);
    }

    public static (RectTransform Root, TMP_InputField Input) CreateFramedInputField(
        string name,
        Transform parent,
        string initialValue,
        string placeholderText,
        float width,
        float height = 34f,
        bool flexibleWidth = false,
        Action<string>? onValueChanged = null)
    {
        var (root, _, fill) = CreateFramedBox(name, parent, InkGoldTheme.InputFill, InkGoldTheme.InputBorder, borderThickness: 1f, raycastTarget: true, rounded: true);
        SetLayout(
            root.gameObject,
            preferredWidth: width,
            minWidth: Mathf.Min(120f, width),
            preferredHeight: height,
            minHeight: height,
            flexibleWidth: flexibleWidth ? 1f : 0f,
            flexibleHeight: 0f);

        fill.raycastTarget = true;

        RectTransform textArea = CreateRect("TextArea", fill.transform);
        StretchFull(textArea, left: 10f, bottom: 3f, right: 10f, top: 3f);
        textArea.gameObject.AddComponent<RectMask2D>();

        TextMeshProUGUI placeholder = CreateText(
            "Placeholder",
            textArea,
            placeholderText,
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextMuted,
            TextAlignmentOptions.MidlineLeft);
        StretchFull(placeholder.rectTransform);

        TextMeshProUGUI textComp = CreateText(
            "Text",
            textArea,
            initialValue,
            InkGoldTheme.FontBadge,
            InkGoldTheme.TextPrimary,
            TextAlignmentOptions.MidlineLeft);
        StretchFull(textComp.rectTransform);

        TMP_InputField input = root.gameObject.AddComponent<TMP_InputField>();
        input.targetGraphic = fill;
        input.textViewport = textArea;
        input.textComponent = textComp;
        input.placeholder = placeholder;
        input.fontAsset = ResolveChineseTmpFont();
        input.pointSize = InkGoldTheme.FontBadge;
        input.text = initialValue;
        input.caretColor = InkGoldTheme.TextGold;
        input.customCaretColor = true;
        input.selectionColor = new Color(0.78f, 0.64f, 0.39f, 0.28f);

        if (onValueChanged != null)
        {
            input.onValueChanged.AddListener(DelegateSupport.ConvertDelegate<UnityAction<string>>(onValueChanged));
        }

        return (root, input);
    }

    public static RectTransform CreateStarRatingRow(
        string name,
        Transform parent,
        int starRating,
        float starSize = 14f,
        string? fallbackText = null)
    {
        if (starRating <= 0)
        {
            string display = string.IsNullOrWhiteSpace(fallbackText) ? "暂无评价" : fallbackText!;
            TextMeshProUGUI noRate = CreateText(name, parent, display, InkGoldTheme.FontBadge, InkGoldTheme.TextMuted);
            SetLayout(noRate.gameObject, preferredWidth: 84f, minWidth: 74f, preferredHeight: 20f, minHeight: 20f, flexibleWidth: 0f, flexibleHeight: 0f);
            return noRate.rectTransform;
        }

        int clamped = Mathf.Clamp(starRating, 1, 5);
        float totalW = 5 * starSize + 4 * 2f;
        RectTransform row = CreateRect(name, parent);
        SetLayout(row.gameObject, preferredWidth: totalW, minWidth: totalW, preferredHeight: starSize + 2f, minHeight: starSize + 2f, flexibleWidth: 0f, flexibleHeight: 0f);
        AddHLayout(row.gameObject, spacing: 2f, childAlignment: TextAnchor.MiddleLeft);

        Sprite starSpr = GetStarSprite();
        for (int i = 0; i < 5; i++)
        {
            RectTransform srt = CreateRect($"Star_{i + 1}", row);
            SetLayout(srt.gameObject, preferredWidth: starSize, minWidth: starSize, preferredHeight: starSize, minHeight: starSize, flexibleWidth: 0f, flexibleHeight: 0f);
            Image img = srt.gameObject.AddComponent<Image>();
            img.sprite = starSpr;
            img.color = i < clamped ? InkGoldTheme.TextGold : InkGoldTheme.StarInactive;
            img.raycastTarget = false;
        }

        return row;
    }

    public static (RectTransform Root, Image BarFill, TextMeshProUGUI Label) CreateProgressBar(
        string name,
        Transform parent,
        float progress01,
        string labelText,
        float width = 122f,
        float height = 24f)
    {
        var (root, _, trackFill) = CreateFramedBox(
            name,
            parent,
            InkGoldTheme.InputFill,
            InkGoldTheme.BtnBorder,
            borderThickness: 1f,
            raycastTarget: false,
            rounded: true);
        SetLayout(root.gameObject, preferredWidth: width, minWidth: width, preferredHeight: height, minHeight: height, flexibleWidth: 0f, flexibleHeight: 0f);

        Image bar = CreatePanel("ProgressFill", trackFill.transform, InkGoldTheme.ProgressFillGold, raycastTarget: false);
        RectTransform brt = bar.rectTransform;
        brt.anchorMin = Vector2.zero;
        brt.anchorMax = new Vector2(Mathf.Clamp01(progress01), 1f);
        brt.offsetMin = Vector2.zero;
        brt.offsetMax = Vector2.zero;

        TextMeshProUGUI lbl = CreateText(
            "ProgressText",
            trackFill.transform,
            labelText,
            InkGoldTheme.FontBadge,
            InkGoldTheme.BtnPrimaryText,
            TextAlignmentOptions.Center,
            bold: true);
        StretchFull(lbl.rectTransform, 4f, 1f, 4f, 1f);

        return (root, bar, lbl);
    }

    /// <summary>
    /// Native 《不问凡尘》 Settings-style Left Sidebar Navigation Button:
    /// 156x44 warm obsidian #1C1915, active #2C2418 with 1px #B89658 antique-gold border + 3px left gold accent bar.
    /// </summary>
    public static Button CreateSidebarNavButton(
        string name,
        Transform parent,
        string labelText,
        string? countText,
        bool isActive,
        bool highlightWarning,
        Action onClick)
    {
        Color fillCol = isActive ? InkGoldTheme.TabActiveFill : InkGoldTheme.TabInactiveFill;
        Color borderCol = isActive ? InkGoldTheme.TabActiveBorder : InkGoldTheme.CardBorderSubtle;

        var (root, border, fill) = CreateFramedBox(name, parent, fillCol, borderCol, borderThickness: 1f, raycastTarget: true, rounded: true);
        SetLayout(root.gameObject, preferredWidth: 156f, minWidth: 156f, preferredHeight: 44f, minHeight: 44f, flexibleWidth: 0f, flexibleHeight: 0f);

        fill.raycastTarget = true;
        Button btn = root.gameObject.AddComponent<Button>();
        btn.targetGraphic = fill;
        btn.transition = Selectable.Transition.None;
        btn.navigation = new Navigation { mode = Navigation.Mode.None };

        UiMotionKit.RegisterInteractive(
            root,
            border,
            fill,
            normalBorder: borderCol,
            hoverBorder: InkGoldTheme.CardBorderGold,
            normalFill: fillCol,
            hoverFill: isActive ? InkGoldTheme.TabActiveFill : InkGoldTheme.CardHover,
            pressScale: 0.97f,
            buttonRef: btn,
            isSelected: isActive);

        if (isActive)
        {
            Image leftBar = CreatePanel("LeftGoldBar", fill.transform, InkGoldTheme.TabIndicatorGold, raycastTarget: false);
            RectTransform barRt = leftBar.rectTransform;
            barRt.anchorMin = new Vector2(0f, 0.14f);
            barRt.anchorMax = new Vector2(0f, 0.86f);
            barRt.pivot = new Vector2(0f, 0.5f);
            barRt.anchoredPosition = new Vector2(1f, 0f);
            barRt.sizeDelta = new Vector2(3f, 0f);
        }

        RectTransform contentRow = CreateRect("ContentRow", fill.transform);
        StretchFull(contentRow, left: 12f, bottom: 4f, right: 8f, top: 4f);
        AddHLayout(contentRow.gameObject, spacing: 4f, childAlignment: TextAnchor.MiddleLeft);

        TextMeshProUGUI lbl = CreateText(
            "Label",
            contentRow,
            labelText,
            InkGoldTheme.FontTab,
            isActive ? InkGoldTheme.TextBright : InkGoldTheme.TextSecondary,
            TextAlignmentOptions.MidlineLeft,
            bold: isActive);
        SetLayout(lbl.gameObject, preferredHeight: 32f, flexibleWidth: 1f, flexibleHeight: 0f);

        if (!string.IsNullOrEmpty(countText))
        {
            Color badgeFill = highlightWarning ? InkGoldTheme.RoseFill : (isActive ? InkGoldTheme.BronzeTagFill : InkGoldTheme.BtnMutedFill);
            Color badgeBorder = highlightWarning ? InkGoldTheme.RoseBorder : (isActive ? InkGoldTheme.BronzeTagBorder : InkGoldTheme.BtnMutedBorder);
            Color badgeTxt = highlightWarning ? InkGoldTheme.RoseText : (isActive ? InkGoldTheme.TextGold : InkGoldTheme.TextMuted);
            CreateBadge("CountPill", contentRow, countText!, badgeFill, badgeBorder, badgeTxt, width: 36f, height: 21f);
        }

        Action wrappedNavClick = () =>
        {
            NativeGameBridgeService.PlayNativeUiClickSfx();
            onClick();
        };
        btn.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(wrappedNavClick));
        return btn;
    }

    public static void ClearChildren(Transform? parent)
    {
        if (parent == null)
        {
            return;
        }
        for (int i = parent.childCount - 1; i >= 0; i--)
        {
            Transform child = parent.GetChild(i);
            if (child != null)
            {
                child.SetParent(null, false);
                UnityEngine.Object.Destroy(child.gameObject);
            }
        }
    }
}
