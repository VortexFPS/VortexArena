using System.Numerics;

namespace VortexArena.Formats.Cosmetics;

/// <summary>Paints the cloth of a cape: its outside, its lining, and beside them the materials of
/// <see cref="CosmeticPalette"/> for collar and clasps.</summary>
public static class CapePaint
{
    public const int Size = 256;
    private const int Wide = 96;

    /// <summary>A place on the cloth, both from 0 to 1.</summary>
    internal static Vector2 Uv(float across, float down, bool lining) =>
        new(((lining ? Wide : 0) + 1.5f + across * (Wide - 3)) / Size, (1.5f + down * (Size - 3)) / Size);

    internal static Vector2 Uv(Vector2 palette) => new((2 * Wide + palette.X * CosmeticPalette.Size) / Size, palette.Y * CosmeticPalette.Size / Size);

    private record struct Dye(Vector3 Rgb, float Tint = 0, float Gloss = .05f, float Tight = .1f, float Glow = 0);

    public static CosmeticImage Paint(int cape)
    {
        var image = new CosmeticImage(Size, Size);
        CosmeticImage swatches = CosmeticPalette.Paint();
        for (int y = 0; y < Size; y++)
        for (int x = 0; x < Size; x++)
        {
            if (x >= 2 * Wide)
            {
                if (x - 2 * Wide < CosmeticPalette.Size && y < CosmeticPalette.Size)
                    image.Copy(x, y, swatches, x - 2 * Wide, y);
                continue;
            }
            float a = Math.Clamp((x % Wide - 1f) / (Wide - 3), 0, 1), d = Math.Clamp((y - 1f) / (Size - 3), 0, 1);
            Dye dye = x < Wide ? Outside(cape, a, d) : Lining(cape, a, d);
            // Threads, and larger patches where the cloth is thicker.
            float grain = 1 + (Noise(x, y) - .5f) * .16f + (Smooth(x / 9f, y / 13f) - .5f) * .2f;
            image.Set(x, y, dye.Rgb * grain, dye.Tint * grain, dye.Gloss, dye.Tight, dye.Glow);
        }
        return image;
    }

    private static readonly Vector3 Dark = CosmeticImage.Rgb(0x1C1C1E), Gold = CosmeticImage.Rgb(0xC9922E);

    private static Dye Lining(int cape, float a, float d) => cape switch
    {
        3 => new(Dark, .62f, .25f, .3f),
        5 => new(CosmeticImage.Rgb(0x0C0D10), MathF.Abs(a - .5f) > .47f ? .5f : .05f, .2f, .3f, MathF.Abs(a - .5f) > .47f ? .6f : 0),
        6 => new(Dark, .45f),
        2 => new(CosmeticImage.Rgb(0x2A221C), .12f),
        _ => new(CosmeticImage.Rgb(0x121214), .34f),
    };

    private static Dye Outside(int cape, float a, float d)
    {
        float edge = MathF.Min(a, 1 - a), hem = 1 - d;
        switch (cape)
        {
            case 2:
            {
                // Sun-bleached above, muddy below, with the ring of the arena painted on it.
                float mud = Math.Clamp((d - .5f) * 1.7f + (Smooth(a * 7, d * 9) - .5f) * .7f, 0, 1);
                var cloth = new Dye(Vector3.Lerp(CosmeticImage.Rgb(0x2A2726), CosmeticImage.Rgb(0x3A2C1E), mud), .62f * (1 - mud * .72f));
                float x = (a - .5f) * 21, y = (d - .33f) * 41, r = MathF.Sqrt(x * x + y * y), turn = MathF.Atan2(y, x);
                bool ring = r is > 4.1f and < 5, swirl = r is > .8f and < 3.5f && MathF.Sin(turn * 3 + r * 1.5f) > .15f;
                if ((ring || swirl || r < .7f) && Smooth(a * 40, d * 70) > .24f)
                    return new(CosmeticImage.Rgb(0xC9C0AC) * (1 - mud * .4f));
                return cloth;
            }
            case 3:
            {
                if (edge < .055f || hem < .035f)
                    return Ermine(a, d);
                if (edge < .075f || hem < .047f)
                    return new(Gold, 0, .8f, .5f);
                float u = a * 7 % 1 - .5f, v = d * 13 + ((int)(a * 7) % 2) * .5f;
                v = v % 1 - .5f;
                float diamond = MathF.Abs(u) * 1.1f + MathF.Abs(v) * .9f;
                return diamond < .11f || diamond is > .17f and < .2f && MathF.Min(MathF.Abs(u), MathF.Abs(v)) < .05f
                    ? new(Gold, 0, .7f, .5f) : new(CosmeticImage.Rgb(0x5E0C1C), 0, .14f, .06f);
            }
            case 4:
            {
                bool band = hem is > .05f and < .075f or > .095f and < .15f or > .17f and < .195f;
                return band ? new(CosmeticImage.Rgb(0xD9D4C8)) : new(Dark, .75f);
            }
            case 5:
            {
                bool lit = edge is > .03f and < .055f || hem is > .02f and < .032f;
                float v = d * 4.5f + MathF.Abs(a - .5f) * -1.6f;
                lit |= v % 1 is > 0 and < .045f && edge > .16f && d is > .2f and < .85f;
                lit |= MathF.Abs(a - .5f) < .008f && d < .2f;
                if (lit)
                    return new(CosmeticImage.Rgb(0x303034), .5f, .3f, .4f, 1);
                float cell = MathF.Min(MathF.Abs((a * 12 + d * 25) % 1 - .5f), MathF.Abs((a * 12 - d * 25 + 40) % 1 - .5f));
                return new(CosmeticImage.Rgb(cell < .06f ? 0x22262C : 0x14171B), .06f, .45f, .4f);
            }
            case 6:
            {
                if (hem < .1f)
                {
                    float zig = MathF.Abs(a * 14 % 1 - .5f) * 2;
                    bool line = hem is < .012f or > .088f, tooth = MathF.Abs((hem - .025f) / .05f - zig) < .22f;
                    return line || tooth ? new(CosmeticImage.Rgb(0x4A4A4E), .8f, .15f) : new(CosmeticImage.Rgb(0x1D1C1B));
                }
                return edge < .025f ? new(CosmeticImage.Rgb(0x4A4A4E), .8f, .15f) : new(CosmeticImage.Rgb(0x3A3733), .1f);
            }
            default:
                return edge is > .03f and < .05f || hem is > .022f and < .034f or > .045f and < .052f
                    ? new(Gold, 0, .7f, .5f) : new(Dark, .75f);
        }
    }

    private static Dye Ermine(float a, float d)
    {
        float v = d * 24 % 1, u = a * 16 % 1;
        return MathF.Abs(u - .4f) * 2.2f + MathF.Abs(v - .5f) * 1.3f < .3f ? new(CosmeticImage.Rgb(0x17171B)) : new(CosmeticImage.Rgb(0xEDEAE2), 0, .02f);
    }

    private static float Noise(int x, int y)
    {
        uint h = (uint)(x * 374761393 + y * 668265263);
        h = (h ^ h >> 13) * 1274126177;
        return ((h ^ h >> 16) & 0xFFFF) / 65535f;
    }

    private static float Smooth(float x, float y)
    {
        int i = (int)MathF.Floor(x), j = (int)MathF.Floor(y);
        (x, y) = (x - i, y - j);
        (x, y) = (x * x * (3 - 2 * x), y * y * (3 - 2 * y));
        return float.Lerp(float.Lerp(Noise(i, j), Noise(i + 1, j), x), float.Lerp(Noise(i, j + 1), Noise(i + 1, j + 1), x), y);
    }
}
