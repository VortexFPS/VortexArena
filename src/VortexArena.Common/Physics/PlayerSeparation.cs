using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Common.Physics;

/// <summary>
/// The push-apart and optional high-speed slowdown pass of soft player collision (PORT EXTENSION
/// <c>sv_player_softcollision</c> — the pass-through half is <c>PlayerPhysics.PlayerClipFilter</c>/<see cref="MoveFilter.NoPlayers"/>).
/// With player-vs-player movement clipping off, bodies can overlap; once per server tick — GameWorld.OnEndFrame,
/// after every player has moved — this pass walks the live player pairs and:
/// <list type="bullet">
///   <item>optionally trims a fraction of horizontal speed above running pace once per crossing when
///     <c>sv_player_softcollision_slowdown</c> &gt; 0 (default 0 = off; scaled down for glancing passes,
///     leaving stationary players and jump height untouched);</item>
///   <item>slides overlapping hulls apart POSITIONALLY at <c>sv_player_softcollision_pushspeed</c> (a gentle
///     constant-speed drift, not an impulse) until they rest side by side — the push scales down to exactly
///     the remaining penetration, so there is no oscillation at the contact edge.</item>
/// </list>
/// Both halves are independent (push speed 0 still allows slowdown, and slowdown 0 keeps pure positional push).
/// Displacement is horizontal-only (overlap can never boost anyone vertically) and trace-guarded
/// (<see cref="MoveFilter.NoPlayers"/>) so nobody is squeezed through world geometry. Frozen statues
/// (freezetag) stay put — the free body absorbs the full push. Server-authoritative and unpredicted: the
/// client sees the nudge/trim as a small reconcile error that the existing error smoothing absorbs.
/// </summary>
public static class PlayerSeparation
{
    /// <summary>Total pair separation speed, u/s (cvar <c>sv_player_softcollision_pushspeed</c>, unset →
    /// this). Split evenly across the movable bodies of a pair. 0 disables positional push.</summary>
    public const float DefaultPushSpeed = 250f;

    /// <summary>Fraction of horizontal speed above running pace trimmed once per direct crossing
    /// (cvar <c>sv_player_softcollision_slowdown</c>, default 0 = disabled).</summary>
    public const float DefaultSlowdown = 0f;

    private readonly struct EntityPair : IEquatable<EntityPair>
    {
        public readonly Entity A;
        public readonly Entity B;

        public EntityPair(Entity first, Entity second)
        {
            int cmp = first.Index.CompareTo(second.Index);
            if (cmp == 0)
                cmp = RuntimeHelpers.GetHashCode(first).CompareTo(RuntimeHelpers.GetHashCode(second));
            if (cmp <= 0)
            {
                A = first;
                B = second;
            }
            else
            {
                A = second;
                B = first;
            }
        }

        public bool Equals(EntityPair other) => ReferenceEquals(A, other.A) && ReferenceEquals(B, other.B);
        public override bool Equals(object? obj) => obj is EntityPair other && Equals(other);
        public override int GetHashCode()
            => HashCode.Combine(RuntimeHelpers.GetHashCode(A), RuntimeHelpers.GetHashCode(B));
    }

    private struct CrossingEntry
    {
        public long LastTick;
        public float AppliedCoverageA;
        public float AppliedCoverageB;
    }

    private sealed class CrossingTracker
    {
        public long Tick;
        public readonly Dictionary<EntityPair, CrossingEntry> Active = new();
        public readonly List<EntityPair> Stale = new();

        public void Clear()
        {
            if (Active.Count > 0)
                Active.Clear();
        }
    }

    // Per-world crossing memory keyed by the active engine services so tests and separate worlds never leak
    // crossing state into each other, and entries are reclaimed automatically when a world is collected.
    private static readonly ConditionalWeakTable<IEngineServices, CrossingTracker> Trackers = new();

    /// <summary>Clear tracked active crossings for the current world (e.g. on map/round reset).</summary>
    public static void Reset()
    {
        if (Api.Services is { } services && Trackers.TryGetValue(services, out var tracker))
            tracker.Clear();
    }

