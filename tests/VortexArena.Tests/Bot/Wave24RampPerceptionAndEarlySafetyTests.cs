using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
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
/// Wave 24 Surgical Upgrade Package tests covering:
/// - W24-A: Honest ramp-launch <c>velocity.Z</c> in 608-float landing perception (<see cref="NavField.SampleLandingAndClearance"/>),
///   flat/downhill bit-exact parity, upward ramp-jump <c>obs[588]</c> warning, ramp-crest <c>obs[576]</c> continue launch
///   warning + flat-plateau decay, ceiling-clipped ramp launch bonk, preserved contracts (<see cref="NavFieldIo.Version"/> == 4,
///   608-float fingerprint <c>0xc3e0b62f77802cc3</c>), and 0 B heap allocations.
/// - W24-B: Training-only earlier hazard supervision (<c>bot_neural_safety_early_ticks</c>), bit-exact legacy parity at 0,
///   early cliff/lava/ramp-crest detection at 48 ticks with non-empty <see cref="SafetyVerificationResult.SafeActionMask"/>,
///   100% state-only 0-flip <c>SafeActionMask</c> across all unsafe chosen actions, strict <c>BenchMode</c>/eval/Stage 12/generated-stage
///   exclusion, <see cref="TrainingEnv.IsRealRunway"/> early edge suppression, and 0 side-effect bit-exact physics parity
///   across 100 consecutive <see cref="NeuralSafetyVerifier.Evaluate"/> invocations in a live world with projectiles and solid touch entities.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave24RampPerceptionAndEarlySafetyTests
{
    private readonly ITestOutputHelper _out;

    public Wave24RampPerceptionAndEarlySafetyTests(ITestOutputHelper output) => _out = output;

    private static void ResetWave24Cvars()
    {
        string[] names =
        {
            "bot_neural_safety_verifier",
            "bot_neural_safety_early_ticks",
            "bot_neural_train_supervision",
            "bot_neural_hazard_curriculum",
            "bot_neural_real_map_speed_sup",
            "bot_neural_fast_capture_reward",
            "bot_neural_speed_drills",
            "bot_neural_pro_strafe",
            "bot_neural_traversal_gaze",
            "bot_neural_failure_replay",
            "bot_neural_auto_reset",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
                Cvars.Set(n, n == "bot_neural_auto_reset" ? "1" : "0");
        }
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

    private sealed class TestMoveInput : IMovementInput
    {
        public Vector3 ViewAngles { get; set; }
        public Vector3 MoveValues { get; set; }
        public float FrameTime { get; set; } = NeuralSafetyVerifier.SimTickSeconds;
        public bool ButtonJump { get; set; }
        public bool ButtonCrouch { get; set; }
        public bool ButtonUse => false;
        public bool ButtonAttack1 => false;
        public bool ButtonAttack2 => false;
        public bool Predicted { get; set; }
    }

    private static void AssertActionSurvivesEarlyPhysics(
        Player bot,
        byte moveIdx,
        bool jump,
        Vector3 refFrame,
        MapFeatures? features,
        float maxSpeed,
        float worldMinsZ,
        int shortForecastTicks)
    {
        var phys = new PlayerPhysics();
        Entity ent = new()
        {
            Owner = bot,
            Origin = bot.Origin,
            OldOrigin = bot.Origin,
            Velocity = bot.Velocity,
            Angles = bot.Angles,
            ViewAngles = bot.ViewAngles,
            Mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins,
            Maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs,
            ViewOfs = bot.ViewOfs,
            IsDucked = bot.IsDucked,
            MoveType = MoveType.Walk,
            Solid = Solid.Not,
            DpHitContentsMask = bot.DpHitContentsMask != 0
                ? bot.DpHitContentsMask
                : (SuperContents.Solid | SuperContents.Body | SuperContents.PlayerClip),
            DeadState = DeadFlag.No,
            Flags = (bot.Flags & ~EntFlags.Client) | EntFlags.JumpReleased,
            LastFlags = (bot.Flags & ~EntFlags.Client) | EntFlags.JumpReleased,
            Gravity = bot.Gravity,
            GroundEntity = bot.GroundEntity,
            GroundNormal = bot.GroundNormal,
            WaterLevel = bot.WaterLevel,
            WaterType = bot.WaterType,
            OnSlick = bot.OnSlick,
            LastGroundTime = bot.LastGroundTime,
            SpeedMultiplier = bot.SpeedMultiplier > 0f ? bot.SpeedMultiplier : 1f,
        };

        (float qf, float qr) = ActionSpace.MoveComponents(moveIdx);
        var act = new NeuralAction { MoveForward = qf, MoveRight = qr, Jump = jump, WeaponSelect = -1 };
        float yaw = bot.ViewAngles.Y - MathF.Floor(bot.ViewAngles.Y / 360f) * 360f;
        Vector3 curView = new(Math.Clamp(bot.ViewAngles.X, -90f, 90f), yaw, 0f);
        Vector3 moveVals = ActionSpace.ToMoveValues(in act, refFrame, curView.Y, maxSpeed);

        int jumpHoldTicks = !bot.OnGround ? 13 : NeuralSafetyVerifier.TicksPerDecision;
        int horizon = shortForecastTicks;
        bool wentAirborne = false;
        int supported = 0;

        var inp = new TestMoveInput { ViewAngles = curView, MoveValues = moveVals, Predicted = true };
        for (int t = 0; t < horizon; t++)
        {
            inp.ButtonJump = jump && t < jumpHoldTicks;
            Vector3 prevOrg = ent.Origin;
            phys.Move(ent, inp);
            Vector3 curOrg = ent.Origin;

            Assert.True(curOrg.Z >= worldMinsZ - 64f,
                $"early safe-mask bit (move={moveIdx}, jump={jump}) fell into void at tick {t}");
            if (features is not null)
            {
                Assert.False(
                    features.OverlapsHurtBox(curOrg + ent.Mins, curOrg + ent.Maxs)
                    || features.SweptHullOverlapsHurt(prevOrg, curOrg, ent.Mins, ent.Maxs),
                    $"early safe-mask bit (move={moveIdx}, jump={jump}) hit trigger_hurt at tick {t}");
            }

            if (ent.OnGround)
            {
                supported++;
                if (wentAirborne && supported == 1 && t + NeuralSafetyVerifier.MinSafeSupportedTicks > horizon)
                    horizon = Math.Min(NeuralSafetyVerifier.ExtendedForecastTicks + NeuralSafetyVerifier.MinSafeSupportedTicks,
                        t + NeuralSafetyVerifier.MinSafeSupportedTicks);
                if (supported >= NeuralSafetyVerifier.MinSafeSupportedTicks && t >= shortForecastTicks - 1)
                    return;
            }
            else
            {
                supported = 0;
                if (!wentAirborne)
                {
                    wentAirborne = true;
                    horizon = NeuralSafetyVerifier.ExtendedForecastTicks;
                }
            }
        }

        Assert.True(supported >= NeuralSafetyVerifier.MinSafeSupportedTicks,
            $"early safe-mask bit (move={moveIdx}, jump={jump}) ended with only {supported} supported ticks");
    }

    // =============================================================================================
    // W24-A: Honest Ramp-Launch velocity.Z in 608-Float Landing Perception
    // =============================================================================================

    [Fact]
    public void W24A_FlatAndDownhillParity_AndPreservedContracts()
    {
        // Contracts strictly untouched.
        Assert.Equal(4, NavFieldIo.Version);
        Assert.Equal(0x5731_3841_315F_5631UL, NavFieldIo.CanonicalBakeAlgorithmSalt);
        Assert.Equal(608, NeuralObservation.Size);
        Assert.Equal(0xc3e0b62f77802cc3UL, NeuralLayoutDescriptor.CurrentFingerprint);

        // Flat platform X in [-128, 256], Z=0, stepping down to safe lower terrace X in [256, 512], Z=-96, then void.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -32f), new Vector3(256f, 128f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(256f, -128f, -128f), new Vector3(512f, 128f, -96f), SuperContents.Solid));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w24a_flat", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);

            Span<float> vzZero = stackalloc float[NavField.LandingFloats];
            Span<float> vzDown = stackalloc float[NavField.LandingFloats];
            Span<float> vzSmallUp = stackalloc float[NavField.LandingFloats];

            Vector3 origin = new(160f, 0f, 24f);
            field.SampleLandingAndClearance(origin, new Vector3(320f, 0f, 0f), onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, vzZero);
            field.SampleLandingAndClearance(origin, new Vector3(320f, 0f, -60f), onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, vzDown);
            field.SampleLandingAndClearance(origin, new Vector3(320f, 0f, 20f), onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, vzSmallUp);

            // Bit-exact parity between velocity.Z == 0 and velocity.Z < 0 across all 32 landing floats.
            for (int i = 0; i < NavField.LandingFloats; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(vzZero[i]), BitConverter.SingleToInt32Bits(vzDown[i]));
            }

            // Continue arcs (576..587 -> dest[0..11]) are also bit-identical when velocity.Z <= 30 on flat ground.
            for (int i = 0; i < 12; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(vzZero[i]), BitConverter.SingleToInt32Bits(vzSmallUp[i]));
            }

            // Flat drop lands safely on lower terrace (dest[0] == +1.0) and jump lands safely (dest[12] == +1.0).
            Assert.Equal(1f, vzZero[0]);
            Assert.Equal(1f, vzZero[12]);
        }
        finally
        {
            gw.Shutdown();
        }
    }

    [Fact]
    public void W24A_UpwardRampJump_WarnsObs588_WhenVelocityZPlusJumpOvershootsIntoVoidOrLava()
    {
        // Ramp rises X in [0, 128] from Z=0 to Z=64, followed by a safe flat landing deck X in [128, 352] at Z=64,
        // then open abyss + lava pit beyond X > 352.
        // At origin=(96, 0, 72) (feetZ=48, near top of ramp), xySpeed=340, jv=270, g=800:
        // - Legacy (vz=0 -> jumpVz=270): flight to Z=64 is ~0.61 s -> x_land ~ 96 + 207 = 303 (safely on deck [128, 352]!).
        // - Honest W24-A (vz=210 -> jumpVz=480): flight to Z=64 is ~1.17 s -> x_land ~ 96 + 398 = 494 (overshoots into void/lava!).
        var col = new CollisionWorld();
        col.AddBrush(BuildRampBrush(0f, 128f, -128f, 128f, 0f, 64f, -32f));
        col.AddBrush(Brush.FromBox(new Vector3(128f, -128f, -32f), new Vector3(352f, 128f, 64f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(352f, -128f, -128f), new Vector3(768f, 128f, -96f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(352f, -128f, -96f), new Vector3(768f, 128f, -64f), SuperContents.Lava));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(32f, 0f, 40f)),
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w24a_ramp_jump", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);

            Span<float> flatJump = stackalloc float[NavField.LandingFloats];
            Span<float> rampJump = stackalloc float[NavField.LandingFloats];
            Span<float> cappedJump = stackalloc float[NavField.LandingFloats];
            Span<float> hugeVzJump = stackalloc float[NavField.LandingFloats];

            Vector3 origin = new(96f, 0f, 72f); // feetZ = 48 on ramp
            field.SampleLandingAndClearance(origin, new Vector3(340f, 0f, 0f), onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, flatJump);
            field.SampleLandingAndClearance(origin, new Vector3(340f, 0f, 210f), onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, rampJump);

            // Without upward ramp vz, jv alone lands safely on the deck; with upward ramp vz=210, obs[588] warns -1.0!
            Assert.Equal(1f, flatJump[12]);
            Assert.Equal(-1f, rampJump[12]);

            // Finding #4: PlayerPhysics.PlayerJump adds jv onto upward ramp velocity.Z UNCAPPED on ramps!
            // Verify fast ramp v=(720,0,480) with jv=260 predicts jumpVz=740, matching airborne EvaluateBallisticArc(vz=740)
            // bit-for-bit across all 12 jump-hypothesis floats (588..599 vs airborne 576..587)!
            field.SampleLandingAndClearance(origin, new Vector3(720f, 0f, 480f), onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 260f, maxSpeed: 360f, Vector3.UnitX, cappedJump);
            field.SampleLandingAndClearance(origin, new Vector3(720f, 0f, 740f), onGround: false, isDucked: false,
                gravity: 800f, jumpVelocity: 260f, maxSpeed: 360f, Vector3.UnitX, hugeVzJump);
            for (int i = 0; i < 12; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(hugeVzJump[i]), BitConverter.SingleToInt32Bits(cappedJump[12 + i]));
            }

            _out.WriteLine($"W24-A ramp-jump: flat obs[588]={flatJump[12]:F2} t={flatJump[13]:F3} vs ramp(vz=210) obs[588]={rampJump[12]:F2} t={rampJump[13]:F3}");
        }
        finally
        {
            gw.Shutdown();
        }
    }

    [Fact]
    public void W24A_RampCrestContinueLaunch_WarnsObs576_DecaysOnPlateau_RespectsCeiling_AndZeroAllocs()
    {
        // Arena 1: Upward ramp X in [0, 192] rising Z=0 -> Z=128 (slope 2/3), ending at a crest at X=192.
        // Immediately below the crest is a narrow lower safe terrace X in [192, 320] at Z=48 (drop=80 qu > StepHeight):
        // - If fallStartVz == 0 (flat drop): drop of 80 qu takes sqrt(2*80/800)=0.447s -> dx = 320*0.447 = 143 qu (lands near X=335? tighten terrace to [192, 352]!).
        // - With ramp climbVz (~213 qu/s at xySpeed=320): rising + falling 80 qu takes (213 + sqrt(213^2 + 128000))/800 = 0.787s -> dx = 252 qu -> X=444 -> overshoots into lethal void/hurt pit!
        var colOpen = new CollisionWorld();
        colOpen.AddBrush(Brush.FromBox(new Vector3(-64f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
        colOpen.AddBrush(BuildRampBrush(0f, 192f, -128f, 128f, 0f, 128f, -32f));
        colOpen.AddBrush(Brush.FromBox(new Vector3(192f, -128f, -32f), new Vector3(368f, 128f, 48f), SuperContents.Solid));
        colOpen.BuildGrid();

        var gwOpen = new GameWorld(colOpen, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-32f, 0f, 24f)),
            new("trigger_hurt", new Vector3(576f, 0f, -64f))
            {
                Fields = { ["mins"] = "-192 -192 -128", ["maxs"] = "192 192 128", ["dmg"] = "10000" },
            },
        });
        gwOpen.Boot("dm");
        try
        {
            NavField openField = NavFieldBaker.Bake(colOpen, "w24a_crest_open", NavFieldIo.GeometryHash(colOpen), gwOpen.Services.EntityTable.All);

            // (a) Starting on the ramp with initialVz > 30 (vz = 220) near crest -> launches over terrace into pit!
            Span<float> crestInitialVz = stackalloc float[NavField.LandingFloats];
            openField.SampleLandingAndClearance(new Vector3(160f, 0f, 107f + 24f), new Vector3(320f, 0f, 220f),
                onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, crestInitialVz);
            Assert.Equal(-1f, crestInitialVz[0]);

            // (b) Starting lower on the ramp with velocity.Z == 0 -> climbVz accumulates from (sp.FloorZ - prevZ) * 16f
            //     across ramp cells and still launches over the lower safe terrace into the pit!
            Span<float> crestAccumulated = stackalloc float[NavField.LandingFloats];
            openField.SampleLandingAndClearance(new Vector3(80f, 0f, 53f + 24f), new Vector3(320f, 0f, 0f),
                onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, crestAccumulated);
            Assert.Equal(-1f, crestAccumulated[0]);

            // (c) Zero heap allocations across warmed SampleLandingAndClearance calls (ramp crest + ramp jump).
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
            {
                openField.SampleLandingAndClearance(new Vector3(160f, 0f, 107f + 24f), new Vector3(320f, 0f, 220f),
                    onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, crestInitialVz);
                openField.SampleLandingAndClearance(new Vector3(80f, 0f, 53f + 24f), new Vector3(320f, 0f, 0f),
                    onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, crestAccumulated);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        finally
        {
            gwOpen.Shutdown();
        }

        // Arena 2 (Ceiling-clipped ramp crest): EXACT SAME ramp [0, 192] and terrace [192, 368] as Arena 1,
        // PLUS a low solid overhead ceiling X in [192, 368] at Z = 200..232 right above the terrace.
        // Without the ceiling (Arena 1), the rising launch overshoots X=368 into the pit (obs[576] == -1.0).
        // With the ceiling at Z=200 (maxFeetZ = 200 - 69 = 131), the rising arc bonks the ceiling on the very
        // first airborne step and drops onto the safe lower terrace around X~346 (obs[576] == +1.0)!
        var colCeil = new CollisionWorld();
        colCeil.AddBrush(Brush.FromBox(new Vector3(-64f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
        colCeil.AddBrush(BuildRampBrush(0f, 192f, -128f, 128f, 0f, 128f, -32f));
        colCeil.AddBrush(Brush.FromBox(new Vector3(192f, -128f, -32f), new Vector3(368f, 128f, 48f), SuperContents.Solid));
        colCeil.AddBrush(Brush.FromBox(new Vector3(192f, -128f, 200f), new Vector3(368f, 128f, 232f), SuperContents.Solid));
        colCeil.BuildGrid();

        var gwCeil = new GameWorld(colCeil, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-32f, 0f, 24f)),
            new("trigger_hurt", new Vector3(576f, 0f, -64f))
            {
                Fields = { ["mins"] = "-192 -192 -128", ["maxs"] = "192 192 128", ["dmg"] = "10000" },
            },
        });
        gwCeil.Boot("dm");
        try
        {
            NavField ceilField = NavFieldBaker.Bake(colCeil, "w24a_crest_ceil", NavFieldIo.GeometryHash(colCeil), gwCeil.Services.EntityTable.All);
            ceilField.BindCollisionWorld(colCeil);

            Span<float> crestCeilingClipped = stackalloc float[NavField.LandingFloats];
            ceilField.SampleLandingAndClearance(new Vector3(160f, 0f, 107f + 24f), new Vector3(320f, 0f, 220f),
                onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, crestCeilingClipped);

            // Ceiling bonks the upward ramp crest launch back onto the safe lower terrace!
            Assert.Equal(1f, crestCeilingClipped[0]);

            // Zero heap allocations on warmed ceiling-clipped path.
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 32; i++)
            {
                ceilField.SampleLandingAndClearance(new Vector3(160f, 0f, 107f + 24f), new Vector3(320f, 0f, 220f),
                    onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, crestCeilingClipped);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        finally
        {
            gwCeil.Shutdown();
        }

        // Arena 3 (Plateau decay): ramp X in [0, 96] (Z=0..64) flattens onto flat plateau X in [96, 224] (Z=64),
        // then drops onto safe terrace X in [224, 384] (Z=-16). Because the bot traverses flat plateau cells
        // (sp.FloorZ <= prevZ) before the drop, climbVz MUST reset to 0 so it lands safely on the terrace (+1.0)!
        var colPlateau = new CollisionWorld();
        colPlateau.AddBrush(BuildRampBrush(0f, 96f, -128f, 128f, 0f, 64f, -32f));
        colPlateau.AddBrush(Brush.FromBox(new Vector3(96f, -128f, -32f), new Vector3(224f, 128f, 64f), SuperContents.Solid));
        colPlateau.AddBrush(Brush.FromBox(new Vector3(224f, -128f, -64f), new Vector3(384f, 128f, -16f), SuperContents.Solid));
        colPlateau.BuildGrid();

        var gwPlateau = new GameWorld(colPlateau, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(32f, 0f, 40f)),
        });
        gwPlateau.Boot("dm");
        try
        {
            NavField plateauField = NavFieldBaker.Bake(colPlateau, "w24a_plateau", NavFieldIo.GeometryHash(colPlateau), gwPlateau.Services.EntityTable.All);

            Span<float> afterPlateau = stackalloc float[NavField.LandingFloats];
            plateauField.SampleLandingAndClearance(new Vector3(48f, 0f, 32f + 24f), new Vector3(320f, 0f, 180f),
                onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, afterPlateau);
            Assert.Equal(1f, afterPlateau[0]);
        }
        finally
        {
            gwPlateau.Shutdown();
        }

        // Arena 4 (Flat staircase parity): 8 flat stair treads (24 qu run x 16 qu rise, X in [0, 192], Z=16..128,
        // SlopeDot == 255) leading to the exact same [192, 368] Z=48 terrace as Arena 1. Because PlayerPhysics steps
        // up flat stairs positionally with velocity.Z == 0 (never launching off flat stair treads), climbVz MUST remain
        // 0 on SlopeDot >= 253 treads so the drop lands safely on the lower terrace (+1.0) rather than hallucinating
        // a ramp-crest launch!
        var colStairs = new CollisionWorld();
        colStairs.AddBrush(Brush.FromBox(new Vector3(-64f, -128f, -32f), new Vector3(0f, 128f, 0f), SuperContents.Solid));
        for (int s = 0; s < 8; s++)
        {
            float sx0 = s * 24f;
            float sx1 = (s + 1) * 24f;
            float sz = (s + 1) * 16f;
            colStairs.AddBrush(Brush.FromBox(new Vector3(sx0, -128f, -32f), new Vector3(sx1, 128f, sz), SuperContents.Solid));
        }
        colStairs.AddBrush(Brush.FromBox(new Vector3(192f, -128f, -32f), new Vector3(368f, 128f, 48f), SuperContents.Solid));
        colStairs.BuildGrid();

        var gwStairs = new GameWorld(colStairs, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-32f, 0f, 24f)),
            new("trigger_hurt", new Vector3(576f, 0f, -64f))
            {
                Fields = { ["mins"] = "-192 -192 -128", ["maxs"] = "192 192 128", ["dmg"] = "10000" },
            },
        });
        gwStairs.Boot("dm");
        try
        {
            NavField stairField = NavFieldBaker.Bake(colStairs, "w24a_flat_stairs", NavFieldIo.GeometryHash(colStairs), gwStairs.Services.EntityTable.All);

            Span<float> flatStairs = stackalloc float[NavField.LandingFloats];
            stairField.SampleLandingAndClearance(new Vector3(80f, 0f, 64f + 24f), new Vector3(320f, 0f, 0f),
                onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX, flatStairs);
            Assert.Equal(1f, flatStairs[0]);
            _out.WriteLine($"W24-A ramp crest: open=-1, ceiling-clipped=+1, plateau-decay=+1, flat-stairs=+1, 0 B allocs verified");
        }
        finally
        {
            gwStairs.Shutdown();
        }
    }

    // =============================================================================================
    // W24-B: Training-Only Earlier Hazard Supervision (bot_neural_safety_early_ticks)
    // =============================================================================================

    [Fact]
    public void W24B_EarlyTicks48_CatchesCliffLavaRampCrestEarly_WhileLegacy32ReturnsSafeOrSkipped()
    {
        // (1) Flat runway X in [-512, 0], Z=0 -> open void + trigger_hurt pit at X > 0.
        // Bot at X = -200 moving +X at 360 qu/s: reaches cliff edge X=0 at ~0.56 s (36 ticks = 9 decisions).
        // - Legacy shortForecastTicks=32 (0.50 s): 32 ticks travels ~180 qu -> stays at X=-20 (Safe or skipped since cliff is >144 qu!).
        // - Early shortForecastTicks=48 (0.75 s): fast flat probe extends to 256 qu -> triggers AND detects lethal departure at tick ~36!
        var colFlat = new CollisionWorld();
        colFlat.AddBrush(Brush.FromBox(new Vector3(-512f, -256f, -32f), new Vector3(0f, 256f, 0f), SuperContents.Solid));
        colFlat.BuildGrid();

        var gwFlat = new GameWorld(colFlat, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-384f, 0f, 24f)),
            new("trigger_hurt", new Vector3(256f, 0f, -160f))
            {
                Fields = { ["mins"] = "-256 -256 -96", ["maxs"] = "256 256 96", ["dmg"] = "10000" },
            },
        });
        gwFlat.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(colFlat, "w24b_flat_early", NavFieldIo.GeometryHash(colFlat), gwFlat.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gwFlat.Services.EntityTable.All, gwFlat.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-400f, 0f, 24f));

            Player bot = gwFlat.Clients.ClientConnect(isBot: true, netName: "w24b_flat").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-200f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gwFlat.ServerServices.ServerEntities.LinkPlayer(bot);

            // Clean observation with no patch/landing warnings yet (200 qu away from cliff).
            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffLanding + 0] = 1f;
            obs[NeuralObservation.OffLanding + 12] = 1f;
            obs[NeuralObservation.OffLanding + 26] = 1f;

            var chosenRunStraight = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            var verifier = new NeuralSafetyVerifier();

            // Legacy default (32 ticks) vs shortForecastTicks=0 (clamped to 32): MUST be identical and NOT flag unsafe.
            SafetyVerificationResult legacyDefault = verifier.Evaluate(
                bot, in chosenRunStraight, Vector3.UnitX, obs, field, route, features,
                gwFlat.Time, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, isStage12: false);
            SafetyVerificationResult legacyZero = verifier.Evaluate(
                bot, in chosenRunStraight, Vector3.UnitX, obs, field, route, features,
                gwFlat.Time, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, isStage12: false,
                shortForecastTicks: 0);
            Assert.False(legacyDefault.ChosenUnsafe);
            Assert.Equal(legacyDefault.Evaluated, legacyZero.Evaluated);
            Assert.Equal(legacyDefault.SafeActionMask, legacyZero.SafeActionMask);

            // Even with a synthetic obs warning forcing evaluation at 32 ticks, 32 ticks (0.50 s) still reports Safe!
            var obsForced = new float[NeuralObservation.Size];
            obsForced[NeuralObservation.OffContext + 28] = 1f;
            SafetyVerificationResult legacyForced = verifier.Evaluate(
                bot, in chosenRunStraight, Vector3.UnitX, obsForced, field, route, features,
                gwFlat.Time, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, isStage12: false,
                shortForecastTicks: 32);
            Assert.True(legacyForced.Evaluated);
            Assert.False(legacyForced.ChosenUnsafe, "at 200 qu (0.56 s) before cliff, legacy 32-tick horizon (0.50 s) should still be Safe");

            // At shortForecastTicks=48 (0.75 s), WITHOUT any obs warning needed, early probe (256 qu) + 48-tick horizon
            // catches the cliff 9+ decisions early with non-empty SafeActionMask containing non-brake safe turns!
            SafetyVerificationResult early48 = verifier.Evaluate(
                bot, in chosenRunStraight, Vector3.UnitX, obs, field, route, features,
                gwFlat.Time, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, isStage12: false,
                shortForecastTicks: 48);
            Assert.True(early48.Evaluated);
            Assert.True(early48.ChosenUnsafe, "early_ticks=48 MUST catch flat cliff 0.56 s early");
            Assert.True(early48.SafeAlternativeFound);
            Assert.NotEqual(0u, early48.SafeActionMask);
            // Non-brake safe actions (move != 0) exist because we caught it early!
            uint nonBrakeSafeMask = early48.SafeActionMask & ~(1u | (1u << ActionSpace.MoveCount));
            Assert.NotEqual(0u, nonBrakeSafeMask);

            // Sweep ALL 18 discrete chosenActions x 3 yaw deltas at early_ticks=48 -> 100% bit-identical 0-flip SafeActionMask!
            int failingCount = 0;
            uint expectedMask = 0u;
            byte expectedMove = 0;
            bool expectedJump = false;
            float[] yawDeltas = { 0f, 15f, -15f };
            foreach (float yd in yawDeltas)
            {
                for (int j = 0; j < 2; j++)
                {
                    for (int m = 0; m < ActionSpace.MoveCount; m++)
                    {
                        (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                        var cand = new NeuralAction
                        {
                            MoveForward = mf, MoveRight = mr, Jump = j != 0, YawDelta = yd, WeaponSelect = -1
                        };
                        SafetyVerificationResult res = verifier.Evaluate(
                            bot, in cand, Vector3.UnitX, obs, field, route, features,
                            gwFlat.Time, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, isStage12: false,
                            shortForecastTicks: 48);
                        Assert.True(res.Evaluated);
                        if (!res.ChosenUnsafe) continue;
                        failingCount++;
                        Assert.True(res.SafeAlternativeFound);
                        Assert.NotEqual(0u, res.SafeActionMask);
                        if (failingCount == 1)
                        {
                            expectedMask = res.SafeActionMask;
                            expectedMove = res.CorrectiveMove;
                            expectedJump = res.CorrectiveJump;
                        }
                        else
                        {
                            Assert.Equal(expectedMask, res.SafeActionMask);
                            Assert.Equal(expectedMove, res.CorrectiveMove);
                            Assert.Equal(expectedJump, res.CorrectiveJump);
                        }
                    }
                }
            }
            Assert.True(failingCount >= 3);

            // Every set bit in early_ticks=48 SafeActionMask MUST survive real 48-tick physics!
            for (int bit = 0; bit < NeuralSafetyVerifier.SafeActionCount; bit++)
            {
                if ((expectedMask & (1u << bit)) == 0u) continue;
                AssertActionSurvivesEarlyPhysics(bot, (byte)(bit % ActionSpace.MoveCount), bit >= ActionSpace.MoveCount,
                    Vector3.UnitX, features, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, shortForecastTicks: 48);
            }

            // Zero heap allocations on warmed early_ticks=48 Evaluate.
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 6; i++)
            {
                _ = verifier.Evaluate(
                    bot, in chosenRunStraight, Vector3.UnitX, obs, field, route, features,
                    gwFlat.Time, maxSpeed: 360f, worldMinsZ: colFlat.WorldMins.Z, isStage12: false,
                    shortForecastTicks: 48);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

            // Verify IsRealRunway early suppression at exact same 200 qu distance:
            // earlyProbes=false -> runway allowed (true); earlyProbes=true -> suppressed (false)!
            MoveIntent intent = new()
            {
                GoalPos = new Vector3(400f, 0f, 24f),
                Route = route,
                StopAtGoal = false,
                AimRequired = false,
            };
            Assert.True(TrainingEnv.IsRealRunway(bot, in intent, obs, SafetyVerificationResult.Skipped, field, features, earlyProbes: false),
                "legacy IsRealRunway (earlyProbes=false) should remain true 200 qu before cliff");
            Assert.False(TrainingEnv.IsRealRunway(bot, in intent, obs, SafetyVerificationResult.Skipped, field, features, earlyProbes: true),
                "early IsRealRunway (earlyProbes=true) MUST suppress speed-jump supervision 200 qu before cliff");

            _out.WriteLine($"W24-B flat early_ticks=48: caught 200 qu before cliff ({failingCount} unsafe actions -> 0 flips, mask=0x{expectedMask:x5}, IsRealRunway suppressed, 0 B allocs)");
        }
        finally
        {
            gwFlat.Shutdown();
        }

        // (2) Lava pool ahead at X in [0, 256] (bot at X = -205 moving +X at 360 qu/s):
        //     legacy 32 ticks = Safe/skipped, early_ticks=48 = UnsafeLethal with safe alternatives!
        var colLava = new CollisionWorld();
        colLava.AddBrush(Brush.FromBox(new Vector3(-512f, -256f, -32f), new Vector3(0f, 256f, 0f), SuperContents.Solid));
        colLava.AddBrush(Brush.FromBox(new Vector3(0f, -256f, -64f), new Vector3(256f, 256f, -32f), SuperContents.Solid));
        colLava.AddBrush(Brush.FromBox(new Vector3(0f, -256f, -32f), new Vector3(256f, 256f, 4f), SuperContents.Lava));
        colLava.BuildGrid();

        var gwLava = new GameWorld(colLava, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-384f, 0f, 24f)),
        });
        gwLava.Boot("dm");
        try
        {
            NavField lavaField = NavFieldBaker.Bake(colLava, "w24b_lava_early", NavFieldIo.GeometryHash(colLava), gwLava.Services.EntityTable.All);
            var lavaFeatures = new MapFeatures();
            lavaFeatures.Build(gwLava.Services.EntityTable.All, gwLava.Warpzones.Zones);
            NavDistanceField lavaRoute = NavDistanceField.Build(lavaField, new Vector3(-400f, 0f, 24f));

            Player bot = gwLava.Clients.ClientConnect(isBot: true, netName: "w24b_lava").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-205f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gwLava.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffLanding + 0] = 1f;
            obs[NeuralObservation.OffLanding + 12] = 1f;
            obs[NeuralObservation.OffLanding + 26] = 1f;

            var chosen = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            var verifier = new NeuralSafetyVerifier();

            SafetyVerificationResult legLava = verifier.Evaluate(
                bot, in chosen, Vector3.UnitX, obs, lavaField, lavaRoute, lavaFeatures,
                gwLava.Time, maxSpeed: 360f, worldMinsZ: colLava.WorldMins.Z, isStage12: false, shortForecastTicks: 32);
            SafetyVerificationResult earlyLava = verifier.Evaluate(
                bot, in chosen, Vector3.UnitX, obs, lavaField, lavaRoute, lavaFeatures,
                gwLava.Time, maxSpeed: 360f, worldMinsZ: colLava.WorldMins.Z, isStage12: false, shortForecastTicks: 48);
            Assert.False(legLava.ChosenUnsafe);
            Assert.True(earlyLava.Evaluated && earlyLava.ChosenUnsafe && earlyLava.SafeAlternativeFound);
            Assert.NotEqual(0u, earlyLava.SafeActionMask);
        }
        finally
        {
            gwLava.Shutdown();
        }

        // (3) Upward ramp crest at X=0 (ramp X in [-320, 0] rising Z=0..128) -> void/hurt past X=0.
        // Bot on ramp at X=-240 (~240 qu before crest, beyond legacy 224 qu ramp probe, inside early 288 qu probe!).
        var colRamp = new CollisionWorld();
        colRamp.AddBrush(Brush.FromBox(new Vector3(-512f, -256f, -32f), new Vector3(-320f, 256f, 0f), SuperContents.Solid));
        colRamp.AddBrush(BuildRampBrush(-320f, 0f, -256f, 256f, 0f, 128f, -32f));
        colRamp.BuildGrid();

        var gwRamp = new GameWorld(colRamp, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-400f, 0f, 24f)),
            new("trigger_hurt", new Vector3(256f, 0f, -160f))
            {
                Fields = { ["mins"] = "-256 -256 -96", ["maxs"] = "256 256 96", ["dmg"] = "10000" },
            },
        });
        gwRamp.Boot("dm");
        try
        {
            NavField rampField = NavFieldBaker.Bake(colRamp, "w24b_ramp_early", NavFieldIo.GeometryHash(colRamp), gwRamp.Services.EntityTable.All);
            var rampFeatures = new MapFeatures();
            rampFeatures.Build(gwRamp.Services.EntityTable.All, gwRamp.Warpzones.Zones);
            NavDistanceField rampRoute = NavDistanceField.Build(rampField, new Vector3(-448f, 0f, 24f));

            Player bot = gwRamp.Clients.ClientConnect(isBot: true, netName: "w24b_ramp").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            // At X=-240 on ramp [-320, 0] Z=0..128, ramp surface Z = 32; place bot on ramp with upward slope velocity.
            Vector3 rampNormal = Vector3.Normalize(new Vector3(-128f, 0f, 320f));
            bot.Origin = new Vector3(-240f, 0f, 32f + 24f + 2f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, 144f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = rampNormal;
            gwRamp.ServerServices.ServerEntities.LinkPlayer(bot);

            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffLanding + 0] = 1f;
            obs[NeuralObservation.OffLanding + 12] = 1f;
            obs[NeuralObservation.OffLanding + 26] = 1f;

            var chosen = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            var verifier = new NeuralSafetyVerifier();

            SafetyVerificationResult legRamp = verifier.Evaluate(
                bot, in chosen, Vector3.UnitX, obs, rampField, rampRoute, rampFeatures,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: colRamp.WorldMins.Z, isStage12: false, shortForecastTicks: 32);
            SafetyVerificationResult earlyRamp = verifier.Evaluate(
                bot, in chosen, Vector3.UnitX, obs, rampField, rampRoute, rampFeatures,
                gwRamp.Time, maxSpeed: 360f, worldMinsZ: colRamp.WorldMins.Z, isStage12: false, shortForecastTicks: 48);
            Assert.False(legRamp.ChosenUnsafe);
            Assert.True(earlyRamp.Evaluated && earlyRamp.ChosenUnsafe && earlyRamp.SafeAlternativeFound);
            Assert.NotEqual(0u, earlyRamp.SafeActionMask);
        }
        finally
        {
            gwRamp.Shutdown();
        }
    }

    [Fact]
    public void W24B_StrictGating_DefaultZero_BenchEvalStage12GeneratedExcluded_AndClamping()
    {
        ResetWave24Cvars();
        try
        {
            // Registered default in Cvars.cs MUST be "0".
            var gwCheck = new GameWorld(new CollisionWorld(), new List<EntityDict> { new("worldspawn") });
            gwCheck.Boot("dm");
            try
            {
                Assert.Equal("0", Cvars.String("bot_neural_safety_early_ticks"));
                Assert.Equal(0f, Cvars.FloatOr("bot_neural_safety_early_ticks", -1f));
            }
            finally
            {
                gwCheck.Shutdown();
            }

            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "48";

            // Excluded stages (generated S1..S5, S7, S8, Stage 12 ArrivalHold, and Stage 15 FastCaptureAndCamera)
            // MUST stay inactive and at legacy 32.
            CourseGenerator.Stage[] excludedStages =
            {
                CourseGenerator.Stage.Flat,
                CourseGenerator.Stage.Corridor,
                CourseGenerator.Stage.Terrain,
                CourseGenerator.Stage.Furniture,
                CourseGenerator.Stage.WeaponGaps,
                CourseGenerator.Stage.Transits,
                CourseGenerator.Stage.TrickJumps,
                CourseGenerator.Stage.ArrivalHold,
                CourseGenerator.Stage.FastCaptureAndCamera,
            };
            foreach (CourseGenerator.Stage stage in excludedStages)
            {
                var env = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, Stage = stage, Seed = 2401, BenchMode = false, TraceFan = false,
                });
                Assert.False(env.IsSafetyVerifierActive);
                Assert.Equal(NeuralSafetyVerifier.ShortForecastTicks, env.EffectiveSafetyShortForecastTicks);
            }

            // Supported real-map stages (strictly S6, S9, S10, S11) activate 48 ONLY during training when
            // bot_neural_safety_verifier=1, NEVER in BenchMode, NEVER with eval policy, and NEVER when verifier=0!
            CourseGenerator.Stage[] activeStages =
            {
                CourseGenerator.Stage.RealMaps,
                CourseGenerator.Stage.CombatTraversal,
                CourseGenerator.Stage.RealCtf,
                CourseGenerator.Stage.WaypointCircuits,
            };
            PolicyNetwork dummyEval = PolicyNetwork.CreateUntrained(TrainingEnv.ObservationSize, ActionSpace.Size);
            foreach (CourseGenerator.Stage stage in activeStages)
            {
                var envTrain = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, Stage = stage, Seed = 2402, BenchMode = false, TraceFan = false,
                });
                Assert.True(envTrain.IsSafetyVerifierActive);
                Assert.Equal(48, envTrain.EffectiveSafetyShortForecastTicks);

                // Eval policy active -> strictly excluded!
                envTrain.SetEvalPolicy(dummyEval);
                Assert.False(envTrain.IsSafetyVerifierActive);
                Assert.Equal(NeuralSafetyVerifier.ShortForecastTicks, envTrain.EffectiveSafetyShortForecastTicks);
                envTrain.SetEvalPolicy(null);

                // BenchMode -> strictly excluded!
                var envBench = new TrainingEnv(new TrainingEnv.Config
                {
                    Agents = 1, Stage = stage, Seed = 2403, BenchMode = true, TraceFan = false,
                });
                Assert.False(envBench.IsSafetyVerifierActive);
                Assert.Equal(NeuralSafetyVerifier.ShortForecastTicks, envBench.EffectiveSafetyShortForecastTicks);
            }

            // When bot_neural_safety_verifier == 0, bot_neural_safety_early_ticks MUST have zero effect (stays 32).
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "0";
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "56";
            var verifierOffEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1, Stage = CourseGenerator.Stage.RealMaps, Seed = 2405, BenchMode = false, TraceFan = false,
            });
            Assert.False(verifierOffEnv.IsSafetyVerifierActive);
            Assert.Equal(NeuralSafetyVerifier.ShortForecastTicks, verifierOffEnv.EffectiveSafetyShortForecastTicks);
            TrainingEnv.ExtraCvars["bot_neural_safety_verifier"] = "1";
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "48";

            // Verify clamping: 0 -> 32, negative -> 32, positive < 32 -> 32, 56 -> 56, 128 -> 64.
            var s6Env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1, Stage = CourseGenerator.Stage.RealMaps, Seed = 2404, BenchMode = false, TraceFan = false,
            });
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "0";
            Assert.Equal(32, s6Env.EffectiveSafetyShortForecastTicks);
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "-16";
            Assert.Equal(32, s6Env.EffectiveSafetyShortForecastTicks);
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "20";
            Assert.Equal(32, s6Env.EffectiveSafetyShortForecastTicks);
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "56";
            Assert.Equal(56, s6Env.EffectiveSafetyShortForecastTicks);
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "128";
            Assert.Equal(64, s6Env.EffectiveSafetyShortForecastTicks);

            // Verify ApplyTrainingCvars explicitly resets bot_neural_safety_early_ticks to 0 in BenchMode.
            TrainingEnv.ExtraCvars["bot_neural_safety_early_ticks"] = "48";
            var benchEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1, Stage = CourseGenerator.Stage.Flat, Seed = 2405, BenchMode = true, TraceFan = false,
            });
            try
            {
                var obsBuf = new float[TrainingEnv.ObservationSize];
                benchEnv.Reset(obsBuf);
                Assert.Equal(0f, Cvars.FloatOr("bot_neural_safety_early_ticks", -1f));
            }
            finally
            {
                benchEnv.Shutdown();
            }
        }
        finally
        {
            ResetWave24Cvars();
        }
    }

    [Fact]
    public void W24B_ZeroSideEffects_100ConsecutiveEvaluatesLeaveBotProjectilesTouchEntitiesAndPhysicsBitIdentical()
    {
        // Regression test for Astra t-7ea61926 side-effect audit:
        // Previously PlayerPhysics.PushEntity invoked hit.Touch(hit, _scratch) even when input.Predicted == true,
        // and SeedScratchEntity left DpHitContentsMask=0 (DefaultHitMask including Corpse), so speculative rollouts
        // could collide with live Solid.Corpse projectiles (e.g. bot's own Blaster bolt) or Solid.BBox/Bsp entities
        // with Touch callbacks and detonate/activate them in the live GameWorld!
        static (GameWorld Gw, Player Bot, Entity Projectile, Entity SolidTriggerBox, NavField Field, NavDistanceField Route, MapFeatures Features, float WorldMinsZ, int[] TouchCounts) BuildWorld()
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -32f), new Vector3(128f, 192f, 0f), SuperContents.Solid));
            col.BuildGrid();

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(-128f, 0f, 24f)),
                new("trigger_hurt", new Vector3(384f, 0f, -160f))
                {
                    Fields = { ["mins"] = "-256 -256 -96", ["maxs"] = "256 256 96", ["dmg"] = "10000" },
                },
            });
            gw.Boot("dm");

            NavField field = NavFieldBaker.Bake(col, "w24b_sidefx", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(-192f, 0f, 24f));

            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w24b_bot").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-24f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            int[] touchCounts = new int[2];

            // Live Solid.Corpse projectile directly in front of the bot along the rollout corridor (models a live Blaster bolt).
            Entity proj = Api.Entities.Spawn();
            proj.ClassName = "blasterbolt";
            proj.Owner = bot;
            proj.MoveType = MoveType.Fly;
            Projectiles.MakeTrigger(proj); // Solid.Corpse
            proj.Flags = EntFlags.Item;
            Api.Entities.SetSize(proj, Vector3.Zero, Vector3.Zero);
            Api.Entities.SetOrigin(proj, new Vector3(24f, 0f, 24f));
            proj.Velocity = new Vector3(1000f, 0f, 0f);
            proj.Touch = (self, other) =>
            {
                touchCounts[0]++;
                self.Touch = null;
                Api.Entities.Remove(self);
            };

            // Live Solid.BBox entity with a Touch callback right along a lateral alternative trajectory.
            Entity solidBox = Api.Entities.Spawn();
            solidBox.ClassName = "func_button";
            solidBox.MoveType = MoveType.None;
            solidBox.Solid = Solid.BBox;
            Api.Entities.SetSize(solidBox, new Vector3(-16f, -16f, -24f), new Vector3(16f, 16f, 45f));
            Api.Entities.SetOrigin(solidBox, new Vector3(16f, 48f, 24f));
            solidBox.Touch = (self, other) =>
            {
                touchCounts[1]++;
                self.Frame = 1f;
            };

            return (gw, bot, proj, solidBox, field, route, features, col.WorldMins.Z, touchCounts);
        }

        // Run baseline world WITHOUT calling NeuralSafetyVerifier.Evaluate, capturing 64 ticks of authoritative physics.
        var baseOrigins = new Vector3[64];
        var baseVels = new Vector3[64];
        var baseFlags = new EntFlags[64];
        var baseProjOrigins = new Vector3[64];
        var baseProjFreed = new bool[64];
        int[] baseTouchCounts;
        float baseFinalTime;

        var wBase = BuildWorld();
        try
        {
            var phys = new PlayerPhysics();
            var inp = new TestMoveInput { ViewAngles = Vector3.Zero, Predicted = false };
            for (int t = 0; t < 64; t++)
            {
                inp.MoveValues = t < 20 ? new Vector3(-360f, 180f, 0f) : new Vector3(180f, -180f, 0f);
                inp.ButtonJump = t is 12 or 13 or 40 or 41;
                phys.Move(wBase.Bot, inp);
                baseOrigins[t] = wBase.Bot.Origin;
                baseVels[t] = wBase.Bot.Velocity;
                baseFlags[t] = wBase.Bot.Flags;
                baseProjOrigins[t] = wBase.Projectile.Origin;
                baseProjFreed[t] = wBase.Projectile.IsFreed;
            }
            baseTouchCounts = (int[])wBase.TouchCounts.Clone();
            baseFinalTime = wBase.Gw.Time;
        }
        finally
        {
            wBase.Gw.Shutdown();
        }

        // Run probed world WITH 100 consecutive NeuralSafetyVerifier.Evaluate calls (both 32 and 48 ticks!) BEFORE stepping.
        var wProbe = BuildWorld();
        try
        {
            var obs = new float[NeuralObservation.Size];
            obs[NeuralObservation.OffContext + 28] = 1f;
            var chosen = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = true, WeaponSelect = -1 };
            var verifier = new NeuralSafetyVerifier();

            Vector3 botOrgBefore = wProbe.Bot.Origin;
            Vector3 botVelBefore = wProbe.Bot.Velocity;
            EntFlags botFlagsBefore = wProbe.Bot.Flags;
            Vector3 botGroundNormBefore = wProbe.Bot.GroundNormal;
            float botHealthBefore = wProbe.Bot.Health;
            long botJumpsBefore = wProbe.Bot.PhysicsOrdinaryJumpCount;
            long botGroundTicksBefore = wProbe.Bot.PhysicsGroundMoveTicks;
            float worldTimeBefore = wProbe.Gw.Time;

            for (int k = 0; k < 100; k++)
            {
                int ticks = (k & 1) == 0 ? 32 : 48;
                SafetyVerificationResult res = verifier.Evaluate(
                    wProbe.Bot, in chosen, Vector3.UnitX, obs, wProbe.Field, wProbe.Route, wProbe.Features,
                    wProbe.Gw.Time, maxSpeed: 360f, worldMinsZ: wProbe.WorldMinsZ, isStage12: false,
                    shortForecastTicks: ticks);
                Assert.True(res.Evaluated && res.ChosenUnsafe && res.SafeAlternativeFound);
                Assert.NotEqual(0u, res.SafeActionMask);
            }

            // ZERO mutations of live projectile, live solid Touch entity, bot, or GameWorld!
            Assert.Equal(0, wProbe.TouchCounts[0]);
            Assert.Equal(0, wProbe.TouchCounts[1]);
            Assert.False(wProbe.Projectile.IsFreed);
            Assert.Equal(0f, wProbe.SolidTriggerBox.Frame);
            Assert.Equal(botOrgBefore, wProbe.Bot.Origin);
            Assert.Equal(botVelBefore, wProbe.Bot.Velocity);
            Assert.Equal(botFlagsBefore, wProbe.Bot.Flags);
            Assert.Equal(botGroundNormBefore, wProbe.Bot.GroundNormal);
            Assert.Equal(botHealthBefore, wProbe.Bot.Health);
            Assert.Equal(botJumpsBefore, wProbe.Bot.PhysicsOrdinaryJumpCount);
            Assert.Equal(botGroundTicksBefore, wProbe.Bot.PhysicsGroundMoveTicks);
            Assert.Equal(worldTimeBefore, wProbe.Gw.Time);

            // Step 64 ticks of real 64 Hz physics and verify 100% BIT-EXACT parity on EVERY tick!
            var phys = new PlayerPhysics();
            var inp = new TestMoveInput { ViewAngles = Vector3.Zero, Predicted = false };
            for (int t = 0; t < 64; t++)
            {
                inp.MoveValues = t < 20 ? new Vector3(-360f, 180f, 0f) : new Vector3(180f, -180f, 0f);
                inp.ButtonJump = t is 12 or 13 or 40 or 41;
                phys.Move(wProbe.Bot, inp);

                Assert.Equal(BitConverter.SingleToInt32Bits(baseOrigins[t].X), BitConverter.SingleToInt32Bits(wProbe.Bot.Origin.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(baseOrigins[t].Y), BitConverter.SingleToInt32Bits(wProbe.Bot.Origin.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(baseOrigins[t].Z), BitConverter.SingleToInt32Bits(wProbe.Bot.Origin.Z));
                Assert.Equal(BitConverter.SingleToInt32Bits(baseVels[t].X), BitConverter.SingleToInt32Bits(wProbe.Bot.Velocity.X));
                Assert.Equal(BitConverter.SingleToInt32Bits(baseVels[t].Y), BitConverter.SingleToInt32Bits(wProbe.Bot.Velocity.Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(baseVels[t].Z), BitConverter.SingleToInt32Bits(wProbe.Bot.Velocity.Z));
                Assert.Equal(baseFlags[t], wProbe.Bot.Flags);
                Assert.Equal(baseProjOrigins[t], wProbe.Projectile.Origin);
                Assert.Equal(baseProjFreed[t], wProbe.Projectile.IsFreed);
            }
            Assert.Equal(baseTouchCounts[0], wProbe.TouchCounts[0]);
            Assert.Equal(baseTouchCounts[1], wProbe.TouchCounts[1]);
            Assert.Equal(baseFinalTime, wProbe.Gw.Time);
            _out.WriteLine("W24-B zero side-effects: 100 consecutive Evaluate() calls -> 0 projectile/solid touches, 64/64 physics ticks 100% bit-exact!");
        }
        finally
        {
            wProbe.Gw.Shutdown();
        }
    }

    [Fact]
    public void W24_AstraF1_LowRoofNonStandableFloor_AbstainsAsUncertain_WhileSlimeRemainsUnsafe()
    {
        // Astra Finding #1: flat floor z=0 with low solid roof z=71..144 over x=0..256 (clearance 71 < NavFieldBaker 72,
        // but >= live 69-unit standing hull). Live player walks cleanly at 100 HP -> verifier MUST abstain (Uncertain,
        // ChosenUnsafe=false, Penalty=0, SafeActionMask=0) at early_ticks=48 and 56 from both x=-288 and x=-192!
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(0f, -256f, 71f), new Vector3(256f, 256f, 144f), SuperContents.Solid));
        // Separate true Slime pit on y in [400, 700] to confirm actual harmful floors still return UnsafeLethal!
        col.AddBrush(Brush.FromBox(new Vector3(0f, 400f, -32f), new Vector3(256f, 700f, 32f), SuperContents.Slime));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-288f, 0f, 24f)),
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w24_f1_lowroof", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            var route = NavDistanceField.Build(field, new Vector3(600f, 0f, 24f));
            var verifier = new NeuralSafetyVerifier();
            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "f1_bot").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            var chosen = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            float[] obs = new float[NeuralObservation.Size];

            foreach (float startX in new[] { -288f, -192f })
            {
                bot.Origin = new Vector3(startX, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(360f, 0f, 0f);
                bot.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
                bot.GroundNormal = Vector3.UnitZ;
                bot.Health = 100f;
                bot.DeadState = DeadFlag.No;
                gw.ServerServices.ServerEntities.LinkPlayer(bot);

                field.SampleLandingAndClearance(bot.Origin, bot.Velocity, onGround: true, isDucked: false,
                    gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX,
                    obs.AsSpan(NeuralObservation.OffLanding, NavField.LandingFloats));

                foreach (int ticks in new[] { 32, 48, 56 })
                {
                    SafetyVerificationResult res = verifier.Evaluate(
                        bot, in chosen, Vector3.UnitX, obs, field, route, features,
                        gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false, shortForecastTicks: ticks);
                    Assert.False(res.ChosenUnsafe, $"Low roof z=71 from x={startX} at ticks={ticks} MUST NOT be ChosenUnsafe!");
                    Assert.Equal(0f, res.Penalty);
                    Assert.Equal(0u, res.SafeActionMask);
                }
            }

            // Negative control: running straight into actual Slime pit MUST still report ChosenUnsafe=true!
            bot.Origin = new Vector3(-160f, 550f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);
            field.SampleLandingAndClearance(bot.Origin, bot.Velocity, onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX,
                obs.AsSpan(NeuralObservation.OffLanding, NavField.LandingFloats));
            SafetyVerificationResult slimeRes = verifier.Evaluate(
                bot, in chosen, Vector3.UnitX, obs, field, route: null, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false, shortForecastTicks: 48);
            Assert.True(slimeRes.Evaluated && slimeRes.ChosenUnsafe, "True Slime pit MUST remain ChosenUnsafe!");
            _out.WriteLine($"W24 F1 low-roof abstain passed; slime control unsafe={slimeRes.ChosenUnsafe} mask=0x{slimeRes.SafeActionMask:x}");
        }
        finally
        {
            gw.Shutdown();
        }
    }

    [Fact]
    public void W24_AstraF3_ConvexRampCrestLaunch_AndOverheadRoofUnderpass_MatchLivePhysics()
    {
        // Case A: x=0..192 ramp z=0..128 -> flat crest x=192..240 z=128 -> x=240..336 z=48 -> void.
        // At (160, 0, 141.3709) with v=(270, 0, 180), live physics launches over crest into void -> obs[576] MUST NOT be +1!
        {
            var col = new CollisionWorld();
            col.AddBrush(BuildRampBrush(0f, 192f, -512f, 512f, 0f, 128f, -64f));
            col.AddBrush(Brush.FromBox(new Vector3(192f, -512f, -64f), new Vector3(240f, 512f, 128f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(240f, -512f, -64f), new Vector3(336f, 512f, 48f), SuperContents.Solid));
            col.BuildGrid();
            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(32f, 0f, 48f)),
            });
            gw.Boot("dm");
            try
            {
                NavField field = NavFieldBaker.Bake(col, "w24_f3_crest270", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                Span<float> landing = stackalloc float[NavField.LandingFloats];
                field.SampleLandingAndClearance(new Vector3(160f, 0f, 141.3709f), new Vector3(270f, 0f, 180f),
                    onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 260f, maxSpeed: 360f, Vector3.UnitX, landing);
                Assert.True(landing[0] <= -0.5f, $"Crest 270/180 launches into void; expected obs[576] <= -0.5, got {landing[0]:F2} @ t={landing[1]:F3}");
                _out.WriteLine($"W24 F3 Case A (crest 270/180): obs[576]={landing[0]:F2} t={landing[1]:F3}");
            }
            finally { gw.Shutdown(); }
        }

        // Case B: x=0..192 ramp z=0..128 -> flat plateau x=192..256 z=128 -> x=256..432 z=48 -> void.
        // At (160, 0, 141.3709) with v=(320, 0, 213.333), live physics launches over plateau & terrace into void!
        {
            var col = new CollisionWorld();
            col.AddBrush(BuildRampBrush(0f, 192f, -512f, 512f, 0f, 128f, -64f));
            col.AddBrush(Brush.FromBox(new Vector3(192f, -512f, -64f), new Vector3(256f, 512f, 128f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(256f, -512f, -64f), new Vector3(432f, 512f, 48f), SuperContents.Solid));
            col.BuildGrid();
            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(32f, 0f, 48f)),
            });
            gw.Boot("dm");
            try
            {
                NavField field = NavFieldBaker.Bake(col, "w24_f3_crest320", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                Span<float> landing = stackalloc float[NavField.LandingFloats];
                field.SampleLandingAndClearance(new Vector3(160f, 0f, 141.3709f), new Vector3(320f, 0f, 213.333f),
                    onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 260f, maxSpeed: 360f, Vector3.UnitX, landing);
                _out.WriteLine($"W24 F3 Case B (crest 320/213): obs[576]={landing[0]:F2} t={landing[1]:F3}");
                Assert.True(landing[0] <= -0.5f, $"Crest 320/213 launches over plateau into void; expected obs[576] <= -0.5, got {landing[0]:F2} @ t={landing[1]:F3}");
            }
            finally { gw.Shutdown(); }
        }

        // Case C: x=0..192 ramp z=0..128 + overhead roof x=128..368 z=200..232 over deck x=192..368 z=48.
        // Live player bonks under z=200 roof and lands safely on z=48 -> obs[576] MUST predict +1 (NOT -0.5 wall)!
        {
            var col = new CollisionWorld();
            col.AddBrush(BuildRampBrush(0f, 192f, -512f, 512f, 0f, 128f, -64f));
            col.AddBrush(Brush.FromBox(new Vector3(192f, -512f, -64f), new Vector3(368f, 512f, 48f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(128f, -512f, 200f), new Vector3(368f, 512f, 232f), SuperContents.Solid));
            col.BuildGrid();
            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(32f, 0f, 48f)),
            });
            gw.Boot("dm");
            try
            {
                NavField field = NavFieldBaker.Bake(col, "w24_f3_roof", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
                field.BindCollisionWorld(col);
                Span<float> landing = stackalloc float[NavField.LandingFloats];
                field.SampleLandingAndClearance(new Vector3(160f, 0f, 141.3709f), new Vector3(270f, 0f, 180f),
                    onGround: true, isDucked: false, gravity: 800f, jumpVelocity: 260f, maxSpeed: 360f, Vector3.UnitX, landing);
                _out.WriteLine($"W24 F3 Case C (roof x128..368 z200..232): obs[576]={landing[0]:F2} t={landing[1]:F3}");
                Assert.Equal(1f, landing[0]);
            }
            finally { gw.Shutdown(); }
        }
    }

    [Fact]
    public void W24C_ProgressFilteredSafeMask_ExcludesBrakeAndRetreat_FallsBackOnDeadEnd_ZeroFlips_ZeroAllocs()
    {
        // Arena: Flat deck X in [-512, 512], Y in [-384, 384], Z=0 with a lava pit straight ahead in X in [0, 224], Y in [-128, 128].
        // Route target is on the left flank at (280, 256, 24), so turning left (+Y) around the lava makes strong forward
        // progress while braking (move=0) or retreating (-X) does NOT advance.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-512f, -384f, -64f), new Vector3(512f, 384f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(0f, -128f, -32f), new Vector3(224f, 128f, 32f), SuperContents.Lava));
        col.BuildGrid();

        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(-256f, 0f, 24f)),
        });
        gw.Boot("dm");
        try
        {
            NavField field = NavFieldBaker.Bake(col, "w24c_progress_mask", NavFieldIo.GeometryHash(col), gw.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(gw.Services.EntityTable.All, gw.Warpzones.Zones);
            NavDistanceField routeAdvance = NavDistanceField.Build(field, new Vector3(280f, 256f, 24f));
            var verifier = new NeuralSafetyVerifier();
            Player bot = gw.Clients.ClientConnect(isBot: true, netName: "w24c_bot").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;
            bot.Origin = new Vector3(-128f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(360f, 0f, 0f);
            bot.Angles = Vector3.Zero;
            bot.ViewAngles = Vector3.Zero;
            bot.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
            bot.GroundNormal = Vector3.UnitZ;
            bot.Health = 100f;
            bot.DeadState = DeadFlag.No;
            gw.ServerServices.ServerEntities.LinkPlayer(bot);

            float[] obs = new float[NeuralObservation.Size];
            field.SampleLandingAndClearance(bot.Origin, bot.Velocity, onGround: true, isDucked: false,
                gravity: 800f, jumpVelocity: 270f, maxSpeed: 360f, Vector3.UnitX,
                obs.AsSpan(NeuralObservation.OffLanding, NavField.LandingFloats));

            var straightIntoLava = new NeuralAction { MoveForward = 1f, MoveRight = 0f, Jump = false, WeaponSelect = -1 };
            SafetyVerificationResult full = verifier.Evaluate(
                bot, in straightIntoLava, Vector3.UnitX, obs, field, routeAdvance, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false,
                shortForecastTicks: 40, progressFilteredMask: false);
            SafetyVerificationResult filtered = verifier.Evaluate(
                bot, in straightIntoLava, Vector3.UnitX, obs, field, routeAdvance, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false,
                shortForecastTicks: 40, progressFilteredMask: true);

            Assert.True(full.ChosenUnsafe && full.SafeAlternativeFound);
            Assert.True(filtered.ChosenUnsafe && filtered.SafeAlternativeFound);
            // Filtered mask must be a strict non-empty subset of full mask and exclude Brake (bit 0 and bit 9)!
            Assert.NotEqual(0u, filtered.SafeActionMask);
            Assert.Equal(filtered.SafeActionMask, filtered.SafeActionMask & full.SafeActionMask);
            Assert.Equal(0u, filtered.SafeActionMask & (1u | (1u << ActionSpace.MoveCount)));
            Assert.True(System.Numerics.BitOperations.PopCount(filtered.SafeActionMask) < System.Numerics.BitOperations.PopCount(full.SafeActionMask));

            // Verify 0-flip state-only bit-identity across all unsafe chosen actions!
            uint expected = filtered.SafeActionMask;
            for (int j = 0; j < 2; j++)
            {
                for (int m = 0; m < ActionSpace.MoveCount; m++)
                {
                    (float mf, float mr) = ActionSpace.MoveComponents((byte)m);
                    var act = new NeuralAction { MoveForward = mf, MoveRight = mr, Jump = j != 0, WeaponSelect = -1 };
                    SafetyVerificationResult r = verifier.Evaluate(
                        bot, in act, Vector3.UnitX, obs, field, routeAdvance, features,
                        gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false,
                        shortForecastTicks: 40, progressFilteredMask: true);
                    if (r.ChosenUnsafe)
                        Assert.Equal(expected, r.SafeActionMask);
                }
            }

            // Verify 0 B heap allocations across 32 warmed calls!
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 32; i++)
            {
                _ = verifier.Evaluate(
                    bot, in straightIntoLava, Vector3.UnitX, obs, field, routeAdvance, features,
                    gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false,
                    shortForecastTicks: 40, progressFilteredMask: true);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

            // Dead-end fallback: when target is directly behind the lava wall such that NO safe forward move advances
            // past startDist - 16 (target at (-128, 0, 24) = current pos), progressMask falls back cleanly to full safeMask!
            NavDistanceField routeAtSelf = NavDistanceField.Build(field, new Vector3(-128f, 0f, 24f));
            SafetyVerificationResult fallbackFull = verifier.Evaluate(
                bot, in straightIntoLava, Vector3.UnitX, obs, field, routeAtSelf, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false,
                shortForecastTicks: 40, progressFilteredMask: false);
            SafetyVerificationResult fallbackFiltered = verifier.Evaluate(
                bot, in straightIntoLava, Vector3.UnitX, obs, field, routeAtSelf, features,
                gw.Time, maxSpeed: 360f, worldMinsZ: -512f, isStage12: false,
                shortForecastTicks: 40, progressFilteredMask: true);
            Assert.Equal(fallbackFull.SafeActionMask, fallbackFiltered.SafeActionMask);

            _out.WriteLine($"W24-C progress mask: full=0x{full.SafeActionMask:x5} ({System.Numerics.BitOperations.PopCount(full.SafeActionMask)} bits) -> filtered=0x{filtered.SafeActionMask:x5} ({System.Numerics.BitOperations.PopCount(filtered.SafeActionMask)} bits), dead-end fallback=0x{fallbackFiltered.SafeActionMask:x5}, 0 B allocs");
        }
        finally
        {
            gw.Shutdown();
        }
    }

    [Fact]
    public void LiveMultiBot_NeuralCadenceStaggering_Balances100BotsEvenlyAcross4Ticks_AndPreservesTrainingUnstaggered()
    {
        Cvars.Set("bot_neural_ticks_per_think", "4");
        try
        {
            const float dt = 1f / 64f;
            var field = typeof(BotBrain).GetField("_neuralTicksUntilThink",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(field);

            // (1) Unstaggered (default / TrainingMode, staggerSlot == -1) ALWAYS resets to 0 regardless of time.
            var trainingBrain = new BotBrain(new Player { Team = Teams.Red, Health = 100 });
            foreach (int tick in new[] { 0, 1, 2, 3, 17, 123 })
            {
                trainingBrain.SetNeuralStaggerSlot(-1);
                trainingBrain.ResetNeuralCadence(tick * dt, dt);
                Assert.Equal(0, (int)field!.GetValue(trainingBrain)!);
            }

            // (2) Live multi-bot server (100 bots, slots 0..99) splits EXACTLY 25/25/25/25 across the 4 ticks
            //     for ANY server tick (spawn bursts, map restarts, or simultaneous respawns).
            foreach (int tick in new[] { 0, 1, 2, 3, 17, 123 })
            {
                var laneCounts = new int[4];
                for (int slot = 0; slot < 100; slot++)
                {
                    var brain = new BotBrain(new Player { Team = Teams.Red, Health = 100 });
                    brain.SetNeuralStaggerSlot(slot);
                    brain.ResetNeuralCadence(tick * dt, dt);
                    int wait = (int)field!.GetValue(brain)!;
                    Assert.InRange(wait, 0, 3);
                    laneCounts[wait]++;
                }
                Assert.Equal(new[] { 25, 25, 25, 25 }, laneCounts);
            }
        }
        finally
        {
            Cvars.Set("bot_neural_ticks_per_think", "0");
        }
    }
}
