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
}

/// <summary>
/// Theme and <see cref="StyleBoxFlat"/> factory for the map editor HUD (backlog H1).
///
/// Builds a compact Godot <see cref="Theme"/> inheriting Xolonium from <see cref="MenuSkin"/> and scaled
/// cleanly by <c>cl_editor_hud_scale</c>. All H2–H10 editor panels consume this theme and its reusable
/// StyleBox helpers so chrome stays visually unified across every rail, bar, inspector, and popover.
/// </summary>
public static class EditorHudStyle
{
    public const float MinScale = 0.75f;
    public const float MaxScale = 1.75f;

    public const int BaseBodyFontSize = 13;
    public const int BaseCaptionFontSize = 12;
    public const int BaseHeaderFontSize = 14;
    public const int BaseKeyFontSize = 11;

    private static readonly Dictionary<int, Theme> ThemeCache = new();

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

    /// <summary>Primary body font (scalable Xolonium regular from <see cref="MenuSkin"/> or HUD fallback).
    /// Uses <see cref="MenuSkin.RawBodyFont"/> rather than <see cref="MenuSkin.BodyFont"/> because the latter
    /// is a fixed-size bitmap font pre-scaled for <see cref="MenuRoot"/>'s 1080p design canvas and would ignore
    /// editor font sizes and blow up 2× in pixel-space viewports like 960×540.</summary>
    public static Font? BodyFont => MenuSkin.RawBodyFont ?? HudPanel.HudFont;

    /// <summary>Bold header/keycap font (scalable Xolonium bold from <see cref="MenuSkin"/> or HUD fallback).</summary>
    public static Font? BoldFont => MenuSkin.RawBoldFont ?? HudSkin.BoldFont ?? BodyFont;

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

    /// <summary>Clear cached themes (for example after a menu skin or font reload).</summary>
    public static void InvalidateThemeCache() => ThemeCache.Clear();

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

        // Buttons
        t.SetStylebox(PropNormal, TypeButton, MakeButtonBox(EditorButtonVisualState.Normal, s));
        t.SetStylebox(PropHover, TypeButton, MakeButtonBox(EditorButtonVisualState.Hover, s));
        t.SetStylebox(PropPressed, TypeButton, MakeButtonBox(EditorButtonVisualState.Pressed, s));
        t.SetStylebox(PropDisabled, TypeButton, MakeButtonBox(EditorButtonVisualState.Disabled, s));
        t.SetStylebox(PropFocus, TypeButton, MakeButtonBox(EditorButtonVisualState.Hover, s));
        t.SetColor(PropFontColor, TypeButton, EditorHudPalette.Text);
        t.SetColor(PropFontHoverColor, TypeButton, EditorHudPalette.Bright);
        t.SetColor(PropFontPressedColor, TypeButton, EditorHudPalette.Bright);
        t.SetColor(PropFontFocusColor, TypeButton, EditorHudPalette.Bright);
        t.SetColor(PropFontDisabledColor, TypeButton, EditorHudPalette.FaintText);
        t.SetFontSize(PropFontSize, TypeButton, bodyPx);

        // OptionButton (matches Button chrome)
        t.SetStylebox(PropNormal, TypeOptionButton, MakeButtonBox(EditorButtonVisualState.Normal, s));
        t.SetStylebox(PropHover, TypeOptionButton, MakeButtonBox(EditorButtonVisualState.Hover, s));
        t.SetStylebox(PropPressed, TypeOptionButton, MakeButtonBox(EditorButtonVisualState.Pressed, s));
        t.SetStylebox(PropDisabled, TypeOptionButton, MakeButtonBox(EditorButtonVisualState.Disabled, s));
        t.SetStylebox(PropFocus, TypeOptionButton, MakeButtonBox(EditorButtonVisualState.Hover, s));
        t.SetColor(PropFontColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontHoverColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontPressedColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontFocusColor, TypeOptionButton, EditorHudPalette.Bright);
        t.SetColor(PropFontDisabledColor, TypeOptionButton, EditorHudPalette.FaintText);
        t.SetFontSize(PropFontSize, TypeOptionButton, bodyPx);

