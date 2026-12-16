using System.Globalization;
using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// The 10 parametric map-building shapes supported by the Shape Builder framework (backlog T11 &amp; T12,
/// overhaul plan §5 mockup 3-D &amp; §9).
/// </summary>
public enum EditorShapeKind
{
    Box = 0,
    Ramp = 1,
    Cylinder = 2,
    Cone = 3,
    Sphere = 4,
    Arch = 5,
    StraightStairs = 6,
    SpiralStairs = 7,
    HollowRoom = 8,
    CutOpening = 9,
}

/// <summary>
/// Walkability and player-clearance verdict produced by <see cref="VmapShapeBuilders.EvaluateFit"/>.
/// </summary>
public enum ShapeFitVerdict
{
    /// <summary>Meets player-scale clearance, riser, and slope guidelines.</summary>
    Ok = 0,

    /// <summary>Usable with trade-offs (crouch-only clearance, steep walkable slope, or tight tread/room).</summary>
    Caution = 1,

    /// <summary>Violates hard player physics constraints (too steep, too tall to step, too narrow, or collapsed).</summary>
    Blocked = 2,
}

/// <summary>
/// Live plain-English fit check result shown on the Shape Builder card (backlog T11, mockup 3-D).
/// </summary>
public sealed record ShapeFitReport(
    ShapeFitVerdict Verdict,
    string Summary,
    string? Detail = null);

/// <summary>
/// Interactive workflow phase of <see cref="ShapeBuilderSession"/> (backlog T11).
/// </summary>
public enum ShapeBuilderState
{
    /// <summary>No shape builder preview is active.</summary>
    Idle = 0,

    /// <summary>Mapper is actively dragging the 2D/3D footprint in the viewport.</summary>
    DraggingFootprint = 1,

    /// <summary>Ghost is live in-world and parameters are being tuned on the card or by handles before placing.</summary>
    AdjustingCard = 2,
}

/// <summary>
/// Complete parameter specification for all 10 <see cref="EditorShapeKind"/> builders (backlog T11 &amp; T12).
/// Pure Godot-free value record so live card edits, undoable op construction, and unit tests share one contract.
/// </summary>
public sealed record ShapeBuilderSpec
{
    public const string DefaultMaterial = "textures/exx/base_wall01";
    public const string DefaultFrameMaterial = "textures/exx/base_trim01";

    public EditorShapeKind Kind { get; init; } = EditorShapeKind.Box;

    /// <summary>Axis-aligned placement bounds minimum corner in Quake units.</summary>
    public Vector3 Min { get; init; } = new(-64f, -64f, 0f);

    /// <summary>Axis-aligned placement bounds maximum corner in Quake units.</summary>
    public Vector3 Max { get; init; } = new(64f, 64f, 128f);

    /// <summary>Primary surface shader applied to generated brushes.</summary>
    public string Material { get; init; } = DefaultMaterial;

    /// <summary>Trim/frame shader applied to optional doorway/window frame brushes.</summary>
    public string FrameMaterial { get; init; } = DefaultFrameMaterial;

    /// <summary>Radial side count for <see cref="EditorShapeKind.Cylinder"/>, <see cref="EditorShapeKind.Cone"/>, <see cref="EditorShapeKind.Sphere"/>, and spiral center pillars (3..32).</summary>
    public int Sides { get; init; } = 12;

    /// <summary>Latitude band count for <see cref="EditorShapeKind.Sphere"/> (2..16).</summary>
    public int Rings { get; init; } = 6;

    /// <summary>Arc segment count for <see cref="EditorShapeKind.Arch"/> (2..24).</summary>
    public int Segments { get; init; } = 8;

    /// <summary>Step count for <see cref="EditorShapeKind.StraightStairs"/> and <see cref="EditorShapeKind.SpiralStairs"/>.</summary>
    public int StepCount { get; init; } = 6;

    /// <summary>Cardinal orientation 0..3: 0 = +X, 1 = +Y, 2 = -X, 3 = -Y.</summary>
    public int Direction { get; init; } = 0;

    /// <summary>Slab thickness in Quake units for <see cref="EditorShapeKind.HollowRoom"/>.</summary>
    public float WallThickness { get; init; } = 16f;

    /// <summary>Through-wall depth for <see cref="EditorShapeKind.Arch"/> (0 = derive from bounds).</summary>
    public float Thickness { get; init; } = 0f;

    /// <summary>Optional continuous yaw rotation in degrees around Z (used by <see cref="EditorShapeKind.Arch"/> and <see cref="EditorShapeKind.SpiralStairs"/>).</summary>
    public float Rotation { get; init; } = 0f;

    /// <summary>Clear opening width for <see cref="EditorShapeKind.Arch"/> and <see cref="EditorShapeKind.CutOpening"/> (0 = derive from bounds).</summary>
    public float OpeningWidth { get; init; } = 0f;

    /// <summary>Clear opening height for <see cref="EditorShapeKind.Arch"/> and <see cref="EditorShapeKind.CutOpening"/> (0 = derive from bounds).</summary>
    public float OpeningHeight { get; init; } = 0f;

    /// <summary>Height from <see cref="Min"/>.Z to bottom of a <see cref="EditorShapeKind.CutOpening"/> (0 = doorway, &gt; 0 = window).</summary>
    public float SillHeight { get; init; } = 0f;

    /// <summary>Thickness of optional 3- or 4-sided frame jambs/lintel/sill around <see cref="EditorShapeKind.CutOpening"/>.</summary>
    public float FrameThickness { get; init; } = 8f;

    /// <summary>Whether <see cref="EditorShapeKind.CutOpening"/> generates surrounding trim/frame brushes.</summary>
    public bool IncludeFrame { get; init; } = true;

    /// <summary>Whether <see cref="EditorShapeKind.StraightStairs"/> steps extend down to <see cref="Min"/>.Z (solid) or float as open treads.</summary>
    public bool SolidUnderside { get; init; } = true;

    /// <summary>
    /// When true, <see cref="Min"/>/<see cref="Max"/> specify the EXACT interior void of <see cref="EditorShapeKind.HollowRoom"/>
    /// and walls expand outward. When false, they specify exact exterior bounds and walls inset inward.
    /// </summary>
    public bool BoundsAreInterior { get; init; } = false;

    /// <summary>Inner hole / pillar radius in Quake units for <see cref="EditorShapeKind.SpiralStairs"/>.</summary>
    public float InnerRadius { get; init; } = 24f;

    /// <summary>Total sweep angle in degrees for <see cref="EditorShapeKind.SpiralStairs"/> (15..1080).</summary>
    public float TotalAngleDeg { get; init; } = 180f;

    /// <summary>Sweep direction for <see cref="EditorShapeKind.SpiralStairs"/> (false = counter-clockwise from above, true = clockwise).</summary>
    public bool Clockwise { get; init; } = false;

    /// <summary>Whether <see cref="EditorShapeKind.SpiralStairs"/> emits a central cylindrical column when <see cref="InnerRadius"/> &gt;= 4u.</summary>
    public bool IncludeCenterPillar { get; init; } = true;

    /// <summary>Top cap radius for truncated <see cref="EditorShapeKind.Cone"/> (0 = sharp apex).</summary>
    public float TopRadius { get; init; } = 0f;

    /// <summary>Convenience fractional turn count (<c>TotalAngleDeg / 360</c>) for <see cref="EditorShapeKind.SpiralStairs"/>.</summary>
    public float Turns
    {
        get => TotalAngleDeg / 360f;
        init => TotalAngleDeg = value * 360f;
    }

    /// <summary>Component-wise minimum of <see cref="Min"/> and <see cref="Max"/>.</summary>
    public Vector3 NormalizedMin => Vector3.Min(Min, Max);

    /// <summary>Component-wise maximum of <see cref="Min"/> and <see cref="Max"/>.</summary>
    public Vector3 NormalizedMax => Vector3.Max(Min, Max);

    /// <summary>Extents (Width along X, Depth along Y, Height along Z).</summary>
    public Vector3 Size => NormalizedMax - NormalizedMin;

    /// <summary>Direction normalized into 0..3 (<c>0=+X, 1=+Y, 2=-X, 3=-Y</c>).</summary>
    public int NormalizedDirection => ((Direction % 4) + 4) % 4;
}

/// <summary>
/// Godot-free parametric brush generators, player-scale fit checker, and atomic undoable op builders
/// for all 10 map-editor shapes (backlog T11 &amp; T12).
///
/// Every generated brush is constructed from outward-facing planes (<c>Dot(Normal, p) &lt;= Dist</c>)
/// with axial texture projections and verified closed-convex via <see cref="VmapWinding.IsClosedConvex"/>.
/// </summary>
public static class VmapShapeBuilders
{
    /// <summary>Q3 native <c>CONTENTS_SOLID</c> bit assigned to generated solid brushes.</summary>
    public const int Q3ContentsSolid = 1;

    /// <summary>Minimum allowed extent on any axis to prevent numerical slivers.</summary>
    public const float MinExtent = 1f;

    // ---- Player-scale physics thresholds (backlog T11 / T12) ----
    public const float PlayerWidth = 32f;
    public const float StandingHeight = 72f;
    public const float CrouchHeight = 36f;
    public const float MaxStepHeight = 31f;
    public const float MaxWalkableSlopeDeg = 45f;
    public const float SteepSlopeCautionDeg = 35f;
    public const float MinTreadDepth = 16f;
    public const float MinRoomSpan = 64f;

    /// <summary>All 10 shape kinds in display order.</summary>
    public static readonly IReadOnlyList<EditorShapeKind> AllShapes = new[]
    {
        EditorShapeKind.Box,
        EditorShapeKind.Ramp,
        EditorShapeKind.Cylinder,
        EditorShapeKind.Cone,
        EditorShapeKind.Sphere,
        EditorShapeKind.Arch,
        EditorShapeKind.StraightStairs,
        EditorShapeKind.SpiralStairs,
        EditorShapeKind.HollowRoom,
        EditorShapeKind.CutOpening,
    };

    /// <summary>Plain-English title for a shape kind.</summary>
    public static string DisplayName(EditorShapeKind kind) => kind switch
    {
        EditorShapeKind.Box => "Box",
        EditorShapeKind.Ramp => "Ramp",
        EditorShapeKind.Cylinder => "Cylinder",
        EditorShapeKind.Cone => "Cone",
        EditorShapeKind.Sphere => "Sphere",
        EditorShapeKind.Arch => "Arch",
        EditorShapeKind.StraightStairs => "Straight Stairs",
        EditorShapeKind.SpiralStairs => "Spiral Stairs",
        EditorShapeKind.HollowRoom => "Hollow Room",
        EditorShapeKind.CutOpening => "Cut Opening",
        _ => kind.ToString(),
    };

