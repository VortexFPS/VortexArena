using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Net.Transport;

public enum WebRtcChannelState
{
    Connecting = 0,
    Open = 1,
    Closing = 2,
    Closed = 3,
}

public enum WebRtcConnectionState
{
    New = 0,
    Connecting = 1,
    Connected = 2,
    Disconnected = 3,
    Failed = 4,
    Closed = 5,
}

/// <summary>Result of probing whether WebRTC peer connections can initialize on the current runtime/host.</summary>
public readonly record struct WebRtcAvailability(bool IsAvailable, string? Reason = null)
{
    public static readonly WebRtcAvailability Available = new(true, null);
    public static WebRtcAvailability Unavailable(string reason) => new(false, reason);
}

/// <summary>Low-level binary WebRTC data channel abstraction (Godot <c>WebRtcDataChannel</c> or test fake).</summary>
public interface IWebRtcDataChannel : IDisposable
{
    string Label { get; }
    int Id { get; }
    bool IsOrdered { get; }
    int? MaxRetransmits { get; }
    WebRtcChannelState ReadyState { get; }
    int AvailablePacketCount { get; }

    void Poll();
    bool TryGetPacket(out byte[] packet);
    bool Send(ReadOnlySpan<byte> payload);
    void Close();
}

/// <summary>
/// Low-level WebRTC peer connection abstraction (Godot <c>WebRtcPeerConnection</c> or test fake).
/// </summary>
public interface IWebRtcPeerSession : IDisposable
{
    WebRtcConnectionState ConnectionState { get; }
    string RemoteAddress { get; }
    int RoundTripMs { get; }
    float PacketLoss { get; }

    event Action<string, string>? SessionDescriptionCreated;
    event Action<WebRtcIceCandidateMessage>? IceCandidateCreated;

    bool Initialize(IReadOnlyList<IceServerConfig> iceServers, out string? error);
    IWebRtcDataChannel CreateDataChannel(WebRtcDataChannelOptions options);
    bool CreateOffer();
    bool SetRemoteDescription(string sdpType, string sdp);
    bool AddIceCandidate(WebRtcIceCandidateMessage candidate);
    void Poll();
    void Close();
}

/// <summary>Factory that probes WebRTC availability and creates <see cref="IWebRtcPeerSession"/> instances.</summary>
public interface IWebRtcPeerSessionFactory
{
    WebRtcAvailability ProbeAvailability();
    IWebRtcPeerSession? CreateSession(string remoteAddress = "");
}

/// <summary>
/// Client-side Vortex transport over WebRTC (<see cref="INetClientTransport"/>):
/// negotiates SDP/ICE through <see cref="IWebRtcSignalingClient"/> and carries Vortex packets across
/// two negotiated binary data channels (<see cref="WebRtcChannelSpec.ReliableOptions"/> and
/// <see cref="WebRtcChannelSpec.UnreliableOptions"/>).
/// </summary>
public sealed class WebRtcClientTransport : INetClientTransport
{
    private readonly IWebRtcPeerSession _session;
    private readonly IWebRtcSignalingClient _signaling;
    private readonly IWebRtcDataChannel _reliableChannel;
    private readonly IWebRtcDataChannel _unreliableChannel;
    private readonly uint _protocolVersion;
    private readonly int _connectTimeoutMs;
    private readonly int _icePollIntervalMs;
    private readonly Stopwatch _age = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<WebRtcIceCandidateMessage> _outgoingIce = new();
    private readonly Queue<WebRtcIceCandidateMessage> _incomingIce = new();

    private string? _sessionId;
    private string? _pendingRemoteSdpType;
    private string? _pendingRemoteSdp;
    private bool _offerStarted;
    private bool _signalingFailed;
    private bool _connectedRaised;
    private bool _disconnectedRaised;
    private bool _iceExchangeInFlight;
    private long _lastIceExchangeMs;
    private bool _disposed;

