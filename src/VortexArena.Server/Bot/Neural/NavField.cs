using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>Hazard/medium bits stamped on a <see cref="FloorSpan"/> by the baker.</summary>
[Flags]
public enum NavContent : byte
{
    None = 0,
    /// <summary>Standing here kills: lava, or a trigger_hurt with lethal damage.</summary>
    Lethal = 1 << 0,
    /// <summary>Standing here hurts: slime, a low-damage trigger_hurt.</summary>
    Harmful = 1 << 1,
    /// <summary>Water (slows movement, allows swimming, breaks a bunnyhop chain).</summary>
    Water = 1 << 2,
    /// <summary>The span's floor is a sky brush, i.e. this is the void. Falling here is a death.</summary>
    Void = 1 << 3,
    /// <summary>A player hull fits between floor and ceiling and the slope is walkable.</summary>
    Standable = 1 << 4,
    /// <summary>The floor is a mover (func_plat / func_door / func_train): the height is not static.</summary>
    Mover = 1 << 5,
    /// <summary>Lava medium specifically (always stamped alongside <see cref="Lethal"/>).</summary>
    Lava = 1 << 6,
    /// <summary>Slime medium specifically (always stamped alongside <see cref="Harmful"/>).</summary>
    Slime = 1 << 7,
}

/// <summary>
/// One walkable surface in a column, plus the free space above it. 12 bytes, laid out so the whole field
/// for a 4000x4000 qu map is under a megabyte.
///
/// <para>Heights are 1 qu integers. Quake maps live inside +/-16384 qu, so a signed short covers the range
/// with room to spare, and a 1 qu quantisation error is a twentieth of a step height.</para>
/// </summary>
public struct FloorSpan
{
    /// <summary>Top of the walkable surface (world Z).</summary>
    public short FloorZ;

    /// <summary>First solid above the floor, or <see cref="FloorZ"/> + <see cref="NavField.MaxClearance"/> if none.</summary>
    public short CeilZ;

    /// <summary>Ground normal . up, quantised to 0..255. 255 = flat, below ~178 (0.7) = unwalkable slope.</summary>
    public byte SlopeDot;

    /// <summary><see cref="NavContent"/> bits.</summary>
    public byte Content;

    /// <summary>
    /// One bit per compass neighbour (bit 0 = +X, counter-clockwise through bit 7), set when that neighbour's
    /// best span is reachable from this one by walking or by a single jump. The policy never reads this
    /// directly; the reward's geodesic potential does, and so does the training-time reachability check that
    /// stops the course generator handing out impossible A/B pairs.
    /// </summary>
    public byte JumpReachMask;

    /// <summary>Clearance above the floor in qu.</summary>
    public readonly int Clearance => CeilZ - FloorZ;

    public readonly bool Has(NavContent c) => ((NavContent)Content & c) != 0;
}

/// <summary>
/// The baked navigation field: a 32 qu column lattice over the map's playable volume, each column holding
/// the list of standable spans found in it.
///
/// <para><b>Why this exists.</b> A trace costs 0.0277 ms
/// (<c>tests/VortexArena.Tests/Perf/TracePerfBench.cs</c>, atelier, 2048 qu point trace). The policy needs
/// roughly 72 geometry samples per think; as traces that is 2.0 ms per think, and across 8 bots at 20 Hz it
/// is a third of a core spent on perception alone. Read out of this array the same 72 samples are
/// single-digit microseconds. Everything about the field's shape follows from that ratio.</para>
///
/// <para><b>Why 32 qu.</b> The player hull is 32 x 32 x 69 qu
/// (<see cref="BotNavigation.Mins"/>/<see cref="BotNavigation.Maxs"/>), so one cell is exactly one
/// footprint. A coarser lattice would blur ledges narrower than a player; a finer one quadruples the file
/// for detail the hull cannot use.</para>
/// </summary>
public sealed class NavField
{
    /// <summary>Horizontal lattice pitch in Quake units. One player footprint.</summary>
    public const int CellSize = 32;
    private const float InvCellSize = 1f / CellSize; // exact IEEE-754 power of two (0.03125f)

    /// <summary>How far above a floor the baker looks for a ceiling before calling it open sky.</summary>
    public const int MaxClearance = 512;

    /// <summary>Spans kept per column. Stacked walkways past this depth are dropped, deepest first.</summary>
    public const int MaxSpansPerColumn = 4;

    /// <summary>Minimum floor-to-ceiling gap for <see cref="NavContent.Standable"/> (hull height + headroom).</summary>
    public const int MinStandClearance = 72;

    /// <summary>Minimum ground normal Z for a walkable slope (matches the physics' walkable-plane cutoff).</summary>
    public const float MinWalkableSlope = 0.7f;

    /// <summary>World position of cell (0,0)'s centre, XY only; Z is unused.</summary>
    public Vector3 Origin { get; }

    /// <summary>Lattice extent in cells.</summary>
    public int Width { get; }

    /// <summary>Lattice extent in cells.</summary>
    public int Height { get; }

    /// <summary>The map this was baked from, so a stale field is detected rather than silently used.</summary>
    public string MapName { get; }

    /// <summary>Hash of the collision geometry the bake ran against. See <see cref="NavFieldIo"/>.</summary>
    public ulong GeometryHash { get; }

    /// <summary>
    /// Primitive identity token of the <see cref="CollisionWorld"/> this field was baked or loaded for
    /// (0 when deserialized standalone without explicit binding).
    /// </summary>
    internal long OwnerCollisionWorldId { get; private set; }

    /// <summary>
    /// Primitive world-space AABB of an active lethal <c>trigger_hurt</c> volume (zero entity references).
    /// Stored in memory on <see cref="NavField"/> only; never written to <c>.navfield</c> v4 files.
    /// </summary>
    internal readonly struct LethalHurtBox
    {
        public readonly Vector3 Mins;
        public readonly Vector3 Maxs;

        public LethalHurtBox(Vector3 mins, Vector3 maxs)
        {
            Mins = mins;
            Maxs = maxs;
        }
    }

    // Bound static collision geometry (worldspawn brushes/BIH only; zero GameWorld/Entity references)
    // used once per map load to geometry-validate static NavDistanceField graph edges (Wave 17 G1)
    // and as an allocation-free overhead ceiling probe when a deep pit exceeds MaxClearance (Wave 18).
    private CollisionWorld? _boundWorld;
    private long _boundWorldResetEpoch;

    // Lazy in-memory cache of true overhead ceiling Z for deep-pit spans whose baked Clearance hit
    // MaxClearance beneath an overhead span (short.MinValue = uncached, short.MaxValue = none).
    // Never serialized; NavFieldIo.Version remains 4.
    private short[]? _overheadCeilZ;

    [ThreadStatic]
    private static TraceService? t_ceilingTrace;

    // Primitive AABBs of active lethal trigger_hurt volumes bound to this map (zero Entity references).
    private LethalHurtBox[] _lethalHurtBoxes = Array.Empty<LethalHurtBox>();
    private ulong _lethalHurtBoxesHash;
    private long _lethalHurtBoxesVersion;

    /// <summary>
    /// The bound static <see cref="CollisionWorld"/> instance (or null when deserialized standalone).
    /// Graph cache invalidation keys strictly on <c>(ReferenceEquals(world, cachedWorld), world.StaticGeometryVersion)</c>,
    /// while <see cref="MatchesCollisionWorld"/> checks exact world snapshot identity and reset epoch.
    /// </summary>
    internal CollisionWorld? BoundWorld => _boundWorld;

    /// <summary>Primitive AABBs of active lethal <c>trigger_hurt</c> volumes for static graph validation.</summary>
    internal ReadOnlySpan<LethalHurtBox> LethalHurtBoxes => _lethalHurtBoxes;

    /// <summary>Deterministic 64-bit fingerprint of <see cref="LethalHurtBoxes"/> for graph cache invalidation.</summary>
    internal ulong LethalHurtBoxesHash => _lethalHurtBoxesHash;

    /// <summary>Monotonic version counter bumped whenever <see cref="LethalHurtBoxes"/> changes (including clearing to empty).</summary>
    internal long LethalHurtBoxesVersion => System.Threading.Volatile.Read(ref _lethalHurtBoxesVersion);

    internal static bool IsLethalHurtDamage(float dmg) => dmg >= 1000f || dmg < 0f;

    internal void BindCollisionWorld(CollisionWorld world)
    {
        OwnerCollisionWorldId = world.IdentityId;
        _boundWorld = world;
        _boundWorldResetEpoch = world.ResetEpoch;
        _overheadCeilZ = null;
    }

    internal static LethalHurtBox[] ExtractLethalHurtBoxes(IReadOnlyList<Entity>? entities)
    {
        if (entities is null || entities.Count == 0)
            return Array.Empty<LethalHurtBox>();

        List<LethalHurtBox>? list = null;
        for (int i = 0; i < entities.Count; i++)
        {
            Entity e = entities[i];
            if (e.IsFreed || e.Active == MapMover.ActiveNot) continue;
            if (!e.ClassName.StartsWith("trigger_hurt", StringComparison.Ordinal)) continue;
            if (!IsLethalHurtDamage(e.Dmg)) continue;
            Vector3 mins = e.AbsMin, maxs = e.AbsMax;
            if (mins == maxs) { mins = e.Origin + e.Mins; maxs = e.Origin + e.Maxs; }
            if (mins == maxs) continue;
            (list ??= new List<LethalHurtBox>(4)).Add(new LethalHurtBox(mins, maxs));
        }

        return list is not null ? list.ToArray() : Array.Empty<LethalHurtBox>();
    }

    internal void BindLethalHurtBoxes(IReadOnlyList<Entity>? entities)
        => SetLethalHurtBoxes(ExtractLethalHurtBoxes(entities));

    internal void BindLethalHurtBoxes(LethalHurtBox[]? boxes)
    {
        if (boxes is null || boxes.Length == 0)
        {
            SetLethalHurtBoxes(Array.Empty<LethalHurtBox>());
            return;
        }
        SetLethalHurtBoxes((LethalHurtBox[])boxes.Clone());
    }

    internal void BindLethalHurtBoxes(MapFeatures features)
    {
        ReadOnlySpan<MapFeature> span = features.AsSpan();
        List<LethalHurtBox>? list = null;
        for (int i = 0; i < span.Length; i++)
        {
            ref readonly MapFeature f = ref span[i];
            if (f.Kind != MapFeatureKind.Hurt) continue;
            if (f.Source is { } src)
            {
                if (src.IsFreed || src.Active == MapMover.ActiveNot) continue;
                if (!IsLethalHurtDamage(src.Dmg)) continue;
            }
            else if (!IsLethalHurtDamage(f.Damage))
            {
                continue;
            }
            if (f.Mins == f.Maxs) continue;
            (list ??= new List<LethalHurtBox>(4)).Add(new LethalHurtBox(f.Mins, f.Maxs));
        }
        // Always replace (never treat 0 lethal triggers as a no-op) so downgrading or removing
        // the last lethal trigger_hurt immediately clears stale blocked edges.
        SetLethalHurtBoxes(list is not null ? list.ToArray() : Array.Empty<LethalHurtBox>());
    }