    /// <summary>Compact button label fitting a 5-column shape selector strip.</summary>
    public static string ShortLabel(EditorShapeKind kind) => kind switch
    {
        EditorShapeKind.Box => "Box",
        EditorShapeKind.Ramp => "Ramp",
        EditorShapeKind.Cylinder => "Cylinder",
        EditorShapeKind.Cone => "Cone",
        EditorShapeKind.Sphere => "Sphere",
        EditorShapeKind.Arch => "Arch",
        EditorShapeKind.StraightStairs => "Stairs",
        EditorShapeKind.SpiralStairs => "Spiral",
        EditorShapeKind.HollowRoom => "Room",
        EditorShapeKind.CutOpening => "Opening",
        _ => kind.ToString(),
    };

    /// <summary>Canonical console argument token for <c>editor_shape &lt;token&gt;</c>.</summary>
    public static string CommandToken(EditorShapeKind kind) => kind switch
    {
        EditorShapeKind.Box => "box",
        EditorShapeKind.Ramp => "ramp",
        EditorShapeKind.Cylinder => "cylinder",
        EditorShapeKind.Cone => "cone",
        EditorShapeKind.Sphere => "sphere",
        EditorShapeKind.Arch => "arch",
        EditorShapeKind.StraightStairs => "straight_stairs",
        EditorShapeKind.SpiralStairs => "spiral_stairs",
        EditorShapeKind.HollowRoom => "hollow_room",
        EditorShapeKind.CutOpening => "cut_opening",
        _ => "box",
    };

    /// <summary>Parse a user or console token into an <see cref="EditorShapeKind"/>.</summary>
    public static bool TryParseKind(string? raw, out EditorShapeKind kind)
    {
        kind = EditorShapeKind.Box;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string token = raw.Trim().ToLowerInvariant().Replace("-", "_");
        switch (token)
        {
            case "box":
            case "cube":
            case "block":
                kind = EditorShapeKind.Box;
                return true;
            case "ramp":
            case "wedge":
            case "slope":
                kind = EditorShapeKind.Ramp;
                return true;
            case "cylinder":
            case "cyl":
            case "prism":
            case "pillar":
                kind = EditorShapeKind.Cylinder;
                return true;
            case "cone":
            case "pyramid":
            case "frustum":
                kind = EditorShapeKind.Cone;
                return true;
            case "sphere":
            case "ball":
            case "dome":
                kind = EditorShapeKind.Sphere;
                return true;
            case "arch":
            case "archway":
                kind = EditorShapeKind.Arch;
                return true;
            case "straight_stairs":
            case "straightstairs":
            case "stairs":
            case "stair":
            case "steps":
                kind = EditorShapeKind.StraightStairs;
                return true;
            case "spiral_stairs":
            case "spiralstairs":
            case "spiral":
                kind = EditorShapeKind.SpiralStairs;
                return true;
            case "hollow_room":
            case "hollowroom":
            case "room":
            case "hollow":
                kind = EditorShapeKind.HollowRoom;
                return true;
            case "cut_opening":
            case "cutopening":
            case "opening":
            case "door":
            case "doorway":
            case "window":
            case "cut":
                kind = EditorShapeKind.CutOpening;
                return true;
            default:
                return Enum.TryParse(raw.Trim(), ignoreCase: true, out kind) && Enum.IsDefined(kind);
        }
    }

