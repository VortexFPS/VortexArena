using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Bsp;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression coverage for moving (<c>spawnflags &amp; 1</c>) and runtime-reconnected
/// (<c>trigger_warpzone_reconnect</c>) warpzones across brush plane re-derivation, player movement, projectiles,
/// hitscan traces, split-body straddling, remote snapshot interpolation, Porto portal isolation, and remote-client
/// prediction fallback/reconciliation.
/// </summary>
[Collection("GlobalState")]
public sealed class WarpzoneDynamicTests
{
    private static void Near(Vector3 expected, Vector3 actual, float tol = 0.01f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tol, $"expected {expected}, got {actual} (tol {tol})");

    // Four planar portal brushes baked at distinct non-zero world locations:
    //   *1: x = 0   facing +X (local origin at 0 so rotating it pivots cleanly around the portal center)
    //   *2: x = 500 facing -X (non-zero baked coordinates — catches RederivePlane double-translation!)
    //   *3: y = 600 facing -Y (perpendicular third room for reconnect rewiring)
    //   *4: x = 900 facing +X (fourth room for verifying old-partner unlinking)
    private static BspData FourPortalBsp(string? entityText = null)
    {
        var verts = new List<BspVertex>();
        var tris = new List<int>();
        var faces = new List<BspFace>();
        var models = new List<BspModel> { new(Vector3.Zero, Vector3.Zero, 0, 0, 0, 0) }; // *0 worldspawn

        void AddQuad(Vector3[] q, Vector3 normal, int[] winding)
        {
            int firstVert = verts.Count;
            int firstTri = tris.Count;
            foreach (var p in q)
                verts.Add(new BspVertex(p, default, default, normal, new BspColor(255, 255, 255, 255)));
            tris.AddRange(winding);
            int faceIdx = faces.Count;
            faces.Add(new BspFace(0, -1, BspFaceType.Flat, firstVert, 4, firstTri, 6, -1, 0, 0));
            Vector3 mn = q[0], mx = q[0];
            for (int i = 1; i < q.Length; i++)
            {
                mn = Vector3.Min(mn, q[i]);
                mx = Vector3.Max(mx, q[i]);
            }
            models.Add(new BspModel(mn, mx, faceIdx, 1, 0, 0));
        }

        // *1: centered at (0, 0, 0), facing +X, 128x128 aperture
        AddQuad(
            [new(0, -64, -64), new(0, 64, -64), new(0, 64, 64), new(0, -64, 64)],
            new Vector3(1, 0, 0),
            [0, 2, 1, 0, 3, 2]);

        // *2: baked at (500, 0, 48), facing -X, 128x128 aperture
        AddQuad(
            [new(500, -64, -16), new(500, 64, -16), new(500, 64, 112), new(500, -64, 112)],
            new Vector3(-1, 0, 0),
            [0, 1, 2, 0, 2, 3]);

        // *3: baked at (200, 600, 96), facing -Y, 128x128 aperture
        AddQuad(
            [new(136, 600, 32), new(264, 600, 32), new(264, 600, 160), new(136, 600, 160)],
            new Vector3(0, -1, 0),
            [0, 2, 1, 0, 3, 2]);

        // *4: baked at (900, 200, 0), facing +X, 128x128 aperture
        AddQuad(
            [new(900, 136, -64), new(900, 264, -64), new(900, 264, 64), new(900, 136, 64)],
            new Vector3(1, 0, 0),
            [0, 2, 1, 0, 3, 2]);

        return new BspData
        {
            Textures = [new BspTexture("textures/map/portal", 0, SuperContents.Solid)],
            Vertices = verts.ToArray(),
            Triangles = tris.ToArray(),
            Faces = faces.ToArray(),
            Models = models.ToArray(),
            Entities = entityText is null ? [] : EntityLumpParser.Parse(entityText),
        };
    }

