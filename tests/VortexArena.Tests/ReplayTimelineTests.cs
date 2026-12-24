using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T76] replay-core part 2 — the "same picture after any seek" guarantee and the scriptable timeline
/// (planning/demo-features-2026-12-16.md, spec §7): <see cref="IReplayTimeline"/> semantics on
/// <see cref="DemoPlayback"/>, every discontinuity kind and its networked marker, the rebuild window reproducing
/// linear playback's kill feed, the viewer-side applier (ClearTransients per kind), the console-command parsers,
/// <c>demo_at</c> firing exactly once per forward crossing and re-arming after going back, the speed ladder and the
/// replay key layer.
/// </summary>
public class ReplayTimelineTests
{
    private const float TickRate = 72f;
    private const float TickDt = 1f / TickRate;
    private const float T0 = 10f;

    private static DemoHeaderInfo Header() => new()
    {
        BuildParity = 0xC0FFEE,
        TickRate = TickRate,
        MapName = "catharsis",
        Gametype = "dm",
    };

    private static NetEntityState Player(int id, Vector3 origin) => new()
    {
        EntNum = id, Kind = NetEntityKind.Player, ModelIndex = 3, Origin = origin, Health = 100,
        Model = "models/player/erebus.iqm",
    };

    private static float TimeOf(int tick) => T0 + tick * TickDt;

