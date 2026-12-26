using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Decor;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

/// <summary>
/// Lightweight 3D cutaway and semantic debug overlay for Phase 4 D10 — Step 1 ("Understand the map")
/// of the Decorate workspace (overhaul plan §11.1, Mockup 8).
///
/// <para>Zero <c>_Process</c> overhead: geometry is packed into cached <see cref="ArrayMesh"/> surfaces and
/// rebuilt strictly when <see cref="InterpretedMap"/>'s fingerprint, cutaway ceiling height, palette mode,
/// or highlighted target key changes.</para>
///
/// <para>Draws room floor tints, vertically cutaway-clipped surface washes, green clear-width doorway frames,
/// cyan mullioned window openings, gold pillar outlines, directional stairs/ramp rise arrows, protected
/// gameplay entity markers, and through-wall accents for open or selected
/// <see cref="MapInterpretationQuestion"/> locations.</para>
/// </summary>
public sealed partial class EditorDecorUnderstandOverlay : Node3D
{
    private const float CutawayDisabledThreshold = 1e7f;
    private const float SurfaceBias = 1.25f;
    private const float CutawayEpsilon = 0.25f;

    private readonly List<Vector3> _fillVerts = new(1024);
    private readonly List<Color> _fillColors = new(1024);
    private readonly List<Vector3> _lineVerts = new(2048);
    private readonly List<Color> _lineColors = new(2048);
    private readonly List<Vector3> _accentVerts = new(512);
    private readonly List<Color> _accentColors = new(512);

    private MeshInstance3D? _fillInstance;
    private MeshInstance3D? _lineInstance;
    private MeshInstance3D? _accentInstance;
    private ArrayMesh? _fillMesh;
    private ArrayMesh? _lineMesh;
    private ArrayMesh? _accentMesh;

    private InterpretedMap? _cachedMapRef;
    private string _cachedMapFingerprint = string.Empty;

    private bool _hasBuilt;
    private string _builtFingerprint = string.Empty;
    private float _builtCutawayZ = float.PositiveInfinity;
    private bool _builtColorblind;
    private string _builtHighlightedKey = string.Empty;

    /// <summary>Total number of mesh rebuilds performed (diagnostics / testability).</summary>
    public int RebuildCount { get; private set; }

    /// <summary>True when the current cached overlay meshes contain visible geometry.</summary>
    public bool HasGeometry { get; private set; }

    /// <summary>Fingerprint of the <see cref="InterpretedMap"/> currently baked into the overlay meshes.</summary>
    public string BuiltFingerprint => _builtFingerprint;

    public EditorDecorUnderstandOverlay()
    {
        Name = "EditorDecorUnderstandOverlay";
        Visible = false;
        EnsureMeshNodes();
    }

    public override void _Ready()
    {
        EnsureMeshNodes();
    }

    /// <summary>Hide the overlay and clear cached meshes.</summary>
    public void Clear()
    {
        Visible = false;
        _cachedMapRef = null;
        _cachedMapFingerprint = string.Empty;
        _hasBuilt = false;
        _builtFingerprint = string.Empty;
        _builtHighlightedKey = string.Empty;
        HasGeometry = false;
        _fillMesh?.ClearSurfaces();
        _lineMesh?.ClearSurfaces();
        _accentMesh?.ClearSurfaces();
    }

    /// <summary>
    /// Synchronise overlay visibility and rebuild cached 3D meshes only when <paramref name="map"/>'s
    /// fingerprint, <paramref name="cutawayZ"/>, <paramref name="colorblind"/>, or
    /// <paramref name="highlightedTargetKey"/> changes.
    ///
    /// Pass <see cref="float.PositiveInfinity"/> (or <c>&gt;= 1e7f</c>) for <paramref name="cutawayZ"/>
    /// to disable cutaway ceiling clipping.
    /// </summary>
    public void Sync(
        InterpretedMap? map,
        bool visible,
        float cutawayZ,
        bool colorblind,
        string? highlightedTargetKey)
    {
        EnsureMeshNodes();

        if (!visible || map is null)
        {
            if (Visible)
                Visible = false;
            return;
        }

        if (!Visible)
            Visible = true;

        float normalizedCutaway = float.IsFinite(cutawayZ) && cutawayZ < CutawayDisabledThreshold
            ? cutawayZ
            : float.PositiveInfinity;
        string normalizedHighlight = highlightedTargetKey?.Trim() ?? string.Empty;

        string fingerprint = ResolveFingerprint(map);

        bool cutawayChanged = float.IsFinite(_builtCutawayZ) != float.IsFinite(normalizedCutaway)
            || (float.IsFinite(normalizedCutaway) && MathF.Abs(_builtCutawayZ - normalizedCutaway) >= CutawayEpsilon);

        bool needsRebuild = !_hasBuilt
            || !string.Equals(fingerprint, _builtFingerprint, StringComparison.Ordinal)
            || cutawayChanged
            || _builtColorblind != colorblind
            || !string.Equals(normalizedHighlight, _builtHighlightedKey, StringComparison.Ordinal);

        if (!needsRebuild)
            return;

        RebuildMeshes(map, normalizedCutaway, colorblind, normalizedHighlight);

        _hasBuilt = true;
        _builtFingerprint = fingerprint;
        _builtCutawayZ = normalizedCutaway;
        _builtColorblind = colorblind;
        _builtHighlightedKey = normalizedHighlight;
        RebuildCount++;
    }