    private static (EngineServices svc, WarpzoneManager mgr) Setup()
    {
        var svc = new EngineServices(new CollisionWorld());
        Api.Services = svc;
        BspSurfaceBuilder.BuildAndAttach(FourPortalBsp(), svc.ModelsImpl);
        var mgr = new WarpzoneManager();
        WarpzoneSpawns.Sink = mgr.OnMapEntity;
        WarpzoneSpawns.ReconnectSink = mgr.OnReconnectUse;
        return (svc, mgr);
    }

    private static Entity SpawnZone(EngineServices svc, string model, string name, string target, bool moving = false)
    {
        Entity e = svc.Entities.Spawn();
        e.Model = model;
        e.TargetName = name;
        e.Target = target;
        if (moving) e.SpawnFlags |= 1;
        WarpzoneSpawns.TriggerWarpzoneSetup(e);
        return e;
    }

    [Fact]
    public void MovingWarpzone_TranslationDoesNotDoubleShiftBrushAndUpdatesAllConsumers()
    {
        (EngineServices svc, WarpzoneManager mgr) = Setup();
        Entity ba = SpawnZone(svc, "*1", "wzA", "wzB", moving: true);
        Entity bb = SpawnZone(svc, "*2", "wzB", "wzA", moving: true);
        mgr.InitMapZones();

        Warpzone a = mgr.Zones.Single(z => z.TargetName == "wzA");
        Warpzone b = mgr.Zones.Single(z => z.TargetName == "wzB");
        Near(new(0, 0, 0), a.InOrigin);
        Near(new(500, 0, 48), b.InOrigin);

        // Translate BOTH portals over two ticks — *2 has non-zero baked coords (500, 0, 48), so RederivePlane must
        // keep bb.Origin at the move delta rather than overwriting it with the world centroid.
        svc.Entities.SetOrigin(ba, new(20, 40, 0));
        svc.Entities.SetOrigin(bb, new(0, 120, 32));
        mgr.ThinkMovingZones();

        Near(new(20, 40, 0), ba.Origin);
        Near(new(0, 120, 32), bb.Origin);
        Near(new(20, 40, 0), a.InOrigin);
        Near(new(500, 120, 80), b.InOrigin);
        Near(b.InOrigin, a.OutOrigin);
        Near(a.InOrigin, b.OutOrigin);

        // Additional idle ticks must NOT drift either trigger origin or plane centroid.
        for (int i = 0; i < 5; i++)
            mgr.ThinkMovingZones();
        Near(new(20, 40, 0), ba.Origin);
        Near(new(0, 120, 32), bb.Origin);
        Near(new(20, 40, 0), a.InOrigin);
        Near(new(500, 120, 80), b.InOrigin);

        // Old pre-move aperture position no longer crosses.
        var oldCheck = new Entity { Origin = new(-4, 0, 0), Velocity = new(-400, 0, 0), Flags = EntFlags.Client };
        Assert.False(mgr.MovePlayer(oldCheck, new(4, 0, 0), predicted: true));

        // Player crossing the moved portal A emerges at moved portal B with momentum and WarpFrame updated.
        var player = new Entity
        {
            Origin = new(16, 40, 0),
            Velocity = new(-400, 0, 0),
            Angles = new(0, 180, 0),
            ViewOfs = new(0, 0, 24),
            Flags = EntFlags.Client,
        };
        Assert.True(mgr.MovePlayer(player, new(24, 40, 0), predicted: false));
        Near(new(496, 120, 80), player.Origin);
        Near(new(-400, 0, 0), player.Velocity);
        Assert.Equal((byte)1, player.WarpFrame.Serial);

        // Projectile (both server PhysicsToss and client ProjectilePredictor) agrees at the moved planes.
        var physics = new PhysicsContext(new EmptyWorld(), _ => { }) { Warpzones = mgr, FrameTime = 0.02f };
        var missile = new Entity
        {
            Origin = new(30, 40, 0),
            Velocity = new(-1000, 0, 0),
            MoveType = MoveType.FlyMissile,
        };
        var predictor = new ProjectilePredictor();
        predictor.Spawn(missile.Origin, missile.Velocity);
        predictor.Step(missile.Origin, missile.Velocity, physics.FrameTime, zones: mgr);
        MoveTypePhysics.PhysicsToss(physics, missile);
        Near(new(490, 120, 80), missile.Origin);
        Near(predictor.Position, missile.Origin);
        Near(predictor.Velocity, missile.Velocity);

        // Hitscan trace crosses the moved aperture and exits at moved B.
        var tr = WarpzoneTrace.TraceWarpzone(new EmptyWorld(), mgr, new(30, 40, 0), Vector3.Zero, Vector3.Zero,
            new(-10, 40, 0), MoveFilter.Normal, null);
        Assert.Equal(1, tr.ZonesCrossed);
        Near(new(20, 40, 0), tr.FirstCrossPoint);
        Near(new(500, 120, 80), tr.FirstExitPoint);
        Near(new(470, 120, 80), tr.Trace.EndPos);

        // Split-body straddling and remote snapshot unfolding use the moved planes.
        Assert.Same(a, WarpzoneView.Straddling(mgr, new(22, 40, 0), new(16, 16, 36)));
        Assert.Null(WarpzoneView.Straddling(mgr, new(2, 0, 0), new(16, 16, 36)));
        var interp = new InterpolationBuffer();
        interp.Note(new Snapshot { Time = 1f, Origin = new(24, 40, 0), Angles = new(0, 180, 0) }, false, 0);
        interp.Note(new Snapshot { Time = 1.05f, Origin = new(496, 120, 80), Angles = new(0, 180, 0) }, true, 1, mgr);
        Near(new(22, 40, 0), interp.Sample(1.0125f).Origin);
        Near(new(498, 120, 80), interp.Sample(1.0375f).Origin);
    }

