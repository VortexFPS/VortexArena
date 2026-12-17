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
/// [merge seam: T78 recorder gaps x T80 relay bar] A remote relay viewer drives its own DVR playhead with the control
/// bar (<see cref="RelayTimelineProxy"/> to the relay's per-viewer timeline). The recorded live state (item timers,
/// the followed player's HUD for the per-viewer owner block) must follow THAT playhead through every bar action: a
/// scrub back detaches onto the DVR and rebuilds the state there, a scrub to before the first recorded block takes the
/// panel down, and a go-live returns to the shared live playback and resends. The host picks the source exactly as
/// ServerNet.DemoLive.cs <c>ReplayStateFor</c> does (the viewer's private source, else the shared one).
/// </summary>
public class RelayBarLiveStateSeamTests
{
    private const int Peer = 7;
    private const int Total = 72 * 120;
    private const int ItemsFrom = 72 * 8;   // the item table is first recorded 8 s in
    private const int HurtFrom = 72 * 12;   // player 1's health drops from 100 to 25 at 12 s

    private sealed class Rig
    {
        public readonly RelayFrameBuffer Buffer = new(Header());
        public readonly RelayLiveClock Clock = new();
        public readonly RelayViewers Viewers;
        public readonly RelayTimelinePublisher Publisher;
        public readonly RelayTimelineProxy Proxy;
        public readonly List<RelayTimelinePacket> Packets = new();
        public readonly ReplayFollowTracker Follow = new();
        public readonly ReplayViewerLive Gates = new();
        public double Now = 100.0;
        private readonly DemoFrameEncoder _encoder;
        private readonly ReplayTriggerSchedule _triggers = new();
        private int _next;

        public Rig()
        {
            Viewers = new RelayViewers(Buffer, Clock) { DvrSeconds = 600, MaxDvrViewers = 4 };
            Publisher = new RelayTimelinePublisher(Viewers);
            _encoder = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(Buffer), TickRate, 1f);
            Proxy = new RelayTimelineProxy(RunOnRelay, () => Now);
        }

        /// <summary>What the relay host does with a viewer's client command (as RelayTimelineBarTests' rig).</summary>
        private void RunOnRelay(string line)
        {
            string[] argv = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (argv[0] == "demo_live")
            {
                Viewers.GoLive(Peer);
                return;
            }
            ReplayTimelineCommands.Run(argv, n => string.Join(' ', argv[n..]), Viewers.TimelineFor(Peer), _triggers, _ => { },
                () => Viewers.TakeRefusal(Peer) is { Length: > 0 } why ? why : null);
            Viewers.TakeRefusal(Peer);
        }

        public void Run(double seconds)
        {
            int frames = (int)Math.Round(seconds * TickRate);
            for (int i = 0; i < frames; i++)
            {
                if (_next < Total)
                {
                    int t = _next++;
                    _encoder.RecordTick(TimeAt(t), SceneAt(t, Total));
                    if (t >= ItemsFrom)
                        _encoder.RecordState(DemoStateChannel.ItemsTime, Items(t < HurtFrom ? 40f : 80f));
                    _encoder.RecordState(DemoStateChannel.PlayerView, Hud(1, t < HurtFrom ? 100 : 25));
                }
                Viewers.Tick(TickDt);
                Now += TickDt;
                Proxy.Pump();
                Packets.Clear();
                Publisher.Collect(Peer, Now, Packets);
                foreach (RelayTimelinePacket p in Packets)
                    Proxy.ApplyPacket(p.Data);
            }
        }

        /// <summary>ServerNet.DemoLive.cs ReplayStateFor: the viewer's private DVR playback, else the shared one.</summary>
        public IReplayStateSource Source => Viewers.PrivateSourceFor(Peer) as IReplayStateSource ?? Viewers;

        public int? FollowedHealth()
            => ReplayFollowView.Select(Source, Follow, Peer, out _) is { } v ? v.Health : null;

        public ReplayLiveAction ItemsSend(BitWriter w) => ReplayLiveSend.ItemsTime(Gates, Source, w);
    }

    private static byte[] Hud(int netId, int health)
    {
        var w = new BitWriter();
        new DemoPlayerView { Health = health, WeaponId = 3, Rings = OwnerWeaponRings.None }.Write(w, netId);
        return w.ToArray();
    }

    private static byte[] Items(float megaAt)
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
    public void The_Bar_s_Scrub_And_Go_Live_Move_The_Followed_Hud_And_Item_Timers_With_The_Viewer_s_Playhead()
    {
        var rig = new Rig();
        var w = new BitWriter(512);
        rig.Run(20.0);
        rig.Follow.SetFromViewer(Peer, DemoPlayback.RemapId(1), owned: false); // camera_follow on the relay

        // Live: the newest HUD and table.
        Assert.Equal(25, rig.FollowedHealth());
        Assert.Equal(ReplayLiveAction.Send, rig.ItemsSend(w));
        Assert.Equal(ReplayLiveAction.None, rig.ItemsSend(w));

        // The bar scrubs back 10 s (to about 10 s in): detached onto the DVR, which rebuilds the state there.
        Assert.True(rig.Proxy.Seek(rig.Proxy.LiveEdge - 10.0));
        rig.Run(0.2);
        Assert.True(rig.Viewers.IsDetached(Peer));
        Assert.Equal(100, rig.FollowedHealth());
        Assert.Equal(ReplayLiveAction.Send, rig.ItemsSend(w)); // a new source: resent, at the DVR's instant

        // Before the first recorded table (about 4 s in): the panel is taken down, once; the HUD is still recorded.
        Assert.True(rig.Proxy.Seek(rig.Proxy.LiveEdge - 16.0));
        rig.Run(0.2);
        Assert.Equal(ReplayLiveAction.Clear, rig.ItemsSend(w));
        Assert.Equal(ReplayLiveAction.None, rig.ItemsSend(w));
        Assert.Equal(100, rig.FollowedHealth());

        // LIVE: back on the shared playback, the newest state again.
        rig.Proxy.GoLive();
        rig.Run(0.3);
        Assert.False(rig.Viewers.IsDetached(Peer));
        Assert.True(rig.Proxy.AtLiveEdge);
        Assert.Equal(25, rig.FollowedHealth());
        Assert.Equal(ReplayLiveAction.Send, rig.ItemsSend(w));
    }

    [Fact]
    public void A_Bar_Step_And_Pause_On_The_Dvr_Keep_The_Followed_Hud_At_The_Viewer_s_Instant()
    {
        var rig = new Rig();
        rig.Run(20.0);
        rig.Follow.SetFromViewer(Peer, DemoPlayback.RemapId(1), owned: false);

        Assert.True(rig.Proxy.Seek(rig.Proxy.LiveEdge - 10.0));
        rig.Run(0.2);
        rig.Proxy.Paused = true;
        rig.Run(5.0); // the relay's live edge moves on; the paused viewer does not
        Assert.True(rig.Viewers.IsDetached(Peer));
        Assert.True(rig.Proxy.Paused);
        Assert.Equal(100, rig.FollowedHealth());

        // Step across the drop (paused, so one step at a time would take too long: a seek to just after it, then a
        // step): the HUD changes with the viewer's own playhead only.
        Assert.True(rig.Proxy.Seek(rig.Proxy.Time + 2.5));
        rig.Run(0.4);
        Assert.True(rig.Proxy.Step(1));
        rig.Run(0.1);
        Assert.True(rig.Viewers.IsDetached(Peer));
        Assert.Equal(25, rig.FollowedHealth());
    }
}
