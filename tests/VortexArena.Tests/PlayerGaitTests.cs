using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The procedural legs and body of a player, on the shipped models.</summary>
public class PlayerGaitTests
{
    private const float Deg = MathF.PI / 180f;

    private sealed class Rig
    {
        private readonly SkeletonManager _mgr = new();
        private readonly int _bind;
        public readonly PlayerSkeleton Skeleton;
        public readonly PlayerAnimation Animation;
        public readonly Entity Player = new() { Flags = EntFlags.OnGround };

        public Rig(string path)
        {
            var iqm = IqmReader.Read(File.ReadAllBytes(path));
            var model = new IqmSkeletalModel(iqm);
            _bind = _mgr.Create(model);
            var cfg = PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(path + "_0.txt")), _mgr, _bind);
            Skeleton = new PlayerSkeleton(_mgr, model, cfg);
            Animation = new PlayerAnimation(iqm, FrameGroups.Parse(File.ReadAllText(path + ".framegroups")), true);
        }

        public PlayerGait Gait => Animation.Gait!;

        public void Pose(float dt, float now, GroundProbe? ground, bool procedural = true, bool riding = false)
        {
            var (lower, upper) = Animation.Pose(Player, false, false, dt, now, procedural: procedural, ground: ground, riding: riding);
            Skeleton.FromAnimation(lower, upper, 0, false, Animation);
        }

        internal BoneMatrix Bone(string name) => Skeleton.GetBoneAbs(_mgr.FindBone(_bind, name));

        public Vector3 World(string name)
        {
            Vector3 p = Bone(name).Origin;
            var (s, c) = MathF.SinCos(Player.Angles.Y * Deg);
            return Player.Origin + new Vector3(p.X * c - p.Y * s, p.X * s + p.Y * c, p.Z);
        }
    }

    private static readonly string Folder = Path.Combine(TestPaths.CorePk3Dir, "models", "player");

    private static Rig? Load(string model)
    {
        string path = Path.Combine(Folder, model + ".iqm");
        return File.Exists(path) && File.Exists(path + "_0.txt") ? new Rig(path) : null;
    }

    private static bool Flat(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
    {
        (point, normal) = (new Vector3(from.X, from.Y, 0f) with { Z = 0f }, Vector3.UnitZ);
        return from.Z >= 0f && to.Z <= 0f;
    }

    // Calls each frame with the time after it.
    private static void Play(Rig rig, PlayerMotionScript script, Action<float> frame, float fps = 60f, bool procedural = true)
    {
        script.Advance(0f, rig.Player);
        rig.Pose(0f, 0f, script.Trace, procedural);
        for (float t = 1f / fps; !script.Finished; t += 1f / fps)
        {
            script.Advance(1f / fps, rig.Player);
            rig.Pose(1f / fps, t, script.Trace, procedural);
            frame(t);
        }
    }

    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void BootsOnTheGroundStayWhereTheyAre(string model)
    {
        foreach (string routine in new[] { "walk", "run", "directions", "turn" })
        {
            if (Load(model) is not { } rig) return;
            var last = new PlayerGait.Boot[2];
            int planted = 0;
            Play(rig, PlayerMotionScript.Named(routine), t =>
            {
                var boots = new[] { rig.Gait.LeftBoot, rig.Gait.RightBoot };
                for (int i = 0; i < 2; i++)
                {
                    // The first moments of a contact still take up what the swing left over.
                    if (boots[i].Planted && last[i].Planted && Vector3.Distance(boots[i].Position, last[i].Position) < 0.02f) planted++;
                    else if (boots[i].Planted && last[i].Planted)
                        Assert.True(Vector3.Distance(boots[i].Position, last[i].Position) < 2f, $"{model} {routine} {t:F2} slides");
                    last[i] = boots[i];
                }
            });
            Assert.True(planted > 100, $"{model} {routine}: only {planted} still frames");
        }
    }

    // The joints may not jump: no more change of speed in a frame than the movement itself asks for.
    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void NothingSnapsInAnyRoutine(string model)
    {
        foreach (string routine in PlayerMotionScript.Names.Where(n => !n.StartsWith("die"))) // PlayerRagdollTests has those
        {
            if (Load(model) is not { } rig) return;
            string[] bones = { "spine1", "spine4", "head", "bip01 r hand", "foot_L", "foot_R" };
            float[] most = { 9f, 9f, 9f, 9f, 16f, 16f }; // a landing at full speed is a change of 7 by itself
            var one = new Vector3[bones.Length];
            var two = new Vector3[bones.Length];
            int frames = 0;
            Play(rig, PlayerMotionScript.Named(routine), t =>
            {
                for (int i = 0; i < bones.Length; i++)
                {
                    Vector3 p = rig.World(bones[i]);
                    if (frames > 1)
                    {
                        float jerk = (p - 2f * one[i] + two[i]).Length();
                        Assert.True(jerk < most[i], $"{model} {routine} {t:F2} {bones[i]} {jerk:F1}");
                    }
                    (two[i], one[i]) = (one[i], p);
                }
                frames++;
            });
        }
    }

    [Fact]
    public void RunningStepsAlternateAndQuickenWithSpeed()
    {
        if (Load("erebus") is not { } rig) return;
        int[] Steps(float speed)
        {
            var script = new PlayerMotionScript("steady", new[] { new PlayerMotionScript.Step("go", 4f, Vector2.UnitX, speed) });
            var order = new List<int>();
            bool left = true, right = true;
            Play(rig, script, _ =>
            {
                if (rig.Gait.LeftBoot.Planted && !left) order.Add(0);
                if (rig.Gait.RightBoot.Planted && !right) order.Add(1);
                (left, right) = (rig.Gait.LeftBoot.Planted, rig.Gait.RightBoot.Planted);
            });
            return order.ToArray();
        }
        int[] walk = Steps(120f), run = Steps(360f);
        Assert.True(run.Length > walk.Length + 3, $"{walk.Length} steps walking, {run.Length} running");
        foreach (int[] steps in new[] { walk, run })
            for (int i = 1; i < steps.Length; i++)
                Assert.NotEqual(steps[i - 1], steps[i]);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("jump")]
    public void EachTouchdownIsReportedOnce(string routine)
    {
        if (Load("erebus") is not { } rig) return;
        var steps = new List<Footfall>();
        rig.Animation.Touchdown = steps.Add;
        int seen = 0, planted = 0;
        bool left = true, right = true;
        Play(rig, PlayerMotionScript.Named(routine), _ =>
        {
            if (rig.Gait.LeftBoot.Planted && !left) planted++;
            if (rig.Gait.RightBoot.Planted && !right) planted++;
            (left, right) = (rig.Gait.LeftBoot.Planted, rig.Gait.RightBoot.Planted);
            for (; seen < steps.Count; seen++)
            {
                Footfall s = steps[seen];
                Assert.InRange(s.Strength, 0.3f, 1.35f);
                Assert.True(s.Normal.Z > 0.5f);
                var away = new Vector2(s.Position.X - rig.Player.Origin.X, s.Position.Y - rig.Player.Origin.Y);
                Assert.True(away.Length() < 70f, $"a step {away.Length()} units from the player");
            }
        });
        Assert.True(steps.Count > 4, $"{steps.Count} steps");
        Assert.InRange(steps.Count, planted, planted + 4);
        Assert.Contains(steps, s => s.Left);
        Assert.Contains(steps, s => !s.Left);
    }

    [Fact]
    public void ARowOfHopsIsRunFromOneLegToTheOther()
    {
        if (Load("erebus") is not { } rig) return;
        var leads = new List<int>();
        bool was = false;
        float before = 0f;
        Play(rig, PlayerMotionScript.Named("hop"), _ =>
        {
            float fall = rig.Player.Velocity.Z;
            // Near the top of each arc the leading boot is the one in front.
            if (rig.Gait.Airborne && was && before > 0f && fall <= 0f)
            {
                var (s, c) = MathF.SinCos(rig.Player.Angles.Y * Deg);
                Vector3 d = rig.Gait.LeftBoot.Position - rig.Gait.RightBoot.Position;
                leads.Add(d.X * c + d.Y * s > 0f ? 0 : 1);
            }
            (was, before) = (rig.Gait.Airborne, fall);
        });
        Assert.True(leads.Count >= 4, $"{leads.Count} hops");
        for (int i = 1; i < leads.Count; i++)
            Assert.NotEqual(leads[i - 1], leads[i]);
    }

    [Fact]
    public void ATeleportBringsThePoseAlong()
    {
        if (Load("erebus") is not { } rig) return;
        var e = rig.Player;
        e.Origin = new(0, 0, 24);
        e.Velocity = new(320, 0, 0);
        float t = 0f;
        for (int i = 0; i < 60; i++, t += 1f / 60f)
        {
            e.Origin += e.Velocity / 60f;
            rig.Pose(1f / 60f, t, Flat);
        }
        Vector3 left = rig.Gait.LeftBoot.Position - e.Origin, right = rig.Gait.RightBoot.Position - e.Origin;
        e.Origin += new Vector3(3000, -900, 0);
        rig.Pose(1f / 60f, t, Flat);
        Assert.True(Vector3.Distance(left, rig.Gait.LeftBoot.Position - e.Origin) < 14f);
        Assert.True(Vector3.Distance(right, rig.Gait.RightBoot.Position - e.Origin) < 14f);
    }

    [Fact]
    public void BootsRideALiftWithThePlayer()
    {
        if (Load("erebus") is not { } rig) return;
        var e = rig.Player;
        e.Origin = new(0, 0, 24);
        for (int i = 0; i < 30; i++) rig.Pose(1f / 60f, i / 60f, Flat);
        float left = rig.Gait.LeftBoot.Position.Z - e.Origin.Z;
        for (int i = 0; i < 90; i++)
        {
            e.Origin += new Vector3(1f, 0, 3f);
            float floor = e.Origin.Z - 24f;
            bool Deck(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
            {
                (point, normal) = (new Vector3(from.X, from.Y, 0f) with { Z = floor }, Vector3.UnitZ);
                return true;
            }
            rig.Pose(1f / 60f, 0.5f + i / 60f, Deck, riding: true);
            Assert.True(rig.Gait.LeftBoot.Planted && rig.Gait.RightBoot.Planted, $"stepped at {i}");
            Assert.Equal(left, rig.Gait.LeftBoot.Position.Z - e.Origin.Z, 1);
        }
    }

    [Fact]
    public void ThePoseHardlyDependsOnTheFrameRate()
    {
        foreach (string routine in new[] { "run", "jump" })
        {
            var at = new List<Vector3[]>();
            foreach (float fps in new[] { 30f, 60f, 240f })
            {
                if (Load("erebus") is not { } rig) return;
                var seen = new List<Vector3>();
                int n = 0, each = (int)(fps / 30f);
                Play(rig, PlayerMotionScript.Named(routine), _ =>
                {
                    if (++n % each == 0) seen.Add(rig.World("head") - rig.Player.Origin);
                }, fps);
                at.Add(seen.ToArray());
            }
            foreach (int other in new[] { 0, 1 })
            {
                int count = Math.Min(at[other].Length, at[2].Length);
                float off = 0f;
                for (int i = 0; i < count; i++) off += Vector3.Distance(at[other][i], at[2][i]) / count;
                Assert.True(off < 1.2f, $"{routine}: the head is {off:F2} units off on average");
            }
        }
    }

    private static PlayerPosture Settled(PlayerPosture.Drive drive, float seconds = 3f, float dt = 1f / 60f)
    {
        var posture = new PlayerPosture();
        for (float t = 0f; t < seconds; t += dt) posture.Advance(drive, dt);
        return posture;
    }

    private static PlayerPosture.Drive Going(float speed, float push = 0f) =>
        new(new(speed, 0f), new(push, 0f), 0f, 1f, 1f, 0f, false, 0f, 0f, 60f, default);

    [Fact]
    public void TheTrunkLeansIntoAPushAndBackAgainstAStop()
    {
        float steady = Settled(Going(360f)).Lean.Y;
        Assert.InRange(steady, 5f * Deg, 20f * Deg);
        Assert.True(Settled(Going(360f, 3000f)).Lean.Y > steady + 5f * Deg);
        Assert.True(Settled(Going(100f, -4000f)).Lean.Y < -3f * Deg);
        // Strafing left tips the shoulders to the left, which is a turn about minus X.
        var aside = Going(0f) with { Velocity = new(0f, 360f) };
        Assert.True(Settled(aside).Lean.X < -3f * Deg);
    }

    [Fact]
    public void TheTrunkFoldsOnALandingAndComesBackToRest()
    {
        var posture = Settled(Going(0f) with { Run = 0f, Move = 0f });
        float rest = posture.Lean.Y, most = rest;
        for (int i = 0; i < 300; i++)
        {
            float sag = i < 12 ? -8f : 0f;
            posture.Advance(Going(0f) with { Run = 0f, Move = 0f, Sag = sag, Height = 60f + sag }, 1f / 60f);
            most = MathF.Max(most, posture.Lean.Y);
        }
        Assert.InRange(most - rest, 10f * Deg, 40f * Deg);
        Assert.True(MathF.Abs(posture.Lean.Y) < 2f * Deg);
        Assert.True(MathF.Abs(posture.ArmLag) < 0.05f);
    }

    [Fact]
    public void TheShouldersTurnAgainstTheHips()
    {
        if (Load("erebus") is not { } rig) return;
        // Compare with the clip alone, which the procedural motion is laid over.
        float hips = 0f, chest = 0f, both = 0f;
        Play(rig, new PlayerMotionScript("steady", new[] { new PlayerMotionScript.Step("go", 4f, Vector2.UnitX) }), t =>
        {
            if (t < 1.5f) return;
            float twist = rig.Gait.Twist, stride = rig.Gait.Posture.Stride.Z;
            hips += twist * twist;
            chest += stride * stride;
            both += twist * stride;
        });
        Assert.True(both < -0.8f * MathF.Sqrt(hips * chest), $"correlation {both / MathF.Sqrt(hips * chest):F2}");
    }

    // However the body moves, others must be able to read where a player looks and aims.
    // The head has a life of its own (it leads into turns and strafes by some 6 degrees), but no more than that.
    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void TheHeadKeepsTheGazeOfTheClip(string model)
    {
        foreach (string routine in new[] { "run", "jump", "directions" })
        {
            var gaze = new List<BoneMatrix>[] { new(), new() };
            for (int k = 0; k < 2; k++)
            {
                if (Load(model) is not { } rig) return;
                Play(rig, PlayerMotionScript.Named(routine), _ => gaze[k].Add(rig.Bone("head").ToRigid()), procedural: k == 0);
            }
            float mean = 0f;
            for (int i = 0; i < gaze[0].Count; i++)
            {
                BoneMatrix a = gaze[0][i], b = gaze[1][i];
                float trace = Vector3.Dot(a.Fwd, b.Fwd) + Vector3.Dot(a.Left, b.Left) + Vector3.Dot(a.Up, b.Up);
                mean += MathF.Acos(Math.Clamp((trace - 1f) / 2f, -1f, 1f)) / Deg / gaze[0].Count;
            }
            Assert.True(mean < 12f, $"{model} {routine}: the gaze is {mean:F1} degrees off on average");
        }
    }

    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void AJumpKeepsTheGunOutOfTheFace(string model)
    {
        // The jump clips lift the gun until it hides the head. The head must stay as clear of it as in a run.
        if (Load(model) is not { } rig) return;
        float ground = float.MaxValue, air = float.MaxValue;
        Play(rig, PlayerMotionScript.Named("jump"), t =>
        {
            float clear = rig.Bone("head").Origin.Z - rig.Bone("bip01 r hand").Origin.Z;
            if (!rig.Player.OnGround) air = MathF.Min(air, clear);
            else if (rig.Player.Velocity.Length() > 200f) ground = MathF.Min(ground, clear);
        });
        Assert.True(air > ground - 3f, $"{model}: the head is {air:F1} above the gun hand in the air, {ground:F1} in a run");
    }

    // The knees take a landing: the body sinks into it, then rises again without hurry.
    [Theory]
    [InlineData("erebus", 0f)]
    [InlineData("erebus", 360f)]
    [InlineData("gak", 0f)]
    [InlineData("nyx", 0f)]
    [InlineData("pyria", 0f)]
    public void ALandingIsTakenByTheKnees(string model, float speed)
    {
        if (Load(model) is not { } rig) return;
        PlayerMotionScript.Step Go(string label, float seconds, bool jump = false) => new(label, seconds, Vector2.UnitX * MathF.Sign(speed), speed, Jump: jump);
        var script = new PlayerMotionScript("drop", new[] { Go("before", 1.5f), Go("jump", 0.1f, true), Go("after", 2.5f) });
        float before = 0f, after = 0f, lowest = float.MaxValue, landed = 0f, at = 0f, clock = 0f;
        int early = 0, late = 0;
        bool air = false;
        Play(rig, script, t =>
        {
            clock = t;
            float hips = rig.Bone("spine1").Origin.Z;
            if (t is > 0.8f and < 1.5f) { before += hips; early++; }
            if (!rig.Player.OnGround) air = true;
            else if (air && landed == 0f) landed = t;
            if (landed == 0f) return;
            if (hips < lowest) (lowest, at) = (hips, t);
            if (t > landed + 1.1f) { after += hips; late++; }
        });
        before /= early;
        after /= late;
        Assert.InRange(before - lowest, 4f, 16f);
        Assert.InRange(at - landed, 0.03f, 0.3f);
        Assert.True(MathF.Abs(after - before) < 1.5f, $"{model} at {speed}: rests {after:F1} high, {before:F1} before the jump");
    }

    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void TheHeadHardlyBobsInARun(string model)
    {
        if (Load(model) is not { } rig) return;
        var script = new PlayerMotionScript("steady", new[] { new PlayerMotionScript.Step("go", 4f, Vector2.UnitX, 360f) });
        float low = float.MaxValue, high = float.MinValue, least = float.MaxValue, most = float.MinValue;
        Play(rig, script, t =>
        {
            if (t < 1.5f) return;
            float head = rig.Bone("head").Origin.Z;
            (low, high) = (MathF.Min(low, head), MathF.Max(high, head));
            // It is carried by the neck, not bolted to the chest.
            float apart = MathF.Acos(Math.Clamp(Vector3.Dot(rig.Bone("head").ToRigid().Fwd, rig.Bone("spine4").ToRigid().Fwd), -1f, 1f)) / Deg;
            (least, most) = (MathF.Min(least, apart), MathF.Max(most, apart));
        });
        Assert.InRange(high - low, 1f, 6f);
        Assert.True(most - least > 2f, $"{model}: the head turns {most - least:F1} degrees against the chest");
    }

    // One hand puts the gun away and brings up the next; the other lets go and hangs.
    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void AWeaponSwitchTakesOneHand(string model)
    {
        GameRegistries.Bootstrap();
        if (Load(model) is not { } rig) return;
        var script = PlayerMotionScript.Named("switch");
        script.Arsenal = new[] { "vortex", "devastator", "crylink" }.Select(n => Weapons.All.First(w => w.NetName == n).RegistryId).ToArray();
        float freed = 0f, lowest = float.MaxValue, held = 0f, ready = 0f;
        var seen = new HashSet<int>();
        Play(rig, script, t =>
        {
            float apart = Vector3.Distance(rig.Bone("hand_L").Origin, rig.Bone("bip01 r hand").Origin);
            float muzzle = rig.Skeleton.GetBoneAbs(rig.Skeleton.BoneWeapon).ToRigid().Fwd.Z;
            if (t is > 0.5f and < 0.8f) (held, ready) = (apart, muzzle);
            if (rig.Player.WepPhase == 0) return;
            seen.Add(rig.Player.ActiveWeaponId);
            freed = MathF.Max(freed, apart);
            lowest = MathF.Min(lowest, muzzle);
        });
        Assert.Equal(3, seen.Count);
        Assert.True(freed > held + 6f, $"{model}: hands {held:F1} apart on the gun, {freed:F1} in a switch");
        Assert.True(lowest < ready - 0.4f, $"{model}: the muzzle only drops from {ready:F2} to {lowest:F2}");
    }

    [Theory]
    [InlineData("erebus")]
    [InlineData("gak")]
    [InlineData("nyx")]
    [InlineData("pyria")]
    public void NoFootFlicksWhenAPlayerStops(string model)
    {
        // Stop at many points of the stride: the odd foot out used to whip round at over 1,000 degrees a second.
        foreach (float speed in new[] { 200f, 360f })
            for (int k = 0; k < 6; k++)
            {
                if (Load(model) is not { } rig) return;
                float go = 1f + 0.05f * k;
                var script = new PlayerMotionScript("stop", new PlayerMotionScript.Step[] { new("go", go, Vector2.UnitX, speed), new("stand", 1.2f) });
                BoneMatrix? left = null, right = null;
                Play(rig, script, t =>
                {
                    BoneMatrix l = rig.Bone("foot_L").ToRigid(), r = rig.Bone("foot_R").ToRigid();
                    if (t > go + 0.12f)
                        foreach (var (now, last) in new[] { (l, left), (r, right) })
                            if (last is { } was)
                            {
                                float trace = Vector3.Dot(now.Fwd, was.Fwd) + Vector3.Dot(now.Left, was.Left) + Vector3.Dot(now.Up, was.Up);
                                float rate = MathF.Acos(Math.Clamp((trace - 1f) / 2f, -1f, 1f)) / Deg * 60f;
                                Assert.True(rate < 900f, $"{model} from {speed}, {t - go:F2} s after the stop: a foot turns at {rate:F0} degrees a second");
                            }
                    (left, right) = (l, r);
                });
            }
    }

    [Fact]
    public void ASmallerGunIsHeldCloserTogether()
    {
        GameRegistries.Bootstrap();
        var e = new Entity { ActiveWeaponId = Weapons.All.First(w => w.NetName == "devastator").RegistryId };
        WeaponGrip full = WeaponGrip.For(e), small = WeaponGrip.For(e, 0.75f);
        Assert.True(Vector3.Distance(small.Front, full.Front * 0.75f) < 0.001f);
        Assert.True(Vector3.Distance(small.Rear, full.Rear * 0.75f) < 0.001f);
    }
}