    [Fact]
    public void MovingWarpzone_RotationUpdatesBoundsBasisCrossingAndTraces()
    {
        (EngineServices svc, WarpzoneManager mgr) = Setup();
        Entity ba = SpawnZone(svc, "*1", "wzA", "wzB", moving: true);
        SpawnZone(svc, "*2", "wzB", "wzA", moving: false);
        mgr.InitMapZones();

        Warpzone a = mgr.Zones.Single(z => z.TargetName == "wzA");
        Warpzone b = mgr.Zones.Single(z => z.TargetName == "wzB");

        // Rotate portal A +90 deg yaw around Z: +X normal rotates to +Y, aperture spans X=[-64,64], Y=0.
        ba.Angles = new Vector3(0, 90, 0);
        mgr.ThinkMovingZones();

        Near(new(0, 1, 0), a.Transform.InForward);
        Near(new(-1, 0, 0), a.Transform.OutForward);
        // Partner B's inverse transform must also reflect A's rotated exit normal!
        Near(new(0, 1, 0), b.Transform.OutForward);

        // Off-center point along the ROTATED plane (X = 40, Y = 0) would fail an unrotated AABB check (which had X in [-1, 1]).
        var player = new Entity
        {
            Origin = new(40, -4, 0),
            Velocity = new(0, -500, 0),
            Angles = new(0, -90, 0),
            Flags = EntFlags.Client,
        };
        Assert.True(mgr.MovePlayer(player, new(40, 4, 0), predicted: false));
        // Entering rotated A along -Y (against +Y InForward) emerges from B along -X (B's OutForward = -X).
        Near(new(-500, 0, 0), player.Velocity);
        Near(new(496, -40, 48), player.Origin);

        // A segment crossing at the old unrotated wing (X = 0, Y = 40) must NOT trigger.
        Assert.Null(WarpzoneTrace.FindCrossedZone(mgr, new(5, 40, 0), new(-5, 40, 0), null, out _));

        // Hitscan ray crossing rotated A at X = 40 enters and emerges cleanly in B's room.
        var ray = WarpzoneTrace.TraceWarpzone(new EmptyWorld(), mgr, new(40, 10, 0), Vector3.Zero, Vector3.Zero,
            new(40, -10, 0), MoveFilter.Normal, null);
        Assert.Equal(1, ray.ZonesCrossed);
        Near(new(40, 0, 0), ray.FirstCrossPoint);
        Near(new(500, -40, 48), ray.FirstExitPoint);

        // Straddling and observer overlap also track the rotated bounds.
        Assert.Same(a, WarpzoneView.Straddling(mgr, new(40, 2, 0), new(16, 16, 36)));
        Entity obs = svc.Entities.Spawn();
        obs.Solid = Solid.Not;
        svc.Entities.SetSize(obs, new(-4, -4, -4), new(4, 4, 4));
        svc.Entities.SetOrigin(obs, new(40, -1, 0));
        mgr.WarpObservers([obs]);
        Near(new(499, -40, 48), obs.Origin);
    }

