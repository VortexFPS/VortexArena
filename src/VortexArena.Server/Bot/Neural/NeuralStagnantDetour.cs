using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Shared live + training hull-safe same-layer stagnant escape detour, blocked-edge backtrack, and Wave 11 R2
/// breadcrumb/loop/unreachable-span recovery (Wave 9 + Wave 10 F2 + Wave 11 R2).
///
/// <para>Operates without ever mutating recurrent GRU hidden state, active objective <c>Target</c>,
/// <c>Distance</c>, <c>PrevPotential</c>, <c>BestPotential</c>, or circuit checkpoint cursor:</para>
/// <list type="bullet">
///   <item><b>Unreachable-span rescue:</b> when the current span is unreachable in <c>route</c> for
///     <see cref="UnreachableRecoveryThreshold"/> decisions, selects a nearby hull-safe, floor-validated,
///     hurt-free span with a finite onward route before resuming route following.</item>
///   <item><b>Tier 1 (tight-corner unstick, &gt;= <see cref="StagnantThreshold"/> decisions):</b> when a bot
///     remains within <see cref="StagnantRadius"/> without 24-qu geodesic progress, selects a hull-checked
///     (&gt;= 0.999f), floor-checked, <c>OverlapsHurtBox</c>-checked, finite-route escape waypoint avoiding
///     currently banned directed edges.</item>
///   <item><b>Tier 2 (blocked-edge backtrack, span-loop &amp; breadcrumb recovery, &gt;= <see cref="NoProgressBacktrackThreshold"/> decisions):</b>
///     tracks the last <see cref="BreadcrumbCapacity"/> (8) distinct safe grounded navigation spans including floor Z.
///     After 128 decisions without 24-qu genuine route improvement, detects repeated span loops independently of
///     the 224-qu confinement check. After <see cref="FailedLocalEscapesBeforeBreadcrumb"/> (2) failed local escapes,
///     backtracks to the latest hull-reachable breadcrumb that has an alternative onward route, and bans failed
///     directed edges for <see cref="DirectedEdgeBanDuration"/> (256) decisions.</item>
/// </list>
/// </summary>
public sealed class NeuralStagnantDetour
{
    /// <summary>Consecutive tight-radius stagnant decisions (~4.25 s at 16 Hz) before triggering a corner unstick.</summary>
    public const int StagnantThreshold = 68;

    /// <summary>Consecutive no-best-distance-progress decisions (~8.0 s at 16 Hz) before triggering blocked-edge backtrack recovery.</summary>
    public const int NoProgressBacktrackThreshold = 128;

    /// <summary>Consecutive decisions stranded on an unreachable span (~1.0 s at 16 Hz) before rescuing to a nearby reachable safe span.</summary>
    public const int UnreachableRecoveryThreshold = 16;

    /// <summary>Net displacement radius (qu) considered tight-radius stagnant when best distance has not improved.</summary>
    public const float StagnantRadius = 32f;

    /// <summary>
    /// Local loop confinement radius (qu) and minimum confined decisions required for confined Tier-2 backtrack.
    /// Wide repeated span loops also trigger Tier-2 independently of this 224-qu confinement check (Wave 11 R2).
    /// </summary>
    public const float LoopConfinementRadius = 224f;
    public const int LoopConfinementThreshold = 64;

    /// <summary>Minimum repeated distinct-span visits in the current no-progress window to flag a wide span loop.</summary>
    public const int SpanLoopRevisitThreshold = 2;

    /// <summary>Minimum intervening distinct spans before revisiting a span counts as a loop revisit (A-&gt;B-&gt;A).</summary>
    private const int SpanLoopMinCycleSteps = 1;

    /// <summary>Minimum geodesic best-distance improvement (qu) that resets stagnation, loop, and no-progress counters.</summary>
    public const float ProgressEpsilon = 24f;

    /// <summary>Wave 16 F2: net route progress (qu) required to clear loop escalation and forced-successor recovery.</summary>
    public const float EscalationProgressThreshold = 96f;

    /// <summary>Wave 16 F2: repeated loop detections without 96u net progress before forcing a genuinely distinct verified successor.</summary>
    public const int LoopDetectionsBeforeForcedSuccessor = 2;

    /// <summary>Wave 16 F2: additional stalled decisions without 96u net progress after forced successor before safe breadcrumb backtrack.</summary>
    public const int StalledDecisionsBeforeBreadcrumbBacktrack = 32;

    /// <summary>Maximum decisions a Tier-1 corner escape or unreachable rescue detour remains active (~1.75 s at 16 Hz).</summary>
    public const int DetourMaxSteps = 28;

    /// <summary>Maximum decisions a Tier-2 blocked-edge or breadcrumb backtrack detour remains active (~2.75 s at 16 Hz).</summary>
    public const int BacktrackDetourMaxSteps = 44;

    /// <summary>Cooldown decisions after a detour completes before another may trigger.</summary>
    public const int DetourCooldownSteps = 16;

    /// <summary>Fixed capacity of the zero-allocation distinct safe grounded navigation span breadcrumb trail.</summary>
    public const int BreadcrumbCapacity = 8;

    /// <summary>Fixed capacity of the zero-allocation span-visit history ring used for wide span-loop detection.</summary>
    public const int SpanHistoryCapacity = 64;

    /// <summary>Number of failed local escapes before backtracking to the latest reachable breadcrumb with an alternative onward route.</summary>
    public const int FailedLocalEscapesBeforeBreadcrumb = 2;

    /// <summary>Duration (in decisions) for which a failed directed edge is rejected (Wave 11 R2).</summary>
    public const int DirectedEdgeBanDuration = 256;

    /// <summary>Fixed capacity of the zero-allocation banned directed-edge ring buffer.</summary>
    public const int BlockedRingCapacity = 16;

    /// <summary>Single-decision displacement (qu) treated as a warp/pad/teleport transit that clears active detours.</summary>
    public const float TransitDisplacementThreshold = 128f;

    /// <summary>Maximum horizontal spacing (qu) between dense floor/hazard probes along a candidate detour path.</summary>
    public const float FloorSampleSpacing = 32f;

    /// <summary>Minimum unobstructed hull sweep fraction required to accept a candidate escape detour.</summary>
    public const float HullSweepMinFraction = 0.999f;

    private struct SpanVisit
    {
        public int CellX;
        public int CellY;
        public short FloorZ;
        public int Decision;
    }

    private struct BreadcrumbEntry
    {
        public int CellX;
        public int CellY;
        public short FloorZ;
        public Vector3 Position;
        public float RouteDist;
        public int LastVisitDecision;
    }

    private struct BlockedEntry
    {
        public Vector3 Origin;
        public Vector3 TargetPoint;
        public Vector3 Heading;
        public int FromSpanIdx;
        public int ToSpanIdx;
        public bool HasSpanIndices;
        public int FromCellX;
        public int FromCellY;
        public short FromFloorZ;
        public bool HasFromSpan;
        public int CellX;
        public int CellY;
        public short ToFloorZ;
        public bool HasCell;
        public int ExpiresAtDecision;
        public bool EnforceOnResume;
    }

    // Bearing offsets (radians) ordered to break out of corners sideways/backwards before trying straight ahead.
    // Exposed as ReadOnlySpan<float> over RVA static data so even the very first detour call allocates 0 bytes.
    private static ReadOnlySpan<float> EscapeBearings =>
    [
        MathF.PI * 0.5f, -MathF.PI * 0.5f,
        MathF.PI * 0.75f, -MathF.PI * 0.75f,
        MathF.PI * 0.333f, -MathF.PI * 0.333f,
        MathF.PI,
        MathF.PI * 0.85f, -MathF.PI * 0.85f,
        MathF.PI * 0.2f, -MathF.PI * 0.2f,
        0f,
    ];

    private static ReadOnlySpan<float> EscapeDistances => [160f, 112f, 224f, 80f, 64f];

    // Backtrack bearings prioritize backing cleanly out of dead-end alcoves/loops before considering forward headings.
    private static ReadOnlySpan<float> BacktrackBearings =>
    [
        MathF.PI,
        MathF.PI * 0.75f, -MathF.PI * 0.75f,
        MathF.PI * 0.625f, -MathF.PI * 0.625f,
        MathF.PI * 0.5f, -MathF.PI * 0.5f,
        MathF.PI * 0.875f, -MathF.PI * 0.875f,
        MathF.PI * 0.375f, -MathF.PI * 0.375f,
        MathF.PI * 0.25f, -MathF.PI * 0.25f,
        MathF.PI * 0.125f, -MathF.PI * 0.125f,
        0f,
    ];

    private static ReadOnlySpan<float> BacktrackDistances => [320f, 256f, 192f, 128f, 96f];

    private static ReadOnlySpan<float> UnreachableRescueDistances => [32f, 48f, 64f, 96f, 128f, 160f, 224f, 288f];

    private Vector3 _anchor;
    private bool _anchorPrimed;
    private Vector3 _loopAnchor;
    private int _loopSteps;
    private Vector3 _prevOrigin;
    private bool _hasPrevOrigin;
    private float _lastTeleportTime;
    private bool _teleportTimePrimed;
    private int _lastJumpPadCount;
    private bool _jumpPadCountPrimed;
    private float _bestDist = float.MaxValue;
    private bool _hasFiniteBestDist;
    private float _escalationBestDist = float.MaxValue;
    private int _loopDetectionsWithoutNetProgress;
    private bool _waitingForForcedSuccessorProgress;
    private int _stalledAfterForcedSuccessor;
    private int _lastForcedSuccessorSpanIdx = -1;
    private float _prevDetourDistSq = float.MaxValue;
    private int _decisionCounter;
    private int _stagnantCount;
    private int _noProgressCount;
    private int _unreachableCount;
    private int _failedLocalEscapes;
    private int _spanLoopRevisits;
    private int _cooldown;
    private int _attempts;

    private bool _active;
    private bool _activeIsBacktrack;
    private bool _activeIsBreadcrumbBacktrack;
    private bool _activeIsForcedSuccessor;
    private Vector3 _detourPoint;
    private Vector3 _detourStartOrigin;
    private int _detourStartSpanIdx = -1;
    private int _detourTargetSpanIdx = -1;
    private Vector3 _pendingBreadcrumbOnward;
    private bool _hasPendingBreadcrumbOnward;
    private int _stepsRemaining;
    private float _detourStartDist;

    private readonly BlockedEntry[] _blockedRing = new BlockedEntry[BlockedRingCapacity];
    private int _blockedCount;
    private int _blockedWriteIdx;

    private readonly BreadcrumbEntry[] _breadcrumbs = new BreadcrumbEntry[BreadcrumbCapacity];
    private int _breadcrumbCount;

    private readonly SpanVisit[] _spanHistory = new SpanVisit[SpanHistoryCapacity];
    private int _spanHistoryCount;
    private int _spanHistoryWriteIdx;
    private bool _hasLastSpan;
    private int _lastSpanCx;
    private int _lastSpanCy;
    private short _lastSpanFloorZ;

    // Episode-level recovery diagnostics (for --episode-json & deterministic tests).
    private int _totalDetourDecisions;
    private int _tier1Triggers;
    private int _tier2Triggers;
    private int _breadcrumbBacktrackTriggers;
    private int _spanLoopDetections;
    private int _edgeBanCount;
    private int _unreachableRecoveryTriggers;
    private int _banGuardRedirections;
    private int _forcedSuccessorTriggers;
    private int _banGuardLastEntryIdx = -1;
    private Vector3 _banGuardCachedPoint;
    private int _banGuardConsecutiveSteps;
    private int _banGuardCooldown;

    /// <summary>True while a temporary escape, unreachable rescue, or backtrack detour waypoint is active.</summary>
    public bool IsActive => _active;

    /// <summary>True while the active detour is a Tier-2 blocked-edge, forced-successor, or breadcrumb backtrack escape.</summary>
    public bool IsBacktrackActive => _active && _activeIsBacktrack;

    /// <summary>True while the active detour is navigating back to a safe grounded breadcrumb.</summary>
    public bool IsBreadcrumbBacktrackActive => _active && _activeIsBreadcrumbBacktrack;

    /// <summary>True while the active detour is steering to a Wave 16 F2 forced distinct verified non-banned successor.</summary>
    public bool IsForcedSuccessorActive => _active && _activeIsForcedSuccessor;

    /// <summary>Active temporary escape waypoint (valid when <see cref="IsActive"/> is true).</summary>
    public Vector3 DetourPoint => _detourPoint;

    /// <summary>Repeated loop detections accumulated since the last 96u net route progress (Wave 16 F2).</summary>
    public int LoopDetectionsWithoutNetProgress => _loopDetectionsWithoutNetProgress;

