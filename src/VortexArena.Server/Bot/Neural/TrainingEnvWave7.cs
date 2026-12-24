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
        public float LateralSign = 1f;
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
        public readonly Vector3[] TickOrigins = new Vector3[33];
        public int TickOriginCount;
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
        public Vector3 CtfHomeNavPos;
        public Vector3 CtfEnemyNavPos;
        public NavDistanceField? CtfEnemyField;
        public NavDistanceField? CtfHomeField;
        public bool CtfPickedUp;
        public bool CtfIsCarrying;
        public bool CtfPickupBonusAwarded;
        public int CtfStartTeamCaps;
        public int CtfStartPlayerCaps;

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
        public float DwellCalmRewardSeconds;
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

    // Verified per-world Stage 10 CTF nav endpoints/fields computed after RegisterWarps.
    private Vector3 _ctfRedNavPos;
    private Vector3 _ctfBlueNavPos;
    private NavDistanceField? _ctfRedField;
    private NavDistanceField? _ctfBlueField;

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

    /// <summary>Total legs in the Stage 11 circuit plan for agent <paramref name="index"/> (for tests).</summary>
    public int AgentCircuitLegCount(int index) => _agents[index].Plan?.Count ?? 0;

    /// <summary>Active Stage 11 <see cref="RoutePlan"/> for agent <paramref name="index"/> (for tests).</summary>
    public RoutePlan? AgentCircuitPlan(int index) => _agents[index].Plan;

    /// <summary>Current Stage 12 hold phase for agent <paramref name="index"/> (for tests).</summary>
    public HoldPhase AgentHoldPhase(int index) => _agents[index].Phase;

    /// <summary>Accumulated calm dwell time (seconds) in Stage 12 for agent <paramref name="index"/> (for tests).</summary>
    public float AgentDwellAccumulated(int index) => _agents[index].DwellAccumulated;

    /// <summary>Configured Stage 12 dwell duration (seconds) for agent <paramref name="index"/> (for tests).</summary>
    public float AgentDwellDuration(int index) => _agents[index].DwellDuration;

    /// <summary>Whether agent <paramref name="index"/> has picked up the enemy flag in S10 (for tests).</summary>
    public bool AgentCtfPickedUp(int index) => _agents[index].CtfPickedUp;

    /// <summary>Total combat shots accepted by WeaponFiring across learners (for tests).</summary>
    internal long CombatShotsFired => _combatShotsFired;

    /// <summary>Total combat hits registered across learners (for tests).</summary>
    internal long CombatHits => _combatHits;

    /// <summary>Primary Stage 9/10 combat target dummy player (for 3D placement/LOS regression tests).</summary>
    public Player? PrimaryCombatTarget => _combatTargets.Count > 0 ? _combatTargets[0].Player : null;

    /// <summary>True when the primary Stage 9 combat dummy is initially revealed (visible, not WeaponHandoff).</summary>
    public bool PrimaryCombatTargetRevealed => _combatTargets.Count > 0 && _combatTargets[0].Revealed;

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
        a.CtfIsCarrying = false;
        a.CtfPickupBonusAwarded = false;
        a.CtfStartTeamCaps = 0;
        a.CtfStartPlayerCaps = 0;
        a.Phase = HoldPhase.Approach;
        a.DwellCompleted = false;
        a.DwellAccumulated = 0f;
        a.DwellCalmRewardSeconds = 0f;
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

    private static int ReadPlayerCtfCaps(Player p)
    {
        VortexArena.Common.Gameplay.Scoring.ScoreField? field =
            VortexArena.Common.Gameplay.Scoring.GameScores.Field("CTF_CAPS");
        return field is not null
            ? VortexArena.Common.Gameplay.Scoring.GameScores.Get(p, field)
            : 0;
    }

    /// <summary>
    /// Snap a CTF flag's nav query to the nearest standable reachable floor span within 128 qu if its raw
    /// origin sits on a pedestal or lifted pad that has fewer than 32 reachable spans in the baked field.
    /// </summary>
    private bool TryResolveReachableFlagNavPoint(NavField field, Vector3 flagOrigin,
        out Vector3 navPoint, out NavDistanceField distanceField)
    {
        navPoint = flagOrigin;
        distanceField = null!;

        // 1. Floor-snapped query directly below flagOrigin, enforcing standability and full 3D <= 128 qu cap.
        if (field.TrySampleBelow(flagOrigin + new Vector3(0f, 0f, 48f), out FloorSpan directSpan)
            && ((NavContent)directSpan.Content & NavContent.Standable) != 0
            && ((NavContent)directSpan.Content & NavContent.Harmful) == 0)
        {
            Vector3 floored = new(flagOrigin.X, flagOrigin.Y, directSpan.FloorZ + NavDistanceField.OriginAboveFloor);
            if ((floored - flagOrigin).LengthSquared() <= 128f * 128f)
            {
                NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(field, floored);
                if (df.ReachedSpans >= 32)
                {
                    navPoint = floored;
                    distanceField = df;
                    return true;
                }
            }
        }

        // 2. Search nearby cells enforcing full 3D Euclidean distance <= 128 qu and standability (Astra #5).
        const int maxCellRadius = 4;
        if (!field.TryCell(flagOrigin, out int baseCx, out int baseCy))
            return false;

        Vector3 bestPt = Vector3.Zero;
        NavDistanceField? bestDf = null;
        float bestDistSq = 128f * 128f + 1e-3f;

        for (int dy = -maxCellRadius; dy <= maxCellRadius; dy++)
        {
            for (int dx = -maxCellRadius; dx <= maxCellRadius; dx++)
            {
                int cx = baseCx + dx;
                int cy = baseCy + dy;
                if (cx < 0 || cy < 0 || cx >= field.Width || cy >= field.Height) continue;
                Vector3 centre = field.CellCentre(cx, cy);
                float xySq = (centre.X - flagOrigin.X) * (centre.X - flagOrigin.X)
                           + (centre.Y - flagOrigin.Y) * (centre.Y - flagOrigin.Y);
                if (xySq > 128f * 128f) continue;

                ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
                for (int s = 0; s < col.Length; s++)
                {
                    if (((NavContent)col[s].Content & NavContent.Standable) == 0) continue;
                    if (((NavContent)col[s].Content & NavContent.Harmful) != 0) continue;
                    float z = col[s].FloorZ + NavDistanceField.OriginAboveFloor;
                    float dz = z - flagOrigin.Z;
                    float dSq = xySq + dz * dz;
                    if (dSq > 128f * 128f || dSq >= bestDistSq) continue;

                    Vector3 cand = new(centre.X, centre.Y, z);
                    NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(field, cand);
                    if (df.ReachedSpans >= 32)
                    {
                        bestDistSq = dSq;
                        bestPt = cand;
                        bestDf = df;
                    }
                }
            }
        }

        if (bestDf is not null)
        {
            navPoint = bestPt;
            distanceField = bestDf;
            return true;
        }
        return false;
    }

    private bool TryCollectValidCtfTeamSpawns(MapCourseSource.PreparedMap map, int team,
        Vector3 homeFlagOrigin, Vector3 enemyFlagOrigin, NavDistanceField enemyFlagField,
        List<Vector3> validSpawns)
    {
        validSpawns.Clear();
        string cls = team == Teams.Red ? "info_player_team1" : "info_player_team2";
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        bool IsValidTeamSpawn(Vector3 rawCandidate, out Vector3 settled)
        {
            settled = Vector3.Zero;
            // Strict team-side bound: spawn MUST be strictly closer to own home flag than enemy flag.
            float dHomeSq = (rawCandidate - homeFlagOrigin).LengthSquared();
            float dEnemySq = (rawCandidate - enemyFlagOrigin).LengthSquared();
            if (dHomeSq >= dEnemySq)
                return false;

            if (!TryValidatePlayerHullAndFloor(rawCandidate, mins, maxs, null, out settled))
                return false;

            // Re-verify team-side bound, non-overlap with enemy flag, and finite forward geodesic reachability.
            if ((settled - homeFlagOrigin).LengthSquared() >= (settled - enemyFlagOrigin).LengthSquared())
                return false;
            if ((settled - enemyFlagOrigin).LengthSquared() < 192f * 192f)
                return false;
            if (enemyFlagField.DistanceAt(settled) >= NavDistanceField.Unreachable)
                return false;

            if (_field.TrySampleBelow(settled, out FloorSpan under)
                && ((NavContent)under.Content & NavContent.Harmful) != 0)
                return false;

            return true;
        }

        // Primary: genuine team spawn points.
        for (int i = 0; i < map.Entities.Count; i++)
        {
            EntityDict ed = map.Entities[i];
            if (!ed.ClassName.Equals(cls, StringComparison.OrdinalIgnoreCase)) continue;
            Vector3 pt = ed.Origin + new Vector3(0f, 0f, 24f);
            if (IsValidTeamSpawn(pt, out Vector3 settled))
                validSpawns.Add(settled);
        }
        if (validSpawns.Count > 0)
            return true;

        // Secondary: strictly team-side anchors only (NEVER cross over onto enemy base!).
        for (int i = 0; i < map.Anchors.Count; i++)
        {
            Vector3 anchor = map.Anchors[i];
            if ((anchor - homeFlagOrigin).LengthSquared() < 96f * 96f) continue;
            if (IsValidTeamSpawn(anchor, out Vector3 settled))
                validSpawns.Add(settled);
        }
        return validSpawns.Count > 0;
    }

    private bool ValidateCtfMapReachability(Ctf ctf, MapCourseSource.PreparedMap map, out string? failReason)
    {
        failReason = null;
        FlagState? redFlag = ctf.FlagOf(Teams.Red);
        FlagState? blueFlag = ctf.FlagOf(Teams.Blue);
        if (redFlag is null || blueFlag is null || redFlag.Entity is null || blueFlag.Entity is null)
        {
            failReason = "missing Red or Blue flag entity after Boot('ctf')";
            return false;
        }

        if (!TryResolveReachableFlagNavPoint(_field, redFlag.HomeOrigin, out Vector3 redNav, out NavDistanceField redField))
        {
            failReason = $"Red flag at {redFlag.HomeOrigin} has no reachable standable span within 128 qu";
            return false;
        }
        if (!TryResolveReachableFlagNavPoint(_field, blueFlag.HomeOrigin, out Vector3 blueNav, out NavDistanceField blueField))
        {
            failReason = $"Blue flag at {blueFlag.HomeOrigin} has no reachable standable span within 128 qu";
            return false;
        }

        // Preflight BOTH flag-to-flag return directions.
        float dRedToBlue = blueField.DistanceAt(redNav);
        float dBlueToRed = redField.DistanceAt(blueNav);
        if (dRedToBlue >= NavDistanceField.Unreachable || dBlueToRed >= NavDistanceField.Unreachable)
        {
            failReason = $"flag-to-flag navfield disconnected (Red->Blue={dRedToBlue:G4}, Blue->Red={dBlueToRed:G4})";
            return false;
        }

        // Preflight team-side reachable spawns with real 3D hull/floor validation for BOTH teams.
        var spawns = new List<Vector3>();
        if (!TryCollectValidCtfTeamSpawns(map, Teams.Red, redFlag.HomeOrigin, blueFlag.HomeOrigin, blueField, spawns))
        {
            failReason = "no valid Red-side hull/floor spawn reaches Blue flag";
            return false;
        }
        if (!TryCollectValidCtfTeamSpawns(map, Teams.Blue, blueFlag.HomeOrigin, redFlag.HomeOrigin, redField, spawns))
        {
            failReason = "no valid Blue-side hull/floor spawn reaches Red flag";
            return false;
        }

        _ctfRedNavPos = redNav;
        _ctfBlueNavPos = blueNav;
        _ctfRedField = redField;
        _ctfBlueField = blueField;
        return true;
    }

    private void BootValidatedCtfWorld(Span<float> observations)
    {
        string? lastFailReason = null;
        string? lastFailedMap = null;
        int maxAttempts = Math.Max(1, _mapSource!.DiscoverCtfMaps().Count + 2);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            IReadOnlyList<string> eligible = _mapSource.DiscoverCtfMaps();
            if (eligible.Count == 0)
                break;
            _mapSource.Only = eligible as string[] ?? new List<string>(eligible).ToArray();

            string? ctfMapName = _mapSource.PickScheduledMap(_rng);
            if (ctfMapName is null)
                break;

            MapCourseSource.PreparedMap? map = _mapSource.Prepare(ctfMapName);
            if (map is null)
            {
                lastFailedMap = ctfMapName;
                lastFailReason = "Prepare() returned null";
                _mapSource.QuarantineCtfMap(ctfMapName);
                Log?.Invoke($"[ctf] quarantining map '{ctfMapName}' from Stage 10 rotation: {lastFailReason}");
                continue;
            }

            _currentMap = map;
            _worldReuseCount = 1;
            _worldStage = _cfg.Stage;

            var dicts = new List<EntityDict>(map.Entities);
            if (map.Anchors.Count > 0)
                dicts.Add(new EntityDict("info_player_deathmatch", map.Anchors[0]));

            Cvars.Set("bot_neural", "0");
            RetireWorld();

            _world = new GameWorld(map.World, dicts)
            {
                MapName = map.Name,
                BrushModels = map.Submodels,
                MapBsp = map.Bsp,
                PreloadedServerConfig = _mapSource.ServerConfig,
                PreloadedBspSurfaces = map.Surfaces,
                ConfigReader = path => _mapSource!.Vfs.Exists(path) ? _mapSource.Vfs.ReadText(path) : null,
            };
            BootTrainingWorld(_world, "ctf");
            ApplyTrainingCvars();

            _field = map.Field;
            _features = new MapFeatures();
            _features.Build(_world.Services.EntityTable.All, _world.Warpzones.Zones);
            (int warpDests, int warpSources) = NavDistanceField.RegisterWarps(_field, _features);
            if (_cfg.StuckReport)
                Log?.Invoke($"[warps] map={map.Name} destSpans={warpDests} ridingSpans={warpSources}");

            string? failReason = null;
            if (_world.GameType is not Ctf ctf || !ValidateCtfMapReachability(ctf, map, out failReason))
            {
                lastFailedMap = map.Name;
                lastFailReason = failReason ?? "GameWorld did not boot Ctf gametype";
                Log?.Invoke($"[ctf] quarantining map '{map.Name}' from Stage 10 rotation: {lastFailReason}");
                RetireWorld();
                _currentMap = null;
                _mapSource.QuarantineCtfMap(map.Name);
                continue;
            }

            _mapSource.MapDrawCounts.TryGetValue(map.Name, out int count);
            _mapSource.MapDrawCounts[map.Name] = count + 1;

            _distance = _ctfBlueField!;
            _course = new CourseGenerator.Course
            {
                World = map.World,
                Spawn = _ctfRedNavPos,
                Target = _ctfBlueNavPos,
            };

            _dummyNet ??= PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
            _service = NeuralBotService.ForPreparedMap(_evalPolicy ?? _dummyNet, _field, _features, map.Name);
            _world.Bots.TrainingMode = true;
            _world.Bots.ObjectiveStrategyTokens = ReadTrainingCvar("bot_neural_ctf_live_role", 0f) != 0f;
            _world.Bots.Neural = _service;
            Cvars.Set("bot_neural", "1");

            AttachCombatTelemetry();
            SpawnRosterAndSettle(observations);
            return;
        }

        throw new InvalidOperationException(
            $"No 3D-reachable two-flag CTF maps available under '{_cfg.DataRoot}' " +
            $"(last rejected '{lastFailedMap}': {lastFailReason})");
    }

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

        if (_ctfRedField is null || _ctfBlueField is null)
        {
            if (!ValidateCtfMapReachability(ctf, _currentMap!, out string? reason))
                throw new InvalidOperationException($"CTF map '{_world.MapName}' failed reachability preflight: {reason}");
        }

        // Alternate Red/Blue across episodes so both base directions receive balanced training & eval.
        int learnerTeam = ((_episodeIndex + a.Index) & 1) == 0 ? Teams.Red : Teams.Blue;
        int enemyTeam = learnerTeam == Teams.Red ? Teams.Blue : Teams.Red;
        FlagState homeFlag = learnerTeam == Teams.Red ? redFlag : blueFlag;
        FlagState enemyFlag = enemyTeam == Teams.Red ? redFlag : blueFlag;
        NavDistanceField homeField = learnerTeam == Teams.Red ? _ctfRedField! : _ctfBlueField!;
        NavDistanceField enemyField = enemyTeam == Teams.Red ? _ctfRedField! : _ctfBlueField!;
        Vector3 homeNavPos = learnerTeam == Teams.Red ? _ctfRedNavPos : _ctfBlueNavPos;
        Vector3 enemyNavPos = enemyTeam == Teams.Red ? _ctfRedNavPos : _ctfBlueNavPos;

        // Verify return leg (enemy flag -> home flag) is strictly finite.
        if (homeField.DistanceAt(enemyNavPos) >= NavDistanceField.Unreachable)
            throw new InvalidOperationException(
                $"CTF return leg unreachable on '{_world.MapName}' for team {learnerTeam}");

        a.CtfTeam = learnerTeam;
        a.CtfEnemyTeam = enemyTeam;
        a.CtfHomeFlag = homeFlag;
        a.CtfEnemyFlag = enemyFlag;
        a.CtfHomeNavPos = homeNavPos;
        a.CtfEnemyNavPos = enemyNavPos;
        a.CtfEnemyField = enemyField;
        a.CtfHomeField = homeField;
        a.CtfPickedUp = false;
        a.CtfIsCarrying = false;
        a.CtfPickupBonusAwarded = false;
        a.CtfStartTeamCaps = ctf.GetTeamCaps(learnerTeam);
        a.CtfStartPlayerCaps = ReadPlayerCtfCaps(a.Player);

        // Assign player team cleanly before placement.
        a.Player.Team = learnerTeam;
        a.Player.GtCaptureShielded = false;
        a.Player.GtNextTakeTime = 0f;

        var validSpawns = new List<Vector3>();
        if (!TryCollectValidCtfTeamSpawns(_currentMap!, learnerTeam, homeFlag.HomeOrigin, enemyFlag.HomeOrigin,
                enemyField, validSpawns))
        {
            throw new InvalidOperationException(
                $"CTF map '{_world.MapName}' has no valid team-side reachable spawn for team {learnerTeam}");
        }

        Vector3 spawn = validSpawns[_rng.Next(validSpawns.Count)];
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

    private NavDistanceField ResolveLiveCtfField(Vector3 goalPos, NavDistanceField? homeFallback)
    {
        if (TryResolveReachableFlagNavPoint(_field, goalPos, out _, out NavDistanceField df))
            return df;
        return homeFallback ?? _mapSource!.GetOrBuildCachedDistanceField(_field, goalPos);
    }

    // ---- S11 WaypointCircuits ----

    private bool TryValidateCircuitPoint(NavField field, Vector3 raw, out Vector3 settled)
    {
        settled = raw;
        Vector3 probe = raw;
        if (field.TrySampleBelow(raw + new Vector3(0f, 0f, 48f), out FloorSpan span))
            probe = new Vector3(raw.X, raw.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
        if (!TryValidatePlayerHullAndFloor(probe, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, null, out settled))
            return false;
        if (field.TrySampleBelow(settled, out FloorSpan under)
            && ((NavContent)under.Content & NavContent.Harmful) != 0)
            return false;
        return MapCourseSource.TargetIsTouchable(field, settled);
    }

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
            if (!BuildRandomCircuit(map, legs, useSharedEpisodeRoute, plan, out spawn))
                throw new InvalidOperationException(
                    $"Stage 11 failed to construct a verified >=3-leg circuit on map '{map.Name}'");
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
            if (!TryValidateCircuitPoint(map.Field, rawPoints[i], out Vector3 p))
                return false;
            NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(map.Field, p);
            if (df.ReachedSpans < 32)
                return false;
            snapped[i] = p;
            fields[i] = df;
        }

        // Verify EVERY consecutive leg P[i-1] -> P[i] is mutually reachable.
        for (int i = 1; i < snapped.Length; i++)
            if (fields[i].DistanceAt(snapped[i - 1]) >= NavDistanceField.Unreachable)
                return false;

        // Pick a hull/floor-validated reachable spawn anchor ~450..1600 qu from P1 (scan all anchors if needed).
        bool foundSpawn = false;
        int n = map.Anchors.Count;
        int startOff = n > 0 ? _rng.Next(n) : 0;
        for (int pass = 0; pass < 2 && !foundSpawn; pass++)
        {
            float minD = pass == 0 ? 450f : 250f;
            float maxD = pass == 0 ? 1600f : 3200f;
            for (int i = 0; i < n; i++)
            {
                Vector3 rawCand = map.Anchors[(startOff + i) % n];
                if (!TryValidateCircuitPoint(map.Field, rawCand, out Vector3 cand)) continue;
                float d = fields[0].DistanceAt(cand);
                if (d >= minD && d <= maxD && d < NavDistanceField.Unreachable)
                {
                    spawn = cand;
                    foundSpawn = true;
                    break;
                }
            }
        }
        if (!foundSpawn)
            return false;

        for (int i = 0; i < snapped.Length; i++)
            plan.AddLeg(new RouteLeg(snapped[i], ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), fields[i]);
        return plan.Count >= 3 && fields[0].DistanceAt(spawn) < NavDistanceField.Unreachable;
    }

    private bool BuildRandomCircuit(MapCourseSource.PreparedMap map, int targetLegs,
        bool useSharedEpisodeRoute, RoutePlan plan, out Vector3 spawn)
    {
        spawn = Vector3.Zero;
        targetLegs = Math.Max(3, targetLegs);
        int anchorCount = map.Anchors.Count;
        if (anchorCount < 3)
            return false;

        // Retry with fresh starting anchors so a dead-end leg NEVER leaves the circuit with < 3 valid legs.
        for (int outerTry = 0; outerTry < 24; outerTry++)
        {
            plan.Clear();
            Vector3 startSpawn = Vector3.Zero;
            Vector3 firstTarget = Vector3.Zero;
            NavDistanceField? firstField = null;

            if (outerTry == 0 && useSharedEpisodeRoute)
            {
                (Vector3 rawSpawn, Vector3 rawTarget, NavDistanceField rawField) = DrawAgentRoute(
                    0, useSharedEpisodeRoute: true, null, null);
                if (TryValidateCircuitPoint(map.Field, rawSpawn, out Vector3 s0)
                    && TryValidateCircuitPoint(map.Field, rawTarget, out Vector3 t0))
                {
                    NavDistanceField f0 = _mapSource!.GetOrBuildCachedDistanceField(map.Field, t0);
                    float d0 = f0.DistanceAt(s0);
                    if (f0.ReachedSpans >= 32 && d0 >= 300f && d0 < NavDistanceField.Unreachable)
                    {
                        startSpawn = s0;
                        firstTarget = t0;
                        firstField = f0;
                    }
                }
            }

            if (firstField is null)
            {
                int seedOff = _rng.Next(anchorCount);
                for (int i = 0; i < anchorCount && firstField is null; i++)
                {
                    Vector3 rawS = map.Anchors[(seedOff + i) % anchorCount];
                    if (!TryValidateCircuitPoint(map.Field, rawS, out Vector3 sCand)) continue;

                    int tOff = _rng.Next(anchorCount);
                    for (int j = 0; j < Math.Min(anchorCount, 32); j++)
                    {
                        Vector3 rawT = map.Anchors[(tOff + j) % anchorCount];
                        if ((rawT - sCand).LengthSquared() < 400f * 400f) continue;
                        if (!TryValidateCircuitPoint(map.Field, rawT, out Vector3 tCand)) continue;
                        NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(map.Field, tCand);
                        float d = df.DistanceAt(sCand);
                        if (df.ReachedSpans >= 32 && d >= 500f && d <= 2600f && d < NavDistanceField.Unreachable)
                        {
                            startSpawn = sCand;
                            firstTarget = tCand;
                            firstField = df;
                            break;
                        }
                    }
                }
            }

            if (firstField is null)
                continue;

            plan.AddLeg(new RouteLeg(firstTarget, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), firstField);
            Vector3 cursor = firstTarget;

            for (int leg = 1; leg < targetLegs; leg++)
            {
                bool found = false;
                int scanOff = _rng.Next(anchorCount);

                // Pass 0: preferred medium leg length [500..2600 qu]; Pass 1: wider valid leg [250..4500 qu].
                for (int pass = 0; pass < 2 && !found; pass++)
                {
                    float minSep = pass == 0 ? 450f : 256f;
                    float minD = pass == 0 ? 500f : 250f;
                    float maxD = pass == 0 ? 2600f : 4500f;

                    for (int i = 0; i < anchorCount; i++)
                    {
                        Vector3 rawCand = map.Anchors[(scanOff + i) % anchorCount];
                        if ((rawCand - cursor).LengthSquared() < minSep * minSep) continue;
                        if (!TryValidateCircuitPoint(map.Field, rawCand, out Vector3 cand)) continue;
                        if ((cand - cursor).LengthSquared() < minSep * minSep) continue;

                        NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(map.Field, cand);
                        if (df.ReachedSpans < 32) continue;
                        float d = df.DistanceAt(cursor);
                        if (d >= minD && d <= maxD && d < NavDistanceField.Unreachable)
                        {
                            plan.AddLeg(new RouteLeg(cand, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), df);
                            cursor = cand;
                            found = true;
                            break;
                        }
                    }
                }

                if (!found) break;
            }

            if (plan.Count >= 3)
            {
                spawn = startSpawn;
                return true;
            }
        }

        plan.Clear();
        return false;
    }

    // ---- S12 ArrivalHold ----

    private void SetupStage12ArrivalHoldAgent(Agent a, bool useSharedEpisodeRoute)
    {
        MapCourseSource.PreparedMap map = _currentMap!;
        Vector3 bestSpawn = Vector3.Zero;
        Vector3 bestStop = Vector3.Zero;
        NavDistanceField? bestStopDist = null;
        Vector3 bestRelease = Vector3.Zero;
        NavDistanceField? bestReleaseDist = null;

        // Validate stop post with real player-hull + solid-floor collision AND verify a finite release
        // return route from the settled stop origin (Astra #1, #2). Redraw up to 16 times if invalid.
        for (int routeAttempt = 0; routeAttempt < 16; routeAttempt++)
        {
            (Vector3 spawn, Vector3 stopTarget, NavDistanceField stopDist) = DrawAgentRoute(
                a.Index, useSharedEpisodeRoute && routeAttempt == 0, a.DistBuffer, a.NextBuffer);

            Vector3 settledStop = stopTarget;
            if (Api.Services is not null)
            {
                Vector3 probe = stopTarget;
                if (map.Field.TrySampleBelow(stopTarget + new Vector3(0f, 0f, 48f), out FloorSpan span))
                    probe = new Vector3(stopTarget.X, stopTarget.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
                if (!TryValidatePlayerHullAndFloor(probe, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                        null, out settledStop))
                {
                    if (!TryValidatePlayerHullAndFloor(stopTarget, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                            null, out settledStop))
                        continue;
                }
                // Reject stop posts on harmful surfaces.
                if (map.Field.TrySampleBelow(settledStop + new Vector3(0f, 0f, 16f), out FloorSpan stopUnder)
                    && ((NavContent)stopUnder.Content & NavContent.Harmful) != 0)
                    continue;
            }
            else if (map.Field.TrySampleBelow(stopTarget + new Vector3(0f, 0f, 48f), out FloorSpan span))
            {
                settledStop = new Vector3(stopTarget.X, stopTarget.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
            }

            NavDistanceField settledStopDist = _mapSource!.GetOrBuildCachedDistanceField(map.Field, settledStop);
            if (settledStopDist.DistanceAt(spawn) >= NavDistanceField.Unreachable)
                continue;

            // Find a verified finite release target from the settled stop origin (prefer 500..1800 qu,
            // fallback to any finite reachable anchor or spawn — NEVER accept Unreachable).
            Vector3 releaseTarget = Vector3.Zero;
            NavDistanceField? releaseDist = null;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                Vector3 cand = map.Anchors[_rng.Next(map.Anchors.Count)];
                if (!MapCourseSource.TargetIsTouchable(map.Field, cand)) continue;
                NavDistanceField df = _mapSource.GetOrBuildCachedDistanceField(map.Field, cand);
                float d = df.DistanceAt(settledStop);
                if (d >= 500f && d <= 1800f && d < NavDistanceField.Unreachable)
                {
                    releaseTarget = cand;
                    releaseDist = df;
                    break;
                }
            }
            if (releaseDist is null)
            {
                NavDistanceField spawnDf = _mapSource.GetOrBuildCachedDistanceField(map.Field, spawn);
                if (spawnDf.DistanceAt(settledStop) < NavDistanceField.Unreachable)
                {
                    releaseTarget = spawn;
                    releaseDist = spawnDf;
                }
                else
                {
                    // Scan anchors for any finite reachable release target from settledStop.
                    for (int ai = 0; ai < map.Anchors.Count; ai++)
                    {
                        Vector3 cand = map.Anchors[ai];
                        if ((cand - settledStop).LengthSquared() < 256f * 256f) continue;
                        NavDistanceField df = _mapSource.GetOrBuildCachedDistanceField(map.Field, cand);
                        if (df.DistanceAt(settledStop) < NavDistanceField.Unreachable)
                        {
                            releaseTarget = cand;
                            releaseDist = df;
                            break;
                        }
                    }
                }
            }

            if (releaseDist is null)
                continue;

            bestSpawn = spawn;
            bestStop = settledStop;
            bestStopDist = settledStopDist;
            bestRelease = releaseTarget;
            bestReleaseDist = releaseDist;
            break;
        }

        if (bestStopDist is null || bestReleaseDist is null)
        {
            (Vector3 spawn, Vector3 stopTarget, NavDistanceField stopDist) = DrawAgentRoute(
                a.Index, useSharedEpisodeRoute, a.DistBuffer, a.NextBuffer);
            bestSpawn = spawn;
            bestStop = stopTarget;
            bestStopDist = stopDist;
            bestRelease = spawn;
            bestReleaseDist = _mapSource!.GetOrBuildCachedDistanceField(map.Field, spawn);
        }

        a.Spawn = bestSpawn;
        a.StopTarget = bestStop;
        a.StopDistance = bestStopDist;
        a.ReleaseTarget = bestRelease;
        a.ReleaseDistance = bestReleaseDist;
        a.Target = bestStop;
        a.Distance = bestStopDist;
        a.NextDistance = null; // Stop objective never looks past the stop post.

        a.Phase = HoldPhase.Approach;
        a.ApproachUrgency = _evalPolicy is null ? 0.7f + (float)_rng.NextDouble() * 0.3f : 0.85f;
        a.Urgency = a.ApproachUrgency;
        a.StopAtGoal = true;
        a.ArrivalMode = ArrivalSemantic.Stop;
        a.DwellDuration = _evalPolicy is null ? 2.0f + (float)_rng.NextDouble() * 3.0f : 3.0f;
        a.DwellGraceRemaining = 0.35f;
        a.DwellAccumulated = 0f;
        a.DwellCalmRewardSeconds = 0f;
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
            ct.LateralSign = 1f;

            ct.Player.Health = 500f;
            ct.Player.MaxHealth = 500f;
            ct.Player.DeadState = DeadFlag.No;
            ct.Player.Flags &= ~EntFlags.NoTarget;
            if (ct.Player.Mins == Vector3.Zero && ct.Player.Maxs == Vector3.Zero)
            {
                ct.Player.Mins = SpawnSystem.PlayerMins;
                ct.Player.Maxs = SpawnSystem.PlayerMaxs;
            }
            if (ct.Player.ViewOfs == Vector3.Zero)
                ct.Player.ViewOfs = new Vector3(0f, 0f, 24f);

            if (Weapons.ByName("blaster") is { } blaster)
            {
                ct.Player.OwnedWeaponSet.Add(blaster);
                Inventory.SwitchWeapon(ct.Player, blaster);
                WeaponSlotState st = ct.Player.WeaponState(new WeaponSlot(0));
                st.CurrentWeaponId = blaster.RegistryId;
                st.SwitchWeaponId = blaster.RegistryId;
                st.State = WeaponFireState.Ready;
            }

            if (wantS10Defender && learner.CtfEnemyFlag is { } eFlag)
            {
                ct.Kind = CombatScenarioKind.ReturnFire;
                ct.Player.Team = learner.CtfEnemyTeam;
                ct.LateralAxis = Vector3.UnitY;
                ct.Speed = 220f;
                ct.Revealed = true;
                if (!TryFindValidDummySpot(ct.Player, learner, eFlag.HomeOrigin, learner.Player.Origin,
                        180f, 360f, requireLos: false, out Vector3 defSpot)
                    || !PlaceAtSpawn(ct.Player, defSpot, learner.Player.Origin))
                {
                    throw new InvalidOperationException(
                        $"Stage 10 failed to place defender dummy on valid hull/floor near enemy flag on '{_world.MapName}'");
                }
                ct.Anchor = ct.Player.Origin;
            }
            else
            {
                ct.Kind = learner.CombatKind;
                ct.Player.Team = 0;
                ct.Revealed = ct.Kind != CombatScenarioKind.WeaponHandoff;
                if (!ct.Revealed)
                    ct.Player.Flags |= EntFlags.NoTarget;

                bool placedDummy = false;
                for (int pairTry = 0; pairTry < 16 && !placedDummy; pairTry++)
                {
                    if (pairTry > 0)
                    {
                        // Retry a fresh valid learner route/spawn if the prior corner had no valid hull+LOS dummy spot.
                        AssignAgentRouteAndEpisodeParams(learner, useSharedEpisodeRoute: false);
                        FinalizeAgentPlacementAndState(learner);
                        ct.Kind = learner.CombatKind;
                        ct.Revealed = ct.Kind != CombatScenarioKind.WeaponHandoff;
                        ct.Player.Flags &= ~EntFlags.NoTarget;
                        if (!ct.Revealed)
                            ct.Player.Flags |= EntFlags.NoTarget;
                    }

                    Vector3 routeMid = learner.Distance.PointAlongRoute(learner.Player.Origin, 420f);
                    if (TryFindValidDummySpot(ct.Player, learner, routeMid, learner.Player.Origin,
                            220f, 520f, requireLos: ct.Revealed, out Vector3 spot)
                        && PlaceAtSpawn(ct.Player, spot, learner.Player.Origin))
                    {
                        // Re-verify unobstructed eye-to-eye LOS from the final settled origins when visible.
                        if (!ct.Revealed || HasClearEyeAndCenterLos(learner.Player, ct.Player))
                        {
                            ct.Anchor = ct.Player.Origin;
                            placedDummy = true;
                        }
                    }
                }

                if (!placedDummy)
                    throw new InvalidOperationException(
                        $"Stage 9 failed to find valid non-solid/LOS dummy placement after 16 anchor pairs on '{_world.MapName}'");

                Vector3 toTarget = ct.Anchor - learner.Player.Origin;
                toTarget.Z = 0f;
                Vector3 fwd = toTarget.LengthSquared() > 1f ? Vector3.Normalize(toTarget) : Vector3.UnitX;
                ct.LateralAxis = new Vector3(-fwd.Y, fwd.X, 0f);
                ct.OccludedOffset = ct.LateralAxis * 220f;
                ct.Speed = ct.Kind == CombatScenarioKind.Crossing
                    ? 180f + (float)_rng.NextDouble() * 200f
                    : 240f;
            }
        }
    }

    /// <summary>
    /// Validate that a candidate 3D origin accepts a full player hull without <c>StartSolid</c> and settles
    /// onto a standable solid floor (<c>Fraction &lt; 1 &amp;&amp; PlaneNormal.Z &gt; 0.7</c>).
    /// </summary>
    public static bool TryValidatePlayerHullAndFloor(Vector3 candidate, Vector3 mins, Vector3 maxs,
        Entity? ignore, out Vector3 settledOrigin)
    {
        settledOrigin = candidate;
        Vector3 start = candidate + new Vector3(0f, 0f, 8f);
        Vector3 end = candidate - new Vector3(0f, 0f, 128f);
        TraceResult tr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, ignore);
        if (tr.StartSolid)
            tr = Api.Trace.Trace(candidate, mins, maxs, end, MoveFilter.NoMonsters, ignore);
        if (tr.StartSolid || tr.AllSolid || tr.Fraction >= 1f || tr.PlaneNormal.Z <= 0.7f)
            return false;

        TraceResult overlap = Api.Trace.Trace(tr.EndPos, mins, maxs, tr.EndPos, MoveFilter.NoMonsters, ignore);
        if (overlap.StartSolid || overlap.AllSolid)
            return false;

        settledOrigin = tr.EndPos;
        return true;
    }

    private static bool HasClearEyeAndCenterLos(Player viewer, Player target)
    {
        Vector3 viewerEye = viewer.Origin + (viewer.ViewOfs != Vector3.Zero ? viewer.ViewOfs : new Vector3(0f, 0f, 24f));
        Vector3 targetEye = target.Origin + (target.ViewOfs != Vector3.Zero ? target.ViewOfs : new Vector3(0f, 0f, 24f));
        Vector3 mins = target.Mins != Vector3.Zero ? target.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = target.Maxs != Vector3.Zero ? target.Maxs : SpawnSystem.PlayerMaxs;
        Vector3 targetCenter = target.Origin + (mins + maxs) * 0.5f;

        if (!Api.Trace.CheckPvs(viewerEye, targetCenter))
            return false;

        TraceResult eyeTr = Api.Trace.Trace(viewerEye, Vector3.Zero, Vector3.Zero, targetEye, MoveFilter.NoMonsters, null);
        if (eyeTr.Fraction < 0.999f)
            return false;

        TraceResult centerTr = Api.Trace.Trace(viewerEye, Vector3.Zero, Vector3.Zero, targetCenter, MoveFilter.NoMonsters, null);
        return centerTr.Fraction >= 0.999f;
    }

    private bool TryValidateDummySpot(Player dummy, Vector3 candidate, Vector3 viewerOrigin,
        Vector3 viewerEyeOfs, bool requireLos, out Vector3 settledOrigin)
    {
        Vector3 mins = dummy.Mins != Vector3.Zero ? dummy.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = dummy.Maxs != Vector3.Zero ? dummy.Maxs : SpawnSystem.PlayerMaxs;
        if (!TryValidatePlayerHullAndFloor(candidate, mins, maxs, dummy, out settledOrigin))
            return false;

        // Avoid spawning on top of or overlapping the learner hull.
        if ((settledOrigin - viewerOrigin).LengthSquared() < 96f * 96f)
            return false;

        if (_field.TrySampleBelow(settledOrigin, out FloorSpan under)
            && ((NavContent)under.Content & NavContent.Harmful) != 0)
            return false;

        if (!requireLos)
            return true;

        Vector3 viewerEye = viewerOrigin + (viewerEyeOfs != Vector3.Zero ? viewerEyeOfs : new Vector3(0f, 0f, 24f));
        Vector3 dummyEye = settledOrigin + (dummy.ViewOfs != Vector3.Zero ? dummy.ViewOfs : new Vector3(0f, 0f, 24f));
        Vector3 dummyCenter = settledOrigin + (mins + maxs) * 0.5f;

        if (!Api.Trace.CheckPvs(viewerEye, dummyCenter))
            return false;

        TraceResult eyeTr = Api.Trace.Trace(viewerEye, Vector3.Zero, Vector3.Zero, dummyEye, MoveFilter.NoMonsters, null);
        if (eyeTr.Fraction < 0.999f)
            return false;

        TraceResult centerTr = Api.Trace.Trace(viewerEye, Vector3.Zero, Vector3.Zero, dummyCenter, MoveFilter.NoMonsters, null);
        return centerTr.Fraction >= 0.999f;
    }

    private bool TryFindValidDummySpot(Player dummy, Agent learner, Vector3 near, Vector3 viewerOrigin,
        float minDist, float maxDist, bool requireLos, out Vector3 validOrigin)
    {
        validOrigin = Vector3.Zero;
        Vector3 viewerEyeOfs = learner.Player.ViewOfs;
        Vector3 routeDir = near - viewerOrigin;
        routeDir.Z = 0f;
        float baseYaw = routeDir.LengthSquared() > 1f
            ? MathF.Atan2(routeDir.Y, routeDir.X)
            : 0f;

        // Tier 1: 12 bearings around `near` at randomized radii in [minDist, maxDist].
        const int tier1Bearings = 12;
        int start = _rng.Next(tier1Bearings);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int b = 0; b < tier1Bearings; b++)
            {
                float ang = baseYaw + ((start + b) % tier1Bearings) * (MathF.Tau / tier1Bearings);
                float rad = pass == 0
                    ? minDist + (float)_rng.NextDouble() * MathF.Max(1f, maxDist - minDist)
                    : minDist * 0.65f + (float)_rng.NextDouble() * MathF.Max(1f, minDist * 0.6f);
                Vector3 probe = near + new Vector3(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad, 32f);
                if (!_field.TrySampleBelow(probe, out FloorSpan span)) continue;
                Vector3 cand = new(probe.X, probe.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
                if (TryValidateDummySpot(dummy, cand, viewerOrigin, viewerEyeOfs, requireLos, out validOrigin))
                    return true;
            }
        }

        // Tier 2: sample directly along the learner's route (plus slight lateral offsets).
        ReadOnlySpan<float> routeDists = stackalloc float[] { 220f, 300f, 380f, 460f, 160f, 560f, 640f };
        ReadOnlySpan<float> latOffsets = stackalloc float[] { 0f, 64f, -64f, 128f, -128f };
        Vector3 fwdDir = routeDir.LengthSquared() > 1f ? Vector3.Normalize(routeDir) : Vector3.UnitX;
        Vector3 latDir = new(-fwdDir.Y, fwdDir.X, 0f);
        for (int di = 0; di < routeDists.Length; di++)
        {
            Vector3 onRoute = learner.Distance.PointAlongRoute(viewerOrigin, routeDists[di]);
            for (int li = 0; li < latOffsets.Length; li++)
            {
                Vector3 probe = onRoute + latDir * latOffsets[li] + new Vector3(0f, 0f, 32f);
                if (!_field.TrySampleBelow(probe, out FloorSpan span)) continue;
                Vector3 cand = new(probe.X, probe.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
                if (TryValidateDummySpot(dummy, cand, viewerOrigin, viewerEyeOfs, requireLos, out validOrigin))
                    return true;
            }
        }

        // Tier 3: radial ring directly around the learner's settled origin.
        ReadOnlySpan<float> ringRadii = stackalloc float[] { 192f, 288f, 384f, 144f, 512f };
        const int ringAngles = 16;
        int ringStart = _rng.Next(ringAngles);
        for (int ri = 0; ri < ringRadii.Length; ri++)
        {
            float rad = ringRadii[ri];
            for (int a = 0; a < ringAngles; a++)
            {
                float ang = baseYaw + ((ringStart + a) % ringAngles) * (MathF.Tau / ringAngles);
                Vector3 probe = viewerOrigin + new Vector3(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad, 32f);
                if (!_field.TrySampleBelow(probe, out FloorSpan span)) continue;
                Vector3 cand = new(probe.X, probe.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
                if (TryValidateDummySpot(dummy, cand, viewerOrigin, viewerEyeOfs, requireLos, out validOrigin))
                    return true;
            }
        }

        // Tier 4: scan map anchors within combat sightline range.
        if (_currentMap is not null && _currentMap.Anchors.Count > 0)
        {
            int n = _currentMap.Anchors.Count;
            int offset = _rng.Next(n);
            for (int i = 0; i < n; i++)
            {
                Vector3 anchor = _currentMap.Anchors[(offset + i) % n];
                float d2 = (anchor - viewerOrigin).LengthSquared();
                if (d2 < 128f * 128f || (requireLos && d2 > 1400f * 1400f)) continue;
                if (TryValidateDummySpot(dummy, anchor, viewerOrigin, viewerEyeOfs, requireLos, out validOrigin))
                    return true;
            }
        }

        return false;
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

            // WeaponHandoff scenario: reveal the enemy into verified hull+floor+LOS after 20 steps so
            // an active movement-weapon commit gets preempted cleanly mid-route.
            if (ct.Kind == CombatScenarioKind.WeaponHandoff && !ct.Revealed && ct.AssignedLearner.Step >= 20)
            {
                Vector3 learnerPos = ct.AssignedLearner.Player.Origin;
                Vector3 ahead = ct.AssignedLearner.Distance.PointAlongRoute(learnerPos, 340f);
                if (TryFindValidDummySpot(ct.Player, ct.AssignedLearner, ahead, learnerPos,
                        180f, 360f, requireLos: true, out Vector3 spot)
                    && PlaceAtSpawn(ct.Player, spot, learnerPos)
                    && HasClearEyeAndCenterLos(ct.AssignedLearner.Player, ct.Player))
                {
                    ct.Anchor = ct.Player.Origin;
                    ct.Revealed = true;
                    ct.Player.Flags &= ~EntFlags.NoTarget;
                }
            }
        }
    }

    private bool IsSafeDummyMoveDir(Player bot, Vector3 dirUnit, float probeDist = 64f)
    {
        if (dirUnit.LengthSquared() < 1e-4f) return false;
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        Vector3 start = bot.Origin + new Vector3(0f, 0f, 16f);
        Vector3 end = start + dirUnit * probeDist;

        TraceResult wallTr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        if (wallTr.StartSolid || wallTr.AllSolid || wallTr.Fraction < 0.95f)
            return false;

        TraceResult floorTr = Api.Trace.Trace(wallTr.EndPos, mins, maxs,
            wallTr.EndPos - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, bot);
        if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
            return false;

        if (_field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
            && ((NavContent)under.Content & NavContent.Harmful) != 0)
            return false;

        return true;
    }

    private MovementInput DriveCombatTarget(CombatTarget ct, Player bot, float dt, float now)
    {
        Player learner = ct.AssignedLearner.Player;
        Vector3 toLearner = (learner.Origin + learner.ViewOfs) - (bot.Origin + bot.ViewOfs);
        Vector3 lookAng = toLearner.LengthSquared() > 1f
            ? QMath.VecToAngles(QMath.Normalize(toLearner))
            : bot.ViewAngles;
        // Finding #3: VecToAngles returns unsigned [0, 360) pitch (315 deg for -45 deg below); normalize
        // to signed [-180, 180] before negating so targets below aim DOWN (+45 deg), never ceiling-locked (-85 deg).
        lookAng.X = Math.Clamp(-QMath.NormalizeSignedAngle(lookAng.X), -85f, 85f);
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
                float periodSign = ((int)(elapsed / 1.25f) & 1) == 0 ? 1f : -1f;
                Vector3 dir = ct.LateralAxis * (periodSign * ct.LateralSign);
                if (IsSafeDummyMoveDir(bot, dir))
                {
                    wishWorld = dir * ct.Speed;
                }
                else if (IsSafeDummyMoveDir(bot, -dir))
                {
                    ct.LateralSign = -ct.LateralSign;
                    wishWorld = -dir * ct.Speed;
                }
                break;
            }

            case CombatScenarioKind.ChaseRetreat:
            {
                // Maintain ~280..480 qu distance: pursue when far, back off when close (wall/floor checked).
                float d = new Vector2(toLearner.X, toLearner.Y).Length();
                Vector3 horiz = d > 1f ? new Vector3(toLearner.X / d, toLearner.Y / d, 0f) : Vector3.UnitX;
                Vector3 wantDir = Vector3.Zero;
                if (d > 420f) wantDir = horiz;
                else if (d < 220f) wantDir = -horiz;
                if (wantDir != Vector3.Zero && IsSafeDummyMoveDir(bot, wantDir))
                    wishWorld = wantDir * ct.Speed;
                break;
            }

            case CombatScenarioKind.Occlusion:
            {
                bool hide = ((int)(elapsed / 1.6f) & 1) == 1;
                Vector3 desired = hide ? ct.Anchor + ct.OccludedOffset : ct.Anchor;
                Vector3 diff = desired - bot.Origin;
                diff.Z = 0f;
                if (diff.LengthSquared() > 32f * 32f)
                {
                    Vector3 moveDir = Vector3.Normalize(diff);
                    if (IsSafeDummyMoveDir(bot, moveDir))
                        wishWorld = moveDir * ct.Speed;
                }
                break;
            }

            case CombatScenarioKind.ReturnFire:
            {
                float periodSign = ((int)(elapsed / 1.5f) & 1) == 0 ? 1f : -1f;
                Vector3 dir = ct.LateralAxis * (periodSign * ct.LateralSign);
                if (IsSafeDummyMoveDir(bot, dir))
                {
                    wishWorld = dir * 160f;
                }
                else if (IsSafeDummyMoveDir(bot, -dir))
                {
                    ct.LateralSign = -ct.LateralSign;
                    wishWorld = -dir * 160f;
                }

                // Periodic legitimate blaster return-fire (every ~0.85 s) gated on unobstructed eye-to-eye LOS.
                if (ct.Revealed && !learner.IsDead && now - ct.LastFireTime >= 0.85f)
                {
                    float dist = toLearner.Length();
                    if (dist < 1400f)
                    {
                        Vector3 botEye = bot.Origin + bot.ViewOfs;
                        Vector3 learnerEye = learner.Origin + learner.ViewOfs;
                        TraceResult losTr = Api.Trace.Trace(botEye, Vector3.Zero, Vector3.Zero, learnerEye,
                            MoveFilter.NoMonsters, bot);
                        if (losTr.Fraction >= 0.999f)
                        {
                            attack = true;
                            ct.LastFireTime = now;
                        }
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
            intent.GoalEntity = a.CtfIsCarrying ? a.CtfHomeFlag?.Entity : a.CtfEnemyFlag?.Entity;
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

    private void PrepareWave7Decision(Agent a)
    {
        if (a.Brain.ScenarioDestinationProvider is null)
            return;
        if (a.Player.IsDead || a.Player.IsFreed || a.Done)
        {
            a.Brain.ClearFrozenScenarioDecision();
            return;
        }
        a.Brain.PrepareScenarioDecision(_world.Time);
    }

    private MoveIntent BuildWave7ObservationIntent(Agent a)
    {
        // Consume the exact frozen authoritative MoveIntent prepared by PrepareWave7Decision (Finding #2).
        if (a.Brain.HasFrozenScenarioDecision)
            return a.Brain.FrozenScenarioIntent;

        // Fallback (e.g. terminal step or bot_neural_ctf_live_role without ScenarioDestinationProvider).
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
                ang.X = Math.Clamp(-QMath.NormalizeSignedAngle(ang.X), -90f, 90f);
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
        bool wasCarrying = a.CtfIsCarrying;
        bool isCarrying = ReferenceEquals(ctf.CarriedBy(p), a.CtfEnemyFlag);
        int curTeamCaps = ctf.GetTeamCaps(a.CtfTeam);
        int curPlayerCaps = ReadPlayerCtfCaps(p);

        // 1. Authoritative capture: credit ONLY when BOTH team score AND the controlled learner's own
        // CTF_CAPS score column incremented (never on another player's score or stale pickup latch).
        if (!isCarrying && curTeamCaps > a.CtfStartTeamCaps && curPlayerCaps > a.CtfStartPlayerCaps)
        {
            a.CtfIsCarrying = false;
            _ctfCaptures++;
            a.Arrived = true;
            a.Outcome = 1;
            a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
            float budgetLeft = MathF.Max(0f, 1f - a.Step / (float)_cfg.MaxSteps);
            terminal = true;
            return 25f + 30f * budgetLeft;
        }

        // 2. Pickup / re-acquisition transition (!wasCarrying -> isCarrying):
        // ALWAYS re-arm the return leg toward the home flag (even after a drop + re-pickup!), while
        // latching the +8 pickup bonus strictly once per pickup cycle so it is never farmable.
        if (!wasCarrying && isCarrying)
        {
            a.CtfIsCarrying = true;
            a.CtfPickedUp = true;
            if (!a.CtfPickupBonusAwarded)
            {
                a.CtfPickupBonusAwarded = true;
                _ctfPickups++;
                bonus += 8f;
            }

            Vector3 nextGoal = a.CtfHomeFlag.Status == FlagStatus.AtBase
                ? a.CtfHomeFlag.HomeOrigin
                : (a.CtfHomeFlag.Entity?.Origin ?? a.CtfHomeFlag.HomeOrigin);
            NavDistanceField nextField = a.CtfHomeFlag.Status == FlagStatus.AtBase && a.CtfHomeField is not null
                ? a.CtfHomeField
                : ResolveLiveCtfField(nextGoal, a.CtfHomeField);
            TransitionLegPreservingRecurrentState(a, nextGoal, nextField, nextLookahead: null);
            return bonus;
        }

        // 3. Continued carrying (wasCarrying && isCarrying): dynamically track home flag whether it is
        // displaced away from base OR returned back to HomeOrigin.
        if (isCarrying)
        {
            Vector3 desiredHome = a.CtfHomeFlag.Status == FlagStatus.AtBase
                ? a.CtfHomeFlag.HomeOrigin
                : (a.CtfHomeFlag.Entity?.Origin ?? a.CtfHomeFlag.HomeOrigin);
            if ((desiredHome - a.Target).LengthSquared() > 64f * 64f)
            {
                NavDistanceField homeField = a.CtfHomeFlag.Status == FlagStatus.AtBase && a.CtfHomeField is not null
                    ? a.CtfHomeField
                    : ResolveLiveCtfField(desiredHome, a.CtfHomeField);
                TransitionLegPreservingRecurrentState(a, desiredHome, homeField, nextLookahead: null);
            }
            return bonus;
        }

        // 4. Drop / loss transition (wasCarrying -> !isCarrying without capture), or enemy flag moved while chasing:
        // update live carrying state and route to the enemy flag's current location with home-flag lookahead.
        a.CtfIsCarrying = false;
        Vector3 desiredEnemy = a.CtfEnemyFlag.Status == FlagStatus.AtBase
            ? a.CtfEnemyFlag.HomeOrigin
            : (a.CtfEnemyFlag.Entity?.Origin ?? a.CtfEnemyFlag.HomeOrigin);
        if (wasCarrying || (desiredEnemy - a.Target).LengthSquared() > 64f * 64f)
        {
            NavDistanceField enemyField = a.CtfEnemyFlag.Status == FlagStatus.AtBase && a.CtfEnemyField is not null
                ? a.CtfEnemyField
                : ResolveLiveCtfField(desiredEnemy, a.CtfEnemyField);
            TransitionLegPreservingRecurrentState(a, desiredEnemy, enemyField, a.CtfHomeField);
        }

        return bonus;
    }

    private const float CircuitMaxStepDistSq = 256f * 256f;
    private const float CircuitMaxVerticalDelta = 48f;

    /// <summary>
    /// Per-tick swept Stage 11 checkpoint gate (Finding #6): tests each 1-tick subsegment while excluding
    /// teleport/warpzone discontinuities (<c>(cur - prev).LengthSquared() &gt; 256^2</c>), enforcing vertical
    /// floor proximity (<c>|z - cp.Z| &lt;= 48 qu</c>), and verifying unobstructed LOS (<c>Fraction &gt;= 0.99</c>)
    /// so walls, upper/lower floors, and teleporters never trigger phantom checkpoints.
    /// </summary>
    public static bool DidSweepReachCheckpoint(
        ReadOnlySpan<Vector3> tickOrigins,
        Vector3 checkpoint,
        float radius,
        Func<Vector3, Vector3, float>? traceLineFraction = null)
    {
        if (tickOrigins.Length == 0)
            return false;

        float radiusSq = radius * radius;

        bool PointReachesGate(Vector3 pt)
        {
            float dSq = (checkpoint - pt).LengthSquared();
            if (dSq > radiusSq)
                return false;
            if (MathF.Abs(pt.Z - checkpoint.Z) > CircuitMaxVerticalDelta)
                return false;
            if (dSq <= 4f)
                return true;

            float frac = traceLineFraction is not null
                ? traceLineFraction(pt, checkpoint)
                : TraceCheckpointLos(pt, checkpoint);
            return frac >= 0.99f;
        }

        if (tickOrigins.Length == 1)
            return PointReachesGate(tickOrigins[0]);

        for (int k = 0; k < tickOrigins.Length - 1; k++)
        {
            Vector3 segA = tickOrigins[k];
            Vector3 segB = tickOrigins[k + 1];

            // Teleport / warpzone discontinuity: NEVER sweep the straight chord across geometry!
            if ((segB - segA).LengthSquared() > CircuitMaxStepDistSq)
            {
                if (PointReachesGate(segA) || PointReachesGate(segB))
                    return true;
                continue;
            }

            // Clip segment to the vertical floor slab [cp.Z - 48, cp.Z + 48] BEFORE finding the closest
            // point so a segment that enters/leaves the slab isn't rejected just because its unrestricted
            // closest point sits outside ±48 qu (Astra #4).
            float zMin = checkpoint.Z - CircuitMaxVerticalDelta;
            float zMax = checkpoint.Z + CircuitMaxVerticalDelta;
            float dz = segB.Z - segA.Z;
            float tLo = 0f, tHi = 1f;
            if (MathF.Abs(dz) < 1e-6f)
            {
                if (segA.Z < zMin || segA.Z > zMax) continue;
            }
            else
            {
                float t0 = (zMin - segA.Z) / dz;
                float t1 = (zMax - segA.Z) / dz;
                if (t0 > t1) (t0, t1) = (t1, t0);
                tLo = MathF.Max(0f, t0);
                tHi = MathF.Min(1f, t1);
                if (tLo > tHi) continue;
            }

            Vector3 clipA = segA + (segB - segA) * tLo;
            Vector3 clipB = segA + (segB - segA) * tHi;
            Vector3 closest = ClosestPointOnSegment(checkpoint, clipA, clipB);
            if (PointReachesGate(closest) || PointReachesGate(clipA) || PointReachesGate(clipB))
                return true;
        }

        return false;
    }

    private static float TraceCheckpointLos(Vector3 pt, Vector3 checkpoint)
    {
        if (Api.Services is null)
            return 1f;
        TraceResult trOrigin = Api.Trace.Trace(pt, Vector3.Zero, Vector3.Zero, checkpoint, MoveFilter.NoMonsters, null);
        if (trOrigin.Fraction >= 0.99f)
            return trOrigin.Fraction;
        Vector3 eyeOffset = new(0f, 0f, 24f);
        TraceResult trEye = Api.Trace.Trace(pt + eyeOffset, Vector3.Zero, Vector3.Zero,
            checkpoint + eyeOffset, MoveFilter.NoMonsters, null);
        return MathF.Max(trOrigin.Fraction, trEye.Fraction);
    }

    private float EvaluateStage11Circuit(Agent a, out bool terminal)
    {
        terminal = false;
        if (a.Plan is null || !a.Plan.HasCurrent)
            return 0f;

        RouteLeg cur = a.Plan.Current;
        float radius = cur.AcceptRadius > 0f ? cur.AcceptRadius : ArriveRadius;
        ReadOnlySpan<Vector3> trail = a.TickOriginCount > 0
            ? a.TickOrigins.AsSpan(0, a.TickOriginCount)
            : stackalloc Vector3[] { a.PrevOrigin, a.Player.Origin };
        if (!DidSweepReachCheckpoint(trail, cur.GoalPos, radius))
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

    /// <summary>
    /// Probe up to 8 horizontal angles (45 deg steps) with a 160 qu player-hull sweep and downward floor
    /// checks (<c>Fraction &lt; 1 &amp;&amp; PlaneNormal.Z &gt; 0.7</c>) so Stage 12's 200 qu/s displacement
    /// impulse never pushes the bot off a ledge, into a wall, or into void/hazards (Finding #7).
    /// </summary>
    public static bool TryFindSafeDisplacementDirection(Player p, NavField? field, float baseAngle,
        out Vector3 safeDir)
    {
        safeDir = Vector3.Zero;
        if (Api.Services is null)
            return false;

        Vector3 mins = p.Mins != Vector3.Zero ? p.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = p.Maxs != Vector3.Zero ? p.Maxs : SpawnSystem.PlayerMaxs;
        Vector3 start = p.Origin + new Vector3(0f, 0f, 16f);

        const float probeDist = 160f;
        for (int k = 0; k < 8; k++)
        {
            float ang = baseAngle + k * (MathF.PI * 0.25f);
            var dir = new Vector3(MathF.Cos(ang), MathF.Sin(ang), 0f);
            Vector3 end = start + dir * probeDist;

            TraceResult horizTr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, p);
            if (horizTr.StartSolid || horizTr.AllSolid || horizTr.Fraction < 0.99f)
                continue;

            // Verify continuous solid standable non-harmful floor along the ENTIRE [0..160] path in
            // 24-qu increments so narrow pits/gaps inside the first 80 qu cannot be stepped over (Astra #3).
            bool floorOk = true;
            for (float d = 24f; d <= probeDist + 0.1f; d += 24f)
            {
                float distSample = MathF.Min(d, probeDist);
                Vector3 sample = start + dir * distSample;
                TraceResult floorTr = Api.Trace.Trace(sample, mins, maxs,
                    sample - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, p);
                if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                {
                    floorOk = false;
                    break;
                }
                if (field is not null && field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                    && ((NavContent)under.Content & NavContent.Harmful) != 0)
                {
                    floorOk = false;
                    break;
                }
            }

            if (floorOk)
            {
                safeDir = dir;
                return true;
            }
        }

        return false;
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
            if (horizDist <= brakeDist && dz <= BotBrain.SettleMaxVerticalDelta)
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

            if (horizDist <= BotBrain.SettleInnerRadius && dz <= BotBrain.SettleMaxVerticalDelta && p.OnGround)
            {
                a.Phase = HoldPhase.Dwell;
                a.DwellGraceRemaining = 0.35f;
                a.Urgency = 0f;
                a.ArrivalMode = ArrivalSemantic.Hold;
            }
            return r;
        }

        // Phase == HoldPhase.Dwell (Potential distance-progress reward is strictly disabled in EvaluateWave7Reward)
        a.StopAtGoal = true;

        // Optional gentle physical displacement recovery trial (~25% of training episodes, once midway):
        // probe up to 8 candidate angles with 160 qu hull + solid floor check; skip if no safe direction exists.
        if (a.DisplacementStep > 0 && !a.DisplacementApplied && a.DwellAccumulated >= a.DwellDuration * 0.45f)
        {
            a.DisplacementApplied = true;
            if (TryFindSafeDisplacementDirection(p, _field, (float)(_rng.NextDouble() * Math.Tau), out Vector3 safeDir))
                p.Velocity += safeDir * 200f;
        }

        if (horizDist > BotBrain.SettleExitRadius || dz > BotBrain.SettleMaxVerticalDelta)
        {
            // Displaced beyond 64 qu exit radius or vertical floor delta: temporarily restore recovery urgency
            // without resetting Dwell progress, and never award calm or progress reward outside inner radius.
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

        // Measured dwell window: calibrated Astra §5 dwell penalties + strictly bounded calm posture reward.
        // During unguarded training/eval, any jump command disqualifies dwell credit; during guarded eval
        // where BotBrain's settle guard suppressed the jump before Emit(), check the executed jump input.
        bool jumpActive = a.Brain.IsSettleGuardEngaged
            ? a.Brain.LastInput.ButtonJump
            : (act.Jump || a.Brain.LastInput.ButtonJump);
        bool neutralMove = a.Brain.IsSettleGuardEngaged
            ? a.Brain.LastInput.MoveValues == Vector3.Zero
            : (act.MoveForward == 0f && act.MoveRight == 0f);

        r -= 0.04f * MathF.Min(horizSpeed / 100f, 2f) * dtScale;
        r -= 0.02f * MathF.Min(horizDist / 32f, 2f) * dtScale;
        if (!neutralMove) r -= 0.015f * dtScale;
        if (act.Jump) r -= 0.06f * dtScale;
        if (a.PrevOnGround && !p.OnGround) r -= 0.25f; // actual unnecessary takeoff
        if (a.Brain.LastControlMode != NeuralControlMode.CombatTracking)
            r -= 0.01f * turnNorm * dtScale;

        // Finding #7: ONLY advance dwell time when the bot is actually calm inside SettleInnerRadius
        // on the same floor (dz <= 48 qu), slow (< 32 qu/s), grounded, and NOT jumping!
        bool dwellCalm = p.OnGround
            && horizDist <= BotBrain.SettleInnerRadius
            && dz <= BotBrain.SettleMaxVerticalDelta
            && horizSpeed < 32f
            && !jumpActive;

        // Bound total calm-posture reward strictly to DwellDuration (non-renewable; zero once DwellCompleted
        // or outside SettleInnerRadius).
        bool calmPosture = dwellCalm
            && horizSpeed < BotBrain.SettleSpeedThreshold
            && neutralMove;
        if (!a.DwellCompleted && calmPosture && a.DwellCalmRewardSeconds < a.DwellDuration)
        {
            float creditDt = MathF.Min(stepDt, a.DwellDuration - a.DwellCalmRewardSeconds);
            a.DwellCalmRewardSeconds += creditDt;
            r += 0.025f * (creditDt / ReferenceDecisionDt);
        }

        if (!a.DwellCompleted && dwellCalm)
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

    private static Vector3 ClosestPointOnSegment(Vector3 point, Vector3 segA, Vector3 segB)
    {
        Vector3 ab = segB - segA;
        float abLenSq = ab.LengthSquared();
        if (abLenSq < 1e-6f)
            return segA;
        float t = Math.Clamp(Vector3.Dot(point - segA, ab) / abLenSq, 0f, 1f);
        return segA + ab * t;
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