    // =============================================================================================
    //  Mesh Building (runs strictly on state/fingerprint change — zero _Process)
    // =============================================================================================

    private string ResolveFingerprint(InterpretedMap map)
    {
        if (ReferenceEquals(map, _cachedMapRef))
            return _cachedMapFingerprint;

        _cachedMapRef = map;
        _cachedMapFingerprint = map.ComputeFingerprint();
        return _cachedMapFingerprint;
    }

    private void EnsureMeshNodes()
    {
        if (_fillInstance is not null && GodotObject.IsInstanceValid(_fillInstance))
            return;

        Aabb generousBounds = new(new Vector3(-1e6f, -1e6f, -1e6f), new Vector3(2e6f, 2e6f, 2e6f));

        _fillMesh = new ArrayMesh();
        _fillInstance = new MeshInstance3D
        {
            Name = "UnderstandFills",
            Mesh = _fillMesh,
            MaterialOverride = CreateUnshadedMaterial(depthTest: true, isFill: true),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            CustomAabb = generousBounds,
        };
        AddChild(_fillInstance);

        _lineMesh = new ArrayMesh();
        _lineInstance = new MeshInstance3D
        {
            Name = "UnderstandLines",
            Mesh = _lineMesh,
            MaterialOverride = CreateUnshadedMaterial(depthTest: true, isFill: false),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            CustomAabb = generousBounds,
        };
        AddChild(_lineInstance);

        _accentMesh = new ArrayMesh();
        _accentInstance = new MeshInstance3D
        {
            Name = "UnderstandAccents",
            Mesh = _accentMesh,
            MaterialOverride = CreateUnshadedMaterial(depthTest: false, isFill: false),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            CustomAabb = generousBounds,
        };
        AddChild(_accentInstance);
    }

