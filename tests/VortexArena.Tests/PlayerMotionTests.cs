using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using Xunit;
using A = VortexArena.Common.Gameplay.AnimDecide.AnimUpperAction;

namespace VortexArena.Tests;

public class PlayerMotionTests
{
    private static PlayerAnimation Animation() => new(new IqmData { Anims = new[]
    {
        new IqmAnim("idle", 0, 10, 10, true),
        new IqmAnim("run", 10, 10, 10, true),
        new IqmAnim("strafeleft", 20, 20, 10, true),
        new IqmAnim("shoot", 40, 3, 10, false),
    }}, null, true);

    [Fact]
    public void DirectionChangeRetainsCyclePhaseAndFadesIndependently()
    {
        var animator = Animation();
        var e = new Entity { Flags = EntFlags.OnGround, Velocity = Vector3.UnitX * 320 };
        animator.Pose(e, false, false, 0, 0);
        animator.Pose(e, false, false, 0.49f, 0.49f);
        e.Velocity = Vector3.UnitY * 320;
        var legs = animator.Pose(e, false, false, 0.01f, 0.5f, moveBlend: 0.05f).Lower;
        Assert.Equal(30, legs.Frame); // halfway through the new 20-frame cycle
        Assert.Equal(15, legs.Frame3);
        Assert.Equal(0.896f, legs.Lerp3 + legs.Lerp4, 4);
        e.Velocity = Vector3.UnitX * 320;
        var reversed = animator.Pose(e, false, false, 0.01f, 0.51f, moveBlend: 0.05f).Lower;
        Assert.Equal(15, reversed.Frame);
        Assert.Equal(15, reversed.Frame3);
    }

    [Fact]
    public void ShootExpiresIntoAnAlreadyRunningStrideWithoutSnapping()
    {
        var animator = Animation();
        var e = new Entity { Flags = EntFlags.OnGround, Velocity = Vector3.UnitX * 320 };
        animator.Pose(e, false, false, 0, 0);
        e.UpperAction = (byte)A.Shoot;
        animator.Pose(e, false, false, 0.29f, 0.29f);
        e.UpperAction = 0;
        var pose = animator.Pose(e, false, false, 0.02f, 0.31f);
        Assert.Equal(42, pose.Upper.Frame3);
        Assert.Equal(pose.Lower.Frame, pose.Upper.Frame);
        Assert.InRange(pose.Upper.Lerp3 + pose.Upper.Lerp4, 0.64f, 0.66f);
        Assert.Equal(0f, pose.Lower.Lerp3 + pose.Lower.Lerp4);
        pose = animator.Pose(e, false, false, 0.04f, 0.35f);
        Assert.Equal(pose.Lower, pose.Upper);
    }

    private static IqmData StepClips()
    {
        static IqmFrame At(float x) => new() { Bones = new[]
        {
            new IqmBonePose(Vector3.UnitX * x, Quaternion.Identity, Vector3.One)
        }};
        return new IqmData
        {
            Joints = new[] { new IqmJoint("root", -1, default, Quaternion.Identity, Vector3.One) },
            Frames = new[] { At(0), At(10), At(-10) },
            Anims = new[]
            {
                new IqmAnim("idle", 0, 1, 10, true),
                new IqmAnim("run", 1, 1, 10, true),
                new IqmAnim("strafeleft", 2, 1, 10, true)
            }
        };
    }

    [Fact]
    public void InterruptedFadesRetainTheFullMixtureEvenWhenInterruptedAgain()
    {
        var iqm = StepClips();
        var anim = new PlayerAnimation(iqm, null, false);
        var player = new PlayerSkeleton(new(), new IqmSkeletalModel(iqm), new());
        var e = new Entity { Flags = EntFlags.OnGround };
        float Sample(Vector3 direction, float dt)
        {
            e.Velocity = 320 * direction;
            var (lower, upper) = anim.Pose(e, false, false, dt, 0, moveBlend: 0.1f);
            // Inspect the actual crossfade without the extra damping pass.
            player.FromLayers(lower, upper, 0, false);
            return player.GetBoneAbs(1).Origin.X;
        }

        Sample(default, 0);
        Sample(Vector3.UnitX, 0);
        Assert.Equal(5f, Sample(Vector3.UnitX, 0.05f), 4);
        Assert.Equal(5f, Sample(Vector3.UnitY, 0), 4);
        var midway = Sample(Vector3.UnitY, 0.03f);
        Assert.InRange(midway, -9f, 4f);
        Assert.Equal(midway, Sample(default, 0), 4);
        Assert.Equal(0, Sample(default, 0.11f));
        for (int i = 0; i < 30; i++)
            Sample(i % 2 == 0 ? Vector3.UnitX : default, 1f / 120);
        Assert.InRange(player.GetBoneAbs(1).Origin.X, 2f, 8f);
    }

