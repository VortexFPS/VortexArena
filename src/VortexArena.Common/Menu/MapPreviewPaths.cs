using System;
using System.Collections.Generic;

namespace VortexArena.Common.Menu;

/// <summary>
/// Where the pictures of a map are looked for, best first. The wide 1080p previews and the captured minimaps come
/// from <c>tools/capture-map-media.py</c>; the other names are the ones Xonotic maps ship with. Paths carry no
/// extension: the content system tries every picture format.
/// </summary>
public static class MapPreviewPaths
{
    /// <summary>The folder the capture pipeline puts previews in.</summary>
    public const string Folder = "maps/previews";

    public static IEnumerable<string> Previews(string map)
    {
        foreach (string wide in Wide(map)) yield return wide;
        yield return $"maps/{map}";
        yield return $"levelshots/{map}";
    }

    /// <summary>The names of a wide preview only. The pictures maps ship with are small and mostly square.</summary>
    public static IEnumerable<string> Wide(string map)
    {
        yield return $"{Folder}/{map}";
        yield return $"{Folder}/{map}_preview";
        yield return $"maps/{map}_preview";
    }

    public static bool IsWide(string path) =>
        path.TrimStart('/').StartsWith(Folder + "/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("_preview", StringComparison.OrdinalIgnoreCase);

    /// <summary>The first preview that <paramref name="exists"/>. With none, the usual name, so a caller that draws a
    /// stand-in for a missing picture still does.</summary>
    public static string Preview(string map, Func<string, bool> exists)
    {
        if (map.Length == 0) return "";
        foreach (string path in Previews(map))
            if (exists(path)) return path;
        return $"maps/{map}";
    }

    /// <summary>The captured minimap (<c>.png</c> with a <c>.json</c> of the same name beside it), without extension.</summary>
    public static IEnumerable<string> Minimaps(string map)
    {
        yield return $"{MapCameras.MinimapProjection.Folder}/{map}_minimap";
        yield return $"maps/{map}_minimap";
    }
}
