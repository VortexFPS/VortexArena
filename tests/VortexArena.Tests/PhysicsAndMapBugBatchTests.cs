using System.Numerics;
using VortexArena.Common;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class PhysicsAndMapBugBatchTests
{
    private static readonly Vector3 PlayerMins = new(-16f, -16f, -24f);
    private static readonly Vector3 PlayerMaxs = new(16f, 16f, 45f);

    private static void Run(SimulationLoop loop, float seconds)
    {
        int ticks = (int)MathF.Ceiling(seconds / SimulationLoop.TicRate);
        for (int i = 0; i < ticks; i++)
            loop.Tick();
    }

    private static VirtualFileSystem? TryMountMap(string map)
    {
        var vfs = new VirtualFileSystem();
        if (TestPaths.HasData && vfs.MountContentRoot(TestPaths.Data) && vfs.Exists($"maps/{map}.bsp"))
            return vfs;
        vfs.Dispose();
        Assert.False(File.Exists(Path.Combine(TestPaths.Data, "maps", map + ".pk3")),
            $"Map pack {map}.pk3 is installed on disk but maps/{map}.bsp was not found in VFS.");
        return null;
    }

    // =========================================================================
    //  Item 1 (#16) — func_plat / func_* movers & client riding prediction
    // =========================================================================

    [Fact]
    public void PlatSetup_InsideTriggerSpansBottomToTopAndLowTriggerSitsAtBottom()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        loop.InstallAsAmbient();
        try
        {
            var mins = new Vector3(-64f, -64f, -16f);
            var maxs = new Vector3(64f, 64f, 0f);
            var slab = Brush.FromBox(mins, maxs, SuperContents.Solid);
            BspCollisionBuilder.RegisterSubmodels(
                [new BspCollisionBuilder.Submodel("*1", mins, maxs, [slab])], loop.Services.ModelsImpl);

            // Standard func_plat: Pos1.Z = 0 (top face Z=0), Height = 128 -> Pos2.Z = -128 (top face Z=-128).
            var plat = Api.Entities.Spawn();
            plat.Model = "*1";
            plat.Height = 128f;
            plat.Speed = 200f;
            Platforms.PlatSetup(plat);

            Entity trig = Assert.Single(loop.Services.EntityTable.All, e => !e.IsFreed && e.ClassName == "plat_trigger" && ReferenceEquals(e.Enemy, plat));
            // Trigger must span from bottom plat top (-128) up to top plat top + 8 (+8), so it activates
            // at the bottom AND refreshes dwell while standing at the top.
            Assert.Equal(-128f, trig.AbsMin.Z, 2);
            Assert.Equal(8f, trig.AbsMax.Z, 2);

            // PLAT_LOW_TRIGGER variant: trigger must sit directly on top of the lowered platform [-128..-120],
            // NOT underground at [-256..-248].
            var lowPlat = Api.Entities.Spawn();
            lowPlat.Model = "*1";
            lowPlat.Height = 128f;
            lowPlat.Speed = 200f;
            lowPlat.SpawnFlags = Platforms.LowTrigger;
            Platforms.PlatSetup(lowPlat);

            Entity lowTrig = Assert.Single(loop.Services.EntityTable.All, e => !e.IsFreed && e.ClassName == "plat_trigger" && ReferenceEquals(e.Enemy, lowPlat));
            Assert.Equal(-128f, lowTrig.AbsMin.Z, 2);
            Assert.Equal(-120f, lowTrig.AbsMax.Z, 2);
        }
        finally
        {
            MapMover.ClearIndex();
            Api.Services = previous;
        }
    }

    [Fact]
    public void FuncConveyor_ThinksAtTimeZeroAndCarriesPlayerStandingOnBrush()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        GameInit.Boot(loop.Services);
        loop.InstallAsAmbient();
        try
        {
            var mins = new Vector3(-128f, -64f, -16f);
            var maxs = new Vector3(128f, 64f, 0f);
            var slab = Brush.FromBox(mins, maxs, SuperContents.Solid);
            BspCollisionBuilder.RegisterSubmodels(
                [new BspCollisionBuilder.Submodel("*1", mins, maxs, [slab])], loop.Services.ModelsImpl);

            var conv = Api.Entities.Spawn();
            conv.Model = "*1";
            conv.Angles = new Vector3(0f, 0f, 0f); // +X
            conv.Speed = 250f;
            MapVolumes.FuncConveyorSetup(conv);
            Assert.True(conv.NextThink > 0f, "ConveyorInit must schedule a non-zero NextThink even at Time == 0.");

            var phys = new PlayerPhysics();
            var player = new Player
            {
                Index = -1,
                Flags = EntFlags.Client | EntFlags.OnGround,
                Solid = Solid.SlideBox,
                MoveType = MoveType.Walk,
                Health = 100f,
            };
            Api.Entities.SetSize(player, PlayerMins, PlayerMaxs);
            // Stand on top of the conveyor brush (separated by 1/32u collision impact nudge).
            Api.Entities.SetOrigin(player, new Vector3(0f, 0f, 24.03125f));
            loop.Clients.Add(player);
            loop.ClientMove = c => phys.Move(c, new MovementInput { FrameTime = SimulationLoop.TicRate });

            Run(loop, 0.5f);

            Assert.True(player.Origin.X > 40f, $"Expected func_conveyor to carry player in +X, got X={player.Origin.X:F2}");
            Assert.Equal(new Vector3(250f, 0f, 0f), player.ConveyorMoveDir);

            // Verify client prediction using OwnerMoveCarry.ConveyorMoveDir (without ConveyorEntity ref)
            // moves in +X in lockstep with the server.
            var carrier = new Entity
            {
                Flags = EntFlags.Client | EntFlags.OnGround,
                Solid = Solid.Not,
                MoveType = MoveType.Walk,
                Mins = PlayerMins,
                Maxs = PlayerMaxs,
            };
            var pred = new PredictedState { Origin = new Vector3(0f, 0f, 24.03125f), OnGround = true };
            var carry = new OwnerMoveCarry { ConveyorMoveDir = new Vector3(250f, 0f, 0f) };
            for (int i = 0; i < 36; i++)
            {
                var input = new MovementInput { FrameTime = SimulationLoop.TicRate, Predicted = true };
                MoverPredictionCarry.Step(carrier, ref pred, in input, in carry, Vector3.Zero, warpzones: null);
            }
            Assert.True(pred.Origin.X > 40f, $"Expected client-predicted conveyor to carry in +X, got X={pred.Origin.X:F2}");
        }
        finally
        {
            MapVolumes.ResetTracking();
            MapMover.ClearIndex();
            Api.Services = previous;
        }
    }

    [Fact]
    public void DoorRotatingSetup_ClearsInitialAngularVelocity()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        loop.InstallAsAmbient();
        try
        {
            loop.Services.ModelsImpl.Register("*1", new(-4f), new(64f, 4f, 4f), isBrushModel: true);
            var door = Api.Entities.Spawn();
            door.Model = "*1";
            door.Speed = 90f;
            Doors.DoorRotatingSetup(door);
            Assert.Equal(Vector3.Zero, door.AVelocity);
        }
        finally
        {
            MapMover.ClearIndex();
            Api.Services = previous;
        }
    }

    [Fact]
    public void OwnerMoveCarry_WireRoundTrip_PreservesAllFields()
    {
        var empty = OwnerMoveCarry.None;
        var w = new BitWriter(64);
        empty.Write(w);
        byte[] emptyBuf = w.ToArray();
        var r = new BitReader(emptyBuf);
        Assert.Equal(empty, OwnerMoveCarry.Read(ref r));
        Assert.False(r.BadRead);
        Assert.True(emptyBuf.Length <= 8, $"Empty OwnerMoveCarry should stay compact, was {emptyBuf.Length} bytes.");

        var full = new OwnerMoveCarry
        {
            Gravity = 0.375f,
            ConveyorMoveDir = new Vector3(200f, -50f, 0f),
            GroundBrushNetId = 16400,
            GroundVelocity = new Vector3(0f, 0f, 320f),
            GroundYawSpeed = 45f,
        };
        w.Reset();
        full.Write(w);
        r = new BitReader(w.ToArray());
        Assert.Equal(full, OwnerMoveCarry.Read(ref r));
        Assert.False(r.BadRead);
    }

    [Fact]
    public void BrushSnapshot_ReplicatesVelocityForMovingBrushes()
    {
        var mover = new Entity
        {
            ClassName = "plat",
            Model = "*1",
            Solid = Solid.Bsp,
            Origin = new Vector3(0f, 0f, 100f),
            Velocity = new Vector3(0f, 0f, 240f),
        };
        Assert.True(BrushSnapshot.TryCreate(16385, mover, out NetEntityState state));
        Assert.Equal(new Vector3(0f, 0f, 240f), state.Velocity);
    }

    [Theory]
    [InlineData(300f, 0f)]
    [InlineData(-300f, 0f)]
    [InlineData(300f, 1f)]   // listen-server 1-tick live brush lead
    [InlineData(-300f, 1f)]  // listen-server 1-tick live brush lead descending
    public void MoverPredictionCarry_RidingRisingAndDescendingElevator_MatchesServerWithZeroLag(float liftSpeedZ, float leadTicks)
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        GameInit.Boot(loop.Services);
        loop.InstallAsAmbient();
        try
        {
            var mins = new Vector3(-64f, -64f, -16f);
            var maxs = new Vector3(64f, 64f, 0f);
            var slab = Brush.FromBox(mins, maxs, SuperContents.Solid);
            BspCollisionBuilder.RegisterSubmodels(
                [new BspCollisionBuilder.Submodel("*1", mins, maxs, [slab])], loop.Services.ModelsImpl);

            // Spawn a solid moving platform.
            var plat = Api.Entities.Spawn();
            plat.ClassName = "plat";
            plat.Model = "*1";
            plat.Solid = Solid.Bsp;
            plat.MoveType = MoveType.Push;
            Api.Entities.SetModel(plat, "*1");
            Api.Entities.SetOrigin(plat, new Vector3(0f, 0f, 200f));
            plat.Velocity = new Vector3(0f, 0f, liftSpeedZ);
            plat.NextThink = 999f;

            Vector3 snapBrushOrigin = plat.Origin;
            Vector3 startPlayerOrigin = new(0f, 0f, 200f + 24.03125f);

            // Simulate listen-server brush advancing ahead of snapshot pose if leadTicks > 0.
            float dt = SimulationLoop.TicRate;
            Vector3 colliderLead = new Vector3(0f, 0f, liftSpeedZ * dt * leadTicks);
            if (leadTicks > 0f)
                Api.Entities.SetOrigin(plat, snapBrushOrigin + colliderLead);

            var carrier = new Entity
            {
                Flags = EntFlags.Client | EntFlags.OnGround,
                Solid = Solid.Not,
                MoveType = MoveType.Walk,
                Mins = PlayerMins,
                Maxs = PlayerMaxs,
            };

            var carry = new OwnerMoveCarry
            {
                GroundBrushNetId = 16385,
                GroundVelocity = new Vector3(0f, 0f, liftSpeedZ),
            };

            var state = new PredictedState
            {
                Origin = startPlayerOrigin,
                Velocity = Vector3.Zero,
                OnGround = true,
                OnGroundMover = true,
                MoverCarryOffset = Vector3.Zero,
            };

            // Predict 6 unacked ticks riding the elevator.
            const int ticks = 6;
            for (int i = 0; i < ticks; i++)
            {
                var input = new MovementInput { FrameTime = dt, Predicted = true };
                MoverPredictionCarry.Step(carrier, ref state, in input, in carry, colliderLead, warpzones: null);
                Assert.True(state.OnGround, $"Tick {i}: rider dropped OnGround on elevator (speed={liftSpeedZ}).");
                Assert.True(state.OnGroundMover, $"Tick {i}: rider lost OnGroundMover on elevator (speed={liftSpeedZ}).");
            }

            float expectedZ = startPlayerOrigin.Z + liftSpeedZ * dt * ticks;
            Assert.InRange(MathF.Abs(state.Origin.Z - expectedZ), 0f, 0.05f);

            // Now jump off the elevator: OnGroundMover must immediately clear and vertical jump velocity must apply.
            var jumpInput = new MovementInput { FrameTime = dt, ButtonJump = true, Predicted = true };
            MoverPredictionCarry.Step(carrier, ref state, in jumpInput, in carry, colliderLead, warpzones: null);
            Assert.False(state.OnGround);
            Assert.False(state.OnGroundMover);
            Assert.True(state.Velocity.Z > 200f);
        }
        finally
        {
            Api.Services = previous;
        }
    }

    [Fact]
    public void ViewSmoothing_SnapsWithoutLagWhenRidingNetworkedMover()
    {
        // Faithful path
        var faithful = new FaithfulViewSmoothing { StairSmoothSpeed = 200f, StepHeight = 31f };
        faithful.Apply(100f, 1f / 72f, onground: true, viewOfsZ: 35f, groundNetworkEntity: true);
        var r = faithful.Apply(108f, 1f / 72f, onground: true, viewOfsZ: 35f, groundNetworkEntity: true);
        Assert.Equal(108f, r.StairZ, 4);

        // Compare against non-mover path: without groundNetworkEntity it lags behind at 200 u/s.
        var faithfulLag = new FaithfulViewSmoothing { StairSmoothSpeed = 200f, StepHeight = 31f };
        faithfulLag.Apply(100f, 1f / 72f, onground: true, viewOfsZ: 35f, groundNetworkEntity: false);
        var rLag = faithfulLag.Apply(108f, 1f / 72f, onground: true, viewOfsZ: 35f, groundNetworkEntity: false);
        Assert.True(rLag.StairZ < 104f, "Sanity check: regular stair smoothing should glide on non-mover ground.");

        // Port path (Reconciler.GetStairSmoothOffset)
        var buf = new PredictionBuffer();
        var rec = new Reconciler(buf, new StubStep());
        rec.Reconcile(new PredictedState { Origin = new(0, 0, 100), OnGround = true }, 0, default, 0f, default);
        Assert.Equal(0f, rec.GetStairSmoothOffset(1f / 72f, groundNetworkEntity: true));
        rec.Reconcile(new PredictedState { Origin = new(0, 0, 108), OnGround = true }, 0, default, 1f / 72f, default);
        Assert.Equal(0f, rec.GetStairSmoothOffset(1f / 72f, groundNetworkEntity: true));
    }

    [Fact]
    public void ComputeRiderCarryVelocity_IncludesRotationTangentialVelocity()
    {
        var pusher = new Entity
        {
            Origin = Vector3.Zero,
            Velocity = new Vector3(0f, 0f, 50f),
            AVelocity = new Vector3(0f, 90f, 0f), // 90 deg/s CCW yaw
        };
        var rider = new Entity
        {
            Origin = new Vector3(100f, 0f, 24f),
            Mins = PlayerMins,
            Maxs = PlayerMaxs,
        };

        Vector3 vel = PhysicsContext.ComputeRiderCarryVelocity(rider, pusher);
        // Tangential velocity at r=100 along +X with +90 deg/s yaw is ≈ +157.08 u/s in +Y, plus +50 u/s in +Z.
        Assert.InRange(vel.Y, 150f, 165f);
        Assert.Equal(50f, vel.Z, 1);
    }

    private sealed class StubStep : IMovementStep
    {
        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars) { }
    }

    // =========================================================================
    //  Item 2 (#34) — Xoylent low-gravity zone vs Xonotic
    // =========================================================================

    [Fact]
    public void Xoylent_LowGravityZone_MatchesXonoticGravityImpulseAndExactBounds()
    {
        using VirtualFileSystem? vfs = TryMountMap("xoylent");
        if (vfs is null)
            return;
        var bsp = BspReader.Read(vfs.ReadBytes("maps/xoylent.bsp"));
        var built = BspCollisionBuilder.Build(bsp, options: BspCollisionOptions.DarkPlaces);
        var world = new GameWorld(built.World, EntityDict.FromBsp(bsp))
        {
            MapName = "xoylent",
            BrushModels = built.Submodels,
            MapBsp = bsp,
        };
        try
        {
            world.Boot("dm");

            Entity gravTrig = Assert.Single(world.Services.EntityTable.All, e => !e.IsFreed && e.ClassName == "trigger_gravity");
            Assert.Equal(0.375f, gravTrig.Gravity, 4);

            var impulses = world.Services.EntityTable.All
                .Where(e => !e.IsFreed && e.ClassName == "trigger_impulse")
                .ToList();
            Entity eggWind = Assert.Single(impulses, e => e.Target == "Egg_Wind");
            Entity impulseDown = Assert.Single(impulses, e => e.Target == "ImpulseDown");
            Assert.Equal(512f, eggWind.Strength, 3);
            Assert.Equal(1024f, impulseDown.Strength, 3);

            // Spawn a player inside the octagonal low-gravity well (center is x=384, y=-512, z=-3500).
            var player = world.Clients.ClientConnect(netName: "tester").Player;
            world.Clients.Spawn(player);
            player.Origin = new Vector3(384f, -512f, -3500f);
            player.Velocity = Vector3.Zero;
            player.Flags &= ~EntFlags.OnGround;
            world.Services.Entities.SetOrigin(player, player.Origin);

            // Tick 1 at Time == 0: must apply 0.375 gravity and schedule non-zero watchdog checker.
            world.Simulation.Tick();
            Assert.Equal(0.375f, player.Gravity, 4);
            Assert.NotNull(player.GravityCheck);
            Assert.True(player.GravityCheck!.NextThink > 0f);

            // Verify falling acceleration matches 0.375 * 800 = 300 u/s² (not 800 u/s²),
            // placing player outside Egg_Wind (z = -2400 is inside *31 [-5632..-2048] and above *32).
            player.Origin = new Vector3(384f, -512f, -2400f);
            player.Velocity = Vector3.Zero;
            player.Flags &= ~EntFlags.OnGround;
            world.Services.Entities.SetOrigin(player, player.Origin);
            world.Simulation.Tick();
            float dt = world.Simulation.FrameTime;
            float expectedVz = -0.375f * 800f * dt;
            Assert.InRange(player.Velocity.Z, expectedVz - 0.5f, expectedVz + 0.5f);

            // Move player into a corner OUTSIDE the octagonal *31 brush (but inside its square AABB
            // [-1152,-2048]..[1920,1024]) — ExactTriggerTouch must NOT keep low gravity active.
            player.Origin = new Vector3(-1100f, -2000f, -2400f);
            player.Velocity = Vector3.Zero;
            world.Services.Entities.SetOrigin(player, player.Origin);
            Run(world.Simulation, 0.1f);
            Assert.Equal(1f, player.Gravity, 4);
            Assert.Null(player.GravityCheck);

            // Client-side prediction with OwnerMoveCarry.Gravity = 0.375 matches server low-gravity fall.
            var carrier = new Entity
            {
                Flags = EntFlags.Client,
                Solid = Solid.Not,
                MoveType = MoveType.Walk,
                Mins = PlayerMins,
                Maxs = PlayerMaxs,
            };
            var predState = new PredictedState { Origin = new Vector3(384f, -512f, -2400f), Velocity = Vector3.Zero, OnGround = false };
            var carry = new OwnerMoveCarry { Gravity = 0.375f };
            var input = new MovementInput { FrameTime = dt, Predicted = true };
            MoverPredictionCarry.Step(carrier, ref predState, in input, in carry, Vector3.Zero, warpzones: null);
            Assert.InRange(predState.Velocity.Z, expectedVz - 0.5f, expectedVz + 0.5f);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void TriggerImpulse_RadialParsesRadiusFalloffAndRejectsCornersOutsideSphere()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        loop.InstallAsAmbient();
        try
        {
            var trig = Api.Entities.Spawn();
            trig.ClassName = "trigger_impulse";
            trig.Origin = Vector3.Zero;
            MapObjectFieldsExtra.Apply(trig, new Dictionary<string, string>
            {
                ["radius"] = "100",
                ["strength"] = "600",
                ["falloff"] = "1",
            });
            Triggers.ImpulseSetup(trig);

            Assert.Equal(100f, trig.ImpulseRadius);
            Assert.Equal(600f, trig.Strength);
            Assert.Equal(Triggers.FalloffLinear, trig.Falloff);

            // Corner of the [-100..100]^3 cube is at distance sqrt(3)*95 ≈ 164.5 > 100 -> must NOT push!
            var corner = Api.Entities.Spawn();
            corner.Flags = EntFlags.Client;
            corner.Solid = Solid.SlideBox;
            corner.Origin = new Vector3(95f, 95f, 95f);
            corner.LastPushTime = 0f;
            loop.Services.ClockImpl.Time = 0.05f;
            trig.Touch!(trig, corner);
            Assert.Equal(Vector3.Zero, corner.Velocity);

            // Inside sphere at distance 50: linear falloff gives half strength (300 * 0.05 = +15 u/s).
            var inside = Api.Entities.Spawn();
            inside.Flags = EntFlags.Client;
            inside.Solid = Solid.SlideBox;
            inside.Origin = new Vector3(50f, 0f, 0f);
            inside.LastPushTime = 0.05f;
            loop.Services.ClockImpl.Time = 0.10f;
            trig.Touch!(trig, inside);
            Assert.InRange(inside.Velocity.X, 14.5f, 15.5f);
        }
        finally
        {
            MapMover.ClearIndex();
            Api.Services = previous;
        }
    }

    // =========================================================================
    //  Item 3 (#37) — Xoylent collision bug / upward teleport near (469,-319,443)
    // =========================================================================

    [Fact]
    public void Xoylent_PipesNear469Minus319_NeverTeleportPlayerUpward()
    {
        using VirtualFileSystem? vfs = TryMountMap("xoylent");
        if (vfs is null)
            return;
        var bsp = BspReader.Read(vfs.ReadBytes("maps/xoylent.bsp"));
        var built = BspCollisionBuilder.Build(bsp, options: BspCollisionOptions.DarkPlaces);

        var previous = Api.Services;
        var loop = new SimulationLoop(built.World);
        loop.InstallAsAmbient();
        try
        {
            var phys = new PlayerPhysics();

            // Sweep all 16 horizontal walk directions from (469, -319, 408.03125) (floor z=384, eye z=443).
            // Before the fix, walking into base_pipes face=32 (-X) or face=33 (+Y) instantly teleported the
            // player +31.82u upward in one tick onto the pipe's 63° curved shoulder with vel.Z = +105 u/s.
            for (int deg = 0; deg < 360; deg += 22)
            {
                var player = new Entity
                {
                    Origin = new Vector3(469f, -319f, 408.03125f),
                    Mins = PlayerMins,
                    Maxs = PlayerMaxs,
                    Flags = EntFlags.Client | EntFlags.OnGround,
                    MoveType = MoveType.Walk,
                };

                for (int step = 0; step < 30; step++)
                {
                    float prevZ = player.Origin.Z;
                    phys.Move(player, new MovementInput
                    {
                        ViewAngles = new Vector3(0f, deg, 0f),
                        MoveValues = new Vector3(360f, 0f, 0f),
                        FrameTime = SimulationLoop.TicRate,
                    });
                    float dz = player.Origin.Z - prevZ;
                    Assert.True(dz < 2f, $"Yaw {deg}° step {step}: unexpected upward snap dz={dz:F2} at {player.Origin}");
                    Assert.True(player.Origin.Z < 412f, $"Yaw {deg}° step {step}: player climbed onto 36u pipe at {player.Origin}");
                    Assert.True(player.Velocity.Z <= 1f, $"Yaw {deg}° step {step}: spurious upward launch vel.Z={player.Velocity.Z:F2}");
                }
            }
        }
        finally
        {
            Api.Services = previous;
        }
    }

    [Fact]
    public void FlyMove_WalkableStairsStillStepUpCleanly()
    {
        // Verify rejecting steep unwalkable overhangs in FlyMove does not break normal <=31u stair steps.
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-512, -512, -32), new Vector3(512, 512, 0), SuperContents.Solid));
        world.AddBrush(Brush.FromBox(new Vector3(64, -512, 0), new Vector3(512, 512, 24), SuperContents.Solid));
        world.BuildBroadphase();

        var previous = Api.Services;
        var loop = new SimulationLoop(world);
        loop.InstallAsAmbient();
        try
        {
            var phys = new PlayerPhysics();
            var player = new Entity
            {
                Origin = new Vector3(20f, 0f, 24.03125f),
                Velocity = new Vector3(250f, 0f, 0f),
                Mins = PlayerMins,
                Maxs = PlayerMaxs,
                Flags = EntFlags.Client | EntFlags.OnGround,
                MoveType = MoveType.Walk,
            };

            for (int step = 0; step < 40; step++)
            {
                phys.Move(player, new MovementInput
                {
                    ViewAngles = Vector3.Zero,
                    MoveValues = new Vector3(360f, 0f, 0f),
                    FrameTime = SimulationLoop.TicRate,
                });
            }

            Assert.True(player.Origin.X > 90f, $"Player should step onto 24u stair, stopped at X={player.Origin.X:F2}");
            Assert.InRange(player.Origin.Z, 47.9f, 48.2f);
            Assert.True(player.OnGround);
        }
        finally
        {
            Api.Services = previous;
        }
    }

    // =========================================================================
    //  Item 4 (#41) — Jumppads intermittently shooting straight up
    // =========================================================================

    [Fact]
    public void Jumppads_SpaceElevator_All22PadsNeverShootStraightUp()
    {
        using VirtualFileSystem? vfs = TryMountMap("space-elevator");
        if (vfs is null)
            return;
        var previousServices = Api.Services;
        var previousQ3Compat = CompatRemaps.Q3CompatProvider;
        Api.Services = null!;
        CompatRemaps.Q3CompatProvider = null;
        try
        {
        var bsp = BspReader.Read(vfs.ReadBytes("maps/space-elevator.bsp"));
        var ents = EntityLumpParser.Parse(bsp.EntitiesText);

        var targets = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        foreach (var d in ents)
        {
            if (d.TryGetValue("targetname", out var tn) && d.TryGetValue("origin", out var org))
            {
                string[] p = org.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 3)
                    targets[tn] = new Vector3(
                        float.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        int padCount = 0;
        var pushed = new Entity();
        foreach (var d in ents)
        {
            if (!d.TryGetValue("classname", out var cn) || cn != "trigger_push")
                continue;
            padCount++;
            Assert.True(d.TryGetValue("model", out var mdl) && mdl.StartsWith('*'));
            Vector3 torg = default;
            Assert.True(d.TryGetValue("target", out var tgt) && targets.TryGetValue(tgt, out torg));
            float ht = d.TryGetValue("height", out var hts)
                ? float.Parse(hts, System.Globalization.CultureInfo.InvariantCulture)
                : 0f;

            BspModel model = bsp.Models[int.Parse(mdl[1..])];
            Vector3 center = (model.Mins + model.Maxs) * 0.5f;
            var tgtEnt = new Entity { Origin = torg };

            // Sweep 200 fine Z heights across the pad volume (previously 15–32% hit disc < 0 and shot straight up).
            Vector2 expectedHoriz = new(torg.X - center.X, torg.Y - center.Y);
            float expectedDist = expectedHoriz.Length();
            Assert.True(expectedDist > 10f, $"Pad {mdl}->{tgt} should have non-trivial horizontal distance.");
            Vector2 expectedDir = Vector2.Normalize(expectedHoriz);

            for (int k = 0; k < 200; k++)
            {
                Vector3 testOrg = new(center.X, center.Y, model.Mins.Z + 24f + k * 0.1f);
                Vector3 v = Jumppads.CalculateVelocity(testOrg, tgtEnt, ht, pushed);
                Vector2 vh = new(v.X, v.Y);
                Assert.True(vh.Length() > 20f,
                    $"Pad {mdl}->{tgt} at z={testOrg.Z:F2} launched nearly straight up: vel={v}");
                float align = Vector2.Dot(Vector2.Normalize(vh), expectedDir);
                Assert.True(align > 0.999f,
                    $"Pad {mdl}->{tgt} at z={testOrg.Z:F2} aimed wrong direction (dot={align:F4}): vel={v}");
            }
        }

        Assert.Equal(22, padCount);
        }
        finally
        {
            CompatRemaps.Q3CompatProvider = previousQ3Compat;
            Api.Services = previousServices;
        }
    }

    [Fact]
    public void Jumppads_CalculateVelocity_NegativeDiscriminantRoundoffLandsAtTarget()
    {
        // Specifically construct (org, target) pairs with ht==0 where float sqrt(2*g*zdist)^2 < 2*g*zdist (disc < 0).
        // Isolate ambient services and Q3-compat gravity scaling so earlier tests that load sv_gravity 730/400 cannot skew grav.
        var previousServices = Api.Services;
        var previousQ3Compat = CompatRemaps.Q3CompatProvider;
        Api.Services = null!;
        CompatRemaps.Q3CompatProvider = null;
        try
        {
        var pushed = new Entity();
        int negativeDiscHits = 0;
        for (int i = 0; i < 500; i++)
        {
            float zdist = 200f + i * 0.13f;
            float grav = 800f;
            float vz = MathF.Sqrt(2f * grav * zdist);
            float disc = vz * vz - 2f * grav * zdist;
            if (disc >= 0f)
                continue;
            negativeDiscHits++;

            var start = new Vector3(0f, 0f, 100f);
            var tgt = new Entity { Origin = new Vector3(600f, 0f, 100f + zdist) };
            Vector3 v = Jumppads.CalculateVelocity(start, tgt, 0f, pushed);

            float t = vz / grav;
            Vector3 atApex = start + v * t + new Vector3(0f, 0f, -0.5f * grav * t * t);
            Assert.True(v.X > 100f, $"Horizontal launch speed collapsed to {v.X} on disc={disc} (zdist={zdist})");
            Assert.InRange(Vector3.Distance(atApex, tgt.Origin), 0f, 0.5f);
        }

        Assert.True(negativeDiscHits > 50, "Test should exercise many 1-ULP negative-discriminant heights.");
        }
        finally
        {
            CompatRemaps.Q3CompatProvider = previousQ3Compat;
            Api.Services = previousServices;
        }
    }
}
