using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Net.Transport;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Verifies the Phase 4a Vortex transport seam (<see cref="INetServerTransport"/> /
/// <see cref="INetClientTransport"/> / <see cref="CompositeServerTransport"/> /
/// <see cref="WebRtcClientTransport"/> / <see cref="WebRtcServerTransport"/> /
/// <see cref="ClientTransportConnector"/>) across direct, fallback, mixed-client,
/// peer-ID collision, capacity, reconnect, and no-WebRTC initialization paths.
/// </summary>
public sealed class NetTransportSeamTests
{
    // -------------------------------------------------------------------------
    // 1. Mixed-client CompositeServerTransport (ENet + WebRTC + local loopback)
    // -------------------------------------------------------------------------

    [Fact]
    public void CompositeServer_MixedEnetWebRtcAndLoopback_AssignsCollisionFreePeerIdsAndRoutesCleanly()
    {
        using var enet = new MockServerTransport(NetTransportKind.Enet, maxClients: 8);
        using var webrtc = new MockServerTransport(NetTransportKind.WebRtc, maxClients: 8);
        using var composite = new CompositeServerTransport(maxClients: 8, enet, webrtc);

        var connected = new List<int>();
        var disconnected = new List<int>();
        var received = new List<(int Peer, int Channel, byte[] Data)>();

        composite.PeerConnected += id => connected.Add(id);
        composite.PeerDisconnected += id => disconnected.Add(id);
        composite.PacketReceived += (p, ch, d) => received.Add((p, ch, d.ToArray()));

        Assert.Equal(NetTransportKind.Composite, composite.Kind);
        Assert.True(composite.IsActive);

        // Attach local loopback client on primary backend.
        using INetClientTransport loopbackClient = composite.AttachLocalClient();
        composite.Poll();
        Assert.Contains(NetTransportConstants.LocalLoopbackPeerId, connected);

        // Force BOTH ENet and WebRTC to emit the EXACT SAME raw peer ID (42), plus test a reserved raw ID (1).
        enet.SimulateConnect(rawPeerId: 42, remoteAddress: "10.0.0.10", rttMs: 14, loss: 0.01f);
        webrtc.SimulateConnect(rawPeerId: 42, remoteAddress: "203.0.113.55", rttMs: 38, loss: 0.02f);
        webrtc.SimulateConnect(rawPeerId: NetTransportConstants.ServerPeerId, remoteAddress: "203.0.113.56", rttMs: 41, loss: 0f);
        composite.Poll();

        Assert.Equal(4, composite.Peers.Count);
        Assert.Equal(4, composite.Peers.Distinct().Count());
        Assert.DoesNotContain(NetTransportConstants.ServerPeerId, composite.Peers);

        // Primary ENet peer kept raw ID 42; WebRTC peers got distinct virtual IDs.
        int enetPublicId = 42;
        int[] webrtcPublicIds = composite.Peers
            .Where(id => id != NetTransportConstants.LocalLoopbackPeerId && id != enetPublicId)
            .ToArray();
        Assert.Equal(2, webrtcPublicIds.Length);
        Assert.All(webrtcPublicIds, id =>
        {
            Assert.True(id > NetTransportConstants.ServerPeerId);
            Assert.NotEqual(NetTransportConstants.LocalLoopbackPeerId, id);
            Assert.True(composite.TryGetPeerBackend(id, out NetTransportKind kind, out _));
            Assert.Equal(NetTransportKind.WebRtc, kind);
        });

        // Per-peer metadata routes to the exact owning transport.
        Assert.Equal("127.0.0.1", composite.RemoteAddress(NetTransportConstants.LocalLoopbackPeerId));
        Assert.Equal("10.0.0.10", composite.RemoteAddress(enetPublicId));
        Assert.Equal(14, composite.RoundTripMs(enetPublicId));
        Assert.Equal(0.01f, composite.PacketLoss(enetPublicId), 3);

        int rtc42PublicId = webrtcPublicIds.Single(id =>
            composite.TryGetPeerBackend(id, out _, out int raw) && raw == 42);
        Assert.Equal("203.0.113.55", composite.RemoteAddress(rtc42PublicId));
        Assert.Equal(38, composite.RoundTripMs(rtc42PublicId));
        Assert.Equal(0.02f, composite.PacketLoss(rtc42PublicId), 3);

        // Inbound packets carry translated public peer IDs and exact channel numbers.
        enet.SimulatePacket(42, NetTransportConstants.UnreliableChannel, [0x0A, 1, 2]);
        webrtc.SimulatePacket(42, NetTransportConstants.ReliableChannel, [0x01, 9, 8]);
        composite.Poll();

        Assert.Equal(2, received.Count);
        Assert.Equal((enetPublicId, NetTransportConstants.UnreliableChannel), (received[0].Peer, received[0].Channel));
        Assert.Equal(new byte[] { 0x0A, 1, 2 }, received[0].Data);
        Assert.Equal((rtc42PublicId, NetTransportConstants.ReliableChannel), (received[1].Peer, received[1].Channel));
        Assert.Equal(new byte[] { 0x01, 9, 8 }, received[1].Data);

        // Unicast sends route only to the owning backend using its raw peer ID.
        composite.Send(enetPublicId, new byte[] { 0x11 }, reliable: false);
        composite.Send(rtc42PublicId, new byte[] { 0x22 }, reliable: true);
        composite.Flush();

        Assert.Single(enet.SentPackets);
        Assert.Equal(42, enet.SentPackets[0].Target);
        Assert.False(enet.SentPackets[0].Reliable);
        Assert.Equal(new byte[] { 0x11 }, enet.SentPackets[0].Data);
        Assert.Single(webrtc.SentPackets);
        Assert.Equal(42, webrtc.SentPackets[0].Target);
        Assert.True(webrtc.SentPackets[0].Reliable);
        Assert.Equal(new byte[] { 0x22 }, webrtc.SentPackets[0].Data);
        Assert.Equal(1, enet.FlushCount);
        Assert.Equal(1, webrtc.FlushCount);

        // Broadcast fans out to both active backends.
        composite.Broadcast(new byte[] { 0x33, 0x44 }, reliable: true);
        Assert.Equal(2, enet.SentPackets.Count);
        Assert.Equal(NetTransportConstants.TargetPeerBroadcast, enet.SentPackets[1].Target);
        Assert.Equal(2, webrtc.SentPackets.Count);
        Assert.Equal(NetTransportConstants.TargetPeerBroadcast, webrtc.SentPackets[1].Target);

        // Disconnect removes only the targeted peer and emits PeerDisconnected with public ID.
        composite.Disconnect(rtc42PublicId, now: true);
        Assert.Contains(rtc42PublicId, disconnected);
        Assert.DoesNotContain(rtc42PublicId, composite.Peers);
        Assert.Contains(enetPublicId, composite.Peers);
    }

    [Fact]
    public void CompositeServer_EnforcesSharedCapacityAcrossEnetAndWebRtc()
    {
        using var enet = new MockServerTransport(NetTransportKind.Enet, maxClients: 8);
        using var webrtc = new MockServerTransport(NetTransportKind.WebRtc, maxClients: 8);
        using var composite = new CompositeServerTransport(maxClients: 3, enet, webrtc);

        var connected = new List<int>();
        composite.PeerConnected += id => connected.Add(id);

        enet.SimulateConnect(10, "10.0.0.1");
        enet.SimulateConnect(11, "10.0.0.2");
        webrtc.SimulateConnect(20, "198.51.100.1");
        composite.Poll();
        Assert.Equal(3, composite.Peers.Count);
        Assert.Equal(0, composite.CapacityRejections);

        // 4th remote peer (whether ENet or WebRTC) is rejected immediately at the seam.
        webrtc.SimulateConnect(21, "198.51.100.2");
        enet.SimulateConnect(12, "10.0.0.3");
        composite.Poll();

        Assert.Equal(3, composite.Peers.Count);
        Assert.Equal(2, composite.CapacityRejections);
        Assert.Contains(21, webrtc.DisconnectedRawPeers);
        Assert.Contains(12, enet.DisconnectedRawPeers);

        // Freeing one ENet slot lets a new WebRTC peer join cleanly.
        enet.SimulateDisconnect(10);
        composite.Poll();
        Assert.Equal(2, composite.Peers.Count);

        webrtc.SimulateConnect(22, "198.51.100.3");
        composite.Poll();
        Assert.Equal(3, composite.Peers.Count);
    }

    [Fact]
    public void CompositeServer_RetiresDisconnectedPeerIdsAndSkipsIdleBackendsOnBroadcastAndFlush()
    {
        using var enet = new MockServerTransport(NetTransportKind.Enet, maxClients: 8);
        using var webrtc = new MockServerTransport(NetTransportKind.WebRtc, maxClients: 8);
        using var composite = new CompositeServerTransport(maxClients: 8, enet, webrtc);

        // ENet-only traffic: WebRTC has 0 peers, so Broadcast and Flush must never touch WebRTC.
        enet.SimulateConnect(77, "10.0.0.77");
        composite.Poll();

        composite.Broadcast(new byte[] { 1, 2, 3 }, reliable: false);
        composite.Flush();
        Assert.Single(enet.SentPackets);
        Assert.Equal(1, enet.FlushCount);
        Assert.Empty(webrtc.SentPackets);
        Assert.Equal(0, webrtc.FlushCount);

        // Disconnect peer 77, then reconnect with the same raw ID 77: composite must NOT immediately reuse
        // public ID 77 so stale outbox packets staged for the old session are harmlessly dropped.
        enet.SimulateDisconnect(77);
        composite.Poll();

        enet.SimulateConnect(77, "10.0.0.78");
        composite.Poll();

        int newPublicId = Assert.Single(composite.Peers);
        Assert.NotEqual(77, newPublicId);

        int sentBefore = enet.SentPackets.Count;
        composite.Send(77, new byte[] { 0xDE, 0xAD }, reliable: false);
        Assert.Equal(sentBefore, enet.SentPackets.Count);

        composite.Send(newPublicId, new byte[] { 0xBE, 0xEF }, reliable: true);
        Assert.Equal(sentBefore + 1, enet.SentPackets.Count);
    }

    [Fact]
    public void CompositeServer_NoWebRtcMode_RunsEnetOnlyWithSingleBackend()
    {
        using var enet = new MockServerTransport(NetTransportKind.Enet, maxClients: 4);
        using var composite = new CompositeServerTransport(maxClients: 4, enet, additional: [null]);

        Assert.Equal(1, composite.BackendCount);
        Assert.Equal(NetTransportKind.Enet, composite.Kind);

        var unavailableFactory = new FakeWebRtcFactory(available: false, unavailableReason: "webrtc-native GDExtension not installed");
        WebRtcServerTransport? maybeRtc = WebRtcServerTransport.TryCreate(
            unavailableFactory, Array.Empty<IceServerConfig>(), maxClients: 4, out string? reason);
        Assert.Null(maybeRtc);
        Assert.Contains("webrtc-native", reason);

        enet.SimulateConnect(5, "127.0.0.1");
        composite.Poll();
        Assert.Equal([5], composite.Peers);
    }

    // -------------------------------------------------------------------------
    // 2. WebRTC client <-> server signaling, negotiated channels, & packet flow
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WebRtcTransport_SignalingNegotiatedChannelsAndPacketRouting_WorksEndToEnd()
    {
        var linkHub = new InMemoryWebRtcHub();
        var serverFactory = new FakeWebRtcFactory(available: true, hub: linkHub);
        var clientFactory = new FakeWebRtcFactory(available: true, hub: linkHub);

        using var server = new WebRtcServerTransport(
            serverFactory,
            [new IceServerConfig(["stun:stun.example.net:3478"])],
            maxClients: 4);
        using var signaling = new InMemorySignalingClient(server, "203.0.113.99");

        var serverConnected = new List<int>();
        var serverDisconnected = new List<int>();
        var serverPackets = new List<(int Peer, int Channel, byte[] Data)>();
        server.PeerConnected += id => serverConnected.Add(id);
        server.PeerDisconnected += id => serverDisconnected.Add(id);
        server.PacketReceived += (p, ch, d) => serverPackets.Add((p, ch, d.ToArray()));

        using WebRtcClientTransport? client = WebRtcClientTransport.Connect(
            clientFactory,
            signaling,
            [new IceServerConfig(["stun:stun.example.net:3478"])],
            protocolVersion: 39,
            out string? err);
        Assert.Null(err);
        Assert.NotNull(client);

        var clientConnected = new List<int>();
        var clientDisconnected = new List<int>();
        var clientPackets = new List<(int Peer, int Channel, byte[] Data)>();
        client!.PeerConnected += id => clientConnected.Add(id);
        client.PeerDisconnected += id => clientDisconnected.Add(id);
        client.PacketReceived += (p, ch, d) => clientPackets.Add((p, ch, d.ToArray()));

        // Verify both negotiated channel specs match ADR-0021 (id 0 ordered reliable; id 1 unordered maxRetransmits=0).
        FakeWebRtcPeerSession clientSession = clientFactory.CreatedSessions.Single();
        Assert.Equal(2, clientSession.Channels.Count);
        Assert.Equal(WebRtcChannelSpec.ReliableLabel, clientSession.Channels[0].Label);
        Assert.Equal(0, clientSession.Channels[0].Id);
        Assert.True(clientSession.Channels[0].IsOrdered);
        Assert.Null(clientSession.Channels[0].MaxRetransmits);

        Assert.Equal(WebRtcChannelSpec.UnreliableLabel, clientSession.Channels[1].Label);
        Assert.Equal(1, clientSession.Channels[1].Id);
        Assert.False(clientSession.Channels[1].IsOrdered);
        Assert.Equal(0, clientSession.Channels[1].MaxRetransmits);

        // Allow async signaling task to deliver SDP answer, then pump Poll.
        await WaitUntilAsync(() =>
        {
            client.Poll();
            server.Poll();
            return client.SignalingSessionId is not null;
        });

        // Opening ONLY the reliable channel must keep IsConnected == false until unreliable also opens.
        FakeWebRtcPeerSession serverSession = serverFactory.CreatedSessions.Single();
        linkHub.LinkSessions(clientSession, serverSession);
        linkHub.SetChannelState(clientSession, serverSession, channelId: 0, WebRtcChannelState.Open);
        client.Poll();
        server.Poll();

        Assert.False(client.IsConnected);
        Assert.True(client.IsConnecting);
        Assert.Empty(clientConnected);
        Assert.Empty(serverConnected);

        // Opening the second negotiated channel completes transport connect on both sides.
        linkHub.SetChannelState(clientSession, serverSession, channelId: 1, WebRtcChannelState.Open);
        client.Poll();
        server.Poll();

        Assert.True(client.IsConnected);
        Assert.Equal([NetTransportConstants.ServerPeerId], clientConnected);
        int serverPeerId = Assert.Single(serverConnected);
        Assert.Equal("203.0.113.99", server.RemoteAddress(serverPeerId));

        // Client -> Server reliable handshake + unreliable input frame.
        client.SendToServer(new byte[] { 1, 0xAA, 0xBB }, reliable: true);
        client.SendToServer(new byte[] { 10, 0x11, 0x22, 0x33 }, reliable: false);
        server.Poll();

        Assert.Equal(2, serverPackets.Count);
        Assert.Equal((serverPeerId, NetTransportConstants.ReliableChannel), (serverPackets[0].Peer, serverPackets[0].Channel));
        Assert.Equal(new byte[] { 1, 0xAA, 0xBB }, serverPackets[0].Data);
        Assert.Equal((serverPeerId, NetTransportConstants.UnreliableChannel), (serverPackets[1].Peer, serverPackets[1].Channel));
        Assert.Equal(new byte[] { 10, 0x11, 0x22, 0x33 }, serverPackets[1].Data);

        // Server -> Client reliable accept + unreliable snapshot.
        server.Send(serverPeerId, new byte[] { 2, 0xCC }, reliable: true);
        server.Broadcast(new byte[] { 11, 0xDD, 0xEE }, reliable: false);
        client.Poll();

        Assert.Equal(2, clientPackets.Count);
        Assert.Equal((NetTransportConstants.ServerPeerId, NetTransportConstants.ReliableChannel), (clientPackets[0].Peer, clientPackets[0].Channel));
        Assert.Equal(new byte[] { 2, 0xCC }, clientPackets[0].Data);
        Assert.Equal((NetTransportConstants.ServerPeerId, NetTransportConstants.UnreliableChannel), (clientPackets[1].Peer, clientPackets[1].Channel));
        Assert.Equal(new byte[] { 11, 0xDD, 0xEE }, clientPackets[1].Data);

        // Closing the link transitions both sides cleanly and fires disconnect events.
        linkHub.SetChannelState(clientSession, serverSession, channelId: 0, WebRtcChannelState.Closed);
        client.Poll();
        server.Poll();

        Assert.False(client.IsConnected);
        Assert.False(client.IsActive);
        Assert.Equal([NetTransportConstants.ServerPeerId], clientDisconnected);
        Assert.Equal([serverPeerId], serverDisconnected);
        Assert.Empty(server.Peers);
    }

    // -------------------------------------------------------------------------
    // 3. Direct, Fallback, Reconnect, and No-WebRTC Client Paths
    // -------------------------------------------------------------------------

    [Fact]
    public void ClientTransportConnector_CoversDirectFallbackReconnectAndNoWebRtcPaths()
    {
        // Direct ENet succeeds without touching WebRTC.
        int rtcAttempts = 0;
        var directOutcome = ClientTransportConnector.Connect(
            ClientConnectStrategy.DirectThenWebRtcFallback,
            tryDirectEnet: () => new MockClientTransport(NetTransportKind.Enet),
            tryWebRtc: () => { rtcAttempts++; return (new MockClientTransport(NetTransportKind.WebRtc), null); });
        Assert.NotNull(directOutcome.Transport);
        Assert.Equal(NetTransportKind.Enet, directOutcome.SelectedKind);
        Assert.False(directOutcome.UsedFallback);
        Assert.Equal(0, rtcAttempts);
        directOutcome.Transport!.Dispose();

        // Direct fails -> seamlessly falls back to WebRTC.
        var fallbackToRtc = ClientTransportConnector.Connect(
            ClientConnectStrategy.DirectThenWebRtcFallback,
            tryDirectEnet: () => null,
            tryWebRtc: () => (new MockClientTransport(NetTransportKind.WebRtc), null));
        Assert.NotNull(fallbackToRtc.Transport);
        Assert.Equal(NetTransportKind.WebRtc, fallbackToRtc.SelectedKind);
        Assert.True(fallbackToRtc.UsedFallback);
        fallbackToRtc.Transport!.Dispose();

        // WebRTC unavailable (no-WebRTC host) -> falls back to direct ENet when allowed.
        var noRtcFactory = new FakeWebRtcFactory(available: false, unavailableReason: "No WebRTC support");
        var fallbackToDirect = ClientTransportConnector.Connect(
            ClientConnectStrategy.WebRtcThenDirectFallback,
            tryDirectEnet: () => new MockClientTransport(NetTransportKind.Enet),
            tryWebRtc: () =>
            {
                WebRtcAvailability a = noRtcFactory.ProbeAvailability();
                return a.IsAvailable ? (new MockClientTransport(NetTransportKind.WebRtc), null) : (null, a.Reason);
            });
        Assert.NotNull(fallbackToDirect.Transport);
        Assert.Equal(NetTransportKind.Enet, fallbackToDirect.SelectedKind);
        Assert.True(fallbackToDirect.UsedFallback);
        fallbackToDirect.Transport!.Dispose();

        // WebRTC-only on a no-WebRTC host fails cleanly with an actionable error.
        var rtcOnlyUnavailable = ClientTransportConnector.Connect(
            ClientConnectStrategy.WebRtcOnly,
            tryDirectEnet: null,
            tryWebRtc: () =>
            {
                WebRtcAvailability a = noRtcFactory.ProbeAvailability();
                return (null, a.Reason);
            });
        Assert.Null(rtcOnlyUnavailable.Transport);
        Assert.Contains("No WebRTC support", rtcOnlyUnavailable.Error);

        // Reconnect cycle via repeatable transport factory creates a fresh active link after drop.
        int generation = 0;
        Func<INetClientTransport?> factory = () =>
        {
            generation++;
            return new MockClientTransport(NetTransportKind.WebRtc);
        };
        using INetClientTransport first = factory()!;
        Assert.True(first.IsActive);
        ((MockClientTransport)first).Drop();
        Assert.False(first.IsActive);
        using INetClientTransport second = factory()!;
        Assert.True(second.IsActive);
        Assert.Equal(2, generation);
    }

    // -------------------------------------------------------------------------
    // 4. HTTPS Signaling URI Policy & Trim-Safe JSON Round-Trip
    // -------------------------------------------------------------------------

    [Fact]
    public void SignalingProtocol_EnforcesHttpsAndSerializesWithSourceGeneratedContext()
    {
        Assert.True(WebRtcTransportConfig.IsAllowedSignalingUri(new Uri("https://vortex.example.com/signal")));
        Assert.True(WebRtcTransportConfig.IsAllowedSignalingUri(new Uri("http://127.0.0.1:8080/signal")));
        Assert.True(WebRtcTransportConfig.IsAllowedSignalingUri(new Uri("http://localhost:8080/signal")));
        Assert.False(WebRtcTransportConfig.IsAllowedSignalingUri(new Uri("http://vortex.example.com/signal")));
        Assert.False(WebRtcTransportConfig.IsAllowedSignalingUri(new Uri("http://127.0.0.1:8080/signal"), allowLoopbackHttp: false));
        Assert.Throws<ArgumentException>(() => new HttpWebRtcSignalingClient(new Uri("http://remote.example.com/signal")));

        var offer = new WebRtcOfferRequest(
            "offer",
            "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n",
            39,
            [new WebRtcIceCandidateMessage("0", 0, "candidate:1 1 udp 2122260223 127.0.0.1 50000 typ host")]);

        string offerJson = JsonSerializer.Serialize(offer, WebRtcSignalingJsonContext.Default.WebRtcOfferRequest);
        WebRtcOfferRequest? offerBack = JsonSerializer.Deserialize(offerJson, WebRtcSignalingJsonContext.Default.WebRtcOfferRequest);
        Assert.NotNull(offerBack);
        Assert.Equal(offer.Sdp, offerBack!.Sdp);
        Assert.Equal(39u, offerBack.ProtocolVersion);
        Assert.Single(offerBack.IceCandidates!);

        var master = new BrowserMasterQueryResponse([
            new BrowserServerEntry("Vortex NA", "203.0.113.10:26000", "stormkeep", "dm", 6, 16, "https://vortex.example.com/signal/na", 39)
        ]);
        string masterJson = JsonSerializer.Serialize(master, WebRtcSignalingJsonContext.Default.BrowserMasterQueryResponse);
        BrowserMasterQueryResponse? masterBack = JsonSerializer.Deserialize(masterJson, WebRtcSignalingJsonContext.Default.BrowserMasterQueryResponse);
        Assert.NotNull(masterBack);
        Assert.Single(masterBack!.Servers);
        Assert.Equal("https://vortex.example.com/signal/na", masterBack.Servers[0].WebRtcSignalingUrl);
    }

    // =========================================================================
    //  In-memory test fakes
    // =========================================================================

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(5);
        }
        Assert.True(predicate(), "Timed out waiting for async signaling condition.");
    }

    private sealed class MockClientTransport : INetClientTransport
    {
        public MockClientTransport(NetTransportKind kind) => Kind = kind;
        public NetTransportKind Kind { get; }
        public bool IsActive { get; private set; } = true;
        public bool IsConnected { get; private set; } = true;
        public bool IsConnecting => false;
        public long PayloadBytesIn => 0;
        public long PayloadBytesOut => 0;
        public event Action<int>? PeerConnected { add { } remove { } }
        public event Action<int>? PeerDisconnected;
        public event NetPacketSpanHandler? PacketSpanReceived { add { } remove { } }
        public event Action<int, int, byte[]>? PacketReceived { add { } remove { } }
        public void Poll() { }
        public void Flush() { }
        public void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable) { }
        public void SendToServer(ReadOnlySpan<byte> payload, bool reliable) { }
        public int RoundTripMs() => IsConnected ? 12 : -1;
        public void PingServer() { }
        public NetTransportStats GetStats() => IsConnected ? new NetTransportStats(32, 32, 0, 12) : NetTransportStats.Disconnected;
        public void Drop()
        {
            IsActive = false;
            IsConnected = false;
            PeerDisconnected?.Invoke(NetTransportConstants.ServerPeerId);
        }
        public void Dispose() { IsActive = false; IsConnected = false; }
    }

    private sealed class MockServerTransport : INetServerTransport
    {
        private readonly List<int> _peers = new();
        private readonly Dictionary<int, (string Addr, int Rtt, float Loss)> _meta = new();
        private readonly Queue<Action> _events = new();
        public List<(int Target, bool Reliable, byte[] Data)> SentPackets { get; } = new();
        public List<int> DisconnectedRawPeers { get; } = new();
        public int FlushCount { get; private set; }

        public MockServerTransport(NetTransportKind kind, int maxClients)
        {
            Kind = kind;
            MaxClients = maxClients;
        }

        public NetTransportKind Kind { get; }
        public bool IsActive { get; private set; } = true;
        public IReadOnlyList<int> Peers => _peers;
        public int MaxClients { get; }
        public event Action<int>? PeerConnected;
        public event Action<int>? PeerDisconnected;
        public event NetPacketSpanHandler? PacketSpanReceived;
        public event Action<int, int, byte[]>? PacketReceived;

        public void SimulateConnect(int rawPeerId, string remoteAddress, int rttMs = 10, float loss = 0f)
        {
            _events.Enqueue(() =>
            {
                if (!_peers.Contains(rawPeerId)) _peers.Add(rawPeerId);
                _meta[rawPeerId] = (remoteAddress, rttMs, loss);
                PeerConnected?.Invoke(rawPeerId);
            });
        }

        public void SimulateDisconnect(int rawPeerId)
        {
            _events.Enqueue(() =>
            {
                _peers.Remove(rawPeerId);
                _meta.Remove(rawPeerId);
                PeerDisconnected?.Invoke(rawPeerId);
            });
        }

        public void SimulatePacket(int rawPeerId, int channel, byte[] data)
            => _events.Enqueue(() =>
            {
                PacketSpanReceived?.Invoke(rawPeerId, channel, data);
                PacketReceived?.Invoke(rawPeerId, channel, data);
            });

        public void Poll()
        {
            while (_events.Count > 0)
                _events.Dequeue().Invoke();
        }

        public void Flush() => FlushCount++;

        public void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
            => SentPackets.Add((targetPeerId, reliable, payload.ToArray()));

        public void Broadcast(ReadOnlySpan<byte> payload, bool reliable)
            => SentPackets.Add((NetTransportConstants.TargetPeerBroadcast, reliable, payload.ToArray()));

        public void Disconnect(int peerId, bool now = false)
        {
            DisconnectedRawPeers.Add(peerId);
            _peers.Remove(peerId);
            _meta.Remove(peerId);
            PeerDisconnected?.Invoke(peerId);
        }

        public string RemoteAddress(int peerId) => _meta.TryGetValue(peerId, out var m) ? m.Addr : "";
        public int RoundTripMs(int peerId) => _meta.TryGetValue(peerId, out var m) ? m.Rtt : -1;
        public float PacketLoss(int peerId) => _meta.TryGetValue(peerId, out var m) ? m.Loss : 0f;

        public INetClientTransport AttachLocalClient()
        {
            SimulateConnect(NetTransportConstants.LocalLoopbackPeerId, "127.0.0.1", 0, 0f);
            return new MockClientTransport(NetTransportKind.Loopback);
        }

        public void Dispose() { IsActive = false; _peers.Clear(); }
    }

    private sealed class InMemoryWebRtcHub
    {
        public void LinkSessions(FakeWebRtcPeerSession a, FakeWebRtcPeerSession b)
        {
            a.PeerSession = b;
            b.PeerSession = a;
            a.State = WebRtcConnectionState.Connected;
            b.State = WebRtcConnectionState.Connected;
        }

        public void SetChannelState(FakeWebRtcPeerSession a, FakeWebRtcPeerSession b, int channelId, WebRtcChannelState state)
        {
            a.Channels.Single(c => c.Id == channelId).State = state;
            b.Channels.Single(c => c.Id == channelId).State = state;
        }
    }

    private sealed class FakeWebRtcDataChannel : IWebRtcDataChannel
    {
        private readonly FakeWebRtcPeerSession _owner;
        private readonly Queue<byte[]> _inbox = new();

        public FakeWebRtcDataChannel(FakeWebRtcPeerSession owner, WebRtcDataChannelOptions opts)
        {
            _owner = owner;
            Label = opts.Label;
            Id = opts.Id;
            IsOrdered = opts.Ordered;
            MaxRetransmits = opts.MaxRetransmits;
        }

        public string Label { get; }
        public int Id { get; }
        public bool IsOrdered { get; }
        public int? MaxRetransmits { get; }
        public WebRtcChannelState State { get; set; } = WebRtcChannelState.Connecting;
        public WebRtcChannelState ReadyState => State;
        public int AvailablePacketCount => _inbox.Count;

        public void EnqueueIncoming(byte[] data) => _inbox.Enqueue(data);
        public void Poll() { }
        public bool TryGetPacket(out byte[] packet) => _inbox.TryDequeue(out packet!);

        public bool Send(ReadOnlySpan<byte> payload)
        {
            if (State != WebRtcChannelState.Open || _owner.PeerSession is null) return false;
            FakeWebRtcDataChannel? remote = _owner.PeerSession.Channels.FirstOrDefault(c => c.Id == Id);
            if (remote is null || remote.State != WebRtcChannelState.Open) return false;
            remote.EnqueueIncoming(payload.ToArray());
            return true;
        }

        public void Close() => State = WebRtcChannelState.Closed;
        public void Dispose() => Close();
    }

    private sealed class FakeWebRtcPeerSession : IWebRtcPeerSession
    {
        public List<FakeWebRtcDataChannel> Channels { get; } = new();
        public FakeWebRtcPeerSession? PeerSession { get; set; }
        public WebRtcConnectionState State { get; set; } = WebRtcConnectionState.New;
        public WebRtcConnectionState ConnectionState => State;
        public string RemoteAddress { get; }
        public int RoundTripMs => 22;
        public float PacketLoss => 0f;

        public event Action<string, string>? SessionDescriptionCreated;
        public event Action<WebRtcIceCandidateMessage>? IceCandidateCreated;

        public FakeWebRtcPeerSession(string remoteAddress) => RemoteAddress = remoteAddress;

        public bool Initialize(IReadOnlyList<IceServerConfig> iceServers, out string? error)
        {
            error = null;
            State = WebRtcConnectionState.Connecting;
            return true;
        }

        public IWebRtcDataChannel CreateDataChannel(WebRtcDataChannelOptions options)
        {
            var ch = new FakeWebRtcDataChannel(this, options);
            Channels.Add(ch);
            return ch;
        }

        public bool CreateOffer()
        {
            SessionDescriptionCreated?.Invoke("offer", "v=0\r\ns=vortex-offer\r\n");
            IceCandidateCreated?.Invoke(new WebRtcIceCandidateMessage("0", 0, "candidate:client"));
            return true;
        }

        public bool SetRemoteDescription(string sdpType, string sdp)
        {
            if (sdpType == "offer")
            {
                SessionDescriptionCreated?.Invoke("answer", "v=0\r\ns=vortex-answer\r\n");
                IceCandidateCreated?.Invoke(new WebRtcIceCandidateMessage("0", 0, "candidate:server"));
            }
            return true;
        }

        public bool AddIceCandidate(WebRtcIceCandidateMessage candidate) => true;
        public void Poll() { }
        public void Close() => State = WebRtcConnectionState.Closed;
        public void Dispose() => Close();
    }

    private sealed class FakeWebRtcFactory : IWebRtcPeerSessionFactory
    {
        private readonly bool _available;
        private readonly string? _unavailableReason;
        private readonly InMemoryWebRtcHub? _hub;
        public List<FakeWebRtcPeerSession> CreatedSessions { get; } = new();

        public FakeWebRtcFactory(bool available, string? unavailableReason = null, InMemoryWebRtcHub? hub = null)
        {
            _available = available;
            _unavailableReason = unavailableReason;
            _hub = hub;
        }

        public WebRtcAvailability ProbeAvailability()
            => _available ? WebRtcAvailability.Available : WebRtcAvailability.Unavailable(_unavailableReason ?? "unavailable");

        public IWebRtcPeerSession? CreateSession(string remoteAddress = "")
        {
            if (!_available) return null;
            var s = new FakeWebRtcPeerSession(remoteAddress);
            CreatedSessions.Add(s);
            _ = _hub;
            return s;
        }
    }

    private sealed class InMemorySignalingClient : IWebRtcSignalingClient
    {
        private readonly WebRtcServerTransport _server;
        private readonly string _clientAddr;

        public InMemorySignalingClient(WebRtcServerTransport server, string clientAddr)
        {
            _server = server;
            _clientAddr = clientAddr;
        }

        public Task<WebRtcAnswerResponse> SendOfferAsync(WebRtcOfferRequest offer, CancellationToken cancellationToken = default)
            => Task.FromResult(_server.AcceptOffer(offer, _clientAddr));

        public Task<WebRtcIcePollResponse> ExchangeIceCandidatesAsync(
            string sessionId,
            IReadOnlyList<WebRtcIceCandidateMessage> localCandidates,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_server.ExchangeIceCandidates(sessionId, localCandidates));

        public Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            _server.CloseSignalingSession(sessionId);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
