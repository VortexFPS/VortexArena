using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Tests the demo record/replay spine (T62/T63, planning/specs/demo-replay-and-spectator.md §5/§12): the
/// <c>.xgd</c> container round-trip (record a synthetic entity-set sequence → write → read → the playback
/// reproduces the original sets exactly, across keyframe and delta boundaries), the seek contract (nearest
/// preceding keyframe + re-simulate forward yields the same state forward play reaches, entities flagged
/// Teleported across the discontinuity), the two-clock time controls (pause/speed clamp), event windowing
/// (forward emission only; a seek skips crossed events), the crash-truncation recovery (index rebuilt by
/// scanning), and the replay id remap that keeps recorded ids off the live viewers' id space.
/// </summary>
public class DemoFormatTests
{
    private const float TickRate = 72f;
    private const float TickDt = 1f / TickRate;

    private static NetEntityState Player(int id, Vector3 origin, int health = 100) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin,
        Velocity = new Vector3(100, 0, 0), Health = health, Model = "models/player/erebus.iqm",
    };

    private static DemoHeaderInfo Header() => new()
    {
        BuildParity = 0xC0FFEE,
        TickRate = TickRate,
        MapName = "catharsis",
        Gametype = "dm",
    };

    /// <summary>Record <paramref name="seconds"/> of a deterministic two-player scene at 72 Hz into a stream;
    /// entity 2 despawns halfway through and a third spawns. Returns the expected set at every recorded tick.</summary>
    private static List<Dictionary<int, NetEntityState>> RecordScene(Stream stream, float seconds,
        float keyframeInterval = 1f, bool finalize = true)
    {
        var expected = new List<Dictionary<int, NetEntityState>>();
        var rec = new DemoRecorder(stream, Header(), keyframeInterval, leaveOpen: true);
        int ticks = (int)(seconds * TickRate);
        for (int t = 0; t < ticks; t++)
        {
            float time = 10f + t * TickDt; // demos never start at time 0 in a real match
            var set = new Dictionary<int, NetEntityState>
            {
                [1] = Player(1, new Vector3(t * 4f, 0, 16)),
            };
            if (t < ticks / 2)
                set[2] = Player(2, new Vector3(0, t * 2f, 16), health: 100 - t % 50);
            else
                set[16384 + 7] = new NetEntityState { EntNum = 16384 + 7, Kind = NetEntityKind.Projectile, Origin = new Vector3(t, t, t) };
            rec.RecordTick(time, set);
            expected.Add(set);
        }
        if (finalize)
            rec.Stop();
        return expected;
    }

    private static void AssertSetsEqual(Dictionary<int, NetEntityState> want, IReadOnlyDictionary<int, NetEntityState> got, int remapOffset = 0)
    {
        Assert.Equal(want.Count, got.Count);
        foreach (KeyValuePair<int, NetEntityState> kv in want)
        {
            int id = kv.Key < DemoFormat.LiveEntityIdBase ? kv.Key + remapOffset : kv.Key;
            Assert.True(got.ContainsKey(id), $"entity {id} missing");
            NetEntityState g = got[id];
            // strip the flags playback may add (Teleported-on-seek) before the field comparison
            g.Flags &= ~NetEntityFlags.Teleported;
            g.EntNum = kv.Value.EntNum;
            g.Owner = kv.Value.Owner;
            Assert.Equal(EntityField.None, NetEntityState.Diff(kv.Value, g));
        }
    }

    private static Dictionary<int, NetEntityState> Sample(DemoPlayback pb)
    {
        var into = new Dictionary<int, NetEntityState>();
        pb.CopyEntities(into, replayServerTime: 0f);
        return into;
    }

    [Fact]
    public void RoundTrip_Reproduces_Every_Tick_Exactly()
    {
        using var ms = new MemoryStream();
        List<Dictionary<int, NetEntityState>> expected = RecordScene(ms, seconds: 3f);

        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal("catharsis", pb.Header.MapName);
        Assert.Equal(0xC0FFEEu, pb.Header.BuildParity);

        // step the playhead one tick at a time; every reconstructed set must match the recorded one, including
        // across the keyframe boundaries (keyframeInterval 1 s → a keyframe every 72 ticks) and the despawn.
        AssertSetsEqual(expected[0], Sample(pb), DemoFormat.ReplayPlayerIdOffset);
        for (int t = 1; t < expected.Count; t++)
        {
            pb.Advance(TickDt);
            AssertSetsEqual(expected[t], Sample(pb), DemoFormat.ReplayPlayerIdOffset);
        }
    }

    [Fact]
    public void Seek_Matches_Forward_Play_And_Flags_Teleported()
    {
        using var ms = new MemoryStream();
        List<Dictionary<int, NetEntityState>> expected = RecordScene(ms, seconds: 4f);

        // An arbitrary mid-demo target that lies on a recorded tick (2.5 s × 72 = tick 180), reached three ways:
        // an instant seek, forward play in render-sized steps, and one big Advance. All three must show the
        // recorded tick-180 set exactly ([T76]: this test used to build `expected` and never look at it).
        const double target = 2.5;
        const int targetTick = 180;

        ms.Position = 0;
        using var seeker = new DemoPlayback(ms, leaveOpen: true);
        Assert.True(seeker.Seek(target));
        Dictionary<int, NetEntityState> seeked = Sample(seeker);
        AssertSetsEqual(expected[targetTick], seeked, DemoFormat.ReplayPlayerIdOffset);
        // every entity in the first post-seek sample snaps (Teleported) instead of lerping the jump
        foreach (NetEntityState s in seeked.Values)
            Assert.True((s.Flags & NetEntityFlags.Teleported) != 0, "post-seek entity not flagged Teleported");
        // the flag is one-shot: the next sample interpolates normally again
        foreach (NetEntityState s in Sample(seeker).Values)
            Assert.True((s.Flags & NetEntityFlags.Teleported) == 0);

        ms.Position = 0;
        using var stepped = new DemoPlayback(ms, leaveOpen: true);
        for (int i = 0; i < 250; i++)
            stepped.Advance(0.01); // 100 fps render deltas
        AssertSetsEqual(expected[targetTick], Sample(stepped), DemoFormat.ReplayPlayerIdOffset);

        ms.Position = 0;
        using var jumped = new DemoPlayback(ms, leaveOpen: true);
        jumped.Advance(target);
        AssertSetsEqual(expected[targetTick], Sample(jumped), DemoFormat.ReplayPlayerIdOffset);
    }

    [Fact]
    public void Pause_Freezes_The_Playhead_And_Speed_Scales_It()
    {
        using var ms = new MemoryStream();
        RecordScene(ms, seconds: 3f);
        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        pb.Paused = true;
        pb.Advance(1f);
        Assert.Equal(0f, pb.PlayheadSeconds);

        pb.Paused = false;
        pb.Speed = 2f;
        pb.Advance(0.5f);
        Assert.Equal(1f, pb.PlayheadSeconds, 3);

        pb.Speed = 0.25f;
        pb.Advance(1f);
        Assert.Equal(1.25f, pb.PlayheadSeconds, 3);

        // clamp: the T63 speed range is 0.25×–4× (a 0/negative factor is pause's job, not speed's)
        pb.Speed = 0.01f;
        Assert.Equal(DemoPlayback.MinSpeed, pb.Speed);
        pb.Speed = 100f;
        Assert.Equal(DemoPlayback.MaxSpeed, pb.Speed);

        // the playhead clamps at the end and reports it
        pb.Speed = 4f;
        pb.Advance(100f);
        Assert.Equal(pb.DurationSeconds, pb.PlayheadSeconds, 3);
        Assert.True(pb.EndReached);
    }

    [Fact]
    public void Events_Emit_Forward_Only_And_Seek_Skips_Them()
    {
        using var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), keyframeIntervalSeconds: 1f, leaveOpen: true);
        byte[] packetA = { 9, 1, 2, 3 };
        byte[] packetB = { 9, 4, 5, 6 };
        for (int t = 0; t < 144; t++) // 2 s
        {
            rec.RecordTick(10f + t * TickDt, new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t, 0, 0)) });
            if (t == 36) rec.RecordEventPacket(packetA, reliable: false);
            if (t == 100) rec.RecordEventPacket(packetB, reliable: true);
        }
        rec.Stop();

        ms.Position = 0;
        // Recorded-event windowing only; the [T76] discontinuity markers a seek also queues are covered in
        // ReplayTimelineTests.
        using var pb = new DemoPlayback(ms, leaveOpen: true) { DiscontinuityMarkers = false };

        // crossing the first event's timestamp emits exactly it, on the channel it was recorded from
        pb.Advance(0.75f);
        Assert.Single(pb.PendingEvents);
        Assert.Equal(packetA, pb.PendingEvents[0].Data);
        Assert.False(pb.PendingEvents[0].Reliable);
        pb.ClearPendingEvents();

        // a seek across the second event does NOT re-fire it (events belong to skipped-over time)…
        pb.Seek(1.9f);
        Assert.Empty(pb.PendingEvents);

        // …and seeking back then playing forward emits it again when genuinely crossed
        pb.Seek(1.2f);
        pb.Advance(0.5f);
        Assert.Single(pb.PendingEvents);
        Assert.Equal(packetB, pb.PendingEvents[0].Data);
        Assert.True(pb.PendingEvents[0].Reliable);
    }

    [Fact]
    public void Truncated_File_Without_Index_Still_Plays_And_Seeks()
    {
        using var ms = new MemoryStream();
        RecordScene(ms, seconds: 2f, finalize: false); // crash: no Stop() → no index, header duration 0

        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.True(pb.DurationSeconds > 1.9f, $"scan-derived duration wrong: {pb.DurationSeconds}");

        pb.Seek(1.5f);
        Dictionary<int, NetEntityState> set = Sample(pb);
        Assert.NotEmpty(set);
    }

    [Theory]
    [InlineData(-1)] // the final keyframe itself is incomplete
    [InlineData(1)]  // partial magic
    [InlineData(8)]  // count but no entries
    [InlineData(15)] // first entry cut
    [InlineData(39)] // last entry cut
    public void Patched_File_Cut_During_Finish_Seeks_Only_Through_Complete_Frames(int cut)
    {
        using var ms = new MemoryStream();
        long index;
        var first = new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.Zero) };
        var middle = new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.UnitX) };
        using (var writer = new DemoFormat.Writer(ms, Header(), leaveOpen: true))
        {
            writer.WriteKeyframe(0, 10, first);
            writer.WriteSnapshotDelta(72, 11, middle, first);
            writer.WriteKeyframe(144, 12, first);
            index = ms.Position;
        }
        ms.SetLength(index + cut);
        BinaryPrimitives.WriteSingleLittleEndian(ms.GetBuffer().AsSpan(22), 999f); // stale header patch
        ms.Position = 0;
        using var reader = new DemoFormat.Reader(ms, leaveOpen: true);
        using var pb = new DemoPlayback(reader);
        float duration = cut < 0 ? 1f : 2f;
        Assert.Equal(duration, pb.DurationSeconds);
        Assert.Equal(duration, pb.Header.DurationSeconds);
        Assert.Equal(cut < 0 ? 1 : 2, reader.Keyframes.Count);
        Assert.True(pb.Seek(999));
        Assert.True(pb.EndReached);
        AssertSetsEqual(cut < 0 ? middle : first, Sample(pb), DemoFormat.ReplayPlayerIdOffset);
        Assert.True(pb.Seek(0));
        AssertSetsEqual(first, Sample(pb), DemoFormat.ReplayPlayerIdOffset);
    }

    [Theory]
    [InlineData(-1)] // header pointer ends inside the first keyframe
    [InlineData(0)]  // damage the starting index entry
    [InlineData(1)]  // an interior entry is checked lazily on seek
    [InlineData(2)]  // the tail anchor determines the duration
    public void Damaged_InRange_Index_Offsets_Recover_Intact_Frames(int entry)
    {
        using var ms = new MemoryStream();
        var offsets = new long[3];
        long index;
        using (var writer = new DemoFormat.Writer(ms, Header(), leaveOpen: true))
        {
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = ms.Position;
                writer.WriteKeyframe((uint)i, 10 + i, new Dictionary<int, NetEntityState>
                    { [1] = Player(1, new Vector3(i, 0, 0)) });
            }
            index = ms.Position;
        }
        int field = entry < 0 ? 26 : (int)index + 8 + 16 * entry + 8;
        BinaryPrimitives.WriteInt64LittleEndian(ms.GetBuffer().AsSpan(field), offsets[Math.Max(0, entry)] + 1);
        ms.Position = 0;
        using var pb = new DemoPlayback(ms);
        Assert.Equal(2f, pb.DurationSeconds);
        Assert.Equal(2f, pb.Header.DurationSeconds);
        for (int i = 0; i < offsets.Length; i++)
        {
            Assert.True(pb.Seek(i));
            Assert.Equal(i, Sample(pb)[DemoPlayback.RemapId(1)].Origin.X);
        }
    }

    [Fact]
    public void Failed_Seek_Preserves_The_Playable_Frame_And_Queued_Events()
    {
        using var ms = new MemoryStream();
        var first = new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.Zero) };
        var next = new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.UnitX) };
        byte[] packet = { 9, 1, 2, 3 };
        using (var writer = new DemoFormat.Writer(ms, Header(), leaveOpen: true))
        {
            writer.WriteKeyframe(0, 10, first);
            writer.WriteEventPacket(1, 11, packet, reliable: true);
            writer.WriteSnapshotDelta(2, 12, next, first);
            writer.WriteRawFrame(DemoFrameType.Keyframe, 3, 13, new byte[] { 1, 0 });
            writer.WriteKeyframe(4, 14, first);
        }
        ms.Position = 0;
        using var pb = new DemoPlayback(ms) { Interpolate = false };
        pb.Advance(1);
        Assert.False(pb.Seek(3));
        Assert.Equal(1, pb.Time);
        Assert.Equal(0, pb.DiscontinuityGeneration);
        Assert.Equal(packet, Assert.Single(pb.PendingEvents).Data);
        AssertSetsEqual(first, Sample(pb), DemoFormat.ReplayPlayerIdOffset);
        Assert.True(pb.Step(1));
        AssertSetsEqual(next, Sample(pb), DemoFormat.ReplayPlayerIdOffset);
        Assert.True(pb.Seek(4));
        Assert.True(pb.EndReached);
        AssertSetsEqual(first, Sample(pb), DemoFormat.ReplayPlayerIdOffset);
    }

    [Theory]
    [InlineData(DemoFrameType.Snapshot)]
    [InlineData(DemoFrameType.Keyframe)]
    public void OpenFile_Rejects_Unusable_First_Frame_And_Releases_The_File(DemoFrameType type)
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var writer = new DemoFormat.Writer(File.Create(path), Header()))
                writer.WriteRawFrame(type, 0, 10, new byte[] { 1, 0 }); // one entity declared, none present
            Assert.Throws<InvalidDataException>(() => DemoPlayback.OpenFile(path));
            using (var writer = new DemoFormat.Writer(File.Create(path), Header()))
                writer.WriteKeyframe(0, 10, new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.One) });
            using var playback = DemoPlayback.OpenFile(path);
            Assert.Equal(Vector3.One, Sample(playback)[DemoPlayback.RemapId(1)].Origin);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Unpatched_File_With_Index_Bytes_Does_Not_Interpret_Them_As_Frames()
    {
        using var ms = new MemoryStream();
        RecordScene(ms, 2f);
        ms.GetBuffer().AsSpan(18, 16).Clear(); // crash after writing XGDX, before the header patches
        ms.Position = 0;
        using var reader = new DemoFormat.Reader(ms, leaveOpen: true);
        Assert.Equal(143 * TickDt, reader.DurationSeconds, 4);
        long cursor = reader.FirstFrameOffset;
        int frames = 0;
        while (reader.ReadFrameAt(ref cursor, out _))
            frames++;
        Assert.Equal(144, frames);
    }

    [Fact]
    public void Replay_Ids_Never_Collide_With_Live_Viewer_Ids()
    {
        // recorded player ids (small) land in [offset, entity-base); recorded world entities stay put
        Assert.Equal(DemoFormat.ReplayPlayerIdOffset + 1, DemoPlayback.RemapId(1));
        Assert.Equal(DemoFormat.ReplayPlayerIdOffset + 100, DemoPlayback.RemapId(100));
        Assert.True(DemoPlayback.RemapId(8191) < DemoFormat.LiveEntityIdBase + 8192);
        Assert.Equal(DemoFormat.LiveEntityIdBase + 7, DemoPlayback.RemapId(DemoFormat.LiveEntityIdBase + 7));
    }

    [Fact]
    public void Repeated_Recordings_Preserve_Finished_And_Open_Files()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("va-demos-");
        try
        {
            string path = Path.Combine(dir.FullName, "catharsis_dm_1.xgd");
            var entities = new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.Zero) };
            using (var first = DemoRecorder.CreateFile(path, Header()))
                first.RecordTick(1f, entities);

            string secondPath, thirdPath;
            using (var second = DemoRecorder.CreateFile(path, Header()))
            using (var third = DemoRecorder.CreateFile(path, Header()))
            {
                secondPath = second.Path;
                thirdPath = third.Path;
                second.RecordTick(2f, entities);
                third.RecordTick(3f, entities);
            }

            foreach ((string file, float time) in new[] { (path, 1f), (secondPath, 2f), (thirdPath, 3f) })
            {
                using var reader = new DemoFormat.Reader(File.OpenRead(file));
                Assert.Equal(time, reader.FirstServerTime);
                Assert.Equal("catharsis", reader.Header.MapName);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Configured_Tick_Period_Drives_The_Index_And_Keyframe_Cadence()
    {
        var timing = DemoRecordingTiming.FromTicks(1f / 64f, intervalTicks: 144f);
        var header = Header();
        header.TickRate = timing.TickRate;
        using var ms = new MemoryStream();
        using (var rec = new DemoRecorder(ms, header, timing.KeyframeIntervalSeconds, leaveOpen: true))
        {
            var entities = new Dictionary<int, NetEntityState> { [1] = Player(1, Vector3.Zero) };
            rec.RecordTick(1f, entities);
            rec.RecordTick(1f + 143f / 64f, entities);
            rec.RecordTick(1f + 144f / 64f, entities);
        }

        ms.Position = 0;
        using var reader = new DemoFormat.Reader(ms);
        Assert.Equal(64f, reader.Header.TickRate);
        Assert.Equal(2.25f, reader.Header.KeyframeIntervalSeconds);
        Assert.Collection(reader.Keyframes,
            first => Assert.Equal(64u, first.Tick),
            second => Assert.Equal(208u, second.Tick));
    }

    [Fact]
    public void Roster_CatchesUp_MidRecording_Joins_Deduplicated()
    {
        // The header roster snapshot at record start misses late joiners (sv_autodemo starts recording at
        // match start, before the bots connect) — AddRosterEntry accumulates them and Finish serializes the
        // FINAL roster in the trailer, which the reader prefers over the header roster.
        var header = Header();
        header.Roster.Add(new DemoRosterEntry(3, "Early", 5, "models/player/erebus.iqm", 5));

        using var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, leaveOpen: true);
        rec.RecordTick(1f, new Dictionary<int, NetEntityState> { [3] = Player(3, Vector3.Zero) });
        rec.AddRosterEntry(new DemoRosterEntry(4, "LateBot", 14, "models/player/gak.iqm", 14));
        rec.AddRosterEntry(new DemoRosterEntry(3, "Early-again", 5, "models/player/erebus.iqm", 5)); // dupe id — ignored
        rec.AddRosterEntry(new DemoRosterEntry(5, "LaterBot", 14, "models/player/nyx.iqm", 14));
        rec.Stop();

        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal(3, pb.Header.Roster.Count);
        Assert.Equal("Early", pb.Header.Roster[0].Name);   // dedupe kept the original entry for id 3
        Assert.Equal(4, pb.Header.Roster[1].NetId);
        Assert.Equal("LateBot", pb.Header.Roster[1].Name);
        Assert.Equal("LaterBot", pb.Header.Roster[2].Name);
    }

    [Fact]
    public void Roster_Truncated_File_Falls_Back_To_Header_Roster()
    {
        // A crash before Finish loses the trailer (index + final roster) — the reader rebuilds the index by
        // scanning and the record-start header roster stands, exactly like the index fallback.
        var header = Header();
        header.Roster.Add(new DemoRosterEntry(3, "Early", 5, "models/player/erebus.iqm", 5));

        using var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, leaveOpen: true);
        rec.RecordTick(1f, new Dictionary<int, NetEntityState> { [3] = Player(3, Vector3.Zero) });
        rec.RecordTick(1f + TickDt, new Dictionary<int, NetEntityState> { [3] = Player(3, new Vector3(4, 0, 0)) });
        rec.AddRosterEntry(new DemoRosterEntry(4, "LateBot", 14, "models/player/gak.iqm", 14));
        byte[] truncated = ms.ToArray(); // snapshot BEFORE Stop — no trailer written
        rec.Stop();

        using var cut = new MemoryStream(truncated);
        using var pb = new DemoPlayback(cut, leaveOpen: true);
        Assert.Single(pb.Header.Roster);                    // the late join is lost with the trailer
        Assert.Equal("Early", pb.Header.Roster[0].Name);
        Assert.True(pb.DurationSeconds > 0f);               // frames were still scanned (index rebuilt)
    }

    [Fact]
    public void Header_RoundTrips_Roster_And_Rejects_Garbage()
    {
        var header = Header();
        header.Roster.Add(new DemoRosterEntry(3, "Grunt", 5, "models/player/erebus.iqm", 5));
        header.Roster.Add(new DemoRosterEntry(4, "^1Red^7Bot", 14, "models/player/gak.iqm", 14));

        using var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header, leaveOpen: true);
        rec.RecordTick(1f, new Dictionary<int, NetEntityState> { [3] = Player(3, Vector3.Zero) });
        rec.Stop();

        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal(2, pb.Header.Roster.Count);
        Assert.Equal("Grunt", pb.Header.Roster[0].Name);
        Assert.Equal(4, pb.Header.Roster[1].NetId);
        Assert.Equal("^1Red^7Bot", pb.Header.Roster[1].Name);

        // a non-demo file is rejected with an honest error, never misread
        using var junk = new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
        Assert.Throws<InvalidDataException>(() => new DemoPlayback(junk, leaveOpen: true));
    }
}
