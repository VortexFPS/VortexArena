using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;

namespace VortexArena.Server.Bot.Neural;

public sealed partial class TrainingEnv
{
    /// <summary>
    /// Exclusive camera-ownership class recorded passively on every physics tick (Wave 11 F1).
    /// Strictly observational — never alters camera behavior, observations, actions, or rewards.
    /// </summary>
    public enum CameraOwnership : byte
    {
        FreeTraversal = 0,
        ExpertCombat = 1,
        MovementWeapon = 2,
        Braking = 3,
        SettledHold = 4,
    }

    public const int CameraOwnershipCount = 5;

    /// <summary>Maximum intervening grounded movement ticks allowed between chained ordinary jumps (Wave 11 F1).</summary>
    public const int HopChainMaxGroundedTicks = 8;

    /// <summary>Per-ownership tick-level camera telemetry summary (Wave 11 F1).</summary>
    public readonly record struct CameraOwnershipMetrics(
        CameraOwnership Owner,
        long Ticks,
        long GazeTicks,
        long YawRateTicks,
        double EligibleSeconds,
        double PitchUp60Pct,
        double PitchDown60Pct,
        double GazeSlipP50,
        double GazeSlipP90,
        double Spin360PerMin,
        double YawRateP95);

    /// <summary>Structured per-episode diagnostic record written by <c>--episode-json</c> (Wave 11 F1).</summary>
    public readonly record struct EpisodeTelemetryRecord(
        int EpisodeId,
        int AgentId,
        string Map,
        string Stage,
        string Outcome,
        int OutcomeCode,
        int Decisions,
        string? DeathType,
        string? Inflictor,
        string? Attacker,
        int ActiveLeg,
        int TotalLegs,
        string Phase,
        float ClosestDistance,
        float FinalPosX,
        float FinalPosY,
        float FinalPosZ,
        float TargetX,
        float TargetY,
        float TargetZ,
        int DetourDecisions,
        int Tier1Triggers,
        int Tier2Triggers,
        int BreadcrumbBacktracks,
        int SpanLoopDetections,
        int EdgeBans,
        int UnreachableRecoveries,
        int DwellTakeoffs,
        int DwellCommandedJumps,
        int DwellContactLosses,
        int EarlyBrakes);

    // Preallocated O(1)-amortized 2.0-second sliding-window unwrapped-yaw min/max tracker for spin360_per_min.
    // Zero per-tick heap allocations after Agent construction.
    private sealed class SpinWindow
    {
        private const int Cap = 512;
        private const int Mask = Cap - 1;
        private readonly double[] _t = new double[Cap];
        private readonly double[] _y = new double[Cap];
        private readonly int[] _minIdx = new int[Cap];
        private readonly int[] _maxIdx = new int[Cap];
        private int _seq;
        private int _headSeq;
        private int _minHead, _minTail;
        private int _maxHead, _maxTail;
        private double _elapsed;
        private double _unwrapped;
        private bool _seeded;

        public void Reset()
        {
            _seq = 0;
            _headSeq = 0;
            _minHead = 0;
            _minTail = 0;
            _maxHead = 0;
            _maxTail = 0;
            _elapsed = 0.0;
            _unwrapped = 0.0;
            _seeded = false;
        }

        public void SeedAtZero()
        {
            Reset();
            PushPoint(0.0, 0.0);
            _seeded = true;
        }

