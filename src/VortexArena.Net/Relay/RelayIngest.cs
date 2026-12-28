using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>What the relay's uplink listener needs from its transport (ENet in the game, in-memory in tests).</summary>
public interface IRelayListenerTransport
{
    /// <summary>Queue one reliable datagram to <paramref name="peerId"/>.</summary>
    void Send(int peerId, ReadOnlySpan<byte> datagram);

    /// <summary>Close <paramref name="peerId"/> after what was queued to it is flushed.</summary>
    void Disconnect(int peerId);

    /// <summary>Drop <paramref name="peerId"/> at once, nothing flushed and no disconnect event raised (a peer that never
    /// handshook, or one that would not finish closing). Frees its transport slot now rather than after a timeout.</summary>
    void Abort(int peerId) => Disconnect(peerId);
}

/// <summary>
/// [T80 F2] One match stream as the relay holds it: the header and config the server sent, the ring buffer, the
/// recording. A stream outlives a link blip: a match server that reconnects with the same map and a clock that has
/// not gone backwards resumes the same stream (same buffer, same file), so viewers see a short freeze, not a restart.
/// </summary>
public sealed class RelayStream
{
    internal RelayStream(uint id, RelayHello hello, DemoHeaderInfo header)
    {
        Id = id;
        Hello = hello;
        Header = header;
        Buffer = new RelayFrameBuffer(header);
    }

    public uint Id { get; }

    /// <summary>What the match server said about itself in its handshake.</summary>
    public RelayHello Hello { get; internal set; }

    public DemoHeaderInfo Header { get; }

    public RelayFrameBuffer Buffer { get; }

    /// <summary>The delay and chat policy in force (the last valid StreamConfig).</summary>
    public RelayStreamConfig Config { get; internal set; } = new(0f, 0f, RelayChatPolicy.RelayOnly);

    /// <summary>The recording, when the relay records (<c>sv_relay_record</c>).</summary>
    public RelayRecorder? Recorder { get; internal set; }

    /// <summary>A link currently feeds this stream.</summary>
    public bool Connected { get; internal set; }

    /// <summary>When the feeding link dropped (relay clock), for the resume window.</summary>
    public double DisconnectedAt { get; internal set; }

    /// <summary>Finalized by a goodbye, replacement or expiry of the resume window. The buffer still plays out.</summary>
    public bool Ended => EndedAt.HasValue;

    /// <summary>Relay time of finalization, including for a stream still queued behind another delayed match.</summary>
    internal double? EndedAt { get; set; }

    /// <summary>The next match in presentation order. Ingest can be several short maps ahead of the viewer host.</summary>
    public RelayStream? Next { get; internal set; }

    /// <summary>The connection feeding this stream, or -1. Only that connection's frames go into the buffer, and only
    /// its loss marks the stream disconnected.</summary>
    internal int FeederPeerId { get; set; } = -1;
}

/// <summary>
/// [T80 F2] The relay's uplink listener (spec §18.3, §18.8): accepts match-server connections, runs the listener
/// handshake on each, admits ONE stream at a time (<see cref="RelayRejectCode.Busy"/> for the rest), throttles failed
/// handshakes per network (<see cref="JoinFailureThrottle"/>, the join-password rules), drops connections that do not
/// finish the handshake in time, and turns an established link's feed into a <see cref="RelayStream"/>: buffer, recorder,
/// config. Acks what it received (the uplink's back-pressure) and sends spectator chat up when the stream's policy says
/// so. Pure; the transport and the clock are the host's. Main thread only.
/// </summary>
public sealed class RelayIngest
{
    /// <summary>A connection must finish the handshake this fast (seconds).</summary>
    public const double HandshakeTimeout = 10.0;

    /// <summary>How long a dropped stream waits for its server to come back and resume it (seconds).</summary>
    public const double ResumeWindow = 60.0;

