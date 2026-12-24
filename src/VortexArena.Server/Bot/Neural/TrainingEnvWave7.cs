using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Wave 7 real-map objective stages (S9 CombatTraversal, S10 RealCtf, S11 WaypointCircuits, S12 ArrivalHold),
/// persistent multi-leg <c>SnapGoal</c> transitions, calibrated smoothness/dwell reward shaping, and rich
/// evaluation telemetry. Kept in a partial file alongside <see cref="TrainingEnv"/> so Stages 1–8 stay
/// fast, readable, and regression-free.
/// </summary>
public sealed partial class TrainingEnv
{
    /// <summary>Phase of a Stage 12 <see cref="CourseGenerator.Stage.ArrivalHold"/> episode.</summary>
    public enum HoldPhase
    {
        Approach = 0,
        Brake = 1,
        Dwell = 2,
        Release = 3,
    }

    /// <summary>Sub-scenario of a Stage 9 <see cref="CourseGenerator.Stage.CombatTraversal"/> episode.</summary>
    internal enum CombatScenarioKind
    {
        Stationary = 0,
        Crossing = 1,
        ChaseRetreat = 2,
        Occlusion = 3,
        ReturnFire = 4,
        WeaponHandoff = 5,
    }

    /// <summary>Read-only telemetry snapshot reported by <c>--bench</c> and deterministic tests.</summary>
    public readonly record struct TelemetrySnapshot(
        long DwellTakeoffs,
        double DwellSeconds,
        float DwellSpeedP95,
        float AngularJerkP95,
        double MoveReversalsPerSec,
        long GuardInterventions,
        long DwellCompletions,
        long CombatShotsFired,
        long CombatHits,
        double CombatDamageDealt,
        long CtfPickups,
        long CtfCaptures,
        long CircuitCheckpoints,
        long CircuitCompletions,
        float CheckpointSpeedRetention,
        double TotalSimSeconds);

    private sealed class CombatTarget
    {
        public Player Player = null!;
        public BotBrain Brain = null!;
        public Agent AssignedLearner = null!;
        public CombatScenarioKind Kind;
        public Vector3 Anchor;
        public Vector3 LateralAxis;
        public Vector3 OccludedOffset;
        public float Speed;
        public float LastFireTime;
        public float PhaseStartTime;
        public bool Revealed;
    }

    private sealed partial class Agent
    {
        // Generic per-step tracking for swept checks, takeoffs, smoothness, and jerk telemetry.
        public Vector3 PrevOrigin;
        public bool PrevOnGround;
        public float PrevViewYaw;
        public float PrevViewPitch;
        public bool HasPrevViewSample;
        public float PrevYawRate;
        public float PrevPitchRate;
        public float PrevYawAccel;
        public float PrevPitchAccel;
        public float PrevNeuralYawAccel;
        public float PrevNeuralPitchAccel;
        public bool HasPrevNeuralAccel;
        public bool PrevCrouch;
        public bool HasPrevCrouch;
        public int LastReversalStep = -100;
        public long GuardInterventionsAtStart;

        // Shared arrival semantic for BuildWave7ScenarioIntent.
        public ArrivalSemantic ArrivalMode;

        // S9 CombatTraversal.
        public CombatScenarioKind CombatKind;

        // S10 RealCtf.
        public int CtfTeam;
        public int CtfEnemyTeam;
        public FlagState? CtfHomeFlag;
        public FlagState? CtfEnemyFlag;
        public NavDistanceField? CtfEnemyField;
        public NavDistanceField? CtfHomeField;
        public bool CtfPickedUp;
        public int CtfStartTeamCaps;

        // S11 WaypointCircuits.
        public RoutePlan? Plan;
        public readonly float[] RecentSpeedRing = new float[4];
        public int RecentSpeedCount;
        public int RecentSpeedCursor;
        public float PendingCkptPreSpeed;
        public int PendingCkptPostRemaining;
        public float PendingCkptPostSum;
        public int PendingCkptPostCount;

        // S12 ArrivalHold.
        public HoldPhase Phase;
        public float ApproachUrgency = 0.85f;
        public Vector3 StopTarget;
        public NavDistanceField? StopDistance;
        public Vector3 ReleaseTarget;
        public NavDistanceField? ReleaseDistance;
        public float DwellDuration = 3f;
        public float DwellGraceRemaining;
        public float DwellAccumulated;
        public bool DwellCompleted;
        public int DisplacementStep = -1;
        public bool DisplacementApplied;
    }

    // ---- Wave 7 telemetry accumulators ----
    private double _totalSimSeconds;
    private long _dwellTakeoffs;
    private double _dwellSeconds;
    private readonly List<float> _dwellSpeedSamples = new(1024);
    private readonly List<float> _angularJerkSamples = new(2048);
    private long _moveReversals;
    private long _guardInterventions;
    private long _dwellCompletions;

    private long _combatShotsFired;
    private long _combatHits;
    private double _combatDamageDealt;
    private bool _combatTelemetryAttached;

    private long _ctfPickups;
    private long _ctfCaptures;

    private long _circuitCheckpoints;
    private long _circuitCompletions;
    private double _ckptSpeedRetentionSum;
    private long _ckptSpeedRetentionCount;

    private readonly List<CombatTarget> _combatTargets = new();

    private const int MaxTelemetrySamples = 8192;
    private const float HoldBrakeDecel = 650f;
    private const float ReferenceDecisionDt = 4f / 64f;

    // Astra S11 verified stormkeep BSP item coordinates (Vortex -> Mega Health -> Devastator -> Mega Armor -> Vortex).
    private static readonly Vector3[] StormkeepCircuitPoints =
    {
        new(32f, -32f, -24f),
        new(1696f, -256f, -32f),
        new(576f, 1408f, 168f),
        new(-910f, -160f, 72f),
        new(32f, -32f, -24f),
    };

    /// <summary>Reset cumulative smoothness and objective telemetry counters (e.g. after benchmark warm-up).</summary>
    public void ClearTelemetry()
    {
        _totalSimSeconds = 0;
        _dwellTakeoffs = 0;
        _dwellSeconds = 0;
        _dwellSpeedSamples.Clear();
        _angularJerkSamples.Clear();
        _moveReversals = 0;
        _guardInterventions = 0;
        _dwellCompletions = 0;
        _combatShotsFired = 0;
        _combatHits = 0;
        _combatDamageDealt = 0;
        _ctfPickups = 0;
        _ctfCaptures = 0;
        _circuitCheckpoints = 0;
        _circuitCompletions = 0;
        _ckptSpeedRetentionSum = 0;
        _ckptSpeedRetentionCount = 0;
        for (int i = 0; i < _agents.Count; i++)
            _agents[i].GuardInterventionsAtStart = _agents[i].Brain.SettleGuardInterventions;
    }

    /// <summary>Snapshot cumulative smoothness, combat, CTF, and circuit telemetry.</summary>
    public TelemetrySnapshot GetTelemetry()
    {
        long liveGuardDelta = 0;
        for (int i = 0; i < _agents.Count; i++)
            liveGuardDelta += Math.Max(0, _agents[i].Brain.SettleGuardInterventions - _agents[i].GuardInterventionsAtStart);

        return new TelemetrySnapshot(
            DwellTakeoffs: _dwellTakeoffs,
            DwellSeconds: _dwellSeconds,
            DwellSpeedP95: Percentile(_dwellSpeedSamples, 0.95f),
            AngularJerkP95: Percentile(_angularJerkSamples, 0.95f),
            MoveReversalsPerSec: _totalSimSeconds > 1e-6 ? _moveReversals / _totalSimSeconds : 0.0,
            GuardInterventions: _guardInterventions + liveGuardDelta,
            DwellCompletions: _dwellCompletions,
            CombatShotsFired: _combatShotsFired,
            CombatHits: _combatHits,
            CombatDamageDealt: _combatDamageDealt,
            CtfPickups: _ctfPickups,
            CtfCaptures: _ctfCaptures,
            CircuitCheckpoints: _circuitCheckpoints,
            CircuitCompletions: _circuitCompletions,
            CheckpointSpeedRetention: _ckptSpeedRetentionCount > 0
                ? (float)(_ckptSpeedRetentionSum / _ckptSpeedRetentionCount)
                : 0f,
            TotalSimSeconds: _totalSimSeconds);
    }