        // LineEdit & TextEdit
        StyleBoxFlat inputNormal = MakeInputBox(focused: false, s);
        StyleBoxFlat inputFocus = MakeInputBox(focused: true, s);
        foreach (StringName inputType in new[] { TypeLineEdit, TypeTextEdit })
        {
            t.SetStylebox(PropNormal, inputType, inputNormal);
            t.SetStylebox(PropFocus, inputType, inputFocus);
            t.SetStylebox(PropReadOnly, inputType, inputNormal);
            t.SetColor(PropFontColor, inputType, EditorHudPalette.Bright);
            t.SetColor(PropFontPlaceholderColor, inputType, EditorHudPalette.FaintText);
            t.SetColor(PropCaretColor, inputType, EditorHudPalette.Accent);
            t.SetColor(PropSelectionColor, inputType, EditorHudPalette.AccentSoft);
            t.SetFontSize(PropFontSize, inputType, bodyPx);
        }

        // HSlider (accent-orange filled bar on dark recessed track, matching mockup 11)
        int sliderPad = Math.Max(2, Px(3, s));
        var sliderTrack = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Border,
            ContentMarginTop = sliderPad,
            ContentMarginBottom = sliderPad,
            AntiAliasing = true,
        };
        sliderTrack.SetCornerRadiusAll(sliderPad);

        var sliderFill = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Accent,
            ContentMarginTop = sliderPad,
            ContentMarginBottom = sliderPad,
            AntiAliasing = true,
        };
        sliderFill.SetCornerRadiusAll(sliderPad);

        var sliderFillHi = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Accent.Lightened(0.14f),
            ContentMarginTop = sliderPad,
            ContentMarginBottom = sliderPad,
            AntiAliasing = true,
        };
        sliderFillHi.SetCornerRadiusAll(sliderPad);

        t.SetStylebox(PropSlider, TypeHSlider, sliderTrack);
        t.SetStylebox(PropGrabberArea, TypeHSlider, sliderFill);
        t.SetStylebox(PropGrabberAreaHighlight, TypeHSlider, sliderFillHi);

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
            t.SetFontSize(PropFontSize, type, bodyPx);
        }

        // Tooltips
        t.SetStylebox(PropPanel, TypeTooltipPanel, MakeTooltipBox(s));
        t.SetColor(PropFontColor, TypeTooltipLabel, EditorHudPalette.Bright);
        t.SetFontSize(PropFontSize, TypeTooltipLabel, captionPx);

        // PopupMenu
        t.SetStylebox(PropPanel, TypePopupMenu, MakePanelBox(s, raised: true, padH: 4f, padV: 4f));
        t.SetStylebox(PropHover, TypePopupMenu, MakeButtonBox(EditorButtonVisualState.Active, s, padH: 8f, padV: 4f));
        t.SetColor(PropFontColor, TypePopupMenu, EditorHudPalette.Text);
        t.SetColor(PropFontHoverColor, TypePopupMenu, EditorHudPalette.Bright);
        t.SetColor(PropFontDisabledColor, TypePopupMenu, EditorHudPalette.FaintText);
        t.SetFontSize(PropFontSize, TypePopupMenu, bodyPx);

        // Slim scrollbars
        StyleBoxFlat scrollTrack = MakeScrollBox(EditorHudPalette.WithAlpha(EditorHudPalette.Surface, 0.55f), s, vertical: true);
        StyleBoxFlat scrollGrab = MakeScrollBox(EditorHudPalette.BorderBright, s, vertical: true);
        StyleBoxFlat scrollHover = MakeScrollBox(EditorHudPalette.Info, s, vertical: true);
        StyleBoxFlat scrollPress = MakeScrollBox(EditorHudPalette.Accent, s, vertical: true);
        t.SetStylebox(PropScroll, TypeVScrollBar, scrollTrack);
        t.SetStylebox(PropGrabber, TypeVScrollBar, scrollGrab);
        t.SetStylebox(PropGrabberHighlight, TypeVScrollBar, scrollHover);
        t.SetStylebox(PropGrabberPressed, TypeVScrollBar, scrollPress);

        StyleBoxFlat hScrollTrack = MakeScrollBox(EditorHudPalette.WithAlpha(EditorHudPalette.Surface, 0.55f), s, vertical: false);
        StyleBoxFlat hScrollGrab = MakeScrollBox(EditorHudPalette.BorderBright, s, vertical: false);
        StyleBoxFlat hScrollHover = MakeScrollBox(EditorHudPalette.Info, s, vertical: false);
        StyleBoxFlat hScrollPress = MakeScrollBox(EditorHudPalette.Accent, s, vertical: false);
        t.SetStylebox(PropScroll, TypeHScrollBar, hScrollTrack);
        t.SetStylebox(PropGrabber, TypeHScrollBar, hScrollGrab);
        t.SetStylebox(PropGrabberHighlight, TypeHScrollBar, hScrollHover);
        t.SetStylebox(PropGrabberPressed, TypeHScrollBar, hScrollPress);

        // Hairline separators
        var hSep = new StyleBoxLine { Color = EditorHudPalette.Border, Thickness = 1 };
        var vSep = new StyleBoxLine { Color = EditorHudPalette.Border, Thickness = 1, Vertical = true };
        t.SetStylebox(PropSeparator, TypeHSeparator, hSep);
        t.SetStylebox(PropSeparator, TypeVSeparator, vSep);

        return t;
    }

    /// <summary>Dark translucent panel box with a crisp 1px structural border.</summary>
    public static StyleBoxFlat MakePanelBox(float scale = 1f, bool raised = false, float padH = 8f, float padV = 8f)
    {
        float s = ClampScale(scale);
        int r = Px(6, s);
        var sb = new StyleBoxFlat
        {
            BgColor = raised ? EditorHudPalette.SurfaceRaised : EditorHudPalette.Surface,
            BorderColor = raised ? EditorHudPalette.BorderBright : EditorHudPalette.Border,
            AntiAliasing = true,
            ContentMarginLeft = padH > 0f ? Px(padH, s) : 0,
            ContentMarginRight = padH > 0f ? Px(padH, s) : 0,
            ContentMarginTop = padV > 0f ? Px(padV, s) : 0,
            ContentMarginBottom = padV > 0f ? Px(padV, s) : 0,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(r);
        if (raised)
        {
            sb.ShadowColor = new Color(0f, 0f, 0f, 0.35f);
            sb.ShadowSize = Px(6, s);
        }
        return sb;
    }

    /// <summary>
    /// Flat full-width docked bar stylebox (0 corner radius, 1px hairline border on the viewport-facing edge)
    /// for <see cref="EditorTopBar"/> (<paramref name="topEdge"/> true) and <see cref="EditorStatusBar"/>
    /// (<paramref name="topEdge"/> false).
    /// </summary>
    public static StyleBoxFlat MakeDockedBarBox(bool topEdge, float scale = 1f)
    {
        float s = ClampScale(scale);
        return new StyleBoxFlat
        {
            BgColor = topEdge
                ? EditorHudPalette.WithAlpha(EditorHudPalette.SurfaceHeader, 0.94f)
                : EditorHudPalette.WithAlpha(EditorHudPalette.Surface, 0.92f),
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

    /// <summary>Panel header bar stylebox (rounded top corners, hairline bottom divider).</summary>
    public static StyleBoxFlat MakeHeaderBox(float scale = 1f, bool collapsed = false)
    {
        float s = ClampScale(scale);
        int r = Px(5, s);
        var sb = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.SurfaceHeader,
            BorderColor = EditorHudPalette.Border,
            BorderWidthBottom = collapsed ? 0 : 1,
            CornerRadiusTopLeft = r,
            CornerRadiusTopRight = r,
            CornerRadiusBottomLeft = collapsed ? r : 0,
            CornerRadiusBottomRight = collapsed ? r : 0,
            ContentMarginLeft = Px(8, s),
            ContentMarginRight = Px(6, s),
            ContentMarginTop = Px(5, s),
            ContentMarginBottom = Px(5, s),
            AntiAliasing = true,
        };
        return sb;
    }

    /// <summary>Compact editor button stylebox for normal, hover, pressed, active, and disabled states.</summary>
    public static StyleBoxFlat MakeButtonBox(
        EditorButtonVisualState state,
        float scale = 1f,
        float padH = 8f,
        float padV = 4f)
    {
        float s = ClampScale(scale);
        (Color bg, Color border) = state switch
        {
            EditorButtonVisualState.Hover => (EditorHudPalette.ButtonHoverBg, EditorHudPalette.BorderBright),
            EditorButtonVisualState.Pressed => (EditorHudPalette.ButtonPressedBg, EditorHudPalette.Info),
            EditorButtonVisualState.Active => (EditorHudPalette.AccentSoft, EditorHudPalette.AccentBorder),
            EditorButtonVisualState.ActiveHover => (EditorHudPalette.WithAlpha(EditorHudPalette.Accent, 0.32f), EditorHudPalette.Accent),
            EditorButtonVisualState.Disabled => (EditorHudPalette.WithAlpha(EditorHudPalette.ButtonBg, 0.35f), EditorHudPalette.WithAlpha(EditorHudPalette.Border, 0.55f)),
            _ => (EditorHudPalette.ButtonBg, EditorHudPalette.Border),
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
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(4, s));
        return sb;
    }

    /// <summary>Tactile keycap badge stylebox (1px top/side rim + 2px bottom lip, matching <c>.kbd</c>).</summary>
    public static StyleBoxFlat MakeKeyCapBox(float scale = 1f, bool unbound = false)
    {
        float s = ClampScale(scale);
        var sb = new StyleBoxFlat
        {
            BgColor = unbound ? EditorHudPalette.WithAlpha(EditorHudPalette.KeyBg, 0.55f) : EditorHudPalette.KeyBg,
            BorderColor = unbound ? EditorHudPalette.Border : EditorHudPalette.BorderBright,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            BorderWidthTop = 1,
            BorderWidthBottom = Math.Max(2, Px(2, s)),
            ContentMarginLeft = Px(5, s),
            ContentMarginRight = Px(5, s),
            ContentMarginTop = Px(1, s),
            ContentMarginBottom = Px(1, s),
            AntiAliasing = true,
        };
        sb.SetCornerRadiusAll(Px(3, s));
        return sb;
    }

    /// <summary>Pill-shaped status chip stylebox tinted by <paramref name="accent"/>.</summary>
    public static StyleBoxFlat MakeChipBox(Color accent, float scale = 1f, bool filled = false, bool hovered = false)
    {
        float s = ClampScale(scale);
        float bgAlpha = filled ? (hovered ? 0.34f : 0.24f) : (hovered ? 0.16f : 0.10f);
        Color bg = EditorHudPalette.SurfaceRaised.Lerp(EditorHudPalette.WithAlpha(accent, 1f), bgAlpha);
        bg.A = filled ? 0.94f : 0.88f;

        Color border = EditorHudPalette.WithAlpha(accent, hovered ? 0.95f : (filled ? 0.80f : 0.52f));
        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = Px(8, s),
            ContentMarginRight = Px(8, s),
            ContentMarginTop = Px(3, s),
            ContentMarginBottom = Px(3, s),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(11, s));
        return sb;
    }

    /// <summary>Elevated tooltip panel box.</summary>
    public static StyleBoxFlat MakeTooltipBox(float scale = 1f)
    {
        float s = ClampScale(scale);
        var sb = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.SurfaceRaised,
            BorderColor = EditorHudPalette.BorderBright,
            ContentMarginLeft = Px(8, s),
            ContentMarginRight = Px(8, s),
            ContentMarginTop = Px(5, s),
            ContentMarginBottom = Px(5, s),
            ShadowColor = new Color(0f, 0f, 0f, 0.4f),
            ShadowSize = Px(4, s),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(4, s));
        return sb;
    }

    /// <summary>Compact dark input field stylebox.</summary>
    public static StyleBoxFlat MakeInputBox(bool focused, float scale = 1f)
    {
        float s = ClampScale(scale);
        var sb = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.KeyLip,
            BorderColor = focused ? EditorHudPalette.Accent : EditorHudPalette.BorderBright,
            ContentMarginLeft = Px(7, s),
            ContentMarginRight = Px(7, s),
            ContentMarginTop = Px(4, s),
            ContentMarginBottom = Px(4, s),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(1);
        sb.SetCornerRadiusAll(Px(4, s));
        return sb;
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