    /// <summary>Connections that have not finished the handshake, per network (<see cref="JoinFailureThrottle.KeyFor"/>).
    /// A further one from that network is dropped on connect, so one address cannot hold the uplink port's slots.</summary>
    public const int MaxPendingPerNetwork = 2;

    /// <summary>How long a refused or dropped connection may take to finish closing before it is aborted (seconds). A
    /// peer that never acknowledges the disconnect would otherwise hold its slot until the transport times it out.</summary>
    public const double CloseGrace = 2.0;

    private readonly IRelayListenerTransport _transport;
    private readonly Func<string> _key;
    private readonly uint _buildParity;
    private readonly Dictionary<int, Conn> _conns = new();
    private readonly JoinFailureThrottle _throttle = new();
    private readonly BitWriter _w = new(256);
    private readonly List<int> _scratch = new();
    private uint _nextStreamId = 1;

    private sealed class Conn
    {
        public int PeerId;
        public string Address = "";
        public string ThrottleKey = "";
        public double ConnectedAt;
        public RelayListenerHandshake? Handshake;
        public bool Established;
        public bool HeaderSeen;
        public bool FirstFrameSeen;
        public uint ReceivedBytes;
        public uint AckedBytes;
        public bool Closing;
        public double ClosingAt;
        public RelayStream? Fed; // the stream this connection opened or resumed
        public RelayStreamConfig? PendingConfig;
        public DemoHeaderInfo? Header;
        // Connection-local: a link failure mid-group must never carry a partial keyframe across a resume.
        public readonly List<DemoFrame> Keyframe = new();
    }

