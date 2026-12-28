using System.Collections.Generic;

namespace VortexArena.Net;

/// <summary>What happened on an <see cref="InProcessLink"/> endpoint since its last drain.</summary>
public enum InProcessEventKind : byte
{
    Connected,
    Disconnected,
    Packet,
}

/// <summary>One delivered event: a peer came or went, or a packet arrived on a channel.</summary>
public readonly record struct InProcessEvent(InProcessEventKind Kind, int PeerId, int Channel, byte[]? Payload);

/// <summary>
/// [T65] An in-process stand-in for the ENet link between a listen server and its own viewer
/// (video-capture.md §11.7). A capture's render child hosts the replay and watches it in the same process; over ENet
/// the two still talk through real UDP sockets, and ENet's own timers (retransmit, throttle, ping) run on the wall
/// clock, so WHEN a snapshot or a reliable event reaches the viewer could differ between two renders of one clip.
/// Here a packet is handed straight to the other side's inbox and comes out on that side's next drain, in send
/// order, never dropped, never duplicated: delivery is a function of the call order alone.
///
/// <para>One listening server per port in the process (<see cref="Listen"/>); clients find it by port
/// (<see cref="Connect"/>). Peer ids count up from 2 (ENet hands out positive ids and the server is 1). All members
/// take one lock, so a stray call from another thread is safe, though the capture path is single-threaded.</para>
///
/// <para>The events follow ENet's shape on both ends: the server drains <see cref="InProcessEventKind.Connected"/> /
/// <see cref="InProcessEventKind.Disconnected"/> with the client's id, the client drains them with
/// <see cref="ServerPeerId"/> (ENet's client sees the server connect and go, as peer 1). Like ENet's connection status,
/// a client counts as connected once its drain has handed out the Connected event, and is disconnected at once when
/// dropped (a reject, a kick, the server closing).</para>
///
/// <para>Godot-free so the delivery contract is unit-tested; <c>game/net/NetTransport.cs</c> adapts it when
/// <c>NetTransport.InProcessOnly</c> is set.</para>
/// </summary>
public sealed class InProcessLink
{
    /// <summary>The server's own peer id (as ENet: a client addresses the server as 1).</summary>
    public const int ServerPeerId = 1;

    private static readonly object s_registryLock = new();
    private static readonly Dictionary<int, InProcessLink> s_byPort = new();

    private readonly object _lock = new();
    private readonly Queue<InProcessEvent> _serverInbox = new();
    private readonly Dictionary<int, Client> _clients = new();
    private readonly List<int> _order = new();
    private readonly int _maxClients;
    private int _nextPeerId = 2;
    private bool _closed;

    private InProcessLink(int port, int maxClients)
    {
        Port = port;
        _maxClients = maxClients;
    }

    public int Port { get; }

    /// <summary>The connected client peer ids, in connect order.</summary>
    public IReadOnlyList<int> Peers
    {
        get
        {
            lock (_lock)
                return _order.ToArray();
        }
    }

    /// <summary>Start listening on <paramref name="port"/>. Null when this process already listens there.</summary>
    public static InProcessLink? Listen(int port, int maxClients = 32)
    {
        lock (s_registryLock)
        {
            if (s_byPort.TryGetValue(port, out InProcessLink? existing) && !existing._closed)
                return null;
            var link = new InProcessLink(port, Math.Max(1, maxClients));
            s_byPort[port] = link;
            return link;
        }
    }

    /// <summary>True when an in-process server listens on <paramref name="port"/>.</summary>
    public static bool IsListening(int port)
    {
        lock (s_registryLock)
            return s_byPort.TryGetValue(port, out InProcessLink? l) && !l._closed;
    }

    /// <summary>
    /// Connect to the in-process server on <paramref name="port"/>. The client is connected at once (there is no
    /// handshake to wait for); the server sees <see cref="InProcessEventKind.Connected"/> on its next drain. Null when
    /// nothing listens there or the server is full.
    /// </summary>
    public static Client? Connect(int port)
    {
        InProcessLink? link;
        lock (s_registryLock)
            if (!s_byPort.TryGetValue(port, out link) || link._closed)
                return null;
        lock (link._lock)
        {
            if (link._closed || link._clients.Count >= link._maxClients)
                return null;
            int id = link._nextPeerId++;
            var client = new Client(link, id);
            link._clients[id] = client;
            link._order.Add(id);
            link._serverInbox.Enqueue(new InProcessEvent(InProcessEventKind.Connected, id, 0, null));
            client.Deliver(new InProcessEvent(InProcessEventKind.Connected, ServerPeerId, 0, null));
            return client;
        }
    }

    /// <summary>Server side: move every event queued since the last drain into <paramref name="into"/>, in order.</summary>
    public void Drain(List<InProcessEvent> into)
    {
        lock (_lock)
            while (_serverInbox.Count > 0)
                into.Add(_serverInbox.Dequeue());
    }

    /// <summary>Server side: send to one client, or to all of them for a target of 0 (ENet's broadcast target).
    /// The payload is copied; an unknown peer is ignored.</summary>
    public void Send(int targetPeerId, ReadOnlySpan<byte> payload, int channel)
    {
        if (payload.IsEmpty)
            return;
        lock (_lock)
        {
            if (_closed)
                return;
            if (targetPeerId == 0)
            {
                foreach (int id in _order)
                    _clients[id].Deliver(new InProcessEvent(InProcessEventKind.Packet, ServerPeerId, channel, payload.ToArray()));
                return;
            }
            if (_clients.TryGetValue(targetPeerId, out Client? c))
                c.Deliver(new InProcessEvent(InProcessEventKind.Packet, ServerPeerId, channel, payload.ToArray()));
        }
    }

