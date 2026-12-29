using System;
using System.Numerics;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>Exclusive ownership category resolved by <see cref="TraversalController"/> (Wave 15 F3).</summary>
public enum TraversalOwnerMode : byte
{
    Inactive = 0,
    ExpertCombat = 1,
    SettledHold = 2,
    MovementWeapon = 3,
    SpecialMovement = 4,
    BrakingOrRecenter = 5,
    OrdinaryTraversal = 6,
}

/// <summary>
/// Per-locomotor value-type traversal controller state (Wave 15 F3/F4). Strictly value types:
/// zero heap allocations across 100,000+ ticks.
/// </summary>
public struct TraversalState
{
    public bool Active;
    public bool HasView;
    public float YawRate;
    public float PitchRate;
    public float TargetYaw;
    public float TargetPitch;
    public float LastYaw;
    public float LastPitch;
    public float WeaponUntil;
    public float RecoveryUntil;
    public float LastTeleportTime;
    public int LastJumpPadCount;
    public long LastKnockbackCount;
    public Vector3 WorldWish;
    public Vector3 RouteDirection;
    public float StrafeOffset;
    public int StrafeSide;
    public int SideTicks;
    public bool AllowRepeatProjection;

    // Ownership, recovery, pro-strafe, and shadow diagnostic fields (all value types).
    public TraversalOwnerMode OwnerMode;
    public TraversalOwnerMode PrevOwnerMode;
    // OwnerMode still arbitrates movement masks and required-jump exemptions.
    // Only a verified firing window can redirect the camera.
    public bool WeaponCameraActive;
    public bool GroundedFloorShot;
    public int SlowWeaponDecisions;
    public bool WeaponStalled;
    public bool ChainHop;
    public bool PrecisionLaunch;
    public bool SmoothAimConstraint;
    public bool ValidatedWeaponGapActive;
    public bool InRecovery;
    public float RecoveryStartTime;
    public float LastAcceptedAttackFinished;
    public bool ProStrafeDecisionEligible;
    public float CachedMaxSpeed;
    public float CachedMoveMagnitude;
    public float ShadowProposedYaw;
    public float ShadowProposedPitch;
    public Vector3 ShadowProposedMove;
    public float LastTickYawRate;
    public bool HasLastTickYawRate;
    public float DecisionYawAccelNormSum;
    public int DecisionYawAccelNormCount;
    public bool LastDecisionShadowOnly;
    public float ImpulseVetoUntil;
    public bool ImpulseVetoUntilLand;

    // Wave 18 W18-C value-type route corridor & launch safety fields (zero heap allocations).
    public Vector3 RoutePt0;
    public Vector3 RoutePt1;
    public Vector3 RoutePt2;
    public Vector3 RoutePt3;
    public Vector3 RoutePt4;
    public Vector3 RoutePt5;
    public int RoutePtCount;
    public bool RouteRequiresJumpOrTransit;
    public bool RouteRequiresGapJump;
    public bool RouteHasAlignedJumpApproach;
    public bool RouteHereUnreachableOrUnknown;
    public int RequiredGapJumpGraceTicks;
    public int RequiredTransitGraceTicks;
    public Vector3 RequiredGapJumpDir;
    public bool RequiredGapJumpSawAirborne;
    public bool LastRunwaySafe;
    public bool UnsafeHopCancelled;
    public bool ExcludedProStrafe;

    // Wave 22 W22-F3a/F3b value-type climb recovery & immediate-edge safety fields (zero heap allocations).
    public bool ClimbRecoveryActive;
    public bool ClimbRecoveryJump;
    public Vector3 ClimbRecoveryWorldWish;
    public bool ImmediateEdgesOrdinaryWalkOrRamp;
    public bool RouteRequiresImminentClimb;
    public Vector3 ImminentClimbDir;

    // 5-grade Movement skill state (zero heap allocations).
    public int GroundedBhopTicks;
    public int BasicJumpGateCounter;
    public float BasicJumpCooldownUntil;
    public bool SpeedBhopAutoJumped;
    public Vector3 NearRoutePt0;
    public Vector3 NearRoutePt1;
    public bool HasNearRoutePts;
    public int SweepTicks, LaunchTicks;
    public bool Carving;
}

/// <summary>
/// Wave 15 Pillar 2 shared simulation-tick traversal gaze controller (F3) and safe bounded
/// pro-strafejump wish refiner (F4). Runs identically in training, evaluation, and live play
/// across BOTH policy think ticks and repeat simulation ticks with zero per-tick allocations.
/// </summary>
public static class TraversalController
{
    /// <summary>Registered <see cref="Prof.Sample"/> scope name for traversal execution.</summary>
    public const string ProfScopeName = "bot.nn.traversal";

    // F3 integration parameters (astra_wave15_spec.md §F3).
    public const float MaxYawRate = 175f;
    public const float MaxYawAccel = 2400f;
    public const float YawGain = 10f;
    public const float MaxPitchRate = 120f;
    public const float MaxPitchAccel = 1440f;
    public const float PitchGain = 10f;

    // F3 weapon & handoff recovery windows.
    public const float WeaponCommitSeconds = 0.45f;
    public const float WeaponPostFireRecoverySeconds = 0.20f;
    public const float HandoffRecoveryMaxSeconds = 0.75f;
    public const float HandoffRecoveryPitchBandDeg = 25f;
    public const float HandoffRecoveryTargetClampDeg = 15f;
    public const float ImpulseVetoSeconds = 0.35f;

    // F4 / Wave 18 W18-C velocity-relative air-acceleration search & launch safety constants.
    public const float ProStrafeMaxOffsetDeg = 80f;
    public const float ProStrafeStepDeg = 10f;
    public const int ProStrafeHalfSteps = 8; // k = -8..+8 (-80..+80 deg relative to velocity)
    public const float ProStrafeGazeLeadDeg = 28f;
    public const int ProStrafeMinSideTicks = 8;
    public const float ProStrafeMinUrgency = 0.60f;
    public const float ProStrafeMinClearanceQu = 128f;
    public const float ProStrafeMaxHeadingCos = 0.9063078f; // cos(25 deg)
    public const float ProStrafeBrakeDecel = 650f; // conservative braking deceleration -> v^2 / 1300
    public const float ProStrafeReactionSeconds = 0.0625f; // 4 ticks @ 64 Hz
    public const float ProStrafeLateralMarginQu = 64f; // -64, 0, +64 qu corridor lateral envelope
    public const float ProStrafeSampleStepQu = 32f;
    // Grounded/approach takeoff grace window (12 ticks @ 64 Hz = 0.1875 s) preserving verified
    // required-jump/transit takeoff immunity across a brief unreachable gap-rim overhang.
    public const int RequiredJumpRimGraceTicks = 12;

    private const float Rad2Deg = 180f / MathF.PI;
    private const float Deg2Rad = MathF.PI / 180f;

    // Precomputed unit rotations for k = -8..+8 (angle = k * 10 deg, 0 allocs).
    private static readonly float[] StrafeSearchCos = BuildStrafeSearchTable(cos: true);
    private static readonly float[] StrafeSearchSin = BuildStrafeSearchTable(cos: false);

    private static float[] BuildStrafeSearchTable(bool cos)
    {
        var arr = new float[ProStrafeHalfSteps * 2 + 1];
        for (int k = -ProStrafeHalfSteps; k <= ProStrafeHalfSteps; k++)
        {
            float a = (k * ProStrafeStepDeg) * Deg2Rad;
            arr[k + ProStrafeHalfSteps] = cos ? MathF.Cos(a) : MathF.Sin(a);
        }
        return arr;
    }

    // Precomputed fine 4-degree unit rotations (-80..+80 deg) for Pro/Speedrunner air-accel optimizer (0 allocs).
    private const int FineStrafeHalfSteps = 20;
    private const float FineStrafeStepDeg = 4f;
    private static readonly float[] FineStrafeCos = BuildFineStrafeTable(cos: true);
    private static readonly float[] FineStrafeSin = BuildFineStrafeTable(cos: false);

    private static float[] BuildFineStrafeTable(bool cos)
    {
        var arr = new float[FineStrafeHalfSteps * 2 + 1];
        for (int k = -FineStrafeHalfSteps; k <= FineStrafeHalfSteps; k++)
        {
            float a = (k * FineStrafeStepDeg) * Deg2Rad;
            arr[k + FineStrafeHalfSteps] = cos ? MathF.Cos(a) : MathF.Sin(a);
        }
        return arr;
    }

    // Precomputed unit directions for the 24-angle reference air-gain sweep (0 allocs).
    private const int RefSweepCount = 24;
    private static readonly float[] RefSweepCos = BuildSweepTable(cos: true);
    private static readonly float[] RefSweepSin = BuildSweepTable(cos: false);

    private static float[] BuildSweepTable(bool cos)
    {
        var arr = new float[RefSweepCount];
        for (int i = 0; i < RefSweepCount; i++)
        {
            float a = i * (MathF.Tau / RefSweepCount);
            arr[i] = cos ? MathF.Cos(a) : MathF.Sin(a);
        }
        return arr;
    }

    public static bool GazeEnabled => Cvars.FloatOr("bot_neural_traversal_gaze", 0f) != 0f;
    public static bool ProStrafeEnabled => Cvars.FloatOr("bot_neural_pro_strafe", 0f) != 0f;
    public static bool ShadowEnabled => Cvars.FloatOr("bot_neural_traversal_shadow", 0f) != 0f;
    public static bool AnyEnabled => GazeEnabled || ProStrafeEnabled || ShadowEnabled;
    public static bool ClimbRecoveryEnabled => Cvars.FloatOr("bot_neural_climb_recovery", 1f) != 0f;
    public static bool RampJumpGuardEnabled => Cvars.FloatOr("bot_neural_ramp_jump_guard", 1f) != 0f;
    public static float MovementWeaponHopVetoMinSpeed =>
        MathF.Max(0f, Cvars.FloatOr("bot_neural_mw_hop_veto_speed", 320f));

    public static void Reset(ref TraversalState state, Player bot)
    {
        state = default;
        if (bot is not null)
        {
            state.HasView = true;
            state.LastYaw = WrapAngle360(bot.ViewAngles.Y);
            state.LastPitch = Math.Clamp(QMath.NormalizeSignedAngle(bot.ViewAngles.X), -90f, 90f);
            state.LastTeleportTime = bot.LastTeleportTime;
            state.LastJumpPadCount = bot.JumpPadCount;
            state.LastKnockbackCount = bot.PhysicsKnockbackCount;
        }
    }

    /// <summary>Wrap an angle delta strictly into <c>[-180, 180)</c>.</summary>
    public static float WrapAngle180(float deg)
    {
        float wrapped = deg - MathF.Floor((deg + 180f) / 360f) * 360f;
        return wrapped >= 180f ? wrapped - 360f : wrapped;
    }

    /// <summary>Normalize an angle strictly into <c>[0, 360)</c>.</summary>
    public static float WrapAngle360(float deg)
    {
        float w = deg - MathF.Floor(deg / 360f) * 360f;
        return w >= 360f ? 0f : (w < 0f ? w + 360f : w);
    }

    /// <summary>
    /// Acceleration-limited proportional controller with braking-distance protection (spec §F3).
    /// Never snaps to target when remaining error becomes small.
    /// </summary>
    public static float AdvanceAxis(
        float error, ref float rate, float dt,
        float maxRate, float maxAccel, float gain, bool precision = false)
    {
        if (dt <= 0f || !float.IsFinite(error))
            return 0f;

        float brakeRate = MathF.Sqrt(2f * maxAccel * MathF.Abs(error));
        float cap = MathF.Min(maxRate, brakeRate);
        float desired = Math.Clamp(gain * error, -cap, cap);
        // Filter target velocity before slewing to suppress one-decision reversals.
        rate += Math.Clamp((desired - rate) * (precision ? 1f : MathF.Min(1f, 20f * dt)), -maxAccel * dt, maxAccel * dt);
        return rate * dt;
    }

