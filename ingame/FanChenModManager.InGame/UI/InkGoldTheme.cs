using UnityEngine;

namespace FanChenModManager.InGame.UI;

/// <summary>
/// Authentic Warm Obsidian &amp; Antique Bronze-Gold design tokens matched directly to
/// 《不问凡尘》's native Settings UI. Zero cold navy blues, zero neon blocks, all font sizes &gt;= 15px.
/// </summary>
public static class InkGoldTheme
{
    // Backdrop & modal surfaces (matched to native Settings UI #14120F + #635239 border)
    public static readonly Color BackdropVeil = new(0.031f, 0.027f, 0.024f, 0.84f);
    public static readonly Color ModalBorder = new(0.388f, 0.322f, 0.224f, 0.94f);      // #635239
    public static readonly Color ModalSurface = new(0.078f, 0.071f, 0.059f, 0.97f);     // #14120F
    public static readonly Color ChromeBarSurface = new(0.094f, 0.082f, 0.071f, 1.00f); // #181512
    public static readonly Color TabStripSurface = new(0.086f, 0.075f, 0.063f, 1.00f);  // #161310
    public static readonly Color SubPanelSurface = new(0.090f, 0.078f, 0.065f, 0.98f);  // #171410
    public static readonly Color DividerLine = new(0.255f, 0.212f, 0.149f, 0.85f);      // #413626

    // Row & Card fills + 1px borders
    public static readonly Color CardNormal = new(0.110f, 0.098f, 0.082f, 0.96f);       // #1C1915
    public static readonly Color CardHover = new(0.145f, 0.125f, 0.102f, 0.98f);        // #25201A
    public static readonly Color CardSelected = new(0.169f, 0.141f, 0.098f, 1.00f);     // #2B2419
    public static readonly Color CardBorderSubtle = new(0.235f, 0.196f, 0.141f, 0.90f); // #3C3224
    public static readonly Color CardBorderGold = new(0.651f, 0.537f, 0.345f, 0.96f);   // #A68958

    // Input fields (matched to native OpenAI API input boxes)
    public static readonly Color InputFill = new(0.071f, 0.063f, 0.051f, 1.00f);        // #12100D
    public static readonly Color InputBorder = new(0.298f, 0.247f, 0.176f, 0.95f);      // #4C3F2D

    // Outlined Antique Buttons (matched to native 检查连接 / 恢复默认 / 应用)
    public static readonly Color BtnNormalFill = new(0.141f, 0.122f, 0.094f, 1.00f);    // #241F18
    public static readonly Color BtnHoverFill = new(0.196f, 0.169f, 0.129f, 1.00f);     // #322B21
    public static readonly Color BtnBorder = new(0.459f, 0.380f, 0.259f, 0.95f);        // #756142

    public static readonly Color BtnPrimaryFill = new(0.278f, 0.220f, 0.122f, 1.00f);   // #47381F
    public static readonly Color BtnPrimaryHover = new(0.349f, 0.275f, 0.153f, 1.00f);  // #594627
    public static readonly Color BtnPrimaryBorder = new(0.784f, 0.643f, 0.392f, 1.00f); // #C8A464
    public static readonly Color BtnPrimaryText = new(1.000f, 0.953f, 0.855f, 1.00f);   // #FFF3DA

    public static readonly Color BtnMutedFill = new(0.118f, 0.102f, 0.082f, 0.90f);     // #1E1A15
    public static readonly Color BtnMutedBorder = new(0.275f, 0.231f, 0.169f, 0.80f);   // #463B2B

    // Tabs
    public static readonly Color TabActiveFill = new(0.173f, 0.141f, 0.094f, 1.00f);    // #2C2418
    public static readonly Color TabInactiveFill = new(0.110f, 0.098f, 0.082f, 0.88f);  // #1C1915
    public static readonly Color TabActiveBorder = new(0.722f, 0.588f, 0.345f, 1.00f);  // #B89658
    public static readonly Color TabIndicatorGold = new(0.835f, 0.702f, 0.459f, 1.00f); // #D5B375
    public static readonly Color StarInactive = new(0.290f, 0.259f, 0.212f, 0.95f);     // #4A4236
    public static readonly Color ProgressFillGold = new(0.620f, 0.490f, 0.259f, 1.00f); // #9E7D42

    // High-contrast Jade-Emerald ON / Recessed Charcoal OFF Pill Switch
    public static readonly Color SwitchTrackOn = new(0.122f, 0.478f, 0.310f, 1.00f);    // #1F7A4F
    public static readonly Color SwitchTrackOff = new(0.090f, 0.082f, 0.071f, 1.00f);   // #171512
    public static readonly Color SwitchBorderOn = new(0.322f, 0.769f, 0.549f, 1.00f);   // #52C48C
    public static readonly Color SwitchBorderOff = new(0.271f, 0.243f, 0.208f, 0.96f);  // #453E35
    public static readonly Color SwitchKnobOn = new(0.980f, 0.969f, 0.941f, 1.00f);     // #FAF7F0
    public static readonly Color SwitchKnobOff = new(0.471f, 0.439f, 0.384f, 1.00f);    // #787062

    // Typography
    public static readonly Color TextPrimary = new(0.925f, 0.882f, 0.800f, 1.00f);      // #ECE1CC
    public static readonly Color TextBright = new(0.965f, 0.925f, 0.843f, 1.00f);       // #F6ECD7
    public static readonly Color TextSecondary = new(0.667f, 0.620f, 0.549f, 1.00f);    // #AA9E8C
    public static readonly Color TextMuted = new(0.478f, 0.439f, 0.380f, 1.00f);        // #7A7061
    public static readonly Color TextGold = new(0.835f, 0.702f, 0.459f, 1.00f);         // #D5B375

    // Tasteful low-saturation semantic badges
    public static readonly Color JadeFill = new(0.090f, 0.145f, 0.114f, 0.96f);
    public static readonly Color JadeBorder = new(0.243f, 0.431f, 0.314f, 0.92f);
    public static readonly Color JadeText = new(0.549f, 0.855f, 0.659f, 1.00f);

    public static readonly Color AmberFill = new(0.176f, 0.133f, 0.071f, 0.96f);
    public static readonly Color AmberBorder = new(0.549f, 0.416f, 0.196f, 0.94f);
    public static readonly Color AmberText = new(0.922f, 0.753f, 0.427f, 1.00f);

    public static readonly Color RoseFill = new(0.184f, 0.094f, 0.094f, 0.96f);
    public static readonly Color RoseBorder = new(0.541f, 0.235f, 0.235f, 0.94f);
    public static readonly Color RoseText = new(0.941f, 0.573f, 0.573f, 1.00f);

    public static readonly Color BronzeTagFill = new(0.137f, 0.118f, 0.090f, 0.96f);
    public static readonly Color BronzeTagBorder = new(0.420f, 0.353f, 0.247f, 0.90f);
    public static readonly Color BronzeTagText = new(0.847f, 0.765f, 0.620f, 1.00f);

    public static readonly Color CeladonTagFill = new(0.094f, 0.133f, 0.125f, 0.96f);
    public static readonly Color CeladonTagBorder = new(0.263f, 0.400f, 0.361f, 0.90f);
    public static readonly Color CeladonTagText = new(0.620f, 0.839f, 0.776f, 1.00f);

    // 1920x1080 reference font sizes (strictly >= 15px everywhere)
    public const float FontModalTitle = 22f;
    public const float FontSectionTitle = 18f;
    public const float FontCardTitle = 17f;
    public const float FontTab = 16f;
    public const float FontBody = 15.5f;
    public const float FontBadge = 15f;
}
