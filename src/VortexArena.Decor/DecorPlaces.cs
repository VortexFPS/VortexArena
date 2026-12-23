using System.Numerics;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// The places of a map and what can be seen from each. A place is a room, or part of one where a room so large that it
/// holds much of the map narrows to a neck. Whatever paints a map paints whole places, so that no room is left half done.
/// </summary>
internal sealed class DecorPlaces
{
    /// <summary>What a player sees from one spot: how much of the view each surface fills. Place is where the player stands.</summary>
    internal readonly record struct Sight(int Place, (int Run, float Share)[] Seen);

    // A room with more than this share of the walls may be more than one place.
    private const float Large = .24f;
    // How far a room has to narrow, against the smaller of the two spaces, before the neck divides it.
    private const float Neck = .8f;
    // A space that opens into the next over this much of its own cross-section is part of it.
    private const float Open = .4f;
    // Spots to look from, and how many ways to look from each. More of either moves no area on the maps tried.
    private const int Eyes = 900, Looks = 128;

    private readonly InterpretedMap _map;
    private readonly float _size;
    private readonly int _x, _y, _z, _nx, _ny, _nz;
    // The place of every cell of air, and one below: zero is solid.
    private readonly ushort[] _cells = [];
    private readonly Dictionary<int, int> _rooms = [];
    private readonly HashSet<int> _parted = [];
    private readonly Dictionary<int, int> _runs = [];
    private readonly List<int> _room = [];

    public int Count => _room.Count;
    public float[] Volume { get; private set; } = [];
    /// <summary>Visible walls, floors and ceilings, weighted by how much of a view they fill.</summary>
    public float[] Mass { get; private set; } = [];
    public Vector3[] Centre { get; private set; } = [];
    /// <summary>The level most of the floor lies at.</summary>
    public float[] Floor { get; private set; } = [];
    /// <summary>From the floor to the ceiling, over most of the floor.</summary>
    public float[] Height { get; private set; } = [];
    /// <summary>Views from all over the ground of the map.</summary>
    public IReadOnlyList<Sight> Sights { get; private set; } = [];
    public int RoomOf(int place) => _room[place];

    public DecorPlaces(InterpretedMap map)
    {
        _map = map;
        _size = _map.Voxels.CellSize;
        foreach (var r in _map.Rooms.Where(r => !r.Ignored).OrderBy(r => r.Id)) { _rooms[r.Id] = _room.Count; _room.Add(r.Id); }
        foreach (int id in _map.Surfaces.Where(s => !s.Ignored).Select(s => s.RoomId).Distinct().Order())
            if (!_rooms.ContainsKey(id)) { _rooms[id] = _room.Count; _room.Add(id); }
        var runs = _map.Surfaces.Where(r => !r.Ignored && r.Area > 64).OrderBy(r => r.Id).ToArray();
        var cells = _map.Voxels.Cells;
        if (cells.Count > 0)
        {
            var (x, y, z) = (int.MaxValue, int.MaxValue, int.MaxValue);
            var (ex, ey, ez) = (int.MinValue, int.MinValue, int.MinValue);
            foreach (var c in cells.Keys)
            {
                x = Math.Min(x, c.X); y = Math.Min(y, c.Y); z = Math.Min(z, c.Z);
                ex = Math.Max(ex, c.X); ey = Math.Max(ey, c.Y); ez = Math.Max(ez, c.Z);
            }
            // One empty cell all round saves every neighbour a bounds check.
            (_x, _y, _z, _nx, _ny, _nz) = (x - 1, y - 1, z - 1, ex - x + 3, ey - y + 3, ez - z + 3);
            _cells = new ushort[_nx * _ny * _nz];
            var walls = new float[_cells.Length];
            foreach (var (c, air) in cells)
                if (_rooms.TryGetValue(air.RoomId, out int p))
                {
                    int i = Index(c);
                    _cells[i] = (ushort)(p + 1);
                    walls[i] = air.WallDistance;
                }
            float whole = runs.Sum(Weight);
            foreach (var room in runs.GroupBy(r => r.RoomId).Where(g => g.Sum(Weight) > whole * Large).OrderBy(g => g.Key)) Part(room.Key, walls);
        }
        Measure(runs);
    }

