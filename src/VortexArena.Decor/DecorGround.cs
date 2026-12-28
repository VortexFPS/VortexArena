using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>
/// Cliffs, dunes and banks. Nobody built them, so they take no paving, panels or mouldings, only the rock and soil of the
/// theme. Their faces are a coarse net over a rounded shape: light follows the shape, see <see cref="Round"/>.
/// </summary>
internal sealed class DecorGround
{
    private static readonly string[] Stone = ["rock", "cliff", "boulder", "crag"];
    private static readonly string[] Loose = ["sand", "soil", "mud", "moss", "dirt", "ground", "gravel", "grass", "snow", "dune", "earth", "terrain"];
    private static readonly string[] Built = ["tile", "metal", "brick", "wall", "floor", "trim", "base", "panel", "concrete", "plate", "stair", "pipe", "step", "sign"];

    /// <summary>What a texture shows of nature, or <see cref="DecorMaterialSet.None"/> for anything built.</summary>
    public static DecorMaterialSet Kind(string? texture)
    {
        if (string.IsNullOrEmpty(texture)) return DecorMaterialSet.None;
        bool stone = false, loose = false;
        int at = texture.LastIndexOf('/') + 1;
        while (at < texture.Length)
        {
            if (!char.IsAsciiLetter(texture[at])) { at++; continue; }
            int from = at;
            while (at < texture.Length && char.IsAsciiLetter(texture[at])) at++;
            var word = texture.AsSpan(from, at - from);
            foreach (string b in Built) if (word.StartsWith(b, StringComparison.OrdinalIgnoreCase)) return DecorMaterialSet.None;
            foreach (string s in Stone) stone |= word.StartsWith(s, StringComparison.OrdinalIgnoreCase);
            foreach (string l in Loose) loose |= word.StartsWith(l, StringComparison.OrdinalIgnoreCase);
        }
        return stone ? DecorMaterialSet.Rock : loose ? DecorMaterialSet.Soil : DecorMaterialSet.None;
    }

    /// <summary>
    /// Tells terrain from walls that only wear its texture. Terrain leans, or runs at odd angles in uneven pieces; what
    /// touches it and wears the same is part of it, except a square upright wall, which has to carry on round a corner from
    /// it. A square wall of rock in the middle of a building, or a level floor of moss with walls all round, was built like
    /// the rest.
    /// </summary>
    public static void Survey(IReadOnlyList<InterpretedSurfaceRun> runs)
    {
        var wild = runs.Where(r => Kind(r.DominantMaterial) != DecorMaterialSet.None).ToArray();
        var corners = new Dictionary<(int, int, int), List<InterpretedSurfaceRun>>();
        var outline = wild.ToDictionary(r => r, r => r.Polygons.SelectMany(p => p).DistinctBy(Cell).ToArray());
        foreach (var run in wild)
            foreach (var p in outline[run])
            {
                if (!corners.TryGetValue(Cell(p), out var here)) corners[Cell(p)] = here = [];
                here.Add(run);
            }
        var open = new Queue<InterpretedSurfaceRun>();
        void Take(InterpretedSurfaceRun run)
        {
            if (run.IsNatural) return;
            run.Ground = Kind(run.DominantMaterial);
            open.Enqueue(run);
        }
        foreach (var run in wild)
            if (run.IsPatch || !Square(run)) Take(run);
        Spread();
        Boulders();

        void Spread()
        {
            while (open.TryDequeue(out var run))
            {
                // The corners each neighbour has in common with this one. A curve has none of its own, only a box.
                var shared = run.IsPatch
                    ? wild.Where(o => !o.IsNatural && Vector3.Max(o.BoundsMin, run.BoundsMin - new Vector3(4)) is var lo && Vector3.Min(o.BoundsMax, run.BoundsMax + new Vector3(4)) is var hi
                            && lo.X <= hi.X && lo.Y <= hi.Y && lo.Z <= hi.Z)
                        .Select(o => (Run: o, At: outline[o].Where(p => Vector3.Clamp(p, run.BoundsMin - new Vector3(4), run.BoundsMax + new Vector3(4)) == p)))
                    : outline[run].SelectMany(p => corners[Cell(p)].Select(o => (Run: o, At: p))).Where(o => !o.Run.IsNatural).GroupBy(o => o.Run, o => o.At).Select(g => (Run: g.Key, At: g.AsEnumerable()));
                foreach (var (other, at) in shared.ToArray())
                    if (other.Class != SurfaceClass.Wall || Fill(other) < .9f || run.Class == SurfaceClass.Wall && Post(at.ToArray())) Take(other);
            }
        }

        // A mapper sets a plain box of rock into a cave where a ledge is wanted. Alone in a hall the same box is a plinth.
        void Boulders()
        {
            const float Largest = 420;
            var seen = new HashSet<InterpretedSurfaceRun>();
            foreach (var top in wild.Where(r => !r.IsNatural && r.Normal.Z > .99f).OrderBy(r => r.Id).ToArray())
            {
                if (!seen.Add(top)) continue;
                var box = new List<InterpretedSurfaceRun> { top };
                Vector3 lo = top.BoundsMin, hi = top.BoundsMax;
                for (int i = 0; i < box.Count; i++)
                    foreach (var other in outline[box[i]].SelectMany(p => corners[Cell(p)]).Distinct())
                        if (!other.IsNatural && other.DominantMaterial == top.DominantMaterial && seen.Add(other))
                        {
                            box.Add(other);
                            lo = Vector3.Min(lo, other.BoundsMin);
                            hi = Vector3.Max(hi, other.BoundsMax);
                        }
                // Sides that fall away from the top. The floor of a pit has walls that rise from it.
                if (!box.Any(r => r.Class == SurfaceClass.Wall && r.BoundsMax.Z < top.BoundsMin.Z + 4) || hi.X - lo.X > Largest || hi.Y - lo.Y > Largest) continue;
                if (wild.Any(r => r.IsNatural && r.DominantMaterial == top.DominantMaterial && Meets(r, lo, hi))) foreach (var r in box) Take(r);
            }
            Spread();
        }

        // The face passes through the box, or touches it.
        static bool Meets(InterpretedSurfaceRun r, Vector3 lo, Vector3 hi)
        {
            if (r.BoundsMin.X > hi.X + 2 || r.BoundsMax.X < lo.X - 2 || r.BoundsMin.Y > hi.Y + 2 || r.BoundsMax.Y < lo.Y - 2 || r.BoundsMin.Z > hi.Z + 2 || r.BoundsMax.Z < lo.Z - 2) return false;
            if (r.IsPatch || r.Polygons.Count == 0) return true;
            Vector3 half = (hi - lo) / 2, n = r.Normal;
            return MathF.Abs(Vector3.Dot((lo + hi) / 2 - r.Polygons[0][0], n)) <= Vector3.Dot(half, Vector3.Abs(n)) + 2;
        }

        static (int, int, int) Cell(Vector3 p) => ((int)MathF.Floor(p.X / 4 + .5f), (int)MathF.Floor(p.Y / 4 + .5f), (int)MathF.Floor(p.Z / 4 + .5f));

        // Two corners, one above the other.
        static bool Post(Vector3[] at)
        {
            foreach (var a in at)
                foreach (var b in at)
                    if (b.Z - a.Z > 48 && MathF.Abs(a.X - b.X) < 2 && MathF.Abs(a.Y - b.Y) < 2) return true;
            return false;
        }
    }

