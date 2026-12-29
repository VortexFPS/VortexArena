using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.Server.Bot;

/// <summary>
/// The learned-locomotion arm of <see cref="BotBrain.ThinkProduce"/>. Kept in its own file so
/// <c>BotBrain.cs</c> stays the classic HavocBot path, one QC citation per behaviour, with a single branch
/// pointing here.
/// </summary>
public sealed partial class BotBrain
{
    /// <summary>
    /// This bot's learned locomotor, or null to use the classic steer. Set by <see cref="BotPopulation"/>
    /// when <c>bot_neural</c> is on and the service has both a policy and a field.
    /// </summary>
    public NeuralLocomotor? Locomotor;

    /// <summary>The server-wide neural resources (policy weights, baked field, map features).</summary>
    public NeuralBotService? Neural;

    /// <summary>
    /// TRAINING / EVAL ONLY. Set when an agent has finished its episode (with <c>auto_reset=0</c>) and is
    /// waiting for peers to finish, preventing <see cref="ThinkProduce"/> from advancing recurrent GRU state.
    /// </summary>
    internal bool NeuralSuspended;

    /// <summary>Sim time of this bot's previous neural think, for the true inter-think delta.</summary>
    private float _neuralPrevThink;

    /// <summary>
    /// Short post-switch commit window (~0.45 s) after the policy switches to a movement weapon so
    /// <see cref="ChooseWeapon"/> does not immediately yank the weapon back mid-prepare.
    /// </summary>
    private float _neuralWeaponCommitUntil;
    private const float WeaponCommitDuration = 0.45f;

    /// <summary>
    /// TRAINING ONLY. Last chance to rewrite the intent before the policy sees it, so the training
    /// environment can substitute its own destination, weapon permit and aim constraint for the ones the
    /// tactician computed. Null on a live server, where the tactician's intent is the intent.
    /// </summary>
    public Func<MoveIntent, MoveIntent>? IntentOverride;

    /// <summary>
    /// WAVE 7 SCENARIO HOOK (S9-S12). Unlike <see cref="IntentOverride"/>, this keeps the FULL live expert
    /// combat targeting, weapon selection, aiming, firing, danger scanning, and settle-guard pipeline active
    /// while letting the scenario supply destination, prebuilt distance fields, composite lookahead, urgency,
    /// and arrival semantics.
    /// </summary>
    public Func<MoveIntent, MoveIntent>? ScenarioDestinationProvider;

    /// <summary>
    /// Optional expert-owned multi-leg <see cref="RoutePlan"/> for live composite corridor/ribbon lookahead
    /// and atomic next-leg <see cref="NavDistanceField"/> swaps (Wave 7 D4).
    /// </summary>
    public RoutePlan? NeuralPlan;

    /// <summary>
    /// When true (default), expert <see cref="BotAim"/> owns camera angles and combat weapon selection during
    /// active combat tracking while neural owns fast view-decoupled locomotion projected into the final view.
    /// Set <c>bot_neural_expert_aim_ownership 0</c> to restore legacy neural camera ownership for A/B testing.
    /// </summary>
    public static bool ExpertAimOwnershipEnabled => Cvars.FloatOr("bot_neural_expert_aim_ownership", 1f) != 0f;

    /// <summary>
    /// When true (default in live play), the programmatic settle guard holds neutral posture once a Stop/Hold
    /// destination settles inside <see cref="SettleInnerRadius"/> (Wave 7 F9).
    /// </summary>
    public static bool SettleGuardEnabled => Cvars.FloatOr("bot_neural_settle_guard", 1f) != 0f;

    // ---- Shared arrival & settle-guard radii (Wave 7 F9 / Finding #7 / Wave 9 ring recenter) ----
    public const float SettleInnerRadius = 32f;
    internal const float SettleExitRadius = 64f;
    internal const float SettleMaxVerticalDelta = 48f;
    internal const float SettleSpeedThreshold = 12f;
    internal const float SettleStableDuration = 0.2f;
    internal const float RingRecenterMaxRadius = 160f;
    internal const float RingRecenterCounterbrakeRadius = 28f;

    private bool _settleGuardEngaged;
    private float _settleStableSince = -1f;
    private Vector3 _settleGoal;
    private float _settleRingStallSince = -1f;
    private bool _settleRecenterActive;

    /// <summary>
    /// Authoritative frozen scenario decision computed BEFORE writing an observation on Stages 9–12 and
    /// consumed ONCE during the subsequent think, guaranteeing 0 mask mismatches between observation
    /// offset 41 (<c>AimRequired</c>) / offset 26 (<c>WeaponMovementAllowed</c>) and runtime execution.
    /// </summary>
    private struct FrozenScenarioDecision
    {
        public MoveIntent Intent;
        public Entity? Enemy;
        public Vector3 FireDir;
        public float MaxDev;
        public bool LosClear;
        public bool CombatTracking;
        public bool Settled;
    }

    private FrozenScenarioDecision _frozenScenarioDecision;
    internal Action<long>? DecisionSample;
    private bool _hasFrozenScenarioDecision;

    /// <summary>True when a frozen authoritative scenario decision is queued for the next neural think.</summary>
    internal bool HasFrozenScenarioDecision => _hasFrozenScenarioDecision;

    /// <summary>The frozen authoritative <see cref="MoveIntent"/> prepared for the next observation/think.</summary>
    internal MoveIntent FrozenScenarioIntent => _frozenScenarioDecision.Intent;

    internal void ClearFrozenScenarioDecision()
    {
        _hasFrozenScenarioDecision = false;
        _frozenScenarioDecision = default;
    }

    /// <summary>The exclusive control mode chosen on the most recent neural think.</summary>
    public NeuralControlMode LastControlMode { get; private set; } = NeuralControlMode.FreeTraversal;

    /// <summary>True when the programmatic settle guard is actively holding neutral posture.</summary>
    public bool IsSettleGuardEngaged => _settleGuardEngaged;

    /// <summary>True when the guarded settle recenter is nudging a stalled ring-parked bot inward.</summary>
    public bool IsSettleRecenterActive => _settleRecenterActive;

    /// <summary>True when a live stagnant escape detour is currently active for this bot.</summary>
    public bool IsLiveStagnantDetourActive => _liveStagnantDetour.IsActive;

    /// <summary>Current live stagnant escape detour waypoint (valid when <see cref="IsLiveStagnantDetourActive"/> is true).</summary>
    public Vector3 LiveStagnantDetourPoint => _liveStagnantDetour.DetourPoint;

    /// <summary>Shared live stagnant/recovery detour instance (for Wave 11 R2 live-vs-training parity tests).</summary>
    public NeuralStagnantDetour LiveStagnantDetour => _liveStagnantDetour;

    /// <summary>True when a hostile team-relative turret has clear LOS to this bot on the latest decision.</summary>
    public bool InHostileTurretLos { get; private set; }

    /// <summary>
    /// Count of thinks where the programmatic settle guard actively suppressed a non-neutral policy move,
    /// jump, camera turn, or weapon request while settled (Wave 7 F9 evaluation telemetry).
    /// </summary>
    public long SettleGuardInterventions { get; private set; }

    /// <summary>Count of thinks spent with the programmatic settle guard engaged.</summary>
    public long SettleGuardEngagedThinks { get; private set; }

    /// <summary>
    /// Count of pre-latch thinks where Wave 11 R4 immediate grounded braking neutralized wishmove/jump
    /// inside the inner stop zone (counted separately from the full 0.2 s settle latch).
    /// </summary>
    public long SettleGuardEarlyBrakes { get; private set; }

    // Reusable per-brain ribbon buffers for live composite cross-leg sampling (zero per-think allocations).
    private readonly Vector3[] _liveRibbonPoints = new Vector3[NeuralObservation.RouteSamples];
    private readonly float[] _liveRibbonHazards = new float[NeuralObservation.RouteSamples];
    private readonly float[] _liveRibbonExtra = new float[NeuralObservation.RibbonExtraFloats];
    private int _liveLegChangeCountdown;

    internal void ResetSettleGuardState()
    {
        _settleGuardEngaged = false;
        _settleStableSince = -1f;
        _settleGoal = Vector3.Zero;
        _settleRingStallSince = -1f;
        _settleRecenterActive = false;
        _liveStagnantDetour.Reset(Bot.Origin, float.MaxValue, Bot.LastTeleportTime, Bot.JumpPadCount);
        _liveDetourGoal = Vector3.Zero;
        _hasLiveDetourGoal = false;
        _liveDetourPlan = null;
        _liveDetourPlanCursor = -1;
        _liveLegChangeCountdown = 0;
        InHostileTurretLos = false;
        LastControlMode = NeuralControlMode.FreeTraversal;
    }

    internal void ResetSettleGuardCounters()
    {
        SettleGuardInterventions = 0;
        SettleGuardEngagedThinks = 0;
        SettleGuardEarlyBrakes = 0;
    }

    /// <summary>
    /// Health plus armour at or below which the policy loses the weapon for movement.
    ///
    /// <para>60 of a 100 baseline: enough of a margin that a blaster pop's self-damage cannot finish the
    /// bot, without disabling weapon movement so early that the skill never shows up in play.</para>
    /// </summary>
    public const float WeaponMovementMinHealth = 60f;

    /// <summary>Health plus armour, matching what the training reward's damage term counts.</summary>
    private static float Vitality(Player p) => p.Health + p.GetResource(ResourceType.Armor);

    // ---- the live route: a Dijkstra flood over the baked field, per goal ----
    private NavDistanceField.Lease? _builtRoute;
    private float _routeBuiltTime;

    // ---- live geodesic no-progress watchdog (replaces stale _goals[0] Nav.CheckGoalProgress) ----
    private Vector3 _neuralProgressGoal;
    private float _neuralBestRouteDist = float.MaxValue;
    private float _neuralNoProgressSince;
    private readonly NeuralStagnantDetour _liveStagnantDetour = new();
    private Vector3 _liveDetourGoal;
    private bool _hasLiveDetourGoal;
    private RoutePlan? _liveDetourPlan;
    private int _liveDetourPlanCursor = -1;

    /// <summary>Drop every neural routing artifact derived from a superseded directed destination.</summary>
    private void NeuralHardRetarget(Vector3 goal)
    {
        _builtRoute = null;
        _neuralBestRouteDist = float.MaxValue;
        _neuralNoProgressSince = 0f;
        _liveStagnantDetour.Reset(Bot.Origin, float.MaxValue, Bot.LastTeleportTime, Bot.JumpPadCount);
        _liveDetourGoal = goal;
        _hasLiveDetourGoal = true;
        _liveDetourPlan = null;
        _liveDetourPlanCursor = -1;
        _liveLegChangeCountdown = 0;
        Locomotor?.SnapGoal(goal);
    }

    /// <summary>
    /// The distance field for <paramref name="goal"/>, rebuilt asynchronously when the goal moves.
    /// Sets <paramref name="routeReadyForGoal"/> to true ONLY when the returned field actually matches
    /// <paramref name="goal"/> (false while an async build is in flight or no field is built yet).
    /// </summary>
    internal NavDistanceField? RouteFor(NavField field, Vector3 goal, float now, out bool routeReadyForGoal,
        out float builtTime)
    {
        var lease = NavDistanceField.Request(field, goal, _builtRoute, CanRouteBlasterClimb);
        if (!ReferenceEquals(lease, _builtRoute))
        {
            _builtRoute = lease;
            _routeBuiltTime = now;
        }
        routeReadyForGoal = lease != null;
        builtTime = lease != null ? _routeBuiltTime : 0;
        return lease?.Route;
    }

    /// <summary>
    /// Read the active weapon slot's fire-ready and switch-pending flags from <see cref="WeaponSlotState"/>.
    /// Shared with <see cref="TrainingEnv"/> so training and live play feed identical semantics.
    /// </summary>
    internal static void ReadWeaponSlotTiming(Player bot, float now, out bool fireReady, out bool switchPending)
    {
        WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
        switchPending = st.State is WeaponFireState.Drop or WeaponFireState.Raise
            || (bot.SwitchWeaponId >= 0 && st.CurrentWeaponId >= 0 && bot.SwitchWeaponId != st.CurrentWeaponId)
            || (st.SwitchWeaponId >= 0 && st.CurrentWeaponId >= 0 && st.SwitchWeaponId != st.CurrentWeaponId)
            || (bot.ActiveWeaponId >= 0 && st.CurrentWeaponId >= 0 && bot.ActiveWeaponId != st.CurrentWeaponId);
        fireReady = !switchPending
            && !st.Reloading
            && (st.State == WeaponFireState.Ready || (st.State == WeaponFireState.Clear && bot.ActiveWeaponId >= 0))
            && now >= st.AttackFinished;
    }

    /// <summary>
    /// The weapon ACTUALLY equipped in weapon slot 0 (as opposed to <see cref="Inventory.CurrentWeapon"/>,
    /// which mirrors the requested target immediately on <see cref="Inventory.SwitchWeapon"/> before the
    /// drop/raise sequence finishes). Used by Wave 7 F6 to gate movement attacks on true slot ownership.
    /// </summary>
    public static Weapon? ActualEquippedWeapon(Player bot)
    {
        WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
        if (st.CurrentWeaponId >= 0 && st.CurrentWeaponId < Registry<Weapon>.Count)
            return Registry<Weapon>.ById(st.CurrentWeaponId);
        return Inventory.CurrentWeapon(bot);
    }

