using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Game.Hud;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Editor.Hud;

/// <summary>Visual states for <see cref="EditorHudStyle.MakeButtonBox"/>.</summary>
public enum EditorButtonVisualState
{
    Normal,
    Hover,
    Pressed,
    Active,
    ActiveHover,
    Disabled,
    Primary,
    PrimaryHover,
    PrimaryPressed,
    Blue,
    BlueHover,
    Ghost,
    GhostHover,
    Flat,
    FlatHover,
    TopTab,
    TopTabHover,
    TopTabActive,
    UnderlineTab,
    UnderlineTabHover,
    UnderlineTabActive,
    NavActive,
    NavActiveHover,
}

/// <summary>Horizontal position of a button inside a connected <c>.seg</c> segmented control.</summary>
public enum EditorSegmentPosition
{
    Only,
    First,
    Middle,
    Last,
}

/// <summary>
/// Theme and <see cref="StyleBoxFlat"/> factory for the map editor HUD (backlog H1, <c>mock.css</c>).
///
/// Uses scalable vector Xolonium (<c>xolonium-regular.otf</c>, <c>xolonium-bold.otf</c>) and DejaVu Sans Mono
/// (<c>DejaVuSansMono.ttf</c>) so every pixel size in <c>mock.css</c> (<c>9.5px</c>–<c>17px</c>) renders
/// accurately and scales cleanly with <c>cl_editor_hud_scale</c>.
/// </summary>
public static class EditorHudStyle
{
    public const float MinScale = 0.75f;
    public const float MaxScale = 1.75f;

    public const int BaseBodyFontSize = 13;
    public const int BaseCaptionFontSize = 12;
    public const int BaseSmallFontSize = 11;
    public const int BaseHeaderFontSize = 11;
    public const int BaseTitleFontSize = 16;
    public const int BaseKeyFontSize = 11;
    public const int BaseSmallKeyFontSize = 9;

    private static readonly Dictionary<int, Theme> ThemeCache = new();
    private static readonly Dictionary<(uint ColorRgba, int SizePx), ImageTexture> GrabberCache = new();

    // Cached StringNames for zero-allocation Theme / Control style overrides.
    public static readonly StringName PropPanel = new("panel");
    public static readonly StringName PropNormal = new("normal");
    public static readonly StringName PropHover = new("hover");
    public static readonly StringName PropPressed = new("pressed");
    public static readonly StringName PropDisabled = new("disabled");
    public static readonly StringName PropFocus = new("focus");
    public static readonly StringName PropHoverPressed = new("hover_pressed");
    public static readonly StringName PropReadOnly = new("read_only");
    public static readonly StringName PropFont = new("font");
    public static readonly StringName PropFontSize = new("font_size");
    public static readonly StringName PropFontColor = new("font_color");
    public static readonly StringName PropFontHoverColor = new("font_hover_color");
    public static readonly StringName PropFontPressedColor = new("font_pressed_color");
    public static readonly StringName PropFontFocusColor = new("font_focus_color");
    public static readonly StringName PropFontDisabledColor = new("font_disabled_color");
    public static readonly StringName PropFontPlaceholderColor = new("font_placeholder_color");
    public static readonly StringName PropCaretColor = new("caret_color");
    public static readonly StringName PropSelectionColor = new("selection_color");
    public static readonly StringName PropSeparation = new("separation");
    public static readonly StringName PropMarginLeft = new("margin_left");
    public static readonly StringName PropMarginRight = new("margin_right");
    public static readonly StringName PropMarginTop = new("margin_top");
    public static readonly StringName PropMarginBottom = new("margin_bottom");
    public static readonly StringName PropScroll = new("scroll");
    public static readonly StringName PropGrabber = new("grabber");
    public static readonly StringName PropGrabberHighlight = new("grabber_highlight");
    public static readonly StringName PropGrabberPressed = new("grabber_pressed");
    public static readonly StringName PropSeparator = new("separator");
    public static readonly StringName PropSlider = new("slider");
    public static readonly StringName PropGrabberArea = new("grabber_area");
    public static readonly StringName PropGrabberAreaHighlight = new("grabber_area_highlight");

