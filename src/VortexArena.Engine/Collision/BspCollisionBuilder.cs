using System.Numerics;
using VortexArena.Formats.Bsp;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Collision;

/// <summary>How <see cref="BspCollisionBuilder"/> makes a map's curved surfaces ("patches") solid.</summary>
public enum PatchCollisionMode
{
    /// <summary>The port's own: each triangle of a fine tessellation becomes a thick convex slab (a 24-unit
    /// skirt under a walkable triangle, a 2-unit wall otherwise). The former native profile.</summary>
    Slabs,

    /// <summary>DarkPlaces' own (<see cref="DarkPlacesPatchCollision"/>): the coarse collision tessellation
    /// (tolerance 15, vertices floored to whole units) as zero-thickness triangles - a box sweeps against
    /// them, a line is stopped from the front only, a point is never inside one. What a Xonotic server
    /// collides with; legacy mode always uses it.</summary>
    DarkPlacesTriangles,
}

/// <summary>How a built <see cref="CollisionWorld"/> finds the brushes near a move.</summary>
public enum CollisionBroadphase
{
    /// <summary>The 128x128 grid over the map's XY extent.</summary>
    Grid,

    /// <summary>DarkPlaces' bounding interval hierarchy (<see cref="CollisionBih"/>): candidates along the
    /// path of the move, in DarkPlaces' order. See <see cref="CollisionWorld.UseBih"/>.</summary>
    Bih,
}

/// <summary>
/// The choices <see cref="BspCollisionBuilder.Build"/> offers. A default-constructed instance
/// reproduces the former native slab profile. The native map builder uses <see cref="Default"/>.
/// </summary>
public sealed class BspCollisionOptions
{
    public PatchCollisionMode PatchCollision { get; init; } = PatchCollisionMode.Slabs;
    public CollisionBroadphase Broadphase { get; init; } = CollisionBroadphase.Grid;

    /// <summary>
    /// Mark every brush of the map <see cref="Brush.HasAabbPlanes"/>, as DarkPlaces does
    /// (Mod_Q3BSP_LoadBrushes passes hasaabbplanes = true): a box is then swept against a brush's own planes
    /// only - the map compiler's bevel planes standing in for the box's faces and the edge cross products -
    /// which is both what a DarkPlaces server computes and several times cheaper. The slab profile
    /// sweeps on every separating axis, which is geometrically exact where the bevels are an approximation.
    /// </summary>
    public bool CompiledBrushesHaveAabbPlanes { get; init; }

    /// <summary>
    /// Derive each brush's corner points and edge directions as DarkPlaces does
    /// (<see cref="DarkPlacesBrushGeometry"/>: Collision_NewBrushFromPlanes) instead of by intersecting every
    /// three planes. The brush is the same solid either way; the floats that describe it are not, and the
    /// sweep measures a brush by its corners. Also drops the few brushes DarkPlaces fails to build (256
    /// planes or more, and so on), which a DarkPlaces server does not collide with.
    /// </summary>
    public bool DarkPlacesBrushPoints { get; init; }

    /// <summary>Use DarkPlaces' arithmetic for traces against the built world.</summary>
    public bool DarkPlacesArithmetic { get; init; }

    /// <summary>
    /// The native BSP builder uses the DarkPlaces profile. Set <see cref="TrialVariable"/> to <c>slabs</c> to
    /// use the former native collision or to <c>triangles</c> / <c>triangles+bih</c> to isolate those options.
    /// </summary>
    public static BspCollisionOptions Default => NativeProfile;

    /// <summary>The environment variable <see cref="Default"/> reads once, at first use.</summary>
    public const string TrialVariable = "VORTEX_PATCH_COLLISION";

    private static BspCollisionOptions FromEnvironment()
    {
        string? trial;
        try { trial = Environment.GetEnvironmentVariable(TrialVariable); }
        catch (System.Security.SecurityException) { trial = null; }
        return trial?.Trim().ToLowerInvariant() switch
        {
            "triangles" => new BspCollisionOptions { PatchCollision = PatchCollisionMode.DarkPlacesTriangles },
            "triangles+bih" => new BspCollisionOptions { PatchCollision = PatchCollisionMode.DarkPlacesTriangles, Broadphase = CollisionBroadphase.Bih },
            "slabs" => new BspCollisionOptions(),
            _ => DarkPlaces,
        };
    }

    /// <summary>A map as a DarkPlaces server collides with it: its patch triangles, found through its hierarchy.</summary>
    public static BspCollisionOptions DarkPlaces { get; } = new()
    {
        PatchCollision = PatchCollisionMode.DarkPlacesTriangles,
        Broadphase = CollisionBroadphase.Bih,
        CompiledBrushesHaveAabbPlanes = true,
        DarkPlacesBrushPoints = true,
        DarkPlacesArithmetic = true,
    };

    private static readonly BspCollisionOptions NativeProfile = FromEnvironment();
}

