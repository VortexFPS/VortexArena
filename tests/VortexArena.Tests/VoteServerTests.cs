using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Common.Voting;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Voting as the server runs it: votes on aliases, votes from the menu, and the styles of the map vote.</summary>
[Collection("GlobalState")]
public class VoteServerTests
{
    private static GameWorld NewWorld(string mode = "dm")
    {
        // Without a place to spawn, a player who joins is put back to watching.
        var world = new GameWorld(new CollisionWorld(),
        [
            new EntityDict("worldspawn"),
            .. Enumerable.Range(0, 8).Select(i => new EntityDict("info_player_deathmatch", new Vector3(i * 256, 0, 64))),
        ]) { MapName = "boil" };
        world.Boot(mode);
        world.Rotation.AllowedMaps = () => ["boil", "dance", "stormkeep"];
        // The menu's own tests start with a match under way.
        for (int i = 0; i < 200 && world.Time < world.GameStartTime; i++) world.Frame(0.1f);
        return world;
    }

    // Someone who connects only watches until they join the match.
    private static Player Join(GameWorld world, string name)
    {
        Player player = world.Clients.ClientConnect(isBot: false, netName: name).Player;
        world.Clients.Join(player);
        return player;
    }

    private static void Pass(GameWorld world, float seconds)
    {
        float until = world.Time + seconds;
        while (world.Time < until) world.Frame(0.1f);
    }

    // ================================================================================== votes on aliases

    private static GameWorld WorldWithAliases()
    {
        GameWorld world = NewWorld();
        var config = new ConfigInterpreter(Api.Cvars, _ => null);
        config.ExecuteScript("""
            alias bots "minplayers 4; minplayers_per_team 2"
            alias nobots "minplayers 0; minplayers_per_team 0"
            alias rules "set test_rules ${1 ?}; restart"
            """);
        world.Commands.VoteInterpreter = config;
        Cvars.Set("minplayers", "1");
        Cvars.Set("minplayers_per_team", "1");
        return world;
    }

    [Theory]
    [InlineData("bots", 4, 2)]
    [InlineData("nobots", 0, 0)]
    public void PassedVote_ForAnAlias_RunsIt(string alias, int total, int perTeam)
    {
        GameWorld world = WorldWithAliases();
        Player solo = Join(world, "Solo");
        world.Commands.Execute($"vote call {alias}", isServerConsole: false, caller: solo);
        Assert.False(world.Voting.Active);     // the only voter: it passes at once
        Assert.Equal(total, Cvars.Int("minplayers"));
        Assert.Equal(perTeam, Cvars.Int("minplayers_per_team"));
    }

    [Fact]
    public void PassedVote_ForAnAlias_KeepsWhatWasAddedInOnePiece()
    {
        GameWorld world = WorldWithAliases();
        CommandContext refused = world.Commands.ExecuteVoted("bots x; minplayers 9");
        Assert.Contains("Syntax error", refused.Output);
        Assert.Equal(1, Cvars.Int("minplayers"));
        Assert.Contains("Syntax error", world.Commands.ExecuteVoted("bots $rcon_password").Output);
        Assert.Equal(1, Cvars.Int("minplayers"));
    }

    [Fact]
    public void PassedVote_ForACommandNobodyKnows_SaysSo() =>
        Assert.Contains("Unknown command", WorldWithAliases().Commands.ExecuteVoted("nosuchthing").Output);

    [Fact]
    public void AliasVote_StillHasToBeAllowed()
    {
        GameWorld world = WorldWithAliases();
        Player solo = Join(world, "Solo");
        world.Commands.Execute("vote call rules", isServerConsole: false, caller: solo);
        world.Commands.Execute("vote call bots;minplayers 9", isServerConsole: false, caller: solo);
        Assert.Equal(1, Cvars.Int("minplayers"));
        Assert.Equal("", Cvars.String("test_rules"));
    }

    [Theory]
    [InlineData("# {0}")]
    [InlineData("#{0}")]
    [InlineData("Guest")]
    public void PassedKickVote_RemovesThePlayer_AndNobodyElse(string form)
    {
        GameWorld world = NewWorld();
        Player hash = Join(world, "#1 fan");     // what "kick # <index>" used to find
        Player guest = Join(world, "Guest");
        (Player Who, string Why)? kicked = null;
        world.Commands.KickHandler = (who, why) => kicked = (who, why);
        world.Commands.ExecuteVoted("kick " + string.Format(form, guest.Index) + " being rude");
        Assert.Equal((guest, "being rude"), kicked);
        Assert.NotEqual(hash, kicked!.Value.Who);
    }