    private WebRtcClientTransport(
        IWebRtcPeerSession session,
        IWebRtcSignalingClient signaling,
        IWebRtcDataChannel reliable,
        IWebRtcDataChannel unreliable,
        uint protocolVersion,
        int connectTimeoutMs,
        int icePollIntervalMs)
    {
        _session = session;
        _signaling = signaling;
        _reliableChannel = reliable;
        _unreliableChannel = unreliable;
        _protocolVersion = protocolVersion;
        _connectTimeoutMs = Math.Max(500, connectTimeoutMs);
        _icePollIntervalMs = Math.Max(25, icePollIntervalMs);

        _session.SessionDescriptionCreated += OnLocalDescriptionCreated;
        _session.IceCandidateCreated += OnLocalIceCandidateCreated;
    }

    public static WebRtcClientTransport? Connect(
        IWebRtcPeerSessionFactory factory,
        IWebRtcSignalingClient signaling,
        IReadOnlyList<IceServerConfig> iceServers,
        uint protocolVersion,
        out string? error,
        int connectTimeoutMs = 15_000,
        int icePollIntervalMs = 200)
    {
        error = null;
        if (factory is null)
        {
            error = "WebRTC session factory is null.";
            return null;
        }
        WebRtcAvailability avail = factory.ProbeAvailability();
        if (!avail.IsAvailable)
        {
            error = avail.Reason ?? "WebRTC is unavailable on this runtime.";
            return null;
        }
        IWebRtcPeerSession? session = factory.CreateSession();
        if (session is null)
        {
            error = "WebRTC peer session could not be created.";
            return null;
        }
        if (!session.Initialize(iceServers, out string? initErr))
        {
            session.Dispose();
            error = initErr ?? "WebRTC peer initialization failed.";
            return null;
        }

        IWebRtcDataChannel reliable;
        IWebRtcDataChannel unreliable;
        try
        {
            reliable = session.CreateDataChannel(WebRtcChannelSpec.ReliableOptions);
            unreliable = session.CreateDataChannel(WebRtcChannelSpec.UnreliableOptions);
        }
        catch (Exception ex)
        {
            session.Dispose();
            error = $"WebRTC data channel setup failed: {ex.Message}";
            return null;
        }

        var transport = new WebRtcClientTransport(
            session, signaling, reliable, unreliable, protocolVersion, connectTimeoutMs, icePollIntervalMs);

        if (!session.CreateOffer())
        {
            transport.Dispose();
            error = "WebRTC CreateOffer failed.";
            return null;
        }

        return transport;
    }

    public NetTransportKind Kind => NetTransportKind.WebRtc;
    public string? LastError { get; private set; }
    public string? SignalingSessionId => _sessionId;

    private bool BothChannelsOpen
        => !_disposed
           && _reliableChannel.ReadyState == WebRtcChannelState.Open
           && _unreliableChannel.ReadyState == WebRtcChannelState.Open;

    private bool HasFailedOrClosed
        => _disposed
           || _signalingFailed
           || _session.ConnectionState is WebRtcConnectionState.Failed or WebRtcConnectionState.Closed
           || _reliableChannel.ReadyState == WebRtcChannelState.Closed
           || _unreliableChannel.ReadyState == WebRtcChannelState.Closed;

    public bool IsConnected => !HasFailedOrClosed && BothChannelsOpen;

    public bool IsConnecting => !HasFailedOrClosed && !BothChannelsOpen;

    public bool IsActive => !HasFailedOrClosed && (IsConnected || IsConnecting);

    public long PayloadBytesIn { get; private set; }
    public long PayloadBytesOut { get; private set; }

    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    public event NetPacketSpanHandler? PacketSpanReceived;
    public event Action<int, int, byte[]>? PacketReceived;

    public void Poll()
    {
        if (_disposed) return;

        ApplyPendingSignalingOnMainThread();
        _session.Poll();
        _reliableChannel.Poll();
        _unreliableChannel.Poll();

        if (!BothChannelsOpen && !_connectedRaised && _age.ElapsedMilliseconds >= _connectTimeoutMs)
        {
            LastError ??= $"WebRTC connect timed out after {_connectTimeoutMs} ms.";
            _signalingFailed = true;
        }

        MaybeTriggerIceExchange();

        if (HasFailedOrClosed)
        {
            if (_connectedRaised && !_disconnectedRaised)
            {
                _disconnectedRaised = true;
                PeerDisconnected?.Invoke(NetTransportConstants.ServerPeerId);
            }
            return;
        }

        if (BothChannelsOpen && !_connectedRaised)
        {
            _connectedRaised = true;
            PeerConnected?.Invoke(NetTransportConstants.ServerPeerId);
        }

        if (_connectedRaised)
        {
            DrainChannel(_reliableChannel, NetTransportConstants.ReliableChannel);
            DrainChannel(_unreliableChannel, NetTransportConstants.UnreliableChannel);
        }
    }

