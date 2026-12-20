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
