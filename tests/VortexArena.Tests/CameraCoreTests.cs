using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Formats.Bsp;
using VortexArena.Net;
using VortexArena.Net.Camera;
using Xunit;

namespace VortexArena.Tests;

// [T77] Camera core: ViewPose math, the director host's cut/blend logic, the refactored spectator directors
// (follow re-acquire, traced chase placement, free fly), the world-query and entity-sampler adapters.
// planning/specs/demo-replay-and-spectator.md §8 "Camera core".

internal static class CamAssert
{
    public static void Near(Vector3 expected, Vector3 actual, float tol = 1e-3f)
        => Assert.True(Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual}");

    public static void AnglesNear(Vector3 expected, Vector3 actual, float tol = 1e-2f)
    {
        for (int i = 0; i < 3; i++)
        {
            float e = i == 0 ? expected.X : i == 1 ? expected.Y : expected.Z;
            float a = i == 0 ? actual.X : i == 1 ? actual.Y : actual.Z;
            Assert.True(MathF.Abs(ViewPose.Wrap180(e - a)) <= tol, $"angle {i}: expected {expected}, got {actual}");
        }
    }
}

/// <summary>A world with no geometry unless a hook says otherwise; records the traces it was asked for.</summary>
internal sealed class FakeWorld : IWorldQuery
{
    public Func<Vector3, Vector3, Vector3, Vector3, CameraTraceResult>? Box;
    public Func<Vector3, Vector3, CameraTraceResult>? Line;
    public readonly List<(Vector3 Start, Vector3 End, bool IsBox)> Calls = new();

    public CameraTraceResult TraceLine(Vector3 start, Vector3 end)
    {
        Calls.Add((start, end, false));
        return Line?.Invoke(start, end) ?? CameraTraceResult.Miss(end);
    }

    public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end)
    {
        Calls.Add((start, end, true));
        return Box?.Invoke(start, mins, maxs, end) ?? CameraTraceResult.Miss(end);
    }

    public int PointContents(Vector3 point) => 0;
    public bool HasPvs => false;
    public int LeafAt(Vector3 point) => -1;
    public int ClusterAt(Vector3 point) => -1;
    public bool ClustersVisible(int from, int to) => true;
    public bool PointsPotentiallyVisible(Vector3 a, Vector3 b) => true;
}

/// <summary>Entities at fixed or time-dependent positions; records the times it was sampled at.</summary>
internal sealed class FakeSampler : IEntitySampler
{
    public readonly Dictionary<int, Func<double, Vector3>> Players = new();
    public readonly List<double> SampledTimes = new();
    public readonly Dictionary<int, Vector3> Views = new();

    /// <summary>Positions are pure functions of time, so every time answers correctly.</summary>
    public bool IsTimeAddressable => true;

    public void GetEntities(List<CameraEntity> into)
    {
        into.Clear();
        var ids = new List<int>(Players.Keys);
        ids.Sort();
        foreach (int id in ids)
            into.Add(new CameraEntity(id, CameraEntityKind.Player, 0, false));
    }

    public bool TrySample(int id, double time, out EntityPose pose)
    {
        SampledTimes.Add(time);
        if (Players.TryGetValue(id, out var at))
        {
            pose = new EntityPose(at(time), Vector3.Zero, Views.TryGetValue(id, out Vector3 view) ? view : null);
            return true;
        }
        pose = default;
        return false;
    }
}

public class ViewPoseTests
{
    [Fact]
    public void QuakeGodot_Axis_Swap_Matches_Coords_And_RoundTrips()
    {
        var q = new Vector3(12f, -34f, 56f);
        Assert.Equal(new Vector3(12f, 56f, 34f), ViewPose.QuakeToGodot(q)); // godot = (q.X, q.Z, -q.Y)
        Assert.Equal(q, ViewPose.GodotToQuake(ViewPose.QuakeToGodot(q)));
    }

    [Fact]
    public void GodotBasis_Is_Right_Up_MinusForward_Of_AngleVectors()
    {
        var pose = new ViewPose(Vector3.Zero, new Vector3(20f, 135f, 10f));
        pose.GetGodotBasis(out Vector3 x, out Vector3 y, out Vector3 z);
        QMath.AngleVectors(pose.Angles, out Vector3 f, out Vector3 r, out Vector3 u);
        CamAssert.Near(ViewPose.QuakeToGodot(r), x);
        CamAssert.Near(ViewPose.QuakeToGodot(u), y);
        CamAssert.Near(-ViewPose.QuakeToGodot(f), z);
    }

    [Fact]
    public void Yaw90_Looks_Down_Godot_MinusZ_And_Positive_Pitch_Looks_Down()
    {
        // Quake yaw 90 faces +Y (left of +X) — which is Godot −Z, a camera's default view direction.
        new ViewPose(Vector3.Zero, new Vector3(0f, 90f, 0f)).GetGodotBasis(out _, out _, out Vector3 z);
        CamAssert.Near(new Vector3(0f, 0f, 1f), z); // the basis Z column is BACK, so the view is −Z

        new ViewPose(Vector3.Zero, new Vector3(30f, 0f, 0f)).GetGodotBasis(out _, out _, out Vector3 z2);
        Assert.True(-z2.Y < 0f, "positive Quake pitch must look DOWN (Godot forward.y < 0)");
    }

    [Theory]
    [InlineData(0f, 0f, 0f)]
    [InlineData(15f, 45f, 0f)]
    [InlineData(-60f, -170f, 0f)]
    [InlineData(30f, 100f, 20f)]
    [InlineData(-85f, 10f, -15f)]
    public void FromGodot_RoundTrips_GetGodotBasis(float pitch, float yaw, float roll)
    {
        var pose = new ViewPose(new Vector3(100f, -200f, 300f), new Vector3(pitch, yaw, roll), 90f);
        pose.GetGodotBasis(out Vector3 x, out Vector3 y, out Vector3 z);
        ViewPose back = ViewPose.FromGodot(pose.GodotOrigin, x, y, z, 90f);
        CamAssert.Near(pose.Origin, back.Origin);
        CamAssert.AnglesNear(pose.Angles, back.Angles);
        Assert.Equal(90f, back.Fov);
    }

    [Theory]
    [InlineData(10f, 20f, 0f)]
    [InlineData(-45f, 200f, 30f)]
    public void Rotation_RoundTrips_Angles(float pitch, float yaw, float roll)
    {
        var pose = new ViewPose(Vector3.Zero, new Vector3(pitch, yaw, roll));
        CamAssert.AnglesNear(pose.Angles, ViewPose.AnglesFromRotation(pose.ToRotation()));
        // and the rotation carries local +X to the view forward
        CamAssert.Near(pose.Forward, Vector3.Transform(Vector3.UnitX, pose.ToRotation()));
    }

    [Fact]
    public void VerticalFov_Matches_The_FirstPersonView_Formula()
    {
        // fov 100 (4:3 horizontal) → ~83.6° vertical (FirstPersonView.ComputeVerticalFov's documented value).
        Assert.InRange(ViewPose.VerticalFov(100f), 83.5f, 83.7f);
        Assert.InRange(ViewPose.HorizontalFov43(ViewPose.VerticalFov(100f)), 99.99f, 100.01f);
        // zoom narrows it
        Assert.True(ViewPose.VerticalFov(100f, 0.5f) < ViewPose.VerticalFov(100f));
    }

    [Fact]
    public void Blend_Slerps_The_Short_Way_Round_And_Lerps_Origin()
    {
        var a = new ViewPose(new Vector3(0f, 0f, 0f), new Vector3(0f, 350f, 0f));
        var b = new ViewPose(new Vector3(100f, 0f, 0f), new Vector3(0f, 10f, 0f));
        ViewPose mid = ViewPose.Blend(a, b, 0.5f);
        CamAssert.Near(new Vector3(50f, 0f, 0f), mid.Origin);
        CamAssert.AnglesNear(new Vector3(0f, 0f, 0f), mid.Angles); // not yaw 180
    }

    [Fact]
    public void Blend_Endpoints_Clamp_And_NaN_Holds_The_Start()
    {
        var a = new ViewPose(Vector3.Zero, new Vector3(0f, 0f, 0f));
        var b = new ViewPose(Vector3.One, new Vector3(0f, 90f, 0f));
        Assert.Equal(a, ViewPose.Blend(a, b, 0f));
        Assert.Equal(a, ViewPose.Blend(a, b, float.NaN));
        Assert.Equal(b, ViewPose.Blend(a, b, 1f));
        Assert.Equal(b, ViewPose.Blend(a, b, 7f));
    }

    [Fact]
    public void Blend_Fov_Borrows_The_Known_Side()
    {
        var noFov = new ViewPose(Vector3.Zero, Vector3.Zero);
        var withFov = new ViewPose(Vector3.Zero, Vector3.Zero, 60f);
        Assert.Equal(60f, ViewPose.Blend(noFov, withFov, 0.5f).Fov);
        Assert.False(ViewPose.Blend(noFov, noFov, 0.5f).HasFov);
        Assert.Equal(80f, ViewPose.Blend(withFov, withFov.WithFov(100f), 0.5f).Fov, 3);
    }