    private void SetLethalHurtBoxes(LethalHurtBox[] boxes)
    {
        if (boxes.Length == 0)
        {
            if (_lethalHurtBoxes.Length == 0 && _lethalHurtBoxesHash == 0UL)
                return;
            _lethalHurtBoxes = Array.Empty<LethalHurtBox>();
            _lethalHurtBoxesHash = 0UL;
            System.Threading.Interlocked.Increment(ref _lethalHurtBoxesVersion);
            return;
        }
        if (boxes.Length > 1)
        {
            Array.Sort(boxes, static (a, b) =>
            {
                int c = a.Mins.X.CompareTo(b.Mins.X);
                if (c != 0) return c;
                c = a.Mins.Y.CompareTo(b.Mins.Y);
                if (c != 0) return c;
                c = a.Mins.Z.CompareTo(b.Mins.Z);
                if (c != 0) return c;
                c = a.Maxs.X.CompareTo(b.Maxs.X);
                if (c != 0) return c;
                c = a.Maxs.Y.CompareTo(b.Maxs.Y);
                if (c != 0) return c;
                return a.Maxs.Z.CompareTo(b.Maxs.Z);
            });
        }
        ulong h = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        static ulong MixF(ulong acc, float v)
            => (acc ^ (uint)BitConverter.SingleToInt32Bits(v)) * prime;
        h = (h ^ (ulong)(uint)boxes.Length) * prime;
        for (int i = 0; i < boxes.Length; i++)
        {
            ref readonly LethalHurtBox b = ref boxes[i];
            h = MixF(h, b.Mins.X); h = MixF(h, b.Mins.Y); h = MixF(h, b.Mins.Z);
            h = MixF(h, b.Maxs.X); h = MixF(h, b.Maxs.Y); h = MixF(h, b.Maxs.Z);
        }
        ulong finalHash = h == 0UL ? 1UL : h;
        if (finalHash == _lethalHurtBoxesHash && _lethalHurtBoxes.Length == boxes.Length)
        {
            bool identical = true;
            for (int i = 0; i < boxes.Length; i++)
            {
                if (_lethalHurtBoxes[i].Mins != boxes[i].Mins || _lethalHurtBoxes[i].Maxs != boxes[i].Maxs)
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
                return;
        }
        _lethalHurtBoxes = boxes;
        _lethalHurtBoxesHash = finalHash;
        System.Threading.Interlocked.Increment(ref _lethalHurtBoxesVersion);
    }

    internal bool MatchesCollisionWorld(CollisionWorld world)
    {
        long ownerId = OwnerCollisionWorldId;
        if (ownerId == 0)
            return false;

        // Strictly IdentityId-authoritative against the baked geometry (Wave 15 F2: AddBrush on the
        // owner invalidates water-cache ownership) AND rejects stale or diverged ShareForThread() copies
        // whose snapshot versions no longer match the bound owner (Wave 17 G1).
        if (world.IdentityId != ownerId)
            return false;

        CollisionWorld? bound = _boundWorld;
        if (bound is not null)
        {
            if (bound.ResetEpoch != _boundWorldResetEpoch)
                return false;
            return bound.HasSameStaticGeometryAs(world);
        }

        return true;
    }

    /// <summary>
    /// True iff <paramref name="world"/> is either this field's bound <see cref="CollisionWorld"/> instance
    /// itself (without full <see cref="CollisionWorld.Clear"/>/<see cref="CollisionWorld.LoadPrebuilt"/>
    /// replacement) or an unmutated, up-to-date <see cref="CollisionWorld.ShareForThread()"/> snapshot of it.
    /// Rejects foreign worlds and stale or diverged <see cref="CollisionWorld.ShareForThread()"/> copies.
    /// </summary>
    internal bool IsAuthoritativeCollisionWorld(CollisionWorld world)
    {
        CollisionWorld? bound = _boundWorld;
        if (bound is not null)
        {
            if (bound.ResetEpoch != _boundWorldResetEpoch)
                return false;
            return ReferenceEquals(world, bound) || bound.HasSameStaticGeometryAs(world);
        }

        long ownerId = OwnerCollisionWorldId;
        return ownerId != 0 && world.IdentityId == ownerId;
    }

    // Column c = y * Width + x indexes into _spans at _columnStart[c], for _columnCount[c] entries.
    // A flat span array with per-column offsets rather than a jagged array: one allocation, and the sampler's
    // inner loop stays in cache while it walks a column.
    private readonly int[] _columnStart;
    private readonly byte[] _columnCount;
    private readonly FloorSpan[] _spans;

    internal NavField(string mapName, ulong geometryHash, Vector3 origin, int width, int height,
        int[] columnStart, byte[] columnCount, FloorSpan[] spans)
    {
        MapName = mapName;
        GeometryHash = geometryHash;
        Origin = origin;
        Width = width;
        Height = height;
        _columnStart = columnStart;
        _columnCount = columnCount;
        _spans = spans;
    }

    /// <summary>Total spans stored (a size/coverage diagnostic, and what the bake test asserts on).</summary>
    public int SpanCount => _spans.Length;

    internal ref readonly FloorSpan SpanAt(int flatIndex) => ref _spans[flatIndex];

    /// <summary>Columns that found at least one span. Low coverage means the bake missed the playable volume.</summary>
    public int OccupiedColumns
    {
        get
        {
            int n = 0;
            for (int i = 0; i < _columnCount.Length; i++) if (_columnCount[i] > 0) n++;
            return n;
        }
    }

    /// <summary>Approximate heap footprint in bytes, for the bake report.</summary>
    public long ApproxBytes => (long)_spans.Length * 8 + (long)_columnStart.Length * 4 + _columnCount.Length;

    /// <summary>World XY to lattice cell. Returns false when the point is outside the baked area.</summary>
    public bool TryCell(Vector3 world, out int cx, out int cy)
    {
        cx = (int)MathF.Floor((world.X - Origin.X) * InvCellSize + 0.5f);
        cy = (int)MathF.Floor((world.Y - Origin.Y) * InvCellSize + 0.5f);
        return (uint)cx < (uint)Width && (uint)cy < (uint)Height;
    }

    /// <summary>Centre of a cell in world XY (Z zero).</summary>
    public Vector3 CellCentre(int cx, int cy)
        => new(Origin.X + cx * CellSize, Origin.Y + cy * CellSize, 0f);

    /// <summary>The spans in a column, in descending floor height (highest first).</summary>
    public ReadOnlySpan<FloorSpan> Column(int cx, int cy)
    {
        if (cx < 0 || cy < 0 || cx >= Width || cy >= Height) return default;
        int c = cy * Width + cx;
        return new ReadOnlySpan<FloorSpan>(_spans, _columnStart[c], _columnCount[c]);
    }

    /// <summary>
    /// Project a point on visible map geometry (for example a crosshair trace hit) onto the nearest
    /// standable navigation span and return the player-origin position on that surface.
    /// </summary>
    /// <remarks>
    /// A trace hit on a floor is a surface Z, while every query in <see cref="NavDistanceField"/> uses a
    /// player origin, 24 qu above its floor. Feeding the raw hit to the router therefore selects the span
    /// below a raised platform. Search a small neighbourhood as well as the hit cell because a marker on
    /// the lip of a platform can quantise into the adjacent lattice column.
    /// </remarks>
    public bool TryProjectSurfaceGoal(Vector3 surfacePoint, out Vector3 playerOrigin)
    {
        playerOrigin = default;
        if (!TryCell(surfacePoint, out int centreX, out int centreY)) return false;

        const int searchCells = 2;
        float bestScore = float.PositiveInfinity;
        for (int y = centreY - searchCells; y <= centreY + searchCells; y++)
        {
            for (int x = centreX - searchCells; x <= centreX + searchCells; x++)
            {
                Vector3 centre = CellCentre(x, y);
                float dx = centre.X - surfacePoint.X;
                float dy = centre.Y - surfacePoint.Y;
                foreach (FloorSpan span in Column(x, y))
                {
                    if (!span.Has(NavContent.Standable)) continue;
                    float dz = span.FloorZ - surfacePoint.Z;
                    float score = dx * dx + dy * dy + dz * dz;
                    if (score >= bestScore) continue;
                    bestScore = score;
                    playerOrigin = new Vector3(centre.X, centre.Y,
                        span.FloorZ + NavDistanceField.OriginAboveFloor);
                }
            }
        }
        return bestScore < float.PositiveInfinity;
    }

    /// <summary>
    /// The span a body at <paramref name="world"/> is standing on or would fall onto: the highest span whose
    /// floor is at or below <paramref name="world"/>.Z plus a step-height tolerance. Returns false for a
    /// column outside the field or with nothing under the point.
    /// </summary>
    public bool TrySampleBelow(Vector3 world, out FloorSpan span)
    {
        span = default;
        if (!TryCell(world, out int cx, out int cy)) return false;
        ReadOnlySpan<FloorSpan> col = Column(cx, cy);
        // Descending order, so the first span at or below the probe is the one underfoot. The step-height
        // tolerance stops a bot standing 2 qu inside its own floor (which the physics allows) from reading
        // the span BELOW as its ground.
        float probe = world.Z + BotNavigation.StepHeight;
        for (int i = 0; i < col.Length; i++)
        {
            if (col[i].FloorZ <= probe) { span = col[i]; return true; }
        }
        return false;
    }

    /// <summary>
    /// Cheapest possible ground query: the height of the surface under <paramref name="world"/>, or
    /// <paramref name="fallback"/> when the column is empty or off-field.
    /// </summary>
    public float GroundHeight(Vector3 world, float fallback)
        => TrySampleBelow(world, out FloorSpan s) ? s.FloorZ : fallback;

    /// <summary>
    /// The egocentric probe pattern the observation uses: <see cref="ProbeRings"/> radii by
    /// <see cref="ProbeDirections"/> compass directions, each yielding four numbers: floor height, headroom, hazard, and the geodesic distance-to-goal delta. Written into
    /// <paramref name="dest"/>, which must hold at least <see cref="ProbeFloats"/> entries.
    ///
    /// <para>The pattern is rotated into the goal frame by <paramref name="forward"/> rather than the view
    /// frame, deliberately. The policy's view can be yanked anywhere by combat; if perception rotated with
    /// it, every observation during a fight would be a fresh distribution. Anchoring on the direction of
    /// travel keeps "there is a ledge on my left" meaning the same thing whichever way the bot is looking.</para>
    /// </summary>
    public void SampleRing(Vector3 origin, Vector3 forward, Span<float> dest,
        NavDistanceField? route, Vector3 goal)
    {
        if (dest.Length < ProbeFloats) throw new ArgumentException($"need {ProbeFloats} floats", nameof(dest));

        float fx = forward.X, fy = forward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; }
        else { fx /= flen; fy /= flen; }

        // The fourth channel per probe: the geodesic distance-to-goal delta at the probe, against the
        // bot's own. Perception of which directions make progress THROUGH the geometry -- a probe on the
        // far side of a wall shows a worse delta, so walls are implicit. Straight-line fallback when there
        // is no route field (live, while a goal's flood is still building) or the bot is off-graph mid-air.
        float dHere = route is not null ? route.DistanceAt(origin) : NavDistanceField.Unreachable;
        bool useRoute = dHere < NavDistanceField.Unreachable;
        if (!useRoute) dHere = (origin - goal).Length();

        float feetZ = NavDistanceField.FeetResolution ? origin.Z - NavDistanceField.OriginAboveFloor : origin.Z;
        int w = 0;
        for (int r = 0; r < ProbeRings; r++)
        {
            float radius = ProbeRadii[r];
            for (int d = 0; d < ProbeDirections; d++)
            {
                // Rotate the compass direction into the goal frame: (cos,sin) composed with (fx,fy).
                float cs = RingCos[d], sn = RingSin[d];
                float dx = fx * cs - fy * sn;
                float dy = fx * sn + fy * cs;
                var probe = new Vector3(origin.X + dx * radius, origin.Y + dy * radius, origin.Z);

                float dProbe = useRoute ? route!.DistanceAt(probe) : (probe - goal).Length();
                float delta = dProbe >= NavDistanceField.Unreachable
                    ? 1.5f
                    : Clamp((dProbe - dHere) / radius, -1.5f, 1.5f);

                if (TrySampleBelow(new Vector3(probe.X, probe.Y, feetZ), out FloorSpan s))
                {
                    // Floor height relative to the bot's own feet, in step-heights. Positive = a step up.
                    // Scaled by StepHeight rather than normalised over the map, so "one step" is always 1.0
                    // and the network reads the same number on a 512 qu map and a 8192 qu one.
                    dest[w++] = Clamp((s.FloorZ - origin.Z) / BotNavigation.StepHeight, -8f, 8f);
                    dest[w++] = Clamp(s.Clearance / (float)MinStandClearance, 0f, 4f);
                    dest[w++] = HazardScore(s);
                    dest[w++] = delta;
                }
                else
                {
                    // No column and no floor read the same to the policy, and should: both mean "do not walk
                    // there". The distinction (off-field versus a genuine hole) is a bake-coverage question,
                    // not a gameplay one.
                    dest[w++] = -8f;
                    dest[w++] = 0f;
                    dest[w++] = 1f;
                    dest[w++] = delta;
                }
            }
        }
    }