    /// <summary>Run one separation and optional slowdown tick over the live roster. <paramref name="players"/>
    /// is the server's client list (players + bots); non-playing entries (spectators, dead, vehicles' transmuted
    /// solids) filter out on the SOLID_SLIDEBOX + FL_CLIENT + alive gate. O(n²) pairs over ≤ tens of players.
    /// <paramref name="relink"/> re-registers a moved body in the area-grid broadphase (SV_LinkEdict —
    /// pass <c>EngineServices.LinkEdict</c>) so post-EndFrame traces see the nudged footprint, not the
    /// pre-nudge one.</summary>
    public static void Run(IReadOnlyList<Entity> players, float dt, Action<Entity>? relink = null)
    {
        if (Api.Services is null || !float.IsFinite(dt) || dt <= 0f)
            return;

        CrossingTracker? tracker = null;
        if (players.Count < 2 || !PlayerPhysics.SoftCollisionEnabledFromCvars())
        {
            if (Trackers.TryGetValue(Api.Services, out tracker))
                tracker.Clear();
            return;
        }

        float speed = PushSpeed();
        float slowdown = Slowdown();
        bool doPush = float.IsFinite(speed) && speed > 0f;
        bool doSlowdown = slowdown > 0f;
        if (!doPush && !doSlowdown)
        {
            if (Trackers.TryGetValue(Api.Services, out tracker))
                tracker.Clear();
            return;
        }

        if (doSlowdown)
        {
            tracker = Trackers.GetOrCreateValue(Api.Services);
            tracker.Tick++;
        }
        else if (Trackers.TryGetValue(Api.Services, out tracker))
        {
            tracker.Clear();
            tracker = null;
        }

        using var _ = Prof.Sample("sim.playersep");
        for (int i = 0; i < players.Count; i++)
        {
            Entity a = players[i];
            if (!Eligible(a)) continue;
            for (int j = i + 1; j < players.Count; j++)
            {
                Entity b = players[j];
                if (!Eligible(b)) continue;
                ProcessPair(a, b, i, j, doPush ? speed : 0f, slowdown, tracker, dt, relink);
            }
        }

        if (tracker is not null && tracker.Active.Count > 0)
        {
            tracker.Stale.Clear();
            foreach (KeyValuePair<EntityPair, CrossingEntry> kv in tracker.Active)
            {
                if (kv.Value.LastTick != tracker.Tick)
                    tracker.Stale.Add(kv.Key);
            }
            for (int k = 0; k < tracker.Stale.Count; k++)
                tracker.Active.Remove(tracker.Stale[k]);
        }
    }

    /// <summary>Unset → <see cref="DefaultPushSpeed"/>; an explicit 0 is honored (pass-through without push).</summary>
    private static float PushSpeed()
    {
        string s = Api.Cvars.GetString("sv_player_softcollision_pushspeed");
        if (s.Length == 0)
            return DefaultPushSpeed;
        float v = Api.Cvars.GetFloat("sv_player_softcollision_pushspeed");
        return float.IsFinite(v) ? v : DefaultPushSpeed;
    }

    /// <summary>Unset/non-finite/<=0 → 0 (disabled); clamped to [0, 1] so velocity never reverses or drops below
    /// running pace.</summary>
    private static float Slowdown()
    {
        string s = Api.Cvars.GetString("sv_player_softcollision_slowdown");
        if (s.Length == 0)
            return DefaultSlowdown;
        float v = Api.Cvars.GetFloat("sv_player_softcollision_slowdown");
        if (!float.IsFinite(v) || v <= 0f)
            return 0f;
        return MathF.Min(v, 1f);
    }

    private static bool Eligible(Entity p)
        => !p.IsFreed && p.Solid == Solid.SlideBox && (p.Flags & EntFlags.Client) != 0
           && p.DeadState == DeadFlag.No;

    private static void ProcessPair(Entity a, Entity b, int i, int j, float speed, float slowdown,
        CrossingTracker? tracker, float dt, Action<Entity>? relink)
    {
        // Hull overlap (STRICT — touching faces don't count, so settled bodies rest adjacent without jitter).
        Vector3 aMin = a.Origin + a.Mins, aMax = a.Origin + a.Maxs;
        Vector3 bMin = b.Origin + b.Mins, bMax = b.Origin + b.Maxs;
        float penX = MathF.Min(aMax.X, bMax.X) - MathF.Max(aMin.X, bMin.X);
        float penY = MathF.Min(aMax.Y, bMax.Y) - MathF.Max(aMin.Y, bMin.Y);
        float penZ = MathF.Min(aMax.Z, bMax.Z) - MathF.Max(aMin.Z, bMin.Z);
        if (penX <= 0f || penY <= 0f || penZ <= 0f)
            return;

        // Evaluate slowdown BEFORE positional push so push speed and slowdown remain completely independent.
        if (tracker is not null && slowdown > 0f)
        {
            var key = new EntityPair(a, b);
            tracker.Active.TryGetValue(key, out CrossingEntry entry);
            entry.LastTick = tracker.Tick;
            if (ReferenceEquals(key.A, a))
            {
                ApplySlowdown(a, b, slowdown, ref entry.AppliedCoverageA);
                ApplySlowdown(b, a, slowdown, ref entry.AppliedCoverageB);
            }
            else
            {
                ApplySlowdown(a, b, slowdown, ref entry.AppliedCoverageB);
                ApplySlowdown(b, a, slowdown, ref entry.AppliedCoverageA);
            }
            tracker.Active[key] = entry;
        }

        if (speed <= 0f)
            return;

        // Push direction: b away from a along the horizontal origin delta (never vertical).
        float dx = b.Origin.X - a.Origin.X, dy = b.Origin.Y - a.Origin.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.25f)
        {
            // Co-axial overlap (telefrag-style): a deterministic pair-keyed direction — the same roster pair
            // always resolves the same way, and no RNG stream advances (the shared Prandom must stay untouched).
            float ang = ((i * 61 + j * 17) & 63) * (MathF.PI / 32f);
            dx = MathF.Cos(ang); dy = MathF.Sin(ang);
        }
        else
        {
            dx /= len; dy /= len;
        }

