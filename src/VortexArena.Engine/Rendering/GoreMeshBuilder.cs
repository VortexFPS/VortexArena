using System.Numerics;

namespace VortexArena.Engine.Rendering;

/// <summary>The pieces a body comes apart into.</summary>
public enum GorePart
{
    Torso,
    Head,
    LeftArm,
    RightArm,
    LeftLeg,
    RightLeg,
}

/// <summary>One surface of a skinned model in its bind pose. Bones and weights are four to a vertex.</summary>
public readonly record struct GoreSource(
    Vector3[] Positions, Vector3[] Normals, Vector2[] Uvs, int[] Bones, float[] Weights, int[] Indices,
    float[]? Tangents = null);

/// <summary>Finished geometry, ready to upload. <see cref="Source"/> is the surface it was cut from, -1 for flesh.</summary>
public sealed class GoreSurface
{
    public int Source { get; init; } = -1;
    public List<Vector3> Positions { get; } = new();
    public List<Vector3> Normals { get; } = new();
    public List<Vector2> Uvs { get; } = new();
    public List<Vector4> Colors { get; } = new();
    public List<float>? Tangents { get; init; }
    public List<int> Indices { get; } = new();

    internal int Add(Vector3 position, Vector3 normal, Vector4 color, Vector2 uv = default)
    {
        Positions.Add(position);
        Normals.Add(normal);
        Uvs.Add(uv);
        Colors.Add(color);
        return Positions.Count - 1;
    }

    internal void Triangle(int a, int b, int c)
    {
        Indices.Add(a);
        Indices.Add(b);
        Indices.Add(c);
    }
}

/// <summary>A severed piece. Its vertices are in the model's bind pose, moved so the piece turns about its middle.</summary>
public sealed class GorePartMesh
{
    public GorePart Part { get; init; }
    /// <summary>The bone the piece hangs on: where that bone is when the body bursts, the piece starts.</summary>
    public int Anchor { get; init; }
    /// <summary>Where the middle of the piece is in the bind pose.</summary>
    public Vector3 Center { get; init; }
    public Vector3 LongAxis { get; init; }
    public float HalfLength { get; init; }
    /// <summary>How far from its long axis its skin lies on average: how high it rests above the floor.</summary>
    public float Thickness { get; init; }
    /// <summary>The player's own skin, with COLOR.r = how close to a cut and COLOR.g = 1, takes blood
    /// (GoreShaders.BloodCoat).</summary>
    public List<GoreSurface> Skin { get; } = new();
    /// <summary>What closes the cuts (GoreShaders.Flesh).</summary>
    public GoreSurface Flesh { get; } = new();
    /// <summary>How many separate cuts were closed.</summary>
    public int Cuts { get; set; }
}

/// <summary>
/// Cuts a player model into head, torso, arms and legs, so the limbs that fly are the victim's own: its skin,
/// its clothes, and through the skin shader its team colours. Runs once for each model while it loads, off the
/// main thread; it knows nothing of the engine.
///
/// <para>The cut follows the skeleton. Every vertex says how much each bone moves it, so the share of the arm's
/// bones is 1 in the hand, 0 in the chest and passes the share of the torso somewhere in the shoulder. The
/// triangles are clipped exactly there. Neighbouring pieces compute the same cut, so together they are the whole
/// body, with no triangle missing or doubled.</para>
///
/// <para>What the clipping leaves open is closed with raw flesh round a broken bone: the cut edges are joined
/// into loops by where their ends lie (a model's surfaces share no vertices), and each loop gets a cap.</para>
/// </summary>
public static class GoreMeshBuilder
{
    public const int PartCount = 6;
    private const float SoakLength = 11f;     // Quake units the blood reaches from a cut
    private const float LeastBlood = 0.22f;   // spatter everywhere else
    private const float SmallestLoop = 0.6f;  // below this it is a strap or a crumb, not a limb
    private const float KeySize = 1f / 32f;