    [Fact]
    public void LookAt_Aims_At_The_Target()
    {
        var from = new Vector3(0f, 0f, 100f);
        var target = new Vector3(100f, 100f, 0f);
        ViewPose p = ViewPose.LookAt(from, target);
        CamAssert.Near(Vector3.Normalize(target - from), p.Forward);
        Assert.True(p.Angles.X > 0f, "looking down → positive pitch");
    }
}

/// <summary>A director whose next pose and cut flag the test sets; records its lifecycle.</summary>
internal sealed class FakeDirector : ICameraDirector
{
    public FakeDirector(string name) => Name = name;
    public string Name { get; }
    public bool IsTimePure => true;
    public bool WantsCut { get; set; }
    public bool IsFirstPerson { get; set; }
    public int TimelineDiscontinuities;
    public void OnTimelineDiscontinuity() => TimelineDiscontinuities++;
    public ViewPose? Next;
    public ViewPose? EnteredFrom;
    public int Enters, Exits, Evaluations;
    public int LastFollowedId;

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        Enters++;
        EnteredFrom = from;
    }

    public void Exit() => Exits++;

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        Evaluations++;
        LastFollowedId = ctx.FollowedId;
        return Next;
    }
}

public class CameraDirectorCoreTests
{
    private static CameraContext Ctx(float dt = 0.1f, int follow = 0)
        => new(0.0, dt, EmptyEntitySampler.Instance, new FakeWorld(), follow);

    private static ViewPose At(float x) => new(new Vector3(x, 0f, 0f), Vector3.Zero);

    [Fact]
    public void Idle_Core_Produces_Nothing()
    {
        var core = new CameraDirectorCore();
        Assert.Null(core.Update(Ctx()));
        Assert.Null(core.Active);
    }

    [Fact]
    public void Activate_Unknown_Name_Fails_And_Changes_Nothing()
    {
        var core = new CameraDirectorCore();
        core.Register(new FakeDirector("a"));
        Assert.False(core.Activate("nope", CameraTransition.Cut, Ctx()));
        Assert.Null(core.Active);
    }