    /// <summary>
    /// Construct player-scale default dimensions for <paramref name="kind"/> resting on
    /// <paramref name="anchorBottomCenter"/>.
    /// </summary>
    public static ShapeBuilderSpec DefaultSpecFor(
        EditorShapeKind kind,
        Vector3 anchorBottomCenter,
        string? material = null,
        float gridSnap = 16f)
    {
        Vector3 anchor = gridSnap > 0f ? VmapEdit.SnapToGrid(anchorBottomCenter, gridSnap) : anchorBottomCenter;
        string mat = string.IsNullOrWhiteSpace(material) ? ShapeBuilderSpec.DefaultMaterial : material;

        Vector3 size = kind switch
        {
            EditorShapeKind.Box => new Vector3(128f, 128f, 128f),
            EditorShapeKind.Ramp => new Vector3(192f, 128f, 96f),
            EditorShapeKind.Cylinder => new Vector3(96f, 96f, 128f),
            EditorShapeKind.Cone => new Vector3(96f, 96f, 128f),
            EditorShapeKind.Sphere => new Vector3(128f, 128f, 128f),
            EditorShapeKind.Arch => new Vector3(160f, 32f, 160f),
            EditorShapeKind.StraightStairs => new Vector3(192f, 128f, 96f),
            EditorShapeKind.SpiralStairs => new Vector3(192f, 192f, 128f),
            EditorShapeKind.HollowRoom => new Vector3(256f, 256f, 160f),
            EditorShapeKind.CutOpening => new Vector3(64f, 48f, 96f),
            _ => new Vector3(128f, 128f, 128f),
        };

        var min = new Vector3(anchor.X - size.X * 0.5f, anchor.Y - size.Y * 0.5f, anchor.Z);
        var max = new Vector3(anchor.X + size.X * 0.5f, anchor.Y + size.Y * 0.5f, anchor.Z + size.Z);

        return kind switch
        {
            EditorShapeKind.Cylinder => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat, Sides = 12,
            },
            EditorShapeKind.Cone => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat, Sides = 12, TopRadius = 0f,
            },
            EditorShapeKind.Sphere => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat, Sides = 12, Rings = 6,
            },
            EditorShapeKind.Arch => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat,
                Segments = 8, OpeningWidth = 96f, OpeningHeight = 112f, Thickness = 32f,
            },
            EditorShapeKind.StraightStairs => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat,
                StepCount = 6, Direction = 0, SolidUnderside = true,
            },
            EditorShapeKind.SpiralStairs => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat,
                StepCount = 8, TotalAngleDeg = 180f, InnerRadius = 24f,
                Clockwise = false, IncludeCenterPillar = true, Sides = 12,
            },
            EditorShapeKind.HollowRoom => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat,
                WallThickness = 16f, BoundsAreInterior = false,
            },
            EditorShapeKind.CutOpening => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat,
                OpeningWidth = 64f, OpeningHeight = 96f, SillHeight = 0f,
                IncludeFrame = true, FrameThickness = 8f, Direction = 0,
            },
            _ => new ShapeBuilderSpec
            {
                Kind = kind, Min = min, Max = max, Material = mat, Direction = 0,
            },
        };
    }

    // =========================================================================
    //  Player-scale fit checker (T11)
    // =========================================================================

    /// <summary>
    /// Evaluate <paramref name="spec"/> against player movement &amp; clearance dimensions
    /// (<c>32u</c> wide, <c>72u</c> standing, <c>36u</c> crouch, <c>31u</c> max step-up, <c>45°</c> max slope).
    /// </summary>
    public static ShapeFitReport EvaluateFit(ShapeBuilderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        Vector3 size = spec.Size;
        if (!IsFinite(size) || size.X < MinExtent || size.Y < MinExtent || size.Z < MinExtent)
        {
            return new ShapeFitReport(
                ShapeFitVerdict.Blocked,
                "Bounds too small (minimum 1u per axis)");
        }

        int dir = spec.NormalizedDirection;

        switch (spec.Kind)
        {
            case EditorShapeKind.StraightStairs:
            {
                int steps = Math.Clamp(spec.StepCount, 1, 64);
                float riser = size.Z / steps;
                float run = (dir & 1) == 0 ? size.X : size.Y;
                float width = (dir & 1) == 0 ? size.Y : size.X;
                float tread = run / steps;

                if (riser > MaxStepHeight + 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Step {Fmt(riser)}u · Too tall to climb (max {Fmt(MaxStepHeight)}u)",
                        $"Raise step count to at least {(int)MathF.Ceiling(size.Z / MaxStepHeight)} or reduce height.");
                }

                if (width < PlayerWidth - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Width {Fmt(width)}u · Too narrow for a player (min {Fmt(PlayerWidth)}u)",
                        $"Widen stairs to at least {Fmt(PlayerWidth)}u.");
                }

                if (tread < MinTreadDepth - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Caution,
                        $"Step {Fmt(riser)}u · Tight tread {Fmt(tread)}u (min {Fmt(MinTreadDepth)}u)",
                        $"Lengthen run or lower step count for comfortable footing.");
                }

                return new ShapeFitReport(
                    ShapeFitVerdict.Ok,
                    $"Step {Fmt(riser)}u · Walkable",
                    $"{steps} steps · tread {Fmt(tread)}u · width {Fmt(width)}u");
            }

            case EditorShapeKind.SpiralStairs:
            {
                int steps = Math.Clamp(spec.StepCount, 2, 64);
                float riser = size.Z / steps;
                float outerR = MathF.Min(size.X, size.Y) * 0.5f;
                float innerR = Math.Clamp(spec.InnerRadius, 0f, MathF.Max(0f, outerR - 1f));
                float walkWidth = outerR - innerR;
                float totalAngle = Math.Clamp(spec.TotalAngleDeg, 15f, 1080f);
                float midR = (innerR + outerR) * 0.5f;
                float tread = midR * (totalAngle * MathF.PI / 180f) / steps;

                if (riser > MaxStepHeight + 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Step {Fmt(riser)}u · Too tall to climb (max {Fmt(MaxStepHeight)}u)",
                        $"Raise step count to at least {(int)MathF.Ceiling(size.Z / MaxStepHeight)}.");
                }

                if (walkWidth < PlayerWidth - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Path width {Fmt(walkWidth)}u · Too narrow for a player (min {Fmt(PlayerWidth)}u)",
                        $"Increase diameter or reduce inner radius.");
                }

                if (totalAngle >= 360f)
                {
                    float risePerTurn = size.Z * (360f / totalAngle);
                    if (risePerTurn < StandingHeight - 1e-3f)
                    {
                        return new ShapeFitReport(
                            ShapeFitVerdict.Caution,
                            $"Spiral headroom {Fmt(risePerTurn)}u per turn (standing needs {Fmt(StandingHeight)}u)",
                            $"Increase total height or reduce turns.");
                    }
                }

                if (tread < MinTreadDepth - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Caution,
                        $"Step {Fmt(riser)}u · Tight tread {Fmt(tread)}u (min {Fmt(MinTreadDepth)}u)",
                        $"Increase radius or sweep angle, or reduce step count.");
                }

                return new ShapeFitReport(
                    ShapeFitVerdict.Ok,
                    $"Step {Fmt(riser)}u · Walkable",
                    $"{steps} steps · {Fmt(totalAngle)}° · path {Fmt(walkWidth)}u wide");
            }

            case EditorShapeKind.Ramp:
            {
                float run = (dir & 1) == 0 ? size.X : size.Y;
                float width = (dir & 1) == 0 ? size.Y : size.X;
                float slopeDeg = MathF.Atan2(size.Z, MathF.Max(run, 1e-4f)) * (180f / MathF.PI);

                if (slopeDeg > MaxWalkableSlopeDeg + 0.05f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Slope {slopeDeg:0.0}° · Too steep to walk (max 45°)",
                        $"Extend run to at least {Fmt(size.Z)}u for a 45° slope.");
                }

                if (width < PlayerWidth - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Width {Fmt(width)}u · Too narrow for a player (min {Fmt(PlayerWidth)}u)");
                }

                if (slopeDeg > SteepSlopeCautionDeg)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Caution,
                        $"Slope {slopeDeg:0.0}° · Steep but walkable",
                        $"Rise {Fmt(size.Z)}u over {Fmt(run)}u run");
                }

                return new ShapeFitReport(
                    ShapeFitVerdict.Ok,
                    $"Slope {slopeDeg:0.0}° · Walkable",
                    $"Rise {Fmt(size.Z)}u over {Fmt(run)}u run");
            }

            case EditorShapeKind.Arch:
            case EditorShapeKind.CutOpening:
            {
                (float openW, float openH) = ResolveOpeningDimensions(spec);

                if (openW < PlayerWidth - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Opening {Fmt(openW)}u wide · Too narrow for a player (min {Fmt(PlayerWidth)}u)");
                }

                if (openH < CrouchHeight - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Opening {Fmt(openH)}u tall · Too low to pass (min {Fmt(CrouchHeight)}u crouch)");
                }

                if (openH < StandingHeight - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Caution,
                        $"Opening {Fmt(openW)} × {Fmt(openH)}u · Crouch-only (standing needs {Fmt(StandingHeight)}u)");
                }

                if (spec.Kind == EditorShapeKind.CutOpening && spec.SillHeight > MaxStepHeight)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Ok,
                        $"Window {Fmt(openW)} × {Fmt(openH)}u · Sill {Fmt(spec.SillHeight)}u",
                        spec.IncludeFrame ? $"4-sided frame ({Fmt(spec.FrameThickness)}u)" : "Frameless cutout");
                }

                return new ShapeFitReport(
                    ShapeFitVerdict.Ok,
                    $"Opening {Fmt(openW)} × {Fmt(openH)}u · Fits player",
                    spec.Kind == EditorShapeKind.Arch
                        ? $"{Math.Clamp(spec.Segments, 2, 24)} arch segments"
                        : spec.IncludeFrame ? $"Framed ({Fmt(spec.FrameThickness)}u)" : "Frameless cutout");
            }

            case EditorShapeKind.HollowRoom:
            {
                float t = spec.WallThickness;
                if (!float.IsFinite(t) || t < MinExtent)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        "Wall thickness must be at least 1u");
                }

                Vector3 interior = spec.BoundsAreInterior
                    ? size
                    : size - new Vector3(t * 2f, t * 2f, t * 2f);

                if (interior.X < MinExtent || interior.Y < MinExtent || interior.Z < MinExtent)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        "Wall thickness exceeds room bounds");
                }

                if (interior.X < PlayerWidth - 1e-3f || interior.Y < PlayerWidth - 1e-3f || interior.Z < CrouchHeight - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Blocked,
                        $"Interior {Fmt(interior.X)} × {Fmt(interior.Y)} × {Fmt(interior.Z)}u · Too small for a player");
                }

                if (interior.Z < StandingHeight - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Caution,
                        $"Interior height {Fmt(interior.Z)}u · Crouch-only (standing needs {Fmt(StandingHeight)}u)");
                }

                if (interior.X < MinRoomSpan - 1e-3f || interior.Y < MinRoomSpan - 1e-3f)
                {
                    return new ShapeFitReport(
                        ShapeFitVerdict.Caution,
                        $"Interior {Fmt(interior.X)} × {Fmt(interior.Y)}u · Tight room (recommended ≥ {Fmt(MinRoomSpan)}u)");
                }

                return new ShapeFitReport(
                    ShapeFitVerdict.Ok,
                    $"Interior {Fmt(interior.X)} × {Fmt(interior.Y)} × {Fmt(interior.Z)}u · Fits player",
                    $"6 non-overlapping slabs · wall {Fmt(t)}u");
            }

            default:
            {
                string label = DisplayName(spec.Kind);
                string dims = $"{Fmt(size.X)} × {Fmt(size.Y)} × {Fmt(size.Z)}u";
                if (spec.Kind == EditorShapeKind.Box && size.Z <= MaxStepHeight + 1e-3f)
                    return new ShapeFitReport(ShapeFitVerdict.Ok, $"{label} {dims} · Step-up height");
                return new ShapeFitReport(ShapeFitVerdict.Ok, $"{label} {dims} · Ready to place");
            }
        }
    }

    // =========================================================================
    //  Brush generators for all 10 shapes (T12)
    // =========================================================================

    /// <summary>
    /// Generate valid closed convex <see cref="VmapBrush"/>es for <paramref name="spec"/>.
    /// For <see cref="EditorShapeKind.CutOpening"/>, returns the optional frame brushes (or the cutout box
    /// brush when <see cref="ShapeBuilderSpec.IncludeFrame"/> is false) so preview &amp; geometry validation
    /// always have concrete solids; use <see cref="BuildPlaceShapeOp"/> to carve intersecting walls.
    /// </summary>
    public static List<VmapBrush> GenerateBrushes(ShapeBuilderSpec spec, Func<int> allocateBrushId)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(allocateBrushId);

        var brushes = new List<VmapBrush>();
        Vector3 min = spec.NormalizedMin;
        Vector3 max = spec.NormalizedMax;
        Vector3 size = max - min;
        if (!IsFinite(min) || !IsFinite(max) || size.X < MinExtent || size.Y < MinExtent || size.Z < MinExtent)
            return brushes;

        string material = string.IsNullOrWhiteSpace(spec.Material) ? ShapeBuilderSpec.DefaultMaterial : spec.Material;

        switch (spec.Kind)
        {
            case EditorShapeKind.Box:
                AddIfValid(brushes, MakeBoxBrush(allocateBrushId(), min, max, material));
                break;

            case EditorShapeKind.Ramp:
                GenerateRamp(brushes, min, max, spec.NormalizedDirection, material, allocateBrushId);
                break;

            case EditorShapeKind.Cylinder:
                GenerateCylinder(brushes, min, max, Math.Clamp(spec.Sides, 3, 32), material, allocateBrushId);
                break;

            case EditorShapeKind.Cone:
                GenerateCone(brushes, min, max, Math.Clamp(spec.Sides, 3, 32), spec.TopRadius, material, allocateBrushId);
                break;

            case EditorShapeKind.Sphere:
                GenerateSphere(brushes, min, max, Math.Clamp(spec.Sides, 4, 32), Math.Clamp(spec.Rings, 2, 16), material, allocateBrushId);
                break;

            case EditorShapeKind.Arch:
                GenerateArch(brushes, spec, min, max, material, allocateBrushId);
                break;

            case EditorShapeKind.StraightStairs:
                GenerateStraightStairs(brushes, min, max, Math.Clamp(spec.StepCount, 1, 64),
                    spec.NormalizedDirection, spec.SolidUnderside, material, allocateBrushId);
                break;

            case EditorShapeKind.SpiralStairs:
                GenerateSpiralStairs(brushes, spec, min, max, material, allocateBrushId);
                break;

            case EditorShapeKind.HollowRoom:
                GenerateHollowRoom(brushes, min, max, spec.WallThickness, spec.BoundsAreInterior, material, allocateBrushId);
                break;

            case EditorShapeKind.CutOpening:
                if (spec.IncludeFrame && spec.FrameThickness >= MinExtent)
                {
                    brushes.AddRange(BuildCutOpeningFrameBrushes(spec, allocateBrushId));
                }
                else if (BuildCutOpeningCutterBrush(spec, allocateBrushId()) is { } cutter)
                {
                    AddIfValid(brushes, cutter);
                }
                break;
        }

        return brushes;
    }

    /// <summary>
    /// Build the exact cutout volume brush carved out of intersecting walls by <see cref="EditorShapeKind.CutOpening"/>.
    /// When <see cref="ShapeBuilderSpec.IncludeFrame"/> is true, the cutout includes the frame thickness around the
    /// clear passage so frame brushes sit cleanly inside the carved wall with zero overlap.
    /// </summary>
    public static VmapBrush? BuildCutOpeningCutterBrush(ShapeBuilderSpec spec, int brushId = 0)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!TryResolveCutOpeningBoxes(spec, null, out Vector3 cutMin, out Vector3 cutMax, out _, out _, out _, out _))
            return null;

        string mat = string.IsNullOrWhiteSpace(spec.Material) ? ShapeBuilderSpec.DefaultMaterial : spec.Material;
        VmapBrush brush = MakeBoxBrush(brushId, cutMin, cutMax, mat);
        return VmapWinding.IsClosedConvex(brush) ? brush : null;
    }

    /// <summary>
    /// Build the optional 3-sided (doorway) or 4-sided (window) non-overlapping frame brushes around
    /// <see cref="EditorShapeKind.CutOpening"/>.
    /// </summary>
    public static List<VmapBrush> BuildCutOpeningFrameBrushes(
        ShapeBuilderSpec spec,
        Func<int> allocateBrushId,
        (float MinV, float MaxV)? clampThroughSpan = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(allocateBrushId);

        var result = new List<VmapBrush>(4);
        if (!spec.IncludeFrame || spec.FrameThickness < MinExtent)
            return result;

        if (!TryResolveCutOpeningBoxes(
                spec,
                clampThroughSpan,
                out Vector3 cutMin,
                out Vector3 cutMax,
                out Vector3 clearMin,
                out Vector3 clearMax,
                out bool widthAlongX,
                out bool hasSill))
        {
            return result;
        }

        string frameMat = !string.IsNullOrWhiteSpace(spec.FrameMaterial)
            ? spec.FrameMaterial
            : (!string.IsNullOrWhiteSpace(spec.Material) ? spec.Material : ShapeBuilderSpec.DefaultFrameMaterial);

        if (widthAlongX)
        {
            // Left jamb (-X), full carved Z span
            AddIfValid(result, MakeBoxBrush(
                allocateBrushId(),
                new Vector3(cutMin.X, cutMin.Y, cutMin.Z),
                new Vector3(clearMin.X, cutMax.Y, cutMax.Z),
                frameMat));
            // Right jamb (+X), full carved Z span
            AddIfValid(result, MakeBoxBrush(
                allocateBrushId(),
                new Vector3(clearMax.X, cutMin.Y, cutMin.Z),
                new Vector3(cutMax.X, cutMax.Y, cutMax.Z),
                frameMat));
            // Top lintel (+Z), strictly between left & right jambs
            AddIfValid(result, MakeBoxBrush(
                allocateBrushId(),
                new Vector3(clearMin.X, cutMin.Y, clearMax.Z),
                new Vector3(clearMax.X, cutMax.Y, cutMax.Z),
                frameMat));
            // Bottom sill (-Z) for window openings (4-sided frame)
            if (hasSill && clearMin.Z - cutMin.Z >= MinExtent * 0.5f)
            {
                AddIfValid(result, MakeBoxBrush(
                    allocateBrushId(),
                    new Vector3(clearMin.X, cutMin.Y, cutMin.Z),
                    new Vector3(clearMax.X, cutMax.Y, clearMin.Z),
                    frameMat));
            }
        }
        else
        {
            // Left jamb (-Y), full carved Z span
            AddIfValid(result, MakeBoxBrush(
                allocateBrushId(),
                new Vector3(cutMin.X, cutMin.Y, cutMin.Z),
                new Vector3(cutMax.X, clearMin.Y, cutMax.Z),
                frameMat));
            // Right jamb (+Y), full carved Z span
            AddIfValid(result, MakeBoxBrush(
                allocateBrushId(),
                new Vector3(cutMin.X, clearMax.Y, cutMin.Z),
                new Vector3(cutMax.X, cutMax.Y, cutMax.Z),
                frameMat));
            // Top lintel (+Z), strictly between jambs
            AddIfValid(result, MakeBoxBrush(
                allocateBrushId(),
                new Vector3(cutMin.X, clearMin.Y, clearMax.Z),
                new Vector3(cutMax.X, clearMax.Y, cutMax.Z),
                frameMat));
            // Bottom sill (-Z) for window openings (4-sided frame)
            if (hasSill && clearMin.Z - cutMin.Z >= MinExtent * 0.5f)
            {
                AddIfValid(result, MakeBoxBrush(
                    allocateBrushId(),
                    new Vector3(cutMin.X, clearMin.Y, cutMin.Z),
                    new Vector3(cutMax.X, clearMax.Y, clearMin.Z),
                    frameMat));
            }
        }

        return result;
    }

    // =========================================================================
    //  Atomic undoable op builder (T11 & T12)
    // =========================================================================

    /// <summary>
    /// Build a single atomic undoable <see cref="IVmapOp"/> placing <paramref name="spec"/> into
    /// <paramref name="doc"/>:
    /// <list type="bullet">
    ///   <item>Shapes 1–9: one <see cref="AddObjectsOp"/> adding all generated brushes.</item>
    ///   <item><see cref="EditorShapeKind.CutOpening"/>: one <see cref="SetObjectsOp"/> carving every
    ///         intersecting target brush into valid surrounding convex brushes plus optional 3- or 4-sided
    ///         frame brushes (restored atomically on undo).</item>
    /// </list>
    /// Returns <see langword="null"/> when the spec produces no valid geometry or (for <see cref="EditorShapeKind.CutOpening"/>)
    /// when no target brush intersects the opening volume.
    /// </summary>
    public static IVmapOp? BuildPlaceShapeOp(
        VmapDocument doc,
        ShapeBuilderSpec spec,
        IReadOnlyCollection<int>? targetBrushIds = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(spec);

        if (spec.Kind == EditorShapeKind.CutOpening)
            return BuildCutOpeningOp(doc, spec, targetBrushIds);

        int nextId = doc.NextBrushId();
        List<VmapBrush> brushes = GenerateBrushes(spec, () => nextId++);
        if (brushes.Count == 0)
            return null;

        return new AddObjectsOp(brushes, Array.Empty<VmapPatch>(), Array.Empty<VmapEntity>());
    }

    private static IVmapOp? BuildCutOpeningOp(
        VmapDocument doc,
        ShapeBuilderSpec spec,
        IReadOnlyCollection<int>? targetBrushIds)
    {
        VmapBrush? cutter = BuildCutOpeningCutterBrush(spec, brushId: 0);
        if (cutter is null)
            return null;

        // Collect candidate target brushes: explicit selection if provided and non-empty,
        // otherwise every intersecting non-tool brush in the document.
        var candidates = new List<VmapBrush>();
        if (targetBrushIds is not null && targetBrushIds.Count > 0)
        {
            var seen = new HashSet<int>();
            foreach (int id in targetBrushIds)
            {
                if (!seen.Add(id))
                    continue;
                if (doc.FindBrush(id) is { } b && VmapCsg.Overlaps(b, cutter))
                    candidates.Add(b);
            }
        }
        else
        {
            foreach (VmapBrush b in doc.Brushes)
            {
                if (b.IsToolBrush)
                    continue;
                if (VmapCsg.Overlaps(b, cutter))
                    candidates.Add(b);
            }
        }

        if (candidates.Count == 0)
            return null;

        // Plan all subtractions before mutating anything; abort cleanly if any fails or overflows MaxPieces.
        var plan = new List<(VmapBrush Original, List<VmapBrush> Pieces)>(candidates.Count);
        int extraPieces = 0;
        bool widthAlongX = (spec.NormalizedDirection & 1) == 0;
        float wallMinV = float.MaxValue;
        float wallMaxV = float.MinValue;

        foreach (VmapBrush target in candidates)
        {
            var pieces = new List<VmapBrush>();
            VmapCsg.SubtractOutcome outcome = VmapCsg.Subtract(target, cutter, pieces);
            if (outcome == VmapCsg.SubtractOutcome.Disjoint)
                continue;
            if (outcome == VmapCsg.SubtractOutcome.Refused)
                return null;

            plan.Add((target, pieces));
            extraPieces += Math.Max(pieces.Count - 1, 0);

            if (VmapWinding.TryGetBounds(target, out Vector3 tMin, out Vector3 tMax))
            {
                float lo = widthAlongX ? tMin.Y : tMin.X;
                float hi = widthAlongX ? tMax.Y : tMax.X;
                wallMinV = MathF.Min(wallMinV, lo);
                wallMaxV = MathF.Max(wallMaxV, hi);
            }
        }

        if (plan.Count == 0 || extraPieces > VmapCsg.MaxPieces)
            return null;

        int nextId = doc.NextBrushId();
        var writtenBrushes = new List<VmapBrush>(plan.Count + extraPieces + 4);
        var removedBrushIds = new List<int>();
        var modifiedEntities = new Dictionary<int, VmapEntity>();

        VmapEntity CloneEntityForEdit(VmapEntity live)
        {
            if (!modifiedEntities.TryGetValue(live.Id, out VmapEntity? copy))
            {
                copy = live.Clone();
                modifiedEntities[live.Id] = copy;
            }
            return copy;
        }

        foreach ((VmapBrush original, List<VmapBrush> pieces) in plan)
        {
            VmapEntity? owner = doc.OwnerOfBrush(original.Id);

            if (pieces.Count == 0)
            {
                removedBrushIds.Add(original.Id);
                if (owner is not null)
                    CloneEntityForEdit(owner).BrushIds.Remove(original.Id);
                continue;
            }

            // First surviving piece keeps the original brush id in place.
            VmapBrush first = pieces[0];
            first.Id = original.Id;
            if (!VmapWinding.IsClosedConvex(first))
                return null;
            writtenBrushes.Add(first);

            for (int i = 1; i < pieces.Count; i++)
            {
                VmapBrush piece = pieces[i];
                piece.Id = nextId++;
                if (!VmapWinding.IsClosedConvex(piece))
                    return null;
                writtenBrushes.Add(piece);

                if (owner is not null)
                    CloneEntityForEdit(owner).BrushIds.Add(piece.Id);
            }
        }

        // Add optional 3- or 4-sided frame brushes flushed to the intersected wall's depth.
        if (spec.IncludeFrame && spec.FrameThickness >= MinExtent)
        {
            (float MinV, float MaxV)? clampSpan = wallMaxV > wallMinV + MinExtent
                ? (wallMinV, wallMaxV)
                : null;
            List<VmapBrush> frameBrushes = BuildCutOpeningFrameBrushes(spec, () => nextId++, clampSpan);
            writtenBrushes.AddRange(frameBrushes);
        }

        string desc = spec.SillHeight > 0.01f
            ? "Cut window opening"
            : "Cut doorway opening";

        return new SetObjectsOp(
            writtenBrushes,
            Array.Empty<VmapPatch>(),
            modifiedEntities.Values.ToList(),
            removedBrushIds,
            Array.Empty<int>(),
            Array.Empty<int>(),
            description: desc);
    }

    // =========================================================================
    //  Per-shape geometric builders
    // =========================================================================

    private static void GenerateRamp(
        List<VmapBrush> output,
        Vector3 min,
        Vector3 max,
        int dir,
        string material,
        Func<int> allocateBrushId)
    {
        Vector3 size = max - min;
        var brush = new VmapBrush { Id = allocateBrushId(), ContentFlags = Q3ContentsSolid };

        // Bottom face
        brush.Faces.Add(MakeFace(new Vector3(0f, 0f, -1f), -min.Z, material));

        switch (dir)
        {
            case 0: // rises toward +X (low at min.X, high at max.X)
                brush.Faces.Add(MakeFace(new Vector3(+1f, 0f, 0f), max.X, material));
                brush.Faces.Add(MakeFace(new Vector3(0f, -1f, 0f), -min.Y, material));
                brush.Faces.Add(MakeFace(new Vector3(0f, +1f, 0f), max.Y, material));
                brush.Faces.Add(MakeFaceFromPoint(
                    new Vector3(min.X, min.Y, min.Z),
                    new Vector3(-size.Z, 0f, size.X),
                    material));
                break;

            case 1: // rises toward +Y (low at min.Y, high at max.Y)
                brush.Faces.Add(MakeFace(new Vector3(0f, +1f, 0f), max.Y, material));
                brush.Faces.Add(MakeFace(new Vector3(-1f, 0f, 0f), -min.X, material));
                brush.Faces.Add(MakeFace(new Vector3(+1f, 0f, 0f), max.X, material));
                brush.Faces.Add(MakeFaceFromPoint(
                    new Vector3(min.X, min.Y, min.Z),
                    new Vector3(0f, -size.Z, size.Y),
                    material));
                break;

            case 2: // rises toward -X (low at max.X, high at min.X)
                brush.Faces.Add(MakeFace(new Vector3(-1f, 0f, 0f), -min.X, material));
                brush.Faces.Add(MakeFace(new Vector3(0f, -1f, 0f), -min.Y, material));
                brush.Faces.Add(MakeFace(new Vector3(0f, +1f, 0f), max.Y, material));
                brush.Faces.Add(MakeFaceFromPoint(
                    new Vector3(max.X, min.Y, min.Z),
                    new Vector3(+size.Z, 0f, size.X),
                    material));
                break;

            default: // 3: rises toward -Y (low at max.Y, high at min.Y)
                brush.Faces.Add(MakeFace(new Vector3(0f, -1f, 0f), -min.Y, material));
                brush.Faces.Add(MakeFace(new Vector3(-1f, 0f, 0f), -min.X, material));
                brush.Faces.Add(MakeFace(new Vector3(+1f, 0f, 0f), max.X, material));
                brush.Faces.Add(MakeFaceFromPoint(
                    new Vector3(min.X, max.Y, min.Z),
                    new Vector3(0f, +size.Z, size.Y),
                    material));
                break;
        }

        brush.IsToolBrush = brush.ClassifyToolBrush();
        AddIfValid(output, brush);
    }

    private static void GenerateCylinder(
        List<VmapBrush> output,
        Vector3 min,
        Vector3 max,
        int sides,
        string material,
        Func<int> allocateBrushId)
    {
        float cx = (min.X + max.X) * 0.5f;
        float cy = (min.Y + max.Y) * 0.5f;
        float rx = (max.X - min.X) * 0.5f;
        float ry = (max.Y - min.Y) * 0.5f;

        var brush = new VmapBrush { Id = allocateBrushId(), ContentFlags = Q3ContentsSolid };
        brush.Faces.Add(MakeFace(new Vector3(0f, 0f, -1f), -min.Z, material));
        brush.Faces.Add(MakeFace(new Vector3(0f, 0f, +1f), max.Z, material));

        for (int i = 0; i < sides; i++)
        {
            float a0 = MathF.Tau * i / sides;
            float a1 = MathF.Tau * (i + 1) / sides;
            var p0 = new Vector3(cx + rx * MathF.Cos(a0), cy + ry * MathF.Sin(a0), min.Z);
            var p1 = new Vector3(cx + rx * MathF.Cos(a1), cy + ry * MathF.Sin(a1), min.Z);
            Vector3 edge = p1 - p0;
            var outward = new Vector3(edge.Y, -edge.X, 0f);
            if (outward.LengthSquared() < 1e-8f)
                continue;
            brush.Faces.Add(MakeFaceFromPoint(p0, outward, material));
        }

        brush.IsToolBrush = brush.ClassifyToolBrush();
        AddIfValid(output, brush);
    }

    private static void GenerateCone(
        List<VmapBrush> output,
        Vector3 min,
        Vector3 max,
        int sides,
        float topRadius,
        string material,
        Func<int> allocateBrushId)
    {
        float cx = (min.X + max.X) * 0.5f;
        float cy = (min.Y + max.Y) * 0.5f;
        float rx = (max.X - min.X) * 0.5f;
        float ry = (max.Y - min.Y) * 0.5f;

        float maxR = MathF.Max(rx, ry);
        float topRatio = topRadius > 0.05f
            ? Math.Clamp(topRadius / MathF.Max(maxR, 1e-3f), 0f, 1f)
            : 0f;

        if (topRatio >= 0.999f)
        {
            GenerateCylinder(output, min, max, sides, material, allocateBrushId);
            return;
        }

        float topRx = rx * topRatio;
        float topRy = ry * topRatio;

        var brush = new VmapBrush { Id = allocateBrushId(), ContentFlags = Q3ContentsSolid };
        brush.Faces.Add(MakeFace(new Vector3(0f, 0f, -1f), -min.Z, material));
        if (topRatio > 1e-3f)
            brush.Faces.Add(MakeFace(new Vector3(0f, 0f, +1f), max.Z, material));

        for (int i = 0; i < sides; i++)
        {
            float a0 = MathF.Tau * i / sides;
            float a1 = MathF.Tau * (i + 1) / sides;
            var b0 = new Vector3(cx + rx * MathF.Cos(a0), cy + ry * MathF.Sin(a0), min.Z);
            var b1 = new Vector3(cx + rx * MathF.Cos(a1), cy + ry * MathF.Sin(a1), min.Z);
            var t0 = new Vector3(cx + topRx * MathF.Cos(a0), cy + topRy * MathF.Sin(a0), max.Z);

            Vector3 outward = Vector3.Cross(b1 - b0, t0 - b0);
            if (outward.LengthSquared() < 1e-8f)
                continue;
            brush.Faces.Add(MakeFaceFromPoint(b0, outward, material));
        }

        brush.IsToolBrush = brush.ClassifyToolBrush();
        AddIfValid(output, brush);
    }

    private static void GenerateSphere(
        List<VmapBrush> output,
        Vector3 min,
        Vector3 max,
        int sides,
        int rings,
        string material,
        Func<int> allocateBrushId)
    {
        // Lathe-band multi-brush sphere: each latitude band is a clean convex frustum (or pole pyramid)
        // sharing exact horizontal seam vertices with its neighbors. Guaranteed closed convex at all Sides/Rings.
        Vector3 center = (min + max) * 0.5f;
        Vector3 radius = (max - min) * 0.5f;

        for (int r = 0; r < rings; r++)
        {
            float phi0 = -MathF.PI * 0.5f + MathF.PI * r / rings;
            float phi1 = -MathF.PI * 0.5f + MathF.PI * (r + 1) / rings;

            float zBot = r == 0 ? min.Z : center.Z + radius.Z * MathF.Sin(phi0);
            float zTop = r == rings - 1 ? max.Z : center.Z + radius.Z * MathF.Sin(phi1);
            if (zTop - zBot < 0.25f)
                continue;

            float cBot = r == 0 ? 0f : MathF.Cos(phi0);
            float cTop = r == rings - 1 ? 0f : MathF.Cos(phi1);

            float rxBot = radius.X * cBot;
            float ryBot = radius.Y * cBot;
            float rxTop = radius.X * cTop;
            float ryTop = radius.Y * cTop;

            var brush = new VmapBrush { Id = allocateBrushId(), ContentFlags = Q3ContentsSolid };

            if (cBot > 1e-4f)
                brush.Faces.Add(MakeFace(new Vector3(0f, 0f, -1f), -zBot, material));
            if (cTop > 1e-4f)
                brush.Faces.Add(MakeFace(new Vector3(0f, 0f, +1f), zTop, material));

            for (int i = 0; i < sides; i++)
            {
                float a0 = MathF.Tau * i / sides;
                float a1 = MathF.Tau * (i + 1) / sides;
                float cos0 = MathF.Cos(a0), sin0 = MathF.Sin(a0);
                float cos1 = MathF.Cos(a1), sin1 = MathF.Sin(a1);

                Vector3 outward;
                Vector3 anchor;

                if (cBot <= 1e-4f)
                {
                    // South pole cap: bottom apex up to top ring
                    var apex = new Vector3(center.X, center.Y, zBot);
                    var t0 = new Vector3(center.X + rxTop * cos0, center.Y + ryTop * sin0, zTop);
                    var t1 = new Vector3(center.X + rxTop * cos1, center.Y + ryTop * sin1, zTop);
                    outward = Vector3.Cross(apex - t0, t1 - t0);
                    anchor = t0;
                }
                else
                {
                    // Middle frustum or north pole cap (cTop == 0 collapses t0 to north apex)
                    var b0 = new Vector3(center.X + rxBot * cos0, center.Y + ryBot * sin0, zBot);
                    var b1 = new Vector3(center.X + rxBot * cos1, center.Y + ryBot * sin1, zBot);
                    var t0 = new Vector3(center.X + rxTop * cos0, center.Y + ryTop * sin0, zTop);
                    outward = Vector3.Cross(b1 - b0, t0 - b0);
                    anchor = b0;
                }

                if (outward.LengthSquared() < 1e-8f)
                    continue;
                brush.Faces.Add(MakeFaceFromPoint(anchor, outward, material));
            }

            brush.IsToolBrush = brush.ClassifyToolBrush();
            AddIfValid(output, brush);
        }
    }

    private static void GenerateArch(
        List<VmapBrush> output,
        ShapeBuilderSpec spec,
        Vector3 min,
        Vector3 max,
        string material,
        Func<int> allocateBrushId)
    {
        Vector3 size = max - min;
        int dir = spec.NormalizedDirection;
        float yawDeg = MathF.Abs(spec.Rotation) > 1e-4f ? spec.Rotation : dir * 90f;
        float yawRad = yawDeg * (MathF.PI / 180f);

        var axisSpan = new Vector3(MathF.Cos(yawRad), MathF.Sin(yawRad), 0f);
        var axisDepth = new Vector3(-MathF.Sin(yawRad), MathF.Cos(yawRad), 0f);
        var axisUp = Vector3.UnitZ;

        bool swappedAxes = MathF.Abs(spec.Rotation) <= 1e-4f && (dir & 1) == 1;
        float boxSpan = swappedAxes ? size.Y : size.X;
        float boxDepth = swappedAxes ? size.X : size.Y;

        float depth = spec.Thickness >= MinExtent ? spec.Thickness : boxDepth;
        float halfDepth = MathF.Max(depth * 0.5f, MinExtent * 0.5f);

        (float openW, float openH) = ResolveOpeningDimensions(spec);
        float minFrame = MathF.Max(8f, MathF.Min(16f, spec.WallThickness));

        float outerW = MathF.Max(boxSpan, openW + minFrame * 2f);
        float outerH = MathF.Max(size.Z, openH + minFrame);
        float outerHalfW = outerW * 0.5f;
        float innerHalfW = Math.Clamp(openW * 0.5f, 2f, outerHalfW - 2f);
        float archRise = MathF.Min(innerHalfW, MathF.Max(2f, openH));
        float springLocalZ = MathF.Max(0f, openH - archRise);

        var origin = new Vector3((min.X + max.X) * 0.5f, (min.Y + max.Y) * 0.5f, min.Z);

        // Side piers below the arch springline
        if (springLocalZ >= MinExtent)
        {
            var leftPier = new Vector2[]
            {
                new(-outerHalfW, 0f),
                new(-innerHalfW, 0f),
                new(-innerHalfW, springLocalZ),
                new(-outerHalfW, springLocalZ),
            };
            AddIfValid(output, MakeExtrudedConvexPolygonBrush(
                allocateBrushId(), leftPier, origin, axisSpan, axisUp, axisDepth, halfDepth, material));

            var rightPier = new Vector2[]
            {
                new(innerHalfW, 0f),
                new(outerHalfW, 0f),
                new(outerHalfW, springLocalZ),
                new(innerHalfW, springLocalZ),
            };
            AddIfValid(output, MakeExtrudedConvexPolygonBrush(
                allocateBrushId(), rightPier, origin, axisSpan, axisUp, axisDepth, halfDepth, material));
        }

        // Arch spandrel segments sweeping from left springline (pi) over crown (pi/2) to right springline (0)
        int segments = Math.Clamp(spec.Segments, 2, 24);
        float spandrelTopH = outerH - springLocalZ;
        var topLeftCorner = new Vector2(-outerHalfW, outerH);
        var topRightCorner = new Vector2(+outerHalfW, outerH);

        for (int i = 0; i < segments; i++)
        {
            float a0 = MathF.PI - MathF.PI * i / segments;
            float a1 = MathF.PI - MathF.PI * (i + 1) / segments;

            Vector2 in0 = new(innerHalfW * MathF.Cos(a0), springLocalZ + archRise * MathF.Sin(a0));
            Vector2 in1 = new(innerHalfW * MathF.Cos(a1), springLocalZ + archRise * MathF.Sin(a1));

            Vector2 out0 = IntersectArchOuterBox(a0, outerHalfW, springLocalZ, spandrelTopH, out int edge0);
            Vector2 out1 = IntersectArchOuterBox(a1, outerHalfW, springLocalZ, spandrelTopH, out int edge1);

            var poly = new List<Vector2>(6) { in0, out0 };

            // Insert outer rectangle corner(s) when a segment wraps around a 90° corner of the spandrel box.
            // edge: 0 = left (-outerHalfW), 1 = top (outerH), 2 = right (+outerHalfW)
            if (edge0 == 0 && edge1 >= 1)
                AddDistinct(poly, topLeftCorner);
            if (edge0 <= 1 && edge1 == 2)
                AddDistinct(poly, topRightCorner);

            AddDistinct(poly, out1);
            AddDistinct(poly, in1);

            if (poly.Count >= 3)
            {
                AddIfValid(output, MakeExtrudedConvexPolygonBrush(
                    allocateBrushId(), poly, origin, axisSpan, axisUp, axisDepth, halfDepth, material));
            }
        }
    }

    private static Vector2 IntersectArchOuterBox(float angle, float outerHalfW, float springZ, float topRise, out int edge)
    {
        float c = MathF.Cos(angle);
        float s = MathF.Sin(angle);

        float tx = MathF.Abs(c) > 1e-5f ? outerHalfW / MathF.Abs(c) : float.PositiveInfinity;
        float tz = s > 1e-5f ? topRise / s : float.PositiveInfinity;

        if (tx <= tz + 1e-4f)
        {
            edge = c < 0f ? 0 : 2;
            float u = c < 0f ? -outerHalfW : outerHalfW;
            float z = MathF.Min(springZ + tx * s, springZ + topRise);
            return new Vector2(u, z);
        }

        edge = 1;
        return new Vector2(Math.Clamp(tz * c, -outerHalfW, outerHalfW), springZ + topRise);
    }

    private static void GenerateStraightStairs(
        List<VmapBrush> output,
        Vector3 min,
        Vector3 max,
        int stepCount,
        int dir,
        bool solidUnderside,
        string material,
        Func<int> allocateBrushId)
    {
        Vector3 size = max - min;
        float stepH = size.Z / stepCount;
        bool alongX = (dir & 1) == 0;
        float run = alongX ? size.X : size.Y;
        float tread = run / stepCount;
        if (stepH < 0.25f || tread < 0.25f)
            return;

        for (int i = 0; i < stepCount; i++)
        {
            float zTop = i == stepCount - 1 ? max.Z : min.Z + (i + 1) * stepH;
            float zBot = solidUnderside ? min.Z : min.Z + i * stepH;
            if (zTop - zBot < 0.25f)
                continue;

            Vector3 sMin, sMax;
            switch (dir)
            {
                case 0: // climb toward +X
                    sMin = new Vector3(min.X + i * tread, min.Y, zBot);
                    sMax = new Vector3(i == stepCount - 1 ? max.X : min.X + (i + 1) * tread, max.Y, zTop);
                    break;
                case 1: // climb toward +Y
                    sMin = new Vector3(min.X, min.Y + i * tread, zBot);
                    sMax = new Vector3(max.X, i == stepCount - 1 ? max.Y : min.Y + (i + 1) * tread, zTop);
                    break;
                case 2: // climb toward -X
                    sMax = new Vector3(max.X - i * tread, max.Y, zTop);
                    sMin = new Vector3(i == stepCount - 1 ? min.X : max.X - (i + 1) * tread, min.Y, zBot);
                    break;
                default: // 3: climb toward -Y
                    sMax = new Vector3(max.X, max.Y - i * tread, zTop);
                    sMin = new Vector3(min.X, i == stepCount - 1 ? min.Y : max.Y - (i + 1) * tread, zBot);
                    break;
            }

            AddIfValid(output, MakeBoxBrush(allocateBrushId(), sMin, sMax, material));
        }
    }

    private static void GenerateSpiralStairs(
        List<VmapBrush> output,
        ShapeBuilderSpec spec,
        Vector3 min,
        Vector3 max,
        string material,
        Func<int> allocateBrushId)
    {
        Vector3 size = max - min;
        int steps = Math.Clamp(spec.StepCount, 2, 64);
        float outerR = MathF.Min(size.X, size.Y) * 0.5f;
        if (outerR < 4f)
            return;

        float innerR = Math.Clamp(spec.InnerRadius, 0f, MathF.Max(0f, outerR - 4f));
        float totalDeg = Math.Clamp(spec.TotalAngleDeg, 15f, 1080f);
        float totalRad = totalDeg * (MathF.PI / 180f);
        float sign = spec.Clockwise ? -1f : 1f;
        float startRad = spec.NormalizedDirection * (MathF.PI * 0.5f) + spec.Rotation * (MathF.PI / 180f);
        float stepH = size.Z / steps;
        if (stepH < 0.25f)
            return;

        float cx = (min.X + max.X) * 0.5f;
        float cy = (min.Y + max.Y) * 0.5f;

        // Keep each wedge convex even if stepCount is tiny and sweep is large (subdivide wedges > 60°).
        float stepSweep = totalRad / steps;
        int subDivs = Math.Max(1, (int)MathF.Ceiling(stepSweep / (MathF.PI / 3f)));

        for (int i = 0; i < steps; i++)
        {
            float zBot = min.Z + i * stepH;
            float zTop = i == steps - 1 ? max.Z : min.Z + (i + 1) * stepH;
            float midZ = (zBot + zTop) * 0.5f;
            float halfH = (zTop - zBot) * 0.5f;
            if (halfH < 0.15f)
                continue;

            float baseA = startRad + sign * stepSweep * i;
            var origin = new Vector3(cx, cy, midZ);

            for (int s = 0; s < subDivs; s++)
            {
                float a0 = baseA + sign * stepSweep * s / subDivs;
                float a1 = baseA + sign * stepSweep * (s + 1) / subDivs;

                Vector2 o0 = new(outerR * MathF.Cos(a0), outerR * MathF.Sin(a0));
                Vector2 o1 = new(outerR * MathF.Cos(a1), outerR * MathF.Sin(a1));

                Vector2[] poly;
                if (innerR >= 1f)
                {
                    Vector2 i0 = new(innerR * MathF.Cos(a0), innerR * MathF.Sin(a0));
                    Vector2 i1 = new(innerR * MathF.Cos(a1), innerR * MathF.Sin(a1));
                    poly = new[] { i0, o0, o1, i1 };
                }
                else
                {
                    poly = new[] { Vector2.Zero, o0, o1 };
                }

                AddIfValid(output, MakeExtrudedConvexPolygonBrush(
                    allocateBrushId(), poly, origin, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, halfH, material));
            }
        }

        if (spec.IncludeCenterPillar && innerR >= 4f)
        {
            var pillarMin = new Vector3(cx - innerR, cy - innerR, min.Z);
            var pillarMax = new Vector3(cx + innerR, cy + innerR, max.Z);
            GenerateCylinder(output, pillarMin, pillarMax, Math.Clamp(spec.Sides, 6, 24), material, allocateBrushId);
        }
    }

    private static void GenerateHollowRoom(
        List<VmapBrush> output,
        Vector3 min,
        Vector3 max,
        float wallThickness,
        bool boundsAreInterior,
        string material,
        Func<int> allocateBrushId)
    {
        if (!float.IsFinite(wallThickness) || wallThickness < MinExtent)
            return;

        Vector3 outMin, outMax, inMin, inMax;
        if (boundsAreInterior)
        {
            inMin = min;
            inMax = max;
            outMin = min - new Vector3(wallThickness);
            outMax = max + new Vector3(wallThickness);
        }
        else
        {
            outMin = min;
            outMax = max;
            inMin = min + new Vector3(wallThickness);
            inMax = max - new Vector3(wallThickness);
        }

        if (inMax.X - inMin.X < MinExtent || inMax.Y - inMin.Y < MinExtent || inMax.Z - inMin.Z < MinExtent)
            return;

        // 6 clean, watertight, non-overlapping slabs:
        // 1. Floor (full XY exterior)
        AddIfValid(output, MakeBoxBrush(
            allocateBrushId(),
            new Vector3(outMin.X, outMin.Y, outMin.Z),
            new Vector3(outMax.X, outMax.Y, inMin.Z),
            material));

        // 2. Ceiling (full XY exterior)
        AddIfValid(output, MakeBoxBrush(
            allocateBrushId(),
            new Vector3(outMin.X, outMin.Y, inMax.Z),
            new Vector3(outMax.X, outMax.Y, outMax.Z),
            material));

        // 3. West wall (-X, between floor & ceiling, full Y exterior)
        AddIfValid(output, MakeBoxBrush(
            allocateBrushId(),
            new Vector3(outMin.X, outMin.Y, inMin.Z),
            new Vector3(inMin.X, outMax.Y, inMax.Z),
            material));

        // 4. East wall (+X, between floor & ceiling, full Y exterior)
        AddIfValid(output, MakeBoxBrush(
            allocateBrushId(),
            new Vector3(inMax.X, outMin.Y, inMin.Z),
            new Vector3(outMax.X, outMax.Y, inMax.Z),
            material));

        // 5. South wall (-Y, strictly between West & East walls and floor & ceiling)
        AddIfValid(output, MakeBoxBrush(
            allocateBrushId(),
            new Vector3(inMin.X, outMin.Y, inMin.Z),
            new Vector3(inMax.X, inMin.Y, inMax.Z),
            material));

        // 6. North wall (+Y, strictly between West & East walls and floor & ceiling)
        AddIfValid(output, MakeBoxBrush(
            allocateBrushId(),
            new Vector3(inMin.X, inMax.Y, inMin.Z),
            new Vector3(inMax.X, outMax.Y, inMax.Z),
            material));
    }

    // =========================================================================
    //  Shared math & opening helpers
    // =========================================================================

    private static (float Width, float Height) ResolveOpeningDimensions(ShapeBuilderSpec spec)
    {
        Vector3 size = spec.Size;
        int dir = spec.NormalizedDirection;
        float span = (dir & 1) == 0 ? size.X : size.Y;

        float openW = spec.OpeningWidth > 0.01f
            ? spec.OpeningWidth
            : (spec.Kind == EditorShapeKind.Arch ? span * 0.6f : span);

        float sill = spec.Kind == EditorShapeKind.CutOpening ? MathF.Max(0f, spec.SillHeight) : 0f;
        float openH = spec.OpeningHeight > 0.01f
            ? spec.OpeningHeight
            : (spec.Kind == EditorShapeKind.Arch ? size.Z * 0.7f : MathF.Max(MinExtent, size.Z - sill));

        return (openW, openH);
    }

    private static bool TryResolveCutOpeningBoxes(
        ShapeBuilderSpec spec,
        (float MinV, float MaxV)? clampThroughSpan,
        out Vector3 cutMin,
        out Vector3 cutMax,
        out Vector3 clearMin,
        out Vector3 clearMax,
        out bool widthAlongX,
        out bool hasSill)
    {
        cutMin = cutMax = clearMin = clearMax = Vector3.Zero;
        widthAlongX = (spec.NormalizedDirection & 1) == 0;
        hasSill = spec.SillHeight > 0.01f;

        Vector3 min = spec.NormalizedMin;
        Vector3 max = spec.NormalizedMax;
        Vector3 size = max - min;
        if (!IsFinite(min) || !IsFinite(max) || size.X < MinExtent || size.Y < MinExtent || size.Z < MinExtent)
            return false;

        (float openW, float openH) = ResolveOpeningDimensions(spec);
        if (openW < MinExtent || openH < MinExtent)
            return false;

        float ft = spec.IncludeFrame && spec.FrameThickness >= MinExtent ? spec.FrameThickness : 0f;
        float sill = MathF.Max(0f, spec.SillHeight);
        float clearZ0 = min.Z + sill;
        float clearZ1 = clearZ0 + openH;
        float cutZ0 = hasSill ? clearZ0 - ft : clearZ0;
        float cutZ1 = clearZ1 + ft;

        float centerU = widthAlongX ? (min.X + max.X) * 0.5f : (min.Y + max.Y) * 0.5f;
        float clearU0 = centerU - openW * 0.5f;
        float clearU1 = centerU + openW * 0.5f;
        float cutU0 = clearU0 - ft;
        float cutU1 = clearU1 + ft;

        float v0 = widthAlongX ? min.Y : min.X;
        float v1 = widthAlongX ? max.Y : max.X;
        if (clampThroughSpan is { } clamp)
        {
            float c0 = MathF.Max(v0, clamp.MinV);
            float c1 = MathF.Min(v1, clamp.MaxV);
            if (c1 - c0 >= MinExtent)
            {
                v0 = c0;
                v1 = c1;
            }
        }

        if (v1 - v0 < MinExtent)
            return false;

        if (widthAlongX)
        {
            clearMin = new Vector3(clearU0, v0, clearZ0);
            clearMax = new Vector3(clearU1, v1, clearZ1);
            cutMin = new Vector3(cutU0, v0, cutZ0);
            cutMax = new Vector3(cutU1, v1, cutZ1);
        }
        else
        {
            clearMin = new Vector3(v0, clearU0, clearZ0);
            clearMax = new Vector3(v1, clearU1, clearZ1);
            cutMin = new Vector3(v0, cutU0, cutZ0);
            cutMax = new Vector3(v1, cutU1, cutZ1);
        }

        return true;
    }

    private static VmapBrush MakeBoxBrush(int id, Vector3 min, Vector3 max, string material)
    {
        var brush = new VmapBrush { Id = id, ContentFlags = Q3ContentsSolid };
        brush.Faces.Add(MakeFace(new Vector3(-1f, 0f, 0f), -min.X, material));
        brush.Faces.Add(MakeFace(new Vector3(+1f, 0f, 0f), max.X, material));
        brush.Faces.Add(MakeFace(new Vector3(0f, -1f, 0f), -min.Y, material));
        brush.Faces.Add(MakeFace(new Vector3(0f, +1f, 0f), max.Y, material));
        brush.Faces.Add(MakeFace(new Vector3(0f, 0f, -1f), -min.Z, material));
        brush.Faces.Add(MakeFace(new Vector3(0f, 0f, +1f), max.Z, material));
        brush.IsToolBrush = brush.ClassifyToolBrush();
        return brush;
    }

    private static VmapBrush MakeExtrudedConvexPolygonBrush(
        int id,
        IReadOnlyList<Vector2> poly2D,
        Vector3 origin,
        Vector3 axisU,
        Vector3 axisV,
        Vector3 axisExtrude,
        float halfDepth,
        string material)
    {
        var brush = new VmapBrush { Id = id, ContentFlags = Q3ContentsSolid };
        if (poly2D.Count < 3 || halfDepth < 0.1f)
            return brush;

        // Ensure CCW order in (axisU, axisV) so right-hand edge normals point outward.
        double signedArea2 = 0.0;
        for (int i = 0; i < poly2D.Count; i++)
        {
            Vector2 a = poly2D[i];
            Vector2 b = poly2D[(i + 1) % poly2D.Count];
            signedArea2 += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        if (Math.Abs(signedArea2) < 1e-4)
            return brush;

        bool reverse = signedArea2 < 0.0;
        int n = poly2D.Count;

        Vector3 ext = Vector3.Normalize(axisExtrude);
        brush.Faces.Add(MakeFaceFromPoint(origin + ext * halfDepth, ext, material));
        brush.Faces.Add(MakeFaceFromPoint(origin - ext * halfDepth, -ext, material));

        for (int i = 0; i < n; i++)
        {
            Vector2 a = reverse ? poly2D[n - 1 - i] : poly2D[i];
            Vector2 b = reverse ? poly2D[n - 1 - ((i + 1) % n)] : poly2D[(i + 1) % n];
            Vector2 edge = b - a;
            if (edge.LengthSquared() < 1e-6f)
                continue;

            Vector3 outward = axisU * edge.Y - axisV * edge.X;
            if (outward.LengthSquared() < 1e-8f)
                continue;

            Vector3 point3D = origin + axisU * a.X + axisV * a.Y;
            brush.Faces.Add(MakeFaceFromPoint(point3D, outward, material));
        }

        brush.IsToolBrush = brush.ClassifyToolBrush();
        return brush;
    }

    private static VmapFace MakeFace(Vector3 outwardNormal, float dist, string material)
    {
        Vector3 n = Vector3.Normalize(outwardNormal);
        return new VmapFace
        {
            Plane = new VmapPlane(n, dist),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        };
    }

    private static VmapFace MakeFaceFromPoint(Vector3 pointOnPlane, Vector3 outwardNormal, string material)
    {
        Vector3 n = Vector3.Normalize(outwardNormal);
        return new VmapFace
        {
            Plane = new VmapPlane(n, Vector3.Dot(n, pointOnPlane)),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = Q3ContentsSolid,
        };
    }

    private static void AddIfValid(List<VmapBrush> list, VmapBrush brush)
    {
        if (VmapWinding.IsClosedConvex(brush))
            list.Add(brush);
    }

    private static void AddDistinct(List<Vector2> poly, Vector2 pt)
    {
        if (poly.Count > 0 && (poly[^1] - pt).LengthSquared() < 1e-4f)
            return;
        if (poly.Count > 0 && (poly[0] - pt).LengthSquared() < 1e-4f)
            return;
        poly.Add(pt);
    }

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static string Fmt(float v)
        => MathF.Abs(v - MathF.Round(v)) < 0.05f
            ? MathF.Round(v).ToString("0", CultureInfo.InvariantCulture)
            : v.ToString("0.#", CultureInfo.InvariantCulture);
}

