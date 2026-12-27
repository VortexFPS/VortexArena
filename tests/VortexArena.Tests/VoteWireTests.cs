using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VortexArena.Common.Voting;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The bodies of the vote messages: what is written is read back, and what is damaged is refused.</summary>
public class VoteWireTests
{
    private delegate T? Reader<T>(ref BitReader reader);

    private static byte[] Bytes(Action<BitWriter> write)
    {
        var writer = new BitWriter();
        write(writer);
        return writer.ToArray();
    }

    private static T? Read<T>(byte[] bytes, Reader<T> read, bool all = true)
    {
        var reader = new BitReader(bytes);
        T? value = read(ref reader);
        if (all) Assert.Equal((false, 0), (reader.BadRead, reader.Remaining));
        return value;
    }

    private static VoteMenu? ReadMenu(ref BitReader reader) => VoteMenuWire.TryRead(ref reader, out VoteMenu? menu) ? menu : null;

    // A message cut short anywhere must be refused, never half believed.
    private static void AssertEveryCutIsRefused<T>(byte[] bytes, Reader<T> read) where T : class
    {
        for (int n = 0; n < bytes.Length; n++) Assert.True(Read(bytes[..n], read, all: false) is null, $"accepted {n} of {bytes.Length} bytes");
    }

    private static readonly VoteStatus Running = new()
    {
        Active = true, Caller = "Åsa ^1😀", Label = "^1gotomap dance", Yes = 3, No = 1, Abstained = 2, Needed = 5, Voters = 9,
        ServerTime = 100.5f, EndTime = 124.5f, Duration = 24f, Own = -2, CanStop = true,
        VoterList = [new(4, 1), new(7, -1), new(65000, -2)],
    };

    [Fact]
    public void VoteStatus_ComesBackWhole()
    {
        byte[] bytes = Bytes(w => VoteStatusWire.Write(w, Running));
        VoteStatus read = Read<VoteStatus>(bytes, VoteStatusWire.Read)!;
        Assert.True(read.SameAs(Running));
        Assert.Equal(Running.ServerTime, read.ServerTime);
        Assert.Equal(Running.VoterList, read.VoterList);
        AssertEveryCutIsRefused<VoteStatus>(bytes, VoteStatusWire.Read);
        Assert.False(Read<VoteStatus>(Bytes(w => VoteStatusWire.Write(w, VoteStatus.None)), VoteStatusWire.Read)!.Active);
    }

    [Fact]
    public void VoteStatus_WithAnImpossibleValue_IsRefused()
    {
        Assert.Null(Read<VoteStatus>(Bytes(w => VoteStatusWire.Write(w, Running with { Own = 5 })), VoteStatusWire.Read));
        Assert.Null(Read<VoteStatus>(Bytes(w => VoteStatusWire.Write(w, Running with { EndTime = float.NaN })), VoteStatusWire.Read));
    }

    [Fact]
    public void VoteStatus_SameAs_IgnoresOnlyTheClock()
    {
        Assert.True(Running.SameAs(Running with { ServerTime = 1f }));
        Assert.False(Running.SameAs(Running with { Yes = 4 }));
        Assert.False(Running.SameAs(Running with { VoterList = [new(4, 1), new(7, 1), new(65000, -2)] }));
        Assert.False(Running.SameAs(null));
    }

    private static VoteMenu FullMenu() => VoteMenuBuilder.Build(new VoteMenuSettings
    {
        Commands = ["gotomap", "kick", "fraglimit", "votemode"], Maps = ["dance", "stormkeep"], Title = "Votes",
        Modes = [new("dm", "Deathmatch", "Frag them all", "mode_dm")],
        Presets = [("secret", "Low gravity|map|exec topsecret.cfg")],
        File = VoteMenuFile.Parse("""{"sections":[{"id":"x","label":"X","tiles":[{"id":"m","label":"M","command":"votemode","input":"mode","confirm":true,"pin":true}]}]}""", new List<string>()),
    }, 77, new List<string>());

    [Fact]
    public void VoteMenu_ComesBackWithoutItsCommands()
    {
        VoteMenu menu = FullMenu();
        byte[] bytes = Bytes(w => VoteMenuWire.Write(w, menu));
        VoteMenu read = Read<VoteMenu>(bytes, ReadMenu)!;

        Assert.Equal((77, "Votes"), (read.Revision, read.Title));
        Assert.Equal(menu.Sections.Select(s => (s.Id, s.Label, s.Tiles.Count)), read.Sections.Select(s => (s.Id, s.Label, s.Tiles.Count)));
        foreach ((VoteTile sent, VoteTile got) in menu.AllTiles.Zip(read.AllTiles))
        {
            Assert.Equal((sent.Id, sent.Label, sent.Text, sent.Icon, sent.Input, sent.Confirm, sent.Pin), (got.Id, got.Label, got.Text, got.Icon, got.Input, got.Confirm, got.Pin));
            Assert.Equal((sent.Min, sent.Max, sent.Step), (got.Min, got.Max, got.Step));
            Assert.Equal("", got.Command);
        }
        Assert.Equal(menu.Maps, read.Maps);
        Assert.Equal(menu.Modes, read.Modes);
        Assert.DoesNotContain("topsecret", System.Text.Encoding.UTF8.GetString(bytes));
        AssertEveryCutIsRefused<VoteMenu>(bytes, ReadMenu);
    }

