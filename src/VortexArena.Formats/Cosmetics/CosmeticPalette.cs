using System.Numerics;

namespace VortexArena.Formats.Cosmetics;

/// <summary>The materials hats and cape fittings are made of. The order is the order in the picture.</summary>
public enum Swatch
{
    RedFelt, WhiteFur, Gold, Velvet, BlackSilk, RedRibbon, Midnight, StarYellow,
    Iron, Horn, HornTip, Leather, DarkLeather, Player, PlayerDark, PlayerLight,
    BlackLacquer, RedLacquer, Halo, Bone, Navy, Beret, Plastic, Rubber,
    PlayerGlow, Purple, Teal, SafetyOrange, Reflective, Starch, Pink, Yellow,
    Blue, Fez, Straw, StrawDark, Embroidery, HardHat, DevilRed, Emerald,
    Cloth, Ermine, Silver,
}

/// <summary>
/// One small picture shared by every hat: a field of plain colour for each <see cref="Swatch"/>. It comes as the
/// images a player's skin has (colour, the two masks for the player's own colours, gloss and glow), so a hat is drawn
/// by the same shader as its wearer and is lit, tinted and faded with them.
/// </summary>
public static class CosmeticPalette
{
    private const int Across = 8, Cell = 8;
    public const int Size = Across * Cell;

    /// <param name="Rgb">sRGB, as 0xRRGGBB.</param>
    /// <param name="Tint">How much of the player's main colour is added.</param>
    /// <param name="Gloss">Strength of the highlight, and how tight it is.</param>
    /// <param name="Glow">Light of its own, in the player's glow colour.</param>
    private readonly record struct Look(int Rgb, float Tint = 0, float Gloss = .06f, float Tight = .12f, float Glow = 0);

    private static Look Of(Swatch s) => s switch
    {
        Swatch.RedFelt => new(0xA8181C),
        Swatch.WhiteFur => new(0xE6E3DC, Gloss: .02f),
        Swatch.Gold => new(0xD29A32, Gloss: .85f, Tight: .55f),
        Swatch.Velvet => new(0x6E0F22, Gloss: .12f, Tight: .05f),
        Swatch.BlackSilk => new(0x17171B, Gloss: .22f, Tight: .3f),
        Swatch.RedRibbon => new(0x9C1626, Gloss: .2f, Tight: .3f),
        Swatch.Midnight => new(0x25306E, Gloss: .1f),
        Swatch.StarYellow => new(0xF0CC4E, Gloss: .3f, Tight: .3f, Glow: .25f),
        Swatch.Iron => new(0x6F747A, Gloss: .7f, Tight: .45f),
        Swatch.Horn => new(0xD9C9A3, Gloss: .25f, Tight: .3f),
        Swatch.HornTip => new(0x5B4632, Gloss: .3f, Tight: .35f),
        Swatch.Leather => new(0x7B4A26, Gloss: .16f, Tight: .2f),
        Swatch.DarkLeather => new(0x3B2415, Gloss: .2f, Tight: .25f),
        Swatch.Player => new(0x1C1C1E, Tint: .75f),
        Swatch.PlayerDark => new(0x111113, Tint: .38f),
        Swatch.PlayerLight => new(0x4A4A4E, Tint: .8f),
        Swatch.BlackLacquer => new(0x18161A, Gloss: .8f, Tight: .7f),
        Swatch.RedLacquer => new(0x8E1712, Gloss: .7f, Tight: .65f),
        Swatch.Halo => new(0xFFE28A, Glow: 1),
        Swatch.Bone => new(0xE8E2D2, Gloss: .12f),
        Swatch.Navy => new(0x1C2440, Gloss: .08f),
        Swatch.Beret => new(0x5C1A2A),
        Swatch.Plastic => new(0x2A2C30, Gloss: .4f, Tight: .5f),
        Swatch.Rubber => new(0x141416, Gloss: .1f),
        Swatch.PlayerGlow => new(0x303034, Tint: .5f, Glow: 1),
        Swatch.Purple => new(0x5A2A86, Gloss: .15f, Tight: .2f),
        Swatch.Teal => new(0x178A7E, Gloss: .15f, Tight: .2f),
        Swatch.SafetyOrange => new(0xE8561A, Gloss: .3f, Tight: .35f),
        Swatch.Reflective => new(0xECEDEE, Gloss: .6f, Tight: .3f),
        Swatch.Starch => new(0xECEBE6, Gloss: .05f),
        Swatch.Pink => new(0xE0568E, Gloss: .2f, Tight: .3f),
        Swatch.Yellow => new(0xEAC230, Gloss: .2f, Tight: .3f),
        Swatch.Blue => new(0x2A62C4, Gloss: .2f, Tight: .3f),
        Swatch.Fez => new(0x8E1A20),
        Swatch.Straw => new(0xCDAA62, Gloss: .1f, Tight: .15f),
        Swatch.StrawDark => new(0xA17F40, Gloss: .1f, Tight: .15f),
        Swatch.Embroidery => new(0xB8322A, Gloss: .1f),
        Swatch.HardHat => new(0xF2B413, Gloss: .55f, Tight: .6f),
        Swatch.DevilRed => new(0x9A1410, Gloss: .5f, Tight: .5f, Glow: .2f),
        Swatch.Emerald => new(0x1E9E5A, Gloss: .9f, Tight: .8f),
        Swatch.Cloth => new(0x3A3733),
        Swatch.Ermine => new(0xEDEAE2, Gloss: .02f),
        Swatch.Silver => new(0xB9BEC6, Gloss: .85f, Tight: .55f),
        _ => throw new ArgumentOutOfRangeException(nameof(s)),
    };

