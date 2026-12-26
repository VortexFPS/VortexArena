using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Shared live + training hull-safe same-layer stagnant escape detour and blocked-edge backtrack recovery
/// (Wave 9 + Wave 10 F2).
///
/// <para>Operates in two tiers without ever rebasing objective <c>Target</c>, <c>Distance</c>,
/// <c>PrevPotential</c>, or episode <c>BestPotential</c>:</para>
/// <list type="bullet">
///   <item><b>Tier 1 (tight-corner unstick, &gt;= <see cref="StagnantThreshold"/> decisions):</b> when a bot
///     remains within <see cref="StagnantRadius"/> without geodesic best-distance progress, selects a
///     hull-checked, floor-checked, <c>OverlapsHurtBox</c>-checked same-layer escape waypoint.</item>
///   <item><b>Tier 2 (blocked-edge backtrack &amp; repath, &gt;= <see cref="NoProgressBacktrackThreshold"/> decisions):</b>
///     when a bot spends &gt;= 128 decisions without reducing geodesic best distance (including wider corridor
///     or jump-pad loops), records the failing edge/cell in a fixed ring buffer and selects a hull/floor/hurt-verified
///     backtracking / alternate open-corridor escape waypoint that avoids previously blocked directions.</item>
/// </list>
/// </summary>
public sealed class NeuralStagnantDetour
{
    /// <summary>Consecutive tight-radius stagnant decisions (~4.25 s at 16 Hz) before triggering a corner unstick.</summary>
    public const int StagnantThreshold = 68;

    /// <summary>Consecutive no-best-distance-progress decisions (~8.0 s at 16 Hz) before triggering blocked-edge backtrack recovery.</summary>
    public const int NoProgressBacktrackThreshold = 128;

    /// <summary>Net displacement radius (qu) considered tight-radius stagnant when best distance has not improved.</summary>
    public const float StagnantRadius = 32f;

    /// <summary>
    /// Local loop confinement radius (qu) and minimum confined decisions required before Tier-2 backtrack fires,
    /// ensuring bots genuinely trapped in a corner/alcove/corridor loop backtrack while healthy bots sprinting
    /// across the map to recover from a drop are never sabotaged mid-climb.
    /// </summary>
    public const float LoopConfinementRadius = 224f;
    public const int LoopConfinementThreshold = 64;

    /// <summary>Minimum geodesic best-distance improvement (qu) that resets stagnation and no-progress counters.</summary>
    public const float ProgressEpsilon = 24f;

    /// <summary>Maximum decisions a Tier-1 corner escape detour remains active (~1.75 s at 16 Hz).</summary>
    public const int DetourMaxSteps = 28;

    /// <summary>Maximum decisions a Tier-2 blocked-edge backtrack detour remains active (~2.75 s at 16 Hz).</summary>
    public const int BacktrackDetourMaxSteps = 44;

    /// <summary>Cooldown decisions after a detour completes before another may trigger.</summary>
    public const int DetourCooldownSteps = 16;

    /// <summary>Fixed capacity of the zero-allocation blocked cell/heading ring buffer.</summary>
    public const int BlockedRingCapacity = 16;

    /// <summary>Single-decision displacement (qu) treated as a warp/pad/teleport transit that clears active detours.</summary>
    public const float TransitDisplacementThreshold = 128f;

    /// <summary>Maximum horizontal spacing (qu) between dense floor/hazard probes along a candidate detour path.</summary>
    public const float FloorSampleSpacing = 32f;

    /// <summary>Minimum unobstructed hull sweep fraction required to accept a candidate escape detour.</summary>
    public const float HullSweepMinFraction = 0.999f;

    private struct BlockedEntry
    {
        public Vector3 Origin;
        public Vector3 TargetPoint;
        public Vector3 Heading;
        public int CellX;
        public int CellY;
        public bool HasCell;
    }

