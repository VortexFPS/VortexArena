using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;

namespace VortexArena.Tests.Relay;

/// <summary>[T80 F2] Shared fixtures for the relay tests: a deterministic scripted match, a non-seekable stream, and an
/// in-memory uplink transport pair. Nothing here starts a game client.</summary>
internal static class RelayTestKit
{
    public const float TickRate = 72f;
    public const float TickDt = 1f / TickRate;
    public const uint Parity = 0xC0FFEE11;
    public const string Key = "correct horse battery staple";

    public static NetEntityState Player(int id, Vector3 origin, int health = 100) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin,
        Velocity = new Vector3(100, 0, 0), Health = health, Model = "models/player/erebus.iqm",
    };

    public static DemoHeaderInfo Header() => new()
    {
        BuildParity = Parity,
        TickRate = TickRate,
        MapName = "stormkeep",
        Gametype = "duel",
        Roster = { new DemoRosterEntry(1, "alpha", 0, "erebus", 0), new DemoRosterEntry(2, "bravo", 0, "erebus", 0) },
    };

    /// <summary>The scripted match at tick <paramref name="t"/>: player 1 runs along X, player 2 along Y until half time,
    /// then a projectile appears. Deterministic, so a relay viewer and a direct recording can be compared.</summary>
    public static Dictionary<int, NetEntityState> SceneAt(int t, int totalTicks)
    {
        var set = new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) };
        if (t < totalTicks / 2)
            set[2] = Player(2, new Vector3(0, t * 2f, 16), health: 100 - t % 50);
        else
            set[16384 + 7] = new NetEntityState { EntNum = 16384 + 7, Kind = NetEntityKind.Projectile, Origin = new Vector3(t, t, t) };
        return set;
    }

    public static float TimeAt(int t) => 10f + t * TickDt;

    /// <summary>A recognizable reliable event packet for tick <paramref name="t"/> (a chat print).</summary>
    public static byte[] EventAt(int t) => DemoEventIndex.EncodeChat($"tick {t}");

    public static void AssertSameSet(IReadOnlyDictionary<int, NetEntityState> want, IReadOnlyDictionary<int, NetEntityState> got,
        int remapOffset = DemoFormat.ReplayPlayerIdOffset)
    {
        Xunit.Assert.Equal(want.Count, got.Count);
        foreach (KeyValuePair<int, NetEntityState> kv in want)
        {
            int id = kv.Key < DemoFormat.LiveEntityIdBase ? kv.Key + remapOffset : kv.Key;
            Xunit.Assert.True(got.ContainsKey(id), $"entity {id} missing");
            NetEntityState g = got[id];
            g.Flags &= ~NetEntityFlags.Teleported;
            g.EntNum = kv.Value.EntNum;
            g.Owner = kv.Value.Owner;
            NetEntityState w = kv.Value;
            w.Flags &= ~NetEntityFlags.Teleported; // a seek-sampled reference carries it too
            EntityField diff = NetEntityState.Diff(w, g);
            Xunit.Assert.True(diff == EntityField.None,
                $"entity {id}: {diff} differs (want origin {kv.Value.Origin}, got {g.Origin})");
        }
    }

    public static Dictionary<int, NetEntityState> Sample(IReplayEntitySource source)
    {
        var into = new Dictionary<int, NetEntityState>();
        source.CopyEntities(into, 0f);
        return into;
    }
}

/// <summary>A stream that refuses to seek or report its position, like a pipe or a socket.</summary>
internal sealed class NonSeekableStream : Stream
{
    private readonly Stream _inner;

    public NonSeekableStream(Stream inner) => _inner = inner;

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 7)); // short reads, like a socket
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
}

/// <summary>An in-memory uplink: the match server's <see cref="IRelayLink"/> end and the relay's
/// <see cref="IRelayListenerTransport"/> end of one or more connections, delivering datagrams on the next poll.</summary>
internal sealed class LoopbackUplink : IRelayLinkFactory, IRelayListenerTransport
{
    private readonly Dictionary<int, Link> _links = new();
    private int _nextPeer = 100;

    /// <summary>The relay side (set by the test).</summary>
    public RelayIngest? Relay;

    /// <summary>Refuse connects (relay down).</summary>
    public bool Unreachable;

    /// <summary>The address connections claim to come from.</summary>
    public string ClientAddress = "203.0.113.5";

    public double Now;

    public int Connects { get; private set; }

    /// <summary>Datagrams relay → server, by type, for assertions.</summary>
    public readonly List<byte[]> ToServer = new();

