using VortexArena.Common.Framework;

namespace FacadeLab;

readonly record struct Box(Vector3 Min, Vector3 Max)
{
    public static Box Around(Vector3 p, Vector3 half) => new(p - half, p + half);
    public bool Hits(Box other) => Min.X < other.Max.X && Max.X > other.Min.X
        && Min.Y < other.Max.Y && Max.Y > other.Min.Y && Min.Z < other.Max.Z && Max.Z > other.Min.Z;
}

// Snap the plane, not the run id. Splitting a brush or renumbering rooms must not reseed a wall.
readonly record struct Wall(int X, int Y, int D)
{
    public Vector3 N => Vector3.Normalize(new Vector3(X, Y, 0));
    public Vector3 U => Vector3.Cross(Vector3.UnitZ, N);
    public Vector3 Point(float x, float z, float depth = 0) =>
        N * (D / 16f + depth) + U * x + Vector3.UnitZ * z;
}

sealed record SpanSite(Wall Wall, int Left, int Bottom, int Width, int Height, int Room, string[] Sources)
{
    public string Key => $"reef/{Wall.X}/{Wall.Y}/{Wall.D}/{Left}/{Bottom}/{Width}/{Height}";
    public int Count => Math.Clamp((Width + 40) / 88, 1, 6);
    public Vector3 Center => Wall.Point(Left + Width * .5f, Bottom + Height * .5f);
    public Box Envelope => Box.Around(Center + Wall.N * 3,
        Vector3.Abs(Wall.U) * (Width * .5f) + Vector3.UnitZ * (Height * .5f) + Vector3.Abs(Wall.N) * 3);

    // Separating axes for a vertical prism against a world-aligned box.
    public bool Hits(Box b)
    {
        if (!Envelope.Hits(b)) return false;
        var delta = (b.Min + b.Max) * .5f - (Center + Wall.N * 3);
        var half = (b.Max - b.Min) * .5f;
        bool Overlap(Vector3 a, float extent) =>
            Math.Abs(Vector3.Dot(delta, a)) < extent + Vector3.Dot(half, Vector3.Abs(a)) - .001f;
        return Overlap(Wall.N, 3) && Overlap(Wall.U, Width * .5f);
    }
}

sealed class Shell
{
    public const int Step = 16;
    public readonly List<SpanSite> Sites = [];
    public int Covered, Reserved, Obstructed, MissingFace, Small, NotNearAir;
    public int Planes, Windings;

