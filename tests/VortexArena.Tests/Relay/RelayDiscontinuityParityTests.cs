using System;
using System.Collections.Generic;
using VortexArena.Net;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using VortexArena.Net.Replay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>
/// [T76 x T80] A relay viewer's DVR jumps reach the viewer's client through the SAME discontinuity path as a local
/// replay's: the marker a seek raises, the client gate (opened by the relay's handshake flag instead of hosting the
/// replay), ReplayPresentationReset (clear, cut, rebuild), and the camera's TimelineDiscontinuity on the active
/// director. The sink here does what NetGame's ReplayPresentationSink does at this level: it records ClearTransients
/// and forwards CameraCut to a CameraDirectorCore, as the Godot client forwards it to CameraDirectorHost.
/// </summary>
public class RelayDiscontinuityParityTests
{
    private const int Total = 72 * 60;

    private sealed class Rig
    {
        public readonly RelayFrameBuffer Buffer = new(Header());
        public readonly RelayLiveClock Clock = new();
        public readonly RelayViewers Viewers;
        private readonly DemoFrameEncoder _encoder;
        private int _next;

        public Rig(double delay)
        {
            Clock.Delay = delay;
            Viewers = new RelayViewers(Buffer, Clock) { DvrSeconds = 600, MaxDvrViewers = 4 };
            _encoder = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(Buffer), TickRate, 1f);
        }

