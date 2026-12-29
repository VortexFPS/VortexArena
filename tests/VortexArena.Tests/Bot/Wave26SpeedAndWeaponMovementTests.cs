using System;
using System.Numerics;
using System.Threading;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class Wave26SpeedAndWeaponMovementTests(ITestOutputHelper output)
{
    private static TrainingEnv Create(int stage, int seed = 1, int ticks = 1, int agents = 1, bool bench = true)
    {
        TrainingEnv.ExtraCvars.Clear();
        return new TrainingEnv(new TrainingEnv.Config
        {
            Stage = (CourseGenerator.Stage)stage, Agents = agents, Seed = seed, BenchMode = bench,
            TicksPerStep = ticks, MaxSteps = 1000
        });
    }

    private static float[] Actions(int stage, int agents = 1)
    {
        var act = new float[agents * ActionEncoding.Size];
        for (int i = 0; i < act.Length; i += ActionEncoding.Size)
        {
            act[i] = 1;
            if (stage is 17 or 18) act[i + 3] = 1;
            if (stage == 19) act[i + 4] = 1;
            act[i + 5] = stage switch { 17 => 1, 18 => 3, 19 => 2, _ => 0 };
        }
        return act;
    }

    // Act in the canonical goal frame. Forward alone can run into the inside wall on bends.
    private static void Steer(TrainingEnv env, float[] actions, int index = 0)
    {
        if (env.Stage != CourseGenerator.Stage.SpeedCorridor) return;
        var bot = env.AgentPlayer(index);
        Vector3 near = env.AgentBrain(index).Locomotor!.WeaponIntent.CorridorA - bot.Origin;
        Vector3 goal = env.AgentTarget(index) - bot.Origin;
        if (env.AgentTarget(index).Y == env.AgentSpawn(index).Y)
        {
            // Centre the scripted policy between the rails, even when the shortest path hugs a wall.
            Vector3 probe = bot.Origin + Vector3.UnitX * 120;
            float Clearance(int sign) => Api.Trace.Trace(probe, Vector3.Zero, Vector3.Zero,
                probe + Vector3.UnitY * (400 * sign), MoveFilter.NoMonsters, bot).Fraction * 400;
            near = new(120, (Clearance(1) - Clearance(-1)) / 2 - bot.Velocity.Y * 0.16f, 0);
            actions[index * ActionEncoding.Size + 1] = bot.OnGround && bot.Velocity.X > 330 ? 1 : 0;
        }
        float side = (goal.Y * near.X - goal.X * near.Y) / goal.Length();
        actions[index * ActionEncoding.Size] = MathF.Abs(side) < 14 ? 1 : side > 0 ? 2 : 8;
    }

    [Theory]
    [InlineData(16, 1)]
    [InlineData(16, 2)]
    [InlineData(16, 3)]
    [InlineData(17, 1)]
    [InlineData(17, 7)]
    [InlineData(18, 1)]
    [InlineData(19, 1)]
    public void PhysicsCourseArrival(int stage, int seed)
    {
        var env = Create(stage, seed);
        try
        {
            float[] obs = new float[608], act = Actions(stage), reward = new float[1];
            byte[] done = new byte[1], trunc = new byte[1];
            env.Reset(obs);
            env.ClearTelemetry();
            var p = env.AgentPlayer(0);
            var brain = env.AgentBrain(0);
            var loco = brain.Locomotor!;
            var slot = p.WeaponState(new WeaponSlot(0));
            if (stage == 18) Assert.Equal(-200, p.Velocity.Z);
            if (stage == 19)
            {
                Assert.Equal(500, p.Velocity.X);
                Assert.Equal(60, p.GetResource(ResourceType.Cells));
            }
            float peak = 0, lateral = 0, height = 0, launch = 0, firstPull = 0, vertical = 0;
            float previousYaw = 0, previousSpeed = 0;
            int ticks = 0;
            for (int i = 0; i < 1000 && done[0] == 0 && trunc[0] == 0; i++)
            {
                env.Step(act, obs, reward, done, trunc);
                Steer(env, act);
                ticks++;
                Assert.Null(loco.LiveMovementTuning);
                float speed = new Vector2(p.Velocity.X, p.Velocity.Y).Length();
                peak = MathF.Max(peak, speed);
                lateral = MathF.Max(lateral, MathF.Abs(p.Origin.Y));
                height = MathF.Max(height, p.Origin.Z);
                var cmd = brain.LastInput;
                if (stage == 16)
                {
                    Assert.InRange(p.ViewAngles.X, -22, 22);
                    Assert.InRange(MathF.Abs(TraversalController.WrapAngle180(p.ViewAngles.Y - previousYaw)), 0, 5.001f);
                    previousYaw = p.ViewAngles.Y;
                    if (!p.OnGround && launch == 0) launch = previousSpeed;
                }
                if (stage == 17 && cmd.ButtonAttack1 && vertical == 0)
                {
                    Assert.True(cmd.ButtonJump);
                    Assert.InRange(p.Origin.X, 56, 128);
                    Assert.InRange(cmd.ViewAngles.X, 86, 89);
                    vertical = p.Velocity.Z;
                }
                if (stage == 18)
                {
                    if (i == 0)
                    {
                        Assert.True(cmd.ButtonAttack1 && !cmd.ButtonAttack2);
                        Assert.Equal(82, cmd.ViewAngles.X);
                        Assert.True(slot.LastRocket is { IsFreed: false });
                        Assert.True(slot.AttackFinished > Api.Clock.Time + 1);
                        Assert.True(brain.CanFireMovementWeapon(p, loco.WeaponIntent, Api.Clock.Time, 0, secondary: true));
                        Assert.False(brain.CanFireMovementWeapon(p, loco.WeaponIntent, Api.Clock.Time, 0));
                    }
                    if (i == 1) Assert.True(cmd.ButtonAttack2 && !cmd.ButtonAttack1);
                    if (i == 2)
                    {
                        Assert.False(slot.LastRocket is { IsFreed: false });
                        vertical = p.Velocity.Z;
                        Assert.True(vertical > 300);
                    }
                }
                if (stage == 19)
                {
                    if (cmd.ButtonAttack2)
                    {
                        Assert.True(cmd.ButtonJump);
                        Assert.InRange(cmd.ViewAngles.X, 37, 42);
                    }
                    if (i == 1) firstPull = speed;
                }
                previousSpeed = speed;
            }
            var camera = env.GetRawTelemetry().CameraAll;
            output.WriteLine($"stage={stage} seed={seed} ticks={ticks} peak={peak:F2} lateral={lateral:F2} launch={launch:F2} " +
                $"apex={height:F2} vz={vertical:F2} firstPull={firstPull:F2} pulls={loco.MovementWeapons.Pulls} " +
                $"spins={camera.Spin360Count} " +
                $"extreme={camera.PitchUp60Ticks + camera.PitchDown60Ticks} end={p.Origin}");
            Assert.Equal(1, env.OutcomeCounts().Arrived);
            Assert.True(p.Health > 0);
            Assert.Equal(0, camera.Spin360Count);
            if (stage == 16)
            {
                Assert.Equal(0, camera.PitchUp60Ticks + camera.PitchDown60Ticks);
                Assert.Equal(0, loco.MovementWeapons.Pulls);
                if (seed == 2) Assert.True(p.Velocity.Y > 300);
            }
            if (stage == 17)
            {
                Assert.True(p.OnGround && vertical > 800 && height > 480);
                Assert.InRange(p.Origin.Z, env.AgentTarget(0).Z - 2, env.AgentTarget(0).Z - 1);
            }
            if (stage == 18) Assert.True(p.OnGround && loco.MovementWeapons.Detonations == 1);
            if (stage == 19) Assert.True(firstPull > 900 && peak > 1100 && loco.MovementWeapons.Pulls >= 2);
        }
        finally { env.Shutdown(); }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public void IsolatedLanesRepeatTicksAndDeterministicResets(int stage)
    {
        float[] Run()
        {
            var env = Create(stage, ticks: 4, agents: 2, bench: false);
            try
            {
                float[] obs = new float[1216], act = Actions(stage, 2), reward = new float[2];
                byte[] done = new byte[2], trunc = new byte[2];
                env.Reset(obs);
                Assert.Equal(608, env.ActiveObservationSize);
                Assert.True(Vector3.Distance(env.AgentOrigin(0), env.AgentOrigin(1)) >= 768);
                var initial = (float[])obs.Clone();
                int arrived = 0;
                for (int step = 0; step < 300 && arrived != 3; step++)
                {
                    env.Step(act, obs, reward, done, trunc);
                    foreach (float f in obs) if (!float.IsFinite(f)) Assert.Fail("Nonfinite observation");
                    for (int i = 0; i < 2; i++)
                    {
                        Steer(env, act, i);
                        Assert.True(float.IsFinite(reward[i]));
                        if (done[i] != 0 && reward[i] > 0) arrived |= 1 << i;
                        if (stage == 18 && step == 0)
                        {
                            Assert.Equal(1, env.AgentBrain(i).Locomotor!.MovementWeapons.Detonations);
                            Assert.True(env.AgentPlayer(i).Velocity.Z > 300);
                        }
                    }
                }
                Assert.Equal(3, arrived);
                Assert.Equal(0, env.CadenceMismatches);
                env.Reset(obs);
                env.Step(act, obs, reward, done, trunc);
                foreach (float f in obs) if (!float.IsFinite(f)) Assert.Fail("Nonfinite reset");
                return initial;
            }
            finally { env.Shutdown(); }
        }
        Assert.Equal(Run(), Run());
    }

    [Theory]
    [InlineData(1, 240)]
    [InlineData(8, 340)]
    public void DirectedClimbIsCapabilitySpecificAndNeverSerialized(int seed, int height)
    {
        var env = Create(17, seed);
        try
        {
            env.Reset(new float[608]);
            var field = env.World!.Bots.Neural!.Field!;
            Vector3 from = env.AgentOrigin(0), goal = env.AgentTarget(0);
            Assert.Equal(4, NavFieldIo.Version);
            var walking = NavDistanceField.Build(field, goal);
            Assert.Equal(NavDistanceField.Unreachable, walking.DistanceAt(from));
            var climb = NavDistanceField.Build(field, goal, allowBlasterClimb: true);
            Assert.True(climb.DistanceAt(from) < NavDistanceField.Unreachable);
            Assert.True(climb.DetachCopy().InspectImmediateBlasterClimb(from, out var a, out var b, out float dz));
            Assert.Equal(height, dz);
            float horizontal = new Vector2(b.X - a.X, b.Y - a.Y).Length();
            output.WriteLine($"rise={dz} launch={a} landing={b} horizontal={horizontal}");
            Assert.InRange(horizontal, 1, 96);
            Assert.Equal(1.35f * dz + 3 * horizontal + 140, climb.DistanceAt(a) - climb.DistanceAt(b), 2);
            Assert.False(walking.InspectImmediateBlasterClimb(from, out _, out _, out _));

            NavDistanceField.Lease? lease = null;
            Assert.True(SpinWait.SpinUntil(() => (lease = NavDistanceField.Request(field, goal, null, true)) != null, 5000));
            var equipped = lease!;
            Assert.True(equipped.Route.AllowsBlasterClimb);
            Assert.True(SpinWait.SpinUntil(() => (lease = NavDistanceField.Request(field, goal, equipped)) != null, 5000));
            Assert.False(lease!.Route.AllowsBlasterClimb);
            Assert.Equal(NavDistanceField.Unreachable, lease.Route.DistanceAt(from));
            Assert.Same(equipped, NavDistanceField.Request(field, goal, lease, true));

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; i++)
                if (!climb.InspectImmediateBlasterClimb(from, out _, out _, out _)) Assert.Fail("Lost climb");
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally { env.Shutdown(); }
    }

    [Theory]
    [InlineData(240, true)]
    [InlineData(384, false)]
    public void ClimbRejectsLowCeilingAndExcessiveRise(int height, bool roof)
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new(-256, -192, -64), new(0, 192, 0), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new(0, -192, height - 64), new(256, 192, height), SuperContents.Solid));
        if (roof) world.AddBrush(Brush.FromBox(new(-256, -192, 128), new(0, 192, 192), SuperContents.Solid));
        world.BuildGrid();
        var field = NavFieldBaker.Bake(world, "climb", world.GetGeometryHash());
        var route = NavDistanceField.Build(field, new(128, 0, height + 24), allowBlasterClimb: true);
        Assert.Equal(NavDistanceField.Unreachable, route.DistanceAt(new(-96, 0, 24)));
    }

    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public void GatedMovementShotsAndAllocationBudget(int stage)
    {
        var env = Create(stage);
        try
        {
            var obs = new float[608];
            env.Reset(obs);
            var brain = env.AgentBrain(0);
            var bot = brain.Bot;
            var loco = brain.Locomotor!;
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos, allowBlasterClimb: stage == 17);
            intent.WeaponMovementAllowed = true;
            intent.CorridorA = intent.CorridorB = intent.GoalPos;
            if (stage == 17)
            {
                Assert.True(intent.Route.InspectImmediateBlasterClimb(bot.Origin, out Vector3 launch, out _, out _));
                bot.Origin = launch;
            }
            loco.PendingExternalAction = ActionEncoding.Decode(Actions(stage));
            const float dt = 1f / 64;
            loco.Think(bot, intent, field, null, bot.ViewAngles, Api.Clock.Time, dt, 360, false);
            var controller = new MovementWeaponController();
            MovementInput Shot(BotMovementGrade grade)
            {
                controller = default;
                MovementInput cmd = default;
                controller.Tick(brain, field, intent, Api.Clock.Time, dt, grade, env.Stage, ref cmd);
                return cmd;
            }
            var accepted = Shot(BotMovementGrade.Speedrunner);
            Assert.True(accepted.ButtonAttack1 || accepted.ButtonAttack2);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 256; i++) Shot(BotMovementGrade.Speedrunner);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

            if (stage != 17)
            {
                var pro = Shot(BotMovementGrade.Pro);
                Assert.False(pro.ButtonAttack1 || pro.ButtonAttack2);
            }
            Cvars.Set("bot_nofire", "1");
            var blocked = Shot(BotMovementGrade.Speedrunner);
            Assert.False(blocked.ButtonAttack1 || blocked.ButtonAttack2);
            Cvars.Set("bot_nofire", "0");
            bot.Health = 14;
            blocked = Shot(BotMovementGrade.Speedrunner);
            Assert.False(blocked.ButtonAttack1 || blocked.ButtonAttack2);
            bot.Health = 100;
            intent.WeaponMovementAllowed = false;
            blocked = Shot(BotMovementGrade.Speedrunner);
            Assert.False(blocked.ButtonAttack1 || blocked.ButtonAttack2);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void FourTickDecisionsCompleteSeededCourseVariants()
    {
        for (int stage = 16; stage <= 19; stage++)
        for (int seed = 1; seed <= 12; seed++)
        {
            var env = Create(stage, seed, ticks: 4);
            try
            {
                float[] obs = new float[608], act = Actions(stage), rewards = new float[1];
                byte[] done = new byte[1], trunc = new byte[1];
                env.Reset(obs);
                for (int i = 0; i < 300 && done[0] == 0; i++)
                {
                    env.Step(act, obs, rewards, done, trunc);
                    Steer(env, act);
                }
                Assert.True(env.OutcomeCounts().Arrived == 1, $"stage={stage} seed={seed} end={env.AgentOrigin(0)}");
            }
            finally { env.Shutdown(); }
        }
    }

    [Fact]
    public void LiveClimbRequiresGradeHealthOwnershipAndFirePermission()
    {
        var env = Create(17);
        try
        {
            env.Reset(new float[608]);
            Assert.False(Cvars.Bool("bot_neural_w26_weapons"));
            Player p = env.AgentPlayer(0);
            var brain = new BotBrain(p, skill: 10);
            Cvars.Set(BotDifficultyProfile.MovementCvar, "1");
            Assert.False(brain.CanRouteBlasterClimb);
            Cvars.Set(BotDifficultyProfile.MovementCvar, "4");
            Assert.True(brain.CanRouteBlasterClimb);
            Cvars.Set("bot_nofire", "1");
            Assert.False(brain.CanRouteBlasterClimb);
            Cvars.Set("bot_nofire", "0");
            p.Health = 44;
            Assert.False(brain.CanRouteBlasterClimb);
            p.Health = 45;
            Assert.True(brain.CanRouteBlasterClimb);
            p.OwnedWeaponSet.Remove(NeuralObservation.MovementWeaponAt(0)!);
            Assert.False(brain.CanRouteBlasterClimb);
        }
        finally { env.Shutdown(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpeedCorridorKeepsPolicyControlAndNoMovementWeaponsAcrossResets(bool bench)
    {
        var env = Create(16, ticks: 4, bench: bench);
        try
        {
            float[] obs = new float[608], act = Actions(19), rewards = new float[1];
            byte[] done = new byte[1], trunc = new byte[1];
            foreach (int stage in new[] { 16, 19, 16, 1 })
            {
                env.SetStage((CourseGenerator.Stage)stage);
                env.Reset(obs);
                var bot = env.AgentPlayer(0);
                var loco = env.AgentBrain(0).Locomotor!;
                Assert.False(Cvars.Bool("bot_neural_corridor_frame"));
                if (stage != 16) continue;
                Assert.True(TraversalController.GazeEnabled && TraversalController.ProStrafeEnabled);
                Assert.Equal(0, obs[NeuralObservation.OffWeapon + 11]);
                for (int i = 0; i < 3; i++)
                    Assert.False(bot.OwnedWeaponSet.Has(NeuralObservation.MovementWeaponAt(i)!));
                Assert.Equal(0, bot.GetResource(ResourceType.Cells));
                Assert.Equal(0, bot.GetResource(ResourceType.Rockets));
                bot.Velocity = new(500, 0, 0);
                for (int i = 0; i < 16; i++)
                {
                    env.Step(act, obs, rewards, done, trunc);
                    Assert.Null(loco.LiveMovementTuning);
                    Assert.False(loco.WeaponIntent.WeaponMovementAllowed);
                    Assert.False(env.AgentBrain(0).LastInput.ButtonAttack2);
                }
                Assert.Equal(0, loco.MovementWeapons.Pulls);
            }
        }
        finally { env.Shutdown(); }
    }

    [Theory]
    [InlineData(46.1f, 0f, false, false)]
    [InlineData(14.1f, 32f, false, false)]
    [InlineData(47.5f, 0f, false, true)]
    [InlineData(60f, 0f, true, false)]
    [InlineData(71f, 0f, true, true)]
    public void RescueRespectsHealthArmorAndStrength(float hp, float armor, bool strength, bool allowed)
    {
        var env = Create(18);
        try
        {
            float[] obs = new float[608];
            env.Reset(obs);
            var bot = env.AgentPlayer(0);
            bot.Health = hp;
            bot.SetResource(ResourceType.Armor, armor);
            if (strength) StatusEffectsCatalog.Apply(bot, StatusEffectsCatalog.ByName("strength")!, 10);
            env.Step(Actions(18), obs, new float[1], new byte[1], new byte[1]);
            Assert.Equal(allowed, env.AgentBrain(0).LastInput.ButtonAttack1);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void LiveCrylinkRequiresWeaponHealthAndNoFlagBeforeCheckingRunway()
    {
        var env = Create(19);
        try
        {
            env.Reset(new float[608]);
            var brain = env.AgentBrain(0);
            var loco = brain.Locomotor!;
            var bot = brain.Bot;
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos);
            intent.WeaponMovementAllowed = true;
            intent.Urgency = 1;
            intent.CorridorA = new(320, 0, 24);
            intent.CorridorB = new(640, 0, 24);
            intent.PrecomputedRibbonPoints = new Vector3[] { new(200, 0, 24), new(400, 0, 24), new(600, 0, 24) };
            intent.PrecomputedRibbonHazards = new float[3];
            intent.PrecomputedRibbonExtra = new float[] { 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1 };
            intent.ArrivalMode = ArrivalSemantic.PassThrough;
            float[] act = Actions(16);
            act[1] = 1;
            loco.PendingExternalAction = ActionEncoding.Decode(act);
            const float dt = 1f / 64;
            loco.Think(bot, intent, field, null, bot.ViewAngles, Api.Clock.Time, dt, 360, false);
            Assert.True(loco.Traversal.LastRunwaySafe);
            MovementInput Shot()
            {
                loco.MovementWeapons = default;
                MovementInput cmd = default;
                loco.MovementWeapons.Tick(brain, field, intent, Api.Clock.Time, dt,
                    BotMovementGrade.Speedrunner, default, ref cmd);
                return cmd;
            }
            Assert.True(Shot().ButtonAttack2);
            intent.CarryingFlag = true;
            Assert.False(Shot().ButtonAttack2);
            intent.CarryingFlag = false;
            bot.Health = 54;
            Assert.False(Shot().ButtonAttack2);
            bot.Health = 55;
            bot.SetResource(ResourceType.Armor, 44);
            Assert.False(Shot().ButtonAttack2);
            bot.SetResource(ResourceType.Armor, 45);
            using var traces = new TraceProbe();
            Assert.True(Shot().ButtonAttack2);
            Assert.Equal(560, traces.MaxHorizontal);
            traces.BlockPoint = true;
            Assert.False(Shot().ButtonAttack2);
            traces.BlockPoint = false;
            traces.Count = 0;
            bot.OwnedWeaponSet.Remove(NeuralObservation.MovementWeaponAt(1)!);
            Assert.False(Shot().ButtonAttack2);
            Assert.Equal(0, traces.Count);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void RescueIgnoresSafeTallDropsAndUnrelatedRockets()
    {
        var env = Create(18);
        try
        {
            float[] obs = new float[608];
            env.Reset(obs);
            var brain = env.AgentBrain(0);
            var bot = brain.Bot;
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.WeaponMovementAllowed = true;
            MovementWeaponController controller = default;
            MovementInput Tick()
            {
                MovementInput cmd = default;
                controller.Tick(brain, field, intent, Api.Clock.Time, 1f / 64,
                    BotMovementGrade.Speedrunner, default, ref cmd);
                return cmd;
            }
            Vector3 start = bot.Origin;
            bot.Origin = new(200, 0, 424);
            Assert.False(Tick().ButtonAttack1);
            bot.Origin = start;
            for (int i = 0; i < 3; i++) Assert.False(Tick().ButtonAttack1);
            Assert.True(Tick().ButtonAttack1);
            var slot = bot.WeaponState(new WeaponSlot(0));
            controller = default;
            slot.LastRocket = new Entity { Owner = bot, ClassName = "rocket" };
            var blocked = Tick();
            Assert.False(blocked.ButtonAttack1 || blocked.ButtonAttack2);
            slot.LastRocket = null;
            env.Step(Actions(18), obs, new float[1], new byte[1], new byte[1]);
            Assert.NotNull(slot.LastRocket);
            slot.LastRocket = new Entity { Owner = bot, ClassName = "rocket" };
            env.Step(Actions(18), obs, new float[1], new byte[1], new byte[1]);
            Assert.Equal(0, brain.Locomotor!.MovementWeapons.Detonations);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void PolicyControlsLaunchTimingAndPitch()
    {
        var env = Create(17);
        try
        {
            float[] obs = new float[608], act = Actions(17), reward = new float[1];
            byte[] done = new byte[1], trunc = new byte[1];
            env.Reset(obs);
            var brain = env.AgentBrain(0);
            // Test policy timing inside the launch radius so the distance gate cannot mask a bad action.
            brain.Bot.Origin += Vector3.UnitX * 64;
            act[3] = 0;
            env.Step(act, obs, reward, done, trunc);
            Assert.False(brain.LastInput.ButtonAttack1);
            act[3] = 1;
            act[5] = 2;
            env.Step(act, obs, reward, done, trunc);
            Assert.False(brain.LastInput.ButtonAttack1);
            act[5] = 1;
            act[7] = -1;
            env.Step(act, obs, reward, done, trunc);
            Assert.True(brain.LastInput.ButtonAttack1);
            Assert.Equal(86, brain.LastInput.ViewAngles.X);
            foreach (float pitch in new[] { 71f, 56f, 41f, 26f, 22f })
            {
                env.Step(act, obs, reward, done, trunc);
                Assert.Equal(pitch, brain.LastInput.ViewAngles.X, 3);
                Assert.Equal(pitch, brain.Locomotor!.Traversal.LastPitch, 3);
            }
        }
        finally { env.Shutdown(); }
    }

    [Theory]
    [InlineData(360)]
    [InlineData(340)]
    [InlineData(0)]
    public void SpeedrunnerLaunchAndStraightaway(float start)
    {
        var env = Create(16, seed: 22);
        try
        {
            env.Reset(new float[608]);
            var bot = env.AgentPlayer(0);
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos);
            intent.Urgency = 1;
            var ribbon = new Vector3[3];
            intent.PrecomputedRibbonPoints = ribbon;
            var tuning = BotDifficultyProfile.GetMovementTuning(BotMovementGrade.Speedrunner);
            var action = NeuralAction.Neutral;
            action.MoveForward = 1;
            bot.Velocity = new(start, 0, 0);
            Assert.True(bot.OnGround);
            TraversalState state = default;
            TraversalController.Reset(ref state, bot);
            Vector3 view = default, move = default;
            const float dt = 1f / 64;
            var physics = new PlayerPhysics();
            int firstJump = -1, diagonals = 0;
            float peak = 0, lateral = 0;
            for (int i = 0; i < 450; i++)
            {
                bool jump = false;
                if (i % 4 == 0)
                {
                    for (int j = 0; j < ribbon.Length; j++)
                        ribbon[j] = new(bot.Origin.X + 200 * (j + 1), 0, 24);
                    intent.CorridorA = ribbon[0];
                    intent.CorridorB = ribbon[1];
                    TraversalController.BeginDecision(ref state, bot, intent, action, Vector3.UnitX, view, field,
                        i * dt, 360, false, false, false, false, false, false, movementTuning: tuning);
                }
                int priorSide = state.StrafeSide, priorTicks = state.SideTicks;
                float yaw = view.Y;
                TraversalController.AdvanceTick(ref state, bot, field, dt, i * dt, 360, true, true, false, false,
                    ref view, ref move, ref jump, movementTuning: tuning);
                Assert.InRange(MathF.Abs(TraversalController.WrapAngle180(view.Y - yaw)), 0, 5.001f);
                if (priorSide != 0 && priorTicks < 8 && state.StrafeSide != 0
                    && Vector3.Dot(Vector3.Normalize(new(bot.Velocity.X, bot.Velocity.Y, 0)), state.RouteDirection) >= 0.96f)
                    Assert.Equal(priorSide, state.StrafeSide);
                if (move.X == 360 && MathF.Abs(move.Y) == 360) diagonals++;
                if (jump && firstJump < 0) firstJump = i;
                bot.ViewAngles = view;
                physics.Move(bot, new MovementInput { MoveValues = move, ViewAngles = view, ButtonJump = jump, FrameTime = dt });
                peak = MathF.Max(peak, new Vector2(bot.Velocity.X, bot.Velocity.Y).Length());
                lateral = MathF.Max(lateral, MathF.Abs(bot.Origin.Y));
                if (i == 0 && start == 360) Assert.True(!bot.OnGround && bot.Velocity.Z > 0);
            }
            output.WriteLine($"start={start} jumpTick={firstJump} peak={peak:F2} lateral={lateral:F2} diagonals={diagonals}");
            Assert.InRange(firstJump, 0, start >= 355 ? 0 : start >= 120 ? 4 : 12);
            Assert.True(peak > 850 && diagonals > 0 && lateral <= 30);
        }
        finally { env.Shutdown(); }
    }

    [Theory]
    [InlineData(BotMovementGrade.Pro)]
    [InlineData(BotMovementGrade.Speedrunner)]
    public void LaunchCannotHoldJumpBeyondFourGroundedTicks(BotMovementGrade grade)
    {
        var env = Create(16);
        try
        {
            env.Reset(new float[608]);
            var bot = env.AgentPlayer(0);
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos);
            intent.Urgency = 1;
            var tuning = BotDifficultyProfile.GetMovementTuning(grade);
            var action = NeuralAction.Neutral;
            action.MoveForward = 1;
            bot.Velocity = new(340, 0, 0);
            TraversalState state = default;
            TraversalController.Reset(ref state, bot);
            Vector3 view = default, move = default;
            const float dt = 1f / 64;
            for (int tick = 0; tick <= 4; tick++)
            {
                bool jump = false;
                TraversalController.BeginDecision(ref state, bot, intent, action, Vector3.UnitX, view, field,
                    tick * dt, 360, false, false, false, false, false, false, movementTuning: tuning);
                TraversalController.AdvanceTick(ref state, bot, field, dt, tick * dt, 360, true, true, false, false,
                    ref view, ref move, ref jump, movementTuning: tuning);
                Assert.True(state.LastRunwaySafe);
                Assert.Equal(tick == 4, jump);
            }
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void LiveSpeedrunnerCarvesAroundTheBend()
    {
        var env = Create(16, seed: 2);
        try
        {
            env.Reset(new float[608]);
            var bot = env.AgentPlayer(0);
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos);
            intent.Urgency = 1;
            intent.PrecomputedRibbonPoints = new Vector3[NeuralObservation.RouteSamples];
            intent.PrecomputedRibbonHazards = new float[NeuralObservation.RouteSamples];
            intent.PrecomputedRibbonExtra = new float[NeuralObservation.RibbonExtraFloats];
            var tuning = BotDifficultyProfile.GetMovementTuning(BotMovementGrade.Speedrunner);
            var action = NeuralAction.Neutral;
            action.MoveForward = 1;
            TraversalState state = default;
            TraversalController.Reset(ref state, bot);
            Vector3 view = default, move = default;
            var physics = new PlayerPhysics();
            int carving = 0;
            float minCorner = float.PositiveInfinity;
            const float dt = 1f / 64;
            for (int i = 0; i < 700 && bot.Origin.Y < 1000; i++)
            {
                intent.Route.SampleCompositeCorridorAndRibbon(bot.Origin, null, 320, NeuralObservation.RouteSpacing,
                    intent.PrecomputedRibbonPoints, intent.PrecomputedRibbonHazards, intent.PrecomputedRibbonExtra,
                    out intent.CorridorA, out intent.CorridorB, out _, !bot.OnGround);
                var near = intent.CorridorA - bot.Origin;
                near.Z = 0;
                TraversalController.BeginDecision(ref state, bot, intent, action, Vector3.Normalize(near), view, field,
                    i * dt, 360, false, false, false, false, false, false, movementTuning: tuning);
                bool jump = false;
                TraversalController.AdvanceTick(ref state, bot, field, dt, i * dt, 360, true, true, false, false,
                    ref view, ref move, ref jump, movementTuning: tuning);
                bot.ViewAngles = view;
                physics.Move(bot, new MovementInput { MoveValues = move, ViewAngles = view, ButtonJump = jump, FrameTime = dt });
                if (bot.Origin.Y is > 100 and < 900)
                {
                    minCorner = MathF.Min(minCorner, new Vector2(bot.Velocity.X, bot.Velocity.Y).Length());
                    if (!bot.OnGround && state.Carving && move == new Vector3(360, 0, 0)) carving++;
                }
            }
            output.WriteLine($"carving={carving} minCorner={minCorner:F2} end={bot.Origin}");
            Assert.True(carving > 20 && minCorner > 600 && bot.Origin.Y >= 1000 && bot.Velocity.Y > 300);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void SpeedShapingStartsBelowNormalBhopSpeedsAndSaturatesAt880()
    {
        Assert.Equal(0, TrainingEnv.SpeedCorridorGain(420));
        Assert.Equal(0.25f, TrainingEnv.SpeedCorridorGain(535));
        Assert.Equal(0.5f, TrainingEnv.SpeedCorridorGain(650));
        Assert.Equal(1, TrainingEnv.SpeedCorridorGain(880));
        Assert.Equal(1, TrainingEnv.SpeedCorridorGain(1000));
    }

    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    public void LaunchBonusIsImmediateOneShotAndSeparateFromLanding(int stage)
    {
        var env = Create(stage);
        try
        {
            float[] obs = new float[608], act = Actions(stage), reward = new float[1];
            byte[] done = new byte[1], trunc = new byte[1];
            env.Reset(obs);
            var p = env.AgentPlayer(0);
            int launch = -1;
            bool landed = false;
            for (int tick = 0; tick < 180 && done[0] == 0; tick++)
            {
                env.Step(act, obs, reward, done, trunc);
                if (launch < 0 && p.Velocity.Z > (stage == 17 ? 400 : 100))
                {
                    launch = tick;
                    Assert.InRange(reward[0], 2.7f, 3.1f);
                }
                else if (launch >= 0 && tick == launch + 1)
                {
                    Assert.True(p.Velocity.Z > 100);
                    Assert.True(reward[0] < 1);
                }
                else if (launch >= 0 && p.OnGround)
                {
                    Assert.True(reward[0] >= 11);
                    landed = true;
                    break;
                }
            }
            Assert.True(landed);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void UnsafeOptionalHopCannotCancelValidatedBlasterJump()
    {
        var env = Create(17);
        try
        {
            env.Reset(new float[608]);
            var brain = env.AgentBrain(0);
            var bot = brain.Bot;
            var loco = brain.Locomotor!;
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos, allowBlasterClimb: true);
            Assert.True(intent.Route.InspectImmediateBlasterClimb(bot.Origin, out var launch, out _, out _));
            const float dt = 1f / 64;
            // Create a genuine optional-hop veto over the far edge, then exercise the
            // same final command arbitration with a validated launch at the lower lip.
            bot.Origin = new(800, 0, 264);
            bot.Velocity = new(500, 0, 0);
            var unsafeIntent = MoveIntent.Idle(new(864, 0, 264));
            unsafeIntent.WeaponMovementAllowed = false;
            unsafeIntent.Route = NavDistanceField.Build(field, unsafeIntent.GoalPos);
            loco.PendingExternalAction = new NeuralAction { Jump = true, MoveForward = 1, WeaponSelect = -1 };
            var cmd = loco.Think(bot, unsafeIntent, field, null, default, Api.Clock.Time, dt, 360, false);
            Assert.True(loco.CancelFinalJump);
            bot.Origin = launch;
            bot.Velocity = default;
            loco.MovementWeapons.Tick(brain, field, intent, Api.Clock.Time, dt, BotMovementGrade.Speedrunner, default, ref cmd);
            Assert.True(loco.LastUnsafeHopCancelled);
            Assert.True(cmd.ButtonAttack1 && cmd.ButtonJump && loco.MovementWeapons.Claimed);
            Assert.False(loco.CancelFinalJump);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void BlasterChecksBothSweepsFromOffsetAndPreservesApproachJump()
    {
        var env = Create(17);
        try
        {
            env.Reset(new float[608]);
            var brain = env.AgentBrain(0);
            var bot = brain.Bot;
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos, allowBlasterClimb: true);
            Assert.True(intent.Route.InspectImmediateBlasterClimb(bot.Origin, out var launch, out _, out _));
            MovementInput Shot()
            {
                MovementInput cmd = new() { ButtonJump = true, ButtonAttack1 = true };
                MovementWeaponController controller = default;
                controller.Tick(brain, field, intent, Api.Clock.Time, 1f / 64, BotMovementGrade.Pro, default, ref cmd);
                return cmd;
            }
            var approach = Shot();
            Assert.True(approach.ButtonJump && !approach.ButtonAttack1);
            bot.Origin = launch - Vector3.UnitX * 30;
            using var traces = new TraceProbe();
            traces.BlockVertical = true;
            Assert.False(Shot().ButtonAttack1);
            traces.BlockVertical = false;
            traces.BlockHorizontal = true;
            Assert.False(Shot().ButtonAttack1);
            Assert.Equal(bot.Origin.X, traces.HorizontalStart.X);
            traces.BlockHorizontal = false;
            Assert.True(Shot().ButtonAttack1);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void RescueCapsFailedScansAndUsesContactDamageBehindBot()
    {
        var env = Create(18);
        try
        {
            env.Reset(new float[608]);
            var brain = env.AgentBrain(0);
            var bot = brain.Bot;
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            MovementWeaponController controller = default;
            MovementInput Tick()
            {
                MovementInput cmd = default;
                controller.Tick(brain, field, intent, Api.Clock.Time, 1f / 64, BotMovementGrade.Speedrunner, default, ref cmd);
                return cmd;
            }
            using var traces = new TraceProbe { BlockHorizontal = true };
            Assert.False(Tick().ButtonAttack1);
            Assert.Equal(8, traces.Count);
            for (int i = 0; i < 3; i++) Assert.False(Tick().ButtonAttack1);
            Assert.Equal(8, traces.Count);
            traces.BlockHorizontal = false;
            traces.BlockPoint = true;
            bot.SetResource(ResourceType.Armor, 0);
            bot.Health = 53;
            Assert.False(Tick().ButtonAttack1);
            Assert.Equal(64, traces.PointLength, 3);
            bot.Health = 54;
            Assert.True(Tick().ButtonAttack1);
            controller = default;
            Cvars.Set("g_balance_selfdamagepercent", "1");
            Assert.False(Tick().ButtonAttack1);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void RescueDoesNotDetonateOlderCombatRocketOutsideSlot()
    {
        var env = Create(18);
        try
        {
            float[] obs = new float[608], act = Actions(18), reward = new float[1];
            byte[] done = new byte[1], trunc = new byte[1];
            env.Reset(obs);
            env.Step(act, obs, reward, done, trunc);
            var bot = env.AgentPlayer(0);
            var rescue = bot.WeaponState(new WeaponSlot(0)).LastRocket!;
            Assert.NotNull(rescue);
            Entity combat = Api.Entities.Spawn();
            combat.Owner = bot;
            combat.ClassName = "rocket";
            combat.NetName = rescue.NetName;
            env.Step(act, obs, reward, done, trunc);
            Assert.False(env.AgentBrain(0).LastInput.ButtonAttack2);
            Assert.NotEqual(DeadFlag.Dying, combat.DeadState);
        }
        finally { env.Shutdown(); }
    }

    [Fact]
    public void ClaimedRescueMayTurnAroundWithoutSpinClamp()
    {
        var env = Create(18);
        try
        {
            env.Reset(new float[608]);
            var bot = env.AgentPlayer(0);
            var brain = new BotBrain(bot, skill: 10) { Locomotor = env.AgentBrain(0).Locomotor };
            Assert.False(brain.IsTrainingOrBench);
            bot.ViewAngles = default;
            brain.BoundNeuralPitchAfterPhysics();
            bot.ViewAngles = new(0, 100, 0);
            brain.BoundNeuralPitchAfterPhysics();
            brain.Locomotor!.MovementWeapons.Claimed = true;
            bot.ViewAngles = new(0, 279, 0);
            brain.BoundNeuralPitchAfterPhysics();
            Assert.Equal(279, bot.ViewAngles.Y);
        }
        finally { env.Shutdown(); }
    }

    private sealed class TraceProbe : IEngineServices, ITraceService, IDisposable
    {
        private readonly IEngineServices _inner = Api.Services;
        public TraceProbe() => Api.Services = this;
        public void Dispose() => Api.Services = _inner;
        public ITraceService Trace => this;
        public IEntityService Entities => _inner.Entities;
        public ICvarService Cvars => _inner.Cvars;
        public ISoundService Sound => _inner.Sound;
        public IModelService Models => _inner.Models;
        public IGameClock Clock => _inner.Clock;
        public int PointContents(Vector3 point) => _inner.Trace.PointContents(point);
        public bool CheckPvs(Vector3 a, Vector3 b) => _inner.Trace.CheckPvs(a, b);

        public bool BlockVertical, BlockHorizontal, BlockPoint;
        public Vector3 HorizontalStart;
        public int Count;
        public float MaxHorizontal, PointLength;
        TraceResult ITraceService.Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end,
            MoveFilter filter, Entity? ignore)
        {
            Count++;
            bool point = mins == maxs;
            float horizontal = new Vector2(end.X - start.X, end.Y - start.Y).Length();
            if (point) PointLength = Vector3.Distance(start, end);
            else if (horizontal > 0)
            {
                HorizontalStart = start;
                MaxHorizontal = MathF.Max(MaxHorizontal, horizontal);
            }
            if (point ? BlockPoint : horizontal > 0 ? BlockHorizontal : BlockVertical)
                return new TraceResult { Fraction = 0.5f };
            return _inner.Trace.Trace(start, mins, maxs, end, filter, ignore);
        }
    }

    [Fact]
    public void CoordinatedTraversalDoesNotAllocate()
    {
        var env = Create(16);
        try
        {
            env.Reset(new float[608]);
            var bot = env.AgentPlayer(0);
            var field = env.World!.Bots.Neural!.Field!;
            var intent = MoveIntent.Idle(env.AgentTarget(0));
            intent.Route = NavDistanceField.Build(field, intent.GoalPos);
            intent.PrecomputedRibbonPoints = new Vector3[] { new(200, 0, 24), new(400, 0, 24), new(600, 0, 24) };
            var tuning = BotDifficultyProfile.GetMovementTuning(BotMovementGrade.Speedrunner);
            var action = NeuralAction.Neutral;
            action.MoveForward = 1;
            bot.Flags &= ~EntFlags.OnGround;
            bot.GroundEntity = null;
            bot.Velocity = new(700, 0, 0);
            TraversalState state = default;
            TraversalController.Reset(ref state, bot);
            Vector3 view = default, move = default;
            const float dt = 1f / 64;
            long before = 0;
            for (int i = 0; i < 1024; i++)
            {
                if (i == 64) before = GC.GetAllocatedBytesForCurrentThread();
                bool jump = false;
                if (i % 4 == 0)
                    TraversalController.BeginDecision(ref state, bot, intent, action, Vector3.UnitX, view, field,
                        i * dt, 360, false, false, false, false, false, false, movementTuning: tuning);
                TraversalController.AdvanceTick(ref state, bot, field, dt, i * dt, 360, true, true, false, false,
                    ref view, ref move, ref jump, movementTuning: tuning);
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.True(state.LastRunwaySafe);
        }
        finally { env.Shutdown(); }
    }
}
