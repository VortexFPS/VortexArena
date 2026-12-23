using System;
using System.Collections.Generic;

namespace VortexArena.Net.Demo;

/// <summary>[T80] Where encoded demo frames go: a <c>.xgd</c> file (<see cref="DemoFormat.Writer"/>) or the relay
/// uplink's outbound queue. Payload spans are only valid during the call.</summary>
public interface IDemoFrameOutput
{
    void WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload);
}

/// <summary>
/// [T80] The demo FRAME encoder, split out of <see cref="DemoRecorder"/> so the recorder and the relay uplink write
/// byte-identical streams (planning/specs/demo-replay-and-spectator.md §18.4: "the uplink and the relay's recorder
/// share one frame codec"). It owns everything that decides WHAT a frame is: the keyframe cadence and the delta
/// baseline, re-emitting every sticky state block and a full view-angle set right after each keyframe (so a keyframe
/// is a complete seek anchor), and the "only when changed" gates for state and view angles. It owns nothing about
/// WHERE frames go (<see cref="IDemoFrameOutput"/>) or what a file adds on top (index, roster, trailer).
///
/// <para>Not thread-safe; the owner serializes (the recorder holds its lock around every call).</para>
/// </summary>
public sealed class DemoFrameEncoder
{
    private readonly IDemoFrameOutput _out;
    private readonly float _keyframeInterval;
    private readonly float _tickRate;
    private readonly BitWriter _payload = new(4096);

    private readonly Dictionary<int, NetEntityState> _previous = new();
    // [T78 recorder gaps] Keyed by (channel, key): one block per channel, except the per-player PlayerView channel, which
    // holds one block per live player (DemoLiveState.KeyOf). A tombstone is written once and then forgotten, so a
    // keyframe re-emits only the players still there.
    private readonly Dictionary<(DemoStateChannel Channel, int Key), byte[]> _states = new();
    private readonly Dictionary<int, (ushort Pitch, ushort Yaw)> _viewAngles = new();
    private readonly List<DemoViewAngle> _angleScratch = new();
    private bool _fullAnglesPending = true;
    private bool _forceKeyframe;

    public DemoFrameEncoder(IDemoFrameOutput output, float tickRate, float keyframeIntervalSeconds)
    {
        _out = output ?? throw new ArgumentNullException(nameof(output));
        _tickRate = tickRate > 0f ? tickRate : 72f;
        _keyframeInterval = keyframeIntervalSeconds > 0f ? keyframeIntervalSeconds : DemoRecorder.DefaultKeyframeIntervalSeconds;
    }

    /// <summary>A first (key)frame was written: events, angles and state have a time anchor.</summary>
    public bool HasFrame { get; private set; }

    /// <summary>The tick and server time of the last entity frame (the stamp events and state blocks take).</summary>
    public uint LastTick { get; private set; }
    public float LastServerTime { get; private set; }

    /// <summary>The previous tick's entity set — the delta baseline. Valid until the next <see cref="RecordTick"/>.</summary>
    public IReadOnlyDictionary<int, NetEntityState> Previous => _previous;

    /// <summary>Make the next <see cref="RecordTick"/> a keyframe whatever the cadence says. The uplink uses it after
    /// dropping frames under back-pressure, and on a fresh link: a delta against frames the far end never got would
    /// decode into garbage, a keyframe resynchronizes everything (entities, every state block, every view angle).</summary>
    public void ForceKeyframe() => _forceKeyframe = true;

    /// <summary>[T80] The next <see cref="RecordTick"/> will write a keyframe (nothing yet, or one was forced and not
    /// yet written). The relay sink holds its other taps back while this is true.</summary>
    public bool KeyframePending => !HasFrame || _forceKeyframe;

    /// <summary>The tick number for a server time (derived from the clock, not a frame counter: one host frame may
    /// span several sim ticks on a catch-up frame, and the timestamp is the authoritative timeline).</summary>
    public uint TickFor(float serverTime) => (uint)Math.Max(0, (long)MathF.Round(serverTime * _tickRate));

