using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// One reinforcement-learning environment: a headless <see cref="GameWorld"/>, a roster of real bots in it,
/// and the episode machinery around them.
///
/// <para><b>It drives real bots through the real server loop.</b> Not a reduced-order movement model, not a
/// hand-rolled tick loop: <see cref="GameWorld.Frame"/>, stepped at the world's actual
/// <see cref="SimulationLoop.TickSeconds"/> with exact integer-tick neural cadence matching
/// <see cref="Config.TicksPerStep"/>.</para>
///
/// <para><b>The network stays in Python.</b> The trainer samples an action and sends it; the locomotor's
/// <see cref="NeuralLocomotor.UseExternalAction"/> path builds the observation and applies that action
/// without evaluating any weights here.</para>
///
/// <para>Not thread-safe: <see cref="Api"/> is process-ambient, so one env owns it while it steps.
/// Parallelism comes from several env host PROCESSES, which is also how the trainer scales past one core.</para>
/// </summary>
public sealed partial class TrainingEnv
{
    /// <summary>Config the trainer sends at handshake.</summary>
    public sealed class Config
    {
        /// <summary>Agents in this one world. Batching amortises the fixed per-tick cost by about 1.7x.</summary>
        public int Agents = 8;

        /// <summary>Sim ticks per policy action. 4 ticks at 64 Hz is a 16 Hz decision rate.</summary>
        public int TicksPerStep = 4;

        /// <summary>The episode cap every stage trains at: 900 policy steps.</summary>
        public const int DefaultMaxSteps = 900;

        /// <summary>Episode cap in policy steps.</summary>
        public int MaxSteps = DefaultMaxSteps;

        /// <summary>Emit a <c>[stuck]</c> line characterising where each timed-out agent stopped. Diagnostic.</summary>
        public bool StuckReport;

        /// <summary>Run the course acceptance tests. Off restores the pre-filter course pool, for A/B.</summary>
        public bool CourseFilters = true;

        /// <summary>Curriculum stage, which picks the course generator.</summary>
        public CourseGenerator.Stage Stage = CourseGenerator.Stage.Flat;

        /// <summary>Base seed. Episode N uses a derived seed, so a run reproduces exactly.</summary>
        public int Seed = 1;

        /// <summary>Probability an episode grants the movement weapons at all.</summary>
        public float WeaponChance = 1f;

        /// <summary>Probability an episode revokes the weapon permit partway through.</summary>
        public float PermitFlipChance = 0.35f;

        /// <summary>Probability an episode imposes a synthetic aim constraint.</summary>
        public float AimConstraintChance = 0.4f;

        /// <summary>Spend the per-think trace fan. Off is faster; on is what the live server does.</summary>
        public bool TraceFan = true;

        /// <summary>Content root for real-map stages. Ignored by generated-only stages.</summary>
        public string DataRoot = "";

        /// <summary>Comma-separated map names for real-map stages, or empty for "every installed map".</summary>
        public string MapList = "";

        /// <summary>
        /// EVAL ONLY (<c>--bench --policy --eval-held-out</c>): permit benchmarking a trained policy on
        /// <see cref="MapCourseSource.HeldOut"/> unseen maps. Rejected whenever <see cref="SetEvalPolicy"/> is not set.
        /// </summary>
        public bool AllowHeldOutForEvalOnly;

        /// <summary>
        /// True when driven by <c>--bench</c>: forces strict evaluation defaults (e.g. Stage 12 calm ramp off / Tier 2)
        /// even when evaluating via <c>--policy-external</c> or scripted/random actions.
        /// </summary>
        public bool BenchMode;

        /// <summary>
        /// Enable passive Wave 11 F1 tick-level camera and speed telemetry (strictly observational, zero per-tick allocs).
        /// Can be toggled off in tests to prove byte-exact behavioral invariance.
        /// </summary>
        public bool TickTelemetryEnabled = true;

        /// <summary>
        /// Collect per-episode structured diagnostics for <c>--episode-json</c> (including <c>MutatorHooks.PlayerDies</c>
        /// death cause / inflictor capture). Off by default in training for zero overhead.
        /// </summary>
        public bool RecordEpisodes;

        // ---- Wave 15 Pillar 1 (R4) failure replay configuration (all default empty/off) ----

        /// <summary>Root directory for R4 per-host atomic filesystem mailboxes (<c>--failure-replay-dir</c>).</summary>
        public string FailureReplayDir = "";

        /// <summary>Host index for R4 mailbox (<c>--failure-replay-host</c>, -1 when unset).</summary>
        public int FailureReplayHostId = -1;

        /// <summary>Run identifier written to R4 outbox events for cross-restart deduplication.</summary>
        public string FailureReplayRunId = "";

        /// <summary>Monotonic host generation number incremented across restarts.</summary>
        public int FailureReplayGeneration = 1;

        /// <summary>
        /// Active observation width for this environment (322, 576, or 608; 0 defaults to <see cref="NeuralObservation.Size"/> = 608).
        /// </summary>
        public int ObsSize;

        /// <summary>
        /// EVAL ONLY: read-only immutable qualification scenario manifest for paired <c>--bench</c> evaluation
        /// (no write access to any training failure-replay store).
        /// </summary>
        public IReadOnlyList<ReplayScenario>? ReadOnlyEvalManifest;
    }

    private readonly Config _cfg;
    private readonly int _obsSize;
    private readonly Random _rng;
    private readonly Random? _benchDrawRng;
    private Random? _benchStepRng;
    private bool _inBenchStep;

    /// <summary>
    /// Episode-draw RNG for <see cref="Reset"/> scenario selection. In <see cref="Config.BenchMode"/>,
    /// this stream is strictly isolated from <see cref="_benchStepRng"/> so no policy action, step count,
    /// or mid-episode event (such as Stage 9 <c>WeaponHandoff</c> enemy reveal) in episode <c>k</c>
    /// can ever advance or perturb episode <c>k+1</c>'s drawn scenario.
    /// </summary>
    private Random EpisodeDrawRng => _cfg.BenchMode ? _benchDrawRng! : _rng;

    private GameWorld _world = null!;
    private NavField _field = null!;
    private MapFeatures _features = null!;
    private NavDistanceField _distance = null!;
    private CourseGenerator.Course _course = null!;
    private MapCourseSource? _mapSource;

    /// <summary>Total circuit spawn/checkpoint candidates rejected because the settled player hull overlapped an active hurt volume.</summary>
    public long RejectedCircuitLethalPlacements { get; private set; }

    /// <summary>Course-filter accept/reject tallies, or null before any real-map episode or circuit rejection has been recorded.</summary>
    public string? CourseFilterStats =>
        _mapSource is not null
            ? _mapSource.FilterStats()
            : (RejectedCircuitLethalPlacements > 0
                ? $"course filters: rejected lethal-placement {RejectedCircuitLethalPlacements}"
                : null);
    private MapCourseSource.PreparedMap? _currentMap;
    private PolicyNetwork _dummyNet = null!;
    private NeuralBotService _service = null!;
    private PolicyNetwork? _evalPolicy;
    private NeuralSafetyVerifier? _safetyVerifier;

    /// <summary>Wave 20 W20-F1 optional training-only StepResult supervision trailer magic (<c>"SUP2"</c> LE).</summary>
    public const uint TrainSupervisionTrailerMagic = 0x32505553u;

    /// <summary>W19-B2 supervision flag: verified speed-drill jump opportunity at state <c>t</c>.</summary>
    public const byte TrainSupFlagSpeedJumpOpp = 0x01;

    /// <summary>W19-B2 supervision flag: safety verifier certified a discrete corrective action at state <c>t</c>.</summary>
    public const byte TrainSupFlagHazardCorrValid = 0x02;

    /// <summary>W19-B2 supervision flag: certified discrete corrective action requires <c>Jump=true</c>.</summary>
    public const byte TrainSupFlagHazardCorrJump = 0x04;

    /// <summary>
    /// True ONLY for real-map traversal, combat, CTF, and circuit stages (S6, S9, S10, S11) where the
    /// training-only <see cref="NeuralSafetyVerifier"/> is permitted to run (Wave 21 W21-A1).
    /// Excludes all generated/speed-drill/early stages (S1–S5, S7, S8), Stage 12 (<see cref="CourseGenerator.Stage.ArrivalHold"/>),
    /// and Stage 15 (<see cref="CourseGenerator.Stage.FastCaptureAndCamera"/>).
    /// </summary>
    public static bool StageSupportsSafetyVerifier(CourseGenerator.Stage stage) =>
        stage is CourseGenerator.Stage.RealMaps
            or CourseGenerator.Stage.CombatTraversal
            or CourseGenerator.Stage.RealCtf
            or CourseGenerator.Stage.WaypointCircuits;

    /// <summary>
    /// True ONLY in training mode (never BenchMode, never eval policy) on real-map traversal/combat/CTF/circuit
    /// stages (S6, S9, S10, S11 — never generated/speed-drill stages S1–S5, S7, S8, never Stage 12, and never
    /// Stage 15) when opt-in cvar <c>bot_neural_safety_verifier</c> is non-zero. Strictly 0 runtime cost when false (Wave 16 F3 / Wave 21 W21-A1).
    /// </summary>
    public bool IsSafetyVerifierActive =>
        IsTrainingCurriculumActive
        && StageSupportsSafetyVerifier(_cfg.Stage)
        && ReadTrainingCvar("bot_neural_safety_verifier", 0f) != 0f;

    /// <summary>
    /// Training-only effective short forecast horizon (64 Hz ticks) for <see cref="NeuralSafetyVerifier"/>
    /// (Wave 24 W24-B). Returns <see cref="NeuralSafetyVerifier.ShortForecastTicks"/> (32) unless
    /// <see cref="IsSafetyVerifierActive"/> is true and <c>bot_neural_safety_early_ticks &gt; 0</c> during
    /// live RL training (never <c>BenchMode</c>, never eval policy, strictly S6, S9, S10, S11), clamped to <c>[32, 64]</c>.
    /// </summary>
    public int EffectiveSafetyShortForecastTicks
    {
        get
        {
            if (!IsSafetyVerifierActive)
                return NeuralSafetyVerifier.ShortForecastTicks;
            int earlyTicks = (int)MathF.Round(ReadTrainingCvar("bot_neural_safety_early_ticks", 0f));
            if (earlyTicks <= 0)
                return NeuralSafetyVerifier.ShortForecastTicks;
            return Math.Clamp(earlyTicks, NeuralSafetyVerifier.ShortForecastTicks, NeuralSafetyVerifier.MaxEarlyShortForecastTicks);
        }
    }

    /// <summary>
    /// Training-only progress-filtered <c>SafeActionMask</c> gate (Wave 24 W24-C). Strictly requires
    /// <see cref="IsSafetyVerifierActive"/> (live RL training on S6, S9, S10, S11 only) and
    /// <c>bot_neural_safety_progress_mask != 0</c>.
    /// </summary>
    public bool SafetyProgressMaskActive =>
        IsSafetyVerifierActive
        && ReadTrainingCvar("bot_neural_safety_progress_mask", 0f) != 0f;

    /// <summary>
    /// True ONLY during live RL training (never <c>BenchMode</c>, never eval policy) when opt-in cvar
    /// <c>bot_neural_train_supervision</c> is non-zero. Strictly 0 wire overhead and 0 runtime cost when false (Wave 19 W19-B2).
    /// </summary>
    public bool TrainSupervisionActive =>
        IsTrainingCurriculumActive
        && ReadTrainingCvar("bot_neural_train_supervision", 0f) != 0f;

    /// <summary>
    /// True ONLY during live RL training (never <c>BenchMode</c>, never eval policy) on real-map non-S12
    /// traversal/combat/CTF/circuit stages (S6, S9, S10, S11, S15 — strictly excluding Stage 12
    /// <see cref="CourseGenerator.Stage.ArrivalHold"/> and all generated/early stages) when opt-in cvar
    /// <c>bot_neural_hazard_curriculum</c> is non-zero (Wave 22 W22-F1 explicit verified hazard-route curriculum
    /// and W22-F5 geometry-derived training map weights). Strictly false in BenchMode and eval!
    /// </summary>
    public bool HazardCurriculumActive =>
        IsTrainingCurriculumActive
        && (StageSupportsSafetyVerifier(_cfg.Stage) || _cfg.Stage == CourseGenerator.Stage.FastCaptureAndCamera)
        && ReadTrainingCvar("bot_neural_hazard_curriculum", 0f) != 0f;

    /// <summary>Training-only safety verifier instance (null until first active check when cvar=1).</summary>
    public NeuralSafetyVerifier? SafetyVerifier => _safetyVerifier;

    // O2 world reuse state (real maps): reuse the booted GameWorld via ResetMap for K consecutive episodes.
    private int _worldReuseCount;
    private CourseGenerator.Stage _worldStage;
    private bool _autoReset;
    private bool _hasCustomTicksPerThink;
    private SpawnSystem.FastTrainingSpawnConfig? _fastSpawnCfg;
    private int _worldStep;

    // Per-world-cycle cumulative episode counters (covers both auto-reset episodes and final batch).
    private int _cycleCompleted;
    private int _cycleArrived;
    private int _cycleDied;
    private int _cycleFell;
    private int _cycleTimedOut;
    private float _cycleArrivalTimeSum;
    private float _cycleRemainingSum;
    private readonly int[] _cycleBucketArrived = new int[RouteBuckets.Length];
    private readonly int[] _cycleBucketAttempts = new int[RouteBuckets.Length];

    /// <summary>Total active agent-steps where the submitted external action was consumed exactly once.</summary>
    public long CadenceConsumptions { get; private set; }

    /// <summary>Total active agent-steps where external action consumption deviated from 1:1 (must stay 0).</summary>
    public long CadenceMismatches { get; private set; }

    /// <summary>
    /// Run <paramref name="policy"/> inside the environment rather than accepting external actions. Pass
    /// null to go back to external actions. Takes effect at the next <see cref="Reset"/>.
    /// </summary>
    public void SetEvalPolicy(PolicyNetwork? policy)
    {
        if (policy is not null && policy.InputSize > _obsSize)
            throw new ArgumentException(
                $"Policy input size {policy.InputSize} exceeds configured environment observation size {_obsSize}.",
                nameof(policy));
        _evalPolicy = policy;
    }

    /// <summary>Switch curriculum stage (takes effect at the next <see cref="Reset"/>).</summary>
    public void SetStage(CourseGenerator.Stage stage)
    {
        ValidateStageAgentCount(stage, _cfg.Agents);
        _cfg.Stage = stage;
    }

    /// <summary>Current configured curriculum stage.</summary>
    public CourseGenerator.Stage Stage => _cfg.Stage;
    private bool AdvancedMovement => Stage is >= CourseGenerator.Stage.SpeedCorridor and <= CourseGenerator.Stage.CrylinkSpeedPull;
    private bool ClimbRoutes => Stage == CourseGenerator.Stage.BlasterHighClimb || Cvars.Bool("bot_neural_w26_weapons");
    private bool IsCaptureStage => Stage is CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera;
    private bool TimedCapture => Stage == CourseGenerator.Stage.FastCaptureAndCamera;

    internal bool RealMapSpeedSupervision => TrainSupervisionActive
        && Stage is CourseGenerator.Stage.RealMaps or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.WaypointCircuits
        && ReadTrainingCvar("bot_neural_real_map_speed_sup", 0f) != 0f;

    internal bool FastCaptureReward => IsTrainingCurriculumActive
        && (IsCaptureStage || Stage is CourseGenerator.Stage.RealMaps or CourseGenerator.Stage.WaypointCircuits)
        && ReadTrainingCvar("bot_neural_fast_capture_reward", 0f) != 0f;

    /// <summary>Wave 11 R6 S6 RealMaps training route category.</summary>
    public enum S6RouteMixKind : byte
    {
        Ordinary = 0,
        LongRoute = 1,
        HazardOrMultiLevel = 2,
    }

    private S6RouteMixKind _episodeS6Mix;
    private MapCourseSource.HazardRouteCategory _episodeHazardCategory;
    private MapCourseSource.HazardRouteCategory _episodeRealizedHazardCategory;
    private MapCourseSource.RouteGeometryFlags _episodeRouteGeometryFlags;

    /// <summary>
    /// True ONLY during live RL training (strictly false in <c>--bench</c> and when an evaluation policy is active).
    /// Gates all Wave 11 training-only curriculum mixes (R1, R3, R5, R6, R7).
    /// </summary>
    private bool IsTrainingCurriculumActive => !_cfg.BenchMode && _evalPolicy is null;

    /// <summary>True when the env is scoring its own policy and the trainer's actions are ignored.</summary>
    public bool IsEvaluating => _evalPolicy is not null;

    /// <summary>The live simulation tick duration (seconds), reflecting the loaded <c>sys_ticrate</c>.</summary>
    public float TickSeconds => _world?.Simulation.TickSeconds ?? SimulationLoop.TicRate;

    /// <summary>Total agent-episodes completed during the current world cycle (including auto-resets).</summary>
    public int CompletedAgentEpisodes => _cycleCompleted;

    private readonly List<Agent> _agents = new();
    private int _episodeIndex;

    private sealed partial class Agent
    {
        public int Index;
        public BotBrain Brain = null!;
        public Player Player = null!;
        public NeuralLocomotor Loco = null!;
        public int Step;
        public float EpisodeStartTime;
        public float RouteStartTime;
        public float PrevPotential;
        public float PrevHealth;
        public bool Done;
        public bool Arrived;
        public float ArrivalTime;
        public float StartPotential;

        /// <summary>How the episode ended: 0 running, 1 arrived, 2 died, 3 fell out of the world, 4 timed out.</summary>
        public int Outcome;
        public Vector3 Spawn;
        public Vector3 Target;

        public float BestPotential = float.MaxValue;
        public int BestStep;
        public Vector3 RecentAnchor;
        public int RecentAnchorStep;

        public int UnreachStreak;
        public int UnreachLongest;
        public int UnreachRecovered;
        public int UnreachColSpans = -1;
        public bool UnreachColAny;
        public bool UnreachNbrAny;

        public int RouteFlips;
        public int RouteSamples;
        public Vector3 PrevRouteDir;

