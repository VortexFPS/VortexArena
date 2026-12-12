using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Semantic tone for a crosshair readout (mirrors <c>EditorTone</c> on the Godot HUD side while staying
/// Godot-free so <see cref="EditorCrosshairFormatter"/> can be unit-tested without an engine runtime).
/// </summary>
public enum EditorCrosshairTone
{
    Neutral,
    Info,
    Accent,
    Good,
    Warn,
    Bad,
}

/// <summary>One concise mouse/key prompt shown on the crosshair card's action row (e.g. <c>("LMB", "Select")</c>).</summary>
public readonly record struct EditorCrosshairAction(string InputSpec, string Verb);

/// <summary>
/// Snapshot of live editor state consumed by <see cref="EditorCrosshairFormatter.Format"/>.
/// Kept Godot-free and value-typed so callers can diff snapshots before formatting.
/// </summary>
public readonly record struct EditorCrosshairInput
{
    public EditorTool Tool { get; init; }
    public ToolMode Mode { get; init; }

    // Hover state under the crosshair
    public bool HoverHit { get; init; }
    public VmapSelectionKind HoverKind { get; init; }
    public string HoverSubject { get; init; }
    public float HoverDistance { get; init; }

    // Manipulator handle currently under the crosshair
    public bool HasHoverHandle { get; init; }
    public HandleKind HoverHandleKind { get; init; }
    public Vector3 HoverHandleAxis { get; init; }
    public Vector3 HoverHandleAxis2 { get; init; }

    // Current selection summary
    public int SelectionCount { get; init; }
    public string SelectionSubject { get; init; }

    // Active drag state
    public bool IsDragging { get; init; }
    public Vector3 DragDelta { get; init; }
    public float DragAngle { get; init; }
    public Vector3 DragScale { get; init; }
    public Vector3 DragAxis { get; init; }
    public bool DragSnapped { get; init; }
    public VmapSelectionKind DragSnapKind { get; init; }
    public bool SnapInverted { get; init; }

    // Tool-specific context
    public bool IsPainting { get; init; }
    public int PaintChannel { get; init; }
    public bool ClipboardEmpty { get; init; }
    public string ClipboardSummary { get; init; }
    public bool HasPickedShader { get; init; }
    public string PickedShader { get; init; }
    public int ClipPointCount { get; init; }
    public int ClipPointsNeeded { get; init; }
    public ClipKeep ClipKeep { get; init; }
    public string MeasureSummary { get; init; }

    // Cursor mode and explicit refusal override
    public bool CursorFree { get; init; }
    public string? Refusal { get; init; }
}

/// <summary>
/// Formatted crosshair card payload (backlog H5, overhaul plan §4–§5, mockup 1).
/// Drives <c>EditorCrosshairLabel</c> directly so layout code never formats numbers or branches on tool rules.
/// </summary>
public readonly record struct EditorCrosshairData(
    bool Visible,
    string Title,
    string Subtitle,
    EditorCrosshairTone Tone,
    string Refusal,
    IReadOnlyList<EditorCrosshairAction> Actions,
    bool PlaceAboveCenter,
    bool IsDragReadout)
{
    /// <summary>True when an action is currently refused and the card should highlight the reason in red.</summary>
    public bool HasRefusal => !string.IsNullOrEmpty(Refusal);

    /// <summary>Sentinel payload for a hidden crosshair readout (e.g. <see cref="EditorTool.None"/>).</summary>
    public static EditorCrosshairData Hidden { get; } = new(
        Visible: false,
        Title: string.Empty,
        Subtitle: string.Empty,
        Tone: EditorCrosshairTone.Neutral,
        Refusal: string.Empty,
        Actions: Array.Empty<EditorCrosshairAction>(),
        PlaceAboveCenter: false,
        IsDragReadout: false);

    /// <summary>Deep content equality (compares <see cref="Actions"/> element-wise) for zero-redraw diffing.</summary>
    public bool ContentEquals(in EditorCrosshairData other)
    {
        if (Visible != other.Visible
            || Tone != other.Tone
            || PlaceAboveCenter != other.PlaceAboveCenter
            || IsDragReadout != other.IsDragReadout
            || !string.Equals(Title, other.Title, StringComparison.Ordinal)
            || !string.Equals(Subtitle, other.Subtitle, StringComparison.Ordinal)
            || !string.Equals(Refusal, other.Refusal, StringComparison.Ordinal))
        {
            return false;
        }

        IReadOnlyList<EditorCrosshairAction> a = Actions ?? Array.Empty<EditorCrosshairAction>();
        IReadOnlyList<EditorCrosshairAction> b = other.Actions ?? Array.Empty<EditorCrosshairAction>();
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }
}

/// <summary>
/// Pure formatter translating live editor state into a glanceable <see cref="EditorCrosshairData"/> readout
/// (backlog H5, replacing legacy <c>EditorActionPanel</c> per decision O6-B).
///
/// Follows the overhaul plan's interaction rules (§4):
/// <list type="bullet">
///   <item>Always names what is under the crosshair (plus distance) and what the next mouse clicks do.</item>
///   <item>Explains refusals plainly in red (<see cref="EditorCrosshairTone.Bad"/>) rather than failing silently.</item>
///   <item>Switches to a concise green live number while dragging (<see cref="EditorCrosshairTone.Good"/>).</item>
///   <item>Hides completely in <see cref="EditorTool.None"/> (when not dragging and with no refusal) to keep
///         unobstructed look mode clean.</item>
/// </list>
/// </summary>
public static class EditorCrosshairFormatter
{
    public const int MaxActions = 3;

    // Reusable static action rows to keep formatting allocation-free on common paths.
    private static readonly EditorCrosshairAction[] ActionsMenuOnly =
    {
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsSelectOnly =
    {
        new("LMB", "Select"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsSelectAddMenu =
    {
        new("LMB", "Select"),
        new("Shift+LMB", "Add"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsSelectDragAddMenu =
    {
        new("LMB", "Select / drag"),
        new("Shift+LMB", "Add"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsClearMenu =
    {
        new("LMB", "Clear selection"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsCreateMenu =
    {
        new("LMB", "Create"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsPasteMenu =
    {
        new("LMB", "Place"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsPaint =
    {
        new("LMB", "Paint"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsErase =
    {
        new("LMB", "Erase"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsSmooth =
    {
        new("LMB", "Smooth"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsBrowse =
    {
        new("LMB", "Browse"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsPaintLive =
    {
        new("Release", "Commit"),
        new("RMB", "Cancel"),
    };

    private static readonly EditorCrosshairAction[] ActionsClipSelect =
    {
        new("LMB", "Select brush"),
        new("Shift+LMB", "Add"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsClipFirstPoint =
    {
        new("LMB", "Place cut point"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsClipNextPoint =
    {
        new("LMB", "Place cut point"),
        new("Esc", "Clear"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsClipReady =
    {
        new("LMB", "Place cut point"),
        new("Enter", "Cut"),
        new("Esc", "Clear"),
    };

    private static readonly EditorCrosshairAction[] ActionsClipViewPlane =
    {
        new("Enter", "Cut"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsMeasure =
    {
        new("LMB", "Place point"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsShaderPick =
    {
        new("LMB", "Pick shader"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsShaderApply =
    {
        new("LMB", "Apply shader"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsWaypointPlace =
    {
        new("LMB", "Place"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsWaypointRemove =
    {
        new("LMB", "Remove"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsWaypointLink =
    {
        new("LMB", "Link"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsWaypointLock =
    {
        new("LMB", "Lock links"),
        new("RMB", "Menu"),
    };

    private static readonly EditorCrosshairAction[] ActionsDragNormal =
    {
        new("Release", "Commit"),
        new("RMB", "Cancel"),
        new("Ctrl", "Free drag"),
    };

    private static readonly EditorCrosshairAction[] ActionsDragSnapInverted =
    {
        new("Release", "Commit"),
        new("RMB", "Cancel"),
        new("Ctrl", "Grid snap"),
    };

    /// <summary>Format <paramref name="input"/> into a structured crosshair card payload.</summary>
    public static EditorCrosshairData Format(in EditorCrosshairInput input)
    {
        string refusal = ResolveRefusal(in input);
        bool hasRefusal = refusal.Length > 0;
        bool placeAboveCenter = input.Tool == EditorTool.Waypoint;

        // Preserve unobstructed look mode when Tool == None (unless dragging or explaining a refusal).
        if (input.Tool == EditorTool.None && !input.IsDragging && !hasRefusal)
            return EditorCrosshairData.Hidden;

        // While Tab cursor mode has freed the pointer for panel clicks, hide the idle crosshair label.
        if (input.CursorFree && !input.IsDragging && !hasRefusal)
            return EditorCrosshairData.Hidden;

        // 1. Refusal takes top priority and renders in red (EditorTone.Bad).
        if (hasRefusal)
        {
            string context = FormatHoverWithDistance(in input);
            if (context.Length == 0 && !string.IsNullOrEmpty(input.SelectionSubject))
                context = input.SelectionSubject;

            return new EditorCrosshairData(
                Visible: true,
                Title: refusal,
                Subtitle: context,
                Tone: EditorCrosshairTone.Bad,
                Refusal: refusal,
                Actions: ActionsMenuOnly,
                PlaceAboveCenter: placeAboveCenter,
                IsDragReadout: false);
        }

        // 2. Active handle drag: live green numeric readout + snap target.
        if (input.IsDragging)
        {
            string dragTitle = FormatDragTitle(in input);
            string dragSubtitle = input.SnapInverted ? "Snap inverted" : string.Empty;
            EditorCrosshairAction[] dragActions = input.SnapInverted
                ? ActionsDragSnapInverted
                : ActionsDragNormal;

            return new EditorCrosshairData(
                Visible: true,
                Title: dragTitle,
                Subtitle: dragSubtitle,
                Tone: EditorCrosshairTone.Good,
                Refusal: string.Empty,
                Actions: dragActions,
                PlaceAboveCenter: placeAboveCenter,
                IsDragReadout: true);
        }

        // 3. Active paint stroke.
        if (input.Tool == EditorTool.Paint && input.IsPainting)
        {
            string verb = PaintVerb(input.Mode);
            string hover = FormatHoverWithDistance(in input);
            string title = hover.Length > 0
                ? $"{verb} ch{input.PaintChannel} \u00b7 {hover}"
                : $"{verb} ch{input.PaintChannel}";

            return new EditorCrosshairData(
                Visible: true,
                Title: title,
                Subtitle: string.Empty,
                Tone: EditorCrosshairTone.Good,
                Refusal: string.Empty,
                Actions: ActionsPaintLive,
                PlaceAboveCenter: placeAboveCenter,
                IsDragReadout: true);
        }

        // 4. Hovering a manipulator gizmo handle.
        if (input.HasHoverHandle)
        {
            string handleLabel = HandleTitle(input.HoverHandleKind, input.HoverHandleAxis, input.HoverHandleAxis2);
            string title = !string.IsNullOrEmpty(input.SelectionSubject)
                ? $"{handleLabel} \u00b7 {input.SelectionSubject}"
                : handleLabel;

            EditorCrosshairAction[] handleActions =
            {
                new("LMB", $"Drag {HandleAxisLabel(input.HoverHandleKind, input.HoverHandleAxis, input.HoverHandleAxis2)}"),
                new("RMB", "Menu"),
            };

            return new EditorCrosshairData(
                Visible: true,
                Title: title,
                Subtitle: string.Empty,
                Tone: EditorCrosshairTone.Accent,
                Refusal: string.Empty,
                Actions: handleActions,
                PlaceAboveCenter: placeAboveCenter,
                IsDragReadout: false);
        }

        // 5. Normal aiming / tool-specific readout.
        (string titleLine, string subtitleLine, EditorCrosshairTone tone) = FormatSteadyHeader(in input);
        IReadOnlyList<EditorCrosshairAction> actions = FormatSteadyActions(in input);

        return new EditorCrosshairData(
            Visible: true,
            Title: titleLine,
            Subtitle: subtitleLine,
            Tone: tone,
            Refusal: string.Empty,
            Actions: actions,
            PlaceAboveCenter: placeAboveCenter,
            IsDragReadout: false);
    }

    /// <summary>Format a single <see cref="VmapSelection"/> into a compact mapper-facing subject label.</summary>
    public static string FormatSelectionSubject(VmapSelection selection, string? entityLabel = null) => selection.Kind switch
    {
        VmapSelectionKind.Brush => $"Brush #{selection.BrushId}",
        VmapSelectionKind.Face => $"Brush #{selection.BrushId} \u00b7 Face {selection.FaceIndex}",
        VmapSelectionKind.Edge => $"Brush #{selection.BrushId} \u00b7 Edge",
        VmapSelectionKind.Vertex => $"Brush #{selection.BrushId} \u00b7 Vertex",
        VmapSelectionKind.Patch => $"Patch #{selection.PatchId}",
        VmapSelectionKind.Entity => !string.IsNullOrEmpty(entityLabel) ? entityLabel : $"Entity #{selection.EntityId}",
        _ => string.Empty,
    };

    /// <summary>Format a selection list: single item spelled out, multi-select summarized by kind and count.</summary>
    public static string FormatSelectionSummary(
        IReadOnlyList<VmapSelection> selection,
        Func<int, string>? entityLabelResolver = null)
    {
        if (selection is null || selection.Count == 0)
            return string.Empty;

        if (selection.Count == 1)
        {
            VmapSelection first = selection[0];
            string? entityLabel = first.Kind == VmapSelectionKind.Entity
                ? entityLabelResolver?.Invoke(first.EntityId)
                : null;
            return FormatSelectionSubject(first, entityLabel);
        }

        VmapSelectionKind kind = selection[0].Kind;
        for (int i = 1; i < selection.Count; i++)
        {
            if (selection[i].Kind != kind)
                return $"{selection.Count} items";
        }

        string plural = kind switch
        {
            VmapSelectionKind.Brush => "brushes",
            VmapSelectionKind.Face => "faces",
            VmapSelectionKind.Edge => "edges",
            VmapSelectionKind.Vertex => "vertices",
            VmapSelectionKind.Patch => "patches",
            VmapSelectionKind.Entity => "entities",
            _ => "items",
        };
        return $"{selection.Count} {plural}";
    }

    /// <summary>Name the dominant Quake world axis of <paramref name="axis"/>, or <c>"view"</c> when zero.</summary>
    public static string AxisName(Vector3 axis)
    {
        if (axis == Vector3.Zero)
            return "view";

        float ax = MathF.Abs(axis.X);
        float ay = MathF.Abs(axis.Y);
        float az = MathF.Abs(axis.Z);
        if (ax >= ay && ax >= az) return "X";
        return ay >= az ? "Y" : "Z";
    }

    private static string ResolveRefusal(in EditorCrosshairInput input)
    {
        if (!string.IsNullOrWhiteSpace(input.Refusal))
            return input.Refusal.Trim();

        if (input.Tool == EditorTool.Paint
            && input.Mode != ToolMode.Browse
            && input.HoverHit
            && input.HoverKind == VmapSelectionKind.Patch)
        {
            return "Patches have no blend map";
        }

        if (input.Mode == ToolMode.Paste && input.ClipboardEmpty)
            return "Clipboard is empty";

        if (input.Tool == EditorTool.Shader && input.Mode == ToolMode.ApplyShader && !input.HasPickedShader)
            return "No shader picked";

        return string.Empty;
    }

    private static string FormatDragTitle(in EditorCrosshairInput input)
    {
        if (input.Mode is ToolMode.Rotate or ToolMode.RotateUv)
        {
            string signedDeg = FormatSigned(input.DragAngle);
            return $"Rotate {signedDeg}\u00b0 {AxisName(input.DragAxis)}";
        }

        if (input.Mode is ToolMode.Scale or ToolMode.ScaleUv)
        {
            string scaleStr = FormatScale(input.DragScale, input.DragAxis);
            return $"Scale {scaleStr}";
        }

        string movePart = FormatMoveDelta(input.DragDelta, input.DragAxis);
        if (input.DragSnapped)
            return $"Move {movePart} \u00b7 snap\u2192{SnapKindLabel(input.DragSnapKind)}";

        return $"Move {movePart}";
    }

    private static string FormatMoveDelta(Vector3 delta, Vector3 axis)
    {
        if (axis != Vector3.Zero)
        {
            string axisName = AxisName(axis);
            float projected = axisName switch
            {
                "X" => delta.X,
                "Y" => delta.Y,
                _ => delta.Z,
            };
            float offAxisSq = axisName switch
            {
                "X" => delta.Y * delta.Y + delta.Z * delta.Z,
                "Y" => delta.X * delta.X + delta.Z * delta.Z,
                _ => delta.X * delta.X + delta.Y * delta.Y,
            };

            if (offAxisSq < 1e-4f)
                return $"{FormatSigned(projected)} {axisName}";
        }

        float len = delta.Length();
        string coords = $"({FmtNum(delta.X)}, {FmtNum(delta.Y)}, {FmtNum(delta.Z)})";
        return len > 1e-3f ? $"{coords} \u00b7 {FmtNum(len)}u" : coords;
    }

    private static string FormatScale(Vector3 scale, Vector3 axis)
    {
        if (MathF.Abs(scale.X - scale.Y) < 1e-4f && MathF.Abs(scale.Y - scale.Z) < 1e-4f)
            return $"{FmtScale(scale.X)}x";

        if (axis != Vector3.Zero)
        {
            string axisName = AxisName(axis);
            bool singleAxis = axisName switch
            {
                "X" => MathF.Abs(scale.Y - 1f) < 1e-4f && MathF.Abs(scale.Z - 1f) < 1e-4f,
                "Y" => MathF.Abs(scale.X - 1f) < 1e-4f && MathF.Abs(scale.Z - 1f) < 1e-4f,
                _ => MathF.Abs(scale.X - 1f) < 1e-4f && MathF.Abs(scale.Y - 1f) < 1e-4f,
            };
            if (singleAxis)
            {
                float v = axisName switch
                {
                    "X" => scale.X,
                    "Y" => scale.Y,
                    _ => scale.Z,
                };
                return $"{FmtScale(v)}x {axisName}";
            }
        }

        return $"({FmtScale(scale.X)}, {FmtScale(scale.Y)}, {FmtScale(scale.Z)})";
    }

    private static (string Title, string Subtitle, EditorCrosshairTone Tone) FormatSteadyHeader(
        in EditorCrosshairInput input)
    {
        string hoverLine = FormatHoverWithDistance(in input);

        if (input.Mode == ToolMode.Paste)
        {
            string clip = !string.IsNullOrEmpty(input.ClipboardSummary) ? input.ClipboardSummary : "clipboard";
            string title = $"Paste \u00b7 {clip}";
            return (title, hoverLine, EditorCrosshairTone.Accent);
        }

        if (input.Tool == EditorTool.Measure && !string.IsNullOrEmpty(input.MeasureSummary))
            return (input.MeasureSummary, hoverLine, EditorCrosshairTone.Info);

        if (input.Tool == EditorTool.Clip && input.SelectionCount > 0)
        {
            string keep = input.ClipKeep.ToString().ToLowerInvariant();
            string status = input.ClipPointsNeeded <= 0
                ? $"Clip view plane \u00b7 keeps {keep}"
                : input.ClipPointCount >= input.ClipPointsNeeded
                    ? $"Clip ready \u00b7 keeps {keep}"
                    : $"Clip ({input.ClipPointCount}/{input.ClipPointsNeeded} pts) \u00b7 keeps {keep}";
            return (status, hoverLine, EditorCrosshairTone.Accent);
        }

        if (input.Tool == EditorTool.Paint && input.Mode != ToolMode.Browse)
        {
            string verb = PaintVerb(input.Mode);
            string title = hoverLine.Length > 0
                ? $"{verb} ch{input.PaintChannel} \u00b7 {hoverLine}"
                : $"{verb} ch{input.PaintChannel}";
            return (title, string.Empty, hoverLine.Length > 0 ? EditorCrosshairTone.Info : EditorCrosshairTone.Neutral);
        }

        if (hoverLine.Length > 0)
        {
            string subtitle = input.SelectionCount > 1 && !string.IsNullOrEmpty(input.SelectionSubject)
                ? $"Selected: {input.SelectionSubject}"
                : string.Empty;
            return (hoverLine, subtitle, EditorCrosshairTone.Info);
        }

        if (input.SelectionCount > 0 && !string.IsNullOrEmpty(input.SelectionSubject))
        {
            string title = $"{EditorTools.ActionLine(input.Tool, input.Mode)} \u00b7 {input.SelectionSubject}";
            return (title, string.Empty, EditorCrosshairTone.Accent);
        }

        return (EditorTools.ActionLine(input.Tool, input.Mode), string.Empty, EditorCrosshairTone.Neutral);
    }

    private static IReadOnlyList<EditorCrosshairAction> FormatSteadyActions(in EditorCrosshairInput input)
    {
        if (input.Mode == ToolMode.Paste)
            return ActionsPasteMenu;

        switch (input.Tool)
        {
            case EditorTool.Paint:
                return input.Mode switch
                {
                    ToolMode.Browse => ActionsBrowse,
                    ToolMode.EraseWeight => ActionsErase,
                    ToolMode.SmoothWeight => ActionsSmooth,
                    _ => ActionsPaint,
                };

            case EditorTool.Clip:
                if (input.SelectionCount == 0)
                    return ActionsClipSelect;
                if (input.ClipPointsNeeded <= 0)
                    return ActionsClipViewPlane;
                if (input.ClipPointCount >= input.ClipPointsNeeded)
                    return ActionsClipReady;
                return input.ClipPointCount > 0 ? ActionsClipNextPoint : ActionsClipFirstPoint;

            case EditorTool.Measure:
                return ActionsMeasure;

            case EditorTool.Shader:
                return input.Mode switch
                {
                    ToolMode.PickShader => ActionsShaderPick,
                    ToolMode.ApplyShader => ActionsShaderApply,
                    _ => input.HoverHit ? ActionsSelectAddMenu : ActionsSelectOnly,
                };

            case EditorTool.Waypoint:
                return input.Mode switch
                {
                    ToolMode.Remove => ActionsWaypointRemove,
                    ToolMode.Hardwire => ActionsWaypointLink,
                    ToolMode.Lock => ActionsWaypointLock,
                    _ => ActionsWaypointPlace,
                };
        }

        if (input.Mode == ToolMode.Create)
            return ActionsCreateMenu;

        if (input.HoverHit)
        {
            bool hasHandles = input.SelectionCount > 0 && EditorTools.HandlesFor(input.Mode) != HandleSet.None;
            return hasHandles ? ActionsSelectDragAddMenu : ActionsSelectAddMenu;
        }

        if (input.SelectionCount > 0)
            return ActionsClearMenu;

        return ActionsSelectOnly;
    }

    private static string FormatHoverWithDistance(in EditorCrosshairInput input)
    {
        if (!input.HoverHit || string.IsNullOrEmpty(input.HoverSubject))
            return string.Empty;

        if (input.HoverDistance > 0.5f && float.IsFinite(input.HoverDistance))
            return $"{input.HoverSubject} ({MathF.Round(input.HoverDistance).ToString("0", CultureInfo.InvariantCulture)}u)";

        return input.HoverSubject;
    }

    private static string HandleTitle(HandleKind kind, Vector3 axis, Vector3 axis2) => kind switch
    {
        HandleKind.MoveAxis => $"Move {AxisName(axis)}",
        HandleKind.MovePlane => $"Move {AxisName(axis)}{AxisName(axis2)}",
        HandleKind.RotateRing => $"Rotate {AxisName(axis)}",
        HandleKind.ScaleUniform => "Scale uniform",
        HandleKind.ScaleAxis => $"Scale {AxisName(axis)}",
        _ => "Transform",
    };

    private static string HandleAxisLabel(HandleKind kind, Vector3 axis, Vector3 axis2) => kind switch
    {
        HandleKind.MoveAxis => AxisName(axis),
        HandleKind.MovePlane => $"{AxisName(axis)}{AxisName(axis2)}",
        HandleKind.RotateRing => AxisName(axis),
        HandleKind.ScaleUniform => "uniform",
        HandleKind.ScaleAxis => AxisName(axis),
        _ => "handle",
    };

    private static string PaintVerb(ToolMode mode) => mode switch
    {
        ToolMode.EraseWeight => "Erase",
        ToolMode.SmoothWeight => "Smooth",
        _ => "Paint",
    };

    private static string SnapKindLabel(VmapSelectionKind kind) => kind switch
    {
        VmapSelectionKind.Vertex => "vertex",
        VmapSelectionKind.Edge => "edge",
        VmapSelectionKind.Face => "face",
        VmapSelectionKind.Brush => "brush",
        VmapSelectionKind.Patch => "patch",
        VmapSelectionKind.Entity => "entity",
        _ => "grid",
    };

    private static string FormatSigned(float value)
    {
        if (MathF.Abs(value) < 0.05f)
            return "0";

        string formatted = MathF.Abs(value).ToString("0.#", CultureInfo.InvariantCulture);
        return value > 0f ? $"+{formatted}" : $"-{formatted}";
    }

    private static string FmtNum(float value)
        => (MathF.Abs(value) < 0.05f ? 0f : value).ToString("0.#", CultureInfo.InvariantCulture);

    private static string FmtScale(float value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);
}
