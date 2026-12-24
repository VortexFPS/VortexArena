using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>Where the match server's uplink stands (<c>relay_status</c>).</summary>
public enum RelayUplinkPhase : byte
{
    /// <summary>No relay configured (<c>sv_relay_uplink</c> empty or the key unusable).</summary>
    Off,
    /// <summary>Waiting out the backoff before the next attempt.</summary>
    Waiting,
    /// <summary>Transport connecting, or the handshake in progress.</summary>
    Connecting,
    /// <summary>Both keys proven; the feed flows.</summary>
    Streaming,
}

/// <summary>What the uplink needs from the match server, sampled on the main thread.</summary>
public interface IRelayUplinkHost
{
    /// <summary><c>sv_relay_uplink</c>: the relay's uplink address, or "" for none.</summary>
    string UplinkAddress { get; }

    /// <summary><c>sv_relay_key</c>.</summary>
    string Key { get; }

    /// <summary>The config to send (delay rule and chat policy from the cvars).</summary>
    RelayStreamConfig StreamConfig { get; }

    /// <summary>The stream header for a new link (map, gametype, roster now, kind <see cref="DemoKind.Relay"/>).</summary>
    DemoHeaderInfo BuildHeader();

    string ServerName { get; }
    string Map { get; }
    string Gametype { get; }
}

/// <summary>
/// [T80 F2] The match server's side of the relay uplink (spec §18.3): dial the relay, prove the key (and check the
/// relay's proof), send the stream config and header, then pump the staged feed, under a window of unacknowledged
/// bytes. Reconnects with exponential backoff and jitter; takes spectator chat back when the policy allows. Pure: time
/// is an argument and the transport is an <see cref="IRelayLink"/>, so every rule here is unit-tested without a socket.
/// Main thread only (the link is an ENet peer).
/// </summary>
public sealed class RelayUplink : IDisposable
{
    /// <summary>The first retry delay and the cap (seconds). A relay that is down costs one connect attempt a minute.</summary>
    public const double MinBackoff = 1.0, MaxBackoff = 60.0;

    /// <summary>A refusal that retrying will not fix (wrong key, wrong build, a relay with no key) waits this long.</summary>
    public const double RefusedBackoff = 120.0;

    /// <summary>A connect or handshake that has not finished in this long is abandoned (seconds).</summary>
    public const double HandshakeTimeout = 10.0;

    private readonly IRelayUplinkHost _host;
    private readonly IRelayLinkFactory _factory;
    private readonly uint _buildParity;
    private readonly Random _jitter;
    private readonly List<byte[]> _inbox = new();
    private readonly List<byte[]> _pending = new();  // drained from the sink, not yet sent (window full)
    private readonly BitWriter _w = new(256);
    private IRelayLink? _link;
    private RelayUplinkHandshake? _handshake;
    private double _attemptStarted;
    private double _nextAttempt;
    private double _backoff = MinBackoff;
    private RelayStreamConfig? _sentConfig;
    private string _address = "";
    private uint _sentBytes;
    private uint _ackedBytes;
    private string _lastLog = "";

    public RelayUplink(IRelayUplinkHost host, IRelayLinkFactory factory, uint buildParity, float tickRate,
        float keyframeIntervalSeconds, int? jitterSeed = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _buildParity = buildParity;
        _jitter = jitterSeed is int seed ? new Random(seed) : new Random();
        Sink = new RelayUplinkSink(tickRate, keyframeIntervalSeconds);
    }

    /// <summary>The tap to install on <c>ServerNet.DemoSink</c> (beside any recorder).</summary>
    public RelayUplinkSink Sink { get; }

    public RelayUplinkPhase Phase { get; private set; } = RelayUplinkPhase.Off;

    /// <summary>The relay's stream id once streaming.</summary>
    public uint StreamId { get; private set; }

    /// <summary>Most unacknowledged feed bytes in flight (default 4 MiB). Checked between frames, treating a
    /// keyframe and its sticky blocks as one frame. Past it the backlog waits or drops and resyncs at its cap.</summary>
    public uint WindowBytes { get; set; } = 4u * 1024 * 1024;

    /// <summary>Unacknowledged feed bytes right now.</summary>
    public uint InFlightBytes => unchecked(_sentBytes - _ackedBytes);

    /// <summary>The last failure or state change worth telling an operator.</summary>
    public string LastStatus { get; private set; } = "";

    /// <summary>Log sink. Each distinct message is logged once in a row, so a dead relay does not fill the log.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Spectator chat from the relay that passed the policy and the aggregate rate limit: (sender, text). The
    /// host shows it to players marked as coming from the relay.</summary>
    public Action<string, string>? SpectatorChat { get; set; }