        public NavDistanceField Distance = null!;
        /// <summary>Optional prebuilt next-leg distance field for composite cross-leg lookahead (Wave 7 D4/S10/S11).</summary>
        public NavDistanceField? NextDistance;
        // Reusable per-agent Dijkstra buffers so episode resets and auto-resets allocate zero LOH arrays.
        public float[]? DistBuffer;
        public int[]? NextBuffer;

        public bool WeaponPermit;
        public int PermitFlipStep;
        public bool AimConstraint;
        public Vector3 AimTarget;
        public float AimWeight;
        public float Urgency = 1f;

        // Synthetic Tier-B tactical signals during training so those inputs never sit at zero variance.
        public bool StopAtGoal;
        public Vector3 GoalVelocity;
        public int DangerStartStep = -1;
        public int DangerDuration;
        public Vector3 DangerDir;
        public float DangerUrgency;

        // Previous action values for true jerk (view acceleration + wishmove reversal) reward shaping.
        public bool HasPrevAction;
        public float PrevYawDelta;
        public float PrevPitchDelta;
        public float PrevMoveForward;
        public float PrevMoveRight;

        // Cadence verification snapshot before physics ticks.
        public long ThinksBeforeStep;

        public Vector3 CorridorNear;
        public Vector3 CorridorFar;
        public Vector3 PlannedCorridorNear;
        public readonly Vector3[] RibbonPoints = new Vector3[NeuralObservation.RouteSamples];
        public readonly float[] RibbonHazards = new float[NeuralObservation.RouteSamples];
        public readonly float[] RibbonExtra = new float[NeuralObservation.RibbonExtraFloats];
        public float LastDistanceHere = NavDistanceField.Unreachable;
        public bool HasPrecomputedRibbon;

        // Shared hull-safe same-layer stagnant escape detour (Wave 9 S6/S9/S11; NEVER rebases reward potential!).
        public readonly NeuralStagnantDetour StagnantDetour = new();
        public bool DetourActive;
        public Vector3 DetourPoint;
        public bool InHostileTurretLos;
        public int LegChangeCountdown;
        public S6RouteMixKind S6RouteKind;
        public MapCourseSource.HazardRouteCategory HazardCategory;
        public MapCourseSource.RouteGeometryFlags RouteGeometryFlags;
        public bool PendingHazardStatRecord;
        public MapCourseSource.HazardRouteCategory RequestedHazardCategory;
        public bool HazardFellBackToOrdinary;
        public float SafetyVerifierPenalty;
        public float PreviousSpeed, SpeedYaw, SpeedYawStep, SpeedYawAccel, SpeedJerk;
        public bool RewardedLanding;
        public int RewardedPulls;
        public SafetyVerificationResult LastSafetyVerification;
        public byte LastTrainSupFlags;
        public byte LastTrainSupMove;
        public uint LastTrainSupSafeMask;
    }

    public const string SingleLearnerObjectiveStageError =
        "Stages 9-12 require --agents 1, as does Stage 15 (single learner per world) to prevent peer combat/flag contamination and dead-row padding";

    /// <summary>Enforce single-learner isolation on Stages 9–12.</summary>
    public static void ValidateStageAgentCount(CourseGenerator.Stage stage, int agents)
    {
        if (IsObjectiveStage(stage) && agents != 1)
            throw new InvalidOperationException(SingleLearnerObjectiveStageError);
    }

    public TrainingEnv(Config cfg)
    {
        ValidateStageAgentCount(cfg.Stage, cfg.Agents);
        bool replayConfigured = !string.IsNullOrWhiteSpace(cfg.FailureReplayDir)
            || ReadTrainingCvar("bot_neural_failure_replay", 0f) != 0f;
        if (replayConfigured && cfg.Agents != 1)
            throw new InvalidOperationException("failure replay requires single learner (agents=1)");
        _cfg = cfg;
        int requestedObs = cfg.ObsSize == 0 ? NeuralObservation.Size : cfg.ObsSize;
        if (!NeuralLayoutDescriptor.IsSupportedInputSize(requestedObs))
            throw new ArgumentOutOfRangeException(
                nameof(cfg), requestedObs,
                $"Unsupported observation size {requestedObs}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}.");
        _obsSize = requestedObs;
        _rng = new Random(cfg.Seed);
        if (cfg.BenchMode)
            _benchDrawRng = new Random(cfg.Seed);
    }

    /// <summary>Default observation length (608).</summary>
    public static int ObservationSize => NeuralObservation.Size;

    /// <summary>Active observation length configured for this environment instance (322, 576, or 608).</summary>
    public int ActiveObservationSize => _obsSize;

    /// <summary>Agents in this env.</summary>
    public int AgentCount => _cfg.Agents;

    /// <summary>Sim seconds elapsed in the current world.</summary>
    public float Time => _world?.Time ?? 0f;

    /// <summary>Episodes (resets) started since construction, for the throughput report.</summary>
    public int EpisodeCount => _episodeIndex;

    /// <summary>Validated spawn position assigned to agent <paramref name="index"/> (for tests).</summary>
    public Vector3 AgentSpawn(int index) => _agents[index].Spawn;

    /// <summary>Current world origin of agent <paramref name="index"/> (for tests).</summary>
    public Vector3 AgentOrigin(int index) => _agents[index].Player.Origin;

    /// <summary>Target position assigned to agent <paramref name="index"/> (for tests).</summary>
    public Vector3 AgentTarget(int index) => _agents[index].Target;

    /// <summary>Whether agent <paramref name="index"/> has completed its episode in the current world cycle.</summary>
    public bool IsAgentDone(int index) => _agents[index].Done;

    /// <summary>Total neural thinks executed by agent <paramref name="index"/> (for lifecycle/cadence tests).</summary>
    public long AgentThinkCount(int index) => _agents[index].Loco.ThinkCount;

    /// <summary>Live GRU hidden state of agent <paramref name="index"/> (for recurrent lifecycle tests).</summary>
    public ReadOnlySpan<float> AgentHiddenState(int index) => _agents[index].Loco.HiddenState;

    /// <summary>Player entity for agent <paramref name="index"/> (for lifecycle tests).</summary>
    public Player AgentPlayer(int index) => _agents[index].Player;

    /// <summary>Active <see cref="GameWorld"/> instance (for deterministic integration tests).</summary>
    public GameWorld? World => _world;

    /// <summary>Active <see cref="BotBrain"/> for agent <paramref name="index"/> (for tests).</summary>
    public BotBrain AgentBrain(int index) => _agents[index].Brain;

    /// <summary>Whether a temporary stagnant escape detour is currently active for agent <paramref name="index"/> (for tests).</summary>
    public bool AgentDetourActive(int index) => _agents[index].DetourActive;

    /// <summary>Active temporary stagnant escape detour point for agent <paramref name="index"/> (for tests).</summary>
    public Vector3 AgentDetourPoint(int index) => _agents[index].DetourPoint;

    /// <summary>Shared stagnant/recovery detour instance for agent <paramref name="index"/> (for parity tests).</summary>
    public NeuralStagnantDetour AgentStagnantDetour(int index) => _agents[index].StagnantDetour;

    /// <summary>Wave 11 R6 S6 training route category assigned to agent <paramref name="index"/> (for tests).</summary>
    public S6RouteMixKind AgentS6RouteKind(int index) => _agents[index].S6RouteKind;

    /// <summary>Wave 22 W22-F1 realized route category assigned to agent <paramref name="index"/> (for tests).</summary>
    public MapCourseSource.HazardRouteCategory AgentHazardCategory(int index) => _agents[index].HazardCategory;

    /// <summary>Wave 22 W22-F1 verified route geometry flags observed on agent <paramref name="index"/>'s route (for tests).</summary>
    public MapCourseSource.RouteGeometryFlags AgentRouteGeometryFlags(int index) => _agents[index].RouteGeometryFlags;

    /// <summary>Best episode geodesic potential tracked for agent <paramref name="index"/> (for tests).</summary>
    public float AgentBestPotential(int index) => _agents[index].BestPotential;

    /// <summary>Most recent step safety verifier penalty applied to agent <paramref name="index"/> (for tests).</summary>
    public float AgentSafetyVerifierPenalty(int index) => _agents[index].SafetyVerifierPenalty;

    /// <summary>Active <see cref="MapCourseSource"/> (for tests).</summary>
    public MapCourseSource? MapSource => _mapSource;

    /// <summary>
    /// Zero-allocation copy of state-<c>t</c> training supervision flags and discrete corrective move indices
    /// (<c>0..8</c>) for all agents into caller-provided spans (Wave 19 W19-B2 compatibility overload).
    /// </summary>
    public void CopyTrainSupervision(Span<byte> flagsOut, Span<byte> moveOut)
    {
        int count = _agents.Count;
        if (flagsOut.Length < count)
            throw new ArgumentException($"need at least {count} bytes", nameof(flagsOut));
        if (moveOut.Length < count)
            throw new ArgumentException($"need at least {count} bytes", nameof(moveOut));
        for (int i = 0; i < count; i++)
        {
            Agent a = _agents[i];
            flagsOut[i] = a.LastTrainSupFlags;
            moveOut[i] = a.LastTrainSupMove;
        }
    }

    /// <summary>
    /// Zero-allocation copy of state-<c>t</c> training supervision flags, discrete corrective move indices
    /// (<c>0..8</c>), and 18-bit state-only safe-action masks (<c>0..0x3FFFF</c>) for all agents into
    /// caller-provided spans (Wave 20 W20-F1 <c>SUP2</c>).
    /// </summary>
    public void CopyTrainSupervision(Span<byte> flagsOut, Span<byte> moveOut, Span<uint> safeMaskOut)
    {
        int count = _agents.Count;
        if (flagsOut.Length < count)
            throw new ArgumentException($"need at least {count} bytes", nameof(flagsOut));
        if (moveOut.Length < count)
            throw new ArgumentException($"need at least {count} bytes", nameof(moveOut));
        if (safeMaskOut.Length < count)
            throw new ArgumentException($"need at least {count} entries", nameof(safeMaskOut));
        for (int i = 0; i < count; i++)
        {
            Agent a = _agents[i];
            flagsOut[i] = a.LastTrainSupFlags;
            moveOut[i] = a.LastTrainSupMove;
            safeMaskOut[i] = a.LastTrainSupSafeMask;
        }
    }

    /// <summary>True when <paramref name="stage"/> is one of the Wave 7 real-map objective stages (S9-S12).</summary>
    public static bool IsObjectiveStage(CourseGenerator.Stage stage) =>
        stage is CourseGenerator.Stage.CombatTraversal
            or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera
            or CourseGenerator.Stage.WaypointCircuits
            or CourseGenerator.Stage.ArrivalHold;

    // =============================================================================================
    // episode lifecycle
    // =============================================================================================

    private void ClearCycleStats()
    {
        _worldStep = 0;
        _cycleCompleted = 0;
        _cycleArrived = 0;
        _cycleDied = 0;
        _cycleFell = 0;
        _cycleTimedOut = 0;
        _cycleArrivalTimeSum = 0f;
        _cycleRemainingSum = 0f;
        Array.Clear(_cycleBucketArrived);
        Array.Clear(_cycleBucketAttempts);
    }

    private void RecordCompletedAgent(Agent a)
    {
        _cycleCompleted++;
        switch (a.Outcome)
        {
            case 1:
                _cycleArrived++;
                _cycleArrivalTimeSum += a.ArrivalTime;
                break;
            case 2: _cycleDied++; break;
            case 3: _cycleFell++; break;
            case 4: _cycleTimedOut++; break;
        }
        float remain = Potential(a, a.Player.Origin);
        _cycleRemainingSum += MathF.Min(remain, 8000f);

        int b = 0;
        while (b < RouteBuckets.Length - 1 && a.StartPotential > RouteBuckets[b]) b++;
        _cycleBucketAttempts[b]++;
        if (a.Arrived) _cycleBucketArrived[b]++;
        RecordEpisodeDiagnostic(a);
        RecordFailureReplayOutcomeHotPath(a);
    }

    /// <summary>Cleanly flush any pending failure-replay outbox events and retire the active <see cref="GameWorld"/>.</summary>
    public void Shutdown()
    {
        FlushFailureReplayMailbox();
        RetireWorld();
    }

    /// <summary>Build a fresh course (or reuse the current real-map world in-place), spawn/reset the roster, and write opening observations.</summary>
    public void Reset(Span<float> observations)
    {
        ValidateStageAgentCount(_cfg.Stage, _cfg.Agents);

        if (TimedCapture && string.IsNullOrWhiteSpace(_cfg.DataRoot))
            throw new InvalidOperationException("FastCaptureAndCamera requires real CTF map data.");

        if (_cfg.AllowHeldOutForEvalOnly)
        {
            if (_evalPolicy is null)
                throw new InvalidOperationException(
                    "AllowHeldOutForEvalOnly is strictly permitted only with an evaluation policy (SetEvalPolicy), never in training mode.");
            if (!StageUsesRealMaps(_cfg.Stage) || string.IsNullOrWhiteSpace(_cfg.DataRoot))
                throw new InvalidOperationException(
                    "AllowHeldOutForEvalOnly requires a real-map stage and a valid DataRoot.");
        }

        // Wave 15 §3: Read-only immutable paired evaluation manifest (BenchMode only).
        if (_cfg.ReadOnlyEvalManifest is { Count: > 0 } manifest)
        {
            ReplayScenario evalScenario = manifest[_episodeIndex % manifest.Count];
            if (!ResetToScenario(evalScenario, observations, allowEvalManifest: true, out string? manifestErr))
                throw new InvalidOperationException($"read-only eval manifest reconstruction failed: {manifestErr}");
            return;
        }

        // Wave 15 R4: Training-only prioritized failure replay (strictly validated BEFORE incrementing _episodeIndex).
        if (IsFailureReplayRequested)
        {
            ResetWithFailureReplay(observations);
            return;
        }

        _episodeIndex++;
        ClearCycleStats();
        if (_cfg.BenchMode)
        {
            int benchEpisodeSeed = unchecked(_cfg.Seed * 7919 + _episodeIndex * 97 + 0x5EED);
            SpawnSystem.Reseed(benchEpisodeSeed);
            Prandom.Seed(unchecked((uint)benchEpisodeSeed));
            _benchStepRng = new Random(unchecked(_cfg.Seed * 31337 + _episodeIndex * 7919 + 0x57E9));
        }

        // Wave 15 §2: Dedicated generated speed exercises for explicitly designated S1/S2 hosts only.
        bool speedDrills = ReadTrainingCvar("bot_neural_speed_drills", 0f) != 0f
            && _cfg.Stage is CourseGenerator.Stage.Flat or CourseGenerator.Stage.Corridor;

        if (!speedDrills && StageUsesRealMaps(_cfg.Stage) && _cfg.DataRoot.Length > 0)
        {
            ResetOnRealMap(observations);
            return;
        }

        _currentMap = null;
        _worldReuseCount = 0;
        _worldStage = _cfg.Stage;
        bool isolateGenerated = !speedDrills
            && ReadTrainingCvar("bot_neural_isolate_generated", 1f) != 0f
            && _cfg.Agents > 1
            && _cfg.Stage is CourseGenerator.Stage.WeaponGaps
                or CourseGenerator.Stage.Transits
                or CourseGenerator.Stage.TrickJumps
                or CourseGenerator.Stage.PathfindingGauntlet or CourseGenerator.Stage.ObjectiveChoice;
        isolateGenerated |= AdvancedMovement && _cfg.Agents > 1;
        _course = speedDrills
            ? CourseGenerator.GenerateSpeedDrill(_cfg.Stage, _cfg.Seed * 7919 + _episodeIndex)
            : isolateGenerated
                ? CourseGenerator.GenerateIsolated(_cfg.Stage, _cfg.Seed * 7919 + _episodeIndex, _cfg.Agents)
                : CourseGenerator.Generate(_cfg.Stage, _cfg.Seed * 7919 + _episodeIndex);

        // Wave 7 F1: verify physically isolated lanes never share overlapping spawns.
        if (isolateGenerated && _course.LaneSpawns.Count > 1)
        {
            for (int i = 0; i < _course.LaneSpawns.Count; i++)
            {
                for (int j = i + 1; j < _course.LaneSpawns.Count; j++)
                {
                    if ((_course.LaneSpawns[i] - _course.LaneSpawns[j]).LengthSquared() < 64f * 64f)
                        throw new InvalidOperationException(
                            $"isolated generated lanes {i} and {j} overlap at {_course.LaneSpawns[i]}");
                }
            }
        }

        Cvars.Set("bot_neural", "0");
        RetireWorld();

        _world = new GameWorld(_course.World, BuildEntityDicts()) { MapName = $"nbcourse{_episodeIndex}" };
        BootTrainingWorld(_world, "dm", isGeneratedWorld: true);
        ApplyTrainingCvars();
        AttachDeathTelemetry();

        foreach (CourseGenerator.WarpzoneSpec wz in _course.Warpzones)
            _world.Warpzones.Spawn(wz.Origin, wz.Angles, wz.TargetName, wz.Target, wz.Mins, wz.Maxs);
        if (_course.Warpzones.Count > 0) _world.Warpzones.Link();

        ulong hash = NavFieldIo.GeometryHash(_course.World);
        _field = NavFieldBaker.Bake(_course.World, _world.MapName!, hash, _world.Services.EntityTable.All);
        _features = new MapFeatures();
        _features.Build(_world.Services.EntityTable.All, _world.Warpzones.Zones);
        NavDistanceField.RegisterWarps(_field, _features);
        _distance = NavDistanceField.Build(_field, _course.Target, allowBlasterClimb: ClimbRoutes);

        _dummyNet ??= PolicyNetwork.CreateUntrained(_obsSize, ActionSpace.Size);
        _service = NeuralBotService.ForPreparedMap(_evalPolicy ?? _dummyNet, _field, _features, _world.MapName!);

        _world.Bots.TrainingMode = true;
        _world.Bots.Neural = _service;
        if (_cfg.Stage == CourseGenerator.Stage.ObjectiveChoice)
        {
            // Exercise the live Domination scorer before any observation or reward
            // is emitted. The upper deck is closer but cannot be reached from below.
            for (int i = 0; i < Math.Max(1, _course.LaneSpawns.Count); i++)
            {
                Vector3 from = i == 0 ? _course.Spawn : _course.LaneSpawns[i];
                Vector3 goal = i == 0 ? _course.Target : _course.LaneTargets[i];
                var dom = new Domination();
                dom.Points.Add(new ControlPoint(from + Vector3.UnitZ * 224));
                dom.Points.Add(new ControlPoint(goal));
                var probe = new BotBrain(new Player { Team = Teams.Red, Health = 100, Origin = from })
                    { GameType = dom, Neural = _service };
                var rater = new GoalRater();
                BotObjectiveRoles.RoleDomination(probe, rater);
                if (!rater.HasGoal || rater.Best.Position != goal)
                    throw new InvalidOperationException($"Objective choice failed in lane {i}");
            }
        }
        Cvars.Set("bot_neural", "1");

        SpawnRosterAndSettle(observations);
    }