    [Fact]
    public void VoteMenu_NoneIsNotTheSameAsDamaged()
    {
        var reader = new BitReader(Bytes(w => VoteMenuWire.Write(w, null)));
        Assert.True(VoteMenuWire.TryRead(ref reader, out VoteMenu? menu));
        Assert.Null(menu);
        var damaged = new BitReader([]);
        Assert.False(VoteMenuWire.TryRead(ref damaged, out _));
    }

    [Fact]
    public void VoteMenu_OfAHostileServer_IsCleanedOrRefused()
    {
        VoteMenu With(VoteTile tile) => new(1, "^1T\u202E", [new VoteSection("s", "^2S\n", 0, [tile])]);
        VoteMenu read = Read<VoteMenu>(Bytes(w => VoteMenuWire.Write(w, With(new VoteTile { Id = "a", Label = "^1Red\u0007" }))), ReadMenu)!;
        Assert.Equal(("T", "S", "Red"), (read.Title, read.Sections[0].Label, read.Sections[0].Tiles[0].Label));

        foreach (VoteTile bad in new[]
        {
            new VoteTile { Id = "../a", Label = "A" }, new VoteTile { Id = "a", Label = "A", Input = (VoteInput)9 },
            new VoteTile { Id = "a", Label = "A", Input = VoteInput.Number, Step = 0f },
            new VoteTile { Id = "a", Label = "A", Input = VoteInput.Number, Max = float.PositiveInfinity },
            new VoteTile { Id = "a", Label = "A", Input = VoteInput.Number, Min = 5f, Max = 1f },
        })
            Assert.Null(Read<VoteMenu>(Bytes(w => VoteMenuWire.Write(w, With(bad))), ReadMenu, all: false));

        var many = new VoteMenu(1, "", [new VoteSection("s", "S", 0, Enumerable.Range(0, 49).Select(i => new VoteTile { Id = $"t{i}", Label = "T" }).ToList())]);
        Assert.Null(Read<VoteMenu>(Bytes(w => VoteMenuWire.Write(w, many)), ReadMenu, all: false));
        Assert.Null(Read<VoteMenu>(new byte[VoteMenuLimits.MaxBytes * 2 + 1], ReadMenu, all: false));
    }

