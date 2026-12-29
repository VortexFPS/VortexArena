using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80 F2] The match server's tap into the relay uplink: an <see cref="IDemoSink"/> (installed on <c>ServerNet.DemoSink</c>
/// beside any recording, through <see cref="DemoSinkFanOut"/>) that encodes the omniscient feed with the SAME
/// <see cref="DemoFrameEncoder"/> a <c>.xgd</c> uses and stages each frame as a ready-to-send uplink datagram.
///
/// <para><b>Threads.</b> The taps run on the sim thread (the worker when <c>sv_threaded</c>); <see cref="RelayUplink"/>
/// drains on the main thread, which owns the ENet peer. One lock between them, held for an encode or a list swap.</para>
///
/// <para><b>Back-pressure.</b> The sim never blocks on the network. Staged bytes are capped
/// (<see cref="MaxStagedBytes"/>); past the cap everything staged is dropped and the encoder is told to make its next
/// tick a keyframe, which resynchronizes the relay completely (entities, every state block, every view angle). The
/// relay's viewers lose the dropped span's events (a hitch in the feed), never correctness: a delta is never sent
/// against a frame the relay did not get. Markers and roster entries are small and survive a drop.</para>
///
/// <para><b>Chat.</b> <see cref="Kind"/> is <see cref="DemoKind.Relay"/>, so only public chat enters the feed: team chat
/// and private messages never leave the match server (spec §18.7).</para>
/// </summary>
public sealed class RelayUplinkSink : IDemoSink, IDemoFrameOutput
{
    private readonly object _sync = new();
    private readonly DemoFrameEncoder _encoder;
    private readonly BitWriter _w = new(4096);
    private List<byte[]> _staged = new();
    private List<byte[]> _spare = new();
    private long _stagedBytes;
    private bool _enabled;
    private uint _nextMarkerId = 1;
    private readonly Dictionary<int, float> _lastBookmark = new();

    // The newest block on each sticky state channel, kept while disabled too: ServerNet's tap hands a block over only
    // when it CHANGES, so a link that comes up mid-match would otherwise show no scoreboard until the next frag.
    // [T78 recorder gaps] Keyed like the encoder's (one per channel, one per player on PlayerView); a tombstone drops the key.
    private readonly Dictionary<(DemoStateChannel Channel, int Key), byte[]> _latestStates = new();
    private bool _resendStates;

    // Set when the sink is turned on or drops its backlog, cleared by the next RecordTick (which writes the forced
    // keyframe). In between, the encoder's LastTick/LastServerTime still name the tick before the gap, so an event,
    // state block, view angle or marker encoded then would be stamped with a stale time that the relay accepts (it is
    // not older than the relay's newest frame) and plays out of place. Such taps are held back instead: state blocks
    // ride the keyframe's re-emit (_latestStates), events and angles of that partial tick are part of the gap.
    private bool _awaitingKeyframe = true;

    public RelayUplinkSink(float tickRate, float keyframeIntervalSeconds)
    {
        _encoder = new DemoFrameEncoder(this, tickRate, keyframeIntervalSeconds);
    }

    /// <summary>Most staged bytes before a drop-and-resync (default 8 MiB: several seconds of a busy match).</summary>
    public long MaxStagedBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>How many times the staged queue overflowed and was dropped (diagnostics, <c>relay_status</c>).</summary>
    public int Drops { get; private set; }

    public DemoKind Kind => DemoKind.Relay;

    /// <summary>
    /// Start or stop staging. Off while the link is not established (frames would have nowhere to go, and a delta
    /// encoded then would reference a baseline the relay never got). Turning it on forces a keyframe and clears
    /// anything left over, so the first frame a new link carries is a complete one.
    /// </summary>
    public bool Enabled
    {
        get
        {
            lock (_sync)
                return _enabled;
        }
        set
        {
            lock (_sync)
            {
                if (value && !_enabled)
                {
                    _staged.Clear();
                    _stagedBytes = 0;
                    _encoder.ForceKeyframe();
                    _resendStates = true;
                    _awaitingKeyframe = true;
                }
                _enabled = value;
            }
        }
    }

    /// <summary>Move everything staged into <paramref name="into"/> (main thread). Order is preserved.</summary>
    public void Drain(List<byte[]> into)
    {
        lock (_sync)
        {
            (_staged, _spare) = (_spare, _staged);
            _stagedBytes = 0;
        }
        into.AddRange(_spare);
        _spare.Clear();
    }

