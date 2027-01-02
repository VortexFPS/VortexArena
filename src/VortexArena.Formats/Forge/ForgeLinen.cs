using System.Numerics;

namespace VortexArena.Formats.Forge;

/// <summary>
/// What a person of the everyday wardrobe wears closest to the skin: underwear, socks and face paint. They have no
/// models of their own but are cut out of the body along smooth lines, through its triangles. Where nothing is worn
/// over them, cloth lies a little above the skin and bridges its hollows, so that it reads as a garment and not as paint.
/// </summary>
internal static class ForgeLinen
{
    // How far cloth stands off the skin, and how far the skin runs on below its edge.
    private const float Thick = .11f,
        Under = .45f;

    // Where two pieces meet at the waist no skin runs on below them.
    private sealed record Piece(string Slot, Func<Vector3, float> Inside, bool Lifted, Func<Vector3, float>? Waist = null);

    /// <summary>Divides the body into its bare skin and what is worn on it.</summary>
    /// <param name="faces">The triangles of the body that other clothes do not hide.</param>
    /// <param name="bare">Whether nothing is worn over a slot.</param>
    public static IEnumerable<(string Slot, ForgePart Part)> Cut(ForgePart body, List<int> faces, ForgeDesign d, Func<string, bool> bare, Matrix4x4[] pose)
    {
        var mesh = new Knife(body);
        foreach (var piece in Pieces(d, bare))
        {
            var (inside, waist) = (piece.Inside, piece.Waist);
            var cut = mesh.Clip(faces, v => MathF.Min(inside(v), waist?.Invoke(v) ?? 99));
            if (cut.Count == 0)
                continue;
            float under = piece.Lifted ? Under : 0;
            faces = mesh.Clip(faces, v => MathF.Max(under - inside(v), -waist?.Invoke(v) - .001f ?? -99));
            var part = mesh.Part(cut);
            yield return (piece.Slot, piece.Lifted ? ForgeShading.Smooth(Drape(part), pose) : part);
        }
        if (faces.Count > 0)
            yield return ("Skin", mesh.Part(faces));
    }

    // Each takes what the ones before it left over. All measures are in the bind pose, with the arms held out.
    private static IEnumerable<Piece> Pieces(ForgeDesign d, Func<string, bool> bare)
    {
        if (d.Pick("Markings") is { Length: > 0 } mark)
            yield return new("Markings", v => MathF.Min(-v.Y, Paint(mark, v)), false);
        float sock = d.Pick("Socks") switch
        {
            "" => float.NegativeInfinity,
            "High" => -10,
            "Crew" => -15,
            _ => -19,
        };
        if (sock > -99)
            yield return new("Socks", v => sock - v.Z, bare("Shoes") && bare("Bottom"));
        float hem = d.Pick("Under bottom") switch
        {
            "Leggings" => -19.5f,
            "Cycling" => -4,
            _ => 1,
        };
        yield return new("Under bottom", v => v.Z - hem, bare("Bottom"), v => Waist - v.Z);
        string top = d.Pick("Under top");
        yield return new("Under top", v => Shirt(top, v), bare("Top"), v => v.Z - Waist);
    }

    private const float Waist = 11;

    private static float Shirt(string cut, Vector3 v)
    {
        float x = Math.Abs(v.X);
        // A round opening for the neck, deeper in front.
        float back = Math.Clamp(v.Y / 2, -1, 1);
        float Neck(float wide, float deep) =>
            (new Vector2(x / wide, (v.Z - 29.5f) / (v.Z > 29.5f ? 99 : deep)).Length() - 1) * MathF.Min(wide, deep);
        return cut switch
        {
            "Long sleeve" => MathF.Min(27 - x, Neck(3.9f, 3.3f - .9f * back)),
            "High collar" => MathF.Min(13 - x, 30.2f + .25f * v.Y - v.Z),
            // Straps over the shoulders, and room for the arms.
            _ => MathF.Min(7.9f - 2.1f * Math.Clamp((v.Z - 19) / 5, 0, 1) - x, Neck(3.5f, 5.6f - back)),
        };
    }

    private static float Paint(string mark, Vector3 v)
    {
        float x = Math.Abs(v.X);
        return mark switch
        {
            "Stripe" => MathF.Min(v.Z - 32, .4f - Math.Abs(v.X - 1)),
            "Circuit" => MathF.Min(MathF.Min(v.Z - 30, 35 - v.Z), .32f - Math.Abs(x - 2)),
            _ => MathF.Min(x - .7f, .5f - Math.Abs(v.Z - 33 + x * .3f)),
        };
    }