    [Fact]
    public void Defaults_MatchTheShippedConfig()
    {
        NewWorld();
        Assert.Equal(24f, Cvars.Float("sv_vote_timeout"));
        string commands = System.IO.File.ReadAllText(System.IO.Path.Combine(TestPaths.RepoRoot, "data", "core.pk3dir", "commands.cfg"));
        Assert.Contains("set sv_vote_timeout 24", commands);
        string votable = System.Text.RegularExpressions.Regex.Match(commands, "set sv_vote_commands \"([^\"]*)\"").Groups[1].Value;
        // Everything upstream lets players vote for, and votemode, which is this game's own.
        Assert.Equal(votable.Split(' ', StringSplitOptions.RemoveEmptyEntries).Append("votemode").Order(),
            Cvars.String("sv_vote_commands").Split(' ', StringSplitOptions.RemoveEmptyEntries).Order());
    }

    // ================================================================================ votes from the menu

    private sealed class Menu
    {
        public readonly GameWorld World;
        public readonly List<string> Problems = new();
        public readonly List<string> Ran = new();

        public Menu(string? json = null, string mode = "dm", int players = 1)
        {
            World = NewWorld(mode);
            World.VoteMenu.Report = Problems.Add;
            World.VoteMenu.ReadFile = name => name == "vote_menu.json" ? json : null;
            World.Voting.VotePassed = Ran.Add;
            Cvars.Set("sv_vote_wait", "120");
            for (int i = 0; i < players; i++) Join(World, $"Player{i}");
            World.VoteMenu.Reload();
        }

        public Player this[int i] => World.Clients.Players[i];
        public VoteMenu Shown => World.VoteMenu.Menu!;
        public string? Call(string tile, string value = "", int player = 0) => World.VoteMenu.Call(this[player], new VoteMenuCall(Shown.Revision, tile, value), out _);

        public VoteTileState State(string tile, int player = 0) =>
            World.VoteMenu.StateFor(this[player])!.Tiles[Shown.AllTiles.ToList().FindIndex(t => t.Id == tile)];
    }

    private static string File(string tile, string rest = "") => $$"""{"sections":[{"id":"own","label":"Own","tiles":[{{tile}}]}]{{rest}}}""";

    [Fact]
    public void Menu_WithNothingSet_OffersTheVotableCommands()
    {
        var menu = new Menu();
        Assert.Empty(menu.Problems);
        foreach (string id in new[] { "gotomap", "nextmap", "restart", "endmatch", "kick", "bots", "nobots", "mode_ctf" })
            Assert.NotNull(menu.Shown.Tile(id));
        Assert.Null(menu.Shown.Tile("shuffleteams"));      // no teams in this match
        Assert.NotNull(new Menu(mode: "tdm").Shown.Tile("shuffleteams"));
        Assert.Equal(new[] { "boil", "dance", "stormkeep" }, menu.Shown.Maps);
        Assert.All(menu.Shown.Modes, m => Assert.False(GameTypes.IsHidden(m.Id)));
        Cvars.Set("sv_vote_menu", "0");
        menu.World.VoteMenu.Refresh();
        Assert.Null(menu.World.VoteMenu.Menu);
        Assert.Null(menu.World.VoteMenu.StateFor(menu[0]));
    }

    [Fact]
    public void Menu_FollowsItsSettings_AndRefusesAChoiceFromTheOldOne()
    {
        var menu = new Menu();
        int old = menu.Shown.Revision;
        menu.World.VoteMenu.Refresh();
        Assert.Equal(old, menu.Shown.Revision);      // nothing changed, so nothing is sent again
        Cvars.Set("sv_vote_commands", "endmatch");
        string? told = menu.World.VoteMenu.Call(menu[0], new VoteMenuCall(old, "restart", ""), out bool changed);
        Assert.True(changed);
        Assert.Contains("The vote menu changed, try again", told);
        Assert.NotEqual(old, menu.Shown.Revision);
        Assert.Null(menu.Shown.Tile("restart"));
        menu.World.VoteMenu.Call(menu[0], new VoteMenuCall(menu.Shown.Revision, "restart", ""), out changed);
        Assert.True(changed);     // no such tile
        Assert.Empty(menu.Ran);
    }

