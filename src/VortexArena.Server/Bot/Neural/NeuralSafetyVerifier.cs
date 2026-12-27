using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>Candidate action class evaluated by <see cref="NeuralSafetyVerifier"/> (Wave 16 F3).</summary>
public enum SafetyAlternativeKind : byte
{
    None = 0,
    Brake = 1,
    NoJump = 2,
    Left = 3,
    Right = 4,
    Continue = 5,
    Jump = 6,
}

/// <summary>Zero-allocation result of one training-only <see cref="NeuralSafetyVerifier"/> check.</summary>
public readonly struct SafetyVerificationResult
{
    public readonly bool Evaluated;
    public readonly bool ChosenUnsafe;
    public readonly bool SuppressedBySafeTransit;
    public readonly bool SafeAlternativeFound;
    public readonly SafetyAlternativeKind BestAlternative;
    public readonly float Penalty;

    public SafetyVerificationResult(
        bool evaluated,
        bool chosenUnsafe,
        bool suppressedBySafeTransit,
        bool safeAlternativeFound,
        SafetyAlternativeKind bestAlternative,
        float penalty)
    {
        Evaluated = evaluated;
        ChosenUnsafe = chosenUnsafe;
        SuppressedBySafeTransit = suppressedBySafeTransit;
        SafeAlternativeFound = safeAlternativeFound;
        BestAlternative = bestAlternative;
        Penalty = penalty;
    }

    public static SafetyVerificationResult Skipped => default;
}

/// <summary>
/// Wave 16 F3: Reusable, zero-allocation training-only forward physics trajectory safety verifier.
///
/// <para>Shares the game's real <see cref="PlayerPhysics"/> stepping (<c>1/64 s</c> tick, <c>4</c> ticks per
/// decision) on a private scratch <see cref="Entity"/> owned by the verifier (setting <c>Owner = bot</c> so
/// collision traces ignore the live player with zero mutation of <see cref="Player"/> or <see cref="GameWorld"/>).
/// Strictly gated off (<c>0</c> runtime cost) in <c>BenchMode</c>, live server play, Stage 12 <c>ArrivalHold</c>,
/// and whenever <c>bot_neural_safety_verifier == 0</c>.</para>
/// </summary>
public sealed class NeuralSafetyVerifier
{
    /// <summary>Simulation physics tick used by trajectory rollouts (64 Hz = 1/64 s).</summary>
    public const float SimTickSeconds = 1f / 64f;

    /// <summary>Physics ticks per neural decision (4 ticks at 64 Hz = 16 Hz).</summary>
    public const int TicksPerDecision = 4;

    /// <summary>Short forecast horizon (ticks) when the candidate remains grounded.</summary>
    public const int ShortForecastTicks = 32;

    /// <summary>Extended forecast horizon (ticks) when the candidate enters airborne flight.</summary>
    public const int ExtendedForecastTicks = 64;

    /// <summary>Maximum plausible physical alternatives evaluated when the chosen action is unsafe.</summary>
    public const int MaxAlternatives = 6;

    /// <summary>Minimum consecutive grounded non-lethal supported ticks required to certify a safe landing.</summary>
    public const int MinSafeSupportedTicks = 8;

    /// <summary>Strict upper bound on per-decision training-only hazard penalty (Astra §8 F3).</summary>
    public const float MaxHazardPenalty = 0.10f;

    /// <summary>Base penalty when a grounded bot chooses an unrecoverable fatal transition despite a safe alternative.</summary>
    public const float BaseUnsafePenalty = 0.08f;

    /// <summary>Additional jump-safety penalty when the unsafe transition commanded Jump (total clamped to 0.10).</summary>
    public const float UnsafeJumpPenalty = 0.02f;

    /// <summary>Maximum allowed route-distance regression (qu) for a candidate alternative to preserve meaningful progress.</summary>
    public const float MaxAlternativeRouteRegression = 160f;

