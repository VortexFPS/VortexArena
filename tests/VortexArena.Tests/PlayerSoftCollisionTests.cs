using System.Numerics;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Soft player collision (PORT EXTENSION <c>sv_player_softcollision</c>): the movement-hull pass-through
/// (<see cref="MoveFilter.NoPlayers"/> — players slip through each other, monsters/world still clip) and the
/// server's post-move <see cref="PlayerSeparation"/> pass (overlapping bodies slide apart horizontally until
/// they rest side by side). Touches the ambient <see cref="Api"/> globals → serialized collection.
/// </summary>
[Collection("GlobalState")]
public class PlayerSoftCollisionTests
{
    private static readonly Vector3 HullMins = new(-16f, -16f, -24f);
    private static readonly Vector3 HullMaxs = new(16f, 16f, 45f);

    private static Entity SpawnBody(EngineServices svc, Vector3 origin, EntFlags flags = EntFlags.Client)
    {
        Entity e = svc.EntityTable.Spawn();
        e.Origin = origin;
        e.Mins = HullMins;
        e.Maxs = HullMaxs;
        e.Solid = Solid.SlideBox;
        e.Flags |= flags;
        svc.EntityTable.LinkEdict(e);
        return e;
    }

    // =============================================================================================
    // MoveFilter.NoPlayers — the trace-level pass-through
    // =============================================================================================

    [Fact]
    public void NoPlayers_Filter_Skips_Players_But_Normal_Clips_Them()
    {
        var svc = new EngineServices(new CollisionWorld()); // empty world — only the entity sweep can clip
        Api.Services = svc;

        Entity mover = SpawnBody(svc, new Vector3(0, 0, 0));
        SpawnBody(svc, new Vector3(64, 0, 0)); // another player straight ahead

        // Stock filter: the other player's body blocks the hull move.
        TraceResult solid = svc.TraceImpl.Trace(mover.Origin, HullMins, HullMaxs,
            mover.Origin + new Vector3(128, 0, 0), MoveFilter.Normal, mover);
        Assert.True(solid.Fraction < 1f);

        // Soft-collision filter: the player never blocks — the move completes.
        TraceResult soft = svc.TraceImpl.Trace(mover.Origin, HullMins, HullMaxs,
            mover.Origin + new Vector3(128, 0, 0), MoveFilter.NoPlayers, mover);
        Assert.Equal(1f, soft.Fraction);
    }

    [Fact]
    public void NoPlayers_Filter_Still_Clips_Monsters()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;

        Entity mover = SpawnBody(svc, new Vector3(0, 0, 0));
        // A monster is SLIDEBOX + FL_MONSTER (no FL_CLIENT) — soft collision must NOT walk through it.
        SpawnBody(svc, new Vector3(64, 0, 0), flags: EntFlags.Monster);

