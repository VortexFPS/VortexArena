using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>Orthographic projection plane for a flat Radiant viewport (backlog R1–R3).</summary>
public enum RadiantPaneAxis
{
    /// <summary>Plan view looking down -Z: +U = +X (East), +V = +Y (North), depth = Z.</summary>
    TopXY,

    /// <summary>Front elevation looking along +Y: +U = +X (East), +V = +Z (Top), depth = Y.</summary>
    FrontXZ,

    /// <summary>Side elevation looking along +X: +U = +Y (North), +V = +Z (Top), depth = X.</summary>
    SideYZ,
}

/// <summary>Pane arrangement preset for the Radiant workspace (<c>cl_editor_radiant_layout</c>, backlog R1).</summary>
public enum RadiantLayoutPreset
{
    /// <summary>2×2 split: Camera (top-left), Top XY (top-right), Front XZ (bottom-left), Side YZ (bottom-right).</summary>
    Quad2x2,

    /// <summary>Large Camera pane on the left with two stacked orthographic panes on the right.</summary>
    LargeCamera,

    /// <summary>Camera pane on the left with one cycling orthographic pane on the right.</summary>
    SingleOrtho,
}

/// <summary>Logical identifier for each pane hosted inside <c>EditorRadiantLayout</c> (backlog R1).</summary>
public enum RadiantPaneId
{
    Camera,
    TopXY,
    FrontXZ,
    SideYZ,
}

/// <summary>Active mouse drag gesture inside a 2D Radiant orthographic viewport (backlog R3).</summary>
public enum RadiantDragMode
{
    None,
    CreateBrush,
    MoveSelection,
    StretchEdge,
    StretchCorner,
    ClipPoints,
    RotateHandle,
    ScaleHandle,
    Pan,
}

/// <summary>Side or corner stretch handle around the active 2D selection bounds (backlog R3).</summary>
public enum RadiantStretchHandle
{
    None,
    NegU,
    PosU,
    NegV,
    PosV,
    NegUNegV,
    PosUNegV,
    NegUPosV,
    PosUPosV,
}

/// <summary>Godot-free cursor shape hint communicated from <see cref="EditorRadiantInteraction"/> to the canvas.</summary>
public enum RadiantCursorHint
{
    Default,
    Move,
    ResizeH,
    ResizeV,
    ResizeDiagNESW,
    ResizeDiagNWSE,
    Crosshair,
    Rotate,
    Pan,
}

/// <summary>Godot-free mouse button identifier for flat-view interaction tests and controls.</summary>
public enum RadiantMouseButton
{
    Left,
    Right,
    Middle,
}

/// <summary>Modifier key flags passed to <see cref="EditorRadiantInteraction"/> mouse handlers.</summary>
public readonly record struct RadiantModifiers(bool Shift = false, bool Ctrl = false, bool Alt = false);

/// <summary>Godot-free 2D screen-space rectangle in logical pixels (Y grows downward).</summary>
public readonly record struct Rect2D(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public Vector2 Center => new(X + Width * 0.5f, Y + Height * 0.5f);
    public bool IsValid => Width > 0f && Height > 0f && float.IsFinite(Width) && float.IsFinite(Height);

    public bool Contains(Vector2 point)
        => point.X >= X && point.X <= Right && point.Y >= Y && point.Y <= Bottom;
}

/// <summary>
/// Plain-English explanation of the current hover preview, active drag, completed edit, or refusal
/// shown on the Radiant workspace status line (overhaul plan §7, backlog R3/R7).
/// </summary>
public readonly record struct RadiantActionStatus(
    string Message,
    EditorStatusTone Tone = EditorStatusTone.Neutral,
    RadiantDragMode Mode = RadiantDragMode.None,
    RadiantCursorHint Cursor = RadiantCursorHint.Default,
    bool IsRefusal = false)
{
    public static readonly RadiantActionStatus Idle = new(
        "Click to select, drag empty space to draw a brush, right-drag to pan, scroll to zoom",
        EditorStatusTone.Neutral);
}

/// <summary>Pre-drag hover hit-test prediction telling the cursor and status line what LMB will do.</summary>
public readonly record struct RadiantHoverPreview(
    RadiantDragMode PredictedDragMode,
    RadiantStretchHandle StretchHandle,
    RadiantCursorHint Cursor,
    VmapSelection HoveredTarget,
    RadiantActionStatus Status,
    int StackedCount = 0);

/// <summary>Live ghost preview state drawn by <c>EditorOrthoCanvas</c> while a 2D drag or clip is active.</summary>
public readonly record struct RadiantDragPreview
{
    public RadiantDragMode Mode { get; init; }
    public RadiantPaneAxis Axis { get; init; }
    public bool Active { get; init; }
    public bool HasBounds { get; init; }
    public Vector3 OriginalMins { get; init; }
    public Vector3 OriginalMaxs { get; init; }
    public Vector3 GhostMins { get; init; }
    public Vector3 GhostMaxs { get; init; }
    public Vector3 Delta { get; init; }
    public float RotationDegrees { get; init; }
    public Vector3 RotationPivot { get; init; }
    public Vector3 ScaleFactors { get; init; }
    public Vector3 ScalePivot { get; init; }
    public RadiantStretchHandle ActiveHandle { get; init; }
}

/// <summary>Outcome of a mouse or keyboard event processed by <see cref="EditorRadiantInteraction"/>.</summary>
public readonly record struct RadiantInteractionResult(
    bool Handled,
    RadiantActionStatus Status,
    IVmapOp? CommittedOp = null,
    bool SelectionChanged = false,
    bool NeedsRedraw = false);

/// <summary>
/// Axis basis vectors, human-readable titles, and Quake ↔ 2D plane conversions for <see cref="RadiantPaneAxis"/>.
/// Matches <c>EditorOrthoView</c>'s Quake-space axis conventions (TopXY = X/Y looking down -Z,
/// FrontXZ = X/Z looking along +Y, SideYZ = Y/Z looking along +X).
/// </summary>
public static class RadiantPaneAxisInfo
{
    public static string Title(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => "Top (XY)",
        RadiantPaneAxis.FrontXZ => "Front (XZ)",
        _ => "Side (YZ)",
    };

    public static string ShortTitle(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => "XY",
        RadiantPaneAxis.FrontXZ => "XZ",
        _ => "YZ",
    };

    public static Vector3 HorizontalAxis(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => Vector3.UnitX,
        RadiantPaneAxis.FrontXZ => Vector3.UnitX,
        _ => Vector3.UnitY,
    };

    public static Vector3 VerticalAxis(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => Vector3.UnitY,
        RadiantPaneAxis.FrontXZ => Vector3.UnitZ,
        _ => Vector3.UnitZ,
    };

    public static Vector3 DepthAxis(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => Vector3.UnitZ,
        RadiantPaneAxis.FrontXZ => Vector3.UnitY,
        _ => Vector3.UnitX,
    };

    public static string HorizontalName(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.SideYZ => "Y",
        _ => "X",
    };

    public static string VerticalName(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => "Y",
        _ => "Z",
    };

    public static string DepthName(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => "Z",
        RadiantPaneAxis.FrontXZ => "Y",
        _ => "X",
    };

    /// <summary>
    /// Direction towards the viewer along <see cref="DepthAxis"/> for front-to-back stacked picking:
    /// +1 means larger depth coordinate is closer (TopXY viewer at +Z); -1 means smaller is closer
    /// (FrontXZ viewer at -Y looking +Y, SideYZ viewer at -X looking +X).
    /// </summary>
    public static float ViewerDepthSign(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => 1f,
        _ => -1f,
    };

    public static Vector2 Project2D(RadiantPaneAxis axis, Vector3 world) => axis switch
    {
        RadiantPaneAxis.TopXY => new Vector2(world.X, world.Y),
        RadiantPaneAxis.FrontXZ => new Vector2(world.X, world.Z),
        _ => new Vector2(world.Y, world.Z),
    };

    public static float Depth(RadiantPaneAxis axis, Vector3 world) => axis switch
    {
        RadiantPaneAxis.TopXY => world.Z,
        RadiantPaneAxis.FrontXZ => world.Y,
        _ => world.X,
    };

    public static Vector3 Unproject(RadiantPaneAxis axis, Vector2 uv, float depth) => axis switch
    {
        RadiantPaneAxis.TopXY => new Vector3(uv.X, uv.Y, depth),
        RadiantPaneAxis.FrontXZ => new Vector3(uv.X, depth, uv.Y),
        _ => new Vector3(depth, uv.X, uv.Y),
    };

    public static RadiantPaneAxis NextAxis(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => RadiantPaneAxis.FrontXZ,
        RadiantPaneAxis.FrontXZ => RadiantPaneAxis.SideYZ,
        _ => RadiantPaneAxis.TopXY,
    };

    public static RadiantPaneId ToPaneId(RadiantPaneAxis axis) => axis switch
    {
        RadiantPaneAxis.TopXY => RadiantPaneId.TopXY,
        RadiantPaneAxis.FrontXZ => RadiantPaneId.FrontXZ,
        _ => RadiantPaneId.SideYZ,
    };

    public static string SideName(RadiantPaneAxis axis, bool vertical, bool positive) => (axis, vertical, positive) switch
    {
        (RadiantPaneAxis.TopXY, false, true) => "East",
        (RadiantPaneAxis.TopXY, false, false) => "West",
        (RadiantPaneAxis.TopXY, true, true) => "North",
        (RadiantPaneAxis.TopXY, true, false) => "South",
        (RadiantPaneAxis.FrontXZ, false, true) => "East",
        (RadiantPaneAxis.FrontXZ, false, false) => "West",
        (RadiantPaneAxis.FrontXZ, true, true) => "Top",
        (RadiantPaneAxis.FrontXZ, true, false) => "Bottom",
        (RadiantPaneAxis.SideYZ, false, true) => "North",
        (RadiantPaneAxis.SideYZ, false, false) => "South",
        (RadiantPaneAxis.SideYZ, true, true) => "Top",
        _ => "Bottom",
    };

    public static string HandleLabel(RadiantPaneAxis axis, RadiantStretchHandle handle) => handle switch
    {
        RadiantStretchHandle.PosU => $"{SideName(axis, false, true)} face",
        RadiantStretchHandle.NegU => $"{SideName(axis, false, false)} face",
        RadiantStretchHandle.PosV => $"{SideName(axis, true, true)} face",
        RadiantStretchHandle.NegV => $"{SideName(axis, true, false)} face",
        RadiantStretchHandle.PosUPosV => $"{SideName(axis, true, true)}-{SideName(axis, false, true)} corner",
        RadiantStretchHandle.NegUPosV => $"{SideName(axis, true, true)}-{SideName(axis, false, false)} corner",
        RadiantStretchHandle.PosUNegV => $"{SideName(axis, true, false)}-{SideName(axis, false, true)} corner",
        RadiantStretchHandle.NegUNegV => $"{SideName(axis, true, false)}-{SideName(axis, false, false)} corner",
        _ => "selection",
    };

    public static bool IsCorner(RadiantStretchHandle handle) => handle is
        RadiantStretchHandle.NegUNegV or RadiantStretchHandle.PosUNegV or
        RadiantStretchHandle.NegUPosV or RadiantStretchHandle.PosUPosV;

    public static RadiantCursorHint CursorForHandle(RadiantStretchHandle handle) => handle switch
    {
        RadiantStretchHandle.NegU or RadiantStretchHandle.PosU => RadiantCursorHint.ResizeH,
        RadiantStretchHandle.NegV or RadiantStretchHandle.PosV => RadiantCursorHint.ResizeV,
        RadiantStretchHandle.PosUPosV or RadiantStretchHandle.NegUNegV => RadiantCursorHint.ResizeDiagNESW,
        RadiantStretchHandle.NegUPosV or RadiantStretchHandle.PosUNegV => RadiantCursorHint.ResizeDiagNWSE,
        _ => RadiantCursorHint.Default,
    };
}

/// <summary>Parsing and canonical cvar tokens for <see cref="RadiantLayoutPreset"/>.</summary>
public static class RadiantLayoutPresetInfo
{
    public static string Token(RadiantLayoutPreset preset) => preset switch
    {
        RadiantLayoutPreset.LargeCamera => "camera_focus",
        RadiantLayoutPreset.SingleOrtho => "split",
        _ => "quad",
    };

    public static string Label(RadiantLayoutPreset preset) => preset switch
    {
        RadiantLayoutPreset.LargeCamera => "Large camera",
        RadiantLayoutPreset.SingleOrtho => "Camera + 1 flat",
        _ => "2×2 Quad",
    };

    public static bool TryParse(string? raw, out RadiantLayoutPreset preset)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            preset = RadiantLayoutPreset.Quad2x2;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "quad" or "quad2x2" or "2x2":
                preset = RadiantLayoutPreset.Quad2x2;
                return true;
            case "camera_focus" or "large_cam" or "large_camera" or "largecamera":
                preset = RadiantLayoutPreset.LargeCamera;
                return true;
            case "split" or "single_ortho" or "singleortho" or "single":
                preset = RadiantLayoutPreset.SingleOrtho;
                return true;
            default:
                preset = RadiantLayoutPreset.Quad2x2;
                return false;
        }
    }

    public static RadiantLayoutPreset ParseOrDefault(string? raw, RadiantLayoutPreset fallback = RadiantLayoutPreset.Quad2x2)
        => TryParse(raw, out RadiantLayoutPreset preset) ? preset : fallback;
}

