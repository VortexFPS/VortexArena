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
    public const int Version = 2;

    // Keep unrelated skies and their disk caches valid when only the terrain bake changes.
    public const int TerrainVersion = 1;
    public static bool HasTerrain(AtmoValues sky) => sky.GetChoice("land") == 1;

    public static bool HasForest(AtmoValues sky) =>
        HasTerrain(sky) && sky.Get("trees") > 0f && sky.Get("green") > 0f;

    /// <summary>Two skies with the same name are the same sky.</summary>
    public static string Of(AtmoValues sky)
    {
        var text = new StringBuilder().Append(Version);
        if (HasTerrain(sky)) text.Append(" terrain").Append(TerrainVersion);
        foreach (float v in sky.Data)
            text.Append(' ').Append(v.ToString("R", CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text.ToString())), 0, 10).ToLowerInvariant();
    }
}
