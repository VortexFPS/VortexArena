using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Game.Loaders;
using NVec3 = System.Numerics.Vector3;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client.Particles;

// =====================================================================================================
//  Faithful decal SPLATS — the C# mirror of Darkplaces' R_DecalSystem (gl_rmain.c:9134-9710), the "new
//  decal system" every particle decal routes through (CL_SpawnDecalParticleForSurface/ForPoint and
//  CL_ImmediateBloodStain all call R_DecalSystem_SplatEntities).
//
//  DP decals are NOT projected boxes: the decal quad is CLIPPED against the real surface triangles
//  around the impact, producing geometry that CONFORMS to the wall — it wraps across edges and short
//  ledges, and has no projection streaking. The clipped triangles draw with
//  GL_ZERO / GL_ONE_MINUS_SRC_COLOR (gl_rmain.c:9705):
//
//      wall' = wall · (1 − tex·color)
//
//  i.e. the splat color is the amount of light REMOVED — multiplicative darkening that can never
//  brighten the surface (a teal stain on a dark wall reads as a subtle teal-tinted burn, not a bright
//  cyan patch), with GL_PolygonOffset for the surface bias (:9702) and double-sided, depth-tested,
//  no-depth-write state. This node reproduces all of that:
//
//   * Geometry: brush faces from the static CollisionWorld overlapping the splat box are reconstructed
//     (the corner points lying on each side plane), clipped Sutherland–Hodgman against the splat's
//     6 box planes, fanned into triangles, and biased slightly off the surface (no polygon-offset in
//     Godot shaders — a small geometric push reads the same).
//   * Blend: an inline blend_mul shader outputs (1 − tex·color·fade) == DP's exact blendfunc.
//   * Color: callers pass the INVMOD removal color exactly as DP feeds SplatEntities — staintex stains
//     pre-complemented (1 − staincolor), blood/decal-block splats the raw particle color.
//   * Lifecycle: full strength for DecalTime, fading over FadeTime (cl_decals_time/_fadetime), capped.
//
//  When no CollisionWorld is wired (pure --connect client) the splat falls back to a single flat quad
//  perpendicular to the hit normal — still multiplicative, still streak-free, just not conforming.
// =====================================================================================================

/// <summary>Surface-conforming multiplicative decal splats (DP R_DecalSystem). One node per map session;
/// the faithful particle backend routes every pt_decal / stain / blood mark here.</summary>
public sealed partial class DecalSplats : Node3D
{
    /// <summary>Full-strength hold before fading (DP cl_decals_time 20, trimmed like the legacy Decals).</summary>
    [Export] public float DecalTime { get; set; } = 12f;

    /// <summary>Fade-out duration (DP cl_decals_fadetime).</summary>
    [Export] public float FadeTime { get; set; } = 2f;

    /// <summary>Hard cap on live splats; oldest culled past this (DP cl_decals_max, scaled down).</summary>
    [Export] public int MaxSplats { get; set; } = 256;

    /// <summary>DP cl_decals_newsystem_intensitymultiplier (default 2): boosts splat intensity so the
    /// multiplicative marks read at gameplay brightness.</summary>
    [Export] public float IntensityMultiplier { get; set; } = 2f;

    /// <summary>Read a float cvar, honouring an explicit 0; unset returns false.</summary>
    private static bool TryReadCvar(string name, out float value)
    {
        string s = VortexArena.Game.Menu.MenuState.Cvars.GetString(name);
        if (string.IsNullOrWhiteSpace(s))
        {
            value = 0f;
            return false;
        }
        value = VortexArena.Game.Menu.MenuState.Cvars.GetFloat(name);
        return true;
    }

    private int _cvarVersion = int.MinValue;
    private bool _cvHasDecalTime, _cvHasFadeTime;
    private float _cvDecalTime, _cvFadeTime, _cvDrawDistance;

    private void RefreshCvars()
    {
        int ver = VortexArena.Game.Menu.MenuState.Cvars.ChangeVersion;
        if (ver != 0 && ver == _cvarVersion)
            return;
        _cvarVersion = ver;
        _cvHasDecalTime = TryReadCvar("cl_decals_time", out _cvDecalTime);
        _cvHasFadeTime = TryReadCvar("cl_decals_fadetime", out _cvFadeTime);
        _cvDrawDistance = TryReadCvar("r_drawdecals_drawdistance", out float dd) ? dd : 0f;
    }

    /// <summary>Lock-free static world tracer wired by <see cref="EffectSystem.SetCollisionWorld"/> so
    /// <see cref="ExecuteSplatPoint"/> probes static world geometry without acquiring the listen-server
    /// simulation gate on every ray.</summary>
    public ITraceService? WorldTrace { get; set; }

    /// <summary>The static collision world supplying brush faces to conform to (wired at map load via
    /// <see cref="EffectSystem.SetCollisionWorld"/>). Secondary geometry source — the render-triangle soup
    /// from <see cref="SetGeometry"/> is preferred (DP splats the RENDER surfaces; collision brushes diverge
    /// on bevelled trim/patches/detail and the mark then stops at the wrong edge).</summary>
    public CollisionWorld? World { get; set; }

    // ---------------------------------------------------------------------------------------------
    //  Render-triangle soup — DP's actual splat target (R_DecalSystem_SplatEntities iterates the model's
    //  render surfaces). Built once per map from the BSP's worldspawn faces (incl. tessellated patches),
    //  indexed by a uniform grid for the per-splat AABB query.
    // ---------------------------------------------------------------------------------------------

    private const float GridCell = 256f;          // qu per grid cell
    private float[]? _tris;                       // 9 floats per triangle (Quake space)
    private int[] _cellTris = Array.Empty<int>(); // flat CSR triangle index table (zero per-cell List<int> GC scan)
    private Dictionary<long, (int Start, int Count)> _cellSpans = new();
    private int[] _triStamp = Array.Empty<int>(); // per-tri visited stamp (dedup across cells)
    private int _stamp;

    /// <summary>
    /// Thread-safe precomputed splat triangle soup + flat CSR spatial hash grid. Can be built on a worker thread
    /// right after BSP parse and handed to <see cref="ApplyPreparedGeometry"/> on the main thread in &lt;0.1 ms.
    /// </summary>
    public sealed class PreparedGeometry
    {
        internal readonly float[] Tris;
        internal readonly int[] CellTris;
        internal readonly Dictionary<long, (int Start, int Count)> CellSpans;
        internal readonly int TriCount;

        internal PreparedGeometry(float[] tris, int[] cellTris, Dictionary<long, (int Start, int Count)> cellSpans, int triCount)
        {
            Tris = tris;
            CellTris = cellTris;
            CellSpans = cellSpans;
            TriCount = triCount;
        }
    }