    private sealed class ScratchMoveInput : IMovementInput
    {
        public Vector3 ViewAngles { get; set; }
        public Vector3 MoveValues { get; set; }
        public float FrameTime { get; set; } = SimTickSeconds;
        public bool ButtonJump { get; set; }
        public bool ButtonCrouch { get; set; }
        public bool ButtonUse => false;
        public bool ButtonAttack1 => false;
        public bool ButtonAttack2 => false;
        public bool Predicted => true;
    }

    private enum RolloutOutcome : byte
    {
        Safe = 0,
        SafeTransit = 1,
        UnsafeLethal = 2,
    }

    private readonly PlayerPhysics _physics = new();
    private readonly Entity _scratch = new();
    private readonly ScratchMoveInput _input = new();

    /// <summary>True when <c>bot_neural_safety_verifier</c> is enabled via cvar (default false).</summary>
    public static bool CvarEnabled => Cvars.FloatOr("bot_neural_safety_verifier", 0f) != 0f;

    // Diagnostic counters (value types, zero allocations).
    public long VerificationsRun { get; private set; }
    public long UnsafeChosenCount { get; private set; }
    public long SafeAlternativeFoundCount { get; private set; }
    public long PenaltiesApplied { get; private set; }
    public double TotalPenaltySum { get; private set; }

    public void ResetStats()
    {
        VerificationsRun = 0;
        UnsafeChosenCount = 0;
        SafeAlternativeFoundCount = 0;
        PenaltiesApplied = 0;
        TotalPenaltySum = 0.0;
    }

