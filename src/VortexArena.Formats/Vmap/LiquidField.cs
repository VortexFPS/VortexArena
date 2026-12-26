using System;
using System.Threading.Tasks;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// One seamless patch of rippling water and the light it throws on a floor below. The light is traced, not drawn:
/// a grid of rays is bent by the slope of the ripples and counted where it lands, once per colour with a slightly
/// different bend, which gives real caustics their bright threads and faint coloured edges.
/// </summary>
public sealed class LiquidField
{
    public const int Size = 256;
    private const int Rays = 768;
    private const int Waves = 56;

    private static readonly Lazy<LiquidField> Instance = new(() => new LiquidField());
    public static LiquidField Shared => Instance.Value;

    /// <summary>Half floats: slope X, slope Y (unit variance), height, foam noise.</summary>
    public byte[] Ripples { get; }

    /// <summary>RGBA8: light density per colour divided by four.</summary>
    public byte[] Caustics { get; }

    private LiquidField()
    {
        // Whole numbers of cycles per tile keep every edge seamless.
        var random = new Random(7411);
        var wave = new (int X, int Y, float Size, float Phase)[Waves];
        for (int i = 0; i < Waves; i++)
        {
            int x, y;
            do
            {
                float k = 1.2f + 13f * MathF.Pow(random.NextSingle(), 1.7f);
                float turn = random.NextSingle() * MathF.Tau;
                x = (int)MathF.Round(k * MathF.Cos(turn));
                y = (int)MathF.Round(k * MathF.Sin(turn));
            } while (x == 0 && y == 0);
            wave[i] = (x, y, MathF.Pow(x * x + y * y, -.95f), random.NextSingle() * MathF.Tau);
        }

        float[] fine = Sample(wave, Rays);
        float power = 0;
        for (int i = 0; i < fine.Length; i += 3) power += fine[i] * fine[i] + fine[i + 1] * fine[i + 1];
        float slope = 1 / MathF.Sqrt(power / (fine.Length / 3) * .5f);

        Ripples = new byte[Size * Size * 8];
        float[] coarse = Sample(wave, Size);
        float height = 0;
        for (int i = 2; i < coarse.Length; i += 3) height = Math.Max(height, Math.Abs(coarse[i]));
        for (int i = 0; i < Size * Size; i++)
        {
            Half(i * 4, coarse[i * 3] * slope);
            Half(i * 4 + 1, coarse[i * 3 + 1] * slope);
            Half(i * 4 + 2, coarse[i * 3 + 2] / height);
            Half(i * 4 + 3, Foam(i % Size, i / Size));
        }

        Caustics = new byte[Size * Size * 4];
        for (int c = 0; c < 3; c++)
        {
            // The focal length puts the sharpest threads near the floor of a
            // waist-deep pool.
            float bend = Size * .0165f * (1 + (c - 1) * .07f) * slope;
            var light = new float[Size * Size];
            for (int y = 0; y < Rays; y++)
            for (int x = 0; x < Rays; x++)
            {
                int i = (y * Rays + x) * 3;
                float u = (x + .5f) * Size / Rays + fine[i] * bend - .5f;
                float v = (y + .5f) * Size / Rays + fine[i + 1] * bend - .5f;
                int x0 = (int)MathF.Floor(u), y0 = (int)MathF.Floor(v);
                float fx = u - x0, fy = v - y0;
                light[At(x0, y0)] += (1 - fx) * (1 - fy);
                light[At(x0 + 1, y0)] += fx * (1 - fy);
                light[At(x0, y0 + 1)] += (1 - fx) * fy;
                light[At(x0 + 1, y0 + 1)] += fx * fy;
            }
            const float Mean = (float)Rays * Rays / (Size * Size);
            for (int i = 0; i < light.Length; i++)
                Caustics[i * 4 + c] = (byte)Math.Clamp(light[i] / Mean * 63.75f, 0, 255);
        }
        for (int i = 3; i < Caustics.Length; i += 4) Caustics[i] = 255;
    }

    private static int At(int x, int y) => (y & (Size - 1)) * Size + (x & (Size - 1));

    private void Half(int index, float value)
        => BitConverter.TryWriteBytes(Ripples.AsSpan(index * 2), (Half)value);

    // Slope X, slope Y and height on a square grid.
    private static float[] Sample((int X, int Y, float Size, float Phase)[] waves, int size)
    {
        var result = new float[size * size * 3];
        Parallel.For(0, size, y =>
        {
            foreach (var w in waves)
            {
                // Step the angle along the row by rotation instead of calling
                // the sine for every sample.
                double start = Math.Tau * w.Y * y / size + w.Phase, step = Math.Tau * w.X / size;
                double s = Math.Sin(start), c = Math.Cos(start), ds = Math.Sin(step), dc = Math.Cos(step);
                for (int x = 0, i = y * size * 3; x < size; x++, i += 3)
                {
                    result[i] += (float)c * w.Size * w.X;
                    result[i + 1] += (float)c * w.Size * w.Y;
                    result[i + 2] += (float)s * w.Size;
                    (s, c) = (s * dc + c * ds, c * dc - s * ds);
                }
            }
        });
        return result;
    }

    // Cells of foam: distance to the nearest of a tiling set of points, at two
    // scales. 1 inside a clump, 0 between.
    private static float Foam(int x, int y)
    {
        float Cells(int count, int seed)
        {
            float u = (x + .5f) * count / Size, v = (y + .5f) * count / Size;
            int cx = (int)u, cy = (int)v;
            float best = 9;
            for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                uint h = (uint)(((cx + i + count) % count) * 73856093 ^ ((cy + j + count) % count) * 19349663 ^ seed);
                h = (h ^ (h >> 13)) * 1274126177;
                float dx = cx + i + (h & 1023) / 1023f - u, dy = cy + j + ((h >> 10) & 1023) / 1023f - v;
                best = Math.Min(best, dx * dx + dy * dy);
            }
            return MathF.Sqrt(best);
        }
        return Math.Clamp(1.12f - Cells(9, 11) * .9f - (1 - Cells(23, 57)) * .28f, 0, 1);
    }
}
