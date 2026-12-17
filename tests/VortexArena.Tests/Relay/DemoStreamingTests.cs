using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T80 F2] The streaming half of the demo container (planning/specs/demo-replay-and-spectator.md §18.4): the frame
/// codec works on streams that cannot seek, the shared encoder writes the same frames the recorder always wrote, and
/// a streamed recording plays back like a file.
/// </summary>
public class DemoStreamingTests
{
    private sealed class FrameList : IDemoFrameOutput
    {
        public readonly List<(DemoFrameType Type, uint Tick, float Time, byte[] Payload)> Frames = new();

        public void WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
            => Frames.Add((type, tick, serverTime, payload.ToArray()));
    }

    private static void Script(IDemoSink sink, int ticks)
    {
        for (int t = 0; t < ticks; t++)
        {
            sink.RecordTick(TimeAt(t), SceneAt(t, ticks));
            sink.RecordViewAngles(new[] { new DemoViewAngle(1, new System.Numerics.Vector3(t % 30, t, 0)) });
            sink.RecordState(DemoStateChannel.MatchState, new byte[] { 1, (byte)(t / 100) });
            if (t % 9 == 0)
                sink.RecordEventPacket(EventAt(t), reliable: true);
        }
    }

    [Fact]
    public void StreamWriter_And_StreamReader_RoundTrip_On_A_NonSeekable_Stream()
    {
        var encoded = new FrameList();
        var encoder = new DemoFrameEncoder(encoded, TickRate, 1f);
        for (int t = 0; t < 300; t++)
        {
            encoder.RecordTick(TimeAt(t), SceneAt(t, 300));
            if (t % 7 == 0)
                encoder.RecordEventPacket(EventAt(t), reliable: t % 2 == 0);
        }

        var backing = new MemoryStream();
        using (var w = new DemoFormat.StreamWriter(new NonSeekableStream(backing), Header(), leaveOpen: true))
            foreach (var f in encoded.Frames)
                w.WriteFrame(f.Type, f.Tick, f.Time, f.Payload);

        backing.Position = 0;
        using var r = new DemoFormat.StreamReader(new NonSeekableStream(backing));
        Assert.Equal("stormkeep", r.Header.MapName);
        Assert.Equal(2, r.Header.Roster.Count);
        int i = 0;
        while (r.TryReadFrame(out DemoFrame frame))
        {
            var want = encoded.Frames[i++];
            Assert.Equal(want.Type, frame.Type);
            Assert.Equal(want.Tick, frame.Tick);
            Assert.Equal(want.Time, frame.ServerTime);
            Assert.Equal(want.Payload, frame.Payload);
        }
        Assert.False(r.Truncated);
        Assert.Equal(encoded.Frames.Count, i);
    }

    [Fact]
    public void A_Streamed_Recording_Plays_Back_Like_A_File()
    {
        // A pipe-written demo has no index or trailer: the file reader treats it as crash-truncated and scans.
        var encoded = new FrameList();
        var encoder = new DemoFrameEncoder(encoded, TickRate, 1f);
        for (int t = 0; t < 216; t++)
            encoder.RecordTick(TimeAt(t), SceneAt(t, 216));
        var backing = new MemoryStream();
        using (var w = new DemoFormat.StreamWriter(new NonSeekableStream(backing), Header(), leaveOpen: true))
            foreach (var f in encoded.Frames)
                w.WriteFrame(f.Type, f.Tick, f.Time, f.Payload);

        backing.Position = 0;
        using var pb = new DemoPlayback(backing);
        pb.Interpolate = false;
        Assert.True(pb.Seek(1.5));
        AssertSameSet(SceneAt(108, 216), Sample(pb));
    }

    [Fact]
    public void StreamReader_Stops_Cleanly_On_A_Cut_Or_Hostile_Stream()
    {
        var backing = new MemoryStream();
        using (var w = new DemoFormat.StreamWriter(backing, Header(), leaveOpen: true))
        {
            w.WriteFrame(DemoFrameType.Keyframe, 1, 1f, new byte[] { 0, 0 });
            w.WriteFrame(DemoFrameType.Event, 1, 1f, new byte[] { 1, 2, 3, 4 });
        }
        byte[] all = backing.ToArray();

        // cut inside the second frame's payload
        using (var r = new DemoFormat.StreamReader(new MemoryStream(all[..^2])))
        {
            Assert.True(r.TryReadFrame(out _));
            Assert.False(r.TryReadFrame(out _));
            Assert.True(r.Truncated);
        }

        // a frame claiming a 2 GiB payload is refused without allocating it
        byte[] hostile = (byte[])all.Clone();
        int secondFrame = all.Length - (DemoFormat.FrameHeadBytes + 4);
        BitConverter.GetBytes(int.MaxValue).CopyTo(hostile, secondFrame + 9);
        using (var r = new DemoFormat.StreamReader(new MemoryStream(hostile)))
        {
            Assert.True(r.TryReadFrame(out _));
            Assert.False(r.TryReadFrame(out _));
            Assert.True(r.Truncated);
        }
    }

