using System.Threading;
using Godot;
using VortexArena.Formats.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>What a light emits like. Mirrors q3map2's <c>EMIT_*</c>, because the maths differ per kind.</summary>
public enum BakedLightKind
{
    /// <summary>Spherical emitter: <c>photons / d^2</c>.</summary>
    Point,

    /// <summary>Cone emitter, same distance law inside the cone.</summary>
    Spot,

    /// <summary>
    /// A surface emitter. Same inverse-square law, but its output also falls with the cosine between its
    /// OWN normal and the direction to the receiver — a panel radiates into the hemisphere it faces, not
    /// equally in every direction. Without that term a lava pool lights the walls beside it, the ceiling
    /// above it and the geometry behind it all as brightly as the floor it faces, which is how one pool
    /// came to flood a whole room.
    /// </summary>
    Area,

    /// <summary>Infinitely distant: no distance falloff at all, occlusion by one very long ray.</summary>
    Sun,
}

/// <summary>
/// One light as the baker sees it: no Godot node, just the physics — and specifically q3map2's physics.
///
/// <see cref="Photons"/> is the quantity q3map2 actually integrates: <c>intensity * pointScale</c> for an
/// entity light (pointScale is 7500), <c>value * areaScale</c> for a surface light, the raw intensity for a
/// sun. Carrying photons rather than a renderer's "energy" is what makes the RATIOS between a fixture, the
/// sun and the sky match the compiled map — those ratios are the map's lighting design, and no single global
/// scale can fix them once they are wrong.
/// </summary>
public readonly struct BakedLight
{
    public BakedLight(NVec3 position, Color color, float photons, float range, float radius = 0f,
        BakedLightKind kind = BakedLightKind.Point, NVec3 direction = default, float coneCos = -1f)
    {
        Position = position;
        Color = color;
        Photons = photons;
        Range = range;
        Radius = radius;
        Kind = kind;
        Direction = direction;
        ConeCos = coneCos;
    }

    /// <summary>Emitter kind — the distance law depends on it.</summary>
    public BakedLightKind Kind { get; }

    /// <summary>
    /// For a <see cref="BakedLightKind.Sun"/>, the direction TOWARD the light. For a spot, the direction it
    /// points.
    /// </summary>
    public NVec3 Direction { get; }

    /// <summary>Cosine of a spot's half-angle; -1 for everything else.</summary>
    public float ConeCos { get; }

    /// <summary>Quake space, matching the geometry the baker walks.</summary>
    public NVec3 Position { get; }

    public Color Color { get; }

    /// <summary>q3map2 photons — see the type remarks.</summary>
    public float Photons { get; }

    /// <summary>Distance past which this light is skipped, from q3map2's falloff tolerance.</summary>
    public float Range { get; }

    /// <summary>
    /// Physical size of the emitter, in Quake units. Zero is a true point (one hard shadow ray); a surface
    /// light's cluster carries the size of the panel area it stands in for, and its shadow is resolved with
    /// several rays across that extent — the difference between a razor-edged wrong shadow and a penumbra.
    /// </summary>
    public float Radius { get; }
}

/// <summary>
/// Computes a per-vertex lightmap for the edited world — the "compute it once and save the result" step.
///
/// Why this exists at all, in measurements rather than principle: a real-time light cannot be both
/// far-reaching and cheap. Made to reach, hundreds of overlapping volumes cost per-PIXEL work that scales
/// with resolution; pulled back to stay cheap, the same lights stop reaching. A bake has neither constraint —
/// every fixture contributes with true falloff to every surface, and the runtime cost is one vertex attribute.
///
/// Structure of a bake, in the order it runs:
/// <list type="number">
///   <item><b>Direct</b> — Lambert x inverse-square from every light, with occlusion traced against the brush
///     set (<see cref="EditorShadowTrace"/>). Area sources get several jittered rays for a penumbra; points
///     get one hard ray, which is what a point's shadow is.</item>
///   <item><b>Bounce</b> — the direct pass accumulates what each region RECEIVES; those sums become virtual
///     emitters (q3map2's <c>-bounce</c>, radiosity's gather/shoot) and a second pass adds their glow,
///     unshadowed — indirect light is low-frequency, and tracing it would double the cost for detail nobody
///     can see. This is what keeps shadowed areas readable instead of pitch black.</item>
/// </list>
/// </summary>
public static class EditorLightBake
{
    /// <summary>Target spacing between baked samples, in Quake units — the "luxel size" of this vertex bake.</summary>
    public static float SampleSpacing = 96f;

    /// <summary>Grid cell for the light broadphase; a vertex only tests lights in neighbouring cells.</summary>
    private const float LightCell = 512f;

    /// <summary>
    /// Hard cap on a light's broadphase radius in cells. At 512 units per cell this is a 4096-unit reach,
    /// and the cost of a light is cubic in this number — see the note in <see cref="Grid"/>.
    /// </summary>
    private const int MaxLightCellRadius = 8;

    /// <summary>Bounce gather cell: one virtual emitter per this much space. Coarse on purpose — bounce is fill.</summary>
    private const float BounceCell = 256f;

    /// <summary>
    /// Bounce emitter strength per unit of lit surface area. Empirical, like q3map2's own
    /// <c>RADIOSITY_VALUE</c>/<c>bounceScale</c> pair; carried over from the calibration that matched the
    /// compiled map, converted from per-sample to per-area (see <see cref="BuildBounceLights"/>).
    /// </summary>
    private const float BounceEmitterScale = 3.21e-6f;

    /// <summary>
    /// Fraction of received light a surface re-emits. Q3 textures are mostly dark masonry; q3map2 derives
    /// per-texture reflectivity, and 0.5 sits in the range it lands on for this content.
    /// </summary>
    private const float BounceAlbedo = 0.5f;

    /// <summary>Reach of one bounce emitter, in Quake units.</summary>
    private const float BounceRange = 768f;

    /// <summary>Shadow rays traced during the last bake (diagnostics).</summary>
    public static long RaysTraced;

    /// <summary>
    /// Value that encodes to full scale in the vertex COLOR channel, set from the bake's own p99.
    ///
    /// It is measured rather than fixed because the bake's absolute magnitude is a property of the MAP: it
    /// follows q3map2's photon units, so a map with brighter lights or bigger emissive panels produces
    /// larger numbers. A hardcoded range silently clamps the top of the distribution, and a clamped bake
    /// looks exactly like a flat one — that failure has now happened twice, so the range is no longer a
    /// constant anyone can get wrong.
    /// </summary>
    public static float EncodeRange { get; private set; } = 48f;

    /// <summary>
    /// q3map2's <c>-fill</c>: replace samples that came out BLACK while their neighbourhood is lit.
    ///
    /// A vertex can land inside solid geometry — on a seam, or where two brushes meet — and every light ray
    /// from it is then blocked at once. The value is not dark, it is zero, and on an interpolated triangle a
    /// single zero vertex drags a visible wedge of darkness across a lit surface. Only true zeros are
    /// touched: a legitimately unlit corner has to stay unlit.
    /// </summary>
    private static void FillBlackSamples(NVec3[] positions, Color[] values, bool[]? buried = null)
    {
        const float CellSize = 96f;
        var buckets = new Dictionary<(int, int, int), List<int>>(values.Length / 8 + 1);
        for (int i = 0; i < positions.Length; i++)
        {
            var key = (
                (int)MathF.Floor(positions[i].X / CellSize),
                (int)MathF.Floor(positions[i].Y / CellSize),
                (int)MathF.Floor(positions[i].Z / CellSize));
            if (!buckets.TryGetValue(key, out List<int>? list))
                buckets[key] = list = new List<int>(8);
            list.Add(i);
        }

        // PARALLEL: with buried-sample detection this pass grew from ~1k candidates to ~200k, and a serial
        // scan of 27 neighbour buckets each tripled the whole bake's wall time. The scan is read-only over
        // `values`; only the patch list needs guarding.
        // Budgeted like every other pass: with buried detection this is ~200k candidates each scanning 27
        // buckets, which is not a rounding error on the machine's responsiveness.
        var patched = new System.Collections.Concurrent.ConcurrentBag<(int Index, Color Value)>();
        RunBudgeted((values.Length + ChunkSize - 1) / ChunkSize, chunk =>
        {
        int chunkEnd = Math.Min(chunk * ChunkSize + ChunkSize, values.Length);
        for (int i = chunk * ChunkSize; i < chunkEnd && Volatile.Read(ref _cancel) == 0; i++)
        {
            bool isBuried = buried is not null && buried[i];
            if (!isBuried && values[i].R + values[i].G + values[i].B > 1e-4f)
                continue;

            int cx = (int)MathF.Floor(positions[i].X / CellSize);
            int cy = (int)MathF.Floor(positions[i].Y / CellSize);
            int cz = (int)MathF.Floor(positions[i].Z / CellSize);

            float r = 0f, g = 0f, b = 0f;
            int n = 0;
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            for (int z = -1; z <= 1; z++)
            {
                if (!buckets.TryGetValue((cx + x, cy + y, cz + z), out List<int>? near))
                    continue;
                foreach (int j in near)
                {
                    if (j == i || values[j].R + values[j].G + values[j].B <= 1e-4f)
                        continue;
                    if (buried is not null && buried[j])
                        continue;   // a buried neighbour's value is exactly the garbage being replaced
                    r += values[j].R;
                    g += values[j].G;
                    b += values[j].B;
                    n++;
                }
            }

            // Needs real support before overwriting: one stray lit neighbour is not evidence.
            if (n < 3)
                continue;
            patched.Add((i, new Color(r / n, g / n, b / n)));
        }
        });

        foreach ((int index, Color value) in patched)
            values[index] = value;
        FilledSamples = patched.Count;
    }