    /// <summary>Current circuit checkpoint cursor for agent <paramref name="index"/> (for tests).</summary>
    public int AgentCircuitCursor(int index) => _agents[index].Plan?.Cursor ?? 0;

    /// <summary>Current Stage 12 hold phase for agent <paramref name="index"/> (for tests).</summary>
    public HoldPhase AgentHoldPhase(int index) => _agents[index].Phase;

    /// <summary>Whether agent <paramref name="index"/> has picked up the enemy flag in S10 (for tests).</summary>
    public bool AgentCtfPickedUp(int index) => _agents[index].CtfPickedUp;

    /// <summary>Total combat shots accepted by WeaponFiring across learners (for tests).</summary>
    internal long CombatShotsFired => _combatShotsFired;

    /// <summary>Total combat hits registered across learners (for tests).</summary>
    internal long CombatHits => _combatHits;

    // =============================================================================================
    // Combat accuracy event telemetry (S9 / S10)
    // =============================================================================================

    private void AttachCombatTelemetry()
    {
        if (_combatTelemetryAttached) return;
        WeaponAccuracyEvents.Added += OnWeaponAccuracyAdded;
        _combatTelemetryAttached = true;
    }

    private void DetachCombatTelemetry()
    {
        for (int i = 0; i < _agents.Count; i++)
            if (_agents[i].Player is not null)
                _agents[i].Player.HitPlotShot = null;
        if (!_combatTelemetryAttached) return;
        WeaponAccuracyEvents.Added -= OnWeaponAccuracyAdded;
        _combatTelemetryAttached = false;
    }

    private void WireLearnerShotHook(Player p)
    {
        if (_cfg.Stage is CourseGenerator.Stage.CombatTraversal or CourseGenerator.Stage.RealCtf)
            p.HitPlotShot = OnLearnerShotFired;
        else
            p.HitPlotShot = null;
    }

    private void OnLearnerShotFired(Player shooter, Weapon? weapon)
    {
        _combatShotsFired++;
    }

    private void OnWeaponAccuracyAdded(Entity attacker, Weapon weapon, float fired, float hit, float real)
    {
        bool isLearner = false;
        for (int i = 0; i < _agents.Count; i++)
        {
            if (ReferenceEquals(_agents[i].Player, attacker))
            {
                isLearner = true;
                break;
            }
        }
        if (!isLearner) return;

        // Accepted shots across ALL weapons (hitscan, projectile, lobbed) are counted via Player.HitPlotShot
        // in WeaponFiring.SetupShot; WeaponAccuracyEvents supplies real hit and damage-dealt tallies.
        if (hit > 0f) _combatHits++;
        if (real > 0f) _combatDamageDealt += real;
    }

    // =============================================================================================
    // Loadout & objective setup per stage (S9–S12)
    // =============================================================================================

    private void GrantAgentLoadout(Agent a)
    {
        Player p = a.Player;
        WireLearnerShotHook(p);
        if (_cfg.Stage is CourseGenerator.Stage.CombatTraversal or CourseGenerator.Stage.RealCtf)
        {
            // Give both combat weapons (hitscan + projectile + lobbed) and movement weapons so expert
            // ChooseWeapon exercises real close/mid/far combat and handoffs.
            string[] loadout = { "blaster", "machinegun", "vortex", "devastator", "mortar", "crylink" };
            for (int i = 0; i < loadout.Length; i++)
            {
                if (Weapons.ByName(loadout[i]) is not { } w) continue;
                p.OwnedWeaponSet.Add(w);
                if (w.AmmoType != ResourceType.None)
                    p.SetResource(w.AmmoType, 200f);
            }
            if (Weapons.ByName("machinegun") is { } mg)
                Inventory.SwitchWeapon(p, mg);
            else if (NeuralObservation.MovementWeaponAt(0) is { } b)
                Inventory.SwitchWeapon(p, b);
            p.Health = 100f;
            p.SetResource(ResourceType.Armor, 50f);
            return;
        }

        if (a.WeaponPermit)
            GrantMovementWeapons(p);
    }

    private void ResetWave7AgentTracking(Agent a)
    {
        // Flush any accumulated guard interventions before resetting the baseline counter.
        if (a.Brain is not null)
        {
            long delta = Math.Max(0, a.Brain.SettleGuardInterventions - a.GuardInterventionsAtStart);
            _guardInterventions += delta;
            a.GuardInterventionsAtStart = a.Brain.SettleGuardInterventions;
        }

        a.HasPrevViewSample = false;
        a.PrevYawRate = 0f;
        a.PrevPitchRate = 0f;
        a.PrevYawAccel = 0f;
        a.PrevPitchAccel = 0f;
        a.PrevNeuralYawAccel = 0f;
        a.PrevNeuralPitchAccel = 0f;
        a.HasPrevNeuralAccel = false;
        a.HasPrevCrouch = false;
        a.LastReversalStep = -100;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.Plan = null;
        a.RecentSpeedCount = 0;
        a.RecentSpeedCursor = 0;
        a.PendingCkptPreSpeed = 0f;
        a.PendingCkptPostRemaining = 0;
        a.PendingCkptPostSum = 0f;
        a.PendingCkptPostCount = 0;
        a.CtfPickedUp = false;
        a.Phase = HoldPhase.Approach;
        a.DwellCompleted = false;
        a.DwellAccumulated = 0f;
        a.DwellGraceRemaining = 0.35f;
        a.DisplacementApplied = false;
        a.DisplacementStep = -1;
    }

    private void AssignWave7ObjectiveParams(Agent a, bool useSharedEpisodeRoute)
    {
        ResetWave7AgentTracking(a);

        a.Step = 0;
        a.Done = false;
        a.Arrived = false;
        a.ArrivalTime = 0f;
        a.Outcome = 0;
        a.BestPotential = float.MaxValue;
        a.BestStep = 0;
        a.UnreachStreak = 0;
        a.UnreachLongest = 0;
        a.UnreachRecovered = 0;
        a.UnreachColSpans = -1;
        a.UnreachColAny = false;
        a.UnreachNbrAny = false;
        a.RouteFlips = 0;
        a.RouteSamples = 0;
        a.PrevRouteDir = Vector3.Zero;
        a.HasPrevAction = false;
        a.PrevYawDelta = 0f;
        a.PrevPitchDelta = 0f;
        a.PrevMoveForward = 0f;
        a.PrevMoveRight = 0f;
        a.AimConstraint = false;
        a.AimTarget = Vector3.Zero;
        a.AimWeight = 0f;
        a.GoalVelocity = Vector3.Zero;
        a.DangerStartStep = -1;
        a.DangerDuration = 0;
        a.DangerDir = Vector3.Zero;
        a.DangerUrgency = 0f;
        a.StopAtGoal = false;
        a.ArrivalMode = ArrivalSemantic.PassThrough;

        switch (_cfg.Stage)
        {
            case CourseGenerator.Stage.CombatTraversal:
                SetupStage9CombatAgent(a, useSharedEpisodeRoute);
                break;
            case CourseGenerator.Stage.RealCtf:
                SetupStage10CtfAgent(a);
                break;
            case CourseGenerator.Stage.WaypointCircuits:
                SetupStage11CircuitAgent(a, useSharedEpisodeRoute);
                break;
            case CourseGenerator.Stage.ArrivalHold:
                SetupStage12ArrivalHoldAgent(a, useSharedEpisodeRoute);
                break;
        }
    }

    // ---- S9 CombatTraversal ----