    private static void BootTrainingWorld(GameWorld world, string gameType = "dm", bool isGeneratedWorld = false)
    {
        world.TrainingMode = true;
        VortexArena.Common.Physics.PlayerPhysics.SuppressMovementSounds = true;
        world.Boot(gameType, applyStartupOverrides: cv =>
        {
            if (isGeneratedWorld)
                cv.Set("sys_ticrate", "0.015625");
            cv.Set("bot_neural", "0");
            cv.Set("g_warmup", "0");
            cv.Set("g_start_delay", "0");
            cv.Set("g_spawnshieldtime", "0");
            cv.Set("timelimit", "0");
            cv.Set("timelimit_override", "0");
            cv.Set("fraglimit", "0");
            cv.Set("fraglimit_override", "0");
            if (string.Equals(gameType, "ctf", StringComparison.OrdinalIgnoreCase))
            {
                cv.Set("capturelimit", "0");
                cv.Set("capturelimit_override", "0");
                cv.Set("leadlimit", "0");
                cv.Set("leadlimit_override", "0");
                cv.Set("g_ctf_shield_max_ratio", "0");
                cv.Set("g_ctf_stalemate", "0");
            }
            // Explicit stock-off defaults for ExprEvaluate()-gated mutators: on generated stages without
            // mutators.cfg loaded, an unset cvar evaluates expr_evaluate("") == true and would silently turn on
            // Piñata (dropping 2 weapons per death), Grappling Hook, SpawnNearTeammate, etc.
            cv.Set("g_pinata", "0");
            cv.Set("g_campcheck", "0");
            cv.Set("g_spawn_near_teammate", "0");
            cv.Set("g_grappling_hook", "0");
            cv.Set("g_vampirehook", "0");
            cv.Set("g_spawn_unique", "0");
            cv.Set("g_rocket_flying", "0");
            cv.Set("g_melee_only", "0");
            cv.Set("g_superspectate", "0");
            // Spectator HUD item-timer panel and floating damage-text events: zero gameplay/physics effect,
            // avoids per-tick full-entity scans and static entity retention in headless training.
            cv.Set("sv_itemstime", "0");
            cv.Set("sv_damagetext", "0");
            foreach (KeyValuePair<string, string> kv in ExtraCvars)
                if (!string.Equals(kv.Key, "bot_neural", StringComparison.OrdinalIgnoreCase))
                    cv.Set(kv.Key, kv.Value);
        });
        NotificationSystem.WarmupStage = false;
        VortexArena.Common.Gameplay.Scoring.GameScores.GameStopped = false;
    }

    /// <summary>
    /// Cvars to apply after the training defaults, for the host's <c>--cvar</c> option.
    /// </summary>
    public static readonly Dictionary<string, string> ExtraCvars = new();

    private static float ReadTrainingCvar(string name, float fallback)
    {
        if (ExtraCvars.TryGetValue(name, out string? raw)
            && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            return parsed;
        return Cvars.FloatOr(name, fallback);
    }

    private void ApplyTrainingCvars()
    {
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_number", _cfg.Agents.ToString(CultureInfo.InvariantCulture));
        Cvars.Set("skill", "10");
        Cvars.Set("g_balance_selfdamagepercent", "0.65");
        Cvars.Set("bot_nofire", "0");
        if (Stage == CourseGenerator.Stage.SpeedCorridor) Cvars.Set("bot_neural_corridor_frame", "1");
        bool combatEnabledStage = _cfg.Stage is CourseGenerator.Stage.CombatTraversal
            or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera;
        Cvars.Set("bot_ignore_bots", combatEnabledStage ? "0" : "1");
        Cvars.Set("g_spawnshieldtime", "0");
        if (combatEnabledStage)
            Cvars.Set("bot_ai_enemydetectioninterval", "0.1");
        Cvars.Set("g_warmup", "0");
        Cvars.Set("g_start_delay", "0");
        Cvars.Set("timelimit", "0");
        Cvars.Set("timelimit_override", "0");
        Cvars.Set("fraglimit", "0");
        Cvars.Set("fraglimit_override", "0");
        if (IsCaptureStage)
        {
            Cvars.Set("capturelimit", "0");
            Cvars.Set("capturelimit_override", "0");
            Cvars.Set("leadlimit", "0");
            Cvars.Set("leadlimit_override", "0");
            Cvars.Set("g_ctf_shield_max_ratio", "0");
            Cvars.Set("g_ctf_stalemate", "0");
        }

        // Wave 7 F9: train S12 ArrivalHold with the programmatic settle guard disabled so the raw policy
        // learns genuine braking & stillness; live play and --bench default to enabled (1) unless overridden.
        if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold && _evalPolicy is null && !_cfg.BenchMode)
            Cvars.Set("bot_neural_settle_guard", "0");
        else
            Cvars.Set("bot_neural_settle_guard", "1");

        // Prevent dead training bots from littering the shared arena with dropped weapon pickups (which
        // otherwise stack up during high-death stages like Stage 5 WeaponGaps and contaminate peers).
        Cvars.Set("g_balance_crylink_weaponthrowable", "0");
        Cvars.Set("g_balance_devastator_weaponthrowable", "0");
        Cvars.Set("g_balance_shotgun_weaponthrowable", "0");

        // Suppress floating damage-text event queueing in headless training unless explicitly overridden.
        Cvars.Set("sv_damagetext", "0");

        // Exact integer-tick cadence matching TicksPerStep and the world's real sys_ticrate (A2).
        float tickSec = TickSeconds > 1e-4f ? TickSeconds : SimulationLoop.TicRate;
        Cvars.Set("bot_neural_ticks_per_think", _cfg.TicksPerStep.ToString(CultureInfo.InvariantCulture));
        Cvars.Set("bot_neural_hz", (1f / (tickSec * _cfg.TicksPerStep)).ToString(CultureInfo.InvariantCulture));

        foreach (KeyValuePair<string, string> kv in ExtraCvars)
            Cvars.Set(kv.Key, kv.Value);

        if (TimedCapture)
        {
            Cvars.Set("bot_neural_traversal_gaze", "1");
            Cvars.Set("bot_neural_pro_strafe", "1");
        }

        if (_cfg.BenchMode || _evalPolicy is not null)
        {
            Cvars.Set("bot_neural_train_supervision", "0");
            Cvars.Set("bot_neural_safety_verifier", "0");
            Cvars.Set("bot_neural_safety_early_ticks", "0");
            Cvars.Set("bot_neural_hazard_curriculum", "0");
            Cvars.Set("bot_neural_real_map_speed_sup", "0");
            Cvars.Set("bot_neural_fast_capture_reward", "0");
        }

        _world.Bots.MaxClients = Math.Max(_world.Bots.MaxClients, _cfg.Agents * 2 + 4);
        _hasCustomTicksPerThink = ExtraCvars.ContainsKey("bot_neural_ticks_per_think");
        // Wave 7 F1/F8: Objective stages (S9-S12) and single-learner worlds use clean whole-world resets so
        // multi-leg CTF/circuit/dwell episodes are never truncated mid-run by a shared world boundary.
        _autoReset = _evalPolicy is null
            && _cfg.Agents > 1
            && !IsObjectiveStage(_cfg.Stage)
            && ReadTrainingCvar("bot_neural_auto_reset", 1f) != 0f;
        _fastSpawnCfg = SpawnSystem.FastTrainingSpawnConfig.Capture();
    }

    /// <summary>
    /// Ordinary locomotion stages draw from shipped maps. Weapon gaps and the two focused advanced stages
    /// stay generated because their defining movement must be mandatory rather than an accidental shortcut.
    /// </summary>
    public static bool StageUsesRealMaps(CourseGenerator.Stage stage) =>
        stage is not (CourseGenerator.Stage.WeaponGaps
            or CourseGenerator.Stage.Transits
            or CourseGenerator.Stage.TrickJumps
            or CourseGenerator.Stage.PathfindingGauntlet or CourseGenerator.Stage.ObjectiveChoice
            or >= CourseGenerator.Stage.SpeedCorridor and <= CourseGenerator.Stage.CrylinkSpeedPull);

    private static readonly string[] CombatPreferredMaps =
    {
        "stormkeep", "finalrage", "runningman", "dance", "runningmanctf", "vorix",
    };

    public static (string[] Maps, float MinRoute, float MaxRoute, float MaxStepUp) StageProfile(
        CourseGenerator.Stage stage)
    {
        return stage switch
        {
            CourseGenerator.Stage.Flat             => (Array.Empty<string>(), 700f, 1200f, 64f),
            CourseGenerator.Stage.Corridor         => (Array.Empty<string>(), 1200f, 2500f, 64f),
            CourseGenerator.Stage.Terrain          => (Array.Empty<string>(), 700f, 1500f, 112f),
            CourseGenerator.Stage.Furniture        => (Array.Empty<string>(), 1500f, 3000f, float.PositiveInfinity),
            CourseGenerator.Stage.CombatTraversal  => (CombatPreferredMaps, 700f, 3000f, float.PositiveInfinity),
            CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera => (Array.Empty<string>(), 400f, float.PositiveInfinity, float.PositiveInfinity),
            CourseGenerator.Stage.WaypointCircuits => (Array.Empty<string>(), 600f, 2600f, float.PositiveInfinity),
            CourseGenerator.Stage.ArrivalHold      => (Array.Empty<string>(), 250f, 2200f, float.PositiveInfinity),
            _                                      => (Array.Empty<string>(), 700f, float.PositiveInfinity,
                                                       float.PositiveInfinity),
        };
    }