    /// <summary>
    /// Evaluate <paramref name="chosenAction"/> for a grounded training bot near an exposed or hazard edge.
    /// Allocates 0 bytes on the managed heap and never mutates <paramref name="bot"/> or world state.
    /// </summary>
    public SafetyVerificationResult Evaluate(
        Player bot,
        in NeuralAction chosenAction,
        Vector3 referenceFrame,
        ReadOnlySpan<float> observation,
        NavField? field,
        NavDistanceField? route,
        MapFeatures? features,
        float now,
        float maxSpeed,
        float worldMinsZ,
        bool isStage12 = false)
    {
        if (isStage12 || bot.IsDead || bot.Health <= 0f || !bot.OnGround || bot.WaterLevel > 0 || bot.LadderEntity is not null)
            return SafetyVerificationResult.Skipped;
        if (Api.Services is null || (field is null && features is null))
            return SafetyVerificationResult.Skipped;

        // Suppress immediately when standing inside or actively riding a validated jump pad / teleporter / warpzone.
        if (BotBrain.IsInSafeJumpPadFlight(bot, field, features, now))
            return new SafetyVerificationResult(false, false, suppressedBySafeTransit: true, false, SafetyAlternativeKind.None, 0f);
        if (features is not null && IsInsideValidatedTransit(bot.Origin, field, features))
            return new SafetyVerificationResult(false, false, suppressedBySafeTransit: true, false, SafetyAlternativeKind.None, 0f);

        // Trigger ONLY when grounded near an exposed/hazard edge:
        // (1) any 5x5 patch void/lava cell active, OR (2) projected landing warning active, OR (3) missing floor ahead.
        if (!IsNearExposedOrHazardEdge(bot, in chosenAction, referenceFrame, observation, field, features))
            return SafetyVerificationResult.Skipped;

        VerificationsRun++;

        float startDist = route is not null ? route.DistanceAt(bot.Origin) : 0f;
        float viewYaw = WrapAngle360(bot.ViewAngles.Y + chosenAction.YawDelta);
        float viewPitch = Math.Clamp(bot.ViewAngles.X + chosenAction.PitchDelta, -90f, 90f);
        Vector3 chosenView = new(viewPitch, viewYaw, 0f);
        Vector3 chosenMove = ActionSpace.ToMoveValues(in chosenAction, referenceFrame, viewYaw, maxSpeed);

        RolloutOutcome chosenOutcome = RolloutCandidate(
            bot,
            chosenMove,
            chosenView,
            initialJump: chosenAction.Jump,
            crouch: chosenAction.Crouch,
            brakeMode: false,
            field,
            route,
            features,
            maxSpeed,
            worldMinsZ,
            out _);

        if (chosenOutcome == RolloutOutcome.SafeTransit)
            return new SafetyVerificationResult(true, false, suppressedBySafeTransit: true, false, SafetyAlternativeKind.None, 0f);

        if (chosenOutcome == RolloutOutcome.Safe)
            return new SafetyVerificationResult(true, false, suppressedBySafeTransit: false, false, SafetyAlternativeKind.None, 0f);

        UnsafeChosenCount++;

        // Chosen action leads to an unrecoverable lethal/void/lava transition.
        // Evaluate up to 6 plausible physical alternatives (brake, no-jump, left, right, continue, jump).
        Vector3 baseHeading = ResolveBaseHeading(bot, in chosenAction, referenceFrame);
        Vector3 leftDir = new(-baseHeading.Y, baseHeading.X, 0f);
        Vector3 rightDir = new(baseHeading.Y, -baseHeading.X, 0f);
        Vector3 curView = new(Math.Clamp(bot.ViewAngles.X, -90f, 90f), WrapAngle360(bot.ViewAngles.Y), 0f);

        SafetyAlternativeKind bestAlt = SafetyAlternativeKind.None;
        float bestAltDist = float.MaxValue;

        for (int ci = 0; ci < MaxAlternatives; ci++)
        {
            SafetyAlternativeKind kind = ci switch
            {
                0 => SafetyAlternativeKind.Brake,
                1 => SafetyAlternativeKind.NoJump,
                2 => SafetyAlternativeKind.Left,
                3 => SafetyAlternativeKind.Right,
                4 => SafetyAlternativeKind.Continue,
                _ => SafetyAlternativeKind.Jump,
            };

            // Avoid duplicating the exact chosen action when testing no-jump / jump.
            if (kind == SafetyAlternativeKind.NoJump && !chosenAction.Jump)
                continue;
            if (kind == SafetyAlternativeKind.Jump && chosenAction.Jump)
                continue;

            Vector3 altMove;
            Vector3 altView;
            bool altJump = false;
            bool altBrake = false;

            switch (kind)
            {
                case SafetyAlternativeKind.Brake:
                    altMove = Vector3.Zero;
                    altView = curView;
                    altBrake = true;
                    break;
                case SafetyAlternativeKind.NoJump:
                    altMove = chosenMove;
                    altView = chosenView;
                    altJump = false;
                    break;
                case SafetyAlternativeKind.Left:
                    altMove = ProjectWorldDirToMoveValues(leftDir, curView.Y, maxSpeed);
                    altView = curView;
                    break;
                case SafetyAlternativeKind.Right:
                    altMove = ProjectWorldDirToMoveValues(rightDir, curView.Y, maxSpeed);
                    altView = curView;
                    break;
                case SafetyAlternativeKind.Continue:
                    altMove = ProjectWorldDirToMoveValues(baseHeading, curView.Y, maxSpeed);
                    altView = curView;
                    break;
                default: // SafetyAlternativeKind.Jump
                    altMove = chosenMove.LengthSquared() > 1f
                        ? chosenMove
                        : ProjectWorldDirToMoveValues(baseHeading, curView.Y, maxSpeed);
                    altView = chosenView;
                    altJump = true;
                    break;
            }

            RolloutOutcome altOutcome = RolloutCandidate(
                bot,
                altMove,
                altView,
                initialJump: altJump,
                crouch: false,
                brakeMode: altBrake,
                field,
                route,
                features,
                maxSpeed,
                worldMinsZ,
                out Vector3 altEndPos);

            if (altOutcome == RolloutOutcome.UnsafeLethal)
                continue;

            // Verify alternative preserves meaningful route progress (never reward fleeing into an unreachable spot).
            if (route is not null)
            {
                float endDist = route.DistanceAt(altEndPos);
                if (endDist >= NavDistanceField.Unreachable)
                    continue;
                if (startDist < NavDistanceField.Unreachable && endDist > startDist + MaxAlternativeRouteRegression)
                    continue;
                if (endDist < bestAltDist)
                {
                    bestAltDist = endDist;
                    bestAlt = kind;
                }
            }
            else
            {
                bestAlt = kind;
                break;
            }
        }

        if (bestAlt == SafetyAlternativeKind.None)
            return new SafetyVerificationResult(true, true, false, false, SafetyAlternativeKind.None, 0f);

        SafeAlternativeFoundCount++;
        float penalty = chosenAction.Jump ? (BaseUnsafePenalty + UnsafeJumpPenalty) : BaseUnsafePenalty;
        penalty = Math.Clamp(penalty, 0f, MaxHazardPenalty);
        PenaltiesApplied++;
        TotalPenaltySum += penalty;

        return new SafetyVerificationResult(
            evaluated: true,
            chosenUnsafe: true,
            suppressedBySafeTransit: false,
            safeAlternativeFound: true,
            bestAlternative: bestAlt,
            penalty: penalty);
    }

