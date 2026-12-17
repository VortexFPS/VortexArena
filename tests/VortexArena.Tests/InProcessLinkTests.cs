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

    [Fact]
    public void Connect_Send_Receive_In_Order()
    {
        int port = NextPort();
        InProcessLink server = InProcessLink.Listen(port)!;
        try
        {
            Assert.True(InProcessLink.IsListening(port));
            InProcessLink.Client client = InProcessLink.Connect(port)!;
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
            Assert.Equal(new byte[] { 9, 9 }, Drain(client)[0].Payload);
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
            Assert.Single(Drain(a));
            Assert.Single(Drain(b));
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

            server.Send(a.PeerId, new byte[] { 1 }, 0);
            server.Disconnect(a.PeerId);
            Assert.False(a.IsConnected);
            Assert.Single(Drain(a)); // what was sent before the drop still arrives
            a.Send(new byte[] { 5 }, 0); // ignored once dropped
            Assert.Equal(new[] { new InProcessEvent(InProcessEventKind.Disconnected, a.PeerId, 0, null) }, Drain(server));

            b.Disconnect();
            Assert.Equal(InProcessEventKind.Disconnected, Drain(server).Single().Kind);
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
                        log.Add($"c{frame}:{e.Kind}:{e.Channel}:{e.Payload![0]}");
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
}
