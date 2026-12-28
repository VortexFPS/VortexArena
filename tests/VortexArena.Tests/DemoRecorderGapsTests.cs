using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T78 recorder gaps, 2026-12-17] The live state format v3 did not record (spec §18.10, owner decision "record all"):
/// the mode status HUD, item respawn timers, waypoint sprites, the map vote, attached damage and each player's
/// first-person HUD. Per kind: record → replay round trip, the state at the playhead across seeks (the keyframe
/// re-emit), per-player HUD selection by the followed player, hostile input, and older files still playing.
/// </summary>
public partial class DemoFormatV3Tests
{
    // =====================================================================================
    //  Fixtures: the blocks exactly as ServerNet writes them
    // =====================================================================================

    private static byte[] PlayerViewBlock(int netId, int health, float rockets = 10f, float respawn = 0f, int keys = 0)
    {
        var w = new BitWriter();
        new DemoPlayerView
        {
            Health = health, Armor = 50, WeaponId = 7, RespawnTime = respawn, PressedKeys = keys,
            Rings = OwnerWeaponRings.None,
            Inventory = new OwnerInventory { Rockets = rockets, Shells = 5, WeaponBits = 0x1_0000_0081UL, ItemFlags = 4 },
        }.Write(w, netId);
        return w.ToArray();
    }

    private static byte[] ItemsTimePacket(int tier, params (string Item, float Time)[] times)
    {
        var w = new BitWriter();
        w.WriteByte(DemoLiveState.ControlItemsTime);
        w.WriteByte(tier);
        w.WriteByte(times.Length);
        foreach ((string item, float time) in times)
        {
            w.WriteString(item);
            w.WriteFloat(time);
        }
        return w.ToArray();
    }

    private static byte[] WaypointsBody(float time, params (int Id, Vector3 At, string Sprite, bool Ping)[] sprites)
    {
        var w = new BitWriter();
        w.WriteFloat(time);
        w.WriteByte(sprites.Length);
        foreach ((int id, Vector3 at, string sprite, bool ping) in sprites)
        {
            w.WriteLong(id);
            w.WriteFloat(at.X); w.WriteFloat(at.Y); w.WriteFloat(at.Z);
            w.WriteByte(4);
            w.WriteString(sprite);
            w.WriteByte(1 | (ping ? 0x80 : 0));
            if (ping)
                w.WriteLong(3);
            w.WriteByte(255); w.WriteByte(0); w.WriteByte(0);
            w.WriteFloat(100f);
            w.WriteFloat(1f);
            w.WriteByte(0);
            w.WriteFloat(0f);
            w.WriteBool(true);
        }
        return w.ToArray();
    }

    private static byte[] MapVotePacket(bool showing, float sampleTime, float deadline, params (string Map, int Votes)[] maps)
    {
        var w = new BitWriter();
        w.WriteByte(DemoLiveState.ControlMapVote);
        if (!showing)
        {
            MapVoteWire.Write(w, VortexArena.Common.Voting.MapVoteBallot.None);
            return w.ToArray();
        }
        var choices = new VortexArena.Common.Voting.MapVoteChoice[maps.Length];
        for (int i = 0; i < maps.Length; i++)
            choices[i] = new VortexArena.Common.Voting.MapVoteChoice { Name = maps[i].Map, Votes = maps[i].Votes, Weight = maps[i].Votes };
        MapVoteWire.Write(w, new VortexArena.Common.Voting.MapVoteBallot
        {
            Showing = true,
            ServerTime = sampleTime,
            EndTime = deadline,
            ReduceTime = -1f,
            Own = -1,
            CanChoose = false,
            Winner = -1,
            Choices = choices,
        });
        return w.ToArray();
    }

    /// <summary>A Clan Arena status block: alive counts and the eliminated id list (recorded ids).</summary>
    private static byte[] CaStatus(int redAlive, params int[] eliminated)
    {
        var w = new BitWriter();
        w.WriteByte((int)GametypeStatusBlock.Kind.ClanArena);
        w.WriteByte(0);
        w.WriteByte(2);
        w.WriteByte(redAlive); w.WriteByte(2); w.WriteByte(0); w.WriteByte(0);
        w.WriteByte(eliminated.Length);
        foreach (int id in eliminated)
            w.WriteUShort(id);
        return w.ToArray();
    }