        /// <summary>
        /// Advance the 2-second unwrapped-yaw window by <paramref name="dt"/> seconds and <paramref name="dyaw"/>
        /// degrees. Returns true once when a non-overlapping window reaches &gt;= 360 deg abs net unwrapped yaw
        /// within 2.0 seconds, then re-anchors the window at the current point.
        /// </summary>
        public bool AddDelta(double dt, float dyaw)
        {
            if (!_seeded)
                SeedAtZero();

            _elapsed += dt;
            _unwrapped += dyaw;
            PushPoint(_elapsed, _unwrapped);

            double cutoff = _elapsed - 2.0 - 1e-6;
            while (_headSeq < _seq - 1 && (_seq - _headSeq > Cap - 1 || _t[_headSeq & Mask] < cutoff))
                _headSeq++;

            while (_minHead != _minTail && _minIdx[_minHead & Mask] < _headSeq)
                _minHead++;
            while (_maxHead != _maxTail && _maxIdx[_maxHead & Mask] < _headSeq)
                _maxHead++;

            double minY = _y[_minIdx[_minHead & Mask] & Mask];
            double maxY = _y[_maxIdx[_maxHead & Mask] & Mask];
            if (_unwrapped - minY >= 360.0 || maxY - _unwrapped >= 360.0)
            {
                double curT = _elapsed;
                double curY = _unwrapped;
                _seq = 0;
                _headSeq = 0;
                _minHead = 0;
                _minTail = 0;
                _maxHead = 0;
                _maxTail = 0;
                PushPoint(curT, curY);
                return true;
            }
            return false;
        }

        private void PushPoint(double t, double y)
        {
            int idx = _seq;
            _t[idx & Mask] = t;
            _y[idx & Mask] = y;
            _seq = idx + 1;

            while (_minHead != _minTail && _y[_minIdx[(_minTail - 1) & Mask] & Mask] >= y)
                _minTail--;
            _minIdx[_minTail & Mask] = idx;
            _minTail++;

            while (_maxHead != _maxTail && _y[_maxIdx[(_maxTail - 1) & Mask] & Mask] <= y)
                _maxTail--;
            _maxIdx[_maxTail & Mask] = idx;
            _maxTail++;
        }
    }

    // Preallocated fixed-bin camera accumulator (zero per-tick allocations; percentile aggregation only in GetTelemetry).
    private sealed class CameraAccumulator
    {
        // Gaze slip: [0, 180] deg in 720 bins (0.25 deg resolution).
        private const int GazeBins = 720;
        // Yaw rate: [0, 2000) deg/s in 1000 bins (2 deg/s) + [2000, 12000) in 200 bins (50 deg/s) + 1 overflow bin.
        private const int YawRateFineBins = 1000;
        private const int YawRateCoarseBins = 200;
        private const int YawRateTotalBins = YawRateFineBins + YawRateCoarseBins + 1;

        public long Ticks;
        public long PitchUp60Ticks;
        public long PitchDown60Ticks;
        public long GazeTicks;
        public long YawRateTicks;
        public long Spin360Count;
        public double EligibleSeconds;

        private readonly long[] _gazeHist = new long[GazeBins];
        private readonly long[] _yawRateHist = new long[YawRateTotalBins];

        public void Clear()
        {
            Ticks = 0;
            PitchUp60Ticks = 0;
            PitchDown60Ticks = 0;
            GazeTicks = 0;
            YawRateTicks = 0;
            Spin360Count = 0;
            EligibleSeconds = 0.0;
            Array.Clear(_gazeHist);
            Array.Clear(_yawRateHist);
        }

        public void RecordGazeSlip(float slipDeg)
        {
            int bin = Math.Clamp((int)(slipDeg * 4f), 0, GazeBins - 1);
            _gazeHist[bin]++;
            GazeTicks++;
        }

        public void RecordYawRate(float degPerSec)
        {
            int bin;
            if (degPerSec < 2000f)
                bin = Math.Clamp((int)(degPerSec * 0.5f), 0, YawRateFineBins - 1);
            else if (degPerSec < 12000f)
                bin = YawRateFineBins + Math.Clamp((int)((degPerSec - 2000f) * 0.02f), 0, YawRateCoarseBins - 1);
            else
                bin = YawRateTotalBins - 1;
            _yawRateHist[bin]++;
            YawRateTicks++;
        }