    [Fact]
    public void DampingUsesElapsedTimeAndDoesNotReplayStaleMotion()
    {
        static float Step(int ticks, bool skip, bool cut = false)
        {
            var iqm = StepClips();
            var anim = new PlayerAnimation(iqm, null, false);
            var player = new PlayerSkeleton(new(), new IqmSkeletalModel(iqm), new());
            var e = new Entity { Flags = EntFlags.OnGround };
            anim.Pose(e, false, false, 0, 0);
            player.FromAnimation(new(0), new(0), 0, false, anim);
            for (int i = 1; i <= ticks; i++)
            {
                anim.Pose(e, false, false, 1f / 120, 0, blendTime: cut ? 0 : 0.05f);
                if (!skip || i == ticks)
                    player.FromAnimation(new(1), new(1), 0, false, anim);
            }
            return player.GetBoneAbs(1).Origin.X;
        }
        var visible = Step(5, false);
        Assert.InRange(visible, 4f, 7f);
        Assert.Equal(visible, Step(5, true), 4);
        Assert.Equal(10f, Step(30, true));
        Assert.Equal(10f, Step(1, false, cut: true));
    }

    [Fact]
    public void EnterStrideMatchesBothFeetAndShortensSlowSteps()
    {
        static IqmBonePose Bone(float x) => new(new Vector3(x, 0, 0), Quaternion.Identity, Vector3.One);
        static IqmFrame Pose(float x) => new() { Bones = new[] { Bone(0), Bone(x), Bone(-x) } };
        var iqm = new IqmData
        {
            Joints = new[]
            {
                new IqmJoint("master", -1, default, Quaternion.Identity, Vector3.One),
                new IqmJoint("leg_L", 0, default, Quaternion.Identity, Vector3.One),
                new IqmJoint("leg_R", 0, default, Quaternion.Identity, Vector3.One)
            },
            Frames = new[] { Pose(1), Pose(-10), Pose(1), Pose(10) },
            Anims = new[] { new IqmAnim("idle", 0, 1, 10, true), new IqmAnim("run", 1, 3, 10, true) }
        };
        var anim = new PlayerAnimation(iqm, null, false);
        var e = new Entity { Flags = EntFlags.OnGround };
        anim.Pose(e, false, false, 0, 0);
        e.Velocity = new(320, 0, 0);
        var step = anim.Pose(e, false, false, 0.01f, 0.01f, moveBlend: 0.04f);
        Assert.Equal(2, step.Lower.Frame); // equal heights, different fore/aft positions

        float Excursion(float speed)
        {
            var track = new PlayerAnimation(iqm, null, false);
            var player = new PlayerSkeleton(new(), new IqmSkeletalModel(iqm), new());
            e.Velocity = new(speed, 0, 0);
            var (legs, upper) = track.Pose(e, false, false, 0, 0);
            player.FromAnimation(legs, upper, 0, false, track);
            return MathF.Abs(player.GetBoneAbs(2).Origin.X - 1);
        }
        Assert.Equal(11f, Excursion(320), 4);
        Assert.InRange(Excursion(72), 3f, 5f);
    }

