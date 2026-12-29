using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

public sealed partial class NavDistanceField
{
    // One forward search per strategy pass, shared by all candidates. Transpose the exact
    // reverse graph (including directed transit edges), never assume a drop is reversible.
    // Only the simulation thread uses this workspace. A search advances lazily up to the
    // most distant requested goal, so a local recovery probe needn't flood the map.
    internal sealed class TravelCosts
    {
        private readonly NavDistanceField _view;
        private readonly WarpLinks? _warps;
        private readonly int[] _offset, _dest;
        private readonly float[] _cost;
        private readonly bool[] _settled;
        private readonly FloatMinHeap _open;
        private static readonly ConditionalWeakTable<NavField, TravelCosts> Cache = new();

        private TravelCosts(NavField field, SpanIndex index, WarpLinks? warps)
        {
            _warps = warps;
            int n = index.Total;
            _view = new NavDistanceField(field, index, new float[n], Array.Empty<int>());
            _settled = new bool[n];
            _open = new FloatMinHeap(n / 4);
            _offset = new int[n + 1];
            foreach (int pred in index.EdgePred) _offset[pred]++;
            if (warps != null)
                foreach (var pair in warps.IntoDest)
                    foreach (var link in pair.Value) _offset[link.Source]++;
            for (int i = 1; i <= n; i++) _offset[i] += _offset[i - 1];
            _dest = new int[_offset[n]];
            _cost = new float[_offset[n]];
            for (int i = 0; i < n; i++)
                for (int j = index.EdgeOffset[i]; j < index.EdgeOffset[i + 1]; j++)
                    Add(index.EdgePred[j], i, index.EdgeCost[j]);
            if (warps != null)
                foreach (var pair in warps.IntoDest)
                    foreach (var link in pair.Value) Add(link.Source, pair.Key, link.Cost);
        }

        private void Add(int src, int dest, float cost)
        {
            int slot = --_offset[src];
            _dest[slot] = dest;
            _cost[slot] = cost;
        }

        internal Vector3 StartPosition { get; private set; }

        internal static TravelCosts Begin(NavField field, Vector3 origin, bool airborne = false, MapFeatures? features = null)
        {
            SpanIndex index = GetOrBuildSpanIndex(field);
            _warpCache.TryGetValue(field, out var links);
            if (!Cache.TryGetValue(field, out var search) || search._view._index != index || search._warps != links)
            {
                search = new TravelCosts(field, index, links);
                Cache.AddOrUpdate(field, search);
            }
            search.StartPosition = origin;
            bool found = search._view.TryResolveSpanIndex(origin, out int start);
            if ((!found || search._offset[start] == search._offset[start + 1])
                && field.TryCell(origin, out int cx, out int cy))
            {
                // A standing player can straddle an unbaked cell or an isolated
                // pocket. Admit an adjacent start only after a real support and
                // swept-hull check, with no requirement on distance to a goal.
                // The resolver normally filters against a reverse flood. Here all
                // supported starts are eligible before we start the forward flood.
                for (int i = 0; i < index.Total; ++i)
                    search._view._dist[i] = search._offset[i] < search._offset[i + 1] ? 0 : Unreachable;
                if (search._view.TryFindPhysicalFloorFallbackSpan(origin, cx, cy, features,
                        out int nearby, out Vector3 snapped, out _)
                    || (!airborne && search.TryStepInward(origin, cx, cy, features, out nearby, out snapped))
                    || (!found && airborne && search._view.TryResolveAirborneLandingSpan(origin, cx, cy, features,
                        out nearby, out snapped, out _)))
                {
                    search.StartPosition = snapped;
                    start = nearby;
                    found = true;
                }
            }
            search._view._dist.AsSpan().Fill(Unreachable);
            Array.Clear(search._settled);
            search._open.Clear();
            if (found)
            {
                float initial = Vector3.Distance(origin, search.StartPosition);
                search._view._dist[start] = initial;
                search._open.Enqueue(start, initial);
            }
            return search;
        }

