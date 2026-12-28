using System;

namespace VortexArena.Engine.Console;

/// <summary>An axis-aligned rectangle in console pixels (Godot-free stand-in for <c>Rect2</c>).</summary>
public readonly record struct ConsoleRect(float X, float Y, float Width, float Height);

/// <summary>
/// Where the Vortex Arena emblem sits behind the console text. DarkPlaces stretches its <c>gfx/conback*</c>
/// layers over the whole screen, so a logo baked into that art is squashed or widened by whatever the window's
/// shape is. The emblem is drawn on its own instead, scaled by ONE factor so it keeps its proportions.
/// </summary>
public static class ConsoleLogoLayout
{
    /// <summary>The emblem's box as a fraction of the drop-down's height.</summary>
    public const float HeightFraction = 0.8f;

    /// <summary>The most of the drop-down's width the emblem may take (matters on tall, narrow windows).</summary>
    public const float WidthFraction = 0.4f;

    /// <summary>
    /// Fit a <paramref name="texWidth"/> × <paramref name="texHeight"/> image into the console without changing
    /// its aspect ratio. It is centred vertically and sits right of centre, where console lines are usually
    /// already over. Returns an empty rectangle when there is nothing sensible to draw.
    /// </summary>
    public static ConsoleRect Fit(float panelWidth, float panelHeight, float texWidth, float texHeight)
    {
        if (!(panelWidth > 0f) || !(panelHeight > 0f) || !(texWidth > 0f) || !(texHeight > 0f))
            return default;

        float scale = MathF.Min(panelHeight * HeightFraction / texHeight, panelWidth * WidthFraction / texWidth);
        float width = texWidth * scale;
        float height = texHeight * scale;
        float margin = (panelHeight - height) * 0.5f;
        float right = MathF.Min(margin, panelWidth * 0.06f);
        return new ConsoleRect(panelWidth - width - right, margin, width, height);
    }
}
