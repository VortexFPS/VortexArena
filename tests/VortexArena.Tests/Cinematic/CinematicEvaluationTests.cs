using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Cinematic;
using Xunit;
using static VortexArena.Tests.Cinematic.CinematicTestKit;

namespace VortexArena.Tests.Cinematic;

/// <summary>[T75] The interpolation math and the pure evaluator (cinematic-playback-scripts.md §4, §10).</summary>
public class CinematicEvaluationTests
{
    // =====================================================================================
    //  Math
    // =====================================================================================

    [Fact]
    public void Ease_Curves_Hit_Their_Endpoints_And_Shape_The_Middle()
    {
        foreach (KeyEase e in Enum.GetValues<KeyEase>())
        {
            Assert.Equal(0f, CinematicMath.Ease(e, 0f));
            Assert.Equal(1f, CinematicMath.Ease(e, 1f));
            Assert.Equal(0f, CinematicMath.Ease(e, -3f));
            Assert.Equal(1f, CinematicMath.Ease(e, 7f));
            Assert.Equal(0f, CinematicMath.Ease(e, float.NaN));
            float prev = 0f;
            for (int i = 1; i <= 100; i++)
            {
                float v = CinematicMath.Ease(e, i / 100f);
                Assert.True(v >= prev, $"{e} is not monotone at {i}");
                prev = v;
            }
        }
        Assert.Equal(0.5f, CinematicMath.Ease(KeyEase.Linear, 0.5f));
        Assert.Equal(0.25f, CinematicMath.Ease(KeyEase.EaseIn, 0.5f));    // slow start
        Assert.Equal(0.75f, CinematicMath.Ease(KeyEase.EaseOut, 0.5f));   // slow end
        Assert.Equal(0.5f, CinematicMath.Ease(KeyEase.EaseInOut, 0.5f));
        Assert.True(CinematicMath.Ease(KeyEase.EaseInOut, 0.1f) < 0.1f && CinematicMath.Ease(KeyEase.EaseInOut, 0.9f) > 0.9f);
    }

    [Fact]
    public void CatmullRom_Passes_Through_Its_Keys_And_Is_Uniform_CatmullRom_On_An_Even_Grid()
    {
        Vector3 p0 = new(0, 0, 0), p1 = new(10, 5, 0), p2 = new(20, -5, 3), p3 = new(35, 0, 0);
        Near(p1, CinematicMath.CatmullRom(p0, p1, p2, p3, 0, 1, 2, 3, 0f));
        Near(p2, CinematicMath.CatmullRom(p0, p1, p2, p3, 0, 1, 2, 3, 1f));
        // Textbook uniform Catmull-Rom.
        foreach (float u in new[] { 0.1f, 0.25f, 0.5f, 0.8f })
        {
            Vector3 classic = 0.5f * (2f * p1 + (-p0 + p2) * u + (2f * p0 - 5f * p1 + 4f * p2 - p3) * u * u
                                      + (-p0 + 3f * p1 - 3f * p2 + p3) * u * u * u);
            Near(classic, CinematicMath.CatmullRom(p0, p1, p2, p3, 0, 1, 2, 3, u), 1e-3f);
        }
        // Evenly spaced collinear keys move at constant speed.
        Near(new Vector3(15, 0, 0), CinematicMath.CatmullRom(new(0, 0, 0), new(10, 0, 0), new(20, 0, 0), new(30, 0, 0), 0, 1, 2, 3, 0.5f));
    }

    [Fact]
    public void Path_Velocity_Is_Continuous_Across_A_Key_Even_With_Uneven_Spacing()
    {
        var keys = new List<PoseKey> { Key(0, 0, 0, 0), Key(1, 100, 0, 0), Key(4, 120, 300, 0), Key(4.5, 0, 300, 50) };
        var ctx = new ShotContext(0, EmptyEntitySampler.Instance, CinematicEnvironment.Default, new CinematicScript(), 0);
        foreach (double kt in new[] { 1.0, 4.0 })
        {
            // Second-order one-sided differences: the velocity arriving at the key and the one leaving it.
            const double h = 1e-2;
            Vector3 P(double t) => CinematicPathSource.EvaluatePath(keys, t, ctx)!.Value.Origin;
            Vector3 vIn = (3f * P(kt) - 4f * P(kt - h) + P(kt - 2 * h)) / (float)(2 * h);
            Vector3 vOut = (-3f * P(kt) + 4f * P(kt + h) - P(kt + 2 * h)) / (float)(2 * h);
            Assert.True(Vector3.Distance(vIn, vOut) < 0.02f * Math.Max(1f, vIn.Length()), $"velocity jumps at key t={kt}: {vIn} vs {vOut}");
            Vector3 b = P(kt - 1e-3), c = P(kt + 1e-3);
            // ...and the position too (no discontinuity), and the key is hit.
            Near(CinematicPathSource.EvaluatePath(keys, kt, ctx)!.Value.Origin, (b + c) * 0.5f, 0.5f);
        }
    }