        TraceResult tr = svc.TraceImpl.Trace(mover.Origin, HullMins, HullMaxs,
            mover.Origin + new Vector3(128, 0, 0), MoveFilter.NoPlayers, mover);
        Assert.True(tr.Fraction < 1f);
    }

    // =============================================================================================
    // PlayerSeparation — the post-move push-apart pass
    // =============================================================================================

    private const float Dt = 1f / 72f; // server tick

    private static void RunTicks(EngineServices svc, Entity[] players, int ticks)
    {
        for (int t = 0; t < ticks; t++)
            PlayerSeparation.Run(players, Dt, svc.EntityTable.LinkEdict);
    }

    [Fact]
    public void Overlapping_Players_Slide_Apart_And_Settle_Adjacent()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;

        Entity a = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity b = SpawnBody(svc, new Vector3(4, 0, 0)); // deep overlap along X

        RunTicks(svc, new[] { a, b }, 300); // plenty — settles in ~1s of sim time

        float sep = System.MathF.Abs(b.Origin.X - a.Origin.X);
        Assert.True(sep >= 32f - 0.01f, $"hulls still overlap: X separation {sep}");   // 32 = hull width
        Assert.True(sep <= 33f, $"overshot past contact: X separation {sep}");         // ease-out, no fling
        // Symmetric: both bodies moved, the pair midpoint stays put.
        Assert.Equal(4f, a.Origin.X + b.Origin.X, 2);
        // Horizontal-only: nobody gets boosted vertically, and the off-axis stays put.
        Assert.Equal(0f, a.Origin.Z); Assert.Equal(0f, b.Origin.Z);
        Assert.Equal(0f, a.Origin.Y, 3); Assert.Equal(0f, b.Origin.Y, 3);
    }

    [Fact]
    public void Fully_Colocated_Players_Resolve_Deterministically()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;

        Entity a = SpawnBody(svc, new Vector3(100, 100, 0));
        Entity b = SpawnBody(svc, new Vector3(100, 100, 0)); // telefrag-style: same spot

        RunTicks(svc, new[] { a, b }, 300);

        // Separated on SOME horizontal axis (the pair-keyed tiebreak direction), never vertically.
        float dx = System.MathF.Abs(b.Origin.X - a.Origin.X);
        float dy = System.MathF.Abs(b.Origin.Y - a.Origin.Y);
        Assert.True(dx >= 32f - 0.01f || dy >= 32f - 0.01f, $"still co-located: dx={dx} dy={dy}");
        Assert.Equal(0f, a.Origin.Z); Assert.Equal(0f, b.Origin.Z);
    }

    [Fact]
    public void Separation_Respects_The_Cvar_Off_Switch()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision", "0");

        Entity a = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity b = SpawnBody(svc, new Vector3(4, 0, 0));

        RunTicks(svc, new[] { a, b }, 50);

        Assert.Equal(0f, a.Origin.X); // stock mode: bodies are solid, the pass never moves anyone
        Assert.Equal(4f, b.Origin.X);
    }

    [Fact]
    public void Dead_And_NonPlayer_Bodies_Are_Left_Alone()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;

        Entity a = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity corpse = SpawnBody(svc, new Vector3(4, 0, 0));
        corpse.DeadState = DeadFlag.Dead;

        RunTicks(svc, new[] { a, corpse }, 50);

        Assert.Equal(0f, a.Origin.X);      // a dead body neither pushes nor gets pushed
        Assert.Equal(4f, corpse.Origin.X);
    }

    [Fact]
    public void Fast_Crossing_Is_Barely_Deflected()
    {
        // The user-facing promise: running THROUGH someone at speed is a slip, not a shove. One tick of
        // overlap displaces each body by at most pushspeed*dt/2 ≈ 1u — negligible against a 360 u/s sprint.
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;

        Entity a = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity b = SpawnBody(svc, new Vector3(4, 0, 0));

        PlayerSeparation.Run(new[] { a, b }, Dt, svc.EntityTable.LinkEdict); // ONE tick of contact

        float moved = System.MathF.Abs(a.Origin.X);
        Assert.True(moved > 0f, "overlap should nudge");
        Assert.True(moved <= PlayerSeparation.DefaultPushSpeed * Dt, $"one tick moved {moved}u — too strong");
    }

    [Fact]
    public void ServerDefaultsRegisterSoftCollisionCvarsWith250PushSpeed()
    {
        var cvars = new CvarService();
        VortexArena.Server.Cvars.RegisterDefaultsInto(cvars);

        Assert.True(cvars.Has("sv_player_softcollision"));
        Assert.True(cvars.Has("sv_player_softcollision_pushspeed"));
        Assert.True(cvars.Has("sv_player_softcollision_slowdown"));
        Assert.Equal(1f, cvars.GetFloat("sv_player_softcollision"));
        Assert.Equal(250f, cvars.GetFloat("sv_player_softcollision_pushspeed"));
        Assert.Equal(0f, cvars.GetFloat("sv_player_softcollision_slowdown"));
        Assert.Equal(250f, PlayerSeparation.DefaultPushSpeed);
        Assert.Equal(0f, PlayerSeparation.DefaultSlowdown);
    }

    [Fact]
    public void PushSpeed_ConsoleChangesApplyOnNextTick_WithoutChangingVelocity()
    {
        const string name = "sv_player_softcollision_pushspeed";
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        VortexArena.Server.Cvars.RegisterDefaults();
        var console = new ConfigInterpreter(svc.CvarsImpl, _ => null);
        var a = SpawnBody(svc, Vector3.Zero);
        var b = SpawnBody(svc, new Vector3(4, 0, 0));
        var players = new[] { a, b };
        a.Velocity = new Vector3(900, 0, 120);

        console.ExecuteLine($"{name} 0");
        RunTicks(svc, players, 1);
        Assert.Equal(4f, b.Origin.X - a.Origin.X);

        console.ExecuteLine($"{name} 72");
        RunTicks(svc, players, 1);
        Assert.Equal(5f, b.Origin.X - a.Origin.X, 4);

        console.ExecuteLine($"cvar_reset {name}");
        Assert.Equal("250", svc.CvarsImpl.GetString(name));
        RunTicks(svc, players, 1);
        Assert.Equal(5f + 250f * Dt, b.Origin.X - a.Origin.X, 4);
        Assert.Equal(new Vector3(900, 0, 120), a.Velocity);
        Assert.Equal(Vector3.Zero, b.Velocity);
    }

    [Fact]
    public void Frozen_Player_Stays_Put_And_NonFinite_PushSpeed_Falls_Back_Safely()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision_pushspeed", "NaN");

        Entity frozen = SpawnBody(svc, new Vector3(0, 0, 0));
        frozen.FrozenStat = 1;
        Entity free = SpawnBody(svc, new Vector3(4, 0, 0));

        RunTicks(svc, new[] { frozen, free }, 100);

        Assert.Equal(0f, frozen.Origin.X);
        Assert.True(float.IsFinite(free.Origin.X) && free.Origin.X >= 32f - 0.01f,
            $"free body should absorb push without NaN: {free.Origin.X}");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("0.0", false)]
    [InlineData("00", false)]
    public void Numeric_Cvar_Semantics_Agree_Across_MoveVars_Physics_And_Separation(string? value, bool expectedEnabled)
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        if (value is not null)
            Api.Cvars.Set("sv_player_softcollision", value);

        // 1. MovementParameters and replicated MoveVarsBlock must agree.
        MovementParameters mp = MovementParameters.FromCvars();
        Assert.Equal(expectedEnabled, mp.PlayerSoftCollision);

        float[] wire = VortexArena.Net.MoveVarsBlock.Capture(Api.Cvars);
        Assert.Equal(expectedEnabled, MovementParameters.FromValues(wire).PlayerSoftCollision);
        var clientSvc = new EngineServices(new CollisionWorld());
        VortexArena.Net.MoveVarsBlock.Apply(clientSvc.Cvars, wire);
        Api.Services = clientSvc;
        Assert.Equal(expectedEnabled, MovementParameters.FromCvars().PlayerSoftCollision);
        Api.Services = svc;

        // 2. PlayerSeparation must match the same numeric value.
        Entity a = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity b = SpawnBody(svc, new Vector3(4, 0, 0));
        RunTicks(svc, new[] { a, b }, 30);
        if (expectedEnabled)
            Assert.True(System.MathF.Abs(b.Origin.X - a.Origin.X) > 4.5f, "soft collision ON should separate");
        else
            Assert.Equal(4f, b.Origin.X - a.Origin.X, 4);

        // 3. PlayerPhysics movement must honor the same numeric value (and pass through or clip another player).
        Entity mover = SpawnBody(svc, new Vector3(0, 200, 0));
        mover.MoveType = MoveType.Walk;
        mover.Velocity = new Vector3(320f, 0f, 0f);
        SpawnBody(svc, new Vector3(40, 200, 0)); // blocking player directly ahead (32u wide => contact at x=8)

        var physics = new PlayerPhysics();
        var input = new MovementInput { MoveValues = new Vector3(360f, 0f, 0f), FrameTime = Dt };
        for (int t = 0; t < 12; t++)
            physics.Move(mover, input);

        if (expectedEnabled)
            Assert.True(mover.Origin.X > 16f, $"soft collision ON should slip past player, x={mover.Origin.X}");
        else
            Assert.True(mover.Origin.X < 9f, $"soft collision OFF ({value}) should clip player, x={mover.Origin.X}");
    }

    [Fact]
    public void WaterJump_Ignores_Other_Players_Under_SoftCollision_But_Still_Jumps_World_Ledge()
    {
        // Build a water basin with top at z=20 (origin z=0 => waist z=8 underwater, eyes z=35 above => WaterLevelSwimming=2)
        // and a solid ledge at x=120..180, z=-64..20 (solid at waist z=8, open at eye z=45).
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-256, -256, -128), new Vector3(256, 256, 20), SuperContents.Water));
        world.AddBrush(Brush.FromBox(new Vector3(120, -64, -128), new Vector3(180, 64, 20), SuperContents.Solid));
        world.BuildGrid();
        var svc = new EngineServices(world);
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision", "1");

        var physics = new PlayerPhysics();
        var input = new MovementInput { MoveValues = new Vector3(360f, 0f, 0f), ButtonJump = false, FrameTime = Dt };

        // Case 1: another player stands directly in front of the swimmer at x=20 (waist probe reaches 24u).
        Entity swimmer = SpawnBody(svc, new Vector3(0, 0, 0));
        swimmer.MoveType = MoveType.Walk;
        swimmer.ViewOfs = PlayerPhysics.StandViewOfs;
        swimmer.Angles = Vector3.Zero;
        SpawnBody(svc, new Vector3(20, 0, -20)); // waist-high torso, open above eye

        physics.Move(swimmer, input);
        Assert.Equal(2, swimmer.WaterLevel);
        Assert.Equal(0, (int)(swimmer.Flags & EntFlags.WaterJump));

        // Case 2: same swimmer facing the real world ledge at x=120 (within 24u probe from x=104).
        Entity ledgeSwimmer = SpawnBody(svc, new Vector3(104, 0, 0));
        ledgeSwimmer.MoveType = MoveType.Walk;
        ledgeSwimmer.ViewOfs = PlayerPhysics.StandViewOfs;
        ledgeSwimmer.Angles = Vector3.Zero;

        physics.Move(ledgeSwimmer, input);
        Assert.Equal(2, ledgeSwimmer.WaterLevel);
        Assert.True((ledgeSwimmer.Flags & EntFlags.WaterJump) != 0, "real world ledge must still trigger water jump");
        Assert.True(ledgeSwimmer.Velocity.Z > 200f, $"water jump should launch upward (225 - 1 tick gravity), got {ledgeSwimmer.Velocity.Z}");
    }

    // =============================================================================================
    // High-speed pass-through slowdown (sv_player_softcollision_slowdown)
    // =============================================================================================

    [Fact]
    public void Slowdown_DirectPass_TrimsExcessAboveRunningPace_LeavesStationaryAndJumpAlone()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision", "1");
        Api.Cvars.Set("sv_player_softcollision_pushspeed", "250");
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");

        // 900 u/s direct pass at 360 running pace → 846 u/s, vertical jump velocity preserved.
        Entity fast = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity still = SpawnBody(svc, new Vector3(16, 0, 0));
        fast.Velocity = new Vector3(900f, 0f, 260f);
        still.Velocity = Vector3.Zero;

        PlayerSeparation.Run(new[] { fast, still }, 1f / 64f, svc.EntityTable.LinkEdict);

        Assert.Equal(846f, fast.Velocity.X, 2);
        Assert.Equal(0f, fast.Velocity.Y, 3);
        Assert.Equal(260f, fast.Velocity.Z, 3);
        Assert.Equal(Vector3.Zero, still.Velocity);

        // 500 u/s direct pass → 486 u/s.
        var svc2 = new EngineServices(new CollisionWorld());
        Api.Services = svc2;
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");
        Entity med = SpawnBody(svc2, new Vector3(0, 0, 0));
        Entity target2 = SpawnBody(svc2, new Vector3(16, 0, 0));
        med.Velocity = new Vector3(500f, 0f, 0f);
        PlayerSeparation.Run(new[] { med, target2 }, 1f / 64f, svc2.EntityTable.LinkEdict);
        Assert.Equal(486f, med.Velocity.X, 2);

        // Normal running pace (360 u/s) → unchanged.
        var svc3 = new EngineServices(new CollisionWorld());
        Api.Services = svc3;
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");
        Entity runner = SpawnBody(svc3, new Vector3(0, 0, 0));
        Entity target3 = SpawnBody(svc3, new Vector3(16, 0, 0));
        runner.Velocity = new Vector3(360f, 0f, 0f);
        PlayerSeparation.Run(new[] { runner, target3 }, 1f / 64f, svc3.EntityTable.LinkEdict);
        Assert.Equal(360f, runner.Velocity.X, 3);
    }

    [Fact]
    public void Slowdown_GlancingPass_CostsLessThanDirectPass()
    {
        // Direct hit: y offset 0 → 846 u/s (54 u/s cost).
        // Shoulder brush: y offset 24 (out of 32 combined half-width) → 25% coverage → 886.5 u/s (13.5 u/s cost).
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");

        Entity passer = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity brushed = SpawnBody(svc, new Vector3(16, 24, 0));
        passer.Velocity = new Vector3(900f, 0f, 0f);

        PlayerSeparation.Run(new[] { passer, brushed }, 1f / 64f, svc.EntityTable.LinkEdict);

        Assert.Equal(886.5f, passer.Velocity.X, 2);
        Assert.True(passer.Velocity.X > 846f && passer.Velocity.X < 900f);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(72)]
    [InlineData(128)]
    public void Slowdown_SingleCrossing_IsTickRateIndependent_AndDoesNotRepeat(int hz)
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision_pushspeed", "250");
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");

        float dt = 1f / hz;
        Entity mover = SpawnBody(svc, new Vector3(-40f, 0f, 0f));
        Entity obstacle = SpawnBody(svc, new Vector3(0f, 0f, 0f));
        mover.Velocity = new Vector3(900f, 0f, 0f);
        var roster = new[] { mover, obstacle };

        // Step mover straight through obstacle across multiple overlapping ticks.
        int ticks = hz / 2;
        for (int t = 0; t < ticks; t++)
        {
            mover.Origin += mover.Velocity * dt;
            svc.EntityTable.LinkEdict(mover);
            PlayerSeparation.Run(roster, dt, svc.EntityTable.LinkEdict);
        }

        Assert.True(mover.Origin.X > 64f, $"mover should have cleared obstacle, x={mover.Origin.X}");
        Assert.Equal(846f, mover.Velocity.X, 2);

        // A second distinct crossing after clearing applies once more (846 → 360 + 486 * 0.9 = 797.4).
        mover.Origin = new Vector3(-40f, 0f, 0f);
        svc.EntityTable.LinkEdict(mover);
        PlayerSeparation.Run(roster, dt, svc.EntityTable.LinkEdict); // non-overlapping tick
        for (int t = 0; t < ticks; t++)
        {
            mover.Origin += mover.Velocity * dt;
            svc.EntityTable.LinkEdict(mover);
            PlayerSeparation.Run(roster, dt, svc.EntityTable.LinkEdict);
        }
        Assert.Equal(797.4f, mover.Velocity.X, 2);
    }

    [Fact]
    public void Slowdown_WorksIndependentlyOfPushSpeed_AndHandlesCrowdsAndHeadOn()
    {
        // Push speed 0 still applies slowdown without moving players apart.
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision_pushspeed", "0");
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");

        Entity mover = SpawnBody(svc, new Vector3(0, 0, 0));
        Entity b = SpawnBody(svc, new Vector3(12, 0, 0));
        Entity c = SpawnBody(svc, new Vector3(24, 0, 0));
        mover.Velocity = new Vector3(900f, 0f, 0f);

        // Crowd: mover overlaps both b and c on tick 1, then stays overlapped on ticks 2-5.
        var roster = new[] { mover, b, c };
        for (int t = 0; t < 5; t++)
            PlayerSeparation.Run(roster, 1f / 64f, svc.EntityTable.LinkEdict);

        // Trimmed once for b (900 -> 846) and once for c (846 -> 797.4); zero positional nudge.
        Assert.Equal(797.4f, mover.Velocity.X, 2);
        Assert.Equal(0f, mover.Origin.X, 4);
        Assert.Equal(12f, b.Origin.X, 4);
        Assert.Equal(24f, c.Origin.X, 4);

        // Head-on: both fast players trimmed once each.
        var svc2 = new EngineServices(new CollisionWorld());
        Api.Services = svc2;
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");
        Entity left = SpawnBody(svc2, new Vector3(0, 0, 0));
        Entity right = SpawnBody(svc2, new Vector3(16, 0, 0));
        left.Velocity = new Vector3(900f, 0f, 0f);
        right.Velocity = new Vector3(-900f, 0f, 0f);
        for (int t = 0; t < 4; t++)
            PlayerSeparation.Run(new[] { left, right }, 1f / 64f, svc2.EntityTable.LinkEdict);
        Assert.Equal(846f, left.Velocity.X, 2);
        Assert.Equal(-846f, right.Velocity.X, 2);
    }

    [Fact]
    public void Slowdown_ClampsInvalidValues_AndResetsToZero()
    {
        const string name = "sv_player_softcollision_slowdown";
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        VortexArena.Server.Cvars.RegisterDefaults();
        var console = new ConfigInterpreter(svc.CvarsImpl, _ => null);

        Entity a = SpawnBody(svc, Vector3.Zero);
        Entity b = SpawnBody(svc, new Vector3(16, 0, 0));
        a.Velocity = new Vector3(900f, 0f, 0f);

        // Default 0, negative, and NaN all leave velocity unchanged.
        foreach (string val in new[] { "0", "-0.5", "NaN" })
        {
            console.ExecuteLine($"{name} {val}");
            PlayerSeparation.Run(new[] { a, b }, 1f / 64f, svc.EntityTable.LinkEdict);
            Assert.Equal(900f, a.Velocity.X, 3);
        }

        // Values > 1 clamp to 1 (floor at running pace 360, never reversing).
        console.ExecuteLine($"{name} 5");
        PlayerSeparation.Run(new[] { a, b }, 1f / 64f, svc.EntityTable.LinkEdict);
        Assert.Equal(360f, a.Velocity.X, 2);

        console.ExecuteLine($"cvar_reset {name}");
        Assert.Equal("0", svc.CvarsImpl.GetString(name));
    }

    private sealed class FrictionlessAirStep : IMovementStep
    {
        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            state.Origin += state.Velocity * cmd.DeltaTime;
        }
    }

    [Fact]
    public void Slowdown_OnlinePredictionReconcilesSmoothly_WithoutSnapOrDoublePenalty()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        Api.Cvars.Set("sv_player_softcollision", "1");
        Api.Cvars.Set("sv_player_softcollision_pushspeed", "250");
        Api.Cvars.Set("sv_player_softcollision_slowdown", "0.1");

        const float dt = 1f / 64f;
        const int rttTicks = 4; // ~62.5ms RTT in-flight unacked inputs
        var input = new PredictionBuffer();
        var step = new FrictionlessAirStep();
        var reconciler = new Reconciler(input, step)
        {
            ErrorCompensation = 1f,
            TickRate = 64f,
        };

        Entity serverPlayer = SpawnBody(svc, new Vector3(-48f, 0f, 0f));
        Entity obstacle = SpawnBody(svc, new Vector3(0f, 0f, 0f));
        serverPlayer.Velocity = new Vector3(900f, 0f, 0f);
        var roster = new[] { serverPlayer, obstacle };

        var queued = new System.Collections.Generic.Queue<(uint Seq, InputCommand Cmd)>();
        var lastAckedServer = new PredictedState { Origin = serverPlayer.Origin, Velocity = serverPlayer.Velocity };
        uint ackedSeq = 0;
        float maxError = 0f;
        float now = 0f;

        for (int t = 0; t < 24; t++)
        {
            now += dt;
            var cmd = new InputCommand { DeltaTime = dt, Forward = 360f };
            uint seq = input.Push(cmd);
            queued.Enqueue((seq, cmd));
            PredictedState beforeSnap = reconciler.Predict(lastAckedServer, ackedSeq, default, now);

            // Server processes commands delayed by RTT, applying PlayerSeparation after movement.
            if (queued.Count > rttTicks)
            {
                var (srvSeq, srvCmd) = queued.Dequeue();
                serverPlayer.Origin += serverPlayer.Velocity * srvCmd.DeltaTime;
                svc.EntityTable.LinkEdict(serverPlayer);
                PlayerSeparation.Run(roster, srvCmd.DeltaTime, svc.EntityTable.LinkEdict);
                lastAckedServer = new PredictedState
                {
                    Origin = serverPlayer.Origin,
                    Velocity = serverPlayer.Velocity,
                };
                ackedSeq = srvSeq;
                reconciler.Reconcile(lastAckedServer, ackedSeq, default, now, beforeSnap);
                maxError = System.MathF.Max(maxError, reconciler.LastReconcileError);
            }
        }

        // Drain remaining in-flight commands so client and server finish aligned.
        while (queued.Count > 0)
        {
            now += dt;
            PredictedState beforeSnap = reconciler.Predict(lastAckedServer, ackedSeq, default, now);
            var (srvSeq, srvCmd) = queued.Dequeue();
            serverPlayer.Origin += serverPlayer.Velocity * srvCmd.DeltaTime;
            svc.EntityTable.LinkEdict(serverPlayer);
            PlayerSeparation.Run(roster, srvCmd.DeltaTime, svc.EntityTable.LinkEdict);
            lastAckedServer = new PredictedState
            {
                Origin = serverPlayer.Origin,
                Velocity = serverPlayer.Velocity,
            };
            ackedSeq = srvSeq;
            reconciler.Reconcile(lastAckedServer, ackedSeq, default, now, beforeSnap);
            maxError = System.MathF.Max(maxError, reconciler.LastReconcileError);
        }

        Assert.True(maxError > 0f && maxError < Reconciler.MaxErrorOrigin,
            $"reconcile error should be smoothed without snapping, maxError={maxError}");
        Assert.Equal(846f, serverPlayer.Velocity.X, 2);
        Assert.Equal(846f, reconciler.Predicted.Velocity.X, 2);
    }
}
