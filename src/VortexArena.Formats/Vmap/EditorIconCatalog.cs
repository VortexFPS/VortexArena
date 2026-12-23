namespace VortexArena.Formats.Vmap;

/// <summary>
/// Stable icon identifiers shared by the map editor's Control-based HUD toolkit (backlog H1).
///
/// Godot-free so tool/mode-to-icon mapping stays unit-tested alongside <see cref="EditorTools"/>
/// without needing a running Godot runtime; the Godot vector painter (<c>EditorIconPainter</c>) draws
/// one crisp geometric glyph for every member.
/// </summary>
public enum EditorIconId
{
    // ---- Editor tools (one distinct icon per EditorTool member) ----
    ToolNone,
    ToolSelect,
    ToolBrush,
    ToolFace,
    ToolEdge,
    ToolVertex,
    ToolPatch,
    ToolShader,
    ToolEntity,
    ToolLight,
    ToolPaint,
    ToolWaypoint,
    ToolClip,
    ToolMeasure,

    // ---- Shared transform & creation modes ----
    ModeMove,
    ModeRotate,
    ModeScale,
    ModeCreate,
    ModePaste,

    // ---- Common actions & toggles ----
    ActionCopy,
    ActionDelete,
    ActionUndo,
    ActionRedo,
    ActionSave,
    ActionGrid,
    ActionSnap,
    ActionHide,
    ActionShowAll,
    ActionSettings,
    ActionSearch,

    // ---- Status & UI chrome ----
    StatusOk,
    StatusWarning,
    StatusError,
    ChevronRight,
    ChevronDown,
    Collapse,
    Expand,
    Close,

    // ---- Cursor mode ----
    CursorFree,
    CursorLook,

    // ---- Workspaces ----
    WorkspaceBlocks,
    WorkspaceFly,
    WorkspaceRadiant,
    WorkspaceDecorate,
    WorkspacePlay,

    // ---- Panels ----
    SkyWeather,
}

/// <summary>
/// Maps <see cref="EditorTool"/> and <see cref="ToolMode"/> values onto <see cref="EditorIconId"/>
/// so every HUD rail, context bar, menu row, and chip stays consistent with one vocabulary.
/// </summary>
public static class EditorIconCatalog
{
    /// <summary>Every defined icon identifier in declaration order.</summary>
    public static readonly IReadOnlyList<EditorIconId> All = Enum.GetValues<EditorIconId>();

    /// <summary>Return the dedicated icon for <paramref name="tool"/>.</summary>
    public static EditorIconId ForTool(EditorTool tool) => tool switch
    {
        EditorTool.None => EditorIconId.ToolNone,
        EditorTool.Select => EditorIconId.ToolSelect,
        EditorTool.Brush => EditorIconId.ToolBrush,
        EditorTool.Face => EditorIconId.ToolFace,
        EditorTool.Edge => EditorIconId.ToolEdge,
        EditorTool.Vertex => EditorIconId.ToolVertex,
        EditorTool.Patch => EditorIconId.ToolPatch,
        EditorTool.Shader => EditorIconId.ToolShader,
        EditorTool.Entity => EditorIconId.ToolEntity,
        EditorTool.Light => EditorIconId.ToolLight,
        EditorTool.Paint => EditorIconId.ToolPaint,
        EditorTool.Waypoint => EditorIconId.ToolWaypoint,
        EditorTool.Clip => EditorIconId.ToolClip,
        EditorTool.Measure => EditorIconId.ToolMeasure,
        _ => EditorIconId.ToolNone,
    };

