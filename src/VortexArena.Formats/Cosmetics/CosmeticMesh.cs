using System.Numerics;

namespace VortexArena.Formats.Cosmetics;

/// <summary>
/// A shape made in code, in a model's own space (Quake axes, Z up, the face towards -Y). Faces are counterclockwise
/// seen from outside. The helpers add closed or open skins between rows of points; each has smooth normals of its own,
/// so an edge is sharp exactly where two of them meet.
/// </summary>
public sealed class CosmeticMesh
{
    public readonly List<Vector3> Points = [], Normals = [];
    public readonly List<Vector2> Uv = [];
    public readonly List<int> Faces = [];

    /// <summary>Join rows of equal length. Walking along a row and then to the next one turns left around the outside
    /// normal: for rows that go counterclockwise seen from above, upwards.</summary>
    /// <param name="closed">The last point of a row joins its first.</param>
    /// <param name="paint">Swatch by column; null paints all of it <paramref name="swatch"/>.</param>
    public void Loft(IReadOnlyList<Vector3[]> rows, Swatch swatch, bool closed = true, Func<int, Swatch>? paint = null)
    {
        int across = rows[0].Length, spans = closed ? across : across - 1;
        if (paint != null)
        {
            // Every strip of one colour is a skin of its own, but the normals run on across the seams.
            var whole = Bend(rows, closed);
            for (int j = 0; j < spans; j++)
            {
                int first = Points.Count, k = (j + 1) % across;
                Vector2 uv = CosmeticPalette.Uv(paint(j));
                for (int i = 0; i < rows.Count; i++)
                {
                    Add(rows[i][j], whole[i * across + j], uv);
                    Add(rows[i][k], whole[i * across + k], uv);
                }
                for (int i = 0; i + 1 < rows.Count; i++)
                    Quad(first + i * 2, first + i * 2 + 1, first + i * 2 + 3, first + i * 2 + 2);
            }
            return;
        }
        int start = Points.Count;
        var normals = Bend(rows, closed);
        for (int i = 0; i < rows.Count; i++)
        for (int j = 0; j < across; j++)
            Add(rows[i][j], normals[i * across + j], CosmeticPalette.Uv(swatch));
        for (int i = 0; i + 1 < rows.Count; i++)
        for (int j = 0; j < spans; j++)
        {
            int k = (j + 1) % across;
            Quad(start + i * across + j, start + i * across + k, start + (i + 1) * across + k, start + (i + 1) * across + j);
        }
    }

    /// <summary>A round rod along a path, thick as told at each point, with closed ends.</summary>
    public void Tube(IReadOnlyList<Vector3> path, Func<float, float> radius, Swatch swatch, int sides = 8, bool closed = false,
        float flat = 1, Vector3 flatTowards = default)
    {
        int n = path.Count;
        var rows = new List<Vector3[]>();
        Vector3 side = Vector3.Zero;
        for (int i = 0; i < n; i++)
        {
            Vector3 along = closed
                ? path[(i + 1) % n] - path[(i + n - 1) % n]
                : path[Math.Min(i + 1, n - 1)] - path[Math.Max(i - 1, 0)];
            along = Unit(along, Vector3.UnitZ);
            // Carry the last sideways direction along, so the rod does not twist.
            Vector3 seed = flatTowards != default ? flatTowards
                : side != Vector3.Zero ? side
                : MathF.Abs(along.Z) < .8f ? Vector3.UnitZ : Vector3.UnitX;
            side = Unit(seed - along * Vector3.Dot(seed, along), Vector3.UnitX);
            Vector3 other = Vector3.Cross(along, side);
            float r = radius(n == 1 ? 0 : i / (float)(n - 1));
            var row = new Vector3[sides];
            for (int j = 0; j < sides; j++)
            {
                float a = j * MathF.Tau / sides;
                row[j] = path[i] + side * (MathF.Cos(a) * r * flat) + other * (MathF.Sin(a) * r);
            }
            rows.Add(row);
        }
        if (closed)
            rows.Add(rows[0]);
        else
        {
            rows.Insert(0, Enumerable.Repeat(path[0], sides).ToArray());
            rows.Add(Enumerable.Repeat(path[n - 1], sides).ToArray());
        }
        Loft(rows, swatch);
    }

    public void Ball(Vector3 center, Vector3 radius, Swatch swatch, int sides = 10)
    {
        var rows = new List<Vector3[]>();
        int tall = Math.Max(4, sides / 2);
        for (int i = 0; i <= tall; i++)
        {
            float up = (i / (float)tall - .5f) * MathF.PI;
            var row = new Vector3[sides];
            for (int j = 0; j < sides; j++)
            {
                float a = j * MathF.Tau / sides;
                row[j] = center + radius * new Vector3(MathF.Cos(a) * MathF.Cos(up), MathF.Sin(a) * MathF.Cos(up), MathF.Sin(up));
            }
            rows.Add(row);
        }
        Loft(rows, swatch);
    }

