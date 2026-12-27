using System;

namespace VortexArena.Common.MapCameras;

/// <summary>Brings a dark minimap up to a brightness that can be read at the size of a radar.</summary>
public static class PictureLevels
{
    /// <summary>
    /// Scale the colours of an RGBA picture so that its bright parts reach <paramref name="target"/> (0 to 1). Only ever
    /// brightens, at most by <paramref name="most"/>, and clear pixels do not count. Returns the factor used.
    /// </summary>
    public static float Brighten(Span<byte> rgba, float target = 0.8f, float most = 3f)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        int seen = 0;
        for (int i = 0; i + 3 < rgba.Length; i += 4)
        {
            if (rgba[i + 3] < 128) continue;
            counts[(rgba[i] * 54 + rgba[i + 1] * 183 + rgba[i + 2] * 19) >> 8]++;
            seen++;
        }
        if (seen == 0) return 1f;

        int bright = 255;
        for (int above = 0; bright > 0; bright--)
            if ((above += counts[bright]) * 20L >= seen) break;   // the brightest twentieth lies at or above this
        float gain = System.Math.Clamp(target * 255f / MathF.Max(1f, bright), 1f, most);
        if (gain <= 1f) return 1f;
        for (int i = 0; i + 3 < rgba.Length; i += 4)
            for (int c = i; c < i + 3; c++)
                rgba[c] = (byte)MathF.Min(255f, rgba[c] * gain + 0.5f);
        return gain;
    }
}