    // Bearing offsets (radians) ordered to break out of corners sideways/backwards before trying straight ahead.
    private static readonly float[] EscapeBearings =
    {
        MathF.PI * 0.5f, -MathF.PI * 0.5f,
        MathF.PI * 0.75f, -MathF.PI * 0.75f,
        MathF.PI * 0.333f, -MathF.PI * 0.333f,
        MathF.PI,
        MathF.PI * 0.85f, -MathF.PI * 0.85f,
        MathF.PI * 0.2f, -MathF.PI * 0.2f,
        0f,
    };

    private static readonly float[] EscapeDistances = { 160f, 112f, 224f, 80f, 64f };

    // Backtrack bearings prioritize backing cleanly out of dead-end alcoves/loops before considering forward headings.
    private static readonly float[] BacktrackBearings =
    {
        MathF.PI,
        MathF.PI * 0.75f, -MathF.PI * 0.75f,
        MathF.PI * 0.625f, -MathF.PI * 0.625f,
        MathF.PI * 0.5f, -MathF.PI * 0.5f,
        MathF.PI * 0.875f, -MathF.PI * 0.875f,
        MathF.PI * 0.375f, -MathF.PI * 0.375f,
        MathF.PI * 0.25f, -MathF.PI * 0.25f,
        MathF.PI * 0.125f, -MathF.PI * 0.125f,
        0f,
    };

    private static readonly float[] BacktrackDistances = { 320f, 256f, 192f, 128f, 96f };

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
    private int _stagnantCount;
    private int _noProgressCount;
    private int _cooldown;
    private int _attempts;

    private bool _active;
    private bool _activeIsBacktrack;
    private Vector3 _detourPoint;
    private Vector3 _detourStartOrigin;
    private int _stepsRemaining;
    private float _detourStartDist;

    private readonly BlockedEntry[] _blockedRing = new BlockedEntry[BlockedRingCapacity];
    private int _blockedCount;
    private int _blockedWriteIdx;

    /// <summary>True while a temporary escape or backtrack detour waypoint is active.</summary>
    public bool IsActive => _active;

    /// <summary>True while the active detour is a Tier-2 blocked-edge backtrack escape.</summary>
    public bool IsBacktrackActive => _active && _activeIsBacktrack;

    /// <summary>Active temporary escape waypoint (valid when <see cref="IsActive"/> is true).</summary>
    public Vector3 DetourPoint => _detourPoint;

    /// <summary>Current consecutive tight-radius stagnant decision count (for tests).</summary>
    public int StagnantDecisions => _stagnantCount;

    /// <summary>Current consecutive decisions without best-distance progress (for tests).</summary>
    public int NoProgressDecisions => _noProgressCount;

    /// <summary>Number of blocked/failed edge entries recorded in the ring buffer (for tests).</summary>
    public int BlockedEntryCount => _blockedCount;

