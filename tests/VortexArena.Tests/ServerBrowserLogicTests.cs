using System;
using System.Collections.Generic;
using System.Linq;
using Conductor.Protocol;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit tests for <see cref="ServerBrowserLogic"/>: game filter pills (All / Vortex Arena / Xonotic / Rexuiz),
/// Vortex-first default sorting vs explicit column sorting, and LAN + WAN server row deduplication.
/// </summary>
public class ServerBrowserLogicTests
{
    // ── Game filter matching ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("vortex", true, true, ServerGameFilter.All, true)]
    [InlineData("xonotic", false, true, ServerGameFilter.All, true)]
    [InlineData("rexuiz", false, true, ServerGameFilter.All, true)]
    [InlineData("nexuiz", false, true, ServerGameFilter.All, true)]
    [InlineData("", false, false, ServerGameFilter.All, true)]
    [InlineData("vortex", true, true, ServerGameFilter.VortexArena, true)]
    [InlineData("", true, true, ServerGameFilter.VortexArena, true)]
    [InlineData("xonotic", false, true, ServerGameFilter.VortexArena, false)]
    [InlineData("rexuiz", false, true, ServerGameFilter.VortexArena, false)]
    [InlineData("nexuiz", false, true, ServerGameFilter.VortexArena, false)]
    [InlineData("", false, false, ServerGameFilter.VortexArena, false)]
    [InlineData("xonotic", false, true, ServerGameFilter.Xonotic, true)]
    [InlineData("", false, true, ServerGameFilter.Xonotic, true)] // queried non-Vortex defaults to xonotic
    [InlineData("vortex", true, true, ServerGameFilter.Xonotic, false)]
    [InlineData("rexuiz", false, true, ServerGameFilter.Xonotic, false)]
    [InlineData("nexuiz", false, true, ServerGameFilter.Xonotic, false)]
    [InlineData("rexuiz", false, true, ServerGameFilter.Rexuiz, true)]
    [InlineData("nexuiz", false, true, ServerGameFilter.Rexuiz, true)] // nexuiz groups cleanly under Rexuiz
    [InlineData("xonotic", false, true, ServerGameFilter.Rexuiz, false)]
    [InlineData("vortex", true, true, ServerGameFilter.Rexuiz, false)]
    public void MatchesGameFilter_Classifies_All_Games_Cleanly(
        string game, bool isVortexArena, bool queried, ServerGameFilter filter, bool expected)
    {
        Assert.Equal(expected, ServerBrowserLogic.MatchesGameFilter(game, isVortexArena, queried, filter));
    }

    // ── Vortex-first default sorting & explicit column sorting ──────────────────────────────────────

    private static ServerSortKey Key(
        string game,
        string name,
        int humans,
        int ping,
        string address,
        string map = "dance",
        string rules = "Stock rules")
        => new(game, string.Equals(game, "vortex", StringComparison.OrdinalIgnoreCase), name, rules, map, humans, ping, address);

    [Fact]
    public void DefaultSort_Puts_VortexArena_Ahead_Of_Xonotic_Rexuiz_And_Nexuiz()
    {
        var servers = new List<ServerSortKey>
        {
            Key("xonotic", "Xonotic Packed", humans: 14, ping: 15, address: "198.51.100.1:26000"),
            Key("rexuiz", "Rexuiz Active", humans: 8, ping: 20, address: "192.0.2.2:26000"),
            Key("vortex", "Vortex Empty Low Ping", humans: 0, ping: 1, address: "10.0.10.60:26000"),
            Key("nexuiz", "Nexuiz Retro", humans: 4, ping: 30, address: "192.0.2.3:26000"),
            Key("vortex", "Vortex Busy", humans: 3, ping: 45, address: "203.0.113.10:26000"),
            Key("vortex", "Vortex Unqueried Ping", humans: 0, ping: -1, address: "203.0.113.11:26000"),
        };

        servers.Sort((a, b) => ServerBrowserLogic.CompareServers(a, b, ServerSortColumn.Players, descending: true, vortexFirst: true));

        // All three Vortex Arena servers come first, sorted by humans desc then ping asc (unknown ping last).
        Assert.Equal(
            new[]
            {
                "Vortex Busy",
                "Vortex Empty Low Ping",
                "Vortex Unqueried Ping",
                "Xonotic Packed",
                "Rexuiz Active",
                "Nexuiz Retro",
            },
            servers.Select(s => s.Name).ToArray());
    }

