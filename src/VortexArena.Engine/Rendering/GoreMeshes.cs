using System.Numerics;

namespace VortexArena.Engine.Rendering;

/// <summary>What a body holds: the loose pieces that fly out besides its limbs.</summary>
public enum GoreOrgan
{
    Gut,
    Entrails,
    Rib,
    BoneShard,
    Meat,
    Gristle,
    Organ,
    /// <summary>A bead of blood, big enough to shine.</summary>
    Drop,
}

/// <summary>
/// The shapes of guts, ribs and meat, computed and not modelled. Each is made once and drawn many times. The
/// numbers are fixed, so a shape is the same on every machine. Vertex colour as GoreShaders.Flesh reads it.
/// </summary>
public static class GoreMeshes
{
    public const int Count = 8;

    /// <summary>How high above the floor a piece rests, in Quake units.</summary>
    public static float RestHeight(GoreOrgan organ) => organ switch
    {
        GoreOrgan.Rib or GoreOrgan.BoneShard => 0.8f,
        GoreOrgan.Gut or GoreOrgan.Entrails => 1.2f,
        GoreOrgan.Drop => 0.4f,
        _ => 1.6f,
    };

    public static GoreSurface Build(GoreOrgan organ)
    {
        var mesh = new GoreSurface();
        var pink = new Vector4(0.66f, 0.27f, 0.22f, 1f);
        var red = new Vector4(0.50f, 0.04f, 0.035f, 1f);
        var dark = new Vector4(0.27f, 0.02f, 0.025f, 1f);
        var bone = new Vector4(0.84f, 0.75f, 0.58f, 0.4f);
        switch (organ)
        {
            case GoreOrgan.Gut: // a length of bowel, wound twice
                Tube(mesh, 40, 7, t => new Vector3(
                        MathF.Cos(t * 13f) * (5.5f - 2f * t), MathF.Sin(t * 7f) * 0.9f + 0.4f * t, MathF.Sin(t * 13f) * (4f - t) + 3f * t),
                    t => 1.05f + 0.24f * MathF.Sin(t * 62f), t => Vector4.Lerp(pink, red, 0.5f + 0.5f * MathF.Sin(t * 23f)));
                break;
            case GoreOrgan.Entrails: // a loose strand with a lump of tissue on it
                Tube(mesh, 28, 6, t => new Vector3((t - 0.5f) * 17f, MathF.Sin(t * 9f) * 0.8f, MathF.Sin(t * 11f) * 2.6f),
                    t => 0.8f + 0.2f * MathF.Sin(t * 48f), t => Vector4.Lerp(red, pink, t));
                Blob(mesh, new Vector3(-7f, 0f, 1f), new Vector3(2.6f, 1.5f, 2.1f), 0.5f, 3, red, dark);
                break;
            case GoreOrgan.Rib:
                Tube(mesh, 14, 6, t => new Vector3(MathF.Cos(t * 2.3f) * 5.5f - 2f, 0.3f * t, MathF.Sin(t * 2.3f) * 5.5f - 3f),
                    t => 0.62f - 0.22f * t, t => Vector4.Lerp(red, bone, Math.Clamp(t * 5f - 0.6f, 0f, 1f)));
                Blob(mesh, new Vector3(3.4f, 0f, -2.6f), new Vector3(1.5f, 1.1f, 1.6f), 0.55f, 5, red, dark);
                break;
            case GoreOrgan.BoneShard:
                Tube(mesh, 7, 6, t => new Vector3((t - 0.5f) * 8f, 0f, 0.5f * MathF.Sin(t * 3f)),
                    t => 0.9f * (1f - 0.75f * t) + 0.22f * MathF.Sin(t * 19f), t => Vector4.Lerp(red, bone, Math.Clamp(t * 3f, 0f, 1f)));
                break;
            case GoreOrgan.Meat:
                Blob(mesh, Vector3.Zero, new Vector3(3.6f, 1.9f, 2.7f), 0.62f, 7, red, new Vector4(0.70f, 0.34f, 0.24f, 0.8f));
                break;
            case GoreOrgan.Gristle:
                Blob(mesh, Vector3.Zero, new Vector3(2.2f, 1.4f, 1.9f), 0.75f, 13, dark, new Vector4(0.74f, 0.42f, 0.30f, 0.7f));
                break;
            case GoreOrgan.Drop:
                var blood = new Vector4(0.44f, 0.012f, 0.012f, 1f);
                Blob(mesh, Vector3.Zero, new Vector3(0.62f, 0.5f, 0.5f), 0.12f, 1, blood, blood, rows: 4, columns: 6);
                break;
            default: // heart or liver, with the stumps of its vessels
                Blob(mesh, Vector3.Zero, new Vector3(2.9f, 2.0f, 2.3f), 0.22f, 17, new Vector4(0.40f, 0.03f, 0.045f, 1f), dark);
                Tube(mesh, 6, 6, t => new Vector3(1.4f + t * 2.6f, 0.8f + 0.7f * t, 0.3f), _ => 0.6f, t => Vector4.Lerp(dark, pink, t));
                Tube(mesh, 6, 6, t => new Vector3(1.0f + t * 1.8f, 0.6f + 0.4f * t, -0.9f - 1.4f * t), _ => 0.45f, t => Vector4.Lerp(dark, pink, t));
                break;
        }
        return mesh;
    }