    [Fact]
    public void ShotSpeedsUpTheHandsWithoutSpeedingUpTheHips()
    {
        var iqm = new IqmData
        {
            Joints = new[]
            {
                new IqmJoint("master", -1, default, Quaternion.Identity, Vector3.One),
                new IqmJoint("spine2", 0, default, Quaternion.Identity, Vector3.One),
                new IqmJoint("shoulder_R", 1, default, Quaternion.Identity, Vector3.One),
                new IqmJoint("upperarm_R", 2, default, Quaternion.Identity, Vector3.One),
                new IqmJoint("hand_R", 3, default, Quaternion.Identity, Vector3.One)
            },
            Frames = new[] { 0f, 10f }.Select(x => new IqmFrame
            {
                Bones = Enumerable.Repeat(new IqmBonePose(new Vector3(x, 0, 0), Quaternion.Identity, Vector3.One), 5).ToArray()
            }).ToArray(),
            Anims = new[] { new IqmAnim("run", 0, 1, 10, true), new IqmAnim("shoot", 1, 1, 2, false) }
        };
        PlayerSkeleton Sample(bool shoot)
        {
            var player = new PlayerSkeleton(new(), new IqmSkeletalModel(iqm), new() { BoneUpperBody = 2 });
            var animation = new PlayerAnimation(iqm, null, true);
            var e = new Entity { Flags = EntFlags.OnGround, Velocity = new(320, 0, 0) };
            animation.Pose(e, false, false, 0, 0);
            player.FromAnimation(new(0), new(0), 0, false, animation);
            if (shoot) e.UpperAction = (byte)A.Shoot;
            animation.Pose(e, false, false, 0.05f, 0.05f);
            // Give every joint the same step so only the response times differ.
            player.FromAnimation(new(1), new(1), 0, false, animation);
            return player;
        }
        var run = Sample(false);
        var firing = Sample(true);
        Assert.Equal(run.GetBoneRel(1).Origin, firing.GetBoneRel(1).Origin);
        Assert.True(firing.GetBoneRel(5).Origin.X > run.GetBoneRel(5).Origin.X);
        for (int i = 3; i <= 5; i++)
            Assert.True(firing.GetBoneRel(i).Origin.X > firing.GetBoneRel(i - 1).Origin.X);
    }

    [Fact]
    public void LandingAndLeanUseRealTimeAndClearForFrozenAndDeadPlayers()
    {
        static PlayerAnimation Land(int ticks)
        {
            var anim = Animation();
            var e = new Entity { Velocity = -Vector3.UnitZ * 550 };
            anim.Pose(e, false, false, 0.01f, 0);
            e.Flags = EntFlags.OnGround;
            e.Velocity = default;
            e.LeanAngles = new(350, 0, 0);
            for (int i = 0; i < ticks; ++i)
                anim.Pose(e, false, false, 0.06f / ticks, 1);
            return anim;
        }
        var a = Land(2);
        var b = Land(8);
        Assert.Equal(3f, a.Compression, 4);
        Assert.Equal(a.Compression, b.Compression, 4);
        Assert.Equal(a.Lean.X, b.Lean.X, 4);
        Assert.InRange(a.Lean.X, -8, -7);
        var e = new Entity { Flags = EntFlags.OnGround };
        a.Pose(e, false, true, 0.01f, 1);
        b.Pose(e, true, false, 0.01f, 1);
        Assert.Equal((0f, Vector3.Zero), (a.Compression, a.Lean));
        Assert.Equal((0f, Vector3.Zero), (b.Compression, b.Lean));
        var c = Land(4);
        e.Flags = 0;
        e.Velocity = -Vector3.UnitZ * 45;
        c.Pose(e, false, false, 0.01f, 1);
        e.Flags = EntFlags.OnGround;
        c.Pose(e, false, false, 0.01f, 1);
        Assert.Equal(0, c.Compression); // a tiny hop must not lock in previous compression
        c.Pose(e, false, false, 1f, 2);
        Assert.Equal((0f, Vector3.Zero), (c.Compression, c.Lean));
    }

    [Fact]
    public void HalfTurnAndOppositeQuaternionSignsDoNotCollapseAJoint()
    {
        static IqmFrame Pose(Quaternion q) => new() { Bones = new[] { new IqmBonePose(default, q, Vector3.One) } };
        var turn = new Quaternion(0, 0, 1, 0);
        var model = new IqmSkeletalModel(new IqmData
        {
            Joints = new[] { new IqmJoint("root", -1, default, Quaternion.Identity, Vector3.One) },
            Frames = new[] { Pose(Quaternion.Identity), Pose(-Quaternion.Identity), Pose(turn), Pose(-turn) }
        });
        var mgr = new SkeletonManager();
        var s = mgr.Create(model);
        mgr.Build(s, new SkeletonAnim(0, 1, 2, 3, 0.25f, 0.25f, 0.25f), model, 0, 1, 1);
        BoneMatrix joint = mgr.GetBoneAbs(s, 1);
        Assert.Equal(1f, Vector3.Dot(Vector3.Cross(joint.Fwd, joint.Left), joint.Up), 5);
        Assert.Equal(1f, MathF.Abs(joint.Fwd.Y), 5);
    }