    /// <summary>The aggregate limit on spectator chat reaching players (spec §18.7): a second, server-side limit on top
    /// of the relay's per-viewer flood control, so even a compromised relay cannot flood the players.</summary>
    public RelayChatLimiter ChatLimiter { get; } = new();

    /// <summary>Spectator chat lines refused (policy off, rate limit, malformed) — diagnostics.</summary>
    public int ChatRefused { get; private set; }

    /// <summary>Drive the uplink. Call once per main-thread frame with a monotonic clock in seconds.</summary>
    public void Pump(double now)
    {
        string address = (_host.UplinkAddress ?? "").Trim();
        string key = _host.Key ?? "";
        if (address.Length == 0 || !RelayAuth.IsUsableKey(key))
        {
            if (Phase != RelayUplinkPhase.Off)
                Disconnect(address.Length == 0 ? "relay uplink turned off" : "sv_relay_key is shorter than 16 bytes", now, retry: false);
            Phase = RelayUplinkPhase.Off;
            Say(address.Length > 0 ? $"[relay] sv_relay_uplink is set but sv_relay_key is shorter than {RelayAuth.MinKeyBytes} bytes; not connecting" : "");
            return;
        }
        if (address != _address && _link is not null)
            Disconnect("relay address changed", now, retry: false);
        _address = address;

        if (_link is null)
        {
            if (Phase == RelayUplinkPhase.Off)
                Phase = RelayUplinkPhase.Waiting;
            if (now < _nextAttempt)
                return;
            StartAttempt(key, now);
            return;
        }

        _inbox.Clear();
        _link.Poll(_inbox);
        foreach (byte[] packet in _inbox)
        {
            if (_link is null)
                break;
            Receive(packet, now);
        }
        if (_link is null)
            return;

        if (_link.State == RelayLinkState.Closed)
        {
            Disconnect(Phase == RelayUplinkPhase.Streaming ? "relay link lost" : "could not reach the relay", now, retry: true);
            return;
        }

        if (Phase == RelayUplinkPhase.Connecting)
        {
            if (_link.State == RelayLinkState.Connected && _handshake!.State == RelayHandshakeState.Idle)
            {
                _w.Reset();
                _handshake.Begin(_w, _host.ServerName, _host.Map, _host.Gametype);
                _link.Send(_w.WrittenSpan);
            }
            else if (now - _attemptStarted > HandshakeTimeout)
            {
                Disconnect("relay handshake timed out", now, retry: true);
            }
            return;
        }

        // Streaming: config changes, then the feed under the window.
        SendConfigIfChanged();
        SendStaged();
    }

    private void SendStaged()
    {
        Sink.Drain(_pending);
        int sent = 0;
        while (sent < _pending.Count && InFlightBytes < WindowBytes)
        {
            byte[] m = _pending[sent++];
            SendFeed(m);
            if (FrameType(m) != DemoFrameType.Keyframe)
                continue;

            // Drain takes the encoder lock, so the complete sticky re-emit is here. Don't let a window
            // stall, backlog drop or shutdown cut it in half. End the group explicitly so a zero-delay
            // relay need not wait for the next sim tick (which might never come).
            while (sent < _pending.Count && FrameType(_pending[sent]) is not (DemoFrameType.Keyframe or DemoFrameType.Snapshot))
                SendFeed(_pending[sent++]);
            _w.Reset();
            RelayFeed.WriteKeyframeEnd(_w, m);
            SendFeed(_w.WrittenSpan);
        }
        _pending.RemoveRange(0, sent);
        if (_pending.Count > 0)
        {
            long held = 0;
            foreach (byte[] m in _pending)
                held += m.Length;
            if (held > Sink.MaxStagedBytes)
            {
                // The relay is not acknowledging (too slow a link, or stalled): drop the backlog and resync with a
                // keyframe rather than let it grow without bound or block the match.
                _pending.RemoveAll(m => RelayCodec.PeekId(m) == RelayMessageId.Frame);
                Sink.DropAndResync();
                Say("[relay] the relay link cannot keep up; dropped the backlog and resynchronized");
            }
        }
    }

    private static DemoFrameType FrameType(byte[] message)
        => RelayCodec.PeekId(message) == RelayMessageId.Frame ? (DemoFrameType)message[1] : 0;

    private void SendFeed(ReadOnlySpan<byte> message)
    {
        _link!.Send(message);
        _sentBytes = unchecked(_sentBytes + (uint)message.Length);
    }

