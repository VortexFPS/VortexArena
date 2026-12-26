using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Md3;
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
            // Any joint may do the pull: some weapons need no more than the last two to reach their trigger.
            int indexMiddle = Array.FindIndex(iqm.Joints, j => j.Parent == index - 1) + 1;
            int[] trigger = [index, indexMiddle, Array.FindIndex(iqm.Joints, j => j.Parent == indexMiddle - 1) + 1];
            foreach (var weapon in weapons)
            {
                var sk = new PlayerSkeleton(mgr, model, cfg);
                var anim = new PlayerAnimation(iqm, groups, true);
                var e = new Entity { ActiveWeaponId = weapon.RegistryId };
                Vector3 front = default, rear = default;
                Vector3[] ready = [];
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
                        ready = [.. trigger.Select(b => sk.GetBoneRel(b).Left)];
                    }
                    triggerDrift = MathF.Max(triggerDrift, Vector3.Distance(rear, Relative(sk, right)));
                    supportDrift = MathF.Max(supportDrift, Vector3.Distance(front, Relative(sk, left)));
                    if (i is >= 21 and < 48)
                        pull = MathF.Max(pull, trigger.Select((b, n) => Vector3.Distance(ready[n], sk.GetBoneRel(b).Left)).Max());
                }
                string label = $"{path} {weapon.WorldModel}";
                Assert.True(triggerDrift < 0.005f, $"{label} firing wrist drift {triggerDrift}");
                Assert.True(supportDrift < 0.35f, $"{label} support wrist drift {supportDrift}");
                Assert.True(weapon.NetName == "tuba" ? pull < 0.001f : pull > 0.04f, $"{label} trigger movement {pull}");
                sk.Free();
            }
        }
    }

    // The rig of the Player Forge, and every stock player with five fingers. Gak's three digits are curled by rule.
    public static TheoryData<string> FiveFingers => new("forge/rig", "models/player/erebus", "models/player/megaerebus",
        "models/player/ignis", "models/player/ignismasked", "models/player/nyx", "models/player/pyria",
        "models/player/seraphina", "models/player/seraphinamasked", "models/player/umbra");

    [Theory, MemberData(nameof(FiveFingers))]
    public void BothHandsCloseOnEveryWeapon(string name)
    {
        string path = Path.Combine(TestPaths.CorePk3Dir, name + ".iqm");
        if (!File.Exists(path)) return;
        // The Forge rig has the animation groups and bone notes of Erebus.
        string notes = name.StartsWith("forge", StringComparison.Ordinal) ? Path.Combine(Models, "erebus.iqm") : path;
        var iqm = IqmReader.Read(File.ReadAllBytes(path));
        var groups = FrameGroups.Parse(File.ReadAllText(notes + ".framegroups"));
        var model = new IqmSkeletalModel(iqm);
        var mgr = new SkeletonManager();
        int bind = mgr.Create(model);
        var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(notes + "_0.txt")), mgr, bind);
        foreach (var weapon in Weapons.All.Where(w => !string.IsNullOrEmpty(w.WorldModel)))
        {
            string mesh = Path.Combine(TestPaths.CorePk3Dir, "models", "weapons", weapon.WorldModel!);
            if (!File.Exists(mesh)) continue;
            var gun = Array.ConvertAll(Triangles(File.ReadAllBytes(mesh)), v => v * PlayerAnimation.HeldWeaponScale); // as they are carried
            var sk = new PlayerSkeleton(mgr, model, cfg);
            var anim = new PlayerAnimation(iqm, groups, true);
            var e = new Entity { ActiveWeaponId = weapon.RegistryId, Flags = EntFlags.OnGround };
            var (lo, hi) = anim.Pose(e, false, false, Dt, 0);
            sk.FromAnimation(lo, hi, 0, false, anim);
            foreach (string side in (string[])["hand_R", "hand_L"])
            {
                string label = $"{name} {weapon.WorldModel} {side}";
                int hand = mgr.FindBone(bind, side), count = 0;
                int[] fingers = [.. Enumerable.Range(1, iqm.Joints.Length).Where(b => iqm.Joints[b - 1].Parent == hand - 1
                    && iqm.Joints[b - 1].Name.StartsWith("Bone", StringComparison.Ordinal))];
                Assert.Equal(5, fingers.Length);
                var across = Vector3.Normalize(sk.GetBoneAbs(fingers[0]).Origin - sk.GetBoneAbs(fingers[3]).Origin);
                float last = float.MaxValue;
                foreach (int bone in fingers)
                {
                    int middle = Array.FindIndex(iqm.Joints, j => j.Parent == bone - 1) + 1;
                    int tip = Array.FindIndex(iqm.Joints, j => j.Parent == middle - 1) + 1;
                    bool thumb = ++count == 5;
                    // The last joint of a digit lies half a finger above what the digit rests on. The hands of
                    // the other players differ in size from those the poses were fitted to; some have thumbs half as long.
                    float near = Distance(gun, Relative(sk, tip));
                    // A little finger can hang over the end of a handle as short as that of the HLAC or the hook.
                    float most = thumb ? name == "forge/rig" ? 0.8f : 1.8f : name is "forge/rig" or "models/player/erebus" ? 0.7f : 1.3f;
                    if (count == 4) most = 1.5f;
                    Assert.True(near < most, $"{label} digit {count} is {near} off the weapon");

                    Vector3 a = sk.GetBoneAbs(bone).Left, b = sk.GetBoneAbs(middle).Left, c = sk.GetBoneAbs(tip).Left;
                    float first = Angle(a, b), second = Angle(b, c);
                    Assert.True(first < 104 && second < 74, $"{label} digit {count} bends by {first} and {second}");
                    if (thumb) continue;
                    if (first > 8 && second > 8)
                        Assert.True(Vector3.Dot(Vector3.Cross(a, b), Vector3.Cross(b, c)) > 0, $"{label} digit {count} bends back");
                    float place = Vector3.Dot(sk.GetBoneAbs(tip).Origin, across);
                    Assert.True(place < last - 0.2f, $"{label} digit {count} crosses the one before");
                    last = place;
                }
            }
            sk.Free();
        }
    }

    [Fact]
    public void HoldingAndFiringAllocateNothing()
    {
        string path = Path.Combine(Models, "erebus.iqm");
        if (!File.Exists(path)) return;
        var iqm = IqmReader.Read(File.ReadAllBytes(path));
        var model = new IqmSkeletalModel(iqm);
        var mgr = new SkeletonManager();
        var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(path + "_0.txt")), mgr, mgr.Create(model));
        var sk = new PlayerSkeleton(mgr, model, cfg);
        var anim = new PlayerAnimation(iqm, FrameGroups.Parse(File.ReadAllText(path + ".framegroups")), true);
        int nex = Weapons.ByName("vortex")!.RegistryId, arc = Weapons.ByName("arc")!.RegistryId;
        var e = new Entity { Flags = EntFlags.OnGround };
        long least = long.MaxValue;
        for (int round = 0, frame = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 120; i++, frame++)
            {
                e.ActiveWeaponId = i < 60 ? nex : arc;
                e.UpperAction = i % 60 > 30 ? (byte)A.Shoot : (byte)0;
                var (lo, hi) = anim.Pose(e, false, false, Dt, frame * Dt);
                sk.FromAnimation(lo, hi, 0, false, anim);
            }
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.Equal(0, least);
    }

    private static float Angle(Vector3 a, Vector3 b) =>
        MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1, 1)) * 180 / MathF.PI;

    // Three points for every triangle. Some of the weapons named .md3 are IQM files.
    private static Vector3[] Triangles(byte[] file)
    {
        if (file[0] == 'I' && file[1] == 'D')
            return Md3Reader.Read(file).Surfaces.SelectMany(s => s.Triangles.Select(i => s.FrameVertices[0][i].Position)).ToArray();
        var iqm = IqmReader.Read(file);
        return iqm.Triangles.Select(i => iqm.Positions[i]).ToArray();
    }

    private static float Distance(Vector3[] triangles, Vector3 p)
    {
        float best = float.MaxValue;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            float d = Vector3.DistanceSquared(p, Closest(p, triangles[i], triangles[i + 1], triangles[i + 2]));
            if (d < best) best = d; // not true for the NaN of a triangle without an area
        }
        return MathF.Sqrt(best);
    }

    // Ericson, Real-Time Collision Detection, 5.1.5
    private static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a, bp = p - b, cp = p - c;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return a;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return b;
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return c;
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 >= d3 && d5 >= d6) return b + (c - b) * ((d4 - d3) / (d4 - d3 + d5 - d6));
        return a + (ab * vb + ac * vc) / (va + vb + vc);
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