/// <summary>
/// Pure Godot-free layout state for <c>EditorRadiantLayout</c> (backlog R1): tracks active preset,
/// double-click maximize/restore state, active single-ortho cycling axis, and user splitter ratios.
/// </summary>
public sealed class RadiantLayoutState
{
    public RadiantLayoutPreset Preset { get; private set; } = RadiantLayoutPreset.Quad2x2;
    public RadiantPaneId? MaximizedPane { get; private set; }
    public RadiantPaneAxis SingleOrthoAxis { get; private set; } = RadiantPaneAxis.TopXY;
    public float HorizontalSplitRatio { get; set; } = 0.5f;
    public float LeftVerticalSplitRatio { get; set; } = 0.5f;
    public float RightVerticalSplitRatio { get; set; } = 0.5f;

    public bool IsMaximized => MaximizedPane.HasValue;

    public bool SetPreset(RadiantLayoutPreset preset)
    {
        if (Preset == preset)
            return false;

        Preset = preset;
        // If a maximized pane is no longer part of the new preset, restore to tiled layout.
        if (MaximizedPane is { } max && !IsPaneInPreset(max, preset, SingleOrthoAxis))
            MaximizedPane = null;

        HorizontalSplitRatio = preset == RadiantLayoutPreset.LargeCamera ? 0.62f : 0.5f;
        return true;
    }

    /// <summary>Double-clicking a pane header maximizes it; double-clicking again restores the tiled layout.</summary>
    public bool ToggleMaximize(RadiantPaneId pane)
    {
        if (MaximizedPane == pane)
        {
            MaximizedPane = null;
            return false;
        }

        MaximizedPane = pane;
        return true;
    }

    public void Restore() => MaximizedPane = null;

    /// <summary>Cycle the active ortho axis in <see cref="RadiantLayoutPreset.SingleOrtho"/> mode.</summary>
    public RadiantPaneAxis CycleSingleOrthoAxis()
    {
        RadiantPaneId prevPane = RadiantPaneAxisInfo.ToPaneId(SingleOrthoAxis);
        SingleOrthoAxis = RadiantPaneAxisInfo.NextAxis(SingleOrthoAxis);
        if (Preset == RadiantLayoutPreset.SingleOrtho && MaximizedPane == prevPane)
            MaximizedPane = RadiantPaneAxisInfo.ToPaneId(SingleOrthoAxis);
        return SingleOrthoAxis;
    }

    public bool IsPaneVisible(RadiantPaneId pane)
    {
        if (MaximizedPane is { } max)
            return pane == max;
        return IsPaneInPreset(pane, Preset, SingleOrthoAxis);
    }

    public IReadOnlyList<RadiantPaneId> GetVisiblePanes()
    {
        if (MaximizedPane is { } max)
            return new[] { max };

        return Preset switch
        {
            RadiantLayoutPreset.Quad2x2 => new[]
            {
                RadiantPaneId.Camera,
                RadiantPaneId.TopXY,
                RadiantPaneId.FrontXZ,
                RadiantPaneId.SideYZ,
            },
            RadiantLayoutPreset.LargeCamera => new[]
            {
                RadiantPaneId.Camera,
                RadiantPaneId.TopXY,
                RadiantPaneId.FrontXZ,
            },
            _ => new[]
            {
                RadiantPaneId.Camera,
                RadiantPaneAxisInfo.ToPaneId(SingleOrthoAxis),
            },
        };
    }

    private static bool IsPaneInPreset(RadiantPaneId pane, RadiantLayoutPreset preset, RadiantPaneAxis singleAxis)
    {
        if (pane == RadiantPaneId.Camera)
            return true;

        return preset switch
        {
            RadiantLayoutPreset.Quad2x2 => true,
            RadiantLayoutPreset.LargeCamera => pane is RadiantPaneId.TopXY or RadiantPaneId.FrontXZ,
            _ => pane == RadiantPaneAxisInfo.ToPaneId(singleAxis),
        };
    }
}

/// <summary>
/// Pure 2D orthographic viewport projection (world ↔ screen), smooth panning, cursor-anchored zooming,
/// optional depth-slab filtering, and adaptive grid spacing for one Radiant flat pane (backlog R1–R3).
/// </summary>
public sealed class OrthoPaneViewport
{
    public const float MinUnitsPerPixel = 0.05f;
    public const float MaxUnitsPerPixel = 64f;
    public const float DefaultUnitsPerPixel = 2f;

    private float _unitsPerPixel = DefaultUnitsPerPixel;

    public OrthoPaneViewport(RadiantPaneAxis axis, Vector2 center = default, float unitsPerPixel = DefaultUnitsPerPixel)
    {
        Axis = axis;
        Center = center;
        UnitsPerPixel = unitsPerPixel;
    }

    public RadiantPaneAxis Axis { get; set; }

    /// <summary>Viewport center in the pane's 2D world coordinates <c>(u, v)</c>.</summary>
    public Vector2 Center { get; set; }

    /// <summary>Quake world units spanned by one screen pixel (smaller = zoomed in closer).</summary>
    public float UnitsPerPixel
    {
        get => _unitsPerPixel;
        set
        {
            if (float.IsFinite(value) && value > 0f)
                _unitsPerPixel = Math.Clamp(value, MinUnitsPerPixel, MaxUnitsPerPixel);
        }
    }

    /// <summary>Optional lower depth bound along <see cref="RadiantPaneAxisInfo.DepthAxis"/>.</summary>
    public float? SlabMin { get; set; }

    /// <summary>Optional upper depth bound along <see cref="RadiantPaneAxisInfo.DepthAxis"/>.</summary>
    public float? SlabMax { get; set; }

    /// <summary>Zoom percentage where <c>1.0 u/px = 100%</c>.</summary>
    public float ZoomPercent => 100f / _unitsPerPixel;

    public string FormatZoomReadout()
    {
        float pct = ZoomPercent;
        return pct >= 10f
            ? string.Create(CultureInfo.InvariantCulture, $"{pct:0}%")
            : string.Create(CultureInfo.InvariantCulture, $"{pct:0.#}%");
    }

    /// <summary>Project a 3D Quake-space point into screen pixels inside <paramref name="rect"/>.</summary>
    public Vector2 WorldToScreen(Vector3 world, Rect2D rect)
        => World2DToScreen(RadiantPaneAxisInfo.Project2D(Axis, world), rect);

    /// <summary>Project 2D plane coordinates <c>(u, v)</c> into screen pixels inside <paramref name="rect"/>.</summary>
    public Vector2 World2DToScreen(Vector2 uv, Rect2D rect)
    {
        Vector2 c = rect.Center;
        return new Vector2(
            c.X + (uv.X - Center.X) / _unitsPerPixel,
            c.Y - (uv.Y - Center.Y) / _unitsPerPixel);
    }

    /// <summary>Unproject a screen pixel coordinate inside <paramref name="rect"/> to 2D plane coordinates <c>(u, v)</c>.</summary>
    public Vector2 ScreenToWorld2D(Vector2 screen, Rect2D rect)
    {
        Vector2 c = rect.Center;
        return new Vector2(
            Center.X + (screen.X - c.X) * _unitsPerPixel,
            Center.Y - (screen.Y - c.Y) * _unitsPerPixel);
    }

    /// <summary>Unproject a screen pixel coordinate inside <paramref name="rect"/> into 3D Quake space at <paramref name="depth"/>.</summary>
    public Vector3 ScreenToWorld(Vector2 screen, Rect2D rect, float depth = 0f)
        => RadiantPaneAxisInfo.Unproject(Axis, ScreenToWorld2D(screen, rect), depth);

    /// <summary>Pan by a screen-space pixel delta so dragged world geometry tracks the cursor 1:1.</summary>
    public void Pan(Vector2 deltaPx)
    {
        if (!float.IsFinite(deltaPx.X) || !float.IsFinite(deltaPx.Y))
            return;
        Center = new Vector2(
            Center.X - deltaPx.X * _unitsPerPixel,
            Center.Y + deltaPx.Y * _unitsPerPixel);
    }

    /// <summary>
    /// Zoom multiplicatively by <paramref name="factor"/> (&lt;1 zooms in, &gt;1 zooms out) while keeping
    /// the world coordinate under <paramref name="screenPt"/> pinned to the exact same screen pixel.
    /// </summary>
    public void ZoomAt(Vector2 screenPt, float factor, Rect2D rect)
    {
        if (!float.IsFinite(factor) || factor <= 0f)
            return;

        Vector2 anchorWorld = ScreenToWorld2D(screenPt, rect);
        float nextUpp = Math.Clamp(_unitsPerPixel * factor, MinUnitsPerPixel, MaxUnitsPerPixel);
        _unitsPerPixel = nextUpp;

        Vector2 c = rect.Center;
        Center = new Vector2(
            anchorWorld.X - (screenPt.X - c.X) * nextUpp,
            anchorWorld.Y + (screenPt.Y - c.Y) * nextUpp);
    }

    /// <summary>True when a depth interval <c>[minW, maxW]</c> overlaps the active floor-filter slab (or no slab is set).</summary>
    public bool IsDepthInSlab(float minW, float maxW)
    {
        if (SlabMin.HasValue && maxW < SlabMin.Value)
            return false;
        if (SlabMax.HasValue && minW > SlabMax.Value)
            return false;
        return true;
    }

    /// <summary>Return the visible <c>(minUV, maxUV)</c> world extents covered by <paramref name="rect"/>.</summary>
    public (Vector2 MinUV, Vector2 MaxUV) GetVisibleWorldBounds(Rect2D rect)
    {
        float halfW = MathF.Max(0f, rect.Width) * 0.5f * _unitsPerPixel;
        float halfH = MathF.Max(0f, rect.Height) * 0.5f * _unitsPerPixel;
        return (
            new Vector2(Center.X - halfW, Center.Y - halfH),
            new Vector2(Center.X + halfW, Center.Y + halfH));
    }

    /// <summary>Center and zoom the viewport to frame a 3D bounding box inside <paramref name="rect"/>.</summary>
    public void FrameBounds(Vector3 mins, Vector3 maxs, Rect2D rect, float paddingFraction = 0.2f)
    {
        Vector2 lo = RadiantPaneAxisInfo.Project2D(Axis, mins);
        Vector2 hi = RadiantPaneAxisInfo.Project2D(Axis, maxs);
        Vector2 minUV = Vector2.Min(lo, hi);
        Vector2 maxUV = Vector2.Max(lo, hi);

        Center = (minUV + maxUV) * 0.5f;
        if (!rect.IsValid)
            return;

        float pad = 1f + Math.Clamp(paddingFraction, 0f, 1f) * 2f;
        float spanU = MathF.Max(64f, (maxUV.X - minUV.X) * pad);
        float spanV = MathF.Max(64f, (maxUV.Y - minUV.Y) * pad);
        UnitsPerPixel = MathF.Max(spanU / rect.Width, spanV / rect.Height);
    }

    /// <summary>
    /// Compute adaptive minor and major grid spacings in world units so grid lines never collapse into
    /// unreadable density when zoomed far out.
    /// </summary>
    public (float MinorStep, float MajorStep) ComputeAdaptiveGridStep(
        float visualGridSize,
        int majorInterval = 8,
        float minMinorPixels = 10f)
    {
        float step = visualGridSize > 0f && float.IsFinite(visualGridSize) ? visualGridSize : 64f;
        int interval = Math.Clamp(majorInterval, 2, 32);
        float minPx = MathF.Max(4f, minMinorPixels);

        while (step / _unitsPerPixel < minPx && step < 16384f)
            step *= 2f;

        return (step, step * interval);
    }

