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
