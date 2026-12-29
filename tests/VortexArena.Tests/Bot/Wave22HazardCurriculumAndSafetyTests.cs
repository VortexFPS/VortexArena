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
            "bot_neural_real_map_speed_sup",
            "bot_neural_fast_capture_reward",
            "bot_neural_failure_replay",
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
                int safeCount = 0;
                uint mask0 = 0u;
                byte move0 = 0;
                bool jump0 = false;
                uint unsafeBits = 0u;
                for (int j = 0; j < 2; j++)
                {
                    for (int m = 0; m < ActionSpace.MoveCount; m++)
                    {
                        int actionIdx = j * ActionSpace.MoveCount + m;
                        (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                        var act = new NeuralAction { MoveForward = mf, MoveRight = mr, Jump = j != 0, WeaponSelect = -1 };
                        SafetyVerificationResult res = verifier.Evaluate(
                            bot, in act, Vector3.UnitX, cleanObs, field, route, features,
                            gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                        Assert.True(res.Evaluated);
                        if (!res.ChosenUnsafe)
                        {
                            // Safe chosen action MUST emit NO corrective hazard label (SafeActionMask == 0u, Penalty == 0f).
                            safeCount++;
                            Assert.False(res.SafeAlternativeFound);
                            Assert.Equal(0u, res.SafeActionMask);
                            Assert.Equal(0f, res.Penalty);
                            continue;
                        }
                        failing++;
                        unsafeBits |= 1u << actionIdx;
                        Assert.True(res.SafeAlternativeFound);
                        Assert.NotEqual(0u, res.SafeActionMask);
                        Assert.True(res.Penalty > 0f);
                        Assert.Equal(0u, res.SafeActionMask & (1u << actionIdx));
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
                Assert.True(safeCount >= 1, "expected at least one safe action on slope-crest launch");
                Assert.Equal(0u, mask0 & unsafeBits);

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
                int safeCount = 0;
                uint mask0 = 0u;
                byte move0 = 0;
                bool jump0 = false;
                uint unsafeBits = 0u;
                for (int j = 0; j < 2; j++)
                {
                    for (int m = 0; m < ActionSpace.MoveCount; m++)
                    {
                        int actionIdx = j * ActionSpace.MoveCount + m;
                        (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                        var act = new NeuralAction { MoveForward = mf, MoveRight = mr, Jump = j != 0, WeaponSelect = -1 };
                        SafetyVerificationResult res = verifier.Evaluate(
                            bot, in act, Vector3.UnitX, cleanObs, field, route, features,
                            gw.Time, maxSpeed: 360f, worldMinsZ: col.WorldMins.Z, isStage12: false);
                        Assert.True(res.Evaluated, "W22-F2(b) grounded lateral-momentum rim runoff MUST trigger evaluation");
                        if (!res.ChosenUnsafe)
                        {
                            safeCount++;
                            Assert.False(res.SafeAlternativeFound);
                            Assert.Equal(0u, res.SafeActionMask);
                            Assert.Equal(0f, res.Penalty);
                            continue;
                        }
                        failing++;
                        unsafeBits |= 1u << actionIdx;
                        Assert.True(res.SafeAlternativeFound);
                        Assert.NotEqual(0u, res.SafeActionMask);
                        Assert.True(res.Penalty > 0f);
                        Assert.Equal(0u, res.SafeActionMask & (1u << actionIdx));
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
                Assert.True(safeCount >= 1, "expected at least one safe action on lateral-momentum rim runoff");
                Assert.Equal(0u, mask0 & unsafeBits);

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

        // (c) Strict stage gating: zero hazard flags/masks/penalties on S1, S2, S5, S7, S8, S12 even when
        //     general SUP2 wire framing (bot_neural_train_supervision=1) AND bot_neural_safety_verifier=1 are active;
        //     active ONLY on {S6, S9, S10, S11}.
        ResetWave22Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = "1";

            var obs = new float[TrainingEnv.ObservationSize];
            var act = new float[ActionEncoding.Size];
            act[0] = 1f; // forward
            act[4] = 1f; // jump
            var rew = new float[1];
            var done = new byte[1];
            var trunc = new byte[1];
            Span<byte> supFlags = stackalloc byte[1];
            Span<byte> supMoves = stackalloc byte[1];
            Span<uint> supMasks = stackalloc uint[1];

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
                bool isRealMapStage = offStage == CourseGenerator.Stage.ArrivalHold;
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = offStage,
                    Seed = 22020,
                    BenchMode = false,
                    TraceFan = false,
                    DataRoot = isRealMapStage && Directory.Exists(TestPaths.Data) ? TestPaths.Data : "",
                });
                Assert.True(env.TrainSupervisionActive, $"general SUP2 framing must be active on {offStage}");
                Assert.False(env.IsSafetyVerifierActive, $"safety verifier MUST be inactive on {offStage}");

                if (!isRealMapStage || (Directory.Exists(TestPaths.Data) && TestPaths.Maps != TestPaths.MapContent.None))
                {
                    try
                    {
                        env.Reset(obs);
                        for (int step = 0; step < 4; step++)
                        {
                            env.Step(act, obs, rew, done, trunc);
                            env.CopyTrainSupervision(supFlags, supMoves, supMasks);
                            Assert.Null(env.SafetyVerifier);
                            Assert.Equal(0f, env.AgentSafetyVerifierPenalty(0));
                            Assert.Equal(0, supFlags[0] & (TrainingEnv.TrainSupFlagHazardCorrValid | TrainingEnv.TrainSupFlagHazardCorrJump));
                            Assert.Equal((byte)0, supMoves[0]);
                            Assert.Equal(0u, supMasks[0]);
                        }
                    }
                    finally
                    {
                        env.Shutdown();
                    }
                }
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

    // =============================================================================================
    // Astra Audit Regressions (Findings #1, #2, #3, #5, #6)
    // =============================================================================================

    private sealed class TestMoveInput : IMovementInput
    {
        public Vector3 ViewAngles { get; set; }
        public Vector3 MoveValues { get; set; }
        public float FrameTime { get; set; } = 1f / 64f;
        public bool ButtonJump { get; set; }
        public bool ButtonCrouch { get; set; }
        public bool ButtonUse => false;
        public bool ButtonAttack1 { get; set; }
        public bool ButtonAttack2 { get; set; }
        public bool Predicted => false;
    }

    /// <summary>
    /// Audit Finding #1: Grounded bot at (-32, 0, 24) with lateral velocity v=(0, 180, 0) beside open void
    /// must NOT jump on climb recovery — trajectory projection (v and v+wish) plus obs[588]/ballistic guard
    /// strictly veto the recovery jump and keep the bot grounded.
    /// </summary>
    [Fact]
    public void W22F3a_ClimbRecovery_LateralVelocityIntoVoid_StrictlyVetoesJumpAndKeepsBotGrounded()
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
            Cvars.Set("bot_neural_ramp_jump_guard", "1");

            NavField field = NavFieldBaker.Bake(col, "w22_audit_f1", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(192f, 0f, 72f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22_f1").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Health = 100f;
            bot.Origin = new Vector3(-32f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(0f, 180f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            Assert.True(route.TryFindUpcomingSingleCellClimbEdge(bot.Origin, 6, out _, out _, out _));

            PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
            var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
            loco.Reset(bot, gw.Time);

            var intent = new MoveIntent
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
                StagnantDecisions = 40,
                NoProgressDecisions = 120,
            };

            const float dt = 1f / 16f;
            const float tickDt = 1f / 64f;
            float now = gw.Time + 1f;

            // Even with StagnantDecisions >= 32 and a climb edge 1 cell ahead, lateral v=(0,180,0) toward +Y void MUST veto recovery jump!
            loco.PendingExternalAction = new NeuralAction { MoveForward = 0f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            MovementInput miNoJump = loco.Think(bot, in intent, field, features, Vector3.Zero, now, dt, 360f, traceFan: false, tickDt: tickDt);
            Assert.False(loco.LastClimbRecoveryActive, "climb recovery MUST be vetoed when lateral velocity drifts into void");
            Assert.False(miNoJump.ButtonJump, "jump MUST stay false on lateral-void climb recovery veto");

            // Even if policy itself commands Jump=true while moving laterally toward void, ballistic guard MUST also cancel it!
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };
            MovementInput miPolicyJump = loco.Think(bot, in intent, field, features, Vector3.Zero, now + dt, dt, 360f, traceFan: false, tickDt: tickDt);
            Assert.False(loco.LastClimbRecoveryActive);
            Assert.False(miPolicyJump.ButtonJump, "unsafe lateral jump MUST be cancelled even beside an imminent climb edge");
            Assert.True(loco.LastUnsafeHopCancelled);

            // Simulate actual physics ticks from (-32, 0, 24) with v=(0, 180, 0):
            // While lateral momentum threatens the +Y void edge, recovery MUST NOT jump (bot stays grounded
            // and brakes safely on the floor instead of launching into void).
            var phys = new PlayerPhysics();
            var stepInput = new TestMoveInput();
            bot.Origin = new Vector3(-32f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(0f, 180f, 0f);
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);
            loco.Reset(bot, now + 2f * dt);
            loco.PendingExternalAction = new NeuralAction { MoveForward = 0f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };

            float simNow = now + 2f * dt;
            for (int dec = 0; dec < 16; dec++)
            {
                float vyBefore = bot.Velocity.Y;
                MovementInput cmd = loco.Think(bot, in intent, field, features, bot.ViewAngles, simNow, dt, 360f, traceFan: false, tickDt: tickDt);
                if (dec == 0 || vyBefore >= 120f)
                {
                    Assert.False(cmd.ButtonJump, $"decision {dec} (vy={vyBefore:F1}): jump MUST remain false while lateral velocity carries toward void");
                    Assert.False(loco.LastClimbRecoveryActive, $"decision {dec} (vy={vyBefore:F1}): climb recovery MUST stay vetoed");
                }
                for (int t = 0; t < 4; t++)
                {
                    if (t > 0)
                        loco.AdvanceRepeatTick(bot, field, tickDt, simNow + t * tickDt, 360f, preserveMaskedMove: false, ref cmd, features);
                    if (dec == 0)
                        Assert.False(cmd.ButtonJump, $"decision 0 tick {t}: repeat tick MUST NOT issue jump");
                    stepInput.ViewAngles = cmd.ViewAngles;
                    stepInput.MoveValues = cmd.MoveValues;
                    stepInput.FrameTime = tickDt;
                    stepInput.ButtonJump = cmd.ButtonJump;
                    phys.Move(bot, stepInput);
                    if (dec == 0)
                        Assert.True(bot.OnGround, $"decision 0 tick {t}: bot MUST stay grounded (origin={bot.Origin}, vel={bot.Velocity})");
                    Assert.True(bot.Origin.Z >= 20f, $"bot fell into void (dec={dec}, t={t}, origin={bot.Origin})");
                    Assert.True(MathF.Abs(bot.Origin.Y) < 120f, $"bot drifted off lateral void edge (dec={dec}, t={t}, origin={bot.Origin})");
                }
                simNow += dt;
            }

            // Zero hot-path allocations across 200 warmed cycles!
            bot.Origin = new Vector3(-32f, 0f, 24f);
            bot.Velocity = new Vector3(0f, 180f, 0f);
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            loco.PendingExternalAction = new NeuralAction { MoveForward = 0f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            for (int w = 0; w < 16; w++)
                _ = loco.Think(bot, in intent, field, features, Vector3.Zero, simNow + w * dt, dt, 360f, traceFan: false, tickDt: tickDt);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int k = 0; k < 200; k++)
            {
                MovementInput mi = loco.Think(bot, in intent, field, features, Vector3.Zero, simNow + (20 + k) * dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(mi.ButtonJump);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
            _out.WriteLine($"Audit Finding #1 verified: lateral v=(0,180,0) at (-32,0,24) stays grounded at {bot.Origin}, jump=false, 0 B allocs");
        }
        finally
        {
            ResetWave22Cvars();
            gw.Shutdown();
        }
    }

    /// <summary>
    /// Audit Finding #2: Flat floor with step [112, 208] ahead while bot moves perpendicularly at v=(0, 180, 0)
    /// must NOT receive an unconditional transit/climb exemption — only imminent (<= 2 hops, <= 80 qu) AND
    /// velocity-aligned climbs (dot >= 0.5) may exempt the ballistic guard.
    /// </summary>
    [Fact]
    public void W22F3b_DistantOrPerpendicularStep_DoesNotExemptUnsafeLateralJump()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-192f, -128f, -32f), new Vector3(208f, 128f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(112f, -128f, 0f), new Vector3(208f, 128f, 48f), SuperContents.Solid));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-64f, 0f, 24f)),
        });
        gw.Boot("dm");
        ResetWave22Cvars();
        try
        {
            Cvars.Set("bot_neural", "1");
            Cvars.Set("bot_neural_pro_strafe", "1");
            Cvars.Set("bot_neural_traversal_gaze", "1");
            Cvars.Set("bot_neural_ramp_jump_guard", "1");

            NavField field = NavFieldBaker.Bake(col, "w22_audit_f2", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(176f, 0f, 72f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22_f2").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Health = 100f;
            bot.Origin = new Vector3(0f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(0f, 180f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            // Step [112, 208] IS within 8 hops / 256 qu, yet NOT imminent (<= 2 hops / <= 80 qu)!
            Assert.True(route.InspectImmediateRouteEdges(bot.Origin, maxHops: 8, maxHorizontalDist: 256f,
                out bool hasStepUp, out _, out _, out bool hasImminentStepUp, out _));
            Assert.True(hasStepUp, "step [112,208] must be visible within 8 hops / 256 qu");
            Assert.False(hasImminentStepUp, "step [112,208] > 80 qu / > 2 hops away MUST NOT be classified as imminent");

            PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
            var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
            loco.Reset(bot, gw.Time);
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };

            var intent = new MoveIntent
            {
                GoalPos = new Vector3(176f, 0f, 72f),
                OriginalGoalPos = new Vector3(176f, 0f, 72f),
                HasOriginalGoalPos = true,
                CorridorA = new Vector3(176f, 0f, 72f),
                CorridorB = new Vector3(176f, 0f, 72f),
                Route = route,
                Urgency = 1f,
                WeaponMovementAllowed = false,
                HullMins = bot.Mins,
                HullMaxs = bot.Maxs,
            };

            const float dt = 1f / 16f;
            const float tickDt = 1f / 64f;
            float now = gw.Time + 1f;

            // 1. Distant step [112,208] + perpendicular velocity v=(0,180,0) -> NO transit exemption, unsafe lateral jump CANCELLED!
            MovementInput distantPerp = loco.Think(bot, in intent, field, features, Vector3.Zero, now, dt, 360f, traceFan: false, tickDt: tickDt);
            Assert.False(loco.Traversal.RouteRequiresJumpOrTransit, "step-up climb MUST NOT set unconditional RouteRequiresJumpOrTransit");
            Assert.False(loco.Traversal.RouteRequiresImminentClimb, "step [112,208] > 80 qu away MUST NOT set RouteRequiresImminentClimb");
            Assert.True(loco.LastUnsafeHopCancelled, "ballistic guard MUST cancel unsafe lateral jump");
            Assert.False(distantPerp.ButtonJump);

            // Simulate actual physics ticks from (0,0,24) v=(0,180,0) with Jump=true:
            // Ballistic guard keeps cancelling the unsafe lateral jump while vy threatens +Y void,
            // keeping the bot grounded safely on the floor (never launching off into void).
            var phys = new PlayerPhysics();
            var stepInput = new TestMoveInput();
            bot.Origin = new Vector3(0f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(0f, 180f, 0f);
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);
            loco.Reset(bot, now + dt);
            loco.PendingExternalAction = new NeuralAction { MoveForward = 0f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };
            float simNow = now + dt;
            for (int t = 0; t < 32; t++)
            {
                float vyBefore = bot.Velocity.Y;
                MovementInput cmd = (t % 4 == 0)
                    ? loco.Think(bot, in intent, field, features, bot.ViewAngles, simNow, dt, 360f, traceFan: false, tickDt: tickDt)
                    : distantPerp;
                if (t % 4 != 0)
                    loco.AdvanceRepeatTick(bot, field, tickDt, simNow, 360f, preserveMaskedMove: false, ref cmd, features);
                distantPerp = cmd;
                if (t < 8 || vyBefore >= 120f)
                    Assert.False(cmd.ButtonJump, $"tick {t} (vy={vyBefore:F1}): unsafe lateral jump must stay cancelled");
                stepInput.ViewAngles = cmd.ViewAngles;
                stepInput.MoveValues = cmd.MoveValues;
                stepInput.FrameTime = tickDt;
                stepInput.ButtonJump = cmd.ButtonJump;
                phys.Move(bot, stepInput);
                if (t < 8)
                    Assert.True(bot.OnGround, $"tick {t}: bot must remain grounded while lateral drift is arrested (origin={bot.Origin})");
                Assert.True(bot.Origin.Z >= 20f, $"bot fell into void (tick={t}, origin={bot.Origin})");
                Assert.True(MathF.Abs(bot.Origin.Y) < 120f, $"bot drifted off lateral void edge (tick={t}, origin={bot.Origin})");
                simNow += tickDt;
            }

            // 2. Right in front of step (X = 96, 1 hop / <= 80 qu) with PERPENDICULAR velocity v=(0, 180, 0):
            //    climb IS imminent, YET velocity is perpendicular (dot=0 < 0.5) -> ballistic guard STILL cancels!
            bot.Origin = new Vector3(96f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(0f, 180f, 0f);
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);
            loco.Reset(bot, simNow);
            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };

            MovementInput imminentPerp = loco.Think(bot, in intent, field, features, Vector3.Zero, simNow, dt, 360f, traceFan: false, tickDt: tickDt);
            Assert.False(loco.Traversal.RouteRequiresJumpOrTransit);
            Assert.True(loco.Traversal.RouteRequiresImminentClimb, "1-hop climb within 80 qu must set RouteRequiresImminentClimb");
            Assert.True(loco.LastUnsafeHopCancelled, "perpendicular lateral jump beside imminent climb MUST STILL be cancelled");
            Assert.False(imminentPerp.ButtonJump);

            // 3. Same imminent climb (X = 96) with ALIGNED velocity v=(140, 0, 0) (dot=1.0 >= 0.5):
            //    aligned imminent climb jump IS preserved!
            bot.Velocity = new Vector3(140f, 0f, 0f);
            MovementInput imminentAligned = loco.Think(bot, in intent, field, features, Vector3.Zero, simNow + dt, dt, 360f, traceFan: false, tickDt: tickDt);
            Assert.True(loco.Traversal.RouteRequiresImminentClimb);
            Assert.False(loco.LastUnsafeHopCancelled, "aligned imminent climb jump MUST be preserved");
            Assert.True(imminentAligned.ButtonJump);

            _out.WriteLine("Audit Finding #2 verified: distant step & perpendicular imminent climb cancel lateral void jump; aligned imminent climb preserved");
        }
        finally
        {
            ResetWave22Cvars();
            gw.Shutdown();
        }
    }

    /// <summary>
    /// Audit Finding #3: Unified MovementWeapon optional-hop veto MUST honor required gap jumps and pad/transit
    /// ribbons at ALL speeds (including > 560 qu/s, e.g. 561 qu/s) rather than bypassing required checks above 560 qu/s.
    /// </summary>
    [Fact]
    public void W22F3b_MovementWeaponVeto_Above560Speed_PreservesGapJumpAndPadRibbon()
    {
        // (a) 128-unit gap at 561 qu/s: gap=True, ValidatedWeaponGapActive=False, obs[588]=-1 -> jump MUST be preserved!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-384f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(128f, -128f, -32f), new Vector3(288f, 128f, 0f), SuperContents.Solid));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-192f, 0f, 24f)),
            });
            gw.Boot("dm");
            ResetWave22Cvars();
            try
            {
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_mw_hop_veto_speed", "320");

                NavField field = NavFieldBaker.Bake(col, "w22_audit_f3_gap", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(224f, 0f, 24f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22_f3_gap").Player;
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
                // Place at (-32, 0, 24) with v=(561, 0, 0) -> straight ballistic jump overshoots [128, 288] so obs[588] == -1!
                bot.Origin = new Vector3(-32f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(561f, 0f, 0f);
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                float now = gw.Time + 1f;
                const float dt = 1f / 16f;
                const float tickDt = 1f / 64f;
                loco.Reset(bot, now);
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };

                var gapIntent = new MoveIntent
                {
                    GoalPos = new Vector3(224f, 0f, 24f),
                    OriginalGoalPos = new Vector3(224f, 0f, 24f),
                    HasOriginalGoalPos = true,
                    CorridorA = new Vector3(224f, 0f, 24f),
                    CorridorB = new Vector3(224f, 0f, 24f),
                    Route = route,
                    Urgency = 1f,
                    WeaponMovementAllowed = true,
                    WeaponCommitActive = true,
                    WeaponFireReady = true,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                };

                MovementInput mi = loco.Think(bot, in gapIntent, field, features, Vector3.Zero, now, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.Equal(TraversalOwnerMode.MovementWeapon, loco.Traversal.OwnerMode);
                Assert.False(loco.Traversal.ValidatedWeaponGapActive);
                Assert.True(loco.Traversal.RouteRequiresGapJump, "128-unit gap must set RouteRequiresGapJump");
                Assert.True(loco.LastObservation[NeuralObservation.OffLanding + 12] <= -0.5f,
                    $"expected unsafe obs[588] <= -0.5 at 561 qu/s, got {loco.LastObservation[NeuralObservation.OffLanding + 12]}");
                Assert.True(mi.ButtonJump, "561 qu/s MovementWeapon gap jump MUST be preserved (jump=True)");
                Assert.False(loco.LastUnsafeHopCancelled);

                loco.AdvanceRepeatTick(bot, field, tickDt, now + tickDt, 360f, preserveMaskedMove: false, ref mi, features);
                Assert.True(mi.ButtonJump, "561 qu/s MovementWeapon gap jump MUST stay preserved on repeat tick");
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }

        // (b) Pad ribbon at 561 qu/s (PrecomputedRibbonExtra cat0 = 0.75 JumpPad) -> jump MUST be preserved,
        //     while identical flat edge WITHOUT pad/gap ribbon at 561 qu/s MUST still cancel!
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

                NavField field = NavFieldBaker.Bake(col, "w22_audit_f3_pad", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(96f, 0f, 24f));

                Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w22_f3_pad").Player;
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
                bot.Origin = new Vector3(48f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(561f, 0f, 0f);
                bot.Angles = Vector3.Zero;
                bot.ViewAngles = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
                var loco = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = false };
                float now = gw.Time + 1f;
                const float dt = 1f / 16f;
                const float tickDt = 1f / 64f;
                loco.Reset(bot, now);
                loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };

                float[] padRibbonExtra = new float[NeuralObservation.RibbonExtraFloats];
                padRibbonExtra[0] = 1f;
                padRibbonExtra[2] = 0.75f; // JumpPad
                padRibbonExtra[3] = 1f;

                var padIntent = new MoveIntent
                {
                    GoalPos = new Vector3(96f, 0f, 24f),
                    OriginalGoalPos = new Vector3(96f, 0f, 24f),
                    HasOriginalGoalPos = true,
                    CorridorA = new Vector3(96f, 0f, 24f),
                    CorridorB = new Vector3(96f, 0f, 24f),
                    Route = route,
                    PrecomputedRibbonExtra = padRibbonExtra,
                    Urgency = 1f,
                    WeaponMovementAllowed = true,
                    WeaponCommitActive = true,
                    WeaponFireReady = true,
                    HullMins = bot.Mins,
                    HullMaxs = bot.Maxs,
                };

                MovementInput padRes = loco.Think(bot, in padIntent, field, features, Vector3.Zero, now, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.Equal(TraversalOwnerMode.MovementWeapon, loco.Traversal.OwnerMode);
                Assert.True(loco.Traversal.RouteRequiresJumpOrTransit, "pad ribbon must set RouteRequiresJumpOrTransit");
                Assert.True(loco.LastObservation[NeuralObservation.OffLanding + 12] <= -0.5f);
                Assert.True(padRes.ButtonJump, "561 qu/s MovementWeapon pad-ribbon jump MUST be preserved");
                Assert.False(loco.LastUnsafeHopCancelled);
                loco.AdvanceRepeatTick(bot, field, tickDt, now + tickDt, 360f, preserveMaskedMove: false, ref padRes, features);
                Assert.True(padRes.ButtonJump);

                // Ordinary flat edge (no pad ribbon) at 561 qu/s -> MUST STILL be vetoed!
                padIntent.PrecomputedRibbonExtra = null;
                MovementInput flatRes = loco.Think(bot, in padIntent, field, features, Vector3.Zero, now + dt, dt, 360f, traceFan: false, tickDt: tickDt);
                Assert.False(flatRes.ButtonJump, "561 qu/s ordinary flat-edge unsafe MovementWeapon hop MUST still be vetoed");
                Assert.True(loco.LastUnsafeHopCancelled);
            }
            finally
            {
                ResetWave22Cvars();
                gw.Shutdown();
            }
        }
        _out.WriteLine("Audit Finding #3 verified: 561 qu/s MovementWeapon preserves 128-gap & pad-ribbon jumps while vetoing ordinary cliff hops");
    }

    /// <summary>
    /// Audit Finding #5: Prescan MUST validate GeometryHash (rejecting stale cache files without baking or writing
    /// to disk), cache lock acquisition MUST be bounded (<= 5 attempts), and cross-map hazard redraws MUST NOT
    /// consume a non-matching map's guaranteed minimum slot in the ordinary deck.
    /// </summary>
    [Fact]
    public void W22F5_PrescanRejectsStaleGeometryHash_BoundedLockRetry_And_CrossMapRedrawPreservesDeckQuota()
    {
        string tmpCache = Path.Combine(Path.GetTempPath(), $"va_w22_f5_audit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpCache);
        try
        {
            // 1. Bounded cache lock retry (<= 5 attempts): holding an exclusive lock MUST return false promptly.
            string lockPath = Path.Combine(tmpCache, "locked_test.navfield.lock");
            using (var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool acquired = MapCourseSource.TryAcquireCacheLease(lockPath, out FileStream? lease, maxAttempts: 5, retryDelayMs: 5);
                sw.Stop();
                Assert.False(acquired);
                Assert.Null(lease);
                Assert.True(sw.ElapsedMilliseconds < 2000, $"bounded lock retry must fail promptly, took {sw.ElapsedMilliseconds} ms");
            }
            // After lock release, acquisition succeeds cleanly.
            Assert.True(MapCourseSource.TryAcquireCacheLease(lockPath, out FileStream? okLease, maxAttempts: 5, retryDelayMs: 5));
            Assert.NotNull(okLease);
            okLease!.Dispose();

            if (!Directory.Exists(TestPaths.Data))
                return;

            MapCourseSource src;
            try
            {
                src = new MapCourseSource(TestPaths.Data, mapList: "", allowHeldOutForEvalOnly: false, maxResidentMaps: 6)
                {
                    CacheDir = tmpCache,
                };
            }
            catch (InvalidOperationException)
            {
                return; // no installed BSPs in this test environment
            }

            if (src.Pool.Count < 2)
                return;

            // 2. Stale GeometryHash rejection during prescan (zero disk writes, zero stale profile pollution):
            //    Write a synthetic void-heavy NavField under map0's filename with a bogus GeometryHash.
            string map0 = src.Pool[0];
            var bogusVoidWorld = new CollisionWorld();
            bogusVoidWorld.AddBrush(Brush.FromBox(new Vector3(-128f, -32f, -32f), new Vector3(128f, 32f, 0f), SuperContents.Solid));
            bogusVoidWorld.BuildGrid();
            NavField bogusField = NavFieldBaker.Bake(bogusVoidWorld, map0, geometryHash: 0xDEADBEEFCAFEBABEUL);
            string stalePath = Path.Combine(tmpCache, map0 + ".navfield");
            using (FileStream fs = File.Create(stalePath))
                NavFieldIo.Write(fs, bogusField);

            src.Only = new[] { map0 };
            src.HazardCurriculumEnabled = true;
            var prescanRng = new Random(22055);
            _ = src.PickScheduledMap(prescanRng);
            IReadOnlyList<string> voidEligible = src.GetEligibleMapsForCategory(MapCourseSource.HazardRouteCategory.VoidRim, prescanRng);

            Assert.Null(src.TryGetGeometryProfile(map0));
            Assert.Equal(1.0f, src.GetMapTrainingWeight(map0), precision: 5);
            Assert.DoesNotContain(map0, voidEligible, StringComparer.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(tmpCache, map0 + ".navfield.lock")),
                "prescan MUST NOT create bake locks or write to disk");

            File.Delete(stalePath);

            // 3. Cross-map redraw preserves ordinary deck's guaranteed per-map minimum quota:
            //    Discover one map without VoidRim (or LiquidRim) and one map with it dynamically from the training pool.
            var quotaSrc = new MapCourseSource(TestPaths.Data, mapList: "", allowHeldOutForEvalOnly: false, maxResidentMaps: 6)
            {
                CacheDir = tmpCache,
            };
            string? nonHazardMap = null;
            string? hazardMap = null;
            MapCourseSource.HazardRouteCategory chosenCat = MapCourseSource.HazardRouteCategory.LiquidRim;

            int scanLimit = Math.Min(quotaSrc.Pool.Count, 12);
            var preparedList = new List<MapCourseSource.PreparedMap>();
            for (int i = 0; i < scanLimit; i++)
            {
                MapCourseSource.PreparedMap? pm = quotaSrc.Prepare(quotaSrc.Pool[i]);
                if (pm is not null)
                    preparedList.Add(pm);
            }

            foreach (var cat in new[] { MapCourseSource.HazardRouteCategory.LiquidRim, MapCourseSource.HazardRouteCategory.VoidRim })
            {
                string? noCat = null;
                string? yesCat = null;
                foreach (var pm in preparedList)
                {
                    if (quotaSrc.MapSupportsCategory(pm, cat))
                        yesCat ??= pm.Name;
                    else
                        noCat ??= pm.Name;
                }
                if (noCat is not null && yesCat is not null)
                {
                    nonHazardMap = noCat;
                    hazardMap = yesCat;
                    chosenCat = cat;
                    break;
                }
            }

            if (nonHazardMap is not null && hazardMap is not null)
            {
                quotaSrc.Only = new[] { nonHazardMap, hazardMap };
                quotaSrc.HazardCurriculumEnabled = true;

                // Find a seed where the first scheduled slot in the ordinary deck is nonHazardMap.
                Random? seededRng = null;
                for (int s = 22100; s < 22200; s++)
                {
                    quotaSrc.HazardCurriculumEnabled = false;
                    quotaSrc.HazardCurriculumEnabled = true;
                    var probeRng = new Random(s);
                    string? first = quotaSrc.PickScheduledMap(probeRng);
                    if (string.Equals(first, nonHazardMap, StringComparison.OrdinalIgnoreCase))
                    {
                        quotaSrc.HazardCurriculumEnabled = false;
                        quotaSrc.HazardCurriculumEnabled = true;
                        seededRng = new Random(s);
                        break;
                    }
                }
                Assert.NotNull(seededRng);
                quotaSrc.ResetHazardCurriculumStats();

                // Issue 3 hazard-category draws while nonHazardMap sits at the head of the ordinary deck:
                // cross-map redraws MUST serve hazardMap WITHOUT consuming nonHazardMap's ordinary deck slot!
                for (int r = 0; r < 3; r++)
                {
                    var hazDraw = quotaSrc.NextHazardCurriculumEpisode(seededRng!, chosenCat);
                    Assert.NotNull(hazDraw);
                    if (hazDraw.Value.RealizedCategory == chosenCat)
                        Assert.Equal(hazardMap, hazDraw.Value.Map.Name, StringComparer.OrdinalIgnoreCase);
                }
                Assert.True(quotaSrc.GetHazardCurriculumStats().CrossMapRedraws >= 1,
                    "cross-map redraw counter must record redraw off nonHazardMap");

                // The VERY NEXT ordinary draw MUST still serve nonHazardMap (its guaranteed slot was NOT stolen)!
                var ordDraw = quotaSrc.NextHazardCurriculumEpisode(seededRng!, MapCourseSource.HazardRouteCategory.Ordinary);
                Assert.NotNull(ordDraw);
                Assert.Equal(nonHazardMap, ordDraw.Value.Map.Name, StringComparer.OrdinalIgnoreCase);
                _out.WriteLine($"Audit Finding #5 verified: stale hash rejected, bounded lock retry, cross-map redraw ({chosenCat}) preserved {nonHazardMap}'s ordinary deck slot");
            }
        }
        finally
        {
            if (Directory.Exists(tmpCache))
                Directory.Delete(tmpCache, recursive: true);
        }
    }

    /// <summary>
    /// Audit Finding #6: On fresh Stage 11 WaypointCircuits resets (seed 22011 and subsequent resets),
    /// recorded realized hazard exposure counters in <see cref="MapCourseSource.GetHazardCurriculumStats"/>
    /// MUST match <see cref="TrainingEnv.AgentRouteGeometryFlags"/> and <see cref="TrainingEnv.AgentHazardCategory"/>
    /// 100% identically (recording the final multi-leg S11 circuit rather than only the provisional single leg).
    /// </summary>
    [Fact]
    public void W22F1_Stage11FreshReset_RecordedExposureMatchesAgentRouteGeometryFlags()
    {
        if (!Directory.Exists(TestPaths.Data) || TestPaths.Maps == TestPaths.MapContent.None)
            return;

        ResetWave22Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = "1";
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.WaypointCircuits,
                Seed = 22011,
                BenchMode = false,
                TraceFan = false,
                DataRoot = TestPaths.Data,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            try
            {
                long expOrd = 0, expLong = 0, expVoidCat = 0, expLiqCat = 0, expClimbCat = 0;
                long expVoidFlags = 0, expLiqFlags = 0, expClimbFlags = 0;

                for (int ep = 0; ep < 5; ep++)
                {
                    env.Reset(obs);
                    Assert.True(env.HazardCurriculumActive);
                    Assert.NotNull(env.MapSource);

                    MapCourseSource.RouteGeometryFlags flags = env.AgentRouteGeometryFlags(0);
                    MapCourseSource.HazardRouteCategory cat = env.AgentHazardCategory(0);

                    switch (cat)
                    {
                        case MapCourseSource.HazardRouteCategory.Ordinary: expOrd++; break;
                        case MapCourseSource.HazardRouteCategory.Long: expLong++; break;
                        case MapCourseSource.HazardRouteCategory.VoidRim: expVoidCat++; break;
                        case MapCourseSource.HazardRouteCategory.LiquidRim: expLiqCat++; break;
                        case MapCourseSource.HazardRouteCategory.ConstrainedClimb: expClimbCat++; break;
                    }
                    if ((flags & MapCourseSource.RouteGeometryFlags.VoidRim) != 0) expVoidFlags++;
                    if ((flags & MapCourseSource.RouteGeometryFlags.LiquidRim) != 0) expLiqFlags++;
                    if ((flags & MapCourseSource.RouteGeometryFlags.ConstrainedClimb) != 0) expClimbFlags++;

                    MapCourseSource.HazardCurriculumStats stats = env.MapSource!.GetHazardCurriculumStats();
                    long totalRequested = stats.RequestedOrdinary + stats.RequestedLong + stats.RequestedVoidRim
                        + stats.RequestedLiquidRim + stats.RequestedConstrainedClimb;
                    long totalRealized = stats.RealizedOrdinary + stats.RealizedLong + stats.RealizedVoidRim
                        + stats.RealizedLiquidRim + stats.RealizedConstrainedClimb;

                    Assert.Equal(ep + 1, totalRequested);
                    Assert.Equal(ep + 1, totalRealized);
                    Assert.Equal(expOrd, stats.RealizedOrdinary);
                    Assert.Equal(expLong, stats.RealizedLong);
                    Assert.Equal(expVoidCat, stats.RealizedVoidRim);
                    Assert.Equal(expLiqCat, stats.RealizedLiquidRim);
                    Assert.Equal(expClimbCat, stats.RealizedConstrainedClimb);
                    Assert.Equal(expVoidFlags, stats.TotalExposureVoidRim);
                    Assert.Equal(expLiqFlags, stats.TotalExposureLiquidRim);
                    Assert.Equal(expClimbFlags, stats.TotalExposureConstrainedClimb);
                }

                _out.WriteLine($"Audit Finding #6 verified across 5 S11 resets (seed 22011): voidExp={expVoidFlags}, liqExp={expLiqFlags}, climbExp={expClimbFlags}");
            }
            finally
            {
                env.Shutdown();
            }
        }
        finally
        {
            ResetWave22Cvars();
        }
    }

    // =============================================================================================
    // Launch-Readiness Fixes (#2, #3, #4): Stage 12 Hazard Exclusion, Failure-Replay W22 Wiring,
    // and Defense-in-Depth BenchMode/Eval Cvar Reset
    // =============================================================================================

    [Fact]
    public void W22F1_Stage12ArrivalHold_StrictlyExcludesHazardCurriculum_AndZeroMapOversampling()
    {
        ResetWave22Cvars();
        try
        {
            TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = "1";
            PolicyNetwork dummyEval = PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size);

            // (a) Stage 12 (ArrivalHold) and all non-supported / generated stages MUST report HazardCurriculumActive == false.
            foreach (CourseGenerator.Stage excludedStage in new[]
                     {
                         CourseGenerator.Stage.Flat,
                         CourseGenerator.Stage.Corridor,
                         CourseGenerator.Stage.Terrain,
                         CourseGenerator.Stage.Furniture,
                         CourseGenerator.Stage.WeaponGaps,
                         CourseGenerator.Stage.Transits,
                         CourseGenerator.Stage.TrickJumps,
                         CourseGenerator.Stage.ArrivalHold,
                         CourseGenerator.Stage.PathfindingGauntlet,
                         CourseGenerator.Stage.ObjectiveChoice,
                     })
            {
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = excludedStage,
                    Seed = 22401,
                    BenchMode = false,
                    TraceFan = false,
                });
                Assert.False(env.HazardCurriculumActive,
                    $"HazardCurriculumActive MUST be false on stage {excludedStage} even with bot_neural_hazard_curriculum=1");
            }

            // Supported real-map non-S12 stages report true ONLY in live training (never BenchMode or eval).
            foreach (CourseGenerator.Stage supportedStage in new[]
                     {
                         CourseGenerator.Stage.RealMaps,
                         CourseGenerator.Stage.CombatTraversal,
                         CourseGenerator.Stage.RealCtf,
                         CourseGenerator.Stage.WaypointCircuits,
                         CourseGenerator.Stage.FastCaptureAndCamera,
                     })
            {
                var trainEnv = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = supportedStage,
                    Seed = 22402,
                    BenchMode = false,
                    TraceFan = false,
                });
                Assert.True(trainEnv.HazardCurriculumActive,
                    $"HazardCurriculumActive MUST be true in live training on {supportedStage}");
                trainEnv.SetEvalPolicy(dummyEval);
                Assert.False(trainEnv.HazardCurriculumActive,
                    $"HazardCurriculumActive MUST be false with eval policy on {supportedStage}");

                var benchEnv = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = supportedStage,
                    Seed = 22402,
                    BenchMode = true,
                    TraceFan = false,
                });
                Assert.False(benchEnv.HazardCurriculumActive,
                    $"HazardCurriculumActive MUST be false in BenchMode on {supportedStage}");
            }

            if (!Directory.Exists(TestPaths.Data) || TestPaths.Maps == TestPaths.MapContent.None)
                return;

            var obs = new float[TrainingEnv.ObservationSize];

            // (b) Stage 12 standard real-map reset: _mapSource.HazardCurriculumEnabled == false and ZERO W22-F5 oversampling.
            var s12Env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 22403,
                BenchMode = false,
                TraceFan = false,
                DataRoot = TestPaths.Data,
            });
            try
            {
                s12Env.Reset(obs);
                Assert.False(s12Env.HazardCurriculumActive);
                Assert.NotNull(s12Env.MapSource);
                Assert.False(s12Env.MapSource!.HazardCurriculumEnabled,
                    "Stage 12 ArrivalHold MUST ALWAYS have _mapSource.HazardCurriculumEnabled == false");

                // Verify exact uniform 1-per-cycle deck (zero W22-F5 oversampling) even across maps with different geometry weights.
                if (s12Env.MapSource.Pool.Count >= 2)
                {
                    string[] twoMaps = { s12Env.MapSource.Pool[0], s12Env.MapSource.Pool[1] };
                    s12Env.MapSource.Only = twoMaps;
                    var deckRng = new Random(22404);
                    for (int cycle = 0; cycle < 5; cycle++)
                    {
                        string? first = s12Env.MapSource.PickScheduledMap(deckRng);
                        string? second = s12Env.MapSource.PickScheduledMap(deckRng);
                        Assert.NotNull(first);
                        Assert.NotNull(second);
                        Assert.NotEqual(first, second, StringComparer.OrdinalIgnoreCase);
                    }
                }

                MapCourseSource.HazardCurriculumStats s12Stats = s12Env.MapSource.GetHazardCurriculumStats();
                Assert.Equal(0, s12Stats.RequestedOrdinary + s12Stats.RequestedLong + s12Stats.RequestedVoidRim
                    + s12Stats.RequestedLiquidRim + s12Stats.RequestedConstrainedClimb);
            }
            finally
            {
                s12Env.Shutdown();
            }

            // (c) Transitioning the same env from S6 (HazardCurriculumEnabled=true) -> S12 resets HazardCurriculumEnabled=false
            //     on BOTH standard real-map reset AND failure-replay reset paths.
            foreach (bool useFailureReplay in new[] { false, true })
            {
                TrainingEnv.ExtraCvars["bot_neural_failure_replay"] = useFailureReplay ? "1" : "0";
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = CourseGenerator.Stage.RealMaps,
                    Seed = 22405,
                    BenchMode = false,
                    TraceFan = false,
                    DataRoot = TestPaths.Data,
                });
                try
                {
                    env.Reset(obs);
                    Assert.True(env.HazardCurriculumActive);
                    Assert.True(env.MapSource!.HazardCurriculumEnabled);

                    env.SetStage(CourseGenerator.Stage.ArrivalHold);
                    env.Reset(obs);
                    Assert.False(env.HazardCurriculumActive);
                    Assert.False(env.MapSource!.HazardCurriculumEnabled,
                        $"Transitioning S6 -> S12 (failureReplay={useFailureReplay}) MUST reset _mapSource.HazardCurriculumEnabled to false");
                }
                finally
                {
                    env.Shutdown();
                }
            }

            _out.WriteLine("Finding #2 verified: Stage 12 strictly excludes HazardCurriculumActive and W22-F5 oversampling on both standard and failure-replay paths");
        }
        finally
        {
            ResetWave22Cvars();
        }
    }

    [Fact]
    public void W22F1_FailureReplayFreshEpisodes_Stage6AndStage11_DeliverVerifiedHazardRoutes_AndBenchEvalUnaffected()
    {
        ResetWave22Cvars();
        try
        {
            var obs = new float[TrainingEnv.ObservationSize];
            PolicyNetwork dummyEval = PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size);

            // (a) Finding #4 defense-in-depth: BenchMode and eval policy MUST force all 5 training cvars to 0 in ApplyTrainingCvars().
            TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_real_map_speed_sup"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_fast_capture_reward"] = "1";

            foreach (bool benchMode in new[] { true, false })
            {
                var guardEnv = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = CourseGenerator.Stage.RealMaps,
                    Seed = 22501,
                    BenchMode = benchMode,
                    TraceFan = false,
                    DataRoot = Directory.Exists(TestPaths.Data) && TestPaths.Maps != TestPaths.MapContent.None ? TestPaths.Data : "",
                });
                if (!benchMode)
                    guardEnv.SetEvalPolicy(dummyEval);
                try
                {
                    guardEnv.Reset(obs);
                    Assert.False(guardEnv.HazardCurriculumActive);
                    Assert.False(guardEnv.IsSafetyVerifierActive);
                    Assert.False(guardEnv.TrainSupervisionActive);
                    Assert.False(guardEnv.RealMapSpeedSupervision);
                    Assert.False(guardEnv.FastCaptureReward);
                    Assert.Equal(0f, Cvars.Float("bot_neural_train_supervision"));
                    Assert.Equal(0f, Cvars.Float("bot_neural_safety_verifier"));
                    Assert.Equal(0f, Cvars.Float("bot_neural_hazard_curriculum"));
                    Assert.Equal(0f, Cvars.Float("bot_neural_real_map_speed_sup"));
                    Assert.Equal(0f, Cvars.Float("bot_neural_fast_capture_reward"));
                    if (guardEnv.MapSource is not null)
                        Assert.False(guardEnv.MapSource.HazardCurriculumEnabled);
                }
                finally
                {
                    guardEnv.Shutdown();
                }
            }

            if (!Directory.Exists(TestPaths.Data) || TestPaths.Maps == TestPaths.MapContent.None)
                return;

            // (b) Stage 6 (RealMaps) with BOTH bot_neural_failure_replay=1 AND bot_neural_hazard_curriculum=1:
            //     actively delivers non-zero realized VoidRim, LiquidRim, and ConstrainedClimb routes on fresh episodes
            //     AND preserves exact replay snapshot reconstruction.
            ResetWave22Cvars();
            TrainingEnv.ExtraCvars["bot_neural_failure_replay"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = "1";

            var s6Env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 22506,
                BenchMode = false,
                TraceFan = false,
                DataRoot = TestPaths.Data,
            });
            try
            {
                ReplayScenario? capturedS6Hazard = null;
                int s6Episodes = 0;
                MapCourseSource.HazardCurriculumStats s6Stats = default;
                for (int ep = 0; ep < 120; ep++)
                {
                    s6Env.Reset(obs);
                    s6Episodes++;
                    Assert.True(s6Env.HazardCurriculumActive);
                    Assert.True(s6Env.MapSource!.HazardCurriculumEnabled);
                    if (capturedS6Hazard is null
                        && s6Env.AgentHazardCategory(0) is MapCourseSource.HazardRouteCategory.VoidRim
                            or MapCourseSource.HazardRouteCategory.LiquidRim
                            or MapCourseSource.HazardRouteCategory.ConstrainedClimb)
                    {
                        capturedS6Hazard = s6Env.LastCapturedScenario;
                    }
                    s6Stats = s6Env.MapSource.GetHazardCurriculumStats();
                    if (s6Episodes >= 20
                        && s6Stats.RealizedVoidRim > 0
                        && s6Stats.RealizedLiquidRim > 0
                        && s6Stats.RealizedConstrainedClimb > 0
                        && capturedS6Hazard is not null)
                    {
                        break;
                    }
                }

                Assert.True(s6Stats.RealizedVoidRim > 0, $"S6 failure-replay + hazard-curriculum must realize VoidRim routes (stats={s6Stats})");
                Assert.True(s6Stats.RealizedLiquidRim > 0, $"S6 failure-replay + hazard-curriculum must realize LiquidRim routes (stats={s6Stats})");
                Assert.True(s6Stats.RealizedConstrainedClimb > 0, $"S6 failure-replay + hazard-curriculum must realize ConstrainedClimb routes (stats={s6Stats})");
                Assert.True(s6Stats.TotalExposureVoidRim > 0);
                Assert.True(s6Stats.TotalExposureLiquidRim > 0);
                Assert.True(s6Stats.TotalExposureConstrainedClimb > 0);
                Assert.NotNull(capturedS6Hazard);

                // Exact snapshot reproduction MUST stay intact with hazard curriculum active.
                var replayObs = new float[TrainingEnv.ObservationSize];
                Assert.True(s6Env.ResetToScenario(capturedS6Hazard!, replayObs, allowEvalManifest: false, out string? s6ReplayErr),
                    $"S6 captured hazard snapshot reconstruction failed: {s6ReplayErr}");
                Assert.Equal(capturedS6Hazard!.OpeningObsSha256, s6Env.LastOpeningObsSha256);

                _out.WriteLine($"Finding #3 S6 verified in {s6Episodes} fresh failure-replay episodes: "
                    + $"realized void={s6Stats.RealizedVoidRim}, liq={s6Stats.RealizedLiquidRim}, climb={s6Stats.RealizedConstrainedClimb}; exact snapshot replay OK");
            }
            finally
            {
                s6Env.Shutdown();
            }

            // (c) Stage 11 (WaypointCircuits) with BOTH bot_neural_failure_replay=1 AND bot_neural_hazard_curriculum=1:
            //     actively delivers non-zero realized VoidRim, LiquidRim, and ConstrainedClimb routes on fresh episodes,
            //     preserves exact replay snapshot reconstruction, AND preserves forced-hard-subtype S11HardCircuit tickets.
            var s11Env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                Stage = CourseGenerator.Stage.WaypointCircuits,
                Seed = 22511,
                BenchMode = false,
                TraceFan = false,
                DataRoot = TestPaths.Data,
            });
            try
            {
                ReplayScenario? capturedS11Hazard = null;
                int s11Episodes = 0;
                MapCourseSource.HazardCurriculumStats s11Stats = default;
                for (int ep = 0; ep < 160; ep++)
                {
                    s11Env.Reset(obs);
                    s11Episodes++;
                    Assert.True(s11Env.HazardCurriculumActive);
                    Assert.True(s11Env.MapSource!.HazardCurriculumEnabled);
                    if (capturedS11Hazard is null
                        && s11Env.AgentHazardCategory(0) is MapCourseSource.HazardRouteCategory.VoidRim
                            or MapCourseSource.HazardRouteCategory.LiquidRim
                            or MapCourseSource.HazardRouteCategory.ConstrainedClimb)
                    {
                        capturedS11Hazard = s11Env.LastCapturedScenario;
                    }
                    s11Stats = s11Env.MapSource.GetHazardCurriculumStats();
                    if (s11Episodes >= 20
                        && s11Stats.RealizedVoidRim > 0
                        && s11Stats.RealizedLiquidRim > 0
                        && s11Stats.RealizedConstrainedClimb > 0
                        && capturedS11Hazard is not null)
                    {
                        break;
                    }
                }

                Assert.True(s11Stats.RealizedVoidRim > 0, $"S11 failure-replay + hazard-curriculum must realize VoidRim circuits (stats={s11Stats})");
                Assert.True(s11Stats.RealizedLiquidRim > 0, $"S11 failure-replay + hazard-curriculum must realize LiquidRim circuits (stats={s11Stats})");
                Assert.True(s11Stats.RealizedConstrainedClimb > 0, $"S11 failure-replay + hazard-curriculum must realize ConstrainedClimb circuits (stats={s11Stats})");
                Assert.True(s11Stats.TotalExposureVoidRim > 0);
                Assert.True(s11Stats.TotalExposureLiquidRim > 0);
                Assert.True(s11Stats.TotalExposureConstrainedClimb > 0);
                Assert.NotNull(capturedS11Hazard);

                var replayObs = new float[TrainingEnv.ObservationSize];
                Assert.True(s11Env.ResetToScenario(capturedS11Hazard!, replayObs, allowEvalManifest: false, out string? s11ReplayErr),
                    $"S11 captured hazard snapshot reconstruction failed: {s11ReplayErr}");
                Assert.Equal(capturedS11Hazard!.OpeningObsSha256, s11Env.LastOpeningObsSha256);

                _out.WriteLine($"Finding #3 S11 verified in {s11Episodes} fresh failure-replay episodes: "
                    + $"realized void={s11Stats.RealizedVoidRim}, liq={s11Stats.RealizedLiquidRim}, climb={s11Stats.RealizedConstrainedClimb}; exact snapshot replay OK");
            }
            finally
            {
                s11Env.Shutdown();
            }

            // Verify forced-hard-subtype S11HardCircuit ticket stays on BuildDifficultCircuit (does NOT get hijacked by W22-F1),
            // while a FreshOrdinary ticket draws via W22-F1 and increments stats.
            string tmpMailboxRoot = Path.Combine(Path.GetTempPath(), $"va_w22_s11_ticket_{Guid.NewGuid():N}");
            try
            {
                var mailbox = new FailureReplayMailbox(tmpMailboxRoot, hostId: 0, runId: "w22-s11-ticket", generation: 1);
                FailureReplayMailbox.PublishTicketAtomic(mailbox.InboxDir, 1, new ReplayTicket(
                    TicketId: "forced-hard-s11",
                    Source: (byte)ReplaySource.FreshHard,
                    RequestedSubtype: (byte)ReplayHardSubtype.S11HardCircuit,
                    Stage: (int)CourseGenerator.Stage.WaypointCircuits,
                    ScenarioKey: null,
                    Scenario: null,
                    ScenarioSeed: 22591,
                    BotSeed: 22592,
                    SpawnSeed: 22593));
                FailureReplayMailbox.PublishTicketAtomic(mailbox.InboxDir, 2, new ReplayTicket(
                    TicketId: "fresh-ord-s11",
                    Source: (byte)ReplaySource.FreshOrdinary,
                    RequestedSubtype: (byte)ReplayHardSubtype.None,
                    Stage: (int)CourseGenerator.Stage.WaypointCircuits,
                    ScenarioKey: null,
                    Scenario: null,
                    ScenarioSeed: 22594,
                    BotSeed: 22595,
                    SpawnSeed: 22596));

                var ticketEnv = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = CourseGenerator.Stage.WaypointCircuits,
                    Seed = 22590,
                    BenchMode = false,
                    TraceFan = false,
                    DataRoot = TestPaths.Data,
                    FailureReplayDir = tmpMailboxRoot,
                    FailureReplayHostId = 0,
                    FailureReplayRunId = "w22-s11-ticket",
                    FailureReplayGeneration = 1,
                });
                try
                {
                    ticketEnv.Reset(obs);
                    Assert.Equal(1, ticketEnv.ReplayTicketsAccepted);
                    Assert.True(ticketEnv.AgentCircuitLegCount(0) >= 3);
                    MapCourseSource.HazardCurriculumStats afterForced = ticketEnv.MapSource!.GetHazardCurriculumStats();
                    long reqAfterForced = afterForced.RequestedOrdinary + afterForced.RequestedLong
                        + afterForced.RequestedVoidRim + afterForced.RequestedLiquidRim + afterForced.RequestedConstrainedClimb;
                    Assert.Equal(0, reqAfterForced);

                    ticketEnv.Reset(obs);
                    Assert.Equal(2, ticketEnv.ReplayTicketsAccepted);
                    Assert.True(ticketEnv.AgentCircuitLegCount(0) >= 3);
                    MapCourseSource.HazardCurriculumStats afterFresh = ticketEnv.MapSource!.GetHazardCurriculumStats();
                    long reqAfterFresh = afterFresh.RequestedOrdinary + afterFresh.RequestedLong
                        + afterFresh.RequestedVoidRim + afterFresh.RequestedLiquidRim + afterFresh.RequestedConstrainedClimb;
                    Assert.Equal(1, reqAfterFresh);
                }
                finally
                {
                    ticketEnv.Shutdown();
                }
            }
            finally
            {
                if (Directory.Exists(tmpMailboxRoot))
                    Directory.Delete(tmpMailboxRoot, recursive: true);
            }

            // (d) BenchMode + eval parity on BOTH Stage 6 and Stage 11: opening obs SHA-256 is 100% invariant
            //     when all 5 training cvars are set to "1" vs "0".
            static string CaptureRealMapBenchHash(CourseGenerator.Stage stage, string val, PolicyNetwork evalNet)
            {
                ResetWave22Cvars();
                TrainingEnv.ExtraCvars["bot_neural_train_supervision"] = val;
                TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = val;
                TrainingEnv.ExtraCvars["bot_neural_hazard_curriculum"] = val;
                TrainingEnv.ExtraCvars["bot_neural_real_map_speed_sup"] = val;
                TrainingEnv.ExtraCvars["bot_neural_fast_capture_reward"] = val;

                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1,
                    Stage = stage,
                    Seed = 22520 + (int)stage,
                    BenchMode = true,
                    TraceFan = false,
                    DataRoot = TestPaths.Data,
                });
                env.SetEvalPolicy(evalNet);
                var buf = new float[TrainingEnv.ObservationSize];
                try
                {
                    env.Reset(buf);
                    Assert.False(env.HazardCurriculumActive);
                    Assert.False(env.MapSource!.HazardCurriculumEnabled);
                    Assert.Equal(0f, Cvars.Float("bot_neural_real_map_speed_sup"));
                    Assert.Equal(0f, Cvars.Float("bot_neural_fast_capture_reward"));
                    return HashFloatsSha256(buf);
                }
                finally
                {
                    env.Shutdown();
                }
            }

            foreach (CourseGenerator.Stage stage in new[] { CourseGenerator.Stage.RealMaps, CourseGenerator.Stage.WaypointCircuits })
            {
                string hashOff = CaptureRealMapBenchHash(stage, "0", dummyEval);
                string hashOn = CaptureRealMapBenchHash(stage, "1", dummyEval);
                Assert.Equal(hashOff, hashOn);
                _out.WriteLine($"BenchMode/eval parity verified on {stage}: {hashOff[..16]} == {hashOn[..16]}");
            }
        }
        finally
        {
            ResetWave22Cvars();
        }
    }
}
