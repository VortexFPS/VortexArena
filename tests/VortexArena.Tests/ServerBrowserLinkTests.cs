using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

public class ServerBrowserLinkTests
{
    [Fact]
    public void Ping_excludes_menu_delay_and_duplicate_listings_do_not_restart_the_timer()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        server.Client.ReceiveTimeout = 2000;
        var endpoint = (IPEndPoint)server.Client.LocalEndPoint!;
        using var browser = new ServerBrowserLink();
        var pings = new List<int>();
        browser.InfoReceived += (_, _, ping) => pings.Add(ping);

        var elapsed = Stopwatch.StartNew();
        Assert.True(browser.Probe(endpoint));
        IPEndPoint? client = null;
        byte[] query = server.Receive(ref client);
        Assert.True(MasterServerProtocol.TryStripOob(query, out var body));
        string challenge = System.Text.Encoding.ASCII.GetString(body)["getinfo ".Length..];
        Thread.Sleep(30); // part of the round trip
        Assert.False(browser.Probe(endpoint));

        byte[] reply = MasterServerProtocol.EncodeInfoResponse(new Dictionary<string, string> { ["challenge"] = challenge });
        server.Send(reply, client);
        Assert.True(SpinWait.SpinUntil(() => browser.HasPendingReplies, 2000));
        long beforeStall = elapsed.ElapsedMilliseconds;
        Thread.Sleep(100); // already received, but the menu has not run
        Assert.Empty(pings);
        browser.Poll();
        Assert.InRange(Assert.Single(pings), 20, beforeStall + 1);

        server.Send(reply, client);
        Assert.True(SpinWait.SpinUntil(() => browser.HasPendingReplies, 2000));
        browser.Poll();
        Assert.Single(pings);
        Assert.False(browser.Probe(endpoint));
    }

    [Fact]
    public void Wrong_echo_and_unprobed_sender_are_ignored_but_native_reply_without_echo_works()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        server.Client.ReceiveTimeout = 2000;
        using var browser = new ServerBrowserLink();
        var pings = new List<int>();
        browser.InfoReceived += (_, _, ping) => pings.Add(ping);
        browser.Probe((IPEndPoint)server.Client.LocalEndPoint!);
        IPEndPoint? client = null;
        server.Receive(ref client);

        void Reply(UdpClient sender, string key, string value)
        {
            sender.Send(MasterServerProtocol.EncodeInfoResponse(new Dictionary<string, string> { [key] = value }), client);
            Assert.True(SpinWait.SpinUntil(() => browser.HasPendingReplies, 2000));
            browser.Poll();
        }

        Reply(server, "challenge", "previous");
        Reply(other, "hostname", "unlisted");
        Assert.Empty(pings);
        Reply(server, "hostname", "native");
        Assert.True(Assert.Single(pings) >= 1);
    }

    [Fact]
    public void Dispose_while_replies_stream_in_is_safe_and_poll_after_dispose_is_a_no_op()
    {
        // The receive thread loops back into Poll/Receive after every datagram, and Dispose waits for it only 500 ms
        // before closing the socket. Disposing during a stream of replies gives the close a chance to land mid-loop.
        // An exception escaping the receive thread would end the test host, so finishing the rounds is the assertion.
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        server.Client.ReceiveTimeout = 2000;
        var serverEp = (IPEndPoint)server.Client.LocalEndPoint!;
        byte[] noise = MasterServerProtocol.EncodeInfoResponse(new Dictionary<string, string> { ["hostname"] = "flood" });
        for (int round = 0; round < 20; round++)
        {
            var browser = new ServerBrowserLink();
            browser.Probe(serverEp);
            IPEndPoint? client = null;
            server.Receive(ref client);
            for (int i = 0; i < 64; i++)
                server.Send(noise, client);
            browser.Dispose();
            browser.Poll();
            browser.Dispose(); // idempotent
        }
    }

    [Fact]
    public void Dispose_without_traffic_returns_promptly()
    {
        var browser = new ServerBrowserLink();
        Thread.Sleep(50); // let the receiver thread enter its wait on an idle socket
        var sw = Stopwatch.StartNew();
        browser.Dispose();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Dispose took {sw.ElapsedMilliseconds} ms on an idle socket.");
    }
}
