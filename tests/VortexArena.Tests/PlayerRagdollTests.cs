using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using Xunit;
using R = VortexArena.Engine.Simulation.RagdollRig;

namespace VortexArena.Tests;

/// <summary>Players who die and fall as a ragdoll, on the shipped models.</summary>
public partial class PlayerRagdollTests
{
    private const float Dt = 1f / 60f, Deg = MathF.PI / 180f;

    // One model as the client draws it: posed while alive, limp when dead.
    private sealed class Doll
    {
        private readonly PlayerSkeleton _skeleton;
        public readonly PlayerAnimation Animation;
        public readonly PlayerCorpse Corpse;
        public readonly IqmData Iqm;
        public BoneMatrix[] Bones = Array.Empty<BoneMatrix>();
        private float _now;

        public Doll(string path, IqmData? shared = null)
        {
            Iqm = shared ?? IqmReader.Read(File.ReadAllBytes(path));
            var mgr = new SkeletonManager();
            var model = new IqmSkeletalModel(Iqm);
            int bind = mgr.Create(model);
            _skeleton = new PlayerSkeleton(mgr, model, PlayerSkeletonConfig.FromModelInfo(ModelInfoParser.Parse(File.ReadAllText(path + "_0.txt")), mgr, bind));
            Animation = new PlayerAnimation(Iqm, FrameGroups.Parse(File.ReadAllText(path + ".framegroups")), true);
            Corpse = new PlayerCorpse(Animation);
        }

        public void Draw(Entity e, RagdollStage stage, GroundProbe? ground = null, float dt = Dt)
        {
            _now += dt;
            bool dead = e.DeadState != DeadFlag.No;
            if (Corpse.Advance(e, dead, dt, stage))
            {
                Bones = Corpse.Bones(e).ToArray();
                return;
            }
            bool alive = !dead || Corpse.WantsLivePose;
            var (lower, upper) = Animation.Pose(e, !alive, false, dt, _now, procedural: alive, ground: ground);
            _skeleton.FromAnimation(lower, upper, 0, false, Animation);
            BoneMatrix[] pose = Corpse.Next(Iqm.Joints.Length);
            _skeleton.ComputeAllBoneAbs(pose);
            Corpse.Keep(e);
            Bones = Corpse.Limp ? Corpse.Bones(e).ToArray() : pose.ToArray();
        }

        public Vector3[] World(Entity e)
        {
            EntityRenderAxes.Axes(e.Angles, reversePitch: true, out Vector3 fwd, out Vector3 left, out Vector3 up);
            return Array.ConvertAll(Bones, b => e.Origin + fwd * b.Origin.X + left * b.Origin.Y + up * b.Origin.Z);
        }
    }

    private static string? Find(string model)
    {
        string path = Path.Combine(TestPaths.CorePk3Dir, "models", "player", model + ".iqm");
        return File.Exists(path) && File.Exists(path + "_0.txt") ? path : null;
    }

