using System.Collections.Concurrent;
using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Per-point procedural anatomizer measurements evaluated by <see cref="DecorFieldSampler"/> (backlog D2,
/// design doc §4 &amp; §6).
/// </summary>
public readonly record struct DecorFieldSample(
    float Enclosure,
    float SkyExposure,
    float FloorHeight,
    float TrafficWear,
    float Dampness);

/// <summary>
/// Pure Godot-free, 100% deterministic anatomizer spatial field sampler and 4-channel RGBA weathering/overgrowth
/// blend-mask generator (backlog D2, design doc §4 &amp; §6, overhaul plan §11.5).
///
/// <para>Fields evaluated in world space (Quake Z-up units):</para>
/// <list type="bullet">
///   <item><see cref="DecorFieldSample.Enclosure"/> (<c>0..1</c>): short-range hemisphere occlusion probing corners,
///     alcoves, and wall-floor crevices (drives crevice <c>Grime</c> and <c>Dirt</c>).</item>
///   <item><see cref="DecorFieldSample.SkyExposure"/> (<c>0..1</c>): upward hemisphere sky visibility + window
///     proximity (drives <c>Moss</c>, <c>Vines</c>, <c>Frost</c>, and rain streaks).</item>
///   <item><see cref="DecorFieldSample.FloorHeight"/> (units): vertical distance above nearest walkable floor
///     (drives lower-wall <c>Dirt</c>/<c>Damp</c> below 48u, upper-wall <c>Soot</c>, and hanging <c>Vines</c> above 96u).</item>
///   <item><see cref="DecorFieldSample.TrafficWear"/> (<c>0..1</c>): proximity to doorways, spawns, jump pads,
///     item pickups, stairs, and corridor centrelines (drives scuffed floors and worn stair treads).</item>
///   <item><see cref="DecorFieldSample.Dampness"/> (<c>0..1</c>): proximity to liquid volumes, lower enclosed corners,
///     and sky-exposed recesses (drives dark damp stains and moss).</item>
/// </list>
/// </summary>
public sealed partial class DecorFieldSampler
{
    public const float MaxEnclosureRange = 96f;
    public const float MaxSkyTraceRange = 8192f;
    public const float MaxFloorTraceRange = 2048f;

    private const float SpatialCellSize = 128f;
    private const int ContentsSolid = 0x00000001;
    private const int ContentsLava = 0x00000008;
    private const int ContentsSlime = 0x00000010;
    private const int ContentsWater = 0x00000020;
    private const int ContentsTranslucent = 0x20000000;
    private const int SurfaceSky = VmapGeometryBuilder.SurfaceSky;

    private sealed class TraceSolid
    {
        public VmapPlane[] Planes = Array.Empty<VmapPlane>();
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public bool IsSky;
        public bool IsGlass;
        /// <summary>One facet of a curved mesh.</summary>
        public bool IsCurve;
        /// <summary>Uneven ground, which no straight moulding can follow.</summary>
        public bool IsRough;
    }

    private readonly record struct TrafficAnchor(Vector3 Pos, float Radius, float Weight);
    private readonly record struct CorridorSegment(Vector3 A, Vector3 B, float HalfWidth);

    private readonly InterpretedMap _map;
    internal readonly Dictionary<int, VmapBrush> Brushes;
    internal readonly Dictionary<int, VmapPatch> Patches;
    // Geometry probes do not depend on variant, seed or dials. Reuse them during slider edits.
    private readonly ConcurrentDictionary<(Vector3, Vector3), DecorFieldSample> _samples = new();
    private int _sampleCount;
    private readonly List<TraceSolid> _solids = new();
    private readonly Dictionary<(int X, int Y, int Z), List<int>> _grid = new();
    // The same cells in one block, and the boxes of the solids side by side, since rays spend their time on these two.
    private List<int>?[] _cells = [];
    private (int X, int Y, int Z) _cellMin, _cellCount;
    private (Vector3 Lo, Vector3 Hi)[] _boxes = [];
    // The last ray that tried each solid. A long wall lies in many cells and is tested once.
    [ThreadStatic] private static (DecorFieldSampler? Owner, int[] Tried, int Ray) _mail;
    private readonly List<(Vector3 Min, Vector3 Max)> _liquidBoxes = new();
    private readonly List<(Vector3 Min, Vector3 Max)> _windowBoxes = new();
    private readonly List<TrafficAnchor> _trafficAnchors = new();
    private readonly List<CorridorSegment> _corridors = new();
    private readonly Vector3 _worldMin;
    private readonly Vector3 _worldMax;

    // 16 deterministic hemisphere rays in local tangent frame (T, B, N):
    // 8 low-angle crevice rays (~22 deg off surface) weighted 1.25 + 8 mid-angle rays (~55 deg) weighted 0.75.
    private static readonly (Vector3 LocalDir, float Weight)[] EnclosureRays = BuildEnclosureRays();
    private static readonly float EnclosureWeightSum = ComputeEnclosureWeightSum();

    // 9 deterministic upward hemisphere sky rays (straight up + 4 at 28 deg + 4 at 54 deg).
    private static readonly (Vector3 WorldDir, float Weight)[] SkyRays = BuildSkyRays();

    public DecorFieldSampler(VmapDocument doc, InterpretedMap? interpreted = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        _map = interpreted ?? MapInterpreter.Interpret(doc);
        _routeWorld = new(() => new(VortexArena.Engine.Collision.VmapCollisionBuilder.BuildStaticWorld(doc)));
        Brushes = DecorSurfaceSkinBuilder.IndexBrushes(doc);
        Patches = doc.Patches.ToDictionary(p => p.Id);

        BuildSolidAccelerator(doc, out _worldMin, out _worldMax);
        PackCells();
        BuildTrafficAndWindowContext();
    }

    /// <summary>The interpreted map backing this sampler.</summary>
    public InterpretedMap Map => _map;

    /// <summary>
    /// Evaluate all five deterministic anatomizer fields at <paramref name="worldPos"/> on a surface with outward
    /// normal <paramref name="surfaceNormal"/> (Quake Z-up space).
    /// </summary>
    public DecorFieldSample Sample(Vector3 worldPos, Vector3 surfaceNormal)
    {
        Vector3 n = surfaceNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(surfaceNormal) : Vector3.UnitZ;
        if (_samples.TryGetValue((worldPos, n), out var cached)) return cached;
        Vector3 origin = worldPos + n * 1.75f;

        float enclosure = SampleEnclosure(origin, n);
        float skyExposure = SampleSkyExposure(origin, n, worldPos);
        float floorHeight = SampleFloorHeight(origin, worldPos, n);
        float trafficWear = SampleTrafficWear(worldPos, n, floorHeight);
        float dampness = SampleDampness(worldPos, n, enclosure, skyExposure, floorHeight);

        var sample = new DecorFieldSample(
            Enclosure: Math.Clamp(enclosure, 0f, 1f),
            SkyExposure: Math.Clamp(skyExposure, 0f, 1f),
            FloorHeight: MathF.Max(0f, floorHeight),
            TrafficWear: Math.Clamp(trafficWear, 0f, 1f),
            Dampness: Math.Clamp(dampness, 0f, 1f));
        if (Volatile.Read(ref _sampleCount) < 262144 && _samples.TryAdd((worldPos, n), sample)) Interlocked.Increment(ref _sampleCount);
        return sample;
    }

    // =============================================================================================
    //  Individual Field Evaluators
    // =============================================================================================

    private float SampleEnclosure(Vector3 origin, Vector3 normal)
    {
        if (_solids.Count == 0)
            return 0f;

        BuildTangentFrame(normal, out Vector3 tangent, out Vector3 bitangent);
        float accum = 0f;

        for (int i = 0; i < EnclosureRays.Length; i++)
        {
            (Vector3 ld, float w) = EnclosureRays[i];
            Vector3 dir = Vector3.Normalize(tangent * ld.X + bitangent * ld.Y + normal * ld.Z);
            if (TraceRay(origin, dir, MaxEnclosureRange, out float hitDist, out bool hitSky, out bool hitGlass)
                && !hitSky)
            {
                float prox = 1f - Math.Clamp(hitDist / MaxEnclosureRange, 0f, 1f);
                // Smooth quadratic ramp boosts tight crevices & wall-floor corners cleanly.
                float occ = prox * (0.55f + 0.45f * prox);
                if (hitGlass)
                    occ *= 0.45f;
                accum += occ * w;
            }
        }

        return Math.Clamp(accum / EnclosureWeightSum, 0f, 1f);
    }

    private float SampleSkyExposure(Vector3 origin, Vector3 normal, Vector3 rawPos)
    {
        // Downward-facing ceilings receive almost no direct sky except weak window bounce.
        float totalW = 0f;
        float skyAccum = 0f;

        for (int i = 0; i < SkyRays.Length; i++)
        {
            (Vector3 dir, float w) = SkyRays[i];
            if (Vector3.Dot(dir, normal) < -0.15f)
                continue;

            totalW += w;
            if (!TraceRay(origin, dir, MaxSkyTraceRange, out float hitDist, out bool hitSky, out bool hitGlass))
            {
                // Escaped map bounds into open sky.
                skyAccum += w;
            }
            else if (hitSky)
            {
                skyAccum += w;
            }
            else if (hitGlass)
            {
                // Trace past the glass pane to verify open sky beyond.
                Vector3 past = origin + dir * (hitDist + 16f);
                if (!TraceRay(past, dir, MaxSkyTraceRange, out _, out bool sky2, out _) || sky2)
                    skyAccum += w * 0.65f;
            }
        }

        float directSky = totalW > 1e-4f ? skyAccum / totalW : 0f;

        // Soft proximity bleed near recognised windows.
        float windowBleed = 0f;
        const float windowRadius = 128f;
        for (int i = 0; i < _windowBoxes.Count; i++)
        {
            (Vector3 lo, Vector3 hi) = _windowBoxes[i];
            Vector3 clamped = Vector3.Clamp(rawPos, lo, hi);
            float dist = Vector3.Distance(rawPos, clamped);
            if (dist < windowRadius)
            {
                float f = SmoothFalloff(dist, windowRadius) * 0.40f;
                if (f > windowBleed)
                    windowBleed = f;
            }
        }

        return Math.Clamp(MathF.Max(directSky, directSky * 0.85f + windowBleed), 0f, 1f);
    }

    internal bool BlocksLight(Vector3 origin, Vector3 direction, float distance)
        => TraceRay(origin, direction, distance - 0.5f, out _, out _, out _, skipGlass: true);

    /// <summary>
    /// One can see the face here from a room. The hollow under a stair and the gap behind a panel hold air too, but no room
    /// opens on them.
    /// </summary>
    internal bool FacesRoom(Vector3 p, Vector3 normal)
    {
        if (_map.Voxels.PlayableCellCount == 0) return true;
        var start = p + normal * 1.5f;
        if (Occupied(start)) return false;
        var side = Vector3.Normalize(MathF.Abs(normal.Z) > .7f ? Vector3.Cross(normal, Vector3.UnitX) : Vector3.Cross(normal, Vector3.UnitZ));
        var up = Vector3.Cross(side, normal);
        if (up.Z < 0) up = -up;
        return Reaches(normal, 96) || Reaches(normal + up, 512) || Reaches(normal - up, 512) || Reaches(normal, 512)
            || Reaches(normal + side, 512) || Reaches(normal - side, 512) || Reaches(normal + up * 2, 512);

        bool Reaches(Vector3 way, float far)
        {
            way = Vector3.Normalize(way);
            if (TraceRay(start, way, far, out float free, out _, out _)) far = free;
            for (float d = 8; d < far; d += 16)
                if (_map.Voxels.TryGetCell(start + way * d, out var cell) && cell.RoomId > 0) return true;
            return false;
        }
    }

    internal bool TryRoomSightline(Vector3 eye, Vector3 direction, out Vector3 target)
    {
        target = default;
        if (!TraceRay(eye, direction, 1100, out float distance, out bool sky, out _)
            || sky || distance < 90) return false;
        target = eye + direction * (distance - 4);
        return true;
    }

    internal bool TryCameraEye(Vector3 probe, out Vector3 eye)
    {
        eye = default;
        if (!TraceRay(probe, -Vector3.UnitZ, 196, out float distance, out bool sky, out bool glass)
            || sky || glass || distance < 1) return false;
        eye = probe + Vector3.UnitZ * (46 - distance);
        return !TraceRay(eye, -Vector3.UnitZ, 45, out _, out _, out _);
    }

    internal bool ClearCamera(Vector3 eye, Vector3 direction, float length)
    {
        if (TraceRay(eye, direction, length, out _, out _, out _)) return false;
        foreach (var axis in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ })
            if (TraceRay(eye, axis, 18, out _, out _, out _)) return false;
        return true;
    }

    internal bool ClearDrop(Vector3 p, float distance)
        => !TraceRay(p, -Vector3.UnitZ, distance, out _, out _, out _);

    internal bool HasTread(Vector3 p, float tolerance)
        => TraceRay(p + Vector3.UnitZ * tolerance, -Vector3.UnitZ, 2 * tolerance,
            out float distance, out bool sky, out bool glass) && distance > 0 && !sky && !glass;

    // Trace back from the open side. A point inside another solid hits at distance zero. The surface may stand up to
    // `sink` units in front of the point.
    internal bool HasBacking(Vector3 p, Vector3 n, float offset = 3f, float sink = 1f)
        => TraceRay(p + n * offset, -n, offset + 1, out float distance, out bool sky, out bool glass)
            && distance >= offset - sink && !sky && !glass;

    private float SampleFloorHeight(Vector3 origin, Vector3 rawPos, Vector3 normal)
    {
        // A point lying directly on a walkable floor/slope/step has floor height 0.
        if (normal.Z >= MapInterpreter.MinWalkableNormalZ)
            return 0f;

        // Cast straight down from the room-offset sample origin to find the nearest walkable solid below.
        if (TraceRay(origin, -Vector3.UnitZ, MaxFloorTraceRange, out float hitDist, out bool hitSky, out _)
            && !hitSky)
        {
            // Adjust for the tiny normal.Z offset introduced by origin = rawPos + normal * 1.75.
            float corrected = hitDist - normal.Z * 1.75f;
            return MathF.Max(0f, corrected);
        }

        // Fallback to voxel grid floor height or room floor Z.
        if (_map.Voxels.TryGetCell(origin, out PlayableAirCell cell))
            return MathF.Max(0f, cell.FloorHeight);

        InterpretedRoom? room = _map.FindRoomAt(origin);
        if (room is not null)
            return MathF.Max(0f, rawPos.Z - room.FloorZ);

        return 0f;
    }

    private float SampleTrafficWear(Vector3 worldPos, Vector3 normal, float floorHeight)
    {
        // Ceilings receive minimal traffic wear; lower walls receive shoulder/hand scuff; floors/stairs receive full wear.
        float surfaceFactor;
        if (normal.Z >= MapInterpreter.MinWalkableNormalZ)
            surfaceFactor = 1.0f;
        else if (normal.Z > -0.5f)
            surfaceFactor = floorHeight <= 72f ? 0.50f * (1f - floorHeight / 96f) : 0.05f;
        else
            surfaceFactor = 0.04f;

        if (surfaceFactor <= 0.01f)
            return 0f;

        float combined = 0f;
        for (int i = 0; i < _trafficAnchors.Count; i++)
        {
            TrafficAnchor a = _trafficAnchors[i];
            // Weight vertical separation strongly so anchors on another story don't bleed through floors.
            Vector3 d = worldPos - a.Pos;
            float dist = MathF.Sqrt(d.X * d.X + d.Y * d.Y + (d.Z * 1.6f) * (d.Z * 1.6f));
            if (dist >= a.Radius)
                continue;
            float contrib = SmoothFalloff(dist, a.Radius) * a.Weight;
            combined = 1f - (1f - combined) * (1f - contrib);
        }

        for (int i = 0; i < _corridors.Count; i++)
        {
            CorridorSegment seg = _corridors[i];
            float dist = DistanceToSegmentXY(worldPos, seg.A, seg.B, out float dz);
            if (dz > 96f || dist >= seg.HalfWidth)
                continue;
            float contrib = SmoothFalloff(dist, seg.HalfWidth) * 0.72f;
            combined = 1f - (1f - combined) * (1f - contrib);
        }

        return Math.Clamp(combined * surfaceFactor, 0f, 1f);
    }

    private float SampleDampness(
        Vector3 worldPos,
        Vector3 normal,
        float enclosure,
        float skyExposure,
        float floorHeight)
    {
        // 1. Proximity to water / slime volumes.
        float liquidDamp = 0f;
        const float liquidRadius = 192f;
        for (int i = 0; i < _liquidBoxes.Count; i++)
        {
            (Vector3 lo, Vector3 hi) = _liquidBoxes[i];
            Vector3 clamped = Vector3.Clamp(worldPos, lo, hi);
            float dist = Vector3.Distance(worldPos, clamped);
            if (dist < liquidRadius)
            {
                float f = SmoothFalloff(dist, liquidRadius);
                if (f > liquidDamp)
                    liquidDamp = f;
            }
        }

        // 2. Low-corner condensation (enclosed lower walls and floor crevices).
        float lowFactor = Math.Clamp(1f - floorHeight / 64f, 0f, 1f);
        float cornerDamp = enclosure * lowFactor * 0.65f;

        // 3. Sky-exposed rain collection in recesses and upward-facing surfaces.
        float upBias = Math.Clamp(normal.Z, 0f, 1f);
        float rainDamp = skyExposure * (0.35f * enclosure + 0.30f * upBias);

        float damp = 1f - (1f - liquidDamp) * (1f - cornerDamp) * (1f - rainDamp);
        return Math.Clamp(damp, 0f, 1f);
    }

    // =============================================================================================
    //  4-Channel Deterministic Face Blend-Mask Generation
    // =============================================================================================

    /// <summary>
    /// Deterministically generate a 4-channel RGBA8 weathering/overgrowth blend mask for one brush face:
    /// <list type="bullet">
    ///   <item><c>R</c>: Dirt / Grime / Soot</item>
    ///   <item><c>G</c>: Wear / Rust</item>
    ///   <item><c>B</c>: Damp / Frost</item>
    ///   <item><c>A</c>: Moss / Vines / Greenery</item>
    /// </list>
    /// Returns a row-major RGBA8 buffer of length <c>resolution * resolution * 4</c>.
    /// </summary>
    public static byte[] GenerateFaceBlendMask(
        InterpretedMap map,
        DecorFieldSampler fields,
        VmapBrush brush,
        int faceIndex,
        DecorThemePack theme,
        DecorVariantSpec? variant,
        float wearDial,
        float greeneryDial,
        int resolution = 16,
        int seed = 1,
        DecorMaskFrame? frame = null)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(brush);
        ArgumentNullException.ThrowIfNull(theme);

        int res = Math.Clamp(resolution, 2, 256);
        var texels = new byte[res * res * 4];

        if (faceIndex < 0 || faceIndex >= brush.Faces.Count)
            return texels;

        if (!TryComputeFacePlanarFrame(brush, faceIndex, out Vector3 normal, out Vector3 axisU, out Vector3 axisV,
                out float uMin, out float uMax, out float vMin, out float vMax, out float planeDist))
            return texels;

        if (frame != null)
        {
            // A merged run uses ONE world-aligned frame including all constituent brush faces.
            foreach (Vector3[] poly in frame.Run.Polygons)
            foreach (Vector3 v in poly)
            {
                float u = Vector3.Dot(v, axisU), t = Vector3.Dot(v, axisV);
                uMin = MathF.Min(uMin, u);
                uMax = MathF.Max(uMax, u);
                vMin = MathF.Min(vMin, t);
                vMax = MathF.Max(vMax, t);
            }
            float w = MathF.Max(0.001f, uMax - uMin), h = MathF.Max(0.001f, vMax - vMin);
            frame.Projection = new VmapTexProjection(axisU / w, axisV / h, -uMin / w, -vMin / h);
        }

        DecorVariantSpec? effVariant = variant ?? theme.DefaultVariant;
        SurfaceRole role = InferSurfaceRole(normal);
        DecorResolvedMaterial? resolved = theme.ResolveMaterial(role, effVariant);

        float dirtBias = MathF.Max(0f, effVariant?.DirtBias ?? 1f);
        float wearBias = MathF.Max(0f, effVariant?.WearBias ?? 1f);
        float greeneryBias = MathF.Max(0f, effVariant?.GreeneryBias ?? 1f);

        float wearD = Math.Clamp(float.IsFinite(wearDial) ? wearDial : 0.35f, 0f, 2f);
        float greenD = Math.Clamp(float.IsFinite(greeneryDial) ? greeneryDial : 0.25f, 0f, 2f);

        // Extract optional per-channel height bands and strengths from the resolved theme role layers.
        ExtractChannelHints(
            resolved,
            out float rStr, out float rMinH, out float rMaxH,
            out float gStr, out float gMinH, out float gMaxH,
            out float bStr, out float bMinH, out float bMaxH,
            out float aStr, out float aMinH, out float aMaxH);

        bool rusts = Rusts(resolved);

        float uSpan = MathF.Max(1e-3f, uMax - uMin);
        float vSpan = MathF.Max(1e-3f, vMax - vMin);
        Vector3 planeOrigin = normal * planeDist;
        Vector3 At(float fu, float fv)
        {
            Vector3 p = planeOrigin + axisU * (uMin + fu * uSpan) + axisV * (vMin + fv * vSpan);
            // Re-project onto exact face plane to eliminate numerical drift.
            return p - normal * (Vector3.Dot(normal, p) - planeDist);
        }

        for (int ty = 0; ty < res; ty++)
        {
            float fv = (ty + 0.5f) / res;
            for (int tx = 0; tx < res; tx++)
            {
                float fu = (tx + 0.5f) / res;
                Vector3 worldPos = frame?.Seat(ty * res + tx, fu, fv, (u, v) => (At(u, v), normal), .4f * MathF.Max(uSpan, vSpan) / res, fields).Point
                    ?? At(fu, fv);

                DecorFieldSample s = fields.Sample(worldPos, normal);

                // Deterministic multi-octave 3D world-space value noise (identical across face seams!).
                float nCoarse = SampleFbm3D(worldPos * (1f / 96f), seed, octaves: 3);
                float nFine = SampleFbm3D(worldPos * (1f / 32f), seed ^ 0x517CC1B7, octaves: 2);
                float nBreak = 0.65f + 0.55f * (nCoarse * 0.65f + nFine * 0.35f);

                // Height bands: lower-wall dirt/damp below 48u, upper-wall soot/hanging vines above 96u.
                float lowerWall = Math.Clamp(1f - s.FloorHeight / 48f, 0f, 1f);
                float upperWall = Math.Clamp((s.FloorHeight - 96f) / 96f, 0f, 1f);
                bool isWall = MathF.Abs(normal.Z) < MapInterpreter.MinWalkableNormalZ;
                bool isFloor = normal.Z >= MapInterpreter.MinWalkableNormalZ;
                float under = Underside(normal);

                // R — Dirt / Grime / Soot
                float dirtBase = s.Enclosure * 0.72f
                    + (isWall ? lowerWall * 0.42f + upperWall * 0.22f : 0f)
                    + (isFloor ? 0.16f * (1f - s.TrafficWear * 0.5f) : 0f);
                float rWeight = dirtBase * nBreak * dirtBias * (0.25f + 0.95f * wearD) * rStr
                    * HeightBandFactor(s.FloorHeight, rMinH, rMaxH);

                // G — Wear / Rust
                float convexFactor = Math.Clamp(1f - s.Enclosure * 0.45f, 0.2f, 1f);
                // Feet polish metal. It rusts where water stands and nobody walks.
                float wearBase = rusts
                    ? (s.Enclosure * .58f + s.Dampness * .34f + (isWall ? lowerWall * .26f : 0f)) * (1f - .7f * s.TrafficWear) * (1f - .7f * under)
                    : s.TrafficWear * 0.80f + convexFactor * nFine * 0.28f;
                float gWeight = wearBase * (0.75f + 0.45f * nFine) * wearBias * wearD * gStr
                    * HeightBandFactor(s.FloorHeight, gMinH, gMaxH);

                // B — Damp / Frost
                float dampBase = s.Dampness * 0.82f + (isWall ? lowerWall * s.Enclosure * 0.35f : 0f)
                    + s.SkyExposure * 0.18f;
                float bWeight = dampBase * (0.70f + 0.50f * nCoarse) * (0.40f + 0.60f * dirtBias)
                    * (0.35f + 0.65f * wearD) * bStr
                    * HeightBandFactor(s.FloorHeight, bMinH, bMaxH);

                // A — Moss / Vines / Greenery
                float aWeight = 0f;
                if (greenD > 1e-4f && greeneryBias > 1e-4f)
                {
                    float mossBase = s.SkyExposure * 0.58f + s.Dampness * 0.52f;
                    float vineBonus = isWall && s.FloorHeight > 96f && s.SkyExposure > 0.12f
                        ? upperWall * (0.30f + 0.45f * s.SkyExposure)
                        : (isWall ? lowerWall * 0.28f : 0f);
                    float organicMask = Math.Clamp((nCoarse * 0.7f + nFine * 0.3f - 0.18f) * 1.35f, 0f, 1f);
                    aWeight = (mossBase + vineBonus) * organicMask * greeneryBias * greenD * aStr * (1f - .85f * under)
                        * HeightBandFactor(s.FloorHeight, aMinH, aMaxH);
                }

                int off = (ty * res + tx) * 4;
                frame?.Store(ty * res + tx, s, worldPos, normal);
                texels[off] = ToByte(rWeight);
                texels[off + 1] = ToByte(gWeight);
                texels[off + 2] = ToByte(bWeight);
                texels[off + 3] = ToByte(aWeight);
            }
        }

        frame?.Fill(texels);
        return texels;
    }

    /// <summary>
    /// 0 on a wall or a floor, 1 on a level ceiling. Neither rain nor light reaches a ceiling, so rust and moss only
    /// start there and never take the whole of it.
    /// </summary>
    internal static float Underside(Vector3 normal) => Math.Clamp((-normal.Z - .15f) / .55f, 0f, 1f);

    /// <summary>Whether the wear channel of this material means rust. Then it follows damp and corners, not traffic.</summary>
    internal static bool Rusts(DecorResolvedMaterial? material) => material != null
        && material.EffectiveLayers.Any(l => l.Channel == WeatheringChannel.Rust)
        && !material.EffectiveLayers.Any(l => l.Channel == WeatheringChannel.Wear);

    /// <summary>
    /// Generate a ready-to-pack <see cref="VmapBlendMap"/> (compatible with <see cref="VmapBlendAtlas"/>) for one
    /// brush face with an exact planar <see cref="VmapTexProjection"/> mapping the face bounds to <c>[0, 1]^2</c>.
    /// </summary>
    public static VmapBlendMap CreateFaceBlendMap(
        int blendMapId,
        InterpretedMap map,
        DecorFieldSampler fields,
        VmapBrush brush,
        int faceIndex,
        DecorThemePack theme,
        DecorVariantSpec? variant,
        float wearDial,
        float greeneryDial,
        int resolution = 16,
        int seed = 1)
    {
        int res = Math.Clamp(resolution, 2, 256);
        byte[] texels = GenerateFaceBlendMask(
            map, fields, brush, faceIndex, theme, variant, wearDial, greeneryDial, res, seed);

        VmapTexProjection proj;
        float unitsPerTexel = 8f;
        if (TryComputeFacePlanarFrame(brush, faceIndex, out _, out Vector3 axisU, out Vector3 axisV,
                out float uMin, out float uMax, out float vMin, out float vMax, out _))
        {
            float uSpan = MathF.Max(1f, uMax - uMin);
            float vSpan = MathF.Max(1f, vMax - vMin);
            proj = new VmapTexProjection(
                axisU: axisU / uSpan,
                axisV: axisV / vSpan,
                offsetU: -uMin / uSpan,
                offsetV: -vMin / vSpan);
            unitsPerTexel = MathF.Max(1f, MathF.Max(uSpan, vSpan) / res);
        }
        else
        {
            proj = VmapTexProjection.AxialFor(Vector3.UnitZ, 1f / 64f);
        }

        return new VmapBlendMap
        {
            Id = blendMapId,
            Width = res,
            Height = res,
            UnitsPerTexel = unitsPerTexel,
            Projection = proj,
            Texels = texels,
        };
    }

    /// <summary>
    /// Generate a procedural blend mask for <paramref name="brush"/>'s face <paramref name="faceIndex"/> and
    /// attach it directly to <paramref name="doc"/>'s <see cref="VmapDocument.BlendMaps"/> and
    /// <see cref="VmapFace.BlendMapId"/> so <see cref="VmapBlendAtlas.Build"/> packs it immediately.
    /// </summary>
    public static VmapBlendMap ApplyFaceBlendMaskToDocument(
        VmapDocument doc,
        InterpretedMap map,
        DecorFieldSampler fields,
        VmapBrush brush,
        int faceIndex,
        DecorThemePack theme,
        DecorVariantSpec? variant,
        float wearDial,
        float greeneryDial,
        int resolution = 16,
        int seed = 1)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(brush);
        if (faceIndex < 0 || faceIndex >= brush.Faces.Count)
            throw new ArgumentOutOfRangeException(nameof(faceIndex));

        VmapFace face = brush.Faces[faceIndex];
        int id = face.BlendMapId > 0 ? face.BlendMapId : doc.NextBlendMapId();

        VmapBlendMap generated = CreateFaceBlendMap(
            id, map, fields, brush, faceIndex, theme, variant, wearDial, greeneryDial, resolution, seed);

        VmapBlendMap? existing = doc.FindBlendMap(id);
        if (existing is not null)
        {
            existing.Width = generated.Width;
            existing.Height = generated.Height;
            existing.UnitsPerTexel = generated.UnitsPerTexel;
            existing.Projection = generated.Projection;
            existing.Texels = generated.Texels;
            return existing;
        }

        doc.BlendMaps.Add(generated);
        face.BlendMapId = id;
        return generated;
    }

    // =============================================================================================
    //  Acceleration Grid & Ray-Convex Intersection
    // =============================================================================================

    private void BuildSolidAccelerator(VmapDocument doc, out Vector3 worldMin, out Vector3 worldMax)
    {
        Vector3 wMin = new(float.MaxValue);
        Vector3 wMax = new(float.MinValue);

        var entities = new DecorEntityBrushes(doc);

        void AddBrush(VmapBrush b)
        {
            if (b.Faces.Count < 4)
                return;
            bool isLiquid = (b.ContentFlags & (ContentsWater | ContentsSlime | ContentsLava)) != 0
                && (b.ContentFlags & ContentsSolid) == 0;

            bool isSky = false;
            int visFaces = 0, glassFaces = 0;
            for (int f = 0; f < b.Faces.Count; f++)
            {
                VmapFace face = b.Faces[f];
                if ((face.SurfaceFlags & SurfaceSky) != 0
                    || (!string.IsNullOrEmpty(face.Material)
                        && (face.Material.Contains("skies/", StringComparison.OrdinalIgnoreCase)
                            || face.Material.Contains("/sky", StringComparison.OrdinalIgnoreCase))))
                {
                    isSky = true;
                }
                if ((face.SurfaceFlags & VmapGeometryBuilder.SurfaceNoDraw) == 0 && !VmapBrush.IsToolMaterial(face.Material))
                {
                    visFaces++;
                    if (MapInterpreter.IsGlassMaterial(face.Material) || (face.ContentFlags & ContentsTranslucent) != 0)
                        glassFaces++;
                }
            }

            if (!isLiquid && b.IsToolBrush && !isSky)
                return;
            if (!isLiquid && !isSky && b.ContentFlags != 0 && (b.ContentFlags & ContentsSolid) == 0)
                return;

            if (!VmapWinding.TryGetBounds(b, out Vector3 lo, out Vector3 hi))
                return;

            wMin = Vector3.Min(wMin, lo);
            wMax = Vector3.Max(wMax, hi);

            if (isLiquid)
            {
                _liquidBoxes.Add((lo, hi));
                return;
            }

            var planes = new VmapPlane[b.Faces.Count];
            for (int f = 0; f < b.Faces.Count; f++)
                planes[f] = b.Faces[f].Plane;

            int solidIdx = _solids.Count;
            _solids.Add(new TraceSolid
            {
                Planes = planes,
                BoundsMin = lo,
                BoundsMax = hi,
                IsSky = isSky,
                IsGlass = !isSky && visFaces > 0 && glassFaces == visFaces,
            });

            int x0 = (int)MathF.Floor(lo.X / SpatialCellSize);
            int y0 = (int)MathF.Floor(lo.Y / SpatialCellSize);
            int z0 = (int)MathF.Floor(lo.Z / SpatialCellSize);
            int x1 = (int)MathF.Floor(hi.X / SpatialCellSize);
            int y1 = (int)MathF.Floor(hi.Y / SpatialCellSize);
            int z1 = (int)MathF.Floor(hi.Z / SpatialCellSize);

            for (int gz = z0; gz <= z1; gz++)
            for (int gy = y0; gy <= y1; gy++)
            for (int gx = x0; gx <= x1; gx++)
            {
                var key = (gx, gy, gz);
                if (!_grid.TryGetValue(key, out List<int>? bucket))
                {
                    bucket = new List<int>(4);
                    _grid[key] = bucket;
                }
                bucket.Add(solidIdx);
            }
        }

        for (int i = 0; i < doc.Brushes.Count; i++)
        {
            if (!entities.Absent(doc.Brushes[i]))
                AddBrush(doc.Brushes[i]);
        }

        if (doc.Blocks.TotalBlockCount > 0)
        {
            int synthId = -1;
            List<VmapBrush> blockBrushes = VmapBlockConvert.BuildBrushes(doc.Blocks, () => synthId--);
            for (int i = 0; i < blockBrushes.Count; i++)
                AddBrush(blockBrushes[i]);
        }

        if (_solids.Count == 0 && _liquidBoxes.Count == 0)
        {
            wMin = Vector3.Zero;
            wMax = Vector3.Zero;
        }
        worldMin = wMin;
        worldMax = wMax;
    }

    private void PackCells()
    {
        _boxes = _solids.Select(s => (s.BoundsMin, s.BoundsMax)).ToArray();
        if (_grid.Count == 0) return;
        var (lo, hi) = (_grid.Keys.First(), _grid.Keys.First());
        foreach (var k in _grid.Keys)
        {
            lo = (Math.Min(lo.X, k.X), Math.Min(lo.Y, k.Y), Math.Min(lo.Z, k.Z));
            hi = (Math.Max(hi.X, k.X), Math.Max(hi.Y, k.Y), Math.Max(hi.Z, k.Z));
        }
        _cellMin = lo;
        _cellCount = (hi.X - lo.X + 1, hi.Y - lo.Y + 1, hi.Z - lo.Z + 1);
        // A few brushes very far apart keep the table.
        if ((long)_cellCount.X * _cellCount.Y * _cellCount.Z > 1 << 20) return;
        _cells = new List<int>?[_cellCount.X * _cellCount.Y * _cellCount.Z];
        foreach (var (k, bucket) in _grid) _cells[((k.Z - lo.Z) * _cellCount.Y + k.Y - lo.Y) * _cellCount.X + k.X - lo.X] = bucket;
    }

    private List<int>? Cell(int x, int y, int z)
    {
        if (_cells.Length == 0) return _grid.GetValueOrDefault((x, y, z));
        x -= _cellMin.X;
        y -= _cellMin.Y;
        z -= _cellMin.Z;
        return (uint)x < (uint)_cellCount.X && (uint)y < (uint)_cellCount.Y && (uint)z < (uint)_cellCount.Z ? _cells[(z * _cellCount.Y + y) * _cellCount.X + x] : null;
    }

    private void BuildTrafficAndWindowContext()
    {
        for (int i = 0; i < _map.Features.Count; i++)
        {
            InterpretedFeature f = _map.Features[i];
            if (f.Ignored)
                continue;

            switch (f.Kind)
            {
                case InterpretedFeatureKind.Doorway:
                case InterpretedFeatureKind.Passage:
                    _trafficAnchors.Add(new TrafficAnchor(f.Center, 160f, 0.95f));
                    break;
                case InterpretedFeatureKind.Stairs:
                    _trafficAnchors.Add(new TrafficAnchor(f.Center, MathF.Max(128f, f.Depth * 0.85f), 0.92f));
                    break;
                case InterpretedFeatureKind.Ramp:
                    _trafficAnchors.Add(new TrafficAnchor(f.Center, MathF.Max(112f, f.Depth * 0.75f), 0.78f));
                    break;
                case InterpretedFeatureKind.Window:
                    _windowBoxes.Add((f.ClearMin, f.ClearMax));
                    break;
            }
        }

        for (int i = 0; i < _map.Entities.Count; i++)
        {
            InterpretedEntityAttachment e = _map.Entities[i];
            switch (e.Kind)
            {
                case GameplayEntityKind.Spawn:
                case GameplayEntityKind.JumpPad:
                case GameplayEntityKind.Teleporter:
                case GameplayEntityKind.Flag:
                    _trafficAnchors.Add(new TrafficAnchor(e.Origin, 144f, 0.90f));
                    break;
                case GameplayEntityKind.Weapon:
                case GameplayEntityKind.Item:
                    _trafficAnchors.Add(new TrafficAnchor(e.Origin, 112f, 0.85f));
                    break;
            }
        }

        for (int i = 0; i < _map.Rooms.Count; i++)
        {
            InterpretedRoom r = _map.Rooms[i];
            if (r.Ignored || r.Role != RoomRole.Corridor)
                continue;
            Vector3 sz = r.Size;
            Vector3 c = r.Center;
            if (sz.X >= sz.Y)
                _corridors.Add(new CorridorSegment(new Vector3(r.BoundsMin.X, c.Y, r.FloorZ), new Vector3(r.BoundsMax.X, c.Y, r.FloorZ), MathF.Max(32f, sz.Y * 0.5f)));
            else
                _corridors.Add(new CorridorSegment(new Vector3(c.X, r.BoundsMin.Y, r.FloorZ), new Vector3(c.X, r.BoundsMax.Y, r.FloorZ), MathF.Max(32f, sz.X * 0.5f)));
        }
    }

    /// <summary>3D DDA ray trace through the uniform spatial grid against exact convex solid halfspaces.</summary>
    internal bool TraceRay(
        Vector3 origin,
        Vector3 dir,
        float maxDist,
        out float bestDist,
        out bool hitSky,
        out bool hitGlass, bool skipGlass = false)
    {
        bestDist = maxDist;
        hitSky = false;
        hitGlass = false;

        if (_solids.Count == 0 || maxDist <= 0f)
            return false;

        // Clip ray to expanded world AABB so DDA never marches endlessly into empty space.
        if (!RayIntersectsAabb(origin, dir, _worldMin - new Vector3(SpatialCellSize), _worldMax + new Vector3(SpatialCellSize),
                0f, maxDist, out float tStart, out float tEnd))
            return false;

        Vector3 p = origin + dir * tStart;
        int gx = (int)MathF.Floor(p.X / SpatialCellSize);
        int gy = (int)MathF.Floor(p.Y / SpatialCellSize);
        int gz = (int)MathF.Floor(p.Z / SpatialCellSize);

        int stepX = dir.X > 0f ? 1 : (dir.X < 0f ? -1 : 0);
        int stepY = dir.Y > 0f ? 1 : (dir.Y < 0f ? -1 : 0);
        int stepZ = dir.Z > 0f ? 1 : (dir.Z < 0f ? -1 : 0);

        float tDeltaX = stepX != 0 ? SpatialCellSize / MathF.Abs(dir.X) : float.MaxValue;
        float tDeltaY = stepY != 0 ? SpatialCellSize / MathF.Abs(dir.Y) : float.MaxValue;
        float tDeltaZ = stepZ != 0 ? SpatialCellSize / MathF.Abs(dir.Z) : float.MaxValue;

        float nextBoundX = (stepX > 0 ? gx + 1 : gx) * SpatialCellSize;
        float nextBoundY = (stepY > 0 ? gy + 1 : gy) * SpatialCellSize;
        float nextBoundZ = (stepZ > 0 ? gz + 1 : gz) * SpatialCellSize;

        float tMaxX = stepX != 0 ? tStart + (nextBoundX - p.X) / dir.X : float.MaxValue;
        float tMaxY = stepY != 0 ? tStart + (nextBoundY - p.Y) / dir.Y : float.MaxValue;
        float tMaxZ = stepZ != 0 ? tStart + (nextBoundZ - p.Z) / dir.Z : float.MaxValue;

        // A ray square to an axis is between the two sides of a box all the way or never.
        var (flatX, flatY, flatZ) = (Math.Abs(dir.X) < 1e-8f, Math.Abs(dir.Y) < 1e-8f, Math.Abs(dir.Z) < 1e-8f);
        var inverse = new Vector3(flatX ? 0 : 1 / dir.X, flatY ? 0 : 1 / dir.Y, flatZ ? 0 : 1 / dir.Z);
        var always = new Vector3(flatX ? float.MaxValue : 0, flatY ? float.MaxValue : 0, flatZ ? float.MaxValue : 0);
        if (_mail.Owner != this || _mail.Ray == int.MaxValue) _mail = (this, new int[_solids.Count], 0);
        int[] tried = _mail.Tried;
        int ray = ++_mail.Ray;

        bool hit = false;
        float tCur = tStart;
        int maxSteps = 256;

        while (tCur <= tEnd && tCur <= bestDist && maxSteps-- > 0)
        {
            if (Cell(gx, gy, gz) is { } bucket)
            {
                foreach (int id in bucket)
                {
                    if (tried[id] == ray) continue;
                    tried[id] = ray;
                    // The slab test, with its three axes at once.
                    var (lo, hi) = _boxes[id];
                    if (flatX && (origin.X < lo.X || origin.X > hi.X) || flatY && (origin.Y < lo.Y || origin.Y > hi.Y) || flatZ && (origin.Z < lo.Z || origin.Z > hi.Z)) continue;
                    var a = (lo - origin) * inverse;
                    var b = (hi - origin) * inverse;
                    var near = Vector3.Min(a, b);
                    var far = Vector3.Max(a, b) + always;
                    if (Math.Max(Math.Max(near.X, near.Y), Math.Max(near.Z, 0)) > Math.Min(Math.Min(far.X, far.Y), Math.Min(far.Z, bestDist))) continue;
                    TraceSolid solid = _solids[id];
                    if (skipGlass && solid.IsGlass) continue;
                    if (RayIntersectsConvex(origin, dir, solid.Planes, bestDist, out float tHit))
                    {
                        bestDist = tHit;
                        hitSky = solid.IsSky;
                        hitGlass = solid.IsGlass;
                        hit = true;
                    }
                }
            }

            if (tMaxX <= tMaxY && tMaxX <= tMaxZ)
            {
                tCur = tMaxX;
                tMaxX += tDeltaX;
                gx += stepX;
            }
            else if (tMaxY <= tMaxZ)
            {
                tCur = tMaxY;
                tMaxY += tDeltaY;
                gy += stepY;
            }
            else
            {
                tCur = tMaxZ;
                tMaxZ += tDeltaZ;
                gz += stepZ;
            }
        }

        return hit;
    }

    private static bool RayIntersectsAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 lo,
        Vector3 hi,
        float tMin,
        float tMax,
        out float tEnter,
        out float tExit)
    {
        tEnter = tMin;
        tExit = tMax;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : (axis == 1 ? origin.Y : origin.Z);
            float d = axis == 0 ? dir.X : (axis == 1 ? dir.Y : dir.Z);
            float bMin = axis == 0 ? lo.X : (axis == 1 ? lo.Y : lo.Z);
            float bMax = axis == 0 ? hi.X : (axis == 1 ? hi.Y : hi.Z);

            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < bMin || o > bMax)
                    return false;
            }
            else
            {
                float invD = 1f / d;
                float t0 = (bMin - o) * invD;
                float t1 = (bMax - o) * invD;
                if (t0 > t1) (t0, t1) = (t1, t0);
                if (t0 > tEnter) tEnter = t0;
                if (t1 < tExit) tExit = t1;
                if (tEnter > tExit)
                    return false;
            }
        }

        return true;
    }

    private static bool RayIntersectsConvex(
        Vector3 origin,
        Vector3 dir,
        VmapPlane[] planes,
        float maxDist,
        out float tHit)
    {
        float tEnter = 0f;
        float tExit = maxDist;

        for (int i = 0; i < planes.Length; i++)
        {
            VmapPlane pl = planes[i];
            float num = pl.Dist - Vector3.Dot(pl.Normal, origin);
            float den = Vector3.Dot(pl.Normal, dir);

            if (MathF.Abs(den) < 1e-7f)
            {
                if (num < -1e-4f)
                {
                    tHit = 0f;
                    return false;
                }
                continue;
            }

            float t = num / den;
            if (den < 0f)
            {
                if (t > tEnter) tEnter = t;
            }
            else
            {
                if (t < tExit) tExit = t;
            }

            if (tEnter > tExit)
            {
                tHit = 0f;
                return false;
            }
        }

        if (tExit < 1e-4f || tEnter > maxDist)
        {
            tHit = 0f;
            return false;
        }

        tHit = tEnter;
        return true;
    }

    // =============================================================================================
    //  Deterministic Seeded 3D Value Noise & Face Frame Helpers
    // =============================================================================================

    /// <summary>
    /// Platform-deterministic 3D value noise FBM in <c>[0, 1]</c> using pure integer bit mixing + Hermite
    /// smoothstep (zero transcendental drift across x64/ARM/ppc64le).
    /// </summary>
    public static float SampleFbm3D(Vector3 p, int seed, int octaves = 3)
    {
        float value = 0f;
        float amp = 0.5f;
        float norm = 0f;
        Vector3 cur = p;

        int count = Math.Clamp(octaves, 1, 5);
        for (int o = 0; o < count; o++)
        {
            value += ValueNoise3D(cur, seed + o * 1013904223) * amp;
            norm += amp;
            cur *= 2.03f;
            amp *= 0.5f;
        }

        return norm > 0f ? value / norm : 0.5f;
    }

    private static float ValueNoise3D(Vector3 p, int seed)
    {
        int x0 = (int)MathF.Floor(p.X);
        int y0 = (int)MathF.Floor(p.Y);
        int z0 = (int)MathF.Floor(p.Z);

        float fx = p.X - x0;
        float fy = p.Y - y0;
        float fz = p.Z - z0;

        float ux = fx * fx * (3f - 2f * fx);
        float uy = fy * fy * (3f - 2f * fy);
        float uz = fz * fz * (3f - 2f * fz);

        float c000 = HashFloat(x0,     y0,     z0,     seed);
        float c100 = HashFloat(x0 + 1, y0,     z0,     seed);
        float c010 = HashFloat(x0,     y0 + 1, z0,     seed);
        float c110 = HashFloat(x0 + 1, y0 + 1, z0,     seed);
        float c001 = HashFloat(x0,     y0,     z0 + 1, seed);
        float c101 = HashFloat(x0 + 1, y0,     z0 + 1, seed);
        float c011 = HashFloat(x0,     y0 + 1, z0 + 1, seed);
        float c111 = HashFloat(x0 + 1, y0 + 1, z0 + 1, seed);

        float x00 = c000 + (c100 - c000) * ux;
        float x10 = c010 + (c110 - c010) * ux;
        float x01 = c001 + (c101 - c001) * ux;
        float x11 = c011 + (c111 - c011) * ux;

        float y0v = x00 + (x10 - x00) * uy;
        float y1v = x01 + (x11 - x01) * uy;
        return y0v + (y1v - y0v) * uz;
    }

    private static float HashFloat(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)seed;
            h ^= (uint)x * 0x27D4EB2Du;
            h = (h << 13) | (h >> 19);
            h ^= (uint)y * 0x165667B1u;
            h = (h << 15) | (h >> 17);
            h ^= (uint)z * 0x9E3779B9u;
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) * (1f / 16777216f);
        }
    }

    private static bool TryComputeFacePlanarFrame(
        VmapBrush brush,
        int faceIndex,
        out Vector3 normal,
        out Vector3 axisU,
        out Vector3 axisV,
        out float uMin,
        out float uMax,
        out float vMin,
        out float vMax,
        out float planeDist)
    {
        normal = axisU = axisV = Vector3.Zero;
        uMin = uMax = vMin = vMax = planeDist = 0f;

        Vector3[] verts = VmapWinding.BuildFaceWinding(brush, faceIndex);
        if (verts.Length < 3)
            return false;

        VmapPlane pl = brush.Faces[faceIndex].Plane;
        float len = pl.Normal.Length();
        if (len < 1e-6f)
            return false;
        normal = pl.Normal / len;
        planeDist = pl.Dist / len;

        BuildTangentFrame(normal, out axisU, out axisV);
        uMin = vMin = float.MaxValue;
        uMax = vMax = float.MinValue;
        for (int i = 0; i < verts.Length; i++)
        {
            float u = Vector3.Dot(verts[i], axisU);
            float v = Vector3.Dot(verts[i], axisV);
            if (u < uMin) uMin = u;
            if (u > uMax) uMax = u;
            if (v < vMin) vMin = v;
            if (v > vMax) vMax = v;
        }
        return true;
    }

    private static void BuildTangentFrame(Vector3 normal, out Vector3 tangent, out Vector3 bitangent)
    {
        float ax = MathF.Abs(normal.X), ay = MathF.Abs(normal.Y), az = MathF.Abs(normal.Z);
        Vector3 up = az >= ax && az >= ay ? Vector3.UnitX : Vector3.UnitZ;
        tangent = Vector3.Normalize(Vector3.Cross(up, normal));
        bitangent = Vector3.Normalize(Vector3.Cross(normal, tangent));
    }

    internal static SurfaceRole InferSurfaceRole(Vector3 normal)
    {
        if (normal.Z >= MapInterpreter.FlatFloorNormalZ) return SurfaceRole.Floor;
        if (normal.Z >= MapInterpreter.MinWalkableNormalZ) return SurfaceRole.Ramp;
        if (normal.Z <= -MapInterpreter.MinWalkableNormalZ) return SurfaceRole.Ceiling;
        return SurfaceRole.WallMain;
    }

    private static void ExtractChannelHints(
        DecorResolvedMaterial? resolved,
        out float rStr, out float rMinH, out float rMaxH,
        out float gStr, out float gMinH, out float gMaxH,
        out float bStr, out float bMinH, out float bMaxH,
        out float aStr, out float aMinH, out float aMaxH)
    {
        rStr = gStr = bStr = aStr = 1f;
        rMinH = rMaxH = gMinH = gMaxH = bMinH = bMaxH = aMinH = aMaxH = 0f;
        if (resolved is null || resolved.EffectiveLayers.Count == 0)
            return;

        for (int i = 0; i < resolved.EffectiveLayers.Count; i++)
        {
            DecorMaterialLayerSpec l = resolved.EffectiveLayers[i];
            float str = Math.Clamp(0.45f + 0.75f * l.Strength, 0.1f, 1.5f);
            switch (l.Channel)
            {
                case WeatheringChannel.Dirt or WeatheringChannel.Grime or WeatheringChannel.Soot:
                    rStr = str; rMinH = l.HeightMin; rMaxH = l.HeightMax;
                    break;
                case WeatheringChannel.Wear or WeatheringChannel.Rust:
                    gStr = str; gMinH = l.HeightMin; gMaxH = l.HeightMax;
                    break;
                case WeatheringChannel.Damp or WeatheringChannel.Frost:
                    bStr = str; bMinH = l.HeightMin; bMaxH = l.HeightMax;
                    break;
                case WeatheringChannel.Moss or WeatheringChannel.Vines or WeatheringChannel.Emissive:
                    aStr = str; aMinH = l.HeightMin; aMaxH = l.HeightMax;
                    break;
            }
        }
    }

    private static float HeightBandFactor(float floorHeight, float hMin, float hMax)
    {
        if (hMax <= hMin)
            return 1f;
        const float feather = 16f;
        float lo = Math.Clamp((floorHeight - (hMin - feather)) / feather, 0f, 1f);
        float hi = Math.Clamp(((hMax + feather) - floorHeight) / feather, 0f, 1f);
        return lo * hi;
    }

    private static float SmoothFalloff(float dist, float radius)
    {
        if (dist >= radius || radius <= 1e-4f)
            return 0f;
        float t = Math.Clamp(1f - dist / radius, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float DistanceToSegmentXY(Vector3 p, Vector3 a, Vector3 b, out float dz)
    {
        Vector2 ap = new(p.X - a.X, p.Y - a.Y);
        Vector2 ab = new(b.X - a.X, b.Y - a.Y);
        float len2 = ab.LengthSquared();
        float t = len2 > 1e-5f ? Math.Clamp(Vector2.Dot(ap, ab) / len2, 0f, 1f) : 0f;
        Vector2 closest = new Vector2(a.X, a.Y) + ab * t;
        float zLine = a.Z + (b.Z - a.Z) * t;
        dz = MathF.Abs(p.Z - zLine);
        return Vector2.Distance(new Vector2(p.X, p.Y), closest);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f), 0, 255);

    private static (Vector3 LocalDir, float Weight)[] BuildEnclosureRays()
    {
        var rays = new (Vector3, float)[16];
        // Ring 0: 8 low-angle crevice rays (~22 deg above surface, strong corner sensitivity).
        float elev0 = 22f * (MathF.PI / 180f);
        float cos0 = MathF.Cos(elev0);
        float sin0 = MathF.Sin(elev0);
        for (int i = 0; i < 8; i++)
        {
            float az = i * (MathF.PI * 2f / 8f);
            rays[i] = (new Vector3(MathF.Cos(az) * cos0, MathF.Sin(az) * cos0, sin0), 1.25f);
        }

        // Ring 1: 8 mid-angle rays (~55 deg above surface, half-step azimuth offset).
        float elev1 = 55f * (MathF.PI / 180f);
        float cos1 = MathF.Cos(elev1);
        float sin1 = MathF.Sin(elev1);
        for (int i = 0; i < 8; i++)
        {
            float az = (i + 0.5f) * (MathF.PI * 2f / 8f);
            rays[8 + i] = (new Vector3(MathF.Cos(az) * cos1, MathF.Sin(az) * cos1, sin1), 0.75f);
        }

        return rays;
    }

    private static float ComputeEnclosureWeightSum()
    {
        float s = 0f;
        for (int i = 0; i < EnclosureRays.Length; i++)
            s += EnclosureRays[i].Weight;
        return s;
    }

    private static (Vector3 WorldDir, float Weight)[] BuildSkyRays()
    {
        var rays = new (Vector3, float)[9];
        rays[0] = (Vector3.UnitZ, 2.0f);

        float tilt1 = 28f * (MathF.PI / 180f);
        float sin1 = MathF.Sin(tilt1), cos1 = MathF.Cos(tilt1);
        for (int i = 0; i < 4; i++)
        {
            float az = i * (MathF.PI * 0.5f);
            rays[1 + i] = (new Vector3(MathF.Cos(az) * sin1, MathF.Sin(az) * sin1, cos1), 1.0f);
        }

        float tilt2 = 54f * (MathF.PI / 180f);
        float sin2 = MathF.Sin(tilt2), cos2 = MathF.Cos(tilt2);
        for (int i = 0; i < 4; i++)
        {
            float az = (i + 0.5f) * (MathF.PI * 0.5f);
            rays[5 + i] = (new Vector3(MathF.Cos(az) * sin2, MathF.Sin(az) * sin2, cos2), 0.65f);
        }

        return rays;
    }
}
