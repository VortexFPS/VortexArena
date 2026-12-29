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
    public readonly bool Uncertain;
    public readonly byte CorrectiveMove;
    public readonly bool CorrectiveJump;
    /// <summary>
    /// State-only 18-bit safe-action mask computed ONLY when <see cref="ChosenUnsafe"/> is true (0 when the
    /// chosen action is already safe, in safe transit, or uncertain so no corrective hazard label is emitted).
    /// Every emitted non-zero mask is 100% bit-identical across all unsafe chosen actions on the same physical state.
    /// </summary>
    public readonly uint SafeActionMask;

    public SafetyVerificationResult(
        bool evaluated,
        bool chosenUnsafe,
        bool suppressedBySafeTransit,
        bool safeAlternativeFound,
        SafetyAlternativeKind bestAlternative,
        float penalty,
        bool uncertain = false,
        byte correctiveMove = 0,
        bool correctiveJump = false,
        uint safeActionMask = 0u)
    {
        Evaluated = evaluated;
        ChosenUnsafe = chosenUnsafe;
        SuppressedBySafeTransit = suppressedBySafeTransit;
        SafeAlternativeFound = safeAlternativeFound;
        BestAlternative = bestAlternative;
        Penalty = penalty;
        Uncertain = uncertain;
        CorrectiveMove = correctiveMove;
        CorrectiveJump = correctiveJump;
        SafeActionMask = safeActionMask;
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

    /// <summary>Maximum training-only early short forecast horizon (ticks at 64 Hz) via <c>bot_neural_safety_early_ticks</c> (Wave 24 W24-B).</summary>
    public const int MaxEarlyShortForecastTicks = 64;

    /// <summary>Extended forecast horizon (ticks) when the candidate enters airborne flight (4.0 s at 64 Hz).</summary>
    public const int ExtendedForecastTicks = 256;

    /// <summary>Hard cap allowing a full landing support confirmation window after airborne arrival.</summary>
    private const int MaxLandingConfirmTicks = ExtendedForecastTicks + MinSafeSupportedTicks;

    /// <summary>Total fixed discrete state-only (move, jump) candidates evaluated when chosen action is unsafe (9 * 2 = 18).</summary>
    public const int SafeActionCount = ActionSpace.MoveCount * 2;

    /// <summary>Maximum discrete physical alternatives evaluated when the chosen action is unsafe (Wave 20 W20-F1: full 18-action set).</summary>
    public const int MaxAlternatives = SafeActionCount;

    /// <summary>All-18-bits valid mask for <see cref="SafetyVerificationResult.SafeActionMask"/> (<c>0x3FFFF</c>).</summary>
    public const uint FullSafeActionMask = (1u << SafeActionCount) - 1u;

    /// <summary>Maximum predicted touchdown time (s) for near-touchdown airborne safety verification (8 ticks @ 64 Hz).</summary>
    public const float NearTouchdownMaxSeconds = 0.125f;

    /// <summary>Jump-latch duration in 64 Hz ticks (~0.2 s, matching <see cref="BotBrain"/>) used for near-touchdown airborne rollouts.</summary>
    private const int AirborneJumpLatchTicks = 13;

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
        Uncertain = 3,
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
    /// Evaluate <paramref name="chosenAction"/> for a grounded or near-touchdown airborne training bot near an
    /// exposed or hazard edge. Allocates 0 bytes on the managed heap and never mutates <paramref name="bot"/> or world state.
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
        bool isStage12 = false,
        int shortForecastTicks = ShortForecastTicks,
        bool progressFilteredMask = false)
    {
        if (isStage12 || bot.IsDead || bot.Health <= 0f || bot.WaterLevel > 0 || bot.LadderEntity is not null)
            return SafetyVerificationResult.Skipped;
        bool nearTouchdownAirborne = !bot.OnGround
            && observation.Length >= NeuralObservation.Size
            && observation[NeuralObservation.OffLanding + 0] >= 0.5f
            && observation[NeuralObservation.OffLanding + 1] <= NearTouchdownMaxSeconds;
        if (!bot.OnGround && !nearTouchdownAirborne)
            return SafetyVerificationResult.Skipped;
        if (Api.Services is null || (field is null && features is null))
            return SafetyVerificationResult.Skipped;

        // Suppress immediately ONLY when standing inside or actively riding a validated warp/pad/teleporter
        // with an actual registered link in NavDistanceField (never an unvalidated or blocked pad).
        if (BotBrain.IsInSafeJumpPadFlight(bot, field, features, now, requireRegisteredWarp: true))
            return new SafetyVerificationResult(false, false, suppressedBySafeTransit: true, false, SafetyAlternativeKind.None, 0f);
        if (features is not null && IsInsideValidatedTransit(bot.Origin, field, features))
            return new SafetyVerificationResult(false, false, suppressedBySafeTransit: true, false, SafetyAlternativeKind.None, 0f);

        int effectiveShortTicks = shortForecastTicks > ShortForecastTicks
            ? Math.Clamp(shortForecastTicks, ShortForecastTicks, MaxEarlyShortForecastTicks)
            : ShortForecastTicks;
        bool earlyProbes = effectiveShortTicks > ShortForecastTicks;

        // Trigger ONLY when grounded or near-touchdown airborne near an exposed/hazard edge:
        // (1) any 5x5 patch void/lava cell active, OR (2) projected landing warning active, OR (3) missing floor ahead,
        // OR (4) Wave 22 W22-F2 sloped-ramp / upward launch crest or grounded lateral-momentum rim runoff.
        if (!IsNearExposedOrHazardEdge(bot, in chosenAction, referenceFrame, observation, field, route, features, nearTouchdownAirborne, earlyProbes))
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
            field,
            features,
            worldMinsZ,
            effectiveShortTicks,
            out _);

        // When the chosen action is already Safe, SafeTransit, or Uncertain, emit NO corrective hazard label
        // (SafeActionMask == 0u, SafeAlternativeFound == false, Penalty == 0f).
        if (chosenOutcome == RolloutOutcome.SafeTransit)
            return new SafetyVerificationResult(true, false, suppressedBySafeTransit: true, false, SafetyAlternativeKind.None, 0f);

        if (chosenOutcome == RolloutOutcome.Safe)
            return new SafetyVerificationResult(true, false, suppressedBySafeTransit: false, false, SafetyAlternativeKind.None, 0f);

        if (chosenOutcome == RolloutOutcome.Uncertain)
            return new SafetyVerificationResult(true, false, suppressedBySafeTransit: false, false, SafetyAlternativeKind.None, 0f, uncertain: true);

        UnsafeChosenCount++;

        // Wave 20 W20-F1: SafeActionMask is computed ONLY when ChosenUnsafe is true (the chosen action leads
        // to an unrecoverable lethal/void/lava transition). Evaluate the FIXED, STATE-ONLY 18-action candidate
        // set (jump in {false, true}, move in 0..8) at curView with ZERO dependence on chosenAction so every
        // emitted non-zero SafeActionMask and (CorrectiveMove, CorrectiveJump) is 100% bit-identical across
        // all unsafe chosen actions on the same physical state.
        Vector3 curView = new(Math.Clamp(bot.ViewAngles.X, -90f, 90f), WrapAngle360(bot.ViewAngles.Y), 0f);
        uint safeMask = 0u;
        bool foundSafe = false;
        byte bestMove = 0;
        bool bestJump = false;
        float bestAltDist = float.MaxValue;
        Span<float> candDists = stackalloc float[SafeActionCount];
        candDists.Fill(float.MaxValue);

        for (int j = 0; j < 2; j++)
        {
            bool altJump = j != 0;
            int bitBase = altJump ? ActionSpace.MoveCount : 0;
            for (int m = 0; m < ActionSpace.MoveCount; m++)
            {
                byte candMove = (byte)m;
                (float qFwd, float qRight) = ActionSpace.MoveComponents(candMove);
                NeuralAction quantAction = new()
                {
                    MoveForward = qFwd,
                    MoveRight = qRight,
                    Jump = altJump,
                    WeaponSelect = -1,
                };
                Vector3 altMove = ActionSpace.ToMoveValues(in quantAction, referenceFrame, curView.Y, maxSpeed);

                RolloutOutcome altOutcome = RolloutCandidate(
                    bot,
                    altMove,
                    curView,
                    initialJump: altJump,
                    crouch: false,
                    field,
                    features,
                    worldMinsZ,
                    effectiveShortTicks,
                    out Vector3 altEndPos);

                if (altOutcome is not (RolloutOutcome.Safe or RolloutOutcome.SafeTransit))
                    continue;

                // Verify alternative preserves meaningful route progress (never reward fleeing into an unreachable spot).
                float endDist = 0f;
                if (route is not null)
                {
                    endDist = route.DistanceAt(altEndPos);
                    if (endDist >= NavDistanceField.Unreachable)
                        continue;
                    if (startDist < NavDistanceField.Unreachable && endDist > startDist + MaxAlternativeRouteRegression)
                        continue;
                }

                int bit = bitBase + m;
                safeMask |= 1u << bit;
                candDists[bit] = endDist;

                if (!foundSafe || endDist < bestAltDist - 1e-4f)
                {
                    foundSafe = true;
                    bestAltDist = endDist;
                    bestMove = candMove;
                    bestJump = altJump;
                }
            }
        }

        if (!foundSafe || safeMask == 0u)
            return new SafetyVerificationResult(true, true, false, false, SafetyAlternativeKind.None, 0f);

        // W24-C: When opt-in progress-filtered safe-set supervision is active and at least one safe steering
        // move genuinely advances toward the goal (bestAltDist < startDist - 16), restrict SafeActionMask to
        // advancing safe candidates within +64 qu of bestAltDist so Safe-Set NLL teaches fast safe steering
        // rather than lazy braking/retreating. Falls back to the full safeMask on dead-end cliffs where
        // braking/retreating is genuinely required to survive. 100% state-only (zero dependence on chosenAction).
        if (progressFilteredMask
            && route is not null
            && startDist < NavDistanceField.Unreachable
            && bestAltDist < startDist - 16f)
        {
            float maxAllowedDist = MathF.Min(startDist - 8f, bestAltDist + 64f);
            uint progressMask = 0u;
            for (int bit = 0; bit < SafeActionCount; bit++)
            {
                if ((safeMask & (1u << bit)) != 0u && candDists[bit] <= maxAllowedDist)
                    progressMask |= 1u << bit;
            }
            if (progressMask != 0u)
                safeMask = progressMask;
        }

        SafetyAlternativeKind bestAlt = ClassifyAlternative(bestMove, bestJump, referenceFrame, bot.Velocity);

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
            penalty: penalty,
            uncertain: false,
            correctiveMove: bestMove,
            correctiveJump: bestJump,
            safeActionMask: safeMask);
    }

    private static SafetyAlternativeKind ClassifyAlternative(
        byte move, bool jump, Vector3 referenceFrame, Vector3 velocity)
    {
        if (jump)
            return SafetyAlternativeKind.Jump;
        if (move == 0)
            return SafetyAlternativeKind.Brake;

        float fx = referenceFrame.X, fy = referenceFrame.Y;
        float flen = MathF.Sqrt(fx * fx + fy * fy);
        if (flen < 1e-4f) { fx = 1f; fy = 0f; } else { fx /= flen; fy /= flen; }

        (float qFwd, float qRight) = ActionSpace.MoveComponents(move);
        float wx = fx * qFwd + fy * qRight;
        float wy = fy * qFwd - fx * qRight;
        float wLenSq = wx * wx + wy * wy;
        if (wLenSq < 1e-6f)
            return SafetyAlternativeKind.Brake;
        float invW = 1f / MathF.Sqrt(wLenSq);
        wx *= invW;
        wy *= invW;

        float vx = velocity.X, vy = velocity.Y;
        float vLenSq = vx * vx + vy * vy;
        float hx, hy;
        if (vLenSq > 400f)
        {
            float invV = 1f / MathF.Sqrt(vLenSq);
            hx = vx * invV;
            hy = vy * invV;
        }
        else
        {
            hx = fx;
            hy = fy;
        }

        float dot = wx * hx + wy * hy;
        if (dot < -0.5f)
            return SafetyAlternativeKind.Brake;
        if (dot > 0.5f)
            return SafetyAlternativeKind.Continue;

        float cross = hx * wy - hy * wx;
        return cross >= 0f ? SafetyAlternativeKind.Left : SafetyAlternativeKind.Right;
    }

    private const float LateralMisalignmentCosThreshold = 0.9063078f; // cos(25 deg)

    internal static bool IsNearExposedOrHazardEdge(
        Player bot,
        in NeuralAction chosenAction,
        Vector3 referenceFrame,
        ReadOnlySpan<float> observation,
        NavField? field,
        NavDistanceField? route,
        MapFeatures? features,
        bool nearTouchdownAirborne,
        bool earlyProbes = false)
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
        if (observation.Length >= NeuralObservation.V2Size
            && observation[NeuralObservation.OffContext + 28] > 0.5f)
        {
            return true;
        }

        // 2b. Wave 18 W18-B: also trigger on 608-float straight-continue arc (576), straight-jump arc (588)
        //     reporting blocked/hazardous (<= -0.5f), or low forward safe clearance (602 <= 0.25f = <= 32 qu).
        if (observation.Length >= NeuralObservation.Size)
        {
            int landingBase = NeuralObservation.OffLanding;
            if (observation[landingBase + 0] <= -0.5f
                || observation[landingBase + 12] <= -0.5f
                || observation[landingBase + 26] <= 0.25f)
            {
                return true;
            }
        }

        // 3. Check missing floor / sheer drop / lethal floor ahead along velocity or chosen movement direction.
        // Wave 19 W19-B1 + Wave 22 W22-F2(a): physics-aware slope-crest & rising-launch trigger —
        // sloped ramp (bot.OnGround && GroundNormal.Z < 0.995 && xySpeed >= 140) OR rising (Velocity.Z > 30)
        // probes ahead along velocity up to 224 qu for missing floor, void, lava/slime, trigger_hurt, or sheer drop >= 128 qu.
        // Wave 20 W20-F1: also probe along velocity when moving (>= 60 qu/s) and extend range to 256 qu for
        // near-touchdown airborne states so cliff approaches remain action-independent.
        float vx = bot.Velocity.X, vy = bot.Velocity.Y;
        float xySpeedSq = vx * vx + vy * vy;
        bool fastSlopeRamp = bot.OnGround
            && bot.GroundNormal.Z > 0.5f
            && bot.GroundNormal.Z < 0.995f
            && xySpeedSq >= 140f * 140f;
        bool upwardRampMomentum = bot.Velocity.Z > 30f;
        bool slopeOrRampDeparture = fastSlopeRamp || upwardRampMomentum;

        if (xySpeedSq >= 60f * 60f)
        {
            float invSpd = 1f / MathF.Sqrt(xySpeedSq);
            Vector3 velDir = new(vx * invSpd, vy * invSpd, 0f);
            if (ProbeDirectionForEdgeOrDrop(bot, velDir, slopeOrRampDeparture, nearTouchdownAirborne, xySpeedSq, field, features, earlyProbes))
                return true;

            // Wave 22 W22-F2(b): grounded lateral-momentum / turning contact-loss runoff trigger (state-only, 0 B allocs).
            // Grounded at xySpeed >= 160 qu/s with a void/lava/slime/hurt/sheer-drop rim within 1 cell (32-48 qu)
            // AND velocity misaligned from the local route tangent by >= 25 deg (or heading toward the rim).
            if (bot.OnGround && xySpeedSq >= 160f * 160f
                && HasImmediateLateralMomentumRim(bot, velDir, referenceFrame, field, route, features))
            {
                return true;
            }
        }

        // Low-speed / off-velocity chosen-heading edge probe: catches stationary or turning actions directed
        // straight into a nearby cliff/hazard without altering the state-only 18-action SafeActionMask that
        // is computed whenever ChosenUnsafe is true.
        Vector3 dir = ResolveBaseHeading(bot, in chosenAction, referenceFrame);
        if (xySpeedSq < 60f * 60f
            || (vx * dir.X + vy * dir.Y) < 0.95f * MathF.Sqrt(xySpeedSq))
        {
            if (ProbeDirectionForEdgeOrDrop(bot, dir, slopeOrRampDeparture, nearTouchdownAirborne, xySpeedSq, field, features, earlyProbes))
                return true;
        }

        return false;
    }

    private static bool HasImmediateLateralMomentumRim(
        Player bot,
        Vector3 velDir,
        Vector3 referenceFrame,
        NavField? field,
        NavDistanceField? route,
        MapFeatures? features)
    {
        Vector3 origin = bot.Origin;
        float ownFloorZ = origin.Z - NavDistanceField.OriginAboveFloor;

        // Compute local route tangent (preferring NavDistanceField.PointAlongRoute, falling back to referenceFrame).
        float rx = referenceFrame.X, ry = referenceFrame.Y;
        if (route is not null)
        {
            Vector3 ahead = route.PointAlongRoute(origin, 96f);
            float adx = ahead.X - origin.X;
            float ady = ahead.Y - origin.Y;
            if (adx * adx + ady * ady >= 16f)
            {
                rx = adx;
                ry = ady;
            }
        }
        float rLenSq = rx * rx + ry * ry;
        bool velMisaligned = false;
        if (rLenSq >= 1e-4f)
        {
            float invR = 1f / MathF.Sqrt(rLenSq);
            float align = velDir.X * (rx * invR) + velDir.Y * (ry * invR);
            velMisaligned = align <= LateralMisalignmentCosThreshold;
        }

        ReadOnlySpan<float> dxs = stackalloc float[] { 1f, 0.70710678f, 0f, -0.70710678f, -1f, -0.70710678f, 0f, 0.70710678f };
        ReadOnlySpan<float> dys = stackalloc float[] { 0f, 0.70710678f, 1f, 0.70710678f, 0f, -0.70710678f, -1f, -0.70710678f };
        ReadOnlySpan<float> rimDists = stackalloc float[] { 32f, 48f };
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;

        for (int d = 0; d < 8; d++)
        {
            float ux = dxs[d], uy = dys[d];
            bool headingTowardRim = (velDir.X * ux + velDir.Y * uy) >= 0.35f;
            if (!velMisaligned && !headingTowardRim)
                continue;

            for (int ri = 0; ri < rimDists.Length; ri++)
            {
                float dist = rimDists[ri];
                Vector3 probe = new(origin.X + ux * dist, origin.Y + uy * dist, origin.Z);

                if (Api.Services is not null)
                {
                    TraceResult wall = Api.Trace.Trace(
                        origin + new Vector3(0f, 0f, 16f), Vector3.Zero, Vector3.Zero,
                        probe + new Vector3(0f, 0f, 16f), MoveFilter.NoMonsters, bot);
                    if (wall.StartSolid || wall.AllSolid
                        || (wall.Fraction < 0.99f
                            && (wall.DpHitContents & SuperContents.Sky) == 0
                            && (wall.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) == 0))
                    {
                        break; // solid wall guards this direction
                    }

                    if (Api.Trace.HasLiquidBrushes)
                    {
                        int lpc = Api.Trace.PointLiquidContents(new Vector3(probe.X, probe.Y, ownFloorZ + 4f))
                            | Api.Trace.PointLiquidContents(new Vector3(probe.X, probe.Y, ownFloorZ - 24f));
                        if ((lpc & (SuperContents.Lava | SuperContents.Slime)) != 0)
                            return true;
                    }
                }

                if (features is not null
                    && (features.TryFind(probe, MapFeatureKind.Hurt, out _)
                        || features.OverlapsHurtBox(probe + mins, probe + maxs)))
                {
                    return true;
                }

                if (field is not null)
                {
                    if (!field.TrySampleBelow(probe, out FloorSpan sp))
                        return true; // missing floor / void rim within 1 cell
                    if (sp.Has(NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime))
                        return true;
                    if (ownFloorZ - sp.FloorZ >= 128f)
                        return true; // sheer drop rim within 1 cell
                }
                else if (Api.Services is not null)
                {
                    TraceResult down = Api.Trace.Trace(probe, Vector3.Zero, Vector3.Zero,
                        probe - new Vector3(0f, 0f, 160f), MoveFilter.NoMonsters, bot);
                    if (down.Fraction >= 1f
                        || (down.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                        || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0
                        || ownFloorZ - down.EndPos.Z >= 128f)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool ProbeDirectionForEdgeOrDrop(
        Player bot,
        Vector3 dir,
        bool slopeOrRampDeparture,
        bool nearTouchdownAirborne,
        float xySpeedSq,
        NavField? field,
        MapFeatures? features,
        bool earlyProbes = false)
    {
        Vector3 origin = bot.Origin;
        float ownFloorZ = origin.Z - NavDistanceField.OriginAboveFloor;
        float peakFloorZ = ownFloorZ;
        float dropThreshold = (slopeOrRampDeparture || nearTouchdownAirborne) ? 128f : 192f;
        ReadOnlySpan<float> flatDists = stackalloc float[] { 48f, 96f, 144f };
        ReadOnlySpan<float> rampDists = stackalloc float[] { 48f, 96f, 144f, 192f, 224f };
        ReadOnlySpan<float> nearTouchdownDists = stackalloc float[] { 48f, 96f, 144f, 192f, 256f };
        ReadOnlySpan<float> earlyRampOrTouchdownDists = stackalloc float[] { 48f, 96f, 144f, 192f, 240f, 288f };
        ReadOnlySpan<float> probeDists = earlyProbes
            ? ((slopeOrRampDeparture || nearTouchdownAirborne)
                ? earlyRampOrTouchdownDists
                : (xySpeedSq >= 220f * 220f ? nearTouchdownDists : flatDists))
            : (nearTouchdownAirborne
                ? nearTouchdownDists
                : (slopeOrRampDeparture ? rampDists : flatDists));

        float risePerQu = 0f;
        if (slopeOrRampDeparture)
        {
            if (bot.GroundNormal.Z > 0.5f && bot.GroundNormal.Z < 0.995f)
            {
                float slopeRise = -(bot.GroundNormal.X * dir.X + bot.GroundNormal.Y * dir.Y) / bot.GroundNormal.Z;
                if (slopeRise > risePerQu) risePerQu = slopeRise;
            }
            if (bot.Velocity.Z > 30f)
            {
                float hSpd = xySpeedSq > 100f ? MathF.Sqrt(xySpeedSq) : 140f;
                float velRise = bot.Velocity.Z / MathF.Max(140f, hSpd);
                if (velRise > risePerQu) risePerQu = velRise;
            }
            risePerQu = Math.Clamp(risePerQu, 0f, 0.75f);
        }

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;

        for (int i = 0; i < probeDists.Length; i++)
        {
            float dist = probeDists[i];
            float probeZ = slopeOrRampDeparture
                ? origin.Z + MathF.Min(128f, risePerQu * dist)
                : origin.Z;
            Vector3 probe = new(origin.X + dir.X * dist, origin.Y + dir.Y * dist, probeZ);

            // Skip probes blocked by a solid wall at waist height (cannot fall off a walled edge).
            // On upward ramps, ignore hits against walkable ramp surfaces (PlaneNormal.Z >= 0.7).
            if (Api.Services is not null)
            {
                TraceResult wall = Api.Trace.Trace(
                    origin + new Vector3(0f, 0f, 16f), Vector3.Zero, Vector3.Zero,
                    probe + new Vector3(0f, 0f, 16f), MoveFilter.NoMonsters, bot);
                if (wall.StartSolid || wall.AllSolid
                    || (wall.Fraction < 0.99f
                        && (wall.DpHitContents & SuperContents.Sky) == 0
                        && (wall.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) == 0
                        && (!slopeOrRampDeparture || wall.PlaneNormal.Z < 0.7f)))
                {
                    break;
                }

                if (Api.Trace.HasLiquidBrushes)
                {
                    int lpc = Api.Trace.PointLiquidContents(probe)
                        | Api.Trace.PointLiquidContents(new Vector3(probe.X, probe.Y, ownFloorZ - 24f));
                    if ((lpc & (SuperContents.Lava | SuperContents.Slime)) != 0)
                        return true;
                }
            }

            if (features is not null
                && (features.TryFind(probe, MapFeatureKind.Hurt, out _)
                    || features.OverlapsHurtBox(probe + mins, probe + maxs)))
                return true;

            if (field is not null)
            {
                if (!field.TrySampleBelow(probe, out FloorSpan sp))
                    return true; // missing floor ahead!
                if (sp.Has(NavContent.Void | NavContent.Lethal | NavContent.Lava | NavContent.Slime))
                    return true;
                if (sp.FloorZ > peakFloorZ && sp.Has(NavContent.Standable))
                    peakFloorZ = sp.FloorZ;
                float refZ = slopeOrRampDeparture ? peakFloorZ : ownFloorZ;
                if (refZ - sp.FloorZ >= dropThreshold)
                    return true; // sheer drop-off ahead
            }
            else if (Api.Services is not null)
            {
                TraceResult down = Api.Trace.Trace(probe, Vector3.Zero, Vector3.Zero,
                    probe - new Vector3(0f, 0f, 256f), MoveFilter.NoMonsters, bot);
                if (down.Fraction >= 1f
                    || (down.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                    || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                {
                    return true;
                }
                if (slopeOrRampDeparture)
                {
                    float hitFloorZ = down.EndPos.Z;
                    if (hitFloorZ > peakFloorZ) peakFloorZ = hitFloorZ;
                    if (peakFloorZ - hitFloorZ >= dropThreshold)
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
        NavField? field,
        MapFeatures? features,
        float worldMinsZ,
        int shortForecastTicks,
        out Vector3 endOrigin)
    {
        SeedScratchEntity(bot);
        try
        {
            Vector3 mins = _scratch.Mins;
            Vector3 maxs = _scratch.Maxs;
            int jumpHoldTicks = !bot.OnGround ? AirborneJumpLatchTicks : TicksPerDecision;
            int horizon = shortForecastTicks;
            bool wentAirborne = false;
            bool hitHarmfulFloor = false;
            int safeSupportedTicks = 0;

            for (int t = 0; t < horizon; t++)
            {
                _input.ViewAngles = viewAngles;
                _input.MoveValues = moveValues;
                _input.FrameTime = SimTickSeconds;
                _input.ButtonJump = initialJump && t < jumpHoldTicks;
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
                    {
                        safeFloor = false;
                        hitHarmfulFloor = true;
                    }

                    if (safeFloor && field is not null)
                    {
                        if (field.TrySampleBelow(curOrg, out FloorSpan sp))
                        {
                            if (sp.Has(NavContent.Lethal | NavContent.Void))
                            {
                                endOrigin = curOrg;
                                return RolloutOutcome.UnsafeLethal;
                            }
                            if (sp.Has(NavContent.Harmful))
                            {
                                safeFloor = false;
                                hitHarmfulFloor = true;
                            }
                            else if (!sp.Has(NavContent.Standable))
                            {
                                safeFloor = false;
                            }
                        }
                    }

                    if (safeFloor)
                    {
                        safeSupportedTicks++;
                        // When an airborne trajectory lands near the end of ExtendedForecastTicks, allow a full
                        // MinSafeSupportedTicks confirmation window before concluding.
                        if (wentAirborne && safeSupportedTicks == 1 && t + MinSafeSupportedTicks > horizon)
                            horizon = Math.Min(MaxLandingConfirmTicks, t + MinSafeSupportedTicks);

                        // Early-exit SAFE once >= 8 consecutive safe supported ticks occur AND at least the
                        // effective short grounded horizon has been verified (preventing premature Safe exit on
                        // near-touchdown airborne states that land and immediately sprint off a ledge).
                        if (safeSupportedTicks >= MinSafeSupportedTicks && t >= shortForecastTicks - 1)
                        {
                            endOrigin = curOrg;
                            return RolloutOutcome.Safe;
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
                }
            }

            endOrigin = _scratch.Origin;
            if (safeSupportedTicks >= MinSafeSupportedTicks)
                return RolloutOutcome.Safe;

            // Still cleanly airborne at cap with no confirmed lethal hazard/void hit -> abstain (Uncertain, 0 penalty)
            // rather than projecting vertically downward and falsely penalizing long valid gap jumps.
            if (!_scratch.OnGround)
                return RolloutOutcome.Uncertain;

            if (safeSupportedTicks > 0)
                return RolloutOutcome.Safe;

            // Grounded at horizon end with zero safeSupportedTicks: only mark UnsafeLethal when an actual
            // harmful floor (Slime / NavContent.Harmful) was contacted; benign non-standable/low-roof clearance
            // (e.g. 71 qu roof where the live 69 qu player hull walks cleanly at 100 HP) abstains as Uncertain.
            return hitHarmfulFloor ? RolloutOutcome.UnsafeLethal : RolloutOutcome.Uncertain;
        }
        finally
        {
            // Never pin live Player or GameWorld entities across world retirement!
            _scratch.Owner = null;
            _scratch.GroundEntity = null;
        }
    }

    private static bool IsInsideValidatedTransit(Vector3 origin, NavField? field, MapFeatures features)
        => NavDistanceField.IsInsideValidatedTransit(field, origin, features);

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
        // Match the live player's SlideBox collision mask (Solid | Body | PlayerClip) rather than
        // Solid.Not's DefaultHitMask (which includes Corpse and would clip live Solid.Corpse projectiles
        // while ignoring PlayerClip brushes).
        s.DpHitContentsMask = bot.DpHitContentsMask != 0
            ? bot.DpHitContentsMask
            : (SuperContents.Solid | SuperContents.Body | SuperContents.PlayerClip);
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
        s.MovementForward = 0f;
        s.MovementRight = 0f;
        s.MovementForwardOld = 0f;
        s.ButtonCrouch = false;
        s.ButtonChat = false;
        s.MoveDir = Vector3.Zero;
        s.UsingJetpack = false;
        s.JetpackStopped = false;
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

    private static float WrapAngle360(float deg)
    {
        deg -= MathF.Floor(deg / 360f) * 360f;
        return deg;
    }
}