    private void SetupStage9CombatAgent(Agent a, bool useSharedEpisodeRoute)
    {
        (Vector3 spawn, Vector3 target, NavDistanceField dist) = DrawAgentRoute(
            a.Index, useSharedEpisodeRoute, a.DistBuffer, a.NextBuffer);
        a.Spawn = spawn;
        a.Target = target;
        a.Distance = dist;
        a.NextDistance = null;
        if (!ReferenceEquals(dist, _distance) && !dist.IsSharedImmutable)
        {
            a.DistBuffer = dist.Buffer;
            a.NextBuffer = dist.NextBuffer;
        }

        a.WeaponPermit = true;
        a.PermitFlipStep = -1;
        a.Urgency = _evalPolicy is null ? 0.65f + (float)_rng.NextDouble() * 0.35f : 1f;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.StopAtGoal = false;

        // Weighted draw matching Astra S9 shares: 25%, 25%, 15%, 15%, 10%, 10%.
        double roll = _rng.NextDouble();
        a.CombatKind = roll < 0.25 ? CombatScenarioKind.Stationary
            : roll < 0.50 ? CombatScenarioKind.Crossing
            : roll < 0.65 ? CombatScenarioKind.ChaseRetreat
            : roll < 0.80 ? CombatScenarioKind.Occlusion
            : roll < 0.90 ? CombatScenarioKind.ReturnFire
            : CombatScenarioKind.WeaponHandoff;
    }

    // ---- S10 RealCtf ----

    private void ResetCtfFlagsClean(Ctf ctf)
    {
        foreach (FlagState flag in ctf.Flags.Values)
        {
            flag.ResetToBase();
            ctf.RespawnFlagEntity(flag);
            if (flag.Entity is not null)
                flag.Entity.Origin = flag.HomeOrigin;
        }
        foreach (Player p in _world.Clients.Players)
        {
            p.GtCaptureShielded = false;
            p.GtNextTakeTime = 0f;
        }
    }

    private void SetupStage10CtfAgent(Agent a)
    {
        if (_world.GameType is not Ctf ctf)
            throw new InvalidOperationException("Stage 10 RealCtf requires GameWorld booted with gametype 'ctf'");

        FlagState? redFlag = ctf.FlagOf(Teams.Red);
        FlagState? blueFlag = ctf.FlagOf(Teams.Blue);
        if (redFlag is null || blueFlag is null || redFlag.Entity is null || blueFlag.Entity is null)
            throw new InvalidOperationException(
                $"map '{_world.MapName}' is missing red/blue CTF flags after Boot('ctf')");

        // Alternate Red/Blue across episodes so both base directions receive balanced training & eval.
        int learnerTeam = ((_episodeIndex + a.Index) & 1) == 0 ? Teams.Red : Teams.Blue;
        int enemyTeam = learnerTeam == Teams.Red ? Teams.Blue : Teams.Red;
        FlagState homeFlag = learnerTeam == Teams.Red ? redFlag : blueFlag;
        FlagState enemyFlag = enemyTeam == Teams.Red ? redFlag : blueFlag;

        a.CtfTeam = learnerTeam;
        a.CtfEnemyTeam = enemyTeam;
        a.CtfHomeFlag = homeFlag;
        a.CtfEnemyFlag = enemyFlag;
        a.CtfPickedUp = false;
        a.CtfStartTeamCaps = ctf.GetTeamCaps(learnerTeam);

        // Assign player team cleanly before placement.
        a.Player.Team = learnerTeam;
        a.Player.GtCaptureShielded = false;
        a.Player.GtNextTakeTime = 0f;

        a.CtfEnemyField = _mapSource!.GetOrBuildCachedDistanceField(_field, enemyFlag.HomeOrigin);
        a.CtfHomeField = _mapSource!.GetOrBuildCachedDistanceField(_field, homeFlag.HomeOrigin);

        Vector3 spawn = PickCtfTeamSpawn(learnerTeam, homeFlag.HomeOrigin, a.CtfEnemyField);
        a.Spawn = spawn;
        a.Target = enemyFlag.HomeOrigin;
        a.Distance = a.CtfEnemyField;
        a.NextDistance = a.CtfHomeField; // Composite cross-leg lookahead into the return leg!
        a.WeaponPermit = true;
        a.PermitFlipStep = -1;
        a.Urgency = _evalPolicy is null ? 0.85f + (float)_rng.NextDouble() * 0.15f : 1f;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.StopAtGoal = false;
    }

    private Vector3 PickCtfTeamSpawn(int team, Vector3 homeFlagOrigin, NavDistanceField enemyFlagField)
    {
        string cls = team == Teams.Red ? "info_player_team1" : "info_player_team2";
        var candidates = new List<Vector3>();
        if (_currentMap is not null)
        {
            for (int i = 0; i < _currentMap.Entities.Count; i++)
            {
                EntityDict ed = _currentMap.Entities[i];
                if (!ed.ClassName.Equals(cls, StringComparison.OrdinalIgnoreCase)) continue;
                Vector3 pt = ed.Origin + new Vector3(0f, 0f, 24f);
                if (enemyFlagField.DistanceAt(pt) < NavDistanceField.Unreachable)
                    candidates.Add(pt);
            }
        }
        if (candidates.Count > 0)
            return candidates[_rng.Next(candidates.Count)];

        // Fallback: closest reachable anchor near own home flag.
        if (_currentMap is not null)
        {
            Vector3 best = homeFlagOrigin;
            float bestD2 = float.MaxValue;
            for (int i = 0; i < _currentMap.Anchors.Count; i++)
            {
                Vector3 anchor = _currentMap.Anchors[i];
                if (enemyFlagField.DistanceAt(anchor) >= NavDistanceField.Unreachable) continue;
                float d2 = (anchor - homeFlagOrigin).LengthSquared();
                if (d2 > 96f * 96f && d2 < bestD2)
                {
                    bestD2 = d2;
                    best = anchor;
                }
            }
            if (bestD2 < float.MaxValue)
                return best;
        }
        return homeFlagOrigin + new Vector3(0f, 0f, 8f);
    }

    // ---- S11 WaypointCircuits ----

    private void SetupStage11CircuitAgent(Agent a, bool useSharedEpisodeRoute)
    {
        MapCourseSource.PreparedMap map = _currentMap!;
        var plan = new RoutePlan();
        Vector3 spawn = _course.Spawn;

        // Try Astra's verified stormkeep high-value item circuit on half of stormkeep episodes.
        bool builtStormkeep = false;
        if (map.Name.Equals("stormkeep", StringComparison.OrdinalIgnoreCase) && (_episodeIndex & 1) == 0)
        {
            builtStormkeep = TryBuildFixedCircuit(map, StormkeepCircuitPoints, plan, out spawn);
        }

        if (!builtStormkeep)
        {
            int legs = 3 + _rng.Next(3); // 3..5 ordered legs
            BuildRandomCircuit(map, legs, useSharedEpisodeRoute, plan, out spawn);
        }

        a.Plan = plan;
        a.Spawn = spawn;
        a.Target = plan.Current.GoalPos;
        a.Distance = plan.CurrentField!;
        a.NextDistance = plan.LookaheadNextField;
        a.WeaponPermit = _rng.NextDouble() < _cfg.WeaponChance;
        a.PermitFlipStep = -1;
        a.Urgency = _evalPolicy is null ? 0.7f + (float)_rng.NextDouble() * 0.3f : 1f;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.StopAtGoal = false;
    }