    [Fact]
    public void MovingWarpzone_StaticEntryTracksMovingPartnerAndMovingAiment()
    {
        (EngineServices svc, WarpzoneManager mgr) = Setup();
        // Only B is marked moving; A is static. Moving B must still update A -> B's transform!
        SpawnZone(svc, "*1", "wzA", "wzB", moving: false);
        Entity bb = SpawnZone(svc, "*2", "wzB", "wzA", moving: true);

        Entity pos = svc.Entities.Spawn();
        pos.Origin = new(500, 0, 48);
        pos.Angles = new(0, 180, 0);
        pos.Target = "wzB";
        WarpzoneSpawns.TriggerWarpzonePositionSetup(pos);

        mgr.InitMapZones();

        Warpzone a = mgr.Zones.Single(z => z.TargetName == "wzA");
        Warpzone b = mgr.Zones.Single(z => z.TargetName == "wzB");

        // Move only B -> crossing static A must land at B's new world position.
        svc.Entities.SetOrigin(bb, new(0, 200, 0));
        pos.Origin = new(500, 200, 48);
        mgr.ThinkMovingZones();
        Near(new(500, 200, 48), a.OutOrigin);

        var e = new Entity { Origin = new(-4, 0, 0), Velocity = new(-300, 0, 0), Flags = EntFlags.Client };
        Assert.True(mgr.MovePlayer(e, new(4, 0, 0), predicted: true));
        Near(new(496, 200, 48), e.Origin);

        // Roll ONLY B's explicit aiment by 90 deg -> ThinkMovingZones must detect the aiment change and rotate the roll.
        pos.Angles = new(0, 180, 90);
        mgr.ThinkMovingZones();
        Near(new(0, 1, 0), b.Transform.InUp);
        Near(new(0, 1, 0), a.Transform.OutUp);
    }