    /// <summary>Datagrams server → relay as delivered, with the connection they came on, for assertions.</summary>
    public readonly List<(int Peer, byte[] Data)> ToRelay = new();

    /// <summary>Connections the relay aborted (closed at once, no event).</summary>
    public int Aborts { get; private set; }

    /// <summary>Open a connection from <paramref name="address"/> that never says anything (a slot squatter).</summary>
    public Link ConnectSilent(string address)
    {
        var link = new Link(this, _nextPeer++);
        _links[link.Peer] = link;
        Relay?.OnConnected(link.Peer, address, Now);
        return link;
    }

    public IRelayLink? Connect(string address)
    {
        Connects++;
        if (Unreachable)
            return null;
        var link = new Link(this, _nextPeer++);
        _links[link.Peer] = link;
        Relay?.OnConnected(link.Peer, ClientAddress, Now);
        return link;
    }

    public void Send(int peerId, ReadOnlySpan<byte> datagram)
    {
        if (_links.TryGetValue(peerId, out Link? l) && l.State != RelayLinkState.Closed)
        {
            byte[] copy = datagram.ToArray();
            l.Inbox.Add(copy);
            ToServer.Add(copy);
        }
    }

    public void Disconnect(int peerId)
    {
        if (_links.TryGetValue(peerId, out Link? l))
            l.PendingClose = true;
    }

    public void Abort(int peerId)
    {
        Aborts++;
        if (_links.TryGetValue(peerId, out Link? l))
            l.State = RelayLinkState.Closed; // like ENet's disconnect-now: no event back to the relay
    }

    /// <summary>A peer that ignores a graceful close (never acknowledges it): the relay must abort it.</summary>
    public bool IgnoreGracefulClose;

    /// <summary>Drop every link without a goodbye (a network failure).</summary>
    public void Sever()
    {
        foreach (Link l in _links.Values)
            if (l.State != RelayLinkState.Closed)
            {
                l.State = RelayLinkState.Closed;
                Relay?.OnDisconnected(l.Peer, Now);
            }
    }

    /// <summary>Deliver everything the server sent to the relay.</summary>
    public void DeliverToRelay()
    {
        foreach (Link l in new List<Link>(_links.Values))
        {
            List<byte[]> outbox = new(l.Outbox);
            l.Outbox.Clear();
            foreach (byte[] d in outbox)
                if (l.State != RelayLinkState.Closed)
                {
                    ToRelay.Add((l.Peer, d));
                    Relay?.OnPacket(l.Peer, d, Now);
                }
        }
    }

    public sealed class Link : IRelayLink
    {
        private readonly LoopbackUplink _owner;
        public readonly int Peer;
        public readonly List<byte[]> Inbox = new();   // relay → server
        public readonly List<byte[]> Outbox = new();  // server → relay
        public bool PendingClose;

        public Link(LoopbackUplink owner, int peer)
        {
            _owner = owner;
            Peer = peer;
        }

        public RelayLinkState State { get; set; } = RelayLinkState.Connected;

        public string RemoteAddress => "relay.test:26010";

        public void Send(ReadOnlySpan<byte> datagram)
        {
            if (State != RelayLinkState.Closed)
                Outbox.Add(datagram.ToArray());
        }

        public void Poll(List<byte[]> into)
        {
            into.AddRange(Inbox);
            Inbox.Clear();
            if (PendingClose && State != RelayLinkState.Closed && !_owner.IgnoreGracefulClose)
            {
                State = RelayLinkState.Closed;
                _owner.Relay?.OnDisconnected(Peer, _owner.Now);
            }
        }

        public void Close()
        {
            if (State == RelayLinkState.Closed)
                return;
            _owner.DeliverToRelay(); // flush what was queued (a Bye)
            State = RelayLinkState.Closed;
            _owner.Relay?.OnDisconnected(Peer, _owner.Now);
        }

        public void Dispose() => Close();
    }
}

/// <summary>A scripted match server for the uplink: cvars as fields.</summary>
internal sealed class FakeUplinkHost : IRelayUplinkHost
{
    public string UplinkAddress { get; set; } = "relay.test:26010";
    public string Key { get; set; } = RelayTestKit.Key;
    public RelayStreamConfig StreamConfig { get; set; } = RelayStreamConfig.FromCvars(0f, 0f, 0f);
    public DemoHeaderInfo BuildHeader()
    {
        DemoHeaderInfo header = RelayTestKit.Header();
        header.MapName = Map;
        return header;
    }

    public string ServerName { get; set; } = "Duel Final";
    public string Map { get; set; } = "stormkeep";
    public string Gametype => "duel";
}