    private bool TryBuildFixedCircuit(MapCourseSource.PreparedMap map, Vector3[] rawPoints,
        RoutePlan plan, out Vector3 spawn)
    {
        plan.Clear();
        spawn = Vector3.Zero;
        if (rawPoints.Length < 3) return false;

        var snapped = new Vector3[rawPoints.Length];
        var fields = new NavDistanceField[rawPoints.Length];
        for (int i = 0; i < rawPoints.Length; i++)
        {
            Vector3 p = rawPoints[i];
            if (map.Field.TrySampleBelow(p + new Vector3(0f, 0f, 48f), out FloorSpan span))
                p = new Vector3(p.X, p.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
            if (!MapCourseSource.TargetIsTouchable(map.Field, p))
                return false;
            NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(map.Field, p);
            if (df.ReachedSpans < 32)
                return false;
            snapped[i] = p;
            fields[i] = df;
        }

        // Verify every consecutive leg P[i-1] -> P[i] is mutually reachable.
        for (int i = 1; i < snapped.Length; i++)
            if (fields[i].DistanceAt(snapped[i - 1]) >= NavDistanceField.Unreachable)
                return false;

        // Pick a reachable spawn anchor ~500..1500 qu from P1.
        for (int attempt = 0; attempt < 32; attempt++)
        {
            Vector3 cand = map.Anchors[_rng.Next(map.Anchors.Count)];
            float d = fields[0].DistanceAt(cand);
            if (d >= 450f && d <= 1600f)
            {
                spawn = cand;
                break;
            }
        }
        if (spawn == Vector3.Zero)
            spawn = snapped[^1];

        for (int i = 0; i < snapped.Length; i++)
            plan.AddLeg(new RouteLeg(snapped[i], ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), fields[i]);
        return plan.Count >= 3;
    }

    private void BuildRandomCircuit(MapCourseSource.PreparedMap map, int targetLegs,
        bool useSharedEpisodeRoute, RoutePlan plan, out Vector3 spawn)
    {
        plan.Clear();
        (Vector3 startSpawn, Vector3 firstTarget, NavDistanceField firstField) = DrawAgentRoute(
            0, useSharedEpisodeRoute, null, null);
        spawn = startSpawn;
        plan.AddLeg(new RouteLeg(firstTarget, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), firstField);

        Vector3 cursor = firstTarget;
        for (int leg = 1; leg < targetLegs; leg++)
        {
            bool found = false;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                Vector3 cand = map.Anchors[_rng.Next(map.Anchors.Count)];
                if ((cand - cursor).LengthSquared() < 450f * 450f) continue;
                if (!MapCourseSource.TargetIsTouchable(map.Field, cand)) continue;
                NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(map.Field, cand);
                float d = df.DistanceAt(cursor);
                if (d >= 500f && d <= 2600f && d < NavDistanceField.Unreachable)
                {
                    plan.AddLeg(new RouteLeg(cand, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), df);
                    cursor = cand;
                    found = true;
                    break;
                }
            }
            if (!found) break;
        }
    }

    // ---- S12 ArrivalHold ----