    /// <summary>Samples repaired by the last fill pass (diagnostics).</summary>
    public static int FilledSamples { get; private set; }

    /// <summary>Compute <see cref="EncodeRange"/> from a completed bake's value distribution without publishing it early.</summary>
    private static float MeasureEncodeRange(Color[] values)
    {
        if (values.Length == 0)
            return EncodeRange;
        var mags = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
            mags[i] = MathF.Max(values[i].R, MathF.Max(values[i].G, values[i].B));
        Array.Sort(mags);
        // p99, not the maximum: a handful of luxels sitting on top of an emitter would otherwise set the
        // range for the whole map and push everything else into the noise floor.
        float p99 = mags[(int)(0.99f * (mags.Length - 1))];
        return Math.Clamp(p99, 1f, 100000f);
    }

    // ---- dirtmapping (q3map2 -dirty) --------------------------------------------------------------

    /// <summary>
    /// Ambient occlusion baked per sample — q3map2's <c>-dirty</c>, and the single largest source of the
    /// depth a compiled Q3 map has and a plain light bake does not. Direct light alone leaves every unlit
    /// surface at exactly the same value regardless of how enclosed it is; dirt is what darkens the inside
    /// corner, the stair riser and the underside of the ledge, which is where the eye reads shape.
    ///
    /// Cheap by construction: the rays are SHORT (they terminate inside a cell or two of the DDA grid),
    /// unlike the light rays that cross the map.
    /// </summary>
    private const int DirtRays = 12;

    /// <summary>
    /// Minimum distance used in the inverse-square law, Quake units. Pure 1/d^2 is singular and a luxel can
    /// land arbitrarily close to a fixture's own face; clamping the DISTANCE rather than the result keeps
    /// the pool's shape exact everywhere its shape is actually visible.
    /// </summary>
    private const float NearClamp = 16f;

    /// <summary>
    /// How far a dirt ray looks for an occluder, Quake units. 64 because that is what stormkeep was compiled
    /// with (<c>-dirtdepth 64</c>, from Xonotic's own q3map2 line); a deeper probe over-occludes open floor.
    /// </summary>
    private const float DirtDepth = 64f;

    /// <summary>How much of the light dirt is allowed to remove, 0..1 (q3map2's dirtGain).</summary>
    private static float _dirtStrength = 0.9f;

    /// <summary>Set the dirt strength; 0 disables dirtmapping entirely.</summary>
    public static float DirtStrength
    {
        get => _dirtStrength;
        set => _dirtStrength = Math.Clamp(value, 0f, 1f);
    }

    /// <summary>
    /// Fraction of the hemisphere above <paramref name="normal"/> that is open, as a light multiplier.
    /// 1 = a surface in the open, ~0.1 = a tight inside corner.
    /// </summary>
    /// <param name="normal">
    /// The GEOMETRIC face normal, never the phong-smoothed one. The hemisphere is built around it and the
    /// ray origin is lifted along it, because both describe where the SURFACE is — a smoothed normal at a
    /// wall edge points diagonally between two faces, which tips half the hemisphere into the neighbouring
    /// solid and reports a fully enclosed sample. That is the black speckle along every edge.
    /// </param>
    private static float DirtFactor(NVec3 position, NVec3 normal)
    {
        if (_shadows is not { } shadows || _dirtStrength <= 0f)
            return 1f;

        // Build a basis on the surface, then fire a fixed Fibonacci hemisphere through it. Fixed rather
        // than random: a bake must be reproducible, and neighbouring vertices sharing directions is what
        // keeps the result smooth instead of grainy.
        NVec3 side = NVec3.Normalize(MathF.Abs(normal.Z) < 0.9f
            ? NVec3.Cross(normal, new NVec3(0f, 0f, 1f))
            : NVec3.Cross(normal, new NVec3(1f, 0f, 0f)));
        NVec3 up = NVec3.Cross(normal, side);
        NVec3 from = position + normal * EditorShadowTrace.SurfaceBias;

        int open = 0;
        for (int i = 0; i < DirtRays; i++)
        {
            // Cosine-ish distribution: z rises with i, the azimuth advances by the golden angle.
            float z = (i + 0.5f) / DirtRays;
            float rxy = MathF.Sqrt(1f - z * z);
            float phi = i * 2.39996323f;
            NVec3 dir = NVec3.Normalize(
                side * (rxy * MathF.Cos(phi)) + up * (rxy * MathF.Sin(phi)) + normal * z);

            if (!shadows.IsOccluded(from, from + dir * DirtDepth))
                open++;
        }
        if (t_useLocalBounce)
            t_localRays += DirtRays;
        else
            System.Threading.Interlocked.Add(ref RaysTraced, DirtRays);

        float openness = (float)open / DirtRays;
        return 1f - _dirtStrength * (1f - openness);
    }

    // ---- the light index --------------------------------------------------------------------------

    private sealed class Grid
    {
        public Grid(IReadOnlyList<BakedLight> lights)
        {
            // Snapshot to an immutable array so later calls to EditorLighting.SuppressBakeLights() on the main
            // thread can never clear or mutate the collection while a background bake worker indexes Lights[i].
            BakedLight[] snapshot = lights is BakedLight[] arr ? arr : lights.ToArray();
            Lights = snapshot;
            var suns = new List<int>();
            for (int i = 0; i < snapshot.Length; i++)
            {
                BakedLight l = snapshot[i];

                // A SUN has no position and infinite reach, so it cannot go in a position index at all.
                // Putting one in anyway is not merely wasteful: Range is float.MaxValue, and
                // (int)ceil(3.4e38 / 512) overflows to int.MinValue, which silently files the sun under a
                // garbage key where no lookup will ever find it. Suns are evaluated for every sample.
                if (l.Kind == BakedLightKind.Sun)
                {
                    suns.Add(i);
                    continue;
                }

                // Bounded on purpose. A light's radius comes from its photon count, and a big enough emitter
                // can ask for thousands of units — which is (2r+1)^3 buckets, each an allocation, and then
                // every sample in that volume pays a shadow trace for it. Both the memory and the ray count
                // are cubic in a number derived from map data, so it gets a ceiling.
                int r = Math.Clamp((int)MathF.Ceiling(l.Range / LightCell), 0, MaxLightCellRadius);
                (int gx, int gy, int gz) = Cell(l.Position);
                for (int x = -r; x <= r; x++)
                for (int y = -r; y <= r; y++)
                for (int z = -r; z <= r; z++)
                {
                    var key = (gx + x, gy + y, gz + z);
                    if (!Buckets.TryGetValue(key, out List<int>? b))
                        Buckets[key] = b = new List<int>();
                    b.Add(i);
                }
            }
            Suns = suns.ToArray();
        }

        /// <summary>Indices of the directional lights, which apply everywhere.</summary>
        public int[] Suns { get; }

        public IReadOnlyList<BakedLight> Lights { get; }
        public Dictionary<(int, int, int), List<int>> Buckets { get; } = new();

        public static (int, int, int) Cell(NVec3 p) => (
            (int)MathF.Floor(p.X / LightCell),
            (int)MathF.Floor(p.Y / LightCell),
            (int)MathF.Floor(p.Z / LightCell));
    }

    // ---- the retained bake ------------------------------------------------------------------------

    /// <summary>
    /// The last completed bake, as light samples in space rather than as mesh attributes. An edit rebuilds
    /// the world mesh from scratch, which throws the vertex colours away with it — so the lighting is kept
    /// HERE and resampled onto the new vertices.
    ///
    /// This is what lets an edit cost nothing in lighting. The alternative, recomputing a cheap unshadowed
    /// bake on every edit, is both slow and a visible downgrade: the world flashes to flatter lighting the
    /// instant you nudge a brush, which reads as the editor breaking the map.
    /// </summary>
    private sealed class BakeCacheSnapshot
    {
        public readonly Dictionary<(int, int, int), (NVec3 Sum, int Count)> Cells;
        public readonly Dictionary<(int, int, int), NVec3> Exact;
        public readonly Dictionary<(int, int, int), NVec3> ExactDir;

        public BakeCacheSnapshot(int exactCapacity = 0, int cellCapacity = 0)
        {
            Exact = new Dictionary<(int, int, int), NVec3>(exactCapacity);
            ExactDir = new Dictionary<(int, int, int), NVec3>(exactCapacity);
            Cells = new Dictionary<(int, int, int), (NVec3 Sum, int Count)>(cellCapacity);
        }

        public BakeCacheSnapshot(BakeCacheSnapshot other)
        {
            Exact = new Dictionary<(int, int, int), NVec3>(other.Exact);
            ExactDir = new Dictionary<(int, int, int), NVec3>(other.ExactDir);
            Cells = new Dictionary<(int, int, int), (NVec3 Sum, int Count)>(other.Cells);
        }

        public void Add(NVec3 positionQuake, Color color, NVec3 lightDir)
        {
            (int, int, int) exactKey = ExactKey(positionQuake);
            var rgb = new NVec3(color.R, color.G, color.B);
            Exact[exactKey] = rgb;
            ExactDir[exactKey] = lightDir;

            var cellKey = (
                (int)MathF.Floor(positionQuake.X / CacheCell),
                (int)MathF.Floor(positionQuake.Y / CacheCell),
                (int)MathF.Floor(positionQuake.Z / CacheCell));
            Cells.TryGetValue(cellKey, out (NVec3 Sum, int Count) acc);
            Cells[cellKey] = (acc.Sum + rgb, acc.Count + 1);
        }
    }