    [Fact]
    public void Slerp_Takes_The_Short_Way_Across_The_Yaw_Seam()
    {
        Vector3 mid = CinematicMath.SlerpAngles(new Vector3(0, 170, 0), new Vector3(0, -170, 0), 0.5f);
        SameAim(new Vector3(0, 180, 0), mid);
        Vector3 quarter = CinematicMath.SlerpAngles(new Vector3(0, 350, 0), new Vector3(0, 10, 0), 0.25f);
        SameAim(new Vector3(0, -5, 0), quarter);
        // Near-vertical pitch does not wobble the yaw through an Euler lerp.
        Vector3 steep = CinematicMath.SlerpAngles(new Vector3(85, 0, 0), new Vector3(85, 90, 0), 0.5f);
        Assert.InRange(steep.X, 84f, 89.9f);
    }

    [Fact]
    public void A_Key_Without_A_Fov_Holds_The_Last_One_Set()
    {
        var keys = new List<PoseKey> { Key(0, 0, 0, 0), Key(1, 1, 0, 0, fov: 100), Key(2, 2, 0, 0), Key(3, 3, 0, 0, fov: 60), Key(4, 4, 0, 0) };
        var ctx = new ShotContext(0, EmptyEntitySampler.Instance, CinematicEnvironment.Default, new CinematicScript(), 0);
        float Fov(double t) => CinematicPathSource.EvaluatePath(keys, t, ctx)!.Value.Fov;
        Assert.Equal(100f, Fov(0));      // before the first set: the first set
        Assert.Equal(100f, Fov(1.5));
        Assert.Equal(100f, Fov(2));
        Assert.Equal(80f, Fov(2.5), 3);
        Assert.Equal(60f, Fov(3.5));
        Assert.Equal(60f, Fov(9));
        var none = new List<PoseKey> { Key(0, 0, 0, 0), Key(1, 1, 0, 0) };
        Assert.Equal(0f, CinematicPathSource.EvaluatePath(none, 0.5, ctx)!.Value.Fov);
    }

    [Fact]
    public void Fov_Of_Zero_Means_The_Viewers_Own_And_Is_Borrowed_Across()
    {
        Assert.Equal(0f, CinematicMath.LerpFov(0, 0, 0.5f));
        Assert.Equal(90f, CinematicMath.LerpFov(0, 90, 0.2f));
        Assert.Equal(100f, CinematicMath.LerpFov(90, 110, 0.5f));
    }

    // =====================================================================================
    //  Shots
    // =====================================================================================

    private static CinematicScript ThreeShots()
    {
        var s = new CinematicScript();
        s.Shots.Add(PathShot(2, 6, Key(2, 0, 0, 0, yaw: 0, fov: 90), Key(4, 100, 0, 0, yaw: 90), Key(6, 100, 100, 0, yaw: 180)));
        s.Shots.Add(Static(6, 8, Key(6, 500, 500, 50, pitch: 20, yaw: -90)));
        s.Shots.Add(Static(10, 12, Key(10, -200, 0, 0, yaw: 45)));
        return s;
    }

    [Fact]
    public void Keys_Are_Hit_Exactly_And_The_Fov_Eases_Between_Them()
    {
        CinematicScript s = ThreeShots();
        var sampler = new FnSampler();
        CinematicSample at2 = s.EvaluateAt(2, sampler)!.Value;
        Near(new Vector3(0, 0, 0), at2.Pose.Origin);
        Assert.Equal(90f, at2.Pose.Fov);
        CinematicSample at4 = s.EvaluateAt(4, sampler)!.Value;
        Near(new Vector3(100, 0, 0), at4.Pose.Origin);
        SameAim(new Vector3(0, 90, 0), at4.Pose.Angles);
        Assert.Equal(90f, at4.Pose.Fov); // the second key has no fov: borrowed
        Assert.Equal(0, at4.ShotIndex);
    }

