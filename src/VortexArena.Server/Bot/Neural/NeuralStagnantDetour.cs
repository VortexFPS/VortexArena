using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// Shared live + training hull-safe same-layer stagnant escape detour (Wave 9).
///
/// <para>When a bot on a traversal objective (<c>S6</c>, <c>S9</c>, <c>S11</c>, or live match play) spends
/// <see cref="StagnantThreshold"/> consecutive decisions with net displacement <c>&lt;= 32 qu</c> and no
/// geodesic best-distance progress, selects a hull-checked, floor-checked, same-layer temporary escape
/// waypoint to pull the bot cleanly out of geometry corners, water edges, or wrong-layer dead ends.</para>
///
/// <para><b>Reward invariant:</b> callers apply the temporary detour strictly to the transient
/// <see cref="MoveIntent"/> passed to the policy — never rebasing <c>Target</c>, <c>Distance</c>,
/// <c>PrevPotential</c>, or episode <c>BestPotential</c> — so stalling never farms duplicate progress reward.</para>
/// </summary>
internal sealed class NeuralStagnantDetour
{
    /// <summary>Consecutive stagnant decisions (~4.25 s at 16 Hz) before triggering an escape detour.</summary>
    public const int StagnantThreshold = 68;

    /// <summary>Net displacement radius (qu) considered stagnant when best distance has not improved.</summary>
    public const float StagnantRadius = 32f;

    /// <summary>Minimum geodesic best-distance improvement (qu) that resets stagnation.</summary>
    public const float ProgressEpsilon = 24f;

    /// <summary>Maximum decisions a single temporary escape detour remains active (~1.75 s at 16 Hz).</summary>
    public const int DetourMaxSteps = 28;

    /// <summary>Cooldown decisions after a detour completes before another may trigger.</summary>
    public const int DetourCooldownSteps = 16;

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

    private Vector3 _anchor;
    private bool _anchorPrimed;
    private float _bestDist = float.MaxValue;
    private int _stagnantCount;
    private int _cooldown;
    private int _attempts;

    private bool _active;
    private Vector3 _detourPoint;
    private int _stepsRemaining;
    private float _detourStartDist;

    /// <summary>True while a temporary escape detour waypoint is active.</summary>
    public bool IsActive => _active;

    /// <summary>Active temporary escape waypoint (valid when <see cref="IsActive"/> is true).</summary>
    public Vector3 DetourPoint => _detourPoint;

    /// <summary>Current consecutive stagnant decision count (for tests).</summary>
    public int StagnantDecisions => _stagnantCount;

    /// <summary>Reset all stagnation and detour state on episode start or legitimate leg advance.</summary>
    public void Reset(Vector3 origin, float initialDist = float.MaxValue)
    {
        _anchor = origin;
        _anchorPrimed = true;
        _bestDist = float.IsFinite(initialDist) ? initialDist : float.MaxValue;
        _stagnantCount = 0;
        _cooldown = 0;
        _attempts = 0;
        _active = false;
        _detourPoint = Vector3.Zero;
        _stepsRemaining = 0;
        _detourStartDist = float.MaxValue;
    }

    /// <summary>Clear only active detour state without rebasing best distance.</summary>
    public void ClearActive()
    {
        _active = false;
        _stepsRemaining = 0;
    }

