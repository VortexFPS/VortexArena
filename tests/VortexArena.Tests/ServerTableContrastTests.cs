using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VortexArena.Formats.Forge;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The picked row of the menu's tables (the server list and the others drawn by VxTable), lists (VxItem.RowBack) and
/// popups (VxPopup) in each menu finish. The menu needs Godot, which these tests do not have, so the colors are read out
/// of its source.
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
        Assert.True(tint.Success, "VxPaint.SelectedTint not found");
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

    /// <summary>The part of VxControls.cs from one piece of text up to the next.</summary>
    private static string Part(string from, string to)
    {
        string source = Source("VxControls.cs");
        int start = source.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{from} not found");
        int end = source.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(end > start, $"{to} not found after {from}");
        return source[start..end];
    }

    [Fact]
    public void EveryPickedRowHasTheSameDarkGround()
    {
        string picked = Part("static void Picked(", "public static void Cover(");
        Assert.Contains("new Color(Vx.Solid, 1f).Lerp(new Color(Vx.Blue, 1f), SelectedTint)", picked);
        Assert.Contains("VxPaint.Picked(this, Box);", Part("void PickedBack()", "void RowBack("));

        string row = Part("void RowBack(", "bool OnLight"), table = Part("class VxTable", "class VxPopup"), popup = Part("class VxPopup", "class VxControl");
        Assert.Contains("if (Selected) PickedBack();", row);
        Assert.Contains("if (sel) VxPaint.Picked(this, box);", table);
        Assert.Contains("if (x.Selected) x.PickedBack();", popup);
        foreach (string part in new[] { picked, row, table, popup })
            Assert.DoesNotMatch(@"DrawRect\([^;]*Vx\.Frost\)", part);
    }

    [Fact]
    public void TextOnThePickedGroundStaysBright()
    {
        // PickedBack says the ground is dark, each drawing starts without it, and only a light ground takes the dark inks.
        Assert.Contains("_darkPick = true;", Part("void PickedBack()", "void RowBack("));
        Assert.Matches(@"_darkPick = false;\s*Paint\(\);", Part("override void _Draw()", "void PickedBack()"));
        string inks = Part("bool OnLight", "public float Put(");
        Assert.Contains("OnLight => Selected && !_darkPick;", inks);
        Assert.Contains("OnLight ? Vx.Ink : Vx.Frost;", inks);
        Assert.Contains("OnLight ? Vx.MutedInk : Vx.Muted;", inks);
        Assert.DoesNotContain("Selected ?", inks);
    }

    [Fact]
    public void NoTableCellAsksForDarkInk()
    {
        Assert.Contains("delegate void CellPainter(VxTable t, int row, int col, Rect2 cell);", Source("VxControls.cs"));
        string menu = Path.Combine(TestPaths.RepoRoot, "game", "menu");
        string[] pages = [.. Directory.GetFiles(menu, "*.cs", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains("new VxTable("))];
        Assert.Equal(
            ["BotBrainPage.cs", "DemosPage.cs", "GuidePage.cs", "MigrationWizardPage.cs", "MusicPage.cs", "ServersPage.cs", "VxCvarListOverlay.cs"],
            pages.Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        foreach (string page in pages)
        {
            string source = File.ReadAllText(page);
            Assert.DoesNotContain("Vx.MutedInk", source);
            Assert.DoesNotContain("? Vx.Ink", source);
            Assert.DoesNotContain("onLight", source);
        }
    }

    [Fact]
    public void ThePortraitScriptKnowsHighVis()
    {
        string script = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "tools", "playerforge", "portraits.py"));
        string design = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "src", "VortexArena.Formats", "Forge", "ForgeDesign.cs"));
        // The script reads the name out of the catalog's source with this pattern.
        const string pattern = "const string HighVis = \"([^\"]+)\"";
        Assert.Contains(pattern, script);
        Assert.Equal(ForgeCatalog.HighVis, Assert.Single(Regex.Matches(design, pattern)).Groups[1].Value);
        Assert.Contains($"\"{ForgeCatalog.HighVis}\": \"a0f000\"", script);
        Assert.Contains($"\"{ForgeCatalog.HighVis}\": ", script.Split("EXPOSURE =")[1]);
        Assert.Contains("exposure=", script);
        Assert.Contains(".replace(\"-\", \"\")", script);   // highvis.webp, not high-vis.webp
        Assert.True(File.Exists(Path.Combine(TestPaths.CorePk3Dir, "forge", "portraits", ForgeBuiltins.Slug(ForgeCatalog.HighVis) + ".webp")));

        string shoot = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "menu", "vortex", "forge", "ForgeShoot.cs"));
        string stage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "menu", "vortex", "forge", "ForgeStage.cs"));
        Assert.Contains("_stage.Exposure = Number(\"exposure\", ForgeStage.DefaultExposure);", shoot);
        Assert.Contains("public const float DefaultExposure =", stage);
        Assert.Contains("public float Exposure", stage);
    }

    [Fact]
    public void ProfileButtonAndTileCaptionsUseDarkPickedGround()
    {
        string menu = Source("VortexMenu.cs");
        int profileStart = menu.IndexOf("private Control BuildProfile()", StringComparison.Ordinal);
        int profileEnd = menu.IndexOf("private void BuildSubTabs()", profileStart, StringComparison.Ordinal);
        string profile = menu[profileStart..profileEnd];
        Assert.Contains("if (x.Selected) x.PickedBack();", profile);
        Assert.DoesNotContain("Vx.Frost, Vx.F(12)", profile);
        Assert.DoesNotContain("Vx.MutedInk", profile);

        string host = Source("HostPage.cs");
        string mapTile = host[host.IndexOf("class MapTile", StringComparison.Ordinal)..];
        Assert.Contains("PickedBack(strip);", mapTile);
        Assert.DoesNotContain("Selected ? Vx.Frost", mapTile);
        Assert.Contains("x.PickedBack(strip);", Source("CampaignPage.cs"));
        Assert.DoesNotContain("x.Selected ? Vx.Frost", Source("CampaignPage.cs"));
        Assert.Contains("VxPaint.Picked(x, strip);", Source("ProfilePage.cs"));
        Assert.DoesNotContain("on ? Vx.Frost", Source("ProfilePage.cs"));
        Assert.Contains("x.PickedBack(strip);", Source("ScreenshotsPage.cs"));
        Assert.DoesNotContain("x.Selected ? Vx.Frost", Source("ScreenshotsPage.cs"));

        string servers = Source("VxServers.cs");
        Assert.Contains("public static Color PingColor(int ping)", servers);
        Assert.DoesNotContain("onLight", servers);
    }

    [Fact]
    public void SurfaceOverrideCallersGuardNullMeshAndSurfaceCount()
    {
        string warp = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "client", "WarpzoneModels.cs"));
        string dlight = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "client", "DpDynamicLightBuffer.cs"));
        Assert.Contains("source.Mesh is { } mesh && GodotObject.IsInstanceValid(mesh) ? mesh.GetSurfaceCount() : 0", warp);
        Assert.Contains("private static int SafeSurfaceOverrideLimit(MeshInstance3D node)", dlight);
        Assert.Contains("SafeSurfaceOverrideLimit(node)", dlight);
    }
}