    /// <summary>
    /// Build the splat triangle soup + spatial grid from <paramref name="bsp"/> (pure C#, thread-safe,
    /// parallelizes patch tessellation and avoids per-triangle delegate allocations).
    /// </summary>
    public static PreparedGeometry BuildPreparedGeometry(BspData bsp)
    {
        var tris = new List<float>(65536);
        if (bsp.Models.Length > 0)
        {
            BspModel world = bsp.Models[0];
            int faceEnd = Math.Min(world.FirstFace + world.FaceCount, bsp.Faces.Length);
            var patchFaces = new List<int>();
            for (int fi = world.FirstFace; fi < faceEnd; fi++)
            {
                BspFace face = bsp.Faces[fi];
                if (SkipMarks(bsp, face.TextureIndex))
                    continue;

                if (face.Type is BspFaceType.Flat or BspFaceType.Mesh)
                {
                    int end = Math.Min(face.FirstIndex + face.IndexCount, bsp.Triangles.Length);
                    for (int e = face.FirstIndex; e + 2 < end; e += 3)
                        AddTri(tris, bsp, face, e);
                }
                else if (face.Type == BspFaceType.Patch)
                {
                    patchFaces.Add(fi);
                }
            }

            if (patchFaces.Count > 0)
            {
                var tessResults = new BezierPatch.Tessellation?[patchFaces.Count];
                if (patchFaces.Count >= 8)
                {
                    System.Threading.Tasks.Parallel.For(0, patchFaces.Count, i =>
                    {
                        BspFace pf = bsp.Faces[patchFaces[i]];
                        (int su, int sv) = BezierPatch.SubdivisionsForUV(pf, bsp.Vertices, 4.0f);
                        tessResults[i] = BezierPatch.Tessellate(pf, bsp.Vertices, su, sv);
                    });
                }
                else
                {
                    for (int i = 0; i < patchFaces.Count; i++)
                    {
                        BspFace pf = bsp.Faces[patchFaces[i]];
                        (int su, int sv) = BezierPatch.SubdivisionsForUV(pf, bsp.Vertices, 4.0f);
                        tessResults[i] = BezierPatch.Tessellate(pf, bsp.Vertices, su, sv);
                    }
                }
                for (int p = 0; p < tessResults.Length; p++)
                {
                    BezierPatch.Tessellation? tess = tessResults[p];
                    if (tess is null) continue;
                    var tVerts = tess.Vertices;
                    var tIdx = tess.Indices;
                    for (int i = 0; i + 2 < tIdx.Count; i += 3)
                    {
                        AddVec(tris, tVerts[tIdx[i]].Position);
                        AddVec(tris, tVerts[tIdx[i + 1]].Position);
                        AddVec(tris, tVerts[tIdx[i + 2]].Position);
                    }
                }
            }
        }

        float[] arr = tris.ToArray();
        int triCount = arr.Length / 9;
        var grid = new Dictionary<long, List<int>>(Math.Max(64, triCount / 32));
        const float invCell = 1f / GridCell;
        int totalEntries = 0;
        for (int t = 0; t < triCount; t++)
        {
            int o = t * 9;
            float ax = arr[o], ay = arr[o + 1], az = arr[o + 2];
            float bx = arr[o + 3], by = arr[o + 4], bz = arr[o + 5];
            float cx = arr[o + 6], cy = arr[o + 7], cz = arr[o + 8];
            float minX = MathF.Min(ax, MathF.Min(bx, cx));
            float maxX = MathF.Max(ax, MathF.Max(bx, cx));
            float minY = MathF.Min(ay, MathF.Min(by, cy));
            float maxY = MathF.Max(ay, MathF.Max(by, cy));
            float minZ = MathF.Min(az, MathF.Min(bz, cz));
            float maxZ = MathF.Max(az, MathF.Max(bz, cz));
            int x0 = (int)MathF.Floor(minX * invCell), x1 = (int)MathF.Floor(maxX * invCell);
            int y0 = (int)MathF.Floor(minY * invCell), y1 = (int)MathF.Floor(maxY * invCell);
            int z0 = (int)MathF.Floor(minZ * invCell), z1 = (int)MathF.Floor(maxZ * invCell);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        long key = CellKey(x, y, z);
                        if (!grid.TryGetValue(key, out List<int>? list))
                            grid[key] = list = new List<int>(8);
                        list.Add(t);
                        totalEntries++;
                    }
        }

        // Pack into one flat int[] + value-type span map so GC never scans thousands of long-lived List<int> objects.
        int[] cellTris = totalEntries > 0 ? new int[totalEntries] : Array.Empty<int>();
        var cellSpans = new Dictionary<long, (int Start, int Count)>(grid.Count);
        int cursor = 0;
        foreach (KeyValuePair<long, List<int>> kv in grid)
        {
            List<int> list = kv.Value;
            int count = list.Count;
            list.CopyTo(0, cellTris, cursor, count);
            cellSpans[kv.Key] = (cursor, count);
            cursor += count;
        }

