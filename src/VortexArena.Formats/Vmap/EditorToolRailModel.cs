using System.Globalization;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Metadata for one entry on the map editor's vertical tool rail (backlog H3, overhaul plan §5).
///
/// Follows the plan's "plain words first" rule: <see cref="DisplayName"/> uses approachable terminology
/// (<c>Look</c>, <c>Curve</c>, <c>Texture</c>, <c>Cut</c>) while <see cref="TechnicalName"/> and
/// <see cref="Command"/> stay aligned with <see cref="EditorTool"/> and <c>EditorBinds</c>.
/// </summary>
public readonly record struct EditorToolMeta(
    EditorTool Tool,
    string DisplayName,
    string TechnicalName,
    EditorIconId Icon,
    string Command,
    string Description,
    bool IsPrimary);

/// <summary>
/// Godot-free descriptor for one segment inside the Option Bar's mode <c>EditorSegmentedControl</c>.
/// </summary>
public readonly record struct EditorToolModeSegment(
    ToolMode Mode,
    string Id,
    string Label,
    string FullLabel,
    EditorIconId Icon,
    string Command,
    string Tooltip);

/// <summary>Control family rendered for a contextual option on the Option Bar (backlog H3).</summary>
public enum EditorToolOptionKind
{
    /// <summary>Boolean on/off toggle button backed by a cvar or toggle command.</summary>
    Toggle,

    /// <summary>Numeric stepper with decrement (<c>-</c>), readout, and increment (<c>+</c>) buttons.</summary>
    Stepper,

    /// <summary>Compact mutually-exclusive choice strip (e.g. Paint blend channels 0–3).</summary>
    Choice,

    /// <summary>One-shot action button (e.g. Clip Apply / Clear, Measure Clear, Light Rebake).</summary>
    Action,
}

/// <summary>Stable identifier for each contextual setting shown on the Option Bar.</summary>
public enum EditorToolOptionId
{
    GridSnap,
    AlignStep,
    GeometrySnap,
    TextureLock,
    EntityOcclusion,
    PaintChannel,
    PaintRadius,
    PaintStrength,
    PaintHardness,
    LightingPreview,
    LightRebake,
    ClipKeep,
    ClipApply,
    ClipClear,
    WaypointShowLinks,
    MeasureClear,
}

/// <summary>
/// Declarative descriptor for one contextual control on the Option Bar (backlog H3).
/// Godot-free so per-tool option layouts, command builders, and value steppers stay unit-tested.
/// </summary>
public sealed record EditorToolOptionDescriptor(
    EditorToolOptionId Id,
    EditorToolOptionKind Kind,
    string Label,
    string Tooltip,
    string? CvarName = null,
    string? Command = null,
    string? DecrementCommand = null,
    string? IncrementCommand = null,
    string? BoundCommandForKey = null,
    string? StaticKeyHint = null,
    EditorIconId? Icon = null,
    float MinValue = 0f,
    float MaxValue = 1f,
    float StepValue = 0.1f,
    float DefaultValue = 0f,
    string? UnitSuffix = null,
    string? ValueFormat = null,
    IReadOnlyList<string>? Choices = null,
    string? ChoiceCommandPrefix = null,
    bool IsPrimaryAction = false);

/// <summary>
/// Allocation-free snapshot of live tool, mode, and contextual option state pushed incrementally
/// from <c>NetGame</c> into <c>EditorHudShell.SyncToolState</c>.
/// </summary>
public readonly record struct EditorToolHudSnapshot(
    EditorTool ActiveTool,
    ToolMode ActiveMode,
    bool ShowRailDescription,
    bool GridSnapEnabled,
    float AlignStepSize,
    bool GeometrySnapEnabled,
    bool TextureLockEnabled,
    bool EntityOcclusionEnabled,
    int PaintChannel,
    float PaintRadius,
    float PaintStrength,
    float PaintHardness,
    bool LightingPreviewEnabled,
    bool WaypointShowLinks,
    ClipKeep ClipKeep,
    int ClipPointCount,
    int ClipPointsNeeded,
    int MeasurePointCount);