    /// <summary>
    /// Fused single-pass counterpart to <see cref="SampleRing"/> + <see cref="SampleRingAbove"/>: computes each
    /// probe coordinate, cell lookup and column scan once across all 24 probes, writing both the floor ring and
    /// the outer overhead ring with bit-identical results. Also reports <paramref name="routeValid"/> (true
    /// when <paramref name="route"/> is non-null and <paramref name="origin"/> is reachable in it).
    /// </summary>
    public void SampleRings(Vector3 origin, Vector3 forward, Span<float> floorDest, Span<float> upperDest,
        NavDistanceField? route, Vector3 goal, out bool routeValid)
    {
        if (floorDest.Length < ProbeFloats) throw new ArgumentException($"need {ProbeFloats} floats", nameof(floorDest));
        if (upperDest.Length < UpperProbeFloats) throw new ArgumentException($"need {UpperProbeFloats} floats", nameof(upperDest));

        float fx = forward.X, fy = forward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; }
        else { fx /= flen; fy /= flen; }

        SampleRingsPreNormalized(origin, fx, fy, floorDest, upperDest, route, goal, float.NaN, out routeValid);
    }

    internal void SampleRingsPreNormalized(Vector3 origin, float fx, float fy, Span<float> floorDest,
        Span<float> upperDest, NavDistanceField? route, Vector3 goal, float precomputedDHere, out bool routeValid)
    {
        float dHere = !float.IsNaN(precomputedDHere)
            ? precomputedDHere
            : (route is not null ? route.DistanceAt(origin) : NavDistanceField.Unreachable);
        bool useRoute = route is not null && dHere < NavDistanceField.Unreachable;
        routeValid = useRoute;
        if (!useRoute) dHere = (origin - goal).Length();

        float feetZ = NavDistanceField.FeetResolution ? origin.Z - NavDistanceField.OriginAboveFloor : origin.Z;
        float probeBelowZ = feetZ + BotNavigation.StepHeight;
        float probeAboveZ = origin.Z + BotNavigation.StepHeight * 2f;

        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;
        float[]? routeDist = useRoute ? route!.Buffer : null;
        int[]? routeStarts = useRoute ? route!.ColumnStarts : null;

        float[] radii = ProbeRadii;
        float[] cosTable = RingCos;
        float[] sinTable = RingSin;
        const float inv128 = 1f / 128f; // exact IEEE-754 power of two

        Span<float> dirX = stackalloc float[ProbeDirections];
        Span<float> dirY = stackalloc float[ProbeDirections];
        for (int d = 0; d < ProbeDirections; d++)
        {
            float cs = cosTable[d], sn = sinTable[d];
            dirX[d] = fx * cs - fy * sn;
            dirY[d] = fx * sn + fy * cs;
        }

        int wf = 0;
        int wu = 0;
        for (int r = 0; r < radii.Length; r++)
        {
            float radius = radii[r];
            bool sampleUpper = r >= UpperProbeRingStart;
            for (int d = 0; d < ProbeDirections; d++)
            {
                float px = origin.X + dirX[d] * radius;
                float py = origin.Y + dirY[d] * radius;

                int cx = (int)MathF.Floor((px - originX) * InvCellSize + 0.5f);
                int cy = (int)MathF.Floor((py - originY) * InvCellSize + 0.5f);

                if ((uint)cx < (uint)width && (uint)cy < (uint)height)
                {
                    int c = cy * width + cx;
                    int colStart = colStarts[c];
                    int colCount = colCounts[c];
                    int routeStart = useRoute ? routeStarts![c] : 0;

                    float dProbe = useRoute ? NavDistanceField.Unreachable : (new Vector3(px, py, origin.Z) - goal).Length();

                    bool hasBelow = false;
                    FloorSpan below = default;
                    bool hasAbove = false;
                    FloorSpan above = default;

                    for (int i = 0; i < colCount; i++)
                    {
                        ref readonly FloorSpan sp = ref spans[colStart + i];
                        short fz = sp.FloorZ;
                        if (sampleUpper && fz > probeAboveZ)
                        {
                            above = sp;
                            hasAbove = true;
                        }
                        else if (fz <= probeBelowZ)
                        {
                            below = sp;
                            hasBelow = true;
                            if (useRoute) dProbe = routeDist![routeStart + i];
                            break;
                        }
                    }

                    float delta = dProbe >= NavDistanceField.Unreachable
                        ? 1.5f
                        : Clamp((dProbe - dHere) / radius, -1.5f, 1.5f);

                    if (hasBelow)
                    {
                        floorDest[wf++] = Clamp((below.FloorZ - origin.Z) / BotNavigation.StepHeight, -8f, 8f);
                        floorDest[wf++] = Clamp(below.Clearance / (float)MinStandClearance, 0f, 4f);
                        floorDest[wf++] = HazardScore(in below);
                        floorDest[wf++] = delta;
                    }
                    else
                    {
                        floorDest[wf++] = -8f;
                        floorDest[wf++] = 0f;
                        floorDest[wf++] = 1f;
                        floorDest[wf++] = delta;
                    }

                    if (sampleUpper)
                    {
                        if (hasAbove)
                        {
                            upperDest[wu++] = Clamp((above.FloorZ - origin.Z) * inv128, 0f, 4f);
                            upperDest[wu++] = Clamp(above.Clearance / (float)MinStandClearance, 0f, 4f);
                            upperDest[wu++] = HazardScore(in above);
                        }
                        else
                        {
                            upperDest[wu++] = 4f;
                            upperDest[wu++] = 0f;
                            upperDest[wu++] = 0f;
                        }
                    }
                }
                else
                {
                    float dProbe = useRoute ? NavDistanceField.Unreachable : (new Vector3(px, py, origin.Z) - goal).Length();
                    float delta = dProbe >= NavDistanceField.Unreachable
                        ? 1.5f
                        : Clamp((dProbe - dHere) / radius, -1.5f, 1.5f);

                    floorDest[wf++] = -8f;
                    floorDest[wf++] = 0f;
                    floorDest[wf++] = 1f;
                    floorDest[wf++] = delta;

                    if (sampleUpper)
                    {
                        upperDest[wu++] = 4f;
                        upperDest[wu++] = 0f;
                        upperDest[wu++] = 0f;
                    }
                }
            }
        }
    }

    /// <summary>First ring index <see cref="SampleRingAbove"/> reads: the outer two radii only.</summary>
    public const int UpperProbeRingStart = 1;

    /// <summary>Floats <see cref="SampleRingAbove"/> writes: outer rings x directions x (height, clearance, hazard).</summary>
    public static int UpperProbeFloats => (ProbeRings - UpperProbeRingStart) * ProbeDirections * 3;

    /// <summary>
    /// The overhead counterpart of <see cref="SampleRing"/>: for the outer probe rings, the nearest
    /// walkable surface ABOVE the bot's level. The floor probes collapse each column to the bot's own
    /// storey, which left mezzanines, walkways and rocket-jumpable ledges invisible on exactly the
    /// multi-level maps the curriculum now trains on. The spans were always in the baked field; this reads
    /// them. The inner ring is skipped because directly overhead is already the proprioceptive clearance.
    /// </summary>
    public void SampleRingAbove(Vector3 origin, Vector3 forward, Span<float> dest)
    {
        if (dest.Length < UpperProbeFloats) throw new ArgumentException($"need {UpperProbeFloats} floats", nameof(dest));

        float fx = forward.X, fy = forward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; }
        else { fx /= flen; fy /= flen; }

        int w = 0;
        for (int r = UpperProbeRingStart; r < ProbeRings; r++)
        {
            float radius = ProbeRadii[r];
            for (int d = 0; d < ProbeDirections; d++)
            {
                float cs = RingCos[d], sn = RingSin[d];
                var probe = new Vector3(origin.X + (fx * cs - fy * sn) * radius,
                                        origin.Y + (fx * sn + fy * cs) * radius, origin.Z);
                if (TrySampleAbove(probe, out FloorSpan s))
                {
                    // Height in jump-relevant units: 128 qu is about one blaster jump, 4.0 the ceiling of
                    // anything reachable by movement tricks.
                    dest[w++] = Clamp((s.FloorZ - origin.Z) / 128f, 0f, 4f);
                    dest[w++] = Clamp(s.Clearance / (float)MinStandClearance, 0f, 4f);
                    dest[w++] = HazardScore(s);
                }
                else
                {
                    // Open sky. "Far away, no hazard" -- deliberately distinct from the floor probes
                    // sentinel, which means "do not walk there".
                    dest[w++] = 4f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                }
            }
        }
    }

    /// <summary>
    /// The lowest walkable span strictly ABOVE the bot at <paramref name="world"/> -- the surface a jump, a
    /// pad or a rocket jump could put it on. Two step-heights of margin keeps the bot's own floor (and the
    /// physics' small ground embed) out of the answer.
    /// </summary>
    public bool TrySampleAbove(Vector3 world, out FloorSpan span)
    {
        span = default;
        if (!TryCell(world, out int cx, out int cy)) return false;
        ReadOnlySpan<FloorSpan> col = Column(cx, cy);
        float floorAbove = world.Z + BotNavigation.StepHeight * 2f;
        bool found = false;
        // The column is stored in descending order, so keep overwriting while spans sit above the
        // threshold: the LAST hit is the lowest such span, the one the bot could actually reach first.
        for (int i = 0; i < col.Length; i++)
        {
            if (col[i].FloorZ <= floorAbove) break;
            span = col[i];
            found = true;
        }
        return found;
    }

    /// <summary>-1 (safe and standable) through +1 (lethal), the single hazard number a probe reports.</summary>
    public static float HazardScore(in FloorSpan s)
    {
        if (s.Has(NavContent.Lethal) || s.Has(NavContent.Void)) return 1f;
        if (s.Has(NavContent.Harmful)) return 0.5f;
        if (s.Has(NavContent.Water)) return 0.15f;
        return s.Has(NavContent.Standable) ? -1f : 0.25f;
    }

    // ---- 5x5 egocentric local terrain patch (Wave 14 R2, offsets 322..521) ----

    /// <summary>Grid dimension per axis for the egocentric local terrain patch.</summary>
    public const int PatchGridDim = 5;

    /// <summary>Total cells in the 5x5 egocentric local terrain patch.</summary>
    public const int PatchCells = PatchGridDim * PatchGridDim;

    /// <summary>Channels per local terrain patch cell.</summary>
    public const int PatchChannels = 8;

    /// <summary>Total floats written by <see cref="SampleLocalPatch"/> (25 cells x 8 channels = 200).</summary>
    public const int PatchFloats = PatchCells * PatchChannels;

    /// <summary>Egocentric axis offsets (qu) for both forward and right axes of the 5x5 patch.</summary>
    public static readonly float[] PatchAxisOffsets = { -96f, -48f, 0f, 48f, 96f };

    /// <summary>
    /// Fill <paramref name="dest"/> with the explicit unavailable representation (channel 0 = -1, channels 1..7 = 0)
    /// when no baked <see cref="NavField"/> is available.
    /// </summary>
    public static void FillUnavailableLocalPatch(Span<float> dest)
    {
        if (dest.Length < PatchFloats) throw new ArgumentException($"need {PatchFloats} floats", nameof(dest));
        dest[..PatchFloats].Clear();
        for (int i = 0; i < PatchCells; i++)
            dest[i * PatchChannels] = -1f;
    }

    /// <summary>
    /// Sample the 5x5 egocentric local terrain patch aligned to <paramref name="forward"/> into
    /// <paramref name="dest"/> (200 floats) using pure baked array reads with zero allocations and zero traces.
    /// </summary>
    public void SampleLocalPatch(Vector3 origin, Vector3 forward, Span<float> dest)
    {
        if (dest.Length < PatchFloats) throw new ArgumentException($"need {PatchFloats} floats", nameof(dest));

        float fx = forward.X, fy = forward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; }
        else { fx /= flen; fy /= flen; }

        SampleLocalPatchPreNormalized(origin, fx, fy, dest);
    }

    internal void SampleLocalPatchPreNormalized(Vector3 origin, float fx, float fy, Span<float> dest)
    {
        float feetZ = NavDistanceField.FeetResolution ? origin.Z - NavDistanceField.OriginAboveFloor : origin.Z;
        float probeBelowZ = feetZ + BotNavigation.StepHeight;

        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;
        float[] offsets = PatchAxisOffsets;

        const float inv256 = 1f / 256f;
        const float inv288 = 1f / 288f;

        // Egocentric frame basis: forward = (fx, fy), right = (fy, -fx) — identical to NeuralObservation.ToFrame.
        int w = 0;
        for (int r = 0; r < PatchGridDim; r++)
        {
            float fwd = offsets[r];
            float rowX = origin.X + fx * fwd;
            float rowY = origin.Y + fy * fwd;
            for (int c = 0; c < PatchGridDim; c++)
            {
                float right = offsets[c];
                float wx = rowX + fy * right;
                float wy = rowY - fx * right;

                int cx = (int)MathF.Floor((wx - originX) * InvCellSize + 0.5f);
                int cy = (int)MathF.Floor((wy - originY) * InvCellSize + 0.5f);
                if ((uint)cx >= (uint)width || (uint)cy >= (uint)height)
                {
                    dest[w++] = -1f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    continue;
                }

                int cell = cy * width + cx;
                int start = colStarts[cell];
                int count = colCounts[cell];
                int hit = -1;
                for (int i = 0; i < count; i++)
                {
                    if (spans[start + i].FloorZ <= probeBelowZ)
                    {
                        hit = start + i;
                        break;
                    }
                }

                if (hit < 0)
                {
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    dest[w++] = 0f;
                    continue;
                }

                ref readonly FloorSpan sp = ref spans[hit];
                byte bits = sp.Content;
                dest[w++] = 1f;
                dest[w++] = Clamp((sp.FloorZ - feetZ) * inv256, -1f, 1f);
                dest[w++] = Clamp((sp.CeilZ - sp.FloorZ) * inv288, 0f, 1f);
                dest[w++] = (bits & (byte)NavContent.Standable) != 0 ? 1f : 0f;
                dest[w++] = (bits & (byte)NavContent.Void) != 0 ? 1f : 0f;
                dest[w++] = (bits & (byte)NavContent.Lava) != 0
                    ? 1f
                    : ((bits & (byte)NavContent.Lethal) != 0 ? 0.5f : 0f);
                dest[w++] = (bits & (byte)NavContent.Slime) != 0
                    ? 1f
                    : ((bits & (byte)NavContent.Harmful) != 0 ? 0.5f : 0f);
                dest[w++] = (bits & (byte)NavContent.Water) != 0 ? 1f : 0f;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGridCell(
        float wx, float wy, float originX, float originY, int width, int height, out int cell)
    {
        float gx = (wx - originX) * InvCellSize + 0.5f;
        float gy = (wy - originY) * InvCellSize + 0.5f;
        if (!(gx >= 0f) || !(gy >= 0f))
        {
            cell = 0;
            return false;
        }
        int cx = (int)gx;
        int cy = (int)gy;
        if ((uint)cx >= (uint)width || (uint)cy >= (uint)height)
        {
            cell = 0;
            return false;
        }
        cell = cy * width + cx;
        return true;
    }

    // ---- Wave 18 W18-B: 32-float forward multi-arc landing, clearance & recovery (offsets 576..607) ----

    /// <summary>Number of forward landing trajectory arcs (continue 0/+30/-30, jump 0/+30/-30).</summary>
    public const int LandingArcCount = 6;

    /// <summary>Floats per landing trajectory tuple: (feasibility, time, relLandingZ, lateralSupport).</summary>
    public const int LandingArcChannels = 4;

    /// <summary>Directional safe clearance channels (left, right, forward, rear).</summary>
    public const int LandingClearanceFloats = 4;

    /// <summary>Nearest safe 5x5 recovery vector channels (fwd/96, right/96, dist/96, valid).</summary>
    public const int LandingRecoveryFloats = 4;

    /// <summary>Total floats written by <see cref="SampleLandingAndClearance"/> (24 + 4 + 4 = 32).</summary>
    public const int LandingFloats = LandingArcCount * LandingArcChannels + LandingClearanceFloats + LandingRecoveryFloats;

    private const float Cos30 = 0.8660254037844386f;
    private const float Sin30 = 0.5f;
    private const float MaxSafeDropHeight = 400f;
    private const NavContent UnsafeLandingMask =
        NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime | NavContent.Harmful;

    /// <summary>
    /// Fill <paramref name="dest"/> (32 floats) with the explicit no-field fallback representation:
    /// arcs unknown (0), clearances open (1), recovery invalid (0).
    /// </summary>
    public static void FillUnavailableLandingAndClearance(Span<float> dest)
    {
        if (dest.Length < LandingFloats) throw new ArgumentException($"need {LandingFloats} floats", nameof(dest));
        dest[..LandingFloats].Clear();
        dest[24] = 1f;
        dest[25] = 1f;
        dest[26] = 1f;
        dest[27] = 1f;
    }

    /// <summary>
    /// Zero-allocation swept hull overlap test against <see cref="LethalHurtBoxes"/> for a feet-anchored
    /// player hull <c>[-halfWidth..+halfWidth, -halfWidth..+halfWidth, 0..hullHeight]</c> moving from
    /// <paramref name="prevFeet"/> to <paramref name="curFeet"/>.
    /// </summary>
    internal bool SweptHullOverlapsLethalHurtBox(Vector3 prevFeet, Vector3 curFeet, float halfWidth, float hullHeight)
    {
        LethalHurtBox[] boxes = _lethalHurtBoxes;
        if (boxes.Length == 0)
            return false;

        float dx = curFeet.X - prevFeet.X;
        float dy = curFeet.Y - prevFeet.Y;
        float dz = curFeet.Z - prevFeet.Z;

        for (int i = 0; i < boxes.Length; i++)
        {
            ref readonly LethalHurtBox b = ref boxes[i];
            float minX = b.Mins.X - halfWidth;
            float maxX = b.Maxs.X + halfWidth;
            float minY = b.Mins.Y - halfWidth;
            float maxY = b.Maxs.Y + halfWidth;
            float minZ = b.Mins.Z - hullHeight;
            float maxZ = b.Maxs.Z;

            float tMin = 0f;
            float tMax = 1f;

            if (MathF.Abs(dx) < 1e-7f)
            {
                if (prevFeet.X < minX || prevFeet.X > maxX) continue;
            }
            else
            {
                float inv = 1f / dx;
                float t1 = (minX - prevFeet.X) * inv;
                float t2 = (maxX - prevFeet.X) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) continue;
            }

            if (MathF.Abs(dy) < 1e-7f)
            {
                if (prevFeet.Y < minY || prevFeet.Y > maxY) continue;
            }
            else
            {
                float inv = 1f / dy;
                float t1 = (minY - prevFeet.Y) * inv;
                float t2 = (maxY - prevFeet.Y) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) continue;
            }

            if (MathF.Abs(dz) < 1e-7f)
            {
                if (prevFeet.Z < minZ || prevFeet.Z > maxZ) continue;
            }
            else
            {
                float inv = 1f / dz;
                float t1 = (minZ - prevFeet.Z) * inv;
                float t2 = (maxZ - prevFeet.Z) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Zero-allocation stationary hull overlap test against <see cref="LethalHurtBoxes"/> at feet position.</summary>
    internal bool PointHullOverlapsLethalHurtBox(Vector3 feet, float halfWidth, float hullHeight)
    {
        LethalHurtBox[] boxes = _lethalHurtBoxes;
        if (boxes.Length == 0)
            return false;

        float fx = feet.X, fy = feet.Y, fz = feet.Z;
        for (int i = 0; i < boxes.Length; i++)
        {
            ref readonly LethalHurtBox b = ref boxes[i];
            if (fx >= b.Mins.X - halfWidth && fx <= b.Maxs.X + halfWidth
                && fy >= b.Mins.Y - halfWidth && fy <= b.Maxs.Y + halfWidth
                && fz >= b.Mins.Z - hullHeight && fz <= b.Maxs.Z)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Sample Wave 18 W18-B forward multi-arc landing perception (24 floats), directional safe clearances
    /// (4 floats: left, right, forward, rear), and nearest safe 5x5 recovery vector (4 floats) with zero
    /// allocations and pure baked array reads.
    /// </summary>
    public void SampleLandingAndClearance(
        Vector3 origin, Vector3 velocity, bool onGround, bool isDucked,
        float gravity, float jumpVelocity, float maxSpeed, Vector3 forward, Span<float> dest)
    {
        if (dest.Length < LandingFloats) throw new ArgumentException($"need {LandingFloats} floats", nameof(dest));
        float fx = forward.X, fy = forward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; }
        else { fx /= flen; fy /= flen; }

        SampleLandingAndClearancePreNormalized(origin, velocity, onGround, isDucked,
            gravity, jumpVelocity, maxSpeed, fx, fy, dest);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void SampleLandingAndClearancePreNormalized(
        Vector3 origin, Vector3 velocity, bool onGround, bool isDucked,
        float gravity, float jumpVelocity, float maxSpeed, float fx, float fy, Span<float> dest)
    {
        float feetZ = origin.Z - NavDistanceField.OriginAboveFloor;
        float hullH = isDucked ? 49f : 69f;
        float g = gravity > 1f ? gravity : 800f;
        float jv = jumpVelocity > 1f ? jumpVelocity : 260f;
        float runSpeed = maxSpeed > 1f ? maxSpeed : 360f;

        float baseFloorZ = TrySampleSpanBelowFast(origin.X, origin.Y, feetZ + BotNavigation.StepHeight, out FloorSpan curSpan)
            ? curSpan.FloorZ
            : feetZ;

        float vx = velocity.X, vy = velocity.Y;
        float rawXySpeed = MathF.Sqrt(vx * vx + vy * vy);
        float baseHx, baseHy, arcSpeed;
        if (rawXySpeed >= 20f)
        {
            float inv = 1f / rawXySpeed;
            baseHx = vx * inv;
            baseHy = vy * inv;
            arcSpeed = rawXySpeed;
        }
        else if (onGround)
        {
            baseHx = fx;
            baseHy = fy;
            arcSpeed = runSpeed;
        }
        else
        {
            if (rawXySpeed >= 1e-3f)
            {
                float inv = 1f / rawXySpeed;
                baseHx = vx * inv;
                baseHy = vy * inv;
            }
            else
            {
                baseHx = fx;
                baseHy = fy;
            }
            arcSpeed = rawXySpeed;
        }

        bool checkLiquid = Api.Services is not null && Api.Trace.HasLiquidBrushes;

        // Heading 0: 0 deg, Heading 1: +30 deg, Heading 2: -30 deg relative to base velocity heading.
        float h0x = baseHx, h0y = baseHy;
        float h1x = baseHx * Cos30 - baseHy * Sin30;
        float h1y = baseHx * Sin30 + baseHy * Cos30;
        float h2x = baseHx * Cos30 + baseHy * Sin30;
        float h2y = -baseHx * Sin30 + baseHy * Cos30;

        // 576..587: Continue along velocity (0, +30, -30 deg)
        if (onGround)
        {
            // W24-A: carry exact uncapped upward ramp velocity into continue and jump hypotheses while
            // keeping flat/downhill ground (velocity.Z <= 0) 100% bit-identical to legacy behavior.
            float initialVz = (float.IsFinite(velocity.Z) && velocity.Z > 30f) ? velocity.Z : 0f;
            float continueStartZ = initialVz > 0f ? MathF.Max(baseFloorZ, feetZ) : baseFloorZ;
            EvaluateGroundedContinueArc(origin.X, origin.Y, feetZ, continueStartZ, h0x, h0y, arcSpeed, initialVz, g, hullH, checkLiquid, dest.Slice(0, 4));
            EvaluateGroundedContinueArc(origin.X, origin.Y, feetZ, continueStartZ, h1x, h1y, arcSpeed, initialVz, g, hullH, checkLiquid, dest.Slice(4, 4));
            EvaluateGroundedContinueArc(origin.X, origin.Y, feetZ, continueStartZ, h2x, h2y, arcSpeed, initialVz, g, hullH, checkLiquid, dest.Slice(8, 4));

            // 588..599: Grounded jump hypotheses (0, +30, -30 deg)
            // PlayerPhysics.PlayerJump adds mjumpheight onto upward ramp velocity.Z (uncapped on ramps).
            float jumpVz = (float.IsFinite(velocity.Z) && velocity.Z > 0f) ? (velocity.Z + jv) : jv;
            EvaluateBallisticArc(origin.X, origin.Y, feetZ, h0x, h0y, arcSpeed, jumpVz, g, hullH, checkLiquid, dest.Slice(12, 4));
            EvaluateBallisticArc(origin.X, origin.Y, feetZ, h1x, h1y, arcSpeed, jumpVz, g, hullH, checkLiquid, dest.Slice(16, 4));
            EvaluateBallisticArc(origin.X, origin.Y, feetZ, h2x, h2y, arcSpeed, jumpVz, g, hullH, checkLiquid, dest.Slice(20, 4));
        }
        else
        {
            EvaluateBallisticArc(origin.X, origin.Y, feetZ, h0x, h0y, arcSpeed, velocity.Z, g, hullH, checkLiquid, dest.Slice(0, 4));
            EvaluateBallisticArc(origin.X, origin.Y, feetZ, h1x, h1y, arcSpeed, velocity.Z, g, hullH, checkLiquid, dest.Slice(4, 4));
            EvaluateBallisticArc(origin.X, origin.Y, feetZ, h2x, h2y, arcSpeed, velocity.Z, g, hullH, checkLiquid, dest.Slice(8, 4));

            // 588..599: Airborne jump hypotheses unavailable (0, 0, 0, 0)
            dest.Slice(12, 12).Clear();
        }

        // 600..603: Left, Right, Forward, Rear safe clearance in goal frame (4 samples @ 32, 64, 96, 128 qu / 128)
        float refFloorZ = onGround ? baseFloorZ : feetZ;
        dest[24] = SampleSafeClearanceRay(origin.X, origin.Y, refFloorZ, -fy, fx, hullH, checkLiquid);  // Left
        dest[25] = SampleSafeClearanceRay(origin.X, origin.Y, refFloorZ, fy, -fx, hullH, checkLiquid);  // Right
        dest[26] = SampleSafeClearanceRay(origin.X, origin.Y, refFloorZ, fx, fy, hullH, checkLiquid);   // Forward
        dest[27] = SampleSafeClearanceRay(origin.X, origin.Y, refFloorZ, -fx, -fy, hullH, checkLiquid); // Rear

        // 604..607: Nearest safe 5x5 recovery vector in goal frame: (fwd/96, right/96, dist/96, valid)
        SampleNearestSafeRecovery(origin.X, origin.Y, feetZ, vx, vy, fx, fy, hullH, checkLiquid, dest.Slice(28, 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TrySampleSpanBelowFast(float wx, float wy, float maxFloorZ, out FloorSpan span)
    {
        if (!TryGridCell(wx, wy, Origin.X, Origin.Y, Width, Height, out int cell))
        {
            span = default;
            return false;
        }
        int start = _columnStart[cell];
        int count = _columnCount[cell];
        FloorSpan[] spans = _spans;
        for (int i = 0; i < count; i++)
        {
            if (spans[start + i].FloorZ <= maxFloorZ)
            {
                span = spans[start + i];
                return true;
            }
        }
        span = default;
        return false;
    }

    private static bool IsLiquidHazardAt(float wx, float wy, float wz)
        => (Api.Trace.PointLiquidContents(new Vector3(wx, wy, wz)) & (SuperContents.Lava | SuperContents.Slime)) != 0;

    private bool IsColumnUnsafeUnderDrop(
        float wx, float wy, float refZ, float hullH, bool hasHurt, bool checkLiquid,
        float originX, float originY, int width, int height,
        int[] colStarts, byte[] colCounts, FloorSpan[] spans)
    {
        if (!TryGridCell(wx, wy, originX, originY, width, height, out int cell))
            return true;
        int count = colCounts[cell];
        if (count == 0)
            return true;
        int start = colStarts[cell];
        float probeMaxZ = refZ + BotNavigation.StepHeight;
        int hit = -1;
        for (int s = 0; s < count; s++)
        {
            if (spans[start + s].FloorZ <= probeMaxZ)
            {
                hit = start + s;
                break;
            }
        }
        if (hit < 0)
        {
            // No floor span at or below refZ + StepHeight: distinguish open air above pure void
            // beneath an overhead ceiling/bridge (unsafe!) from a solid vertical wall (safe).
            if (_boundWorld is not null
                && TryProbeOpenAirAndCeiling(wx, wy, refZ, refZ, hullH, out _, out bool hitBody))
            {
                return !hitBody;
            }
            return false;
        }
        ref readonly FloorSpan sp = ref spans[hit];
        if (sp.Has(UnsafeLandingMask) || !sp.Has(NavContent.Standable) || sp.Clearance < MinStandClearance)
            return true;
        if (refZ - sp.FloorZ > MaxSafeDropHeight)
            return true;
        if (hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(wx, wy, sp.FloorZ), 16f, hullH))
            return true;
        if (checkLiquid && IsLiquidHazardAt(wx, wy, sp.FloorZ + 8f))
            return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EvaluateGroundedContinueArc(
        float ox, float oy, float feetZ, float startFloorZ,
        float hx, float hy, float xySpeed, float initialVz, float gravity, float hullH, bool checkLiquid,
        Span<float> dest)
    {
        const float inv16 = 1f / 16f;
        const float inv512 = 1f / 512f;
        const float stepHeight = BotNavigation.StepHeight;
        bool hasHurt = _lethalHurtBoxes.Length > 0;
        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;

        float stepDist = xySpeed * inv16;
        float stepX = hx * stepDist;
        float stepY = hy * stepDist;

        float prevX = ox, prevY = oy, prevZ = startFloorZ, prevT = 0f;
        bool grounded = true;
        float fallStartT = 0f, fallStartZ = startFloorZ, fallStartVz = 0f;
        float climbVz = initialVz;
        float maxInferredClimbVz = xySpeed * 1.05f;
        int climbCell = TryGridCell(ox, oy, originX, originY, width, height, out int startCellIdx) ? startCellIdx : -1;
        int prevCell = -1;
        bool canSkipSameCell = !hasHurt && !checkLiquid;

        float px = ox, py = oy;
        for (int i = 1; i <= 16; i++)
        {
            float t = i * inv16;
            px += stepX;
            py += stepY;
            bool justLeftGround = false;

            if (grounded)
            {
                float curZ = prevZ;
                if (hasHurt && SweptHullOverlapsLethalHurtBox(new Vector3(prevX, prevY, prevZ), new Vector3(px, py, curZ), 16f, hullH))
                {
                    dest[0] = -1f; dest[1] = t; dest[2] = Clamp((curZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                    return;
                }
                if (checkLiquid && IsLiquidHazardAt(px, py, curZ + 8f))
                {
                    dest[0] = -1f; dest[1] = t; dest[2] = Clamp((curZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                    return;
                }

                if (!TryGridCell(px, py, originX, originY, width, height, out int cell))
                {
                    dest[0] = -1f; dest[1] = t; dest[2] = Clamp((curZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                    return;
                }

                if (canSkipSameCell && cell == prevCell && climbVz <= 30f)
                {
                    prevX = px;
                    prevY = py;
                    prevT = t;
                    continue;
                }

                int start = colStarts[cell];
                int count = colCounts[cell];
                int hit = -1;
                float probeMaxZ = curZ + stepHeight;
                for (int s = 0; s < count; s++)
                {
                    if (spans[start + s].FloorZ <= probeMaxZ)
                    {
                        hit = start + s;
                        break;
                    }
                }

                if (hit < 0)
                {
                    if (count > 0)
                    {
                        bool openAirUnderRoof = false;
                        if (_boundWorld is not null)
                        {
                            if (TryProbeOpenAirAndCeiling(px, py, curZ, curZ, hullH, out _, out bool hitBody))
                                openAirUnderRoof = !hitBody;
                        }
                        else if (spans[start + count - 1].FloorZ >= curZ + hullH)
                        {
                            openAirUnderRoof = true;
                        }

                        if (!openAirUnderRoof)
                        {
                            // Solid wall or impassable step strictly above curZ + StepHeight.
                            dest[0] = -0.5f; dest[1] = t; dest[2] = Clamp((curZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                            return;
                        }
                    }
                    // Empty column (void drop) or open air beneath an overhead roof: step off into ballistic launch.
                    grounded = false;
                    justLeftGround = true;
                    if (climbVz > 30f && xySpeed > 1f)
                    {
                        // A 32x32 player hull (+/-16 qu) remains supported by the ramp crest for up to 16 qu
                        // past the grid sample boundary before losing ground contact.
                        float dtEdge = Clamp(16f / xySpeed, 0f, inv16);
                        fallStartT = prevT + dtEdge;
                        fallStartZ = prevZ + climbVz * dtEdge;
                    }
                    else
                    {
                        fallStartT = prevT;
                        fallStartZ = prevZ;
                    }
                    fallStartVz = climbVz;
                    prevCell = -1;
                }
                else
                {
                    ref readonly FloorSpan sp = ref spans[hit];
                    // Convex ramp-crest separation: when climbing with upward velocity (climbVz > 30 qu/s) and
                    // transitioning off the sloped ramp onto a flat crest/plateau (SlopeDot >= 253) or downward
                    // surface (sp.FloorZ < prevZ - 2f), PlayerPhysics launches ballistically off the crest instead
                    // of snapping flat and zeroing climbVz. Never trigger inside the same starting sloped cell.
                    bool crestLaunch = climbVz > 30f
                        && cell != climbCell
                        && (sp.SlopeDot >= 253 || sp.FloorZ < prevZ - 2f);
                    if (!crestLaunch && curZ - sp.FloorZ <= stepHeight)
                    {
                        if (sp.Has(UnsafeLandingMask))
                        {
                            dest[0] = -1f; dest[1] = t; dest[2] = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                            return;
                        }
                        if (!sp.Has(NavContent.Standable) || sp.Clearance < MinStandClearance)
                        {
                            dest[0] = -0.5f; dest[1] = t; dest[2] = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                            return;
                        }
                        if (hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(px, py, sp.FloorZ), 16f, hullH))
                        {
                            dest[0] = -1f; dest[1] = t; dest[2] = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                            return;
                        }
                        // Only sloped ramp surfaces (SlopeDot < 253, i.e. normal.Z < ~0.992) impart upward
                        // velocity.Z in PlayerPhysics; flat stair steps (SlopeDot == 255) step positionally with vz = 0.
                        if (sp.FloorZ > prevZ && sp.SlopeDot < 253)
                            climbVz = MathF.Min(MathF.Max(climbVz, (sp.FloorZ - prevZ) * 16f), maxInferredClimbVz);
                        else if (cell != climbCell)
                            climbVz = 0f;
                        climbCell = cell;
                        prevX = px;
                        prevY = py;
                        prevZ = (climbVz > 30f && sp.SlopeDot < 253) ? MathF.Max(sp.FloorZ, prevZ) : sp.FloorZ;
                        prevT = t;
                        prevCell = cell;
                        continue;
                    }
                    // Stepped off a drop-off (> StepHeight below) or launched over a convex ramp crest.
                    grounded = false;
                    justLeftGround = true;
                    if (crestLaunch && sp.FloorZ > prevZ && climbVz > 30f)
                    {
                        float dtCrest = Clamp((sp.FloorZ - prevZ) / climbVz, 0f, inv16);
                        fallStartT = prevT + dtCrest;
                        fallStartZ = sp.FloorZ;
                    }
                    else if (climbVz > 30f && xySpeed > 1f)
                    {
                        float dtEdge = Clamp(16f / xySpeed, 0f, inv16);
                        fallStartT = prevT + dtEdge;
                        fallStartZ = prevZ + climbVz * dtEdge;
                    }
                    else
                    {
                        fallStartT = prevT;
                        fallStartZ = prevZ;
                    }
                    fallStartVz = climbVz;
                    prevCell = -1;
                }
            }

            // Ballistic continuation after stepping off a ledge or ramp crest.
            float ft = t - fallStartT;
            float pz = fallStartZ + fallStartVz * ft - 0.5f * gravity * ft * ft;
            float vzNow = fallStartVz - gravity * ft;

            if (justLeftGround && fallStartVz > 0f
                && TryGridCell(prevX, prevY, originX, originY, width, height, out int takeoffCell))
            {
                int tc = colCounts[takeoffCell];
                if (tc > 0)
                {
                    int ts = colStarts[takeoffCell];
                    float takeoffProbeZ = prevZ + stepHeight;
                    int tHit = -1;
                    for (int s = 0; s < tc; s++)
                    {
                        if (spans[ts + s].FloorZ <= takeoffProbeZ)
                        {
                            tHit = ts + s;
                            break;
                        }
                    }
                    if (tHit >= 0)
                    {
                        ref readonly FloorSpan tSp = ref spans[tHit];
                        float takeoffCeilZ = float.PositiveInfinity;
                        if (tSp.Clearance < MaxClearance)
                        {
                            if (prevZ + hullH <= tSp.CeilZ + 2f)
                                takeoffCeilZ = tSp.CeilZ;
                        }
                        else if (tHit > ts)
                        {
                            float deepCeil = ResolveDeepOverheadCeilZ(takeoffCell, tHit, tHit - 1, originX, originY, width, spans);
                            if (prevZ + hullH <= deepCeil + 2f)
                                takeoffCeilZ = deepCeil;
                        }
                        if (pz + hullH > takeoffCeilZ)
                        {
                            ApplyCeilingBonk(prevZ, ref pz, ref vzNow, takeoffCeilZ, hullH, gravity, inv16);
                            fallStartT = t;
                            fallStartZ = pz;
                            fallStartVz = vzNow;
                        }
                    }
                }
            }

            if (hasHurt && SweptHullOverlapsLethalHurtBox(new Vector3(prevX, prevY, prevZ), new Vector3(px, py, pz), 16f, hullH))
            {
                dest[0] = -1f; dest[1] = t; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                return;
            }
            if (checkLiquid && IsLiquidHazardAt(px, py, pz + 8f))
            {
                dest[0] = -1f; dest[1] = t; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                return;
            }

            if (TryGridCell(px, py, originX, originY, width, height, out int fCell))
            {
                int count = colCounts[fCell];
                if (count > 0)
                {
                    int start = colStarts[fCell];
                    float probeMaxZ = (prevZ > pz ? prevZ : pz) + stepHeight;
                    int hit = -1;
                    for (int s = 0; s < count; s++)
                    {
                        if (spans[start + s].FloorZ <= probeMaxZ)
                        {
                            hit = start + s;
                            break;
                        }
                    }

                    if (hit < 0)
                    {
                        bool openAirUnderCeiling = false;
                        float overheadCeilZ = float.PositiveInfinity;
                        if (_boundWorld is not null
                            && TryProbeOpenAirAndCeiling(px, py, prevZ, pz, hullH, out overheadCeilZ, out bool hitBody))
                        {
                            openAirUnderCeiling = !hitBody;
                        }

                        if (!openAirUnderCeiling || (fallStartVz <= 0f && pz + hullH > overheadCeilZ))
                        {
                            // Falling into a vertical cliff face over void/hazard drops straight into the pit (-1.0);
                            // hitting a solid wall over safe floor is a normal obstruction (-0.5).
                            bool pitDrop = IsColumnUnsafeUnderDrop(
                                prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                originX, originY, width, height, colStarts, colCounts, spans);
                            dest[0] = pitDrop ? -1f : -0.5f;
                            dest[1] = t;
                            dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                            dest[3] = 0f;
                            return;
                        }

                        if (fallStartVz > 0f && pz + hullH > overheadCeilZ)
                        {
                            if (prevZ + hullH <= overheadCeilZ + 2f)
                            {
                                ApplyCeilingBonk(prevZ, ref pz, ref vzNow, overheadCeilZ, hullH, gravity, inv16);
                                fallStartT = t;
                                fallStartZ = pz;
                                fallStartVz = vzNow;
                            }
                            else
                            {
                                bool pitDrop = IsColumnUnsafeUnderDrop(
                                    prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                    originX, originY, width, height, colStarts, colCounts, spans);
                                dest[0] = pitDrop ? -1f : -0.5f;
                                dest[1] = t;
                                dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                                dest[3] = 0f;
                                return;
                            }
                        }

                        prevX = px;
                        prevY = py;
                        prevZ = pz;
                        prevT = t;
                        continue;
                    }

                    ref readonly FloorSpan sp = ref spans[hit];
                    if (fallStartVz > 0f)
                    {
                        float colCeilZ = sp.Clearance < MaxClearance
                            ? sp.CeilZ
                            : (hit > start
                                ? ResolveDeepOverheadCeilZ(fCell, hit, hit - 1, originX, originY, width, spans)
                                : float.PositiveInfinity);
                        if (pz + hullH > colCeilZ)
                        {
                            if (prevZ + hullH <= colCeilZ + 2f)
                            {
                                ApplyCeilingBonk(prevZ, ref pz, ref vzNow, colCeilZ, hullH, gravity, inv16);
                                fallStartT = t;
                                fallStartZ = pz;
                                fallStartVz = vzNow;
                            }
                            else
                            {
                                bool pitDrop = IsColumnUnsafeUnderDrop(
                                    prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                    originX, originY, width, height, colStarts, colCounts, spans);
                                dest[0] = pitDrop ? -1f : -0.5f;
                                dest[1] = t;
                                dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                                dest[3] = 0f;
                                return;
                            }
                        }
                        else if (prevZ + hullH > colCeilZ + 2f)
                        {
                            bool pitDrop = IsColumnUnsafeUnderDrop(
                                prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                originX, originY, width, height, colStarts, colCounts, spans);
                            dest[0] = pitDrop ? -1f : -0.5f;
                            dest[1] = t;
                            dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                            dest[3] = 0f;
                            return;
                        }
                    }
                    else if (sp.Clearance < MaxClearance && prevZ + hullH > sp.CeilZ + 2f)
                    {
                        bool pitDrop = IsColumnUnsafeUnderDrop(
                            prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                            originX, originY, width, height, colStarts, colCounts, spans);
                        dest[0] = pitDrop ? -1f : -0.5f;
                        dest[1] = t;
                        dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                        dest[3] = 0f;
                        return;
                    }
                    if (sp.Clearance < MinStandClearance)
                    {
                        dest[0] = -0.5f; dest[1] = t; dest[2] = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                        return;
                    }

                    if (pz <= sp.FloorZ + 2f && (vzNow <= 0f || (fallStartVz <= 0f && pz <= sp.FloorZ)))
                    {
                        float denom = prevZ - pz;
                        float frac = denom > 1e-4f ? Clamp((prevZ - sp.FloorZ) / denom, 0f, 1f) : 1f;
                        float tLand = Clamp(prevT + frac * (t - prevT), 0f, 1f);
                        float relZ = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f);
                        bool hurtLand = hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(px, py, sp.FloorZ), 16f, hullH);
                        bool liqLand = checkLiquid && IsLiquidHazardAt(px, py, sp.FloorZ + 8f);
                        if (hurtLand || liqLand || sp.Has(UnsafeLandingMask))
                        {
                            dest[0] = -1f; dest[1] = tLand; dest[2] = relZ; dest[3] = 0f;
                            return;
                        }
                        float lat = ComputeLateralSupport(px, py, sp.FloorZ, hx, hy, hullH, checkLiquid);
                        dest[0] = sp.Has(NavContent.Standable) ? 1f : -0.5f;
                        dest[1] = tLand;
                        dest[2] = relZ;
                        dest[3] = lat;
                        return;
                    }
                }
            }

            prevX = px;
            prevY = py;
            prevZ = pz;
            prevT = t;
        }

        if (grounded)
        {
            float lat = ComputeLateralSupport(prevX, prevY, prevZ, hx, hy, hullH, checkLiquid);
            dest[0] = 1f;
            dest[1] = 1f;
            dest[2] = Clamp((prevZ - feetZ) * inv512, -1f, 1f);
            dest[3] = lat;
            return;
        }

        FinalizeAirborneArcEnd(prevX, prevY, prevZ, feetZ, hx, hy, hullH, hasHurt, checkLiquid, dest);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyCeilingBonk(
        float prevZ, ref float pz, ref float vzNow, float ceilZ, float hullH, float gravity, float dt)
    {
        float maxFeetZ = ceilZ - hullH;
        float dz = pz - prevZ;
        float frac = dz > 1e-4f ? Clamp((maxFeetZ - prevZ) / dz, 0f, 1f) : 0f;
        float rem = (1f - frac) * dt;
        pz = maxFeetZ - 0.5f * gravity * rem * rem;
        float bonkedVz = -gravity * rem;
        if (vzNow > bonkedVz)
            vzNow = bonkedVz;
    }

    private float ResolveDeepOverheadCeilZ(
        int cell, int hitIdx, int aboveIdx, float originX, float originY, int width, FloorSpan[] spans)
    {
        short[]? cache = _overheadCeilZ;
        if (cache is not null)
        {
            short cached = cache[hitIdx];
            if (cached != short.MinValue)
                return cached == short.MaxValue ? float.PositiveInfinity : cached;
        }

        CollisionWorld? world = _boundWorld;
        if (world is null)
            return spans[aboveIdx].FloorZ;

        if (cache is null)
        {
            var fresh = new short[spans.Length];
            Array.Fill(fresh, short.MinValue);
            cache = System.Threading.Interlocked.CompareExchange(ref _overheadCeilZ, fresh, null) ?? fresh;
        }

        int cy = cell / width;
        int cx = cell - cy * width;
        float wx = originX + cx * CellSize;
        float wy = originY + cy * CellSize;
        float zStart = spans[hitIdx].FloorZ + 2f;
        float zEnd = spans[aboveIdx].FloorZ;

        TraceService trace = t_ceilingTrace ??= new TraceService(world);
        if (!ReferenceEquals(trace.World, world))
            trace.SetCollisionWorld(world);

        short resolved = short.MaxValue;
        if (zEnd > zStart + 1f)
        {
            TraceResult tr = trace.Trace(
                new Vector3(wx, wy, zStart), Vector3.Zero, Vector3.Zero,
                new Vector3(wx, wy, zEnd), MoveFilter.WorldOnly, null);
            if (!tr.StartSolid && tr.Fraction < 1f)
                resolved = (short)Math.Clamp((int)MathF.Round(tr.EndPos.Z), short.MinValue + 1, short.MaxValue - 1);
            else if (tr.StartSolid)
                resolved = (short)Math.Clamp((int)MathF.Round(zStart), short.MinValue + 1, short.MaxValue - 1);
        }

        cache[hitIdx] = resolved;
        return resolved == short.MaxValue ? float.PositiveInfinity : resolved;
    }

    private bool TryProbeOpenAirAndCeiling(
        float wx, float wy, float prevZ, float pz, float hullH, out float ceilZ, out bool hitBody)
    {
        CollisionWorld? world = _boundWorld;
        if (world is null)
        {
            ceilZ = float.PositiveInfinity;
            hitBody = true;
            return false;
        }
        TraceService trace = t_ceilingTrace ??= new TraceService(world);
        if (!ReferenceEquals(trace.World, world))
            trace.SetCollisionWorld(world);

        float baseZ = (prevZ < pz ? prevZ : pz) + 4f;
        float topZ = (prevZ > pz ? prevZ : pz) + hullH;
        if (topZ < baseZ + 1f) topZ = baseZ + 1f;
        TraceResult tr = trace.Trace(
            new Vector3(wx, wy, baseZ), Vector3.Zero, Vector3.Zero,
            new Vector3(wx, wy, topZ), MoveFilter.WorldOnly, null);
        if (tr.StartSolid || tr.AllSolid)
        {
            hitBody = true;
            ceilZ = baseZ;
            return true;
        }
        hitBody = false;
        ceilZ = tr.Fraction < 1f ? tr.EndPos.Z : float.PositiveInfinity;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EvaluateBallisticArc(
        float ox, float oy, float feetZ,
        float hx, float hy, float xySpeed, float vz0, float gravity, float hullH, bool checkLiquid,
        Span<float> dest)
    {
        const float dt = 1f / 16f;
        const float inv512 = 1f / 512f;
        const float stepHeight = BotNavigation.StepHeight;
        bool hasHurt = _lethalHurtBoxes.Length > 0;
        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;

        float stepDist = xySpeed * dt;
        float stepX = hx * stepDist;
        float stepY = hy * stepDist;
        float halfGDt2 = 0.5f * gravity * dt * dt;
        float gDt = gravity * dt;

        // Probe takeoff column ceiling once so low ceilings directly overhead bonk during step 1
        // even if horizontal velocity carries the arc into an adjacent gap/pit cell before dt elapses.
        float startCeilZ = float.PositiveInfinity;
        if (vz0 > 0f && TryGridCell(ox, oy, originX, originY, width, height, out int startCell))
        {
            int sc = colCounts[startCell];
            if (sc > 0)
            {
                int ss = colStarts[startCell];
                float probeZ = feetZ + stepHeight;
                int sHit = -1;
                for (int s = 0; s < sc; s++)
                {
                    if (spans[ss + s].FloorZ <= probeZ)
                    {
                        sHit = ss + s;
                        break;
                    }
                }
                if (sHit >= 0)
                {
                    ref readonly FloorSpan sSp = ref spans[sHit];
                    if (sSp.Clearance < MaxClearance)
                    {
                        if (feetZ + hullH <= sSp.CeilZ + 2f)
                            startCeilZ = sSp.CeilZ;
                    }
                    else if (sHit > ss)
                    {
                        float deepCeil = ResolveDeepOverheadCeilZ(startCell, sHit, sHit - 1, originX, originY, width, spans);
                        if (feetZ + hullH <= deepCeil + 2f)
                            startCeilZ = deepCeil;
                    }
                }
            }
        }

        float prevX = ox, prevY = oy, prevZ = feetZ, prevT = 0f;
        float px = ox, py = oy;
        float vz = vz0;
        int lastCell = -1;
        int lastCount = 0;
        float lastFloorZ = 0f;
        float lastCeilZ = float.PositiveInfinity;
        bool canSkipSameCell = !hasHurt && !checkLiquid;

        for (int i = 1; i <= 16; i++)
        {
            float t = i * dt;
            px += stepX;
            py += stepY;

            // Incremental trajectory step (matches closed-form parabola when unclipped and accurately
            // continues the deflected downward trajectory after any ceiling bonk).
            float pz = prevZ + vz * dt - halfGDt2;
            float vzNow = vz - gDt;

            if (i == 1 && pz + hullH > startCeilZ)
            {
                ApplyCeilingBonk(prevZ, ref pz, ref vzNow, startCeilZ, hullH, gravity, dt);
            }

            if (hasHurt && SweptHullOverlapsLethalHurtBox(new Vector3(prevX, prevY, prevZ), new Vector3(px, py, pz), 16f, hullH))
            {
                dest[0] = -1f; dest[1] = t; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                return;
            }
            if (checkLiquid && IsLiquidHazardAt(px, py, pz + 8f))
            {
                dest[0] = -1f; dest[1] = t; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                return;
            }

            if (TryGridCell(px, py, originX, originY, width, height, out int cell))
            {
                if (canSkipSameCell && cell == lastCell && lastCount == 1
                    && pz > lastFloorZ + 2f && pz + hullH <= lastCeilZ)
                {
                    prevX = px;
                    prevY = py;
                    prevZ = pz;
                    prevT = t;
                    vz = vzNow;
                    continue;
                }

                int count = colCounts[cell];
                if (count > 0)
                {
                    int start = colStarts[cell];
                    float probeMaxZ = (prevZ > pz ? prevZ : pz) + stepHeight;
                    int hit = -1;
                    for (int s = 0; s < count; s++)
                    {
                        if (spans[start + s].FloorZ <= probeMaxZ)
                        {
                            hit = start + s;
                            break;
                        }
                    }

                    if (hit < 0)
                    {
                        bool openAirUnderCeiling = false;
                        float overheadCeilZ = float.PositiveInfinity;
                        if (_boundWorld is not null
                            && TryProbeOpenAirAndCeiling(px, py, prevZ, pz, hullH, out overheadCeilZ, out bool hitBody))
                        {
                            openAirUnderCeiling = !hitBody;
                        }

                        if (!openAirUnderCeiling)
                        {
                            bool pitDrop = IsColumnUnsafeUnderDrop(
                                prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                originX, originY, width, height, colStarts, colCounts, spans);
                            dest[0] = pitDrop ? -1f : -0.5f;
                            dest[1] = t;
                            dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                            dest[3] = 0f;
                            return;
                        }

                        if (pz + hullH > overheadCeilZ)
                        {
                            if (prevZ + hullH <= overheadCeilZ + 2f)
                            {
                                ApplyCeilingBonk(prevZ, ref pz, ref vzNow, overheadCeilZ, hullH, gravity, dt);
                            }
                            else
                            {
                                bool pitDrop = IsColumnUnsafeUnderDrop(
                                    prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                    originX, originY, width, height, colStarts, colCounts, spans);
                                dest[0] = pitDrop ? -1f : -0.5f;
                                dest[1] = t;
                                dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                                dest[3] = 0f;
                                return;
                            }
                        }

                        lastCell = -1;
                        prevX = px;
                        prevY = py;
                        prevZ = pz;
                        prevT = t;
                        vz = vzNow;
                        continue;
                    }

                    ref readonly FloorSpan sp = ref spans[hit];

                    // Check actual hull headroom against ceiling geometry along the arc.
                    // Fast path (O(1) array read): sp.CeilZ is exact whenever Clearance < MaxClearance.
                    // Deep pit beneath overhead span (Clearance >= MaxClearance && hit > start): O(1) cached lookup.
                    float colCeilZ = sp.Clearance < MaxClearance
                        ? sp.CeilZ
                        : (hit > start
                            ? ResolveDeepOverheadCeilZ(cell, hit, hit - 1, originX, originY, width, spans)
                            : float.PositiveInfinity);

                    if (pz + hullH > colCeilZ)
                    {
                        if (prevZ + hullH <= colCeilZ + 2f)
                        {
                            ApplyCeilingBonk(prevZ, ref pz, ref vzNow, colCeilZ, hullH, gravity, dt);
                        }
                        else
                        {
                            bool pitDrop = IsColumnUnsafeUnderDrop(
                                prevX, prevY, prevZ, hullH, hasHurt, checkLiquid,
                                originX, originY, width, height, colStarts, colCounts, spans);
                            dest[0] = pitDrop ? -1f : -0.5f;
                            dest[1] = t;
                            dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f);
                            dest[3] = 0f;
                            return;
                        }
                    }

                    if (sp.Clearance < MinStandClearance)
                    {
                        dest[0] = -0.5f; dest[1] = t; dest[2] = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
                        return;
                    }

                    if (pz <= sp.FloorZ + 2f && (vzNow <= 0f || pz <= sp.FloorZ))
                    {
                        float denom = prevZ - pz;
                        float frac = denom > 1e-4f ? Clamp((prevZ - sp.FloorZ) / denom, 0f, 1f) : 1f;
                        float tLand = Clamp(prevT + frac * (t - prevT), 0f, 1f);
                        float relZ = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f);

                        bool hurtLand = hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(px, py, sp.FloorZ), 16f, hullH);
                        bool liqLand = checkLiquid && IsLiquidHazardAt(px, py, sp.FloorZ + 8f);
                        if (hurtLand || liqLand || sp.Has(UnsafeLandingMask))
                        {
                            dest[0] = -1f; dest[1] = tLand; dest[2] = relZ; dest[3] = 0f;
                            return;
                        }

                        float lat = ComputeLateralSupport(px, py, sp.FloorZ, hx, hy, hullH, checkLiquid);
                        dest[0] = sp.Has(NavContent.Standable) ? 1f : -0.5f;
                        dest[1] = tLand;
                        dest[2] = relZ;
                        dest[3] = lat;
                        return;
                    }

                    lastCell = cell;
                    lastCount = count;
                    lastFloorZ = sp.FloorZ;
                    lastCeilZ = colCeilZ;
                }
                else
                {
                    lastCell = -1;
                }
            }
            else
            {
                lastCell = -1;
            }

            prevX = px;
            prevY = py;
            prevZ = pz;
            prevT = t;
            vz = vzNow;
        }

        FinalizeAirborneArcEnd(prevX, prevY, prevZ, feetZ, hx, hy, hullH, hasHurt, checkLiquid, dest);
    }

    private void FinalizeAirborneArcEnd(
        float px, float py, float pz, float feetZ,
        float hx, float hy, float hullH, bool hasHurt, bool checkLiquid,
        Span<float> dest)
    {
        const float inv512 = 1f / 512f;
        if (!TryGridCell(px, py, Origin.X, Origin.Y, Width, Height, out int cell))
        {
            dest[0] = -1f; dest[1] = 1f; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
            return;
        }

        int start = _columnStart[cell];
        int count = _columnCount[cell];
        if (count == 0)
        {
            dest[0] = -1f; dest[1] = 1f; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
            return;
        }

        FloorSpan[] spans = _spans;
        int hit = -1;
        float probeMaxZ = pz + BotNavigation.StepHeight;
        for (int s = 0; s < count; s++)
        {
            if (spans[start + s].FloorZ <= probeMaxZ)
            {
                hit = start + s;
                break;
            }
        }

        if (hit < 0)
        {
            dest[0] = -0.5f; dest[1] = 1f; dest[2] = Clamp((pz - feetZ) * inv512, -1f, 1f); dest[3] = 0f;
            return;
        }

        ref readonly FloorSpan sp = ref spans[hit];
        float relZ = Clamp((sp.FloorZ - feetZ) * inv512, -1f, 1f);
        bool hurtEnd = hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(px, py, sp.FloorZ), 16f, hullH);
        bool liqEnd = checkLiquid && IsLiquidHazardAt(px, py, sp.FloorZ + 8f);
        if (hurtEnd || liqEnd || sp.Has(UnsafeLandingMask) || (pz - sp.FloorZ > MaxSafeDropHeight))
        {
            dest[0] = -1f; dest[1] = 1f; dest[2] = relZ; dest[3] = 0f;
            return;
        }
        if (!sp.Has(NavContent.Standable) || sp.Clearance < MinStandClearance)
        {
            dest[0] = -0.5f; dest[1] = 1f; dest[2] = relZ; dest[3] = 0f;
            return;
        }

        // Still airborne at 1.0 s above reachable safe ground -> indeterminate (0.0).
        float lat = ComputeLateralSupport(px, py, sp.FloorZ, hx, hy, hullH, checkLiquid);
        dest[0] = 0f;
        dest[1] = 1f;
        dest[2] = relZ;
        dest[3] = lat;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float ComputeLateralSupport(
        float px, float py, float landZ, float hx, float hy, float hullH, bool checkLiquid)
    {
        float lx = -hy * 32f, ly = hx * 32f;
        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;
        bool hasHurt = _lethalHurtBoxes.Length > 0;
        float probeMaxZ = landZ + BotNavigation.StepHeight;
        int safe = 0;

        for (int side = -1; side <= 1; side += 2)
        {
            float sx = px + lx * side;
            float sy = py + ly * side;
            if (!TryGridCell(sx, sy, originX, originY, width, height, out int cell))
                continue;
            int start = colStarts[cell];
            int count = colCounts[cell];
            int hit = -1;
            for (int s = 0; s < count; s++)
            {
                if (spans[start + s].FloorZ <= probeMaxZ)
                {
                    hit = start + s;
                    break;
                }
            }
            if (hit < 0)
                continue;
            ref readonly FloorSpan sp = ref spans[hit];
            if (!sp.Has(NavContent.Standable) || sp.Has(UnsafeLandingMask) || sp.Clearance < MinStandClearance)
                continue;
            if (MathF.Abs(sp.FloorZ - landZ) > BotNavigation.JumpStepHeight)
                continue;
            if (hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(sx, sy, sp.FloorZ), 16f, hullH))
                continue;
            if (checkLiquid && IsLiquidHazardAt(sx, sy, sp.FloorZ + 8f))
                continue;
            safe++;
        }
        return safe * 0.5f;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float SampleSafeClearanceRay(
        float ox, float oy, float baseFloorZ, float dx, float dy, float hullH, bool checkLiquid)
    {
        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;
        bool hasHurt = _lethalHurtBoxes.Length > 0;

        float stepX = dx * 32f, stepY = dy * 32f;
        float prevX = ox, prevY = oy, prevFloorZ = baseFloorZ;
        float px = ox, py = oy;
        int safeSteps = 0;

        for (int k = 1; k <= 4; k++)
        {
            px += stepX;
            py += stepY;

            if (!TryGridCell(px, py, originX, originY, width, height, out int cell))
                break;
            int start = colStarts[cell];
            int count = colCounts[cell];
            float probeMaxZ = prevFloorZ + BotNavigation.StepHeight;
            int hit = -1;
            for (int s = 0; s < count; s++)
            {
                if (spans[start + s].FloorZ <= probeMaxZ)
                {
                    hit = start + s;
                    break;
                }
            }
            if (hit < 0)
                break;
            ref readonly FloorSpan sp = ref spans[hit];
            if (!sp.Has(NavContent.Standable) || sp.Has(UnsafeLandingMask) || sp.Clearance < MinStandClearance)
                break;
            if (prevFloorZ - sp.FloorZ > BotNavigation.JumpStepHeight)
                break;
            if (hasHurt && SweptHullOverlapsLethalHurtBox(
                    new Vector3(prevX, prevY, prevFloorZ), new Vector3(px, py, sp.FloorZ), 16f, hullH))
                break;
            if (checkLiquid && IsLiquidHazardAt(px, py, sp.FloorZ + 8f))
                break;

            safeSteps = k;
            prevX = px;
            prevY = py;
            prevFloorZ = sp.FloorZ;
        }

        return safeSteps * 0.25f;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void SampleNearestSafeRecovery(
        float ox, float oy, float feetZ, float vx, float vy, float fx, float fy,
        float hullH, bool checkLiquid, Span<float> dest)
    {
        // Projected near-future position in goal frame: (fwd, right) clamped into the 5x5 neighborhood.
        float vFwd = vx * fx + vy * fy;
        float vRight = vx * fy - vy * fx;
        float projFwd = Clamp(vFwd * 0.25f, -96f, 96f);
        float projRight = Clamp(vRight * 0.25f, -96f, 96f);

        float originX = Origin.X, originY = Origin.Y;
        int width = Width, height = Height;
        int[] colStarts = _columnStart;
        byte[] colCounts = _columnCount;
        FloorSpan[] spans = _spans;
        float[] offsets = PatchAxisOffsets;
        bool hasHurt = _lethalHurtBoxes.Length > 0;
        float probeBelowZ = feetZ + BotNavigation.StepHeight;
        float minFloorZ = feetZ - BotNavigation.JumpStepHeight;

        // O(1) exact optimal-first fast-path: the single 5x5 cell closest to (projFwd, projRight) with
        // smaller-origSq tie-breaking is mathematically guaranteed to be the unique global minimum when safe.
        int r0 = projFwd < -72f ? 0 : projFwd < -24f ? 1 : projFwd <= 24f ? 2 : projFwd <= 72f ? 3 : 4;
        int c0 = projRight < -72f ? 0 : projRight < -24f ? 1 : projRight <= 24f ? 2 : projRight <= 72f ? 3 : 4;
        {
            float fwd0 = offsets[r0];
            float right0 = offsets[c0];
            float wx0 = ox + fx * fwd0 + fy * right0;
            float wy0 = oy + fy * fwd0 - fx * right0;
            if (TryGridCell(wx0, wy0, originX, originY, width, height, out int cell0))
            {
                int start0 = colStarts[cell0];
                int count0 = colCounts[cell0];
                int hit0 = -1;
                for (int s = 0; s < count0; s++)
                {
                    if (spans[start0 + s].FloorZ <= probeBelowZ)
                    {
                        hit0 = start0 + s;
                        break;
                    }
                }
                if (hit0 >= 0)
                {
                    ref readonly FloorSpan sp0 = ref spans[hit0];
                    if (sp0.Has(NavContent.Standable)
                        && !sp0.Has(UnsafeLandingMask | NavContent.Water)
                        && sp0.Clearance >= MinStandClearance
                        && sp0.FloorZ >= minFloorZ
                        && (!hasHurt || !PointHullOverlapsLethalHurtBox(new Vector3(wx0, wy0, sp0.FloorZ), 16f, hullH))
                        && (!checkLiquid || !IsLiquidHazardAt(wx0, wy0, sp0.FloorZ + 8f)))
                    {
                        const float inv96Fast = 1f / 96f;
                        dest[0] = fwd0 * inv96Fast;
                        dest[1] = right0 * inv96Fast;
                        dest[2] = MathF.Sqrt(fwd0 * fwd0 + right0 * right0) * inv96Fast;
                        dest[3] = 1f;
                        return;
                    }
                }
            }
        }

        float bestScore = float.PositiveInfinity;
        float bestOriginDistSq = float.PositiveInfinity;
        float bestFwd = 0f, bestRight = 0f;
        bool found = false;

        for (int r = 0; r < PatchGridDim; r++)
        {
            float fwd = offsets[r];
            float rowX = ox + fx * fwd;
            float rowY = oy + fy * fwd;
            float df = fwd - projFwd;
            float dfSq = df * df;
            float fwdSq = fwd * fwd;
            for (int c = 0; c < PatchGridDim; c++)
            {
                float right = offsets[c];
                float dr = right - projRight;
                float score = dfSq + dr * dr;
                float origSq = fwdSq + right * right;
                if (score > bestScore + 1e-4f || (MathF.Abs(score - bestScore) <= 1e-4f && origSq >= bestOriginDistSq))
                    continue;

                float wx = rowX + fy * right;
                float wy = rowY - fx * right;
                if (!TryGridCell(wx, wy, originX, originY, width, height, out int cell))
                    continue;
                int start = colStarts[cell];
                int count = colCounts[cell];
                int hit = -1;
                for (int s = 0; s < count; s++)
                {
                    if (spans[start + s].FloorZ <= probeBelowZ)
                    {
                        hit = start + s;
                        break;
                    }
                }
                if (hit < 0)
                    continue;
                ref readonly FloorSpan sp = ref spans[hit];
                if (!sp.Has(NavContent.Standable) || sp.Has(UnsafeLandingMask | NavContent.Water))
                    continue;
                if (sp.Clearance < MinStandClearance || sp.FloorZ < minFloorZ)
                    continue;
                if (hasHurt && PointHullOverlapsLethalHurtBox(new Vector3(wx, wy, sp.FloorZ), 16f, hullH))
                    continue;
                if (checkLiquid && IsLiquidHazardAt(wx, wy, sp.FloorZ + 8f))
                    continue;

                bestScore = score;
                bestOriginDistSq = origSq;
                bestFwd = fwd;
                bestRight = right;
                found = true;
            }
        }

        if (!found)
        {
            dest[0] = 0f; dest[1] = 0f; dest[2] = 0f; dest[3] = 0f;
            return;
        }

        const float inv96 = 1f / 96f;
        dest[0] = bestFwd * inv96;
        dest[1] = bestRight * inv96;
        dest[2] = MathF.Sqrt(bestFwd * bestFwd + bestRight * bestRight) * inv96;
        dest[3] = 1f;
    }

    // ---- the probe pattern ----

    /// <summary>Probe radii in Quake units: one stride, one jump, one bunnyhop-second.</summary>
    public static readonly float[] ProbeRadii = { 48f, 144f, 352f };

    public static int ProbeRings => ProbeRadii.Length;
    public const int ProbeDirections = 8;

    /// <summary>Floats <see cref="SampleRing"/> writes: rings x directions x (height, clearance, hazard).</summary>
    public static int ProbeFloats => ProbeRings * ProbeDirections * 4;

    private static readonly float[] RingCos = BuildCos();
    private static readonly float[] RingSin = BuildSin();

    private static float[] BuildCos()
    {
        var a = new float[ProbeDirections];
        for (int i = 0; i < ProbeDirections; i++) a[i] = MathF.Cos(i * MathF.Tau / ProbeDirections);
        return a;
    }

    private static float[] BuildSin()
    {
        var a = new float[ProbeDirections];
        for (int i = 0; i < ProbeDirections; i++) a[i] = MathF.Sin(i * MathF.Tau / ProbeDirections);
        return a;
    }
}