    private void RebuildMeshes(
        InterpretedMap map,
        float cutawayZ,
        bool colorblind,
        string highlightedKey)
    {
        _fillVerts.Clear();
        _fillColors.Clear();
        _lineVerts.Clear();
        _lineColors.Clear();
        _accentVerts.Clear();
        _accentColors.Clear();

        bool cutawayActive = float.IsFinite(cutawayZ);
        Color cutawayRimColor = colorblind
            ? new Color(0.95f, 0.90f, 0.30f, 0.95f)
            : new Color(0.98f, 0.72f, 0.24f, 0.92f);

        // 1. Rooms: tinted floor slabs and subtle perimeter frames.
        for (int i = 0; i < map.Rooms.Count; i++)
        {
            InterpretedRoom room = map.Rooms[i];
            if (room.Ignored)
                continue;
            if (cutawayActive && room.FloorZ > cutawayZ + 1f)
                continue;

            bool isHighlighted = MatchesKey(room.Key, highlightedKey);
            Color roomCol = ToGodotColor(DecorUnderstandModel.GetRoomTintColor(room.Id, colorblind));
            float z = room.FloorZ + 1.5f;

            NVec3 p0 = new(room.BoundsMin.X, room.BoundsMin.Y, z);
            NVec3 p1 = new(room.BoundsMax.X, room.BoundsMin.Y, z);
            NVec3 p2 = new(room.BoundsMax.X, room.BoundsMax.Y, z);
            NVec3 p3 = new(room.BoundsMin.X, room.BoundsMax.Y, z);

            AddFillQuad(p0, p1, p2, p3, WithAlpha(roomCol, isHighlighted ? 0.26f : 0.11f));
            AddLineLoop(p0, p1, p2, p3, WithAlpha(roomCol, isHighlighted ? 0.98f : 0.62f));

            if (isHighlighted)
            {
                float hiZ = cutawayActive ? MathF.Min(room.BoundsMax.Z, cutawayZ) : room.BoundsMax.Z;
                if (hiZ > room.BoundsMin.Z + 1f)
                    AddAccentBox(room.BoundsMin, new NVec3(room.BoundsMax.X, room.BoundsMax.Y, hiZ), WithAlpha(roomCol, 0.95f));
            }
        }

        // 2. Surface runs: semantic class washes clipped cleanly against the cutaway height.
        for (int i = 0; i < map.Surfaces.Count; i++)
        {
            InterpretedSurfaceRun s = map.Surfaces[i];
            if (s.Ignored)
                continue;
            if (cutawayActive)
            {
                if (s.Class == SurfaceClass.Ceiling && s.BoundsMin.Z >= cutawayZ - 4f)
                    continue;
                if (s.BoundsMin.Z > cutawayZ)
                    continue;
            }

            bool isHighlighted = MatchesKey(s.TargetKey, highlightedKey);
            Color clsCol = ToGodotColor(DecorUnderstandModel.GetSurfaceColor(s.Class, colorblind).Color);
            EmitSurfaceRun(s, clsCol, cutawayActive, cutawayZ, cutawayRimColor, isHighlighted);
        }

        // 3. Architectural features: doorways (green), windows (cyan), pillars (gold), stairs/ramps arrows, etc.
        for (int i = 0; i < map.Features.Count; i++)
        {
            InterpretedFeature f = map.Features[i];
            if (f.Ignored)
                continue;
            if (cutawayActive && f.BoundsMin.Z > cutawayZ)
                continue;

            bool isHighlighted = MatchesKey(f.TargetKey, highlightedKey);
            Color featCol = ToGodotColor(DecorUnderstandModel.GetFeatureColor(f.Kind, colorblind).Color);
            EmitFeature(f, featCol, cutawayActive, cutawayZ, cutawayRimColor, isHighlighted);
        }

        // 4. Protected gameplay entities (spawns, weapons, items, jump pads, flags).
        for (int i = 0; i < map.Entities.Count; i++)
        {
            InterpretedEntityAttachment e = map.Entities[i];
            if (cutawayActive && e.Origin.Z > cutawayZ + 16f)
                continue;
            Color entCol = ToGodotColor(DecorUnderstandModel.GetEntityColor(e.Kind, colorblind));
            AddDiamond(_lineVerts, _lineColors, e.Origin, 12f, WithAlpha(entCol, 0.90f));
        }

        // 5. Open MapInterpretationQuestion beacons (always visible through walls, strongly accented when selected).
        for (int i = 0; i < map.Questions.Count; i++)
        {
            MapInterpretationQuestion q = map.Questions[i];
            bool selected = MatchesKey(q.TargetKey, highlightedKey) || MatchesKey(q.Id, highlightedKey);
            Color qCol = ToGodotColor(DecorUnderstandModel.GetQuestionHighlightColor(selected, colorblind));
            EmitQuestionMarker(q, qCol, selected);
        }

        UploadSurface(_fillMesh!, Mesh.PrimitiveType.Triangles, _fillVerts, _fillColors);
        UploadSurface(_lineMesh!, Mesh.PrimitiveType.Lines, _lineVerts, _lineColors);
        UploadSurface(_accentMesh!, Mesh.PrimitiveType.Lines, _accentVerts, _accentColors);

        HasGeometry = _fillVerts.Count > 0 || _lineVerts.Count > 0 || _accentVerts.Count > 0;
    }

