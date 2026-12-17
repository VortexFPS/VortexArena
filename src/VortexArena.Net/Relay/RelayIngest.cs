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
        public RelayStreamConfig? PendingConfig;
        public DemoHeaderInfo? Header;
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

    /// <summary>Called on every valid StreamConfig (the delay or chat policy may have changed).</summary>
    public Action<RelayStream>? ConfigChanged { get; set; }

    /// <summary>Opens the recording for a new stream, or returns null to not record (<c>sv_relay_record 0</c>).</summary>
    public Func<RelayStream, RelayRecorder?>? OpenRecorder { get; set; }

    public Action<string>? Log { get; set; }

    /// <summary>Handshakes refused, by reason (diagnostics and tests).</summary>
    public int Refusals { get; private set; }

    /// <summary>A transport connection opened.</summary>
    public void OnConnected(int peerId, string address, double now)
    {
        _conns[peerId] = new Conn
        {
            PeerId = peerId,
            Address = address ?? "",
            ThrottleKey = JoinFailureThrottle.KeyFor(address ?? ""),
            ConnectedAt = now,
        };
    }

    /// <summary>A transport connection closed.</summary>
    public void OnDisconnected(int peerId, double now)
    {
        if (!_conns.Remove(peerId, out Conn? c))
            return;
        if (c.Established && Stream is { Connected: true } s)
        {
            s.Connected = false;
            s.DisconnectedAt = now;
            LinkLost?.Invoke(s, "the match server's link dropped");
        }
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

    /// <summary>Per frame: time out stalled handshakes, ack what arrived, end a stream whose resume window passed.</summary>
    public void Pump(double now)
    {
        _scratch.Clear();
        _scratch.AddRange(_conns.Keys);
        foreach (int id in _scratch)
        {
            Conn c = _conns[id];
            if (c.Closing)
                continue;
            if (!c.Established && now - c.ConnectedAt > HandshakeTimeout)
            {
                Drop(c, "no handshake", now);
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
    }

    /// <summary>Send a relay viewer's chat line to the match server, when the stream's policy lets it. The relay applies
    /// its own per-viewer flood rules before this (the game's chat code); the match server applies an aggregate limit.</summary>
    public bool SendSpectatorChat(string sender, string text)
    {
        if (Stream is not { Connected: true } s || s.Config.Chat != RelayChatPolicy.SpectatorsToPlayers
            || string.IsNullOrWhiteSpace(text))
            return false;
        foreach (Conn c in _conns.Values)
        {
            if (!c.Established || c.Closing)
                continue;
            _w.Reset();
            new RelayChat(RelayMessageId.SpectatorChat, sender ?? "", text).Write(_w);
            _transport.Send(c.PeerId, _w.WrittenSpan);
            return true;
        }
        return false;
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
            if (AllowedUpstreams.Count > 0 && !AllowedUpstreams.Contains(c.ThrottleKey))
            {
                Refuse(c, RelayRejectCode.Unspecified, "this relay only accepts its configured match server", now);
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
                c.Closing = true;
                _transport.Disconnect(c.PeerId);
                break;
            case RelayHandshakeState.Established:
                _throttle.RecordSuccess(c.ThrottleKey);
                c.Established = true;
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
        c.Closing = true;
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
                if (c.HeaderSeen && Stream is { } s)
                {
                    s.Config = config!;
                    ConfigChanged?.Invoke(s);
                }
                return true;
            }
            case RelayMessageId.StreamHeader:
            {
                if (c.HeaderSeen || !RelayFeed.TryReadStreamHeader(ref r, out DemoHeaderInfo? header))
                    return false;
                if (header!.BuildParity != _buildParity)
                    return false; // the Hello already matched; a header that disagrees is a broken server
                c.HeaderSeen = true;
                c.Header = header;
                OpenStream(c, DemoFormat.CloneHeader(header), now);
                return true;
            }
            case RelayMessageId.Frame:
            {
                if (!c.HeaderSeen || Stream is not { } s)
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
                }
                if (s.Buffer.Append(type, tick, time, payload))
                    s.Recorder?.WriteFrame(type, tick, time, payload);
                return true;
            }
            case RelayMessageId.Marker:
            {
                if (!c.HeaderSeen || Stream is not { } s || !RelayFeed.TryReadMarker(ref r, out DemoMarker marker))
                    return false;
                c.ReceivedBytes = unchecked(c.ReceivedBytes + (uint)data.Length);
                s.Buffer.AddMarker(marker);
                s.Recorder?.AddMarker(marker);
                return true;
            }
            case RelayMessageId.RosterEntry:
            {
                if (!c.HeaderSeen || Stream is not { } s || !RelayFeed.TryReadRosterEntry(ref r, out DemoRosterEntry entry))
                    return false;
                c.ReceivedBytes = unchecked(c.ReceivedBytes + (uint)data.Length);
                s.Buffer.AddRosterEntry(entry);
                s.Recorder?.AddRosterEntry(entry);
                return true;
            }
            case RelayMessageId.PlayerChat:
                return true; // reserved and never sent (chat rides the feed); tolerated, ignored
            case RelayMessageId.Bye:
                RelayBye.TryRead(ref r, out RelayBye? bye);
                Log?.Invoke($"[relay] match server closed the uplink: {bye?.Reason ?? "(no reason)"}");
                c.Closing = true;
                _transport.Disconnect(c.PeerId);
                OnDisconnected(c.PeerId, now);
                return true;
            default:
                return false;
        }
    }

    private void OpenStream(Conn c, DemoHeaderInfo header, double now)
    {
        RelayHello hello = c.Handshake!.Hello!;
        if (Stream is { Connected: false } old && now - old.DisconnectedAt <= ResumeWindow
            && string.Equals(old.Header.MapName, header.MapName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(old.Header.Gametype, header.Gametype, StringComparison.OrdinalIgnoreCase)
            && old.Hello.ServerName == hello.ServerName)
        {
            // A blip: carry on with the same buffer and recording. The first frame is a keyframe (the sink forces one
            // on every new link), so nothing decodes against a frame the blip lost.
            old.Hello = hello;
            old.Connected = true;
            if (c.PendingConfig is { } cfg)
            {
                old.Config = cfg;
                ConfigChanged?.Invoke(old);
            }
            Log?.Invoke($"[relay] stream {old.Id} resumed");
            return;
        }
        NewStream(c, header, now);
    }

    private RelayStream NewStream(Conn c, DemoHeaderInfo header, double now)
    {
        Stream?.Recorder?.Stop();
        var stream = new RelayStream(_nextStreamId++, c.Handshake!.Hello!, header) { Connected = true };
        if (c.PendingConfig is { } cfg)
            stream.Config = cfg;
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
        ConfigChanged?.Invoke(stream);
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
        c.Closing = true;
        _transport.Disconnect(c.PeerId);
        OnDisconnected(c.PeerId, now);
    }
}