    private static readonly object _publishGate = new();
    private static BakeCacheSnapshot? _publishedCache;
    private static BakeCacheSnapshot? _stagingCache;
    private static int _publishedCacheGen;

    private static bool _cacheMode;

    // Whether a world build should light its vertices from the bake. Separate from the indices below, which a
    // background worker may still be reading after the builder has finished with them.
    private static bool _armed;

    /// <summary>Cell size of the retained bake, in Quake units — the luxel spacing it was baked at.</summary>
    private const float CacheCell = 64f;

    /// <summary>True when a completed bake is available to resample.</summary>
    public static bool CacheReady => Volatile.Read(ref _publishedCache) is { Cells.Count: > 0 };

    /// <summary>Monotonic generation incremented every time the published vertex-bake cache changes.</summary>
    public static int CacheGeneration => Volatile.Read(ref _publishedCacheGen);

    /// <summary>True when this build is resampling the retained bake rather than computing one.</summary>
    public static bool Resampling => _cacheMode;

    /// <summary>
    /// Arm resample-from-the-last-bake mode: <see cref="Sample"/> returns retained light instead of
    /// computing any. Used for every rebuild that is not an explicit rebake.
    /// </summary>
    public static Color Resample(NVec3 positionQuake, out NVec3 lightDir) =>
        SampleCached(positionQuake, out lightDir);

    public static void BeginCached()
    {
        // Deliberately does NOT release the indices: a background bake may be running and reading them.
        // Resample mode is a property of what the BUILDER does, not of what the worker is allowed to use.
        if (!BakeRunning)
        {
            _grid = null;
            _bounceGrid = null;
            _shadows = null;
        }
        _cacheMode = true;
    }

    // ---- the background bake ----------------------------------------------------------------------

    /// <summary>
    /// Vertices captured from a world build, waiting to be lit. Plain arrays of value types on purpose:
    /// the background bake must not touch a Godot object, and this is the whole interface between the two.
    /// </summary>
    public sealed class SampleSet
    {
        public SampleSet(int capacity)
        {
            Positions = new List<NVec3>(capacity);
            Normals = new List<NVec3>(capacity);
            Albedos = new List<Color>(capacity);
        }

        public List<NVec3> Positions { get; }

        /// <summary>Shading normals (phong-blended) — what N.L uses.</summary>
        public List<NVec3> Normals { get; }

        /// <summary>Geometric face normals — what ray origins and the dirt hemisphere use.</summary>
        public List<NVec3> GeoNormals { get; } = new();

        public List<Color> Albedos { get; }
        public int Count => Positions.Count;

        /// <summary>Quarter-unit positions already captured — see the dedupe note in <see cref="Capture"/>.</summary>
        public HashSet<(int, int, int)> Seen { get; } = new();

        /// <summary>Vertices offered to <see cref="Capture"/>, including the ones deduped away.</summary>
        public int Offered;
    }

    /// <summary>
    /// When set, a world build CAPTURES its vertices instead of lighting them, and fills their colours by
    /// resampling the retained bake. The capture then feeds <see cref="RunBackground"/>.
    /// </summary>
    public static bool Deferred { get; set; }

    /// <summary>The vertices captured by the last deferred build.</summary>
    public static SampleSet? Captured { get; private set; }

    private static Action<SampleSet>? _capture;

    /// <summary>Begin a capture for a build of roughly <paramref name="capacity"/> vertices.</summary>
    public static void BeginCapture(int capacity)
    {
        Captured = new SampleSet(capacity);
        _capture = null;
    }

    /// <summary>Leave the capture itself to the bake's worker: <paramref name="capture"/> calls
    /// <see cref="Capture"/> for every vertex of the finished build.</summary>
    public static void CaptureLater(Action<SampleSet> capture) => _capture = capture;

    /// <summary>Release any staged deferred capture buffers (e.g. when a staged world build is canceled before
    /// launching <see cref="RunBackground"/>) so large SampleSets and cell closures are not retained statically.</summary>
    public static void DiscardCapture()
    {
        Captured = null;
        _capture = null;
    }

    /// <summary>
    /// True while the world has no light of its own yet, because its first bake still runs. The world shader then
    /// shows plain textures at full light instead of black. It ends when that bake has been put on the world.
    /// </summary>
    public static bool WorldUnlit { get; private set; }

    /// <summary>A world was just built from the bake: note whether there was any light to build it with.</summary>
    public static void NoteWorldBuilt(bool baking) => WorldUnlit = baking && !CacheReady;

    /// <summary>Polled each frame: the finished bake is on the world, so its light may show.</summary>
    public static void UpdateWorldUnlit()
    {
        if (WorldUnlit && CacheReady && !BakeRunning && !BakeFinished && VmapMapBuilder.RecolorRemaining == 0)
            WorldUnlit = false;
    }

    /// <summary>Record one vertex for the background bake, with both of its normals.</summary>
    public static void Capture(SampleSet set, NVec3 position, NVec3 shadeNormal, NVec3 geoNormal, Color albedo)
    {
        set.Offered++;

        // DEDUPE, and it is nearly free information: a finished bake is read back out of a cache keyed
        // by quarter-unit POSITION (see CacheStore/ExactKey), so two captured vertices at the same point
        // can only ever yield one answer — but without this each was first traced against every light in
        // the map. The luxel clipper fans every grid piece independently, so a large face emits about six
        // copies of each of its grid corners. On stormkeep that was 163.6M shadow rays to compute a
        // result that a fraction of them determines.
        //
        // Coincident vertices with DIFFERENT normals (a wall meeting a floor) collapse to one sample,
        // which is what already happened: they both wrote the same cache key and the last one won. This
        // picks the first instead of the last — the same arbitrary choice, made once instead of twice.
        // Keying the cache by position AND normal would fix that properly; it is a separate change.
        if (!set.Seen.Add(ExactKey(position)))
            return;

        set.Positions.Add(position);
        set.Normals.Add(shadeNormal);
        set.GeoNormals.Add(geoNormal);
        set.Albedos.Add(albedo);
    }

    /// <summary>Vertices offered to the last capture, before dedupe (diagnostics).</summary>
    public static int CapturedOffered { get; private set; }

    /// <summary>Distinct samples the last capture kept (diagnostics).</summary>
    public static int CapturedUnique { get; private set; }

    /// <summary>Work units done so far (for the progress readout) — spans BOTH passes, not just direct.</summary>
    public static int Progress => Volatile.Read(ref _progress);

    /// <summary>Total work units for the running bake: samples x passes, so 100% means DONE, not half way.</summary>
    public static int ProgressTotal { get; private set; }

    /// <summary>What the bake is doing right now: "direct", "bounce", "finalize".</summary>
    public static string ProgressPhase => _phase;

    private static volatile string _phase = "";

    /// <summary>True while a background bake is running.</summary>
    public static bool BakeRunning => Volatile.Read(ref _activeWorkers) > 0;

    /// <summary>True once a background bake has finished and its result is waiting to be shown.</summary>
    public static bool BakeFinished => Volatile.Read(ref _finished) != 0;

    /// <summary>Atomic check under <see cref="_publishGate"/>: true while any background bake worker is active
    /// OR a completed bake result has not yet been acknowledged via <see cref="ClearFinished"/>. Eliminates the
    /// lock-free observation gap between decrementing <c>_activeWorkers</c> and publishing <c>_finished</c>.</summary>
    public static bool BakeBusy
    {
        get
        {
            lock (_publishGate)
                return Volatile.Read(ref _activeWorkers) > 0 || Volatile.Read(ref _finished) != 0;
        }
    }

    /// <summary>Acknowledge a finished bake (the caller is about to rebuild the world from it).</summary>
    public static void ClearFinished() => Volatile.Write(ref _finished, 0);

    private static int _progress;
    private static int _activeWorkers;
    private static int _bakeGen;
    private static int _finished;
    private static int _cancel;
    private static VmapLightmapAtlas? _finishedAtlas;

    /// <summary>
    /// Retrieve and clear the completed <see cref="VmapLightmapAtlas"/> produced by
    /// <see cref="RunBackgroundLightmapAtlas"/>, or null when the last finished bake was a vertex bake.
    /// </summary>
    public static VmapLightmapAtlas? TakeFinishedAtlas() => Interlocked.Exchange(ref _finishedAtlas, null);

    /// <summary>
    /// Bake a per-face <see cref="VmapLightmapAtlas"/> for <paramref name="doc"/> synchronously using the
    /// armed q3map2 light model (<see cref="Sample"/> direct + dirt + deluxemap, <see cref="SampleBounce"/>
    /// multi-bounce radiosity, and chart-local buried-luxel fill).
    /// </summary>
    public static VmapLightmapAtlas BakeLightmapAtlas(
        VmapDocument doc,
        VmapSurfaceOptions? options = null,
        float luxelSize = VmapLightmapAtlas.DefaultLuxelSize,
        int pageSize = VmapLightmapAtlas.DefaultPageSize,
        Func<string, Color>? albedoLookup = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VmapLightmapAtlas atlas = VmapLightmapAtlas.BuildCharts(doc, options, luxelSize, pageSize);
        if (atlas.IsEmpty)
            return atlas;

        Dictionary<(int BrushId, int FaceIndex), Color> chartAlbedos =
            ResolveChartAlbedos(doc, atlas, albedoLookup);
        float range = BakeAtlasCore(atlas, chartAlbedos, trackProgress: false, checkCancel: false);
        lock (_publishGate)
            EncodeRange = range;
        return atlas;
    }

