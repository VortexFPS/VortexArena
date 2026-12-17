using System.Collections.Generic;
using System.Linq;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] The in-process link a capture's replay host and viewer use instead of ENet over UDP (video-capture.md
/// §11.7): delivery in send order, nothing dropped or duplicated, payloads copied, connect/disconnect events like
/// ENet's, one listener per port.
/// </summary>
public sealed class InProcessLinkTests
{
    // Ports from a range no other test listens on (the registry is process-wide).
    private static int s_port = 47_100;
    private static int NextPort() => System.Threading.Interlocked.Increment(ref s_port);

    private static List<InProcessEvent> Drain(InProcessLink link)
    {
        var l = new List<InProcessEvent>();
        link.Drain(l);
        return l;
    }

    private static List<InProcessEvent> Drain(InProcessLink.Client c)
    {
        var l = new List<InProcessEvent>();
        c.Drain(l);
        return l;
    }

    /// <summary>The client's packets only (its connect and disconnect events left out).</summary>
    private static List<InProcessEvent> Packets(InProcessLink.Client c)
        => Drain(c).Where(e => e.Kind == InProcessEventKind.Packet).ToList();

    private static readonly InProcessEvent ServerConnected =
        new(InProcessEventKind.Connected, InProcessLink.ServerPeerId, 0, null);

    private static readonly InProcessEvent ServerDisconnected =
        new(InProcessEventKind.Disconnected, InProcessLink.ServerPeerId, 0, null);

    [Fact]
    public void Connect_Send_Receive_In_Order()
    {
        int port = NextPort();
        InProcessLink server = InProcessLink.Listen(port)!;
        try
        {
            Assert.True(InProcessLink.IsListening(port));
            InProcessLink.Client client = InProcessLink.Connect(port)!;
            // ENet: connected once the client's poll has seen the connect event, which comes from the server (id 1).
            Assert.False(client.IsConnected);
            Assert.False(client.IsDropped);
            Assert.Equal(new[] { ServerConnected }, Drain(client));
            Assert.True(client.IsConnected);
            Assert.Equal(2, client.PeerId); // ENet: the server is 1, clients are positive ids

            client.Send(new byte[] { 1, 2 }, channel: 0);
            client.Send(new byte[] { 3 }, channel: 1);
            var ev = Drain(server);
            Assert.Equal(3, ev.Count);
            Assert.Equal(new InProcessEvent(InProcessEventKind.Connected, 2, 0, null), ev[0]);
            Assert.Equal(InProcessEventKind.Packet, ev[1].Kind);
            Assert.Equal(new byte[] { 1, 2 }, ev[1].Payload);
            Assert.Equal(0, ev[1].Channel);
            Assert.Equal(1, ev[2].Channel);
            Assert.Empty(Drain(server)); // drained once

            // Unreliable and reliable alike: every packet, in send order, from the server's id.
            for (byte i = 0; i < 100; i++)
                server.Send(2, new[] { i }, channel: i % 2);
            var got = Drain(client);
            Assert.Equal(Enumerable.Range(0, 100).Select(i => (byte)i), got.Select(e => e.Payload![0]));
            Assert.All(got, e => Assert.Equal(InProcessLink.ServerPeerId, e.PeerId));
        }
        finally
        {
            server.Close();
        }
        Assert.False(InProcessLink.IsListening(port));
    }

    [Fact]
    public void Payloads_Are_Copied()
    {
        int port = NextPort();
        InProcessLink server = InProcessLink.Listen(port)!;
        try
        {
            InProcessLink.Client client = InProcessLink.Connect(port)!;
            byte[] buf = { 9, 9 };
            server.Send(client.PeerId, buf, 0);
            buf[0] = 1; // the sender reuses its buffer (ServerNet's writer does)
            Assert.Equal(new byte[] { 9, 9 }, Packets(client)[0].Payload);
        }
        finally
        {
            server.Close();
        }
    }

    [Fact]
    public void Broadcast_Reaches_Every_Client_And_Unknown_Targets_Are_Ignored()
    {
        int port = NextPort();
        InProcessLink server = InProcessLink.Listen(port)!;
        try
        {
            InProcessLink.Client a = InProcessLink.Connect(port)!;
            InProcessLink.Client b = InProcessLink.Connect(port)!;
            server.Send(0, new byte[] { 7 }, 0); // Godot's TargetPeerBroadcast
            server.Send(99, new byte[] { 8 }, 0);
            Assert.Single(Packets(a));
            Assert.Single(Packets(b));
            Assert.Equal(new[] { a.PeerId, b.PeerId }, server.Peers);
        }
        finally
        {
            server.Close();
        }
    }

    [Fact]
    public void Disconnects_Both_Ways()
    {
        int port = NextPort();
        InProcessLink server = InProcessLink.Listen(port)!;
        try
        {
            InProcessLink.Client a = InProcessLink.Connect(port)!;
            InProcessLink.Client b = InProcessLink.Connect(port)!;
            Drain(server);
            Drain(a);
            Drain(b);

            server.Send(a.PeerId, new byte[] { 1 }, 0);
            server.Disconnect(a.PeerId);
            Assert.False(a.IsConnected); // at once, as a reject or kick is
            Assert.True(a.IsDropped);
            // What was sent before the drop still arrives, then the client sees the server go (ENet: peer 1 left).
            var seen = Drain(a);
            Assert.Equal(2, seen.Count);
            Assert.Equal(InProcessEventKind.Packet, seen[0].Kind);
            Assert.Equal(ServerDisconnected, seen[1]);
            a.Send(new byte[] { 5 }, 0); // ignored once dropped
            Assert.Equal(new[] { new InProcessEvent(InProcessEventKind.Disconnected, a.PeerId, 0, null) }, Drain(server));

            b.Disconnect();
            Assert.Equal(InProcessEventKind.Disconnected, Drain(server).Single().Kind);
            Assert.Equal(new[] { ServerDisconnected }, Drain(b));
            Assert.Empty(server.Peers);
        }
        finally
        {
            server.Close();
        }
    }