    private void SetupStage12ArrivalHoldAgent(Agent a, bool useSharedEpisodeRoute)
    {
        MapCourseSource.PreparedMap map = _currentMap!;
        (Vector3 spawn, Vector3 stopTarget, NavDistanceField stopDist) = DrawAgentRoute(
            a.Index, useSharedEpisodeRoute, a.DistBuffer, a.NextBuffer);

        // Snap stop target to exact standable floor height so the bot can settle cleanly within 32 qu.
        if (map.Field.TrySampleBelow(stopTarget + new Vector3(0f, 0f, 48f), out FloorSpan span))
        {
            Vector3 floored = new(stopTarget.X, stopTarget.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
            NavDistanceField flooredField = _mapSource!.GetOrBuildCachedDistanceField(map.Field, floored);
            if (flooredField.DistanceAt(spawn) < NavDistanceField.Unreachable)
            {
                stopTarget = floored;
                stopDist = flooredField;
            }
        }

        // Pick a verified reachable release target 500..1800 qu from the stop post.
        Vector3 releaseTarget = spawn;
        NavDistanceField releaseDist = _mapSource!.GetOrBuildCachedDistanceField(map.Field, spawn);
        for (int attempt = 0; attempt < 24; attempt++)
        {
            Vector3 cand = map.Anchors[_rng.Next(map.Anchors.Count)];
            if (!MapCourseSource.TargetIsTouchable(map.Field, cand)) continue;
            NavDistanceField df = _mapSource.GetOrBuildCachedDistanceField(map.Field, cand);
            float d = df.DistanceAt(stopTarget);
            if (d >= 500f && d <= 1800f && d < NavDistanceField.Unreachable)
            {
                releaseTarget = cand;
                releaseDist = df;
                break;
            }
        }

        a.Spawn = spawn;
        a.StopTarget = stopTarget;
        a.StopDistance = stopDist;
        a.ReleaseTarget = releaseTarget;
        a.ReleaseDistance = releaseDist;
        a.Target = stopTarget;
        a.Distance = stopDist;
        a.NextDistance = null; // Stop objective never looks past the stop post.

        a.Phase = HoldPhase.Approach;
        a.ApproachUrgency = _evalPolicy is null ? 0.7f + (float)_rng.NextDouble() * 0.3f : 0.85f;
        a.Urgency = a.ApproachUrgency;
        a.StopAtGoal = true;
        a.ArrivalMode = ArrivalSemantic.Stop;
        a.DwellDuration = _evalPolicy is null ? 2.0f + (float)_rng.NextDouble() * 3.0f : 3.0f;
        a.DwellGraceRemaining = 0.35f;
        a.DwellAccumulated = 0f;
        a.DwellCompleted = false;
        a.DisplacementApplied = false;
        a.DisplacementStep = _evalPolicy is null && _rng.NextDouble() < 0.25 ? 1 : -1;

        a.WeaponPermit = _rng.NextDouble() < 0.5;
        a.PermitFlipStep = -1;
    }

    // =============================================================================================
    // Controlled enemy target dummies (S9 CombatTraversal & optional S10 defender)
    // =============================================================================================

    private void SetupWave7WorldTargetsAfterPlacement()
    {
        bool wantS9Targets = _cfg.Stage == CourseGenerator.Stage.CombatTraversal;
        bool wantS10Defender = _cfg.Stage == CourseGenerator.Stage.RealCtf
            && ReadTrainingCvar("bot_neural_ctf_defender", 0f) != 0f;
        if (!wantS9Targets && !wantS10Defender)
            return;

        int desiredTargets = wantS9Targets ? _agents.Count : 1;

        // Reuse existing dummy players across ResetMap cycles; spawn on fresh world boot.
        while (_combatTargets.Count < desiredTargets)
        {
            int tid = _combatTargets.Count;
            Player dp = _world.Clients.ClientConnect(isBot: true, netName: $"nb_target{tid}").Player;
            BotBrain db = _world.Bots.BrainOf(dp)
                ?? throw new InvalidOperationException("combat target bot connected without a brain");
            var ct = new CombatTarget { Player = dp, Brain = db };
            db.CustomController = (bot, dt, now) => DriveCombatTarget(ct, bot, dt, now);
            db.Locomotor = null;
            _combatTargets.Add(ct);
        }

        for (int i = 0; i < _combatTargets.Count; i++)
        {
            CombatTarget ct = _combatTargets[i];
            Agent learner = _agents[Math.Min(i, _agents.Count - 1)];
            ct.AssignedLearner = learner;
            ct.PhaseStartTime = _world.Time;
            ct.LastFireTime = _world.Time;

            if (wantS10Defender && learner.CtfEnemyFlag is { } eFlag)
            {
                ct.Kind = CombatScenarioKind.ReturnFire;
                ct.Player.Team = learner.CtfEnemyTeam;
                ct.Anchor = FindVisibleTargetSpot(eFlag.HomeOrigin, learner.Spawn, 180f, 360f);
                ct.LateralAxis = Vector3.UnitY;
                ct.Speed = 220f;
                ct.Revealed = true;
            }
            else
            {
                ct.Kind = learner.CombatKind;
                ct.Player.Team = 0;
                Vector3 routeMid = learner.Distance.PointAlongRoute(learner.Spawn, 420f);
                ct.Anchor = FindVisibleTargetSpot(routeMid, learner.Spawn, 220f, 520f);
                Vector3 toTarget = ct.Anchor - learner.Spawn;
                toTarget.Z = 0f;
                Vector3 fwd = toTarget.LengthSquared() > 1f ? Vector3.Normalize(toTarget) : Vector3.UnitX;
                ct.LateralAxis = new Vector3(-fwd.Y, fwd.X, 0f);
                ct.OccludedOffset = ct.LateralAxis * 220f;
                ct.Speed = ct.Kind == CombatScenarioKind.Crossing
                    ? 180f + (float)_rng.NextDouble() * 200f
                    : 240f;
                ct.Revealed = ct.Kind != CombatScenarioKind.WeaponHandoff;
            }

            ct.Player.Health = 500f;
            ct.Player.MaxHealth = 500f;
            ct.Player.DeadState = DeadFlag.No;
            ct.Player.Flags &= ~EntFlags.NoTarget;
            if (!ct.Revealed)
                ct.Player.Flags |= EntFlags.NoTarget;

            if (Weapons.ByName("blaster") is { } blaster)
            {
                ct.Player.OwnedWeaponSet.Add(blaster);
                Inventory.SwitchWeapon(ct.Player, blaster);
                WeaponSlotState st = ct.Player.WeaponState(new WeaponSlot(0));
                st.CurrentWeaponId = blaster.RegistryId;
                st.SwitchWeaponId = blaster.RegistryId;
                st.State = WeaponFireState.Ready;
            }

            PlaceAtSpawn(ct.Player, ct.Anchor, learner.Spawn);
        }
    }

    private Vector3 FindVisibleTargetSpot(Vector3 near, Vector3 viewer, float minDist, float maxDist)
    {
        Vector3 viewEye = viewer + new Vector3(0f, 0f, 24f);
        Vector3 routeDir = near - viewer;
        routeDir.Z = 0f;
        float baseYaw = routeDir.LengthSquared() > 1f
            ? MathF.Atan2(routeDir.Y, routeDir.X)
            : 0f;

        // Probe bearings at +/-45, +/-90, +/-135 degrees and straight ahead around `near`.
        ReadOnlySpan<float> bearingOffsets = stackalloc float[]
        {
            0f, 0.785f, -0.785f, 1.571f, -1.571f, 2.356f, -2.356f,
        };
        int start = _rng.Next(bearingOffsets.Length);
        for (int b = 0; b < bearingOffsets.Length; b++)
        {
            float ang = baseYaw + bearingOffsets[(start + b) % bearingOffsets.Length];
            float rad = minDist + (float)_rng.NextDouble() * (maxDist - minDist);
            Vector3 probe = near + new Vector3(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad, 32f);
            if (!_field.TrySampleBelow(probe, out FloorSpan span)) continue;
            Vector3 cand = new(probe.X, probe.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
            TraceResult tr = Api.Trace.Trace(viewEye, Vector3.Zero, Vector3.Zero,
                cand + new Vector3(0f, 0f, 24f), MoveFilter.NoMonsters, null);
            if (tr.Fraction >= 0.95f)
                return cand;
        }
        return near;
    }

    private void PreStepWave7()
    {
        for (int i = 0; i < _combatTargets.Count; i++)
        {
            CombatTarget ct = _combatTargets[i];
            if (ct.Player.IsFreed) continue;

            // Keep dummy alive with fresh HP so combat engagement lasts through traversal.
            if (!ct.Player.IsDead && ct.Player.Health < 150f)
                ct.Player.Health = 500f;

            // WeaponHandoff scenario: reveal the enemy into LOS after 20 steps so an active
            // movement-weapon commit gets preempted cleanly mid-route.
            if (ct.Kind == CombatScenarioKind.WeaponHandoff && !ct.Revealed && ct.AssignedLearner.Step >= 20)
            {
                ct.Revealed = true;
                ct.Player.Flags &= ~EntFlags.NoTarget;
                Vector3 ahead = ct.AssignedLearner.Distance.PointAlongRoute(ct.AssignedLearner.Player.Origin, 340f);
                Vector3 spot = FindVisibleTargetSpot(ahead, ct.AssignedLearner.Player.Origin, 180f, 360f);
                PlaceAtSpawn(ct.Player, spot, ct.AssignedLearner.Player.Origin);
            }
        }
    }

    private MovementInput DriveCombatTarget(CombatTarget ct, Player bot, float dt, float now)
    {
        Player learner = ct.AssignedLearner.Player;
        Vector3 toLearner = (learner.Origin + learner.ViewOfs) - (bot.Origin + bot.ViewOfs);
        Vector3 lookAng = toLearner.LengthSquared() > 1f
            ? QMath.VecToAngles(QMath.Normalize(toLearner))
            : bot.ViewAngles;
        lookAng.X = Math.Clamp(-lookAng.X, -85f, 85f);
        lookAng.Z = 0f;

        Vector3 wishWorld = Vector3.Zero;
        bool attack = false;
        float elapsed = now - ct.PhaseStartTime;

        switch (ct.Kind)
        {
            case CombatScenarioKind.Stationary:
                break;

            case CombatScenarioKind.Crossing:
            {
                float sign = ((int)(elapsed / 1.25f) & 1) == 0 ? 1f : -1f;
                wishWorld = ct.LateralAxis * (sign * ct.Speed);
                break;
            }

            case CombatScenarioKind.ChaseRetreat:
            {
                // Maintain ~280..480 qu distance: pursue when far, back off when close.
                float d = new Vector2(toLearner.X, toLearner.Y).Length();
                Vector3 horiz = d > 1f ? new Vector3(toLearner.X / d, toLearner.Y / d, 0f) : Vector3.UnitX;
                if (d > 420f) wishWorld = horiz * ct.Speed;
                else if (d < 220f) wishWorld = -horiz * ct.Speed;
                break;
            }

            case CombatScenarioKind.Occlusion:
            {
                bool hide = ((int)(elapsed / 1.6f) & 1) == 1;
                Vector3 desired = hide ? ct.Anchor + ct.OccludedOffset : ct.Anchor;
                Vector3 diff = desired - bot.Origin;
                diff.Z = 0f;
                if (diff.LengthSquared() > 32f * 32f)
                    wishWorld = Vector3.Normalize(diff) * ct.Speed;
                break;
            }

            case CombatScenarioKind.ReturnFire:
            {
                float sign = ((int)(elapsed / 1.5f) & 1) == 0 ? 1f : -1f;
                wishWorld = ct.LateralAxis * (sign * 160f);
                // Periodic legitimate blaster return-fire (every ~0.85 s) to induce real aim shake & knockback.
                if (ct.Revealed && !learner.IsDead && now - ct.LastFireTime >= 0.85f)
                {
                    float dist = toLearner.Length();
                    if (dist < 1400f)
                    {
                        attack = true;
                        ct.LastFireTime = now;
                    }
                }
                break;
            }

            case CombatScenarioKind.WeaponHandoff:
                break;
        }

        // Project world wish velocity into the target's own look yaw.
        QMath.AngleVectors(new Vector3(0f, lookAng.Y, 0f), out Vector3 vf, out Vector3 vr, out _);
        var moveValues = new Vector3(QMath.Dot(wishWorld, vf), QMath.Dot(wishWorld, vr), 0f);

        return new MovementInput
        {
            ViewAngles = lookAng,
            MoveValues = moveValues,
            FrameTime = dt,
            ButtonAttack1 = attack,
        };
    }

    // =============================================================================================
    // Scenario MoveIntent builder for S9–S12 (feeds FULL live BotBrainNeural pipeline)
    // =============================================================================================

    private MoveIntent BuildWave7ScenarioIntent(Agent a, MoveIntent liveBase)
    {
        float now = _world.Time;
        MoveIntent intent = liveBase;
        intent.GoalPos = a.Target;
        intent.Route = a.Distance;
        intent.NextRoute = a.NextDistance;
        intent.CorridorA = a.CorridorNear;
        intent.CorridorB = a.CorridorFar;
        intent.Urgency = a.Urgency;
        intent.RouteAgeSeconds = MathF.Max(0f, now - a.RouteStartTime);
        intent.StopAtGoal = a.StopAtGoal;
        intent.ArrivalMode = a.ArrivalMode;
        intent.PrecomputedRibbonPoints = a.HasPrecomputedRibbon ? a.RibbonPoints : null;
        intent.PrecomputedRibbonHazards = a.HasPrecomputedRibbon ? a.RibbonHazards : null;
        intent.PrecomputedDistanceHere = a.LastDistanceHere;
        intent.HasPrecomputedDistanceHere = a.HasPrecomputedRibbon;

        if (_cfg.Stage == CourseGenerator.Stage.RealCtf)
        {
            intent.GoalEntity = a.CtfPickedUp ? a.CtfHomeFlag?.Entity : a.CtfEnemyFlag?.Entity;
        }
        else if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
        {
            bool permitNow = a.Phase == HoldPhase.Release && a.WeaponPermit;
            intent.WeaponMovementAllowed = intent.WeaponMovementAllowed && permitNow;
        }
        else if (_cfg.Stage == CourseGenerator.Stage.WaypointCircuits)
        {
            intent.WeaponMovementAllowed = intent.WeaponMovementAllowed && a.WeaponPermit;
        }

        return intent;
    }

    private MoveIntent BuildWave7ObservationIntent(Agent a)
    {
        MoveIntent intent = BuildWave7ScenarioIntent(a, BuildIntent(a));
        Player p = a.Player;
        if (p.Enemy is { IsFreed: false } enemy && BotBrain.ShouldAttack(p, enemy))
        {
            Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
                ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
                : enemy.Origin + enemy.ViewOfs;
            Vector3 dir = enemyCenter - (p.Origin + a.Brain.Aim.ViewOffset);
            if (dir.LengthSquared() > 1e-4f)
            {
                Vector3 ang = QMath.VecToAngles(QMath.Normalize(dir));
                ang.X = Math.Clamp(-ang.X, -90f, 90f);
                ang.Z = 0f;
                intent.RequiredAimAngles = ang;
                intent.AimRequired = true;
                intent.AimWeight = 1f;
                if (BotBrain.ExpertAimOwnershipEnabled)
                    intent.WeaponMovementAllowed = false;
            }
        }
        return intent;
    }

    // =============================================================================================
    // Smoothness telemetry recording (all stages)
    // =============================================================================================

    private void RecordStepSmoothness(Agent a)
    {
        Player p = a.Player;
        float stepDt = MathF.Max(1e-4f, TickSeconds * _cfg.TicksPerStep);
        float horizSpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);

        // Record speed ring for M4 checkpoint continuity.
        a.RecentSpeedRing[a.RecentSpeedCursor] = horizSpeed;
        a.RecentSpeedCursor = (a.RecentSpeedCursor + 1) % a.RecentSpeedRing.Length;
        if (a.RecentSpeedCount < a.RecentSpeedRing.Length) a.RecentSpeedCount++;

        if (a.PendingCkptPostRemaining > 0)
        {
            a.PendingCkptPostSum += horizSpeed;
            a.PendingCkptPostCount++;
            a.PendingCkptPostRemaining--;
            if (a.PendingCkptPostRemaining == 0 && a.PendingCkptPreSpeed > 30f && a.PendingCkptPostCount > 0)
            {
                float postMean = a.PendingCkptPostSum / a.PendingCkptPostCount;
                _ckptSpeedRetentionSum += Math.Clamp(postMean / a.PendingCkptPreSpeed, 0f, 2f);
                _ckptSpeedRetentionCount++;
            }
        }

        // Unwrapped rendered angular jerk (M2), measured using real elapsed time.
        float yaw = p.ViewAngles.Y;
        float pitch = p.ViewAngles.X;
        if (a.HasPrevViewSample)
        {
            float dyaw = WrapAngleDelta(yaw - a.PrevViewYaw);
            float dpitch = pitch - a.PrevViewPitch;
            float yawRate = dyaw / stepDt;
            float pitchRate = dpitch / stepDt;
            float yawAccel = (yawRate - a.PrevYawRate) / stepDt;
            float pitchAccel = (pitchRate - a.PrevPitchRate) / stepDt;
            float jerkMag = MathF.Sqrt(
                (yawAccel - a.PrevYawAccel) * (yawAccel - a.PrevYawAccel)
                + (pitchAccel - a.PrevPitchAccel) * (pitchAccel - a.PrevPitchAccel));
            // Exclude expert-owned combat camera turns from neural angular jerk metric (Astra §5).
            if (a.Brain.LastControlMode != NeuralControlMode.CombatTracking && _angularJerkSamples.Count < MaxTelemetrySamples)
                _angularJerkSamples.Add(jerkMag);
            a.PrevYawAccel = yawAccel;
            a.PrevPitchAccel = pitchAccel;
            a.PrevYawRate = yawRate;
            a.PrevPitchRate = pitchRate;
        }
        a.PrevViewYaw = yaw;
        a.PrevViewPitch = pitch;
        a.HasPrevViewSample = true;

        // Movement chatter / reversals (M1).
        NeuralAction act = a.Loco.LastAction;
        if (a.HasPrevAction)
        {
            float dot = act.MoveForward * a.PrevMoveForward + act.MoveRight * a.PrevMoveRight;
            if (dot < -0.5f)
                _moveReversals++;
        }

        // Dwell telemetry (M3 / S12).
        bool inMeasuredDwell = _cfg.Stage == CourseGenerator.Stage.ArrivalHold
            && a.Phase == HoldPhase.Dwell
            && a.DwellGraceRemaining <= 0f;
        if (inMeasuredDwell)
        {
            _dwellSeconds += stepDt;
            if (_dwellSpeedSamples.Count < MaxTelemetrySamples)
                _dwellSpeedSamples.Add(horizSpeed);
            if (a.PrevOnGround && !p.OnGround)
                _dwellTakeoffs++;
        }
    }

    // =============================================================================================
    // Wave 7 objective rewards & persistent SnapGoal transitions (S9–S12)
    // =============================================================================================

    private float EvaluateWave7Reward(Agent a, out bool terminal, out bool truncatedOut)
    {
        terminal = false;
        truncatedOut = false;
        Player p = a.Player;
        float stepDt = MathF.Max(1e-4f, TickSeconds * _cfg.TicksPerStep);
        float dtScale = stepDt / ReferenceDecisionDt;
        float r = 0f;

        bool inDwell = _cfg.Stage == CourseGenerator.Stage.ArrivalHold && a.Phase == HoldPhase.Dwell;

        // --- route progress (outside Dwell hold) ---
        float potential = Potential(a, p.Origin);
        float progressQu = a.PrevPotential - potential;
        if (!inDwell)
            r += progressQu * ProgressScale;
        a.PrevPotential = potential;
        if (potential < a.BestPotential) { a.BestPotential = potential; a.BestStep = a.Step; }
        if (a.Step <= 1 || a.Step - a.RecentAnchorStep >= StuckAnchorPeriod)
        {
            a.RecentAnchor = p.Origin;
            a.RecentAnchorStep = a.Step;
        }

        // --- traversal time cost (scaled by urgency & real dt, omitted during Dwell) ---
        if (!inDwell)
            r -= 0.02f * (0.25f + 0.75f * a.Urgency) * dtScale;

        // --- damage taken ---
        float vit = Vitality(p);
        if (vit < a.PrevHealth) r -= (a.PrevHealth - vit) * 0.004f;
        a.PrevHealth = vit;

        // --- calibrated Wave 7 smoothness penalties (Astra §5 table) ---
        NeuralAction act = a.Loco.LastAction;
        bool neuralOwnsCamera = a.Brain.LastControlMode == NeuralControlMode.FreeTraversal;
        float turnNorm = MathF.Abs(act.YawDelta) / NeuralAction.MaxYawRate
                       + MathF.Abs(act.PitchDelta) / NeuralAction.MaxPitchRate;

        if (neuralOwnsCamera)
        {
            r -= turnNorm * 0.0015f * dtScale;
            if (a.HasPrevAction)
            {
                float yawAccel = (act.YawDelta - a.PrevYawDelta) / NeuralAction.MaxYawRate;
                float pitchAccel = (act.PitchDelta - a.PrevPitchDelta) / NeuralAction.MaxPitchRate;
                r -= (MathF.Abs(yawAccel) + MathF.Abs(pitchAccel)) * 0.003f * dtScale;

                if (a.HasPrevNeuralAccel)
                {
                    float yawJerk = MathF.Abs(yawAccel - a.PrevNeuralYawAccel);
                    float pitchJerk = MathF.Abs(pitchAccel - a.PrevNeuralPitchAccel);
                    r -= (yawJerk + pitchJerk) * 0.002f * dtScale;
                }
                a.PrevNeuralYawAccel = yawAccel;
                a.PrevNeuralPitchAccel = pitchAccel;
                a.HasPrevNeuralAccel = true;
            }
        }
        else
        {
            a.HasPrevNeuralAccel = false;
        }

        // Unproductive rapid move reversal within 3 decisions without progress.
        if (a.HasPrevAction)
        {
            float moveDot = act.MoveForward * a.PrevMoveForward + act.MoveRight * a.PrevMoveRight;
            if (moveDot < -0.5f)
            {
                if (a.Step - a.LastReversalStep <= 3 && progressQu < 8f)
                    r -= 0.006f * dtScale;
                a.LastReversalStep = a.Step;
            }
        }

        // Crouch chatter (unnecessary toggle when not under a low ceiling).
        if (a.HasPrevCrouch && act.Crouch != a.PrevCrouch)
        {
            bool lowCeiling = _field.TrySampleBelow(p.Origin, out FloorSpan under)
                && under.Clearance < NavField.MinStandClearance;
            if (!lowCeiling)
                r -= (inDwell ? 0.03f : 0.004f) * dtScale;
        }
        a.PrevCrouch = act.Crouch;
        a.HasPrevCrouch = true;

        // Unproductive grounded low-speed jump (high-speed traversal & bunnyhopping remain completely unpenalized).
        float horizSpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);
        if (!inDwell && act.Jump && a.PrevOnGround && horizSpeed < 180f
            && a.Urgency < 0.7f && !act.Attack1 && !act.Attack2)
        {
            float dzAhead = a.CorridorNear.Z - p.Origin.Z;
            if (dzAhead < 24f)
                r -= 0.02f * dtScale;
        }

        a.PrevYawDelta = act.YawDelta;
        a.PrevPitchDelta = act.PitchDelta;
        a.PrevMoveForward = act.MoveForward;
        a.PrevMoveRight = act.MoveRight;
        a.HasPrevAction = true;

        // --- death or void fall ---
        if (p.IsDead || p.Health <= 0f)
        {
            r -= DeathPenalty;
            terminal = true;
            a.Outcome = 2;
            return r;
        }
        if (p.Origin.Z < _course.World.WorldMins.Z - 512f)
        {
            r -= DeathPenalty;
            terminal = true;
            a.Outcome = 3;
            return r;
        }

        // --- stage-specific objective progression & persistent SnapGoal transitions ---
        switch (_cfg.Stage)
        {
            case CourseGenerator.Stage.CombatTraversal:
                if ((p.Origin - a.Target).LengthSquared() <= ArriveRadius * ArriveRadius)
                {
                    a.Arrived = true;
                    a.Outcome = 1;
                    a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
                    float budgetLeft = 1f - a.Step / (float)_cfg.MaxSteps;
                    r += ArriveBase + ArriveSpeedBonus * MathF.Max(0f, budgetLeft);
                    terminal = true;
                    return r;
                }
                break;

            case CourseGenerator.Stage.RealCtf:
                r += EvaluateStage10Ctf(a, out terminal);
                if (terminal) return r;
                break;

            case CourseGenerator.Stage.WaypointCircuits:
                r += EvaluateStage11Circuit(a, out terminal);
                if (terminal) return r;
                break;

            case CourseGenerator.Stage.ArrivalHold:
                r += EvaluateStage12ArrivalHold(a, stepDt, dtScale, horizSpeed, turnNorm, out terminal);
                if (terminal) return r;
                break;
        }

        if (a.Step >= _cfg.MaxSteps)
        {
            truncatedOut = true;
            a.Outcome = 4;
            if (_cfg.StuckReport) ReportStuck(a);
            return r;
        }

        return r;
    }

