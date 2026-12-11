namespace VortexArena.Formats.Vmap;

/// <summary>Which ring of the radial tool wheel a pointer offset hits (backlog H6).</summary>
public enum WheelHitKind
{
    /// <summary>Inside the centre dead-zone, inside an empty inner ring, or outside the wheel bounds.</summary>
    None,

    /// <summary>A mode sector on the inner ring for the active tool.</summary>
    InnerMode,

    /// <summary>One of the 14 tool sectors on the outer ring.</summary>
    OuterTool,
}

/// <summary>
/// Result of hit-testing a pointer offset against <see cref="EditorToolWheelModel"/> (backlog H6).
/// Carries the sector index, plain-English label and description for the centre readout card,
/// and the exact console command executed on release.
/// </summary>
public readonly record struct WheelHit(
    WheelHitKind Kind,
    int SectorIndex,
    EditorTool Tool,
    ToolMode Mode,
    EditorIconId Icon,
    string Label,
    string Description,
    string Command)
{
    /// <summary>No sector hit (cancel / keep current tool).</summary>
    public static readonly WheelHit None = new(
        WheelHitKind.None,
        SectorIndex: -1,
        Tool: EditorTool.None,
        Mode: ToolMode.None,
        Icon: EditorIconId.ToolNone,
        Label: string.Empty,
        Description: string.Empty,
        Command: string.Empty);

    public bool IsNone => Kind == WheelHitKind.None;
    public bool IsInnerMode => Kind == WheelHitKind.InnerMode;
    public bool IsOuterTool => Kind == WheelHitKind.OuterTool;

    /// <summary>Construct an inner-ring mode hit.</summary>
    public static WheelHit InnerMode(
        int sectorIndex,
        EditorTool activeTool,
        ToolMode mode,
        EditorIconId icon,
        string label,
        string description,
        string command)
        => new(WheelHitKind.InnerMode, sectorIndex, activeTool, mode, icon, label, description, command);

    /// <summary>Construct an outer-ring tool hit.</summary>
    public static WheelHit OuterTool(
        int sectorIndex,
        EditorTool tool,
        EditorIconId icon,
        string label,
        string description,
        string command)
        => new(WheelHitKind.OuterTool, sectorIndex, tool, ToolMode.None, icon, label, description, command);
}

/// <summary>
/// Godot-free geometry, sector catalog, command resolver, and hit-tester for the radial map-editor
/// tool wheel (backlog H6, overhaul plan §5, mockup 2).
///
/// Outer ring: all 14 <see cref="EditorTool"/> entries in <see cref="EditorToolRailModel.All"/> order,
/// starting with <see cref="EditorTool.Select"/> centered at 12 o'clock (0 rad) and advancing clockwise.
/// Inner ring: the active tool's <see cref="ToolMode"/> entries from <see cref="EditorTools.ModesFor"/>
/// (empty when <see cref="EditorTool.None"/> is active).
/// </summary>
public static class EditorToolWheelModel
{
    /// <summary>All 14 outer-ring tool sectors, starting at <see cref="EditorTool.Select"/> at top.</summary>
    public static IReadOnlyList<EditorToolMeta> OuterSectors => EditorToolRailModel.All;

    /// <summary>Inner-ring mode sectors for <paramref name="activeTool"/> (empty for <see cref="EditorTool.None"/>).</summary>
    public static IReadOnlyList<ToolMode> InnerModesFor(EditorTool activeTool) => EditorTools.ModesFor(activeTool);

    /// <summary>Clockwise angle from 12 o'clock (in radians) at the centre of sector <paramref name="index"/> of <paramref name="count"/>.</summary>
    public static float SectorCenterAngle(int index, int count)
    {
        if (count <= 0)
            return 0f;
        return index * (MathF.Tau / count);
    }

    /// <summary>Start and end clockwise angles (radians from 12 o'clock) for sector <paramref name="index"/>.</summary>
    public static (float StartAngle, float EndAngle) SectorAngleSpan(int index, int count, float halfGapRadians = 0f)
    {
        if (count <= 0)
            return (0f, 0f);
        float step = MathF.Tau / count;
        float gap = Math.Clamp(halfGapRadians, 0f, step * 0.45f);
        float start = (index - 0.5f) * step + gap;
        float end = (index + 0.5f) * step - gap;
        return (start, end);
    }

    /// <summary>Convert polar radius + clockwise-from-top angle into screen-space offset (<c>+X</c> right, <c>+Y</c> down).</summary>
    public static (float X, float Y) PolarOffset(float radius, float clockwiseFromTopRadians)
        => (radius * MathF.Sin(clockwiseFromTopRadians), -radius * MathF.Cos(clockwiseFromTopRadians));

