using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Hud;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T78] Format v3, the review pass: view angles sampled on the render clock, the loop keepalive clock following the
/// playhead, the replay match-clock send gate, the shared MatchState and RadarLinks layouts the demo patches and
/// slices, the structural check on untrusted recorded state blocks, the trailer section size cap, the map-hash cache
/// key, the chat line store and the recorder's asset-manifest model scan.
/// </summary>
public partial class DemoFormatV3Tests
{
    // =====================================================================================
    //  View angles on the render clock
    // =====================================================================================

    private const float ReplayT0 = 1000f;

    /// <summary>Drive the playback like a replay host does each tick: advance the playhead, then build a snapshot
    /// stamped with the replay world's clock. Returns the stamp of each copy.</summary>
    private static float[] HostTicks(DemoPlayback pb, int count, int firstCopy, double ticksPerCopy = 1.0)
    {
        var stamps = new float[count];
        var scratch = new Dictionary<int, NetEntityState>();
        for (int k = 0; k < count; k++)
        {
            if (k > 0 || firstCopy > 0)
                pb.Advance(ticksPerCopy * TickDt);
            scratch.Clear();
            stamps[k] = ReplayT0 + (firstCopy + k) * TickDt;
            pb.CopyEntities(scratch, stamps[k]);
        }
        return stamps;
    }

    private static MemoryStream RecordYawEqualsTick(int ticks)
        => Record(ticks, (t, rec) => rec.RecordViewAngles(new[] { new DemoViewAngle(1, new Vector3(-10f, t, 0)) }));

    [Fact]
    public void View_Angles_Are_Sampled_At_The_Render_Clock_Not_The_Playhead()
    {
        using MemoryStream ms = RecordYawEqualsTick(400);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        int id = DemoPlayback.RemapId(1);
        pb.Seek(100 * TickDt);
        float[] stamps = HostTicks(pb, 10, 0);                  // copies at playhead ticks 100..109

        // The drawn body is a snapshot or two behind the newest: the angles at that stamp are that copy's.
        Assert.True(pb.TryGetViewAngles(id, stamps[3], out Vector3 a));
        Assert.Equal(103f, a.Y, 2);
        Assert.Equal(-10f, a.X, 2);
        // Between two stamps: blended, like the body.
        Assert.True(pb.TryGetViewAngles(id, (stamps[3] + stamps[4]) * 0.5f, out Vector3 half));
        Assert.Equal(103.5f, half.Y, 1);
        // The playhead overload answers at the newest instant: what the render clock must NOT get.
        Assert.True(pb.TryGetViewAngles(id, out Vector3 head));
        Assert.Equal(109f, head.Y, 2);
        // Clamped at both ends of the history.
        Assert.True(pb.TryGetViewAngles(id, stamps[9] + 1f, out Vector3 late));
        Assert.Equal(109f, late.Y, 2);
        Assert.True(pb.TryGetViewAngles(id, stamps[0] - 1f, out Vector3 early));
        Assert.Equal(100f, early.Y, 2);
        Assert.False(pb.TryGetViewAngles(DemoPlayback.RemapId(2), stamps[3], out _)); // never recorded
    }

    [Fact]
    public void View_Angles_At_Speed_Follow_The_Stamps_And_Snap_Across_A_Seek()
    {
        using MemoryStream ms = RecordYawEqualsTick(400);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        int id = DemoPlayback.RemapId(1);
        pb.Seek(100 * TickDt);
        pb.Speed = 4f;
        float[] stamps = HostTicks(pb, 6, 0, ticksPerCopy: 1.0);  // Advance(dt) at 4× = 4 recorded ticks per copy
        Assert.True(pb.TryGetViewAngles(id, stamps[2], out Vector3 a));
        Assert.Equal(108f, a.Y, 1);                               // not the playhead's 120

        // A seek: the next copy is a cut. A render time before it keeps the old instant (the client still draws the
        // old body there) and does not blend toward the new one.
        pb.Speed = 1f;
        pb.Seek(170 * TickDt);                                  // yaw stays below the ±180 wrap
        var scratch = new Dictionary<int, NetEntityState>();
        float cutStamp = stamps[5] + TickDt;
        pb.CopyEntities(scratch, cutStamp);
        Assert.True(pb.TryGetViewAngles(id, (stamps[5] + cutStamp) * 0.5f, out Vector3 before));
        Assert.Equal(120f, before.Y, 1);
        Assert.True(pb.TryGetViewAngles(id, cutStamp, out Vector3 after));
        Assert.Equal(170f, after.Y, 1);
    }