    /// <summary>Encode this tick's entity set: a keyframe (plus every state block) on cadence, else a delta.</summary>
    public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        uint tick = TickFor(serverTime);
        bool keyframe = !HasFrame || _forceKeyframe || serverTime - _lastKeyframeTime >= _keyframeInterval;
        if (keyframe)
        {
            _payload.Reset();
            DemoFormat.EncodeKeyframe(_payload, entities);
            // Cleared BEFORE the write: an output that drops what it holds while staging this very keyframe (the relay
            // sink's back-pressure) calls ForceKeyframe from inside WriteFrame, and that request must survive. [T80]
            _forceKeyframe = false;
            _out.WriteFrame(DemoFrameType.Keyframe, tick, serverTime, _payload.WrittenSpan);
            _lastKeyframeTime = serverTime;
            // [T78] Make the keyframe a complete seek anchor for the v3 state too: every sticky block right behind
            // it, and the next view-angle frame a full set. Playback then rebuilds them from the keyframe forward.
            foreach (KeyValuePair<(DemoStateChannel Channel, int Key), byte[]> kv in _states)
                WriteState(tick, serverTime, kv.Key.Channel, kv.Value);
            _fullAnglesPending = true;
        }
        else
        {
            _payload.Reset();
            DemoFormat.EncodeSnapshotDelta(_payload, entities, _previous);
            _out.WriteFrame(DemoFrameType.Snapshot, tick, serverTime, _payload.WrittenSpan);
        }

        _previous.Clear();
        foreach (KeyValuePair<int, NetEntityState> kv in entities)
            _previous[kv.Key] = kv.Value;
        HasFrame = true;
        LastServerTime = serverTime;
        LastTick = tick;
    }

    private float _lastKeyframeTime;

    /// <summary>Encode a verbatim event packet at the last tick. False (nothing written) before the first frame or
    /// for an empty packet: an event with no time anchor cannot be placed on the timeline.</summary>
    public bool RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable)
    {
        if (!HasFrame || packet.IsEmpty)
            return false;
        _payload.Reset();
        _payload.WriteByte(reliable ? 1 : 0);
        _payload.WriteBytes(packet);
        _out.WriteFrame(DemoFrameType.Event, LastTick, LastServerTime, _payload.WrittenSpan);
        return true;
    }

    /// <summary>[match events] Encode one match event at the last tick. False before the first frame (no anchor).</summary>
    public bool RecordMatchEvent(in DemoMatchEvent e)
    {
        if (!HasFrame)
            return false;
        _payload.Reset();
        e.Encode(_payload);
        _out.WriteFrame(DemoFrameType.MatchEvent, LastTick, LastServerTime, _payload.WrittenSpan);
        return true;
    }

    /// <summary>Encode the view angles that changed at wire precision (every player right after a keyframe).</summary>
    public void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles)
    {
        if (!HasFrame)
            return;
        bool full = _fullAnglesPending;
        _angleScratch.Clear();
        for (int i = 0; i < angles.Count; i++)
        {
            DemoViewAngle a = angles[i];
            var q = (DemoFormat.QuantizeAngle(a.Angles.X), DemoFormat.QuantizeAngle(a.Angles.Y));
            if (!full && _viewAngles.TryGetValue(a.NetId, out var last) && last == q)
                continue; // unchanged at wire precision: costs nothing
            _angleScratch.Add(a);
        }
        if (full)
            _viewAngles.Clear();
        foreach (DemoViewAngle a in _angleScratch)
            _viewAngles[a.NetId] = (DemoFormat.QuantizeAngle(a.Angles.X), DemoFormat.QuantizeAngle(a.Angles.Y));
        if (full || _angleScratch.Count > 0)
        {
            _payload.Reset();
            DemoFormat.EncodeViewAngles(_payload, _angleScratch, full);
            _out.WriteFrame(DemoFrameType.ViewAngles, LastTick, LastServerTime, _payload.WrittenSpan);
        }
        _fullAnglesPending = false;
    }

    /// <summary>Encode a sticky state block when it differs from the last one written on its channel (on its key, for a
    /// keyed channel). A tombstone for a key never written, or already gone, writes nothing.</summary>
    public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        if (!HasFrame)
            return;
        var key = (channel, DemoLiveState.KeyOf(channel, block));
        if (DemoLiveState.IsTombstone(channel, block))
        {
            if (_states.Remove(key))
                WriteState(LastTick, LastServerTime, channel, block);
            return;
        }
        if (_states.TryGetValue(key, out byte[]? last) && block.SequenceEqual(last))
            return;
        byte[] copy = block.ToArray();
        _states[key] = copy;
        WriteState(LastTick, LastServerTime, channel, copy);
    }

    /// <summary>[T78 recorder gaps] Forget a keyed block without writing anything (the relay sink, while it is not
    /// staging, so the keyframe it writes next does not re-emit a player who left in the meantime).</summary>
    public void ForgetState(DemoStateChannel channel, int key) => _states.Remove((channel, key));

    private void WriteState(uint tick, float serverTime, DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        _payload.Reset();
        _payload.WriteByte((byte)channel);
        _payload.WriteBytes(block);
        _out.WriteFrame(DemoFrameType.State, tick, serverTime, _payload.WrittenSpan);
    }
}