    /// <param name="transport">Sends and disconnects.</param>
    /// <param name="key">The relay's key (<c>sv_relay_key</c>), read at each handshake so a change applies to the next one.</param>
    /// <param name="buildParity">This build's <c>NetProtocol.BuildParity()</c>.</param>
    public RelayIngest(IRelayListenerTransport transport, Func<string> key, uint buildParity)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _buildParity = buildParity;
    }

    /// <summary>The stream being received or most recently received, or null.</summary>
    public RelayStream? Stream { get; private set; }

    /// <summary>Addresses (IP text, as <see cref="JoinFailureThrottle.KeyFor"/> normalizes them) allowed to push; empty
    /// = any address that proves the key (<c>--relay &lt;upstream&gt;</c> fills it).</summary>
    public HashSet<string> AllowedUpstreams { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Called when a NEW stream starts (not on a resume): the host boots its viewer side on the stream's map.</summary>
    public Action<RelayStream>? StreamStarted { get; set; }

    /// <summary>Called when the link feeding a stream drops (it may still resume within <see cref="ResumeWindow"/>).</summary>
    public Action<RelayStream, string>? LinkLost { get; set; }

    /// <summary>Called once on finalization (<see cref="RelayStream.Ended"/>), never for a temporary outage.</summary>
    public Action<RelayStream>? StreamEnded { get; set; }

    /// <summary>Opens the recording for a new stream, or returns null to not record (<c>sv_relay_record 0</c>).</summary>
    public Func<RelayStream, RelayRecorder?>? OpenRecorder { get; set; }

    public Action<string>? Log { get; set; }

    /// <summary>Handshakes refused, by reason (diagnostics and tests).</summary>
    public int Refusals { get; private set; }

    /// <summary>Connections the ingest is tracking, closing ones included (diagnostics and tests).</summary>
    public int ConnectionCount => _conns.Count;

    /// <summary>
    /// A transport connection opened. Refused on the spot, before it can hold a slot for the handshake timeout, when it
    /// is not from the configured upstream, its network is throttled, or its network already has
    /// <see cref="MaxPendingPerNetwork"/> handshakes open (spec §18.3: the uplink port's slots are few, and a stranger
    /// who connects and stays silent must not be able to keep the real match server out).
    /// </summary>
    public void OnConnected(int peerId, string address, double now)
    {
        var c = new Conn
        {
            PeerId = peerId,
            Address = address ?? "",
            ThrottleKey = JoinFailureThrottle.KeyFor(address ?? ""),
            ConnectedAt = now,
        };
        _conns[peerId] = c;
        if (AllowedUpstreams.Count > 0 && !AllowedUpstreams.Contains(c.ThrottleKey))
        {
            Refuse(c, RelayRejectCode.Unspecified, "this relay only accepts its configured match server", now);
            return;
        }
        double wait = _throttle.RetryAfter(c.ThrottleKey, now);
        if (wait > 0)
        {
            Refuse(c, RelayRejectCode.RateLimited, $"too many failed attempts; retry in {Math.Ceiling(wait):0} s", now);
            return;
        }
        int pending = 0;
        foreach (Conn o in _conns.Values)
            if (!o.Established && !o.Closing && o.ThrottleKey == c.ThrottleKey)
                pending++;
        if (pending > MaxPendingPerNetwork)
        {
            Refusals++;
            Log?.Invoke($"[relay] refused uplink from {c.Address}: too many open handshakes from its network");
            Abort(c);
        }
    }

    /// <summary>A transport connection closed.</summary>
    public void OnDisconnected(int peerId, double now)
    {
        if (!_conns.Remove(peerId, out Conn? c))
            return;
        LoseFeed(c, now);
    }

    /// <summary>If <paramref name="c"/> was feeding its stream, the stream now waits for its server to come back.</summary>
    private void LoseFeed(Conn c, double now)
    {
        if (c.Established && c.Fed is { Connected: true } s && s.FeederPeerId == c.PeerId)
        {
            s.Connected = false;
            s.FeederPeerId = -1;
            s.DisconnectedAt = now;
            LinkLost?.Invoke(s, "the match server's link dropped");
        }
    }

    /// <summary>Close at once (no flush, no transport event): forget the connection here too.</summary>
    private void Abort(Conn c)
    {
        _conns.Remove(c.PeerId);
        c.Closing = true;
        _transport.Abort(c.PeerId);
    }

    /// <summary>One datagram from a connection.</summary>
    public void OnPacket(int peerId, byte[] data, double now)
    {
        if (!_conns.TryGetValue(peerId, out Conn? c) || c.Closing)
            return;
        if (!c.Established)
        {
            Handshake(c, data, now);
            return;
        }
        if (!Feed(c, data, now))
            Drop(c, "malformed or unexpected uplink message", now);
    }

    /// <summary>Per frame: time out stalled handshakes, abort connections that will not finish closing, ack what
    /// arrived, end a stream whose resume window passed.</summary>
    public void Pump(double now)
    {
        _scratch.Clear();
        _scratch.AddRange(_conns.Keys);
        foreach (int id in _scratch)
        {
            if (!_conns.TryGetValue(id, out Conn? c))
                continue;
            if (c.Closing)
            {
                if (now - c.ClosingAt > CloseGrace)
                {
                    LoseFeed(c, now);
                    Abort(c);
                }
                continue;
            }
            if (!c.Established && now - c.ConnectedAt > HandshakeTimeout)
            {
                // Counted like a wrong key: a network that keeps opening silent connections soon waits before each
                // new one is even looked at, so it cannot cycle through the slots every timeout.
                _throttle.RecordFailure(c.ThrottleKey, now);
                Refusals++;
                Log?.Invoke($"[relay] dropping uplink from {c.Address}: no handshake within {HandshakeTimeout:0} s");
                Abort(c);
                continue;
            }
            if (c.Established && c.ReceivedBytes != c.AckedBytes)
            {
                _w.Reset();
                RelayFeed.WriteAck(_w, c.ReceivedBytes);
                _transport.Send(c.PeerId, _w.WrittenSpan);
                c.AckedBytes = c.ReceivedBytes;
            }
        }
        if (Stream is { Connected: false, Ended: false } s && now - s.DisconnectedAt > ResumeWindow)
            EndStream(s, now, "its match server did not come back");
    }

    /// <summary>Finalize a stream nobody will resume: close its recording (index and trailer written, so a later crash
    /// of the relay cannot truncate it) and tell the host.</summary>
    private void EndStream(RelayStream s, double now, string why)
    {
        s.Connected = false;
        s.FeederPeerId = -1;
        s.EndedAt = now;
        s.Recorder?.Stop();
        Log?.Invoke($"[relay] stream {s.Id} ended: {why}");
        StreamEnded?.Invoke(s);
    }

    /// <summary>Send a relay viewer's chat line to the match server, when the stream's policy lets it. The relay applies
    /// its own per-viewer flood rules before this (the game's chat code); the match server applies an aggregate limit.</summary>
    public bool SendSpectatorChat(RelayStream watched, string sender, string text)
    {
        if (Stream is not { Connected: true } s || !ReferenceEquals(watched, s)
            || s.Config.Chat != RelayChatPolicy.SpectatorsToPlayers
            || string.IsNullOrWhiteSpace(text))
            return false;
        // Only to the server feeding the stream the viewers watch, never to another connection.
        if (!_conns.TryGetValue(s.FeederPeerId, out Conn? c) || !c.Established || c.Closing)
            return false;
        _w.Reset();
        new RelayChat(RelayMessageId.SpectatorChat, sender ?? "", text).Write(_w);
        _transport.Send(c.PeerId, _w.WrittenSpan);
        return true;
    }

    /// <summary>Stop the current stream's recording (shutdown).</summary>
    public void StopRecording()
    {
        Stream?.Recorder?.Stop();
    }

    // ---- handshake -------------------------------------------------------------------------------------------

    private void Handshake(Conn c, byte[] data, double now)
    {
        if (c.Handshake is null)
        {
            // First packet: refuse before spending an HMAC when the network is throttled, the address is not the
            // configured upstream, or a stream is already flowing.
            double wait = _throttle.RetryAfter(c.ThrottleKey, now);
            if (wait > 0)
            {
                Refuse(c, RelayRejectCode.RateLimited, $"too many failed attempts; retry in {Math.Ceiling(wait):0} s", now);
                return;
            }
            if (Stream is { Connected: true })
            {
                Refuse(c, RelayRejectCode.Busy, "this relay already carries a match", now);
                return;
            }
            c.Handshake = new RelayListenerHandshake(_key() ?? "", _buildParity, _nextStreamId);
        }
        _w.Reset();
        bool reply = c.Handshake.Receive(data, _w);
        if (reply)
            _transport.Send(c.PeerId, _w.WrittenSpan);
        switch (c.Handshake.State)
        {
            case RelayHandshakeState.Failed:
                if (c.Handshake.RejectCode == RelayRejectCode.BadKey)
                    _throttle.RecordFailure(c.ThrottleKey, now);
                Refusals++;
                Log?.Invoke($"[relay] refused uplink from {c.Address}: {c.Handshake.FailureReason}");
                BeginClose(c, now);
                break;
            case RelayHandshakeState.Established:
                _throttle.RecordSuccess(c.ThrottleKey);
                c.Established = true;
                // Checked again here: another connection may have taken the stream while this one handshook (two
                // servers racing during a resume window, or a reconnect racing a half-open old link).
                if (Stream is { Connected: true })
                {
                    Drop(c, "this relay already carries a match", now);
                    return;
                }
                Log?.Invoke($"[relay] uplink from {c.Address} authenticated ('{c.Handshake.Hello!.ServerName}', map {c.Handshake.Hello.Map})");
                break;
        }
    }

    private void Refuse(Conn c, RelayRejectCode code, string reason, double now)
    {
        _w.Reset();
        new RelayReject(code, reason).Write(_w);
        _transport.Send(c.PeerId, _w.WrittenSpan);
        Refusals++;
        Log?.Invoke($"[relay] refused uplink from {c.Address}: {reason}");
        BeginClose(c, now);
    }

    private void BeginClose(Conn c, double now)
    {
        c.Closing = true;
        c.ClosingAt = now;
        _transport.Disconnect(c.PeerId);
    }

    // ---- the feed --------------------------------------------------------------------------------------------

    private bool Feed(Conn c, byte[] data, double now)
    {
        RelayMessageId id = RelayCodec.PeekId(data);
        var r = new BitReader(data.AsSpan(1));
        switch (id)
        {
            case RelayMessageId.StreamConfig:
            {
                if (!RelayStreamConfig.TryRead(ref r, out RelayStreamConfig? config))
                    return false;
                c.PendingConfig = config;
                // A same-map reconnect can still be a restart. Do not apply the next match's (possibly shorter)
                // delay to the previous match until the first frame confirms the clock did not reset.
                if (c.FirstFrameSeen && FedStream(c) is { } s)
                    s.Config = config!;
                return true;
            }
            case RelayMessageId.StreamHeader:
            {
                if (c.HeaderSeen || !RelayFeed.TryReadStreamHeader(ref r, out DemoHeaderInfo? header))
                    return false;
                if (header!.BuildParity != _buildParity)
                    return false; // the Hello already matched; a header that disagrees is a broken server
                if (Stream is { Connected: true })
                    return false; // someone else's stream is flowing (see the Established check)
                c.HeaderSeen = true;
                c.Header = header;
                OpenStream(c, DemoFormat.CloneHeader(header), now);
                return true;
            }
            case RelayMessageId.Frame:
            {
                if (!c.HeaderSeen || FedStream(c) is not { } s)
                    return false;
                if (!RelayFeed.TryReadFrame(ref r, out DemoFrameType type, out uint tick, out float time, out byte[] payload))
                    return false;
                c.ReceivedBytes = unchecked(c.ReceivedBytes + (uint)data.Length);
                if (!c.FirstFrameSeen)
                {
                    c.FirstFrameSeen = true;
                    // A resumed stream whose clock went backwards (the server restarted the map) is a new stream.
                    if (s.Buffer.HasKeyframe && time < s.Buffer.NewestServerTime)
                        s = NewStream(c, DemoFormat.CloneHeader(c.Header!), now);
                    else if (c.PendingConfig is { } cfg)
                        s.Config = cfg;
                }
                // One reliable channel, not necessarily one poll. Older uplinks have no explicit end:
                // a later stamp or a graceful Bye closes their last group.
                if (c.Keyframe.Count != 0)
                {
                    if (time < c.Keyframe[0].ServerTime)
                        return false;
                    if (time > c.Keyframe[0].ServerTime)
                        PublishKeyframe(c, s);
                }
                if (type == DemoFrameType.State && payload is [RelayFeed.KeyframeEnd])
                {
                    PublishKeyframe(c, s);
                    return true;
                }
                if (type == DemoFrameType.Keyframe || c.Keyframe.Count != 0)
                    c.Keyframe.Add(new DemoFrame { Type = type, Tick = tick, ServerTime = time, Payload = payload });
                else
                    PublishFrame(s, type, tick, time, payload);
                return true;
            }
            case RelayMessageId.Marker:
            {
                if (!c.HeaderSeen || FedStream(c) is not { } s || !RelayFeed.TryReadMarker(ref r, out DemoMarker marker))
                    return false;
                c.ReceivedBytes = unchecked(c.ReceivedBytes + (uint)data.Length);
                s.Buffer.AddMarker(marker);
                s.Recorder?.AddMarker(marker);
                return true;
            }
            case RelayMessageId.RosterEntry:
            {
                if (!c.HeaderSeen || FedStream(c) is not { } s || !RelayFeed.TryReadRosterEntry(ref r, out DemoRosterEntry entry))
                    return false;
                c.ReceivedBytes = unchecked(c.ReceivedBytes + (uint)data.Length);
                s.Buffer.AddRosterEntry(entry, c.Keyframe.Count != 0 ? c.Keyframe[0].ServerTime : null);
                s.Recorder?.AddRosterEntry(entry);
                return true;
            }
            case RelayMessageId.PlayerChat:
                return true; // reserved and never sent (chat rides the feed); tolerated, ignored
            case RelayMessageId.Bye:
                if (!RelayBye.TryRead(ref r, out RelayBye? bye))
                    return false;
                if (FedStream(c) is { } closing)
                {
                    PublishKeyframe(c, closing);
                    EndStream(closing, now, bye!.Reason);
                }
                BeginClose(c, now);
                return true;
            default:
                return false;
        }
    }

    private static void PublishKeyframe(Conn c, RelayStream stream)
    {
        foreach (DemoFrame frame in c.Keyframe)
            PublishFrame(stream, frame.Type, frame.Tick, frame.ServerTime, frame.Payload);
        c.Keyframe.Clear();
    }

    private static void PublishFrame(RelayStream stream, DemoFrameType type, uint tick, float time, byte[] payload)
    {
        if (stream.Buffer.Append(type, tick, time, payload))
            stream.Recorder?.WriteFrame(type, tick, time, payload);
    }

    /// <summary>The stream <paramref name="c"/> feeds, or null when it feeds none or was superseded (a frame from a
    /// connection that no longer owns the current stream must never land in another match's buffer).</summary>
    private RelayStream? FedStream(Conn c)
        => c.Fed is { } s && ReferenceEquals(s, Stream) && s.FeederPeerId == c.PeerId ? s : null;

    private void OpenStream(Conn c, DemoHeaderInfo header, double now)
    {
        RelayHello hello = c.Handshake!.Hello!;
        if (Stream is { Connected: false, Ended: false } old && now - old.DisconnectedAt <= ResumeWindow
            && string.Equals(old.Header.MapName, header.MapName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(old.Header.Gametype, header.Gametype, StringComparison.OrdinalIgnoreCase)
            && old.Hello.ServerName == hello.ServerName)
        {
            // A blip: carry on with the same buffer and recording. The first frame is a keyframe (the sink forces one
            // on every new link), so nothing decodes against a frame the blip lost.
            old.Hello = hello;
            old.Connected = true;
            old.FeederPeerId = c.PeerId;
            c.Fed = old;
            Log?.Invoke($"[relay] stream {old.Id} resumed");
            return;
        }
        NewStream(c, header, now);
    }

    private RelayStream NewStream(Conn c, DemoHeaderInfo header, double now)
    {
        var stream = new RelayStream(_nextStreamId++, c.Handshake!.Hello!, header) { Connected = true, FeederPeerId = c.PeerId };
        if (c.PendingConfig is { } cfg)
            stream.Config = cfg;
        if (Stream is { } previous)
        {
            if (!previous.Ended)
                EndStream(previous, now, "a new match took over");
            previous.Next = stream;
        }
        c.Fed = stream;
        Stream = stream;
        try
        {
            stream.Recorder = OpenRecorder?.Invoke(stream);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"[relay] cannot record stream {stream.Id}: {ex.Message}");
        }
        Log?.Invoke($"[relay] stream {stream.Id} started: map {header.MapName}, {header.Gametype}, delay {stream.Config.DelaySeconds:0.#} s");
        StreamStarted?.Invoke(stream);
        return stream;
    }

    private void Drop(Conn c, string reason, double now)
    {
        Log?.Invoke($"[relay] dropping uplink from {c.Address}: {reason}");
        if (c.Established)
        {
            _w.Reset();
            new RelayBye(reason).Write(_w);
            _transport.Send(c.PeerId, _w.WrittenSpan);
        }
        LoseFeed(c, now);
        BeginClose(c, now);
    }
}