    /// <summary>
    /// Policy-decision step (16 Hz): resolve camera ownership precedence (1..7), compute bounded
    /// traversal yaw/pitch targets, cache authorized world-space wish and F4 pro-strafe eligibility.
    /// </summary>
    public static void BeginDecision(
        ref TraversalState state,
        Player bot,
        in MoveIntent intent,
        in NeuralAction action,
        Vector3 frameForward,
        Vector3 currentView,
        NavField? field,
        float now,
        float maxSpeed,
        bool hasFinalViewOverride,
        bool isCombatTracking,
        bool isSettledHold,
        bool earlyBrakeActive,
        bool recenterActive,
        bool excludeProStrafe,
        MapFeatures? features = null,
        float jumpArcScore = 1f, float forwardClearance = 0f, float continueScore = 0f,
        BotMovementTuning? movementTuning = null)
    {
        using var _prof = Prof.Sample(ProfScopeName);

        state.WeaponCameraActive = false;
        state.GroundedFloorShot = false;
        state.ChainHop = false;
        state.PrecisionLaunch = intent.PrecisionLaunch;
        state.SmoothAimConstraint = intent.SmoothAimConstraint;
        state.DecisionYawAccelNormSum = 0f;
        state.DecisionYawAccelNormCount = 0;
        state.CachedMaxSpeed = maxSpeed;
        state.ExcludedProStrafe = excludeProStrafe;
        state.UnsafeHopCancelled = false;
        state.LastRunwaySafe = false;
        state.ValidatedWeaponGapActive = false;
        state.ClimbRecoveryActive = false;
        state.ClimbRecoveryJump = false;
        state.ClimbRecoveryWorldWish = Vector3.Zero;
        state.ImmediateEdgesOrdinaryWalkOrRamp = false;
        state.RouteRequiresImminentClimb = false;
        state.ImminentClimbDir = Vector3.Zero;

        // Detect external perturbations / discontinuities before computing targets.
        bool discontinuity = AdoptExternalViewAndDiscontinuities(ref state, bot, currentView, now);
        bool impulseVeto = IsImpulseVetoActive(ref state, bot, now);

        // Track genuine accepted movement-weapon shot for the 0.20 s post-fire recovery window.
        Weapon? actualEquipped = BotBrain.ActualEquippedWeapon(bot);
        bool holdingMovementWeapon = NeuralObservation.IsMovementWeapon(actualEquipped);
        WeaponSlotState slotState = bot.WeaponState(new WeaponSlot(0));
        if (holdingMovementWeapon && slotState.AttackFinished > state.LastAcceptedAttackFinished + 1e-4f
            && slotState.AttackFinished > now)
        {
            state.LastAcceptedAttackFinished = slotState.AttackFinished;
            if (intent.WeaponMovementAllowed && !hasFinalViewOverride && !isCombatTracking && !isSettledHold)
                state.WeaponUntil = MathF.Max(state.WeaponUntil, now + WeaponPostFireRecoverySeconds);
        }

        TraversalOwnerMode prevOwner = state.OwnerMode;
        state.PrevOwnerMode = prevOwner;

        // Priority 1: dead / observer.
        if (bot.IsDead || bot.Health <= 0f || bot.IsObserver)
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.Inactive, currentView, cancelWeapon: true);
            return;
        }

        // Live combat tracks immediately. Synthetic aim constraints use the 64 Hz camera below.
        if (!intent.SmoothAimConstraint && (isCombatTracking || (hasFinalViewOverride && !isSettledHold)))
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.ExpertCombat, currentView, cancelWeapon: true);
            return;
        }

        // Priority 3: settled hold.
        if (isSettledHold)
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.SettledHold, currentView, cancelWeapon: true);
            state.TargetYaw = currentView.Y;
            state.TargetPitch = 0f;
            return;
        }

        // Priority 4: movement-weapon preparation or firing.
        bool weaponMovementMask = false;
        bool validatedGapApproach = false;
        Vector3 routeDir = ComputeHorizontalRouteTangent(bot, in intent, currentView, out bool hasDirectionalGoal);
        if (movementTuning is { Grade: BotMovementGrade.Speedrunner } && field != null
            && intent.PrecomputedRibbonPoints is { Length: >= 2 } ribbon && !intent.StopAtGoal)
        {
            // The shortest path can hug an inside rail. Aim down the middle of the
            // available width so a strafe has room on both sides of that path.
            Vector3 centre = CentreOfRunway(field, ribbon[0], routeDir) - bot.Origin;
            centre.Z = 0;
            if (Vector3.Dot(centre, routeDir) > 96) routeDir = QMath.Normalize(centre);
        }
        float forwardSpeed = Vector3.Dot(routeDir, bot.Velocity);
        if (forwardSpeed > 64f || !intent.WeaponMovementAllowed)
            state.SlowWeaponDecisions = 0;
        else if (prevOwner == TraversalOwnerMode.MovementWeapon && forwardSpeed < 24f)
            state.SlowWeaponDecisions++;
        state.WeaponStalled = state.SlowWeaponDecisions >= 4;
        if (intent.WeaponMovementAllowed && !state.WeaponStalled)
        {
            Weapon? requested = NeuralObservation.MovementWeaponAt(action.WeaponSelect);
            bool genuineSwitch = requested is not null
                && bot.OwnedWeaponSet.Has(requested)
                && !ReferenceEquals(requested, actualEquipped);
            if (genuineSwitch)
                state.WeaponUntil = MathF.Max(state.WeaponUntil, now + WeaponCommitSeconds);

            Weapon? effectiveWeapon = genuineSwitch ? requested : actualEquipped;
            bool firingMovement = (holdingMovementWeapon || genuineSwitch)
                && (action.Attack1 || (action.Attack2 && IsEffectiveMovementSecondary(bot, effectiveWeapon)));
            if (firingMovement && intent.WeaponFireReady)
                state.WeaponUntil = MathF.Max(state.WeaponUntil, now + WeaponPostFireRecoverySeconds);

            bool floorShot = intent.WeaponGapLaunch && bot.OnGround && action.Attack1
                && (ReferenceEquals(actualEquipped, NeuralObservation.MovementWeaponAt(0))
                    || ReferenceEquals(actualEquipped, NeuralObservation.MovementWeaponAt(2)));
            validatedGapApproach = intent.WeaponGapLaunch || IsValidatedWeaponGapApproach(bot, in intent, field);
            state.WeaponCameraActive = validatedGapApproach && holdingMovementWeapon
                && !genuineSwitch && firingMovement && intent.WeaponFireReady && !intent.WeaponSwitchPending
                && Inventory.ClientHasWeapon(bot, actualEquipped, andAmmo: true, complain: false)
                && (action.Jump || intent.EffectiveJumpHeld || floorShot) && forwardSpeed >= 96f
                && !intent.DetourActive && !intent.StopAtGoal && bot.WaterLevel == 0
                && bot.LadderEntity is null && !bot.UsingJetpack && !impulseVeto
                && field != null && field.TrySampleBelow(bot.Origin, out FloorSpan floor)
                && floor.Has(NavContent.Standable) && !floor.Has(NavContent.Void | NavContent.Harmful | NavContent.Lethal)
                && bot.Origin.Z - floor.FloorZ < 72f
                && IsSafeCorridorSample(field, bot.Origin.X - 32f * routeDir.X,
                    bot.Origin.Y - 32f * routeDir.Y, floor.FloorZ, bot.Maxs.Z - bot.Mins.Z, out _);
            state.GroundedFloorShot = state.WeaponCameraActive && floorShot;
            weaponMovementMask = genuineSwitch
                || firingMovement
                || intent.WeaponCommitActive
                || now < state.WeaponUntil
                || validatedGapApproach;
        }
        else
        {
            state.WeaponUntil = 0f;
        }

        state.ValidatedWeaponGapActive = validatedGapApproach;

        // Priority 5: swimming, ladder, jetpack (3D pitch-coupled physics), and instantaneous warp/pad/knockback
        // launch discontinuity ticks. Airborne flight AFTER a jump-pad launch retains smooth bounded gaze control
        // (so bots never stare at the ceiling on jump pads) while F4 pro-strafe and F5 ordinary speed stay excluded.
        bool specialMovement = bot.WaterLevel >= 2
            || (bot.Flags & EntFlags.WaterJump) != 0
            || bot.LadderEntity is not null
            || bot.UsingJetpack
            || discontinuity;

        // Priority 6: local braking or guarded recenter.
        bool brakingMode = earlyBrakeActive
            || recenterActive
            || (intent.StopAtGoal && BotBrain.IsInsideLocalStopZone(bot.Origin, intent.GoalPos, field));

        TraversalOwnerMode newMode = specialMovement ? TraversalOwnerMode.SpecialMovement
            : weaponMovementMask ? TraversalOwnerMode.MovementWeapon
            : brakingMode
            ? TraversalOwnerMode.BrakingOrRecenter
            : TraversalOwnerMode.OrdinaryTraversal;

        // Arm bounded handoff recovery whenever pitch starts outside the ±25° band (returning from expert
        // combat, movement-weapon, special-movement, inactive ownership, or external angle perturbation).
        float curPitch = Math.Clamp(QMath.NormalizeSignedAngle(currentView.X), -90f, 90f);
        if (!state.InRecovery && MathF.Abs(curPitch) > HandoffRecoveryPitchBandDeg)
        {
            state.InRecovery = true;
            state.RecoveryStartTime = now;
            state.RecoveryUntil = now + HandoffRecoveryMaxSeconds;
        }
        else if (state.InRecovery && MathF.Abs(curPitch) <= HandoffRecoveryPitchBandDeg)
        {
            state.InRecovery = false;
        }

        if (prevOwner != newMode)
            state.HasLastTickYawRate = false;

        state.OwnerMode = newMode;
        state.Active = true;

        // Compute horizontal route tangent (0.65 near + 0.35 far; fallback goal -> velocity -> current yaw).
        state.RouteDirection = routeDir;
        CacheRouteCorridor(ref state, bot, in intent, field);
        if (movementTuning is { Grade: BotMovementGrade.Speedrunner } && state.RoutePtCount >= 2 && field != null)
        {
            state.RoutePt1 = CentreOfRunway(field, state.RoutePt1, routeDir);
            if (state.RoutePtCount >= 3)
            {
                Vector3 forward = state.RoutePt2 - state.RoutePt1;
                forward.Z = 0;
                if (forward.LengthSquared() > 64 * 64)
                    state.RoutePt2 = CentreOfRunway(field, state.RoutePt2, QMath.Normalize(forward));
            }
        }
        float routeYaw = WrapAngle360(MathF.Atan2(routeDir.Y, routeDir.X) * Rad2Deg);

        float u = Math.Clamp(action.YawDelta / NeuralAction.MaxYawRate, -1f, 1f);
        // A stop benefits from more direct heading corrections than a long through-route.
        if (!intent.PrecisionLaunch)
            u *= intent.StopAtGoal ? 0.35f : 0.12f;

        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        float curYaw = WrapAngle360(currentView.Y);

        if (intent.SmoothAimConstraint)
        {
            state.TargetYaw = WrapAngle360(intent.RequiredAimAngles.Y);
            state.TargetPitch = Math.Clamp(QMath.NormalizeSignedAngle(intent.RequiredAimAngles.X), -22f, 22f);
        }
        else if (!hasDirectionalGoal && !intent.PrecisionLaunch)
        {
            state.TargetYaw = WrapAngle360(curYaw + action.YawDelta);
            state.TargetPitch = 0f;
        }
        else if (state.WeaponCameraActive)
        {
            // A grounded blaster launch can be the jump itself. The attack is consumed on
            // this tick, so aim straight down without turning the camera through a half-spin.
            state.TargetYaw = state.GroundedFloorShot ? curYaw : WrapAngle360(routeYaw + 180f);
            state.TargetPitch = state.GroundedFloorShot ? 90f : 58f;
        }
        else if (brakingMode)
        {
            if (xySpeed > 180f)
            {
                float velYaw = WrapAngle360(MathF.Atan2(bot.Velocity.Y, bot.Velocity.X) * Rad2Deg);
                state.TargetYaw = WrapAngle360(velYaw + 0.65f * WrapAngle180(routeYaw - velYaw));
            }
            else
            {
                state.TargetYaw = hasDirectionalGoal ? routeYaw : curYaw;
            }
            state.TargetPitch = 0f;
        }
        else
        {
            if (xySpeed > 180f)
            {
                float velYaw = WrapAngle360(MathF.Atan2(bot.Velocity.Y, bot.Velocity.X) * Rad2Deg);
                if (bot.OnGround)
                {
                    float groundBase = velYaw + 0.65f * WrapAngle180(routeYaw - velYaw);
                    state.TargetYaw = WrapAngle360(groundBase + 25f * u);
                }
                else
                {
                    float airBase = velYaw + 0.20f * WrapAngle180(routeYaw - velYaw);
                    float airOffset = Math.Clamp(WrapAngle180(airBase - velYaw) + 60f * u, -60f, 60f);
                    state.TargetYaw = WrapAngle360(velYaw + airOffset);
                }
            }
            else if (bot.OnGround && !hasDirectionalGoal && xySpeed < 12f)
            {
                state.TargetYaw = curYaw;
            }
            else
            {
                state.TargetYaw = WrapAngle360(routeYaw + 25f * u);
            }

            float terrainPitch = ComputeTerrainPitch(bot.Origin, in intent, !bot.OnGround);
            state.TargetPitch = intent.PrecisionLaunch
                ? Math.Clamp(terrainPitch + 15f * Math.Clamp(action.PitchDelta / NeuralAction.MaxPitchRate, -1f, 1f), -20f, 22f)
                : terrainPitch;
            if (state.InRecovery)
                state.TargetPitch = Math.Clamp(state.TargetPitch, -HandoffRecoveryTargetClampDeg, HandoffRecoveryTargetClampDeg);
        }

        // Cache authorized world-space wish direction and magnitude (exact match to ActionSpace.ToMoveValues).
        float fx = frameForward.X, fy = frameForward.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; } else { fx /= flen; fy /= flen; }
        Vector3 worldWish = new(
            fx * action.MoveForward + fy * action.MoveRight,
            fy * action.MoveForward - fx * action.MoveRight,
            0f);
        // Correct a dangerous off-axis drift by steering the velocity back toward the
        // verified near corridor. Keep aligned gap launches and transit under policy control.
        if (ProStrafeEnabled && !intent.PrecisionLaunch && !excludeProStrafe && !impulseVeto
            && !intent.StopAtGoal && !brakingMode && !specialMovement && !state.WeaponCameraActive
            && !state.ValidatedWeaponGapActive && !state.RouteRequiresJumpOrTransit
            && !state.RouteRequiresGapJump && !state.RouteRequiresImminentClimb
            && !state.RouteHereUnreachableOrUnknown && intent.ProjectedLandingDanger
            && xySpeed > 180f && forwardSpeed < 0.96f * xySpeed && field != null)
        {
            Vector3 near = intent.CorridorA - bot.Origin;
            near.Z = 0;
            if (near.LengthSquared() > 64f)
            {
                near = Vector3.Normalize(near);
                Vector3 correction = near * maxSpeed - new Vector3(bot.Velocity.X, bot.Velocity.Y, 0f);
                if (correction.LengthSquared() > 64f && IsSafeCorridorSample(field,
                    bot.Origin.X + near.X * 64f, bot.Origin.Y + near.Y * 64f,
                    field.GroundHeight(bot.Origin, bot.Origin.Z - 24f), bot.Maxs.Z - bot.Mins.Z, out _))
                    worldWish = Vector3.Normalize(correction);
            }
        }
        // Once the policy repeatedly misses a recovery waypoint, commit to the
        // hull-checked escape for a short ground step instead of grinding the wall.
        if (ProStrafeEnabled && !excludeProStrafe && !impulseVeto && !specialMovement && !brakingMode
            && !state.WeaponCameraActive && !intent.StopAtGoal && bot.OnGround && field != null
            && (state.WeaponStalled || (intent.DetourActive && intent.NoProgressDecisions >= 32)))
        {
            Vector3 escape = intent.DetourActive ? intent.GoalPos - bot.Origin : intent.CorridorA - bot.Origin;
            escape.Z = 0f;
            float dist = escape.Length();
            if (dist > 16f && BotBrain.IsSafeRecenterStep(bot, escape, MathF.Min(80f, dist), field, features))
                worldWish = escape / dist;
        }
        if (movementTuning is { Grade: BotMovementGrade.Speedrunner } && action.MoveForward == 1
            && !intent.StopAtGoal && !specialMovement && !intent.DetourActive && !intent.ProjectedLandingDanger
            && Vector3.Dot(worldWish, routeDir) > 0.80f)
            worldWish = routeDir;
        state.WorldWish = worldWish;
        state.CachedMoveMagnitude = MathF.Sqrt(worldWish.X * worldWish.X + worldWish.Y * worldWish.Y);

        // Lead into the commanded strafe, without staring sideways or oscillating with the keys.
        // A pure sideways command uses the slower strafe-only air acceleration parameters.
        if (!intent.PrecisionLaunch && !intent.SmoothAimConstraint && !state.WeaponCameraActive && !brakingMode && !specialMovement
            && !bot.OnGround && xySpeed > 260f && forwardSpeed >= 0.75f * xySpeed
            && state.CachedMoveMagnitude > 0.1f && !excludeProStrafe && ProStrafeEnabled)
        {
            float velYaw = MathF.Atan2(bot.Velocity.Y, bot.Velocity.X) * Rad2Deg;
            float wishYaw = MathF.Atan2(worldWish.Y, worldWish.X) * Rad2Deg;
            float lead = Math.Clamp(WrapAngle180(wishYaw - velYaw) * 0.65f, -35f, 35f);
            if (intent.RecentLegChange > 0f)
                lead *= 1f - Math.Clamp(intent.RecentLegChange, 0f, 1f);
            state.TargetYaw = WrapAngle360(velYaw + lead);
        }

        // Never reintroduce masked movement during early brake or recenter on repeat ticks.
        state.AllowRepeatProjection = !earlyBrakeActive && !recenterActive && state.CachedMoveMagnitude > 1e-4f;

        // Evaluate F4 / W18-C safe pro-strafe eligibility at decision boundary (re-checked dynamically every tick).
        bool moveTuningActive = movementTuning.HasValue;
        bool passiveWeapon = newMode == TraversalOwnerMode.MovementWeapon && !state.WeaponCameraActive
            && !state.ValidatedWeaponGapActive
            && (moveTuningActive || (!action.Attack1 && !action.Attack2));
        bool allowCombatBhop = moveTuningActive && movementTuning!.Value.EnableProStrafe && newMode == TraversalOwnerMode.ExpertCombat;
        bool strafeOwnerOk = newMode == TraversalOwnerMode.OrdinaryTraversal
            || allowCombatBhop
            || (moveTuningActive && passiveWeapon);

        state.ProStrafeDecisionEligible = !excludeProStrafe
            && !impulseVeto
            && strafeOwnerOk
            && !action.Crouch
            && !bot.IsDucked
            && state.CachedMoveMagnitude > 0.1f
            && (moveTuningActive
                ? EvaluateLiveGradedMovementSafety(ref state, bot, in intent, field, worldWish, routeDir, movementTuning!.Value)
                : EvaluateProStrafeDecisionSafety(ref state, bot, in intent, field, worldWish, routeDir, action.Jump));

        // A verified arc and clearance allow gentle bends while retaining the full
        // velocity, hull, landing and braking checks. Never accelerate into a stop.
        if (!moveTuningActive && !intent.PrecisionLaunch && !excludeProStrafe && !impulseVeto
            && (newMode == TraversalOwnerMode.OrdinaryTraversal || passiveWeapon)
            && !action.Crouch && !bot.IsDucked && forwardSpeed > 260f
            && forwardSpeed >= (intent.CarryingFlag ? 0.85f : 0.90f) * xySpeed
            && (bot.OnGround ? jumpArcScore : continueScore) >= 0.5f && forwardClearance >= 0.65f
            && !state.RouteRequiresJumpOrTransit && !state.RouteRequiresGapJump
            && !state.RouteRequiresImminentClimb && !intent.StopAtGoal
            && Vector3.DistanceSquared(bot.Origin, intent.GoalPos) > 384f * 384f)
        {
            state.ProStrafeDecisionEligible = state.ProStrafeDecisionEligible || EvaluateProStrafeDecisionSafetyCore(
                ref state, bot, in intent, field, routeDir, checkWorldWish: true, worldWish,
                jumpCommanded: true, assumeNextJumpIfAirborne: false, gentleBend: true);
            state.ChainHop = bot.OnGround && !passiveWeapon && state.ProStrafeDecisionEligible;
        }

        if (!state.ProStrafeDecisionEligible)
        {
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
        }

        // Wave 22 W22-F3a: landing-validated climb-restricted stagnant recovery.
        // Strictly gated on sustained stagnation (>= 32 decisions) or prolonged no-progress (>= 96 decisions),
        // no active detour, !StopAtGoal, grounded ordinary traversal without active weapon fire or special
        // traversal, a connected upward single-cell climb edge (forwardDz > StepHeight) within the next 6
        // single-cell NavDistanceField successors, AND a 0 B physical landing safety check.
        if (ProStrafeEnabled
            && ClimbRecoveryEnabled
            && !excludeProStrafe
            && !impulseVeto
            && newMode == TraversalOwnerMode.OrdinaryTraversal
            && !intent.DetourActive
            && !intent.StopAtGoal
            && intent.Route is not null
            && field is not null
            && (intent.StagnantDecisions >= 32 || intent.NoProgressDecisions >= 96)
            && bot.OnGround
            && !bot.IsDead
            && bot.Health > 0f
            && !action.Attack1
            && !action.Attack2
            && bot.WaterLevel == 0
            && (bot.Flags & EntFlags.WaterJump) == 0
            && bot.LadderEntity is null
            && !bot.UsingJetpack
            && bot.JumpPadCount == 0
            && !isCombatTracking
            && !isSettledHold
            && !earlyBrakeActive
            && !recenterActive
            && !hasFinalViewOverride
            && (features is null || !NavDistanceField.IsInsideValidatedTransit(field, bot.Origin, features))
            && intent.Route.TryFindUpcomingSingleCellClimbEdge(bot.Origin, maxHops: 6,
                out int climbHop, out Vector3 climbTargetPos, out _))
        {
            Vector3 steerPt = intent.Route.PointAlongRoute(bot.Origin, 64f);
            Vector3 toSteer = new(steerPt.X - bot.Origin.X, steerPt.Y - bot.Origin.Y, 0f);
            float steerLenSq = toSteer.LengthSquared();
            if (steerLenSq < 64f)
            {
                toSteer = new Vector3(climbTargetPos.X - bot.Origin.X, climbTargetPos.Y - bot.Origin.Y, 0f);
                steerLenSq = toSteer.LengthSquared();
            }

            if (steerLenSq >= 16f)
            {
                Vector3 steerDir = toSteer * (1f / MathF.Sqrt(steerLenSq));
                float cdx = climbTargetPos.X - bot.Origin.X;
                float cdy = climbTargetPos.Y - bot.Origin.Y;
                float climbDistSq = cdx * cdx + cdy * cdy;
                bool imminentClimb = climbHop <= 2 && climbDistSq <= 80f * 80f;

                if (IsClimbRecoveryLandingSafe(bot, field, features, in state, steerDir, climbTargetPos,
                        imminentClimb, maxSpeed, jumpArcScore))
                {
                    state.ClimbRecoveryActive = true;
                    state.ClimbRecoveryJump = imminentClimb;
                    state.ClimbRecoveryWorldWish = steerDir;
                    state.WorldWish = steerDir;
                    state.CachedMoveMagnitude = 1f;
                    state.AllowRepeatProjection = true;
                    state.ProStrafeDecisionEligible = false;
                    state.StrafeOffset = 0f;
                    state.StrafeSide = 0;
                    state.SideTicks = 0;
                    if (imminentClimb)
                    {
                        Vector3 climbDir = climbDistSq >= 16f
                            ? new Vector3(cdx / MathF.Sqrt(climbDistSq), cdy / MathF.Sqrt(climbDistSq), 0f)
                            : steerDir;
                        state.RouteRequiresImminentClimb = true;
                        state.ImminentClimbDir = climbDir;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Per-simulation-tick integration (64 Hz — runs on tick 0 inside <see cref="NeuralLocomotor.Think"/>
    /// AND on repeat ticks 1..3 inside <see cref="BotBrain.ThinkProduce"/>).
    /// </summary>
    public static void AdvanceTick(
        ref TraversalState state,
        Player bot,
        NavField? field,
        float dt,
        float now,
        float maxSpeed,
        bool gazeEnabled,
        bool proStrafeEnabled,
        bool shadowEnabled,
        bool preserveMaskedMove,
        ref Vector3 viewAngles,
        ref Vector3 moveValues)
    {
        bool dummyJump = false;
        AdvanceTick(ref state, bot, field, dt, now, maxSpeed, gazeEnabled, proStrafeEnabled,
            shadowEnabled, preserveMaskedMove, ref viewAngles, ref moveValues, ref dummyJump, features: null);
    }

    /// <summary>
    /// Per-simulation-tick integration (64 Hz) including Wave 18 W18-C velocity-relative pro-strafe
    /// wish search, mandatory launch/braking safety envelope, and effective unsafe optional hop cancellation.
    /// </summary>
    public static void AdvanceTick(
        ref TraversalState state,
        Player bot,
        NavField? field,
        float dt,
        float now,
        float maxSpeed,
        bool gazeEnabled,
        bool proStrafeEnabled,
        bool shadowEnabled,
        bool preserveMaskedMove,
        ref Vector3 viewAngles,
        ref Vector3 moveValues,
        ref bool buttonJump,
        MapFeatures? features = null,
        BotMovementTuning? movementTuning = null,
        float weaponPitchLimit = 0f)
    {
        using var _prof = Prof.Sample(ProfScopeName);

        bool hasMoveTuning = movementTuning.HasValue;
        BotMovementTuning mt = movementTuning ?? default;
        bool applyGaze = gazeEnabled;
        bool applyStrafe = proStrafeEnabled && !preserveMaskedMove;
        state.LastDecisionShadowOnly = shadowEnabled && !applyGaze && !applyStrafe;
        state.UnsafeHopCancelled = false;
        state.SpeedBhopAutoJumped = false;
        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        if (!bot.OnGround || xySpeed < 120f) state.LaunchTicks = 0;

        // Adopt external perturbations (damage shake, teleporter, pad, knockback) first.
        bool discontinuity = AdoptExternalViewAndDiscontinuities(ref state, bot, viewAngles, now);
        bool impulseVeto = IsImpulseVetoActive(ref state, bot, now);
        bool combatMovementOnly = !discontinuity
            && hasMoveTuning
            && state.OwnerMode == TraversalOwnerMode.ExpertCombat
            && !preserveMaskedMove
            && state.AllowRepeatProjection;
        if (discontinuity || state.OwnerMode == TraversalOwnerMode.Inactive
            || (state.OwnerMode == TraversalOwnerMode.ExpertCombat && !combatMovementOnly))
        {
            if (discontinuity)
            {
                state.WeaponCameraActive = false;
                if (applyGaze && state.OwnerMode != TraversalOwnerMode.ExpertCombat)
                    viewAngles.X = Math.Clamp(QMath.NormalizeSignedAngle(viewAngles.X), -22f, MathF.Max(22f, weaponPitchLimit));
                state.YawRate = 0f;
                state.PitchRate = 0f;
                state.StrafeOffset = 0f;
                state.StrafeSide = 0;
                state.SideTicks = 0;
            }
            state.LastRunwaySafe = false;
            state.ShadowProposedYaw = WrapAngle360(viewAngles.Y);
            state.ShadowProposedPitch = Math.Clamp(QMath.NormalizeSignedAngle(viewAngles.X), -90f, 90f);
            state.ShadowProposedMove = moveValues;
            state.LastYaw = state.ShadowProposedYaw;
            state.LastPitch = state.ShadowProposedPitch;
            state.HasView = true;
            return;
        }
        if (combatMovementOnly)
        {
            // During active combat on live graded bots, never override ExpertCombat's camera — only run
            // safe graded bunnyhopping and air-strafe movement projected onto the combat view!
            applyGaze = false;
        }

        if (state.WeaponCameraActive && (Vector3.Dot(state.RouteDirection, bot.Velocity) < 24f
            || !bot.OnGround && bot.Velocity.Z < -32f))
        {
            state.WeaponCameraActive = false;
            state.TargetYaw = viewAngles.Y;
            state.TargetPitch = 0f;
        }

        // Pre-check pro-strafe airborne runway eligibility so smooth human gaze can lead gently into the
        // optimal strafe side (while remaining strictly bounded by 175 deg/s, 2,400 deg/s^2, and +/-45 deg route cone).
        bool tickStrafeCandidate = (proStrafeEnabled || shadowEnabled)
            && !preserveMaskedMove
            && state.AllowRepeatProjection
            && !impulseVeto
            && !state.ExcludedProStrafe
            && state.ProStrafeDecisionEligible
            && !bot.OnGround
            && !bot.IsDucked
            && bot.WaterLevel == 0
            && (bot.Flags & EntFlags.WaterJump) == 0
            && bot.LadderEntity is null
            && !bot.UsingJetpack
            && bot.JumpPadCount == 0
            && bot.GroundEntity is null
            && state.CachedMoveMagnitude > 0.1f
            && xySpeed > 180f;

        float lateralMargin = hasMoveTuning ? mt.CorridorLateralMarginQu : ProStrafeLateralMarginQu;
        float minClearance = hasMoveTuning ? mt.MinCorridorClearanceQu : ProStrafeMinClearanceQu;

        bool runwaySafe = false;
        bool passiveWeaponTick = hasMoveTuning && state.OwnerMode == TraversalOwnerMode.MovementWeapon
            && !state.WeaponCameraActive && !state.ValidatedWeaponGapActive;
        bool bhopOwnerOk = state.OwnerMode == TraversalOwnerMode.OrdinaryTraversal
            || combatMovementOnly || passiveWeaponTick;
        if (tickStrafeCandidate)
        {
            runwaySafe = hasMoveTuning
                ? IsLiveGradedRunwaySafe(bot, field, in state, xySpeed, mt)
                : IsRunwayAndLandingEnvelopeSafe(
                    bot, field, in state, xySpeed, assumeJumpIfGrounded: false,
                    lateralMarginQu: lateralMargin, minClearanceQu: minClearance);
            state.LastRunwaySafe = runwaySafe;
        }
        else if (bhopOwnerOk
                 && state.ProStrafeDecisionEligible
                 && bot.OnGround
                 && !impulseVeto
                 && field is not null)
        {
            // Keep LastRunwaySafe current on grounded ticks (fixing the grounded ballistic airtime gap
            // when a hop is imminent) so reward shaping and launch checks never read stale state.
            state.LastRunwaySafe = hasMoveTuning
                ? IsLiveGradedRunwaySafe(bot, field, in state, MathF.Max(xySpeed, maxSpeed), mt)
                : IsRunwayAndLandingEnvelopeSafe(
                    bot, field, in state, MathF.Max(xySpeed, maxSpeed), assumeJumpIfGrounded: buttonJump || xySpeed > 180f,
                    lateralMarginQu: lateralMargin, minClearanceQu: minClearance);
        }
        else
        {
            state.LastRunwaySafe = false;
        }

        // ---- F3 tick-rate camera integration (smooth human mouse; graded up to 320 deg/s for Speedrunner) ----
        float curYaw = WrapAngle360(viewAngles.Y);
        float curPitch = Math.Clamp(QMath.NormalizeSignedAngle(viewAngles.X), -90f, 90f);
        float effMaxYawRate = hasMoveTuning ? mt.StrafeMaxYawRate : MaxYawRate;
        float effMaxYawAccel = hasMoveTuning ? mt.StrafeMaxYawAccel : MaxYawAccel;
        float effGazeLead = hasMoveTuning ? mt.StrafeGazeLeadDeg : ProStrafeGazeLeadDeg;
        float maxRouteCone = hasMoveTuning && mt.Grade >= BotMovementGrade.Pro ? 55f : 45f;

        float effectiveTargetYaw = state.TargetYaw;
        bool runner = mt.EnableFineStrafeSearch && applyGaze && applyStrafe && bhopOwnerOk
            && !state.SmoothAimConstraint && !state.ExcludedProStrafe && !impulseVeto
            && state.AllowRepeatProjection && !state.RouteRequiresGapJump && !state.RouteRequiresJumpOrTransit
            && !state.RouteRequiresImminentClimb && !state.WeaponCameraActive && !bot.IsDucked
            && bot.WaterLevel == 0 && bot.LadderEntity == null && !bot.UsingJetpack;
        bool launch = runner && bot.OnGround && state.LastRunwaySafe && xySpeed < 355f && state.LaunchTicks < 4;
        if (launch) state.LaunchTicks++;
        bool sweep = runner && (launch || tickStrafeCandidate && runwaySafe);
        bool carve = false;
        if (runner && xySpeed > 260 && state.RoutePtCount >= 2)
        {
            // Aim along the next segment, not the chord through the inside rail.
            Vector3 near = state.RouteDirection * 180;
            Vector3 lead = state.RoutePt1 - bot.Origin - near * 0.75f;
            float bend = WrapAngle180((MathF.Atan2(lead.Y, lead.X)
                - MathF.Atan2(bot.Velocity.Y, bot.Velocity.X)) * Rad2Deg);
            Vector3 next = state.RoutePt2 - state.RoutePt1;
            float upcoming = state.RoutePtCount >= 3 && next.X * next.X + next.Y * next.Y > 96 * 96
                ? WrapAngle180((MathF.Atan2(next.Y, next.X) - MathF.Atan2(bot.Velocity.Y, bot.Velocity.X)) * Rad2Deg)
                : bend;
            carve = (MathF.Abs(bend) > (state.Carving ? 6 : 18)
                || MathF.Abs(upcoming) is > 18 and < 105) && MathF.Abs(bend) < 85
                && lead.X * lead.X + lead.Y * lead.Y > 96 * 96;
            if (carve)
            {
                float velocityYaw = MathF.Atan2(bot.Velocity.Y, bot.Velocity.X) * Rad2Deg;
                effectiveTargetYaw = velocityYaw + Math.Clamp(bend * 0.75f + upcoming * 0.25f, -36, 36);
                sweep = false;
            }
        }
        state.Carving = carve;
        if (sweep)
        {
            float routeYaw = MathF.Atan2(state.RouteDirection.Y, state.RouteDirection.X) * Rad2Deg;
            float velYaw = xySpeed > 100 ? MathF.Atan2(bot.Velocity.Y, bot.Velocity.X) * Rad2Deg : routeYaw;
            int side = state.SweepTicks < 24 ? 1 : -1;
            state.SweepTicks = (state.SweepTicks + 1) % 48;
            effectiveTargetYaw = routeYaw + Math.Clamp(WrapAngle180(velYaw - routeYaw) + side * effGazeLead,
                -effGazeLead, effGazeLead);
        }
        else if (!carve && applyGaze && applyStrafe && tickStrafeCandidate && runwaySafe && !state.SmoothAimConstraint)
        {
            Vector3 routeDir = state.RouteDirection;
            float routeYaw = WrapAngle360(MathF.Atan2(routeDir.Y, routeDir.X) * Rad2Deg);
            float velYaw = WrapAngle360(MathF.Atan2(bot.Velocity.Y, bot.Velocity.X) * Rad2Deg);
            float velVsRoute = WrapAngle180(routeYaw - velYaw);
            if (hasMoveTuning && mt.EnableCornerAirControl && MathF.Abs(velVsRoute) > 18f)
            {
                // Approaching/rounding a corner: aim smoothly along routeYaw so pure-W CPM AirControl
                // bends high-speed momentum cleanly around the hallway turn like a human player!
                effectiveTargetYaw = routeYaw;
            }
            else
            {
                int leadSide = state.StrafeSide != 0 ? state.StrafeSide : (velVsRoute >= 0f ? 1 : -1);
                float leadYaw = WrapAngle360(velYaw + effGazeLead * leadSide);
                float relRoute = Math.Clamp(WrapAngle180(leadYaw - routeYaw), -maxRouteCone, maxRouteCone);
                effectiveTargetYaw = WrapAngle360(routeYaw + relRoute);
            }
        }

        float yawRate = state.YawRate;
        float pitchRate = state.PitchRate;
        float yawError = WrapAngle180(effectiveTargetYaw - curYaw);
        bool pitchRecovering = !state.WeaponCameraActive
            && (state.InRecovery || MathF.Abs(curPitch) > HandoffRecoveryPitchBandDeg);
        float effectiveTargetPitch = pitchRecovering
            ? Math.Clamp(state.TargetPitch, -HandoffRecoveryTargetClampDeg, HandoffRecoveryTargetClampDeg)
            : state.TargetPitch;
        float pitchError = effectiveTargetPitch - curPitch;

        // Keep a small quiet zone around the sightline. Taper the error continuously at its edge.
        bool strafeLead = sweep || carve || state.PrecisionLaunch || (tickStrafeCandidate && runwaySafe && !state.SmoothAimConstraint);
        if (!strafeLead && !state.SmoothAimConstraint)
        {
            yawError -= Math.Clamp(yawError, -5f, 5f);
            pitchError -= Math.Clamp(pitchError, -1.8f, 1.8f);
        }
        float dyaw = AdvanceAxis(yawError, ref yawRate, dt, effMaxYawRate, effMaxYawAccel,
            sweep || carve ? 14f : strafeLead || state.SmoothAimConstraint ? YawGain : 7f, strafeLead);
        float dpitch = AdvanceAxis(pitchError, ref pitchRate, dt, MaxPitchRate, MaxPitchAccel,
            state.PrecisionLaunch || pitchRecovering ? PitchGain : 5f, state.PrecisionLaunch);

        float proposedYaw = WrapAngle360(curYaw + dyaw);
        float proposedPitch = Math.Clamp(curPitch + dpitch, -22f,
            MathF.Max(weaponPitchLimit, state.WeaponCameraActive ? 58f : 22f));
        if (state.WeaponCameraActive && state.GroundedFloorShot)
            proposedPitch = 90f;
        // External damage / forced view changes already outside the band must slew back
        // without a one-frame snap. Neural commands cannot create that initial condition.
        if (curPitch < -22f && curPitch >= -45f && state.InRecovery && state.PrevOwnerMode != TraversalOwnerMode.ExpertCombat)
            proposedPitch = curPitch + MathF.Max(0f, dpitch);

        state.ShadowProposedYaw = proposedYaw;
        state.ShadowProposedPitch = proposedPitch;

        if (applyGaze)
        {
            state.YawRate = yawRate;
            state.PitchRate = pitchRate;
            viewAngles = new Vector3(proposedPitch, proposedYaw, 0f);
            state.LastYaw = proposedYaw;
            state.LastPitch = proposedPitch;
            state.HasView = true;

            if (state.HasLastTickYawRate && dt > 1e-6f)
            {
                float yawAccel = (yawRate - state.LastTickYawRate) / dt;
                state.DecisionYawAccelNormSum += Math.Clamp(MathF.Abs(yawAccel) / MaxYawAccel, 0f, 1f);
                state.DecisionYawAccelNormCount++;
            }
            state.LastTickYawRate = yawRate;
            state.HasLastTickYawRate = true;

            if (state.InRecovery && MathF.Abs(proposedPitch) <= HandoffRecoveryPitchBandDeg)
                state.InRecovery = false;
        }
        else
        {
            state.LastYaw = curYaw;
            state.LastPitch = curPitch;
            state.HasView = true;
        }

        // Track airborne phase while a required-jump grace latch is armed so landing on a reachable
        // FlatWalk surface expires the latch promptly once the gap has been crossed.
        if (!bot.OnGround && (state.RequiredGapJumpGraceTicks > 0 || state.RequiredTransitGraceTicks > 0))
            state.RequiredGapJumpSawAirborne = true;

        // ---- W18-C effective jump cancellation on high-confidence unsafe optional speed hops ----
        // Strictly gated on ordinary pro-strafe traversal (never cancels required gap jumps, pads, transits,
        // ladders, water jumps, movement weapons, or non-pro-strafe runs).
        float finalYaw = applyGaze ? proposedYaw : curYaw;
        Vector3 finalView = new(applyGaze ? proposedPitch : curPitch, finalYaw, 0f);

        bool rimGraceActive = state.RouteHereUnreachableOrUnknown;
        bool transitExempt = state.RouteRequiresJumpOrTransit
            || (rimGraceActive && state.RequiredTransitGraceTicks > 0);
        bool climbJumpExempt = state.RouteRequiresImminentClimb
            && IsLaunchAlignedWithClimb(bot, in state, xySpeed, state.ImminentClimbDir);
        bool hasAlignedGapJump =
            (state.RouteRequiresGapJump && IsLaunchAlignedWithRoute(bot, in state, xySpeed, state.RouteDirection))
            || (rimGraceActive && state.RequiredGapJumpGraceTicks > 0
                && (IsLaunchAlignedWithRoute(bot, in state, xySpeed, state.RouteDirection)
                    || IsLaunchAlignedWithRoute(bot, in state, xySpeed, state.RequiredGapJumpDir)));
        bool allowRunoffThroughUpcomingGap = hasAlignedGapJump
            || (state.RouteHasAlignedJumpApproach
                && IsLaunchAlignedWithRoute(bot, in state, xySpeed, state.RouteDirection));
        // At a genuine gap rim (<= 64 qu of standable runway left ahead, or already on an unreachable rim overhang),
        // an aligned required gap jump is unconditionally exempt from optional speed-hop cancellation.
        // Further back on the runway (> 64 qu of solid ground still ahead), skip post-landing braking runoff
        // so speed-building run-up hops pass freely, while still catching a premature jump whose ballistic arc
        // itself would fall short directly into the pit before reaching the rim.
        bool gapJumpExempt = hasAlignedGapJump
            && (rimGraceActive || field is null || IsNearGapRimAlongLaunch(bot, field, in state, xySpeed));

        // Decay grace latches tick-by-tick (only when the corresponding requirement is no longer directly active).
        if (!state.RouteRequiresGapJump && state.RequiredGapJumpGraceTicks > 0)
            state.RequiredGapJumpGraceTicks--;
        if (!state.RouteRequiresJumpOrTransit && state.RequiredTransitGraceTicks > 0)
            state.RequiredTransitGraceTicks--;

        if (applyStrafe && state.ChainHop && bot.OnGround && !impulseVeto && state.LastRunwaySafe)
            buttonJump = true;

        // ---- 5-grade Movement skill bunnyhop cadence (Basic rare hops -> Speedrunner 0-friction-tick chaining) ----
        if (hasMoveTuning
            && !preserveMaskedMove
            && !impulseVeto
            && !state.ExcludedProStrafe
            && bhopOwnerOk
            && bot.WaterLevel == 0
            && (bot.Flags & EntFlags.WaterJump) == 0
            && bot.LadderEntity is null
            && !bot.UsingJetpack
            && bot.JumpPadCount == 0)
        {
            bool ordinaryFlat = !transitExempt && !climbJumpExempt && !gapJumpExempt
                && state.ImmediateEdgesOrdinaryWalkOrRamp;

            if (!bot.OnGround)
            {
                state.GroundedBhopTicks = 0;
                // Release jump while airborne on safe auto-bhop grades so EntFlags.JumpReleased is primed
                // for a 0-friction-tick frame-0 jump on touchdown.
                if (mt.AutoBhopOnSafeRunway && !transitExempt && !gapJumpExempt && bot.Velocity.Z < 160f)
                    buttonJump = false;
            }
            else
            {
                state.GroundedBhopTicks++;
                if (mt.NonObstacleJumpSuppressChance > 0f && ordinaryFlat && buttonJump)
                {
                    // Basic / Casual movement: enforce a time-based cooldown on voluntary flat-ground bunnyhops
                    // so Basic noobs walk normally (~360 qu/s) and rarely bunnyhop, while STILL jumping
                    // immediately over any real obstacle, step, gap, unclassified edge, or stuck corner (xySpeed < 160).
                    if (xySpeed > 160f)
                    {
                        if (now < state.BasicJumpCooldownUntil)
                        {
                            buttonJump = false;
                        }
                        else
                        {
                            float cooldown = mt.NonObstacleJumpSuppressChance >= 0.8f ? 5.5f : 0.90f;
                            state.BasicJumpCooldownUntil = now + cooldown;
                        }
                    }
                }
                else if (mt.AutoBhopOnSafeRunway
                         && applyStrafe
                         && state.ProStrafeDecisionEligible
                         && state.LastRunwaySafe
                         && xySpeed >= 220f
                         && xySpeed < mt.TargetSpeedCapQu
                         && state.GroundedBhopTicks > mt.BhopFrictionDelayTicks)
                {
                    // Frame-perfect 64 Hz safe bunnyhop (0 friction ticks lost at Pro/Speedrunner).
                    // Note: IsHighConfidenceUnsafeOptionalJump directly below still vetoes any unsafe launch.
                    buttonJump = true;
                    state.SpeedBhopAutoJumped = true;
                }
            }
        }

        // Build full ground speed before the last oblique acceleration tick.
        // Jumping at the ordinary 220 qu/s threshold forfeits that impulse.
        if (launch) buttonJump = false;
        if (applyStrafe && state.ClimbRecoveryActive && state.ClimbRecoveryJump && bot.OnGround)
            buttonJump = true;

        if (applyStrafe
            && buttonJump
            && !impulseVeto
            && !state.ExcludedProStrafe
            && (state.OwnerMode == TraversalOwnerMode.OrdinaryTraversal
                || (hasMoveTuning && passiveWeaponTick && !(state.ValidatedWeaponGapActive && state.WeaponCameraActive)))
            && !transitExempt
            && !climbJumpExempt
            && !gapJumpExempt
            && field is not null
            && bot.WaterLevel == 0
            && (bot.Flags & EntFlags.WaterJump) == 0
            && bot.LadderEntity is null
            && !bot.UsingJetpack
            && bot.JumpPadCount == 0
            && (bot.OnGround || IsAboutToTouchDown(bot, field))
            && (features is null || !NavDistanceField.IsInsideValidatedTransit(field, bot.Origin, features))
            && IsHighConfidenceUnsafeOptionalJump(
                bot, field, features, in state, xySpeed, maxSpeed,
                skipPostLandingRunoff: allowRunoffThroughUpcomingGap))
        {
            buttonJump = false;
            state.UnsafeHopCancelled = true;
            state.LastRunwaySafe = false;
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
        }

        // ---- W18-C velocity-relative air-acceleration wish search & tick-rate projection ----
        if (preserveMaskedMove || !state.AllowRepeatProjection)
        {
            state.ShadowProposedMove = moveValues;
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
            return;
        }

        Vector3 baseWish = state.ClimbRecoveryActive ? state.ClimbRecoveryWorldWish : state.WorldWish;
        Vector3 selectedWish = baseWish;
        Vector3? directMoveOverride = null;

        if (carve && !bot.OnGround)
            directMoveOverride = new Vector3(maxSpeed, 0, 0);
        else if (launch)
            selectedWish = RotateXY(baseWish, (xySpeed < 340 ? -5f : 21f) * Deg2Rad);
        else if (!state.ClimbRecoveryActive && tickStrafeCandidate && runwaySafe && !state.UnsafeHopCancelled)
        {
            if (hasMoveTuning && mt.EnableFineStrafeSearch && xySpeed < mt.TargetSpeedCapQu)
            {
                directMoveOverride = RefineAirMoveSpeedrunner(
                    ref state, bot, finalView, baseWish, maxSpeed, dt, applyStrafe, mt.EnableCornerAirControl);
            }
            else if (!hasMoveTuning || xySpeed < mt.TargetSpeedCapQu)
            {
                selectedWish = RefineAirWish(ref state, bot, finalView, baseWish, maxSpeed, dt, applyStrafe);
            }
        }
        else if (hasMoveTuning && mt.EnableCircleJump && applyStrafe && bot.OnGround && !state.ClimbRecoveryActive
                 && state.LastRunwaySafe && xySpeed is >= 140f and <= 390f && state.OwnerMode == TraversalOwnerMode.OrdinaryTraversal)
        {
            // Circle-jump pre-turn launch on grounded starts: gentle diagonal wish right before Jump #1.
            float cjSide = state.StrafeSide != 0 ? state.StrafeSide : 1f;
            selectedWish = RotateXY(baseWish, cjSide * (24f * Deg2Rad));
        }
        else
        {
            // Dynamic safety veto or grounded tick: immediately return to original authorized wish.
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
        }

        Vector3 proposedMove = directMoveOverride ?? ProjectWorldWishToView(selectedWish, finalYaw, maxSpeed);
        state.ShadowProposedMove = proposedMove;

        if (applyStrafe)
        {
            moveValues = proposedMove;
        }
        else if (applyGaze)
        {
            // F3 alone (pro_strafe=0): reproject original authorized world wish into the tick's final view yaw.
            moveValues = ProjectWorldWishToView(baseWish, finalYaw, maxSpeed);
        }
    }

    /// <summary>
    /// Pure bounded 24-angle air-acceleration reference sweep using stock <see cref="PlayerPhysics.EvaluateAirAcceleration"/>.
    /// Returns the maximum achievable horizontal speed gain (qu/s) over one tick from <paramref name="velocity"/>.
    /// Zero allocations.
    /// </summary>
    public static float ComputeReferenceMaxAirGain(
        Vector3 velocity, in MovementParameters mp, bool isDucked,
        Vector3 viewAngles, float maxSpeed, float dt)
    {
        float speedBefore = MathF.Sqrt(velocity.X * velocity.X + velocity.Y * velocity.Y);
        float bestGain = 0f;
        for (int i = 0; i < RefSweepCount; i++)
        {
            Vector3 move = new(RefSweepCos[i] * maxSpeed, RefSweepSin[i] * maxSpeed, 0f);
            Vector3 next = PlayerPhysics.EvaluateAirAcceleration(velocity, in mp, isDucked, viewAngles, move, dt);
            float speedAfter = MathF.Sqrt(next.X * next.X + next.Y * next.Y);
            float gain = speedAfter - speedBefore;
            if (gain > bestGain)
                bestGain = gain;
        }
        return bestGain;
    }

    /// <summary>
    /// Wave 18 W18-C velocity-relative air-acceleration search (<c>k = -8..+8</c>, <c>angle = k * 10 deg</c>
    /// relative to horizontal velocity direction) with 8-tick side-switch hysteresis, route alignment, and exact
    /// stock <see cref="PlayerPhysics.EvaluateAirAcceleration"/> scoring:
    /// <c>score = next.Length() + 0.25f * Dot(next, routeDir)</c>. Zero heap allocations.
    /// </summary>
    private static Vector3 RefineAirWish(
        ref TraversalState state,
        Player bot,
        Vector3 finalView,
        Vector3 baseWish,
        float maxSpeed,
        float dt,
        bool commitState)
    {
        MovementParameters mp = Api.Services is not null
            ? MovementParameters.FromCvars()
            : MovementParameters.Defaults;

        Vector3 vel = bot.Velocity;
        float speedBefore = MathF.Sqrt(vel.X * vel.X + vel.Y * vel.Y);
        if (speedBefore < 1e-3f)
            return baseWish;

        Vector3 velDir = new(vel.X / speedBefore, vel.Y / speedBefore, 0f);
        Vector3 routeDir = state.RouteDirection;

        float bestScore = float.NegativeInfinity;
        int bestK = 0;
        Vector3 bestWish = baseWish;
        bool foundAny = false;

        int curSide = state.StrafeSide;
        int sideTicks = state.SideTicks;

        for (int k = -ProStrafeHalfSteps; k <= ProStrafeHalfSteps; k++)
        {
            // 8-tick side-switch hysteresis.
            if (k * curSide < 0 && sideTicks < ProStrafeMinSideTicks)
                continue;

            int idx = k + ProStrafeHalfSteps;
            float cs = StrafeSearchCos[idx];
            float sn = StrafeSearchSin[idx];
            Vector3 wish = new(velDir.X * cs - velDir.Y * sn, velDir.X * sn + velDir.Y * cs, 0f);

            // Route alignment requirement.
            if (wish.X * routeDir.X + wish.Y * routeDir.Y <= 0f)
                continue;

            Vector3 candMove = ProjectWorldWishToView(wish, finalView.Y, maxSpeed);
            Vector3 next = PlayerPhysics.EvaluateAirAcceleration(vel, in mp, bot.IsDucked, finalView, candMove, dt);
            float score = next.Length() + 0.25f * (next.X * routeDir.X + next.Y * routeDir.Y);

            if (score > bestScore)
            {
                bestScore = score;
                bestK = k;
                bestWish = wish;
                foundAny = true;
            }
        }

        if (!foundAny)
            return baseWish;

        if (commitState)
        {
            state.StrafeOffset = bestK * ProStrafeStepDeg;
            int chosenSide = bestK > 0 ? 1 : (bestK < 0 ? -1 : 0);
            if (chosenSide != 0)
            {
                if (chosenSide == state.StrafeSide)
                    state.SideTicks++;
                else
                {
                    state.StrafeSide = chosenSide;
                    state.SideTicks = 1;
                }
            }
            else
            {
                state.StrafeSide = 0;
                state.SideTicks = 0;
            }
        }

        return bestWish;
    }

    /// <summary>
    /// Pro / Speedrunner 64 Hz air-acceleration + CPM air-control optimizer. Evaluates fine 4-degree
    /// strafe angles, pure sideways A/D inputs (unlocking Xonotic's 9x stronger AirStrafeAccelerate=18),
    /// and pure forward W CPM AirControl (carving corners at 650-900+ qu/s) through the exact stock
    /// <see cref="PlayerPhysics.EvaluateAirAcceleration"/> physics with zero heap allocations.
    /// </summary>
    private static Vector3 RefineAirMoveSpeedrunner(
        ref TraversalState state,
        Player bot,
        Vector3 finalView,
        Vector3 baseWish,
        float maxSpeed,
        float dt,
        bool commitState,
        bool enableCornerAirControl)
    {
        MovementParameters mp = Api.Services is not null
            ? MovementParameters.FromCvars()
            : MovementParameters.Defaults;

        Vector3 vel = bot.Velocity;
        float speedBefore = MathF.Sqrt(vel.X * vel.X + vel.Y * vel.Y);
        if (speedBefore < 1e-3f)
            return ProjectWorldWishToView(baseWish, finalView.Y, maxSpeed);

        Vector3 velDir = new(vel.X / speedBefore, vel.Y / speedBefore, 0f);
        Vector3 routeDir = state.RouteDirection;
        float routeDotVel = velDir.X * routeDir.X + velDir.Y * routeDir.Y;
        // Penalize lateral drift more heavily as velocity diverges from the route.
        // Hold the side for 125 ms on straights. Allow immediate countersteering into a bend.
        int heldSide = routeDotVel >= 0.96f && state.SideTicks < ProStrafeMinSideTicks ? state.StrafeSide : 0;
        float alignWeight = (enableCornerAirControl && routeDotVel < 0.98f) ? 2f : 0.65f;

        float bestScore = float.NegativeInfinity;
        int bestK = 0;
        Vector3 bestMove = ProjectWorldWishToView(baseWish, finalView.Y, maxSpeed);
        bool foundAny = false;

        for (int k = -FineStrafeHalfSteps; k <= FineStrafeHalfSteps; k++)
        {
            if (heldSide != 0 && k * heldSide <= 0) continue;
            int idx = k + FineStrafeHalfSteps;
            float cs = FineStrafeCos[idx];
            float sn = FineStrafeSin[idx];
            Vector3 wish = new(velDir.X * cs - velDir.Y * sn, velDir.X * sn + velDir.Y * cs, 0f);
            if (wish.X * routeDir.X + wish.Y * routeDir.Y <= 0f)
                continue;

            Vector3 candMove = ProjectWorldWishToView(wish, finalView.Y, maxSpeed);
            Vector3 next = PlayerPhysics.EvaluateAirAcceleration(vel, in mp, bot.IsDucked, finalView, candMove, dt);
            float nSpd = MathF.Sqrt(next.X * next.X + next.Y * next.Y);
            float score = nSpd + alignWeight * (next.X * routeDir.X + next.Y * routeDir.Y);
            if (score > bestScore)
            {
                bestScore = score;
                bestK = k;
                bestMove = candMove;
                foundAny = true;
            }
        }

        // Explicitly test Xonotic optimal W+A / W+D diagonal strafe (strafity == 0 -> full MaxAirSpeed=360
        // + AirAccelQW=-0.8), pure A / pure D sideways strafe (strafity == 1.0 -> AirStrafeAccelerate=18),
        // and pure W forward move (CPM AirControl=100 for carving corners smoothly at high speed!).
        ReadOnlySpan<Vector3> pureCandidates = stackalloc Vector3[]
        {
            new(maxSpeed, -maxSpeed, 0f), // W+A (left strafejump — max Xonotic straightaway accel)
            new(maxSpeed, maxSpeed, 0f),  // W+D (right strafejump — max Xonotic straightaway accel)
            new(0f, -maxSpeed, 0f),       // pure left strafe (A)
            new(0f, maxSpeed, 0f),        // pure right strafe (D)
            new(maxSpeed, 0f, 0f),        // pure forward (W — CPM aircontrol corner carve)
        };
        for (int ci = 0; ci < pureCandidates.Length; ci++)
        {
            if (ci == 4 && !enableCornerAirControl) continue;
            int candSide = (ci == 0 || ci == 2) ? 1 : ((ci == 1 || ci == 3) ? -1 : 0);

            if (heldSide != 0 && candSide != heldSide) continue;
            Vector3 candMove = pureCandidates[ci];
            Vector3 next = PlayerPhysics.EvaluateAirAcceleration(vel, in mp, bot.IsDucked, finalView, candMove, dt);
            float nSpd = MathF.Sqrt(next.X * next.X + next.Y * next.Y);
            if (nSpd < 1e-3f) continue;
            float dotRoute = next.X * routeDir.X + next.Y * routeDir.Y;
            if (dotRoute <= 0f) continue;
            float score = nSpd + alignWeight * dotRoute;
            if (score > bestScore)
            {
                bestScore = score;
                bestK = candSide * 10;
                bestMove = candMove;
                foundAny = true;
            }
        }

        if (!foundAny)
            return ProjectWorldWishToView(baseWish, finalView.Y, maxSpeed);

        if (commitState)
        {
            state.StrafeOffset = bestK * FineStrafeStepDeg;
            int chosenSide = bestK > 0 ? 1 : (bestK < 0 ? -1 : 0);
            if (chosenSide != 0)
            {
                if (chosenSide == state.StrafeSide)
                    state.SideTicks++;
                else
                {
                    state.StrafeSide = chosenSide;
                    state.SideTicks = 1;
                }
            }
            else
            {
                state.StrafeSide = 0;
                state.SideTicks = 0;
            }
        }

        return bestMove;
    }

    private static void CacheRouteCorridor(
        ref TraversalState state, Player bot, in MoveIntent intent, NavField? field)
    {
        Vector3[]? pts = intent.PrecomputedRibbonPoints;
        if (pts is not null && pts.Length > 0)
        {
            int count = Math.Min(pts.Length, 6);
            state.RoutePtCount = count;
            state.RoutePt0 = count > 0 ? pts[0] : Vector3.Zero;
            state.RoutePt1 = count > 1 ? pts[1] : Vector3.Zero;
            state.RoutePt2 = count > 2 ? pts[2] : Vector3.Zero;
            state.RoutePt3 = count > 3 ? pts[3] : Vector3.Zero;
            state.RoutePt4 = count > 4 ? pts[4] : Vector3.Zero;
            state.RoutePt5 = count > 5 ? pts[5] : Vector3.Zero;
        }
        else
        {
            int c = 0;
            if (intent.CorridorA != Vector3.Zero) { state.RoutePt0 = intent.CorridorA; c = 1; }
            if (intent.CorridorB != Vector3.Zero)
            {
                if (c == 0) state.RoutePt0 = intent.CorridorB;
                else state.RoutePt1 = intent.CorridorB;
                c++;
            }
            if (c == 0 && intent.GoalPos != Vector3.Zero)
            {
                state.RoutePt0 = intent.GoalPos;
                c = 1;
            }
            state.RoutePtCount = c;
        }

        // Preserve verified required gap jumps, disconnected trick-jump platforms (e.g. S8 TrickJumps),
        // jump pads, teleporters/warpzones, step-ups > StepHeight, and movement-weapon climbs strictly
        // outside optional jump cancellation.
        // Distinguish a genuinely disconnected platform (all local ±64 qu neighbors unreachable) from a bot
        // merely grazing the 16-qu rim of a connected cliff corridor (where an adjacent ±64 qu cell is reachable).
        bool hereUnreachable = intent.Route is not null
            && intent.HasPrecomputedDistanceHere
            && intent.PrecomputedDistanceHere >= NavDistanceField.Unreachable;
        bool platformUnreachable = intent.Route is null;
        float nearestNeighborDist = NavDistanceField.Unreachable;
        if (!platformUnreachable && hereUnreachable)
        {
            Vector3 rd = state.RouteDirection;
            Vector3 ld = new(-rd.Y, rd.X, 0f);
            float dBack64 = intent.Route!.DistanceAt(bot.Origin - rd * 64f);
            float dLeft64 = intent.Route.DistanceAt(bot.Origin + ld * 64f);
            float dRight64 = intent.Route.DistanceAt(bot.Origin - ld * 64f);
            nearestNeighborDist = MathF.Min(dBack64, MathF.Min(dLeft64, dRight64));
            platformUnreachable = nearestNeighborDist >= NavDistanceField.Unreachable;
        }

        bool hasImmediateStepUp = false;
        bool hasImmediateGap = false;
        bool hasImmediateWarp = false;
        bool hasImminentStepUp = false;
        Vector3 imminentClimbDir = Vector3.Zero;
        bool inspectedImmediate = RampJumpGuardEnabled
            && !platformUnreachable
            && !hereUnreachable
            && intent.Route is not null
            && intent.Route.InspectImmediateRouteEdges(bot.Origin, maxHops: 8, maxHorizontalDist: 256f,
                out hasImmediateStepUp, out hasImmediateGap, out hasImmediateWarp,
                out hasImminentStepUp, out imminentClimbDir);

        state.ImmediateEdgesOrdinaryWalkOrRamp = inspectedImmediate
            && !hasImmediateStepUp
            && !hasImmediateGap
            && !hasImmediateWarp;
        state.RouteRequiresImminentClimb = inspectedImmediate && hasImminentStepUp;
        state.ImminentClimbDir = hasImminentStepUp ? imminentClimbDir : Vector3.Zero;

        // Only genuine warps/pads/teleporters (or legacy CorridorA Z fallback when RampJumpGuardEnabled=false)
        // qualify for unconditional transit exemption. Step-up climbs NEVER become unconditional transit
        // exemptions: they are handled strictly via RouteRequiresImminentClimb (<= 2 hops, <= 80 qu, aligned).
        bool corridorStepOrWarp = inspectedImmediate
            ? hasImmediateWarp
            : (!RampJumpGuardEnabled
                && intent.CorridorA != Vector3.Zero
                && intent.CorridorA.Z - bot.Origin.Z > BotNavigation.StepHeight);

        bool reqTransitOrClimb = platformUnreachable
            || corridorStepOrWarp;
        // When PrecomputedRibbonExtra is provided, ribbon transition classification stays authoritative
        // for gap jumps (avoiding false gap exemption on flat L-turn corner shortcuts); fall back to
        // immediate graph edge step > 1 only when no precomputed ribbon metadata is present.
        bool reqGapJump = intent.PrecomputedRibbonExtra is null && inspectedImmediate && hasImmediateGap;
        bool alignedJumpApproach = false;

        if (!reqTransitOrClimb && intent.PrecomputedRibbonExtra is { Length: >= 4 } extra)
        {
            // Immediate segments 0..1 (0..400 qu): JumpPad (0.75) / TeleporterOrWarpzone (1.00) are unconditional;
            // Jump (0.50) preserves both the gap takeoff (seg 0) and its immediate speed run-up (seg 1) whenever
            // launch velocity is aligned with the route, while off-axis cliff drifts still cancel!
            float cat0 = extra[2];
            float cat1 = extra.Length >= 8 ? extra[NeuralObservation.RibbonExtraChannels + 2] : 0f;
            if (cat0 >= 0.70f || cat1 >= 0.70f)
            {
                reqTransitOrClimb = true;
            }
            else if (cat0 >= 0.45f || cat1 >= 0.45f)
            {
                reqGapJump = true;
            }
            else
            {
                // Run-up segments 2..4 (400..1000 qu): when a required Jump/JumpPad/Teleporter lies straight ahead
                // on the runway (all waypoints up to, across, and beyond the gap aligned within ~25 deg of routeDir,
                // excluding L-turns or corner-cut jumps), allow safe speed-building run-up hops that land on the
                // launch runway without requiring a full post-landing stop before the gap.
                int segCount = Math.Min(extra.Length / NeuralObservation.RibbonExtraChannels, state.RoutePtCount);
                int maxSeg = Math.Min(segCount, 5);
                Vector3 rd = state.RouteDirection;
                for (int s = 2; s < maxSeg; s++)
                {
                    int o = s * NeuralObservation.RibbonExtraChannels;
                    if (extra[o + 2] >= 0.45f && extra[o + 3] >= 0.5f)
                    {
                        bool alignedRunway = true;
                        int checkEnd = Math.Min(segCount - 1, s + 1);
                        Vector3 prevP = bot.Origin;
                        for (int k = 0; k <= checkEnd; k++)
                        {
                            Vector3 ptK = GetRoutePt(in state, k);
                            Vector3 toPt = ptK - bot.Origin;
                            toPt.Z = 0f;
                            float lenSq = toPt.LengthSquared();
                            if (lenSq >= 64f)
                            {
                                float inv = 1f / MathF.Sqrt(lenSq);
                                if ((toPt.X * rd.X + toPt.Y * rd.Y) * inv < 0.90f)
                                {
                                    alignedRunway = false;
                                    break;
                                }
                            }
                            Vector3 seg = ptK - prevP;
                            seg.Z = 0f;
                            float segSq = seg.LengthSquared();
                            if (segSq >= 64f)
                            {
                                float inv = 1f / MathF.Sqrt(segSq);
                                if ((seg.X * rd.X + seg.Y * rd.Y) * inv < 0.90f)
                                {
                                    alignedRunway = false;
                                    break;
                                }
                            }
                            prevP = ptK;
                        }
                        if (alignedRunway)
                        {
                            alignedJumpApproach = true;
                            break;
                        }
                    }
                }
            }
        }

        // At an overhanging gap rim where the bot's 32x32 hull is still grounded on the edge (so distanceHere
        // transiently flips to Unreachable and ribbon to Unknown, while a neighbor behind on the launch platform
        // is reachable), detect a genuine gap crossing toward a strictly closer reachable surface on the far side.
        if (!reqTransitOrClimb && !reqGapJump && hereUnreachable && !platformUnreachable && field is not null)
        {
            if (IsGapRimTowardReachableFarSide(bot, field, intent.Route!, state.RouteDirection, nearestNeighborDist))
                reqGapJump = true;
        }

        bool ribbonValid = intent.PrecomputedRibbonExtra is { Length: >= 4 } re && re[3] >= 0.5f;
        state.RouteRequiresJumpOrTransit = reqTransitOrClimb;
        state.RouteRequiresGapJump = reqGapJump;
        state.RouteHasAlignedJumpApproach = alignedJumpApproach;
        state.RouteHereUnreachableOrUnknown = hereUnreachable || !ribbonValid;

        if (!bot.OnGround && (state.RequiredGapJumpGraceTicks > 0 || state.RequiredTransitGraceTicks > 0))
            state.RequiredGapJumpSawAirborne = true;

        if (reqTransitOrClimb)
        {
            state.RequiredTransitGraceTicks = RequiredJumpRimGraceTicks;
            state.RequiredGapJumpSawAirborne = false;
        }

        if (reqGapJump)
        {
            state.RequiredGapJumpGraceTicks = RequiredJumpRimGraceTicks;
            state.RequiredGapJumpDir = state.RouteDirection;
            state.RequiredGapJumpSawAirborne = false;
        }
        else if (!reqTransitOrClimb)
        {
            if (bot.OnGround && state.RequiredGapJumpSawAirborne && !hereUnreachable && intent.Route is not null && ribbonValid)
            {
                state.RequiredGapJumpGraceTicks = 0;
                state.RequiredTransitGraceTicks = 0;
                state.RequiredGapJumpSawAirborne = false;
            }
        }
    }

    private static bool IsGapRimTowardReachableFarSide(
        Player bot, NavField field, NavDistanceField route, Vector3 routeDir, float backDist)
    {
        if (backDist >= NavDistanceField.Unreachable)
            return false;
        float rLenSq = routeDir.X * routeDir.X + routeDir.Y * routeDir.Y;
        if (rLenSq < 1e-4f)
            return false;

        const NavContent UnsafeMask =
            NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime | NavContent.Harmful;
        float feetZ = bot.Origin.Z - NavDistanceField.OriginAboveFloor;
        bool sawGap = false;

        for (float d = 48f; d <= 448f; d += 32f)
        {
            float px = bot.Origin.X + routeDir.X * d;
            float py = bot.Origin.Y + routeDir.Y * d;

            if (!field.TrySampleBelow(new Vector3(px, py, feetZ + 64f), out FloorSpan sp))
            {
                if (d <= 224f) sawGap = true;
                continue;
            }

            if (sp.Has(UnsafeMask) || !sp.Has(NavContent.Standable) || (feetZ - sp.FloorZ > 96f))
            {
                if (d <= 224f) sawGap = true;
                continue;
            }

            if (sawGap && sp.Clearance >= NavField.MinStandClearance
                && sp.FloorZ >= feetZ - 128f && sp.FloorZ <= feetZ + 64f)
            {
                float farDist = route.DistanceAt(new Vector3(px, py, sp.FloorZ + NavDistanceField.OriginAboveFloor));
                if (farDist < backDist - 16f)
                    return true;
            }
        }

        return false;
    }

    private static bool IsNearGapRimAlongLaunch(Player bot, NavField field, in TraversalState state, float xySpeed)
    {
        Vector3 dir;
        if (xySpeed >= 120f)
        {
            dir = new Vector3(bot.Velocity.X / xySpeed, bot.Velocity.Y / xySpeed, 0f);
        }
        else if (state.CachedMoveMagnitude > 0.1f)
        {
            float wLen = MathF.Sqrt(state.WorldWish.X * state.WorldWish.X + state.WorldWish.Y * state.WorldWish.Y);
            dir = wLen >= 1e-4f ? new Vector3(state.WorldWish.X / wLen, state.WorldWish.Y / wLen, 0f) : state.RouteDirection;
        }
        else
        {
            dir = state.RouteDirection;
        }

        if (dir.X * dir.X + dir.Y * dir.Y < 1e-4f)
            return true;

        const NavContent UnsafeMask =
            NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime | NavContent.Harmful;
        float feetZ = bot.Origin.Z - NavDistanceField.OriginAboveFloor;

        // If any sample within the next 64 qu (32, 64 qu — 2 nav cells / ~1-2 decisions at run speed)
        // along launch direction lacks safe standable support (gap, drop > StepHeight, void, hazard),
        // the bot is at the takeoff rim -> never veto.
        for (float d = 32f; d <= 64f; d += 32f)
        {
            float px = bot.Origin.X + dir.X * d;
            float py = bot.Origin.Y + dir.Y * d;
            if (!field.TrySampleBelow(new Vector3(px, py, feetZ + BotNavigation.StepHeight), out FloorSpan sp))
                return true;
            if (!sp.Has(NavContent.Standable) || sp.Has(UnsafeMask) || sp.Clearance < NavField.MinStandClearance)
                return true;
            if (feetZ - sp.FloorZ > BotNavigation.StepHeight)
                return true;
        }
        return false;
    }

    private static bool IsLaunchAlignedWithClimb(
        Player bot, in TraversalState state, float xySpeed, Vector3 climbDir)
    {
        if (climbDir.X * climbDir.X + climbDir.Y * climbDir.Y < 1e-4f)
            return false;

        Vector3 dir;
        if (xySpeed >= 40f)
        {
            dir = new Vector3(bot.Velocity.X / xySpeed, bot.Velocity.Y / xySpeed, 0f);
        }
        else if (state.CachedMoveMagnitude > 0.1f)
        {
            float wLen = MathF.Sqrt(state.WorldWish.X * state.WorldWish.X + state.WorldWish.Y * state.WorldWish.Y);
            if (wLen < 1e-4f)
                return false;
            dir = new Vector3(state.WorldWish.X / wLen, state.WorldWish.Y / wLen, 0f);
        }
        else
        {
            return false;
        }
        return dir.X * climbDir.X + dir.Y * climbDir.Y >= 0.5f;
    }

    private static bool IsLaunchAlignedWithRoute(Player bot, in TraversalState state, float xySpeed, Vector3 routeDir)
    {
        if (routeDir.X * routeDir.X + routeDir.Y * routeDir.Y < 1e-4f)
            return false;

        Vector3 dir;
        if (xySpeed >= 120f)
        {
            dir = new Vector3(bot.Velocity.X / xySpeed, bot.Velocity.Y / xySpeed, 0f);
        }
        else if (state.CachedMoveMagnitude > 0.1f)
        {
            float wLen = MathF.Sqrt(state.WorldWish.X * state.WorldWish.X + state.WorldWish.Y * state.WorldWish.Y);
            if (wLen < 1e-4f) return true;
            dir = new Vector3(state.WorldWish.X / wLen, state.WorldWish.Y / wLen, 0f);
        }
        else
        {
            return true;
        }
        return dir.X * routeDir.X + dir.Y * routeDir.Y >= 0.70f;
    }

    private static Vector3 GetRoutePt(in TraversalState state, int idx) => idx switch
    {
        0 => state.RoutePt0,
        1 => state.RoutePt1,
        2 => state.RoutePt2,
        3 => state.RoutePt3,
        4 => state.RoutePt4,
        _ => state.RoutePt5,
    };

    /// <summary>
    /// Wave 19 W19-B2 zero-allocation speed-drill jump supervision safety gate at exact state <c>t</c>:
    /// reuses the Wave 18 W18-C straight/step runway eligibility, mandatory launch/braking safety envelope
    /// (covering full next-jump clearance even when airborne in the pre-landing hop window), and
    /// <see cref="IsHighConfidenceUnsafeOptionalJump"/> so supervision never pushes a jump toward a bend,
    /// wall, cliff, or unsafe rim.
    /// </summary>
    public static bool EvaluateSpeedJumpSupervisionSafety(
        Player bot, in MoveIntent intent, NavField? field, MapFeatures? features, float maxSpeed)
    {
        if (bot.IsDead || bot.Health <= 0f || bot.IsObserver || bot.IsDucked)
            return false;
        if (field is null)
            return false;
        if (features is not null && NavDistanceField.IsInsideValidatedTransit(field, bot.Origin, features))
            return false;

        TraversalState tempState = default;
        Vector3 routeDir = ComputeHorizontalRouteTangent(bot, in intent, bot.ViewAngles, out _);
        tempState.RouteDirection = routeDir;
        tempState.CachedMaxSpeed = maxSpeed;
        tempState.WorldWish = routeDir;
        tempState.CachedMoveMagnitude = 1f;
        CacheRouteCorridor(ref tempState, bot, in intent, field);

        if (tempState.RouteRequiresJumpOrTransit
            || tempState.RouteRequiresGapJump
            || tempState.RouteRequiresImminentClimb)
            return false;

        if (!EvaluateProStrafeDecisionSafetyCore(
                ref tempState, bot, in intent, field, routeDir,
                checkWorldWish: false, worldWish: routeDir,
                jumpCommanded: true, assumeNextJumpIfAirborne: true))
        {
            return false;
        }

        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        if (IsHighConfidenceUnsafeOptionalJump(
                bot, field, features, in tempState, xySpeed, maxSpeed, skipPostLandingRunoff: false))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Live-play 5-grade Movement safety gate: verifies direct player-hull corridor safety along the next jump's
    /// landing zone (zero void, zero lava/slime, zero lethal hurt box, no immediate wall impact) without
    /// rejecting normal curved arena hallways via the training-only 128 qu / 0.99-confidence ribbon gates.
    /// Zero heap allocations.
    /// </summary>
    private static bool EvaluateLiveGradedMovementSafety(
        ref TraversalState state, Player bot, in MoveIntent intent, NavField? field,
        Vector3 worldWish, Vector3 routeDir, in BotMovementTuning mt)
    {
        if (!mt.EnableProStrafe || field is null || intent.Route is null)
            return false;
        if (intent.StopAtGoal || intent.ArrivalMode != ArrivalSemantic.PassThrough)
            return false;
        if (intent.BacktrackActive || intent.DangerUrgency > 0.35f || intent.ProjectedLandingDanger)
            return false;
        if (bot.WaterLevel > 0 || (bot.Flags & EntFlags.WaterJump) != 0
            || bot.LadderEntity is not null || bot.UsingJetpack || bot.JumpPadCount > 0)
            return false;
        if (bot.GroundEntity is { MoveType: MoveType.Push })
            return false;
        if (worldWish.X * routeDir.X + worldWish.Y * routeDir.Y <= 0.10f)
            return false;

        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        float evalSpeed = MathF.Max(xySpeed, state.CachedMaxSpeed > 1f ? state.CachedMaxSpeed : 360f);
        state.NearRoutePt0 = intent.Route.PointAlongRoute(bot.Origin, 64f);
        state.NearRoutePt1 = intent.Route.PointAlongRoute(bot.Origin, 128f);
        state.HasNearRoutePts = true;
        bool safe = IsLiveGradedRunwaySafe(bot, field, in state, evalSpeed, in mt);
        state.LastRunwaySafe = safe;
        return safe;
    }

    /// <summary>
    /// Direct hull-width physical safety check for live Pro/Speedrunner bunnyhopping: checks the bot's next-jump
    /// trajectory for standable non-hazard floor (allowing normal arena stairs/ramps/drops), zero lava/slime/void/
    /// lethal-hurt, and clear swept hull ahead. Zero heap allocations.
    /// </summary>
    private static bool IsLiveGradedRunwaySafe(
        Player bot, NavField? field, in TraversalState state, float xySpeed, in BotMovementTuning mt)
    {
        if (field is null)
            return false;

        float vLenSq = bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y;
        Vector3 velDir = vLenSq > 400f
            ? new Vector3(bot.Velocity.X / MathF.Sqrt(vLenSq), bot.Velocity.Y / MathF.Sqrt(vLenSq), 0f)
            : state.RouteDirection;
        // On Pro/Speedrunner with corner air-control, probe along the route tangent when bending around
        // a hallway corner so we keep air-strafing & carving turns instead of cancelling on the outer wall!
        Vector3 dir = (mt.EnableCornerAirControl && state.RouteDirection.LengthSquared() > 0.01f)
            ? QMath.Normalize(velDir * 0.45f + state.RouteDirection * 0.55f)
            : velDir;
        if (dir.LengthSquared() < 0.01f)
            return false;

        // 1. Immediate swept-hull wall check on GROUNDED launches (prevents jumping head-first into a
        //    dead-end vertical wall right in front of the player, while letting airborne CPM AirControl
        //    stay active to carve cleanly around upcoming hallway corners!).
        if (bot.OnGround && Api.Services is not null)
        {
            float wallSweep = mt.EnableCornerAirControl
                ? Math.Clamp(xySpeed * 0.08f, 36f, 64f)
                : Math.Clamp(xySpeed * 0.11f, 40f, 96f);
            Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
            Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
            Vector3 start = bot.Origin + new Vector3(0f, 0f, 12f);
            Vector3 end = new(start.X + dir.X * wallSweep, start.Y + dir.Y * wallSweep, start.Z);
            TraceResult tr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
            if (tr.StartSolid || tr.AllSolid || (tr.Fraction < 0.70f && tr.PlaneNormal.Z < 0.7f))
                return false;
        }

        // 2. Verify ballistic velocity landing safety over the FULL jump distance (xySpeed * 0.65s + 64 qu,
        //    covering >= 454 qu at 600 qu/s!): NEVER auto-bhop or accelerate straight into void, lava/slime,
        //    a deep lethal drop, or a lethal trigger_hurt box.
        float velCheckDist = Math.Clamp(xySpeed * 0.65f + 64f, 128f, 480f);
        float hullH = bot.IsDucked ? 49f : 69f;
        float startFloorZ = field.GroundHeight(bot.Origin, bot.Origin.Z - NavDistanceField.OriginAboveFloor);
        bool hasHurt = field.LethalHurtBoxes.Length > 0;
        {
            float vPrevX = bot.Origin.X, vPrevY = bot.Origin.Y, vPrevZ = startFloorZ;
            int vSteps = Math.Max(4, (int)MathF.Ceiling(velCheckDist / 48f));
            for (int i = 1; i <= vSteps; i++)
            {
                float d = MathF.Min(velCheckDist, i * 48f);
                float vx = bot.Origin.X + velDir.X * d;
                float vy = bot.Origin.Y + velDir.Y * d;
                if (!field.TryCell(new Vector3(vx, vy, vPrevZ), out int vcx, out int vcy))
                    return false; // outside map / void
                ReadOnlySpan<FloorSpan> vcol = field.Column(vcx, vcy);
                if (vcol.Length == 0)
                    return false; // open void along velocity trajectory!
                if (field.TrySampleBelow(new Vector3(vx, vy, vPrevZ + 96f), out FloorSpan vsp))
                {
                    if (!vsp.Has(NavContent.Standable)
                        || vsp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void | NavContent.Lava | NavContent.Slime)
                        || vPrevZ - vsp.FloorZ > 256f)
                    {
                        return false;
                    }
                    if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                            new Vector3(vPrevX, vPrevY, vPrevZ), new Vector3(vx, vy, vsp.FloorZ), 16f, hullH))
                        return false;
                    vPrevX = vx;
                    vPrevY = vy;
                    vPrevZ = vsp.FloorZ;
                }
                else
                {
                    // Missing lower floor: safe ONLY if airborne with corner air-control AND a real solid wall
                    // stands ahead over safe ground (never treat an upper overhang over void as safe!).
                    if (bot.OnGround || !mt.EnableCornerAirControl)
                        return false;
                    if (!field.TrySampleBelow(new Vector3(vPrevX, vPrevY, vPrevZ + BotNavigation.StepHeight), out FloorSpan under)
                        || !under.Has(NavContent.Standable)
                        || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void | NavContent.Lava | NavContent.Slime))
                        return false;
                    break;
                }
            }
        }

        // 3. Sample NavField along the route polyline (every 32 qu) verifying standable floor,
        //    no void, no lava/slime, no lethal drop, and no lethal trigger_hurt box.
        float checkDist = Math.Clamp(xySpeed * 0.25f + 48f, 96f, mt.Grade >= BotMovementGrade.Pro ? 192f : 160f);
        float prevFloorZ = startFloorZ;
        float prevX = bot.Origin.X, prevY = bot.Origin.Y;

        if (mt.EnableCornerAirControl && (state.HasNearRoutePts || state.RoutePtCount > 0))
        {
            float walked = 0f;
            float segStartX = prevX, segStartY = prevY;
            int totalPts = (state.HasNearRoutePts ? 2 : 0) + state.RoutePtCount;
            for (int pi = 0; pi < totalPts && walked < checkDist; pi++)
            {
                Vector3 pt = state.HasNearRoutePts
                    ? (pi == 0 ? state.NearRoutePt0 : pi == 1 ? state.NearRoutePt1 : GetRoutePt(in state, pi - 2))
                    : GetRoutePt(in state, pi);
                float dx = pt.X - segStartX;
                float dy = pt.Y - segStartY;
                float segLen = MathF.Sqrt(dx * dx + dy * dy);
                if (segLen < 8f) continue;
                float inv = 1f / segLen;
                float sdx = dx * inv, sdy = dy * inv;
                float maxSeg = MathF.Min(segLen, checkDist - walked);
                for (float s = 32f; s <= maxSeg + 0.5f; s += 32f)
                {
                    float step = MathF.Min(s, maxSeg);
                    float cx = segStartX + sdx * step;
                    float cy = segStartY + sdy * step;
                    if (!field.TrySampleBelow(new Vector3(cx, cy, prevFloorZ + 96f), out FloorSpan sp)
                        || !sp.Has(NavContent.Standable)
                        || sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                        || sp.Clearance < hullH - 2f
                        || prevFloorZ - sp.FloorZ > 256f)
                    {
                        return false;
                    }
                    if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                            new Vector3(prevX, prevY, prevFloorZ), new Vector3(cx, cy, sp.FloorZ), 16f, hullH))
                        return false;
                    prevX = cx;
                    prevY = cy;
                    prevFloorZ = sp.FloorZ;
                }
                walked += maxSeg;
                segStartX = pt.X;
                segStartY = pt.Y;
            }
            if (walked >= 64f)
                return true;
        }

        int steps = Math.Max(2, (int)MathF.Ceiling(checkDist / 32f));
        for (int i = 1; i <= steps; i++)
        {
            float d = MathF.Min(checkDist, i * 32f);
            float cx = bot.Origin.X + dir.X * d;
            float cy = bot.Origin.Y + dir.Y * d;
            if (!field.TrySampleBelow(new Vector3(cx, cy, prevFloorZ + 96f), out FloorSpan sp)
                || !sp.Has(NavContent.Standable)
                || sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                || sp.Clearance < hullH - 2f
                || prevFloorZ - sp.FloorZ > 256f)
            {
                return false;
            }
            if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                    new Vector3(prevX, prevY, prevFloorZ), new Vector3(cx, cy, sp.FloorZ), 16f, hullH))
                return false;
            prevX = cx;
            prevY = cy;
            prevFloorZ = sp.FloorZ;
        }
        return true;
    }

    private static bool IsHazardOrVoidSample(NavField field, float x, float y, float refFloorZ)
    {
        if (!field.TrySampleBelow(new Vector3(x, y, refFloorZ + 72f), out FloorSpan sp))
            return true; // void drop right beside path -> do not speed-hop!
        if (sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void))
            return true;
        return refFloorZ - sp.FloorZ > 256f;
    }

    private static bool EvaluateProStrafeDecisionSafety(
        ref TraversalState state, Player bot, in MoveIntent intent, NavField? field,
        Vector3 worldWish, Vector3 routeDir, bool jumpCommanded,
        BotMovementTuning? movementTuning = null)
        => EvaluateProStrafeDecisionSafetyCore(
            ref state, bot, in intent, field, routeDir,
            checkWorldWish: true, worldWish: worldWish,
            jumpCommanded: jumpCommanded, assumeNextJumpIfAirborne: false,
            movementTuning: movementTuning);

    private static bool EvaluateProStrafeDecisionSafetyCore(
        ref TraversalState state, Player bot, in MoveIntent intent, NavField? field,
        Vector3 routeDir, bool checkWorldWish, Vector3 worldWish, bool jumpCommanded,
        bool assumeNextJumpIfAirborne, bool gentleBend = false,
        BotMovementTuning? movementTuning = null)
    {
        bool hasMoveTuning = movementTuning.HasValue;
        BotMovementTuning mt = movementTuning ?? default;
        if (intent.Route is null || (!hasMoveTuning && intent.Urgency < ProStrafeMinUrgency))
            return false;
        if (hasMoveTuning && intent.Urgency < 0.35f)
            return false;
        if (intent.HasPrecomputedDistanceHere && intent.PrecomputedDistanceHere >= NavDistanceField.Unreachable)
            return false;
        if (intent.StopAtGoal || intent.ArrivalMode != ArrivalSemantic.PassThrough)
            return false;
        if (intent.DetourActive || intent.BacktrackActive || intent.BreadcrumbActive
            || intent.PlannedEdgeBanned || intent.DangerUrgency > 0.05f
            || intent.TurretExposed || intent.ProjectedLandingDanger)
        {
            return false;
        }
        if (bot.WaterLevel > 0 || (bot.Flags & EntFlags.WaterJump) != 0
            || bot.LadderEntity is not null || bot.UsingJetpack || bot.JumpPadCount > 0)
        {
            return false;
        }
        if (bot.GroundEntity is { MoveType: MoveType.Push })
            return false;

        // Require nonzero forward progress wish along route (skipped when querying pure state-t supervision safety).
        if (checkWorldWish && worldWish.X * routeDir.X + worldWish.Y * routeDir.Y <= 0.1f)
            return false;

        // A verified gentle bend needs two clear segments. The ordinary launch check uses three.
        float[]? extra = intent.PrecomputedRibbonExtra;
        float[]? hazards = intent.PrecomputedRibbonHazards;
        Vector3[]? pts = intent.PrecomputedRibbonPoints;
        if (extra is null || hazards is null || pts is null
            || extra.Length < 12 || hazards.Length < 3 || pts.Length < 3)
        {
            return false;
        }

        float minClr = hasMoveTuning ? mt.MinCorridorClearanceQu : (gentleBend ? 96f : ProStrafeMinClearanceQu);
        float latMargin = hasMoveTuning ? mt.CorridorLateralMarginQu : ProStrafeLateralMarginQu;
        int segments = (gentleBend || (hasMoveTuning && mt.Grade >= BotMovementGrade.Pro)) ? 2 : 3;
        for (int i = 0; i < segments; i++)
        {
            int o = i * NeuralObservation.RibbonExtraChannels;
            float clearance = extra[o + 0] * 288f;
            float category = extra[o + 2];
            float confidence = extra[o + 3];

            if (confidence < (hasMoveTuning ? 0.85f : 0.99f))
                return false;
            if (clearance < minClr)
                return false;
            if (hazards[i] > 0.01f)
                return false;
            // Transitions limited to FlatWalk (0.00) or StepOrSlope (0.25).
            if (category < -0.01f || category > 0.26f)
                return false;
        }

        float alignment = (hasMoveTuning && mt.EnableCornerAirControl)
            ? 0.70f // ~45 deg gentle corner: CPM W aircontrol carves smoothly without hitting outer walls
            : (gentleBend ? 0.80f : ProStrafeMaxHeadingCos);
        Vector3 prevPt = bot.Origin;
        Vector3 prevDir = routeDir;
        for (int i = 0; i < segments; i++)
        {
            Vector3 seg = pts[i] - prevPt;
            seg.Z = 0f;
            float lenSq = seg.LengthSquared();
            if (lenSq >= 64f)
            {
                Vector3 segDir = seg * (1f / MathF.Sqrt(lenSq));
                if (segDir.X * prevDir.X + segDir.Y * prevDir.Y < alignment)
                    return false;
                if (segDir.X * routeDir.X + segDir.Y * routeDir.Y < alignment)
                    return false;
                prevDir = segDir;
            }
            prevPt = pts[i];
        }

        if (field is null)
            return false;

        // Mandatory launch & braking safety envelope: fixes grounded ballistic airtime gap when a hop
        // is imminent, samples every 32 qu along velocity & bent route corridor with lateral support.
        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        float evalSpeed = MathF.Max(xySpeed, state.CachedMaxSpeed > 1f ? state.CachedMaxSpeed : 360f);
        bool runwaySafe = IsRunwayAndLandingEnvelopeSafe(
            bot, field, in state, evalSpeed,
            assumeJumpIfGrounded: bot.OnGround && (jumpCommanded || xySpeed > 180f),
            assumeNextJumpIfAirborne: assumeNextJumpIfAirborne,
            lateralMarginQu: latMargin,
            minClearanceQu: minClr,
            nextJumpHorizonOnly: hasMoveTuning && mt.Grade >= BotMovementGrade.Pro);
        state.LastRunwaySafe = runwaySafe;
        return runwaySafe;
    }

    /// <summary>
    /// Compute physics-based required runway clearance (qu) using configured gravity &amp; jump velocity and
    /// conservative braking deceleration (650 qu/s^2):
    /// <c>requiredClearance = speed * flightAndReactionTime + speed * speed / 1300f + 64f</c>
    /// (~420 qu @ 360 qu/s, ~852 qu @ 650 qu/s, ~1,226 qu @ 850 qu/s at stock physics).
    /// </summary>
    public static float ComputeRequiredRunwayClearance(
        Player bot, NavField? field, float xySpeed, bool assumeJumpIfGrounded = true,
        float reactionTime = ProStrafeReactionSeconds, bool assumeNextJumpIfAirborne = false)
    {
        float airTime = EstimateBallisticAirTime(bot, field, assumeJumpIfGrounded, out float gravity, out float jumpVel);
        if (assumeNextJumpIfAirborne && !bot.OnGround && gravity > 1f)
            airTime += 2f * jumpVel / gravity;
        float flightAndReaction = airTime + MathF.Max(0f, reactionTime);
        float speed = MathF.Max(0f, xySpeed);
        return speed * flightAndReaction + (speed * speed) / (2f * ProStrafeBrakeDecel) + 64f;
    }

    /// <summary>
    /// Wave 18 W18-C mandatory launch &amp; braking safety envelope: samples forward every 32 qu along BOTH
    /// horizontal velocity trajectory and bent route corridor up to <see cref="ComputeRequiredRunwayClearance"/>,
    /// and laterally at -64, 0, +64 qu, requiring safe standable support beyond predicted landing (no void,
    /// unsupported drop, lava, slime, or lethal hurt box) plus near-range live obstacle/liquid checks.
    /// Zero heap allocations.
    /// </summary>
    internal static bool IsRunwayAndLandingEnvelopeSafe(
        Player bot, NavField? field, in TraversalState state, float xySpeed, bool assumeJumpIfGrounded,
        bool assumeNextJumpIfAirborne = false,
        float lateralMarginQu = ProStrafeLateralMarginQu,
        float minClearanceQu = ProStrafeMinClearanceQu,
        bool nextJumpHorizonOnly = false)
    {
        if (field is null)
            return false;

        float requiredClear;
        if (nextJumpHorizonOnly)
        {
            // Pro / Speedrunner: verify full ballistic landing + safety buffer for the NEXT jump without
            // requiring a 1,200 qu dead-stop straightaway in normal curved arena hallways.
            float airTime = EstimateBallisticAirTime(bot, field, assumeJumpIfGrounded, out _, out _);
            requiredClear = Math.Clamp(xySpeed * (airTime + ProStrafeReactionSeconds) + 64f, minClearanceQu, 520f);
        }
        else
        {
            requiredClear = ComputeRequiredRunwayClearance(
                bot, field, xySpeed, assumeJumpIfGrounded, assumeNextJumpIfAirborne: assumeNextJumpIfAirborne);
        }
        float checkDist = Math.Clamp(requiredClear, minClearanceQu, 1600f);
        float hullH = bot.IsDucked ? 49f : 69f;
        float baseFloorZ = field.GroundHeight(bot.Origin, bot.Origin.Z - NavDistanceField.OriginAboveFloor);

        float vLenSq = bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y;
        Vector3 velDir = vLenSq > 400f
            ? new Vector3(bot.Velocity.X / MathF.Sqrt(vLenSq), bot.Velocity.Y / MathF.Sqrt(vLenSq), 0f)
            : state.RouteDirection;

        // 1. Live near-range swept hull & lateral wall/lava/slime check (zero allocs).
        if (!IsLiveNearCorridorClear(bot, velDir, xySpeed, lateralMarginQu))
            return false;

        // 2. Forward 32-qu march along horizontal velocity trajectory with lateral samples.
        if (!IsRayCorridorSafe(field, bot.Origin, velDir, checkDist, baseFloorZ, hullH, lateralMarginQu))
            return false;

        // 3. Forward 32-qu march along cached bent route corridor polyline with lateral samples.
        if (state.RoutePtCount > 0 && !IsBentRouteCorridorSafe(field, bot.Origin, in state, checkDist, baseFloorZ, hullH, lateralMarginQu))
            return false;

        return true;
    }

    private static bool IsLiveNearCorridorClear(Player bot, Vector3 dir, float xySpeed, float lateralMarginQu = ProStrafeLateralMarginQu)
    {
        if (Api.Services is null)
            return true;

        float sweepDist = Math.Clamp(xySpeed * 0.25f, 96f, 224f);
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        float pad = lateralMarginQu <= 40f ? 4f : 8f;
        Vector3 sweepMins = new(mins.X - pad, mins.Y - pad, mins.Z);
        Vector3 sweepMaxs = new(maxs.X + pad, maxs.Y + pad, maxs.Z);

        Vector3 start = bot.Origin;
        Vector3 end = new(start.X + dir.X * sweepDist, start.Y + dir.Y * sweepDist, start.Z);
        TraceResult tr = Api.Trace.Trace(start, sweepMins, sweepMaxs, end, MoveFilter.NoMonsters, bot);
        if (tr.StartSolid || tr.AllSolid || (tr.Fraction < 1f && tr.PlaneNormal.Z < 0.7f))
            return false;

        const int BadContents = SuperContents.Solid | SuperContents.Lava | SuperContents.Slime | SuperContents.Water;
        const int HazardLiquids = SuperContents.Lava | SuperContents.Slime | SuperContents.Water;
        Vector3 lat = new(-dir.Y, dir.X, 0f);

        float outer = MathF.Max(24f, lateralMarginQu);
        float inner = MathF.Max(16f, outer * 0.75f);
        ReadOnlySpan<float> nearDists = stackalloc float[] { 64f, 128f, 192f };
        ReadOnlySpan<float> latOffs = stackalloc float[] { -outer, -inner, 0f, inner, outer };
        for (int di = 0; di < nearDists.Length; di++)
        {
            float d = nearDists[di];
            if (d > sweepDist) break;
            float cx = start.X + dir.X * d;
            float cy = start.Y + dir.Y * d;
            for (int li = 0; li < latOffs.Length; li++)
            {
                float lo = latOffs[li];
                float px = cx + lat.X * lo;
                float py = cy + lat.Y * lo;
                int pcMid = Api.Trace.PointContents(new Vector3(px, py, start.Z));
                if ((pcMid & BadContents) != 0)
                    return false;
                int pcLow = Api.Trace.PointContents(new Vector3(px, py, start.Z - 48f));
                if ((pcLow & HazardLiquids) != 0)
                    return false;
            }
        }

        return true;
    }

    private static bool IsRayCorridorSafe(
        NavField field, Vector3 origin, Vector3 dir, float totalDist, float startFloorZ, float hullH,
        float lateralMarginQu = ProStrafeLateralMarginQu)
    {
        float lx = -dir.Y, ly = dir.X;
        float prevFloorZ = startFloorZ;
        float prevX = origin.X, prevY = origin.Y;
        bool hasHurt = field.LethalHurtBoxes.Length > 0;
        int steps = Math.Max(1, (int)MathF.Ceiling(totalDist / ProStrafeSampleStepQu));

        for (int i = 1; i <= steps; i++)
        {
            float d = MathF.Min(totalDist, i * ProStrafeSampleStepQu);
            float cx = origin.X + dir.X * d;
            float cy = origin.Y + dir.Y * d;

            if (!IsSafeCorridorSample(field, cx, cy, prevFloorZ, hullH, out float centerFloorZ))
                return false;
            if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                    new Vector3(prevX, prevY, prevFloorZ), new Vector3(cx, cy, centerFloorZ), 16f, hullH))
                return false;

            // Lateral clearance relative to center sample floor.
            if (!IsSafeCorridorSample(field, cx - lx * lateralMarginQu, cy - ly * lateralMarginQu, centerFloorZ, hullH, out _)
                || !IsSafeCorridorSample(field, cx + lx * lateralMarginQu, cy + ly * lateralMarginQu, centerFloorZ, hullH, out _))
            {
                return false;
            }

            prevX = cx;
            prevY = cy;
            prevFloorZ = centerFloorZ;
        }
        return true;
    }

    private static bool IsBentRouteCorridorSafe(
        NavField field, Vector3 origin, in TraversalState state, float totalDist, float startFloorZ, float hullH,
        float lateralMarginQu = ProStrafeLateralMarginQu)
    {
        float walked = 0f;
        float prevFloorZ = startFloorZ;
        Vector3 segStart = origin;
        bool hasHurt = field.LethalHurtBoxes.Length > 0;

        for (int p = 0; p < state.RoutePtCount && walked < totalDist; p++)
        {
            Vector3 segEnd = GetRoutePt(in state, p);
            float dx = segEnd.X - segStart.X;
            float dy = segEnd.Y - segStart.Y;
            float segLen = MathF.Sqrt(dx * dx + dy * dy);
            if (segLen < 8f)
            {
                segStart = segEnd;
                continue;
            }

            float inv = 1f / segLen;
            float ux = dx * inv, uy = dy * inv;
            float lx = -uy, ly = ux;

            float segWalk = MathF.Min(segLen, totalDist - walked);
            int subSteps = Math.Max(1, (int)MathF.Ceiling(segWalk / ProStrafeSampleStepQu));
            float prevX = segStart.X, prevY = segStart.Y;

            for (int s = 1; s <= subSteps; s++)
            {
                float d = MathF.Min(segWalk, s * ProStrafeSampleStepQu);
                float cx = segStart.X + ux * d;
                float cy = segStart.Y + uy * d;

                if (!IsSafeCorridorSample(field, cx, cy, prevFloorZ, hullH, out float centerFloorZ))
                    return false;
                if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                        new Vector3(prevX, prevY, prevFloorZ), new Vector3(cx, cy, centerFloorZ), 16f, hullH))
                    return false;

                if (!IsSafeCorridorSample(field, cx - lx * lateralMarginQu, cy - ly * lateralMarginQu, centerFloorZ, hullH, out _)
                    || !IsSafeCorridorSample(field, cx + lx * lateralMarginQu, cy + ly * lateralMarginQu, centerFloorZ, hullH, out _))
                {
                    return false;
                }

                prevX = cx;
                prevY = cy;
                prevFloorZ = centerFloorZ;
            }

            walked += segWalk;
            segStart = segEnd;
        }

        return true;
    }

    private static Vector3 CentreOfRunway(NavField field, Vector3 point, Vector3 heading)
    {
        Vector3 side = new(-heading.Y, heading.X, 0);
        float z = point.Z - NavDistanceField.OriginAboveFloor;
        float offset = 0;
        for (int sign = -1; sign <= 1; sign += 2)
        {
            for (int d = 16; d <= 320; d += 16)
            {
                Vector3 s = point + side * (sign * d);
                if (!IsSafeCorridorSample(field, s.X, s.Y, z, 72, out float f) || MathF.Abs(f - z) > 16)
                    break;
                if (d == 320) return point; // Open space on at least one side.
                offset += sign * 8;
            }
        }
        return point + side * offset;
    }

    internal static bool IsSafeCorridorSample(
        NavField field, float wx, float wy, float refFloorZ, float hullH, out float floorZ)
    {
        floorZ = refFloorZ;
        if (!field.TrySampleBelow(new Vector3(wx, wy, refFloorZ + BotNavigation.StepHeight), out FloorSpan sp))
            return false;
        if (!sp.Has(NavContent.Standable))
            return false;
        if (sp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Water | NavContent.Lava | NavContent.Slime))
            return false;
        if (sp.Clearance < NavField.MinStandClearance)
            return false;
        if (MathF.Abs(sp.FloorZ - refFloorZ) > BotNavigation.JumpStepHeight)
            return false;
        if (field.LethalHurtBoxes.Length > 0
            && field.PointHullOverlapsLethalHurtBox(new Vector3(wx, wy, sp.FloorZ), 16f, hullH))
            return false;
        floorZ = sp.FloorZ;
        return true;
    }

    private static bool IsAboutToTouchDown(Player bot, NavField field)
    {
        if (bot.Velocity.Z > 40f)
            return false;
        float feetZ = bot.Origin.Z - NavDistanceField.OriginAboveFloor;
        if (!field.TrySampleBelow(new Vector3(bot.Origin.X, bot.Origin.Y, feetZ), out FloorSpan sp))
            return false;
        float distToFloor = feetZ - sp.FloorZ;
        return distToFloor <= 24f;
    }

    /// <summary>
    /// High-confidence unsafe optional speed-hop detector: simulates the actual ballistic jump arc AND
    /// post-landing braking runoff along launch velocity. Returns true ONLY when jumping would land in
    /// void/missing floor/lava/slime/lethal/hurtbox OR land with insufficient braking runway before a
    /// cliff/void/hazard (never triggers on solid walls or required jumps/transits).
    /// </summary>
    internal static bool IsHighConfidenceUnsafeOptionalJump(
        Player bot, NavField field, MapFeatures? features, in TraversalState state, float xySpeed, float maxSpeed,
        bool skipPostLandingRunoff = false)
    {
        Vector3 launchDir;
        float launchSpeed;
        if (xySpeed >= 120f)
        {
            launchDir = new Vector3(bot.Velocity.X / xySpeed, bot.Velocity.Y / xySpeed, 0f);
            launchSpeed = xySpeed;
        }
        else if (state.CachedMoveMagnitude > 0.1f)
        {
            float wLen = MathF.Sqrt(state.WorldWish.X * state.WorldWish.X + state.WorldWish.Y * state.WorldWish.Y);
            if (wLen < 1e-4f) return false;
            launchDir = new Vector3(state.WorldWish.X / wLen, state.WorldWish.Y / wLen, 0f);
            launchSpeed = MathF.Max(xySpeed, maxSpeed * 0.75f);
        }
        else
        {
            return false;
        }

        _ = EstimateBallisticAirTime(bot, field, assumeJumpIfGrounded: true, out float gravity, out float jumpVel);
        float feetZ = bot.Origin.Z - NavDistanceField.OriginAboveFloor;
        float hullH = bot.IsDucked ? 49f : 69f;
        bool hasHurt = field.LethalHurtBoxes.Length > 0;
        bool checkLiquid = Api.Services is not null && Api.Trace.HasLiquidBrushes;
        const NavContent FatalMask = NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime | NavContent.Harmful;

        // 1. Simulate ballistic jump arc (16 steps over 1.0 s).
        float prevX = bot.Origin.X, prevY = bot.Origin.Y, prevZ = feetZ;
        bool landed = false;
        float landX = prevX, landY = prevY, landZ = feetZ;

        for (int i = 1; i <= 16; i++)
        {
            float t = i * (1f / 16f);
            float dist = launchSpeed * t;
            float px = bot.Origin.X + launchDir.X * dist;
            float py = bot.Origin.Y + launchDir.Y * dist;
            float pz = feetZ + jumpVel * t - 0.5f * gravity * t * t;
            float vzNow = jumpVel - gravity * t;

            if (hasHurt && field.SweptHullOverlapsLethalHurtBox(new Vector3(prevX, prevY, prevZ), new Vector3(px, py, pz), 16f, hullH))
                return true;
            if (features is not null && features.SweptHullOverlapsHurt(
                    new Vector3(prevX, prevY, prevZ + NavDistanceField.OriginAboveFloor),
                    new Vector3(px, py, pz + NavDistanceField.OriginAboveFloor),
                    SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs))
                return true;
            if (checkLiquid && (Api.Trace.PointLiquidContents(new Vector3(px, py, pz + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                return true;

            if (field.TryCell(new Vector3(px, py, pz), out int cx, out int cy))
            {
                ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
                if (col.Length > 0)
                {
                    float probeMaxZ = MathF.Max(prevZ, pz) + BotNavigation.StepHeight;
                    int hit = -1;
                    for (int s = 0; s < col.Length; s++)
                    {
                        if (col[s].FloorZ <= probeMaxZ)
                        {
                            hit = s;
                            break;
                        }
                    }

                    if (hit < 0)
                    {
                        // No floor at or below probeMaxZ: only safe when a genuine solid wall blocks us over safe
                        // standable floor; if no wall blocks the swept path (flying beneath an upper ledge over void),
                        // treat as UNSAFE!
                        if (!field.TrySampleBelow(new Vector3(prevX, prevY, prevZ + BotNavigation.StepHeight), out FloorSpan underPrev))
                            return true;
                        if (underPrev.Has(FatalMask) || !underPrev.Has(NavContent.Standable) || (prevZ - underPrev.FloorZ > 400f))
                            return true;
                        if (Api.Services is not null)
                        {
                            var wallCheck = Api.Trace.Trace(
                                new Vector3(prevX, prevY, prevZ + 24f), Vector3.Zero, Vector3.Zero,
                                new Vector3(px, py, pz + 24f), MoveFilter.NoMonsters, bot);
                            if (wallCheck.Fraction >= 0.99f)
                                return true; // open air under an upper platform over void — NOT a solid wall!
                        }
                        return false;
                    }

                    FloorSpan sp = col[hit];
                    if (pz <= sp.FloorZ + 2f && (vzNow <= 0f || pz <= sp.FloorZ))
                    {
                        if (sp.Has(FatalMask))
                            return true;
                        if (hasHurt && field.PointHullOverlapsLethalHurtBox(new Vector3(px, py, sp.FloorZ), 16f, hullH))
                            return true;
                        if (checkLiquid && (Api.Trace.PointLiquidContents(new Vector3(px, py, sp.FloorZ + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                            return true;
                        if (!sp.Has(NavContent.Standable))
                            return true;

                        landed = true;
                        landX = px;
                        landY = py;
                        landZ = sp.FloorZ;
                        break;
                    }
                }
            }

            prevX = px;
            prevY = py;
            prevZ = pz;
        }

        if (!landed)
        {
            // Still airborne at 1.0 s: check if sailing over void / missing floor / deep lethal pit / hazard.
            if (!field.TryCell(new Vector3(prevX, prevY, prevZ), out int ecx, out int ecy))
                return true;
            ReadOnlySpan<FloorSpan> ecol = field.Column(ecx, ecy);
            if (ecol.Length == 0)
                return true;
            FloorSpan? below = null;
            for (int s = 0; s < ecol.Length; s++)
            {
                if (ecol[s].FloorZ <= prevZ + BotNavigation.StepHeight)
                {
                    below = ecol[s];
                    break;
                }
            }
            if (!below.HasValue)
            {
                if (!field.TrySampleBelow(new Vector3(prevX, prevY, prevZ + BotNavigation.StepHeight), out FloorSpan underEnd)
                    || underEnd.Has(FatalMask) || !underEnd.Has(NavContent.Standable) || (prevZ - underEnd.FloorZ > 400f))
                    return true;
                return false; // solid wall ahead over safe floor
            }
            FloorSpan bsp = below.Value;
            if (bsp.Has(FatalMask) || !bsp.Has(NavContent.Standable) || (prevZ - bsp.FloorZ > 400f))
                return true;
            return false;
        }

        if (skipPostLandingRunoff)
            return false;

        // 2. Post-landing braking runoff check: after landing at (landX, landY, landZ), verify the bot
        //    has full reaction + braking + hull margin space (speed * reaction + speed^2 / 1300 + 64 qu,
        //    matching ComputeRequiredRunwayClearance) before any cliff/void/hazard (unless stopped by a solid wall).
        float brakeDist = launchSpeed * ProStrafeReactionSeconds
            + (launchSpeed * launchSpeed) / (2f * ProStrafeBrakeDecel)
            + 64f;
        int brakeSteps = Math.Max(1, (int)MathF.Ceiling(brakeDist / ProStrafeSampleStepQu));
        float rPrevX = landX, rPrevY = landY, rPrevZ = landZ;
        for (int k = 1; k <= brakeSteps; k++)
        {
            float d = MathF.Min(brakeDist, k * ProStrafeSampleStepQu);
            float rx = landX + launchDir.X * d;
            float ry = landY + launchDir.Y * d;

            if (!field.TryCell(new Vector3(rx, ry, rPrevZ), out int rcx, out int rcy))
                return true; // runs off baked map into void
            ReadOnlySpan<FloorSpan> rcol = field.Column(rcx, rcy);
            if (rcol.Length == 0)
                return true; // runs off cliff into empty void!

            int hit = -1;
            float probeMaxZ = rPrevZ + BotNavigation.StepHeight;
            for (int s = 0; s < rcol.Length; s++)
            {
                if (rcol[s].FloorZ <= probeMaxZ)
                {
                    hit = s;
                    break;
                }
            }
            if (hit < 0)
                return false; // solid wall stops braking runoff safely

            FloorSpan rsp = rcol[hit];
            if (rsp.Has(FatalMask))
                return true;
            if (!rsp.Has(NavContent.Standable) || (rPrevZ - rsp.FloorZ > 400f))
                return true; // runs off into unstandable surface or lethal deep (>400 qu) drop!
            if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                    new Vector3(rPrevX, rPrevY, rPrevZ), new Vector3(rx, ry, rsp.FloorZ), 16f, hullH))
                return true;
            if (checkLiquid && (Api.Trace.PointLiquidContents(new Vector3(rx, ry, rsp.FloorZ + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                return true;

            rPrevX = rx;
            rPrevY = ry;
            rPrevZ = rsp.FloorZ;
        }

        return false;
    }

    public static float EstimateBallisticAirTime(
        Player bot, NavField? field, bool assumeJumpIfGrounded, out float gravity, out float jumpVel)
    {
        MovementParameters mp = Api.Services is not null
            ? MovementParameters.FromCvars()
            : MovementParameters.Defaults;
        gravity = (mp.Gravity > 1f ? mp.Gravity : 800f) * (bot.Gravity > 0f ? bot.Gravity : 1f);
        jumpVel = bot.JumpVelocityOverride != 0f
            ? bot.JumpVelocityOverride
            : ((mp.JumpVelocityCrouch != 0f && bot.IsDucked) ? mp.JumpVelocityCrouch : mp.JumpVelocity);
        if (jumpVel <= 0f) jumpVel = 260f;

        if (bot.OnGround)
            return assumeJumpIfGrounded ? (2f * jumpVel / gravity) : 0f;

        float floorZ = field is not null
            ? field.GroundHeight(bot.Origin, bot.Origin.Z - NavDistanceField.OriginAboveFloor) + NavDistanceField.OriginAboveFloor
            : bot.Origin.Z;
        float h = MathF.Max(0f, bot.Origin.Z - floorZ);
        float vz = bot.Velocity.Z;
        float disc = vz * vz + 2f * gravity * h;
        return disc > 0f ? MathF.Max(0f, (vz + MathF.Sqrt(disc)) / gravity) : 0f;
    }

    /// <summary>
    /// True only when secondary fire (<c>Attack2</c>) performs an actual movement-weapon action:
    /// Crylink secondary spread, or Devastator remote-detonation when a live rocket is currently in flight.
    /// Blaster secondary (<c>LastWeapon</c>) and Devastator secondary with no live rocket are non-firing no-ops
    /// and must not grant permanent weapon-camera exemption.
    /// </summary>
    public static bool IsEffectiveMovementSecondary(Player bot, Weapon? weapon)
    {
        if (weapon is Crylink)
            return true;
        if (weapon is Devastator)
        {
            WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
            return st.LastRocket is { IsFreed: false };
        }
        return false;
    }

    private static bool IsValidatedWeaponGapApproach(Player bot, in MoveIntent intent, NavField? field)
    {
        if (!intent.WeaponMovementAllowed)
            return false;
        // Must have at least one movement weapon ready.
        bool anyReady = false;
        for (int i = 0; i < NeuralObservation.MovementWeapons.Length; i++)
        {
            if (NeuralObservation.MovementWeaponReady(bot, i))
            {
                anyReady = true;
                break;
            }
        }
        if (!anyReady) return false;

        // Explicit blocked transition on first 2 ribbon segments (impassable without weapon jump).
        float[]? extra = intent.PrecomputedRibbonExtra;
        if (extra is not null && extra.Length >= 8)
        {
            for (int i = 0; i < 2; i++)
            {
                int o = i * NeuralObservation.RibbonExtraChannels;
                float cat = extra[o + 2];
                if (MathF.Abs(cat - NeuralObservation.RibbonTransition.Blocked) < 0.05f)
                    return true;
            }
        }

        // Only treat an elevated ledge or void chasm as a weapon-gap approach when the navfield has
        // NO walkable/pad/warp route to the goal (e.g. S5 WeaponGaps). Ordinary walkable ramps, stairs,
        // and multi-level arena routes remain under ordinary traversal gaze.
        bool routeUnreachable = intent.Route is null
            || (intent.HasPrecomputedDistanceHere && intent.PrecomputedDistanceHere >= NavDistanceField.Unreachable);
        if (!routeUnreachable)
            return false;

        if (field is not null)
        {
            Vector3 toGoal = intent.GoalPos - bot.Origin;
            float horizSq = toGoal.X * toGoal.X + toGoal.Y * toGoal.Y;
            if (toGoal.Z > 96f && horizSq < 512f * 512f)
                return true;
            if (horizSq > 128f * 128f)
            {
                Vector3 dir = new Vector3(toGoal.X, toGoal.Y, 0f) * (1f / MathF.Sqrt(horizSq));
                Vector3 ahead = bot.Origin + dir * 160f;
                if (!field.TrySampleBelow(ahead, out FloorSpan aheadSp) || aheadSp.Has(NavContent.Void | NavContent.Lethal))
                    return true;
            }
        }

        return false;
    }

    private static bool IsImpulseVetoActive(ref TraversalState state, Player bot, float now)
    {
        if (bot.OnGround && now >= state.ImpulseVetoUntil)
            state.ImpulseVetoUntilLand = false;
        return now < state.ImpulseVetoUntil || (!bot.OnGround && state.ImpulseVetoUntilLand);
    }

    private static bool AdoptExternalViewAndDiscontinuities(ref TraversalState state, Player bot, Vector3 currentView, float now)
    {
        float curYaw = WrapAngle360(currentView.Y);
        float curPitch = Math.Clamp(QMath.NormalizeSignedAngle(currentView.X), -90f, 90f);

        bool teleported = bot.LastTeleportTime > 0f && bot.LastTeleportTime != state.LastTeleportTime;
        bool padLaunched = bot.JumpPadCount != state.LastJumpPadCount && bot.JumpPadCount > state.LastJumpPadCount;
        bool knockedBack = bot.PhysicsKnockbackCount != state.LastKnockbackCount;

        bool externalAngleChange = state.HasView && state.Active
            && (MathF.Abs(WrapAngle180(curYaw - state.LastYaw)) > 0.05f
                || MathF.Abs(curPitch - state.LastPitch) > 0.05f);

        state.LastTeleportTime = bot.LastTeleportTime;
        state.LastJumpPadCount = bot.JumpPadCount;
        state.LastKnockbackCount = bot.PhysicsKnockbackCount;

        if (teleported || padLaunched || knockedBack)
        {
            state.ImpulseVetoUntil = MathF.Max(state.ImpulseVetoUntil, now + ImpulseVetoSeconds);
            state.ImpulseVetoUntilLand = true;
        }

        if (!state.HasView || teleported || padLaunched || knockedBack || externalAngleChange)
        {
            state.YawRate = 0f;
            state.PitchRate = 0f;
            state.HasLastTickYawRate = false;
            state.LastYaw = curYaw;
            state.LastPitch = curPitch;
            state.HasView = true;
            return teleported || padLaunched || knockedBack;
        }
        return false;
    }

    /// <summary>
    /// Wave 22 W22-F3a lightweight 0 B physical landing safety check for climb-restricted stagnant recovery:
    /// confirms the stepped/jumped climb target, non-walled overshoot, AND actual moving ballistic/horizontal
    /// trajectories under current velocity and blended <c>v + wish</c> (plus cached <c>obs[588]</c> and the
    /// ballistic landing guard) are standable and strictly free of void, missing floor, lava, slime, lethal
    /// spans, sheer drops, and <c>trigger_hurt</c> volumes so timeouts never convert into deaths.
    /// </summary>
    internal static bool IsClimbRecoveryLandingSafe(
        Player bot, NavField field, MapFeatures? features, in TraversalState state,
        Vector3 steerDir, Vector3 climbTargetPos, bool willJump,
        float maxSpeed = 360f, float jumpArcScore = 1f)
    {
        const NavContent FatalMask =
            NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime | NavContent.Harmful;

        float vx = bot.Velocity.X, vy = bot.Velocity.Y;
        float xySpeed = MathF.Sqrt(vx * vx + vy * vy);

        // 0. Cached obs[588] lethal jump-arc guard and ballistic landing guard when jumping with momentum.
        if (willJump)
        {
            if (jumpArcScore <= -0.9f)
                return false;
            if (xySpeed >= 40f)
            {
                if (jumpArcScore <= -0.5f
                    && (vx * steerDir.X + vy * steerDir.Y) < 0.70f * xySpeed)
                {
                    return false;
                }
                if (IsHighConfidenceUnsafeOptionalJump(
                        bot, field, features, in state, xySpeed, maxSpeed, skipPostLandingRunoff: false))
                {
                    return false;
                }
            }
        }

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        float hullH = bot.IsDucked ? 49f : 69f;
        float botFeetZ = bot.Origin.Z - NavDistanceField.OriginAboveFloor;
        float targetFeetZ = climbTargetPos.Z - NavDistanceField.OriginAboveFloor;

        // 1. Validate the climb target span itself.
        if (!field.TrySampleBelow(new Vector3(climbTargetPos.X, climbTargetPos.Y, targetFeetZ + BotNavigation.StepHeight), out FloorSpan targetSpan))
            return false;
        if (!targetSpan.Has(NavContent.Standable) || targetSpan.Has(FatalMask))
            return false;
        if (targetSpan.Clearance < NavField.MinStandClearance)
            return false;
        if (MathF.Abs(targetSpan.FloorZ - targetFeetZ) > BotNavigation.JumpStepHeight)
            return false;

        if (field.LethalHurtBoxes.Length > 0)
        {
            if (field.PointHullOverlapsLethalHurtBox(new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ), 16f, hullH))
                return false;
            if (field.SweptHullOverlapsLethalHurtBox(
                    new Vector3(bot.Origin.X, bot.Origin.Y, botFeetZ),
                    new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ),
                    16f, hullH))
                return false;
        }

        if (features is not null)
        {
            if (features.TryFind(climbTargetPos, MapFeatureKind.Hurt, out _)
                || features.OverlapsHurtBox(climbTargetPos + mins, climbTargetPos + maxs)
                || features.SweptHullOverlapsHurt(bot.Origin, climbTargetPos, mins, maxs))
            {
                return false;
            }
        }

        // 2. Validate immediate forward step (32 qu along steerDir) if we are still approaching the climb edge.
        float horizDistToClimbSq = (climbTargetPos.X - bot.Origin.X) * (climbTargetPos.X - bot.Origin.X)
            + (climbTargetPos.Y - bot.Origin.Y) * (climbTargetPos.Y - bot.Origin.Y);
        if (horizDistToClimbSq > 40f * 40f)
        {
            Vector3 stepPt = new(bot.Origin.X + steerDir.X * 32f, bot.Origin.Y + steerDir.Y * 32f, bot.Origin.Z);
            if (!field.TrySampleBelow(new Vector3(stepPt.X, stepPt.Y, botFeetZ + BotNavigation.JumpStepHeight), out FloorSpan stepSpan))
                return false;
            if (!stepSpan.Has(NavContent.Standable) || stepSpan.Has(FatalMask))
                return false;
            if (botFeetZ - stepSpan.FloorZ > 96f)
                return false;
            if (features is not null && features.OverlapsHurtBox(stepPt + mins, stepPt + maxs))
                return false;
        }

        // 3. Live physical liquid/sky/floor verification at climb target & midpoint (when world traces exist).
        if (Api.Services is not null)
        {
            Vector3 mid = (bot.Origin + climbTargetPos) * 0.5f;
            int pc = Api.Trace.PointContents(climbTargetPos)
                | Api.Trace.PointContents(new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ + 8f))
                | Api.Trace.PointContents(mid);
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            if (Api.Trace.HasLiquidBrushes)
            {
                int lpc = Api.Trace.PointLiquidContents(climbTargetPos)
                    | Api.Trace.PointLiquidContents(new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ + 8f))
                    | Api.Trace.PointLiquidContents(mid);
                if ((lpc & (SuperContents.Lava | SuperContents.Slime)) != 0)
                    return false;
            }

            TraceResult landDown = Api.Trace.Trace(
                new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ + 24f),
                Vector3.Zero, Vector3.Zero,
                new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ - 48f),
                MoveFilter.NoMonsters, bot);
            if (landDown.Fraction >= 1f
                || (landDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (landDown.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            {
                return false;
            }
        }

        // 4. Modest overshoot safety (+32 qu past climbTargetPos along steerDir when jumping):
        //    a solid wall safely catches the jump; an unguarded void/lava/slime/hurt/sheer-drop rejects it.
        if (willJump)
        {
            Vector3 overPt = new(climbTargetPos.X + steerDir.X * 32f, climbTargetPos.Y + steerDir.Y * 32f,
                targetSpan.FloorZ + NavDistanceField.OriginAboveFloor);
            bool wallStopsOvershoot = false;
            if (Api.Services is not null)
            {
                TraceResult wall = Api.Trace.Trace(
                    new Vector3(climbTargetPos.X, climbTargetPos.Y, targetSpan.FloorZ + 24f),
                    Vector3.Zero, Vector3.Zero,
                    new Vector3(overPt.X, overPt.Y, targetSpan.FloorZ + 24f),
                    MoveFilter.NoMonsters, bot);
                wallStopsOvershoot = wall.StartSolid || wall.AllSolid
                    || (wall.Fraction < 0.99f
                        && (wall.DpHitContents & SuperContents.Sky) == 0
                        && (wall.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) == 0);
            }

            if (!wallStopsOvershoot)
            {
                if (!field.TrySampleBelow(new Vector3(overPt.X, overPt.Y, targetSpan.FloorZ + BotNavigation.StepHeight), out FloorSpan overSpan))
                    return false;
                if (!overSpan.Has(NavContent.Standable) || overSpan.Has(FatalMask))
                    return false;
                if (targetSpan.FloorZ - overSpan.FloorZ >= 128f)
                    return false;
                if (features is not null && features.OverlapsHurtBox(overPt + mins, overPt + maxs))
                    return false;
                if (Api.Services is not null && Api.Trace.HasLiquidBrushes
                    && (Api.Trace.PointLiquidContents(new Vector3(overPt.X, overPt.Y, overSpan.FloorZ + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                    return false;
            }
        }

        // 5. Project actual ballistic / horizontal trajectories using current velocity AND blended (v + wish)
        //    so lateral momentum toward void, lava, slime, trigger_hurt, or sheer drops strictly vetoes recovery.
        if (xySpeed >= 20f)
        {
            _ = EstimateBallisticAirTime(bot, field, assumeJumpIfGrounded: true, out float gravity, out float jumpVel);
            if (!IsMovingClimbTrajectorySafe(bot, field, features, new Vector3(vx, vy, 0f),
                    gravity, jumpVel, willJump, hullH, mins, maxs))
            {
                return false;
            }

            float wishSpeed = MathF.Min(maxSpeed > 1f ? maxSpeed * 0.5f : 180f, 180f);
            Vector3 blendedVel = new(vx + steerDir.X * wishSpeed, vy + steerDir.Y * wishSpeed, 0f);
            if (!IsMovingClimbTrajectorySafe(bot, field, features, blendedVel,
                    gravity, jumpVel, willJump, hullH, mins, maxs))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsMovingClimbTrajectorySafe(
        Player bot, NavField field, MapFeatures? features,
        Vector3 horizVel, float gravity, float jumpVel, bool willJump,
        float hullH, Vector3 mins, Vector3 maxs)
    {
        const NavContent FatalMask =
            NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime | NavContent.Harmful;

        float hSpeedSq = horizVel.X * horizVel.X + horizVel.Y * horizVel.Y;
        if (hSpeedSq < 20f * 20f)
            return true;

        float hSpeed = MathF.Sqrt(hSpeedSq);
        float dirX = horizVel.X / hSpeed;
        float dirY = horizVel.Y / hSpeed;
        float ox = bot.Origin.X, oy = bot.Origin.Y;
        float feetZ = bot.Origin.Z - NavDistanceField.OriginAboveFloor;
        bool hasHurt = field.LethalHurtBoxes.Length > 0;
        bool hasTrace = Api.Services is not null;
        bool checkLiquid = hasTrace && Api.Trace.HasLiquidBrushes;

        float tLand = willJump && gravity > 1f
            ? Math.Clamp(2f * jumpVel / gravity, 0.50f, 0.90f)
            : 0.30f;

        ReadOnlySpan<float> jumpSampleTimes = stackalloc float[] { 0.15f, 0.30f, 0.50f, 0.70f, tLand };
        ReadOnlySpan<float> walkSampleTimes = stackalloc float[] { 0.15f, 0.30f };
        ReadOnlySpan<float> sampleTimes = willJump ? jumpSampleTimes : walkSampleTimes;

        float prevX = ox, prevY = oy, prevZ = feetZ;
        float landX = ox, landY = oy, landZ = feetZ;

        for (int i = 0; i < sampleTimes.Length; i++)
        {
            float t = sampleTimes[i];
            float px = ox + horizVel.X * t;
            float py = oy + horizVel.Y * t;
            float pz = willJump ? (feetZ + jumpVel * t - 0.5f * gravity * t * t) : feetZ;

            // A solid non-sky wall catches lateral drift safely (check live trace when available).
            if (hasTrace)
            {
                float wallCheckZ = MathF.Max(prevZ, pz) + 24f;
                TraceResult wall = Api.Trace.Trace(
                    new Vector3(prevX, prevY, wallCheckZ), Vector3.Zero, Vector3.Zero,
                    new Vector3(px, py, wallCheckZ), MoveFilter.NoMonsters, bot);
                if (wall.StartSolid || wall.AllSolid
                    || (wall.Fraction < 0.99f
                        && (wall.DpHitContents & SuperContents.Sky) == 0
                        && (wall.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) == 0
                        && wall.PlaneNormal.Z < 0.7f))
                {
                    return true;
                }
            }

            if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                    new Vector3(prevX, prevY, prevZ), new Vector3(px, py, pz), 16f, hullH))
                return false;
            if (features is not null && features.SweptHullOverlapsHurt(
                    new Vector3(prevX, prevY, prevZ + NavDistanceField.OriginAboveFloor),
                    new Vector3(px, py, pz + NavDistanceField.OriginAboveFloor),
                    mins, maxs))
                return false;
            if (checkLiquid && (Api.Trace.PointLiquidContents(new Vector3(px, py, pz + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                return false;

            if (!field.TryCell(new Vector3(px, py, pz), out int cx, out int cy))
                return false;
            ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
            if (col.Length == 0)
                return false;

            float probeMaxZ = MathF.Max(MathF.Max(prevZ, pz), feetZ) + BotNavigation.JumpStepHeight;
            int hit = -1;
            for (int s = 0; s < col.Length; s++)
            {
                if (col[s].FloorZ <= probeMaxZ)
                {
                    hit = s;
                    break;
                }
            }
            if (hit < 0)
            {
                // Solid step/wall above probe height over safe previous floor catches the motion safely.
                if (!field.TrySampleBelow(new Vector3(prevX, prevY, prevZ + BotNavigation.StepHeight), out FloorSpan underPrev))
                    return false;
                if (underPrev.Has(FatalMask) || !underPrev.Has(NavContent.Standable) || (feetZ - underPrev.FloorZ >= 128f))
                    return false;
                return true;
            }

            FloorSpan sp = col[hit];
            if (!sp.Has(NavContent.Standable) || sp.Has(FatalMask) || sp.Clearance < NavField.MinStandClearance)
                return false;
            if (feetZ - sp.FloorZ >= 128f)
                return false;
            if (hasHurt && field.PointHullOverlapsLethalHurtBox(new Vector3(px, py, sp.FloorZ), 16f, hullH))
                return false;
            if (features is not null && features.OverlapsHurtBox(
                    new Vector3(px, py, sp.FloorZ + NavDistanceField.OriginAboveFloor) + mins,
                    new Vector3(px, py, sp.FloorZ + NavDistanceField.OriginAboveFloor) + maxs))
                return false;
            if (checkLiquid && (Api.Trace.PointLiquidContents(new Vector3(px, py, sp.FloorZ + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                return false;

            prevX = px;
            prevY = py;
            prevZ = willJump ? MathF.Max(pz, sp.FloorZ) : sp.FloorZ;
            landX = px;
            landY = py;
            landZ = sp.FloorZ;
        }

        // Post-landing braking runoff along horizontal velocity so lateral momentum cannot carry the bot
        // off a nearby void/lava/hurt/sheer-drop edge immediately after touchdown.
        float brakeDist = hSpeed * ProStrafeReactionSeconds
            + (hSpeed * hSpeed) / (2f * ProStrafeBrakeDecel)
            + 64f;
        int brakeSteps = Math.Max(1, (int)MathF.Ceiling(brakeDist / ProStrafeSampleStepQu));
        float rPrevX = landX, rPrevY = landY, rPrevZ = landZ;
        for (int k = 1; k <= brakeSteps; k++)
        {
            float d = MathF.Min(brakeDist, k * ProStrafeSampleStepQu);
            float rx = landX + dirX * d;
            float ry = landY + dirY * d;

            if (hasTrace)
            {
                TraceResult wall = Api.Trace.Trace(
                    new Vector3(rPrevX, rPrevY, rPrevZ + 24f), Vector3.Zero, Vector3.Zero,
                    new Vector3(rx, ry, rPrevZ + 24f), MoveFilter.NoMonsters, bot);
                if (wall.StartSolid || wall.AllSolid
                    || (wall.Fraction < 0.99f
                        && (wall.DpHitContents & SuperContents.Sky) == 0
                        && (wall.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) == 0
                        && wall.PlaneNormal.Z < 0.7f))
                {
                    return true;
                }
            }

            if (!field.TryCell(new Vector3(rx, ry, rPrevZ), out int rcx, out int rcy))
                return false;
            ReadOnlySpan<FloorSpan> rcol = field.Column(rcx, rcy);
            if (rcol.Length == 0)
                return false;

            int hit = -1;
            float probeMaxZ = rPrevZ + BotNavigation.StepHeight;
            for (int s = 0; s < rcol.Length; s++)
            {
                if (rcol[s].FloorZ <= probeMaxZ)
                {
                    hit = s;
                    break;
                }
            }
            if (hit < 0)
                return true; // solid wall stops braking runoff safely

            FloorSpan rsp = rcol[hit];
            if (!rsp.Has(NavContent.Standable) || rsp.Has(FatalMask) || rsp.Clearance < NavField.MinStandClearance)
                return false;
            if (rPrevZ - rsp.FloorZ >= 128f)
                return false;
            if (hasHurt && field.SweptHullOverlapsLethalHurtBox(
                    new Vector3(rPrevX, rPrevY, rPrevZ), new Vector3(rx, ry, rsp.FloorZ), 16f, hullH))
                return false;
            if (features is not null && features.OverlapsHurtBox(
                    new Vector3(rx, ry, rsp.FloorZ + NavDistanceField.OriginAboveFloor) + mins,
                    new Vector3(rx, ry, rsp.FloorZ + NavDistanceField.OriginAboveFloor) + maxs))
                return false;
            if (checkLiquid && (Api.Trace.PointLiquidContents(new Vector3(rx, ry, rsp.FloorZ + 8f)) & (SuperContents.Lava | SuperContents.Slime)) != 0)
                return false;

            rPrevX = rx;
            rPrevY = ry;
            rPrevZ = rsp.FloorZ;
        }

        return true;
    }

    private static void EnterNonTraversal(ref TraversalState state, TraversalOwnerMode mode, Vector3 currentView, bool cancelWeapon)
    {
        state.OwnerMode = mode;
        state.ValidatedWeaponGapActive = false;
        state.ClimbRecoveryActive = false;
        state.ClimbRecoveryJump = false;
        state.ClimbRecoveryWorldWish = Vector3.Zero;
        state.ImmediateEdgesOrdinaryWalkOrRamp = false;
        state.RouteRequiresImminentClimb = false;
        state.ImminentClimbDir = Vector3.Zero;
        state.Active = false;
        state.AllowRepeatProjection = false;
        state.ProStrafeDecisionEligible = false;
        if (mode != TraversalOwnerMode.SettledHold)
        {
            state.YawRate = 0f;
            state.PitchRate = 0f;
        }
        state.HasLastTickYawRate = false;
        state.StrafeOffset = 0f;
        state.StrafeSide = 0;
        state.SideTicks = 0;
        if (cancelWeapon)
        {
            state.WeaponUntil = 0f;
            state.WeaponStalled = false;
            state.SlowWeaponDecisions = 0;
            state.InRecovery = false;
        }
        if (mode == TraversalOwnerMode.Inactive)
        {
            state.RouteRequiresJumpOrTransit = false;
            state.RouteRequiresGapJump = false;
            state.RouteHasAlignedJumpApproach = false;
            state.RouteHereUnreachableOrUnknown = false;
            state.RequiredGapJumpGraceTicks = 0;
            state.RequiredTransitGraceTicks = 0;
            state.RequiredGapJumpSawAirborne = false;
        }
        state.LastYaw = WrapAngle360(currentView.Y);
        state.LastPitch = Math.Clamp(QMath.NormalizeSignedAngle(currentView.X), -90f, 90f);
        state.HasView = true;
    }

    internal static Vector3 ComputeHorizontalRouteTangent(
        Player bot, in MoveIntent intent, Vector3 currentView, out bool hasDirectionalGoal)
    {
        hasDirectionalGoal = false;
        Vector3 near = intent.CorridorA - bot.Origin;
        near.Z = 0f;
        float nearLenSq = near.LengthSquared();
        Vector3 far = intent.CorridorB - bot.Origin;
        far.Z = 0f;
        float farLenSq = far.LengthSquared();

        Vector3 blended = Vector3.Zero;
        if (nearLenSq >= 16f)
        {
            blended += near * (0.65f / MathF.Sqrt(nearLenSq));
            hasDirectionalGoal = true;
        }
        if (farLenSq >= 16f)
        {
            blended += far * (0.35f / MathF.Sqrt(farLenSq));
            hasDirectionalGoal = true;
        }
        float blendedLenSq = blended.LengthSquared();
        if (blendedLenSq >= 1e-4f)
            return blended * (1f / MathF.Sqrt(blendedLenSq));

        Vector3 goal = intent.GoalPos - bot.Origin;
        goal.Z = 0f;
        float goalLenSq = goal.LengthSquared();
        if (goalLenSq >= 16f)
        {
            hasDirectionalGoal = true;
            return goal * (1f / MathF.Sqrt(goalLenSq));
        }

        Vector3 vel = new(bot.Velocity.X, bot.Velocity.Y, 0f);
        float velLenSq = vel.LengthSquared();
        if (velLenSq >= 16f)
            return vel * (1f / MathF.Sqrt(velLenSq));

        QMath.AngleVectors(new Vector3(0f, currentView.Y, 0f), out Vector3 fwd, out _, out _);
        fwd.Z = 0f;
        float fSq = fwd.LengthSquared();
        return fSq >= 1e-6f ? fwd * (1f / MathF.Sqrt(fSq)) : Vector3.UnitX;
    }

    private static float ComputeTerrainPitch(Vector3 origin, in MoveIntent intent, bool isAirborne)
    {
        Vector3 lookahead = intent.CorridorB;
        float dx = lookahead.X - origin.X;
        float dy = lookahead.Y - origin.Y;
        float hDist = MathF.Sqrt(dx * dx + dy * dy);
        if (hDist < 16f)
        {
            lookahead = intent.CorridorA;
            dx = lookahead.X - origin.X;
            dy = lookahead.Y - origin.Y;
            hDist = MathF.Sqrt(dx * dx + dy * dy);
            if (hDist < 16f)
                return 0f;
        }

        float dz = lookahead.Z - origin.Z;
        // Quake pitch is down-positive: elevated lookahead (dz > 0) produces negative pitch.
        float pitch = Math.Clamp(-MathF.Atan2(dz, MathF.Max(128f, hDist)) * Rad2Deg, -12f, 12f);
        if (isAirborne)
            pitch *= 0.5f;
        return pitch;
    }

    private static Vector3 RotateXY(Vector3 v, float rad)
    {
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        return new Vector3(v.X * c - v.Y * s, v.X * s + v.Y * c, 0f);
    }

    internal static Vector3 ProjectWorldWishToView(Vector3 worldWish, float viewYaw, float maxSpeed)
    {
        QMath.AngleVectors(new Vector3(0f, viewYaw, 0f), out Vector3 vf, out Vector3 vr, out _);
        return new Vector3(QMath.Dot(worldWish, vf), QMath.Dot(worldWish, vr), 0f) * maxSpeed;
    }
}
