using System;
using System.Collections.Generic;

namespace VortexArena.Net.Transport;

/// <summary>
/// Shared constants for the Vortex authoritative client/server packet transport seam.
/// Kept Godot-free so pure-C# transports, composite servers, WebRTC adapters, and tests
/// share the exact same channel and peer-ID conventions as Godot's <c>NetTransport</c>.
/// </summary>
public static class NetTransportConstants
{
    /// <summary>Godot peer ID assigned to the server host itself; client peer IDs are always &gt; 1.</summary>
    public const int ServerPeerId = 1;

    /// <summary>Dedicated peer ID for an in-process listen-server local client bypassing UDP/ENet.</summary>
    public const int LocalLoopbackPeerId = 2_000_000_001;

    /// <summary>Broadcast target peer ID matching <c>Godot.MultiplayerPeer.TargetPeerBroadcast</c>.</summary>
    public const int TargetPeerBroadcast = 0;

    /// <summary>Ordered, reliable channel — handshake, spawns/removes, notifications, scores, mod frames.</summary>
    public const int ReliableChannel = 0;

    /// <summary>Unreliable, unordered channel — per-tick snapshots, input frames, fire-and-forget effects/sounds.</summary>
    public const int UnreliableChannel = 1;

    /// <summary>Total number of logical transport channels.</summary>
    public const int ChannelCount = 2;

    /// <summary>Maximum payload sent unreliably (matching <c>NetProtocol.MaxUnreliablePayload</c>).</summary>
    public const int MaxUnreliablePayload = 1350;
}

/// <summary>Underlying link kind backing an <see cref="INetClientTransport"/> or <see cref="INetServerTransport"/>.</summary>
public enum NetTransportKind
{
    Enet = 0,
    Loopback = 1,
    WebRtc = 2,
    Composite = 3,
}

/// <summary>
/// Snapshot of transport diagnostics surfaced by <c>net_input_trace</c> and scoreboard sampling.
/// Values of <c>-1</c> indicate that the metric is unavailable or the transport is not connected.
/// </summary>
public readonly record struct NetTransportStats(
    double Throttle,
    double ThrottleLimit,
    double Loss,
    double RttMs)
{
    public static readonly NetTransportStats Disconnected = new(-1, -1, -1, -1);

    public (double Throttle, double ThrottleLimit, double Loss, double Rtt) ToTuple()
        => (Throttle, ThrottleLimit, Loss, RttMs);
}

/// <summary>Zero-allocation span callback for received packets: <c>(sourcePeerId, channel, payload)</c>.</summary>
public delegate void NetPacketSpanHandler(int sourcePeerId, int channel, ReadOnlySpan<byte> payload);

/// <summary>
/// Base packet-transport contract shared by both client and server sides of Vortex's authoritative
/// protocol (ADR-0005 / ADR-0021). Preserves explicit main-thread <see cref="Poll"/> and
/// <see cref="Flush"/> ordering and allocation-free <see cref="ReadOnlySpan{T}"/> sends.
/// </summary>
public interface INetTransport : IDisposable
{
    /// <summary>Underlying transport family (ENet, in-process loopback, WebRTC, or composite).</summary>
    NetTransportKind Kind { get; }

    /// <summary>True once the underlying transport link/listener is up.</summary>
    bool IsActive { get; }

    /// <summary>Raised during <see cref="Poll"/> when a peer connects. Argument is the peer ID.</summary>
    event Action<int>? PeerConnected;

    /// <summary>Raised during <see cref="Poll"/> when a peer disconnects. Argument is the peer ID.</summary>
    event Action<int>? PeerDisconnected;

    /// <summary>Zero-allocation span callback for received packets during <see cref="Poll"/>.</summary>
    event NetPacketSpanHandler? PacketSpanReceived;

    /// <summary>
    /// Raised during <see cref="Poll"/> for each received packet: <c>(sourcePeerId, channel, payload)</c>.
    /// Callers must copy any bytes they retain past the callback.
    /// </summary>
    event Action<int, int, byte[]>? PacketReceived;

    /// <summary>Pump incoming network events, connection edges, and packets.</summary>
    void Poll();

    /// <summary>Push queued outgoing packets onto the wire without draining incoming traffic.</summary>
    void Flush();

    /// <summary>Queue <paramref name="payload"/> for delivery to <paramref name="targetPeerId"/>.</summary>
    void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable);
}

/// <summary>
/// Authoritative server-side packet transport contract (<c>ServerNet</c> seam).
/// Implementations include native ENet (<c>NetTransport.Server</c>), <see cref="WebRtcServerTransport"/>,
/// and <see cref="CompositeServerTransport"/> (combining ENet + WebRTC + local loopback under one server).
/// </summary>
public interface INetServerTransport : INetTransport
{
    /// <summary>Currently connected client peer IDs (excludes <see cref="NetTransportConstants.ServerPeerId"/>).</summary>
    IReadOnlyList<int> Peers { get; }

    /// <summary>Maximum simultaneous client connections permitted by this server transport.</summary>
    int MaxClients { get; }

    /// <summary>Broadcast <paramref name="payload"/> to every connected client peer.</summary>
    void Broadcast(ReadOnlySpan<byte> payload, bool reliable);

    /// <summary>Forcibly disconnect a client peer (<paramref name="now"/>=false allows queued reliable packets to flush).</summary>
    void Disconnect(int peerId, bool now = false);

    /// <summary>Connected peer's remote address string, or empty if unknown/disconnected.</summary>
    string RemoteAddress(int peerId);

    /// <summary>Smoothed round-trip time estimate in milliseconds, or <c>-1</c> if unavailable.</summary>
    int RoundTripMs(int peerId);

    /// <summary>Measured packet loss as a <c>0..1</c> fraction, or <c>0</c> if unavailable.</summary>
    float PacketLoss(int peerId);

    /// <summary>
    /// Attach an in-process local listen-server client bypassing external sockets while keeping any
    /// network listeners open for remote clients.
    /// </summary>
    INetClientTransport AttachLocalClient();
}

/// <summary>
/// Client-side packet transport contract (<c>ClientNet</c> seam).
/// Implementations include native ENet / loopback (<c>NetTransport.Client</c>) and
/// <see cref="WebRtcClientTransport"/>.
/// </summary>
public interface INetClientTransport : INetTransport
{
    /// <summary>True once the transport handshake is complete and both logical channels are open.</summary>
    bool IsConnected { get; }

    /// <summary>True while transport negotiation / signaling is still in progress.</summary>
    bool IsConnecting { get; }

    /// <summary>Payload bytes received since connecting (excluding transport headers/resends).</summary>
    long PayloadBytesIn { get; }

    /// <summary>Payload bytes sent since connecting (excluding transport headers/resends).</summary>
    long PayloadBytesOut { get; }

    /// <summary>Send <paramref name="payload"/> to the server on the reliable or unreliable channel.</summary>
    void SendToServer(ReadOnlySpan<byte> payload, bool reliable);

    /// <summary>Smoothed round-trip time to the server in milliseconds, or <c>-1</c> if unavailable.</summary>
    int RoundTripMs();

    /// <summary>Send a transport-level keepalive/ping probe when supported by the underlying link.</summary>
    void PingServer();

    /// <summary>Diagnostic transport stats (ENet throttle/loss/RTT or WebRTC equivalent).</summary>
    NetTransportStats GetStats();
}