    [Fact]
    public void Menu_DamagedFile_LeavesTheBuiltInMenu()
    {
        var menu = new Menu("{ this is not json");
        Assert.NotNull(menu.Shown.Tile("restart"));
        Assert.Contains(menu.Problems, p => p.Contains("not valid JSON"));
        Assert.Contains(menu.Problems, p => p.Contains("built-in menu"));
        Assert.Null(menu.Call("restart"));

        var outside = new Menu();
        Cvars.Set("sv_vote_menu_file", "../server.cfg");
        outside.World.VoteMenu.ReadFile = _ => throw new InvalidOperationException("must not be read");
        outside.World.VoteMenu.Refresh();
        Assert.Contains("own folder", Assert.Single(outside.Problems));

        var unreadable = new Menu();
        unreadable.World.VoteMenu.ReadFile = _ => throw new System.IO.IOException("locked");
        unreadable.World.VoteMenu.Reload();
        Assert.NotNull(unreadable.Shown.Tile("restart"));
    }

    [Fact]
    public void PassedVote_MayLoadAConfigOrSetACvar()
    {
        GameWorld world = NewWorld();
        var config = new ConfigInterpreter(Api.Cvars, name => name == "low.cfg" ? "set test_low 1" : null);
        config.ExecuteScript("""alias lowgrav "exec low.cfg" """);
        world.Commands.VoteInterpreter = config;
        world.Commands.ExecuteVoted("exec low.cfg");
        Assert.Equal("1", Cvars.String("test_low"));
        Cvars.Set("test_low", "0");
        world.Commands.ExecuteVoted("lowgrav");
        Assert.Equal("1", Cvars.String("test_low"));
        Assert.Contains("Syntax error", world.Commands.ExecuteVoted("exec low.cfg; set test_low 9").Output);
        Assert.Equal("1", Cvars.String("test_low"));
        world.Commands.ExecuteVoted("sv_gravity 400");
        Assert.Equal("400", Cvars.String("sv_gravity"));
        world.Commands.ExecuteVoted("sv_gravity 100; test_low 7");
        Assert.Equal(("400", "1"), (Cvars.String("sv_gravity"), Cvars.String("test_low")));
    }

    [Fact]
    public void Menu_TheExampleOfTheGuide_Works()
    {
        string guide = System.IO.File.ReadAllText(System.IO.Path.Combine(TestPaths.RepoRoot, "docs", "DEDICATED-SERVER.md"));
        int start = guide.IndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        string example = guide[start..guide.IndexOf("```", start, StringComparison.Ordinal)];

        var menu = new Menu(example, players: 2);
        Assert.Empty(menu.Problems);
        Assert.Equal("Friday night votes", menu.Shown.Title);
        Assert.Equal("fun", menu.Shown.Sections[0].Id);
        Assert.DoesNotContain(menu.Shown.Sections, s => s.Id == "modes");
        Assert.True(menu.Shown.Tile("endmatch")!.Confirm);
        Assert.Null(menu.Call("lowgrav"));
        menu.World.Commands.Execute("vote yes", isServerConsole: false, caller: menu[1]);
        Assert.Equal(new[] { "sv_gravity 400" }, menu.Ran);
        Assert.Contains("steps of 10", menu.Call("frags", "15", player: 1));
        Assert.Null(menu.Call("frags", "20", player: 1));
    }

    [Fact]
    public void Menu_FileTile_RunsItsExactCommand_WithoutAllowingItElsewhere()
    {
        var menu = new Menu(File("""{"id":"low","label":"^1Low gravity","command":"exec low.cfg"}"""));
        Assert.Null(menu.Call("low"));
        Assert.Equal(new[] { "exec low.cfg" }, menu.Ran);
        menu.World.Commands.Execute("vote call exec low.cfg", isServerConsole: false, caller: menu[0]);
        Assert.Single(menu.Ran);
        Assert.False(menu.World.Voting.Active);
    }

    [Fact]
    public void Menu_BuiltInTile_NeedsItsCommandOnTheList()
    {
        // The setting changes between the picture and the click, within the second before the menu looks again.
        var menu = new Menu();
        VoteMenu shown = menu.Shown;
        Cvars.Set("sv_vote_commands", "endmatch");
        Assert.Contains("not acceptable", menu.World.Voting.CallFromMenu(menu[0], shown.Tile("restart")!.Command, "x", null, Cvars.String("sv_vote_commands")));
        Assert.Empty(menu.Ran);
    }