    /// <summary>Format a coordinate ruler tick label in either Quake units or metres.</summary>
    public static string FormatRulerTick(float worldCoord, EditorUnitMode unitMode)
    {
        if (!float.IsFinite(worldCoord))
            return "0";
        if (MathF.Abs(worldCoord) < 0.05f)
            worldCoord = 0f;

        if (unitMode == EditorUnitMode.Metres)
        {
            float m = worldCoord / EditorDragReadoutModel.QuakeUnitsPerMetre;
            return string.Create(CultureInfo.InvariantCulture, $"{m:0.#}m");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{worldCoord:0.#}");
    }
}

/// <summary>
/// Atomically translate a mixed selection of brushes, patches, and entities in a single undo step and
/// co-editing wire op (backlog R3). Deduplicates brush-entity-owned geometry so owned brushes never
/// translate twice when both an entity and one of its brushes are selected.
/// </summary>
public sealed class MoveSelectionOp : IVmapOp
{
    private readonly int[] _brushIds;
    private readonly int[] _patchIds;
    private readonly int[] _entityIds;
    private readonly int[] _pointEntities;
    private readonly Vector3 _delta;
    private readonly bool _textureLock;

    public MoveSelectionOp(
        IReadOnlyList<int> brushIds,
        IReadOnlyList<int> patchIds,
        IReadOnlyList<int> entityIds,
        Vector3 delta,
        bool textureLock = true,
        VmapDocument? doc = null)
    {
        ArgumentNullException.ThrowIfNull(brushIds);
        ArgumentNullException.ThrowIfNull(patchIds);
        ArgumentNullException.ThrowIfNull(entityIds);

        _delta = delta;
        _textureLock = textureLock;

        var brushes = new List<int>(brushIds.Count);
        foreach (int id in brushIds)
            if (id != 0 && !brushes.Contains(id))
                brushes.Add(id);

        var patches = new List<int>(patchIds.Count);
        foreach (int id in patchIds)
            if (id != 0 && !patches.Contains(id))
                patches.Add(id);

        var entities = new List<int>(entityIds.Count);
        foreach (int id in entityIds)
            if (id != 0 && !entities.Contains(id))
                entities.Add(id);

        var points = new List<int>();
        if (doc is not null)
        {
            foreach (int id in entities)
            {
                if (doc.FindEntity(id) is not { } e)
                    continue;
                if (!e.IsBrushEntity)
                {
                    points.Add(id);
                    continue;
                }
                foreach (int bid in e.BrushIds)
                    if (!brushes.Contains(bid))
                        brushes.Add(bid);
                foreach (int pid in e.PatchIds)
                    if (!patches.Contains(pid))
                        patches.Add(pid);
            }
        }
        else
        {
            points.AddRange(entities);
        }

        _brushIds = brushes.ToArray();
        _patchIds = patches.ToArray();
        _entityIds = entities.ToArray();
        _pointEntities = points.ToArray();
    }

    public IReadOnlyList<int> TouchedBrushIds => _brushIds;
    public IReadOnlyList<int> TouchedPatchIds => _patchIds;
    public IReadOnlyList<int> TouchedEntityIds => _entityIds;

    /// <summary>Raw entity ids declared on this op (for wire serialization).</summary>
    public IReadOnlyList<int> EntityIds => _entityIds;

    /// <summary>Translation applied to every selected object.</summary>
    public Vector3 Delta => _delta;

    /// <summary>Whether brush face texture alignment moves with the geometry.</summary>
    public bool TextureLock => _textureLock;

    public string Describe()
    {
        int total = _brushIds.Length + _patchIds.Length + _pointEntities.Length;
        if (total == 1)
        {
            if (_brushIds.Length == 1) return "Move 1 brush";
            if (_patchIds.Length == 1) return "Move 1 patch";
            return "Move 1 entity";
        }
        return $"Move {total} objects";
    }

    public bool Apply(VmapDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_delta == Vector3.Zero)
            return false;

        // Resolve and validate every target up front so a missing id never partially mutates the map.
        var brushes = new List<int>(_brushIds.Length);
        foreach (int id in _brushIds)
        {
            if (doc.FindBrush(id) is null)
                return false;
            brushes.Add(id);
        }

        var patches = new List<int>(_patchIds.Length);
        foreach (int id in _patchIds)
        {
            if (doc.FindPatch(id) is null)
                return false;
            patches.Add(id);
        }

        var pointEntities = new List<VmapEntity>();
        foreach (int id in _entityIds)
        {
            if (doc.FindEntity(id) is not { } e)
                return false;
            if (e.IsBrushEntity)
            {
                foreach (int bid in e.BrushIds)
                    if (!brushes.Contains(bid))
                        brushes.Add(bid);
                foreach (int pid in e.PatchIds)
                    if (!patches.Contains(pid))
                        patches.Add(pid);
            }
            else
            {
                pointEntities.Add(e);
            }
        }

        if (brushes.Count == 0 && patches.Count == 0 && pointEntities.Count == 0)
            return false;

        if (brushes.Count > 0 && !new TranslateBrushesOp(brushes, _delta, _textureLock).Apply(doc))
            return false;

        if (patches.Count > 0 && !new TranslatePatchesOp(patches, _delta).Apply(doc))
            return false;

        foreach (VmapEntity e in pointEntities)
            e.SetOrigin(e.Origin() + _delta);

        return true;
    }
}

/// <summary>
/// Pure Godot-free NetRadiant-style 2D mouse interaction engine shared across all orthographic panes in
/// the Radiant workspace (overhaul plan §7, backlog R3).
///
/// Implements NetRadiantWeb's flat-view interaction rules without coupling to Godot:
/// <list type="bullet">
///   <item>Plain LMB click selects brushes, patches, and entities; repeat clicks at the same screen spot
///         cycle through stacked overlapping objects along the projection depth axis.</item>
///   <item>Shift+LMB click toggles/adds to the active selection.</item>
///   <item>LMB drag in empty space (with nothing selected, or in Brush Create mode) draws out a grid-snapped
///         box brush using <see cref="ActiveMaterial"/> and <see cref="LastBrushThickness"/> (<see cref="AddObjectsOp"/>).</item>
///   <item>LMB drag starting inside selection bounds moves the selection grid-snapped in the pane's 2D plane
///         (<see cref="MoveSelectionOp"/>).</item>
///   <item>LMB drag starting outside selection bounds stretches the nearest side or corner grid-snapped
///         (<see cref="ScaleSelectionOp"/>), with <see cref="HoverActionPreview"/> announcing the target
///         side/corner and cursor shape before the mouse button is pressed.</item>
///   <item>Clip mode places 2 grid-snapped clip points defining an axis-aligned cutting plane and splits
///         selected brushes (<see cref="ClipSelectionOp"/> / <see cref="ClipBrushOp"/>).</item>
///   <item>Rotate and Scale tool modes expose 2D ring and corner handles.</item>
///   <item>RMB/MMB drag pans smoothly; wheel zooms cleanly toward the cursor.</item>
/// </list>
/// </summary>
public sealed class EditorRadiantInteraction
{
    public const string DefaultMaterial = "textures/exx/base_wall01";

    private readonly List<Vector3> _clipPoints = new(2);

    // Pending click / active drag tracking
    private bool _lmbDown;
    private bool _panning;
    private RadiantPaneAxis _pressAxis;
    private Vector2 _pressScreenPos;
    private Vector2 _pressWorld2D;
    private Vector2 _currentWorld2D;
    private RadiantDragMode _armedDragMode;
    private RadiantStretchHandle _armedHandle;
    private Vector3 _dragOrigMins;
    private Vector3 _dragOrigMaxs;
    private Vector3 _dragGhostMins;
    private Vector3 _dragGhostMaxs;
    private Vector3 _dragDelta;
    private float _dragRotationDeg;
    private Vector3 _dragRotationPivot;
    private float _dragStartAngleRad;
    private Vector3 _dragScaleFactors = Vector3.One;
    private Vector3 _dragScalePivot;
    private float _dragStartRadius;
    private int _activeClipPointIndex = -1;
    private string? _armedRefusal;

    // Stacked click-cycling memory
    private RadiantPaneAxis? _lastClickAxis;
    private Vector2 _lastClickScreenPos;
    private List<VmapSelection> _lastClickCandidates = new();
    private int _lastClickCycleIndex = -1;

    /// <summary>Alignment grid snap spacing in Quake units.</summary>
    public float SnapGridSize { get; set; } = 16f;

    /// <summary>When true, brush creation, moves, stretches, and clip points snap to <see cref="SnapGridSize"/>.</summary>
    public bool GridSnapEnabled { get; set; } = true;

    /// <summary>When true, brush moves/stretches/rotations preserve texture alignment.</summary>
    public bool TextureLock { get; set; } = true;

    /// <summary>Backed by <c>cl_editor_radiant_classic_click</c>: when true, Shift+Click is required to select.</summary>
    public bool ClassicShiftClick { get; set; }

    /// <summary>Clicking one member of a named group selects the entire group (<c>cl_editor_group_select</c>).</summary>
    public bool GroupSelectEnabled { get; set; } = true;

    /// <summary>Shader/material applied to newly drawn brushes.</summary>
    public string ActiveMaterial { get; set; } = DefaultMaterial;

    /// <summary>Thickness along the projection depth axis for newly drawn brushes (remembered from last brush).</summary>
    public float LastBrushThickness { get; set; } = 64f;

    /// <summary>Depth-axis baseline (min coordinate along depth axis) for newly drawn brushes.</summary>
    public float LastBrushDepthMin { get; set; }

    /// <summary>Angle snap step in degrees during 2D rotate-handle drags.</summary>
    public float RotationSnapDegrees { get; set; } = 15f;

    /// <summary>Currently active editor tool (synced from <c>EditorController.Tool</c>).</summary>
    public EditorTool ActiveTool { get; set; } = EditorTool.Select;

    /// <summary>Currently active editor mode (synced from <c>EditorController.Mode</c>).</summary>
    public ToolMode ActiveMode { get; set; } = ToolMode.Move;

    /// <summary>Which side(s) of the clip plane to keep when committing a 2D clip.</summary>
    public ClipKeep ClipKeep { get; set; } = ClipKeep.Back;

    /// <summary>Unit display mode (<c>cl_editor_units</c>) for live drag status strings.</summary>
    public EditorUnitMode UnitMode { get; set; } = EditorUnitMode.GameUnits;

    /// <summary>Minimum mouse travel in pixels before an LMB press transitions from click to drag.</summary>
    public float ClickDragThresholdPx { get; set; } = 4f;

    /// <summary>Screen-space radius within which repeated clicks cycle through stacked overlapping objects.</summary>
    public float StackedCycleRadiusPx { get; set; } = 6f;

    /// <summary>Screen-space tolerance for picking thin brush edges, patches, and entity icons.</summary>
    public float PickTolerancePx { get; set; } = 6f;

    /// <summary>Screen-space grab radius for corner/edge stretch, scale, and rotate handles.</summary>
    public float HandleHitRadiusPx { get; set; } = 8f;

    /// <summary>Currently active drag gesture (or <see cref="RadiantDragMode.None"/> when idle).</summary>
    public RadiantDragMode DragMode { get; private set; } = RadiantDragMode.None;

    /// <summary>Axis of the pane currently owning an active drag, or null when idle.</summary>
    public RadiantPaneAxis? ActiveDragAxis { get; private set; }

    /// <summary>Most recent plain-English status line message (hover preview, active drag, commit, or refusal).</summary>
    public RadiantActionStatus LastStatus { get; private set; } = RadiantActionStatus.Idle;

    /// <summary>Most recent hover hit-test prediction.</summary>
    public RadiantHoverPreview LastHover { get; private set; }

    /// <summary>Placed 2D clip points (0, 1, or 2).</summary>
    public IReadOnlyList<Vector3> ClipPoints => _clipPoints;

    /// <summary>Pane axis in which the current <see cref="ClipPoints"/> were placed.</summary>
    public RadiantPaneAxis? ClipAxis { get; private set; }

    /// <summary>True when two clip points define a valid cutting plane ready to commit.</summary>
    public bool HasPendingClip => _clipPoints.Count >= 2 && ClipAxis.HasValue && TryGetClipPlane(out _);

    /// <summary>Snapshot of live drag ghost geometry for 2D canvas drawing.</summary>
    public RadiantDragPreview DragPreview => new()
    {
        Mode = DragMode,
        Axis = ActiveDragAxis ?? RadiantPaneAxis.TopXY,
        Active = DragMode != RadiantDragMode.None && DragMode != RadiantDragMode.Pan,
        HasBounds = DragMode is RadiantDragMode.CreateBrush or RadiantDragMode.MoveSelection
            or RadiantDragMode.StretchEdge or RadiantDragMode.StretchCorner or RadiantDragMode.ScaleHandle,
        OriginalMins = _dragOrigMins,
        OriginalMaxs = _dragOrigMaxs,
        GhostMins = _dragGhostMins,
        GhostMaxs = _dragGhostMaxs,
        Delta = _dragDelta,
        RotationDegrees = _dragRotationDeg,
        RotationPivot = _dragRotationPivot,
        ScaleFactors = _dragScaleFactors,
        ScalePivot = _dragScalePivot,
        ActiveHandle = _armedHandle,
    };

    /// <summary>Snap a single scalar coordinate to the active alignment grid when grid snap is enabled.</summary>
    public float SnapValue(float value)
    {
        if (!GridSnapEnabled || SnapGridSize <= 0f || !float.IsFinite(SnapGridSize))
            return value;
        return MathF.Round(value / SnapGridSize) * SnapGridSize;
    }

    public Vector2 Snap2D(Vector2 uv) => new(SnapValue(uv.X), SnapValue(uv.Y));

    /// <summary>Discard any in-flight drag without mutating the document.</summary>
    public RadiantActionStatus CancelDrag()
    {
        bool hadDrag = DragMode != RadiantDragMode.None || _lmbDown || _panning;
        _lmbDown = false;
        _panning = false;
        DragMode = RadiantDragMode.None;
        ActiveDragAxis = null;
        _armedDragMode = RadiantDragMode.None;
        _armedHandle = RadiantStretchHandle.None;
        _armedRefusal = null;
        _activeClipPointIndex = -1;

        LastStatus = hadDrag
            ? new RadiantActionStatus("Drag cancelled", EditorStatusTone.Neutral)
            : RadiantActionStatus.Idle;
        return LastStatus;
    }

    /// <summary>Clear placed 2D clip points.</summary>
    public void ClearClipPoints()
    {
        _clipPoints.Clear();
        ClipAxis = null;
        _activeClipPointIndex = -1;
        LastStatus = new RadiantActionStatus("Clip points cleared", EditorStatusTone.Neutral);
    }

