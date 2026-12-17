// Action camera (T79) — what "the room the player is in" means, on maps with and without PVS.
//
// Design note. The action camera keeps its shot while the followed player stays in one room and cuts when they
// move to another (planning/specs/demo-replay-and-spectator.md §8 "Action camera"). A room is an ID, so the
// director can compare "the room the player is in" with "the room the camera is in" without knowing geometry:
//
//   - A BSP with vis data: the room is the PVS CLUSTER of the point (IWorldQuery.ClusterAt). Clusters are what
//     the map compiler already split the level into along its structural walls, so they are rooms or slices of
//     a room. A large hall split into several clusters is handled by the director, not here: a camera in a
//     neighbouring cluster that the PVS says is visible AND that sees the player through a WIDE opening
//     (WideSight, the same width rule as the flood below) scores as if it were in the player's room, so a re-pick
//     after the player walks across a cluster line keeps it (ActionCamTests pins the walk across a split hall).
//   - No PVS (.vmap maps, unvised BSPs, where ClusterAt is -1 everywhere): rooms are FLOODED from traces. Space
//     is cut into a lattice of Cell-sized cubes; each cube has a probe point in open space; two neighbouring
//     probes are in the same room when the opening between them is WIDE — the centre ray and four rays offset by
//     0.45·Cell across the shared face are all clear. A doorway narrower than about 115 units, or lower, blocks
//     some of the offset rays and separates the rooms; an archway as wide as the cell does not. The room ID is
//     the smallest packed cell index in the flooded component, so every point of a room gets the same ID however
//     it is reached.
//   - Open space. A flood stops as soon as it has found more than MaxFloodCells cells: the component is LARGE (an
//     outdoor area, a big arena). Whether a component is large does not depend on where the flood started (every
//     start inside it finds more than the cap), so every cell the flood reached is remembered as large, and a large
//     area's room is the fixed BLOCK (LargeBlockCells cells a side, 1024 qu) its cell lies in — a pure function of
//     the cell. The director needs no single ID for an open area: a camera that sees the player through wide-open
//     space scores as being in their room anyway (above), so crossing a block line re-scores the shot and keeps
//     it. (Before 2026-12-17 a truncated flood took the smallest cell IDs it reached, which depended on the start:
//     every step across open ground was a "new room" and, after the dwell, a cut.)
//
// Cost. A flood is bounded by the cap (MaxFloodCells cells, each a probe of up to six traces and up to three new
// faces of five rays: about 2,000 traces at worst, typically a few hundred) and the memo keeps every cell it
// reached, so a flood runs once per room, or once per cap-sized patch of open ground, per map. The director asks
// for the PLAYER's room only (candidate anchors are judged by WideSight, never flooded), and the interactive
// director allows FloodBudget new floods per frame (a teleport-every-tick recording cannot flood the whole map in
// one frame); the time-pure one has no budget, because an answer must not depend on frame timing.
//
// Determinism. Every answer is a pure function of the world: the memo below only stores what a fresh flood
// would compute (a complete flood gives every cell of its component the same ID, which any other start inside
// the component also finds; a truncated one only marks cells large, which is true from any start), so query order
// never changes a result. Each face is traced in one canonical direction (from the cell with the smaller packed
// index), so a BSP whose traces are not symmetric (a ray that starts on a brush edge) still answers the same
// whichever side a flood reached the face from. That is what lets the time-pure action camera (camera paths,
// capture) ask for rooms at arbitrary times in any order. A deferred answer (FloodBudget spent) is Unknown and is
// not memoized.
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

    /// <summary>A component with more cells than this is LARGE (open space): its room is a fixed block, not a flooded
    /// ID (see the file note). Also the bound on one flood's cost.</summary>
    public const int MaxFloodCells = 128;

    /// <summary>A large area's room: blocks of this many cells a side (1024 qu).</summary>
    public const int LargeBlockCells = 8;

    /// <summary>Offset of the four side rays that test an opening's width, as a fraction of <see cref="Cell"/>.</summary>
    public const float OpeningOffset = 0.45f;

    /// <summary>SUPERCONTENTS_SOLID.</summary>
    public const int ContentsSolid = 1;

    /// <summary>Flood room IDs carry this bit so they never collide with a PVS cluster number.</summary>
    private const long FloodTag = 1L << 62;

    /// <summary>A large area's block IDs carry this bit as well (they never collide with a flooded room's cell).</summary>
    private const long LargeTag = 1L << 61;

    // _cellRoom value for a cell of a large component: its room is its block (LargeRoom).
    private const long LargeMark = -2;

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

    /// <summary>
    /// New floods still allowed before <see cref="RoomAt"/> answers <see cref="Unknown"/> for a point whose room is
    /// not memoized yet (it does not flood, and remembers nothing, so a later call with budget floods it). The
    /// interactive director sets a small value per frame; unlimited by default (the time-pure director, tests).
    /// </summary>
    public int FloodBudget { get; set; } = int.MaxValue;

    /// <summary>True when the last <see cref="RoomAt"/> answered <see cref="Unknown"/> only because
    /// <see cref="FloodBudget"/> was spent (the answer must not be cached as the point's room).</summary>
    public bool LastDeferred { get; private set; }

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
        LastDeferred = false;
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
            return known == LargeMark ? LargeRoom(start) : known;
        if (FloodBudget <= 0)
        {
            LastDeferred = true;
            return Unknown;
        }
        if (FloodBudget != int.MaxValue)
            FloodBudget--;

        // Breadth-first over open edges, six-connected, in a fixed neighbour order: deterministic. It stops at the
        // first cell beyond the cap: the component is large, whatever else it holds.
        _queue.Clear();
        _seen.Clear();
        _queue.Enqueue(start);
        _seen.Add(start);
        long min = start;
        bool complete = true;
        while (complete && _queue.Count > 0)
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
                    break;
                }
                _seen.Add(next);
                _queue.Enqueue(next);
            }
        }

        if (!complete)
        {
            // Large: true of every cell reached, from any start (see the file note).
            foreach (long cell in _seen)
                _cellRoom[cell] = LargeMark;
            return LargeRoom(start);
        }
        long room = FloodTag | min;
        foreach (long cell in _seen)
            _cellRoom[cell] = room;
        return room;
    }

    /// <summary>The room of a cell in a large component: its fixed block.</summary>
    private static long LargeRoom(long cell)
    {
        Unpack(cell, out int x, out int y, out int z);
        return FloodTag | LargeTag | Pack(FloorDiv(x, LargeBlockCells), FloorDiv(y, LargeBlockCells), FloorDiv(z, LargeBlockCells));
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>
    /// True when <paramref name="from"/> sees <paramref name="to"/> through a WIDE opening, by the flood's width
    /// rule: the centre ray, one ray raised by 0.45·<see cref="Cell"/>, and at least one of two rays shifted
    /// sideways by as much, all parallel, all clear (one side may be a wall the player runs along). Through a
    /// doorway narrower than about 115 units, or lower, it is false; across open floor, or across a cluster line in
    /// a hall, it is true. Four or five traces.
    /// </summary>
    public static bool WideSight(IWorldQuery world, Vector3 from, Vector3 to)
    {
        if (!ClearRay(world, from, to))
            return false;
        Vector3 d = to - from;
        var flat = new Vector3(d.X, d.Y, 0f);
        if (flat.LengthSquared() < 1f)
            return true; // straight above or below: no opening to be narrow
        flat = Vector3.Normalize(flat);
        var side = new Vector3(-flat.Y, flat.X, 0f) * (OpeningOffset * Cell);
        var up = new Vector3(0f, 0f, OpeningOffset * Cell);
        return ClearRay(world, from + up, to + up)
               && (ClearRay(world, from + side, to + side) || ClearRay(world, from - side, to - side));
    }

    private static bool ClearRay(IWorldQuery world, Vector3 a, Vector3 b)
    {
        CameraTraceResult tr = world.TraceLine(a, b);
        return !tr.StartSolid && !tr.Hit && tr.ZonesCrossed == 0;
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
        // Canonical direction: always from the smaller packed index, whichever side the flood came from.
        if (b < a)
            (a, b) = (b, a);
        var key = (a, b);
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
