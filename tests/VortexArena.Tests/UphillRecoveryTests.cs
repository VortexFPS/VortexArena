using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class UphillRecoveryTests : IDisposable
{
    private const string Name = "sv_uphill_recovery";
    private const string RampMax = "sv_ramp_boost_max";
    private readonly IEngineServices? _services = Api.Services;
    private readonly MovementParameters? _prediction = MovementParameters.PredictionOverride;
    private readonly Func<Entity, float[]?>? _preset = MovementParameters.PresetProvider;
    private readonly CvarService _cvars = new();
    private readonly PlayerPhysics _physics = new();

    public UphillRecoveryTests()
    {
        MovementParameters.PredictionOverride = null;
        MovementParameters.PresetProvider = null;
        Api.Services = new MovementTestServices(new AnalyticWorld(), new MutableClock(), _cvars);
    }

    public void Dispose()
    {
        Api.Services = _services!;
        MovementParameters.PredictionOverride = _prediction;
        MovementParameters.PresetProvider = _preset;
    }

    // The leading bottom corner starts a quarter unit above z = grade * x.
    // Cancel the initial gravity half-step so all tick rates hit with the same velocity.
    private Player Land(string recovery, float grade = 0.5f, float x = 360f, float y = 0f, float z = -200f,
        bool grounded = false, bool predicted = false, int hz = 64, bool jump = false, bool wall = false)
    {
        _cvars.Set(Name, recovery);
        Vector3 n = Vector3.Normalize(new Vector3(-grade, 0, 1));
        var world = AnalyticWorld.FromPlanes(new[]
        {
            (AnalyticWorld.ContSolid, new float[] { n.X, 0, n.Z, 0 }),
        });
        if (wall)
            world.Brushes.Add(new AnalyticWorld.Brush { Contents = AnalyticWorld.ContSolid,
                Planes = new[] { new AnalyticWorld.Plane(-Vector3.UnitX, -18f) } });
        float dt = 1f / hz;
        Api.Services = new MovementTestServices(world, new MutableClock { Time = dt }, _cvars);
        var p = new Player
        {
            Origin = new(0, 0, 24.25f + 16f * MathF.Abs(grade)),
            Mins = new(-16, -16, -24), Maxs = new(16, 16, 45),
            Velocity = new(x, y, z + (grounded ? 0f : 400f * dt)),
            Gravity = 1f, MoveType = MoveType.Walk,
            Flags = EntFlags.JumpReleased | (grounded ? EntFlags.OnGround : 0),
        };
        _physics.Move(p, new MovementInput { FrameTime = dt, Predicted = predicted, ButtonJump = jump });
        return p;
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void LandingInterpolatesAlongRampWithoutAddingEnergyOrSteeringSideways(int hz)
    {
        Player stock = Land("0", y: 130, hz: hz);
        Player half = Land("0.5", y: 130, hz: hz);
        Player full = Land("1", y: 130, hz: hz);
        Assert.True(full.OnGround);
        Assert.Equal(208f, stock.Velocity.X, 3);
        Assert.Equal(104f, stock.Velocity.Z, 3);
        Assert.Equal(360f, new Vector2(full.Velocity.X, full.Velocity.Z).Length(), 3);
        Assert.Equal(130f, full.Velocity.Y, 3);
        Assert.Equal(0f, Vector3.Dot(full.GroundNormal, full.Velocity), 3);
        Assert.InRange(Vector3.Distance(half.Velocity, (stock.Velocity + full.Velocity) / 2), 0f, 0.001f);
        Assert.True(full.Origin.X > half.Origin.X && half.Origin.X > stock.Origin.X);
        Assert.False(Api.Trace.Trace(full.Origin, full.Mins, full.Maxs, full.Origin, MoveFilter.Normal, full).StartSolid);
    }

    [Theory]
    [InlineData(0, 360, -200, false)]      // flat
    [InlineData(-0.5f, 360, -400, false)]  // downhill gain
    [InlineData(0.5f, 0, -200, false)]     // cross-slope / vertical drop
    [InlineData(0.5f, 360, -900, false)]   // impact already reverses into a downhill slide
    [InlineData(1.1f, 360, -200, false)]   // unwalkable
    [InlineData(0.5f, 360, 0, true)]       // ordinary grounded ramp running
    [InlineData(0.5f, 360, 140, false)]    // rising fast enough to carry more than approach speed
    public void UnrelatedImpactsAreBitIdentical(float grade, float x, float z, bool grounded)
    {
        Player stock = Land("0", grade, x, 120, z, grounded);
        Player full = Land("1", grade, x, 120, z, grounded);
        Assert.Equal(stock.Origin, full.Origin);
        Assert.Equal(stock.Velocity, full.Velocity);
        Assert.Equal(stock.Flags, full.Flags);
        if (grade < 0) Assert.True(full.Velocity.X > x);
    }

    [Fact]
    public void NearlyHeadOnFallCannotTurnTinyResidualSpeedIntoAFullRampLaunch()
    {
        // A 1:2 ramp cancels the uphill component at z = -720.
        Player almostStopped = Land("1", z: -719);
        Assert.InRange(almostStopped.Velocity.Length(), 0.1f, 5f);
        Assert.True(Land("1", z: -721).Velocity.X <= 0f);
    }

    [Theory]
    [InlineData(0.125f, 400, -100)]
    [InlineData(0.5f, 360, 40)]
    [InlineData(1f, 1500, -800)]
    public void GentleRisingAndFastSteepLandingsStayBounded(float grade, float speed, float z)
    {
        Player stock = Land("0", grade, speed, z: z);
        Player full = Land("1", grade, speed, z: z);
        Assert.True(full.OnGround);
        Assert.True(full.Velocity.X > stock.Velocity.X);
        Assert.Equal(speed, full.Velocity.Length(), 2);
        Assert.Equal(grade * full.Velocity.X, full.Velocity.Z, 2);
    }

    [Fact]
    public void UncappedRejumpCarriesOnlyTheRecoveredSlopeVelocity()
    {
        foreach (string value in new[] { "0", "0.5", "1" })
        {
            Player p = Land(value);
            Vector3 landed = p.Velocity;
            _physics.Move(p, new MovementInput { FrameTime = 1f / 64, ButtonJump = true });
            Assert.Equal(landed.X, p.Velocity.X, 3);
            Assert.Equal(landed.Z + 260f - 800f / 64, p.Velocity.Z, 3);
            Assert.False(p.OnGround);
        }
    }

    [Fact]
    public void ProductionRampSweepPreservesDownhillAndSlickAndSupportsRepeatedJumps()
    {
        // Use the engine's actual convex brush sweep as well as the analytic reference above.
        // Tilt the top of a box to z = x/2. Start well above it and jump on each contact.
        List<Vector3> Impacts(string recovery, int surfaceFlags, float speed)
        {
            var box = Brush.FromBox(new(-1024, -128, -600), new(1024, 128, 512), SuperContents.Solid, surfaceFlags);
            int top = Array.FindIndex(box.Sides, s => s.Normal == Vector3.UnitZ);
            box.Sides[top] = new BrushPlane(Vector3.Normalize(new(-1, 0, 2)), 0, surfaceFlags, SuperContents.Solid);
            foreach (ref Vector3 corner in box.Points.AsSpan())
                if (corner.Z > 0) corner.Z = corner.X / 2;
            var world = new CollisionWorld();
            world.AddBrush(new Brush(box.Sides, box.Points,
                [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new(2, 0, 1))],
                SuperContents.Solid, surfaceFlags));
            _cvars.Set(Name, recovery);
            Api.Services = new EngineServices(world, _cvars);
            var p = new Player { MoveType = MoveType.Walk, Flags = EntFlags.JumpReleased, Gravity = 1f,
                Origin = new(0, 0, 56), Velocity = new(speed, 0, -150) };
            var impacts = new List<Vector3>();
            for (int tick = 0; tick < 128; tick++)
            {
                _physics.Move(p, new MovementInput { FrameTime = 1f / 64, ButtonJump = p.OnGround });
                if (p.OnGround) impacts.Add(p.Velocity);
            }
            Assert.NotEmpty(impacts);
            return impacts;
        }

        var recovered = Impacts("1", 0, 360);
        Assert.True(recovered.Count >= 3);
        Assert.Equal(360f, recovered[0].Length(), 2);
        Assert.True(recovered[0].X > Impacts("0", 0, 360)[0].X);
        for (int i = 1; i < recovered.Count; i++)
            Assert.InRange(recovered[i].X, 0, recovered[i - 1].X);
        Assert.Equal(Impacts("0", Q3SurfaceFlags.Slick, 360), Impacts("1", Q3SurfaceFlags.Slick, 360));
        Assert.Equal(Impacts("0", 0, -360), Impacts("1", 0, -360));
    }

    [Fact]
    public void RecoveredMovementStillCollidesWithTheNextWall()
    {
        Player p = Land("1", wall: true);
        Assert.True(p.OnGround);
        Assert.InRange(p.Origin.X, 1.95f, 2f);
        Assert.Equal(0f, p.Velocity.X);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TapAndHeldRejumpMatchRemotePredictionWithPresetAndJumpCap(bool held)
    {
        _cvars.Set("g_physics_clientselect", "1");
        _cvars.Set("g_physics_clientselect_options", "bryan");
        _cvars.Set("g_physics_bryan_uphill_recovery", "0.5");
        _cvars.Set("sv_jumpspeedcap_max", "0.25");
        _cvars.Set("sv_jumpspeedcap_max_disable_on_ramps", "0");
        var resolved = MoveVarsBlock.CaptureResolved(_cvars, "bryan", MoveVarsBlock.Capture(_cvars), _cvars.Has);
        MovementParameters.PresetProvider = _ => resolved;
        var writer = new BitWriter();
        MoveVarsBlock.Serialize(writer, resolved);
        var reader = new BitReader(writer.WrittenSpan);
        MovementParameters.PredictionOverride = MovementParameters.FromValues(MoveVarsBlock.Deserialize(ref reader));
        Player server = Land("0", jump: held);
        Player client = Land("0", predicted: true, jump: held);
        Assert.InRange(server.Velocity.X, 264.9f, 265.1f);
        Assert.Equal(server.Velocity, client.Velocity);
        Assert.NotNull(server.UphillLanding);
        Assert.Null(client.UphillLanding);
        var input = new MovementInput { FrameTime = 1f / 64, ButtonJump = true };
        _physics.Move(server, input);
        input.Predicted = true;
        _physics.Move(client, input);
        Assert.False(server.OnGround);
        Assert.Equal(325f - 800f / 64, server.Velocity.Z, 3);
        Assert.Equal(server.Velocity, client.Velocity);
        Assert.Equal(server.Origin, client.Origin);
        Assert.Null(server.UphillLanding);
    }

    [Theory]
    [InlineData("-1", 0f)]
    [InlineData("0.35", 0.35f)]
    [InlineData("2", 1f)]
    [InlineData("NaN", 0f)]
    [InlineData("Infinity", 0f)]
    public void GlobalAndNetworkValuesAreBoundedAndOldServersResetLocalOverrides(string value, float expected)
    {
        Assert.Equal(0f, MovementParameters.FromCvars().UphillRecovery);
        Cvars.RegisterDefaultsInto(_cvars);
        Assert.Equal("0", _cvars.GetString(Name));
        _cvars.Set(Name, value);
        float[] values = MoveVarsBlock.Capture(_cvars);
        Assert.Equal(expected, MovementParameters.FromCvars().UphillRecovery);
        Assert.Equal(expected, MovementParameters.FromValues(values).UphillRecovery);
        Assert.Equal(0f, MovementParameters.FromValues(values[..50]).UphillRecovery);
        MoveVarsBlock.Apply(_cvars, values[..50]);
        Assert.Equal(0f, MovementParameters.FromCvars().UphillRecovery);
    }

    [Theory]
    [InlineData(800, 300)]       // below the 375 units/s threshold
    [InlineData(1500, 452.6515)] // 580 units/s of ramp lift before limiting
    public void ShippedRampLimitPreservesOrdinaryLiftAndSoftensFastJumps(float approach, float lift)
    {
        _cvars.Set(RampMax, "500");
        Player p = Land("0", x: approach, z: -100);
        float horizontal = p.Velocity.X;
        _physics.Move(p, new MovementInput { FrameTime = 1f / 64, ButtonJump = true });
        Assert.False(p.OnGround);
        Assert.Equal(horizontal, p.Velocity.X, 3);
        Assert.Equal(lift + 260f - 800f / 64, p.Velocity.Z, 2);
    }

    [Theory]
    [InlineData("0", 32)]
    [InlineData("0.5", 64)]
    [InlineData("1", 128)]
    public void BoostLimitOnlyChangesFastTakeoffAndPredictsWithoutCachedNormal(string recovery, int hz)
    {
        Player stock = Land(recovery, x: 800, y: 90, z: -100, hz: hz);
        _cvars.Set(RampMax, "200");
        Player limited = Land(recovery, x: 800, y: 90, z: -100, hz: hz);
        Player client = Land(recovery, x: 800, y: 90, z: -100, hz: hz, predicted: true);
        Assert.True(limited.OnGround);
        Assert.Equal(stock.Velocity, limited.Velocity);
        Assert.Equal(stock.Origin, limited.Origin);
        client.GroundNormal = Vector3.UnitZ; // a replay can start with stale carrier fields
        Vector3 v = limited.Velocity;
        var input = new MovementInput { FrameTime = 1f / hz, ButtonJump = true };
        _cvars.Set(RampMax, "0");
        _physics.Move(stock, input);
        _cvars.Set(RampMax, "200");
        _physics.Move(limited, input);
        Assert.False(limited.OnGround);
        Assert.Equal(stock.Velocity.X, limited.Velocity.X);
        Assert.Equal(stock.Velocity.Y, limited.Velocity.Y);
        Assert.Equal(v.Z + 260f - 800f / hz, stock.Velocity.Z, 2);
        Assert.InRange(limited.Velocity.Z + 800f / hz - 260f, 185f, 200f);
        Assert.True(limited.Origin.Z < stock.Origin.Z);

        _cvars.Set("g_physics_clientselect", "1");
        _cvars.Set("g_physics_clientselect_options", "bryan");
        _cvars.Set("g_physics_bryan_ramp_boost_max", "200");
        _cvars.Set(RampMax, "0");
        float[] values = MoveVarsBlock.CaptureResolved(_cvars, "bryan", MoveVarsBlock.Capture(_cvars), _cvars.Has);
        MovementParameters.PredictionOverride = MovementParameters.FromValues(values);
        input.Predicted = true;
        _physics.Move(client, input);
        Assert.Equal(limited.Origin, client.Origin);
        Assert.Equal(limited.Velocity, client.Velocity);
    }

    [Theory]
    [InlineData(0.5f, 360, -200, 0)] // modest ramp jump
    [InlineData(-0.5f, 360, -400, 0)] // downhill
    [InlineData(0, 800, -200, 400)] // flat ground and external upward impulse
    [InlineData(0.5f, 800, -100, 300)] // external lift on top of ramp movement
    public void OrdinaryAndNonRampLaunchesStayIdentical(float grade, float x, float z, float extra)
    {
        (Vector3, Vector3) Jump(string limit)
        {
            _cvars.Set(RampMax, limit);
            Player p = Land("0.5", grade, x, z: z);
            p.Velocity.Z += extra;
            _physics.Move(p, new MovementInput { FrameTime = 1f / 64, ButtonJump = true });
            return (p.Origin, p.Velocity);
        }
        Assert.Equal(Jump("0"), Jump("200"));
    }

    [Fact]
    public void ExistingStricterJumpCapStillWins()
    {
        _cvars.Set("sv_jumpspeedcap_max", "0.25");
        _cvars.Set("sv_jumpspeedcap_max_disable_on_ramps", "0");
        _cvars.Set(RampMax, "200");
        Player p = Land("0", x: 800, z: -100);
        _physics.Move(p, new MovementInput { FrameTime = 1f / 64, ButtonJump = true });
        Assert.Equal(325f - 800f / 64, p.Velocity.Z, 3);
    }

    [Fact]
    public void ExtremeSpeedCannotForceTheJumpBackIntoTheRamp()
    {
        _cvars.Set(RampMax, "200");
        Player p = Land("1", grade: 1, x: 1500, z: -800);
        float speed = p.Velocity.X;
        Assert.True(speed > 1000);
        _physics.Move(p, new MovementInput { FrameTime = 1f / 64, ButtonJump = true });
        Assert.Equal(speed, p.Velocity.X, 2);
        Assert.True(p.Velocity.Z <= speed);
        Assert.False(Api.Trace.Trace(p.Origin, p.Mins, p.Maxs, p.Origin, MoveFilter.Normal, p).StartSolid);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void FastJumpThatClearsTheLipInOneCommandStillLimitsFreeFlight(int hz)
    {
        var world = new StairCourse().Ramp(-256, -256, 16, 16).Block(16, 1024, 16).World;
        Api.Services = new MovementTestServices(world, new MutableClock(), _cvars);
        _cvars.Set(RampMax, "200");
        var p = new Player
        {
            Origin = new(-2, 0, 38.05f), Velocity = new(900, 0, 900),
            Flags = EntFlags.JumpReleased | EntFlags.OnGround, MoveType = MoveType.Walk, Gravity = 1,
        };
        _physics.Move(p, new MovementInput { FrameTime = 1f / hz, ButtonJump = true });
        Assert.False(p.OnGround);
        Assert.Equal(900f, p.Velocity.X, 2);
        Assert.InRange(p.Velocity.Z + 800f / hz, 450f, 460f);
        Assert.True(p.Origin.Z > 40);
    }

    [Theory]
    [InlineData(false, -2f)]
    [InlineData(true, -2f)]
    [InlineData(false, -7.5f)] // the flat lip is still within the one-unit ground probe
    public void CrestWithoutJumpLimitsLiftOnlyOnceEvenOnLandingTick(bool airborne, float startX)
    {
        // The ramp ends when the leading hull corner reaches x = 16.
        var world = new StairCourse().Ramp(-256, -128, 16, 8).Block(16, 1024, 8).World;
        Api.Services = new MovementTestServices(world, new MutableClock(), _cvars);
        Player Cross(string limit)
        {
            _cvars.Set(RampMax, limit);
            var p = new Player
            {
                Origin = new(startX, 0, 32 + startX / 2 + (airborne ? 0.25f : 0.04f)),
                Velocity = airborne ? new(800, 0, -100) : new(600, 0, 300),
                Flags = EntFlags.JumpReleased | (airborne ? 0 : EntFlags.OnGround),
                MoveType = MoveType.Walk, Gravity = 1,
            };
            _physics.Move(p, new MovementInput { FrameTime = 1f / 64 });
            return p;
        }
        Player stock = Cross("0");
        Player limited = Cross("200");
        Assert.True(stock.Velocity.Z > 240f);
        Assert.Equal(stock.Origin, limited.Origin);
        Assert.Equal(stock.Velocity.X, limited.Velocity.X);
        Assert.InRange(limited.Velocity.Z, 180f, 200f);
        float vz = limited.Velocity.Z;
        bool canJump = limited.OnGround;
        Assert.Equal(airborne || startX == -7.5f, canJump);
        _physics.Move(limited, new MovementInput { FrameTime = 1f / 64, ButtonJump = canJump });
        Assert.Equal(vz + (canJump ? 260 : 0) - 800f / 64, limited.Velocity.Z, 2);
    }

    [Theory]
    [InlineData(8, 32, 360)]
    [InlineData(16, 24, 720)]
    [InlineData(24, 24, 1100)]
    public void FastStairsAreIdenticalFrameByFrame(int rise, int tread, int speed)
    {
        Api.Services = new MovementTestServices(StairCourse.Flight(rise, tread, 18).World, new MutableClock(), _cvars);
        Player Runner() => new() { Origin = new(-48, 0, 24.04f), Velocity = new(speed, 0, 0),
            MoveType = MoveType.Walk, Flags = EntFlags.JumpReleased | EntFlags.OnGround, Gravity = 1 };
        Player stock = Runner(), limited = Runner();
        _cvars.Set(Name, "0.5");
        for (int i = 0; i < 128; i++)
        {
            var input = new MovementInput { FrameTime = 1f / 64, ButtonJump = true, MoveValues = new(360, 0, 0) };
            _cvars.Set(RampMax, "0");
            _physics.Move(stock, input);
            _cvars.Set(RampMax, "100"); // even below normal jump speed
            _physics.Move(limited, input);
            Assert.Equal(stock.Origin, limited.Origin);
            Assert.Equal(stock.Velocity, limited.Velocity);
            Assert.Equal(stock.Flags, limited.Flags);
        }
        Assert.True(limited.Origin.X > 17 * tread);
    }

    [Fact]
    public void RampLimitDisabledByDefaultAndClearedForOlderServers()
    {
        Cvars.RegisterDefaultsInto(_cvars);
        Assert.Equal("0", _cvars.GetString(RampMax));
        foreach (string invalid in new[] { "-1", "NaN", "Infinity" })
        {
            _cvars.Set(RampMax, invalid);
            Assert.Equal(0f, MovementParameters.FromCvars().RampBoostMax);
            Assert.Equal(0f, MovementParameters.FromValues(MoveVarsBlock.Capture(_cvars)).RampBoostMax);
        }
        _cvars.Set(RampMax, "200");
        _cvars.Set(Name, "0.5");
        float[] values = MoveVarsBlock.Capture(_cvars);
        Assert.Equal(200f, MovementParameters.FromValues(values).RampBoostMax);
        Assert.Equal(0f, MovementParameters.FromValues(values[..51]).RampBoostMax);
        MoveVarsBlock.Apply(_cvars, values[..51]);
        Assert.Equal(0f, MovementParameters.FromCvars().RampBoostMax);
        Assert.Equal(0.5f, MovementParameters.FromCvars().UphillRecovery);
    }

    private sealed class DamageLog : IDamageSystem
    {
        public readonly List<DamageInfo> Hits = new();
        public float Apply(in DamageInfo info) { Hits.Add(info); return info.Amount; }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public void RecoveryDoesNotDiscountImpactDamageOrChangeTheNextFrameBaseline(string verticalOnly)
    {
        _cvars.Set("g_balance_falldamage_onlyvertical", verticalOnly);
        _cvars.Set("g_balance_falldamage_minspeed", "100");
        _cvars.Set("g_balance_falldamage_factor", "0.1");
        _cvars.Set("g_balance_falldamage_maxdamage", "100");
        var damage = new DamageLog();
        IDamageSystem previous = Combat.System;
        try
        {
            Combat.System = damage;
            foreach (string recovery in new[] { "0", "1" })
            {
                Player p = Land(recovery, z: -600);
                var state = new ServerPlayerState { OldVelocity = new(360, 0, -600) };
                PlayerFrameLogic.FallDamage(p, state);
                Assert.Equal(p.Velocity, state.OldVelocity);
                Assert.Null(p.UphillLanding);
                PlayerFrameLogic.FallDamage(p, state);
            }
            Assert.Equal(2, damage.Hits.Count);
            Assert.Equal(DeathTypes.Fall, damage.Hits[0].DeathType);
            Assert.Equal(damage.Hits[0].Amount, damage.Hits[1].Amount);
        }
        finally { Combat.System = previous; }
    }
}
