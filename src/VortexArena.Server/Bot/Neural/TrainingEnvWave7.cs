using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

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

    /// <summary>Wave 11 R1 S10 CTF training start category.</summary>
    public enum CtfStartKind : byte
    {
        Ordinary = 0,
        ReturnLeg = 1,
        HazardApproach = 2,
    }

    /// <summary>Wave 11 R5 S12 ArrivalHold training start category.</summary>
    public enum S12StartKind : byte
    {
        Ordinary = 0,
        RingBrake = 1,
        HighSpeedGrounded = 2,
        HighSpeedAirborne = 3,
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
        long GuardSuppressedCount,
        long GuardEngagedThinks,
        long DwellCompletions,
        long CombatShotsFired,
        long CombatHits,
        double CombatDamageDealt,
        long CtfPickups,
        long CtfCaptures,
        long CircuitCheckpoints,
        long CircuitCompletions,
        float CheckpointSpeedRetention,
        long CheckpointSpeedRetentionSamples,
        double TotalSimSeconds,
        long DwellCommandedJumps,
        long DwellContactLosses,
        long GuardEarlyBrakes,
        double PitchUp60Pct,
        double PitchDown60Pct,
        double GazeSlipP50,
        double GazeSlipP90,
        double Spin360PerMin,
        double YawRateP95,
        long CameraTicks,
        long GazeTicks,
        long YawRateTicks,
        double XySpeedMean,
        double XySpeedP90,
        double FrictionTicksPerHop,
        double ZeroLossHopPct,
        long SpeedTicks,
        long HopCount,
        long FreeTraversalCameraTicks,
        long ExpertCombatCameraTicks,
        long MovementWeaponCameraTicks,
        long BrakingCameraTicks,
        long SettledHoldCameraTicks,
        double CheckpointSpeedRetentionSum = 0.0,
        double PctPitchExtreme = double.NaN,
        double YawJerkDegS2 = double.NaN,
        double YawJerkDegS3 = double.NaN,
        double YawAccelP99 = double.NaN,
        double OrdSpeedMean = double.NaN,
        double OrdSpeedP90 = double.NaN,
        long OrdSpeedTicks = 0,
        double StrafeAccelEff = double.NaN,
        long StrafeEffTicks = 0,
        long RecoveryEvents = 0,
        double RecoveryMaxSeconds = 0.0,
        long RecoveryExceeded075 = 0,
        long HandoffRecoveryCameraTicks = 0,
        double DrillLaunchSpeedMean = double.NaN,
        double DrillFirstLandSpeedMean = double.NaN,
        double Drill3sSpeedMean = double.NaN,
        double Drill5sSpeedMean = double.NaN,
        double MeanCaptureSeconds = 0,
        double AllExtremePitchPct = 0,
        double UnprovokedSkyPct = 0,
        double AllYawReversalsPerSecond = 0,
        double AllPitchReversalsPerSecond = 0,
        double AllYawJerkRms = 0,
        double AllPitchJerkRms = 0)
    {
        /// <summary>Backward-compatible alias for <see cref="GuardSuppressedCount"/>.</summary>
        public long GuardInterventions => GuardSuppressedCount;
    }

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
        public int ViewSampleCount;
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
        public long GuardEngagedThinksAtStart;

        // Shared arrival semantic for BuildWave7ScenarioIntent.
        public ArrivalSemantic ArrivalMode;

        // S9 CombatTraversal.
        public CombatScenarioKind CombatKind;
        public bool S9HardRoute;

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
        public bool CtfStartCarrying;
        public CtfStartKind CtfStart;
        public bool CtfPickupBonusAwarded;
        public int CtfStartTeamCaps;
        public int CtfStartPlayerCaps;

        // S11 WaypointCircuits (timestamped ±250 ms pre/post checkpoint speed median tracking).
        public RoutePlan? Plan;
        public bool CircuitIsHardDraw;
        public readonly float[] RecentSpeedTimes = new float[32];
        public readonly float[] RecentSpeedValues = new float[32];
        public int RecentSpeedCount;
        public int RecentSpeedCursor;
        public bool PendingCkptActive;
        public float PendingCkptCrossTime;
        public float PendingCkptPreMedian;
        public readonly float[] PendingCkptPostValues = new float[32];
        public int PendingCkptPostCount;

        // S12 ArrivalHold.
        public HoldPhase Phase;
        public S12StartKind S12Start;
        public Vector3 S12InitialVelocity;
        public float S12InitialLiftZ;
        public float ApproachUrgency = 0.85f;
        public Vector3 StopTarget;
        public NavDistanceField? StopDistance;
        public Vector3 ReleaseTarget;
        public NavDistanceField? ReleaseDistance;
        public float DwellDuration = 3f;
        public float DwellCalmSpeedLimit = 12f;
        public int S12Tier = 2;
        public float DwellGraceRemaining;
        public float DwellAccumulated;
        public float DwellH;
        public float DwellHPrev;
        public float S12InwardH;
        public float S12ReleaseH;
        public float S12ReleaseStartDist;
        public bool DwellReachedTargetInStep;
        public bool HadMeasuredDwellTickThisStep;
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
    private long _guardEngagedThinks;
    private long _dwellCompletions;

    // ---- Stage 12 training-only progressive calm ramp (rolling 100-attempt window per tier) ----
    private const int S12RampWindowSize = 100;
    private const int S12RampPromoteThreshold = 70;
    private int _s12RampTier;
    private readonly byte[] _s12RampWindow = new byte[S12RampWindowSize];
    private int _s12RampWindowCount;
    private int _s12RampWindowCursor;
    private int _s12RampWindowSuccesses;

    private long _combatShotsFired;
    private long _combatHits;
    private double _combatDamageDealt;
    private bool _combatTelemetryAttached;

    private long _ctfPickups;
    private long _ctfCaptures;
    private double _captureSeconds;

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
        _guardEngagedThinks = 0;
        _dwellCompletions = 0;
        _combatShotsFired = 0;
        _combatHits = 0;
        _combatDamageDealt = 0;
        _ctfPickups = 0;
        _ctfCaptures = 0;
        _captureSeconds = 0;
        _circuitCheckpoints = 0;
        _circuitCompletions = 0;
        _ckptSpeedRetentionSum = 0;
        _ckptSpeedRetentionCount = 0;
        CadenceConsumptions = 0;
        CadenceMismatches = 0;
        ClearTickTelemetry();
        for (int i = 0; i < _agents.Count; i++)
        {
            if (_agents[i].Brain is null) continue;
            _agents[i].GuardInterventionsAtStart = _agents[i].Brain.SettleGuardInterventions;
            _agents[i].GuardEngagedThinksAtStart = _agents[i].Brain.SettleGuardEngagedThinks;
            _agents[i].GuardEarlyBrakesAtStart = _agents[i].Brain.SettleGuardEarlyBrakes;
        }
    }

    private void FlushAgentGuardCounters(Agent a)
    {
        if (a.Brain is null) return;
        long supDelta = Math.Max(0, a.Brain.SettleGuardInterventions - a.GuardInterventionsAtStart);
        long engDelta = Math.Max(0, a.Brain.SettleGuardEngagedThinks - a.GuardEngagedThinksAtStart);
        long earlyDelta = Math.Max(0, a.Brain.SettleGuardEarlyBrakes - a.GuardEarlyBrakesAtStart);
        _guardInterventions += supDelta;
        _guardEngagedThinks += engDelta;
        _guardEarlyBrakes += earlyDelta;
        a.GuardInterventionsAtStart = a.Brain.SettleGuardInterventions;
        a.GuardEngagedThinksAtStart = a.Brain.SettleGuardEngagedThinks;
        a.GuardEarlyBrakesAtStart = a.Brain.SettleGuardEarlyBrakes;
    }

    private void FlushAllAgentGuardCounters()
    {
        for (int i = 0; i < _agents.Count; i++)
            FlushAgentGuardCounters(_agents[i]);
    }

    /// <summary>Snapshot cumulative smoothness, combat, CTF, circuit, camera, and speed telemetry.</summary>
    public TelemetrySnapshot GetTelemetry()
    {
        long liveSupDelta = 0;
        long liveEngDelta = 0;
        long liveEarlyDelta = 0;
        for (int i = 0; i < _agents.Count; i++)
        {
            if (_agents[i].Brain is null) continue;
            liveSupDelta += Math.Max(0, _agents[i].Brain.SettleGuardInterventions - _agents[i].GuardInterventionsAtStart);
            liveEngDelta += Math.Max(0, _agents[i].Brain.SettleGuardEngagedThinks - _agents[i].GuardEngagedThinksAtStart);
            liveEarlyDelta += Math.Max(0, _agents[i].Brain.SettleGuardEarlyBrakes - _agents[i].GuardEarlyBrakesAtStart);
        }

        return new TelemetrySnapshot(
            DwellTakeoffs: _dwellTakeoffs,
            DwellSeconds: _dwellSeconds,
            DwellSpeedP95: Percentile(_dwellSpeedSamples, 0.95f),
            AngularJerkP95: Percentile(_angularJerkSamples, 0.95f),
            MoveReversalsPerSec: _totalSimSeconds > 1e-6 ? _moveReversals / _totalSimSeconds : 0.0,
            GuardSuppressedCount: _guardInterventions + liveSupDelta,
            GuardEngagedThinks: _guardEngagedThinks + liveEngDelta,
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
            CheckpointSpeedRetentionSamples: _ckptSpeedRetentionCount,
            TotalSimSeconds: _totalSimSeconds,
            DwellCommandedJumps: _dwellCommandedJumps,
            DwellContactLosses: _dwellContactLosses,
            GuardEarlyBrakes: _guardEarlyBrakes + liveEarlyDelta,
            PitchUp60Pct: _cameraAll.PitchUp60Pct,
            PitchDown60Pct: _cameraAll.PitchDown60Pct,
            GazeSlipP50: _cameraAll.GazeSlipPercentile(0.50),
            GazeSlipP90: _cameraAll.GazeSlipPercentile(0.90),
            Spin360PerMin: _cameraAll.Spin360PerMin,
            YawRateP95: _cameraAll.YawRatePercentile(0.95),
            CameraTicks: _cameraAll.Ticks,
            GazeTicks: _cameraAll.GazeTicks,
            YawRateTicks: _cameraAll.YawRateTicks,
            XySpeedMean: _xySpeedTicks > 0 ? _xySpeedSum / _xySpeedTicks : double.NaN,
            XySpeedP90: XySpeedPercentile(0.90),
            FrictionTicksPerHop: _hopCount > 0 ? _hopFrictionTicksSum / (double)_hopCount : double.NaN,
            ZeroLossHopPct: _hopCount > 0 ? 100.0 * _zeroLossHops / _hopCount : double.NaN,
            SpeedTicks: _xySpeedTicks,
            HopCount: _hopCount,
            FreeTraversalCameraTicks: _cameraByOwner[(int)CameraOwnership.FreeTraversal].Ticks,
            ExpertCombatCameraTicks: _cameraByOwner[(int)CameraOwnership.ExpertCombat].Ticks,
            MovementWeaponCameraTicks: _cameraByOwner[(int)CameraOwnership.MovementWeapon].Ticks,
            BrakingCameraTicks: _cameraByOwner[(int)CameraOwnership.Braking].Ticks,
            SettledHoldCameraTicks: _cameraByOwner[(int)CameraOwnership.SettledHold].Ticks,
            CheckpointSpeedRetentionSum: _ckptSpeedRetentionSum,
            PctPitchExtreme: (_cameraByOwner[(int)CameraOwnership.FreeTraversal].Ticks > 0
                ? _cameraByOwner[(int)CameraOwnership.FreeTraversal] : _cameraAll).PctPitchExtreme,
            YawJerkDegS2: (_cameraByOwner[(int)CameraOwnership.FreeTraversal].Ticks > 0
                ? _cameraByOwner[(int)CameraOwnership.FreeTraversal] : _cameraAll).YawJerkDegS2,
            YawJerkDegS3: (_cameraByOwner[(int)CameraOwnership.FreeTraversal].Ticks > 0
                ? _cameraByOwner[(int)CameraOwnership.FreeTraversal] : _cameraAll).YawJerkDegS3,
            YawAccelP99: (_cameraByOwner[(int)CameraOwnership.FreeTraversal].Ticks > 0
                ? _cameraByOwner[(int)CameraOwnership.FreeTraversal] : _cameraAll).YawAccelPercentile(0.99),
            OrdSpeedMean: _ordSpeedTicks > 0 ? _ordSpeedSum / _ordSpeedTicks : double.NaN,
            OrdSpeedP90: OrdSpeedPercentile(0.90),
            OrdSpeedTicks: _ordSpeedTicks,
            StrafeAccelEff: _strafeRefGainSum > 1e-6 ? _strafeGainSum / _strafeRefGainSum : double.NaN,
            StrafeEffTicks: _strafeEffTicks,
            RecoveryEvents: _recoveryEvents,
            RecoveryMaxSeconds: _recoveryMaxDuration,
            RecoveryExceeded075: _recoveryExceeded075,
            HandoffRecoveryCameraTicks: _cameraByOwner[(int)CameraOwnership.HandoffRecovery].Ticks,
            DrillLaunchSpeedMean: _drillLaunchCount > 0 ? _drillLaunchSum / _drillLaunchCount : double.NaN,
            DrillFirstLandSpeedMean: _drillFirstLandCount > 0 ? _drillFirstLandSum / _drillFirstLandCount : double.NaN,
            Drill3sSpeedMean: _drill3sCount > 0 ? _drill3sSum / _drill3sCount : double.NaN,
            Drill5sSpeedMean: _drill5sCount > 0 ? _drill5sSum / _drill5sCount : double.NaN,
            MeanCaptureSeconds: _captureSeconds / Math.Max(1, _ctfCaptures),
            AllExtremePitchPct: _cameraAll.Ticks > 0 ? _cameraAll.PctPitchExtreme : 0,
            UnprovokedSkyPct: 100.0 * _mouse.SkyTicks / Math.Max(1, _cameraAll.Ticks),
            AllYawReversalsPerSecond: _mouse.YawReversals / Math.Max(1e-6, _cameraAll.EligibleSeconds),
            AllPitchReversalsPerSecond: _mouse.PitchReversals / Math.Max(1e-6, _cameraAll.EligibleSeconds),
            AllYawJerkRms: _mouse.YawRms,
            AllPitchJerkRms: _mouse.PitchRms);
    }

    /// <summary>True when Stage 12's training-only progressive calm ramp is enabled.</summary>
    private bool IsS12RampEnabled()
        => _evalPolicy is null && !_cfg.BenchMode && ReadTrainingCvar("bot_neural_s12_ramp", 1f) != 0f;

    /// <summary>Current effective Stage 12 calm ramp tier (0, 1, or 2; always 2 in eval/bench or when ramp=0).</summary>
    public int S12RampTier => IsS12RampEnabled() ? _s12RampTier : 2;

    /// <summary>Rolling-window sample count for the active Stage 12 calm ramp tier (for tests).</summary>
    public int S12RampWindowCount => _s12RampWindowCount;

    /// <summary>Rolling-window raw dwell completions for the active Stage 12 calm ramp tier (for tests).</summary>
    public int S12RampWindowSuccesses => _s12RampWindowSuccesses;

    private void RecordS12RampAttempt(bool rawDwellCompleted)
    {
        if (!IsS12RampEnabled() || _s12RampTier >= 2)
            return;

        byte val = (byte)(rawDwellCompleted ? 1 : 0);
        if (_s12RampWindowCount < S12RampWindowSize)
        {
            _s12RampWindow[_s12RampWindowCursor] = val;
            _s12RampWindowSuccesses += val;
            _s12RampWindowCount++;
            _s12RampWindowCursor = (_s12RampWindowCursor + 1) % S12RampWindowSize;
        }
        else
        {
            _s12RampWindowSuccesses -= _s12RampWindow[_s12RampWindowCursor];
            _s12RampWindow[_s12RampWindowCursor] = val;
            _s12RampWindowSuccesses += val;
            _s12RampWindowCursor = (_s12RampWindowCursor + 1) % S12RampWindowSize;
        }

        if (_s12RampWindowCount >= S12RampWindowSize && _s12RampWindowSuccesses >= S12RampPromoteThreshold)
        {
            _s12RampTier++;
            Array.Clear(_s12RampWindow);
            _s12RampWindowCount = 0;
            _s12RampWindowCursor = 0;
            _s12RampWindowSuccesses = 0;
            Log?.Invoke($"[s12-ramp] promoted to tier {_s12RampTier}");
        }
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

    /// <summary>Configured Stage 12 calm horizontal speed limit (qu/s) for agent <paramref name="index"/> (for tests).</summary>
    public float AgentDwellCalmSpeedLimit(int index) => _agents[index].DwellCalmSpeedLimit;

    /// <summary>Stage 12 episode dwell high-water mark H in [0, 1] for agent <paramref name="index"/> (for tests).</summary>
    public float AgentDwellHighWater(int index) => _agents[index].DwellH;

    /// <summary>Stage 12 episode inward-settling high-water mark in [0, 1] for agent <paramref name="index"/> (for tests).</summary>
    public float AgentS12InwardHighWater(int index) => _agents[index].S12InwardH;

    /// <summary>Stage 12 post-dwell release progress high-water mark in [0, 1] for agent <paramref name="index"/> (for tests).</summary>
    public float AgentS12ReleaseHighWater(int index) => _agents[index].S12ReleaseH;

    /// <summary>Stage 12 remaining dwell grace window (seconds) for agent <paramref name="index"/> (for tests).</summary>
    public float AgentDwellGraceRemaining(int index) => _agents[index].DwellGraceRemaining;

    /// <summary>Stage 12 release target for agent <paramref name="index"/> (for tests).</summary>
    public Vector3 AgentReleaseTarget(int index) => _agents[index].ReleaseTarget;

    /// <summary>Current StopAtGoal flag for agent <paramref name="index"/> (for tests).</summary>
    public bool AgentStopAtGoal(int index) => _agents[index].StopAtGoal;

    /// <summary>Current urgency for agent <paramref name="index"/> (for tests).</summary>
    public float AgentUrgency(int index) => _agents[index].Urgency;

    /// <summary>Current corridor near/far targets for agent <paramref name="index"/> (for tests).</summary>
    public (Vector3 Near, Vector3 Far) AgentCorridor(int index) => (_agents[index].CorridorNear, _agents[index].CorridorFar);

    /// <summary>Whether agent <paramref name="index"/> has picked up the enemy flag in S10 (for tests).</summary>
    public bool AgentCtfPickedUp(int index) => _agents[index].CtfPickedUp;

    /// <summary>Whether agent <paramref name="index"/> is currently carrying the enemy flag in S10 (for tests).</summary>
    public bool AgentCtfIsCarrying(int index) => _agents[index].CtfIsCarrying;

    /// <summary>Wave 11 R1 S10 CTF start kind assigned to agent <paramref name="index"/> (for tests).</summary>
    public CtfStartKind AgentCtfStartKind(int index) => _agents[index].CtfStart;

    /// <summary>Wave 11 R3 whether agent <paramref name="index"/> received a difficult S11 training circuit (for tests).</summary>
    public bool AgentCircuitIsHardDraw(int index) => _agents[index].CircuitIsHardDraw;

    /// <summary>Wave 11 R5 S12 ArrivalHold start kind assigned to agent <paramref name="index"/> (for tests).</summary>
    public S12StartKind AgentS12StartKind(int index) => _agents[index].S12Start;

    /// <summary>Wave 11 R7 whether agent <paramref name="index"/> received a vertically separated/obstructed S9 training draw (for tests).</summary>
    public bool AgentS9HardRoute(int index) => _agents[index].S9HardRoute;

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
        if (_cfg.Stage is CourseGenerator.Stage.CombatTraversal or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera)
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
        if (_cfg.Stage is CourseGenerator.Stage.CombatTraversal or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera)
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

        if (Stage == CourseGenerator.Stage.SpeedCorridor)
        {
            // Strip even the spawn loadout, including the default Blaster.
            for (int i = 0; i < NeuralObservation.MovementWeapons.Length; i++)
            {
                if (NeuralObservation.MovementWeaponAt(i) is not { } weapon) continue;
                p.OwnedWeaponSet.Remove(weapon);
                if (weapon.AmmoType != ResourceType.None) p.SetResource(weapon.AmmoType, 0);
                if (p.ActiveWeaponId == weapon.RegistryId) p.ActiveWeaponId = -1;
                if (p.SwitchWeaponId == weapon.RegistryId) p.SwitchWeaponId = -1;
            }
        }
        else if (a.WeaponPermit)
            GrantMovementWeapons(p);
    }

    private void ResetWave7AgentTracking(Agent a)
    {
        // Flush any accumulated guard counters before resetting baseline snapshots.
        FlushAgentGuardCounters(a);

        a.ViewSampleCount = 0;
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
        a.PendingCkptActive = false;
        a.PendingCkptCrossTime = 0f;
        a.PendingCkptPreMedian = 0f;
        a.PendingCkptPostCount = 0;
        a.CtfPickedUp = false;
        a.CtfIsCarrying = false;
        a.CtfStartCarrying = false;
        a.CtfStart = CtfStartKind.Ordinary;
        a.CtfPickupBonusAwarded = false;
        a.CtfStartTeamCaps = 0;
        a.CtfStartPlayerCaps = 0;
        a.S9HardRoute = false;
        a.CircuitIsHardDraw = false;
        a.Phase = HoldPhase.Approach;
        a.S12Start = S12StartKind.Ordinary;
        a.S12InitialVelocity = Vector3.Zero;
        a.S12InitialLiftZ = 0f;
        a.DwellCompleted = false;
        a.DwellAccumulated = 0f;
        a.DwellH = 0f;
        a.DwellHPrev = 0f;
        a.S12InwardH = 0f;
        a.S12ReleaseH = 0f;
        a.S12ReleaseStartDist = 0f;
        a.DwellReachedTargetInStep = false;
        a.HadMeasuredDwellTickThisStep = false;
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
            case CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera:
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
        Random rng = ActiveScenarioRng;
        a.S9HardRoute = false;
        Vector3 spawn, target;
        NavDistanceField dist;

        // Wave 11 R7 (training-only, strictly OFF in BenchMode & eval): allocate 25% of S9 training draws
        // to combat encounters on vertically separated (>= 144 qu) or sightline-obstructed routes while
        // keeping expert aim ownership, current damage credit, and route progress primary.
        bool wantHardS9 = _replayForcedHardSubtype.HasValue
            ? _replayForcedHardSubtype.Value == ReplayHardSubtype.S9VerticalOrObstructed
            : (IsTrainingCurriculumActive && rng.NextDouble() < 0.25);

        if (IsTrainingCurriculumActive && _currentMap is not null && wantHardS9
            && TryDrawVerticallySeparatedOrObstructedS9Route(_currentMap, a.DistBuffer, a.NextBuffer,
                out spawn, out target, out dist))
        {
            a.S9HardRoute = true;
        }
        else
        {
            (spawn, target, dist) = DrawAgentRoute(
                a.Index, useSharedEpisodeRoute, a.DistBuffer, a.NextBuffer);
        }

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
        a.Urgency = _evalPolicy is null ? 0.65f + (float)rng.NextDouble() * 0.35f : 1f;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.StopAtGoal = false;

        // Weighted draw matching Astra S9 shares: 25%, 25%, 15%, 15%, 10%, 10%.
        double roll = rng.NextDouble();
        a.CombatKind = roll < 0.25 ? CombatScenarioKind.Stationary
            : roll < 0.50 ? CombatScenarioKind.Crossing
            : roll < 0.65 ? CombatScenarioKind.ChaseRetreat
            : roll < 0.80 ? CombatScenarioKind.Occlusion
            : roll < 0.90 ? CombatScenarioKind.ReturnFire
            : CombatScenarioKind.WeaponHandoff;
    }

    private bool TryDrawVerticallySeparatedOrObstructedS9Route(MapCourseSource.PreparedMap map,
        float[]? distBuf, int[]? nextBuf, out Vector3 spawn, out Vector3 target, out NavDistanceField dist)
    {
        spawn = Vector3.Zero;
        target = Vector3.Zero;
        dist = null!;

        int n = map.Anchors.Count;
        if (n < 2 || _mapSource is null)
            return false;

        Vector3 eyeOffset = new(0f, 0f, 24f);
        for (int attempt = 0; attempt < 16; attempt++)
        {
            Vector3 tCand = map.Anchors[ActiveScenarioRng.Next(n)];
            if (!MapCourseSource.TargetIsTouchable(map.Field, tCand)) continue;
            NavDistanceField df = _mapSource.GetOrBuildCachedDistanceField(map.Field, tCand);
            if (df.ReachedSpans < 32) continue;

            for (int pick = 0; pick < 20; pick++)
            {
                Vector3 sCand = map.Anchors[ActiveScenarioRng.Next(n)];
                float d = df.DistanceAt(sCand);
                if (d >= NavDistanceField.Unreachable || d < 700f || d > 3000f) continue;

                bool verticallySeparated = MathF.Abs(tCand.Z - sCand.Z) >= 144f;
                if (!verticallySeparated)
                {
                    float minZ = sCand.Z, maxZ = sCand.Z;
                    Vector3 cur = sCand;
                    for (int step = 0; step < 32; step++)
                    {
                        Vector3 nxt = df.PointAlongRoute(cur, 80f);
                        if ((nxt - cur).LengthSquared() < 1f) break;
                        if (nxt.Z < minZ) minZ = nxt.Z;
                        if (nxt.Z > maxZ) maxZ = nxt.Z;
                        if (maxZ - minZ >= 144f) { verticallySeparated = true; break; }
                        cur = nxt;
                    }
                }

                bool obstructed = false;
                if (!verticallySeparated && Api.Services is not null)
                {
                    TraceResult los = Api.Trace.Trace(sCand + eyeOffset, Vector3.Zero, Vector3.Zero,
                        tCand + eyeOffset, MoveFilter.NoMonsters, null);
                    obstructed = los.StartSolid || los.AllSolid || los.Fraction < 0.95f;
                }

                if (!verticallySeparated && !obstructed)
                    continue;

                spawn = sCand;
                target = tCand;
                dist = df.IsSharedImmutable ? df : df.DetachCopy(distBuf, nextBuf);
                return true;
            }
        }
        return false;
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

            string? ctfMapName = _mapSource.PickScheduledMap(EpisodeDrawRng);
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
            AttachDeathTelemetry();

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

            _dummyNet ??= PolicyNetwork.CreateUntrained(_obsSize, ActionSpace.Size);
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
        _world.Scores.ClearAll();
        VortexArena.Common.Gameplay.Scoring.GameScores.ClearAll(_world.Clients.Players);
        foreach (Player p in _world.Clients.Players)
        {
            p.GtCaptureShielded = false;
            p.GtNextTakeTime = 0f;
            p.ScoreFrags = 0;
            p.TriggerHurtTime = 0f;
            p.LastTeleportTime = 0f;
            p.LastGroundTime = 0f;
            p.JumpPadCount = 0;
        }
    }

    private void SetupStage10CtfAgent(Agent a)
    {
        if (_world.GameType is not Ctf ctf)
            throw new InvalidOperationException("Capture stages require GameWorld booted with gametype 'ctf'");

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
        a.CtfStartCarrying = false;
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

        Random rng = ActiveScenarioRng;
        Vector3 spawn = validSpawns[rng.Next(validSpawns.Count)];
        a.CtfStartCarrying = false;
        a.CtfStart = CtfStartKind.Ordinary;

        // Wave 10 F4 + Wave 11 R1 training-only S10 start mix (STRICTLY OFF in BenchMode & eval):
        // With Wave 11's bot_neural_ctf_return_start_chance=0.15 and default hazard_start_chance=0.25:
        // 60% ordinary starts, 15% return-leg hard starts, 25% validated hazard-approach starts
        // (320-700 qu upstream of void/lava/hostile-turret route segments; real flag state & capture rules).
        if (!TimedCapture && IsTrainingCurriculumActive)
        {
            if (_replayForcedHardSubtype.HasValue)
            {
                if (_replayForcedHardSubtype.Value == ReplayHardSubtype.S10ReturnLeg)
                {
                    if (TryFindCtfReturnApproachSpawn(_currentMap!, enemyFlag.HomeOrigin, enemyNavPos, homeFlag.HomeOrigin,
                            enemyField, homeField, out Vector3 nearEnemy))
                    {
                        spawn = nearEnemy;
                        a.CtfStartCarrying = true;
                        a.CtfStart = CtfStartKind.ReturnLeg;
                    }
                }
                else if (_replayForcedHardSubtype.Value == ReplayHardSubtype.S10HazardApproach)
                {
                    if (TryFindCtfHazardApproachSpawn(_currentMap!, learnerTeam, homeFlag.HomeOrigin, enemyFlag.HomeOrigin,
                            enemyField, homeField, true, out Vector3 hazardSpawn, out bool carryOnReturn))
                    {
                        spawn = hazardSpawn;
                        a.CtfStartCarrying = carryOnReturn;
                        a.CtfStart = CtfStartKind.HazardApproach;
                    }
                }
            }
            else
            {
                float returnStartChance = Math.Clamp(ReadTrainingCvar("bot_neural_ctf_return_start_chance", 0f), 0f, 1f);
                float hazardStartChance = Math.Clamp(
                    ReadTrainingCvar("bot_neural_ctf_hazard_start_chance", 0.25f), 0f, 1f - returnStartChance);
                double startRoll = rng.NextDouble();
                if (startRoll < returnStartChance)
                {
                    if (TryFindCtfReturnApproachSpawn(_currentMap!, enemyFlag.HomeOrigin, enemyNavPos, homeFlag.HomeOrigin,
                            enemyField, homeField, out Vector3 nearEnemy))
                    {
                        spawn = nearEnemy;
                        a.CtfStartCarrying = true;
                        a.CtfStart = CtfStartKind.ReturnLeg;
                    }
                }
                else if (startRoll < returnStartChance + hazardStartChance)
                {
                    bool allowCarryHazard = returnStartChance > 0f;
                    if (TryFindCtfHazardApproachSpawn(_currentMap!, learnerTeam, homeFlag.HomeOrigin, enemyFlag.HomeOrigin,
                            enemyField, homeField, allowCarryHazard, out Vector3 hazardSpawn, out bool carryOnReturn))
                    {
                        spawn = hazardSpawn;
                        a.CtfStartCarrying = carryOnReturn;
                        a.CtfStart = CtfStartKind.HazardApproach;
                    }
                }
            }
        }

        a.Spawn = spawn;
        a.Target = a.CtfStartCarrying ? homeFlag.HomeOrigin : enemyFlag.HomeOrigin;
        a.Distance = a.CtfStartCarrying ? a.CtfHomeField : a.CtfEnemyField;
        a.NextDistance = a.CtfStartCarrying ? null : a.CtfHomeField; // Composite cross-leg lookahead on outbound leg
        a.WeaponPermit = rng.NextDouble() < _cfg.WeaponChance;
        a.PermitFlipStep = -1;
        a.Urgency = _evalPolicy is null ? 0.85f + (float)rng.NextDouble() * 0.15f : 1f;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.StopAtGoal = false;
    }

    private void ArmStage10CtfReturnCarryIfRequested(Agent a)
    {
        if (!IsCaptureStage || !a.CtfStartCarrying)
            return;

        if (_world.GameType is Ctf ctf && a.CtfEnemyFlag is not null && a.CtfHomeFlag is not null)
        {
            if (a.CtfEnemyFlag.Status != FlagStatus.AtBase)
            {
                a.CtfEnemyFlag.ResetToBase();
                ctf.RespawnFlagEntity(a.CtfEnemyFlag);
                if (a.CtfEnemyFlag.Entity is not null)
                    a.CtfEnemyFlag.Entity.Origin = a.CtfEnemyFlag.HomeOrigin;
            }

            if (ctf.Pickup(a.Player, a.CtfEnemyFlag)
                && ReferenceEquals(ctf.CarriedBy(a.Player), a.CtfEnemyFlag))
            {
                a.CtfIsCarrying = true;
                a.CtfPickedUp = true;
                a.CtfPickupBonusAwarded = true; // no free +8 pickup reward on return-leg hard start
                a.CtfStartTeamCaps = ctf.GetTeamCaps(a.CtfTeam);
                a.CtfStartPlayerCaps = ReadPlayerCtfCaps(a.Player);
                a.Target = a.CtfHomeFlag.HomeOrigin;
                a.Distance = a.CtfHomeField!;
                a.NextDistance = null;
                return;
            }
        }

        // Defensive fallback if real CTF pickup failed: restore clean outbound leg.
        a.CtfStartCarrying = false;
        a.CtfIsCarrying = false;
        a.CtfPickedUp = false;
        a.CtfPickupBonusAwarded = false;
        if (a.CtfEnemyFlag is not null && a.CtfEnemyField is not null)
        {
            a.Target = a.CtfEnemyFlag.HomeOrigin;
            a.Distance = a.CtfEnemyField;
            a.NextDistance = a.CtfHomeField;
        }
    }

    private bool TryFindCtfReturnApproachSpawn(MapCourseSource.PreparedMap map, Vector3 enemyFlagOrigin,
        Vector3 enemyNavPos, Vector3 homeFlagOrigin,
        NavDistanceField enemyField, NavDistanceField homeField, out Vector3 settled)
    {
        settled = Vector3.Zero;
        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        bool IsValidReturnSpawn(Vector3 raw, out Vector3 s)
        {
            s = Vector3.Zero;
            if (!TryValidatePlayerHullAndFloor(raw, mins, maxs, null, out s))
                return false;
            if ((s - homeFlagOrigin).LengthSquared() < 384f * 384f)
                return false;
            if (_features is not null
                && (_features.TryFind(s, MapFeatureKind.Hurt, out _)
                    || _features.OverlapsHurtBox(s + mins, s + maxs)))
                return false;
            if (_field.TrySampleBelow(s, out FloorSpan under)
                && ((NavContent)under.Content & (NavContent.Harmful | NavContent.Lethal | NavContent.Void)) != 0)
                return false;
            float homeDist = homeField.DistanceAt(s);
            if (homeDist >= NavDistanceField.Unreachable || homeDist < 400f)
                return false;
            return enemyField.DistanceAt(s) < NavDistanceField.Unreachable;
        }

        // 1. Validated map anchors near the enemy flag ([96..640 qu]).
        int n = map.Anchors.Count;
        if (n > 0)
        {
            int off = ActiveScenarioRng.Next(n);
            for (int i = 0; i < n; i++)
            {
                Vector3 raw = map.Anchors[(off + i) % n];
                float d2 = (raw - enemyFlagOrigin).LengthSquared();
                if (d2 < 96f * 96f || d2 > 640f * 640f) continue;
                if (IsValidReturnSpawn(raw, out settled))
                    return true;
            }
        }

        // 2. Radial ring around enemyNavPos ([96..224 qu]) if no anchor fell near the enemy base.
        ReadOnlySpan<float> ringRadii = stackalloc float[] { 96f, 160f, 224f };
        const int bearings = 12;
        int startB = ActiveScenarioRng.Next(bearings);
        for (int ri = 0; ri < ringRadii.Length; ri++)
        {
            float rad = ringRadii[ri];
            for (int b = 0; b < bearings; b++)
            {
                float ang = ((startB + b) % bearings) * (MathF.Tau / bearings);
                Vector3 probe = enemyNavPos + new Vector3(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad, 32f);
                if (!_field.TrySampleBelow(probe, out FloorSpan span)) continue;
                Vector3 cand = new(probe.X, probe.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
                if (IsValidReturnSpawn(cand, out settled))
                    return true;
            }
        }

        // 3. Final fallback: enemyNavPos itself.
        return IsValidReturnSpawn(enemyNavPos, out settled);
    }

    private bool IsRouteSegmentHazardousCtf(Vector3 pt, int learnerTeam)
    {
        // 1. Direct or adjacent hurt trigger / void drop / lava / slime.
        if (_features is not null)
        {
            if (_features.TryFind(pt, MapFeatureKind.Hurt, out _)
                || _features.OverlapsHurtBox(pt + SpawnSystem.PlayerMins, pt + SpawnSystem.PlayerMaxs))
                return true;

            IReadOnlyList<MapFeature> allFeat = _features.All;
            for (int i = 0; i < allFeat.Count; i++)
            {
                MapFeature f = allFeat[i];
                if (f.Kind != MapFeatureKind.Hurt) continue;
                if (f.DistanceSquared(pt) <= 160f * 160f)
                    return true;
            }
        }

        float curFloor = _field.GroundHeight(pt, pt.Z);
        if (_field.TrySampleBelow(pt, out FloorSpan centerSpan)
            && centerSpan.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void))
            return true;

        ReadOnlySpan<float> dxs = stackalloc float[] { 1f, 0f, -1f, 0f };
        ReadOnlySpan<float> dys = stackalloc float[] { 0f, 1f, 0f, -1f };
        for (int d = 0; d < 4; d++)
        {
            for (int r = 0; r < 2; r++)
            {
                float lat = r == 0 ? 64f : 128f;
                var probe = new Vector3(pt.X + dxs[d] * lat, pt.Y + dys[d] * lat, pt.Z);
                if (!_field.TrySampleBelow(probe, out FloorSpan sp))
                    return true; // missing floor / void edge
                if (sp.Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void))
                    return true;
                if (curFloor - sp.FloorZ >= 192f)
                    return true; // sheer drop-off into pit/void
            }
        }

        if (Api.Services is not null)
        {
            int pc = Api.Trace.PointContents(pt)
                | Api.Trace.PointContents(new Vector3(pt.X, pt.Y, pt.Z + SpawnSystem.PlayerMins.Z + 4f));
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return true;

            // 2. Hostile team-relative turret sightline (e.g. courtfun turret_plasma).
            Vector3 eye = pt + new Vector3(0f, 0f, 24f);
            IReadOnlyList<Entity>? allEnts = Api.Entities.All;
            if (allEnts is not null)
            for (int i = 0; i < allEnts.Count; i++)
            {
                Entity head = allEnts[i];
                if (head.IsFreed || head.DeadState != DeadFlag.No || head.Health <= 0f) continue;
                if (head.ClassName.Length <= 7 || head.ClassName[0] != 't'
                    || !head.ClassName.StartsWith("turret_", StringComparison.Ordinal))
                    continue;
                if (learnerTeam > 0 && head.Team > 0f && (int)head.Team == learnerTeam)
                    continue;
                if (!TurretAI.TryGetState(head, out TurretState ts) || !ts.Active)
                    continue;

                Vector3 shotOrg = ts.ShotOrg != Vector3.Zero ? ts.ShotOrg : TurretAI.ShotOrigin(head);
                if ((eye - shotOrg).LengthSquared() > 2000f * 2000f)
                    continue;
                TraceResult los = Api.Trace.Trace(shotOrg, Vector3.Zero, Vector3.Zero, eye,
                    MoveFilter.NoMonsters, head);
                if (!los.StartSolid && !los.AllSolid && los.Fraction >= 0.99f)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Wave 11 R1 training-only S10 hazard-approach sampler: locates a hull/floor-validated safe spawn
    /// 320–700 qu upstream of a void, lava/slime, or hostile-turret route segment on eligible training maps.
    /// </summary>
    private bool TryFindCtfHazardApproachSpawn(MapCourseSource.PreparedMap map, int learnerTeam,
        Vector3 homeFlagOrigin, Vector3 enemyFlagOrigin,
        NavDistanceField enemyField, NavDistanceField homeField, bool allowCarryHazard,
        out Vector3 settled, out bool carryOnReturn)
    {
        settled = Vector3.Zero;
        carryOnReturn = false;

        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;

        bool TryValidateCandidate(Vector3 raw, bool carrying, out Vector3 s)
        {
            s = Vector3.Zero;
            NavDistanceField activeField = carrying ? homeField : enemyField;
            Vector3 activeGoal = carrying ? homeFlagOrigin : enemyFlagOrigin;

            if (!TryValidatePlayerHullAndFloor(raw, mins, maxs, null, out s))
                return false;
            if (!carrying
                && (s - homeFlagOrigin).LengthSquared() >= (s - enemyFlagOrigin).LengthSquared())
                return false;
            if ((s - activeGoal).LengthSquared() < 384f * 384f)
                return false;
            if (_features is not null
                && (_features.TryFind(s, MapFeatureKind.Hurt, out _)
                    || _features.OverlapsHurtBox(s + mins, s + maxs)))
                return false;
            if (_field.TrySampleBelow(s, out FloorSpan under)
                && (!under.Has(NavContent.Standable)
                    || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)))
                return false;

            float routeDist = activeField.DistanceAt(s);
            if (routeDist >= NavDistanceField.Unreachable || routeDist < 400f || routeDist > 3600f)
                return false;

            // Walk forward along the route: reject spawns that start directly inside a lethal/hurt tile,
            // and require a validated hazard segment at 320..700 qu downstream of the spawn.
            Vector3 cur = s;
            float walked = 0f;
            bool sawHazardInWindow = false;
            for (int step = 1; step <= 12; step++)
            {
                Vector3 next = activeField.PointAlongRoute(cur, 64f);
                float seg = (next - cur).Length();
                if (seg < 1f) break;
                walked += seg;
                cur = next;

                if (walked < 220f)
                {
                    if (_field.TrySampleBelow(cur, out FloorSpan earlySpan)
                        && earlySpan.Has(NavContent.Lethal | NavContent.Void))
                        return false;
                    continue;
                }

                if (walked >= 320f && walked <= 700f)
                {
                    if (IsRouteSegmentHazardousCtf(cur, learnerTeam))
                    {
                        sawHazardInWindow = true;
                        break;
                    }
                }
                else if (walked > 700f)
                {
                    break;
                }
            }

            return sawHazardInWindow;
        }

        // Choose whether to test carrying or outbound first (carrying only permitted when returnStartChance > 0).
        bool preferCarry = allowCarryHazard && ActiveScenarioRng.NextDouble() < 0.30;
        for (int legPass = 0; legPass < (allowCarryHazard ? 2 : 1); legPass++)
        {
            bool carrying = legPass == 0 ? preferCarry : !preferCarry;
            int n = map.Anchors.Count;
            if (n > 0)
            {
                int off = ActiveScenarioRng.Next(n);
                for (int i = 0; i < n; i++)
                {
                    if (TryValidateCandidate(map.Anchors[(off + i) % n], carrying, out settled))
                    {
                        carryOnReturn = carrying;
                        return true;
                    }
                }
            }

            // Secondary scan over reachable route spans if map anchors didn't sit in the 320..700 qu upstream band.
            NavDistanceField activeField = carrying ? homeField : enemyField;
            List<Vector3> spans = activeField.SpansInRange(450f, 2400f, limit: 256);
            if (spans.Count > 0)
            {
                int off = ActiveScenarioRng.Next(spans.Count);
                int maxChecks = Math.Min(spans.Count, 64);
                for (int i = 0; i < maxChecks; i++)
                {
                    if (TryValidateCandidate(spans[(off + i) % spans.Count], carrying, out settled))
                    {
                        carryOnReturn = carrying;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private NavDistanceField ResolveLiveCtfField(Vector3 goalPos, NavDistanceField? homeFallback)
    {
        if (TryResolveReachableFlagNavPoint(_field, goalPos, out _, out NavDistanceField df))
            return df;
        return homeFallback ?? _mapSource!.GetOrBuildCachedDistanceField(_field, goalPos);
    }

    // ---- S11 WaypointCircuits ----

    /// <summary>
    /// Returns true when the settled standing player hull [<paramref name="origin"/> + <paramref name="mins"/>,
    /// <paramref name="origin"/> + <paramref name="maxs"/>] overlaps any active live <c>trigger_hurt</c> volume.
    /// Mirrors <see cref="VortexArena.Engine.Simulation.TriggerTouch.Run"/>'s 1-qu areagrid expansion and
    /// <see cref="Triggers"/>'s <see cref="Entity.Active"/> / <see cref="MapMover.ExactTriggerTouch(Entity, Vector3, Vector3)"/>
    /// checks without per-call managed allocations.
    /// </summary>
    public static bool HullIntersectsActiveTriggerHurt(Vector3 origin, Vector3 mins, Vector3 maxs)
    {
        if (Api.Services is null)
            return false;

        Vector3 hullMin = origin + mins;
        Vector3 hullMax = origin + maxs;
        Vector3 areaMin = hullMin - Vector3.One;
        Vector3 areaMax = hullMax + Vector3.One;

        IReadOnlyList<Entity>? all = Api.Entities.All;
        if (all is not null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                Entity e = all[i];
                if (e is null || e.IsFreed) continue;
                if (e.Active != MapMover.ActiveActive) continue;
                if (!e.ClassName.StartsWith("trigger_hurt", StringComparison.Ordinal)) continue;
                if (IsActiveHurtVolumeOverlap(e, hullMin, hullMax, areaMin, areaMax))
                    return true;
            }
            return false;
        }

        foreach (Entity e in Api.Entities.FindByClass("trigger_hurt"))
        {
            if (e is null || e.IsFreed) continue;
            if (e.Active != MapMover.ActiveActive) continue;
            if (IsActiveHurtVolumeOverlap(e, hullMin, hullMax, areaMin, areaMax))
                return true;
        }
        return false;
    }

    private static bool IsActiveHurtVolumeOverlap(Entity hurt, Vector3 hullMin, Vector3 hullMax,
        Vector3 areaMin, Vector3 areaMax)
    {
        Vector3 hMin = hurt.AbsMin, hMax = hurt.AbsMax;
        if (hMin == hMax)
        {
            hMin = hurt.Origin + hurt.Mins;
            hMax = hurt.Origin + hurt.Maxs;
        }
        if (hMin == hMax)
            return false;
        if (!CollisionWorld.BoxesOverlap(areaMin, areaMax, hMin, hMax))
            return false;
        return MapMover.ExactTriggerTouch(hurt, hullMin, hullMax);
    }

    private void RecordCircuitLethalPlacementRejection()
    {
        RejectedCircuitLethalPlacements++;
        if (_mapSource is not null)
            _mapSource.RejectedLethalPlacement++;
    }

    private NavDistanceField GetCircuitDistanceField(NavField field, Vector3 target)
        => _mapSource is not null
            ? _mapSource.GetOrBuildCachedDistanceField(field, target)
            : NavDistanceField.Build(field, target);

    /// <summary>
    /// Validate a candidate Stage 11 circuit spawn or checkpoint anchor: grounds and clears the standing
    /// player hull, rejects harmful/lethal/void baked spans, rejects settled standing hulls intersecting any
    /// active live <c>trigger_hurt</c> volume (recording invalid-placement rejections separately), and confirms
    /// touchability on <paramref name="field"/>.
    /// </summary>
    public bool TryValidateCircuitPoint(NavField field, Vector3 raw, out Vector3 settled)
    {
        settled = raw;
        Vector3 probe = raw;
        if (field.TrySampleBelow(raw + new Vector3(0f, 0f, 48f), out FloorSpan span))
            probe = new Vector3(raw.X, raw.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);
        if (!TryValidatePlayerHullAndFloor(probe, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, null, out settled))
            return false;
        if (field.TrySampleBelow(settled, out FloorSpan under)
            && ((NavContent)under.Content & (NavContent.Harmful | NavContent.Lethal | NavContent.Void)) != 0)
            return false;
        if (HullIntersectsActiveTriggerHurt(settled, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs))
        {
            RecordCircuitLethalPlacementRejection();
            return false;
        }
        return MapCourseSource.TargetIsTouchable(field, settled);
    }

    /// <summary>Construct a verified difficult &gt;=3-leg circuit (exposed for deterministic regression tests).</summary>
    public bool TryBuildDifficultCircuit(MapCourseSource.PreparedMap map, int targetLegs,
        RoutePlan plan, out Vector3 spawn)
        => BuildDifficultCircuit(map, targetLegs, plan, out spawn);

    /// <summary>Construct a verified random &gt;=3-leg circuit (exposed for deterministic regression tests).</summary>
    public bool TryBuildRandomCircuit(MapCourseSource.PreparedMap map, int targetLegs,
        RoutePlan plan, out Vector3 spawn)
        => BuildRandomCircuit(map, targetLegs, useSharedEpisodeRoute: false, plan, out spawn);

    private void SetupStage11CircuitAgent(Agent a, bool useSharedEpisodeRoute)
    {
        MapCourseSource.PreparedMap map = _currentMap!;
        var plan = new RoutePlan();
        Vector3 spawn = _course.Spawn;
        a.CircuitIsHardDraw = false;

        Random rng = ActiveScenarioRng;
        // Wave 22 W22-F1 (training-only, strictly OFF in BenchMode & eval and when cvar=0):
        // Explicit verified route category targeting (50% ordinary, 20% long, 15% void-rim, 10% liquid-rim,
        // 5% constrained-climb) applied to Stage 11 WaypointCircuits legs with realized exposure tracking.
        bool built = false;
        a.HazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        a.RouteGeometryFlags = MapCourseSource.RouteGeometryFlags.None;
        a.PendingHazardStatRecord = false;
        a.RequestedHazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        a.HazardFellBackToOrdinary = false;

        bool forcedHardS11 = _replayForcedHardSubtype.HasValue
            && _replayForcedHardSubtype.Value == ReplayHardSubtype.S11HardCircuit;
        if (HazardCurriculumActive && !forcedHardS11)
        {
            MapCourseSource.HazardRouteCategory reqCat = _episodeHazardCategory;
            int w22Legs = 3 + rng.Next(3);
            if (reqCat is MapCourseSource.HazardRouteCategory.VoidRim
                or MapCourseSource.HazardRouteCategory.LiquidRim
                or MapCourseSource.HazardRouteCategory.ConstrainedClimb
                or MapCourseSource.HazardRouteCategory.Long)
            {
                if (BuildHazardCategoryCircuit(map, w22Legs, reqCat, useSharedEpisodeRoute, plan, out spawn,
                        out MapCourseSource.RouteGeometryFlags realizedFlags))
                {
                    built = true;
                    a.CircuitIsHardDraw = true;
                    a.HazardCategory = reqCat;
                    a.RouteGeometryFlags = realizedFlags;
                    a.RequestedHazardCategory = reqCat;
                    a.HazardFellBackToOrdinary = false;
                    a.PendingHazardStatRecord = true;
                }
            }
            if (!built)
            {
                int ordLegs = 3 + rng.Next(3);
                if (BuildRandomCircuit(map, ordLegs, useSharedEpisodeRoute, plan, out spawn))
                {
                    built = true;
                    TraceService wt = map.WorldTrace ??= new TraceService(map.World);
                    MapCourseSource.RouteGeometryFlags ordFlags = ComputeCircuitGeometryFlags(map.Field, plan, spawn, wt);
                    a.HazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
                    a.RouteGeometryFlags = ordFlags;
                    a.RequestedHazardCategory = reqCat;
                    a.HazardFellBackToOrdinary = reqCat != MapCourseSource.HazardRouteCategory.Ordinary;
                    a.PendingHazardStatRecord = true;
                }
            }
        }
        else if (IsTrainingCurriculumActive)
        {
            // Wave 11 R3 (training-only, strictly OFF in BenchMode & eval): allocate 30% of training circuits
            // to validated routes containing >= 160 qu elevation changes, water exits, or tight constrained turns,
            // including approach and departure legs while keeping the 96-qu swept checkpoint gate unchanged.
            bool wantHardCircuit;
            if (_replayForcedHardSubtype.HasValue)
            {
                wantHardCircuit = _replayForcedHardSubtype.Value == ReplayHardSubtype.S11HardCircuit;
            }
            else
            {
                float hardCircuitChance = Math.Clamp(ReadTrainingCvar("bot_neural_s11_hard_circuit_chance", 0.30f), 0f, 1f);
                wantHardCircuit = hardCircuitChance > 0f && rng.NextDouble() < hardCircuitChance;
            }
            if (wantHardCircuit)
            {
                int hardLegs = 3 + rng.Next(3);
                if (BuildDifficultCircuit(map, hardLegs, plan, out spawn))
                {
                    built = true;
                    a.CircuitIsHardDraw = true;
                }
            }
        }

        // Try Astra's verified stormkeep high-value item circuit on half of stormkeep episodes.
        if (!built && map.Name.Equals("stormkeep", StringComparison.OrdinalIgnoreCase) && (_episodeIndex & 1) == 0)
        {
            built = TryBuildFixedCircuit(map, StormkeepCircuitPoints, plan, out spawn);
        }

        if (!built)
        {
            int legs = 3 + rng.Next(3); // 3..5 ordered legs
            if (!BuildRandomCircuit(map, legs, useSharedEpisodeRoute, plan, out spawn))
                throw new InvalidOperationException(
                    $"Stage 11 failed to construct a verified >=3-leg circuit on map '{map.Name}'");
        }

        if (HazardCurriculumActive && !a.PendingHazardStatRecord)
        {
            TraceService wt = map.WorldTrace ??= new TraceService(map.World);
            MapCourseSource.RouteGeometryFlags fbFlags = ComputeCircuitGeometryFlags(map.Field, plan, spawn, wt);
            a.HazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
            a.RouteGeometryFlags = fbFlags;
            a.RequestedHazardCategory = _episodeHazardCategory;
            a.HazardFellBackToOrdinary = _episodeHazardCategory != MapCourseSource.HazardRouteCategory.Ordinary;
            // Forced replay tickets expose real geometry, but do not request a curriculum draw.
            a.PendingHazardStatRecord = !forcedHardS11;
        }

        a.Plan = plan;
        a.Spawn = spawn;
        a.Target = plan.Current.GoalPos;
        a.Distance = plan.CurrentField!;
        a.NextDistance = plan.LookaheadNextField;
        a.WeaponPermit = rng.NextDouble() < _cfg.WeaponChance;
        a.PermitFlipStep = -1;
        a.Urgency = _evalPolicy is null ? 0.7f + (float)rng.NextDouble() * 0.3f : 1f;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.StopAtGoal = false;
    }

    private MapCourseSource.RouteGeometryFlags ComputeCircuitGeometryFlags(
        NavField field, RoutePlan plan, Vector3 spawn, TraceService worldTrace)
    {
        MapCourseSource.RouteGeometryFlags combined = MapCourseSource.RouteGeometryFlags.None;
        Vector3 legStart = spawn;
        for (int i = 0; i < plan.Count; i++)
        {
            NavDistanceField? df = plan.FieldAt(i);
            if (df is not null)
            {
                var flags = MapCourseSource.AnalyzeRouteGeometry(field, df, legStart, worldTrace, _features);
                _currentMap?.Hazards?.RememberGoal(legStart, plan.Legs[i].GoalPos, flags);
                combined |= flags;
            }
            legStart = plan.Legs[i].GoalPos;
        }
        return combined;
    }

    private bool BuildHazardCategoryCircuit(
        MapCourseSource.PreparedMap map,
        int targetLegs,
        MapCourseSource.HazardRouteCategory category,
        bool useSharedEpisodeRoute,
        RoutePlan plan,
        out Vector3 spawn,
        out MapCourseSource.RouteGeometryFlags realizedFlags)
    {
        plan.Clear();
        spawn = Vector3.Zero;
        realizedFlags = MapCourseSource.RouteGeometryFlags.None;
        targetLegs = Math.Max(3, targetLegs);
        int anchorCount = map.Anchors.Count;
        if (anchorCount < 3)
            return false;

        TraceService wt = map.WorldTrace ??= new TraceService(map.World);
        bool isLong = category == MapCourseSource.HazardRouteCategory.Long;

        bool TryCompleteFromCoreLeg(Vector3 legStart, Vector3 legTarget, NavDistanceField legField,
            MapCourseSource.RouteGeometryFlags legFlags, out Vector3 outSpawn, out MapCourseSource.RouteGeometryFlags outFlags)
        {
            plan.Clear();
            outSpawn = legStart;
            outFlags = legFlags;
            plan.AddLeg(new RouteLeg(legTarget, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), legField);
            Vector3 cursor = legTarget;

            for (int leg = 1; leg < targetLegs; leg++)
            {
                bool found = false;
                int scanOff = ActiveScenarioRng.Next(anchorCount);
                for (int pass = 0; pass < 2 && !found; pass++)
                {
                    float minSep = pass == 0 ? 400f : 256f;
                    float minD = pass == 0 ? 450f : 250f;
                    float maxD = pass == 0 ? 2800f : 4500f;
                    for (int i = 0; i < anchorCount; i++)
                    {
                        Vector3 rawCand = map.Anchors[(scanOff + i) % anchorCount];
                        if ((rawCand - cursor).LengthSquared() < minSep * minSep) continue;
                        if (!TryValidateCircuitPoint(map.Field, rawCand, out Vector3 cand)) continue;
                        if ((cand - cursor).LengthSquared() < minSep * minSep) continue;
                        NavDistanceField df = GetCircuitDistanceField(map.Field, cand);
                        if (df.ReachedSpans < 32) continue;
                        float d = df.DistanceAt(cursor);
                        if (d >= minD && d <= maxD && d < NavDistanceField.Unreachable)
                        {
                            plan.AddLeg(new RouteLeg(cand, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), df);
                            var nextFlags = MapCourseSource.AnalyzeRouteGeometry(map.Field, df, cursor, wt, _features);
                            map.Hazards?.RememberGoal(cursor, cand, nextFlags);
                            outFlags |= nextFlags;
                            cursor = cand;
                            found = true;
                            break;
                        }
                    }
                }
                if (!found) break;
            }
            return plan.Count >= 3;
        }

        // Fast path: reuse the already-verified episode leg from NextHazardCurriculumEpisode when valid for S11.
        if (useSharedEpisodeRoute
            && _episodeRealizedHazardCategory == category
            && TryValidateCircuitPoint(map.Field, _course.Spawn, out Vector3 s0)
            && TryValidateCircuitPoint(map.Field, _course.Target, out Vector3 t0))
        {
            NavDistanceField f0 = GetCircuitDistanceField(map.Field, t0);
            float d0 = f0.DistanceAt(s0);
            if (f0.ReachedSpans >= 32 && d0 < NavDistanceField.Unreachable
                && (!isLong || d0 >= 2500f))
            {
                MapCourseSource.RouteGeometryFlags f0Flags = MapCourseSource.AnalyzeRouteGeometry(map.Field, f0, s0, wt, _features);
                if (isLong || MapCourseSource.RouteFlagsMatchCategory(f0Flags, category))
                {
                    if (TryCompleteFromCoreLeg(s0, t0, f0, f0Flags, out spawn, out realizedFlags))
                        return true;
                }
            }
        }

        // Fresh draws have already spent the bounded search on this map. Only reused
        // worlds and additional agents need a separate core leg.
        if (useSharedEpisodeRoute) return false;
        int bOff = ActiveScenarioRng.Next(anchorCount);
        int maxBChecks = Math.Min(anchorCount, 4);
        for (int bi = 0; bi < maxBChecks; bi++)
        {
            Vector3 rawB = map.Anchors[(bOff + bi) % anchorCount];
            if (!TryValidateCircuitPoint(map.Field, rawB, out Vector3 coreB)) continue;
            NavDistanceField dfB = GetCircuitDistanceField(map.Field, coreB);
            if (dfB.ReachedSpans < 32) continue;

            int aOff = ActiveScenarioRng.Next(anchorCount);
            int maxAChecks = Math.Min(anchorCount, 28);
            for (int ai = 0; ai < maxAChecks; ai++)
            {
                Vector3 rawA = map.Anchors[(aOff + ai) % anchorCount];
                if ((rawA - coreB).LengthSquared() < 320f * 320f) continue;
                if (!TryValidateCircuitPoint(map.Field, rawA, out Vector3 coreA)) continue;
                float dAB = dfB.DistanceAt(coreA);
                float minD = isLong ? 2500f : 400f;
                float maxD = isLong ? float.PositiveInfinity : 3200f;
                if (dAB < minD || dAB > maxD || dAB >= NavDistanceField.Unreachable) continue;

                MapCourseSource.RouteGeometryFlags legFlags = MapCourseSource.AnalyzeRouteGeometry(map.Field, dfB, coreA, wt, _features);
                if (!isLong && !MapCourseSource.RouteFlagsMatchCategory(legFlags, category))
                    continue;

                if (TryCompleteFromCoreLeg(coreA, coreB, dfB, legFlags, out spawn, out realizedFlags))
                    return true;
            }
        }

        plan.Clear();
        return false;
    }

    private static bool IsDifficultCircuitLeg(NavField field, NavDistanceField destField, Vector3 from, Vector3 to)
    {
        if (MathF.Abs(to.Z - from.Z) >= 160f)
            return true;

        float minZ = from.Z, maxZ = from.Z;
        bool sawWater = false;
        bool sawWaterExit = false;
        bool sawConstrainedTurn = false;
        Vector3 prevDir = Vector3.Zero;
        Vector3 cur = from;

        for (int step = 0; step < 48; step++)
        {
            if (field.TrySampleBelow(cur, out FloorSpan sp))
            {
                float z = sp.FloorZ + NavDistanceField.OriginAboveFloor;
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
                if (maxZ - minZ >= 160f)
                    return true;

                if (sp.Has(NavContent.Water))
                    sawWater = true;
                else if (sawWater && sp.Has(NavContent.Standable))
                    sawWaterExit = true;
            }

            Vector3 next = destField.PointAlongRoute(cur, 64f);
            Vector3 seg = next - cur;
            seg.Z = 0f;
            float segLenSq = seg.LengthSquared();
            if (segLenSq < 16f)
                break;

            Vector3 dir = seg / MathF.Sqrt(segLenSq);
            if (prevDir != Vector3.Zero && (dir.X * prevDir.X + dir.Y * prevDir.Y) < 0.25f)
            {
                // Sharp turn (> 75 deg): verify tight/constrained geometry beside the turn.
                Vector3 lat = new(-dir.Y, dir.X, 0f);
                int blockedSides = 0;
                for (int s = -1; s <= 1; s += 2)
                {
                    Vector3 sideProbe = cur + lat * (s * 64f);
                    if (!field.TrySampleBelow(sideProbe, out FloorSpan sideSp)
                        || !sideSp.Has(NavContent.Standable)
                        || sideSp.Clearance < 96
                        || MathF.Abs(sideSp.FloorZ + NavDistanceField.OriginAboveFloor - cur.Z) > BotNavigation.JumpStepHeight)
                    {
                        blockedSides++;
                    }
                }
                if (blockedSides > 0)
                    sawConstrainedTurn = true;
            }

            if (sawWaterExit || sawConstrainedTurn)
                return true;

            prevDir = dir;
            cur = next;
        }

        return sawWaterExit || sawConstrainedTurn || (maxZ - minZ >= 160f);
    }

    private bool BuildDifficultCircuit(MapCourseSource.PreparedMap map, int targetLegs,
        RoutePlan plan, out Vector3 spawn)
    {
        plan.Clear();
        spawn = Vector3.Zero;
        targetLegs = Math.Max(3, targetLegs);
        int anchorCount = map.Anchors.Count;
        if (anchorCount < 4)
            return false;

        int bOff = ActiveScenarioRng.Next(anchorCount);
        int maxCoreChecks = Math.Min(anchorCount, 32);

        for (int bi = 0; bi < maxCoreChecks; bi++)
        {
            Vector3 rawB = map.Anchors[(bOff + bi) % anchorCount];
            if (!TryValidateCircuitPoint(map.Field, rawB, out Vector3 coreB)) continue;
            NavDistanceField dfB = GetCircuitDistanceField(map.Field, coreB);
            if (dfB.ReachedSpans < 32) continue;

            int aOff = ActiveScenarioRng.Next(anchorCount);
            int maxAChecks = Math.Min(anchorCount, 24);
            for (int ai = 0; ai < maxAChecks; ai++)
            {
                Vector3 rawA = map.Anchors[(aOff + ai) % anchorCount];
                if ((rawA - coreB).LengthSquared() < 320f * 320f) continue;
                if (!TryValidateCircuitPoint(map.Field, rawA, out Vector3 coreA)) continue;
                float dAB = dfB.DistanceAt(coreA);
                if (dAB < 400f || dAB > 2800f || dAB >= NavDistanceField.Unreachable) continue;
                if (!IsDifficultCircuitLeg(map.Field, dfB, coreA, coreB)) continue;

                NavDistanceField dfA = GetCircuitDistanceField(map.Field, coreA);
                if (dfA.ReachedSpans < 32) continue;

                // Find validated approach spawn -> coreA (leg 0 = approach leg).
                Vector3 approachSpawn = Vector3.Zero;
                bool foundSpawn = false;
                int sOff = ActiveScenarioRng.Next(anchorCount);
                for (int si = 0; si < anchorCount; si++)
                {
                    Vector3 rawS = map.Anchors[(sOff + si) % anchorCount];
                    if ((rawS - coreA).LengthSquared() < 256f * 256f) continue;
                    if (!TryValidateCircuitPoint(map.Field, rawS, out Vector3 sCand)) continue;
                    float dSA = dfA.DistanceAt(sCand);
                    if (dSA >= 300f && dSA <= 2000f && dSA < NavDistanceField.Unreachable)
                    {
                        approachSpawn = sCand;
                        foundSpawn = true;
                        break;
                    }
                }
                if (!foundSpawn) continue;

                // Build circuit: Spawn -> coreA (approach) -> coreB (difficult transition) -> departure legs!
                plan.Clear();
                plan.AddLeg(new RouteLeg(coreA, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), dfA);
                plan.AddLeg(new RouteLeg(coreB, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), dfB);
                Vector3 cursor = coreB;

                for (int leg = 2; leg < targetLegs; leg++)
                {
                    bool foundNext = false;
                    int cOff = ActiveScenarioRng.Next(anchorCount);
                    for (int ci = 0; ci < anchorCount; ci++)
                    {
                        Vector3 rawC = map.Anchors[(cOff + ci) % anchorCount];
                        if ((rawC - cursor).LengthSquared() < 320f * 320f) continue;
                        if (!TryValidateCircuitPoint(map.Field, rawC, out Vector3 candC)) continue;
                        NavDistanceField dfC = GetCircuitDistanceField(map.Field, candC);
                        if (dfC.ReachedSpans < 32) continue;
                        float dNext = dfC.DistanceAt(cursor);
                        if (dNext >= 350f && dNext <= 2600f && dNext < NavDistanceField.Unreachable)
                        {
                            plan.AddLeg(new RouteLeg(candC, ArrivalSemantic.PassThrough, AcceptRadius: ArriveRadius), dfC);
                            cursor = candC;
                            foundNext = true;
                            break;
                        }
                    }
                    if (!foundNext) break;
                }

                if (plan.Count >= 3)
                {
                    spawn = approachSpawn;
                    return true;
                }
            }
        }

        plan.Clear();
        return false;
    }

    public bool TryBuildFixedCircuit(MapCourseSource.PreparedMap map, Vector3[] rawPoints,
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
            NavDistanceField df = GetCircuitDistanceField(map.Field, p);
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
        int startOff = n > 0 ? ActiveScenarioRng.Next(n) : 0;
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
                    NavDistanceField f0 = GetCircuitDistanceField(map.Field, t0);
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
                int seedOff = ActiveScenarioRng.Next(anchorCount);
                for (int i = 0; i < anchorCount && firstField is null; i++)
                {
                    Vector3 rawS = map.Anchors[(seedOff + i) % anchorCount];
                    if (!TryValidateCircuitPoint(map.Field, rawS, out Vector3 sCand)) continue;

                    int tOff = ActiveScenarioRng.Next(anchorCount);
                    for (int j = 0; j < Math.Min(anchorCount, 32); j++)
                    {
                        Vector3 rawT = map.Anchors[(tOff + j) % anchorCount];
                        if ((rawT - sCand).LengthSquared() < 400f * 400f) continue;
                        if (!TryValidateCircuitPoint(map.Field, rawT, out Vector3 tCand)) continue;
                        NavDistanceField df = GetCircuitDistanceField(map.Field, tCand);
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
                int scanOff = ActiveScenarioRng.Next(anchorCount);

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

                        NavDistanceField df = GetCircuitDistanceField(map.Field, cand);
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

    private bool TryValidateS12Anchor(NavField field, Vector3 raw, out Vector3 settled)
    {
        settled = raw;
        Vector3 probe = raw;
        if (field.TrySampleBelow(raw + new Vector3(0f, 0f, 48f), out FloorSpan span))
            probe = new Vector3(raw.X, raw.Y, span.FloorZ + NavDistanceField.OriginAboveFloor);

        if (Api.Services is not null)
        {
            if (!TryValidatePlayerHullAndFloor(probe, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                    null, out settled))
            {
                if (!TryValidatePlayerHullAndFloor(raw, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                        null, out settled))
                    return false;
            }
        }
        else
        {
            settled = probe;
        }

        if (!field.TrySampleBelow(settled, out FloorSpan under))
            return false;
        NavContent content = (NavContent)under.Content;
        if ((content & NavContent.Standable) == 0
            || (content & (NavContent.Harmful | NavContent.Lethal | NavContent.Void)) != 0)
            return false;

        return true;
    }

    private bool TryFindValidatedS12Release(MapCourseSource.PreparedMap map, Vector3 settledStop, Vector3 settledSpawn,
        out Vector3 releaseTarget, out NavDistanceField? releaseDist)
    {
        releaseTarget = Vector3.Zero;
        releaseDist = null;
        int anchorCount = map.Anchors.Count;

        // 1. Preferred randomized release target in [500..1800 qu] from settledStop.
        for (int attempt = 0; attempt < 24 && anchorCount > 0; attempt++)
        {
            Vector3 rawCand = map.Anchors[ActiveScenarioRng.Next(anchorCount)];
            if (!TryValidateS12Anchor(map.Field, rawCand, out Vector3 cand)) continue;
            if (!MapCourseSource.TargetIsTouchable(map.Field, cand)) continue;
            NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(map.Field, cand);
            float d = df.DistanceAt(settledStop);
            if (d >= 500f && d <= 1800f && d < NavDistanceField.Unreachable)
            {
                releaseTarget = cand;
                releaseDist = df;
                return true;
            }
        }

        // 2. Fallback: return to the validated spawn point if finitely reachable from settledStop.
        NavDistanceField spawnDf = _mapSource!.GetOrBuildCachedDistanceField(map.Field, settledSpawn);
        if (spawnDf.DistanceAt(settledStop) < NavDistanceField.Unreachable
            && (settledSpawn - settledStop).LengthSquared() >= 192f * 192f)
        {
            releaseTarget = settledSpawn;
            releaseDist = spawnDf;
            return true;
        }

        // 3. Deterministic scan of all anchors for any hull-validated, touchable, finite release target.
        for (int ai = 0; ai < anchorCount; ai++)
        {
            Vector3 rawCand = map.Anchors[ai];
            if ((rawCand - settledStop).LengthSquared() < 256f * 256f) continue;
            if (!TryValidateS12Anchor(map.Field, rawCand, out Vector3 cand)) continue;
            if (!MapCourseSource.TargetIsTouchable(map.Field, cand)) continue;
            NavDistanceField df = _mapSource.GetOrBuildCachedDistanceField(map.Field, cand);
            if (df.DistanceAt(settledStop) < NavDistanceField.Unreachable)
            {
                releaseTarget = cand;
                releaseDist = df;
                return true;
            }
        }

        return false;
    }

    private void SetupStage12ArrivalHoldAgent(Agent a, bool useSharedEpisodeRoute)
    {
        MapCourseSource.PreparedMap map = _currentMap!;
        Vector3 bestSpawn = Vector3.Zero;
        Vector3 bestStop = Vector3.Zero;
        NavDistanceField? bestStopDist = null;
        Vector3 bestRelease = Vector3.Zero;
        NavDistanceField? bestReleaseDist = null;

        // Validate spawn and stop post with real player-hull + solid standable non-harmful floor AND
        // verify a finite release route from the settled stop origin. Redraw up to 16 times if invalid.
        for (int routeAttempt = 0; routeAttempt < 16; routeAttempt++)
        {
            (Vector3 rawSpawn, Vector3 rawStop, _) = DrawAgentRoute(
                a.Index, useSharedEpisodeRoute && routeAttempt == 0, a.DistBuffer, a.NextBuffer);

            if (!TryValidateS12Anchor(map.Field, rawSpawn, out Vector3 settledSpawn))
                continue;
            if (!TryValidateS12Anchor(map.Field, rawStop, out Vector3 settledStop))
                continue;

            NavDistanceField settledStopDist = _mapSource!.GetOrBuildCachedDistanceField(map.Field, settledStop);
            if (settledStopDist.DistanceAt(settledSpawn) >= NavDistanceField.Unreachable)
                continue;

            if (!TryFindValidatedS12Release(map, settledStop, settledSpawn, out Vector3 releaseTarget, out NavDistanceField? releaseDist)
                || releaseDist is null)
                continue;

            bestSpawn = settledSpawn;
            bestStop = settledStop;
            bestStopDist = settledStopDist;
            bestRelease = releaseTarget;
            bestReleaseDist = releaseDist;
            break;
        }

        // Deterministic validated scan across map anchors before failing closed (NEVER accept an unchecked route!).
        if ((bestStopDist is null || bestReleaseDist is null) && map.Anchors.Count >= 2)
        {
            int n = map.Anchors.Count;
            int offset = ActiveScenarioRng.Next(n);
            for (int si = 0; si < n && bestStopDist is null; si++)
            {
                if (!TryValidateS12Anchor(map.Field, map.Anchors[(offset + si) % n], out Vector3 settledStop))
                    continue;
                NavDistanceField stopDf = _mapSource!.GetOrBuildCachedDistanceField(map.Field, settledStop);
                if (stopDf.ReachedSpans < 32) continue;

                for (int pi = 0; pi < n; pi++)
                {
                    if (!TryValidateS12Anchor(map.Field, map.Anchors[(offset + pi) % n], out Vector3 settledSpawn))
                        continue;
                    float d = stopDf.DistanceAt(settledSpawn);
                    if (d < 200f || d >= NavDistanceField.Unreachable) continue;
                    if (!TryFindValidatedS12Release(map, settledStop, settledSpawn, out Vector3 releaseTarget, out NavDistanceField? releaseDist)
                        || releaseDist is null)
                        continue;

                    bestSpawn = settledSpawn;
                    bestStop = settledStop;
                    bestStopDist = stopDf;
                    bestRelease = releaseTarget;
                    bestReleaseDist = releaseDist;
                    break;
                }
            }
        }

        if (bestStopDist is null || bestReleaseDist is null)
            throw new InvalidOperationException(
                $"Stage 12 ArrivalHold failed to find a hull-validated stop and finite release route on map '{map.Name}'");

        int tier = IsS12RampEnabled() ? _s12RampTier : 2;
        a.S12Tier = tier;
        (a.DwellCalmSpeedLimit, a.DwellDuration) = tier switch
        {
            0 => (64f, 0.25f),
            1 => (32f, 1.0f),
            _ => (12f, 3.0f),
        };

        a.Spawn = bestSpawn;
        a.StopTarget = bestStop;
        a.StopDistance = bestStopDist;
        a.ReleaseTarget = bestRelease;
        a.ReleaseDistance = bestReleaseDist;
        a.Target = bestStop;
        a.Distance = bestStopDist;
        a.NextDistance = null; // Stop objective never looks past the stop post.

        Random rng = ActiveScenarioRng;
        a.Phase = HoldPhase.Approach;
        a.ApproachUrgency = _evalPolicy is null ? 0.7f + (float)rng.NextDouble() * 0.3f : 0.85f;
        a.Urgency = a.ApproachUrgency;
        a.StopAtGoal = true;
        a.ArrivalMode = ArrivalSemantic.Stop;

        // Wave 9 + Wave 11 R5 training-only S12 hard-start mix (STRICTLY OFF in BenchMode & eval):
        // - 25% outer-ring stall recovery in (34, 140] qu (Phase = Brake)
        // - 20% high-speed grounded approaches toward validated stops (380-620 qu/s)
        // - 15% high-speed airborne approaches toward validated stops (320-520 qu/s, lifted +24..48 qu)
        // - 40% ordinary zero-velocity approaches
        // Preserves 32-qu inner radius, 3 s continuous dwell, 12 qu/s strict threshold, and bounded rewards.
        a.S12Start = S12StartKind.Ordinary;
        a.S12InitialVelocity = Vector3.Zero;
        a.S12InitialLiftZ = 0f;
        if (IsTrainingCurriculumActive)
        {
            S12StartKind requestedS12 = S12StartKind.Ordinary;
            if (_replayForcedHardSubtype.HasValue)
            {
                requestedS12 = _replayForcedHardSubtype.Value switch
                {
                    ReplayHardSubtype.S12RingBrake => S12StartKind.RingBrake,
                    ReplayHardSubtype.S12HighSpeedGrounded => S12StartKind.HighSpeedGrounded,
                    ReplayHardSubtype.S12HighSpeedAirborne => S12StartKind.HighSpeedAirborne,
                    _ => S12StartKind.Ordinary,
                };
            }
            else
            {
                double s12Roll = rng.NextDouble();
                if (s12Roll < 0.25) requestedS12 = S12StartKind.RingBrake;
                else if (s12Roll < 0.45) requestedS12 = S12StartKind.HighSpeedGrounded;
                else if (s12Roll < 0.60) requestedS12 = S12StartKind.HighSpeedAirborne;
            }

            if (requestedS12 == S12StartKind.RingBrake)
            {
                if (TryFindValidatedS12RingSpawn(map.Field, bestStop, bestStopDist, out Vector3 ringSpawn))
                {
                    a.Spawn = ringSpawn;
                    a.S12Start = S12StartKind.RingBrake;
                    Vector3 toStopRing = bestStop - ringSpawn;
                    float ringH = MathF.Sqrt(toStopRing.X * toStopRing.X + toStopRing.Y * toStopRing.Y);
                    float ringDz = MathF.Abs(toStopRing.Z);
                    a.Phase = HoldPhase.Brake;
                    a.Urgency = BotBrain.ComputeStopLocalUrgency(ringH, ringDz, validLocalLos: true,
                        a.ApproachUrgency, onGround: true, horizSpeed: 0f);
                }
            }
            else if (requestedS12 == S12StartKind.HighSpeedGrounded)
            {
                if (TryFindValidatedS12HighSpeedApproachSpawn(map.Field, bestStop, bestStopDist, airborne: false,
                        out Vector3 fastSpawn, out Vector3 initVel, out float liftZ))
                {
                    a.Spawn = fastSpawn;
                    a.S12Start = S12StartKind.HighSpeedGrounded;
                    a.S12InitialVelocity = initVel;
                    a.S12InitialLiftZ = liftZ;
                    a.Phase = HoldPhase.Approach;
                }
            }
            else if (requestedS12 == S12StartKind.HighSpeedAirborne)
            {
                if (TryFindValidatedS12HighSpeedApproachSpawn(map.Field, bestStop, bestStopDist, airborne: true,
                        out Vector3 fastSpawn, out Vector3 initVel, out float liftZ))
                {
                    a.Spawn = fastSpawn;
                    a.S12Start = S12StartKind.HighSpeedAirborne;
                    a.S12InitialVelocity = initVel;
                    a.S12InitialLiftZ = liftZ;
                    a.Phase = HoldPhase.Approach;
                }
            }
        }

        a.DwellGraceRemaining = 0.35f;
        a.DwellAccumulated = 0f;
        a.DwellH = 0f;
        a.DwellHPrev = 0f;
        a.S12InwardH = 0f;
        a.S12ReleaseH = 0f;
        a.S12ReleaseStartDist = 0f;
        a.DwellReachedTargetInStep = false;
        a.HadMeasuredDwellTickThisStep = false;
        a.DwellCompleted = false;
        a.DisplacementApplied = false;
        a.DisplacementStep = !_cfg.BenchMode && _evalPolicy is null && tier == 2 && rng.NextDouble() < 0.25 ? 1 : -1;

        a.WeaponPermit = rng.NextDouble() < 0.5;
        a.PermitFlipStep = -1;
    }

    private bool TryFindValidatedS12RingSpawn(NavField field, Vector3 settledStop,
        NavDistanceField stopDist, out Vector3 ringSpawn)
    {
        ringSpawn = Vector3.Zero;
        const int bearings = 16;
        int startOff = ActiveScenarioRng.Next(bearings);
        for (int i = 0; i < bearings; i++)
        {
            float ang = ((startOff + i) % bearings) * (MathF.Tau / bearings)
                + (float)(ActiveScenarioRng.NextDouble() * 0.25 - 0.125);
            float rad = 38f + (float)ActiveScenarioRng.NextDouble() * 98f; // (34, 140] qu
            Vector3 cand = settledStop + new Vector3(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad, 0f);
            if (!TryValidateS12Anchor(field, cand, out Vector3 settled))
                continue;
            Vector3 delta = settledStop - settled;
            float hDist = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
            float dz = MathF.Abs(delta.Z);
            if (hDist <= 34f || hDist > 140f || dz > BotBrain.SettleMaxVerticalDelta)
                continue;
            if (stopDist.DistanceAt(settled) >= NavDistanceField.Unreachable)
                continue;
            if (!HasLocalStopLos(settled, settledStop, field))
                continue;
            ringSpawn = settled;
            return true;
        }
        return false;
    }

    private bool TryFindValidatedS12HighSpeedApproachSpawn(NavField field, Vector3 settledStop,
        NavDistanceField stopDist, bool airborne, out Vector3 approachSpawn, out Vector3 initialVelocity, out float liftZ)
    {
        approachSpawn = Vector3.Zero;
        initialVelocity = Vector3.Zero;
        liftZ = 0f;

        Vector3 mins = SpawnSystem.PlayerMins;
        Vector3 maxs = SpawnSystem.PlayerMaxs;
        const int bearings = 16;
        int startOff = ActiveScenarioRng.Next(bearings);

        for (int i = 0; i < bearings; i++)
        {
            float ang = ((startOff + i) % bearings) * (MathF.Tau / bearings)
                + (float)(ActiveScenarioRng.NextDouble() * 0.2 - 0.1);
            float rad = airborne
                ? 140f + (float)ActiveScenarioRng.NextDouble() * 220f   // 140..360 qu
                : 160f + (float)ActiveScenarioRng.NextDouble() * 260f;  // 160..420 qu
            Vector3 cand = settledStop + new Vector3(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad, 0f);
            if (!TryValidateS12Anchor(field, cand, out Vector3 settled))
                continue;

            Vector3 toStop = settledStop - settled;
            float hDist = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
            float dz = MathF.Abs(toStop.Z);
            if (hDist < 128f || hDist > 440f || dz > 32f)
                continue;
            if (stopDist.DistanceAt(settled) >= NavDistanceField.Unreachable)
                continue;
            if (!HasLocalStopLos(settled, settledStop, field))
                continue;
            float candLift = airborne
                ? 24f + (float)ActiveScenarioRng.NextDouble() * 24f // 24..48 qu above settled floor
                : 0f;

            // Verify unobstructed hull sweep, dense continuous standable floor support, and hurt-free
            // ground + raised airborne hull envelopes along the entire approach runway to the stop post.
            if (!IsS12ApproachRunwaySafe(field, _features, settled, settledStop, candLift, mins, maxs))
                continue;

            Vector3 dirXY = new(toStop.X / hDist, toStop.Y / hDist, 0f);
            float speedXY = airborne
                ? 320f + (float)ActiveScenarioRng.NextDouble() * 200f   // 320..520 qu/s
                : 380f + (float)ActiveScenarioRng.NextDouble() * 240f;  // 380..620 qu/s
            float velZ = airborne ? -40f + (float)ActiveScenarioRng.NextDouble() * 180f : 0f;

            approachSpawn = settled;
            initialVelocity = new Vector3(dirXY.X * speedXY, dirXY.Y * speedXY, velZ);
            liftZ = candLift;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Validate an S12 high-speed approach runway from <paramref name="settled"/> to <paramref name="settledStop"/>:
    /// requires unobstructed player-hull sweeps (including vertical lift and raised airborne corridor when
    /// <paramref name="liftZ"/> &gt; 0), dense continuous standable/non-harmful floor support every &lt;= 32 qu
    /// (hull + point-down + navfield + contents), and <c>!OverlapsHurtBox</c> across both ground and raised hulls.
    /// </summary>
    public static bool IsS12ApproachRunwaySafe(NavField field, MapFeatures? features,
        Vector3 settled, Vector3 settledStop, float liftZ, Vector3 mins, Vector3 maxs)
    {
        Vector3 toStop = settledStop - settled;
        float hDist = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
        int samples = Math.Max(2, (int)MathF.Ceiling(hDist / NeuralStagnantDetour.FloorSampleSpacing));

        Vector3 sweepStart = settled + new Vector3(0f, 0f, 8f);
        Vector3 sweepEnd = settledStop + new Vector3(0f, 0f, 8f);
        Vector3 lifted = settled + new Vector3(0f, 0f, liftZ);
        Vector3 liftedEnd = settledStop + new Vector3(0f, 0f, liftZ);

        if (features is not null)
        {
            if (features.TryFind(settled, MapFeatureKind.Hurt, out _)
                || features.OverlapsHurtBox(settled + mins, settled + maxs)
                || features.SweptHullOverlapsHurt(settled, settledStop, mins, maxs)
                || features.SweptHullOverlapsHurt(sweepStart, sweepEnd, mins, maxs))
            {
                return false;
            }
            if (liftZ > 0f
                && (features.TryFind(lifted, MapFeatureKind.Hurt, out _)
                    || features.OverlapsHurtBox(lifted + mins, lifted + maxs)
                    || features.SweptHullOverlapsHurt(settled, lifted, mins, maxs)
                    || features.SweptHullOverlapsHurt(lifted, liftedEnd, mins, maxs)
                    || features.SweptHullOverlapsHurt(lifted, settledStop, mins, maxs)))
            {
                return false;
            }
        }

        if (Api.Services is null)
        {
            for (int k = 1; k <= samples; k++)
            {
                float t = k / (float)samples;
                Vector3 p = Vector3.Lerp(settled, settledStop, t);
                if (!field.TrySampleBelow(p, out FloorSpan sp)
                    || !sp.Has(NavContent.Standable)
                    || sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                    || MathF.Abs(sp.FloorZ + NavDistanceField.OriginAboveFloor - settled.Z) > BotNavigation.JumpStepHeight)
                {
                    return false;
                }
                if (features is not null)
                {
                    if (features.TryFind(p, MapFeatureKind.Hurt, out _)
                        || features.OverlapsHurtBox(p + mins, p + maxs))
                        return false;
                    if (liftZ > 0f)
                    {
                        Vector3 pr = p + new Vector3(0f, 0f, liftZ);
                        if (features.TryFind(pr, MapFeatureKind.Hurt, out _)
                            || features.OverlapsHurtBox(pr + mins, pr + maxs))
                            return false;
                    }
                }
            }
            return true;
        }

        TraceResult tr = Api.Trace.Trace(sweepStart, mins, maxs, sweepEnd, MoveFilter.NoMonsters, null);
        if (tr.StartSolid || tr.AllSolid || tr.Fraction < 0.99f)
            return false;

        if (liftZ > 0f)
        {
            TraceResult upTr = Api.Trace.Trace(settled, mins, maxs, lifted, MoveFilter.NoMonsters, null);
            if (upTr.StartSolid || upTr.AllSolid || upTr.Fraction < 0.999f)
                return false;
            TraceResult airSweep = Api.Trace.Trace(lifted, mins, maxs, liftedEnd, MoveFilter.NoMonsters, null);
            if (airSweep.StartSolid || airSweep.AllSolid || airSweep.Fraction < 0.95f)
                return false;
        }

        // Dense continuous floor + hazard verification every <= 32 qu along the approach runway.
        float prevFloorZ = settled.Z;
        for (int k = 1; k <= samples; k++)
        {
            float t = k / (float)samples;
            Vector3 c = Vector3.Lerp(sweepStart, sweepEnd, t);

            TraceResult floorTr = Api.Trace.Trace(c, mins, maxs,
                c - new Vector3(0f, 0f, 72f), MoveFilter.NoMonsters, null);
            if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                return false;
            if ((floorTr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            float sampleZ = floorTr.EndPos.Z;
            if (MathF.Abs(sampleZ - settled.Z) > BotNavigation.JumpStepHeight
                || MathF.Abs(sampleZ - prevFloorZ) > BotNavigation.JumpStepHeight)
                return false;

            // Point-down probe catches narrow void pits, cracks, and lava trenches missed by full-hull width.
            Vector3 ptStart = new(c.X, c.Y, sampleZ);
            TraceResult ptDown = Api.Trace.Trace(ptStart, Vector3.Zero, Vector3.Zero,
                ptStart - new Vector3(0f, 0f, 96f), MoveFilter.NoMonsters, null);
            if (ptDown.StartSolid || ptDown.AllSolid || ptDown.Fraction >= 1f || ptDown.PlaneNormal.Z <= 0.7f)
                return false;
            if ((ptDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;
            if (MathF.Abs(ptDown.EndPos.Z + NavDistanceField.OriginAboveFloor - settled.Z) > BotNavigation.JumpStepHeight)
                return false;

            int pc = Api.Trace.PointContents(new Vector3(c.X, c.Y, sampleZ + mins.Z + 4f))
                | Api.Trace.PointContents(floorTr.EndPos)
                | Api.Trace.PointContents(ptDown.EndPos + new Vector3(0f, 0f, 4f));
            if (liftZ > 0f)
                pc |= Api.Trace.PointContents(new Vector3(c.X, c.Y, sampleZ + liftZ));
            if ((pc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            if (features is not null)
            {
                if (features.TryFind(c, MapFeatureKind.Hurt, out _)
                    || features.TryFind(floorTr.EndPos, MapFeatureKind.Hurt, out _)
                    || features.OverlapsHurtBox(floorTr.EndPos + mins, floorTr.EndPos + maxs))
                    return false;
                if (liftZ > 0f)
                {
                    Vector3 raisedPos = new(c.X, c.Y, sampleZ + liftZ);
                    if (features.TryFind(raisedPos, MapFeatureKind.Hurt, out _)
                        || features.OverlapsHurtBox(raisedPos + mins, raisedPos + maxs))
                        return false;
                }
            }

            if (!field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                || !under.Has(NavContent.Standable)
                || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                || MathF.Abs(under.FloorZ + NavDistanceField.OriginAboveFloor - sampleZ) > BotNavigation.JumpStepHeight)
            {
                return false;
            }

            prevFloorZ = sampleZ;
        }

        return true;
    }

    private void ApplyStage12HighSpeedStartIfRequested(Agent a)
    {
        if (_cfg.Stage != CourseGenerator.Stage.ArrivalHold
            || a.S12Start is not (S12StartKind.HighSpeedGrounded or S12StartKind.HighSpeedAirborne))
            return;

        if (a.S12Start == S12StartKind.HighSpeedAirborne && a.S12InitialLiftZ > 0f)
        {
            a.Player.Origin += new Vector3(0f, 0f, a.S12InitialLiftZ);
            a.Player.OldOrigin = a.Player.Origin;
            a.Player.Flags &= ~EntFlags.OnGround;
            a.Player.GroundEntity = null;
            a.Player.GroundNormal = Vector3.Zero;
            _world.ServerServices.ServerEntities.LinkPlayer(a.Player);
        }

        a.Player.Velocity = a.S12InitialVelocity;
    }

    /// <summary>
    /// Exact non-renewable S12 episode shaping weights across inward settling, continuous dwell, and
    /// post-dwell release. Their sum is strictly <c>1.50</c> so every documented finite-horizon return bound
    /// holds across all phases (death w/o dwell &lt;= -6.5, timeout w/o dwell in [-4.5, 1.5], death after
    /// dwell in [4, 8.5], timeout after dwell in [12, 16.5], full success &lt; 56.5).
    /// </summary>
    public const float S12InwardShapingWeight = 0.5f;
    public const float S12DwellShapingWeight = 0.5f;
    public const float S12ReleaseShapingWeight = 0.5f;
    public const float S12MaxShapingBudget =
        S12InwardShapingWeight + S12DwellShapingWeight + S12ReleaseShapingWeight;

    /// <summary>
    /// Bounded, strictly non-renewable S12 inward settling progress potential in [0, 1] (Wave 9):
    /// rewards geodesic closing toward 160 qu, steep linear closing across (32, 160] qu (zero calm bonus
    /// outside 32 qu), and calm centering (distance-to-center + velocity residual) inside &lt;= 32 qu.
    /// </summary>
    internal static float ComputeS12InwardPotential(
        float horizDist, float dz, float horizSpeed, float navDist, bool onGround, bool validLos)
    {
        float finiteD = (navDist >= NavDistanceField.Unreachable || !float.IsFinite(navDist))
            ? 8000f
            : MathF.Max(0f, navDist);
        float outerFrac = 0.25f * (256f / (256f + MathF.Max(0f, finiteD - BotBrain.RingRecenterMaxRadius)));
        if (!validLos || dz > BotBrain.SettleMaxVerticalDelta)
            return Math.Clamp(outerFrac, 0f, 1f);

        float ringFrac = 0.50f * Math.Clamp(
            (BotBrain.RingRecenterMaxRadius - horizDist)
            / (BotBrain.RingRecenterMaxRadius - BotBrain.SettleInnerRadius),
            0f, 1f);

        float innerCalmFrac = 0f;
        if (horizDist <= BotBrain.SettleInnerRadius && onGround)
        {
            float centerTerm = 1f - Math.Clamp(horizDist / BotBrain.SettleInnerRadius, 0f, 1f);
            float velResidual = MathF.Max(0f, horizSpeed - BotBrain.SettleSpeedThreshold);
            float calmTerm = 1f - Math.Clamp(velResidual / 180f, 0f, 1f);
            innerCalmFrac = 0.25f * (0.35f * centerTerm + 0.65f * calmTerm);
        }

        return Math.Clamp(outerFrac + ringFrac + innerCalmFrac, 0f, 1f);
    }

    private void InitializeS12InwardHighWater(Agent a)
    {
        Vector3 toStop = a.StopTarget - a.Player.Origin;
        float h = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
        float z = MathF.Abs(toStop.Z);
        float v = MathF.Sqrt(a.Player.Velocity.X * a.Player.Velocity.X + a.Player.Velocity.Y * a.Player.Velocity.Y);
        float rawD = a.Distance.DistanceAt(a.Player.Origin);
        bool validLos = HasLocalStopLos(a.Player.Origin, a.StopTarget, _field);
        a.S12InwardH = ComputeS12InwardPotential(h, z, v, rawD, a.Player.OnGround, validLos);
        a.S12ReleaseH = 0f;
        a.S12ReleaseStartDist = 0f;
    }

    // =============================================================================================
    // Controlled enemy target dummies (S9 CombatTraversal & optional S10 defender)
    // =============================================================================================

    private void SetupWave7WorldTargetsAfterPlacement()
    {
        bool wantS9Targets = _cfg.Stage == CourseGenerator.Stage.CombatTraversal;
        bool wantS10Defender = IsCaptureStage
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
            ct.Player.SetResource(ResourceType.Armor, 0f);
            ct.Player.DeadState = DeadFlag.No;
            ct.Player.IsDucked = false;
            ct.Player.Mins = SpawnSystem.PlayerMins;
            ct.Player.Maxs = SpawnSystem.PlayerMaxs;
            ct.Player.Flags &= ~EntFlags.NoTarget;
            if (ct.Player.ViewOfs == Vector3.Zero)
                ct.Player.ViewOfs = new Vector3(0f, 0f, 24f);

            if (Weapons.ByName("blaster") is { } blaster)
            {
                ct.Player.OwnedWeaponSet.Clear();
                ct.Player.OwnedWeaponSet.Add(blaster);
                Inventory.SwitchWeapon(ct.Player, blaster);
                WeaponSlotState st = ct.Player.WeaponState(new WeaponSlot(0));
                st.CurrentWeaponId = blaster.RegistryId;
                st.SwitchWeaponId = blaster.RegistryId;
                st.SwitchingWeaponId = blaster.RegistryId;
                st.ClearAttackFinished();
                st.WeaponNextThink = 0f;
                st.WeaponThink = null;
                st.Reloading = false;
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
                    ? 180f + (float)ActiveScenarioRng.NextDouble() * 200f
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
        int start = ActiveScenarioRng.Next(tier1Bearings);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int b = 0; b < tier1Bearings; b++)
            {
                float ang = baseYaw + ((start + b) % tier1Bearings) * (MathF.Tau / tier1Bearings);
                float rad = pass == 0
                    ? minDist + (float)ActiveScenarioRng.NextDouble() * MathF.Max(1f, maxDist - minDist)
                    : minDist * 0.65f + (float)ActiveScenarioRng.NextDouble() * MathF.Max(1f, minDist * 0.6f);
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
        int ringStart = ActiveScenarioRng.Next(ringAngles);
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
            int offset = ActiveScenarioRng.Next(n);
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
            // In BenchMode, ActiveScenarioRng routes to the per-episode _benchStepRng inside Step() so
            // policy-dependent reveal searches never advance EpisodeDrawRng for subsequent episodes.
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
        intent.GoalPos = a.DetourActive ? a.DetourPoint : a.Target;
        intent.OriginalGoalPos = a.Target;
        intent.HasOriginalGoalPos = true;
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
        intent.PrecomputedRibbonExtra = a.HasPrecomputedRibbon ? a.RibbonExtra : null;
        intent.PrecomputedDistanceHere = a.LastDistanceHere;
        intent.HasPrecomputedDistanceHere = a.HasPrecomputedRibbon;
        intent.RecentLegChange = a.LegChangeCountdown / 8f;
        intent.CarryingFlag = IsCaptureStage && a.CtfIsCarrying;
        intent.SwimExitDir = NavDistanceField.ComputeSwimExitDirection(a.Player, _field, a.Distance, _features);
        a.StagnantDetour.PopulateContext(a.Player.Origin, a.PlannedCorridorNear, _field, ref intent);

        if (IsCaptureStage)
        {
            intent.GoalEntity = a.CtfIsCarrying ? a.CtfHomeFlag?.Entity : a.CtfEnemyFlag?.Entity;
            intent.WeaponMovementAllowed = intent.WeaponMovementAllowed && a.WeaponPermit;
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

    private const float CheckpointSpeedWindowSeconds = 0.25f;

    private void RecordStepSmoothness(Agent a)
    {
        Player p = a.Player;
        float now = _world.Time;
        float stepDt = MathF.Max(1e-4f, TickSeconds * _cfg.TicksPerStep);
        float horizSpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);

        // Timestamped ±250 ms checkpoint speed continuity tracking (M4, excluding the crossing sample itself).
        if (a.PendingCkptActive && now > a.PendingCkptCrossTime + 1e-5f)
        {
            float elapsedSinceCross = now - a.PendingCkptCrossTime;
            if (elapsedSinceCross <= CheckpointSpeedWindowSeconds + 1e-4f)
            {
                if (a.PendingCkptPostCount < a.PendingCkptPostValues.Length)
                    a.PendingCkptPostValues[a.PendingCkptPostCount++] = horizSpeed;
            }
            if (elapsedSinceCross >= CheckpointSpeedWindowSeconds - 1e-4f)
                FinalizePendingCheckpointPostWindow(a);
        }

        a.RecentSpeedTimes[a.RecentSpeedCursor] = now;
        a.RecentSpeedValues[a.RecentSpeedCursor] = horizSpeed;
        a.RecentSpeedCursor = (a.RecentSpeedCursor + 1) % a.RecentSpeedValues.Length;
        if (a.RecentSpeedCount < a.RecentSpeedValues.Length) a.RecentSpeedCount++;

        // Unwrapped rendered angular jerk (M2, deg/s^3), measured using real elapsed time with final / stepDt.
        float yaw = p.ViewAngles.Y;
        float pitch = p.ViewAngles.X;
        if (a.ViewSampleCount >= 1)
        {
            float dyaw = WrapAngleDelta(yaw - a.PrevViewYaw);
            float dpitch = pitch - a.PrevViewPitch;
            float yawRate = dyaw / stepDt;
            float pitchRate = dpitch / stepDt;
            if (a.ViewSampleCount >= 2)
            {
                float yawAccel = (yawRate - a.PrevYawRate) / stepDt;
                float pitchAccel = (pitchRate - a.PrevPitchRate) / stepDt;
                if (a.ViewSampleCount >= 3)
                {
                    float yawJerk = (yawAccel - a.PrevYawAccel) / stepDt;
                    float pitchJerk = (pitchAccel - a.PrevPitchAccel) / stepDt;
                    float jerkMag = MathF.Sqrt(yawJerk * yawJerk + pitchJerk * pitchJerk);
                    // Exclude expert-owned combat camera turns from neural angular jerk metric (Astra §5).
                    if (a.Brain.LastControlMode != NeuralControlMode.CombatTracking
                        && _angularJerkSamples.Count < MaxTelemetrySamples)
                    {
                        _angularJerkSamples.Add(jerkMag);
                    }
                }
                a.PrevYawAccel = yawAccel;
                a.PrevPitchAccel = pitchAccel;
            }
            a.PrevYawRate = yawRate;
            a.PrevPitchRate = pitchRate;
        }
        a.PrevViewYaw = yaw;
        a.PrevViewPitch = pitch;
        if (a.ViewSampleCount < 3) a.ViewSampleCount++;

        // Movement chatter / reversals (M1).
        NeuralAction act = a.Loco.LastAction;
        if (a.HasPrevAction)
        {
            float dot = act.MoveForward * a.PrevMoveForward + act.MoveRight * a.PrevMoveRight;
            if (dot < -0.5f)
                _moveReversals++;
        }

        // Dwell speed sample at decision rate (M3 / S12). _dwellSeconds and _dwellTakeoffs are tracked per-tick
        // inside the physics tick loop only while post-grace inside the stop zone (<= 64 qu, |dz| <= 48 qu).
        if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold && a.HadMeasuredDwellTickThisStep)
        {
            Vector3 toStop = a.StopTarget - p.Origin;
            float horizDist = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
            float dz = MathF.Abs(toStop.Z);
            if (horizDist <= BotBrain.SettleExitRadius && dz <= BotBrain.SettleMaxVerticalDelta
                && _dwellSpeedSamples.Count < MaxTelemetrySamples)
            {
                _dwellSpeedSamples.Add(horizSpeed);
            }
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

        // Dispatch Stage 12 ArrivalHold BEFORE EvaluateWave7Reward's additive progress, time, damage, or
        // extra smoothness penalties while preserving action/position/health history updates intact.
        if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
        {
            float s12Potential = Potential(a, p.Origin);
            a.PrevPotential = s12Potential;
            if (s12Potential < a.BestPotential) { a.BestPotential = s12Potential; a.BestStep = a.Step; }
            if (a.Step <= 1 || a.Step - a.RecentAnchorStep >= StuckAnchorPeriod)
            {
                a.RecentAnchor = p.Origin;
                a.RecentAnchorStep = a.Step;
            }
            a.PrevHealth = Vitality(p);

            NeuralAction s12Act = a.Loco.LastAction;
            if (a.HasPrevAction)
            {
                float moveDot = s12Act.MoveForward * a.PrevMoveForward + s12Act.MoveRight * a.PrevMoveRight;
                if (moveDot < -0.5f)
                    a.LastReversalStep = a.Step;
            }
            a.PrevCrouch = s12Act.Crouch;
            a.HasPrevCrouch = true;
            a.HasPrevNeuralAccel = false;
            a.PrevYawDelta = s12Act.YawDelta;
            a.PrevPitchDelta = s12Act.PitchDelta;
            a.PrevMoveForward = s12Act.MoveForward;
            a.PrevMoveRight = s12Act.MoveRight;
            a.HasPrevAction = true;

            return EvaluateStage12ArrivalHold(a, out terminal, out truncatedOut);
        }

        float stepDt = MathF.Max(1e-4f, TickSeconds * _cfg.TicksPerStep);
        float dtScale = stepDt / ReferenceDecisionDt;
        float r = 0f;

        bool inDwell = false;

        // --- route progress (outside Dwell hold) ---
        float potential = Potential(a, p.Origin);
        float newProgress = a.BestPotential - potential;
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

        // --- bounded hostile team-relative turret fire-line exposure cost (Wave 9 S10/S9) ---
        // Strictly bounded (-0.015/step) so flag pickup (+8) and capture (+25..+55) credit remain untouched.
        if (a.Brain.InHostileTurretLos)
            r -= 0.015f * dtScale;

        // --- bounded training-only trajectory safety verifier penalty (Wave 16 F3, <= 0.10/decision; 0 on S12) ---
        if (a.SafetyVerifierPenalty > 0f)
            r -= a.SafetyVerifierPenalty;

        // --- W18-C safe-runway-gated optional speed shaping (S10/S11 only; off on S9/S12 and when pro_strafe=0) ---
        if (!inDwell)
            r += ComputeSafeOptionalSpeedStepBonus(a, progressQu, newProgress, dtScale);

        // --- calibrated Wave 7 smoothness penalties (Astra §5 table) ---
        NeuralAction act = a.Loco.LastAction;
        bool neuralOwnsCamera = a.Brain.LastControlMode == NeuralControlMode.FreeTraversal;
        float turnNorm = MathF.Abs(act.YawDelta) / NeuralAction.MaxYawRate
                       + MathF.Abs(act.PitchDelta) / NeuralAction.MaxPitchRate;

        if (neuralOwnsCamera)
        {
            if (TraversalController.GazeEnabled && a.Loco.Traversal.OwnerMode == TraversalOwnerMode.OrdinaryTraversal)
            {
                r -= 0.002f * a.Loco.TraversalDecisionMeanYawAccelNorm;
                a.HasPrevNeuralAccel = false;
            }
            else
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

            case CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera:
                r += EvaluateStage10Ctf(a, out terminal);
                if (terminal) return r;
                break;

            case CourseGenerator.Stage.WaypointCircuits:
                r += EvaluateStage11Circuit(a, out terminal);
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
            _captureSeconds += a.ArrivalTime;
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

        // Record timestamped [-250 ms, 0) pre-checkpoint speed median (excluding crossing sample itself).
        // Exclude incomplete overlapping post-windows (< 250 ms elapsed) rather than finalizing early (Astra F5).
        float crossTime = _world.Time;
        if (a.PendingCkptActive)
        {
            if (crossTime - a.PendingCkptCrossTime >= CheckpointSpeedWindowSeconds - 1e-4f && a.PendingCkptPostCount > 0)
                FinalizePendingCheckpointPostWindow(a);
            else
            {
                a.PendingCkptActive = false;
                a.PendingCkptPostCount = 0;
            }
        }
        float preMedian = MedianPreCheckpointSpeed(a, crossTime);

        if (a.Plan.Advance())
        {
            // Intermediate checkpoint: arm (0, +250 ms] post-checkpoint speed window, award +2 once, SnapGoal to next leg!
            a.PendingCkptActive = preMedian > 30f;
            a.PendingCkptCrossTime = crossTime;
            a.PendingCkptPreMedian = preMedian;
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
    /// Check unobstructed local stop-zone visibility (origin or eye LOS Fraction &gt;= 0.99) and a valid
    /// standable non-harmful floor span below <paramref name="origin"/> when <paramref name="field"/> is present.
    /// Shared by Stage 12 bounded reward/calm tracking and local brake-region corridor alignment.
    /// </summary>
    public static bool HasLocalStopLos(Vector3 origin, Vector3 stopTarget, NavField? field)
    {
        if (field is not null)
        {
            if (!field.TrySampleBelow(origin, out FloorSpan under))
                return false;
            NavContent content = (NavContent)under.Content;
            if ((content & NavContent.Standable) == 0
                || (content & (NavContent.Harmful | NavContent.Lethal | NavContent.Void)) != 0)
                return false;
        }

        if (Api.Services is null)
            return true;

        if ((stopTarget - origin).LengthSquared() <= 4f)
            return true;

        TraceResult trOrigin = Api.Trace.Trace(origin, Vector3.Zero, Vector3.Zero, stopTarget, MoveFilter.NoMonsters, null);
        if (!trOrigin.StartSolid && !trOrigin.AllSolid && trOrigin.Fraction >= 0.99f)
            return true;

        Vector3 eyeOffset = new(0f, 0f, 24f);
        TraceResult trEye = Api.Trace.Trace(origin + eyeOffset, Vector3.Zero, Vector3.Zero,
            stopTarget + eyeOffset, MoveFilter.NoMonsters, null);
        return !trEye.StartSolid && !trEye.AllSolid && trEye.Fraction >= 0.99f;
    }

    /// <summary>
    /// Probe up to 8 horizontal angles (45 deg steps) with a 160 qu player-hull sweep and downward floor
    /// checks (<c>Fraction &lt; 1 &amp;&amp; PlaneNormal.Z &gt; 0.7</c>) across [24..160] including exact endpoint 160 qu,
    /// rejecting missing or non-standable/harmful navfield spans so Stage 12's 200 qu/s displacement
    /// impulse never pushes the bot off a ledge, into a wall, or into void/hazards.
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
        ReadOnlySpan<float> sampleDists = stackalloc float[] { 24f, 48f, 72f, 96f, 120f, 144f, 160f };

        for (int k = 0; k < 8; k++)
        {
            float ang = baseAngle + k * (MathF.PI * 0.25f);
            var dir = new Vector3(MathF.Cos(ang), MathF.Sin(ang), 0f);
            Vector3 end = start + dir * probeDist;

            TraceResult horizTr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, p);
            if (horizTr.StartSolid || horizTr.AllSolid || horizTr.Fraction < 0.99f)
                continue;

            // Verify continuous solid standable non-harmful floor along [24..160] including exact 160 qu.
            bool floorOk = true;
            for (int si = 0; si < sampleDists.Length; si++)
            {
                Vector3 sample = start + dir * sampleDists[si];
                TraceResult floorTr = Api.Trace.Trace(sample, mins, maxs,
                    sample - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, p);
                if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                {
                    floorOk = false;
                    break;
                }
                if (field is not null)
                {
                    if (!field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                        || ((NavContent)under.Content & NavContent.Standable) == 0
                        || ((NavContent)under.Content & (NavContent.Harmful | NavContent.Lethal | NavContent.Void)) != 0)
                    {
                        floorOk = false;
                        break;
                    }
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

    private void UpdateStage12DwellTick(Agent a, float tickDt, bool wasInGrace, bool prevGround, bool ordinaryJumpThisTick)
    {
        if (wasInGrace)
        {
            a.DwellGraceRemaining = MathF.Max(0f, a.DwellGraceRemaining - tickDt);
            return;
        }

        Player p = a.Player;
        if (p.IsDead || p.Health <= 0f)
        {
            if (!a.DwellCompleted && !a.DwellReachedTargetInStep)
                a.DwellAccumulated = 0f;
            return;
        }

        Vector3 toStop = a.StopTarget - p.Origin;
        float horizDist = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
        float dz = MathF.Abs(toStop.Z);
        float horizSpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);

        // Track dwell telemetry ONLY when inside the stop zone (<= 64 qu, |dz| <= 48 qu).
        if (horizDist <= BotBrain.SettleExitRadius && dz <= BotBrain.SettleMaxVerticalDelta)
        {
            _dwellSeconds += tickDt;
            if (prevGround && !p.OnGround)
            {
                _dwellTakeoffs++;
                a.EpisodeDwellTakeoffs++;
                if (ordinaryJumpThisTick)
                {
                    _dwellCommandedJumps++;
                    a.EpisodeDwellCommandedJumps++;
                }
                else
                {
                    _dwellContactLosses++;
                    a.EpisodeDwellContactLosses++;
                }
            }
            a.HadMeasuredDwellTickThisStep = true;
        }

        if (a.DwellCompleted || a.DwellReachedTargetInStep)
            return;

        bool held = a.Brain.LastInput.ButtonJump
            || a.Brain.IsJumpHeld(_world.Time)
            || (!a.Brain.IsSettleGuardEngaged && a.Loco.RawRequestedAction.Jump);
        bool validStopLos = HasLocalStopLos(p.Origin, a.StopTarget, _field);

        bool calmTick = prevGround
            && p.OnGround
            && !held
            && horizDist <= BotBrain.SettleInnerRadius
            && dz <= BotBrain.SettleMaxVerticalDelta
            && horizSpeed < a.DwellCalmSpeedLimit
            && validStopLos;

        if (calmTick)
        {
            a.DwellAccumulated += tickDt;
            float frac = MathF.Min(1f, a.DwellAccumulated / MathF.Max(1e-4f, a.DwellDuration));
            if (frac > a.DwellH)
                a.DwellH = frac;
            if (a.DwellAccumulated >= a.DwellDuration)
                a.DwellReachedTargetInStep = true;
        }
        else
        {
            // Strict continuous hold: any failing tick resets DwellAccumulated to 0 while DwellH retains HWM.
            a.DwellAccumulated = 0f;
        }
    }

    private float EvaluateStage12ArrivalHold(Agent a, out bool terminal, out bool truncatedOut)
    {
        terminal = false;
        truncatedOut = false;
        Player p = a.Player;
        int maxSteps = Math.Max(1, _cfg.MaxSteps);

        // 1. Death / Void FIRST (no positive event on death).
        if (p.IsDead || p.Health <= 0f)
        {
            terminal = true;
            a.Outcome = 2;
            RecordS12RampAttempt(rawDwellCompleted: a.DwellCompleted
                && a.Brain.SettleGuardEngagedThinks == a.GuardEngagedThinksAtStart);
            return -8f;
        }
        if (p.Origin.Z < _course.World.WorldMins.Z - 512f)
        {
            terminal = true;
            a.Outcome = 3;
            RecordS12RampAttempt(rawDwellCompleted: a.DwellCompleted
                && a.Brain.SettleGuardEngagedThinks == a.GuardEngagedThinksAtStart);
            return -8f;
        }

        // 2. Quality Q in [0, 1] for the active phase executed this step.
        Vector3 toStop = a.StopTarget - p.Origin;
        float h = MathF.Sqrt(toStop.X * toStop.X + toStop.Y * toStop.Y);
        float z = MathF.Abs(toStop.Z);
        float x = MathF.Max(h / BotBrain.SettleInnerRadius, z / BotBrain.SettleMaxVerticalDelta);
        float v = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);
        float rawD = a.Distance.DistanceAt(p.Origin);
        float D = (rawD >= NavDistanceField.Unreachable || !float.IsFinite(rawD)) ? 8000f : MathF.Max(0f, rawD);

        NeuralAction act = a.Loco.LastAction;
        bool jumpActive = a.Brain.IsSettleGuardEngaged
            ? (a.Brain.LastInput.ButtonJump || a.Brain.IsJumpHeld(_world.Time))
            : (a.Brain.LastInput.ButtonJump || a.Brain.IsJumpHeld(_world.Time)
               || a.Loco.RawRequestedAction.Jump || act.Jump);
        bool neutralMove = a.Brain.IsSettleGuardEngaged
            ? a.Brain.LastInput.MoveValues == Vector3.Zero
            : (act.MoveForward == 0f && act.MoveRight == 0f);

        float f = 100f / (100f + v);
        float noJump = !jumpActive ? 1f : 0f;
        float grounded = p.OnGround ? 1f : 0f;
        float neutral = neutralMove ? 1f : 0f;
        float B = 0.1f + 0.5f * f + 0.2f * noJump + 0.1f * grounded + 0.1f * f * neutral;

        bool validLos = a.Phase != HoldPhase.Release && HasLocalStopLos(p.Origin, a.StopTarget, _field);

        float Q;
        if (a.Phase == HoldPhase.Release)
        {
            Q = 512f / (512f + D);
        }
        else if (x <= 1f && validLos)
        {
            Q = 0.5f + 0.5f * (1f - x) * B;
        }
        else
        {
            // Astra Wave 8 F2: steeper inward gradient across h <= 96 qu (tapering smoothly to original
            // by h = 160 qu) with NO calm-B bonus outside 32 qu so bots cannot park early at 32–45 qu.
            float xEff = MathF.Max(x, 1f);
            float baseSlope = 0.02f + D / (512f + D);
            float w = (validLos && h < 256f) ? Math.Clamp((256f - h) / 192f, 0f, 1f) : 0f;
            float origCoeff = baseSlope * (1f + w * (1f - B));
            float nearCoeff = MathF.Max(0.5f, baseSlope);
            float coeff;
            if (validLos && h <= 96f)
                coeff = nearCoeff;
            else if (validLos && h < 160f)
            {
                float t = (h - 96f) / 64f;
                coeff = nearCoeff * (1f - t) + origCoeff * t;
            }
            else
                coeff = origCoeff;
            Q = 0.5f / (1f + (xEff - 1f) * coeff);
        }
        Q = Math.Clamp(Q, 0f, 1f);

        // 3. Episode dwell & inward/release high-water marks (strictly non-renewable: bouncing in/out yields 0!).
        float deltaH = MathF.Max(0f, a.DwellH - a.DwellHPrev);
        a.DwellHPrev = a.DwellH;

        float deltaInward = 0f;
        if (!a.DwellCompleted && a.Phase != HoldPhase.Release)
        {
            float pInward = ComputeS12InwardPotential(h, z, v, rawD, p.OnGround, validLos);
            deltaInward = MathF.Max(0f, pInward - a.S12InwardH);
            if (deltaInward > 0f)
                a.S12InwardH = pInward;
        }

        float deltaRelease = 0f;
        if (a.Phase == HoldPhase.Release && a.S12ReleaseStartDist > 0f)
        {
            float relFrac = Math.Clamp(1f - D / MathF.Max(128f, a.S12ReleaseStartDist), 0f, 1f);
            deltaRelease = MathF.Max(0f, relFrac - a.S12ReleaseH);
            if (deltaRelease > 0f)
                a.S12ReleaseH = relFrac;
        }

        // 4. Explicit phase state machine — Approach NEVER falls through into Brake or Dwell.
        bool firstComplete = false;
        bool releaseArrival = false;
        float budgetLeft = MathF.Max(0f, 1f - a.Step / (float)maxSteps);
        float brakeDist = Math.Clamp(v * v / (2f * HoldBrakeDecel) + 0.15f * v, 160f, 384f);

        switch (a.Phase)
        {
            case HoldPhase.Approach:
                a.StopAtGoal = true;
                a.ArrivalMode = ArrivalSemantic.Stop;
                if (h <= brakeDist && z <= BotBrain.SettleMaxVerticalDelta && validLos)
                {
                    a.Phase = HoldPhase.Brake;
                    a.Urgency = BotBrain.ComputeStopLocalUrgency(h, z, validLos, a.ApproachUrgency, p.OnGround, v);
                }
                else
                {
                    a.Urgency = a.ApproachUrgency;
                }
                break;

            case HoldPhase.Brake:
                a.StopAtGoal = true;
                if (h <= BotBrain.SettleInnerRadius && z <= BotBrain.SettleMaxVerticalDelta && p.OnGround && validLos)
                {
                    a.Phase = HoldPhase.Dwell;
                    a.DwellGraceRemaining = 0.35f;
                    a.DwellAccumulated = 0f;
                    a.ArrivalMode = ArrivalSemantic.Hold;
                    a.Urgency = 0f;
                }
                else if (!validLos || z > BotBrain.SettleMaxVerticalDelta || h > brakeDist * 1.25f)
                {
                    a.Phase = HoldPhase.Approach;
                    a.ArrivalMode = ArrivalSemantic.Stop;
                    a.Urgency = a.ApproachUrgency;
                }
                else
                {
                    a.ArrivalMode = ArrivalSemantic.Stop;
                    a.Urgency = BotBrain.ComputeStopLocalUrgency(h, z, validLos, a.ApproachUrgency, p.OnGround, v);
                }
                break;

            case HoldPhase.Dwell:
                // Deferred displacement impulse: strict Tier 2 training ONLY (never in BenchMode), when grounded & calm.
                if (a.DisplacementStep > 0 && !a.DisplacementApplied
                    && !_cfg.BenchMode && _evalPolicy is null && a.S12Tier == 2
                    && a.DwellAccumulated >= a.DwellDuration * 0.45f
                    && !a.DwellReachedTargetInStep
                    && p.OnGround
                    && h <= BotBrain.SettleInnerRadius
                    && z <= BotBrain.SettleMaxVerticalDelta
                    && v < a.DwellCalmSpeedLimit
                    && !jumpActive
                    && validLos)
                {
                    a.DisplacementApplied = true;
                    float dispAngle = float.IsFinite(a.DisplacementBearing)
                        ? a.DisplacementBearing
                        : (float)(ActiveScenarioRng.NextDouble() * Math.Tau);
                    if (TryFindSafeDisplacementDirection(p, _field, dispAngle, out Vector3 safeDir))
                        p.Velocity += safeDir * 200f;
                }

                if (!a.DwellCompleted && (a.DwellReachedTargetInStep || a.DwellAccumulated >= a.DwellDuration))
                {
                    firstComplete = true;
                    a.DwellCompleted = true;
                    _dwellCompletions++;

                    // Phase 4 (Release): SnapGoal to release target WITHOUT resetting GRU hidden state!
                    a.Phase = HoldPhase.Release;
                    a.StopAtGoal = false;
                    a.ArrivalMode = ArrivalSemantic.PassThrough;
                    a.Urgency = a.ApproachUrgency;
                    TransitionLegPreservingRecurrentState(a, a.ReleaseTarget, a.ReleaseDistance!, nextLookahead: null);
                    a.S12ReleaseStartDist = MathF.Max(128f, Potential(a, p.Origin));
                    a.S12ReleaseH = 0f;
                }
                else if (h <= BotBrain.SettleInnerRadius && z <= BotBrain.SettleMaxVerticalDelta && validLos)
                {
                    a.StopAtGoal = true;
                    a.ArrivalMode = ArrivalSemantic.Hold;
                    a.Urgency = 0f;
                }
                else
                {
                    // Displaced outside 32 qu (including 32–160 qu ring) or invalid LOS: shared live urgency curve.
                    a.StopAtGoal = true;
                    a.ArrivalMode = ArrivalSemantic.Stop;
                    a.Urgency = BotBrain.ComputeStopLocalUrgency(h, z, validLos, a.ApproachUrgency, p.OnGround, v);
                }
                break;

            case HoldPhase.Release:
                a.StopAtGoal = false;
                a.ArrivalMode = ArrivalSemantic.PassThrough;
                a.Urgency = a.ApproachUrgency;
                if ((p.Origin - a.Target).LengthSquared() <= ArriveRadius * ArriveRadius)
                {
                    releaseArrival = true;
                    a.Arrived = true;
                    a.Outcome = 1;
                    a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
                    terminal = true;
                }
                break;
        }

        // 5. Exact bounded finite-horizon S12 step reward (live cost in [-(3.0/N), -(0.45/N)] applies on ALL
        // phases including grace; total non-renewable episode shaping 0.50*deltaInward + 0.50*deltaH +
        // 0.50*deltaRelease <= 1.50 guarantees BOTH lower and upper finite-horizon bounds unconditionally:
        // death-after-dwell in [4.5, 8.5] and timeout-after-dwell in [12.5, 16.5], even on worst-case late dwell).
        float r = -(3.0f / maxSteps) * (1f - 0.85f * Q)
            + S12InwardShapingWeight * deltaInward
            + S12DwellShapingWeight * deltaH
            + S12ReleaseShapingWeight * deltaRelease
            + (firstComplete ? 15f : 0f)
            + (releaseArrival ? (10f + 30f * budgetLeft) : 0f);

        if (terminal)
        {
            RecordS12RampAttempt(rawDwellCompleted: a.DwellCompleted
                && a.Brain.SettleGuardEngagedThinks == a.GuardEngagedThinksAtStart);
            return r;
        }

        // 6. S12 deadline is a genuine terminal (terminal = true, truncatedOut = false, Outcome 4).
        if (a.Step >= maxSteps)
        {
            terminal = true;
            truncatedOut = false;
            a.Outcome = 4;
            if (_cfg.StuckReport) ReportStuck(a);
            RecordS12RampAttempt(rawDwellCompleted: a.DwellCompleted
                && a.Brain.SettleGuardEngagedThinks == a.GuardEngagedThinksAtStart);
            return r;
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
        a.DetourActive = false;
        a.DetourPoint = Vector3.Zero;
        a.LegChangeCountdown = 8;
        a.StagnantDetour.Reset(a.Player.Origin, a.Distance.DistanceAt(a.Player.Origin),
            a.Player.LastTeleportTime, a.Player.JumpPadCount, resetDiagnostics: false);
        a.Loco.SnapGoal(nextGoal);
        RefreshCorridor(a, updateDetour: false);
        a.PrevPotential = Potential(a, a.Player.Origin);
        a.RouteStartTime = _world.Time;
        a.BestPotential = a.PrevPotential;
        a.BestStep = a.Step;
        a.ClosestTargetDist = (a.Player.Origin - a.Target).Length();
    }

    // ---- helpers ----

    private static float MedianPreCheckpointSpeed(Agent a, float crossTime)
    {
        if (a.RecentSpeedCount == 0) return 0f;
        Span<float> buf = stackalloc float[32];
        int n = 0;
        for (int i = 0; i < a.RecentSpeedCount; i++)
        {
            float t = a.RecentSpeedTimes[i];
            if (t >= crossTime - 1e-5f) continue; // strictly exclude crossing sample itself
            if (crossTime - t > CheckpointSpeedWindowSeconds + 1e-4f) continue;
            buf[n++] = a.RecentSpeedValues[i];
        }
        return n > 0 ? Median(buf[..n]) : 0f;
    }

    private void FinalizePendingCheckpointPostWindow(Agent a)
    {
        if (a.PendingCkptPreMedian > 30f && a.PendingCkptPostCount > 0)
        {
            Span<float> buf = stackalloc float[32];
            int n = Math.Min(a.PendingCkptPostCount, buf.Length);
            a.PendingCkptPostValues.AsSpan(0, n).CopyTo(buf);
            float postMedian = Median(buf[..n]);
            _ckptSpeedRetentionSum += Math.Clamp(postMedian / a.PendingCkptPreMedian, 0f, 2f);
            _ckptSpeedRetentionCount++;
        }
        a.PendingCkptActive = false;
        a.PendingCkptPostCount = 0;
    }

    private static float Median(Span<float> values)
    {
        if (values.Length == 0) return 0f;
        values.Sort();
        int mid = values.Length / 2;
        return (values.Length & 1) == 1
            ? values[mid]
            : 0.5f * (values[mid - 1] + values[mid]);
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
