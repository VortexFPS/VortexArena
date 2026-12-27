using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Math;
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
public sealed class BrushMoverTests
{
    private static void Run(SimulationLoop loop, float seconds)
    {
        int ticks = (int)MathF.Ceiling(seconds / loop.TickSeconds);
        for (int i = 0; i < ticks; ++i) loop.Tick();
    }

    private static void OnMap(string map, Action<GameWorld> check, string mode = "dm")
    {
        using var vfs = new VirtualFileSystem();
        string path = $"maps/{map}.bsp";
        if (!vfs.MountContentRoot(TestPaths.Data) || !vfs.Exists(path)) return;
        var bsp = BspReader.Read(vfs.ReadBytes(path));
        var built = BspCollisionBuilder.Build(bsp);
        var world = new GameWorld(built.World, EntityDict.FromBsp(bsp))
            { MapName = map, BrushModels = built.Submodels, MapBsp = bsp };
        world.Boot(mode);
        try
        {
            Run(world.Simulation, 0.25f);
            check(world);
        }
        finally { world.Shutdown(); }
    }

    private static Entity BrushEntity(GameWorld world, string model) =>
        world.Services.EntityTable.All.Single(e => !e.IsFreed && e.Model == model);

    // Each shipped family that owns visible faces must survive the full spawn pipeline.
    // Count before material culling. Trigger and camera surfaces have separate owners.
    [Theory]
    [InlineData("_hudsetup", "dm")]
    [InlineData("afterslime", "dm")]
    [InlineData("catharsis", "dm")]
    [InlineData("courtfun", "ctf")]
    [InlineData("courtfun", "rc")]
    [InlineData("darkzone", "dm")]
    [InlineData("erbium", "dm")]
    [InlineData("finalrage", "dm")]
    [InlineData("fuse", "dm")]
    [InlineData("glowplant", "dm")]
    [InlineData("go", "ctf")]
    [InlineData("leave_em_behind", "dm")]
    [InlineData("runningmanctf", "ctf")]
    [InlineData("solarium", "dm")]
    [InlineData("space-elevator", "ctf")]
    [InlineData("stormkeep", "dm")]
    [InlineData("stormkeep", "rc")]
    [InlineData("techassault", "as")]
    [InlineData("warfare", "dm")]
    [InlineData("xoylent", "dm")]
    public void MapBrushGeometryHasALivePoseInItsGameMode(string map, string mode)
    {
        OnMap(map, world =>
        {
            var bsp = world.MapBsp!;
            var separate = MapEntityFilter.SplitEntitySubmodels(bsp, null, BrushSnapshot.UsesPose).Separate;
            var poses = new HashSet<string>();
            foreach (var e in world.Services.EntityTable.All)
                if (BrushSnapshot.TryCreate(e.Index, e, out var state) && state.Alpha != 255)
                    poses.Add(state.Model);
            var dropped = MapEntityFilter.DroppedSubmodels(bsp, new(mode, mode is "ctf" or "as", false));
            foreach (var ent in bsp.Entities)
            {
                if (!ent.TryGetValue("model", out var name) || !name.StartsWith('*')) continue;
                int index = int.Parse(name[1..]);
                if (bsp.Models[index].FaceCount == 0) continue;
                if (ent["classname"] is "trigger_warpzone" or "func_camera")
                    Assert.DoesNotContain(index, separate);
                else
                {
                    Assert.Contains(index, separate);
                    Assert.True(poses.Contains(name) == !dropped.Contains(index),
                        $"{map} {mode} {name} {ent["classname"]} rendered={poses.Contains(name)}, filtered={dropped.Contains(index)}");
                }
            }
        }, mode);
    }

