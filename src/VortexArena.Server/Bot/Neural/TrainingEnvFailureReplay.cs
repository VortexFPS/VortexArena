using System;
using System.Collections.Generic;
using System.Globalization;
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
    // =============================================================================================
    // Wave 15 Pillar 1 (R4): Prioritized Failure Replay — deterministic scenario capture,
    // exact reconstruction, verification, preallocated hot-path ring, and atomic host mailbox.
    // =============================================================================================

    private const int FailureReplayRingCapacity = 256;

    private readonly ReplayOutcomeSlot[] _replayRing = new ReplayOutcomeSlot[FailureReplayRingCapacity];
    private readonly string[] _replayRingTicketIds = new string[FailureReplayRingCapacity];
    private readonly string[] _replayRingScenarioKeys = new string[FailureReplayRingCapacity];
    private readonly string[] _replayRingOpeningObs = new string[FailureReplayRingCapacity];
    private readonly string[] _replayRingMaps = new string[FailureReplayRingCapacity];
    private readonly ReplayScenario?[] _replayRingScenarios = new ReplayScenario?[FailureReplayRingCapacity];
    private readonly string?[] _replayRingParentKeys = new string?[FailureReplayRingCapacity];
    private readonly string?[] _replayRingPerturbations = new string?[FailureReplayRingCapacity];
    private int _replayRingHead;
    private int _replayRingCount;
    private long _replayEventSequence;
    private bool _replayOutcomeRingActive;

    private Random? _replaySchedulerRng;
    private readonly FailureReplayDeck _replayDeck = new();
    private FailureReplayMailbox? _replayMailbox;
    private readonly List<ReplayOutcomeEvent> _replayDrainBuffer = new(32);
    // Deterministic per-shard occurrence counter keyed by canonical scenario_id (Wave 15 F1).
    private readonly Dictionary<string, int> _scenarioOccurrenceCounts = new(StringComparer.Ordinal);

    // Per-episode replay metadata (cold path, updated only on Reset).
    private int _activeScenarioSeed;
    private int _activeBotSeed;
    private int _activeSpawnSeed;
    private byte _activeRouteKind;
    private string _activeConfigSha256 = "";

    // Diagnostic counters (R4.3 / R4.4).
    public long ReplayTicketsRequested { get; private set; }
    public long ReplayTicketsAccepted { get; private set; }
    public long ReplayTicketsReplayed { get; private set; }
    public long ReplayTicketsRejected { get; private set; }
    public long ReplayVerificationMismatches { get; private set; }
    public long ReplayMissingTickets { get; private set; }
    public long ReplayEventsPublished => _replayMailbox?.EventsPublished ?? 0;

    /// <summary>Most recently captured or reconstructed scenario snapshot for agent 0 (null when replay/recording is inactive).</summary>
    public ReplayScenario? LastCapturedScenario => _agents.Count > 0 ? _agents[0].LastCapturedScenario : null;

    /// <summary>Canonical scenario identity key for agent 0's active episode.</summary>
    public string LastScenarioKey => _agents.Count > 0 ? _agents[0].LastScenarioKey : "";

    /// <summary>SHA-256 of agent 0's 576 little-endian opening observation floats.</summary>
    public string LastOpeningObsSha256 => _agents.Count > 0 ? _agents[0].LastOpeningObsSha256 : "";

    /// <summary>True when training-only R4 failure replay is enabled for this environment.</summary>
    public bool IsFailureReplayRequested =>
        ReadTrainingCvar("bot_neural_failure_replay", 0f) != 0f
        || !string.IsNullOrWhiteSpace(_cfg.FailureReplayDir);

    private sealed partial class Agent
    {
        public string LastScenarioKey = "";
        public int LastEpisodeIndex;
        public int LastOccurrenceIndex;
        public string LastPairKey = "";
        public string LastOpeningObsSha256 = "";
        public ReplayScenario? LastCapturedScenario;
        public string ReplayTicketId = "";
        public string? ReplayParentKey;
        public string? ReplayPerturbation;
        public bool ReplayPerturbationBootstrap;
        public byte ReplaySourceKind;
        public byte ReplayRequestedSubtype;
        public byte ReplayRealizedSubtype;
        public float ReplayMaxProgress;
        public float DisplacementBearing = float.NaN;
        public ReplayDeathCause LastDeathCause;
        public ReplayDeathSubtype LastDeathSubtype;
        public float LastGroundedZ;
        public bool EpisodeSpeedDrill;
    }

    private void EnsureFailureReplayMailbox()
    {
        if (_replayMailbox is not null || string.IsNullOrWhiteSpace(_cfg.FailureReplayDir))
            return;
        int hostId = _cfg.FailureReplayHostId >= 0 ? _cfg.FailureReplayHostId : 0;
        string runId = string.IsNullOrWhiteSpace(_cfg.FailureReplayRunId)
            ? $"seed{_cfg.Seed}"
            : _cfg.FailureReplayRunId;
        _replayMailbox = new FailureReplayMailbox(_cfg.FailureReplayDir, hostId, runId, _cfg.FailureReplayGeneration);
    }

    /// <summary>
    /// Drain completed replay outcome slots from the preallocated ring into an atomic JSONL batch in the
    /// host's outbox directory. Called ONLY on <see cref="Reset"/> or clean <see cref="Shutdown"/> — never in <see cref="Step"/>.
    /// </summary>
    public void FlushFailureReplayMailbox()
    {
        if (_replayRingCount == 0)
            return;

        if (_replayMailbox is null)
        {
            // No filesystem mailbox attached: simply clear ring slots.
            for (int i = 0; i < _replayRingCount; i++)
            {
                int idx = (_replayRingHead + i) % FailureReplayRingCapacity;
                _replayRing[idx].Occupied = false;
                _replayRingScenarios[idx] = null;
                _replayRingParentKeys[idx] = null;
                _replayRingPerturbations[idx] = null;
            }
            _replayRingHead = 0;
            _replayRingCount = 0;
            return;
        }

        _replayDrainBuffer.Clear();
        for (int i = 0; i < _replayRingCount; i++)
        {
            int idx = (_replayRingHead + i) % FailureReplayRingCapacity;
            ref ReplayOutcomeSlot slot = ref _replayRing[idx];
            if (!slot.Occupied) continue;

            _replayDrainBuffer.Add(new ReplayOutcomeEvent(
                RunId: _replayMailbox.RunId,
                HostId: _replayMailbox.HostId,
                Generation: _replayMailbox.Generation,
                Sequence: slot.Sequence,
                TicketId: _replayRingTicketIds[idx],
                ScenarioKey: _replayRingScenarioKeys[idx],
                OpeningObsSha256: _replayRingOpeningObs[idx],
                Stage: slot.Stage,
                Map: _replayRingMaps[idx],
                Source: slot.Source,
                RequestedSubtype: slot.RequestedSubtype,
                RealizedSubtype: slot.RealizedSubtype,
                OutcomeCode: slot.OutcomeCode,
                DeathCause: slot.DeathCause,
                Steps: slot.Steps,
                ArrivalTime: slot.ArrivalTime,
                Progress: slot.Progress,
                MaxProgress: slot.MaxProgress,
                StartDistance: slot.StartDistance,
                FailureLeg: slot.FailureLeg,
                FailurePhase: slot.FailurePhase,
                FailedRecoveries: slot.FailedRecoveries,
                Scenario: _replayRingScenarios[idx],
                ParentKey: _replayRingParentKeys[idx],
                Perturbation: _replayRingPerturbations[idx],
                DeathSubtype: FailureReplayJson.DeathSubtypeName((ReplayDeathSubtype)slot.DeathSubtype)));

            slot.Occupied = false;
            _replayRingScenarios[idx] = null;
            _replayRingParentKeys[idx] = null;
            _replayRingPerturbations[idx] = null;
        }
        _replayRingHead = 0;
        _replayRingCount = 0;

        if (_replayDrainBuffer.Count > 0)
        {
            _replayMailbox.PublishOutboxBatch(_replayDrainBuffer);
            _replayDrainBuffer.Clear();
        }
    }

    /// <summary>
    /// Hot-path zero-allocation outcome capture invoked from <see cref="RecordCompletedAgent"/> when
    /// failure replay is active. Copies only primitive values and existing object references into the
    /// preallocated 256-entry ring buffer — zero string interpolation, zero JSON, zero DB I/O.
    /// </summary>
    private void RecordFailureReplayOutcomeHotPath(Agent a)
    {
        if (!_replayOutcomeRingActive)
            return;

        int slotIdx;
        if (_replayRingCount < FailureReplayRingCapacity)
        {
            slotIdx = (_replayRingHead + _replayRingCount) % FailureReplayRingCapacity;
            _replayRingCount++;
        }
        else
        {
            // Ring full: overwrite oldest slot without allocating.
            slotIdx = _replayRingHead;
            _replayRingHead = (_replayRingHead + 1) % FailureReplayRingCapacity;
        }

        float curDist = Potential(a, a.Player.Origin);
        int completedLegs;
        int totalLegs;
        byte failurePhase;
        switch (_cfg.Stage)
        {
            case CourseGenerator.Stage.WaypointCircuits:
                completedLegs = a.Plan?.Cursor ?? 0;
                totalLegs = Math.Max(1, a.Plan?.Count ?? 1);
                failurePhase = 0;
                break;
            case CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera:
                completedLegs = a.CtfIsCarrying ? 1 : 0;
                totalLegs = 2;
                failurePhase = (byte)(a.CtfIsCarrying ? 1 : 0);
                break;
            case CourseGenerator.Stage.ArrivalHold:
                completedLegs = (int)a.Phase;
                totalLegs = 4;
                failurePhase = (byte)a.Phase;
                break;
            default:
                completedLegs = 0;
                totalLegs = 1;
                failurePhase = _cfg.Stage == CourseGenerator.Stage.CombatTraversal ? (byte)a.CombatKind : (byte)0;
                break;
        }

        float dwellFrac = a.DwellDuration > 1e-4f
            ? Math.Clamp(a.DwellAccumulated / a.DwellDuration, 0f, 1f)
            : 0f;
        float progress = FailureReplayPriority.ComputeProgress(
            _cfg.Stage, completedLegs, totalLegs, a.StartPotential, curDist, a.Phase, dwellFrac, a.Arrived);
        float maxProgress = MathF.Max(a.ReplayMaxProgress, progress);

        byte deathCause = (byte)a.LastDeathCause;
        if (deathCause == 0 && a.Outcome == 3)
            deathCause = (byte)ReplayDeathCause.FallVoid;
        else if (deathCause == 0 && a.Outcome == 2)
            deathCause = (byte)ReplayDeathCause.Unknown;

        byte deathSubtype = (byte)a.LastDeathSubtype;
        if (deathSubtype == 0 && a.Outcome == 3)
            deathSubtype = (byte)ReplayDeathSubtype.SkyDrop;
        else if (deathSubtype == 0 && a.Outcome == 2)
            deathSubtype = (byte)ReplayDeathSubtype.Unknown;
        else if (a.Outcome is not (2 or 3))
            deathSubtype = 0;

        ref ReplayOutcomeSlot slot = ref _replayRing[slotIdx];
        slot.Occupied = true;
        slot.Sequence = ++_replayEventSequence;
        slot.Stage = (int)_cfg.Stage;
        slot.Source = a.ReplaySourceKind;
        slot.RequestedSubtype = a.ReplayRequestedSubtype;
        slot.RealizedSubtype = a.ReplayRealizedSubtype;
        slot.OutcomeCode = a.Outcome;
        slot.DeathCause = deathCause;
        slot.DeathSubtype = deathSubtype;
        slot.Steps = a.Step;
        slot.ArrivalTime = a.ArrivalTime;
        slot.Progress = progress;
        slot.MaxProgress = maxProgress;
        slot.StartDistance = a.StartPotential;
        slot.FailureLeg = completedLegs;
        slot.FailurePhase = failurePhase;
        slot.FailedRecoveries = a.StagnantDetour.UnreachableRecoveryTriggers + a.StagnantDetour.EdgeBanCount;
        slot.SnapshotIndex = slotIdx;

        _replayRingTicketIds[slotIdx] = a.ReplayTicketId;
        _replayRingScenarioKeys[slotIdx] = a.LastScenarioKey;
        _replayRingOpeningObs[slotIdx] = a.LastOpeningObsSha256;
        _replayRingMaps[slotIdx] = _currentMap?.Name ?? "";
        _replayRingParentKeys[slotIdx] = a.ReplayParentKey;
        _replayRingPerturbations[slotIdx] = a.ReplayPerturbation;
        // Only attach the full ReplayScenario snapshot when the episode was freshly drawn (not already known by key)
        // or completed its first yaw-perturbation openingObsSha256 bootstrap, keeping outbox compact while
        // guaranteeing every new failure and freshly stamped perturbation sibling carries its snapshot.
        _replayRingScenarios[slotIdx] =
            (a.ReplaySourceKind is (byte)ReplaySource.FreshOrdinary or (byte)ReplaySource.FreshHard || a.ReplayPerturbationBootstrap)
                ? a.LastCapturedScenario
                : null;
    }

    private void UpdateAgentReplayMaxProgress(Agent a)
    {
        if (!_replayOutcomeRingActive)
            return;
        float curDist = Potential(a, a.Player.Origin);
        int completedLegs = _cfg.Stage switch
        {
            CourseGenerator.Stage.WaypointCircuits => a.Plan?.Cursor ?? 0,
            CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera => a.CtfIsCarrying ? 1 : 0,
            CourseGenerator.Stage.ArrivalHold => (int)a.Phase,
            _ => 0,
        };
        int totalLegs = _cfg.Stage switch
        {
            CourseGenerator.Stage.WaypointCircuits => Math.Max(1, a.Plan?.Count ?? 1),
            CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera => 2,
            CourseGenerator.Stage.ArrivalHold => 4,
            _ => 1,
        };
        float dwellFrac = a.DwellDuration > 1e-4f
            ? Math.Clamp(a.DwellAccumulated / a.DwellDuration, 0f, 1f)
            : 0f;
        float prog = FailureReplayPriority.ComputeProgress(
            _cfg.Stage, completedLegs, totalLegs, a.StartPotential, curDist, a.Phase, dwellFrac, a.Arrived);
        if (prog > a.ReplayMaxProgress)
            a.ReplayMaxProgress = prog;
    }

    private void EnsureRealMapSourceForReplay()
    {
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
        _mapSource.HazardCurriculumEnabled = HazardCurriculumActive;

        (string[] maps, _, _, _) = StageProfile(_cfg.Stage);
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
    }

    private string ComputeActiveConfigSha256()
    {
        string manifestSha = _mapSource?.ComputePoolManifestSha256() ?? "";
        MovementParameters mp = MovementParameters.FromCvars();
        return FailureReplayJson.ComputeConfigSha256(
            _cfg,
            TickSeconds,
            manifestSha,
            in mp,
            expertAimOwnership: BotBrain.ExpertAimOwnershipEnabled,
            settleGuard: BotBrain.SettleGuardEnabled,
            waterResolve: NavDistanceField.WaterResolveEnabled,
            s12Ramp: IsS12RampEnabled(),
            ctfDefender: ReadTrainingCvar("bot_neural_ctf_defender", 0f) != 0f,
            ctfLiveRole: ReadTrainingCvar("bot_neural_ctf_live_role", 0f) != 0f);
    }

    /// <summary>
    /// R4.1 Reset Algorithm: validate mode BEFORE incrementing <c>_episodeIndex</c>, force fresh-world
    /// single-learner isolation, drain outbox, consume any valid inbox ticket or draw fresh with isolated
    /// per-scenario RNG, and verify/capture the exact opening scenario + 576-float observation SHA-256.
    /// </summary>
    private void ResetWithFailureReplay(Span<float> observations)
    {
        // Step 1: validate replay eligibility BEFORE incrementing _episodeIndex.
        if (!FailureReplayGuard.ValidateContext(
            IsTrainingCurriculumActive,
            hasEvalPolicy: _evalPolicy is not null,
            benchMode: _cfg.BenchMode,
            allowHeldOutForEvalOnly: _cfg.AllowHeldOutForEvalOnly,
            stage: _cfg.Stage,
            agents: _cfg.Agents,
            out string? ctxErr))
        {
            throw new InvalidOperationException($"failure replay rejected: {ctxErr}");
        }
        if (string.IsNullOrWhiteSpace(_cfg.DataRoot))
            throw new InvalidOperationException("failure replay requires a real-map --data root");

        // Drain any completed outcomes from the previous episode before starting the next one.
        EnsureFailureReplayMailbox();
        FlushFailureReplayMailbox();

        _episodeIndex++;
        ClearCycleStats();
        _replayOutcomeRingActive = true;
        _replaySchedulerRng ??= new Random(unchecked(_cfg.Seed * (int)2654435761U));
        EnsureRealMapSourceForReplay();

        ReplayTicket? ticket = null;
        if (_replayMailbox is not null)
        {
            ReplayTicketsRequested++;
            if (_replayMailbox.TryConsumeNextTicket(out ReplayTicket? consumed, out string? ticketErr))
            {
                ticket = consumed;
            }
            else
            {
                ReplayMissingTickets++;
                if (!string.IsNullOrEmpty(ticketErr))
                    Log?.Invoke($"[replay] skipped corrupt ticket: {ticketErr}");
            }
        }

        // If ticket requests replaying an exact scenario, validate admission and attempt exact reconstruction.
        if (ticket is not null && ticket.Scenario is not null)
        {
            if (FailureReplayGuard.ValidateScenarioAdmission(
                ticket.Scenario, _cfg.Stage, _mapSource,
                IsTrainingCurriculumActive, _evalPolicy is not null, _cfg.BenchMode, _cfg.AllowHeldOutForEvalOnly, _cfg.Agents,
                out string? admitErr))
            {
                ReplayTicketsAccepted++;
                if (TryReconstructScenarioInternal(ticket.Scenario, observations, allowEvalManifest: false,
                    ticketId: ticket.TicketId, sourceKind: ticket.Source, requestedSubtype: ticket.RequestedSubtype,
                    parentKey: ticket.ParentKey, perturbation: ticket.Perturbation,
                    out string? verifyErr))
                {
                    ReplayTicketsReplayed++;
                    return;
                }
                ReplayVerificationMismatches++;
                ReplayTicketsRejected++;
                Log?.Invoke($"[replay] rejecting ticket '{ticket.TicketId}' after reconstruction mismatch: {verifyErr}; falling back to fresh draw");
            }
            else
            {
                ReplayTicketsRejected++;
                Log?.Invoke($"[replay] rejecting ticket '{ticket.TicketId}' at admission guard: {admitErr}; falling back to fresh draw");
            }
            ticket = null;
        }

        // Fresh episode draw with isolated scheduler vs scenario randomness.
        ReplaySource source;
        ReplayHardSubtype requestedSubtype;
        string ticketId;
        string? parentKey = null;
        string? perturbation = null;
        int scenarioSeed, botSeed, spawnSeed;

        if (ticket is not null)
        {
            ReplayTicketsAccepted++;
            source = (ReplaySource)ticket.Source;
            requestedSubtype = (ReplayHardSubtype)ticket.RequestedSubtype;
            ticketId = ticket.TicketId;
            parentKey = ticket.ParentKey;
            perturbation = ticket.Perturbation;
            scenarioSeed = ticket.ScenarioSeed != 0 ? ticket.ScenarioSeed : _replaySchedulerRng.Next(1, int.MaxValue);
            botSeed = ticket.BotSeed != 0 ? ticket.BotSeed : _replaySchedulerRng.Next(1, int.MaxValue);
            spawnSeed = ticket.SpawnSeed != 0 ? ticket.SpawnSeed : _replaySchedulerRng.Next(1, int.MaxValue);
        }
        else
        {
            source = _replayDeck.NextSlot(_replaySchedulerRng, hasFailures: false, hasSentinels: false);
            requestedSubtype = source == ReplaySource.FreshHard
                ? FailureReplayDeck.PickFreshHardSubtype(_cfg.Stage, _replaySchedulerRng)
                : ReplayHardSubtype.None;
            ticketId = $"fresh-{_episodeIndex}";
            scenarioSeed = _replaySchedulerRng.Next(1, int.MaxValue);
            botSeed = _replaySchedulerRng.Next(1, int.MaxValue);
            spawnSeed = _replaySchedulerRng.Next(1, int.MaxValue);
        }

        ResetFreshReplayableEpisode(observations, scenarioSeed, botSeed, spawnSeed,
            ticketId, (byte)source, requestedSubtype, parentKey, perturbation);
    }

    // Replay always rebuilds the world. Amortize only immutable geometry and the validated
    // graph across fresh draws; explicit scenario tickets still select their exact map.
    private const int FreshEpisodesPerMap = FailureReplayDeck.DeckSize;

    // Stratify fresh requests so a short rotation cannot randomly miss rare climbs.
    // The six hard-only slots use the same 3:2:1 hazard proportions as the full deck.
    private readonly int[] _freshCategories = Enumerable.Range(0, 20).ToArray();
    private readonly int[] _hardCategories = Enumerable.Range(14, 6).ToArray();
    private int _freshRemaining, _hardRemaining;

    private static MapCourseSource.HazardRouteCategory DrawCategory(Random rng, int[] deck, ref int remaining)
    {
        if (remaining == 0) remaining = deck.Length;
        int i = rng.Next(remaining--);
        (deck[i], deck[remaining]) = (deck[remaining], deck[i]);
        return deck[remaining] switch
        {
            < 10 => MapCourseSource.HazardRouteCategory.Ordinary,
            < 14 => MapCourseSource.HazardRouteCategory.Long,
            < 17 => MapCourseSource.HazardRouteCategory.VoidRim,
            < 19 => MapCourseSource.HazardRouteCategory.LiquidRim,
            _ => MapCourseSource.HazardRouteCategory.ConstrainedClimb,
        };
    }

    private void ResetFreshReplayableEpisode(
        Span<float> observations,
        int scenarioSeed,
        int botSeed,
        int spawnSeed,
        string ticketId,
        byte sourceKind,
        ReplayHardSubtype requestedSubtype,
        string? parentKey = null,
        string? perturbation = null)
    {
        var scenarioRng = new Random(scenarioSeed);
        _activeScenarioSeed = scenarioSeed;
        _activeBotSeed = botSeed;
        _activeSpawnSeed = spawnSeed;

        // Force fresh world (equivalent of bot_neural_world_reuse=1 and bot_neural_auto_reset=0).
        _worldReuseCount = 0;
        _autoReset = false;

        MapCourseSource.PreparedMap map;
        Vector3 spawn, target;
        NavDistanceField dist;
        ReplayHardSubtype realizedSubtype = ReplayHardSubtype.None;

        if (IsCaptureStage)
        {
            BootValidatedCtfWorldDeterministic(observations, scenarioRng, botSeed, spawnSeed,
                requestedSubtype, out realizedSubtype);
            FinalizeCapturedReplayEpisode(observations, ticketId, sourceKind, (byte)requestedSubtype, (byte)realizedSubtype,
                parentKey, perturbation);
            return;
        }

        (_, float minRoute, float maxRoute, float maxStepUp) = StageProfile(_cfg.Stage);
        _episodeS6Mix = S6RouteMixKind.Ordinary;
        _episodeHazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        _episodeRealizedHazardCategory = MapCourseSource.HazardRouteCategory.Ordinary;
        _episodeRouteGeometryFlags = MapCourseSource.RouteGeometryFlags.None;
        (MapCourseSource.PreparedMap Map, Vector3 Spawn, Vector3 Target, NavDistanceField Distance)? draw = null;

        if (_cfg.Stage == CourseGenerator.Stage.RealMaps)
        {
            if (HazardCurriculumActive)
            {
                _episodeHazardCategory = requestedSubtype switch
                {
                    ReplayHardSubtype.S6LongRoute => MapCourseSource.HazardRouteCategory.Long,
                    ReplayHardSubtype.S6HazardOrMultiLevel => DrawCategory(scenarioRng, _hardCategories, ref _hardRemaining),
                    _ => DrawCategory(scenarioRng, _freshCategories, ref _freshRemaining),
                };
                var w22Draw = _mapSource!.NextHazardCurriculumEpisode(
                    scenarioRng, _episodeHazardCategory, minRoute, maxRoute, maxStepUp, recordStats: false,
                    episodesPerMap: FreshEpisodesPerMap);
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
            else if (requestedSubtype == ReplayHardSubtype.S6HazardOrMultiLevel)
            {
                draw = _mapSource!.NextHazardOrMultiLevelEpisode(scenarioRng, minRoute, maxRoute, maxStepUp);
                if (draw is not null)
                {
                    _episodeS6Mix = S6RouteMixKind.HazardOrMultiLevel;
                    realizedSubtype = ReplayHardSubtype.S6HazardOrMultiLevel;
                }
            }
            else if (requestedSubtype == ReplayHardSubtype.S6LongRoute)
            {
                draw = _mapSource!.NextEpisode(scenarioRng, MathF.Max(minRoute, 4000f), maxRoute, maxStepUp);
                draw ??= _mapSource.NextEpisode(scenarioRng, MathF.Max(minRoute, 2500f), maxRoute, maxStepUp);
                if (draw is not null)
                {
                    _episodeS6Mix = S6RouteMixKind.LongRoute;
                    realizedSubtype = ReplayHardSubtype.S6LongRoute;
                }
            }
            draw ??= _mapSource!.NextEpisode(scenarioRng, minRoute, maxRoute, maxStepUp);
        }
        else if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
        {
            bool shortApproach = requestedSubtype == ReplayHardSubtype.None && scenarioRng.NextDouble() < 0.35;
            float effMin = shortApproach ? 250f : 700f;
            float effMax = shortApproach ? 700f : 2200f;
            draw = _mapSource!.NextEpisode(scenarioRng, effMin, effMax, maxStepUp);
        }
        else if (_cfg.Stage == CourseGenerator.Stage.WaypointCircuits
                 && HazardCurriculumActive)
        {
            if (requestedSubtype != ReplayHardSubtype.S11HardCircuit)
                _episodeHazardCategory = DrawCategory(scenarioRng, _freshCategories, ref _freshRemaining);
            var w22Draw = _mapSource!.NextHazardCurriculumEpisode(
                scenarioRng, _episodeHazardCategory, minRoute, maxRoute, maxStepUp, recordStats: false,
                episodesPerMap: FreshEpisodesPerMap);
            if (w22Draw is not null)
            {
                _episodeRealizedHazardCategory = w22Draw.Value.RealizedCategory;
                _episodeRouteGeometryFlags = w22Draw.Value.Flags;
                draw = (w22Draw.Value.Map, w22Draw.Value.Spawn, w22Draw.Value.Target, w22Draw.Value.Distance);
            }
            draw ??= _mapSource.NextEpisode(scenarioRng, minRoute, maxRoute, maxStepUp);
        }
        else
        {
            draw = _mapSource!.NextEpisode(scenarioRng, minRoute, maxRoute, maxStepUp);
        }

        if (draw is null)
            throw new InvalidOperationException("no map in the pool produced a reachable A/B pair for failure replay");
        (map, spawn, target, dist) = draw.Value;

        if (!FailureReplayGuard.ValidateMapAdmission(
            map.Name, map.BspSha256, _cfg.Stage, _mapSource,
            IsTrainingCurriculumActive, _evalPolicy is not null, _cfg.BenchMode, _cfg.AllowHeldOutForEvalOnly, _cfg.Agents,
            out string? mapErr))
        {
            throw new InvalidOperationException($"failure replay map admission rejected '{map.Name}': {mapErr}");
        }

        BootFreshRealMapWorld(map, spawn, target, dist, gameType: "dm", botSeed: botSeed, spawnSeed: spawnSeed);

        if (_cfg.Stage == CourseGenerator.Stage.CombatTraversal)
            AttachCombatTelemetry();

        SpawnSingleReplayableAgentAndSettle(observations, scenarioRng, requestedSubtype, out realizedSubtype);
        FinalizeCapturedReplayEpisode(observations, ticketId, sourceKind, (byte)requestedSubtype, (byte)realizedSubtype,
            parentKey, perturbation);
    }

    private void BootFreshRealMapWorld(
        MapCourseSource.PreparedMap map,
        Vector3 spawn,
        Vector3 target,
        NavDistanceField? prebuiltDist,
        string gameType,
        int botSeed,
        int spawnSeed)
    {
        _currentMap = map;
        _worldReuseCount = 1;
        _worldStage = _cfg.Stage;

        var dicts = new List<EntityDict>(map.Entities);
        if (string.Equals(gameType, "ctf", StringComparison.OrdinalIgnoreCase))
        {
            if (map.Anchors.Count > 0)
                dicts.Add(new EntityDict("info_player_deathmatch", map.Anchors[0]));
        }
        else
        {
            dicts.Add(new EntityDict("info_player_deathmatch", spawn));
        }

        Cvars.Set("bot_neural", "0");
        RetireWorld();
        SpawnSystem.Reseed(spawnSeed);

        _world = new GameWorld(map.World, dicts)
        {
            MapName = map.Name,
            BrushModels = map.Submodels,
            MapBsp = map.Bsp,
            PreloadedServerConfig = _mapSource!.ServerConfig,
            PreloadedBspSurfaces = map.Surfaces,
            ConfigReader = path => _mapSource!.Vfs.Exists(path) ? _mapSource.Vfs.ReadText(path) : null,
        };
        BootTrainingWorld(_world, gameType);
        ApplyTrainingCvars();
        _autoReset = false;
        AttachDeathTelemetry();

        _field = map.Field;
        _features = new MapFeatures();
        _features.Build(_world.Services.EntityTable.All, _world.Warpzones.Zones);
        (_, int warpSources) = NavDistanceField.RegisterWarps(_field, _features);

        if (prebuiltDist is not null)
            _distance = warpSources > 0 ? NavDistanceField.Build(_field, target) : prebuiltDist;
        else
            _distance = NavDistanceField.Build(_field, target);

        _course = new CourseGenerator.Course { World = map.World, Spawn = spawn, Target = target };

        _dummyNet ??= PolicyNetwork.CreateUntrained(_obsSize, ActionSpace.Size);
        _service = NeuralBotService.ForPreparedMap(_evalPolicy ?? _dummyNet, _field, _features, map.Name);
        _world.Bots.TrainingMode = true;
        _world.Bots.ObjectiveStrategyTokens = IsCaptureStage
            && ReadTrainingCvar("bot_neural_ctf_live_role", 0f) != 0f;
        _world.Bots.Neural = _service;
        _world.Bots.SetBotSeed(botSeed);
        Cvars.Set("bot_neural", "1");
    }

    private void BootValidatedCtfWorldDeterministic(
        Span<float> observations,
        Random scenarioRng,
        int botSeed,
        int spawnSeed,
        ReplayHardSubtype requestedSubtype,
        out ReplayHardSubtype realizedSubtype)
    {
        realizedSubtype = ReplayHardSubtype.None;
        string? lastFailReason = null;
        string? lastFailedMap = null;
        int maxAttempts = Math.Max(1, _mapSource!.DiscoverCtfMaps().Count + 2);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            IReadOnlyList<string> eligible = _mapSource.DiscoverCtfMaps();
            if (eligible.Count == 0) break;
            _mapSource.Only = eligible as string[] ?? new List<string>(eligible).ToArray();

            string? ctfMapName = _mapSource.PickScheduledMap(scenarioRng);
            if (ctfMapName is null) break;

            if (!FailureReplayGuard.ValidateMapAdmission(
                ctfMapName, null, _cfg.Stage, _mapSource,
                IsTrainingCurriculumActive, _evalPolicy is not null, _cfg.BenchMode, _cfg.AllowHeldOutForEvalOnly, _cfg.Agents,
                out string? admitErr))
            {
                lastFailedMap = ctfMapName;
                lastFailReason = admitErr;
                continue;
            }

            MapCourseSource.PreparedMap? map = _mapSource.Prepare(ctfMapName);
            if (map is null)
            {
                lastFailedMap = ctfMapName;
                lastFailReason = "Prepare() returned null";
                _mapSource.QuarantineCtfMap(ctfMapName);
                continue;
            }

            BootFreshRealMapWorld(map, map.Anchors[0], map.Anchors[0], prebuiltDist: null,
                gameType: "ctf", botSeed: botSeed, spawnSeed: spawnSeed);

            string? failReason = null;
            if (_world.GameType is not Ctf ctf || !ValidateCtfMapReachability(ctf, map, out failReason))
            {
                lastFailedMap = map.Name;
                lastFailReason = failReason ?? "GameWorld did not boot Ctf gametype";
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

            AttachCombatTelemetry();
            SpawnSingleReplayableAgentAndSettle(observations, scenarioRng, requestedSubtype, out realizedSubtype);
            return;
        }

        throw new InvalidOperationException(
            $"No 3D-reachable two-flag CTF maps available for replay under '{_cfg.DataRoot}' " +
            $"(last rejected '{lastFailedMap}': {lastFailReason})");
    }

    private void SpawnSingleReplayableAgentAndSettle(
        Span<float> observations,
        Random scenarioRng,
        ReplayHardSubtype requestedSubtype,
        out ReplayHardSubtype realizedSubtype)
    {
        realizedSubtype = ReplayHardSubtype.None;
        _agents.Clear();

        // Temporarily swap _rng only for scenario setup so all existing SetupStage* and placement retry
        // code draws deterministically from scenarioRng without touching the outer scheduler stream.
        Random savedRng = _rng;
        _replayScenarioRngOverride = scenarioRng;
        _replayForcedHardSubtype = requestedSubtype;
        try
        {
            Agent spawned = SpawnAgent(0);
            spawned.Brain.NeuralSuspended = true;
            _agents.Add(spawned);

            float tickSec = TickSeconds;
            for (int t = 0; t < 2; t++) _world.Frame(tickSec);

            Agent a = _agents[0];
            if (a.Player.IsFreed)
                throw new InvalidOperationException("learner disconnected during warm-up");
            a.Loco = a.Brain.Locomotor
                ?? throw new InvalidOperationException("bot population did not attach a locomotor");
            a.Loco.SetObservationSize(_obsSize);
            a.Loco.UseExternalAction = _evalPolicy is null;
            a.Loco.DeferObservationBuild = _evalPolicy is null;

            // Precompute deterministic S12 displacement bearing for replayable episodes (R4.1 step 6).
            if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
                a.DisplacementBearing = (float)(scenarioRng.NextDouble() * Math.Tau);
            else
                a.DisplacementBearing = float.NaN;

            FinalizeAgentPlacementAndState(a);

            if (IsObjectiveStage(_cfg.Stage))
                SetupWave7WorldTargetsAfterPlacement();

            if (IsObjectiveStage(_cfg.Stage))
                PrepareWave7Decision(a);
            RunLocomotor(a);
            a.Loco.LastObservation.CopyTo(observations.Slice(0, _obsSize));

            realizedSubtype = DetermineRealizedSubtype(a);
        }
        finally
        {
            _replayScenarioRngOverride = null;
            _replayForcedHardSubtype = null;
            _ = savedRng;
        }
    }

    private Random? _replayScenarioRngOverride;
    private ReplayHardSubtype? _replayForcedHardSubtype;

    /// <summary>
    /// Active scenario RNG: per-scenario isolated stream during failure replay; in <see cref="Config.BenchMode"/>,
    /// strictly separated between <see cref="_benchDrawRng"/> (reset-time scenario draw) and per-episode
    /// <see cref="_benchStepRng"/> (in-episode stepping); stock <see cref="_rng"/> in standard training.
    /// </summary>
    private Random ActiveScenarioRng =>
        _replayScenarioRngOverride
        ?? (_cfg.BenchMode
            ? (_inBenchStep && _benchStepRng is not null ? _benchStepRng : _benchDrawRng!)
            : _rng);

    private static MapCourseSource.HazardRouteCategory SampleHazardOnlyCategory(Random rng)
    {
        // Preserves W22-F1 relative hazard ratios (15 VoidRim : 10 LiquidRim : 5 ConstrainedClimb).
        double r = rng.NextDouble();
        if (r < 0.50) return MapCourseSource.HazardRouteCategory.VoidRim;
        if (r < (5.0 / 6.0)) return MapCourseSource.HazardRouteCategory.LiquidRim;
        return MapCourseSource.HazardRouteCategory.ConstrainedClimb;
    }

    private ReplayHardSubtype DetermineRealizedSubtype(Agent a) => _cfg.Stage switch
    {
        CourseGenerator.Stage.RealMaps => a.S6RouteKind switch
        {
            S6RouteMixKind.LongRoute => ReplayHardSubtype.S6LongRoute,
            S6RouteMixKind.HazardOrMultiLevel => ReplayHardSubtype.S6HazardOrMultiLevel,
            _ => ReplayHardSubtype.None,
        },
        CourseGenerator.Stage.CombatTraversal => a.S9HardRoute
            ? ReplayHardSubtype.S9VerticalOrObstructed
            : ReplayHardSubtype.None,
        CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera => a.CtfStart switch
        {
            CtfStartKind.ReturnLeg => ReplayHardSubtype.S10ReturnLeg,
            CtfStartKind.HazardApproach => ReplayHardSubtype.S10HazardApproach,
            _ => ReplayHardSubtype.None,
        },
        CourseGenerator.Stage.WaypointCircuits => a.CircuitIsHardDraw
            ? ReplayHardSubtype.S11HardCircuit
            : ReplayHardSubtype.None,
        CourseGenerator.Stage.ArrivalHold => a.S12Start switch
        {
            S12StartKind.RingBrake => ReplayHardSubtype.S12RingBrake,
            S12StartKind.HighSpeedGrounded => ReplayHardSubtype.S12HighSpeedGrounded,
            S12StartKind.HighSpeedAirborne => ReplayHardSubtype.S12HighSpeedAirborne,
            _ => ReplayHardSubtype.None,
        },
        _ => ReplayHardSubtype.None,
    };

    private void FinalizeCapturedReplayEpisode(
        ReadOnlySpan<float> observations,
        string ticketId,
        byte sourceKind,
        byte requestedSubtype,
        byte realizedSubtype,
        string? parentKey = null,
        string? perturbation = null)
    {
        Agent a = _agents[0];
        _activeRouteKind = realizedSubtype;
        _activeConfigSha256 = ComputeActiveConfigSha256();
        string obsSha = FailureReplayJson.ComputeOpeningObsSha256(observations.Slice(0, _obsSize));
        ReplayScenario snapshot = BuildScenarioSnapshot(a, obsSha);
        string key = FailureReplayJson.ComputeScenarioKey(snapshot);

        a.LastCapturedScenario = snapshot;
        a.LastScenarioKey = key;
        a.LastOpeningObsSha256 = obsSha;
        a.ReplayTicketId = ticketId;
        a.ReplayParentKey = parentKey;
        a.ReplayPerturbation = perturbation;
        a.ReplayPerturbationBootstrap = false;
        a.ReplaySourceKind = sourceKind;
        a.ReplayRequestedSubtype = requestedSubtype;
        a.ReplayRealizedSubtype = realizedSubtype;
        a.ReplayMaxProgress = 0f;
        a.LastDeathCause = ReplayDeathCause.None;
    }

    /// <summary>
    /// Format the deterministic unique paired-evaluation key from a canonical <paramref name="scenarioId"/> and
    /// zero-based within-shard <paramref name="occurrenceIndex"/> (<c>scenarioId</c> when 0, else
    /// <c>"{scenarioId}#occ{occurrenceIndex}"</c>).
    /// </summary>
    public static string FormatPairKey(string scenarioId, int occurrenceIndex)
    {
        if (string.IsNullOrEmpty(scenarioId))
            return "";
        return occurrenceIndex == 0 ? scenarioId : $"{scenarioId}#occ{occurrenceIndex}";
    }

    private void AssignEpisodeOccurrenceKey(Agent a)
    {
        a.LastEpisodeIndex = Math.Max(0, _episodeIndex - 1);
        string sid = a.LastScenarioKey;
        if (string.IsNullOrEmpty(sid))
        {
            a.LastOccurrenceIndex = 0;
            a.LastPairKey = "";
            return;
        }
        int occ = _scenarioOccurrenceCounts.TryGetValue(sid, out int prev) ? prev : 0;
        _scenarioOccurrenceCounts[sid] = occ + 1;
        a.LastOccurrenceIndex = occ;
        a.LastPairKey = FormatPairKey(sid, occ);
    }

    /// <summary>
    /// Passive scenario identity &amp; opening observation SHA-256 capture for <c>--bench --episode-json</c>.
    /// Performs zero RNG draws and zero world mutations.
    /// </summary>
    private void CapturePassiveEpisodeIdentity(Agent a, ReadOnlySpan<float> openingObs)
    {
        string obsSha = FailureReplayJson.ComputeOpeningObsSha256(openingObs);
        a.LastOpeningObsSha256 = obsSha;
        if (_currentMap is not null)
        {
            _activeConfigSha256 = ComputeActiveConfigSha256();
            _activeScenarioSeed = _cfg.Seed;
            _activeBotSeed = 1;
            _activeSpawnSeed = 0x5EED;
            _activeRouteKind = (byte)DetermineRealizedSubtype(a);
            ReplayScenario snap = BuildScenarioSnapshot(a, obsSha);
            a.LastCapturedScenario = snap;
            a.LastScenarioKey = FailureReplayJson.ComputeScenarioKey(snap);
        }
        else
        {
            // Generated stage scenario key: deterministic hash of stage, seed, episode index, spawn, target.
            string tag = string.Create(CultureInfo.InvariantCulture,
                $"gen:s={(int)_cfg.Stage}:seed={_cfg.Seed}:ep={_episodeIndex}:a={a.Index}:" +
                $"sp={FailureReplayJson.FloatBitsHex(a.Spawn.X)},{FailureReplayJson.FloatBitsHex(a.Spawn.Y)},{FailureReplayJson.FloatBitsHex(a.Spawn.Z)}:" +
                $"tg={FailureReplayJson.FloatBitsHex(a.Target.X)},{FailureReplayJson.FloatBitsHex(a.Target.Y)},{FailureReplayJson.FloatBitsHex(a.Target.Z)}");
            a.LastScenarioKey = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tag))).ToLowerInvariant();
            a.LastCapturedScenario = null;
        }
        AssignEpisodeOccurrenceKey(a);
    }

    private RWeapon CaptureWeaponState(Player p, bool permit, int permitFlipStep)
    {
        WeaponSlotState st = p.WeaponState(new WeaponSlot(0));
        var owned = new List<int>(8);
        int count = Registry<Weapon>.Count;
        for (int id = 0; id < count; id++)
        {
            Weapon w = Weapons.ById(id);
            if (p.OwnedWeaponSet.Has(w))
                owned.Add(id);
        }

        var ammo = new float[FailureReplayJson.VersionedAmmoOrder.Length];
        for (int i = 0; i < FailureReplayJson.VersionedAmmoOrder.Length; i++)
            ammo[i] = p.GetResource(FailureReplayJson.VersionedAmmoOrder[i]);

        float readyIn = MathF.Max(0f, st.AttackFinished - _world.Time);
        int switchId = p.SwitchWeaponId >= 0 ? p.SwitchWeaponId : st.SwitchWeaponId;
        float nextThinkIn = 0f;
        ReplayWeaponThinkKind thinkKind = ReplayWeaponThinkKind.None;
        if (st.WeaponThink is not null)
        {
            nextThinkIn = MathF.Max(0f, st.WeaponNextThink - _world.Time);
            thinkKind = st.Reloading
                ? ReplayWeaponThinkKind.FinishReload
                : st.State switch
                {
                    WeaponFireState.Raise => ReplayWeaponThinkKind.BecomeReady,
                    WeaponFireState.Drop => ReplayWeaponThinkKind.BecomeClear,
                    WeaponFireState.InUse => ReplayWeaponThinkKind.FinishInUse,
                    _ => ReplayWeaponThinkKind.BecomeReady,
                };
        }
        return new RWeapon(
            CurrentId: st.CurrentWeaponId,
            SwitchId: switchId,
            OwnedIds: owned.ToArray(),
            Ammo: ammo,
            Health: p.Health,
            Armor: p.GetResource(ResourceType.Armor),
            SlotState: (byte)st.State,
            AttackReadyIn: readyIn,
            Reloading: st.Reloading,
            Permit: permit,
            PermitFlipStep: permitFlipStep,
            NextThinkIn: nextThinkIn,
            ThinkKind: (byte)thinkKind);
    }

    private ReplayScenario BuildScenarioSnapshot(Agent a, string openingObsSha256)
    {
        MapCourseSource.PreparedMap map = _currentMap
            ?? throw new InvalidOperationException("ReplayScenario capture requires a prepared real map");

        RLeg[] legs;
        if (_cfg.Stage == CourseGenerator.Stage.WaypointCircuits && a.Plan is not null && a.Plan.Count > 0)
        {
            legs = new RLeg[a.Plan.Count];
            for (int i = 0; i < a.Plan.Count; i++)
            {
                RouteLeg rl = a.Plan.Legs[i];
                int ord = rl.GoalEntity is not null
                    ? MapCourseSource.FindMapEntityOrdinal(map, rl.GoalEntity.ClassName, rl.GoalPos)
                    : -1;
                legs[i] = new RLeg(
                    RVec.From(rl.GoalPos), (byte)rl.Arrival, rl.DwellSeconds,
                    rl.AcceptRadius, rl.RequirePickup, ord);
            }
        }
        else if (IsCaptureStage && a.CtfEnemyFlag is not null && a.CtfHomeFlag is not null)
        {
            string enemyCls = a.CtfEnemyTeam == Teams.Red ? "item_flag_team1" : "item_flag_team2";
            string homeCls = a.CtfTeam == Teams.Red ? "item_flag_team1" : "item_flag_team2";
            int enemyOrd = MapCourseSource.FindMapEntityOrdinal(map, enemyCls, a.CtfEnemyFlag.HomeOrigin);
            int homeOrd = MapCourseSource.FindMapEntityOrdinal(map, homeCls, a.CtfHomeFlag.HomeOrigin);
            legs = new[]
            {
                new RLeg(RVec.From(a.CtfEnemyFlag.HomeOrigin), (byte)ArrivalSemantic.PassThrough, 0f, ArriveRadius, true, enemyOrd),
                new RLeg(RVec.From(a.CtfHomeFlag.HomeOrigin), (byte)ArrivalSemantic.PassThrough, 0f, ArriveRadius, false, homeOrd),
            };
        }
        else if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
        {
            legs = new[]
            {
                new RLeg(RVec.From(a.StopTarget), (byte)ArrivalSemantic.Hold, a.DwellDuration, BotBrain.SettleInnerRadius, false, -1),
                new RLeg(RVec.From(a.ReleaseTarget), (byte)ArrivalSemantic.PassThrough, 0f, ArriveRadius, false, -1),
            };
        }
        else
        {
            legs = new[]
            {
                new RLeg(RVec.From(a.Target), (byte)a.ArrivalMode, 0f, ArriveRadius, false, -1),
            };
        }

        RWeapon weapon = CaptureWeaponState(a.Player, a.WeaponPermit, a.PermitFlipStep);
        var tactics = new RTactics(
            Urgency: a.Urgency,
            AimRequired: a.AimConstraint,
            AimAngles: RVec.From(a.AimTarget),
            AimWeight: a.AimWeight,
            GoalVelocity: RVec.From(a.GoalVelocity),
            DangerStart: a.DangerStartStep,
            DangerDuration: a.DangerDuration,
            DangerDir: RVec.From(a.DangerDir),
            DangerUrgency: a.DangerUrgency);

        RCombat? combat = null;
        if (_combatTargets.Count > 0)
        {
            CombatTarget ct = _combatTargets[0];
            combat = new RCombat(
                Kind: (byte)ct.Kind,
                Hard: a.S9HardRoute,
                Origin: RVec.From(ct.Player.Origin),
                Velocity: RVec.From(ct.Player.Velocity),
                View: RVec.From(ct.Player.ViewAngles),
                Anchor: RVec.From(ct.Anchor),
                LateralAxis: RVec.From(ct.LateralAxis),
                LateralSign: ct.LateralSign,
                OccludedOffset: RVec.From(ct.OccludedOffset),
                Speed: ct.Speed,
                Revealed: ct.Revealed,
                Team: (int)ct.Player.Team,
                Loadout: CaptureWeaponState(ct.Player, permit: false, permitFlipStep: -1));
        }

        RCtf? ctfSnap = null;
        if (IsCaptureStage && a.CtfHomeFlag is not null && a.CtfEnemyFlag is not null)
        {
            ctfSnap = new RCtf(
                Team: a.CtfTeam,
                EnemyTeam: a.CtfEnemyTeam,
                StartKind: (byte)a.CtfStart,
                HomeFlag: RVec.From(a.CtfHomeFlag.HomeOrigin),
                EnemyFlag: RVec.From(a.CtfEnemyFlag.HomeOrigin),
                HomeNav: RVec.From(a.CtfHomeNavPos),
                EnemyNav: RVec.From(a.CtfEnemyNavPos),
                Carrying: a.CtfIsCarrying,
                PickupAwarded: a.CtfPickupBonusAwarded,
                TeamCaps: a.CtfStartTeamCaps,
                PlayerCaps: a.CtfStartPlayerCaps,
                Defender: _combatTargets.Count > 0,
                LiveRole: ReadTrainingCvar("bot_neural_ctf_live_role", 0f) != 0f);
        }

        RHold? holdSnap = null;
        if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
        {
            holdSnap = new RHold(
                StartKind: (byte)a.S12Start,
                Phase: (byte)a.Phase,
                Tier: a.S12Tier,
                Stop: RVec.From(a.StopTarget),
                Release: RVec.From(a.ReleaseTarget),
                ApproachUrgency: a.ApproachUrgency,
                DwellSeconds: a.DwellDuration,
                CalmSpeed: a.DwellCalmSpeedLimit,
                GraceSeconds: a.DwellGraceRemaining,
                InitialLift: a.S12InitialLiftZ,
                DisplacementStep: a.DisplacementStep,
                DisplacementBearing: float.IsFinite(a.DisplacementBearing) ? a.DisplacementBearing : 0f);
        }

        return new ReplayScenario(
            Version: ReplayScenario.CurrentVersion,
            Map: map.Name,
            GeometryHash: map.Field.GeometryHash.ToString("x16", CultureInfo.InvariantCulture),
            BspSha256: map.BspSha256,
            ConfigSha256: _activeConfigSha256,
            Stage: (int)_cfg.Stage,
            ScenarioSeed: _activeScenarioSeed,
            BotSeed: _activeBotSeed,
            SpawnSeed: _activeSpawnSeed,
            MaxSteps: _cfg.MaxSteps,
            TicksPerStep: _cfg.TicksPerStep,
            TickSeconds: TickSeconds,
            RouteKind: _activeRouteKind,
            CourseSpawn: RVec.From(_course.Spawn),
            CourseTarget: RVec.From(_course.Target),
            Spawn: RVec.From(a.Spawn),
            Origin: RVec.From(a.Player.Origin),
            Velocity: RVec.From(a.Player.Velocity),
            View: RVec.From(a.Player.ViewAngles),
            OnGround: a.Player.OnGround,
            Ducked: a.Player.IsDucked,
            Legs: legs,
            Weapon: weapon,
            Tactics: tactics,
            Combat: combat,
            Ctf: ctfSnap,
            Hold: holdSnap,
            OpeningObsSha256: openingObsSha256);
    }

    /// <summary>
    /// Deterministically reconstruct an exact <see cref="ReplayScenario"/> into a fresh world and verify
    /// opening state + 576-float observation SHA-256 before returning. Used by both training failure replay
    /// (with full held-out admission guards) and read-only paired benchmark manifests (<paramref name="allowEvalManifest"/>).
    /// </summary>
    public bool ResetToScenario(
        ReplayScenario scenario,
        Span<float> observations,
        bool allowEvalManifest,
        out string? failureReason)
    {
        ValidateStageAgentCount(_cfg.Stage, _cfg.Agents);
        if (_cfg.Agents != 1)
        {
            failureReason = "scenario reconstruction requires Agents == 1";
            return false;
        }
        if (string.IsNullOrWhiteSpace(_cfg.DataRoot))
        {
            failureReason = "scenario reconstruction requires a valid DataRoot";
            return false;
        }

        EnsureRealMapSourceForReplay();

        if (!allowEvalManifest)
        {
            if (!FailureReplayGuard.ValidateScenarioAdmission(
                scenario, _cfg.Stage, _mapSource,
                IsTrainingCurriculumActive, _evalPolicy is not null, _cfg.BenchMode, _cfg.AllowHeldOutForEvalOnly, _cfg.Agents,
                out failureReason))
            {
                return false;
            }
        }
        else
        {
            if (!FailureReplayJson.ValidateScenarioSchema(scenario, out failureReason))
                return false;
            if (scenario.Stage != (int)_cfg.Stage)
            {
                failureReason = $"manifest scenario stage {scenario.Stage} != configured {(int)_cfg.Stage}";
                return false;
            }
            if (!_cfg.BenchMode)
            {
                failureReason = "read-only eval manifest reconstruction is only allowed in BenchMode";
                return false;
            }
        }

        _episodeIndex++;
        ClearCycleStats();
        if (_cfg.BenchMode)
            _benchStepRng = new Random(unchecked(_cfg.Seed * 31337 + _episodeIndex * 7919 + 0x57E9));
        return TryReconstructScenarioInternal(scenario, observations, allowEvalManifest,
            ticketId: $"replay-{_episodeIndex}",
            sourceKind: (byte)ReplaySource.PrioritizedFailure,
            requestedSubtype: scenario.RouteKind,
            parentKey: null,
            perturbation: null,
            out failureReason);
    }

    private static bool IsPerturbationOpeningObsBootstrap(
        ReplayScenario scenario,
        bool allowEvalManifest,
        string? parentKey,
        string? perturbation)
    {
        return !allowEvalManifest
            && string.IsNullOrEmpty(scenario.OpeningObsSha256)
            && perturbation is "yaw-8" or "yaw+8"
            && FailureReplayJson.IsLowerHex(parentKey, 64);
    }

    private bool TryReconstructScenarioInternal(
        ReplayScenario scenario,
        Span<float> observations,
        bool allowEvalManifest,
        string ticketId,
        byte sourceKind,
        byte requestedSubtype,
        string? parentKey,
        string? perturbation,
        out string? mismatchReason)
    {
        mismatchReason = null;

        // R6: Strict runtime config/step/checksum integrity checks BEFORE mutating world state.
        if (scenario.MaxSteps != _cfg.MaxSteps)
        {
            mismatchReason = $"maxSteps mismatch (saved={scenario.MaxSteps}, live={_cfg.MaxSteps})";
            return false;
        }
        if (scenario.TicksPerStep != _cfg.TicksPerStep)
        {
            mismatchReason = $"ticksPerStep mismatch (saved={scenario.TicksPerStep}, live={_cfg.TicksPerStep})";
            return false;
        }
        bool allowPerturbationBootstrap = IsPerturbationOpeningObsBootstrap(
            scenario, allowEvalManifest, parentKey, perturbation);
        if (!allowPerturbationBootstrap
            && (string.IsNullOrEmpty(scenario.OpeningObsSha256) || !FailureReplayJson.IsLowerHex(scenario.OpeningObsSha256, 64)))
        {
            mismatchReason = "openingObsSha256 is null, empty, or invalid (must be 64 lowercase hex chars)";
            return false;
        }

        // Re-validate map name & BSP digest immediately before Prepare (R4.2).
        if (!allowEvalManifest)
        {
            if (!FailureReplayGuard.ValidateMapAdmission(
                scenario.Map, scenario.BspSha256, _cfg.Stage, _mapSource,
                IsTrainingCurriculumActive, _evalPolicy is not null, _cfg.BenchMode, _cfg.AllowHeldOutForEvalOnly, _cfg.Agents,
                out mismatchReason))
            {
                return false;
            }
        }

        MapCourseSource.PreparedMap? map = _mapSource!.Prepare(scenario.Map);
        if (map is null)
        {
            mismatchReason = $"Prepare('{scenario.Map}') returned null";
            return false;
        }

        string mountedGeomHex = map.Field.GeometryHash.ToString("x16", CultureInfo.InvariantCulture);
        if (!string.Equals(mountedGeomHex, scenario.GeometryHash, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = $"geometryHash mismatch (saved={scenario.GeometryHash}, live={mountedGeomHex})";
            return false;
        }
        if (!string.Equals(map.BspSha256, scenario.BspSha256, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = $"bspSha256 mismatch (saved={scenario.BspSha256}, live={map.BspSha256})";
            return false;
        }

        // Validate entity ordinals on legs if bound (>= 0).
        for (int i = 0; i < scenario.Legs.Length; i++)
        {
            RLeg leg = scenario.Legs[i];
            if (leg.EntityOrdinal >= 0
                && !MapCourseSource.ValidateMapEntityOrdinal(map, leg.EntityOrdinal, null, leg.Goal.ToVector3(), 64f))
            {
                mismatchReason = $"leg[{i}] entityOrdinal={leg.EntityOrdinal} failed class/position validation";
                return false;
            }
        }

        string gameType = IsCaptureStage ? "ctf" : "dm";
        BootFreshRealMapWorld(
            map,
            scenario.CourseSpawn.ToVector3(),
            scenario.CourseTarget.ToVector3(),
            prebuiltDist: null,
            gameType: gameType,
            botSeed: scenario.BotSeed,
            spawnSeed: scenario.SpawnSeed);

        // R6: Recompute live ConfigSha256 from active runtime config (NEVER copy scenario.ConfigSha256 blindly!).
        string liveConfigSha = ComputeActiveConfigSha256();
        _activeConfigSha256 = liveConfigSha;
        if (!string.Equals(liveConfigSha, scenario.ConfigSha256, StringComparison.OrdinalIgnoreCase))
        {
            mismatchReason = $"configSha256 mismatch (saved={scenario.ConfigSha256}, live={liveConfigSha})";
            return false;
        }
        if (!string.Equals(FailureReplayJson.FloatBitsHex(TickSeconds), FailureReplayJson.FloatBitsHex(scenario.TickSeconds), StringComparison.Ordinal))
        {
            mismatchReason = $"tickSeconds mismatch (saved={scenario.TickSeconds:R}, live={TickSeconds:R})";
            return false;
        }

        if (_cfg.Stage is CourseGenerator.Stage.CombatTraversal or CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera)
            AttachCombatTelemetry();

        if (IsCaptureStage)
        {
            string? ctfErr = null;
            if (_world.GameType is not Ctf ctf || !ValidateCtfMapReachability(ctf, map, out ctfErr))
            {
                mismatchReason = $"CTF reachability validation failed on '{map.Name}': {ctfErr}";
                return false;
            }
            _distance = _ctfBlueField!;
            _course = new CourseGenerator.Course
            {
                World = map.World,
                Spawn = scenario.CourseSpawn.ToVector3(),
                Target = scenario.CourseTarget.ToVector3(),
            };
        }

        // Connect learner (no random route draws!).
        _agents.Clear();
        Player p = _world.Clients.ClientConnect(isBot: true, netName: "nb0").Player;
        BotBrain brain = _world.Bots.BrainOf(p)
            ?? throw new InvalidOperationException("bot connected without a brain");

        var a = new Agent
        {
            Index = 0,
            Brain = brain,
            Player = p,
        };
        _agents.Add(a);

        // Configure objective intent wiring.
        if (IsObjectiveStage(_cfg.Stage))
        {
            bool ctfLiveRole = scenario.Ctf?.LiveRole
                ?? (IsCaptureStage && ReadTrainingCvar("bot_neural_ctf_live_role", 0f) != 0f);
            if (!ctfLiveRole)
                brain.ScenarioDestinationProvider = baseIntent => BuildWave7ScenarioIntent(a, baseIntent);
        }
        else
        {
            brain.IntentOverride = _ => BuildIntent(a);
        }

        // Pre-install learner loadout & team so warm-up ticks run cleanly.
        InstallWeaponState(p, scenario.Weapon, _world.Time);
        WireLearnerShotHook(p);
        if (scenario.Ctf is RCtf ctfPre)
            p.Team = ctfPre.Team;

        // Reconstruct route fields from current prepared map (R4.1 step 5).
        if (!InstallReconstructedObjectiveState(a, scenario, out mismatchReason))
            return false;

        // Warm-up 2 ticks with neutral idle input so BotPopulation.SyncNeuralLocomotors attaches locomotors
        // without evaluating any neural policy or mutating duck/weapon state.
        a.Brain.NeuralSuspended = true;
        float tickSec = TickSeconds;
        for (int t = 0; t < 2; t++) _world.Frame(tickSec);

        if (a.Player.IsFreed)
        {
            mismatchReason = "learner disconnected during reconstruction warm-up";
            return false;
        }
        a.Loco = a.Brain.Locomotor
            ?? throw new InvalidOperationException("bot population did not attach a locomotor");
        a.Loco.SetObservationSize(_obsSize);
        a.Loco.UseExternalAction = _evalPolicy is null;
        a.Loco.DeferObservationBuild = _evalPolicy is null;

        // Re-install exact learner weapon state after warm-up ticks (so AttackReadyIn is exact relative to _world.Time).
        InstallWeaponState(a.Player, scenario.Weapon, _world.Time);

        // Install exact learner placement, view, velocity, duck/ground state ONCE.
        InstallExactPlayerPose(a.Player, scenario.Origin.ToVector3(), scenario.Velocity.ToVector3(),
            scenario.View.ToVector3(), scenario.OnGround, scenario.Ducked);

        // Re-arm Stage 10 flag carry if scenario started carrying.
        if (IsCaptureStage && scenario.Ctf is RCtf ctfCfg)
        {
            if (_world.GameType is Ctf ctf)
            {
                ResetCtfFlagsClean(ctf);
                a.Player.Team = ctfCfg.Team;
                a.CtfStartTeamCaps = ctf.GetTeamCaps(ctfCfg.Team);
                a.CtfStartPlayerCaps = ReadPlayerCtfCaps(a.Player);
                if (ctfCfg.Carrying && a.CtfEnemyFlag is not null)
                {
                    if (ctf.Pickup(a.Player, a.CtfEnemyFlag)
                        && ReferenceEquals(ctf.CarriedBy(a.Player), a.CtfEnemyFlag))
                    {
                        a.CtfIsCarrying = true;
                        a.CtfPickedUp = true;
                        a.CtfPickupBonusAwarded = ctfCfg.PickupAwarded;
                    }
                    else
                    {
                        mismatchReason = "failed to arm saved CTF flag carry state";
                        return false;
                    }
                }
            }
        }

        // Reset brain/locomotor and restore exact final view & velocity once.
        a.Brain.Aim.ViewAngles = a.Player.ViewAngles;
        a.Brain.ResetForNewEpisode(_world.Time);
        a.Loco.ExcludeProStrafe = _cfg.Stage == CourseGenerator.Stage.ArrivalHold;
        a.Loco.Reset(a.Player, _world.Time);
        a.Loco.SnapGoal(a.Target);

        // Restore exact final velocity & view once after reset hooks.
        a.Player.Velocity = scenario.Velocity.ToVector3();
        a.Player.Angles = scenario.View.ToVector3();
        a.Player.ViewAngles = scenario.View.ToVector3();
        a.Brain.Aim.ViewAngles = scenario.View.ToVector3();

        a.EpisodeStartTime = _world.Time;
        a.RouteStartTime = _world.Time;
        a.DetourActive = false;
        a.DetourPoint = Vector3.Zero;
        a.LegChangeCountdown = 0;
        a.StagnantDetour.Reset(a.Player.Origin, a.Distance.DistanceAt(a.Player.Origin),
            a.Player.LastTeleportTime, a.Player.JumpPadCount);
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
        a.SafetyVerifierPenalty = 0f;
        a.LastSafetyVerification = SafetyVerificationResult.Skipped;
        a.LastTrainSupFlags = 0;
        a.LastTrainSupMove = 0;
        a.LastTrainSupSafeMask = 0u;
        a.ClosestTargetDist = (a.Player.Origin - a.Target).Length();
        a.EpisodeDwellTakeoffs = 0;
        a.EpisodeDwellCommandedJumps = 0;
        a.EpisodeDwellContactLosses = 0;
        ResetAgentTickTelemetryBaseline(a);
        if (_cfg.Stage == CourseGenerator.Stage.ArrivalHold)
            InitializeS12InwardHighWater(a);

        // Reconstruct combat target / defender dummy if present in scenario.
        if (scenario.Combat is RCombat combatCfg)
            InstallReconstructedCombatTarget(a, combatCfg);

        // Build opening decision & observation.
        if (IsObjectiveStage(_cfg.Stage))
            PrepareWave7Decision(a);
        RunLocomotor(a);
        a.Loco.LastObservation.CopyTo(observations.Slice(0, _obsSize));

        // Step 7: STRICT verification BEFORE returning opening observation to learner!
        string liveObsSha = FailureReplayJson.ComputeOpeningObsSha256(observations.Slice(0, _obsSize));
        _activeScenarioSeed = scenario.ScenarioSeed;
        _activeBotSeed = scenario.BotSeed;
        _activeSpawnSeed = scenario.SpawnSeed;
        _activeRouteKind = scenario.RouteKind;

        if (!VerifyReconstructedState(a, scenario, liveObsSha, allowPerturbationBootstrap, out mismatchReason))
            return false;

        ReplayScenario recordedScenario = allowPerturbationBootstrap
            ? scenario with { OpeningObsSha256 = liveObsSha }
            : scenario;
        string key = FailureReplayJson.ComputeScenarioKey(recordedScenario);
        a.LastCapturedScenario = recordedScenario;
        a.LastScenarioKey = key;
        a.LastOpeningObsSha256 = liveObsSha;
        AssignEpisodeOccurrenceKey(a);
        a.ReplayTicketId = ticketId;
        a.ReplayParentKey = parentKey;
        a.ReplayPerturbation = perturbation;
        a.ReplayPerturbationBootstrap = allowPerturbationBootstrap;
        a.ReplaySourceKind = sourceKind;
        a.ReplayRequestedSubtype = requestedSubtype;
        a.ReplayRealizedSubtype = scenario.RouteKind;
        a.ReplayMaxProgress = 0f;
        return true;
    }

    private bool InstallReconstructedObjectiveState(Agent a, ReplayScenario s, out string? error)
    {
        error = null;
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

        a.Spawn = s.Spawn.ToVector3();
        a.WeaponPermit = s.Weapon.Permit;
        a.PermitFlipStep = s.Weapon.PermitFlipStep;
        a.Urgency = s.Tactics.Urgency;
        a.AimConstraint = s.Tactics.AimRequired;
        a.AimTarget = s.Tactics.AimAngles.ToVector3();
        a.AimWeight = s.Tactics.AimWeight;
        a.GoalVelocity = s.Tactics.GoalVelocity.ToVector3();
        a.DangerStartStep = s.Tactics.DangerStart;
        a.DangerDuration = s.Tactics.DangerDuration;
        a.DangerDir = s.Tactics.DangerDir.ToVector3();
        a.DangerUrgency = s.Tactics.DangerUrgency;
        a.StopAtGoal = false;
        a.ArrivalMode = ArrivalSemantic.PassThrough;
        a.DisplacementBearing = float.NaN;

        switch (_cfg.Stage)
        {
            case CourseGenerator.Stage.RealMaps:
            {
                a.S6RouteKind = s.RouteKind switch
                {
                    (byte)ReplayHardSubtype.S6LongRoute => S6RouteMixKind.LongRoute,
                    (byte)ReplayHardSubtype.S6HazardOrMultiLevel => S6RouteMixKind.HazardOrMultiLevel,
                    _ => S6RouteMixKind.Ordinary,
                };
                Vector3 goal = s.Legs[0].Goal.ToVector3();
                a.Target = goal;
                a.Distance = _mapSource!.GetOrBuildCachedDistanceField(_field, goal);
                a.NextDistance = null;
                a.ArrivalMode = (ArrivalSemantic)s.Legs[0].Arrival;
                break;
            }

            case CourseGenerator.Stage.CombatTraversal:
            {
                Vector3 goal = s.Legs[0].Goal.ToVector3();
                a.Target = goal;
                a.Distance = _mapSource!.GetOrBuildCachedDistanceField(_field, goal);
                a.NextDistance = null;
                if (s.Combat is RCombat cb)
                {
                    a.CombatKind = (CombatScenarioKind)cb.Kind;
                    a.S9HardRoute = cb.Hard;
                }
                break;
            }

            case CourseGenerator.Stage.RealCtf or CourseGenerator.Stage.FastCaptureAndCamera:
            {
                if (_world.GameType is not Ctf ctf || s.Ctf is not RCtf ctfCfg)
                {
                    error = "missing Ctf gametype or RCtf snapshot";
                    return false;
                }
                FlagState? redFlag = ctf.FlagOf(Teams.Red);
                FlagState? blueFlag = ctf.FlagOf(Teams.Blue);
                if (redFlag is null || blueFlag is null)
                {
                    error = "missing red/blue CTF flag";
                    return false;
                }
                a.CtfTeam = ctfCfg.Team;
                a.CtfEnemyTeam = ctfCfg.EnemyTeam;
                a.CtfStart = (CtfStartKind)ctfCfg.StartKind;
                a.CtfHomeFlag = ctfCfg.Team == Teams.Red ? redFlag : blueFlag;
                a.CtfEnemyFlag = ctfCfg.EnemyTeam == Teams.Red ? redFlag : blueFlag;
                a.CtfHomeNavPos = ctfCfg.HomeNav.ToVector3();
                a.CtfEnemyNavPos = ctfCfg.EnemyNav.ToVector3();
                a.CtfHomeField = _mapSource!.GetOrBuildCachedDistanceField(_field, a.CtfHomeNavPos);
                a.CtfEnemyField = _mapSource.GetOrBuildCachedDistanceField(_field, a.CtfEnemyNavPos);
                a.CtfStartCarrying = ctfCfg.Carrying;
                a.CtfIsCarrying = ctfCfg.Carrying;
                a.CtfPickedUp = ctfCfg.Carrying;
                a.CtfPickupBonusAwarded = ctfCfg.PickupAwarded;
                a.Target = ctfCfg.Carrying ? a.CtfHomeFlag.HomeOrigin : a.CtfEnemyFlag.HomeOrigin;
                a.Distance = ctfCfg.Carrying ? a.CtfHomeField : a.CtfEnemyField;
                a.NextDistance = ctfCfg.Carrying ? null : a.CtfHomeField;
                break;
            }

            case CourseGenerator.Stage.WaypointCircuits:
            {
                var plan = new RoutePlan();
                for (int i = 0; i < s.Legs.Length; i++)
                {
                    RLeg rl = s.Legs[i];
                    Vector3 g = rl.Goal.ToVector3();
                    NavDistanceField df = _mapSource!.GetOrBuildCachedDistanceField(_field, g);
                    plan.AddLeg(new RouteLeg(g, (ArrivalSemantic)rl.Arrival, rl.DwellSeconds, rl.AcceptRadius, null, rl.RequirePickup), df);
                }
                a.Plan = plan;
                a.CircuitIsHardDraw = s.RouteKind == (byte)ReplayHardSubtype.S11HardCircuit;
                a.Target = plan.Current.GoalPos;
                a.Distance = plan.CurrentField!;
                a.NextDistance = plan.LookaheadNextField;
                break;
            }

            case CourseGenerator.Stage.ArrivalHold:
            {
                if (s.Hold is not RHold h)
                {
                    error = "missing RHold snapshot for Stage 12";
                    return false;
                }
                a.S12Start = (S12StartKind)h.StartKind;
                a.Phase = (HoldPhase)h.Phase;
                a.S12Tier = h.Tier;
                a.StopTarget = h.Stop.ToVector3();
                a.ReleaseTarget = h.Release.ToVector3();
                a.StopDistance = _mapSource!.GetOrBuildCachedDistanceField(_field, a.StopTarget);
                a.ReleaseDistance = _mapSource.GetOrBuildCachedDistanceField(_field, a.ReleaseTarget);
                a.ApproachUrgency = h.ApproachUrgency;
                a.DwellDuration = h.DwellSeconds;
                a.DwellCalmSpeedLimit = h.CalmSpeed;
                a.DwellGraceRemaining = h.GraceSeconds;
                a.S12InitialLiftZ = h.InitialLift;
                a.S12InitialVelocity = s.Velocity.ToVector3();
                a.DisplacementStep = h.DisplacementStep;
                a.DisplacementBearing = h.DisplacementBearing;
                a.DwellAccumulated = 0f;
                a.DwellH = 0f;
                a.DwellHPrev = 0f;
                a.S12InwardH = 0f;
                a.S12ReleaseH = 0f;
                a.S12ReleaseStartDist = 0f;
                a.DwellReachedTargetInStep = false;
                a.HadMeasuredDwellTickThisStep = false;
                a.DwellCompleted = a.Phase == HoldPhase.Release;
                a.DisplacementApplied = false;
                a.Target = a.Phase == HoldPhase.Release ? a.ReleaseTarget : a.StopTarget;
                a.Distance = a.Phase == HoldPhase.Release ? a.ReleaseDistance : a.StopDistance;
                a.NextDistance = null;
                a.StopAtGoal = a.Phase != HoldPhase.Release;
                a.ArrivalMode = a.Phase switch
                {
                    HoldPhase.Dwell => ArrivalSemantic.Hold,
                    HoldPhase.Release => ArrivalSemantic.PassThrough,
                    _ => ArrivalSemantic.Stop,
                };
                break;
            }

            default:
                error = $"unsupported replay reconstruction stage {_cfg.Stage}";
                return false;
        }

        return true;
    }

    private static void InstallWeaponState(Player p, in RWeapon w, float now)
    {
        p.OwnedWeaponSet.Clear();
        int regCount = Registry<Weapon>.Count;
        for (int i = 0; i < w.OwnedIds.Length; i++)
        {
            int id = w.OwnedIds[i];
            if ((uint)id < (uint)regCount)
                p.OwnedWeaponSet.Add(Weapons.ById(id));
        }

        for (int i = 0; i < FailureReplayJson.VersionedAmmoOrder.Length && i < w.Ammo.Length; i++)
            p.SetResource(FailureReplayJson.VersionedAmmoOrder[i], w.Ammo[i]);

        p.Health = w.Health;
        p.SetResource(ResourceType.Armor, w.Armor);

        int targetSwitchId = w.SwitchId >= 0 ? w.SwitchId : w.CurrentId;
        if ((uint)targetSwitchId < (uint)regCount)
            Inventory.SwitchWeapon(p, Weapons.ById(targetSwitchId));

        WeaponSlotState st = p.WeaponState(new WeaponSlot(0));
        st.CurrentWeaponId = w.CurrentId;
        st.SwitchWeaponId = w.SwitchId;
        st.SwitchingWeaponId = w.SwitchId;
        st.State = (WeaponFireState)w.SlotState;
        st.ClearAttackFinished();
        st.AttackFinished = w.AttackReadyIn > 0f ? now + w.AttackReadyIn : 0f;
        st.Reloading = w.Reloading;

        if ((uint)w.CurrentId < (uint)regCount)
        {
            Weapon curWep = Weapons.ById(w.CurrentId);
            if ((curWep.SpawnFlags & WeaponFlags.Reloadable) != 0 && curWep.ReloadingAmmo() != 0f)
            {
                curWep.SeedClipIfFresh(st, curWep.RegistryId);
                st.ClipLoad = Weapon.GetWeaponLoad(st, curWep.RegistryId);
                st.ClipSize = (int)curWep.ReloadingAmmo();
            }
            else
            {
                st.ClipLoad = st.ClipSize = 0;
            }
        }

        switch ((ReplayWeaponThinkKind)w.ThinkKind)
        {
            case ReplayWeaponThinkKind.BecomeReady:
                st.WeaponNextThink = now + MathF.Max(0f, w.NextThinkIn);
                st.WeaponThink = static (pl, sl) => pl.WeaponState(sl).State = WeaponFireState.Ready;
                break;
            case ReplayWeaponThinkKind.BecomeClear:
                st.WeaponNextThink = now + MathF.Max(0f, w.NextThinkIn);
                st.WeaponThink = static (pl, sl) => pl.WeaponState(sl).State = WeaponFireState.Clear;
                break;
            case ReplayWeaponThinkKind.FinishInUse:
                st.WeaponNextThink = now + MathF.Max(0f, w.NextThinkIn);
                st.WeaponThink = static (pl, sl) =>
                {
                    WeaponSlotState s2 = pl.WeaponState(sl);
                    if (s2.State == WeaponFireState.InUse)
                        s2.State = WeaponFireState.Ready;
                };
                break;
            case ReplayWeaponThinkKind.FinishReload:
                st.WeaponNextThink = now + MathF.Max(0f, w.NextThinkIn);
                st.WeaponThink = static (pl, sl) =>
                {
                    Weapon? wpn = Inventory.CurrentWeapon(pl);
                    wpn?.WReloadedAndReady(pl, sl);
                };
                break;
            default:
                st.WeaponNextThink = 0f;
                st.WeaponThink = null;
                break;
        }

        p.ActiveWeaponId = targetSwitchId;
        p.SwitchWeaponId = w.SwitchId;
    }

    private void InstallExactPlayerPose(Player p, Vector3 origin, Vector3 velocity, Vector3 view, bool onGround, bool ducked)
    {
        p.Origin = origin;
        p.OldOrigin = origin;
        p.Velocity = velocity;
        p.AVelocity = Vector3.Zero;
        p.Angles = view;
        p.ViewAngles = view;
        p.JumpPadCount = 0;
        p.AntilagNeedsClear = true;

        if (ducked)
        {
            p.IsDucked = true;
            p.Mins = new Vector3(-16f, -16f, -24f);
            p.Maxs = new Vector3(16f, 16f, 25f);
        }
        else
        {
            p.IsDucked = false;
            p.Mins = SpawnSystem.PlayerMins;
            p.Maxs = SpawnSystem.PlayerMaxs;
        }

        if (onGround)
        {
            TraceResult tr = Api.Trace.Trace(
                origin + new Vector3(0f, 0f, 2f), p.Mins, p.Maxs,
                origin - new Vector3(0f, 0f, 16f), MoveFilter.NoMonsters, p);
            p.Flags |= EntFlags.OnGround;
            p.GroundEntity = tr.Fraction < 1f ? tr.Ent : null;
            p.GroundNormal = tr.Fraction < 1f && tr.PlaneNormal.Z > 0.7f ? tr.PlaneNormal : Vector3.UnitZ;
        }
        else
        {
            p.Flags &= ~EntFlags.OnGround;
            p.GroundEntity = null;
            p.GroundNormal = Vector3.Zero;
        }

        _world.ServerServices.ServerEntities.LinkPlayer(p);
    }

    private void InstallReconstructedCombatTarget(Agent learner, in RCombat cb)
    {
        _combatTargets.Clear();
        Player dummy = _world.Clients.ClientConnect(isBot: true, netName: "nb_target0").Player;
        BotBrain dummyBrain = _world.Bots.BrainOf(dummy)
            ?? throw new InvalidOperationException("combat target bot connected without a brain");

        var ct = new CombatTarget
        {
            Player = dummy,
            Brain = dummyBrain,
            AssignedLearner = learner,
            Kind = (CombatScenarioKind)cb.Kind,
            Anchor = cb.Anchor.ToVector3(),
            LateralAxis = cb.LateralAxis.ToVector3(),
            LateralSign = cb.LateralSign,
            OccludedOffset = cb.OccludedOffset.ToVector3(),
            Speed = cb.Speed,
            Revealed = cb.Revealed,
            PhaseStartTime = _world.Time,
            LastFireTime = _world.Time,
        };
        dummyBrain.CustomController = (bot, dt, now) => DriveCombatTarget(ct, bot, dt, now);
        dummyBrain.Locomotor = null;
        _combatTargets.Add(ct);

        dummy.Team = cb.Team;
        dummy.MaxHealth = 500f;
        dummy.DeadState = DeadFlag.No;
        dummy.ViewOfs = new Vector3(0f, 0f, 24f);
        InstallWeaponState(dummy, cb.Loadout, _world.Time);
        InstallExactPlayerPose(dummy, cb.Origin.ToVector3(), cb.Velocity.ToVector3(), cb.View.ToVector3(),
            onGround: true, ducked: false);
        dummy.Flags &= ~EntFlags.NoTarget;
        if (!cb.Revealed)
            dummy.Flags |= EntFlags.NoTarget;
        dummyBrain.Aim.ViewAngles = cb.View.ToVector3();
    }

    private bool VerifyReconstructedState(
        Agent a,
        ReplayScenario expected,
        string liveObsSha,
        bool allowPerturbationBootstrap,
        out string? reason)
    {
        reason = null;
        if ((a.Player.Origin - expected.Origin.ToVector3()).LengthSquared() > 1e-2f)
        {
            reason = $"origin mismatch (expected={expected.Origin}, live={a.Player.Origin})";
            return false;
        }
        if ((a.Player.Velocity - expected.Velocity.ToVector3()).LengthSquared() > 1e-2f)
        {
            reason = $"velocity mismatch (expected={expected.Velocity}, live={a.Player.Velocity})";
            return false;
        }
        if ((a.Player.ViewAngles - expected.View.ToVector3()).LengthSquared() > 1e-2f)
        {
            reason = $"view mismatch (expected={expected.View}, live={a.Player.ViewAngles})";
            return false;
        }
        if (a.Player.WeaponState(new WeaponSlot(0)).CurrentWeaponId != expected.Weapon.CurrentId)
        {
            reason = $"weapon currentId mismatch (expected={expected.Weapon.CurrentId}, live={a.Player.WeaponState(new WeaponSlot(0)).CurrentWeaponId})";
            return false;
        }
        if (expected.Combat is RCombat cb)
        {
            if (_combatTargets.Count == 0
                || (_combatTargets[0].Player.Origin - cb.Origin.ToVector3()).LengthSquared() > 1e-2f)
            {
                reason = "combat target origin mismatch";
                return false;
            }
        }
        if (expected.MaxSteps != _cfg.MaxSteps)
        {
            reason = $"maxSteps mismatch (expected={expected.MaxSteps}, live={_cfg.MaxSteps})";
            return false;
        }
        if (!string.Equals(_activeConfigSha256, expected.ConfigSha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"configSha256 mismatch (expected={expected.ConfigSha256}, live={_activeConfigSha256})";
            return false;
        }
        if (allowPerturbationBootstrap && string.IsNullOrEmpty(expected.OpeningObsSha256))
        {
            if (!FailureReplayJson.IsLowerHex(liveObsSha, 64))
            {
                reason = "computed openingObsSha256 is invalid";
                return false;
            }
            return true;
        }
        if (string.IsNullOrEmpty(expected.OpeningObsSha256))
        {
            reason = "openingObsSha256 is null or empty";
            return false;
        }
        if (!string.Equals(liveObsSha, expected.OpeningObsSha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"openingObsSha256 mismatch (expected={expected.OpeningObsSha256[..Math.Min(12, expected.OpeningObsSha256.Length)]}, live={liveObsSha[..Math.Min(12, liveObsSha.Length)]})";
            return false;
        }
        return true;
    }
}
