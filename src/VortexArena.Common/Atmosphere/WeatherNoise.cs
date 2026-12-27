// The one noise picture of the weather. The shaders read it as a texture; WeatherGround reads the same bytes, so that
// the game knows where the drawn puddles lie.
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Common.Atmosphere;

/// <summary>Repeating noise: soft clouds, finer clouds, cells, and one random value per texel.</summary>
public static class WeatherNoise
{
    public const int Size = 256;

    private static readonly Lazy<byte[]> Made = new(Make, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Four bytes per texel, row by row. Made once, on the thread that asks first.</summary>
    public static byte[] Pixels => Made.Value;

    /// <summary>The value a graphics card gives for a place in the repeating picture, from 0 to 1.</summary>
    public static Vector4 Sample(float u, float v)
    {
        float x = (u - MathF.Floor(u)) * Size - 0.5f, y = (v - MathF.Floor(v)) * Size - 0.5f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        return Vector4.Lerp(Vector4.Lerp(At(x0, y0), At(x0 + 1, y0), fx), Vector4.Lerp(At(x0, y0 + 1), At(x0 + 1, y0 + 1), fx), fy);
    }

    private static Vector4 At(int x, int y)
    {
        byte[] p = Pixels;
        int at = ((y & (Size - 1)) * Size + (x & (Size - 1))) * 4;
        return new Vector4(p[at], p[at + 1], p[at + 2], p[at + 3]) / 255f;
    }

    private static byte[] Make()
    {
        byte[] data = new byte[Size * Size * 4];
        Parallel.For(0, Size, new ParallelOptions { MaxDegreeOfParallelism = 4 }, y =>
        {
            for (int x = 0; x < Size; x++)
            {
                float u = (x + 0.5f) / Size, v = (y + 0.5f) / Size;
                int at = (y * Size + x) * 4;
                data[at] = Byte(0.5f + 0.95f * Fbm(u, v, 4, 6, 1));
                data[at + 1] = Byte(0.5f + 0.95f * Fbm(u, v, 12, 4, 2));
                data[at + 2] = Byte(Cells(u, v, 12, 3));
                data[at + 3] = (byte)(Hash(x, y, 4) >> 24);
            }
        });
        return data;
    }

    private static byte Byte(float v) => (byte)System.Math.Clamp(v * 255f + 0.5f, 0f, 255f);

    private static uint Hash(int x, int y, int salt)
    {
        uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)salt * 2246822519u;
        h = (h ^ (h >> 13)) * 1274126177u;
        h = (h ^ (h >> 16)) * 2654435769u;
        return h ^ (h >> 15);
    }

    private static float Fbm(float u, float v, int cells, int octaves, int salt)
    {
        float sum = 0f, size = 0.5f;
        for (int o = 0; o < octaves; o++, cells *= 2, size *= 0.55f)
            sum += Gradient(u * cells, v * cells, cells, salt + o * 7) * size;
        return sum;
    }

    private static float Gradient(float x, float y, int period, int salt)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        float Corner(int dx, int dy)
        {
            float a = Hash((x0 + dx) % period, (y0 + dy) % period, salt) * (MathF.Tau / 4294967296f);
            return MathF.Cos(a) * (fx - dx) + MathF.Sin(a) * (fy - dy);
        }
        static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);
        float sx = Fade(fx), sy = Fade(fy);
        return 1.5f * float.Lerp(float.Lerp(Corner(0, 0), Corner(1, 0), sx), float.Lerp(Corner(0, 1), Corner(1, 1), sx), sy);
    }

    private static float Cells(float u, float v, int period, int salt)
    {
        float x = u * period, y = v * period, best = 9f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                uint h = Hash((x0 + dx + period) % period, (y0 + dy + period) % period, salt);
                float px = x0 + dx + (h & 0xffff) / 65535f - x, py = y0 + dy + (h >> 16) / 65535f - y;
                best = MathF.Min(best, px * px + py * py);
            }
        return MathF.Sqrt(best);
    }
}