    private void EmitSurfaceRun(
        InterpretedSurfaceRun s,
        Color clsCol,
        bool cutawayActive,
        float cutawayZ,
        Color cutawayRimColor,
        bool isHighlighted)
    {
        float loZ = s.BoundsMin.Z;
        float hiZ = cutawayActive ? MathF.Min(s.BoundsMax.Z, cutawayZ) : s.BoundsMax.Z;
        bool wasSliced = cutawayActive && s.BoundsMax.Z > cutawayZ + 0.5f && s.BoundsMin.Z < cutawayZ - 0.5f;

        NVec3 bias = s.Normal * SurfaceBias;
        float fillAlpha = isHighlighted ? 0.34f : (s.Class == SurfaceClass.Wall ? 0.14f : 0.16f);
        float lineAlpha = isHighlighted ? 0.96f : 0.42f;

        if (MathF.Abs(s.Normal.Z) > 0.7f)
        {
            // Horizontal or sloped surface (Floor, Ceiling, Step, Slope).
            float baseZ = s.Normal.Z >= 0f ? hiZ : loZ;
            NVec3 p0 = new(s.BoundsMin.X, s.BoundsMin.Y, baseZ);
            NVec3 p1 = new(s.BoundsMax.X, s.BoundsMin.Y, baseZ);
            NVec3 p2 = new(s.BoundsMax.X, s.BoundsMax.Y, baseZ);
            NVec3 p3 = new(s.BoundsMin.X, s.BoundsMax.Y, baseZ);

            if (s.Class == SurfaceClass.Slope && s.BoundsMax.Z - s.BoundsMin.Z > 1f)
            {
                // Tilt quad along slope normal so ramps/sloped runs match the angled surface.
                float midZ = (loZ + hiZ) * 0.5f;
                NVec3 mid = new((s.BoundsMin.X + s.BoundsMax.X) * 0.5f, (s.BoundsMin.Y + s.BoundsMax.Y) * 0.5f, midZ);
                p0 = ProjectOntoSlopePlane(p0, mid, s.Normal, loZ, hiZ);
                p1 = ProjectOntoSlopePlane(p1, mid, s.Normal, loZ, hiZ);
                p2 = ProjectOntoSlopePlane(p2, mid, s.Normal, loZ, hiZ);
                p3 = ProjectOntoSlopePlane(p3, mid, s.Normal, loZ, hiZ);
            }

            p0 += bias; p1 += bias; p2 += bias; p3 += bias;
            AddFillQuad(p0, p1, p2, p3, WithAlpha(clsCol, fillAlpha));
            if (isHighlighted)
            {
                AddAccentLoop(p0, p1, p2, p3, WithAlpha(clsCol, 0.98f));
            }
            else if (s.Class is SurfaceClass.Slope or SurfaceClass.Step)
            {
                AddLineLoop(p0, p1, p2, p3, WithAlpha(clsCol, lineAlpha));
            }
            return;
        }

        // Vertical wall run: use exact FootStart..FootEnd span so angled walls align cleanly.
        if (hiZ - loZ < 0.5f)
            return;

        NVec3 a0 = new(s.FootStart.X, s.FootStart.Y, loZ);
        NVec3 a1 = new(s.FootEnd.X, s.FootEnd.Y, loZ);
        if ((a1 - a0).LengthSquared() < 1f)
        {
            // Fallback to bounds when foot polyline is degenerate.
            a0 = new NVec3(s.BoundsMin.X, s.BoundsMin.Y, loZ);
            a1 = new NVec3(s.BoundsMax.X, s.BoundsMax.Y, loZ);
        }

        NVec3 b0 = new(a0.X, a0.Y, hiZ);
        NVec3 b1 = new(a1.X, a1.Y, hiZ);

        a0 += bias; a1 += bias; b0 += bias; b1 += bias;
        AddFillQuad(a0, a1, b1, b0, WithAlpha(clsCol, fillAlpha));

        if (isHighlighted)
            AddAccentLoop(a0, a1, b1, b0, WithAlpha(clsCol, 0.98f));
        else
            AddLineLoop(a0, a1, b1, b0, WithAlpha(clsCol, lineAlpha));

        if (wasSliced)
        {
            // Draw crisp cutaway rim line along the slice plane.
            AddLine(_lineVerts, _lineColors, b0, b1, cutawayRimColor);
        }
    }