    public void Flush()
    {
        // WebRTC data channel sends are submitted immediately to SCTP/DTLS on Send; Poll pumps state.
    }

    public void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
    {
        if (!IsConnected || payload.IsEmpty) return;
        IWebRtcDataChannel ch = reliable ? _reliableChannel : _unreliableChannel;
        if (ch.Send(payload))
            PayloadBytesOut += payload.Length;
    }

    public void SendToServer(ReadOnlySpan<byte> payload, bool reliable)
        => Send(NetTransportConstants.ServerPeerId, payload, reliable);

    public int RoundTripMs() => IsConnected ? _session.RoundTripMs : -1;

    public void PingServer()
    {
        // ICE consent freshness / STUN keepalives maintain WebRTC liveness without injecting bytes onto the
        // Vortex protocol stream.
    }

    public NetTransportStats GetStats()
    {
        if (!IsConnected) return NetTransportStats.Disconnected;
        return new NetTransportStats(
            Throttle: 32,
            ThrottleLimit: 32,
            Loss: _session.PacketLoss,
            RttMs: _session.RoundTripMs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.SessionDescriptionCreated -= OnLocalDescriptionCreated;
        _session.IceCandidateCreated -= OnLocalIceCandidateCreated;
        if (_sessionId is { Length: > 0 } sid)
            _ = _signaling.CloseSessionAsync(sid);
        _reliableChannel.Close();
        _unreliableChannel.Close();
        _reliableChannel.Dispose();
        _unreliableChannel.Dispose();
        _session.Close();
        _session.Dispose();
    }

    private void DrainChannel(IWebRtcDataChannel channel, int logicalChannel)
    {
        while (channel.AvailablePacketCount > 0 && channel.TryGetPacket(out byte[] packet))
        {
            if (packet.Length > 0)
            {
                PayloadBytesIn += packet.Length;
                PacketSpanReceived?.Invoke(NetTransportConstants.ServerPeerId, logicalChannel, packet);
                PacketReceived?.Invoke(NetTransportConstants.ServerPeerId, logicalChannel, packet);
            }
        }
    }

    private void OnLocalDescriptionCreated(string sdpType, string sdp)
    {
        if (_disposed || _offerStarted) return;
        _offerStarted = true;

        WebRtcIceCandidateMessage[] initialIce;
        lock (_gate)
        {
            initialIce = _outgoingIce.Count > 0 ? _outgoingIce.ToArray() : [];
            _outgoingIce.Clear();
        }

        var offer = new WebRtcOfferRequest(sdpType, sdp, _protocolVersion, initialIce.Length > 0 ? initialIce : null);
        _ = SubmitOfferAsync(offer);
    }

    private async Task SubmitOfferAsync(WebRtcOfferRequest offer)
    {
        try
        {
            WebRtcAnswerResponse answer = await _signaling.SendOfferAsync(offer).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(answer.Error) || string.IsNullOrEmpty(answer.Sdp))
            {
                LastError = answer.Error ?? "Empty SDP answer from server.";
                _signalingFailed = true;
                return;
            }
            lock (_gate)
            {
                _sessionId = answer.SessionId;
                _pendingRemoteSdpType = string.IsNullOrEmpty(answer.SdpType) ? "answer" : answer.SdpType;
                _pendingRemoteSdp = answer.Sdp;
                if (answer.IceCandidates is not null)
                {
                    for (int i = 0; i < answer.IceCandidates.Length; i++)
                        _incomingIce.Enqueue(answer.IceCandidates[i]);
                }
            }
        }
        catch (Exception ex)
        {
            LastError = $"WebRTC offer signaling failed: {ex.Message}";
            _signalingFailed = true;
        }
    }

