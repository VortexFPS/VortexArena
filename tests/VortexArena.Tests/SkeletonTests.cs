using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Common.Framework;
using A = VortexArena.Common.Gameplay.AnimDecide.AnimUpperAction;
using VortexArena.Formats.Vfs;
using VortexArena.Common.Math;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Tests the skeletal CPU-manipulation builtins (<see cref="SkeletonManager"/> = the QC <c>skel_*</c>) and the
/// player upper/lower-body split + view-pitch aim port (<see cref="PlayerSkeleton"/>, from
/// <c>player_skeleton.qc</c>) — REMAINING-WORK §6 "Skeletal skel_* CPU manipulation". A synthetic 3-bone chain
/// exercises every primitive deterministically; a shipped IQM is a smoke test of the <see cref="IqmSkeletalModel"/>
/// adapter.
/// </summary>
public class SkeletonTests
{
    private static readonly string DataDir = TestPaths.Data;

    /// <summary>A 3-bone chain root(0) → spine(1) → head(2), each 16u up its parent, plus two frames that
    /// shift the spine (+x) / head (+y) so the upper/lower split is observable.</summary>
    private sealed class ChainModel : ISkeletalModel
    {
        public int BoneCount => 3;
        public string BoneName(int b) => b switch { 0 => "root", 1 => "spine", 2 => "head", _ => "" };
        public int BoneParent(int b) => b - 1;          // root -1, spine 0, head 1
        public BoneMatrix BindRelative(int b) => Trans(0, 0, b == 0 ? 0 : 16);
        public int FrameCount => 3;
        public BoneMatrix FrameRelative(int frame, int b) => (frame, b) switch
        {
            (1, 1) => Trans(10, 0, 16),  // frame 1: spine shifted +x
            (2, 2) => Trans(0, 5, 16),   // frame 2: head shifted +y
            _ => BindRelative(b),
        };
        private static BoneMatrix Trans(float x, float y, float z)
            => BoneMatrix.FromTRS(new Vector3(x, y, z), Quaternion.Identity, Vector3.One);
    }

    [Fact]
    public void Skel_Create_Query_Hierarchy()
    {
        var mgr = new SkeletonManager();
        int s = mgr.Create(new ChainModel());
        Assert.True(s >= 1);
        Assert.Equal(3, mgr.GetNumBones(s));
        Assert.Equal("spine", mgr.GetBoneName(s, 2));
        Assert.Equal(2, mgr.GetBoneParent(s, 3));     // head's parent is spine (1-based 2)
        Assert.Equal(0, mgr.GetBoneParent(s, 1));     // root has no parent (0)
        Assert.Equal(3, mgr.FindBone(s, "head"));
        Assert.Equal(0, mgr.FindBone(s, "nope"));

        Assert.Equal(0, mgr.Create(null));            // non-skeletal model -> 0
        mgr.Delete(s);
        Assert.Equal(0, mgr.GetNumBones(s));          // deleted
    }

    [Fact]
    public void Skel_Build_PosesBonesAndComposesAbs()
    {
        var mgr = new SkeletonManager();
        var model = new ChainModel();
        int s = mgr.Create(model);

        // build frame 0 (== bind) fully (lerp 0 -> weight on frame1 only)
        mgr.Build(s, new SkeletonAnim(frame: 0), model, retainfrac: 0f, firstbone: 1, lastbone: 3);

        // relative transforms == bind translations
        AssertVec(new Vector3(0, 0, 16), mgr.GetBoneRel(s, 2).Origin);
        // head absolute = root∘spine∘head origins stacked: (0,0,0)+(0,0,16)+(0,0,16) = (0,0,32)
        AssertVec(new Vector3(0, 0, 32), mgr.GetBoneAbs(s, 3).Origin, 1e-3f);

        // retainfrac 1.0 keeps the old pose (no change); 0.5 blends halfway
        BoneMatrix before = mgr.GetBoneRel(s, 2);
        mgr.Build(s, new SkeletonAnim(frame: 1), model, retainfrac: 1f, firstbone: 1, lastbone: 3);
        AssertVec(before.Origin, mgr.GetBoneRel(s, 2).Origin, 1e-4f);          // retain=1 -> unchanged

        mgr.Build(s, new SkeletonAnim(frame: 1), model, retainfrac: 0.5f, firstbone: 1, lastbone: 3);
        AssertVec(new Vector3(5, 0, 16), mgr.GetBoneRel(s, 2).Origin, 1e-3f);  // halfway to (10,0,16)
    }