    /// <summary>Reset all stagnation, blocked-edge memory, and detour state on episode start or legitimate leg advance.</summary>
    public void Reset(Vector3 origin, float initialDist = float.MaxValue, float? lastTeleportTime = null,
        int? jumpPadCount = null)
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
        _stagnantCount = 0;
        _noProgressCount = 0;
        _cooldown = 0;
        _attempts = 0;
        _active = false;
        _activeIsBacktrack = false;
        _detourPoint = Vector3.Zero;
        _detourStartOrigin = origin;
        _stepsRemaining = 0;
        _detourStartDist = float.MaxValue;
        _blockedCount = 0;
        _blockedWriteIdx = 0;
    }

    /// <summary>Clear only active detour state without rebasing best distance.</summary>
    public void ClearActive()
    {
        _active = false;
        _activeIsBacktrack = false;
        _stepsRemaining = 0;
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
    {
        corridorNear = detourPoint;
        corridorFar = route is not null ? route.PointAlongRoute(detourPoint, 320f) : realGoal;
        if (ribbonPoints is { Length: > 0 })
        {
            ribbonPoints[0] = detourPoint;
            if (ribbonHazards is { Length: > 0 })
            {
                ribbonHazards[0] = field is not null && field.TrySampleBelow(detourPoint, out FloorSpan ds)
                    ? NavField.HazardScore(ds)
                    : 0f;
            }
        }
    }

    private void RecordBlocked(Vector3 fromOrigin, Vector3 failedTarget, NavField field)
    {
        Vector3 delta = failedTarget - fromOrigin;
        delta.Z = 0f;
        float lenSq = delta.LengthSquared();
        Vector3 heading = lenSq > 1f ? delta / MathF.Sqrt(lenSq) : Vector3.Zero;
        bool hasCell = field.TryCell(failedTarget, out int cx, out int cy);

        // Deduplicate against the most recent entry so one stuck spot never floods the ring buffer.
        if (_blockedCount > 0)
        {
            int lastIdx = (_blockedWriteIdx - 1 + BlockedRingCapacity) % BlockedRingCapacity;
            ref readonly BlockedEntry prev = ref _blockedRing[lastIdx];
            bool sameArea = (fromOrigin - prev.Origin).LengthSquared() <= 48f * 48f;
            bool sameCell = hasCell && prev.HasCell && cx == prev.CellX && cy == prev.CellY;
            bool sameHeading = heading != Vector3.Zero && prev.Heading != Vector3.Zero
                && (heading.X * prev.Heading.X + heading.Y * prev.Heading.Y) > 0.92f;
            if (sameArea && (sameCell || sameHeading))
                return;
        }

        _blockedRing[_blockedWriteIdx] = new BlockedEntry
        {
            Origin = fromOrigin,
            TargetPoint = failedTarget,
            Heading = heading,
            CellX = cx,
            CellY = cy,
            HasCell = hasCell,
        };
        _blockedWriteIdx = (_blockedWriteIdx + 1) % BlockedRingCapacity;
        if (_blockedCount < BlockedRingCapacity)
            _blockedCount++;
    }

    /// <summary>
    /// Advance stagnation tracking by one decision and return true with a hull-checked, floor-checked,
    /// same-layer escape or blocked-edge backtrack waypoint whenever a temporary detour is active.
    /// </summary>
    public bool Update(Player bot, NavField? field, NavDistanceField? route, Vector3 realGoal,
        bool enabled, out Vector3 detourPoint, MapFeatures? features = null)
    {
        detourPoint = Vector3.Zero;
        if (!enabled || bot.IsDead || bot.Health <= 0f || field is null)
        {
            _active = false;
            _activeIsBacktrack = false;
            _stepsRemaining = 0;
            _hasPrevOrigin = false;
            _teleportTimePrimed = false;
            _jumpPadCountPrimed = false;
            return false;
        }

        Vector3 origin = bot.Origin;
        float rawDist = route is not null ? route.DistanceAt(origin) : NavDistanceField.Unreachable;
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
                if (!_hasFiniteBestDist || rawDist < _bestDist - ProgressEpsilon)
                {
                    _bestDist = rawDist;
                    _hasFiniteBestDist = true;
                    _noProgressCount = 0;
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
            return false;
        }

        // Real best-distance progress resets both tight-radius stagnation and long no-progress tracking.
        // CRITICAL: Never let a transient unreachable Euclidean fallback (e.g. mid-jump over a wall)
        // poison _bestDist below the real geodesic route length!
        bool madeProgress = false;
        if (hasFiniteGeo)
        {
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
        else if (!_hasFiniteBestDist && euclidDist < _bestDist - ProgressEpsilon)
        {
            _bestDist = euclidDist;
            madeProgress = true;
        }

        if (madeProgress)
        {
            _anchor = origin;
            _loopAnchor = origin;
            _stagnantCount = 0;
            _loopSteps = 0;
            _noProgressCount = 0;
            if (_active && hasFiniteGeo && rawDist < _detourStartDist - 48f)
            {
                _active = false;
                _activeIsBacktrack = false;
                _stepsRemaining = 0;
                _cooldown = DetourCooldownSteps;
            }
        }

        if (_active)
        {
            _stepsRemaining--;
            float toDetourSq = (origin - _detourPoint).LengthSquared();
            float dzDetour = MathF.Abs(origin.Z - _detourPoint.Z);
            if (_stepsRemaining <= 0 || toDetourSq <= 48f * 48f || dzDetour > BotNavigation.JumpStepHeight * 1.5f)
            {
                // If this detour failed to produce meaningful distance reduction, remember its cell/heading as blocked.
                bool improvedAfterDetour = hasFiniteGeo && rawDist < _detourStartDist - ProgressEpsilon;
                if (!improvedAfterDetour)
                    RecordBlocked(_detourStartOrigin, _detourPoint, field);
                _active = false;
                _activeIsBacktrack = false;
                _stepsRemaining = 0;
                _cooldown = DetourCooldownSteps;
                _anchor = origin;
                _stagnantCount = 0;
                return false;
            }

            detourPoint = _detourPoint;
            return true;
        }

        if (!madeProgress)
            _noProgressCount++;

        if (_cooldown > 0)
            _cooldown--;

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

        if (_cooldown <= 0 && _noProgressCount >= NoProgressBacktrackThreshold
            && _loopSteps >= LoopConfinementThreshold)
        {
            // Record the failing corridor direction from origin so backtrack recovery steers away from it.
            Vector3 failingProbe = route is not null ? route.PointAlongRoute(origin, 160f) : realGoal;
            Vector3 failingDelta = failingProbe - origin;
            if (failingDelta.X * failingDelta.X + failingDelta.Y * failingDelta.Y < 16f * 16f)
                failingProbe = realGoal;
            RecordBlocked(origin, failingProbe, field);

            ReadOnlySpan<BlockedEntry> blocked = _blockedRing.AsSpan(0, _blockedCount);
            if (TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts, blocked, backtrackMode: true,
                    out Vector3 backSelected, features)
                || TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts, blocked, backtrackMode: false,
                    out backSelected, features))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = true;
                _detourPoint = backSelected;
                _detourStartOrigin = origin;
                _stepsRemaining = BacktrackDetourMaxSteps;
                _detourStartDist = hasFiniteGeo ? rawDist : curDist;
                _stagnantCount = 0;
                _loopSteps = 0;
                _loopAnchor = origin;
                // Give a full fresh window after backtracking so the bot has time to traverse the
                // alternate corridor and overtake its prior geodesic _bestDist without premature re-triggers.
                _noProgressCount = 0;
                _anchor = origin;
                detourPoint = backSelected;
                return true;
            }

            _attempts++;
            _noProgressCount = NoProgressBacktrackThreshold - 32;
            return false;
        }

        if (_cooldown <= 0 && _stagnantCount >= StagnantThreshold)
        {
            ReadOnlySpan<BlockedEntry> blocked = _blockedRing.AsSpan(0, _blockedCount);
            if (TrySelectEscapeWaypointCore(bot, field, route, realGoal, _attempts, blocked, backtrackMode: false,
                    out Vector3 selected, features))
            {
                _attempts++;
                _active = true;
                _activeIsBacktrack = false;
                _detourPoint = selected;
                _detourStartOrigin = origin;
                _stepsRemaining = DetourMaxSteps;
                _detourStartDist = curDist;
                _stagnantCount = 0;
                _anchor = origin;
                detourPoint = selected;
                return true;
            }

            _attempts++;
            _stagnantCount = StagnantThreshold / 2;
        }

        return false;
    }

    /// <summary>
    /// Select a hull-checked, floor-checked, same-layer standable non-harmful escape waypoint around
    /// <paramref name="bot"/>. Prefers reachable, dry, lower-geodesic-distance cells on the same floor.
    /// </summary>
    public static bool TrySelectEscapeWaypoint(Player bot, NavField field, NavDistanceField? route,
        Vector3 realGoal, int attemptOffset, out Vector3 escapePoint, MapFeatures? features = null)
        => TrySelectEscapeWaypointCore(bot, field, route, realGoal, attemptOffset,
            ReadOnlySpan<BlockedEntry>.Empty, backtrackMode: false, out escapePoint, features);

    private static bool TrySelectEscapeWaypointCore(Player bot, NavField field, NavDistanceField? route,
        Vector3 realGoal, int attemptOffset, ReadOnlySpan<BlockedEntry> blocked, bool backtrackMode,
        out Vector3 escapePoint, MapFeatures? features)
    {
        escapePoint = Vector3.Zero;
        Vector3 origin = bot.Origin;
        Vector3 toRef = route is not null ? route.PointAlongRoute(origin, 160f) - origin : realGoal - origin;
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
        float originDist = route is not null ? route.DistanceAt(origin) : NavDistanceField.Unreachable;
        bool inWater = bot.WaterLevel > 0;

        bool found = false;
        float bestScore = float.NegativeInfinity;
        Vector3 bestPos = Vector3.Zero;

        float[] bearings = backtrackMode ? BacktrackBearings : EscapeBearings;
        float[] distances = backtrackMode ? BacktrackDistances : EscapeDistances;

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

                if (!IsHullAndFloorSafe(bot, origin, candPos, mins, maxs, field, features))
                    continue;

                float score = 0f;
                float candDist = route is not null ? route.DistanceAt(candPos) : NavDistanceField.Unreachable;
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
                    if (backtrackMode && route is not null)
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
                else
                {
                    score -= 100f;
                }

                // Penalize directions and cells that previously failed to reduce distance or hit a wall.
                if (blocked.Length > 0)
                {
                    bool candHasCell = field.TryCell(candPos, out int candCx, out int candCy);
                    for (int k = 0; k < blocked.Length; k++)
                    {
                        ref readonly BlockedEntry b = ref blocked[k];
                        if ((candPos - b.TargetPoint).LengthSquared() <= 96f * 96f)
                            score -= 450f;
                        if (candHasCell && b.HasCell
                            && Math.Abs(candCx - b.CellX) <= 1 && Math.Abs(candCy - b.CellY) <= 1)
                            score -= 250f;
                        if (b.Heading != Vector3.Zero
                            && (origin - b.Origin).LengthSquared() <= 192f * 192f)
                        {
                            float align = dir.X * b.Heading.X + dir.Y * b.Heading.Y;
                            if (align > 0.65f)
                                score -= 500f * align;
                        }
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
        for (int k = 1; k <= samples; k++)
        {
            float t = k / (float)samples;
            Vector3 c = Vector3.Lerp(start, end, t);

            TraceResult floorTr = Api.Trace.Trace(c, mins, maxs,
                c - new Vector3(0f, 0f, 72f), MoveFilter.NoMonsters, bot);
            if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                return false;
            if ((floorTr.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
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
            if ((ptDown.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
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

            if (!field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                || !under.Has(NavContent.Standable)
                || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void)
                || MathF.Abs(under.FloorZ + NavDistanceField.OriginAboveFloor - sampleZ) > BotNavigation.JumpStepHeight)
            {
                return false;
            }

            prevFloorZ = sampleZ;
        }

        // Verify destination hull itself is completely free of solid overlap and hazards.
        TraceResult destOverlap = Api.Trace.Trace(candPos, mins, maxs, candPos, MoveFilter.NoMonsters, bot);
        if (destOverlap.StartSolid || destOverlap.AllSolid)
            return false;
        int destPc = Api.Trace.PointContents(candPos)
            | Api.Trace.PointContents(new Vector3(candPos.X, candPos.Y, candPos.Z + mins.Z + 4f));
        if ((destPc & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0)
            return false;
        if (features is not null
            && (features.TryFind(candPos, MapFeatureKind.Hurt, out _)
                || features.OverlapsHurtBox(candPos + mins, candPos + maxs)))
            return false;
        return true;
    }
}