/// <summary>
/// Stateful interactive session driving the Shape Builder ghost preview, card parameters, live fit report,
/// and atomic commit (backlog T11).
///
/// Godot-free so viewport drag transitions, live polygon/edge cache updates, and commit/undo flows are
/// fully testable without a running engine.
/// </summary>
public sealed class ShapeBuilderSession
{
    private readonly List<VmapBrush> _previewBrushes = new();
    private readonly List<Vector3[][]> _previewWindings = new();
    private readonly List<(Vector3 A, Vector3 B)> _previewEdges = new();
    private Vector3 _dragOriginCorner;

    /// <summary>Current workflow state (<see cref="ShapeBuilderState.Idle"/> when inactive).</summary>
    public ShapeBuilderState State { get; private set; } = ShapeBuilderState.Idle;

    /// <summary>True whenever a shape builder ghost is active in-world.</summary>
    public bool IsActive => State != ShapeBuilderState.Idle;

    /// <summary>Active shape specification being previewed and edited.</summary>
    public ShapeBuilderSpec Spec { get; private set; } = new();

    /// <summary>Live walkability / clearance report for <see cref="Spec"/>.</summary>
    public ShapeFitReport FitReport { get; private set; } = new(ShapeFitVerdict.Ok, string.Empty);

    /// <summary>Monotonic revision counter bumped on every state or parameter change (cheap HUD change-gating).</summary>
    public int Version { get; private set; }