/// <summary>
/// Builds the engine collision representation from a parsed <see cref="BspData"/> — the C# successor to DP's
/// <c>Mod_Q3BSP_Load*</c> collision path. Splits the map's brushes into the <strong>static world</strong>
/// (worldspawn, <c>Models[0]</c>) and the per-entity <strong>inline brush models</strong> (<c>Models[1..N]</c>,
/// the <c>"*N"</c> geometry of moving SOLID_BSP entities — func_door/plat/button/rotating doors/…).
///
/// <para>Before this, every brush was dumped into the static world, so a door's brushes were baked into the
/// level at their closed position (a permanently-solid wall that never moved) and the door entity itself had
/// no collision body. Now only worldspawn goes to the static world; each <c>"*N"</c> model is registered on the
/// <see cref="ModelService"/> with its own brushes, so <c>SV_ClipMoveToEntity</c>'s SOLID_BSP path
/// (<see cref="EngineServices.TryGetEntityBrushModel"/>) clips against the real, moving brush geometry instead
/// of an AABB fallback.</para>
///
/// Godot-free (lives in the Engine layer) so the headless server and unit tests can build collision without a
/// Godot runtime. Everything is in Quake coordinates, fed straight to the <see cref="TraceService"/>.
/// </summary>
public static class BspCollisionBuilder
{
    /// <summary>An inline <c>"*N"</c> brush model: its name, world-space bounds, and model-local clip brushes.</summary>
    public readonly record struct Submodel(string Name, Vector3 Mins, Vector3 Maxs, Brush[] Brushes)
    {
        /// <summary>The model's drawn faces, for the <c>getsurface*</c> builtins. Null when another step attaches them,
        /// as <see cref="BspSurfaceBuilder"/> does for a compiled map.</summary>
        public List<ModelSurface>? Surfaces { get; init; }
    }

    /// <summary>The product of <see cref="Build"/>: the static collision world + the inline brush models.</summary>
    public sealed class Result
    {
        /// <summary>The static world collision (worldspawn geometry only), grid built and ready to trace.</summary>
        public required CollisionWorld World { get; init; }

        /// <summary>The <c>"*1".."*N"</c> inline brush models, to register on a <see cref="ModelService"/>.</summary>
        public required IReadOnlyList<Submodel> Submodels { get; init; }

        /// <summary>How the curved surfaces in <see cref="World"/> and <see cref="Submodels"/> were made solid.</summary>
        public PatchCollisionMode PatchCollision { get; init; } = PatchCollisionMode.Slabs;

        /// <summary>Collision triangles in <see cref="World"/> (DarkPlaces' BIH_COLLISIONTRIANGLE leaves of the
        /// world model); 0 with <see cref="PatchCollisionMode.Slabs"/>.</summary>
        public int PatchTriangles { get; init; }

        /// <summary>
        /// With <see cref="PatchCollisionMode.DarkPlacesTriangles"/>: the world model's box as DarkPlaces
        /// has it (<see cref="DarkPlacesPatchCollision.ModelBounds"/>: the map's model lump enlarged to hold
        /// everything the model draws) - sv.world.mins / maxs. Null otherwise. The <see cref="Submodels"/>
        /// carry theirs in <see cref="Submodel.Mins"/> / <see cref="Submodel.Maxs"/>.
        /// </summary>
        public (Vector3 Mins, Vector3 Maxs)? DarkPlacesWorldBounds { get; init; }
    }