    /// <summary>Server side: drop a client. It sees itself disconnected at once; the server gets the
    /// <see cref="InProcessEventKind.Disconnected"/> event on its next drain (as ENet raises it on the next poll).</summary>
    public void Disconnect(int peerId)
    {
        lock (_lock)
            DropLocked(peerId);
    }

    /// <summary>Stop listening: every client is disconnected and the port is free again.</summary>
    public void Close()
    {
        lock (_lock)
        {
            if (_closed)
                return;
            foreach (int id in _order.ToArray())
                DropLocked(id);
            _closed = true;
        }
        lock (s_registryLock)
            if (s_byPort.TryGetValue(Port, out InProcessLink? l) && ReferenceEquals(l, this))
                s_byPort.Remove(Port);
    }

    private void DropLocked(int peerId)
    {
        if (!_clients.Remove(peerId, out Client? c))
            return;
        _order.Remove(peerId);
        c.MarkDisconnected();
        c.Deliver(new InProcessEvent(InProcessEventKind.Disconnected, ServerPeerId, 0, null));
        _serverInbox.Enqueue(new InProcessEvent(InProcessEventKind.Disconnected, peerId, 0, null));
    }

    /// <summary>
    /// [T65] Hand drained events to a transport's handlers, in order: the dispatch <c>NetTransport.Poll</c> runs for an
    /// in-process end (kept here, Godot-free, so it is the tested one). A packet with no payload is not delivered.
    /// </summary>
    public static void Dispatch(IReadOnlyList<InProcessEvent> events, Action<int>? connected, Action<int>? disconnected,
        Action<int, int, byte[]>? packet)
    {
        ArgumentNullException.ThrowIfNull(events);
        for (int i = 0; i < events.Count; i++)
        {
            InProcessEvent e = events[i];
            switch (e.Kind)
            {
                case InProcessEventKind.Connected: connected?.Invoke(e.PeerId); break;
                case InProcessEventKind.Disconnected: disconnected?.Invoke(e.PeerId); break;
                default:
                    if (e.Payload is { Length: > 0 } data)
                        packet?.Invoke(e.PeerId, e.Channel, data);
                    break;
            }
        }
    }

    private void FromClient(int peerId, ReadOnlySpan<byte> payload, int channel)
    {
        lock (_lock)
            if (!_closed && _clients.ContainsKey(peerId))
                _serverInbox.Enqueue(new InProcessEvent(InProcessEventKind.Packet, peerId, channel, payload.ToArray()));
    }

    /// <summary>The client end of an in-process connection.</summary>
    public sealed class Client
    {
        private readonly InProcessLink _link;
        private readonly Queue<InProcessEvent> _inbox = new();
        private bool _connected;     // set when a drain hands out the Connected event (ENet: status Connected)
        private bool _dropped;       // set at once when the server drops this client or it leaves

        internal Client(InProcessLink link, int peerId)
        {
            _link = link;
            PeerId = peerId;
        }

        /// <summary>This client's id on the server.</summary>
        public int PeerId { get; }

        /// <summary>True from the drain that handed out the Connected event until this client is dropped.</summary>
        public bool IsConnected
        {
            get
            {
                lock (_link._lock)
                    return _connected && !_dropped;
            }
        }

        /// <summary>True once the server dropped this client or it left (at once, before any drain).</summary>
        public bool IsDropped
        {
            get
            {
                lock (_link._lock)
                    return _dropped;
            }
        }

        /// <summary>Send to the server. Ignored once dropped. The payload is copied. (Unlike ENet, a send before the
        /// connect event was drained is still delivered: the server's Connected event is already ahead of it in the
        /// server's inbox, so the order the server sees is the same either way.)</summary>
        public void Send(ReadOnlySpan<byte> payload, int channel)
        {
            if (payload.IsEmpty)
                return;
            bool dropped;
            lock (_link._lock)
                dropped = _dropped;
            if (!dropped)
                _link.FromClient(PeerId, payload, channel);
        }

        /// <summary>Move every event queued for this client since the last drain into <paramref name="into"/>, in
        /// order: the server's Connected first, then packets, then Disconnected if it was dropped. Packets sent before
        /// a disconnect are still delivered.</summary>
        public void Drain(List<InProcessEvent> into)
        {
            lock (_link._lock)
                while (_inbox.Count > 0)
                {
                    InProcessEvent e = _inbox.Dequeue();
                    if (e.Kind == InProcessEventKind.Connected)
                        _connected = true;
                    into.Add(e);
                }
        }

        /// <summary>Leave: the server sees <see cref="InProcessEventKind.Disconnected"/> on its next drain.</summary>
        public void Disconnect()
        {
            lock (_link._lock)
                _link.DropLocked(PeerId);
        }

        internal void Deliver(InProcessEvent e) => _inbox.Enqueue(e); // under the link lock

        internal void MarkDisconnected() => _dropped = true;        // under the link lock
    }
}