    [Fact]
    public void Skel_Set_Mul_Copy_Bones()
    {
        var mgr = new SkeletonManager();
        var model = new ChainModel();
        int s = mgr.Create(model);

        // set bone 2 to a known matrix
        mgr.SetBone(s, 2, BoneMatrix.FromTRS(new Vector3(1, 2, 3), Quaternion.Identity, Vector3.One));
        AssertVec(new Vector3(1, 2, 3), mgr.GetBoneRel(s, 2).Origin);

        // mul by a translation-only matrix: relative = mulMatrix ∘ relative -> origin = mul.Transform(rel.origin)
        mgr.MulBone(s, 2, BoneMatrix.FromTRS(new Vector3(0, 0, 10), Quaternion.Identity, Vector3.One));
        AssertVec(new Vector3(1, 2, 13), mgr.GetBoneRel(s, 2).Origin, 1e-4f);

        // copy bone 2 into a second skeleton
        int s2 = mgr.Create(model);
        mgr.CopyBones(s2, s, 1, 3);
        AssertVec(new Vector3(1, 2, 13), mgr.GetBoneRel(s2, 2).Origin, 1e-4f);
    }

    [Fact]
    public void PlayerSkeleton_UpperLowerSplit_RoutesFramesByBoneType()
    {
        var mgr = new SkeletonManager();
        var model = new ChainModel();
        var cfg = new PlayerSkeletonConfig { BoneUpperBody = 3 }; // head is the split bone -> head=UPPER, root+spine=LOWER
        var ps = new PlayerSkeleton(mgr, model, cfg);

        // upper body shows frames 1+3, lower shows frames 2+4. Choose lerps so upper fully uses frame3 (index 2)
        // and lower fully uses frame2 (index 1):  saveLerp=0.5, saveLerp3=0.5, saveLerp4=0.
        var anim = new SkeletonAnim(frame: 0, frame2: 1, frame3: 2, frame4: 0, lerp: 0.5f, lerp3: 0.5f, lerp4: 0f);
        ps.FromFrames(anim, viewPitch: 0f, isDead: true); // isDead skips the aim bones

        // spine (LOWER, bone 2) took frame 2 == model frame index 1 (spine shifted +x)
        AssertVec(new Vector3(10, 0, 16), ps.GetBoneRel(2).Origin, 1e-3f);
        // head (UPPER, bone 3) took frame 3 == model frame index 2 (head shifted +y)
        AssertVec(new Vector3(0, 5, 16), ps.GetBoneRel(3).Origin, 1e-3f);
    }