    /// <summary>The middle of a swatch in the picture.</summary>
    public static Vector2 Uv(Swatch s) => new(((int)s % Across + .5f) / Across, ((int)s / Across + .5f) / Across);

    public static CosmeticImage Paint()
    {
        var image = new CosmeticImage(Size, Size);
        foreach (Swatch s in Enum.GetValues<Swatch>())
        {
            Look k = Of(s);
            int x0 = (int)s % Across * Cell, y0 = (int)s / Across * Cell;
            for (int y = y0; y < y0 + Cell; y++)
            for (int x = x0; x < x0 + Cell; x++)
                image.Set(x, y, CosmeticImage.Rgb(k.Rgb), k.Tint, k.Gloss, k.Tight, k.Glow);
        }
        return image;
    }
}

/// <summary>The four pictures of a cosmetic material, as RGBA bytes.</summary>
public sealed class CosmeticImage(int width, int height)
{
    public readonly int Width = width, Height = height;

    /// <summary>Colour; where the player's main colour goes; highlight strength with its tightness in alpha; glow.</summary>
    public readonly byte[] Albedo = new byte[width * height * 4], Tint = new byte[width * height * 4],
        Gloss = new byte[width * height * 4], Glow = new byte[width * height * 4];

    public static Vector3 Rgb(int hex) => new Vector3(hex >> 16 & 255, hex >> 8 & 255, hex & 255) / 255;

    public void Set(int x, int y, Vector3 rgb, float tint, float gloss, float tight, float glow)
    {
        int at = (y * Width + x) * 4;
        Put(Albedo, at, rgb, 1);
        Put(Tint, at, new(tint), 1);
        Put(Gloss, at, new(gloss), tight);
        Put(Glow, at, new(glow), 1);
    }

    internal void Copy(int x, int y, CosmeticImage from, int fromX, int fromY)
    {
        int at = (y * Width + x) * 4, source = (fromY * from.Width + fromX) * 4;
        foreach (var (to, of) in new[] { (Albedo, from.Albedo), (Tint, from.Tint), (Gloss, from.Gloss), (Glow, from.Glow) })
            of.AsSpan(source, 4).CopyTo(to.AsSpan(at));
    }

    private static void Put(byte[] to, int at, Vector3 rgb, float a)
    {
        static byte Byte(float v) => (byte)Math.Clamp(v * 255 + .5f, 0, 255);
        (to[at], to[at + 1], to[at + 2], to[at + 3]) = (Byte(rgb.X), Byte(rgb.Y), Byte(rgb.Z), Byte(a));
    }
}
