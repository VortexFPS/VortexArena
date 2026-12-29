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

public sealed partial class TrainingEnv
{
    /// <summary>
    /// Exclusive camera-ownership class recorded passively on every physics tick (Wave 11 F1 + Wave 15 F5).
    /// Strictly observational — never alters camera behavior, observations, actions, or rewards.
    /// </summary>
    public enum CameraOwnership : byte
    {
        FreeTraversal = 0,
        ExpertCombat = 1,
        MovementWeapon = 2,
        Braking = 3,
        SettledHold = 4,
        HandoffRecovery = 5,
    }

    public const int CameraOwnershipCount = 6;

    /// <summary>Maximum intervening grounded movement ticks allowed between chained ordinary jumps (Wave 11 F1).</summary>
    public const int HopChainMaxGroundedTicks = 8;

    /// <summary>Per-ownership tick-level camera telemetry summary (Wave 11 F1 + Wave 15 F5).</summary>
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
        double YawRateP95,
        double PctPitchExtreme = double.NaN,
        double YawJerkDegS2 = double.NaN,
        double YawJerkDegS3 = double.NaN,
        double YawAccelP99 = double.NaN);

    /// <summary>
    /// Raw integer counts, sums, and histogram bins exported for exact cross-shard pooling in Python (Wave 15 F5).
    /// Allocated ONLY on cold-path export (<c>--episode-json</c>), never on the tick path.
    /// </summary>
    public sealed record RawCameraHistogram(
        string Owner,
        long Ticks,
        long PitchUp60Ticks,
        long PitchDown60Ticks,
        long GazeTicks,
        long YawRateTicks,
        long YawAccelTicks,
        double YawAccelSqSum,
        long YawJerkTicks,
        double YawJerkSqSum,
        long Spin360Count,
        double EligibleSeconds,
        long[] GazeBins,
        long[] YawRateBins,
        long[] YawAccelBins);

    public sealed record RawTelemetryExport(
        RawCameraHistogram CameraAll,
        RawCameraHistogram[] CameraByOwner,
        long XySpeedTicks,
        double XySpeedSum,
        long[] XySpeedBins,
        long OrdSpeedTicks,
        double OrdSpeedSum,
        long[] OrdSpeedBins,
        long HopCount,
        long HopFrictionTicksSum,
        long ZeroLossHops,
        long StrafeEffTicks,
        double StrafeGainSum,
        double StrafeRefGainSum,
        long RecoveryEvents,
        double RecoveryDurationSum,
        double RecoveryMaxDuration,
        long RecoveryExceeded075,
        long DrillLaunchCount,
        double DrillLaunchSum,
        long DrillFirstLandCount,
        double DrillFirstLandSum,
        long Drill3sCount,
        double Drill3sSum,
        long Drill5sCount,
        double Drill5sSum,
        double[] XySpeedBinEdges,
        double[] OrdSpeedBinEdges,
        double[] GazeBinEdges,
        double[] YawRateBinEdges,
        double[] YawAccelBinEdges,
        MouseMetrics AllMouse);

    // Pool sums across shards. Unlike per-owner derivatives, include handoffs.
    public struct MouseMetrics
    {
        public long SkyTicks { get; internal set; }
        public long YawReversals { get; internal set; }
        public long PitchReversals { get; internal set; }
        public long Samples { get; internal set; }
        public double YawJerkSq { get; internal set; }
        public double PitchJerkSq { get; internal set; }
        public readonly double YawRms => Math.Sqrt(YawJerkSq / Math.Max(1, Samples));
        public readonly double PitchRms => Math.Sqrt(PitchJerkSq / Math.Max(1, Samples));
    }

    private MouseMetrics _mouse;

    internal struct MouseHistory
    {
        private Vector2 _rate, _accel;
        private int _count, _yawSign, _pitchSign;

        // Ignore sub-degree/s quantization noise, retain direction through pauses.
        private static bool Reversed(float rate, ref int sign)
        {
            if (MathF.Abs(rate) < 1f) return false;
            int previous = sign;
            sign = Math.Sign(rate);
            return previous * sign < 0;
        }

        public void Add(float dyaw, float dpitch, float dt, ref MouseMetrics total)
        {
            Vector2 rate = new Vector2(dyaw, dpitch) / dt;
            if (Reversed(rate.X, ref _yawSign)) total.YawReversals++;
            if (Reversed(rate.Y, ref _pitchSign)) total.PitchReversals++;
            Vector2 accel = (rate - _rate) / dt;
            if (_count >= 2)
            {
                Vector2 jerk = (accel - _accel) / dt;
                total.YawJerkSq += (double)jerk.X * jerk.X;
                total.PitchJerkSq += (double)jerk.Y * jerk.Y;
                total.Samples++;
            }
            _count++;
            _rate = rate;
            _accel = accel;
        }
    }

    /// <summary>Structured per-episode diagnostic record written by <c>--episode-json</c> (Wave 11 F1 + Wave 15 D1/F5).</summary>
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
        int EarlyBrakes,
        string ScenarioId = "",
        string OpeningObsSha256 = "",
        int EpisodeIndex = 0,
        int OccurrenceIndex = 0,
        string PairKey = "",
        string? DeathSubtype = null);

    // Preallocated O(1)-amortized 2.0-second sliding-window unwrapped-yaw min/max tracker for spin360_per_min.
    // Zero per-tick heap allocations after Agent construction.
    internal sealed class SpinWindow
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
        // Yaw accel: [0, 6000) deg/s^2 in 300 bins (20 deg/s^2) + [6000, 30000) in 240 bins (100 deg/s^2) + 1 overflow bin.
        private const int YawAccelFineBins = 300;
        private const int YawAccelCoarseBins = 240;
        private const int YawAccelTotalBins = YawAccelFineBins + YawAccelCoarseBins + 1;

        public long Ticks;
        public long PitchUp60Ticks;
        public long PitchDown60Ticks;
        public long GazeTicks;
        public long YawRateTicks;
        public long YawAccelTicks;
        public double YawAccelSqSum;
        public long YawJerkTicks;
        public double YawJerkSqSum;
        public long Spin360Count;
        public double EligibleSeconds;

        private readonly long[] _gazeHist = new long[GazeBins];
        private readonly long[] _yawRateHist = new long[YawRateTotalBins];
        private readonly long[] _yawAccelHist = new long[YawAccelTotalBins];

        public void Clear()
        {
            Ticks = 0;
            PitchUp60Ticks = 0;
            PitchDown60Ticks = 0;
            GazeTicks = 0;
            YawRateTicks = 0;
            YawAccelTicks = 0;
            YawAccelSqSum = 0.0;
            YawJerkTicks = 0;
            YawJerkSqSum = 0.0;
            Spin360Count = 0;
            EligibleSeconds = 0.0;
            Array.Clear(_gazeHist);
            Array.Clear(_yawRateHist);
            Array.Clear(_yawAccelHist);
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

        public void RecordYawAccel(float absDegPerSec2)
        {
            int bin;
            if (absDegPerSec2 < 6000f)
                bin = Math.Clamp((int)(absDegPerSec2 * 0.05f), 0, YawAccelFineBins - 1);
            else if (absDegPerSec2 < 30000f)
                bin = YawAccelFineBins + Math.Clamp((int)((absDegPerSec2 - 6000f) * 0.01f), 0, YawAccelCoarseBins - 1);
            else
                bin = YawAccelTotalBins - 1;
            _yawAccelHist[bin]++;
            YawAccelTicks++;
            YawAccelSqSum += (double)absDegPerSec2 * absDegPerSec2;
        }

        public void RecordYawJerk(float absDegPerSec3)
        {
            YawJerkTicks++;
            YawJerkSqSum += (double)absDegPerSec3 * absDegPerSec3;
        }

        public double PitchUp60Pct => Ticks > 0 ? 100.0 * PitchUp60Ticks / Ticks : double.NaN;
        public double PitchDown60Pct => Ticks > 0 ? 100.0 * PitchDown60Ticks / Ticks : double.NaN;
        public double PctPitchExtreme => Ticks > 0 ? 100.0 * (PitchUp60Ticks + PitchDown60Ticks) / Ticks : double.NaN;
        public double Spin360PerMin => EligibleSeconds > 1e-6 ? Spin360Count / (EligibleSeconds / 60.0) : double.NaN;
        public double YawJerkDegS2 => YawAccelTicks > 0 ? Math.Sqrt(YawAccelSqSum / YawAccelTicks) : double.NaN;
        public double YawJerkDegS3 => YawJerkTicks > 0 ? Math.Sqrt(YawJerkSqSum / YawJerkTicks) : double.NaN;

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

        public double YawAccelPercentile(double p)
        {
            if (YawAccelTicks == 0) return double.NaN;
            double target = p * YawAccelTicks;
            long cum = 0;
            for (int b = 0; b < YawAccelTotalBins; b++)
            {
                long cnt = _yawAccelHist[b];
                if (cum + cnt >= target)
                {
                    double frac = cnt > 0 ? Math.Clamp((target - cum) / cnt, 0.0, 1.0) : 0.5;
                    if (b < YawAccelFineBins)
                        return (b + frac) * 20.0;
                    if (b < YawAccelFineBins + YawAccelCoarseBins)
                        return 6000.0 + ((b - YawAccelFineBins) + frac) * 100.0;
                    return 30000.0;
                }
                cum += cnt;
            }
            return 30000.0;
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
            YawRateP95: YawRatePercentile(0.95),
            PctPitchExtreme: PctPitchExtreme,
            YawJerkDegS2: YawJerkDegS2,
            YawJerkDegS3: YawJerkDegS3,
            YawAccelP99: YawAccelPercentile(0.99));

        public RawCameraHistogram ExportRaw(string ownerName) => new(
            Owner: ownerName,
            Ticks: Ticks,
            PitchUp60Ticks: PitchUp60Ticks,
            PitchDown60Ticks: PitchDown60Ticks,
            GazeTicks: GazeTicks,
            YawRateTicks: YawRateTicks,
            YawAccelTicks: YawAccelTicks,
            YawAccelSqSum: YawAccelSqSum,
            YawJerkTicks: YawJerkTicks,
            YawJerkSqSum: YawJerkSqSum,
            Spin360Count: Spin360Count,
            EligibleSeconds: EligibleSeconds,
            GazeBins: (long[])_gazeHist.Clone(),
            YawRateBins: (long[])_yawRateHist.Clone(),
            YawAccelBins: (long[])_yawAccelHist.Clone());

        public static double[] BuildGazeBinEdges()
        {
            var edges = new double[GazeBins + 1];
            for (int i = 0; i <= GazeBins; i++)
                edges[i] = i * 0.25;
            return edges;
        }

        public static double[] BuildYawRateBinEdges()
        {
            var edges = new double[YawRateTotalBins + 1];
            for (int i = 0; i <= YawRateFineBins; i++)
                edges[i] = i * 2.0;
            for (int i = 1; i <= YawRateCoarseBins; i++)
                edges[YawRateFineBins + i] = 2000.0 + i * 50.0;
            edges[YawRateTotalBins] = 12000.0;
            return edges;
        }

        public static double[] BuildYawAccelBinEdges()
        {
            var edges = new double[YawAccelTotalBins + 1];
            for (int i = 0; i <= YawAccelFineBins; i++)
                edges[i] = i * 20.0;
            for (int i = 1; i <= YawAccelCoarseBins; i++)
                edges[YawAccelFineBins + i] = 6000.0 + i * 100.0;
            edges[YawAccelTotalBins] = 30000.0;
            return edges;
        }
    }

    // ---- Wave 11 F1 + Wave 15 F5 tick-level accumulators (preallocated, zero per-tick allocs) ----
    private const int SpeedFineBins = 1000;   // [0, 2000) qu/s @ 2 qu/s
    private const int SpeedCoarseBins = 200;  // [2000, 6000) qu/s @ 20 qu/s
    private const int SpeedTotalBins = SpeedFineBins + SpeedCoarseBins + 1;

    private readonly CameraAccumulator _cameraAll = new();
    private readonly CameraAccumulator[] _cameraByOwner =
    {
        new(), new(), new(), new(), new(), new(),
    };
    private readonly long[] _xySpeedHist = new long[SpeedTotalBins];
    private double _xySpeedSum;
    private long _xySpeedTicks;

    // F5 ordinary-locomotion speed (excludes weapon boosts, pads, teleports, swimming, ladders, jetpack).
    private readonly long[] _ordSpeedHist = new long[SpeedTotalBins];
    private double _ordSpeedSum;
    private long _ordSpeedTicks;

    // F5 strafe acceleration efficiency (actual clipped air gain / attainable reference air gain).
    private double _strafeGainSum;
    private double _strafeRefGainSum;
    private long _strafeEffTicks;

    // F5 handoff recovery bounds (recovery from ±90° to within ±25° in <= 0.75 s).
    private long _recoveryEvents;
    private double _recoveryDurationSum;
    private double _recoveryMaxDuration;
    private long _recoveryExceeded075;

    // F5 dedicated speed fixture checkpoints (launch, first landing, 3s, 5s).
    private long _drillLaunchCount;
    private double _drillLaunchSum;
    private long _drillFirstLandCount;
    private double _drillFirstLandSum;
    private long _drill3sCount;
    private double _drill3sSum;
    private long _drill5sCount;
    private double _drill5sSum;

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

    /// <summary>Per-ownership tick-level camera telemetry summary (Wave 11 F1 + Wave 15 F5).</summary>
    public CameraOwnershipMetrics GetCameraOwnershipTelemetry(CameraOwnership owner)
        => _cameraByOwner[(int)owner].Snapshot(owner);

    /// <summary>Export raw integer counts, sums, and histogram bins for exact cross-shard pooling (Wave 15 F5).</summary>
    public RawTelemetryExport GetRawTelemetry()
    {
        var byOwner = new RawCameraHistogram[CameraOwnershipCount];
        for (int i = 0; i < CameraOwnershipCount; i++)
            byOwner[i] = _cameraByOwner[i].ExportRaw(((CameraOwnership)i).ToString());

        return new RawTelemetryExport(
            CameraAll: _cameraAll.ExportRaw("All"),
            CameraByOwner: byOwner,
            XySpeedTicks: _xySpeedTicks,
            XySpeedSum: _xySpeedSum,
            XySpeedBins: (long[])_xySpeedHist.Clone(),
            OrdSpeedTicks: _ordSpeedTicks,
            OrdSpeedSum: _ordSpeedSum,
            OrdSpeedBins: (long[])_ordSpeedHist.Clone(),
            HopCount: _hopCount,
            HopFrictionTicksSum: _hopFrictionTicksSum,
            ZeroLossHops: _zeroLossHops,
            StrafeEffTicks: _strafeEffTicks,
            StrafeGainSum: _strafeGainSum,
            StrafeRefGainSum: _strafeRefGainSum,
            RecoveryEvents: _recoveryEvents,
            RecoveryDurationSum: _recoveryDurationSum,
            RecoveryMaxDuration: _recoveryMaxDuration,
            RecoveryExceeded075: _recoveryExceeded075,
            DrillLaunchCount: _drillLaunchCount,
            DrillLaunchSum: _drillLaunchSum,
            DrillFirstLandCount: _drillFirstLandCount,
            DrillFirstLandSum: _drillFirstLandSum,
            Drill3sCount: _drill3sCount,
            Drill3sSum: _drill3sSum,
            Drill5sCount: _drill5sCount,
            Drill5sSum: _drill5sSum,
            XySpeedBinEdges: BuildSpeedBinEdges(),
            OrdSpeedBinEdges: BuildSpeedBinEdges(),
            GazeBinEdges: CameraAccumulator.BuildGazeBinEdges(),
            YawRateBinEdges: CameraAccumulator.BuildYawRateBinEdges(),
            YawAccelBinEdges: CameraAccumulator.BuildYawAccelBinEdges(), AllMouse: _mouse);
    }

    private static double[] BuildSpeedBinEdges()
    {
        var edges = new double[SpeedTotalBins + 1];
        for (int i = 0; i <= SpeedFineBins; i++)
            edges[i] = i * 2.0;
        for (int i = 1; i <= SpeedCoarseBins; i++)
            edges[SpeedFineBins + i] = 2000.0 + i * 20.0;
        edges[SpeedTotalBins] = 6000.0;
        return edges;
    }

    private sealed partial class Agent
    {
        // Wave 11 F1 + Wave 15 F5 per-agent tick telemetry state (preallocated once per agent; zero per-tick allocs).
        public bool TickTelPrimed;
        public bool TickTelHasPrevYaw;
        public Vector3 TickTelPrevOrigin;
        public float TickTelPrevYaw, TickTelPrevPitch;
        public MouseHistory Mouse;
        public float TickTelPrevSignedYawRate;
        public bool TickTelHasPrevYawRate;
        public float TickTelPrevYawAccel;
        public bool TickTelHasPrevYawAccel;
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

        // Pre-tick velocity/ground snapshot for exact F4/F5 air acceleration efficiency.
        public Vector3 TickTelPreTickVel;
        public bool TickTelPreTickOnGround;
        public float TickTelPreTickPotential;

        // Per-episode F4 speed/efficiency reward accumulators (all value types, 0 allocs).
        public double EpEffWeightSum;
        public double EpEffWeightedSum;
        public long EpOrdHops;
        public long EpZeroLossHops;
        public double EpYawAccelNormSum;
        public long EpYawAccelNormCount;

        // Per-episode handoff recovery tracking.
        public bool EpRecoveryActive;
        public float EpRecoveryStartTime;

        // Per-episode dedicated speed drill checkpoint flags.
        public bool EpDrillLaunchRecorded;
        public bool EpDrillFirstLandRecorded;
        public bool EpDrill3sRecorded;
        public bool EpDrill5sRecorded;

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
        _mouse = default;
        for (int i = 0; i < _cameraByOwner.Length; i++)
            _cameraByOwner[i].Clear();
        Array.Clear(_xySpeedHist);
        _xySpeedSum = 0.0;
        _xySpeedTicks = 0;
        Array.Clear(_ordSpeedHist);
        _ordSpeedSum = 0.0;
        _ordSpeedTicks = 0;
        _strafeGainSum = 0.0;
        _strafeRefGainSum = 0.0;
        _strafeEffTicks = 0;
        _recoveryEvents = 0;
        _recoveryDurationSum = 0.0;
        _recoveryMaxDuration = 0.0;
        _recoveryExceeded075 = 0;
        _drillLaunchCount = 0;
        _drillLaunchSum = 0.0;
        _drillFirstLandCount = 0;
        _drillFirstLandSum = 0.0;
        _drill3sCount = 0;
        _drill3sSum = 0.0;
        _drill5sCount = 0;
        _drill5sSum = 0.0;
        _hopCount = 0;
        _hopFrictionTicksSum = 0;
        _zeroLossHops = 0;
        _dwellCommandedJumps = 0;
        _dwellContactLosses = 0;
        _guardEarlyBrakes = 0;
        _completedEpisodeRecords.Clear();
        _recordedEpisodeSeq = 0;
        _scenarioOccurrenceCounts.Clear();
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.Player is not null)
                ResetAgentTickTelemetryBaseline(a);
            a.EpisodeDwellTakeoffs = 0;
            a.EpisodeDwellCommandedJumps = 0;
            a.EpisodeDwellContactLosses = 0;
            if (!string.IsNullOrEmpty(a.LastScenarioKey))
                AssignEpisodeOccurrenceKey(a);
        }
    }

    private void ResetAgentTickTelemetryBaseline(Agent a)
    {
        Player p = a.Player;
        a.TickTelPrimed = true;
        a.TickTelHasPrevYaw = true;
        a.TickTelPrevOrigin = p.Origin;
        a.TickTelPrevYaw = p.ViewAngles.Y;
        a.TickTelPrevPitch = QMath.NormalizeSignedAngle(p.ViewAngles.X);
        a.Mouse = default;
        a.TickTelPrevSignedYawRate = 0f;
        a.TickTelHasPrevYawRate = false;
        a.TickTelPrevYawAccel = 0f;
        a.TickTelHasPrevYawAccel = false;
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
        a.EpEffWeightSum = 0.0;
        a.EpEffWeightedSum = 0.0;
        a.EpOrdHops = 0;
        a.EpZeroLossHops = 0;
        a.EpYawAccelNormSum = 0.0;
        a.EpYawAccelNormCount = 0;
        a.EpRecoveryActive = false;
        a.EpRecoveryStartTime = 0f;
        a.EpDrillLaunchRecorded = false;
        a.EpDrillFirstLandRecorded = false;
        a.EpDrill3sRecorded = false;
        a.EpDrill5sRecorded = false;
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
        if (TraversalController.GazeEnabled)
        {
            if (a.Loco.Traversal.WeaponCameraActive)
                return CameraOwnership.MovementWeapon;
            if (a.Loco.Traversal.InRecovery || a.EpRecoveryActive)
                return CameraOwnership.HandoffRecovery;
            return CameraOwnership.FreeTraversal;
        }
        NeuralAction last = a.Loco.LastAction;
        if (a.Brain.IsWeaponCommitActive(_world.Time) || last.Attack1 || last.Attack2 || last.WeaponSelect >= 0)
            return CameraOwnership.MovementWeapon;
        if (a.Loco.Traversal.InRecovery || a.EpRecoveryActive)
            return CameraOwnership.HandoffRecovery;
        return CameraOwnership.FreeTraversal;
    }

    private static bool IsAgentEarlyBraking(Agent a) => a.Loco.LastEarlyBrakeActive;

    private static int SpeedBinOf(float xySpeed)
    {
        if (xySpeed < 2000f)
            return Math.Clamp((int)(xySpeed * 0.5f), 0, SpeedFineBins - 1);
        if (xySpeed < 6000f)
            return SpeedFineBins + Math.Clamp((int)((xySpeed - 2000f) * 0.05f), 0, SpeedCoarseBins - 1);
        return SpeedTotalBins - 1;
    }

    private static double SpeedPercentileFromHist(long[] hist, long totalTicks, double p)
    {
        if (totalTicks == 0) return double.NaN;
        double target = p * totalTicks;
        long cum = 0;
        for (int b = 0; b < SpeedTotalBins; b++)
        {
            long cnt = hist[b];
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

    private void RecordXySpeed(float xySpeed)
    {
        _xySpeedHist[SpeedBinOf(xySpeed)]++;
        _xySpeedSum += xySpeed;
        _xySpeedTicks++;
    }

    private void RecordOrdSpeed(float xySpeed)
    {
        _ordSpeedHist[SpeedBinOf(xySpeed)]++;
        _ordSpeedSum += xySpeed;
        _ordSpeedTicks++;
    }

    private double XySpeedPercentile(double p) => SpeedPercentileFromHist(_xySpeedHist, _xySpeedTicks, p);
    private double OrdSpeedPercentile(double p) => SpeedPercentileFromHist(_ordSpeedHist, _ordSpeedTicks, p);

    /// <summary>
    /// Wave 11 F1 + Wave 15 F5 passive per-tick telemetry sampler invoked immediately after <c>_world.Frame(tickSec)</c>
    /// using the player's resolved view and velocity. Strictly observational with zero per-tick allocations.
    /// </summary>
    private void SampleTickTelemetry(Agent a, float tickSec)
    {
        Player p = a.Player;
        if (p.IsDead || p.Health <= 0f || p.DeadState != DeadFlag.No || p.IsObserver)
        {
            a.TickTelHasPrevYaw = false;
            a.TickTelHasPrevYawRate = false;
            a.TickTelHasPrevYawAccel = false;
            a.TickTelHasPrevOwner = false;
            a.TickTelHopActive = false;
            a.TickTelHopWasAirborne = false;
            a.TickTelHopLanded = false;
            a.TickTelInAssistedAir = false;
            a.TickTelGroundTicksSinceLand = 0;
            a.EpRecoveryActive = false;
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

        float signedPitch = QMath.NormalizeSignedAngle(p.ViewAngles.X);
        float yaw = p.ViewAngles.Y;
        float xySpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);

        // Track handoff recovery lifecycle when transitioning out of ExpertCombat or MovementWeapon.
        CameraOwnership rawOwner = ResolveCameraOwnership(a);
        if (!a.EpRecoveryActive
            && a.TickTelHasPrevOwner
            && (a.TickTelPrevOwner == CameraOwnership.ExpertCombat || a.TickTelPrevOwner == CameraOwnership.MovementWeapon)
            && (rawOwner == CameraOwnership.FreeTraversal || rawOwner == CameraOwnership.HandoffRecovery)
            && MathF.Abs(signedPitch) > TraversalController.HandoffRecoveryPitchBandDeg)
        {
            a.EpRecoveryActive = true;
            a.EpRecoveryStartTime = _world.Time;
            _recoveryEvents++;
            rawOwner = CameraOwnership.HandoffRecovery;
        }
        else if (a.EpRecoveryActive)
        {
            float recElapsed = MathF.Max(0f, _world.Time - a.EpRecoveryStartTime);
            if (MathF.Abs(signedPitch) <= TraversalController.HandoffRecoveryPitchBandDeg
                || rawOwner is CameraOwnership.ExpertCombat or CameraOwnership.MovementWeapon or CameraOwnership.SettledHold)
            {
                _recoveryDurationSum += recElapsed;
                if (recElapsed > _recoveryMaxDuration)
                    _recoveryMaxDuration = recElapsed;
                if (recElapsed > TraversalController.HandoffRecoveryMaxSeconds)
                    _recoveryExceeded075++;
                a.EpRecoveryActive = false;
            }
            else if (rawOwner == CameraOwnership.FreeTraversal)
            {
                rawOwner = CameraOwnership.HandoffRecovery;
            }
        }

        CameraOwnership owner = rawOwner;
        CameraAccumulator ownerBucket = _cameraByOwner[(int)owner];

        if (signedPitch < -35f && !(owner == CameraOwnership.ExpertCombat
            && p.Enemy is { IsFreed: false, DeadState: DeadFlag.No } enemy
            && enemy.Origin.Z > p.Origin.Z + 16f))
            _mouse.SkyTicks++;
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
            a.TickTelPrevPitch = signedPitch;
            a.Mouse = default;
            a.TickTelHasPrevYawRate = false;
            a.TickTelHasPrevYawAccel = false;
            a.TickTelSpinAll.SeedAtZero();
            a.TickTelSpinOwner.SeedAtZero();
            a.TickTelPrevOwner = owner;
            a.TickTelHasPrevOwner = true;
        }
        else
        {
            float dyaw = WrapAngleDelta(yaw - a.TickTelPrevYaw);
            if (tickSec > 1e-6f)
                a.Mouse.Add(dyaw, signedPitch - a.TickTelPrevPitch, tickSec, ref _mouse);
            a.TickTelPrevPitch = signedPitch;
            float signedYawRate = tickSec > 1e-6f ? dyaw / tickSec : 0f;
            float yawRate = MathF.Abs(signedYawRate);
            _cameraAll.RecordYawRate(yawRate);
            ownerBucket.RecordYawRate(yawRate);

            bool ownerChanged = !a.TickTelHasPrevOwner || owner != a.TickTelPrevOwner;
            if (ownerChanged)
            {
                a.TickTelHasPrevYawRate = false;
                a.TickTelHasPrevYawAccel = false;
            }
            else if (a.TickTelHasPrevYawRate && tickSec > 1e-6f)
            {
                float signedAccel = (signedYawRate - a.TickTelPrevSignedYawRate) / tickSec;
                float absAccel = MathF.Abs(signedAccel);
                _cameraAll.RecordYawAccel(absAccel);
                ownerBucket.RecordYawAccel(absAccel);

                if (owner == CameraOwnership.FreeTraversal)
                {
                    a.EpYawAccelNormSum += Math.Clamp(absAccel / TraversalController.MaxYawAccel, 0f, 1f);
                    a.EpYawAccelNormCount++;
                }

                if (a.TickTelHasPrevYawAccel)
                {
                    float absJerk = MathF.Abs((signedAccel - a.TickTelPrevYawAccel) / tickSec);
                    _cameraAll.RecordYawJerk(absJerk);
                    ownerBucket.RecordYawJerk(absJerk);
                }
                a.TickTelPrevYawAccel = signedAccel;
                a.TickTelHasPrevYawAccel = true;
            }
            a.TickTelPrevSignedYawRate = signedYawRate;
            a.TickTelHasPrevYawRate = true;

            if (a.TickTelSpinAll.AddDelta(tickSec, dyaw))
                _cameraAll.Spin360Count++;

            if (ownerChanged)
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

        // Ordinary bunnyhop chain tracking & F5 ordinary-locomotion speed / strafe-efficiency sampling.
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
                // F5: Ordinary locomotion speed excludes weapon boosts, pads, external impulses, teleports, swim/ladder/jetpack.
                RecordOrdSpeed(xySpeed);

                // F5 / F4: Air strafe acceleration efficiency on eligible ordinary airborne ticks.
                bool measureStrafeEff = !a.TickTelPreTickOnGround && !p.OnGround && tickSec > 1e-6f
                    && (TraversalController.ProStrafeEnabled || TraversalController.GazeEnabled
                        || TraversalController.ShadowEnabled || _cfg.BenchMode || _cfg.RecordEpisodes);
                if (measureStrafeEff)
                {
                    float prevSpd = MathF.Sqrt(a.TickTelPreTickVel.X * a.TickTelPreTickVel.X
                                             + a.TickTelPreTickVel.Y * a.TickTelPreTickVel.Y);
                    if (prevSpd > 100f)
                    {
                        MovementParameters mp = MovementParameters.FromCvars();
                        float refGain = TraversalController.ComputeReferenceMaxAirGain(
                            a.TickTelPreTickVel, in mp, p.IsDucked, p.ViewAngles, mp.MaxSpeed, tickSec);
                        if (refGain >= 0.1f)
                        {
                            float actualGain = MathF.Max(0f, xySpeed - prevSpd);
                            float clippedGain = MathF.Min(actualGain, refGain);
                            _strafeGainSum += clippedGain;
                            _strafeRefGainSum += refGain;
                            _strafeEffTicks++;

                            float curPot = Potential(a, p.Origin);
                            float posProg = MathF.Max(0f, a.TickTelPreTickPotential - curPot);
                            if (posProg > 0f)
                            {
                                float eff = Math.Clamp(actualGain / refGain, 0f, 1f);
                                a.EpEffWeightSum += posProg;
                                a.EpEffWeightedSum += posProg * eff;
                            }
                        }
                    }
                }

                // F5: Dedicated speed fixture checkpoints (launch, first landing, 3s, 5s).
                if (a.EpisodeSpeedDrill)
                {
                    float elapsed = _world.Time - a.EpisodeStartTime;
                    if (!a.EpDrillLaunchRecorded && dJump > 0)
                    {
                        a.EpDrillLaunchRecorded = true;
                        _drillLaunchCount++;
                        _drillLaunchSum += xySpeed;
                    }
                    else if (a.EpDrillLaunchRecorded && !a.EpDrillFirstLandRecorded && !a.TickTelPreTickOnGround && p.OnGround)
                    {
                        a.EpDrillFirstLandRecorded = true;
                        _drillFirstLandCount++;
                        _drillFirstLandSum += xySpeed;
                    }
                    if (!a.EpDrill3sRecorded && elapsed >= 3.0f)
                    {
                        a.EpDrill3sRecorded = true;
                        _drill3sCount++;
                        _drill3sSum += xySpeed;
                    }
                    if (!a.EpDrill5sRecorded && elapsed >= 5.0f)
                    {
                        a.EpDrill5sRecorded = true;
                        _drill5sCount++;
                        _drill5sSum += xySpeed;
                    }
                }

                if (dJump > 0)
                {
                    if (a.TickTelHopActive && (a.TickTelHopLanded || a.TickTelHopWasAirborne)
                        && a.TickTelGroundTicksSinceLand <= HopChainMaxGroundedTicks)
                    {
                        _hopCount++;
                        _hopFrictionTicksSum += a.TickTelGroundTicksSinceLand;
                        a.EpOrdHops++;
                        if (a.TickTelGroundTicksSinceLand == 0)
                        {
                            _zeroLossHops++;
                            a.EpZeroLossHops++;
                        }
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
        if ((!_cfg.RecordEpisodes && !_replayOutcomeRingActive) || _deathTelemetryAttached) return;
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

            string? infClass = args.Inflictor?.ClassName;
            bool isSelfKill = ReferenceEquals(args.Attacker, args.Target);
            bool isWeaponKill = args.Attacker is Player
                || (infClass is not null && GameWorld.IsProjectileClass(infClass));
            float inflictorDamage = args.Inflictor is not null && args.Inflictor.Dmg != 0f
                ? args.Inflictor.Dmg
                : args.Damage;
            float fallDistance = MathF.Max(0f, a.LastGroundedZ - a.Player.Origin.Z);
            bool hitSkyOrOob = IsDeathAtSkyOrOutOfBounds(a.Player.Origin, args.DeathType, infClass);

            // Compact zero-alloc death cause & Wave 16 F1 physics subtype classification for R4 hot-path ring.
            a.LastDeathCause = FailureReplayJson.ClassifyDeathCause(
                2, args.DeathType, infClass, isSelfKill);
            a.LastDeathSubtype = FailureReplayJson.ClassifyDeathSubtype(
                2, args.DeathType, infClass, inflictorDamage, fallDistance, hitSkyOrOob, isWeaponKill);

            // Diagnostic string interpolation ONLY when RecordEpisodes is enabled (cold bench diagnostics, never R4 training hot path!).
            if (_cfg.RecordEpisodes)
            {
                a.LastDeathType = string.IsNullOrEmpty(args.DeathType) ? "unknown" : args.DeathType;
                a.LastDeathInflictor = args.Inflictor is not null
                    ? $"{args.Inflictor.ClassName}#{args.Inflictor.Index}"
                    : null;
                a.LastDeathAttacker = args.Attacker is not null
                    ? $"{args.Attacker.ClassName}#{args.Attacker.Index}"
                    : null;
            }
            break;
        }
        return false;
    }

    private bool IsDeathAtSkyOrOutOfBounds(Vector3 origin, string? deathType, string? inflictorClass)
    {
        if (_course is not null && origin.Z < _course.World.WorldMins.Z - 64f)
            return true;

        bool relevant = (deathType is not null
                && (deathType.Contains("void", StringComparison.OrdinalIgnoreCase)
                    || deathType.Contains("fall", StringComparison.OrdinalIgnoreCase)))
            || (inflictorClass is not null && inflictorClass.Contains("trigger_hurt", StringComparison.OrdinalIgnoreCase));
        if (!relevant)
            return false;

        if (_field is not null
            && _field.TrySampleBelow(origin, out FloorSpan under)
            && under.Has(NavContent.Void))
        {
            return true;
        }

        if (Api.Services is not null)
        {
            int pc = Api.Trace.PointContents(origin);
            if ((pc & SuperContents.Sky) != 0)
                return true;

            TraceResult down = Api.Trace.Trace(origin, Vector3.Zero, Vector3.Zero,
                new Vector3(origin.X, origin.Y, origin.Z - 512f), MoveFilter.WorldOnly, null);
            if (!down.StartSolid && !down.AllSolid
                && (down.Fraction >= 1f
                    || (down.DpHitContents & SuperContents.Sky) != 0
                    || (down.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0))
            {
                return true;
            }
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

        ReplayDeathSubtype deathSubtypeEnum = a.Outcome switch
        {
            2 => a.LastDeathSubtype != ReplayDeathSubtype.None ? a.LastDeathSubtype : ReplayDeathSubtype.Unknown,
            3 => ReplayDeathSubtype.SkyDrop,
            _ => ReplayDeathSubtype.None,
        };
        string? deathSubtype = FailureReplayJson.DeathSubtypeName(deathSubtypeEnum);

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
            case CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera:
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
            EarlyBrakes: earlyBrakes,
            ScenarioId: a.LastScenarioKey,
            OpeningObsSha256: a.LastOpeningObsSha256,
            EpisodeIndex: a.LastEpisodeIndex,
            OccurrenceIndex: a.LastOccurrenceIndex,
            PairKey: a.LastPairKey,
            DeathSubtype: deathSubtype));
    }
}