    [Fact]
    public void Header_Bytes_RoundTrip_And_Malformed_Headers_Are_Refused()
    {
        DemoHeaderInfo h = Header();
        h.Kind = DemoKind.Relay;
        h.MapHash = "abc123";
        byte[] bytes = DemoFormat.EncodeHeader(h);
        Assert.True(DemoFormat.TryDecodeHeader(bytes, out DemoHeaderInfo? back));
        Assert.Equal(DemoKind.Relay, back!.Kind);
        Assert.Equal("abc123", back.MapHash);
        Assert.Equal(2, back.Roster.Count);
        Assert.Equal("bravo", back.Roster[1].Name);

        Assert.False(DemoFormat.TryDecodeHeader(bytes[..^1], out _));               // cut
        Assert.False(DemoFormat.TryDecodeHeader(new byte[] { 1, 2, 3 }, out _));    // not a header
        byte[] trailing = new byte[bytes.Length + 1];
        bytes.CopyTo(trailing, 0);
        Assert.False(DemoFormat.TryDecodeHeader(trailing, out _));                  // trailing garbage
        byte[] badRate = (byte[])bytes.Clone();
        BitConverter.GetBytes(float.NaN).CopyTo(badRate, 10);
        Assert.False(DemoFormat.TryDecodeHeader(badRate, out _));                   // NaN tick rate
    }

    [Fact]
    public void The_Recorder_Writes_Exactly_The_Shared_Encoders_Frames()
    {
        // The relay uplink and a .xgd file must carry the same bytes, frame for frame.
        var file = new MemoryStream();
        var rec = new DemoRecorder(file, Header(), keyframeIntervalSeconds: 1f, leaveOpen: true);
        Script(rec, 200);
        rec.Stop();

        var encoded = new FrameList();
        var sink = new EncoderSink(new DemoFrameEncoder(encoded, TickRate, 1f));
        Script(sink, 200);

        file.Position = 0;
        using var reader = new DemoFormat.Reader(file);
        long offset = reader.FirstFrameOffset;
        int i = 0;
        while (reader.ReadFrameAt(ref offset, out DemoFrame frame))
        {
            var want = encoded.Frames[i++];
            Assert.Equal(want.Type, frame.Type);
            Assert.Equal(want.Tick, frame.Tick);
            Assert.Equal(want.Payload, frame.Payload);
        }
        Assert.Equal(encoded.Frames.Count, i);
    }

    [Fact]
    public void ForceKeyframe_Makes_The_Next_Tick_A_Complete_Anchor()
    {
        var encoded = new FrameList();
        var encoder = new DemoFrameEncoder(encoded, TickRate, keyframeIntervalSeconds: 100f);
        encoder.RecordTick(TimeAt(0), SceneAt(0, 10));
        encoder.RecordState(DemoStateChannel.MatchState, new byte[] { 7 });
        encoder.RecordTick(TimeAt(1), SceneAt(1, 10));
        Assert.Equal(DemoFrameType.Snapshot, encoded.Frames[^1].Type);
        encoder.ForceKeyframe();
        encoded.Frames.Clear();
        encoder.RecordTick(TimeAt(2), SceneAt(2, 10));
        Assert.Equal(DemoFrameType.Keyframe, encoded.Frames[0].Type);
        Assert.Equal(DemoFrameType.State, encoded.Frames[1].Type); // every sticky block re-emitted behind it
    }

    [Fact]
    public void FanOut_Routes_Chat_By_Each_Sinks_Own_Policy()
    {
        var server = new CountingSink(DemoKind.Server);
        var relay = new CountingSink(DemoKind.Relay);
        IDemoSink fan = DemoSinkFanOut.Combine(server, relay)!;
        byte[] line = DemoEventIndex.EncodeChat("hi");
        fan.RecordChat(DemoChatScope.Public, line);
        fan.RecordChat(DemoChatScope.Team, line);
        fan.RecordChat(DemoChatScope.Private, line);
        Assert.Equal(2, server.Events); // public + team in an omniscient server recording
        Assert.Equal(1, relay.Events);  // the relay feed: public only (team chat never leaves the match server)
        Assert.Same(server, DemoSinkFanOut.Combine(null, server));
        Assert.Null(DemoSinkFanOut.Combine(null, null));
    }

    private sealed class CountingSink : IDemoSink
    {
        public CountingSink(DemoKind kind) => Kind = kind;
        public DemoKind Kind { get; }
        public int Events;
        public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities) { }
        public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable) => Events++;
    }

    /// <summary>The bare encoder as a sink, to compare with the recorder.</summary>
    private sealed class EncoderSink : IDemoSink
    {
        private readonly DemoFrameEncoder _e;
        public EncoderSink(DemoFrameEncoder e) => _e = e;
        public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities) => _e.RecordTick(serverTime, entities);
        public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable) => _e.RecordEventPacket(packet, reliable);
        public void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles) => _e.RecordViewAngles(angles);
        public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block) => _e.RecordState(channel, block);
    }
}