    /// <summary>
    /// Build the static collision world (worldspawn brushes) and the inline brush-model set from
    /// <paramref name="bsp"/>. When the BSP has a <see cref="BspData.Models"/> lump, the worldspawn range is
    /// <c>Models[0]</c> and each subsequent model becomes a <c>"*N"</c> submodel; without it (degenerate/old
    /// data) every brush goes to the world (the prior behavior).
    ///
    /// <paramref name="droppedSubmodels"/> (optional) names inline-model indices <c>N</c> that the active
    /// gametype filters out (see <see cref="MapEntityFilter.DroppedSubmodels"/>): their brushes are skipped so a
    /// gametype-conditional brush entity (e.g. a Race-only <c>func_wall "*N"</c>) carries no collision in a
    /// gametype it doesn't belong to. Null/empty → keep every submodel (prior behavior).
    ///
    /// <paramref name="options"/> (optional) chooses the patch collision and the broadphase; null is
    /// <see cref="BspCollisionOptions.Default"/>.
    /// </summary>
    public static Result Build(BspData bsp, IReadOnlySet<int>? droppedSubmodels = null, BspCollisionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        options ??= BspCollisionOptions.Default;
        var world = new CollisionWorld { DarkPlacesArithmetic = options.DarkPlacesArithmetic };
        var submodels = new List<Submodel>();

        // DarkPlaces' patch triangles are made for the whole map at once (neighbouring patches settle
        // their tessellation together), then handed out per model; the slabs are made per model below.
        // Run patch collision + model bounds concurrently with brush building on multi-core machines.
        bool triangles = options.PatchCollision == PatchCollisionMode.DarkPlacesTriangles;
        List<Brush>[]? patchTriangles = null;
        (Vector3 Mins, Vector3 Maxs)[]? modelBounds = null;
        if (options.Broadphase == CollisionBroadphase.Bih) world.UseBih = true;

        if (bsp.Models.Length == 0)
        {
            if (triangles)
                patchTriangles = DarkPlacesPatchCollision.Build(bsp);
            // No models lump: treat the whole brush array as the static world (legacy fallback).
            AppendBuiltBrushes(bsp, 0, bsp.Brushes.Length, options, world.AddBrush);
            if (patchTriangles is not null) world.AddBrushes(patchTriangles[0]);
            else AppendPatchBrushes(bsp, 0, bsp.Faces.Length, world.AddBrush);
            world.BuildBroadphase();
            return new Result { World = world, Submodels = submodels, PatchCollision = options.PatchCollision, PatchTriangles = patchTriangles?[0].Count ?? 0 };
        }

        // Model 0 == worldspawn → the static world. Overlap patch triangles + model bounds with
        // parallel brush construction so all cores stay busy across small and large maps alike.
        BspModel worldModel = bsp.Models[0];
        int worldStart = Math.Max(0, worldModel.FirstBrush);
        int worldEnd = Math.Min(bsp.Brushes.Length, worldModel.FirstBrush + worldModel.BrushCount);
        int worldBrushCount = Math.Max(0, worldEnd - worldStart);

        System.Threading.Tasks.Task<List<Brush>[]>? patchTask = triangles
            ? System.Threading.Tasks.Task.Run(() => DarkPlacesPatchCollision.Build(bsp))
            : null;
        System.Threading.Tasks.Task<(Vector3 Mins, Vector3 Maxs)[]>? boundsTask = triangles
            ? System.Threading.Tasks.Task.Run(() => DarkPlacesPatchCollision.ModelBounds(bsp))
            : null;

        AppendBuiltBrushes(bsp, worldStart, worldBrushCount, options, world.AddBrush);

        if (patchTask is not null) patchTriangles = patchTask.GetAwaiter().GetResult();
        if (boundsTask is not null) modelBounds = boundsTask.GetAwaiter().GetResult();

        // (With DarkPlaces' triangles the order matters: Mod_MakeCollisionBIH adds a model's brushes, then
        // its collision triangles, and the hierarchy built over them tests leaves in an order that follows.)
        if (patchTriangles is not null) world.AddBrushes(patchTriangles[0]);
        else AppendPatchBrushes(bsp, worldModel.FirstFace, worldModel.FaceCount, world.AddBrush);
        world.BuildBroadphase();

        // Models 1..N → the "*N" inline brush models (per-entity collision geometry). A model whose entity the
        // active gametype filtered out is skipped entirely (no Submodel emitted → nothing to register/clip).
        for (int mi = 1; mi < bsp.Models.Length; mi++)
        {
            if (droppedSubmodels is not null && droppedSubmodels.Contains(mi))
                continue;

            BspModel m = bsp.Models[mi];
            var brushes = new List<Brush>(m.BrushCount);
            int end = m.FirstBrush + m.BrushCount;
            for (int bi = m.FirstBrush; bi < end; bi++)
                if (bi >= 0 && bi < bsp.Brushes.Length && BuildBrush(bsp, bi, options.DarkPlacesBrushPoints) is { } b)
                {
                    b.HasAabbPlanes = options.CompiledBrushesHaveAabbPlanes;
                    brushes.Add(b);
                }
            // Patch surfaces owned by this inline model (e.g. a curved func_door panel) get the same
            // tessellated-slab collision, in model-local space, so the SOLID_BSP clip path sees them.
            if (patchTriangles is not null)
            {
                if (mi < patchTriangles.Length) brushes.AddRange(patchTriangles[mi]);
            }
            else AppendPatchBrushes(bsp, m.FirstFace, m.FaceCount, brushes.Add);

            Vector3 smMins = modelBounds is not null ? modelBounds[mi].Mins : m.Mins;
            Vector3 smMaxs = modelBounds is not null ? modelBounds[mi].Maxs : m.Maxs;
            // Defensive fallback: if a brush-only submodel (e.g. a trigger with numFaces == 0) has degenerate
            // header bounds in the BSP models lump, derive its bounds from its built brushes so SetModel/AbsMin/AbsMax
            // and the trigger area grid still cover the volume.
            if (brushes.Count > 0 && smMins == smMaxs)
            {
                Vector3 lo = brushes[0].Mins;
                Vector3 hi = brushes[0].Maxs;
                for (int bi = 1; bi < brushes.Count; bi++)
                {
                    lo = Vector3.Min(lo, brushes[bi].Mins);
                    hi = Vector3.Max(hi, brushes[bi].Maxs);
                }
                smMins = lo;
                smMaxs = hi;
            }

            submodels.Add(new Submodel($"*{mi}", smMins, smMaxs, brushes.ToArray()));
        }

        return new Result
        {
            World = world, Submodels = submodels, PatchCollision = options.PatchCollision, PatchTriangles = patchTriangles?[0].Count ?? 0,
            DarkPlacesWorldBounds = modelBounds is not null ? modelBounds[0] : null,
        };
    }

