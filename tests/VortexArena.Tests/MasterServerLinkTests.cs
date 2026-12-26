using System.Collections.Generic;
using System.Net;
using System.Threading;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Loopback round-trip test for the UDP socket layer of the master/server-info protocol
/// (<see cref="MasterServerLink"/>) — the send → receive → dispatch path over the (already unit-tested)
/// <see cref="MasterServerProtocol"/> codec. Uses two links on loopback; bounded-poll, no fixed sleeps that
/// could hang CI.
/// </summary>
public class MasterServerLinkTests
{
    private static bool PumpUntil(Func<bool> done, MasterServerLink a, MasterServerLink b, int iterations = 200)
    {
        for (int i = 0; i < iterations; i++)
        {
            a.Poll();
            b.Poll();
            if (done())
                return true;
            Thread.Sleep(5);
        }
        return false;
    }

    [Fact]
    public void Poll_After_Dispose_Is_A_NoOp()
    {
        // Regression: a listen server torn down on map change polled its link once more in the same frame, and
        // UdpClient.Available threw a NullReferenceException (2026-12-19 release run: solarium, warfare, xoylent).
        var link = new MasterServerLink();
        link.Dispose();
        link.Poll();
        link.Poll();
    }

    [Fact]
    public void Server_Answers_A_GetInfo_Probe_RoundTrip()
    {
        using var server = new MasterServerLink();
        using var client = new MasterServerLink();
        var serverEp = new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint.Port);

        var info = new Dictionary<string, string> { ["hostname"] = "VortexArena Test", ["mapname"] = "dm_exomorph", ["clients"] = "3" };
        string? gotChallenge = null;
        server.GetInfoRequested += (from, challenge) => { gotChallenge = challenge; server.SendInfoResponse(from, info); };

        Dictionary<string, string>? got = null;
        client.InfoReceived += (_, d) => got = new Dictionary<string, string>(d);

        client.RequestInfo(serverEp, "ping42");
        bool ok = PumpUntil(() => got is not null, server, client);