    /// <summary>
    /// Evaluate what clicking or dragging at <paramref name="screenPos"/> will do BEFORE the user presses
    /// the mouse button. Drives both the cursor shape and the self-explaining status line.
    /// </summary>
    public RadiantHoverPreview HoverActionPreview(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(viewport);

        List<VmapSelection> candidates = PickCandidatesAt(session.Document, viewport, rect, screenPos, visibility, defs);
        VmapSelection topHit = candidates.Count > 0 ? candidates[0] : VmapSelection.None;

        // Clip tool preview
        if (ActiveTool == EditorTool.Clip)
        {
            List<int> selBrushes = session.SelectedBrushIds();
            if (selBrushes.Count == 0)
            {
                var refusal = new RadiantActionStatus(
                    "Cannot clip: select one or more brushes first",
                    EditorStatusTone.Bad,
                    RadiantDragMode.ClipPoints,
                    RadiantCursorHint.Default,
                    IsRefusal: true);
                return StoreHover(new RadiantHoverPreview(
                    RadiantDragMode.ClipPoints, RadiantStretchHandle.None, RadiantCursorHint.Default, topHit, refusal, candidates.Count));
            }

            string clipMsg = _clipPoints.Count switch
            {
                0 => "Click to place clip point 1",
                1 => "Click to place clip point 2",
                _ => "Press Enter to clip (Shift+Enter splits both, Ctrl+Enter flips) or click to adjust points",
            };
            var clipStatus = new RadiantActionStatus(clipMsg, EditorStatusTone.Info, RadiantDragMode.ClipPoints, RadiantCursorHint.Crosshair);
            return StoreHover(new RadiantHoverPreview(
                RadiantDragMode.ClipPoints, RadiantStretchHandle.None, RadiantCursorHint.Crosshair, topHit, clipStatus, candidates.Count));
        }

        bool hasSelectionBounds = TryGetSelectionBounds(session, defs, out Vector3 selMins, out Vector3 selMaxs);
        bool forceBrushCreate = ActiveTool == EditorTool.Brush && ActiveMode == ToolMode.Create;

        if (!hasSelectionBounds || forceBrushCreate)
        {
            string gridLabel = GridSnapEnabled ? $" ({FormatDim(SnapGridSize)} grid)" : string.Empty;
            string msg = !topHit.IsEmpty && !forceBrushCreate
                ? $"Click to select {DescribeTarget(session.Document, topHit)}, or drag to draw new brush{gridLabel}"
                : $"Drag to draw new brush{gridLabel}";
            var status = new RadiantActionStatus(msg, EditorStatusTone.Info, RadiantDragMode.CreateBrush, RadiantCursorHint.Crosshair);
            return StoreHover(new RadiantHoverPreview(
                RadiantDragMode.CreateBrush, RadiantStretchHandle.None, RadiantCursorHint.Crosshair, topHit, status, candidates.Count));
        }

        // Compute screen rect of current selection in this pane.
        Rect2D selScreenRect = ProjectBoundsToScreenRect(viewport, rect, selMins, selMaxs);

        // Rotate mode ring check
        if (ActiveMode == ToolMode.Rotate)
        {
            float ringRadius = ComputeRotateRingRadiusPx(selScreenRect);
            float distFromCenter = Vector2.Distance(screenPos, selScreenRect.Center);
            bool onRingOrOutside = distFromCenter >= ringRadius - HandleHitRadiusPx || !selScreenRect.Contains(screenPos);
            if (onRingOrOutside)
            {
                string axisName = RadiantPaneAxisInfo.DepthName(viewport.Axis);
                var rotStatus = new RadiantActionStatus(
                    $"Drag to rotate selection around {axisName} axis",
                    EditorStatusTone.Accent,
                    RadiantDragMode.RotateHandle,
                    RadiantCursorHint.Rotate);
                return StoreHover(new RadiantHoverPreview(
                    RadiantDragMode.RotateHandle, RadiantStretchHandle.None, RadiantCursorHint.Rotate, topHit, rotStatus, candidates.Count));
            }
        }

        // Scale mode handle check
        if (ActiveMode == ToolMode.Scale)
        {
            RadiantStretchHandle scaleHandle = HitTestHandleBoxes(screenPos, selScreenRect, HandleHitRadiusPx);
            if (scaleHandle != RadiantStretchHandle.None || !selScreenRect.Contains(screenPos))
            {
                RadiantStretchHandle effective = scaleHandle != RadiantStretchHandle.None
                    ? scaleHandle
                    : ClassifyOutsideHandle(screenPos, selScreenRect);
                RadiantCursorHint scaleCursor = RadiantPaneAxisInfo.CursorForHandle(effective);
                if (!CanStretchOrScaleSelection(session))
                {
                    var refusal = new RadiantActionStatus(
                        "Cannot scale: single point entity has a fixed size",
                        EditorStatusTone.Warn,
                        RadiantDragMode.ScaleHandle,
                        RadiantCursorHint.Default,
                        IsRefusal: true);
                    return StoreHover(new RadiantHoverPreview(
                        RadiantDragMode.ScaleHandle, effective, RadiantCursorHint.Default, topHit, refusal, candidates.Count));
                }

                var scaleStatus = new RadiantActionStatus(
                    $"Drag to scale selection from {RadiantPaneAxisInfo.HandleLabel(viewport.Axis, effective)}",
                    EditorStatusTone.Accent,
                    RadiantDragMode.ScaleHandle,
                    scaleCursor);
                return StoreHover(new RadiantHoverPreview(
                    RadiantDragMode.ScaleHandle, effective, scaleCursor, topHit, scaleStatus, candidates.Count));
            }
        }

        // Explicit perimeter handle check (corners & edge midpoints) biased slightly outward so small
        // selections still keep an interior move zone.
        RadiantStretchHandle directHandle = HitTestHandleBoxes(screenPos, selScreenRect, HandleHitRadiusPx);
        bool insideMoveZone = selScreenRect.Contains(screenPos) && directHandle == RadiantStretchHandle.None;

        if (insideMoveZone)
        {
            var moveStatus = new RadiantActionStatus(
                "Drag to move selection",
                EditorStatusTone.Info,
                RadiantDragMode.MoveSelection,
                RadiantCursorHint.Move);
            return StoreHover(new RadiantHoverPreview(
                RadiantDragMode.MoveSelection, RadiantStretchHandle.None, RadiantCursorHint.Move, topHit, moveStatus, candidates.Count));
        }

        // Outside selection bounds (or directly over an edge/corner handle): NetRadiant signature stretch!
        RadiantStretchHandle stretchHandle = directHandle != RadiantStretchHandle.None
            ? directHandle
            : ClassifyOutsideHandle(screenPos, selScreenRect);
        bool isCorner = RadiantPaneAxisInfo.IsCorner(stretchHandle);
        RadiantDragMode stretchMode = isCorner ? RadiantDragMode.StretchCorner : RadiantDragMode.StretchEdge;
        RadiantCursorHint cursor = RadiantPaneAxisInfo.CursorForHandle(stretchHandle);

        if (!CanStretchOrScaleSelection(session))
        {
            var refusal = new RadiantActionStatus(
                "Cannot stretch: no resizable brush selected (drag inside to move)",
                EditorStatusTone.Warn,
                stretchMode,
                RadiantCursorHint.Default,
                IsRefusal: true);
            return StoreHover(new RadiantHoverPreview(
                stretchMode, stretchHandle, RadiantCursorHint.Default, topHit, refusal, candidates.Count));
        }

        string label = RadiantPaneAxisInfo.HandleLabel(viewport.Axis, stretchHandle);
        var stretchStatus = new RadiantActionStatus(
            $"Drag to stretch {label}",
            EditorStatusTone.Accent,
            stretchMode,
            cursor);
        return StoreHover(new RadiantHoverPreview(
            stretchMode, stretchHandle, cursor, topHit, stretchStatus, candidates.Count));
    }

    /// <summary>
    /// Collect every visible brush, patch, and point entity overlapping <paramref name="screenPos"/> in
    /// <paramref name="viewport"/>, ordered front-to-back along the projection axis so repeat clicks cycle
    /// predictably through stacked geometry.
    /// </summary>
    public List<VmapSelection> PickCandidatesAt(
        VmapDocument doc,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(viewport);

        float worldTol = MathF.Max(1f, PickTolerancePx * viewport.UnitsPerPixel);
        Vector2 worldPt = viewport.ScreenToWorld2D(screenPos, rect);
        float depthSign = RadiantPaneAxisInfo.ViewerDepthSign(viewport.Axis);
        var hits = new List<(VmapSelection Sel, float SortDepth, int Priority, int StableId)>();

        // 1) Point entities (small diamond/box icons with screen-space minimum hit radius)
        float entityMinWorldRadius = MathF.Max(8f, 9f * viewport.UnitsPerPixel);
        foreach (VmapEntity e in doc.Entities)
        {
            if (e.IsBrushEntity || string.Equals(e.ClassName, "worldspawn", StringComparison.OrdinalIgnoreCase))
                continue;
            if (visibility is not null && !visibility.IsEntityVisible(e))
                continue;

            Vector3 origin = e.Origin();
            EntityClassDef def = defs?.GetOrPlaceholder(e.ClassName) ?? new EntityClassDef { Name = e.ClassName };
            Vector3 lo3 = origin + def.DrawMins;
            Vector3 hi3 = origin + def.DrawMaxs;
            float minW = MathF.Min(RadiantPaneAxisInfo.Depth(viewport.Axis, lo3), RadiantPaneAxisInfo.Depth(viewport.Axis, hi3));
            float maxW = MathF.Max(RadiantPaneAxisInfo.Depth(viewport.Axis, lo3), RadiantPaneAxisInfo.Depth(viewport.Axis, hi3));
            if (!viewport.IsDepthInSlab(minW, maxW))
                continue;

            Vector2 c = RadiantPaneAxisInfo.Project2D(viewport.Axis, origin);
            Vector2 bLo = RadiantPaneAxisInfo.Project2D(viewport.Axis, lo3);
            Vector2 bHi = RadiantPaneAxisInfo.Project2D(viewport.Axis, hi3);
            Vector2 min2 = Vector2.Min(bLo, bHi);
            Vector2 max2 = Vector2.Max(bLo, bHi);
            min2 = Vector2.Min(min2, c - new Vector2(entityMinWorldRadius));
            max2 = Vector2.Max(max2, c + new Vector2(entityMinWorldRadius));

            if (worldPt.X >= min2.X - worldTol && worldPt.X <= max2.X + worldTol
                && worldPt.Y >= min2.Y - worldTol && worldPt.Y <= max2.Y + worldTol)
            {
                float d = RadiantPaneAxisInfo.Depth(viewport.Axis, origin) * depthSign;
                hits.Add((VmapSelection.OfEntity(e.Id), d, Priority: 1, e.Id));
            }
        }

        // 2) Brushes (exact projected 2D face winding polygon hit-test + edge proximity)
        foreach (VmapBrush b in doc.Brushes)
        {
            if (visibility is not null && !visibility.IsBrushVisible(b))
                continue;
            if (!VmapWinding.TryGetBounds(b, out Vector3 lo3, out Vector3 hi3))
                continue;

            float minW = MathF.Min(RadiantPaneAxisInfo.Depth(viewport.Axis, lo3), RadiantPaneAxisInfo.Depth(viewport.Axis, hi3));
            float maxW = MathF.Max(RadiantPaneAxisInfo.Depth(viewport.Axis, lo3), RadiantPaneAxisInfo.Depth(viewport.Axis, hi3));
            if (!viewport.IsDepthInSlab(minW, maxW))
                continue;

            Vector2 bLo = RadiantPaneAxisInfo.Project2D(viewport.Axis, lo3);
            Vector2 bHi = RadiantPaneAxisInfo.Project2D(viewport.Axis, hi3);
            Vector2 min2 = Vector2.Min(bLo, bHi);
            Vector2 max2 = Vector2.Max(bLo, bHi);
            if (worldPt.X < min2.X - worldTol || worldPt.X > max2.X + worldTol
                || worldPt.Y < min2.Y - worldTol || worldPt.Y > max2.Y + worldTol)
            {
                continue;
            }

            if (BrushContainsProjectedPoint(b, viewport.Axis, worldPt, worldTol))
            {
                // Frontmost depth of this brush toward the viewer
                float frontDepth = depthSign > 0f ? maxW : -minW;
                hits.Add((VmapSelection.OfBrush(b.Id), frontDepth, Priority: 0, b.Id));
            }
        }

        // 3) Bezier patches
        foreach (VmapPatch p in doc.Patches)
        {
            if (visibility is not null && !visibility.IsPatchVisible(p))
                continue;
            if (p.Controls.Count == 0)
                continue;

            Vector3 lo3 = p.Controls[0], hi3 = p.Controls[0];
            for (int i = 1; i < p.Controls.Count; i++)
            {
                lo3 = Vector3.Min(lo3, p.Controls[i]);
                hi3 = Vector3.Max(hi3, p.Controls[i]);
            }

            float minW = MathF.Min(RadiantPaneAxisInfo.Depth(viewport.Axis, lo3), RadiantPaneAxisInfo.Depth(viewport.Axis, hi3));
            float maxW = MathF.Max(RadiantPaneAxisInfo.Depth(viewport.Axis, lo3), RadiantPaneAxisInfo.Depth(viewport.Axis, hi3));
            if (!viewport.IsDepthInSlab(minW, maxW))
                continue;

            Vector2 bLo = RadiantPaneAxisInfo.Project2D(viewport.Axis, lo3);
            Vector2 bHi = RadiantPaneAxisInfo.Project2D(viewport.Axis, hi3);
            Vector2 min2 = Vector2.Min(bLo, bHi);
            Vector2 max2 = Vector2.Max(bLo, bHi);
            if (worldPt.X >= min2.X - worldTol && worldPt.X <= max2.X + worldTol
                && worldPt.Y >= min2.Y - worldTol && worldPt.Y <= max2.Y + worldTol)
            {
                float frontDepth = depthSign > 0f ? maxW : -minW;
                hits.Add((VmapSelection.OfPatch(p.Id), frontDepth, Priority: 0, p.Id));
            }
        }

        // Sort front-to-back (highest SortDepth first); entities tie-break slightly ahead of enclosing rooms;
        // deterministic StableId tie-breaker so stacked cycling order never jitters.
        hits.Sort((a, b) =>
        {
            int cmp = b.SortDepth.CompareTo(a.SortDepth);
            if (cmp != 0) return cmp;
            cmp = b.Priority.CompareTo(a.Priority);
            if (cmp != 0) return cmp;
            return a.StableId.CompareTo(b.StableId);
        });

        var result = new List<VmapSelection>(hits.Count);
        for (int i = 0; i < hits.Count; i++)
            result.Add(hits[i].Sel);
        return result;
    }

