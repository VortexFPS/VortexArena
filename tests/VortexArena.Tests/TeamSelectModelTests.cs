using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The team selection screen over the running match: its rules, keys, words, places and commands.</summary>
public class TeamSelectModelTests
{
    private static readonly int[] Order = [Teams.Red, Teams.Blue, Teams.Yellow, Teams.Pink];

    private static MatchSnapshot Match(params int[] players) => new()
    {
        Teamplay = true, Spectating = true, Players = players.Sum(), KeepsBalance = true,
        Teams = players.Select((n, i) => new MatchTeam(Order[i], n, 10 * i, 40, [])).ToList(),
    };

    private static TeamChoice Team(int team) => new(TeamChoiceKind.Team, team);

    // ---- counting the scoreboard

    [Fact]
    public void CountTeams_OrdersCountsAndAverages()
    {
        MatchPlayer[] players =
        [
            new("a", Teams.Blue, false, 3, 20), new("b", Teams.Blue, false, 9, 41), new("bot", Teams.Blue, false, 5, -1),
            new("c", Teams.Red, false, 1, -1), new("watcher", Teams.Red, true, 99, 10), new("nobody", 0, false, 1, 10),
        ];
        IReadOnlyList<MatchTeam> teams = MatchSnapshot.CountTeams([(Teams.Pink, 0), (Teams.Blue, 36), (Teams.Red, 41)], players);
        Assert.Equal([Teams.Red, Teams.Blue, Teams.Pink], teams.Select(t => t.Id));
        Assert.Equal([1, 3, 0], teams.Select(t => t.Players));
        Assert.Equal([41, 36, 0], teams.Select(t => t.Score));
        Assert.Equal([-1, 31, -1], teams.Select(t => t.PingMs));
        Assert.Equal(["b", "bot", "a"], teams[1].Top);
    }

    [Fact]
    public void CountTeams_AssumesRedAndBlue_WhenNothingIsKnown() =>
        Assert.Equal([Teams.Red, Teams.Blue], MatchSnapshot.CountTeams([], []).Select(t => t.Id));

    [Fact]
    public void CountTeams_TakesTeamsFromTheMaskAndThePlayers_AndMarksWhatIsNotInTheMask()
    {
        IReadOnlyList<MatchTeam> teams = MatchSnapshot.CountTeams([], [new("a", Teams.Yellow, false, 0, 0)], joinable: 1 | 2);
        Assert.Equal([(Teams.Red, true), (Teams.Blue, true), (Teams.Yellow, false)], teams.Select(t => (t.Id, t.Joinable)));
        Assert.All(teams, t => Assert.Null(t.Score));
        Assert.Equal(1 | 2, new MatchSnapshot { Teams = teams }.TeamMask);
    }

    // ---- the rules

    [Fact]
    public void LargerTeam_IsClosed_WhereTheServerKeepsTheBalance()
    {
        var m = new TeamSelectModel(Match(5, 4));
        Assert.Equal(TeamGate.Unbalances, m.Gate(Teams.Red));
        Assert.Equal(TeamGate.Open, m.Gate(Teams.Blue));
        Assert.Equal("Locked, would make it 6 v 4", m.Status(Teams.Red));
        Assert.Equal("Needs 1 player", m.Status(Teams.Blue));
        TeamSelectResult no = m.Choose(Team(Teams.Red));
        Assert.False(no.Accepted);
        Assert.Empty(no.Command);
        Assert.Equal(m.Status(Teams.Red), no.Refusal);
    }

    [Fact]
    public void LargerTeam_OnlyWarns_WhereTheRuleIsNotKnown()
    {
        var m = new TeamSelectModel(Match(5, 4) with { KeepsBalance = null });
        Assert.Equal(TeamGate.Uneven, m.Gate(Teams.Red));
        Assert.Equal("Would make it 6 v 4", m.Status(Teams.Red));
        Assert.True(m.Choose(Team(Teams.Red)).Accepted);
    }

    [Fact]
    public void LargerTeam_IsOpen_InWarmup_AndWithoutTheRule()
    {
        Assert.Equal(TeamGate.Open, new TeamSelectModel(Match(5, 4) with { Warmup = true }).Gate(Teams.Red));
        Assert.Equal(TeamGate.Open, new TeamSelectModel(Match(5, 4) with { KeepsBalance = false }).Gate(Teams.Red));
    }