    [Fact]
    public void Before_Gaps_And_After_The_Script_The_Neighbouring_Shot_Is_Held()
    {
        CinematicScript s = ThreeShots();
        var sampler = new FnSampler();
        Near(new Vector3(0, 0, 0), s.EvaluateAt(0, sampler)!.Value.Pose.Origin);          // before: the first start
        CinematicSample gap = s.EvaluateAt(9, sampler)!.Value;                             // a gap: shot 1 held
        Assert.Equal(1, gap.ShotIndex);
        Near(new Vector3(500, 500, 50), gap.Pose.Origin);
        Near(new Vector3(-200, 0, 0), s.EvaluateAt(99, sampler)!.Value.Pose.Origin);      // after: the last held
        Assert.Null(new CinematicScript().EvaluateAt(1, sampler));
        Assert.Null(s.EvaluateAt(double.NaN, sampler));
    }

    [Fact]
    public void Cut_Lands_At_Once_And_Blend_Crossfades_With_Smoothstep()
    {
        CinematicScript s = ThreeShots();
        var sampler = new FnSampler();
        // Cut: the instant the new shot starts, its own pose.
        CinematicSample cut = s.EvaluateAt(6, sampler)!.Value;
        Assert.Equal(1, cut.ShotIndex);
        Assert.False(cut.Blending);
        Near(new Vector3(500, 500, 50), cut.Pose.Origin);

        s.Shots[1].Transition = ShotTransition.Blend;
        s.Shots[1].BlendSeconds = 1;
        ViewPose from = s.EvaluateAt(Math.BitDecrement(6.0), sampler)!.Value.Pose;   // shot 0 at its end
        CinematicSample half = s.EvaluateAt(6.5, sampler)!.Value;
        Assert.True(half.Blending);
        ViewPose expected = ViewPose.Blend(from, s.Shots[1].Keys[0].ToPose(), ViewPose.SmoothStep(0.5f));
        Near(expected.Origin, half.Pose.Origin, 0.01f);
        SameAim(expected.Angles, half.Pose.Angles, 0.05f);
        // Continuous into the blend (no pop at its start) and done by its end.
        Near(from.Origin, s.EvaluateAt(6, sampler)!.Value.Pose.Origin, 0.01f);
        Assert.False(s.EvaluateAt(7, sampler)!.Value.Blending);
        Near(new Vector3(500, 500, 50), s.EvaluateAt(7, sampler)!.Value.Pose.Origin);
    }

    [Fact]
    public void LookAt_Aims_At_The_Moving_Subjects_Eye_And_Falls_Back_When_It_Is_Absent()
    {
        var sampler = new FnSampler();
        sampler.Entities[7] = t => t < 5 ? new EntityPose(new Vector3(100, (float)t * 50f, 0), Vector3.Zero) : null;
        var s = new CinematicScript();
        s.Shots.Add(PathShot(0, 10, Key(0, 0, 0, 0, yaw: 33, lookAt: 7), Key(10, 0, 0, 0, yaw: 33, lookAt: 7)));
        foreach (double t in new[] { 0.0, 1.5, 3.25, 4.9 })
        {
            ViewPose p = s.EvaluateAt(t, sampler)!.Value.Pose;
            Vector3 eye = new(100, (float)t * 50f, Eye);
            SameAim(ViewPose.LookAt(p.Origin, eye).Angles, p.Angles, 0.05f);
        }
        SameAim(new Vector3(0, 33, 0), s.EvaluateAt(6, sampler)!.Value.Pose.Angles); // gone: the stored angles
    }

