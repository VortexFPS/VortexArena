using System;
using System.Collections.Generic;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using VortexArena.Net.Replay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T78 recorder gaps × T80] The live state a match server now records (mode status, item timers, waypoints, map vote,
/// each player's HUD) reaches relay viewers with no relay-side code: the uplink sink encodes it with the recorder's
/// encoder, the relay buffers the frames, and both the shared live playback and a viewer's private DVR playback apply
/// it. Also: a player who leaves while the link is down is not resurrected by the next link's first keyframe.
/// </summary>
public partial class RelayUplinkTests
{
    private static byte[] HudBlock(int netId, int health)
    {
        var w = new BitWriter();
        new DemoPlayerView
        {
            Health = health, Armor = 0, WeaponId = 3, Rings = OwnerWeaponRings.None,
            Inventory = new OwnerInventory { Cells = 30 },
        }.Write(w, netId);
        return w.ToArray();
    }

    private static byte[] ItemsTable(float megaAt)
    {
        var w = new BitWriter();
        w.WriteByte(DemoLiveState.ControlItemsTime);
        w.WriteByte(1);
        w.WriteByte(1);
        w.WriteString("health_mega");
        w.WriteFloat(megaAt);
        return w.ToArray();
    }

    [Fact]
    public void Live_State_And_Every_Players_Hud_Pass_Through_The_Relay_To_Live_And_Dvr_Viewers()
    {
        var rig = new Rig();
        RelayViewers? viewers = null;
        var clock = new RelayLiveClock();
        rig.Ingest.StreamStarted = s => viewers = new RelayViewers(s.Buffer, clock);
        rig.Connect();

        for (int i = 0; i < 72 * 6; i++)
        {
            int t = rig.Tick++;
            rig.Uplink.Sink.RecordTick(TimeAt(t), SceneAt(t, 100000));
            rig.Uplink.Sink.RecordState(DemoStateChannel.ItemsTime, ItemsTable(t < 72 * 3 ? 40f : 80f));
            rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, HudBlock(1, t < 72 * 3 ? 100 : 25));
            rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView,
                t < 72 * 4 ? HudBlock(2, 90) : DemoLiveState.Tombstone(2));
            rig.Frame(simulate: false);
            viewers!.Tick(TickDt);
        }

        // The shared live playback: both kinds, the newest values, the player who left gone.
        Assert.True(viewers!.TryGetState(DemoStateChannel.ItemsTime, out byte[] items, out _));
        Assert.Equal(ItemsTable(80f), items);
        Assert.True(viewers.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(1), out byte[] hud, out _));
        Assert.True(DemoPlayerView.TryRead(hud, out _, out DemoPlayerView view));
        Assert.Equal(25, view.Health);
        Assert.Equal(30f, view.Inventory.Cells);
        Assert.False(viewers.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(2), out _, out _));
        var ids = new List<int>();
        viewers.CollectPlayerStateIds(DemoStateChannel.PlayerView, ids);
        Assert.Equal(new[] { DemoPlayback.RemapId(1) }, ids);
        Assert.Same(viewers.Live, viewers.StateIdentity);

        // A DVR viewer who rewinds sees the state at their own playhead, rebuilt from the keyframe before it.
        IReplayTimeline dvr = viewers.TimelineFor(7);
        Assert.True(dvr.Seek(1.5));
        var own = (IReplayStateSource)viewers.PrivateSourceFor(7)!;
        Assert.NotSame(viewers.Live, own.StateIdentity);
        Assert.True(own.TryGetState(DemoStateChannel.ItemsTime, out items, out _));
        Assert.Equal(ItemsTable(40f), items);
        Assert.True(own.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(1), out hud, out _));
        Assert.True(DemoPlayerView.TryRead(hud, out _, out view));
        Assert.Equal(100, view.Health);
        Assert.True(own.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(2), out _, out _));
    }

    [Theory]
    [InlineData(false, false)] // current uplink, no subsequent tick
    [InlineData(true, false)]  // older uplink, next timestamp
    [InlineData(true, true)]   // older uplink, final keyframe
    public void Split_Keyframes_Publish_The_Whole_Sticky_Set_At_Once(bool legacy, bool goodbye)
    {
        var rig = new Rig();
        rig.Connect();
        var sink = rig.Uplink.Sink;
        sink.RecordTick(TimeAt(0), SceneAt(0, 1000));
        sink.RecordState(DemoStateChannel.ItemsTime, ItemsTable(40));
        sink.RecordState(DemoStateChannel.PlayerView, HudBlock(1, 100));
        rig.Frame(simulate: false);
        using var viewers = new RelayViewers(rig.Ingest.Stream!, () => rig.Now);
        viewers.Tick(0);
        var gates = new ReplayViewerLive();
        var writer = new BitWriter();
        Assert.Equal(ReplayLiveAction.Send, ReplayLiveSend.ItemsTime(gates, viewers, writer));

        sink.RecordTick(TimeAt(72), SceneAt(72, 1000)); // re-emits both blocks, then updates them
        sink.RecordState(DemoStateChannel.ItemsTime, ItemsTable(80));
        sink.RecordState(DemoStateChannel.PlayerView, HudBlock(1, 25));
        var link = Assert.Single(LinksOf(rig.Net));
        if (legacy)
            sink.Drain(link.Outbox); // just the demo frames, no explicit boundary
        else
        {
            rig.Uplink.WindowBytes = 1; // even a window smaller than the keyframe must not split the group
            rig.Uplink.Pump(rig.Now);
        }

        foreach (byte[] packet in link.Outbox)
        {
            rig.Ingest.OnPacket(link.Peer, packet, rig.Now);
            rig.Ingest.Pump(rig.Now);
            viewers.Tick(1); // one datagram per poll, enough time for the live edge to reach it
            Assert.NotEqual(ReplayLiveAction.Clear, ReplayLiveSend.ItemsTime(gates, viewers, writer));
            Assert.True(viewers.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(1), out var hud, out _));
            Assert.True(DemoPlayerView.TryRead(hud, out _, out var view));
            Assert.Equal(viewers.Live!.Time == 0 ? 100 : 25, view.Health);
        }
        link.Outbox.Clear();
        if (legacy)
        {
            Assert.Equal(0, viewers.Live!.Time);
            if (goodbye)
                rig.Uplink.Close("done", rig.Now);
            else
            {
                sink.RecordTick(TimeAt(73), SceneAt(73, 1000));
                rig.Frame(simulate: false);
            }
            viewers.Tick(2);
        }
        Assert.True(viewers.Live!.Time >= 1);
        Assert.True(viewers.TryGetState(DemoStateChannel.ItemsTime, out var items, out _));
        Assert.Equal(ItemsTable(80), items);
        Assert.True(viewers.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(1), out var final, out _));
        Assert.True(DemoPlayerView.TryRead(final, out _, out var player));
        Assert.Equal(25, player.Health);
        Assert.Equal(goodbye, viewers.Drained);
    }

    [Fact]
    public void Losing_The_Link_Mid_Keyframe_Drains_Only_The_Last_Complete_Group()
    {
        var rig = new Rig();
        rig.Connect();
        var sink = rig.Uplink.Sink;
        sink.RecordTick(TimeAt(0), SceneAt(0, 1000));
        sink.RecordState(DemoStateChannel.ItemsTime, ItemsTable(40));
        rig.Frame(simulate: false);
        using var viewers = new RelayViewers(rig.Ingest.Stream!, () => rig.Now);
        viewers.Tick(0);

        sink.RecordTick(TimeAt(72), SceneAt(72, 1000));
        rig.Uplink.Pump(rig.Now);
        var link = Assert.Single(LinksOf(rig.Net));
        rig.Ingest.OnPacket(link.Peer, link.Outbox[0], rig.Now); // entity frame only
        rig.Net.Sever();
        rig.Now += RelayIngest.ResumeWindow + 1;
        rig.Ingest.Pump(rig.Now);
        viewers.Tick(2);
        Assert.True(viewers.Drained);
        AssertSameSet(SceneAt(0, 1000), Sample(viewers));
        Assert.True(viewers.TryGetState(DemoStateChannel.ItemsTime, out var items, out _));
        Assert.Equal(ItemsTable(40), items);
    }

    [Fact]
    public void Taps_After_The_Last_Uplink_Pump_Reach_Live_Once_But_Not_A_Paused_Viewer()
    {
        var rig = new Rig();
        rig.Connect();
        var sink = rig.Uplink.Sink;
        sink.RecordTick(TimeAt(0), SceneAt(0, 1000));
        sink.RecordState(DemoStateChannel.ItemsTime, ItemsTable(40));
        rig.Frame(simulate: false);
        using var viewers = new RelayViewers(rig.Ingest.Stream!, () => rig.Now);
        viewers.Tick(0);
        viewers.TimelineFor(1).Paused = true;
        var dvr = Assert.IsType<DemoPlayback>(viewers.PrivateSourceFor(1));

        // The main-thread pump can run between the worker's RecordTick and the rest of the taps.
        sink.RecordState(DemoStateChannel.ItemsTime, ItemsTable(80));
        sink.RecordEventPacket(EventAt(0), reliable: true);
        rig.Uplink.Close("done", rig.Now);
        viewers.Tick(TickDt);
        viewers.Tick(TickDt);
        Assert.True(viewers.Drained);
        Assert.True(viewers.TryGetState(DemoStateChannel.ItemsTime, out var items, out _));
        Assert.Equal(ItemsTable(80), items);
        Assert.Equal("tick 0", DemoEventIndex.ReadChatLine(Assert.Single(viewers.Live!.PendingEvents).Data));
        Assert.True(dvr.TryGetState(DemoStateChannel.ItemsTime, out var paused, out _));
        Assert.Equal(ItemsTable(40), paused);
        Assert.Empty(dvr.PendingEvents);
    }

    /// <summary>The PlayerView keys (and whether each is a tombstone) on the frames the relay received from
    /// <paramref name="from"/> on.</summary>
    private static List<(int Key, bool Tombstone)> PlayerViewFramesAfter(LoopbackUplink net, int from)
    {
        var keys = new List<(int, bool)>();
        for (int i = from; i < net.ToRelay.Count; i++)
        {
            byte[] d = net.ToRelay[i].Data;
            if (RelayCodec.PeekId(d) != RelayMessageId.Frame)
                continue;
            var r = new BitReader(d.AsSpan(1));
            Assert.True(RelayFeed.TryReadFrame(ref r, out DemoFrameType type, out _, out _, out byte[] payload));
            if (type != DemoFrameType.State)
                continue;
            (DemoStateChannel ch, byte[] block) = DemoFormat.DecodeStateFrame(payload);
            if (ch == DemoStateChannel.PlayerView)
                keys.Add((DemoLiveState.KeyOf(ch, block), DemoLiveState.IsTombstone(ch, block)));
        }
        return keys;
    }

    [Fact]
    public void A_Player_Who_Leaves_While_The_Link_Is_Down_Is_Not_In_The_Next_Links_First_Keyframe()
    {
        // The encoder holds player 2 from the first link; the link drops; player 2 leaves while it is down (the uplink
        // sink is not staging, so the tombstone cannot be written); the relink's forced keyframe re-emits the encoder's
        // sticky blocks. Without RelayUplinkSink's ForgetState, player 2's frozen HUD would come back with it.
        var rig = new Rig(keyframeIntervalSeconds: 600f); // the only keyframe after the blip is the relink's
        rig.Connect();
        rig.Frames(2);
        rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, HudBlock(1, 100));
        rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, HudBlock(2, 100));
        rig.Frames(2);
        Assert.Contains((2, false), PlayerViewFramesAfter(rig.Net, 0)); // the encoder now holds key 2
        RelayFrameBuffer buffer = rig.Ingest.Stream!.Buffer;
        buffer.Horizon = double.PositiveInfinity;
        using var live = new DemoPlayback(buffer.View);
        live.Advance(1);
        Assert.True(live.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(1), out _, out int version));
        Assert.True(live.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(2), out _, out _));

        rig.Net.Sever();
        rig.Frames(1);
        Assert.Equal(RelayUplinkPhase.Waiting, rig.Uplink.Phase);
        int deliveredBefore = rig.Net.ToRelay.Count;
        rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(2)); // left while down
        rig.Frames((int)(3 * TickRate)); // backoff passes, reconnects, the forced keyframe goes out
        Assert.Equal(RelayUplinkPhase.Streaming, rig.Uplink.Phase);

        List<(int Key, bool Tombstone)> after = PlayerViewFramesAfter(rig.Net, deliveredBefore);
        Assert.Contains((1, false), after);                 // the player still there is re-emitted
        Assert.DoesNotContain(after, k => k.Key == 2);      // the one who left is neither resurrected nor tombstoned

        // A viewer already on this timeline must see the same follow targets as one seeking in after the outage.
        live.Advance(5);
        Assert.True(live.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(1), out _, out int resumed));
        Assert.Equal(version, resumed);
        var ids = new List<int>();
        live.CollectPlayerStateIds(DemoStateChannel.PlayerView, ids);
        Assert.Equal(new[] { DemoPlayback.RemapId(1) }, ids);
        Assert.True(live.Seek(live.Time));
        Assert.False(live.TryGetPlayerState(DemoStateChannel.PlayerView, DemoPlayback.RemapId(2), out _, out _));
    }

    [Fact]
    public void A_Player_Who_Leaves_Before_The_First_Link_Is_Not_In_Its_First_Keyframe()
    {
        var rig = new Rig();
        rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, HudBlock(1, 100));
        rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, HudBlock(2, 100));
        rig.Uplink.Sink.RecordState(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(2)); // left before the link
        rig.Connect();
        rig.Frames(2);

        IDemoFrameSource feed = rig.Ingest.Stream!.Buffer.View;
        rig.Ingest.Stream.Buffer.Horizon = double.PositiveInfinity;
        var keys = new List<int>();
        long o = feed.FirstFrameOffset;
        while (feed.ReadFrameAt(ref o, out DemoFrame f))
            if (f.Type == DemoFrameType.State)
            {
                (DemoStateChannel ch, byte[] block) = DemoFormat.DecodeStateFrame(f.Payload);
                if (ch == DemoStateChannel.PlayerView)
                {
                    Assert.False(DemoLiveState.IsTombstone(ch, block)); // nothing to take back on a fresh link
                    keys.Add(DemoLiveState.KeyOf(ch, block));
                }
            }
        Assert.Equal(new[] { 1 }, keys);
    }

    private static byte[] EffectBundleWithHit(int targetId, float stamp)
    {
        var w = new BitWriter();
        w.WriteByte(DemoEventIndex.ControlEventBundle);
        w.WriteUShort(1);
        new AttachedDamageWire(targetId, 4, new System.Numerics.Vector3(1, 0, 20), 35, stamp, SpawnParity: false).Write(w);
        return w.ToArray();
    }

    [Fact]
    public void Attached_Damage_Passes_Through_The_Relay_Remapped_And_On_The_Relay_Clock()
    {
        var rig = new Rig();
        RelayViewers? viewers = null;
        rig.Ingest.StreamStarted = s => viewers = new RelayViewers(s.Buffer, new RelayLiveClock());
        rig.Connect();

        var events = new List<DemoEventPacket>();
        var entities = new Dictionary<int, NetEntityState>();
        float relayClock = 5000f; // the relay world's clock, far from the match server's
        double offsetAtDrain = double.NaN;
        for (int i = 0; i < 72 * 2; i++)
        {
            int t = rig.Tick++;
            rig.Uplink.Sink.RecordTick(TimeAt(t), SceneAt(t, 100000));
            if (t == 72)
                rig.Uplink.Sink.RecordEventPacket(EffectBundleWithHit(targetId: 2, stamp: TimeAt(t)), reliable: false);
            rig.Frame(simulate: false);
            viewers!.Tick(TickDt);
            relayClock += TickDt;
            viewers.CopyEntities(entities, relayClock);
            int before = events.Count;
            viewers.DrainEvents(events);
            if (events.Count > before && double.IsNaN(offsetAtDrain))
                offsetAtDrain = ((IReplayStateSource)viewers).ReplayClockOffset;
        }

        DemoEventPacket packet = Assert.Single(events, e => e.Data[0] == DemoEventIndex.ControlEventBundle);
        var r = new BitReader(packet.Data.AsSpan(1));
        Assert.Equal(1, r.ReadUShort());
        Assert.Equal(AttachedDamageWire.EffectRecordId, r.ReadUShort());
        AttachedDamageWire hit = AttachedDamageWire.Read(r.ReadBytes(r.ReadUShort()))!.Value;
        Assert.Equal(DemoPlayback.RemapId(2), hit.TargetId);            // into the relay's replay id space
        Assert.Equal(35, hit.Damage);
        Assert.True(offsetAtDrain > 1000.0);                              // the two clocks really differ
        Assert.Equal((float)(TimeAt(72) + offsetAtDrain), hit.SnapshotTime, 2); // on the relay world's clock
    }

    [Fact]
    public void A_Leave_On_The_Tick_The_Sink_Changes_Still_Reaches_The_Uplink()
    {
        // ServerNet's tap gets a new sink object whenever a recorder starts or stops beside the attached uplink
        // (DemoSinkFanOut.Combine). The uplink inside carries on; a player who leaves on that tick must still be
        // tombstoned there, or its keyframes re-emit the frozen HUD for the rest of the stream.
        var rig = new Rig(keyframeIntervalSeconds: 1f);
        rig.Connect();
        var views = new DemoPlayerViewRecorder();
        var hud = new DemoPlayerView { Health = 100, Rings = OwnerWeaponRings.None };
        IDemoSink sink = rig.Uplink.Sink;
        float now = 0f;
        void Tick(IDemoSink into, bool newSink, params int[] players)
        {
            int t = rig.Tick++;
            rig.Uplink.Sink.RecordTick(TimeAt(t), SceneAt(t, 100000));
            views.Begin(newSink);
            foreach (int id in players)
                views.Player(into, id, hud, now);
            views.End(into);
            now += TickDt;
            rig.Frame(simulate: false);
        }

        for (int i = 0; i < 10; i++)
            Tick(sink, newSink: false, 1, 2);
        var fanOut = DemoSinkFanOut.Combine(sink, new DemoRecorder(new System.IO.MemoryStream(), Header(), 1f));
        Tick(fanOut!, newSink: true, 1);           // a recorder starts and player 2 leaves, on the same tick
        int mark = rig.Net.ToRelay.Count;
        for (int i = 0; i < 72 * 2; i++)
            Tick(fanOut!, newSink: false, 1);      // past two keyframes

        List<(int Key, bool Tombstone)> all = PlayerViewFramesAfter(rig.Net, 0);
        Assert.Contains((2, true), all);
        Assert.DoesNotContain(PlayerViewFramesAfter(rig.Net, mark), k => k.Key == 2);
    }
}
