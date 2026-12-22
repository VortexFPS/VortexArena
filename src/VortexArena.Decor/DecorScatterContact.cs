using System.Numerics;

namespace VortexArena.Decor;

/// <summary>Small-scale contact occlusion for objects below the resolution of
/// the world shadow map. Rasterize the final edited mesh, including through-holes,
/// onto its verified level seat. Each cluster consumes a single R8 tile.</summary>
public static class DecorScatterContact
{
    public const int Size = 128;
    public const float Margin = 5;

    public static void Rasterize(DecorMeshData mesh, Span<byte> atlas, int stride)
    {
        if (stride < Size || atlas.Length < (Size - 1) * stride + Size)
            throw new ArgumentException("Incomplete scatter contact tile");
        var lo = mesh.BoundsMin;
        var span = mesh.BoundsMax - lo;
        var scale = new Vector2(Size / (span.X + 2 * Margin), Size / (span.Y + 2 * Margin));
        Vector2 Project(Vector3 v) => new Vector2(v.X - lo.X + Margin, v.Y - lo.Y + Margin) * scale;
        static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

        Span<byte> tile = stackalloc byte[Size * Size];
        tile.Clear();
        for (int i = 0; i < mesh.Indices.Count; i += 3)
        {
            var a = mesh.Vertices[mesh.Indices[i]];
            var b = mesh.Vertices[mesh.Indices[i+1]];
            var c = mesh.Vertices[mesh.Indices[i+2]];
            var p = Project(a);
            var q = Project(b);
            var r = Project(c);
            var min = Vector2.Max(Vector2.Zero, Vector2.Min(p, Vector2.Min(q, r)));
            var max = Vector2.Min(new Vector2(Size), Vector2.Max(p, Vector2.Max(q, r)));
            var d = Cross(q - p, r - p);
            if (Math.Abs(d) < 1e-5f) continue;
            for (int y = (int)min.Y; y < max.Y; y++)
            for (int x = (int)min.X; x < max.X; x++)
            {
                var offset = new Vector2(x + .5f, y + .5f) - p;
                float u = Cross(offset, r - p) / d, v = Cross(q - p, offset) / d;
                if (u < 0 || v < 0 || u + v > 1) continue;
                float height = a.Z - lo.Z + u * (b.Z - a.Z) + v * (c.Z - a.Z);
                int index = y * Size + x;
                tile[index] = Math.Max(tile[index], (byte)(235 / (1 + .13f * Math.Max(0, height))));
            }
        }
        // Keep the penumbra the same width in world units on a long, narrow patch.
        Span<byte> temp = stackalloc byte[Size * Size];
        Blur(tile, Size, temp, Size, Math.Clamp((int)MathF.Round(scale.X * 1.6f), 1, 14), false);
        Blur(temp, Size, atlas, stride, Math.Clamp((int)MathF.Round(scale.Y * 1.6f), 1, 14), true);
    }

    private static void Blur(ReadOnlySpan<byte> src, int row, Span<byte> dst, int stride, int radius, bool vertical)
    {
        int step = vertical ? row : 1;
        for (int y = 0; y < Size; y++)
        for (int x = 0; x < Size; x++)
        {
            int along = vertical ? y : x;
            int sum = 0;
            for (int i = -Math.Min(radius, along); i <= Math.Min(radius, Size - 1 - along); i++)
                sum += src[y * row + x + i * step] * (radius + 1 - Math.Abs(i));
            dst[y * stride + x] = (byte)(sum / ((radius + 1) * (radius + 1)));
        }
    }
}