    [Fact]
    public void ReconnectByTarget_RewiresDestinationUnlinksOldPartnersAndPreservesPortoPortals()
    {
        (EngineServices svc, WarpzoneManager mgr) = Setup();
        Entity ba = SpawnZone(svc, "*1", "wzA", "wzB");
        Entity bb = SpawnZone(svc, "*2", "wzB", "wzA");
        Entity bc = SpawnZone(svc, "*3", "wzC", "wzD");
        Entity bd = SpawnZone(svc, "*4", "wzD", "wzC");
        mgr.InitMapZones();

        Warpzone a = mgr.Zones.Single(z => z.TargetName == "wzA");
        Warpzone b = mgr.Zones.Single(z => z.TargetName == "wzB");
        Warpzone c = mgr.Zones.Single(z => z.TargetName == "wzC");
        Warpzone d = mgr.Zones.Single(z => z.TargetName == "wzD");
        Assert.Same(b, a.Partner);
        Assert.Same(d, c.Partner);

        // Add a player-owned Porto portal pair — map reconnects must never disturb it.
        Entity owner = svc.Entities.Spawn();
        owner.Flags = EntFlags.Client;
        var pIn = mgr.Add(new Warpzone
        {
            InOrigin = new(-300, 0, 0), InAngles = Vector3.Zero,
            TargetName = "porto_1_in", Target = "porto_1_out", Owner = owner, IsInPortal = true,
        });
        var pOut = mgr.Add(new Warpzone
        {
            InOrigin = new(-600, 0, 0), InAngles = new(0, 180, 0),
            TargetName = "porto_1_out", Target = "porto_1_in", Owner = owner, IsInPortal = false,
        });
        mgr.LinkPair(pIn, pOut);

        // Rewire A <-> C (dropping B and D) and fire a targeted trigger_warpzone_reconnect targeting "wzC".
        a.Target = "wzC";
        c.Target = "wzA";
        b.Target = "";
        d.Target = "";
        Entity reconnect = svc.Entities.Spawn();
        reconnect.Target = "wzC";
        WarpzoneSpawns.TriggerWarpzoneReconnectSetup(reconnect);
        reconnect.Use!(reconnect, owner);

        // A <-> C linked; B and D cleanly unlinked; brush origins untouched (no double-translation).
        Assert.True(a.Linked && c.Linked);
        Assert.Same(c, a.Partner);
        Assert.Same(a, c.Partner);
        Assert.False(b.Linked);
        Assert.Null(b.Partner);
        Assert.False(d.Linked);
        Assert.Null(d.Partner);
        Near(Vector3.Zero, ba.Origin);
        Near(Vector3.Zero, bb.Origin);
        Near(Vector3.Zero, bc.Origin);
        Near(Vector3.Zero, bd.Origin);

        // Porto pair stayed linked through targeted reconnect and full Reconnect().
        Assert.True(pIn.Linked && pOut.Linked);
        Assert.Same(pOut, pIn.Partner);

        // Player crossing A now exits into Room C (facing -Y) instead of Room B (facing -X).
        var mover = new Entity
        {
            Origin = new(-4, 0, 0),
            Velocity = new(-500, 0, 0),
            Angles = new(0, 180, 0),
            Flags = EntFlags.Client,
        };
        Assert.True(mgr.MovePlayer(mover, new(4, 0, 0), predicted: false));
        Near(new(200, 596, 96), mover.Origin);
        Near(new(0, -500, 0), mover.Velocity);
        Near(new(0, -90, 0), mover.Angles);

        // Former partner B is inert: crossing B does not warp players or traces.
        var staleCross = new Entity { Origin = new(504, 0, 48), Velocity = new(500, 0, 0), Flags = EntFlags.Client };
        Assert.False(mgr.MovePlayer(staleCross, new(496, 0, 48), predicted: false));
        Assert.Null(WarpzoneTrace.FindCrossedZone(mgr, new(490, 0, 48), new(510, 0, 48), null, out _));

        // Full Reconnect() also preserves Porto portals and keeps A <-> C exact without drifting origins.
        mgr.Reconnect();
        Assert.True(a.Linked && c.Linked && pIn.Linked && pOut.Linked);
        Assert.False(b.Linked || d.Linked);
        Near(new(200, 600, 96), c.InOrigin);
        Near(Vector3.Zero, bc.Origin);
    }

