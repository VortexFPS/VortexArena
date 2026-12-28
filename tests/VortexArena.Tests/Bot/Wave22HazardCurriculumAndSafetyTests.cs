using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.Bot;

/// <summary>
/// Wave 22 VortexArena C# Breakthrough Package tests covering:
/// - W22-F1: Explicit verified hazard-route curriculum (50% ordinary, 20% long, 15% void-rim, 10% liquid-rim,
///   5% constrained-climb) along actual <see cref="NavDistanceField"/> successor chains, cross-map redraws,
///   realized exposure counters, and 100% BenchMode / eval inactivity + opening hash invariance.
/// - W22-F5: Map-name-agnostic geometry-derived training map weights (<c>w_m</c>), determinism, minimum quota
///   (<c>&gt;= 1</c> per deck cycle), and strict BenchMode / eval inactivity.
/// - W22-F2: Physics-aware slope-crest (<c>GroundNormal.Z &lt; 0.995 &amp;&amp; xySpeed &gt;= 140</c> or
///   <c>Velocity.Z &gt; 30</c>, probing up to 224 qu) and lateral-momentum (<c>xySpeed &gt;= 160</c>, rim within
///   32-48 qu, misaligned &gt;= 25 deg or heading toward rim) <c>SUP2</c> triggering with 0-flip action
///   independence, 0 B allocations, and strict stage gating.
/// - W22-F3a/F3b: Landing-validated climb-restricted stagnant recovery (triggers on climb stall, abstains over
///   void/lava/trigger_hurt, 0 B allocs) and continuous-ramp vs mandatory-gap/climb jump safety plus lowered
///   <see cref="TraversalOwnerMode.MovementWeapon"/> ordinary-edge hop veto threshold (0 B allocs).
/// </summary>
[Collection("GlobalState")]
public sealed class Wave22HazardCurriculumAndSafetyTests
{
    private readonly ITestOutputHelper _out;

    public Wave22HazardCurriculumAndSafetyTests(ITestOutputHelper output) => _out = output;

    private static void ResetWave22Cvars()
    {
        string[] names =
        {
            "bot_neural_hazard_curriculum",
            "bot_neural_safety_verifier",
            "bot_neural_train_supervision",
            "bot_neural_speed_drills",
            "bot_neural_pro_strafe",
            "bot_neural_traversal_gaze",
            "bot_neural_traversal_shadow",
            "bot_neural_climb_recovery",
            "bot_neural_ramp_jump_guard",
            "bot_neural_mw_hop_veto_speed",
            "bot_neural_auto_reset",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
            {
                string defVal = n switch
                {
                    "bot_neural_auto_reset" => "1",
                    "bot_neural_climb_recovery" => "1",
                    "bot_neural_ramp_jump_guard" => "1",
                    "bot_neural_mw_hop_veto_speed" => "320",
                    _ => "0",
                };
                Cvars.Set(n, defVal);
            }
        }
    }