    private void EmitFeature(
        InterpretedFeature f,
        Color featCol,
        bool cutawayActive,
        float cutawayZ,
        Color cutawayRimColor,
        bool isHighlighted)
    {
        NVec3 min = f.BoundsMin;
        NVec3 max = f.BoundsMax;
        if (cutawayActive && max.Z > cutawayZ)
            max = new NVec3(max.X, max.Y, MathF.Max(min.Z + 1f, cutawayZ));

        bool wasSliced = cutawayActive && f.BoundsMax.Z > cutawayZ + 0.5f && f.BoundsMin.Z < cutawayZ - 0.5f;
        float lineAlpha = isHighlighted ? 1.0f : 0.92f;
        Color lineCol = WithAlpha(featCol, lineAlpha);
        Color fillCol = WithAlpha(featCol, isHighlighted ? 0.34f : 0.17f);

        switch (f.Kind)
        {
            case InterpretedFeatureKind.Doorway:
            {
                NVec3 cMin = HasVolume(f.ClearMin, f.ClearMax) ? f.ClearMin : min;
                NVec3 cMax = HasVolume(f.ClearMin, f.ClearMax) ? f.ClearMax : max;
                if (cutawayActive && cMax.Z > cutawayZ)
                    cMax = new NVec3(cMax.X, cMax.Y, MathF.Max(cMin.Z + 1f, cutawayZ));

                // Green clear-width frame box + threshold bar + corner brackets.
                AddWireBox(_lineVerts, _lineColors, cMin, cMax, lineCol);
                AddOpeningPane(cMin, cMax, f.FacingNormal, fillCol, drawMullions: false, lineCol);
                AddDoorwayThresholdCues(cMin, cMax, f.FacingNormal, lineCol);

                if (isHighlighted)
                    AddAccentBox(cMin, cMax, lineCol);
                break;
            }

            case InterpretedFeatureKind.Window:
            {
                NVec3 cMin = HasVolume(f.ClearMin, f.ClearMax) ? f.ClearMin : min;
                NVec3 cMax = HasVolume(f.ClearMin, f.ClearMax) ? f.ClearMax : max;
                if (cutawayActive && cMax.Z > cutawayZ)
                    cMax = new NVec3(cMax.X, cMax.Y, MathF.Max(cMin.Z + 1f, cutawayZ));

                // Cyan window frame + translucent glass pane + distinct mullion crossbars.
                AddWireBox(_lineVerts, _lineColors, cMin, cMax, lineCol);
                AddOpeningPane(cMin, cMax, f.FacingNormal, WithAlpha(featCol, isHighlighted ? 0.36f : 0.22f), drawMullions: true, lineCol);

                if (isHighlighted)
                    AddAccentBox(cMin, cMax, lineCol);
                break;
            }

            case InterpretedFeatureKind.Pillar:
            {
                // Gold pillar outline + subtle translucent column wash + collar diagonals.
                AddSolidBoxFills(min, max, fillCol);
                AddWireBox(_lineVerts, _lineColors, min, max, lineCol);
                // Top and bottom X-collar diagonals so pillars stand out cleanly from top-down cutaway views.
                AddLine(_lineVerts, _lineColors, new NVec3(min.X, min.Y, max.Z), new NVec3(max.X, max.Y, max.Z), lineCol);
                AddLine(_lineVerts, _lineColors, new NVec3(max.X, min.Y, max.Z), new NVec3(min.X, max.Y, max.Z), lineCol);

                if (wasSliced)
                {
                    AddLineLoop(
                        new NVec3(min.X, min.Y, max.Z),
                        new NVec3(max.X, min.Y, max.Z),
                        new NVec3(max.X, max.Y, max.Z),
                        new NVec3(min.X, max.Y, max.Z),
                        cutawayRimColor);
                }

                if (isHighlighted)
                    AddAccentBox(min, max, lineCol);
                break;
            }

            case InterpretedFeatureKind.Stairs:
            {
                AddWireBox(_lineVerts, _lineColors, min, max, lineCol);
                EmitSlopeOrStairsArrow(f, min, max, lineCol, drawStepTicks: true);
                if (isHighlighted)
                    AddAccentBox(min, max, lineCol);
                break;
            }

            case InterpretedFeatureKind.Ramp:
            {
                AddWireBox(_lineVerts, _lineColors, min, max, lineCol);
                EmitSlopeOrStairsArrow(f, min, max, lineCol, drawStepTicks: false);
                if (isHighlighted)
                    AddAccentBox(min, max, lineCol);
                break;
            }

            case InterpretedFeatureKind.CeilingVault:
            {
                if (cutawayActive && f.BoundsMin.Z >= cutawayZ - 4f)
                    break;
                AddWireBox(_lineVerts, _lineColors, min, max, WithAlpha(featCol, isHighlighted ? 0.95f : 0.45f));
                if (isHighlighted)
                    AddAccentBox(min, max, lineCol);
                break;
            }

            case InterpretedFeatureKind.Bay:
            {
                // Keep wall bays subtle so they don't clutter doorways/pillars unless highlighted.
                Color bayCol = WithAlpha(featCol, isHighlighted ? 0.95f : 0.35f);
                AddWireBox(_lineVerts, _lineColors, min, max, bayCol);
                if (isHighlighted)
                    AddAccentBox(min, max, lineCol);
                break;
            }

            default:
            {
                // Alcove, Cover, LightFixture.
                AddSolidBoxFills(min, max, WithAlpha(featCol, isHighlighted ? 0.30f : 0.12f));
                AddWireBox(_lineVerts, _lineColors, min, max, lineCol);
                if (isHighlighted)
                    AddAccentBox(min, max, lineCol);
                break;
            }
        }
    }

