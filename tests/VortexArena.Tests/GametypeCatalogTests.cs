using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The descriptions of the game modes, and which of them the Host a match page shows.</summary>
[Collection("GlobalState")]
public class GametypeCatalogTests
{
    [Fact]
    public void EveryRegisteredModeIsDescribed()
    {
        GameRegistries.Bootstrap();
        Assert.NotEmpty(GameTypes.All);
        foreach (GameType mode in GameTypes.All)        // the hidden ones as well
        {
            GametypeInfo? info = GametypeCatalog.For(mode.NetName);
            Assert.True(info is not null, $"'{mode.NetName}' ({mode.DisplayName}) has no entry in GametypeCatalog.");
            Assert.False(string.IsNullOrWhiteSpace(info!.Description), mode.NetName);
            Assert.False(string.IsNullOrWhiteSpace(info.Summary), mode.NetName);
            Assert.False(string.IsNullOrWhiteSpace(info.Objective), mode.NetName);
            Assert.Same(info, GametypeCatalog.Of(mode));
        }
    }

    [Fact]
    public void EveryEntryBelongsToAMode()
    {
        GameRegistries.Bootstrap();
        foreach (GametypeInfo info in GametypeCatalog.All)
            Assert.True(GameTypes.ByName(info.NetName) is not null, $"There is no mode '{info.NetName}'.");
    }

    [Fact]
    public void TheTextsFitTheCard()
    {
        foreach (GametypeInfo info in GametypeCatalog.All)
        {
            Assert.InRange(info.Description.Length, 60, 210);
            Assert.InRange(info.Summary.Length, 10, 70);
            Assert.All(info.Pills, p => Assert.InRange(p.Text.Length, 1, 26));
            Assert.Equal(info.Pills.Count, info.Pills.Select(p => p.Kind).Distinct().Count());
        }
    }

    [Fact]
    public void TeamModesSayTheyArePlayedInTeams()
    {
        GameRegistries.Bootstrap();
        foreach (GameType mode in GameTypes.All)
            Assert.True(mode.TeamGame == (GametypeCatalog.For(mode.NetName)!.Format == GametypeFormat.Teams), mode.NetName);
    }

    [Theory]
    [InlineData("dm", "Frag everyone|Free for all|30 frags|15 min")]
    [InlineData("ctf", "Steal their flag|Teams|10 captures|20 min")]
    [InlineData("duel", "Beat one opponent|1 vs 1|10 min")]
    [InlineData("cts", "Set the fastest time|Solo|20 min")]
    [InlineData("editor", "Build a map|Not a match")]
    public void PillsNameTheKeyRulesAndLeaveOutWhatAModeDoesNotHave(string mode, string pills) =>
        Assert.Equal(pills, string.Join('|', GametypeCatalog.For(mode)!.Pills.Select(p => p.Text)));

    [Fact]
    public void NamesAreFoundInAnySpelling()
    {
        Assert.Same(GametypeCatalog.For("freezetag"), GametypeCatalog.For("ft"));
        Assert.Same(GametypeCatalog.For("ctf"), GametypeCatalog.For("CTF"));
        Assert.Null(GametypeCatalog.For("nosuchmode"));
        Assert.Null(GametypeCatalog.For(""));
        Assert.Null(GametypeCatalog.For(null));
    }

    private sealed class ModMode : GameType
    {
        public ModMode() => (NetName, DisplayName, TeamGame) = ("modmode", "Mod Mode", true);
        public override string? MenuDescription => "What the mod says.";
    }

    [Fact]
    public void AModeFromAModSpeaksForItself()
    {
        GametypeInfo info = GametypeCatalog.Of(new ModMode());
        Assert.Equal("What the mod says.", info.Description);
        Assert.Equal(new[] { "Teams" }, info.Pills.Select(p => p.Text));
    }

    [Fact]
    public void TheCardFollowsPointerAndKeyboardAndFallsBackToTheChoice()
    {
        var spot = new GametypeSpotlight();
        spot.Choose("dm");
        Assert.Equal("dm", spot.Shown);
        spot.Hover("ctf", true);
        Assert.Equal("ctf", spot.Shown);
        // The next row may be entered before the last one is left.
        spot.Hover("tdm", true);
        spot.Hover("ctf", false);
        Assert.Equal("tdm", spot.Shown);
        // The keyboard moves on while the pointer rests on a row.
        spot.Focus("lms", true);
        Assert.Equal("lms", spot.Shown);
        spot.Focus("lms", false);
        Assert.Equal("tdm", spot.Shown);
        spot.Hover("tdm", false);
        Assert.Equal("dm", spot.Shown);
        // A choice shows at once.
        spot.Hover("ctf", true);
        spot.Choose("ca");
        Assert.Equal(("ca", "ca"), (spot.Chosen, spot.Shown));
    }

    // The page itself needs the engine, so its wiring is read from its source.
    [Fact]
    public void TheHostPageShowsTheModePointedAtFocusedOrPicked()
    {
        string s = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/HostPage.cs"));
        Assert.Contains("row.MouseEntered += () => { _spot.Hover(id, true); ShowMode(); };", s);
        Assert.Contains("row.MouseExited += () => { _spot.Hover(id, false); ShowMode(); };", s);
        Assert.Contains("_spot.Focus(id, true); ShowMode();", s);
        Assert.Contains("_spot.Choose(mode);", s);
        Assert.Contains("_card.Show(GametypeCatalog.Of(mode))", s);
    }
}