    [Fact]
    public void Cut_Presents_The_New_Pose_Immediately_And_Raises_Cut()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(10f) };
        core.Register(a);
        int cuts = 0;
        core.Cut += () => cuts++;

        Assert.True(core.Activate("A", CameraTransition.Cut, Ctx())); // names are case-insensitive
        Assert.Equal(At(10f), core.Update(Ctx()));
        Assert.True(core.CutThisFrame);
        Assert.Equal(1, cuts);
        Assert.Equal(1, a.Enters);

        Assert.Equal(At(10f), core.Update(Ctx()));
        Assert.False(core.CutThisFrame);
        Assert.Equal(1, cuts);
    }

    [Fact]
    public void Blend_CrossFades_From_The_Frozen_Pose_And_Finishes_On_Time()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(0f) };
        var b = new FakeDirector("b") { Next = At(100f) };
        core.Register(a);
        core.Register(b);
        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Update(Ctx());

        core.Activate("b", CameraTransition.Blend(1f), Ctx());
        Assert.Equal(1, a.Exits);
        Assert.Equal(At(0f), b.EnteredFrom); // the incoming director starts from what was on screen
        Assert.True(core.Blending);

        ViewPose half = core.Update(Ctx(0.5f))!.Value;
        Assert.Equal(50f, half.Origin.X, 3); // smoothstep(0.5) = 0.5
        Assert.False(core.CutThisFrame);

        ViewPose quarter = core.Update(Ctx(0.25f))!.Value; // t = 0.75 → smoothstep 0.84375
        Assert.Equal(84.375f, quarter.Origin.X, 2);

        ViewPose done = core.Update(Ctx(0.25f))!.Value;
        Assert.Equal(At(100f), done);
        Assert.False(core.Blending);
        Assert.Equal(1, a.Evaluations); // the exited director is never evaluated again
    }

    [Fact]
    public void Director_WantsCut_Cancels_A_Blend_In_Progress()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(0f) };
        var b = new FakeDirector("b") { Next = At(100f) };
        core.Register(a);
        core.Register(b);
        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Update(Ctx());
        core.Activate("b", CameraTransition.Blend(1f), Ctx());
        core.Update(Ctx(0.1f));
        Assert.True(core.Blending);

        int cuts = 0;
        core.Cut += () => cuts++;
        b.WantsCut = true;
        b.Next = At(500f);
        Assert.Equal(At(500f), core.Update(Ctx(0.1f)));
        Assert.False(core.Blending);
        Assert.Equal(1, cuts);
    }

    [Fact]
    public void Blend_With_Nothing_On_Screen_Is_A_Cut()
    {
        var core = new CameraDirectorCore();
        core.Register(new FakeDirector("a") { Next = At(5f) });
        core.Activate("a", CameraTransition.Blend(1f), Ctx());
        Assert.Equal(At(5f), core.Update(Ctx()));
        Assert.True(core.CutThisFrame);
    }

    [Fact]
    public void No_Opinion_Holds_The_Last_Pose()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(7f) };
        core.Register(a);
        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Update(Ctx());
        a.Next = null;
        Assert.Equal(At(7f), core.Update(Ctx()));
        Assert.False(core.LastProduced);
    }

    [Fact]
    public void SetPose_ReEnters_The_Director_From_There_And_Cuts()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(1f) };
        core.Register(a);
        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Update(Ctx());

        core.SetPose(At(42f), Ctx());
        Assert.Equal(At(42f), core.Pose);
        Assert.Equal(2, a.Enters);
        Assert.Equal(1, a.Exits);
        Assert.Equal(At(42f), a.EnteredFrom);
        core.Update(Ctx());
        Assert.True(core.CutThisFrame);
    }

    [Fact]
    public void SeedPose_Is_Silent_And_Feeds_The_Next_Enter()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(1f) };
        core.Register(a);
        int cuts = 0;
        core.Cut += () => cuts++;
        core.SeedPose(At(9f));
        Assert.Equal(0, cuts);
        core.Activate("a", CameraTransition.Cut, Ctx());
        Assert.Equal(At(9f), a.EnteredFrom);
    }

    [Fact]
    public void StartBlend_Glides_Within_The_Same_Director()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(0f) };
        core.Register(a);
        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Update(Ctx());
        core.FollowedId = 3;
        core.StartBlend(1f);
        a.Next = At(10f);
        Assert.Equal(5f, core.Update(Ctx(0.5f, follow: core.FollowedId))!.Value.Origin.X, 3);
        Assert.Equal(3, a.LastFollowedId);
    }

    [Fact]
    public void Deactivate_And_Replace_Exit_The_Active_Director()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(0f) };
        core.Register(a);
        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Register(new FakeDirector("a")); // re-registering the active name exits the old instance
        Assert.Equal(1, a.Exits);
        Assert.Null(core.Active);
        Assert.Equal(new[] { "a" }, core.Names);

        var b = new FakeDirector("b");
        core.Register(b);
        core.Activate("b", CameraTransition.Cut, Ctx());
        core.Deactivate();
        Assert.Equal(1, b.Exits);
        Assert.Null(core.Update(Ctx()));
    }

    // ---- Host frame (CameraDirectorHost._Process's decisions, Godot-free) ----

    private static CameraDirectorCore HostCore(out FakeDirector a, out FakeDirector b)
    {
        var core = new CameraDirectorCore();
        a = new FakeDirector("a") { Next = At(10f) };
        b = new FakeDirector("b") { Next = At(20f) };
        core.Register(a);
        core.Register(b);
        return core;
    }

    [Fact]
    public void HostFrame_Take_Over_Seeds_From_Screen_And_Cuts()
    {
        var core = HostCore(out FakeDirector a, out _);
        int cuts = 0;
        core.Cut += () => cuts++;
        ViewPose onScreen = At(-5f);
        ViewPose? p = core.HostFrame("a", Ctx(), wasDriving: false, () => onScreen, releaseWhenIdle: true, 0.3f);
        Assert.Equal(At(10f), p);
        Assert.Equal(onScreen, a.EnteredFrom);   // free fly would continue from the first-person view
        Assert.Equal(1, cuts);
        Assert.False(core.Blending);
    }

    [Fact]
    public void HostFrame_Switch_While_Driving_Blends_And_Does_Not_Read_The_Screen()
    {
        var core = HostCore(out _, out FakeDirector b);
        core.HostFrame("a", Ctx(), false, () => At(0f), true, 0.3f);
        bool read = false;
        ViewPose? p = core.HostFrame("b", Ctx(dt: 0.1f), wasDriving: true, () => { read = true; return At(0f); },
            true, 0.3f);
        Assert.False(read);
        Assert.Equal(1, b.Enters);
        Assert.True(core.Blending);
        Assert.InRange(p!.Value.Origin.X, 10.01f, 19.99f);   // part way from a's frozen pose to b's
        // Case-insensitive name: the same director stays active, no re-enter.
        core.HostFrame("B", Ctx(), true, null, true, 0.3f);
        Assert.Equal(1, b.Enters);
    }

    [Fact]
    public void HostFrame_Null_Or_Unknown_Deactivates_And_Does_Not_Drive()
    {
        var core = HostCore(out FakeDirector a, out _);
        core.HostFrame("a", Ctx(), false, null, true, 0.3f);
        Assert.Null(core.HostFrame(null, Ctx(), true, null, true, 0.3f));   // the live gate closed
        Assert.Null(core.Active);
        Assert.Equal(1, a.Exits);
        Assert.Null(core.HostFrame("nope", Ctx(), false, null, true, 0.3f));
        Assert.Null(core.Active);
    }

    [Fact]
    public void HostFrame_ReleaseWhenIdle_Hands_Back_But_A_Replay_Holds()
    {
        var live = HostCore(out FakeDirector la, out _);
        live.HostFrame("a", Ctx(), false, null, releaseWhenIdle: true, 0.3f);
        la.Next = null;   // Follow with nobody to follow
        Assert.Null(live.HostFrame("a", Ctx(), true, null, releaseWhenIdle: true, 0.3f));

        var replay = HostCore(out FakeDirector ra, out _);
        replay.HostFrame("a", Ctx(), false, null, releaseWhenIdle: false, 0.3f);
        ra.Next = null;
        Assert.Equal(At(10f), replay.HostFrame("a", Ctx(), true, null, releaseWhenIdle: false, 0.3f));
    }

    [Fact]
    public void HostFrame_Idle_Director_Keeps_Driving_Until_A_Blend_In_Flight_Finishes()
    {
        var core = HostCore(out _, out FakeDirector b);
        core.HostFrame("a", Ctx(), false, null, true, 0.3f);
        b.Next = null;
        // Switched to b, which has no opinion yet: the blend still runs, so the live host keeps the view.
        Assert.NotNull(core.HostFrame("b", Ctx(dt: 0.1f), true, null, true, 0.3f));
        Assert.Null(core.HostFrame("b", Ctx(dt: 0.5f), true, null, true, 0.3f));
    }

    [Fact]
    public void ResolveDirector_Falls_Back_On_An_Unknown_Name_And_Reports_It()
    {
        var core = HostCore(out _, out _);
        Assert.Equal("a", core.ResolveDirector(" A ", "b", out string? unknown));
        Assert.Null(unknown);
        Assert.Equal("b", core.ResolveDirector("actioncam", "b", out unknown));   // stale cvar: replay default
        Assert.Equal("actioncam", unknown);
        Assert.Null(core.ResolveDirector("actioncam", null, out unknown));       // live: the normal camera
        Assert.Equal("actioncam", unknown);
        Assert.Equal("b", core.ResolveDirector("", "b", out unknown));
        Assert.Null(unknown);
        Assert.Null(core.ResolveDirector(null, "nope", out unknown));
        Assert.Null(unknown);
    }

    [Fact]
    public void ExternalFollow_Adopts_Glides_And_Clears_When_The_Server_Stops()
    {
        var core = HostCore(out _, out _);
        core.HostFrame("a", Ctx(), false, null, true, 0.3f);   // something on screen so a blend can start
        Assert.True(core.ApplyExternalFollow(7, 0.3f));
        Assert.Equal(7, core.FollowedId);
        Assert.True(core.Blending);
        Assert.False(core.ApplyExternalFollow(7, 0.3f));       // steady state: nothing to do
        Assert.True(core.ApplyExternalFollow(9, 0.3f));
        Assert.Equal(9, core.FollowedId);
        Assert.True(core.ApplyExternalFollow(0, 0.3f));        // back to free observing
        Assert.Equal(0, core.FollowedId);
        Assert.False(core.ApplyExternalFollow(0, 0.3f));
    }

    [Fact]
    public void ExternalFollow_Zero_Never_Clears_A_Host_Picked_Target()
    {
        var core = new CameraDirectorCore { FollowedId = 4 };   // the replay's F cycle
        Assert.False(core.ApplyExternalFollow(0, 0.3f));
        Assert.Equal(4, core.FollowedId);
        // An external target that was later overridden by the host is not cleared by the external drop either.
        core.ApplyExternalFollow(6, 0.3f);
        core.FollowedId = 8;
        core.ApplyExternalFollow(0, 0.3f);
        Assert.Equal(8, core.FollowedId);
    }

    [Fact]
    public void Live_Follow_Releases_The_View_After_The_Server_Stops_The_Follow()
    {
        // End to end over the real FollowDirector: following 7, then the spectatee drops to 0.
        var core = new CameraDirectorCore();
        core.Register(new FollowDirector());
        var s = new FakeSampler();
        s.Players[7] = _ => new Vector3(100f, 0f, 0f);
        CameraContext C() => new(1.0, 0.016f, s, new FakeWorld(), core.FollowedId);
        core.ApplyExternalFollow(7, 0.3f);
        Assert.NotNull(core.HostFrame(FollowDirector.DirectorName, C(), false, () => At(0f), true, 0.3f));
        core.ApplyExternalFollow(0, 0.3f);
        Assert.Null(core.HostFrame(FollowDirector.DirectorName, C(), true, null, true, 0.3f));
    }

    [Fact]
    public void Deterministic_Evaluation_Needs_A_Time_Pure_Director_And_A_Time_Addressable_Sampler()
    {
        var pure = new FakeDirector("p");   // IsTimePure
        Assert.True(CameraDirectorCore.CanEvaluateDeterministically(pure, new FakeSampler()));
        Assert.False(CameraDirectorCore.CanEvaluateDeterministically(new FollowDirector(), new FakeSampler()));
        var live = new InterpolatedEntitySampler(new EmptySource());
        Assert.False(CameraDirectorCore.CanEvaluateDeterministically(pure, live));
        Assert.True(EmptyEntitySampler.Instance.IsTimeAddressable);
    }

    private sealed class EmptySource : IInterpolatedEntitySource
    {
        public float RenderTime => 0f;
        public void CopyIds(List<int> into) => into.Clear();
        public bool TryGetState(int id, out NetEntityState state) { state = default; return false; }
        public bool TrySampleInterpolated(int id, float time, out Vector3 origin, out Vector3 angles)
        { origin = angles = default; return false; }
        public bool TryGetViewAngles(int id, float time, out Vector3 viewAngles) { viewAngles = default; return false; }
    }

    [Fact]
    public void TimelineDiscontinuity_Forwards_To_The_Active_Director_Only_And_Does_Not_Cut_By_Itself()
    {
        var core = new CameraDirectorCore();
        var a = new FakeDirector("a") { Next = At(1f) };
        var b = new FakeDirector("b") { Next = At(2f) };
        core.Register(a);
        core.Register(b);
        core.NotifyTimelineDiscontinuity(); // idle: nothing to tell, nothing breaks
        Assert.Equal(0, a.TimelineDiscontinuities);

        core.Activate("a", CameraTransition.Cut, Ctx());
        core.Update(Ctx());
        int cuts = 0;
        core.Cut += () => cuts++;
        core.NotifyTimelineDiscontinuity();
        Assert.Equal(1, a.TimelineDiscontinuities);
        Assert.Equal(0, b.TimelineDiscontinuities);
        core.Update(Ctx());
        Assert.Equal(0, cuts); // the director decides whether the jump is a cut; the notification alone is not
        Assert.False(core.CutThisFrame);
    }

    [Fact]
    public void PresentingFirstPerson_Follows_The_Director_Declaration_Not_An_Assumption()
    {
        var core = new CameraDirectorCore();
        var chase = new FakeDirector("chase") { Next = At(1f) };
        var eye = new FakeDirector("eye") { Next = At(2f), IsFirstPerson = true };
        core.Register(chase);
        core.Register(eye);
        Assert.False(core.PresentingFirstPerson); // idle

        core.Activate("eye", CameraTransition.Cut, Ctx());
        core.Update(Ctx());
        Assert.True(core.PresentingFirstPerson);

        eye.Next = null; // no opinion: the held pose is not known to be at the eye
        core.Update(Ctx());
        Assert.False(core.PresentingFirstPerson);

        eye.Next = At(2f);
        core.Activate("chase", CameraTransition.Cut, Ctx());
        core.Update(Ctx());
        Assert.False(core.PresentingFirstPerson); // a third-person director says so

        core.Activate("eye", CameraTransition.Blend(1f), Ctx());
        core.Update(Ctx(dt: 0.25f));
        Assert.True(core.Blending);
        Assert.False(core.PresentingFirstPerson); // mid-blend the camera is between the two: still detached
        core.Update(Ctx(dt: 1f));
        Assert.False(core.Blending);
        Assert.True(core.PresentingFirstPerson);
    }

    [Theory]
    // driving, director first person, game chase → detached
    [InlineData(false, false, false, false)] // game first person
    [InlineData(false, false, true, true)]   // game chase / death cam
    [InlineData(true, false, false, true)]   // third-person director, stale game flag says first person
    [InlineData(true, true, true, false)]    // first-person director wins over a stale game chase flag
    [InlineData(true, true, false, false)]
    [InlineData(false, true, false, false)]  // not driving: a first-person flag from a director is irrelevant
    public void DetachedFromEye_Lets_A_Driving_Director_Decide(bool driving, bool fp, bool gameChase, bool detached)
        => Assert.Equal(detached, CameraDirectorCore.DetachedFromEye(driving, fp, gameChase));

    [Fact]
    public void Spectator_Directors_Declare_Third_Person()
    {
        Assert.False(new FreeFlyDirector().IsFirstPerson);
        Assert.False(new FollowDirector().IsFirstPerson);
    }

    /// <summary>
    /// The T76/T77 boundary: a camera cut is a presentation signal and must never trigger the replay core's
    /// ClearTransients (which belongs to timeline discontinuities only). No source file may both subscribe to a
    /// camera <c>Cut</c> event and call ClearTransients — a handler that did would erase live effects every time the
    /// viewer switched seats.
    /// </summary>
    [Fact]
    public void Camera_Cut_Is_Never_Wired_To_Replay_ClearTransients()
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        var cutSubscription = new System.Text.RegularExpressions.Regex(@"\.Cut\s*\+=");
        var offenders = new List<string>();
        int scanned = 0;
        foreach (string dir in new[] { "game", "src" })
        {
            foreach (string file in System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(TestPaths.RepoRoot, dir),
                         "*.cs", System.IO.SearchOption.AllDirectories))
            {
                scanned++;
                string code = CameraSourceScan.StripLineComments(System.IO.File.ReadAllText(file));
                if (cutSubscription.IsMatch(code) && code.Contains("ClearTransients", StringComparison.Ordinal))
                    offenders.Add(System.IO.Path.GetRelativePath(TestPaths.RepoRoot, file));
            }
        }
        Assert.True(scanned > 100, $"scanned only {scanned} files: wrong root?");
        Assert.True(offenders.Count == 0, "camera Cut subscribed next to ClearTransients in: " + string.Join(", ", offenders));
        // And the camera core itself never reaches for replay state.
        foreach (string file in System.IO.Directory.EnumerateFiles(
                     System.IO.Path.Combine(TestPaths.RepoRoot, "src", "VortexArena.Net", "Camera"), "*.cs"))
            Assert.DoesNotContain("ClearTransients(", CameraSourceScan.StripLineComments(System.IO.File.ReadAllText(file)));
    }

    [Fact]
    public void NextFollowId_Cycles_Free_First_Next_Then_Back_To_Free()
    {
        var ids = new[] { 3, 7, 9 };
        Assert.Equal(3, CameraDirectorCore.NextFollowId(ids, 0));
        Assert.Equal(7, CameraDirectorCore.NextFollowId(ids, 3));
        Assert.Equal(9, CameraDirectorCore.NextFollowId(ids, 7));
        Assert.Equal(0, CameraDirectorCore.NextFollowId(ids, 9));   // past the last → free fly
        Assert.Equal(3, CameraDirectorCore.NextFollowId(ids, 5));   // current left → restart at the first
        Assert.Equal(0, CameraDirectorCore.NextFollowId(Array.Empty<int>(), 3));
    }
}

