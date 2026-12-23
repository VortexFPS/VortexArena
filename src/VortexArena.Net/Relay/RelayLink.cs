using System;
using System.Collections.Generic;

namespace VortexArena.Net.Relay;

/// <summary>Where one uplink connection stands.</summary>
public enum RelayLinkState : byte
{
    Connecting,
    Connected,
    Closed,
}

/// <summary>
/// [T80 F2] One uplink connection, transport-agnostic: reliable, ordered datagrams both ways. The game host implements
/// it over ENet (<c>game/net/RelayEnetLink.cs</c>); tests use an in-memory pair. Everything above it (handshake,
/// back-pressure, reconnect, the relay's ingest) is pure and unit-tested. All calls on one thread (the host's main
/// thread: ENet peers are not thread-safe).
/// </summary>
public interface IRelayLink : IDisposable
{
    RelayLinkState State { get; }

    /// <summary>The far end's address, for logs and per-address throttling.</summary>
    string RemoteAddress { get; }

    /// <summary>Queue one reliable datagram. Ignored once closed.</summary>
    void Send(ReadOnlySpan<byte> datagram);

    /// <summary>Pump the transport and move everything received since the last call into <paramref name="into"/>.</summary>
    void Poll(List<byte[]> into);

    /// <summary>Close (flushing what can be flushed). Idempotent.</summary>
    void Close();
}

/// <summary>Opens uplink connections (the server side dials the relay).</summary>
public interface IRelayLinkFactory
{
    /// <summary>Start connecting to <paramref name="address"/> (<c>host:port</c>). Null when the address cannot even be
    /// tried (unresolvable, malformed); the uplink then backs off as for a failed attempt.</summary>
    IRelayLink? Connect(string address);
}