    /// <summary>Stalled decisions elapsed after a forced distinct successor without 96u net progress (Wave 16 F2).</summary>
    public int StalledAfterForcedSuccessorDecisions => _stalledAfterForcedSuccessor;

    /// <summary>Total Wave 16 F2 forced distinct non-banned successor selections triggered in this episode.</summary>
    public int ForcedSuccessorTriggers => _forcedSuccessorTriggers;

    /// <summary>Current consecutive tight-radius stagnant decision count (for tests).</summary>
    public int StagnantDecisions => _stagnantCount;

    /// <summary>Current consecutive decisions without best-distance progress (for tests).</summary>
    public int NoProgressDecisions => _noProgressCount;

    /// <summary>Current consecutive decisions stranded on an unreachable span (for tests).</summary>
    public int UnreachableDecisions => _unreachableCount;

    /// <summary>Number of failed local escape attempts since last genuine progress (for tests).</summary>
    public int FailedLocalEscapeCount => _failedLocalEscapes;

    /// <summary>Number of repeated distinct-span loop revisits since last genuine progress (for tests).</summary>
    public int SpanLoopRevisits => _spanLoopRevisits;

    /// <summary>Number of distinct safe grounded navigation spans currently held in the breadcrumb trail (0..8).</summary>
    public int BreadcrumbCount => _breadcrumbCount;

    /// <summary>Number of blocked/failed directed-edge entries currently stored in the ring buffer.</summary>
    public int BlockedEntryCount => _blockedCount;

    /// <summary>Number of currently active (non-expired within 256 decisions) banned directed edges.</summary>
    public int ActiveBannedEdgeCount
    {
        get
        {
            int active = 0;
            for (int i = 0; i < _blockedCount; i++)
                if (_decisionCounter < _blockedRing[i].ExpiresAtDecision)
                    active++;
            return active;
        }
    }

    public int TotalDetourDecisions => _totalDetourDecisions;
    public int Tier1Triggers => _tier1Triggers;
    public int Tier2Triggers => _tier2Triggers;
    public int BreadcrumbBacktrackTriggers => _breadcrumbBacktrackTriggers;
    public int SpanLoopDetections => _spanLoopDetections;
    public int EdgeBanCount => _edgeBanCount;
    public int UnreachableRecoveryTriggers => _unreachableRecoveryTriggers;
    public int BanGuardRedirections => _banGuardRedirections;

    /// <summary>Inspect a tracked safe grounded breadcrumb (0 = oldest, BreadcrumbCount - 1 = latest).</summary>
    public bool TryGetBreadcrumb(int indexFromOldest, out Vector3 position, out short floorZ)
    {
        if ((uint)indexFromOldest >= (uint)_breadcrumbCount)
        {
            position = Vector3.Zero;
            floorZ = 0;
            return false;
        }
        ref readonly BreadcrumbEntry b = ref _breadcrumbs[indexFromOldest];
        position = b.Position;
        floorZ = b.FloorZ;
        return true;
    }

    /// <summary>True when the directed edge <paramref name="fromOrigin"/> -&gt; <paramref name="toPoint"/> is currently banned.</summary>
    public bool IsEdgeBanned(Vector3 fromOrigin, Vector3 toPoint, NavField field)
        => IsDirectedEdgeBanned(fromOrigin, toPoint, field, _blockedRing.AsSpan(0, _blockedCount), _decisionCounter, route: null);

    /// <summary>True when the exact layer-specific transition <c>(fromSpanIdx -&gt; toSpanIdx)</c> is currently banned (Wave 16 F2).</summary>
    public bool IsSpanEdgeBanned(int fromSpanIdx, int toSpanIdx)
        => IsSpanEdgeBanned(fromSpanIdx, toSpanIdx, _blockedRing.AsSpan(0, _blockedCount), _decisionCounter);

    /// <summary>
    /// Reset all stagnation, breadcrumb, span-loop, blocked-edge memory, and active detour state on episode start
    /// or legitimate leg advancement. Pass <paramref name="resetDiagnostics"/> = false on intra-episode leg transitions
    /// so episode-wide recovery tallies remain intact.
    /// </summary>
    public void Reset(Vector3 origin, float initialDist = float.MaxValue, float? lastTeleportTime = null,
        int? jumpPadCount = null, bool resetDiagnostics = true)
    {
        _anchor = origin;
        _anchorPrimed = true;
        _loopAnchor = origin;
        _loopSteps = 0;
        _prevOrigin = origin;
        _hasPrevOrigin = true;
        if (lastTeleportTime.HasValue)
        {
            _lastTeleportTime = lastTeleportTime.Value;
            _teleportTimePrimed = true;
        }
        else
        {
            _lastTeleportTime = 0f;
            _teleportTimePrimed = false;
        }
        if (jumpPadCount.HasValue)
        {
            _lastJumpPadCount = jumpPadCount.Value;
            _jumpPadCountPrimed = true;
        }
        else
        {
            _lastJumpPadCount = 0;
            _jumpPadCountPrimed = false;
        }
        _bestDist = float.IsFinite(initialDist) && initialDist < NavDistanceField.Unreachable
            ? initialDist
            : float.MaxValue;
        _hasFiniteBestDist = _bestDist < NavDistanceField.Unreachable;
        _escalationBestDist = _bestDist;
        _loopDetectionsWithoutNetProgress = 0;
        _waitingForForcedSuccessorProgress = false;
        _stalledAfterForcedSuccessor = 0;
        _lastForcedSuccessorSpanIdx = -1;
        _prevDetourDistSq = float.MaxValue;
        _decisionCounter = 0;
        _stagnantCount = 0;
        _noProgressCount = 0;
        _unreachableCount = 0;
        _failedLocalEscapes = 0;
        _spanLoopRevisits = 0;
        _cooldown = 0;
        _attempts = 0;
        _active = false;
        _activeIsBacktrack = false;
        _activeIsBreadcrumbBacktrack = false;
        _activeIsForcedSuccessor = false;
        _detourPoint = Vector3.Zero;
        _detourStartOrigin = origin;
        _detourStartSpanIdx = -1;
        _detourTargetSpanIdx = -1;
        _pendingBreadcrumbOnward = Vector3.Zero;
        _hasPendingBreadcrumbOnward = false;
        _stepsRemaining = 0;
        _detourStartDist = float.MaxValue;
        _blockedCount = 0;
        _blockedWriteIdx = 0;
        _banGuardLastEntryIdx = -1;
        _banGuardCachedPoint = Vector3.Zero;
        _banGuardConsecutiveSteps = 0;
        _banGuardCooldown = 0;
        _breadcrumbCount = 0;
        _spanHistoryCount = 0;
        _spanHistoryWriteIdx = 0;
        _hasLastSpan = false;
        _lastSpanCx = 0;
        _lastSpanCy = 0;
        _lastSpanFloorZ = 0;

        if (resetDiagnostics)
        {
            _totalDetourDecisions = 0;
            _tier1Triggers = 0;
            _tier2Triggers = 0;
            _breadcrumbBacktrackTriggers = 0;
            _spanLoopDetections = 0;
            _edgeBanCount = 0;
            _unreachableRecoveryTriggers = 0;
            _banGuardRedirections = 0;
            _forcedSuccessorTriggers = 0;
        }
    }

    /// <summary>Clear only active detour state without rebasing best distance.</summary>
    public void ClearActive()
    {
        _active = false;
        _activeIsBacktrack = false;
        _activeIsBreadcrumbBacktrack = false;
        _activeIsForcedSuccessor = false;
        _hasPendingBreadcrumbOnward = false;
        _stepsRemaining = 0;
    }

    /// <summary>
    /// Populate the Wave 14 R3 recovery and edge-ban execution context fields on <paramref name="intent"/>
    /// identically across training and live play with zero allocations.
    /// </summary>
    public void PopulateContext(Vector3 origin, Vector3 plannedCorridor, NavField? field, ref MoveIntent intent)
    {
        intent.DetourActive = IsActive;
        intent.BacktrackActive = IsBacktrackActive;
        intent.BreadcrumbActive = IsBreadcrumbBacktrackActive;
        intent.StagnantDecisions = _stagnantCount;
        intent.NoProgressDecisions = _noProgressCount;
        intent.UnreachableDecisions = _unreachableCount;
        intent.SpanLoopRevisits = _spanLoopRevisits;
        int activeBans = ActiveBannedEdgeCount;
        intent.ActiveBanCount = activeBans;
        bool plannedBanned = false;
        if (field is not null && activeBans > 0)
        {
            ReadOnlySpan<BlockedEntry> blocked = _blockedRing.AsSpan(0, _blockedCount);
            plannedBanned = IsDirectedEdgeBanned(origin, plannedCorridor, field, blocked, _decisionCounter, intent.Route)
                || (intent.Route is { } r
                    && FindBannedNormalRouteEdgeIndex(origin, r, field, blocked, _decisionCounter, plannedCorridor) >= 0);
        }
        intent.PlannedEdgeBanned = plannedBanned;
    }

    /// <summary>
    /// Apply an active temporary detour waypoint identically across live play (<see cref="BotBrain"/>) and
    /// training (<see cref="TrainingEnv"/>): routes <paramref name="corridorNear"/> and ribbon sample 0 to
    /// <paramref name="detourPoint"/>, projects <paramref name="corridorFar"/> along <paramref name="route"/>
    /// from <paramref name="detourPoint"/>, and never rebases the real objective target or episode progress.
    /// </summary>
    public static void ApplyToCorridorAndRibbon(
        Vector3 detourPoint,
        Vector3 realGoal,
        NavField? field,
        NavDistanceField? route,
        Vector3[]? ribbonPoints,
        float[]? ribbonHazards,
        out Vector3 corridorNear,
        out Vector3 corridorFar)
        => ApplyToCorridorAndRibbon(detourPoint, realGoal, field, route, ribbonPoints, ribbonHazards,
            origin: detourPoint, ribbonExtra: null, out corridorNear, out corridorFar);

    /// <summary>
    /// Overload of <see cref="ApplyToCorridorAndRibbon(Vector3, Vector3, NavField?, NavDistanceField?, Vector3[]?, float[]?, out Vector3, out Vector3)"/>
    /// that also refreshes segment 0 of the Wave 14 extended route ribbon when <paramref name="ribbonExtra"/> is supplied.
    /// </summary>
    public static void ApplyToCorridorAndRibbon(
        Vector3 detourPoint,
        Vector3 realGoal,
        NavField? field,
        NavDistanceField? route,
        Vector3[]? ribbonPoints,
        float[]? ribbonHazards,
        Vector3 origin,
        float[]? ribbonExtra,
        out Vector3 corridorNear,
        out Vector3 corridorFar)
    {
        corridorNear = detourPoint;
        corridorFar = route is not null ? route.PointAlongRoute(detourPoint, 320f) : realGoal;
        if (ribbonPoints is { Length: > 0 })
        {
            ribbonPoints[0] = detourPoint;
            FloorSpan ds = default;
            bool hasSpan = field is not null && field.TrySampleBelow(detourPoint, out ds);
            if (ribbonHazards is { Length: > 0 })
                ribbonHazards[0] = hasSpan ? NavField.HazardScore(ds) : 0f;

            if (ribbonExtra is { Length: >= NeuralObservation.RibbonExtraChannels })
            {
                float dz = detourPoint.Z - origin.Z;
                float category = dz > BotNavigation.StepHeight
                    ? NeuralObservation.RibbonTransition.Jump
                    : dz < -BotNavigation.StepHeight
                        ? NeuralObservation.RibbonTransition.Drop
                        : MathF.Abs(dz) > 2f
                            ? NeuralObservation.RibbonTransition.StepOrSlope
                            : NeuralObservation.RibbonTransition.FlatWalk;
                ribbonExtra[0] = hasSpan ? Math.Clamp(ds.Clearance / 288f, 0f, 1f) : 0f;
                ribbonExtra[1] = Math.Clamp(dz / 128f, -2f, 2f);
                ribbonExtra[2] = category;
                ribbonExtra[3] = 1f;

                // Recompute the following ribbon segment's height delta (slot 527) against the new
                // ribbon[0] anchor so the extended ribbon (522..545) is never stale or contradictory.
                if (ribbonPoints.Length > 1 && ribbonExtra.Length >= NeuralObservation.RibbonExtraChannels * 2)
                {
                    float nextDz = ribbonPoints[1].Z - detourPoint.Z;
                    ribbonExtra[NeuralObservation.RibbonExtraChannels + 1] = Math.Clamp(nextDz / 128f, -2f, 2f);
                }
            }
        }
    }

