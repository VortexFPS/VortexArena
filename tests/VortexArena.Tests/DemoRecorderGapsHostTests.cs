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
/// [T78 recorder gaps, review round] The replay host's half of the recorded live state, as ServerNet.DemoLive.cs drives
/// it through the Godot-free rules: whose HUD a viewer's owner block carries and what its spectatee field says
/// (<see cref="ReplayFollowView"/>), the per-viewer send gates for item timers, waypoints, the map vote and the mode
/// status (<see cref="ReplayLiveSend"/>, including the clear after a seek back), and the recorder's per-player HUD
/// bookkeeping (<see cref="DemoPlayerViewRecorder"/>: tombstones across a sink change, the rate limit).
/// </summary>
public partial class DemoFormatV3Tests
{
    private static Dictionary<int, NetEntityState> Copy(DemoPlayback pb, float replayTime)
    {
        var into = new Dictionary<int, NetEntityState>();
        pb.CopyEntities(into, replayTime);
        return into;
    }

    // =====================================================================================
    //  The owner block follows the followed player
    // =====================================================================================

    [Fact]
    public void Following_Switches_The_Owner_Block_Hud_And_Only_A_Host_Owned_Follow_Sets_The_Spectatee()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(1, 100, rockets: 10));
            if (t < 200)
                rec.RecordState(DemoStateChannel.PlayerView, PlayerViewBlock(2, 40, rockets: 3, respawn: -TimeOf(50), keys: 0x81));
            else
                rec.RecordState(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(2));
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        pb.Seek(100 * TickDt);
        Copy(pb, 1000f);
        double offset = pb.ReplayClockOffset;
        Assert.NotEqual(0.0, offset);

        var follow = new ReplayFollowTracker();
        var candidates = new List<int>();
        Assert.Null(ReplayFollowView.Select(pb, follow, 5, out int spectatee));   // following nobody: the viewer's own
        Assert.Equal(0, spectatee);

        // A relay / remote viewer's +attack: the host owns the follow, so the spectatee field names the player.
        Assert.True(follow.OnButtons(5, attack: true, attack2: false));
        pb.CollectPlayerStateIds(DemoStateChannel.PlayerView, candidates);
        follow.Cycle(5, candidates);
        DemoPlayerView one = ReplayFollowView.Select(pb, follow, 5, out spectatee)!.Value;
        Assert.Equal(100, one.Health);
        Assert.Equal(10f, one.Inventory.Rockets);
        Assert.Equal(Replay(1), spectatee);

        Assert.False(follow.OnButtons(5, false, false));
        Assert.True(follow.OnButtons(5, true, false));
        follow.Cycle(5, candidates);
        DemoPlayerView two = ReplayFollowView.Select(pb, follow, 5, out spectatee)!.Value;
        Assert.Equal(40, two.Health);
        Assert.Equal(3f, two.Inventory.Rockets);
        Assert.Equal(0x81, two.PressedKeys);
        Assert.Equal(DemoLiveState.RebaseSigned(-TimeOf(50), offset), two.RespawnTime);   // on the replay clock
        Assert.Equal(Replay(2), spectatee);

        // +attack2: back to free flight, the viewer's own HUD again.
        Assert.False(follow.OnButtons(5, false, attack2: true));
        Assert.Null(ReplayFollowView.Select(pb, follow, 5, out spectatee));
        Assert.Equal(0, spectatee);

        // A local replay's camera owns its follow: the HUD switches, the spectatee field stays "observing" (0 here),
        // so the client's crosshair, name tag and movement gates keep treating it as the free observer it is.
        follow.SetFromViewer(6, Replay(2), owned: true);
        Assert.Equal(40, ReplayFollowView.Select(pb, follow, 6, out spectatee)!.Value.Health);
        Assert.Equal(0, spectatee);
        follow.SetFromViewer(6, Replay(1), owned: true);
        Assert.Equal(100, ReplayFollowView.Select(pb, follow, 6, out spectatee)!.Value.Health);
        Assert.Equal(0, spectatee);

        // The followed player leaves (playhead past the tombstone): no HUD, the choice stands, and a seek back restores it.
        follow.SetFromViewer(7, Replay(2), owned: false);
        pb.Seek(250 * TickDt);
        Assert.Null(ReplayFollowView.Select(pb, follow, 7, out spectatee));
        Assert.Equal(0, spectatee);
        Assert.Equal(Replay(2), follow.Chosen(7));
        pb.Seek(150 * TickDt);
        Assert.Equal(40, ReplayFollowView.Select(pb, follow, 7, out spectatee)!.Value.Health);
        Assert.Equal(Replay(2), spectatee);

        // Not replaying a source with state: nothing.
        Assert.Null(ReplayFollowView.Select(null, follow, 7, out spectatee));
        Assert.Equal(0, spectatee);
    }

    [Fact]
    public void Follow_Buttons_Need_The_Candidate_List_Only_On_A_Press()
    {
        var follow = new ReplayFollowTracker();
        Assert.False(follow.OnButtons(1, false, false));      // idle viewers cost nothing
        Assert.True(follow.OnButtons(1, true, false));
        Assert.False(follow.OnButtons(1, true, false));       // held
        follow.SetFromViewer(2, Replay(3), owned: true);
        Assert.False(follow.OnButtons(2, true, false));       // owned: never cycles
        Assert.True(follow.IsOwned(2));
        Assert.False(follow.IsOwned(1));
        follow.Cycle(1, Array.Empty<int>());
        Assert.Equal(0, follow.Chosen(1));
    }

    // =====================================================================================
    //  Per-viewer send gates
    // =====================================================================================

    [Fact]
    public void Items_Time_Is_Sent_On_A_Change_Or_A_Drift_And_Cleared_Once_After_A_Seek_Back()
    {
        byte[] Table(int phase) => ItemsTimePacket(1, ("health_mega", TimeOf(phase * 100) + 30f));
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 100)
                rec.RecordState(DemoStateChannel.ItemsTime, Table(t < 200 ? 1 : 2));
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        var v = new ReplayViewerLive();
        var w = new BitWriter();

        pb.Seek(150 * TickDt);
        Copy(pb, 1000f);
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ItemsTime(v, pb, w));
        Assert.Equal(DemoLiveState.RebaseItemsTime(Table(1), pb.ReplayClockOffset), w.ToArray());
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ItemsTime(v, pb, w));          // unchanged: nothing
        Copy(pb, 1000.1f);                                                                  // paused 0.1 s: under the drift
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ItemsTime(v, pb, w));
        Copy(pb, 1001f);                                                                    // paused 1 s: resent, rebased
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ItemsTime(v, pb, w));
        Assert.Equal(DemoLiveState.RebaseItemsTime(Table(1), pb.ReplayClockOffset), w.ToArray());

        pb.Advance(80 * TickDt);                                                            // the change at 200
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ItemsTime(v, pb, w));

        pb.Seek(50 * TickDt);                                                               // before the first table
        Assert.Equal(ReplayLiveAction.Clear, ReplayLiveSend.ItemsTime(v, pb, w));
        Assert.Equal(new byte[] { DemoLiveState.ControlItemsTime, 0, 0 }, w.ToArray());
        Assert.True(DemoStateIndex.IsWellFormed(DemoStateChannel.ItemsTime, w.ToArray()));
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ItemsTime(v, pb, w));          // once
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.ItemsTime(new ReplayViewerLive(), pb, w)); // never shown: nothing
    }

    [Fact]
    public void Waypoints_Stream_While_Shown_Go_Empty_Once_And_Clear_After_A_Seek_Back()
    {
        byte[] Shown(int t) => WaypointsBody(0f, (7, new Vector3(t, 0, 0), "flag-carrier", false));
        byte[] none = WaypointsBody(0f);
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 100)
                rec.RecordState(DemoStateChannel.Waypoints, t < 200 ? Shown(t / 10) : none);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        var v = new ReplayViewerLive();
        var w = new BitWriter();
        uint seq = 0;

        pb.Seek(150 * TickDt);
        Copy(pb, 1000f);
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.Waypoints(v, pb, ++seq, w, out bool reliable));
        Assert.False(reliable);                                       // visible sprites: unreliable, every broadcast
        Assert.Equal(DemoLiveState.EncodeWaypoints(Shown(15), seq, pb.ReplayClockOffset), w.ToArray());
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.Waypoints(v, pb, ++seq, w, out _)); // again (carriers move)

        pb.Advance(60 * TickDt);                                      // the set goes empty at 200
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.Waypoints(v, pb, ++seq, w, out reliable));
        Assert.True(reliable);
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.Waypoints(v, pb, seq + 1, w, out _)); // empty: once

        pb.Seek(150 * TickDt);
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.Waypoints(v, pb, ++seq, w, out _));
        pb.Seek(50 * TickDt);                                         // before any recorded sprite set
        Assert.Equal(ReplayLiveAction.Clear, ReplayLiveSend.Waypoints(v, pb, ++seq, w, out reliable));
        Assert.True(reliable);
        Assert.Equal(DemoLiveState.EncodeWaypoints(none, seq, 0.0), w.ToArray());
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.Waypoints(v, pb, seq + 1, w, out _));
    }

    [Fact]
    public void The_Map_Vote_Is_Resent_At_The_Live_Cadence_And_Hidden_After_A_Seek_Back()
    {
        byte[] vote = MapVotePacket(true, TimeOf(200), TimeOf(200) + 20f, ("dance", 2));
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 200)
                rec.RecordState(DemoStateChannel.MapVote, vote);
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true) { Interpolate = false };
        var v = new ReplayViewerLive();
        var w = new BitWriter();

        pb.Seek(250 * TickDt);
        Copy(pb, 1000f);
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.MapVote(v, pb, now: 10.0, w));
        Assert.Equal(DemoLiveState.RebaseMapVote(vote, pb.ReplayClockOffset), w.ToArray());
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.MapVote(v, pb, now: 10.2, w));
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.MapVote(v, pb, now: 10.5, w));

        pb.Seek(100 * TickDt);
        Assert.Equal(ReplayLiveAction.Clear, ReplayLiveSend.MapVote(v, pb, now: 11.0, w));
        Assert.Equal(DemoLiveState.HiddenMapVote(), w.ToArray());
        Assert.Equal(ReplayLiveAction.None, ReplayLiveSend.MapVote(v, pb, now: 12.0, w));
    }

    [Fact]
    public void A_Dvr_Viewers_Source_Change_Resends_Even_At_The_Same_Version()
    {
        byte[] table = ItemsTimePacket(1, ("strength", 50f));
        MemoryStream Make() => Record(100, (t, rec) => rec.RecordState(DemoStateChannel.ItemsTime, table));
        using MemoryStream a = Make(), b = Make();
        using var pa = new DemoPlayback(a, leaveOpen: true);
        using var pbb = new DemoPlayback(b, leaveOpen: true);
        var v = new ReplayViewerLive();
        var w = new BitWriter();
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ItemsTime(v, pa, w));
        Assert.True(pa.TryGetState(DemoStateChannel.ItemsTime, out _, out int va));
        Assert.True(pbb.TryGetState(DemoStateChannel.ItemsTime, out _, out int vb));
        Assert.Equal(va, vb);                                          // both number from 1
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ItemsTime(v, pbb, w)); // a different playback: sent again
    }

    [Fact]
    public void The_Mode_Status_Is_The_Recorded_Block_Or_Cleared_Before_It()
    {
        using MemoryStream ms = Record(300, (t, rec) =>
        {
            if (t >= 100)
                rec.RecordState(DemoStateChannel.GametypeStatus, CaStatus(2, 3));
        });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var w = new BitWriter();
        pb.Seek(150 * TickDt);
        ReplayLiveSend.ModeStatus(pb, w);
        Assert.Equal(new List<int> { Replay(3) }, CaEliminated(w.ToArray()));
        uint recordedHash = GametypeStatusBlock.Hash(w.WrittenSpan);

        pb.Seek(50 * TickDt);
        ReplayLiveSend.ModeStatus(pb, w);
        Assert.Equal(new byte[] { (byte)GametypeStatusBlock.Kind.None }, w.ToArray());
        Assert.NotEqual(recordedHash, GametypeStatusBlock.Hash(w.WrittenSpan)); // the snapshot's hash gate sends it
        ReplayLiveSend.ModeStatus(null, w);
        Assert.Equal(new byte[] { 0 }, w.ToArray());
    }

    [Fact]
    public void The_Cleared_Mode_Status_Keeps_Every_Client_Aligned_And_Clears_On_This_One()
    {
        // In a snapshot the block sits between other fields: an older client reads exactly its mode byte too.
        var w = new BitWriter();
        w.WriteBool(true);
        GametypeStatusBlock.WriteCleared(w);
        w.WriteUShort(0xBEEF);

        var older = new BitReader(w.WrittenSpan);
        Assert.True(older.ReadBool());
        Assert.Null(GametypeStatusBlock.Deserialize(ref older));
        Assert.Equal(0xBEEF, older.ReadUShort());
        Assert.False(older.BadRead);

        var current = new BitReader(w.WrittenSpan);
        Assert.True(current.ReadBool());
        Assert.Null(GametypeStatusBlock.Deserialize(ref current, out bool cleared));
        Assert.True(cleared);
        Assert.Equal(0xBEEF, current.ReadUShort());

        var real = new BitReader(CaStatus(1, 2));
        Assert.NotNull(GametypeStatusBlock.Deserialize(ref real, out cleared));
        Assert.False(cleared);
        var empty = new BitReader(ReadOnlySpan<byte>.Empty);
        Assert.Null(GametypeStatusBlock.Deserialize(ref empty, out cleared));
        Assert.False(cleared);                                         // a short read is not a clear
    }

    // =====================================================================================
    //  The recorder's per-player HUD bookkeeping
    // =====================================================================================

    private sealed class StateLog : IDemoSink
    {
        public readonly List<(int Key, bool Tombstone, byte[] Block)> Views = new();
        public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities) { }
        public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable) { }
        public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block)
        {
            if (channel == DemoStateChannel.PlayerView)
                Views.Add((DemoLiveState.KeyOf(channel, block), DemoLiveState.IsTombstone(channel, block), block.ToArray()));
        }
    }

    private static DemoPlayerView Hud(int health, float charge = 0f, int keys = 0)
        => new()
        {
            Health = health, Armor = 10, WeaponId = 2, PressedKeys = keys,
            Rings = new OwnerWeaponRings { VortexCharge = charge, ClipSize = -1f },
            Inventory = new OwnerInventory { Cells = 20 },
        };

    [Fact]
    public void A_Player_Who_Leaves_On_The_Tick_The_Sink_Changes_Is_Still_Tombstoned()
    {
        var rec = new DemoPlayerViewRecorder();
        var first = new StateLog();
        rec.Begin(newSink: true);
        rec.Player(first, 1, Hud(100), 0f);
        rec.Player(first, 2, Hud(100), 0f);
        rec.End(first);
        Assert.Equal(new[] { 1, 2 }, first.Views.Select(v => v.Key));

        var second = new StateLog();                 // a recorder started: a new fan-out object, same uplink inside
        rec.Begin(newSink: true);
        rec.Player(second, 1, Hud(100), TickDt);     // player 2 left on this very tick
        rec.End(second);
        Assert.Contains((1, false), second.Views.Select(v => (v.Key, v.Tombstone)));   // a new sink gets every HUD at once
        Assert.Contains((2, true), second.Views.Select(v => (v.Key, v.Tombstone)));

        var third = new StateLog();
        rec.Begin(newSink: false);
        rec.Player(third, 1, Hud(100), 2 * TickDt);
        rec.End(third);
        Assert.DoesNotContain(third.Views, v => v.Key == 2); // tombstoned once
    }

    [Fact]
    public void Fast_Changing_Hud_Fields_Are_Rate_Limited_And_Everything_Else_Is_Immediate()
    {
        var rec = new DemoPlayerViewRecorder();
        var log = new StateLog();
        float now = 0f;
        void Tick(DemoPlayerView hud)
        {
            rec.Begin(newSink: false);
            rec.Player(log, 1, hud, now);
            rec.End(log);
            now += TickDt;
        }

        // A Vortex charging over one second: 72 ticks of a new charge each, written at most every 50 ms.
        for (int i = 0; i < 72; i++)
            Tick(Hud(100, charge: i / 72f, keys: i % 2));
        int charging = log.Views.Count;
        Assert.InRange(charging, 15, 25);

        // A hit: written on the tick it lands, inside the interval.
        log.Views.Clear();
        Tick(Hud(70, charge: 1f, keys: 0));
        Assert.Single(log.Views);
        Assert.True(DemoPlayerView.TryRead(log.Views[0].Block, out _, out DemoPlayerView hit));
        Assert.Equal(70, hit.Health);

        // The settled value always lands once the interval has passed.
        log.Views.Clear();
        Tick(Hud(70, charge: 0.25f));                    // held back (charge only, inside the interval)
        Assert.Empty(log.Views);
        for (int i = 0; i < 5; i++)
            Tick(Hud(70, charge: 0.25f));
        Assert.Single(log.Views);
        Assert.True(DemoPlayerView.TryRead(log.Views[0].Block, out _, out DemoPlayerView settled));
        Assert.Equal(0.25f, settled.Rings.VortexCharge);

        Assert.True(DemoPlayerViewRecorder.SameDiscrete(Hud(1, charge: 0.1f, keys: 3), Hud(1, charge: 0.9f, keys: 0)));
        Assert.False(DemoPlayerViewRecorder.SameDiscrete(Hud(1), Hud(2)));
    }

    // =====================================================================================
    //  A pre-2026-12-17 reader meeting a new recording
    // =====================================================================================

    [Fact]
    public void An_Older_Reader_Sees_The_New_Channels_As_Unknown_And_Raw_Attached_Damage_As_A_Well_Formed_Hit()
    {
        // An older v3 reader's IsWellFormed has no case for channels 5-9 and drops them (its default is false);
        // they are all past the last channel it knew, and no new frame type was added.
        foreach (DemoStateChannel ch in new[] { DemoStateChannel.GametypeStatus, DemoStateChannel.ItemsTime,
                     DemoStateChannel.Waypoints, DemoStateChannel.MapVote, DemoStateChannel.PlayerView })
            Assert.True(ch > DemoStateChannel.RadarLinks);

        // It forwards an effect bundle's attached-damage record as recorded: target in the RECORDING's id space and a
        // stamp on the recording's clock. The record itself stays well formed for an older client, which then holds
        // the hit until its server time reaches the stamp or the hit's lifetime (cl_damageeffect_lifetime_max, 6 s by
        // default) runs out, and drops it when the id names no player model in that world (AttachedDamageEffects).
        // Documented in the spec (§5) as a known, bounded degradation, not a crash or a misattribution.
        byte[] raw = EffectBundleWithHit(targetId: 2, stamp: TimeOf(40));
        AttachedDamageWire hit = ReadHit(raw);
        Assert.Equal(2, hit.TargetId);
        Assert.Equal(TimeOf(40), hit.SnapshotTime);
        Assert.True(hit.TargetId < DemoFormat.ReplayPlayerIdOffset); // never a remapped (replay-space) player id
    }
}