    /// <summary>Generated preview brushes for the current <see cref="Spec"/>.</summary>
    public IReadOnlyList<VmapBrush> PreviewBrushes => _previewBrushes;

    /// <summary>Pre-computed face polygons (one <c>Vector3[][]</c> per brush in <see cref="PreviewBrushes"/>).</summary>
    public IReadOnlyList<Vector3[][]> PreviewWindings => _previewWindings;

    /// <summary>Pre-computed unique wireframe edges across all preview brushes.</summary>
    public IReadOnlyList<(Vector3 A, Vector3 B)> PreviewEdges => _previewEdges;

    /// <summary>For <see cref="EditorShapeKind.CutOpening"/>, pre-computed face windings of the cutout box.</summary>
    public Vector3[][]? PreviewCutterWindings { get; private set; }

    /// <summary>
    /// Open the Shape Builder directly in <see cref="ShapeBuilderState.AdjustingCard"/> with default dimensions
    /// anchored at <paramref name="anchorBottomCenter"/>.
    /// </summary>
    public void Open(
        EditorShapeKind kind,
        Vector3 anchorBottomCenter,
        string? material = null,
        float gridSnap = 16f)
    {
        Spec = VmapShapeBuilders.DefaultSpecFor(kind, anchorBottomCenter, material, gridSnap);
        State = ShapeBuilderState.AdjustingCard;
        RebuildPreview();
    }

