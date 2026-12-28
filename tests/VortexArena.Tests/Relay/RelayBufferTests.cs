using System;
using System.Collections.Generic;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T80 F2] The relay's ring buffer, its delay gate and the live clock (planning/specs/demo-replay-and-spectator.md
/// §18.4): delay 0 and above, the never-backwards / never-jump rules, eviction by whole keyframe groups, and the
/// feed codecs that fill it.
/// </summary>
public class RelayBufferTests
{
    /// <summary>A buffer filled with <paramref name="ticks"/> of the scripted match, keyframes every
    /// <paramref name="keyEvery"/> s, a chat event every 9 ticks.</summary>
    private static RelayFrameBuffer Filled(int ticks, float keyEvery = 1f)
    {
        var buffer = new RelayFrameBuffer(Header());
        var sink = new BufferOutput(buffer);
        var encoder = new DemoFrameEncoder(sink, TickRate, keyEvery);
        for (int t = 0; t < ticks; t++)
        {
            encoder.RecordTick(TimeAt(t), SceneAt(t, ticks));
            if (t % 9 == 0)
                encoder.RecordEventPacket(EventAt(t), reliable: true);
        }
        return buffer;
    }

    internal sealed class BufferOutput : IDemoFrameOutput
    {
        private readonly RelayFrameBuffer _b;
        public BufferOutput(RelayFrameBuffer b) => _b = b;
        public void WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
            => _b.Append(type, tick, serverTime, payload.ToArray());
    }

    // ---- the buffer ----

    [Fact]
    public void Append_Refuses_Deltas_Before_A_Keyframe_And_Frames_Out_Of_Order()
    {
        var b = new RelayFrameBuffer(Header());
        Assert.False(b.Append(DemoFrameType.Snapshot, 1, 1f, new byte[4]));
        Assert.True(b.Append(DemoFrameType.Keyframe, 2, 2f, new byte[] { 0, 0 }));
        Assert.False(b.Append(DemoFrameType.Snapshot, 1, 1.5f, new byte[4]));
        Assert.False(b.Append(DemoFrameType.Event, 2, float.NaN, new byte[2]));
        Assert.Equal(3, b.Refused);
        Assert.Equal(1, b.Count);
    }

    [Fact]
    public void The_View_Shows_Nothing_Past_The_Horizon()
    {
        RelayFrameBuffer b = Filled(720); // 10 s
        IDemoFrameSource view = b.View;
        b.Horizon = TimeAt(144); // 2 s in
        Assert.Equal(TimeAt(144), view.LastServerTime, 4);
        long offset = view.FirstFrameOffset;
        float last = 0f;
        while (view.ReadFrameAt(ref offset, out DemoFrame frame))
            last = frame.ServerTime;
        Assert.True(last <= TimeAt(144));
        Assert.True(view.TryFindKeyframeAtOrBefore(TimeAt(700), out DemoFormat.KeyframeIndexEntry key));
        Assert.True(key.ServerTime <= TimeAt(144), "a seek far ahead lands on the last keyframe BEFORE the horizon");
    }

    [Fact]
    public void Markers_Past_The_Horizon_Stay_Hidden()
    {
        // A marker announces a frag: shown before the delayed picture reaches it, it would leak what the delay hides.
        RelayFrameBuffer b = Filled(720);
        uint tickIn3s = (uint)MathF.Round(TimeAt(216) * TickRate);
        b.AddMarker(new DemoMarker(1, tickIn3s, DemoMarkerSource.Auto, DemoMarkerKind.Kill, "alpha fragged bravo", -1));
        b.Horizon = TimeAt(144);
        Assert.Empty(b.View.Markers);
        b.Horizon = TimeAt(300);
        Assert.Single(b.View.Markers);
        Assert.Single(b.AllMarkers());
    }