    private static bool SameSpan(int cx1, int cy1, short z1, int cx2, int cy2, short z2)
        => cx1 == cx2 && cy1 == cy2 && Math.Abs(z1 - z2) <= (int)BotNavigation.StepHeight;

    private static bool TryResolveSpanKey(NavField field, Vector3 pos, out int cx, out int cy, out short floorZ)
    {
        cx = 0;
        cy = 0;
        floorZ = 0;
        if (!field.TryCell(pos, out cx, out cy))
            return false;
        ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
        float bestDz = float.MaxValue;
        bool found = false;
        for (int i = 0; i < col.Length; i++)
        {
            float posZ = col[i].FloorZ + NavDistanceField.OriginAboveFloor;
            float dz = MathF.Abs(posZ - pos.Z);
            if (dz > BotNavigation.JumpStepHeight || dz >= bestDz) continue;
            bestDz = dz;
            floorZ = col[i].FloorZ;
            found = true;
        }
        return found;
    }

    private void RecordSafeGroundedSpan(Player bot, NavField field, NavDistanceField route, MapFeatures? features)
    {
        if (!bot.OnGround)
            return;

        Vector3 origin = bot.Origin;
        if (!field.TryCell(origin, out int cx, out int cy))
            return;
        if (!TryFindSameLayerStandableSpan(field, origin, out FloorSpan span, out Vector3 settledPos))
            return;

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        if (features is not null
            && (features.TryFind(settledPos, MapFeatureKind.Hurt, out _)
                || features.OverlapsHurtBox(settledPos + mins, settledPos + maxs)))
            return;

        short floorZ = span.FloorZ;

        // 1. Track distinct span transitions and detect repeated span cycles independently of 224-qu confinement.
        bool isNewTransition = !_hasLastSpan || !SameSpan(cx, cy, floorZ, _lastSpanCx, _lastSpanCy, _lastSpanFloorZ);
        if (isNewTransition)
        {
            // Check whether (cx, cy, floorZ) was already visited earlier in the current no-progress window
            // (skipping immediate adjacent entry so A->B->A with >= 1 intervening distinct span counts as a cycle).
            // Span-loop triggers remain gated behind NoProgressBacktrackThreshold (128 decisions without 24-qu
            // genuine route improvement), so normal short strafing never fires a premature detour.
            if (_spanHistoryCount > SpanLoopMinCycleSteps)
            {
                int checkCount = _spanHistoryCount - SpanLoopMinCycleSteps;
                int oldestIdx = (_spanHistoryWriteIdx - _spanHistoryCount + SpanHistoryCapacity) % SpanHistoryCapacity;
                for (int k = 0; k < checkCount; k++)
                {
                    int idx = (oldestIdx + k) % SpanHistoryCapacity;
                    ref readonly SpanVisit v = ref _spanHistory[idx];
                    if (SameSpan(cx, cy, floorZ, v.CellX, v.CellY, v.FloorZ))
                    {
                        _spanLoopRevisits++;
                        break;
                    }
                }
            }

            _spanHistory[_spanHistoryWriteIdx] = new SpanVisit
            {
                CellX = cx,
                CellY = cy,
                FloorZ = floorZ,
                Decision = _decisionCounter,
            };
            _spanHistoryWriteIdx = (_spanHistoryWriteIdx + 1) % SpanHistoryCapacity;
            if (_spanHistoryCount < SpanHistoryCapacity)
                _spanHistoryCount++;

            _hasLastSpan = true;
            _lastSpanCx = cx;
            _lastSpanCy = cy;
            _lastSpanFloorZ = floorZ;
        }

        // 2. Maintain last 8 distinct safe grounded navigation spans (including floor Z) as backtrack breadcrumbs.
        //    Do not overwrite pre-stall breadcrumbs while a recovery detour is actively steering.
        if (_active)
            return;

        float rDist = route.DistanceAt(settledPos);
        if (rDist >= NavDistanceField.Unreachable)
            return;

        Vector3 cellCenter = field.CellCentre(cx, cy);
        var bcPos = new Vector3(cellCenter.X, cellCenter.Y, floorZ + NavDistanceField.OriginAboveFloor);
        if (features is not null && features.OverlapsHurtBox(bcPos + mins, bcPos + maxs))
            bcPos = settledPos;

        int existingIdx = -1;
        for (int i = 0; i < _breadcrumbCount; i++)
        {
            if (SameSpan(cx, cy, floorZ, _breadcrumbs[i].CellX, _breadcrumbs[i].CellY, _breadcrumbs[i].FloorZ))
            {
                existingIdx = i;
                break;
            }
        }

        if (existingIdx >= 0)
        {
            // Move existing span to most-recent slot while keeping all other distinct spans intact.
            BreadcrumbEntry updated = _breadcrumbs[existingIdx];
            updated.Position = bcPos;
            updated.RouteDist = rDist;
            updated.LastVisitDecision = _decisionCounter;
            for (int i = existingIdx; i < _breadcrumbCount - 1; i++)
                _breadcrumbs[i] = _breadcrumbs[i + 1];
            _breadcrumbs[_breadcrumbCount - 1] = updated;
            return;
        }

        var entry = new BreadcrumbEntry
        {
            CellX = cx,
            CellY = cy,
            FloorZ = floorZ,
            Position = bcPos,
            RouteDist = rDist,
            LastVisitDecision = _decisionCounter,
        };

        if (_breadcrumbCount < BreadcrumbCapacity)
        {
            _breadcrumbs[_breadcrumbCount++] = entry;
        }
        else
        {
            for (int i = 0; i < BreadcrumbCapacity - 1; i++)
                _breadcrumbs[i] = _breadcrumbs[i + 1];
            _breadcrumbs[BreadcrumbCapacity - 1] = entry;
        }
    }

    private static bool IsSpanEdgeBanned(int fromSpanIdx, int toSpanIdx,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, bool requireEnforceOnResume = false)
    {
        if (fromSpanIdx < 0 || toSpanIdx < 0 || blocked.Length == 0)
            return false;
        for (int i = 0; i < blocked.Length; i++)
        {
            ref readonly BlockedEntry b = ref blocked[i];
            if (nowDecision >= b.ExpiresAtDecision) continue;
            if (requireEnforceOnResume && !b.EnforceOnResume) continue;
            if (b.HasSpanIndices && b.FromSpanIdx == fromSpanIdx && b.ToSpanIdx == toSpanIdx)
                return true;
        }
        return false;
    }

    private static int FindBannedSpanEdgeIndex(int fromSpanIdx, int toSpanIdx,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, bool requireEnforceOnResume = true)
    {
        if (fromSpanIdx < 0 || toSpanIdx < 0 || blocked.Length == 0)
            return -1;
        for (int i = 0; i < blocked.Length; i++)
        {
            ref readonly BlockedEntry b = ref blocked[i];
            if (nowDecision >= b.ExpiresAtDecision) continue;
            if (requireEnforceOnResume && !b.EnforceOnResume) continue;
            if (b.HasSpanIndices && b.FromSpanIdx == fromSpanIdx && b.ToSpanIdx == toSpanIdx)
                return i;
        }
        return -1;
    }

    private void RecordBlocked(Vector3 fromOrigin, Vector3 failedTarget, NavField field,
        bool enforceOnResume = false, NavDistanceField? route = null,
        int explicitFromSpan = -1, int explicitToSpan = -1)
    {
        Vector3 delta = failedTarget - fromOrigin;
        delta.Z = 0f;
        float lenSq = delta.LengthSquared();
        Vector3 heading = lenSq > 1f ? delta / MathF.Sqrt(lenSq) : Vector3.Zero;
        bool hasFrom = TryResolveSpanKey(field, fromOrigin, out int fcx, out int fcy, out short ffz);
        bool hasCell = TryResolveSpanKey(field, failedTarget, out int cx, out int cy, out short tfz);
        if (!hasCell)
            hasCell = field.TryCell(failedTarget, out cx, out cy);

        int fromSpanIdx = explicitFromSpan;
        int toSpanIdx = explicitToSpan;
        if (route is not null)
        {
            if (fromSpanIdx < 0)
                route.TryResolveSpanIndex(fromOrigin, out fromSpanIdx);
            if (toSpanIdx < 0)
                route.TryResolveSpanIndex(failedTarget, out toSpanIdx);
        }
        bool hasSpanIndices = fromSpanIdx >= 0 && toSpanIdx >= 0 && fromSpanIdx != toSpanIdx;
        int expiresAt = _decisionCounter + DirectedEdgeBanDuration;

        // Refresh expiry in-place if the same layer-specific span edge or area+cell/heading is already banned.
        for (int i = 0; i < _blockedCount; i++)
        {
            ref BlockedEntry prev = ref _blockedRing[i];
            if (hasSpanIndices && prev.HasSpanIndices
                && prev.FromSpanIdx == fromSpanIdx && prev.ToSpanIdx == toSpanIdx)
            {
                prev.ExpiresAtDecision = expiresAt;
                prev.TargetPoint = failedTarget;
                prev.EnforceOnResume |= enforceOnResume;
                return;
            }
            bool sameArea = (fromOrigin - prev.Origin).LengthSquared() <= 48f * 48f
                && MathF.Abs(fromOrigin.Z - prev.Origin.Z) <= BotNavigation.JumpStepHeight;
            bool sameCell = hasCell && prev.HasCell && cx == prev.CellX && cy == prev.CellY
                && Math.Abs(tfz - prev.ToFloorZ) <= (int)BotNavigation.StepHeight;
            bool sameHeading = heading != Vector3.Zero && prev.Heading != Vector3.Zero
                && (heading.X * prev.Heading.X + heading.Y * prev.Heading.Y) > 0.92f;
            if (sameArea && (sameCell || sameHeading))
            {
                prev.ExpiresAtDecision = expiresAt;
                prev.TargetPoint = failedTarget;
                prev.EnforceOnResume |= enforceOnResume;
                if (hasSpanIndices && !prev.HasSpanIndices)
                {
                    prev.FromSpanIdx = fromSpanIdx;
                    prev.ToSpanIdx = toSpanIdx;
                    prev.HasSpanIndices = true;
                }
                return;
            }
        }

        _blockedRing[_blockedWriteIdx] = new BlockedEntry
        {
            Origin = fromOrigin,
            TargetPoint = failedTarget,
            Heading = heading,
            FromSpanIdx = hasSpanIndices ? fromSpanIdx : -1,
            ToSpanIdx = hasSpanIndices ? toSpanIdx : -1,
            HasSpanIndices = hasSpanIndices,
            FromCellX = fcx,
            FromCellY = fcy,
            FromFloorZ = ffz,
            HasFromSpan = hasFrom,
            CellX = cx,
            CellY = cy,
            ToFloorZ = tfz,
            HasCell = hasCell,
            ExpiresAtDecision = expiresAt,
            EnforceOnResume = enforceOnResume,
        };
        _blockedWriteIdx = (_blockedWriteIdx + 1) % BlockedRingCapacity;
        if (_blockedCount < BlockedRingCapacity)
            _blockedCount++;
        _edgeBanCount++;
    }

    private static bool IsDirectedEdgeBanned(Vector3 fromOrigin, Vector3 toPoint, NavField field,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, NavDistanceField? route = null)
    {
        if (blocked.Length == 0)
            return false;

        if (route is not null
            && route.TryResolveSpanIndex(fromOrigin, out int fSpan)
            && route.TryResolveSpanIndex(toPoint, out int tSpan)
            && IsSpanEdgeBanned(fSpan, tSpan, blocked, nowDecision))
        {
            return true;
        }

        Vector3 delta = toPoint - fromOrigin;
        delta.Z = 0f;
        float lenSq = delta.LengthSquared();
        Vector3 dir = lenSq > 1f ? delta / MathF.Sqrt(lenSq) : Vector3.Zero;
        bool hasFrom = TryResolveSpanKey(field, fromOrigin, out int fcx, out int fcy, out short ffz);
        bool hasTo = TryResolveSpanKey(field, toPoint, out int tcx, out int tcy, out short tfz);
        if (!hasTo)
            hasTo = field.TryCell(toPoint, out tcx, out tcy);

        for (int i = 0; i < blocked.Length; i++)
        {
            ref readonly BlockedEntry b = ref blocked[i];
            if (nowDecision >= b.ExpiresAtDecision)
                continue;

            if (hasFrom && b.HasFromSpan && hasTo && b.HasCell
                && SameSpan(fcx, fcy, ffz, b.FromCellX, b.FromCellY, b.FromFloorZ)
                && SameSpan(tcx, tcy, tfz, b.CellX, b.CellY, b.ToFloorZ))
            {
                return true;
            }

            if ((fromOrigin - b.Origin).LengthSquared() <= 96f * 96f
                && MathF.Abs(fromOrigin.Z - b.Origin.Z) <= BotNavigation.JumpStepHeight)
            {
                if ((toPoint - b.TargetPoint).LengthSquared() <= 96f * 96f
                    && MathF.Abs(toPoint.Z - b.TargetPoint.Z) <= BotNavigation.JumpStepHeight)
                    return true;
                if (dir != Vector3.Zero && b.Heading != Vector3.Zero
                    && (dir.X * b.Heading.X + dir.Y * b.Heading.Y) > 0.90f)
                    return true;
            }
        }
        return false;
    }

