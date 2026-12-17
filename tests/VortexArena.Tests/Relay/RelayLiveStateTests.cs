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

    [Fact]
    public void A_Player_Who_Leaves_While_The_Link_Is_Down_Is_Not_In_The_Next_Links_First_Keyframe()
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
}