    // Cloth does not follow the body into every detail: it is smoothed as a whole first, and then drawn taut over the
    // hollows that are left.
    private static ForgePart Drape(ForgePart part)
    {
        var ids = new Dictionary<(int, int, int), int>();
        var at = new int[part.Points.Length];
        var points = new List<Vector3>();
        var outward = new List<Vector3>();
        for (int i = 0; i < at.Length; i++)
        {
            var p = Vector3.Round(part.Points[i] * 512);
            if (!ids.TryGetValue(((int)p.X, (int)p.Y, (int)p.Z), out at[i]))
            {
                ids[((int)p.X, (int)p.Y, (int)p.Z)] = at[i] = points.Count;
                points.Add(part.Points[i]);
                outward.Add(default);
            }
            outward[at[i]] += part.Normals![i];
        }
        var edges = new Dictionary<(int, int), int>();
        for (int i = 0; i < part.Faces.Length; i += 3)
            for (int k = 0; k < 3; k++)
            {
                int a = at[part.Faces[i + k]],
                    b = at[part.Faces[i + (k + 1) % 3]];
                if (a != b)
                    edges[(Math.Min(a, b), Math.Max(a, b))] = edges.GetValueOrDefault((Math.Min(a, b), Math.Max(a, b))) + 1;
            }
        // The edges of the cloth stay where they were cut.
        var rim = new bool[points.Count];
        foreach (var ((a, b), uses) in edges)
            if (uses == 1)
                rim[a] = rim[b] = true;
        var now = points.ToArray();
        for (int i = 0; i < now.Length; i++)
            outward[i] = outward[i].LengthSquared() > 1e-12f ? Vector3.Normalize(outward[i]) : default;
        var away = outward.ToArray();
        var sum = new Vector3[now.Length];
        var count = new int[now.Length];
        void Relax(float much, Vector3[] floor)
        {
            Array.Clear(sum);
            Array.Clear(count);
            foreach (var (a, b) in edges.Keys)
            {
                sum[a] += now[b];
                sum[b] += now[a];
                count[a]++;
                count[b]++;
            }
            for (int i = 0; i < now.Length; i++)
            {
                if (rim[i] || count[i] == 0)
                    continue;
                now[i] += (sum[i] / count[i] - now[i]) * much;
                if (Vector3.Dot(now[i] - floor[i], away[i]) is < 0 and var off)
                    now[i] -= away[i] * off;
            }
        }
        for (int pass = 0; pass < 2; pass++)
            now = Soften(now, away, edges.Keys, rim);
        var smooth = (Vector3[])now.Clone();
        for (int pass = 0; pass < 12; pass++)
            Relax(.6f, smooth);
        var draped = new Vector3[at.Length];
        for (int i = 0; i < at.Length; i++)
            draped[i] = now[at[i]] + away[at[i]] * Thick;
        return part with { Points = draped };
    }

    // Takes out what is smaller than a hand and keeps the size of what is larger: every point moves to the middle of the
    // cloth around it, and back by what the cloth around it moved. Close to an edge nothing moves.
    private static Vector3[] Soften(Vector3[] points, Vector3[] outward, IEnumerable<(int, int)> edges, bool[] rim)
    {
        const float wide = 1.5f;
        int n = points.Length;
        // Where points lie close together each of them stands for less cloth.
        var area = new float[n];
        var count = new int[n];
        foreach (var (a, b) in edges)
        {
            float l = Vector3.DistanceSquared(points[a], points[b]);
            area[a] += l;
            area[b] += l;
            count[a]++;
            count[b]++;
        }
        for (int i = 0; i < n; i++)
            area[i] /= Math.Max(count[i], 1);
        Vector3[] Around(Vector3[] what)
        {
            var mean = new Vector3[n];
            Parallel.For(
                0,
                n,
                i =>
                {
                    var sum = Vector3.Zero;
                    float all = 0;
                    for (int j = 0; j < n; j++)
                    {
                        float far = Vector3.DistanceSquared(points[i], points[j]),
                            same = Vector3.Dot(outward[i], outward[j]);
                        if (far > 6 * wide * wide || same <= 0)
                            continue;
                        float w = area[j] * same * MathF.Exp(-far / (2 * wide * wide));
                        sum += what[j] * w;
                        all += w;
                    }
                    mean[i] = all > 0 ? sum / all : what[i];
                }
            );
            return mean;
        }
        // Which way is out should not follow the details either.
        for (int pass = 0; pass < 2; pass++)
        {
            var even = Around(outward);
            for (int i = 0; i < n; i++)
                outward[i] = !rim[i] && even[i].LengthSquared() > 1e-12f ? Vector3.Normalize(even[i]) : outward[i];
        }
        var middle = Around(points);
        var off = new Vector3[n];
        for (int i = 0; i < n; i++)
            off[i] = points[i] - middle[i];
        var back = Around(off);
        var edge = Enumerable.Range(0, n).Where(i => rim[i]).Select(i => points[i]).ToArray();
        var now = new Vector3[n];
        Parallel.For(
            0,
            n,
            i =>
            {
                float near = 99;
                foreach (var e in edge)
                    near = MathF.Min(near, Vector3.DistanceSquared(e, points[i]));
                float much = Math.Clamp((MathF.Sqrt(near) - .5f) / 1.5f, 0, 1);
                now[i] = points[i] + (back[i] - off[i]) * much;
            }
        );
        return now;
    }