        public double PitchUp60Pct => Ticks > 0 ? 100.0 * PitchUp60Ticks / Ticks : double.NaN;
        public double PitchDown60Pct => Ticks > 0 ? 100.0 * PitchDown60Ticks / Ticks : double.NaN;
        public double Spin360PerMin => EligibleSeconds > 1e-6 ? Spin360Count / (EligibleSeconds / 60.0) : double.NaN;

        public double GazeSlipPercentile(double p)
        {
            if (GazeTicks == 0) return double.NaN;
            double target = p * GazeTicks;
            long cum = 0;
            for (int b = 0; b < GazeBins; b++)
            {
                long cnt = _gazeHist[b];
                if (cum + cnt >= target)
                {
                    double frac = cnt > 0 ? Math.Clamp((target - cum) / cnt, 0.0, 1.0) : 0.5;
                    return (b + frac) * 0.25;
                }
                cum += cnt;
            }
            return 180.0;
        }

        public double YawRatePercentile(double p)
        {
            if (YawRateTicks == 0) return double.NaN;
            double target = p * YawRateTicks;
            long cum = 0;
            for (int b = 0; b < YawRateTotalBins; b++)
            {
                long cnt = _yawRateHist[b];
                if (cum + cnt >= target)
                {
                    double frac = cnt > 0 ? Math.Clamp((target - cum) / cnt, 0.0, 1.0) : 0.5;
                    if (b < YawRateFineBins)
                        return (b + frac) * 2.0;
                    if (b < YawRateFineBins + YawRateCoarseBins)
                        return 2000.0 + ((b - YawRateFineBins) + frac) * 50.0;
                    return 12000.0;
                }
                cum += cnt;
            }
            return 12000.0;
        }

        public CameraOwnershipMetrics Snapshot(CameraOwnership owner) => new(
            Owner: owner,
            Ticks: Ticks,
            GazeTicks: GazeTicks,
            YawRateTicks: YawRateTicks,
            EligibleSeconds: EligibleSeconds,
            PitchUp60Pct: PitchUp60Pct,
            PitchDown60Pct: PitchDown60Pct,
            GazeSlipP50: GazeSlipPercentile(0.50),
            GazeSlipP90: GazeSlipPercentile(0.90),
            Spin360PerMin: Spin360PerMin,
            YawRateP95: YawRatePercentile(0.95));
    }

    // ---- Wave 11 F1 tick-level accumulators (preallocated, zero per-tick allocs) ----
    private const int SpeedFineBins = 1000;   // [0, 2000) qu/s @ 2 qu/s
    private const int SpeedCoarseBins = 200;  // [2000, 6000) qu/s @ 20 qu/s
    private const int SpeedTotalBins = SpeedFineBins + SpeedCoarseBins + 1;

    private readonly CameraAccumulator _cameraAll = new();
    private readonly CameraAccumulator[] _cameraByOwner =
    {
        new(), new(), new(), new(), new(),
    };
    private readonly long[] _xySpeedHist = new long[SpeedTotalBins];
    private double _xySpeedSum;
    private long _xySpeedTicks;
    private long _hopCount;
    private long _hopFrictionTicksSum;
    private long _zeroLossHops;
    private long _dwellCommandedJumps;
    private long _dwellContactLosses;
    private long _guardEarlyBrakes;

    // Optional episode-level structured diagnostics (allocated only when Config.RecordEpisodes == true).
    private readonly List<EpisodeTelemetryRecord> _completedEpisodeRecords = new();
    private int _recordedEpisodeSeq;
    private HookHandler<MutatorHooks.PlayerDiesArgs>? _onPlayerDies;
    private bool _deathTelemetryAttached;

    /// <summary>Completed structured episode records collected since construction or last <see cref="ClearTelemetry"/>.</summary>
    public IReadOnlyList<EpisodeTelemetryRecord> CompletedEpisodes => _completedEpisodeRecords;