    // A snapped cell must be inside a single convex source winding at both heights.
    // Adjacent cells may belong to different windings. Never fill a gap across a cut.
    static (float Lo, float Hi) Cut(Vector2[] poly, int z)
    {
        float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
        for (int i = 0; i < poly.Length; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Length];
            if (Math.Abs(a.Y - z) <= .005f) { lo = Math.Min(lo, a.X); hi = Math.Max(hi, a.X); }
            if ((a.Y - z) * (b.Y - z) >= 0) continue;
            float x = a.X + (b.X - a.X) * ((z - a.Y) / (b.Y - a.Y));
            lo = Math.Min(lo, x);
            hi = Math.Max(hi, x);
        }
        return (lo, hi);
    }

    internal static IEnumerable<(int X, int Z)> Cells(Vector2[] poly)
    {
        int z = (int)Math.Ceiling((poly.Min(p => p.Y) - .005) / Step) * Step;
        float max = poly.Max(p => p.Y) + .005f;
        for (; z + Step <= max; z += Step)
        {
            var a = Cut(poly, z);
            var b = Cut(poly, z + Step);
            float lo = Math.Max(a.Lo, b.Lo), hi = Math.Min(a.Hi, b.Hi);
            if (hi - lo < Step - .01f) continue;
            int x = (int)Math.Ceiling((lo - .005) / Step) * Step;
            for (; x + Step <= hi + .005; x += Step) yield return (x, z);
        }
    }

    public static bool Replace(DecorSolvedPiece p) => p.TargetClass == DecorTargetClass.Panel
        && Math.Abs(p.AnchorNormal.Z) < .00001f && !p.IsPinned && !p.IsUserSwapped
        && (p.AnchorKey.Contains(":face:") || p.AnchorKey.Contains(":arcade:"));

    public static List<Box> Reservations(InterpretedMap map, DecorSolution baseline)
    {
        var boxes = new List<Box>();
        foreach (var f in map.Features.Where(f => f.Kind is InterpretedFeatureKind.Doorway
            or InterpretedFeatureKind.Passage or InterpretedFeatureKind.BlockedOpening))
            boxes.Add(new(f.ClearMin - Vector3.One, f.ClearMax + Vector3.One));
        foreach (var p in baseline.Pieces.Where(p => !Replace(p) && (!p.IsSoft || p.IsPinned || p.IsUserSwapped)))
            boxes.Add(new(p.BoundsMin, p.BoundsMax));
        return boxes;
    }

    sealed record Face(int Room, string Material, string Source, Vector2[] Poly);

    // Read by brush/face, since SourceFaces is sorted independently of Polygons.
    public static Shell Extract(VmapDocument doc, InterpretedMap map, TraceService traces, List<Box> reservations, VisibleWalls? visible)
    {
        var shell = new Shell();
        var brushes = doc.Brushes.ToDictionary(b => b.Id);
        var windings = new Dictionary<int, Vector3[][]>();
        var planes = new Dictionary<Wall, List<Face>>();
        foreach (var r in map.Surfaces.Where(r => r.Class == SurfaceClass.Wall && !r.Ignored && !r.IsPatch))
        foreach (var (id, index) in r.SourceFaces)
        {
            if (id <= 0) continue;
            var brush = brushes[id];
            var face = brush.Faces[index];
            var normal = Vector3.Normalize(face.Plane.Normal);
            if (Math.Abs(normal.Z) > .00001f) continue;
            if (!windings.TryGetValue(id, out var polys))
                windings[id] = polys = VmapWinding.BuildBrushWindings(brush);
            var poly = polys[index];
            if (poly.Length < 3) continue;
            var wall = new Wall((int)MathF.Round(normal.X * 65536), (int)MathF.Round(normal.Y * 65536),
                (int)MathF.Round(Vector3.Dot(normal, poly[0]) * 16));
            if (poly.Any(p => Math.Abs(Vector3.Dot(wall.N, p) - wall.D / 16f) > .08f)) continue;
            if (!planes.TryGetValue(wall, out var faces)) planes[wall] = faces = [];
            faces.Add(new(r.RoomId, face.Material, $"{id}/{index}",
                poly.Select(p => new Vector2(Vector3.Dot(wall.U, p), p.Z)).ToArray()));
            shell.Windings++;
        }
        shell.Planes = planes.Count;
        var solid = new Entity { DpHitContentsMask = SuperContents.Solid };
        foreach (var (wall, faces) in planes)
        {
            var grid = new Dictionary<(int X, int Z), Face>();
            foreach (var f in faces.OrderBy(f => f.Source, StringComparer.Ordinal))
            foreach (var c in Cells(f.Poly))
                grid.TryAdd(c, f);
            if (grid.Count == 0) continue;
            var lo = new Vector3(float.PositiveInfinity);
            var hi = new Vector3(float.NegativeInfinity);
            var half = Vector3.Abs(wall.U) * 8 + Vector3.UnitZ * 8 + Vector3.Abs(wall.N) * 3;
            foreach (var c in grid.Keys)
            {
                var center = wall.Point(c.X + 8, c.Z + 8, 3);
                lo = Vector3.Min(lo, center - half);
                hi = Vector3.Max(hi, center + half);
            }
            var nearby = reservations.Where(new Box(lo, hi).Hits).ToArray();
            shell.Covered += grid.Count;
            foreach (var c in grid.Keys.ToArray())
            {
                var p = wall.Point(c.X + 8, c.Z + 8);
                var box = Box.Around(p + wall.N * 3, half);
                if (!map.Voxels.TryGetCell(p + wall.N * Math.Max(12, map.Voxels.CellSize * .75f), out var air) || air.InLiquid)
                {
                    grid.Remove(c);
                    shell.NotNearAir++;
                }
                else if (nearby.Any(box.Hits))
                {
                    grid.Remove(c);
                    shell.Reserved++;
                }
                else if (visible != null && !visible.Covers(wall, p))
                {
                    grid.Remove(c);
                    shell.MissingFace++;
                }
                else
                {
                    var hit = traces.Trace(p + wall.N * 7, default, default, p - wall.N, MoveFilter.WorldOnly, solid);
                    if (hit.StartSolid || hit.Fraction >= 1 || Vector3.Distance(hit.EndPos, p) > .3f)
                    {
                        grid.Remove(c);
                        shell.Obstructed++;
                    }
                }
            }
            shell.Pack(wall, grid);
        }
        shell.Sites.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return shell;
    }

    // Grow a backed rectangle from each exposed lower-left corner. Bound each edit island.
    void Pack(Wall wall, Dictionary<(int X, int Z), Face> grid)
    {
        foreach (var (x, z) in grid.Keys.OrderBy(c => c.Z).ThenBy(c => c.X).ToArray())
        {
            if (!grid.TryGetValue((x, z), out var f)) continue;
            bool Free(int u, int v) => grid.TryGetValue((u, v), out var cell)
                && cell.Room == f.Room && cell.Material == f.Material;
            int width = 0;
            while (width < 528 && Free(x + width, z) && Free(x + width, z + 16)
                && Free(x + width, z + 32) && Free(x + width, z + 48)) width += Step;
            if (width < 64) continue;
            int height = 64;
            while (height < 208)
            {
                int u = 0;
                while (u < width && Free(x + u, z + height)) u += Step;
                if (u < width) break;
                height += Step;
            }
            var refs = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = x; i < x + width; i += Step)
            for (int j = z; j < z + height; j += Step)
            {
                refs.Add(grid[(i, j)].Source);
                grid.Remove((i, j));
            }
            Sites.Add(new(wall, x, z, width, height, f.Room, refs.ToArray()));
        }
        Small += grid.Count;
    }
}