    [Fact]
    public void StockArmsCarryTheGunThroughAimChangesAndReleaseItForGestures()
    {
        string dir = Path.Combine(TestPaths.CorePk3Dir, "models", "player");
        if (!Directory.Exists(dir)) return;
        var infos = Directory.GetFiles(dir, "*.iqm_0.txt");
        Assert.NotEmpty(infos);
        foreach (string info in infos)
        {
            string path = info[..^6];
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var groups = FrameGroups.Parse(File.ReadAllText(path + ".framegroups"));
            var model = new IqmSkeletalModel(iqm);
            var mgr = new SkeletonManager();
            int bind = mgr.Create(model);
            var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(info)), mgr, bind);
            var sk = new PlayerSkeleton(mgr, model, cfg);
            var anim = new PlayerAnimation(iqm, groups, true);
            int wrist = mgr.FindBone(bind, "hand_L"), elbow = mgr.FindBone(bind, "forearm_L");
            int arm = mgr.FindBone(bind, "upperarm_L");
            Vector3 Grip()
            {
                var tag = sk.GetBoneAbs(cfg.BoneWeapon);
                return tag.ToRigid().InverseOrthonormal().Transform(sk.GetBoneAbs(wrist).Origin) / tag.Up.Length();
            }

            var e = new Entity { Flags = EntFlags.OnGround };
            var idle = new SkeletonAnim(groups[7].FirstFrame);
            sk.FromLayers(idle, idle, 0, false);
            Vector3 grip = Grip();
            const float dt = 1f / 60;
            for (int i = 0; i < 120; i++)
            {
                e.Velocity = i switch
                {
                    0 => default, < 45 => new(320, 0, 0), < 49 => new(0, -320, 0),
                    < 53 => new(-320, 0, 0), < 86 => new(0, 320, 0), _ => new(320, 0, 0)
                };
                e.Flags = i is >= 78 and < 104 ? 0 : EntFlags.OnGround;
                e.UpperAction = i is >= 25 and < 56 ? (byte)A.Shoot : (byte)0;
                e.AnimActionTime = 25 * dt;
                var (lo, hi) = anim.Pose(e, false, false, dt, i * dt);
                sk.FromAnimation(lo, hi, 0, false, anim);
                var flat = sk.GetBoneAbs(cfg.BoneWeapon).ToRigid();
                var socket = sk.GetBoneRel(cfg.BoneWeapon);
                var length = Vector3.Distance(sk.GetBoneAbs(arm).Origin, sk.GetBoneAbs(elbow).Origin);
                float pitch = i % 2 == 0 ? 70 : -70;
                sk.FromAnimation(lo, hi, pitch, false, anim);
                var raised = sk.GetBoneAbs(cfg.BoneWeapon).ToRigid();
                var expected = Vector3.Transform(flat.Fwd, Quaternion.CreateFromAxisAngle(Vector3.UnitY, pitch * MathF.PI / 180));
                Assert.True(Vector3.Distance(expected, raised.Fwd) < 0.002f, $"{path} aim {i}");
                Assert.Equal(socket.Fwd, sk.GetBoneRel(cfg.BoneWeapon).Fwd);
                float raisedLength = Vector3.Distance(sk.GetBoneAbs(arm).Origin, sk.GetBoneAbs(elbow).Origin);
                Assert.True(MathF.Abs(raisedLength - length) < 0.001f, $"{path} upper arm {i}");
                float gap = Vector3.Distance(grip, Grip());
                Assert.True(gap < 0.35f, $"{path} frame {i} support drift {gap}");
            }