    private static RagdollHit Floor(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
    {
        (point, normal) = (to with { Z = 0f }, Vector3.UnitZ);
        if (from.Z < 0f) return RagdollHit.Inside;
        if (to.Z > 0f) return RagdollHit.Clear;
        point = Vector3.Lerp(from, to, from.Z / MathF.Max(1e-6f, from.Z - to.Z));
        return RagdollHit.Surface;
    }

    private static Entity Standing(int index = 1) => new() { Index = index, Flags = EntFlags.OnGround, Origin = new Vector3(0, 0, 24) };

    private static void Kill(Entity e, Vector3 kick)
    {
        e.DeadState = DeadFlag.Dying;
        e.Velocity += kick;
        if (kick.Z > 0f) e.Flags &= ~EntFlags.OnGround;
    }

    // The corpse as the server moves it: a box that is thrown, falls and slides to a stop.
    private static void Toss(Entity e)
    {
        if (e.OnGround) e.Velocity *= MathF.Max(0f, 1f - 6f * Dt);
        else e.Velocity.Z -= 800f * Dt;
        e.Origin += e.Velocity * Dt;
        if (e.Origin.Z > 24f || e.OnGround) return;
        e.Origin.Z = 24f;
        e.Velocity.Z = 0f;
        e.Flags |= EntFlags.OnGround;
    }

    private static (Doll Doll, Entity Player, RagdollStage Stage) Killed(string path, Vector3 kick, int alive = 20)
    {
        var (doll, e, stage) = (new Doll(path), Standing(), new RagdollStage { Trace = Floor });
        for (int i = 0; i < alive; i++) { stage.NextFrame(Dt); doll.Draw(e, stage); }
        Kill(e, kick);
        stage.NextFrame(Dt);
        doll.Draw(e, stage);
        return (doll, e, stage);
    }

    public static TheoryData<string, string> Deaths()
    {
        var all = new TheoryData<string, string>();
        foreach (string model in new[] { "erebus", "gak", "nyx", "pyria", "ignis", "seraphina", "umbra", "megaerebus" })
            foreach (string routine in new[] { "die", "dierun", "dieblast", "dieplaces" })
                all.Add(model, routine);
        return all;
    }

    [Theory]
    [MemberData(nameof(Deaths))]
    public void Joints_hold_limbs_stay_apart_and_nothing_gains_energy(string model, string routine)
    {
        if (Find(model) is not { } path) return;
        var doll = new Doll(path);
        PlayerMotionScript script = PlayerMotionScript.Named(routine);
        var e = Standing();
        var stage = new RagdollStage { Trace = script.Solid };
        script.Killed = at => stage.Hit(e.Index, at);
        script.Advance(0f, e);

        Ragdoll? body = null;
        double had = 0, gained = 0;
        int bodies = 0, frames = 0, strained = 0, deep = 0;
        float bend = 0f, twist = 0f, gap = 0f, close = 0f, sunk = 0f;
        string worst = "";
        while (!script.Finished)
        {
            script.Advance(Dt, e);
            stage.NextFrame(Dt);
            doll.Draw(e, stage, script.Trace);
            if (doll.Corpse.Body is not { } now) { body = null; continue; }
            RagdollSolver s = now.Solver;
            double has = s.Energy() - s.Work;
            if (now == body && s.Pull == default) gained += Math.Max(0, has - had);
            if (now != body) { bodies++; gained = 0; }
            (body, had) = (now, has);
            Assert.All(s.Bodies, b => Assert.True(float.IsFinite(b.At.LengthSquared() + b.Turn.LengthSquared())));
            double most = gained / (800.0 * doll.Animation.RagdollRig!.Mass);
            Assert.True(most < (routine == "dieplaces" ? 14.0 : 4.0), // stairs push out what starts inside them
                 $"{script.Current.Label}: gained the energy to lift itself {most:0.0} units");

            // Live poses may start beyond a limit, and are eased back into it.
            if (now.Age < 0.6f) continue;
            float forced = 0f;
            foreach (ref readonly RagdollSolver.Joint j in s.Joints.AsSpan())
            {
                Quaternion q = RagdollSolver.Bent(j, s.Bodies[j.Parent].Turn, s.Bodies[j.Child].Turn);
                gap = MathF.Max(gap, Vector3.Distance(s.Bodies[j.Parent].Point(j.ParentAnchor), s.Bodies[j.Child].Point(j.ChildAnchor)));
                float over;
                if (j.Hinge)
                {
                    float angle = RagdollSolver.HingeAngle(j, q);
                    over = MathF.Max(j.MinY - angle, angle - j.MaxY);
                }
                else
                {
                    var (b, t) = RagdollSolver.Split(q);
                    over = b.Length() * (1f - 1f / MathF.Max(1f, RagdollSolver.Strain(j, b)));
                    twist = MathF.Max(twist, MathF.Abs(t) - j.Twist);
                }
                forced = MathF.Max(forced, over);
                bool hand = j.Child is R.Hand or R.Hand + R.RightArm; // small, and slapped about by everything else
                if (over > bend && !hand) (bend, worst) = (over, $"{script.Current.Label}, part {j.Child}, {now.Age:0.00} s");
            }
            frames++;
            if (forced > 10f * Deg) strained++;
            Assert.False(now.Asleep && forced > 6f * Deg, $"{script.Current.Label}: came to rest with a joint {forced / Deg:0} degrees beyond its limit");
            foreach (ref readonly RagdollSolver.Pair p in s.Pairs.AsSpan())
            {
                RagdollSolver.Closest(s.Bodies[p.A].Point(p.A0), s.Bodies[p.A].Point(p.A1), s.Bodies[p.B].Point(p.B0), s.Bodies[p.B].Point(p.B1), out Vector3 a, out Vector3 b);
                close = MathF.Max(close, p.Allowed - Vector3.Distance(a, b));
            }
            if (routine == "dieplaces") continue;
            float lowest = 0f;
            foreach (ref readonly RagdollSolver.Ball ball in s.Balls.AsSpan())
                lowest = MathF.Max(lowest, ball.Radius - (s.Bodies[ball.Body].Point(ball.Offset).Z + s.Offset.Z));
            sunk = MathF.Max(sunk, lowest);
            if (lowest > 1.5f) deep++;
            Assert.False(now.Asleep && lowest > 1f, $"{script.Current.Label}: came to rest {lowest:0.0} units in the floor");
        }
        Assert.True(bodies >= 4, $"only {bodies} ragdolls");
        string all = $"bend {bend / Deg:0.0} deg ({worst}), twist {twist / Deg:0.0} deg, joint gap {gap:0.00}, limbs {close:0.00}, floor {sunk:0.00} ({deep} frames), strained in {strained} of {frames}";
        // A hard landing may force a joint, or slap an arm into the floor, for a moment.
        Assert.True(bend < 45f * Deg && twist < 25f * Deg && strained < 0.04f * frames && gap < 2f && close < 5f && sunk < 3.5f && deep <= 4, all);
    }

    [Theory]
    [InlineData("erebus", -80, 0, 0)]
    [InlineData("gak", 90, 40, 60)]
    [InlineData("nyx", -300, 100, 350)]
    [InlineData("pyria", 0, 0, 0)]
    public void Bodies_come_to_rest_on_the_floor_and_stay_there(string model, float x, float y, float z)
    {
        if (Find(model) is not { } path) return;
        var (doll, e, stage) = Killed(path, new Vector3(x, y, z));
        Assert.True(doll.Corpse.Limp);
        float age = 0f;
        for (; age < 10f && !doll.Corpse.Body!.Asleep; age += Dt)
        {
            Toss(e);
            stage.NextFrame(Dt);
            doll.Draw(e, stage);
        }
        Assert.InRange(age, 0.8f, 6f);
        Vector3[] at = doll.World(e);
        Assert.True(at.Max(p => p.Z) < 40f, $"highest bone at {at.Max(p => p.Z):0}");
        float lowest = doll.Animation.RagdollRig!.Parts.Min(p => at[p.Bone].Z); // other bones may be mere handles for the animator
        Assert.True(lowest > -1f, string.Join(" ", doll.Animation.RagdollRig!.Parts.Select((p, i) => $"{i}:{at[p.Bone].Z:0.0}")));
        for (int i = 0; i < 60; i++) { stage.NextFrame(Dt); doll.Draw(e, stage); }
        Assert.True(doll.Corpse.Still(e));
        Assert.Equal(0, stage.Awake);
        Assert.All(at.Zip(doll.World(e)), p => Assert.True(Vector3.Distance(p.First, p.Second) < 0.01f));
        // Shooting the corpse wakes it.
        e.Velocity = new Vector3(0, 250, 120);
        stage.NextFrame(Dt);
        doll.Draw(e, stage);
        Assert.False(doll.Corpse.Body!.Asleep);
    }

    [Fact]
    public void The_fall_starts_from_the_pose_that_was_drawn()
    {
        if (Find("erebus") is not { } path) return;
        var (doll, e, stage) = (new Doll(path), Standing(), new RagdollStage { Trace = Floor });
        for (int i = 0; i < 30; i++) { stage.NextFrame(Dt); doll.Draw(e, stage); }
        Vector3[] last = doll.World(e);
        Kill(e, new Vector3(-120, 0, 0));
        stage.NextFrame(Dt);
        doll.Draw(e, stage);
        Assert.True(doll.Corpse.Limp);
        Assert.All(last.Zip(doll.World(e)), p => Assert.True(Vector3.Distance(p.First, p.Second) < 7f, $"jumped {Vector3.Distance(p.First, p.Second):0.0}"));
    }

    [Fact]
    public void Whoever_the_server_puts_in_the_dead_players_place_takes_over_the_body()
    {
        if (Find("erebus") is not { } path) return;
        var (doll, e, stage) = Killed(path, new Vector3(-60, 0, 0));
        for (int i = 0; i < 90; i++) { Toss(e); stage.NextFrame(Dt); doll.Draw(e, stage); }
        Vector3[] lay = doll.World(e);
        Ragdoll fell = doll.Corpse.Body!;

        var body = new Entity { Index = 200, Origin = e.Origin, Angles = e.Angles, DeadState = DeadFlag.Dead, Flags = EntFlags.OnGround,
            Effects = CsqcModelEffectFlags.CSQCMODEL_EF_RESPAWNGHOST };
        var ghost = new Doll(path, doll.Iqm);
        e.DeadState = DeadFlag.No;
        e.Origin = new Vector3(900, 0, 24);
        stage.NextFrame(Dt);
        doll.Draw(e, stage);
        ghost.Draw(body, stage);
        Assert.False(doll.Corpse.Limp);
        Assert.Same(fell, ghost.Corpse.Body);
        Assert.All(lay.Zip(ghost.World(body)), p => Assert.True(Vector3.Distance(p.First, p.Second) < 1f));

        // The ghost rises and tumbles. The body goes along, but stays level and turns about its own middle, however far
        // it slid from its corpse; otherwise it would swing through the floor.
        static Vector3 Middle(Vector3[] bones) => bones.Aggregate((a, b) => a + b) / bones.Length;
        body.Origin.Z += 10f;
        body.Angles += new Vector3(40f, 90f, -30f);
        stage.NextFrame(Dt);
        Assert.False(ghost.Corpse.Still(body));
        ghost.Draw(body, stage);
        Assert.True(ghost.Corpse.Still(body));
        Vector3[] risen = ghost.World(body);
        Assert.InRange(Vector3.Distance(Middle(risen), Middle(lay) + new Vector3(0, 0, 10f)), 0f, 12f);
        Assert.All(lay.Zip(risen), p => Assert.InRange(p.Second.Z - p.First.Z, 9f, 11f));

        // Nobody else gets the same body.
        var other = new Doll(path, doll.Iqm);
        var third = new Entity { Index = 201, Origin = body.Origin, DeadState = DeadFlag.Dead };
        other.Draw(third, stage);
        Assert.NotSame(fell, other.Corpse.Body);
    }

    [Fact]
    public void Only_so_many_bodies_move_at_once()
    {
        if (Find("erebus") is not { } path) return;
        var stage = new RagdollStage { Trace = Floor, Most = 2 };
        var players = Enumerable.Range(1, 3).Select(i => Standing(i)).ToArray();
        var iqm = new Doll(path).Iqm;
        var dolls = players.Select(_ => new Doll(path, iqm)).ToArray();
        for (int i = 0; i < players.Length; i++) players[i].Origin.X = 300 * i;
        void Frame()
        {
            stage.NextFrame(Dt);
            for (int i = 0; i < dolls.Length; i++) dolls[i].Draw(players[i], stage);
        }
        for (int i = 0; i < 5; i++) Frame();
        foreach (Entity e in players) Kill(e, new Vector3(50, 0, 0));
        for (int i = 0; i < 5; i++) Frame();
        Assert.Equal(new[] { true, true, false }, dolls.Select(d => d.Corpse.Limp));
        stage.Most = 0; // switched off
        Frame();
        Assert.All(dolls, d => Assert.False(d.Corpse.Limp));
    }

    [Fact]
    public void A_player_who_was_dead_when_first_seen_goes_limp_from_the_death_pose()
    {
        if (Find("erebus") is not { } path) return;
        var (doll, e, stage) = (new Doll(path), Standing(), new RagdollStage { Trace = Floor });
        e.DeadState = DeadFlag.Dead;
        for (int i = 0; i < 400 && doll.Corpse.Body is not { Asleep: true }; i++) { stage.NextFrame(Dt); doll.Draw(e, stage); }
        Assert.True(doll.Corpse.Body is { Asleep: true });
        Assert.True(doll.World(e).Max(p => p.Z) < 40f);
    }

    [Theory]
    [InlineData(30f)]
    [InlineData(60f)]
    [InlineData(144f)]
    [InlineData(400f)]
    public void The_same_death_ends_alike_at_any_frame_rate(float fps)
    {
        if (Find("erebus") is not { } path) return;
        var (doll, e, stage) = Killed(path, new Vector3(-90, 20, 0));
        e.Velocity = default;
        for (float t = 0f; t < 4f; t += 1f / fps) { stage.NextFrame(1f / fps); doll.Draw(e, stage, dt: 1f / fps); }
        Assert.True(doll.Corpse.Body!.Asleep);
        Vector3 pelvis = doll.Corpse.Body.Solver.Bodies[R.Pelvis].At;
        Assert.InRange(pelvis.Length(), 0f, 60f);
    }

    [Theory]
    [InlineData(185.0f, 63.7f, 150f, -150f)] // oblique ray clips upper tread (z=60) while ball is left of x=188 and clear of corner
    [InlineData(185.4f, 63.6f, 120f, -240f)] // oblique ray clips vertical riser (x=188) while ball is above z=60 and clear of corner
    public void Oblique_hit_past_a_step_corner_does_not_invent_phantom_penetration(float startX, float startZ, float vx, float vz)
    {
        var script = PlayerMotionScript.Named("dieplaces"); // stair step rises from z=48 to z=60 at x=188
        var bodies = new[]
        {
            new RagdollSolver.Body
            {
                At = new Vector3(startX, 0f, startZ),
                Velocity = new Vector3(vx, 0f, vz),
                Turn = Quaternion.Identity,
                InvMass = 1f / 10f,
                InvInertia = new Vector3(1f / 40f),
            },
        };
        var balls = new[] { new RagdollSolver.Ball { Body = 0, Radius = 4.4f, Friction = 0.6f } };
        var solver = new RagdollSolver(bodies, Array.Empty<RagdollSolver.Joint>(), balls, Array.Empty<RagdollSolver.Pair>())
        {
            Gravity = Vector3.Zero,
            Drag = 0f,
            SpinDrag = 0f,
        };
        float before = solver.Energy();
        solver.Advance(script.Solid);
        float after = solver.Energy();
        Assert.True(after <= before + 1f, $"gained phantom energy past step corner: {before:0} -> {after:0}");
    }

    [Fact]
    public void Oblique_stair_corner_contact_does_not_inject_phantom_plane_energy()
    {
        // A single step riser at X = 0 from Z = 0 up to Z = 12. A sphere hovering just above and left of the
        // corner (actual corner distance ~4.05 vs radius 4.4 -> ~0.35 overlap) moving diagonally toward the
        // riser must not receive an infinite X <= 0 wall plane (which would claim ~2.55 penetration and
        // catapult the body sideways).
        static RagdollHit Step(Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
        {
            (point, normal) = (to, Vector3.UnitZ);
            float Height(float x) => x >= 0f ? 12f : 0f;
            if (from.Z < Height(from.X)) return RagdollHit.Inside;
            Vector3 d = to - from;
            // Test crossing of vertical riser X = 0 (from X < 0 into X >= 0) while Z < 12.
            if (from.X < 0f && to.X >= 0f && d.X > 1e-6f)
            {
                float t = -from.X / d.X;
                float z = from.Z + d.Z * t;
                if (z < 12f)
                {
                    point = from + d * t;
                    normal = -Vector3.UnitX;
                    return RagdollHit.Surface;
                }
            }
            // Test crossing of upper tread Z = 12 (X >= 0) or lower floor Z = 0 (X < 0).
            if (d.Z < -1e-6f)
            {
                if (from.Z >= 12f && to.Z <= 12f)
                {
                    float t = (12f - from.Z) / d.Z;
                    float x = from.X + d.X * t;
                    if (x >= 0f)
                    {
                        point = from + d * t;
                        normal = Vector3.UnitZ;
                        return RagdollHit.Surface;
                    }
                }
                if (to.Z <= 0f)
                {
                    float t = -from.Z / d.Z;
                    point = from + d * t;
                    normal = Vector3.UnitZ;
                    return RagdollHit.Surface;
                }
            }
            return RagdollHit.Clear;
        }

        const float mass = 18f, radius = 4.4f;
        var bodies = new[]
        {
            new RagdollSolver.Body
            {
                At = new Vector3(-2.0f, 0f, 15.6f), // distance to corner (0,0,12) = sqrt(4 + 12.96) = 4.118 < 4.4
                Velocity = new Vector3(30f, 0f, -60f),
                Turn = Quaternion.Identity,
                InvMass = 1f / mass,
                InvInertia = Vector3.One / (mass * 20f),
            },
        };
        var balls = new[] { new RagdollSolver.Ball { Body = 0, Offset = Vector3.Zero, Radius = radius, Friction = 0.6f } };
        var solver = new RagdollSolver(bodies, Array.Empty<RagdollSolver.Joint>(), balls, Array.Empty<RagdollSolver.Pair>());

        double prev = solver.Energy(), gained = 0;
        for (int i = 0; i < 30; i++)
        {
            solver.Advance(Step);
            double now = solver.Energy();
            gained += Math.Max(0, now - prev);
            prev = now;
        }
        double lift = gained / (800.0 * mass);
        Assert.True(lift < 1.0, $"stair corner injected {lift:0.00} lift units of energy");
        Assert.True(solver.Bodies[0].Velocity.X > -60f, $"catapulted backward: vel={solver.Bodies[0].Velocity}");
    }

    [Fact]
    public void Mid_jump_deaths_do_not_gain_upward_energy()
    {
        string[] models = { "erebus", "gak", "nyx", "pyria", "ignis", "seraphina", "umbra", "megaerebus" };
        float[] jumpDelays = { 0.03f, 0.10f, 0.16f, 0.30f, 0.45f, 0.58f };
        // Covers standing, running, strafing, backward, crouch-jump, high-speed blast, downward kick, and wall proximity
        // (8 models * 6 jump phases * 7 scenarios = 336 combinations).
        (string Label, Vector2 Move, float Speed, float YawRate, bool Crouch, Vector3 Kick, Vector3 Hit, Func<float, float>? FloorHeight)[] cases =
        {
            ("run-jump-chest", new(1, 0), 360f, 0f, false, new(-80, -40, 0), new(8, 0, 12), null),
            ("run-jump-none", new(1, 0), 360f, 0f, false, new(0, 0, 0), new(0, 0, 0), null),
            ("strafe-jump-side", new(0, 1), 360f, 90f, false, new(-40, -140, 20), new(0, 8, 8), null),
            ("back-jump-head", new(-1, 0), 360f, 0f, false, new(-110, 0, 10), new(5, 0, 32), null),
            ("crouch-jump", new(1, 0), 360f, 0f, true, new(-90, 30, 0), new(8, 2, 10), null),
            ("stand-jump-down", new(0, 0), 0f, 0f, false, new(0, 0, -120), new(4, 0, 24), null),
            // Jump toward a vertical wall (height 128 at x >= 210) so the body impacts wall + floor near takeoff/landing.
            ("wall-jump", new(1, 0), 360f, 0f, false, new(140, 20, 40), new(-8, 2, 10), x => x >= 210f ? 128f : 0f),
        };

        int total = 0, failures = 0;
        var all = new List<(double Most, string Line)>();
        foreach (string model in models)
        {
            if (Find(model) is not { } path) continue;
            var shared = IqmReader.Read(File.ReadAllBytes(path));
            foreach (float delay in jumpDelays)
            {
                foreach (var c in cases)
                {
                    total++;
                    var steps = new PlayerMotionScript.Step[]
                    {
                        new("approach", 0.5f, c.Move, c.Speed, YawRate: c.YawRate, Crouch: c.Crouch),
                        new("jump", delay, c.Move, c.Speed, YawRate: c.YawRate, Jump: true, Crouch: c.Crouch),
                        new("die", 2.4f, Dies: new(c.Kick, c.Hit)),
                    };
                    var script = new PlayerMotionScript($"{model}/{c.Label}@{delay:0.00}s", steps, c.FloorHeight);
                    var doll = new Doll(path, shared);
                    var e = Standing();
                    var stage = new RagdollStage { Trace = script.Solid };
                    script.Killed = at => stage.Hit(e.Index, at);
                    script.Advance(0f, e);

                    Ragdoll? body = null;
                    double had = 0, gained = 0, worstStepGain = 0;
                    float worstAge = 0, deathPelvisZ = 0, deathPelvisVz = 0, maxPelvisZ = float.NegativeInfinity;
                    int worstTouch = 0;
                    while (!script.Finished)
                    {
                        script.Advance(Dt, e);
                        stage.NextFrame(Dt);
                        doll.Draw(e, stage, script.Trace);
                        if (doll.Corpse.Body is not { } now) { body = null; continue; }
                        RagdollSolver s = now.Solver;
                        float pelvisZ = s.Bodies[R.Pelvis].At.Z + s.Offset.Z;
                        double has = s.Energy() - s.Work;
                        if (now != body)
                        {
                            gained = 0;
                            deathPelvisZ = pelvisZ;
                            deathPelvisVz = MathF.Max(0f, s.Bodies[R.Pelvis].Velocity.Z);
                            maxPelvisZ = pelvisZ;
                        }
                        else if (s.Pull == default)
                        {
                            maxPelvisZ = MathF.Max(maxPelvisZ, pelvisZ);
                            double dg = Math.Max(0, has - had);
                            gained += dg;
                            if (dg > worstStepGain)
                            {
                                worstStepGain = dg;
                                worstAge = now.Age;
                                worstTouch = s.Touching;
                            }
                        }
                        Assert.All(s.Bodies, b => Assert.True(float.IsFinite(b.At.LengthSquared() + b.Turn.LengthSquared())));
                        (body, had) = (now, has);
                    }
                    double mass = doll.Animation.RagdollRig!.Mass;
                    double most = gained / (800.0 * mass);
                    double worstStepLift = worstStepGain / (800.0 * mass);
                    float ballisticPeak = deathPelvisZ + deathPelvisVz * deathPelvisVz / (2f * 800f);
                    float extraRise = maxPelvisZ - ballisticPeak;
                    string line = $"{script.Name}: total={most:0.00}u (worstStep={worstStepLift:0.00}u at age={worstAge:0.00}s touching={worstTouch}, extraRise={extraRise:0.00}u)";
                    all.Add((most, line));
                    if (most >= 4.0 || extraRise > 6.0f) failures++;
                }
            }
        }
        all.Sort((a, b) => b.Most.CompareTo(a.Most));
        string top = string.Join("\n", all.Take(15).Select(x => x.Line));
        Assert.True(total >= 250, $"only tested {total} combinations");
        Assert.True(failures == 0, $"{failures}/{total} mid-jump deaths spiked energy or rose unexpectedly. Top 15:\n{top}");
    }
}
