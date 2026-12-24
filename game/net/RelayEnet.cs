using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net.Relay;

namespace VortexArena.Game.Net;

/// <summary>
/// [T80 F2] The relay uplink over ENet, the same transport game clients use (planning/specs/demo-replay-and-spectator.md
/// §18.3): every uplink message is one reliable datagram. These adapters are the only Godot-side part of the uplink;
/// the protocol, the handshake, back-pressure and the relay's ingest are pure (<c>VortexArena.Net.Relay</c>) and
/// unit-tested over an in-memory link. Main thread only: ENet peers are not thread-safe.
/// </summary>
internal sealed class RelayEnetLinkFactory : IRelayLinkFactory
{
    /// <summary>The uplink port assumed when <c>sv_relay_uplink</c> names none.</summary>
    public const int DefaultUplinkPort = 26010;

    public IRelayLink? Connect(string address)
    {
        (string host, int port) = NetGame.ParseAddress(address, DefaultUplinkPort);
        NetTransport.Client? client = NetTransport.Client.Connect(host, port);
        return client is null ? null : new RelayEnetLink(client, $"{host}:{port}");
    }
}

/// <summary>[T80 F2] The match server's end of one uplink connection: an ENet client to the relay's uplink port.</summary>
internal sealed class RelayEnetLink : IRelayLink
{
    private readonly NetTransport.Client _client;
    private readonly List<byte[]> _received = new();
    private bool _connected;
    private bool _closed;
    private bool _disposed;
    private bool _sentBye;

    public RelayEnetLink(NetTransport.Client client, string address)
    {
        _client = client;
        RemoteAddress = address;
        _client.PeerConnected += _ => _connected = true;
        _client.PeerDisconnected += _ => _closed = true;
        _client.PacketReceived += (_, _, data) => _received.Add(data);
    }

    public string RemoteAddress { get; }

    public RelayLinkState State
    {
        get
        {
            if (_closed)
                return RelayLinkState.Closed;
            if (_client.IsConnected)
                return RelayLinkState.Connected;
            // A connect that failed (refused, timed out) ends Disconnected without ever connecting; a link that was
            // up and dropped ends the same way.
            return _client.IsConnecting && !_connected ? RelayLinkState.Connecting : RelayLinkState.Closed;
        }
    }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        if (_closed)
            return;
        _client.SendToServer(datagram, reliable: true);
        _sentBye = RelayCodec.PeekId(datagram) == RelayMessageId.Bye;
    }

    public void Poll(List<byte[]> into)
    {
        if (!_closed)
            _client.Poll();
        into.AddRange(_received);
        _received.Clear();
    }

    public void Close()
    {
        if (_disposed)
            return;
        _disposed = true;
        // ENet's immediate close can overtake even a flushed reliable packet. The listener
        // disconnects us on Bye; give it a bounded chance to consume the feed and finalize.
        if (_sentBye && _client.IsConnected)
        {
            _client.Flush();
            long deadline = System.Environment.TickCount64 + 150; // capture-audit: live match uplink shutdown only
            while (_client.IsConnected && System.Environment.TickCount64 < deadline) // capture-audit: bounds the Bye wait, never a replay clock
            {
                _client.Poll();
                if (_client.IsConnected)
                    System.Threading.Thread.Sleep(1);
            }
        }
        _closed = true;
        _client.Dispose();
    }

    public void Dispose() => Close();
}

/// <summary>
/// [T80 F2] The relay's end: an ENet server on the uplink port feeding <see cref="RelayIngest"/>. Separate from the
/// viewers' game port, so a match server's uplink never competes with viewers for slots, and the uplink port can be
/// firewalled to the match server's address alone.
/// </summary>
internal sealed class RelayEnetListener : IRelayListenerTransport, IDisposable
{
    /// <summary>Uplink connections at once: the one stream, a reconnect racing the old link's timeout, and headroom so
    /// strangers cannot fill the port. RelayIngest refuses an unwanted address on connect, caps open handshakes per
    /// network and throttles networks whose connections stay silent, so each stranger holds a slot only briefly; the
    /// headroom means it takes many networks at once, not one, to crowd the real match server out.</summary>
    public const int MaxConnections = 32;

    private readonly NetTransport.Server _server;
    private RelayIngest? _ingest;
    private Func<double>? _clock;

    private RelayEnetListener(NetTransport.Server server) => _server = server;

    /// <summary>Listen on <paramref name="port"/>, or null (logged) when it cannot be bound.</summary>
    public static RelayEnetListener? Start(int port)
    {
        if (!NetTransport.Server.IsPortFree(port))
        {
            GD.PrintErr($"[relay] uplink port UDP {port} is already in use");
            return null;
        }
        NetTransport.Server? server = NetTransport.Server.Start(port, MaxConnections);
        return server is null ? null : new RelayEnetListener(server);
    }

    /// <summary>Route this listener's connections into <paramref name="ingest"/>, timed by <paramref name="clock"/>.</summary>
    public void Attach(RelayIngest ingest, Func<double> clock)
    {
        _ingest = ingest;
        _clock = clock;
        _server.PeerConnected += id => _ingest?.OnConnected(id, _server.RemoteAddress(id), _clock!());
        _server.PeerDisconnected += id => _ingest?.OnDisconnected(id, _clock!());
        _server.PacketReceived += (id, _, data) => _ingest?.OnPacket(id, data, _clock!());
    }

    public void Poll() => _server.Poll();

    public void Send(int peerId, ReadOnlySpan<byte> datagram) => _server.Send(peerId, datagram, reliable: true);

    public void Disconnect(int peerId) => _server.Disconnect(peerId);

    public void Abort(int peerId) => _server.Disconnect(peerId, now: true);

    public void Dispose()
    {
        _ingest = null;
        _server.Dispose();
    }
}
