using System;
using System.Collections.Generic;

namespace VortexArena.Common.Loading;

/// <summary>
/// Finds the picture of a map for a full-screen backdrop and works out how to lay it over the screen.
///
/// <para>Where pictures are looked for, best first (any image extension the game reads: jpg, png, tga, dds):</para>
/// <list type="number">
/// <item><c>maps/previews/&lt;map&gt;</c> - a large 16:9 picture made for this screen</item>
/// <item><c>maps/&lt;map&gt;_preview</c> - the same, lying beside the map in its own package</item>
/// <item><c>maps/&lt;map&gt;</c> - Xonotic's small picture, a wide screenshot squeezed into a square</item>
/// <item><c>levelshots/&lt;map&gt;</c> - where Quake 3 maps keep theirs</item>
/// </list>
/// Whatever produces the large pictures has to write one of the first two names; this list is the only place to change.
/// </summary>
public static class MapPreview
{
    public const float Wide = 16f / 9f;

    /// <summary>The names to look for, without an extension. Empty when the name cannot be a map's.</summary>
    public static IReadOnlyList<string> Candidates(string? map)
    {
        string name = CleanName(map);
        return name.Length == 0
            ? Array.Empty<string>()
            : new[] { "maps/previews/" + name, "maps/previews/" + name + "_preview", "maps/" + name + "_preview", "maps/" + name, "levelshots/" + name };
    }

    /// <summary>The first candidate that <paramref name="resolve"/> (name without extension to real path, or null) knows.</summary>
    public static string? Find(string? map, Func<string, string?> resolve)
    {
        foreach (string candidate in Candidates(map))
            if (resolve(candidate) is not null) return candidate;
        return null;
    }

    /// <summary>
    /// "maps/stormkeep.bsp" and "stormkeep" are the same map. The name can come from a server, so anything that could point
    /// outside the maps folder is refused.
    /// </summary>
    public static string CleanName(string? map)
    {
        string name = (map ?? "").Trim();
        if (name.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)) name = name[5..];
        foreach (string extension in new[] { ".bsp", ".vmap" })
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name[..^extension.Length];
        if (name.Length == 0 || name[0] == '/' || name.Contains("..", StringComparison.Ordinal)) return "";
        foreach (char c in name)
            if (c is '\\' or ':' or '?' or '*' || char.IsControl(c)) return "";
        return name;
    }

    /// <summary>
    /// The shape a picture is meant to be seen in. Xonotic's map pictures are square files of wide screenshots, so a square
    /// one is stretched back to 16:9 instead of losing almost half of itself to cropping.
    /// </summary>
    public static float DisplayAspect(int width, int height)
    {
        if (width <= 0 || height <= 0) return Wide;
        float aspect = (float)width / height;
        return aspect is > 0.95f and < 1.05f ? Wide : aspect;
    }

    /// <summary>
    /// The part of a picture, in its own pixels, that fills a view when drawn over all of it: the picture keeps the shape of
    /// <see cref="DisplayAspect"/>, and only what then sticks out is cut, evenly from both sides.
    /// </summary>
    public static (float X, float Y, float Width, float Height) Cover(int width, int height, float viewWidth, float viewHeight)
    {
        if (width <= 0 || height <= 0) return (0f, 0f, 0f, 0f);
        if (!(viewWidth > 0f) || !(viewHeight > 0f)) return (0f, 0f, width, height);
        float picture = DisplayAspect(width, height), view = viewWidth / viewHeight;
        float w = view < picture ? width * view / picture : width, h = view > picture ? height * picture / view : height;
        return ((width - w) * 0.5f, (height - h) * 0.5f, w, h);
    }
}