    [Fact]
    public void Follow_FirstPerson_Uses_Recorded_View_Angles_Else_Body_Yaw()
    {
        var sampler = new FnSampler();
        sampler.Entities[3] = t => new EntityPose(new Vector3(10, 20, 30), new Vector3(-5, 60, 0), new Vector3(12, 70, 0));
        sampler.Entities[4] = t => new EntityPose(new Vector3(0, 0, 0), new Vector3(-30, 120, 0)); // a v2 demo: no view
        var s = new CinematicScript();
        s.Shots.Add(Follow(0, 5, 3, FollowView.FirstPerson));
        s.Shots.Add(Follow(5, 10, 4, FollowView.FirstPerson));
        CinematicSample a = s.EvaluateAt(1, sampler)!.Value;
        Near(new Vector3(10, 20, 30 + Eye), a.Pose.Origin);
        SameAim(new Vector3(12, 70, 0), a.Pose.Angles);
        Assert.Equal(3, a.FirstPersonId);
        CinematicSample b = s.EvaluateAt(6, sampler)!.Value;
        SameAim(new Vector3(0, 120, 0), b.Pose.Angles);  // body yaw, level: a body's pitch is not the aim
    }

    [Fact]
    public void Follow_Ids_Go_Through_The_Hosts_Id_Map()
    {
        var sampler = new FnSampler();
        sampler.Entities[8195] = t => new EntityPose(new Vector3(1, 2, 3), Vector3.Zero, Vector3.Zero);
        var s = new CinematicScript();
        s.Shots.Add(Follow(0, 5, 3, FollowView.FirstPerson));
        Assert.Null(s.EvaluateAt(1, sampler));
        var env = new CinematicEnvironment { MapId = id => id + 8192 };
        Assert.Equal(8195, s.EvaluateAt(1, sampler, env)!.Value.FirstPersonId);
    }

    [Fact]
    public void Follow_Chase_Sits_Behind_And_Above_And_Is_Pulled_In_By_The_World()
    {
        var sampler = new FnSampler();
        sampler.Entities[3] = t => new EntityPose(new Vector3(0, 0, 0), Vector3.Zero, new Vector3(0, 0, 0));
        var s = new CinematicScript();
        CinematicShot chase = Follow(0, 5, 3);
        chase.ChaseSmoothing = 0;
        s.Shots.Add(chase);
        ViewPose free = s.EvaluateAt(1, sampler)!.Value.Pose;
        Near(new Vector3(-160, 0, Eye + 24), free.Origin);
        SameAim(Vector3.Zero, free.Angles);
        Assert.Equal(0, s.EvaluateAt(1, sampler)!.Value.FirstPersonId);

        var walled = new CinematicEnvironment { World = new HalfWayWorld() };
        ViewPose clipped = s.EvaluateAt(1, sampler, walled)!.Value.Pose;
        Assert.True(clipped.Origin.X > -100f && clipped.Origin.X < -50f, $"not pulled in: {clipped.Origin}");
    }

    [Fact]
    public void Chase_Smoothing_Damps_A_Flick_And_Stays_Continuous_In_Time()
    {
        // The subject snaps its view 90 degrees at t = 1.0; the chase camera turns over the smoothing window.
        var sampler = new FnSampler();
        sampler.Entities[3] = t => new EntityPose(Vector3.Zero, Vector3.Zero, new Vector3(0, t < 1.0 ? 0 : 90, 0));
        var s = new CinematicScript();
        CinematicShot chase = Follow(0, 5, 3);
        chase.ChaseSmoothing = 0.4f;
        s.Shots.Add(chase);
        var env = new CinematicEnvironment { TickSeconds = 1 / 72.0 };
        float yawAt(double t) => s.EvaluateAt(t, sampler, env)!.Value.Pose.Angles.Y;
        Assert.Equal(0f, yawAt(0.9), 2);
        float mid = yawAt(1.2);
        Assert.InRange(mid, 20f, 70f);                     // half way through the window: half way round
        Assert.Equal(90f, yawAt(1.6), 1);                  // the window has passed
        float prev = yawAt(1.0);
        for (double t = 1.0; t < 1.5; t += 1 / 240.0)     // sub-tick steps: no jumps
        {
            float y = yawAt(t);
            Assert.True(Math.Abs(y - prev) < 3f, $"yaw jumps at {t}: {prev} -> {y}");
            prev = y;
        }
        // Over a sampler that only knows "now" the smoothing is off: the camera follows the view directly.
        sampler.Addressable = false;
        Assert.Equal(90f, yawAt(1.2), 1);
    }