    private void OnLocalIceCandidateCreated(WebRtcIceCandidateMessage candidate)
    {
        if (_disposed) return;
        lock (_gate)
            _outgoingIce.Add(candidate);
    }

    private void ApplyPendingSignalingOnMainThread()
    {
        string? sdpType = null;
        string? sdp = null;
        List<WebRtcIceCandidateMessage>? remoteIce = null;

        lock (_gate)
        {
            if (_pendingRemoteSdp is not null)
            {
                sdpType = _pendingRemoteSdpType;
                sdp = _pendingRemoteSdp;
                _pendingRemoteSdpType = null;
                _pendingRemoteSdp = null;
            }
            if (_incomingIce.Count > 0)
            {
                remoteIce = new List<WebRtcIceCandidateMessage>(_incomingIce.Count);
                while (_incomingIce.Count > 0)
                    remoteIce.Add(_incomingIce.Dequeue());
            }
        }

        if (sdp is not null && !_session.SetRemoteDescription(sdpType!, sdp))
        {
            LastError = "WebRTC SetRemoteDescription failed.";
            _signalingFailed = true;
            return;
        }
        if (remoteIce is not null)
        {
            for (int i = 0; i < remoteIce.Count; i++)
                _session.AddIceCandidate(remoteIce[i]);
        }
    }

    private void MaybeTriggerIceExchange()
    {
        if (_disposed || _signalingFailed || _sessionId is null || _iceExchangeInFlight)
            return;

        long nowMs = _age.ElapsedMilliseconds;
        bool hasOutgoing;
        lock (_gate)
            hasOutgoing = _outgoingIce.Count > 0;

        if (!hasOutgoing && (BothChannelsOpen || nowMs - _lastIceExchangeMs < _icePollIntervalMs))
            return;

        WebRtcIceCandidateMessage[] batch;
        lock (_gate)
        {
            batch = _outgoingIce.Count > 0 ? _outgoingIce.ToArray() : [];
            _outgoingIce.Clear();
        }
        _iceExchangeInFlight = true;
        _lastIceExchangeMs = nowMs;
        string sid = _sessionId;
        _ = RunIceExchangeAsync(sid, batch);
    }

    private async Task RunIceExchangeAsync(string sessionId, WebRtcIceCandidateMessage[] outgoing)
    {
        try
        {
            WebRtcIcePollResponse resp = await _signaling.ExchangeIceCandidatesAsync(sessionId, outgoing).ConfigureAwait(false);
            lock (_gate)
            {
                if (resp.Closed)
                    _signalingFailed = true;
                if (resp.Candidates is not null)
                {
                    for (int i = 0; i < resp.Candidates.Length; i++)
                        _incomingIce.Enqueue(resp.Candidates[i]);
                }
            }
        }
        catch (Exception ex)
        {
            if (!BothChannelsOpen)
            {
                LastError = $"WebRTC ICE signaling failed: {ex.Message}";
                _signalingFailed = true;
            }
        }
        finally
        {
            _iceExchangeInFlight = false;
        }
    }
}

/// <summary>
/// Server-side Vortex transport over WebRTC (<see cref="INetServerTransport"/>): accepts browser client
/// SDP offers via HTTPS signaling, manages per-client <see cref="IWebRtcPeerSession"/>s with negotiated
/// reliable + unreliable binary channels, and feeds peers into <see cref="CompositeServerTransport"/> (or
/// directly into <c>ServerNet</c>).
/// </summary>
public sealed class WebRtcServerTransport : INetServerTransport
{
    private sealed class PeerSlot
    {
        public required int PeerId;
        public required string SessionId;
        public required string RemoteAddress;
        public required IWebRtcPeerSession Session;
        public required IWebRtcDataChannel Reliable;
        public required IWebRtcDataChannel Unreliable;
        public readonly List<WebRtcIceCandidateMessage> LocalIce = new();
        public readonly Stopwatch Age = Stopwatch.StartNew();
        public string? AnswerSdpType;
        public string? AnswerSdp;
        public bool ConnectedEmitted;
        public bool Closing;
    }