    private static string HashFloatsSha256(ReadOnlySpan<float> values)
    {
        byte[] bytes = new byte[values.Length * sizeof(float)];
        Buffer.BlockCopy(values.ToArray(), 0, bytes, 0, bytes.Length);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static Brush BuildRampBrush(float x0, float x1, float y0, float y1, float z0, float z1, float bottomZ)
    {
        float dx = x1 - x0;
        float dz = z1 - z0;
        Vector3 topNormal = Vector3.Normalize(new Vector3(-dz, 0f, dx));
        float topDist = Vector3.Dot(topNormal, new Vector3(x0, 0f, z0));

        var planes = new[]
        {
            new BrushPlane(new Vector3(-1f, 0f, 0f), -x0, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 1f, 0f, 0f),  x1, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 0f,-1f, 0f), -y0, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 0f, 1f, 0f),  y1, 0, SuperContents.Solid),
            new BrushPlane(new Vector3( 0f, 0f,-1f), -bottomZ, 0, SuperContents.Solid),
            new BrushPlane(topNormal, topDist, 0, SuperContents.Solid),
        };

        var points = new[]
        {
            new Vector3(x0, y0, bottomZ),
            new Vector3(x1, y0, bottomZ),
            new Vector3(x0, y1, bottomZ),
            new Vector3(x1, y1, bottomZ),
            new Vector3(x0, y0, z0),
            new Vector3(x1, y0, z1),
            new Vector3(x0, y1, z0),
            new Vector3(x1, y1, z1),
        };

        var edgeDirs = new[]
        {
            new Vector3(1f, 0f, 0f),
            new Vector3(0f, 1f, 0f),
            new Vector3(0f, 0f, 1f),
            Vector3.Normalize(new Vector3(dx, 0f, dz)),
        };

        return new Brush(planes, points, edgeDirs, SuperContents.Solid, isAabb: false);
    }

    // =============================================================================================
    // W22-F1: Verified Successor-Chain Route Geometry, Realized Category Ratios & BenchMode Parity
    // =============================================================================================

    [Fact]
    public void W22F1_AnalyzeRouteGeometry_VerifiesVoidLiquidClimb_AndRespectsSolidWallsAndRamps()
    {
        // 1. Unguarded open-void catwalk (1-cell-wide walkway Y in [-24, +24] so 8-neighbors at Y=+/-32 are open abyss) vs wall-guarded catwalk.
        {
            var openWorld = new CollisionWorld();
            openWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -24f, -32f), new Vector3(256f, 24f, 0f), SuperContents.Solid));
            openWorld.BuildGrid();
            NavField openField = NavFieldBaker.Bake(openWorld, "w22_void_open", NavFieldIo.GeometryHash(openWorld));
            NavDistanceField openDist = NavDistanceField.Build(openField, new Vector3(192f, 0f, 24f));
            var openTrace = new TraceService(openWorld);

            MapCourseSource.RouteGeometryFlags openFlags = MapCourseSource.AnalyzeRouteGeometry(
                openField, openDist, new Vector3(-192f, 0f, 24f), openTrace);
            Assert.True((openFlags & MapCourseSource.RouteGeometryFlags.VoidRim) != 0,
                $"unguarded catwalk overlooking open abyss MUST flag VoidRim (got flags={openFlags})");
            Assert.Equal(MapCourseSource.RouteGeometryFlags.None, openFlags & MapCourseSource.RouteGeometryFlags.LiquidRim);
            Assert.Equal(MapCourseSource.RouteGeometryFlags.None, openFlags & MapCourseSource.RouteGeometryFlags.ConstrainedClimb);

            // Add solid waist-high walls on all four sides -> no exposed void rim!
            var walledWorld = new CollisionWorld();
            walledWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -24f, -32f), new Vector3(256f, 24f, 0f), SuperContents.Solid));
            walledWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -56f, -32f), new Vector3(256f, -24f, 128f), SuperContents.Solid));
            walledWorld.AddBrush(Brush.FromBox(new Vector3(-256f, 24f, -32f), new Vector3(256f, 56f, 128f), SuperContents.Solid));
            walledWorld.AddBrush(Brush.FromBox(new Vector3(-288f, -56f, -32f), new Vector3(-256f, 56f, 128f), SuperContents.Solid));
            walledWorld.AddBrush(Brush.FromBox(new Vector3(256f, -56f, -32f), new Vector3(288f, 56f, 128f), SuperContents.Solid));
            walledWorld.BuildGrid();
            NavField walledField = NavFieldBaker.Bake(walledWorld, "w22_void_walled", NavFieldIo.GeometryHash(walledWorld));
            NavDistanceField walledDist = NavDistanceField.Build(walledField, new Vector3(192f, 0f, 24f));
            var walledTrace = new TraceService(walledWorld);

            MapCourseSource.RouteGeometryFlags walledFlags = MapCourseSource.AnalyzeRouteGeometry(
                walledField, walledDist, new Vector3(-192f, 0f, 24f), walledTrace);
            Assert.Equal(MapCourseSource.RouteGeometryFlags.None, walledFlags & MapCourseSource.RouteGeometryFlags.VoidRim);
        }

        // 2. Exposed lava/slime rim vs wall-separated lava basin (seam at Y = 16 midway between cell centers Y = 0 and Y = 32).
        {
            var lavaWorld = new CollisionWorld();
            // Enclosed corridor floor (Y in [-64, 16], Z=0) with exposed lava basin right beside it (Y in [16, 128], Z=-24..4).
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -64f, -48f), new Vector3(256f, 128f, -24f), SuperContents.Solid));
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -64f, -24f), new Vector3(256f, 16f, 0f), SuperContents.Solid));
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-256f, 16f, -24f), new Vector3(256f, 128f, 4f), SuperContents.Lava));
            // Outer perimeter walls sealing the room.
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -96f, -48f), new Vector3(256f, -64f, 128f), SuperContents.Solid));
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-256f, 128f, -48f), new Vector3(256f, 160f, 128f), SuperContents.Solid));
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-288f, -96f, -48f), new Vector3(-256f, 160f, 128f), SuperContents.Solid));
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(256f, -96f, -48f), new Vector3(288f, 160f, 128f), SuperContents.Solid));
            lavaWorld.BuildGrid();

            NavField lavaField = NavFieldBaker.Bake(lavaWorld, "w22_lava_open", NavFieldIo.GeometryHash(lavaWorld));
            NavDistanceField lavaDist = NavDistanceField.Build(lavaField, new Vector3(192f, 0f, 24f));
            var lavaTrace = new TraceService(lavaWorld);

            MapCourseSource.RouteGeometryFlags lavaFlags = MapCourseSource.AnalyzeRouteGeometry(
                lavaField, lavaDist, new Vector3(-192f, 0f, 24f), lavaTrace);
            Assert.True((lavaFlags & MapCourseSource.RouteGeometryFlags.LiquidRim) != 0,
                $"route adjacent to unguarded lava trench MUST flag LiquidRim (got flags={lavaFlags})");

            // Add a solid dividing wall between walkway (Y <= 16) and lava (Y >= 24) -> LiquidRim MUST be false!
            lavaWorld.AddBrush(Brush.FromBox(new Vector3(-256f, 16f, -24f), new Vector3(256f, 24f, 96f), SuperContents.Solid));
            lavaWorld.BuildGrid();
            NavField walledLavaField = NavFieldBaker.Bake(lavaWorld, "w22_lava_walled", NavFieldIo.GeometryHash(lavaWorld));
            NavDistanceField walledLavaDist = NavDistanceField.Build(walledLavaField, new Vector3(192f, 0f, 24f));
            var walledLavaTrace = new TraceService(lavaWorld);

            MapCourseSource.RouteGeometryFlags walledLavaFlags = MapCourseSource.AnalyzeRouteGeometry(
                walledLavaField, walledLavaDist, new Vector3(-192f, 0f, 24f), walledLavaTrace);
            Assert.Equal(MapCourseSource.RouteGeometryFlags.None, walledLavaFlags & MapCourseSource.RouteGeometryFlags.LiquidRim);
        }

        // 3. Constrained climb (single-cell forwardDz = 48 > StepHeight = 34; step seam at X = -16 between cells -32 and 0)
        //    vs continuous walkable ramp (dz <= 8 per cell).
        {
            var climbWorld = new CollisionWorld();
            climbWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(192f, 128f, 0f), SuperContents.Solid));
            climbWorld.AddBrush(Brush.FromBox(new Vector3(-16f, -128f, 0f), new Vector3(192f, 128f, 48f), SuperContents.Solid));
            climbWorld.BuildGrid();
            NavField climbField = NavFieldBaker.Bake(climbWorld, "w22_climb", NavFieldIo.GeometryHash(climbWorld));
            NavDistanceField climbDist = NavDistanceField.Build(climbField, new Vector3(128f, 0f, 72f));
            var climbTrace = new TraceService(climbWorld);

            MapCourseSource.RouteGeometryFlags climbFlags = MapCourseSource.AnalyzeRouteGeometry(
                climbField, climbDist, new Vector3(-128f, 0f, 24f), climbTrace);
            Assert.True((climbFlags & MapCourseSource.RouteGeometryFlags.ConstrainedClimb) != 0,
                $"single-cell 48 qu upward ledge (> StepHeight 34 qu) MUST flag ConstrainedClimb (got flags={climbFlags})");

            // Continuous gentle ramp rising 96 qu over 384 qu (~8 qu per cell <= StepHeight) -> NOT ConstrainedClimb!
            var rampWorld = new CollisionWorld();
            rampWorld.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
            rampWorld.AddBrush(BuildRampBrush(0f, 384f, -128f, 128f, 0f, 96f, -32f));
            rampWorld.AddBrush(Brush.FromBox(new Vector3(384f, -128f, -32f), new Vector3(576f, 128f, 96f), SuperContents.Solid));
            rampWorld.BuildGrid();
            NavField rampField = NavFieldBaker.Bake(rampWorld, "w22_ramp", NavFieldIo.GeometryHash(rampWorld));
            NavDistanceField rampDist = NavDistanceField.Build(rampField, new Vector3(480f, 0f, 120f));
            var rampTrace = new TraceService(rampWorld);

            MapCourseSource.RouteGeometryFlags rampFlags = MapCourseSource.AnalyzeRouteGeometry(
                rampField, rampDist, new Vector3(-160f, 0f, 24f), rampTrace);
            Assert.Equal(MapCourseSource.RouteGeometryFlags.None, rampFlags & MapCourseSource.RouteGeometryFlags.ConstrainedClimb);
        }

        // 4. Category sampler exact 50 / 20 / 15 / 10 / 5 target ratios across 10,000 draws.
        var rng = new Random(22001);
        var counts = new int[5];
        const int Samples = 10_000;
        for (int i = 0; i < Samples; i++)
            counts[(int)MapCourseSource.SampleHazardRouteCategory(rng)]++;

        Assert.InRange(counts[(int)MapCourseSource.HazardRouteCategory.Ordinary] / (double)Samples, 0.48, 0.52);
        Assert.InRange(counts[(int)MapCourseSource.HazardRouteCategory.Long] / (double)Samples, 0.18, 0.22);
        Assert.InRange(counts[(int)MapCourseSource.HazardRouteCategory.VoidRim] / (double)Samples, 0.13, 0.17);
        Assert.InRange(counts[(int)MapCourseSource.HazardRouteCategory.LiquidRim] / (double)Samples, 0.085, 0.115);
        Assert.InRange(counts[(int)MapCourseSource.HazardRouteCategory.ConstrainedClimb] / (double)Samples, 0.04, 0.06);
        _out.WriteLine($"W22-F1 sampler ratios (N={Samples}): ord={counts[0]}, long={counts[1]}, void={counts[2]}, liq={counts[3]}, climb={counts[4]}");
    }

    [Fact]
    public void W22F1_BenchModeAndEval_StrictlyInactive_And_OpeningObsHashInvariant()
    {
        ResetWave22Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = "1";
            PolicyNetwork dummyEval = PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size);

            // (a) Active ONLY in live training (BenchMode=false && evalPolicy==null && cvar==1).
            var trainEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 22010,
                BenchMode = false,
                TraceFan = false,
            });
            Assert.True(trainEnv.HazardCurriculumActive);

            trainEnv.SetEvalPolicy(dummyEval);
            Assert.False(trainEnv.HazardCurriculumActive, "SetEvalPolicy MUST disable HazardCurriculumActive");
            trainEnv.SetEvalPolicy(null);
            Assert.True(trainEnv.HazardCurriculumActive);

            var benchEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 22010,
                BenchMode = true,
                TraceFan = false,
            });
            Assert.False(benchEnv.HazardCurriculumActive, "BenchMode MUST disable HazardCurriculumActive");

            TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = "0";
            Assert.False(trainEnv.HazardCurriculumActive, "default cvar=0 MUST disable HazardCurriculumActive");

            // (b) Opening observation SHA-256 invariance across BenchMode with cvar=0 vs cvar=1.
            static string CaptureOpeningHash(CourseGenerator.Stage stage, string cvarVal, bool useEval)
            {
                TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = cvarVal;
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = 22011,
                    BenchMode = true,
                    TraceFan = false,
                });
                if (useEval)
                    env.SetEvalPolicy(PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size));
                var obs = new float[TrainingEnv.ObservationSize];
                try
                {
                    env.Reset(obs);
                    Assert.False(env.HazardCurriculumActive);
                    return HashFloatsSha256(obs);
                }
                finally
                {
                    env.Shutdown();
                }
            }

            string h0 = CaptureOpeningHash(CourseGenerator.Stage.RealMaps, "0", useEval: true);
            string h1 = CaptureOpeningHash(CourseGenerator.Stage.RealMaps, "1", useEval: true);
            Assert.Equal(h0, h1);
            _out.WriteLine($"W22-F1 BenchMode opening hash parity verified: {h0[..16]} == {h1[..16]}");
        }
        finally
        {
            ResetWave22Cvars();
        }
    }

    // =============================================================================================
    // W22-F5: Geometry-Derived Training Map Weights (Formula, Profile, Determinism & Quota)
    // =============================================================================================

    [Fact]
    public void W22F5_GeometryDerivedWeights_FormulaDeterminism_And_WallAgnosticGeometryProfiles()
    {
        // 1. Exact formula verification: w_m = 1.0 + min(2.0, 20*V_m) + min(2.0, 200*(L_m + S_m)), capped at 5.0.
        Assert.Equal(1.0f, MapCourseSource.ComputeTrainingMapWeight(0f, 0f, 0f), precision: 5);
        Assert.Equal(2.0f, MapCourseSource.ComputeTrainingMapWeight(0.05f, 0f, 0f), precision: 5);
        Assert.Equal(3.0f, MapCourseSource.ComputeTrainingMapWeight(0.10f, 0f, 0f), precision: 5);
        Assert.Equal(3.0f, MapCourseSource.ComputeTrainingMapWeight(0.50f, 0f, 0f), precision: 5);
        Assert.Equal(2.0f, MapCourseSource.ComputeTrainingMapWeight(0f, 0.005f, 0f), precision: 5);
        Assert.Equal(3.0f, MapCourseSource.ComputeTrainingMapWeight(0f, 0f, 0.01f), precision: 5);
        Assert.Equal(3.0f, MapCourseSource.ComputeTrainingMapWeight(0f, 0.05f, 0.05f), precision: 5);
        Assert.Equal(5.0f, MapCourseSource.ComputeTrainingMapWeight(0.20f, 0.02f, 0.02f), precision: 5);
        Assert.Equal(1.0f, MapCourseSource.ComputeTrainingMapWeight(-1f, float.NaN, float.NegativeInfinity), precision: 5);

        // 2. Map-name-agnostic geometry profile computation across enclosed room, void catwalk, lava basin, slime basin.
        var roomWorld = new CollisionWorld();
        roomWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -192f, -32f), new Vector3(192f, 192f, 0f), SuperContents.Solid));
        roomWorld.AddBrush(Brush.FromBox(new Vector3(-224f, -224f, -32f), new Vector3(-192f, 224f, 128f), SuperContents.Solid));
        roomWorld.AddBrush(Brush.FromBox(new Vector3(192f, -224f, -32f), new Vector3(224f, 224f, 128f), SuperContents.Solid));
        roomWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -224f, -32f), new Vector3(192f, -192f, 128f), SuperContents.Solid));
        roomWorld.AddBrush(Brush.FromBox(new Vector3(-192f, 192f, -32f), new Vector3(192f, 224f, 128f), SuperContents.Solid));
        roomWorld.BuildGrid();
        NavField roomField = NavFieldBaker.Bake(roomWorld, "synth_indoor_a", NavFieldIo.GeometryHash(roomWorld));
        MapCourseSource.MapGeometryProfile roomProf1 = MapCourseSource.ComputeGeometryProfile(roomField, new TraceService(roomWorld));
        MapCourseSource.MapGeometryProfile roomProf2 = MapCourseSource.ComputeGeometryProfile(roomField, new TraceService(roomWorld));
        Assert.Equal(roomProf1, roomProf2);
        Assert.True(roomProf1.EligibleStandableSpans > 0);
        Assert.Equal(0, roomProf1.ExposedVoidRimSpans);
        Assert.Equal(0, roomProf1.ExposedLavaRimSpans);
        Assert.Equal(0, roomProf1.ExposedSlimeRimSpans);
        Assert.Equal(1.0f, roomProf1.TrainingWeight, precision: 5);

        var voidWorld = new CollisionWorld();
        voidWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -64f, -32f), new Vector3(192f, 64f, 0f), SuperContents.Solid));
        voidWorld.BuildGrid();
        NavField voidField = NavFieldBaker.Bake(voidWorld, "synth_void_a", NavFieldIo.GeometryHash(voidWorld));
        MapCourseSource.MapGeometryProfile voidProf = MapCourseSource.ComputeGeometryProfile(voidField, new TraceService(voidWorld));
        Assert.True(voidProf.HasVoidRim);
        Assert.True(voidProf.VoidFraction > 0.1f);
        Assert.True(voidProf.TrainingWeight > 2.5f);

        var slimeWorld = new CollisionWorld();
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -96f, -48f), new Vector3(192f, 128f, -24f), SuperContents.Solid));
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -96f, -24f), new Vector3(192f, 16f, 0f), SuperContents.Solid));
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(-192f, 16f, -24f), new Vector3(192f, 128f, 4f), SuperContents.Slime));
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(-224f, -128f, -48f), new Vector3(-192f, 160f, 128f), SuperContents.Solid));
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(192f, -128f, -48f), new Vector3(224f, 160f, 128f), SuperContents.Solid));
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -48f), new Vector3(192f, -96f, 128f), SuperContents.Solid));
        slimeWorld.AddBrush(Brush.FromBox(new Vector3(-192f, 128f, -48f), new Vector3(192f, 160f, 128f), SuperContents.Solid));
        slimeWorld.BuildGrid();
        NavField slimeField = NavFieldBaker.Bake(slimeWorld, "synth_slime_a", NavFieldIo.GeometryHash(slimeWorld));
        MapCourseSource.MapGeometryProfile slimeProf = MapCourseSource.ComputeGeometryProfile(slimeField, new TraceService(slimeWorld));
        Assert.True(slimeProf.HasLiquidRim,
            $"expected slimeProf.HasLiquidRim (eligible={slimeProf.EligibleStandableSpans}, slime={slimeProf.ExposedSlimeRimSpans}, lava={slimeProf.ExposedLavaRimSpans}, void={slimeProf.ExposedVoidRimSpans}, hasLiq={slimeWorld.HasLiquidBrushes})");
        Assert.True(slimeProf.ExposedSlimeRimSpans > 0);
        Assert.True(slimeProf.TrainingWeight > 1.5f);

        _out.WriteLine($"W22-F5 profiles: indoor w={roomProf1.TrainingWeight:F2} (V={roomProf1.VoidFraction:F3}), "
            + $"void w={voidProf.TrainingWeight:F2} (V={voidProf.VoidFraction:F3}), "
            + $"slime w={slimeProf.TrainingWeight:F2} (S={slimeProf.SlimeFraction:F3})");

        // 3. When real training maps are installed under TestPaths.Data, verify MapCourseSource weighted deck
        //    determinism, minimum quota (>= 1 entry per map), and strict eval/disabled uniformity.
        if (Directory.Exists(TestPaths.Data))
        {
            string tmpCache = Path.Combine(Path.GetTempPath(), $"va_w22_cache_{Guid.NewGuid():N}");
            try
            {
                MapCourseSource src;
                try
                {
                    src = new MapCourseSource(TestPaths.Data, mapList: "", allowHeldOutForEvalOnly: false, maxResidentMaps: 4)
                    {
                        CacheDir = tmpCache,
                    };
                }
                catch (InvalidOperationException)
                {
                    return; // no installed BSPs in this test environment
                }

                if (src.Pool.Count >= 2)
                {
                    string[] twoMaps = { src.Pool[0], src.Pool[1] };
                    src.Only = twoMaps;

                    // Disabled (default): exact uniform 1-per-cycle deck across 2 draws.
                    src.HazardCurriculumEnabled = false;
                    var rngOff = new Random(22050);
                    string? d0 = src.PickScheduledMap(rngOff);
                    string? d1 = src.PickScheduledMap(rngOff);
                    Assert.NotNull(d0);
                    Assert.NotNull(d1);
                    Assert.NotEqual(d0, d1, StringComparer.OrdinalIgnoreCase);

                    // Enabled: deterministic given same RNG seed, and every eligible map gets >= 1 draw per cycle (<= 10 draws for 2 maps).
                    src.HazardCurriculumEnabled = true;
                    var rngOnA = new Random(22051);
                    var seqA = new List<string>();
                    for (int i = 0; i < 20; i++)
                        seqA.Add(src.PickScheduledMap(rngOnA)!);

                    src.HazardCurriculumEnabled = false;
                    src.HazardCurriculumEnabled = true;
                    var rngOnB = new Random(22051);
                    var seqB = new List<string>();
                    for (int i = 0; i < 20; i++)
                        seqB.Add(src.PickScheduledMap(rngOnB)!);

                    Assert.Equal(seqA, seqB);
                    Assert.Contains(twoMaps[0], seqA, StringComparer.OrdinalIgnoreCase);
                    Assert.Contains(twoMaps[1], seqA, StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
                if (Directory.Exists(tmpCache))
                    Directory.Delete(tmpCache, recursive: true);
            }
        }
    }

    // =============================================================================================
    // W22-F2: Slope-Crest & Lateral-Momentum SUP2 Supervision (0-Flip, 0 B Alloc, Stage-Gated)
    // =============================================================================================

    [Fact]
    public void W22F2_SafetyVerifier_SlopeCrest_And_LateralMomentum_ActionIndependent_ZeroAlloc_And_StageGated()
    {
        // (a) Slope-crest fixture: sloped ramp X in [-256, 128] rising Z=0 -> Z=128 (slope ~0.33, normal.Z ~0.948 < 0.995),
        //     crest drops immediately into open void + lethal trigger_hurt past X > 128.
        //     Bot sits at X = -72 (200 qu before crest -> requires the new 224 qu probe!) at xySpeed = 155 qu/s
        //     (>= 140 and < old 180 threshold!) with completely clean observation channels.
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-384f, -192f, -32f), new Vector3(-256f, 192f, 0f), SuperContents.Solid));
            col.AddBrush(BuildRampBrush(-256f, 128f, -192f, 192f, 0f, 128f, -32f));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-320f, 0f, 24f)),
                new("trigger_hurt", new Vector3(384f, 0f, -160f))
                {
                    Fields = { ["mins"] = "-256 -256 -160", ["maxs"] = "256 256 160", ["dmg"] = "10000" },
                },
            });
            gw.Boot("dm");
            try
            {
                NavField field = NavFieldBaker.Bake(col, "w22f2_slope", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(-320f, 0f, 24f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f2_slope").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;

                // Place on sloped ramp near X = -72 (200 qu from crest X=128) with xySpeed = 155 qu/s (< old 180) and GroundNormal.Z < 0.995!
                float rampZAtMinus72 = (-72f - (-256f)) / 384f * 128f; // 61.33 qu
                bot.Origin = new Vector3(-72f, 0f, rampZAtMinus72 + NavDistanceField.OriginAboveFloor);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(155f, 0f, 35f);
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.Normalize(new Vector3(-128f, 0f, 384f)); // Z ≈ 0.9487 < 0.995
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                // Clean observation (ALL warning channels off, obs[602] = 1.0 safe clearance) so ONLY W22-F2 slope-crest triggers!
                var cleanObs = new float[NeuralObservation.Size];
                cleanObs[NeuralObservation.OffLanding + 0] = 1f;
                cleanObs[NeuralObservation.OffLanding + 12] = 1f;
                cleanObs[NeuralObservation.OffLanding + 26] = 1f;

                var verifier = new NeuralSafetyVerifier();
                var fwdAct = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
                SafetyVerificationResult probeSlope = verifier.Evaluate(
                    bot, in fwdAct, Vector3.UnitX, cleanObs, field, route, features,
                    gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                Assert.True(probeSlope.Evaluated,
                    "W22-F2(a) sloped ramp (GroundNormal.Z < 0.995, xySpeed=155 >= 140, crest at 200 <= 224 qu) MUST trigger evaluation");

                // Move closer to the crest (X = 80, fast upward slope launch) and verify 0-flip action-independence across all 18 actions!
                float rampZAt80 = (80f - (-256f)) / 384f * 128f; // 112 qu
                bot.Origin = new Vector3(80f, 0f, rampZAt80 + NavDistanceField.OriginAboveFloor);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(340f, 0f, 113f);
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                int failing = 0;
                uint mask0 = 0u;
                byte move0 = 0;
                bool jump0 = false;
                for (int j = 0; j < 2; j++)
                {
                    for (int m = 0; m < ActionSpace.MoveCount; m++)
                    {
                        (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                        var act = new NeuralAction { MoveForward = mf, MoveRight = mr, Jump = j != 0, WeaponSelect = -1 };
                        SafetyVerificationResult res = verifier.Evaluate(
                            bot, in act, Vector3.UnitX, cleanObs, field, route, features,
                            gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                        Assert.True(res.Evaluated);
                        if (!res.ChosenUnsafe) continue;
                        failing++;
                        Assert.True(res.SafeAlternativeFound);
                        Assert.NotEqual(0u, res.SafeActionMask);
                        if (failing == 1)
                        {
                            mask0 = res.SafeActionMask;
                            move0 = res.CorrectiveMove;
                            jump0 = res.CorrectiveJump;
                        }
                        else
                        {
                            Assert.Equal(mask0, res.SafeActionMask);
                            Assert.Equal(move0, res.CorrectiveMove);
                            Assert.Equal(jump0, res.CorrectiveJump);
                        }
                    }
                }
                Assert.True(failing >= 3, $"expected multiple failing actions on slope-crest launch, saw {failing}");

                // Zero heap allocations on warmed slope-crest Evaluate!
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 50; i++)
                    _ = verifier.Evaluate(bot, in fwdAct, Vector3.UnitX, cleanObs, field, route, features,
                        gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
                _out.WriteLine($"W22-F2(a) slope-crest verified: {failing} failing actions -> 0 flips, mask=0x{mask0:x5}, 0 B allocs");
            }
            finally
            {
                gw.Shutdown();
            }
        }

        // (b) Grounded lateral-momentum runoff fixture: flat narrow bridge X in [-256, 384], Y in [-48, +48],
        //     route straight along +X; open void + trigger_hurt for Y > 48.
        //     Bot sits at (0, 16, 24) (32 qu from Y=48 rim!), xySpeed = 240 qu/s misaligned ~35 deg toward +Y rim,
        //     clean obs -> MUST trigger W22-F2(b) with 0 flips across all 18 actions and 0 B allocs!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -48f, -32f), new Vector3(384f, 48f, 0f), SuperContents.Solid));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-192f, 0f, 24f)),
                new("trigger_hurt", new Vector3(64f, 256f, -160f))
                {
                    Fields = { ["mins"] = "-512 -192 -160", ["maxs"] = "512 192 160", ["dmg"] = "10000" },
                },
            });
            gw.Boot("dm");
            try
            {
                NavField field = NavFieldBaker.Bake(col, "w22f2_lateral", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(320f, 0f, 24f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f2_lat").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Origin = new Vector3(0f, 16f, 24f);
                bot.OldOrigin = bot.Origin;
                // ~35 deg off +X route toward +Y void rim at 280 qu/s!
                bot.Velocity = new Vector3(229f, 161f, 0f);
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                var cleanObs = new float[NeuralObservation.Size];
                cleanObs[NeuralObservation.OffLanding + 0] = 1f;
                cleanObs[NeuralObservation.OffLanding + 12] = 1f;
                cleanObs[NeuralObservation.OffLanding + 26] = 1f;

                var verifier = new NeuralSafetyVerifier();
                int failing = 0;
                uint mask0 = 0u;
                byte move0 = 0;
                bool jump0 = false;
                for (int j = 0; j < 2; j++)
                {
                    for (int m = 0; m < ActionSpace.MoveCount; m++)
                    {
                        (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                        var act = new NeuralAction { MoveForward = mf, MoveRight = mr, Jump = j != 0, WeaponSelect = -1 };
                        SafetyVerificationResult res = verifier.Evaluate(
                            bot, in act, Vector3.UnitX, cleanObs, field, route, features,
                            gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                        Assert.True(res.Evaluated, "W22-F2(b) grounded lateral-momentum rim runoff MUST trigger evaluation");
                        if (!res.ChosenUnsafe) continue;
                        failing++;
                        Assert.True(res.SafeAlternativeFound);
                        Assert.NotEqual(0u, res.SafeActionMask);
                        if (failing == 1)
                        {
                            mask0 = res.SafeActionMask;
                            move0 = res.CorrectiveMove;
                            jump0 = res.CorrectiveJump;
                        }
                        else
                        {
                            Assert.Equal(mask0, res.SafeActionMask);
                            Assert.Equal(move0, res.CorrectiveMove);
                            Assert.Equal(jump0, res.CorrectiveJump);
                        }
                    }
                }
                Assert.True(failing >= 3, $"expected multiple failing actions on lateral-momentum rim runoff, saw {failing}");

                var rightIntoRim = new NeuralAction { MoveForward = 0f, MoveRight = -1f, Jump = false, WeaponSelect = -1 };
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 50; i++)
                    _ = verifier.Evaluate(bot, in rightIntoRim, Vector3.UnitX, cleanObs, field, route, features,
                        gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
                _out.WriteLine($"W22-F2(b) lateral-momentum verified: {failing} failing actions -> 0 flips, mask=0x{mask0:x5}, 0 B allocs");
            }
            finally
            {
                gw.Shutdown();
            }
        }

        // (c) Strict stage gating: zero emission on S1, S2, S5, S7, S8, S12; active ONLY on {S6, S9, S10, S11}.
        ResetWave22Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            foreach (CourseGenerator.Stage offStage in new[]
                     {
                         CourseGenerator.Stage.Flat,
                         CourseGenerator.Stage.Corridor,
                         CourseGenerator.Stage.WeaponGaps,
                         CourseGenerator.Stage.Transits,
                         CourseGenerator.Stage.TrickJumps,
                         CourseGenerator.Stage.ArrivalHold,
                     })
            {
                Assert.False(TrainingEnv.StageSupportsSafetyVerifier(offStage));
                var env = new TrainingEnv(new TrainingEnv.Config { Agents = 1, Stage = offStage, Seed = 22020, BenchMode = false });
                Assert.False(env.IsSafetyVerifierActive);
            }
            foreach (CourseGenerator.Stage onStage in new[]
                     {
                         CourseGenerator.Stage.RealMaps,
                         CourseGenerator.Stage.CombatTraversal,
                         CourseGenerator.Stage.RealCtf,
                         CourseGenerator.Stage.WaypointCircuits,
                     })
            {
                Assert.True(TrainingEnv.StageSupportsSafetyVerifier(onStage));
                var env = new TrainingEnv(new TrainingEnv.Config { Agents = 1, Stage = onStage, Seed = 22020, BenchMode = false });
                Assert.True(env.IsSafetyVerifierActive);
            }
        }
        finally
        {
            ResetWave22Cvars();
        }
    }

    // =============================================================================================
    // W22-F3a: Landing-Validated Climb-Restricted Stagnant Recovery (0 B Allocs)
    // =============================================================================================

    [Fact]
    public void W22F3a_ClimbRecovery_TriggersOnClimbStall_AbstainsOverVoidOrLava_ZeroAlloc()
    {
        // 1. Safe climb step: lower floor X in [-192, 256] at Z=0, upper standable ledge X in [-16, 256] at Z=48 (> StepHeight 34),
        //    so cell X=-32 (hull [-48,-16]) steps cleanly in 1 cell onto cell X=0 (hull [-16,+16]) with forwardDz=48.
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(256f, 128f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-16f, -128f, 0f), new Vector3(256f, 128f, 48f), SuperContents.Solid));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-96f, 0f, 24f)),
            });
            gw.Boot("dm");
            ResetWave22Cvars();
            try
            {
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_climb_recovery", "1");

                NavField field = NavFieldBaker.Bake(col, "w22f3a_safe", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(192f, 0f, 72f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f3a").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Health = 100f;
                bot.Origin = new Vector3(-32f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = Vector3.Zero;
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                loco.Reset(bot, gw.Time);

                MoveIntent MakeIntent(int stagnant, int noProg, bool detour = false, bool stop = false) => new()
                {
                    GoalPos = new Vector3(192f, 0f, 72f),
                    OriginalGoalPos = new Vector3(192f, 0f, 72f),
                    HasOriginalGoalPos = true,
                    CorridorA = new Vector3(64f, 0f, 72f),
                    CorridorB = new Vector3(192f, 0f, 72f),
                    Route = route,
                    Urgency = 1f,
                    WeaponMovementAllowed = false,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                    StagnantDecisions = stagnant,
                    NoProgressDecisions = noProg,
                    DetourActive = detour,
                    StopAtGoal = stop,
                };

                float now = gw.Time + 1f;
                const float dt = 1f / 16f;
                const float tickDt = 1f / 64f;
                loco.PendingExternalAction = new NeuralAction { MoveForward = 0f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };

                // Below threshold -> inactive!
                MovementInput below = loco.Think(bot, MakeIntent(31, 95), field, features, Vector3.Zero, now, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(loco.LastClimbRecoveryActive);
                Assert.False(below.ButtonJump);

                // DetourActive -> inactive!
                MovementInput detour = loco.Think(bot, MakeIntent(40, 100, detour: true), field, features, Vector3.Zero, now + dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(loco.LastClimbRecoveryActive);
                Assert.False(detour.ButtonJump);

                // StopAtGoal -> inactive!
                MovementInput stop = loco.Think(bot, MakeIntent(40, 100, stop: true), field, features, Vector3.Zero, now + 2f * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(loco.LastClimbRecoveryActive);
                Assert.False(stop.ButtonJump);

                // StagnantDecisions >= 32 at imminent climb edge -> ACTIVE + forward steer + Jump!
                bool foundClimb = route.TryFindUpcomingSingleCellClimbEdge(bot.Origin, 6, out int dbgHop, out Vector3 dbgClimbPos, out float dbgDz);
                MovementInput activeStag = loco.Think(bot, MakeIntent(32, 0), field, features, Vector3.Zero, now + 3f * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.True(loco.LastClimbRecoveryActive,
                    $"W22-F3a MUST engage when StagnantDecisions >= 32 before safe climb edge (foundClimb={foundClimb}, hop={dbgHop}, climbPos={dbgClimbPos}, dz={dbgDz}, distHere={route.DistanceAt(bot.Origin)}, mode={loco.Traversal.OwnerMode})");
                Assert.True(activeStag.ButtonJump, "W22-F3a MUST issue jump for imminent climb edge");
                Assert.True(activeStag.MoveValues.X > 200f, $"W22-F3a MUST steer toward climb ledge (got move={activeStag.MoveValues})");

                // NoProgressDecisions >= 96 (even with StagnantDecisions == 0) -> ACTIVE!
                MovementInput activeNoProg = loco.Think(bot, MakeIntent(0, 96), field, features, Vector3.Zero, now + 4f * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.True(loco.LastClimbRecoveryActive, "W22-F3a MUST engage when NoProgressDecisions >= 96 before safe climb edge");
                Assert.True(activeNoProg.ButtonJump);

                // Zero heap allocations across 200 warmed Think + AdvanceRepeatTick calls!
                MoveIntent allocIntent = MakeIntent(40, 0);
                for (int w = 0; w < 16; w++)
                {
                    MovementInput mi = loco.Think(bot, in allocIntent, field, features, Vector3.Zero, now + (10 + w) * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                    loco.AdvanceRepeatTick(bot, field, tickDt, now + (10 + w) * dt + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
                }
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 200; k++)
                {
                    MovementInput mi = loco.Think(bot, in allocIntent, field, features, Vector3.Zero, now + (30 + k) * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                    Assert.True(loco.LastClimbRecoveryActive);
                    Assert.True(mi.ButtonJump);
                    loco.AdvanceRepeatTick(bot, field, tickDt, now + (30 + k) * dt + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
                    Assert.True(mi.ButtonJump);
                }
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

                // Now place a trigger_hurt directly on the climb landing spot (cell X = 0, Z = 72) -> MUST ABSTAIN!
                Entity hurt = Api.Entities.Spawn();
                hurt.ClassName = "trigger_hurt";
                hurt.Dmg = 10000f;
                hurt.Solid = Solid.Trigger;
                Api.Entities.SetOrigin(hurt, new Vector3(0f, 0f, 72f));
                Api.Entities.SetSize(hurt, new Vector3(-24f, -64f, -32f), new Vector3(24f, 64f, 96f));
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);

                MovementInput hurtAbstain = loco.Think(bot, MakeIntent(40, 100), field, features, Vector3.Zero, now + 300f * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(loco.LastClimbRecoveryActive, "W22-F3a MUST abstain when trigger_hurt covers climb landing");
                Assert.False(hurtAbstain.ButtonJump);
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }

        // 2. Climb step with immediate void overshoot (thin 1-cell lip at X in [-16, 16] with open abyss past X > 16)
        //    AND climb step with lava right past the lip -> MUST ABSTAIN!
        foreach (bool useLava in new[] { false, true })
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(16f, 128f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-16f, -128f, 0f), new Vector3(16f, 128f, 48f), SuperContents.Solid));
            if (useLava)
            {
                col.AddBrush(Brush.FromBox(new Vector3(16f, -128f, -32f), new Vector3(192f, 128f, 16f), SuperContents.Solid));
                col.AddBrush(Brush.FromBox(new Vector3(16f, -128f, 16f), new Vector3(192f, 128f, 52f), SuperContents.Lava));
            }
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-96f, 0f, 24f)),
            });
            gw.Boot("dm");
            ResetWave22Cvars();
            try
            {
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_climb_recovery", "1");

                NavField field = NavFieldBaker.Bake(col, useLava ? "w22f3a_lava" : "w22f3a_void", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(0f, 0f, 72f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f3a_haz").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Health = 100f;
                bot.Origin = new Vector3(-32f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = Vector3.Zero;
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                // Confirm the single-cell climb edge DOES exist so abstention is strictly due to landing/overshoot hazard safety!
                Assert.True(route.TryFindUpcomingSingleCellClimbEdge(bot.Origin, 6, out _, out _, out _));

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                loco.Reset(bot, gw.Time);
                loco.PendingExternalAction = new NeuralAction { MoveForward = 0f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };

                var intent = new MoveIntent
                {
                    GoalPos = new Vector3(0f, 0f, 72f),
                    OriginalGoalPos = new Vector3(0f, 0f, 72f),
                    HasOriginalGoalPos = true,
                    CorridorA = new Vector3(0f, 0f, 72f),
                    CorridorB = new Vector3(0f, 0f, 72f),
                    Route = route,
                    Urgency = 1f,
                    WeaponMovementAllowed = false,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                    StagnantDecisions = 48,
                    NoProgressDecisions = 120,
                };

                MovementInput res = loco.Think(bot, in intent, field, features, Vector3.Zero, gw.Time + 1f, 1f / 16f, 360f,
                    traceFan: false, tickDt: 1f / 64f);
                Assert.False(loco.LastClimbRecoveryActive,
                    $"W22-F3a MUST abstain when jump overshoot lands in {(useLava ? "lava" : "void")}");
                Assert.False(res.ButtonJump);
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }
        _out.WriteLine("W22-F3a verified: triggers on climb stall (32 stag / 96 no-prog), 0 B allocs, abstains over hurt/void/lava");
    }

    // =============================================================================================
    // W22-F3b: Continuous-Ramp vs Mandatory-Gap/Climb Guard & MovementWeapon Ordinary-Edge Veto
    // =============================================================================================

    [Fact]
    public void W22F3b_ContinuousRamp_DoesNotSetRequiredJump_And_MovementWeaponVetoRespectsThresholdAndGuards()
    {
        // 1. Continuous ramp rising 96 qu over 384 qu (each single-cell step <= 8 qu <= StepHeight 34 qu),
        //    ending in open void past X > 384!
        //    CorridorA is 320 qu ahead -> CorridorA.Z - bot.Origin.Z > 34 qu, YET every immediate edge is ordinary ramp!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
            col.AddBrush(BuildRampBrush(0f, 384f, -128f, 128f, 0f, 96f, -32f));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-96f, 0f, 24f)),
            });
            gw.Boot("dm");
            ResetWave22Cvars();
            try
            {
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_ramp_jump_guard", "1");

                NavField field = NavFieldBaker.Bake(col, "w22f3b_ramp", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(352f, 0f, 112f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f3b_ramp").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Health = 100f;
                // Bot on ramp at X = 224 (Z_floor = 56), running uphill toward open crest at X = 384!
                bot.Origin = new Vector3(224f, 0f, 56f + NavDistanceField.OriginAboveFloor);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(420f, 0f, 0f);
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.Normalize(new Vector3(-96f, 0f, 384f));
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                Assert.True(route.InspectImmediateRouteEdges(bot.Origin, maxHops: 8, maxHorizontalDist: 256f,
                    out bool hasStepUp, out bool hasGap, out bool hasWarp));
                Assert.False(hasStepUp);
                Assert.False(hasGap);
                Assert.False(hasWarp);

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                loco.Reset(bot, gw.Time);
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };

                // CorridorA is deliberately > StepHeight higher than bot.Origin (simulating 320 qu lookahead on ramp).
                var rampIntent = new MoveIntent
                {
                    GoalPos = new Vector3(352f, 0f, 120f),
                    OriginalGoalPos = new Vector3(352f, 0f, 120f),
                    HasOriginalGoalPos = true,
                    CorridorA = new Vector3(352f, 0f, 128f),
                    CorridorB = new Vector3(352f, 0f, 128f),
                    Route = route,
                    Urgency = 1f,
                    WeaponMovementAllowed = false,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                };

                MovementInput mi = loco.Think(bot, in rampIntent, field, features, Vector3.Zero, gw.Time + 1f, 1f / 16f, 360f,
                    traceFan: false, tickDt: 1f / 64f);
                Assert.False(loco.Traversal.RouteRequiresJumpOrTransit,
                    "continuous single-cell ramp MUST NOT falsely set RouteRequiresJumpOrTransit=true");
                Assert.True(loco.Traversal.ImmediateEdgesOrdinaryWalkOrRamp);
                Assert.True(loco.LastUnsafeHopCancelled, "unsafe optional jump off continuous ramp crest into void MUST be cancelled");
                Assert.False(mi.ButtonJump);
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }

        // 2. Mandatory gap jump (128 qu chasm -> step > 1) MUST set RouteRequiresGapJump and NOT be falsely vetoed!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(128f, -128f, -32f), new Vector3(384f, 128f, 0f), SuperContents.Solid));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-96f, 0f, 24f)),
            });
            gw.Boot("dm");
            ResetWave22Cvars();
            try
            {
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_ramp_jump_guard", "1");

                NavField field = NavFieldBaker.Bake(col, "w22f3b_gap", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(256f, 0f, 24f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f3b_gap").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Health = 100f;
                bot.Origin = new Vector3(-32f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(360f, 0f, 0f);
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                Assert.True(route.InspectImmediateRouteEdges(bot.Origin, maxHops: 8, maxHorizontalDist: 256f,
                    out _, out bool hasGap, out _));
                Assert.True(hasGap, "128 qu chasm MUST be detected as hasGap=true");

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                loco.Reset(bot, gw.Time);
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };

                var gapIntent = new MoveIntent
                {
                    GoalPos = new Vector3(256f, 0f, 24f),
                    OriginalGoalPos = new Vector3(256f, 0f, 24f),
                    HasOriginalGoalPos = true,
                    CorridorA = new Vector3(256f, 0f, 24f),
                    CorridorB = new Vector3(256f, 0f, 24f),
                    Route = route,
                    Urgency = 1f,
                    WeaponMovementAllowed = false,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                };
                MovementInput mi = loco.Think(bot, in gapIntent, field, features, Vector3.Zero, gw.Time + 1f, 1f / 16f, 360f,
                    traceFan: false, tickDt: 1f / 64f);
                Assert.True(loco.Traversal.RouteRequiresGapJump);
                Assert.False(loco.Traversal.ImmediateEdgesOrdinaryWalkOrRamp);
                Assert.False(loco.LastUnsafeHopCancelled, "aligned mandatory gap jump at rim MUST NOT be cancelled");
                Assert.True(mi.ButtonJump);
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }

        // 3. MovementWeapon ordinary-edge threshold (default 320 qu/s): cancels at 340 qu/s on ordinary flat edge,
        //    preserves 280 qu/s, preserves Attack1, preserves ExcludeProStrafe (S12), preserves step-up climb, 0 B allocs!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-512f, -256f, -32f), new Vector3(128f, 256f, 0f), SuperContents.Solid));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-256f, 0f, 24f)),
            });
            gw.Boot("dm");
            ResetWave22Cvars();
            try
            {
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_mw_hop_veto_speed", "320");

                NavField field = NavFieldBaker.Bake(col, "w22f3b_mw", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(96f, 0f, 24f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22f3b_mw").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Health = 100f;
                if (NeuralObservation.MovementWeaponAt(0) is { } blaster)
                {
                    bot.OwnedWeaponSet.Add(blaster);
                    Inventory.SwitchWeapon(bot, blaster);
                    WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
                    st.CurrentWeaponId = blaster.RegistryId;
                    st.SwitchWeaponId = blaster.RegistryId;
                    st.State = WeaponFireState.Ready;
                }

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                Vector3 edgePos = new(48f, 0f, 24f);
                Vector3 edgeGoal = new(96f, 0f, 24f);

                void Place(Vector3 vel)
                {
                    bot.Origin = edgePos;
                    bot.OldOrigin = edgePos;
                    bot.Velocity = vel;
                    bot.Angles = Vector3.Zero;
                    bot.ViewAngles = Vector3.Zero;
                    bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                    bot.GroundNormal = Vector3.UnitZ;
                    gw.ServerServices.ServerEntities.LinkPlayer(bot);
                }

                var mwIntent = new MoveIntent
                {
                    GoalPos = edgeGoal,
                    OriginalGoalPos = edgeGoal,
                    HasOriginalGoalPos = true,
                    CorridorA = edgeGoal,
                    CorridorB = edgeGoal,
                    Route = route,
                    Urgency = 1f,
                    WeaponMovementAllowed = true,
                    WeaponCommitActive = true,
                    WeaponFireReady = true,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                };

                float now = gw.Time + 1f;
                const float dt = 1f / 16f;
                const float tickDt = 1f / 64f;

                // 340 qu/s >= 320 qu/s on ordinary walk edge -> CANCELLED on Think & repeat tick!
                Place(new Vector3(340f, 0f, 0f));
                loco.Reset(bot, now);
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                MovementInput veto340 = loco.Think(bot, in mwIntent, field, features, Vector3.Zero, now, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.Equal(TraversalOwnerMode.MovementWeapon, loco.Traversal.OwnerMode);
                Assert.True(loco.Traversal.ImmediateEdgesOrdinaryWalkOrRamp);
                Assert.False(veto340.ButtonJump, "340 qu/s >= 320 qu/s ordinary-edge unsafe MovementWeapon hop MUST be cancelled");
                Assert.True(loco.LastUnsafeHopCancelled);

                // 280 qu/s < 320 qu/s -> NOT cancelled!
                Place(new Vector3(280f, 0f, 0f));
                MovementInput allow280 = loco.Think(bot, in mwIntent, field, features, Vector3.Zero, now + dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.True(allow280.ButtonJump, "280 qu/s < 320 qu/s MUST NOT be cancelled");
                Assert.False(loco.LastUnsafeHopCancelled);

                // ExcludeProStrafe (Stage 12 ArrivalHold) at 340 qu/s -> NOT cancelled!
                Place(new Vector3(340f, 0f, 0f));
                loco.ExcludeProStrafe = true;
                MovementInput allowS12 = loco.Think(bot, in mwIntent, field, features, Vector3.Zero, now + 2f * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.True(allowS12.ButtonJump, "ExcludeProStrafe (Stage 12) MUST NOT be vetoed");
                Assert.False(loco.LastUnsafeHopCancelled);
                loco.ExcludeProStrafe = false;

                // Actual weapon fire (Attack1=true) at 340 qu/s -> NOT cancelled!
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, Attack1 = true, WeaponSelect = -1 };
                MovementInput allowAttack = loco.Think(bot, in mwIntent, field, features, Vector3.Zero, now + 3f * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.True(allowAttack.ButtonJump, "Attack1=true MUST NOT be vetoed");
                Assert.False(loco.LastUnsafeHopCancelled);

                // Zero heap allocations across 200 warmed cycles!
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                for (int w = 0; w < 16; w++)
                {
                    MovementInput mi = loco.Think(bot, in mwIntent, field, features, Vector3.Zero, now + (10 + w) * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                    mi.ButtonJump = true;
                    loco.AdvanceRepeatTick(bot, field, tickDt, now + (10 + w) * dt + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
                }
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 200; k++)
                {
                    MovementInput mi = loco.Think(bot, in mwIntent, field, features, Vector3.Zero, now + (30 + k) * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                    Assert.False(mi.ButtonJump);
                    mi.ButtonJump = true;
                    loco.AdvanceRepeatTick(bot, field, tickDt, now + (30 + k) * dt + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
                    Assert.False(mi.ButtonJump);
                }
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
                _out.WriteLine("W22-F3b verified: continuous ramp fix, gap preservation, 320 qu/s ordinary-edge veto, S12/Attack1 protection, 0 B allocs");
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }
    }
}
