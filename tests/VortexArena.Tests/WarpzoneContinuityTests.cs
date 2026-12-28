using System.Numerics;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class WarpzoneContinuityTests
{
    private static void Near(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) < 0.001f, $"expected {expected}, got {actual}");

    // Thin brushes, perpendicular rooms and a 48 unit floor change. No server edicts on a remote client.
    private static WarpzoneManager Pair()
    {
        var zones = new WarpzoneManager();
        void Add(Vector3 origin, float yaw, string name, string target, Vector3 extent) =>
            zones.Add(new Warpzone
            {
                InOrigin = origin, InAngles = new(0, yaw, 0), TargetName = name, Target = target,
                Trigger = new Entity { Origin = origin, Mins = -extent, Maxs = extent }
            });
        Add(default, 0, "a", "b", new(1, 64, 64));
        Add(new(500, 0, 48), 90, "b", "a", new(64, 1, 64));
        zones.Link();
        return zones;
    }

    [Fact]
    public void RolledPortalsPreserveTheCompleteCameraBasis()
    {
        var t = new WarpzoneTransform(new(55, 9, -2), new(20, 50, 30), new(-42, 96, 40), new(70, -20, -45));
        Vector3 point = new(44, 2, -10);
        Near(point, t.Inverse().TransformOrigin(t.TransformOrigin(point)));
        Vector3 view = new(-30, 171, 17);
        QMath.AngleVectors(view, out var f, out _, out var u);
        QMath.AngleVectors(t.TransformAngles(view), out var tf, out _, out var tu);
        Near(t.Rotate(f), tf);
        Near(t.Rotate(u), tu);
    }

    [Fact]
    public void ProjectileSweepsBothRoomsAndBouncesOnlyAgainstTheExitWall()
    {
        var sim = new ProjectilePredictor();
        sim.Spawn(new(10, 0, 0), new(-1000, 0, 0));
        int calls = 0;
        ProjectileTraceHit Wall(Vector3 start, Vector3 end)
        {
            calls++;
            return start.X > 400 ? new(true, new(500, 6, 48), -Vector3.UnitY)
                : new(true, new(-5, 0, 0), Vector3.UnitX);
        }
        Near(new(500, 6, 48), sim.Step(sim.Position, sim.Velocity, 0.02f, Wall, true, 1, Pair()));
        Near(new(0, -1000, 0), sim.Velocity);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(80, false)]
    public void ServerMissileAndPredictionAgreeEvenWhenEndMissesThinBrush(int y, bool crosses)
    {
        var zones = Pair();
        var physics = new PhysicsContext(new EmptyWorld(), _ => { }) { Warpzones = zones, FrameTime = 0.02f };
        var e = new Entity { Origin = new(10, y, 0), Velocity = new(-1000, 0, 0), MoveType = MoveType.FlyMissile };
        var sim = new ProjectilePredictor();
        sim.Spawn(e.Origin, e.Velocity);
        sim.Step(e.Origin, e.Velocity, physics.FrameTime, zones: zones);
        MoveTypePhysics.PhysicsToss(physics, e);
        Near(crosses ? new(500, 10, 48) : new(-10, y, 0), e.Origin);
        Near(sim.Position, e.Origin);
        Near(sim.Velocity, e.Velocity);
    }

    [Fact]
    public void StormkeepRemoteBrushDataSupportsMovementInBothDirections()
    {
        string path = System.IO.Path.Combine(TestPaths.Data, "maps", "stormkeep.pk3");
        if (!System.IO.File.Exists(path)) return;
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        using var file = zip.GetEntry("maps/stormkeep.bsp")!.Open();
        using var buffer = new System.IO.MemoryStream();
        file.CopyTo(buffer);
        var bsp = BspReader.Read(buffer.ToArray());
        var services = new EngineServices(BspCollisionBuilder.Build(bsp).World);
        BspSurfaceBuilder.BuildAndAttach(bsp, services.ModelsImpl);
        var zones = BspWarpzoneViews.StaticZones(bsp, new("dm", false, false), services.Surfaces);
        Assert.Equal(2, zones.Zones.Count);
        foreach (var zone in zones.Zones)
        {
            var t = zone.Transform;
            var e = new Entity
            {
                Origin = t.InOrigin - t.InForward * 4, Velocity = -t.InForward * 500,
                Mins = new(-16, -16, -24), Maxs = new(16, 16, 45), ViewOfs = new(0, 0, 24),
                Flags = EntFlags.Client | EntFlags.OnGround
            };
            Assert.True(zones.MovePlayer(e, t.InOrigin + t.InForward * 4, true, services.Trace));
            Near(t.OutOrigin + t.OutForward * 4, e.Origin);
            Near(t.OutForward * 500, e.Velocity);
            Assert.False(e.OnGround);
        }
    }

    [Theory]
    [InlineData(35)]
    [InlineData(20)]
    public void CrossingReseedsStairsButPreservesStandingOrCrouchingHeight(float height)
    {
        var smoother = new FaithfulViewSmoothing();
        var before = smoother.Apply(-8, 0.1f, true, height);
        smoother.CrossWarp();
        var after = smoother.Apply(40, 1f / 144, true, height);
        Assert.Equal(48, after.StairZ - before.StairZ);
        Assert.Equal(height, after.ViewHeightZ, 4);
    }

    [Fact]
    public void SnapshotsInterpolateInOneRoomAtATime()
    {
        var zones = Pair();
        var remote = new InterpolationBuffer();
        remote.Note(new Snapshot { Time = 1, Origin = new(5, 0, 0), Angles = new(0, 180, 0) }, false, 0);
        remote.Note(new Snapshot { Time = 1.05f, Origin = new(500, 5, 48), Angles = new(0, 90, 0) }, true, 1, zones);
        Near(new(2.5f, 0, 0), remote.Sample(1.0125f).Origin);
        Near(new(500, 2.5f, 48), remote.Sample(1.0375f).Origin);
        Near(new(0, 90, 0), remote.Sample(1.0375f).Angles);
        Assert.False(WarpzoneView.TryUnfold(zones, new(5, 90, 0), new(590, 5, 48), out _));
    }

    [Fact]
    public void RespawnThatLooksLikeAWarpTransitStillSnaps()
    {
        // [T76] The same death→spawn geometry as above passes the unfold test, but SpawnParity flipped: it is a
        // respawn (e.g. folded into one update by a replay fast-forward or rewind step), so it must not glide.
        var zones = Pair();
        var remote = new InterpolationBuffer();
        remote.Note(new Snapshot { Time = 1, Origin = new(5, 0, 0), Angles = new(0, 180, 0) }, false, 0);
        remote.Note(new Snapshot { Time = 1.05f, Origin = new(500, 5, 48), Angles = new(0, 90, 0) }, true, 1, zones,
            respawned: true);
        Near(new(500, 5, 48), remote.Sample(1.0125f).Origin);
        Near(new(500, 5, 48), remote.Sample(1.0375f).Origin);

        // and without a zone in play a respawn snaps even when the flag was lost and the jump is short
        var plain = new InterpolationBuffer();
        plain.Note(new Snapshot { Time = 1, Origin = new(0, 0, 0) }, false, 0);
        plain.Note(new Snapshot { Time = 1.05f, Origin = new(100, 0, 0) }, false, 1, respawned: true);
        Near(new(100, 0, 0), plain.Sample(1.025f).Origin);
    }

    [Fact]
    public void SplitBodyUsesComplementaryPlanesAndStopsAtTheRim()
    {
        var zones = Pair();
        var extent = new Vector3(16, 16, 36);
        Assert.Null(WarpzoneView.Straddling(zones, new(18, 0, 0), extent));
        Assert.Null(WarpzoneView.Straddling(zones, new(0, 90, 0), extent));
        var t = WarpzoneView.Straddling(zones, new(3, 0, 0), extent)!.Transform;
        foreach (float x in new[] { -15f, -0.1f, 0.1f, 15f })
        {
            Vector3 vertex = new(x, 8, 15);
            Assert.NotEqual(Vector3.Dot(vertex - t.InOrigin, t.InForward) >= 0,
                Vector3.Dot(t.TransformOrigin(vertex) - t.OutOrigin, t.OutForward) >= 0);
        }
    }

    [Fact]
    public void CommandBatchCanCrossAndImmediatelyReverseWithoutLosingMouseInput()
    {
        var zones = Pair();
        var server = new Entity { Flags = EntFlags.Client, Origin = new(-4, 0, 0),
            ViewOfs = new(0, 0, 24), Angles = new(10, 180, 0), Velocity = new(-800, 0, 0) };
        Assert.True(zones.MovePlayer(server, new(4, 0, 0), false));
        Near(new(500, 4, 48), server.Origin);
        Near(new(10, 90, 0), server.Angles);
        Assert.False(server.FixAngle);
        var mouse = new Vector3(12, 105, 0);
        var neutral = server.WarpFrame.ToCommand(mouse);
        Near(mouse, server.WarpFrame.ToRoom(neutral));
        var before = server.Origin;
        server.Origin = new(500, -4, 48);
        server.Angles = mouse;
        Assert.True(zones.MovePlayer(server, before, false));
        Near(new(4, 0, 0), server.Origin);
        Near(neutral, server.Angles);
        Assert.Equal(default, server.WarpFrame.Rotation);
        Assert.Equal(2, server.WarpFrame.Serial);
    }

    private sealed class Walk(WarpzoneManager zones) : IMovementStep
    {
        public void Step(ref PredictedState state, in InputCommand cmd, in PlayerState vars)
        {
            var e = new Entity { Origin = state.Origin + state.Velocity * cmd.DeltaTime,
                Velocity = state.Velocity, WarpFrame = state.WarpFrame,
                Angles = state.WarpFrame.ToRoom(cmd.ViewAngles), Flags = EntFlags.Client };
            zones.MovePlayer(e, state.Origin, true);
            state.Origin = e.Origin;
            state.Velocity = e.Velocity;
            state.WarpFrame = e.WarpFrame;
        }
    }

    [Theory]
    [InlineData(60)]
    [InlineData(72)]
    [InlineData(144)]
    [InlineData(240)]
    public void DelayedAcksAndRepeatedReplaysKeepAimAndDoNotMutateRetransmissions(int hz)
    {
        var input = new PredictionBuffer();
        var replay = new Reconciler(input, new Walk(Pair()));
        var seed = new PredictedState { Origin = new(1, 0, 0), Velocity = new(-720, 0, 0) };
        var first = new InputCommand { DeltaTime = 1f / hz, ViewAngles = new(0, 180, 0) };
        input.Push(first);
        var crossed = replay.Predict(seed, 0, default, 0);
        var frame = crossed.WarpFrame;
        Assert.NotEqual(default, frame);
        var aim = new Vector3(8, 112, 0);
        input.Push(new InputCommand { DeltaTime = first.DeltaTime, ViewAngles = frame.ToCommand(aim) });
        var predicted = replay.Predict(seed, 0, default, 0);
        for (int i = 0; i < 4; i++)
        {
            var again = replay.Reconcile(seed, 0, default, 0, predicted);
            Near(predicted.Origin, again.Origin);
            Near(aim, again.WarpFrame.ToRoom(frame.ToCommand(aim)));
            Assert.Equal(0, replay.LastReconcileError);
        }
        Assert.True(input.TryGet(1, out var resent));
        Assert.Equal(first.ViewAngles, resent.ViewAngles);
        var writer = new BitWriter();
        WarpFrameWire.Write(writer, frame);
        var reader = new BitReader(writer.WrittenSpan);
        crossed.WarpFrame = WarpFrameWire.Read(ref reader);
        Assert.Equal(frame, crossed.WarpFrame);
        var confirmed = replay.Reconcile(crossed, 1, default, 1, predicted);
        Near(predicted.Origin, confirmed.Origin);
        Near(aim, confirmed.WarpFrame.ConvertFrom(frame, aim));
        var denied = replay.Reconcile(new PredictedState { Origin = new(3, 0, 0) }, 2, default, 2, confirmed);
        Near(frame.ToCommand(aim), denied.WarpFrame.ConvertFrom(frame, aim));
    }

    [Fact]
    public void DroppedCrossingPacketRecoversBothRoomsFromRedundantInputs()
    {
        var client = new PredictionBuffer();
        var replay = new Reconciler(client, new Walk(Pair()));
        var seed = new PredictedState { Origin = new(6, 0, 0), Velocity = new(-360, 0, 0) };
        var predicted = seed;
        // Lose the packet at the crossing and the next packet with a mouse turn.
        // Only the third datagram gets through, carrying commands from both rooms.
        Vector3[] views = [new(0, 180, 0), new(3, 98, 0), new(7, 112, 0)];
        foreach (var view in views)
        {
            client.Push(new InputCommand { DeltaTime = 0.02f, ViewAngles = predicted.WarpFrame.ToCommand(view) });
            predicted = replay.Predict(seed, 0, default, 0);
        }
        var packet = new BitWriter();
        client.WriteRedundant(packet);
        var reader = new BitReader(packet.WrittenSpan);
        Assert.Equal(views.Length, reader.ReadByte());
        var zones = Pair();
        var server = new Entity { Origin = seed.Origin, Velocity = seed.Velocity, Flags = EntFlags.Client };
        for (int i = 0; i < views.Length; ++i)
        {
            var cmd = InputCommand.Deserialize(ref reader);
            Assert.Equal((uint)i + 1, cmd.Seq);
            server.Angles = server.WarpFrame.ToRoom(cmd.ViewAngles);
            Near(views[i], server.Angles);
            var start = server.Origin;
            server.Origin += server.Velocity * cmd.DeltaTime;
            Assert.Equal(i == 0, zones.MovePlayer(server, start, false));
        }
        Assert.False(reader.BadRead);
        Near(predicted.Origin, server.Origin);
        Near(predicted.Velocity, server.Velocity);
        Assert.Equal(predicted.WarpFrame, server.WarpFrame);
        Assert.Equal(1, server.WarpFrame.Serial);
    }

    [Fact]
    public void ElevationOnlyCrossingStillResetsSmoothingAndPreservesAim()
    {
        var transform = new WarpzoneTransform(default, default, new(0, 0, 100), new(0, 180, 0));
        WarpFrame frame = default(WarpFrame).Cross(transform);
        Assert.NotEqual(default, frame);
        var aim = new Vector3(45, 230, 0);
        Assert.Equal(aim, frame.ToRoom(aim));
        var writer = new BitWriter();
        WarpFrameWire.Write(writer, frame);
        var reader = new BitReader(writer.WrittenSpan);
        Assert.Equal(frame, WarpFrameWire.Read(ref reader));
    }

    [Fact]
    public void StopBeforeSolidAndIgnoreFreedOrBackFacingApertures()
    {
        var zones = Pair();
        var sim = new ProjectilePredictor();
        sim.Spawn(new(5, 0, 0), new(-1000, 0, 0));
        Near(new(2, 0, 0), sim.Step(sim.Position, sim.Velocity, 0.02f,
            (_, _) => new(true, new(2, 0, 0), Vector3.UnitX), zones: zones));
        Assert.Null(sim.EntryPoint);
        Assert.Equal(Vector3.Zero, sim.Velocity);
        Assert.Null(WarpzoneTrace.FindCrossedZone(zones, new(-5, 0, 0), new(5, 0, 0), null, out _));
        zones.Zones[0].Trigger!.IsFreed = true;
        Assert.Null(WarpzoneTrace.FindCrossedZone(zones, new(5, 0, 0), new(-5, 0, 0), null, out _));
    }

    [Fact]
    public void ServerHitsExitWallInsteadOfImpactingTheWallBehindEntry()
    {
        var zones = Pair();
        var physics = new PhysicsContext(new WallWorld(), _ => { }) { Warpzones = zones, FrameTime = 0.02f };
        int impacts = 0;
        var e = new Entity { Origin = new(10, 0, 0), Velocity = new(-1000, 0, 0), MoveType = MoveType.BounceMissile,
            Solid = Solid.BBox, Touch = (self, other) => impacts++ };
        MoveTypePhysics.PhysicsToss(physics, e);
        Near(new(500, 6, 48), e.Origin);
        Near(new(0, -1000, 0), e.Velocity);
        Assert.Equal(1, impacts);
    }

    [Theory]
    [InlineData(0f, 400f)]     // head-on, mid-range
    [InlineData(300f, 300f)]   // 45-deg across room (old code was ~3.3x blurry!)
    [InlineData(346f, 200f)]   // 60-deg across room (old code was ~3.0x blurry!)
    [InlineData(64f, 150f)]    // mild strafe off-center (old code was ~1.8x blurry!)
    [InlineData(32f, 50f)]     // close approach (old code hit 1024 cap!)
    [InlineData(0f, 33f)]      // just above old 32u MainViewCone cliff
    [InlineData(0f, 0.05625f)] // minimum eye standoff with near = 0.05
    [InlineData(0f, 0.07236f)] // Stormkeep last pre-crossing frame
    [InlineData(0f, 0.18f)]
    [InlineData(0f, 10f)]      // walking directly into the plane
    public void PortalProjectionMaintainsNativeTexelDensityAcrossAnglesAndDistances(float lateralOffset, float planeDist)
    {
        // Portal A-like aperture: 128x128 (HalfR=64, HalfU=64) in XZ plane facing +Y, exiting along -X.
        var t = new WarpzoneTransform(
            new Vector3(1216f, 208f, -8f), new Vector3(0f, 90f, 0f),
            new Vector3(-592f, 224f, 40f), new Vector3(0f, 180f, 0f));
        Vector3 entryCenter = t.InOrigin;
        Vector3 exitCenter = t.TransformOrigin(entryCenter);

        // Camera positioned `planeDist` in front of entry (+InForward) and `lateralOffset` along InRight,
        // looking straight at the entry center on a 1920x1080 screen at Xonotic's default 73.74 deg vFOV.
        Vector3 camPos = entryCenter + t.InForward * planeDist + t.InRight * lateralOffset;
        Vector3 camFwd = Vector3.Normalize(entryCenter - camPos);
        Vector3 camRight = Vector3.Normalize(Vector3.Cross(camFwd, Vector3.UnitZ));
        Vector3 camUp = Vector3.Cross(camRight, camFwd);

        var result = WarpzoneProjection.Compute(new WarpzoneProjection.Input(
            CamPos: camPos, CamRight: camRight, CamUp: camUp, CamForward: camFwd,
            MainFovDeg: 73.7398f, KeepWidth: false, MainNear: 0.05f,
            ScreenWidth: 1920f, ScreenHeight: 1080f,
            EntryCenter: entryCenter, InRight: t.InRight, InUp: t.InUp,
            HalfRight: 64f, HalfUp: 64f,
            Transform: t, ExitCenter: exitCenter,
            ResolutionScale: 1f, ForceVisible: false));

        Assert.True(result.Visible);
        var (camTanX, camTanY, fovYDeg) = WarpzoneProjection.CameraTangents(
            result.ReqTanX, result.ReqTanY, result.TargetWidth, result.TargetHeight);
        Assert.InRange(fovYDeg, 1f, 179f);

        // Square texels on the exit plane: W / camTanX == H / camTanY.
        float texelsPerUnitX = result.TargetWidth / (2f * result.PlaneDist * camTanX);
        float texelsPerUnitY = result.TargetHeight / (2f * result.PlaneDist * camTanY);
        // At the closest view one float step is ~0.001 texels/unit. Allow for rounding in the
        // aspect ratio, horizontal tangent and two products and divisions (6 × 2^-24 relative).
        const float relativeTolerance = 4e-7f;
        Assert.Equal(texelsPerUnitX, texelsPerUnitY, tolerance: texelsPerUnitX * relativeTolerance);

        // Compare actual texels/unit against the main screen's pixels/unit at the portal center.
        float focalPx = 1080f / (2f * MathF.Tan(73.7398f * (MathF.PI / 360f)));
        float centerDist = Vector3.Distance(camPos, entryCenter);
        float screenPxPerUnit = focalPx / centerDist;
        // Must achieve >= 0.95x native screen sharpness (old code dropped to 0.25x-0.55x on oblique/close views).
        Assert.True(texelsPerUnitX >= screenPxPerUnit * 0.95f,
            $"Blur detected at offset={lateralOffset}, dist={planeDist}: {texelsPerUnitX:F2} tex/u vs {screenPxPerUnit:F2} px/u (size={result.TargetWidth}x{result.TargetHeight})");

        // Oblique views with tight off-axis frustums center on the portal aperture and stay compact instead
        // of inflating horizontally to a huge symmetric cone.
        if (lateralOffset >= 300f)
        {
            Assert.True(MathF.Abs(result.FrustumCenterX) >= lateralOffset * 0.8f,
                $"Expected off-axis FrustumCenterX near {lateralOffset}, got {result.FrustumCenterX:F1}");
            Assert.True(result.TargetWidth <= 1024,
                $"Expected compact off-axis width at offset={lateralOffset}, got {result.TargetWidth}x{result.TargetHeight}");
        }
    }

    [Theory]
    [InlineData(104f, -82f)] // approach
    [InlineData(56f, -65f)]
    [InlineData(3.1f, -44f)] // blurred Stormkeep capture
    [InlineData(0.08f, -5f)]
    [InlineData(0.9f, 43f)] // looking away with the return window still in a corner
    public void TurningThroughAWindowKeepsTheSameScreenRays(float distance, float yaw)
    {
        var t = new WarpzoneTransform(new(1216, 208, 32), new(0, 90, 0),
            new(-592, 224, 80), new(0, 180, 0));
        QMath.AngleVectors(new(0, yaw, 0), out var forward, out var right, out var up);
        var eye = t.InOrigin + t.InForward * distance + t.InRight * 3;
        var input = new WarpzoneProjection.Input(eye, right, up, forward, 74, false, 0.05f,
            1920, 1080, t.InOrigin, t.InRight, t.InUp, 64, 64, t, t.OutOrigin, 1, false);
        var result = WarpzoneProjection.Compute(input);
        Assert.True(result.Visible);
        Assert.True(result.MatchedNear > 0);
        foreach (float x in new[] { -1.2f, 0f, 1.2f })
        {
            var ray = forward + right * x + up * 0.2f;
            float depth = -distance / Vector3.Dot(ray, t.InForward);
            if (depth < input.MainNear) continue;
            var hit = eye + ray * depth;
            if (MathF.Abs(hit.X - t.InOrigin.X) > 64 || MathF.Abs(hit.Z - t.InOrigin.Z) > 64) continue;
            Assert.True(result.MatchedNear <= depth + 0.001f);
            Near(t.TransformOrigin(hit), result.PortalCamPos +
                (t.Rotate(forward) + t.Rotate(right) * x + t.Rotate(up) * 0.2f) * depth);
        }
        var outside = WarpzoneProjection.Compute(input with { CamPos = eye + t.InRight * 500, ForceVisible = true });
        Assert.Equal(0f, outside.MatchedNear);
    }

    [Fact]
    public void MatchedResolutionPreservesAspectAtTheLimitAndHonorsScale()
    {
        Assert.Equal((1920, 1080), WarpzoneProjection.ViewSize(1920, 1080, 1));
        Assert.Equal((960, 540), WarpzoneProjection.ViewSize(1920, 1080, 0.5f));
        Assert.Equal((4096, 1728), WarpzoneProjection.ViewSize(5120, 2160, 1));
    }

    [Fact]
    public void PortalProjectionClipsOffScreenWindowAndHysteresisAvoidsThrash()
    {
        var t = new WarpzoneTransform(
            new Vector3(0f, 0f, 0f), new Vector3(0f, 90f, 0f),
            new Vector3(500f, 0f, 0f), new Vector3(0f, 180f, 0f));
        Vector3 entryCenter = t.InOrigin;
        Vector3 exitCenter = t.TransformOrigin(entryCenter);
        // Stand in front of entry (+Y), but look strictly away (+Y).
        Vector3 camPos = entryCenter + t.InForward * 120f;
        var away = WarpzoneProjection.Compute(new WarpzoneProjection.Input(
            CamPos: camPos, CamRight: -t.InRight, CamUp: t.InUp, CamForward: t.InForward,
            MainFovDeg: 74f, KeepWidth: false, MainNear: 0.25f,
            ScreenWidth: 1920f, ScreenHeight: 1080f,
            EntryCenter: entryCenter, InRight: t.InRight, InUp: t.InUp,
            HalfRight: 64f, HalfUp: 64f,
            Transform: t, ExitCenter: exitCenter,
            ResolutionScale: 1f, ForceVisible: false));
        Assert.False(away.Visible);

        // Forced debug render still yields a valid projection even while looking away.
        var forced = WarpzoneProjection.Compute(new WarpzoneProjection.Input(
            CamPos: camPos, CamRight: -t.InRight, CamUp: t.InUp, CamForward: t.InForward,
            MainFovDeg: 74f, KeepWidth: false, MainNear: 0.25f,
            ScreenWidth: 1920f, ScreenHeight: 1080f,
            EntryCenter: entryCenter, InRight: t.InRight, InUp: t.InUp,
            HalfRight: 64f, HalfUp: 64f,
            Transform: t, ExitCenter: exitCenter,
            ResolutionScale: 1f, ForceVisible: true));
        Assert.True(forced.Visible);

        // Hysteresis: first visible frame snaps immediately; growing is fast; shrinking waits for cooldown + deadband,
        // and mixed grow+shrink holds the shrinking axis until shrink cooldown expires to prevent aspect thrashing.
        float nextGrow = 0f, nextShrink = 0f;
        bool initialized = false;
        Assert.True(WarpzoneProjection.ShouldResize(512, 512, 1536, 512, 1400f, 450f, 1.0f, ref nextGrow, ref nextShrink, ref initialized, out int rw, out int rh));
        Assert.Equal((1536, 512), (rw, rh));
        // Growing again after 0.06s succeeds.
        Assert.True(WarpzoneProjection.ShouldResize(1536, 512, 2048, 512, 1900f, 450f, 1.06f, ref nextGrow, ref nextShrink, ref initialized, out rw, out rh));
        Assert.Equal((2048, 512), (rw, rh));
        // Mixed grow-H + shrink-W within shrink cooldown grows H while holding W so rapid aspect flips can't thrash.
        Assert.True(WarpzoneProjection.ShouldResize(2048, 512, 1024, 768, 900f, 700f, 1.15f, ref nextGrow, ref nextShrink, ref initialized, out rw, out rh));
        Assert.Equal((2048, 768), (rw, rh));
        // Immediate shrink right after growing is suppressed (cooldown).
        Assert.False(WarpzoneProjection.ShouldResize(2048, 768, 1536, 512, 1400f, 450f, 1.30f, ref nextGrow, ref nextShrink, ref initialized, out rw, out rh));
        // Shrink after cooldown but inside deadband (1800 >= 2048 * 0.75 = 1536, 650 >= 768 * 0.75 = 576) is suppressed.
        Assert.False(WarpzoneProjection.ShouldResize(2048, 768, 1536, 512, 1800f, 650f, 2.00f, ref nextGrow, ref nextShrink, ref initialized, out rw, out rh));
        // Shrink after cooldown AND below 75% deadband succeeds.
        Assert.True(WarpzoneProjection.ShouldResize(2048, 768, 1536, 512, 1400f, 450f, 2.00f, ref nextGrow, ref nextShrink, ref initialized, out rw, out rh));
        Assert.Equal((1536, 512), (rw, rh));

        // Screen-edge wide-FOV test: looking 45 deg sideways at a head-on portal still preserves >= 0.95x density.
        var headOnPos = entryCenter + t.InForward * 100f;
        float rad45 = MathF.PI / 4f;
        Vector3 edgeFwd = Vector3.Normalize(-t.InForward * MathF.Cos(rad45) - t.InRight * MathF.Sin(rad45));
        Vector3 edgeRight = Vector3.Normalize(Vector3.Cross(edgeFwd, Vector3.UnitZ));
        Vector3 edgeUp = Vector3.Cross(edgeRight, edgeFwd);
        var edge = WarpzoneProjection.Compute(new WarpzoneProjection.Input(
            CamPos: headOnPos, CamRight: edgeRight, CamUp: edgeUp, CamForward: edgeFwd,
            MainFovDeg: 73.7398f, KeepWidth: false, MainNear: 0.25f,
            ScreenWidth: 1920f, ScreenHeight: 1080f,
            EntryCenter: entryCenter, InRight: t.InRight, InUp: t.InUp,
            HalfRight: 64f, HalfUp: 64f,
            Transform: t, ExitCenter: exitCenter,
            ResolutionScale: 1f, ForceVisible: false));
        Assert.True(edge.Visible);
        var (eTanX, _, _) = WarpzoneProjection.CameraTangents(edge.ReqTanX, edge.ReqTanY, edge.TargetWidth, edge.TargetHeight);
        float edgeTexPerU = edge.TargetWidth / (2f * edge.PlaneDist * eTanX);
        float focal = 1080f / (2f * MathF.Tan(73.7398f * (MathF.PI / 360f)));
        float edgeScreenPxPerU = focal / (100f * MathF.Cos(rad45));
        Assert.True(edgeTexPerU >= edgeScreenPxPerU * 0.95f,
            $"Screen-edge blur: {edgeTexPerU:F2} tex/u vs {edgeScreenPxPerU:F2} px/u ({edge.TargetWidth}x{edge.TargetHeight})");
    }

    [Fact]
    public void StaleSnapshotGuardDropsDelayedReliableSnapshotsWithoutBlockingRestarts()
    {
        // First snapshot is always fresh.
        Assert.False(ClientSnapshotHistory.IsStaleSnapshot(false, 1.0f, 0f, 0, 0));
        // Normal monotonic progression is fresh.
        Assert.False(ClientSnapshotHistory.IsStaleSnapshot(true, 17.2f, 17.1f, 241, 240));
        // Retransmitted reliable snapshot from 0.85s earlier arriving after newer unreliable snapshots is stale.
        Assert.True(ClientSnapshotHistory.IsStaleSnapshot(true, 16.25f, 17.11f, 180, 240));
        // Older snapshot with equal ackedSeq (idle player) is still stale.
        Assert.True(ClientSnapshotHistory.IsStaleSnapshot(true, 16.25f, 17.11f, 240, 240));
        // Equal serverTime (paused server) with strictly older ackedSeq is stale; equal ackedSeq is fresh.
        Assert.True(ClientSnapshotHistory.IsStaleSnapshot(true, 17.11f, 17.11f, 239, 240));
        Assert.False(ClientSnapshotHistory.IsStaleSnapshot(true, 17.11f, 17.11f, 240, 240));
        // In-place server restart resets serverTime toward 0 while client input ackedSeq keeps advancing -> fresh.
        Assert.False(ClientSnapshotHistory.IsStaleSnapshot(true, 0.05f, 17.11f, 241, 240));
    }

    private sealed class WallWorld : EmptyWorld
    {
        public override TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
            => start.X > 400
                ? new TraceResult { Fraction = 0.6f, EndPos = new(500, 6, 48), PlaneNormal = -Vector3.UnitY }
                : new TraceResult { Fraction = 0.75f, EndPos = new(-5, 0, 0), PlaneNormal = Vector3.UnitX };
    }

    private class EmptyWorld : ITraceService
    {
        public virtual TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
            => TraceResult.Miss(end);
        public int PointContents(Vector3 point) => 0;
        public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;
    }
}