    private readonly IWebRtcPeerSessionFactory _factory;
    private readonly IReadOnlyList<IceServerConfig> _iceServers;
    private readonly int _handshakeTimeoutMs;
    private readonly object _gate = new();
    private readonly Dictionary<int, PeerSlot> _byPeerId = new();
    private readonly Dictionary<string, PeerSlot> _bySessionId = new(StringComparer.Ordinal);
    private readonly List<int> _connectedPeers = new();
    private readonly List<PeerSlot> _pollScratch = new();
    private int _nextPeerId = 2;
    private bool _disposed;

    public WebRtcServerTransport(
        IWebRtcPeerSessionFactory factory,
        IReadOnlyList<IceServerConfig> iceServers,
        int maxClients = 32,
        int handshakeTimeoutMs = 15_000)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _iceServers = iceServers ?? [];
        MaxClients = Math.Max(1, maxClients);
        _handshakeTimeoutMs = Math.Max(1_000, handshakeTimeoutMs);
    }

    public static WebRtcServerTransport? TryCreate(
        IWebRtcPeerSessionFactory factory,
        IReadOnlyList<IceServerConfig> iceServers,
        int maxClients,
        out string? unavailableReason,
        int handshakeTimeoutMs = 15_000)
    {
        unavailableReason = null;
        if (factory is null)
        {
            unavailableReason = "WebRTC session factory is null.";
            return null;
        }
        WebRtcAvailability avail = factory.ProbeAvailability();
        if (!avail.IsAvailable)
        {
            unavailableReason = avail.Reason ?? "WebRTC is unavailable on this host.";
            return null;
        }
        return new WebRtcServerTransport(factory, iceServers, maxClients, handshakeTimeoutMs);
    }

    public NetTransportKind Kind => NetTransportKind.WebRtc;
    public bool IsActive => !_disposed;
    public IReadOnlyList<int> Peers => _connectedPeers;
    public int MaxClients { get; }

    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    public event NetPacketSpanHandler? PacketSpanReceived;
    public event Action<int, int, byte[]>? PacketReceived;

    /// <summary>
    /// Accept an incoming browser SDP offer (from the HTTPS signaling endpoint), initialize a WebRTC peer
    /// session with the two negotiated channels, and return the SDP answer + session ID.
    /// </summary>
    public WebRtcAnswerResponse AcceptOffer(WebRtcOfferRequest offer, string remoteAddress = "")
    {
        if (_disposed)
            return new WebRtcAnswerResponse("", "", "", Error: "WebRTC server transport is closed.");
        if (offer is null || string.IsNullOrEmpty(offer.Sdp))
            return new WebRtcAnswerResponse("", "", "", Error: "Missing SDP offer.");

        lock (_gate)
        {
            if (_byPeerId.Count >= MaxClients)
                return new WebRtcAnswerResponse("", "", "", Error: "Server WebRTC capacity reached.");
        }

        IWebRtcPeerSession? session = _factory.CreateSession(remoteAddress);
        if (session is null)
            return new WebRtcAnswerResponse("", "", "", Error: "WebRTC peer creation failed.");
        if (!session.Initialize(_iceServers, out string? initErr))
        {
            session.Dispose();
            return new WebRtcAnswerResponse("", "", "", Error: initErr ?? "WebRTC peer initialization failed.");
        }

        IWebRtcDataChannel reliable;
        IWebRtcDataChannel unreliable;
        try
        {
            reliable = session.CreateDataChannel(WebRtcChannelSpec.ReliableOptions);
            unreliable = session.CreateDataChannel(WebRtcChannelSpec.UnreliableOptions);
        }
        catch (Exception ex)
        {
            session.Dispose();
            return new WebRtcAnswerResponse("", "", "", Error: $"Data channel setup failed: {ex.Message}");
        }

        int peerId;
        string sessionId = Guid.NewGuid().ToString("N");
        var slot = new PeerSlot
        {
            PeerId = 0,
            SessionId = sessionId,
            RemoteAddress = remoteAddress,
            Session = session,
            Reliable = reliable,
            Unreliable = unreliable,
        };

        session.SessionDescriptionCreated += (type, sdp) =>
        {
            lock (_gate)
            {
                slot.AnswerSdpType = type;
                slot.AnswerSdp = sdp;
            }
        };
        session.IceCandidateCreated += candidate =>
        {
            lock (_gate)
                slot.LocalIce.Add(candidate);
        };

        if (!session.SetRemoteDescription(string.IsNullOrEmpty(offer.SdpType) ? "offer" : offer.SdpType, offer.Sdp))
        {
            DisposeSlot(slot);
            return new WebRtcAnswerResponse("", "", "", Error: "SetRemoteDescription failed for offer.");
        }
        if (offer.IceCandidates is not null)
        {
            for (int i = 0; i < offer.IceCandidates.Length; i++)
                session.AddIceCandidate(offer.IceCandidates[i]);
        }

        // Pump once so synchronous backends emit the local SDP answer immediately.
        session.Poll();

        string? answerType;
        string? answerSdp;
        WebRtcIceCandidateMessage[] initialIce;
        lock (_gate)
        {
            answerType = slot.AnswerSdpType;
            answerSdp = slot.AnswerSdp;
            initialIce = slot.LocalIce.Count > 0 ? slot.LocalIce.ToArray() : [];
            slot.LocalIce.Clear();

            if (string.IsNullOrEmpty(answerSdp))
            {
                DisposeSlot(slot);
                return new WebRtcAnswerResponse("", "", "", Error: "WebRTC peer did not generate an SDP answer.");
            }

            peerId = AllocatePeerIdLocked();
            slot.PeerId = peerId;
            _byPeerId[peerId] = slot;
            _bySessionId[sessionId] = slot;
        }

        return new WebRtcAnswerResponse(
            SessionId: sessionId,
            SdpType: string.IsNullOrEmpty(answerType) ? "answer" : answerType,
            Sdp: answerSdp,
            IceCandidates: initialIce.Length > 0 ? initialIce : null,
            IceServers: _iceServers.Count > 0 ? [.. _iceServers] : null);
    }

    /// <summary>Exchange trickle ICE candidates for an active signaling session.</summary>
    public WebRtcIcePollResponse ExchangeIceCandidates(
        string sessionId,
        IReadOnlyList<WebRtcIceCandidateMessage>? remoteCandidates)
    {
        PeerSlot? slot;
        lock (_gate)
        {
            if (_disposed || !_bySessionId.TryGetValue(sessionId, out slot))
                return new WebRtcIcePollResponse([], Closed: true);
        }

        if (remoteCandidates is not null)
        {
            for (int i = 0; i < remoteCandidates.Count; i++)
                slot.Session.AddIceCandidate(remoteCandidates[i]);
        }

        lock (_gate)
        {
            WebRtcIceCandidateMessage[] outgoing = slot.LocalIce.Count > 0 ? slot.LocalIce.ToArray() : [];
            slot.LocalIce.Clear();
            return new WebRtcIcePollResponse(outgoing, Closed: slot.Closing);
        }
    }

    public bool CloseSignalingSession(string sessionId)
    {
        PeerSlot? slot;
        lock (_gate)
        {
            if (!_bySessionId.TryGetValue(sessionId, out slot))
                return false;
            slot.Closing = true;
        }
        return true;
    }

    public void Poll()
    {
        if (_disposed) return;

        _pollScratch.Clear();
        lock (_gate)
        {
            foreach (PeerSlot s in _byPeerId.Values)
                _pollScratch.Add(s);
        }

        for (int i = 0; i < _pollScratch.Count; i++)
        {
            PeerSlot slot = _pollScratch[i];
            slot.Session.Poll();
            slot.Reliable.Poll();
            slot.Unreliable.Poll();

            bool bothOpen = slot.Reliable.ReadyState == WebRtcChannelState.Open
                            && slot.Unreliable.ReadyState == WebRtcChannelState.Open;
            bool timedOut = !slot.ConnectedEmitted && slot.Age.ElapsedMilliseconds >= _handshakeTimeoutMs;
            bool closed = slot.Closing
                          || timedOut
                          || slot.Session.ConnectionState is WebRtcConnectionState.Failed or WebRtcConnectionState.Closed
                          || slot.Reliable.ReadyState == WebRtcChannelState.Closed
                          || slot.Unreliable.ReadyState == WebRtcChannelState.Closed;

            if (closed)
            {
                RemoveAndEmitDisconnect(slot);
                continue;
            }

            if (bothOpen && !slot.ConnectedEmitted)
            {
                slot.ConnectedEmitted = true;
                _connectedPeers.Add(slot.PeerId);
                PeerConnected?.Invoke(slot.PeerId);
            }

            if (slot.ConnectedEmitted)
            {
                DrainSlotChannel(slot, slot.Reliable, NetTransportConstants.ReliableChannel);
                DrainSlotChannel(slot, slot.Unreliable, NetTransportConstants.UnreliableChannel);
            }
        }
        _pollScratch.Clear();
    }

    public void Flush()
    {
        // SCTP/DTLS sends are dispatched directly on Send.
    }

    public void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
    {
        if (_disposed || payload.IsEmpty) return;
        if (targetPeerId == NetTransportConstants.TargetPeerBroadcast)
        {
            Broadcast(payload, reliable);
            return;
        }

        PeerSlot? slot;
        lock (_gate)
            _byPeerId.TryGetValue(targetPeerId, out slot);

        if (slot is null || !slot.ConnectedEmitted || slot.Closing)
            return;

        IWebRtcDataChannel ch = reliable ? slot.Reliable : slot.Unreliable;
        if (ch.ReadyState == WebRtcChannelState.Open)
            ch.Send(payload);
    }

    public void Broadcast(ReadOnlySpan<byte> payload, bool reliable)
    {
        if (_disposed || payload.IsEmpty) return;
        for (int i = 0; i < _connectedPeers.Count; i++)
            Send(_connectedPeers[i], payload, reliable);
    }

    public void Disconnect(int peerId, bool now = false)
    {
        PeerSlot? slot;
        lock (_gate)
        {
            if (!_byPeerId.TryGetValue(peerId, out slot))
                return;
            slot.Closing = true;
        }
        if (now)
            RemoveAndEmitDisconnect(slot);
    }

    public string RemoteAddress(int peerId)
    {
        lock (_gate)
            return _byPeerId.TryGetValue(peerId, out PeerSlot? slot) ? slot.RemoteAddress : string.Empty;
    }

    public int RoundTripMs(int peerId)
    {
        lock (_gate)
            return _byPeerId.TryGetValue(peerId, out PeerSlot? slot) && slot.ConnectedEmitted ? slot.Session.RoundTripMs : -1;
    }

    public float PacketLoss(int peerId)
    {
        lock (_gate)
            return _byPeerId.TryGetValue(peerId, out PeerSlot? slot) && slot.ConnectedEmitted ? slot.Session.PacketLoss : 0f;
    }

    public INetClientTransport AttachLocalClient()
        => throw new NotSupportedException("WebRtcServerTransport does not own an in-process loopback client; compose with NetTransport.Server.");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PeerSlot[] all;
        lock (_gate)
        {
            all = new PeerSlot[_byPeerId.Count];
            _byPeerId.Values.CopyTo(all, 0);
            _byPeerId.Clear();
            _bySessionId.Clear();
        }
        _connectedPeers.Clear();
        for (int i = 0; i < all.Length; i++)
            DisposeSlot(all[i]);
    }

    private void DrainSlotChannel(PeerSlot slot, IWebRtcDataChannel ch, int logicalChannel)
    {
        while (ch.AvailablePacketCount > 0 && ch.TryGetPacket(out byte[] packet))
        {
            if (packet.Length > 0)
            {
                PacketSpanReceived?.Invoke(slot.PeerId, logicalChannel, packet);
                PacketReceived?.Invoke(slot.PeerId, logicalChannel, packet);
            }
        }
    }

    private void RemoveAndEmitDisconnect(PeerSlot slot)
    {
        bool removed;
        lock (_gate)
        {
            removed = _byPeerId.Remove(slot.PeerId);
            _bySessionId.Remove(slot.SessionId);
        }
        if (!removed) return;

        bool wasConnected = slot.ConnectedEmitted;
        _connectedPeers.Remove(slot.PeerId);
        DisposeSlot(slot);
        if (wasConnected)
            PeerDisconnected?.Invoke(slot.PeerId);
    }

    private int AllocatePeerIdLocked()
    {
        while (true)
        {
            int id = _nextPeerId++;
            if (_nextPeerId >= NetTransportConstants.LocalLoopbackPeerId - 1 || _nextPeerId < 2)
                _nextPeerId = 2;
            if (id > NetTransportConstants.ServerPeerId
                && id != NetTransportConstants.LocalLoopbackPeerId
                && !_byPeerId.ContainsKey(id))
                return id;
        }
    }

    private static void DisposeSlot(PeerSlot slot)
    {
        slot.Reliable.Close();
        slot.Unreliable.Close();
        slot.Reliable.Dispose();
        slot.Unreliable.Dispose();
        slot.Session.Close();
        slot.Session.Dispose();
    }
}