    [Fact]
    public void ThePlayerWhoChooses_IsNotCounted()
    {
        // 5 v 4 with the player on red is 4 v 4 to choose between, so blue is open, as on the server.
        var m = new TeamSelectModel(Match(5, 4) with { LocalTeam = Teams.Red, Spectating = false });
        Assert.Equal(TeamGate.Current, m.Gate(Teams.Red));
        Assert.Equal(TeamGate.Open, m.Gate(Teams.Blue));
        // 4 v 4 is 3 v 4: going over would make it 3 v 5.
        m = new TeamSelectModel(Match(4, 4) with { LocalTeam = Teams.Red, Spectating = false });
        Assert.Equal(TeamGate.Unbalances, m.Gate(Teams.Blue));
        Assert.Equal("Locked, would make it 3 v 5", m.Status(Teams.Blue));
    }

    [Fact]
    public void LockedTeams_CloseEverythingButWatchingAndLeaving()
    {
        var m = new TeamSelectModel(Match(3, 3) with { TeamsLocked = true });
        Assert.All(m.Teams, t => Assert.Equal(TeamGate.Locked, m.Gate(t.Id)));
        Assert.False(m.Choose(new TeamChoice(TeamChoiceKind.Auto)).Accepted);
        Assert.Equal("Teams are locked", m.AutoStatus);
        Assert.Equal("Teams are locked", m.Balance);
        Assert.True(m.Choose(new TeamChoice(TeamChoiceKind.Spectate)).Accepted);
        Assert.True(m.Choose(new TeamChoice(TeamChoiceKind.Close)).Accepted);
    }

    [Fact]
    public void ATeamTheServerCloses_IsLocked_AndDoesNotCountForTheBalance()
    {
        MatchSnapshot match = Match(4, 3, 0);
        match = match with { Teams = [match.Teams[0], match.Teams[1], match.Teams[2] with { Joinable = false }] };
        var m = new TeamSelectModel(match);
        Assert.Equal(TeamGate.Locked, m.Gate(Teams.Yellow));
        Assert.Equal(TeamGate.Open, m.Gate(Teams.Blue));
        Assert.Equal(Teams.Blue, m.AutoTeam);
        Assert.Equal(TeamGate.Locked, m.Gate(Teams.Pink));      // not in this match at all
    }

    [Fact]
    public void FullMatch_TakesNobodyNew_ButLetsPlayersChange()
    {
        var m = new TeamSelectModel(Match(4, 4) with { PlayerLimit = 8 });
        Assert.All(m.Teams, t => Assert.Equal(TeamGate.Full, m.Gate(t.Id)));
        Assert.Equal("The match is full", m.Choose(new TeamChoice(TeamChoiceKind.Auto)).Refusal);
        m = new TeamSelectModel(Match(5, 3) with { PlayerLimit = 8, LocalTeam = Teams.Red, Spectating = false });
        Assert.Equal(TeamGate.Open, m.Gate(Teams.Blue));
    }

    [Theory]
    [InlineData(new[] { 5, 4 }, 0, Teams.Blue, "To Blue, makes it 5 v 5")]
    [InlineData(new[] { 4, 4 }, 0, 0, "Picks a team for you")]
    [InlineData(new[] { 4, 4 }, Teams.Red, Teams.Red, "Keeps you on Red")]
    [InlineData(new[] { 3, 3, 3, 2 }, 0, Teams.Pink, "To Pink")]
    [InlineData(new[] { 3, 2, 2 }, 0, 0, "Picks a team for you")]
    public void AutoJoin_SaysWhereItLeads(int[] players, int local, int team, string text)
    {
        var m = new TeamSelectModel(Match(players) with { LocalTeam = local });
        Assert.Equal(team, m.AutoTeam);
        Assert.Equal(text, m.AutoStatus);
    }

    [Fact]
    public void FourTeams_SayWhoNeedsPlayers()
    {
        var m = new TeamSelectModel(Match(4, 4, 3, 1));
        Assert.Equal("Locked, others need players", m.Status(Teams.Red));
        Assert.Equal("Locked, others need players", m.Status(Teams.Yellow));
        Assert.Equal("Needs 3 players", m.Status(Teams.Pink));
        Assert.Equal("Uneven teams", m.Balance);
        Assert.Equal("Teams are even", new TeamSelectModel(Match(2, 2, 2, 2)).Balance);
        Assert.Equal("Nearly even", new TeamSelectModel(Match(2, 3)).Balance);
        Assert.Equal("Open", new TeamSelectModel(Match(2, 2, 2)).Status(Teams.Yellow));
    }