        return new PreparedGeometry(arr, cellTris, cellSpans, triCount);
    }

    /// <summary>Attach a geometry soup prepared off-thread via <see cref="BuildPreparedGeometry"/>.</summary>
    public void ApplyPreparedGeometry(PreparedGeometry prepared)
    {
        _tris = prepared.Tris;
        _cellTris = prepared.CellTris;
        _cellSpans = prepared.CellSpans;
        _triStamp = new int[prepared.TriCount];
        _stamp = 0;
        GD.Print($"[DecalSplats] geometry: {prepared.TriCount} render triangles, {_cellSpans.Count} grid cells");
    }

    /// <summary>
    /// Build the splat geometry from the map's RENDER surfaces (worldspawn model 0: flat/mesh faces +
    /// tessellated bezier patches) — the same triangles DP's decal system clips against. Faces whose
    /// texture is NOMARKS / sky / nodraw never take marks. Call once at map load.
    /// </summary>
    public void SetGeometry(BspData bsp) => ApplyPreparedGeometry(BuildPreparedGeometry(bsp));

    private static void AddTri(List<float> tris, BspData bsp, BspFace face, int e)
    {
        for (int k = 0; k < 3; k++)
        {
            int idx = e + k;
            int local = idx >= 0 && idx < bsp.Triangles.Length ? bsp.Triangles[idx] : 0;
            int src = face.FirstVertex + local;
            if (src < 0 || src >= bsp.Vertices.Length) src = 0;
            AddVec(tris, bsp.Vertices[src].Position);
        }
    }

    private static void AddVec(List<float> tris, System.Numerics.Vector3 v)
    {
        tris.Add(v.X);
        tris.Add(v.Y);
        tris.Add(v.Z);
    }

    /// <summary>Faces that never take decals: NOMARKS, sky, nodraw (DP filters hit surfaceflags).</summary>
    private static bool SkipMarks(BspData bsp, int textureIndex)
    {
        if (textureIndex < 0 || textureIndex >= bsp.Textures.Length)
            return false;
        int sf = bsp.Textures[textureIndex].SurfaceFlags;
        return (sf & (Q3SurfaceFlags.NoMarks | Q3SurfaceFlags.Sky | Q3SurfaceFlags.NoDraw)) != 0;
    }

    private static void ForEachCell(float minX, float minY, float minZ, float maxX, float maxY, float maxZ,
        Action<long> visit)
    {
        int x0 = (int)MathF.Floor(minX / GridCell), x1 = (int)MathF.Floor(maxX / GridCell);
        int y0 = (int)MathF.Floor(minY / GridCell), y1 = (int)MathF.Floor(maxY / GridCell);
        int z0 = (int)MathF.Floor(minZ / GridCell), z1 = (int)MathF.Floor(maxZ / GridCell);
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                for (int z = z0; z <= z1; z++)
                    visit(CellKey(x, y, z));
    }

    private static long CellKey(int x, int y, int z)
        => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

    /// <summary>The particlefont atlas — splat textures are its raw cells (DP samples the same cells; the
    /// black background contributes zero removal under the multiplicative blend, so no alpha is needed).</summary>
    public ParticleFont? Font { get; set; }

    private static Shader? _shaderLinear;
    private static Shader? _shaderDisplay;

    // Scratch buffers reused per splat (single-threaded scene calls — zero per-splat heap allocations).
    private readonly List<Brush> _brushScratch = new(32);
    private readonly List<NVec3> _polyA = new(16);
    private readonly List<NVec3> _polyB = new(16);
    private readonly List<Vector3> _emitVerts = new(64);
    private readonly List<Vector2> _emitUvs = new(64);
    private readonly List<float> _emitFalloff = new(64);

    // ---------------------------------------------------------------------------------------------
    //  Public API
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Splat a mark onto the geometry around <paramref name="org"/> (Quake space), facing along
    /// <paramref name="dir"/> (the surface normal, or the impact velocity for blood smears — DP accepts
    /// either, cl_particles.c:3007). <paramref name="halfSize"/> is the mark half-extent (effectinfo
    /// size/stainsize); <paramref name="removal"/> is the INVMOD removal color (0..1, what the mark
    /// subtracts); <paramref name="alpha"/> 0..1 scales intensity; <paramref name="texnum"/> selects the
    /// particlefont cell.
    /// </summary>
    public void Splat(NVec3 org, NVec3 dir, float halfSize, Color removal, float alpha, int texnum)
    {
        // (F9 wiring) cl_decals_time / cl_decals_fadetime: adopt the player values before this splat is
        // stamped (they feed the shader uniforms + the reaper). Read here, not per frame - a decal lifetime
        // is fixed at birth in DP too. Unset keeps the tuned defaults.
        RefreshCvars();
        if (_cvHasDecalTime) DecalTime = _cvDecalTime;
        FadeTime = MathF.Max(0.05f, _cvHasFadeTime ? _cvFadeTime : FadeTime);
        // r_drawdecals_drawdistance (DP: decals beyond this range are not drawn; preset range 200-500).
        // Approximated at SPAWN rather than per frame: a splat born beyond the range is skipped, the cheap
        // 95% of the same idea (the camera rarely closes on a fresh decal fast enough for the difference to
        // read). 0/unset = no limit.
        float dd = _cvDrawDistance;
        if (dd > 0f && GetViewport()?.GetCamera3D() is { } ddCam
            && NVec3.DistanceSquared(org, Coords.ToQuake(ddCam.GlobalPosition)) > dd * dd)
            return;

        if (alpha <= 0.005f)
            return;
        // A near-zero removal color subtracts nothing — invisible in DP, skip the geometry work.
        if (removal.R + removal.G + removal.B < 0.02f)
            return;
        halfSize = Math.Clamp(halfSize <= 0f ? 8f : halfSize, 1f, 256f);

        NVec3 n = Normalize(dir, new NVec3(0f, 0f, 1f));
        // DP VectorVectors: an arbitrary orthonormal right/up pair around the splat axis.
        NVec3 right = Normalize(MathF.Abs(n.Z) > 0.95f
            ? NVec3.Cross(new NVec3(1f, 0f, 0f), n)
            : NVec3.Cross(new NVec3(0f, 0f, 1f), n), new NVec3(1f, 0f, 0f));
        NVec3 up = NVec3.Cross(n, right);

        _emitVerts.Clear();
        _emitUvs.Clear();
        _emitFalloff.Clear();

        // Per-vertex intensity (R_DecalSystem_SplatTriangle, gl_rmain.c:9292-9297): the mark fades with
        // the vertex's distance from the impact plane ALONG the projection axis —
        // f = clamp(alpha · (1 − |axial|) · intensitymultiplier). This both softens the splat-box clip
        // boundary (no hard cutoff lines) and keeps far geometry inside the box from taking full marks.
        var ctx = new SplatContext(org, n, right, up, halfSize, removal, alpha * IntensityMultiplier);

        // Preferred geometry: the map's RENDER triangles (what DP clips against). The brush-face and flat-
        // quad fallbacks only engage when a geometry SOURCE is missing entirely — never on a per-splat clip
        // miss: when the soup exists but nothing clipped, the impact simply isn't on world geometry (an
        // entity hit, or off-surface), and DP emits NOTHING there (R_DecalSystem_SplatEntity marks surfaces
        // only). The old per-miss flat quad was exactly the floating through-wall mark of playtest #37 —
        // an unclipped plane hanging in space, poking through the corner it failed to conform to.
        if (_tris is not null && _tris.Length > 0)
            ClipSoupTriangles(in ctx, _emitVerts, _emitUvs, _emitFalloff);
        else if (World is not null)
            ClipBrushFaces(in ctx, _emitVerts, _emitUvs, _emitFalloff);
        else
            EmitQuad(in ctx, _emitVerts, _emitUvs, _emitFalloff); // no geometry at all (bare client) — soft legacy fallback

        if (_emitVerts.Count < 3)
            return; // nothing conformed → no mark (DP)

        AddSplatTriangles(_emitVerts, _emitUvs, _emitFalloff, removal, texnum);
    }

    /// <summary>Per-splat parameters threaded through the clip/emit helpers.</summary>
    private readonly struct SplatContext
    {
        public readonly NVec3 Org, N, Right, Up;
        public readonly float HalfSize;
        public readonly Color Removal;
        public readonly float Intensity;   // alpha · intensitymultiplier, pre-clamp (DP folds it into f)

        public SplatContext(NVec3 org, NVec3 n, NVec3 right, NVec3 up, float halfSize, Color removal, float intensity)
        {
            Org = org; N = n; Right = right; Up = up; HalfSize = halfSize; Removal = removal; Intensity = intensity;
        }
    }

    private readonly struct PendingPointSplat
    {
        public readonly NVec3 Org;
        public readonly float MaxDist, HalfSize, Alpha;
        public readonly Color Removal;
        public readonly int Texnum;

        public PendingPointSplat(NVec3 org, float maxDist, float halfSize, Color removal, float alpha, int texnum)
        {
            Org = org; MaxDist = maxDist; HalfSize = halfSize; Removal = removal; Alpha = alpha; Texnum = texnum;
        }
    }

    private const int MaxPointSplatsPerFrame = 4;
    private const int PendingPointSplatCap = 64;
    private readonly PendingPointSplat[] _pendingPointSplats = new PendingPointSplat[PendingPointSplatCap];
    private int _pendingPointHead;
    private int _pendingPointCount;
    private int _pointSplatsThisFrame;

    /// <summary>
    /// DP CL_SpawnDecalParticleForPoint (cl_particles.c:981): probe 32 random rays out to
    /// <paramref name="maxDist"/>, keep the nearest non-NOMARKS hit, and splat on that surface. Used by
    /// effectinfo <c>type decal</c> blocks (originjitter[0] is the reach). No surface → no mark.
    ///
    /// Excess calls within a single heavy combat burst (dozens of simultaneous blood/stain impacts inside
    /// particles.join) are deferred into a bounded ring drained at <see cref="MaxPointSplatsPerFrame"/> per
    /// frame (~3-6 ms latency at 300+ FPS — visually identical while eliminating 17-23 ms combat hitches).
    /// </summary>
    public void SplatPoint(NVec3 org, float maxDist, float halfSize, Color removal, float alpha, int texnum)
    {
        if (WorldTrace is null && Api.Services is null)
            return;
        if (_pointSplatsThisFrame >= MaxPointSplatsPerFrame)
        {
            int slot = (_pendingPointHead + _pendingPointCount) % PendingPointSplatCap;
            if (_pendingPointCount == PendingPointSplatCap)
                _pendingPointHead = (_pendingPointHead + 1) % PendingPointSplatCap;
            else
                _pendingPointCount++;
            _pendingPointSplats[slot] = new PendingPointSplat(org, maxDist, halfSize, removal, alpha, texnum);
            return;
        }
        _pointSplatsThisFrame++;
        ExecuteSplatPoint(org, maxDist, halfSize, removal, alpha, texnum);
    }

    private void ExecuteSplatPoint(NVec3 org, float maxDist, float halfSize, Color removal, float alpha, int texnum)
    {
        ITraceService? tracer = WorldTrace ?? Api.Services?.Trace;
        if (tracer is null)
            return;
        float dist = MathF.Max(maxDist, 4f);

        bool found = false;
        float bestDist = dist;
        NVec3 bestPos = org, bestNormal = new(0f, 0f, 1f);
        for (int i = 0; i < 32; i++)
        {
            NVec3 d = RandomUnitVector();
            // Shorten each subsequent ray to the current closest hit distance so the BIH/grid rejects
            // everything farther than bestDist immediately (exact same nearest-hit result, far fewer nodes).
            TraceResult tr = tracer.Trace(org, NVec3.Zero, NVec3.Zero, org + d * bestDist, MoveFilter.WorldOnly, null);
            if (tr.Fraction >= 1f)
                continue;
            if ((tr.DpHitContents & SuperContents.Sky) != 0 ||
                (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.NoMarks) != 0)
                continue;
            bestDist *= tr.Fraction;
            bestPos = tr.EndPos;
            bestNormal = tr.PlaneNormal;
            found = true;
            if (bestDist <= 0.5f)
                break;
        }
        if (found)
            Splat(bestPos, bestNormal, halfSize, removal, alpha, texnum);
    }

    /// <summary>Remove every live splat (map change). The pre-allocated ring MultiMesh survives for the next map.</summary>
    public void Clear()
    {
        _splatHead = 0;
        _splatCount = 0;
        _triCursor = 0;
        _visibleTris = 0;
        _maxLiveUntil = 0f;
        _pendingPointHead = 0;
        _pendingPointCount = 0;
        _pointSplatsThisFrame = 0;
        if (_mergedMultiMesh is not null)
            RenderingServer.MultimeshSetVisibleInstances(_mergedMultiMesh.GetRid(), 0);
        if (_mergedNode is not null && GodotObject.IsInstanceValid(_mergedNode))
            _mergedNode.Visible = false;
    }

    // ---------------------------------------------------------------------------------------------
    //  Geometry — brush-face reconstruction + box clip (DP R_DecalSystem_SplatTriangle equivalent).
    // ---------------------------------------------------------------------------------------------

    /// <summary>Clip the RENDER triangles overlapping the splat box (DP R_DecalSystem_SplatTriangle,
    /// gl_rmain.c:9240-9300: clip each surface triangle by the 6 box planes, emit what survives). No
    /// edge-on cull — DP keeps every surviving sliver; the axial falloff fades them naturally.</summary>
    private void ClipSoupTriangles(in SplatContext ctx, List<Vector3> verts, List<Vector2> uvs, List<float> falloffs)
    {
        float h = ctx.HalfSize;
        NVec3 org = ctx.Org;
        _stamp++;
        int stamp = _stamp;
        float[] tris = _tris!;

        // (2026-10-08) The six planes of the splat box, as ClipPolyAgainstBox forms them. A triangle whose three
        // corners are all outside one of them is clipped to nothing by that plane whatever the planes before it
        // left (what they leave is a part of the triangle), so it is refused here on eighteen dot products
        // instead of being copied into a list and cut plane by plane. A 256-unit cell of a level holds some
        // thousands of triangles and a mark touches a handful: a burst of blood marks was 0.3 to 3 ms a mark.
        NVec3 pr = ctx.Right, pu = ctx.Up, pn = ctx.N;
        float dr = NVec3.Dot(pr, org), du = NVec3.Dot(pu, org), dn = NVec3.Dot(pn, org);
        float rHi = dr + h, rLo = -dr + h, uHi = du + h, uLo = -du + h, nHi = dn + h, nLo = -dn + h;

        // Exact tight world-axis AABB of the oriented splat box: rejects >95% of cell triangles in a few scalar
        // comparisons before touching dot products, while keeping rotated corners conservatively included.
        float extX = h * (MathF.Abs(pr.X) + MathF.Abs(pu.X) + MathF.Abs(pn.X));
        float extY = h * (MathF.Abs(pr.Y) + MathF.Abs(pu.Y) + MathF.Abs(pn.Y));
        float extZ = h * (MathF.Abs(pr.Z) + MathF.Abs(pu.Z) + MathF.Abs(pn.Z));
        float boxMinX = org.X - extX, boxMaxX = org.X + extX;
        float boxMinY = org.Y - extY, boxMaxY = org.Y + extY;
        float boxMinZ = org.Z - extZ, boxMaxZ = org.Z + extZ;

        const float invCell = 1f / GridCell;
        int x0 = (int)MathF.Floor(boxMinX * invCell), x1 = (int)MathF.Floor(boxMaxX * invCell);
        int y0 = (int)MathF.Floor(boxMinY * invCell), y1 = (int)MathF.Floor(boxMaxY * invCell);
        int z0 = (int)MathF.Floor(boxMinZ * invCell), z1 = (int)MathF.Floor(boxMaxZ * invCell);
        int[] cellTris = _cellTris;
        for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
                for (int z = z0; z <= z1; z++)
                {
                    if (!_cellSpans.TryGetValue(CellKey(x, y, z), out (int Start, int Count) span))
                        continue;
                    int end = span.Start + span.Count;
                    for (int ci = span.Start; ci < end; ci++)
                    {
                        int t = cellTris[ci];
                        if (_triStamp[t] == stamp)
                            continue;       // already processed via another overlapped cell
                        _triStamp[t] = stamp;

                        int o = t * 9;
                        float ax = tris[o], bx = tris[o + 3], cx = tris[o + 6];
                        if ((ax < boxMinX && bx < boxMinX && cx < boxMinX) || (ax > boxMaxX && bx > boxMaxX && cx > boxMaxX))
                            continue;
                        float ay = tris[o + 1], by = tris[o + 4], cy = tris[o + 7];
                        if ((ay < boxMinY && by < boxMinY && cy < boxMinY) || (ay > boxMaxY && by > boxMaxY && cy > boxMaxY))
                            continue;
                        float az = tris[o + 2], bz = tris[o + 5], cz = tris[o + 8];
                        if ((az < boxMinZ && bz < boxMinZ && cz < boxMinZ) || (az > boxMaxZ && bz > boxMaxZ && cz > boxMaxZ))
                            continue;

                        NVec3 va = new(ax, ay, az);
                        NVec3 vb = new(bx, by, bz);
                        NVec3 vc = new(cx, cy, cz);
                        // "Outside" is the clipper's own test negated: dot(plane normal, p) - d > 0.
                        float ar = NVec3.Dot(pr, va), br = NVec3.Dot(pr, vb), cr = NVec3.Dot(pr, vc);
                        if ((ar - rHi > 0f && br - rHi > 0f && cr - rHi > 0f) || (-ar - rLo > 0f && -br - rLo > 0f && -cr - rLo > 0f))
                            continue;
                        float au = NVec3.Dot(pu, va), bu = NVec3.Dot(pu, vb), cu = NVec3.Dot(pu, vc);
                        if ((au - uHi > 0f && bu - uHi > 0f && cu - uHi > 0f) || (-au - uLo > 0f && -bu - uLo > 0f && -cu - uLo > 0f))
                            continue;
                        float an = NVec3.Dot(pn, va), bn = NVec3.Dot(pn, vb), cn = NVec3.Dot(pn, vc);
                        if ((an - nHi > 0f && bn - nHi > 0f && cn - nHi > 0f) || (-an - nLo > 0f && -bn - nLo > 0f && -cn - nLo > 0f))
                            continue;
                        _polyA.Clear();
                        _polyA.Add(va);
                        _polyA.Add(vb);
                        _polyA.Add(vc);
                        if (!ClipPolyAgainstBox(org, ctx.N, ctx.Right, ctx.Up, h))
                            continue;
                        for (int i = 2; i < _polyA.Count; i++)
                        {
                            EmitVertex(_polyA[0], in ctx, verts, uvs, falloffs);
                            EmitVertex(_polyA[i - 1], in ctx, verts, uvs, falloffs);
                            EmitVertex(_polyA[i], in ctx, verts, uvs, falloffs);
                        }
                    }
                }
    }

    private void ClipBrushFaces(in SplatContext ctx, List<Vector3> verts, List<Vector2> uvs, List<float> falloffs)
    {
        float halfSize = ctx.HalfSize;
        NVec3 org = ctx.Org, n = ctx.N;
        var mins = new System.Numerics.Vector3(org.X - halfSize, org.Y - halfSize, org.Z - halfSize);
        var maxs = new System.Numerics.Vector3(org.X + halfSize, org.Y + halfSize, org.Z + halfSize);
        _brushScratch.Clear();
        World!.Query(mins, maxs, _brushScratch);

        foreach (Brush brush in _brushScratch)
        {
            if ((brush.Contents & SuperContents.Solid) == 0)
                continue;   // clip/trigger volumes leave no marks

            foreach (BrushPlane side in brush.Sides)
            {
                // Sky / NOMARKS faces never take marks (DP filters hitq3surfaceflags).
                if ((side.SurfaceFlags & (Q3SurfaceFlags.NoMarks | Q3SurfaceFlags.Sky)) != 0)
                    continue;
                // Skip faces nearly edge-on to the splat axis: they'd receive a sliver-stretched smear
                // (the streak artifact). |dot| accepts both normal- and velocity-direction conventions.
                if (MathF.Abs(NVec3.Dot(side.Normal, n)) < 0.06f)
                    continue;
                // Face plane must pass within the splat box at all.
                float planeDist = NVec3.Dot(side.Normal, org) - side.Dist;
                if (MathF.Abs(planeDist) > halfSize)
                    continue;

                // Reconstruct the face polygon: the brush corner points lying on this side's plane.
                _polyA.Clear();
                foreach (NVec3 p in brush.Points)
                    if (MathF.Abs(NVec3.Dot(side.Normal, p) - side.Dist) < 0.1f)
                        _polyA.Add(p);
                if (_polyA.Count < 3)
                    continue;
                WindAroundCentroid(_polyA, side.Normal);

                // Clip against the splat's 6 box planes (DP clips each surface triangle the same way).
                if (!ClipPolyAgainstBox(org, n, ctx.Right, ctx.Up, halfSize))
                    continue;

                // Fan-triangulate ON the surface — NO geometric displacement. DP separates decals from the
                // wall with GL_PolygonOffset only (gl_rmain.c:9702); a per-face push opens visible gaps at
                // shared edges (adjacent faces displaced apart). The shader applies the depth bias instead.
                for (int i = 2; i < _polyA.Count; i++)
                {
                    EmitVertex(_polyA[0], in ctx, verts, uvs, falloffs);
                    EmitVertex(_polyA[i - 1], in ctx, verts, uvs, falloffs);
                    EmitVertex(_polyA[i], in ctx, verts, uvs, falloffs);
                }
            }
        }
    }

    /// <summary>Clip the polygon in <see cref="_polyA"/> against the splat box (4 side planes + front/
    /// back along the axis). Result back in <see cref="_polyA"/>; false when fully clipped away.</summary>
    private bool ClipPolyAgainstBox(NVec3 org, NVec3 n, NVec3 right, NVec3 up, float halfSize)
    {
        // Each plane keeps the half-space dot(p, axis) <= dot(org, axis) + halfSize — its mirrored axis
        // covers the opposite side, so together the six bound the splat box.
        Span<(NVec3 N, float D)> planes = stackalloc (NVec3, float)[6]
        {
            (right, NVec3.Dot(right, org) + halfSize),
            (-right, -NVec3.Dot(right, org) + halfSize),
            (up, NVec3.Dot(up, org) + halfSize),
            (-up, -NVec3.Dot(up, org) + halfSize),
            (n, NVec3.Dot(n, org) + halfSize),
            (-n, -NVec3.Dot(n, org) + halfSize),
        };
        foreach ((NVec3 pn, float pd) in planes)
        {
            _polyB.Clear();
            int count = _polyA.Count;
            for (int i = 0; i < count; i++)
            {
                NVec3 a = _polyA[i];
                NVec3 b = _polyA[(i + 1) % count];
                float da = NVec3.Dot(pn, a) - pd;
                float db = NVec3.Dot(pn, b) - pd;
                bool ia = da <= 0f, ib = db <= 0f;
                if (ia)
                    _polyB.Add(a);
                if (ia != ib)
                {
                    float t = da / (da - db);
                    _polyB.Add(a + (b - a) * t);
                }
            }
            _polyA.Clear();
            _polyA.AddRange(_polyB);
            if (_polyA.Count < 3)
                return false;
        }
        return true;
    }

    /// <summary>Sort the on-plane corner points into a convex winding around their centroid (zero heap allocs).</summary>
    private static void WindAroundCentroid(List<NVec3> poly, NVec3 normal)
    {
        int n = poly.Count;
        if (n <= 2)
            return;
        NVec3 c = default;
        for (int i = 0; i < n; i++) c += poly[i];
        c /= n;
        NVec3 axisA = Normalize(poly[0] - c, new NVec3(1f, 0f, 0f));
        NVec3 axisB = NVec3.Cross(normal, axisA);

        Span<float> angles = n <= 32 ? stackalloc float[n] : new float[n];
        for (int i = 0; i < n; i++)
        {
            NVec3 d = poly[i] - c;
            angles[i] = MathF.Atan2(NVec3.Dot(d, axisB), NVec3.Dot(d, axisA));
        }

        // Brush faces have 3–12 vertices; insertion sort avoids closure allocation and computes Atan2 once per vertex.
        for (int i = 1; i < n; i++)
        {
            float keyAngle = angles[i];
            NVec3 keyPoint = poly[i];
            int j = i - 1;
            while (j >= 0 && angles[j] > keyAngle)
            {
                angles[j + 1] = angles[j];
                poly[j + 1] = poly[j];
                j--;
            }
            angles[j + 1] = keyAngle;
            poly[j + 1] = keyPoint;
        }
    }

    private static void EmitVertex(NVec3 p, in SplatContext ctx, List<Vector3> verts, List<Vector2> uvs, List<float> falloffs)
    {
        verts.Add(Coords.ToGodot(p));
        // Project into the splat plane: [-halfSize, +halfSize] → [0,1] (DP texcoord projection :9290).
        NVec3 d = p - ctx.Org;
        float u = NVec3.Dot(d, ctx.Right) / (2f * ctx.HalfSize) + 0.5f;
        float v = NVec3.Dot(d, ctx.Up) / (2f * ctx.HalfSize) + 0.5f;
        uvs.Add(new Vector2(u, v));
        // DP per-vertex falloff (:9293): f = clamp(alpha · (1 − |axial|) · intensitymultiplier) — fades the
        // mark with distance from the impact plane, so the splat-box clip boundary never shows a hard line.
        float axial = MathF.Abs(NVec3.Dot(d, ctx.N)) / ctx.HalfSize;
        falloffs.Add(Math.Clamp(ctx.Intensity * (1f - axial), 0f, 1f));
    }

    private static void EmitQuad(in SplatContext ctx, List<Vector3> verts, List<Vector2> uvs, List<float> falloffs)
    {
        NVec3 r = ctx.Right * ctx.HalfSize, u = ctx.Up * ctx.HalfSize;
        NVec3 center = ctx.Org;
        Span<NVec3> c = stackalloc NVec3[4] { center - r - u, center - r + u, center + r + u, center + r - u };
        int[] fan = { 0, 1, 2, 0, 2, 3 };
        foreach (int i in fan)
            EmitVertex(c[i], in ctx, verts, uvs, falloffs);
    }

    // ---------------------------------------------------------------------------------------------
    //  Mesh + lifecycle — ZERO-REALLOC PRE-ALLOCATED MULTIMESH TRIANGLE RING (Wave 7):
    //  Previously rebuilt a single ArrayMesh via ClearSurfaces() + 4× ToArray() + AddSurfaceFromArrays()
    //  every 50 ms during combat, creating managed GC pressure AND Vulkan buffer destruction/recreation
    //  stalls on the render thread.
    //
    //  Now every clipped decal triangle is ONE instance of a static unit right-triangle MultiMesh
    //  (fixed capacity MaxTriangles, allocated ONCE at map load, 1 draw call total):
    //    * Transform3D Col0 = p1 - p0, Col1 = p2 - p0, Origin = p0  → exact world triangle
    //    * Transform3D Col2 = (f0, f1, f2)                          → exact per-vertex axial falloff
    //    * COLOR            = (uv0.x, uv0.y, uv1.x, uv1.y)          → full float32 UVs
    //    * INSTANCE_CUSTOM  = (uv2.x, uv2.y, spawn, ±packedRGB24)   → full float32 UV2 + spawn + RGB8/hasTex
    //
    //  Each impact writes ONLY its newly-clipped triangles directly via RenderingServer.MultimeshInstanceSet*
    //  into the ring buffer (O(newTris), zero heap allocations, zero mesh rebuilds, zero GPU reallocs).
    //  Expired triangles are collapsed outside clip space in vertex() (0 fragment cost), and once the
    //  newest splat expires VisibleInstanceCount drops to 0.
    // ---------------------------------------------------------------------------------------------

    private const int MaxTriangles = 8192;
    private const float ExpiredSpawn = -1e6f;

    private static readonly StringName NowParam = "now";
    private static readonly StringName HoldParam = "hold";
    private static readonly StringName FadeDurParam = "fade_dur";
    private static readonly StringName AtlasTexParam = "atlas_tex";

    private readonly struct SplatSpan
    {
        public readonly int Id;
        public readonly int FirstSlot;
        public readonly int Count;
        public SplatSpan(int id, int firstSlot, int count) { Id = id; FirstSlot = firstSlot; Count = count; }
    }

    private SplatSpan[] _splatRing = Array.Empty<SplatSpan>();
    private readonly int[] _slotOwner = new int[MaxTriangles];
    private int _splatHead;
    private int _splatCount;
    private int _nextSplatId = 1;
    private int _triCursor;
    private int _visibleTris;
    private float _maxLiveUntil;

    private MultiMeshInstance3D? _mergedNode;
    private MultiMesh? _mergedMultiMesh;
    private ShaderMaterial? _mergedMat;
    private static ArrayMesh? s_unitTriangle;
    private float _now;                // client splat clock (accumulated _Process delta; spawn stamps + uniform)
    private float _appliedHold = -1f;
    private float _appliedFade = -1f;
    private bool _atlasApplied;

    private static ArrayMesh SharedUnitTriangle()
    {
        if (s_unitTriangle is not null && GodotObject.IsInstanceValid(s_unitTriangle))
            return s_unitTriangle;
        var mesh = new ArrayMesh();
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new Vector3[] { new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f) };
        arrays[(int)Mesh.ArrayType.TexUV] = new Vector2[] { new(0f, 0f), new(1f, 0f), new(0f, 1f) };
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        s_unitTriangle = mesh;
        return mesh;
    }

    private void EnsureMergedNode()
    {
        if (_mergedNode is not null)
            return;
        _mergedMultiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = SharedUnitTriangle(),
            InstanceCount = MaxTriangles,
            VisibleInstanceCount = 0,
        };
        // Draw BEFORE the particle batches (priority 0/1): DP renders decals during the per-surface pass,
        // ahead of the sorted transparent particles — smoke and fire composite OVER the marks, never under.
        _mergedMat = new ShaderMaterial { Shader = SharedSplatShader(), RenderPriority = -1 };
        ApplyLifetimeUniforms();
        _mergedNode = new MultiMeshInstance3D
        {
            Name = "splats",
            Multimesh = _mergedMultiMesh,
            MaterialOverride = _mergedMat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            // Splats span the whole map inside one MultiMesh — never let Godot cull on a stale AABB.
            CustomAabb = new Aabb(new Vector3(-16384f, -16384f, -16384f), new Vector3(32768f, 32768f, 32768f)),
            Visible = false,
        };
        AddChild(_mergedNode);
    }

    private void ApplyLifetimeUniforms()
    {
        if (_mergedMat is null) return;
        float fade = MathF.Max(FadeTime, 0.001f);
        if (_appliedHold != DecalTime)
        {
            _mergedMat.SetShaderParameter(HoldParam, DecalTime);
            _appliedHold = DecalTime;
        }
        if (_appliedFade != fade)
        {
            _mergedMat.SetShaderParameter(FadeDurParam, fade);
            _appliedFade = fade;
        }
    }

    private void AddSplatTriangles(List<Vector3> verts, List<Vector2> uvs, List<float> falloffs, Color removal, int texnum)
    {
        int triCount = verts.Count / 3;
        if (triCount <= 0)
            return;
        if (triCount > MaxTriangles)
            triCount = MaxTriangles;

        EnsureMergedNode();
        ApplyLifetimeUniforms();

        // Textured: remap the emitted 0..1 cell-local UVs into the ATLAS rect so every splat samples the
        // one shared atlas texture. Untextured fallback: keep raw UVs (the shader's radial branch never
        // samples the atlas), flagged per-instance by the sign of INSTANCE_CUSTOM.w.
        Rect2 rect = default;
        bool hasTex = Font is not null && Font.CellUvRect(texnum, out rect);
        if (hasTex && !_atlasApplied && Font!.AtlasTexture is { } atlas)
        {
            _mergedMat!.SetShaderParameter(AtlasTexParam, atlas);
            _atlasApplied = true;
        }

        int cap = Math.Max(1, MaxSplats);
        if (_splatRing.Length != cap)
        {
            _splatRing = new SplatSpan[cap];
            _splatHead = 0;
            _splatCount = 0;
        }

        Rid mmRid = _mergedMultiMesh!.GetRid();

        // Hard cap (DP cl_decals_max): retire oldest splat's still-owned triangle slots in place.
        while (_splatCount >= cap)
        {
            SplatSpan old = _splatRing[_splatHead];
            _splatHead = (_splatHead + 1) % cap;
            _splatCount--;
            for (int k = 0; k < old.Count; k++)
            {
                int slot = (old.FirstSlot + k) % MaxTriangles;
                if (_slotOwner[slot] == old.Id)
                {
                    _slotOwner[slot] = 0;
                    RenderingServer.MultimeshInstanceSetCustomData(mmRid, slot, new Color(0f, 0f, ExpiredSpawn, 1f));
                }
            }
        }

        // Exact 24-bit RGB8 fits losslessly inside float32's 24-bit significand (max 16,777,215 < 2^24).
        // Caller already guarantees removal.R+G+B >= 0.02f, so packedRgb >= 1 and its sign cleanly encodes hasTex.
        int r255 = Math.Clamp((int)MathF.Round(removal.R * 255f), 0, 255);
        int g255 = Math.Clamp((int)MathF.Round(removal.G * 255f), 0, 255);
        int b255 = Math.Clamp((int)MathF.Round(removal.B * 255f), 0, 255);
        float packedRgb = MathF.Max(1f, r255 * 65536 + g255 * 256 + b255);
        float signedRgb = hasTex ? packedRgb : -packedRgb;

        int splatId = _nextSplatId++;
        if (_nextSplatId == int.MaxValue) _nextSplatId = 1;
        int firstSlot = _triCursor;

        for (int t = 0; t < triCount; t++)
        {
            int vi = t * 3;
            Vector3 p0 = verts[vi];
            Vector3 p1 = verts[vi + 1];
            Vector3 p2 = verts[vi + 2];

            Vector2 uv0 = hasTex ? rect.Position + uvs[vi] * rect.Size : uvs[vi];
            Vector2 uv1 = hasTex ? rect.Position + uvs[vi + 1] * rect.Size : uvs[vi + 1];
            Vector2 uv2 = hasTex ? rect.Position + uvs[vi + 2] * rect.Size : uvs[vi + 2];

            int slot = _triCursor;
            _triCursor = (_triCursor + 1) % MaxTriangles;
            _slotOwner[slot] = splatId;

            var xf = new Transform3D(
                new Basis(p1 - p0, p2 - p0, new Vector3(falloffs[vi], falloffs[vi + 1], falloffs[vi + 2])),
                p0);
            RenderingServer.MultimeshInstanceSetTransform(mmRid, slot, xf);
            RenderingServer.MultimeshInstanceSetColor(mmRid, slot, new Color(uv0.X, uv0.Y, uv1.X, uv1.Y));
            RenderingServer.MultimeshInstanceSetCustomData(mmRid, slot, new Color(uv2.X, uv2.Y, _now, signedRgb));
        }

        int tail = (_splatHead + _splatCount) % cap;
        _splatRing[tail] = new SplatSpan(splatId, firstSlot, triCount);
        _splatCount++;

        int newVisible = _visibleTris == MaxTriangles
            ? MaxTriangles
            : Math.Min(MaxTriangles, _visibleTris + triCount);
        if (newVisible != _visibleTris)
        {
            bool wasVis = _visibleTris > 0;
            _visibleTris = newVisible;
            RenderingServer.MultimeshSetVisibleInstances(mmRid, _visibleTris);
            if (!wasVis && _visibleTris > 0 && _mergedNode is not null)
                _mergedNode.Visible = true;
        }

        float liveUntil = _now + DecalTime + FadeTime;
        if (liveUntil > _maxLiveUntil)
            _maxLiveUntil = liveUntil;
    }

    /// <summary>Advance the splat clock + push the ONE per-frame uniform. All aging and expiration runs
    /// shader-side with zero mesh rebuilds or managed allocations.</summary>
    public override void _Process(double delta) => TickFrame(delta);

    public void TickFrame(double delta)
    {
        _now += ClientRenderTime.ScaleDelta((float)delta);
        _pointSplatsThisFrame = 0;
        if (_pendingPointCount > 0)
        {
            using var _drainScope = VortexArena.Game.Client.FrameProfiler.Scope("decals.splat");
            int drain = Math.Min(_pendingPointCount, MaxPointSplatsPerFrame);
            for (int i = 0; i < drain; i++)
            {
                PendingPointSplat p = _pendingPointSplats[_pendingPointHead];
                _pendingPointHead = (_pendingPointHead + 1) % PendingPointSplatCap;
                _pendingPointCount--;
                _pointSplatsThisFrame++;
                ExecuteSplatPoint(p.Org, p.MaxDist, p.HalfSize, p.Removal, p.Alpha, p.Texnum);
            }
        }
        if (_visibleTris == 0)
            return;
        if (_now > _maxLiveUntil)
        {
            Clear();
            return;
        }
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("decals.splat"); // [profiling] out of proc:other
        _mergedMat?.SetShaderParameter(NowParam, _now);
    }

    /// <summary>A standalone one-instance MultiMesh splat for the offscreen GPU warm pass sharing the SAME
    /// splat <see cref="Shader"/> and unit-triangle layout the live ring uses, so the blend_mul instanced
    /// splat pipeline compiles at map load instead of on the first impact mark. The warm pass parents,
    /// renders, and frees it.</summary>
    public Node3D BuildWarmupInstance()
    {
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            Mesh = SharedUnitTriangle(),
            InstanceCount = 1,
            VisibleInstanceCount = 1,
        };
        Rid rid = mm.GetRid();
        RenderingServer.MultimeshInstanceSetTransform(rid, 0,
            new Transform3D(new Basis(new Vector3(1f, 0f, 0f), new Vector3(0f, 1f, 0f), new Vector3(1f, 1f, 1f)), Vector3.Zero));
        RenderingServer.MultimeshInstanceSetColor(rid, 0, new Color(0f, 0f, 1f, 0f));
        RenderingServer.MultimeshInstanceSetCustomData(rid, 0, new Color(0f, 1f, 0f, 16777215f));
        var mat = new ShaderMaterial { Shader = SharedSplatShader(), RenderPriority = -1 };
        return new MultiMeshInstance3D
        {
            Name = "splat_warm",
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            CustomAabb = new Aabb(new Vector3(-10f, -10f, -10f), new Vector3(20f, 20f, 20f)),
        };
    }

    /// <summary>The instanced-triangle splat shader: DP's INVMOD blend with SHADER-SIDE aging and zero-cost
    /// vertex-shader expiration culling. See the class comment for the per-instance attribute packing. The
    /// small +z nudge is the polygon-offset stand-in (Godot 4 reversed-Z: nearer = larger depth).</summary>
    // (A legacy session on display values - DisplayFramebuffer - takes the stored texel as the darkening
    // factor, as DarkPlaces does; the program is this renderer's own, so the two never meet.)
    internal static void PrimeShaders()
    {
        Shader s = DisplayFramebuffer.Active
            ? (_shaderDisplay ??= SplatShader())
            : (_shaderLinear ??= SplatShader());
        using var mat = new ShaderMaterial { Shader = s };
        mat.SetShaderParameter("now", 0f);
    }

    private Shader SharedSplatShader()
        => DisplayFramebuffer.Active
            ? (_shaderDisplay ??= SplatShader())
            : (_shaderLinear ??= SplatShader());

    private static Shader SplatShader() => new()
    {
        Code =
            "shader_type spatial;\n" +
            "render_mode blend_mul, unshaded, cull_disabled, shadows_disabled, fog_disabled, depth_draw_opaque;\n" +
            ParticleFog.Shader +
            (DisplayFramebuffer.Active
                ? "uniform sampler2D atlas_tex : filter_linear;\n"
                : "uniform sampler2D atlas_tex : source_color, filter_linear;\n") +
            "uniform float now = 0.0;\n" +
            "uniform float hold = 12.0;\n" +
            "uniform float fade_dur = 2.0;\n" +
            "varying vec2 v_uv;\n" +
            "varying vec3 v_col;\n" +
            "varying flat vec2 v_uv2;\n" +
            "void vertex() {\n" +
            "    float spawn = INSTANCE_CUSTOM.z;\n" +
            "    float age = now - spawn;\n" +
            "    if (age >= hold + fade_dur || spawn < -100000.0) {\n" +
            "        POSITION = vec4(2.0, 2.0, 2.0, 1.0);\n" +
            "        v_uv = vec2(0.0);\n" +
            "        v_col = vec3(0.0);\n" +
            "        v_uv2 = vec2(0.0);\n" +
            "    } else {\n" +
            "        vec3 w = vec3(1.0 - UV.x - UV.y, UV.x, UV.y);\n" +
            "        POSITION = PROJECTION_MATRIX * MODELVIEW_MATRIX * vec4(VERTEX, 1.0);\n" +
            "        POSITION.z += 0.0004 * POSITION.w;   // polygon-offset stand-in (reversed-Z: toward viewer)\n" +
            "        v_uv = COLOR.xy * w.x + COLOR.zw * w.y + INSTANCE_CUSTOM.xy * w.z;\n" +
            "        float f = dot(MODEL_MATRIX[2].xyz, w);\n" +
            "        float raw = INSTANCE_CUSTOM.w;\n" +
            "        float has_tex = raw > 0.0 ? 1.0 : 0.0;\n" +
            "        float packed = abs(raw);\n" +
            "        float r = floor(packed / 65536.0);\n" +
            "        float rem = packed - r * 65536.0;\n" +
            "        float g = floor(rem / 256.0);\n" +
            "        float b = rem - g * 256.0;\n" +
            "        f *= 1.0 - particle_fog(length((MODELVIEW_MATRIX * vec4(VERTEX, 1.0)).xyz));\n" +
            "        v_col = (vec3(r, g, b) / 255.0) * f;\n" +
            "        v_uv2 = vec2(spawn, has_tex);\n" +
            "    }\n" +
            "}\n" +
            "void fragment() {\n" +
            "    float age = now - v_uv2.x;\n" +
            "    float fade = age <= hold ? 1.0 : max(0.0, 1.0 - (age - hold) / fade_dur);\n" +
            "    vec3 t = v_uv2.y > 0.5 ? texture(atlas_tex, v_uv).rgb\n" +
            "                           : vec3(1.0 - smoothstep(0.3, 0.5, distance(v_uv, vec2(0.5))));\n" +
            "    ALBEDO = vec3(1.0) - t * v_col * fade;\n" +
            "    ALPHA = 1.0;\n" +
            "}\n",
    };

    private static NVec3 RandomUnitVector()
    {
        for (int tries = 0; tries < 16; tries++)
        {
            float x = (float)VisualRandom.Decals.Range(-1.0, 1.0);
            float y = (float)VisualRandom.Decals.Range(-1.0, 1.0);
            float z = (float)VisualRandom.Decals.Range(-1.0, 1.0);
            float l2 = x * x + y * y + z * z;
            if (l2 > 0.0001f && l2 <= 1f)
                return new NVec3(x, y, z) / MathF.Sqrt(l2);
        }
        return new NVec3(0f, 0f, 1f);
    }

    private static NVec3 Normalize(NVec3 v, NVec3 fallback)
    {
        float len = v.Length();
        return len > 1e-6f ? v / len : fallback;
    }
}