    [Fact]
    public void View_Angles_Without_A_Snapshot_History_Answer_At_The_Playhead()
    {
        using MemoryStream ms = RecordYawEqualsTick(200);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Seek(50 * TickDt);
        Assert.True(pb.TryGetViewAngles(DemoPlayback.RemapId(1), 12345f, out Vector3 a));
        Assert.Equal(50f, a.Y, 2);
    }

    // =====================================================================================
    //  Loop keepalive clock
    // =====================================================================================

    [Fact]
    public void Loop_Keepalive_Clock_Follows_The_Playhead_And_Lapses_At_The_End()
    {
        using MemoryStream ms = Record(100);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal(1f, pb.LoopKeepaliveScale);
        pb.Speed = 2f;
        Assert.Equal(2f, pb.LoopKeepaliveScale);
        pb.Paused = true;
        Assert.Equal(0f, pb.LoopKeepaliveScale);                  // a paused frame after a seek stays audible
        Assert.True(pb.MatchClockFrozen);
        pb.SetSpeed(-1f);
        Assert.Equal(0f, pb.LoopKeepaliveScale);                  // rewind: its own markers manage the loops
        pb.SetSpeed(1f);
        Assert.False(pb.MatchClockFrozen);
        pb.Advance(10.0);
        Assert.True(pb.EndReached);
        Assert.Equal(1f, pb.LoopKeepaliveScale);                  // no keepalive will ever come: lapse as live
        Assert.True(pb.MatchClockFrozen);
    }

    // =====================================================================================
    //  MatchState layout, rebase and the replay send gate
    // =====================================================================================