/// <summary>Client transport selection policy covering direct, fallback, WebRTC-only, and no-WebRTC hosts.</summary>
public enum ClientConnectStrategy
{
    DirectEnetOnly = 0,
    WebRtcOnly = 1,
    DirectThenWebRtcFallback = 2,
    WebRtcThenDirectFallback = 3,
}

public readonly record struct ClientConnectOutcome(
    INetClientTransport? Transport,
    NetTransportKind? SelectedKind,
    bool UsedFallback,
    string? Error);

/// <summary>
/// Selects and constructs an <see cref="INetClientTransport"/> according to <see cref="ClientConnectStrategy"/>,
/// surfacing deterministic fallback and no-WebRTC diagnostics and supporting repeated calls on <c>Reconnect()</c>.
/// </summary>
public static class ClientTransportConnector
{
    public static ClientConnectOutcome Connect(
        ClientConnectStrategy strategy,
        Func<INetClientTransport?>? tryDirectEnet,
        Func<(INetClientTransport? Transport, string? Error)>? tryWebRtc)
    {
        switch (strategy)
        {
            case ClientConnectStrategy.DirectEnetOnly:
                return TryDirect(tryDirectEnet, usedFallback: false);

            case ClientConnectStrategy.WebRtcOnly:
                return TryWebRtc(tryWebRtc, usedFallback: false);

            case ClientConnectStrategy.DirectThenWebRtcFallback:
            {
                ClientConnectOutcome direct = TryDirect(tryDirectEnet, usedFallback: false);
                if (direct.Transport is not null)
                    return direct;
                ClientConnectOutcome fallback = TryWebRtc(tryWebRtc, usedFallback: true);
                return fallback.Transport is not null
                    ? fallback
                    : new ClientConnectOutcome(null, null, true, $"Direct failed ({direct.Error}); WebRTC fallback failed ({fallback.Error}).");
            }

            case ClientConnectStrategy.WebRtcThenDirectFallback:
            {
                ClientConnectOutcome rtc = TryWebRtc(tryWebRtc, usedFallback: false);
                if (rtc.Transport is not null)
                    return rtc;
                ClientConnectOutcome fallback = TryDirect(tryDirectEnet, usedFallback: true);
                return fallback.Transport is not null
                    ? fallback
                    : new ClientConnectOutcome(null, null, true, $"WebRTC failed ({rtc.Error}); direct fallback failed ({fallback.Error}).");
            }

            default:
                return new ClientConnectOutcome(null, null, false, $"Unsupported connect strategy: {strategy}");
        }
    }

    private static ClientConnectOutcome TryDirect(Func<INetClientTransport?>? tryDirectEnet, bool usedFallback)
    {
        if (tryDirectEnet is null)
            return new ClientConnectOutcome(null, null, usedFallback, "Direct ENet transport is unavailable on this platform.");
        INetClientTransport? t = tryDirectEnet();
        return t is not null
            ? new ClientConnectOutcome(t, t.Kind, usedFallback, null)
            : new ClientConnectOutcome(null, null, usedFallback, "Direct ENet connect returned null.");
    }

    private static ClientConnectOutcome TryWebRtc(Func<(INetClientTransport? Transport, string? Error)>? tryWebRtc, bool usedFallback)
    {
        if (tryWebRtc is null)
            return new ClientConnectOutcome(null, null, usedFallback, "WebRTC transport is not configured.");
        (INetClientTransport? t, string? err) = tryWebRtc();
        return t is not null
            ? new ClientConnectOutcome(t, t.Kind, usedFallback, null)
            : new ClientConnectOutcome(null, null, usedFallback, err ?? "WebRTC connect failed.");
    }
}