    [Theory]
    [InlineData("gotomap", "dance;quit")]
    [InlineData("gotomap", "nowhere")]
    [InlineData("gotomap", "")]
    [InlineData("restart", "now")]
    [InlineData("kick", "Player1")]
    [InlineData("kick", "999")]
    [InlineData("kick", "-1 ; quit")]
    [InlineData("mode", "ctf; quit")]
    [InlineData("mode", "nosuchmode")]
    [InlineData("team", "purple")]
    [InlineData("speed", "2.25")]
    [InlineData("speed", "9")]
    [InlineData("speed", "NaN")]
    [InlineData("speed", "1e0")]
    [InlineData("speed", "2; quit")]
    public void Menu_RefusesAValueTheTileDoesNotOffer(string tile, string value)
    {
        var menu = new Menu(File("""
            {"id":"mode","label":"M","command":"votemode","input":"mode"}, {"id":"team","label":"T","command":"lockteam","input":"team"},
            {"id":"speed","label":"S","command":"speed","input":"number","min":1,"max":3,"step":0.5}
            """), "tdm", players: 2);
        Assert.StartsWith("^1", menu.Call(tile, value));
        Assert.False(menu.World.Voting.Active);
        Assert.Empty(menu.Ran);
    }

    [Fact]
    public void Menu_WritesEveryValueTheServersWay()
    {
        var menu = new Menu(File("""
            {"id":"mode","label":"M","command":"votemode","input":"mode"}, {"id":"team","label":"T","command":"lockteam","input":"team"},
            {"id":"speed","label":"S","command":"speed","input":"number","min":1,"max":3,"step":0.5}
            """), "tdm");
        menu.World.VoteMenu.PlayerById = id => id == 12 ? menu[0] : null;
        foreach ((string tile, string value, string ran) in new[]
        {
            ("gotomap", "DANCE", "gotomap dance"), ("mode", "CTF", "votemode ctf"), ("team", "Red", "lockteam red"),
            ("speed", "2.50", "speed 2.5"), ("mode_dm", "", "votemode dm"), ("kick", "12", $"kick # {menu[0].Index} No reason provided"),
        })
        {
            Assert.Null(menu.Call(tile, value));
            Assert.Equal(ran, menu.Ran[^1]);
        }
    }

    [Fact]
    public void Menu_Pass_SetsTheShareOfVotersNeeded()
    {
        const string tile = """{"id":"hard","label":"Hard","command":"hard","pass":0.75}, {"id":"easy","label":"Easy","command":"easy"}""";
        var menu = new Menu(File(tile), players: 4);
        Assert.Null(menu.Call("hard"));
        Assert.Equal(4, menu.World.Voting.NeededOverall);     // more than 3 of 4
        VoteStatus status = menu.World.Voting.StatusFor(menu[1], p => 1);
        Assert.Equal((true, "Player0", 1, 0, 4, 4, 0, false), (status.Active, status.Caller, status.Yes, status.No, status.Needed, status.Voters, status.Own, status.CanStop));
        Assert.Contains("Hard", status.Label);
        Assert.Equal(24f, status.EndTime - status.ServerTime);
        for (int i = 1; i < 4; i++)
        {
            Assert.Empty(menu.Ran);
            menu.World.Commands.Execute("vote yes", isServerConsole: false, caller: menu[i]);
        }
        Assert.Equal(new[] { "hard" }, menu.Ran);

        menu = new Menu(File(tile), players: 4);
        Assert.Null(menu.Call("easy"));
        Assert.Equal(3, menu.World.Voting.NeededOverall);     // the server's own majority
    }

    [Fact]
    public void Menu_Wait_HoldsForEveryone_UntilItIsOver()
    {
        var menu = new Menu(File("""{"id":"slow","label":"Slow","command":"slow","wait":30}"""), players: 2);
        Assert.Null(menu.Call("slow"));
        menu.World.Commands.Execute("vote yes", isServerConsole: false, caller: menu[1]);
        Assert.Single(menu.Ran);
        Assert.Equal(VoteTileStatus.Waiting, menu.State("slow", 1).Status);
        Assert.Contains("again in", menu.Call("slow", player: 1));
        Assert.Equal(VoteTileStatus.Ready, menu.State("restart", 1).Status);
        Pass(menu.World, 30.2f);
        Assert.Equal(VoteTileStatus.Ready, menu.State("slow", 1).Status);
        Assert.Null(menu.Call("slow", player: 1));
    }