    /// <summary>
    /// Hit-test a pointer offset (<paramref name="dx"/>, <paramref name="dy"/> relative to wheel centre,
    /// screen coordinates with <c>+X</c> right and <c>+Y</c> down) against the centre dead-zone, inner mode
    /// ring, and outer 14-tool ring.
    ///
    /// Pass <see cref="float.PositiveInfinity"/> for <paramref name="outerOuterRadius"/> when directional flicks
    /// past the drawn outer rim should still select the outer tool sector.
    /// </summary>
    public static WheelHit HitTest(
        float dx,
        float dy,
        float innerDeadRadius,
        float innerOuterRadius,
        float outerOuterRadius,
        EditorTool activeTool)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy))
            return WheelHit.None;

        float deadR = MathF.Max(0f, innerDeadRadius);
        float innerR = MathF.Max(deadR, innerOuterRadius);
        float outerR = float.IsNaN(outerOuterRadius) ? innerR : MathF.Max(innerR, outerOuterRadius);

        float distSq = dx * dx + dy * dy;
        if (distSq < deadR * deadR)
            return WheelHit.None;

        float dist = MathF.Sqrt(distSq);
        if (dist > outerR)
            return WheelHit.None;

        // Clockwise angle from 12 o'clock (0, -1): [0, Tau).
        float angle = MathF.Atan2(dx, -dy);
        if (angle < 0f)
            angle += MathF.Tau;

        if (dist < innerR)
        {
            IReadOnlyList<ToolMode> modes = EditorTools.ModesFor(activeTool);
            if (modes.Count == 0)
                return WheelHit.None;

            int modeIndex = SectorIndexForAngle(angle, modes.Count);
            ToolMode mode = modes[modeIndex];
            return WheelHit.InnerMode(
                sectorIndex: modeIndex,
                activeTool: activeTool,
                mode: mode,
                icon: EditorIconCatalog.ForMode(mode),
                label: EditorTools.Label(mode),
                description: DescribeMode(mode),
                command: CommandForMode(activeTool, mode));
        }

        IReadOnlyList<EditorToolMeta> tools = OuterSectors;
        int toolIndex = SectorIndexForAngle(angle, tools.Count);
        EditorToolMeta meta = tools[toolIndex];
        return WheelHit.OuterTool(
            sectorIndex: toolIndex,
            tool: meta.Tool,
            icon: meta.Icon,
            label: meta.DisplayName,
            description: meta.Description,
            command: meta.Command);
    }

    /// <summary>Map a clockwise angle in <c>[0, Tau)</c> to its nearest evenly spaced sector index.</summary>
    public static int SectorIndexForAngle(float clockwiseAngleRadians, int count)
    {
        if (count <= 1)
            return 0;

        float wrapped = clockwiseAngleRadians % MathF.Tau;
        if (wrapped < 0f)
            wrapped += MathF.Tau;

        float step = MathF.Tau / count;
        float shifted = wrapped + step * 0.5f;
        if (shifted >= MathF.Tau)
            shifted -= MathF.Tau;

        int idx = (int)MathF.Floor(shifted / step);
        return Math.Clamp(idx, 0, count - 1);
    }

    /// <summary>
    /// Resolve the real console command for picking <paramref name="mode"/> while <paramref name="tool"/> is
    /// active. Modes that are one-shot verbs or open dedicated dialogs map directly to their real command
    /// (preserving legacy <c>EditorMenuPanel</c> behavior) so selecting them never enters a silent no-op state.
    /// </summary>
    public static string CommandForMode(EditorTool tool, ToolMode mode) => (tool, mode) switch
    {
        // Entity dialogs
        (EditorTool.Entity, ToolMode.Create) => "editor_entity palette",
        (EditorTool.Entity, ToolMode.Properties) => "editor_entity keys",

        // Light verbs/dialogs
        (EditorTool.Light, ToolMode.Create) => "editor_light create",
        (EditorTool.Light, ToolMode.Properties) => "editor_light dialog",

        // Paint texture browse
        (EditorTool.Paint, ToolMode.Browse) => "editor_shader browse",

        // Patch dialogs
        (EditorTool.Patch, ToolMode.Create) => "editor_patch palette",
        (EditorTool.Patch, ToolMode.Modify) => "editor_patch modify",

        // One-shot geometry verbs
        (EditorTool.Face, ToolMode.Extrude) => "editor_extrude",
        (EditorTool.Edge, ToolMode.Bevel) => "editor_bevel",
        (EditorTool.Vertex, ToolMode.SnapToGrid) => "editor_snap_grid",
        (EditorTool.Brush, ToolMode.Create) => "editor_brush_create",
        (EditorTool.Face, ToolMode.Create) => "editor_brush_create",

        // Shader commands
        (EditorTool.Shader, ToolMode.Browse) => "editor_shader browse",
        (EditorTool.Shader, ToolMode.PickShader) => "editor_shader pick",
        (EditorTool.Shader, ToolMode.ApplyShader) => "editor_shader apply",
        (EditorTool.Shader, ToolMode.FitProjection) => "editor_shader fit",
        (EditorTool.Shader, ToolMode.NaturalProjection) => "editor_shader natural",
        (EditorTool.Shader, ToolMode.AxialProjection) => "editor_shader axial",
        (EditorTool.Shader, ToolMode.ShiftUv) => "editor_shader shift 0.25 0",
        (EditorTool.Shader, ToolMode.ScaleUv) => "editor_shader scale 2 2",
        (EditorTool.Shader, ToolMode.RotateUv) => "editor_shader rotate 15",
        (EditorTool.Shader, ToolMode.Flags) => "editor_shader flags",

        // Waypoint one-shot verbs
        (EditorTool.Waypoint, ToolMode.Place) => "editor_waypoint place",
        (EditorTool.Waypoint, ToolMode.PlaceJump) => "editor_waypoint place jump",
        (EditorTool.Waypoint, ToolMode.PlaceCrouch) => "editor_waypoint place crouch",
        (EditorTool.Waypoint, ToolMode.PlaceSupport) => "editor_waypoint place support",
        (EditorTool.Waypoint, ToolMode.Remove) => "editor_waypoint remove",
        (EditorTool.Waypoint, ToolMode.Hardwire) => "editor_waypoint hardwire",
        (EditorTool.Waypoint, ToolMode.Unreachable) => "editor_waypoint unreachable",
        (EditorTool.Waypoint, ToolMode.RelinkAll) => "editor_waypoint relinkall",
        (EditorTool.Waypoint, ToolMode.Lock) => "editor_waypoint lock",
        (EditorTool.Waypoint, ToolMode.Symmetry) => "editor_waypoint symmetry",

        _ => EditorToolRailModel.CommandForMode(mode),
    };

    /// <summary>Short plain-English explanation of <paramref name="mode"/> for the wheel centre readout.</summary>
    public static string DescribeMode(ToolMode mode) => mode switch
    {
        ToolMode.Move => "Drag handles to move the selection along an axis or plane.",
        ToolMode.Rotate => "Drag a ring handle to turn the selection around an axis.",
        ToolMode.Scale => "Drag a box handle to stretch or shrink the selection.",
        ToolMode.Create => "Create a new brush, curve, entity, or light.",
        ToolMode.Paste => "Move a ghost copy with the crosshair and click to place it.",
        ToolMode.Object => "Click to select whole brushes, curves, or entities.",
        ToolMode.Face => "Click to select individual brush faces.",
        ToolMode.Extrude => "Sweep the selected face outward into a new brush.",
        ToolMode.Bevel => "Chamfer the selected edge with an angled plane.",
        ToolMode.SnapToGrid => "Snap selected vertices onto the nearest grid intersection.",
        ToolMode.ControlPoints => "Drag individual bezier control points of a curve.",
        ToolMode.Modify => "Open curve properties (subdivisions, thicken, cap).",
        ToolMode.PickShader => "Sample the texture and projection from the aimed face.",
        ToolMode.ApplyShader => "Apply the sampled texture onto selected or aimed faces.",
        ToolMode.Browse => "Open the texture browser to pick a material.",
        ToolMode.FitProjection => "Stretch one texture tile to fit cleanly across the face.",
        ToolMode.NaturalProjection => "Reset texture scale to its natural texel density.",
        ToolMode.AxialProjection => "Reset texture alignment to world-axis projection.",
        ToolMode.ShiftUv => "Slide the texture offset across the face.",
        ToolMode.ScaleUv => "Resize the texture tiling on the face.",
        ToolMode.RotateUv => "Rotate the texture orientation on the face.",
        ToolMode.Flags => "Edit surface and content flags on the selected face.",
        ToolMode.Properties => "Open the key/value property inspector.",
        ToolMode.PaintWeight => "Raise the active blend layer weight along your stroke.",
        ToolMode.EraseWeight => "Lower the active blend layer weight along your stroke.",
        ToolMode.SmoothWeight => "Soften harsh transitions between painted blend weights.",
        ToolMode.Place => "Drop a standard bot navigation waypoint at the floor.",
        ToolMode.PlaceJump => "Place a jump waypoint before a gap or ledge.",
        ToolMode.PlaceCrouch => "Place a crouch waypoint for low passages.",
        ToolMode.PlaceSupport => "Place a support waypoint to prune incoming links.",
        ToolMode.Remove => "Remove the bot waypoint under the crosshair.",
        ToolMode.Hardwire => "Create a manual hardwired link between two waypoints.",
        ToolMode.Lock => "Lock link visualisation onto the aimed waypoint.",
        ToolMode.Unreachable => "Highlight waypoints and items bots cannot reach.",
        ToolMode.RelinkAll => "Rebuild all bot navigation links across the map.",
        ToolMode.Symmetry => "Inspect or configure waypoint symmetry settings.",
        ToolMode.TwoPoint => "Place two points to slice brushes along the view plane.",
        ToolMode.ThreePoint => "Place three points to define an exact 3D cutting plane.",
        ToolMode.ViewPlane => "Slice selected brushes directly along the current view plane.",
        ToolMode.Distance => "Measure straight-line and horizontal/vertical distance.",
        ToolMode.Angle => "Measure the corner angle between three clicked points.",
        ToolMode.Reachability => "Test whether walk, jump, or bhop physics clears a gap.",
        _ => "Switch tool mode.",
    };
}
