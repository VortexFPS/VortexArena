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

    [Theory]
    [InlineData(16, 1)]
    [InlineData(16, 2)]
    [InlineData(16, 3)]
    [InlineData(17, 1)]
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
            float previousYaw = 0, previousSpeed = 0, minCorner = float.PositiveInfinity;
            int carving = 0, diagonals = 0, ticks = 0;
            for (int i = 0; i < 1000 && done[0] == 0 && trunc[0] == 0; i++)
            {
                env.Step(act, obs, reward, done, trunc);
                ticks++;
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
                    if (cmd.MoveValues.X == 360 && MathF.Abs(cmd.MoveValues.Y) == 360) diagonals++;
                    if (seed == 2 && p.Origin.Y is > 100 and < 900)
                    {
                        minCorner = MathF.Min(minCorner, speed);
                        if (!p.OnGround && loco.Traversal.Carving && cmd.MoveValues == new Vector3(360, 0, 0))
                            carving++;
                    }
                }
                if (stage == 17 && i == 0)
                {
                    Assert.True(cmd.ButtonJump && cmd.ButtonAttack1);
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
                $"carveTicks={carving} minCorner={(carving == 0 ? 0 : minCorner):F1} diagonals={diagonals} spins={camera.Spin360Count} " +
                $"extreme={camera.PitchUp60Ticks + camera.PitchDown60Ticks} end={p.Origin}");
            Assert.Equal(1, env.OutcomeCounts().Arrived);
            Assert.True(p.Health > 0);
            Assert.Equal(0, camera.Spin360Count);
            if (stage == 16)
            {
                Assert.Equal(0, camera.PitchUp60Ticks + camera.PitchDown60Ticks);
                if (seed == 1)
                {
                    Assert.InRange(launch, 385, 390);
                    Assert.True(peak >= 850 && lateral <= 30 && diagonals > 0);
                }
                if (seed == 2)
                {
                    Assert.True(carving > 20 && minCorner > 600);
                    Assert.True(p.Velocity.Y > 300);
                }
            }
            if (stage == 17)
            {
                Assert.True(p.OnGround && vertical > 800 && height > 480);
                Assert.InRange(p.Origin.Z, 264, 265);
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

    [Fact]
    public void DirectedClimbIsCapabilitySpecificAndNeverSerialized()
    {
        var env = Create(17);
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
            Assert.Equal(240, dz);
            Assert.True(new Vector2(b.X - a.X, b.Y - a.Y).Length() <= 192);
            Assert.Equal(1.35f * Vector3.Distance(a, b) + 140, climb.DistanceAt(a) - climb.DistanceAt(b), 2);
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
                    env.Step(act, obs, rewards, done, trunc);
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
            for (int i = 0; i < 6; i++) env.Step(act, obs, reward, done, trunc);
            Assert.InRange(brain.LastInput.ViewAngles.X, -22, 22);
        }
        finally { env.Shutdown(); }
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