/// <summary>
/// Godot-free catalog and helper vocabulary for the map editor's Tool Rail and Option Bar (backlog H3).
///
/// Keeps all 14 <see cref="EditorTool"/> entries, primary/secondary grouping, console command mapping,
/// and mode-segment construction in <c>VortexArena.Formats</c> so the HUD panels and unit tests share
/// one single source of truth.
/// </summary>
public static class EditorToolRailModel
{
    private const string ToolCommandPrefix = "editor_tool";
    private const string ModeCommandPrefix = "editor_mode";

    private static readonly EditorToolMeta[] OrderedCatalog =
    {
        // ---- Primary tools (1–6: default number-row keys in EditorBinds) ----
        MakeMeta(
            EditorTool.Select,
            displayName: "Select",
            description: "Pick brushes, curves, or entities without moving them.",
            isPrimary: true),
        MakeMeta(
            EditorTool.Brush,
            displayName: "Brush",
            description: "Whole blocks of the map. Grab an arrow to move, turn, or stretch.",
            isPrimary: true),
        MakeMeta(
            EditorTool.Face,
            displayName: "Face",
            description: "Push, rotate, or extrude one side of a brush.",
            isPrimary: true),
        MakeMeta(
            EditorTool.Edge,
            displayName: "Edge",
            description: "Move or bevel the edge where two faces meet.",
            isPrimary: true),
        MakeMeta(
            EditorTool.Vertex,
            displayName: "Vertex",
            description: "Drag a brush corner to shape wedges and slopes.",
            isPrimary: true),
        MakeMeta(
            EditorTool.Patch,
            displayName: "Curve",
            description: "Curved bezier surfaces. Edit whole curves or their control points.",
            isPrimary: true),

        // ---- Secondary tools (7–14: separated by a thin horizontal divider on the rail) ----
        MakeMeta(
            EditorTool.Shader,
            displayName: "Texture",
            description: "Pick, apply, align, and scale textures on brush faces.",
            isPrimary: false),
        MakeMeta(
            EditorTool.Entity,
            displayName: "Entity",
            description: "Place and edit spawns, pickups, triggers, and brush entities.",
            isPrimary: false),
        MakeMeta(
            EditorTool.Light,
            displayName: "Light",
            description: "Place, aim, and tune map light fixtures.",
            isPrimary: false),
        MakeMeta(
            EditorTool.Paint,
            displayName: "Paint",
            description: "Paint blend-layer weights onto brush faces.",
            isPrimary: false),
        MakeMeta(
            EditorTool.Waypoint,
            displayName: "Waypoint",
            description: "Place and link bot navigation nodes.",
            isPrimary: false),
        MakeMeta(
            EditorTool.Clip,
            displayName: "Cut",
            description: "Slice selected brushes cleanly along a cutting plane.",
            isPrimary: false),
        MakeMeta(
            EditorTool.Measure,
            displayName: "Measure",
            description: "Measure distance, angles, and jump reachability between points.",
            isPrimary: false),
        MakeMeta(
            EditorTool.None,
            displayName: "Look",
            description: "Fly and inspect the map with no hover highlights.",
            isPrimary: false),
    };

    private static readonly Dictionary<EditorTool, EditorToolMeta> MetaByTool = BuildToolLookup();
    private static readonly EditorToolMeta[] PrimaryCatalog = Array.FindAll(OrderedCatalog, static m => m.IsPrimary);
    private static readonly EditorToolMeta[] SecondaryCatalog = Array.FindAll(OrderedCatalog, static m => !m.IsPrimary);
    private static readonly EditorToolModeSegment[] NoModeSegments = Array.Empty<EditorToolModeSegment>();

    /// <summary>All 14 tools in rail order (primary 1–6 followed by secondary 7–14).</summary>
    public static IReadOnlyList<EditorToolMeta> All => OrderedCatalog;

    /// <summary>The 6 primary tools shown above the rail divider (<see cref="EditorTool.Select"/>..<see cref="EditorTool.Patch"/>).</summary>
    public static IReadOnlyList<EditorToolMeta> Primary => PrimaryCatalog;