    private static readonly StringName TypePanelContainer = new("PanelContainer");
    private static readonly StringName TypePanel = new("Panel");
    private static readonly StringName TypeLabel = new("Label");
    private static readonly StringName TypeButton = new("Button");
    private static readonly StringName TypeOptionButton = new("OptionButton");
    private static readonly StringName TypeLineEdit = new("LineEdit");
    private static readonly StringName TypeTextEdit = new("TextEdit");
    private static readonly StringName TypeHSlider = new("HSlider");
    private static readonly StringName TypeCheckButton = new("CheckButton");
    private static readonly StringName TypeCheckBox = new("CheckBox");
    private static readonly StringName TypeTooltipPanel = new("TooltipPanel");
    private static readonly StringName TypeTooltipLabel = new("TooltipLabel");
    private static readonly StringName TypePopupMenu = new("PopupMenu");
    private static readonly StringName TypeVScrollBar = new("VScrollBar");
    private static readonly StringName TypeHScrollBar = new("HScrollBar");
    private static readonly StringName TypeHSeparator = new("HSeparator");
    private static readonly StringName TypeVSeparator = new("VSeparator");

    /// <summary>Primary scalable vector body font (Xolonium regular from <see cref="MenuSkin"/> or HUD fallback).
    /// Uses <see cref="MenuSkin.RawBodyFont"/> rather than <see cref="MenuSkin.BodyFont"/> because the latter
    /// is a fixed-size bitmap font pre-scaled for <see cref="MenuRoot"/>'s 1080p design canvas and would ignore
    /// editor font sizes and blow up 2× in pixel-space viewports like 960×540.</summary>
    public static Font? BodyFont => MenuSkin.RawBodyFont ?? HudPanel.HudFont;

    /// <summary>Scalable vector bold header/keycap font (Xolonium bold from <see cref="MenuSkin"/> or HUD fallback).</summary>
    public static Font? BoldFont => MenuSkin.RawBoldFont ?? HudSkin.BoldFont ?? BodyFont;

    /// <summary>Scalable vector monospace font (DejaVu Sans Mono, matching <c>--mono</c> in <c>mock.css</c>).</summary>
    public static Font? MonoFont => MenuSkin.RawMonoFont ?? BodyFont;

    /// <summary>Clamp a raw <c>cl_editor_hud_scale</c> cvar value to the supported display range.</summary>
    public static float ClampScale(float scale)
        => Formats.Vmap.EditorHudResponsiveLayout.ClampScale(scale);

    /// <summary>Fit <paramref name="scale"/> for narrow/short viewports (e.g. 960×540) without changing 1280×720+.</summary>
    public static float FitScaleForViewport(float scale, Vector2 viewportSize)
        => Formats.Vmap.EditorHudResponsiveLayout.FitScaleForViewport(scale, viewportSize.X, viewportSize.Y);

    /// <summary>Scale a logical pixel metric by <paramref name="scale"/>, rounded to at least 1px.</summary>
    public static int Px(float basePx, float scale = 1f)
        => Math.Max(1, (int)MathF.Round(basePx * ClampScale(scale)));

    /// <summary>Return a cached editor <see cref="Theme"/> for the requested scale and current contrast mode.</summary>
    public static Theme GetTheme(float scale = 1f)
    {
        float clamped = ClampScale(scale);
        int scaleKey = (int)MathF.Round(clamped * 100f);
        int key = (scaleKey << 1) | (EditorHudPalette.HighContrast ? 1 : 0);
        if (ThemeCache.TryGetValue(key, out Theme? cached))
            return cached;

        Theme built = BuildTheme(scaleKey / 100f);
        ThemeCache[key] = built;
        return built;
    }

    /// <summary>Clear cached themes and generated textures (e.g. after a font reload).</summary>
    public static void InvalidateThemeCache()
    {
        ThemeCache.Clear();
        GrabberCache.Clear();
    }