    /// <summary>Open the Shape Builder directly in <see cref="ShapeBuilderState.AdjustingCard"/> with an explicit spec.</summary>
    public void Open(ShapeBuilderSpec spec)
    {
        Spec = spec ?? throw new ArgumentNullException(nameof(spec));
        State = ShapeBuilderState.AdjustingCard;
        RebuildPreview();
    }

    /// <summary>Begin dragging a shape footprint from <paramref name="startCorner"/>.</summary>
    public void BeginFootprintDrag(
        EditorShapeKind kind,
        Vector3 startCorner,
        float defaultHeight = 96f,
        string? material = null)
    {
        _dragOriginCorner = startCorner;
        float h = MathF.Max(VmapShapeBuilders.MinExtent, defaultHeight);
        ShapeBuilderSpec defaults = VmapShapeBuilders.DefaultSpecFor(kind, startCorner, material, gridSnap: 0f);
        Spec = defaults with
        {
            Min = startCorner,
            Max = startCorner + new Vector3(32f, 32f, h),
        };
        State = ShapeBuilderState.DraggingFootprint;
        RebuildPreview();
    }

    /// <summary>Update the dragged footprint to <paramref name="currentCorner"/>.</summary>
    public void UpdateFootprintDrag(Vector3 currentCorner, float? heightOverride = null)
    {
        if (State != ShapeBuilderState.DraggingFootprint)
            return;

        float height = heightOverride ?? MathF.Max(VmapShapeBuilders.MinExtent, Spec.Size.Z);
        Vector3 lo = Vector3.Min(_dragOriginCorner, currentCorner);
        Vector3 hi = Vector3.Max(_dragOriginCorner, currentCorner);
        lo.Z = _dragOriginCorner.Z;
        hi.Z = _dragOriginCorner.Z + MathF.Max(VmapShapeBuilders.MinExtent, height);

        if (hi.X - lo.X < VmapShapeBuilders.MinExtent) hi.X = lo.X + VmapShapeBuilders.MinExtent;
        if (hi.Y - lo.Y < VmapShapeBuilders.MinExtent) hi.Y = lo.Y + VmapShapeBuilders.MinExtent;

        Spec = Spec with { Min = lo, Max = hi };
        RebuildPreview();
    }