    private void StartAttempt(string key, double now)
    {
        Phase = RelayUplinkPhase.Connecting;
        _attemptStarted = now;
        _handshake = new RelayUplinkHandshake(key, _buildParity);
        _link = _factory.Connect(_address);
        if (_link is null)
            Disconnect($"cannot connect to relay '{_address}'", now, retry: true);
    }

    private void Receive(byte[] packet, double now)
    {
        RelayMessageId id = RelayCodec.PeekId(packet);
        if (Phase == RelayUplinkPhase.Connecting)
        {
            _w.Reset();
            bool reply = _handshake!.Receive(packet, _w);
            if (reply)
                _link!.Send(_w.WrittenSpan);
            if (_handshake.State == RelayHandshakeState.Failed)
            {
                bool hopeless = _handshake.RejectCode is RelayRejectCode.BadKey or RelayRejectCode.BuildMismatch
                    or RelayRejectCode.VersionMismatch or RelayRejectCode.NotConfigured;
                Disconnect(_handshake.FailureReason, now, retry: true, hopeless ? RefusedBackoff : null);
                return;
            }
            if (_handshake.State == RelayHandshakeState.Established)
                BeginStreaming(now);
            return;
        }

        var r = new BitReader(packet.AsSpan(1));
        switch (id)
        {
            case RelayMessageId.Ack:
                if (RelayFeed.TryReadAck(ref r, out uint acked))
                {
                    // Only forward: an ack beyond what was sent, or behind the last one, is a broken relay; ignore it.
                    uint ahead = unchecked(acked - _ackedBytes);
                    if (ahead <= InFlightBytes)
                        _ackedBytes = acked;
                }
                break;
            case RelayMessageId.SpectatorChat:
                if (RelayChat.TryRead(ref r, RelayMessageId.SpectatorChat, out RelayChat? chat)
                    && _sentConfig is { Chat: RelayChatPolicy.SpectatorsToPlayers }
                    && ChatLimiter.TryTake(now))
                    SpectatorChat?.Invoke(chat!.Sender, chat.Text);
                else
                    ChatRefused++;
                break;
            case RelayMessageId.Bye:
                RelayBye.TryRead(ref r, out RelayBye? bye);
                Disconnect($"relay closed the link: {bye?.Reason ?? "(no reason)"}", now, retry: true);
                break;
            default:
                // Anything else from the relay is a protocol error. Drop the link rather than guess.
                Disconnect($"unexpected {id} from the relay", now, retry: true);
                break;
        }
    }

    private void BeginStreaming(double now)
    {
        Phase = RelayUplinkPhase.Streaming;
        StreamId = _handshake!.StreamId;
        _backoff = MinBackoff;
        _sentBytes = 0;
        _ackedBytes = 0;
        _pending.Clear();
        _sentConfig = null;
        SendConfigIfChanged();
        _w.Reset();
        DemoHeaderInfo header = _host.BuildHeader();
        header.Kind = DemoKind.Relay;
        RelayFeed.WriteStreamHeader(_w, header);
        _link!.Send(_w.WrittenSpan);
        Sink.Enabled = true; // next tick is a keyframe
        Say($"[relay] streaming to relay {_address} (stream {StreamId}, delay {_sentConfig!.DelaySeconds:0.#} s)");
    }

    private void SendConfigIfChanged()
    {
        RelayStreamConfig config = _host.StreamConfig;
        if (_sentConfig == config)
            return;
        _w.Reset();
        config.Write(_w);
        _link!.Send(_w.WrittenSpan);
        _sentConfig = config;
    }

    private void Disconnect(string reason, double now, bool retry, double? backoff = null)
    {
        Sink.Enabled = false;
        if (_link is not null)
        {
            if (_link.State == RelayLinkState.Connected && Phase == RelayUplinkPhase.Streaming)
            {
                // A sim tick can finish between the last pump and shutdown. Queue its frames ahead
                // of Bye on the same reliable channel, still respecting a stalled link's window.
                SendStaged();
                _w.Reset();
                new RelayBye(reason).Write(_w);
                _link.Send(_w.WrittenSpan);
            }
            _link.Close();
            _link.Dispose();
            _link = null;
        }
        _handshake = null;
        _pending.Clear();
        _sentConfig = null;
        LastStatus = reason;
        if (retry)
        {
            double wait = backoff ?? _backoff;
            // +-20% jitter so a relay restart is not met by every match server at the same instant.
            wait *= 0.8 + 0.4 * _jitter.NextDouble();
            _nextAttempt = now + wait;
            _backoff = Math.Min(MaxBackoff, _backoff * 2);
            Phase = RelayUplinkPhase.Waiting;
            Say($"[relay] {reason}; retrying in {wait:0} s");
        }
        else
        {
            _nextAttempt = now;
            Phase = RelayUplinkPhase.Off;
            Say($"[relay] {reason}");
        }
    }