    /// <summary>Return the icon representing <paramref name="mode"/>.</summary>
    public static EditorIconId ForMode(ToolMode mode) => mode switch
    {
        ToolMode.None => EditorIconId.ToolNone,

        // Shared spatial transforms & creation
        ToolMode.Move or ToolMode.ControlPoints or ToolMode.ShiftUv => EditorIconId.ModeMove,
        ToolMode.Rotate or ToolMode.RotateUv => EditorIconId.ModeRotate,
        ToolMode.Scale or ToolMode.ScaleUv => EditorIconId.ModeScale,
        ToolMode.Create
            or ToolMode.Place
            or ToolMode.PlaceJump
            or ToolMode.PlaceCrouch
            or ToolMode.PlaceSupport => EditorIconId.ModeCreate,
        ToolMode.Paste => EditorIconId.ModePaste,

        // Selection & geometry sub-modes
        ToolMode.Object => EditorIconId.ToolSelect,
        ToolMode.Face or ToolMode.Extrude => EditorIconId.ToolFace,
        ToolMode.Bevel => EditorIconId.ToolEdge,
        ToolMode.SnapToGrid => EditorIconId.ActionSnap,

        // Inspectors, browsers, & surface operations
        ToolMode.Modify or ToolMode.Properties or ToolMode.Flags or ToolMode.Symmetry => EditorIconId.ActionSettings,
        ToolMode.Browse or ToolMode.Unreachable => EditorIconId.ActionSearch,
        ToolMode.PickShader
            or ToolMode.ApplyShader
            or ToolMode.FitProjection
            or ToolMode.NaturalProjection
            or ToolMode.AxialProjection => EditorIconId.ToolShader,

        // Blend painting
        ToolMode.PaintWeight or ToolMode.EraseWeight or ToolMode.SmoothWeight => EditorIconId.ToolPaint,

        // Waypoint maintenance
        ToolMode.Remove => EditorIconId.ActionDelete,
        ToolMode.Hardwire or ToolMode.Lock or ToolMode.RelinkAll => EditorIconId.ToolWaypoint,

        // Clipping & measuring
        ToolMode.TwoPoint or ToolMode.ThreePoint or ToolMode.ViewPlane => EditorIconId.ToolClip,
        ToolMode.Distance or ToolMode.Angle or ToolMode.Reachability => EditorIconId.ToolMeasure,

        _ => EditorIconId.ToolNone,
    };

    /// <summary>Plain-English name for tooltips and diagnostics.</summary>
    public static string AccessibleName(EditorIconId icon) => icon switch
    {
        EditorIconId.ToolNone => "Inspect",
        EditorIconId.ToolSelect => "Select",
        EditorIconId.ToolBrush => "Brush",
        EditorIconId.ToolFace => "Face",
        EditorIconId.ToolEdge => "Edge",
        EditorIconId.ToolVertex => "Vertex",
        EditorIconId.ToolPatch => "Patch",
        EditorIconId.ToolShader => "Shader",
        EditorIconId.ToolEntity => "Entity",
        EditorIconId.ToolLight => "Light",
        EditorIconId.ToolPaint => "Paint",
        EditorIconId.ToolWaypoint => "Waypoint",
        EditorIconId.ToolClip => "Clip",
        EditorIconId.ToolMeasure => "Measure",
        EditorIconId.ModeMove => "Move",
        EditorIconId.ModeRotate => "Rotate",
        EditorIconId.ModeScale => "Scale",
        EditorIconId.ModeCreate => "Create",
        EditorIconId.ModePaste => "Paste",
        EditorIconId.ActionCopy => "Copy",
        EditorIconId.ActionDelete => "Delete",
        EditorIconId.ActionUndo => "Undo",
        EditorIconId.ActionRedo => "Redo",
        EditorIconId.ActionSave => "Save",
        EditorIconId.ActionGrid => "Grid",
        EditorIconId.ActionSnap => "Snap",
        EditorIconId.ActionHide => "Hide",
        EditorIconId.ActionShowAll => "Show all",
        EditorIconId.ActionSettings => "Settings",
        EditorIconId.ActionSearch => "Search",
        EditorIconId.StatusOk => "OK",
        EditorIconId.StatusWarning => "Warning",
        EditorIconId.StatusError => "Error",
        EditorIconId.ChevronRight => "Expand",
        EditorIconId.ChevronDown => "Collapse",
        EditorIconId.Collapse => "Collapse panel",
        EditorIconId.Expand => "Expand panel",
        EditorIconId.Close => "Close",
        EditorIconId.CursorFree => "Free cursor",
        EditorIconId.CursorLook => "Mouse look",
        EditorIconId.WorkspaceBlocks => "Blocks workspace",
        EditorIconId.WorkspaceFly => "Fly workspace",
        EditorIconId.WorkspaceRadiant => "Radiant workspace",
        EditorIconId.WorkspaceDecorate => "Decorate workspace",
        EditorIconId.SkyWeather => "Sky and weather",
        EditorIconId.WorkspacePlay => "Playtest",
        _ => icon.ToString(),
    };
}