    /// <summary>Cuts triangles of a part along the zero line of a field. Both sides of a cut share its vertices.</summary>
    private sealed class Knife(ForgePart p)
    {
        private readonly List<Vector3> _points = [.. p.Points],
            _normals = [.. p.Normals!];
        private readonly List<Vector2> _uv = [.. p.Uv];
        private readonly List<Vector4> _tangents = [.. p.Tangents!];
        private readonly List<byte> _bones = [.. p.Bones],
            _weights = [.. p.Weights];

        /// <summary>The part of these triangles where the field is above zero.</summary>
        public List<int> Clip(List<int> faces, Func<Vector3, float> field)
        {
            var left = new List<int>(faces.Count);
            var values = new Dictionary<int, float>();
            var cuts = new Dictionary<(int, int), int>();
            Span<int> ring = stackalloc int[4];
            float At(int i) => values.TryGetValue(i, out float f) ? f : values[i] = field(_points[i]);
            int Between(int a, int b)
            {
                // From the same end whichever way round, or the two sides of an edge would part.
                if (a > b)
                    (a, b) = (b, a);
                if (!cuts.TryGetValue((a, b), out int i))
                    cuts[(a, b)] = i = Mix(a, b, At(a) / (At(a) - At(b)));
                return i;
            }
            for (int i = 0; i < faces.Count; i += 3)
            {
                int n = 0;
                for (int k = 0; k < 3; k++)
                {
                    int a = faces[i + k],
                        b = faces[i + (k + 1) % 3];
                    bool here = At(a) > 0;
                    if (here)
                        ring[n++] = a;
                    if (here != At(b) > 0)
                        ring[n++] = Between(a, b);
                }
                for (int k = 2; k < n; k++)
                    left.AddRange([ring[0], ring[k - 1], ring[k]]);
            }
            return left;
        }

        private int Mix(int a, int b, float t)
        {
            _points.Add(Vector3.Lerp(_points[a], _points[b], t));
            _uv.Add(Vector2.Lerp(_uv[a], _uv[b], t));
            var normal = Vector3.Lerp(_normals[a], _normals[b], t);
            _normals.Add(normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : _normals[a]);
            var (s, e) = (_tangents[a], _tangents[b]);
            var along = Vector3.Lerp(new(s.X, s.Y, s.Z), new(e.X, e.Y, e.Z), t);
            _tangents.Add(along.LengthSquared() > 1e-12f ? new(Vector3.Normalize(along), s.W) : s);
            // The four strongest joints of both ends.
            var pull = new Dictionary<byte, float>();
            for (int k = 0; k < 4; k++)
            {
                pull[_bones[4 * a + k]] = pull.GetValueOrDefault(_bones[4 * a + k]) + _weights[4 * a + k] * (1 - t);
                pull[_bones[4 * b + k]] = pull.GetValueOrDefault(_bones[4 * b + k]) + _weights[4 * b + k] * t;
            }
            var strong = pull.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Take(4).ToArray();
            float all = Math.Max(strong.Sum(x => x.Value), 1e-3f);
            int rest = 255;
            for (int k = 3; k >= 0; k--)
            {
                int w = k >= strong.Length ? 0 : k == 0 ? rest : (int)(strong[k].Value / all * 255 + .5f);
                rest -= w;
                _bonesAndWeights[k] = (k < strong.Length ? strong[k].Key : (byte)0, (byte)w);
            }
            foreach (var (bone, weight) in _bonesAndWeights)
            {
                _bones.Add(bone);
                _weights.Add(weight);
            }
            return _points.Count - 1;
        }

        private readonly (byte Bone, byte Weight)[] _bonesAndWeights = new (byte, byte)[4];

        /// <summary>A part of its own with only these triangles.</summary>
        public ForgePart Part(List<int> faces)
        {
            var map = new Dictionary<int, int>();
            foreach (int i in faces)
                map.TryAdd(i, map.Count);
            var keys = map.Keys;
            return new(
                keys.Select(i => _points[i]).ToArray(),
                keys.Select(i => _uv[i]).ToArray(),
                keys.SelectMany(i => _bones.GetRange(4 * i, 4)).ToArray(),
                keys.SelectMany(i => _weights.GetRange(4 * i, 4)).ToArray(),
                faces.Select(i => map[i]).ToArray()
            )
            {
                Normals = keys.Select(i => _normals[i]).ToArray(),
                Tangents = keys.Select(i => _tangents[i]).ToArray(),
            };
        }
    }
}