    /// <summary>The 8 secondary tools shown below the rail divider (<see cref="EditorTool.Shader"/>..<see cref="EditorTool.Measure"/> plus <see cref="EditorTool.None"/>).</summary>
    public static IReadOnlyList<EditorToolMeta> Secondary => SecondaryCatalog;

    /// <summary>Look up the rail metadata for <paramref name="tool"/>.</summary>
    public static EditorToolMeta GetMeta(EditorTool tool)
        => MetaByTool.TryGetValue(tool, out EditorToolMeta meta) ? meta : MetaByTool[EditorTool.None];

    /// <summary>Console command that activates <paramref name="tool"/> (matches <c>EditorBinds</c> exactly).</summary>
    public static string CommandForTool(EditorTool tool) => $"{ToolCommandPrefix} {tool}";

    /// <summary>Console command that activates <paramref name="mode"/>.</summary>
    public static string CommandForMode(ToolMode mode) => $"{ModeCommandPrefix} {mode}";

    /// <summary>
    /// Parse an <c>editor_tool &lt;name&gt;</c> command string, enum name, or plain display name
    /// (e.g. <c>"editor_tool Patch"</c>, <c>"Patch"</c>, or <c>"Curve"</c>) back to <see cref="EditorTool"/>.
    /// </summary>
    public static bool TryParseToolCommand(string? commandOrName, out EditorTool tool)
    {
        tool = EditorTool.None;
        if (string.IsNullOrWhiteSpace(commandOrName))
            return false;

        string token = commandOrName.Trim();
        if (token.StartsWith(ToolCommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (token.Length == ToolCommandPrefix.Length || !char.IsWhiteSpace(token[ToolCommandPrefix.Length]))
                return false;

            token = token[(ToolCommandPrefix.Length + 1)..].Trim();
            if (token.Length == 0)
                return false;
        }

        // Reject raw integer strings so "1" does not silently parse as EditorTool.Select.
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return false;

        if (Enum.TryParse(token, ignoreCase: true, out EditorTool parsed) && Enum.IsDefined(parsed))
        {
            tool = parsed;
            return true;
        }

        for (int i = 0; i < OrderedCatalog.Length; i++)
        {
            if (string.Equals(OrderedCatalog[i].DisplayName, token, StringComparison.OrdinalIgnoreCase))
            {
                tool = OrderedCatalog[i].Tool;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parse an <c>editor_mode &lt;name&gt;</c> command string or enum name back to <see cref="ToolMode"/>.
    /// </summary>
    public static bool TryParseModeCommand(string? commandOrName, out ToolMode mode)
    {
        mode = ToolMode.None;
        if (string.IsNullOrWhiteSpace(commandOrName))
            return false;

        string token = commandOrName.Trim();
        if (token.StartsWith(ModeCommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (token.Length == ModeCommandPrefix.Length || !char.IsWhiteSpace(token[ModeCommandPrefix.Length]))
                return false;

            token = token[(ModeCommandPrefix.Length + 1)..].Trim();
            if (token.Length == 0)
                return false;
        }

        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return false;

        if (Enum.TryParse(token, ignoreCase: true, out ToolMode parsed) && Enum.IsDefined(parsed))
        {
            mode = parsed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Build the ordered Option Bar mode segments from <see cref="EditorTools.ModesFor"/>.
    /// Returns an empty list for <see cref="EditorTool.None"/> so the segmented control hides cleanly.
    /// </summary>
    public static IReadOnlyList<EditorToolModeSegment> BuildModeSegments(EditorTool tool)
    {
        IReadOnlyList<ToolMode> modes = EditorTools.ModesFor(tool);
        if (modes.Count == 0)
            return NoModeSegments;

        var result = new EditorToolModeSegment[modes.Count];
        for (int i = 0; i < modes.Count; i++)
        {
            ToolMode mode = modes[i];
            string fullLabel = EditorTools.Label(mode);
            string command = CommandForMode(mode);
            result[i] = new EditorToolModeSegment(
                Mode: mode,
                Id: mode.ToString(),
                Label: CompactModeLabel(mode),
                FullLabel: fullLabel,
                Icon: EditorIconCatalog.ForMode(mode),
                Command: command,
                Tooltip: $"{fullLabel} ({command})");
        }
        return result;
    }

    /// <summary>
    /// Concise mode pill label for the horizontal Option Bar so multi-mode tools (Shader, Waypoint)
    /// stay readable at 1280px without truncating. Full spelled-out labels remain in tooltips.
    /// </summary>
    public static string CompactModeLabel(ToolMode mode) => mode switch
    {
        ToolMode.SnapToGrid => "Snap grid",
        ToolMode.ControlPoints => "Points",
        ToolMode.Modify => "Modify",
        ToolMode.PickShader => "Pick",
        ToolMode.ApplyShader => "Apply",
        ToolMode.Browse => "Browse",
        ToolMode.FitProjection => "Fit",
        ToolMode.NaturalProjection => "Natural",
        ToolMode.AxialProjection => "Axial",
        ToolMode.ShiftUv => "Shift",
        ToolMode.ScaleUv => "Scale",
        ToolMode.RotateUv => "Rotate",
        ToolMode.Flags => "Flags",
        ToolMode.Properties => "Properties",
        ToolMode.PaintWeight => "Paint",
        ToolMode.EraseWeight => "Erase",
        ToolMode.SmoothWeight => "Smooth",
        ToolMode.Place => "Place",
        ToolMode.PlaceJump => "Jump",
        ToolMode.PlaceCrouch => "Crouch",
        ToolMode.PlaceSupport => "Support",
        ToolMode.Remove => "Remove",
        ToolMode.Hardwire => "Hardwire",
        ToolMode.Lock => "Lock",
        ToolMode.Unreachable => "Unreachable",
        ToolMode.RelinkAll => "Relink",
        ToolMode.Symmetry => "Symmetry",
        ToolMode.TwoPoint => "2-Point",
        ToolMode.ThreePoint => "3-Point",
        ToolMode.ViewPlane => "View plane",
        _ => EditorTools.Label(mode),
    };

    /// <summary>Format the hover tooltip for a tool rail button, showing plain name, technical name (if different), optional key, and description.</summary>
    public static string FormatRailTooltip(EditorToolMeta meta, string? boundKeyLabel)
    {
        string heading = string.Equals(meta.DisplayName, meta.TechnicalName, StringComparison.OrdinalIgnoreCase)
            ? meta.DisplayName
            : $"{meta.DisplayName} ({meta.TechnicalName})";

        if (!string.IsNullOrWhiteSpace(boundKeyLabel) && !EditorGlyphParser.IsUnbound(boundKeyLabel))
            heading = $"{heading} [{EditorGlyphParser.FormatKeyLabel(boundKeyLabel)}]";

        return $"{heading} — {meta.Description}";
    }

    private static EditorToolMeta MakeMeta(EditorTool tool, string displayName, string description, bool isPrimary)
        => new(
            Tool: tool,
            DisplayName: displayName,
            TechnicalName: tool.ToString(),
            Icon: EditorIconCatalog.ForTool(tool),
            Command: CommandForTool(tool),
            Description: description,
            IsPrimary: isPrimary);

    private static Dictionary<EditorTool, EditorToolMeta> BuildToolLookup()
    {
        var map = new Dictionary<EditorTool, EditorToolMeta>(OrderedCatalog.Length);
        for (int i = 0; i < OrderedCatalog.Length; i++)
            map[OrderedCatalog[i].Tool] = OrderedCatalog[i];
        return map;
    }
}

/// <summary>
/// Godot-free contextual Option Bar layout per <see cref="EditorTool"/> (backlog H3).
///
/// Every toggle, stepper, choice strip, and action button maps directly to a real <c>cl_editor_*</c>
/// cvar or <c>editor_*</c> console command — never a detached UI-only flag.
/// </summary>
public static class EditorToolOptionsModel
{
    private static readonly string[] PaintChannelChoices = { "0", "1", "2", "3" };

    public static readonly EditorToolOptionDescriptor GridSnapOption = new(
        Id: EditorToolOptionId.GridSnap,
        Kind: EditorToolOptionKind.Toggle,
        Label: "Grid",
        Tooltip: "Snap edits to the alignment grid (cl_editor_grid_snap)",
        CvarName: "cl_editor_grid_snap",
        Command: "editor_grid_snap",
        BoundCommandForKey: "editor_grid_snap",
        Icon: EditorIconId.ActionGrid,
        DefaultValue: 1f);

    public static readonly EditorToolOptionDescriptor AlignStepOption = new(
        Id: EditorToolOptionId.AlignStep,
        Kind: EditorToolOptionKind.Stepper,
        Label: "Step",
        Tooltip: "Alignment grid step size in units (cl_editor_grid_snap_size)",
        CvarName: "cl_editor_grid_snap_size",
        DecrementCommand: "editor_grid_snap_size -",
        IncrementCommand: "editor_grid_snap_size +",
        MinValue: 1f,
        MaxValue: 1024f,
        StepValue: 1f,
        DefaultValue: 16f,
        UnitSuffix: "u",
        ValueFormat: "0.###");

    public static readonly EditorToolOptionDescriptor GeometrySnapOption = new(
        Id: EditorToolOptionId.GeometrySnap,
        Kind: EditorToolOptionKind.Toggle,
        Label: "Snap",
        Tooltip: "Snap to nearby vertices, edges, and faces (cl_editor_snap)",
        CvarName: "cl_editor_snap",
        Command: "editor_snap",
        Icon: EditorIconId.ActionSnap,
        DefaultValue: 1f);

    public static readonly EditorToolOptionDescriptor TextureLockOption = new(
        Id: EditorToolOptionId.TextureLock,
        Kind: EditorToolOptionKind.Toggle,
        Label: "Tex lock",
        Tooltip: "Keep textures aligned when moving, turning, or scaling geometry (cl_editor_texture_lock)",
        CvarName: "cl_editor_texture_lock",
        Command: "toggle cl_editor_texture_lock",
        DefaultValue: 1f);

    public static readonly EditorToolOptionDescriptor EntityOcclusionOption = new(
        Id: EditorToolOptionId.EntityOcclusion,
        Kind: EditorToolOptionKind.Toggle,
        Label: "Occlude",
        Tooltip: "Hide entity boxes behind solid geometry (cl_editor_entity_occlusion)",
        CvarName: "cl_editor_entity_occlusion",
        Command: "toggle cl_editor_entity_occlusion",
        Icon: EditorIconId.ActionHide,
        DefaultValue: 1f);

    public static readonly EditorToolOptionDescriptor PaintChannelOption = new(
        Id: EditorToolOptionId.PaintChannel,
        Kind: EditorToolOptionKind.Choice,
        Label: "Ch",
        Tooltip: "Blend weight channel 0–3 (cl_editor_paint_channel)",
        CvarName: "cl_editor_paint_channel",
        MinValue: 0f,
        MaxValue: 3f,
        StepValue: 1f,
        DefaultValue: 0f,
        Choices: PaintChannelChoices,
        ChoiceCommandPrefix: "editor_paint channel");

    public static readonly EditorToolOptionDescriptor PaintRadiusOption = new(
        Id: EditorToolOptionId.PaintRadius,
        Kind: EditorToolOptionKind.Stepper,
        Label: "Radius",
        Tooltip: "Paint brush radius as a fraction of the face (cl_editor_paint_radius)",
        CvarName: "cl_editor_paint_radius",
        Command: "editor_paint radius",
        MinValue: 0.05f,
        MaxValue: 2.0f,
        StepValue: 0.05f,
        DefaultValue: 0.15f,
        ValueFormat: "0.00");

    public static readonly EditorToolOptionDescriptor PaintStrengthOption = new(
        Id: EditorToolOptionId.PaintStrength,
        Kind: EditorToolOptionKind.Stepper,
        Label: "Strength",
        Tooltip: "How strongly one stroke pushes blend weight, 0–1 (cl_editor_paint_strength)",
        CvarName: "cl_editor_paint_strength",
        Command: "editor_paint strength",
        MinValue: 0.05f,
        MaxValue: 1.0f,
        StepValue: 0.1f,
        DefaultValue: 0.6f,
        ValueFormat: "0.00");

    public static readonly EditorToolOptionDescriptor PaintHardnessOption = new(
        Id: EditorToolOptionId.PaintHardness,
        Kind: EditorToolOptionKind.Stepper,
        Label: "Hardness",
        Tooltip: "Brush plateau hardness before falloff, 0–1 (cl_editor_paint_hardness)",
        CvarName: "cl_editor_paint_hardness",
        Command: "editor_paint hardness",
        MinValue: 0.0f,
        MaxValue: 1.0f,
        StepValue: 0.1f,
        DefaultValue: 0.35f,
        ValueFormat: "0.00");

    public static readonly EditorToolOptionDescriptor LightingPreviewOption = new(
        Id: EditorToolOptionId.LightingPreview,
        Kind: EditorToolOptionKind.Toggle,
        Label: "Lighting",
        Tooltip: "Toggle live/baked lighting preview vs fullbright (cl_editor_lighting)",
        CvarName: "cl_editor_lighting",
        Command: "toggle cl_editor_lighting",
        Icon: EditorIconId.ToolLight,
        DefaultValue: 1f);

    public static readonly EditorToolOptionDescriptor LightRebakeOption = new(
        Id: EditorToolOptionId.LightRebake,
        Kind: EditorToolOptionKind.Action,
        Label: "Rebake",
        Tooltip: "Recompute baked lightmaps (editor_rebake)",
        Command: "editor_rebake",
        Icon: EditorIconId.ToolLight);

    public static readonly EditorToolOptionDescriptor ClipKeepOption = new(
        Id: EditorToolOptionId.ClipKeep,
        Kind: EditorToolOptionKind.Action,
        Label: "Keep: Back",
        Tooltip: "Cycle which side of the cutting plane is kept (editor_clip keep)",
        Command: "editor_clip keep");

    public static readonly EditorToolOptionDescriptor ClipApplyOption = new(
        Id: EditorToolOptionId.ClipApply,
        Kind: EditorToolOptionKind.Action,
        Label: "Apply",
        Tooltip: "Apply the pending cut (editor_clip apply)",
        Command: "editor_clip apply",
        StaticKeyHint: "Enter",
        Icon: EditorIconId.StatusOk,
        IsPrimaryAction: true);

    public static readonly EditorToolOptionDescriptor ClipClearOption = new(
        Id: EditorToolOptionId.ClipClear,
        Kind: EditorToolOptionKind.Action,
        Label: "Clear",
        Tooltip: "Clear placed cut points (editor_clip cancel)",
        Command: "editor_clip cancel",
        StaticKeyHint: "Esc",
        Icon: EditorIconId.Close);

    public static readonly EditorToolOptionDescriptor WaypointShowLinksOption = new(
        Id: EditorToolOptionId.WaypointShowLinks,
        Kind: EditorToolOptionKind.Toggle,
        Label: "Show links",
        Tooltip: "Toggle bot waypoint links overlay (cl_editor_waypoint_links)",
        CvarName: "cl_editor_waypoint_links",
        Command: "toggle cl_editor_waypoint_links",
        Icon: EditorIconId.ToolWaypoint,
        DefaultValue: 1f);

    public static readonly EditorToolOptionDescriptor MeasureClearOption = new(
        Id: EditorToolOptionId.MeasureClear,
        Kind: EditorToolOptionKind.Action,
        Label: "Clear measure",
        Tooltip: "Clear placed measurement points (editor_measure clear)",
        Command: "editor_measure clear",
        StaticKeyHint: "Esc",
        Icon: EditorIconId.Close);

    private static readonly EditorToolOptionDescriptor[] SpatialGeometryOptions =
    {
        GridSnapOption, AlignStepOption, GeometrySnapOption, TextureLockOption,
    };

    private static readonly EditorToolOptionDescriptor[] EntityOptions =
    {
        GridSnapOption, AlignStepOption, GeometrySnapOption, EntityOcclusionOption,
    };

    private static readonly EditorToolOptionDescriptor[] ShaderOptions = { TextureLockOption };
    private static readonly EditorToolOptionDescriptor[] PaintOptions =
    {
        PaintChannelOption, PaintRadiusOption, PaintStrengthOption, PaintHardnessOption,
    };
    private static readonly EditorToolOptionDescriptor[] LightOptions = { LightingPreviewOption, LightRebakeOption };
    private static readonly EditorToolOptionDescriptor[] ClipOptions = { ClipKeepOption, ClipApplyOption, ClipClearOption };
    private static readonly EditorToolOptionDescriptor[] WaypointOptions = { WaypointShowLinksOption };
    private static readonly EditorToolOptionDescriptor[] MeasureOptions = { MeasureClearOption };
    private static readonly EditorToolOptionDescriptor[] LookOptions = { LightingPreviewOption };

    /// <summary>Return the contextual Option Bar controls belonging to <paramref name="tool"/>.</summary>
    public static IReadOnlyList<EditorToolOptionDescriptor> OptionsFor(EditorTool tool) => tool switch
    {
        EditorTool.Select
            or EditorTool.Brush
            or EditorTool.Face
            or EditorTool.Edge
            or EditorTool.Vertex
            or EditorTool.Patch => SpatialGeometryOptions,

        EditorTool.Entity => EntityOptions,
        EditorTool.Shader => ShaderOptions,
        EditorTool.Paint => PaintOptions,
        EditorTool.Light => LightOptions,
        EditorTool.Clip => ClipOptions,
        EditorTool.Waypoint => WaypointOptions,
        EditorTool.Measure => MeasureOptions,
        EditorTool.None => LookOptions,
        _ => LookOptions,
    };

    /// <summary>Compute the next clamped stepper value for <paramref name="direction"/> (-1 or +1).</summary>
    public static float StepValue(EditorToolOptionDescriptor option, float current, int direction)
    {
        ArgumentNullException.ThrowIfNull(option);
        int sign = Math.Sign(direction);
        if (sign == 0)
            return Math.Clamp(current, option.MinValue, option.MaxValue);

        float raw = current + option.StepValue * sign;
        float rounded = MathF.Round(raw * 1000f) / 1000f;
        return Math.Clamp(rounded, option.MinValue, option.MaxValue);
    }

    /// <summary>Format a numeric stepper value for display on the Option Bar.</summary>
    public static string FormatValue(EditorToolOptionDescriptor option, float value)
    {
        ArgumentNullException.ThrowIfNull(option);
        string fmt = string.IsNullOrEmpty(option.ValueFormat) ? "0.###" : option.ValueFormat;
        string num = value.ToString(fmt, CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(option.UnitSuffix) ? num : $"{num}{option.UnitSuffix}";
    }

    /// <summary>Build the console command executed when clicking <c>-</c> or <c>+</c> on a stepper option.</summary>
    public static string? BuildStepCommand(EditorToolOptionDescriptor option, float current, int direction)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (direction < 0 && !string.IsNullOrEmpty(option.DecrementCommand))
            return option.DecrementCommand;
        if (direction > 0 && !string.IsNullOrEmpty(option.IncrementCommand))
            return option.IncrementCommand;

        float next = StepValue(option, current, direction);
        string formatted = next.ToString("0.###", CultureInfo.InvariantCulture);

        if (!string.IsNullOrEmpty(option.Command))
            return $"{option.Command} {formatted}";
        if (!string.IsNullOrEmpty(option.CvarName))
            return $"{option.CvarName} {formatted}";
        return null;
    }

    /// <summary>Build the console command executed when clicking a choice option (e.g. Paint channel 0..3).</summary>
    public static string? BuildChoiceCommand(EditorToolOptionDescriptor option, int choiceIndex)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (option.Choices is null || choiceIndex < 0 || choiceIndex >= option.Choices.Count)
            return null;

        string choice = option.Choices[choiceIndex];
        if (!string.IsNullOrEmpty(option.ChoiceCommandPrefix))
            return $"{option.ChoiceCommandPrefix} {choice}";
        if (!string.IsNullOrEmpty(option.CvarName))
            return $"{option.CvarName} {choice}";
        return null;
    }

    /// <summary>Human-readable label for the Clip tool's kept-side toggle button.</summary>
    public static string FormatClipKeepLabel(ClipKeep keep) => keep switch
    {
        ClipKeep.Front => "Keep: Front",
        ClipKeep.Both => "Keep: Both",
        _ => "Keep: Back",
    };
}