    /// <summary>
    /// Register each inline brush model on <paramref name="models"/> (DP's submodel precache), so a
    /// <c>setmodel(e, "*N")</c> resolves real bounds and <see cref="EngineServices.TryGetEntityBrushModel"/>
    /// returns the model's clip brushes. A submodel with no solid brushes or patch triangles (e.g. a
    /// decorative <c>func_rotating</c> carrying only a <c>SURF_NONSOLID</c> healpod patch) keeps its empty
    /// brush array rather than null, matching DP's <c>Mod_CollisionBIH_TraceBox</c> on an empty BIH (no
    /// collision, never falling back to a solid AABB box).
    /// </summary>
    public static void RegisterSubmodels(IEnumerable<Submodel> submodels, ModelService models)
    {
        ArgumentNullException.ThrowIfNull(submodels);
        ArgumentNullException.ThrowIfNull(models);
        foreach (Submodel sm in submodels)
        {
            models.Register(sm.Name, sm.Mins, sm.Maxs, isBrushModel: true);
            if (!models.TryGetModel(sm.Name, out ModelService.ModelDef def))
                continue;
            // Register is idempotent (won't overwrite an existing def's bounds), so stamp them explicitly.
            def.IsBrushModel = true;
            def.Mins = sm.Mins;
            def.Maxs = sm.Maxs;
            Brush[] brushes = sm.Brushes ?? Array.Empty<Brush>();
            // Precompute immutable submodel AABB SAT plane tables once at registration time instead of
            // lazily allocating on the hot entity-trace path during gameplay / NeuralStagnantDetour.
            // Strip any null elements (e.g. from hand-constructed Submodels) so downstream consumers
            // such as ModelDef.GetBrushFlags never hit NullReferenceException, with zero extra
            // allocations on the normal all-non-null path.
            int nonNullCount = 0;
            for (int i = 0; i < brushes.Length; i++)
            {
                if (brushes[i] is { } b)
                {
                    b.GetAabbSatPlanes();
                    nonNullCount++;
                }
            }
            if (nonNullCount == brushes.Length)
            {
                def.CollisionBrushes = brushes;
            }
            else if (nonNullCount == 0)
            {
                def.CollisionBrushes = Array.Empty<Brush>();
            }
            else
            {
                var compacted = new Brush[nonNullCount];
                int dst = 0;
                for (int i = 0; i < brushes.Length; i++)
                {
                    if (brushes[i] is { } b)
                        compacted[dst++] = b;
                }
                def.CollisionBrushes = compacted;
            }
            if (sm.Surfaces is not null)
                def.Surfaces = sm.Surfaces;
        }
    }

    /// <summary>Convenience: build the collision world and register the submodels on one model service.</summary>
    public static CollisionWorld BuildAndRegister(BspData bsp, ModelService models)
    {
        Result r = Build(bsp);
        RegisterSubmodels(r.Submodels, models);
        return r.World;
    }

    // =============================================================================================
    // brush construction (moved here from the Godot host's MapLoader so it's headless + server-usable)
    // =============================================================================================