    [Fact]
    public void One_Listener_Per_Port_Full_Servers_And_Closed_Ports_Refuse()
    {
        int port = NextPort();
        Assert.Null(InProcessLink.Connect(port)); // nothing listens
        InProcessLink server = InProcessLink.Listen(port, maxClients: 1)!;
        Assert.Null(InProcessLink.Listen(port));
        InProcessLink.Client a = InProcessLink.Connect(port)!;
        Assert.Null(InProcessLink.Connect(port)); // full
        server.Close();
        Assert.False(a.IsConnected);
        Assert.True(a.IsDropped);
        Assert.Equal(new[] { ServerConnected, ServerDisconnected }, Drain(a)); // the server closing reaches the client
        Assert.Null(InProcessLink.Connect(port));
        InProcessLink again = InProcessLink.Listen(port)!; // the port is free again
        again.Close();
    }

    [Fact]
    public void Delivery_Depends_Only_On_Call_Order()
    {
        // Two identical scripts of calls give identical event streams, byte for byte: what the capture relies on.
        List<string> Run()
        {
            int port = NextPort();
            InProcessLink server = InProcessLink.Listen(port)!;
            var log = new List<string>();
            try
            {
                InProcessLink.Client c = InProcessLink.Connect(port)!;
                for (int frame = 0; frame < 50; frame++)
                {
                    if (frame % 3 == 0)
                        c.Send(new[] { (byte)frame }, frame % 2);
                    foreach (InProcessEvent e in Drain(server))
                        log.Add($"s{frame}:{e.Kind}:{e.Channel}:{(e.Payload is { } p ? p[0] : -1)}");
                    if (frame % 4 == 0)
                        server.Send(c.PeerId, new[] { (byte)(200 - frame) }, frame % 2);
                    foreach (InProcessEvent e in Drain(c))
                        log.Add($"c{frame}:{e.Kind}:{e.Channel}:{(e.Payload is { } p ? p[0] : -1)}");
                }
            }
            finally
            {
                server.Close();
            }
            return log;
        }
        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Dispatch_Hands_Every_Event_To_Its_Handler_In_Order()
    {
        // NetTransport.Poll's in-process branch is exactly this call over the drained events.
        var events = new List<InProcessEvent>
        {
            new(InProcessEventKind.Connected, 2, 0, null),
            new(InProcessEventKind.Packet, 2, 1, new byte[] { 4 }),
            new(InProcessEventKind.Packet, 2, 0, System.Array.Empty<byte>()), // empty: not delivered
            new(InProcessEventKind.Packet, 2, 0, null),
            new(InProcessEventKind.Disconnected, 2, 0, null),
        };
        var log = new List<string>();
        InProcessLink.Dispatch(events, id => log.Add($"+{id}"), id => log.Add($"-{id}"),
            (id, ch, data) => log.Add($"p{id}:{ch}:{data[0]}"));
        Assert.Equal(new[] { "+2", "p2:1:4", "-2" }, log);
        InProcessLink.Dispatch(events, null, null, null); // no handlers: nothing to do, no throw
    }

    [Fact]
    public void A_Rejected_Client_Sees_The_Drop_Through_The_Transport_Dispatch()
    {
        // The render child's viewer: connect, the handshake goes out, the server rejects it (a build-parity reject
        // drops the peer). The client must see the drop at once (ClientNet.ConnectionLost reads IsActive, which reads
        // IsDropped) and its poll must raise the disconnect event, as ENet's does.
        int port = NextPort();
        InProcessLink server = InProcessLink.Listen(port)!;
        try
        {
            InProcessLink.Client c = InProcessLink.Connect(port)!;
            var clientLog = new List<string>();
            void PollClient() => InProcessLink.Dispatch(Drain(c), id => clientLog.Add($"+{id}"), id => clientLog.Add($"-{id}"),
                (id, ch, data) => clientLog.Add($"p{data[0]}"));
            PollClient();
            Assert.True(c.IsConnected);
            c.Send(new byte[] { 42 }, 0); // the handshake

            var serverLog = new List<string>();
            InProcessLink.Dispatch(Drain(server), id => serverLog.Add($"+{id}"), id => serverLog.Add($"-{id}"),
                (id, ch, data) => serverLog.Add($"p{id}:{data[0]}"));
            Assert.Equal(new[] { $"+{c.PeerId}", $"p{c.PeerId}:42" }, serverLog); // connect before the handshake
            server.Send(c.PeerId, new byte[] { 7 }, 0); // the reject message
            server.Disconnect(c.PeerId);
            Assert.True(c.IsDropped);

            PollClient();
            Assert.Equal(new[] { "+1", "p7", "-1" }, clientLog);
        }
        finally
        {
            server.Close();
        }
    }
}