    [Fact]
    public void ExplicitColumnSort_Sorts_Predictably_Across_All_Games()
    {
        var servers = new List<ServerSortKey>
        {
            Key("vortex", "Zulu Vortex", humans: 1, ping: 80, address: "203.0.113.10:26000"),
            Key("xonotic", "Alpha Xonotic", humans: 10, ping: 20, address: "198.51.100.1:26000"),
            Key("rexuiz", "Bravo Rexuiz", humans: 5, ping: -1, address: "192.0.2.2:26000"),
        };

        // Explicit ping ascending: lowest measured ping first, unknown (-1) always last.
        servers.Sort((a, b) => ServerBrowserLogic.CompareServers(a, b, ServerSortColumn.Ping, descending: false, vortexFirst: false));
        Assert.Equal(new[] { "Alpha Xonotic", "Zulu Vortex", "Bravo Rexuiz" }, servers.Select(s => s.Name).ToArray());

        // Explicit name ascending: pure alphabetical regardless of game.
        servers.Sort((a, b) => ServerBrowserLogic.CompareServers(a, b, ServerSortColumn.Name, descending: false, vortexFirst: false));
        Assert.Equal(new[] { "Alpha Xonotic", "Bravo Rexuiz", "Zulu Vortex" }, servers.Select(s => s.Name).ToArray());

        // Explicit players descending: pure player count regardless of game.
        servers.Sort((a, b) => ServerBrowserLogic.CompareServers(a, b, ServerSortColumn.Players, descending: true, vortexFirst: false));
        Assert.Equal(new[] { "Alpha Xonotic", "Bravo Rexuiz", "Zulu Vortex" }, servers.Select(s => s.Name).ToArray());
    }

    // ── LAN + WAN deduplication ─────────────────────────────────────────────────────────────────────

    private static ServerDedupeEntry MakeEntry(
        string address,
        string name,
        string map,
        bool isLan = false,
        int ping = -1,
        string serverId = "",
        string game = "vortex",
        bool isVortex = true,
        bool queried = true,
        bool favorite = false,
        int queryPort = 0,
        string region = "",
        bool orchestrated = false,
        bool passwordProtected = false,
        bool pure = false,
        bool pureAvailable = false,
        int qcFreeSlots = -1,
        string modName = "",
        int players = 2,
        int bots = 1,
        int maxPlayers = 16,
        IReadOnlyList<ServerPlayer>? roster = null)
        => new(
            Address: address,
            AlternateAddress: "",
            ServerId: serverId,
            IsLan: isLan,
            Favorite: favorite,
            Queried: queried,
            Game: game,
            IsVortexArena: isVortex,
            BuildParity: isVortex ? 123456u : 0u,
            Name: name,
            Map: map,
            Gametype: "ctf",
            Players: players,
            Bots: bots,
            MaxPlayers: maxPlayers,
            Ping: ping,
            QueryPort: queryPort,
            Region: region,
            Orchestrated: orchestrated,
            PasswordProtected: passwordProtected,
            ModName: modName,
            Pure: pure,
            PureAvailable: pureAvailable,
            QcFreeSlots: qcFreeSlots,
            ServerFlags: 4,
            QcStatus: "ctf:0.9.0:P0:S14:F4:Mvortex::",
            Version: "0.9.0",
            TermsOfServiceUrl: "",
            PlayerNames: "",
            Roster: roster ?? Array.Empty<ServerPlayer>(),
            RelayAddress: "",
            RelayOf: "",
            RelayDelaySeconds: -1);