    /// <summary>Per-ownership tick-level camera telemetry summary (Wave 11 F1).</summary>
    public CameraOwnershipMetrics GetCameraOwnershipTelemetry(CameraOwnership owner)
        => _cameraByOwner[(int)owner].Snapshot(owner);

    private sealed partial class Agent
    {
        // Wave 11 F1 per-agent tick telemetry state (preallocated once per agent; zero per-tick allocs).
        public bool TickTelPrimed;
        public bool TickTelHasPrevYaw;
        public Vector3 TickTelPrevOrigin;
        public float TickTelPrevYaw;
        public float TickTelPrevLastTeleportTime;
        public int TickTelPrevJumpPadCount;
        public long TickTelPrevGroundMoveTicks;
        public long TickTelPrevOrdinaryJumpCount;
        public long TickTelPrevKnockbackCount;
        public CameraOwnership TickTelPrevOwner;
        public bool TickTelHasPrevOwner;
        public bool TickTelHopActive;
        public bool TickTelHopWasAirborne;
        public bool TickTelHopLanded;
        public bool TickTelInAssistedAir;
        public int TickTelGroundTicksSinceLand;
        public readonly SpinWindow TickTelSpinAll = new();
        public readonly SpinWindow TickTelSpinOwner = new();

        // Episode-level diagnostic fields (for --episode-json; strings only populated when RecordEpisodes is true).
        public string? LastDeathType;
        public string? LastDeathInflictor;
        public string? LastDeathAttacker;
        public float ClosestTargetDist = float.MaxValue;
        public int EpisodeDwellTakeoffs;
        public int EpisodeDwellCommandedJumps;
        public int EpisodeDwellContactLosses;
        public long GuardEarlyBrakesAtStart;
    }