    [Fact]
    public void A_Shot_That_Cannot_Be_Shown_Falls_Back_To_Its_Neighbour()
    {
        var sampler = new FnSampler(); // nobody in the demo
        var s = new CinematicScript();
        s.Shots.Add(Static(0, 5, Key(0, 1, 1, 1)));
        s.Shots.Add(Follow(5, 10, 9));
        s.Shots.Add(new CinematicShot { Start = 10, End = 12, Source = "nosuchsource" });
        CinematicSample a = s.EvaluateAt(7, sampler)!.Value;
        Assert.Equal(0, a.ShotIndex);                         // the follow subject is absent: shot 0 held
        Assert.Equal(0, s.EvaluateAt(11, sampler)!.Value.ShotIndex); // unknown source: same
        var onlyFollow = new CinematicScript();
        onlyFollow.Shots.Add(Follow(0, 5, 9));
        Assert.Null(onlyFollow.EvaluateAt(1, sampler));       // nothing at all to show: no opinion
    }

    [Fact]
    public void Director_Shots_Use_Only_Registered_Time_Pure_Directors()
    {
        var pure = new FixedDirector("action", pure: true, new ViewPose(new Vector3(9, 9, 9), Vector3.Zero));
        var impure = new FixedDirector("freefly", pure: false, new ViewPose(Vector3.One, Vector3.Zero));
        var env = new CinematicEnvironment
        {
            Directors = n => n == "action" ? pure : n == "freefly" ? impure : null,
        };
        var s = new CinematicScript();
        s.Shots.Add(Static(0, 1, Key(0, 0, 0, 0)));
        s.Shots.Add(new CinematicShot { Start = 1, End = 5, Source = ShotSourceNames.Director, SubjectId = 2 }); // "action" by default
        s.Shots.Add(new CinematicShot { Start = 5, End = 9, Source = ShotSourceNames.Director, Director = "freefly" });
        var sampler = new FnSampler();
        Near(new Vector3(9, 9, 9), s.EvaluateAt(2, sampler, env)!.Value.Pose.Origin);
        Assert.Equal(2.0, pure.LastTime);
        Assert.Equal(2, pure.LastFollowed);
        Assert.Equal(1, s.EvaluateAt(6, sampler, env)!.Value.ShotIndex); // the interactive one is refused: held
    }

    [Fact]
    public void Shot_Sources_Are_A_Registry_That_A_Feature_Can_Plug_Into()
    {
        ShotSourceRegistry reg = ShotSourceRegistry.CreateBuiltIn();
        // [T79] "action" is ActionShotSource, the action camera as a shot source.
        Assert.Equal(new[] { "action", "cinematic", "director", "follow", "static" }, reg.Names);
        reg.Register(new OrbitSource());
        var s = new CinematicScript();
        s.Shots.Add(new CinematicShot { Start = 0, End = 4, Source = "orbit" });
        var env = new CinematicEnvironment { Sources = reg };
        Near(new Vector3(100, 0, 0), s.EvaluateAt(0, new FnSampler(), env)!.Value.Pose.Origin);
        Near(new Vector3(0, 100, 0), s.EvaluateAt(1, new FnSampler(), env)!.Value.Pose.Origin, 0.01f);
        Assert.Throws<ArgumentException>(() => reg.Register(new OrbitSource("Bad Name!")));
        Assert.False(ShotSourceRegistry.IsValidName(""));
        Assert.False(ShotSourceRegistry.IsValidName(new string('a', 40)));
    }

    [Fact]
    public void EvaluateAt_Is_Pure_Regardless_Of_Call_Order_And_History()
    {
        var sampler = new FnSampler();
        sampler.Entities[3] = t => new EntityPose(new Vector3((float)t * 30, 0, 0), new Vector3(0, (float)t * 10, 0), new Vector3(0, (float)t * 10, 0));
        CinematicScript s = ThreeShots();
        s.Shots[0].Keys[1].LookAtId = 3;
        s.Shots[1].Transition = ShotTransition.Blend;
        s.Shots[1].BlendSeconds = 0.75;
        s.Shots.Add(Follow(12, 16, 3));
        s.Shots.Add(Follow(16, 20, 3, FollowView.FirstPerson));
        var env = new CinematicEnvironment { TickSeconds = 1 / 72.0 };

        var times = new List<double>();
        for (int i = 0; i < 400; i++)
            times.Add(i * 0.0537);
        var first = new Dictionary<double, ViewPose>();
        foreach (double t in times)
            first[t] = s.EvaluateAt(t, sampler, env)!.Value.Pose;

        var rng = new Random(1234);
        for (int round = 0; round < 3; round++)
        {
            var shuffled = new List<double>(times);
            for (int i = shuffled.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }
            foreach (double t in shuffled)
            {
                s.EvaluateAt(rng.NextDouble() * 25, sampler, env); // unrelated "seek history" in between
                Assert.Equal(first[t], s.EvaluateAt(t, sampler, env)!.Value.Pose);
            }
        }
    }