    [Theory]
    [InlineData("10.0.10.60:26000", true)]
    [InlineData("192.168.1.5:26000", true)]
    [InlineData("172.16.0.10:26000", true)]
    [InlineData("127.0.0.1:26000", true)]
    [InlineData("[::1]:26000", true)]
    [InlineData("[fd00::1]:26000", true)]
    [InlineData("71.182.137.246:26000", false)]
    [InlineData("203.0.113.10:26000", false)]
    [InlineData("[2001:db8::1]:26000", false)]
    public void IsPrivateOrLanAddress_Classifies_Private_And_Public_IPs(string address, bool expected)
    {
        Assert.Equal(expected, ServerBrowserLogic.IsPrivateOrLanAddress(address));
    }

    [Fact]
    public void Deduplicate_Merges_Lan_And_Conductor_Wan_Into_Single_Row_Preserving_Rich_Metadata_And_Lan_Ping()
    {
        var lan = MakeEntry(
            address: "10.0.10.60:26000",
            name: "^4Vortex ^7Home CTF",
            map: "dance",
            isLan: true,
            ping: 1,
            serverId: "",
            queryPort: 0,
            region: "",
            orchestrated: false,
            passwordProtected: false,
            pure: false,
            pureAvailable: false,
            qcFreeSlots: -1,
            modName: "",
            players: 2,
            bots: 1,
            maxPlayers: 16);

        var roster = new[]
        {
            new ServerPlayer { Name = "Bryan", Score = 42, Team = 1, Ping = 1, Bot = false },
            new ServerPlayer { Name = "[BOT]Nova", Score = 10, Team = 2, Bot = true },
        };

        var wan = MakeEntry(
            address: "71.182.137.246:26000",
            name: "Vortex Home CTF", // color codes stripped vs LAN raw color codes still matches
            map: "dance",
            isLan: false,
            ping: 18,
            serverId: "srv-home-1",
            favorite: true,
            queryPort: 26001,
            region: "us-east",
            orchestrated: true,
            passwordProtected: true,
            pure: true,
            pureAvailable: true,
            qcFreeSlots: 14,
            modName: "vortex",
            players: 2,
            bots: 1,
            maxPlayers: 16,
            roster: roster);

        List<ServerDedupeEntry> merged = ServerBrowserLogic.Deduplicate(new[] { lan, wan });

        Assert.Single(merged);
        ServerDedupeEntry row = merged[0];

        // Keeps direct LAN address + 1 ms LAN ping, while recording WAN address in AlternateAddress.
        Assert.Equal("10.0.10.60:26000", row.Address);
        Assert.Equal("71.182.137.246:26000", row.AlternateAddress);
        Assert.True(row.IsLan);
        Assert.Equal(1, row.Ping);
        Assert.True(row.Favorite);

        // Preserves all rich Conductor metadata.
        Assert.Equal("srv-home-1", row.ServerId);
        Assert.Equal("vortex", row.Game);
        Assert.True(row.IsVortexArena);
        Assert.Equal(26001, row.QueryPort);
        Assert.Equal("us-east", row.Region);
        Assert.True(row.Orchestrated);
        Assert.True(row.PasswordProtected);
        Assert.True(row.PureAvailable);
        Assert.True(row.Pure);
        Assert.Equal(14, row.QcFreeSlots);
        Assert.Equal("vortex", row.ModName);
        Assert.Equal(2, row.Roster.Count);
        Assert.Equal("Bryan", row.Roster[0].Name);

        // Reverse order (WAN first, then LAN) produces the exact same merged single row.
        List<ServerDedupeEntry> reversed = ServerBrowserLogic.Deduplicate(new[] { wan, lan });
        Assert.Single(reversed);
        Assert.Equal("10.0.10.60:26000", reversed[0].Address);
        Assert.Equal("71.182.137.246:26000", reversed[0].AlternateAddress);
        Assert.Equal(1, reversed[0].Ping);
        Assert.Equal("srv-home-1", reversed[0].ServerId);
        Assert.Equal("us-east", reversed[0].Region);
        Assert.Equal(2, reversed[0].Roster.Count);
    }