    [Fact]
    public void ServerAuthoritativeDynamicCrossing_ReconcilesCleanlyWhenStaticPredictionIsDisabled()
    {
        // On maps with moving or reconnected warpzones, BspWarpzoneViews.PredictionKey returns "" so remote clients
        // run with local static warpzone prediction disabled (EmptyStep on client), while the server runs MovePlayer
        // and sends the updated position + WarpFrame in the snapshot. Verify client aim & replay stay exact.
        (EngineServices svc, WarpzoneManager serverZones) = Setup();
        Entity ba = SpawnZone(svc, "*1", "wzA", "wzB", moving: true);
        SpawnZone(svc, "*2", "wzB", "wzA", moving: false);
        serverZones.InitMapZones();

        // Move portal A before crossing.
        svc.Entities.SetOrigin(ba, new(100, 0, 0));
        serverZones.ThinkMovingZones();

        // Verify PredictionKey refuses static remote prediction for this moving-zone map.
        var bsp = FourPortalBsp("""
            { "classname" "trigger_warpzone" "model" "*1" "targetname" "wzA" "target" "wzB" "spawnflags" "1" }
            { "classname" "trigger_warpzone" "model" "*2" "targetname" "wzB" "target" "wzA" }
            """);
        Assert.Empty(BspWarpzoneViews.PredictionKey(bsp, serverZones));

        // Client predicts locally without warpzones (server-authoritative dynamic map).
        var clientInput = new PredictionBuffer();
        var clientReconciler = new Reconciler(clientInput, new LinearWalk(null));
        var seed = new PredictedState { Origin = new(104, 0, 0), Velocity = new(-400, 0, 0) };

        // Command 1 crosses moved portal A on the server; Command 2 turns mouse in the exit room afterwards.
        var cmd1 = new InputCommand { DeltaTime = 0.02f, ViewAngles = new(0, 180, 0) };
        clientInput.Push(cmd1);
        var pred1 = clientReconciler.Predict(seed, 0, default, 0);
        // Local unpredicted state stayed in Room A (x=96) with default WarpFrame.
        Near(new(96, 0, 0), pred1.Origin);
        Assert.Equal(default, pred1.WarpFrame);

        // Server executes Command 1 through the moved portal.
        var serverPlayer = new Entity
        {
            Origin = seed.Origin,
            Velocity = seed.Velocity,
            Angles = cmd1.ViewAngles,
            Flags = EntFlags.Client,
        };
        Vector3 prevOrigin = serverPlayer.Origin;
        serverPlayer.Origin += serverPlayer.Velocity * cmd1.DeltaTime;
        Assert.True(serverZones.MovePlayer(serverPlayer, prevOrigin, predicted: false));
        Near(new(496, 0, 48), serverPlayer.Origin);
        Assert.Equal((byte)1, serverPlayer.WarpFrame.Serial);

        // Client turns mouse by +15 deg yaw in command 2 before snapshot 1 arrives.
        var cmd2 = new InputCommand { DeltaTime = 0.02f, ViewAngles = new(5, 195, 0) };
        clientInput.Push(cmd2);
        var pred2 = clientReconciler.Predict(seed, 0, default, 0);

        // Snapshot acknowledging command 1 arrives with server's post-crossing origin & WarpFrame (wire round-trip).
        var writer = new BitWriter();
        WarpFrameWire.Write(writer, serverPlayer.WarpFrame);
        var reader = new BitReader(writer.WrittenSpan);
        WarpFrame wireFrame = WarpFrameWire.Read(ref reader);
        Assert.Equal(serverPlayer.WarpFrame, wireFrame);

        var auth1 = new PredictedState
        {
            Origin = serverPlayer.Origin,
            Velocity = serverPlayer.Velocity,
            WarpFrame = wireFrame,
        };
        var reconciled = clientReconciler.Reconcile(auth1, 1, default, 1, pred2);

        // After reconciling command 1 and replaying command 2, client lands in Room B at the exact server path,
        // and converting the client's local aim from pred2.WarpFrame to reconciled.WarpFrame preserves the +15 deg turn!
        Near(new(488, 0, 48), reconciled.Origin);
        Near(new(-400, 0, 0), reconciled.Velocity);
        Assert.Equal(wireFrame, reconciled.WarpFrame);
        Vector3 convertedAim = reconciled.WarpFrame.ConvertFrom(pred2.WarpFrame, cmd2.ViewAngles);
        Near(wireFrame.ToRoom(cmd2.ViewAngles), convertedAim);
    }