    // ---- keys

    [Theory]
    [InlineData(' ')]
    [InlineData('\r')]
    [InlineData('1')]
    public void AutoJoin_HasThreeKeys(char key)
    {
        for (int teams = 2; teams <= 4; teams++)
            Assert.Equal(new TeamChoice(TeamChoiceKind.Auto), new TeamSelectModel(Match(new int[teams])).ForKey(key));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Digits_AreTheTeamsFromLeftToRight(int teams)
    {
        var m = new TeamSelectModel(Match(new int[teams]));
        for (int i = 0; i < 4; i++)
        {
            char key = (char)('2' + i);
            Assert.Equal(i < teams ? Team(Order[i]) : null, m.ForKey(key));
            if (i < teams) Assert.Equal(key.ToString(), m.KeyOf(Order[i]));
        }
    }

    [Fact]
    public void OtherKeys()
    {
        var m = new TeamSelectModel(Match(1, 1));
        Assert.Equal(new TeamChoice(TeamChoiceKind.Spectate), m.ForKey('s'));
        Assert.Equal(new TeamChoice(TeamChoiceKind.Spectate), m.ForKey('S'));
        Assert.Equal(new TeamChoice(TeamChoiceKind.Close), m.ForKey(TeamSelectModel.Escape));
        foreach (char other in "06w\0\t") Assert.Null(m.ForKey(other));
        Assert.Equal("", m.KeyOf(Teams.Pink));
    }

    // ---- commands

    [Theory]
    [InlineData(Teams.Red, "cmd selectteam red; cmd join")]
    [InlineData(Teams.Blue, "cmd selectteam blue; cmd join")]
    [InlineData(Teams.Yellow, "cmd selectteam yellow; cmd join")]
    [InlineData(Teams.Pink, "cmd selectteam pink; cmd join")]
    public void Teams_SendTheirCommand(int team, string command) =>
        Assert.Equal(new TeamSelectResult(true, command), new TeamSelectModel(Match(2, 2, 2, 2)).Choose(Team(team)));

    [Fact]
    public void QuickActions_SendTheirCommand_AndNoneWhenNothingChanges()
    {
        var watching = new TeamSelectModel(Match(2, 2));
        var playing = new TeamSelectModel(Match(2, 2) with { Spectating = false, LocalTeam = Teams.Blue });
        Assert.Equal("cmd selectteam auto; cmd join", watching.Choose(new TeamChoice(TeamChoiceKind.Auto)).Command);
        Assert.Equal("cmd spectate", playing.Choose(new TeamChoice(TeamChoiceKind.Spectate)).Command);
        Assert.Equal(new TeamSelectResult(true, ""), watching.Choose(new TeamChoice(TeamChoiceKind.Spectate)));
        Assert.Equal(new TeamSelectResult(true, ""), playing.Choose(Team(Teams.Blue)));
        Assert.Equal(new TeamSelectResult(true, ""), playing.Choose(new TeamChoice(TeamChoiceKind.Close)));
        Assert.Equal(("Keep watching", "Spectate"), (watching.SpectateLabel, playing.SpectateLabel));
    }

    [Fact]
    public void ModeWithoutTeams_JustJoins()
    {
        var m = new TeamSelectModel(new MatchSnapshot { Spectating = true, Players = 3 });
        Assert.Equal("cmd join", m.Choose(new TeamChoice(TeamChoiceKind.Auto)).Command);
        Assert.Null(m.ForKey('2'));
        Assert.Equal("", m.Balance);
        Assert.Empty(TeamSelectModel.Layout(1920f, 1080f, 0.75f, 0).Teams);
    }

    // ---- words

    [Fact]
    public void Prompt_TellsWhatThePlayerIsDoing()
    {
        Assert.Equal("You are watching Toxic. Pick a side when you are ready.", new TeamSelectModel(Match(1, 1) with { Watching = "Toxic" }).Prompt);
        Assert.Equal("Pick a side when you are ready.", new TeamSelectModel(Match(1, 1)).Prompt);
        Assert.Equal("You are on Red. Pick another team, or go back.", new TeamSelectModel(Match(1, 1) with { LocalTeam = Teams.Red }).Prompt);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "a")]
    [InlineData(2, "a, b")]
    [InlineData(5, "a, b +3")]
    public void TopPlayers_NamesTwo(int players, string text) =>
        Assert.Equal(text, TeamSelectModel.TopPlayers(new MatchTeam(Teams.Red, players, 0, -1, new[] { "a", "b", "c" }.Take(players).ToList())));

