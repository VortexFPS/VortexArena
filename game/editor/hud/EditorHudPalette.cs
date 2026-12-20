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
/// Shared colour tokens for the Control-based map editor HUD (backlog H1, overhaul plan §4).
///
/// Grounded in <see cref="MenuSkin"/> so accent orange and cool blue-white typography stay consistent
/// with the game's Luma skin, while surface opacities and hairline borders are tuned for compact,
/// high-contrast 3D viewport overlays.
/// </summary>
public static class EditorHudPalette
{
    /// <summary>When true (<c>cl_editor_high_contrast</c>), panels use denser backdrops and brighter borders.</summary>
    public static bool HighContrast { get; set; }

    /// <summary>When true (<c>cl_editor_alt_axis_colors</c>), X/Y/Z axes use a colour-blind-safe palette.</summary>
    public static bool AltAxisColors { get; set; }

    /// <summary>Primary selection/active highlight (Xonotic accent orange, <c>#f0731c</c> in Luma).</summary>
    public static Color Accent => MenuSkin.Accent;

    /// <summary>Translucent accent wash behind active tool/mode buttons and pills.</summary>
    public static Color AccentSoft => WithAlpha(Accent, HighContrast ? 0.32f : 0.22f);

    /// <summary>Crisp border tint for active controls.</summary>
    public static Color AccentBorder => WithAlpha(Accent, HighContrast ? 1.0f : 0.85f);

    /// <summary>Hover / informational sky-blue highlight (<c>#6db4f2</c>).</summary>
    public static readonly Color Info = new(0.427f, 0.706f, 0.949f, 1f);

    private static readonly Color DefaultAxisX = new(0.937f, 0.325f, 0.314f, 1f);
    private static readonly Color DefaultAxisY = new(0.400f, 0.733f, 0.416f, 1f);
    private static readonly Color DefaultAxisZ = new(0.259f, 0.647f, 0.961f, 1f);

    // Okabe-Ito inspired colour-blind-safe alternative axis colours (always paired with X/Y/Z letters).
    private static readonly Color AltAxisX = new(0.960f, 0.494f, 0.165f, 1f);
    private static readonly Color AltAxisY = new(0.176f, 0.831f, 0.749f, 1f);
    private static readonly Color AltAxisZ = new(0.478f, 0.635f, 0.996f, 1f);

    /// <summary>World X-axis semantic colour (red by default, vermilion-orange in alt-axis mode).</summary>
    public static Color AxisX => AltAxisColors ? AltAxisX : DefaultAxisX;

    /// <summary>World Y-axis semantic colour (green by default, high-contrast teal in alt-axis mode).</summary>
    public static Color AxisY => AltAxisColors ? AltAxisY : DefaultAxisY;

    /// <summary>World Z-axis semantic colour (blue by default, bright periwinkle-sky in alt-axis mode).</summary>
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

    /// <summary>Positive / clean status green (<c>#6fd08c</c>).</summary>
    public static readonly Color Good = new(0.435f, 0.816f, 0.549f, 1f);

    /// <summary>Caution / stale-state amber (<c>#ffc21a</c>).</summary>
    public static readonly Color Warn = new(1.000f, 0.761f, 0.102f, 1f);

    /// <summary>Error / destructive coral red (<c>#ff6f7b</c>).</summary>
    public static readonly Color Bad = new(1.000f, 0.435f, 0.482f, 1f);

    private static readonly Color DefaultSurface = new(0.047f, 0.071f, 0.110f, 0.851f);
    private static readonly Color HighContrastSurface = new(0.031f, 0.047f, 0.078f, 0.965f);

    private static readonly Color DefaultSurfaceRaised = new(0.071f, 0.102f, 0.153f, 0.922f);
    private static readonly Color HighContrastSurfaceRaised = new(0.055f, 0.082f, 0.129f, 0.985f);

    private static readonly Color DefaultBorder = new(0.141f, 0.192f, 0.275f, 1f);
    private static readonly Color HighContrastBorder = new(0.380f, 0.486f, 0.651f, 1f);

    private static readonly Color DefaultBorderBright = new(0.227f, 0.290f, 0.388f, 1f);
    private static readonly Color HighContrastBorderBright = new(0.667f, 0.769f, 0.914f, 1f);

    /// <summary>Default translucent panel backdrop (<c>#0c121cd9</c>, denser in high-contrast mode).</summary>
    public static Color Surface => HighContrast ? HighContrastSurface : DefaultSurface;

    /// <summary>Elevated surface for popovers, dropdowns, and tooltips (<c>#121a27eb</c>).</summary>
    public static Color SurfaceRaised => HighContrast ? HighContrastSurfaceRaised : DefaultSurfaceRaised;

    /// <summary>Panel header bar background (<c>#162030f2</c>).</summary>
    public static readonly Color SurfaceHeader = new(0.086f, 0.125f, 0.188f, 0.949f);

    /// <summary>Subtle 1px structural divider / panel outline (<c>#243146</c>, boosted in high-contrast mode).</summary>
    public static Color Border => HighContrast ? HighContrastBorder : DefaultBorder;

    /// <summary>Emphasised border for hover states, inputs, and keycaps (<c>#3a4a63</c>, boosted in high-contrast mode).</summary>
    public static Color BorderBright => HighContrast ? HighContrastBorderBright : DefaultBorderBright;

    /// <summary>Raised keycap face colour (<c>#1a2332</c>).</summary>
    public static readonly Color KeyBg = new(0.102f, 0.137f, 0.196f, 1f);

    /// <summary>Bottom lip shadow colour for tactile keycaps (<c>#0a1019</c>).</summary>
    public static readonly Color KeyLip = new(0.039f, 0.063f, 0.098f, 1f);

    /// <summary>Resting button fill inside editor panels.</summary>
    public static readonly Color ButtonBg = new(0.094f, 0.133f, 0.196f, 0.78f);

    /// <summary>Hovered button fill.</summary>
    public static readonly Color ButtonHoverBg = new(0.145f, 0.204f, 0.294f, 0.92f);

    /// <summary>Pressed button fill.</summary>
    public static readonly Color ButtonPressedBg = new(0.192f, 0.267f, 0.376f, 0.96f);

    /// <summary>Primary body text colour (cool blue-white from <see cref="MenuSkin.Text"/>).</summary>
    public static Color Text => MenuSkin.Text;

    /// <summary>High-emphasis text for titles, active labels, and keycaps (<see cref="MenuSkin.Bright"/>).</summary>
    public static Color Bright => MenuSkin.Bright;

    /// <summary>Secondary captions and inactive metadata (<c>#9aabc2</c>).</summary>
    public static readonly Color DimText = new(0.604f, 0.671f, 0.761f, 1f);

    /// <summary>Disabled text, unbound hints, and subtle separators (<c>#6b7b92</c>).</summary>
    public static readonly Color FaintText = new(0.420f, 0.482f, 0.573f, 1f);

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