    [Fact]
    public void Match_State_Wire_Round_Trips_With_Game_Start_At_The_Patched_Offset()
    {
        byte[] packet = MatchStatePacket(12.5f, warmup: true);
        Assert.Equal(12.5f, BitConverter.ToSingle(packet, MatchStateWire.GameStartPacketOffset));
        Assert.Equal(12.5f, DemoStateIndex.MatchStateGameStart(packet));

        byte[] rebased = DemoStateIndex.RebaseMatchState(packet, 100.0)!;
        var r = new BitReader(rebased);
        Assert.Equal(DemoStateIndex.ControlMatchState, r.ReadByte());
        Assert.True(MatchStateWire.TryRead(ref r, out MatchStateWire m));
        Assert.Equal(0, r.Remaining);
        Assert.Equal(112.5f, m.GameStart, 3);                     // only the game start moved
        Assert.Equal(600f, m.TimeLimitSeconds);
        Assert.True(m.Warmup);
        Assert.Equal("dance", m.NextMap);
        Assert.Equal(1 << 24, m.Overtimes);
        Assert.Equal(4242, m.RandomSeed);
        Assert.True(m.HasMapStats);
        Assert.Equal(3, m.MonstersTotal);
        Assert.Equal(1, m.SecretsFound);
        Assert.True(m.HasMapWeapons);
        Assert.Equal(0x1_0000_0003UL, m.MapWeaponBits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Match_State_Wire_Tells_Whether_The_Countdown_Holds_The_Players(bool moves)
    {
        var w = new BitWriter();
        new MatchStateWire { GameStart = 30f, TimeScale = 0.5f, HasTimeScale = true, MovesBeforeStart = moves }.Write(w);
        byte[] body = w.WrittenSpan.ToArray();

        var r = new BitReader(body);
        Assert.True(MatchStateWire.TryRead(ref r, out MatchStateWire m));
        Assert.Equal(moves, m.MovesBeforeStart);
        Assert.Equal(0.5f, m.TimeScale);
        Assert.Equal(0, r.Remaining);

        // A server from before the flag existed holds the players in every countdown.
        var older = new BitReader(body.AsSpan(0, body.Length - 1));
        Assert.True(MatchStateWire.TryRead(ref older, out m));
        Assert.False(m.MovesBeforeStart);
        Assert.Equal(0.5f, m.TimeScale);
    }

    [Fact]
    public void Match_State_Wire_Reads_An_Older_Packet_Without_The_Suffix_And_Refuses_A_Truncated_One()
    {
        byte[] full = MatchStatePacket(5f);
        int suffix = 4 * 4 + 2 * 4 + 4 + 1;
        var r = new BitReader(full.AsSpan(1, full.Length - 1 - suffix));
        Assert.True(MatchStateWire.TryRead(ref r, out MatchStateWire old));
        Assert.False(old.HasMapStats);
        Assert.False(old.HasMapWeapons);
        Assert.False(old.HasTimeScale);
        Assert.False(old.MovesBeforeStart);

        var cut = new BitReader(full.AsSpan(1, 10));
        Assert.False(MatchStateWire.TryRead(ref cut, out _));
    }

    [Fact]
    public void Rebase_Refuses_Anything_That_Is_Not_A_Match_State_Packet()
    {
        byte[] packet = MatchStatePacket(12.5f);
        packet[0] = 1;                                            // some other control byte
        Assert.Null(DemoStateIndex.RebaseMatchState(packet, 5.0));
        Assert.Null(DemoStateIndex.RebaseMatchState(new byte[] { DemoStateIndex.ControlMatchState }, 5.0));
    }

    private static float SentStart(byte[]? packet) => DemoStateIndex.MatchStateGameStart(Assert.IsType<byte[]>(packet));

    [Fact]
    public void Match_Clock_Gate_Holds_A_Frozen_Timer_With_A_Few_Resends_Not_One_Per_Tick()
    {
        var gate = new ReplayMatchClockGate();
        const float elapsed = 83.97f;                              // frozen just below a whole-second boundary
        int sends = 0;
        float now = 500f;
        byte[]? first = null;
        for (int tick = 0; tick < 72 * 2; tick++, now += TickDt)
        {
            // Paused: the rebased start slides with the replay world's clock (the offset is re-derived each tick).
            byte[] rebased = DemoStateIndex.RebaseMatchState(MatchStatePacket(10f), now - elapsed - 10f)!;
            if (gate.Next(rebased, now, frozen: true) is { } sent)
            {
                sends++;
                first ??= sent;
                float viewerElapsed = now - DemoStateIndex.MatchStateGameStart(sent);
                Assert.Equal(83.5f, viewerElapsed, 2);             // mid-second: the display reads 83 for 0.4 s+
            }
        }
        Assert.InRange(sends, 4, 6);                               // 2 s at one resend per 0.4 s (not ~36)
        Assert.NotNull(first);
    }

    [Fact]
    public void Match_Clock_Gate_While_Running_Sends_Changes_Jumps_And_A_Heartbeat()
    {
        var gate = new ReplayMatchClockGate();
        byte[] a = MatchStatePacket(20f);
        Assert.Equal(20f, SentStart(gate.Next(a, 100f, frozen: false)));     // first: at once, true start
        Assert.Null(gate.Next(a, 100.5f, frozen: false));                    // nothing changed
        Assert.Null(gate.Next(MatchStatePacket(20.01f), 100.6f, false));     // a 1× sub-tick jitter: ignored
        Assert.NotNull(gate.Next(MatchStatePacket(20f, warmup: true), 100.7f, false)); // the rest changed: at once
        Assert.NotNull(gate.Next(MatchStatePacket(25f, warmup: true), 100.71f, false)); // a seek (≥ 1 s): at once

        // Slow motion: the start drifts steadily; resends are rate-limited to one per 0.25 s.
        int sends = 0;
        float now = 101f, start = 25f;
        for (int tick = 0; tick < 72; tick++, now += TickDt, start += TickDt * 0.5f)
            if (gate.Next(MatchStatePacket(start, warmup: true), now, false) is not null)
                sends++;
        Assert.InRange(sends, 3, 5);

        // Heartbeat for late joiners.
        Assert.NotNull(gate.Next(MatchStatePacket(start, warmup: true), now + 1.1f, false));

        // Leaving a pause resends at once (the frozen value was biased).
        Assert.NotNull(gate.Next(MatchStatePacket(start, warmup: true), now + 1.2f, frozen: true));
        Assert.NotNull(gate.Next(MatchStatePacket(start, warmup: true), now + 1.21f, frozen: false));
    }

    // =====================================================================================
    //  RadarLinks layout
    // =====================================================================================

    [Fact]
    public void Radar_Links_Header_Is_What_The_Recording_Slices_Off()
    {
        byte[] body = { 1, 0, 0, 128, 63, 0, 0, 0, 64, 5, 0, 0, 64, 64, 0, 0, 128, 64, 14 };
        var w = new BitWriter();
        DemoStateIndex.WriteRadarLinksHeader(w, DemoStateIndex.ControlRadarLinks, 77u);
        Assert.Equal(DemoStateIndex.RadarLinksHeaderBytes, w.WrittenSpan.Length);
        w.WriteBytes(body);
        byte[] live = w.ToArray();

        Assert.Equal(body, DemoStateIndex.RadarLinksBody(live).ToArray());
        Assert.Equal(live, DemoStateIndex.EncodeRadarLinks(body, 77u));
        var r = new BitReader(DemoStateIndex.EncodeRadarLinks(body, 78u));
        r.ReadByte();
        Assert.Equal(78u, unchecked((uint)r.ReadLong()));
        Assert.Equal(1, r.ReadByte());                             // the graph's link count follows the header
        Assert.True(DemoStateIndex.RadarLinksBody(new byte[3]).IsEmpty);
    }

    // =====================================================================================
    //  Untrusted recorded state blocks
    // =====================================================================================

    private static byte[] ScoreInfo()
    {
        var w = new BitWriter();
        ScoreInfoBlock.Serialize(w);
        return w.ToArray();
    }

    [Fact]
    public void State_Blocks_Are_Checked_Against_Their_Exact_Structure()
    {
        byte[] board = Scoreboard(3, 4);
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.Scoreboard, board));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.Scoreboard, board.Append((byte)0).ToArray()));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.Scoreboard, board[..^1]));

        byte[] info = ScoreInfo();
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.ScoreInfo, info));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.ScoreInfo, info.Append((byte)7).ToArray()));

        byte[] clock = MatchStatePacket(1f);
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.MatchState, clock));
        byte[] smuggled = (byte[])clock.Clone();
        smuggled[0] = 1;                                           // a handshake / map-transition byte instead
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.MatchState, smuggled));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.MatchState, clock.Append((byte)0).ToArray()));

        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.RadarLinks, new byte[] { 0 }));
        byte[] oneLink = new byte[1 + 18];
        oneLink[0] = 1;
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.RadarLinks, oneLink));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.RadarLinks, oneLink.Append((byte)0).ToArray()));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.RadarLinks, Array.Empty<byte>()));
        Assert.False(DemoStateIndex.IsWellFormed((DemoStateChannel)200, new byte[] { 0 }));
    }

    [Fact]
    public void Playback_Drops_A_Malformed_Block_And_Keeps_The_Previous_One()
    {
        byte[] good = Scoreboard(1, 2);
        byte[] bad = good.Append((byte)0xEE).ToArray();
        byte[] smuggled = MatchStatePacket(3f);
        smuggled[0] = 1;
        using MemoryStream ms = Record(60, (t, rec) =>
        {
            rec.RecordState(DemoStateChannel.Scoreboard, t < 20 ? good : bad);
            rec.RecordState(DemoStateChannel.MatchState, smuggled);
        }, keyframeInterval: 10f);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var logged = new List<string>();
        pb.Log = logged.Add;

        pb.Advance(40 * TickDt);
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out byte[] block, out _));
        Assert.Equal(RemappedCopy(good), block);
        Assert.False(pb.TryGetState(DemoStateChannel.MatchState, out _, out _));
        Assert.Null(pb.RebasedMatchState());                       // nothing reaches the viewers
    }

    // =====================================================================================
    //  Trailer section cap
    // =====================================================================================

    /// <summary>A stream that claims to be <paramref name="extra"/> bytes longer than its content (a multi-GB file,
    /// without writing one); reads past the content return nothing.</summary>
    private sealed class PaddedStream(Stream inner, long extra) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length + extra;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= inner.Length)
                return 0;
            inner.Position = Position;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, inner.Length - Position));
            Position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin)
            => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void A_Section_Longer_Than_The_Cap_Is_Skipped_Not_Allocated()
    {
        using MemoryStream ms = Record(20, (t, rec) =>
        {
            if (t == 5) rec.AddMarker(DemoMarkerKind.RoundStart, "Round 1", -1);
        });
        byte[] bytes = ms.ToArray();
        int at = IndexOf(bytes, BitConverter.GetBytes(DemoFormat.TrailerMagic));
        var extended = new List<byte>(bytes);
        extended[at + 4] = 4;                                       // one more section: a 2.25 GB "loop index"
        extended.AddRange(BitConverter.GetBytes((ushort)2));
        extended.AddRange(BitConverter.GetBytes(0x90000000u));
        using var padded = new PaddedStream(new MemoryStream(extended.ToArray()), 3L << 30);

        using var r = new DemoFormat.Reader(padded);                // used to throw ArgumentOutOfRangeException
        Assert.Single(r.Markers);
        Assert.NotNull(r.Assets);
        Assert.True(r.DurationSeconds > 0f);
    }

    // =====================================================================================
    //  Map-hash cache key (VFS content stamp)
    // =====================================================================================

    [Fact]
    public void Content_Stamp_Identifies_The_Bytes_Without_Reading_Them()
    {
        string dir = Path.Combine(Path.GetTempPath(), "va-stamp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "maps"));
        try
        {
            string file = Path.Combine(dir, "maps", "dance.bsp");
            File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
            using (var vfs = new VirtualFileSystem())
            {
                Assert.True(vfs.Mount(dir));
                string? a = vfs.TryGetContentStamp("maps/dance.bsp");
                Assert.NotNull(a);
                Assert.Equal(a, vfs.TryGetContentStamp("maps/DANCE.bsp"));
                Assert.Null(vfs.TryGetContentStamp("maps/missing.bsp"));

                File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4 });  // an editor save: a different stamp
                Assert.NotEqual(a, vfs.TryGetContentStamp("maps/dance.bsp"));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // =====================================================================================
    //  Chat line store
    // =====================================================================================

    [Fact]
    public void Chat_Log_Orders_Backdated_Lines_And_Clears_Only_Recorded_Ones()
    {
        var log = new ChatLineLog(capacity: 4);
        log.Advance(100.0);
        log.Add("own line", 0.0, recorded: false);                 // said in the replay session, at 100
        // A seek's rebuild, oldest first, backdated: goes in BEFORE the newer own line.
        log.Add("rec 20s ago", 20.0, recorded: true);
        log.Add("rec 2s ago", 2.0, recorded: true);
        Assert.Equal(new[] { "rec 20s ago", "rec 2s ago", "own line" }, Enumerable.Range(0, log.Count).Select(i => log[i].Text));
        Assert.Equal(80.0, log[0].Time, 6);

        Assert.True(log.ExpireBefore(85.0));                       // expiry drops the contiguous (oldest) head
        Assert.Equal(2, log.Count);

        Assert.True(log.ClearRecorded());                          // the next seek: only the recorded chat goes
        Assert.Equal("own line", Assert.Single(Enumerable.Range(0, log.Count).Select(i => log[i].Text)));
        Assert.False(log.ClearRecorded());

        for (int i = 0; i < 6; i++)
            log.Add($"l{i}", double.NaN, recorded: false);         // a non-finite age is "now"
        Assert.True(log.Trim());
        Assert.Equal(4, log.Count);
        Assert.Equal("l5", log[3].Text);
    }

    // =====================================================================================
    //  Asset manifest model scan
    // =====================================================================================

    [Fact]
    public void Asset_Manifest_Sees_A_Model_Change_And_New_Entities()
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), 1f, leaveOpen: true);
        for (int t = 0; t < 30; t++)
        {
            Dictionary<int, NetEntityState> scene = Scene(t);
            if (t >= 10)
            {
                NetEntityState p = scene[1];
                p.Model = "models/player/" + "gak.iqm";             // a new string instance with new text
                scene[1] = p;
            }
            if (t >= 20)
                scene[3] = Player(3, Vector3.Zero) with { Model = "models/rocket.md3" };
            rec.RecordTick(TimeOf(t), scene);
        }
        rec.Stop();
        ms.Position = 0;
        using var r = new DemoFormat.Reader(ms);
        DemoAssetManifest assets = Assert.IsType<DemoAssetManifest>(r.Assets);
        Assert.Equal(new[] { "models/player/erebus.iqm", "models/player/gak.iqm", "models/rocket.md3" }, assets.Models);
    }
}