    [Fact]
    public void Menu_Who_KeepsOutThoseItIsNotFor()
    {
        var menu = new Menu(File("""{"id":"m","label":"M","command":"m","who":"masters"}, {"id":"p","label":"P","command":"p","who":"players"}"""), players: 2);
        Assert.Contains("masters", menu.Call("m"));
        Assert.Equal(VoteTileStatus.NotAllowed, menu.State("m").Status);
        menu.World.Clients.PutObserverInServer(menu[1]);
        Assert.Contains("Only players", menu.Call("p", player: 1));
        Assert.Empty(menu.Ran);
        Assert.Null(menu.Call("p"));     // the other one is playing

        menu = new Menu(File("""{"id":"m","label":"M","command":"m","who":"masters"}"""));
        Cvars.Set("sv_vote_master", "1");
        Cvars.Set("sv_vote_master_password", "word");
        menu.World.Commands.Execute("vote master login word", isServerConsole: false, caller: menu[0]);
        menu.World.VoteMenu.Refresh();
        Assert.Null(menu.Call("m"));
    }

    [Fact]
    public void Menu_MinPlayersAndModes_LeaveTheTileOut()
    {
        const string tile = """{"id":"big","label":"Big","command":"big","min_players":2}, {"id":"flag","label":"Flag","command":"flag","modes":["ctf"]}""";
        var menu = new Menu(File(tile));
        Assert.Equal(VoteTileStatus.Hidden, menu.State("big").Status);
        Assert.NotNull(menu.Call("big"));
        Assert.Null(menu.Shown.Tile("flag"));
        Join(menu.World, "Second");
        Assert.Equal(VoteTileStatus.Ready, menu.State("big").Status);
        Assert.NotNull(new Menu(File(tile), "ctf").Shown.Tile("flag"));
    }

    [Fact]
    public void Menu_PassesTheSameGatesAsTheCommand()
    {
        var menu = new Menu(players: 3);
        Assert.Null(menu.Call("restart"));
        Assert.Contains("already a vote", menu.Call("endmatch", player: 1));
        Assert.Equal(VoteTileStatus.NotAllowed, menu.World.VoteMenu.StateFor(menu[1])!.Caller.Status);
        menu.World.Commands.Execute("vote no", isServerConsole: false, caller: menu[1]);
        menu.World.Commands.Execute("vote no", isServerConsole: false, caller: menu[2]);
        Assert.False(menu.World.Voting.Active);
        Assert.Contains("have to wait", menu.Call("endmatch"));     // their vote just failed
        VoteTileState caller = menu.World.VoteMenu.StateFor(menu[0])!.Caller;
        Assert.Equal(VoteTileStatus.Waiting, caller.Status);
        Assert.True(caller.Until > menu.World.Time);
        Cvars.Set("sv_vote_call", "0");
        Assert.Contains("not allowed", menu.Call("endmatch", player: 1));
        Assert.Empty(menu.Ran);
    }

    [Fact]
    public void VoteStatus_NamesTheVotersOnlyWhenTheServerShowsThem()
    {
        var menu = new Menu(players: 3);
        Assert.Null(menu.Call("restart"));
        int Id(Player p) => 100 + menu.World.Clients.Players.ToList().IndexOf(p);
        Assert.Empty(menu.World.Voting.StatusFor(menu[0], Id).VoterList);
        Cvars.Set("sv_vote_show_voters", "1");
        VoteStatus status = menu.World.Voting.StatusFor(menu[0], Id);
        Assert.Equal(new VoteVoter(100, 1), Assert.Single(status.VoterList));
        Assert.True(status.Own == 1 && status.CanStop);
        Assert.Same(VoteStatus.None, new VoteController().StatusFor(menu[0], Id));
    }

    // ====================================================================================== the map vote

    private static MapVoting Start(GameWorld world, MapVoteOptions options, int voters = 4, float seconds = 30f, params string[] maps)
    {
        Cvars.Set("g_maplist_votable", "9");
        Cvars.Set("g_maplist_votable_abstain", "0");
        Cvars.Set("g_maplist_votable_reduce_time", "5");
        Cvars.Set("g_maplist_votable_reduce_count", "2");
        var vote = new MapVoting(seed: 7);
        vote.Start(maps.Length > 0 ? maps : ["m0", "m1", "m2", "m3"], voters, seconds, null, options);
        Assert.True(vote.Running);
        return vote;
    }

    private static void Run(GameWorld world, MapVoting vote, float seconds)
    {
        float until = world.Time + seconds;
        while (world.Time < until && vote.Running) { world.Frame(0.1f); vote.Tick(); }
    }