    private static readonly Vector4 Bone = new(0.86f, 0.78f, 0.62f, 0.35f);
    private static readonly Vector4 Marrow = new(0.34f, 0.05f, 0.04f, 1f);
    private static readonly Vector4 Muscle = new(0.55f, 0.05f, 0.045f, 1f);
    private static readonly Vector4 Fat = new(0.72f, 0.38f, 0.24f, 0.8f);
    private static readonly Vector4 Rim = new(0.30f, 0.015f, 0.015f, 1f);

    /// <summary>
    /// Which piece each bone belongs to, or null when this is not a body: a gun or a monster with bones of its
    /// own. Told by name, since the leg's control bones hang off the root and not off the hip.
    /// </summary>
    public static GorePart[]? Regions(IReadOnlyList<string> names, IReadOnlyList<int> parents)
    {
        var regions = new GorePart[names.Count];
        int found = 0;
        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i].ToLowerInvariant();
            bool left = name.EndsWith("_l", StringComparison.Ordinal);
            bool right = name.EndsWith("_r", StringComparison.Ordinal);
            string stem = left || right ? name[..^2] : name;
            if (stem.StartsWith("mid_", StringComparison.Ordinal))
                stem = stem[4..];
            GorePart? own = stem switch
            {
                "head" or "neck" => GorePart.Head,
                "arm" or "upperarm" or "forearm" or "elbow" or "hand" when left => GorePart.LeftArm,
                "arm" or "upperarm" or "forearm" or "elbow" or "hand" when right => GorePart.RightArm,
                "leg" or "upperleg" or "lowerleg" or "knee" or "foot" or "toe" when left => GorePart.LeftLeg,
                "leg" or "upperleg" or "lowerleg" or "knee" or "foot" or "toe" when right => GorePart.RightLeg,
                "shoulder" or "hip" => GorePart.Torso,
                _ when stem.StartsWith("spine", StringComparison.Ordinal) => GorePart.Torso,
                _ => null,
            };
            int parent = parents[i];
            regions[i] = own ?? (parent >= 0 && parent < i ? regions[parent] : GorePart.Torso);
            if (own is { } part)
                found |= 1 << (int)part;
        }
        return found == (1 << PartCount) - 1 ? regions : null;
    }

    /// <summary>The bone a piece hangs on.</summary>
    public static int Anchor(GorePart part, IReadOnlyList<string> names)
    {
        ReadOnlySpan<string> wanted = part switch
        {
            GorePart.Head => new[] { "head", "neck" },
            GorePart.LeftArm => new[] { "upperarm_l", "forearm_l" },
            GorePart.RightArm => new[] { "upperarm_r", "forearm_r" },
            GorePart.LeftLeg => new[] { "upperleg_l", "lowerleg_l" },
            GorePart.RightLeg => new[] { "upperleg_r", "lowerleg_r" },
            _ => new[] { "spine3", "spine2", "spine1" },
        };
        foreach (string want in wanted)
            for (int i = 0; i < names.Count; i++)
                if (string.Equals(names[i], want, StringComparison.OrdinalIgnoreCase))
                    return i;
        return 0;
    }

    /// <summary>The pieces of a model, or null when it is not a body.</summary>
    public static GorePartMesh[]? Build(IReadOnlyList<GoreSource> surfaces, IReadOnlyList<string> names,
        IReadOnlyList<int> parents)
    {
        if (Regions(names, parents) is not { } regions)
            return null;

        var shares = new float[surfaces.Count][];
        for (int s = 0; s < surfaces.Count; s++)
            shares[s] = Shares(surfaces[s], regions);

        var parts = new List<GorePartMesh>(PartCount);
        for (int p = 0; p < PartCount; p++)
            if (Cut(surfaces, shares, (GorePart)p, Anchor((GorePart)p, names)) is { } part)
                parts.Add(part);
        return parts.Count >= 2 ? parts.ToArray() : null;
    }

    // For each vertex and piece: above zero inside the piece, below outside. At a vertex exactly one is above.
    private static float[] Shares(in GoreSource surface, GorePart[] regions)
    {
        int count = surface.Positions.Length;
        var inside = new float[count * PartCount];
        Span<float> sum = stackalloc float[PartCount];
        for (int v = 0; v < count; v++)
        {
            sum.Clear();
            for (int k = v * 4; k < v * 4 + 4; k++)
                if (surface.Weights[k] > 0f && (uint)surface.Bones[k] < (uint)regions.Length)
                    sum[(int)regions[surface.Bones[k]]] += surface.Weights[k];
            int owner = 0;
            for (int p = 1; p < PartCount; p++)
                if (sum[p] > sum[owner])
                    owner = p;
            for (int p = 0; p < PartCount; p++)
            {
                float others = 0f;
                for (int q = 0; q < PartCount; q++)
                    if (q != p)
                        others = MathF.Max(others, sum[q]);
                float share = sum[p] - others;
                inside[v * PartCount + p] = p == owner ? MathF.Max(share, 1e-3f) : MathF.Min(share, -1e-3f);
            }
        }
        return inside;
    }

    private readonly record struct Edge(Vector3 A, Vector3 B, Vector3 Out);

    private static GorePartMesh? Cut(IReadOnlyList<GoreSource> surfaces, float[][] shares, GorePart part, int anchor)
    {
        var skins = new List<GoreSurface>();
        var edges = new List<Edge>();
        Span<int> kept = stackalloc int[4];
        for (int s = 0; s < surfaces.Count; s++)
        {
            GoreSource source = surfaces[s];
            float[] inside = shares[s];
            var skin = new GoreSurface { Source = s, Tangents = source.Tangents is null ? null : new List<float>() };
            var copied = new Dictionary<int, int>();
            var cut = new Dictionary<(int, int), int>();
            float Share(int vertex) => inside[vertex * PartCount + (int)part];

            int Copy(int vertex)
            {
                if (copied.TryGetValue(vertex, out int at))
                    return at;
                at = skin.Add(source.Positions[vertex], source.Normals[vertex], default, source.Uvs[vertex]);
                if (skin.Tangents is { } tangents)
                    for (int k = 0; k < 4; k++)
                        tangents.Add(source.Tangents![vertex * 4 + k]);
                return copied[vertex] = at;
            }

            int Between(int a, int b)
            {
                // Always from the lower index, so both pieces and both triangles round to the same point.
                (int low, int high) = a < b ? (a, b) : (b, a);
                if (cut.TryGetValue((low, high), out int at))
                    return at;
                float t = Share(low) / (Share(low) - Share(high));
                Vector3 normal = Vector3.Lerp(source.Normals[low], source.Normals[high], t);
                at = skin.Add(Vector3.Lerp(source.Positions[low], source.Positions[high], t), Unit(normal, Vector3.UnitY),
                    default, Vector2.Lerp(source.Uvs[low], source.Uvs[high], t));
                if (skin.Tangents is { } tangents)
                {
                    float[] from = source.Tangents!;
                    for (int k = 0; k < 3; k++)
                        tangents.Add(from[low * 4 + k] + (from[high * 4 + k] - from[low * 4 + k]) * t);
                    tangents.Add(from[low * 4 + 3]);
                }
                return cut[(low, high)] = at;
            }

            for (int i = 0; i + 2 < source.Indices.Length; i += 3)
            {
                int count = 0, from = -1, to = -1;
                Vector3 within = default, without = default;
                int ins = 0;
                for (int k = 0; k < 3; k++)
                {
                    int a = source.Indices[i + k], b = source.Indices[i + (k + 1) % 3];
                    bool aIn = Share(a) > 0f, bIn = Share(b) > 0f;
                    if (aIn)
                    {
                        kept[count++] = Copy(a);
                        within += source.Positions[a];
                        ins++;
                    }
                    else
                        without += source.Positions[a];
                    if (aIn == bIn)
                        continue;
                    int at = Between(a, b);
                    kept[count++] = at;
                    if (aIn) from = at;
                    else to = at;
                }
                for (int k = 2; k < count; k++)
                    skin.Triangle(kept[0], kept[k - 1], kept[k]);
                if (from >= 0 && to >= 0)
                    edges.Add(new Edge(skin.Positions[from], skin.Positions[to],
                        Unit(without / (3 - ins) - within / ins, Vector3.Zero)));
            }
            if (skin.Indices.Count > 0)
                skins.Add(skin);
        }

        int triangles = skins.Sum(s => s.Indices.Count / 3);
        if (triangles < 4)
            return null;

        (Vector3 center, Vector3 axis, float half, float thickness) = Measure(skins);
        var mesh = new GorePartMesh
        {
            Part = part, Anchor = anchor, Center = center, LongAxis = axis, HalfLength = half, Thickness = thickness,
        };
        Soak(skins, edges);
        mesh.Cuts = Close(mesh.Flesh, edges);
        mesh.Skin.AddRange(skins);
        foreach (GoreSurface surface in skins.Append(mesh.Flesh))
            for (int v = 0; v < surface.Positions.Count; v++)
                surface.Positions[v] -= center;
        return mesh;
    }

    private static void Soak(List<GoreSurface> skins, List<Edge> edges)
    {
        // The ends of the cut on a coarse grid: a few dozen points instead of a few hundred.
        var ends = new HashSet<(int, int, int)>();
        foreach (Edge e in edges)
            ends.Add(((int)MathF.Round(e.A.X), (int)MathF.Round(e.A.Y), (int)MathF.Round(e.A.Z)));
        Vector3[] points = ends.Select(e => new Vector3(e.Item1, e.Item2, e.Item3)).ToArray();
        foreach (GoreSurface skin in skins)
            for (int v = 0; v < skin.Positions.Count; v++)
            {
                float nearest = float.MaxValue;
                foreach (Vector3 point in points)
                    nearest = MathF.Min(nearest, Vector3.DistanceSquared(point, skin.Positions[v]));
                float gore = Math.Clamp(1f - MathF.Sqrt(nearest) / SoakLength, LeastBlood, 1f);
                skin.Colors[v] = new Vector4(gore, 1f, 0f, 1f);
            }
    }

    private static (int, int, int) Key(Vector3 p)
        => ((int)MathF.Round(p.X / KeySize), (int)MathF.Round(p.Y / KeySize), (int)MathF.Round(p.Z / KeySize));

    // Joins the edges into loops and caps each. Returns how many there were.
    private static int Close(GoreSurface flesh, List<Edge> edges)
    {
        var ids = new Dictionary<(int, int, int), int>();
        var up = new List<int>();
        int Id(Vector3 p)
        {
            if (ids.TryGetValue(Key(p), out int id))
                return id;
            up.Add(up.Count);
            return ids[Key(p)] = up.Count - 1;
        }
        int Root(int i)
        {
            while (up[i] != i)
                i = up[i] = up[up[i]];
            return i;
        }
        foreach (Edge e in edges)
            up[Root(Id(e.A))] = Root(Id(e.B));

        var loops = new List<(List<Edge> Edges, Vector3 Middle, float Radius, Vector3 Normal)>();
        foreach (var group in edges.GroupBy(e => Root(Id(e.A))))
        {
            List<Edge> loop = group.Where(e => Vector3.DistanceSquared(e.A, e.B) > 1e-8f).ToList();
            if (loop.Count < 3)
                continue;
            Vector3 middle = default, outward = default, area = default;
            float length = 0f, radius = 0f;
            foreach (Edge e in loop)
            {
                float l = Vector3.Distance(e.A, e.B);
                middle += (e.A + e.B) * 0.5f * l;
                outward += e.Out * l;
                length += l;
            }
            middle /= length;
            foreach (Edge e in loop)
            {
                area += Vector3.Cross(e.A - middle, e.B - middle);
                radius += Vector3.Distance((e.A + e.B) * 0.5f, middle) * Vector3.Distance(e.A, e.B);
            }
            radius /= length;
            if (radius < SmallestLoop)
                continue;
            Vector3 normal = Unit(area, Unit(outward, Vector3.UnitY));
            if (Vector3.Dot(normal, outward) < 0f)
                normal = -normal;
            loops.Add((loop, middle, radius, normal));
        }

        foreach (var loop in loops)
        {
            Cap(flesh, loop.Edges, loop.Middle, loop.Radius, loop.Normal);
            // Clothes are a second skin round the first and make a second loop. One bone is enough.
            if (!loops.Any(o => o.Radius > loop.Radius && Vector3.Distance(o.Middle, loop.Middle) < o.Radius))
                BrokenBone(flesh, loop.Middle, loop.Radius, loop.Normal);
        }
        return loops.Count;
    }

    // From the rim inward: how far in, how far it bulges out, and the tissue there.
    private static readonly (float In, float Out, float Rough, Vector4 Color)[] Rings =
    {
        (1.00f, 0.00f, 0.00f, Rim),
        (0.90f, 0.06f, 0.10f, Fat),
        (0.72f, 0.10f, 0.26f, Muscle),
        (0.34f, 0.16f, 0.22f, Muscle),
        (0.00f, 0.10f, 0.00f, Marrow),
    };

    private static void Cap(GoreSurface flesh, List<Edge> loop, Vector3 middle, float radius, Vector3 normal)
    {
        float height = MathF.Min(radius, 6f);
        foreach (Edge e in loop)
        {
            int before = -1;
            for (int r = 0; r < Rings.Length; r++)
            {
                (float scale, float bulge, float rough, Vector4 color) = Rings[r];
                int a = Point(e.A), b = Point(e.B);
                if (before >= 0)
                {
                    // The skin ends going A to B, so the cap that continues it goes B to A.
                    flesh.Triangle(before + 1, before, a);
                    if (scale > 0f)
                        flesh.Triangle(before + 1, a, b);
                }
                before = a;

                int Point(Vector3 rim)
                {
                    // The roughness comes from the place on the rim, so neighbours agree and no gap opens.
                    float torn = Hash(Key(rim), r);
                    Vector3 at = middle + (rim - middle) * scale + normal * height * (bulge + rough * (torn - 0.35f));
                    Vector3 lean = Unit(rim - middle, Vector3.Zero) * (scale * 0.5f + (torn - 0.5f) * 0.5f);
                    float shade = 0.75f + 0.5f * torn;
                    return flesh.Add(at, Unit(normal + lean, normal),
                        new Vector4(color.X * shade, color.Y * shade, color.Z * shade, color.W));
                }
            }
        }

        // Shreds that hang from the rim.
        int step = Math.Max(1, loop.Count / 6);
        for (int i = 0; i < loop.Count; i += step)
        {
            Edge e = loop[i];
            float random = Hash(Key(e.A), 11);
            Vector3 along = Unit(e.B - e.A, Vector3.UnitX) * radius * 0.16f;
            Vector3 root = Vector3.Lerp(e.A, middle, 0.08f);
            Vector3 tip = root + normal * height * (0.35f + 0.6f * random) + (e.A - middle) * (0.25f * random);
            Vector3 side = Unit(e.A - middle, normal);
            int a = flesh.Add(root - along, side, Muscle), b = flesh.Add(root + along, side, Muscle);
            int c = flesh.Add(tip, side, Rim);
            flesh.Triangle(a, b, c);
        }
    }

    private static void BrokenBone(GoreSurface flesh, Vector3 middle, float radius, Vector3 normal)
    {
        float thick = Math.Clamp(radius * 0.24f, 0.35f, 1.5f), length = Math.Clamp(radius * 0.7f, 1f, 4f);
        Vector3 x = Unit(Vector3.Cross(normal, MathF.Abs(normal.Y) < 0.8f ? Vector3.UnitY : Vector3.UnitX), Vector3.UnitX);
        Vector3 y = Vector3.Cross(normal, x);
        const int Sides = 7;
        int core = flesh.Add(middle + normal * length * 0.55f, normal, Marrow);
        int first = flesh.Positions.Count;
        for (int i = 0; i < Sides; i++)
        {
            float angle = i * MathF.Tau / Sides;
            Vector3 side = x * MathF.Cos(angle) + y * MathF.Sin(angle);
            float splinter = 0.6f + 0.55f * Hash(Key(middle + side), 5);
            flesh.Add(middle + side * thick * 1.15f, side, Marrow);
            flesh.Add(middle + side * thick + normal * length * splinter * 0.45f, side, Bone);
            flesh.Add(middle + side * thick * 0.85f + normal * length * splinter, Unit(side + normal, side), Bone);
        }
        for (int i = 0; i < Sides; i++)
        {
            int a = first + i * 3, b = first + (i + 1) % Sides * 3;
            for (int k = 0; k < 2; k++)
            {
                flesh.Triangle(a + k, b + k, b + k + 1);
                flesh.Triangle(a + k, b + k + 1, a + k + 1);
            }
            flesh.Triangle(core, a + 2, b + 2);
        }
    }

    // The middle by area and not by vertex, since hands and faces have most of the vertices.
    private static (Vector3 Center, Vector3 Axis, float Half, float Thickness) Measure(List<GoreSurface> skins)
    {
        Vector3 center = default;
        float total = 0f;
        foreach ((Vector3 at, float area) in Triangles(skins))
        {
            center += at * area;
            total += area;
        }
        center /= MathF.Max(total, 1e-6f);

        float xx = 0, yy = 0, zz = 0, xy = 0, xz = 0, yz = 0;
        foreach ((Vector3 at, float area) in Triangles(skins))
        {
            Vector3 d = at - center;
            xx += d.X * d.X * area; yy += d.Y * d.Y * area; zz += d.Z * d.Z * area;
            xy += d.X * d.Y * area; xz += d.X * d.Z * area; yz += d.Y * d.Z * area;
        }
        Vector3 axis = xx >= yy && xx >= zz ? Vector3.UnitX : yy >= zz ? Vector3.UnitY : Vector3.UnitZ;
        for (int i = 0; i < 24; i++)
            axis = Unit(new Vector3(xx * axis.X + xy * axis.Y + xz * axis.Z,
                xy * axis.X + yy * axis.Y + yz * axis.Z, xz * axis.X + yz * axis.Y + zz * axis.Z), axis);

        float half = 0f, away = 0f;
        foreach (GoreSurface skin in skins)
            foreach (Vector3 p in skin.Positions)
                half = MathF.Max(half, MathF.Abs(Vector3.Dot(p - center, axis)));
        foreach ((Vector3 at, float area) in Triangles(skins))
        {
            Vector3 d = at - center;
            away += (d - axis * Vector3.Dot(d, axis)).Length() * area;
        }
        return (center, axis, half, away / MathF.Max(total, 1e-6f));
    }

    private static IEnumerable<(Vector3 At, float Area)> Triangles(List<GoreSurface> skins)
    {
        foreach (GoreSurface skin in skins)
            for (int i = 0; i + 2 < skin.Indices.Count; i += 3)
            {
                Vector3 a = skin.Positions[skin.Indices[i]], b = skin.Positions[skin.Indices[i + 1]],
                    c = skin.Positions[skin.Indices[i + 2]];
                yield return ((a + b + c) / 3f, Vector3.Cross(b - a, c - a).Length() * 0.5f);
            }
    }

    private static float Hash((int X, int Y, int Z) key, int salt)
    {
        uint h = (uint)(key.X * 73856093 ^ key.Y * 19349663 ^ key.Z * 83492791 ^ salt * 1640531527);
        h ^= h >> 15;
        h *= 2246822519u;
        h ^= h >> 13;
        return (h & 0xFFFFFF) / 16777216f;
    }

    internal static Vector3 Unit(Vector3 v, Vector3 otherwise)
    {
        float length = v.Length();
        return length > 1e-6f ? v / length : otherwise;
    }
}