    [Theory]
    [InlineData("warfare", "*4", "*7", 320)]
    [InlineData("erbium", "*9", "*10", 516)]
    public void ShootableLiftRisesWaitsAndReturns(string map, string model, string button, float travel)
    {
        OnMap(map, world =>
        {
            var door = BrushEntity(world, model);
            var trigger = BrushEntity(world, button);
            Assert.Contains(int.Parse(model[1..]), MapEntityFilter.SplitEntitySubmodels(world.MapBsp!, null, BrushSnapshot.UsesPose).Separate);
            Assert.Equal(Vector3.UnitZ, door.MoveDir);
            Assert.Equal(Vector3.UnitZ * travel, door.Pos2 - door.Pos1);
            var player = new Player { Health = 100, Flags = EntFlags.Client };
            Combat.Damage(trigger, player, player, 10, DeathTypes.Void, trigger.Origin, Vector3.Zero);
            Run(world.Simulation, 0.5f);
            Assert.InRange(door.Origin.Z, 1f, travel - 1);
            Assert.True(BrushSnapshot.TryCreate(42, door, out var pose));
            Assert.Equal(NetEntityKind.BrushCollider, pose.Kind);
            Assert.Equal(door.Origin, pose.Origin);
            Run(world.Simulation, 2);
            Assert.Equal(door.Pos2, door.Origin);
            Assert.Equal(MapMover.StateTop, door.MoverState);
            Run(world.Simulation, 5);
            Assert.Equal(door.Pos1, door.Origin);
            Assert.Equal(MapMover.StateBottom, door.MoverState);
        });
    }

    [Fact]
    public void WarfarePlayerRidesTheRealLiftBothWays()
    {
        OnMap("warfare", world =>
        {
            var lift = BrushEntity(world, "*4");
            var player = world.Clients.ClientConnect(netName: "rider").Player;
            Assert.True(world.Clients.Join(player));
            // The center of the visible platform. Trace down onto its real player clip hull.
            var floor = Api.Trace.Trace(new(-704, 304, 270), player.Mins, player.Maxs, new(-704, 304, 110),
                MoveFilter.NoMonsters, player);
            Assert.Same(lift, floor.Ent);
            Api.Entities.SetOrigin(player, floor.EndPos);
            player.Velocity = Vector3.Zero;
            Run(world.Simulation, 0.2f);
            Assert.Same(lift, player.GroundEntity);
            float bottom = player.Origin.Z;
            lift.Use!(lift, player);
            Run(world.Simulation, 2);
            Assert.Equal(lift.Pos2, lift.Origin);
            Assert.InRange(player.Origin.Z - bottom, 319.5f, 320.5f);
            Run(world.Simulation, 4);
            Assert.Equal(lift.Pos1, lift.Origin);
            Assert.InRange(player.Origin.Z - bottom, -0.5f, 0.5f);
            Assert.Same(lift, player.GroundEntity);
        });
    }

    [Fact]
    public void SpaceElevatorSensorsOpenAllSixPairsInOppositeDirections()
    {
        OnMap("space-elevator", world =>
        {
            var doors = Api.Entities.FindByClass("door").ToArray();
            Assert.Equal(12, doors.Length);
            var player = new Player { Flags = EntFlags.Client, Health = 100, Angles = new(0, 180, 0) };
            foreach (var trigger in Api.Entities.FindByClass("trigger_multiple"))
            {
                Api.Entities.SetOrigin(player, (trigger.AbsMin + trigger.AbsMax) / 2);
                trigger.Touch!(trigger, player);
            }
            Run(world.Simulation, 0.5f);
            foreach (var pair in doors.GroupBy(d => d.TargetName))
            {
                Assert.Equal(2, pair.Count());
                Assert.Contains(pair, e => e.Origin.Z > 0);
                Assert.Contains(pair, e => e.Origin.Z < 0);
            }
            Run(world.Simulation, 2);
            Assert.All(doors, e => Assert.Equal(e.Pos1, e.Origin));
        });
    }

    [Fact]
    public void TrainsResolveLaterCornersAndMove()
    {
        OnMap("xoylent", world =>
        {
            var trains = Api.Entities.FindByClass("func_train").ToDictionary(t => t, t => t.Origin);
            Assert.Equal(2, trains.Count);
            foreach (var (train, trigger) in new[] { ("*2", "*3"), ("*4", "*5") })
            {
                var follower = BrushEntity(world, trigger);
                Assert.Same(BrushEntity(world, train), follower.Aiment);
                Assert.Equal(Vector3.Zero, follower.ViewOfs);
                Assert.Equal(follower.Aiment!.Origin, follower.Origin);
            }
            Run(world.Simulation, 1.25f);
            foreach (var (train, start) in trains)
            {
                Assert.NotEqual(Vector3.Zero, start);
                Assert.NotEqual(start, train.Origin);
            }
        });
    }

