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
    }

    internal InterpretedSurfaceRun Run { get; }
    internal VmapTexProjection Projection { get; set; }
    internal byte[] LightingRgba { get; }

    private readonly (Vector3 Position, Vector3 Normal)[] _samples;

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
