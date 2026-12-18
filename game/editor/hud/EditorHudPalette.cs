using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Editor.Hud;

/// <summary>Semantic colour role for editor HUD chips, badges, and status readouts.</summary>
public enum EditorTone
{
    Neutral,
    Accent,
    Info,
    Good,
    Warn,
    Bad,
}

/// <summary>
/// Shared colour tokens for the Control-based map editor HUD (backlog H1, overhaul plan §4, <c>mock.css</c>).
///
/// Exact palette match to <c>planning/map-editor-overhaul/src/mock.css</c>: cool translucent slate-navy
/// panels (<c>rgb(9 14 24 / .86)</c>), crisp translucent steel-blue hairlines (<c>rgb(147 166 192 / .30)</c>),
/// Xonotic accent orange (<c>#f0731c</c>) for active/chosen controls, and sky blue (<c>#6db4f2</c>) for
/// hover/informational focus.
/// </summary>
public static class EditorHudPalette
{
    /// <summary>When true (<c>cl_editor_high_contrast</c>), panels use denser backdrops and brighter borders.</summary>
    public static bool HighContrast { get; set; }

    /// <summary>When true (<c>cl_editor_alt_axis_colors</c>), X/Y/Z axes use a colour-blind-safe palette.</summary>
    public static bool AltAxisColors { get; set; }

    /// <summary>Deepest ink surface (<c>#050a14</c>, <c>--ink</c>).</summary>
    public static readonly Color Ink = new(5f / 255f, 10f / 255f, 20f / 255f, 1f);

    /// <summary>Primary selection/active highlight (Xonotic accent orange, <c>#f0731c</c>, <c>--accent</c>).</summary>
    public static Color Accent => MenuSkin.Accent;

    /// <summary>Bright highlight edge for solid primary orange buttons (<c>#ffa15c</c>).</summary>
    public static readonly Color AccentBright = new(1.000f, 0.631f, 0.361f, 1f);

    /// <summary>Translucent accent wash behind active tool/mode buttons and pills (<c>--accent-soft</c>).</summary>
    public static Color AccentSoft => WithAlpha(Accent, HighContrast ? 0.30f : 0.20f);

    /// <summary>Crisp border tint for active controls (<c>--accent-line</c>).</summary>
    public static Color AccentBorder => WithAlpha(Accent, HighContrast ? 1.0f : 0.85f);

    /// <summary>Hover / informational sky-blue highlight (<c>#6db4f2</c>, <c>--info</c>).</summary>
    public static readonly Color Info = new(109f / 255f, 180f / 255f, 242f / 255f, 1f);

    /// <summary>Translucent sky-blue fill for hover rows and informational boxes (<c>--info-soft</c>).</summary>
    public static Color InfoSoft => WithAlpha(Info, HighContrast ? 0.24f : 0.16f);

    /// <summary>Crisp sky-blue border for focused inputs and informational boxes (<c>--info-line</c>).</summary>
    public static Color InfoBorder => WithAlpha(Info, HighContrast ? 0.90f : 0.70f);

    /// <summary>Deep royal-blue active sidebar / confirmation button fill (<c>#17427a</c> / <c>#1a4f8f</c>).</summary>
    public static readonly Color BlueFill = new(23f / 255f, 66f / 255f, 122f / 255f, 1f);

    /// <summary>Bright blue accent border for active sidebar / blue CTA buttons (<c>#4aa8ff</c>).</summary>
    public static readonly Color BlueBorder = new(74f / 255f, 168f / 255f, 255f / 255f, 1f);

    private static readonly Color DefaultAxisX = new(255f / 255f, 90f / 255f, 90f / 255f, 1f);   // #ff5a5a
    private static readonly Color DefaultAxisY = new(125f / 255f, 220f / 255f, 90f / 255f, 1f);  // #7ddc5a
    private static readonly Color DefaultAxisZ = new(90f / 255f, 160f / 255f, 255f / 255f, 1f);  // #5aa0ff

    // Okabe-Ito inspired colour-blind-safe alternative axis colours (always paired with X/Y/Z letters).
    private static readonly Color AltAxisX = new(0.960f, 0.494f, 0.165f, 1f);
    private static readonly Color AltAxisY = new(0.176f, 0.831f, 0.749f, 1f);
    private static readonly Color AltAxisZ = new(0.478f, 0.635f, 0.996f, 1f);

    /// <summary>World X-axis semantic colour (<c>#ff5a5a</c> by default, vermilion-orange in alt-axis mode).</summary>
    public static Color AxisX => AltAxisColors ? AltAxisX : DefaultAxisX;

    /// <summary>World Y-axis semantic colour (<c>#7ddc5a</c> by default, high-contrast teal in alt-axis mode).</summary>
    public static Color AxisY => AltAxisColors ? AltAxisY : DefaultAxisY;