    private static MemoryStream Record(int ticks, Action<int, DemoRecorder>? events = null, float keyframeInterval = 1f)
    {
        var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), keyframeInterval, leaveOpen: true);
        for (int t = 0; t < ticks; t++)
        {
            rec.RecordTick(TimeOf(t), new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(t * 4f, 0, 16)) });
            events?.Invoke(t, rec);
        }
        rec.Stop();
        ms.Position = 0;
        return ms;
    }

    private static float WalkerTick(DemoPlayback pb)
    {
        var into = new Dictionary<int, NetEntityState>();
        pb.CopyEntities(into, 0f);
        return into[DemoPlayback.RemapId(1)].Origin.X / 4f;
    }

    /// <summary>A NetControl.ReliableBundle with one MSG_INFO notification whose text is <paramref name="text"/>.</summary>
    private static byte[] Notification(string text)
    {
        var w = new BitWriter();
        w.WriteByte(DemoEventIndex.ControlReliableBundle);
        w.WriteUShort(1);
        w.WriteUShort(0);                  // notification id
        w.WriteByte((byte)MsgType.Info);
        w.WriteString(text);
        w.WriteByte(0);                    // no string args
        w.WriteByte(0);                    // no float args
        return w.ToArray();
    }

    private static string NotificationText(byte[] packet)
    {
        var r = new BitReader(packet);
        Assert.Equal(DemoEventIndex.ControlReliableBundle, r.ReadByte());
        Assert.Equal(1, r.ReadUShort());
        r.ReadUShort();
        r.ReadByte();
        return r.ReadString();
    }

    private static readonly byte[] Effect = { DemoEventIndex.ControlEventBundle, 0, 0 };
    private static readonly byte[] Sound = { DemoEventIndex.ControlSoundBundle, 0, 0 };

    private static List<ReplayDiscontinuityMarker> DrainMarkers(DemoPlayback pb, List<DemoEventPacket>? recorded = null)
    {
        var all = new List<DemoEventPacket>();
        pb.DrainEvents(all);
        var markers = new List<ReplayDiscontinuityMarker>();
        foreach (DemoEventPacket e in all)
        {
            if (e.Data[0] == ReplayDiscontinuityWire.ControlReplayDiscontinuity)
            {
                Assert.True(e.Reliable);
                markers.Add(Assert.IsType<ReplayDiscontinuityMarker>(ReplayDiscontinuityWire.Decode(e.Data)));
            }
            else
            {
                recorded?.Add(e);
            }
        }
        return markers;
    }

    // ---------------------------------------------------------------------------------------------
    //  IReplayTimeline semantics
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Timeline_Reports_Time_Duration_And_Tick()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline tl = pb;
        Assert.Equal(0.0, tl.Time);
        Assert.Equal(287 * TickDt, tl.Duration, 4);
        Assert.Equal(1.0 / TickRate, tl.TickSeconds, 9);
        Assert.Equal(1f, tl.Speed);
        pb.Advance(1.0);
        Assert.Equal(1.0, tl.Time, 9);
        Assert.Equal(0, tl.DiscontinuityGeneration); // forward play is continuous
    }

    [Fact]
    public void Seek_Clamps_Refuses_NonFinite_And_Numbers_Each_Jump()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline tl = pb;
        var seen = new List<ReplayDiscontinuity>();
        tl.Discontinuity += seen.Add;

        Assert.False(tl.Seek(double.NaN));
        Assert.Empty(seen);
        Assert.True(tl.Seek(1000));
        Assert.Equal(tl.Duration, tl.Time, 6);
        Assert.True(tl.EndReached);
        Assert.True(tl.Seek(-5));
        Assert.Equal(0.0, tl.Time);

        Assert.Equal(2, seen.Count);
        Assert.Equal(new[] { 1, 2 }, seen.Select(d => d.Generation));
        Assert.All(seen, d => Assert.Equal(ReplayDiscontinuityKind.Seek, d.Kind));
        Assert.Equal(tl.Duration, seen[0].ToSeconds, 6);
        Assert.Equal(tl.Duration, seen[1].FromSeconds, 6);
        Assert.Equal(2, tl.DiscontinuityGeneration);
    }

    [Fact]
    public void SetSpeed_Zero_Pauses_Keeping_The_Rate_And_NonZero_Plays()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline tl = pb;
        tl.SetSpeed(2f);
        tl.SetSpeed(0f);
        Assert.True(tl.Paused);
        Assert.Equal(2f, tl.Speed);
        pb.Advance(1.0);
        Assert.Equal(0.0, tl.Time);

        tl.SetSpeed(0.5f);          // "play at 0.5×" from a paused frame
        Assert.False(tl.Paused);
        pb.Advance(1.0);
        Assert.Equal(0.5, tl.Time, 9);

        tl.SetSpeed(float.NaN);     // ignored
        Assert.Equal(0.5f, tl.Speed);
        tl.SetSpeed(100f);          // clamped
        Assert.Equal(DemoPlayback.MaxSpeed, tl.Speed);
    }

    [Fact]
    public void Negative_Speed_From_A_Paused_Frame_Rewinds()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline tl = pb;
        pb.Advance(2.0);
        tl.Paused = true;
        tl.SetSpeed(-1f);
        Assert.False(tl.Paused);
        pb.Advance(0.5);
        Assert.Equal(1.5, tl.Time, 6);
    }

    [Fact]
    public void Step_Forward_Pauses_Lands_On_Ticks_And_Fires_Crossed_Events()
    {
        using MemoryStream ms = Record(288, (t, rec) => { if (t == 73) rec.RecordEventPacket(Notification("frag"), reliable: true); });
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline tl = pb;
        pb.Advance(1.0 + 0.3 * TickDt);    // mid-tick, just past tick 72
        DrainMarkers(pb);

        Assert.True(tl.Step(1));
        Assert.True(tl.Paused);
        Assert.Equal(TimeOf(73) - (double)T0, tl.Time); // from the NEAREST boundary (72), one tick on
        Assert.Equal(73f, WalkerTick(pb), 3);
        var recorded = new List<DemoEventPacket>();
        Assert.Empty(DrainMarkers(pb, recorded)); // forward steps are continuous: no marker…
        Assert.Equal("frag", NotificationText(Assert.Single(recorded).Data)); // …and their events fire
        Assert.Equal(0, tl.DiscontinuityGeneration);

        Assert.True(tl.Step(5));
        Assert.Equal(78f, WalkerTick(pb), 3);
        Assert.False(tl.Step(0));          // 0 only pauses
        Assert.True(tl.Paused);
    }

    [Fact]
    public void Step_Backward_Is_A_Step_Discontinuity_On_Tick_Boundaries()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        IReplayTimeline tl = pb;
        pb.Advance(2.0 - 0.2 * TickDt);    // just before tick 144
        var seen = new List<ReplayDiscontinuity>();
        tl.Discontinuity += seen.Add;

        Assert.True(tl.Step(-3));
        Assert.True(tl.Paused);
        Assert.Equal(141f, WalkerTick(pb), 3);
        ReplayDiscontinuity d = Assert.Single(seen);
        Assert.Equal(ReplayDiscontinuityKind.Step, d.Kind);
        Assert.Equal(TimeOf(141) - (double)T0, d.ToSeconds);
        Assert.Equal(ReplayDiscontinuityKind.Step, Assert.Single(DrainMarkers(pb)).Discontinuity.Kind);

        tl.Seek(0);
        seen.Clear();
        Assert.False(tl.Step(-1));         // nothing before the start: no move, no discontinuity
        Assert.Empty(seen);
    }

    [Fact]
    public void Step_Stops_Before_The_Next_Millisecond_Tick_And_Its_Events()
    {
        using var ms = new MemoryStream();
        float[] times = { 4095f, 4096f, 4096.001f, 4096.002f };
        var previous = new Dictionary<int, NetEntityState>();
        using (var writer = new DemoFormat.Writer(ms, Header(), leaveOpen: true))
        {
            for (int i = 0; i < times.Length; i++)
            {
                var set = new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(i * 4, 0, 0)) };
                if (i is 0 or 2)
                    writer.WriteKeyframe((uint)i, times[i], set);
                else
                    writer.WriteSnapshotDelta((uint)i, times[i], set, previous);
                writer.WriteEventPacket((uint)i, times[i], Notification($"frame {i}"), reliable: true);
                previous = set;
            }
        }
        ms.Position = 0;
        using var pb = new DemoPlayback(ms);
        for (int i = 1; i < times.Length; i++)
        {
            Assert.True(pb.Step(1));
            Assert.Equal(times[i] - times[0], pb.Time);
            Assert.Equal(i, WalkerTick(pb));
            Assert.Equal($"frame {i}", NotificationText(Assert.Single(pb.PendingEvents).Data));
            pb.ClearPendingEvents();
        }
        for (int i = times.Length - 2; i >= 0; i--)
        {
            Assert.True(pb.Step(-1));
            Assert.Equal(times[i] - times[0], pb.Time);
            Assert.Equal(i, WalkerTick(pb));
            var marker = Assert.Single(DrainMarkers(pb));
            Assert.Equal(Enumerable.Range(1, i).Select(n => $"frame {n}"),
                marker.Rebuild.Select(r => NotificationText(r.Packet)));
        }
    }

    [Fact]
    public void Step_Counts_Recorded_Snapshots_In_Both_Directions_Across_Gaps_And_Keyframes()
    {
        using var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), keyframeIntervalSeconds: 1f, leaveOpen: true);
        // A 72 Hz header with actual 64 Hz snapshots, missed frames, and a gap before the next keyframe.
        float[] times = { 0, 1f / 64, 4f / 64, 2.125f, 2.25f, 4.5f };
        for (int i = 0; i < times.Length; i++)
        {
            rec.RecordTick(T0 + times[i], new Dictionary<int, NetEntityState> { [1] = Player(1, new Vector3(i * 4, 0, 0)) });
            rec.RecordEventPacket(Notification($"frame {i}"), reliable: true);
        }
        rec.Stop();
        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        Assert.True(pb.Step(1));
        Assert.Equal(times[1], pb.Time);
        Assert.True(pb.Step(3));
        Assert.Equal(times[4], pb.Time);
        Assert.Equal(4f, WalkerTick(pb));
        var events = new List<DemoEventPacket>();
        Assert.Empty(DrainMarkers(pb, events));
        Assert.Equal(new[] { "frame 1", "frame 2", "frame 3", "frame 4" }, events.Select(e => NotificationText(e.Data)));

        Assert.True(pb.Step(-2));
        Assert.Equal(times[2], pb.Time);
        Assert.Equal(2f, WalkerTick(pb));
        Assert.Equal(ReplayDiscontinuityKind.Step, Assert.Single(DrainMarkers(pb)).Discontinuity.Kind);
        Assert.True(pb.Seek(2.0)); // closer to the keyframe at 2.125 s than the preceding snapshot
        Assert.True(pb.Step(-1));
        Assert.Equal(times[2], pb.Time);
        Assert.True(pb.Step(int.MaxValue));
        Assert.Equal(times[^1], pb.Time);
        Assert.True(pb.EndReached);
        Assert.False(pb.Step(1));
        Assert.True(pb.Step(int.MinValue));
        Assert.Equal(0, pb.Time);
        Assert.False(pb.Step(-1));
    }

    // ---------------------------------------------------------------------------------------------
    //  Smooth rewind discontinuities + the control-bar defects
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Rewind_Starts_Once_And_Settles_When_Speed_Turns_Positive()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(3.0);
        var seen = new List<ReplayDiscontinuity>();
        pb.Discontinuity += seen.Add;

        pb.Speed = -1f;
        for (int i = 0; i < 36; i++)
            pb.Advance(TickDt);
        ReplayDiscontinuity start = Assert.Single(seen);
        Assert.Equal(ReplayDiscontinuityKind.RewindStart, start.Kind);
        Assert.Equal(3.0, start.FromSeconds, 6);

        pb.Speed = 1f;
        Assert.Equal(2, seen.Count);
        Assert.Equal(ReplayDiscontinuityKind.RewindSettle, seen[1].Kind);
        Assert.Equal(2.5, seen[1].ToSeconds, 4);

        pb.Speed = 2f; // already forward: nothing to settle
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void Pausing_A_Rewind_Settles_It()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(3.0);
        pb.Speed = -1f;
        pb.Advance(0.5);
        var seen = new List<ReplayDiscontinuity>();
        pb.Discontinuity += seen.Add;
        pb.Paused = true;
        Assert.Equal(ReplayDiscontinuityKind.RewindSettle, Assert.Single(seen).Kind);
    }

    [Fact]
    public void Rewind_To_The_Start_Holds_Paused_Forward_So_One_Resume_Plays()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(1.0);
        pb.Speed = -2f;
        var seen = new List<ReplayDiscontinuity>();
        pb.Discontinuity += seen.Add;
        pb.Advance(5.0);

        Assert.Equal(0.0, pb.Playhead);
        Assert.True(pb.Paused);            // was: unpaused with speed −2, so the bar read "◀2×" over a frozen frame
        Assert.Equal(2f, pb.Speed);        // flipped forward, magnitude kept
        Assert.Equal(new[] { ReplayDiscontinuityKind.RewindStart, ReplayDiscontinuityKind.RewindSettle },
            seen.Select(d => d.Kind));

        // demo_pause on a paused timeline = SetSpeed(|speed|): ONE press plays forward (was two).
        IReplayTimeline tl = pb;
        tl.SetSpeed(Math.Abs(tl.Speed));
        pb.Advance(0.5);
        Assert.Equal(1.0, pb.Playhead, 6);
    }

    [Fact]
    public void Negative_Speed_Set_At_The_Start_Does_Not_Stick()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Speed = -1f;
        pb.Advance(0.1);
        Assert.True(pb.Paused);
        Assert.Equal(1f, pb.Speed);
        Assert.Equal(0, pb.DiscontinuityGeneration); // never moved: nothing to clear
    }

    [Fact]
    public void Seek_During_A_Rewind_Supersedes_It()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(3.0);
        pb.Speed = -1f;
        pb.Advance(0.25);
        var seen = new List<ReplayDiscontinuity>();
        pb.Discontinuity += seen.Add;
        pb.Seek(1.0);
        pb.Speed = 1f; // no stale RewindSettle after the seek
        Assert.Equal(ReplayDiscontinuityKind.Seek, Assert.Single(seen).Kind);
    }

    [Fact]
    public void Discontinuity_Handlers_Run_Outside_The_Lock()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        double seenTime = -1;
        pb.Discontinuity += d =>
        {
            // a handler that reads back and even drives the timeline must not deadlock or recurse badly
            seenTime = pb.Time;
            if (d.Generation == 1)
                pb.Seek(0.5);
        };
        pb.Seek(2.0);
        Assert.Equal(0.5, seenTime, 6);
        Assert.Equal(2, pb.DiscontinuityGeneration);
    }

    // ---------------------------------------------------------------------------------------------
    //  Markers in the event stream
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Seek_Queues_One_Reliable_Marker_Matching_The_Event()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        ReplayDiscontinuity raised = default;
        pb.Discontinuity += d => raised = d;
        pb.Seek(2.0);
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(pb));
        Assert.Equal(raised.Kind, m.Discontinuity.Kind);
        Assert.Equal(raised.Generation, m.Discontinuity.Generation);
        Assert.Equal(2.0, m.Discontinuity.ToSeconds, 4);
    }

    [Fact]
    public void RewindStart_Marker_Survives_Later_Rewind_Steps_Before_A_Drain()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Advance(3.0);
        DrainMarkers(pb);
        pb.Speed = -1f;
        pb.Advance(TickDt);   // RewindStart queued
        pb.Advance(TickDt);   // another rebuild step BEFORE the server drains (render frames outpace ticks)
        pb.Advance(TickDt);
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(pb));
        Assert.Equal(ReplayDiscontinuityKind.RewindStart, m.Discontinuity.Kind);
        Assert.Empty(m.Rebuild); // nothing is rebuilt while the playhead is still moving backwards
    }

    [Fact]
    public void Markers_Can_Be_Turned_Off_But_Events_Still_Raise()
    {
        using MemoryStream ms = Record(288);
        using var pb = new DemoPlayback(ms, leaveOpen: true) { DiscontinuityMarkers = false };
        int raised = 0;
        pb.Discontinuity += _ => raised++;
        pb.Seek(1.0);
        Assert.Empty(DrainMarkers(pb));
        Assert.Equal(1, raised);
    }

    // ---------------------------------------------------------------------------------------------
    //  Rebuild window = what linear playback delivered
    // ---------------------------------------------------------------------------------------------

    /// <summary>Notifications every half second (tick 36·k, text "n{k}") plus an effect and a sound bundle at the
    /// same ticks, which a rebuild must leave out.</summary>
    private static MemoryStream Feed(int ticks = 1440) => Record(ticks, (t, rec) =>
    {
        if (t % 36 != 0) return;
        rec.RecordEventPacket(Effect, reliable: false);
        rec.RecordEventPacket(Notification($"n{t / 36}"), reliable: true);
        rec.RecordEventPacket(Sound, reliable: false);
    });

    [Fact]
    public void Rebuild_Window_Holds_Exactly_The_Notifications_Linear_Playback_Crossed()
    {
        using MemoryStream ms = Feed();
        using var linear = new DemoPlayback(ms, leaveOpen: true) { DiscontinuityMarkers = false };
        ms.Position = 0;
        using var seeker = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 5.0 };

        const double target = 12.0;   // tick 864
        // Linear: play there in uneven frames, remembering when each notification was crossed.
        var linearFeed = new List<(string Text, double Time)>();
        var drained = new List<DemoEventPacket>();
        var rng = new Random(7);
        while (linear.Playhead < target - 1e-9)
        {
            linear.Advance(Math.Min(target - linear.Playhead, 0.005 + rng.NextDouble() * 0.03));
            drained.Clear();
            linear.DrainEvents(drained);
            foreach (DemoEventPacket e in drained)
                if (DemoEventIndex.Classify(e.Data) == DemoEventKind.ReliableBundle)
                    linearFeed.Add((NotificationText(e.Data), linear.Playhead));
        }

        Assert.True(seeker.Seek(target));
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(seeker));
        // every record is a notification (effects/sounds are transients, never rebuilt)
        Assert.All(m.Rebuild, r => Assert.Equal(DemoEventKind.ReliableBundle, DemoEventIndex.Classify(r.Packet)));

        // Same packets, in the same order, as linear playback crossed in (target − 5, target] …
        string[] expected = linearFeed.Where(f => f.Time > target - 5.0 - 0.03).Select(f => f.Text)
            .Where(text => (int.Parse(text[1..]) * 0.5) > target - 5.0).ToArray();
        Assert.Equal(expected, m.Rebuild.Select(r => NotificationText(r.Packet)).ToArray());
        Assert.Equal(10, m.Rebuild.Count);  // n15 … n24 (7.5 s is outside the open window start, 12.0 s inside)
        // … each aged by how long before the target it was recorded.
        foreach (ReplayRebuildRecord r in m.Rebuild)
        {
            int k = int.Parse(NotificationText(r.Packet)[1..]);
            Assert.Equal(target - k * 0.5, r.AgeSeconds, 3);
        }
    }

    /// <summary>A minimal stand-in for the HUD kill feed: lines expire <paramref name="lifetime"/> s after they
    /// appear (NotifyPanel's hold + fade). Used to compare the visible feed, not to re-test the panel.</summary>
    private sealed class FeedModel
    {
        private readonly double _lifetime;
        private readonly List<(string Text, double Born)> _lines = new();
        public double Now;
        public FeedModel(double lifetime) => _lifetime = lifetime;
        public void Clear() => _lines.Clear();
        public void Push(string text, double age = 0) => _lines.Insert(0, (text, Now - age));
        public List<(string Text, double Age)> Visible()
            => _lines.Where(l => Now - l.Born < _lifetime).Select(l => (l.Text, Math.Round(Now - l.Born, 2))).ToList();
    }

    [Theory]
    [InlineData(15.0, 13.0, 12.0)]   // window ≥ line lifetime: the rebuilt feed equals the linear one exactly
    [InlineData(5.0, 4.75, 12.0)]    // shorter window, lines living < 5 s: equal too
    [InlineData(15.0, 13.0, 3.2)]    // a target near the start: the window is cut by the demo start, still equal
    public void Seek_Rebuild_Reproduces_The_Linear_Kill_Feed(double window, double lifetime, double target)
    {
        using MemoryStream ms = Feed();
        using var linear = new DemoPlayback(ms, leaveOpen: true) { DiscontinuityMarkers = false };
        ms.Position = 0;
        using var seeker = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = window };

        // Linear playback at the recorded tick rate (frame = tick, so "crossed at" equals "recorded at"), then the
        // sub-tick remainder up to the target.
        var feedLinear = new FeedModel(lifetime);
        var drained = new List<DemoEventPacket>();
        while (linear.Playhead < target - 1e-9)
        {
            linear.Advance(Math.Min(1.0 / TickRate, target - linear.Playhead));
            feedLinear.Now = linear.Playhead;
            drained.Clear();
            linear.DrainEvents(drained);
            foreach (DemoEventPacket e in drained)
                if (DemoEventIndex.Classify(e.Data) == DemoEventKind.ReliableBundle)
                    feedLinear.Push(NotificationText(e.Data));
        }

        // The seeking viewer: played somewhere else first (stale lines), then the marker clears and rebuilds.
        var feedSeek = new FeedModel(lifetime);
        seeker.Advance(target + 4.0);
        seeker.DrainEvents(new List<DemoEventPacket>());
        feedSeek.Push("stale line from the instant we left");
        seeker.Seek(target);
        feedSeek.Now = seeker.Playhead;
        var reset = new ReplayPresentationReset();
        reset.Apply(Assert.Single(DrainMarkers(seeker)), new FeedSink(feedSeek));

        Assert.Equal(feedLinear.Visible(), feedSeek.Visible());
        Assert.NotEmpty(feedSeek.Visible());
    }

    private sealed class FeedSink : IReplayPresentationSink
    {
        private readonly FeedModel _feed;
        public FeedSink(FeedModel feed) => _feed = feed;
        public void ClearTransients(ReplayDiscontinuityKind kind) => _feed.Clear();
        public void CameraCut() { }
        public void RebuildPacket(byte[] packet, float ageSeconds) => _feed.Push(NotificationText(packet), ageSeconds);
        public void RebuildFinished(in ReplayDiscontinuity discontinuity) { }
    }

    [Fact]
    public void Overlapping_Scrubs_Keep_Chat_And_Notifications_In_Their_Own_Windows()
    {
        using var ms = new MemoryStream();
        var rec = new DemoRecorder(ms, Header(), keyframeIntervalSeconds: 7f, leaveOpen: true);
        var scene = new Dictionary<int, NetEntityState>();
        for (int i = 0; i <= 140; i++)
        {
            rec.RecordTick(T0 + i, scene);
            rec.RecordEventPacket(Effect, reliable: false);
            if (i % 10 == 0)
            {
                rec.RecordEventPacket(DemoEventIndex.EncodeChat($"c{i}"), reliable: true);
                rec.RecordEventPacket(Notification($"n{i}"), reliable: true);
            }
            rec.RecordEventPacket(Sound, reliable: false);
        }
        rec.Stop();
        ms.Position = 0;
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 13, ChatRebuildSeconds = 120 };
        string[] Scrub(int second)
        {
            Assert.True(pb.Seek(second));
            return Assert.Single(DrainMarkers(pb)).Rebuild.Select(r =>
                r.Packet[0] == DemoEventIndex.ControlReplayChat
                    ? Assert.IsType<string>(DemoEventIndex.ReadChatLine(r.Packet)) : NotificationText(r.Packet)).ToArray();
        }

        string[] at130 = Scrub(130);
        Assert.Equal(new[] { "c20", "c30", "c40", "c50", "c60", "c70", "c80", "c90", "c100", "c110",
            "c120", "n120", "c130", "n130" }, at130);
        pb.ChatRebuildSeconds = 5;
        Assert.Equal(new[] { "n110", "c120", "n120" }, Scrub(121));
        Assert.Equal(new[] { "n120" }, Scrub(128));
        pb.ChatRebuildSeconds = 120;
        Assert.Equal(at130, Scrub(130));
        Assert.Equal(new[] { "c10", "c20", "n20" }, Scrub(25));
    }

    [Fact]
    public void Window_Zero_Sends_A_Marker_Without_Records()
    {
        using MemoryStream ms = Feed();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 0 };
        pb.Seek(10);
        Assert.Empty(Assert.Single(DrainMarkers(pb)).Rebuild);
        pb.RebuildWindowSeconds = double.NaN; // ignored
        Assert.Equal(0, pb.RebuildWindowSeconds);
    }

    [Fact]
    public void RewindSettle_Rebuilds_For_The_Settled_Instant()
    {
        using MemoryStream ms = Feed();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 2.0 };
        pb.Advance(10.0);
        pb.DrainEvents(new List<DemoEventPacket>());
        pb.Speed = -1f;
        pb.Advance(2.0);           // playhead 8.0
        Assert.Equal(ReplayDiscontinuityKind.RewindStart, Assert.Single(DrainMarkers(pb)).Discontinuity.Kind);
        pb.Advance(1.0);           // playhead 7.0
        pb.Paused = true;          // settle
        ReplayDiscontinuityMarker settle = Assert.Single(DrainMarkers(pb));
        Assert.Equal(ReplayDiscontinuityKind.RewindSettle, settle.Discontinuity.Kind);
        // (5.0, 7.0]: n11 … n14
        Assert.Equal(new[] { "n11", "n12", "n13", "n14" }, settle.Rebuild.Select(r => NotificationText(r.Packet)));
    }

    // ---------------------------------------------------------------------------------------------
    //  Marker coalescing: one pending marker per drain
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Scrub_Drag_Queues_One_Marker_Per_Drain_With_The_Final_Targets_Window()
    {
        using MemoryStream ms = Feed();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 2.0 };
        int raised = 0;
        pb.Discontinuity += _ => raised++;
        for (int i = 0; i < 40; i++)
            pb.Seek(3.0 + i * 0.2);           // a drag: 40 seeks between two server drains, ends at 10.8
        var recorded = new List<DemoEventPacket>();
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(pb, recorded));
        Assert.Empty(recorded);
        Assert.Equal(40, raised);                         // host-side events are not coalesced
        Assert.Equal(ReplayDiscontinuityKind.Seek, m.Discontinuity.Kind);
        Assert.Equal(40, m.Discontinuity.Generation);     // the latest wins
        Assert.Equal(0.0, m.Discontinuity.FromSeconds, 4); // where the drag started from
        Assert.Equal(10.8, m.Discontinuity.ToSeconds, 4);
        // (8.8, 10.8]: n18 … n21, for the final target only
        Assert.Equal(new[] { "n18", "n19", "n20", "n21" }, m.Rebuild.Select(r => NotificationText(r.Packet)));
    }

    [Fact]
    public void A_Drained_Marker_Is_Not_Coalesced_With_The_Next()
    {
        using MemoryStream ms = Record(720);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        pb.Seek(2.0);
        Assert.Single(DrainMarkers(pb));
        pb.Seek(4.0);
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(pb));
        Assert.Equal(2, m.Discontinuity.Generation);
        Assert.Equal(2.0, m.Discontinuity.FromSeconds, 4);
    }

    [Fact]
    public void Marker_Followed_By_Recorded_Events_Is_Kept_In_Order()
    {
        // A settle, then forward play queues events after it, then a pause/settle-free step: the first marker must
        // stay ahead of those events rather than being folded into a later marker queued behind them.
        using MemoryStream ms = Feed();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 2.0 };
        pb.Seek(5.0);
        pb.Advance(1.0);                    // crosses n11, n12 after the Seek marker
        var all = new List<DemoEventPacket>();
        pb.DrainEvents(all);
        Assert.Equal(ReplayDiscontinuityWire.ControlReplayDiscontinuity, all[0].Data[0]);
        Assert.Contains(all.Skip(1), e => DemoEventIndex.Classify(e.Data) == DemoEventKind.ReliableBundle);
        Assert.Single(all, e => e.Data[0] == ReplayDiscontinuityWire.ControlReplayDiscontinuity);
    }

    [Fact]
    public void Seek_Then_RewindStart_Coalesces_Into_A_Cut_Without_A_Rebuild()
    {
        using MemoryStream ms = Feed();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 2.0 };
        pb.Seek(8.0);
        pb.SetSpeed(-1f);
        pb.Advance(0.5);                    // RewindStart before the drain
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(pb));
        var sink = new RecordingSink();
        new ReplayPresentationReset().Apply(m, sink);
        Assert.Equal(new[] { "clear:Seek", "cut", "done" }, sink.Calls); // the seek's cut survives; nothing rebuilt
        Assert.Equal(7.5, m.Discontinuity.ToSeconds, 4);

        pb.SetSpeed(1f);                    // settle, drained separately: rebuilds for 7.5
        ReplayDiscontinuityMarker settle = Assert.Single(DrainMarkers(pb));
        Assert.Equal(ReplayDiscontinuityKind.RewindSettle, settle.Discontinuity.Kind);
        Assert.NotEmpty(settle.Rebuild);
    }

    [Fact]
    public void RewindStart_Then_Settle_Before_A_Drain_Is_One_Settle()
    {
        using MemoryStream ms = Feed();
        using var pb = new DemoPlayback(ms, leaveOpen: true) { RebuildWindowSeconds = 2.0 };
        pb.Advance(10.0);
        pb.DrainEvents(new List<DemoEventPacket>());
        pb.Speed = -1f;
        pb.Advance(3.0);
        pb.Paused = true;
        ReplayDiscontinuityMarker m = Assert.Single(DrainMarkers(pb));
        Assert.Equal(ReplayDiscontinuityKind.RewindSettle, m.Discontinuity.Kind);
        Assert.Equal(10.0, m.Discontinuity.FromSeconds, 4);
        Assert.Equal(new[] { "n11", "n12", "n13", "n14" }, m.Rebuild.Select(r => NotificationText(r.Packet)));
    }

    // ---------------------------------------------------------------------------------------------
    //  Viewer-side applier: ClearTransients per kind
    // ---------------------------------------------------------------------------------------------

    private sealed class RecordingSink : IReplayPresentationSink
    {
        public readonly List<string> Calls = new();
        public void ClearTransients(ReplayDiscontinuityKind kind) => Calls.Add($"clear:{kind}");
        public void CameraCut() => Calls.Add("cut");
        public void RebuildPacket(byte[] packet, float ageSeconds) => Calls.Add($"rebuild:{packet[0]}@{ageSeconds:0.0}");
        public void RebuildFinished(in ReplayDiscontinuity discontinuity) => Calls.Add("done");
    }

    private static ReplayDiscontinuityMarker Marker(ReplayDiscontinuityKind kind, int generation, params ReplayRebuildRecord[] records)
        => new() { Discontinuity = new ReplayDiscontinuity(kind, generation, 1, 2), Rebuild = records };

    [Theory]
    [InlineData(ReplayDiscontinuityKind.Seek, "clear:Seek,cut,rebuild:13@1.5,done")]
    [InlineData(ReplayDiscontinuityKind.Step, "clear:Step,cut,rebuild:13@1.5,done")]
    [InlineData(ReplayDiscontinuityKind.RewindStart, "clear:RewindStart")]
    [InlineData(ReplayDiscontinuityKind.RewindSettle, "clear:RewindSettle,rebuild:13@1.5,done")]
    public void Every_Discontinuity_Kind_Clears_Transients_In_Order(ReplayDiscontinuityKind kind, string expected)
    {
        var sink = new RecordingSink();
        Assert.True(new ReplayPresentationReset().Apply(
            Marker(kind, 1, new ReplayRebuildRecord(1.5f, new byte[] { 13, 0, 0 })), sink));
        Assert.Equal(expected, string.Join(",", sink.Calls));
    }

    [Fact]
    public void Every_Kind_Is_Covered_By_The_Policy()
    {
        foreach (ReplayDiscontinuityKind kind in Enum.GetValues<ReplayDiscontinuityKind>())
            Assert.True(ReplayDiscontinuityPolicy.ClearsTransients(kind), $"{kind} must clear transients");
    }

    [Theory]
    [InlineData(false, false, false)]   // a live-play server: markers are dropped, the HUD cannot be blanked remotely
    [InlineData(true, false, true)]     // this process hosts the replay it is watching
    [InlineData(false, true, true)]     // a server that announced a replay/relay session (T80)
    [InlineData(true, true, true)]
    public void Only_A_Replay_Viewer_Acts_On_Markers(bool hostsReplay, bool announced, bool accepts)
        => Assert.Equal(accepts, ReplayDiscontinuityPolicy.ViewerAcceptsMarkers(hostsReplay, announced));

    [Fact]
    public void Duplicate_Or_Old_Markers_Are_Ignored()
    {
        var sink = new RecordingSink();
        var reset = new ReplayPresentationReset();
        Assert.True(reset.Apply(Marker(ReplayDiscontinuityKind.Seek, 5), sink));
        Assert.False(reset.Apply(Marker(ReplayDiscontinuityKind.Seek, 5), sink));
        Assert.False(reset.Apply(Marker(ReplayDiscontinuityKind.Seek, 3), sink));
        Assert.Equal(5, reset.LastGeneration);
        reset.Reset();
        Assert.True(reset.Apply(Marker(ReplayDiscontinuityKind.Seek, 1), sink));
    }

    [Fact]
    public void Playback_Markers_Drive_The_Applier_For_Every_Kind()
    {
        using MemoryStream ms = Record(720);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var sink = new RecordingSink();
        var reset = new ReplayPresentationReset();
        void Pump()
        {
            foreach (ReplayDiscontinuityMarker m in DrainMarkers(pb))
                reset.Apply(m, sink);
        }

        pb.Seek(5.0); Pump();            // Seek
        pb.Step(-2); Pump();             // Step
        pb.SetSpeed(-1f);
        pb.Advance(0.5); Pump();         // RewindStart
        pb.SetSpeed(1f); Pump();         // RewindSettle
        Assert.Equal(new[] { "clear:Seek", "clear:Step", "clear:RewindStart", "clear:RewindSettle" },
            sink.Calls.Where(c => c.StartsWith("clear:", StringComparison.Ordinal)));
    }

    // ---------------------------------------------------------------------------------------------
    //  Wire
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Wire_Round_Trips_And_Rejects_Malformed()
    {
        var d = new ReplayDiscontinuity(ReplayDiscontinuityKind.RewindSettle, 42, 12.5, 7.25);
        var records = new[] { new ReplayRebuildRecord(3.5f, new byte[] { 13, 1, 2 }), new ReplayRebuildRecord(0f, new byte[] { 13 }) };
        byte[] packet = ReplayDiscontinuityWire.Encode(d, records);
        ReplayDiscontinuityMarker? m = ReplayDiscontinuityWire.Decode(packet);
        Assert.NotNull(m);
        Assert.Equal(d, m!.Discontinuity);
        Assert.Equal(2, m.Rebuild.Count);
        Assert.Equal(3.5f, m.Rebuild[0].AgeSeconds);
        Assert.Equal(records[0].Packet, m.Rebuild[0].Packet);

        Assert.Null(ReplayDiscontinuityWire.Decode(packet[..^1]));                  // truncated record
        Assert.Null(ReplayDiscontinuityWire.Decode(packet.Concat(new byte[] { 0 }).ToArray())); // trailing junk
        byte[] badKind = (byte[])packet.Clone();
        badKind[1] = 99;
        Assert.Null(ReplayDiscontinuityWire.Decode(badKind));
        byte[] nanTime = ReplayDiscontinuityWire.Encode(d with { ToSeconds = double.NaN }, null);
        Assert.Null(ReplayDiscontinuityWire.Decode(nanTime));
        Assert.Null(ReplayDiscontinuityWire.Decode(new byte[] { 13 }));
    }

    [Fact]
    public void Wire_Caps_The_Rebuild_And_Keeps_The_Newest()
    {
        var records = new List<ReplayRebuildRecord>();
        for (int i = 0; i < 100; i++)
            records.Add(new ReplayRebuildRecord(100 - i, new byte[1000]));   // oldest first
        byte[] packet = ReplayDiscontinuityWire.Encode(new ReplayDiscontinuity(ReplayDiscontinuityKind.Seek, 1, 0, 0), records);
        ReplayDiscontinuityMarker m = ReplayDiscontinuityWire.Decode(packet)!;
        Assert.Equal(ReplayDiscontinuityWire.MaxRecordBytes / 1000, m.Rebuild.Count);
        Assert.Equal(1f, m.Rebuild[^1].AgeSeconds);                               // the newest survived
        Assert.True(m.Rebuild[0].AgeSeconds > m.Rebuild[^1].AgeSeconds);          // still oldest first
    }

    // ---------------------------------------------------------------------------------------------
    //  Command parsing
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("12.5", 12.5)]
    [InlineData("0", 0.0)]
    [InlineData("+5", 35.0)]
    [InlineData("-5", 25.0)]
    [InlineData("- 5", 25.0)]
    [InlineData("50%", 60.0)]
    [InlineData("+10%", 42.0)]
    [InlineData("-10%", 18.0)]
    [InlineData("1:30", 90.0)]
    [InlineData("1:02:03.5", 3723.5)]
    [InlineData("-0:10", 20.0)]
    [InlineData("1e1", 10.0)]
    public void Seek_Accepts_Absolute_Relative_Clock_And_Percent(string arg, double expected)
    {
        Assert.True(ReplayCommandParsing.TryParseSeek(arg, now: 30, duration: 120, out double target));
        Assert.Equal(expected, target, 9);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nan")]
    [InlineData("inf")]
    [InlineData("+")]
    [InlineData("abc")]
    [InlineData("1:75")]
    [InlineData("1:2:3:4")]
    [InlineData("%")]
    [InlineData("-50%%")]
    [InlineData("1e400")]
    public void Seek_Refuses_Junk(string? arg)
        => Assert.False(ReplayCommandParsing.TryParseSeek(arg, 30, 120, out _));

    [Theory]
    [InlineData("1", 1f)]
    [InlineData("-1", -1f)]
    [InlineData("0", 0f)]
    [InlineData("0.25", 0.25f)]
    [InlineData("-4", -4f)]
    public void Speed_Accepts_Negative_And_Zero(string arg, float expected)
    {
        Assert.True(ReplayCommandParsing.TryParseSpeed(arg, out float s));
        Assert.Equal(expected, s);
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("x")]
    [InlineData("")]
    [InlineData("1e300")]
    public void Speed_Refuses_Junk(string arg) => Assert.False(ReplayCommandParsing.TryParseSpeed(arg, out _));

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("5", 5)]
    [InlineData("-3", -3)]
    [InlineData("0", 0)]
    public void Step_Parses_Counts(string? arg, int expected)
    {
        Assert.True(ReplayCommandParsing.TryParseStep(arg, out int n));
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("x")]
    [InlineData("2000000")]
    public void Step_Refuses_Junk(string arg) => Assert.False(ReplayCommandParsing.TryParseStep(arg, out _));

    [Theory]
    [InlineData("30", 30.0, true)]
    [InlineData("1:05", 65.0, true)]
    [InlineData("-5", 0.0, false)]  // a trigger is an instant of the recording, never relative
    [InlineData("+5", 5.0, true)]   // an explicit plus sign is still an absolute number
    [InlineData("50%", 0.0, false)]
    [InlineData("nan", 0.0, false)]
    public void Trigger_Time_Is_Absolute(string arg, double expected, bool ok)
    {
        Assert.Equal(ok, ReplayCommandParsing.TryParseTriggerTime(arg, out double t));
        if (ok) Assert.Equal(expected, t, 9);
    }

    [Theory]
    [InlineData(0.0, "0:00.0")]
    [InlineData(65.25, "1:05.3")]
    [InlineData(-3.0, "0:00.0")]
    [InlineData(double.NaN, "0:00.0")]
    public void Time_Formats_Like_The_Bar(double seconds, string expected)
        => Assert.Equal(expected, ReplayCommandParsing.FormatTime(seconds));

    // ---------------------------------------------------------------------------------------------
    //  demo_at
    // ---------------------------------------------------------------------------------------------

    private static List<string> Run(ReplayTriggerSchedule s, double prev, double now, bool jumped = false)
    {
        var fire = new List<string>();
        s.Update(prev, now, jumped, fire);
        return fire;
    }

    [Fact]
    public void Trigger_Fires_Once_Per_Forward_Crossing()
    {
        var s = new ReplayTriggerSchedule();
        Assert.True(s.Add(10, "echo ten"));
        Assert.Empty(Run(s, 0, 9.9));
        Assert.Equal(new[] { "echo ten" }, Run(s, 9.9, 10.1));
        Assert.Empty(Run(s, 10.1, 11));   // already fired
        Assert.Empty(Run(s, 11, 11));     // paused
        Assert.False(s.List().Single().Armed);
    }

    [Fact]
    public void Trigger_Rearms_After_Going_Back_And_Not_On_Forward_Jumps()
    {
        var s = new ReplayTriggerSchedule();
        s.Add(10, "a");
        Assert.Single(Run(s, 9, 11));
        Assert.Empty(Run(s, 11, 5, jumped: true));     // backward seek: re-arm, fire nothing
        Assert.Single(Run(s, 9.5, 10.5));              // fires again when crossed again

        Assert.Empty(Run(s, 10.5, 8));                 // smooth rewind (no jump flag): backward motion re-arms
        Assert.Single(Run(s, 9.99, 10.01));

        var t = new ReplayTriggerSchedule();
        t.Add(10, "b");
        Assert.Empty(Run(t, 0, 20, jumped: true));     // a forward seek over it does not fire…
        Assert.Empty(Run(t, 20, 21));                  // …and it is behind the playhead now
        Assert.Empty(Run(t, 21, 9, jumped: true));     // seek before it re-arms (it was never fired; still armed)
        Assert.Single(Run(t, 9, 10.2));
    }

    [Fact]
    public void Trigger_At_The_Current_Instant_Fires_On_The_First_Played_Frame()
    {
        var s = new ReplayTriggerSchedule();
        s.Add(0, "start");
        Assert.Empty(Run(s, 0, 0));                     // paused at 0
        Assert.Equal(new[] { "start" }, Run(s, 0, 0.016));
        // Seek back to exactly 0 (HOME): the host sees the jump one frame of play later, with the playhead already
        // at 0.016 — the schedule re-arms from the target and fires it on that frame.
        var fire = new List<string>();
        s.UpdateAfterJump(rearmFrom: 0, resumeFrom: 0, now: 0.016, fire);
        Assert.Equal(new[] { "start" }, fire);
        Assert.Empty(Run(s, 0.016, 0.032));
    }

    [Fact]
    public void Triggers_Crossed_Together_Fire_In_Time_Then_Registration_Order()
    {
        var s = new ReplayTriggerSchedule();
        s.Add(3, "c");
        s.Add(1, "a");
        s.Add(2, "b1");
        s.Add(2, "b2");
        Assert.Equal(new[] { "a", "b1", "b2", "c" }, Run(s, 0, 5));
    }

    [Fact]
    public void Trigger_List_Edits()
    {
        var s = new ReplayTriggerSchedule();
        Assert.False(s.Add(double.NaN, "x"));
        Assert.False(s.Add(-1, "x"));
        Assert.False(s.Add(1, "  "));
        s.Add(1, "a");
        s.Add(1, "b");
        s.Add(2, "c");
        Assert.Equal(2, s.RemoveAt(1));
        Assert.Equal(1, s.Count);
        s.Clear();
        Assert.Equal(0, s.Count);
        Assert.Empty(Run(s, 0, 10));
    }

    [Fact]
    public void Triggers_Follow_The_Playhead_Clock_Of_A_Real_Playback()
    {
        // The NetGame.RunReplayTriggers loop, against a real DemoPlayback, in the game's order: a console command
        // (seek/speed) lands BETWEEN frames, then every frame is Advance(dt) followed by the driver poll — never a
        // zero-length frame that would consume a jump with the playhead still on the target.
        using MemoryStream ms = Record(720);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var s = new ReplayTriggerSchedule();
        s.Add(2.0, "hit");
        using var driver = new ReplayTriggerDriver(s, pb);
        var fired = new List<string>();
        void Frame(double dt)
        {
            pb.Advance(dt);
            driver.Poll(fired);
        }

        pb.Speed = 0.5f;
        for (int i = 0; i < 200; i++) Frame(1.0 / 60);   // 3.33 real s at 0.5× = 1.67 demo s: not yet
        Assert.Empty(fired);
        pb.Paused = true;
        for (int i = 0; i < 600; i++) Frame(1.0 / 60);   // paused 10 s: the sim clock runs, the playhead does not
        Assert.Empty(fired);
        pb.Paused = false;
        for (int i = 0; i < 60; i++) Frame(1.0 / 60);
        Assert.Equal(new[] { "hit" }, fired);

        pb.Seek(1.0);                                    // back before it: re-armed
        pb.Speed = 1f;
        for (int i = 0; i < 120; i++) Frame(1.0 / 60);
        Assert.Equal(2, fired.Count);

        pb.SetSpeed(-1f);                                // rewind back across it…
        for (int i = 0; i < 90; i++) Frame(1.0 / 60);
        Assert.Equal(2, fired.Count);                    // …fires nothing
        pb.SetSpeed(1f);
        for (int i = 0; i < 120; i++) Frame(1.0 / 60);
        Assert.Equal(3, fired.Count);                    // and forward again fires once more
    }

    [Theory]
    [InlineData(0.0)]   // HOME (demo_seek 0) with demo_at 0
    [InlineData(1.0)]   // a trigger exactly on the seek target
    [InlineData(1.01)]  // a trigger inside the first frame of play after the target
    public void Trigger_At_Or_Just_After_The_Seek_Target_Fires_Again_On_The_First_Real_Frame(double at)
    {
        // Reviewer repro: seek, then Advance(1/60) — the poll first sees the jump with the playhead already past
        // the target. Measuring from the playhead left a trigger in [target, target + dt] disarmed forever.
        using MemoryStream ms = Record(720);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var s = new ReplayTriggerSchedule();
        s.Add(at, "t");
        using var driver = new ReplayTriggerDriver(s, pb);
        var fired = new List<string>();

        for (int i = 0; i < 150; i++) { pb.Advance(1.0 / 60); driver.Poll(fired); }   // to 2.5 s
        Assert.Single(fired);

        pb.Seek(Math.Floor(at));
        pb.Advance(1.0 / 60);
        driver.Poll(fired);
        Assert.Equal(2, fired.Count);                       // fired on the jump frame itself…
        for (int i = 0; i < 60; i++) { pb.Advance(1.0 / 60); driver.Poll(fired); }
        Assert.Equal(2, fired.Count);                       // …and exactly once
    }

    [Fact]
    public void Scripted_Loop_Fires_Its_Start_Trigger_On_Every_Pass()
    {
        // demo_at 1 "echo start"; demo_at 3 "demo_seek 1" — the loop the feature exists for. Commands run after the
        // poll, exactly as NetGame.RunReplayTriggers does; the seek is seen by the next frame's poll.
        using MemoryStream ms = Record(720);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var s = new ReplayTriggerSchedule();
        s.Add(1, "echo start");
        s.Add(3, "demo_seek 1");
        using var driver = new ReplayTriggerDriver(s, pb);
        var fire = new List<string>();
        int starts = 0, loops = 0;
        for (int frame = 0; frame < 60 * 10; frame++)    // 10 s: the first pass is 3 s, every later pass 2 s
        {
            pb.Advance(1.0 / 60);
            fire.Clear();
            driver.Poll(fire);
            foreach (string c in fire)
            {
                if (c == "echo start") starts++;
                else { loops++; pb.Seek(1); }
            }
        }
        Assert.Equal(4, loops);    // seeks at about 3, 5, 7, 9 s of host time
        Assert.Equal(5, starts);   // the start fired on the first pass and on the frame after every loop
    }

    [Fact]
    public void Seek_While_Paused_Fires_The_Target_Trigger_On_Resume_Only()
    {
        using MemoryStream ms = Record(720);
        using var pb = new DemoPlayback(ms, leaveOpen: true);
        var s = new ReplayTriggerSchedule();
        s.Add(1, "t");
        using var driver = new ReplayTriggerDriver(s, pb);
        var fired = new List<string>();
        for (int i = 0; i < 120; i++) { pb.Advance(1.0 / 60); driver.Poll(fired); }
        Assert.Single(fired);

        pb.Paused = true;
        pb.Seek(1);
        for (int i = 0; i < 30; i++) { pb.Advance(1.0 / 60); driver.Poll(fired); }
        Assert.Single(fired);                           // paused on it: nothing yet
        pb.Paused = false;
        pb.Advance(1.0 / 60); driver.Poll(fired);
        Assert.Equal(2, fired.Count);                   // first played frame fires it
    }

    [Fact]
    public void Several_Jumps_In_One_Frame_Rearm_From_The_Lowest_And_Resume_From_The_Last()
    {
        var s = new ReplayTriggerSchedule();
        s.Add(10, "a");
        s.Add(20, "b");
        Assert.Equal(new[] { "a", "b" }, Run(s, 0, 25));
        var fire = new List<string>();
        // seek 10, then seek 20, then one frame of play: "b" (on the last target) fires; "a" is re-armed but behind.
        s.UpdateAfterJump(rearmFrom: 10, resumeFrom: 20, now: 20.016, fire);
        Assert.Equal(new[] { "b" }, fire);
        Assert.True(s.List().Single(x => x.Command == "a").Armed);
        // A jump followed by backward motion (rewind started): re-arm from where it ended, fire nothing.
        fire.Clear();
        s.UpdateAfterJump(rearmFrom: 15, resumeFrom: 15, now: 14.9, fire);
        Assert.Empty(fire);
        Assert.True(s.List().All(x => x.Armed));
    }

    // ---------------------------------------------------------------------------------------------
    //  Speed ladder + key layer
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1f, 1, 2f)]
    [InlineData(1f, -1, 0.5f)]
    [InlineData(4f, 1, 4f)]
    [InlineData(0.25f, -1, 0.25f)]
    [InlineData(1.5f, 1, 2f)]        // off-ladder (set from the console): the next rung up
    [InlineData(1.5f, -1, 1f)]
    [InlineData(-1f, 1, 2f)]         // rewinding: the ladder means forward play
    [InlineData(float.NaN, 1, 2f)]
    public void Speed_Ladder_Steps_From_The_Current_Speed(float speed, int dir, float expected)
        => Assert.Equal(expected, ReplaySpeedLadder.Next(speed, dir));

    [Fact]
    public void Key_Layer_Defaults_Bind_And_Unbind()
    {
        var keys = new ReplayKeyLayer();
        Assert.Equal("demo_pause", keys.Lookup("P"));
        Assert.Equal("demo_step -1", keys.Lookup(","));
        Assert.Null(keys.Lookup("LEFTARROW"));   // arrows belong to free-fly movement now
        Assert.Null(keys.Lookup("w"));

        keys.Bind("k", "demo_seek +30");
        Assert.Equal("demo_seek +30", keys.Lookup("K"));
        keys.Bind("k", "");
        Assert.Null(keys.Lookup("k"));
        Assert.True(keys.Unbind("p"));
        Assert.Null(keys.Lookup("p"));
        keys.UnbindAll();
        Assert.Empty(keys.List());
        keys.ResetToDefaults();
        Assert.Equal(ReplayKeyLayer.Defaults.Count, keys.List().Count());
    }

    [Fact]
    public void Key_Layer_Normalizes_Names_And_Matches_The_Typed_Character()
    {
        var keys = new ReplayKeyLayer(name => name.Equals("PGUP", StringComparison.OrdinalIgnoreCase) ? "PageUp" : null);
        Assert.Equal("demo_seek +5", keys.Lookup("PageUp"));          // typed PGUP, pressed key encodes "PageUp"
        Assert.Equal("demo_slower", keys.Lookup("BracketLeft", "[")); // symbol key: matched by its character
        Assert.Null(keys.Lookup(null, null));
    }
}