    [Fact]
    public void XoylentToggleDoorsSlideApartAndComeBack()
    {
        OnMap("xoylent", world =>
        {
            var left = BrushEntity(world, "*8");
            var right = BrushEntity(world, "*9");
            left.Use!(left, left);
            right.Use!(right, right);
            Run(world.Simulation, 4);
            Assert.Equal(-48, left.Origin.X, 3);
            Assert.Equal(48, right.Origin.X, 3);
            left.Use(left, left);
            right.Use(right, right);
            Run(world.Simulation, 4);
            Assert.Equal(Vector3.Zero, left.Origin);
            Assert.Equal(Vector3.Zero, right.Origin);
        });
    }

    [Fact]
    public void TechassaultDestructionRemovesCollisionAndRenderingTogether()
    {
        OnMap("techassault", world =>
        {
            var assault = Assert.IsType<Assault>(world.GameType);
            var target = Api.Entities.FindByClass("func_assault_destructible")
                .First(e => assault.DestructibleFor(e) is { Active: true });
            Assert.True(BrushSnapshot.TryCreate(42, target, out var state));
            Assert.Equal(NetEntityKind.BrushCollider, state.Kind);
            var attacker = new Player { Team = assault.State.AttackerTeam, Health = 100 };
            Combat.Damage(target, attacker, attacker, 5000, DeathTypes.Generic, target.Origin, Vector3.Zero);
            Assert.Equal(Solid.Not, target.Solid);
            Assert.False(BrushSnapshot.TryCreate(42, target, out _));
        }, "as");
    }