    [Fact]
    public void MapVote_Runoff_KeepsTheBestTwo_AndTheExtraChoices()
    {
        GameWorld world = NewWorld();
        MapVoting vote = Start(world, new MapVoteOptions { Again = "boil", Random = () => ("m9", "") });
        Assert.Equal(MapVoteKind.Again, vote.Candidates[4].Kind);
        Assert.Equal(MapVoteKind.Random, vote.Candidates[5].Kind);
        vote.CastVote("a", 1);
        vote.CastVote("b", 3);
        Run(world, vote, 6f);
        Assert.Equal(MapVotePhase.Final, vote.Phase);
        Assert.Equal(new[] { 1, 3, 4, 5 }, Enumerable.Range(0, 6).Where(i => vote.Candidates[i].Available));
        Assert.Equal(MapVoteChoiceState.Removed, vote.Candidates[0].State);
        Assert.False(vote.CastVote("c", 0));
        vote.CastVote("c", 3);
        vote.CastVote("d", 3);
        Run(world, vote, 1f);
        Assert.Equal(("m3", 3, MapVotePhase.Decided), (vote.WinningMap, vote.WinnerIndex, vote.Phase));
    }

    [Fact]
    public void MapVote_Plurality_HasOneRound()
    {
        GameWorld world = NewWorld();
        MapVoting vote = Start(world, new MapVoteOptions { Style = MapVoteStyle.Plurality }, voters: 6);
        Assert.Equal(0f, vote.ReduceTime);
        vote.CastVote("a", 1);
        vote.CastVote("b", 1);
        vote.CastVote("c", 2);
        Run(world, vote, 10f);
        Assert.Equal(MapVotePhase.Vote, vote.Phase);
        Assert.All(vote.Candidates, c => Assert.True(c.Available));
        Run(world, vote, 25f);     // time is up
        Assert.Equal("m1", vote.WinningMap);
    }

    [Fact]
    public void MapVote_Weighted_CountsWhatAVoteIsWorth()
    {
        GameWorld world = NewWorld();
        static float Weight(object voter) => ((string)voter)[0] == 'p' ? 1f : 0.25f;
        string[] all = ["p1", "p2", "s1", "s2", "s3"];
        var options = new MapVoteOptions { Style = MapVoteStyle.Weighted, WeightOf = Weight, TotalWeight = () => all.Sum(Weight) };
        MapVoting vote = Start(world, options, voters: 5);
        foreach (string spectator in all[2..]) vote.CastVote(spectator, 0);     // three votes, worth 0.75
        Run(world, vote, 1f);
        Assert.True(vote.Running);      // as plain votes, three of five would have decided it
        vote.CastVote("p1", 2);
        Assert.Equal((3, 0.75f), (vote.Candidates[0].Votes, vote.Candidates[0].Weight));
        Assert.Equal((1, 1f), (vote.Candidates[2].Votes, vote.Candidates[2].Weight));
        vote.Abstain("p2");
        Run(world, vote, 1f);
        Assert.Equal("m2", vote.WinningMap);
    }

    private static MapVoteOptions Veto(int bans = 1) => new()
    {
        Style = MapVoteStyle.Veto, Teams = [5, 14], Bans = bans, BanSeconds = 10f, Again = "boil",
        TeamOf = v => ((string)v)[0] == 'r' ? 5 : ((string)v)[0] == 'b' ? 14 : 0, TeamSize = team => team == 5 ? 2 : 1,
    };

    [Fact]
    public void MapVote_Veto_TeamsBanInTurn_ThenEveryoneVotes()
    {
        GameWorld world = NewWorld();
        MapVoting vote = Start(world, Veto());
        Assert.Equal((MapVotePhase.Ban, 5, 2), (vote.Phase, vote.BanTeam, vote.CanChooseCount));
        Assert.False(vote.CastVote("b1", 0));      // not their turn
        Assert.False(vote.CastVote("s1", 0));      // a spectator has none
        Assert.False(vote.CastVote("r1", 4));      // "again" is not a map to ban
        vote.CastVote("r1", 2);
        Run(world, vote, 1f);
        Assert.Equal(5, vote.BanTeam);             // r2 has not chosen
        vote.CastVote("r2", 2);
        Run(world, vote, 1f);
        Assert.Equal(MapVoteChoiceState.Banned, vote.Candidates[2].State);
        Assert.Equal(14, vote.BanTeam);
        Assert.False(vote.CastVote("b1", 2));
        Run(world, vote, 11f);                     // they let their turn pass
        Assert.Equal((MapVotePhase.Vote, 0), (vote.Phase, vote.BanTeam));
        Assert.Equal(1, vote.Candidates.Count(c => c.Banned));
        Assert.Equal(0, vote.BallotsCast);
        foreach (string voter in new[] { "s1", "b1", "r1" }) Assert.True(vote.CastVote(voter, 0));
        Run(world, vote, 1f);
        Assert.Equal("m0", vote.WinningMap);
    }

