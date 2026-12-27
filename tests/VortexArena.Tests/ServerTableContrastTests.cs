using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The picked row of the menu's tables (the server list and the others drawn by VxTable) in each menu finish. The menu
/// needs Godot, which these tests do not have, so the colors are read out of its source.
/// </summary>
public class ServerTableContrastTests
{
    private static string Source(string file)
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        return File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "menu", "vortex", file));
    }

    private static double[] Rgb(string hex) =>
        [.. Enumerable.Range(0, 3).Select(i => int.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0)];

    // WCAG 2 relative luminance and contrast ratio.
    private static double Luminance(double[] c)
    {
        double[] l = [.. c.Select(v => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4))];
        return 0.2126 * l[0] + 0.7152 * l[1] + 0.0722 * l[2];
    }

    private static double Contrast(double[] a, double[] b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>Accent and solid ground of each finish, in the order of Vx.Finish.</summary>
    private static List<(double[] Accent, double[] Solid)> Finishes()
    {
        const string color = "new\\(\"([0-9a-f]{6,8})\"\\)";
        var found = Regex.Matches(Source("Vx.cs"), "new\\(" + string.Join(",\\s*", Enumerable.Repeat(color, 6)) + "\\)");
        return [.. found.Select(m => (Rgb(m.Groups[2].Value), Rgb(m.Groups[5].Value)))];   // Ink, Accent, Highlight, Pane, Solid, Side
    }

    private static double[] Named(string name)
    {
        Match m = Regex.Match(Source("Vx.cs"), $"\\b{name} = new\\(\"([0-9a-f]{{6}})\"\\)");
        Assert.True(m.Success, $"Vx.{name} not found");
        return Rgb(m.Groups[1].Value);
    }

    [Theory]
    [InlineData(0)]   // Slipstream
    [InlineData(1)]   // Afterburn
    [InlineData(2)]   // Aurora
    public void ThePickedRowIsReadableInEveryFinish(int finish)
    {
        var finishes = Finishes();
        Assert.Equal(3, finishes.Count);
        Match tint = Regex.Match(Source("VxControls.cs"), "SelectedTint = ([0-9.]+)f;");
        Assert.True(tint.Success, "VxTable.SelectedTint not found");
        double t = double.Parse(tint.Groups[1].Value, CultureInfo.InvariantCulture);
        (double[] accent, double[] solid) = finishes[finish];
        double[] ground = [.. solid.Zip(accent, (a, b) => a + (b - a) * t)];

        Assert.True(Contrast(Named("Frost"), ground) >= 7, "the name");
        foreach (string ink in new[] { "ChipText", "Muted", "Amber", "Green" })
            Assert.True(Contrast(Named(ink), ground) >= 4.5, ink);
        Assert.True(Contrast(accent, ground) >= 3, "the accent bar");
        // Quake letters get a black outline: the ground has to be near it, or the outline shows as a smudge.
        Assert.True(Contrast(ground, [0, 0, 0]) < 3, "the outline");
    }

    [Fact]
    public void NoTableRowAsksForDarkInk()
    {
        string source = Source("VxControls.cs");
        string table = source[source.IndexOf("class VxTable", StringComparison.Ordinal)..source.IndexOf("class VxPopup", StringComparison.Ordinal)];
        Assert.DoesNotContain("DrawRect(box, Vx.Frost)", table);
        Assert.Contains("ColumnBox(c, y, rowH), false)", table);
    }
}