    // ---- places

    public static IEnumerable<object[]> Screens() =>
        from window in new (float W, float H, float S)[] { (1920f, 1080f, 0.75f), (1280f, 720f, 0.62f), (1024f, 768f, 0.62f), (800f, 600f, 0.62f), (2560f, 1080f, 0.75f), (3840f, 2160f, 1.5f) }
        from teams in new[] { 2, 3, 4 }
        select new object[] { window.W, window.H, window.S, teams };

    // Boxes may touch; a hundredth of a pixel is rounding.
    private static bool Overlap(TeamBox a, TeamBox b) =>
        a.X < b.Right - 0.01f && b.X < a.Right - 0.01f && a.Y < b.Bottom - 0.01f && b.Y < a.Bottom - 0.01f;

    [Theory]
    [MemberData(nameof(Screens))]
    public void Layout_FitsTheWindow_WithoutOverlaps_AndLeavesTheMatchInView(float w, float h, float s, int teams)
    {
        TeamSelectLayout at = TeamSelectModel.Layout(w, h, s, teams);
        Assert.Equal(teams, at.Teams.Count);
        Assert.Equal(teams, at.RibbonTeams.Count);

        List<TeamBox> boxes = [at.Ribbon, at.Prompt, at.Auto, .. at.Teams, at.Hints];
        foreach (TeamBox b in boxes)
        {
            Assert.InRange(b.X, 0f, w);
            Assert.InRange(b.Right, 0f, w);
            Assert.InRange(b.Y, 0f, h);
            Assert.InRange(b.Bottom, 0f, h);
        }
        for (int i = 0; i < boxes.Count; i++)
            for (int j = i + 1; j < boxes.Count; j++)
                Assert.False(Overlap(boxes[i], boxes[j]), $"{boxes[i]} and {boxes[j]}");

        Assert.True(at.Covered(w, h) <= 0.3f, $"covers {at.Covered(w, h):P0}");
        // Nothing at all in the middle of the window, where the match is.
        var middle = new TeamBox(0f, h * 0.2f, w, h * 0.45f);
        Assert.DoesNotContain(boxes, b => Overlap(b, middle));
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public void Layout_KeepsAutoJoinInTheMiddle_AndTheLargest(float w, float h, float s, int teams)
    {
        TeamSelectLayout at = TeamSelectModel.Layout(w, h, s, teams);
        Assert.Equal(w * 0.5f, at.Auto.CentreX, 1);
        Assert.Equal(w * 0.5f, at.RibbonCentre.CentreX, 1);
        Assert.All(at.Teams, t => Assert.True(at.Auto.W > t.W && at.Auto.H > t.H));
        int left = TeamSelectModel.OnLeft(teams);
        for (int i = 0; i < teams; i++)
        {
            Assert.Equal(i < left, at.Teams[i].Right <= at.Auto.X);
            Assert.Equal(i < left, at.RibbonTeams[i].CentreX < at.RibbonCentre.CentreX);
            if (i > 0) Assert.True(at.Teams[i].X > at.Teams[i - 1].X && at.RibbonTeams[i].X > at.RibbonTeams[i - 1].X);
        }
    }

    [Fact]
    public void ThreeTeams_StandWhereTheyDoWithFour()
    {
        TeamSelectLayout three = TeamSelectModel.Layout(1920f, 1080f, 0.75f, 3), four = TeamSelectModel.Layout(1920f, 1080f, 0.75f, 4);
        Assert.Equal(four.Teams.Take(3), three.Teams);
        Assert.Equal(four.RibbonTeams.Take(3), three.RibbonTeams);
        Assert.Equal(four.Auto, three.Auto);
    }

    [Fact]
    public void EveryWord_GoesThroughTheTranslation()
    {
        var m = new TeamSelectModel(Match(5, 4) with { Watching = "Toxic" }, s => "x" + s);
        foreach (string text in new[] { m.Prompt, m.AutoStatus, m.Status(Teams.Red), m.Status(Teams.Blue), m.Balance, m.SpectateLabel })
            Assert.StartsWith("x", text, StringComparison.Ordinal);
    }
}