    private void EmitSlopeOrStairsArrow(
        InterpretedFeature f,
        NVec3 min,
        NVec3 max,
        Color col,
        bool drawStepTicks)
    {
        NVec3 dir = new(f.FacingNormal.X, f.FacingNormal.Y, 0f);
        if (dir.LengthSquared() < 1e-4f)
        {
            NVec3 sz = max - min;
            dir = sz.X >= sz.Y ? NVec3.UnitX : NVec3.UnitY;
        }
        else
        {
            dir = NVec3.Normalize(dir);
        }

        // MapInterpreter sets FacingNormal pointing away from the front/rise side; compute climb axis along box span.
        NVec3 right = NVec3.Cross(NVec3.UnitZ, dir);
        if (right.LengthSquared() < 1e-4f)
            right = NVec3.UnitY;
        else
            right = NVec3.Normalize(right);

        NVec3 center = (min + max) * 0.5f;
        NVec3 half = (max - min) * 0.5f;
        float halfAlong = MathF.Abs(dir.X) * half.X + MathF.Abs(dir.Y) * half.Y;
        float halfAcross = MathF.Abs(right.X) * half.X + MathF.Abs(right.Y) * half.Y;

        float zLow = min.Z + 3f;
        float zHigh = max.Z + 3f;
        NVec3 start = new NVec3(center.X, center.Y, zLow) - dir * (halfAlong * 0.80f);
        NVec3 end = new NVec3(center.X, center.Y, zHigh) + dir * (halfAlong * 0.80f);

        // Translucent sloped ribbon across the stairs/ramp flight.
        float ribbonHalfW = MathF.Max(8f, halfAcross * 0.85f);
        AddFillQuad(
            start - right * ribbonHalfW,
            start + right * ribbonHalfW,
            end + right * ribbonHalfW,
            end - right * ribbonHalfW,
            WithAlpha(col, 0.20f));

        // Bold ascending arrow shaft + chevron head.
        AddLine(_lineVerts, _lineColors, start, end, col);

        NVec3 arrowDir = end - start;
        float arrowLen = arrowDir.Length();
        if (arrowLen > 1f)
        {
            NVec3 unitArrow = arrowDir / arrowLen;
            float headLen = Math.Clamp(arrowLen * 0.28f, 10f, 36f);
            float headHalfW = Math.Clamp(halfAcross * 0.45f, 8f, 24f);
            NVec3 headBase = end - unitArrow * headLen;
            AddLine(_lineVerts, _lineColors, end, headBase + right * headHalfW, col);
            AddLine(_lineVerts, _lineColors, end, headBase - right * headHalfW, col);
        }

        // Step riser tick bars for staircases.
        if (drawStepTicks)
        {
            int ticks = Math.Clamp(f.StepCount > 1 ? f.StepCount : 4, 2, 16);
            float tickHalfW = MathF.Max(6f, halfAcross * 0.72f);
            for (int t = 1; t < ticks; t++)
            {
                float frac = t / (float)ticks;
                NVec3 mid = NVec3.Lerp(start, end, frac);
                AddLine(_lineVerts, _lineColors, mid - right * tickHalfW, mid + right * tickHalfW, WithAlpha(col, 0.75f));
            }
        }
    }

    private void AddOpeningPane(
        NVec3 cMin,
        NVec3 cMax,
        NVec3 facingNormal,
        Color fillCol,
        bool drawMullions,
        Color mullionCol)
    {
        NVec3 center = (cMin + cMax) * 0.5f;
        NVec3 sz = cMax - cMin;
        bool alongX = MathF.Abs(facingNormal.X) >= MathF.Abs(facingNormal.Y)
            ? sz.X <= sz.Y
            : sz.X < sz.Y;

        NVec3 p0, p1, p2, p3;
        if (alongX)
        {
            float x = center.X;
            p0 = new NVec3(x, cMin.Y, cMin.Z);
            p1 = new NVec3(x, cMax.Y, cMin.Z);
            p2 = new NVec3(x, cMax.Y, cMax.Z);
            p3 = new NVec3(x, cMin.Y, cMax.Z);
        }
        else
        {
            float y = center.Y;
            p0 = new NVec3(cMin.X, y, cMin.Z);
            p1 = new NVec3(cMax.X, y, cMin.Z);
            p2 = new NVec3(cMax.X, y, cMax.Z);
            p3 = new NVec3(cMin.X, y, cMax.Z);
        }

        AddFillQuad(p0, p1, p2, p3, fillCol);

        if (drawMullions)
        {
            NVec3 botMid = (p0 + p1) * 0.5f;
            NVec3 topMid = (p3 + p2) * 0.5f;
            NVec3 leftMid = (p0 + p3) * 0.5f;
            NVec3 rightMid = (p1 + p2) * 0.5f;
            AddLine(_lineVerts, _lineColors, botMid, topMid, WithAlpha(mullionCol, 0.85f));
            AddLine(_lineVerts, _lineColors, leftMid, rightMid, WithAlpha(mullionCol, 0.85f));
        }
    }

    private void AddDoorwayThresholdCues(NVec3 cMin, NVec3 cMax, NVec3 facingNormal, Color col)
    {
        // Corner diagonal ticks inside the doorway plane to distinguish clear openings from solid pillars.
        NVec3 sz = cMax - cMin;
        float tick = Math.Clamp(MathF.Min(MathF.Max(sz.X, sz.Y), sz.Z) * 0.22f, 6f, 20f);
        NVec3 center = (cMin + cMax) * 0.5f;

        if (sz.X <= sz.Y)
        {
            float x = center.X;
            AddLine(_lineVerts, _lineColors, new NVec3(x, cMin.Y, cMax.Z - tick), new NVec3(x, cMin.Y + tick, cMax.Z), col);
            AddLine(_lineVerts, _lineColors, new NVec3(x, cMax.Y, cMax.Z - tick), new NVec3(x, cMax.Y - tick, cMax.Z), col);
            AddLine(_lineVerts, _lineColors, new NVec3(x, cMin.Y, cMin.Z + 2f), new NVec3(x, cMax.Y, cMin.Z + 2f), col);
        }
        else
        {
            float y = center.Y;
            AddLine(_lineVerts, _lineColors, new NVec3(cMin.X, y, cMax.Z - tick), new NVec3(cMin.X + tick, y, cMax.Z), col);
            AddLine(_lineVerts, _lineColors, new NVec3(cMax.X, y, cMax.Z - tick), new NVec3(cMax.X - tick, y, cMax.Z), col);
            AddLine(_lineVerts, _lineColors, new NVec3(cMin.X, y, cMin.Z + 2f), new NVec3(cMax.X, y, cMin.Z + 2f), col);
        }
    }