    public RadiantInteractionResult OnMouseDown(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        RadiantMouseButton button,
        RadiantModifiers modifiers = default,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(viewport);

        // RMB or MMB starts panning (or cancels an active LMB drag if RMB is pressed mid-drag).
        if (button is RadiantMouseButton.Right or RadiantMouseButton.Middle)
        {
            if (button == RadiantMouseButton.Right && DragMode != RadiantDragMode.None && DragMode != RadiantDragMode.Pan)
            {
                RadiantActionStatus cancelled = CancelDrag();
                return new RadiantInteractionResult(true, cancelled, NeedsRedraw: true);
            }

            _panning = true;
            DragMode = RadiantDragMode.Pan;
            ActiveDragAxis = viewport.Axis;
            LastStatus = new RadiantActionStatus(
                $"Panning {RadiantPaneAxisInfo.Title(viewport.Axis)} view",
                EditorStatusTone.Info,
                RadiantDragMode.Pan,
                RadiantCursorHint.Pan);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
        }

        if (button != RadiantMouseButton.Left)
            return new RadiantInteractionResult(false, LastStatus);

        // Clip tool handles clicks immediately to place/reposition clip points.
        if (ActiveTool == EditorTool.Clip)
            return HandleClipMouseDown(session, viewport, rect, screenPos, defs);

        RadiantHoverPreview preview = HoverActionPreview(session, viewport, rect, screenPos, visibility, defs);

        _lmbDown = true;
        _pressAxis = viewport.Axis;
        _pressScreenPos = screenPos;
        _pressWorld2D = viewport.ScreenToWorld2D(screenPos, rect);
        _currentWorld2D = _pressWorld2D;
        _armedDragMode = preview.PredictedDragMode;
        _armedHandle = preview.StretchHandle;
        _armedRefusal = preview.Status.IsRefusal ? preview.Status.Message : null;

        if (TryGetSelectionBounds(session, defs, out Vector3 mins, out Vector3 maxs))
        {
            _dragOrigMins = mins;
            _dragOrigMaxs = maxs;
            _dragGhostMins = mins;
            _dragGhostMaxs = maxs;
            _dragRotationPivot = (mins + maxs) * 0.5f;
            _dragScalePivot = _dragRotationPivot;
            Vector2 center2 = RadiantPaneAxisInfo.Project2D(viewport.Axis, _dragRotationPivot);
            Vector2 toStart = _pressWorld2D - center2;
            _dragStartAngleRad = MathF.Atan2(toStart.Y, toStart.X);
            _dragStartRadius = MathF.Max(1f, toStart.Length());
        }

        return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
    }

    public RadiantInteractionResult OnMouseMove(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        Vector2 deltaPx,
        RadiantModifiers modifiers = default,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(viewport);

        if (_panning && DragMode == RadiantDragMode.Pan)
        {
            viewport.Pan(deltaPx);
            LastStatus = new RadiantActionStatus(
                $"Panning {RadiantPaneAxisInfo.Title(viewport.Axis)} view",
                EditorStatusTone.Info,
                RadiantDragMode.Pan,
                RadiantCursorHint.Pan);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
        }

        if (DragMode == RadiantDragMode.ClipPoints && _activeClipPointIndex >= 0 && _activeClipPointIndex < _clipPoints.Count)
        {
            Vector2 snapped = Snap2D(viewport.ScreenToWorld2D(screenPos, rect));
            float depth = RadiantPaneAxisInfo.Depth(viewport.Axis, _clipPoints[_activeClipPointIndex]);
            _clipPoints[_activeClipPointIndex] = RadiantPaneAxisInfo.Unproject(viewport.Axis, snapped, depth);
            LastStatus = new RadiantActionStatus(
                $"Moving clip point {_activeClipPointIndex + 1} to {FormatCoord2D(viewport.Axis, snapped)}",
                EditorStatusTone.Info,
                RadiantDragMode.ClipPoints,
                RadiantCursorHint.Crosshair);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
        }

        if (!_lmbDown)
        {
            RadiantHoverPreview hover = HoverActionPreview(session, viewport, rect, screenPos, visibility, defs);
            return new RadiantInteractionResult(false, hover.Status, NeedsRedraw: false);
        }

        // Only engage drag once pointer crosses ClickDragThresholdPx.
        if (DragMode == RadiantDragMode.None)
        {
            if (Vector2.Distance(screenPos, _pressScreenPos) < ClickDragThresholdPx)
                return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);

            if (!string.IsNullOrEmpty(_armedRefusal))
            {
                LastStatus = new RadiantActionStatus(
                    _armedRefusal!, EditorStatusTone.Warn, _armedDragMode, RadiantCursorHint.Default, IsRefusal: true);
                return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
            }

            if (_armedDragMode == RadiantDragMode.None)
                return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);

            DragMode = _armedDragMode;
            ActiveDragAxis = _pressAxis;
            _dragDelta = Vector3.Zero;
            _dragRotationDeg = 0f;
            _dragScaleFactors = Vector3.One;
        }