    /// <summary>World Z-axis semantic colour (<c>#5aa0ff</c> by default, bright periwinkle-sky in alt-axis mode).</summary>
    public static Color AxisZ => AltAxisColors ? AltAxisZ : DefaultAxisZ;

    /// <summary>Colour-blind safe X-axis vermilion (Okabe-Ito, <c>cl_editor_colorblind_axes 1</c>).</summary>
    public static readonly Color AxisXColorBlind = new(0.898f, 0.369f, 0.000f, 1f);

    /// <summary>Colour-blind safe Y-axis bright yellow (Okabe-Ito, <c>cl_editor_colorblind_axes 1</c>).</summary>
    public static readonly Color AxisYColorBlind = new(0.941f, 0.894f, 0.259f, 1f);

    /// <summary>Colour-blind safe Z-axis sky blue (Okabe-Ito, <c>cl_editor_colorblind_axes 1</c>).</summary>
    public static readonly Color AxisZColorBlind = new(0.337f, 0.706f, 0.914f, 1f);

    /// <summary>Resolve the active X/Y/Z axis palette, switching to the colour-blind triad when requested.</summary>
    public static (Color X, Color Y, Color Z) AxisColors(bool colorBlind)
        => colorBlind
            ? (AxisXColorBlind, AxisYColorBlind, AxisZColorBlind)
            : (AxisX, AxisY, AxisZ);

    /// <summary>Reachability overlay colour for walkable / step ledges (<see cref="ReachClass.Step"/>).</summary>
    public static readonly Color ReachStep = new(0.349f, 0.898f, 0.482f, 0.90f);

    /// <summary>Reachability overlay colour for jumpable ledges (<see cref="ReachClass.Jump"/>).</summary>
    public static readonly Color ReachJump = new(0.302f, 0.851f, 1.000f, 0.90f);

    /// <summary>Reachability overlay colour for crouch-jump / ramp ledges (<see cref="ReachClass.CrouchJumpOrRamp"/>).</summary>
    public static readonly Color ReachCrouchJump = new(1.000f, 0.761f, 0.149f, 0.90f);

    /// <summary>Reachability overlay colour for unreachable ledges (<see cref="ReachClass.Unreachable"/>).</summary>
    public static readonly Color ReachUnreachable = new(1.000f, 0.400f, 0.443f, 0.85f);

    /// <summary>Resolve a <see cref="ReachClass"/> to its semantic overlay colour.</summary>
    public static Color ForReachClass(ReachClass reachClass) => reachClass switch
    {
        ReachClass.Step => ReachStep,
        ReachClass.Jump => ReachJump,
        ReachClass.CrouchJumpOrRamp => ReachCrouchJump,
        _ => ReachUnreachable,
    };

    /// <summary>Positive / clean status green (<c>#6fd08c</c>, <c>--good</c>).</summary>
    public static readonly Color Good = new(111f / 255f, 208f / 255f, 140f / 255f, 1f);

    /// <summary>Caution / stale-state amber (<c>#ffc21a</c>, <c>--warn</c>).</summary>
    public static readonly Color Warn = new(255f / 255f, 194f / 255f, 26f / 255f, 1f);

    /// <summary>Error / destructive coral red (<c>#ff5f6d</c>, <c>--bad</c>).</summary>
    public static readonly Color Bad = new(255f / 255f, 95f / 255f, 109f / 255f, 1f);

    private static readonly Color SteelBase = new(147f / 255f, 166f / 255f, 192f / 255f, 1f);

    private static readonly Color DefaultSurface = new(9f / 255f, 14f / 255f, 24f / 255f, 0.86f);       // --panel
    private static readonly Color HighContrastSurface = new(6f / 255f, 10f / 255f, 18f / 255f, 0.96f);

    private static readonly Color DefaultSurfaceRaised = new(8f / 255f, 13f / 255f, 23f / 255f, 0.96f); // modal / popover
    private static readonly Color HighContrastSurfaceRaised = new(6f / 255f, 10f / 255f, 18f / 255f, 0.99f);

    private static readonly Color DefaultBorder = WithAlpha(SteelBase, 0.30f);      // --line
    private static readonly Color HighContrastBorder = WithAlpha(SteelBase, 0.58f);

    private static readonly Color DefaultBorderSoft = WithAlpha(SteelBase, 0.16f);  // --line-soft
    private static readonly Color HighContrastBorderSoft = WithAlpha(SteelBase, 0.34f);

    private static readonly Color DefaultBorderBright = WithAlpha(SteelBase, 0.45f);
    private static readonly Color HighContrastBorderBright = WithAlpha(SteelBase, 0.78f);

    /// <summary>Default translucent panel backdrop (<c>rgb(9 14 24 / .86)</c>, <c>--panel</c>).</summary>
    public static Color Surface => HighContrast ? HighContrastSurface : DefaultSurface;

    /// <summary>Opaque dark slate panel surface for docked Radiant sidebars (<c>#0b111d</c>, <c>--panel-solid</c>).</summary>
    public static readonly Color SurfaceSolid = new(11f / 255f, 17f / 255f, 29f / 255f, 1f);