    [Fact]
    public void RemoteTopologyFollowsMovementAndReconnectWithoutReplacingMeshes()
    {
        var (services, server) = Setup();
        Entity a = SpawnZone(services, "*1", "a", "b", moving: true);
        SpawnZone(services, "*2", "b", "");
        SpawnZone(services, "*3", "c", "");
        server.InitMapZones();
        var remote = new WarpzoneStateWire.Receiver();
        int bindings = 0;
        remote.MembershipChanged += () => bindings++;
        void Publish()
        {
            var writer = new BitWriter();
            WarpzoneStateWire.Write(writer, server.Zones.Select(z => new WarpzoneStateWire.Entry(
                int.Parse(z.Trigger!.Model[1..]), z.Partner is null ? 0 : int.Parse(z.Partner.Trigger!.Model[1..]),
                z.Trigger.Origin, z.Trigger.Angles, z.Trigger.Mins, z.Trigger.Maxs, z.InOrigin, z.InAngles)).ToArray());
            var reader = new BitReader(writer.WrittenSpan);
            Assert.True(remote.Receive(ref reader));
            Assert.Equal(0, reader.Remaining);
        }

        Publish();
        var entry = remote.Manager.Zones[0];
        Assert.Same(remote.Manager.Zones[1], entry.Partner);
        services.Entities.SetOrigin(a, new(38, 83, 1));
        a.Angles = new(0, 90, 0);
        server.ThinkMovingZones();
        Publish();
        Assert.Same(entry, remote.Manager.Zones[0]);
        Near(a.Origin, entry.Trigger!.Origin);
        Near(a.Angles, entry.Trigger.Angles);
        Assert.True(entry.Transform.Matches(server.Zones[0].Transform));

        server.Zones[0].Target = "c";
        server.Reconnect();
        Publish();
        Assert.Same(remote.Manager.Zones[2], entry.Partner);
        Assert.False(remote.Manager.Zones[1].Linked);
        Assert.Equal(1, bindings);
        var t = server.Zones[0].Transform;
        var player = new Entity { Origin = t.InOrigin - 3 * t.InForward, Velocity = -360 * t.InForward };
        Assert.True(remote.Manager.MovePlayer(player, t.InOrigin + t.InForward, predicted: true));
        Near(t.OutOrigin + 3 * t.OutForward, player.Origin);
        Near(360 * t.OutForward, player.Velocity);
    }

    [Fact]
    public void InvalidOrPartialPortalSetCannotCorruptLiveState()
    {
        var remote = new WarpzoneStateWire.Receiver();
        var zone = new WarpzoneStateWire.Entry(1, 0, default, default, -Vector3.One, Vector3.One, default, default);
        var writer = new BitWriter();
        bool Apply(params WarpzoneStateWire.Entry[] entries)
        {
            writer.Reset();
            WarpzoneStateWire.Write(writer, entries);
            var reader = new BitReader(writer.WrittenSpan);
            return remote.Receive(ref reader);
        }
        Assert.True(Apply(zone));
        var original = remote.Manager;
        Assert.False(Apply(zone, zone));
        Assert.False(Apply(zone with { Destination = 9 }));
        Assert.False(Apply(zone with { Model = 0 }));
        Assert.False(Apply(zone with { Mins = new(5) }));
        Assert.False(Apply(zone with { PlaneAngles = new(float.NaN) }));
        var truncated = new BitReader(writer.WrittenSpan[..^1]);
        Assert.False(remote.Receive(ref truncated));
        Assert.Same(original, remote.Manager);
        Assert.Single(original.Zones);
        Assert.True(Apply());
        Assert.Empty(remote.Manager.Zones);
    }

    private sealed class LinearWalk(WarpzoneManager? zones) : IMovementStep
    {
        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            var e = new Entity
            {
                Origin = state.Origin + state.Velocity * cmd.DeltaTime,
                Velocity = state.Velocity,
                WarpFrame = state.WarpFrame,
                Angles = state.WarpFrame.ToRoom(cmd.ViewAngles),
                Flags = EntFlags.Client,
            };
            zones?.MovePlayer(e, state.Origin, true);
            state.Origin = e.Origin;
            state.Velocity = e.Velocity;
            state.WarpFrame = e.WarpFrame;
        }
    }

    private sealed class EmptyWorld : ITraceService
    {
        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore) =>
            new() { Fraction = 1f, EndPos = end };

        public int PointContents(Vector3 point) => 0;
        public bool CheckPvs(Vector3 a, Vector3 b) => true;
    }
}