    /// <summary>
    /// Populate a pre-built <see cref="VmapLightmapAtlas"/> off the main thread using the armed lights and
    /// occluder index, publishing progress through <see cref="Progress"/>/<see cref="ProgressTotal"/> and the
    /// finished atlas through <see cref="TakeFinishedAtlas"/>.
    /// </summary>
    public static async System.Threading.Tasks.Task RunBackgroundLightmapAtlas(
        VmapLightmapAtlas atlas,
        IReadOnlyDictionary<(int BrushId, int FaceIndex), Color>? chartAlbedos = null,
        Func<EditorShadowTrace>? buildShadows = null)
    {
        ArgumentNullException.ThrowIfNull(atlas);
        if (atlas.IsEmpty || _grid is null)
        {
            lock (_publishGate)
            {
                Interlocked.Exchange(ref _finishedAtlas, atlas);
                Volatile.Write(ref _finished, 1);
            }
            return;
        }

        int gen;
        lock (_publishGate)
        {
            gen = Interlocked.Increment(ref _bakeGen);
            _armed = false;     // the worker lights these; a world build meanwhile must not
            Interlocked.Increment(ref _activeWorkers);
            Volatile.Write(ref _progress, 0);
            Volatile.Write(ref _cancel, 0);
            Volatile.Write(ref _finished, 0);
            Interlocked.Exchange(ref _finishedAtlas, null);
        }

        VmapLightmapChart[] ordered = atlas.GetOrderedCharts();
        int totalLuxels = 0;
        for (int i = 0; i < ordered.Length; i++)
            totalLuxels += ordered[i].Width * ordered[i].Height;
        ProgressTotal = totalLuxels * (_bounceWanted ? 2 : 1);
        CapturedOffered = totalLuxels;
        CapturedUnique = totalLuxels;
        _phase = "direct";

        bool workerDecremented = false;
        try
        {
            float bakedRange = EncodeRange;
            await System.Threading.Tasks.Task.Run(() =>
            {
                if (buildShadows is not null && Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                    _shadows = buildShadows();
                if (Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                    bakedRange = BakeAtlasCore(atlas, chartAlbedos, trackProgress: true);
            }).ConfigureAwait(false);

            // Publish results BEFORE decrementing _activeWorkers and setting _finished inside _publishGate
            // so any observer seeing BakeRunning == false or BakeFinished == true already sees the published atlas.
            lock (_publishGate)
            {
                if (Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                {
                    EncodeRange = bakedRange;
                    Interlocked.Exchange(ref _finishedAtlas, atlas);
                    Interlocked.Decrement(ref _activeWorkers);
                    workerDecremented = true;
                    Volatile.Write(ref _finished, 1);
                }
                else
                {
                    Interlocked.Decrement(ref _activeWorkers);
                    workerDecremented = true;
                }
            }
        }
        finally
        {
            if (!workerDecremented)
                Interlocked.Decrement(ref _activeWorkers);
        }
    }

    private static Dictionary<(int BrushId, int FaceIndex), Color> ResolveChartAlbedos(
        VmapDocument doc, VmapLightmapAtlas atlas, Func<string, Color>? albedoLookup)
    {
        var result = new Dictionary<(int BrushId, int FaceIndex), Color>(atlas.Charts.Count);
        if (albedoLookup is null)
        {
            foreach ((int BrushId, int FaceIndex) key in atlas.Charts.Keys)
                result[key] = _greyAlbedo;
            return result;
        }

        var brushesById = new Dictionary<int, VmapBrush>(doc.Brushes.Count);
        for (int i = 0; i < doc.Brushes.Count; i++)
            brushesById[doc.Brushes[i].Id] = doc.Brushes[i];

        foreach ((int BrushId, int FaceIndex) key in atlas.Charts.Keys)
        {
            if (brushesById.TryGetValue(key.BrushId, out VmapBrush? brush)
                && key.FaceIndex >= 0
                && key.FaceIndex < brush.Faces.Count)
            {
                result[key] = albedoLookup(brush.Faces[key.FaceIndex].Material);
            }
            else
            {
                result[key] = _greyAlbedo;
            }
        }

        return result;
    }

    private static float BakeAtlasCore(
        VmapLightmapAtlas atlas,
        IReadOnlyDictionary<(int BrushId, int FaceIndex), Color>? chartAlbedos,
        bool trackProgress,
        bool checkCancel = true)
    {
        VmapLightmapChart[] ordered = atlas.GetOrderedCharts();
        if (ordered.Length == 0)
            return EncodeRange;

        var chartLights = new NVec3[ordered.Length][];
        var chartDeluxes = new NVec3[ordered.Length][];
        var chartDirts = new float[ordered.Length][];
        var chartBuried = new bool[ordered.Length][];
        float baseLuxelArea = MathF.Max(1e-4f, atlas.LuxelSize * atlas.LuxelSize);

        // Pass 1: Direct light + dirt + deluxemap + bounce gather across cores.
        _phase = "direct";
        RunBudgeted(ordered.Length, c =>
        {
            if (checkCancel && Volatile.Read(ref _cancel) != 0)
                return;

            VmapLightmapChart chart = ordered[c];
            int w = chart.Width;
            int h = chart.Height;
            int count = w * h;
            var lights = new NVec3[count];
            var deluxes = new NVec3[count];
            var dirts = new float[count];
            var buried = new bool[count];

            Color albedo = chartAlbedos is not null
                && chartAlbedos.TryGetValue((chart.BrushId, chart.FaceIndex), out Color resolved)
                ? resolved
                : _greyAlbedo;
            float bounceAreaScale = Math.Clamp(chart.LuxelArea / baseLuxelArea, 0.01f, 64f);

            for (int ly = 0; ly < h && (!checkCancel || Volatile.Read(ref _cancel) == 0); ly++)
            {
                int row = ly * w;
                for (int lx = 0; lx < w; lx++)
                {
                    NVec3 pos = chart.LuxelWorldPosition(lx, ly);
                    Color direct = SampleDirect(
                        pos, chart.Normal, chart.Normal, albedo,
                        out float dirt, out NVec3 ld, out bool isBuried, bounceAreaScale);
                    int idx = row + lx;
                    lights[idx] = new NVec3(direct.R, direct.G, direct.B);
                    deluxes[idx] = ld;
                    dirts[idx] = dirt;
                    buried[idx] = isBuried;
                }
            }

            chartLights[c] = lights;
            chartDeluxes[c] = deluxes;
            chartDirts[c] = dirts;
            chartBuried[c] = buried;

            if (trackProgress)
                Interlocked.Add(ref _progress, count);
        });

        if (checkCancel && Volatile.Read(ref _cancel) != 0)
            return EncodeRange;

        // Pass 2: Multi-bounce radiosity gather scaled by each luxel's dirt factor.
        _phase = "bounce";
        if (_bounceWanted && BuildBounceLights(atlas.LuxelSize) > 0)
        {
            RunBudgeted(ordered.Length, c =>
            {
                if (checkCancel && Volatile.Read(ref _cancel) != 0)
                    return;

                VmapLightmapChart chart = ordered[c];
                int w = chart.Width;
                int h = chart.Height;
                NVec3[] lights = chartLights[c];
                float[] dirts = chartDirts[c];

                for (int ly = 0; ly < h && (!checkCancel || Volatile.Read(ref _cancel) == 0); ly++)
                {
                    int row = ly * w;
                    for (int lx = 0; lx < w; lx++)
                    {
                        int idx = row + lx;
                        Color bounce = SampleBounce(chart.LuxelWorldPosition(lx, ly), chart.Normal);
                        float d = dirts[idx];
                        lights[idx] += new NVec3(bounce.R * d, bounce.G * d, bounce.B * d);
                    }
                }

                if (trackProgress)
                    Interlocked.Add(ref _progress, w * h);
            });
        }
        else if (trackProgress && _bounceWanted)
        {
            int total = 0;
            for (int i = 0; i < ordered.Length; i++)
                total += ordered[i].Width * ordered[i].Height;
            Interlocked.Add(ref _progress, total);
        }

        if (checkCancel && Volatile.Read(ref _cancel) != 0)
            return EncodeRange;

        // Pass 3: Chart-local buried/seam luxel repair (never crosses walls into neighboring faces).
        _phase = "finalize";
        int totalFilled = 0;
        NVec3[] nextLightsScratch = [];
        NVec3[] nextDeluxesScratch = [];
        bool[] nextBuriedScratch = [];
        for (int c = 0; c < ordered.Length; c++)
            totalFilled += FillBuriedChartLuxels(ordered[c], chartLights[c], chartDeluxes[c], chartBuried[c],
                ref nextLightsScratch, ref nextDeluxesScratch, ref nextBuriedScratch);
        FilledSamples = totalFilled;

        var lightDict = new Dictionary<(int BrushId, int FaceIndex), NVec3[]>(ordered.Length);
        var deluxeDict = new Dictionary<(int BrushId, int FaceIndex), NVec3[]>(ordered.Length);
        for (int c = 0; c < ordered.Length; c++)
        {
            (int, int) key = (ordered[c].BrushId, ordered[c].FaceIndex);
            lightDict[key] = chartLights[c];
            deluxeDict[key] = chartDeluxes[c];
        }

        atlas.EncodeSamples(lightDict, deluxeDict);
        return atlas.EncodeRange;
    }

    /// <summary>
    /// Iteratively replace buried (inside-solid) or isolated-black seam luxels on a single chart using
    /// 8-connected open lit neighbors on the SAME face chart so bilinear filtering near face edges never
    /// bleeds black seams while legitimately dark rooms remain dark.
    /// </summary>
    private static int FillBuriedChartLuxels(
        VmapLightmapChart chart, NVec3[] lights, NVec3[] deluxes, bool[] buried,
        ref NVec3[] nextLights, ref NVec3[] nextDeluxes, ref bool[] nextBuried)
    {
        int w = chart.Width;
        int h = chart.Height;
        int count = lights.Length;
        int filled = 0;
        if (nextLights.Length < count)
        {
            nextLights = new NVec3[count];
            nextDeluxes = new NVec3[count];
            nextBuried = new bool[count];
        }

        for (int pass = 0; pass < 4; pass++)
        {
            Array.Copy(lights, nextLights, count);
            Array.Copy(deluxes, nextDeluxes, count);
            Array.Copy(buried, nextBuried, count);
            int passFilled = 0;

            for (int ly = 0; ly < h; ly++)
            {
                for (int lx = 0; lx < w; lx++)
                {
                    int idx = ly * w + lx;
                    bool isBuried = buried[idx];
                    float luma = lights[idx].X + lights[idx].Y + lights[idx].Z;
                    if (!isBuried && luma > 1e-4f)
                        continue;

                    NVec3 sumL = NVec3.Zero;
                    NVec3 sumD = NVec3.Zero;
                    int openLit = 0;

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = ly + dy;
                        if (ny < 0 || ny >= h)
                            continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0)
                                continue;
                            int nx = lx + dx;
                            if (nx < 0 || nx >= w)
                                continue;
                            int nIdx = ny * w + nx;
                            if (buried[nIdx])
                                continue;
                            NVec3 nl = lights[nIdx];
                            if (nl.X + nl.Y + nl.Z <= 1e-4f)
                                continue;
                            sumL += nl;
                            sumD += deluxes[nIdx];
                            openLit++;
                        }
                    }

                    // Buried corner luxels accept >= 1 valid neighbor; unburied zero luxels need >= 3 neighbors.
                    if (openLit < (isBuried ? 1 : 3))
                        continue;

                    nextLights[idx] = sumL / openLit;
                    nextDeluxes[idx] = sumD.LengthSquared() > 1e-8f ? NVec3.Normalize(sumD) : chart.Normal;
                    nextBuried[idx] = false;
                    passFilled++;
                }
            }

            if (passFilled == 0)
                break;

            Array.Copy(nextLights, lights, count);
            Array.Copy(nextDeluxes, deluxes, count);
            Array.Copy(nextBuried, buried, count);
            filled += passFilled;
        }

        return filled;
    }