    private static List<int> CaEliminated(byte[] block)
    {
        var r = new BitReader(block);
        GametypeStatusBlock.Decoded d = GametypeStatusBlock.Deserialize(ref r)!;
        return d.EliminatedNetIds.OrderBy(i => i).ToList();
    }

    private static int Replay(int recordedId) => DemoPlayback.RemapId(recordedId);

    // =====================================================================================
    //  The per-player HUD (first-person follow)
    // =====================================================================================

    [Fact]
    public void Player_View_Round_Trips_And_Is_Selected_By_The_Followed_Players_Replay_Id()
    {
        using MemoryStream ms = Record(200, (t, rec) =>
        {
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(1, health: t < 100 ? 100 : 40, rockets: 10));
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(2, health: 75, rockets: t < 150 ? 20 : 3));
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        var ids = new List<int>();
        pb.CollectPlayerStateIds(DemoStateChannel.PlayerView, ids);
        Assert.Equal(new[] { Replay(1), Replay(2) }, ids);

        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out byte[] a, out _));
        Assert.True(DemoPlayerView.TryRead(a, out int recordedA, out DemoPlayerView va));
        Assert.Equal(1, recordedA);
        Assert.Equal(100, va.Health);
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out byte[] b, out _));
        Assert.True(DemoPlayerView.TryRead(b, out _, out DemoPlayerView vb));
        Assert.Equal(20f, vb.Inventory.Rockets);
        Assert.Equal(0x1_0000_0081UL, vb.Inventory.WeaponBits);

        // Following switches by id: each id gets only its own player's HUD, and the recorded id space is not followable.
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.PlayerView, 1, out _, out _));
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(3), out _, out _));
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.Scoreboard, Replay(1), out _, out _));

        pb.Seek(160 * TickDt);
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out a, out _));
        Assert.True(DemoPlayerView.TryRead(a, out _, out va));
        Assert.Equal(40, va.Health);
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out b, out _));
        Assert.True(DemoPlayerView.TryRead(b, out _, out vb));
        Assert.Equal(3f, vb.Inventory.Rockets);
    }

    [Fact]
    public void Player_View_Versions_Change_Only_With_The_Followed_Players_Bytes()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(1, health: 100));
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(2, health: t < 100 ? 100 : 60));
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out _, out int one0));
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out _, out int two0));
        pb.Seek(250 * TickDt); // past the change at 100 and a keyframe re-emit
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out _, out int one1));
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out _, out int two1));
        Assert.Equal(one0, one1);   // nothing changed for player 1: no needless owner-block resend
        Assert.NotEqual(two0, two1);
    }

    [Fact]
    public void A_Player_Who_Left_Has_No_Hud_And_A_Seek_Back_Restores_It()
    {
        using MemoryStream ms = Record(400, (t, rec) =>
        {
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(1, 100));
            if (t < 150)
                rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(2, 80));
            else
                rec.RecordState(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(2));
        });

        // The tombstone is written once, and no keyframe after it re-emits the player.
        using (var reader = new DemoFormat.Reader(ms, leaveOpen: true))
        {
            int tombstones = 0, afterLeave = 0;
            long off = reader.FirstFrameOffset;
            while (reader.ReadFrameAt(ref off, out DemoFrame f))
            {
                if (f.Type != DemoFrameType.State)
                    continue;
                (DemoStateChannel ch, byte[] block) = DemoFormat.DecodeStateFrame(f.Payload);
                if (ch != DemoStateChannel.PlayerView || DemoLiveState.KeyOf(ch, block) != 2)
                    continue;
                if (DemoLiveState.IsTombstone(ch, block))
                    tombstones++;
                else if (tombstones > 0)
                    afterLeave++;
            }
            Assert.Equal(1, tombstones);
            Assert.Equal(0, afterLeave);
        }
        ms.Position = 0;

        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Seek(300 * TickDt);
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out _, out _));
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out _, out _));
        var ids = new List<int>();
        pb.CollectPlayerStateIds(DemoStateChannel.PlayerView, ids);
        Assert.Equal(new[] { Replay(1) }, ids);

        pb.Seek(100 * TickDt);
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out _, out _));
        pb.Advance(100 * TickDt); // forward play across the leave applies the tombstone too
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(2), out _, out _));
    }

    [Fact]
    public void Every_Live_Players_Hud_Is_Re_Emitted_Right_After_Each_Keyframe()
    {
        using MemoryStream ms = Record(150, (t, rec) =>
        {
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(1, 100));
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(2, 90));
        }, keyframeInterval: 1f);
        using var reader = new DemoFormat.Reader(ms, leaveOpen: true);
        long off = reader.FirstFrameOffset;
        var keysAfterKeyframe = new List<HashSet<int>>();
        while (reader.ReadFrameAt(ref off, out DemoFrame f))
        {
            if (f.Type == DemoFrameType.Keyframe)
                keysAfterKeyframe.Add(new HashSet<int>());
            else if (f.Type == DemoFrameType.State && keysAfterKeyframe.Count > 1)
            {
                (DemoStateChannel ch, byte[] block) = DemoFormat.DecodeStateFrame(f.Payload);
                keysAfterKeyframe[^1].Add(DemoLiveState.KeyOf(ch, block));
            }
        }
        Assert.True(keysAfterKeyframe.Count >= 3);
        foreach (HashSet<int> keys in keysAfterKeyframe.Skip(1))
            Assert.Equal(new[] { 1, 2 }, keys.OrderBy(k => k));
    }

    // =====================================================================================
    //  The other channels: round trip and seek rebuild
    // =====================================================================================

    [Fact]
    public void Live_State_Channels_Follow_The_Playhead_Across_Seeks_And_Keyframes()
    {
        byte[] Items(int phase) => ItemsTimePacket(1, ("health_mega", TimeOf(phase * 100) + 20f), ("strength", -(TimeOf(5))));
        byte[] Sprites(int phase) => WaypointsBody(TimeOf(phase * 100), (7, new Vector3(phase, 2, 3), "flag-carrier", phase == 1));
        byte[] Status(int phase) => CaStatus(3 - phase, phase == 0 ? Array.Empty<int>() : new[] { 2 });
        byte[] vote = MapVotePacket(true, TimeOf(320), TimeOf(320) + 30f, ("dance", 2), ("stormkeep", 1));

        using MemoryStream ms = Record(400, (t, rec) =>
        {
            int phase = t < 100 ? 0 : t < 300 ? 1 : 2;
            rec.RecordState(DemoStateChannel.ItemsTime, Items(phase));
            rec.RecordState(DemoStateChannel.Waypoints, Sprites(phase));
            rec.RecordState(DemoStateChannel.GametypeStatus, Status(phase));
            if (t >= 320) // the ballot only exists from intermission on
                rec.RecordState(DemoStateChannel.MapVote, vote);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);

        void AssertPhase(int phase, bool voteShown)
        {
            Assert.True(pb.TryGetState(DemoStateChannel.ItemsTime, out byte[] items, out _));
            Assert.Equal(Items(phase), items);
            Assert.True(pb.TryGetState(DemoStateChannel.Waypoints, out byte[] sprites, out _));
            Assert.Equal(Sprites(phase), sprites);
            Assert.True(pb.TryGetState(DemoStateChannel.GametypeStatus, out byte[] status, out _));
            Assert.Equal(phase == 0 ? new List<int>() : new List<int> { Replay(2) }, CaEliminated(status));
            Assert.Equal(voteShown, pb.TryGetState(DemoStateChannel.MapVote, out byte[] ballot, out _));
            if (voteShown)
                Assert.Equal(vote, ballot);
        }

        AssertPhase(0, voteShown: false);
        pb.Seek(250 * TickDt);                // the change at 100 is before the keyframe at 216: the re-emit carries it
        AssertPhase(1, voteShown: false);
        pb.Advance(100 * TickDt);             // forward play crosses the change at 300 and the ballot at 320
        AssertPhase(2, voteShown: true);
        pb.Seek(50 * TickDt);                 // back to before both
        AssertPhase(0, voteShown: false);
        pb.Seek(399 * TickDt);
        AssertPhase(2, voteShown: true);
    }

    [Fact]
    public void A_Static_Sprite_Set_Is_Recorded_Once_Per_Keyframe_And_A_Ping_Keeps_Its_Time()
    {
        // The recorder's time rule: the sample time rides only while a sprite pings (the client reads it for nothing
        // else), so sprites that never move dedup in the sink instead of writing a state frame every tick.
        Assert.Equal(0f, DemoLiveState.WaypointsRecordTime(12.5f, anyPinging: false));
        Assert.Equal(12.5f, DemoLiveState.WaypointsRecordTime(12.5f, anyPinging: true));

        using MemoryStream ms = Record(100, (t, rec) =>
        {
            bool ping = t is >= 50 and < 53;
            rec.RecordState(DemoStateChannel.Waypoints, WaypointsBody(DemoLiveState.WaypointsRecordTime(TimeOf(t), ping),
                (7, new Vector3(1, 2, 3), "flag-red", ping)));
        }, keyframeInterval: 10f);
        using var reader = new DemoFormat.Reader(ms, leaveOpen: true);
        long off = reader.FirstFrameOffset;
        var times = new List<float>();
        while (reader.ReadFrameAt(ref off, out DemoFrame f))
        {
            if (f.Type != DemoFrameType.State)
                continue;
            (DemoStateChannel ch, byte[] block) = DemoFormat.DecodeStateFrame(f.Payload);
            if (ch == DemoStateChannel.Waypoints)
                times.Add(BitConverter.ToSingle(block, 0));
        }
        // The first static block, three pinging ticks (each its own time), and the static block once more.
        Assert.Equal(new[] { 0f, TimeOf(50), TimeOf(51), TimeOf(52), 0f }, times);
    }

    [Fact]
    public void Gametype_Status_Player_Ids_Are_Remapped_Into_The_Replay_Space()
    {
        // Clan Arena eliminated list.
        byte[] ca = CaStatus(1, 1, 2);
        Assert.True(DemoLiveState.RemapGametypeStatusIds(ca, DemoPlayback.RemapId));
        Assert.Equal(new List<int> { Replay(1), Replay(2) }, CaEliminated(ca));

        // Survival: hunters and eliminated lists.
        var w = new BitWriter();
        w.WriteByte((int)GametypeStatusBlock.Kind.Survival); w.WriteByte(0); w.WriteByte(0);
        w.WriteByte(0);                                  // spectator: no role
        w.WriteByte(1); w.WriteUShort(3);                // hunters (round over)
        w.WriteByte(2); w.WriteUShort(4); w.WriteUShort(5);
        byte[] surv = w.ToArray();
        Assert.True(DemoLiveState.RemapGametypeStatusIds(surv, DemoPlayback.RemapId));
        var r = new BitReader(surv);
        GametypeStatusBlock.Decoded d = GametypeStatusBlock.Deserialize(ref r)!;
        Assert.Equal(new[] { Replay(3) }, d.HunterNetIds.ToArray());
        Assert.Equal(new[] { Replay(4), Replay(5) }, d.EliminatedNetIds.OrderBy(i => i).ToArray());

        // Keepaway carrier, and "nobody" stays 0.
        foreach (int carrier in new[] { 6, 0 })
        {
            w.Reset();
            w.WriteByte((int)GametypeStatusBlock.Kind.Keepaway); w.WriteByte(0); w.WriteByte(0); w.WriteUShort(carrier);
            byte[] ka = w.ToArray();
            Assert.True(DemoLiveState.RemapGametypeStatusIds(ka, DemoPlayback.RemapId));
            r = new BitReader(ka);
            Assert.Equal(carrier == 0 ? 0 : Replay(carrier), GametypeStatusBlock.Deserialize(ref r)!.CarrierNetId);
        }

        // A truncated block reports failure instead of reading past the end.
        Assert.False(DemoLiveState.RemapGametypeStatusIds(ca.AsSpan(0, ca.Length - 1).ToArray(), DemoPlayback.RemapId));
    }

    // =====================================================================================
    //  Time rebase (the recording's clock onto the replay world's)
    // =====================================================================================

    [Fact]
    public void Item_Times_Map_Vote_Waypoints_And_Respawn_Are_Rebased_With_Their_Sign_Conventions()
    {
        Assert.Equal(0f, DemoLiveState.RebaseSigned(0f, 100.0));            // "nothing / everything up"
        Assert.Equal(-1f, DemoLiveState.RebaseSigned(-1f, 100.0));          // the reset sentinel is a flag
        Assert.Equal(150f, DemoLiveState.RebaseSigned(50f, 100.0));          // absolute time
        Assert.Equal(-150f, DemoLiveState.RebaseSigned(-50f, 100.0));        // "a copy is up" / "respawning"

        byte[] items = ItemsTimePacket(2, ("health_mega", 50f), ("strength", -40f), ("shield", 0f));
        byte[] rebased = DemoLiveState.RebaseItemsTime(items, 100.0)!;
        Assert.Equal(ItemsTimePacket(2, ("health_mega", 150f), ("strength", -140f), ("shield", 0f)), rebased);

        byte[] vote = MapVotePacket(true, 10f, 40f, ("dance", 1));
        byte[] votedLater = DemoLiveState.RebaseMapVote(vote, 5.0)!;
        Assert.Equal(MapVotePacket(true, 15f, 45f, ("dance", 1)), votedLater);
        Assert.Equal(MapVotePacket(true, 15f, -1f, ("dance", 1)), DemoLiveState.RebaseMapVote(MapVotePacket(true, 10f, -1f, ("dance", 1)), 5.0));

        byte[] body = WaypointsBody(10f, (9, new Vector3(1, 2, 3), "keycarrier-red", true));
        byte[] packet = DemoLiveState.EncodeWaypoints(body, sequence: 77, offset: 2.5)!;
        Assert.Equal(DemoLiveState.ControlWaypoints, packet[0]);
        Assert.Equal(77, BitConverter.ToInt32(packet, 1));
        Assert.Equal(12.5f, BitConverter.ToSingle(packet, DemoLiveState.WaypointsHeaderBytes));
        Assert.Equal(body.AsSpan(4).ToArray(), packet.AsSpan(DemoLiveState.WaypointsHeaderBytes + 4).ToArray());
    }

    [Fact]
    public void The_Replay_Clock_Offset_Is_The_Entity_Rebase_Offset()
    {
        using MemoryStream ms = Record(100);
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        Assert.Equal(0.0, pb.ReplayClockOffset);
        pb.CopyEntities(new Dictionary<int, NetEntityState>(), 500f);
        Assert.Equal(500.0 - TimeOf(0), pb.ReplayClockOffset, 3);
    }

    // =====================================================================================
    //  Attached damage (an event: remapped target, rebased stamp)
    // =====================================================================================

    private static byte[] EffectBundleWithHit(int targetId, float stamp)
    {
        var w = new BitWriter();
        w.WriteByte(DemoEventIndex.ControlEventBundle);
        w.WriteUShort(2);
        w.WriteUShort(5);                              // an ordinary effect record, left alone
        w.WriteUShort(3);
        w.WriteByte(1); w.WriteByte(2); w.WriteByte(3);
        new AttachedDamageWire(targetId, 4, new Vector3(1, 0, 20), 35, stamp, SpawnParity: true).Write(w);
        return w.ToArray();
    }

    private static AttachedDamageWire ReadHit(byte[] packet)
    {
        var r = new BitReader(packet.AsSpan(1));
        int count = r.ReadUShort();
        for (int i = 0; i < count; i++)
        {
            int id = r.ReadUShort();
            ReadOnlySpan<byte> body = r.ReadBytes(r.ReadUShort());
            if (id == AttachedDamageWire.EffectRecordId)
                return AttachedDamageWire.Read(body)!.Value;
        }
        throw new Xunit.Sdk.XunitException("no attached-damage record");
    }

    [Fact]
    public void Attached_Damage_Replays_With_The_Target_Remapped_And_The_Stamp_On_The_Replay_Clock()
    {
        using MemoryStream ms = Record(100, (t, rec) =>
        {
            if (t == 40)
                rec.RecordEventPacket(EffectBundleWithHit(targetId: 2, stamp: TimeOf(40)), reliable: false);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        var into = new Dictionary<int, NetEntityState>();
        pb.CopyEntities(into, 1000f);            // the replay world's clock runs 1000 - T0 ahead of the recording's
        double offset = pb.ReplayClockOffset;
        var events = new List<DemoEventPacket>();
        pb.DrainEvents(events);
        events.Clear();

        pb.Advance(50 * TickDt);
        pb.DrainEvents(events);
        DemoEventPacket hitPacket = Assert.Single(events, e => e.Data[0] == DemoEventIndex.ControlEventBundle);
        Assert.False(hitPacket.Reliable);
        AttachedDamageWire hit = ReadHit(hitPacket.Data);
        Assert.Equal(Replay(2), hit.TargetId);
        Assert.Equal((float)(TimeOf(40) + offset), hit.SnapshotTime, 3);
        Assert.Equal(35, hit.Damage);
        Assert.True(hit.SpawnParity);
        // The ordinary effect record in front of it is untouched.
        Assert.Equal(EffectBundleWithHit(2, 0f).AsSpan(0, 12).ToArray(), hitPacket.Data.AsSpan(0, 12).ToArray());

        // A seek never replays it (attached damage is a transient, like the effects it rides with).
        events.Clear();
        pb.Seek(45 * TickDt);
        pb.DrainEvents(events);
        Assert.DoesNotContain(events, e => e.Data[0] == DemoEventIndex.ControlEventBundle);
    }

    // =====================================================================================
    //  Hostile input: a demo is an untrusted file
    // =====================================================================================

    [Fact]
    public void Malformed_Live_State_Blocks_Are_Refused()
    {
        byte[] view = PlayerViewBlock(3, 100);
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, view));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, view.AsSpan(0, view.Length - 1)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, view.Concat(new byte[] { 0 }).ToArray()));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, PlayerViewBlock(0, 100)));       // no player 0
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, PlayerViewBlock(3, 100, respawn: float.NaN)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, PlayerViewBlock(3, 100, rockets: float.PositiveInfinity)));
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(3)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(0)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.PlayerView, new byte[] { 1 }));

        byte[] items = ItemsTimePacket(1, ("strength", 5f));
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.ItemsTime, items));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.ItemsTime, items.AsSpan(0, items.Length - 1)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.ItemsTime, ItemsTimePacket(3, ("strength", 5f)))); // tier
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.ItemsTime, ItemsTimePacket(1, ("strength", float.NaN))));
        byte[] wrongControl = (byte[])items.Clone();
        wrongControl[0] = DemoStateIndex.ControlMatchState; // never let a file send viewers another packet type
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.ItemsTime, wrongControl));
        Assert.Null(DemoLiveState.RebaseItemsTime(wrongControl, 1.0));

        byte[] body = WaypointsBody(1f, (1, Vector3.One, "x", false), (2, Vector3.Zero, "y", true));
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.Waypoints, body));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.Waypoints, body.AsSpan(0, body.Length - 1)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.Waypoints, body.Concat(new byte[] { 9 }).ToArray()));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.Waypoints, WaypointsBody(1f, (1, new Vector3(float.NaN, 0, 0), "x", false))));
        Assert.Null(DemoLiveState.EncodeWaypoints(body.AsSpan(0, body.Length - 2), 1, 0.0));

        byte[] vote = MapVotePacket(true, 1f, 2f, ("dance", 1));
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.MapVote, vote));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.MapVote, vote.AsSpan(0, vote.Length - 1)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.MapVote, MapVotePacket(true, float.NaN, 2f)));
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.MapVote, DemoLiveState.HiddenMapVote()));
        Assert.True(DemoLiveState.MapVoteHidden(DemoLiveState.HiddenMapVote()));
        Assert.False(DemoLiveState.MapVoteHidden(vote));

        byte[] status = CaStatus(2, 1);
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.GametypeStatus, status));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.GametypeStatus, status.AsSpan(0, status.Length - 1)));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.GametypeStatus, status.Concat(new byte[] { 0 }).ToArray()));
        Assert.False(DemoStateIndex.IsWellFormed(DemoStateChannel.GametypeStatus, new byte[] { 99, 0, 0 }));    // unknown mode
    }

    [Fact]
    public void A_Malformed_Recorded_Hud_Is_Dropped_And_The_Previous_One_Stands()
    {
        byte[] good = PlayerViewBlock(1, 90);
        byte[] bad = PlayerViewBlock(1, 10, respawn: float.NaN);
        using MemoryStream ms = Record(100, (t, rec) =>
            rec.RecordState(DemoStateChannel.PlayerView, t < 50 ? good : bad), keyframeInterval: 10f);
        var logs = new List<string>();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Log = logs.Add };
        pb.Advance(80 * TickDt);
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out byte[] held, out _));
        Assert.Equal(good, held);
        Assert.Single(logs, l => l.Contains("malformed"));
    }

    // =====================================================================================
    //  Older files keep playing
    // =====================================================================================

    [Fact]
    public void An_Older_V3_File_Without_The_New_Channels_Plays_With_No_Followed_Hud()
    {
        using MemoryStream ms = Record(200, (t, rec) => rec.RecordState(DemoStateChannel.Scoreboard, Scoreboard(t / 100, 0)));
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Seek(150 * TickDt);
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out _, out _));
        foreach (DemoStateChannel ch in new[] { DemoStateChannel.GametypeStatus, DemoStateChannel.ItemsTime,
                     DemoStateChannel.Waypoints, DemoStateChannel.MapVote })
            Assert.False(pb.TryGetState(ch, out _, out _));
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out _, out _));
        var ids = new List<int>();
        pb.CollectPlayerStateIds(DemoStateChannel.PlayerView, ids);
        Assert.Empty(ids);
    }

    [Fact]
    public void A_V2_File_Has_None_Of_The_New_State_And_Still_Plays()
    {
        using MemoryStream ms = WriteV2Fixture(200);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.True(pb.Seek(150 * TickDt));
        var into = new Dictionary<int, NetEntityState>();
        pb.CopyEntities(into, 0f);
        Assert.Equal(2, into.Count);
        Assert.False(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out _, out _));
        Assert.False(pb.TryGetState(DemoStateChannel.ItemsTime, out _, out _));
        Assert.False(pb.TryGetState(DemoStateChannel.GametypeStatus, out _, out _));
    }

    [Fact]
    public void A_Channel_From_A_Newer_Recorder_Is_Skipped_And_Everything_Else_Plays()
    {
        byte[] board = Scoreboard(2, 1);
        using MemoryStream ms = Record(200, (t, rec) =>
        {
            rec.RecordState((DemoStateChannel)77, new byte[] { 1, 2, 3 });
            rec.RecordState(DemoStateChannel.Scoreboard, board);
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(1, 100));
        });
        var logs = new List<string>();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Log = logs.Add };
        pb.Seek(150 * TickDt);
        Assert.True(pb.TryGetState(DemoStateChannel.Scoreboard, out _, out _));
        Assert.True(pb.TryGetPlayerState(DemoStateChannel.PlayerView, Replay(1), out _, out _));
        Assert.False(pb.TryGetState((DemoStateChannel)77, out _, out _));
        pb.Seek(10 * TickDt);
        pb.Seek(190 * TickDt);
        Assert.True(logs.Count(l => l.Contains("newer build")) <= 1); // said once per playback, never per frame
    }

    // =====================================================================================
    //  Following: the wire message and the host's rules
    // =====================================================================================

    [Fact]
    public void Replay_Follow_Wire_Round_Trips_And_Refuses_Hostile_Input()
    {
        var w = new BitWriter();
        ReplayFollowWire.Write(w, Replay(3), owned: true);
        byte[] packet = w.ToArray();
        Assert.Equal(ReplayFollowWire.ControlReplayFollow, packet[0]);
        Assert.Equal(1 + ReplayFollowWire.Length, packet.Length);
        var r = new BitReader(packet.AsSpan(1));
        Assert.True(ReplayFollowWire.TryRead(ref r, out int id, out bool owned));
        Assert.Equal(Replay(3), id);
        Assert.True(owned);

        w.Reset();
        ReplayFollowWire.Write(w, 0, owned: false);
        r = new BitReader(w.WrittenSpan[1..]);
        Assert.True(ReplayFollowWire.TryRead(ref r, out id, out owned));
        Assert.Equal(0, id);
        Assert.False(owned);

        // An id outside the recorded-player range is written as "nobody" and refused when read.
        w.Reset();
        ReplayFollowWire.Write(w, 3, owned: false);
        Assert.Equal(0, BitConverter.ToUInt16(w.WrittenSpan.Slice(1, 2)));

        static bool Read(params byte[] payload)
        {
            var rr = new BitReader(payload);
            return ReplayFollowWire.TryRead(ref rr, out _, out _);
        }
        ushort followable = (ushort)Replay(3);
        Assert.True(Read((byte)followable, (byte)(followable >> 8), 0));
        Assert.False(Read((byte)followable, (byte)(followable >> 8)));                 // short
        Assert.False(Read((byte)followable, (byte)(followable >> 8), 0, 0));           // long
        Assert.False(Read((byte)followable, (byte)(followable >> 8), 2));              // unknown flag bit
        Assert.False(Read(5, 0, 0));                                                    // a recorded-space id
        Assert.False(Read(0x00, 0x40, 0));                                              // 16384: not a player
        Assert.False(Read(0xFF, 0xFF, 1));
        Assert.False(Read());
    }

    [Fact]
    public void Follow_Tracker_Cycles_On_Presses_Leaves_An_Owned_Follow_Alone_And_Survives_Absence()
    {
        var t = new ReplayFollowTracker();
        int[] players = { Replay(1), Replay(2), Replay(5) };

        t.OnButtons(10, attack: true, attack2: false, players);       // press: the first player
        Assert.Equal(Replay(1), t.Chosen(10));
        t.OnButtons(10, attack: true, attack2: false, players);       // held: nothing more
        Assert.Equal(Replay(1), t.Chosen(10));
        t.OnButtons(10, attack: false, attack2: false, players);
        t.OnButtons(10, attack: true, attack2: false, players);       // next press: the next one
        Assert.Equal(Replay(2), t.Chosen(10));
        t.OnButtons(10, false, false, players);
        t.OnButtons(10, true, false, players);
        t.OnButtons(10, false, false, players);
        t.OnButtons(10, true, false, players);                        // wraps
        Assert.Equal(Replay(1), t.Chosen(10));
        t.OnButtons(10, false, attack2: true, players);               // +attack2: free flight
        Assert.Equal(0, t.Chosen(10));

        // A viewer's own camera owns its follow: buttons never move it.
        t.SetFromViewer(11, Replay(5), owned: true);
        t.OnButtons(11, true, false, players);
        t.OnButtons(11, false, true, players);
        Assert.Equal(Replay(5), t.Chosen(11));
        // An un-owned pick hands the buttons back.
        t.SetFromViewer(11, Replay(2), owned: false);
        t.OnButtons(11, false, false, players);
        t.OnButtons(11, true, false, players);
        Assert.Equal(Replay(5), t.Chosen(11));

        // Absent (a seek before their spawn): "not following" now, resumed when they return.
        Assert.Equal(0, t.Resolve(11, _ => false));
        Assert.Equal(Replay(5), t.Resolve(11, id => id == Replay(5)));

        // Not a recorded player: refused. Nobody to follow: 0. A viewer that left is forgotten.
        t.SetFromViewer(12, 42, owned: false);
        Assert.Equal(0, t.Chosen(12));
        t.OnButtons(13, true, false, Array.Empty<int>());
        Assert.Equal(0, t.Chosen(13));
        t.Remove(11);
        Assert.Equal(0, t.Chosen(11));
    }

    [Fact]
    public void A_Followed_Players_Hud_Survives_Into_The_Owner_Block_Layout()
    {
        // The replay host writes the recorded rings and inventory with the same Write the live owner block uses, so the
        // client's OwnerWeaponRings.Read / OwnerInventory.Read see exactly the recorded values.
        Assert.True(DemoPlayerView.TryRead(PlayerViewBlock(4, 66, rockets: 13, respawn: -12.5f, keys: 0x81), out int id,
            out DemoPlayerView v));
        Assert.Equal(4, id);
        var w = new BitWriter();
        v.Rings.Write(w);
        v.Inventory.Write(w);
        var r = new BitReader(w.WrittenSpan);
        OwnerWeaponRings rings = OwnerWeaponRings.Read(ref r);
        OwnerInventory inv = OwnerInventory.Read(ref r);
        Assert.Equal(0, r.Remaining);
        Assert.Equal(OwnerWeaponRings.None.HagarLoadMax, rings.HagarLoadMax);
        Assert.Equal(13f, inv.Rockets);
        Assert.Equal(4, inv.ItemFlags);
        Assert.Equal(66, v.Health);
        Assert.Equal(-12.5f, v.RespawnTime);
        Assert.Equal(0x81, v.PressedKeys);
        Assert.Equal(DemoLiveState.PlayerViewBlockBytes, PlayerViewBlock(4, 66).Length);
    }
}
