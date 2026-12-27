using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Voting;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The vote menu file, the menu made from it, and how the boards lay out and word what they are given.</summary>
public class VoteMenuTests
{
    private static VoteMenu Build(VoteMenuSettings settings, List<string>? problems = null) =>
        VoteMenuBuilder.Build(settings, 1, problems ?? new List<string>());

    private static VoteMenuFile Parse(string json, List<string>? problems = null)
    {
        VoteMenuFile? file = VoteMenuFile.Parse(json, problems ?? new List<string>());
        Assert.NotNull(file);
        return file;
    }

    private static string OneTile(string fields) =>
        $$"""{"sections":[{"id":"s","label":"S","tiles":[{ {{fields}} }]}]}""";

    // ===================================================================================== the file

    [Fact]
    public void File_ReadsEveryField()
    {
        var problems = new List<string>();
        VoteMenuFile file = Parse("""
            {
              // comments and trailing commas are fine
              "version": 1, "title": "^1Our ^x0f0votes", "builtin": ["map", "PLAYERS"],
              "sections": [{ "id": "fun", "label": "Fun", "order": 5, "tiles": [
                { "id": "low", "label": "Low gravity", "text": "Jump high", "icon": "map", "command": "exec low.cfg",
                  "pass": 0.66, "wait": 120, "who": "players", "min_players": 4, "modes": ["DM", "ctf"], "confirm": true, "pin": true },
                { "id": "speed", "label": "Speed", "command": "speed", "input": "number", "min": 1, "max": 3, "step": 0.5 },
              ]}],
              "override": { "kick": { "label": "Kick someone", "pass": 0.75 } },
            }
            """, problems);

        Assert.Empty(problems);
        Assert.Equal("Our votes", file.Title);
        Assert.Equal(new[] { "map", "players" }, file.BuiltIn);
        VoteSection fun = Assert.Single(file.Sections);
        Assert.Equal((5, 2), (fun.Order, fun.Tiles.Count));
        VoteTile low = fun.Tiles[0];
        Assert.Equal(("exec low.cfg", 0.66f, 120f, VoteWho.Players, 4), (low.Command, low.Pass, low.Wait, low.Who, low.MinPlayers));
        Assert.Equal(new[] { "dm", "ctf" }, low.Modes);
        Assert.True(low.Confirm && low.Pin && !low.BuiltIn);
        Assert.Equal((VoteInput.Number, 1f, 3f, 0.5f), (fun.Tiles[1].Input, fun.Tiles[1].Min, fun.Tiles[1].Max, fun.Tiles[1].Step));
        VoteTile kick = file.Overrides["kick"](new VoteTile { Id = "kick", Label = "Kick", Text = "kept" });
        Assert.Equal(("Kick someone", 0.75f, "kept"), (kick.Label, kick.Pass, kick.Text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{\"version\":2}")]
    [InlineData("{\"version\":\"1\"}")]
    public void File_ThatCannotBeUsed_IsRefusedWithAReason(string json)
    {
        var problems = new List<string>();
        Assert.Null(VoteMenuFile.Parse(json, problems));
        Assert.Single(problems);
    }

    [Fact]
    public void File_OverTheSizeLimit_IsRefused()
    {
        var problems = new List<string>();
        Assert.Null(VoteMenuFile.Parse("{\"title\":\"" + new string('a', VoteMenuLimits.MaxBytes) + "\"}", problems));
        Assert.Contains("16 KB", Assert.Single(problems));
        // Counted in bytes, not in characters.
        Assert.Null(VoteMenuFile.Parse("{\"title\":\"" + new string('é', VoteMenuLimits.MaxBytes / 2) + "\"}", problems));
    }

    [Theory]
    [InlineData("restart; quit")]
    [InlineData("restart $rcon_password")]
    [InlineData("restart\\nquit")]
    [InlineData("restart\\rquit")]
    [InlineData("  ")]
    public void File_CommandThatCouldBecomeAnother_DropsTheTile(string command)
    {
        var problems = new List<string>();
        VoteMenuFile file = Parse(OneTile($"\"id\":\"bad\",\"label\":\"Bad\",\"command\":\"{command}\""), problems);
        Assert.Empty(file.Sections);
        Assert.Contains("command", Assert.Single(problems));
    }

    // A rule meant to protect a vote must not quietly be left off: the tile goes, not the rule.
    [Theory]
    [InlineData("\"pass\":\"most\"")]
    [InlineData("\"wait\":-1")]
    [InlineData("\"wait\":1e30")]
    [InlineData("\"who\":\"admins\"")]
    [InlineData("\"who\":\"2\"")]
    [InlineData("\"min_players\":2.5")]
    [InlineData("\"modes\":\"dm\"")]
    [InlineData("\"confirm\":1")]
    [InlineData("\"input\":\"text\"")]
    [InlineData("\"input\":\"number\",\"min\":5,\"max\":1")]
    [InlineData("\"input\":\"number\",\"step\":0")]
    public void File_WrongRule_DropsTheTile(string rule)
    {
        var problems = new List<string>();
        Assert.Empty(Parse(OneTile($"\"id\":\"t\",\"label\":\"T\",\"command\":\"t\",{rule}"), problems).Sections);
        Assert.Single(problems);
    }

    [Fact]
    public void File_OneBadTile_LeavesTheOthers()
    {
        var problems = new List<string>();
        VoteMenuFile file = Parse("""
            {"sections":[
              {"id":"Bad Id","label":"X","tiles":[]},
              {"id":"ok","label":"Ok","tiles":[
                {"id":"one","label":"One","command":"one"}, {"id":"one","label":"Again","command":"two"},
                {"id":"UP","label":"Up","command":"up"}, 7, {"id":"three","label":"Three","command":"three"}]}]}
            """, problems);
        Assert.Equal(new[] { "one", "three" }, Assert.Single(file.Sections).Tiles.Select(t => t.Id));
        Assert.Equal(4, problems.Count);
    }

    [Fact]
    public void File_KeepsToTheLimits()
    {
        string Section(int s, int tiles) => $$"""{"id":"s{{s}}","label":"S","tiles":[{{string.Join(",", Enumerable.Range(0, tiles).Select(t => $$"""{"id":"t{{s}}_{{t}}","label":"T","command":"c"}"""))}}]}""";
        var problems = new List<string>();
        VoteMenuFile file = Parse($$"""{"sections":[{{string.Join(",", Enumerable.Range(0, 10).Select(s => Section(s, 1)))}}]}""", problems);
        Assert.Equal(VoteMenuLimits.MaxSections, file.Sections.Count);
        file = Parse($$"""{"sections":[{{Section(0, 60)}}]}""", problems);
        Assert.Equal(VoteMenuLimits.MaxTiles, file.Sections[0].Tiles.Count);
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void File_CannotChangeWhatABuiltInTileRuns()
    {
        var problems = new List<string>();
        VoteMenuFile file = Parse("""{"override":{"restart":{"command":"quit"},"kick":{"input":"none"},"endmatch":{"wait":60}}}""", problems);
        Assert.Equal("endmatch", Assert.Single(file.Overrides).Key);
        Assert.Equal(2, problems.Count);
    }

    [Theory]
    [InlineData("vote_menu.json", true)]
    [InlineData("votes/duel.json", true)]
    [InlineData("../secret.json", false)]
    [InlineData("votes/../../secret.json", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("C:\\menu.json", false)]
    [InlineData("c:menu.json", false)]
    [InlineData(".hidden", false)]
    [InlineData("a//b", false)]
    [InlineData("", false)]
    public void File_NameStaysInTheServersFolder(string name, bool safe) => Assert.Equal(safe, VoteMenuFile.IsSafeName(name));

    [Theory]
    [InlineData("^1Red ^x0F0green", "Red green")]
    [InlineData("^^11nested", "nested")]
    [InlineData("a\nb\tc\u0007d", "a b cd")]
    [InlineData("\u202Eevil\u200B", "evil")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("a ^ b", "a ^ b")]
    [InlineData(null, "")]
    public void Plain_LeavesOnlyWords(string? text, string plain) => Assert.Equal(plain, VoteMenuLimits.Plain(text, 32));

    [Fact]
    public void Plain_NeverCutsACharacterInHalf()
    {
        Assert.Equal("ab", VoteMenuLimits.Plain("ab😀", 3));
        Assert.Equal("ab😀", VoteMenuLimits.Plain("ab😀", 4));
    }

    // ===================================================================================== the menu

    private static readonly string[] Usual =
        ["restart", "fraglimit", "gotomap", "nextmap", "endmatch", "reducematchtime", "extendmatchtime", "allready", "kick", "shuffleteams", "bots", "nobots", "votemode"];

    [Fact]
    public void Menu_WithNothingSet_HasATileForEachVotableCommandAndNoOther()
    {
        VoteMenu menu = Build(new VoteMenuSettings
        {
            Commands = Usual, Teamplay = true, ServerName = "^2My server", Maps = ["dance"], ExtendMinutes = 5,
            Modes = [new("dm", "Deathmatch", "", "mode_dm"), new("ctf", "Capture the Flag", "", "mode_ctf")],
        });
        Assert.Equal("My server", menu.Title);
        Assert.Equal(new[] { "map", "match", "players", "modes", "server" }, menu.Sections.Select(s => s.Id));
        Assert.Equal(Usual.Length - 1 + 2, menu.AllTiles.Count());     // votemode becomes a tile for each mode
        Assert.Equal("votemode ctf", menu.Tile("mode_ctf")!.Command);
        Assert.Equal("Extend by 5 minutes", menu.Tile("extendmatchtime")!.Label);
        Assert.All(menu.AllTiles, t => Assert.True(t.BuiltIn));
        Assert.Null(menu.Tile("kickban"));
    }

    [Fact]
    public void Menu_LeavesOutTeamVotesWithoutTeams_AndHiddenOnes()
    {
        VoteMenu menu = Build(new VoteMenuSettings { Commands = Usual, Hide = ["kick", "bots"] });
        Assert.Null(menu.Tile("shuffleteams"));
        Assert.Null(menu.Tile("kick"));
        Assert.Null(menu.Tile("bots"));
        Assert.NotNull(menu.Tile("nobots"));
    }

    [Fact]
    public void Menu_ShowsACommandItDoesNotKnow_UnlessItNeedsArguments()
    {
        VoteMenu menu = Build(new VoteMenuSettings { Commands = ["instagib", "say_all"], NeedsArguments = c => c == "say_all" });
        Assert.Equal("instagib", Assert.Single(menu.AllTiles).Id);
    }

    [Fact]
    public void Menu_FileAddsSections_ReplacesTiles_AndPicksBuiltInOnes()
    {
        VoteMenuFile file = Parse("""
            {"builtin":["match"],
             "sections":[{"id":"fun","label":"Fun","order":1,"tiles":[
               {"id":"a","label":"A","command":"a"},{"id":"b","label":"B","command":"b","pin":true},
               {"id":"onlyctf","label":"C","command":"c","modes":["ctf"]},
               {"id":"restart","label":"Our restart","command":"exec restart.cfg"}]}],
             "override":{"endmatch":{"text":"Enough","confirm":true}}}
            """);
        VoteMenu menu = Build(new VoteMenuSettings { Commands = Usual, Mode = "dm", File = file });
        Assert.Equal(new[] { "fun", "match", "server" }, menu.Sections.Select(s => s.Id));
        Assert.Equal(new[] { "b", "a", "restart" }, menu.Sections[0].Tiles.Select(t => t.Id));
        Assert.Equal("exec restart.cfg", menu.Tile("restart")!.Command);
        Assert.False(menu.Tile("restart")!.BuiltIn);
        Assert.Equal(("Enough", true, "endmatch"), (menu.Tile("endmatch")!.Text, menu.Tile("endmatch")!.Confirm, menu.Tile("endmatch")!.Command));
        Assert.Equal(1, menu.AllTiles.Count(t => t.Id == "restart"));
    }

    [Fact]
    public void Menu_PresetsAreChecked()
    {
        var problems = new List<string>();
        VoteMenu menu = Build(new VoteMenuSettings
        {
            Presets = [("low", "^3Low gravity|map|exec low.cfg"), ("Bad", "X|x|x"), ("two", "Two|x|a;b"), ("few", "Few"), ("low", "Twice|x|y")],
        }, problems);
        VoteTile tile = Assert.Single(menu.AllTiles);
        Assert.Equal(("low", "Low gravity", "map", "exec low.cfg", false), (tile.Id, tile.Label, tile.Icon, tile.Command, tile.BuiltIn));
        Assert.Equal(4, problems.Count);
    }

    [Fact]
    public void Menu_LeavesOutMapsThatDoNotFit()
    {
        var problems = new List<string>();
        VoteMenu menu = Build(new VoteMenuSettings { Commands = ["gotomap"], Maps = Enumerable.Range(0, 3000).Select(i => $"map_{i}").ToList() }, problems);
        Assert.InRange(menu.Maps.Count, 500, 2999);
        Assert.Single(problems);
        // Without a tile that asks for a map there is no reason to send any.
        Assert.Empty(Build(new VoteMenuSettings { Commands = ["restart"], Maps = ["dance"] }).Maps);
    }

    // ================================================================== a server that sends no menu

    [Fact]
    public void Fallback_CallsTheVotesAPlayerCouldType()
    {
        VoteMenu menu = VoteMenuBuilder.Fallback(teamplay: false, ["dance"]);
        Assert.Null(menu.Tile("shuffleteams"));
        Assert.Null(menu.Tile("bots"));     // not a vote of a stock server
        Assert.NotNull(VoteMenuBuilder.Fallback(true, []).Tile("shuffleteams"));
        Assert.Equal("vote call restart", VoteBoard.FallbackCommand(menu.Tile("restart")!, ""));
        Assert.Equal("vote call gotomap dance", VoteBoard.FallbackCommand(menu.Tile("gotomap")!, "dance"));
        Assert.Equal("vote call kick \"Some One\"", VoteBoard.FallbackCommand(menu.Tile("kick")!, "Some One"));
    }

    [Theory]
    [InlineData("gotomap", "")]
    [InlineData("gotomap", "dance;quit")]
    [InlineData("gotomap", "dance quit")]
    [InlineData("kick", "a\" ; quit")]
    [InlineData("kick", "$rcon_password")]
    [InlineData("kick", "a\\")]
    [InlineData("kick", "a\nquit")]
    public void Fallback_RefusesAValueThatCouldBecomeAnotherCommand(string tile, string value) =>
        Assert.Null(VoteBoard.FallbackCommand(VoteMenuBuilder.Fallback(false, []).Tile(tile)!, value));

    // ==================================================================================== the board

    private static VoteMenu Sections(params int[] tiles)
    {
        int id = 0;
        return new VoteMenu(3, "", tiles.Select((n, s) => new VoteSection($"s{s}", $"S{s}", s,
            Enumerable.Range(0, n).Select(_ => new VoteTile { Id = $"t{id}", Label = $"T{id++}" }).ToList())).ToList());
    }

    [Fact]
    public void Board_SplitsSectionsOverTwoEvenColumns_InOrder()
    {
        var board = new VoteBoard(Sections(2, 5, 2, 4, 2), null);
        Assert.Equal(2, board.Columns.Count);
        Assert.Equal(new[] { "S0", "S1" }, board.Columns[0].Select(s => s.Label));
        Assert.Equal(new[] { "S2", "S3", "S4" }, board.Columns[1].Select(s => s.Label));
        Assert.Single(new VoteBoard(Sections(2, 3), null, columns: 1).Columns);
        Assert.Single(new VoteBoard(Sections(3), null).Columns);
        Assert.Equal(-1, new VoteBoard(Sections(), null).First);
    }

    [Fact]
    public void Board_ArrowKeysReachTheTileBesideAndStopAtTheEdge()
    {
        var board = new VoteBoard(Sections(3, 3), null);
        Assert.Equal(0, board.First);
        Assert.Equal(1, board.Move(0, 0, 1));
        Assert.Equal(0, board.Move(0, 0, -1));
        Assert.Equal(4, board.Move(1, 1, 0));
        Assert.Equal(1, board.Move(4, -1, 0));
        Assert.Equal(4, board.Move(4, 1, 0));
        Assert.Equal(5, board.Move(5, 0, 1));
        Assert.Equal(0, board.Move(-1, 0, 1));
    }

    [Fact]
    public void Board_LeavesOutHiddenTiles_AndKeepsTheirPlacesInTheMenu()
    {
        VoteMenu menu = Sections(1, 2);
        var state = new VoteMenuState(3, 0f, VoteTileState.Ready, [VoteTileState.Hidden, VoteTileState.Hidden, VoteTileState.Ready]);
        VoteBoard.Section section = Assert.Single(Assert.Single(new VoteBoard(menu, state).Columns));
        Assert.Equal((2, "t2"), (section.Slots[0].Index, section.Slots[0].Tile.Id));
        // The state of an older menu says nothing about this one.
        Assert.Equal(3, new VoteBoard(menu, state with { Revision = 2 }).Columns.Sum(c => c.Sum(s => s.Slots.Count)));
    }

    [Fact]
    public void Board_TellsWhatStandsInTheWayLongest()
    {
        VoteMenu menu = Sections(3);
        var state = new VoteMenuState(3, 0f, VoteTileState.WaitUntil(20f),
            [VoteTileState.Ready, VoteTileState.WaitUntil(60f), VoteTileState.Refused("Only vote masters can call this")]);
        Assert.Equal(20f, VoteBoard.StateOf(menu, state, 0, 10f).Until);
        Assert.Equal(60f, VoteBoard.StateOf(menu, state, 1, 10f).Until);
        Assert.Equal(VoteTileStatus.NotAllowed, VoteBoard.StateOf(menu, state, 2, 10f).Status);
        Assert.Equal(VoteTileStatus.Ready, VoteBoard.StateOf(menu, state, 0, 20f).Status);     // the wait ran out
        Assert.Equal(VoteTileStatus.Waiting, VoteBoard.StateOf(menu, state, 1, 30f).Status);
        Assert.Equal("0:42", VoteBoard.Clock(52f, 10f));
        Assert.Equal("3:05", VoteBoard.Clock(185f, 0f));
        Assert.Equal("0:00", VoteBoard.Clock(1f, 2f));
    }

    [Fact]
    public void Board_NumbersStayOnTheirSteps()
    {
        var tile = new VoteTile { Id = "n", Label = "N", Input = VoteInput.Number, Min = 1f, Max = 2.2f, Step = 0.5f };
        Assert.Equal(1.5f, VoteBoard.StepNumber(tile, 1f, 1));
        Assert.Equal(2f, VoteBoard.StepNumber(tile, 2f, 1));      // 2.5 is over the top
        Assert.Equal(1f, VoteBoard.StepNumber(tile, 1f, -3));
        Assert.Equal("1.5", VoteBoard.Number(VoteBoard.NumberStart(tile)));
    }

    [Fact]
    public void Banner_ShowsAShareForEachSide()
    {
        var vote = new VoteStatus { Active = true, Yes = 3, No = 1, Voters = 8, Needed = 5 };
        VoteBanner.Part[] parts = VoteBanner.Segments(vote);
        Assert.Equal(8, parts.Length);
        Assert.Equal((3, 1), (parts.Count(p => p == VoteBanner.Part.Yes), parts.Count(p => p == VoteBanner.Part.No)));
        Assert.Equal(VoteBanner.Part.No, parts[^1]);
        Assert.Equal(0.625f, VoteBanner.Quorum(vote));
        Assert.Equal(2, VoteBanner.StillNeeded(vote));
        parts = VoteBanner.Segments(new VoteStatus { Active = true, Yes = 99, No = 1, Voters = 100, Needed = 51 });
        Assert.Equal((23, 1), (parts.Count(p => p == VoteBanner.Part.Yes), parts.Count(p => p == VoteBanner.Part.No)));
        Assert.Single(VoteBanner.Segments(VoteStatus.None));
    }

    // ================================================================================ the map vote

    private static MapVoteBallot Ballot(int maps, bool extras = true)
    {
        var choices = Enumerable.Range(0, maps).Select(i => new MapVoteChoice { Name = $"m{i}" }).ToList();
        if (extras) choices.AddRange([new() { Name = "m9", Kind = MapVoteKind.Again }, new() { Kind = MapVoteKind.Random }]);
        return new MapVoteBallot { Showing = true, Choices = choices };
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(3440, 1440)]
    [InlineData(1024, 768)]
    public void MapBoard_SixMapsStandTwoByThree_WithButtonsBelow(int width, int height)
    {
        MapVoteBallot ballot = Ballot(6);
        var board = new MapVoteBoard(ballot.Choices, width, height);
        Assert.Equal((2, 3), (board.Columns, board.Rows));
        Assert.Equal((6, 2), (board.Cards.Count, board.Buttons.Count));
        AssertInsideAndApart(board, ballot.Choices.Count, width, height);
        Assert.True(board.Place(6).Y >= board.Place(5).Bottom);
    }

    [Fact]
    public void MapBoard_AnyBallotFitsAnyWindow()
    {
        for (int maps = 1; maps <= MapVoteBallot.MaxChoices - 2; maps++)
            foreach ((int w, int h) in new[] { (640, 480), (1280, 720), (3440, 1440), (720, 1280) })
            {
                MapVoteBallot ballot = Ballot(maps);
                AssertInsideAndApart(new MapVoteBoard(ballot.Choices, w, h), maps + 2, w, h);
            }
    }

    private static void AssertInsideAndApart(MapVoteBoard board, int choices, float w, float h)
    {
        for (int i = 0; i < choices; i++)
        {
            BoardRect a = board.Place(i);
            Assert.True(a.W > 1f && a.H > 1f && a.X >= -0.5f && a.Y >= board.Heading.Bottom - 0.5f && a.Right <= w + 0.5f && a.Bottom <= h + 0.5f, $"choice {i} of {choices} at {a} in {w}x{h}");
            Assert.Equal(i, board.At(a.X + a.W * 0.5f, a.Y + a.H * 0.5f));
            for (int j = 0; j < i; j++)
            {
                BoardRect b = board.Place(j);
                Assert.True(a.X >= b.Right - 0.01f || b.X >= a.Right - 0.01f || a.Y >= b.Bottom - 0.01f || b.Y >= a.Bottom - 0.01f, $"{i} covers {j}");
            }
        }
    }

    [Fact]
    public void MapBoard_ArrowKeysSkipWhatIsOut()
    {
        MapVoteBallot ballot = Ballot(6);
        var choices = ballot.Choices.ToList();
        choices[3] = choices[3] with { State = MapVoteChoiceState.Removed };
        ballot = ballot with { Choices = choices };
        var board = new MapVoteBoard(ballot.Choices, 1280, 720);
        Assert.Equal(0, board.Move(ballot, -1, 0, 1));
        Assert.Equal(1, board.Move(ballot, 0, 1, 0));
        Assert.Equal(2, board.Move(ballot, 0, 0, 1));
        Assert.Equal(5, board.Move(ballot, 1, 0, 1));     // over the removed one
        Assert.Equal(2, board.Move(ballot, 2, 1, 0));     // nothing open beside it
        Assert.Equal(6, board.Move(ballot, 4, 0, 1));     // down to "again"
        Assert.Equal(7, board.Move(ballot, 6, 1, 0));
        Assert.Equal(-1, board.At(-5f, 10f));
    }

    [Fact]
    public void MapBoard_OnlyMapsCanBeBanned_AndNothingChosenWhenItIsNotYourTurn()
    {
        MapVoteBallot ban = Ballot(3) with { Phase = MapVotePhase.Ban };
        Assert.True(MapVoteBoard.Open(ban, 0));
        Assert.False(MapVoteBoard.Open(ban, 3));
        Assert.False(MapVoteBoard.Open(ban with { CanChoose = false }, 0));
        Assert.True(MapVoteBoard.Open(ban with { Phase = MapVotePhase.Vote }, 3));
        Assert.False(MapVoteBoard.Open(ban with { Phase = MapVotePhase.Decided }, 0));
        Assert.False(MapVoteBoard.Open(ban, 99));
    }

    [Fact]
    public void MapBoard_FillAndLeadFollowTheWeight()
    {
        MapVoteBallot ballot = new()
        {
            Showing = true, Style = MapVoteStyle.Weighted,
            Choices = [new() { Name = "a", Votes = 3, Weight = 1.5f }, new() { Name = "b", Votes = 2, Weight = 2f },
                new() { Name = "c", State = MapVoteChoiceState.Removed, Weight = 9f }, new() { Kind = MapVoteKind.Abstain, Votes = 5, Weight = 5f }],
        };
        Assert.Equal(1.5f / 3.5f, MapVoteBoard.Fill(ballot, 0), 4);
        Assert.Equal(new[] { false, true, false, false }, Enumerable.Range(0, 4).Select(i => MapVoteBoard.Leads(ballot, i)));
        Assert.Equal(0f, MapVoteBoard.Fill(ballot, 2));
        Assert.Equal(0f, MapVoteBoard.Fill(ballot with { Detail = false }, 0));
        Assert.False(MapVoteBoard.Leads(Ballot(2), 0));     // nobody has voted
        Assert.Equal(new[] { "1", "9", "0", "11" }, new[] { 0, 8, 9, 10 }.Select(MapVoteBoard.KeyOf));
    }

    [Fact]
    public void MapText_SaysWhatHappensNow()
    {
        static string Same(string s) => s;
        MapVoteBallot vote = Ballot(4) with { Voted = 3, Voters = 8, ReduceTime = 15f, ReduceCount = 2 };
        Assert.Equal("Vote for the next map", MapVoteText.Title(vote, "").Fill(Same));
        Assert.Equal("3 of 8 voted", MapVoteText.Turnout(vote).Fill(Same));
        Assert.Equal("Top 2 stay in 5 s", MapVoteText.Runoff(vote, 10f).Fill(Same));
        Assert.Equal("", MapVoteText.Runoff(vote, 15f).Fill(Same));
        Assert.Equal("Red bans a map", MapVoteText.Title(vote with { Phase = MapVotePhase.Ban, CanChoose = false }, "Red").Fill(Same));
        Assert.Equal("Ban a map", MapVoteText.Title(vote with { Phase = MapVotePhase.Ban }, "Red").Fill(Same));
        Assert.Equal("Next map", MapVoteText.Title(vote with { Phase = MapVotePhase.Decided }, "").Fill(Same));
        Assert.Contains("6 are left", MapVoteText.Rule(vote with { Phase = MapVotePhase.Final }).Fill(Same));
        Assert.Equal("%s and x", new MapVoteLine("%s and %s", "%s", "x").Fill(Same));
    }
}