    private float EvaluateStage10Ctf(Agent a, out bool terminal)
    {
        terminal = false;
        if (_world.GameType is not Ctf ctf || a.CtfEnemyFlag is null || a.CtfHomeFlag is null)
            return 0f;

        Player p = a.Player;
        float bonus = 0f;

        // 1. Check authoritative enemy flag pickup: advance ONLY on real ctf.CarriedBy(bot).
        if (!a.CtfPickedUp && ReferenceEquals(ctf.CarriedBy(p), a.CtfEnemyFlag))
        {
            a.CtfPickedUp = true;
            _ctfPickups++;
            bonus += 8f;

            // Persistent leg transition -> return to home flag (preserving GRU hidden state!).
            Vector3 nextGoal = a.CtfHomeFlag.Status == FlagStatus.AtBase
                ? a.CtfHomeFlag.HomeOrigin
                : (a.CtfHomeFlag.Entity?.Origin ?? a.CtfHomeFlag.HomeOrigin);
            NavDistanceField nextField = a.CtfHomeFlag.Status == FlagStatus.AtBase && a.CtfHomeField is not null
                ? a.CtfHomeField
                : _mapSource!.GetOrBuildCachedDistanceField(_field, nextGoal);
            TransitionLegPreservingRecurrentState(a, nextGoal, nextField, nextLookahead: null);
            return bonus;
        }

        // 2. While carrying: check authoritative capture (real team capture count increment!).
        if (a.CtfPickedUp)
        {
            if (ctf.GetTeamCaps(a.CtfTeam) > a.CtfStartTeamCaps && ctf.CarriedBy(p) is null)
            {
                _ctfCaptures++;
                a.Arrived = true;
                a.Outcome = 1;
                a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
                float budgetLeft = MathF.Max(0f, 1f - a.Step / (float)_cfg.MaxSteps);
                terminal = true;
                return 25f + 30f * budgetLeft;
            }

            // If home flag was moved/dropped while carrying, route toward home flag recovery/escort
            // and never award capture on an empty home base.
            if (a.CtfHomeFlag.Status != FlagStatus.AtBase && a.CtfHomeFlag.Entity is { } homeEnt
                && (homeEnt.Origin - a.Target).LengthSquared() > 96f * 96f)
            {
                NavDistanceField recField = _mapSource!.GetOrBuildCachedDistanceField(_field, homeEnt.Origin);
                TransitionLegPreservingRecurrentState(a, homeEnt.Origin, recField, nextLookahead: null);
            }
            // If carrier dropped the enemy flag without dying (e.g. portal drop), route back to recover it.
            else if (ctf.CarriedBy(p) is null && a.CtfEnemyFlag.Entity is { } enemyEnt)
            {
                Vector3 recoverPos = a.CtfEnemyFlag.Status == FlagStatus.AtBase
                    ? a.CtfEnemyFlag.HomeOrigin
                    : enemyEnt.Origin;
                if ((recoverPos - a.Target).LengthSquared() > 96f * 96f)
                {
                    NavDistanceField recField = a.CtfEnemyFlag.Status == FlagStatus.AtBase && a.CtfEnemyField is not null
                        ? a.CtfEnemyField
                        : _mapSource!.GetOrBuildCachedDistanceField(_field, recoverPos);
                    TransitionLegPreservingRecurrentState(a, recoverPos, recField, a.CtfHomeField);
                }
            }
        }

        return bonus;
    }