    private void ClearTickTelemetry()
    {
        _cameraAll.Clear();
        for (int i = 0; i < _cameraByOwner.Length; i++)
            _cameraByOwner[i].Clear();
        Array.Clear(_xySpeedHist);
        _xySpeedSum = 0.0;
        _xySpeedTicks = 0;
        _hopCount = 0;
        _hopFrictionTicksSum = 0;
        _zeroLossHops = 0;
        _dwellCommandedJumps = 0;
        _dwellContactLosses = 0;
        _guardEarlyBrakes = 0;
        _completedEpisodeRecords.Clear();
        _recordedEpisodeSeq = 0;
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.Player is not null)
                ResetAgentTickTelemetryBaseline(a);
            a.EpisodeDwellTakeoffs = 0;
            a.EpisodeDwellCommandedJumps = 0;
            a.EpisodeDwellContactLosses = 0;
        }
    }

    private void ResetAgentTickTelemetryBaseline(Agent a)
    {
        Player p = a.Player;
        a.TickTelPrimed = true;
        a.TickTelHasPrevYaw = true;
        a.TickTelPrevOrigin = p.Origin;
        a.TickTelPrevYaw = p.ViewAngles.Y;
        a.TickTelPrevLastTeleportTime = p.LastTeleportTime;
        a.TickTelPrevJumpPadCount = p.JumpPadCount;
        a.TickTelPrevGroundMoveTicks = p.PhysicsGroundMoveTicks;
        a.TickTelPrevOrdinaryJumpCount = p.PhysicsOrdinaryJumpCount;
        a.TickTelPrevKnockbackCount = p.PhysicsKnockbackCount;
        a.TickTelPrevOwner = CameraOwnership.FreeTraversal;
        a.TickTelHasPrevOwner = false;
        a.TickTelHopActive = false;
        a.TickTelHopWasAirborne = false;
        a.TickTelHopLanded = false;
        a.TickTelInAssistedAir = false;
        a.TickTelGroundTicksSinceLand = 0;
        a.TickTelSpinAll.SeedAtZero();
        a.TickTelSpinOwner.Reset();
    }

    private CameraOwnership ResolveCameraOwnership(Agent a)
    {
        if (a.Brain.LastControlMode == NeuralControlMode.SettledHold || a.Brain.IsSettleGuardEngaged)
            return CameraOwnership.SettledHold;
        if (a.Brain.LastControlMode == NeuralControlMode.CombatTracking)
            return CameraOwnership.ExpertCombat;
        if (a.Brain.IsSettleRecenterActive
            || IsAgentEarlyBraking(a)
            || (_cfg.Stage == CourseGenerator.Stage.ArrivalHold && a.Phase is HoldPhase.Brake or HoldPhase.Dwell)
            || (a.StopAtGoal && BotBrain.IsInsideLocalStopZone(a.Player.Origin, a.Target, _field)))
        {
            return CameraOwnership.Braking;
        }
        NeuralAction last = a.Loco.LastAction;
        if (a.Brain.IsWeaponCommitActive(_world.Time) || last.Attack1 || last.Attack2 || last.WeaponSelect >= 0)
            return CameraOwnership.MovementWeapon;
        return CameraOwnership.FreeTraversal;
    }

    private static bool IsAgentEarlyBraking(Agent a) => a.Loco.LastEarlyBrakeActive;

    private void RecordXySpeed(float xySpeed)
    {
        int bin;
        if (xySpeed < 2000f)
            bin = Math.Clamp((int)(xySpeed * 0.5f), 0, SpeedFineBins - 1);
        else if (xySpeed < 6000f)
            bin = SpeedFineBins + Math.Clamp((int)((xySpeed - 2000f) * 0.05f), 0, SpeedCoarseBins - 1);
        else
            bin = SpeedTotalBins - 1;
        _xySpeedHist[bin]++;
        _xySpeedSum += xySpeed;
        _xySpeedTicks++;
    }

    private double XySpeedPercentile(double p)
    {
        if (_xySpeedTicks == 0) return double.NaN;
        double target = p * _xySpeedTicks;
        long cum = 0;
        for (int b = 0; b < SpeedTotalBins; b++)
        {
            long cnt = _xySpeedHist[b];
            if (cum + cnt >= target)
            {
                double frac = cnt > 0 ? Math.Clamp((target - cum) / cnt, 0.0, 1.0) : 0.5;
                if (b < SpeedFineBins)
                    return (b + frac) * 2.0;
                if (b < SpeedFineBins + SpeedCoarseBins)
                    return 2000.0 + ((b - SpeedFineBins) + frac) * 20.0;
                return 6000.0;
            }
            cum += cnt;
        }
        return 6000.0;
    }

    /// <summary>
    /// Wave 11 F1 passive per-tick telemetry sampler invoked immediately after <c>_world.Frame(tickSec)</c>
    /// using the player's resolved view and velocity. Strictly observational with zero per-tick allocations.
    /// </summary>
    private void SampleTickTelemetry(Agent a, float tickSec)
    {
        Player p = a.Player;
        if (p.IsDead || p.Health <= 0f || p.DeadState != DeadFlag.No || p.IsObserver)
        {
            a.TickTelHasPrevYaw = false;
            a.TickTelHasPrevOwner = false;
            a.TickTelHopActive = false;
            a.TickTelHopWasAirborne = false;
            a.TickTelHopLanded = false;
            a.TickTelInAssistedAir = false;
            a.TickTelGroundTicksSinceLand = 0;
            a.TickTelSpinAll.Reset();
            a.TickTelSpinOwner.Reset();
            a.TickTelPrevOrigin = p.Origin;
            a.TickTelPrevLastTeleportTime = p.LastTeleportTime;
            a.TickTelPrevJumpPadCount = p.JumpPadCount;
            a.TickTelPrevGroundMoveTicks = p.PhysicsGroundMoveTicks;
            a.TickTelPrevOrdinaryJumpCount = p.PhysicsOrdinaryJumpCount;
            a.TickTelPrevKnockbackCount = p.PhysicsKnockbackCount;
            return;
        }

        if (!a.TickTelPrimed)
            ResetAgentTickTelemetryBaseline(a);

        long curGround = p.PhysicsGroundMoveTicks;
        long curJump = p.PhysicsOrdinaryJumpCount;
        long curKb = p.PhysicsKnockbackCount;
        long dGround = Math.Max(0, curGround - a.TickTelPrevGroundMoveTicks);
        long dJump = Math.Max(0, curJump - a.TickTelPrevOrdinaryJumpCount);
        long dKb = Math.Max(0, curKb - a.TickTelPrevKnockbackCount);

        bool padLaunch = p.JumpPadCount > a.TickTelPrevJumpPadCount;
        bool teleported = p.LastTeleportTime > 0f && p.LastTeleportTime != a.TickTelPrevLastTeleportTime;
        bool largeWarp = (p.Origin - a.TickTelPrevOrigin).LengthSquared() > 256f * 256f;
        bool discontinuity = padLaunch || teleported || largeWarp;

        CameraOwnership owner = ResolveCameraOwnership(a);
        CameraAccumulator ownerBucket = _cameraByOwner[(int)owner];

        float signedPitch = QMath.NormalizeSignedAngle(p.ViewAngles.X);
        float yaw = p.ViewAngles.Y;
        float xySpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);

        _cameraAll.Ticks++;
        _cameraAll.EligibleSeconds += tickSec;
        ownerBucket.Ticks++;
        ownerBucket.EligibleSeconds += tickSec;

        if (signedPitch < -60f)
        {
            _cameraAll.PitchUp60Ticks++;
            ownerBucket.PitchUp60Ticks++;
        }
        if (signedPitch > 60f)
        {
            _cameraAll.PitchDown60Ticks++;
            ownerBucket.PitchDown60Ticks++;
        }

        if (xySpeed > 180f)
        {
            float velYawDeg = MathF.Atan2(p.Velocity.Y, p.Velocity.X) * (180f / MathF.PI);
            float slipDeg = MathF.Abs(WrapAngleDelta(yaw - velYawDeg));
            _cameraAll.RecordGazeSlip(slipDeg);
            ownerBucket.RecordGazeSlip(slipDeg);
        }

        RecordXySpeed(xySpeed);

        if (discontinuity || !a.TickTelHasPrevYaw)
        {
            a.TickTelHasPrevYaw = true;
            a.TickTelPrevYaw = yaw;
            a.TickTelSpinAll.SeedAtZero();
            a.TickTelSpinOwner.SeedAtZero();
            a.TickTelPrevOwner = owner;
            a.TickTelHasPrevOwner = true;
        }
        else
        {
            float dyaw = WrapAngleDelta(yaw - a.TickTelPrevYaw);
            float yawRate = tickSec > 1e-6f ? MathF.Abs(dyaw) / tickSec : 0f;
            _cameraAll.RecordYawRate(yawRate);
            ownerBucket.RecordYawRate(yawRate);

            if (a.TickTelSpinAll.AddDelta(tickSec, dyaw))
                _cameraAll.Spin360Count++;

            if (!a.TickTelHasPrevOwner || owner != a.TickTelPrevOwner)
            {
                a.TickTelSpinOwner.SeedAtZero();
                a.TickTelPrevOwner = owner;
                a.TickTelHasPrevOwner = true;
            }
            else if (a.TickTelSpinOwner.AddDelta(tickSec, dyaw))
            {
                ownerBucket.Spin360Count++;
            }

            a.TickTelPrevYaw = yaw;
        }

        // Ordinary bunnyhop chain tracking using passive PlayerPhysics counters (chaining window = 8 grounded ticks).
        bool inWater = p.WaterLevel > 0 || (p.Flags & EntFlags.WaterJump) != 0;
        bool onLadder = p.LadderEntity is not null;
        bool assisted = discontinuity || p.UsingJetpack || dKb > 0;
        if (assisted || inWater || onLadder)
        {
            a.TickTelHopActive = false;
            a.TickTelHopWasAirborne = false;
            a.TickTelHopLanded = false;
            a.TickTelGroundTicksSinceLand = 0;
            if (assisted && !p.OnGround)
                a.TickTelInAssistedAir = true;
        }
        else
        {
            if (a.TickTelInAssistedAir && p.OnGround)
                a.TickTelInAssistedAir = false;

            if (!a.TickTelInAssistedAir)
            {
                if (dJump > 0)
                {
                    if (a.TickTelHopActive && (a.TickTelHopLanded || a.TickTelHopWasAirborne)
                        && a.TickTelGroundTicksSinceLand <= HopChainMaxGroundedTicks)
                    {
                        _hopCount++;
                        _hopFrictionTicksSum += a.TickTelGroundTicksSinceLand;
                        if (a.TickTelGroundTicksSinceLand == 0)
                            _zeroLossHops++;
                    }
                    a.TickTelHopActive = true;
                    a.TickTelHopWasAirborne = !p.OnGround;
                    a.TickTelHopLanded = false;
                    a.TickTelGroundTicksSinceLand = 0;
                }
                else if (a.TickTelHopActive)
                {
                    if (!a.TickTelHopLanded)
                    {
                        if (dGround > 0)
                        {
                            a.TickTelHopLanded = true;
                            a.TickTelGroundTicksSinceLand = (int)dGround;
                        }
                        else if (a.TickTelHopWasAirborne && p.OnGround)
                        {
                            a.TickTelHopLanded = true;
                            a.TickTelGroundTicksSinceLand = 0;
                        }
                        else if (!p.OnGround)
                        {
                            a.TickTelHopWasAirborne = true;
                        }
                    }
                    else
                    {
                        if (dGround > 0)
                        {
                            a.TickTelGroundTicksSinceLand += (int)dGround;
                        }
                        else if (!p.OnGround)
                        {
                            a.TickTelHopActive = false;
                            a.TickTelHopWasAirborne = false;
                            a.TickTelHopLanded = false;
                            a.TickTelGroundTicksSinceLand = 0;
                        }
                    }

                    if (a.TickTelHopLanded && a.TickTelGroundTicksSinceLand > HopChainMaxGroundedTicks)
                    {
                        a.TickTelHopActive = false;
                        a.TickTelHopWasAirborne = false;
                        a.TickTelHopLanded = false;
                        a.TickTelGroundTicksSinceLand = 0;
                    }
                }
            }
        }

        a.TickTelPrevOrigin = p.Origin;
        a.TickTelPrevLastTeleportTime = p.LastTeleportTime;
        a.TickTelPrevJumpPadCount = p.JumpPadCount;
        a.TickTelPrevGroundMoveTicks = curGround;
        a.TickTelPrevOrdinaryJumpCount = curJump;
        a.TickTelPrevKnockbackCount = curKb;
    }

    private void AttachDeathTelemetry()
    {
        if (!_cfg.RecordEpisodes || _deathTelemetryAttached) return;
        _onPlayerDies ??= OnLearnerPlayerDies;
        MutatorHooks.PlayerDies.Add(_onPlayerDies, HookOrder.Last);
        _deathTelemetryAttached = true;
    }

    private void DetachDeathTelemetry()
    {
        if (!_deathTelemetryAttached) return;
        if (_onPlayerDies is not null)
            MutatorHooks.PlayerDies.Remove(_onPlayerDies);
        _deathTelemetryAttached = false;
    }

    private bool OnLearnerPlayerDies(ref MutatorHooks.PlayerDiesArgs args)
    {
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (!ReferenceEquals(a.Player, args.Target)) continue;
            a.LastDeathType = string.IsNullOrEmpty(args.DeathType) ? "unknown" : args.DeathType;
            a.LastDeathInflictor = args.Inflictor is not null
                ? $"{args.Inflictor.ClassName}#{args.Inflictor.Index}"
                : null;
            a.LastDeathAttacker = args.Attacker is not null
                ? $"{args.Attacker.ClassName}#{args.Attacker.Index}"
                : null;
            break;
        }
        return false;
    }

    private void RecordEpisodeDiagnostic(Agent a)
    {
        if (!_cfg.RecordEpisodes) return;

        string outcomeStr = a.Outcome switch
        {
            1 => "arrived",
            2 => "died",
            3 => "fell",
            4 => "timeout",
            _ => "running",
        };

        string? deathType = a.Outcome switch
        {
            2 => a.LastDeathType ?? "unknown",
            3 => a.LastDeathType ?? "fell",
            _ => null,
        };

        int activeLeg;
        int totalLegs;
        string phase;
        switch (_cfg.Stage)
        {
            case CourseGenerator.Stage.WaypointCircuits:
                activeLeg = a.Plan?.Cursor ?? 0;
                totalLegs = a.Plan?.Count ?? 0;
                phase = "Circuit";
                break;
            case CourseGenerator.Stage.RealCtf:
                activeLeg = a.CtfIsCarrying ? 1 : 0;
                totalLegs = 2;
                phase = a.CtfIsCarrying ? "Carrying" : "Outbound";
                break;
            case CourseGenerator.Stage.ArrivalHold:
                activeLeg = (int)a.Phase;
                totalLegs = 4;
                phase = a.Phase.ToString();
                break;
            case CourseGenerator.Stage.CombatTraversal:
                activeLeg = 0;
                totalLegs = 1;
                phase = a.CombatKind.ToString();
                break;
            default:
                activeLeg = 0;
                totalLegs = 1;
                phase = "Traversal";
                break;
        }

        Vector3 pos = a.Player.Origin;
        float closestDist = float.IsFinite(a.ClosestTargetDist) && a.ClosestTargetDist < float.MaxValue
            ? a.ClosestTargetDist
            : (pos - a.Target).Length();
        int earlyBrakes = a.Brain is not null
            ? (int)Math.Max(0, a.Brain.SettleGuardEarlyBrakes - a.GuardEarlyBrakesAtStart)
            : 0;

        _completedEpisodeRecords.Add(new EpisodeTelemetryRecord(
            EpisodeId: _recordedEpisodeSeq++,
            AgentId: a.Index,
            Map: _world?.MapName ?? "",
            Stage: _cfg.Stage.ToString(),
            Outcome: outcomeStr,
            OutcomeCode: a.Outcome,
            Decisions: a.Step,
            DeathType: deathType,
            Inflictor: a.Outcome is 2 or 3 ? a.LastDeathInflictor : null,
            Attacker: a.Outcome is 2 or 3 ? a.LastDeathAttacker : null,
            ActiveLeg: activeLeg,
            TotalLegs: totalLegs,
            Phase: phase,
            ClosestDistance: closestDist,
            FinalPosX: pos.X,
            FinalPosY: pos.Y,
            FinalPosZ: pos.Z,
            TargetX: a.Target.X,
            TargetY: a.Target.Y,
            TargetZ: a.Target.Z,
            DetourDecisions: a.StagnantDetour.TotalDetourDecisions,
            Tier1Triggers: a.StagnantDetour.Tier1Triggers,
            Tier2Triggers: a.StagnantDetour.Tier2Triggers,
            BreadcrumbBacktracks: a.StagnantDetour.BreadcrumbBacktrackTriggers,
            SpanLoopDetections: a.StagnantDetour.SpanLoopDetections,
            EdgeBans: a.StagnantDetour.EdgeBanCount,
            UnreachableRecoveries: a.StagnantDetour.UnreachableRecoveryTriggers,
            DwellTakeoffs: a.EpisodeDwellTakeoffs,
            DwellCommandedJumps: a.EpisodeDwellCommandedJumps,
            DwellContactLosses: a.EpisodeDwellContactLosses,
            EarlyBrakes: earlyBrakes));
    }
}