        _currentWorld2D = viewport.ScreenToWorld2D(screenPos, rect);
        UpdateLiveDrag(viewport, modifiers);
        return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
    }

    public RadiantInteractionResult OnMouseUp(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        RadiantMouseButton button,
        RadiantModifiers modifiers = default,
        VmapVisibility? visibility = null,
        EntityDefs? defs = null,
        Func<IVmapOp, bool>? commitOp = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(viewport);

        if (button is RadiantMouseButton.Right or RadiantMouseButton.Middle)
        {
            if (_panning)
            {
                _panning = false;
                DragMode = RadiantDragMode.None;
                ActiveDragAxis = null;
                RadiantHoverPreview afterPan = HoverActionPreview(session, viewport, rect, screenPos, visibility, defs);
                return new RadiantInteractionResult(true, afterPan.Status, NeedsRedraw: true);
            }
            return new RadiantInteractionResult(false, LastStatus);
        }

        if (button != RadiantMouseButton.Left)
            return new RadiantInteractionResult(false, LastStatus);

        if (DragMode == RadiantDragMode.ClipPoints)
        {
            DragMode = RadiantDragMode.None;
            ActiveDragAxis = null;
            _activeClipPointIndex = -1;
            string ready = _clipPoints.Count >= 2
                ? "Clip line ready — press Enter to cut (Shift+Enter keeps both, Ctrl+Enter flips, Esc clears)"
                : "Clip point 1 placed — click to place point 2";
            LastStatus = new RadiantActionStatus(ready, EditorStatusTone.Info, RadiantDragMode.ClipPoints, RadiantCursorHint.Crosshair);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
        }

        if (!_lmbDown)
            return new RadiantInteractionResult(false, LastStatus);

        _lmbDown = false;
        RadiantDragMode finishedMode = DragMode;
        DragMode = RadiantDragMode.None;
        ActiveDragAxis = null;

        // Short press+release without crossing drag threshold => Click selection / stacked cycling!
        if (finishedMode == RadiantDragMode.None)
        {
            _armedDragMode = RadiantDragMode.None;
            _armedHandle = RadiantStretchHandle.None;
            _armedRefusal = null;
            return HandleClickSelection(session, viewport, rect, screenPos, modifiers, visibility, defs);
        }

        _currentWorld2D = viewport.ScreenToWorld2D(screenPos, rect);
        UpdateLiveDrag(viewport, modifiers);

        RadiantInteractionResult result = CommitActiveDrag(session, viewport, finishedMode, commitOp, defs);
        _armedDragMode = RadiantDragMode.None;
        _armedHandle = RadiantStretchHandle.None;
        _armedRefusal = null;
        return result;
    }

    public RadiantInteractionResult OnMouseWheel(
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        int wheelSteps)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        if (wheelSteps == 0)
            return new RadiantInteractionResult(false, LastStatus);

        const float stepFactor = 1.15f;
        float factor = wheelSteps > 0
            ? MathF.Pow(1f / stepFactor, wheelSteps)
            : MathF.Pow(stepFactor, -wheelSteps);

        viewport.ZoomAt(screenPos, factor, rect);
        LastStatus = new RadiantActionStatus(
            $"Zoom {RadiantPaneAxisInfo.Title(viewport.Axis)}: {viewport.FormatZoomReadout()}",
            EditorStatusTone.Neutral);
        return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
    }

    /// <summary>Compute the axis-aligned vertical/perpendicular clip plane from the 2 placed 2D clip points.</summary>
    public bool TryGetClipPlane(out VmapPlane plane)
    {
        plane = default;
        if (_clipPoints.Count < 2 || !ClipAxis.HasValue)
            return false;

        Vector3 along = _clipPoints[1] - _clipPoints[0];
        if (along.LengthSquared() < 1e-4f)
            return false;

        Vector3 depthDir = RadiantPaneAxisInfo.DepthAxis(ClipAxis.Value);
        Vector3 normal = Vector3.Cross(along, depthDir);
        float len = normal.Length();
        if (len < 1e-6f)
            return false;

        normal /= len;
        plane = new VmapPlane(normal, Vector3.Dot(_clipPoints[0], normal));
        return true;
    }

    /// <summary>
    /// Commit the pending 2-point 2D clip against the selected brushes using <see cref="ClipSelectionOp"/>
    /// (which splits each selected brush via <see cref="ClipBrushOp"/>).
    /// </summary>
    public RadiantInteractionResult CommitClip(
        VmapEditSession session,
        ClipKeep? keepOverride = null,
        Func<IVmapOp, bool>? commitOp = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        List<int> brushIds = session.SelectedBrushIds();
        if (brushIds.Count == 0)
        {
            LastStatus = new RadiantActionStatus(
                "Cannot clip: select one or more brushes first",
                EditorStatusTone.Bad,
                RadiantDragMode.ClipPoints,
                IsRefusal: true);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
        }

        if (!TryGetClipPlane(out VmapPlane plane))
        {
            LastStatus = new RadiantActionStatus(
                "Cannot clip: place 2 distinct clip points first",
                EditorStatusTone.Warn,
                RadiantDragMode.ClipPoints,
                IsRefusal: true);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
        }

        ClipKeep keep = keepOverride ?? ClipKeep;
        var op = new ClipSelectionOp(brushIds, plane, keep);
        bool applied = ExecuteOp(session, op, commitOp);
        if (!applied)
        {
            LastStatus = new RadiantActionStatus(
                "Cannot clip: cut line missed every selected brush",
                EditorStatusTone.Warn,
                RadiantDragMode.ClipPoints,
                IsRefusal: true);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
        }

        bool selChanged = false;
        if (keep == ClipKeep.Both && op.CreatedBrushIds.Count > 0)
        {
            var nextSel = new List<VmapSelection>(session.Selection);
            foreach (int createdId in op.CreatedBrushIds)
                nextSel.Add(VmapSelection.OfBrush(createdId));
            session.SetSelection(nextSel, "Select split brush halves");
            selChanged = true;
        }

        _clipPoints.Clear();
        ClipAxis = null;
        string summary = keep == ClipKeep.Both
            ? $"Split {op.ClippedCount} brush{(op.ClippedCount == 1 ? "" : "es")} (kept both halves)"
            : $"Clipped {op.ClippedCount} brush{(op.ClippedCount == 1 ? "" : "es")}";
        LastStatus = new RadiantActionStatus(summary, EditorStatusTone.Good);
        return new RadiantInteractionResult(true, LastStatus, CommittedOp: op, SelectionChanged: selChanged, NeedsRedraw: true);
    }

    // =============================================================================================
    //  Click selection & stacked cycling
    // =============================================================================================

    private RadiantInteractionResult HandleClickSelection(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        RadiantModifiers modifiers,
        VmapVisibility? visibility,
        EntityDefs? defs)
    {
        if (ClassicShiftClick && !modifiers.Shift)
        {
            LastStatus = new RadiantActionStatus(
                "Classic selection mode: Shift+Click to select",
                EditorStatusTone.Info);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
        }

        List<VmapSelection> candidates = PickCandidatesAt(session.Document, viewport, rect, screenPos, visibility, defs);

        bool toggleAdd = ClassicShiftClick
            ? modifiers.Shift && modifiers.Alt
            : modifiers.Shift;

        if (candidates.Count == 0)
        {
            ResetClickCycle();
            if (toggleAdd)
            {
                LastStatus = new RadiantActionStatus("Nothing under pointer to toggle", EditorStatusTone.Neutral);
                return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
            }

            bool cleared = session.ClearSelection("Clear selection");
            LastStatus = new RadiantActionStatus(
                cleared ? "Selection cleared" : "Nothing selected — drag to draw a new brush",
                EditorStatusTone.Neutral);
            return new RadiantInteractionResult(true, LastStatus, SelectionChanged: cleared, NeedsRedraw: cleared);
        }

        if (toggleAdd)
        {
            ResetClickCycle();
            VmapSelection target = candidates[0];
            bool wasSelected = IsTargetSelected(session, target);
            ApplyToggleWithGroup(session, target);
            RememberBrushDepthFromSelection(session, viewport.Axis);

            string verb = wasSelected ? "Removed" : "Added";
            string desc = DescribeTarget(session.Document, target);
            LastStatus = new RadiantActionStatus(
                $"{verb} {desc} ({session.Selection.Count} selected)",
                EditorStatusTone.Good);
            return new RadiantInteractionResult(true, LastStatus, SelectionChanged: true, NeedsRedraw: true);
        }

        // Plain click: cycle through stacked overlapping candidates when clicking at the same screen spot.
        bool sameSpot = _lastClickAxis == viewport.Axis
            && Vector2.Distance(screenPos, _lastClickScreenPos) <= StackedCycleRadiusPx
            && SameCandidateSet(_lastClickCandidates, candidates);

        int pickIndex;
        if (sameSpot && candidates.Count > 1)
        {
            pickIndex = (_lastClickCycleIndex + 1) % candidates.Count;
        }
        else
        {
            pickIndex = 0;
        }

        _lastClickAxis = viewport.Axis;
        _lastClickScreenPos = screenPos;
        _lastClickCandidates = candidates;
        _lastClickCycleIndex = pickIndex;

        VmapSelection chosen = candidates[pickIndex];
        ApplySelectWithGroup(session, chosen);
        RememberBrushDepthFromSelection(session, viewport.Axis);

        string targetDesc = DescribeTarget(session.Document, chosen);
        string msg = candidates.Count > 1
            ? $"Selected {targetDesc} ({pickIndex + 1} of {candidates.Count} stacked — click again to cycle)"
            : $"Selected {targetDesc}";
        LastStatus = new RadiantActionStatus(msg, EditorStatusTone.Good);
        return new RadiantInteractionResult(true, LastStatus, SelectionChanged: true, NeedsRedraw: true);
    }

    private RadiantInteractionResult HandleClipMouseDown(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        Rect2D rect,
        Vector2 screenPos,
        EntityDefs? defs)
    {
        if (session.SelectedBrushIds().Count == 0)
        {
            LastStatus = new RadiantActionStatus(
                "Cannot clip: select one or more brushes first",
                EditorStatusTone.Bad,
                RadiantDragMode.ClipPoints,
                IsRefusal: true);
            return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: false);
        }

        // If switching panes, start fresh clip points on this pane.
        if (ClipAxis.HasValue && ClipAxis.Value != viewport.Axis)
            _clipPoints.Clear();
        ClipAxis = viewport.Axis;

        // If clicking near an existing clip point, grab and drag it to fine-tune the cut!
        for (int i = 0; i < _clipPoints.Count; i++)
        {
            Vector2 existingScreen = viewport.WorldToScreen(_clipPoints[i], rect);
            if (Vector2.Distance(screenPos, existingScreen) <= HandleHitRadiusPx + 2f)
            {
                _activeClipPointIndex = i;
                DragMode = RadiantDragMode.ClipPoints;
                ActiveDragAxis = viewport.Axis;
                LastStatus = new RadiantActionStatus(
                    $"Dragging clip point {i + 1}",
                    EditorStatusTone.Info,
                    RadiantDragMode.ClipPoints,
                    RadiantCursorHint.Crosshair);
                return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
            }
        }

        if (_clipPoints.Count >= 2)
            _clipPoints.Clear();

        float depth = LastBrushDepthMin + LastBrushThickness * 0.5f;
        if (TryGetSelectionBounds(session, defs, out Vector3 mins, out Vector3 maxs))
            depth = RadiantPaneAxisInfo.Depth(viewport.Axis, (mins + maxs) * 0.5f);

        Vector2 snapped = Snap2D(viewport.ScreenToWorld2D(screenPos, rect));
        _clipPoints.Add(RadiantPaneAxisInfo.Unproject(viewport.Axis, snapped, depth));
        _activeClipPointIndex = _clipPoints.Count - 1;
        DragMode = RadiantDragMode.ClipPoints;
        ActiveDragAxis = viewport.Axis;

        string msg = _clipPoints.Count == 1
            ? $"Clip point 1 placed at {FormatCoord2D(viewport.Axis, snapped)} — click to place point 2"
            : $"Clip point 2 placed at {FormatCoord2D(viewport.Axis, snapped)} — press Enter to cut";
        LastStatus = new RadiantActionStatus(msg, EditorStatusTone.Info, RadiantDragMode.ClipPoints, RadiantCursorHint.Crosshair);
        return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
    }

    // =============================================================================================
    //  Live drag calculation & commit
    // =============================================================================================

    private void UpdateLiveDrag(OrthoPaneViewport viewport, RadiantModifiers modifiers)
    {
        RadiantPaneAxis axis = viewport.Axis;
        bool bypassSnap = modifiers.Alt;

        switch (DragMode)
        {
            case RadiantDragMode.CreateBrush:
            {
                Vector2 p0 = bypassSnap ? _pressWorld2D : Snap2D(_pressWorld2D);
                Vector2 p1 = bypassSnap ? _currentWorld2D : Snap2D(_currentWorld2D);
                Vector2 lo2 = Vector2.Min(p0, p1);
                Vector2 hi2 = Vector2.Max(p0, p1);

                float thickness = MathF.Max(1f, LastBrushThickness);
                float d0 = LastBrushDepthMin;
                float d1 = d0 + thickness;

                _dragGhostMins = RadiantPaneAxisInfo.Unproject(axis, lo2, d0);
                _dragGhostMaxs = RadiantPaneAxisInfo.Unproject(axis, hi2, d1);
                _dragOrigMins = _dragGhostMins;
                _dragOrigMaxs = _dragGhostMaxs;

                float w = hi2.X - lo2.X;
                float h = hi2.Y - lo2.Y;
                LastStatus = new RadiantActionStatus(
                    $"Drawing brush {FormatDim(w)} × {FormatDim(h)} × {FormatDim(thickness)} ({RadiantPaneAxisInfo.ShortTitle(axis)})",
                    EditorStatusTone.Accent,
                    RadiantDragMode.CreateBrush,
                    RadiantCursorHint.Crosshair);
                break;
            }

            case RadiantDragMode.MoveSelection:
            {
                Vector2 rawDelta2 = _currentWorld2D - _pressWorld2D;
                Vector2 delta2 = bypassSnap ? rawDelta2 : Snap2D(rawDelta2);
                _dragDelta = RadiantPaneAxisInfo.HorizontalAxis(axis) * delta2.X
                           + RadiantPaneAxisInfo.VerticalAxis(axis) * delta2.Y;
                _dragGhostMins = _dragOrigMins + _dragDelta;
                _dragGhostMaxs = _dragOrigMaxs + _dragDelta;

                string hName = RadiantPaneAxisInfo.HorizontalName(axis);
                string vName = RadiantPaneAxisInfo.VerticalName(axis);
                LastStatus = new RadiantActionStatus(
                    $"Moving selection {FormatSignedDim(delta2.X)} {hName}, {FormatSignedDim(delta2.Y)} {vName}",
                    EditorStatusTone.Good,
                    RadiantDragMode.MoveSelection,
                    RadiantCursorHint.Move);
                break;
            }

            case RadiantDragMode.StretchEdge:
            case RadiantDragMode.StretchCorner:
            {
                ComputeStretchState(axis, bypassSnap);
                break;
            }

            case RadiantDragMode.RotateHandle:
            {
                Vector2 center2 = RadiantPaneAxisInfo.Project2D(axis, _dragRotationPivot);
                Vector2 curVec = _currentWorld2D - center2;
                float curAngleRad = MathF.Atan2(curVec.Y, curVec.X);
                float rawDeg = (curAngleRad - _dragStartAngleRad) * (180f / MathF.PI);
                // Normalize into [-180, 180]
                while (rawDeg > 180f) rawDeg -= 360f;
                while (rawDeg < -180f) rawDeg += 360f;

                if (!bypassSnap && RotationSnapDegrees > 0f)
                    rawDeg = MathF.Round(rawDeg / RotationSnapDegrees) * RotationSnapDegrees;

                // Match right-handed rotation around DepthAxis:
                // TopXY: +X cross +Y = +Z (CCW in UV is +deg around +Z)
                // FrontXZ: +X cross +Z = -Y (CCW in UV is -deg around +Y)
                // SideYZ: +Y cross +Z = +X (CCW in UV is +deg around +X)
                float sign = axis == RadiantPaneAxis.FrontXZ ? -1f : 1f;
                _dragRotationDeg = rawDeg * sign;

                string axisName = RadiantPaneAxisInfo.DepthName(axis);
                string degStr = _dragRotationDeg > 0f
                    ? string.Create(CultureInfo.InvariantCulture, $"+{_dragRotationDeg:0.#}°")
                    : string.Create(CultureInfo.InvariantCulture, $"{_dragRotationDeg:0.#}°");
                LastStatus = new RadiantActionStatus(
                    $"Rotating selection {degStr} around {axisName}",
                    EditorStatusTone.Good,
                    RadiantDragMode.RotateHandle,
                    RadiantCursorHint.Rotate);
                break;
            }

            case RadiantDragMode.ScaleHandle:
            {
                ComputeScaleHandleState(axis, modifiers);
                break;
            }
        }
    }

    private void ComputeStretchState(RadiantPaneAxis axis, bool bypassSnap)
    {
        Vector2 origLo = RadiantPaneAxisInfo.Project2D(axis, _dragOrigMins);
        Vector2 origHi = RadiantPaneAxisInfo.Project2D(axis, _dragOrigMaxs);
        float depthLo = RadiantPaneAxisInfo.Depth(axis, _dragOrigMins);
        float depthHi = RadiantPaneAxisInfo.Depth(axis, _dragOrigMaxs);

        float minExtent = GridSnapEnabled && !bypassSnap && SnapGridSize > 0f
            ? MathF.Max(1f, SnapGridSize)
            : 1f;

        Vector2 rawDelta = _currentWorld2D - _pressWorld2D;
        Vector2 delta = bypassSnap ? rawDelta : Snap2D(rawDelta);

        float newLoU = origLo.X, newHiU = origHi.X;
        float newLoV = origLo.Y, newHiV = origHi.Y;
        float pivotU = (origLo.X + origHi.X) * 0.5f;
        float pivotV = (origLo.Y + origHi.Y) * 0.5f;
        float scaleU = 1f, scaleV = 1f;

        bool stretchPosU = _armedHandle is RadiantStretchHandle.PosU or RadiantStretchHandle.PosUPosV or RadiantStretchHandle.PosUNegV;
        bool stretchNegU = _armedHandle is RadiantStretchHandle.NegU or RadiantStretchHandle.NegUPosV or RadiantStretchHandle.NegUNegV;
        bool stretchPosV = _armedHandle is RadiantStretchHandle.PosV or RadiantStretchHandle.PosUPosV or RadiantStretchHandle.NegUPosV;
        bool stretchNegV = _armedHandle is RadiantStretchHandle.NegV or RadiantStretchHandle.PosUNegV or RadiantStretchHandle.NegUNegV;

        float oldSpanU = MathF.Max(0f, origHi.X - origLo.X);
        float oldSpanV = MathF.Max(0f, origHi.Y - origLo.Y);

        if (stretchPosU && oldSpanU > 1e-3f)
        {
            newHiU = MathF.Max(origLo.X + minExtent, origHi.X + delta.X);
            pivotU = origLo.X;
            scaleU = (newHiU - origLo.X) / oldSpanU;
        }
        else if (stretchNegU && oldSpanU > 1e-3f)
        {
            newLoU = MathF.Min(origHi.X - minExtent, origLo.X + delta.X);
            pivotU = origHi.X;
            scaleU = (origHi.X - newLoU) / oldSpanU;
        }

        if (stretchPosV && oldSpanV > 1e-3f)
        {
            newHiV = MathF.Max(origLo.Y + minExtent, origHi.Y + delta.Y);
            pivotV = origLo.Y;
            scaleV = (newHiV - origLo.Y) / oldSpanV;
        }
        else if (stretchNegV && oldSpanV > 1e-3f)
        {
            newLoV = MathF.Min(origHi.Y - minExtent, origLo.Y + delta.Y);
            pivotV = origHi.Y;
            scaleV = (origHi.Y - newLoV) / oldSpanV;
        }

        float pivotW = (depthLo + depthHi) * 0.5f;
        _dragScalePivot = RadiantPaneAxisInfo.Unproject(axis, new Vector2(pivotU, pivotV), pivotW);
        _dragScaleFactors = RadiantPaneAxisInfo.Unproject(axis, new Vector2(scaleU, scaleV), 1f);
        _dragGhostMins = RadiantPaneAxisInfo.Unproject(axis, new Vector2(newLoU, newLoV), depthLo);
        _dragGhostMaxs = RadiantPaneAxisInfo.Unproject(axis, new Vector2(newHiU, newHiV), depthHi);

        float appliedDeltaU = stretchPosU ? (newHiU - origHi.X) : stretchNegU ? (newLoU - origLo.X) : 0f;
        float appliedDeltaV = stretchPosV ? (newHiV - origHi.Y) : stretchNegV ? (newLoV - origLo.Y) : 0f;
        _dragDelta = RadiantPaneAxisInfo.HorizontalAxis(axis) * appliedDeltaU
                   + RadiantPaneAxisInfo.VerticalAxis(axis) * appliedDeltaV;

        string handleName = RadiantPaneAxisInfo.HandleLabel(axis, _armedHandle);
        RadiantCursorHint cursor = RadiantPaneAxisInfo.CursorForHandle(_armedHandle);
        float newWidth = newHiU - newLoU;
        float newHeight = newHiV - newLoV;

        string msg;
        if (stretchPosU || stretchNegU)
        {
            if (stretchPosV || stretchNegV)
            {
                msg = $"Dragging {handleName} ({FormatDim(newWidth)} × {FormatDim(newHeight)})";
            }
            else
            {
                string dimWord = axis == RadiantPaneAxis.SideYZ ? "depth" : "width";
                msg = $"Dragging {handleName} {FormatSignedDim(appliedDeltaU)} ({dimWord} {FormatDim(newWidth)})";
            }
        }
        else
        {
            string dimWord = axis == RadiantPaneAxis.TopXY ? "depth" : "height";
            msg = $"Dragging {handleName} {FormatSignedDim(appliedDeltaV)} ({dimWord} {FormatDim(newHeight)})";
        }

        LastStatus = new RadiantActionStatus(msg, EditorStatusTone.Good, DragMode, cursor);
    }

    private void ComputeScaleHandleState(RadiantPaneAxis axis, RadiantModifiers modifiers)
    {
        Vector2 origLo = RadiantPaneAxisInfo.Project2D(axis, _dragOrigMins);
        Vector2 origHi = RadiantPaneAxisInfo.Project2D(axis, _dragOrigMaxs);
        float depthLo = RadiantPaneAxisInfo.Depth(axis, _dragOrigMins);
        float depthHi = RadiantPaneAxisInfo.Depth(axis, _dragOrigMaxs);
        Vector2 center2 = (origLo + origHi) * 0.5f;

        float scaleU = 1f, scaleV = 1f;
        if (modifiers.Shift || RadiantPaneAxisInfo.IsCorner(_armedHandle))
        {
            float curRadius = MathF.Max(1f, (_currentWorld2D - center2).Length());
            float uniform = MathF.Max(ScaleSelectionOp.MinFactor, curRadius / _dragStartRadius);
            if (!modifiers.Alt && GridSnapEnabled)
                uniform = MathF.Max(0.125f, MathF.Round(uniform * 8f) / 8f);
            scaleU = uniform;
            scaleV = uniform;
        }
        else
        {
            Vector2 startOff = _pressWorld2D - center2;
            Vector2 curOff = _currentWorld2D - center2;
            if (_armedHandle is RadiantStretchHandle.PosU or RadiantStretchHandle.NegU && MathF.Abs(startOff.X) > 1e-3f)
                scaleU = MathF.Max(ScaleSelectionOp.MinFactor, MathF.Abs(curOff.X / startOff.X));
            else if (_armedHandle is RadiantStretchHandle.PosV or RadiantStretchHandle.NegV && MathF.Abs(startOff.Y) > 1e-3f)
                scaleV = MathF.Max(ScaleSelectionOp.MinFactor, MathF.Abs(curOff.Y / startOff.Y));
        }

        _dragScalePivot = (_dragOrigMins + _dragOrigMaxs) * 0.5f;
        _dragScaleFactors = RadiantPaneAxisInfo.Unproject(axis, new Vector2(scaleU, scaleV), 1f);

        Vector2 halfSize = (origHi - origLo) * 0.5f;
        Vector2 scaledHalf = new(halfSize.X * scaleU, halfSize.Y * scaleV);
        _dragGhostMins = RadiantPaneAxisInfo.Unproject(axis, center2 - scaledHalf, depthLo);
        _dragGhostMaxs = RadiantPaneAxisInfo.Unproject(axis, center2 + scaledHalf, depthHi);

        string scaleText = MathF.Abs(scaleU - scaleV) < 1e-3f
            ? string.Create(CultureInfo.InvariantCulture, $"{scaleU:0.##}×")
            : string.Create(CultureInfo.InvariantCulture, $"({scaleU:0.##}×, {scaleV:0.##}×)");
        LastStatus = new RadiantActionStatus(
            $"Scaling selection {scaleText}",
            EditorStatusTone.Good,
            RadiantDragMode.ScaleHandle,
            RadiantPaneAxisInfo.CursorForHandle(_armedHandle));
    }

    private RadiantInteractionResult CommitActiveDrag(
        VmapEditSession session,
        OrthoPaneViewport viewport,
        RadiantDragMode finishedMode,
        Func<IVmapOp, bool>? commitOp,
        EntityDefs? defs)
    {
        switch (finishedMode)
        {
            case RadiantDragMode.CreateBrush:
            {
                Vector3 mins = Vector3.Min(_dragGhostMins, _dragGhostMaxs);
                Vector3 maxs = Vector3.Max(_dragGhostMins, _dragGhostMaxs);
                Vector3 size = maxs - mins;
                if (size.X < 1f || size.Y < 1f || size.Z < 1f)
                {
                    LastStatus = new RadiantActionStatus(
                        "Cannot create brush: drag a wider non-zero footprint",
                        EditorStatusTone.Warn,
                        IsRefusal: true);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                string mat = string.IsNullOrWhiteSpace(ActiveMaterial) ? DefaultMaterial : ActiveMaterial;
                VmapBrush brush = BuildBoxBrush(mins, maxs, mat);
                var op = new AddObjectsOp(new[] { brush }, Array.Empty<VmapPatch>(), Array.Empty<VmapEntity>());
                if (!ExecuteOp(session, op, commitOp))
                {
                    LastStatus = new RadiantActionStatus(
                        "Cannot create brush: invalid geometry",
                        EditorStatusTone.Bad,
                        IsRefusal: true);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                bool selChanged = false;
                if (op.CreatedBrushIds.Count > 0)
                {
                    session.SetSelection(new[] { VmapSelection.OfBrush(op.CreatedBrushIds[0]) }, "Select created brush");
                    selChanged = true;
                }

                LastStatus = new RadiantActionStatus(
                    $"Created brush {FormatDim(size.X)} × {FormatDim(size.Y)} × {FormatDim(size.Z)}",
                    EditorStatusTone.Good);
                return new RadiantInteractionResult(true, LastStatus, CommittedOp: op, SelectionChanged: selChanged, NeedsRedraw: true);
            }

            case RadiantDragMode.MoveSelection:
            {
                if (_dragDelta.LengthSquared() < 1e-6f)
                {
                    LastStatus = new RadiantActionStatus("Selection unchanged (0u move)", EditorStatusTone.Neutral);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                ExtractSelectedIds(session, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds);
                var op = new MoveSelectionOp(brushIds, patchIds, entityIds, _dragDelta, TextureLock, session.Document);
                if (!ExecuteOp(session, op, commitOp))
                {
                    LastStatus = new RadiantActionStatus(
                        "Cannot move selection: target objects could not be translated",
                        EditorStatusTone.Bad,
                        IsRefusal: true);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                RememberBrushDepthFromSelection(session, viewport.Axis);
                string hName = RadiantPaneAxisInfo.HorizontalName(viewport.Axis);
                string vName = RadiantPaneAxisInfo.VerticalName(viewport.Axis);
                Vector2 delta2 = RadiantPaneAxisInfo.Project2D(viewport.Axis, _dragDelta);
                LastStatus = new RadiantActionStatus(
                    $"Moved selection {FormatSignedDim(delta2.X)} {hName}, {FormatSignedDim(delta2.Y)} {vName}",
                    EditorStatusTone.Good);
                return new RadiantInteractionResult(true, LastStatus, CommittedOp: op, NeedsRedraw: true);
            }

            case RadiantDragMode.StretchEdge:
            case RadiantDragMode.StretchCorner:
            case RadiantDragMode.ScaleHandle:
            {
                if ((_dragScaleFactors - Vector3.One).LengthSquared() < 1e-6f)
                {
                    LastStatus = new RadiantActionStatus("Selection size unchanged", EditorStatusTone.Neutral);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                ExtractSelectedIds(session, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds);
                var op = new ScaleSelectionOp(
                    brushIds, patchIds, _dragScalePivot, _dragScaleFactors, TextureLock, entityIds, session.Document);
                if (!ExecuteOp(session, op, commitOp))
                {
                    LastStatus = new RadiantActionStatus(
                        "Cannot stretch: resulting brush would collapse or become invalid",
                        EditorStatusTone.Bad,
                        IsRefusal: true);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                RememberBrushDepthFromSelection(session, viewport.Axis);
                Vector3 newSize = Vector3.Abs(_dragGhostMaxs - _dragGhostMins);
                string actionWord = finishedMode == RadiantDragMode.ScaleHandle
                    ? "Scaled selection"
                    : $"Stretched {RadiantPaneAxisInfo.HandleLabel(viewport.Axis, _armedHandle)}";
                LastStatus = new RadiantActionStatus(
                    $"{actionWord} ({FormatDim(newSize.X)} × {FormatDim(newSize.Y)} × {FormatDim(newSize.Z)})",
                    EditorStatusTone.Good);
                return new RadiantInteractionResult(true, LastStatus, CommittedOp: op, NeedsRedraw: true);
            }

            case RadiantDragMode.RotateHandle:
            {
                if (MathF.Abs(_dragRotationDeg) < 0.01f)
                {
                    LastStatus = new RadiantActionStatus("Rotation unchanged (0°)", EditorStatusTone.Neutral);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                Vector3 rotAxis = RadiantPaneAxisInfo.DepthAxis(viewport.Axis);
                IVmapOp? op = BuildRotateOp(session, _dragRotationPivot, rotAxis, _dragRotationDeg);
                if (op is null || !ExecuteOp(session, op, commitOp))
                {
                    LastStatus = new RadiantActionStatus(
                        "Cannot rotate selection",
                        EditorStatusTone.Bad,
                        IsRefusal: true);
                    return new RadiantInteractionResult(true, LastStatus, NeedsRedraw: true);
                }

                string degStr = _dragRotationDeg > 0f
                    ? string.Create(CultureInfo.InvariantCulture, $"+{_dragRotationDeg:0.#}°")
                    : string.Create(CultureInfo.InvariantCulture, $"{_dragRotationDeg:0.#}°");
                LastStatus = new RadiantActionStatus(
                    $"Rotated selection {degStr} around {RadiantPaneAxisInfo.DepthName(viewport.Axis)}",
                    EditorStatusTone.Good);
                return new RadiantInteractionResult(true, LastStatus, CommittedOp: op, NeedsRedraw: true);
            }

            default:
                return new RadiantInteractionResult(false, LastStatus);
        }
    }

    // =============================================================================================
    //  Geometry, hit-testing & selection helpers
    // =============================================================================================

    public static VmapBrush BuildBoxBrush(Vector3 cornerA, Vector3 cornerB, string material)
    {
        Vector3 mins = Vector3.Min(cornerA, cornerB);
        Vector3 maxs = Vector3.Max(cornerA, cornerB);
        string mat = string.IsNullOrWhiteSpace(material) ? DefaultMaterial : material;

        var brush = new VmapBrush { Id = 0, ContentFlags = 1 /* Q3 solid */ };

        void AddFace(Vector3 normal, float dist) => brush.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(normal, dist),
            Material = mat,
            Projection = VmapTexProjection.AxialFor(normal),
        });

        AddFace(new Vector3(1f, 0f, 0f), maxs.X);
        AddFace(new Vector3(-1f, 0f, 0f), -mins.X);
        AddFace(new Vector3(0f, 1f, 0f), maxs.Y);
        AddFace(new Vector3(0f, -1f, 0f), -mins.Y);
        AddFace(new Vector3(0f, 0f, 1f), maxs.Z);
        AddFace(new Vector3(0f, 0f, -1f), -mins.Z);
        return brush;
    }

    public static Rect2D ProjectBoundsToScreenRect(OrthoPaneViewport viewport, Rect2D rect, Vector3 mins, Vector3 maxs)
    {
        Vector2 p0 = viewport.WorldToScreen(mins, rect);
        Vector2 p1 = viewport.WorldToScreen(maxs, rect);
        float minX = MathF.Min(p0.X, p1.X);
        float minY = MathF.Min(p0.Y, p1.Y);
        float maxX = MathF.Max(p0.X, p1.X);
        float maxY = MathF.Max(p0.Y, p1.Y);
        return new Rect2D(minX, minY, maxX - minX, maxY - minY);
    }

    public static float ComputeRotateRingRadiusPx(Rect2D selScreenRect)
    {
        float halfDiag = MathF.Sqrt(selScreenRect.Width * selScreenRect.Width + selScreenRect.Height * selScreenRect.Height) * 0.5f;
        return MathF.Max(32f, halfDiag + 16f);
    }

    /// <summary>Compute the 8 screen-space handle anchor points around <paramref name="selRect"/>.</summary>
    public static (RadiantStretchHandle Handle, Vector2 ScreenPos)[] GetHandlePositions(Rect2D selRect)
    {
        Vector2 c = selRect.Center;
        // Screen Y grows downward, so Top of screen = +V (PosV) and Bottom of screen = -V (NegV).
        return new[]
        {
            (RadiantStretchHandle.NegUPosV, new Vector2(selRect.X, selRect.Y)),
            (RadiantStretchHandle.PosUPosV, new Vector2(selRect.Right, selRect.Y)),
            (RadiantStretchHandle.NegUNegV, new Vector2(selRect.X, selRect.Bottom)),
            (RadiantStretchHandle.PosUNegV, new Vector2(selRect.Right, selRect.Bottom)),
            (RadiantStretchHandle.PosV, new Vector2(c.X, selRect.Y)),
            (RadiantStretchHandle.NegV, new Vector2(c.X, selRect.Bottom)),
            (RadiantStretchHandle.NegU, new Vector2(selRect.X, c.Y)),
            (RadiantStretchHandle.PosU, new Vector2(selRect.Right, c.Y)),
        };
    }

    private static RadiantStretchHandle HitTestHandleBoxes(Vector2 screenPos, Rect2D selRect, float radiusPx)
    {
        // Keep interior clickable for move when the projected box is very small on screen.
        if (selRect.Width < radiusPx * 2.5f && selRect.Height < radiusPx * 2.5f && selRect.Contains(screenPos))
            return RadiantStretchHandle.None;

        var handles = GetHandlePositions(selRect);
        float bestDist = radiusPx;
        RadiantStretchHandle best = RadiantStretchHandle.None;
        for (int i = 0; i < handles.Length; i++)
        {
            float d = Vector2.Distance(screenPos, handles[i].ScreenPos);
            if (d <= bestDist)
            {
                bestDist = d;
                best = handles[i].Handle;
            }
        }
        return best;
    }

    private static RadiantStretchHandle ClassifyOutsideHandle(Vector2 screenPos, Rect2D selRect)
    {
        bool left = screenPos.X < selRect.X;
        bool right = screenPos.X > selRect.Right;
        // Screen Y grows downward => screenPos.Y < selRect.Y is +V (top/north), > selRect.Bottom is -V (bottom/south).
        bool top = screenPos.Y < selRect.Y;
        bool bottom = screenPos.Y > selRect.Bottom;

        if (left && top) return RadiantStretchHandle.NegUPosV;
        if (right && top) return RadiantStretchHandle.PosUPosV;
        if (left && bottom) return RadiantStretchHandle.NegUNegV;
        if (right && bottom) return RadiantStretchHandle.PosUNegV;
        if (right) return RadiantStretchHandle.PosU;
        if (left) return RadiantStretchHandle.NegU;
        if (top) return RadiantStretchHandle.PosV;
        if (bottom) return RadiantStretchHandle.NegV;

        // Fallback if exactly on border: choose nearest edge.
        float dLeft = MathF.Abs(screenPos.X - selRect.X);
        float dRight = MathF.Abs(screenPos.X - selRect.Right);
        float dTop = MathF.Abs(screenPos.Y - selRect.Y);
        float dBottom = MathF.Abs(screenPos.Y - selRect.Bottom);
        float minD = MathF.Min(MathF.Min(dLeft, dRight), MathF.Min(dTop, dBottom));
        if (minD == dRight) return RadiantStretchHandle.PosU;
        if (minD == dLeft) return RadiantStretchHandle.NegU;
        if (minD == dTop) return RadiantStretchHandle.PosV;
        return RadiantStretchHandle.NegV;
    }

    private static bool BrushContainsProjectedPoint(VmapBrush brush, RadiantPaneAxis axis, Vector2 pt, float tol)
    {
        Vector3[][] windings = VmapWinding.BuildBrushWindings(brush);
        bool anyWinding = false;

        for (int f = 0; f < windings.Length; f++)
        {
            Vector3[] w = windings[f];
            if (w.Length < 3)
                continue;
            anyWinding = true;

            if (PointInOrNearPolygon2D(w, axis, pt, tol))
                return true;
        }

        return !anyWinding;
    }

    private static bool PointInOrNearPolygon2D(Vector3[] winding, RadiantPaneAxis axis, Vector2 pt, float tol)
    {
        int n = winding.Length;
        bool inside = false;
        float tolSq = tol * tol;

        Vector2 prev = RadiantPaneAxisInfo.Project2D(axis, winding[n - 1]);
        for (int i = 0; i < n; i++)
        {
            Vector2 cur = RadiantPaneAxisInfo.Project2D(axis, winding[i]);
            if (DistanceToSegmentSq(pt, prev, cur) <= tolSq)
                return true;

            bool intersects = (cur.Y > pt.Y) != (prev.Y > pt.Y);
            if (intersects)
            {
                float xAtY = (prev.X - cur.X) * (pt.Y - cur.Y) / (prev.Y - cur.Y) + cur.X;
                if (pt.X < xAtY)
                    inside = !inside;
            }
            prev = cur;
        }

        return inside;
    }

    private static float DistanceToSegmentSq(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-8f)
            return Vector2.DistanceSquared(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        Vector2 proj = a + ab * t;
        return Vector2.DistanceSquared(p, proj);
    }

    private static bool TryGetSelectionBounds(VmapEditSession session, EntityDefs? defs, out Vector3 mins, out Vector3 maxs)
    {
        mins = Vector3.Zero;
        maxs = Vector3.Zero;
        if (session.Selection.Count == 0)
            return false;

        ExtractSelectedIds(session, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds);
        return VmapEdit.TryGetSelectionBounds(session.Document, brushIds, patchIds, entityIds, defs, out mins, out maxs);
    }

    private static void ExtractSelectedIds(
        VmapEditSession session,
        out List<int> brushIds,
        out List<int> patchIds,
        out List<int> entityIds)
    {
        brushIds = session.SelectedBrushIds();
        patchIds = new List<int>();
        entityIds = new List<int>();
        foreach (VmapSelection s in session.Selection)
        {
            if (s.Kind == VmapSelectionKind.Patch && s.PatchId != 0 && !patchIds.Contains(s.PatchId))
                patchIds.Add(s.PatchId);
            else if (s.Kind == VmapSelectionKind.Entity && s.EntityId != 0 && !entityIds.Contains(s.EntityId))
                entityIds.Add(s.EntityId);
        }
    }

    private static bool CanStretchOrScaleSelection(VmapEditSession session)
    {
        ExtractSelectedIds(session, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds);
        if (brushIds.Count > 0 || patchIds.Count > 0)
            return true;

        int pointCount = 0;
        foreach (int eid in entityIds)
        {
            if (session.Document.FindEntity(eid) is not { } e)
                continue;
            if (e.IsBrushEntity)
                return true;
            pointCount++;
        }

        // Multiple point entities can be spread apart with ScaleSelectionOp; a single point entity has fixed size.
        return pointCount >= 2;
    }

    private IVmapOp? BuildRotateOp(VmapEditSession session, Vector3 pivot, Vector3 axis, float degrees)
    {
        ExtractSelectedIds(session, out List<int> brushIds, out List<int> patchIds, out List<int> entityIds);
        var pointEntityIds = new List<int>();
        foreach (int eid in entityIds)
        {
            if (session.Document.FindEntity(eid) is not { } e)
                continue;
            if (e.IsBrushEntity)
            {
                foreach (int bid in e.BrushIds)
                    if (!brushIds.Contains(bid)) brushIds.Add(bid);
                foreach (int pid in e.PatchIds)
                    if (!patchIds.Contains(pid)) patchIds.Add(pid);
            }
            else
            {
                pointEntityIds.Add(eid);
            }
        }

        bool hasGeom = brushIds.Count > 0 || patchIds.Count > 0;
        bool hasPoints = pointEntityIds.Count > 0;

        if (hasGeom && !hasPoints)
            return new RotateSelectionOp(brushIds, patchIds, pivot, axis, degrees, TextureLock);

        if (!hasGeom && hasPoints && MathF.Abs(axis.Z) > 0.5f)
            return new RotateEntitiesOp(pointEntityIds, pivot, degrees * MathF.Sign(axis.Z));

        if (!hasGeom && !hasPoints)
            return null;

        // Mixed selection (or non-Z entity rotation): compute transformed clones atomically via SetObjectsOp.
        Quaternion q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * MathF.PI / 180f);
        var tempDoc = new VmapDocument();
        var rotatedBrushes = new List<VmapBrush>(brushIds.Count);
        foreach (int bid in brushIds)
        {
            if (session.Document.FindBrush(bid) is { } b)
                tempDoc.Brushes.Add(b.Clone());
        }
        var rotatedPatches = new List<VmapPatch>(patchIds.Count);
        foreach (int pid in patchIds)
        {
            if (session.Document.FindPatch(pid) is { } p)
                tempDoc.Patches.Add(p.Clone());
        }

        if (hasGeom && !new RotateSelectionOp(brushIds, patchIds, pivot, axis, degrees, TextureLock).Apply(tempDoc))
            return null;
        rotatedBrushes.AddRange(tempDoc.Brushes);
        rotatedPatches.AddRange(tempDoc.Patches);

        var rotatedEntities = new List<VmapEntity>(pointEntityIds.Count);
        foreach (int eid in pointEntityIds)
        {
            if (session.Document.FindEntity(eid) is not { } e)
                continue;
            VmapEntity copy = e.Clone();
            copy.SetOrigin(pivot + Vector3.Transform(copy.Origin() - pivot, q));
            rotatedEntities.Add(copy);
        }

        return new SetObjectsOp(
            rotatedBrushes,
            rotatedPatches,
            rotatedEntities,
            Array.Empty<int>(),
            Array.Empty<int>(),
            Array.Empty<int>(),
            $"Rotate {rotatedBrushes.Count + rotatedPatches.Count + rotatedEntities.Count} objects by {degrees:0.#}°");
    }

    private void ApplySelectWithGroup(VmapEditSession session, VmapSelection target)
    {
        int groupId = GroupSelectEnabled ? GroupIdOf(session.Document, target) : 0;
        if (groupId == 0)
        {
            session.Select(target);
            return;
        }

        List<VmapSelection> members = CollectGroupMembers(session.Document, groupId);
        if (members.Count > 0)
            session.SetSelection(members, $"Select group #{groupId}");
        else
            session.Select(target);
    }

    private void ApplyToggleWithGroup(VmapEditSession session, VmapSelection target)
    {
        int groupId = GroupSelectEnabled ? GroupIdOf(session.Document, target) : 0;
        if (groupId == 0)
        {
            session.ToggleSelect(target);
            return;
        }

        bool removing = IsTargetSelected(session, target);
        List<VmapSelection> members = CollectGroupMembers(session.Document, groupId);
        var next = new List<VmapSelection>(session.Selection);
        foreach (VmapSelection member in members)
        {
            int idx = next.FindIndex(s => SameSelection(s, member));
            if (removing && idx >= 0)
                next.RemoveAt(idx);
            else if (!removing && idx < 0)
                next.Add(member);
        }
        session.SetSelection(next, removing ? $"Remove group #{groupId}" : $"Add group #{groupId}");
    }

    private static int GroupIdOf(VmapDocument doc, VmapSelection sel) => sel.Kind switch
    {
        VmapSelectionKind.Brush => doc.FindBrush(sel.BrushId)?.GroupId ?? 0,
        VmapSelectionKind.Patch => doc.FindPatch(sel.PatchId)?.GroupId ?? 0,
        VmapSelectionKind.Entity => doc.FindEntity(sel.EntityId)?.GroupId ?? 0,
        _ => 0,
    };

    private static List<VmapSelection> CollectGroupMembers(VmapDocument doc, int groupId)
    {
        var list = new List<VmapSelection>();
        foreach (VmapBrush b in doc.Brushes)
            if (b.GroupId == groupId)
                list.Add(VmapSelection.OfBrush(b.Id));
        foreach (VmapPatch p in doc.Patches)
            if (p.GroupId == groupId)
                list.Add(VmapSelection.OfPatch(p.Id));
        foreach (VmapEntity e in doc.Entities)
            if (e.GroupId == groupId && !e.IsBrushEntity)
                list.Add(VmapSelection.OfEntity(e.Id));
        return list;
    }

    private void RememberBrushDepthFromSelection(VmapEditSession session, RadiantPaneAxis axis)
    {
        List<int> brushIds = session.SelectedBrushIds();
        if (brushIds.Count == 0)
            return;
        if (!VmapEdit.TryGetSelectionBounds(session.Document, brushIds, null, null, null, out Vector3 lo, out Vector3 hi))
            return;

        float d0 = RadiantPaneAxisInfo.Depth(axis, lo);
        float d1 = RadiantPaneAxisInfo.Depth(axis, hi);
        float loD = MathF.Min(d0, d1);
        float hiD = MathF.Max(d0, d1);
        float span = hiD - loD;
        if (span >= 1f && float.IsFinite(span))
        {
            LastBrushDepthMin = loD;
            LastBrushThickness = span;
        }
    }

    private static bool ExecuteOp(VmapEditSession session, IVmapOp op, Func<IVmapOp, bool>? commitOp)
        => commitOp is not null ? commitOp(op) : session.Apply(op);

    private static bool IsTargetSelected(VmapEditSession session, VmapSelection target)
    {
        for (int i = 0; i < session.Selection.Count; i++)
            if (SameSelection(session.Selection[i], target))
                return true;
        return false;
    }

    private static bool SameSelection(VmapSelection a, VmapSelection b)
        => a.Kind == b.Kind
        && a.BrushId == b.BrushId
        && a.FaceIndex == b.FaceIndex
        && a.PatchId == b.PatchId
        && a.EntityId == b.EntityId;

    private static bool SameCandidateSet(List<VmapSelection> prev, List<VmapSelection> cur)
    {
        if (prev.Count != cur.Count)
            return false;
        for (int i = 0; i < prev.Count; i++)
            if (!SameSelection(prev[i], cur[i]))
                return false;
        return true;
    }

    private void ResetClickCycle()
    {
        _lastClickAxis = null;
        _lastClickCandidates.Clear();
        _lastClickCycleIndex = -1;
    }

    private RadiantHoverPreview StoreHover(RadiantHoverPreview preview)
    {
        LastHover = preview;
        if (DragMode == RadiantDragMode.None)
            LastStatus = preview.Status;
        return preview;
    }

    private static string DescribeTarget(VmapDocument doc, VmapSelection sel) => sel.Kind switch
    {
        VmapSelectionKind.Brush => $"Brush #{sel.BrushId}",
        VmapSelectionKind.Patch => $"Patch #{sel.PatchId}",
        VmapSelectionKind.Entity => doc.FindEntity(sel.EntityId) is { } e && !string.IsNullOrWhiteSpace(e.ClassName)
            ? $"{e.ClassName} #{sel.EntityId}"
            : $"Entity #{sel.EntityId}",
        _ => "object",
    };

    private string FormatDim(float quakeUnits)
        => EditorDragReadoutModel.FormatDimension(quakeUnits, UnitMode);

    private string FormatSignedDim(float quakeUnits)
    {
        if (!float.IsFinite(quakeUnits) || MathF.Abs(quakeUnits) < 0.05f)
            return UnitMode == EditorUnitMode.Metres ? "0.0m" : "0u";
        string abs = FormatDim(MathF.Abs(quakeUnits));
        return quakeUnits > 0f ? $"+{abs}" : $"-{abs}";
    }

    private string FormatCoord2D(RadiantPaneAxis axis, Vector2 uv)
        => $"{RadiantPaneAxisInfo.HorizontalName(axis)} {OrthoPaneViewport.FormatRulerTick(uv.X, UnitMode)}, "
         + $"{RadiantPaneAxisInfo.VerticalName(axis)} {OrthoPaneViewport.FormatRulerTick(uv.Y, UnitMode)}";
}