    private static bool IsBreadcrumbTargetBanned(Vector3 fromOrigin, Vector3 bcPos, NavField field,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, NavDistanceField? route = null)
    {
        if (blocked.Length == 0)
            return false;

        if (route is not null
            && route.TryResolveSpanIndex(fromOrigin, out int fSpan)
            && route.TryResolveSpanIndex(bcPos, out int tSpan)
            && IsSpanEdgeBanned(fSpan, tSpan, blocked, nowDecision))
        {
            return true;
        }

        bool hasFrom = TryResolveSpanKey(field, fromOrigin, out int fcx, out int fcy, out short ffz);
        bool hasTo = TryResolveSpanKey(field, bcPos, out int tcx, out int tcy, out short tfz);
        for (int i = 0; i < blocked.Length; i++)
        {
            ref readonly BlockedEntry b = ref blocked[i];
            if (nowDecision >= b.ExpiresAtDecision)
                continue;

            if (hasFrom && b.HasFromSpan && hasTo && b.HasCell
                && SameSpan(fcx, fcy, ffz, b.FromCellX, b.FromCellY, b.FromFloorZ)
                && SameSpan(tcx, tcy, tfz, b.CellX, b.CellY, b.ToFloorZ))
                return true;

            if ((fromOrigin - b.Origin).LengthSquared() <= 96f * 96f
                && (bcPos - b.TargetPoint).LengthSquared() <= 64f * 64f
                && MathF.Abs(bcPos.Z - b.TargetPoint.Z) <= BotNavigation.JumpStepHeight)
                return true;
        }
        return false;
    }

    private const int MaxBanGuardConsecutiveSteps = 24;

    private static int FindBannedDirectedEdgeIndex(Vector3 fromOrigin, Vector3 toPoint, NavField field,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, NavDistanceField? route = null)
    {
        if (blocked.Length == 0)
            return -1;

        if (route is not null
            && route.TryResolveSpanIndex(fromOrigin, out int fSpan)
            && route.TryResolveSpanIndex(toPoint, out int tSpan))
        {
            int spanIdx = FindBannedSpanEdgeIndex(fSpan, tSpan, blocked, nowDecision, requireEnforceOnResume: true);
            if (spanIdx >= 0) return spanIdx;
        }

        bool hasFrom = TryResolveSpanKey(field, fromOrigin, out int fcx, out int fcy, out short ffz);
        bool hasTo = TryResolveSpanKey(field, toPoint, out int tcx, out int tcy, out short tfz);
        if (!hasTo)
            hasTo = field.TryCell(toPoint, out tcx, out tcy);

        for (int i = 0; i < blocked.Length; i++)
        {
            ref readonly BlockedEntry b = ref blocked[i];
            if (nowDecision >= b.ExpiresAtDecision || !b.EnforceOnResume)
                continue;

            if (hasFrom && b.HasFromSpan && hasTo && b.HasCell)
            {
                if (SameSpan(fcx, fcy, ffz, b.FromCellX, b.FromCellY, b.FromFloorZ)
                    && SameSpan(tcx, tcy, tfz, b.CellX, b.CellY, b.ToFloorZ))
                    return i;
            }
            else if ((fromOrigin - b.Origin).LengthSquared() <= 24f * 24f
                && MathF.Abs(fromOrigin.Z - b.Origin.Z) <= BotNavigation.StepHeight
                && (toPoint - b.TargetPoint).LengthSquared() <= 32f * 32f
                && MathF.Abs(toPoint.Z - b.TargetPoint.Z) <= BotNavigation.StepHeight)
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindBannedNormalRouteEdgeIndex(Vector3 origin, NavDistanceField route, NavField field,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, Vector3? plannedCorridor)
    {
        if (blocked.Length == 0)
            return -1;

        // Wave 16 F2: check exact layer-specific (fromSpanIdx, toSpanIdx) on the immediate planned hop
        // (and 1 hop ahead within 64 qu) so resuming normal route following never re-enters a banned transition.
        if (route.TryGetPlannedEdge(origin, out int curSpan, out int nxtSpan, out _))
        {
            int spanHit = FindBannedSpanEdgeIndex(curSpan, nxtSpan, blocked, nowDecision, requireEnforceOnResume: true);
            if (spanHit >= 0) return spanHit;

            int hopNxt = route.NextSpanOf(nxtSpan);
            if (hopNxt >= 0
                && route.TryGetSpanPosition(nxtSpan, out Vector3 hopPos, out _)
                && (hopPos - origin).LengthSquared() <= 64f * 64f)
            {
                int hHit = FindBannedSpanEdgeIndex(nxtSpan, hopNxt, blocked, nowDecision, requireEnforceOnResume: true);
                if (hHit >= 0) return hHit;
            }
        }

        Vector3 probe = route.PointAlongRoute(origin, 160f);
        Vector3 d = probe - origin;
        if (d.X * d.X + d.Y * d.Y >= 32f * 32f)
        {
            int idx = FindBannedDirectedEdgeIndex(origin, probe, field, blocked, nowDecision, route);
            if (idx >= 0) return idx;
        }
        if (plannedCorridor is Vector3 corr)
        {
            Vector3 dc = corr - origin;
            float dcSq = dc.X * dc.X + dc.Y * dc.Y;
            if (dcSq >= 32f * 32f && dcSq <= 224f * 224f)
            {
                int idx = FindBannedDirectedEdgeIndex(origin, corr, field, blocked, nowDecision, route);
                if (idx >= 0) return idx;
            }
        }
        return -1;
    }

    private bool TryRedirectOffBannedEdge(int bannedIdx, Player bot, NavField field, NavDistanceField route,
        Vector3 realGoal, ReadOnlySpan<BlockedEntry> blocked, MapFeatures? features, out Vector3 detourPoint)
    {
        detourPoint = Vector3.Zero;
        Vector3 origin = bot.Origin;
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;

        Vector3 altSelected;
        if (_banGuardLastEntryIdx == bannedIdx
            && _banGuardCachedPoint != Vector3.Zero
            && (origin - _banGuardCachedPoint).LengthSquared() > 48f * 48f
            && route.DistanceAt(_banGuardCachedPoint) < NavDistanceField.Unreachable
            && !IsDirectedEdgeBanned(origin, _banGuardCachedPoint, field, blocked, _decisionCounter, route)
            && IsHullAndFloorSafe(bot, origin, _banGuardCachedPoint, mins, maxs, field, features))
        {
            altSelected = _banGuardCachedPoint;
        }
        else
        {
            int offset = bannedIdx + _banGuardRedirections;
            if (!TrySelectEscapeWaypointCore(bot, field, route, realGoal, offset, blocked, _decisionCounter,
                    backtrackMode: false, out altSelected, features)
                && !TrySelectForcedDistinctSuccessor(bot, field, route, realGoal, blocked, _decisionCounter, features,
                    out altSelected, out _)
                && !TrySelectEscapeWaypointCore(bot, field, route, realGoal, offset, blocked, _decisionCounter,
                    backtrackMode: true, out altSelected, features))
            {
                return false;
            }
            _banGuardLastEntryIdx = bannedIdx;
            _banGuardCachedPoint = altSelected;
        }

        _banGuardRedirections++;
        detourPoint = altSelected;
        return true;
    }

    /// <summary>
    /// Wave 16 F2: select a genuinely DIFFERENT verified non-banned successor span from the NavDistanceField
    /// neighborhood (passing full <see cref="IsHullAndFloorSafe"/> hull sweep, dense floor, <c>OverlapsHurtBox</c>,
    /// and non-lethal floor checks), strictly avoiding the planned failing transition, the last forced successor,
    /// and all active layer-specific <c>(fromSpanIdx, toSpanIdx)</c> bans. Zero heap allocations.
    /// </summary>
    private bool TrySelectForcedDistinctSuccessor(Player bot, NavField field, NavDistanceField route,
        Vector3 realGoal, ReadOnlySpan<BlockedEntry> blocked, int nowDecision, MapFeatures? features,
        out Vector3 successorPos, out int successorSpanIdx)
    {
        successorPos = Vector3.Zero;
        successorSpanIdx = -1;

        Vector3 origin = bot.Origin;
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;

        if (route.TryResolveSpanIndex(origin, out int fromSpan))
        {
            int plannedTo = route.NextSpanOf(fromSpan);
            Span<int> bannedFrom = stackalloc int[BlockedRingCapacity];
            Span<int> bannedTo = stackalloc int[BlockedRingCapacity];
            int banCount = 0;
            for (int i = 0; i < blocked.Length && banCount < BlockedRingCapacity; i++)
            {
                ref readonly BlockedEntry b = ref blocked[i];
                if (nowDecision >= b.ExpiresAtDecision || !b.HasSpanIndices) continue;
                bannedFrom[banCount] = b.FromSpanIdx;
                bannedTo[banCount] = b.ToSpanIdx;
                banCount++;
            }

            Span<int> candSpans = stackalloc int[16];
            Span<Vector3> candPos = stackalloc Vector3[16];
            int n = route.CollectAlternativeSuccessors(
                fromSpan,
                plannedTo,
                bannedFrom[..banCount],
                bannedTo[..banCount],
                candSpans,
                candPos,
                maxCellRadius: 9);

            for (int i = 0; i < n; i++)
            {
                int cSpan = candSpans[i];
                Vector3 cPos = candPos[i];
                if (cSpan == _lastForcedSuccessorSpanIdx) continue;
                if ((cPos - origin).LengthSquared() < 96f * 96f) continue;
                if (IsSpanEdgeBanned(fromSpan, cSpan, blocked, nowDecision)) continue;
                if (IsDirectedEdgeBanned(origin, cPos, field, blocked, nowDecision, route)) continue;
                if (!IsHullAndFloorSafe(bot, origin, cPos, mins, maxs, field, features)) continue;

                successorPos = cPos;
                successorSpanIdx = cSpan;
                return true;
            }
        }

        // Fallback to backtrack escape scan excluding any banned span edge or previously failed forced successor.
        if (TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts + _forcedSuccessorTriggers + 1,
                blocked, nowDecision, backtrackMode: true, out Vector3 altPos, features)
            || TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts + _forcedSuccessorTriggers + 1,
                blocked, nowDecision, backtrackMode: false, out altPos, features))
        {
            route.TryResolveSpanIndex(altPos, out int altSpan);
            if (altSpan != _lastForcedSuccessorSpanIdx)
            {
                successorPos = altPos;
                successorSpanIdx = altSpan;
                return true;
            }
        }
        return false;
    }

    private void BanCurrentFailingRouteEdge(Vector3 origin, NavDistanceField route, NavField field,
        Vector3 realGoal, bool enforceOnResume)
    {
        int fromSpan = -1;
        int toSpan = -1;
        route.TryGetPlannedEdge(origin, out fromSpan, out toSpan, out _);

        Vector3 failingProbe = route.PointAlongRoute(origin, 160f);
        Vector3 failingDelta = failingProbe - origin;
        if (failingDelta.X * failingDelta.X + failingDelta.Y * failingDelta.Y < 16f * 16f)
            failingProbe = realGoal;
        RecordBlocked(origin, failingProbe, field, enforceOnResume: enforceOnResume, route: route,
            explicitFromSpan: fromSpan, explicitToSpan: toSpan);
    }