    [Fact]
    public void VoteMenu_TheLargestOneFitsTheClientsLimit()
    {
        string wide = new('é', VoteMenuLimits.MaxText);
        var sections = Enumerable.Range(0, 8).Select(s => new VoteSection($"section{s}", wide[..32], s, Enumerable.Range(0, 6)
            .Select(t => new VoteTile { Id = $"tile_{s}_{t}", Label = wide[..32], Text = wide, Icon = new string('i', 32), Command = "c", Input = VoteInput.Map }).ToList())).ToList();
        // Through the builder, which leaves out the maps that do not fit.
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            sections = sections.Take(4).Select(s => new { id = s.Id, label = s.Label, tiles = s.Tiles.Select(t => new { id = t.Id, label = t.Label, icon = t.Icon, command = "c", input = "map" }) }),
        });
        var problems = new List<string>();
        VoteMenu menu = VoteMenuBuilder.Build(new VoteMenuSettings
        {
            File = VoteMenuFile.Parse(json, problems), Maps = Enumerable.Range(0, 5000).Select(i => $"some_long_map_name_{i}").ToList(),
        }, 1, problems);
        byte[] bytes = Bytes(w => VoteMenuWire.Write(w, menu));
        Assert.InRange(bytes.Length, 8000, VoteMenuLimits.MaxBytes);
        Assert.Equal(menu.Maps.Count, Read<VoteMenu>(bytes, ReadMenu)!.Maps.Count);
        Assert.NotNull(Read<VoteMenu>(Bytes(w => VoteMenuWire.Write(w, new VoteMenu(1, "", sections))), ReadMenu));
    }

    [Fact]
    public void VoteMenuState_ComesBackWhole()
    {
        var state = new VoteMenuState(7, 12.5f, VoteTileState.WaitUntil(30f),
            [VoteTileState.Ready, VoteTileState.WaitUntil(99f), VoteTileState.Refused("Only vote masters can call this"), VoteTileState.Hidden]);
        byte[] bytes = Bytes(w => VoteMenuStateWire.Write(w, state));
        VoteMenuState read = Read<VoteMenuState>(bytes, VoteMenuStateWire.Read)!;
        Assert.True(state.SameAs(read));
        Assert.Equal(12.5f, read.ServerTime);
        AssertEveryCutIsRefused<VoteMenuState>(bytes, VoteMenuStateWire.Read);
        Assert.False(state.SameAs(state with { Caller = VoteTileState.Ready }));
    }

    private static VoteMenuCall? ReadCall(VoteMenuCall call)
    {
        var reader = new BitReader(Bytes(w => VoteMenuCallWire.Write(w, call)));
        return VoteMenuCallWire.Read(ref reader);
    }

    [Fact]
    public void VoteMenuCall_ComesBackWhole()
    {
        foreach (VoteMenuCall call in new VoteMenuCall[] { new(5, "gotomap", "dance"), new(-1, "restart", ""), new(int.MaxValue, "a_1", new string('é', VoteMenuLimits.MaxValue)) })
            Assert.Equal(call, ReadCall(call));
    }

    [Fact]
    public void VoteMenuCall_ThatNoClientWouldSend_IsRefused()
    {
        Assert.Null(ReadCall(new(1, "restart; quit", "")));
        Assert.Null(ReadCall(new(1, "", "")));
        Assert.Null(ReadCall(new(1, "gotomap", "dance\nquit")));
        Assert.Null(ReadCall(new(1, "gotomap", new string('a', VoteMenuLimits.MaxValue + 1))));
        Assert.Null(ReadCall(new(1, "gotomap", new string('a', 9000))));

        byte[] good = Bytes(w => VoteMenuCallWire.Write(w, new(1, "gotomap", "dance")));
        for (int n = 0; n < good.Length; n++)
        {
            var cut = new BitReader(good[..n]);
            Assert.Null(VoteMenuCallWire.Read(ref cut));
        }
        var longer = new BitReader([.. good, 0]);
        Assert.Null(VoteMenuCallWire.Read(ref longer));
    }

    [Fact]
    public void MapVote_ComesBackWhole()
    {
        var ballot = new MapVoteBallot
        {
            Showing = true, Style = MapVoteStyle.Veto, Phase = MapVotePhase.Ban, Turn = 14, ServerTime = 5f, EndTime = 15f, ReduceTime = 0f,
            ReduceCount = 2, Voted = 3, Voters = 4, Own = 1, CanChoose = false, Winner = -1,
            Choices = [new() { Name = "dance", Mode = "ctf", Votes = 2, Weight = 1.5f, Suggester = "Åsa", Voters = [3, 9] },
                new() { Name = "boil", State = MapVoteChoiceState.Banned }, new() { Name = "here", Mode = "dm", Kind = MapVoteKind.Again },
                new() { Kind = MapVoteKind.Random }, new() { Kind = MapVoteKind.Abstain, Votes = 1, Weight = 1f }],
        };
        byte[] bytes = Bytes(w => MapVoteWire.Write(w, ballot));
        MapVoteBallot read = Read<MapVoteBallot>(bytes, MapVoteWire.Read)!;
        Assert.Equal(ballot with { Choices = [] }, read with { Choices = [] });
        foreach ((MapVoteChoice sent, MapVoteChoice got) in ballot.Choices.Zip(read.Choices))
        {
            Assert.Equal(sent with { Voters = [] }, got with { Voters = [] });
            Assert.Equal(sent.Voters, got.Voters);
        }
        AssertEveryCutIsRefused<MapVoteBallot>(bytes, MapVoteWire.Read);
        Assert.Same(MapVoteBallot.None, Read<MapVoteBallot>(Bytes(w => MapVoteWire.Write(w, MapVoteBallot.None)), MapVoteWire.Read));
        // A choice that is not on the ballot.
        Assert.Null(Read<MapVoteBallot>(Bytes(w => MapVoteWire.Write(w, ballot with { Own = 5 })), MapVoteWire.Read, all: false));
        Assert.Null(Read<MapVoteBallot>(Bytes(w => MapVoteWire.Write(w, ballot with { Winner = 9 })), MapVoteWire.Read, all: false));
    }

    // The enum lives in the Godot project, which the tests cannot load, so it is read as text.
    [Fact]
    public void Protocol_VoteMessagesHaveIdsOfTheirOwn()
    {
        string source = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "net", "NetProtocol.cs"));
        string body = source[source.IndexOf("enum NetControl", StringComparison.Ordinal)..];
        body = body[..body.IndexOf("\n}", StringComparison.Ordinal)];
        var ids = Regex.Matches(body, @"^\s*(\w+)\s*=\s*(\d+),", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value));
        Assert.Equal(ids.Count, ids.Values.Distinct().Count());
        Assert.Superset(new HashSet<string> { "VoteStatus", "VoteMenu", "VoteMenuState", "VoteMenuCall" }, ids.Keys.ToHashSet());
        Assert.All(ids.Values, id => Assert.InRange(id, 0, 255));
        int version = int.Parse(Regex.Match(source, @"const uint ProtocolVersion = (\d+);").Groups[1].Value);
        Assert.True(version >= 43, "the vote messages came with protocol 43");
        Assert.Contains($"/// v{version}:", source);
    }
}