        public void Run(double seconds)
        {
            int frames = (int)Math.Round(seconds * TickRate);
            for (int i = 0; i < frames; i++)
            {
                if (_next < Total)
                {
                    _encoder.RecordTick(TimeAt(_next), SceneAt(_next, Total));
                    if (_next % 9 == 0)
                        _encoder.RecordEventPacket(EventAt(_next), reliable: true);
                    _next++;
                }
                Viewers.Tick(TickDt);
            }
        }
    }

    /// <summary>A director that counts the jumps it is told about.</summary>
    private sealed class CountingDirector : ICameraDirector
    {
        public int Jumps;
        public string Name => "counting";
        public bool IsTimePure => false;
        public bool WantsCut => false;
        public bool IsFirstPerson => false;
        public void Enter(in CameraContext ctx, ViewPose? from) { }
        public void Exit() { }
        public ViewPose? Evaluate(in CameraContext ctx) => new ViewPose(default, default);
        public void OnTimelineDiscontinuity() => Jumps++;
    }

    /// <summary>One viewer's client: ClientNet's gate and NetGame.OnReplayDiscontinuity's reset, over a recording sink.</summary>
    private sealed class Client : IReplayPresentationSink
    {
        private readonly bool _hostsReplay, _announced;
        private readonly ReplayPresentationReset _reset = new();
        public readonly CameraDirectorCore Camera = new();
        public readonly CountingDirector Director = new();
        public readonly List<string> Calls = new();

        public Client(bool hostsReplay, bool serverAnnouncedReplay)
        {
            _hostsReplay = hostsReplay;
            _announced = serverAnnouncedReplay;
            Camera.Register(Director);
            var ctx = new CameraContext(0, 0f, EmptyEntitySampler.Instance, NullWorldQuery.Instance);
            Camera.Activate(Director.Name, CameraTransition.Cut, ctx);
            Camera.Update(ctx);
        }

        /// <summary>What ClientNet does with a received packet: the marker gate, decode, then the reset.</summary>
        public void Receive(IEnumerable<DemoEventPacket> packets)
        {
            foreach (DemoEventPacket p in packets)
            {
                if (p.Data.Length == 0 || p.Data[0] != ReplayDiscontinuityWire.ControlReplayDiscontinuity)
                    continue;
                if (!ReplayDiscontinuityPolicy.ViewerAcceptsMarkers(_hostsReplay, _announced))
                    continue;
                if (ReplayDiscontinuityWire.Decode(p.Data) is { } marker)
                    _reset.Apply(marker, this);
            }
        }

        public void ClearTransients(ReplayDiscontinuityKind kind) => Calls.Add($"clear {kind}");
        public void CameraCut()
        {
            Calls.Add("cut");
            Camera.NotifyTimelineDiscontinuity(); // NetGame: _cameraHost.TimelineDiscontinuity() → Core
        }
        public void RebuildPacket(byte[] packet, float ageSeconds) => Calls.Add("rebuild");
        public void RebuildFinished(in ReplayDiscontinuity discontinuity) => Calls.Add($"finished {discontinuity.Kind}");
    }

    private static List<DemoEventPacket> Drain(IReplayEntitySource s)
    {
        var list = new List<DemoEventPacket>();
        s.DrainEvents(list);
        return list;
    }

    [Fact]
    public void A_Dvr_Seek_Takes_The_Local_Replays_Path_On_The_Viewers_Client()
    {
        var rig = new Rig(delay: 0);
        rig.Run(20.0);

        // The local replay: a DemoPlayback the viewer's own process hosts, over the same frames, seeked to 5 s.
        using var local = new DemoPlayback(rig.Buffer.View);
        Assert.True(local.AlignTo(rig.Viewers.Live!.Time));
        Drain(local);
        var localClient = new Client(hostsReplay: true, serverAnnouncedReplay: false);
        Assert.True(((IReplayTimeline)local).Seek(5.0));
        localClient.Receive(Drain(local));

        // The relay viewer: the same seek on their own DVR timeline, drained as ServerNet routes it to that peer.
        var relayClient = new Client(hostsReplay: false, serverAnnouncedReplay: true);
        Assert.True(rig.Viewers.TimelineFor(7).Seek(5.0));
        var routed = Drain(rig.Viewers.PrivateSourceFor(7)!);
        rig.Viewers.DrainPeerPackets(7, routed);
        relayClient.Receive(routed);

        Assert.Contains("clear Seek", localClient.Calls);
        Assert.Contains("cut", localClient.Calls);
        Assert.Equal(localClient.Calls, relayClient.Calls); // clear, cut, the same rebuild records, finished
        Assert.Equal(1, localClient.Director.Jumps);
        Assert.Equal(1, relayClient.Director.Jumps);

        // A live-play server (no announcement) never gets that far: the gate drops the marker.
        var player = new Client(hostsReplay: false, serverAnnouncedReplay: false);
        Assert.True(rig.Viewers.TimelineFor(8).Seek(4.0));
        player.Receive(Drain(rig.Viewers.PrivateSourceFor(8)!));
        Assert.Empty(player.Calls);
        Assert.Equal(0, player.Director.Jumps);
    }

    [Fact]
    public void Every_Kind_Of_Dvr_Jump_Clears_And_Cuts_The_Viewer_Once()
    {
        var rig = new Rig(delay: 0);
        rig.Viewers.DvrSeconds = 30;
        rig.Run(20.0);
        var client = new Client(hostsReplay: false, serverAnnouncedReplay: true);
        IReplayTimeline t = rig.Viewers.TimelineFor(3);
        void Flush()
        {
            var routed = rig.Viewers.PrivateSourceFor(3) is { } own ? Drain(own) : new List<DemoEventPacket>();
            rig.Viewers.DrainPeerPackets(3, routed);
            client.Receive(routed);
        }

        int cuts = 0;
        void Expect(string what)
        {
            Flush();
            int now = client.Calls.FindAll(c => c == "cut").Count;
            Assert.True(now == cuts + 1, $"{what}: {now - cuts} camera cuts (want 1); calls: {string.Join(", ", client.Calls)}");
            Assert.Equal(now, client.Director.Jumps);
            cuts = now;
        }

        Assert.True(t.Seek(8.0)); Expect("seek");
        Assert.True(t.Step(-5)); Expect("backward step");
        Assert.True(t.Seek(2.0)); Expect("seek back");
        Assert.True(t.Seek(1e6)); Expect("seek past the edge = go live (the relay's jump marker)");
        Assert.False(rig.Viewers.IsDetached(3));

        // Paused longer than the DVR window: the relay moves the viewer to the oldest instant it holds, with a Seek.
        t.Paused = true;
        Flush();
        cuts = client.Calls.FindAll(c => c == "cut").Count;
        rig.Run(40.0);
        Expect("evicted from under a pause");
        Assert.All(client.Calls.FindAll(c => c.StartsWith("clear", StringComparison.Ordinal)),
            c => Assert.True(ReplayDiscontinuityPolicy.ClearsTransients(Enum.Parse<ReplayDiscontinuityKind>(c[6..]))));
    }
}
