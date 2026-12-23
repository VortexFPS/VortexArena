using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>Shared coordinates for weather, brush baking and diffuse lighting in a surface run.</summary>
public sealed partial class DecorMaskFrame
{
    internal DecorMaskFrame(InterpretedSurfaceRun run, int res)
    {
        Run = run;
        _samples = new (Vector3, Vector3)[res * res];
        LightingRgba = new byte[res * res * 4];
        _hidden = new bool[res * res];
        _res = res;
    }

    private readonly bool[] _hidden;
    private readonly int _res;
    internal int Res => _res;

    /// <summary>Whether nobody can see this texel: it lies beside the face, or behind another brush.</summary>
    internal bool Hidden(int index) => _hidden[index];

    /// <summary>
    /// The frame is a rectangle around faces of any shape, so some of its texels lie beside them or in the wall next to
    /// them. A texel is measured where it touches a part of the face one can see. The others stay out of the picture, see <see cref="Fill"/>.
    /// </summary>
    internal (Vector3 Point, Vector3 Normal) Seat(int index, float u, float v, Func<float, float, (Vector3 Point, Vector3 Normal)> at,
        float reach, DecorFieldSampler fields)
    {
        float step = .36f / _res;
        for (int i = 0; i < 9; i++)
        {
            // The middle first, then around it.
            int k = i == 0 ? 4 : i <= 4 ? i - 1 : i;
            var (p, normal) = at(u + (k % 3 - 1) * step, v + (k / 3 - 1) * step);
            if (Seen(p, normal, reach, fields) is { } seat) return (seat, normal);
        }
        var (middle, facing) = at(u, v);
        var (corner, _) = at(u + .5f / _res, v + .5f / _res);
        _rim ??= Rim(facing, fields);
        float nearest = Vector3.DistanceSquared(middle, corner) + 1;
        Vector3? rim = null;
        foreach (var q in _rim)
        {
            float d = Vector3.DistanceSquared(middle, q);
            if (d >= nearest) continue;
            nearest = d;
            rim = q;
        }
        if (rim is { } open) return (open, facing);
        _hidden[index] = true;
        return (middle, facing);
    }

    private Vector3[]? _rim;

    /// <summary>
    /// The open places along the outline of a flat face. The side of a stair string shows only as a row of slivers above the treads,
    /// which a regular set of points misses.
    /// </summary>
    private Vector3[] Rim(Vector3 normal, DecorFieldSampler fields)
    {
        var points = new List<Vector3>();
        foreach (var poly in Run.Polygons)
        {
            var centre = poly.Aggregate(Vector3.Zero, (sum, v) => sum + v) / poly.Length;
            for (int i = 0; i < poly.Length; i++)
            {
                Vector3 a = poly[i], edge = poly[(i + 1) % poly.Length] - a;
                var inward = DecorKitGeometry.SafeNormalize(Vector3.Cross(normal, edge), Vector3.Zero);
                if (Vector3.Dot(inward, centre - a) < 0) inward = -inward;
                int n = Math.Clamp((int)(edge.Length() / 7), 1, 128);
                for (int k = 0; k < n; k++)
                {
                    var q = a + edge * ((k + .5f) / n) + inward * 1.5f;
                    if (fields.FacesRoom(q, normal)) points.Add(q);
                }
            }
        }
        return points.ToArray();
    }

    private Vector3? Seen(Vector3 p, Vector3 normal, float reach, DecorFieldSampler fields)
    {
        float best = float.MaxValue;
        Vector3 seat = p;
        foreach (var poly in Run.Polygons)
        {
            bool left = false, right = false;
            for (int i = 0; i < poly.Length; i++)
            {
                Vector3 a = poly[i], edge = poly[(i + 1) % poly.Length] - a;
                float side = Vector3.Dot(Vector3.Cross(edge, p - a), normal);
                left |= side > .01f;
                right |= side < -.01f;
            }
            if (!(left && right))
            {
                best = 0;
                seat = p;
                break;
            }
            var middle = poly.Aggregate(Vector3.Zero, (sum, v) => sum + v) / poly.Length;
            for (int i = 0; i < poly.Length; i++)
            {
                Vector3 a = poly[i], edge = poly[(i + 1) % poly.Length] - a;
                var q = a + edge * Math.Clamp(Vector3.Dot(p - a, edge) / MathF.Max(.0001f, edge.LengthSquared()), 0, 1);
                float d = Vector3.Distance(p, q);
                if (d >= best) continue;
                best = d;
                float inset = Vector3.Distance(middle, q);
                seat = q + (middle - q) * (inset > .01f ? MathF.Min(2, inset) / inset : 0);
            }
        }
        return Run.Polygons.Count > 0 && best > reach || !fields.FacesRoom(seat, normal) ? null : seat;
    }