    /// <summary>
    /// Ask a running bake to stop and wait briefly for it to notice. The passes test the flag per sample, so
    /// this normally takes a few milliseconds.
    ///
    /// Shutdown is the reason this exists: the worker holds the light and occluder indices, and a process
    /// that tears the scene down while minutes of ray tracing are still in flight is a process that looks
    /// hung to whoever is closing it.
    /// </summary>
    public static void Cancel(bool wait = false)
    {
        lock (_publishGate)
        {
            Interlocked.Increment(ref _bakeGen);
            Volatile.Write(ref _cancel, 1);
            Volatile.Write(ref _finished, 0);
            Interlocked.Exchange(ref _finishedAtlas, null);
        }
        DiscardCapture();
        if (!wait || !BakeRunning)
            return;
        for (int i = 0; i < 100 && BakeRunning; i++)
            Thread.Sleep(10);
    }

    /// <summary>
    /// Light the captured vertices off the main thread, then publish the result into the retained bake.
    ///
    /// Why off-thread at all: a faithful bake is not fast — q3map2 spends minutes on this map, and it is a
    /// batch tool that nobody is looking at. Ours runs inside a live game, so the same work done on the main
    /// thread is an unresponsive window that looks exactly like a hang, which is precisely what it was.
    /// The editor keeps rendering the previous lighting while this runs.
    /// </summary>
    public static async System.Threading.Tasks.Task RunBackground(Func<EditorShadowTrace>? buildShadows = null)
    {
        SampleSet? set = Captured;
        Action<SampleSet>? capture = _capture;
        Captured = null;
        _capture = null;
        if (set is null || (set.Count == 0 && capture is null) || _grid is null)
        {
            lock (_publishGate)
                Volatile.Write(ref _finished, 1);
            return;
        }

        int gen;
        lock (_publishGate)
        {
            gen = Interlocked.Increment(ref _bakeGen);
            _armed = false;     // the worker lights these; a world build meanwhile must not
            Interlocked.Increment(ref _activeWorkers);
            Volatile.Write(ref _progress, 0);
            Volatile.Write(ref _cancel, 0);
            Volatile.Write(ref _finished, 0);
            Interlocked.Exchange(ref _finishedAtlas, null);
        }
        ProgressTotal = 0;
        _phase = "direct";

        bool workerDecremented = false;
        try
        {
            NVec3[] pos = [], nrm = [], geo = [];
            Color[] alb = [], result = [];
            float[] dirt = [];
            NVec3[] dirs = [];
            bool[] buried = [];

            await System.Threading.Tasks.Task.Run(() =>
            {
                if (buildShadows is not null && Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                    _shadows = buildShadows();
                if (Volatile.Read(ref _cancel) != 0 || Volatile.Read(ref _bakeGen) != gen)
                    return;
                capture?.Invoke(set);
                CapturedOffered = set.Offered;
                CapturedUnique = set.Count;
                // The bar covers EVERYTHING the worker does. Counting only the direct pass made it hit 100% and
                // then sit there through the whole bounce gather and finalize — a full bar that is still working
                // is indistinguishable from a hang, which is the exact confusion a progress bar exists to remove.
                ProgressTotal = set.Count * (_bounceWanted ? 2 : 1);

                pos = set.Positions.ToArray();
                nrm = set.Normals.ToArray();
                geo = set.GeoNormals.Count == set.Normals.Count ? set.GeoNormals.ToArray() : nrm;
                alb = set.Albedos.ToArray();
                result = new Color[pos.Length];
                dirt = new float[pos.Length];
                dirs = new NVec3[pos.Length];
                buried = new bool[pos.Length];
                set = null;     // copied; a large map's lists need not live as long as the bake

                // Direct + dirt, in chunks so the progress counter moves without an interlock per vertex.
                // RunBudgeted owns its threads: see its note for why Parallel.For could not hold the budget.
                RunBudgeted((pos.Length + ChunkSize - 1) / ChunkSize, chunk =>
                {
                    if (Volatile.Read(ref _cancel) != 0 || Volatile.Read(ref _bakeGen) != gen)
                        return;
                    int start = chunk * ChunkSize;
                    int end = Math.Min(start + ChunkSize, pos.Length);
                    for (int i = start; i < end && Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen; i++)
                    {
                        result[i] = SampleDirect(pos[i], nrm[i], geo[i], alb[i],
                            out float d, out NVec3 ld, out bool b);
                        dirt[i] = d;
                        dirs[i] = ld;
                        buried[i] = b;
                    }
                    Interlocked.Add(ref _progress, end - start);
                });

                _phase = "bounce";
                if (Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen && _bounceWanted && BuildBounceLights() > 0)
                {
                    RunBudgeted((pos.Length + ChunkSize - 1) / ChunkSize, chunk =>
                    {
                        if (Volatile.Read(ref _cancel) != 0 || Volatile.Read(ref _bakeGen) != gen)
                            return;
                        int start = chunk * ChunkSize;
                        int end = Math.Min(start + ChunkSize, pos.Length);
                        for (int i = start; i < end && Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen; i++)
                        {
                            Color bounce = SampleBounce(pos[i], nrm[i]);
                            Color c = result[i];
                            result[i] = new Color(
                                c.R + bounce.R * dirt[i],
                                c.G + bounce.G * dirt[i],
                                c.B + bounce.B * dirt[i]);
                        }
                        Interlocked.Add(ref _progress, end - start);
                    });
                }
                else if (_bounceWanted)
                {
                    Interlocked.Add(ref _progress, pos.Length);   // no emitters: the pass is instantly done
                }
            }).ConfigureAwait(false);

            // Publish only a COMPLETE, uncancelled bake atomically as an immutable snapshot so concurrent
            // ResampleColors() workers never observe a half-populated or concurrently-cleared dictionary.
            _phase = "finalize";
            BakeCacheSnapshot? snap = null;
            float bakedRange = EncodeRange;
            if (Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
            {
                FillBlackSamples(pos, result, buried);
                if (Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                {
                    bakedRange = MeasureEncodeRange(result);
                    var builtSnap = new BakeCacheSnapshot(pos.Length, pos.Length / 4 + 1);
                    for (int i = 0; i < pos.Length && Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen; i++)
                        builtSnap.Add(pos[i], result[i], dirs[i]);
                    if (Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                        snap = builtSnap;
                }
            }

            // Publish cache & generation BEFORE decrementing _activeWorkers and setting _finished inside _publishGate
            // so observers checking (BakeRunning || CacheGeneration != sampledGen) never observe a stale-gen gap,
            // and pollers seeing BakeFinished == true already see BakeRunning == false.
            lock (_publishGate)
            {
                if (snap is not null && Volatile.Read(ref _cancel) == 0 && Volatile.Read(ref _bakeGen) == gen)
                {
                    EncodeRange = bakedRange;
                    Volatile.Write(ref _publishedCache, snap);
                    Interlocked.Increment(ref _publishedCacheGen);
                    Interlocked.Decrement(ref _activeWorkers);
                    workerDecremented = true;
                    Volatile.Write(ref _finished, 1);
                }
                else
                {
                    Interlocked.Decrement(ref _activeWorkers);
                    workerDecremented = true;
                }
            }
        }
        finally
        {
            if (!workerDecremented)
                Interlocked.Decrement(ref _activeWorkers);
        }
    }

    /// <summary>Vertices per parallel work item — big enough to amortise the progress interlock.</summary>
    private const int ChunkSize = 2048;

    /// <summary>
    /// Share of the machine the bake may take, 0..1. 1 uses every core; 0 uses a single one. Below 0.5 the
    /// worker threads also drop to the lowest priority, on the reasoning that anyone asking for half their
    /// machine back wants the REST of it responsive, not merely less busy.
    ///
    /// A bake is the only thing here that can make a desktop unusable, and "how much of my computer does
    /// this get" is a decision that belongs to whoever is sitting at it.
    /// </summary>
    public static float CpuBudget
    {
        get => _cpuBudget;
        set => _cpuBudget = Math.Clamp(value, 0f, 1f);
    }

    private static float _cpuBudget = 0.75f;

    /// <summary>Worker count for the current budget: at least one, leaving headroom for Godot main/render/Vulkan
    /// threads whenever <see cref="CpuBudget"/> is below 100% so background bakes never hitch live frames.</summary>
    private static int BudgetThreads
    {
        get
        {
            int cores = System.Environment.ProcessorCount;
            int cap = _cpuBudget < 1f
                ? (cores >= 6 ? cores - 3 : (cores >= 4 ? cores - 2 : 1))
                : cores;
            return Math.Clamp((int)MathF.Round(cores * _cpuBudget), 1, Math.Max(1, cap));
        }
    }

    /// <summary>Priority for the current budget — Lowest whenever below 100% so background bakes yield cleanly to live rendering.</summary>
    private static ThreadPriority BudgetPriority =>
        _cpuBudget < 1f ? ThreadPriority.Lowest : ThreadPriority.BelowNormal;

    /// <summary>
    /// Run <paramref name="body"/> over <c>[0, count)</c> on DEDICATED threads, honouring the CPU budget in
    /// both width and priority.
    ///
    /// Not <c>Parallel.For</c>, which was the reason the budget did not work. Two problems with it here.
    /// Its <c>MaxDegreeOfParallelism</c> caps a single loop, so every parallel region has to remember to pass
    /// the options — three of the bake's five did not, and those ran at full machine width no matter what
    /// the budget said. And it runs on the THREAD POOL, where setting the priority of the borrowed thread
    /// both leaks that priority onto unrelated work and is undone whenever the pool hands the thread back;
    /// the pool also injects extra threads under load, defeating the cap it was given.
    ///
    /// Owning the threads makes the budget mean exactly what it says: this many, at this priority, and
    /// nothing else on the machine touched.
    /// </summary>
    public static void RunBudgeted(int count, Action<int> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (count <= 0)
            return;

        int threads = Math.Clamp(BudgetThreads, 1, count);
        ThreadPriority priority = BudgetPriority;
        int next = -1;
        Exception? failure = null;

        void Work()
        {
            bool prevLocal = t_useLocalBounce;
            t_useLocalBounce = true;
            if (!prevLocal)
            {
                t_localBounce?.Clear();
                t_localRays = 0;
            }
            try
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < count)
                    body(i);
            }
            catch (Exception ex)
            {
                // An unhandled exception on a bare Thread takes the PROCESS down; hold it and rethrow on
                // the caller, which is where a bake failure is already handled.
                Interlocked.CompareExchange(ref failure, ex, null);
            }
            finally
            {
                if (!prevLocal)
                {
                    t_useLocalBounce = false;
                    if (t_localRays != 0)
                    {
                        Interlocked.Add(ref RaysTraced, t_localRays);
                        t_localRays = 0;
                    }
                    if (t_localBounce is { Count: > 0 } local)
                    {
                        MergeLocalBounce(local);
                        local.Clear();
                    }
                }
            }
        }

        if (threads == 1)
        {
            Work();
        }
        else
        {
            var workers = new Thread[threads];
            for (int t = 0; t < threads; t++)
            {
                workers[t] = new Thread(Work)
                {
                    IsBackground = true,
                    Priority = priority,
                    Name = "editor-bake",
                };
                workers[t].Start();
            }
            foreach (Thread w in workers)
                w.Join();
        }

        if (failure is not null)
            throw new InvalidOperationException("baked lighting worker failed", failure);
    }

    /// <summary>Drop the retained bake atomically.</summary>
    public static void CacheReset()
    {
        lock (_publishGate)
        {
            Volatile.Write(ref _publishedCache, null);
            Interlocked.Increment(ref _publishedCacheGen);
            _stagingCache = null;
        }
    }

    /// <summary>Begin populating a new synchronous bake cache snapshot off the published slot.</summary>
    public static void CacheBeginBatch(int expectedSamples = 0)
    {
        _stagingCache = new BakeCacheSnapshot(expectedSamples, expectedSamples / 4 + 1);
    }

    /// <summary>Publish the staged synchronous bake cache snapshot atomically to all readers.</summary>
    public static void CacheCommitBatch()
    {
        lock (_publishGate)
        {
            BakeCacheSnapshot? staged = _stagingCache;
            _stagingCache = null;
            Volatile.Write(ref _publishedCache, staged is { Cells.Count: > 0 } ? staged : null);
            Interlocked.Increment(ref _publishedCacheGen);
        }
    }

    /// <summary>Retain one baked sample into the active batch (call <see cref="CacheBeginBatch"/> /
    /// <see cref="CacheCommitBatch"/> around bulk synchronous writes so readers see only complete snapshots).</summary>
    public static void CacheStore(NVec3 positionQuake, Color color, NVec3 lightDir = default)
    {
        if (_stagingCache is { } staging)
        {
            staging.Add(positionQuake, color, lightDir);
            return;
        }
        // Copy-on-write fallback for standalone single-sample callers so already-published snapshots remain
        // immutable for any concurrent ResampleColors() worker reading them without locks.
        lock (_publishGate)
        {
            BakeCacheSnapshot? prev = Volatile.Read(ref _publishedCache);
            var copy = prev is not null ? new BakeCacheSnapshot(prev) : new BakeCacheSnapshot();
            copy.Add(positionQuake, color, lightDir);
            Volatile.Write(ref _publishedCache, copy);
            Interlocked.Increment(ref _publishedCacheGen);
        }
    }

    private static (int, int, int) ExactKey(NVec3 p) => (
        (int)MathF.Round(p.X * 4f), (int)MathF.Round(p.Y * 4f), (int)MathF.Round(p.Z * 4f));

    /// <summary>
    /// Retained light at a position: its own cell, else the mean of whatever neighbours have samples.
    /// Geometry that did not exist at bake time therefore inherits its surroundings' lighting rather than
    /// rendering black or white — approximate on purpose, and the stale indicator says so.
    /// </summary>
    private static Color SampleCached(NVec3 position, out NVec3 lightDir)
    {
        lightDir = NVec3.Zero;
        BakeCacheSnapshot? snap = Volatile.Read(ref _publishedCache);
        if (snap is null)
            return Colors.Black;

        (int, int, int) exactKey = ExactKey(position);
        if (snap.Exact.TryGetValue(exactKey, out NVec3 exact))
        {
            snap.ExactDir.TryGetValue(exactKey, out lightDir);
            return new Color(exact.X, exact.Y, exact.Z);
        }

        int cx = (int)MathF.Floor(position.X / CacheCell);
        int cy = (int)MathF.Floor(position.Y / CacheCell);
        int cz = (int)MathF.Floor(position.Z / CacheCell);

        if (snap.Cells.TryGetValue((cx, cy, cz), out (NVec3 Sum, int Count) hit) && hit.Count > 0)
            return Col(hit.Sum / hit.Count);

        NVec3 sum = NVec3.Zero;
        int n = 0;
        for (int x = -1; x <= 1; x++)
        for (int y = -1; y <= 1; y++)
        for (int z = -1; z <= 1; z++)
            if (snap.Cells.TryGetValue((cx + x, cy + y, cz + z), out (NVec3 Sum, int Count) near) && near.Count > 0)
            {
                sum += near.Sum / near.Count;
                n++;
            }

        return n > 0 ? Col(sum / n) : Colors.Black;

        static Color Col(NVec3 v) => new(v.X, v.Y, v.Z);
    }

    private static Grid? _grid;
    private static Grid? _bounceGrid;
    private static EditorShadowTrace? _shadows;
    private static bool _bounceWanted;
    private static int _bounces = 8;
    /// <summary>How far the sun-visibility ray travels before the sample counts as outdoors, Quake units.</summary>
    private const float SunRayLength = 16384f;

    /// <summary>Arm a bake.</summary>
    /// <param name="lights">The fixtures to bake.</param>
    /// <param name="shadows">Occluder index for traced shadows, or null for the unshadowed bake.</param>
    /// <param name="bounce">Accumulate and re-emit indirect light (the second pass).</param>
    public static void Begin(IReadOnlyList<BakedLight> lights, EditorShadowTrace? shadows = null, bool bounce = true,
        int bounces = 8)
    {
        _cacheMode = false;
        _armed = true;
        _grid = new Grid(lights);
        _shadows = shadows;
        // bounces <= 0 means NO bounce at all, exactly like q3map2's -bounce 0 — the earlier clamp to a
        // minimum of 1 silently turned "cl_editor_bake_bounces 0" into one bounce, which is why toggling it
        // appeared to do nothing.
        _bounceWanted = bounce && bounces > 0;
        _bounces = Math.Clamp(bounces, 1, 16);
        _bounceGrid = null;
        lock (_bounceGate)
            _bounceAccum.Clear();
    }

    /// <summary>
    /// Stop lighting world builds from the bake and release every index. While a background bake still owns the
    /// indices only the first half happens. Leaving the bake armed then would make the next build trace the
    /// whole map on the main thread.
    /// </summary>
    public static void End()
    {
        _armed = false;
        _cacheMode = false;
        if (BakeRunning)
            return;     // the worker still owns these; the poll calls End() again once it finishes
        _grid = null;
        _bounceGrid = null;
        _shadows = null;
        lock (_bounceGate)
            _bounceAccum.Clear();
    }

    /// <summary>True when the builder should write baked vertex colours — computing them or resampling them.</summary>
    public static bool Active => _cacheMode || (_armed && _grid is { Lights.Count: > 0 });

    /// <summary>True when the armed bake wants the bounce pass. Never in resample mode: it is already in there.</summary>
    public static bool BounceActive => !_cacheMode && _armed && _grid is { Lights.Count: > 0 } && _bounceWanted;

    // ---- pass 1: direct ---------------------------------------------------------------------------

    /// <summary>
    /// Direct light arriving at <paramref name="position"/> on a surface facing <paramref name="normal"/>,
    /// as a colour to multiply the surface albedo by. Also feeds the bounce accumulator, so the second pass
    /// knows what this region received.
    /// </summary>
    public static Color Sample(NVec3 position, NVec3 normal) =>
        Sample(position, normal, _greyAlbedo, out _);

    private static readonly Color _greyAlbedo = new(0.45f, 0.45f, 0.45f);

    /// <param name="position">Sample position, Quake space.</param>
    /// <param name="normal">Surface normal.</param>
    /// <param name="albedo">
    /// Average colour of the surface's texture: what the BOUNCE from this sample carries. Light reflecting
    /// off a rust floor is rust — feeding grey here is why bounce light used to read cold.
    /// </param>
    /// <param name="dirt">
    /// The sample's openness, for the caller to apply to the bounce pass as well — computed once here
    /// because the rays are not free and both passes want the same answer.
    /// </param>
    public static Color Sample(NVec3 position, NVec3 normal, Color albedo, out float dirt) =>
        Sample(position, normal, normal, albedo, out dirt);

    /// <param name="shadeNormal">Normal for N.L — phong-blended across adjacent faces.</param>
    /// <param name="geoNormal">The face's true normal, for ray origins and the dirt hemisphere.</param>
    public static Color Sample(
        NVec3 position, NVec3 shadeNormal, NVec3 geoNormal, Color albedo, out float dirt)
    {
        dirt = 1f;
        if (_cacheMode)
            return SampleCached(position, out _);
        return SampleDirect(position, shadeNormal, geoNormal, albedo, out dirt, out _, out _);
    }

    /// <summary>
    /// Compute light at a sample, never resampling. The background worker uses this rather than
    /// <see cref="Sample"/> so that a main-thread rebuild flipping into resample mode mid-bake cannot
    /// silently turn the worker's own output into a copy of the bake it is replacing.
    /// </summary>
    private static Color SampleDirect(
        NVec3 position, NVec3 shadeNormal, NVec3 geoNormal, Color albedo,
        out float dirt, out NVec3 lightDir, out bool buried, float bounceAreaScale = 1f)
    {
        dirt = 1f;
        lightDir = shadeNormal;
        buried = false;
        if (_grid is not { } grid)
            return Colors.Black;

        // A sample buried inside a solid (overlapping trim, a seam) sees nothing real: its direct is zero
        // and its dirt is the floor value, but the UNSHADOWED bounce still reaches it — a small wrong value
        // that the black-fill cannot recognise. Flag it so the fill pass replaces it outright.
        buried = _shadows is { } sh && sh.IsInsideSolid(position + geoNormal * EditorShadowTrace.SurfaceBias);

        dirt = DirtFactor(position, geoNormal);
        Color direct = GatherDirect(grid, position, shadeNormal, geoNormal, out NVec3 dirSum);
        // Fall back to the surface normal where nothing lit this sample: a zero direction would make the
        // per-pixel term meaningless rather than merely neutral.
        lightDir = dirSum.LengthSquared() > 1e-8f ? NVec3.Normalize(dirSum) : shadeNormal;
        direct = new Color(direct.R * dirt, direct.G * dirt, direct.B * dirt);

        // The sun and the sky dome are ordinary baked lights now (q3map2 treats them as lights too), so
        // they are already in `direct` and therefore already feed the bounce. No special case needed.
        Color received = direct;

        if (_bounceWanted && !buried && (received.R > 0.001f || received.G > 0.001f || received.B > 0.001f))
            AccumulateBounce(position, shadeNormal, new Color(
                received.R * albedo.R * bounceAreaScale,
                received.G * albedo.G * bounceAreaScale,
                received.B * albedo.B * bounceAreaScale));

        return direct;
    }

    /// <param name="dirSum">
    /// Accumulated light DIRECTION, weighted by each light's contribution — q3map2's deluxemap. Normalised
    /// by the caller. This is what lets a per-pixel normal map react to baked light: irradiance alone says
    /// how much light arrived, never which way it came from, so every pixel of a face shades identically no
    /// matter what its normal map says.
    /// </param>
    private static Color GatherDirect(
        Grid grid, NVec3 position, NVec3 shadeNormal, NVec3 geoNormal, out NVec3 dirSum)
    {
        dirSum = NVec3.Zero;
        float r = 0f, g = 0f, b = 0f;

        // The area-light sample targets, allocated ONCE for the whole light loop below. A stackalloc inside
        // that loop is not released per iteration — the frame keeps growing until the method returns — so it
        // scales with the number of lights in the cell rather than staying constant. Hoisted out, it is four
        // vectors regardless, and the loop stops paying for the allocation per light as well.
        Span<NVec3> areaTargets = stackalloc NVec3[4];

        grid.Buckets.TryGetValue(Grid.Cell(position), out List<int>? local);
        int localCount = local?.Count ?? 0;
        int total = localCount + grid.Suns.Length;

        for (int n = 0; n < total; n++)
        {
            int i = n < localCount ? local![n] : grid.Suns[n - localCount];
            BakedLight l = grid.Lights[i];

            NVec3 dir;
            float dist, attenuation;
            if (l.Kind == BakedLightKind.Sun)
            {
                // A sun is infinitely distant: no falloff, and the "position" is meaningless. q3map2's
                // EMIT_SUN contributes photons * N.L to anything that can see the sky along its direction.
                dir = l.Direction;
                dist = SunRayLength;
                attenuation = 1f;
            }
            else
            {
                NVec3 delta = l.Position - position;
                float dist2 = delta.LengthSquared();
                if (dist2 >= l.Range * l.Range)
                    continue;

                dist = MathF.Sqrt(dist2);
                if (dist < 1e-3f)
                    continue;
                dir = delta / dist;

                // q3map2, light.c: add = ( photons / ( dist * dist ) ) * angle. Pure inverse-square, with
                // no window and no saturation — the curve IS the look of a Q3 light pool. The near clamp
                // only keeps a luxel that lands on top of an emitter from going singular.
                float d = MathF.Max(dist, NearClamp);
                attenuation = 1f / (d * d);

                if (l.Kind == BakedLightKind.Area)
                {
                    float emitCos = NVec3.Dot(l.Direction, -dir);
                    if (emitCos <= 0f)
                        continue;   // the receiver is behind the panel
                    attenuation *= emitCos;
                }
                else if (l.Kind == BakedLightKind.Spot)
                {
                    float cone = NVec3.Dot(-dir, l.Direction);
                    if (cone <= l.ConeCos)
                        continue;
                    // Soften the last few degrees so the cone edge is not a hard stamp.
                    attenuation *= Math.Clamp((cone - l.ConeCos) / MathF.Max(1e-4f, 1f - l.ConeCos) * 4f, 0f, 1f);
                }
            }

            float ndotl = NVec3.Dot(shadeNormal, dir);
            if (ndotl <= 0f)
                continue;   // the surface faces away; a bake has no reason to light its back

            // Occlusion LAST: every cheap rejection above spares a trace.
            float visibility = 1f;
            if (_shadows is { } shadows)
            {
                // Off the surface along its OWN plane's normal, not the shading normal.
                NVec3 from = position + geoNormal * EditorShadowTrace.SurfaceBias;
                if (l.Kind == BakedLightKind.Sun)
                {
                    if (t_useLocalBounce) t_localRays++; else System.Threading.Interlocked.Increment(ref RaysTraced);
                    if (shadows.IsOccluded(from, from + dir * SunRayLength))
                        continue;
                }
                else if (l.Radius <= 0f)
                {
                    // A true point: one ray, one answer. Hard shadows are what a point light casts.
                    if (t_useLocalBounce) t_localRays++; else System.Threading.Interlocked.Increment(ref RaysTraced);
                    if (shadows.IsOccluded(from, l.Position))
                        continue;
                }
                else
                {
                    // An AREA source: several rays across its extent, and visibility is the fraction that get
                    // through. One hard ray from an area light is not a simplification, it is wrong — it
                    // stamps a razor edge where reality has a penumbra, and on a vertex bake those edges land
                    // in arbitrary places (the reported "shadows feel inaccurate").
                    NVec3 side = NVec3.Normalize(MathF.Abs(dir.Z) < 0.9f
                        ? NVec3.Cross(dir, new NVec3(0f, 0f, 1f))
                        : NVec3.Cross(dir, new NVec3(1f, 0f, 0f)));
                    NVec3 up = NVec3.Cross(dir, side);
                    float spread = l.Radius;

                    int unoccluded = 0;
                    areaTargets[0] = l.Position + side * spread;
                    areaTargets[1] = l.Position - side * spread;
                    areaTargets[2] = l.Position + up * spread;
                    areaTargets[3] = l.Position - up * spread;
                    if (t_useLocalBounce) t_localRays += 4; else System.Threading.Interlocked.Add(ref RaysTraced, 4);
                    foreach (NVec3 t in areaTargets)
                    {
                        if (!shadows.IsOccluded(from, t))
                            unoccluded++;
                    }
                    if (unoccluded == 0)
                        continue;
                    visibility = unoccluded / 4f;
                }
            }

            float k = l.Photons * attenuation * ndotl * visibility;

            r += l.Color.R * k;
            g += l.Color.G * k;
            b += l.Color.B * k;

            // q3map2 accumulates the deluxe direction WITHOUT the N.L term (light.c: addDeluxe is
            // photons/d^2, and only gains `angle` when angledDeluxe is set, which is not the default).
            // That distinction matters more than it looks: weighting by N.L pulls the averaged direction
            // toward the surface normal, and the cosine is flattest exactly there — so a normal map barely
            // moves the result. Weighted by arriving ENERGY, the direction keeps pointing at the light.
            float deluxeWeight = l.Photons * attenuation * visibility
                * (l.Color.R + l.Color.G + l.Color.B);
            dirSum += dir * deluxeWeight;
        }

        return new Color(r, g, b);
    }

    // ---- pass 2: bounce ---------------------------------------------------------------------------

    private struct BounceAccum
    {
        public float R, G, B;
        public NVec3 PosW;
        public NVec3 NormW;
        public float W;
    }

    private static readonly object _bounceGate = new();
    private static readonly Dictionary<(int, int, int), BounceAccum> _bounceAccum = new();
    [ThreadStatic] private static Dictionary<(int, int, int), BounceAccum>? t_localBounce;
    [ThreadStatic] private static bool t_useLocalBounce;
    [ThreadStatic] private static long t_localRays;

    private static void MergeLocalBounce(Dictionary<(int, int, int), BounceAccum> local)
    {
        lock (_bounceGate)
        {
            foreach (KeyValuePair<(int, int, int), BounceAccum> kv in local)
            {
                ref BounceAccum dst = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_bounceAccum, kv.Key, out _);
                BounceAccum src = kv.Value;
                dst.R += src.R; dst.G += src.G; dst.B += src.B;
                dst.PosW += src.PosW;
                dst.NormW += src.NormW;
                dst.W += src.W;
            }
        }
    }

    /// <summary>
    /// Record light RECEIVED at a sample, so the region can re-emit it. The sum over a cell weights by lit
    /// AREA — what radiosity wants — but only because samples are one-per-luxel-position; see
    /// <see cref="BuildBounceLights"/> for the area conversion that makes that true independent of density.
    /// Zero per-sample allocations: parallel workers accumulate into a thread-local dictionary merged once on
    /// thread exit, eliminating the closure/delegate/ConcurrentDictionary GC storm during editor light bakes.
    /// </summary>
    private static void AccumulateBounce(NVec3 position, NVec3 normal, Color direct)
    {
        var key = ((int)MathF.Floor(position.X / BounceCell),
                   (int)MathF.Floor(position.Y / BounceCell),
                   (int)MathF.Floor(position.Z / BounceCell));
        float luma = direct.R + direct.G + direct.B;

        if (t_useLocalBounce)
        {
            Dictionary<(int, int, int), BounceAccum> local = t_localBounce ??= new Dictionary<(int, int, int), BounceAccum>(512);
            ref BounceAccum acc = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(local, key, out _);
            acc.R += direct.R; acc.G += direct.G; acc.B += direct.B;
            acc.PosW += position * luma;
            acc.NormW += normal * luma;
            acc.W += luma;
            return;
        }

        lock (_bounceGate)
        {
            ref BounceAccum acc = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_bounceAccum, key, out _);
            acc.R += direct.R; acc.G += direct.G; acc.B += direct.B;
            acc.PosW += position * luma;
            acc.NormW += normal * luma;
            acc.W += luma;
        }
    }