public class SpectatorDirectorTests
{
    private const float Eye = 35f;

    private static CameraContext Ctx(FakeSampler s, IWorldQuery w, double t, float dt, int follow,
        CameraInput input = default)
        => new(t, dt, s, w, follow, input);

    [Fact]
    public void Follow_Samples_The_Render_Clock_It_Is_Given()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var f = new FollowDirector();
        f.Enter(Ctx(s, new FakeWorld(), 0, 0f, 5), null);
        f.Evaluate(Ctx(s, new FakeWorld(), 12.375, 0.016f, 5));
        Assert.Equal(12.375, Assert.Single(s.SampledTimes));
    }

    [Fact]
    public void Follow_Places_The_Camera_Behind_And_Above_The_Head_In_Open_Space()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => new Vector3(100f, 200f, 0f);
        var f = new FollowDirector();
        f.Enter(Ctx(s, new FakeWorld(), 0, 0f, 5), new ViewPose(Vector3.Zero, new Vector3(0f, 0f, 0f)));
        ViewPose p = f.Evaluate(Ctx(s, new FakeWorld(), 1, 0.016f, 5))!.Value;
        // yaw 0 → forward +X: 160 behind (−X) the eye, 24 above it.
        CamAssert.Near(new Vector3(100f - 160f, 200f, Eye + 24f), p.Origin);
        CamAssert.AnglesNear(Vector3.Zero, p.Angles);
        Assert.False(f.WantsCut);
    }

    [Fact]
    public void First_Person_Follow_Looks_Through_The_Players_Eyes_And_Back_Out()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => new Vector3(100f, 200f, 0f);
        s.Views[5] = new Vector3(10f, 90f, 0f);
        bool first = true, dead = false;
        var f = new FollowDirector { FirstPerson = () => first, IsDead = _ => dead, FirstPersonFov = () => 110f };
        ViewPose Frame(CameraInput input = default) => f.Evaluate(Ctx(s, new FakeWorld(), 1, 0.016f, 5, input))!.Value;
        f.Enter(Ctx(s, new FakeWorld(), 0, 0f, 5), null);

        ViewPose eye = Frame();
        CamAssert.Near(new Vector3(100f, 200f, Eye), eye.Origin);
        CamAssert.AnglesNear(new Vector3(10f, 90f, 0f), eye.Angles);
        Assert.Equal(110f, eye.Fov);
        Assert.True(f.IsFirstPerson);
        Assert.True(f.WantsCut); // into the eye at once, not through the back of the head
        CamAssert.AnglesNear(new Vector3(10f, 90f, 0f), Frame(new CameraInput(5f, 40f, 0f, 0f, 0f, false, true)).Angles);
        Assert.False(f.WantsCut);

        first = false; // the key: out, behind them, and the mouse orbits again
        ViewPose orbit = Frame();
        Assert.False(f.IsFirstPerson);
        Assert.True(f.WantsCut);
        Assert.True(orbit.Origin.Y < 200f - 100f);
        CamAssert.AnglesNear(new Vector3(10f, 90f, 0f), orbit.Angles);
        Assert.InRange(Frame(new CameraInput(0f, 40f, 0f, 0f, 0f, false, true)).Angles.Y, 129f, 131f);

        first = true;
        Frame();
        Assert.True(f.IsFirstPerson);
        dead = true; // a corpse's eye shows the floor
        Frame();
        Assert.False(f.IsFirstPerson);
    }

    [Fact]
    public void First_Person_Follow_Holds_While_The_Player_Is_Gone()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var f = new FollowDirector { FirstPerson = () => true };
        f.Enter(Ctx(s, new FakeWorld(), 0, 0f, 5), null);
        ViewPose eye = f.Evaluate(Ctx(s, new FakeWorld(), 1, 0.016f, 5))!.Value;
        s.Players.Remove(5);
        Assert.Equal(eye, f.Evaluate(Ctx(s, new FakeWorld(), 2, 0.016f, 5)));
        Assert.True(f.IsFirstPerson);
    }

    [Fact]
    public void Follow_Stops_At_A_Wall_Between_Head_And_Goal()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var wall = new FakeWorld
        {
            // a wall at x = −50: anything pulled back past it stops there
            Box = (start, _, _, end) => end.X < -50f
                ? new CameraTraceResult(0.3f, new Vector3(-50f, end.Y, end.Z), Vector3.UnitX, false, false, 0,
                    WarpzoneTransformChain.Identity)
                : CameraTraceResult.Miss(end),
        };
        var f = new FollowDirector();
        f.Enter(Ctx(s, wall, 0, 0f, 5), new ViewPose(Vector3.Zero, Vector3.Zero));
        ViewPose p = f.Evaluate(Ctx(s, wall, 1, 0.016f, 5))!.Value;
        Assert.Equal(-50f, p.Origin.X, 3);
        Assert.Contains(wall.Calls, c => c.IsBox && c.Start == new Vector3(0f, 0f, Eye)); // traced from the head
    }

    [Fact]
    public void Follow_Holds_A_Lost_Target_And_ReAcquires_It_With_A_Cut()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var w = new FakeWorld();
        var f = new FollowDirector();
        f.Enter(Ctx(s, w, 0, 0f, 5), new ViewPose(Vector3.Zero, Vector3.Zero));
        ViewPose before = f.Evaluate(Ctx(s, w, 1, 0.016f, 5))!.Value;

        // Seek to before the spawn: the entity is gone. The camera HOLDS (it used to drop to free fly forever).
        s.Players.Remove(5);
        ViewPose held = f.Evaluate(Ctx(s, w, 2, 0.016f, 5))!.Value;
        Assert.True(f.TargetLost);
        Assert.Equal(5, f.TargetId);
        CamAssert.Near(before.Origin, held.Origin, 0.5f);

        // It comes back somewhere else: re-acquired, as a cut.
        s.Players[5] = _ => new Vector3(1000f, 0f, 0f);
        ViewPose back = f.Evaluate(Ctx(s, w, 3, 0.016f, 5))!.Value;
        Assert.False(f.TargetLost);
        Assert.True(f.WantsCut);
        CamAssert.Near(new Vector3(1000f - 160f, 0f, Eye + 24f), back.Origin);
    }

    [Fact]
    public void Follow_Never_Seen_Target_Has_No_Opinion()
    {
        var f = new FollowDirector();
        var s = new FakeSampler();
        f.Enter(Ctx(s, new FakeWorld(), 0, 0f, 5), null);
        Assert.Null(f.Evaluate(Ctx(s, new FakeWorld(), 1, 0.016f, 5)));
        Assert.Null(f.Evaluate(Ctx(s, new FakeWorld(), 1, 0.016f, 0))); // and nobody followed at all
    }

    [Fact]
    public void Follow_Teleporting_Target_Cuts_Instead_Of_Gliding_But_Running_Does_Not()
    {
        var s = new FakeSampler();
        Vector3 pos = Vector3.Zero;
        s.Players[5] = _ => pos;
        var w = new FakeWorld();
        var f = new FollowDirector();
        f.Enter(Ctx(s, w, 0, 0f, 5), new ViewPose(Vector3.Zero, Vector3.Zero));
        f.Evaluate(Ctx(s, w, 0, 0.016f, 5));

        pos = new Vector3(20f, 0f, 0f); // a fast run step: glide
        ViewPose glide = f.Evaluate(Ctx(s, w, 0.016, 0.016f, 5))!.Value;
        Assert.False(f.WantsCut);
        Assert.True(glide.Origin.X < 20f - 160f, "smoothed: the camera trails the step");

        pos = new Vector3(4000f, 0f, 0f); // a seek / teleporter: cut straight to the new chase spot
        ViewPose jump = f.Evaluate(Ctx(s, w, 0.032, 0.016f, 5))!.Value;
        Assert.True(f.WantsCut);
        CamAssert.Near(new Vector3(4000f - 160f, 0f, Eye + 24f), jump.Origin);
    }

    [Fact]
    public void Follow_Mouse_Look_Orbits_And_Clamps_Pitch()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var w = new FakeWorld();
        var f = new FollowDirector();
        f.Enter(Ctx(s, w, 0, 0f, 5), new ViewPose(Vector3.Zero, Vector3.Zero));
        ViewPose p = f.Evaluate(Ctx(s, w, 0, 0.016f, 5,
            new CameraInput(200f, 90f, 0f, 0f, 0f, false, false)))!.Value;
        Assert.Equal(89f, p.Angles.X, 3);  // clamped, and look still applies while movement is inactive
        Assert.Equal(90f, p.Angles.Y, 3);
    }

    [Fact]
    public void FreeFly_Continues_From_The_Entered_Pose_And_Flies_Along_The_View()
    {
        var f = new FreeFlyDirector();
        var s = new FakeSampler();
        var start = new ViewPose(new Vector3(10f, 20f, 30f), new Vector3(0f, 90f, 0f));
        f.Enter(Ctx(s, new FakeWorld(), 0, 0f, 0), start);

        // No input: stays put (and keeps the entered view direction).
        ViewPose still = f.Evaluate(Ctx(s, new FakeWorld(), 0, 0.1f, 0))!.Value;
        CamAssert.Near(start.Origin, still.Origin);
        CamAssert.AnglesNear(start.Angles, still.Angles);

        // Forward at yaw 90 is +Y; the goal moves 500 qu/s, the eye glides toward it (critically damped).
        var fwd = new CameraInput(0f, 0f, 1f, 0f, 0f, false, true);
        ViewPose moved = f.Evaluate(Ctx(s, new FakeWorld(), 0, 0.1f, 0, fwd))!.Value;
        float goalY = 20f + 50f;
        float expectedY = 20f + (goalY - 20f) * (1f - MathF.Exp(-12f * 0.1f));
        Assert.Equal(expectedY, moved.Origin.Y, 2);
        Assert.Equal(10f, moved.Origin.X, 2);

        // Fast rung triples the goal step; inactive input does not move.
        var f2 = new FreeFlyDirector { SmoothingRate = 1e6f };
        f2.Enter(Ctx(s, new FakeWorld(), 0, 0f, 0), new ViewPose(Vector3.Zero, Vector3.Zero));
        ViewPose fast = f2.Evaluate(Ctx(s, new FakeWorld(), 0, 0.1f, 0,
            new CameraInput(0f, 0f, 1f, 0f, 0f, true, true)))!.Value;
        Assert.Equal(150f, fast.Origin.X, 1);
        ViewPose idle = f2.Evaluate(Ctx(s, new FakeWorld(), 0, 0.1f, 0,
            new CameraInput(0f, 0f, 1f, 0f, 0f, true, false)))!.Value;
        Assert.Equal(150f, idle.Origin.X, 1);
    }

    /// <summary>Follow a target at <paramref name="pos"/>() and take one settled frame.</summary>
    private static (FollowDirector F, FakeWorld W) Settled(FakeSampler s, float grace = 0.5f)
    {
        var w = new FakeWorld();
        var f = new FollowDirector { ReacquireGrace = () => grace };
        f.Enter(Ctx(s, w, 0, 0f, 5), new ViewPose(Vector3.Zero, Vector3.Zero));
        f.Evaluate(Ctx(s, w, 0, 0.016f, 5));
        return (f, w);
    }

    [Fact]
    public void Follow_Short_Gap_Within_Grace_Holds_Then_ReAttaches_With_A_Glide_Not_A_Cut()
    {
        var s = new FakeSampler();
        Vector3 pos = Vector3.Zero;
        s.Players[5] = _ => pos;
        var (f, w) = Settled(s);
        ViewPose before = f.Evaluate(Ctx(s, w, 0.016, 0.016f, 5))!.Value;

        // Two frames at a PVS edge / packet gap: held at the last pose.
        s.Players.Remove(5);
        ViewPose held1 = f.Evaluate(Ctx(s, w, 0.032, 0.016f, 5))!.Value;
        ViewPose held2 = f.Evaluate(Ctx(s, w, 0.048, 0.016f, 5))!.Value;
        Assert.True(f.TargetLost);
        Assert.False(f.WantsCut);
        CamAssert.Near(before.Origin, held1.Origin, 0.01f);
        CamAssert.Near(before.Origin, held2.Origin, 0.01f);
        Assert.Equal(0.032f, f.LostSeconds, 4);

        // Back, having run on 40 qu: re-attached, gliding (trails the new spot), no cut.
        pos = new Vector3(40f, 0f, 0f);
        s.Players[5] = _ => pos;
        ViewPose back = f.Evaluate(Ctx(s, w, 0.064, 0.016f, 5))!.Value;
        Assert.False(f.TargetLost);
        Assert.False(f.WantsCut);
        Assert.Equal(0f, f.LostSeconds);
        Assert.True(back.Origin.X > before.Origin.X && back.Origin.X < 40f - 160f,
            $"glides from the held spot toward the new one: {back.Origin.X}");
    }

    [Fact]
    public void Follow_Gap_Past_The_Grace_ReAcquires_With_A_Cut_Even_Nearby()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var (f, w) = Settled(s, grace: 0.5f);
        s.Players.Remove(5);
        for (int i = 0; i < 40; i++) // 0.64 s away
            f.Evaluate(Ctx(s, w, 0.016 * i, 0.016f, 5));
        Assert.True(f.LostSeconds > 0.5f);
        s.Players[5] = _ => new Vector3(30f, 0f, 0f); // close by, well inside the teleport allowance
        ViewPose back = f.Evaluate(Ctx(s, w, 1, 0.016f, 5))!.Value;
        Assert.True(f.WantsCut);
        CamAssert.Near(new Vector3(30f - 160f, 0f, Eye + 24f), back.Origin);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    public void Follow_Zero_Or_Invalid_Grace_Cuts_Every_ReAcquire(float grace)
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var (f, w) = Settled(s, grace);
        s.Players.Remove(5);
        f.Evaluate(Ctx(s, w, 0.016, 0.016f, 5));
        s.Players[5] = _ => Vector3.Zero;
        f.Evaluate(Ctx(s, w, 0.032, 0.016f, 5));
        Assert.True(f.WantsCut);
    }

    [Fact]
    public void Follow_Within_Grace_A_Far_Return_Still_Cuts_With_The_Allowance_Widened_By_The_Gap()
    {
        var s = new FakeSampler();
        Vector3 pos = Vector3.Zero;
        s.Players[5] = _ => pos;
        var (f, w) = Settled(s, grace: 0.5f);
        s.Players.Remove(5);
        for (int i = 0; i < 5; i++) // 0.08 s lost; + the return frame = 0.096 s → allowance 256 + 288 = 544 qu
            f.Evaluate(Ctx(s, w, 0.016 * i, 0.016f, 5));
        pos = new Vector3(500f, 0f, 0f);
        s.Players[5] = _ => pos;
        f.Evaluate(Ctx(s, w, 0.1, 0.016f, 5));
        Assert.False(f.WantsCut); // a fast mover over a short gap: within reach, glide

        s.Players.Remove(5);
        for (int i = 0; i < 5; i++)
            f.Evaluate(Ctx(s, w, 0.2 + 0.016 * i, 0.016f, 5));
        pos = new Vector3(1500f, 0f, 0f); // a teleporter used during the gap
        s.Players[5] = _ => pos;
        f.Evaluate(Ctx(s, w, 0.3, 0.016f, 5));
        Assert.True(f.WantsCut);
    }

    [Fact]
    public void Follow_Timeline_Discontinuity_Cuts_On_The_Next_Sample_Grace_Or_Not()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        var (f, w) = Settled(s);

        // Seen straight through the seek (no gap at all, barely moved): still a cut — the seek is not continuity.
        f.OnTimelineDiscontinuity();
        s.Players[5] = _ => new Vector3(10f, 0f, 0f);
        f.Evaluate(Ctx(s, w, 5, 0.016f, 5));
        Assert.True(f.WantsCut);
        f.Evaluate(Ctx(s, w, 5.016, 0.016f, 5));
        Assert.False(f.WantsCut); // consumed

        // Lost because of the seek, back within the grace: a cut, not a grace re-attach.
        f.OnTimelineDiscontinuity();
        s.Players.Remove(5);
        f.Evaluate(Ctx(s, w, 2, 0.016f, 5));
        Assert.False(f.WantsCut);
        s.Players[5] = _ => new Vector3(10f, 0f, 0f);
        f.Evaluate(Ctx(s, w, 2.016, 0.016f, 5));
        Assert.True(f.WantsCut);
    }

    [Fact]
    public void Follow_Holds_The_Snap_After_A_Seek_So_A_Late_Teleported_Pose_Does_Not_Glide()
    {
        // [T76 on T77] The marker can arrive a snapshot before the target's post-seek pose. The first sample after
        // the seek is then still the old spot; the real jump lands a frame later and must snap, not glide.
        var s = new FakeSampler();
        Vector3 pos = Vector3.Zero;
        s.Players[5] = _ => pos;
        var (f, w) = Settled(s);

        f.OnTimelineDiscontinuity();
        Assert.True(f.HoldingCut);
        f.Evaluate(Ctx(s, w, 5, 0.016f, 5)); // still the pre-seek pose: the seek's own cut
        Assert.True(f.WantsCut);

        pos = new Vector3(200f, 0f, 0f); // under the teleport test's 256 qu, which alone would glide
        ViewPose p = f.Evaluate(Ctx(s, w, 5.016, 0.016f, 5))!.Value;
        CamAssert.Near(new Vector3(200f - 160f, 0f, Eye + 24f), p.Origin); // on the goal, no glide
        Assert.False(f.WantsCut); // a short move: snapped, but not announced as a cut

        pos = new Vector3(1200f, 0f, 0f); // the far jump arriving late inside the hold: snapped and cut
        p = f.Evaluate(Ctx(s, w, 5.032, 0.016f, 5))!.Value;
        CamAssert.Near(new Vector3(1200f - 160f, 0f, Eye + 24f), p.Origin);
        Assert.True(f.WantsCut);

        for (int i = 0; i < 20; i++) // run the hold out (0.32 s > CutHoldSeconds)
            f.Evaluate(Ctx(s, w, 5.05 + 0.016 * i, 0.016f, 5));
        Assert.False(f.HoldingCut);
        pos = new Vector3(1300f, 0f, 0f); // ordinary motion after the hold glides again
        p = f.Evaluate(Ctx(s, w, 6, 0.016f, 5))!.Value;
        Assert.False(f.WantsCut);
        Assert.True(p.Origin.X < 1300f - 160f - 1f, $"expected a glide, got {p.Origin.X}");
    }

    [Fact]
    public void Follow_Hold_Cuts_A_Mid_Range_Jump_On_A_Hitch_Frame()
    {
        // A heavy seek rebuild can hitch: at dt 0.2 s the teleport test allows 256 + 3000*0.2 = 856 qu, so a late
        // post-seek pose 500 qu away is only caught by the hold branch.
        var s = new FakeSampler();
        Vector3 pos = Vector3.Zero;
        s.Players[5] = _ => pos;
        var (f, w) = Settled(s);

        f.OnTimelineDiscontinuity();
        f.Evaluate(Ctx(s, w, 5, 0.016f, 5)); // the seek's own cut, still on the old spot
        pos = new Vector3(500f, 0f, 0f);
        ViewPose p = f.Evaluate(Ctx(s, w, 5.2, 0.2f, 5))!.Value;
        CamAssert.Near(new Vector3(500f - 160f, 0f, Eye + 24f), p.Origin);
        Assert.True(f.WantsCut);
    }

    [Fact]
    public void Follow_Seek_Before_A_New_Targets_First_Sample_Still_Cuts()
    {
        // F (new target) and a seek in the same frame: the first sample of the new target must announce a cut so
        // the host drops its switch blend instead of gliding from the pre-seek pose.
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        s.Players[7] = _ => new Vector3(2000f, 0f, 0f);
        var (f, w) = Settled(s);

        f.OnTimelineDiscontinuity();
        f.Evaluate(Ctx(s, w, 5, 0.016f, 7));
        Assert.True(f.WantsCut);
    }

    [Fact]
    public void Follow_Different_Target_Snaps_Without_WantsCut_So_The_Host_Blend_Presents_It()
    {
        var s = new FakeSampler();
        s.Players[5] = _ => Vector3.Zero;
        s.Players[7] = _ => new Vector3(2000f, 0f, 0f);
        var (f, w) = Settled(s);
        ViewPose p = f.Evaluate(Ctx(s, w, 0.016, 0.016f, 7))!.Value;
        Assert.Equal(7, f.TargetId);
        Assert.False(f.WantsCut);
        CamAssert.Near(new Vector3(2000f - 160f, 0f, Eye + 24f), p.Origin); // snapped: the host owns the glide

        // Through the core: F (SetFollowTarget → StartBlend) glides there instead of jumping.
        var core = new CameraDirectorCore();
        var follow = new FollowDirector();
        core.Register(follow);
        core.FollowedId = 5;
        CameraContext C(double t) => new(t, 0.1f, s, w, core.FollowedId);
        core.Activate(FollowDirector.DirectorName, CameraTransition.Cut, C(0));
        ViewPose start = core.Update(C(0))!.Value;
        core.FollowedId = 7;
        core.StartBlend(0.3f);
        ViewPose mid = core.Update(C(0.1))!.Value;
        Assert.True(core.Blending);
        Assert.False(core.CutThisFrame);
        Assert.True(mid.Origin.X > start.Origin.X && mid.Origin.X < 2000f - 160f);
    }

    [Fact]
    public void Spectator_Directors_Are_Not_Time_Pure()
    {
        Assert.False(new FreeFlyDirector().IsTimePure);
        Assert.False(new FollowDirector().IsTimePure);
    }
}