    /// <summary>How much of what a player sees a surface is: walls stand in view, floors and ceilings are seen at a slant.</summary>
    internal static float Weight(InterpretedSurfaceRun r) => r.Area * (r.Class is SurfaceClass.Wall or SurfaceClass.Slope ? 1 : r.Class == SurfaceClass.Floor ? .5f : .3f);

    public int Of(InterpretedSurfaceRun run) => _runs.TryGetValue(run.Id, out int p) ? p : At(run.RoomId, run.Center + run.Normal * 24);

    /// <summary>The place of a point that is known to lie in a room, or on its edge.</summary>
    public int At(int room, Vector3 p)
    {
        int whole = _rooms.GetValueOrDefault(room);
        if (!_parted.Contains(room)) return whole;
        return Near(p, i => _room[_cells[i] - 1] == room) is >= 0 and var i ? _cells[i] - 1 : whole;
    }

    /// <summary>The cell of air at a point or within three cells of it that passes a test, or -1.</summary>
    private int Near(Vector3 p, Func<int, bool> fits)
    {
        var c = _map.Voxels.WorldToVoxel(p);
        if (Inside(c) && Index(c) is var here && _cells[here] != 0 && fits(here)) return here;
        int best = -1, least = int.MaxValue;
        for (int dz = -3; dz <= 3; dz++)
        for (int dy = -3; dy <= 3; dy++)
        for (int dx = -3; dx <= 3; dx++)
        {
            int far = dx * dx + dy * dy + dz * dz;
            var at = new VoxelCoord(c.X + dx, c.Y + dy, c.Z + dz);
            if (far >= least || !Inside(at)) continue;
            int i = Index(at);
            if (_cells[i] == 0 || !fits(i)) continue;
            best = i;
            least = far;
        }
        return best;
    }

    private bool Inside(VoxelCoord c) => c.X > _x && c.Y > _y && c.Z > _z && c.X < _x + _nx - 1 && c.Y < _y + _ny - 1 && c.Z < _z + _nz - 1;
    private int Index(VoxelCoord c) => ((c.Z - _z) * _ny + c.Y - _y) * _nx + c.X - _x;
    private Vector3 Middle(int i) => new Vector3(i % _nx + _x + .5f, i / _nx % _ny + _y + .5f, i / _nx / _ny + _z + .5f) * _size;
    private int[] Steps => [1, -1, _nx, -_nx, _nx * _ny, -_nx * _ny];