    private void EmitQuestionMarker(MapInterpretationQuestion q, Color col, bool selected)
    {
        NVec3 pos = q.WorldPos;
        float radius = selected ? 26f : 16f;
        float stemH = selected ? 72f : 42f;

        // Concentric diamond reticle + vertical beacon visible through walls.
        AddDiamond(_accentVerts, _accentColors, pos, radius, WithAlpha(col, 0.98f));
        if (selected)
        {
            Color brightRing = col.Lightened(0.25f);
            AddDiamond(_accentVerts, _accentColors, pos, radius * 1.45f, WithAlpha(brightRing, 0.92f));
            AddLine(_accentVerts, _accentColors, pos - new NVec3(radius * 1.6f, 0f, 0f), pos + new NVec3(radius * 1.6f, 0f, 0f), brightRing);
            AddLine(_accentVerts, _accentColors, pos - new NVec3(0f, radius * 1.6f, 0f), pos + new NVec3(0f, radius * 1.6f, 0f), brightRing);
        }

        // Vertical exclamation/beacon pin above the question spot.
        NVec3 top = pos + new NVec3(0f, 0f, stemH);
        AddLine(_accentVerts, _accentColors, pos + new NVec3(0f, 0f, radius * 0.6f), top, WithAlpha(col, 0.95f));
        AddDiamond(_accentVerts, _accentColors, top + new NVec3(0f, 0f, 8f), selected ? 9f : 6f, WithAlpha(col, 1.0f));
    }

    // =============================================================================================
    //  Low-level Geometry Primitives (Quake Z-up -> Godot Y-up via Coords.ToGodot)
    // =============================================================================================

    private void AddFillQuad(NVec3 a, NVec3 b, NVec3 c, NVec3 d, Color col)
    {
        Vector3 ga = Coords.ToGodot(a);
        Vector3 gb = Coords.ToGodot(b);
        Vector3 gc = Coords.ToGodot(c);
        Vector3 gd = Coords.ToGodot(d);

        _fillVerts.Add(ga); _fillColors.Add(col);
        _fillVerts.Add(gb); _fillColors.Add(col);
        _fillVerts.Add(gc); _fillColors.Add(col);

        _fillVerts.Add(ga); _fillColors.Add(col);
        _fillVerts.Add(gc); _fillColors.Add(col);
        _fillVerts.Add(gd); _fillColors.Add(col);
    }

    private void AddSolidBoxFills(NVec3 min, NVec3 max, Color col)
    {
        NVec3 v000 = new(min.X, min.Y, min.Z);
        NVec3 v100 = new(max.X, min.Y, min.Z);
        NVec3 v110 = new(max.X, max.Y, min.Z);
        NVec3 v010 = new(min.X, max.Y, min.Z);
        NVec3 v001 = new(min.X, min.Y, max.Z);
        NVec3 v101 = new(max.X, min.Y, max.Z);
        NVec3 v111 = new(max.X, max.Y, max.Z);
        NVec3 v011 = new(min.X, max.Y, max.Z);

        AddFillQuad(v000, v100, v101, v001, col); // -Y
        AddFillQuad(v100, v110, v111, v101, col); // +X
        AddFillQuad(v110, v010, v011, v111, col); // +Y
        AddFillQuad(v010, v000, v001, v011, col); // -X
        AddFillQuad(v001, v101, v111, v011, col); // +Z
        AddFillQuad(v000, v010, v110, v100, col); // -Z
    }

    private static void AddLine(List<Vector3> verts, List<Color> colors, NVec3 a, NVec3 b, Color col)
    {
        verts.Add(Coords.ToGodot(a));
        colors.Add(col);
        verts.Add(Coords.ToGodot(b));
        colors.Add(col);
    }

    private void AddLineLoop(NVec3 a, NVec3 b, NVec3 c, NVec3 d, Color col)
    {
        AddLine(_lineVerts, _lineColors, a, b, col);
        AddLine(_lineVerts, _lineColors, b, c, col);
        AddLine(_lineVerts, _lineColors, c, d, col);
        AddLine(_lineVerts, _lineColors, d, a, col);
    }

    private void AddAccentLoop(NVec3 a, NVec3 b, NVec3 c, NVec3 d, Color col)
    {
        AddLine(_accentVerts, _accentColors, a, b, col);
        AddLine(_accentVerts, _accentColors, b, c, col);
        AddLine(_accentVerts, _accentColors, c, d, col);
        AddLine(_accentVerts, _accentColors, d, a, col);
    }

