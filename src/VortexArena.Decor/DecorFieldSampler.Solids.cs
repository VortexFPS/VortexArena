using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    private const int Wide = 8;

    private sealed class TraceSolid
    {
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public bool IsSky;
        public bool IsGlass;
        /// <summary>One facet of a curved mesh.</summary>
        public bool IsCurve;
        /// <summary>Uneven ground, which no straight moulding can follow.</summary>
        public bool IsRough;
        /// <summary>A cliff or a bank, see <see cref="DecorGround"/>.</summary>
        public bool IsNatural;
        /// <summary>A lift, a door or a train, which is somewhere else a moment later.</summary>
        public bool IsMoving;
        public readonly VmapPlane[] Planes;

        // The same planes in blocks of eight: normals by axis, then distances. What is left of a block shuts nothing out.
        private readonly float[] _blocks;

        public TraceSolid(VmapPlane[] planes)
        {
            Planes = planes;
            _blocks = new float[(planes.Length + Wide - 1) / Wide * 4 * Wide];
            for (int i = 0; i < _blocks.Length / 4; i++)
            {
                int at = i / Wide * 4 * Wide + i % Wide;
                bool used = i < planes.Length;
                _blocks[at] = used ? planes[i].Normal.X : 0;
                _blocks[at + Wide] = used ? planes[i].Normal.Y : 0;
                _blocks[at + 2 * Wide] = used ? planes[i].Normal.Z : 0;
                _blocks[at + 3 * Wide] = used ? planes[i].Dist : float.PositiveInfinity;
            }
        }

        public bool Holds(Vector3 p)
        {
            ref float from = ref MemoryMarshal.GetArrayDataReference(_blocks);
            Vector256<float> x = Vector256.Create(p.X), y = Vector256.Create(p.Y), z = Vector256.Create(p.Z), slack = Vector256.Create(.001f);
            for (int i = 0; i < _blocks.Length; i += 4 * Wide)
            {
                ref float block = ref Unsafe.Add(ref from, i);
                var side = Vector256.LoadUnsafe(ref block) * x + Vector256.LoadUnsafe(ref block, Wide) * y + Vector256.LoadUnsafe(ref block, 2 * Wide) * z;
                if (Vector256.GreaterThanAny(side, Vector256.LoadUnsafe(ref block, 3 * Wide) + slack)) return false;
            }
            return true;
        }

        /// <summary>Where a ray enters the solid, or zero if it starts inside.</summary>
        public bool Meets(Vector3 origin, Vector3 dir, float maxDist, out float entry)
        {
            ref float from = ref MemoryMarshal.GetArrayDataReference(_blocks);
            Vector256<float> ox = Vector256.Create(origin.X), oy = Vector256.Create(origin.Y), oz = Vector256.Create(origin.Z);
            Vector256<float> dx = Vector256.Create(dir.X), dy = Vector256.Create(dir.Y), dz = Vector256.Create(dir.Z);
            var enter = Vector256<float>.Zero;
            var leave = Vector256.Create(maxDist);
            entry = 0;
            for (int i = 0; i < _blocks.Length; i += 4 * Wide)
            {
                ref float block = ref Unsafe.Add(ref from, i);
                Vector256<float> nx = Vector256.LoadUnsafe(ref block), ny = Vector256.LoadUnsafe(ref block, Wide), nz = Vector256.LoadUnsafe(ref block, 2 * Wide);
                var away = Vector256.LoadUnsafe(ref block, 3 * Wide) - (nx * ox + ny * oy + nz * oz);
                var speed = nx * dx + ny * dy + nz * dz;
                var beside = Vector256.LessThan(Vector256.Abs(speed), Vector256.Create(1e-7f));
                if ((beside & Vector256.LessThan(away, Vector256.Create(-1e-4f))).ExtractMostSignificantBits() != 0) return false;
                var t = away / speed;
                var inward = Vector256.LessThan(speed, Vector256<float>.Zero);
                enter = Vector256.Max(enter, Vector256.ConditionalSelect(inward & ~beside, t, Vector256<float>.Zero));
                leave = Vector256.Min(leave, Vector256.ConditionalSelect(~inward & ~beside, t, Vector256.Create(float.MaxValue)));
            }
            float first = 0, last = maxDist;
            for (int i = 0; i < Wide; i++)
            {
                first = Math.Max(first, enter[i]);
                last = Math.Min(last, leave[i]);
            }
            if (first > last || last < 1e-4f) return false;
            entry = first;
            return true;
        }
    }

    /// <summary>Convex solids in a grid of cells. Each cell lists the boxes of its solids in blocks of eight, which one
    /// instruction tests together.</summary>
    private sealed class SolidGrid
    {
        private const int Stride = 6 * Wide;

        public readonly List<TraceSolid> Solids = [];
        private Dictionary<(int X, int Y, int Z), List<int>>? _filling = [];
        private Dictionary<(int X, int Y, int Z), int>? _sparse;
        private (int X, int Y, int Z) _low, _count;
        private int[] _first = [0];   // per cell: its first block
        private int[] _ids = [];      // eight to a block, -1 where it is not full
        private float[] _boxes = [];  // six to a solid: least x, y and z, then greatest
        [ThreadStatic] private static (SolidGrid? Owner, int[] Tried, int Ray) _mail;

        private static int Of(float v) => (int)MathF.Floor(v / SpatialCellSize);

        public void Add(TraceSolid solid)
        {
            int id = Solids.Count;
            Solids.Add(solid);
            for (int z = Of(solid.BoundsMin.Z); z <= Of(solid.BoundsMax.Z); z++)
            for (int y = Of(solid.BoundsMin.Y); y <= Of(solid.BoundsMax.Y); y++)
            for (int x = Of(solid.BoundsMin.X); x <= Of(solid.BoundsMax.X); x++)
            {
                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(_filling!, (x, y, z), out _);
                (bucket ??= new(4)).Add(id);
            }
        }

        /// <summary>Lays the cells out for reading, once every solid is in.</summary>
        public SolidGrid Pack()
        {
            var filled = _filling!;
            _filling = null;
            if (filled.Count == 0) return this;
            (int X, int Y, int Z) lo = (int.MaxValue, int.MaxValue, int.MaxValue), hi = (int.MinValue, int.MinValue, int.MinValue);
            foreach (var k in filled.Keys)
            {
                lo = (Math.Min(lo.X, k.X), Math.Min(lo.Y, k.Y), Math.Min(lo.Z, k.Z));
                hi = (Math.Max(hi.X, k.X), Math.Max(hi.Y, k.Y), Math.Max(hi.Z, k.Z));
            }
            _low = lo;
            _count = (hi.X - lo.X + 1, hi.Y - lo.Y + 1, hi.Z - lo.Z + 1);
            List<int>?[] cells;
            if ((long)_count.X * _count.Y * _count.Z <= 1 << 20)
            {
                cells = new List<int>?[_count.X * _count.Y * _count.Z];
                foreach (var (k, bucket) in filled) cells[((k.Z - lo.Z) * _count.Y + k.Y - lo.Y) * _count.X + k.X - lo.X] = bucket;
            }
            else
            {
                // A few brushes very far apart.
                cells = [.. filled.Values];
                _sparse = filled.Keys.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);
            }
            _first = new int[cells.Length + 1];
            for (int i = 0; i < cells.Length; i++) _first[i + 1] = _first[i] + ((cells[i]?.Count ?? 0) + Wide - 1) / Wide;
            _ids = new int[_first[^1] * Wide];
            _boxes = new float[_first[^1] * Stride];
            Array.Fill(_ids, -1);
            Array.Fill(_boxes, float.NaN); // which no comparison holds for
            for (int i = 0; i < cells.Length; i++)
            {
                if (cells[i] is not { } bucket) continue;
                for (int k = 0; k < bucket.Count; k++)
                {
                    int block = _first[i] + k / Wide, slot = k % Wide;
                    var s = Solids[bucket[k]];
                    _ids[block * Wide + slot] = bucket[k];
                    for (int a = 0; a < 3; a++)
                    {
                        _boxes[block * Stride + a * Wide + slot] = s.BoundsMin[a];
                        _boxes[block * Stride + (a + 3) * Wide + slot] = s.BoundsMax[a];
                    }
                }
            }
            return this;
        }

        private bool Cell(int x, int y, int z, out int first, out int end)
        {
            int cell;
            if (_sparse != null)
            {
                if (!_sparse.TryGetValue((x, y, z), out cell)) { first = end = 0; return false; }
            }
            else
            {
                x -= _low.X;
                y -= _low.Y;
                z -= _low.Z;
                if ((uint)x >= (uint)_count.X || (uint)y >= (uint)_count.Y || (uint)z >= (uint)_count.Z) { first = end = 0; return false; }
                cell = (z * _count.Y + y) * _count.X + x;
            }
            first = _first[cell];
            end = _first[cell + 1];
            return end > first;
        }

        /// <summary>The numbers of the solids in one cell, with -1 for each empty place at the end.</summary>
        public ReadOnlySpan<int> Ids(int x, int y, int z) => Cell(x, y, z, out int first, out int end) ? _ids.AsSpan(first * Wide, (end - first) * Wide) : [];

        /// <summary>The first solid that fills the point.</summary>
        public TraceSolid? At(Vector3 p)
        {
            if (!Cell(Of(p.X), Of(p.Y), Of(p.Z), out int block, out int end)) return null;
            Vector256<float> x = Vector256.Create(p.X), y = Vector256.Create(p.Y), z = Vector256.Create(p.Z);
            for (; block < end; block++)
            {
                ref float box = ref _boxes[block * Stride];
                uint within = (Vector256.GreaterThanOrEqual(x, Vector256.LoadUnsafe(ref box)) & Vector256.LessThanOrEqual(x, Vector256.LoadUnsafe(ref box, 3 * Wide))
                    & Vector256.GreaterThanOrEqual(y, Vector256.LoadUnsafe(ref box, Wide)) & Vector256.LessThanOrEqual(y, Vector256.LoadUnsafe(ref box, 4 * Wide))
                    & Vector256.GreaterThanOrEqual(z, Vector256.LoadUnsafe(ref box, 2 * Wide)) & Vector256.LessThanOrEqual(z, Vector256.LoadUnsafe(ref box, 5 * Wide))).ExtractMostSignificantBits();
                for (; within != 0; within &= within - 1)
                {
                    var s = Solids[_ids[block * Wide + BitOperations.TrailingZeroCount(within)]];
                    if (s.Holds(p)) return s;
                }
            }
            return null;
        }

        /// <summary>What a ray meets, one walk of the grid at a time.</summary>
        public ref struct Ray
        {
            private readonly SolidGrid _grid;
            private readonly Vector3 _origin, _dir;
            private readonly bool _flatX, _flatY, _flatZ;
            private readonly Vector256<float> _ox, _oy, _oz, _ix, _iy, _iz, _ax, _ay, _az;
            private readonly int[] _tried;
            private readonly int _number;

            public Ray(SolidGrid grid, Vector3 origin, Vector3 dir)
            {
                (_grid, _origin, _dir) = (grid, origin, dir);
                // A ray square to an axis is between the two sides of a box all the way or never.
                (_flatX, _flatY, _flatZ) = (Math.Abs(dir.X) < 1e-8f, Math.Abs(dir.Y) < 1e-8f, Math.Abs(dir.Z) < 1e-8f);
                (_ox, _oy, _oz) = (Vector256.Create(origin.X), Vector256.Create(origin.Y), Vector256.Create(origin.Z));
                (_ix, _iy, _iz) = (Vector256.Create(_flatX ? 0 : 1 / dir.X), Vector256.Create(_flatY ? 0 : 1 / dir.Y), Vector256.Create(_flatZ ? 0 : 1 / dir.Z));
                (_ax, _ay, _az) = (Vector256.Create(_flatX ? float.MaxValue : 0), Vector256.Create(_flatY ? float.MaxValue : 0), Vector256.Create(_flatZ ? float.MaxValue : 0));
                ref var mail = ref _mail;
                if (mail.Owner != grid || mail.Ray == int.MaxValue) mail = (grid, new int[grid.Solids.Count], 0);
                _tried = mail.Tried;
                _number = ++mail.Ray;
            }

            /// <summary>The solid in one cell that the ray meets first, if it does so within <paramref name="best"/>.</summary>
            public TraceSolid? Cell(int x, int y, int z, bool skipGlass, bool skipMoving, ref float best)
            {
                if (!_grid.Cell(x, y, z, out int block, out int end)) return null;
                TraceSolid? found = null;
                for (; block < end; block++)
                {
                    ref float box = ref _grid._boxes[block * Stride];
                    Vector256<float> x0 = Vector256.LoadUnsafe(ref box), y0 = Vector256.LoadUnsafe(ref box, Wide), z0 = Vector256.LoadUnsafe(ref box, 2 * Wide);
                    Vector256<float> x1 = Vector256.LoadUnsafe(ref box, 3 * Wide), y1 = Vector256.LoadUnsafe(ref box, 4 * Wide), z1 = Vector256.LoadUnsafe(ref box, 5 * Wide);
                    Vector256<float> xa = (x0 - _ox) * _ix, xb = (x1 - _ox) * _ix, ya = (y0 - _oy) * _iy, yb = (y1 - _oy) * _iy, za = (z0 - _oz) * _iz, zb = (z1 - _oz) * _iz;
                    var near = Vector256.Max(Vector256.Max(Vector256.Min(xa, xb), Vector256.Min(ya, yb)), Vector256.Max(Vector256.Min(za, zb), Vector256<float>.Zero));
                    var far = Vector256.Min(Vector256.Min(Vector256.Max(xa, xb) + _ax, Vector256.Max(ya, yb) + _ay), Vector256.Min(Vector256.Max(za, zb) + _az, Vector256.Create(best)));
                    var met = Vector256.LessThanOrEqual(near, far);
                    if (_flatX) met &= Vector256.GreaterThanOrEqual(_ox, x0) & Vector256.LessThanOrEqual(_ox, x1);
                    if (_flatY) met &= Vector256.GreaterThanOrEqual(_oy, y0) & Vector256.LessThanOrEqual(_oy, y1);
                    if (_flatZ) met &= Vector256.GreaterThanOrEqual(_oz, z0) & Vector256.LessThanOrEqual(_oz, z1);
                    for (uint bits = met.ExtractMostSignificantBits(); bits != 0; bits &= bits - 1)
                    {
                        int id = _grid._ids[block * Wide + BitOperations.TrailingZeroCount(bits)];
                        if (id < 0 || _tried[id] == _number) continue;
                        _tried[id] = _number;
                        var solid = _grid.Solids[id];
                        if (skipGlass && solid.IsGlass || skipMoving && solid.IsMoving || !solid.Meets(_origin, _dir, best, out float entry)) continue;
                        best = entry;
                        found = solid;
                    }
                }
                return found;
            }
        }
    }
}