    private void ResetOnRealMap(Span<float> observations)
    {
        if (_cfg.AllowHeldOutForEvalOnly && _evalPolicy is null)
            throw new InvalidOperationException(
                "AllowHeldOutForEvalOnly is strictly permitted only with an evaluation policy (SetEvalPolicy), never in training mode.");

        int mapCacheLimit = Math.Max(1, (int)MathF.Round(ReadTrainingCvar("bot_neural_map_cache", 32f)));
        _mapSource ??= new MapCourseSource(
            _cfg.DataRoot, _cfg.MapList,
            allowHeldOutForEvalOnly: _cfg.AllowHeldOutForEvalOnly && _evalPolicy is not null,
            maxResidentMaps: mapCacheLimit)
        {
            Log = Log,
            FiltersEnabled = _cfg.CourseFilters,
        };
        _mapSource.MaxResidentMaps = mapCacheLimit;
        bool hazardCurriculum = HazardCurriculumActive;
        _mapSource.HazardCurriculumEnabled = hazardCurriculum;

        (string[] maps, float minRoute, float maxRoute, float maxStepUp) = StageProfile(_cfg.Stage);
        if (IsCaptureStage)
        {
            IReadOnlyList<string> ctfMaps = _mapSource.DiscoverCtfMaps();
            if (ctfMaps.Count == 0)
                throw new InvalidOperationException(
                    $"no eligible two-flag CTF maps found under {_cfg.DataRoot} (evalHeldOut={_mapSource.IncludesHeldOutForEval})");
            _mapSource.Only = ctfMaps as string[] ?? new List<string>(ctfMaps).ToArray();
        }
        else if (_cfg.MapList.Length == 0 && !_mapSource.IncludesHeldOutForEval && maps.Length > 0)
        {
            // Restrict to installed subset of stage-preferred maps; fall back to full pool if none installed.
            var avail = new List<string>();
            for (int i = 0; i < maps.Length; i++)
                if (_mapSource.Pool.Contains(maps[i], StringComparer.OrdinalIgnoreCase))
                    avail.Add(maps[i]);
            _mapSource.Only = avail.Count > 0 ? avail.ToArray() : Array.Empty<string>();
        }
        else if (_cfg.MapList.Length == 0)
        {
            _mapSource.Only = Array.Empty<string>();
        }

        // O2: Reuse the booted GameWorld in-place via GameWorld.ResetMap for K consecutive episodes on the
        // same map (configurable via bot_neural_world_reuse, default 4; 1 restores full rebuild).
        // Wave 15 F1: BenchMode ALWAYS boots a clean world per episode so elapsed world time, movers
        // (func_bobbing/func_train/func_pendulum/func_door/func_plat), triggers, item timers, and
        // team/player score counters start at exact episode-0 initial state across paired policy comparisons.
        int maxReuse = _cfg.BenchMode
            ? 1
            : Math.Max(1, (int)MathF.Round(ReadTrainingCvar("bot_neural_world_reuse", 4f)));
        bool canReuse = _world is not null
            && _currentMap is not null
            && _worldStage == _cfg.Stage
            && _agents.Count == _cfg.Agents
            && _worldReuseCount < maxReuse
            && (_mapSource.Only.Length == 0 || Array.Exists(_mapSource.Only,
                m => string.Equals(m, _currentMap.Name, StringComparison.OrdinalIgnoreCase)));

        // Wave 22 W22-F1 (training-only, strictly OFF in BenchMode & eval and when cvar=0):
        // Missing geometry falls back locally until the next scheduled rotation.
        _episodeHazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        _episodeRealizedHazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        _episodeRouteGeometryFlags = MapCourseSource.RouteGeometryFlags.None;
        bool useW22StageCurriculum = hazardCurriculum
            && _cfg.Stage is CourseGenerator.Stage.RealMaps or CourseGenerator.Stage.WaypointCircuits;
        if (useW22StageCurriculum)
            _episodeHazardCategory = MapCourseSource.SampleHazardRouteCategory(EpisodeDrawRng);

        if (canReuse && TryReuseCurrentRealMap(observations))
            return;

        MapCourseSource.PreparedMap map;
        Vector3 spawn, target;
        NavDistanceField dist;

        if (IsCaptureStage)
        {
            BootValidatedCtfWorld(observations);
            return;
        }
        else
        {
            // S12 ArrivalHold mixes short approaches (250..700 qu, ~35%) with standard routes (700..2200 qu).
            // Wave 11 R6 training-only S6 RealMaps route mix (STRICTLY OFF in BenchMode & eval):
            // 50% ordinary, 25% long-route (>= 4000 -> >= 2500 -> normal), 25% hazard-adjacent or multi-level
            // training-map routes (strictly preserving held-out map exclusion).
            // Wave 22 W22-F1 replaces this when bot_neural_hazard_curriculum=1 with verified 50/20/15/10/5 draws.
            float effMin = minRoute;
            float effMax = maxRoute;
            Random drawRng = EpisodeDrawRng;
            _episodeS6Mix = S6RouteMixKind.Ordinary;
            if (!useW22StageCurriculum && _cfg.Stage == CourseGenerator.Stage.RealMaps && IsTrainingCurriculumActive)
            {
                double s6Roll = drawRng.NextDouble();
                if (s6Roll >= 0.75)
                    _episodeS6Mix = S6RouteMixKind.HazardOrMultiLevel;
                else if (s6Roll >= 0.50)
                    _episodeS6Mix = S6RouteMixKind.LongRoute;
            }

            (MapCourseSource.PreparedMap Map, Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? draw = null;
            if (useW22StageCurriculum)
            {
                // Count only settled routes, after placement retries and final circuit construction.
                var w22Draw = _mapSource.NextHazardCurriculumEpisode(
                    drawRng, _episodeHazardCategory, minRoute, maxRoute, maxStepUp,
                    recordStats: false);
                if (w22Draw is not null)
                {
                    _episodeRealizedHazardCategory = w22Draw.Value.RealizedCategory;
                    _episodeRouteGeometryFlags = w22Draw.Value.Flags;
                    _episodeS6Mix = _episodeRealizedHazardCategory switch
                    {
                        MapCourseSource.HazardRouteCategory.Long => S6RouteMixKind.LongRoute,
                        MapCourseSource.HazardRouteCategory.VoidRim
                            or MapCourseSource.HazardRouteCategory.LiquidRim
                            or MapCourseSource.HazardRouteCategory.ConstrainedClimb => S6RouteMixKind.HazardOrMultiLevel,
                        _ => S6RouteMixKind.Ordinary,
                    };
                    draw = (w22Draw.Value.Map, w22Draw.Value.Spawn, w22Draw.Value.Target, w22Draw.Value.Distance);
                }
            }
            else if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
            {
                bool shortApproach = drawRng.NextDouble() < 0.35;
                effMin = shortApproach ? 250f : 700f;
                effMax = shortApproach ? 700f : 2200f;
                draw = _mapSource.NextEpisode(drawRng, effMin, effMax, maxStepUp);
            }
            else if (_episodeS6Mix == S6RouteMixKind.HazardOrMultiLevel)
            {
                draw = _mapSource.NextHazardOrMultiLevelEpisode(drawRng, minRoute, maxRoute, maxStepUp);
                if (draw is null)
                {
                    _episodeS6Mix = S6RouteMixKind.Ordinary;
                    draw = _mapSource.NextEpisode(drawRng, minRoute, maxRoute, maxStepUp);
                }
            }
            else if (_episodeS6Mix == S6RouteMixKind.LongRoute)
            {
                draw = _mapSource.NextEpisode(drawRng, MathF.Max(minRoute, 4000f), maxRoute, maxStepUp);
                draw ??= _mapSource.NextEpisode(drawRng, MathF.Max(minRoute, 2500f), maxRoute, maxStepUp);
                if (draw is null)
                {
                    _episodeS6Mix = S6RouteMixKind.Ordinary;
                    draw = _mapSource.NextEpisode(drawRng, minRoute, maxRoute, maxStepUp);
                }
            }
            else
            {
                draw = _mapSource.NextEpisode(drawRng, effMin, effMax, maxStepUp);
            }
            if (draw is null)
                throw new InvalidOperationException(
                    "no map in the pool produced a reachable A/B pair — check the map list and the held-out set");
            (map, spawn, target, dist) = draw.Value;
        }

        _currentMap = map;
        _worldReuseCount = 1;
        _worldStage = _cfg.Stage;

        var dicts = new List<EntityDict>(map.Entities) { new("info_player_deathmatch", spawn) };

        Cvars.Set("bot_neural", "0");
        RetireWorld();

        _world = new GameWorld(map.World, dicts)
        {
            MapName = map.Name,
            BrushModels = map.Submodels,
            MapBsp = map.Bsp,
            // O2: pre-parsed server cfg snapshot + prebuilt BSP surfaces cut Boot() from ~122 ms to a few ms.
            PreloadedServerConfig = _mapSource.ServerConfig,
            PreloadedBspSurfaces = map.Surfaces,
            ConfigReader = path => _mapSource!.Vfs.Exists(path) ? _mapSource.Vfs.ReadText(path) : null,
        };
        BootTrainingWorld(_world, "dm");
        ApplyTrainingCvars();
        AttachDeathTelemetry();

        _field = map.Field;
        _features = new MapFeatures();
        _features.Build(_world.Services.EntityTable.All, _world.Warpzones.Zones);
        ulong hurtHashBeforeWarps = _field.LethalHurtBoxesHash;
        long hurtVerBeforeWarps = _field.LethalHurtBoxesVersion;
        (int warpDests, int warpSources) = NavDistanceField.RegisterWarps(_field, _features);
        if (_cfg.StuckReport)
            Log?.Invoke($"[warps] map={map.Name} destSpans={warpDests} ridingSpans={warpSources}");
        // Astra #2: If this map has jump pads/teleporters/warpzones or lethal trigger_hurt updates,
        // rebuild agent 0's distance field AFTER RegisterWarps so agent 0 and fallback routes stay in sync.
        _distance = (ClimbRoutes || warpSources > 0
                || _field.LethalHurtBoxesHash != hurtHashBeforeWarps
                || _field.LethalHurtBoxesVersion != hurtVerBeforeWarps)
            ? NavDistanceField.Build(_field, target, allowBlasterClimb: ClimbRoutes)
            : dist;

        _course = new CourseGenerator.Course { World = map.World, Spawn = spawn, Target = target };

        _dummyNet ??= PolicyNetwork.CreateUntrained(_obsSize, ActionSpace.Size);
        _service = NeuralBotService.ForPreparedMap(_evalPolicy ?? _dummyNet, _field, _features, map.Name);
        _world.Bots.TrainingMode = true;
        _world.Bots.ObjectiveStrategyTokens = false;
        _world.Bots.Neural = _service;
        Cvars.Set("bot_neural", "1");

        if (_cfg.Stage == CourseGenerator.Stage.CombatTraversal)
            AttachCombatTelemetry();

        SpawnRosterAndSettle(observations);
    }

    private bool TryReuseCurrentRealMap(Span<float> observations)
    {
        if (_world is null || _currentMap is null || _mapSource is null) return false;
        // Verify no agent was freed externally.
        for (int i = 0; i < _agents.Count; i++)
            if (_agents[i].Player.IsFreed || _agents[i].Loco is null) return false;

        _worldReuseCount++;
        _autoReset = _evalPolicy is null
            && _cfg.Agents > 1
            && !IsObjectiveStage(_cfg.Stage)
            && ReadTrainingCvar("bot_neural_auto_reset", 1f) != 0f;

        // Cleanly reset projectiles, movers, items, status effects, scores, and respawn every player in-place.
        _world.ResetMap(fakeRoundStart: true);
        _world.Scores.ClearAll();
        VortexArena.Common.Gameplay.Scoring.GameScores.ClearAll(_world.Clients.Players);
        if (_world.GameType is Ctf ctf)
            ResetCtfFlagsClean(ctf);
        _features.RefreshState();

        // Update network if eval policy changed between resets.
        PolicyNetwork desiredNet = _evalPolicy ?? _dummyNet;
        if (!ReferenceEquals(_service.Network, desiredNet))
        {
            _service = NeuralBotService.ForPreparedMap(desiredNet, _field, _features, _currentMap.Name);
            _world.Bots.Neural = _service;
        }

        // Two-pass placement (Astra #6): place EVERY agent first before building opening observations,
        // so trace fans and peer checks see every agent at its final reset spawn.
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (!ReferenceEquals(_service.Network, a.Brain.Neural?.Network))
            {
                a.Brain.Neural = _service;
                a.Loco.SetNetwork(desiredNet);
            }
            a.Loco.SetObservationSize(_obsSize);
            a.Loco.UseExternalAction = _evalPolicy is null;
            a.Loco.DeferObservationBuild = _evalPolicy is null;
            if (_cfg.BenchMode)
                a.Brain.ReseedForEpisode(unchecked(_cfg.Seed * 7919 + _episodeIndex * 31 + a.Index + 1));

            ConfigureAgentForFreshEpisode(a, useSharedEpisodeRoute: false, respawnPlayer: false);
        }

        if (IsObjectiveStage(_cfg.Stage))
            SetupWave7WorldTargetsAfterPlacement();

        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (IsObjectiveStage(_cfg.Stage))
                PrepareWave7Decision(a);
            RunLocomotor(a);
            Span<float> obsSlice = observations.Slice(i * _obsSize, _obsSize);
            a.Loco.LastObservation.CopyTo(obsSlice);
            if (_cfg.RecordEpisodes)
                CapturePassiveEpisodeIdentity(a, obsSlice);
        }
        return true;
    }

    /// <summary>Console sink for the map loader; null stays silent.</summary>
    public Action<string>? Log;

    private readonly List<WeakReference<GameWorld>> _retired = new();

    private void RetireWorld()
    {
        // Flush per-agent settle-guard deltas BEFORE clearing/retiring agents on world switch.
        FlushAllAgentGuardCounters();
        DetachCombatTelemetry();
        DetachDeathTelemetry();
        _combatTargets.Clear();
        _ctfRedField = null;
        _ctfBlueField = null;
        if (_world is null) return;

        _world.Shutdown();

        // Clear process-wide static/singleton entity tables that otherwise pin Player -> BotBrainSlot -> GameWorld
        // across multi-map episode resets (Wave 9 memory leak fix, t-2ef7570f).
        StatusEffectsCatalog.ResetNetworkState();
        PowerupsMutator.ResetStaticState();
        DamagetextMutator.ResetStaticState();
        TurretAI.ClearAllStates();
        TurretSpawn.ClearShootdowns();
        MapVolumes.ResetTracking();
        MutatorActivation.SettempCvarHandler = null;

        _world.ConfigReader = null;
        _world.BrushModels = Array.Empty<BspCollisionBuilder.Submodel>();
        _world.MapBsp = null;
        _world.PreloadedServerConfig = null;
        _world.PreloadedBspSurfaces = null;
        _world.Bots.Neural = null;

        foreach (Agent a in _agents)
        {
            a.Brain = null!;
            a.Player = null!;
            a.Loco = null!;
            a.Distance = null!;
            a.NextDistance = null;
            a.Plan = null;
            a.CtfHomeFlag = null;
            a.CtfEnemyFlag = null;
            a.CtfHomeField = null;
            a.CtfEnemyField = null;
            a.StopDistance = null;
            a.ReleaseDistance = null;
            a.LastDeathType = null;
            a.LastDeathInflictor = null;
            a.LastDeathAttacker = null;
        }
        _agents.Clear();
        _service = null!;
        _features = null!;
        if (ReferenceEquals(Api.Services, _world.Services))
            Api.Services = null!;

        // O6: prune already-collected weak handles so _retired stays O(live) across long runs.
        for (int i = _retired.Count - 1; i >= 0; i--)
            if (!_retired[i].TryGetTarget(out _))
                _retired.RemoveAt(i);
        _retired.Add(new WeakReference<GameWorld>(_world));
        _world = null!;
    }

    /// <summary>How many retired worlds are still reachable. 0-1 is healthy; a rising count is the leak.</summary>
    public int LiveRetiredWorlds()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int alive = 0;
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i].TryGetTarget(out _)) alive++;
            else _retired.RemoveAt(i);
        }
        return alive;
    }

    /// <summary>Connect the roster, let the sync attach locomotors, place each agent at its validated spawn, and write opening observations.</summary>
    private void SpawnRosterAndSettle(Span<float> observations)
    {
        _agents.Clear();
        for (int i = 0; i < _cfg.Agents; i++)
        {
            Agent spawned = SpawnAgent(i);
            // Suppress evaluated policy actions during the 2 pre-placement settle frames (feed neutral idle
            // input only) so every policy sees the exact same deterministic opening state, scenario_id,
            // and opening_obs_sha256 without policy-dependent ducking or weapon switches.
            spawned.Brain.NeuralSuspended = true;
            _agents.Add(spawned);
        }

        // Two frames at the world's real tick rate so BotPopulation.SyncNeuralLocomotors attaches locomotors.
        float tickSec = TickSeconds;
        for (int t = 0; t < 2; t++) _world.Frame(tickSec);

        // Two-pass placement (Astra #6): place EVERY agent cleanly at its validated route spawn AFTER warm-up
        // before tracing ANY opening observations.
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.Player.IsFreed)
                throw new InvalidOperationException(
                    "an agent was disconnected during warm-up — check bot_number against the roster size");
            a.Loco = a.Brain.Locomotor
                     ?? throw new InvalidOperationException(
                         "the bot population did not attach a locomotor — bot_neural or the service is unset");
            a.Loco.SetObservationSize(_obsSize);
            a.Loco.UseExternalAction = _evalPolicy is null;
            a.Loco.DeferObservationBuild = _evalPolicy is null;

            // A3: Place each agent cleanly at its OWN validated route spawn AFTER warm-up so dummy-net
            // warm-up ticks never drift the bot away from its validated starting point.
            FinalizeAgentPlacementAndState(a);
        }

        if (IsObjectiveStage(_cfg.Stage))
            SetupWave7WorldTargetsAfterPlacement();

        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (IsObjectiveStage(_cfg.Stage))
                PrepareWave7Decision(a);
            RunLocomotor(a);
            Span<float> obsSlice = observations.Slice(i * _obsSize, _obsSize);
            a.Loco.LastObservation.CopyTo(obsSlice);
            if (_cfg.RecordEpisodes)
                CapturePassiveEpisodeIdentity(a, obsSlice);
        }
    }

    private IReadOnlyList<EntityDict> BuildEntityDicts()
    {
        var dicts = new List<EntityDict> { new("worldspawn") };
        if (_course.LaneSpawns.Count > 0)
        {
            for (int i = 0; i < _course.LaneSpawns.Count; i++)
                dicts.Add(new EntityDict("info_player_deathmatch", _course.LaneSpawns[i]));
        }
        else
        {
            dicts.Add(new EntityDict("info_player_deathmatch", _course.Spawn));
        }
        foreach ((string cn, Vector3 origin, Vector3 mins, Vector3 maxs, string target, string targetName) in _course.Entities)
        {
            var d = new EntityDict(cn, origin);
            if (mins != maxs)
            {
                d.Fields["mins"] = Fmt(mins);
                d.Fields["maxs"] = Fmt(maxs);
            }
            if (target.Length > 0) d.Fields["target"] = target;
            if (targetName.Length > 0) d.Fields["targetname"] = targetName;
            if (cn == "trigger_hurt") d.Fields["dmg"] = "1000";
            if (cn == "trigger_push") d.Fields["height"] = "180";
            dicts.Add(d);
        }
        return dicts;
    }

    private static string Fmt(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"{v.X} {v.Y} {v.Z}");

    /// <summary>
    /// Draw a validated (Spawn, Target, Distance) triple for one agent (A3). On a real map, each agent gets
    /// its own independent draw and actually starts at <c>Spawn</c>; on a generated course, all agents share
    /// the generated course route.
    /// </summary>
    private (Vector3 Spawn, Vector3 Target, NavDistanceField Distance) DrawAgentRoute(
        int agentIndex, bool useSharedEpisodeRoute, float[]? distBuf, int[]? nextBuf,
        out S6RouteMixKind s6Mix,
        out MapCourseSource.HazardRouteCategory hazardCategory,
        out MapCourseSource.RouteGeometryFlags routeFlags,
        out MapCourseSource.HazardRouteCategory requestedCategory)
    {
        requestedCategory = _episodeHazardCategory;
        s6Mix = S6RouteMixKind.Ordinary;
        hazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        routeFlags = MapCourseSource.RouteGeometryFlags.None;
        if (_currentMap is null && _course.LaneSpawns.Count > agentIndex && agentIndex > 0)
        {
            Vector3 laneSpawn = _course.LaneSpawns[agentIndex];
            Vector3 laneTarget = _course.LaneTargets[agentIndex];
            NavDistanceField laneDist = NavDistanceField.Build(_field, laneTarget, distBuf, nextBuf, allowBlasterClimb: ClimbRoutes);
            return (laneSpawn, laneTarget, laneDist);
        }
        if (useSharedEpisodeRoute || _currentMap is null || _mapSource is null)
        {
            s6Mix = _episodeS6Mix;
            hazardCategory = _episodeRealizedHazardCategory;
            routeFlags = _episodeRouteGeometryFlags;
            return (_course.Spawn, _course.Target, _distance);
        }

        (_, float minRoute, float maxRoute, float maxStepUp) = StageProfile(_cfg.Stage);
        Random rng = ActiveScenarioRng;

        if (_cfg.Stage == CourseGenerator.Stage.RealMaps && HazardCurriculumActive)
        {
            MapCourseSource.HazardRouteCategory reqCat = _replayForcedHardSubtype switch
            {
                ReplayHardSubtype.S6LongRoute => MapCourseSource.HazardRouteCategory.Long,
                ReplayHardSubtype.S6HazardOrMultiLevel => SampleHazardOnlyCategory(rng),
                _ => agentIndex == 0 && _worldReuseCount > 1
                    ? _episodeHazardCategory
                    : MapCourseSource.SampleHazardRouteCategory(rng),
            };
            requestedCategory = reqCat;
            var w22Draw = _mapSource.NextHazardCategoryRouteOn(
                _currentMap, reqCat, rng, minRoute, maxRoute, maxStepUp, distBuf, nextBuf, recordStats: false);
            if (w22Draw is not null)
            {
                hazardCategory = w22Draw.Value.RealizedCategory;
                routeFlags = w22Draw.Value.Flags;
                s6Mix = hazardCategory switch
                {
                    MapCourseSource.HazardRouteCategory.Long => S6RouteMixKind.LongRoute,
                    MapCourseSource.HazardRouteCategory.VoidRim
                        or MapCourseSource.HazardRouteCategory.LiquidRim
                        or MapCourseSource.HazardRouteCategory.ConstrainedClimb => S6RouteMixKind.HazardOrMultiLevel,
                    _ => S6RouteMixKind.Ordinary,
                };
                return (w22Draw.Value.Spawn, w22Draw.Value.Target, w22Draw.Value.Distance);
            }
            _mapSource.RecordFallbackDraw();
            s6Mix = _episodeS6Mix;
            hazardCategory = _episodeRealizedHazardCategory;
            routeFlags = _episodeRouteGeometryFlags;
            return (_course.Spawn, _course.Target, _distance);
        }

        if (_cfg.Stage == CourseGenerator.Stage.RealMaps && IsTrainingCurriculumActive)
        {
            if (_replayForcedHardSubtype.HasValue)
            {
                s6Mix = _replayForcedHardSubtype.Value switch
                {
                    ReplayHardSubtype.S6LongRoute => S6RouteMixKind.LongRoute,
                    ReplayHardSubtype.S6HazardOrMultiLevel => S6RouteMixKind.HazardOrMultiLevel,
                    _ => S6RouteMixKind.Ordinary,
                };
            }
            else
            {
                double s6Roll = rng.NextDouble();
                if (s6Roll >= 0.75) s6Mix = S6RouteMixKind.HazardOrMultiLevel;
                else if (s6Roll >= 0.50) s6Mix = S6RouteMixKind.LongRoute;
            }
        }

        (Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? draw = null;
        if (s6Mix == S6RouteMixKind.HazardOrMultiLevel)
        {
            draw = _mapSource.NextHazardOrMultiLevelRouteOn(_currentMap, rng, minRoute, maxRoute, maxStepUp, distBuf, nextBuf);
            if (draw is null)
                s6Mix = S6RouteMixKind.Ordinary;
        }
        else if (s6Mix == S6RouteMixKind.LongRoute)
        {
            draw = _mapSource.NextRouteOn(_currentMap, rng, MathF.Max(minRoute, 4000f), maxRoute, maxStepUp, distBuf, nextBuf);
            draw ??= _mapSource.NextRouteOn(_currentMap, rng, MathF.Max(minRoute, 2500f), maxRoute, maxStepUp, distBuf, nextBuf);
            if (draw is null)
                s6Mix = S6RouteMixKind.Ordinary;
        }

        draw ??= _mapSource.NextRouteOn(_currentMap, rng, minRoute, maxRoute, maxStepUp, distBuf, nextBuf);
        if (draw is null)
        {
            _mapSource.RecordFallbackDraw();
            s6Mix = _episodeS6Mix;
            return (_course.Spawn, _course.Target, _distance);
        }
        return (draw.Value.Spawn, draw.Value.Target, draw.Value.Distance);
    }

    private (Vector3 Spawn, Vector3 Target, NavDistanceField Distance) DrawAgentRoute(
        int agentIndex, bool useSharedEpisodeRoute, float[]? distBuf, int[]? nextBuf)
        => DrawAgentRoute(agentIndex, useSharedEpisodeRoute, distBuf, nextBuf, out _, out _, out _, out _);

    private Agent SpawnAgent(int index)
    {
        Player p = _world.Clients.ClientConnect(isBot: true, netName: $"nb{index}").Player;
        BotBrain brain = _world.Bots.BrainOf(p)
            ?? throw new InvalidOperationException("bot connected without a brain — OnBotConnected is unwired");

        var a = new Agent
        {
            Index = index,
            Brain = brain,
            Player = p,
        };

        // Agent 0 on a fresh map episode reuses the validated route already drawn by NextEpisode (saves 1 flood).
        AssignAgentRouteAndEpisodeParams(a, useSharedEpisodeRoute: index == 0);
        GrantAgentLoadout(a);

        if (IsObjectiveStage(_cfg.Stage))
        {
            bool ctfLiveRole = IsCaptureStage
                && ReadTrainingCvar("bot_neural_ctf_live_role", 0f) != 0f;
            if (!ctfLiveRole)
                brain.ScenarioDestinationProvider = baseIntent => BuildWave7ScenarioIntent(a, baseIntent);
        }
        else
        {
            brain.IntentOverride = _ => BuildIntent(a);
        }
        return a;
    }

    private void AssignAgentRouteAndEpisodeParams(Agent a, bool useSharedEpisodeRoute)
    {
        a.NextDistance = null;
        if (IsObjectiveStage(_cfg.Stage))
        {
            if (_currentMap is null)
                throw new InvalidOperationException(
                    $"Stage {_cfg.Stage} requires real map data (--data with maps/*.pk3); generated Flat fallback is not supported.");
            AssignWave7ObjectiveParams(a, useSharedEpisodeRoute);
            return;
        }

        (Vector3 spawn, Vector3 target, NavDistanceField dist) = DrawAgentRoute(
            a.Index, useSharedEpisodeRoute, a.DistBuffer, a.NextBuffer,
            out S6RouteMixKind s6Mix,
            out MapCourseSource.HazardRouteCategory hazardCat,
            out MapCourseSource.RouteGeometryFlags routeFlags, out a.RequestedHazardCategory);
        a.PendingHazardStatRecord = _cfg.Stage == CourseGenerator.Stage.RealMaps && HazardCurriculumActive;
        a.Spawn = spawn;
        a.Target = target;
        a.Distance = dist;
        a.S6RouteKind = s6Mix;
        a.HazardCategory = hazardCat;
        a.RouteGeometryFlags = routeFlags;
        if (!ReferenceEquals(dist, _distance) && !dist.IsSharedImmutable)
        {
            a.DistBuffer = dist.Buffer;
            a.NextBuffer = dist.NextBuffer;
        }

        a.Step = 0;
        a.Done = false;
        a.Arrived = false;
        a.ArrivalTime = 0f;
        a.Outcome = 0;
        a.BestPotential = float.MaxValue;
        a.BestStep = 0;
        a.RecentAnchor = spawn;
        a.RecentAnchorStep = 0;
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
        ResetWave7AgentTracking(a);

        Random rng = ActiveScenarioRng;
        a.EpisodeSpeedDrill = _course is { IsSpeedDrill: true };

        if (a.EpisodeSpeedDrill || AdvancedMovement)
        {
            a.WeaponPermit = AdvancedMovement;
            a.PermitFlipStep = -1;
            a.AimConstraint = false;
            a.AimTarget = Vector3.Zero;
            a.AimWeight = 0f;
            a.Urgency = 1f;
            a.StopAtGoal = false;
            a.ArrivalMode = ArrivalSemantic.PassThrough;
            a.GoalVelocity = Vector3.Zero;
            a.DangerStartStep = -1;
            a.DangerDuration = 0;
            a.DangerDir = Vector3.Zero;
            a.DangerUrgency = 0f;
            return;
        }

        if (_cfg.Stage == CourseGenerator.Stage.WeaponGaps)
        {
            // Wave 7 §1 fix: Stage 5 WeaponGaps guarantees legal movement-weapon availability.
            a.WeaponPermit = true;
            a.PermitFlipStep = -1;
            a.AimConstraint = false;
        }
        else
        {
            a.WeaponPermit = rng.NextDouble() < _cfg.WeaponChance;
            a.PermitFlipStep = rng.NextDouble() < _cfg.PermitFlipChance ? rng.Next(60, Math.Max(61, _cfg.MaxSteps)) : -1;
            a.AimConstraint = rng.NextDouble() < _cfg.AimConstraintChance;
        }

        // A5: Randomize Urgency (0.45..1.0) so the urgency channel carries real training variance.
        a.Urgency = _evalPolicy is null ? 0.45f + (float)rng.NextDouble() * 0.55f : 1f;

        if (a.AimConstraint)
        {
            Vector3 toGoal = a.Target - a.Spawn;
            float baseYaw = toGoal.LengthSquared() > 1f ? QMath.VecToAngles(QMath.Normalize(toGoal)).Y : 0f;
            a.AimTarget = new Vector3(
                (float)(rng.NextDouble() * 40.0 - 20.0),
                baseYaw + (float)(rng.NextDouble() * 220.0 - 110.0),
                0f);
            a.AimWeight = 0.4f + (float)rng.NextDouble() * 0.6f;
        }
        else
        {
            a.AimTarget = Vector3.Zero;
            a.AimWeight = 0f;
        }

        // A5: Inject occasional synthetic tactical signals in training so Tier-B tactical channels are never
        // zero-variance cliffs at deployment. Disabled during --policy evaluation to keep eval clean.
        // Stage 6 and all pass-through stages (S1-S11) strictly force StopAtGoal = false so StopAtGoal[320]
        // carries 100% clean stop-vs-passthrough semantics.
        a.StopAtGoal = false;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        if (_evalPolicy is null)
        {
            if (rng.NextDouble() < 0.20)
            {
                float gvAngle = (float)(rng.NextDouble() * Math.Tau);
                float gvSpeed = 80f + (float)rng.NextDouble() * 240f;
                a.GoalVelocity = new Vector3(MathF.Cos(gvAngle) * gvSpeed, MathF.Sin(gvAngle) * gvSpeed, 0f);
            }
            else
            {
                a.GoalVelocity = Vector3.Zero;
            }

            if (rng.NextDouble() < 0.25)
            {
                int maxStart = Math.Max(11, Math.Min(200, _cfg.MaxSteps / 2));
                a.DangerStartStep = rng.Next(10, maxStart);
                a.DangerDuration = rng.Next(20, 41);
                float dAngle = (float)(rng.NextDouble() * Math.Tau);
                a.DangerDir = new Vector3(MathF.Cos(dAngle), MathF.Sin(dAngle), 0f);
                a.DangerUrgency = 0.35f + (float)rng.NextDouble() * 0.65f;
            }
            else
            {
                a.DangerStartStep = -1;
                a.DangerDuration = 0;
                a.DangerDir = Vector3.Zero;
                a.DangerUrgency = 0f;
            }
        }
        else
        {
            a.GoalVelocity = Vector3.Zero;
            a.DangerStartStep = -1;
            a.DangerDuration = 0;
            a.DangerDir = Vector3.Zero;
            a.DangerUrgency = 0f;
        }
    }

    private void RemoveOwnedProjectiles(Player owner)
    {
        if (_world is null || Api.Services is null) return;
        // EntityService.Remove marks IsFreed=true in place without shrinking _all, so iterating backwards
        // directly over Inner.All avoids allocating a snapshot copy on every O5 respawn.
        IReadOnlyList<Entity> all = _world.ServerServices.ServerEntities.Inner.All;
        for (int i = all.Count - 1; i >= 0; i--)
        {
            Entity e = all[i];
            if (e.IsFreed || e is Player) continue;
            if (!GameWorld.IsProjectileClass(e.ClassName)) continue;
            if (ReferenceEquals(e.Owner, owner) || ReferenceEquals(e.ProjectileFirer, owner))
                Api.Entities.Remove(e);
        }
    }

    private void ConfigureAgentForFreshEpisode(Agent a, bool useSharedEpisodeRoute, bool respawnPlayer,
        bool clearStepSupervision = true)
    {
        // Astra #8: clear any live projectiles owned by this agent so O5 in-place auto-reset never lets
        // an old rocket/spike/blasterbolt kill or boost the newly respawned agent or its neighbors.
        RemoveOwnedProjectiles(a.Player);

        AssignAgentRouteAndEpisodeParams(a, useSharedEpisodeRoute);

        if (respawnPlayer)
        {
            // Fast parity-identical training respawn: resets every physics, damage, status-effect, weapon,
            // and timer field identically to Clients.Spawn + PutPlayerInServer without running SelectSpawnPoint's
            // O(N_agents) LOS scan or VFS model-species reads (FinalizeAgentPlacementAndState places the agent
            // directly at its validated route spawn a.Spawn right below).
            StatusEffectsCatalog.ClearAll(a.Player);
            VortexArena.Common.Gameplay.Nades.NadesMutator.OnPutClientInServer(a.Player);
            _fastSpawnCfg ??= SpawnSystem.FastTrainingSpawnConfig.Capture();
            SpawnSystem.PutPlayerInServerFast(a.Player, a.Spawn, _fastSpawnCfg);
            _world.PlayerStates.Of(a.Player).OnSpawn();
            VortexArena.Common.Gameplay.Handicap.Initialize(a.Player);
            _world.PlayerStats.BeginAlivetime(a.Player, _world.Time);
        }

        // Reset weapon slot timers, clip/reload store, and per-weapon scratch cleanly before granting stage loadout
        // so reused worlds never leak prior-episode clip/reload state into paired openings or ChooseWeapon().
        WeaponSlotState st = a.Player.WeaponState(new WeaponSlot(0));
        st.AttackFinished = 0f;
        st.WeaponNextThink = 0f;
        st.WeaponThink = null;
        st.Reloading = false;
        st.State = WeaponFireState.Ready;
        st.ClipLoad = 0;
        st.ClipSize = 0;
        st.OldClipLoad = 0;
        if (st.WeaponLoad.Length > 0)
            Array.Clear(st.WeaponLoad);
        st.WeaponLoadSeeded?.Clear();
        st.BulletCounter = 0;
        st.MiscBulletCounter = 0;
        st.VortexCharge = 0f;
        st.VortexChargePoolAmmo = 1f;
        st.VortexChargeRotTime = 0f;
        st.HagarLoad = 0;
        st.ElectroCount = 0;
        st.BeamHeat = 0f;
        st.ArcOverheat = 0f;
        st.LastRocket = null;
        st.RlRelease = true;
        st.CrylinkLastGroup = null;
        st.CrylinkWaitRelease = 0;
        st.RifleAccumulator = 0f;
        st.PrevWeaponId = -1;
        st.SelectWeapon = -1;
        a.Player.LastWeaponId = -1;
        a.Player.VortexChargepoolPauseRegenFinished = 0f;
        GrantAgentLoadout(a);
        st.CurrentWeaponId = a.Player.ActiveWeaponId;
        st.SwitchWeaponId = a.Player.ActiveWeaponId;
        st.SwitchingWeaponId = a.Player.ActiveWeaponId;
        if ((uint)st.CurrentWeaponId < (uint)Registry<Weapon>.Count)
        {
            Weapon curWep = Weapons.ById(st.CurrentWeaponId);
            if ((curWep.SpawnFlags & WeaponFlags.Reloadable) != 0 && curWep.ReloadingAmmo() != 0f)
            {
                curWep.SeedClipIfFresh(st, curWep.RegistryId);
                st.ClipLoad = Weapon.GetWeaponLoad(st, curWep.RegistryId);
                st.ClipSize = (int)curWep.ReloadingAmmo();
            }
        }

        FinalizeAgentPlacementAndState(a, clearStepSupervision);
    }

    private void FinalizeAgentPlacementAndState(Agent a, bool clearStepSupervision = true)
    {
        bool placed = PlaceAtSpawn(a.Player, a.Spawn, a.Target);
        int maxRetries = IsObjectiveStage(_cfg.Stage) ? 16 : 4;
        if (!placed && _currentMap is not null && _mapSource is not null)
        {
            // Astra #8: redraw route/spawn if the selected spawn starts inside solid geometry or lacks solid floor.
            for (int retry = 0; retry < maxRetries && !placed; retry++)
            {
                AssignAgentRouteAndEpisodeParams(a, useSharedEpisodeRoute: false);
                placed = PlaceAtSpawn(a.Player, a.Spawn, a.Target);
            }
        }
        if (!placed)
        {
            // Finding #4: NEVER replace an objective target on Stages 9-12 with an unrelated _course anchor!
            if (IsObjectiveStage(_cfg.Stage))
                throw new InvalidOperationException(
                    $"Failed to place agent on a valid standable floor for stage {_cfg.Stage} on map '{_world.MapName}'");

            // Non-objective stages: validate and ground-settle at episode course spawn; link only if fallback settles cleanly.
            a.Spawn = _course.Spawn;
            a.Target = _course.Target;
            a.Distance = _distance;
            if (!PlaceAtSpawn(a.Player, a.Spawn, a.Target))
            {
                a.Player.Origin = a.Spawn;
                a.Player.OldOrigin = a.Spawn;
                _world.ServerServices.ServerEntities.LinkPlayer(a.Player);
            }
        }

        if (a.PendingHazardStatRecord && _mapSource is not null)
        {
            a.PendingHazardStatRecord = false;
            if (_cfg.Stage == CourseGenerator.Stage.RealMaps)
            {
                // Warps register at boot and the hull may settle on a different span.
                a.RouteGeometryFlags = MapCourseSource.AnalyzeRouteGeometry(
                    _field, a.Distance!, a.Player.Origin, _currentMap!.WorldTrace, _features);
                if (!MapCourseSource.RouteFlagsMatchCategory(a.RouteGeometryFlags, a.HazardCategory))
                {
                    a.HazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
                    a.S6RouteKind = S6RouteMixKind.Ordinary;
                }
                a.HazardFellBackToOrdinary = a.HazardCategory != a.RequestedHazardCategory;
            }
            _mapSource.RecordHazardCurriculumDraw(
                a.RequestedHazardCategory,
                a.HazardCategory,
                a.RouteGeometryFlags,
                fellBackToOrdinary: a.HazardFellBackToOrdinary);
        }

        ArmStage10CtfReturnCarryIfRequested(a);
        ApplyStage12HighSpeedStartIfRequested(a);

        if (ClimbRoutes && a.WeaponPermit && !a.Distance.AllowsBlasterClimb)
            a.Distance = NavDistanceField.Build(_field, a.Target, allowBlasterClimb: true);
        if (AdvancedMovement)
        {
            a.Loco.AdvancedStage = Stage;
            a.Loco.LiveMovementTuning = BotDifficultyProfile.GetMovementTuning(BotMovementGrade.Speedrunner);
            Player p = a.Player;
            p.Health = 100;
            p.SetResource(ResourceType.Armor, Stage == CourseGenerator.Stage.SpeedCorridor ? 0 : 50);
            if (Stage != CourseGenerator.Stage.SpeedCorridor)
            {
                int id = Stage == CourseGenerator.Stage.BlasterHighClimb ? 0 :
                    Stage == CourseGenerator.Stage.DevastatorVoidSave ? 2 : 1;
                var weapon = NeuralObservation.MovementWeaponAt(id)!;
                p.OwnedWeaponSet.Add(weapon);
                if (id != 0) p.SetResource(weapon.AmmoType, id == 1 ? 60 : 12);
                Inventory.SwitchWeapon(p, weapon);
                var slot = p.WeaponState(new WeaponSlot(0));
                p.ActiveWeaponId = p.SwitchWeaponId = slot.CurrentWeaponId = slot.SwitchWeaponId =
                    slot.SwitchingWeaponId = weapon.RegistryId;
                slot.State = WeaponFireState.Ready;
                slot.AttackFinished = slot.WeaponNextThink = 0;
                slot.WeaponThink = null;
                slot.LastRocket = null;
                weapon.WrSetup(p, new WeaponSlot(0));
            }
            if (Stage == CourseGenerator.Stage.DevastatorVoidSave)
                p.Velocity = new(0, 0, -180 - 20 * ((Math.Abs(_cfg.Seed % 8) + a.Index + _episodeIndex - 1) % 8));
            if (Stage == CourseGenerator.Stage.CrylinkSpeedPull)
                p.Velocity = new(500, 0, 0);
            p.ViewAngles = p.Angles = Vector3.Zero;
            a.PreviousSpeed = p.Velocity.X;
            a.SpeedYaw = a.SpeedYawStep = a.SpeedYawAccel = a.SpeedJerk = 0;
            a.RewardedLanding = false;
            a.RewardedPulls = 0;
        }
        a.Brain.Aim.ViewAngles = a.Player.ViewAngles;
        a.Brain.ResetForNewEpisode(_world.Time);
        a.Loco.ExcludeProStrafe = _cfg.Stage == CourseGenerator.Stage.ArrivalHold;
        a.Loco.Reset(a.Player, _world.Time);
        a.Loco.SnapGoal(a.Target);

        a.EpisodeStartTime = _world.Time;
        a.RouteStartTime = _world.Time;
        a.DetourActive = false;
        a.DetourPoint = Vector3.Zero;
        a.LegChangeCountdown = 0;
        a.StagnantDetour.Reset(a.Player.Origin, a.Distance.DistanceAt(a.Player.Origin), a.Player.LastTeleportTime, a.Player.JumpPadCount);
        RefreshCorridor(a, updateDetour: false);
        a.PrevPotential = a.LastDistanceHere >= NavDistanceField.Unreachable
            ? (a.Player.Origin - a.Target).Length() * 1.5f
            : a.LastDistanceHere;
        a.StartPotential = a.PrevPotential;
        a.PrevHealth = Vitality(a.Player);
        a.RecentAnchor = a.Player.Origin;
        a.RecentAnchorStep = 0;
        a.PrevOrigin = a.Player.Origin;
        a.PrevOnGround = a.Player.OnGround;
        a.PrevViewYaw = a.Player.ViewAngles.Y;
        a.PrevViewPitch = a.Player.ViewAngles.X;
        a.GuardInterventionsAtStart = a.Brain.SettleGuardInterventions;
        a.GuardEngagedThinksAtStart = a.Brain.SettleGuardEngagedThinks;
        a.GuardEarlyBrakesAtStart = a.Brain.SettleGuardEarlyBrakes;
        a.LastDeathType = null;
        a.LastDeathInflictor = null;
        a.LastDeathAttacker = null;
        a.LastDeathCause = ReplayDeathCause.None;
        a.LastDeathSubtype = ReplayDeathSubtype.None;
        a.LastGroundedZ = a.Player.Origin.Z;
        a.SafetyVerifierPenalty = 0f;
        a.LastSafetyVerification = SafetyVerificationResult.Skipped;
        if (clearStepSupervision)
        {
            a.LastTrainSupFlags = 0;
            a.LastTrainSupMove = 0;
            a.LastTrainSupSafeMask = 0u;
        }
        a.ClosestTargetDist = (a.Player.Origin - a.Target).Length();
        a.EpisodeDwellTakeoffs = 0;
        a.EpisodeDwellCommandedJumps = 0;
        a.EpisodeDwellContactLosses = 0;
        ResetAgentTickTelemetryBaseline(a);
        if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
            InitializeS12InwardHighWater(a);
    }

    /// <summary>
    /// Place <paramref name="p"/> directly at its validated <paramref name="spawn"/>, clear motion, orient
    /// cleanly toward <paramref name="target"/>, and ground-settle onto the floor below. Returns false if
    /// both ground-settle traces start inside solid geometry.
    /// </summary>
    private bool PlaceAtSpawn(Player p, Vector3 spawn, Vector3 target)
    {
        p.Origin = spawn;
        p.OldOrigin = spawn;
        p.Velocity = Vector3.Zero;
        p.AVelocity = Vector3.Zero;
        p.IsDucked = false;
        p.Mins = SpawnSystem.PlayerMins;
        p.Maxs = SpawnSystem.PlayerMaxs;
        p.Flags &= ~EntFlags.OnGround;
        p.GroundEntity = null;
        p.GroundNormal = Vector3.Zero;
        p.JumpPadCount = 0;
        p.AntilagNeedsClear = true;

        // Ground-settle with the real player hull against world/brush-model geometry (NoMonsters, matching
        // SpawnSystem.CanPlaceSpawn so stacked spawns on generated stages settle onto the floor rather than
        // colliding with peer players). Require a real standable floor (never silently accept void/floating spawns).
        Vector3 mins = p.Mins != Vector3.Zero ? p.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = p.Maxs != Vector3.Zero ? p.Maxs : SpawnSystem.PlayerMaxs;
        if (Stage == CourseGenerator.Stage.DevastatorVoidSave)
        {
            _world.ServerServices.ServerEntities.LinkPlayer(p);
            return true;
        }
        Vector3 start = spawn + new Vector3(0f, 0f, 8f);
        Vector3 end = spawn - new Vector3(0f, 0f, 128f);
        TraceResult tr = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, p);
        if (tr.StartSolid)
            tr = Api.Trace.Trace(spawn, mins, maxs, end, MoveFilter.NoMonsters, p);
        if (tr.StartSolid || tr.AllSolid || tr.Fraction >= 1f || tr.PlaneNormal.Z <= 0.7f)
            return false;

        TraceResult settleCheck = Api.Trace.Trace(tr.EndPos, mins, maxs, tr.EndPos, MoveFilter.NoMonsters, p);
        if (settleCheck.StartSolid || settleCheck.AllSolid)
            return false;

        p.Origin = tr.EndPos;
        p.OldOrigin = tr.EndPos;
        p.Flags |= EntFlags.OnGround;
        p.GroundEntity = tr.Ent;
        p.GroundNormal = tr.PlaneNormal;

        Vector3 toGoal = target - p.Origin;
        toGoal.Z = 0f;
        float yaw = toGoal.LengthSquared() > 1f ? QMath.VecToAngles(QMath.Normalize(toGoal)).Y : 0f;
        p.Angles = new Vector3(0f, yaw, 0f);
        p.ViewAngles = p.Angles;
        _world.ServerServices.ServerEntities.LinkPlayer(p);
        return true;
    }

    private void GrantMovementWeapons(Player p)
    {
        for (int i = 0; i < NeuralObservation.MovementWeapons.Length; i++)
        {
            if (NeuralObservation.MovementWeaponAt(i) is not { } w) continue;
            p.OwnedWeaponSet.Add(w);
            if (w.AmmoType != ResourceType.None)
                p.SetResource(w.AmmoType, 200f);
        }
        if (NeuralObservation.MovementWeaponAt(0) is { } b)
            Inventory.SwitchWeapon(p, b);
    }

    private void RefreshCorridor(Agent a, bool updateDetour = true)
    {
        a.Distance.SampleCompositeCorridorAndRibbon(
            a.Player.Origin, a.NextDistance, 320f, NeuralObservation.RouteSpacing,
            a.RibbonPoints, a.RibbonHazards, a.RibbonExtra,
            out a.CorridorNear, out a.CorridorFar, out a.LastDistanceHere,
            isAirborne: !a.Player.OnGround, features: _features);
        a.HasPrecomputedRibbon = true;

        // Inside the unobstructed local brake region, aim CorridorA/CorridorB directly at exact GoalPos
        // so quantized navfield span centers do not pull a braking/settling bot off-center.
        bool inLocalStopZone = a.StopAtGoal && BotBrain.IsInsideLocalStopZone(a.Player.Origin, a.Target, _field);
        if (inLocalStopZone)
        {
            a.CorridorNear = a.Target;
            a.CorridorFar = a.Target;
        }

        a.PlannedCorridorNear = a.CorridorNear;

        // Wave 9 + Wave 10 F2 shared hull-safe stagnant escape & blocked-edge backtrack detour on
        // S6/S9/S10/S11 AND S12 Approach (outside local brake zone) / Release — NEVER during S12 Brake/Dwell!
        // Nudges the transient corridor/intent WITHOUT rebasing a.Target, a.Distance, a.PrevPotential, or a.BestPotential.
        bool allowStagnantDetour = (!a.StopAtGoal
                && _cfg.Stage is CourseGenerator.Stage.RealMaps
                    or CourseGenerator.Stage.CombatTraversal
                    or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera
                    or CourseGenerator.Stage.WaypointCircuits)
            || (_cfg.Stage == CourseGenerator.Stage.ArrivalHold
                && (a.Phase == HoldPhase.Release
                    || (a.Phase == HoldPhase.Approach && !inLocalStopZone)));
        if (updateDetour
            && allowStagnantDetour
            && a.StagnantDetour.Update(a.Player, _field, a.Distance, a.Target, enabled: true, out Vector3 detourPt,
                _features, plannedCorridor: a.PlannedCorridorNear, stopAtGoal: a.StopAtGoal,
                weaponStalled: a.Loco.Traversal.WeaponStalled))
        {
            a.DetourActive = true;
            a.DetourPoint = detourPt;
            NeuralStagnantDetour.ApplyToCorridorAndRibbon(
                detourPt, a.Target, _field, a.Distance,
                a.RibbonPoints, a.RibbonHazards,
                a.Player.Origin, a.RibbonExtra,
                out a.CorridorNear, out a.CorridorFar);
        }
        else
        {
            a.DetourActive = false;
            if (!allowStagnantDetour)
                a.StagnantDetour.ClearActive();
        }
    }

    private MoveIntent BuildIntent(Agent a)
    {
        float now = _world.Time;
        bool permit = a.WeaponPermit && (a.PermitFlipStep < 0 || a.Step < a.PermitFlipStep);
        // Align TrainingEnv observation WeaponPermit with BotBrainNeural.cs:516-520 when synthetic aim
        // activates expert aim ownership (Stages 3, 4, 6), preventing obs vs execution disagreement.
        if (a.AimConstraint && BotBrain.ExpertAimOwnershipEnabled)
            permit = false;
        BotBrain.ReadWeaponSlotTiming(a.Player, now, out bool fireReady, out bool switchPending);

        Vector3 dangerDir = Vector3.Zero;
        float dangerUrgency = 0f;
        float dangerTti = 0f;
        if (a.DangerStartStep >= 0 && a.Step >= a.DangerStartStep && a.Step < a.DangerStartStep + a.DangerDuration)
        {
            float fracLeft = 1f - (a.Step - a.DangerStartStep) / (float)Math.Max(1, a.DangerDuration);
            dangerDir = a.DangerDir;
            dangerUrgency = a.DangerUrgency;
            dangerTti = MathF.Max(0f, fracLeft * 1.5f);
        }

        // Wave 9 real-map projected landing hazard & hostile team-relative turret perception on S6/real maps.
        a.InHostileTurretLos = false;
        BotBrain.LiveDangerDetails liveDetails = default;
        if (_currentMap is not null)
        {
            a.InHostileTurretLos = BotBrain.SampleLiveDanger(a.Player, _field, _features,
                a.CorridorNear - a.Player.Origin, now,
                out Vector3 liveDir, out float liveUrg, out float liveTti, out liveDetails);
            if (liveUrg > dangerUrgency)
            {
                dangerDir = liveDir;
                dangerUrgency = liveUrg;
                dangerTti = liveTti;
            }
        }

        var intent = new MoveIntent
        {
            GoalPos = a.DetourActive ? a.DetourPoint : a.Target,
            OriginalGoalPos = a.Target,
            HasOriginalGoalPos = true,
            Route = a.Distance,
            CorridorA = a.CorridorNear,
            CorridorB = a.CorridorFar,
            Urgency = a.Urgency,
            WeaponMovementAllowed = permit,
            WeaponGapLaunch = _cfg.Stage == CourseGenerator.Stage.WeaponGaps && a.Player.OnGround
                && Vector3.DistanceSquared(a.Player.Origin, a.Spawn)
                    < CourseGenerator.WeaponLaunchHalfExtent * CourseGenerator.WeaponLaunchHalfExtent,
            PrecisionLaunch = a.EpisodeSpeedDrill || _cfg.Stage == CourseGenerator.Stage.TrickJumps,
            AimRequired = a.AimConstraint,
            RequiredAimAngles = a.AimTarget,
            AimWeight = a.AimConstraint ? a.AimWeight : 0f,
            HullMins = a.Player.Mins,
            HullMaxs = a.Player.Maxs,
            EffectiveJumpHeld = a.Brain.IsJumpHeld(now),
            WeaponFireReady = fireReady,
            WeaponSwitchPending = switchPending,
            RouteAgeSeconds = MathF.Max(0f, now - a.RouteStartTime),
            DangerDir = dangerDir,
            DangerUrgency = dangerUrgency,
            DangerTimeToImpact = dangerTti,
            GoalVelocity = a.GoalVelocity,
            StopAtGoal = _cfg.Stage == CourseGenerator.Stage.ArrivalHold && a.StopAtGoal,
            ArrivalMode = _cfg.Stage == CourseGenerator.Stage.ArrivalHold ? a.ArrivalMode : ArrivalSemantic.PassThrough,
            NextRoute = a.NextDistance,
            WeaponCommitActive = a.Brain.IsWeaponCommitActive(now),
            PrecomputedRibbonPoints = a.HasPrecomputedRibbon ? a.RibbonPoints : null,
            PrecomputedRibbonHazards = a.HasPrecomputedRibbon ? a.RibbonHazards : null,
            PrecomputedRibbonExtra = a.HasPrecomputedRibbon ? a.RibbonExtra : null,
            PrecomputedDistanceHere = a.LastDistanceHere,
            HasPrecomputedDistanceHere = a.HasPrecomputedRibbon,
            RecentLegChange = a.LegChangeCountdown / 8f,
            CarryingFlag = IsCaptureStage && a.CtfIsCarrying,
            SwimExitDir = NavDistanceField.ComputeSwimExitDirection(a.Player, _field, a.Distance, _features),
            TurretExposed = liveDetails.TurretExposed,
            TurretSourceDir = liveDetails.TurretSourceDir,
            IncomingProjectileRelVel = liveDetails.IncomingProjectileRelVel,
            ProjectedLandingDanger = liveDetails.ProjectedLandingDanger,
            ProjectedLandingTimeToUnsafe = liveDetails.ProjectedLandingTimeToUnsafe,
        };
        a.StagnantDetour.PopulateContext(a.Player.Origin, a.PlannedCorridorNear, _field, ref intent);
        return intent;
    }

    private void RunLocomotor(Agent a, bool advanceSlew = false)
    {
        // Astra #7: ALWAYS build the opening observation without running Think() during reset/settle
        // (both training and eval), so eval never discards a phantom action into prev_action before tick 0.
        MoveIntent intent = IsObjectiveStage(_cfg.Stage)
            ? BuildWave7ObservationIntent(a)
            : BuildIntent(a);
        float slewDt = advanceSlew ? TickSeconds * _cfg.TicksPerStep : 0f;
        a.Loco.BuildObservationOnly(a.Player, intent, _field, _features,
            a.Player.ViewAngles, _world.Time, _cfg.TraceFan, slewDt);
    }

    // =============================================================================================
    // stepping
    // =============================================================================================

    /// <summary>
    /// Apply one action per agent, advance the world by <see cref="Config.TicksPerStep"/> ticks at the
    /// world's actual <see cref="TickSeconds"/>, and report observation, reward, done, and truncated flags.
    /// </summary>
    public void Step(ReadOnlySpan<float> actions, Span<float> observations, Span<float> rewards,
        Span<byte> dones, Span<byte> truncated)
    {
        bool prevInBenchStep = _inBenchStep;
        if (_cfg.BenchMode)
            _inBenchStep = true;
        try
        {
            StepCore(actions, observations, rewards, dones, truncated);
        }
        finally
        {
            _inBenchStep = prevInBenchStep;
        }
    }

    // State-t only. The subsequent launch envelope checks the entire landing and braking distance.
    internal static bool IsRealRunway(Player player, in MoveIntent intent, ReadOnlySpan<float> obs,
        in SafetyVerificationResult verification, NavField? field, MapFeatures? features,
        bool earlyProbes = false)
    {
        if (field is null || obs.Length < NeuralObservation.Size || verification.ChosenUnsafe || verification.Uncertain
            || player.WaterLevel != 0 || player.LadderEntity != null || intent.StopAtGoal || intent.AimRequired
            || Vector3.DistanceSquared(player.Origin, intent.GoalPos) <= 192f * 192f
            || obs[NeuralObservation.OffLanding + 12] < 0.5f || obs[NeuralObservation.OffLanding + 26] < 0.65f
            || (!player.OnGround && (obs[NeuralObservation.OffLanding] < 0.99f
                || obs[NeuralObservation.OffLanding + 1] > 0.0625f)))
            return false;

        Vector3 tangent = TraversalController.ComputeHorizontalRouteTangent(player, in intent, player.ViewAngles, out bool valid);
        float speed = new Vector2(player.Velocity.X, player.Velocity.Y).Length();
        return valid && speed > 1f && Vector3.Dot(player.Velocity, tangent) >= 0.80f * speed
            && !NeuralSafetyVerifier.IsNearExposedOrHazardEdge(player, default, tangent, obs,
                field, intent.Route, features, !player.OnGround, earlyProbes);
    }

    private void StepCore(ReadOnlySpan<float> actions, Span<float> observations, Span<float> rewards,
        Span<byte> dones, Span<byte> truncated)
    {
        _worldStep++;

        bool runSafetyVerifier = IsSafetyVerifierActive;
        int effectiveSafetyShortTicks = EffectiveSafetyShortForecastTicks;
        bool earlySafetyProbes = effectiveSafetyShortTicks > NeuralSafetyVerifier.ShortForecastTicks;
        bool safetyProgressMask = SafetyProgressMaskActive;
        bool trainSupervision = TrainSupervisionActive;
        bool speedDrillCvar = trainSupervision
            && (_cfg.Stage is CourseGenerator.Stage.Flat or CourseGenerator.Stage.Corridor)
            && ReadTrainingCvar("bot_neural_speed_drills", 0f) != 0f
            && TraversalController.ProStrafeEnabled;
        NeuralSafetyVerifier? verifier = runSafetyVerifier ? (_safetyVerifier ??= new NeuralSafetyVerifier()) : null;
        float worldMinsZ = _course?.World.WorldMins.Z ?? -4096f;

        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            a.SafetyVerifierPenalty = 0f;
            a.LastSafetyVerification = SafetyVerificationResult.Skipped;
            a.LastTrainSupFlags = 0;
            a.LastTrainSupMove = 0;
            a.LastTrainSupSafeMask = 0u;
            if (a.Done) continue;
            a.ThinksBeforeStep = a.Loco.ThinkCount;
            a.PrevOrigin = a.Player.Origin;
            a.PrevOnGround = a.Player.OnGround;
            a.TickOrigins[0] = a.Player.Origin;
            a.TickOriginCount = 1;
            a.HadMeasuredDwellTickThisStep = false;
            a.DwellReachedTargetInStep = false;
            a.DwellHPrev = a.DwellH;
            if (_evalPolicy is not null) continue;
            NeuralAction decoded = ActionEncoding.Decode(actions.Slice(i * ActionEncoding.Size, ActionEncoding.Size));
            a.Loco.PendingExternalAction = decoded;

            SafetyVerificationResult sv = SafetyVerificationResult.Skipped;
            if (verifier is not null)
            {
                sv = verifier.Evaluate(
                    a.Player,
                    in decoded,
                    a.Loco.LastObservationFrame,
                    a.Loco.LastObservation,
                    _field,
                    a.Distance,
                    _features,
                    _world.Time,
                    a.Brain.Nav.MaxSpeed,
                    worldMinsZ,
                    isStage12: _cfg.Stage == CourseGenerator.Stage.ArrivalHold,
                    shortForecastTicks: effectiveSafetyShortTicks,
                    progressFilteredMask: safetyProgressMask);
                a.LastSafetyVerification = sv;
                a.SafetyVerifierPenalty = sv.Penalty;
            }

            // Wave 19 W19-B2: capture state-t training supervision labels BEFORE advancing physics so every
            // label aligns 1:1 with obs[t] and act[t] (even if this step kills/auto-resets the agent).
            if (trainSupervision && !a.Player.IsDead && a.Player.Health > 0f)
            {
                if (sv.Evaluated
                    && sv.ChosenUnsafe
                    && sv.SafeAlternativeFound
                    && sv.SafeActionMask != 0u
                    && sv.BestAlternative != SafetyAlternativeKind.None
                    && StageSupportsSafetyVerifier(_cfg.Stage))
                {
                    a.LastTrainSupFlags |= TrainSupFlagHazardCorrValid;
                    if (sv.CorrectiveJump)
                        a.LastTrainSupFlags |= TrainSupFlagHazardCorrJump;
                    a.LastTrainSupMove = (byte)Math.Clamp((int)sv.CorrectiveMove, 0, ActionSpace.MoveCount - 1);
                    a.LastTrainSupSafeMask = sv.SafeActionMask & NeuralSafetyVerifier.FullSafeActionMask;
                }

                bool realRunway = RealMapSpeedSupervision;
                if (((speedDrillCvar && a.EpisodeSpeedDrill) || realRunway)
                    && !sv.ChosenUnsafe
                    && a.Player.WaterLevel == 0
                    && a.Player.LadderEntity is null
                    && (a.Player.Origin - a.Target).LengthSquared() > 192f * 192f)
                {
                    ReadOnlySpan<float> obsT = a.Loco.LastObservation;
                    bool inHopWindow = a.Player.OnGround
                        || (obsT.Length >= NeuralObservation.Size
                            && obsT[NeuralObservation.OffLanding + 0] >= 0.99f
                            && obsT[NeuralObservation.OffLanding + 1] <= 0.0625f);
                    if (inHopWindow)
                    {
                        MoveIntent intentT = IsObjectiveStage(Stage) ? BuildWave7ObservationIntent(a) : BuildIntent(a);
                        if ((!realRunway || IsRealRunway(a.Player, in intentT, obsT, in sv, _field, _features, earlySafetyProbes))
                            && TraversalController.EvaluateSpeedJumpSupervisionSafety(
                                a.Player, in intentT, _field, _features, a.Brain.Nav.MaxSpeed))
                        {
                            a.LastTrainSupFlags |= TrainSupFlagSpeedJumpOpp;
                        }
                    }
                }
            }
        }

        // Step using the world's actual sys_ticrate (A2), guaranteeing exact 1 tick per Frame() call.
        // Record per-physics-tick player origins (Stage 11 sweeps), per-tick Stage 12 strict continuous calm,
        // and passive Wave 11 F1 tick-level camera & speed telemetry immediately after each physics tick.
        float tickSec = TickSeconds;
        bool trackS12Dwell = _cfg.Stage == CourseGenerator.Stage.ArrivalHold;
        bool trackTickTel = _cfg.TickTelemetryEnabled || TimedCapture;
        Span<bool> s12WasInGrace = trackS12Dwell ? stackalloc bool[_agents.Count] : default;
        Span<bool> s12PrevGround = trackS12Dwell ? stackalloc bool[_agents.Count] : default;
        Span<long> s12PrevJumpCount = trackS12Dwell ? stackalloc long[_agents.Count] : default;

        for (int t = 0; t < _cfg.TicksPerStep; t++)
        {
            if (trackS12Dwell || trackTickTel)
            {
                for (int i = 0; i < _agents.Count; i++)
                {
                    Agent a = _agents[i];
                    if (a.Done) continue;
                    if (trackTickTel)
                    {
                        a.TickTelPreTickVel = a.Player.Velocity;
                        a.TickTelPreTickOnGround = a.Player.OnGround;
                        if (!a.Player.OnGround)
                            a.TickTelPreTickPotential = Potential(a, a.Player.Origin);
                    }
                    if (trackS12Dwell && a.Phase == HoldPhase.Dwell)
                    {
                        s12WasInGrace[i] = a.DwellGraceRemaining > 0f;
                        s12PrevGround[i] = a.Player.OnGround;
                        s12PrevJumpCount[i] = a.Player.PhysicsOrdinaryJumpCount;
                    }
                }
            }

            _world.Frame(tickSec);

            for (int i = 0; i < _agents.Count; i++)
            {
                Agent a = _agents[i];
                if (a.Done) continue;
                if (AdvancedMovement)
                {
                    a.Brain.BoundNeuralPitchAfterPhysics();
                    if (Stage == CourseGenerator.Stage.SpeedCorridor)
                    {
                        float yaw = a.Player.ViewAngles.Y;
                        float step = TraversalController.WrapAngle180(yaw - a.SpeedYaw);
                        float accel = step - a.SpeedYawStep;
                        a.SpeedJerk += MathF.Abs(accel - a.SpeedYawAccel);
                        a.SpeedYaw = yaw;
                        a.SpeedYawStep = step;
                        a.SpeedYawAccel = accel;
                    }
                }
                if (a.Player.OnGround)
                    a.LastGroundedZ = a.Player.Origin.Z;
                if (a.TickOriginCount < a.TickOrigins.Length)
                    a.TickOrigins[a.TickOriginCount++] = a.Player.Origin;
                float distToTarget = (a.Player.Origin - a.Target).Length();
                if (distToTarget < a.ClosestTargetDist)
                    a.ClosestTargetDist = distToTarget;
                if (trackS12Dwell && a.Phase == HoldPhase.Dwell)
                {
                    bool jumpedThisTick = a.Player.PhysicsOrdinaryJumpCount != s12PrevJumpCount[i];
                    UpdateStage12DwellTick(a, tickSec, s12WasInGrace[i], s12PrevGround[i], jumpedThisTick);
                }
                if (trackTickTel)
                    SampleTickTelemetry(a, tickSec);
            }
        }

        // Refresh moving platform bounds/phases once per step before reading observations (A6).
        _service.RefreshFeatures(_world.Time);
        _totalSimSeconds += tickSec * _cfg.TicksPerStep;

        bool checkCadence = !_hasCustomTicksPerThink;
        bool atWorldBoundary = _autoReset && _worldStep >= _cfg.MaxSteps;

        // Astra #1/#6: in O5 auto-reset mode, perform terminal respawns for ALL agents first (pass 1) before
        // building post-step/post-reset observations (pass 2), so no agent's trace fan sees a peer before respawn.
        Span<bool> emitObs = stackalloc bool[_agents.Count];
        Span<bool> freshlyReset = stackalloc bool[_agents.Count];

        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.Done)
            {
                rewards[i] = 0f;
                dones[i] = 1;
                truncated[i] = 0;
                observations.Slice(i * _obsSize, _obsSize).Clear();
                emitObs[i] = false;
                continue;
            }

            // A2: Verify every active step executes the neural locomotor exactly once on living bots
            // (both external-action training and in-locomotor --bench --policy evaluation). Bots that
            // died mid-step (hazard/telefrag) take BotBrain's dead-bot early return before their think
            // fires and are handled cleanly as terminal in Reward().
            if (checkCadence && !a.Player.IsDead && a.Player.Health > 0f && !a.Player.IsObserver)
            {
                long consumed = a.Loco.ThinkCount - a.ThinksBeforeStep;
                if (consumed == 1)
                {
                    CadenceConsumptions++;
                }
                else
                {
                    CadenceMismatches++;
                    if (_evalPolicy is null)
                    {
                        throw new InvalidOperationException(
                            $"neural cadence mismatch on agent {i} at step {_worldStep}: " +
                            $"expected 1 Think consumption across {_cfg.TicksPerStep} ticks, observed {consumed}");
                    }
                }
            }

            a.Step++;
            if (a.LegChangeCountdown > 0) a.LegChangeCountdown--;
            rewards[i] = Reward(a, out bool terminal, out bool cut);
            if (!terminal && !cut)
                UpdateAgentReplayMaxProgress(a);

            if (_autoReset)
            {
                if (atWorldBoundary)
                {
                    if (!terminal)
                    {
                        cut = true;
                        a.Outcome = 4;
                        if (_cfg.StuckReport) ReportStuck(a);
                    }
                    dones[i] = (byte)(terminal ? 1 : 0);
                    truncated[i] = (byte)(cut ? 1 : 0);
                    a.Done = true;
                    if (a.Player.IsDead || a.Player.Health <= 0f)
                        a.Brain.ResetForNewEpisode(_world.Time, clearSuspension: false);
                    a.Brain.NeuralSuspended = true;
                    RecordCompletedAgent(a);
                    LogReachIfNeeded(a);
                    RefreshCorridor(a);
                    emitObs[i] = true;
                }
                else if (terminal)
                {
                    // O5: Immediate in-place auto-reset on terminal (arrived/died/fell). Because done=1
                    // masks PPO's bootstrap to 0, returning the fresh reset observation in observations[i]
                    // preserves exact PPO math with zero protocol changes and zero done-agent padding waste.
                    dones[i] = 1;
                    truncated[i] = 0;
                    RecordCompletedAgent(a);
                    LogReachIfNeeded(a);
                    ConfigureAgentForFreshEpisode(a, useSharedEpisodeRoute: _currentMap is null, respawnPlayer: true,
                        clearStepSupervision: false);
                    freshlyReset[i] = true;
                    emitObs[i] = true;
                }
                else
                {
                    dones[i] = 0;
                    truncated[i] = 0;
                    RefreshCorridor(a);
                    emitObs[i] = true;
                }
                continue;
            }

            // Legacy / eval mode (auto-reset off): exact full-episode semantics per agent.
            dones[i] = (byte)(terminal ? 1 : 0);
            truncated[i] = (byte)(cut ? 1 : 0);
            if (terminal || cut)
            {
                a.Done = true;
                a.Brain.NeuralSuspended = true;
                RecordCompletedAgent(a);
                LogReachIfNeeded(a);
            }

            RefreshCorridor(a);
            emitObs[i] = true;
        }

        // Pass 2: for Wave 7 objective stages, run dummy reveal/refresh + freeze ONE authoritative
        // scenario decision BEFORE writing the observation so obs offset 41 (AimRequired) and offset 26
        // (WeaponPermit) match the control mode executed on the next step with 0 nonterminal mismatches.
        if (IsObjectiveStage(_cfg.Stage))
        {
            bool anyLive = false;
            for (int i = 0; i < _agents.Count; i++)
            {
                if (!emitObs[i] || _agents[i].Done) continue;
                anyLive = true;
                break;
            }
            if (anyLive)
            {
                PreStepWave7();
                for (int i = 0; i < _agents.Count; i++)
                {
                    if (!emitObs[i] || _agents[i].Done) continue;
                    PrepareWave7Decision(_agents[i]);
                }
            }
        }

        // Build and emit observations once every resetting agent is at its final spawn and frozen intent is ready.
        for (int i = 0; i < _agents.Count; i++)
        {
            if (!emitObs[i]) continue;
            Agent a = _agents[i];
            if (_evalPolicy is null)
                RunLocomotor(a, advanceSlew: !freshlyReset[i]);
            a.Loco.LastObservation.CopyTo(observations.Slice(i * _obsSize, _obsSize));
        }
    }

    private void LogReachIfNeeded(Agent a)
    {
        if (_cfg.StuckReport && (a.UnreachLongest > 0 || a.UnreachRecovered > 0))
            Log?.Invoke($"[reach] longest={a.UnreachLongest} recovered={a.UnreachRecovered} "
                      + $"outcome={a.Outcome} arrived={(a.Outcome == 1 ? 1 : 0)} "
                      + $"colSpans={a.UnreachColSpans} colAny={(a.UnreachColAny ? 1 : 0)} "
                      + $"nbrAny={(a.UnreachNbrAny ? 1 : 0)}");
    }

    /// <summary>True when every agent has finished, so the trainer should call <see cref="Reset"/>.</summary>
    public bool AllDone()
    {
        for (int i = 0; i < _agents.Count; i++) if (!_agents[i].Done) return false;
        return true;
    }

    public string DebugAgent0()
    {
        if (_agents.Count == 0) return "no agents";
        Agent a = _agents[0];
        bool sameLoco = ReferenceEquals(a.Loco, a.Brain.Locomotor);
        return $"act mv {a.Loco.LastAction.MoveForward:+0.0;-0.0},{a.Loco.LastAction.MoveRight:+0.0;-0.0} " +
               $"jmp {(a.Loco.LastAction.Jump ? 1 : 0)} yaw {a.Loco.LastAction.YawDelta:+00.0;-00.0} " +
               $"pos {a.Player.Origin.X:F0},{a.Player.Origin.Y:F0},{a.Player.Origin.Z:F0} " +
               $"spd {a.Player.Velocity.Length():F0} " +
               $"dist {(a.Player.Origin - a.Target).Length():F0} " +
               $"ground {a.Player.OnGround} step {a.Step} done {a.Done} " +
               $"loco-ok {sameLoco} ext {a.Brain.Locomotor?.UseExternalAction} " +
               $"move {a.Brain.LastInput.MoveValues.X:F0},{a.Brain.LastInput.MoveValues.Y:F0}";
    }

    /// <summary>
    /// Full episode summary for the current world cycle, reporting both exact arrivals and exact completed
    /// agent-episodes (which exceeds <see cref="AgentCount"/> when per-agent auto-reset is enabled).
    /// </summary>
    public (int Arrived, int Completed, float MeanArrivalTime, float MeanRemaining) DetailedEpisodeSummary()
    {
        if (_cycleCompleted > 0)
        {
            return (_cycleArrived,
                _cycleCompleted,
                _cycleArrived > 0 ? _cycleArrivalTimeSum / _cycleArrived : 0f,
                _cycleRemainingSum / _cycleCompleted);
        }

        int arrived = 0;
        float timeSum = 0f, remainSum = 0f;
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            if (a.Arrived) { arrived++; timeSum += a.ArrivalTime; }
            remainSum += MathF.Min(Potential(a, a.Player.Origin), 8000f);
        }
        return (arrived,
            _agents.Count,
            arrived > 0 ? timeSum / arrived : 0f,
            _agents.Count > 0 ? remainSum / _agents.Count : 0f);
    }

    /// <summary>
    /// Wire-compatible 3-tuple episode summary for <c>StepResult</c> (where the trainer computes
    /// <c>arrived / agents_per_host</c>). Normalized to <see cref="AgentCount"/> when auto-reset produced
    /// multiple completions per slot so the reported arrival rate never exceeds 100%.
    /// </summary>
    public (int Arrived, float MeanArrivalTime, float MeanRemaining) EpisodeSummary()
    {
        (int arrived, int completed, float meanTime, float meanRemaining) = DetailedEpisodeSummary();
        int scaledArrived = completed > _agents.Count && _agents.Count > 0
            ? (int)MathF.Round(arrived * (_agents.Count / (float)completed))
            : arrived;
        return (scaledArrived, meanTime, meanRemaining);
    }

    public (int Arrived, int Died, int Fell, int TimedOut) OutcomeCounts()
    {
        if (_cycleCompleted > 0)
            return (_cycleArrived, _cycleDied, _cycleFell, _cycleTimedOut);

        int arrived = 0, died = 0, fell = 0, timedOut = 0;
        for (int i = 0; i < _agents.Count; i++)
        {
            switch (_agents[i].Outcome)
            {
                case 1: arrived++; break;
                case 2: died++; break;
                case 3: fell++; break;
                case 4: timedOut++; break;
            }
        }
        return (arrived, died, fell, timedOut);
    }

    public static readonly float[] RouteBuckets = { 1000f, 1500f, 2500f, 4000f, float.PositiveInfinity };

    public (int[] Arrived, int[] Attempts) ArrivalByRouteLength()
    {
        if (_cycleCompleted > 0)
            return ((int[])_cycleBucketArrived.Clone(), (int[])_cycleBucketAttempts.Clone());

        int[] arrived = new int[RouteBuckets.Length];
        int[] attempts = new int[RouteBuckets.Length];
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent a = _agents[i];
            int b = 0;
            while (b < RouteBuckets.Length - 1 && a.StartPotential > RouteBuckets[b]) b++;
            attempts[b]++;
            if (a.Arrived) arrived[b]++;
        }
        return (arrived, attempts);
    }

    // =============================================================================================
    // reward
    // =============================================================================================

    public const float ArriveRadius = 96f;
    public const float DeathPenalty = 20f;
    public const float ProgressScale = 0.01f;
    public const float ArriveBase = 10f;
    public const float ArriveSpeedBonus = 60f;

    private static float Vitality(Player p) => p.Health + p.GetResource(ResourceType.Armor);

    private static readonly float[] StuckLookaheads = { 64f, 160f, 320f };
    private const int StuckAnchorPeriod = 90;

    private void ProbeUnreachable(Agent a, Vector3 at)
    {
        if (!_field.TryCell(at, out int cx, out int cy)) return;
        a.UnreachColSpans = _field.Column(cx, cy).Length;

        foreach (FloorSpan s in _field.Column(cx, cy))
        {
            if (a.Distance.DistanceAt(new Vector3(at.X, at.Y, s.FloorZ + NavDistanceField.OriginAboveFloor))
                < NavDistanceField.Unreachable)
            {
                a.UnreachColAny = true;
                break;
            }
        }

        for (int dy = -1; dy <= 1 && !a.UnreachNbrAny; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var probe = new Vector3(at.X + dx * NavField.CellSize, at.Y + dy * NavField.CellSize, at.Z);
                if (!_field.TrySampleBelow(probe, out FloorSpan ns)) continue;
                if (a.Distance.DistanceAt(new Vector3(probe.X, probe.Y,
                        ns.FloorZ + NavDistanceField.OriginAboveFloor)) < NavDistanceField.Unreachable)
                {
                    a.UnreachNbrAny = true;
                    break;
                }
            }
        }
    }

    private void ReportStuck(Agent a)
    {
        if (Log is null) return;
        Vector3 at = a.Player.Origin;
        float ownFloor = _field.GroundHeight(at, at.Z);
        string F(float v) => v.ToString("F0", CultureInfo.InvariantCulture);

        string line = $"[stuck] map={_world.MapName} left={F(a.Distance.DistanceAt(at))}"
                    + $" best={F(a.BestPotential)} stalled={_cfg.MaxSteps - a.BestStep}"
                    + $" reach={(a.Distance.IsReachable(at, _features) ? 1 : 0)} longest={a.UnreachLongest}"
                    + $" goalDZ={F(a.Target.Z - at.Z)}"
                    + $" moved={F((at - a.RecentAnchor).Length())}/{a.Step - a.RecentAnchorStep}"
                    + $" spd={F(a.Player.Velocity.Length())}";

        foreach (float look in StuckLookaheads)
        {
            Vector3 ahead = a.Distance.PointAlongRoute(at, look);
            line += $" +{F(look)}=";
            if (!_field.TrySampleBelow(ahead, out FloorSpan span)) { line += "NOFLOOR"; continue; }
            string content = ((NavContent)span.Content).ToString().Replace(", ", "|");
            line += $"{F(span.FloorZ - ownFloor)}/{span.Clearance}/{content}";
        }

        Vector3 fwd = a.Distance.PointAlongRoute(at, 64f) - at;
        fwd.Z = 0f;
        if (fwd.LengthSquared() > 1f)
        {
            fwd = Vector3.Normalize(fwd);
            Vector3 eye = at + new Vector3(0f, 0f, 8f);
            Vector3 mins = a.Player.Mins, maxs = a.Player.Maxs;
            var fanMins = new Vector3(mins.X * 0.6f, mins.Y * 0.6f, mins.Z * 0.5f);
            var fanMaxs = new Vector3(maxs.X * 0.6f, maxs.Y * 0.6f, maxs.Z * 0.5f);
            Vector3 end = eye + fwd * NeuralObservation.TraceFanReach;
            TraceResult fan = Api.Trace.Trace(eye, fanMins, fanMaxs, end, MoveFilter.Normal, a.Player);
            TraceResult hull = Api.Trace.Trace(eye, mins, maxs, end, MoveFilter.Normal, a.Player);
            line += $" fanFrac={fan.Fraction:F2} hullFrac={hull.Fraction:F2}";
        }
        line += $" routeFlips={a.RouteFlips}/{a.RouteSamples}";
        Log(line);
    }

    private float Reward(Agent a, out bool terminal, out bool truncatedOut)
    {
        float r = EvaluateRewardCore(a, out terminal, out truncatedOut);

        // Wave 15 F4: bounded terminal speed/efficiency bonus awarded ONCE on full authoritative completion
        // (zero on timeout, death, fall, or incomplete objective; S5, S7-S10, S12 remain unchanged).
        if (TraversalController.ProStrafeEnabled && terminal && a.Arrived && a.Outcome == 1)
            r += ComputeProStrafeTerminalBonus(a);

        // Only authoritative arrivals earn time credit. A pickup or intermediate waypoint cannot pay.
        if (terminal && a.Arrived && a.Outcome == 1)
            r += FastCompletionBonus(a.Step);

        return r;
    }

    internal float FastCompletionBonus(int step) => FastCaptureReward
        ? (IsCaptureStage ? 30f : 15f) * Math.Clamp(1f - step / (float)Math.Max(1, _cfg.MaxSteps), 0f, 1f)
        : 0f;

    private float ComputeProStrafeTerminalBonus(Agent a)
    {
        float scale;
        float refTime = 0f;
        if (a.EpisodeSpeedDrill && _cfg.Stage is CourseGenerator.Stage.Flat or CourseGenerator.Stage.Corridor)
        {
            scale = 4.0f;
            refTime = _course?.ValidatedReferenceTime ?? 0f;
        }
        else if (_cfg.Stage is CourseGenerator.Stage.RealMaps
                 or CourseGenerator.Stage.TrickJumps
                 or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera
                 or CourseGenerator.Stage.WaypointCircuits)
        {
            scale = 1.0f;
            if (a.StartPotential >= 700f && float.IsFinite(a.StartPotential))
                refTime = a.StartPotential / 420f;
        }
        else
        {
            return 0f;
        }

        float e = a.EpEffWeightSum > 1e-4
            ? Math.Clamp((float)(a.EpEffWeightedSum / a.EpEffWeightSum), 0f, 1f)
            : 0f;
        float h = a.EpOrdHops > 0
            ? Math.Clamp((float)a.EpZeroLossHops / a.EpOrdHops, 0f, 1f)
            : 0f;
        float t = refTime > 1e-3f && a.ArrivalTime > 0f
            ? Math.Clamp((refTime - a.ArrivalTime) / refTime, 0f, 1f)
            : 0f;
        float j = a.EpYawAccelNormCount > 0
            ? Math.Clamp((float)(a.EpYawAccelNormSum / a.EpYawAccelNormCount), 0f, 1f)
            : 0f;

        return scale * Math.Clamp(0.45f * e + 0.25f * h + 0.30f * t - 0.10f * j, 0f, 1f);
    }

    /// <summary>
    /// Wave 18 W18-C verified-landing-gated optional speed shaping: awards a small bounded step bonus for
    /// high-speed strafejump chains ONLY when <c>bot_neural_pro_strafe=1</c>, ordinary traversal owns the
    /// agent, geodesic progress is positive, and both the runway envelope and 608-float landing/clearance
    /// channels confirm safe support ahead (never encouraging jumping off edges or into hazards).
    /// </summary>
    private float ComputeSafeOptionalSpeedStepBonus(Agent a, float progressQu, float newProgress, float dtScale = 1f)
    {
        if (!TraversalController.ProStrafeEnabled || progressQu <= 4f)
            return 0f;

        bool isSpeedDrill = a.EpisodeSpeedDrill
            && _cfg.Stage is CourseGenerator.Stage.Flat or CourseGenerator.Stage.Corridor;
        bool isSpeedStage = _cfg.Stage is CourseGenerator.Stage.RealMaps
            or CourseGenerator.Stage.TrickJumps
            or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera
            or CourseGenerator.Stage.WaypointCircuits;
        if (!isSpeedDrill && !isSpeedStage)
            return 0f;

        Player p = a.Player;
        if (p.IsDead || p.Health <= 0f || p.WaterLevel > 0 || a.StopAtGoal
            || a.InHostileTurretLos || a.Brain.InHostileTurretLos
            || a.SafetyVerifierPenalty > 0f)
            return 0f;

        if (a.Brain.LastControlMode != NeuralControlMode.FreeTraversal)
            return 0f;

        ref readonly TraversalState ts = ref a.Loco.Traversal;
        if (ts.OwnerMode != TraversalOwnerMode.OrdinaryTraversal
            || !ts.ProStrafeDecisionEligible
            || !ts.LastRunwaySafe
            || ts.UnsafeHopCancelled)
            return 0f;

        // When 608-float landing perception is active, additionally require straight-continue support (+1)
        // and high forward safe clearance (>= 96 qu = 0.75) before granting any optional speed shaping.
        ReadOnlySpan<float> obs = a.Loco.LastObservation;
        if (obs.Length >= NeuralObservation.Size)
        {
            if (obs[NeuralObservation.OffLanding + 0] <= 0.5f
                || obs[NeuralObservation.OffLanding + 26] < 0.75f)
                return 0f;
        }

        float xySpeed = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Y * p.Velocity.Y);
        if (isSpeedDrill)
        {
            if (xySpeed <= 360f) return 0f;
            float excess = Math.Clamp((xySpeed - 360f) / 490f, 0f, 1f);
            return 0.03f * excess * dtScale;
        }

        if (xySpeed <= 380f) return 0f;
        float stageExcess = Math.Clamp((xySpeed - 380f) / 470f, 0f, 1f);
        // Pay only for new geodesic ground, so oscillating on a previously cleared segment cannot earn more.
        float scale = 0.008f;
        if (newProgress > 4f && FastCaptureReward && obs.Length >= NeuralObservation.Size
            && !a.LastSafetyVerification.ChosenUnsafe && !a.LastSafetyVerification.Uncertain
            && Vector3.Dot(p.Velocity, ts.RouteDirection) >= 0.80f * xySpeed
            && (!p.OnGround || obs[NeuralObservation.OffLanding + 12] >= 0.5f))
            scale += IsCaptureStage && a.CtfIsCarrying ? 0.048f : 0.024f;
        return scale * stageExcess * dtScale;
    }

    private float AdvancedMovementReward(Agent a, float progress, float newProgress)
    {
        Player p = a.Player;
        ref var shots = ref a.Loco.MovementWeapons;
        if (Stage is CourseGenerator.Stage.BlasterHighClimb or CourseGenerator.Stage.DevastatorVoidSave)
        {
            if (a.RewardedLanding || !p.OnGround || p.IsDead || shots.Launches == 0
                || MathF.Abs(p.Origin.Z - a.Target.Z) > 8
                || Stage == CourseGenerator.Stage.DevastatorVoidSave && shots.Detonations == 0)
                return 0;
            a.RewardedLanding = true;
            return 12;
        }

        // Only pay for new distance. Oscillation, firing into walls and repeatedly
        // crossing the same stretch of runway cannot farm a speed bonus.
        float speed = new Vector2(p.Velocity.X, p.Velocity.Y).Length();
        float threshold = Stage == CourseGenerator.Stage.SpeedCorridor ? 600 : 750;
        float band = Stage == CourseGenerator.Stage.SpeedCorridor ? 280 : 400;
        float gain = Math.Clamp((speed - threshold) / band, 0, 1);
        float bonus = Math.Clamp(MathF.Min(progress, newProgress), 0, 24 * _cfg.TicksPerStep) * gain * 0.006f;
        if (Stage == CourseGenerator.Stage.CrylinkSpeedPull && shots.Pulls > a.RewardedPulls
            && speed > 750 && progress > 0)
        {
            a.RewardedPulls = shots.Pulls;
            bonus += 2 * gain;
        }
        if (a.PreviousSpeed > speed + 96 || speed < 8 && a.Loco.LastAction.MoveForward > 0)
            bonus -= 0.3f;
        a.PreviousSpeed = speed;
        bonus -= 0.004f * a.Loco.TraversalDecisionMeanYawAccelNorm + 0.002f * a.SpeedJerk;
        a.SpeedJerk = 0;
        return bonus;
    }

    private float EvaluateRewardCore(Agent a, out bool terminal, out bool truncatedOut)
    {
        RecordStepSmoothness(a);

        if (IsObjectiveStage(_cfg.Stage))
            return EvaluateWave7Reward(a, out terminal, out truncatedOut);

        terminal = false;
        truncatedOut = false;
        Player p = a.Player;
        float r = 0f;

        // --- progress along the geodesic ---
        float potential = Potential(a, p.Origin);
        float newProgress = a.BestPotential - potential;
        float progressQu = a.PrevPotential - potential;
        r += progressQu * ProgressScale;
        a.PrevPotential = potential;
        if (potential < a.BestPotential) { a.BestPotential = potential; a.BestStep = a.Step; }
        if (a.Step <= 1 || a.Step - a.RecentAnchorStep >= StuckAnchorPeriod)
        {
            a.RecentAnchor = p.Origin;
            a.RecentAnchorStep = a.Step;
        }

        // --- W18-C safe-runway-gated optional speed shaping (S1/S2 speed drills, S6, S8; off when pro_strafe=0) ---
        r += ComputeSafeOptionalSpeedStepBonus(a, progressQu, newProgress);
        if (AdvancedMovement) r += AdvancedMovementReward(a, progressQu, newProgress);

        // O6: Gate diagnostic route-stability & pocket-tolerant reachability probes behind StuckReport.
        if (_cfg.StuckReport)
        {
            if (p.OnGround)
            {
                Vector3 dir = a.Distance.PointAlongRoute(p.Origin, 96f) - p.Origin;
                dir.Z = 0f;
                if (dir.LengthSquared() > 1f)
                {
                    dir = Vector3.Normalize(dir);
                    if (a.PrevRouteDir != Vector3.Zero)
                    {
                        a.RouteSamples++;
                        if (Vector3.Dot(dir, a.PrevRouteDir) < 0f) a.RouteFlips++;
                    }
                    a.PrevRouteDir = dir;
                }
            }

            if (a.Distance.IsReachable(p.Origin, _features))
            {
                if (a.UnreachStreak > a.UnreachRecovered) a.UnreachRecovered = a.UnreachStreak;
                a.UnreachStreak = 0;
            }
            else if (p.OnGround)
            {
                a.UnreachStreak++;
                if (a.UnreachStreak > a.UnreachLongest) a.UnreachLongest = a.UnreachStreak;
                if (a.UnreachStreak == 1 && a.UnreachColSpans < 0) ProbeUnreachable(a, p.Origin);
            }
        }

        // --- time ---
        r -= 0.02f;

        // --- damage taken ---
        float vit = Vitality(p);
        if (vit < a.PrevHealth) r -= (a.PrevHealth - vit) * 0.004f;
        a.PrevHealth = vit;

        // --- bounded hostile turret LOS exposure shaping (Wave 9) ---
        if (a.InHostileTurretLos)
            r -= 0.015f;

        // --- bounded training-only trajectory safety verifier penalty (Wave 16 F3, <= 0.10/decision, off when cvar=0) ---
        if (a.SafetyVerifierPenalty > 0f)
            r -= a.SafetyVerifierPenalty;

        // --- aim constraint ---
        if (a.AimConstraint && !BotBrain.ExpertAimOwnershipEnabled)
        {
            Vector3 d = WrapPitchYaw(a.AimTarget - p.ViewAngles);
            float err = MathF.Sqrt(d.X * d.X + d.Y * d.Y);
            r -= a.AimWeight * MathF.Min(err / 90f, 2f) * 0.03f;
        }

        // --- smoothness / true jerk (A7 + Wave 15 F4 gaze replacement) ---
        // Smaller raw turn cost + genuine view-acceleration jerk + wishmove direction reversal penalty.
        // When bot_neural_traversal_gaze=1 in free traversal, replace raw camera turn penalties with
        // -0.002 * mean(normalized tick acceleration) per decision while preserving movement-reversal penalties.
        NeuralAction last = a.Loco.LastAction;
        if (TraversalController.GazeEnabled
            && a.Brain.LastControlMode == NeuralControlMode.FreeTraversal
            && a.Loco.Traversal.OwnerMode == TraversalOwnerMode.OrdinaryTraversal)
        {
            r -= 0.002f * a.Loco.TraversalDecisionMeanYawAccelNorm;
            if (a.HasPrevAction)
            {
                float moveDot = last.MoveForward * a.PrevMoveForward + last.MoveRight * a.PrevMoveRight;
                if (moveDot < -0.5f)
                    r -= 0.004f;
            }
        }
        else
        {
            float turn = MathF.Abs(last.YawDelta) / NeuralAction.MaxYawRate
                         + MathF.Abs(last.PitchDelta) / NeuralAction.MaxPitchRate;
            r -= turn * 0.0015f;
            if (a.HasPrevAction)
            {
                float yawJerk = MathF.Abs(last.YawDelta - a.PrevYawDelta) / NeuralAction.MaxYawRate;
                float pitchJerk = MathF.Abs(last.PitchDelta - a.PrevPitchDelta) / NeuralAction.MaxPitchRate;
                r -= (yawJerk + pitchJerk) * 0.003f;

                float moveDot = last.MoveForward * a.PrevMoveForward + last.MoveRight * a.PrevMoveRight;
                if (moveDot < -0.5f)
                    r -= 0.004f;
            }
        }
        a.PrevYawDelta = last.YawDelta;
        a.PrevPitchDelta = last.PitchDelta;
        a.PrevMoveForward = last.MoveForward;
        a.PrevMoveRight = last.MoveRight;
        a.HasPrevAction = true;

        // --- terminal states ---
        if (p.IsDead || p.Health <= 0f)
        {
            r -= DeathPenalty;
            terminal = true;
            a.Outcome = 2;
            return r;
        }

        bool needsLanding = Stage is CourseGenerator.Stage.BlasterHighClimb or CourseGenerator.Stage.DevastatorVoidSave;
        if ((!needsLanding || p.OnGround) && (p.Origin - a.Target).LengthSquared() <= ArriveRadius * ArriveRadius)
        {
            a.Arrived = true;
            a.Outcome = 1;
            a.ArrivalTime = MathF.Max(0f, _world.Time - a.EpisodeStartTime);
            float budgetLeft = 1f - a.Step / (float)_cfg.MaxSteps;
            r += ArriveBase + ArriveSpeedBonus * MathF.Max(0f, budgetLeft);
            terminal = true;
            return r;
        }

        if (p.Origin.Z < _course.World.WorldMins.Z - 512f)
        {
            r -= DeathPenalty;
            terminal = true;
            a.Outcome = 3;
            return r;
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

    private float Potential(Agent a, Vector3 at)
    {
        float d = a.Distance.DistanceAt(at);
        if (d >= NavDistanceField.Unreachable
            && a.Distance.TryResolvePhysicalFloorDistance(at, _features, out _, out float fbD))
            d = fbD;
        return d >= NavDistanceField.Unreachable ? (at - a.Target).Length() * 1.5f : d;
    }

    private static Vector3 WrapPitchYaw(Vector3 v)
    {
        v.Y -= MathF.Floor(v.Y / 360f) * 360f;
        if (v.Y >= 180f) v.Y -= 360f;
        while (v.X < -180f) v.X += 360f;
        while (v.X > 180f) v.X -= 360f;
        return v;
    }
}

/// <summary>
/// Wire encoding for one action as the trainer sends it: six discrete choices as indices, then the two
/// continuous view deltas in [-1,1].
/// </summary>
public static class ActionEncoding
{
    /// <summary>Floats per agent on the wire.</summary>
    public const int Size = 8;

    /// <summary>Nine wishmove categories: eight compass directions plus a null. Same table <see cref="ActionSpace"/> uses.</summary>
    public static readonly (float Fwd, float Right)[] MoveTable =
    {
        (0f, 0f),
        (1f, 0f), (0.7071f, 0.7071f), (0f, 1f), (-0.7071f, 0.7071f),
        (-1f, 0f), (-0.7071f, -0.7071f), (0f, -1f), (0.7071f, -0.7071f),
    };

    public static NeuralAction Decode(ReadOnlySpan<float> a)
    {
        int move = Math.Clamp((int)a[0], 0, MoveTable.Length - 1);
        (float fwd, float right) = MoveTable[move];
        return new NeuralAction
        {
            MoveForward = fwd,
            MoveRight = right,
            Jump = a[1] > 0.5f,
            Crouch = a[2] > 0.5f,
            Attack1 = a[3] > 0.5f,
            Attack2 = a[4] > 0.5f,
            WeaponSelect = (int)a[5] - 1,
            YawDelta = Math.Clamp(a[6], -1f, 1f) * NeuralAction.MaxYawRate,
            PitchDelta = Math.Clamp(a[7], -1f, 1f) * NeuralAction.MaxPitchRate,
        };
    }
}