    /// <summary>Complete footprint dragging and enter <see cref="ShapeBuilderState.AdjustingCard"/>.</summary>
    public void FinishFootprintDrag()
    {
        if (State != ShapeBuilderState.DraggingFootprint)
            return;

        State = ShapeBuilderState.AdjustingCard;
        Version++;
    }

    /// <summary>Switch shape kind while preserving the current floor anchor center and material.</summary>
    public void SetKind(EditorShapeKind kind, float gridSnap = 16f)
    {
        Vector3 min = Spec.NormalizedMin;
        Vector3 max = Spec.NormalizedMax;
        var anchor = new Vector3((min.X + max.X) * 0.5f, (min.Y + max.Y) * 0.5f, min.Z);
        Spec = VmapShapeBuilders.DefaultSpecFor(kind, anchor, Spec.Material, gridSnap);
        if (State == ShapeBuilderState.Idle)
            State = ShapeBuilderState.AdjustingCard;
        RebuildPreview();
    }

    /// <summary>Replace the active specification and refresh preview geometry and fit evaluation.</summary>
    public void UpdateSpec(ShapeBuilderSpec updated)
    {
        Spec = updated ?? throw new ArgumentNullException(nameof(updated));
        if (State == ShapeBuilderState.Idle)
            State = ShapeBuilderState.AdjustingCard;
        RebuildPreview();
    }