    [Fact]
    public void MapVote_Veto_ASplitTeamBansNothing_AndTwoMapsAreLeft()
    {
        GameWorld world = NewWorld();
        MapVoting vote = Start(world, Veto(bans: 5), maps: ["m0", "m1", "m2"]);
        vote.CastVote("r1", 0);
        vote.CastVote("r2", 1);
        Run(world, vote, 1f);
        Assert.Equal((14, 0), (vote.BanTeam, vote.Candidates.Count(c => c.Banned)));
        vote.CastVote("b1", 1);
        Run(world, vote, 1f);
        Assert.Equal(MapVotePhase.Vote, vote.Phase);
        Assert.Equal(2, vote.Candidates.Count(c => c.Kind == MapVoteKind.Map && c.Available));
    }

    [Fact]
    public void MapVote_Veto_WithoutTwoTeams_IsARunoff() =>
        Assert.Equal(MapVoteStyle.Runoff, Start(NewWorld(), new MapVoteOptions { Style = MapVoteStyle.Veto, Teams = [5, 14], TeamSize = t => t == 5 ? 3 : 0 }).Style);

    private static (GameWorld World, List<Player> Players) EndOfMatch(string mode, int players, params (string Cvar, string Value)[] settings)
    {
        GameWorld world = NewWorld(mode);
        Cvars.Set("g_maplist", "boil dance stormkeep");
        Cvars.Set("g_maplist_shuffle", "0");
        Cvars.Set("g_maplist_votable", "6");
        Cvars.Set("g_maplist_votable_timeout", "30");
        Cvars.Set("g_maplist_mostrecent", "");
        Cvars.Set("sv_mapchange_delay", "0");
        foreach ((string cvar, string value) in settings) Cvars.Set(cvar, value);
        List<Player> joined = Enumerable.Range(0, players).Select(i => Join(world, $"P{i}")).ToList();
        world.EndMatch();
        world.Intermission.RequestExit();
        for (int i = 0; i < 20 && !world.MapVote.Running; i++) world.Frame(0.1f);
        Assert.True(world.MapVote.Running);
        return (world, joined);
    }

    private static int Choice(MapVoteBallot ballot, Func<MapVoteChoice, bool> which) => ballot.Choices.ToList().FindIndex(c => which(c));

    [Fact]
    public void World_AgainPlaysTheSameMap()
    {
        (GameWorld world, List<Player> players) = EndOfMatch("dm", 1);
        string? next = null;
        world.Commands.ChangeLevelHandler = m => next = m;
        MapVoteBallot ballot = world.MapVoteFor(players[0], p => 9);
        Assert.Equal((true, MapVoteStyle.Runoff, -1), (ballot.Showing, ballot.Style, ballot.Own));
        int again = Choice(ballot, c => c.Kind == MapVoteKind.Again);
        Assert.Equal(("boil", "dm"), (ballot.Choices[again].Name, ballot.Choices[again].Mode));
        Assert.Equal(-1, Choice(ballot, c => c.Kind == MapVoteKind.Map && c.Name == "boil"));     // not on the ballot twice
        world.Commands.Execute($"impulse {again + 1}", isServerConsole: false, caller: players[0]);
        ballot = world.MapVoteFor(players[0], p => 9);
        Assert.Equal((again, 1), (ballot.Own, ballot.Voted));
        Assert.Equal(new[] { 9 }, ballot.Choices[again].Voters);
        Cvars.Set("sv_mapvote_show_voters", "0");
        Assert.Empty(world.MapVoteFor(players[0], p => 9).Choices[again].Voters);
        Pass(world, 3f);
        Assert.Equal("boil", next);
    }

    [Fact]
    public void World_RandomDrawsAnotherMap_AndShowsWhichItWas()
    {
        (GameWorld world, List<Player> players) = EndOfMatch("dm", 1);
        string? next = null;
        world.Commands.ChangeLevelHandler = m => next = m;
        int random = Choice(world.MapVoteFor(players[0], null), c => c.Kind == MapVoteKind.Random);
        Assert.Equal("", world.MapVoteFor(players[0], null).Choices[random].Name);
        world.Commands.Execute($"impulse {random + 1}", isServerConsole: false, caller: players[0]);
        for (int i = 0; i < 20 && world.MapVote.Running; i++) world.Frame(0.1f);
        MapVoteBallot ballot = world.MapVoteFor(players[0], null);
        Assert.Equal((MapVotePhase.Decided, random), (ballot.Phase, ballot.Winner));
        Assert.Contains(ballot.Choices[random].Name, new[] { "dance", "stormkeep" });
        Pass(world, 2f);
        Assert.Equal(ballot.Choices[random].Name, next);
    }

