using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Common.Framework;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The third-person camera (<see cref="ChaseCameraRig"/>), aiming from it (<see cref="ChaseAim"/>,
/// <see cref="AimHulls"/>), the event-chase settings and the replay follow camera. Walls are real brushes traced by
/// the game's own collision code. The player looks along +X, so left is +Y.
/// </summary>
public class ChaseCameraRigTests
{
    private const float Dt = 1f / 60f;
    private static readonly Vector3 Eye = new(0f, 0f, 60f);

    private static CameraSweep Level(params (Vector3 Mins, Vector3 Maxs)[] boxes)
    {
        var world = new CollisionWorld();
        foreach ((Vector3 mins, Vector3 maxs) in boxes)
            world.AddBrush(Brush.FromBox(mins, maxs, SuperContents.Solid));
        world.BuildGrid();
        var traces = new TraceService(world);
        return (start, mins, maxs, end) =>
        {
            TraceResult hit = traces.Trace(start, mins, maxs, end, MoveFilter.WorldOnly, null);
            return new CameraHit(hit.EndPos, hit.Fraction, hit.StartSolid, hit.PlaneNormal);
        };
    }

    private static (Vector3, Vector3) WallBehind(float x) => (new(x - 32f, -512f, -512f), new(x, 512f, 512f));
    private static (Vector3, Vector3) WallRight(float y) => (new(-512f, y - 32f, -512f), new(512f, y, 512f));

    /// <summary>The settings without anything that moves on its own.</summary>
    private static ChaseCameraSettings Plain => ChaseCameraSettings.Default with { Dynamic = false };

    private static ChaseCameraFrame Frame(bool third = true, Vector3? eye = null, float zoom = 0f, float speed = 0f, float dt = Dt)
        => new() { Eye = eye ?? Eye, ThirdPerson = third, ZoomFraction = zoom, Velocity = new(speed, 0f, 0f), DeltaTime = dt };

    private static ChaseCameraRig Outside()
    {
        var rig = new ChaseCameraRig();
        rig.Reset(thirdPerson: true);
        return rig;
    }

    private static void Near(Vector3 expected, Vector3 actual, float within = 0.05f)
        => Assert.True(Vector3.Distance(expected, actual) <= within, $"expected {expected}, got {actual}");

    // ------------------------------------------------------------------------------------- framing and shoulder

    [Theory]
    [InlineData(1f, -18f)]
    [InlineData(-1f, 18f)]
    public void SitsBehindAboveAndBesideTheEye(float shoulder, float y)
        => Near(Eye + new Vector3(-48f, y, 24f), Outside().Update(Plain with { Shoulder = shoulder }, Frame(), null).Position);

    [Fact]
    public void NoShoulderOffsetIsTheClassicCentredCamera()
        => Near(Eye + new Vector3(-48f, 0f, 24f), Outside().Update(Plain with { Right = 0f }, Frame(), null).Position);

    [Fact]
    public void ShoulderSwapGlidesAcrossInItsTime()
    {
        ChaseCameraRig rig = Outside();
        rig.Update(Plain, Frame(), null);
        Assert.Equal(1f, rig.ShoulderSide, 4);

        const float dt = 0.01f;
        float previous = rig.ShoulderSide, middle = 0f;
        for (int i = 1; i <= 16; i++)
        {
            rig.Update(Plain with { Shoulder = -1f }, Frame(dt: dt), null);
            Assert.True(rig.ShoulderSide <= previous, "the camera must not turn back during a swap");
            Assert.True(previous - rig.ShoulderSide < 0.25f, "the camera must not jump");
            previous = rig.ShoulderSide;
            if (i == 8) middle = previous;
        }
        Assert.Equal(0f, middle, 3);
        Assert.Equal(-1f, rig.ShoulderSide, 3);

        for (int i = 0; i < 17; i++) rig.Update(Plain, Frame(dt: dt), null);
        Assert.Equal(1f, rig.ShoulderSide, 3);
    }

    // --------------------------------------------------------------------------------------------- 1st <-> 3rd

    [Fact]
    public void SwitchingViewsGlidesOnTheLineBetweenThem()
    {
        var rig = new ChaseCameraRig();
        rig.Reset(thirdPerson: false);
        Assert.False(rig.Engaged(false));

        Vector3 full = new(-48f, -18f, 24f);
        float previous = 0f;
        int frames = 0;
        while (rig.Blend < 1f && frames++ < 120)
        {
            ChaseCameraPose pose = rig.Update(Plain, Frame(), null);
            Assert.True(pose.Blend > previous && pose.Blend <= 1f);
            Near(Eye + full * pose.Blend, pose.Position);
            previous = pose.Blend;
        }
        Assert.InRange(frames, 10, 60);

        while (rig.Blend > 0f && frames++ < 240)
        {
            Assert.True(rig.Engaged(false));
            ChaseCameraPose pose = rig.Update(Plain, Frame(third: false), null);
            Assert.True(pose.Blend < previous);
            previous = pose.Blend;
        }
        Assert.False(rig.Engaged(false));
        Assert.Equal(Eye, rig.Update(Plain, Frame(third: false), null).Position);
    }

    [Fact]
    public void ZeroTransitionSpeedCutsLikeXonotic()
    {
        var rig = new ChaseCameraRig();
        ChaseCameraSettings instant = Plain with { TransitionSpeed = 0f };
        Assert.Equal(1f, rig.Update(instant, Frame(), null).Blend);
        Assert.Equal(0f, rig.Update(instant, Frame(third: false), null).Blend);
    }

    [Fact]
    public void TheGlideDoesNotDependOnTheFrameRate()
    {
        float slow = 0f, fast = 0f;
        for (int i = 0; i < 6; i++) slow = ChaseCameraRig.StepBlend(slow, true, 10f, 1f / 30f);
        for (int i = 0; i < 48; i++) fast = ChaseCameraRig.StepBlend(fast, true, 10f, 1f / 240f);
        Assert.Equal(slow, fast, 3);
    }

    // ------------------------------------------------------------------------------------------------ collision

    [Fact]
    public void AWallPullsTheCameraInAtOnceAndLetsItOutGradually()
    {
        ChaseCameraRig rig = Outside();
        rig.Update(Plain, Frame(), null);

        // The wall's face is 30 behind the eye, and the camera keeps its box clear of it on the very first frame.
        float x = rig.Update(Plain, Frame(), Level(WallBehind(-30f))).Position.X;
        Assert.InRange(x, -22.01f, -21.5f);

        float first = rig.Update(Plain, Frame(), null).Position.X;
        Assert.InRange(first, x - 8f, x - 0.5f);
        float previous = first;
        for (int i = 0; i < 90; i++)
        {
            float now = rig.Update(Plain, Frame(), null).Position.X;
            Assert.True(now <= previous + 1e-3f);
            previous = now;
        }
        Assert.Equal(-48f, previous, 1);
    }

    [Fact]
    public void WithoutSmoothingTheCameraReturnsAtOnce()
    {
        ChaseCameraRig rig = Outside();
        ChaseCameraSettings rigid = Plain with { Smooth = false };
        rig.Update(rigid, Frame(), Level(WallBehind(-30f)));
        Assert.Equal(-48f, rig.Update(rigid, Frame(), null).Position.X, 2);
    }

    [Fact]
    public void AWallBesideThePlayerNarrowsTheShoulderAndNothingElse()
    {
        Vector3 at = Outside().Update(Plain, Frame(), Level(WallRight(-17f))).Position;
        Assert.InRange(at.Y, -9.01f, -8.5f);
        Assert.Equal(Eye.X - 48f, at.X, 1);
        Assert.Equal(Eye.Z + 24f, at.Z, 1);
    }

    [Fact]
    public void ACeilingLowersTheCameraAndNothingElse()
    {
        var ceiling = (new Vector3(-512f, -512f, Eye.Z + 20f), new Vector3(512f, 512f, Eye.Z + 60f));
        Vector3 at = Outside().Update(Plain, Frame(), Level(ceiling)).Position;
        Assert.InRange(at.Z, Eye.Z + 11.5f, Eye.Z + 12.01f);
        Assert.Equal(-48f, at.X, 1);
    }

    [Fact]
    public void ACornerNeverComesWithinTheCamerasBox()
    {
        var pillar = (Mins: new Vector3(-44f, -40f, 0f), Maxs: new Vector3(-30f, -20f, 200f));
        CameraSweep level = Level(pillar);
        ChaseCameraRig rig = Outside();
        for (int yaw = 0; yaw < 360; yaw += 3)
        {
            Vector3 at = rig.Update(Plain, Frame() with { Angles = new(0f, yaw, 0f) }, level).Position;
            Vector3 closest = Vector3.Clamp(at, pillar.Mins, pillar.Maxs);
            Vector3 gap = Vector3.Abs(at - closest);
            Assert.True(MathF.Max(gap.X, gap.Y) >= ChaseCameraRig.Padding - 0.1f, $"yaw {yaw}: camera {at} is inside the padding");
        }
    }

    [Fact]
    public void ABoxThatDoesNotFitAtTheStartFallsBackToALine()
    {
        // The wall is 4 from the eye: closer than the box's half width, so the box sweep begins inside it.
        CameraSweep level = Level(WallRight(-4f), WallBehind(-40f));
        Assert.True(level(Eye, new(-8f), new(8f), Eye - Vector3.UnitX * 48f).StartSolid);

        Vector3 back = ChaseCameraRig.Sweep(level, Eye, Eye - Vector3.UnitX * 48f);
        Assert.InRange(back.X, -32.1f, -31.5f);
        Vector3 side = ChaseCameraRig.Sweep(level, Eye, Eye - Vector3.UnitY * 18f);
        Near(Eye, side, 0.01f);

        CameraSweep solid = Level((new(-64f), new(128f)));
        Assert.Equal(Eye, ChaseCameraRig.Sweep(solid, Eye, Eye - Vector3.UnitX * 48f));
    }

    [Fact]
    public void SmallJoltsAreSoftenedAndTeleportsAreNot()
    {
        ChaseCameraRig rig = Outside();
        rig.Update(Plain, Frame(), null);
        Vector3 step = Eye + new Vector3(0f, 0f, 16f);
        float z = rig.Update(Plain, Frame(eye: step), null).Position.Z - 24f;
        Assert.InRange(z, step.Z - 8.01f, step.Z - 1f);

        Vector3 far = new(5000f, -3000f, 700f);
        Assert.True(Vector3.Distance(far + new Vector3(-48f, -18f, 24f), rig.Update(Plain, Frame(eye: far), null).Position) < 10f);
    }

    [Fact]
    public void TheBodyFadesOnlyWhenTheCameraIsPushedAgainstIt()
    {
        ChaseCameraPose open = Outside().Update(Plain, Frame(), null);
        Assert.Equal(1f, ChaseCameraRig.ProximityAlpha(open, 0.25f));
        ChaseCameraPose tight = open with { EyeDistance = 6f };
        Assert.Equal(0.25f, ChaseCameraRig.ProximityAlpha(tight, 0.25f), 3);
        Assert.InRange(ChaseCameraRig.ProximityAlpha(open with { EyeDistance = 28f }, 0.25f), 0.3f, 0.95f);
        // A camera set this close by the player is not pushed.
        Assert.Equal(1f, ChaseCameraRig.ProximityAlpha(new ChaseCameraPose(default, 1f, 1f, 20f, 20f), 0.25f));
    }

    // ------------------------------------------------------------------------------------------- speed and zoom

    [Fact]
    public void SpeedPullsBackWithinALimit()
    {
        Assert.Equal(0f, ChaseCameraRig.SpeedFactor(360f));
        Assert.InRange(ChaseCameraRig.SpeedFactor(800f), 0.1f, 0.9f);
        Assert.Equal(1f, ChaseCameraRig.SpeedFactor(1300f));
        Assert.Equal(1f, ChaseCameraRig.SpeedFactor(99999f));

        ChaseCameraRig rig = Outside();
        ChaseCameraPose pose = default;
        for (int i = 0; i < 240; i++) pose = rig.Update(ChaseCameraSettings.Default, Frame(speed: 5000f), null);
        Assert.InRange(pose.Position.X, -48f * 1.23f, -48f * 1.15f);
        Assert.InRange(pose.FrustumScale, 1.05f, 1.08f);

        for (int i = 0; i < 240; i++) pose = rig.Update(Plain, Frame(speed: 5000f), null);
        Assert.Equal(-48f, pose.Position.X, 1);
        Assert.Equal(1f, pose.FrustumScale);
    }

    [Theory]
    [InlineData(48f, 26.4f)]
    [InlineData(160f, 88f)]
    [InlineData(24f, 20f)]   // never closer than the shoulder
    [InlineData(12f, 12f)]   // nor farther than the player had it
    public void ZoomTightensTheFraming(float back, float zoomed)
    {
        ChaseCameraSettings settings = Plain with { Back = back };
        Assert.Equal(back, ChaseCameraRig.Offsets(settings, 0f, 0f).Back, 3);
        Assert.Equal(zoomed, ChaseCameraRig.Offsets(settings, 1f, 0f).Back, 3);
        Assert.Equal(ChaseCameraRig.Offsets(settings, 1f, 0f), ChaseCameraRig.Offsets(settings, 7f, 0f));
        Assert.Equal(back, ChaseCameraRig.Offsets(settings with { ZoomPullIn = false }, 1f, 0f).Back, 3);
        Assert.True(ChaseCameraRig.Offsets(settings, 1f, 0f).Right < settings.Right);
    }

    [Fact]
    public void NonsenseSettingsDoNotReachTheCamera()
    {
        ChaseCameraSettings bad = Plain with { Back = float.NaN, Up = float.PositiveInfinity, Right = float.NaN };
        Near(Eye + new Vector3(-48f, -18f, 24f), Outside().Update(bad, Frame(dt: float.NaN), null).Position);
    }

    // -------------------------------------------------------------------------------------------------- aiming

    private static readonly Vector3 Camera = Eye + new Vector3(-48f, -18f, 24f);

    [Theory]
    [InlineData(150f)]
    [InlineData(500f)]
    [InlineData(8000f)]
    public void TheShotMeetsTheCrosshair(float distance)
    {
        Vector3 hit = Camera + Vector3.UnitX * distance;
        Vector3 target = ChaseAim.Target(Camera, Vector3.UnitX, Eye, hit);
        Near(hit, target);
        Vector3 aim = ChaseAim.Angles(Eye, target, Vector3.Zero);
        Near(hit, Eye + QMath.Forward(aim) * Vector3.Distance(Eye, hit), 0.02f + distance * 1e-4f);
        Assert.True(aim.Y < 0f && aim.X < 0f, "the camera is right of and above the eye, so the shot turns right and up");
    }

    [Theory]
    [InlineData(60f)]    // a surface right in front of the player
    [InlineData(10f)]    // one behind their shoulder
    [InlineData(-500f)]
    [InlineData(float.NaN)]
    public void NearAndBackwardHitsNeverTurnTheShotAround(float distance)
    {
        Vector3 target = ChaseAim.Target(Camera, Vector3.UnitX, Eye, Camera + Vector3.UnitX * distance);
        Assert.Equal(ChaseAim.MinConvergeDistance, target.X - Eye.X, 3);
        Vector3 aim = ChaseAim.Angles(Eye, target, Vector3.Zero);
        Assert.InRange(aim.Y, -15f, 0f);
        Assert.InRange(aim.X, -20f, 0f);
    }

    [Fact]
    public void TheAimRayStartsLevelWithThePlayer()
    {
        Assert.Equal(Eye.X, ChaseAim.RayStart(Camera, Vector3.UnitX, Eye).X, 3);
        Vector3 ahead = Eye + Vector3.UnitX * 20f;
        Assert.Equal(ahead, ChaseAim.RayStart(ahead, Vector3.UnitX, Eye));
    }

    [Fact]
    public void AimingNeverFeedsBackIntoTheView()
    {
        CameraSweep level = Level((new(300f, -2000f, -2000f), new(340f, 2000f, 2000f)));
        ChaseCameraRig rig = Outside();
        Vector3 view = new(4f, 11f, 0f), first = default, firstAt = default;
        for (int i = 0; i < 600; i++)
        {
            Vector3 at = rig.Update(Plain, Frame() with { Angles = view }, level).Position;
            Vector3 forward = QMath.Forward(view);
            Vector3 hit = level(at, Vector3.Zero, Vector3.Zero, at + forward * 32768f).EndPos;
            Vector3 aim = ChaseAim.Angles(Eye, ChaseAim.Target(at, forward, Eye, hit), view);
            if (i == 0) (first, firstAt) = (aim, at);
            Assert.Equal(first, aim);
            Assert.Equal(firstAt, at);
        }
        Assert.NotEqual(view, first);
    }

    [Theory]
    [InlineData(179.5f)]
    [InlineData(-179.5f)]
    [InlineData(725f)]
    public void AimStaysOnTheViewsOwnTurn(float yaw)
    {
        Vector3 view = new(0f, yaw, 0f), forward = QMath.Forward(view);
        QMath.AngleVectors(view, out _, out Vector3 right, out _);
        Vector3 at = Eye - forward * 48f + right * 18f;
        Vector3 aim = ChaseAim.Angles(Eye, ChaseAim.Target(at, forward, Eye, at + forward * 600f), view);
        Assert.InRange(aim.Y - yaw, -5f, 5f);
    }

    [Theory]
    [InlineData(1f, 0f)]
    [InlineData(0f, -1f)]
    [InlineData(1f, 1f)]
    public void MovementKeepsToTheCameraWhileTheShotTurns(float forward, float side)
    {
        const float camera = 30f, aim = 21f;
        (float f, float s) = ChaseAim.RotateMove(forward, side, camera, aim);
        Near(World(forward, side, camera), World(f, s, aim), 1e-4f);
        Assert.Equal((forward, side), ChaseAim.RotateMove(forward, side, camera, camera));

        static Vector3 World(float forward, float side, float yaw)
        {
            QMath.AngleVectors(new(0f, yaw, 0f), out Vector3 f, out Vector3 r, out _);
            return f * forward + r * side;
        }
    }

    [Fact]
    public void ACornerTheCameraSeesPastBlocksTheMuzzle()
    {
        // A pillar in front of the player that ends short of the right shoulder's line of sight.
        CameraSweep level = Level((new(40f, -10f, -500f), new(60f, 200f, 500f)), (new(800f, -900f, -900f), new(840f, 900f, 900f)));
        Vector3 seen = level(Camera, default, default, Camera + Vector3.UnitX * 4096f).EndPos;
        Assert.InRange(seen.X, 799f, 801f);
        Vector3 shot = level(Eye, default, default, ChaseAim.Target(Camera, Vector3.UnitX, Eye, seen)).EndPos;
        Assert.InRange(shot.X, 39f, 41f);
        Assert.True(ChaseAim.MuzzleBlocked(Eye, Vector3.UnitX, shot, seen));

        // In the open the shot and the camera end on the same wall.
        CameraSweep open = Level((new(800f, -900f, -900f), new(840f, 900f, 900f)));
        shot = open(Eye, default, default, seen).EndPos;
        Assert.False(ChaseAim.MuzzleBlocked(Eye, Vector3.UnitX, shot, seen));
    }

    // --------------------------------------------------------------------------------------------- aim targets

    [Fact]
    public void TheAimRayStopsOnTheNearestHull()
    {
        var hulls = new List<AimHull>
        {
            new(new(400f, -16f, 0f), new(432f, 16f, 80f)),
            new(new(200f, -16f, 0f), new(232f, 16f, 80f)),
            new(new(100f, 50f, 0f), new(132f, 82f, 80f)),
        };
        ReadOnlySpan<AimHull> span = hulls.ToArray();
        Vector3 end = Eye + Vector3.UnitX * 1000f;
        Near(new(200f, 0f, 60f), AimHulls.Nearest(Eye, end, span));
        Assert.Equal(end, AimHulls.Nearest(Eye, end, default));
        // What the ray begins inside is not a target; what lies beyond it is.
        AimHull around = new(Eye - new Vector3(16f), Eye + new Vector3(16f));
        Near(new(200f, 0f, 60f), AimHulls.Nearest(Eye, end, new[] { around, hulls[1] }));
        // A wall that already ended the ray in front of them wins.
        Near(new(150f, 0f, 60f), AimHulls.Nearest(Eye, new(150f, 0f, 60f), span));
    }

    [Theory]
    [InlineData("models/monsters/golem.dpm", 24f, -20f, 88f)]
    [InlineData("models/turrets/base.md3", 32f, 0f, 64f)]
    [InlineData("models/vehicles/raptor.dpm", 80f, 0f, 70f)]
    public void KnownModelsHaveTheServersHull(string model, float half, float bottom, float top)
    {
        Assert.True(AimHulls.TryModelHull(model, out Vector3 mins, out Vector3 maxs));
        Assert.Equal(new Vector3(-half, -half, bottom), mins);
        Assert.Equal(new Vector3(half, half, top), maxs);
    }

    [Fact]
    public void OtherModelsAreNotTargets()
    {
        Assert.False(AimHulls.TryModelHull("models/items/g_h25.md3", out _, out _));
        Assert.False(AimHulls.TryModelHull(null, out _, out _));
    }

    // -------------------------------------------------------------------------------------- cl_eventchase_*

    [Theory]
    [InlineData("1 2.5 -3", 1f, 2.5f, -3f)]
    [InlineData("", 0f, 0f, 20f)]
    [InlineData(null, 0f, 0f, 20f)]
    [InlineData("12", 0f, 0f, 20f)]
    [InlineData("a b c", 0f, 0f, 20f)]
    public void EventChaseVectorsParseOrFallBack(string? text, float x, float y, float z)
        => Assert.Equal(new Vector3(x, y, z), EventChaseSettings.Vector(text, EventChaseSettings.DefaultViewOffset));

    [Fact]
    public void EventChaseBoxMustHoldTheCamera()
    {
        Assert.Equal((new Vector3(-6f, -6f, -4f), new Vector3(6f, 6f, 4f)), EventChaseSettings.Box("-6 -6 -4", "6 6 4"));
        Assert.Equal((EventChaseSettings.DefaultMins, EventChaseSettings.DefaultMaxs), EventChaseSettings.Box("", null));
        Assert.Equal((EventChaseSettings.DefaultMins, EventChaseSettings.DefaultMaxs), EventChaseSettings.Box("6 6 4", "-6 -6 -4"));
    }

    // ---------------------------------------------------------------------------------- replay SpectatorCamera

    [Fact]
    public void SpectatorFollowCameraStaysOutOfWalls()
    {
        CameraSweep level = Level(WallBehind(-60f));
        Vector3 goal = Eye + new Vector3(-160f, 0f, 24f), at = Eye;
        for (int i = 0; i < 120; i++)
        {
            at = FollowCameraCollision.Step(level, Eye, at, goal, 0.18f);
            Assert.True(at.X >= -52.1f, $"the camera went into the wall: {at}");
        }
        Assert.InRange(at.X, -52.1f, -45f);

        // The wall is gone: it glides back out instead of jumping.
        Vector3 next = FollowCameraCollision.Step(null, Eye, at, goal, 0.18f);
        Assert.InRange(next.X, at.X - 25f, at.X - 5f);
    }

    [Fact]
    public void SpectatorFollowCameraComesInAtOnceWhenAWallCutsItOff()
    {
        Vector3 outside = Eye + new Vector3(-160f, 0f, 24f);
        Vector3 at = FollowCameraCollision.Step(Level(WallBehind(-60f)), Eye, outside, outside, 0.01f);
        Assert.True(at.X >= -52.1f, $"still behind the wall: {at}");
    }

    // ----------------------------------------------------------------------------- warpzone aim convergence

    private static TraceService WorldTraces(params (Vector3 Mins, Vector3 Maxs)[] boxes)
    {
        var world = new CollisionWorld();
        foreach ((Vector3 mins, Vector3 maxs) in boxes)
            world.AddBrush(Brush.FromBox(mins, maxs, SuperContents.Solid));
        world.BuildGrid();
        return new TraceService(world);
    }

    private static WarpzoneManager RotatedPortalPair()
    {
        // Portal A at (200, 0, 60) facing -X (yaw 180): rays moving +X enter its front face.
        // Portal B at (1000, 500, 60) facing +Y (yaw 90): rays entering A along +X emerge out of B along +Y.
        var zones = new WarpzoneManager();
        zones.Spawn(new Vector3(200f, 0f, 60f), new Vector3(0f, 180f, 0f), "wzA", "wzB",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        zones.Spawn(new Vector3(1000f, 500f, 60f), new Vector3(0f, 90f, 0f), "wzB", "wzA",
            new Vector3(-128f, -8f, -128f), new Vector3(128f, 8f, 128f));
        zones.Link();
        return zones;
    }

    [Fact]
    public void AimRayConvergesThroughRotatedWarpzoneOntoFarWall()
    {
        // A wall in Room B at Y = 900 (400 units past Portal B). Total optical depth from RayStart X = 0
        // is 200 (to Portal A) + 400 (Portal B to Room B wall) = 600.
        TraceService traces = WorldTraces((new Vector3(800f, 900f, -200f), new Vector3(1200f, 940f, 300f)));
        WarpzoneManager zones = RotatedPortalPair();

        Vector3 forward = Vector3.UnitX;
        Vector3 rayStart = ChaseAim.RayStart(Camera, forward, Eye);
        Vector3 seen = ChaseAim.TraceRay(rayStart, forward, WeaponFiring.MaxShotDistance,
            traces, MoveFilter.NoMonsters, null, ReadOnlySpan<AimHull>.Empty, zones);

        // Mapped back into Room A, the hit lies directly on the camera ray at X = 600.
        Near(new Vector3(600f, Camera.Y, Camera.Z), seen, 0.25f);

        // Converged shot fired from the player's eye traverses Portal A -> Portal B and strikes the exact
        // same point on the Room B wall that the shoulder camera saw under the crosshair.
        Vector3 target = ChaseAim.Target(Camera, forward, Eye, seen);
        Vector3 aim = ChaseAim.Angles(Eye, target, Vector3.Zero);
        Vector3 shotDir = QMath.Forward(aim);

        WarpzoneTraceResult shot = WarpzoneTrace.TraceWarpzone(
            traces, zones, Eye, Vector3.Zero, Vector3.Zero, Eye + shotDir * 4096f, MoveFilter.NoMonsters, null);
        Assert.Equal(1, shot.ZonesCrossed);
        Vector3 expectedRoomBHit = zones.Zones[0].Transform.TransformOrigin(seen);
        Near(new Vector3(1018f, 900f, 84f), expectedRoomBHit, 0.25f);
        Near(expectedRoomBHit, shot.Trace.EndPos, 0.25f);
    }

    [Fact]
    public void AimRayConvergesThroughWarpzoneOntoFarSideEnemyHull()
    {
        // Room B has a far back wall at Y = 1200 and an enemy standing closer at (1018, 800, 60).
        TraceService traces = WorldTraces((new Vector3(800f, 1200f, -200f), new Vector3(1200f, 1240f, 300f)));
        WarpzoneManager zones = RotatedPortalPair();
        AimHull farEnemy = new(new Vector3(1002f, 784f, 36f), new Vector3(1034f, 816f, 105f));

        Vector3 forward = Vector3.UnitX;
        Vector3 rayStart = ChaseAim.RayStart(Camera, forward, Eye);
        Vector3 seen = ChaseAim.TraceRay(rayStart, forward, WeaponFiring.MaxShotDistance,
            traces, MoveFilter.NoMonsters, null, new[] { farEnemy }, zones);

        // Enemy front face is at Y = 784 (284 units past Portal B at Y = 500) -> virtual X = 200 + 284 = 484.
        Near(new Vector3(484f, Camera.Y, Camera.Z), seen, 0.25f);

        // Fire from Eye along the converged angles and verify the warped shot hits that exact point on the enemy.
        Vector3 target = ChaseAim.Target(Camera, forward, Eye, seen);
        Vector3 shotDir = QMath.Forward(ChaseAim.Angles(Eye, target, Vector3.Zero));
        WarpzoneTraceResult shot = WarpzoneTrace.TraceWarpzone(
            traces, zones, Eye, Vector3.Zero, Vector3.Zero, Eye + shotDir * 4096f, MoveFilter.NoMonsters, null);
        Assert.Equal(1, shot.ZonesCrossed);

        Vector3 shotExitDir = shot.Transform.TransformDirection(shotDir);
        Vector3 segEnd = shot.FirstExitPoint + shotExitDir * 1000f;
        Assert.True(WeaponFiring.TraceHitsBox(shot.FirstExitPoint, segEnd, farEnemy.Mins, farEnemy.Maxs, out float entry));
        Vector3 actualEnemyHit = shot.FirstExitPoint + (segEnd - shot.FirstExitPoint) * entry;
        Near(new Vector3(1018f, 784f, 84f), actualEnemyHit, 0.25f);
    }

    [Fact]
    public void NearSideWallOrEnemyBeforePortalStopsRayBeforeEnteringWarpzone()
    {
        WarpzoneManager zones = RotatedPortalPair();

        // Near-side enemy at X = 100 in Room A blocks the camera ray before Portal A (X = 200).
        TraceService openTraces = WorldTraces((new Vector3(800f, 900f, -200f), new Vector3(1200f, 940f, 300f)));
        AimHull nearEnemy = new(new Vector3(100f, -40f, 0f), new Vector3(132f, 40f, 120f));
        AimHull farEnemy = new(new Vector3(1002f, 784f, 36f), new Vector3(1034f, 816f, 105f));

        Vector3 rayStart = ChaseAim.RayStart(Camera, Vector3.UnitX, Eye);
        Vector3 hitEnemy = ChaseAim.TraceRay(rayStart, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            openTraces, MoveFilter.NoMonsters, null, new[] { nearEnemy, farEnemy }, zones);
        Near(new Vector3(100f, Camera.Y, Camera.Z), hitEnemy, 0.25f);

        // Near-side wall at X = 120 in Room A blocks the ray before Portal A.
        TraceService blockedTraces = WorldTraces(
            (new Vector3(120f, -200f, -200f), new Vector3(140f, 200f, 300f)),
            (new Vector3(800f, 900f, -200f), new Vector3(1200f, 940f, 300f)));
        Vector3 hitWall = ChaseAim.TraceRay(rayStart, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            blockedTraces, MoveFilter.NoMonsters, null, new[] { farEnemy }, zones);
        Near(new Vector3(120f, Camera.Y, Camera.Z), hitWall, 0.25f);
    }

    [Fact]
    public void AimRayTraversesChainedPortalsAndRespectsMaxDepthLoopGuard()
    {
        // Two chained portals: A (X=100, -X) -> B (X=1000, +X) -> C (X=1200, -X) -> D (X=2000, +X) -> wall at X=2300.
        // Total optical depth from X=0: 100 + 200 + 300 = 600.
        var chained = new WarpzoneManager();
        chained.Spawn(new Vector3(100f, 0f, 60f), new Vector3(0f, 180f, 0f), "a", "b",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        chained.Spawn(new Vector3(1000f, 0f, 60f), new Vector3(0f, 0f, 0f), "b", "a",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        chained.Spawn(new Vector3(1200f, 0f, 60f), new Vector3(0f, 180f, 0f), "c", "d",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        chained.Spawn(new Vector3(2000f, 0f, 60f), new Vector3(0f, 0f, 0f), "d", "c",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        chained.Link();

        TraceService traces = WorldTraces((new Vector3(2300f, -200f, -200f), new Vector3(2340f, 200f, 300f)));
        Vector3 rayStart = ChaseAim.RayStart(Camera, Vector3.UnitX, Eye);
        Vector3 seen = ChaseAim.TraceRay(rayStart, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            traces, MoveFilter.NoMonsters, null, ReadOnlySpan<AimHull>.Empty, chained);
        Near(new Vector3(600f, Camera.Y, Camera.Z), seen, 0.25f);

        // Infinite loop guard: two pairs forming a genuine hall-of-mirrors cycle (in2@50 -> out2@60 -> in1@100 -> out1@0 -> in2@50 ...).
        var loop = new WarpzoneManager();
        loop.Spawn(new Vector3(100f, 0f, 60f), new Vector3(0f, 180f, 0f), "in1", "out1",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        loop.Spawn(new Vector3(0f, 0f, 60f), new Vector3(0f, 0f, 0f), "out1", "in1",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        loop.Spawn(new Vector3(50f, 0f, 60f), new Vector3(0f, 180f, 0f), "in2", "out2",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        loop.Spawn(new Vector3(60f, 0f, 60f), new Vector3(0f, 0f, 0f), "out2", "in2",
            new Vector3(-8f, -128f, -128f), new Vector3(8f, 128f, 128f));
        loop.Link();

        var countingTrace = new CountingMissTrace();
        Vector3 loopEnd = ChaseAim.TraceRay(rayStart, Vector3.UnitX, 10000f,
            countingTrace, MoveFilter.NoMonsters, null, ReadOnlySpan<AimHull>.Empty, loop);
        Assert.Equal(WarpzoneTrace.MaxZoneDepth + 1, countingTrace.Calls);
        Assert.True(float.IsFinite(loopEnd.LengthSquared()));
        // The returned virtual point still lies on the viewer's forward ray at full range.
        Near(rayStart + Vector3.UnitX * 10000f, loopEnd, 1f);
    }

    private sealed class CountingMissTrace : ITraceService
    {
        public int Calls;
        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
        {
            Calls++;
            return TraceResult.Miss(end);
        }
        public int PointContents(Vector3 point) => 0;
        public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;
    }

    [Fact]
    public void EnemyStandingRightInPortalExitDoorwayIsHit()
    {
        WarpzoneManager zones = RotatedPortalPair();
        TraceService empty = WorldTraces();
        // Enemy hull straddles the exit plane (Y = 500) at X = 1018, Z = 84.
        AimHull doorwayEnemy = new(new Vector3(1002f, 490f, 36f), new Vector3(1034f, 522f, 105f));

        Vector3 rayStart = ChaseAim.RayStart(Camera, Vector3.UnitX, Eye);
        Vector3 seen = ChaseAim.TraceRay(rayStart, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            empty, MoveFilter.NoMonsters, null, new[] { doorwayEnemy }, zones);
        // Stopped right at the portal mouth (X ≈ 200) instead of passing through to MaxShotDistance.
        Assert.InRange(seen.X, 199.5f, 201f);
        Assert.Equal(Camera.Y, seen.Y, 2);
        Assert.Equal(Camera.Z, seen.Z, 2);
    }

    [Fact]
    public void MuzzleObstructionAndChaseProjectionWorkThroughWarpzones()
    {
        // Portal A at X = 200 backed by a solid wall at X = 204 (e.g. a portal mounted on a wall) and a
        // Room B far wall at Y = 900. Without warpzone traversal the muzzle trace would falsely hit X = 204.
        TraceService traces = WorldTraces(
            (new Vector3(204f, -200f, -200f), new Vector3(220f, 200f, 300f)),
            (new Vector3(800f, 900f, -200f), new Vector3(1200f, 940f, 300f)));
        WarpzoneManager zones = RotatedPortalPair();

        Vector3 rayStart = ChaseAim.RayStart(Camera, Vector3.UnitX, Eye);
        Vector3 seen = ChaseAim.TraceRay(rayStart, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            traces, MoveFilter.NoMonsters, null, ReadOnlySpan<AimHull>.Empty, zones);
        Vector3 target = ChaseAim.Target(Camera, Vector3.UnitX, Eye, seen);

        Vector3 shot = ChaseAim.TraceSegmentInViewerFrame(Eye, target, traces, MoveFilter.NoMonsters, null, zones);
        Assert.False(ChaseAim.MuzzleBlocked(Eye, Vector3.UnitX, shot, seen));

        // Projected chase crosshair (straight ray from Eye along +X through the portal) also maps back along Eye + X*600.
        Vector3 chaseImpact = ChaseAim.TraceRay(Eye, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            traces, MoveFilter.NoMonsters, null, ReadOnlySpan<AimHull>.Empty, zones);
        Near(new Vector3(600f, Eye.Y, Eye.Z), chaseImpact, 0.25f);

        // A pillar inside Room B that blocks the player's muzzle (near X=1000, Y=580) while the right-shoulder
        // camera (at X=1018 in Room B) sees past it to the far wall at Y=900 must report MuzzleBlocked.
        TraceService roomBPillar = WorldTraces(
            (new Vector3(990f, 580f, -200f), new Vector3(1010f, 600f, 300f)),
            (new Vector3(800f, 900f, -200f), new Vector3(1200f, 940f, 300f)));
        Vector3 seenPastPillar = ChaseAim.TraceRay(rayStart, Vector3.UnitX, WeaponFiring.MaxShotDistance,
            roomBPillar, MoveFilter.NoMonsters, null, ReadOnlySpan<AimHull>.Empty, zones);
        Near(new Vector3(600f, Camera.Y, Camera.Z), seenPastPillar, 0.25f);
        Vector3 targetPastPillar = ChaseAim.Target(Camera, Vector3.UnitX, Eye, seenPastPillar);
        Vector3 blockedShot = ChaseAim.TraceSegmentInViewerFrame(Eye, targetPastPillar, roomBPillar, MoveFilter.NoMonsters, null, zones);
        Assert.True(ChaseAim.MuzzleBlocked(Eye, Vector3.UnitX, blockedShot, seenPastPillar));
    }
}

/// <summary>The hulls the client aims at cover everything the game can put in front of the crosshair.</summary>
[Collection("GlobalState")]
public class ChaseAimRegistryTests
{
    [Fact]
    public void EveryMonsterTurretAndVehicleHasAHull()
    {
        GameRegistries.Reset();
        GameRegistries.Bootstrap();
        var models = new List<(string Name, string? Model)>();
        foreach (Monster m in Monsters.All) models.Add((m.NetName, m.Model));
        foreach (Turret t in Turrets.All) models.Add((t.NetName, t.Model));
        foreach (Vehicle v in Vehicles.All) models.Add((v.NetName, v.Model));
        Assert.True(models.Count > 12, $"only {models.Count} registered");
        foreach ((string name, string? model) in models)
            Assert.True(AimHulls.TryModelHull(model, out _, out _), $"{name}: no hull for {model ?? "(no model)"}");
    }
}