    /// <summary>Resize the shape bounds around its XY center while keeping <c>Min.Z</c> anchored on the floor.</summary>
    public void SetSize(float width, float depth, float height)
    {
        float w = MathF.Max(VmapShapeBuilders.MinExtent, width);
        float d = MathF.Max(VmapShapeBuilders.MinExtent, depth);
        float h = MathF.Max(VmapShapeBuilders.MinExtent, height);

        Vector3 min = Spec.NormalizedMin;
        Vector3 max = Spec.NormalizedMax;
        float cx = (min.X + max.X) * 0.5f;
        float cy = (min.Y + max.Y) * 0.5f;
        float z0 = min.Z;

        var newMin = new Vector3(cx - w * 0.5f, cy - d * 0.5f, z0);
        var newMax = new Vector3(cx + w * 0.5f, cy + d * 0.5f, z0 + h);
        UpdateSpec(Spec with { Min = newMin, Max = newMax });
    }

    /// <summary>Translate the active shape bounds so its bottom center sits at <paramref name="bottomCenter"/>.</summary>
    public void MoveTo(Vector3 bottomCenter)
    {
        Vector3 size = Spec.Size;
        var newMin = new Vector3(bottomCenter.X - size.X * 0.5f, bottomCenter.Y - size.Y * 0.5f, bottomCenter.Z);
        UpdateSpec(Spec with { Min = newMin, Max = newMin + size });
    }

    /// <summary>Build the atomic commit op for the current <see cref="Spec"/> without mutating state.</summary>
    public IVmapOp? BuildCommitOp(VmapDocument doc, IReadOnlyCollection<int>? targetBrushIds = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!IsActive)
            return null;
        return VmapShapeBuilders.BuildPlaceShapeOp(doc, Spec, targetBrushIds);
    }

    /// <summary>
    /// Commit the active shape directly into <paramref name="editSession"/> as one atomic undoable op.
    /// Transitions back to <see cref="ShapeBuilderState.Idle"/> on success.
    /// </summary>
    public bool Commit(
        VmapEditSession editSession,
        IReadOnlyCollection<int>? targetBrushIds,
        out IReadOnlyList<int> createdBrushIds)
    {
        ArgumentNullException.ThrowIfNull(editSession);
        createdBrushIds = Array.Empty<int>();
        if (!IsActive)
            return false;

        IVmapOp? op = VmapShapeBuilders.BuildPlaceShapeOp(editSession.Document, Spec, targetBrushIds);
        if (op is null || !editSession.Apply(op))
            return false;

        if (op is AddObjectsOp addOp)
            createdBrushIds = addOp.CreatedBrushIds.ToArray();
        else if (op is SetObjectsOp setOp)
            createdBrushIds = setOp.Brushes.Select(b => b.Id).ToArray();

        Cancel();
        return true;
    }

    /// <summary>Discard the active preview and return to <see cref="ShapeBuilderState.Idle"/>.</summary>
    public void Cancel()
    {
        if (State == ShapeBuilderState.Idle && _previewBrushes.Count == 0)
            return;

        State = ShapeBuilderState.Idle;
        _previewBrushes.Clear();
        _previewWindings.Clear();
        _previewEdges.Clear();
        PreviewCutterWindings = null;
        Version++;
    }

    private void RebuildPreview()
    {
        _previewBrushes.Clear();
        _previewWindings.Clear();
        _previewEdges.Clear();
        PreviewCutterWindings = null;

        FitReport = VmapShapeBuilders.EvaluateFit(Spec);

        int previewId = 1;
        List<VmapBrush> generated = VmapShapeBuilders.GenerateBrushes(Spec, () => previewId++);
        _previewBrushes.AddRange(generated);

        foreach (VmapBrush b in _previewBrushes)
        {
            Vector3[][] windings = VmapWinding.BuildBrushWindings(b);
            _previewWindings.Add(windings);
            CollectEdges(windings, _previewEdges);
        }

        if (Spec.Kind == EditorShapeKind.CutOpening
            && VmapShapeBuilders.BuildCutOpeningCutterBrush(Spec, brushId: 0) is { } cutter)
        {
            PreviewCutterWindings = VmapWinding.BuildBrushWindings(cutter);
        }

        Version++;
    }

    private static void CollectEdges(Vector3[][] windings, List<(Vector3 A, Vector3 B)> edges)
    {
        for (int f = 0; f < windings.Length; f++)
        {
            Vector3[] w = windings[f];
            if (w.Length < 2)
                continue;
            for (int i = 0; i < w.Length; i++)
                edges.Add((w[i], w[(i + 1) % w.Length]));
        }
    }
}