            e.Velocity = default;
            e.UpperAction = (byte)A.Taunt;
            e.AnimActionTime = 2;
            var gesture = anim.Pose(e, false, false, 0.5f, 2.5f, blendTime: 0, procedural: false);
            sk.FromAnimation(gesture.Lower, gesture.Upper, 0, false, anim);
            Vector3 released = sk.GetBoneAbs(wrist).Origin;
            sk.FromLayers(gesture.Lower, gesture.Upper, 0, false);
            Assert.True(Vector3.Distance(released, sk.GetBoneAbs(wrist).Origin) < 0.002f, path);
        }
    }

    [Fact]
    public void BackwardDiagonalSwingKeepsKneesAwayFromFullFold()
    {
        string path = Path.Combine(TestPaths.CorePk3Dir, "models", "player", "erebus.iqm");
        if (!File.Exists(path)) return;
        var iqm = IqmReader.Read(File.ReadAllBytes(path));
        var groups = FrameGroups.Parse(File.ReadAllText(path + ".framegroups"));
        var model = new IqmSkeletalModel(iqm);
        var mgr = new SkeletonManager();
        int bind = mgr.Create(model);
        var cfg = PlayerSkeletonConfig.FromModelInfo(
            ModelInfoParser.Parse(File.ReadAllText(path + "_0.txt")), mgr, bind);
        var player = new PlayerSkeleton(mgr, model, cfg);
        var anim = new PlayerAnimation(iqm, groups, true);
        var e = new Entity { Flags = EntFlags.OnGround, Velocity = new(-230, 230, 0) };
        int hip = mgr.FindBone(bind, "upperleg_L"), knee = mgr.FindBone(bind, "lowerleg_L");
        int foot = mgr.FindBone(bind, "foot_L");
        Vector3 last = default;
        const float dt = 1f / 60f;
        for (int i = 0; i < 120; i++)
        {
            var (lo, hi) = anim.Pose(e, false, false, dt, i * dt);
            player.FromAnimation(lo, hi, 0, false, anim);
            Vector3 point = player.GetBoneAbs(knee).Origin;
            if (i > 0) Assert.True(Vector3.Distance(last, point) < 7f, $"knee step at {i}");
            float span = Vector3.Distance(player.GetBoneAbs(hip).Origin, player.GetBoneAbs(foot).Origin);
            Assert.True(span > 14f, $"ankle folded into hip at {i}");
            last = point;
        }
    }

    [Fact]
    public void StockLegsStayConnectedAndLeanDoesNotMoveTheFeet()
    {
        string dir = Path.Combine(TestPaths.CorePk3Dir, "models", "player");
        if (!Directory.Exists(dir)) return;
        var infos = Directory.GetFiles(dir, "*.iqm_0.txt");
        Assert.NotEmpty(infos);
        foreach (string info in infos)
        {
            string path = info[..^6];
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var groups = FrameGroups.Parse(File.ReadAllText(path + ".framegroups"));
            var model = new IqmSkeletalModel(iqm);
            var mgr = new SkeletonManager();
            int bind = mgr.Create(model);
            for (int i = 0; i < model.BoneCount; i++)
                mgr.SetBone(bind, i + 1, model.BindRelative(i));
            var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(info)), mgr, bind);
            var sk = new PlayerSkeleton(mgr, model, cfg);
            int Find(string name) => mgr.FindBone(bind, name);
            int head = Find("head");
            int pelvis = Find("spine1");
            foreach (string side in new[] { "_L", "_R" })
            {
                int shin = Find("lowerleg" + side), foot = Find("foot" + side);
                BoneMatrix rest = mgr.GetBoneAbs(bind, shin);
                Vector3 ankle = mgr.GetBoneAbs(bind, foot).Origin;
                Vector3 tip = rest.InverseOrthonormal().Transform(ankle) / rest.Up.LengthSquared();
                for (int i = 0; i < 20; i++)
                {
                    int a = groups[13].FirstFrame + i, b = groups[15].FirstFrame + i;
                    var legs = new SkeletonAnim(a, a + 1, b, b + 1, 0.25f, 0.25f, 0.25f);
                    var upper = new SkeletonAnim(groups[11].FirstFrame);
                    sk.FromLayers(legs, upper, -40, false);
                    Vector3 target = sk.GetBoneAbs(foot).Origin;
                    Vector3 hips = sk.GetBoneAbs(pelvis).Origin;
                    Vector3 headBefore = sk.GetBoneAbs(head).Origin;
                    sk.FromLayers(legs, upper, -40, false, new(0, 0, 8), 2f);
                    Assert.Equal(target, sk.GetBoneAbs(foot).Origin);
                    Assert.Equal(hips.Z - 2, sk.GetBoneAbs(pelvis).Origin.Z, 3);
                    Assert.True(MathF.Abs(headBefore.Y - sk.GetBoneAbs(head).Origin.Y) > 0.5f);
                    float error = Vector3.Distance(sk.GetBoneAbs(shin).Transform(tip), target);
                    Assert.True(error < 0.005f, $"{path} {side} frame {i} ankle gap {error}");
                }
            }
        }
    }
}
