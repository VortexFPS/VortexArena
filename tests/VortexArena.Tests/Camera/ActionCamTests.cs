using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Net;
using VortexArena.Net.Camera;
using VortexArena.Net.Demo;
using Xunit;

namespace VortexArena.Tests.Camera;

// [T79] The action camera: rooms (PVS and trace flood), anchor scoring, room-change cuts with hysteresis, never
// inside a wall, aim-target framing, determinism at arbitrary times, and the live (now-only) vs replay
// (time-addressable) adapters. planning/specs/demo-replay-and-spectator.md §8 "Action camera (T79)".
public class ActionCamTests
{
    private const float Feet = 24f; // a player's origin above the floor (Xonotic PL_MIN z = -24)

    private static Vector3 At(float x, float y) => new(x, y, Feet);

    private static readonly Vector3 LookPlusX = new(0f, 0f, 0f);

    /// <summary>A walk from the middle of room A, through the doorway, to the middle of room B, facing +X.</summary>
    private static PathSampler Crossing(bool addressable = true) => new(t => (PathSampler.Walk(t,
        (4.0, At(256f, 256f)), (6.0, At(470f, 256f)), (7.0, At(660f, 256f)), (9.0, At(856f, 256f))), LookPlusX),
        addressable: addressable);

    private static CameraContext Ctx(double t, IEntitySampler sampler, IWorldQuery world, int follow = 1, float dt = 1f / 60f)
        => new(t, dt, sampler, world, follow);

    /// <summary>Run a director at 60 fps over [from, to) and return every pose with the time it was asked for.</summary>
    private static List<(double T, ViewPose Pose, bool Cut, ActionCamState State)> Run(ActionCamDirector d,
        IEntitySampler sampler, IWorldQuery world, double from, double to, Action<double>? beforeFrame = null, bool enter = true)
    {
        var poses = new List<(double, ViewPose, bool, ActionCamState)>();
        if (enter)
            d.Enter(Ctx(from, sampler, world), null);
        int frames = (int)Math.Round((to - from) * 60.0);
        for (int i = 0; i < frames; i++)
        {
            double t = from + i / 60.0;
            beforeFrame?.Invoke(t);
            ViewPose? p = d.Evaluate(Ctx(t, sampler, world));
            if (p is { } pose)
                poses.Add((t, pose, d.WantsCut, d.LastState));
        }
        return poses;
    }

    private static Vector3 Eye(PathSampler s, double t)
    {
        Assert.True(s.TrySample(s.Id, t, out var pose));
        return pose.Origin + new Vector3(0f, 0f, ActionCamDirector.EyeHeight);
    }

    private static void AssertNotInWall(BoxWorld world, Vector3 origin)
    {
        Assert.True(world.IsOpen(origin), $"camera at {origin} is inside a wall");
        Assert.False(world.TraceBox(origin, ActionCamDirector.BoxMins, ActionCamDirector.BoxMaxs, origin).StartSolid,
            $"camera box at {origin} overlaps a wall");
    }

    // ---- rooms ---------------------------------------------------------------------------------------------