    /// <summary>
    /// Turn the accumulated received light into virtual emitters — radiosity's shoot step, run once between
    /// the two passes. Emitters sit just off their region's average surface, tinted by what arrived there,
    /// scaled by <see cref="BounceAlbedo"/>.
    /// </summary>
    public static int BuildBounceLights() => BuildBounceLights(0f);

    /// <summary>
    /// Turn the accumulated received light into virtual emitters, optionally overriding the nominal luxel
    /// spacing used to convert sample sums to world surface area (used by lightmap-atlas bakes).
    /// </summary>
    public static int BuildBounceLights(float sampleSpacingOverride)
    {
        if (!_bounceWanted)
        {
            _bounceGrid = null;
            return 0;
        }

        float spacing = sampleSpacingOverride > 0f ? sampleSpacingOverride : SampleSpacing;
        List<NVec3> pos;
        List<NVec3> nrm;
        List<NVec3> col;   // rgb energy, unnormalised
        lock (_bounceGate)
        {
            if (_bounceAccum.Count == 0)
            {
                _bounceGrid = null;
                return 0;
            }
            pos = new List<NVec3>(_bounceAccum.Count);
            nrm = new List<NVec3>(_bounceAccum.Count);
            col = new List<NVec3>(_bounceAccum.Count);
            foreach (BounceAccum acc in _bounceAccum.Values)
            {
                if (acc.W <= 1e-3f)
                    continue;
                NVec3 p2 = acc.PosW / acc.W;
                NVec3 n2 = acc.NormW.LengthSquared() > 1e-6f ? NVec3.Normalize(acc.NormW) : new NVec3(0f, 0f, 1f);
                pos.Add(p2 + n2 * 24f);
                nrm.Add(n2);
                col.Add(new NVec3(acc.R, acc.G, acc.B) * (BounceEmitterScale * spacing * spacing));
            }
        }

        // Bounces 2..N as EMITTER-TO-EMITTER radiosity. Iterating at the patch level is what makes "8
        // bounces like the map's own compile" affordable: each pass is a few hundred squared cheap pairs,
        // instead of re-gathering over every baked vertex. Energy decays by the albedo each pass, so the
        // series converges the same way q3map2's does.
        int passes = _bounces - 1;
        var add = new NVec3[pos.Count];
        for (int pass = 0; pass < passes; pass++)
        {
            Array.Clear(add);
            for (int i = 0; i < pos.Count; i++)
            {
                for (int j = 0; j < pos.Count; j++)
                {
                    if (i == j)
                        continue;
                    NVec3 delta = pos[i] - pos[j];
                    float dist2 = delta.LengthSquared();
                    if (dist2 >= BounceRange * BounceRange || dist2 < 1f)
                        continue;
                    float dist = MathF.Sqrt(dist2);
                    NVec3 dir = delta / dist;
                    float give = NVec3.Dot(nrm[j], dir);        // emitter j radiates forward
                    float take = -NVec3.Dot(nrm[i], dir);       // receiver i faces it
                    if (give <= 0f || take <= 0f)
                        continue;
                    float falloff = 1f / (1f + dist2 / (288f * 288f));
                    float window = 1f - dist / BounceRange;
                    add[i] += col[j] * (give * take * falloff * window * window * BounceAlbedo);
                }
            }
            for (int i = 0; i < pos.Count; i++)
                col[i] += add[i];
        }

        var emitters = new List<BakedLight>(pos.Count);
        for (int i = 0; i < pos.Count; i++)
        {
            float sum = col[i].X + col[i].Y + col[i].Z;
            if (sum < 1e-4f)
                continue;
            var tint = new Color(col[i].X / sum, col[i].Y / sum, col[i].Z / sum);
            // NO fixed ceiling. This was clamped to 16 when the bake ran in a renderer's energy units; in
            // q3map2 photons a lit surface accumulates hundreds to thousands, so every emitter in the map
            // pinned to the same value and the bounce stopped carrying any relation to how bright its source
            // was. A lava pool then threw exactly as much indirect light as a dim corner — the wall beside
            // it lit red by DIRECT light while the floor, which can only be reached indirectly, stayed dark.
            float energy = sum;
            emitters.Add(new BakedLight(pos[i], tint, energy, BounceRange));
        }

        _bounceGrid = emitters.Count > 0 ? new Grid(emitters) : null;
        return emitters.Count;
    }

