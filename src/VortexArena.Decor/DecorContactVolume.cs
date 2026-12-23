using System.Numerics;

namespace VortexArena.Decor;

/// <summary>Trilinear bounce and occlusion, shared by the skins and the objects mounted on them.
/// Reconstructed from the same padded atlases for a fresh solve or a cached map.</summary>
public sealed class DecorContactVolume
{
    public Vector3 Origin { get; }
    public int Width { get; }
    public int Height { get; }
    public int Depth { get; }
    public float Spacing { get; }
    public byte[] Lighting { get; }
    public const int MaxCells = 1_500_000;

    private DecorContactVolume(Vector3 lo, Vector3 hi)
    {
        float step = 14;
        while (true)
        {
            var dims = (hi - lo) / step;
            if (Math.Max(dims.X, Math.Max(dims.Y, dims.Z)) < 500)
            {
                Width = (int)MathF.Ceiling(dims.X) + 5;
                Height = (int)MathF.Ceiling(dims.Y) + 5;
                Depth = (int)MathF.Ceiling(dims.Z) + 5;
                if (Width * Height * Depth <= MaxCells) break;
            }
            step *= 1.25f;
        }
        Spacing = step;
        Origin = lo - new Vector3(step * 2);
        Lighting = new byte[Width * Height * Depth * 4];
    }

    public static DecorContactVolume? Build(IReadOnlyList<DecorSkinBatch> batches)
    {
        Vector3 lo = new(float.PositiveInfinity), hi = new(float.NegativeInfinity);
        foreach (var batch in batches)
        {
            if (batch.Atlas == null || batch.LightingRgba == null) continue;
            foreach (var p in batch.Skin.VerticesQuake)
            {
                lo = Vector3.Min(lo, p);
                hi = Vector3.Max(hi, p);
            }
        }
        if (!float.IsFinite((hi - lo).LengthSquared())) return null;
        var volume = new DecorContactVolume(lo, hi);
        volume.Fill(batches);
        return volume;
    }

    private void Fill(IReadOnlyList<DecorSkinBatch> batches)
    {
        int count = Width * Height * Depth;
        var mass = new float[count];
        var light = new Vector4[count];
        foreach (var batch in batches)
        {
            if (batch.Atlas == null || batch.LightingRgba == null) continue;
            var mesh = batch.Skin;
            var positions = mesh.VerticesQuake;
            var uv = mesh.Uv2;
            var indices = mesh.Indices;
            int size = batch.Size;
            for (int i = 0; i < indices.Count; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                Vector3 p = positions[a], ab = positions[b] - p, ac = positions[c] - p;
                float area = Vector3.Cross(ab, ac).Length();
                if (area < .001f) continue;
                // Rasterize actual triangles, including curved patches, never the empty
                // space inside a merged run's bounding box. Limit work on long slivers.
                int n = Math.Clamp((int)MathF.Ceiling(Math.Max(ab.Length(), ac.Length()) / Spacing), 1, 96);
                float weight = Math.Clamp(area / ((n + 1) * (n + 2) * Spacing * Spacing), .004f, 1);
                var normal = mesh.NormalsQuake[a];
                for (int u = 0; u <= n; u++)
                for (int v = 0; v <= n - u; v++)
                {
                    float s = (float)u / n, t = (float)v / n;
                    Vector3 q = (p + ab * s + ac * t - Origin) / Spacing;
                    Vector2 texel = (uv[a] * (1 - s - t) + uv[b] * s + uv[c] * t) * size;
                    int src = (Math.Clamp((int)texel.Y, 0, size - 1) * size + Math.Clamp((int)texel.X, 0, size - 1)) * 4;
                    Vector4 Read(byte[] data) => new(data[src], data[src + 1], data[src + 2], data[src + 3]);
                    var radiance = Read(batch.LightingRgba);
                    int x = (int)q.X, y = (int)q.Y, z = (int)q.Z;
                    for (int k = z; k <= z + 1; k++)
                    for (int j = y; j <= y + 1; j++)
                    for (int h = x; h <= x + 1; h++)
                    {
                        Vector3 d = new Vector3(h, j, k) - q;
                        float falloff = Math.Max(0, 1 - d.LengthSquared() * .61f);
                        float w = falloff * falloff * weight;
                        if (w <= 0) continue;
                        int dest = (k * Height + j) * Width + h;
                        // Favour the visible hemisphere for bounce and occlusion.
                        var facing = Math.Clamp(.68f + Vector3.Dot(d, normal), .08f, 1);
                        light[dest] += radiance * (w * facing);
                        mass[dest] += w * facing;
                    }
                }
            }
        }
        static byte Pack(float f) => (byte)Math.Clamp((int)MathF.Round(f), 0, 255);
        for (int i = 0; i < count; i++)
        {
            if (mass[i] <= 0)
            {
                Lighting[i * 4 + 3] = 191;
                continue;
            }
            var bounce = light[i] / mass[i];
            for (int j = 0; j < 4; j++)
            {
                Lighting[i * 4 + j] = Pack(j == 3 ? Math.Max(36, bounce[j]) : bounce[j]);
            }
        }
    }
}