public class ChasePlacementTests
{
    [Fact]
    public void Open_Space_Returns_The_Desired_Spot_And_The_Given_Angles()
    {
        var w = new FakeWorld();
        var angles = new Vector3(10f, 45f, 0f);
        ViewPose p = ChasePlacement.Place(w, Vector3.Zero, new Vector3(-100f, -100f, 30f), angles, 90f);
        Assert.Equal(new Vector3(-100f, -100f, 30f), p.Origin);
        Assert.Equal(angles, p.Angles);
        Assert.Equal(90f, p.Fov);
        Assert.True(Assert.Single(w.Calls).IsBox);
    }

    [Fact]
    public void StartSolid_Falls_Back_To_A_Line_Trace_Backed_Off_By_The_Box()
    {
        var w = new FakeWorld
        {
            Box = (_, _, _, end) => CameraTraceResult.Miss(end) with { StartSolid = true },
            Line = (_, end) => new CameraTraceResult(0.5f, new Vector3(-40f, 0f, 0f), Vector3.UnitX, false, false, 0,
                WarpzoneTransformChain.Identity),
        };
        CameraTraceResult r = ChasePlacement.PullBack(w, Vector3.Zero, new Vector3(-80f, 0f, 0f), Vector3.UnitX);
        // QC/ChaseCamera: lt.endpos − forward * mins.z = (−40,0,0) − (1,0,0)·(−8) = (−32,0,0)
        Assert.Equal(new Vector3(-32f, 0f, 0f), r.EndPos);
    }