    /// <summary>
    /// Advance stagnation tracking by one decision and return true with a hull-checked, floor-checked,
    /// same-layer escape waypoint whenever a temporary detour is active.
    /// </summary>
    public bool Update(Player bot, NavField? field, NavDistanceField? route, Vector3 realGoal,
        bool enabled, out Vector3 detourPoint)
    {
        detourPoint = Vector3.Zero;
        if (!enabled || bot.IsDead || bot.Health <= 0f || field is null)
        {
            _active = false;
            _stepsRemaining = 0;
            return false;
        }

        Vector3 origin = bot.Origin;
        float rawDist = route is not null ? route.DistanceAt(origin) : NavDistanceField.Unreachable;
        float curDist = rawDist < NavDistanceField.Unreachable
            ? rawDist
            : (origin - realGoal).Length() * 1.5f;

        if (!_anchorPrimed)
        {
            _anchor = origin;
            _anchorPrimed = true;
            _bestDist = curDist;
            return false;
        }

        // Real best-distance progress resets stagnation and exits an active detour once clearly unstuck.
        if (curDist < _bestDist - ProgressEpsilon)
        {
            _bestDist = curDist;
            _anchor = origin;
            _stagnantCount = 0;
            if (_active && curDist < _detourStartDist - 48f)
            {
                _active = false;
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
                _active = false;
                _stepsRemaining = 0;
                _cooldown = DetourCooldownSteps;
                _anchor = origin;
                _stagnantCount = 0;
                return false;
            }

            detourPoint = _detourPoint;
            return true;
        }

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

        if (_cooldown <= 0 && _stagnantCount >= StagnantThreshold)
        {
            if (TrySelectEscapeWaypoint(bot, field, route, realGoal, _attempts, out Vector3 selected))
            {
                _attempts++;
                _active = true;
                _detourPoint = selected;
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
        Vector3 realGoal, int attemptOffset, out Vector3 escapePoint)
    {
        escapePoint = Vector3.Zero;
        Vector3 origin = bot.Origin;
        Vector3 toGoal = realGoal - origin;
        toGoal.Z = 0f;
        float baseYaw = toGoal.LengthSquared() > 1f ? MathF.Atan2(toGoal.Y, toGoal.X) : 0f;

        Vector3 mins = bot.Mins != Vector3.Zero ? bot.Mins : SpawnSystem.PlayerMins;
        Vector3 maxs = bot.Maxs != Vector3.Zero ? bot.Maxs : SpawnSystem.PlayerMaxs;
        float originDist = route is not null ? route.DistanceAt(origin) : NavDistanceField.Unreachable;
        bool inWater = bot.WaterLevel > 0;

        bool found = false;
        float bestScore = float.NegativeInfinity;
        Vector3 bestPos = Vector3.Zero;

        int nBearings = EscapeBearings.Length;
        int startIdx = (attemptOffset * 3) % nBearings;
        if (startIdx < 0) startIdx += nBearings;

        for (int bi = 0; bi < nBearings; bi++)
        {
            int idx = (startIdx + bi) % nBearings;
            float ang = baseYaw + EscapeBearings[idx];
            var dir = new Vector3(MathF.Cos(ang), MathF.Sin(ang), 0f);

            for (int di = 0; di < EscapeDistances.Length; di++)
            {
                float dist = EscapeDistances[di];
                Vector3 candXY = new(origin.X + dir.X * dist, origin.Y + dir.Y * dist, origin.Z);

                if (!TryFindSameLayerStandableSpan(field, candXY, out FloorSpan span, out Vector3 candPos))
                    continue;

                if (!IsHullAndFloorSafe(bot, origin, candPos, mins, maxs, field))
                    continue;

                // Score candidate: prioritize reachable route cells, distance reduction, dry ground,
                // decent escape distance, and non-zero lateral break-out angle.
                float score = 0f;
                float candDist = route is not null ? route.DistanceAt(candPos) : NavDistanceField.Unreachable;
                if (candDist < NavDistanceField.Unreachable)
                {
                    score += 500f;
                    if (originDist < NavDistanceField.Unreachable)
                        score += Math.Clamp((originDist - candDist) * 0.5f, -300f, 300f);
                    else
                        score += 200f; // big bonus for escaping an unreachable pocket onto a reachable cell!
                }
                else
                {
                    // Still allow same-layer hull-safe unstick even if route is temporarily unavailable.
                    score -= 100f;
                }

                if (inWater && !span.Has(NavContent.Water))
                    score += 180f;
                else if (span.Has(NavContent.Water))
                    score -= 120f;

                score += MathF.Min(span.Clearance, 128) * 0.25f;
                score += dist * 0.35f;
                // Mild preference for earlier rotated bearings so repeated attempts try distinct directions.
                score -= bi * 12f;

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

    private static bool IsHullAndFloorSafe(Player bot, Vector3 origin, Vector3 candPos,
        Vector3 mins, Vector3 maxs, NavField field)
    {
        if (Api.Services is null)
            return true;

        Vector3 start = origin + new Vector3(0f, 0f, 8f);
        Vector3 end = new(candPos.X, candPos.Y, MathF.Max(origin.Z, candPos.Z) + 8f);

        TraceResult sweep = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        if (sweep.StartSolid)
        {
            start = origin;
            end = new Vector3(candPos.X, candPos.Y, MathF.Max(origin.Z, candPos.Z));
            sweep = Api.Trace.Trace(start, mins, maxs, end, MoveFilter.NoMonsters, bot);
        }
        if (sweep.StartSolid || sweep.AllSolid || sweep.Fraction < 0.95f)
            return false;

        // Verify continuous same-layer standable floor at midpoint and endpoint (no pits/lava/void).
        Span<Vector3> checks = stackalloc Vector3[2];
        checks[0] = (start + end) * 0.5f;
        checks[1] = end;

        for (int i = 0; i < checks.Length; i++)
        {
            Vector3 c = checks[i];
            TraceResult floorTr = Api.Trace.Trace(c, mins, maxs,
                c - new Vector3(0f, 0f, 72f), MoveFilter.NoMonsters, bot);
            if (floorTr.StartSolid || floorTr.AllSolid || floorTr.Fraction >= 1f || floorTr.PlaneNormal.Z <= 0.7f)
                return false;
            if (MathF.Abs(floorTr.EndPos.Z - origin.Z) > BotNavigation.JumpStepHeight)
                return false;
            if (!field.TrySampleBelow(floorTr.EndPos, out FloorSpan under)
                || !under.Has(NavContent.Standable)
                || under.Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void))
            {
                return false;
            }
        }

        // Verify destination hull itself is completely free of solid overlap.
        TraceResult destOverlap = Api.Trace.Trace(candPos, mins, maxs, candPos, MoveFilter.NoMonsters, bot);
        return !destOverlap.StartSolid && !destOverlap.AllSolid;
    }
}