    private bool HasClearCombatLine(Entity enemy)
    {
        if (CurrentShotSpeed() > 0f && CurrentWeaponIsLobbed())
            return true;
        Aim.UpdateShotVectors(Bot.Origin);
        Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
            ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
            : enemy.Origin + enemy.ViewOfs;
        return LineOfFireClear(enemyCenter, enemy);
    }

    private static bool WouldStandHitCeiling(Player bot)
    {
        if (Api.Services is null) return false;
        Vector3 standMins = SpawnSystem.PlayerMins;
        Vector3 standMaxs = SpawnSystem.PlayerMaxs;
        TraceResult tr = Api.Trace.Trace(bot.Origin, standMins, standMaxs, bot.Origin, MoveFilter.NoMonsters, bot);
        return tr.StartSolid || tr.AllSolid;
    }

    private bool UpdateSettleGuard(Player bot, in MoveIntent intent, float now)
    {
        bool guardEligible = SettleGuardEnabled
            && intent.StopAtGoal
            && intent.ArrivalMode != ArrivalSemantic.PassThrough;

        if (!guardEligible)
        {
            _settleGuardEngaged = false;
            _settleStableSince = -1f;
            _settleRingStallSince = -1f;
            _settleRecenterActive = false;
            return false;
        }

        if ((intent.GoalPos - _settleGoal).LengthSquared() > 16f * 16f)
        {
            _settleGoal = intent.GoalPos;
            _settleGuardEngaged = false;
            _settleStableSince = -1f;
            _settleRingStallSince = -1f;
            _settleRecenterActive = false;
        }

        Vector3 delta = bot.Origin - intent.GoalPos;
        float horizDistSq = delta.X * delta.X + delta.Y * delta.Y;
        float dz = MathF.Abs(delta.Z);
        float horizSpeedSq = bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y;
        bool hasThreat = intent.DangerUrgency > 0.25f;

        if (_settleGuardEngaged)
        {
            // Prevent stranding in the 32-64 qu band: if a displaced bot comes to rest outside
            // SettleInnerRadius, release the latch so nonzero recovery urgency recenters it inside 32 qu.
            bool strandedOutsideInner = horizDistSq > SettleInnerRadius * SettleInnerRadius
                && horizSpeedSq < SettleSpeedThreshold * SettleSpeedThreshold;
            if (!bot.OnGround || hasThreat
                || horizDistSq > SettleExitRadius * SettleExitRadius
                || dz > SettleMaxVerticalDelta
                || strandedOutsideInner)
            {
                _settleGuardEngaged = false;
                _settleStableSince = -1f;
                return false;
            }
            return true;
        }

        bool settledCriteria = bot.OnGround
            && !hasThreat
            && horizDistSq <= SettleInnerRadius * SettleInnerRadius
            && dz <= SettleMaxVerticalDelta
            && horizSpeedSq < SettleSpeedThreshold * SettleSpeedThreshold;

        if (settledCriteria)
        {
            if (_settleStableSince < 0f)
                _settleStableSince = now;
            if (now - _settleStableSince >= SettleStableDuration)
            {
                _settleGuardEngaged = true;
                _settleRecenterActive = false;
                _settleRingStallSince = -1f;
                return true;
            }
        }
        else
        {
            _settleStableSince = -1f;
        }
        return false;
    }

