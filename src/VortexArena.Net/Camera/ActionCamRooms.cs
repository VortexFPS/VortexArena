// Action camera (T79) — what "the room the player is in" means, on maps with and without PVS.
//
// Design note. The action camera keeps its shot while the followed player stays in one room and cuts when they
// move to another (planning/specs/demo-replay-and-spectator.md §8 "Action camera"). A room is an ID, so the
// director can compare "the room the player is in" with "the room the camera is in" without knowing geometry:
//
//   - A BSP with vis data: the room is the PVS CLUSTER of the point (IWorldQuery.ClusterAt). Clusters are what
//     the map compiler already split the level into along its structural walls, so they are rooms or slices of
//     a room. A large hall split into several clusters is handled by the director, not here: a camera in a
//     neighbouring cluster that the PVS says is visible AND that has a clear line of sight still frames the
//     player (the "relaxed" tier of ActionCamDirector's scoring), so walking across a cluster line does not cut.
//   - No PVS (.vmap maps, unvised BSPs, where ClusterAt is -1 everywhere): rooms are FLOODED from traces. Space
//     is cut into a lattice of Cell-sized cubes; each cube has a probe point in open space; two neighbouring
//     probes are in the same room when the opening between them is WIDE — the centre ray and four rays offset by
//     0.45·Cell across the shared face are all clear. A doorway narrower than about 115 units, or lower, blocks
//     some of the offset rays and separates the rooms; an archway as wide as the cell does not. The room ID is
//     the smallest packed cell index in the flooded component, so every point of a room gets the same ID however
//     it is reached. A flood stops at MaxFloodCells; a component larger than that (open outdoor maps) gets the
//     smallest index among the cells it reached, which varies with the start — such a space is then several
//     overlapping "rooms" whose borders the director's dwell hysteresis absorbs.
//
// Determinism. Every answer is a pure function of the world: the memo below only stores what a fresh flood
// would compute (a COMPLETE flood gives every cell of its component the same ID, which any other start inside
// the component also finds), so query order never changes a result. That is what lets the time-pure action
// camera (camera paths, capture) ask for rooms at arbitrary times in any order.
//
// Warpzones are not rooms: a flood edge whose ray crosses a warpzone is closed (the far side is another place).
using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Net.Camera;

/// <summary>
/// [T79] Room identity for the action camera: the PVS cluster when the map has PVS, else a trace-flooded room.
/// Not thread-safe (one per director). Call <see cref="Reset"/> when the map changes.
/// </summary>
public sealed class ActionCamRooms
{
    /// <summary>No room: the point is in solid, outside the map, or the flood found no open probe near it.</summary>
    public const long Unknown = -1;

    /// <summary>Lattice cell edge for the trace flood, Quake units. About a player and a half: small enough that a
    /// corridor is its own run of cells, large enough that a room is a few dozen cells (flood cost).</summary>
    public const float Cell = 128f;

    /// <summary>The most cells one flood visits (see the file note on open maps).</summary>
    public const int MaxFloodCells = 256;

    /// <summary>Offset of the four side rays that test an opening's width, as a fraction of <see cref="Cell"/>.</summary>
    public const float OpeningOffset = 0.45f;

    /// <summary>SUPERCONTENTS_SOLID.</summary>
    public const int ContentsSolid = 1;

    /// <summary>Flood room IDs carry this bit so they never collide with a PVS cluster number.</summary>
    private const long FloodTag = 1L << 62;

    private const int AxisBias = 1 << 19;  // cell coordinates are packed as 20-bit unsigned after this bias
    private const int MemoCap = 200_000;    // entries per cache before it is dropped wholesale (bounded memory)

    private static readonly Vector3 ProbeMins = new(-8f, -8f, -8f);
    private static readonly Vector3 ProbeMaxs = new(8f, 8f, 8f);

    private readonly Dictionary<long, Vector3?> _probe = new();
    private readonly Dictionary<(long, long), bool> _open = new();
    private readonly Dictionary<long, long> _cellRoom = new();
    private readonly Queue<long> _queue = new();
    private readonly HashSet<long> _seen = new();

    /// <summary>Number of trace-flood traces issued since the last <see cref="Reset"/> (a test and profiling aid).</summary>
    public long FloodTraces { get; private set; }

    /// <summary>Forget every flooded room (the map changed: the memo describes the previous level).</summary>
    public void Reset()
    {
        _probe.Clear();
        _open.Clear();
        _cellRoom.Clear();
        FloodTraces = 0;
    }

    /// <summary>True for a real room ID (not <see cref="Unknown"/>).</summary>
    public static bool Known(long room) => room != Unknown;

    /// <summary>True when <paramref name="room"/> came from the trace flood rather than the PVS.</summary>
    public static bool IsFlooded(long room) => room != Unknown && (room & FloodTag) != 0;

    /// <summary>The room containing <paramref name="point"/>, or <see cref="Unknown"/>.</summary>
    public long RoomAt(IWorldQuery world, Vector3 point)
    {
        if (!IsFinite(point))
            return Unknown;
        if (world.HasPvs)
        {
            int cluster = world.ClusterAt(point);
            return cluster >= 0 ? cluster : Unknown;
        }
        return FloodRoomAt(world, point);
    }

