using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using Xunit;
using A = VortexArena.Common.Gameplay.AnimDecide.AnimUpperAction;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class PlayerGripTests
{
    private static readonly string Models = Path.Combine(TestPaths.CorePk3Dir, "models", "player");
    private const float Dt = 1f / 60;

    public PlayerGripTests() => GameRegistries.Bootstrap();

    // Measure in the attached weapon's units, including the smaller scale on Gak.
    private static Vector3 Relative(PlayerSkeleton player, int bone)
    {
        var tag = player.GetBoneAbs(player.BoneWeapon);
        return tag.ToRigid().InverseOrthonormal().Transform(player.GetBoneAbs(bone).Origin) / tag.Up.Length();
    }

    [Fact]
    public void AllExteriorWeaponsStaySeatedThroughStrafesShotsAndJumps()
    {
        if (!Directory.Exists(Models)) return;
        var models = Directory.GetFiles(Models, "*.iqm_0.txt");
        var weapons = Weapons.All.Where(w => !string.IsNullOrEmpty(w.WorldModel)).ToArray();
        Assert.NotEmpty(models);
        Assert.NotEmpty(weapons);
        foreach (var info in models)
        {
            string path = info[..^6];
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var groups = FrameGroups.Parse(File.ReadAllText(path + ".framegroups"));
            var model = new IqmSkeletalModel(iqm);
            var mgr = new SkeletonManager();
            int bind = mgr.Create(model);
            var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(info)), mgr, bind);
            int left = mgr.FindBone(bind, "hand_L"), right = mgr.FindBone(bind, "hand_R");
            int index = Array.FindIndex(iqm.Joints, j => j.Parent == right - 1 && j.Name.StartsWith("Bone", StringComparison.Ordinal)) + 1;
            Assert.True(index > 0);
            foreach (var weapon in weapons)
            {
                var sk = new PlayerSkeleton(mgr, model, cfg);
                var anim = new PlayerAnimation(iqm, groups, true);
                var e = new Entity { ActiveWeaponId = weapon.RegistryId };
                Vector3 front = default, rear = default, ready = default;
                float pull = 0, supportDrift = 0, triggerDrift = 0;
                for (int i = 0; i < 96; i++)
                {
                    e.Velocity = i switch
                    {
                        < 6 => default, < 27 => new(320, 0, 0), < 52 => new(0, 320, 0),
                        < 74 => new(-320, 0, 0), _ => new(0, -320, 0)
                    };
                    e.Flags = i is >= 61 and < 80 ? 0 : EntFlags.OnGround;
                    e.UpperAction = i is >= 21 and < 48 ? (byte)A.Shoot : (byte)0;
                    e.AnimActionTime = 21 * Dt;
                    var (lo, hi) = anim.Pose(e, false, false, Dt, i * Dt);
                    float pitch = i < 6 ? 0 : 65f * MathF.Sin((i - 6) * MathF.Tau / 90);
                    sk.FromAnimation(lo, hi, pitch, false, anim);
                    if (i == 0)
                    {
                        Assert.True(sk.DrivesWeaponSwitch, $"{path} missing grip for {weapon.WorldModel}");
                        front = Relative(sk, left);
                        rear = Relative(sk, right);
                        ready = sk.GetBoneRel(index).Left;
                    }
                    triggerDrift = MathF.Max(triggerDrift, Vector3.Distance(rear, Relative(sk, right)));
                    supportDrift = MathF.Max(supportDrift, Vector3.Distance(front, Relative(sk, left)));
                    if (i is >= 21 and < 48)
                        pull = MathF.Max(pull, Vector3.Distance(ready, sk.GetBoneRel(index).Left));
                }
                string label = $"{path} {weapon.WorldModel}";
                Assert.True(triggerDrift < 0.005f, $"{label} firing wrist drift {triggerDrift}");
                Assert.True(supportDrift < 0.35f, $"{label} support wrist drift {supportDrift}");
                Assert.True(weapon.NetName == "tuba" ? pull < 0.001f : pull > 0.04f, $"{label} trigger movement {pull}");
                sk.Free();
            }
        }
    }

    [Fact]
    public void DropAndRaiseFollowTheDisplayedGunAndRecoverFromMissingGrip()
    {
        if (!Directory.Exists(Models)) return;
        string path = Path.Combine(Models, "erebus.iqm");
        var iqm = IqmReader.Read(File.ReadAllBytes(path));
        var groups = FrameGroups.Parse(File.ReadAllText(path + ".framegroups"));
        var model = new IqmSkeletalModel(iqm);
        var mgr = new SkeletonManager();
        int bind = mgr.Create(model);
        var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(path + "_0.txt")), mgr, bind);
        var sk = new PlayerSkeleton(mgr, model, cfg);
        var anim = new PlayerAnimation(iqm, groups, true);
        int wrist = mgr.FindBone(bind, "hand_R");
        int shotgun = Weapons.ByName("shotgun")!.RegistryId, arc = Weapons.ByName("arc")!.RegistryId;
        var e = new Entity { Flags = EntFlags.OnGround, ActiveWeaponId = shotgun, SwitchingWeapon = arc };
        int frame = 0;
        void Advance(int count)
        {
            for (int i = 0; i < count; i++)
            {
                var (lo, hi) = anim.Pose(e, false, false, Dt, frame++ * Dt);
                sk.FromAnimation(lo, hi, 0, false, anim);
            }
        }

        Advance(1);
        var grip = Relative(sk, wrist);
        float rest = sk.GetBoneAbs(wrist).Origin.Z;
        e.WepPhase = 2;
        Advance(6);
        Assert.Equal(shotgun, e.DisplayWeaponId);
        Assert.True(sk.GetBoneAbs(wrist).Origin.Z < rest - 2);
        Assert.True(Vector3.Distance(grip, Relative(sk, wrist)) < 0.005f);
        e.WepPhase = 1;
        Advance(24);
        Assert.Equal(arc, e.DisplayWeaponId);
        Assert.True(Vector3.Distance(grip, Relative(sk, wrist)) > 1f);
        e.WepPhase = 0;
        e.ActiveWeaponId = int.MaxValue;
        Advance(1);
        Assert.False(sk.DrivesWeaponSwitch);
        e.ActiveWeaponId = shotgun;
        Advance(1);
        Assert.True(Vector3.Distance(grip, Relative(sk, wrist)) < 0.005f);
        iqm.Joints[29] = iqm.Joints[29] with { Name = "custom_attachment" };
        sk = new PlayerSkeleton(mgr, model, cfg);
        Advance(1);
        Assert.False(sk.DrivesWeaponSwitch);
    }

    [Fact]
    public void OnlyRigidSupportGlovesReceiveWeightsAndSharedMeshDataStaysIntact()
    {
        if (!Directory.Exists(Models)) return;
        foreach (string info in Directory.GetFiles(Models, "*.iqm_0.txt"))
        {
            string path = info[..^6];
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var original = iqm.BlendWeights!.ToArray();
            var indices = iqm.BlendIndexes!.ToArray();
            var (bones, weights) = PlayerFingerSkin.Resolve(iqm);
            if (Path.GetFileNameWithoutExtension(path) is not ("erebus" or "megaerebus" or "ignis" or "ignismasked"))
            {
                Assert.Same(iqm.BlendWeights, weights);
                Assert.Same(iqm.BlendIndexes, bones);
                continue;
            }
            Assert.Equal(original, iqm.BlendWeights);
            Assert.Equal(indices, iqm.BlendIndexes);
            Assert.NotNull(bones);
            Assert.NotNull(weights);
            var active = new HashSet<byte>();
            for (int i = 0; i < bones.Length; i += 4)
            {
                if (indices[i] != 27 || original[i] != 255) continue;
                Assert.Equal(255, weights[i] + weights[i + 1] + weights[i + 2] + weights[i + 3]);
                for (int j = i; j < i + 4; j++)
                    if (weights[j] != 0) active.Add(bones[j]);
            }
            for (byte finger = 29; finger <= 33; finger++)
                Assert.Contains(finger, active);
        }
    }
}
