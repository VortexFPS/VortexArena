using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T78] Demo format v3 (planning/specs/demo-replay-and-spectator.md §5, §15 "Format v3", §17): the header additions
/// (DemoKind, recorder net id, map hash), the State and ViewAngles frames, the section trailer (markers, loop-sound
/// index, asset manifest), the v2 reader kept by owner decision, and the replay side that consumes them — the
/// scoreboard from score blocks, loops and chat rebuilt by a seek, view angles at the playhead.
/// </summary>
public partial class DemoFormatV3Tests
{
    private const float TickRate = 72f;
    private const float TickDt = 1f / TickRate;
    private const float T0 = 10f;

    private static float TimeOf(int tick) => T0 + tick * TickDt;

    private static NetEntityState Player(int id, Vector3 origin) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin, Health = 100,
        Model = "models/player/erebus.iqm",
    };

    private static DemoHeaderInfo Header() => new()
    {
        BuildParity = 0xC0FFEE,
        TickRate = TickRate,
        MapName = "catharsis",
        Gametype = "dm",
        MapHash = "ab12",
    };

    private static Dictionary<int, NetEntityState> Scene(int tick) => new()
    {
        [1] = Player(1, new Vector3(tick * 4f, 0, 16)),
        [2] = Player(2, new Vector3(0, tick * 2f, 16)),
    };

    /// <summary>Record <paramref name="ticks"/> ticks of the two-player scene; <paramref name="perTick"/> runs after
    /// each RecordTick, the way ServerNet calls the v3 taps right behind the entity frame.</summary>
    private static MemoryStream Record(int ticks, Action<int, DemoRecorder>? perTick = null, float keyframeInterval = 1f,
        DemoHeaderInfo? header = null, bool finalize = true)
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, header ?? Header(), keyframeInterval, leaveOpen: true);
        for (int t = 0; t < ticks; t++)
        {
            rec.RecordTick(TimeOf(t), Scene(t));
            perTick?.Invoke(t, rec);
        }
        if (finalize)
            rec.Stop();
        ms.Position = 0;
        return ms;
    }

    private static byte[] SoundBundle(params SoundWire[] records)
    {
        var w = new BitWriter();
        w.WriteByte(DemoEventIndex.ControlSoundBundle);
        w.WriteUShort(records.Length);
        foreach (SoundWire s in records)
            s.Write(w);
        return w.ToArray();
    }

    private static SoundWire ArcLoop(int source) => new()
    {
        Sample = "weapons/arc_loop.wav", Origin = new Vector3(1, 2, 3), Volume = 0.8f, Attenuation = 0.5f,
        Channel = 1, SourceNetId = source, Loop = true, Pitch = 1f,
    };

    private static SoundWire ArcStop(int source) => new() { Channel = 1, SourceNetId = source, Stop = true, Pitch = 1f };

    private static ReplayDiscontinuityMarker LastMarker(DemoPlayback pb)
    {
        var drained = new List<DemoEventPacket>();
        pb.DrainEvents(drained);
        DemoEventPacket packet = drained.Last(e => e.Data[0] == ReplayDiscontinuityWire.ControlReplayDiscontinuity);
        return Assert.IsType<ReplayDiscontinuityMarker>(ReplayDiscontinuityWire.Decode(packet.Data));
    }

    private static List<SoundWire> LoopRecords(ReplayDiscontinuityMarker m)
    {
        var loops = new List<SoundWire>();
        foreach (ReplayRebuildRecord r in m.Rebuild)
            DemoEventIndex.ReadSounds(r.Packet, loops);
        return loops;
    }

    // =====================================================================================
    //  Container round trip
    // =====================================================================================

    [Fact]
    public void Movie_Frames_Sharing_A_Server_Tick_Have_Distinct_Entity_And_Camera_Samples()
    {
        using MemoryStream ms = Record(72);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var entities = new Dictionary<int, NetEntityState>();
        for (int frame = 0; frame < 60; frame++)
        {
            double target = frame / 120.0;
            float stamp = (float)(Math.Floor(target * 64) / 64);
            pb.AdvanceTo(target);
            entities.Clear();
            pb.CopyEntities(entities, stamp);
            Assert.Equal(target, pb.DemoSecondsAtReplayTime(stamp), 5);
            Assert.Equal((float)(target * TickRate * 4), entities[Replay(1)].Origin.X, 2);
        }
    }

    [Fact]
    public void V3_Header_RoundTrips_Kind_Recorder_And_MapHash()
    {
        DemoHeaderInfo h = Header();
        h.Kind = DemoKind.Client;
        h.RecorderNetId = 7;
        using MemoryStream ms = Record(10, header: h);

        DemoHeaderInfo read;
        using (var reader = new DemoFormat.Reader(ms, leaveOpen: true))
            read = reader.Header;
        Assert.Equal(DemoFormat.FormatVersion, read.FormatVersion);
        Assert.Equal((ushort)3, read.FormatVersion);
        Assert.Equal(DemoKind.Client, read.Kind);
        Assert.Equal(7, read.RecorderNetId);
        Assert.Equal("ab12", read.MapHash);
        Assert.Equal("catharsis", read.MapName);
    }

    [Fact]
    public void V3_RoundTrip_Reproduces_Entities_And_Carries_The_Trailer()
    {
        using MemoryStream ms = Record(150, (t, rec) =>
        {
            if (t == 20) rec.AddMarker(DemoMarkerKind.Kill, "A fragged B", authorNetId: 9);
            if (t == 30) rec.AddMarker(DemoMarkerKind.UserBookmark, "", authorNetId: 2);
            if (t is >= 40 and < 60) rec.RecordEventPacket(SoundBundle(ArcLoop(1)), reliable: false);
            if (t == 61) rec.RecordEventPacket(SoundBundle(new SoundWire
                { Sample = "misc/hit.wav", Volume = 1, Attenuation = 1, Pitch = 1f }), reliable: false);
        });

        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var into = new Dictionary<int, NetEntityState>();
        pb.Seek(100 * TickDt);
        pb.CopyEntities(into, 0f);
        Assert.Equal(new Vector3(400, 0, 16), into[DemoPlayback.RemapId(1)].Origin);

        Assert.Equal(2, pb.Markers.Count);
        DemoMarker kill = pb.Markers[0];
        Assert.Equal(DemoMarkerKind.Kill, kill.Kind);
        Assert.Equal(DemoMarkerSource.Auto, kill.Source);
        Assert.Equal(-1, kill.AuthorNetId);                         // automatic moments have no author
        Assert.Equal("A fragged B", kill.Label);
        Assert.Equal(20 * TickDt, pb.MarkerSeconds(kill), 3);
        DemoMarker mark = pb.Markers[1];
        Assert.Equal(DemoMarkerSource.User, mark.Source);
        Assert.Equal(2, mark.AuthorNetId);
        Assert.NotEqual(kill.Id, mark.Id);

        DemoAssetManifest assets = Assert.IsType<DemoAssetManifest>(pb.Assets);
        Assert.Equal("catharsis", assets.MapName);
        Assert.Equal("ab12", assets.MapHash);
        Assert.Equal(new[] { "models/player/erebus.iqm" }, assets.Models);
        Assert.Equal(new[] { "misc/hit.wav", "weapons/arc_loop.wav" }, assets.Sounds);
    }

    [Fact]
    public void Newer_And_Older_Versions_Are_Refused_Honestly()
    {
        using MemoryStream ms = Record(3);
        byte[] bytes = ms.ToArray();
        bytes[4] = 4; // formatVersion 4
        var ex = Assert.Throws<InvalidDataException>(() => new DemoFormat.Reader(new MemoryStream(bytes)));
        Assert.Contains("newer build", ex.Message);
        bytes[4] = 1;
        Assert.Throws<InvalidDataException>(() => new DemoFormat.Reader(new MemoryStream(bytes)));
    }

    [Fact]
    public void Trailer_Skips_Unknown_Sections_And_Survives_A_Torn_One()
    {
        using MemoryStream ms = Record(20, (t, rec) =>
        {
            if (t == 5) rec.AddMarker(DemoMarkerKind.RoundStart, "Round 1", -1);
        });
        byte[] bytes = ms.ToArray();
        int at = IndexOf(bytes, BitConverter.GetBytes(DemoFormat.TrailerMagic));
        Assert.True(at > 0);

        // Append an unknown section (id 99) and bump the section count: the known ones still read.
        var extended = new List<byte>(bytes);
        extended[at + 4] = 5; // [match events] four known sections now, plus this one
        extended.AddRange(BitConverter.GetBytes((ushort)99));
        extended.AddRange(BitConverter.GetBytes(3u));
        extended.AddRange(new byte[] { 1, 2, 3 });
        using (var r = new DemoFormat.Reader(new MemoryStream(extended.ToArray())))
        {
            Assert.Single(r.Markers);
            Assert.NotNull(r.LoopIndex);
            Assert.NotNull(r.Assets);
        }

        // Cut the file inside the trailer: markers and assets read, the torn last section (the match-event index since
        // 2026-12-21) is just missing — no error, and the reader then scans the frames for the events instead.
        int cut = bytes.Length - 6;
        using (var r = new DemoFormat.Reader(new MemoryStream(bytes[..cut])))
        {
            Assert.Single(r.Markers);
            Assert.NotNull(r.Assets);
            Assert.Null(r.MatchEvents);
            Assert.Empty(r.ScanMatchEvents());
            Assert.True(r.DurationSeconds > 0f);
        }
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (int i = hay.Length - needle.Length; i >= 0; i--)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        return -1;
    }

    [Fact]
    public void Crash_Truncated_V3_Has_Header_But_No_Trailer()
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), 1f, leaveOpen: true);
        for (int t = 0; t < 10; t++)
            rec.RecordTick(TimeOf(t), Scene(t));
        rec.AddMarker(DemoMarkerKind.Kill, "x", -1);
        byte[] truncated = ms.ToArray();
        rec.Stop();

        using var pb = new DemoPlayback(new MemoryStream(truncated));
        Assert.Equal("ab12", pb.Header.MapHash);   // the header part survives a crash
        Assert.Empty(pb.Markers);                    // the trailer part does not
        Assert.Null(pb.Assets);
    }

    // =====================================================================================
    //  v2 read compatibility (owner decision: v2 demos still play, with reduced features)
    // =====================================================================================

    /// <summary>A v2 file written byte for byte in the old layout (no v3 header tail, no State/ViewAngles frames, no
    /// section trailer) — independent of the v3 writer, so the compat test cannot be fooled by a shared bug.</summary>
    private static MemoryStream WriteV2Fixture(int ticks)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        void Str(BinaryWriter bw, string s) { byte[] b = Encoding.UTF8.GetBytes(s); bw.Write((ushort)b.Length); bw.Write(b); }

        w.Write(DemoFormat.Magic);
        w.Write((ushort)2);
        w.Write(0xC0FFEEu);
        w.Write(TickRate);
        w.Write(1f);          // keyframe interval
        w.Write(0u);          // frame count (patched)
        w.Write(0f);          // duration (patched)
        w.Write(0L);          // index offset (patched)
        w.Write(1234L);
        using (var blobMs = new MemoryStream())
        {
            using (var blob = new BinaryWriter(blobMs, Encoding.UTF8, leaveOpen: true))
            {
                Str(blob, "catharsis");
                Str(blob, "dm");
                blob.Write((byte)1);
                blob.Write((ushort)1); Str(blob, "Old"); blob.Write((sbyte)5); Str(blob, "models/player/erebus.iqm"); blob.Write((byte)5);
            }
            w.Write((ushort)blobMs.Length);
            w.Flush();
            blobMs.WriteTo(ms);
        }

        var keyframes = new List<(float, uint, long)>();
        Dictionary<int, NetEntityState>? prev = null;
        var payload = new BitWriter();
        for (int t = 0; t < ticks; t++)
        {
            Dictionary<int, NetEntityState> set = Scene(t);
            payload.Reset();
            byte type;
            if (t % 72 == 0) { DemoFormat.EncodeKeyframe(payload, set); type = 1; keyframes.Add((TimeOf(t), (uint)t, ms.Position)); }
            else { DemoFormat.EncodeSnapshotDelta(payload, set, prev!); type = 2; }
            w.Write(type); w.Write((uint)t); w.Write(TimeOf(t)); w.Write(payload.Length); w.Write(payload.WrittenSpan);
            if (t == 40)
            {
                byte[] ev = SoundBundle(ArcLoop(1));
                w.Write((byte)3); w.Write((uint)t); w.Write(TimeOf(t)); w.Write(ev.Length + 1); w.Write((byte)0); w.Write(ev);
            }
            prev = set;
        }
        long indexOffset = ms.Position;
        w.Write(DemoFormat.IndexMagic);
        w.Write((uint)keyframes.Count);
        foreach ((float time, uint tick, long off) in keyframes) { w.Write(time); w.Write(tick); w.Write(off); }
        w.Write((byte)1);
        w.Write((ushort)1); Str(w, "Old"); w.Write((sbyte)5); Str(w, "models/player/erebus.iqm"); w.Write((byte)5);
        w.Flush();
        ms.Position = 18; w.Write((uint)ticks + 1);
        ms.Position = 22; w.Write((ticks - 1) * TickDt);
        ms.Position = 26; w.Write(indexOffset);
        w.Flush();
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void V2_Demo_Still_Plays_With_Reduced_Features()
    {
        using MemoryStream ms = WriteV2Fixture(200);
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        Assert.Equal((ushort)2, pb.Header.FormatVersion);
        Assert.Equal(DemoKind.Server, pb.Header.Kind);
        Assert.Equal(-1, pb.Header.RecorderNetId);
        Assert.Equal("", pb.Header.MapHash);
        Assert.Equal("Old", Assert.Single(pb.Header.Roster).Name);

        // Entities replay exactly, across keyframes.
        var into = new Dictionary<int, NetEntityState>();
        Assert.True(pb.Seek(150 * TickDt));
        pb.CopyEntities(into, 0f);
        Assert.Equal(new Vector3(600, 0, 16), into[DemoPlayback.RemapId(1)].Origin);
        Assert.Equal(new Vector3(0, 300, 16), into[DemoPlayback.RemapId(2)].Origin);

        // Reduced: no markers, no manifest, no scoreboard, no view angles, no loop index...
        Assert.Empty(pb.Markers);
        Assert.Null(pb.Assets);
        Assert.False(pb.TryGetState(DemoStateChannel.Scoreboard, out _, out _));
        Assert.Null(pb.RebasedMatchState());
        Assert.False(pb.TryGetViewAngles(DemoPlayback.RemapId(1), out _));
    }

    [Fact]
    public void V2_Demo_Rebuilds_Loops_From_The_Keepalive_Window()
    {
        // ...but a seek still restarts a loop recorded in the last keepalive window: the fallback folds it.
        using MemoryStream ms = WriteV2Fixture(200);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Seek(40 * TickDt + 0.2);
        SoundWire loop = Assert.Single(LoopRecords(LastMarker(pb)));
        Assert.Equal(DemoPlayback.RemapId(1), loop.SourceNetId);

        pb.Seek(40 * TickDt + 0.7); // past the lapse: the viewer had already auto-stopped it
        Assert.Empty(LoopRecords(LastMarker(pb)));
    }

    // =====================================================================================
    //  Loop-sound index
    // =====================================================================================

    [Fact]
    public void Loop_Index_Builds_Intervals_From_Keepalives_Stops_And_Replacements()
    {
        var idx = new DemoLoopIndex();
        for (int t = 0; t < 10; t++)
            idx.Observe(t * 0.1f, ArcLoop(1));              // keepalive every 0.1 s
        idx.Observe(1.0f, ArcStop(1));                       // explicit stop
        idx.Observe(2.0f, ArcLoop(2));
        idx.Expire(3.0f);                                    // lapsed: ends at last keepalive + 0.5
        idx.Observe(4.0f, ArcLoop(3));
        idx.Observe(4.1f, ArcLoop(3) with { Sample = "vehicles/engine.wav" }); // replaced on the same key
        idx.Close();

        var active = new List<DemoLoopInterval>();
        idx.ActiveAt(0.5, active);
        Assert.Equal(1, Assert.Single(active).SourceNetId);
        idx.ActiveAt(1.05, active);
        Assert.Empty(active);
        idx.ActiveAt(2.4, active);
        Assert.Equal(2, Assert.Single(active).SourceNetId);
        idx.ActiveAt(2.6, active);
        Assert.Empty(active);
        idx.ActiveAt(4.2, active);
        Assert.Equal("vehicles/engine.wav", Assert.Single(active).Sample);
    }

    [Fact]
    public void Loop_Index_On_Seek_Restarts_Exactly_The_Active_Loops()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t is >= 50 and < 100) rec.RecordEventPacket(SoundBundle(ArcLoop(1)), reliable: false);
            if (t == 100) rec.RecordEventPacket(SoundBundle(ArcStop(1)), reliable: false);
            if (t >= 150) rec.RecordEventPacket(SoundBundle(ArcLoop(2)), reliable: false);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.NotNull(new DemoFormat.Reader(new MemoryStream(ms.ToArray())).LoopIndex);

        pb.Seek(75 * TickDt);
        SoundWire one = Assert.Single(LoopRecords(LastMarker(pb)));
        Assert.Equal(DemoPlayback.RemapId(1), one.SourceNetId);     // in the replay id space, like the snapshot
        Assert.True(one.Loop);
        Assert.Equal("weapons/arc_loop.wav", one.Sample);
        Assert.Equal(0.8f, one.Volume);

        pb.Seek(120 * TickDt);                                       // after the stop: silence
        Assert.Empty(LoopRecords(LastMarker(pb)));

        pb.Seek(299 * TickDt);                                       // still looping at the end of the recording
        Assert.Equal(DemoPlayback.RemapId(2), Assert.Single(LoopRecords(LastMarker(pb))).SourceNetId);

        // A rebuild ages the loop bundle 0 and puts it last, after the notification window.
        pb.Seek(75 * TickDt);
        ReplayRebuildRecord last = LastMarker(pb).Rebuild[^1];
        Assert.Equal(0f, last.AgeSeconds);
        Assert.Equal(DemoEventIndex.ControlSoundBundle, last.Packet[0]);

        pb.RebuildLoops = false;
        pb.Seek(75 * TickDt);
        Assert.Empty(LoopRecords(LastMarker(pb)));
    }

    // =====================================================================================
    //  Chat
    // =====================================================================================

    [Fact]
    public void Chat_Is_Retagged_On_Forward_Play_And_Rebuilt_By_A_Seek_With_Its_Age()
    {
        using MemoryStream ms = Record(800, (t, rec) =>
        {
            if (t == 100) rec.RecordEventPacket(DemoEventIndex.EncodeChat("Alice^7: hi"), reliable: true);
            if (t == 136) rec.RecordEventPacket(DemoEventIndex.EncodeChat("(team) Bob^7: go"), reliable: true);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        pb.Advance(110 * TickDt);
        var drained = new List<DemoEventPacket>();
        pb.DrainEvents(drained);
        DemoEventPacket chat = Assert.Single(drained);
        Assert.True(chat.Reliable);
        Assert.Equal(DemoEventIndex.ControlReplayChat, chat.Data[0]);  // recorded, not the replay session's own
        Assert.Equal("Alice^7: hi", DemoEventIndex.ReadChatLine(chat.Data));

        // Seek 2 s after the second line: both come back, oldest first, aged as they would be on first playback.
        pb.Seek(136 * TickDt + 2.0);
        var lines = LastMarker(pb).Rebuild.Where(r => r.Packet[0] == DemoEventIndex.ControlReplayChat).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("Alice^7: hi", DemoEventIndex.ReadChatLine(lines[0].Packet));
        Assert.Equal(2.5f, lines[0].AgeSeconds, 2);
        Assert.Equal("(team) Bob^7: go", DemoEventIndex.ReadChatLine(lines[1].Packet));
        Assert.Equal(2.0f, lines[1].AgeSeconds, 2);

        // A line 5.2 s old is still on screen on first playback, so it is after the seek too.
        pb.Seek(136 * TickDt + 4.7);
        Assert.Equal(2, LastMarker(pb).Rebuild.Count(r => r.Packet[0] == DemoEventIndex.ControlReplayChat));

        // A shorter con_chattime: Alice's line (5.2 s old) has faded out; Bob's (4.7 s) has not.
        pb.ChatRebuildSeconds = 5.0;
        pb.Seek(136 * TickDt + 4.7);
        ReplayRebuildRecord only = Assert.Single(LastMarker(pb).Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);
        Assert.Equal("(team) Bob^7: go", DemoEventIndex.ReadChatLine(only.Packet));
    }

    [Fact]
    public void Chat_Rebuild_Reaches_Back_Con_Chattime_While_Notifications_Keep_Their_Window()
    {
        byte[] notification = { DemoEventIndex.ControlReliableBundle, 0, 0 };
        using MemoryStream ms = Record(2500, (t, rec) =>
        {
            if (t == 100)
            {
                rec.RecordEventPacket(DemoEventIndex.EncodeChat("Alice^7: early"), reliable: true);
                rec.RecordEventPacket(notification, reliable: true);
            }
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.Equal(30.0, pb.ChatRebuildSeconds);

        // A kill is still visible seven seconds later and during the Luma fade.
        foreach (double age in new[] { 7.0, 12.5 })
        {
            pb.Seek(100 * TickDt + age);
            ReplayRebuildRecord kill = Assert.Single(LastMarker(pb).Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReliableBundle);
            Assert.Equal(age, kill.AgeSeconds, 2);
        }

        // 20 s later only the chat line remains visible.
        pb.Seek(100 * TickDt + 20.0);
        ReplayDiscontinuityMarker m = LastMarker(pb);
        ReplayRebuildRecord chat = Assert.Single(m.Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);
        Assert.Equal(20f, chat.AgeSeconds, 2);
        Assert.DoesNotContain(m.Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReliableBundle);

        // Past con_chattime: gone.
        pb.Seek(100 * TickDt + 31.0);
        Assert.DoesNotContain(LastMarker(pb).Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);

        // con_chattime 0 ("forever") is capped, never unbounded; a disabled rebuild window disables chat too.
        pb.ChatRebuildSeconds = 0.0;
        Assert.Equal(DemoPlayback.MaxChatRebuildSeconds, pb.ChatRebuildSeconds);
        pb.Seek(100 * TickDt + 31.0);
        Assert.Single(LastMarker(pb).Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);
        pb.RebuildWindowSeconds = 0.0;
        pb.Seek(100 * TickDt + 20.0);
        Assert.DoesNotContain(LastMarker(pb).Rebuild, r => r.Packet[0] == DemoEventIndex.ControlReplayChat);
    }

    [Theory]
    [InlineData(DemoChatScope.Public, DemoKind.Server, true)]
    [InlineData(DemoChatScope.Public, DemoKind.Client, true)]
    [InlineData(DemoChatScope.Team, DemoKind.Server, true)]
    [InlineData(DemoChatScope.Team, DemoKind.Client, false)]
    [InlineData(DemoChatScope.Spectator, DemoKind.Server, true)]
    [InlineData(DemoChatScope.Spectator, DemoKind.Client, false)]
    [InlineData(DemoChatScope.Private, DemoKind.Server, false)]
    [InlineData(DemoChatScope.Private, DemoKind.Client, false)]
    public void Chat_Privacy_Rule(DemoChatScope scope, DemoKind kind, bool recorded)
        => Assert.Equal(recorded, DemoChatPolicy.ShouldRecord(scope, kind));

    // =====================================================================================
    //  Score blocks and match state
    // =====================================================================================

    private static byte[] Scoreboard(int fragsOf1, int fragsOf2)
    {
        var w = new BitWriter();
        ScoreboardBlock.Serialize(w,
            new[] { new ScoreRowWire(1, new[] { fragsOf1 }, "A", 5, country: "gb-sct"), new ScoreRowWire(2, new[] { fragsOf2 }, "B", 14) },
            new[] { (5, fragsOf1), (14, fragsOf2) });
        return w.ToArray();
    }

    private static List<int> RowIds(byte[] block)
    {
        var ids = new List<int>();
        var r = new BitReader(block);
        int n = r.ReadByte();
        r.ReadULong();
        int rows = r.ReadByte();
        for (int i = 0; i < rows; i++)
        {
            ids.Add(r.ReadUShort());
            r.ReadString(); r.ReadByte(); r.ReadBool(); r.ReadByte(); r.ReadByte(); r.ReadUShort(); r.ReadString();
            for (int c = 0; c < n; c++) r.ReadInt24();
        }
        Assert.False(r.BadRead);
        return ids;
    }

    [Fact]
    public void Score_Blocks_Follow_The_Playhead_Across_Seeks_And_Keyframes()
    {
        byte[] early = Scoreboard(0, 0), mid = Scoreboard(3, 1), late = Scoreboard(7, 2);
        using MemoryStream ms = Record(400, (t, rec) =>
        {
            // ServerNet offers the block every tick; the recorder writes only changes (+ after each keyframe).
            rec.RecordState(DemoStateChannel.Scoreboard, t < 100 ? early : t < 300 ? mid : late);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out byte[] b0, out int v0));
        Assert.Equal(new[] { DemoPlayback.RemapId(1), DemoPlayback.RemapId(2) }, RowIds(b0)); // replay id space

        // Seek to 250: the change at 100 was before the keyframe at 216, so this proves the re-emission after it.
        pb.Seek(250 * TickDt);
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out byte[] b1, out int v1));
        Assert.NotEqual(v0, v1);
        Assert.Equal(RemappedCopy(mid), b1);

        pb.Advance(60 * TickDt);                                    // forward play crosses the change at 300
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out byte[] b2, out int v2));
        Assert.NotEqual(v1, v2);
        Assert.Equal(RemappedCopy(late), b2);

        pb.Seek(260 * TickDt);                                      // back: the earlier block, a new version
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out byte[] b3, out int v3));
        Assert.Equal(RemappedCopy(mid), b3);
        Assert.NotEqual(v2, v3);

        pb.Seek(270 * TickDt);                                      // same bytes after the rebuild: version kept
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out _, out int v4));
        Assert.Equal(v3, v4);
    }

    private static byte[] RemappedCopy(byte[] block)
    {
        byte[] copy = (byte[])block.Clone();
        Assert.True(DemoStateIndex.RemapScoreboardIds(copy, DemoPlayback.RemapId));
        return copy;
    }

    [Fact]
    public void Recorder_Writes_A_State_Block_Only_When_It_Changes()
    {
        byte[] block = Scoreboard(1, 1);
        using MemoryStream ms = Record(100, (t, rec) => rec.RecordState(DemoStateChannel.Scoreboard, block),
            keyframeInterval: 10f);
        using var reader = new DemoFormat.Reader(ms, leaveOpen: true);
        int states = 0;
        long off = reader.FirstFrameOffset;
        while (reader.ReadFrameAt(ref off, out DemoFrame f))
            if (f.Type == DemoFrameType.State)
                states++;
        Assert.Equal(1, states);
    }

    /// <summary>A MatchState packet as ServerNet.SendMatchState builds it (control byte + MatchStateWire).</summary>
    private static byte[] MatchStatePacket(float gameStart, bool warmup = false)
    {
        var w = new BitWriter();
        w.WriteByte(DemoStateIndex.ControlMatchState);
        new MatchStateWire
        {
            GameStart = gameStart, TimeLimitSeconds = 600f, Warmup = warmup, WarmupLimit = 0f, NextMap = "dance",
            Overtimes = 1 << 24, RandomSeed = 4242, MonstersTotal = 3, SecretsFound = 1, MapWeaponBits = 0x1_0000_0003UL,
        }.Write(w);
        return w.ToArray();
    }

    [Fact]
    public void Match_State_Game_Start_Is_Rebased_Onto_The_Replay_Clock()
    {
        byte[] packet = MatchStatePacket(12.5f);  // game start on the recording clock; the time limit is a duration

        using MemoryStream ms = Record(50, (t, rec) => rec.RecordState(DemoStateChannel.MatchState, packet));
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Seek(10 * TickDt);
        pb.CopyEntities(new Dictionary<int, NetEntityState>(), replayServerTime: 1000f); // sets the clock offset

        byte[] rebased = Assert.IsType<byte[]>(pb.RebasedMatchState());
        double offset = 1000.0 - TimeOf(10);
        Assert.Equal((float)(12.5 + offset), DemoStateIndex.MatchStateGameStart(rebased), 3);
        Assert.Equal(packet[5..], rebased[5..]);

        // Zero-delay matches start at the origin of the server clock.
        Assert.Equal(99f, DemoStateIndex.MatchStateGameStart(DemoStateIndex.RebaseMatchState(MatchStatePacket(0f), 99.0)));
    }

    [Fact]
    public void Scoreboard_Id_Remap_Stops_At_A_Truncated_Row()
    {
        byte[] block = Scoreboard(4, 5);
        byte[] cut = block[..12];
        Assert.False(DemoStateIndex.RemapScoreboardIds(cut, DemoPlayback.RemapId));
    }

    // =====================================================================================
    //  View angles
    // =====================================================================================

    [Fact]
    public void View_Angles_Round_Trip_Interpolate_And_Rebuild_After_A_Seek()
    {
        using MemoryStream ms = Record(300, (t, rec) => rec.RecordViewAngles(new[]
        {
            new DemoViewAngle(1, new Vector3(-30f + t * 0.1f, t, 0)),
            new DemoViewAngle(2, new Vector3(10f, 90f, 0)),           // never changes: written only in full sets
        }));
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        pb.Seek(100 * TickDt);
        Assert.True(pb.TryGetViewAngles(DemoPlayback.RemapId(1), out Vector3 a));
        Assert.Equal(-20f, a.X, 2);
        Assert.Equal(100f, a.Y, 2);
        Assert.True(pb.TryGetViewAngles(DemoPlayback.RemapId(2), out Vector3 b));
        Assert.Equal(new Vector3(10f, 90f, 0), b, new ApproxVec(0.01f));

        pb.Seek(100.5 * TickDt);                                        // half a tick: blended
        Assert.True(pb.TryGetViewAngles(DemoPlayback.RemapId(1), out Vector3 half));
        Assert.Equal(100.5f, half.Y, 1);

        pb.Seek(250 * TickDt);                                          // across keyframes and backwards
        pb.Seek(150 * TickDt);
        Assert.True(pb.TryGetViewAngles(DemoPlayback.RemapId(1), out Vector3 c));
        Assert.Equal(150f, c.Y, 2);
        Assert.True(pb.TryGetViewAngles(DemoPlayback.RemapId(2), out _));

        Assert.False(pb.TryGetViewAngles(1, out _));                    // a live viewer id: not recorded
        Assert.False(pb.TryGetViewAngles(DemoFormat.LiveEntityIdBase + 3, out _));
    }

    [Fact]
    public void View_Angles_Are_Delta_Written_With_A_Full_Set_After_Each_Keyframe()
    {
        using MemoryStream ms = Record(150, (t, rec) => rec.RecordViewAngles(new[]
        {
            new DemoViewAngle(1, new Vector3(0, t < 10 ? 0 : 45, 0)),
        }));
        using var reader = new DemoFormat.Reader(ms, leaveOpen: true);
        int full = 0, partial = 0;
        long off = reader.FirstFrameOffset;
        while (reader.ReadFrameAt(ref off, out DemoFrame f))
            if (f.Type == DemoFrameType.ViewAngles)
            {
                if ((f.Payload[0] & 1) != 0) full++;
                else partial++;
            }
        Assert.Equal(3, full);       // keyframes at ticks 0, 72, 144
        Assert.Equal(1, partial);    // the one change at tick 10
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(89.5f)]
    [InlineData(-89.5f)]
    [InlineData(179.99f)]
    [InlineData(-45.25f)]
    public void Angle_Quantization_Is_Within_A_Hundredth_Of_A_Degree(float deg)
    {
        float back = DemoFormat.DequantizeAngle(DemoFormat.QuantizeAngle(deg));
        float d = ((back - deg) % 360f + 540f) % 360f - 180f;
        Assert.True(Math.Abs(d) < 0.01f, $"{deg} → {back}");
    }

    private sealed class ApproxVec(float tol) : IEqualityComparer<Vector3>
    {
        public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) <= tol;
        public int GetHashCode(Vector3 v) => 0;
    }

    // =====================================================================================
    //  Markers
    // =====================================================================================

    [Fact]
    public void User_Bookmarks_Are_Debounced_Per_Author()
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), 1f, leaveOpen: true);
        rec.RecordTick(TimeOf(0), Scene(0));
        Assert.NotNull(rec.AddMarker(DemoMarkerKind.UserBookmark, "", 3, minIntervalSeconds: 1.0));
        rec.RecordTick(TimeOf(36), Scene(36));                                        // 0.5 s later
        Assert.Null(rec.AddMarker(DemoMarkerKind.UserBookmark, "", 3, minIntervalSeconds: 1.0));
        Assert.NotNull(rec.AddMarker(DemoMarkerKind.UserBookmark, "", 4, minIntervalSeconds: 1.0)); // another author
        Assert.NotNull(rec.AddMarker(DemoMarkerKind.Kill, "", -1, minIntervalSeconds: 1.0));        // auto: never debounced
        rec.RecordTick(TimeOf(80), Scene(80));
        Assert.NotNull(rec.AddMarker(DemoMarkerKind.UserBookmark, "", 3, minIntervalSeconds: 1.0));
        Assert.Equal(4, rec.MarkerCount);
        rec.Stop();
        Assert.Null(rec.AddMarker(DemoMarkerKind.UserBookmark, "", 3));             // stopped: refused
    }

    [Fact]
    public void Marker_Window_Uses_Defaults_Overrides_And_Clamps()
    {
        var m = new DemoMarker(1, 0, DemoMarkerSource.User, DemoMarkerKind.UserBookmark, "", 1);
        Assert.Equal((90.0, 105.0), m.Window(100, 10, 5, 600));
        Assert.Equal((0.0, 7.0), m.Window(2, 10, 5, 600));                      // a mark 2 s in starts at 0
        Assert.Equal((590.0, 600.0), m.Window(600, 10, 5, 600));
        var trimmed = m with { PreSeconds = 3f, PostSeconds = 1f };
        Assert.Equal((97.0, 101.0), trimmed.Window(100, 10, 5, 600));
    }

    [Theory]
    [InlineData("INFO_DEATH_MURDER_FRAG", DemoMarkerKind.Kill)]
    [InlineData("INFO_DEATH_MURDER_VORTEX", DemoMarkerKind.Kill)]
    [InlineData("INFO_CTF_CAPTURE_RED", DemoMarkerKind.FlagEvent)]
    [InlineData("INFO_CTF_PICKUP_BLUE", DemoMarkerKind.FlagEvent)]
    [InlineData("INFO_CTF_FLAGRETURN_DROPPED_NEUTRAL", DemoMarkerKind.FlagEvent)]
    [InlineData("INFO_ROUND_TEAM_WIN_RED", DemoMarkerKind.RoundEnd)]
    [InlineData("INFO_ROUND_TIED", DemoMarkerKind.RoundEnd)]
    public void Notification_Names_Classify_Into_Marker_Kinds(string name, DemoMarkerKind kind)
        => Assert.Equal(kind, DemoMarkerClassifier.Classify(name));

    [Theory]
    [InlineData("CENTER_DEATH_MURDER_FRAG")]    // the center/announcer halves of the same event: one marker, from INFO
    [InlineData("ANNCE_KILLSTREAK_03")]
    [InlineData("INFO_DEATH_SELF_FALL")]        // suicides are not highlights
    [InlineData("INFO_QUIT_DISCONNECT")]
    [InlineData("")]
    public void Other_Notifications_Make_No_Marker(string name)
        => Assert.Null(DemoMarkerClassifier.Classify(name));

    [Theory]
    [InlineData("^1Red^7 fragged ^xF00Blue", "Red fragged Blue")]
    [InlineData("a\nb", "a b")]
    [InlineData("100^^", "100^")]
    public void Marker_Labels_Are_Plain_Text(string input, string expected)
        => Assert.Equal(expected, DemoMarkerClassifier.PlainLabel(input));

    [Fact]
    public void Bookmark_Navigation_Lands_Before_The_Moment_And_Walks_Both_Ways()
    {
        var marks = new List<(double, double)> { (30, 10), (100, 10), (5, 10), (200, 3) };
        Assert.Equal(20.0, DemoMarkerNavigation.Target(marks, 10, +1));          // 30 − 10
        Assert.Equal(90.0, DemoMarkerNavigation.Target(marks, 20, +1));          // not the window it sits on
        Assert.Equal(197.0, DemoMarkerNavigation.Target(marks, 90, +1));         // its own pre
        Assert.Null(DemoMarkerNavigation.Target(marks, 197, +1));
        Assert.Equal(90.0, DemoMarkerNavigation.Target(marks, 197, -1));
        Assert.Equal(20.0, DemoMarkerNavigation.Target(marks, 90.2, -1));        // just jumped to 90: go further back
        Assert.Equal(0.0, DemoMarkerNavigation.Target(marks, 20, -1));           // a mark 5 s in clamps to 0
        Assert.Null(DemoMarkerNavigation.Target(marks, 0.2, -1));
    }

    [Fact]
    public void Map_Gate_Messages_Are_Honest()
    {
        Assert.Null(DemoMarkerNavigation.MapProblem("dance", "ABCD", "abcd"));
        Assert.Null(DemoMarkerNavigation.MapProblem("dance", "", "abcd"));        // v2: nothing recorded to compare
        Assert.Contains("not installed", DemoMarkerNavigation.MapProblem("dance", "abcd", null));
        Assert.Contains("different version", DemoMarkerNavigation.MapProblem("dance", "abcd", "ef01"));
    }
}