    // Floods a room from its widest spots down. Two floods that meet in a neck stay apart, and those that meet in the open are one.
    private void Part(int room, float[] walls)
    {
        ushort mine = (ushort)(_rooms[room] + 1);
        var air = new List<int>();
        for (int i = 0; i < _cells.Length; i++) if (_cells[i] == mine) air.Add(i);
        if (air.Count < 512) return;
        int[] steps = Steps;
        var order = air.ToArray();
        var keys = Array.ConvertAll(order, i => -walls[i]);
        Array.Sort(keys, order, Comparer<float>.Default);
        // Cells of one width go in their own order, or the outcome would depend on the sorting.
        for (int from = 0; from < order.Length;)
        {
            int to = from + 1;
            while (to < order.Length && keys[to] == keys[from]) to++;
            Array.Sort(order, from, to - from);
            from = to;
        }
        // The flood each cell belongs to, and one below: zero is dry.
        var basin = new int[_cells.Length];
        var root = new List<int>();
        var peak = new List<float>();
        var size = new List<int>();
        int Find(int b) { while (root[b] != b) b = root[b] = root[root[b]]; return b; }
        void Join(int a, int b)
        {
            a = Find(a); b = Find(b);
            if (a == b) return;
            if (peak[a] < peak[b] || peak[a] == peak[b] && a > b) (a, b) = (b, a);
            root[b] = a;
            size[a] += size[b];
        }
        foreach (int i in order)
        {
            int mineNow = -1;
            foreach (int s in steps)
            {
                int n = basin[i + s] - 1;
                if (n < 0) continue;
                n = Find(n);
                if (mineNow < 0) mineNow = n;
                else if (n != mineNow && walls[i] > Neck * Math.Min(peak[n], peak[mineNow])) { Join(n, mineNow); mineNow = Find(n); }
                else if (peak[n] > peak[mineNow]) mineNow = n;
            }
            if (mineNow < 0)
            {
                mineNow = root.Count;
                root.Add(mineNow);
                peak.Add(walls[i]);
                size.Add(0);
            }
            basin[i] = mineNow + 1;
            size[mineNow]++;
        }
        // Alcoves and stairs go with what they open into, and so does any space that is open along much of its side.
        var doors = new Dictionary<(int A, int B), int>();
        static (int A, int B) Pair(int a, int b) => a < b ? (a, b) : (b, a);
        foreach (int i in order)
            for (int s = 0; s < 6; s += 2)
                if (basin[i + steps[s]] - 1 is >= 0 and var n && Find(n) is var b && Find(basin[i] - 1) is var a && a != b)
                    doors[Pair(a, b)] = doors.GetValueOrDefault(Pair(a, b)) + 1;
        while (true)
        {
            float Share((int A, int B) d) => doors[d] / MathF.Pow(Math.Min(size[d.A], size[d.B]), 2 / 3f);
            var next = doors.Keys.Where(d => Math.Min(size[d.A], size[d.B]) < order.Length * .07f || Share(d) > Open)
                .OrderByDescending(Share).ThenBy(d => d).Cast<(int A, int B)?>().FirstOrDefault();
            if (next is not { } pair) break;
            Join(pair.A, pair.B);
            doors.Remove(pair);
            foreach (var (d, count) in doors.Where(d => Find(d.Key.A) != d.Key.A || Find(d.Key.B) != d.Key.B).ToArray())
            {
                doors.Remove(d);
                var key = Pair(Find(d.A), Find(d.B));
                if (key.A != key.B) doors[key] = doors.GetValueOrDefault(key) + count;
            }
        }
        var parts = Enumerable.Range(0, root.Count).Where(b => Find(b) == b).OrderByDescending(b => size[b]).ThenBy(b => b).ToArray();
        if (parts.Length < 2) return;
        _parted.Add(room);
        var name = new Dictionary<int, ushort>();
        foreach (int b in parts)
        {
            if (name.Count == 0) { name[b] = mine; continue; }
            _room.Add(room);
            name[b] = (ushort)_room.Count;
        }
        foreach (int i in order) _cells[i] = name[Find(basin[i] - 1)];
    }