    [Collection("GlobalState")]
    public class Warpzones
    {
        private static WarpzoneManager TwoZonePair()
        {
            var mgr = new WarpzoneManager();
            mgr.Spawn(new Vector3(0, 0, 0), new Vector3(0, 0, 0), "wzA", "wzB",
                new Vector3(-8, -64, -64), new Vector3(8, 64, 64));
            mgr.Spawn(new Vector3(100, 0, 0), new Vector3(0, 180, 0), "wzB", "wzA",
                new Vector3(-8, -64, -64), new Vector3(8, 64, 64));
            mgr.Link();
            return mgr;
        }

        [Fact]
        public void PullBack_Through_A_Portal_Lands_On_The_Far_Side_Facing_Back_Through_It()
        {
            WarpzoneManager mgr = TwoZonePair();
            var world = new TraceWorldQuery(() => new MissTrace(), zones: () => mgr);
            var angles = Vector3.Zero; // looking +X, so the pull-back runs −X through the IN plane at x = 0
            CameraTraceResult tr = world.TraceBox(new Vector3(50f, 0f, 0f), ChasePlacement.BoxMins,
                ChasePlacement.BoxMaxs, new Vector3(-50f, 0f, 0f));
            Assert.Equal(1, tr.ZonesCrossed);

            ViewPose p = ChasePlacement.Place(world, new Vector3(50f, 0f, 0f), new Vector3(-50f, 0f, 0f), angles);
            CamAssert.Near(tr.EndPos, p.Origin, 0.05f);
            CamAssert.Near(tr.Transform.TransformDirection(Vector3.UnitX), p.Forward, 1e-3f);
        }

        [Fact]
        public void No_Zone_Provider_Is_A_Plain_Trace()
        {
            var trace = new MissTrace();
            var world = new TraceWorldQuery(() => trace);
            CameraTraceResult tr = world.TraceLine(new Vector3(50f, 0f, 0f), new Vector3(-50f, 0f, 0f));
            Assert.Equal(0, tr.ZonesCrossed);
            Assert.Equal(1, trace.Calls);
            Assert.Equal(MoveFilter.WorldOnly, trace.LastFilter);
        }
    }
}