        Assert.True(ok, "expected an infoResponse over loopback");
        Assert.Equal("ping42", gotChallenge);            // the server saw our getinfo + challenge
        Assert.Equal("VortexArena Test", got!["hostname"]);  // and we parsed its infostring back
        Assert.Equal("dm_exomorph", got["mapname"]);
        Assert.Equal("3", got["clients"]);
    }

    /// <summary>Round-trips a probe through a server wired the way ServerNet wires it, returning what came
    /// back, or null when nothing did.</summary>
    private static Dictionary<string, string>? Probe(string challenge, Dictionary<string, string> info)
    {
        using var server = new MasterServerLink();
        using var client = new MasterServerLink();
        var serverEp = new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint.Port);
        server.GetInfoRequested += (from, c) => server.SendInfoResponse(from, info, c);

        Dictionary<string, string>? got = null;
        client.InfoReceived += (_, d) => got = new Dictionary<string, string>(d);
        client.RequestInfo(serverEp, challenge);
        PumpUntil(() => got is not null, server, client, iterations: 60);
        return got;
    }

    /// <summary>announce-v1 §4: Conductor lists a server only once its reply echoes the token it sent, so a
    /// responder that drops it is a server that can never be listed.</summary>
    [Fact]
    public void The_GetInfo_Challenge_Is_Echoed_As_The_Last_Key()
    {
        const string token = "q1Z-x_9AbCdEfGhIjKlMnO"; // Conductor's shape: 22 chars of base64url
        var info = new Dictionary<string, string> { ["hostname"] = "h", ["challenge"] = "shadow", ["port"] = "26000" };

        Dictionary<string, string>? got = Probe(token, info);

        Assert.NotNull(got);
        Assert.Equal(token, got!["challenge"]);   // the asker's token, not a key the server wrote
        Assert.Equal("26000", got["port"]);
        Assert.Equal("shadow", info["challenge"]); // the caller's dictionary is not modified
    }

    [Fact]
    public void A_Bare_GetInfo_Gets_No_Challenge_Key()
    {
        Dictionary<string, string>? got = Probe("", new Dictionary<string, string> { ["hostname"] = "h" });

        Assert.NotNull(got);
        Assert.False(got!.ContainsKey("challenge"));
    }

    /// <summary>Echoing an arbitrarily long token would let a spoofed probe aim this socket's reply, larger
    /// than the request, at anyone. Same rule as the legacy server: too long costs the asker the reply.</summary>
    [Fact]
    public void An_Overlong_Challenge_Gets_No_Reply()
    {
        string token = new('c', MasterServerLink.MaxEchoedChallengeLength + 1);

        Assert.Null(Probe(token, new Dictionary<string, string> { ["hostname"] = "h" }));
    }

    [Theory]
    [InlineData("tok\\injected\\1")]
    [InlineData("tok\nline")]
    [InlineData("tok\rline")]
    [InlineData("tok\0null")]
    [InlineData("\ttok")]
    [InlineData("tok\t")]
    public void A_Challenge_With_Delimiters_Or_Control_Chars_Gets_No_Reply(string token)
    {
        Assert.Null(Probe(token, new Dictionary<string, string> { ["hostname"] = "h" }));
    }

    [Fact]
    public void Malformed_GetInfo_Prefix_And_NonAscii_Bytes_Are_Rejected()
    {
        Assert.False(MasterServerLink.TryParseGetInfoCommand("getinfoExtra"u8, out _));
        Assert.False(MasterServerLink.TryParseGetInfoCommand("getinfo \tbad"u8, out _));
        Assert.False(MasterServerLink.TryParseGetInfoCommand(new byte[] { (byte)'g', (byte)'e', (byte)'t', (byte)'i', (byte)'n', (byte)'f', (byte)'o', (byte)' ', 0x80 }, out _));
        Assert.True(MasterServerLink.TryParseGetInfoCommand("getinfo\r\n"u8, out string bare) && bare == "");
        Assert.True(MasterServerLink.TryParseGetInfoCommand("getinfo abc123\n"u8, out string tok) && tok == "abc123");
    }

    [Fact]
    public void Browser_Parses_A_Master_Server_List_RoundTrip()
    {
        using var master = new MasterServerLink();
        using var client = new MasterServerLink();
        var clientEp = new IPEndPoint(IPAddress.Loopback, client.LocalEndPoint.Port);

        // The "master" answers any getservers with a canned getserversResponse (built via the protocol's own
        // entry layout: '\' + 4-byte IPv4 + 2-byte big-endian port, terminated by \EOT\0\0\0).
        master.GetInfoRequested += (_, _) => { }; // unused here
        var listed = new List<(IPAddress ip, int port)>();
        client.ServerListReceived += l => listed.AddRange(l);

        // master sends the canned response directly to the client (simulating a master's reply to getservers).
        byte[] response = BuildGetServersResponse(("1.2.3.4", 26000), ("200.100.50.25", 27500));
        master.SendRaw(response, clientEp);

        bool ok = PumpUntil(() => listed.Count >= 2, master, client);
        Assert.True(ok, "expected the parsed server list");
        Assert.Contains((IPAddress.Parse("1.2.3.4"), 26000), listed);
        Assert.Contains((IPAddress.Parse("200.100.50.25"), 27500), listed);
    }

    [Fact]
    public void An_IPv6_Link_Round_Trips_Over_IPv6_Loopback()
    {
        // The browser's second link, for IPv6-only masters. Loopback needs no IPv6 route out, only a stack.
        if (!System.Net.Sockets.Socket.OSSupportsIPv6)
            return;
        using var server = new MasterServerLink(0, System.Net.Sockets.AddressFamily.InterNetworkV6);
        using var client = new MasterServerLink(0, System.Net.Sockets.AddressFamily.InterNetworkV6);
        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetworkV6, client.Family);
        var serverEp = new IPEndPoint(IPAddress.IPv6Loopback, server.LocalEndPoint.Port);

        server.GetInfoRequested += (from, _) => server.SendInfoResponse(from, new Dictionary<string, string> { ["hostname"] = "v6" });
        string? hostname = null;
        client.InfoReceived += (_, d) => hostname = d["hostname"];

        client.RequestInfo(serverEp, "six");
        Assert.True(PumpUntil(() => hostname is not null, server, client), "expected an infoResponse over IPv6 loopback");
        Assert.Equal("v6", hostname);
    }

    [Fact]
    public void Timed_browser_accepts_master_list_only_from_a_queried_endpoint()
    {
        using var master = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var browser = new ServerBrowserLink();
        var listed = new List<(IPAddress ip, int port)>();
        browser.ServerListReceived += servers => listed.AddRange(servers);
        master.Client.ReceiveTimeout = 2000;
        browser.RequestServers((IPEndPoint)master.Client.LocalEndPoint!, "Xonotic", 3);
        IPEndPoint? client = null;
        master.Receive(ref client);
        byte[] list = BuildGetServersResponse(("127.0.0.1", 26000));

        other.Send(list, client);
        Assert.True(SpinWait.SpinUntil(() => browser.HasPendingReplies, 2000));
        browser.Poll();
        Assert.Empty(listed);

        master.Send(list, client);
        Assert.True(SpinWait.SpinUntil(() => browser.HasPendingReplies, 2000));
        browser.Poll();
        Assert.Equal((IPAddress.Loopback, 26000), Assert.Single(listed));
    }

    private static byte[] BuildGetServersResponse(params (string ip, int port)[] servers)
    {
        var bytes = new List<byte>();
        bytes.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes("getserversResponse"));
        foreach ((string ip, int port) in servers)
        {
            bytes.Add((byte)'\\');
            bytes.AddRange(IPAddress.Parse(ip).GetAddressBytes());           // 4 bytes, network order
            bytes.Add((byte)(port >> 8)); bytes.Add((byte)(port & 0xFF));    // 2 bytes, big-endian
        }
        bytes.Add((byte)'\\'); bytes.AddRange(System.Text.Encoding.ASCII.GetBytes("EOT")); bytes.AddRange(new byte[] { 0, 0, 0 });
        return bytes.ToArray();
    }
}
