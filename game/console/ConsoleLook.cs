using System;
using Godot;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Game.Console;

/// <summary>The colours and small boxes the console's own controls share.</summary>
internal static class ConsoleLook
{
    public static readonly Color Panel = new(0.027f, 0.047f, 0.09f, 0.97f);
    public static readonly Color Card = new(0.03f, 0.06f, 0.12f, 0.72f);
    public static readonly Color Border = new(0.2f, 0.42f, 0.72f, 0.75f);
    public static readonly Color Accent = new(0.36f, 0.78f, 1f);
    public static readonly Color Row = new(0.13f, 0.3f, 0.56f, 0.85f);
    public static readonly Color RowHover = new(0.13f, 0.3f, 0.56f, 0.3f);
    public static readonly Color Text = new(0.84f, 0.89f, 0.95f);
    public static readonly Color Dim = new(0.52f, 0.6f, 0.71f);
    public static readonly Color Good = new(0.4f, 0.88f, 0.5f);
    public static readonly Color Warn = new(1f, 0.76f, 0.3f);
    public static readonly Color Bad = new(1f, 0.4f, 0.38f);

    public static Color Channel(ConsoleChannel? channel) => channel switch
    {
        ConsoleChannel.Chat => new Color(0.38f, 0.68f, 1f),
        ConsoleChannel.Net => Good,
        ConsoleChannel.Perf => new Color(0.76f, 0.56f, 1f),
        ConsoleChannel.Errors => Bad,
        ConsoleChannel.Legacy => Warn,
        _ => Dim,
    };

    public static StyleBoxFlat Box(Color fill, Color border, float padX, float padY)
    {
        var box = new StyleBoxFlat { BgColor = fill, BorderColor = border };
        box.SetBorderWidthAll(1);
        box.SetCornerRadiusAll(3);
        box.ContentMarginLeft = box.ContentMarginRight = padX;
        box.ContentMarginTop = box.ContentMarginBottom = padY;
        return box;
    }

    /// <summary>The console's flat button look. It never takes keyboard focus, so the input line keeps it.</summary>
    public static T Style<T>(T button, bool prominent = false) where T : Button
    {
        button.FocusMode = Control.FocusModeEnum.None;
        StyleBoxFlat Fill(float fill) => Box(
            prominent ? new Color(0.05f, 0.12f + fill * 0.3f, 0.22f + fill * 0.4f, 0.94f) : new Color(Accent, fill),
            new Color(Accent, prominent ? 0.8f : 0.25f), prominent ? 10f : 7f, prominent ? 4f : 0f);
        button.AddThemeStyleboxOverride("normal", Fill(0.06f));
        button.AddThemeStyleboxOverride("hover", Fill(0.22f));
        button.AddThemeStyleboxOverride("pressed", Fill(0.36f));
        button.AddThemeStyleboxOverride("hover_pressed", Fill(0.42f));
        foreach (string state in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_hover_pressed_color" })
            button.AddThemeColorOverride(state, prominent ? new Color(0.75f, 0.93f, 1f) : new Color(0.68f, 0.8f, 0.92f));
        return button;
    }

    /// <summary>A one-line text box in the same look.</summary>
    public static LineEdit Style(LineEdit edit)
    {
        edit.AddThemeStyleboxOverride("normal", Box(new Color(0f, 0f, 0f, 0.3f), new Color(Accent, 0.25f), 4f, 0f));
        edit.AddThemeStyleboxOverride("focus", Box(new Color(0f, 0f, 0f, 0f), new Color(Accent, 0.8f), 4f, 0f));
        edit.AddThemeColorOverride("font_color", Text);
        edit.AddThemeColorOverride("font_placeholder_color", new Color(Dim, 0.8f));
        // The default minimum is four characters of the DEFAULT font size; the layout decides the width here.
        edit.AddThemeConstantOverride("minimum_character_width", 0);
        return edit;
    }

    public static void SetFont(Control control, Font font, int px)
    {
        control.AddThemeFontOverride("font", font);
        control.AddThemeFontSizeOverride("font_size", px);
    }

    public static string Clip(string text, int max)
        => max <= 0 ? "" : text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>A line's height. Some fonts report none, Godot's own default face among them.</summary>
    public static float LineHeight(Font font, int px) => MathF.Max(font.GetHeight(px), px * 1.15f);

    /// <summary>The baseline that centres a line of text in a row <paramref name="height"/> pixels tall.</summary>
    public static float Baseline(Font font, int px, float height)
        => MathF.Round((height - font.GetHeight(px)) * 0.5f + font.GetAscent(px));
}

/// <summary>A channel filter on the console's right-hand rail: a coloured dot, its name, and how many lines the
/// player has not seen.</summary>
public partial class ConsolePill : Button
{
    private static readonly StringName FontName = "font";
    private static readonly StringName FontSizeName = "font_size";

    private string _badge = "";

    public Color Dot { get; init; }

    public string Badge
    {
        get => _badge;
        set
        {
            if (value == _badge)
                return;
            _badge = value;
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        DrawCircle(new Vector2(9f, Size.Y * 0.5f), 3f, Dot);
        if (_badge.Length == 0)
            return;
        Font font = GetThemeFont(FontName);
        int px = Math.Max(7, (int)(GetThemeFontSize(FontSizeName) * 0.85f));
        float width = font.GetStringSize(_badge, HorizontalAlignment.Left, -1, px).X + 6f;
        var box = new Rect2(Size.X - width - 3f, 2f, width, Size.Y - 4f);
        DrawRect(box, new Color(Dot, 0.3f));
        DrawString(font, new Vector2(box.Position.X + 3f, ConsoleLook.Baseline(font, px, Size.Y)), _badge,
            HorizontalAlignment.Left, -1, px, ConsoleLook.Text);
    }
}