    public void Ball(Vector3 center, float radius, Swatch swatch, int sides = 10) => Ball(center, new Vector3(radius), swatch, sides);

    /// <summary>A block with sharp edges, spanned by three half-axes.</summary>
    public void Box(Vector3 center, Vector3 x, Vector3 y, Vector3 z, Swatch swatch)
    {
        if (Vector3.Dot(Vector3.Cross(x, y), z) < 0)
            z = -z;
        foreach (var (n, a, b) in new[] { (x, y, z), (y, z, x), (z, x, y) })
        foreach (float s in new[] { 1f, -1f })
        {
            Vector3 at = center + n * s, u = a * s;
            Flat([at - u - b, at + u - b, at + u + b, at - u + b], swatch);
        }
    }

    /// <summary>A flat convex or star-shaped plate, counterclockwise seen from its front.</summary>
    public void Flat(Vector3[] outline, Swatch swatch)
    {
        Vector3 middle = outline.Aggregate(Vector3.Zero, (a, b) => a + b) / outline.Length, normal = Vector3.Zero;
        for (int i = 0; i < outline.Length; i++)
            normal += Vector3.Cross(outline[i] - middle, outline[(i + 1) % outline.Length] - middle);
        normal = Unit(normal, Vector3.UnitZ);
        int first = Points.Count;
        Vector2 uv = CosmeticPalette.Uv(swatch);
        Add(middle, normal, uv);
        foreach (Vector3 p in outline)
            Add(p, normal, uv);
        for (int i = 0; i < outline.Length; i++)
            Faces.AddRange([first, first + 1 + i, first + 1 + (i + 1) % outline.Length]);
    }

    /// <summary>A five-pointed star lying on a surface.</summary>
    public void Star(Vector3 center, Vector3 normal, float size, Swatch swatch)
    {
        normal = Unit(normal, -Vector3.UnitY);
        Vector3 right = Unit(Vector3.Cross(Vector3.UnitZ, normal), Vector3.UnitX), up = Vector3.Cross(normal, right);
        var outline = new Vector3[10];
        for (int i = 0; i < 10; i++)
        {
            float a = MathF.PI / 2 + i * MathF.PI / 5, r = i % 2 == 0 ? size : size * .42f;
            outline[i] = center + right * (MathF.Cos(a) * r) + up * (MathF.Sin(a) * r);
        }
        Flat(outline, swatch);
    }

    public void Add(Vector3 p, Vector3 n, Vector2 uv)
    {
        Points.Add(p);
        Normals.Add(n);
        Uv.Add(uv);
    }

    public void Quad(int a, int b, int c, int d)
    {
        // A row can shrink to one point; leave out the faces that vanish there.
        if (Vector3.DistanceSquared(Points[a], Points[b]) > 1e-10f)
            Faces.AddRange([a, b, c]);
        if (Vector3.DistanceSquared(Points[c], Points[d]) > 1e-10f)
            Faces.AddRange([a, c, d]);
    }

    private static Vector3[] Bend(IReadOnlyList<Vector3[]> rows, bool closed)
    {
        int across = rows[0].Length, spans = closed ? across : across - 1;
        var sum = new Vector3[rows.Count * across];
        for (int i = 0; i + 1 < rows.Count; i++)
        for (int j = 0; j < spans; j++)
        {
            int k = (j + 1) % across;
            Vector3 n = Vector3.Cross(rows[i][k] - rows[i + 1][j], rows[i + 1][k] - rows[i][j]);
            sum[i * across + j] += n;
            sum[i * across + k] += n;
            sum[(i + 1) * across + j] += n;
            sum[(i + 1) * across + k] += n;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            // The points of a row that is one place share one normal, and so do those of two rows in one place.
            if (Vector3.DistanceSquared(rows[i][0], rows[i][across / 2]) < 1e-10f)
            {
                Vector3 all = Vector3.Zero;
                for (int j = 0; j < across; j++)
                    all += sum[i * across + j];
                Array.Fill(sum, all, i * across, across);
            }
            for (int j = 0; j < across; j++)
                sum[i * across + j] = Unit(sum[i * across + j], Vector3.UnitZ);
        }
        // A closed ring of rows, like a halo: its first and last row are one.
        int last = (rows.Count - 1) * across;
        if (ReferenceEquals(rows[0], rows[^1]))
            for (int j = 0; j < across; j++)
                sum[j] = sum[last + j] = Unit(sum[j] + sum[last + j], Vector3.UnitZ);
        return sum;
    }

    public static Vector3 Unit(Vector3 v, Vector3 otherwise) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : otherwise;
}
