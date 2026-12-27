using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using VortexArena.Common;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Vmap;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class TeleporterGraphiteAndPredictionTests
{
    private const string GraphitePk3Path = @"C:\Users\Bryan\XonData\data\maps\graphite_b2.pk3";

    private static BspData BuildSyntheticTriggerBsp(Vector3 triggerMin, Vector3 triggerMax,
        bool degenerateHeaderBounds, Vector3 destOrigin, float destYaw)
    {
        // One trigger brush (6 outward axial planes) owned by submodel *1 with FaceCount == 0.
        var textures = new[]
        {
            new BspTexture("textures/common/trigger", 0x80 /* NoDraw */, 0x1 /* Solid */),
        };
        var planes = new[]
        {
            new BspPlane(new Vector3(-1, 0, 0), -triggerMin.X),
            new BspPlane(new Vector3( 1, 0, 0),  triggerMax.X),
            new BspPlane(new Vector3( 0,-1, 0), -triggerMin.Y),
            new BspPlane(new Vector3( 0, 1, 0),  triggerMax.Y),
            new BspPlane(new Vector3( 0, 0,-1), -triggerMin.Z),
            new BspPlane(new Vector3( 0, 0, 1),  triggerMax.Z),
        };
        var sides = new[]
        {
            new BspBrushSide(0, 0, -1),
            new BspBrushSide(1, 0, -1),
            new BspBrushSide(2, 0, -1),
            new BspBrushSide(3, 0, -1),
            new BspBrushSide(4, 0, -1),
            new BspBrushSide(5, 0, -1),
        };
        var brushes = new[] { new BspBrush(0, 6, 0) };
        var models = new[]
        {
            new BspModel(new Vector3(-2048, -2048, -512), new Vector3(2048, 2048, 512), 0, 0, 0, 0),
            new BspModel(
                degenerateHeaderBounds ? Vector3.Zero : triggerMin,
                degenerateHeaderBounds ? Vector3.Zero : triggerMax,
                FirstFace: 0, FaceCount: 0, FirstBrush: 0, BrushCount: 1),
        };
        IReadOnlyDictionary<string, string>[] entities =
        {
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["classname"] = "worldspawn" },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["classname"] = "info_player_deathmatch",
                ["origin"] = "0 0 32",
            },
            // Teleporter intentionally BEFORE destination (Graphite / Fuse lump order).
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["classname"] = "trigger_teleport",
                ["model"] = "*1",
                ["target"] = "dest1",
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["classname"] = "misc_teleporter_dest",
                ["targetname"] = "dest1",
                ["origin"] = $"{destOrigin.X} {destOrigin.Y} {destOrigin.Z}",
                ["angle"] = $"{destYaw}",
            },
        };
        return new BspData
        {
            Version = 46,
            Textures = textures,
            Planes = planes,
            BrushSides = sides,
            Brushes = brushes,
            Models = models,
            Entities = entities,
        };
    }

    [Fact]
    public void SyntheticNumFacesZeroSubmodel_WithDegenerateHeaderBounds_DerivesBoundsAndTeleports()
    {
        Vector3 trigMin = new(704f, -56f, -128f);
        Vector3 trigMax = new(736f, 56f, 16f);
        Vector3 destOrg = new(-784f, 288f, 224f);
        BspData bsp = BuildSyntheticTriggerBsp(trigMin, trigMax, degenerateHeaderBounds: true, destOrg, destYaw: 90f);

        BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp);
        BspCollisionBuilder.Submodel sm = Assert.Single(built.Submodels);
        Assert.Equal("*1", sm.Name);
        Assert.Equal(trigMin, sm.Mins);
        Assert.Equal(trigMax, sm.Maxs);
        Assert.Single(sm.Brushes);

        var world = new GameWorld(built.World, EntityDict.FromBsp(bsp)) { BrushModels = built.Submodels };
        world.Boot("dm");

        Entity tele = Assert.Single(Api.Entities.FindByClass("trigger_teleport"));
        Assert.Equal(Solid.Trigger, tele.Solid);
        Assert.Equal(trigMin, tele.AbsMin);
        Assert.Equal(trigMax, tele.AbsMax);
        Assert.NotNull(tele.Enemy);
        Assert.NotNull(tele.Touch);

        Player p = world.Clients.ClientConnect(netName: "tester").Player;
        Assert.True(world.Clients.Join(p));
        Api.Entities.SetOrigin(p, new Vector3(712f, 0f, -100f));
        p.Velocity = new Vector3(320f, 0f, 0f);
        world.Simulation.Physics.TouchAreaGrid(p);

        Assert.Equal(destOrg.X, p.Origin.X, 2);
        Assert.Equal(destOrg.Y, p.Origin.Y, 2);
        Assert.Equal(destOrg.Z + 1f, p.Origin.Z, 2);
        Assert.Equal(90f, p.Angles.Y, 2);
        Assert.Equal(320f, p.Velocity.Y, 1);
    }

    [Fact]
    public void GraphiteBsp_AllFourTeleportersAndJumppad_WorkOnServerAndRemoteClientPrediction()
    {
        if (!File.Exists(GraphitePk3Path))
            return;

        byte[] bspBytes;
        using (ZipArchive zip = ZipFile.OpenRead(GraphitePk3Path))
        {
            ZipArchiveEntry? entry = zip.GetEntry("maps/graphite_b2.bsp");
            Assert.NotNull(entry);
            using Stream s = entry!.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            bspBytes = ms.ToArray();
        }

        BspData bsp = BspReader.Read(bspBytes);
        BspCollisionBuilder.Result built = BspCollisionBuilder.Build(bsp);
        Assert.Equal(5, built.Submodels.Count);
        foreach (BspCollisionBuilder.Submodel sm in built.Submodels)
        {
            Assert.NotEqual(sm.Mins, sm.Maxs);
            Assert.Single(sm.Brushes);
        }

        // 1) Server authority path.
        var world = new GameWorld(built.World, EntityDict.FromBsp(bsp)) { BrushModels = built.Submodels };
        world.Boot("dm");

        List<Entity> teleporters = Api.Entities.FindByClass("trigger_teleport").ToList();
        Assert.Equal(4, teleporters.Count);
        foreach (Entity tele in teleporters)
        {
            Assert.Equal(Solid.Trigger, tele.Solid);
            Assert.NotNull(tele.Touch);
            Assert.NotNull(tele.Enemy);
            Assert.NotEqual(tele.AbsMin, tele.AbsMax);
        }

        // trigger_push *2 appears BEFORE target_position1 in graphite_b2.bsp; deferred init must cache .Enemy.
        Entity push = Assert.Single(Api.Entities.FindByClass("trigger_push"));
        Assert.NotNull(push.Enemy);
        Assert.Equal("target_position1", push.Enemy!.TargetName);

        Player p = world.Clients.ClientConnect(netName: "graphite_player").Player;
        Assert.True(world.Clients.Join(p));
        var serverExitOrigins = new Dictionary<string, (Vector3 Origin, Vector3 Angles)>();
        foreach (Entity tele in teleporters)
        {
            Vector3 mid = (tele.AbsMin + tele.AbsMax) * 0.5f;
            Api.Entities.SetOrigin(p, mid);
            p.Velocity = new Vector3(300f, 0f, 0f);
            p.FixAngle = false;
            world.Simulation.Physics.TouchAreaGrid(p);

            Entity dest = tele.Enemy!;
            Vector3 expected = dest.Origin + new Vector3(0f, 0f, 1f - p.Mins.Z - 24f);
            Assert.Equal(expected.X, p.Origin.X, 2);
            Assert.Equal(expected.Y, p.Origin.Y, 2);
            Assert.Equal(expected.Z, p.Origin.Z, 2);
            Assert.Equal(dest.MAngle, p.Angles);
            Assert.True(p.FixAngle);

            // Exit hull must not be embedded in solid world geometry.
            TraceResult tr = world.Services.Trace.Trace(p.Origin, p.Mins, p.Maxs, p.Origin, MoveFilter.WorldOnly, p);
            Assert.False(tr.StartSolid, $"Exit for {tele.Model} -> {dest.TargetName} starts in solid!");
            serverExitOrigins[tele.Model] = (p.Origin, p.Angles);
        }

        // 2) Pure remote client (--connect) prediction path using ClientMapTriggers.
        var clientServices = new EngineServices(built.World);
        BspCollisionBuilder.RegisterSubmodels(built.Submodels, clientServices.ModelsImpl);
        Api.Services = clientServices;
        var gt = new MapEntityFilter.GametypeContext("dm", TeamPlay: false, HaveTeamSpawns: false);
        List<Entity> clientTriggers = ClientMapTriggers.Spawn(bsp.Entities, gt);

        Assert.Equal(4, clientTriggers.Count(e => e.ClassName == "trigger_teleport"));
        Assert.Equal(1, clientTriggers.Count(e => e.ClassName == "trigger_push"));

        Entity carrier = clientServices.Entities.Spawn();
        carrier.ClassName = "player";
        carrier.Flags = EntFlags.Client | EntFlags.OnGround;
        carrier.Solid = Solid.Not;
        carrier.Mins = new Vector3(-16f, -16f, -24f);
        carrier.Maxs = new Vector3(16f, 16f, 45f);
        carrier.Size = carrier.Maxs - carrier.Mins;

        foreach (Entity tele in clientTriggers.Where(e => e.ClassName == "trigger_teleport"))
        {
            Vector3 mid = (tele.AbsMin + tele.AbsMax) * 0.5f;
            carrier.Origin = mid;
            carrier.Velocity = new Vector3(300f, 0f, 0f);
            carrier.FixAngle = false;
            TriggerTouch.PredictTeleportsAmbient(carrier);

            Assert.True(carrier.FixAngle, $"Client failed to predict {tele.Model}");
            var (svOrigin, svAngles) = serverExitOrigins[tele.Model];
            Assert.Equal(svOrigin.X, carrier.Origin.X, 2);
            Assert.Equal(svOrigin.Y, carrier.Origin.Y, 2);
            Assert.Equal(svOrigin.Z, carrier.Origin.Z, 2);
            Assert.Equal(svAngles, carrier.FixAngleAngles);
        }

        Entity clientPush = clientTriggers.Single(e => e.ClassName == "trigger_push");
        carrier.Origin = (clientPush.AbsMin + clientPush.AbsMax) * 0.5f;
        carrier.Velocity = Vector3.Zero;
        carrier.Flags |= EntFlags.OnGround;
        TriggerTouch.PredictJumppadsAmbient(carrier);
        Assert.True(carrier.Velocity.Z > 400f, $"Client failed to predict Graphite jumppad (vz={carrier.Velocity.Z})");
        Assert.False(carrier.OnGround);

        ClientMapTriggers.Remove(clientTriggers);
        Assert.Empty(clientTriggers);
    }

    [Fact]
    public void RespawnMapEntities_RunsPostSpawnDeferredInit_TeleportersJumppadsAndFollowWork()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "editor_test" };
        world.Boot("editor");

        static List<EntityDict> BuildEntities()
        {
            var tele = new EntityDict("trigger_teleport", Vector3.Zero);
            tele.Fields["target"] = "late_dest";
            tele.Fields["mins"] = "-32 -32 -32";
            tele.Fields["maxs"] = "32 32 32";

            var dest = new EntityDict("misc_teleporter_dest", new Vector3(500, 0, 64));
            dest.Fields["targetname"] = "late_dest";
            dest.Fields["angle"] = "180";

            var pad = new EntityDict("trigger_push", new Vector3(100, 0, 0));
            pad.Fields["target"] = "late_apex";
            pad.Fields["mins"] = "-16 -16 -16";
            pad.Fields["maxs"] = "16 16 16";

            var apex = new EntityDict("target_position", new Vector3(100, 0, 300));
            apex.Fields["targetname"] = "late_apex";

            var parent = new EntityDict("func_rotating", new Vector3(0, 100, 0));
            parent.Fields["targetname"] = "rot_parent";

            var prop = new EntityDict("misc_gamemodel", new Vector3(16, 100, 0));
            prop.Fields["targetname"] = "rot_child";
            prop.Fields["model"] = "models/test/cog.obj";

            var follow = new EntityDict("misc_follow");
            follow.Fields["killtarget"] = "rot_parent";
            follow.Fields["target"] = "rot_child";
            follow.Fields["spawnflags"] = Follow.Attach.ToString();

            return new List<EntityDict> { tele, dest, pad, apex, parent, prop, follow };
        }

        // Toggle twice to confirm deferred init runs cleanly AND clears stale queues each time.
        for (int pass = 0; pass < 2; pass++)
        {
            world.RespawnMapEntities(BuildEntities());

            Entity tele = Assert.Single(Api.Entities.FindByClass("trigger_teleport"));
            Entity dest = Assert.Single(Api.Entities.FindByClass("info_teleport_destination"));
            Entity pad = Assert.Single(Api.Entities.FindByClass("trigger_push"));
            Entity apex = Assert.Single(Api.Entities.FindByClass("target_position"));
            Entity prop = Assert.Single(Api.Entities.FindByClass("misc_gamemodel"));

            Assert.Same(dest, tele.Enemy);
            Assert.NotNull(tele.Touch);
            Assert.Same(apex, pad.Enemy);
            Assert.NotNull(prop.MapAttachment);
            Assert.Equal("rot_parent", prop.Aiment?.TargetName);
        }
    }

    [Fact]
    public void ClientMapTriggers_LinksTargetTeleporterDestAndHonorsGametypeFilter()
    {
        var services = new EngineServices(new CollisionWorld());
        Api.Services = services;

        IReadOnlyDictionary<string, string>[] entities =
        {
            // trigger_teleport targeting a target_teleporter that acts as a destination (no target of its own).
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["classname"] = "trigger_teleport",
                ["target"] = "tt_dest",
                ["mins"] = "-24 -24 -24",
                ["maxs"] = "24 24 24",
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["classname"] = "target_teleporter",
                ["targetname"] = "tt_dest",
                ["origin"] = "400 200 50",
                ["mangle"] = "10 -45 0",
            },
            // CTF-only teleporter that must be filtered out in DM.
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["classname"] = "trigger_teleport",
                ["target"] = "tt_dest",
                ["gametypefilter"] = "+ctf",
                ["origin"] = "1000 0 0",
                ["mins"] = "-24 -24 -24",
                ["maxs"] = "24 24 24",
            },
        };

        var dmContext = new MapEntityFilter.GametypeContext("dm", TeamPlay: false, HaveTeamSpawns: false);
        List<Entity> spawned = ClientMapTriggers.Spawn(entities, dmContext);

        Entity tele = Assert.Single(spawned, e => e.ClassName == "trigger_teleport");
        Assert.NotNull(tele.Enemy);
        Assert.Equal("info_teleport_destination", tele.Enemy!.ClassName);
        Assert.Equal(new Vector3(10f, -45f, 0f), tele.Enemy.MAngle);

        Entity carrier = services.Entities.Spawn();
        carrier.Flags = EntFlags.Client;
        carrier.Solid = Solid.Not;
        carrier.Mins = new Vector3(-16, -16, -24);
        carrier.Maxs = new Vector3(16, 16, 45);
        carrier.Origin = Vector3.Zero;
        carrier.Velocity = new Vector3(250, 0, 0);

        TriggerTouch.PredictTeleportsAmbient(carrier);
        Assert.True(carrier.FixAngle);
        Assert.Equal(new Vector3(400f, 200f, 51f), carrier.Origin);
        Assert.Equal(new Vector3(10f, -45f, 0f), carrier.FixAngleAngles);

        // Vmap overload smoke check.
        ClientMapTriggers.Remove(spawned);
        var doc = new VmapDocument();
        var veTele = new VmapEntity { Id = 1, ClassName = "trigger_teleport" };
        veTele.Fields["classname"] = "trigger_teleport";
        veTele.Fields["target"] = "vmap_dest";
        veTele.Fields["mins"] = "-24 -24 -24";
        veTele.Fields["maxs"] = "24 24 24";
        var veDest = new VmapEntity { Id = 2, ClassName = "info_teleport_destination" };
        veDest.Fields["classname"] = "info_teleport_destination";
        veDest.Fields["targetname"] = "vmap_dest";
        veDest.Fields["origin"] = "120 80 30";
        veDest.Fields["angle"] = "90";
        doc.Entities.Add(veTele);
        doc.Entities.Add(veDest);

        List<Entity> vmapSpawned = ClientMapTriggers.Spawn(doc, dmContext);
        Entity vTele = Assert.Single(vmapSpawned, e => e.ClassName == "trigger_teleport");
        Assert.NotNull(vTele.Enemy);
        Assert.Equal(new Vector3(0f, 90f, 0f), vTele.Enemy!.MAngle);
        ClientMapTriggers.Remove(vmapSpawned);
    }

    [Fact]
    public void BspMangleKey_ParsedAndPreservedOverAngleAndAngles()
    {
        var explicitMangle = new EntityDict("misc_teleporter_dest", new Vector3(10, 20, 30));
        explicitMangle.Fields["targetname"] = "d_mangle";
        explicitMangle.Fields["angle"] = "90";
        explicitMangle.Fields["mangle"] = "15 135 0";

        var explicitZeroMangle = new EntityDict("info_teleport_destination", new Vector3(40, 50, 60));
        explicitZeroMangle.Fields["targetname"] = "d_zero_mangle";
        explicitZeroMangle.Fields["angle"] = "90";
        explicitZeroMangle.Fields["mangle"] = "0 0 0";

        var angleUp = new EntityDict("misc_teleporter_dest", new Vector3(70, 80, 90));
        angleUp.Fields["targetname"] = "d_up";
        angleUp.Fields["angle"] = "-1";

        var angleDown = new EntityDict("misc_teleporter_dest", new Vector3(100, 110, 120));
        angleDown.Fields["targetname"] = "d_down";
        angleDown.Fields["angle"] = "-2";

        var selfTarget = new EntityDict("target_teleporter", new Vector3(130, 140, 150));
        selfTarget.Fields["targetname"] = "d_self";
        selfTarget.Fields["angle"] = "90";
        selfTarget.Fields["mangle"] = "-20 270 0";

        var world = new GameWorld(new CollisionWorld(), new[]
        {
            explicitMangle, explicitZeroMangle, angleUp, angleDown, selfTarget,
        });
        world.Boot("dm");

        Assert.Equal(new Vector3(15f, 135f, 0f), MapMover.FindByTargetName("d_mangle").Single().MAngle);
        Assert.Equal(Vector3.Zero, MapMover.FindByTargetName("d_zero_mangle").Single().MAngle);
        Assert.Equal(new Vector3(-90f, 0f, 0f), MapMover.FindByTargetName("d_up").Single().MAngle);
        Assert.Equal(new Vector3(90f, 0f, 0f), MapMover.FindByTargetName("d_down").Single().MAngle);
        Assert.Equal(new Vector3(-20f, 270f, 0f), MapMover.FindByTargetName("d_self").Single().MAngle);
    }

    [Theory]
    [InlineData("scripts/q3test.arena", true)]
    [InlineData("scripts/q3test.defi", true)]
    [InlineData("maps/q3test.arena", true)]
    [InlineData("maps/q3test.defi", true)]
    [InlineData("maps/other.arena", false)]
    public void Q3CompatDetection_ChecksBothMapsAndScriptsDirectories(string presentPath, bool expectedQ3Compat)
    {
        var world = new GameWorld(new CollisionWorld())
        {
            MapName = "q3test",
            ConfigReader = path => string.Equals(path, presentPath, StringComparison.OrdinalIgnoreCase) ? "{ map \"q3test\" }" : null,
        };
        world.Boot("dm");

        Assert.Equal(expectedQ3Compat, CompatRemaps.IsQ3Compat);
        Assert.Equal(expectedQ3Compat, StartItem.Q3CompatProvider?.Invoke() ?? false);
    }

    [Fact]
    public void PerFrameBatch_TriggersTeleportBetweenSubStepsBeforeHittingBackplate()
    {
        // Floor at z=0 and a solid backplate wall at x=120..152 (just behind the trigger at x=88..120),
        // matching Graphite's teleporter recess geometry.
        var cw = new CollisionWorld();
        cw.AddBrush(Brush.FromBox(new Vector3(-512, -512, -32), new Vector3(512, 512, 0), SuperContents.Solid));
        cw.AddBrush(Brush.FromBox(new Vector3(120, -128, 0), new Vector3(152, 128, 128), SuperContents.Solid));
        cw.BuildBroadphase();

        var spawn = new EntityDict("info_player_deathmatch", new Vector3(0, 0, 32));

        var tele = new EntityDict("trigger_teleport", Vector3.Zero);
        tele.Fields["target"] = "exit1";
        tele.Fields["mins"] = "88 -64 0";
        tele.Fields["maxs"] = "120 64 128";

        var dest = new EntityDict("misc_teleporter_dest", new Vector3(-300, 0, 32));
        dest.Fields["targetname"] = "exit1";
        dest.Fields["angle"] = "90";

        var world = new GameWorld(cw, new[] { spawn, tele, dest });
        world.Boot("dm");

        Player p = world.Clients.ClientConnect(netName: "batch_runner").Player;
        Assert.True(world.Clients.Join(p));
        Api.Entities.SetOrigin(p, new Vector3(70f, 0f, 24f));
        p.Velocity = new Vector3(360f, 0f, 0f);
        p.Flags |= EntFlags.OnGround;

        // Three per-frame sub-steps in a single server tick moving straight +X into the trigger + wall.
        var batch = new IMovementInput[]
        {
            new MovementInput { ViewAngles = Vector3.Zero, MoveValues = new Vector3(360, 0, 0), FrameTime = 0.01f },
            new MovementInput { ViewAngles = new Vector3(0, 90, 0), MoveValues = new Vector3(360, 0, 0), FrameTime = 0.01f },
            new MovementInput { ViewAngles = new Vector3(0, 90, 0), MoveValues = new Vector3(360, 0, 0), FrameTime = 0.01f },
        };
        world.TickMovementBatch = pl => ReferenceEquals(pl, p) ? batch : null;
        world.Simulation.Tick();

        // Must have teleported on an early sub-step (before slamming into the x=120 wall and losing X speed),
        // arriving near (-300, >0, ~33) with strong +Y velocity along dest's yaw 90 facing.
        Assert.True(p.Origin.X < -250f, $"Expected player at exit X~-300, got {p.Origin}");
        Assert.True(p.Velocity.Y > 300f, $"Expected reprojected +Y speed preserved (not killed by wall), got {p.Velocity}");
    }
}