    [Fact]
    public void Trim_Evicts_Whole_Keyframe_Groups_And_Never_The_Live_One()
    {
        RelayFrameBuffer b = Filled(72 * 20); // 20 s, a keyframe a second
        b.Horizon = TimeAt(72 * 15);
        b.Trim(maxSeconds: 5.0, maxBytes: long.MaxValue);
        float earliest = b.EarliestServerTime;
        Assert.InRange(TimeAt(72 * 15) - earliest, 5f - 0.01f, 6f + 0.01f);
        // what is left starts on a keyframe, so a playback opened now can prime from it
        Assert.True(b.View.TryPeekFrameHead(b.View.FirstFrameOffset, out DemoFrameType type, out _, out _, out _));
        Assert.Equal(DemoFrameType.Keyframe, type);

        // A byte cap smaller than what the delay needs keeps the live group (and everything after it): the cap gives
        // way, never the delay.
        b.Trim(maxSeconds: 1e9, maxBytes: 1);
        Assert.True(b.OverBudget);
        Assert.True(b.EarliestServerTime <= TimeAt(72 * 15));
        Assert.True(b.View.TryFindKeyframeAtOrBefore(TimeAt(72 * 15), out _));
    }

    [Fact]
    public void Evicted_Offsets_Read_As_Nothing_Not_As_Another_Frame()
    {
        RelayFrameBuffer b = Filled(72 * 10);
        long first = b.View.FirstFrameOffset;
        b.Horizon = TimeAt(72 * 9);
        b.Trim(2.0, long.MaxValue);
        Assert.False(b.View.TryPeekFrameHead(first, out _, out _, out _, out _));
        Assert.True(b.View.FirstFrameOffset > first);
    }

    // ---- the live clock ----

    [Fact]
    public void Zero_Delay_Tracks_The_Newest_Frame()
    {
        var clock = new RelayLiveClock { Delay = 0 };
        Assert.Equal(10.0, clock.Advance(0.0, 10.0, 10.0));
        Assert.Equal(10.5, clock.Advance(0.5, 10.0, 10.5), 6);
        // a late burst: the playhead holds at the newest frame rather than running ahead of it
        Assert.Equal(10.5, clock.Advance(0.5, 10.0, 10.5), 6);
        // behind again: it catches up at the drift rate instead of jumping to the newest frame
        Assert.Equal(10.5 + 0.2 * RelayLiveClock.DriftRate, clock.Advance(0.2, 10.0, 11.2), 6);
    }

    [Fact]
    public void A_Delay_Shows_Nothing_Until_The_Stream_Is_That_Old()
    {
        var clock = new RelayLiveClock { Delay = 30 };
        Assert.True(double.IsNaN(clock.Advance(1.0, 100.0, 110.0)));
        Assert.True(double.IsNaN(clock.Advance(1.0, 100.0, 129.9)));
        Assert.Equal(100.5, clock.Advance(1.0, 100.0, 130.5), 6);
        Assert.Equal(101.5, clock.Advance(1.0, 100.0, 131.5), 6);
        Assert.Equal(30.0, clock.EffectiveDelay(131.5), 6);
    }

    [Fact]
    public void A_Longer_Delay_Holds_And_Never_Goes_Backwards()
    {
        var clock = new RelayLiveClock { Delay = 0 };
        clock.Advance(0, 0, 50);
        Assert.Equal(50.0, clock.Playhead);
        clock.Delay = 10;
        for (int i = 0; i < 100; i++)
            clock.Advance(0.1, 0, 50 + (i + 1) * 0.1); // the stream moves on 10 s
        Assert.Equal(50.0, clock.Playhead, 6);           // held the whole time (target was at or behind it)
        clock.Advance(0.5, 0, 60.5);
        Assert.Equal(50.5, clock.Playhead, 6);           // now plays on, 10 s behind
    }

    [Fact]
    public void A_Shorter_Delay_Drains_Without_A_Jump()
    {
        var clock = new RelayLiveClock { Delay = 30 };
        double newest = 100;
        clock.Advance(0, 0, newest);
        Assert.Equal(70.0, clock.Playhead);
        clock.Delay = 0;
        clock.CatchupRate = 1.25;
        double prev = clock.Playhead;
        double maxStep = 0;
        for (int i = 0; i < 72 * 200 && clock.Draining(newest); i++)
        {
            newest += 1.0 / 72;
            clock.Advance(1.0 / 72, 0, newest);
            maxStep = Math.Max(maxStep, clock.Playhead - prev);
            prev = clock.Playhead;
        }
        Assert.False(clock.Draining(newest));
        Assert.True(maxStep <= 1.25 / 72 + 1e-9, $"largest step {maxStep * 72:0.00} ticks; a jump would be seconds");
        Assert.True(clock.EffectiveDelay(newest) <= RelayLiveClock.Tolerance + 1e-6);
    }

