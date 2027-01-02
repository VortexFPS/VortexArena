using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class LedgeMovementTests : IDisposable
{
    private readonly IEngineServices? _previous = Api.Services;
    private readonly MovementParameters? _prediction = MovementParameters.PredictionOverride;
    private readonly Func<Entity, float[]?>? _preset = MovementParameters.PresetProvider;
    private readonly PlayerPhysics _physics = new();
    private readonly CvarService _cv = new();
    private readonly CollisionWorld _world = new();

    public LedgeMovementTests()
    {
        MovementParameters.PredictionOverride = null;
        MovementParameters.PresetProvider = null;
        Api.Services = new EngineServices(_world, _cv);
        _cv.Set("sv_gravity", "730");
        _cv.Set("sv_jumpvelocity", "248");
        _cv.Set("sv_ramp_boost_max", "500");
        _cv.Set("sv_stepheight", "31");
        _cv.Set("sv_jump_stepheight", "40");
        _cv.Set("sv_ledge_climb_height", "56");
        Box(new(-1000, -128, -300), new(0, 128, 0));
    }

    public void Dispose()
    {
        Api.Services = _previous!;
        MovementParameters.PredictionOverride = _prediction;
        MovementParameters.PresetProvider = _preset;
    }

    private void Box(Vector3 min, Vector3 max) => _world.AddBrush(Brush.FromBox(min, max, SuperContents.Solid));
    private void Lip(float height, float depth = 512) => Box(new(0, -128, -300), new(depth, 128, height));

    private static Player Start(float gap = 122, float feet = 0.03125f, bool ground = true) => new()
    {
        MoveType = MoveType.Walk, Gravity = 1, Origin = new(-16 - gap, 0, feet + 24),
        Velocity = new(360, 0, 0), Flags = EntFlags.JumpReleased | (ground ? EntFlags.OnGround : 0),
    };

    private void Tick(Player p, float forward = 360, bool jump = false, int hz = 64, bool predicted = false)
        => _physics.Move(p, new MovementInput { FrameTime = 1f / hz, MoveValues = new(forward, 0, 0),
            ButtonJump = jump, Predicted = predicted });

    private Player Grab(int hz = 64, bool predicted = false)
    {
        Player p = Start();
        for (int i = 0; i < hz && !p.Ledge.Climbing; ++i) Tick(p, jump: i == 0, hz: hz, predicted: predicted);
        Assert.True(p.Ledge.Climbing, $"Expected a grab at {p.Origin}, v={p.Velocity}");
        Assert.Equal(0, p.Ledge.JumpTime);
        return p;
    }

    [Theory]
    [InlineData(32, 122)]
    [InlineData(64, 122)]
    [InlineData(128, 122)]
    [InlineData(32, 132)]
    [InlineData(64, 132)]
    [InlineData(128, 132)]
    public void RecentJumpClearsFortyWithoutGrabbing(int hz, int gap)
    {
        Lip(82);
        Player p = Start(gap);
        for (int i = 0; i < hz / 2; ++i)
        {
            Tick(p, jump: i == 0, hz: hz);
            Assert.False(p.Ledge.Climbing);
        }
        Assert.True(p.Origin.X > 0);
        Assert.True(p.Origin.Z >= 106);
        Assert.Equal(0, p.Ledge.JumpTime);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(39)]
    public void NoExtraReachWalkingFallingOrWalkingDown(int height)
    {
        Lip(height);
        var walker = Start(2);
        Tick(walker);
        Assert.True(walker.Origin.X < -16);
        var fall = Start(2, 0.2f, false);
        Tick(fall, jump: true);
        Assert.True(fall.Origin.X < -16);
        Assert.Equal(default, fall.Ledge);
        var drop = Start(-2, height + 0.03125f);
        drop.Velocity = new(-360, 0, 0);
        Tick(drop, -360);
        Assert.False(drop.OnGround);
        Assert.True(drop.Origin.Z >= height + 24);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void ClimbIsSweptTimedAndPredictable(int hz)
    {
        Lip(92);
        Player p = Grab(hz);
        Player client = Grab(hz, true);
        int ticks = 0;
        while (p.Ledge.Climbing && ticks++ < hz)
        {
            var writer = new BitWriter();
            LedgeMotionWire.Write(writer, p.Ledge);
            var reader = new BitReader(writer.WrittenSpan);
            client.Ledge = LedgeMotionWire.Read(ref reader);
            Assert.Equal(p.Ledge, client.Ledge);
            Vector3 before = p.Origin;
            Tick(p, hz: hz);
            Tick(client, hz: hz, predicted: true);
            Assert.Equal(p.Origin, client.Origin);
            Assert.Equal(p.Ledge, client.Ledge);
            Assert.InRange(Vector3.Distance(p.Origin, before), 0, 420f / hz);
            Assert.False(Api.Trace.Trace(p.Origin, p.Mins, p.Maxs, p.Origin, MoveFilter.Normal, p).StartSolid);
        }
        Assert.InRange((float)ticks / hz, 0.2f, 0.35f + 1f / hz);
        Assert.True(p.OnGround);
        Assert.True(p.Origin.X > 0);
        Assert.Equal(116.03125f, p.Origin.Z, 2);
        Assert.Equal(Vector3.Zero, p.Velocity);
    }

    [Fact]
    public void PressurePauseAndPullAwayAreContinuousAndConsumeTheGrab()
    {
        Lip(92);
        Player slow = Grab(), fast = Grab();
        Tick(slow, 180);
        Tick(fast);
        Assert.Equal(fast.Ledge.Progress / 2, slow.Ledge.Progress, 4);
        Vector3 before = slow.Origin;
        Tick(slow, 0);
        Assert.Equal(before, slow.Origin);
        Tick(slow);
        Assert.True(slow.Origin.Z > before.Z);
        Tick(slow, -360);
        Assert.False(slow.Ledge.Climbing);
        Assert.True(slow.Velocity.X < 0);
        for (int i = 0; i < 20; ++i) Tick(slow);
        Assert.Equal(default, slow.Ledge);
        for (int i = 0; i < 9; ++i) Tick(fast, 0);
        Assert.False(fast.Ledge.Climbing);
        Assert.True(fast.Velocity.Z < 0);
    }

    [Fact]
    public void KnockbackAndNewObstructionsBreakTheGrip()
    {
        Lip(92);
        Player p = Grab(), blocked = Grab();
        p.Velocity = new(-300, 0, 200);
        Tick(p, 0);
        Assert.Equal(default, p.Ledge);
        Assert.True(p.Velocity.Z > 180);
        Box(new(-100, -128, 112), new(0, 128, 120));
        for (int i = 0; i < 5; ++i) Tick(blocked);
        Assert.Equal(default, blocked.Ledge);
        Assert.True(blocked.Origin.Z + 45 <= 112);
    }

    [Theory]
    [InlineData(100, 512, 360, 56, false)]
    [InlineData(92, 512, 0, 56, false)]
    [InlineData(92, 512, 360, 0, false)]
    [InlineData(92, 5, 360, 56, false)]
    [InlineData(92, 512, 360, 56, true)]
    public void RejectsUnreachableUnwantedDisabledThinAndLowCeiling(float height, float depth, float forward, int reach, bool ceiling)
    {
        Lip(height, depth);
        if (ceiling) Box(new(-128, -128, 130), new(128, 128, 144));
        _cv.Set("sv_ledge_climb_height", reach.ToString());
        var p = Start();
        for (int i = 0; i < 64; ++i)
        {
            Tick(p, forward, i == 0);
            Assert.False(p.Ledge.Climbing);
        }
        Assert.True(p.Origin.X < -16);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void RecoveryMatchesAcrossTheStepTickBoundary(int hz)
    {
        // A vertical face with a walkable 1-in-2 ramp on top. Both approaches contact
        // the same plane with the same velocity. The wall takes the first bump in one.
        var b = Brush.FromBox(new(0, -128, -300), new(512, 128, 328), SuperContents.Solid);
        Vector3 n = Vector3.Normalize(new Vector3(-1, 0, 2));
        b.Sides[Array.FindIndex(b.Sides, s => s.Normal == Vector3.UnitZ)] =
            new BrushPlane(n, 72 * n.Z, 0, SuperContents.Solid);
        foreach (ref Vector3 pt in b.Points.AsSpan())
            if (pt.Z > 0) pt.Z = 72 + pt.X / 2;
        _world.AddBrush(new Brush(b.Sides, b.Points,
            [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new(2, 0, 1))], SuperContents.Solid));

        float Land(int gap, string recovery, bool predicted = false)
        {
            _cv.Set("sv_uphill_recovery", recovery);
            var p = Start(gap);
            for (int i = 0; i < hz; ++i)
            {
                Tick(p, jump: i == 0, hz: hz, predicted: predicted);
                if (p.OnGround) return p.Velocity.X;
            }
            throw new InvalidOperationException("Missed the test ramp");
        }

        float stock = Land(119, "0");
        float half = Land(119, "0.5");
        float full = Land(119, "1");
        Assert.True(half > stock);
        Assert.Equal((stock + full) * 0.5f, half, 2);
        Assert.Equal(half, Land(hz == 32 ? 121 : 120, "0.5"), 2);
        Assert.Equal(half, Land(119, "0.5", predicted: true));
    }

    [Fact]
    public void ReplayingAnAcknowledgedGripIgnoresOldCarrierProgress()
    {
        Lip(92);
        var server = Grab();
        Tick(server);
        var ack = new PredictedState { Origin = server.Origin, Velocity = server.Velocity, Ledge = server.Ledge };
        Tick(server);
        IPlayerPhysics previous = Movement.System;
        try
        {
            Movement.System = _physics;
            var carrier = new Entity { MoveType = MoveType.Walk, Flags = EntFlags.JumpReleased };
            var input = new MovementInput { FrameTime = 1f / 64, Predicted = true, MoveValues = new(360, 0, 0) };
            var carry = new OwnerMoveCarry { Gravity = 1 };
            for (int replay = 0; replay < 3; ++replay)
            {
                var state = ack;
                MoverPredictionCarry.Step(carrier, ref state, input, carry, Vector3.Zero, null);
                Assert.Equal(server.Ledge, state.Ledge);
                Assert.Equal(server.Origin, state.Origin);
                Assert.Equal(server.Velocity, state.Velocity);
            }
        }
        finally { Movement.System = previous; }
    }

    [Fact]
    public void SnapshotTailAndPresetCanResumeOrDisableAssistance()
    {
        Lip(92);
        Player p = Grab();
        Tick(p);
        Tick(p, 0);
        foreach (LedgeMotion state in new[] { default, new LedgeMotion { JumpTime = 0.22f }, p.Ledge })
        {
            var w = new BitWriter();
            new ServerSnapshotHistory().EncodeSnapshot(w, new Dictionary<int, NetEntityState>(), 1);
            LedgeMotionWire.Write(w, state);
            var r = new BitReader(w.WrittenSpan);
            Assert.NotNull(new ClientSnapshotHistory().DecodeSnapshot(ref r));
            Assert.Equal(state, LedgeMotionWire.Read(ref r));
            Assert.Equal(0, r.Remaining);
            Assert.False(r.BadRead);
        }

        var globals = MoveVarsBlock.Capture(_cv);
        var settings = MovementParameters.FromValues(globals);
        Assert.Equal(40, settings.JumpStepHeight);
        Assert.Equal(56, settings.LedgeClimbHeight);
        _cv.Set("g_physics_clientselect", "1");
        _cv.Set("g_physics_clientselect_options", "bryan");
        _cv.Set("g_physics_bryan_jump_stepheight", "37");
        _cv.Set("g_physics_bryan_ledge_climb_height", "0");
        var tuned = MovementParameters.FromValues(MoveVarsBlock.CaptureResolved(_cv, "bryan", globals, _cv.Has));
        Assert.Equal(37, tuned.JumpStepHeight);
        Assert.Equal(0, tuned.LedgeClimbHeight);
        MoveVarsBlock.Apply(_cv, globals[..52]);
        Assert.Equal(0, MovementParameters.FromCvars().JumpStepHeight);
        Assert.Equal(0, MovementParameters.FromCvars().LedgeClimbHeight);
    }

    [Fact]
    public void FortyUnitJumpStepGlidesWithoutChangingWalkAndDropThresholds()
    {
        static float Offset(bool ground, float height)
        {
            var stairs = new StairSmoother { StepHeight = 31, JumpStepHeight = 40 };
            stairs.Advance(new(Vector3.Zero, default, 0, ground));
            return stairs.Advance(new(new(4, 0, height), default, 1f / 64, true));
        }
        Assert.Equal(-40, Offset(false, 40));
        Assert.Equal(0, Offset(true, 40));
        Assert.Equal(0, Offset(false, -40));
    }

    [Fact]
    public void OldJumpCannotGrabOnTheWayDown()
    {
        Lip(50);
        var p = Start(2, 3, false);
        p.Ledge.JumpTime = 0.01f;
        p.Velocity = Vector3.Zero;
        Tick(p, 0);
        Assert.Equal(default, p.Ledge);
        p.Velocity = new(360, 0, -10);
        Tick(p);
        Assert.False(p.Ledge.Climbing);
        Assert.True(p.Origin.X < -16);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    public void FastStairsPreserveTheStockTrajectory(int height)
    {
        for (int i = 0; i < 24; ++i)
            Box(new(i * 24, -128, -300), new((i + 1) * 24, 128, (i + 1) * height));
        var p = Start(2);
        var stock = Start(2);
        p.Velocity = stock.Velocity = new(720, 0, 0);
        for (int i = 0; i < 32; ++i)
        {
            Tick(p, jump: true);
            _cv.Set("sv_jump_stepheight", "0");
            _cv.Set("sv_ledge_climb_height", "0");
            Tick(stock, jump: true);
            _cv.Set("sv_jump_stepheight", "40");
            _cv.Set("sv_ledge_climb_height", "56");
            Assert.False(p.Ledge.Climbing);
            Assert.Equal(stock.Origin, p.Origin);
            Assert.Equal(stock.Velocity, p.Velocity);
        }
    }
}