    private long FloodRoomAt(IWorldQuery world, Vector3 point)
    {
        TrimMemo();
        long start = StartCell(world, point);
        if (start == Unknown)
            return Unknown;
        if (_cellRoom.TryGetValue(start, out long known))
            return known;

        // Breadth-first over open edges, six-connected, in a fixed neighbour order: deterministic.
        _queue.Clear();
        _seen.Clear();
        _queue.Enqueue(start);
        _seen.Add(start);
        long min = start;
        bool complete = true;
        while (_queue.Count > 0)
        {
            long cell = _queue.Dequeue();
            if (cell < min)
                min = cell;
            Unpack(cell, out int x, out int y, out int z);
            for (int n = 0; n < 6; n++)
            {
                (int dx, int dy, int dz) = Neighbour(n);
                long next = Pack(x + dx, y + dy, z + dz);
                if (_seen.Contains(next) || !Open(world, cell, next, n))
                    continue;
                if (_seen.Count >= MaxFloodCells)
                {
                    complete = false;
                    continue;
                }
                _seen.Add(next);
                _queue.Enqueue(next);
            }
        }

        long room = FloodTag | min;
        if (complete)
        {
            foreach (long cell in _seen)
                _cellRoom[cell] = room;
        }
        else
            _cellRoom[start] = room; // a truncated flood depends on where it started: memo the start only
        return room;
    }

    /// <summary>The cell to flood from: the point's own cell when its probe is open and visible from the point,
    /// else the first of the 26 neighbours (fixed order) whose probe is.</summary>
    private long StartCell(IWorldQuery world, Vector3 point)
    {
        int cx = CellCoord(point.X), cy = CellCoord(point.Y), cz = CellCoord(point.Z);
        long own = Pack(cx, cy, cz);
        if (Probe(world, own) is { } p0 && Clear(world, point, p0))
            return own;
        for (int dz = -1; dz <= 1; dz++)
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0 && dz == 0)
                continue;
            long cell = Pack(cx + dx, cy + dy, cz + dz);
            if (Probe(world, cell) is { } p && Clear(world, point, p))
                return cell;
        }
        return Unknown;
    }

    /// <summary>A cell's probe: its centre, or the centre nudged a quarter cell down/up, whichever is open first.</summary>
    private Vector3? Probe(IWorldQuery world, long cell)
    {
        if (_probe.TryGetValue(cell, out Vector3? cached))
            return cached;
        Unpack(cell, out int x, out int y, out int z);
        var centre = new Vector3((x + 0.5f) * Cell, (y + 0.5f) * Cell, (z + 0.5f) * Cell);
        Vector3? found = null;
        ReadOnlySpan<float> nudges = stackalloc float[] { 0f, -0.25f, 0.25f };
        foreach (float n in nudges)
        {
            Vector3 p = centre + new Vector3(0f, 0f, n * Cell);
            FloodTraces++;
            if ((world.PointContents(p) & ContentsSolid) != 0)
                continue;
            FloodTraces++;
            if (world.TraceBox(p, ProbeMins, ProbeMaxs, p).StartSolid)
                continue;
            found = p;
            break;
        }
        _probe[cell] = found;
        return found;
    }

    /// <summary>Whether the face between <paramref name="a"/> and neighbour <paramref name="b"/> is a wide opening.</summary>
    private bool Open(IWorldQuery world, long a, long b, int neighbour)
    {
        var key = a < b ? (a, b) : (b, a);
        if (_open.TryGetValue(key, out bool cached))
            return cached;
        bool open = false;
        if (Probe(world, a) is { } pa && Probe(world, b) is { } pb && Clear(world, pa, pb))
        {
            // Four side rays across the shared face, parallel to the centre ray: the opening must be wide AND high.
            (Vector3 u, Vector3 v) = FaceAxes(neighbour);
            float o = OpeningOffset * Cell;
            open = Clear(world, pa + u * o, pb + u * o) && Clear(world, pa - u * o, pb - u * o)
                   && Clear(world, pa + v * o, pb + v * o) && Clear(world, pa - v * o, pb - v * o);
        }
        _open[key] = open;
        return open;
    }

    private bool Clear(IWorldQuery world, Vector3 a, Vector3 b)
    {
        FloodTraces++;
        CameraTraceResult tr = world.TraceLine(a, b);
        return !tr.StartSolid && !tr.Hit && tr.ZonesCrossed == 0;
    }

    private void TrimMemo()
    {
        if (_probe.Count > MemoCap || _open.Count > MemoCap || _cellRoom.Count > MemoCap)
            Reset();
    }

    private static (int, int, int) Neighbour(int n) => n switch
    {
        0 => (1, 0, 0),
        1 => (-1, 0, 0),
        2 => (0, 1, 0),
        3 => (0, -1, 0),
        4 => (0, 0, 1),
        _ => (0, 0, -1),
    };

    private static (Vector3, Vector3) FaceAxes(int neighbour) => neighbour switch
    {
        0 or 1 => (Vector3.UnitY, Vector3.UnitZ),
        2 or 3 => (Vector3.UnitX, Vector3.UnitZ),
        _ => (Vector3.UnitX, Vector3.UnitY),
    };

    private static int CellCoord(float v) => (int)MathF.Floor(v / Cell);

    private static long Pack(int x, int y, int z)
        => ((long)((x + AxisBias) & 0xFFFFF) << 40) | ((long)((y + AxisBias) & 0xFFFFF) << 20) | (long)((z + AxisBias) & 0xFFFFF);

    private static void Unpack(long cell, out int x, out int y, out int z)
    {
        x = (int)((cell >> 40) & 0xFFFFF) - AxisBias;
        y = (int)((cell >> 20) & 0xFFFFF) - AxisBias;
        z = (int)(cell & 0xFFFFF) - AxisBias;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
