using System;
using System.Collections.Generic;
using System.Text;

namespace VortexArena.Common.Menu;

/// <summary>
/// The two colors of a player as <c>_cl_color</c> holds them: the painted parts in the high four bits, the lights in the
/// low four. Each is a number of the game's palette of 15 (15 itself is the rainbow, which nobody can choose).
/// </summary>
public readonly record struct PlayerColors(int Glow, int Details)
{
    /// <summary>The palette in the order of the rainbow (xonotic/colorbutton.qc).</summary>
    public static readonly IReadOnlyList<int> Palette = [0, 10, 4, 1, 14, 12, 7, 3, 2, 6, 5, 13, 11, 8, 9];

    /// <summary>Pairs that go well together.</summary>
    public static readonly IReadOnlyList<(string Name, PlayerColors Colors)> Presets =
    [
        ("Slipstream Cyan", new(6, 13)), ("Ember", new(1, 4)), ("Phantom Violet", new(8, 9)),
        ("Toxic Lime", new(7, 3)), ("Gold", new(12, 14)), ("Stealth", new(11, 11)),
    ];

    public int Packed => (Details & 15) << 4 | Glow & 15;

    public static PlayerColors Unpack(int packed) => new(packed & 15, packed >> 4 & 15);

    /// <summary>Two different colors, and not the ones there were.</summary>
    public static PlayerColors Shuffle(Random random, PlayerColors before)
    {
        while (true)
        {
            var next = new PlayerColors(Palette[random.Next(Palette.Count)], Palette[random.Next(Palette.Count)]);
            if (next.Glow != next.Details && next != before) return next;
        }
    }
}

/// <summary>Color codes in player names (<c>^0</c> to <c>^9</c>, <c>^xRGB</c>, <c>^^</c> for a caret).</summary>
public static class NameColorCodes
{
    /// <summary>The code nearest to a color given as 0 to 1: <c>^x</c> and one hexadecimal digit for each part.</summary>
    public static string Accent(float r, float g, float b)
    {
        static char Digit(float v) => "0123456789ABCDEF"[(int)MathF.Round(System.Math.Clamp(float.IsFinite(v) ? v : 0f, 0f, 1f) * 15f)];
        return string.Create(5, (r, g, b), static (s, c) => (s[0], s[1], s[2], s[3], s[4]) = ('^', 'x', Digit(c.r), Digit(c.g), Digit(c.b)));
    }

    /// <summary>How long the color code at this place is, or 0 when there is none.</summary>
    public static int LengthAt(string s, int at)
    {
        if (at < 0 || at + 1 >= s.Length || s[at] != '^') return 0;
        if (char.IsAsciiDigit(s[at + 1])) return 2;
        return s[at + 1] == 'x' && at + 4 < s.Length && char.IsAsciiHexDigit(s[at + 2]) && char.IsAsciiHexDigit(s[at + 3]) && char.IsAsciiHexDigit(s[at + 4]) ? 5 : 0;
    }

    /// <summary>The name without its colors, still written so that a caret in it stays a caret.</summary>
    public static string WithoutColors(string name)
    {
        var plain = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] == '^' && i + 1 < name.Length && name[i + 1] == '^') { plain.Append("^^"); i++; continue; }
            int code = LengthAt(name, i);
            if (code > 0) { i += code - 1; continue; }
            plain.Append(name[i]);
        }
        return plain.ToString();
    }

    /// <summary>The whole name in one color; <c>^7</c> gives it back the normal one. A name that would grow longer than
    /// <paramref name="max"/> is left as it is.</summary>
    public static string Paint(string name, string code, int max = int.MaxValue)
    {
        string plain = WithoutColors(name);
        string painted = plain.Length == 0 || code == "^7" ? plain : code + plain;
        return painted.Length <= max ? painted : name;
    }
}