        // A grounded hull can straddle a ledge with no floor under its centre.
        // This is a local entry into the graph only. Require a real walkable contact
        // under the hull, then sweep back onto a supported, connected same-level span.
        private bool TryStepInward(Vector3 origin, int cx, int cy, MapFeatures? features,
            out int span, out Vector3 position)
        {
            span = -1;
            position = origin;
            if (!_view.TryGetMatchingTraceService(out var trace)) return false;
            var contact = trace.Trace(origin + Vector3.UnitZ, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                origin - Vector3.UnitZ * 4, MoveFilter.NoMonsters, LivePlayerTraceMover);
            if (contact.StartSolid || contact.AllSolid || contact.Fraction >= 1
                || contact.PlaneNormal.Z < NavField.MinWalkableSlope
                || (contact.DpHitContents & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0
                || (contact.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0)
                return false;
            var field = _view._field;
            var index = _view._index;
            float best = 80 * 80;
            for (int y = Math.Max(0, cy - 2); y <= Math.Min(cy + 2, field.Height - 1); y++)
            for (int x = Math.Max(0, cx - 2); x <= Math.Min(cx + 2, field.Width - 1); x++)
            {
                var col = field.Column(x, y);
                int first = index.Start[y * field.Width + x];
                for (int i = 0; i < col.Length; i++)
                {
                    int candidate = first + i;
                    if (_offset[candidate] == _offset[candidate + 1] || !col[i].Has(NavContent.Standable)
                        || col[i].Has(NavContent.Lethal | NavContent.Harmful | NavContent.Void)) continue;
                    Vector3 point = new(index.FlatWorldX[candidate], index.FlatWorldY[candidate],
                        index.SettledFloorZ[candidate] + OriginAboveFloor);
                    float d = Vector3.DistanceSquared(point, origin);
                    if (d >= best || MathF.Abs(point.Z - origin.Z) > BotNavigation.StepHeight
                        || !_view.HasPhysicalFloorFallbackClearance(trace, origin, point, features)) continue;
                    best = d;
                    span = candidate;
                    position = point;
                }
            }
            return span >= 0;
        }

        // A clipped stair or moving floor may have no usable graph entry at the
        // actor. Allow a short walk to a verified entry, never a long-range rating
        // through a missing edge. The hull walk checks every step, including drops.
        internal bool CanWalkToEntry(Player bot, Vector3 point, MapFeatures? features)
        {
            if (!bot.OnGround || !_view.TryGetMatchingTraceService(out var trace)
                || !_view.TryResolveSpanIndex(point, out int idx) || _offset[idx] == _offset[idx + 1]
                || MathF.Abs(point.Z - bot.Origin.Z) > BotNavigation.JumpStepHeight) return false;
            Vector3 mins = SpawnSystem.PlayerMins, maxs = SpawnSystem.PlayerMaxs;
            if (SweptHullOverlapsHurtVolume(bot.Origin, point, mins, maxs, features)
                || !BotTracewalk.CanWalk(bot.Origin, point, mins, maxs, ignore: bot,
                    maxWalkDistance: 160, consumeTickBudget: false)) return false;
            for (int i = 1; i <= 5; i++)
            {
                var sample = Vector3.Lerp(bot.Origin, point, i / 5f);
                if ((trace.PointContents(sample + Vector3.UnitZ * (mins.Z + 4))
                    & (SuperContents.Lava | SuperContents.Slime | SuperContents.Sky)) != 0) return false;
            }
            return _view.TryVerifyPhysicalFloorSupport(point, features, out _, out _);
        }

        internal float Distance(Vector3 goal, float maxCost = Unreachable)
        {
            if (!_view.TryResolveSpanIndex(goal, out int target)) return Unreachable;
            var distance = _view._dist;
            while (!_settled[target] && _open.TryDequeue(out int cur, out float d))
            {
                if (d > maxCost)
                {
                    _open.Enqueue(cur, d);
                    return Unreachable;
                }
                if (_settled[cur]) continue;
                _settled[cur] = true;
                for (int e = _offset[cur]; e < _offset[cur + 1]; ++e)
                {
                    int next = _dest[e];
                    float cost = d + _cost[e];
                    if (cost >= distance[next]) continue;
                    distance[next] = cost;
                    _open.Enqueue(next, cost);
                }
            }
            return distance[target];
        }
    }

    // Workers publish only to the immutable request key in a map-local cache, never
    // directly to a brain. A retarget cannot be overwritten by an older completion.
    internal sealed record Lease(int Seed, DistanceCacheStamp Stamp, NavDistanceField Route);
    private sealed class RouteCache
    {
        internal readonly Work[] Slots;
        internal long Clock;
        internal RouteCache(int capacity)
        {
            Slots = new Work[capacity];
            for (int i = 0; i < Slots.Length; i++) Slots[i] = new Work();
        }
    }

    private sealed class Work : IThreadPoolWorkItem
    {
        internal NavField Field = null!;
        internal Vector3 Goal;
        internal int Seed;
        internal bool AllowBlasterClimb;
        internal float WalkStep;
        internal DistanceCacheStamp Stamp;
        internal long LastUsed;
        internal long ReplaceAfter;
        internal volatile Lease? Result;
        internal volatile bool Busy;

        public void Execute()
        {
            try
            {
                var built = BuildCore(Field, Goal, null, null, WalkStep, AllowBlasterClimb);
                built.IsSharedImmutable = true;
                if (TryResolveCacheKey(Field, Goal, out int seed, out var current, out _)
                    && current.Equals(Stamp) && seed == Seed)
                    Result = new Lease(Seed, Stamp, built);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError("Live route build failed: {0}", ex.Message);
            }
            finally { Busy = false; }
        }
    }

    private static readonly ConditionalWeakTable<NavField, RouteCache> LiveCaches = new();

    // A wave sharing one target needs one flood. Keep wandering monsters from evicting
    // active bot routes, and never hand a player route to a walker.
    private static readonly ConditionalWeakTable<NavField, RouteCache> WalkCaches = new();

    /// <summary>
    /// When true, cache misses in <see cref="Request"/> build synchronously on the calling thread instead of
    /// racing against the ThreadPool. Off in production; enabled by deterministic simulation tests.
    /// </summary>
    internal static bool SynchronousRequests;

    internal static Lease? Request(NavField field, Vector3 goal, Lease? previous, bool allowBlasterClimb = false)
        => RequestCore(field, goal, previous, 0, allowBlasterClimb);

    internal static NavDistanceField? RequestWalk(NavField field, Vector3 goal, float step)
        => step > 0 ? RequestCore(field, goal, null, step, false)?.Route : null;

    private static Lease? RequestCore(NavField field, Vector3 goal, Lease? previous, float walkStep, bool allowBlasterClimb)
    {
        if (!TryResolveCacheKey(field, goal, out int seed, out var stamp, out _)) return null;
        if (previous != null && previous.Route.AllowsBlasterClimb == allowBlasterClimb && previous.Seed == seed && previous.Stamp.Equals(stamp))
            return previous;
        var cache = walkStep > 0
            ? WalkCaches.GetValue(field, static _ => new RouteCache(8))
            : LiveCaches.GetValue(field, static _ => new RouteCache(32));

        Work? syncWork = null;
        lock (cache)
        {
            // A crowd with many different goals must not churn full-map floods
            // every frame. Limit eight walking slots to two builds each per second.
            bool throttle = walkStep > 0 && !SynchronousRequests;
            long now = throttle ? Environment.TickCount64 : long.MaxValue;
            Work? oldest = null;
            foreach (var slot in cache.Slots)
            {
                bool busy = slot.Busy;
                if (slot.WalkStep == walkStep && slot.AllowBlasterClimb == allowBlasterClimb && slot.Seed == seed && slot.Stamp.Equals(stamp) && (busy || slot.Result != null))
                {
                    slot.LastUsed = ++cache.Clock;
                    return slot.Result;
                }
                if (!busy && now >= slot.ReplaceAfter && (oldest == null || slot.LastUsed < oldest.LastUsed)) oldest = slot;
            }
            if (oldest == null) return null; // bounded back pressure, retry next decision
            oldest.Result = null;
            oldest.Field = field;
            oldest.Seed = seed;
            oldest.AllowBlasterClimb = allowBlasterClimb;
            oldest.WalkStep = walkStep;
            oldest.ReplaceAfter = throttle ? now + 500 : 0;
            oldest.Goal = goal;
            oldest.Stamp = stamp;
            oldest.LastUsed = ++cache.Clock;
            oldest.Busy = true;
            if (SynchronousRequests)
            {
                syncWork = oldest;
            }
            else
            {
                if (!ThreadPool.UnsafeQueueUserWorkItem(oldest, preferLocal: false)) oldest.Busy = false;
                return null;
            }
        }
        syncWork.Execute();
        return syncWork.Result;
    }
}