    /// <summary>
    /// Advance stagnation, loop, breadcrumb, and unreachable-span recovery tracking by one decision and return
    /// true with a hull-checked (&gt;= 0.999f), floor-checked, hurt-free, finite-route escape or backtrack waypoint
    /// whenever a temporary recovery detour is active. Requires a non-null <see cref="NavDistanceField"/> so no
    /// candidate is ever accepted without finite onward route proof.
    /// </summary>
    public bool Update(Player bot, NavField? field, NavDistanceField? route, Vector3 realGoal,
        bool enabled, out Vector3 detourPoint, MapFeatures? features = null, Vector3? plannedCorridor = null,
        bool stopAtGoal = false, bool weaponStalled = false)
    {
        detourPoint = Vector3.Zero;
        if (!enabled || bot.IsDead || bot.Health <= 0f || field is null || route is null)
        {
            _active = false;
            _activeIsBacktrack = false;
            _activeIsBreadcrumbBacktrack = false;
            _activeIsForcedSuccessor = false;
            _hasPendingBreadcrumbOnward = false;
            _stepsRemaining = 0;
            _hasPrevOrigin = false;
            _teleportTimePrimed = false;
            _jumpPadCountPrimed = false;
            return false;
        }

        _decisionCounter++;

        Vector3 origin = bot.Origin;
        float rawDist = route.DistanceAt(origin);
        if (rawDist >= NavDistanceField.Unreachable
            && route.TryResolvePhysicalFloorDistance(origin, features, out _, out float physicalFallbackDist))
        {
            rawDist = physicalFallbackDist;
        }
        bool hasFiniteGeo = rawDist < NavDistanceField.Unreachable;
        float euclidDist = (origin - realGoal).Length() * 1.5f;
        float curDist = hasFiniteGeo ? rawDist : euclidDist;

        if (!_anchorPrimed)
        {
            _anchor = origin;
            _anchorPrimed = true;
            _loopAnchor = origin;
            _loopSteps = 0;
            _prevOrigin = origin;
            _hasPrevOrigin = true;
            _lastTeleportTime = bot.LastTeleportTime;
            _teleportTimePrimed = true;
            _lastJumpPadCount = bot.JumpPadCount;
            _jumpPadCountPrimed = true;
            _bestDist = hasFiniteGeo ? rawDist : euclidDist;
            _hasFiniteBestDist = hasFiniteGeo;
            _escalationBestDist = hasFiniteGeo ? rawDist : float.MaxValue;
            RecordSafeGroundedSpan(bot, field, route, features);
            return false;
        }

        // Immediately invalidate any active detour on a jump-pad launch TRANSITION (never permanently after
        // riding a pad earlier in the episode!), teleporter/warpzone transit, or sudden large displacement.
        bool padLaunch = _jumpPadCountPrimed && bot.JumpPadCount != _lastJumpPadCount;
        bool teleported = _teleportTimePrimed && bot.LastTeleportTime > 0f && bot.LastTeleportTime != _lastTeleportTime;
        bool largeDisplacement = _hasPrevOrigin
            && ((origin - _prevOrigin).LengthSquared() > TransitDisplacementThreshold * TransitDisplacementThreshold
                || MathF.Abs(origin.Z - _prevOrigin.Z) > BotNavigation.JumpStepHeight * 1.5f);

        _prevOrigin = origin;
        _hasPrevOrigin = true;
        _lastTeleportTime = bot.LastTeleportTime;
        _teleportTimePrimed = true;
        _lastJumpPadCount = bot.JumpPadCount;
        _jumpPadCountPrimed = true;

        if (padLaunch || teleported || largeDisplacement)
        {
            if (_active)
                _cooldown = Math.Max(_cooldown, DetourCooldownSteps);
            _active = false;
            _activeIsBacktrack = false;
            _activeIsBreadcrumbBacktrack = false;
            _activeIsForcedSuccessor = false;
            _hasPendingBreadcrumbOnward = false;
            _stepsRemaining = 0;
            _anchor = origin;
            _stagnantCount = 0;
            if ((origin - _loopAnchor).LengthSquared() > LoopConfinementRadius * LoopConfinementRadius)
            {
                _loopAnchor = origin;
                _loopSteps = 0;
            }
            if (hasFiniteGeo)
            {
                _unreachableCount = 0;
                if (_escalationBestDist >= NavDistanceField.Unreachable || rawDist < _escalationBestDist - EscalationProgressThreshold)
                {
                    _escalationBestDist = rawDist;
                    _loopDetectionsWithoutNetProgress = 0;
                    _waitingForForcedSuccessorProgress = false;
                    _stalledAfterForcedSuccessor = 0;
                    _prevDetourDistSq = float.MaxValue;
                    _lastForcedSuccessorSpanIdx = -1;
                }
                else if (rawDist < _escalationBestDist)
                {
                    _escalationBestDist = rawDist;
                }

                if (!_hasFiniteBestDist || rawDist < _bestDist - ProgressEpsilon)
                {
                    _bestDist = rawDist;
                    _hasFiniteBestDist = true;
                    _noProgressCount = 0;
                    _failedLocalEscapes = 0;
                    _spanLoopRevisits = 0;
                    _spanHistoryCount = 0;
                    _spanHistoryWriteIdx = 0;
                }
                else if (rawDist < _bestDist)
                {
                    _bestDist = rawDist;
                }
            }
            else if (!_hasFiniteBestDist && euclidDist < _bestDist)
            {
                _bestDist = euclidDist;
            }
            RecordSafeGroundedSpan(bot, field, route, features);
            return false;
        }

        // Real best-distance progress resets tight-radius stagnation, long no-progress, loop, and local-escape counters.
        // Wave 16 F2: loop-escalation counters ONLY clear on genuine >= 96u net geodesic progress.
        bool madeProgress = false;
        if (hasFiniteGeo)
        {
            _unreachableCount = 0;
            if (_escalationBestDist >= NavDistanceField.Unreachable)
            {
                _escalationBestDist = rawDist;
            }
            else if (rawDist < _escalationBestDist - EscalationProgressThreshold)
            {
                _escalationBestDist = rawDist;
                _loopDetectionsWithoutNetProgress = 0;
                _waitingForForcedSuccessorProgress = false;
                _stalledAfterForcedSuccessor = 0;
                _prevDetourDistSq = float.MaxValue;
                _lastForcedSuccessorSpanIdx = -1;
            }

            if (!_hasFiniteBestDist)
            {
                _bestDist = rawDist;
                _hasFiniteBestDist = true;
                _noProgressCount = 0;
                madeProgress = true;
            }
            else if (rawDist < _bestDist - ProgressEpsilon)
            {
                _bestDist = rawDist;
                madeProgress = true;
            }
        }
        else
        {
            float vXY2 = bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y;
            if ((!stopAtGoal || vXY2 < 280f * 280f) && (bot.OnGround || vXY2 < 100f * 100f))
                _unreachableCount++;
            if (!_hasFiniteBestDist && euclidDist < _bestDist - ProgressEpsilon)
            {
                _bestDist = euclidDist;
                madeProgress = true;
            }
        }

        if (madeProgress)
        {
            _anchor = origin;
            _loopAnchor = origin;
            _stagnantCount = 0;
            _loopSteps = 0;
            _noProgressCount = 0;
            _failedLocalEscapes = 0;
            _spanLoopRevisits = 0;
            _spanHistoryCount = 0;
            _spanHistoryWriteIdx = 0;
            if (_active && hasFiniteGeo && rawDist < _detourStartDist - 48f)
            {
                _active = false;
                _activeIsBacktrack = false;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _hasPendingBreadcrumbOnward = false;
                _stepsRemaining = 0;
                _cooldown = DetourCooldownSteps;
            }
        }

        // Track safe grounded navigation spans (last 8 distinct breadcrumbs + loop detection history).
        RecordSafeGroundedSpan(bot, field, route, features);

        ReadOnlySpan<BlockedEntry> blocked = _blockedRing.AsSpan(0, _blockedCount);

        // Wave 16 F2: after 32 genuinely stalled decisions following a forced distinct successor without 96u
        // net progress, ban the stalled transition and backtrack to the last confirmed safe breadcrumb span
        // to replan. Active forward motion closing toward the forced detour waypoint or genuine route progress
        // does not count as stalled.
        if (_waitingForForcedSuccessorProgress)
        {
            bool closingOnActiveDetour = false;
            if (_active)
            {
                float curDetSq = (origin - _detourPoint).LengthSquared();
                if (_prevDetourDistSq < float.MaxValue && curDetSq < _prevDetourDistSq - 64f)
                    closingOnActiveDetour = true;
                _prevDetourDistSq = curDetSq;
            }
            else
            {
                _prevDetourDistSq = float.MaxValue;
            }

            if (!madeProgress && !closingOnActiveDetour)
                _stalledAfterForcedSuccessor++;

            if (_stalledAfterForcedSuccessor >= StalledDecisionsBeforeBreadcrumbBacktrack)
            {
                if (_active)
                {
                    RecordBlocked(_detourStartOrigin, _detourPoint, field, enforceOnResume: true, route: route,
                        explicitFromSpan: _detourStartSpanIdx, explicitToSpan: _detourTargetSpanIdx);
                }
                BanCurrentFailingRouteEdge(origin, route, field, realGoal, enforceOnResume: true);
                blocked = _blockedRing.AsSpan(0, _blockedCount);

                _waitingForForcedSuccessorProgress = false;
                _stalledAfterForcedSuccessor = 0;
                _prevDetourDistSq = float.MaxValue;

                if (TrySelectBreadcrumbBacktrack(bot, field, route, realGoal, blocked, _decisionCounter, features,
                        out Vector3 escBcPos, out Vector3 escOnwardPos))
                {
                    _attempts++;
                    _active = true;
                    _activeIsBacktrack = true;
                    _activeIsBreadcrumbBacktrack = true;
                    _activeIsForcedSuccessor = false;
                    _detourPoint = escBcPos;
                    _detourStartOrigin = origin;
                    route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                    route.TryResolveSpanIndex(escBcPos, out _detourTargetSpanIdx);
                    _pendingBreadcrumbOnward = escOnwardPos;
                    _hasPendingBreadcrumbOnward = true;
                    _waitingForForcedSuccessorProgress = true;
                    _stalledAfterForcedSuccessor = 0;
                    _prevDetourDistSq = (origin - escBcPos).LengthSquared();
                    _stepsRemaining = BacktrackDetourMaxSteps;
                    _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                    _stagnantCount = 0;
                    _loopSteps = 0;
                    _loopAnchor = origin;
                    _noProgressCount = 0;
                    _failedLocalEscapes = 0;
                    _loopDetectionsWithoutNetProgress = 0;
                    _spanLoopRevisits = 0;
                    _spanHistoryCount = 0;
                    _spanHistoryWriteIdx = 0;
                    _anchor = origin;
                    _tier2Triggers++;
                    _breadcrumbBacktrackTriggers++;
                    detourPoint = escBcPos;
                    return true;
                }

                // If no safe breadcrumb is reachable with an alternate onward route, force a fresh non-banned escape
                // AND rearm the stationary-stall fallback identically to lines 1596-1598 so subsequent stalls fire cleanly.
                _active = false;
                _activeIsBacktrack = false;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _hasPendingBreadcrumbOnward = false;
                _stepsRemaining = 0;
                if (TrySelectForcedDistinctSuccessor(bot, field, route, realGoal, blocked, _decisionCounter, features,
                        out Vector3 altEscPos, out int altEscSpan))
                {
                    _attempts++;
                    _active = true;
                    _activeIsBacktrack = true;
                    _activeIsForcedSuccessor = true;
                    _detourPoint = altEscPos;
                    _detourStartOrigin = origin;
                    route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                    _detourTargetSpanIdx = altEscSpan;
                    _lastForcedSuccessorSpanIdx = altEscSpan;
                    _waitingForForcedSuccessorProgress = true;
                    _stalledAfterForcedSuccessor = 0;
                    _prevDetourDistSq = (origin - altEscPos).LengthSquared();
                    _stepsRemaining = BacktrackDetourMaxSteps;
                    _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                    _stagnantCount = 0;
                    _loopSteps = 0;
                    _loopAnchor = origin;
                    _noProgressCount = 0;
                    _spanLoopRevisits = 0;
                    _spanHistoryCount = 0;
                    _spanHistoryWriteIdx = 0;
                    _anchor = origin;
                    _forcedSuccessorTriggers++;
                    _tier2Triggers++;
                    detourPoint = altEscPos;
                    return true;
                }

                // Neither breadcrumb nor forced distinct successor was currently selectable: keep stall fallback
                // armed so a subsequent stall window retries once bans expire or position shifts.
                _waitingForForcedSuccessorProgress = true;
                _stalledAfterForcedSuccessor = 0;
                _prevDetourDistSq = float.MaxValue;
            }
        }

        if (_active)
        {
            _totalDetourDecisions++;
            _stepsRemaining--;
            float toDetourSq = (origin - _detourPoint).LengthSquared();
            float dzDetour = MathF.Abs(origin.Z - _detourPoint.Z);
            bool reachedDetour = toDetourSq <= 48f * 48f && dzDetour <= BotNavigation.JumpStepHeight;

            if (reachedDetour && _activeIsBreadcrumbBacktrack && _hasPendingBreadcrumbOnward)
            {
                // Arrived at the safe breadcrumb: immediately transition onto its verified alternative onward route
                // so the bot does not walk straight back into the banned directed edge!
                Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
                Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
                Vector3 onward = _pendingBreadcrumbOnward;
                _hasPendingBreadcrumbOnward = false;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _failedLocalEscapes = 0;

                if (route.DistanceAt(onward) < NavDistanceField.Unreachable
                    && !IsDirectedEdgeBanned(origin, onward, field, blocked, _decisionCounter, route)
                    && IsHullAndFloorSafe(bot, origin, onward, mins, maxs, field, features))
                {
                    _detourPoint = onward;
                    _detourStartOrigin = origin;
                    route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                    route.TryResolveSpanIndex(onward, out _detourTargetSpanIdx);
                    if (_waitingForForcedSuccessorProgress)
                        _prevDetourDistSq = (origin - onward).LengthSquared();
                    _stepsRemaining = DetourMaxSteps;
                    _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                    detourPoint = onward;
                    return true;
                }

                _active = false;
                _activeIsBacktrack = false;
                _stepsRemaining = 0;
                _cooldown = DetourCooldownSteps;
                _anchor = origin;
                _stagnantCount = 0;
                if (bot.OnGround && _banGuardCooldown <= 0 && hasFiniteGeo)
                {
                    int bIdx = FindBannedNormalRouteEdgeIndex(origin, route, field, blocked, _decisionCounter, plannedCorridor);
                    if (bIdx >= 0 && TryRedirectOffBannedEdge(bIdx, bot, field, route, realGoal, blocked, features, out detourPoint))
                    {
                        _banGuardConsecutiveSteps = 1;
                        return true;
                    }
                }
                return false;
            }

            if (_stepsRemaining <= 0 || reachedDetour || dzDetour > BotNavigation.JumpStepHeight * 1.5f)
            {
                // If this detour failed to produce meaningful distance reduction, ban its layer-specific edge for 256 decisions.
                bool improvedAfterDetour = hasFiniteGeo && rawDist < _detourStartDist - ProgressEpsilon;
                if (!improvedAfterDetour)
                {
                    RecordBlocked(_detourStartOrigin, _detourPoint, field, enforceOnResume: true, route: route,
                        explicitFromSpan: _detourStartSpanIdx, explicitToSpan: _detourTargetSpanIdx);
                    blocked = _blockedRing.AsSpan(0, _blockedCount);
                    if (!_activeIsBreadcrumbBacktrack)
                        _failedLocalEscapes++;
                }
                _active = false;
                _activeIsBacktrack = false;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _hasPendingBreadcrumbOnward = false;
                _stepsRemaining = 0;
                _cooldown = DetourCooldownSteps;
                _anchor = origin;
                _stagnantCount = 0;

                // Enforce directed-edge bans immediately on detour completion so resuming normal corridor
                // following cannot step straight back into a failed detour edge during its 256-decision window.
                if (bot.OnGround && _banGuardCooldown <= 0 && hasFiniteGeo)
                {
                    int bIdx = FindBannedNormalRouteEdgeIndex(origin, route, field, blocked, _decisionCounter, plannedCorridor);
                    if (bIdx >= 0 && TryRedirectOffBannedEdge(bIdx, bot, field, route, realGoal, blocked, features, out detourPoint))
                    {
                        _banGuardConsecutiveSteps = 1;
                        return true;
                    }
                }
                return false;
            }

            detourPoint = _detourPoint;
            return true;
        }

        if (!madeProgress)
            _noProgressCount++;

        if (_cooldown > 0)
            _cooldown--;
        if (_banGuardCooldown > 0)
            _banGuardCooldown--;

        if ((origin - _anchor).LengthSquared() <= StagnantRadius * StagnantRadius)
        {
            _stagnantCount++;
        }
        else
        {
            _anchor = origin;
            _stagnantCount = 0;
        }

        if ((origin - _loopAnchor).LengthSquared() <= LoopConfinementRadius * LoopConfinementRadius)
        {
            _loopSteps++;
        }
        else
        {
            _loopAnchor = origin;
            _loopSteps = 0;
        }

        // Priority 1 (Wave 11 R2): when the current span is unreachable, pick a nearby physically reachable safe span first.
        if (_cooldown <= 0 && !hasFiniteGeo && _unreachableCount >= UnreachableRecoveryThreshold)
        {
            if (TrySelectNearbyReachableSafeSpan(bot, field, route, blocked, _decisionCounter, features,
                    out Vector3 rescuePt))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = false;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _hasPendingBreadcrumbOnward = false;
                _detourPoint = rescuePt;
                _detourStartOrigin = origin;
                route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                route.TryResolveSpanIndex(rescuePt, out _detourTargetSpanIdx);
                _stepsRemaining = DetourMaxSteps;
                _detourStartDist = curDist;
                _unreachableCount = 0;
                _stagnantCount = 0;
                _anchor = origin;
                _unreachableRecoveryTriggers++;
                detourPoint = rescuePt;
                return true;
            }
            _unreachableCount = UnreachableRecoveryThreshold / 2;
        }

