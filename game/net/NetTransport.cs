using System;
using System.Buffers;
using System.Collections.Generic;
using Godot;
using VortexArena.Net;
using VortexArena.Net.Transport;

namespace VortexArena.Game.Net;

/// <summary>
/// The raw ENet packet transport for the VortexArena link — a thin wrapper over Godot's
/// <see cref="ENetMultiplayerPeer"/> that sends/receives byte buffers on a reliable and an unreliable
/// channel (<see cref="NetProtocol.ReliableChannel"/> / <see cref="NetProtocol.UnreliableChannel"/>) and
/// surfaces peer connect/disconnect + per-packet receive as plain C# events.
///
/// We drive ENet manually (poll + put/get packet) rather than going through Godot's high-level
/// <c>MultiplayerApi</c>/<c>rpc</c>/<c>MultiplayerSynchronizer</c>: the spec is explicit that the high-level
/// layer gives no prediction/reconciliation/lag-comp and degrades past ~16 players, so we own the loop and
/// only borrow ENet's reliability/channels/fragmentation. <see cref="ENetMultiplayerPeer"/> is exactly that
/// — an ENet host exposed as a <see cref="MultiplayerPeer"/> with manual <see cref="MultiplayerPeer.Poll"/>,
/// <see cref="PacketPeer.PutPacket"/> / <see cref="PacketPeer.GetPacket"/>, and target-peer/channel/mode
/// selection.
///
/// Lifecycle: construct <see cref="Server"/> or <see cref="Client"/>, subscribe to the events, then call
/// <see cref="Poll"/> once per host frame (before reading game state) so queued packets are dispatched and
/// connect/disconnect signals fire. <see cref="Send"/> queues an outgoing packet on the chosen channel.
/// </summary>
public abstract class NetTransport : INetTransport
{
    /// <summary>The Godot peer ID Godot assigns the server itself (host) — peers are positive ids.</summary>
    public const int ServerPeerId = NetTransportConstants.ServerPeerId;

    /// <summary>Dedicated peer ID for an in-process listen-server local client bypassing ENet/UDP loopback.</summary>
    public const int LocalLoopbackPeerId = NetTransportConstants.LocalLoopbackPeerId;

    public abstract NetTransportKind Kind { get; }

    internal sealed class LoopbackLink
    {
        public readonly object Gate = new();
        public readonly Queue<(int Channel, byte[] Buffer, int Length)> ClientToServer = new();
        public readonly Queue<(int Channel, byte[] Buffer, int Length)> ServerToClient = new();
        public volatile bool Connected = true;
        public volatile float SimulatedRttMs;
        public volatile float SimulatedLossFraction;

        public void EnqueuePooled(Queue<(int Channel, byte[] Buffer, int Length)> queue, int channel, ReadOnlySpan<byte> payload)
        {
            int len = payload.Length;
            byte[] buf = ArrayPool<byte>.Shared.Rent(len);
            payload.CopyTo(buf);
            lock (Gate) queue.Enqueue((channel, buf, len));
        }

        public void ClearAndReturn()
        {
            lock (Gate)
            {
                while (ClientToServer.Count > 0)
                    ArrayPool<byte>.Shared.Return(ClientToServer.Dequeue().Buffer);
                while (ServerToClient.Count > 0)
                    ArrayPool<byte>.Shared.Return(ServerToClient.Dequeue().Buffer);
            }
        }
    }

    protected ENetMultiplayerPeer? Peer;
    internal LoopbackLink? Loopback;
    private readonly List<(int Channel, byte[] Buffer, int Length)> _loopbackDrain = new(32);

    /// <summary>
    /// [T65] Every transport this process creates from now on is in-process (<see cref="InProcessLink"/>) instead of
    /// ENet over UDP. Set by a video capture's render child before its replay host starts
    /// (<see cref="VortexArena.Game.VideoCaptureHook.Configure"/>): its server and its viewer live in the same process,
    /// and over ENet the moment a packet reaches the viewer depends on sockets and ENet's wall-clock timers, which
    /// two renders of one clip do not share. In-process, delivery depends only on the order of the calls. A client
    /// can then reach only a server in this process.
    /// <para>Process-global on purpose, and set only there: a render child is one replay host and its one viewer, and
    /// nothing else in it may open a socket. Nothing turns it off again in that process.</para>
    /// </summary>
    public static bool InProcessOnly { get; set; }

    // [T65] The in-process ends (InProcessOnly): the server's hub or the client's pipe. Exactly one of Peer / Hub /
    // Pipe is set on a live transport.
    private InProcessLink? _hub;
    private InProcessLink.Client? _pipe;
    private readonly List<InProcessEvent> _inProcessEvents = new();

    /// <summary>Raised (on <see cref="Poll"/>) when a peer connects. Arg is the Godot peer id.</summary>
    public event Action<int>? PeerConnected;

    /// <summary>Raised (on <see cref="Poll"/>) when a peer disconnects. Arg is the Godot peer id.</summary>
    public event Action<int>? PeerDisconnected;

    /// <summary>Zero-allocation span callback for received packets: (sourcePeerId, channel, payload).
    /// When subscribed, loopback packets invoke this directly over a pooled buffer without allocating a byte[].</summary>
    public event NetPacketSpanHandler? PacketSpanReceived;

    /// <summary>Raised for each received packet: (sourcePeerId, channel, payload). The payload span is only
    /// valid for the duration of the callback — copy out what you must retain.</summary>
    public event Action<int, int, byte[]>? PacketReceived;

