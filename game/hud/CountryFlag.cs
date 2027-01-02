using System;
using System.Collections.Generic;
using Godot;

namespace VortexArena.Game.Hud;

/// <summary>Draws the flags of the countries players chose to show. Codes come from <see cref="Common.Gameplay.Countries"/>.</summary>
public static class CountryFlag
{
    private static readonly Dictionary<string, string> s_paths = new(StringComparer.Ordinal);

    public static Texture2D? Picture(string code)
    {
        if (code.Length == 0) return null;
        if (!s_paths.TryGetValue(code, out string? path)) s_paths[code] = path = "gfx/flags/" + code;
        return TextureCache.Get(path);
    }

    /// <summary>How wide a flag of this height is.</summary>
    public static float Width(float height) => Mathf.Round(height * 4f / 3f);

    /// <summary>Draw a flag with its left edge at <paramref name="x"/>, centred on <paramref name="cy"/>.</summary>
    public static void Draw(CanvasItem on, string code, float x, float cy, float height, float alpha)
    {
        if (Picture(code) is not { } flag) return;
        height = Mathf.Round(height);
        var box = new Rect2(Mathf.Round(x), Mathf.Round(cy - height * 0.5f), Width(height), height);
        HudIconAtlas.DrawSolidRect(on, box.Grow(1f), new Color(0f, 0f, 0f, 0.5f * alpha));   // or a white flag ends nowhere on a white row
        HudIconAtlas.DrawPic(on, flag, box, new Color(1f, 1f, 1f, alpha));
    }
}