    [Fact]
    public void EasedMoverCanStartBeforeTheFirstTick()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        loop.InstallAsAmbient();
        try
        {
            var mover = Api.Entities.Spawn();
            mover.MoveType = MoveType.Push;
            var goal = Vector3.UnitZ * 100;
            MapMover.CalcMove(mover, goal, MapMover.SpeedType.Linear, 100, MapMover.NullThink);
            Assert.True(float.IsFinite(mover.Velocity.LengthSquared()));
            Run(loop, 0.5f);
            Assert.InRange(mover.Origin.Z, 45, 55);
            Run(loop, 0.75f);
            Assert.Equal(goal, mover.Origin);
        }
        finally { Api.Services = previous; }
    }

    [Fact]
    public void XoylentBladesFollowTheRotorAtTwoRevolutionsPerSecond()
    {
        OnMap("xoylent", world =>
        {
            var rotor = BrushEntity(world, "*6");
            var fan = Api.Entities.FindByClass("misc_gamemodel").Single();
            Assert.Equal("models/map_xoylent/turbine_fan.md3", fan.Model);
            Assert.Equal(8f, fan.ScaleFactor);
            Assert.Same(rotor, fan.Aiment);
            Assert.Equal(new Vector3(1210, 64, 128), fan.Origin);
            for (int i = 0; i < 80; i++)
            {
                float before = fan.Angles.Y;
                world.Simulation.Tick();
                Assert.Equal(rotor.Origin, fan.Origin);
                Assert.Equal(rotor.Angles, fan.Angles);
                float delta = (fan.Angles.Y - before + 360f) % 360f;
                Assert.Equal(720f * world.Simulation.TickSeconds, delta, 3);
            }
        });
    }

    [Fact]
    public void DarkzoneGearsTurnAboutTheirMountedAxes()
    {
        OnMap("darkzone", world =>
        {
            var props = Api.Entities.FindByClass("misc_gamemodel").Where(p => p.Model.EndsWith(".obj")).ToArray();
            Assert.Equal(12, props.Length);
            Assert.Equal(8, props.Count(p => p.MapAttachment != null));
            Assert.Equal(2, props.Count(p => p.MoveType == MoveType.Follow));
            var initial = props.ToDictionary(p => p, p => Follow.RenderPose(p));
            Run(world.Simulation, 0.3f);
            foreach (var prop in props)
            {
                var (origin, angles) = Follow.RenderPose(prop);
                if (prop.Model.EndsWith("bigbolt.obj"))
                {
                    Assert.Equal(initial[prop], (origin, angles));
                    continue;
                }
                Assert.NotEqual(initial[prop].Angles, angles);
                Assert.InRange(Vector3.Distance(initial[prop].Origin, origin), 0, 0.001f);
                if (prop.Model.EndsWith("cogwheel1.obj"))
                {
                    // The axle is world Y, even though the owner's Euler component is pitch.
                    EntityRenderAxes.Axes(angles, EntityRenderAxes.ReversesPitch(prop.Model), out var axle, out _, out _);
                    Assert.Equal(1f, MathF.Abs(axle.Y), 4);
                }
            }
        });
    }

    [Fact]
    public void ContinuousMoversAdvanceAndSecretDoorReturnsHome()
    {
        OnMap("darkzone", world =>
        {
            var rotating = Api.Entities.FindByClass("func_rotating").First();
            var bobbing = Api.Entities.FindByClass("func_bobbing").First();
            var door = BrushEntity(world, "*1");
            var start = (rotating.Angles, Bob: bobbing.Origin, Door: door.Origin);
            var player = new Player { Health = 100, Flags = EntFlags.Client };
            Combat.Damage(door, player, player, 1, DeathTypes.Void, door.Origin, Vector3.Zero);
            Run(world.Simulation, 0.5f);
            Assert.Equal(new Vector3(0, 0, -16), door.Origin);
            Run(world.Simulation, 3.75f);
            Assert.InRange(Vector3.Distance(new Vector3(-128, 0, -16), door.Origin), 0, 0.001f);
            Assert.NotEqual(start.Angles, rotating.Angles);
            Assert.NotEqual(start.Bob, bobbing.Origin);
            Assert.NotEqual(start.Door, door.Origin);
            Run(world.Simulation, 20);
            Assert.Equal(start.Door, door.Origin);
            Assert.Equal(DamageMode.Yes, door.TakeDamage);
        });
    }

    [Fact]
    public void PlatformCarriesAConnectedPlayerButLeavesHollowSpaceClear()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld()) { ClientMove = static _ => { } };
        loop.InstallAsAmbient();
        try
        {
            var mins = new Vector3(-64, -64, -64);
            var maxs = new Vector3(64, 64, 0);
            var slab = Brush.FromBox(new Vector3(-64, -64, -4), maxs, SuperContents.Solid);
            BspCollisionBuilder.RegisterSubmodels(
                [new BspCollisionBuilder.Submodel("*1", mins, maxs, [slab])], loop.Services.ModelsImpl);
            var plat = Api.Entities.Spawn();
            plat.Model = "*1";
            plat.Height = 64;
            plat.Speed = 64;
            Platforms.PlatSetup(plat);
            var rider = new Player { Index = -1, Flags = EntFlags.Client | EntFlags.OnGround, Health = 100,
                GroundEntity = plat, Solid = Solid.SlideBox, MoveType = MoveType.Walk };
            Api.Entities.SetSize(rider, new(-8), new(8));
            Api.Entities.SetOrigin(rider, plat.Origin + new Vector3(0, 0, 8.03f));
            loop.Clients.Add(rider);
            Assert.DoesNotContain(rider, loop.Services.EntityTable.All);
            var other = Api.Entities.Spawn();
            other.MoveType = MoveType.Fly; // gravity-free probe inside the empty part of the bounds
            other.Solid = Solid.BBox;
            Api.Entities.SetSize(other, new(-4), new(4));
            var inGap = plat.Origin - Vector3.UnitZ * 30;
            Api.Entities.SetOrigin(other, inGap);
            Run(loop, 0.5f);
            Assert.InRange(plat.Origin.Z, -34, -30);
            Assert.InRange(rider.Origin.Z - plat.Origin.Z, 8, 8.1f);
            Assert.Equal(inGap, other.Origin);
            loop.Clients.Clear();
            plat.Reset!(plat);
            Run(loop, 1);
            Assert.Equal(plat.Pos2, plat.Origin);
            Assert.Equal(MapMover.StateBottom, plat.MoverState);
        }
        finally
        {
            MapMover.ClearIndex();
            Api.Services = previous;
        }
    }

    [Fact]
    public void RoundResetStopsTheInFlightLiftController()
    {
        OnMap("warfare", world =>
        {
            var lift = BrushEntity(world, "*4");
            lift.Use!(lift, lift);
            Run(world.Simulation, 0.5f);
            Assert.NotNull(lift.MoveController);
            lift.Reset!(lift);
            Run(world.Simulation, 2);
            Assert.Null(lift.MoveController);
            Assert.Equal(MapMover.StateBottom, lift.MoverState);
            Assert.Equal(lift.Pos1, lift.Origin);
            Assert.Equal(Vector3.Zero, lift.Velocity);
        });
    }

    [Fact]
    public void SwingingDoorAndPendulumRunOnThePusherClock()
    {
        var previous = Api.Services;
        var loop = new SimulationLoop(new CollisionWorld());
        loop.InstallAsAmbient();
        try
        {
            loop.Services.ModelsImpl.Register("*1", new(-4), new(64, 4, 4), isBrushModel: true);
            var door = Api.Entities.Spawn();
            door.Model = "*1";
            door.Speed = 90;
            door.TargetName = "swing";
            Doors.DoorRotatingSetup(door);
            Doors.RunDeferredLinks();
            var pendulum = Api.Entities.Spawn();
            pendulum.Model = "*1";
            pendulum.Freq = 1;
            MovingBrushes.PendulumSetup(pendulum);
            door.Use!(door, door);
            Run(loop, 1.25f);
            Assert.Equal(new Vector3(0, 90, 0), door.Angles);
            Assert.True(door.Maxs.Y >= 64);
            Assert.True(MathF.Abs(pendulum.Angles.Z) > 1);
            Run(loop, 4);
            Assert.Equal(Vector3.Zero, door.Angles);
        }
        finally
        {
            MapMover.ClearIndex();
            Api.Services = previous;
        }
    }

    [Fact]
    public void ClientTracesFollowTranslationRotationAndRemoval()
    {
        var es = new EngineServices(new CollisionWorld());
        var mins = new Vector3(-40, -4, -4);
        var maxs = -mins;
        var slab = Brush.FromBox(mins, maxs, SuperContents.Solid);
        BspCollisionBuilder.RegisterSubmodels([new BspCollisionBuilder.Submodel("*1", mins, maxs, [slab])], es.ModelsImpl);
        var mirror = new RemoteBrushCollision(es.Entities, new Dictionary<string, (Vector3, Vector3)> { ["*1"] = (mins, maxs) });
        var states = new Dictionary<int, NetEntityState>();
        var brush = new Entity { Model = "*1", Solid = Solid.Bsp, ClassName = "func_wall" };
        void Sync()
        {
            Assert.True(BrushSnapshot.TryCreate(42, brush, out var state));
            states[42] = state;
            mirror.Sync(states);
        }
        bool Blocked(float x, float y) => es.Trace.Trace(new(x, y, 30), default, default, new(x, y, -30),
            MoveFilter.NoMonsters, null).Fraction < 1;

        Sync();
        Assert.True(Blocked(30, 0));
        brush.Origin = new(100, 0, 0);
        brush.Angles = new(0, 90, 0);
        Sync();
        Assert.False(Blocked(30, 0));
        Assert.False(Blocked(130, 0));
        Assert.True(Blocked(100, 30));
        brush.Solid = Solid.Not;
        Sync();
        Assert.False(Blocked(100, 30));
        brush.Solid = Solid.Bsp;
        Sync();
        Assert.True(Blocked(100, 30));
        states.Clear();
        mirror.Sync(states);
        Assert.False(Blocked(100, 30));
    }

    [Fact]
    public void BrushStreamSeparatesDecorationsTriggersAndDisabledWalls()
    {
        var e = new Entity { ClassName = "func_clientillusionary", Model = "*1", Solid = Solid.Not, AlphaKey = 0.5f };
        Assert.True(BrushSnapshot.TryCreate(42, e, out var decoration));
        Assert.Equal(NetEntityKind.BrushCollider, decoration.Kind);
        Assert.True(decoration.Flags.HasFlag(NetEntityFlags.NonSolidBrush));
        Assert.Equal(128, decoration.Alpha);
        e.Inactive = true;
        Assert.False(BrushSnapshot.TryCreate(42, e, out _));
        e.Inactive = false;
        e.ClassName = "trigger_multiple";
        e.Solid = Solid.Trigger;
        Assert.False(BrushSnapshot.TryCreate(42, e, out _));
        e.ClassName = "func_breakable";
        e.Solid = Solid.Not;
        Assert.False(BrushSnapshot.TryCreate(42, e, out _));
        e.Solid = Solid.Bsp;
        Assert.True(BrushSnapshot.TryCreate(42, e, out var restored));
        Assert.Equal(NetEntityKind.BrushCollider, restored.Kind);
    }
}