    /// <summary>
    /// The place a surface belongs to. A high wall may stand in the open air above several rooms, and is then part of the one whose
    /// floor lies below it.
    /// </summary>
    private int Home(InterpretedSurfaceRun r)
    {
        int whole = _rooms.GetValueOrDefault(r.RoomId), down = r.Class == SurfaceClass.Floor ? 0 : _nx * _ny;
        if (_cells.Length == 0 || down == 0 && !_parted.Contains(r.RoomId)) return whole;
        var votes = new Dictionary<int, float>();
        void Vote(Vector3 p, float weight)
        {
            int i = Near(p, i => _room[_cells[i] - 1] == r.RoomId), v = whole;
            if (i >= 0)
            {
                while (down > 0 && _cells[i - down] != 0) i -= down;
                v = _cells[i] - 1;
            }
            votes[v] = votes.GetValueOrDefault(v) + weight;
        }
        foreach (var p in r.Polygons)
        {
            var middle = p.Aggregate(Vector3.Zero, (a, b) => a + b) / p.Length;
            float area = 0;
            for (int i = 2; i < p.Length; i++) area += Vector3.Cross(p[i - 1] - p[0], p[i] - p[0]).Length();
            foreach (var corner in p) Vote(Vector3.Lerp(corner, middle, .3f) + r.Normal * _size, area / (p.Length + 1));
            Vote(middle + r.Normal * _size, area / (p.Length + 1));
        }
        if (votes.Count == 0) Vote(r.Center + r.Normal * _size, 1);
        return votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key).First().Key;
    }

    /// <summary>Looks around from spots all over the ground, about as high as a player's eyes.</summary>
    private void Look(InterpretedSurfaceRun[] runs)
    {
        var spots = new List<(int Cell, Vector3 Eye)>();
        int below = _nx * _ny;
        for (int i = below; i < _cells.Length; i++)
        {
            if (_cells[i] == 0 || _cells[i - below] != 0) continue;
            var c = new VoxelCoord(i % _nx + _x, i / _nx % _ny + _y, i / _nx / _ny + _z);
            if (!_map.Voxels.TryGetCell(c, out var air) || air.InLiquid || air.FloorHeight > _size * 1.5f || air.FloorHeight + air.ClearanceHeight < 60) continue;
            var at = _map.Voxels.VoxelCenter(c);
            spots.Add((i, at with { Z = at.Z - air.FloorHeight + 54 }));
        }
        if (spots.Count == 0) return;
        // A warpzone shows the room it leads to, which should match like any other room behind an opening.
        static IEnumerable<LightTrace.Triangle> Fan(Vector3[] p, int k) => Enumerable.Range(2, Math.Max(0, p.Length - 2)).Select(i => new LightTrace.Triangle(p[0], p[i - 1], p[i], k));
        var trace = new LightTrace(runs.SelectMany((r, k) => r.Polygons.SelectMany(p => Fan(p, k)))
            .Concat(_map.Passages.SelectMany((w, k) => w.Window.SelectMany(p => Fan(p, runs.Length + k)))));
        var ways = new Vector3[Looks];
        for (int i = 0; i < Looks; i++)
        {
            // Nobody looks at the sky or at their own feet.
            float z = .8f * (1 - 2 * (i + .5f) / Looks), flat = MathF.Sqrt(1 - z * z);
            var (sin, cos) = MathF.SinCos(i * 2.399963f);
            ways[i] = new(flat * cos, flat * sin, z);
        }
        var views = new Sight[Math.Min(Eyes, spots.Count)];
        Parallel.For(0, views.Length, k =>
        {
            var (cell, eye) = spots[(int)((k + .5f) * spots.Count / views.Length)];
            var seen = new Dictionary<int, float>();
            float all = 0;
            foreach (var look in ways)
            {
                if (!trace.Trace(eye, look, 12_000, out var hit)) continue;
                var (from, way, distance) = (eye, look, hit.Distance);
                // Two warpzones may face each other, so look through a few of them and no more.
                for (int turn = 0; hit.Payload >= runs.Length && turn < 3; turn++)
                {
                    var through = _map.Passages[hit.Payload - runs.Length].Through;
                    if (Vector3.Dot(way, through.InForward) >= 0) break;
                    (from, way) = (through.TransformOrigin(from + way * hit.Distance), through.Rotate(way));
                    from += way;
                    if (!trace.Trace(from, way, 12_000 - distance, out hit)) { hit = hit with { Payload = int.MaxValue }; break; }
                    distance += hit.Distance;
                }
                if (hit.Payload >= runs.Length) continue;
                // Another part of the map may look different in the distance. What stands close by should match.
                float weight = 1 / (1 + distance * distance / (600 * 600));
                seen[hit.Payload] = seen.GetValueOrDefault(hit.Payload) + weight;
                all += weight;
            }
            views[k] = new(_cells[cell] - 1, all < 2 ? [] : [.. seen.OrderBy(v => v.Key).Select(v => (runs[v.Key].Id, v.Value / all))]);
        });
        Sights = [.. views.Where(v => v.Seen.Length > 0)];
    }

    private void Measure(InterpretedSurfaceRun[] runs)
    {
        int n = Count;
        (Volume, Mass, Centre, Floor, Height) = (new float[n], new float[n], new Vector3[n], new float[n], new float[n]);
        if (_cells.Length > 0) Look(runs);
        var home = new int[runs.Length];
        Parallel.For(0, runs.Length, k => home[k] = Home(runs[k]));
        for (int k = 0; k < runs.Length; k++)
        {
            _runs[runs[k].Id] = home[k];
            Mass[home[k]] += Weight(runs[k]);
        }
        if (_cells.Length > 0)
        {
            var levels = new List<(float Z, float High)>[n];
            for (int p = 0; p < n; p++) levels[p] = [];
            foreach (var (c, air) in _map.Voxels.Cells)
            {
                int p = _cells[Index(c)] - 1;
                if (p < 0) continue;
                var at = _map.Voxels.VoxelCenter(c);
                Volume[p]++;
                Centre[p] += at;
                if (air.FloorHeight <= _size * 1.5f) levels[p].Add((at.Z - air.FloorHeight, air.FloorHeight + air.ClearanceHeight));
            }
            for (int p = 0; p < n; p++)
            {
                if (Volume[p] == 0) continue;
                Centre[p] /= Volume[p];
                Volume[p] *= _size * _size * _size;
                static float Median(IEnumerable<float> all) { var s = all.Order().ToArray(); return s.Length == 0 ? 0 : s[s.Length / 2]; }
                Floor[p] = Median(levels[p].Select(l => l.Z));
                Height[p] = Median(levels[p].Select(l => l.High));
            }
        }
        foreach (var (id, p) in _rooms)
        {
            if (Volume[p] > 0 || _map.FindRoom(id) is not { } r) continue;
            var size = r.BoundsMax - r.BoundsMin;
            (Volume[p], Centre[p], Floor[p], Height[p]) = (Math.Max(1, size.X * size.Y * size.Z), r.Center, r.FloorZ, r.AverageHeight);
        }
    }

    /// <summary>
    /// How far every spot of the map is from the nearest of several others, on the way a player takes. Null where there is no air to walk through.
    /// </summary>
    public Func<Vector3, float>? Ways(IEnumerable<Vector3> from)
    {
        if (_cells.Length == 0) return null;
        var far = new int[_cells.Length];
        Array.Fill(far, int.MaxValue);
        var queue = new Queue<int>();
        foreach (var p in from)
            if (Near(p, _ => true) is >= 0 and var i && far[i] != 0) { far[i] = 0; queue.Enqueue(i); }
        if (queue.Count == 0) return null;
        int[] steps = Steps;
        var jumps = Jumps();
        void Reach(int cell, int steps)
        {
            if (_cells[cell] != 0 && far[cell] == int.MaxValue) { far[cell] = steps; queue.Enqueue(cell); }
        }
        while (queue.TryDequeue(out int i))
        {
            foreach (int s in steps) Reach(i + s, far[i] + 1);
            foreach (int to in jumps[i]) Reach(to, far[i] + 1);
        }
        return p => Near(p, i => far[i] != int.MaxValue) is >= 0 and var at ? far[at] * _size : float.NaN;
    }

    // The cells in front of each warpzone, and the ones a player is in after a step through it.
    private ILookup<int, int> Jumps()
    {
        var all = new HashSet<(int From, int To)>();
        foreach (var passage in _map.Passages)
        foreach (var p in passage.Window)
        for (int i = 2; i < p.Length; i++)
        {
            Vector3 a = p[i - 1] - p[0], b = p[i] - p[0];
            int n = Math.Clamp((int)(Math.Max(a.Length(), b.Length()) / _size), 1, 64);
            for (int u = 0; u < n; u++)
            for (int v = 0; u + v < n; v++)
            {
                var at = p[0] + a * ((u + 1 / 3f) / n) + b * ((v + 1 / 3f) / n);
                int from = Near(at + passage.Through.InForward * _size, _ => true), to = Near(passage.Through.TransformOrigin(at) + passage.Through.OutForward * _size, _ => true);
                if (from >= 0 && to >= 0) all.Add((from, to));
            }
        }
        return all.OrderBy(j => j).ToLookup(j => j.From, j => j.To);
    }

    /// <summary>A spread of points in the open air of one place.</summary>
    public IEnumerable<Vector3> Spots(int place, int most = 256)
    {
        if (_cells.Length == 0) { yield return Centre[place]; yield break; }
        int all = (int)(Volume[place] / (_size * _size * _size)), every = Math.Max(1, all / most), k = 0;
        for (int i = 0; i < _cells.Length; i++)
            if (_cells[i] == place + 1 && k++ % every == every / 2) yield return Middle(i);
    }
}