    [Fact]
    public void PlayerSkeleton_AimBone_BendsByViewPitch()
    {
        var mgr = new SkeletonManager();
        var model = new ChainModel();
        var cfg = new PlayerSkeletonConfig { BoneUpperBody = 3 };
        cfg.AimBones.Add((bone: 3, weight: 1.0f)); // the head aims fully by the view pitch
        var ps = new PlayerSkeleton(mgr, model, cfg);

        // identity-rotation frames -> head's absolute forward is +X before aiming.
        var anim = new SkeletonAnim(frame: 0, frame2: 0, frame3: 0, frame4: 0, lerp: 0.5f, lerp3: 0.5f, lerp4: 0f);

        ps.FromFrames(anim, viewPitch: 0f, isDead: false);
        AssertVec(new Vector3(1, 0, 0), Vector3.Normalize(ps.GetBoneAbs(3).Fwd), 1e-3f); // pitch 0 -> still +X

        ps.FromFrames(anim, viewPitch: 30f, isDead: false);
        Vector3 fwd = Vector3.Normalize(ps.GetBoneAbs(3).Fwd);
        // looking down 30°: the head forward tilts down by 30° (forward.z = -sin30 = -0.5)
        Assert.True(fwd.Z < -0.4f && fwd.Z > -0.6f, $"expected forward.z ≈ -0.5 (pitch 30 down), got {fwd}");
        Assert.True(fwd.X > 0.8f, $"expected forward still mostly +X, got {fwd}");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-65f)]
    public void AimBones_StayRigidWhileFarApartPosesBlend(float pitch)
    {
        string dir = Path.Combine(TestPaths.CorePk3Dir, "models", "player");
        if (!Directory.Exists(dir)) return;
        foreach (string info in Directory.GetFiles(dir, "*.iqm_0.txt"))
        {
            string path = info[..^6];
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var model = new IqmSkeletalModel(iqm);
            var mgr = new SkeletonManager();
            var cfg = PlayerSkeletonConfig.FromModelInfo(
                ModelInfoParser.Parse(File.ReadAllText(info)), mgr, mgr.Create(model));
            var skeleton = new PlayerSkeleton(mgr, model, cfg);
            int step = System.Math.Max(1, model.FrameCount / 24);
            for (int from = 0; from < model.FrameCount; from += step)
                for (int to = from + step; to < model.FrameCount; to += step)
                {
                    var anim = new SkeletonAnim(from, to, lerp: 0.5f);
                    skeleton.FromLayers(anim, anim, pitch, false);
                    foreach ((int bone, _) in cfg.AimBones)
                        AssertRigid(skeleton.GetBoneRel(bone), $"{Path.GetFileName(path)} {from}/{to} bone {bone}");
                }
        }
    }

    [Fact]
    public void BoneMatrix_ToRigid_MatchesTheAngleRoundTripAndSurvivesFlatAxes()
    {
        var random = new System.Random(7);
        Vector3 Next() => new(random.NextSingle() * 2f - 1f, random.NextSingle() * 2f - 1f, random.NextSingle() * 2f - 1f);
        for (int i = 0; i < 500; i++)
        {
            var skewed = new BoneMatrix(Vector3.Normalize(Next()), Next(), Vector3.Normalize(Next()), new Vector3(1, 2, 3));
            BoneMatrix rigid = skewed.ToRigid();
            AssertRigid(rigid, $"sample {i}");
            Assert.Equal(skewed.Origin, rigid.Origin);
            QMath.AngleVectors(skewed.ToAngles(), out Vector3 forward, out Vector3 right, out Vector3 up);
            AssertVec(forward, rigid.Fwd, 2e-3f);
            AssertVec(-right, rigid.Left, 2e-3f);
            AssertVec(up, rigid.Up, 2e-3f);
        }
        // Up along forward leaves the roll to left, then to chance.
        AssertRigid(new BoneMatrix(Vector3.UnitX, Vector3.UnitY, Vector3.UnitX, default).ToRigid(), "flat up");
        AssertVec(Vector3.UnitY, new BoneMatrix(Vector3.UnitX, Vector3.UnitY, Vector3.UnitX, default).ToRigid().Left, 1e-6f);
        AssertRigid(new BoneMatrix(Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, default).ToRigid(), "all one axis");
    }

    private static void AssertRigid(in BoneMatrix m, string what)
    {
        Assert.True(System.MathF.Abs(m.Fwd.Length() - 1f) < 1e-5f && System.MathF.Abs(m.Left.Length() - 1f) < 1e-5f
            && System.MathF.Abs(m.Up.Length() - 1f) < 1e-5f, $"{what}: axes are not unit length: {m.Fwd} {m.Left} {m.Up}");
        Assert.True(System.MathF.Abs(Vector3.Dot(m.Fwd, m.Left)) < 1e-5f && System.MathF.Abs(Vector3.Dot(m.Fwd, m.Up)) < 1e-5f
            && System.MathF.Abs(Vector3.Dot(m.Left, m.Up)) < 1e-5f, $"{what}: axes are not square: {m.Fwd} {m.Left} {m.Up}");
        Assert.True(Vector3.Dot(Vector3.Cross(m.Fwd, m.Left), m.Up) > 0.999f, $"{what}: mirrored");
    }

    [Fact]
    public void Iqm_RealModel_Builds_A_Skeleton()
    {
        if (!Directory.Exists(DataDir)) return;
        using var vfs = new VirtualFileSystem();
        if (!vfs.MountContentRoot(DataDir)) return;
        // Use a fixed shipped IQM. Some weapon files named *.iqm actually contain DarkPlaces models,
        // and filesystem enumeration can put one of them ahead of any player model.
        const string modelPath = "models/player/erebus.iqm";
        var skeletal = IqmReader.Read(vfs.ReadBytes(modelPath));
        Assert.True(skeletal.Joints.Length >= 2);

        var model = new IqmSkeletalModel(skeletal);
        var mgr = new SkeletonManager();
        int s = mgr.Create(model);
        Assert.True(s >= 1);
        Assert.Equal(skeletal.Joints.Length, mgr.GetNumBones(s));

        mgr.Build(s, new SkeletonAnim(frame: 0), model, retainfrac: 0f, firstbone: 1, lastbone: 100000);

        // every bone's absolute transform is finite and its parent index is < its own (IQM ordering).
        for (int b = 1; b <= mgr.GetNumBones(s); b++)
        {
            Vector3 o = mgr.GetBoneAbs(s, b).Origin;
            Assert.False(float.IsNaN(o.X) || float.IsNaN(o.Y) || float.IsNaN(o.Z), $"bone {b} abs is NaN");
            Assert.True(mgr.GetBoneParent(s, b) < b, $"bone {b} parent must precede it");
        }
    }

    [Fact]
    public void PlayerDeaths_MatchBothAuthoredClipsAcrossStockSkeletons()
    {
        string dir = Path.Combine(TestPaths.CorePk3Dir, "models", "player");
        if (!Directory.Exists(dir)) return;
        foreach (string info in Directory.GetFiles(dir, "*.iqm_0.txt"))
        {
            string path = info[..^6];
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var groups = FrameGroups.Parse(File.ReadAllText(path + ".framegroups"));
            var model = new IqmSkeletalModel(iqm);
            var mgr = new SkeletonManager();
            int reference = mgr.Create(model);
            var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(info)), mgr, reference);
            var skeleton = new PlayerSkeleton(mgr, model, cfg);
            var animation = new PlayerAnimation(iqm, groups, cfg.BoneUpperBody > 0);
            foreach (A action in new[] { A.Die1, A.Die2 })
            {
                var e = new Entity { UpperAction = (byte)action, AnimActionTime = 10f };
                FrameGroup clip = groups[action == A.Die1 ? 0 : 1];
                foreach (float time in new[] { 0f, 0.25f, 8f })
                {
                    // Include a late first snapshot, a held end frame and a nonzero aim pitch.
                    var pose = animation.Pose(e, true, false, 0.01f, 10f + time, blendTime: 0f);
                    var (a, b, t) = LocomotionBlend.SampleClip(clip, time);
                    Assert.Equal((a, b, a, b), (pose.Lower.Frame, pose.Lower.Frame2, pose.Upper.Frame, pose.Upper.Frame2));
                    skeleton.FromLayers(pose.Lower, pose.Upper, 65f, true);
                    mgr.Build(reference, new SkeletonAnim(a, b, lerp: t), model, 0f, 1, model.BoneCount);
                    for (int bone = 1; bone <= model.BoneCount; ++bone)
                    {
                        BoneMatrix expected = mgr.GetBoneAbs(reference, bone);
                        AssertVec(expected.Origin, skeleton.GetBoneAbs(bone).Origin, 0.01f);
                        AssertVec(expected.Fwd, skeleton.GetBoneAbs(bone).Fwd, 0.001f);
                    }
                }
            }
        }
    }

    [Fact]
    public void PlayerActions_UseModelDurationAndSplitOnlyWithActiveLegs()
    {
        var iqm = new IqmData { Anims = new[]
        {
            new IqmAnim("dieone", 0, 10, 10, false),
            new IqmAnim("dietwo", 10, 10, 10, false),
            new IqmAnim("idle", 20, 10, 10, true),
            new IqmAnim("run", 30, 10, 10, true),
            new IqmAnim("shoot", 40, 3, 3, false),
        }};
        var animation = new PlayerAnimation(iqm, null, true);
        var e = new Entity { Flags = EntFlags.OnGround, UpperAction = (byte)A.Shoot, AnimActionTime = 1f };
        var shot = animation.Pose(e, false, false, 0f, 1.5f);
        Assert.Equal((41, 41), (shot.Lower.Frame, shot.Upper.Frame));
        e.Velocity = Vector3.UnitX * 300f;
        var runShot = animation.Pose(e, false, false, 0.1f, 1.6f);
        Assert.Equal((30, 41), (runShot.Lower.Frame, runShot.Upper.Frame));
        Assert.Equal(41, runShot.Lower.Frame3); // previous full-body shot blends into running legs
        var transition = animation.Pose(e, false, false, 0.025f, 1.625f);
        Assert.Equal(0.5f, transition.Lower.Lerp3 + transition.Lower.Lerp4, 4);
        var run = animation.Pose(e, false, false, 0.125f, 2.1f);
        Assert.Equal((31, 31), (run.Lower.Frame, run.Upper.Frame));
        Assert.Equal(run.Lower.Lerp, run.Upper.Lerp);
        e.UpperAction = (byte)A.Die2;
        var death = animation.Pose(e, true, false, 0.1f, 1.5f);
        Assert.Equal((15, 15), (death.Lower.Frame, death.Upper.Frame));
        e.UpperAction = 0;
        var respawn = animation.Pose(e, false, false, 0.1f, 3f);
        Assert.Equal((30, 30), (respawn.Lower.Frame, respawn.Upper.Frame));
    }

    private static void AssertVec(Vector3 expected, Vector3 actual, float tol = 1e-4f)
        => Assert.True((expected - actual).Length() <= tol, $"expected {expected}, got {actual} (tol {tol})");
}