    [Fact]
    public void World_ExtraChoicesCanBeSwitchedOff()
    {
        (GameWorld world, List<Player> players) = EndOfMatch("dm", 1, ("sv_mapvote_again", "0"), ("sv_mapvote_random", "0"));
        Assert.All(world.MapVoteFor(players[0], null).Choices, c => Assert.Equal(MapVoteKind.Map, c.Kind));
    }

    [Fact]
    public void World_PairsPlayTheMapInItsMode()
    {
        (GameWorld world, List<Player> players) = EndOfMatch("dm", 1, ("sv_mapvote_pairs", "dance:ctf dance:tdm stormkeep:nosuchmode broken :x boil:dm"));
        string? next = null;
        world.Commands.ChangeLevelHandler = m => next = m;
        MapVoteBallot ballot = world.MapVoteFor(players[0], null);
        Assert.Equal(new[] { ("dance", "ctf"), ("dance", "tdm"), ("boil", "dm") }, ballot.Choices.Where(c => c.Kind == MapVoteKind.Map).Select(c => (c.Name, c.Mode)));
        world.Commands.Execute("impulse 2", isServerConsole: false, caller: players[0]);
        Pass(world, 3f);
        Assert.Equal(("dance", "tdm"), (next, Cvars.String("gametype")));
    }

    [Fact]
    public void World_Weighted_TakesItsWeightsFromTheSettings()
    {
        (GameWorld world, List<Player> players) = EndOfMatch("dm", 3, ("sv_mapvote_style", "weighted"), ("sv_mapvote_weight_players", "2"), ("sv_mapvote_weight_spectators", "0.5"));
        world.Clients.PutObserverInServer(players[2]);
        world.Commands.Execute("impulse 1", isServerConsole: false, caller: players[0]);
        world.Commands.Execute("impulse 2", isServerConsole: false, caller: players[2]);
        MapVoteBallot ballot = world.MapVoteFor(players[0], null);
        Assert.Equal((1, 2f, 1, 0.5f), (ballot.Choices[0].Votes, ballot.Choices[0].Weight, ballot.Choices[1].Votes, ballot.Choices[1].Weight));
    }

    [Fact]
    public void World_Veto_GivesATeamItsTurn()
    {
        (GameWorld world, List<Player> players) = EndOfMatch("tdm", 2, ("sv_mapvote_style", "veto"), ("sv_mapvote_veto_time", "3"), ("g_maplist", "boil dance stormkeep m3 m4"));
        Assert.NotEqual(players[0].Team, players[1].Team);
        MapVoteBallot first = world.MapVoteFor(players[0], null), second = world.MapVoteFor(players[1], null);
        Assert.Equal((MapVotePhase.Ban, 1), (first.Phase, first.Voters));
        Assert.NotEqual(first.CanChoose, second.CanChoose);
        Player banning = first.CanChoose ? players[0] : players[1];
        Assert.Equal((int)banning.Team, first.Turn);
        world.Commands.Execute("impulse 1", isServerConsole: false, caller: banning);
        Pass(world, 1f);
        Assert.Equal(MapVoteChoiceState.Banned, world.MapVoteFor(players[0], null).Choices[0].State);
        Assert.NotEqual(first.Turn, world.MapVoteFor(players[0], null).Turn);
    }

    [Fact]
    public void VoteMode_EndsTheMatchAndPlaysTheModeOnAMapThatHasIt()
    {
        GameWorld world = NewWorld();
        Cvars.Set("g_maplist", "boil dance stormkeep");
        Cvars.Set("sv_mapchange_delay", "0");
        world.MapSupportsMode = (map, mode) => mode != "ctf" || map == "stormkeep";
        world.Rotation.MapSupportsGametype = m => world.MapSupportsMode(m, world.CatalogGametype);
        Join(world, "Solo");
        Assert.Contains("does not support", world.Commands.Execute("votemode ctf dance", isServerConsole: true).Output);
        Assert.Contains("not available", world.Commands.Execute("votemode nosuchmode", isServerConsole: true).Output);
        Assert.Equal("dm", world.CatalogGametype);
        Assert.Contains("ctf on stormkeep", world.Commands.Execute("votemode ctf", isServerConsole: true).Output);
        Assert.Equal(("ctf", "stormkeep"), (Cvars.String("gametype"), world.QueuedNextMap));
    }
}