    [Fact]
    public void Deduplicate_Merges_Entries_Sharing_Same_ServerId()
    {
        var first = MakeEntry("10.0.10.60:26000", "Server A", "dance", isLan: true, ping: 1, serverId: "srv-42");
        var second = MakeEntry("71.182.137.246:26000", "Server A (Renamed)", "stormkeep", isLan: false, ping: 22, serverId: "srv-42", region: "us-east");

        List<ServerDedupeEntry> merged = ServerBrowserLogic.Deduplicate(new[] { first, second });

        Assert.Single(merged);
        Assert.Equal("10.0.10.60:26000", merged[0].Address);
        Assert.Equal(1, merged[0].Ping);
        Assert.Equal("us-east", merged[0].Region);
    }

    [Fact]
    public void Deduplicate_Does_Not_Merge_Distinct_Servers_On_Different_Ports_Hostnames_Maps_Or_Same_Network_Scope()
    {
        // Two servers on the same LAN host on DIFFERENT ports -> must stay distinct (even with identical hostname + map).
        var lanPort26000 = MakeEntry("10.0.10.60:26000", "Vortex Home", "dance", isLan: true, ping: 1);
        var wanPort26002 = MakeEntry("71.182.137.246:26002", "Vortex Home", "dance", isLan: false, ping: 15);
        Assert.False(ServerBrowserLogic.AreLanWanDuplicates(lanPort26000, wanPort26002));

        // Different hostnames on same port + map -> must stay distinct.
        var wanOtherName = MakeEntry("71.182.137.246:26000", "Vortex Other", "dance", isLan: false, ping: 15);
        Assert.False(ServerBrowserLogic.AreLanWanDuplicates(lanPort26000, wanOtherName));

        // Different maps on same port + hostname (without matching ServerId) -> must stay distinct.
        var wanOtherMap = MakeEntry("71.182.137.246:26000", "Vortex Home", "stormkeep", isLan: false, ping: 15);
        Assert.False(ServerBrowserLogic.AreLanWanDuplicates(lanPort26000, wanOtherMap));

        // Two distinct PUBLIC WAN servers with identical default hostname + map + port -> NEVER merged!
        var pub1 = MakeEntry("203.0.113.10:26000", "Xonotic Server", "dance", isLan: false, ping: 30, game: "xonotic", isVortex: false);
        var pub2 = MakeEntry("198.51.100.20:26000", "Xonotic Server", "dance", isLan: false, ping: 45, game: "xonotic", isVortex: false);
        Assert.False(ServerBrowserLogic.AreLanWanDuplicates(pub1, pub2));

        // Two distinct LAN machines with identical hostname + map + port -> NEVER merged!
        var lan2 = MakeEntry("10.0.10.62:26000", "Vortex Home", "dance", isLan: true, ping: 2);
        Assert.False(ServerBrowserLogic.AreLanWanDuplicates(lanPort26000, lan2));

        // Different games (Vortex vs Xonotic) on LAN vs WAN -> NEVER merged!
        var wanXonotic = MakeEntry("71.182.137.246:26000", "Vortex Home", "dance", isLan: false, ping: 15, game: "xonotic", isVortex: false);
        Assert.False(ServerBrowserLogic.AreLanWanDuplicates(lanPort26000, wanXonotic));

        // Full list preserves all genuinely distinct servers.
        List<ServerDedupeEntry> all = ServerBrowserLogic.Deduplicate(new[] { lanPort26000, wanPort26002, wanOtherName, pub1, pub2, lan2 });
        Assert.Equal(6, all.Count);
    }
}