        // Priority 2 (Wave 11 R2): after 2 failed local escapes, navigate back to the latest reachable breadcrumb
        // that has an alternative onward route once genuinely stagnant (>= StagnantThreshold) or on Tier-2 trigger,
        // giving the bot a full recovery window after each backtrack instead of thrashing every cooldown.
        bool breadcrumbDue = _cooldown <= 0
            && _failedLocalEscapes >= FailedLocalEscapesBeforeBreadcrumb
            && _stagnantCount >= StagnantThreshold;

        // Priority 3 (Wave 10 F2 + Wave 11 R2 + Wave 16 F2): after 128 decisions without 24-qu genuine route
        // improvement, trigger on EITHER local confinement (>= 64 decisions inside 224 qu) OR repeated span loops.
        // Keep the full 128-decision window so a first Tier-2 escape has time to route around obstacles before
        // escalating to a 2nd repeated loop detection without 96u net progress.
        float dropAboveGoal = origin.Z - realGoal.Z;
        float dropCostAllowance = dropAboveGoal > BotNavigation.StepHeight
            ? NavDistanceField.DropEdgeCost(dropAboveGoal)
            : 0f;
        bool verticalStopDrop = stopAtGoal && hasFiniteGeo
            && dropAboveGoal > BotNavigation.JumpStepHeight * 2f
            && rawDist < dropAboveGoal + dropCostAllowance;
        bool nearStopGoal = stopAtGoal && hasFiniteGeo && rawDist <= 144f;
        bool spanLoopTriggered = !verticalStopDrop && (!stopAtGoal || bot.OnGround) && _spanLoopRevisits >= SpanLoopRevisitThreshold;
        bool tier2Due = _cooldown <= 0
            && _noProgressCount >= NoProgressBacktrackThreshold
            && (_loopSteps >= LoopConfinementThreshold || spanLoopTriggered);

        if (breadcrumbDue || tier2Due)
        {
            if (tier2Due && spanLoopTriggered)
            {
                _spanLoopDetections++;
                _loopDetectionsWithoutNetProgress++;
            }

            // Wave 16 F2: ban the exact failing layer-specific planned edge (fromSpanIdx, toSpanIdx) AND
            // corridor probe; activate hard resume-interception once 2 repeated loop detections (without 96u net
            // progress) or 2 failed local escapes prove the transition is stuck.
            bool enforceBan = (spanLoopTriggered && _loopDetectionsWithoutNetProgress >= LoopDetectionsBeforeForcedSuccessor)
                || _failedLocalEscapes >= FailedLocalEscapesBeforeBreadcrumb;
            BanCurrentFailingRouteEdge(origin, route, field, realGoal, enforceOnResume: enforceBan);
            blocked = _blockedRing.AsSpan(0, _blockedCount);

            // Wave 16 F2: after 2 repeated loop detections without 96u net progress, force selection of a
            // genuinely DIFFERENT verified non-banned successor passing full hull/floor/hurt checks!
            if (tier2Due && spanLoopTriggered
                && _loopDetectionsWithoutNetProgress >= LoopDetectionsBeforeForcedSuccessor
                && TrySelectForcedDistinctSuccessor(bot, field, route, realGoal, blocked, _decisionCounter, features,
                    out Vector3 forcedPos, out int forcedSpanIdx))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = true;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = true;
                _hasPendingBreadcrumbOnward = false;
                _detourPoint = forcedPos;
                _detourStartOrigin = origin;
                route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                _detourTargetSpanIdx = forcedSpanIdx;
                _lastForcedSuccessorSpanIdx = forcedSpanIdx;
                _waitingForForcedSuccessorProgress = true;
                _stalledAfterForcedSuccessor = 0;
                _prevDetourDistSq = (origin - forcedPos).LengthSquared();
                _stepsRemaining = BacktrackDetourMaxSteps;
                _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                _stagnantCount = 0;
                _loopSteps = 0;
                _loopAnchor = origin;
                _noProgressCount = 0;
                _spanLoopRevisits = 0;
                _spanHistoryCount = 0;
                _spanHistoryWriteIdx = 0;
                _anchor = origin;
                _tier2Triggers++;
                _forcedSuccessorTriggers++;
                detourPoint = forcedPos;
                return true;
            }

