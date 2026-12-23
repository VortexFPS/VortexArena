using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace VortexArena.Common.Atmosphere;

/// <summary>Names the finished pictures of a sky.</summary>
public static class SkyKey
{
    /// <summary>Raise this when the generator's shaders change what a sky looks like. Older pictures are then ignored,
    /// and the shipped ones have to be made again (docs/ATMOSPHERE.md).</summary>
    public const int Version = 1;

    /// <summary>Two skies with the same name are the same sky.</summary>
    public static string Of(AtmoValues sky)
    {
        var text = new StringBuilder().Append(Version);
        foreach (float v in sky.Data)
            text.Append(' ').Append(v.ToString("R", CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text.ToString())), 0, 10).ToLowerInvariant();
    }
}