        // Distance along ±dir until the hulls no longer overlap: the first horizontal axis to clear ends the
        // overlap, so take the min of the per-axis exits (guard the division for near-axis-aligned pushes).
        float need = MathF.Min(
            penX / MathF.Max(MathF.Abs(dx), 1e-4f),
            penY / MathF.Max(MathF.Abs(dy), 1e-4f));

        // This tick's closing budget, capped at the remaining penetration (the ease-out: the final tick moves
        // exactly to contact). Frozen statues stay put — the free body absorbs the full push.
        bool aMoves = !PlayerPhysics.IsFrozen(a), bMoves = !PlayerPhysics.IsFrozen(b);
        if (!aMoves && !bMoves)
            return;
        float step = MathF.Min(speed * dt, need);
        var dir = new Vector3(dx, dy, 0f);
        if (aMoves && bMoves)
        {
            Nudge(a, dir * (-0.5f * step), relink);
            Nudge(b, dir * (0.5f * step), relink);
        }
        else if (aMoves) Nudge(a, dir * -step, relink);
        else Nudge(b, dir * step, relink);
    }

    private static float RunningPace(Entity player)
    {
        MovementParameters scratch = default;
        ref readonly MovementParameters mp = ref MovementParameters.ResolveRef(player, predicted: false, ref scratch);
        float maxSpeed = mp.MaxSpeed > 0f && float.IsFinite(mp.MaxSpeed)
            ? mp.MaxSpeed
            : MovementParameters.Defaults.MaxSpeed;
        float highSpeed = mp.HighSpeed > 0f && float.IsFinite(mp.HighSpeed) ? mp.HighSpeed : 1f;
        return maxSpeed * highSpeed;
    }

    private static void ApplySlowdown(Entity mover, Entity other, float slowdown, ref float appliedCoverage)
    {
        if (PlayerPhysics.IsFrozen(mover))
            return;

        float vx = mover.Velocity.X;
        float vy = mover.Velocity.Y;
        float horizSpeed = MathF.Sqrt(vx * vx + vy * vy);
        if (!float.IsFinite(horizSpeed))
            return;

        float runSpeed = RunningPace(mover);
        if (horizSpeed <= runSpeed)
            return;

        float invSpeed = 1f / horizSpeed;
        float perpX = -vy * invSpeed;
        float perpY = vx * invSpeed;

        float moverCx = mover.Origin.X + 0.5f * (mover.Mins.X + mover.Maxs.X);
        float moverCy = mover.Origin.Y + 0.5f * (mover.Mins.Y + mover.Maxs.Y);
        float otherCx = other.Origin.X + 0.5f * (other.Mins.X + other.Maxs.X);
        float otherCy = other.Origin.Y + 0.5f * (other.Mins.Y + other.Maxs.Y);

        float halfSumX = 0.5f * ((mover.Maxs.X - mover.Mins.X) + (other.Maxs.X - other.Mins.X));
        float halfSumY = 0.5f * ((mover.Maxs.Y - mover.Mins.Y) + (other.Maxs.Y - other.Mins.Y));

        float dPerp = MathF.Abs((otherCx - moverCx) * perpX + (otherCy - moverCy) * perpY);
        float rPerp = halfSumX * MathF.Abs(perpX) + halfSumY * MathF.Abs(perpY);
        float coverage = rPerp > 1e-4f ? System.Math.Clamp(1f - dPerp / rPerp, 0f, 1f) : 1f;
        if (coverage <= appliedCoverage)
            return;

        float oldRemain = 1f - slowdown * appliedCoverage;
        float newRemain = 1f - slowdown * coverage;
        float factor = oldRemain > 1e-6f ? newRemain / oldRemain : 0f;
        float excess = horizSpeed - runSpeed;
        float newSpeed = runSpeed + excess * factor;
        float scale = newSpeed * invSpeed;
        mover.Velocity = new Vector3(vx * scale, vy * scale, mover.Velocity.Z);
        appliedCoverage = coverage;
    }

    /// <summary>Trace-guarded positional slide: world/movers block (endpos short of the wall), other players
    /// don't (<see cref="MoveFilter.NoPlayers"/> — a third body must not wedge the push). A start-solid body
    /// (embedded in world geometry) is left for NudgeOutOfSolid on its next move.</summary>
    private static void Nudge(Entity p, Vector3 delta, Action<Entity>? relink)
    {
        TraceResult tr = Api.Trace.Trace(p.Origin, p.Mins, p.Maxs, p.Origin + delta, MoveFilter.NoPlayers, p);
        if (tr.StartSolid)
            return;
        p.Origin = tr.EndPos;
        relink?.Invoke(p);
    }
}