    private void Say(string message)
    {
        if (message.Length == 0 || message == _lastLog)
            return;
        _lastLog = message;
        Log?.Invoke(message);
    }

    /// <summary>Close the link with a Bye (map change, shutdown).</summary>
    public void Close(string reason, double now)
    {
        if (_link is not null)
            Disconnect(reason, now, retry: false);
        Phase = RelayUplinkPhase.Off;
    }

    public void Dispose() => Close("server shutting down", 0);
}

/// <summary>
/// [T80 F2] A token bucket for spectator chat reaching players (spec §18.7: e.g. 1 line/s with a burst of 5). Aggregate
/// over the whole relay, applied by the MATCH server, so the players' protection does not depend on the relay
/// behaving. Pure; time is an argument.
/// </summary>
public sealed class RelayChatLimiter
{
    private double _tokens = double.NaN;
    private double _last;

    /// <summary>Lines per second refilled (<c>sv_relay_chat_rate</c>).</summary>
    public double Rate { get; set; } = 1.0;

    /// <summary>Most lines in a burst (<c>sv_relay_chat_burst</c>).</summary>
    public double Burst { get; set; } = 5.0;

    public bool TryTake(double now)
    {
        double rate = double.IsFinite(Rate) && Rate > 0 ? Rate : 0;
        double burst = double.IsFinite(Burst) && Burst >= 1 ? Burst : 1;
        if (double.IsNaN(_tokens))
        {
            _tokens = burst;
            _last = now;
        }
        if (now > _last)
        {
            _tokens = Math.Min(burst, _tokens + (now - _last) * rate);
            _last = now;
        }
        if (_tokens < 1.0)
            return false;
        _tokens -= 1.0;
        return true;
    }
}

/// <summary>
/// [T80 F2] How a relay spectator's line is shown to players: clearly marked as from the relay, the sender name as
/// plain display text (never an identity: the relay vouches for nothing), colour codes and control characters
/// stripped from both halves so a spectator cannot impersonate a player or the server.
/// </summary>
public static class RelaySpectatorChatFormat
{
    public const string Prefix = "^3[relay]^7 ";

    public static string Format(string sender, string text)
    {
        string who = Clean(sender, RelayProtocol.MaxNameBytes);
        string what = Clean(text, RelayProtocol.MaxChatBytes);
        if (who.Length == 0)
            who = "spectator";
        return $"{Prefix}{who}^7: {what}";
    }

    /// <summary>
    /// Split a delivered chat line (what <c>Chat.Say</c> prints: <c>\x01name^7: text</c> for public chat,
    /// <c>\x01\x0d(name) ^7text</c> for spectator chat) back into sender and text. A line of another shape goes up
    /// whole, with no sender: it is still marked as from the relay.
    /// </summary>
    public static (string Sender, string Text) Split(string line)
    {
        string s = (line ?? "").TrimStart('\x01', '\x0d').TrimEnd('\n', '\r');
        int pub = s.IndexOf("^7: ", StringComparison.Ordinal);
        if (pub > 0)
            return (s[..pub], s[(pub + 4)..]);
        int spec = s.IndexOf(") ^7", StringComparison.Ordinal);
        int open = s.IndexOf('(');
        if (spec > 0 && open >= 0 && open < spec)
            return (s[(open + 1)..spec], s[(spec + 4)..]);
        return ("", s);
    }

    /// <summary>Drop DarkPlaces colour codes (<c>^0</c>-<c>^9</c>, <c>^xRGB</c>), control characters and line breaks,
    /// and collapse a doubled caret to one, then bound the length.</summary>
    public static string Clean(string? s, int maxBytes)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '^' && i + 1 < s.Length)
            {
                char n = s[i + 1];
                if (n is >= '0' and <= '9') { i++; continue; }
                if (n == 'x' && i + 4 < s.Length && IsHex(s[i + 2]) && IsHex(s[i + 3]) && IsHex(s[i + 4])) { i += 4; continue; }
                if (n == '^') { sb.Append("^^"); i++; continue; }
            }
            if (c == '^')
            {
                sb.Append("^^"); // a lone caret must not combine with what the formatter appends
                continue;
            }
            if (char.IsControl(c))
                continue;
            sb.Append(c);
        }
        return RelayCodec.Truncate(sb.ToString().Trim(), maxBytes);
    }

    private static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
}