/// <summary>
/// [T77] The live ChaseCamera event/vehicle pull-back now runs through ChasePlacement over a PLAIN
/// TraceWorldQuery (ChaseCamera.LivePlainWorld: Api.Trace, no zones). These pin that path to the inline code it
/// replaced (kept below verbatim as the oracle), so routing the player's own death cam through the camera core
/// stays a no-op.
/// </summary>
public class LiveChasePathTests
{
    /// <summary>Scripted collision: box sweeps and line traces answer from separate hooks; records filters.</summary>
    private sealed class ScriptTrace : ITraceService
    {
        public Func<Vector3, Vector3, TraceResult> Box = (_, e) => TraceResult.Miss(e);
        public Func<Vector3, Vector3, TraceResult> Line = (_, e) => TraceResult.Miss(e);
        public readonly List<MoveFilter> Filters = new();

        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter,
            Entity? ignore)
        {
            Filters.Add(filter);
            return mins == Vector3.Zero && maxs == Vector3.Zero ? Line(start, end) : Box(start, end);
        }

        public int PointContents(Vector3 point) => 0;
        public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;
    }

    /// <summary>The pre-T77 ChaseCamera.ApplyEvent/ApplyVehicle tail, verbatim (Api.Trace → <paramref name="t"/>).</summary>
    private static Vector3 OldInline(ITraceService t, Vector3 pivot, Vector3 target, Vector3 forwardQuake)
    {
        Vector3 mins = new(-12f, -12f, -8f), maxs = new(12f, 12f, 8f);
        TraceResult tr = t.Trace(pivot, mins, maxs, target, MoveFilter.WorldOnly, null);
        if (tr.StartSolid)
        {
            TraceResult lt = t.Trace(pivot, Vector3.Zero, Vector3.Zero, target, MoveFilter.WorldOnly, null);
            return lt.EndPos - forwardQuake * mins.Z;
        }
        return tr.EndPos;
    }

    private static Vector3 NewPath(ITraceService t, Vector3 pivot, Vector3 target, Vector3 forwardQuake)
        => ChasePlacement.PullBack(new TraceWorldQuery(() => t), pivot, target, forwardQuake).EndPos;

    public static IEnumerable<object[]> Cases()
    {
        yield return new object[] { "open" };
        yield return new object[] { "wall" };
        yield return new object[] { "startsolid" };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Plain_World_PullBack_Matches_The_Old_Inline_Trace(string scenario)
    {
        var t = new ScriptTrace();
        Vector3 pivot = new(10f, 20f, 50f);
        Vector3 forward = Vector3.Normalize(new Vector3(1f, 0.5f, -0.2f));
        Vector3 target = pivot - forward * 120f;
        switch (scenario)
        {
            case "wall":
                t.Box = (s, e) => new TraceResult { Fraction = 0.4f, EndPos = Vector3.Lerp(s, e, 0.4f),
                    PlaneNormal = Vector3.UnitX };
                break;
            case "startsolid":
                t.Box = (s, _) => new TraceResult { Fraction = 0f, EndPos = s, StartSolid = true, AllSolid = true };
                t.Line = (s, e) => new TraceResult { Fraction = 0.25f, EndPos = Vector3.Lerp(s, e, 0.25f),
                    PlaneNormal = -Vector3.UnitX };
                break;
        }
        Vector3 expected = OldInline(t, pivot, target, forward);
        t.Filters.Clear();
        CamAssert.Near(expected, NewPath(t, pivot, target, forward), 1e-4f);
        Assert.All(t.Filters, f => Assert.Equal(MoveFilter.WorldOnly, f));
    }

    [Fact]
    public void No_Collision_Service_Returns_The_Target_Like_The_Old_Api_Guard()
    {
        // Old code: `if (Api.Services is not null) { ...trace... } return target;` — LivePlainWorld's provider
        // answers null when Api.Services is null, and a null trace service is a miss at the target.
        Vector3 pivot = new(0f, 0f, 40f), target = new(-100f, 0f, 40f);
        Vector3 got = ChasePlacement.PullBack(new TraceWorldQuery(() => null), pivot, target, Vector3.UnitX).EndPos;
        Assert.Equal(target, got);
    }
}

internal sealed class MissTrace : ITraceService
{
    public int Calls;
    public MoveFilter LastFilter;
    public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
    {
        Calls++;
        LastFilter = filter;
        return TraceResult.Miss(end);
    }
    public int PointContents(Vector3 point) => 7;
    public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;
}

public class TraceWorldQueryTests
{
    private static BspData TwoClusterBsp() => new()
    {
        Planes = new[] { new BspPlane(new Vector3(1, 0, 0), 0f) },
        Nodes = new[] { new BspNode(0, -1, -2) },
        Leafs = new[] { new BspLeaf(0, 0, 0, 0, 0, 0), new BspLeaf(1, 0, 0, 0, 0, 0) },
        Vis = new BspVis(2, 1, new byte[] { 0b0000_0001, 0b0000_0010 }), // each cluster sees only itself
    };

    [Fact]
    public void No_Collision_World_Misses_And_Reads_Empty()
    {
        var w = new TraceWorldQuery(() => null);
        CameraTraceResult r = w.TraceBox(Vector3.Zero, -Vector3.One, Vector3.One, new Vector3(10f, 0f, 0f));
        Assert.False(r.Hit);
        Assert.Equal(new Vector3(10f, 0f, 0f), r.EndPos);
        Assert.Equal(0, w.PointContents(Vector3.Zero));
    }

    [Fact]
    public void Without_Pvs_Every_Query_Degrades_To_Visible()
    {
        // A .vmap map: collision but no BSP at all.
        var w = new TraceWorldQuery(() => new MissTrace(), () => null);
        Assert.False(w.HasPvs);
        Assert.Equal(-1, w.LeafAt(Vector3.Zero));
        Assert.Equal(-1, w.ClusterAt(Vector3.Zero));
        Assert.True(w.ClustersVisible(0, 1));
        Assert.True(w.PointsPotentiallyVisible(new Vector3(10, 0, 0), new Vector3(-10, 0, 0)));
        Assert.Equal(7, w.PointContents(Vector3.Zero));
    }

    [Fact]
    public void Unvised_Bsp_Has_Leaves_But_No_Clusters()
    {
        BspData vised = TwoClusterBsp();
        var bsp = new BspData
        {
            Planes = vised.Planes, Nodes = vised.Nodes, Leafs = vised.Leafs,
            Vis = new BspVis(0, 0, Array.Empty<byte>()),
        };
        var w = new TraceWorldQuery(() => null, () => new BspPvs(bsp));
        Assert.False(w.HasPvs);
        Assert.Equal(1, w.LeafAt(new Vector3(-10, 0, 0)));
        Assert.Equal(-1, w.ClusterAt(new Vector3(-10, 0, 0)));
        Assert.True(w.PointsPotentiallyVisible(new Vector3(10, 0, 0), new Vector3(-10, 0, 0)));
    }

    [Fact]
    public void Vised_Bsp_Answers_Leaf_Cluster_And_Visibility()
    {
        var pvs = new BspPvs(TwoClusterBsp());
        var w = new TraceWorldQuery(() => null, () => pvs);
        Assert.True(w.HasPvs);
        var front = new Vector3(10, 0, 0);
        var back = new Vector3(-10, 0, 0);
        Assert.Equal(0, w.ClusterAt(front));
        Assert.Equal(1, w.ClusterAt(back));
        Assert.True(w.ClustersVisible(0, 0));
        Assert.False(w.ClustersVisible(0, 1));
        Assert.True(w.ClustersVisible(-1, 1)); // unknown cluster → conservative
        Assert.False(w.PointsPotentiallyVisible(front, back));
    }

    [Fact]
    public void Providers_Are_Read_Per_Call_So_A_Map_Change_Is_Seen()
    {
        BspPvs? current = null;
        var w = new TraceWorldQuery(() => null, () => current);
        Assert.False(w.HasPvs);
        current = new BspPvs(TwoClusterBsp());
        Assert.True(w.HasPvs);
    }
}

public class InterpolatedEntitySamplerTests
{
    private sealed class FakeSource : IInterpolatedEntitySource
    {
        public readonly Dictionary<int, NetEntityState> States = new();
        public readonly Dictionary<int, Vector3> Interp = new();
        public int ViewAnglesFor;
        public float LastTime;
        public float RenderTime { get; set; }

        public void CopyIds(List<int> into)
        {
            into.Clear();
            into.AddRange(States.Keys);
            into.Sort();
        }

        public bool TryGetState(int id, out NetEntityState state) => States.TryGetValue(id, out state);

        public bool TrySampleInterpolated(int id, float time, out Vector3 origin, out Vector3 angles)
        {
            LastTime = time;
            angles = new Vector3(0f, 45f, 0f);
            return Interp.TryGetValue(id, out origin);
        }

        public bool TryGetViewAngles(int id, float time, out Vector3 viewAngles)
        {
            viewAngles = new Vector3(5f, 6f, 0f);
            return id == ViewAnglesFor;
        }
    }

    private static NetEntityState State(NetEntityKind kind, Vector3 origin, NetEntityFlags flags = 0, int colormap = 0)
        => new() { Kind = kind, Origin = origin, Angles = new Vector3(0f, 90f, 0f), Flags = flags, Colormap = colormap };