    [Fact]
    public void Rooms_With_Pvs_Are_Clusters()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        var rooms = new ActionCamRooms();
        Assert.Equal(0, rooms.RoomAt(world, new Vector3(100f, 100f, 60f)));
        Assert.Equal(0, rooms.RoomAt(world, new Vector3(400f, 450f, 200f)));
        Assert.Equal(1, rooms.RoomAt(world, new Vector3(900f, 100f, 60f)));
        Assert.Equal(ActionCamRooms.Unknown, rooms.RoomAt(world, new Vector3(556f, 100f, 60f))); // inside the wall
        Assert.Equal(0, rooms.FloodTraces);
    }

    [Fact]
    public void Rooms_Without_Pvs_Flood_By_Sight_And_A_Narrow_Door_Separates_Them()
    {
        BoxWorld world = BoxWorld.TwoRooms(doorWidth: 64f, pvs: false);
        var rooms = new ActionCamRooms();
        long a1 = rooms.RoomAt(world, new Vector3(100f, 100f, 60f));
        long a2 = rooms.RoomAt(world, new Vector3(450f, 400f, 200f));
        long b = rooms.RoomAt(world, new Vector3(900f, 100f, 60f));
        Assert.True(ActionCamRooms.IsFlooded(a1));
        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.True(ActionCamRooms.Known(b));
        Assert.True(rooms.FloodTraces > 0);
    }

    [Fact]
    public void Rooms_Without_Pvs_A_Wide_Archway_Joins_Them()
    {
        BoxWorld world = BoxWorld.TwoRooms(doorWidth: 384f, doorHeight: 224f, pvs: false);
        var rooms = new ActionCamRooms();
        Assert.Equal(rooms.RoomAt(world, new Vector3(100f, 100f, 60f)), rooms.RoomAt(world, new Vector3(900f, 100f, 60f)));
    }

    [Fact]
    public void Rooms_Flood_Answer_Does_Not_Depend_On_Query_Order()
    {
        BoxWorld world = BoxWorld.TwoRooms(pvs: false);
        var points = new[]
        {
            new Vector3(900f, 100f, 60f), new Vector3(100f, 100f, 60f), new Vector3(556f, 256f, 60f),
            new Vector3(450f, 400f, 200f), new Vector3(1000f, 480f, 200f),
        };
        var forward = new ActionCamRooms();
        long[] a = points.Select(p => forward.RoomAt(world, p)).ToArray();
        var backward = new ActionCamRooms();
        long[] b = points.Reverse().Select(p => backward.RoomAt(world, p)).Reverse().ToArray();
        Assert.Equal(a, b);
        // The doorway point (inside the 64-wide door, between the probes) belongs to a room, not to nowhere.
        Assert.True(ActionCamRooms.Known(a[2]));
    }

    // ---- anchors -------------------------------------------------------------------------------------------

    [Fact]
    public void Anchor_Is_In_The_Players_Room_In_Sight_In_Range_And_Clear_Of_Walls()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        var sampler = new PathSampler(_ => (At(256f, 256f), new Vector3(0f, 45f, 0f)));
        var d = new ActionCamDirector();
        ViewPose pose = d.Evaluate(Ctx(1.0, sampler, world))!.Value;
        Vector3 eye = Eye(sampler, 1.0);
        AssertNotInWall(world, pose.Origin);
        Assert.Equal(0, world.ClusterAt(pose.Origin));
        Assert.True(ActionCamDirector.HasSight(world, pose.Origin, eye));
        float distance = Vector3.Distance(pose.Origin, eye);
        ActionCamSettings s = ActionCamSettings.Default;
        Assert.InRange(distance, s.MinDistance, s.MaxDistance);
        Assert.Equal(0f, pose.Angles.Z); // no roll, ever
    }

    [Fact]
    public void Anchor_Frames_The_Player_And_What_They_Look_At()
    {
        // The player in room A's corner looks across the room at the far wall: both must be in front of the camera.
        BoxWorld world = BoxWorld.TwoRooms();
        var view = new Vector3(10f, 30f, 0f); // a little down, toward +X+Y
        var sampler = new PathSampler(_ => (At(96f, 96f), view));
        var d = new ActionCamDirector();
        ViewPose pose = default;
        for (int i = 0; i < 120; i++) // two seconds: the look spring settles
            pose = d.Evaluate(Ctx(1.0 + i / 60.0, sampler, world))!.Value;
        Vector3 eye = Eye(sampler, 3.0);
        Vector3 aim = world.TraceLine(eye, eye + new ViewPose(Vector3.Zero, view).Forward * ActionCamDirector.AimRange).EndPos;
        Vector3 f = pose.Forward;
        float ToEye = Angle(f, eye - pose.Origin), ToAim = Angle(f, aim - pose.Origin);
        Assert.True(ToEye < 45f, $"player {ToEye:0.0}° off the view axis");
        Assert.True(ToAim < 45f, $"aim point {ToAim:0.0}° off the view axis");
        Assert.True(Angle(eye - pose.Origin, aim - pose.Origin) <= ActionCamDirector.MaxFramingAngle);
    }

    [Fact]
    public void Without_View_Angles_The_Body_Yaw_Is_The_Aim()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        // Body yaw 90 (+Y), no view angles: the camera should not sit in front of the player looking back at them.
        var sampler = new PathSampler(_ => (At(256f, 128f), (Vector3?)null));
        var withYaw = new BodyYawSampler(sampler, 90f);
        var d = new ActionCamDirector();
        ViewPose pose = d.Evaluate(Ctx(1.0, withYaw, world))!.Value;
        Vector3 eye = Eye(sampler, 1.0);
        Assert.True(pose.Origin.Y < eye.Y + 1f, $"camera at {pose.Origin} is in front of a player facing +Y");
    }

    // ---- cuts ----------------------------------------------------------------------------------------------

    [Fact]
    public void Room_Change_Cuts_Into_The_New_Room_After_The_Dwell()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Crossing();
        var d = new ActionCamDirector();
        var poses = Run(d, sampler, world, 0.0, 14.0);

        // In room A, the camera is in room A; settled in room B, it is in room B.
        foreach (var (t, pose, _, _) in poses.Where(p => p.T < 5.5))
            Assert.Equal(0, world.ClusterAt(pose.Origin));
        foreach (var (t, pose, _, _) in poses.Where(p => p.T > 11.0))
            Assert.Equal(1, world.ClusterAt(pose.Origin));

        // Cuts are rare and never closer together than the minimum shot, except a forced (occlusion) one.
        var cutTimes = poses.Where(p => p.Cut).Select(p => p.T).ToList();
        Assert.InRange(cutTimes.Count, 1, 4);
        // The cut into room B comes no sooner than the dwell after the player entered it (x > 600 at t ≈ 6.7).
        double enteredB = 6.0 + (600.0 - 470.0) / (660.0 - 470.0);
        var intoB = poses.First(p => world.ClusterAt(p.Pose.Origin) == 1);
        Assert.True(intoB.T >= enteredB - 0.05, $"cut into room B at {intoB.T:0.00}, player entered at {enteredB:0.00}");
        foreach (var (t, pose, _, _) in poses)
            AssertNotInWall(world, pose.Origin);
    }

    [Fact]
    public void Hovering_Across_A_Cluster_Line_Does_Not_Cut()
    {
        // One open hall split into two PVS clusters at x = 256. The player steps back and forth across the line
        // every 0.15 s: shorter than the room dwell, so the shot holds.
        BoxWorld world = new BoxWorld { Pvs = true }
            .Add(new Vector3(0f, 0f, 0f), new Vector3(256f, 512f, 256f), 0)
            .Add(new Vector3(256f, 0f, 0f), new Vector3(512f, 512f, 256f), 3);
        var sampler = new PathSampler(t => ((int)Math.Floor(t / 0.15) % 2 == 0 ? At(236f, 256f) : At(276f, 256f), LookPlusX));
        var d = new ActionCamDirector();
        var poses = Run(d, sampler, world, 0.0, 6.0);
        Assert.Single(poses.Select(p => p.Pose.Origin).Distinct());
        Assert.DoesNotContain(poses, p => p.Cut);
    }

    [Fact]
    public void Room_Dwell_Zero_Still_Respects_The_Minimum_Shot()
    {
        BoxWorld world = new BoxWorld { Pvs = true }
            .Add(new Vector3(0f, 0f, 0f), new Vector3(256f, 512f, 256f), 0)
            .Add(new Vector3(256f, 0f, 0f), new Vector3(512f, 512f, 256f), 3);
        var sampler = new PathSampler(t => ((int)Math.Floor(t / 0.3) % 2 == 0 ? At(200f, 256f) : At(312f, 256f), LookPlusX));
        var d = new ActionCamDirector { Settings = () => ActionCamSettings.Default with { RoomDwellSeconds = 0f, MinShotSeconds = 2f } };
        var poses = Run(d, sampler, world, 0.0, 8.0);
        var cuts = poses.Where(p => p.Cut).Select(p => p.T).ToList();
        for (int i = 1; i < cuts.Count; i++)
            Assert.True(cuts[i] - cuts[i - 1] >= 2.0 - 1e-6, $"cuts at {cuts[i - 1]:0.00} and {cuts[i]:0.00}");
    }

    [Fact]
    public void Occlusion_Re_Places_The_Camera_And_It_Keeps_Sight_Of_The_Player()
    {
        // The player circles the pillar: any fixed camera loses them behind it, so the camera must move.
        BoxWorld world = BoxWorld.PillarRoom();
        var centre = new Vector3(512f, 512f, Feet);
        var sampler = new PathSampler(t =>
        {
            double a = t * 0.6;
            var p = centre + new Vector3((float)Math.Cos(a) * 320f, (float)Math.Sin(a) * 320f, 0f);
            return (p, new Vector3(0f, (float)(a * 180.0 / Math.PI) + 90f, 0f));
        });
        var d = new ActionCamDirector();
        var poses = Run(d, sampler, world, 0.0, 12.0);
        Assert.True(poses.Count(p => p.Cut) >= 2, "the camera never moved while the player went behind the pillar");
        int seen = poses.Count(p => ActionCamDirector.HasSight(world, p.Pose.Origin, Eye(sampler, p.T)));
        Assert.True(seen >= poses.Count * 0.9, $"player in sight in only {seen} of {poses.Count} frames");
        // An occluded stretch never outlasts the occlusion delay plus a tick (the re-pick).
        double limit = ActionCamSettings.Default.OcclusionSeconds + 2 * ActionCamDirector.TickSeconds + 1e-6;
        double hiddenSince = double.NaN;
        foreach (var (t, pose, _, _) in poses)
        {
            bool visible = ActionCamDirector.HasSight(world, pose.Origin, Eye(sampler, t));
            if (visible)
                hiddenSince = double.NaN;
            else if (double.IsNaN(hiddenSince))
                hiddenSince = t;
            else
                Assert.True(t - hiddenSince <= limit, $"player hidden from {hiddenSince:0.00} to {t:0.00}");
        }
        foreach (var (_, pose, _, _) in poses)
            AssertNotInWall(world, pose.Origin);
    }

    [Fact]
    public void A_Teleport_Cuts_At_Once()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        var sampler = new PathSampler(t => (t < 3.0 ? At(256f, 256f) : At(856f, 256f), LookPlusX));
        var d = new ActionCamDirector();
        var poses = Run(d, sampler, world, 0.0, 4.0);
        var first = poses.First(p => p.T >= 3.0 + ActionCamDirector.TickSeconds + 1e-6);
        Assert.Equal(1, world.ClusterAt(first.Pose.Origin));
        Assert.Contains(poses, p => p.Cut && p.T >= 3.0 && p.T < 3.0 + 2 * ActionCamDirector.TickSeconds);
    }

    [Fact]
    public void A_Seek_Restarts_The_Interactive_Camera_With_A_Cut_And_No_Dwell()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Crossing();
        var d = new ActionCamDirector();
        Run(d, sampler, world, 0.0, 2.0);
        d.OnTimelineDiscontinuity();
        ViewPose? pose = d.Evaluate(Ctx(12.0, sampler, world));
        Assert.True(d.WantsCut);
        Assert.Equal(1, world.ClusterAt(pose!.Value.Origin));
    }

    [Fact]
    public void A_Tight_Room_Falls_Back_To_A_Traced_Chase_And_Stays_Out_Of_The_Walls()
    {
        // A 96-unit cupboard: nothing scores (all too close), the traced pull-back still finds a legal spot.
        BoxWorld world = new BoxWorld { Pvs = true }.Add(new Vector3(0f, 0f, 0f), new Vector3(96f, 96f, 128f), 0);
        var sampler = new PathSampler(_ => (At(48f, 48f), LookPlusX));
        var d = new ActionCamDirector();
        foreach (var (_, pose, _, _) in Run(d, sampler, world, 0.0, 2.0))
            AssertNotInWall(world, pose.Origin);
    }

    [Fact]
    public void No_Subject_Is_No_Opinion_Unless_AutoSubject()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Crossing();
        Assert.Null(new ActionCamDirector().Evaluate(Ctx(1.0, sampler, world, follow: 0)));
        var auto = new ActionCamDirector { AutoSubject = true };
        Assert.NotNull(auto.Evaluate(Ctx(1.0, sampler, world, follow: 0)));
        Assert.Equal(sampler.Id, auto.LastState.Subject);
        // A subject that is not there yet: no opinion (the host holds), not a crash.
        Assert.Null(new ActionCamDirector().Evaluate(Ctx(1.0, new PathSampler(_ => null), world)));
    }

    // ---- time ----------------------------------------------------------------------------------------------

    [Fact]
    public void Look_Is_Continuous_Between_Ticks_And_Never_Rolls()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        var sampler = new PathSampler(t => (At(150f + (float)(t * 40.0), 256f), new Vector3(0f, (float)(t * 30.0), 0f)));
        var d = new ActionCamDirector { Settings = () => ActionCamSettings.Default with { MaxShotSeconds = 0f } };
        var poses = Run(d, sampler, world, 0.0, 4.0);
        for (int i = 1; i < poses.Count; i++)
        {
            if (poses[i].Cut)
                continue;
            Assert.Equal(0f, poses[i].Pose.Angles.Z);
            float step = Angle(poses[i - 1].Pose.Forward, poses[i].Pose.Forward);
            Assert.True(step < 3f, $"look jumped {step:0.00}° at t={poses[i].T:0.000}");
        }
    }

    [Fact]
    public void Spring_Is_Frame_Rate_Independent()
    {
        var target = new Vector3(100f, -50f, 20f);
        Spring.Advance(Vector3.Zero, new Vector3(10f, 0f, 0f), target, 5f, 0.1f, out Vector3 p1, out Vector3 v1);
        Spring.Advance(p1, v1, target, 5f, 0.25f, out Vector3 p2, out Vector3 v2);
        Spring.Advance(Vector3.Zero, new Vector3(10f, 0f, 0f), target, 5f, 0.35f, out Vector3 q, out Vector3 w);
        Assert.True(Vector3.Distance(p2, q) < 1e-3f);
        Assert.True(Vector3.Distance(v2, w) < 1e-3f);
        // Critically damped: never overshoots a target approached from rest.
        Vector3 pos = Vector3.Zero, vel = Vector3.Zero;
        for (int i = 0; i < 200; i++)
        {
            Spring.Advance(pos, vel, new Vector3(100f, 0f, 0f), 5f, 1f / 60f, out pos, out vel);
            Assert.True(pos.X <= 100f + 1e-3f);
        }
    }

    [Fact]
    public void TimePure_Is_Deterministic_At_Arbitrary_Times_In_Any_Order()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Crossing();
        var times = Enumerable.Range(0, 400).Select(i => -3.0 + i * 0.0731).ToArray(); // crosses block boundaries

        var inOrder = ActionCamDirector.CreateShotSource();
        var expected = times.ToDictionary(t => t, t => inOrder.Evaluate(Ctx(t, sampler, world)));

        var shuffled = ActionCamDirector.CreateShotSource();
        var rng = new Random(79);
        foreach (double t in times.OrderBy(_ => rng.Next()))
            Assert.Equal(expected[t], shuffled.Evaluate(Ctx(t, sampler, world)));

        // A fresh director per query: no memo at all.
        foreach (double t in times.Where((_, i) => i % 37 == 0))
            Assert.Equal(expected[t], ActionCamDirector.CreateShotSource().Evaluate(Ctx(t, sampler, world)));

        // It honours the purity contract: no Dt, no input, no seek state.
        var noisy = ActionCamDirector.CreateShotSource();
        noisy.OnTimelineDiscontinuity();
        Assert.Equal(expected[times[123]], noisy.Evaluate(new CameraContext(times[123], 0.5f, sampler, world, 1,
            new CameraInput(5f, 5f, 1f, 1f, 1f, true, true))));
    }

    [Fact]
    public void TimePure_Frames_The_Same_Rooms_As_The_Interactive_Camera()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Crossing();
        var pure = ActionCamDirector.CreateShotSource();
        foreach (double t in new[] { 2.0, 4.5, 12.0, 13.5 })
        {
            ViewPose pose = pure.Evaluate(Ctx(t, sampler, world))!.Value;
            Assert.Equal(t < 6.0 ? 0 : 1, world.ClusterAt(pose.Origin));
            AssertNotInWall(world, pose.Origin);
        }
    }

    [Fact]
    public void Live_Adapter_Entered_At_A_Block_Start_Reproduces_The_Replay_Poses()
    {
        // The interactive camera over a now-only sampler (the live/relay/replay interpolation table) vs the time-pure
        // one over the addressable recording: entered on the cold-start tick of block 1's newer trajectory (t = 0), both
        // run the same simulation, so every pose in block 1 (t in [20, 40)) after the hand-over is the same (here
        // both trajectories saw the same standing start, so they agree from the block's first tick).
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler recording = Crossing();
        var live = new NowOnlySampler(Crossing(addressable: false));
        var interactive = new ActionCamDirector();
        var pure = ActionCamDirector.CreateShotSource();

        var livePoses = Run(interactive, live, world, 0.0, 40.0, t => live.Now = t);
        Assert.Equal(0, ActionCamDirector.ColdStartTick(ActionCamDirector.FloorTick(20.0)));
        foreach (var (t, pose, _, _) in livePoses.Where(p => p.T >= 20.0))
        {
            ViewPose expected = pure.Evaluate(Ctx(t, recording, world))!.Value;
            Assert.True(Vector3.Distance(expected.Origin, pose.Origin) < 1e-3f, $"t={t:0.000}: {pose.Origin} vs {expected.Origin}");
            Assert.True(Angle(expected.Forward, pose.Forward) < 0.05f, $"t={t:0.000}: look differs");
        }
    }

    [Fact]
    public void Only_The_TimePure_Variant_Over_An_Addressable_Sampler_Is_Capture_Safe()
    {
        var recording = Crossing();
        var live = new NowOnlySampler(Crossing(addressable: false));
        Assert.True(CameraDirectorCore.CanEvaluateDeterministically(ActionCamDirector.CreateShotSource(), recording));
        Assert.False(CameraDirectorCore.CanEvaluateDeterministically(ActionCamDirector.CreateShotSource(), live));
        Assert.False(CameraDirectorCore.CanEvaluateDeterministically(new ActionCamDirector(), recording));
        Assert.False(new ActionCamDirector().IsFirstPerson);
    }

    [Fact]
    public void Shot_Source_Factory_Knows_Action_Only()
    {
        Assert.True(ActionCamDirector.TryCreateShotSource("Action", null, out ICameraDirector d));
        Assert.True(d.IsTimePure);
        Assert.Equal(ActionCamDirector.DirectorName, d.Name);
        Assert.False(ActionCamDirector.TryCreateShotSource("follow", null, out _));
    }

    [Fact]
    public void Smooth_Rewind_Holds_The_Shot_Instead_Of_Cutting_Every_Tick()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        var sampler = new PathSampler(t => (At(150f + (float)(t * 20.0), 256f), LookPlusX));
        var d = new ActionCamDirector();
        Run(d, sampler, world, 0.0, 3.0);
        int cuts = 0;
        for (int i = 0; i < 120; i++) // play backward at -1x for two seconds
        {
            d.Evaluate(Ctx(3.0 - i / 60.0, sampler, world));
            if (d.WantsCut) cuts++;
        }
        Assert.Equal(0, cuts);
    }

    [Fact]
    public void Paused_Replay_Step_Across_Spawn_Acquires_Within_The_Same_Decision_Tick()
    {
        var world = BoxWorld.TwoRooms();
        var sampler = new PathSampler(stamp => stamp < 501 ? null : (At(256f, 256f), LookPlusX), addressable: false);
        var action = new ActionCamDirector { DemoTimeOf = stamp => stamp < 501 ? 4.02 : 4.04 };
        Assert.Null(action.Evaluate(Ctx(500, sampler, world)));
        long tick = action.LastState.Tick;
        ViewPose acquired = Assert.IsType<ViewPose>(action.Evaluate(Ctx(501, sampler, world)));
        Assert.Equal(tick, action.LastState.Tick);
        Assert.Equal(At(256f, 256f) + Vector3.UnitZ * ActionCamDirector.EyeHeight, action.LastState.Eye);
        Assert.Equal(acquired, action.Evaluate(Ctx(502, sampler, world)));
    }

    [Fact]
    public void Native_Replay_Pauses_And_Rewinds_The_Shot_But_Samples_At_The_Render_Stamp()
    {
        using var playback = new DemoPlayback(new MemoryStream(CaptureDeterminismHarness.RecordDemo()));
        var entities = new Dictionary<int, NetEntityState>();
        int player = DemoPlayback.RemapId(2);
        float stamp = 500f;
        var sampler = new PathSampler(time =>
        {
            Assert.Equal((double)stamp, time); // both the decision and the between-tick look need the drawn body
            return (entities[player].Origin, LookPlusX);
        }, player, addressable: false);
        var world = new BoxWorld { Pvs = true }.Add(new Vector3(-2000f), new Vector3(2000f), 0);
        var settings = ActionCamSettings.Default with { MaxDistance = 180f, PreferredDistance = 160f };
        var action = new ActionCamDirector
        {
            AutoSubject = true,
            DemoTimeOf = t => playback.DemoSecondsAtReplayTime((float)t),
            Settings = () => settings,
        };
        var core = new CameraDirectorCore();
        core.Register(action);

        ViewPose Frame(double elapsed)
        {
            playback.Advance(elapsed);
            stamp += (float)elapsed;
            entities.Clear();
            playback.CopyEntities(entities, stamp);
            return Assert.IsType<ViewPose>(core.HostFrame("action", Ctx(stamp, sampler, world, follow: 0),
                core.Active is not null, null, false, 0f));
        }

        ViewPose first = Frame(4.05); // between decision ticks
        ActionCamState held = action.LastState;
        playback.Paused = true;
        Assert.Equal(first, Frame(0.7));
        Assert.Equal(held, action.LastState);

        playback.SetSpeed(-1f);
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(first.Origin, Frame(0.1).Origin);
            Assert.Equal(entities[player].Origin + Vector3.UnitZ * ActionCamDirector.EyeHeight, action.LastState.Eye);
            Assert.False(action.WantsCut);
        }
        Assert.True(Vector3.Distance(first.Origin, action.LastState.Eye) > settings.MaxDistance);
    }

    [Fact]
    public void Host_Switch_Into_Action_Works_Through_The_Core()
    {
        BoxWorld world = BoxWorld.TwoRooms();
        PathSampler sampler = Crossing();
        var core = new CameraDirectorCore();
        core.Register(new FreeFlyDirector());
        core.Register(new ActionCamDirector());
        core.FollowedId = 1;
        Assert.NotNull(core.HostFrame("freefly", Ctx(1.0, sampler, world), false, () => new ViewPose(new Vector3(100f, 100f, 100f), Vector3.Zero), false, 0.3f));
        ViewPose? p = core.HostFrame("action", Ctx(1.02, sampler, world), true, null, false, 0.3f);
        Assert.NotNull(p);
        Assert.True(core.Blending);
        Assert.Equal(ActionCamDirector.DirectorName, core.Active!.Name);
    }

    [Fact]
    public void Cost_Is_A_Few_Traces_Per_Frame_Between_Re_Picks()
    {
        // Per frame between decisions: one aim trace for the fresh sample; per tick: the aim trace, the room, the
        // sight check. A re-pick is a burst (≈60 candidates × a few traces), a few times per shot at most.
        BoxWorld world = BoxWorld.TwoRooms(pvs: false);
        PathSampler sampler = Crossing();
        var d = new ActionCamDirector();
        Run(d, sampler, world, 0.0, 2.0); // cold pick + room floods
        int before = world.Traces;
        var poses = Run(d, sampler, world, 2.0, 4.0, enter: false); // player standing still: no re-pick
        Assert.True(poses.All(p => !p.Cut));
        double perFrame = (world.Traces - before) / (double)poses.Count;
        Assert.True(perFrame < 4.0, $"{perFrame:0.00} traces per frame while nothing happens");
    }

    // ---- review round (2026-12-17): split halls, open ground, cost, hand-over, rewind, warpzones ----------------

    [Fact]
    public void Walking_Across_A_Cluster_Line_In_One_Hall_And_Staying_Does_Not_Cut()
    {
        // One open hall split into clusters 0 and 3 at x = 512. The player walks from x = 400 to x = 620 and stays,
        // looking +Y, in plain sight throughout: the room-change re-pick (after dwell + min shot) keeps the anchor,
        // which still sees them through wide-open space.
        BoxWorld world = BoxWorld.SplitHall();
        var sampler = new PathSampler(t => (PathSampler.Walk(t, (2.0, At(400f, 300f)), (3.0, At(620f, 300f))),
            new Vector3(0f, 90f, 0f)));
        var d = new ActionCamDirector();
        var poses = Run(d, sampler, world, 0.0, 10.0);
        Assert.Equal(3, world.ClusterAt(Eye(sampler, 5.0)));
        Assert.Single(poses.Select(p => p.Pose.Origin).Distinct());
        Assert.DoesNotContain(poses, p => p.Cut);
        Assert.Equal(1, poses[^1].State.Cuts);
    }

    [Fact]
    public void A_Doorway_Into_Another_Cluster_Still_Cuts_After_The_Dwell()
    {
        // The counterpart: a narrow door is not wide-open space, so the room change still moves the camera.
        BoxWorld world = BoxWorld.TwoRooms(doorWidth: 64f);
        PathSampler sampler = Crossing();
        var poses = Run(new ActionCamDirector(), sampler, world, 0.0, 12.0);
        Assert.Equal(1, world.ClusterAt(poses[^1].Pose.Origin));
    }

    [Fact]
    public void Open_Ground_Without_Pvs_Keeps_One_Shot_And_Stable_Rooms()
    {
        // A 4096² open field (no PVS, far beyond one flood): three steps with 2 s pauses, in plain sight.
        BoxWorld world = BoxWorld.OpenField(4096f);
        // (Three 150 qu steps: the walk stays inside the camera's distance band, so nothing but a room change could
        // re-place it, and it crosses the x = 2048 block line.)
        var sampler = new PathSampler(t => (PathSampler.Walk(t,
            (1.0, At(2000f, 2000f)), (1.5, At(2150f, 2000f)), (3.5, At(2150f, 2000f)), (4.0, At(2300f, 2000f)),
            (6.0, At(2300f, 2000f)), (6.5, At(2450f, 2000f))), LookPlusX));
        var d = new ActionCamDirector();
        var poses = Run(d, sampler, world, 0.0, 10.0);
        Assert.DoesNotContain(poses, p => p.Cut);

        // Rooms on open ground are fixed blocks: the same answer from any start, in any order.
        var a = new ActionCamRooms();
        var b = new ActionCamRooms();
        var points = Enumerable.Range(0, 12).Select(i => new Vector3(1900f + i * 70f, 1900f + i * 9f, 60f)).ToArray();
        long[] ra = points.Select(p => a.RoomAt(world, p)).ToArray();
        long[] rb = points.Reverse().Select(p => b.RoomAt(world, p)).Reverse().ToArray();
        Assert.Equal(ra, rb);
        Assert.All(ra, r => Assert.True(ActionCamRooms.IsFlooded(r)));
        Assert.True(ra.Distinct().Count() <= 2, "a 770 qu walk crosses at most one 1024 qu block line");
    }

    [Theory]
    [InlineData(1024f)]
    [InlineData(2048f)]
    [InlineData(4096f)]
    public void Flood_Cost_On_Open_Ground_Is_Bounded(float size)
    {
        BoxWorld world = BoxWorld.OpenField(size);
        float mid = size / 2f;
        // The player runs at 300 qu/s for 8 s (2,400 qu: well into unexplored space on the big fields).
        var sampler = new PathSampler(t => (PathSampler.Walk(t, (0.0, At(mid - 1200f * (size / 4096f), mid)),
            (8.0, At(mid + 1200f * (size / 4096f), mid))), LookPlusX));
        var d = new ActionCamDirector();
        d.Enter(Ctx(0.0, sampler, world), null);
        int worst = 0, first = 0;
        for (int i = 0; i < 8 * 60; i++)
        {
            int before = world.Traces;
            d.Evaluate(Ctx(i / 60.0, sampler, world));
            int cost = world.Traces - before;
            if (i == 0) first = cost;
            else worst = Math.Max(worst, cost);
        }
        // One cold pick + at most InteractiveFloodBudget floods of at most MaxFloodCells cells. (Measured 2026-12-17:
        // about 1,230 first and 660 worst after on every size; before the fix 1,878 / 12,047 / 17,208 first.)
        Assert.True(first < 3000, $"first evaluation: {first} traces");
        Assert.True(worst < 3000, $"worst later frame: {worst} traces");
    }

    [Fact]
    public void A_Recording_That_Teleports_Every_Tick_Cannot_Flood_The_Map_In_One_Frame()
    {
        BoxWorld world = BoxWorld.OpenField(8192f);
        // Hostile data: a new far-away spot every decision tick.
        var sampler = new PathSampler(t =>
        {
            long k = (long)Math.Floor(t * 10.0 + 1e-9);
            float x = 300f + (k * 1543L % 7600L), y = 300f + (k * 2741L % 7600L);
            return (At(x, y), LookPlusX);
        });
        var d = new ActionCamDirector();
        d.Enter(Ctx(0.0, sampler, world), null);
        int worst = 0;
        for (int i = 0; i < 120; i++)
        {
            int before = world.Traces;
            d.Evaluate(Ctx(i * 0.5, sampler, world)); // fast forward: five ticks a frame
            worst = Math.Max(worst, world.Traces - before);
        }
        // Measured 2026-12-17: about 3,800 (five forced re-picks and two floods); 88,525 before the flood budget.
        Assert.True(worst < 6000, $"worst frame: {worst} traces");
    }

    [Fact]
    public void Rooms_Flood_Answer_Does_Not_Depend_On_Query_Order_With_Asymmetric_Traces()
    {
        // A BSP whose traces are not symmetric: a ray going -X across x = 560 starts solid (a brush edge), the same
        // ray going +X is clear. Faces are traced in one canonical direction, so the order of queries cannot matter.
        BoxWorld Make()
        {
            BoxWorld w = BoxWorld.TwoRooms(doorWidth: 384f, doorHeight: 224f, pvs: false);
            w.BlockLine = (s, e) => s.X > 560f && e.X < 560f;
            return w;
        }
        // Forward starts in room B (its flood reaches the arch from the east), backward in room A (from the west).
        var points = new[]
        {
            new Vector3(900f, 100f, 60f), new Vector3(1000f, 480f, 200f), new Vector3(556f, 256f, 60f),
            new Vector3(450f, 400f, 200f), new Vector3(100f, 100f, 60f),
        };
        BoxWorld w1 = Make(), w2 = Make();
        var forward = new ActionCamRooms();
        long[] a = points.Select(p => forward.RoomAt(w1, p)).ToArray();
        var backward = new ActionCamRooms();
        long[] b = points.Reverse().Select(p => backward.RoomAt(w2, p)).Reverse().ToArray();
        Assert.Equal(a, b);
    }

    [Fact]
    public void TimePure_Hands_Over_Between_Trajectories_Without_Cutting_On_The_Block_Beat()
    {
        // The player sways slowly in one area of the pillar room while turning: cold picks at different moments
        // disagree, which is what used to make the time-pure camera cut on every 10 s block boundary.
        BoxWorld world = BoxWorld.PillarRoom();
        var sampler = new PathSampler(t => (At(200f + 60f * MathF.Sin((float)t * 0.3f), 200f + 60f * MathF.Cos((float)t * 0.23f)),
            new Vector3(0f, (float)(t * 30.0 % 360.0), 0f)));
        var pure = ActionCamDirector.CreateShotSource();
        var interactive = new ActionCamDirector();
        interactive.Enter(Ctx(0.0, sampler, world), null);
        int pureChanges = 0, interactiveChanges = 0, onBeat = 0;
        Vector3? lastPure = null, lastInteractive = null;
        for (int i = 0; i < 60 * 60; i++)
        {
            double t = i / 60.0;
            Vector3 p = pure.Evaluate(Ctx(t, sampler, world))!.Value.Origin;
            Vector3 q = interactive.Evaluate(Ctx(t, sampler, world))!.Value.Origin;
            if (lastPure is { } lp && lp != p)
            {
                pureChanges++;
                if (i % 600 == 0) onBeat++;
            }
            if (lastInteractive is { } li && li != q) interactiveChanges++;
            lastPure = p;
            lastInteractive = q;
        }
        Assert.True(onBeat <= 1, $"{onBeat} anchor changes on block boundaries ({pureChanges} in all, interactive {interactiveChanges})");
        Assert.True(pureChanges <= interactiveChanges + 2, $"time-pure {pureChanges} vs interactive {interactiveChanges}");
    }

    [Fact]
    public void TimePure_Shows_One_Of_Its_Two_Trajectories_And_Hands_Over_Once_Per_Block()
    {
        // Block 1 (t in [20, 40)): the poses are those of the interactive camera entered at t = -20 (the older
        // trajectory) up to a hand-over, and of the one entered at t = 0 (the newer) after it; never back. The player
        // sways and turns, so the two pasts differ.
        BoxWorld world = BoxWorld.PillarRoom();
        var sampler = new PathSampler(t => (At(200f + 60f * MathF.Sin((float)t * 0.3f), 200f + 60f * MathF.Cos((float)t * 0.23f)),
            new Vector3(0f, (float)(t * 30.0 % 360.0), 0f)));
        var older = Run(new ActionCamDirector(), sampler, world, -20.0, 40.0).Where(p => p.T >= 20.0 - 1e-9).ToList();
        var newer = Run(new ActionCamDirector(), sampler, world, 0.0, 40.0).Where(p => p.T >= 20.0 - 1e-9).ToList();
        Assert.Equal(older.Count, newer.Count);
        var pure = ActionCamDirector.CreateShotSource();
        bool handedOver = false;
        for (int i = 0; i < newer.Count; i++)
        {
            ViewPose p = pure.Evaluate(Ctx(newer[i].T, sampler, world))!.Value;
            bool isNew = Vector3.Distance(p.Origin, newer[i].Pose.Origin) < 1e-3f && Angle(p.Forward, newer[i].Pose.Forward) < 0.05f;
            bool isOld = Vector3.Distance(p.Origin, older[i].Pose.Origin) < 1e-3f && Angle(p.Forward, older[i].Pose.Forward) < 0.05f;
            Assert.True(isNew || isOld, $"t={newer[i].T:0.000}: neither trajectory");
            if (handedOver)
                Assert.True(isNew, $"t={newer[i].T:0.000}: went back to the older trajectory");
            handedOver |= isNew && !isOld;
        }
    }

    [Fact]
    public void Rewind_Across_Rooms_Holds_The_Shot_And_Cuts_Only_When_Sight_Is_Lost()
    {
        // Forward across the doorway into room B, then -1x back into room A. Rewinding never counts a room change
        // (the shot holds); a re-placement happens only when the anchor can no longer see the player.
        BoxWorld world = BoxWorld.TwoRooms(doorWidth: 64f);
        PathSampler sampler = Crossing();
        var d = new ActionCamDirector();
        Run(d, sampler, world, 0.0, 10.0);
        Vector3 anchor = d.LastState.Anchor;
        for (int i = 0; i < 6 * 60; i++)
        {
            double t = 10.0 - i / 60.0;
            d.Evaluate(Ctx(t, sampler, world));
            ActionCamState st = d.LastState;
            Assert.Equal(0, st.PendingRun);
            Assert.Equal(0, st.RangeRun);
            if (st.Anchor != anchor)
            {
                // Only a lost line of sight (for the occlusion time) re-places it.
                Assert.False(ActionCamDirector.HasSight(world, anchor, Eye(sampler, ActionCamDirector.FloorTick(t) * ActionCamDirector.TickSeconds)),
                    $"t={t:0.00}: cut while the old anchor still saw the player");
                anchor = st.Anchor;
            }
        }
    }

    [Fact]
    public void A_Cupboard_Beside_A_Warpzone_Puts_The_Camera_Outside_The_Players_Head()
    {
        // A 120 qu cupboard: no ring or geometry candidate is far enough away, so the chase fallback runs — and the
        // pull-back behind the player crosses a warpzone at x = 40. The camera must stay on this side, not at the eye.
        var inner = new BoxWorld().Add(new Vector3(0f, 0f, 0f), new Vector3(120f, 120f, 160f));
        var world = new WarpPlaneWorld(inner, 40f);
        var sampler = new PathSampler(_ => (At(60f, 60f), LookPlusX));
        ViewPose pose = new ActionCamDirector().Evaluate(Ctx(1.0, sampler, world))!.Value;
        Vector3 eye = Eye(sampler, 1.0);
        Assert.True(Vector3.Distance(pose.Origin, eye) >= 16f, $"camera at {pose.Origin}, eye {eye}");
        Assert.True(pose.Origin.X >= 40f, "the camera crossed the warpzone");
        AssertNotInWall(inner, pose.Origin);
    }

    // ---- settings ------------------------------------------------------------------------------------------

    [Fact]
    public void Settings_From_Cvars_Are_Sanitised()
    {
        var values = new Dictionary<string, float>
        {
            ["cl_actioncam_distance"] = float.NaN,
            ["cl_actioncam_min_distance"] = -5f,
            ["cl_actioncam_max_distance"] = 10f,
            ["cl_actioncam_aim_bias"] = 3f,
            ["cl_actioncam_fov"] = 500f,
        };
        ActionCamSettings s = ActionCamSettings.FromCvars(n => values.TryGetValue(n, out float v) ? v : null);
        Assert.Equal(32f, s.MinDistance);
        Assert.True(s.MaxDistance >= s.MinDistance + 64f);
        Assert.InRange(s.PreferredDistance, s.MinDistance, s.MaxDistance);
        Assert.Equal(1f, s.AimBias);
        Assert.Equal(170f, s.Fov);
        Assert.Equal(ActionCamSettings.Default.LookRate, s.LookRate);
        Assert.All(ActionCamSettings.Cvars, c => Assert.StartsWith("cl_actioncam_", c.Name));
        Assert.Equal(ActionCamSettings.Default, ActionCamSettings.FromCvars(_ => null));
    }

    private static float Angle(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-6f || lb < 1e-6f)
            return 0f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / (la * lb), -1f, 1f)) * (180f / MathF.PI);
    }

    /// <summary>A sampler whose players report a body yaw but no view angles (a v2 demo, a legacy non-recorder).</summary>
    private sealed class BodyYawSampler : IEntitySampler
    {
        private readonly PathSampler _inner;
        private readonly float _yaw;

        public BodyYawSampler(PathSampler inner, float yaw)
        {
            _inner = inner;
            _yaw = yaw;
        }

        public bool IsTimeAddressable => true;
        public void GetEntities(List<CameraEntity> into) => _inner.GetEntities(into);

        public bool TrySample(int id, double time, out EntityPose pose)
        {
            if (!_inner.TrySample(id, time, out EntityPose p))
            {
                pose = default;
                return false;
            }
            pose = new EntityPose(p.Origin, new Vector3(0f, _yaw, 0f), null);
            return true;
        }
    }
}