    [Fact]
    public void Catchup_Rate_Is_Clamped_And_Drift_Correction_Is_Always_On()
    {
        var clock = new RelayLiveClock { CatchupRate = 9 };
        Assert.Equal(RelayLiveClock.MaxCatchupRate, clock.CatchupRate);
        clock.CatchupRate = 0.5;
        Assert.Equal(1.0, clock.CatchupRate);
        clock.Delay = 0;
        clock.Advance(0, 0, 10);
        clock.Advance(1.0, 0, 12); // 2 s behind after one second: drains at the 2% drift rate
        Assert.Equal(10.0 + RelayLiveClock.DriftRate, clock.Playhead, 6);
    }

    // ---- the feed codecs ----

    [Fact]
    public void Feed_Messages_RoundTrip()
    {
        var w = new BitWriter();
        RelayFeed.WriteFrame(w, DemoFrameType.Event, 777, 12.5f, new byte[] { 9, 8, 7 });
        var r = new BitReader(w.WrittenSpan[1..]);
        Assert.True(RelayFeed.TryReadFrame(ref r, out DemoFrameType type, out uint tick, out float time, out byte[] payload));
        Assert.Equal((DemoFrameType.Event, 777u, 12.5f), (type, tick, time));
        Assert.Equal(new byte[] { 9, 8, 7 }, payload);

        w.Reset();
        RelayFeed.WriteStreamHeader(w, Header());
        r = new BitReader(w.WrittenSpan[1..]);
        Assert.True(RelayFeed.TryReadStreamHeader(ref r, out DemoHeaderInfo? h));
        Assert.Equal("stormkeep", h!.MapName);

        w.Reset();
        var marker = new DemoMarker(3, 900, DemoMarkerSource.User, DemoMarkerKind.UserBookmark, "nice", 2, 4f, 1f);
        RelayFeed.WriteMarker(w, marker);
        r = new BitReader(w.WrittenSpan[1..]);
        Assert.True(RelayFeed.TryReadMarker(ref r, out DemoMarker m));
        Assert.Equal(marker, m);

        w.Reset();
        RelayFeed.WriteRosterEntry(w, new DemoRosterEntry(5, "charlie", 1, "nyx", 1));
        r = new BitReader(w.WrittenSpan[1..]);
        Assert.True(RelayFeed.TryReadRosterEntry(ref r, out DemoRosterEntry e));
        Assert.Equal(("charlie", 5), (e.Name, e.NetId));

        w.Reset();
        RelayFeed.WriteAck(w, 0xFFFFFFF0u);
        r = new BitReader(w.WrittenSpan[1..]);
        Assert.True(RelayFeed.TryReadAck(ref r, out uint acked));
        Assert.Equal(0xFFFFFFF0u, acked);
    }

    [Fact]
    public void Feed_Refuses_Malformed_Frames()
    {
        var w = new BitWriter();
        w.WriteByte((byte)DemoFrameType.Input); // never on the uplink
        w.WriteULong(1);
        w.WriteFloat(1f);
        var r = new BitReader(w.WrittenSpan);
        Assert.False(RelayFeed.TryReadFrame(ref r, out _, out _, out _, out _));

        w.Reset();
        w.WriteByte((byte)DemoFrameType.Snapshot);
        w.WriteULong(1);
        w.WriteFloat(float.PositiveInfinity);
        r = new BitReader(w.WrittenSpan);
        Assert.False(RelayFeed.TryReadFrame(ref r, out _, out _, out _, out _));

        w.Reset();
        w.WriteByte((byte)DemoFrameType.Snapshot);
        w.WriteULong(1); // cut before the time
        r = new BitReader(w.WrittenSpan);
        Assert.False(RelayFeed.TryReadFrame(ref r, out _, out _, out _, out _));

        r = new BitReader(new byte[] { 1, 2, 3 });
        Assert.False(RelayFeed.TryReadStreamHeader(ref r, out _));
    }
}