    private static bool IsNearExposedOrHazardEdge(
        Player bot,
        in NeuralAction chosenAction,
        Vector3 referenceFrame,
        ReadOnlySpan<float> observation,
        NavField? field,
        MapFeatures? features)
    {
        // 1. Check 5x5 local terrain patch void (offset +4) or lava/lethal (offset +5) channels (322..521).
        if (observation.Length >= NeuralObservation.OffPatch + NavField.PatchFloats)
        {
            int patchBase = NeuralObservation.OffPatch;
            for (int k = 0; k < NavField.PatchCells; k++)
            {
                int cellOff = patchBase + k * NavField.PatchChannels;
                if (observation[cellOff] <= 0f) continue; // unavailable/missing handled below
                if (observation[cellOff + 4] > 0.5f || observation[cellOff + 5] > 0.25f)
                    return true;
            }
        }

        // 2. Check projected landing warning channel (offset 574 = OffContext + 28).
        if (observation.Length >= NeuralObservation.Size
            && observation[NeuralObservation.OffContext + 28] > 0.5f)
        {
            return true;
        }

        // 3. Check missing floor / sheer drop / lethal floor ahead along velocity or chosen movement direction.
        Vector3 dir = ResolveBaseHeading(bot, in chosenAction, referenceFrame);
        Vector3 origin = bot.Origin;
        float ownFloorZ = origin.Z - NavDistanceField.OriginAboveFloor;
        ReadOnlySpan<float> probeDists = stackalloc float[] { 48f, 96f, 144f };

        for (int i = 0; i < probeDists.Length; i++)
        {
            Vector3 probe = new(origin.X + dir.X * probeDists[i], origin.Y + dir.Y * probeDists[i], origin.Z);

            // Skip probes blocked by a solid wall at waist height (cannot fall off a walled edge).
            if (Api.Services is not null)
            {
                TraceResult wall = Api.Trace.Trace(
                    origin + new Vector3(0f, 0f, 16f), Vector3.Zero, Vector3.Zero,
                    probe + new Vector3(0f, 0f, 16f), MoveFilter.NoMonsters, bot);
                if (wall.StartSolid || wall.AllSolid || wall.Fraction < 0.99f)
                    break;
            }

            if (features is not null && features.TryFind(probe, MapFeatureKind.Hurt, out _))
                return true;

            if (field is not null)
            {
                if (!field.TrySampleBelow(probe, out FloorSpan sp))
                    return true; // missing floor ahead!
                if (sp.Has(NavContent.Void | NavContent.Lethal))
                    return true;
                if (ownFloorZ - sp.FloorZ >= 192f)
                    return true; // sheer drop-off ahead
            }
            else if (Api.Services is not null)
            {
                TraceResult down = Api.Trace.Trace(probe, Vector3.Zero, Vector3.Zero,
                    probe - new Vector3(0f, 0f, 256f), MoveFilter.NoMonsters, bot);
                if (down.Fraction >= 1f
                    || (down.DpHitContents & (SuperContents.Lava | SuperContents.Sky)) != 0
                    || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private RolloutOutcome RolloutCandidate(
        Player bot,
        Vector3 moveValues,
        Vector3 viewAngles,
        bool initialJump,
        bool crouch,
        bool brakeMode,
        NavField? field,
        NavDistanceField? route,
        MapFeatures? features,
        float maxSpeed,
        float worldMinsZ,
        out Vector3 endOrigin)
    {
        SeedScratchEntity(bot);
        try
        {
            float startOriginZ = bot.Origin.Z;
            Vector3 mins = _scratch.Mins;
            Vector3 maxs = _scratch.Maxs;
            int horizon = ShortForecastTicks;
            bool wentAirborne = false;
            int safeSupportedTicks = 0;

            for (int t = 0; t < horizon; t++)
            {
                Vector3 tickMove;
                if (brakeMode)
                {
                    float vx = _scratch.Velocity.X, vy = _scratch.Velocity.Y;
                    float spdSq = vx * vx + vy * vy;
                    if (spdSq > 225f) // > 15 qu/s: counter-brake directly against current velocity
                    {
                        float invSpd = 1f / MathF.Sqrt(spdSq);
                        tickMove = ProjectWorldDirToMoveValues(new Vector3(-vx * invSpd, -vy * invSpd, 0f), viewAngles.Y, maxSpeed);
                    }
                    else
                    {
                        tickMove = Vector3.Zero;
                    }
                }
                else
                {
                    tickMove = moveValues;
                }

                _input.ViewAngles = viewAngles;
                _input.MoveValues = tickMove;
                _input.FrameTime = SimTickSeconds;
                _input.ButtonJump = initialJump && t < TicksPerDecision;
                _input.ButtonCrouch = crouch;

                Vector3 prevOrg = _scratch.Origin;
                _physics.Move(_scratch, _input);
                Vector3 curOrg = _scratch.Origin;

                // 1. Suppress hazard shaping if the trajectory enters a validated safe jump pad, teleporter, or warpzone.
                if (features is not null && IsInsideValidatedTransit(curOrg, field, features))
                {
                    endOrigin = curOrg;
                    return RolloutOutcome.SafeTransit;
                }

                // 2. Hard lethal checks: world void bounds, trigger_hurt hull overlap, lava/sky contents.
                if (curOrg.Z < worldMinsZ - 64f)
                {
                    endOrigin = curOrg;
                    return RolloutOutcome.UnsafeLethal;
                }

                if (features is not null
                    && (features.OverlapsHurtBox(curOrg + mins, curOrg + maxs)
                        || features.SweptHullOverlapsHurt(prevOrg, curOrg, mins, maxs)))
                {
                    endOrigin = curOrg;
                    return RolloutOutcome.UnsafeLethal;
                }

                int pc = Api.Trace.PointContents(curOrg)
                    | Api.Trace.PointContents(new Vector3(curOrg.X, curOrg.Y, curOrg.Z + mins.Z + 4f));
                if ((pc & (SuperContents.Lava | SuperContents.Sky)) != 0)
                {
                    endOrigin = curOrg;
                    return RolloutOutcome.UnsafeLethal;
                }

                if (_scratch.OnGround)
                {
                    bool safeFloor = true;
                    if ((pc & SuperContents.Slime) != 0)
                        safeFloor = false;

                    if (safeFloor && field is not null)
                    {
                        if (field.TrySampleBelow(curOrg, out FloorSpan sp))
                        {
                            if (sp.Has(NavContent.Lethal | NavContent.Void))
                            {
                                endOrigin = curOrg;
                                return RolloutOutcome.UnsafeLethal;
                            }
                            if (!sp.Has(NavContent.Standable) || sp.Has(NavContent.Harmful))
                                safeFloor = false;
                        }
                    }

                    if (safeFloor)
                    {
                        safeSupportedTicks++;
                        // Early-exit SAFE once >= 8 consecutive safe supported ticks occur after landing (or after short horizon).
                        if (safeSupportedTicks >= MinSafeSupportedTicks && (wentAirborne || t >= ShortForecastTicks - 1))
                        {
                            if (route is null || route.DistanceAt(curOrg) < NavDistanceField.Unreachable)
                            {
                                endOrigin = curOrg;
                                return RolloutOutcome.Safe;
                            }
                        }
                    }
                    else
                    {
                        safeSupportedTicks = 0;
                    }
                }
                else
                {
                    safeSupportedTicks = 0;
                    if (!wentAirborne)
                    {
                        wentAirborne = true;
                        horizon = ExtendedForecastTicks;
                    }

                    // Deep unrecoverable-fall early exit (only after dropping > 384 qu below takeoff so downward
                    // gap jumps onto lower safe platforms are never falsely aborted mid-flight).
                    if (curOrg.Z < startOriginZ - 384f && _scratch.Velocity.Z < -320f && (t & 3) == 0)
                    {
                        if (IsAirborneDropUnrecoverable(curOrg, mins, maxs, field, features, worldMinsZ))
                        {
                            endOrigin = curOrg;
                            return RolloutOutcome.UnsafeLethal;
                        }
                    }
                }
            }

            endOrigin = _scratch.Origin;
            if (safeSupportedTicks >= MinSafeSupportedTicks)
            {
                if (route is null || route.DistanceAt(endOrigin) < NavDistanceField.Unreachable)
                    return RolloutOutcome.Safe;
            }

            // Still airborne at end of 64-tick forecast -> check whether landing directly beneath is unrecoverable.
            if (!_scratch.OnGround)
            {
                if (IsAirborneDropUnrecoverable(endOrigin, mins, maxs, field, features, worldMinsZ))
                    return RolloutOutcome.UnsafeLethal;
                return RolloutOutcome.Safe;
            }

            return safeSupportedTicks > 0 ? RolloutOutcome.Safe : RolloutOutcome.UnsafeLethal;
        }
        finally
        {
            // Never pin live Player or GameWorld entities across world retirement!
            _scratch.Owner = null;
            _scratch.GroundEntity = null;
        }
    }

    private static bool IsAirborneDropUnrecoverable(Vector3 origin, Vector3 mins, Vector3 maxs,
        NavField? field, MapFeatures? features, float worldMinsZ)
    {
        Vector3 downEnd = new(origin.X, origin.Y, MathF.Max(worldMinsZ - 128f, origin.Z - 1024f));
        TraceResult tr = Api.Trace.Trace(origin, mins, maxs, downEnd, MoveFilter.NoMonsters, null);
        if (tr.StartSolid || tr.AllSolid)
            return false;
        if (tr.Fraction >= 1f || tr.EndPos.Z < worldMinsZ - 64f)
            return true;
        if ((tr.DpHitContents & (SuperContents.Lava | SuperContents.Sky)) != 0
            || (tr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
            return true;
        if (features is not null
            && (features.SweptHullOverlapsHurt(origin, tr.EndPos, mins, maxs)
                || features.OverlapsHurtBox(tr.EndPos + mins, tr.EndPos + maxs)))
            return true;
        int pc = Api.Trace.PointContents(tr.EndPos)
            | Api.Trace.PointContents(new Vector3(tr.EndPos.X, tr.EndPos.Y, tr.EndPos.Z + mins.Z + 4f));
        if ((pc & (SuperContents.Lava | SuperContents.Sky)) != 0)
            return true;
        if (field is not null && field.TrySampleBelow(tr.EndPos, out FloorSpan sp)
            && sp.Has(NavContent.Lethal | NavContent.Void))
            return true;
        return false;
    }

    private static bool IsInsideValidatedTransit(Vector3 origin, NavField? field, MapFeatures features)
    {
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        if (features.TryFind(origin, MapFeatureKind.JumpPad, out MapFeature pad))
            return IsTransitExitSafe(in pad, field, features, mins, maxs);
        if (features.TryFind(origin, MapFeatureKind.Teleporter, out MapFeature tele))
            return IsTransitExitSafe(in tele, field, features, mins, maxs);
        if (features.TryFind(origin, MapFeatureKind.Warpzone, out MapFeature wz))
            return IsTransitExitSafe(in wz, field, features, mins, maxs);
        return false;
    }

    private static bool IsTransitExitSafe(in MapFeature f, NavField? field, MapFeatures features,
        Vector3 mins, Vector3 maxs)
    {
        if (f.Exit == Vector3.Zero || f.Exit == f.Centre)
            return false;
        if (features.OverlapsHurtBox(f.Exit + mins, f.Exit + maxs))
            return false;
        if (field is not null
            && (!field.TrySampleBelow(f.Exit + new Vector3(0f, 0f, 32f), out FloorSpan sp)
                || !sp.Has(NavContent.Standable)
                || sp.Has(NavContent.Lethal | NavContent.Void | NavContent.Harmful)))
            return false;
        return true;
    }

    private void SeedScratchEntity(Player bot)
    {
        Entity s = _scratch;
        s.Owner = bot; // TraceService automatically ignores Owner so traces never collide with live bot!
        s.Origin = bot.Origin;
        s.OldOrigin = bot.Origin;
        s.Velocity = bot.Velocity;
        s.Angles = bot.Angles;
        s.ViewAngles = bot.ViewAngles;
        s.Mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        s.Maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        s.ViewOfs = bot.ViewOfs;
        s.IsDucked = bot.IsDucked;
        s.MoveType = MoveType.Walk;
        s.Solid = Solid.Not;
        s.DeadState = DeadFlag.No;
        s.Flags = (bot.Flags & ~EntFlags.Client) | EntFlags.JumpReleased;
        s.LastFlags = s.Flags;
        s.Gravity = bot.Gravity;
        s.GroundEntity = bot.GroundEntity;
        s.GroundNormal = bot.GroundNormal;
        s.WaterLevel = bot.WaterLevel;
        s.WaterType = bot.WaterType;
        s.OnSlick = bot.OnSlick;
        s.LastGroundTime = bot.LastGroundTime;
        s.SpeedMultiplier = bot.SpeedMultiplier > 0f ? bot.SpeedMultiplier : 1f;
        s.SpeedMultiplierPredicted = 0f;
        s.JumpPadCount = 0;
        s.LadderEntity = null;
        s.ConveyorEntity = null;
        s.ConveyorMoveDir = Vector3.Zero;
        s.SwampSlug = null;
        s.JumpVelocityOverride = 0f;
        s.TeleportTime = 0f;
    }

    private static Vector3 ResolveBaseHeading(Player bot, in NeuralAction action, Vector3 referenceFrame)
    {
        float fx = referenceFrame.X, fy = referenceFrame.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; } else { fx /= flen; fy /= flen; }

        if (action.MoveForward != 0f || action.MoveRight != 0f)
        {
            Vector3 wish = new(
                fx * action.MoveForward + fy * action.MoveRight,
                fy * action.MoveForward - fx * action.MoveRight,
                0f);
            float wLen = wish.Length();
            if (wLen > 1e-4f)
                return wish / wLen;
        }

        Vector3 velXY = new(bot.Velocity.X, bot.Velocity.Y, 0f);
        float vLen = velXY.Length();
        if (vLen > 20f)
            return velXY / vLen;

        return new Vector3(fx, fy, 0f);
    }

    private static Vector3 ProjectWorldDirToMoveValues(Vector3 worldDir, float viewYaw, float maxSpeed)
    {
        QMath.AngleVectors(new Vector3(0f, viewYaw, 0f), out Vector3 vf, out Vector3 vr, out _);
        return new Vector3(QMath.Dot(worldDir, vf), QMath.Dot(worldDir, vr), 0f) * maxSpeed;
    }

    private static float WrapAngle360(float deg)
    {
        deg -= MathF.Floor(deg / 360f) * 360f;
        return deg;
    }
}