    private static void Tube(GoreSurface mesh, int steps, int sides, Func<float, Vector3> path,
        Func<float, float> radius, Func<float, Vector4> color)
    {
        int first = mesh.Positions.Count;
        Vector3 up = Vector3.UnitY;
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            Vector3 at = path(t);
            Vector3 along = GoreMeshBuilder.Unit(path(MathF.Min(t + 0.01f, 1.01f)) - path(t - 0.01f), Vector3.UnitX);
            // Carry the frame along the path. Taken anew at each step it would flip where the path turns over.
            up = GoreMeshBuilder.Unit(up - along * Vector3.Dot(up, along), Vector3.UnitZ);
            Vector3 side = Vector3.Cross(along, up);
            for (int k = 0; k < sides; k++)
            {
                float angle = k * MathF.Tau / sides;
                Vector3 n = up * MathF.Cos(angle) + side * MathF.Sin(angle);
                mesh.Add(at + n * MathF.Max(radius(t), 0.05f), n, color(t));
            }
        }
        for (int i = 0; i < steps; i++)
            for (int k = 0; k < sides; k++)
            {
                int a = first + i * sides + k, b = first + i * sides + (k + 1) % sides;
                mesh.Triangle(a, b, b + sides);
                mesh.Triangle(a, b + sides, a + sides);
            }
        foreach ((int ring, float t) in new[] { (first, 0f), (first + steps * sides, 1f) })
        {
            Vector3 end = GoreMeshBuilder.Unit(path(t) - path(1f - t), Vector3.UnitX);
            int tip = mesh.Add(path(t) + end * radius(t) * 0.4f, end, new Vector4(0.27f, 0.02f, 0.025f, 1f));
            for (int k = 0; k < sides; k++)
                mesh.Triangle(tip, ring + k, ring + (k + 1) % sides);
        }
    }

    private static void Blob(GoreSurface mesh, Vector3 middle, Vector3 radii, float rough, int seed, Vector4 low, Vector4 high,
        int rows = 8, int columns = 11)
    {
        int first = mesh.Positions.Count;
        float Lump(Vector3 d) => 0.5f + 0.25f * (MathF.Sin(d.X * 3.1f + seed) * MathF.Cos(d.Y * 4.3f + seed * 1.7f)
            + MathF.Sin(d.Z * 5.7f + d.X * 2.3f + seed * 0.6f));
        for (int r = 0; r <= rows; r++)
            for (int c = 0; c < columns; c++)
            {
                float polar = r * MathF.PI / rows, round = c * MathF.Tau / columns;
                var d = new Vector3(MathF.Sin(polar) * MathF.Cos(round), MathF.Cos(polar), MathF.Sin(polar) * MathF.Sin(round));
                float lump = Lump(d);
                mesh.Add(middle + d * radii * (1f - rough * 0.5f + rough * lump), GoreMeshBuilder.Unit(d / radii, d),
                    Vector4.Lerp(low, high, Math.Clamp(lump * 1.6f - 0.5f, 0f, 1f)));
            }
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < columns; c++)
            {
                int a = first + r * columns + c, b = first + r * columns + (c + 1) % columns;
                if (r > 0)
                    mesh.Triangle(a, b, b + columns);
                if (r < rows - 1)
                    mesh.Triangle(a, b + columns, a + columns);
            }
    }
}