    /// <summary>Build a fresh editor <see cref="Theme"/> at <paramref name="scale"/>.</summary>
    public static Theme BuildTheme(float scale = 1f)
    {
        float s = ClampScale(scale);
        int bodyPx = Px(BaseBodyFontSize, s);
        int captionPx = Px(BaseCaptionFontSize, s);

        var t = new Theme();
        if (BodyFont is { } bodyFont)
            t.DefaultFont = bodyFont;
        t.DefaultFontSize = bodyPx;

        // Panels
        StyleBoxFlat panelBox = MakePanelBox(s);
        t.SetStylebox(PropPanel, TypePanelContainer, panelBox);
        t.SetStylebox(PropPanel, TypePanel, panelBox);

        // Labels
        t.SetColor(PropFontColor, TypeLabel, EditorHudPalette.Text);
        t.SetFontSize(PropFontSize, TypeLabel, bodyPx);

        // Buttons (.btn: 28px height, 3px radius, --fill bg, --line border)
        t.SetStylebox(PropNormal, TypeButton, MakeButtonBox(EditorButtonVisualState.Normal, s, padH: 10f, padV: 4f));
        t.SetStylebox(PropHover, TypeButton, MakeButtonBox(EditorButtonVisualState.Hover, s, padH: 10f, padV: 4f));
        t.SetStylebox(PropPressed, TypeButton, MakeButtonBox(EditorButtonVisualState.Pressed, s, padH: 10f, padV: 4f));
        t.SetStylebox(PropDisabled, TypeButton, MakeButtonBox(EditorButtonVisualState.Disabled, s, padH: 10f, padV: 4f));
        t.SetStylebox(PropFocus, TypeButton, MakeButtonBox(EditorButtonVisualState.Hover, s, padH: 10f, padV: 4f));
        t.SetColor(PropFontColor, TypeButton, EditorHudPalette.Text);
        t.SetColor(PropFontHoverColor, TypeButton, EditorHudPalette.Bright);
        t.SetColor(PropFontPressedColor, TypeButton, EditorHudPalette.Bright);
        t.SetColor(PropFontFocusColor, TypeButton, EditorHudPalette.Bright);
        t.SetColor(PropFontDisabledColor, TypeButton, EditorHudPalette.FaintText);
        t.SetFontSize(PropFontSize, TypeButton, captionPx);

        // OptionButton (.sel: dark --well bg, --line border, 24px height, 3px radius)
        StyleBoxFlat selNormal = MakeWellBox(s, padH: 8f, padV: 3f, borderColor: EditorHudPalette.Border);
        StyleBoxFlat selHover = MakeWellBox(s, padH: 8f, padV: 3f, borderColor: EditorHudPalette.BorderBright);
        StyleBoxFlat selPressed = MakeWellBox(s, padH: 8f, padV: 3f, borderColor: EditorHudPalette.InfoBorder);
        t.SetStylebox(PropNormal, TypeOptionButton, selNormal);
        t.SetStylebox(PropHover, TypeOptionButton, selHover);
        t.SetStylebox(PropPressed, TypeOptionButton, selPressed);
        t.SetStylebox(PropDisabled, TypeOptionButton, MakeButtonBox(EditorButtonVisualState.Disabled, s, padH: 8f, padV: 3f));
        t.SetStylebox(PropFocus, TypeOptionButton, selHover);
        t.SetColor(PropFontColor, TypeOptionButton, EditorHudPalette.Text);
        t.SetColor(PropFontHoverColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontPressedColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontFocusColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontDisabledColor, TypeOptionButton, EditorHudPalette.FaintText);
        t.SetFontSize(PropFontSize, TypeOptionButton, captionPx);

        // LineEdit & TextEdit (.search / .num: dark --well bg, --line border, --info-line focus)
        StyleBoxFlat inputNormal = MakeInputBox(focused: false, s);
        StyleBoxFlat inputFocus = MakeInputBox(focused: true, s);
        foreach (StringName inputType in new[] { TypeLineEdit, TypeTextEdit })
        {
            t.SetStylebox(PropNormal, inputType, inputNormal);
            t.SetStylebox(PropFocus, inputType, inputFocus);
            t.SetStylebox(PropReadOnly, inputType, inputNormal);
            t.SetColor(PropFontColor, inputType, EditorHudPalette.Text);
            t.SetColor(PropFontPlaceholderColor, inputType, EditorHudPalette.FaintText);
            t.SetColor(PropCaretColor, inputType, EditorHudPalette.Bright);
            t.SetColor(PropSelectionColor, inputType, EditorHudPalette.InfoSoft);
            t.SetFontSize(PropFontSize, inputType, captionPx);
        }

        // HSlider (.slider: 6px rounded track, orange fill, 14px circular white thumb with 2px orange ring)
        int halfTrack = Math.Max(2, Px(3, s));
        var sliderTrack = new StyleBoxFlat
        {
            BgColor = new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.22f),
            ContentMarginTop = halfTrack,
            ContentMarginBottom = halfTrack,
            AntiAliasing = true,
        };
        sliderTrack.SetCornerRadiusAll(halfTrack);

