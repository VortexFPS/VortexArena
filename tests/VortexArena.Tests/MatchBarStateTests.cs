using System;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The bar that the main menu shows while a match runs behind it.</summary>
public class MatchBarStateTests
{
    private static MatchSnapshot Ctf() => new()
    {
        Map = "xoylent", Gametype = "ctf", ClockSeconds = 252f, Teamplay = true, Players = 6,
        Teams = [new(Teams.Red, 3, 2, 40, []), new(Teams.Blue, 3, 1, 50, [])],
    };

    [Theory]
    [InlineData(false, false, 0f)]
    [InlineData(false, true, 0f)]
    [InlineData(true, true, 0f)]        // the title screen and the forge take the whole window
    [InlineData(true, false, MatchBarState.BarHeight)]
    public void Bar_TakesRoomOnlyInAMatch(bool inMatch, bool barsHidden, float height)
    {
        MatchBarState bar = MatchBarState.For(inMatch, barsHidden, Ctf());
        Assert.Equal(height > 0f, bar.Visible);
        Assert.Equal(height, bar.Height);
        Assert.Equal(height, MatchBarState.HeightFor(inMatch, barsHidden));
    }

    [Fact]
    public void NoMatch_SaysNothing()
    {
        MatchBarState bar = MatchBarState.For(false, false, Ctf(), "CTF", "Xoylent");
        Assert.Same(MatchBarState.Hidden, bar);
        Assert.Empty(bar.Title + bar.Lead + bar.Details);
        Assert.Empty(bar.Teams);
    }

    [Fact]
    public void TeamMatch_ShowsMapModeClockAndScores()
    {
        MatchBarState bar = MatchBarState.For(true, false, Ctf(), "CTF", "Xoylent");
        Assert.Equal("In match:", bar.Lead);
        Assert.Equal("Xoylent", bar.Title);
        Assert.Equal("CTF · 04:12", bar.Details);
        Assert.Equal([new MatchBarTeam(Teams.Red, "Red 2"), new MatchBarTeam(Teams.Blue, "Blue 1")], bar.Teams);
        Assert.Equal(MatchBarTone.Playing, bar.Tone);
    }

    [Fact]
    public void UnknownScore_ShowsThePlayersInBrackets()
    {
        MatchBarState bar = MatchBarState.For(true, false, Ctf() with { Teams = [new(Teams.Yellow, 4, null, -1, [])] });
        Assert.Equal("Yellow (4)", Assert.Single(bar.Teams).Text);
    }

    [Theory]
    [InlineData(1, "Duel · 1 player · Some server")]
    [InlineData(5, "Duel · 5 players · Some server")]
    [InlineData(0, "Duel · Some server")]
    public void WithoutTeams_CountsPlayers_AndNamesTheServer(int players, string details)
    {
        var match = new MatchSnapshot { Players = players, Server = "Some server" };
        MatchBarState bar = MatchBarState.For(true, false, match, "Duel", "Stormkeep");
        Assert.Equal(details, bar.Details);
        Assert.Empty(bar.Teams);
    }

    [Fact]
    public void Lead_AndDot_FollowWhatThePlayerDoes()
    {
        MatchBarState watching = MatchBarState.For(true, false, Ctf() with { Spectating = true }, "CTF", "Xoylent");
        Assert.Equal(("Spectating:", MatchBarTone.Watching), (watching.Lead, watching.Tone));
        MatchBarState demo = MatchBarState.For(true, false, Ctf() with { Spectating = true, Recording = true }, "CTF", "Xoylent");
        Assert.Equal(("Playing demo:", MatchBarTone.Recording), (demo.Lead, demo.Tone));
    }

    [Fact]
    public void Warmup_IsNamed() =>
        Assert.Equal("CTF · Warmup · 04:12", MatchBarState.For(true, false, Ctf() with { Warmup = true }, "CTF", "Xoylent").Details);

    [Fact]
    public void BeforeTheMapIsKnown_TheModeIsTheTitle_AndNothingAtAllStillGivesABar()
    {
        MatchBarState bar = MatchBarState.For(true, false, new MatchSnapshot(), "CTF");
        Assert.Equal(("In match:", "CTF", ""), (bar.Lead, bar.Title, bar.Details));
        bar = MatchBarState.For(true, false, null);
        Assert.True(bar.Visible);
        Assert.Equal(("In match", "", ""), (bar.Lead, bar.Title, bar.Details));
    }

    [Fact]
    public void EveryWord_GoesThroughTheTranslation()
    {
        Func<string, string> tr = s => s.ToUpperInvariant();
        MatchBarState bar = MatchBarState.For(true, false, Ctf() with { Warmup = true }, "CTF", "Xoylent", tr);
        Assert.Equal("IN MATCH:", bar.Lead);
        Assert.Contains("WARMUP", bar.Details);
        Assert.Equal("RED 2", bar.Teams[0].Text);
        Assert.Contains("3 PLAYERS", MatchBarState.For(true, false, new MatchSnapshot { Players = 3 }, tr: tr).Details);
    }

    [Theory]
    [InlineData(-1f, false, "")]
    [InlineData(float.NaN, false, "")]
    [InlineData(float.PositiveInfinity, false, "")]
    [InlineData(0f, false, "0:00")]
    [InlineData(59.9f, false, "0:59")]
    [InlineData(521f, false, "8:41")]
    [InlineData(521f, true, "08:41")]
    [InlineData(6000f, true, "100:00")]
    public void Clock_Formats(float seconds, bool padded, string text) => Assert.Equal(text, MatchSnapshot.Clock(seconds, padded));
}
