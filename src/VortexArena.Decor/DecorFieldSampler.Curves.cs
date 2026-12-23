using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    /// <summary>
    /// Curved meshes as thin convex slabs behind their visible side. A map builds level floors, soffits and whole
    /// walls out of them, and the brushes alone leave a hole in each of those places.
    /// </summary>
    private sealed class CurveSolids
    {
        private const float Thickness = 6;

        public readonly List<TraceSolid> Solids = [];
        public readonly Dictionary<(int X, int Y, int Z), List<int>> Grid = [];

        public CurveSolids(DecorFieldSampler fields)
        {
            foreach (var run in fields.Map.Surfaces)
            {
                if (!run.IsPatch || run.SourceFaces.Count == 0 || !fields.Patches.TryGetValue(run.SourceFaces[0].FaceIndex, out var patch)
                    || patch.Width < 3 || patch.Height < 3) continue;
                if (Slender(patch)) continue;
                float lo = patch.Controls.Min(c => c.Z), hi = patch.Controls.Max(c => c.Z);
                bool flat = hi - lo < .1f;
                int nx = Steps(patch, true), ny = Steps(patch, false);
                var points = new Vector3[(nx + 1) * (ny + 1)];
                for (int y = 0; y <= ny; y++)
                for (int x = 0; x <= nx; x++) points[y * (nx + 1) + x] = DecorMaskFrame.SamplePatch(patch, x / (float)nx, y / (float)ny).Position;
                var facing = Vector3.Zero;
                for (int y = 0; y < ny; y++)
                for (int x = 0; x < nx; x++)
                    facing += Vector3.Cross(points[y * (nx + 1) + x + 1] - points[y * (nx + 1) + x], points[(y + 1) * (nx + 1) + x] - points[y * (nx + 1) + x]);
                // A closed pipe faces every way, so its control net decides.
                bool turned = Vector3.Dot(facing, run.Normal) < 0;
                bool rough = !flat && run.Class == SurfaceClass.Floor;
                for (int y = 0; y < ny; y++)
                for (int x = 0; x < nx; x++)
                {
                    Vector3 a = points[y * (nx + 1) + x], b = points[y * (nx + 1) + x + 1], c = points[(y + 1) * (nx + 1) + x + 1], d = points[(y + 1) * (nx + 1) + x];
                    if (turned) (b, d) = (d, b);
                    var n = Vector3.Cross(b - a, c - a);
                    float length = n.Length();
                    if (length > .01f && Math.Abs(Vector3.Dot(d - a, n / length)) < .05f && Convex(a, b, c, d, n)) Slab([a, b, c, d], rough);
                    else
                    {
                        Slab([a, b, c], rough);
                        Slab([a, c, d], rough);
                    }
                }
            }
        }

        // A pipe or cable. Mouldings run through behind it, as they would on a real wall.
        private static bool Slender(VmapPatch p)
        {
            const float widest = 40;
            bool Loop(bool across)
            {
                int count = across ? p.Width : p.Height, rows = across ? p.Height : p.Width;
                for (int j = 0; j < rows; j++)
                {
                    Vector3 first = across ? p.Controls[j * p.Width] : p.Controls[j], lo = first, hi = first, last = first;
                    for (int i = 1; i < count; i++)
                    {
                        last = across ? p.Controls[j * p.Width + i] : p.Controls[i * p.Width + j];
                        lo = Vector3.Min(lo, last);
                        hi = Vector3.Max(hi, last);
                    }
                    if (Vector3.DistanceSquared(first, last) > 1 || Math.Max(hi.X - lo.X, Math.Max(hi.Y - lo.Y, hi.Z - lo.Z)) > widest) return false;
                }
                return true;
            }
            return Loop(true) || Loop(false);
        }

        // One step along a direction in which every row of the control net is straight and even.
        private static int Steps(VmapPatch p, bool across)
        {
            int count = across ? p.Width : p.Height, rows = across ? p.Height : p.Width;
            Vector3 At(int i, int j) => across ? p.Controls[j * p.Width + i] : p.Controls[i * p.Width + j];
            bool even = true;
            for (int j = 0; j < rows && even; j++)
                for (int i = 1; i + 1 < count && even; i++)
                    even = Vector3.DistanceSquared(At(i, j), Vector3.Lerp(At(0, j), At(count - 1, j), i / (float)(count - 1))) < .01f;
            return even ? 1 : count / 2 * VmapGeometryBuilder.DefaultPatchSubdivisions;
        }

        private static bool Convex(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n) =>
            Vector3.Dot(Vector3.Cross(b - a, c - b), n) > 0 && Vector3.Dot(Vector3.Cross(c - b, d - c), n) > 0 &&
            Vector3.Dot(Vector3.Cross(d - c, a - d), n) > 0 && Vector3.Dot(Vector3.Cross(a - d, b - a), n) > 0;

        private void Slab(Vector3[] face, bool rough)
        {
            var n = Vector3.Cross(face[1] - face[0], face[2] - face[0]);
            if (n.LengthSquared() < .01f) return;
            n = Vector3.Normalize(n);
            var planes = new VmapPlane[face.Length + 2];
            planes[0] = new(n, Vector3.Dot(n, face[0]));
            planes[1] = new(-n, Thickness - Vector3.Dot(n, face[0]));
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            for (int i = 0; i < face.Length; i++)
            {
                var edge = face[(i + 1) % face.Length] - face[i];
                if (edge.LengthSquared() < 1e-6f) return;
                var side = Vector3.Normalize(Vector3.Cross(edge, n));
                // Neighbours overlap by a hair, so that no crack opens between them.
                planes[i + 2] = new(side, Vector3.Dot(side, face[i]) + .02f);
                foreach (var p in new[] { face[i], face[i] - n * Thickness })
                {
                    lo = Vector3.Min(lo, p);
                    hi = Vector3.Max(hi, p);
                }
            }
            int id = Solids.Count;
            Solids.Add(new TraceSolid { Planes = planes, BoundsMin = lo - new Vector3(.02f), BoundsMax = hi + new Vector3(.02f), IsCurve = true, IsRough = rough });
            static int Cell(float v) => (int)MathF.Floor(v / SpatialCellSize);
            for (int z = Cell(lo.Z); z <= Cell(hi.Z); z++)
            for (int y = Cell(lo.Y); y <= Cell(hi.Y); y++)
            for (int x = Cell(lo.X); x <= Cell(hi.X); x++)
            {
                if (!Grid.TryGetValue((x, y, z), out var bucket)) Grid[(x, y, z)] = bucket = [];
                bucket.Add(id);
            }
        }
    }

    private CurveSolids? _curves;

    private CurveSolids Curves => LazyInitializer.EnsureInitialized(ref _curves, () => new CurveSolids(this))!;

    /// <summary>A brush or a curved mesh fills the point.</summary>
    internal bool Occupied(Vector3 p) => Fills(p, _solids, _grid) != null || Fills(p, Curves.Solids, Curves.Grid) != null;

    /// <summary>The wall lies behind the back of a curved mesh, where no player can see it.</summary>
    internal bool Cased(Vector3 wall, Vector3 normal)
    {
        for (float away = 1; away < 160; away += 4)
        {
            var p = wall + normal * away;
            if (Fills(p, _solids, _grid) != null) return false;
            if (Fills(p, Curves.Solids, Curves.Grid) is { } curve) return Vector3.Dot(curve.Planes[0].Normal, normal) > .02f;
        }
        return false;
    }

    private TraceSolid? SolidAt(Vector3 p) => Fills(p, _solids, _grid) ?? Fills(p, Curves.Solids, Curves.Grid);

    private static TraceSolid? Fills(Vector3 p, List<TraceSolid> solids, Dictionary<(int X, int Y, int Z), List<int>> grid)
    {
        var key = ((int)MathF.Floor(p.X / SpatialCellSize), (int)MathF.Floor(p.Y / SpatialCellSize), (int)MathF.Floor(p.Z / SpatialCellSize));
        if (!grid.TryGetValue(key, out var bucket)) return null;
        foreach (int id in bucket)
        {
            var s = solids[id];
            if (p.X < s.BoundsMin.X || p.Y < s.BoundsMin.Y || p.Z < s.BoundsMin.Z ||
                p.X > s.BoundsMax.X || p.Y > s.BoundsMax.Y || p.Z > s.BoundsMax.Z) continue;
            bool inside = true;
            foreach (var plane in s.Planes)
                if (Vector3.Dot(plane.Normal, p) > plane.Dist + .001f) { inside = false; break; }
            if (inside) return s;
        }
        return null;
    }
}