    // Level or upright, and along the axes of the map or halfway between them. A ramp counts when its outline is a rectangle.
    private static bool Square(InterpretedSurfaceRun run)
    {
        var n = Vector3.Abs(run.Normal);
        if (n.Z > .999f) return true;
        bool plumb = n.Z < .02f, along = MathF.Min(n.X, n.Y) < .02f * MathF.Max(n.X, n.Y), halfway = MathF.Abs(n.X - n.Y) < .02f;
        return along && (plumb || Fill(run) > .97f) || halfway && plumb;
    }

    // How much of the rectangle around it a face takes up.
    private static float Fill(InterpretedSurfaceRun run)
    {
        if (run.Polygons.Count == 0) return 1;
        var u = MathF.Abs(run.Normal.Z) > .99f ? Vector3.UnitX : Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, run.Normal));
        var v = Vector3.Cross(run.Normal, u);
        Vector2 lo = new(float.MaxValue), hi = new(float.MinValue);
        float area = 0;
        foreach (var face in run.Polygons)
        {
            for (int i = 0; i < face.Length; i++)
            {
                var p = new Vector2(Vector3.Dot(face[i], u), Vector3.Dot(face[i], v));
                lo = Vector2.Min(lo, p);
                hi = Vector2.Max(hi, p);
                if (i > 1) area += Vector3.Cross(face[i - 1] - face[0], face[i] - face[0]).Length() / 2;
            }
        }
        var size = hi - lo;
        return area / MathF.Max(1, size.X * size.Y);
    }

    public static bool Is(DecorMaterialSet set) => set is DecorMaterialSet.Rock or DecorMaterialSet.Soil;

    // A ridge sharper than this stays a ridge.
    private const float Crease = .26f;
    private readonly Dictionary<(int, int, int), List<Vector3>> _corners = new();

    private static (int, int, int) Key(Vector3 p) => ((int)MathF.Round(p.X * 2), (int)MathF.Round(p.Y * 2), (int)MathF.Round(p.Z * 2));

    /// <summary>Adds one flat face. Every face has to be here before <see cref="At"/> gives a normal.</summary>
    public void Add(IReadOnlyList<Vector3> face, Vector3 normal)
    {
        for (int i = 0; i < face.Count; i++)
        {
            Vector3 a = face[(i + face.Count - 1) % face.Count] - face[i], b = face[(i + 1) % face.Count] - face[i];
            float lengths = a.Length() * b.Length();
            if (lengths < .01f) continue;
            // By the angle at the corner, so that the way a face is cut up does not matter.
            float weight = MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / lengths, -1, 1));
            if (!_corners.TryGetValue(Key(face[i]), out var around)) _corners[Key(face[i])] = around = [];
            around.Add(normal * weight);
        }
    }

    /// <summary>The normal of the rounded shape at a corner of a face.</summary>
    public Vector3 At(Vector3 corner, Vector3 normal)
    {
        Vector3 sum = default;
        // Rounding may put a corner on either side of a cell.
        var (x, y, z) = Key(corner);
        for (int i = -1; i <= 1; i++)
        for (int j = -1; j <= 1; j++)
        for (int k = -1; k <= 1; k++)
            if (_corners.TryGetValue((x + i, y + j, z + k), out var around))
                foreach (var n in around)
                    if (Vector3.Dot(n, normal) > Crease * n.Length()) sum += n;
        return sum.LengthSquared() > 1e-6f ? Vector3.Normalize(sum) : normal;
    }

    /// <summary>The normal of the rounded shape at a point of a flat face, cut into the same fan as its skin.</summary>
    public Vector3 At(IReadOnlyList<Vector3[]> faces, Vector3 p, Vector3 normal)
    {
        float best = float.MaxValue;
        var found = normal;
        foreach (var f in faces)
            for (int i = 1; i + 1 < f.Length; i++)
            {
                Vector3 a = f[0], ab = f[i] - a, ac = f[i + 1] - a, n = Vector3.Cross(ab, ac);
                float area = n.LengthSquared();
                if (area < 1e-4f) continue;
                float v = Vector3.Dot(Vector3.Cross(p - a, ac), n) / area, w = Vector3.Dot(Vector3.Cross(ab, p - a), n) / area;
                float outside = MathF.Max(0, MathF.Max(-v, MathF.Max(-w, v + w - 1)));
                if (outside >= best) continue;
                best = outside;
                v = Math.Clamp(v, 0, 1);
                w = Math.Clamp(w, 0, 1 - v);
                found = DecorKitGeometry.SafeNormalize(At(a, normal) * (1 - v - w) + At(f[i], normal) * v + At(f[i + 1], normal) * w, normal);
                if (outside == 0) return found;
            }
        return found;
    }

    public static DecorGround Of(IEnumerable<InterpretedSurfaceRun> runs)
    {
        var ground = new DecorGround();
        foreach (var run in runs)
            if (!run.IsPatch && run.IsNatural)
                foreach (var face in run.Polygons) ground.Add(face, run.Normal);
        return ground;
    }

    /// <summary>Lets the baked light fall on the rounded shape, as the lamps of the live scene do.</summary>
    internal static void Soften(InterpretedMap map, IEnumerable<DecorSolvedSurface> surfaces)
    {
        DecorGround? ground = null;
        foreach (var surface in surfaces)
        {
            if (surface.Probes is not { } frame || !Is(surface.Finish.Material) || frame.Run.IsPatch) continue;
            ground ??= Of(map.Surfaces);
            frame.Bend((p, n) => ground.At(frame.Run.Polygons, p, n));
        }
    }

    /// <summary>Rounds the skins of the ground, and closes the hair cracks their offset leaves along the ridges.</summary>
    public static void Round(IEnumerable<(DecorSolvedSurface Surface, DecorSurfaceSkinMesh Skin)> skins, float offset)
    {
        var natural = skins.Where(s => s.Surface.SourceFaces.All(f => f.BrushId != 0)).ToArray();
        if (natural.Length == 0) return;
        var ground = new DecorGround();
        foreach (var (_, skin) in natural)
            foreach (var (from, to) in Faces(skin))
                ground.Add(Enumerable.Range(from, to - from).Select(i => skin.VerticesQuake[i] - skin.NormalsQuake[i] * offset).ToArray(), skin.NormalsQuake[from]);
        foreach (var (_, skin) in natural)
            for (int i = 0; i < skin.VerticesQuake.Count; i++)
            {
                Vector3 flat = skin.NormalsQuake[i], corner = skin.VerticesQuake[i] - flat * offset, round = ground.At(corner, flat);
                skin.NormalsQuake[i] = round;
                skin.VerticesQuake[i] = corner + round * (offset / MathF.Max(.5f, Vector3.Dot(round, flat)));
            }
    }

    // A skin is a row of fans, each starting at its lowest vertex.
    private static IEnumerable<(int From, int To)> Faces(DecorSurfaceSkinMesh skin)
    {
        int from = 0;
        for (int i = 0; i < skin.Indices.Count; i += 3)
        {
            if (skin.Indices[i] == from) continue;
            yield return (from, skin.Indices[i]);
            from = skin.Indices[i];
        }
        if (skin.VerticesQuake.Count > from) yield return (from, skin.VerticesQuake.Count);
    }
}