    [Fact]
    public void Lists_Entities_Ascending_With_Kind_Team_And_Dead()
    {
        var src = new FakeSource();
        src.States[9] = State(NetEntityKind.Projectile, Vector3.Zero);
        src.States[2] = State(NetEntityKind.Player, Vector3.Zero, NetEntityFlags.Dead, colormap: 5);
        src.States[4] = State(NetEntityKind.Gib, Vector3.Zero);
        src.States[6] = State(NetEntityKind.None, Vector3.Zero);
        var list = new List<CameraEntity>();
        new InterpolatedEntitySampler(src).GetEntities(list);
        Assert.Equal(new[]
        {
            new CameraEntity(2, CameraEntityKind.Player, 5, true),
            new CameraEntity(4, CameraEntityKind.Other, 0, false),
            new CameraEntity(9, CameraEntityKind.Projectile, 0, false),
        }, list);

        var ids = new List<int>();
        InterpolatedEntitySampler.CollectIds(new InterpolatedEntitySampler(src), CameraEntityKind.Player, list, ids);
        Assert.Equal(new[] { 2 }, ids);
    }

    [Fact]
    public void Samples_The_Interpolated_Pose_At_The_Requested_Time()
    {
        var src = new FakeSource();
        src.States[3] = State(NetEntityKind.Player, new Vector3(1f, 1f, 1f));
        src.Interp[3] = new Vector3(50f, 60f, 70f);
        var sampler = new InterpolatedEntitySampler(src);
        Assert.True(sampler.TrySample(3, 12.5, out EntityPose p));
        Assert.Equal(12.5f, src.LastTime);
        Assert.Equal(new Vector3(50f, 60f, 70f), p.Origin);
        Assert.Equal(new Vector3(0f, 45f, 0f), p.Angles);
        Assert.Null(p.ViewAngles);
    }

    /// <summary>A source over the REAL two-snapshot buffer ClientNet uses, to pin down the window limit.</summary>
    private sealed class BufferSource : IInterpolatedEntitySource
    {
        public readonly InterpolationBuffer Buffer = new();
        public float RenderTime => Buffer.Current.Time;
        public void CopyIds(List<int> into) { into.Clear(); into.Add(1); }
        public bool TryGetState(int id, out NetEntityState state)
        {
            state = new NetEntityState { Kind = NetEntityKind.Player, Origin = Buffer.Current.Origin };
            return id == 1;
        }
        public bool TrySampleInterpolated(int id, float time, out Vector3 origin, out Vector3 angles)
        {
            Snapshot snap = Buffer.Sample(time);
            origin = snap.Origin;
            angles = snap.Angles;
            return true;
        }
        public bool TryGetViewAngles(int id, float time, out Vector3 viewAngles) { viewAngles = default; return false; }
    }

    [Fact]
    public void Live_Adapter_Is_Not_Time_Addressable_Outside_The_Two_Snapshot_Window_It_Clamps()
    {
        // Three snapshots 0.05 s apart, moving +100 qu each: only the last two are held.
        var src = new BufferSource();
        for (int i = 0; i < 3; i++)
            src.Buffer.Note(new Snapshot { Time = 1f + 0.05f * i, Origin = new Vector3(100f * i, 0f, 0f) }, false,
                1f + 0.05f * (i - 1));
        var sampler = new InterpolatedEntitySampler(src);
        Assert.False(sampler.IsTimeAddressable);

        Assert.True(sampler.TrySample(1, 1.075, out EntityPose mid));       // inside: a real lerp
        Assert.InRange(mid.Origin.X, 149f, 151f);
        Assert.True(sampler.TrySample(1, 1.0, out EntityPose old));         // the dropped snapshot's time...
        Assert.InRange(old.Origin.X, 99f, 101f);                            // ...clamps to the oldest HELD pose
        Assert.True(sampler.TrySample(1, 0.5, out EntityPose older));
        Assert.Equal(old.Origin, older.Origin);                              // anything earlier answers the same
    }

    [Fact]
    public void Falls_Back_To_The_Raw_State_Without_Interpolation_And_Reports_View_Angles_When_Known()
    {
        var src = new FakeSource { ViewAnglesFor = 3 };
        src.States[3] = State(NetEntityKind.Player, new Vector3(1f, 2f, 3f));
        var sampler = new InterpolatedEntitySampler(src);
        Assert.True(sampler.TrySample(3, 0.0, out EntityPose p));
        Assert.Equal(new Vector3(1f, 2f, 3f), p.Origin);   // cl_nolerp / no sample → newest decoded state
        Assert.Equal(new Vector3(0f, 90f, 0f), p.Angles);
        Assert.Equal(new Vector3(5f, 6f, 0f), p.ViewAngles);
        Assert.False(sampler.TrySample(99, 0.0, out _));
    }
}

/// <summary>
/// [T77] Camera sampling and model drawing must use ONE clock (ClientNet.RemoteRenderTime). The game side is not
/// compiled into the test assembly, so the behaviour is tested through the Godot-free adapter and the wiring is
/// pinned by reading the game sources.
/// </summary>
public class CameraRenderClockGuardTests
{
    private sealed class ClockSource : IInterpolatedEntitySource
    {
        public float RenderTime { get; set; }
        public readonly List<float> AskedTimes = new();
        public void CopyIds(List<int> into) { into.Clear(); into.Add(5); }
        public bool TryGetState(int id, out NetEntityState state)
        {
            state = new NetEntityState { Kind = NetEntityKind.Player };
            return id == 5;
        }
        public bool TrySampleInterpolated(int id, float time, out Vector3 origin, out Vector3 angles)
        {
            AskedTimes.Add(time);
            origin = new Vector3(time * 100f, 0f, 0f);
            angles = Vector3.Zero;
            return true;
        }
        public bool TryGetViewAngles(int id, float time, out Vector3 viewAngles) { viewAngles = default; return false; }
    }

    [Fact]
    public void Sampler_RenderTime_Is_The_Source_Render_Clock_And_A_Director_Samples_Exactly_It()
    {
        var src = new ClockSource { RenderTime = 41.3125f };
        var sampler = new InterpolatedEntitySampler(src);
        Assert.Equal(41.3125, sampler.RenderTime);

        // The host builds ctx.Time from sampler.RenderTime (NetGame.Camera); a director asks for ctx.Time, so the
        // source is asked for the very instant its renderer draws at — frame after frame, as the clock advances.
        var follow = new FollowDirector();
        var w = new FakeWorld();
        follow.Enter(new CameraContext(sampler.RenderTime, 0f, sampler, w, 5), null);
        for (int i = 0; i < 3; i++)
        {
            src.RenderTime += 1f / 30f;
            follow.Evaluate(new CameraContext(sampler.RenderTime, 0.016f, sampler, w, 5));
            Assert.Equal(src.RenderTime, src.AskedTimes[^1]);
        }
    }

    private static string Code(params string[] rel)
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        string path = System.IO.Path.Combine(new[] { TestPaths.RepoRoot }.Concat(rel).ToArray());
        Assert.True(System.IO.File.Exists(path), path);
        return CameraSourceScan.StripLineComments(System.IO.File.ReadAllText(path));
    }

    [Fact]
    public void Renderer_And_Camera_Both_Read_RemoteRenderTime()
    {
        // ClientNet names the clock once.
        Assert.Matches(@"public float RemoteRenderTime\s*=>", Code("game", "net", "ClientNet.cs"));

        // The renderer draws remote player models at it...
        string view = Code("game", "net", "ClientEntityView.cs");
        Assert.Matches(@"PoseTime\(NetEntityKind kind\)\s*=>[^\n]*\n\s*\?\s*_net\.RemoteRenderTime", view);
        Assert.Matches(@"_net\.SampleRemote\(id,\s*PoseTime\(s\.Kind\),", view);
        Assert.DoesNotMatch(@"SampleRemote\([^,]+,\s*(_net\.)?LatestServerTime", view);

        // ...the camera's entity source reports the same property as its render clock...
        Assert.Matches(@"RenderTime\s*=>\s*_client\(\)\?\.RemoteRenderTime", Code("game", "net", "ClientNetEntitySource.cs"));

        // ...and the host's clock is the sampler's, not a separately chosen one.
        string wiring = Code("game", "net", "NetGame.Camera.cs");
        Assert.Matches(@"Clock\s*=\s*\(\)\s*=>\s*sampler\.RenderTime", wiring);
        Assert.Matches(@"Sampler\s*=\s*sampler\b", wiring);
        foreach (string f in new[] { "NetGame.Camera.cs", "ClientNetEntitySource.cs" })
        {
            string c = Code("game", "net", f);
            Assert.DoesNotContain("_renderClock", c);
            Assert.DoesNotContain("LatestServerTime", c);
        }
        string host = Code("game", "client", "CameraDirectorHost.cs");
        Assert.DoesNotContain("_renderClock", host);
        Assert.DoesNotContain("LatestServerTime", host);
    }
}

/// <summary>Reads game/engine sources for the wiring guards (the game assembly is not referenced by the tests).</summary>
internal static class CameraSourceScan
{
    public static string StripLineComments(string code)
    {
        var sb = new System.Text.StringBuilder(code.Length);
        foreach (string line in code.Split('\n'))
        {
            string t = line.TrimStart();
            if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("*", StringComparison.Ordinal))
                continue;
            sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }
}