    /// <summary>Texels nobody sees take the mean of their neighbours, or the filter would draw them as a dark smear along the edge.</summary>
    internal void Fill(byte[] rgba)
    {
        if (_hidden.All(h => h) || !_hidden.Any(h => h)) return;
        var open = _hidden.Select(h => !h).ToArray();
        Span<int> sum = stackalloc int[4];
        for (int pass = 0; pass < _res && open.Contains(false); pass++)
        {
            var next = (bool[])open.Clone();
            for (int i = 0; i < open.Length; i++)
            {
                if (open[i]) continue;
                int x = i % _res, y = i / _res, count = 0;
                sum.Clear();
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int u = x + dx, v = y + dy;
                    if (u < 0 || v < 0 || u >= _res || v >= _res || !open[v * _res + u]) continue;
                    int weight = dx == 0 || dy == 0 ? 2 : 1;
                    for (int c = 0; c < 4; c++) sum[c] += weight * rgba[(v * _res + u) * 4 + c];
                    count += weight;
                }
                if (count == 0) continue;
                for (int c = 0; c < 4; c++) rgba[i * 4 + c] = (byte)((sum[c] + count / 2) / count);
                next[i] = true;
            }
            open = next;
        }
    }

    internal InterpretedSurfaceRun Run { get; }
    internal VmapTexProjection Projection { get; set; }
    internal byte[] LightingRgba { get; }

    private readonly (Vector3 Position, Vector3 Normal)[] _samples;

    internal void Bend(Func<Vector3, Vector3, Vector3> normal)
    {
        for (int i = 0; i < _samples.Length; i++) _samples[i].Normal = normal(_samples[i].Position, _samples[i].Normal);
    }

    internal Vector3 Position(int index) => _samples[index].Position;

    internal void Store(int index, DecorFieldSample sample, Vector3 pos, Vector3 normal)
    {
        float bounce = 0.79f + 0.21f * sample.SkyExposure;
        float lighting = bounce * (1f - 0.82f * sample.Enclosure);
        LightingRgba[index * 4 + 3] = (byte)Math.Clamp(MathF.Round(255 * lighting), 0, 255);
        _samples[index] = (pos, normal);
    }

    // Diffuse fixture lighting is evaluated once, after fairness has moved or removed
    // pieces. The room scope matches incremental re-solves. Never bake a second copy
    // of the sun or the fairness fill. The live preview still adds specular highlights.
    internal static void FinishLighting(IEnumerable<DecorSolvedSurface> surfaces,
        IReadOnlyList<DecorSolvedLight> lights, DecorFieldSampler fields)
    {
        var rooms = lights.Where(l => l.SourceKind != DecorLightSourceKind.FairnessFill
            && l.Intensity > 0 && l.Radius > 1).ToLookup(l => l.RoomId);
        foreach (var surface in surfaces)
        {
            if (surface.Probes is not { } frame) continue;
            surface.Probes = null;
            var run = frame.Run;
            var samples = frame._samples;
            var diffuse = new Vector3[samples.Length];
            foreach (var light in rooms[surface.RoomId])
            {
                Vector3 near = Vector3.Clamp(light.Position, run.BoundsMin, run.BoundsMax);
                float radius2 = light.Radius * light.Radius;
                if (Vector3.DistanceSquared(light.Position, near) >= radius2) continue;
                for (int i = 0; i < samples.Length; i++)
                {
                    var (p, n) = samples[i];
                    Vector3 ray = light.Position - (p + n * 0.75f);
                    float d2 = ray.LengthSquared();
                    if (d2 >= radius2 || d2 < 0.01f || Vector3.Dot(ray, n) <= 0) continue;
                    float distance = MathF.Sqrt(d2);
                    Vector3 dir = ray / distance;
                    float envelope = 1 - d2 / radius2;
                    float weight = light.Intensity * envelope * envelope
                        * (0.23f + 0.77f * Vector3.Dot(dir, n)) / (1 + d2 * 15 / radius2);
                    if (weight < 0.006f || fields.BlocksLight(p + n * 0.75f, dir, distance)) continue;
                    diffuse[i] += light.Color * weight;
                }
            }
            for (int i = 0; i < diffuse.Length; i++)
            for (int c = 0; c < 3; c++)
            {
                float value = MathF.Max(0, diffuse[i][c]);
                frame.LightingRgba[i * 4 + c] = (byte)MathF.Round(255 * value / (1 + value));
            }
            frame.Fill(frame.LightingRgba);
        }
    }

    // Piecewise quadratic Bernstein basis and derivatives in the same tile order as VmapGeometryBuilder.
    internal static (Vector3 Position, Vector3 Normal) SamplePatch(VmapPatch patch, float u, float v)
    {
        var (p, n) = PatchDifferential(patch, u, v);
        return (p, DecorKitGeometry.SafeNormalize(n, Vector3.UnitZ));
    }

    internal static (Vector3 Position, Vector3 AreaNormal) PatchDifferential(VmapPatch patch, float u, float v)
    {
        float s = u * (patch.Width / 2), t = v * (patch.Height / 2);
        int col = Math.Min((int)s, patch.Width / 2 - 1), row = Math.Min((int)t, patch.Height / 2 - 1);
        s -= col;
        t -= row;
        static Vector3 Basis(float x) => new((1 - x) * (1 - x), 2 * x * (1 - x), x * x);
        static Vector3 Derivative(float x) => new(2 * x - 2, 2 - 4 * x, 2 * x);
        Vector3 bu = Basis(s), bv = Basis(t), du = Derivative(s), dv = Derivative(t);
        Vector3 p = default, dx = default, dy = default;
        for (int y = 0; y < 3; y++)
        for (int x = 0; x < 3; x++)
        {
            var c = patch.Controls[(row * 2 + y) * patch.Width + col * 2 + x];
            p += c * (bu[x] * bv[y]);
            dx += c * (du[x] * bv[y]);
            dy += c * (bu[x] * dv[y]);
        }
        return (p, Vector3.Cross(dx, dy));
    }
}