    /// <summary>
    /// Build a range of BSP brushes, using parallel workers for large ranges while emitting brushes into
    /// <paramref name="add"/> in exact BSP brush order (preserving BIH leaf order bit-for-bit).
    /// </summary>
    private static void AppendBuiltBrushes(BspData bsp, int start, int count, BspCollisionOptions options, Action<Brush> add)
    {
        if (count <= 0) return;
        bool dpPoints = options.DarkPlacesBrushPoints;
        bool hasAabb = options.CompiledBrushesHaveAabbPlanes;
        // Static worldspawn brushes with HasAabbPlanes + DarkPlacesArithmetic never rotate and are only
        // swept by AABB trace boxes, so TraceService skips edge-cross axes entirely.
        bool needEdgeDirs = !(hasAabb && options.DarkPlacesArithmetic);
        if (count < 128)
        {
            for (int i = 0; i < count; i++)
            {
                if (BuildBrush(bsp, start + i, dpPoints, needEdgeDirs) is { } b)
                {
                    b.HasAabbPlanes = hasAabb;
                    add(b);
                }
            }
            return;
        }

        var built = new Brush?[count];
        System.Threading.Tasks.Parallel.ForEach(
            System.Collections.Concurrent.Partitioner.Create(0, count, rangeSize: 256),
            range =>
            {
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    Brush? b = BuildBrush(bsp, start + i, dpPoints, needEdgeDirs);
                    if (b is not null)
                    {
                        b.HasAabbPlanes = hasAabb;
                        built[i] = b;
                    }
                }
            });
        for (int i = 0; i < count; i++)
            if (built[i] is { } b)
                add(b);
    }

    /// <summary>
    /// Build one engine <see cref="Brush"/> from BSP brush <paramref name="brushIndex"/>: gather its sides'
    /// planes (outward normals), derive the corner points and unique edge directions the SAT sweep needs, and
    /// stamp the content flags from the brush's texture entry. Returns null for a degenerate/open brush.
    /// </summary>
    internal static BrushPlane[]? BuildBrushSides(BspData bsp, int brushIndex,
        out int contents, out int brushSurfaceFlags, out string? brushTexName)
    {
        BspBrush brush = bsp.Brushes[brushIndex];
        contents = 0;
        brushSurfaceFlags = 0;
        brushTexName = null;
        if (brush.SideCount < 4)
            return null;

        // The texture lump stores RAW Q3 native content bits (BspReader reads them verbatim). Convert to the
        // engine's SUPERCONTENTS bitspace HERE — exactly as DP's Mod_Q3BSP_LoadBrushes does — or the on-disk
        // bits alias the wrong masks (Q3 TRANSLUCENT == our Corpse), turning water/lava/hint/donotenter brushes
        // into invisible walls. A missing/out-of-range texture defaults to a plain solid brush.
        BspTexture[] textures = bsp.Textures;
        bool haveBrushTex = brush.TextureIndex >= 0 && brush.TextureIndex < textures.Length;
        int q3Contents = haveBrushTex ? textures[brush.TextureIndex].ContentFlags : Q3Contents.Solid;
        contents = SuperContents.FromQ3Native(q3Contents);

        // Brush-wide shader name (DP colbrushf_t.texture->name) — the value the trace reports for an
        // edge-cross separating axis and for the brush as a whole. This is the name world.qc compares
        // against "common/caulk". A missing/out-of-range texture leaves it null (DP NULL → string_null).
        brushTexName = haveBrushTex ? textures[brush.TextureIndex].ShaderName : null;

        BspBrushSide[] brushSides = bsp.BrushSides;
        BspPlane[] bspPlanes = bsp.Planes;
        var sides = new BrushPlane[brush.SideCount];
        int sideCount = 0;
        int end = brush.FirstSide + brush.SideCount;
        for (int s = brush.FirstSide; s < end; s++)
        {
            if ((uint)s >= (uint)brushSides.Length)
                continue;
            BspBrushSide side = brushSides[s];
            if ((uint)side.PlaneIndex >= (uint)bspPlanes.Length)
                continue;
            BspPlane p = bspPlanes[side.PlaneIndex];

            bool haveSideTex = (uint)side.TextureIndex < (uint)textures.Length;

            int sideSurfaceFlags = side.SurfaceFlags >= 0
                ? side.SurfaceFlags
                : (haveSideTex ? textures[side.TextureIndex].SurfaceFlags : 0);

            // Per-side shader name: prefer the side's own texture (IG/v48 maps carry a real per-side
            // TextureIndex), else fall back to the brush-wide name — mirroring the sideSurfaceFlags
            // fallback just above. (DP's Mod_Q3BSP_LoadBrushSides assigns each brushside its own texture.)
            string? sideTexName = haveSideTex ? textures[side.TextureIndex].ShaderName : brushTexName;

            sides[sideCount++] = new BrushPlane(p.Normal, p.Distance, sideSurfaceFlags, contents, sideTexName);
            brushSurfaceFlags |= sideSurfaceFlags;
        }

        if (sideCount < 4)
            return null; // not a closed convex volume
        if (sideCount != sides.Length)
            Array.Resize(ref sides, sideCount);
        return sides;
    }

    private static Brush? BuildBrush(BspData bsp, int brushIndex, bool darkPlacesPoints = false, bool needEdgeDirs = true)
    {
        BrushPlane[]? sides = BuildBrushSides(bsp, brushIndex, out int contents, out int brushSurfaceFlags, out string? brushTexName);
        if (sides is null)
            return null;

        Vector3[] points, edgeDirs;
        if (darkPlacesPoints)
        {
            // (A brush DarkPlaces builds with fewer than four corners is kept there, with a warning, and is
            // not kept here: it has no volume to collide with.)
            if (!DarkPlacesBrushGeometry.Build(sides, out points, out edgeDirs, needEdgeDirs) || points.Length < 4)
                return null;
        }
        else
        {
            points = ComputeBrushPoints(sides);
            if (points.Length < 4)
                return null; // degenerate / open brush

            edgeDirs = ComputeEdgeDirs(sides);
        }

        return new Brush(sides, points, edgeDirs, contents, brushSurfaceFlags, isAabb: false, texture: brushTexName)
        {
            SourceBspBrushIndex = brushIndex,
        };
    }

    /// <summary>
    /// Corner vertices of a convex brush: intersect every plane triple, keep the points inside (or on) all
    /// planes. The standard Quake brush-winding derivation; the trace service uses them for SAT projections.
    /// </summary>
    private static Vector3[] ComputeBrushPoints(BrushPlane[] sides)
    {
        const float onEpsilon = 0.1f;
        var pts = new List<Vector3>();
        int n = sides.Length;

        for (int i = 0; i < n; i++)
        for (int j = i + 1; j < n; j++)
        for (int k = j + 1; k < n; k++)
        {
            if (!TryIntersect3(sides[i], sides[j], sides[k], out Vector3 p))
                continue;

            bool inside = true;
            for (int m = 0; m < n; m++)
            {
                if (Vector3.Dot(sides[m].Normal, p) - sides[m].Dist > onEpsilon)
                {
                    inside = false;
                    break;
                }
            }
            if (!inside)
                continue;

            bool dup = false;
            for (int q = 0; q < pts.Count; q++)
                if ((pts[q] - p).LengthSquared() < 0.01f) { dup = true; break; }
            if (!dup)
                pts.Add(p);
        }

        return pts.ToArray();
    }

    /// <summary>Solve the intersection point of three planes (Cramer's rule); false if near-parallel.</summary>
    private static bool TryIntersect3(in BrushPlane a, in BrushPlane b, in BrushPlane c, out Vector3 point)
    {
        // In double precision, as DarkPlaces builds brush points (collision.c Collision_NewBrushFromPlanes
        // clips with the PolygonD_* routines). In single precision the corners of a floor at z = -32 came
        // out at -31.999998, so a box resting exactly on it traced as starting inside the brush where
        // DarkPlaces says it does not. DarkPlaces does NOT snap these points to a grid (it snaps only
        // triangle-mesh collision points); the fix is the precision of the arithmetic, not rounding.
        double n1x = a.Normal.X, n1y = a.Normal.Y, n1z = a.Normal.Z;
        double n2x = b.Normal.X, n2y = b.Normal.Y, n2z = b.Normal.Z;
        double n3x = c.Normal.X, n3y = c.Normal.Y, n3z = c.Normal.Z;
        double c23x = n2y * n3z - n2z * n3y, c23y = n2z * n3x - n2x * n3z, c23z = n2x * n3y - n2y * n3x;
        double denom = n1x * c23x + n1y * c23y + n1z * c23z;
        if (Math.Abs(denom) < 1e-6)
        {
            point = default;
            return false;
        }
        double c31x = n3y * n1z - n3z * n1y, c31y = n3z * n1x - n3x * n1z, c31z = n3x * n1y - n3y * n1x;
        double c12x = n1y * n2z - n1z * n2y, c12y = n1z * n2x - n1x * n2z, c12z = n1x * n2y - n1y * n2x;
        double d1 = a.Dist, d2 = b.Dist, d3 = c.Dist;
        point = new Vector3(
            (float)((d1 * c23x + d2 * c31x + d3 * c12x) / denom),
            (float)((d1 * c23y + d2 * c31y + d3 * c12y) / denom),
            (float)((d1 * c23z + d2 * c31z + d3 * c12z) / denom));
        return true;
    }

    /// <summary>
    /// Unique edge directions of the brush: the distinct face-plane-pair cross products (each shared edge lies
    /// along the cross of its two faces' normals), deduplicated up to sign so the SAT edge-cross axes aren't
    /// redundant.
    /// </summary>
    private static Vector3[] ComputeEdgeDirs(BrushPlane[] sides)
    {
        var dirs = new List<Vector3>();
        int n = sides.Length;
        for (int i = 0; i < n; i++)
        for (int j = i + 1; j < n; j++)
        {
            Vector3 d = Vector3.Cross(sides[i].Normal, sides[j].Normal);
            float len2 = d.LengthSquared();
            if (len2 < 1e-6f)
                continue;
            d *= 1f / MathF.Sqrt(len2);

            bool dup = false;
            for (int q = 0; q < dirs.Count; q++)
                if (MathF.Abs(Vector3.Dot(dirs[q], d)) > 0.999f) { dup = true; break; }
            if (!dup)
                dirs.Add(d);
        }
        return dirs.ToArray();
    }

    // =============================================================================================
    // patch (bezier curve surface) collision
    //
    // Q3 patches carry NO brushes — DP makes them collidable by tessellating each curve into triangles and
    // tracing the box against those triangles (Mod_Q3BSP_LoadFaces patch-collision path, gated by
    // mod_q3bsp_curves_collisions). The port's trace clips against convex Brushes, so we tessellate the patch
    // (reusing the render-side BezierPatch) and turn each triangle into a convex brush. The brush shape depends
    // on the triangle's slope so a player can REST on a patch without ever sitting inside the collision volume:
    //
    //   * WALKABLE triangle (|normal.z| >= WalkableNormalZ): a solid skirt whose TOP face is exactly the
    //     triangle, extending PatchFloorDepth along -normal (downward). The player rests at the true surface
    //     height — matching the visual and any adjacent brush floor (no 1-unit lip) — and is never inside the
    //     volume from above, so a landing cannot momentarily embed the player. (On a listen server an embedded
    //     server position while the client predicts forward reads as a stuck/"disconnect"→reconcile snap.)
    //   * STEEP triangle (wall): a thin two-sided slab centered on the plane — you slide along it, never land on
    //     it, so centering can't trap a resting player. Thinness + the continuous SAT sweep prevent tunnelling.
    //
    // The normal is oriented up for the walkable case so winding doesn't matter; a near-vertical curved CEILING
    // is the one imperfect case (it then collides up to PatchFloorDepth low) — rare and minor.
    // =============================================================================================

    /// <summary>Floor-normal threshold (matches <c>PlayerPhysics.OnGroundNormalZ</c>): a patch triangle this
    /// flat or flatter is a walkable floor (downward skirt); steeper is a wall (thin centered slab).</summary>
    private const float WalkableNormalZ = 0.7f;

    /// <summary>Depth (units) of the solid skirt below a walkable patch triangle — generous so a fast landing or
    /// a patch over a pit can't fall through; the whole volume sits below the surface the player stands on.</summary>
    private const float PatchFloorDepth = 24.0f;

    /// <summary>Thickness of the thin two-sided slab used for STEEP (wall) patch triangles. Thin so the
    /// continuous sweep can't tunnel and a grazing slide never traps the player.</summary>
    private const float PatchWallThickness = 2.0f;

    /// <summary>Tessellation steps per 3x3 control group for COLLISION (render uses <see cref="BezierPatch.Subdivisions"/>
    /// = 8). Lower keeps the collision-brush count sane; flat patches (most floors/grates) are exact at any
    /// level, and gentle curves are well approximated. ~12k slabs on stormkeep at 3.</summary>
    private const int PatchCollisionSubdivisions = 3;

    /// <summary>
    /// How far the collision hull of a curved patch may sit from the surface the renderer draws, in world
    /// units (backlog B3). Drives <see cref="BezierPatch.SubdivisionsFor"/>.
    ///
    /// One unit is about a sixtieth of player height and well under the step height, so a mismatch this size
    /// cannot be seen on a resting item or felt underfoot — while a flat patch still costs one subdivision
    /// and a gently curved one costs two, instead of every patch paying for the worst one on the map.
    /// </summary>
    private const float PatchCollisionTolerance = 1.0f;

    /// <summary>
    /// The tolerance a near-VERTICAL patch gets instead. You rest on floors and slide along walls, so a wall
    /// whose hull sits a few units proud stops you slightly early and nothing else, while a floor that far
    /// out leaves items visibly floating or sunk. Spending the subdivisions where they are felt is what keeps
    /// a map full of curved walls from paying floor-grade accuracy for all of them.
    /// </summary>
    private const float PatchWallTolerance = 6.0f;

    /// <summary>
    /// How far each triangle slab's side planes are pushed outward, so adjacent slabs overlap rather than
    /// abut exactly. Small enough to be physically invisible, large enough that no trace threads the seam.
    /// </summary>
    private const float PatchSlabSeamOverlap = 0.125f;

    /// <summary>A patch gets collision only if its (converted) contents physically block something — DP collides
    /// solid curve surfaces; a nonsolid/translucent-only/sky/fog patch contributes none.</summary>
    private const int PatchCollidableMask = SuperContents.Solid | SuperContents.PlayerClip | SuperContents.MonsterClip;

    /// <summary>
    /// Tessellate every <see cref="BspFaceType.Patch"/> face in <c>[firstFace, firstFace+faceCount)</c> whose
    /// shader is physically solid and emit a thin convex slab brush per triangle into <paramref name="add"/>
    /// (the static world or an inline model's brush list). Non-patch faces, nonsolid patches, and degenerate
    /// triangles are skipped.
    /// </summary>
    private static void AppendPatchBrushes(BspData bsp, int firstFace, int faceCount, Action<Brush> add)
    {
        if (faceCount <= 0 || bsp.Faces.Length == 0)
            return;

        int end = firstFace + faceCount;
        for (int fi = firstFace; fi < end; fi++)
        {
            if (fi < 0 || fi >= bsp.Faces.Length)
                continue;
            BspFace face = bsp.Faces[fi];
            if (face.Type != BspFaceType.Patch)
                continue;

            // Contents/surface flags from the patch's texture (RAW Q3 native → SUPERCONTENTS, like BuildBrush).
            bool haveTex = face.TextureIndex >= 0 && face.TextureIndex < bsp.Textures.Length;
            int q3 = haveTex ? bsp.Textures[face.TextureIndex].ContentFlags : Q3Contents.Solid;
            int contents = SuperContents.FromQ3Native(q3);
            int surfaceFlags = haveTex ? bsp.Textures[face.TextureIndex].SurfaceFlags : 0;
            // The patch's shader name (DP stamps texture->name on a curve-triangle hit, collision.c:1364) so a
            // curve impact reports its shader exactly like a brush face does.
            string? surfaceName = haveTex ? bsp.Textures[face.TextureIndex].ShaderName : null;

            if ((contents & PatchCollidableMask) == 0)
                continue; // nonsolid / translucent-only / sky / fog patch — no collision (DP behavior)
            if ((surfaceFlags & Q3SurfaceFlags.NonSolid) != 0)
                continue;

            // Adaptive, not fixed (backlog B3). A constant 3 put the collision hull up to 6.5 units away from
            // the drawn surface on stormkeep's curved patches, so an item dropped there settled visibly wrong;
            // a constant 8 would fix that and pay ~7x the slab count for the flat patches that are exact at
            // any level. Measuring each patch spends the subdivisions only where the curve actually bends.
            float horizontality = BezierPatch.Horizontality(face, bsp.Vertices);
            float tolerance = float.Lerp(PatchWallTolerance, PatchCollisionTolerance, horizontality);
            int subdivisions = BezierPatch.SubdivisionsFor(face, bsp.Vertices, tolerance);
            BezierPatch.Tessellation? tess = BezierPatch.Tessellate(face, bsp.Vertices, subdivisions);
            if (tess is null)
                continue;

            List<BezierPatch.PatchVertex> verts = tess.Vertices;
            List<int> idx = tess.Indices;
            for (int i = 0; i + 2 < idx.Count; i += 3)
            {
                Vector3 a = verts[idx[i]].Position;
                Vector3 b = verts[idx[i + 1]].Position;
                Vector3 c = verts[idx[i + 2]].Position;
                if (TryBuildTriangleSlab(a, b, c, contents, surfaceFlags, surfaceName) is { } slab)
                    add(slab);
            }
        }
    }

    /// <summary>
    /// Build a convex collision brush for patch triangle <paramref name="a"/>/<paramref name="b"/>/<paramref name="c"/>.
    /// A WALKABLE triangle (|normal.z| ≥ <see cref="WalkableNormalZ"/>) becomes a downward skirt — top face ON the
    /// triangle, back face <see cref="PatchFloorDepth"/> below — so a player rests at the true surface and never
    /// inside the volume. A STEEP triangle becomes a thin two-sided slab (±<see cref="PatchWallThickness"/>/2)
    /// centered on the plane. Both add three edge planes (each oriented so the opposite vertex is inside). Returns
    /// null for a zero-area triangle or a degenerate winding (fewer than 4 derivable corner points).
    /// </summary>
    private static Brush? TryBuildTriangleSlab(Vector3 a, Vector3 b, Vector3 c, int contents, int surfaceFlags, string? surfaceName = null)
    {
        Vector3 n = Vector3.Cross(b - a, c - a);
        float len2 = n.LengthSquared();
        if (len2 < 1e-6f)
            return null; // zero-area triangle
        n *= 1f / MathF.Sqrt(len2);

        BrushPlane front, back;
        if (MathF.Abs(n.Z) >= WalkableNormalZ)
        {
            // Walkable floor: orient the normal up (winding-independent) and back the surface with a downward
            // skirt. Front face is exactly the triangle plane → the player rests at the real height, never inside.
            if (n.Z < 0f)
                n = -n;
            float d = Vector3.Dot(n, a);
            front = new BrushPlane(n, d, surfaceFlags, contents, surfaceName);
            back = new BrushPlane(-n, -(d - PatchFloorDepth), surfaceFlags, contents, surfaceName);
        }
        else
        {
            // Steep wall: a thin two-sided slab centered on the plane.
            float d = Vector3.Dot(n, a);
            float half = PatchWallThickness * 0.5f;
            front = new BrushPlane(n, d + half, surfaceFlags, contents, surfaceName);
            back = new BrushPlane(-n, -(d - half), surfaceFlags, contents, surfaceName);
        }

        var planes = new List<BrushPlane>(5) { front, back };
        AddEdgePlane(planes, a, b, c, n, surfaceFlags, contents, surfaceName);
        AddEdgePlane(planes, b, c, a, n, surfaceFlags, contents, surfaceName);
        AddEdgePlane(planes, c, a, b, n, surfaceFlags, contents, surfaceName);

        BrushPlane[] sides = planes.ToArray();
        Vector3[] points = ComputeBrushPoints(sides);
        if (points.Length < 4)
            return null;
        Vector3[] edgeDirs = ComputeEdgeDirs(sides);
        return new Brush(sides, points, edgeDirs, contents, surfaceFlags, isAabb: false, texture: surfaceName);
    }

    /// <summary>
    /// Append the side plane through edge (<paramref name="e0"/>→<paramref name="e1"/>) perpendicular to the
    /// triangle normal <paramref name="n"/>, oriented so the opposite vertex lies inside (back of) the plane. A
    /// degenerate (zero-length) edge contributes no plane — the remaining planes still bound the slab.
    /// </summary>
    private static void AddEdgePlane(List<BrushPlane> planes, Vector3 e0, Vector3 e1, Vector3 opposite,
        Vector3 n, int surfaceFlags, int contents, string? surfaceName = null)
    {
        Vector3 sn = Vector3.Cross(e1 - e0, n);
        float len2 = sn.LengthSquared();
        if (len2 < 1e-6f)
            return;
        sn *= 1f / MathF.Sqrt(len2);
        float dist = Vector3.Dot(sn, e0);
        if (Vector3.Dot(sn, opposite) - dist > 0f)
        {
            sn = -sn;       // flip so 'opposite' is inside (Dot(normal,p) <= dist)
            dist = -dist;
        }
        // Pushed OUT by a hair so neighbouring slabs overlap instead of exactly abutting. Tessellated
        // triangles share their edges exactly, and a trace aimed along one - a point trace at a round
        // coordinate on a patch subdivided at a power of two is a very good way to find one - can otherwise
        // pass between two slabs that each treat the seam as their boundary. The overlap is far below any
        // distance a player or item can perceive, so nothing physical changes; only the crack closes.
        planes.Add(new BrushPlane(sn, dist + PatchSlabSeamOverlap, surfaceFlags, contents, surfaceName));
    }
}