    [Fact]
    public void InsertShot_Carves_Trims_And_Splits_What_It_Overlaps()
    {
        var s = new CinematicScript();
        s.Shots.Add(PathShot(0, 10, Key(0, 0, 0, 0), Key(10, 10, 0, 0)));
        s.Shots.Add(Static(10, 12, Key(10, 5, 5, 5)));
        s.Shots.Add(Static(12, 20, Key(12, 6, 6, 6)));
        int i = s.InsertShot(Follow(4, 15, 3));
        Assert.Equal(1, i);
        Assert.Equal(3, s.Shots.Count);
        Assert.Equal((0.0, 4.0), (s.Shots[0].Start, s.Shots[0].End));   // trimmed, keeps both keys
        Assert.Equal(2, s.Shots[0].Keys.Count);
        Assert.Equal((4.0, 15.0), (s.Shots[1].Start, s.Shots[1].End));
        Assert.Equal((15.0, 20.0), (s.Shots[2].Start, s.Shots[2].End)); // the static 10-12 is gone, 12-20 trimmed
        s.InsertShot(Static(16, 17, Key(16, 0, 0, 0)));                 // inside one: split around it
        Assert.Equal(new[] { 0.0, 4, 15, 16, 17 }, s.Shots.ConvertAll(x => x.Start));
        Assert.Equal(ShotTransition.Cut, s.Shots[4].Transition);
    }

    // =====================================================================================
    //  Fakes
    // =====================================================================================

    /// <summary>Every trace stops half way.</summary>
    private sealed class HalfWayWorld : IWorldQuery
    {
        public CameraTraceResult TraceLine(Vector3 start, Vector3 end) => Half(start, end);
        public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end) => Half(start, end);
        private static CameraTraceResult Half(Vector3 a, Vector3 b)
            => new(0.5f, Vector3.Lerp(a, b, 0.5f), Vector3.UnitX, false, false, 0, VortexArena.Common.Gameplay.WarpzoneTransformChain.Identity);
        public int PointContents(Vector3 point) => 0;
        public bool HasPvs => false;
        public int LeafAt(Vector3 point) => -1;
        public int ClusterAt(Vector3 point) => -1;
        public bool ClustersVisible(int from, int to) => true;
        public bool PointsPotentiallyVisible(Vector3 a, Vector3 b) => true;
    }

    private sealed class FixedDirector(string name, bool pure, ViewPose pose) : ICameraDirector
    {
        public double LastTime = double.NaN;
        public int LastFollowed;
        public string Name => name;
        public bool IsTimePure => pure;
        public bool WantsCut => false;
        public bool IsFirstPerson => false;
        public void Enter(in CameraContext ctx, ViewPose? from) { }
        public void Exit() { }
        public void OnTimelineDiscontinuity() { }

        public ViewPose? Evaluate(in CameraContext ctx)
        {
            LastTime = ctx.Time;
            LastFollowed = ctx.FollowedId;
            return pose;
        }
    }

    /// <summary>A plugged-in source: circles the origin at radius 100, a quarter turn a second.</summary>
    private sealed class OrbitSource(string name = "orbit") : IShotSource
    {
        public string Name => name;
        public string? Validate(CinematicShot shot) => null;

        public ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx)
        {
            double a = (ctx.Time - shot.Start) * Math.PI / 2;
            var p = new Vector3((float)Math.Cos(a) * 100, (float)Math.Sin(a) * 100, 0);
            return new ShotPose(ViewPose.LookAt(p, Vector3.Zero));
        }
    }
}