    /// <summary>
    /// Swept-hull (&gt;= 0.999f) + dense floor/void/lava/hurt safety verification along <paramref name="dir"/>
    /// for guarded settle recenter (Wave 9): rejects walls/corners, drops, missing floors, lava/slime/void,
    /// <c>trigger_hurt</c> volumes, and immediate post-step ledge drop-offs before nudging inward.
    /// </summary>
    public static bool IsSafeRecenterStep(Player bot, Vector3 dir, float probeDist, NavField? field,
        MapFeatures? features = null)
    {
        dir = new Vector3(dir.X, dir.Y, 0f);
        float dirLen = dir.Length();
        if (probeDist <= 1f || dirLen < 1e-4f)
            return false;
        dir /= dirLen;

        const float floorSampleSpacing = 16f;
        int checkCount = Math.Max(2, (int)MathF.Ceiling(probeDist / floorSampleSpacing));

        if (Api.Services is null)
        {
            Vector3 fallbackMins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
            Vector3 fallbackMaxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
            for (int i = 1; i <= checkCount; i++)
            {
                Vector3 sample = bot.Origin + dir * (probeDist * (i / (float)checkCount));
                if (field is not null
                    && (!field.TrySampleBelow(sample, out FloorSpan sp)
                        || !sp.Has(NavContent.Standable)
                        || sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                        || MathF.Abs(sp.FloorZ + NavDistanceField.OriginAboveFloor - bot.Origin.Z) > BotNavigation.StepHeight))
                {
                    return false;
                }
                if (features is not null
                    && (features.TryFind(sample, MapFeatureKind.Hurt, out _)
                        || features.OverlapsHurtBox(sample + fallbackMins, sample + fallbackMaxs)))
                    return false;
            }
            if (features is not null
                && features.SweptHullOverlapsHurt(bot.Origin, bot.Origin + dir * probeDist, fallbackMins, fallbackMaxs))
                return false;
            return true;
        }

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        Vector3 start = bot.Origin + new Vector3(0f, 0f, 8f);
        Vector3 end = start + dir * probeDist;

        TraceResult wallTr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        if (wallTr.StartSolid)
        {
            start = bot.Origin;
            end = start + dir * probeDist;
            wallTr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        }
        if (wallTr.StartSolid || wallTr.AllSolid || wallTr.Fraction < 0.999f)
            return false;

        float prevFloorZ = bot.Origin.Z;
        Vector3 lastSafeFloor = bot.Origin;
        for (int i = 1; i <= checkCount; i++)
        {
            float dist = probeDist * (i / (float)checkCount);
            Vector3 sample = start + dir * dist;
            TraceResult floorTr = Api.Trace.Trace(sample, mins, maxs,
                sample - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, bot);
            if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                return false;
            if ((floorTr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            float sampleZ = floorTr.EndPos.Z;
            if (MathF.Abs(sampleZ - bot.Origin.Z) > BotNavigation.StepHeight
                || MathF.Abs(sampleZ - prevFloorZ) > BotNavigation.StepHeight)
                return false;

            // Narrow point-down probe catches sub-hull-width cracks, void gaps, and lava trenches.
            Vector3 ptStart = new(sample.X, sample.Y, sampleZ);
            TraceResult ptDown = Api.Trace.Trace(ptStart, Vector3.Zero, Vector3.Zero,
                ptStart - new Vector3(0f, 0f, 88f), MoveFilter.NoMonsters, bot);
            if (ptDown.StartSolid || ptDown.AllSolid || ptDown.Fraction >= 1f || ptDown.PlaneNormal.Z <= 0.7f)
                return false;
            if ((ptDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;
            if (MathF.Abs(ptDown.EndPos.Z + NavDistanceField.OriginAboveFloor - bot.Origin.Z) > BotNavigation.StepHeight)
                return false;

            int pc = Api.Trace.PointContents(floorTr.EndPos)
                | Api.Trace.PointContents(new Vector3(sample.X, sample.Y, sampleZ + mins.Z + 4f))
                | Api.Trace.PointContents(ptDown.EndPos + new Vector3(0f, 0f, 4f));
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            if (features is not null
                && (features.TryFind(sample, MapFeatureKind.Hurt, out _)
                    || features.TryFind(floorTr.EndPos, MapFeatureKind.Hurt, out _)
                    || features.TryFind(new Vector3(sample.X, sample.Y, sampleZ + mins.Z + 8f), MapFeatureKind.Hurt, out _)
                    || features.SweptHullOverlapsHurt(lastSafeFloor, floorTr.EndPos, mins, maxs)))
            {
                return false;
            }

            if (field is not null)
            {
                if (!field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                    || !under.Has(NavContent.Standable)
                    || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                    || MathF.Abs(under.FloorZ + NavDistanceField.OriginAboveFloor - sampleZ) > BotNavigation.JumpStepHeight)
                {
                    return false;
                }
            }

            prevFloorZ = sampleZ;
            lastSafeFloor = floorTr.EndPos;
        }

        // Verify destination hull is free of solid overlap.
        TraceResult destOverlap = Api.Trace.Trace(lastSafeFloor, mins, maxs, lastSafeFloor, MoveFilter.NoMonsters, bot);
        if (destOverlap.StartSolid || destOverlap.AllSolid)
            return false;

        // Open-air runoff ledge guard (+24 qu past probeDist): if nothing blocks the space past probeDist,
        // verify there is no immediate ledge drop-off, void, lava, or trigger_hurt hull overlap right beyond the nudge.
        Vector3 runoffProbe = lastSafeFloor + dir * 24f;
        TraceResult runoffHoriz = Api.Trace.Trace(lastSafeFloor + new Vector3(0f, 0f, 8f), Vector3.Zero, Vector3.Zero,
            runoffProbe + new Vector3(0f, 0f, 8f), MoveFilter.NoMonsters, bot);
        if (!runoffHoriz.StartSolid && !runoffHoriz.AllSolid && runoffHoriz.Fraction >= 0.99f)
        {
            if (features is not null && features.SweptHullOverlapsHurt(lastSafeFloor, runoffProbe, mins, maxs))
                return false;
            if (NeuralObservation.IsProjectedLandingHazardous(lastSafeFloor, runoffProbe, field, features))
                return false;
            TraceResult runoffDown = Api.Trace.Trace(runoffProbe + new Vector3(0f, 0f, 8f), Vector3.Zero, Vector3.Zero,
                runoffProbe - new Vector3(0f, 0f, 96f), MoveFilter.NoMonsters, bot);
            if (runoffDown.StartSolid || runoffDown.AllSolid || runoffDown.Fraction >= 1f || runoffDown.PlaneNormal.Z <= 0.7f
                || MathF.Abs(runoffDown.EndPos.Z + NavDistanceField.OriginAboveFloor - lastSafeFloor.Z) > BotNavigation.JumpStepHeight)
            {
                return false;
            }
            if (features is not null)
            {
                Vector3 runoffSettled = new(runoffProbe.X, runoffProbe.Y, runoffDown.EndPos.Z + NavDistanceField.OriginAboveFloor);
                if (features.SweptHullOverlapsHurt(lastSafeFloor, runoffSettled, mins, maxs))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Wave 10 F3 multi-distance guarded recenter probe fallback: tests primary <c>min(horizDist, 64)</c>,
    /// then progressively shorter distances (<c>32 qu</c>, then <c>16 qu</c>) using the exact same strict
    /// <see cref="IsSafeRecenterStep"/> (<c>&gt;= 0.999f</c> hull sweep, dense floor, <c>OverlapsHurtBox</c>,
    /// and <c>+24 qu</c> runoff) checks so narrow-corridor recentering succeeds safely without weakening guards.
    /// </summary>
    public static bool TryFindSafeRecenterProbeDistance(Player bot, Vector3 dir, float horizDist,
        NavField? field, MapFeatures? features, out float safeProbeDist)
    {
        safeProbeDist = 0f;
        if (horizDist <= 1f)
            return false;

        float primary = MathF.Min(horizDist, 64f);
        ReadOnlySpan<float> candidates = stackalloc float[] { primary, 32f, 16f };
        float prevTried = float.PositiveInfinity;
        for (int i = 0; i < candidates.Length; i++)
        {
            float d = MathF.Min(horizDist, candidates[i]);
            if (d <= 1f || d >= prevTried - 0.5f)
                continue;
            prevTried = d;
            if (IsSafeRecenterStep(bot, dir, d, field, features))
            {
                safeProbeDist = d;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Wave 9 + Wave 10 F3 guarded settle recenter (ONLY active when <c>bot_neural_settle_guard=1</c>):
    /// when a bot is grounded with valid LOS and <c>|dz| &lt;= 48</c>, stalled (<c>vXY &lt; 12</c> for
    /// <c>&gt;= 0.2s</c>) in the outer ring <c>(32, 160]</c> qu, perform a swept-hull + dense-floor +
    /// ledge/hazard-checked short inward nudge (with <c>64 -&gt; 32 -&gt; 16 qu</c> tight-geometry fallback)
    /// and counterbrake inside <c>&lt;= 28</c> qu with zero jump.
    /// </summary>
    private bool TryComputeGuardedRecenterMove(Player bot, in MoveIntent intent, NavField? field,
        MapFeatures? features, float viewYaw, float now, out Vector3 moveValues)
    {
        moveValues = Vector3.Zero;
        bool guardEligible = SettleGuardEnabled
            && !_settleGuardEngaged
            && intent.StopAtGoal
            && intent.ArrivalMode != ArrivalSemantic.PassThrough;
        if (!guardEligible)
        {
            _settleRecenterActive = false;
            _settleRingStallSince = -1f;
            return false;
        }

        Vector3 toGoal = intent.GoalPos - bot.Origin;
        float horizDist = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
        float dz = MathF.Abs(toGoal.Z);
        float horizSpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
        bool hasThreat = intent.DangerUrgency > 0.25f;
        bool inHazard = bot.WaterLevel > 0
            || (features is not null && (features.TryFind(bot.Origin, MapFeatureKind.Hurt, out _)
                || features.TryFind(bot.Origin, MapFeatureKind.JumpPad, out _)))
            || (Api.Services is not null && (Api.Trace.PointContents(bot.Origin) & (SuperContents.Lava | SuperContents.Slime)) != 0);
        bool validLos = TrainingEnv.HasLocalStopLos(bot.Origin, intent.GoalPos, field);

        if (!bot.OnGround || hasThreat || inHazard || dz > SettleMaxVerticalDelta || !validLos
            || horizDist > RingRecenterMaxRadius + 16f)
        {
            _settleRecenterActive = false;
            _settleRingStallSince = -1f;
            return false;
        }

        if (!_settleRecenterActive)
        {
            if (horizDist > SettleInnerRadius && horizDist <= RingRecenterMaxRadius
                && horizSpeed < SettleSpeedThreshold)
            {
                if (_settleRingStallSince < 0f)
                    _settleRingStallSince = now;
                if (now - _settleRingStallSince >= SettleStableDuration)
                    _settleRecenterActive = true;
                else
                    return false;
            }
            else
            {
                _settleRingStallSince = -1f;
                return false;
            }
        }

        Vector3 wishWorld;
        if (horizDist <= RingRecenterCounterbrakeRadius)
        {
            // Inside <= 28 qu: at creep speeds (<= 150 qu/s), neutral zero wishmove lets Xonotic ground
            // friction (~600 qu/s^2) stop monotonically to exact 0 qu/s within ~12 qu without oscillating
            // across 4-tick neural intervals; only apply mild counterbrake if moving faster than 150 qu/s.
            if (horizSpeed > 150f)
            {
                float brakeMag = MathF.Min(80f, (horizSpeed - 120f) * 0.5f);
                wishWorld = new Vector3(-bot.Velocity.X, -bot.Velocity.Y, 0f) * (brakeMag / horizSpeed);
            }
            else
            {
                wishWorld = Vector3.Zero;
            }
        }
        else
        {
            Vector3 dir = new(toGoal.X / horizDist, toGoal.Y / horizDist, 0f);
            if (!TryFindSafeRecenterProbeDistance(bot, dir, horizDist, field, features, out float safeProbeDist))
            {
                _settleRecenterActive = false;
                _settleRingStallSince = -1f;
                return false;
            }
            float maxCreep = safeProbeDist >= 48f ? 150f : (safeProbeDist >= 24f ? 115f : 85f);
            float minCreep = safeProbeDist >= 48f ? 90f : 75f;
            float creepSpeed = Math.Clamp(horizDist * 2.0f, minCreep, maxCreep);
            wishWorld = dir * creepSpeed;
        }

        if (wishWorld.LengthSquared() > 1e-4f)
        {
            VortexArena.Common.Math.QMath.AngleVectors(new Vector3(0f, viewYaw, 0f), out Vector3 vf, out Vector3 vr, out _);
            moveValues = new Vector3(
                VortexArena.Common.Math.QMath.Dot(wishWorld, vf),
                VortexArena.Common.Math.QMath.Dot(wishWorld, vr),
                0f);
        }
        return true;
    }

    internal void HoldMovementWeapon(Weapon weapon)
    {
        ChosenWeapon = weapon;
        if (!ReferenceEquals(Inventory.CurrentWeapon(Bot), weapon))
            Inventory.SwitchWeapon(Bot, weapon);
        _neuralWeaponCommitUntil = Api.Clock.Time + WeaponCommitDuration;
    }

    internal bool CanRouteBlasterClimb => MovementWeaponGrade >= BotMovementGrade.Pro
        && (IsTrainingOrBench || Difficulty.Movement >= BotMovementGrade.Pro)
        && Bot.Health >= 45 && NeuralObservation.MovementWeaponAt(0) is { } blaster
        && Bot.OwnedWeaponSet.Has(blaster);

    private BotMovementGrade MovementWeaponGrade =>
        Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players")
            || Locomotor?.AdvancedStage == CourseGenerator.Stage.SpeedCorridor ? default :
        Locomotor is { AdvancedStage: not 0 } || Cvars.Bool("bot_neural_w26_weapons")
            ? BotMovementGrade.Speedrunner : IsTrainingOrBench ? default : Difficulty.Movement;

    private void MovementShot(NeuralLocomotor loco, in MoveIntent intent, float now, float dt, ref MovementInput input)
    {
        if (loco.WeaponGrade < BotMovementGrade.Pro && loco.AdvancedStage == 0) return;
        loco.WeaponIntent = intent;
        loco.MovementWeapons.Tick(this, Neural?.Field, intent, now, dt, loco.WeaponGrade, loco.AdvancedStage, ref input);
    }

    internal bool CanFireMovementWeapon(Player bot, in MoveIntent intent, float now, float thinkDt, bool secondary = false)
    {
        if (!intent.WeaponMovementAllowed) return false;
        if (secondary && ActualEquippedWeapon(bot) is Devastator
            && bot.WeaponState(new WeaponSlot(0)).LastRocket is { IsFreed: false })
        {
            ReadWeaponSlotTiming(bot, now, out _, out bool switching);
            return !switching;
        }
        if (Locomotor is { GazeOn: true } loco && !loco.MovementWeapons.Claimed)
        {
            ref readonly TraversalState t = ref loco.Traversal;
            if (t.WeaponStalled || (t.ValidatedWeaponGapActive && (!t.WeaponCameraActive
                || t.LastPitch < 45f || MathF.Abs(TraversalController.WrapAngle180(t.LastYaw - t.TargetYaw)) > 30f)))
                return false;
        }
        WeaponSlotState st = bot.WeaponState(new WeaponSlot(0));
        ReadWeaponSlotTiming(bot, now, out bool fireReady, out bool switchPending);
        if (switchPending || st.Reloading)
            return false;
        if (!NeuralObservation.IsMovementWeapon(ActualEquippedWeapon(bot)))
            return false;
        return fireReady || (st.State == WeaponFireState.InUse && st.AttackFinished <= now + thinkDt);
    }

    private void ApplyMovementWeaponRequest(Player bot, in MoveIntent intent, NeuralLocomotor loco,
        in MovementInput input, float now)
    {
        if (loco.MovementWeapons.Claimed || loco.AdvancedStage != 0
            || (loco.WeaponGrade >= BotMovementGrade.Pro && Vitality(bot) <= WeaponMovementMinHealth)) return;
        if (loco.GazeOn && loco.Traversal.WeaponStalled)
        {
            _neuralWeaponCommitUntil = 0f;
            return;
        }
        if (!intent.WeaponMovementAllowed)
            return;
        if (loco.RequestedWeapon() is not { } wanted || !bot.OwnedWeaponSet.Has(wanted))
            return;

        // Wave 7 F6: Start a movement commitment ONLY on a genuine weapon switch or newly accepted
        // movement maneuver (never blindly refresh the commit deadline while switching or when already held).
        Weapon? invWeapon = Inventory.CurrentWeapon(bot);
        bool genuineSwitch = !ReferenceEquals(wanted, invWeapon);
        bool effectiveAttack = loco.GazeOn
            ? (input.ButtonAttack1 || (input.ButtonAttack2 && TraversalController.IsEffectiveMovementSecondary(bot, wanted)))
            : (input.ButtonAttack1 || input.ButtonAttack2);
        bool newManeuver = !IsWeaponCommitActive(now) && effectiveAttack;

        if (genuineSwitch)
        {
            ChosenWeapon = wanted;
            Inventory.SwitchWeapon(bot, wanted);
            _neuralWeaponCommitUntil = now + WeaponCommitDuration;
        }
        else if (newManeuver)
        {
            _neuralWeaponCommitUntil = now + WeaponCommitDuration;
        }
    }

    /// <summary>
    /// Geodesic route-distance progress watchdog for live neural bots. Replaces <see cref="BotNavigation.CheckGoalProgress"/>
    /// because neural bots never pop intermediate waypoint nodes via <see cref="BotNavigation.Steer"/>.
    /// </summary>
    private void UpdateNeuralGoalProgress(Player bot, float now)
    {
        if (!Nav.HasGoal)
        {
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
            if (!_pendingGoalSet)
            {
                ForceGoalRating();
                TryRecoveryGoal();
            }
            return;
        }

        Vector3 finalGoal = Nav.FinalGoal ?? bot.Origin;

        // Wave 7 F9: Stop/Hold goals (directed HERE markers, defensive holds) stay active through 64 qu so
        // the bot settles smoothly into the 32 qu inner radius instead of discarding the goal at 48-64 qu.
        bool isStopGoal = DirectedGoalProvider is not null || Nav.StopMovingTimeout > now;

        // Reached a pass-through final destination: clear route and force a fresh strategy rating immediately.
        bool capture = GameType is Ctf ctf && ctf.CarriedBy(bot) != null
            && ctf.FlagOf((int)bot.Team)?.HomeOrigin == finalGoal;
        if (capture && Vector3.DistanceSquared(bot.Origin, finalGoal) <= 32 * 32) return;
        if (!capture && !isStopGoal && (bot.Origin - finalGoal).LengthSquared() <= SettleExitRadius * SettleExitRadius)
        {
            Nav.ClearRoute();
            ForceGoalRating();
            TryRecoveryGoal();
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
            return;
        }

        if (isStopGoal || Nav.StopMovingTimeout > now)
            return;

        if ((_neuralProgressGoal - finalGoal).LengthSquared() > 64f * 64f)
        {
            _neuralProgressGoal = finalGoal;
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
        }

        float dist = float.MaxValue;
        var br = _builtRoute;
        if (br is not null && br.Route.AllowsBlasterClimb == CanRouteBlasterClimb && Neural?.Field is { } field
            && NavDistanceField.TryResolveCacheKey(field, finalGoal, out int seed, out var stamp, out _)
            && br.Seed == seed && br.Stamp.Equals(stamp))
        {
            float d = br.Route.DistanceAt(bot.Origin);
            if (d >= NavDistanceField.Unreachable
                && br.Route.TryResolvePhysicalFloorDistance(bot.Origin, Neural?.Features, out _, out float fbD))
                d = fbD;
            if (d < NavDistanceField.Unreachable)
                dist = d;
        }
        if (dist >= NavDistanceField.Unreachable)
            dist = (bot.Origin - finalGoal).Length();

        if (dist < _neuralBestRouteDist - 16f || _neuralBestRouteDist == float.MaxValue)
        {
            _neuralBestRouteDist = dist;
            _neuralNoProgressSince = 0f;
        }
        else if (_neuralNoProgressSince == 0f)
        {
            _neuralNoProgressSince = now;
        }
        else if (now - _neuralNoProgressSince > 1.2f)
        {
            if (!bot.OnGround && bot.WaterLevel < WaterLevelSwimming) return;
            RejectCurrentGoal(now);
            TryRecoveryGoal();
            _neuralBestRouteDist = float.MaxValue;
            _neuralNoProgressSince = 0f;
        }
    }

    /// <summary>
    /// Disaggregated per-threat live danger details for Wave 14 R3 execution context (offsets 567..575),
    /// retaining independent turret, incoming-projectile, and projected-landing signals alongside legacy 314..317.
    /// </summary>
    public struct LiveDangerDetails
    {
        public bool TurretExposed;
        public Vector3 TurretSourceDir;
        public Vector3 IncomingProjectileRelVel;
        public bool ProjectedLandingDanger;
        public float ProjectedLandingTimeToUnsafe;
    }

    /// <summary>
    /// Scan incoming <see cref="Entity.BotDodge"/> projectiles, hostile <c>turret_projectile</c> bolts,
    /// hostile team-relative turrets with LOS, active hurt/lava volumes, and projected landing hazards along
    /// velocity/intended motion to populate existing 322-float tactical danger channels (Wave 9 S6/S10).
    /// Returns true when the bot is currently exposed in a hostile team-relative turret's LOS fire line.
    /// </summary>
    public static bool SampleLiveDanger(Player bot, NavField? field, MapFeatures? features,
        Vector3 intendedDir, float now,
        out Vector3 dangerDir, out float urgency, out float timeToImpact)
        => SampleLiveDanger(bot, field, features, intendedDir, now,
            out dangerDir, out urgency, out timeToImpact, out _);

    /// <inheritdoc cref="SampleLiveDanger(Player, NavField?, MapFeatures?, Vector3, float, out Vector3, out float, out float)"/>
    public static bool SampleLiveDanger(Player bot, NavField? field, MapFeatures? features,
        Vector3 intendedDir, float now,
        out Vector3 dangerDir, out float urgency, out float timeToImpact,
        out LiveDangerDetails details)
        => SampleLiveDanger(bot, field, features, intendedDir, now,
            out dangerDir, out urgency, out timeToImpact, out details, null);

    private static bool SampleLiveDanger(Player bot, NavField? field, MapFeatures? features,
        Vector3 intendedDir, float now,
        out Vector3 dangerDir, out float urgency, out float timeToImpact,
        out LiveDangerDetails details, IReadOnlyList<Entity>? threats)
    {
        dangerDir = Vector3.Zero;
        urgency = 0f;
        timeToImpact = 0f;
        details = default;
        bool inHostileTurretLos = false;
        float bestProjUrg = 0f;
        float bestTurretUrg = 0f;

        Vector3 origin = bot.Origin;
        Vector3 botEye = origin + (bot.ViewOfs != Vector3.Zero ? bot.ViewOfs : new Vector3(0f, 0f, 24f));

        IReadOnlyList<Entity>? all = threats ?? (Api.Services is not null ? Api.Entities.All : null);
        if (all is not null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                Entity head = all[i];
                if (head.IsFreed) continue;

                // 1. Incoming BotDodge projectiles & hostile turret projectiles (e.g. courtfun plasma balls).
                bool isTurretProj = !head.BotDodge && head.ClassName == "turret_projectile";
                if (head.BotDodge || isTurretProj)
                {
                    if (ReferenceEquals(head.Owner, bot)) continue;
                    if (isTurretProj && bot.Team > 0f && head.Team > 0f && Teams.SameTeam(bot, head)) continue;

                    float rating = head.BotDodgeRating > 0f ? head.BotDodgeRating : (isTurretProj ? 150f : 100f);
                    float vl = head.Velocity.Length();
                    if (vl > 120f)
                    {
                        Vector3 n = head.Velocity / vl;
                        Vector3 toBot = origin - head.Origin;
                        float along = Vector3.Dot(toBot, n);
                        if (along <= -rating || along >= vl * 2.0f + rating) continue;

                        Vector3 lateral = toBot - n * along;
                        float latDist = lateral.Length();
                        float radius = MathF.Max(rating, 120f);
                        if (latDist >= radius) continue;

                        float tti = MathF.Max(0f, along / vl);
                        float prox = 1f - latDist / radius;
                        float timeFactor = Math.Clamp(1f - tti / 2f, 0f, 1f);
                        float u = Math.Clamp(prox * (0.35f + 0.65f * timeFactor) * MathF.Min(rating / 40f, 1.5f), 0f, 1f);
                        if (u > bestProjUrg)
                        {
                            bestProjUrg = u;
                            details.IncomingProjectileRelVel = head.Velocity - bot.Velocity;
                        }
                        if (u > urgency)
                        {
                            urgency = u;
                            timeToImpact = tti;
                            Vector3 evade = new(lateral.X, lateral.Y, 0f);
                            dangerDir = evade.LengthSquared() > 1f
                                ? Vector3.Normalize(evade)
                                : new Vector3(-n.Y, n.X, 0f);
                        }
                    }
                    else
                    {
                        Vector3 away = origin - head.Origin;
                        float dist = away.Length();
                        float radius = MathF.Max(rating * 2f, 160f);
                        if (dist >= radius) continue;

                        float u = Math.Clamp(1f - dist / radius, 0f, 1f);
                        if (u > bestProjUrg)
                        {
                            bestProjUrg = u;
                            details.IncomingProjectileRelVel = head.Velocity - bot.Velocity;
                        }
                        if (u > urgency)
                        {
                            urgency = u;
                            timeToImpact = 0.25f;
                            Vector3 evade = new(away.X, away.Y, 0f);
                            dangerDir = evade.LengthSquared() > 1e-4f ? Vector3.Normalize(evade) : Vector3.UnitX;
                        }
                    }
                    continue;
                }

                // 2. Hostile team-relative turrets (e.g. courtfun turret_plasma) with clear LOS.
                if (head.ClassName.Length > 7
                    && head.ClassName[0] == 't'
                    && head.ClassName.StartsWith("turret_", StringComparison.Ordinal)
                    && head.DeadState == DeadFlag.No
                    && head.Health > 0f
                    && TurretAI.TryGetState(head, out TurretState ts)
                    && ts.Active)
                {
                    if (bot.Team > 0f && head.Team > 0f && Teams.SameTeam(bot, head))
                        continue; // friendly turret

                    Vector3 shotOrg = ts.ShotOrg != Vector3.Zero ? ts.ShotOrg : TurretAI.ShotOrigin(head);
                    Vector3 fromTurret = botEye - shotOrg;
                    float distSq = fromTurret.LengthSquared();
                    if (distSq < 1f || distSq > 2400f * 2400f)
                        continue;

                    TraceResult los = Api.Trace.Trace(shotOrg, Vector3.Zero, Vector3.Zero, botEye,
                        MoveFilter.NoMonsters, head);
                    if (los.StartSolid || los.AllSolid || los.Fraction < 0.99f)
                        continue;

                    inHostileTurretLos = true;
                    float dist = MathF.Sqrt(distSq);
                    float u = Math.Clamp(1f - dist / 2400f, 0.35f, 0.85f);
                    if (ReferenceEquals(head.Enemy, bot))
                        u = Math.Clamp(u + 0.15f, 0.50f, 0.95f);
                    float tti = MathF.Min(2f, dist / 2000f + MathF.Max(0f, ts.AttackFinished - now));
                    if (u > bestTurretUrg)
                    {
                        bestTurretUrg = u;
                        details.TurretExposed = true;
                        // Direction from bot toward turret source (unit vector).
                        details.TurretSourceDir = -fromTurret * (1f / dist);
                    }
                    if (u > urgency)
                    {
                        urgency = u;
                        timeToImpact = tti;
                        Vector3 horiz = new(fromTurret.X, fromTurret.Y, 0f);
                        float hLen = horiz.Length();
                        Vector3 perp = hLen > 1e-3f
                            ? new Vector3(-horiz.Y / hLen, horiz.X / hLen, 0f)
                            : Vector3.UnitX;
                        if (intendedDir.X * perp.X + intendedDir.Y * perp.Y < 0f)
                            perp = -perp;
                        dangerDir = perp;
                    }
                }
            }
        }

        // 3. Immediate hurt volume or lava underfoot.
        if (urgency < 1f && features is not null
            && features.TryFind(origin, MapFeatureKind.Hurt, out MapFeature hurt))
        {
            Vector3 away = new(origin.X - hurt.Centre.X, origin.Y - hurt.Centre.Y, 0f);
            dangerDir = away.LengthSquared() > 1e-4f ? Vector3.Normalize(away) : Vector3.UnitX;
            urgency = 1f;
            timeToImpact = 0f;
        }
        else if (urgency < 1f && Api.Services is not null
                 && (Api.Trace.PointContents(origin) & SuperContents.Lava) != 0)
        {
            Vector3 back = new(-bot.Velocity.X, -bot.Velocity.Y, 0f);
            dangerDir = back.LengthSquared() > 1e-3f ? Vector3.Normalize(back) : Vector3.UnitX;
            urgency = 1f;
            timeToImpact = 0f;
        }

        // 4. Braking-distance projected landing hazard probe ahead along velocity (Wave 10 F1b:
        //    go void ledges, afterslime lava/slime). Scales max lookahead by braking distance
        //    vXY^2 / (2 * decel) clamped to [176, 420] qu so fast bunnyhopping bots receive early
        //    braking warnings, while exempting verified safe jump-pad flight trajectories.
        //    Wave 14 R3: always record independent projected-landing signal in details even when
        //    turret/projectile urgency >= 0.95, while keeping legacy urgency/dangerDir bit-exact.
        if (!bot.IsDead
            && bot.Velocity.Z <= 260f
            && (field is not null || features is not null)
            && !IsInSafeJumpPadFlight(bot, field, features, now))
        {
            float vXY = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
            if (vXY >= 60f)
            {
                const float brakeDecel = 650f;
                float brakingDist = (vXY * vXY) / (2f * brakeDecel);
                float maxLookahead = Math.Clamp(MathF.Max(176f, brakingDist), 176f, 420f);
                Vector3 probeDir = new(bot.Velocity.X / vXY, bot.Velocity.Y / vXY, 0f);

                int probeCount = maxLookahead > 176f
                    ? Math.Clamp((int)MathF.Ceiling(maxLookahead / 88f), 4, 5)
                    : 3;
                ReadOnlySpan<float> baseTimes = stackalloc float[] { 0.16f, 0.32f, 0.48f };

                for (int pi = 0; pi < probeCount; pi++)
                {
                    float dist;
                    float dt;
                    if (maxLookahead <= 176f)
                    {
                        dt = baseTimes[pi];
                        dist = Math.Clamp(vXY * dt, 40f, 176f);
                    }
                    else
                    {
                        dist = Math.Clamp(maxLookahead * ((pi + 1) / (float)probeCount), 40f, maxLookahead);
                        dt = dist / vXY;
                    }

                    float zProj = bot.OnGround
                        ? origin.Z
                        : origin.Z + bot.Velocity.Z * dt - 400f * dt * dt;
                    Vector3 projPt = new(origin.X + probeDir.X * dist, origin.Y + probeDir.Y * dist, zProj);
                    if (!NeuralObservation.IsProjectedLandingHazardous(origin, projPt, field, features))
                        continue;

                    details.ProjectedLandingDanger = true;
                    details.ProjectedLandingTimeToUnsafe = dt;

                    if (urgency < 0.95f)
                    {
                        float u = Math.Clamp(1f - dt / 0.65f, 0.45f, 0.95f);
                        if (u > urgency)
                        {
                            urgency = u;
                            timeToImpact = dt;
                            dangerDir = PickSafeHazardEvasionDir(origin, probeDir, field);
                        }
                    }
                    break;
                }
            }
        }

        return inHostileTurretLos;
    }

    /// <summary>
    /// Wave 10 F1b / Wave 16: true when <paramref name="bot"/> is actively launching from or flying along a
    /// validated <see cref="MapFeatureKind.JumpPad"/> trajectory registered in <see cref="NavDistanceField.RegisterWarps"/>
    /// toward its baked safe <see cref="MapFeature.Exit"/> landing (so intermediate void/lava underneath the
    /// jump-pad arc does not trigger a false landing hazard).
    /// Always requires validated warp registration on <paramref name="field"/> (returns false when
    /// <paramref name="field"/> is null or has not registered validated warps for that pad).
    /// Returns false once grounded off a pad trigger, or after landing and later jumping off another ledge
    /// (<c>LastGroundTime &gt; LastTeleportTime</c>), or if the bot air-strafed away from the pad's exit arc.
    /// </summary>
    public static bool IsInSafeJumpPadFlight(Player bot, NavField? field, MapFeatures? features, float now,
        bool requireRegisteredWarp = true)
    {
        _ = requireRegisteredWarp;
        if (field is null || features is null)
            return false;

        Vector3 origin = bot.Origin;
        if (features.TryFind(origin, MapFeatureKind.JumpPad, out _))
            return NavDistanceField.IsInsideValidatedTransit(field, origin, features, MapFeatureKind.JumpPad);

        if (bot.OnGround)
            return false;

        // PlayerPhysics updates LastGroundTime on every grounded tick, whereas Jumppads.cs stamps
        // LastTeleportTime & LastTeleportOrigin on launch and unsets OnGround. Therefore an unbroken
        // post-launch pad flight has LastGroundTime <= LastTeleportTime + 0.05f (even though JumpPadCount
        // can remain > 0 later in the episode after landing).
        bool unbrokenPadAirborne = bot.JumpPadCount > 0
            && bot.LastTeleportTime > 0f
            && bot.LastGroundTime <= bot.LastTeleportTime + 0.05f
            && now >= bot.LastTeleportTime - 0.05f;
        if (!unbrokenPadAirborne)
            return false;

        float elapsed = MathF.Max(0f, now - bot.LastTeleportTime);

        Entity?[]? usedPads = bot.JumpPadsUsed;
        IReadOnlyList<MapFeature> all = features.All;
        bool matchedAnyPad = false;

        for (int i = 0; i < all.Count; i++)
        {
            MapFeature f = all[i];
            if (f.Kind != MapFeatureKind.JumpPad) continue;

            bool sourceMatch = false;
            if (usedPads is not null && f.Source is not null)
            {
                int usedCount = Math.Min(bot.JumpPadCount, usedPads.Length);
                for (int u = 0; u < usedCount; u++)
                {
                    if (ReferenceEquals(usedPads[u], f.Source))
                    {
                        sourceMatch = true;
                        break;
                    }
                }
            }

            bool originMatch = !sourceMatch
                && bot.LastTeleportOrigin != Vector3.Zero
                && f.DistanceSquared(bot.LastTeleportOrigin) <= 96f * 96f;

            if (!sourceMatch && !originMatch)
                continue;

            matchedAnyPad = true;
            if (!NavDistanceField.HasValidatedTransitFeature(field, in f))
                continue;

            float maxFlight = MathF.Max(f.TransitTime + 0.75f, 2.0f);
            if (elapsed > maxFlight)
                continue;

            if (f.Exit == Vector3.Zero || f.Exit == f.Centre)
                continue;
            if (features.TryFind(f.Exit, MapFeatureKind.Hurt, out _)
                || features.OverlapsHurtBox(f.Exit + SpawnSystem.PlayerMins, f.Exit + SpawnSystem.PlayerMaxs))
                continue;
            if (!field.TrySampleBelow(f.Exit + new Vector3(0f, 0f, 32f), out FloorSpan exitSpan)
                || !exitSpan.Has(NavContent.Standable)
                || exitSpan.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void))
                continue;

            Vector3 toExitXY = new(f.Exit.X - origin.X, f.Exit.Y - origin.Y, 0f);
            float exitDistSq = toExitXY.LengthSquared();
            float vXY = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
            if (vXY < 60f)
            {
                if (exitDistSq <= 160f * 160f)
                    return true;
                continue;
            }

            if (exitDistSq <= 1f)
                continue;

            float exitDist = MathF.Sqrt(exitDistSq);
            float align = (bot.Velocity.X * toExitXY.X + bot.Velocity.Y * toExitXY.Y) / (vXY * exitDist);
            if (align >= 0.35f)
                return true;
        }

        if (matchedAnyPad)
            return false;

        return false;
    }

    private static Vector3 PickSafeHazardEvasionDir(Vector3 origin, Vector3 hazardDir, NavField? field)
    {
        Vector3 back = -hazardDir;
        if (field is null)
            return back;

        Vector3 left = new(-hazardDir.Y, hazardDir.X, 0f);
        Vector3 right = -left;
        ReadOnlySpan<Vector3> candidates = stackalloc Vector3[] { back, left, right };
        for (int i = 0; i < candidates.Length; i++)
        {
            Vector3 probe = origin + candidates[i] * 64f;
            if (field.TrySampleBelow(probe, out FloorSpan sp)
                && sp.Has(NavContent.Standable)
                && !sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                && MathF.Abs(sp.FloorZ + NavDistanceField.OriginAboveFloor - origin.Z) <= BotNavigation.JumpStepHeight)
            {
                return candidates[i];
            }
        }
        return back;
    }

    private Vector3 _combatAimTarget;
    private float _combatYawRate, _combatPitchRate;
    private Entity? _combatTrackedEnemy;
    private float _combatTargetAcquiredTime;
    private bool _combatLosClear;

    // Zero-allocation 2-second unwrapped-yaw spin guard for live neural play: prevents robotic >=360 deg
    // traversal/target-whipping spins inside a 2s window while exempting verified continuous single-target
    // close-range circle-strafe tracking so duels never freeze yaw.
    private bool _spinSeeded;
    private float _spinLastTime;
    private float _spinLastYaw;
    private float _spinLastTeleport;
    private int _spinLastPads;
    private Vector3 _spinLastOrigin;
    private float _spinUnwrapped;
    private float _spinBucketAnchor;
    private float _spinB0Min, _spinB0Max;
    private float _spinB1Min, _spinB1Max;
    private float _spinB2Min, _spinB2Max;

    /// <summary>
    /// Compute the live fire solution (aim direction, fire cone, lobbed flag) for <paramref name="enemy"/>
    /// using the active 5-grade <see cref="BotWeaponTuning"/>. Shared by both 16 Hz think ticks and 64 Hz
    /// combat repeat ticks so Grade 4–5 bots never chase stale 16 Hz lead vectors.
    /// </summary>
    private void ComputeLiveCombatFireSolution(
        Player bot, Entity enemy, in BotWeaponTuning wt,
        out Vector3 fireDir, out float maxDev, out bool lobbed, out Vector3 aimPoint)
    {
        Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
            ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
            : enemy.Origin + enemy.ViewOfs;

        // Grade 4–5 splash-at-feet: when holding an explosive splash weapon (Devastator/Mortar) against a
        // grounded opponent at close-to-mid range, aim at their feet so near-misses still deal splash damage.
        aimPoint = enemyCenter;
        if (wt.SplashAtFeet && ChosenWeapon is { } cw && (cw.SpawnFlags & WeaponFlags.TypeSplash) != 0
            && (enemy.Flags & EntFlags.OnGround) != 0)
        {
            float distSq = Vector3.DistanceSquared(enemy.Origin, bot.Origin);
            if (distSq <= 750f * 750f && distSq >= 110f * 110f)
                aimPoint = new Vector3(enemyCenter.X, enemyCenter.Y, enemy.Origin.Z - 18f);
        }

        Aim.UpdateShotVectors(bot.Origin);
        float shotSpeed = CurrentShotSpeed();
        Vector3 lead = Aim.IterativeShotLead(aimPoint, enemy.Velocity, shotSpeed, wt.LeadFactor, wt.IterativeLead);
        fireDir = lead - Aim.ShotOrigin;
        lobbed = shotSpeed > 0f && CurrentWeaponIsLobbed();
        if (lobbed)
            fireDir = Aim.BallisticArc(lead, shotSpeed, ProjectileGravity(), CurrentWeaponLaunchUpSpeed());

        maxDev = Aim.MaxFireDeviation(lead, EffectiveWeaponSkill(), ChosenWeapon?.BotAimAccurate() ?? true);
    }

    // Skill-scaled 64 Hz live combat aiming & trigger update (fixes the 175 deg/s Unhuman regression).
    private Vector3 AdvanceLiveCombatView(Vector3 view, float dt, float now, Entity? enemy, bool updateFireButtons, ref MovementInput repeat)
    {
        BotWeaponTuning wt = Difficulty.WeaponTuning;
        float effSkill = EffectiveWeaponSkill();
        if (enemy is { IsFreed: false, DeadState: DeadFlag.No })
        {
            if (!ReferenceEquals(_combatTrackedEnemy, enemy))
            {
                _combatTrackedEnemy = enemy;
                _combatTargetAcquiredTime = now;
            }

            Aim.ViewAngles = view;
            ComputeLiveCombatFireSolution(Bot, enemy, in wt, out Vector3 fireDir, out float maxDev, out bool lobbed, out Vector3 aimPoint);
            Aim.AdvanceCombatTrack(
                fireDir, Bot.Origin, in wt, effSkill, dt, now, maxDev,
                ref _combatYawRate, ref _combatPitchRate, _combatTargetAcquiredTime, enemy);

            if (updateFireButtons)
            {
                bool fireAllowed = !Cvars.Bool("bot_nofire") && !Cvars.Bool("_independent_players");
                ReadWeaponSlotTiming(Bot, now, out _, out bool switchPending);
                if (fireAllowed && !switchPending && (_combatLosClear || lobbed || LineOfFireClear(aimPoint, enemy)))
                {
                    bool want1 = Aim.ShouldFire(now);
                    bool want2 = false;
                    if (want1 && ChosenWeapon is { } w)
                    {
                        _botAimState.Random01 = (float)_rng.NextDouble();
                        _botAimState.Actor = Bot;
                        if (w.BotWantsSecondary((enemy.Origin - Bot.Origin).Length(), Skill, ref _botAimState))
                        {
                            want1 = false;
                            want2 = true;
                        }
                    }
                    if (ChosenWeapon is { } dw
                        && dw.BotWantsDetonate(Bot, new WeaponSlot(0), Skill, Players(), ShouldAttackDelegate))
                    {
                        want1 = false;
                        want2 = true;
                    }
                    if (ChosenWeapon is { } fw && fw.BotForbidsFire((enemy.Origin - Bot.Origin).Length(), Skill))
                    {
                        want1 = false;
                        want2 = false;
                    }
                    repeat.ButtonAttack1 = want1;
                    repeat.ButtonAttack2 = want2;
                    if (want1 || want2)
                    {
                        _lastAttackTime = now;
                        LastFiredWeapon = ActualEquippedWeapon(Bot) ?? ChosenWeapon;
                    }
                }
                else
                {
                    repeat.ButtonAttack1 = false;
                    repeat.ButtonAttack2 = false;
                }
            }
            return Aim.ViewAngles;
        }

        float yaw = TraversalController.WrapAngle180(_combatAimTarget.Y - view.Y);
        float pitch = TraversalController.WrapAngle180(view.X);
        float target = CombatPitch(Bot, Bot.Enemy, _combatAimTarget.X);
        view.Y = TraversalController.WrapAngle360(view.Y + TraversalController.AdvanceAxis(
            yaw, ref _combatYawRate, dt, wt.MaxYawRateDegPerSec, wt.MaxYawAccelDegPerSec2, wt.TrackingGain, precision: true));
        view.X = CombatPitch(Bot, Bot.Enemy, pitch + TraversalController.AdvanceAxis(
            target - pitch, ref _combatPitchRate, dt, wt.MaxPitchRateDegPerSec, wt.MaxPitchAccelDegPerSec2, wt.TrackingGain, precision: true));
        return view;
    }

    private float CombatPitch(Player bot, Entity? enemy, float pitch)
    {
        Vector3 offset = enemy is { IsFreed: false, DeadState: DeadFlag.No }
            ? enemy.Origin - bot.Origin : Vector3.Zero;
        float maxPitch = Difficulty.WeaponTuning.MaxCombatPitchDeg;
        return BotAim.TrackingPitch(pitch, offset.Z, new Vector2(offset.X, offset.Y).Length(), maxPitch);
    }

    // Damage and other players can change angles or invalidate targets after input was emitted.
    internal void BoundNeuralPitchAfterPhysics()
    {
        if (Locomotor is not { } loco) return;
        loco.MovementWeapons.AfterPhysics(Bot);
        if (!loco.GazeOn || Bot.IsDead || Bot.IsObserver) return;
        float pitch = TraversalController.WrapAngle180(Bot.ViewAngles.X);
        float boundedPitch = pitch;
        if (MathF.Abs(pitch) > 22f)
        {
            boundedPitch = LastControlMode == NeuralControlMode.CombatTracking
                ? CombatPitch(Bot, Bot.Enemy, pitch)
                : Math.Clamp(pitch, -22f, MathF.Max(loco.MovementWeapons.PitchLimit,
                    loco.Traversal.WeaponCameraActive ? 58f : 22f));
        }

        float yaw = TraversalController.WrapAngle360(Bot.ViewAngles.Y);
        float boundedYaw = yaw;
        if (!IsTrainingOrBench && Api.Services is not null)
        {
            float now = Api.Clock.Time;
            bool reset = loco.MovementWeapons.Claimed || !_spinSeeded
                || now < _spinLastTime
                || now - _spinLastTime > 0.25f
                || Bot.LastTeleportTime != _spinLastTeleport
                || Bot.JumpPadCount > _spinLastPads
                || Vector3.DistanceSquared(Bot.Origin, _spinLastOrigin) > 256f * 256f;
            if (reset)
            {
                _spinSeeded = true;
                _spinUnwrapped = 0f;
                _spinBucketAnchor = now;
                _spinB0Min = _spinB0Max = 0f;
                _spinB1Min = _spinB1Max = 0f;
                _spinB2Min = _spinB2Max = 0f;
            }
            else
            {
                // Three 1.05s buckets always cover at least [now - 2.10s, now] with zero allocations.
                if (now - _spinBucketAnchor >= 1.05f)
                {
                    _spinB2Min = _spinB1Min; _spinB2Max = _spinB1Max;
                    _spinB1Min = _spinB0Min; _spinB1Max = _spinB0Max;
                    _spinB0Min = _spinUnwrapped; _spinB0Max = _spinUnwrapped;
                    _spinBucketAnchor = now;
                }
                float winMin = MathF.Min(_spinB0Min, MathF.Min(_spinB1Min, _spinB2Min));
                float winMax = MathF.Max(_spinB0Max, MathF.Max(_spinB1Max, _spinB2Max));
                float dyaw = TraversalController.WrapAngle180(yaw - _spinLastYaw);
                float tickDt = Math.Clamp(now - _spinLastTime, 1f / 240f, 0.1f);
                // Smoothly taper sustained monotonic same-direction turning past 210 deg down to 160 deg/s
                // instead of slamming into a hard stop, while still capping strictly below 350 deg so
                // bots never execute robotic >=360 deg tornado spins inside any 2.0s window.
                const float TaperSpanDeg = 210f;
                const float HardSpanDeg = 350f;
                float sustainedStep = 160f * tickDt;
                float cand = _spinUnwrapped + dyaw;
                if (dyaw > 0f && cand - winMin > TaperSpanDeg)
                {
                    float softMax = MathF.Min(dyaw, sustainedStep);
                    float hardMax = MathF.Max(0f, winMin + HardSpanDeg - _spinUnwrapped);
                    dyaw = MathF.Min(softMax, hardMax);
                    boundedYaw = TraversalController.WrapAngle360(_spinLastYaw + dyaw);
                    _combatYawRate = MathF.Min(_combatYawRate, dyaw / tickDt);
                }
                else if (dyaw < 0f && winMax - cand > TaperSpanDeg)
                {
                    float softMin = MathF.Max(dyaw, -sustainedStep);
                    float hardMin = MathF.Min(0f, winMax - HardSpanDeg - _spinUnwrapped);
                    dyaw = MathF.Max(softMin, hardMin);
                    boundedYaw = TraversalController.WrapAngle360(_spinLastYaw + dyaw);
                    _combatYawRate = MathF.Max(_combatYawRate, dyaw / tickDt);
                }
                _spinUnwrapped += dyaw;
                if (_spinUnwrapped < _spinB0Min) _spinB0Min = _spinUnwrapped;
                if (_spinUnwrapped > _spinB0Max) _spinB0Max = _spinUnwrapped;
            }
            _spinLastTime = now;
            _spinLastYaw = boundedYaw;
            _spinLastTeleport = Bot.LastTeleportTime;
            _spinLastPads = Bot.JumpPadCount;
            _spinLastOrigin = Bot.Origin;
        }

        if (pitch != boundedPitch || yaw != boundedYaw)
        {
            Vector3 view = new(boundedPitch, boundedYaw, 0f);
            Bot.Angles = Bot.ViewAngles = Aim.ViewAngles = view;
            var next = LastInput;
            next.ViewAngles = view;
            LastInput = next;
        }
    }

    private MovementInput NeuralThinkProduce(Player bot, float dt, float now, bool jumpHeld)
    {
        using var _scope = VortexArena.Common.Diagnostics.Prof.Sample("bot.nn");

        NeuralLocomotor loco = Locomotor!;
        NeuralBotService svc = Neural!;
        // Live play defaults to smooth gaze. Preserve the explicitly unguarded,
        // legacy-aim and shadow diagnostic paths, and the training opt-in contract.
        loco.WeaponGrade = MovementWeaponGrade;
        if (loco.WeaponGrade < BotMovementGrade.Pro) loco.MovementWeapons = default;
        loco.WeaponGaze = Cvars.Bool("bot_neural_w26_weapons") && loco.WeaponGrade >= BotMovementGrade.Pro;
        loco.LiveGaze = IntentOverride is null && ScenarioDestinationProvider is null
            && ExpertAimOwnershipEnabled && !TraversalController.ShadowEnabled
            && SettleGuardEnabled;

        // Refresh moving platform bounds/phases at most once per sim tick across all bots.
        svc.RefreshFeatures(now);

        float thinkDt = _neuralPrevThink > 0f ? Math.Clamp(now - _neuralPrevThink, 1f / 144f, 0.5f) : dt;
        _neuralPrevThink = now;

        // ---- Fast path for training / eval (IntentOverride is set, O1) ----
        // Skips RouteFor ThreadPool floods, discarded PointAlongRoute walks, live enemy/aim lead, and live
        // danger scans because the environment supplies the authoritative MoveIntent directly.
        if (IntentOverride is not null)
        {
            loco.LiveMovementTuning = null;
            ReadWeaponSlotTiming(bot, now, out bool trFireReady, out bool trSwitchPending);
            var ovIntent = new MoveIntent
            {
                WeaponMovementAllowed = true,
                HullMins = Nav.Mins,
                HullMaxs = Nav.Maxs,
                EffectiveJumpHeld = jumpHeld,
                WeaponFireReady = trFireReady,
                WeaponSwitchPending = trSwitchPending,
                WeaponCommitActive = now < _neuralWeaponCommitUntil,
            };
            ovIntent = IntentOverride(ovIntent);

            bool ovSettled = UpdateSettleGuard(bot, in ovIntent, now);
            bool ovExpertAim = ovIntent.AimRequired && ExpertAimOwnershipEnabled;
            Vector3 ovPreTurnView = Aim.ViewAngles;
            Vector3? ovViewOverride = null;

            if (ovExpertAim)
            {
                ovIntent.WeaponMovementAllowed = false;
                ovIntent.SmoothAimConstraint = loco.GazeOn;
                if (!ovIntent.SmoothAimConstraint)
                    Aim.TurnTowardDesired(ovIntent.RequiredAimAngles, Skill, hasEnemy: true, deltaTOverride: thinkDt);
                ovViewOverride = Aim.ViewAngles;
                LastControlMode = NeuralControlMode.CombatTracking;
            }
            else if (ovSettled)
            {
                ovIntent.WeaponMovementAllowed = false;
                ovViewOverride = Aim.ViewAngles;
                LastControlMode = NeuralControlMode.SettledHold;
            }
            else
            {
                LastControlMode = NeuralControlMode.FreeTraversal;
            }

            MovementInput ovInput = loco.Think(bot, ovIntent, svc.Field, svc.Features,
                ovPreTurnView, now, thinkDt, Nav.MaxSpeed, traceFan: Cvars.Bool("bot_neural_tracefan"),
                finalViewOverride: ovViewOverride, tickDt: dt,
                isCombatTracking: ovExpertAim, isSettledHold: ovSettled, recenterActive: _settleRecenterActive,
                jumpHeld: jumpHeld);

            MovementShot(loco, ovIntent, now, dt, ref ovInput);
            Aim.ViewAngles = ovInput.ViewAngles;

            if (ovSettled)
            {
                SettleGuardEngagedThinks++;
                NeuralAction raw = loco.RawRequestedAction;
                if (raw.MoveForward != 0f || raw.MoveRight != 0f || raw.Jump
                    || MathF.Abs(raw.YawDelta) > 0.1f || MathF.Abs(raw.PitchDelta) > 0.1f
                    || raw.Attack1 || raw.Attack2 || raw.WeaponSelect >= 0)
                {
                    SettleGuardInterventions++;
                }
                _jumpTime = float.NegativeInfinity;
                bool holdCrouch = bot.IsDucked && WouldStandHitCeiling(bot);
                return Emit(bot, Vector3.Zero, jump: false, crouch: holdCrouch, attack: false, attack2: false, dt);
            }

            if (!ovSettled && !ovExpertAim
                && TryComputeGuardedRecenterMove(bot, in ovIntent, svc.Field, svc.Features, Aim.ViewAngles.Y, now, out Vector3 ovRecenterMove))
            {
                loco.MarkRecenterOverride();
                SettleGuardEngagedThinks++;
                SettleGuardInterventions++;
                _jumpTime = float.NegativeInfinity;
                bool holdCrouch = bot.IsDucked && WouldStandHitCeiling(bot);
                return Emit(bot, ovRecenterMove, jump: false, crouch: holdCrouch, attack: false, attack2: false, dt);
            }

            ApplyMovementWeaponRequest(bot, in ovIntent, loco, in ovInput, now);

            bool ovAttack1 = false, ovAttack2 = false;
            if (CanFireMovementWeapon(bot, in ovIntent, now, thinkDt,
                    ovInput.ButtonAttack2 && !ovInput.ButtonAttack1 && loco.WeaponGrade >= BotMovementGrade.Pro))
            {
                ovAttack1 = ovInput.ButtonAttack1;
                ovAttack2 = ovInput.ButtonAttack2;
            }

            if (Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players"))
            {
                ovAttack1 = false;
                ovAttack2 = false;
            }

            bool ovJump;
            if (loco.LastEarlyBrakeActive)
            {
                SettleGuardEarlyBrakes++;
                _jumpTime = float.NegativeInfinity;
                ovJump = false;
            }
            else if (loco.CancelFinalJump)
            {
                _jumpTime = float.NegativeInfinity;
                ovJump = false;
            }
            else
            {
                ovJump = ovInput.ButtonJump || jumpHeld;
                if (ovInput.ButtonJump)
                    _jumpTime = now;
            }
            if (ovAttack1 || ovAttack2)
            {
                _lastAttackTime = now;
                LastFiredWeapon = ActualEquippedWeapon(bot) ?? ChosenWeapon;
            }

            return Emit(bot, ovInput.MoveValues, ovJump, ovInput.ButtonCrouch, ovAttack1, ovAttack2, dt);
        }

        // ---- 1. geodesic no-progress watchdog & authoritative live/frozen decision ----
        FrozenScenarioDecision decision;
        if (_hasFrozenScenarioDecision)
        {
            decision = _frozenScenarioDecision;
            _hasFrozenScenarioDecision = false;
        }
        else
        {
            if (ScenarioDestinationProvider is null)
                UpdateNeuralGoalProgress(bot, now);
            long started = DecisionSample is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            decision = BuildLiveNeuralDecision(bot, svc, now, jumpHeld);
            DecisionSample?.Invoke(System.Diagnostics.Stopwatch.GetTimestamp() - started);
        }

        MoveIntent intent = decision.Intent;
        Entity? enemy = decision.Enemy;
        Vector3 fireDir = decision.FireDir;
        float maxDev = decision.MaxDev;
        bool losClear = decision.LosClear;
        bool combatTracking = decision.CombatTracking;
        bool settled = decision.Settled;

        // ---- 3b. Resolve exclusive control mode & final camera BEFORE policy projection (F4, F5, F9) ----
        Vector3 preTurnView = Aim.ViewAngles;
        Vector3? finalViewOverride = null;

        if (combatTracking)
        {
            _combatLosClear = losClear;
            if (loco.LiveGaze && enemy is { IsFreed: false, DeadState: DeadFlag.No } && ScenarioDestinationProvider is null)
            {
                if (LastControlMode != NeuralControlMode.CombatTracking)
                    _combatYawRate = _combatPitchRate = 0f;
                MovementInput dummy = default;
                Aim.ViewAngles = AdvanceLiveCombatView(preTurnView, dt, now, enemy, updateFireButtons: false, ref dummy);
                _combatAimTarget = Aim.ViewAngles;
            }
            else
            {
                // Scenario / non-LiveGaze path: preserve exact single-step expert BotAim turn.
                Aim.TurnTowardDesired(intent.RequiredAimAngles, Skill, hasEnemy: true);
                if (loco.GazeOn)
                    Aim.ViewAngles.X = CombatPitch(bot, enemy, Aim.ViewAngles.X);
            }
            finalViewOverride = Aim.ViewAngles;
            intent.WeaponMovementAllowed = false;
            LastControlMode = settled ? NeuralControlMode.SettledHold : NeuralControlMode.CombatTracking;
        }
        else if (settled)
        {
            _combatTrackedEnemy = null;
            _combatLosClear = false;
            // Settled hold: hold current view steady, deny movement weapons.
            finalViewOverride = Aim.ViewAngles;
            intent.WeaponMovementAllowed = false;
            LastControlMode = NeuralControlMode.SettledHold;
        }
        else
        {
            _combatTrackedEnemy = null;
            _combatLosClear = false;
            LastControlMode = NeuralControlMode.FreeTraversal;
        }

        // ---- 4. run the policy (ToMoveValues projects into finalViewOverride when expert/guard owns view) ----
        // Live matches use the 5-grade Movement profile (Basic .. Speedrunner); training/scenario/bench harnesses
        // (including Stage 10/15 with bot_neural_ctf_live_role=1) leave LiveMovementTuning null so Wave 14-25
        // training and eval contracts stay 100% bit-exact.
        loco.LiveMovementTuning = !IsTrainingOrBench
            ? Difficulty.MovementTuning
            : null;
        MovementInput input = loco.Think(bot, intent, svc.Field, svc.Features,
            preTurnView, now, thinkDt, Nav.MaxSpeed, traceFan: Cvars.Bool("bot_neural_tracefan"),
            finalViewOverride: finalViewOverride, tickDt: dt,
            isCombatTracking: combatTracking, isSettledHold: settled, recenterActive: _settleRecenterActive,
            jumpHeld: jumpHeld);

        if (_liveLegChangeCountdown > 0)
            _liveLegChangeCountdown--;

        // Adopt final view (identical to Aim.ViewAngles when expert/guard owned the camera; neural view otherwise).
        MovementShot(loco, intent, now, dt, ref input);
        Aim.ViewAngles = input.ViewAngles;

        // ---- 5. policy movement-weapon request (only in FreeTraversal when permitted) ----
        if (!combatTracking && !settled)
            ApplyMovementWeaponRequest(bot, in intent, loco, in input, now);

        // ---- 6. deterministic combat fire gate against the FINAL view ----
        bool wantAttack = false, wantAttack2 = false;
        if (enemy is { IsFreed: false, DeadState: DeadFlag.No } liveEnemy && ShouldAttack(bot, liveEnemy))
        {
            if (!(loco.LiveGaze && combatTracking && ScenarioDestinationProvider is null))
                Aim.ArmFireTimer(fireDir, bot.Origin, Skill, now, maxDev);
            ReadWeaponSlotTiming(bot, now, out _, out bool combatSwitchPending);

            // Suppress firing while dropping an outgoing weapon during a combat handoff (Wave 7 F6 / C4).
            if (!combatSwitchPending)
            {
                wantAttack = losClear && Aim.ShouldFire(now);

                if (wantAttack && ChosenWeapon is { } w)
                {
                    _botAimState.Random01 = (float)_rng.NextDouble();
                    _botAimState.Actor = bot;
                    if (w.BotWantsSecondary((liveEnemy.Origin - bot.Origin).Length(), Skill, ref _botAimState))
                    {
                        wantAttack = false;
                        wantAttack2 = true;
                    }
                }
                if (ChosenWeapon is { } dw
                    && dw.BotWantsDetonate(bot, new WeaponSlot(0), Skill, Players(), ShouldAttackDelegate))
                {
                    wantAttack = false;
                    wantAttack2 = true;
                }
                if (ChosenWeapon is { } fw && fw.BotForbidsFire((liveEnemy.Origin - bot.Origin).Length(), Skill))
                {
                    wantAttack = false;
                    wantAttack2 = false;
                }
            }
        }

        // ---- 7. movement-weapon fire gate on ACTUAL equipped slot & readiness (Wave 7 F6) ----
        if (!combatTracking && !settled && CanFireMovementWeapon(bot, in intent, now, thinkDt,
                input.ButtonAttack2 && !input.ButtonAttack1 && loco.WeaponGrade >= BotMovementGrade.Pro))
        {
            wantAttack |= input.ButtonAttack1;
            wantAttack2 |= input.ButtonAttack2;
        }

        // ---- 8. global fire prohibitions at FINAL command arbitration AFTER any movement-weapon OR (F6) ----
        if (Cvars.Bool("bot_nofire") || Cvars.Bool("_independent_players"))
        {
            wantAttack = false;
            wantAttack2 = false;
        }

        // ---- 9. settled hold posture enforcement (Wave 7 F9) & guarded ring recenter (Wave 9) ----
        Vector3 finalMove = input.MoveValues;
        bool finalJump;
        bool finalCrouch;

        if (settled)
        {
            SettleGuardEngagedThinks++;
            NeuralAction raw = loco.RawRequestedAction;
            if (raw.MoveForward != 0f || raw.MoveRight != 0f || raw.Jump
                || (!combatTracking && (MathF.Abs(raw.YawDelta) > 0.1f || MathF.Abs(raw.PitchDelta) > 0.1f))
                || raw.Attack1 || raw.Attack2 || raw.WeaponSelect >= 0)
            {
                SettleGuardInterventions++;
            }

            finalMove = Vector3.Zero;
            _jumpTime = float.NegativeInfinity;
            finalJump = false;
            finalCrouch = bot.IsDucked && WouldStandHitCeiling(bot);
        }
        else if (!combatTracking
                 && TryComputeGuardedRecenterMove(bot, in intent, svc.Field, svc.Features, Aim.ViewAngles.Y, now, out Vector3 recenterMove))
        {
            loco.MarkRecenterOverride();
            SettleGuardEngagedThinks++;
            SettleGuardInterventions++;
            finalMove = recenterMove;
            _jumpTime = float.NegativeInfinity;
            finalJump = false;
            finalCrouch = bot.IsDucked && WouldStandHitCeiling(bot);
            wantAttack = false;
            wantAttack2 = false;
        }
        else if (loco.LastEarlyBrakeActive)
        {
            SettleGuardEarlyBrakes++;
            _jumpTime = float.NegativeInfinity;
            finalJump = false;
            finalCrouch = input.ButtonCrouch;
        }
        else if (loco.CancelFinalJump)
        {
            _jumpTime = float.NegativeInfinity;
            finalJump = false;
            finalCrouch = input.ButtonCrouch;
        }
        else if (loco.LiveMovementTuning.HasValue)
        {
            finalJump = input.ButtonJump;
            if (input.ButtonJump)
                _jumpTime = now;
            else
                _jumpTime = float.NegativeInfinity;
            finalCrouch = input.ButtonCrouch;
        }
        else
        {
            finalJump = input.ButtonJump || jumpHeld;
            if (input.ButtonJump)
                _jumpTime = now;
            finalCrouch = input.ButtonCrouch;
        }

        if (wantAttack || wantAttack2)
        {
            _lastAttackTime = now;
            LastFiredWeapon = ActualEquippedWeapon(bot) ?? ChosenWeapon;
        }

        return Emit(bot, finalMove, finalJump, finalCrouch, wantAttack, wantAttack2, dt);
    }

    /// <summary>
    /// TRAINING / SCENARIO ONLY (Stages 9–12, Finding #2): run enemy selection, combat weapon preemption,
    /// <see cref="BuildLiveNeuralDecision"/>, and freeze ONE authoritative decision BEFORE the observation is
    /// written for the upcoming policy step. The subsequent <see cref="ThinkProduce"/> consumes this exact
    /// frozen decision once so observation offset 41 (<c>AimRequired</c>) and offset 26 (<c>WeaponPermit</c>)
    /// have 0 nonterminal mismatches against the control mode executed.
    /// </summary>
    internal MoveIntent PrepareScenarioDecision(float now)
    {
        Player bot = Bot;
        NeuralBotService svc = Neural
            ?? throw new InvalidOperationException("PrepareScenarioDecision requires an active NeuralBotService");

        svc.RefreshFeatures(now);

        if (bot.ViewAngles != Vector3.Zero)
            Aim.ViewAngles = bot.ViewAngles;

        Aim.AggresSkill = bot.BotAggresSkill;
        Aim.AimSkill = bot.BotAimSkill;
        Aim.OffsetSkill = bot.BotOffsetSkill;
        Aim.MouseSkill = bot.BotMouseSkill;
        Aim.ThinkSkill = bot.BotThinkSkill;
        Nav.MoveSkill = bot.BotMoveSkill;

        // Run authoritative enemy detection & combat weapon preemption ONCE prior to observation build.
        ChooseEnemy(now);

        bool combatWeaponClaim = false;
        if (bot.Enemy is { IsFreed: false } combatTarget && ShouldAttack(bot, combatTarget))
        {
            combatWeaponClaim = ExpertAimOwnershipEnabled || HasClearCombatLine(combatTarget);
            if (combatWeaponClaim && _neuralWeaponCommitUntil > now)
            {
                _neuralWeaponCommitUntil = 0f;
                _chooseWeaponTime = 0f;
            }
        }

        if (now >= _chooseWeaponTime && (combatWeaponClaim || now >= _neuralWeaponCommitUntil))
        {
            _chooseWeaponTime = now + EffectiveChooseWeaponInterval();
            ChooseWeapon(bot.Enemy);
        }

        bool jumpHeld = !bot.IsDead && now < _jumpTime + 0.2f;
        FrozenScenarioDecision decision = BuildLiveNeuralDecision(bot, svc, now, jumpHeld);
        if (decision.CombatTracking || decision.Settled)
            decision.Intent.WeaponMovementAllowed = false;

        _frozenScenarioDecision = decision;
        _hasFrozenScenarioDecision = true;
        return decision.Intent;
    }

    private FrozenScenarioDecision BuildLiveNeuralDecision(Player bot, NeuralBotService svc, float now, bool jumpHeld)
    {
        // ---- 2. where combat wants the crosshair, and may it shoot ----
        ReadWeaponSlotTiming(bot, now, out bool fireReady, out bool switchPending);
        bool directedStop = DirectedGoalProvider is not null;
        bool navStop = directedStop || Nav.StopMovingTimeout > now;
        var intent = new MoveIntent
        {
            WeaponMovementAllowed = true,
            HullMins = Nav.Mins,
            HullMaxs = Nav.Maxs,
            EffectiveJumpHeld = jumpHeld,
            WeaponFireReady = fireReady,
            WeaponSwitchPending = switchPending,
            GoalVelocity = Nav.GoalEntity is { IsFreed: false } ge ? ge.Velocity : Vector3.Zero,
            StopAtGoal = navStop,
            ArrivalMode = directedStop ? ArrivalSemantic.Hold
                : (Nav.StopMovingTimeout > now ? ArrivalSemantic.Stop : ArrivalSemantic.PassThrough),
            WeaponCommitActive = now < _neuralWeaponCommitUntil,
        };

        Entity? enemy = bot.Enemy is { IsFreed: false } eCandidate && ShouldAttack(bot, eCandidate)
            ? eCandidate : null;
        bool expertAimOwnership = ExpertAimOwnershipEnabled;
        Aim.UpdateShotVectors(bot.Origin);
        if (now >= _aimTime)
            _aimTime = now + AimInterval;

        Vector3 fireDir = Vector3.Zero;
        float maxDev = 0f;
        bool losClear = false;
        bool combatTracking = false;

        if (enemy is not null)
        {
            if (IsTrainingOrBench && !BotDifficultyProfile.HasExplicitWeaponOverride)
            {
                Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
                    ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
                    : enemy.Origin + enemy.ViewOfs;
                float shotSpeed = CurrentShotSpeed();
                Vector3 lead = Aim.ShotLead(enemyCenter, enemy.Velocity, shotSpeed);
                fireDir = lead - Aim.ShotOrigin;
                bool lobbed = shotSpeed > 0f && CurrentWeaponIsLobbed();
                if (lobbed)
                    fireDir = Aim.BallisticArc(lead, shotSpeed, ProjectileGravity(), CurrentWeaponLaunchUpSpeed());
                maxDev = Aim.MaxFireDeviation(lead, Skill, ChosenWeapon?.BotAimAccurate() ?? true);
                intent.RequiredAimAngles = Aim.ComputeDesiredAngles(fireDir, Skill, now, hasEnemy: true);
                intent.AimRequired = true;
                losClear = lobbed || LineOfFireClear(enemyCenter, enemy);
            }
            else
            {
                BotWeaponTuning wt = Difficulty.WeaponTuning;
                ComputeLiveCombatFireSolution(bot, enemy, in wt, out fireDir, out maxDev, out bool lobbed, out Vector3 aimPoint);
                intent.RequiredAimAngles = Aim.ComputeDesiredAngles(fireDir, EffectiveWeaponSkill(), now, hasEnemy: true);
                intent.AimRequired = true;
                losClear = lobbed || LineOfFireClear(aimPoint, enemy);
            }
            intent.AimWeight = losClear ? 1f : 0.35f;

            if (expertAimOwnership)
            {
                combatTracking = true;
                intent.WeaponMovementAllowed = false;
                _neuralWeaponCommitUntil = 0f;
                intent.WeaponCommitActive = false;
            }
            else
            {
                intent.WeaponMovementAllowed = !losClear;
                if (losClear)
                {
                    _neuralWeaponCommitUntil = 0f;
                    intent.WeaponCommitActive = false;
                }
            }
        }
        else
        {
            intent.AimRequired = false;
            intent.AimWeight = 0f;
            intent.WeaponMovementAllowed = DirectedGoalProvider is null
                || Cvars.Bool("bot_directed_weapon_movement");
            if (DirectedGoalProvider is null && ScenarioDestinationProvider is null)
                IdleReload(bot, now);
        }

        if ((Vitality(bot) <= WeaponMovementMinHealth && MovementWeaponGrade < BotMovementGrade.Pro)
            || (ScenarioDestinationProvider is null && Difficulty.Movement <= BotMovementGrade.Casual))
            intent.WeaponMovementAllowed = false;

        // ---- 3. the destination (live tactician, expert route plan, or scenario provider) ----
        if (ScenarioDestinationProvider is not null)
        {
            bool savedAimRequired = intent.AimRequired;
            Vector3 savedRequiredAim = intent.RequiredAimAngles;
            float savedAimWeight = intent.AimWeight;
            bool savedCombatWeaponDeny = combatTracking || (enemy is not null && losClear)
                || Vitality(bot) <= WeaponMovementMinHealth;

            intent = ScenarioDestinationProvider(intent);

            // Preserve live expert combat aim and combat weapon denials over scenario defaults.
            if (savedAimRequired)
            {
                intent.AimRequired = true;
                intent.RequiredAimAngles = savedRequiredAim;
                intent.AimWeight = savedAimWeight;
            }
            if (savedCombatWeaponDeny)
                intent.WeaponMovementAllowed = false;
        }
        else if (NeuralPlan is { HasCurrent: true } plan)
        {
            RouteLeg curLeg = plan.Current;
            intent.GoalPos = curLeg.GoalPos;
            intent.OriginalGoalPos = curLeg.GoalPos;
            intent.HasOriginalGoalPos = true;
            intent.GoalEntity = curLeg.GoalEntity;
            intent.ArrivalMode = curLeg.Arrival;
            intent.StopAtGoal = curLeg.Arrival != ArrivalSemantic.PassThrough;

            NavDistanceField? route;
            bool routeReadyForGoal;
            float routeBuiltTime = 0f;
            if (plan.CurrentField is { } prebuiltField
                && prebuiltField.AllowsBlasterClimb == CanRouteBlasterClimb)
            {
                route = prebuiltField;
                routeReadyForGoal = true;
            }
            else if (svc.Field is { } fieldForPlan)
            {
                route = RouteFor(fieldForPlan, curLeg.GoalPos, now, out routeReadyForGoal, out routeBuiltTime);
            }
            else
            {
                route = null;
                routeReadyForGoal = false;
            }
            NavDistanceField? nextRoute = plan.LookaheadNextField;
            if (nextRoute is { AllowsBlasterClimb: true } && !CanRouteBlasterClimb) nextRoute = null;
            intent.Route = route;
            intent.NextRoute = nextRoute;
            intent.RouteAgeSeconds = route is not null ? MathF.Max(0f, now - routeBuiltTime) : 0f;

            if (intent.StopAtGoal)
            {
                Vector3 toGoal = curLeg.GoalPos - bot.Origin;
                float dGoal = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
                float dzGoal = MathF.Abs(toGoal.Z);
                float hSpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
                bool validLocalLos = TrainingEnv.HasLocalStopLos(bot.Origin, curLeg.GoalPos, svc.Field);
                intent.WeaponMovementAllowed = false;
                intent.Urgency = ComputeStopLocalUrgency(dGoal, dzGoal, validLocalLos, ResolveUrgency(enemy),
                    bot.OnGround, hSpeed);
                intent.ArrivalMode = (dGoal <= SettleInnerRadius && dzGoal <= SettleMaxVerticalDelta && validLocalLos)
                    ? ArrivalSemantic.Hold
                    : ArrivalSemantic.Stop;
            }
            else
            {
                intent.Urgency = ResolveUrgency(enemy);
            }

            PopulateLiveCorridor(bot.Origin, !bot.OnGround, curLeg.GoalPos, route, nextRoute, svc.Field, svc.Features, ref intent);
            ApplyLiveStagnantDetour(bot, svc.Field, routeReadyForGoal ? route : null, svc.Features,
                curLeg.GoalPos, plan, plan.Cursor, ref intent);
            intent.RecentLegChange = _liveLegChangeCountdown / 8f;
            intent.CarryingFlag = GameType is Ctf liveCtfPlan && liveCtfPlan.CarriedBy(bot) is not null;
            intent.SwimExitDir = NavDistanceField.ComputeSwimExitDirection(bot, svc.Field, route, svc.Features);
        }
        else
        {
            bool hasGoal = Nav.HasGoal || directedStop;
            Vector3 goal = Nav.FinalGoal ?? (directedStop ? _directedGoal : bot.Origin);
            intent.GoalPos = goal;
            intent.OriginalGoalPos = goal;
            intent.HasOriginalGoalPos = true;
            intent.GoalEntity = Nav.GoalEntity;
            bool routeReadyForGoal = false;
            float routeBuiltTime = 0f;
            NavDistanceField? route = hasGoal && svc.Field is { } fieldForRoute
                ? RouteFor(fieldForRoute, goal, now, out routeReadyForGoal, out routeBuiltTime)
                : null;
            intent.Route = route;
            intent.RouteAgeSeconds = route is not null ? MathF.Max(0f, now - routeBuiltTime) : 0f;

            if (!hasGoal)
            {
                // Wave 7 §5 fix: goalless bots must hold calm with Urgency=0 and movement weapons off,
                // never firing rockets or bouncing in place at urgency 0.45.
                intent.Urgency = 0f;
                intent.StopAtGoal = true;
                intent.ArrivalMode = ArrivalSemantic.Hold;
                intent.WeaponMovementAllowed = false;
            }
            else if (intent.StopAtGoal)
            {
                Vector3 toGoal = goal - bot.Origin;
                float dGoal = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
                float dzGoal = MathF.Abs(toGoal.Z);
                float hSpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
                bool validLocalLos = TrainingEnv.HasLocalStopLos(bot.Origin, goal, svc.Field);
                bool allowDirectedWeap = directedStop && Cvars.Bool("bot_directed_weapon_movement")
                    && !(dGoal <= 256f && dzGoal <= SettleMaxVerticalDelta && validLocalLos);
                if (!allowDirectedWeap)
                    intent.WeaponMovementAllowed = false;

                float farUrg = directedStop
                    ? Math.Clamp(dGoal / 256f, 0.45f, 0.85f)
                    : ResolveUrgency(enemy);
                intent.Urgency = ComputeStopLocalUrgency(dGoal, dzGoal, validLocalLos, farUrg, bot.OnGround, hSpeed);
                intent.ArrivalMode = (dGoal <= SettleInnerRadius && dzGoal <= SettleMaxVerticalDelta && validLocalLos)
                    ? ArrivalSemantic.Hold
                    : ArrivalSemantic.Stop;
            }
            else
            {
                intent.Urgency = ResolveUrgency(enemy);
            }

            PopulateLiveCorridor(bot.Origin, !bot.OnGround, goal, route, nextRoute: null, svc.Field, svc.Features, ref intent);
            if (hasGoal)
                ApplyLiveStagnantDetour(bot, svc.Field, routeReadyForGoal ? route : null, svc.Features,
                    goal, plan: null, planCursor: -1, ref intent);
            else
            {
                _liveStagnantDetour.ClearActive();
                _liveStagnantDetour.PopulateContext(bot.Origin, intent.CorridorA, svc.Field, ref intent);
            }
            intent.RecentLegChange = _liveLegChangeCountdown / 8f;
            intent.CarryingFlag = GameType is Ctf liveCtfNav && liveCtfNav.CarriedBy(bot) is not null;
            intent.SwimExitDir = NavDistanceField.ComputeSwimExitDirection(bot, svc.Field, route, svc.Features);
        }

        // ---- 3b. live tactical danger perception (projectiles, hostile turrets, hurt/lava, projected landing hazards) ----
        Vector3 intendedDir = intent.CorridorA != Vector3.Zero ? intent.CorridorA - bot.Origin : intent.GoalPos - bot.Origin;
        InHostileTurretLos = SampleLiveDanger(bot, svc.Field, svc.Features, intendedDir, now,
            out intent.DangerDir, out intent.DangerUrgency, out intent.DangerTimeToImpact,
            out LiveDangerDetails dangerDetails, OwnerPopulation?.LiveThreats());
        intent.TurretExposed = dangerDetails.TurretExposed;
        intent.TurretSourceDir = dangerDetails.TurretSourceDir;
        intent.IncomingProjectileRelVel = dangerDetails.IncomingProjectileRelVel;
        intent.ProjectedLandingDanger = dangerDetails.ProjectedLandingDanger;
        intent.ProjectedLandingTimeToUnsafe = dangerDetails.ProjectedLandingTimeToUnsafe;

        bool settled = UpdateSettleGuard(bot, in intent, now);
        return new FrozenScenarioDecision
        {
            Intent = intent,
            Enemy = enemy,
            FireDir = fireDir,
            MaxDev = maxDev,
            LosClear = losClear,
            CombatTracking = combatTracking,
            Settled = settled,
        };
    }

    internal static bool IsInsideLocalStopZone(Vector3 origin, Vector3 goal, NavField? field)
    {
        Vector3 toGoal = goal - origin;
        float horizDistSq = toGoal.X * toGoal.X + toGoal.Y * toGoal.Y;
        float dz = MathF.Abs(toGoal.Z);
        return horizDistSq <= 384f * 384f
            && dz <= SettleMaxVerticalDelta
            && TrainingEnv.HasLocalStopLos(origin, goal, field);
    }

    private void ApplyLiveStagnantDetour(Player bot, NavField? field, NavDistanceField? route,
        MapFeatures? features, Vector3 realGoal, RoutePlan? plan, int planCursor, ref MoveIntent intent)
    {
        Vector3 preDetourCorridor = intent.CorridorA;
        if (field is null)
        {
            _liveStagnantDetour.ClearActive();
            _liveStagnantDetour.PopulateContext(bot.Origin, preDetourCorridor, field: null, ref intent);
            return;
        }

        // Track actual RoutePlan leg/cursor advancement (exact parity with TrainingEnvWave7's
        // TransitionLegPreservingRecurrentState) in addition to >96 qu goal displacement so short or
        // returning-coordinate leg transitions always reset detour state cleanly.
        bool planChanged = !ReferenceEquals(plan, _liveDetourPlan);
        bool cursorChanged = plan is not null && planCursor != _liveDetourPlanCursor;
        bool hadGoalBefore = _hasLiveDetourGoal;
        bool goalDisplaced = !hadGoalBefore || (realGoal - _liveDetourGoal).LengthSquared() > 96f * 96f;
        if (planChanged || cursorChanged || goalDisplaced)
        {
            bool samePlanLegAdvance = !planChanged && cursorChanged;
            if (samePlanLegAdvance || (hadGoalBefore && (planChanged || goalDisplaced)))
                _liveLegChangeCountdown = 8;
            _liveDetourPlan = plan;
            _liveDetourPlanCursor = plan is not null ? planCursor : -1;
            _liveDetourGoal = realGoal;
            _hasLiveDetourGoal = true;
            float initDist = route is not null ? route.DistanceAt(bot.Origin) : float.MaxValue;
            _liveStagnantDetour.Reset(bot.Origin, initDist, bot.LastTeleportTime, bot.JumpPadCount,
                resetDiagnostics: !samePlanLegAdvance);
            if (samePlanLegAdvance)
                Locomotor?.SnapGoal(realGoal);
        }

        // Avoid firing null-route recovery during async RouteFor builds: require a ready NavDistanceField.
        if (route is null)
        {
            _liveStagnantDetour.ClearActive();
            _liveStagnantDetour.PopulateContext(bot.Origin, preDetourCorridor, field, ref intent);
            return;
        }

        // Allow stagnant/backtrack detours on traversal goals AND Stop-goal Approach far from the stop post,
        // but NEVER during local Brake/Hold/Dwell or active settle guard/recenter!
        bool inLocalStopOrHold = intent.StopAtGoal
            && (intent.ArrivalMode == ArrivalSemantic.Hold
                || _settleGuardEngaged
                || _settleRecenterActive
                || IsInsideLocalStopZone(bot.Origin, realGoal, field));
        if (inLocalStopOrHold)
        {
            _liveStagnantDetour.ClearActive();
            _liveStagnantDetour.PopulateContext(bot.Origin, preDetourCorridor, field, ref intent);
            return;
        }

        if (_liveStagnantDetour.Update(bot, field, route, realGoal, enabled: true, out Vector3 detourPt,
                features, plannedCorridor: preDetourCorridor, stopAtGoal: intent.StopAtGoal,
                weaponStalled: Locomotor?.Traversal.WeaponStalled == true))
        {
            intent.GoalPos = detourPt;
            NeuralStagnantDetour.ApplyToCorridorAndRibbon(
                detourPt, realGoal, field, route,
                intent.PrecomputedRibbonPoints, intent.PrecomputedRibbonHazards,
                bot.Origin, intent.PrecomputedRibbonExtra,
                out intent.CorridorA, out intent.CorridorB);
        }
        _liveStagnantDetour.PopulateContext(bot.Origin, preDetourCorridor, field, ref intent);
    }

    private void PopulateLiveCorridor(Vector3 origin, bool isAirborne, Vector3 goal, NavDistanceField? route,
        NavDistanceField? nextRoute, NavField? field, MapFeatures? features, ref MoveIntent intent)
    {
        if (route is not null)
        {
            // Always fuse corridor + route ribbon identically to TrainingEnv.RefreshCorridor so live
            // stagnant-detour mutations overwrite ribbon[0] in exact parity with training.
            route.SampleCompositeCorridorAndRibbon(
                origin, nextRoute, 320f, NeuralObservation.RouteSpacing,
                _liveRibbonPoints, _liveRibbonHazards, _liveRibbonExtra,
                out intent.CorridorA, out intent.CorridorB, out intent.PrecomputedDistanceHere,
                isAirborne: isAirborne, features: features);
            intent.PrecomputedRibbonPoints = _liveRibbonPoints;
            intent.PrecomputedRibbonHazards = _liveRibbonHazards;
            intent.PrecomputedRibbonExtra = _liveRibbonExtra;
            intent.HasPrecomputedDistanceHere = true;
        }
        else
        {
            intent.CorridorA = Nav.RouteNode(1, goal);
            intent.CorridorB = Nav.RouteNode(2, intent.CorridorA);
        }

        // Inside the unobstructed local brake region, aim CorridorA/CorridorB directly at exact GoalPos
        // so quantized navfield span centers do not pull a braking/settling bot off-center.
        if (intent.StopAtGoal)
        {
            Vector3 toGoal = goal - origin;
            float horizDist = MathF.Sqrt(toGoal.X * toGoal.X + toGoal.Y * toGoal.Y);
            float dz = MathF.Abs(toGoal.Z);
            if (horizDist <= 256f && dz <= SettleMaxVerticalDelta
                && TrainingEnv.HasLocalStopLos(origin, goal, field))
            {
                intent.CorridorA = goal;
                intent.CorridorB = goal;
            }
        }
    }

    private bool LineOfFireClear(Vector3 enemyCenter, Entity enemy)
    {
        int savedMask = Bot.DpHitContentsMask;
        Bot.DpHitContentsMask = BotAimHitContentsMask;
        TraceResult tr;
        try
        {
            tr = Api.Trace.Trace(Aim.ShotOrigin, Vector3.Zero, Vector3.Zero, enemyCenter, MoveFilter.Normal, Bot);
        }
        finally
        {
            Bot.DpHitContentsMask = savedMask;
        }
        return tr.Fraction >= 1f || ReferenceEquals(tr.Ent, enemy)
               || (tr.Ent is not null && ShouldAttack(Bot, tr.Ent));
    }

    /// <summary>
    /// Shared local Stop/Hold urgency curve used identically by live BotBrainNeural and Stage 12
    /// ArrivalHold training across Approach, Brake, and Dwell recovery (Astra F1 / Wave 9 ring-urgency lift).
    /// When grounded with valid LOS, <c>|dz| &lt;= 48</c>, stalled (<c>vXY &lt; 12</c>) in <c>(32, 160]</c> qu,
    /// lifts urgency to <c>1.0f</c> so ring-parked bots unambiguously move inward.
    /// </summary>
    public static float ComputeStopLocalUrgency(float horizDist, float dz, bool validLocalLos, float farUrgency,
        bool onGround = false, float horizSpeed = float.PositiveInfinity)
    {
        if (!validLocalLos || dz > SettleMaxVerticalDelta)
            return farUrgency;
        if (horizDist <= SettleInnerRadius)
            return 0f;
        if (onGround && horizDist <= RingRecenterMaxRadius && horizSpeed < SettleSpeedThreshold)
            return 1f;
        if (horizDist <= 256f)
            return Math.Clamp(horizDist / 192f, 0.35f, 0.75f);
        return farUrgency;
    }

    private float ResolveUrgency(Entity? enemy)
    {
        if (GameType is Ctf ctf && ctf.CarriedBy(Bot) is not null) return 1f;
        if (Nav.GoalEntity is Player) return 1f;
        if (Nav.FinalGoal is Vector3 fg && Vector3.DistanceSquared(Bot.Origin, fg) > 256f * 256f)
            return enemy is not null ? 0.90f : 0.85f;
        if (enemy is not null) return 0.75f;
        if (Nav.RouteLength > 6) return 0.75f;
        return 0.65f;
    }
}