    /// <summary>
    /// Indirect light at a sample: the gather over the virtual emitters. UNSHADOWED by design — bounce is
    /// low-frequency fill, and tracing it would double the bake for detail nobody can see. The facing test
    /// still applies, so bounce does not leak onto surfaces pointing away from the region that emits it.
    /// </summary>
    public static Color SampleBounce(NVec3 position, NVec3 normal)
    {
        if (_bounceGrid is not { } grid)
            return Colors.Black;

        if (!grid.Buckets.TryGetValue(Grid.Cell(position), out List<int>? candidates))
            return Colors.Black;

        float r = 0f, g = 0f, b = 0f;
        foreach (int i in candidates)
        {
            BakedLight l = grid.Lights[i];
            NVec3 delta = l.Position - position;
            float dist2 = delta.LengthSquared();
            if (dist2 >= l.Range * l.Range)
                continue;

            float dist = MathF.Sqrt(dist2);
            if (dist < 1e-3f)
                continue;

            float ndotl = NVec3.Dot(normal, delta / dist);
            if (ndotl <= 0f)
                continue;

            float falloff = 1f / (1f + dist * dist / (320f * 320f));
            float window = 1f - dist / l.Range;
            float k = l.Photons * ndotl * falloff * window * window;

            r += l.Color.R * k;
            g += l.Color.G * k;
            b += l.Color.B * k;
        }

        return new Color(r, g, b);
    }
}