    private float EvaluateStage11Circuit(Agent a, out bool terminal)
    {
        terminal = false;
        if (a.Plan is null || !a.Plan.HasCurrent)
            return 0f;

        Player p = a.Player;
        RouteLeg cur = a.Plan.Current;
        float radius = cur.AcceptRadius > 0f ? cur.AcceptRadius : ArriveRadius;
        float segDistSq = PointToSegmentDistanceSq(cur.GoalPos, a.PrevOrigin, p.Origin);
        bool reached = segDistSq <= radius * radius && MathF.Abs(p.Origin.Z - cur.GoalPos.Z) <= 72f;
        if (!reached)
            return 0f;

        _circuitCheckpoints++;

        // Record pre-checkpoint median/mean speed for M4 speed retention measurement.
        float preSpeed = MeanRecentSpeed(a);

        if (a.Plan.Advance())
        {
            // Intermediate checkpoint: arm post-checkpoint speed window, award +2 once, SnapGoal to next leg!
            a.PendingCkptPreSpeed = preSpeed;
            a.PendingCkptPostRemaining = 4;
            a.PendingCkptPostSum = 0f;
            a.PendingCkptPostCount = 0;

            RouteLeg next = a.Plan.Current;
            NavDistanceField nextField = a.Plan.CurrentField
                ?? _mapSource!.GetOrBuildCachedDistanceField(_field, next.GoalPos);
            TransitionLegPreservingRecurrentState(a, next.GoalPos, nextField, a.Plan.LookaheadNextField);
            return 2f;
        }

        // Final checkpoint: full circuit complete!
        _circuitCompletions++;
        a.Arrived = true;
        a.Outcome = 1;
        a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
        float budgetLeft = MathF.Max(0f, 1f - a.Step / (float)_cfg.MaxSteps);
        terminal = true;
        return 15f + 30f * budgetLeft;
    }