            // After 2 failed local escapes (or if forced distinct successor found no local non-banned alternative),
            // backtrack to the latest confirmed safe breadcrumb with an alternative onward route!
            if ((_failedLocalEscapes >= FailedLocalEscapesBeforeBreadcrumb
                 || _loopDetectionsWithoutNetProgress >= LoopDetectionsBeforeForcedSuccessor)
                && TrySelectBreadcrumbBacktrack(bot, field, route, realGoal, blocked, _decisionCounter, features,
                    out Vector3 bcPos, out Vector3 onwardPos))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = true;
                _activeIsBreadcrumbBacktrack = true;
                _activeIsForcedSuccessor = false;
                _detourPoint = bcPos;
                _detourStartOrigin = origin;
                route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                route.TryResolveSpanIndex(bcPos, out _detourTargetSpanIdx);
                _pendingBreadcrumbOnward = onwardPos;
                _hasPendingBreadcrumbOnward = true;
                _waitingForForcedSuccessorProgress = true;
                _stalledAfterForcedSuccessor = 0;
                _prevDetourDistSq = (origin - bcPos).LengthSquared();
                _stepsRemaining = BacktrackDetourMaxSteps;
                _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                _stagnantCount = 0;
                _loopSteps = 0;
                _loopAnchor = origin;
                _noProgressCount = 0;
                _loopDetectionsWithoutNetProgress = 0;
                _spanLoopRevisits = 0;
                _spanHistoryCount = 0;
                _spanHistoryWriteIdx = 0;
                _anchor = origin;
                _tier2Triggers++;
                _breadcrumbBacktrackTriggers++;
                detourPoint = bcPos;
                return true;
            }

            if (TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts, blocked, _decisionCounter,
                    backtrackMode: true, out Vector3 backSelected, features)
                || TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts, blocked, _decisionCounter,
                    backtrackMode: false, out backSelected, features))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = true;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _hasPendingBreadcrumbOnward = false;
                _detourPoint = backSelected;
                _detourStartOrigin = origin;
                route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                route.TryResolveSpanIndex(backSelected, out _detourTargetSpanIdx);
                if (_loopDetectionsWithoutNetProgress >= LoopDetectionsBeforeForcedSuccessor)
                {
                    _waitingForForcedSuccessorProgress = true;
                    _stalledAfterForcedSuccessor = 0;
                    _prevDetourDistSq = (origin - backSelected).LengthSquared();
                }
                _stepsRemaining = BacktrackDetourMaxSteps;
                _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                _stagnantCount = 0;
                _loopSteps = 0;
                _loopAnchor = origin;
                _noProgressCount = 0;
                _spanLoopRevisits = 0;
                _spanHistoryCount = 0;
                _spanHistoryWriteIdx = 0;
                _anchor = origin;
                _tier2Triggers++;
                detourPoint = backSelected;
                return true;
            }

            _attempts++;
            _cooldown = Math.Max(_cooldown, DetourCooldownSteps);
            if (tier2Due)
            {
                _spanLoopRevisits = 0;
                _noProgressCount = _loopDetectionsWithoutNetProgress >= 1
                    ? 0
                    : NoProgressBacktrackThreshold - 32;
            }
            else
            {
                _stagnantCount = StagnantThreshold / 2;
            }
            return false;
        }

        // Priority 4: Tier-1 tight-corner local escape.
        if (_cooldown <= 0 && (_stagnantCount >= StagnantThreshold
            || (weaponStalled && _stagnantCount >= 8 && bot.OnGround && !nearStopGoal)))
        {
            if (TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts, blocked, _decisionCounter,
                    backtrackMode: false, out Vector3 selected, features))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = false;
                _activeIsBreadcrumbBacktrack = false;
                _activeIsForcedSuccessor = false;
                _hasPendingBreadcrumbOnward = false;
                _detourPoint = selected;
                _detourStartOrigin = origin;
                route.TryResolveSpanIndex(origin, out _detourStartSpanIdx);
                route.TryResolveSpanIndex(selected, out _detourTargetSpanIdx);
                _stepsRemaining = DetourMaxSteps;
                _detourStartDist = curDist;
                _stagnantCount = 0;
                _anchor = origin;
                _tier1Triggers++;
                detourPoint = selected;
                return true;
            }

            _attempts++;
            _stagnantCount = StagnantThreshold / 2;
        }

        // Directed-edge ban enforcement on normal corridor resumption (Finding #6b):
        // prevent walking back onto an active banned directed edge during the 256-decision ban window
        // without starving higher-priority Unreachable/Breadcrumb/Tier-2/Tier-1 recovery or livelocking.
        if (!nearStopGoal && bot.OnGround && !madeProgress && _banGuardCooldown <= 0 && _blockedCount > 0 && hasFiniteGeo)
        {
            int bIdx = FindBannedNormalRouteEdgeIndex(origin, route, field, blocked, _decisionCounter, plannedCorridor);
            if (bIdx >= 0)
            {
                if (bIdx != _banGuardLastEntryIdx)
                    _banGuardConsecutiveSteps = 0;
                if (_banGuardConsecutiveSteps < MaxBanGuardConsecutiveSteps
                    && TryRedirectOffBannedEdge(bIdx, bot, field, route, realGoal, blocked, features, out detourPoint))
                {
                    _banGuardConsecutiveSteps++;
                    return true;
                }
                _banGuardCooldown = DetourCooldownSteps * 2;
                _banGuardConsecutiveSteps = 0;
                _banGuardLastEntryIdx = -1;
            }
            else
            {
                _banGuardConsecutiveSteps = 0;
                _banGuardLastEntryIdx = -1;
            }
        }

        return false;
    }

    private bool TrySelectBreadcrumbBacktrack(Player bot, NavField field, NavDistanceField? route,
        Vector3 realGoal, ReadOnlySpan<BlockedEntry> blocked, int nowDecision, MapFeatures? features,
        out Vector3 breadcrumbPos, out Vector3 alternativeOnward)
    {
        breadcrumbPos = Vector3.Zero;
        alternativeOnward = Vector3.Zero;
        if (_breadcrumbCount == 0 || route is null)
            return false;

        Vector3 origin = bot.Origin;
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;

        // Scan latest -> oldest distinct safe grounded navigation spans.
        for (int i = _breadcrumbCount - 1; i >= 0; i--)
        {
            ref readonly BreadcrumbEntry bc = ref _breadcrumbs[i];
            Vector3 bcPos = bc.Position;
            Vector3 toBc = bcPos - origin;
            float horizSq = toBc.X * toBc.X + toBc.Y * toBc.Y;
            if (horizSq < 48f * 48f && MathF.Abs(toBc.Z) <= BotNavigation.StepHeight)
                continue;
            if (horizSq > 640f * 640f)
                continue;

            if (route.DistanceAt(bcPos) >= NavDistanceField.Unreachable)
                continue;

            if (IsBreadcrumbTargetBanned(origin, bcPos, field, blocked, nowDecision, route))
                continue;

            if (!IsHullAndFloorSafe(bot, origin, bcPos, mins, maxs, field, features))
                continue;

            if (TryFindAlternativeOnwardFrom(bot, bcPos, origin, field, route, realGoal, blocked, nowDecision,
                    features, out Vector3 onward))
            {
                breadcrumbPos = bcPos;
                alternativeOnward = onward;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindAlternativeOnwardFrom(Player bot, Vector3 fromBc, Vector3 stalledOrigin,
        NavField field, NavDistanceField? route, Vector3 realGoal, ReadOnlySpan<BlockedEntry> blocked,
        int nowDecision, MapFeatures? features, out Vector3 bestOnward)
    {
        bestOnward = Vector3.Zero;
        if (route is null)
            return false;
        Vector3 toStalled = stalledOrigin - fromBc;
        toStalled.Z = 0f;
        Vector3 stalledDir = toStalled.LengthSquared() > 1f ? Vector3.Normalize(toStalled) : Vector3.Zero;

        Vector3 toGoal = route.PointAlongRoute(fromBc, 160f) - fromBc;
        toGoal.Z = 0f;
        float baseYaw = toGoal.LengthSquared() > 1f ? MathF.Atan2(toGoal.Y, toGoal.X) : 0f;

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        float bcDist = route.DistanceAt(fromBc);

        bool found = false;
        float bestScore = float.NegativeInfinity;
        ReadOnlySpan<float> probeDists = stackalloc float[] { 192f, 128f, 256f, 96f };

        for (int bi = 0; bi < BacktrackBearings.Length; bi++)
        {
            float ang = baseYaw + BacktrackBearings[bi];
            var dir = new Vector3(MathF.Cos(ang), MathF.Sin(ang), 0f);

            // Must diverge away from the stalled dead-end we just backtracked from.
            if (stalledDir != Vector3.Zero && (dir.X * stalledDir.X + dir.Y * stalledDir.Y) > 0.65f)
                continue;

            for (int di = 0; di < probeDists.Length; di++)
            {
                float dist = probeDists[di];
                Vector3 candXY = new(fromBc.X + dir.X * dist, fromBc.Y + dir.Y * dist, fromBc.Z);
                if (!TryFindSameLayerStandableSpan(field, candXY, out FloorSpan span, out Vector3 candPos))
                    continue;

                float candDist = route.DistanceAt(candPos);
                if (candDist >= NavDistanceField.Unreachable)
                    continue;

                if (IsDirectedEdgeBanned(fromBc, candPos, field, blocked, nowDecision, route))
                    continue;

                if (!IsHullAndFloorSafe(bot, fromBc, candPos, mins, maxs, field, features))
                    continue;

                float score = 200f;
                if (bcDist < NavDistanceField.Unreachable)
                    score += Math.Clamp((bcDist - candDist) * 0.25f, -150f, 200f);
                if (span.Has(NavContent.Water))
                    score -= 120f;
                score += MathF.Min(span.Clearance, 128) * 0.25f;
                score += dist * 0.25f;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestOnward = candPos;
                    found = true;
                }
            }
        }
        if (found)
            return true;

        // Wave 16 F2: also query NavDistanceField distinct non-banned successors from the breadcrumb span
        // so tight multi-level arenas always find a verified onward replan when available.
        if (route.TryResolveSpanIndex(fromBc, out int bcSpan))
        {
            route.TryResolveSpanIndex(stalledOrigin, out int stalledSpan);
            Span<int> bFrom = stackalloc int[BlockedRingCapacity];
            Span<int> bTo = stackalloc int[BlockedRingCapacity];
            int bCount = 0;
            for (int i = 0; i < blocked.Length && bCount < BlockedRingCapacity; i++)
            {
                ref readonly BlockedEntry b = ref blocked[i];
                if (nowDecision >= b.ExpiresAtDecision || !b.HasSpanIndices) continue;
                bFrom[bCount] = b.FromSpanIdx;
                bTo[bCount] = b.ToSpanIdx;
                bCount++;
            }

            Span<int> candSpans = stackalloc int[12];
            Span<Vector3> candPosArr = stackalloc Vector3[12];
            int n = route.CollectAlternativeSuccessors(bcSpan, stalledSpan, bFrom[..bCount], bTo[..bCount],
                candSpans, candPosArr, maxCellRadius: 7);
            for (int i = 0; i < n; i++)
            {
                Vector3 cPos = candPosArr[i];
                Vector3 cDir = new(cPos.X - fromBc.X, cPos.Y - fromBc.Y, 0f);
                float cLenSq = cDir.LengthSquared();
                if (cLenSq < 48f * 48f) continue;
                if (stalledDir != Vector3.Zero)
                {
                    float align = (cDir.X * stalledDir.X + cDir.Y * stalledDir.Y) / MathF.Sqrt(cLenSq);
                    if (align > 0.75f) continue;
                }
                if (IsDirectedEdgeBanned(fromBc, cPos, field, blocked, nowDecision, route)) continue;
                if (!IsHullAndFloorSafe(bot, fromBc, cPos, mins, maxs, field, features)) continue;
                bestOnward = cPos;
                return true;
            }
        }
        return false;
    }

    private bool TrySelectNearbyReachableSafeSpan(Player bot, NavField field, NavDistanceField route,
        ReadOnlySpan<BlockedEntry> blocked, int nowDecision, MapFeatures? features, out Vector3 rescuePos)
    {
        rescuePos = Vector3.Zero;
        Vector3 origin = bot.Origin;
        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;

        // 1. Check latest-to-oldest safe breadcrumbs first (guaranteed previously visited safe grounded spans).
        for (int i = _breadcrumbCount - 1; i >= 0; i--)
        {
            Vector3 bcPos = _breadcrumbs[i].Position;
            float horizSq = (bcPos.X - origin.X) * (bcPos.X - origin.X) + (bcPos.Y - origin.Y) * (bcPos.Y - origin.Y);
            if (horizSq < 32f * 32f || horizSq > 384f * 384f) continue;
            if (route.DistanceAt(bcPos) >= NavDistanceField.Unreachable) continue;
            if (IsDirectedEdgeBanned(origin, bcPos, field, blocked, nowDecision, route)) continue;
            if (IsHullAndFloorSafe(bot, origin, bcPos, mins, maxs, field, features))
            {
                rescuePos = bcPos;
                return true;
            }
        }

        // 1b. Bounded physical-floor-supported fallback: when standing on a real non-lethal floor whose
        //     NavField column lacks a baked span, snap to the nearest hull-safe, hurt-free finite-route span.
        if (route.TryResolvePhysicalFloorDistance(origin, features, out Vector3 snappedPos, out _)
            && !IsDirectedEdgeBanned(origin, snappedPos, field, blocked, nowDecision, route)
            && IsHullAndFloorSafe(bot, origin, snappedPos, mins, maxs, field, features))
        {
            rescuePos = snappedPos;
            return true;
        }

        // 2. Search nearby concentric rings for the closest physically reachable safe span with a finite onward route.
        bool found = false;
        float bestScore = float.NegativeInfinity;
        Vector3 bestPos = Vector3.Zero;
        const int bearings = 16;

        for (int di = 0; di < UnreachableRescueDistances.Length; di++)
        {
            float dist = UnreachableRescueDistances[di];
            for (int bi = 0; bi < bearings; bi++)
            {
                float ang = bi * (MathF.Tau / bearings);
                Vector3 candXY = new(origin.X + MathF.Cos(ang) * dist, origin.Y + MathF.Sin(ang) * dist, origin.Z);
                if (!TryFindSameLayerStandableSpan(field, candXY, out FloorSpan span, out Vector3 candPos))
                    continue;
                float candDist = route.DistanceAt(candPos);
                if (candDist >= NavDistanceField.Unreachable)
                    continue;
                if (IsDirectedEdgeBanned(origin, candPos, field, blocked, nowDecision, route))
                    continue;
                if (!IsHullAndFloorSafe(bot, origin, candPos, mins, maxs, field, features))
                    continue;

                float score = 600f - dist * 1.2f - MathF.Min(candDist, 4000f) * 0.05f;
                if (span.Has(NavContent.Water))
                    score -= 120f;
                score += MathF.Min(span.Clearance, 128) * 0.25f;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = candPos;
                    found = true;
                }
            }
            if (found)
                break; // accept closest safe reachable ring
        }

        if (!found)
            return false;
        rescuePos = bestPos;
        return true;
    }

    /// <summary>
    /// Select a hull-checked, floor-checked, same-layer standable non-harmful escape waypoint around
    /// <paramref name="bot"/>. Prefers reachable, dry, lower-geodesic-distance cells on the same floor.
    /// </summary>
    public static bool TrySelectEscapeWaypoint(Player bot, NavField field, NavDistanceField? route,
        Vector3 realGoal, int attemptOffset, out Vector3 escapePoint, MapFeatures? features = null)
        => TrySelectEscapeWaypointCore(bot, field, route, realGoal, attemptOffset,
            ReadOnlySpan<BlockedEntry>.Empty, nowDecision: 0, backtrackMode: false, out escapePoint, features);

    private static bool TrySelectEscapeWaypointCore(Player bot, NavField field, NavDistanceField? route,
        Vector3 realGoal, int attemptOffset, ReadOnlySpan<BlockedEntry> blocked, int nowDecision, bool backtrackMode,
        out Vector3 escapePoint, MapFeatures? features)
    {
        escapePoint = Vector3.Zero;
        if (route is null)
            return false;
        Vector3 origin = bot.Origin;
        Vector3 toRef = route.PointAlongRoute(origin, 160f) - origin;
        toRef.Z = 0f;
        if (toRef.LengthSquared() < 16f * 16f)
        {
            toRef = realGoal - origin;
            toRef.Z = 0f;
        }
        float baseYaw = toRef.LengthSquared() > 1f ? MathF.Atan2(toRef.Y, toRef.X) : 0f;
        Vector3 refDir = toRef.LengthSquared() > 1f ? Vector3.Normalize(toRef) : Vector3.UnitX;

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        float originDist = route.DistanceAt(origin);
        bool inWater = bot.WaterLevel > 0;

        bool found = false;
        float bestScore = float.NegativeInfinity;
        Vector3 bestPos = Vector3.Zero;

        ReadOnlySpan<float> bearings = backtrackMode ? BacktrackBearings : EscapeBearings;
        ReadOnlySpan<float> distances = backtrackMode ? BacktrackDistances : EscapeDistances;

        int nBearings = bearings.Length;
        int startIdx = (attemptOffset * 3) % nBearings;
        if (startIdx < 0) startIdx += nBearings;

        for (int bi = 0; bi < nBearings; bi++)
        {
            int idx = (startIdx + bi) % nBearings;
            float ang = baseYaw + bearings[idx];
            var dir = new Vector3(MathF.Cos(ang), MathF.Sin(ang), 0f);

            for (int di = 0; di < distances.Length; di++)
            {
                float dist = distances[di];
                Vector3 candXY = new(origin.X + dir.X * dist, origin.Y + dir.Y * dist, origin.Z);

                if (!TryFindSameLayerStandableSpan(field, candXY, out FloorSpan span, out Vector3 candPos))
                    continue;

                // Wave 11 R2 + audit F6: unconditionally require finite onward NavDistanceField route proof.
                float candDist = route.DistanceAt(candPos);
                if (candDist >= NavDistanceField.Unreachable)
                    continue;

                // Wave 11 R2 + Wave 16 F2: reject failed layer-specific span & directed edges for 256 decisions.
                if (IsDirectedEdgeBanned(origin, candPos, field, blocked, nowDecision, route))
                    continue;

                if (!IsHullAndFloorSafe(bot, origin, candPos, mins, maxs, field, features))
                    continue;

                float score = 0f;
                if (candDist < NavDistanceField.Unreachable)
                {
                    score += backtrackMode ? 400f : 500f;
                    if (originDist < NavDistanceField.Unreachable)
                    {
                        score += backtrackMode
                            ? Math.Clamp((originDist - candDist) * 0.15f, -100f, 150f)
                            : Math.Clamp((originDist - candDist) * 0.5f, -300f, 300f);
                    }
                    else
                    {
                        score += backtrackMode ? 250f : 200f;
                    }

                    // In backtrack mode, reward stepping onto a cell whose outward route diverges from the
                    // stalled heading (an alternate open corridor around the obstacle).
                    if (backtrackMode)
                    {
                        Vector3 nextDir = route.PointAlongRoute(candPos, 160f) - candPos;
                        nextDir.Z = 0f;
                        if (nextDir.LengthSquared() > 16f * 16f)
                        {
                            nextDir = Vector3.Normalize(nextDir);
                            if (nextDir.X * refDir.X + nextDir.Y * refDir.Y < 0.7f)
                                score += 140f;
                        }
                    }
                }

                // Soft penalty for nearby (non-banned) historical failure neighborhoods.
                if (blocked.Length > 0)
                {
                    bool candHasCell = field.TryCell(candPos, out int candCx, out int candCy);
                    for (int k = 0; k < blocked.Length; k++)
                    {
                        ref readonly BlockedEntry b = ref blocked[k];
                        if (nowDecision >= b.ExpiresAtDecision) continue;
                        if ((candPos - b.TargetPoint).LengthSquared() <= 160f * 160f)
                            score -= 200f;
                        if (candHasCell && b.HasCell
                            && Math.Abs(candCx - b.CellX) <= 1 && Math.Abs(candCy - b.CellY) <= 1)
                            score -= 150f;
                    }
                }

                // In backtrack mode, reward open-room / open-corridor candidates with standable neighbors.
                if (backtrackMode)
                {
                    int openNbrs = 0;
                    for (int ni = 0; ni < 4; ni++)
                    {
                        float ox = ni == 0 ? 64f : ni == 1 ? -64f : 0f;
                        float oy = ni == 2 ? 64f : ni == 3 ? -64f : 0f;
                        if (TryFindSameLayerStandableSpan(field, candPos + new Vector3(ox, oy, 0f), out _, out _))
                            openNbrs++;
                    }
                    score += openNbrs * 30f;
                }

                if (inWater && !span.Has(NavContent.Water))
                    score += 180f;
                else if (span.Has(NavContent.Water))
                    score -= 120f;

                score += MathF.Min(span.Clearance, 128) * (backtrackMode ? 0.30f : 0.25f);
                score += dist * (backtrackMode ? 0.55f : 0.35f);
                score -= bi * (backtrackMode ? 10f : 12f);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = candPos;
                    found = true;
                }
            }
        }

        if (!found)
            return false;

        escapePoint = bestPos;
        return true;
    }

    private static bool TryFindSameLayerStandableSpan(NavField field, Vector3 probe,
        out FloorSpan bestSpan, out Vector3 settledPos)
    {
        bestSpan = default;
        settledPos = Vector3.Zero;
        if (!field.TryCell(probe, out int cx, out int cy))
            return false;

        ReadOnlySpan<FloorSpan> col = field.Column(cx, cy);
        float bestDz = float.MaxValue;
        bool found = false;
        for (int i = 0; i < col.Length; i++)
        {
            FloorSpan s = col[i];
            if (!s.Has(NavContent.Standable)) continue;
            if (s.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)) continue;
            float posZ = s.FloorZ + NavDistanceField.OriginAboveFloor;
            float dz = MathF.Abs(posZ - probe.Z);
            if (dz > BotNavigation.JumpStepHeight || dz >= bestDz) continue;
            bestDz = dz;
            bestSpan = s;
            settledPos = new Vector3(probe.X, probe.Y, posZ);
            found = true;
        }
        return found;
    }

    public static bool IsHullAndFloorSafe(Player bot, Vector3 origin, Vector3 candPos,
        Vector3 mins, Vector3 maxs, NavField field, MapFeatures? features = null)
    {
        float horizLen = MathF.Sqrt(
            (candPos.X - origin.X) * (candPos.X - origin.X)
            + (candPos.Y - origin.Y) * (candPos.Y - origin.Y));
        int samples = Math.Max(2, (int)MathF.Ceiling(horizLen / FloorSampleSpacing));

        if (Api.Services is null)
        {
            for (int k = 1; k <= samples; k++)
            {
                float t = k / (float)samples;
                Vector3 p = Vector3.Lerp(origin, candPos, t);
                if (!field.TrySampleBelow(p, out FloorSpan sp)
                    || !sp.Has(NavContent.Standable)
                    || sp.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                    || MathF.Abs(sp.FloorZ + NavDistanceField.OriginAboveFloor - origin.Z) > BotNavigation.JumpStepHeight)
                {
                    return false;
                }
                if (features is not null
                    && (features.TryFind(p, MapFeatureKind.Hurt, out _)
                        || features.OverlapsHurtBox(p + mins, p + maxs)))
                    return false;
            }
            if (features is not null && features.SweptHullOverlapsHurt(origin, candPos, mins, maxs))
                return false;
            return true;
        }

        Vector3 start = origin + new Vector3(0f, 0f, 8f);
        Vector3 end = new(candPos.X, candPos.Y, MathF.Max(origin.Z, candPos.Z) + 8f);

        if (features is not null
            && (features.SweptHullOverlapsHurt(origin, candPos, mins, maxs)
                || features.SweptHullOverlapsHurt(start, end, mins, maxs)))
            return false;

        // Require a clean, unobstructed full-hull sweep (>= 0.999f) so detours never clip walls or corners.
        TraceResult sweep = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        if (sweep.StartSolid)
        {
            start = origin;
            end = new Vector3(candPos.X, candPos.Y, MathF.Max(origin.Z, candPos.Z));
            sweep = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        }
        if (sweep.StartSolid || sweep.AllSolid || sweep.Fraction < HullSweepMinFraction)
            return false;

        // Dense floor + hazard verification every <= 32 qu along the entire candidate segment (including endpoint).
        float prevFloorZ = origin.Z;
        Vector3 lastFloorPos = candPos;
        for (int k = 1; k <= samples; k++)
        {
            float t = k / (float)samples;
            Vector3 c = Vector3.Lerp(start, end, t);

            TraceResult floorTr = Api.Trace.Trace(c, mins, maxs,
                c - new Vector3(0f, 0f, 72f), MoveFilter.NoMonsters, bot);
            if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                return false;
            if ((floorTr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (floorTr.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                return false;

            float sampleZ = floorTr.EndPos.Z;
            if (MathF.Abs(sampleZ - origin.Z) > BotNavigation.JumpStepHeight
                || MathF.Abs(sampleZ - prevFloorZ) > BotNavigation.JumpStepHeight)
                return false;

            // Point-down probe catches sub-hull-width cracks, void gaps, and lava trenches.
            Vector3 ptStart = new(c.X, c.Y, sampleZ);
            TraceResult ptDown = Api.Trace.Trace(ptStart, Vector3.Zero, Vector3.Zero,
                ptStart - new Vector3(0f, 0f, 96f), MoveFilter.NoMonsters, bot);
            if (ptDown.StartSolid || ptDown.AllSolid || ptDown.Fraction >= 1f || ptDown.PlaneNormal.Z <= 0.7f)
                return false;
            if ((ptDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (ptDown.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                return false;
            if (MathF.Abs(ptDown.EndPos.Z + NavDistanceField.OriginAboveFloor - origin.Z) > BotNavigation.JumpStepHeight)
                return false;

            int pcFeet = Api.Trace.PointContents(new Vector3(c.X, c.Y, sampleZ + mins.Z + 4f));
            int pcBody = Api.Trace.PointContents(floorTr.EndPos);
            int pcFloor = Api.Trace.PointContents(ptDown.EndPos + new Vector3(0f, 0f, 4f));
            if (((pcFeet | pcBody | pcFloor) & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
                return false;

            if (features is not null
                && (features.TryFind(c, MapFeatureKind.Hurt, out _)
                    || features.TryFind(floorTr.EndPos, MapFeatureKind.Hurt, out _)
                    || features.TryFind(new Vector3(c.X, c.Y, sampleZ + mins.Z + 8f), MapFeatureKind.Hurt, out _)
                    || features.OverlapsHurtBox(floorTr.EndPos + mins, floorTr.EndPos + maxs)))
            {
                return false;
            }

            if (field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                && MathF.Abs(under.FloorZ + NavDistanceField.OriginAboveFloor - sampleZ) <= BotNavigation.JumpStepHeight)
            {
                if (!under.Has(NavContent.Standable)
                    || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void))
                {
                    return false;
                }
            }
            else if (k == samples)
            {
                // Destination MUST sit on a valid standable non-hazard NavField span; intermediate samples may
                // cross a missing-span column only because full player-hull sweep, hull+point floor traces,
                // liquid/sky checks, and hurt-box overlap checks all passed above.
                return false;
            }

            prevFloorZ = sampleZ;
            lastFloorPos = floorTr.EndPos;
        }

        // Verify destination hull on the physical settled floor (avoids false StartSolid when FloorSpan.FloorZ
        // integer quantization rounds a fractional BSP floor like 28.19 down to 28) is free of overlap/hazards.
        TraceResult destOverlap = Api.Trace.Trace(lastFloorPos, mins, maxs, lastFloorPos, MoveFilter.NoMonsters, bot);
        if (destOverlap.StartSolid || destOverlap.AllSolid)
            return false;
        int destPc = Api.Trace.PointContents(lastFloorPos)
            | Api.Trace.PointContents(new Vector3(lastFloorPos.X, lastFloorPos.Y, lastFloorPos.Z + mins.Z + 4f));
        if ((destPc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;
        if (features is not null
            && (features.TryFind(lastFloorPos, MapFeatureKind.Hurt, out _)
                || features.OverlapsHurtBox(lastFloorPos + mins, lastFloorPos + maxs)))
            return false;
        return true;
    }
}