    private void AddAccentBox(NVec3 min, NVec3 max, Color col)
        => AddWireBox(_accentVerts, _accentColors, min, max, col);

    private static void AddWireBox(List<Vector3> verts, List<Color> colors, NVec3 min, NVec3 max, Color col)
    {
        NVec3 v000 = new(min.X, min.Y, min.Z);
        NVec3 v100 = new(max.X, min.Y, min.Z);
        NVec3 v110 = new(max.X, max.Y, min.Z);
        NVec3 v010 = new(min.X, max.Y, min.Z);
        NVec3 v001 = new(min.X, min.Y, max.Z);
        NVec3 v101 = new(max.X, min.Y, max.Z);
        NVec3 v111 = new(max.X, max.Y, max.Z);
        NVec3 v011 = new(min.X, max.Y, max.Z);

        // Bottom ring
        AddLine(verts, colors, v000, v100, col);
        AddLine(verts, colors, v100, v110, col);
        AddLine(verts, colors, v110, v010, col);
        AddLine(verts, colors, v010, v000, col);

        // Top ring
        AddLine(verts, colors, v001, v101, col);
        AddLine(verts, colors, v101, v111, col);
        AddLine(verts, colors, v111, v011, col);
        AddLine(verts, colors, v011, v001, col);

        // Vertical posts
        AddLine(verts, colors, v000, v001, col);
        AddLine(verts, colors, v100, v101, col);
        AddLine(verts, colors, v110, v111, col);
        AddLine(verts, colors, v010, v011, col);
    }

    private static void AddDiamond(List<Vector3> verts, List<Color> colors, NVec3 center, float r, Color col)
    {
        NVec3 px = center + new NVec3(r, 0f, 0f);
        NVec3 nx = center - new NVec3(r, 0f, 0f);
        NVec3 py = center + new NVec3(0f, r, 0f);
        NVec3 ny = center - new NVec3(0f, r, 0f);
        NVec3 pz = center + new NVec3(0f, 0f, r);
        NVec3 nz = center - new NVec3(0f, 0f, r);

        // Equatorial ring
        AddLine(verts, colors, px, py, col);
        AddLine(verts, colors, py, nx, col);
        AddLine(verts, colors, nx, ny, col);
        AddLine(verts, colors, ny, px, col);

        // Upper pyramid
        AddLine(verts, colors, px, pz, col);
        AddLine(verts, colors, nx, pz, col);
        AddLine(verts, colors, py, pz, col);
        AddLine(verts, colors, ny, pz, col);

        // Lower pyramid
        AddLine(verts, colors, px, nz, col);
        AddLine(verts, colors, nx, nz, col);
        AddLine(verts, colors, py, nz, col);
        AddLine(verts, colors, ny, nz, col);
    }

    private static void UploadSurface(
        ArrayMesh mesh,
        Mesh.PrimitiveType primitive,
        List<Vector3> verts,
        List<Color> colors)
    {
        mesh.ClearSurfaces();
        if (verts.Count == 0)
            return;

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts.ToArray();
        arrays[(int)Mesh.ArrayType.Color] = colors.ToArray();
        mesh.AddSurfaceKept(primitive, arrays);
    }

    private static StandardMaterial3D CreateUnshadedMaterial(bool depthTest, bool isFill) => new()
    {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        VertexColorUseAsAlbedo = true,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        NoDepthTest = !depthTest,
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        DisableFog = true,
        DepthDrawMode = isFill
            ? BaseMaterial3D.DepthDrawModeEnum.Disabled
            : BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly,
    };

    private static NVec3 ProjectOntoSlopePlane(NVec3 corner, NVec3 planePoint, NVec3 normal, float minZ, float maxZ)
    {
        if (MathF.Abs(normal.Z) < 1e-4f)
            return corner;
        float z = planePoint.Z - (normal.X * (corner.X - planePoint.X) + normal.Y * (corner.Y - planePoint.Y)) / normal.Z;
        return new NVec3(corner.X, corner.Y, Math.Clamp(z, minZ, maxZ));
    }

    private static bool HasVolume(NVec3 min, NVec3 max)
        => (max.X - min.X) > 0.5f || (max.Y - min.Y) > 0.5f || (max.Z - min.Z) > 0.5f;

    private static bool MatchesKey(string? candidate, string highlightedKey)
        => !string.IsNullOrEmpty(highlightedKey)
           && !string.IsNullOrEmpty(candidate)
           && string.Equals(candidate, highlightedKey, StringComparison.OrdinalIgnoreCase);

    private static Color ToGodotColor(UnderstandRgba c) => new(c.R, c.G, c.B, c.A);

    private static Color WithAlpha(Color c, float alpha) => new(c.R, c.G, c.B, Math.Clamp(alpha, 0f, 1f));
}