    private float EvaluateStage12ArrivalHold(Agent a, float stepDt, float dtScale, float horizSpeed,
        float turnNorm, out bool terminal)
    {
        terminal = false;
        Player p = a.Player;
        NeuralAction act = a.Loco.LastAction;
        float r = 0f;

        if (a.Phase == HoldPhase.Release)
        {
            if ((p.Origin - a.Target).LengthSquared() <= ArriveRadius * ArriveRadius)
            {
                a.Arrived = true;
                a.Outcome = 1;
                a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
                float budgetLeft = MathF.Max(0f, 1f - a.Step / (float)_cfg.MaxSteps);
                terminal = true;
                return ArriveBase + 30f * budgetLeft;
            }
            return 0f;
        }

        Vector3 toStop = a.StopTarget - p.Origin;
        float horizDist = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
        float dz = MathF.Abs(toStop.Z);
        float brakeDist = Math.Clamp(horizSpeed * horizSpeed / (2f * HoldBrakeDecel) + 0.15f * horizSpeed, 160f, 384f);

        if (a.Phase == HoldPhase.Approach)
        {
            a.StopAtGoal = true;
            a.ArrivalMode = ArrivalSemantic.Stop;
            a.Urgency = a.ApproachUrgency;
            if (horizDist <= brakeDist && dz <= 64f)
                a.Phase = HoldPhase.Brake;
        }

        if (a.Phase == HoldPhase.Brake)
        {
            a.StopAtGoal = true;
            a.ArrivalMode = ArrivalSemantic.Stop;
            a.Urgency = Math.Clamp(horizDist / MathF.Max(brakeDist, 1f), 0f, a.ApproachUrgency);

            float wBrake = Math.Clamp(1f - horizDist / MathF.Max(brakeDist, 1f), 0f, 1f) * 0.5f;
            r -= 0.04f * MathF.Min(horizSpeed / 100f, 2f) * wBrake * dtScale;
            if (act.Jump) r -= 0.06f * wBrake * dtScale;

            if (horizDist <= BotBrain.SettleInnerRadius && dz <= 64f && p.OnGround)
            {
                a.Phase = HoldPhase.Dwell;
                a.DwellGraceRemaining = 0.35f;
                a.Urgency = 0f;
                a.ArrivalMode = ArrivalSemantic.Hold;
            }
            return r;
        }

        // Phase == HoldPhase.Dwell
        a.StopAtGoal = true;

        // Optional gentle physical displacement recovery trial (~25% of training episodes, once midway).
        if (a.DisplacementStep > 0 && !a.DisplacementApplied && a.DwellAccumulated >= a.DwellDuration * 0.45f)
        {
            a.DisplacementApplied = true;
            float ang = (float)(_rng.NextDouble() * Math.Tau);
            p.Velocity += new Vector3(MathF.Cos(ang) * 200f, MathF.Sin(ang) * 200f, 0f);
        }

        if (horizDist > BotBrain.SettleExitRadius || dz > 64f)
        {
            // Displaced beyond 64 qu exit radius: temporarily restore recovery urgency without resetting Dwell progress.
            a.Urgency = Math.Clamp(horizDist / 192f, 0.25f, 0.75f);
            a.ArrivalMode = ArrivalSemantic.Stop;
            r -= 0.02f * MathF.Min(horizDist / 32f, 2f) * dtScale;
            return r;
        }

        a.Urgency = 0f;
        a.ArrivalMode = ArrivalSemantic.Hold;

        if (a.DwellGraceRemaining > 0f)
        {
            a.DwellGraceRemaining = MathF.Max(0f, a.DwellGraceRemaining - stepDt);
            return r;
        }

        // Measured dwell window: calibrated Astra §5 dwell penalties + bounded calm posture reward.
        bool neutralMove = act.MoveForward == 0f && act.MoveRight == 0f;
        r -= 0.04f * MathF.Min(horizSpeed / 100f, 2f) * dtScale;
        r -= 0.02f * MathF.Min(horizDist / 32f, 2f) * dtScale;
        if (!neutralMove) r -= 0.015f * dtScale;
        if (act.Jump) r -= 0.06f * dtScale;
        if (a.PrevOnGround && !p.OnGround) r -= 0.25f; // actual unnecessary takeoff
        if (a.Brain.LastControlMode != NeuralControlMode.CombatTracking)
            r -= 0.01f * turnNorm * dtScale;

        bool calm = p.OnGround && horizDist <= BotBrain.SettleInnerRadius && horizSpeed < BotBrain.SettleSpeedThreshold;
        if (calm && neutralMove && !act.Jump)
            r += 0.025f * dtScale;

        if (p.OnGround && horizDist <= BotBrain.SettleExitRadius)
            a.DwellAccumulated += stepDt;

        if (a.DwellAccumulated >= a.DwellDuration && !a.DwellCompleted)
        {
            a.DwellCompleted = true;
            _dwellCompletions++;
            r += 15f;

            // Phase 4 (Release): SnapGoal to release target WITHOUT resetting GRU hidden state!
            a.Phase = HoldPhase.Release;
            a.StopAtGoal = false;
            a.ArrivalMode = ArrivalSemantic.PassThrough;
            a.Urgency = a.ApproachUrgency;
            TransitionLegPreservingRecurrentState(a, a.ReleaseTarget, a.ReleaseDistance!, nextLookahead: null);
        }

        return r;
    }

    /// <summary>
    /// Persistent multi-leg objective transition (Wave 7 D4): swap target &amp; prebuilt distance field,
    /// call <see cref="NeuralLocomotor.SnapGoal"/> (preserving GRU hidden state, velocity, and action history),
    /// refresh composite corridor/ribbon, rebase progress potential at the current position, and reset only
    /// per-leg age/watchdog state.
    /// </summary>
    private void TransitionLegPreservingRecurrentState(Agent a, Vector3 nextGoal,
        NavDistanceField nextField, NavDistanceField? nextLookahead)
    {
        a.Target = nextGoal;
        a.Distance = nextField;
        a.NextDistance = nextLookahead;
        a.Loco.SnapGoal(nextGoal);
        RefreshCorridor(a);
        a.PrevPotential = Potential(a, a.Player.Origin);
        a.RouteStartTime = _world.Time;
        a.BestPotential = a.PrevPotential;
        a.BestStep = a.Step;
    }

    // ---- helpers ----

    private static float MeanRecentSpeed(Agent a)
    {
        if (a.RecentSpeedCount == 0) return 0f;
        float sum = 0f;
        for (int i = 0; i < a.RecentSpeedCount; i++) sum += a.RecentSpeedRing[i];
        return sum / a.RecentSpeedCount;
    }

    private static float PointToSegmentDistanceSq(Vector3 point, Vector3 segA, Vector3 segB)
    {
        Vector3 ab = segB - segA;
        float abLenSq = ab.LengthSquared();
        if (abLenSq < 1e-6f)
            return (point - segA).LengthSquared();
        float t = Math.Clamp(Vector3.Dot(point - segA, ab) / abLenSq, 0f, 1f);
        Vector3 closest = segA + ab * t;
        return (point - closest).LengthSquared();
    }

    private static float WrapAngleDelta(float d)
    {
        d -= MathF.Floor((d + 180f) / 360f) * 360f;
        return d;
    }

    private static float Percentile(List<float> samples, float p)
    {
        if (samples.Count == 0) return 0f;
        var sorted = new float[samples.Count];
        samples.CopyTo(sorted);
        Array.Sort(sorted);
        int idx = Math.Clamp((int)MathF.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }
}