    /// <summary>The uplink could not keep up (its in-flight window is full and the stage grew past the cap): drop and
    /// resync. Also called from <see cref="Stage"/> on overflow.</summary>
    public void DropAndResync()
    {
        lock (_sync)
            DropLocked();
    }

    private void DropLocked()
    {
        // Keep the small, non-frame messages (markers, roster): losing a frag marker or a player's name would outlive the
        // hitch. Everything else is superseded by the keyframe the encoder writes next.
        _staged.RemoveAll(m => RelayCodec.PeekId(m) == RelayMessageId.Frame);
        _stagedBytes = 0;
        foreach (byte[] m in _staged)
            _stagedBytes += m.Length;
        _encoder.ForceKeyframe();
        _resendStates = true;
        _awaitingKeyframe = true;
        Drops++;
    }

    private void Stage(byte[] datagram)
    {
        _staged.Add(datagram);
        _stagedBytes += datagram.Length;
        if (_stagedBytes > MaxStagedBytes)
            DropLocked();
    }

    void IDemoFrameOutput.WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
    {
        _w.Reset();
        RelayFeed.WriteFrame(_w, type, tick, serverTime, payload);
        Stage(_w.ToArray());
    }

    public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        lock (_sync)
        {
            if (!_enabled)
                return;
            _encoder.RecordTick(serverTime, entities);
            // Still pending when staging this very keyframe overflowed and dropped it (DropLocked forced another).
            _awaitingKeyframe = _encoder.KeyframePending;
            if (_resendStates && !_awaitingKeyframe)
            {
                // Right behind the (forced) keyframe: every sticky block the feed has not carried yet.
                _resendStates = false;
                foreach (KeyValuePair<(DemoStateChannel Channel, int Key), byte[]> kv in _latestStates)
                    _encoder.RecordState(kv.Key.Channel, kv.Value);
            }
        }
    }

    public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable)
    {
        lock (_sync)
            if (_enabled && !_awaitingKeyframe)
                _encoder.RecordEventPacket(packet, reliable);
    }

    /// <summary>[match events] A match event is one more frame on the feed: the relay buffers and records it like the
    /// rest, and its timeline publisher sends it on to viewers.</summary>
    public void RecordMatchEvent(in DemoMatchEvent e)
    {
        lock (_sync)
            if (_enabled && !_awaitingKeyframe)
                _encoder.RecordMatchEvent(e);
    }

    public void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles)
    {
        lock (_sync)
            if (_enabled && !_awaitingKeyframe)
                _encoder.RecordViewAngles(angles);
    }

    public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        lock (_sync)
        {
            var key = (Channel: channel, Key: DemoLiveState.KeyOf(channel, block));
            if (DemoLiveState.IsTombstone(channel, block))
            {
                _latestStates.Remove(key);
                if (!_enabled || _awaitingKeyframe)
                    _encoder.ForgetState(channel, key.Key); // not written now, and not re-emitted after the keyframe
            }
            else if (!_latestStates.TryGetValue(key, out byte[]? last) || !block.SequenceEqual(last))
                _latestStates[key] = block.ToArray();
            if (_enabled && !_awaitingKeyframe)
                _encoder.RecordState(channel, block);
        }
    }

    public DemoMarker? AddMarker(DemoMarkerKind kind, string label, int authorNetId, double minIntervalSeconds = 0)
    {
        lock (_sync)
        {
            if (!_enabled || !_encoder.HasFrame || _awaitingKeyframe)
                return null; // no tick on this link yet to pin it to (see _awaitingKeyframe)
            DemoMarkerSource source = kind == DemoMarkerKind.UserBookmark ? DemoMarkerSource.User : DemoMarkerSource.Auto;
            if (source == DemoMarkerSource.User)
            {
                // The same debounce the recorder applies (spec §17.1): a held key is one bookmark, per author.
                if (_lastBookmark.TryGetValue(authorNetId, out float at) && minIntervalSeconds > 0
                    && _encoder.LastServerTime - at < minIntervalSeconds)
                    return null;
                _lastBookmark[authorNetId] = _encoder.LastServerTime;
            }
            var marker = new DemoMarker(_nextMarkerId++, _encoder.LastTick, source, kind, label ?? "",
                source == DemoMarkerSource.User ? authorNetId : -1);
            _w.Reset();
            RelayFeed.WriteMarker(_w, marker);
            Stage(_w.ToArray());
            return marker;
        }
    }

    public void AddRosterEntry(DemoRosterEntry entry)
    {
        lock (_sync)
        {
            if (!_enabled)
                return;
            _w.Reset();
            RelayFeed.WriteRosterEntry(_w, entry);
            Stage(_w.ToArray());
        }
    }
}