    /// <summary>Elevated surface for modals, popovers, dropdowns, and tooltips (<c>rgb(8 13 23 / .96)</c>).</summary>
    public static Color SurfaceRaised => HighContrast ? HighContrastSurfaceRaised : DefaultSurfaceRaised;

    /// <summary>Docked top/menu/toolbar bar backdrop (<c>rgb(5 10 20 / .92)</c>).</summary>
    public static readonly Color SurfaceHeader = new(5f / 255f, 10f / 255f, 20f / 255f, 0.92f);

    /// <summary>Recessed dark well for inputs, code blocks, and preview backdrops (<c>rgb(3 6 13 / .62)</c>, <c>--well</c>).</summary>
    public static readonly Color Well = new(3f / 255f, 6f / 255f, 13f / 255f, 0.62f);

    /// <summary>Subtle glass fill for resting buttons, chips, and segmented controls (<c>rgb(147 166 192 / .10)</c>, <c>--fill</c>).</summary>
    public static readonly Color Fill = WithAlpha(SteelBase, 0.10f);

    /// <summary>Subtle 1px structural divider / panel outline (<c>--line</c>, boosted in high-contrast mode).</summary>
    public static Color Border => HighContrast ? HighContrastBorder : DefaultBorder;

    /// <summary>Softer 1px internal separator hairline (<c>--line-soft</c>).</summary>
    public static Color BorderSoft => HighContrast ? HighContrastBorderSoft : DefaultBorderSoft;

    /// <summary>Emphasised border for hover states, inputs, and keycaps (<c>rgb(147 166 192 / .45)</c>).</summary>
    public static Color BorderBright => HighContrast ? HighContrastBorderBright : DefaultBorderBright;

    /// <summary>Subtle row hairline separator inside settings and lists (<c>rgb(147 166 192 / .08)</c>).</summary>
    public static readonly Color RowDivider = WithAlpha(SteelBase, 0.08f);

    /// <summary>Raised keycap face colour (<c>rgb(147 166 192 / .16)</c>, <c>.kbd</c>).</summary>
    public static readonly Color KeyBg = WithAlpha(SteelBase, 0.16f);

    /// <summary>Recessed dark backdrop for inputs / keycap shadows (<c>rgb(3 6 13 / .68)</c>).</summary>
    public static readonly Color KeyLip = new(3f / 255f, 6f / 255f, 13f / 255f, 0.68f);

    /// <summary>Resting button fill inside editor panels (<c>--fill</c>).</summary>
    public static readonly Color ButtonBg = WithAlpha(SteelBase, 0.10f);

    /// <summary>Hovered button fill.</summary>
    public static readonly Color ButtonHoverBg = WithAlpha(SteelBase, 0.18f);

    /// <summary>Pressed button fill.</summary>
    public static readonly Color ButtonPressedBg = WithAlpha(Info, 0.24f);

    /// <summary>Primary body text colour (<c>#eaf2fb</c>, <c>--text</c>).</summary>
    public static readonly Color Text = new(234f / 255f, 242f / 255f, 251f / 255f, 1f);

    /// <summary>High-emphasis crisp white text for active tabs, titles, and primary CTAs.</summary>
    public static readonly Color Bright = Colors.White;

    /// <summary>Secondary captions and inactive metadata (<c>#93a6c0</c>, <c>--dim</c>).</summary>
    public static readonly Color DimText = new(147f / 255f, 166f / 255f, 192f / 255f, 1f);

    /// <summary>Disabled text, unbound hints, and subtle captions (<c>#5d6c82</c>, <c>--faint</c>).</summary>
    public static readonly Color FaintText = new(93f / 255f, 108f / 255f, 130f / 255f, 1f);

    /// <summary>Resolve a semantic <see cref="EditorTone"/> to its accent colour.</summary>
    public static Color ForTone(EditorTone tone) => tone switch
    {
        EditorTone.Accent => Accent,
        EditorTone.Info => Info,
        EditorTone.Good => Good,
        EditorTone.Warn => Warn,
        EditorTone.Bad => Bad,
        _ => DimText,
    };

    /// <summary>Map a Godot-free <see cref="EditorStatusTone"/> onto the matching <see cref="EditorTone"/>.</summary>
    public static EditorTone FromStatusTone(EditorStatusTone tone) => tone switch
    {
        EditorStatusTone.Accent => EditorTone.Accent,
        EditorStatusTone.Info => EditorTone.Info,
        EditorStatusTone.Good => EditorTone.Good,
        EditorStatusTone.Warn => EditorTone.Warn,
        EditorStatusTone.Bad => EditorTone.Bad,
        _ => EditorTone.Neutral,
    };

    /// <summary>Return <paramref name="c"/> with its alpha replaced by <paramref name="alpha"/>.</summary>
    public static Color WithAlpha(Color c, float alpha) => new(c.R, c.G, c.B, alpha);
}