        var sliderFill = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Accent,
            ContentMarginTop = halfTrack,
            ContentMarginBottom = halfTrack,
            AntiAliasing = true,
        };
        sliderFill.SetCornerRadiusAll(halfTrack);

        var sliderFillHi = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.AccentBright,
            ContentMarginTop = halfTrack,
            ContentMarginBottom = halfTrack,
            AntiAliasing = true,
        };
        sliderFillHi.SetCornerRadiusAll(halfTrack);

        t.SetStylebox(PropSlider, TypeHSlider, sliderTrack);
        t.SetStylebox(PropGrabberArea, TypeHSlider, sliderFill);
        t.SetStylebox(PropGrabberAreaHighlight, TypeHSlider, sliderFillHi);

        Texture2D grabber = MakeSliderGrabberTexture(EditorHudPalette.Accent, s);
        Texture2D grabberHi = MakeSliderGrabberTexture(EditorHudPalette.AccentBright, s);
        t.SetIcon(PropGrabber, TypeHSlider, grabber);
        t.SetIcon(PropGrabberHighlight, TypeHSlider, grabberHi);

        // CheckButton / CheckBox
        var checkEmpty = new StyleBoxEmpty
        {
            ContentMarginLeft = Px(2, s),
            ContentMarginRight = Px(2, s),
            ContentMarginTop = Px(2, s),
            ContentMarginBottom = Px(2, s),
        };
        foreach (StringName type in new[] { TypeCheckButton, TypeCheckBox })
        {
            t.SetStylebox(PropNormal, type, checkEmpty);
            t.SetStylebox(PropHover, type, checkEmpty);
            t.SetStylebox(PropPressed, type, checkEmpty);
            t.SetStylebox(PropHoverPressed, type, checkEmpty);
            t.SetStylebox(PropDisabled, type, checkEmpty);
            t.SetStylebox(PropFocus, type, checkEmpty);
            t.SetColor(PropFontColor, type, EditorHudPalette.Text);
            t.SetColor(PropFontHoverColor, type, EditorHudPalette.Bright);
            t.SetColor(PropFontPressedColor, type, EditorHudPalette.Bright);
            t.SetColor(PropFontFocusColor, type, EditorHudPalette.Bright);
            t.SetColor(PropFontDisabledColor, type, EditorHudPalette.FaintText);
            t.SetFontSize(PropFontSize, type, captionPx);
        }

        // Tooltips
        t.SetStylebox(PropPanel, TypeTooltipPanel, MakeTooltipBox(s));
        t.SetColor(PropFontColor, TypeTooltipLabel, EditorHudPalette.Bright);
        t.SetFontSize(PropFontSize, TypeTooltipLabel, captionPx);

        // PopupMenu
        t.SetStylebox(PropPanel, TypePopupMenu, MakePanelBox(s, raised: true, padH: 4f, padV: 4f));
        t.SetStylebox(PropHover, TypePopupMenu, MakeButtonBox(EditorButtonVisualState.Hover, s, padH: 8f, padV: 4f));
        t.SetColor(PropFontColor, TypePopupMenu, EditorHudPalette.Text);
        t.SetColor(PropFontHoverColor, TypePopupMenu, EditorHudPalette.Bright);
        t.SetColor(PropFontDisabledColor, TypePopupMenu, EditorHudPalette.FaintText);
        t.SetFontSize(PropFontSize, TypePopupMenu, captionPx);

        // Slim scrollbars
        StyleBoxFlat scrollTrack = MakeScrollBox(EditorHudPalette.WithAlpha(EditorHudPalette.Well, 0.45f), s, vertical: true);
        StyleBoxFlat scrollGrab = MakeScrollBox(EditorHudPalette.Border, s, vertical: true);
        StyleBoxFlat scrollHover = MakeScrollBox(EditorHudPalette.InfoBorder, s, vertical: true);
        StyleBoxFlat scrollPress = MakeScrollBox(EditorHudPalette.Accent, s, vertical: true);
        t.SetStylebox(PropScroll, TypeVScrollBar, scrollTrack);
        t.SetStylebox(PropGrabber, TypeVScrollBar, scrollGrab);
        t.SetStylebox(PropGrabberHighlight, TypeVScrollBar, scrollHover);
        t.SetStylebox(PropGrabberPressed, TypeVScrollBar, scrollPress);

        StyleBoxFlat hScrollTrack = MakeScrollBox(EditorHudPalette.WithAlpha(EditorHudPalette.Well, 0.45f), s, vertical: false);
        StyleBoxFlat hScrollGrab = MakeScrollBox(EditorHudPalette.Border, s, vertical: false);
        StyleBoxFlat hScrollHover = MakeScrollBox(EditorHudPalette.InfoBorder, s, vertical: false);
        StyleBoxFlat hScrollPress = MakeScrollBox(EditorHudPalette.Accent, s, vertical: false);
        t.SetStylebox(PropScroll, TypeHScrollBar, hScrollTrack);
        t.SetStylebox(PropGrabber, TypeHScrollBar, hScrollGrab);
        t.SetStylebox(PropGrabberHighlight, TypeHScrollBar, hScrollHover);
        t.SetStylebox(PropGrabberPressed, TypeHScrollBar, hScrollPress);

        // Hairline separators (.sep / .vsep: --line-soft)
        var hSep = new StyleBoxLine { Color = EditorHudPalette.BorderSoft, Thickness = 1 };
        var vSep = new StyleBoxLine { Color = EditorHudPalette.BorderSoft, Thickness = 1, Vertical = true };
        t.SetStylebox(PropSeparator, TypeHSeparator, hSep);
        t.SetStylebox(PropSeparator, TypeVSeparator, vSep);

        return t;
    }

    /// <summary>
    /// Dark translucent panel box matching <c>.panel</c> in <c>mock.css</c>
    /// (<c>border-radius: 4px</c>, <c>1px solid var(--line)</c>, soft elevation shadow).
    /// </summary>
    public static StyleBoxFlat MakePanelBox(float scale = 1f, bool raised = false, float padH = 12f, float padV = 10f)
    {
        float s = ClampScale(scale);
        int r = Px(4, s);
        var sb = new StyleBoxFlat
        {
            BgColor = raised ? EditorHudPalette.SurfaceRaised : EditorHudPalette.Surface,
            BorderColor = raised ? EditorHudPalette.BorderBright : EditorHudPalette.Border,
            AntiAliasing = true,
            ContentMarginLeft = padH > 0f ? Px(padH, s) : 0,
            ContentMarginRight = padH > 0f ? Px(padH, s) : 0,
            ContentMarginTop = padV > 0f ? Px(padV, s) : 0,
            ContentMarginBottom = padV > 0f ? Px(padV, s) : 0,
            ShadowColor = new Color(0f, 0f, 0f, raised ? 0.45f : 0.32f),
            ShadowSize = Px(raised ? 14 : 8, s),
            ShadowOffset = new Vector2(0f, Px(raised ? 5 : 3, s)),
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(r);
        return sb;
    }

    /// <summary>Recessed dark well box (<c>--well</c>, <c>1px solid --line-soft</c>, <c>3px</c> radius).</summary>
    public static StyleBoxFlat MakeWellBox(
        float scale = 1f,
        float padH = 7f,
        float padV = 4f,
        Color? borderColor = null)
    {
        float s = ClampScale(scale);
        var sb = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Well,
            BorderColor = borderColor ?? EditorHudPalette.BorderSoft,
            AntiAliasing = true,
            ContentMarginLeft = padH > 0f ? Px(padH, s) : 0,
            ContentMarginRight = padH > 0f ? Px(padH, s) : 0,
            ContentMarginTop = padV > 0f ? Px(padV, s) : 0,
            ContentMarginBottom = padV > 0f ? Px(padV, s) : 0,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(3, s));
        return sb;
    }

    /// <summary>
    /// Flat full-width docked bar stylebox (0 corner radius, 1px hairline border on the viewport-facing edge)
    /// matching <c>.topbar</c> and <c>.status</c> in <c>mock.css</c>.
    /// </summary>
    public static StyleBoxFlat MakeDockedBarBox(bool topEdge, float scale = 1f)
    {
        float s = ClampScale(scale);
        return new StyleBoxFlat
        {
            BgColor = topEdge
                ? new Color(5f / 255f, 10f / 255f, 20f / 255f, 0.90f)
                : new Color(5f / 255f, 10f / 255f, 20f / 255f, 0.92f),
            BorderColor = EditorHudPalette.Border,
            BorderWidthTop = topEdge ? 0 : 1,
            BorderWidthBottom = topEdge ? 1 : 0,
            BorderWidthLeft = 0,
            BorderWidthRight = 0,
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
            AntiAliasing = false,
            ShadowColor = topEdge ? new Color(0f, 0f, 0f, 0.25f) : Colors.Transparent,
            ShadowSize = topEdge ? Px(3, s) : 0,
        };
    }

    /// <summary>
    /// Panel header bar stylebox matching <c>.panel h3</c> in <c>mock.css</c>: subtle integrated top band
    /// with crisp bottom hairline when expanded, never a heavy dark window bar.
    /// </summary>
    public static StyleBoxFlat MakeHeaderBox(float scale = 1f, bool collapsed = false)
    {
        float s = ClampScale(scale);
        int r = Px(4, s);
        var sb = new StyleBoxFlat
        {
            BgColor = new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.04f),
            BorderColor = EditorHudPalette.BorderSoft,
            BorderWidthBottom = collapsed ? 0 : 1,
            CornerRadiusTopLeft = r,
            CornerRadiusTopRight = r,
            CornerRadiusBottomLeft = collapsed ? r : 0,
            CornerRadiusBottomRight = collapsed ? r : 0,
            ContentMarginLeft = Px(12, s),
            ContentMarginRight = Px(8, s),
            ContentMarginTop = Px(7, s),
            ContentMarginBottom = Px(6, s),
            AntiAliasing = true,
        };
        return sb;
    }

    /// <summary>Compact editor button stylebox matching <c>.btn</c>, <c>.btn.primary</c>, <c>.btn.ghost</c>, and tabs.</summary>
    public static StyleBoxFlat MakeButtonBox(
        EditorButtonVisualState state,
        float scale = 1f,
        float padH = 8f,
        float padV = 4f)
    {
        float s = ClampScale(scale);
        int radius = Px(3, s);

        if (state is EditorButtonVisualState.TopTab or EditorButtonVisualState.TopTabHover or EditorButtonVisualState.TopTabActive)
        {
            bool active = state == EditorButtonVisualState.TopTabActive;
            bool hover = state == EditorButtonVisualState.TopTabHover;
            var tab = new StyleBoxFlat
            {
                BgColor = active
                    ? new Color(240f / 255f, 115f / 255f, 28f / 255f, 0.14f)
                    : (hover ? new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.08f) : Colors.Transparent),
                BorderColor = active ? EditorHudPalette.Accent : Colors.Transparent,
                BorderWidthLeft = 0,
                BorderWidthRight = 0,
                BorderWidthTop = 0,
                BorderWidthBottom = active ? Math.Max(2, Px(2, s)) : 0,
                ContentMarginLeft = padH > 0f ? Px(padH, s) : 0,
                ContentMarginRight = padH > 0f ? Px(padH, s) : 0,
                ContentMarginTop = padV > 0f ? Px(padV, s) : 0,
                ContentMarginBottom = padV > 0f ? Px(padV, s) : 0,
                AntiAliasing = false,
            };
            return tab;
        }

        if (state is EditorButtonVisualState.UnderlineTab or EditorButtonVisualState.UnderlineTabHover or EditorButtonVisualState.UnderlineTabActive)
        {
            bool active = state == EditorButtonVisualState.UnderlineTabActive;
            bool hover = state == EditorButtonVisualState.UnderlineTabHover;
            return new StyleBoxFlat
            {
                BgColor = hover ? new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.06f) : Colors.Transparent,
                BorderColor = active ? EditorHudPalette.Accent : Colors.Transparent,
                BorderWidthLeft = 0,
                BorderWidthRight = 0,
                BorderWidthTop = 0,
                BorderWidthBottom = active ? Math.Max(2, Px(2, s)) : 0,
                ContentMarginLeft = padH > 0f ? Px(padH, s) : 0,
                ContentMarginRight = padH > 0f ? Px(padH, s) : 0,
                ContentMarginTop = padV > 0f ? Px(padV, s) : 0,
                ContentMarginBottom = padV > 0f ? Px(padV, s) : 0,
                AntiAliasing = false,
            };
        }

        (Color bg, Color border, int borderW) = state switch
        {
            EditorButtonVisualState.Hover => (EditorHudPalette.ButtonHoverBg, EditorHudPalette.BorderBright, 1),
            EditorButtonVisualState.Pressed => (EditorHudPalette.ButtonPressedBg, EditorHudPalette.InfoBorder, 1),
            EditorButtonVisualState.Active => (EditorHudPalette.AccentSoft, EditorHudPalette.AccentBorder, 1),
            EditorButtonVisualState.ActiveHover => (EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.30f), EditorHudPalette.Accent, 1),
            EditorButtonVisualState.Primary => (EditorHudPalette.Accent, EditorHudPalette.AccentBright, 1),
            EditorButtonVisualState.PrimaryHover => (EditorHudPalette.Accent.Lightened(0.08f), EditorHudPalette.AccentBright, 1),
            EditorButtonVisualState.PrimaryPressed => (EditorHudPalette.Accent.Darkened(0.08f), EditorHudPalette.AccentBright, 1),
            EditorButtonVisualState.Blue => (EditorHudPalette.BlueFill, EditorHudPalette.BlueBorder, 1),
            EditorButtonVisualState.BlueHover => (EditorHudPalette.BlueFill.Lightened(0.10f), EditorHudPalette.BlueBorder, 1),
            EditorButtonVisualState.Ghost => (Colors.Transparent, EditorHudPalette.Border, 1),
            EditorButtonVisualState.GhostHover => (EditorHudPalette.Fill, EditorHudPalette.BorderBright, 1),
            EditorButtonVisualState.Flat => (Colors.Transparent, Colors.Transparent, 1),
            EditorButtonVisualState.FlatHover => (EditorHudPalette.Fill, EditorHudPalette.BorderSoft, 1),
            EditorButtonVisualState.NavActive => (EditorHudPalette.BlueFill, EditorHudPalette.BlueBorder, 1),
            EditorButtonVisualState.NavActiveHover => (EditorHudPalette.BlueFill.Lightened(0.08f), EditorHudPalette.BlueBorder, 1),
            EditorButtonVisualState.Disabled => (EditorHudPalette.WithAlpha(EditorHudPalette.Fill, 0.04f), EditorHudPalette.BorderSoft, 1),
            _ => (EditorHudPalette.ButtonBg, EditorHudPalette.Border, 1),
        };

        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            AntiAliasing = true,
            ContentMarginLeft = padH > 0f ? Px(padH, s) : 0,
            ContentMarginRight = padH > 0f ? Px(padH, s) : 0,
            ContentMarginTop = padV > 0f ? Px(padV, s) : 0,
            ContentMarginBottom = padV > 0f ? Px(padV, s) : 0,
        };
        sb.SetBorderWidthAll(borderW);
        sb.SetCornerRadiusAll(radius);
        return sb;
    }

    /// <summary>Connected segmented-control button box matching <c>.seg &gt; *</c> in <c>mock.css</c>.</summary>
    public static StyleBoxFlat MakeSegmentBox(
        EditorButtonVisualState state,
        EditorSegmentPosition pos,
        float scale = 1f,
        float padH = 0f,
        float padV = 0f)
    {
        StyleBoxFlat sb = MakeButtonBox(state, scale, padH, padV);
        int r = Px(3, ClampScale(scale));
        sb.CornerRadiusTopLeft = pos is EditorSegmentPosition.Only or EditorSegmentPosition.First ? r : 0;
        sb.CornerRadiusBottomLeft = pos is EditorSegmentPosition.Only or EditorSegmentPosition.First ? r : 0;
        sb.CornerRadiusTopRight = pos is EditorSegmentPosition.Only or EditorSegmentPosition.Last ? r : 0;
        sb.CornerRadiusBottomRight = pos is EditorSegmentPosition.Only or EditorSegmentPosition.Last ? r : 0;
        // Avoid doubled inner borders on inactive adjacent segments while letting active segments keep full orange border.
        bool isActive = state is EditorButtonVisualState.Active or EditorButtonVisualState.ActiveHover;
        if (!isActive && pos is EditorSegmentPosition.Middle or EditorSegmentPosition.Last)
            sb.BorderWidthLeft = 0;
        return sb;
    }

    /// <summary>Tactile keycap badge stylebox matching <c>.kbd</c>, <c>.kbd.sm</c>, and <c>.kbd.acc</c> in <c>mock.css</c>.</summary>
    public static StyleBoxFlat MakeKeyCapBox(float scale = 1f, bool unbound = false, bool compact = false, bool accent = false)
    {
        float s = ClampScale(scale);
        Color bg = accent
            ? EditorHudPalette.AccentSoft
            : (unbound ? EditorHudPalette.WithAlpha(EditorHudPalette.KeyBg, 0.08f) : EditorHudPalette.KeyBg);
        Color border = accent
            ? EditorHudPalette.AccentBorder
            : (unbound ? EditorHudPalette.BorderSoft : EditorHudPalette.BorderBright);

        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = Math.Max(2, Px(2, s)),
            ContentMarginLeft = Px(compact ? 3.5f : 5f, s),
            ContentMarginRight = Px(compact ? 3.5f : 5f, s),
            ContentMarginTop = compact ? 0 : Px(1, s),
            ContentMarginBottom = compact ? 0 : Px(1, s),
            AntiAliasing = true,
        };
        sb.SetCornerRadiusAll(Px(compact ? 3 : 4, s));
        return sb;
    }

    /// <summary>
    /// Pill-shaped status chip stylebox matching <c>.chip</c> in <c>mock.css</c>, or borderless inline item
    /// when <paramref name="flat"/> is true (matching <c>.status .item</c>).
    /// </summary>
    public static StyleBoxFlat MakeChipBox(
        Color accent,
        float scale = 1f,
        bool filled = false,
        bool hovered = false,
        bool flat = false)
    {
        float s = ClampScale(scale);
        if (flat)
        {
            var inlineBox = new StyleBoxFlat
            {
                BgColor = hovered ? EditorHudPalette.Fill : Colors.Transparent,
                BorderColor = Colors.Transparent,
                ContentMarginLeft = Px(4, s),
                ContentMarginRight = Px(4, s),
                ContentMarginTop = Px(2, s),
                ContentMarginBottom = Px(2, s),
                AntiAliasing = true,
            };
            inlineBox.SetCornerRadiusAll(Px(3, s));
            return inlineBox;
        }

        Color bg;
        Color border;
        if (filled)
        {
            bg = EditorHudPalette.WithAlpha(accent, hovered ? 0.30f : 0.20f);
            border = EditorHudPalette.WithAlpha(accent, hovered ? 0.98f : 0.85f);
        }
        else if (accent == EditorHudPalette.DimText)
        {
            bg = hovered ? EditorHudPalette.ButtonHoverBg : EditorHudPalette.Fill;
            border = hovered ? EditorHudPalette.BorderBright : EditorHudPalette.Border;
        }
        else
        {
            bg = EditorHudPalette.WithAlpha(accent, hovered ? 0.22f : 0.14f);
            border = EditorHudPalette.WithAlpha(accent, hovered ? 0.90f : 0.65f);
        }

        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = Px(9, s),
            ContentMarginRight = Px(9, s),
            ContentMarginTop = Px(2.5f, s),
            ContentMarginBottom = Px(2.5f, s),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(12, s));
        return sb;
    }

    /// <summary>Elevated tooltip panel box.</summary>
    public static StyleBoxFlat MakeTooltipBox(float scale = 1f)
    {
        float s = ClampScale(scale);
        var sb = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.SurfaceRaised,
            BorderColor = EditorHudPalette.InfoBorder,
            ContentMarginLeft = Px(9, s),
            ContentMarginRight = Px(9, s),
            ContentMarginTop = Px(5, s),
            ContentMarginBottom = Px(5, s),
            ShadowColor = new Color(0f, 0f, 0f, 0.45f),
            ShadowSize = Px(6, s),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(3, s));
        return sb;
    }

    /// <summary>Compact dark recessed input field stylebox matching <c>.num</c> and <c>.search</c> in <c>mock.css</c>.</summary>
    public static StyleBoxFlat MakeInputBox(bool focused, float scale = 1f)
    {
        float s = ClampScale(scale);
        var sb = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Well,
            BorderColor = focused ? EditorHudPalette.InfoBorder : EditorHudPalette.Border,
            ContentMarginLeft = Px(8, s),
            ContentMarginRight = Px(8, s),
            ContentMarginTop = Px(3, s),
            ContentMarginBottom = Px(3, s),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(3, s));
        return sb;
    }

    /// <summary>
    /// Procedural 14px circular white slider thumb with a crisp 2px coloured ring (matching <c>.slider .t b</c>
    /// in <c>mock.css</c>), cached by colour and scaled pixel diameter.
    /// </summary>
    public static ImageTexture MakeSliderGrabberTexture(Color ringColor, float scale = 1f)
    {
        int size = Math.Max(10, Px(14, scale));
        uint rgba = ringColor.ToRgba32();
        if (GrabberCache.TryGetValue((rgba, size), out ImageTexture? cached))
            return cached;

        var img = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float c = (size - 1) * 0.5f;
        float outerR = size * 0.5f - 0.5f;
        float innerR = MathF.Max(2f, outerR - MathF.Max(1.8f, 2f * ClampScale(scale)));

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (d >= outerR + 0.75f)
                {
                    img.SetPixel(x, y, Colors.Transparent);
                }
                else if (d <= innerR - 0.5f)
                {
                    img.SetPixel(x, y, Colors.White);
                }
                else if (d <= innerR + 0.5f)
                {
                    float t = Math.Clamp(d - (innerR - 0.5f), 0f, 1f);
                    img.SetPixel(x, y, Colors.White.Lerp(ringColor, t));
                }
                else
                {
                    float alpha = Math.Clamp((outerR + 0.75f - d) / 1.25f, 0f, 1f);
                    img.SetPixel(x, y, new Color(ringColor.R, ringColor.G, ringColor.B, ringColor.A * alpha));
                }
            }
        }

        var tex = ImageTexture.CreateFromImage(img);
        GrabberCache[(rgba, size)] = tex;
        return tex;
    }

    private static StyleBoxFlat MakeScrollBox(Color color, float scale, bool vertical)
    {
        float s = ClampScale(scale);
        int thickness = Px(6, s);
        var sb = new StyleBoxFlat
        {
            BgColor = color,
            AntiAliasing = true,
            ContentMarginLeft = vertical ? thickness * 0.5f : 0,
            ContentMarginRight = vertical ? thickness * 0.5f : 0,
            ContentMarginTop = vertical ? 0 : thickness * 0.5f,
            ContentMarginBottom = vertical ? 0 : thickness * 0.5f,
        };
        sb.SetCornerRadiusAll(Px(3, s));
        return sb;
    }
}