    /// <summary>True once the underlying ENet host, the [T65] in-process hub/pipe or the loopback link is up.</summary>
    public bool IsActive => _hub is not null || _pipe is { IsDropped: false } || (Loopback is { Connected: true })
        || (Peer is not null && Peer.GetConnectionStatus() != MultiplayerPeer.ConnectionStatus.Disconnected);

    protected void RaisePacket(int from, int channel, byte[] data)
    {
        PacketSpanReceived?.Invoke(from, channel, data);
        PacketReceived?.Invoke(from, channel, data);
    }

    protected void RaisePacketSpan(int from, int channel, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        PacketSpanReceived?.Invoke(from, channel, data);
        if (PacketReceived is { } arrayHandler)
            arrayHandler(from, channel, data.ToArray());
    }

    /// <summary>Hook for subclasses (e.g. client-side fake-lag receive queue) to intercept raw inbound packets.</summary>
    protected virtual void OnInboundPacket(int from, int channel, ReadOnlySpan<byte> payload)
        => RaisePacketSpan(from, channel, payload);

    protected void EnqueuePendingConnect(int peerId) => _pendingConnects.Add(peerId);
    protected void EnqueuePendingDisconnect(int peerId) => _pendingDisconnects.Add(peerId);

    protected void DrainLoopback(Queue<(int Channel, byte[] Buffer, int Length)> queue, int sourcePeerId)
    {
        if (Loopback is null) return;
        _loopbackDrain.Clear();
        lock (Loopback.Gate)
        {
            while (queue.Count > 0)
                _loopbackDrain.Add(queue.Dequeue());
        }
        for (int i = 0; i < _loopbackDrain.Count; i++)
        {
            var (ch, buf, len) = _loopbackDrain[i];
            try
            {
                if (len > 0)
                    OnInboundPacket(sourcePeerId, ch, buf.AsSpan(0, len));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        _loopbackDrain.Clear();
    }

    // =====================================================================================
    //  DEBUG-only cross-thread guard  (regression cover for the 2026-07-27 listen-server crash)
    //
    //  ENetMultiplayerPeer is a Godot object and is NOT thread-safe, but the sv_threaded host has two
    //  threads with a legitimate interest in it: MAIN owns the transport (Poll / outbox drain / Flush)
    //  and the XG-ServerSim WORKER owns the sim+encode. The contract is that the worker NEVER touches
    //  this object — it stages into ServerNet's outbox and main hands the bytes over. That contract is
    //  invisible at the call site, and it has been broken twice: the WS1 stage-1 migration moved the 17
    //  `_transport.Send` sites into the outbox but missed `Broadcast` (FlushSounds / FlushEffects),
    //  `Disconnect` (Reject, reached via the stage-2 inbound drain) and the GetPeer/GetStatistic reads in
    //  BuildScoreboard. The result was an intermittent 0xC0000005 inside PacketPeer.PutPacket, ~1 run in 3
    //  in bot combat — a stochastic crash that cost several sessions to pin down.
    //
    //  This turns that into a deterministic, per-run signal: it flags any moment two DIFFERENT threads are
    //  inside this peer's Godot calls at once. When it was written the pre-fix build measured 10-20 real
    //  overlaps per 55 s session and the fixed build measured 0, so a non-zero count here means someone has
    //  reintroduced an off-thread transport touch. Re-entrancy on the SAME thread (Poll → PacketReceived
    //  handler → Send, the unthreaded path) is tracked by depth and is NOT an overlap.
    //
    //  Cost: [Conditional("DEBUG")] — the compiler removes the call sites outright in Release, leaving only
    //  the (free, non-throwing) try/finally shells. No Prof scope: the check is an Interlocked CAS, far
    //  cheaper than the scope that would measure it.
    // =====================================================================================
#if DEBUG
    private int _ownerTid;                                                        // managed thread id inside, 0 = free
    private readonly System.Threading.ThreadLocal<int> _depth = new(() => 0);     // per-instance, per-thread re-entrancy
    private long _overlaps;
    private int _reported;

    /// <summary>DEBUG: how many times a second thread was caught inside this peer. Must stay 0.</summary>
    internal long CrossThreadOverlaps => System.Threading.Interlocked.Read(ref _overlaps);
#endif

    [System.Diagnostics.Conditional("DEBUG")]
    private void EnterTransport(string what)
    {
#if DEBUG
        if (_depth.Value++ > 0)
            return;                                   // already inside on this thread — nested, not concurrent
        int me = System.Environment.CurrentManagedThreadId;
        int prev = System.Threading.Interlocked.CompareExchange(ref _ownerTid, me, 0);
        if (prev == 0 || prev == me)
            return;

        System.Threading.Interlocked.Increment(ref _overlaps);
        if (System.Threading.Interlocked.Exchange(ref _reported, 1) == 0)
            GD.PrintErr(
                $"[NetTransport] CROSS-THREAD ACCESS: '{System.Threading.Thread.CurrentThread.Name ?? "main"}' " +
                $"(tid{me}) entered {what} while tid{prev} was already inside the ENet peer. Godot objects are " +
                $"not thread-safe — this is the intermittent-crash bug class. Route the sim-worker call through " +
                $"ServerNet's outbox (SendPacket / BroadcastPacket / DisconnectPeer) instead.\n" +
                $"{System.Environment.StackTrace}");
#endif
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void ExitTransport()
    {
#if DEBUG
        if (--_depth.Value > 0)
            return;
        System.Threading.Interlocked.CompareExchange(ref _ownerTid, 0, System.Environment.CurrentManagedThreadId);
#endif
    }

    /// <summary>
    /// Pump ENet: poll the host, fire connect/disconnect for any peers whose status changed, then drain all
    /// queued packets, raising <see cref="PacketReceived"/> for each. Call once per frame before the game
    /// reads its inputs/snapshots. Safe to call when inactive (no-op).
    /// </summary>
    public virtual void Poll()
    {
        if (_hub is not null || _pipe is not null)
        {
            PollInProcess();
            return;
        }
        if (Peer is null)
            return;

        EnterTransport(nameof(Poll));
        try
        {
        // A DEAD peer (a connect attempt that timed out/was refused, or a torn-down link) isn't pollable —
        // Godot's ENet layer prints a native "The multiplayer instance isn't currently active" ERROR on every
        // Poll (the 2026-07-11 join-test storm: a client whose connect expired spammed stderr for its whole
        // session). Drain the connection events one last time so PeerDisconnected/loss detection still fires,
        // then go quiet; the host's reconnect logic (ClientNet) re-creates the peer, it never revives this one.
        if (Peer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Disconnected)
        {
            DrainConnectionEvents();
            return;
        }

        Peer.Poll();

        if (_lastWords.Count > 0)
        {
            (int From, int Channel, byte[] Data)[] last = _lastWords.ToArray();
            _lastWords.Clear();
            foreach ((int from, int channel, byte[] data) in last)
                OnInboundPacket(from, channel, data);
        }

        DrainConnectionEvents();

        // Drain packets. ENetMultiplayerPeer queues across all peers/channels; GetPacket returns the next,
        // with the source peer + channel queryable on the peer.
        while (Peer.GetAvailablePacketCount() > 0)
        {
            int from = Peer.GetPacketPeer();
            int channel = Peer.GetPacketChannel();
            byte[] data = Peer.GetPacket();
            if (data is { Length: > 0 })
                OnInboundPacket(from, channel, data);
        }
        }
        finally { ExitTransport(); }
    }

    /// <summary>
    /// Push any queued outgoing packets onto the wire NOW (an ENet host service send pass) WITHOUT draining
    /// incoming — so a packet just <see cref="Send"/>-queued this frame physically leaves the socket immediately
    /// instead of waiting for the next <see cref="Poll"/>. On the in-process listen loop this lets the peer on
    /// the other end consume the packet on its very next service instead of a render-frame later: flushing the
    /// client's input after sampling lets the server tick consume it next tick, and flushing the server's
    /// snapshot after ticking lets the client receive it the same frame — together cutting ~2 frames of
    /// input→fire→feedback latency with no change to tick ordering or received-packet handling. No-op when
    /// inactive. (Godot's <c>ENetMultiplayerPeer.Host</c> is the underlying <c>ENetConnection</c>; its
    /// <c>Flush()</c> is enet_host_flush — send-only, it never receives.)
    /// </summary>
    public virtual void Flush()
    {
        if (Peer is null)
            return; // in-process: a sent packet is already in the other side's inbox
        EnterTransport(nameof(Flush));
        try { Peer.Host?.Flush(); }
        finally { ExitTransport(); }
    }

    /// <summary>
    /// Send <paramref name="payload"/> to <paramref name="targetPeerId"/> (use <see cref="ServerPeerId"/> from
    /// a client, or a client's id / <see cref="Godot.MultiplayerPeer.TargetPeerBroadcast"/> from the server)
    /// on the reliable or unreliable channel. Sets the transfer mode + channel + target on the peer, then
    /// enqueues the packet for the next <see cref="ENetMultiplayerPeer"/> flush (which Godot does after the
    /// scene-tree process step, or on the next <see cref="Poll"/>).
    /// </summary>
    public virtual void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
    {
        if (payload.IsEmpty)
            return;
        int inProcessChannel = reliable ? NetProtocol.ReliableChannel : NetProtocol.UnreliableChannel;
        if (_hub is not null)
        {
            _hub.Send(targetPeerId, payload, inProcessChannel);
            return;
        }
        if (_pipe is not null)
        {
            _pipe.Send(payload, inProcessChannel);
            return;
        }
        if (Peer is null)
            return;

        EnterTransport(nameof(Send));
        try
        {
            Peer.SetTargetPeer(targetPeerId);
            Peer.TransferMode = reliable
                ? MultiplayerPeer.TransferModeEnum.Reliable
                : MultiplayerPeer.TransferModeEnum.Unreliable;
            Peer.TransferChannel = reliable ? NetProtocol.ReliableChannel : NetProtocol.UnreliableChannel;
            // ENetMultiplayerPeer.PutPacket has a ReadOnlySpan overload that copies into ENet's packet buffer
            // without an intermediate managed array — keep the hot send path allocation-free.
            Peer.PutPacket(payload);
        }
        finally { ExitTransport(); }
    }

    /// <summary>Broadcast to every connected peer (server-side convenience).</summary>
    public void Broadcast(ReadOnlySpan<byte> payload, bool reliable)
        => Send((int)MultiplayerPeer.TargetPeerBroadcast, payload, reliable);

    /// <summary>[T65] <see cref="Poll"/> for the in-process ends: every event in the order it was queued, through the
    /// tested dispatch (<see cref="InProcessLink.Dispatch"/>). Both ends see connect and disconnect events like ENet's
    /// (the client with the server's id, 1).</summary>
    private void PollInProcess()
    {
        _inProcessEvents.Clear();
        if (_hub is not null)
            _hub.Drain(_inProcessEvents);
        else
            _pipe!.Drain(_inProcessEvents);
        InProcessLink.Dispatch(_inProcessEvents, PeerConnected, PeerDisconnected, RaisePacket);
        _inProcessEvents.Clear();
    }

    // --- connect/disconnect: ENetMultiplayerPeer raises Godot signals; we bridge them to C# events. ---
    private readonly List<int> _pendingConnects = new();
    private readonly List<int> _pendingDisconnects = new();

    // ENet per-peer UNRELIABLE packet throttle. A fresh peer starts with the throttle pinned near 0 and only
    // recovers it at the default recalc interval (ENET_PEER_PACKET_THROTTLE_INTERVAL = 5000 ms), so for the first
    // ~5 s it DROPS almost every unreliable datagram — which starved the client's input on connect (the player
    // crawled while the client predicted full-speed → the spawn-stutter; confirmed: throttle 0→32 exactly when
    // input began flowing, with loss=0). We reconfigure every peer the moment it connects to recover fast: a SHORT
    // recalc interval + full acceleration → the throttle reaches its max within ~one short interval instead of 5 s,
    // and a modest deceleration still lets it back off under genuine remote congestion. Godot's
    // ENetPacketPeer.ThrottleConfigure == enet_peer_throttle_configure (the change is replicated to the other end).
    // How long a silent peer is kept while a map loads. ENet's own limits are 5 seconds, or 30 for an answer to one packet.
    private const int LoadTimeoutMs = 60_000;
    /// <summary>How long after the game runs again the usual limit comes back.</summary>
    private const ulong SettleMs = 10_000;
    private const int ThrottleIntervalMs = 100;                          // recalc 50× faster than the 5000 ms default
    private const int ThrottleAccel = 32;                                // ENET_PEER_PACKET_THROTTLE_SCALE → max in one interval
    private const int ThrottleDecel = 4;                                 // still backs off on real congestion

    // ENet peer timeout: default minimum is 5 s, which drops a remote co-editor while it imports/builds a large
    // map right after handshake. Give peers 15 s minimum / 45 s maximum before declaring the link dead.
    private const int PeerTimeoutLimit = 32;
    private const int PeerTimeoutMinMs = 15000;
    private const int PeerTimeoutMaxMs = 45000;

    private readonly System.Collections.Generic.List<(int From, int Channel, byte[] Data)> _lastWords = new();

    private static void TakePackets(ENetMultiplayerPeer peer, System.Collections.Generic.List<(int, int, byte[])> into)
    {
        while (peer.GetAvailablePacketCount() > 0)
        {
            int from = peer.GetPacketPeer();
            int channel = peer.GetPacketChannel();
            byte[] data = peer.GetPacket();
            if (data is { Length: > 0 })
                into.Add((from, channel, data));
        }
    }

    protected void HookSignals()
    {
        if (Peer is not { } peer)
            return;
        peer.PeerConnected += id =>
        {
            if (peer.GetPeer((int)id) is { } enetPeer)
            {
                enetPeer.ThrottleConfigure(ThrottleIntervalMs, ThrottleAccel, ThrottleDecel);
                enetPeer.SetTimeout(PeerTimeoutLimit, PeerTimeoutMinMs, PeerTimeoutMaxMs);
            }
            _pendingConnects.Add((int)id);
        };
        peer.PeerDisconnected += id =>
        {
            // Godot's client clears what it received and did not hand out yet as soon as this signal returns. After a
            // long frame the server's last words (a map change, the reason of a kick) arrive in the same poll as the
            // hang-up, so they are taken out here and delivered before the game hears that the link is gone.
            if (id == ServerPeerId)
                TakePackets(peer, _lastWords);
            _pendingDisconnects.Add((int)id);
        };
    }

    protected void DrainConnectionEvents()
    {
        if (_pendingConnects.Count > 0)
        {
            // copy then clear so a handler that sends (re-entrant Poll is not expected, but be safe) can't
            // mutate the list mid-iteration.
            for (int i = 0; i < _pendingConnects.Count; i++)
                PeerConnected?.Invoke(_pendingConnects[i]);
            _pendingConnects.Clear();
        }
        if (_pendingDisconnects.Count > 0)
        {
            for (int i = 0; i < _pendingDisconnects.Count; i++)
                PeerDisconnected?.Invoke(_pendingDisconnects[i]);
            _pendingDisconnects.Clear();
        }
    }

    public virtual void Dispose()
    {
#if DEBUG
        // Stay silent on a healthy session; a non-zero count means the off-thread-transport contract was
        // broken somewhere this run (see the cross-thread guard above).
        if (CrossThreadOverlaps > 0)
            GD.PrintErr($"[NetTransport] {CrossThreadOverlaps} cross-thread accesses this session — see the " +
                        "first CROSS-THREAD ACCESS report above for the offending call site.");
        _depth.Dispose();
#endif
        _hub?.Close();
        _hub = null;
        _pipe?.Disconnect();
        _pipe = null;
        if (Peer is not null)
        {
            Peer.Close();
            Peer.Dispose();
            Peer = null!;
        }
        GC.SuppressFinalize(this);
    }

    // =====================================================================================
    //  Server
    // =====================================================================================

    /// <summary>
    /// The host side: an ENet server bound to a UDP port. Peers connect to it; the server addresses them by
    /// their Godot-assigned positive peer ids (and the server itself is <see cref="ServerPeerId"/>).
    /// </summary>
    public sealed class Server : NetTransport, INetServerTransport
    {
        public override NetTransportKind Kind => NetTransportKind.Enet;

        /// <summary>The connected client peer ids (excludes the server's own id).</summary>
        public IReadOnlyList<int> Peers => _peers;
        public int MaxClients => _maxClients;
        private int _maxClients = 32;
        private readonly List<int> _peers = new();
        private int _enetPeerCount;
        private long _nextIdleEnetPollTicks;
        // Players who joined and are still loading the map. Their game answers nothing meanwhile, and ENet drops a peer
        // that is silent for 5 seconds. A decorated map takes longer than that to load. The value is the time at which the
        // usual limit comes back, or 0 while no input has arrived.
        private readonly Dictionary<int, ulong> _loading = new();
        // What was sent during the load still waits for its answer when the first input arrives, and ENet would count that
        // wait against the usual limit at once.

        private static readonly long IdleEnetPollIntervalTicks = System.Diagnostics.Stopwatch.Frequency / 20; // 20 Hz when no remote ENet peers // capture-audit: ENet idle-poll pacing for remote peers; a capture runs in-process

        private Server() { }

        /// <summary>Attach an in-process local listen-server client bypassing ENet/UDP kernel loopback while keeping
        /// the ENet socket open for any remote LAN/Internet clients.</summary>
        public Client AttachLocalClient()
        {
            var link = new LoopbackLink();
            Loopback = link;
            EnqueuePendingConnect(LocalLoopbackPeerId);
            return Client.CreateLoopback(link);
        }

        INetClientTransport INetServerTransport.AttachLocalClient() => AttachLocalClient();

        public override void Poll()
        {
            // Always drain in-process loopback connection edges & packets at full frame rate (0 syscalls).
            DrainConnectionEvents();
            if (Loopback is { } lb)
            {
                DrainLoopback(lb.ClientToServer, LocalLoopbackPeerId);
                if (!lb.Connected)
                {
                    Loopback = null;
                    if (_peers.Contains(LocalLoopbackPeerId))
                    {
                        EnqueuePendingDisconnect(LocalLoopbackPeerId);
                        DrainConnectionEvents();
                    }
                }
            }

            if (Peer is null)
            {
                if (_hub is not null)
                    base.Poll(); // [T65] the in-process hub has no ENet peer; base.Poll drains it
                return;
            }

            // When remote ENet clients are connected (or no loopback client is attached), poll ENet every frame.
            // On a solo/bot listen server with 0 remote ENet peers, poll ENet at 20 Hz to accept incoming remote
            // connections without paying 600 Hz native ENet/UDP poll syscalls.
            if (_enetPeerCount <= 0 && Loopback is not null)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: ENet idle-poll pacing for remote peers; a capture runs in-process
                if (now < _nextIdleEnetPollTicks)
                    return;
                _nextIdleEnetPollTicks = now + IdleEnetPollIntervalTicks;
            }
            base.Poll();
            if (_loading.Count > 0)
                EndLoading();
        }

        /// <summary>Puts the usual limit back for players who have been in the game for a while.</summary>
        private void EndLoading()
        {
            ulong now = Godot.Time.GetTicksMsec(); // capture-audit: ENet loading-peer grace timer; captures run in-process
            foreach ((int id, ulong due) in _loading)
            {
                if (due == 0 || now < due) continue;
                _loading.Remove(id);
                Peer?.GetPeer(id)?.SetTimeout(0, 0, 0);
            }
        }

        public override void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
        {
            if (payload.IsEmpty) return;
            int ch = reliable ? NetProtocol.ReliableChannel : NetProtocol.UnreliableChannel;
            if (targetPeerId == LocalLoopbackPeerId)
            {
                if (Loopback is { Connected: true } lb)
                    lb.EnqueuePooled(lb.ServerToClient, ch, payload);
                return;
            }
            if (targetPeerId == (int)MultiplayerPeer.TargetPeerBroadcast)
            {
                if (Loopback is { Connected: true } lb)
                    lb.EnqueuePooled(lb.ServerToClient, ch, payload);
                if (_hub is null && _enetPeerCount <= 0)
                    return;
            }
            base.Send(targetPeerId, payload, reliable);
        }

        public override void Flush()
        {
            if (_enetPeerCount > 0)
                base.Flush();
        }

        /// <summary>
        /// True if UDP <paramref name="port"/> is free to host on. Godot's ENet binds with address reuse, so
        /// <see cref="Start"/> "succeeds" even when another program (e.g. a DarkPlaces client, which also
        /// defaults to 26000) already owns the port — that program then swallows the inbound packets and the
        /// listen server's self-connect hangs on the loading screen forever.
        ///
        /// <para>The probe itself lives in <see cref="VortexArena.Net.HostPort.IsFree"/>, which needs no Godot
        /// and is therefore reachable by the test suite — HostPortTests records which part of it is load-bearing
        /// (not the flag you would guess) and what the range check is for. This stays as the entry point a
        /// reader of the transport would look for.</para>
        /// </summary>
        public static bool IsPortFree(int port) => VortexArena.Net.HostPort.IsFree(port);

        /// <summary>
        /// Start listening on <paramref name="port"/> for up to <paramref name="maxClients"/> clients. Returns
        /// the server, or null on failure (port in use, etc.). The caller subscribes to the events and calls
        /// <see cref="Poll"/> each frame. The peer list is maintained from the connect/disconnect signals.
        /// </summary>
        public static Server? Start(int port, int maxClients = 32)
        {
            if (InProcessOnly)
            {
                // [T65] A capture's replay host: no socket at all (see InProcessOnly).
                InProcessLink? hub = InProcessLink.Listen(port, maxClients);
                if (hub is null)
                {
                    GD.PrintErr($"[NetTransport.Server] in-process port {port} is already in use in this process.");
                    return null;
                }
                var local = new Server { _hub = hub, _maxClients = maxClients };
                local.PeerConnected += id => { if (!local._peers.Contains(id)) local._peers.Add(id); };
                local.PeerDisconnected += id => local._peers.Remove(id);
                GD.Print($"[NetTransport.Server] listening IN-PROCESS on {port} (max {maxClients}; no UDP socket).");
                return local;
            }
            var s = new Server { _maxClients = maxClients };
            if (VortexArena.Common.HostThreads.Browser)
            {
                // A page cannot open a UDP port. The player in this page attaches by AttachLocalClient.
                s.PeerConnected += id => { if (!s._peers.Contains(id)) s._peers.Add(id); };
                s.PeerDisconnected += id => s._peers.Remove(id);
                GD.Print($"[NetTransport.Server] no socket in a browser: local player and bots only (max {maxClients}).");
                return s;
            }
            s.Peer = new ENetMultiplayerPeer();
            Error err = s.Peer.CreateServer(port, maxClients, NetProtocol.ChannelCount);
            if (err != Error.Ok)
            {
                GD.PrintErr($"[NetTransport.Server] CreateServer({port}) failed: {err}");
                s.Peer.Dispose();
                return null;
            }
            s.HookSignals();
            s.PeerConnected += id =>
            {
                if (!s._peers.Contains(id)) s._peers.Add(id);
                if (id == LocalLoopbackPeerId) return;
                s._enetPeerCount++;
                s._loading[id] = 0;
                s.Peer?.GetPeer(id)?.SetTimeout(32, LoadTimeoutMs, LoadTimeoutMs);
            };
            // The game runs again on the other end once its input arrives.
            s.PacketReceived += (from, channel, _) =>
            {
                if (channel == NetProtocol.UnreliableChannel && s._loading.TryGetValue(from, out ulong due) && due == 0)
                    s._loading[from] = Godot.Time.GetTicksMsec() + SettleMs; // capture-audit: ENet loading-peer grace timer; captures run in-process
            };
            s.PeerDisconnected += id =>
            {
                s._loading.Remove(id);
                if (s._peers.Remove(id) && id != LocalLoopbackPeerId && s._enetPeerCount > 0)
                    s._enetPeerCount--;
            };
            GD.Print($"[NetTransport.Server] listening on UDP {port} (max {maxClients}).");
            return s;
        }

        /// <summary>Forcibly drop a client (e.g. after a build-parity reject).</summary>
        public void Disconnect(int peerId, bool now = false)
        {
            if (peerId == LocalLoopbackPeerId)
            {
                if (Loopback is { } lb)
                {
                    lb.Connected = false;
                    Loopback = null;
                    EnqueuePendingDisconnect(LocalLoopbackPeerId);
                }
                return;
            }
            if (_hub is not null) { _hub.Disconnect(peerId); return; }
            if (Peer is null) return;
            EnterTransport(nameof(Disconnect));
            try { Peer.DisconnectPeer(peerId, now); }
            finally { ExitTransport(); }
        }

        /// <summary>The connected peer's IP as seen by ENet. Call on the transport thread.</summary>
        public string RemoteAddress(int peerId)
            => _hub is not null || peerId == LocalLoopbackPeerId ? "127.0.0.1" : (Peer?.GetPeer(peerId)?.GetRemoteAddress() ?? "");

        /// <summary>QC <c>CS(e).ping</c> (server/sv_main.qc bot_think / scoreboard.qc SP_PING): a connected
        /// peer's round-trip time in milliseconds — ENet's own smoothed mean RTT estimate for the peer
        /// (<see cref="ENetPacketPeer.PeerStatistic.RoundTripTime"/>, in ms), the "ping" the scoreboard shows.
        /// Returns -1 for an unknown/disconnected peer (a bot / loopback host reads ~0). Mirrors the client-side
        /// <see cref="Client.RoundTripMs"/> so the server can network each human's ping on the score row.</summary>
        public int RoundTripMs(int peerId)
        {
            if (peerId == LocalLoopbackPeerId)
                return Loopback is { Connected: true } lb ? (int)Math.Round(lb.SimulatedRttMs) : -1;
            if (_hub is not null) return _hub.Peers.Contains(peerId) ? 0 : -1; // [T65] in-process: no network, no ping
            if (Peer is null) return -1;
            EnterTransport(nameof(RoundTripMs));
            try
            {
                ENetPacketPeer p = Peer.GetPeer(peerId);
                if (p is null) return -1;
                double rtt = p.GetStatistic(ENetPacketPeer.PeerStatistic.RoundTripTime);
                return (int)System.Math.Round(rtt);
            }
            finally { ExitTransport(); }
        }

        /// <summary>QC <c>CS(e).ping_packetloss</c> (server/world.qc:74): a connected peer's measured packet loss
        /// as a 0..1 fraction. ENet reports <see cref="ENetPacketPeer.PeerStatistic.PacketLoss"/> on a 0..65536
        /// scale (ENET_PEER_PACKET_LOSS_SCALE); we normalize it. Returns 0 for an unknown/disconnected peer.</summary>
        public float PacketLoss(int peerId)
        {
            if (_hub is not null) return 0f;
            if (peerId == LocalLoopbackPeerId)
                return Loopback is { Connected: true } lb ? lb.SimulatedLossFraction : 0f;
            if (Peer is null) return 0f;
            EnterTransport(nameof(PacketLoss));
            try
            {
                ENetPacketPeer p = Peer.GetPeer(peerId);
                if (p is null) return 0f;
                return Mathf.Clamp((float)(p.GetStatistic(ENetPacketPeer.PeerStatistic.PacketLoss) / 65536.0), 0f, 1f);
            }
            finally { ExitTransport(); }
        }

        public override void Dispose()
        {
            if (Loopback is { } lb)
            {
                lb.Connected = false;
                lb.ClearAndReturn();
                Loopback = null;
            }
            base.Dispose();
        }
    }

    // =====================================================================================
    //  Client
    // =====================================================================================

    /// <summary>
    /// The client side: an ENet client connected to one server (or an in-process loopback client on a listen
    /// server). All <see cref="Send"/> targets are the server (<see cref="ServerPeerId"/>);
    /// <see cref="PacketReceived"/> always reports the server as source.
    /// </summary>
    public sealed class Client : NetTransport, INetClientTransport
    {
        public override NetTransportKind Kind => (_pipe is not null || Loopback is not null) ? NetTransportKind.Loopback : NetTransportKind.Enet;

        /// <summary>True once the connection handshake has completed (status == Connected, the [T65] in-process pipe
        /// connected, or loopback active).</summary>
        public bool IsConnected => _pipe is { IsConnected: true }
            || (Loopback is not null
                ? Loopback.Connected
                : (Peer is not null && Peer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connected));

        /// <summary>True while still negotiating the ENet connection (status == Connecting) or the in-process pipe.</summary>
        public bool IsConnecting => _pipe is { IsConnected: false, IsDropped: false }
            || (_pipe is null && Loopback is null
                && Peer is not null && Peer.GetConnectionStatus() == MultiplayerPeer.ConnectionStatus.Connecting);

        /// <summary>Payload bytes received and sent since connecting, without ENet's own headers and resends.</summary>
        public long PayloadBytesIn { get; private set; }
        public long PayloadBytesOut { get; private set; }

        private readonly NetPacketDelayQueue _sendLagQueue = new();
        private readonly NetPacketDelayQueue _recvLagQueue = new();
        private NetSimConfig _simCfg;
        private int _simCvarVer = int.MinValue;
        private static double NowMs => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency; // capture-audit: simulated-lag queue clock (never active in capture)

        private void RefreshSimConfig()
        {
            var cv = VortexArena.Game.Menu.MenuState.Cvars;
            if (cv is null)
                return;
            int ver = cv.ChangeVersion;
            if (ver != 0 && ver == _simCvarVer)
                return;
            _simCvarVer = ver;
            bool wasActive = _simCfg.IsActive;
            _simCfg = NetLagCvars.ReadConfig(cv);
            if (Loopback is { } lb)
            {
                lb.SimulatedRttMs = _simCfg.FakeLagMs;
                lb.SimulatedLossFraction = _simCfg.CombinedLossFraction;
            }
            // If fake lag was just turned off, flush any buffered packets immediately so nothing lingers.
            if (wasActive && !_simCfg.IsActive)
            {
                if (_sendLagQueue.PendingCount > 0)
                    _sendLagQueue.FlushAll(SendImmediate);
                if (_recvLagQueue.PendingCount > 0)
                    _recvLagQueue.FlushAll(DeliverReceived);
            }
        }

        private void SendImmediate(int targetPeerId, int channel, ReadOnlySpan<byte> payload, bool reliable)
        {
            if (payload.IsEmpty) return;
            PayloadBytesOut += payload.Length;
            if (Loopback is { } lb)
            {
                if (!lb.Connected) return;
                lb.EnqueuePooled(lb.ClientToServer, channel, payload);
                return;
            }
            base.Send(targetPeerId, payload, reliable);
        }

        private void DeliverReceived(int fromPeerId, int channel, ReadOnlySpan<byte> payload, bool _)
            => RaisePacketSpan(fromPeerId, channel, payload);

        private void DrainSendLagQueue()
        {
            if (_sendLagQueue.PendingCount > 0)
                _sendLagQueue.DrainDue(NowMs, SendImmediate);
        }

        protected override void OnInboundPacket(int from, int channel, ReadOnlySpan<byte> payload)
        {
            PayloadBytesIn += payload.Length;
            if (_simCfg.IsActive || _recvLagQueue.PendingCount > 0)
            {
                bool reliable = channel == NetProtocol.ReliableChannel;
                _recvLagQueue.Enqueue(from, channel, payload, reliable, NowMs, in _simCfg, isSend: false);
                return;
            }
            RaisePacketSpan(from, channel, payload);
        }

        public int RoundTripMs()
        {
            if (!IsConnected)
                return -1;
            if (_pipe is not null)
                return 0; // [T65] in-process pipe: no network, no ping
            RefreshSimConfig();
            if (Loopback is not null)
                return (int)Math.Round(_simCfg.FakeLagMs);
            ENetPacketPeer p = Peer!.GetPeer(ServerPeerId);
            if (p is null)
                return -1;
            double rtt = p.GetStatistic(ENetPacketPeer.PeerStatistic.RoundTripTime);
            return (int)System.Math.Round(rtt + _simCfg.FakeLagMs);
        }

        public void PingServer()
        {
            if (_pipe is not null || Loopback is not null || Peer is null) return;
            Peer.GetPeer(ServerPeerId)?.Ping();
            Flush();
        }

        private Client() { }

        internal static Client CreateLoopback(LoopbackLink link)
        {
            var c = new Client { Loopback = link };
            GD.Print("[NetTransport.Client] attached via in-process listen-server loopback (0 UDP syscalls).");
            return c;
        }

        public override void Poll()
        {
            RefreshSimConfig();
            DrainSendLagQueue();

            if (Loopback is { } lb)
            {
                DrainLoopback(lb.ServerToClient, ServerPeerId);
                if (_recvLagQueue.PendingCount > 0)
                    _recvLagQueue.DrainDue(NowMs, DeliverReceived);
                return;
            }
            base.Poll();
            if (_recvLagQueue.PendingCount > 0)
                _recvLagQueue.DrainDue(NowMs, DeliverReceived);
            if (_settled != 0 && Godot.Time.GetTicksMsec() >= _settled) // capture-audit: ENet loading-peer grace timer; captures run in-process
            {
                _settled = 0;
                Peer?.GetPeer(ServerPeerId)?.SetTimeout(0, 0, 0);
            }
        }

        private bool _loadingMap;
        private ulong _settled;

        public override void Send(int targetPeerId, ReadOnlySpan<byte> payload, bool reliable)
        {
            if (payload.IsEmpty) return;
            RefreshSimConfig();
            if (_simCfg.IsActive || _sendLagQueue.PendingCount > 0)
            {
                int ch = reliable ? NetProtocol.ReliableChannel : NetProtocol.UnreliableChannel;
                _sendLagQueue.Enqueue(targetPeerId, ch, payload, reliable, NowMs, in _simCfg, isSend: true);
                DrainSendLagQueue();
                return;
            }
            SendImmediate(targetPeerId, reliable ? NetProtocol.ReliableChannel : NetProtocol.UnreliableChannel, payload, reliable);
        }

        public override void Flush()
        {
            DrainSendLagQueue();
            if (Loopback is not null) return;
            base.Flush();
        }

        public override void Dispose()
        {
            _sendLagQueue.Dispose();
            _recvLagQueue.Dispose();
            if (Loopback is { } lb)
            {
                lb.Connected = false;
                lb.ClearAndReturn();
                Loopback = null;
            }
            base.Dispose();
        }

        /// <summary>
        /// Begin connecting to <paramref name="host"/>:<paramref name="port"/>. Returns immediately — the ENet
        /// handshake completes asynchronously; watch <see cref="IsConnected"/> (or the transport-level
        /// <see cref="NetControl.HandshakeAccept"/>) before sending gameplay. Returns null on a setup failure.
        /// </summary>
        public static Client? Connect(string host, int port)
        {
            if (InProcessOnly)
            {
                // [T65] A capture's viewer reaches only the replay host in this process (see InProcessOnly).
                InProcessLink.Client? pipe = InProcessLink.Connect(port);
                if (pipe is null)
                {
                    GD.PrintErr($"[NetTransport.Client] no in-process server on port {port} ({host}); this process "
                                + "connects in-process only.");
                    return null;
                }
                GD.Print($"[NetTransport.Client] connected IN-PROCESS to port {port} as peer {pipe.PeerId}.");
                return new Client { _pipe = pipe };
            }
            var c = new Client();
            c.Peer = new ENetMultiplayerPeer();
            Error err = c.Peer.CreateClient(host, port, NetProtocol.ChannelCount);
            if (err != Error.Ok)
            {
                GD.PrintErr($"[NetTransport.Client] CreateClient({host}:{port}) failed: {err}");
                c.Peer.Dispose();
                return null;
            }
            c.HookSignals();
            // The same on this side: the answers to what was sent before the load are only read after it.
            c.PeerConnected += id =>
            {
                c._loadingMap = true;
                c.Peer?.GetPeer(id)?.SetTimeout(32, 5000, LoadTimeoutMs);
            };
            // The server sends the state of the game once this side has loaded and answers.
            c.PacketReceived += (_, channel, _) =>
            {
                if (!c._loadingMap || channel != NetProtocol.UnreliableChannel) return;
                c._loadingMap = false;
                c._settled = Godot.Time.GetTicksMsec() + SettleMs; // capture-audit: ENet loading-peer grace timer; captures run in-process
            };
            GD.Print($"[NetTransport.Client] connecting to {host}:{port} …");
            return c;
        }

        /// <summary>Send a packet to the server on the chosen channel.</summary>
        public void SendToServer(ReadOnlySpan<byte> payload, bool reliable)
            => Send(ServerPeerId, payload, reliable);

        public NetTransportStats GetStats()
        {
            var (throttle, limit, loss, rtt) = DbgEnetStats();
            return new NetTransportStats(throttle, limit, loss, rtt);
        }

        /// <summary>Diagnostic (surfaced by net_input_trace): the server peer's ENet throttle/loss/RTT stats. The
        /// packet throttle (0..32, ENET_PEER_PACKET_THROTTLE_SCALE) gates UNRELIABLE sends — a low value drops most
        /// of them (the bug the per-peer ThrottleConfigure in HookSignals fixes); packetLoss is ENet's measured loss
        /// (0..65536). Returns (-1,…) if not connected.</summary>
        public (double Throttle, double ThrottleLimit, double Loss, double Rtt) DbgEnetStats()
        {
            if (!IsConnected) return (-1, -1, -1, -1);
            if (_pipe is not null) return (32, 32, 0, 0); // in-process pipe: full throttle, no loss, no RTT
            RefreshSimConfig();
            if (Loopback is not null)
                return (32, 32, _simCfg.CombinedLossFraction * 65536.0, _simCfg.FakeLagMs);
            ENetPacketPeer p = Peer!.GetPeer(ServerPeerId);
            if (p is null) return (-1, -1, -1, -1);
            double enetLoss = p.GetStatistic(ENetPacketPeer.PeerStatistic.PacketLoss);
            double simLoss = _simCfg.CombinedLossFraction * 65536.0;
            return (p.GetStatistic(ENetPacketPeer.PeerStatistic.PacketThrottle),
                    p.GetStatistic(ENetPacketPeer.PeerStatistic.PacketThrottleLimit),
                    Math.Max(enetLoss, simLoss),
                    p.GetStatistic(ENetPacketPeer.PeerStatistic.RoundTripTime) + _simCfg.FakeLagMs);
        }
    }
}
