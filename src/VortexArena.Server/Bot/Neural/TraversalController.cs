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

    // F4 bounded wish refinement constants (astra_wave15_spec.md §F4).
    public const float ProStrafeMaxOffsetDeg = 22.5f;
    public const float ProStrafeSlewRateDegPerSec = 180f;
    public const int ProStrafeMinSideTicks = 8;
    public const float ProStrafeMinSwitchGain = 0.5f;
    public const float ProStrafeMinUrgency = 0.60f;
    public const float ProStrafeMinClearanceQu = 128f;
    public const float ProStrafeMaxHeadingCos = 0.9063078f; // cos(25 deg)

    private const float Rad2Deg = 180f / MathF.PI;
    private const float Deg2Rad = MathF.PI / 180f;

    private static readonly float[] StrafeCandidateOffsets = { -22.5f, -15f, -7.5f, 0f, 7.5f, 15f, 22.5f };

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
        float maxRate, float maxAccel, float gain)
    {
        if (dt <= 0f || !float.IsFinite(error))
            return 0f;

        float brakeRate = MathF.Sqrt(2f * maxAccel * MathF.Abs(error));
        float cap = MathF.Min(maxRate, brakeRate);
        float desired = Math.Clamp(gain * error, -cap, cap);
        rate += Math.Clamp(desired - rate, -maxAccel * dt, maxAccel * dt);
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
        bool excludeProStrafe)
    {
        using var _prof = Prof.Sample(ProfScopeName);

        state.DecisionYawAccelNormSum = 0f;
        state.DecisionYawAccelNormCount = 0;
        state.CachedMaxSpeed = maxSpeed;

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

        // Priority 2: expert combat or synthetic expert aim (unconditional authority; cancels traversal & weapon prep).
        if (isCombatTracking || (hasFinalViewOverride && !isSettledHold))
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.ExpertCombat, currentView, cancelWeapon: true);
            return;
        }

        // Priority 3: settled hold.
        if (isSettledHold)
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.SettledHold, currentView, cancelWeapon: true);
            return;
        }

        // Priority 4: movement-weapon preparation or firing.
        bool weaponActive = false;
        if (intent.WeaponMovementAllowed)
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

            bool validatedGapApproach = IsValidatedWeaponGapApproach(bot, in intent, field);
            weaponActive = genuineSwitch
                || firingMovement
                || intent.WeaponCommitActive
                || now < state.WeaponUntil
                || validatedGapApproach;
        }
        else
        {
            state.WeaponUntil = 0f;
        }

        if (weaponActive)
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.MovementWeapon, currentView, cancelWeapon: false);
            return;
        }

        // Priority 5: swimming, ladder, jetpack (3D pitch-coupled physics), and instantaneous warp/pad/knockback
        // launch discontinuity ticks. Airborne flight AFTER a jump-pad launch retains smooth bounded gaze control
        // (so bots never stare at the ceiling on jump pads) while F4 pro-strafe and F5 ordinary speed stay excluded.
        bool specialMovement = bot.WaterLevel >= 2
            || (bot.Flags & EntFlags.WaterJump) != 0
            || bot.LadderEntity is not null
            || bot.UsingJetpack
            || discontinuity;
        if (specialMovement)
        {
            EnterNonTraversal(ref state, TraversalOwnerMode.SpecialMovement, currentView, cancelWeapon: false);
            return;
        }

        // Priority 6: local braking or guarded recenter.
        bool brakingMode = earlyBrakeActive
            || recenterActive
            || (intent.StopAtGoal && BotBrain.IsInsideLocalStopZone(bot.Origin, intent.GoalPos, field));

        TraversalOwnerMode newMode = brakingMode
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
        Vector3 routeDir = ComputeHorizontalRouteTangent(bot, in intent, currentView, out bool hasDirectionalGoal);
        state.RouteDirection = routeDir;
        float routeYaw = WrapAngle360(MathF.Atan2(routeDir.Y, routeDir.X) * Rad2Deg);

        float u = Math.Clamp(action.YawDelta / NeuralAction.MaxYawRate, -1f, 1f);
        float v = Math.Clamp(action.PitchDelta / NeuralAction.MaxPitchRate, -1f, 1f);

        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        float curYaw = WrapAngle360(currentView.Y);

        if (brakingMode)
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
            state.TargetPitch = Math.Clamp(terrainPitch + 15f * v, -20f, 25f);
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
        state.WorldWish = worldWish;
        state.CachedMoveMagnitude = MathF.Sqrt(worldWish.X * worldWish.X + worldWish.Y * worldWish.Y);

        // Never reintroduce masked movement during early brake or recenter on repeat ticks.
        state.AllowRepeatProjection = !earlyBrakeActive && !recenterActive && state.CachedMoveMagnitude > 1e-4f;

        // Evaluate F4 safe pro-strafe eligibility at decision boundary (re-checked dynamically every tick).
        state.ProStrafeDecisionEligible = !excludeProStrafe
            && !impulseVeto
            && newMode == TraversalOwnerMode.OrdinaryTraversal
            && !action.Crouch
            && !bot.IsDucked
            && state.CachedMoveMagnitude > 0.1f
            && EvaluateProStrafeDecisionSafety(bot, in intent, field, worldWish, routeDir);

        if (!state.ProStrafeDecisionEligible)
        {
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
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
        using var _prof = Prof.Sample(ProfScopeName);

        bool applyGaze = gazeEnabled;
        bool applyStrafe = proStrafeEnabled && !preserveMaskedMove;
        state.LastDecisionShadowOnly = shadowEnabled && !applyGaze && !applyStrafe;

        // Adopt external perturbations (damage shake, teleporter, pad, knockback) first.
        bool discontinuity = AdoptExternalViewAndDiscontinuities(ref state, bot, viewAngles, now);
        bool impulseVeto = IsImpulseVetoActive(ref state, bot, now);
        if (discontinuity || !state.Active || state.OwnerMode is not (TraversalOwnerMode.OrdinaryTraversal or TraversalOwnerMode.BrakingOrRecenter))
        {
            if (discontinuity)
            {
                state.YawRate = 0f;
                state.PitchRate = 0f;
                state.StrafeOffset = 0f;
                state.StrafeSide = 0;
                state.SideTicks = 0;
            }
            state.ShadowProposedYaw = WrapAngle360(viewAngles.Y);
            state.ShadowProposedPitch = Math.Clamp(QMath.NormalizeSignedAngle(viewAngles.X), -90f, 90f);
            state.ShadowProposedMove = moveValues;
            state.LastYaw = state.ShadowProposedYaw;
            state.LastPitch = state.ShadowProposedPitch;
            state.HasView = true;
            return;
        }

        // ---- F3 tick-rate camera integration ----
        float curYaw = WrapAngle360(viewAngles.Y);
        float curPitch = Math.Clamp(QMath.NormalizeSignedAngle(viewAngles.X), -90f, 90f);

        float yawRate = state.YawRate;
        float pitchRate = state.PitchRate;
        float yawError = WrapAngle180(state.TargetYaw - curYaw);
        bool pitchRecovering = state.InRecovery || MathF.Abs(curPitch) > HandoffRecoveryPitchBandDeg;
        float effectiveTargetPitch = pitchRecovering
            ? Math.Clamp(state.TargetPitch, -HandoffRecoveryTargetClampDeg, HandoffRecoveryTargetClampDeg)
            : state.TargetPitch;
        float pitchError = effectiveTargetPitch - curPitch;

        float dyaw = AdvanceAxis(yawError, ref yawRate, dt, MaxYawRate, MaxYawAccel, YawGain);
        float dpitch = AdvanceAxis(pitchError, ref pitchRate, dt, MaxPitchRate, MaxPitchAccel, PitchGain);

        float proposedYaw = WrapAngle360(curYaw + dyaw);
        float proposedPitch = Math.Clamp(curPitch + dpitch, -90f, 90f);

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

        // ---- F4 bounded airborne wish refinement & tick-rate projection ----
        float finalYaw = applyGaze ? proposedYaw : curYaw;
        Vector3 finalView = new(applyGaze ? proposedPitch : curPitch, finalYaw, 0f);

        if (preserveMaskedMove || !state.AllowRepeatProjection)
        {
            state.ShadowProposedMove = moveValues;
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
            return;
        }

        Vector3 baseWish = state.WorldWish;
        Vector3 selectedWish = baseWish;

        bool tickStrafeEligible = (proStrafeEnabled || shadowEnabled)
            && !impulseVeto
            && state.ProStrafeDecisionEligible
            && state.OwnerMode == TraversalOwnerMode.OrdinaryTraversal
            && !bot.OnGround
            && !bot.IsDucked
            && bot.WaterLevel == 0
            && (bot.Flags & EntFlags.WaterJump) == 0
            && bot.LadderEntity is null
            && !bot.UsingJetpack
            && bot.JumpPadCount == 0
            && bot.GroundEntity is null
            && state.CachedMoveMagnitude > 0.1f;

        if (tickStrafeEligible)
        {
            float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
            if (xySpeed > 180f && IsLandingEnvelopeSafe(bot, field, xySpeed, state.RouteDirection))
            {
                selectedWish = RefineAirWish(ref state, bot, field, finalView, baseWish, maxSpeed, dt, applyStrafe);
            }
            else
            {
                // Dynamic safety veto: immediately return to original authorized wish.
                state.StrafeOffset = 0f;
                state.StrafeSide = 0;
                state.SideTicks = 0;
            }
        }
        else
        {
            state.StrafeOffset = 0f;
            state.StrafeSide = 0;
            state.SideTicks = 0;
        }

        Vector3 proposedMove = ProjectWorldWishToView(selectedWish, finalYaw, maxSpeed);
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

    private static Vector3 RefineAirWish(
        ref TraversalState state,
        Player bot,
        NavField? field,
        Vector3 finalView,
        Vector3 baseWish,
        float maxSpeed,
        float dt,
        bool commitState)
    {
        MovementParameters mp = MovementParameters.FromCvars();
        Vector3 vel = bot.Velocity;
        float speedBefore = MathF.Sqrt(vel.X * vel.X + vel.Y * vel.Y);
        Vector3 velDir = speedBefore > 1e-3f ? new Vector3(vel.X / speedBefore, vel.Y / speedBefore, 0f) : state.RouteDirection;
        float baseFloorZ = field is not null ? field.GroundHeight(bot.Origin, bot.Origin.Z) : bot.Origin.Z - NavDistanceField.OriginAboveFloor;
        Vector3 routeDir = state.RouteDirection;
        float routeVelBefore = vel.X * routeDir.X + vel.Y * routeDir.Y;

        float bestScore = float.NegativeInfinity;
        float bestAngle = 0f;
        float bestSameSideScore = float.NegativeInfinity;
        float bestSameSideAngle = 0f;
        float bestSameSideGain = float.NegativeInfinity;
        float bestOtherSideGain = float.NegativeInfinity;

        int curSide = state.StrafeSide;
        bool holdSide = curSide != 0 && state.SideTicks < ProStrafeMinSideTicks;

        for (int i = 0; i < StrafeCandidateOffsets.Length; i++)
        {
            float offDeg = StrafeCandidateOffsets[i];
            Vector3 candWish = RotateXY(baseWish, offDeg * Deg2Rad);

            // Reject candidates with no forward route component.
            if (candWish.X * routeDir.X + candWish.Y * routeDir.Y <= 0f)
                continue;

            Vector3 candMove = ProjectWorldWishToView(candWish, finalView.Y, maxSpeed);
            Vector3 nextVel = PlayerPhysics.EvaluateAirAcceleration(vel, in mp, bot.IsDucked, finalView, candMove, dt);
            float speedAfter = MathF.Sqrt(nextVel.X * nextVel.X + nextVel.Y * nextVel.Y);

            // Zero-alloc swept hull + ledge/hazard check on every non-zero candidate redirection so
            // pro-strafe wish refinement cannot steer the player hull into walls, ledges, or hazards.
            if (MathF.Abs(offDeg) > 0.05f
                && !IsCandidateHullAndFloorSafe(bot, field, velDir, candWish, offDeg, speedAfter, baseFloorZ))
            {
                continue;
            }

            float speedGain = speedAfter - speedBefore;
            float routeGain = (nextVel.X * routeDir.X + nextVel.Y * routeDir.Y) - routeVelBefore;
            float score = speedGain + 0.20f * routeGain;

            if (score > bestScore)
            {
                bestScore = score;
                bestAngle = offDeg;
            }

            int candSide = offDeg > 0.1f ? 1 : (offDeg < -0.1f ? -1 : 0);
            if (curSide != 0)
            {
                if (candSide == curSide || candSide == 0)
                {
                    if (score > bestSameSideScore)
                    {
                        bestSameSideScore = score;
                        bestSameSideAngle = offDeg;
                    }
                    if (speedGain > bestSameSideGain)
                        bestSameSideGain = speedGain;
                }
                else if (speedGain > bestOtherSideGain)
                {
                    bestOtherSideGain = speedGain;
                }
            }
        }

        if (bestScore <= float.NegativeInfinity)
            return baseWish;

        float chosenAngle = bestAngle;
        int chosenSide = chosenAngle > 0.1f ? 1 : (chosenAngle < -0.1f ? -1 : 0);

        if (curSide != 0 && chosenSide != 0 && chosenSide != curSide)
        {
            bool insufficientAdvantage = (bestOtherSideGain - bestSameSideGain) < ProStrafeMinSwitchGain;
            if ((holdSide || insufficientAdvantage) && bestSameSideScore > float.NegativeInfinity)
            {
                chosenAngle = bestSameSideAngle;
                chosenSide = curSide;
            }
        }

        float prevOff = state.StrafeOffset;
        float maxStep = ProStrafeSlewRateDegPerSec * dt;
        float slewed = Math.Clamp(
            prevOff + Math.Clamp(chosenAngle - prevOff, -maxStep, maxStep),
            -ProStrafeMaxOffsetDeg,
            ProStrafeMaxOffsetDeg);

        Vector3 slewedWish = RotateXY(baseWish, slewed * Deg2Rad);
        if (MathF.Abs(slewed) > 0.05f
            && !IsCandidateHullAndFloorSafe(bot, field, velDir, slewedWish, slewed, speedBefore, baseFloorZ))
        {
            slewed = 0f;
            chosenSide = 0;
            slewedWish = baseWish;
        }

        if (commitState)
        {
            state.StrafeOffset = slewed;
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
            else if (MathF.Abs(slewed) <= 0.05f)
            {
                state.StrafeSide = 0;
                state.SideTicks = 0;
            }
            else if (state.StrafeSide != 0)
            {
                state.SideTicks++;
            }
        }

        return slewedWish;
    }

    private static bool EvaluateProStrafeDecisionSafety(
        Player bot, in MoveIntent intent, NavField? field, Vector3 worldWish, Vector3 routeDir)
    {
        if (intent.Route is null || intent.Urgency < ProStrafeMinUrgency)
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

        // Require nonzero forward progress wish along route.
        if (worldWish.X * routeDir.X + worldWish.Y * routeDir.Y <= 0.1f)
            return false;

        // Check first 3 upcoming route segments (0..2 = 600 qu) for confidence=1, clearance>=128, no hazard, flat/step only.
        float[]? extra = intent.PrecomputedRibbonExtra;
        float[]? hazards = intent.PrecomputedRibbonHazards;
        Vector3[]? pts = intent.PrecomputedRibbonPoints;
        if (extra is null || hazards is null || pts is null
            || extra.Length < 12 || hazards.Length < 3 || pts.Length < 3)
        {
            return false;
        }

        for (int i = 0; i < 3; i++)
        {
            int o = i * NeuralObservation.RibbonExtraChannels;
            float clearance = extra[o + 0] * 288f;
            float category = extra[o + 2];
            float confidence = extra[o + 3];

            if (confidence < 0.99f)
                return false;
            if (clearance < ProStrafeMinClearanceQu)
                return false;
            if (hazards[i] > 0.01f)
                return false;
            // Transitions limited to FlatWalk (0.00) or StepOrSlope (0.25).
            if (category < -0.01f || category > 0.26f)
                return false;
        }

        // Heading change over next 600 qu <= 25 deg.
        Vector3 prevPt = bot.Origin;
        Vector3 prevDir = routeDir;
        for (int i = 0; i < 3; i++)
        {
            Vector3 seg = pts[i] - prevPt;
            seg.Z = 0f;
            float lenSq = seg.LengthSquared();
            if (lenSq >= 64f)
            {
                Vector3 segDir = seg * (1f / MathF.Sqrt(lenSq));
                if (segDir.X * prevDir.X + segDir.Y * prevDir.Y < ProStrafeMaxHeadingCos)
                    return false;
                if (segDir.X * routeDir.X + segDir.Y * routeDir.Y < ProStrafeMaxHeadingCos)
                    return false;
                prevDir = segDir;
            }
            prevPt = pts[i];
        }

        // Validate lateral hull margins (±24 qu) and landing clearance on the navfield.
        if (field is not null)
        {
            Vector3 lat = new(-routeDir.Y, routeDir.X, 0f);
            float baseFloor = field.GroundHeight(bot.Origin, bot.Origin.Z);
            for (int side = -1; side <= 1; side += 2)
            {
                Vector3 probe = bot.Origin + routeDir * 128f + lat * (side * 24f);
                if (!field.TrySampleBelow(probe, out FloorSpan sp)
                    || !sp.Has(NavContent.Standable)
                    || sp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Water)
                    || sp.Clearance < NavField.MinStandClearance
                    || MathF.Abs(sp.FloorZ - baseFloor) > BotNavigation.JumpStepHeight)
                {
                    return false;
                }
            }

            // Conservative braking + landing envelope check; probe further when > 600 qu.
            float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
            float airTime = EstimateBallisticAirTime(bot, field);
            float requiredClear = xySpeed * MathF.Max(airTime, 0.20f) + (xySpeed * xySpeed) / (2f * 1200f) + 96f;
            if (requiredClear > 600f)
            {
                int neededSegs = Math.Min(NeuralObservation.RouteSamples, (int)MathF.Ceiling(requiredClear / NeuralObservation.RouteSpacing));
                for (int i = 3; i < neededSegs; i++)
                {
                    int o = i * NeuralObservation.RibbonExtraChannels;
                    if (o + 3 >= extra.Length || i >= hazards.Length) return false;
                    if (extra[o + 3] < 0.99f || extra[o + 0] * 288f < ProStrafeMinClearanceQu
                        || hazards[i] > 0.01f || extra[o + 2] < -0.01f || extra[o + 2] > 0.26f)
                    {
                        return false;
                    }
                }
                // Extra route/hull probe beyond ribbon when speed demands > 1200 qu.
                if (requiredClear > 1200f)
                {
                    Vector3 farProbe = bot.Origin + routeDir * MathF.Min(requiredClear, 1800f);
                    if (!field.TrySampleBelow(farProbe, out FloorSpan farSp)
                        || !farSp.Has(NavContent.Standable)
                        || farSp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Water)
                        || farSp.Clearance < ProStrafeMinClearanceQu)
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool IsLandingEnvelopeSafe(Player bot, NavField? field, float xySpeed, Vector3 routeDir)
    {
        if (field is null)
            return false;

        float airTime = EstimateBallisticAirTime(bot, field);
        float predictDist = MathF.Max(64f, xySpeed * MathF.Max(airTime, 0.15f));
        Vector3 velDir = new(bot.Velocity.X / xySpeed, bot.Velocity.Y / xySpeed, 0f);
        float baseFloorZ = field.GroundHeight(bot.Origin, bot.Origin.Z);
        if (!IsCandidateHullAndFloorSafe(bot, field, velDir, Vector3.Zero, offsetDeg: 0f, xySpeed, baseFloorZ))
            return false;

        Vector3 landPos = bot.Origin + velDir * predictDist;
        if (!field.TrySampleBelow(landPos, out FloorSpan landSp)
            || !landSp.Has(NavContent.Standable)
            || landSp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Water)
            || landSp.Clearance < NavField.MinStandClearance)
        {
            return false;
        }

        // Lateral margins at predicted landing.
        Vector3 lat = new(-routeDir.Y, routeDir.X, 0f);
        for (int side = -1; side <= 1; side += 2)
        {
            Vector3 sideProbe = landPos + lat * (side * 24f);
            if (!field.TrySampleBelow(sideProbe, out FloorSpan sp)
                || !sp.Has(NavContent.Standable)
                || sp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Water))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsCandidateHullAndFloorSafe(
        Player bot, NavField? field, Vector3 velDir, Vector3 candWish, float offsetDeg, float speed, float baseFloorZ)
    {
        float sweepDist = Math.Clamp(speed * 0.25f, 96f, 224f);
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        // Include lateral safety margin (±24 qu total half-width, matching decision-boundary margin).
        Vector3 sweepMins = new(mins.X - 8f, mins.Y - 8f, mins.Z);
        Vector3 sweepMaxs = new(maxs.X + 8f, maxs.Y + 8f, maxs.Z);

        Vector3 sweepDir = MathF.Abs(offsetDeg) > 0.05f
            ? RotateXY(velDir, offsetDeg * Deg2Rad)
            : velDir;
        if (!IsSingleSweepSafe(bot, field, sweepDir, sweepDist, sweepMins, sweepMaxs, baseFloorZ))
            return false;

        // Also sweep the wish-steered blended trajectory so a candidate wish pushing laterally into
        // a nearby wall, ledge, or hazard is vetoed even when offsetDeg points back toward velocity.
        float wishLenSq = candWish.X * candWish.X + candWish.Y * candWish.Y;
        if (wishLenSq > 1e-4f)
        {
            float inv = 1f / MathF.Sqrt(wishLenSq);
            Vector3 blend = new(velDir.X + 0.5f * candWish.X * inv, velDir.Y + 0.5f * candWish.Y * inv, 0f);
            float bLenSq = blend.LengthSquared();
            if (bLenSq > 1e-4f)
            {
                Vector3 blendDir = blend * (1f / MathF.Sqrt(bLenSq));
                if (!IsSingleSweepSafe(bot, field, blendDir, sweepDist, sweepMins, sweepMaxs, baseFloorZ))
                    return false;
            }
        }

        return true;
    }

    private static bool IsSingleSweepSafe(
        Player bot, NavField? field, Vector3 sweepDir, float sweepDist,
        Vector3 sweepMins, Vector3 sweepMaxs, float baseFloorZ)
    {
        Vector3 start = bot.Origin;
        Vector3 mid = new(start.X + sweepDir.X * (sweepDist * 0.5f), start.Y + sweepDir.Y * (sweepDist * 0.5f), start.Z);
        Vector3 end = new(start.X + sweepDir.X * sweepDist, start.Y + sweepDir.Y * sweepDist, start.Z);

        if (Api.Services is not null)
        {
            TraceResult tr = Api.Trace.Trace(start, sweepMins, sweepMaxs, end, MoveFilter.NoMonsters, bot);
            if (tr.StartSolid || tr.AllSolid || (tr.Fraction < 1f && tr.PlaneNormal.Z < 0.7f))
                return false;

            const int HazardLiquids = SuperContents.Lava | SuperContents.Slime | SuperContents.Water;
            if ((Api.Trace.PointContents(mid) & HazardLiquids) != 0
                || (Api.Trace.PointContents(end) & HazardLiquids) != 0)
                return false;
            if ((Api.Trace.PointContents(new Vector3(mid.X, mid.Y, mid.Z - 48f)) & HazardLiquids) != 0
                || (Api.Trace.PointContents(new Vector3(end.X, end.Y, end.Z - 48f)) & HazardLiquids) != 0)
                return false;
        }

        if (field is not null)
        {
            if (!IsSafeFloorSpan(field, mid, baseFloorZ) || !IsSafeFloorSpan(field, end, baseFloorZ))
                return false;
        }

        return true;
    }

    private static bool IsSafeFloorSpan(NavField field, Vector3 probe, float baseFloorZ)
    {
        if (!field.TrySampleBelow(probe, out FloorSpan sp))
            return false;
        if (!sp.Has(NavContent.Standable))
            return false;
        if (sp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void | NavContent.Water))
            return false;
        if (sp.Clearance < NavField.MinStandClearance)
            return false;
        if (MathF.Abs(sp.FloorZ - baseFloorZ) > BotNavigation.JumpStepHeight)
            return false;
        return true;
    }

    private static float EstimateBallisticAirTime(Player bot, NavField? field)
    {
        if (bot.OnGround) return 0f;
        float floorZ = field is not null ? field.GroundHeight(bot.Origin, bot.Origin.Z) + NavDistanceField.OriginAboveFloor : bot.Origin.Z;
        float h = MathF.Max(0f, bot.Origin.Z - floorZ);
        float vz = bot.Velocity.Z;
        const float g = 800f; // stock sv_gravity
        float disc = vz * vz + 2f * g * h;
        return disc > 0f ? MathF.Max(0f, (vz + MathF.Sqrt(disc)) / g) : 0f;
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

    private static void EnterNonTraversal(ref TraversalState state, TraversalOwnerMode mode, Vector3 currentView, bool cancelWeapon)
    {
        state.OwnerMode = mode;
        state.Active = false;
        state.AllowRepeatProjection = false;
        state.ProStrafeDecisionEligible = false;
        state.YawRate = 0f;
        state.PitchRate = 0f;
        state.HasLastTickYawRate = false;
        state.StrafeOffset = 0f;
        state.StrafeSide = 0;
        state.SideTicks = 0;
        if (cancelWeapon)
        {
            state.WeaponUntil = 0f;
            state.InRecovery = false;
        }
        state.LastYaw = WrapAngle360(currentView.Y);
        state.LastPitch = Math.Clamp(QMath.NormalizeSignedAngle(currentView.X), -90f, 90f);
        state.HasView = true;
    }

    private static Vector3 ComputeHorizontalRouteTangent(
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

    private static Vector3 ProjectWorldWishToView(Vector3 worldWish, float viewYaw, float maxSpeed)
    {
        QMath.AngleVectors(new Vector3(0f, viewYaw, 0f), out Vector3 vf, out Vector3 vr, out _);
        return new Vector3(QMath.Dot(worldWish, vf), QMath.Dot(worldWish, vr), 0f) * maxSpeed;
    }
}
