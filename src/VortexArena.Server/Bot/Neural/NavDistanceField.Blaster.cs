using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;

namespace VortexArena.Server.Bot.Neural;

public sealed partial class NavDistanceField
{
    // Runtime-only reverse adjacency. The span index already has geometry and hurt-volume
    // invalidation. Never serialize these links or expose them to ordinary walk searches.
    private sealed partial class SpanIndex
    {
        private Dictionary<int, List<(int Source, float Cost)>>? _climbs;

        internal Dictionary<int, List<(int Source, float Cost)>> BlasterEdges(NavField field)
        {
            lock (this)
            {
                if (_climbs != null) return _climbs;
                var edges = new Dictionary<int, List<(int, float)>>();
                if (ValidatedWorld is null) return _climbs = edges;
                var trace = new TraceService(ValidatedWorld);
                for (int b = 0; b < Total; b++)
                {
                    if (!Safe(b)) continue;
                    int bx = FlatToCell[b] % field.Width, by = FlatToCell[b] / field.Width;
                    if (FlatNeighbor(bx - 1, by, b) && FlatNeighbor(bx + 1, by, b)
                        && FlatNeighbor(bx, by - 1, b) && FlatNeighbor(bx, by + 1, b)) continue;
                    Vector3 landing = Anchor(b);
                    for (int y = Math.Max(0, by - 3); y <= Math.Min(field.Height - 1, by + 3); y++)
                    for (int x = Math.Max(0, bx - 3); x <= Math.Min(field.Width - 1, bx + 3); x++)
                    {
                        int cell = y * field.Width + x;
                        int r2 = (x - bx) * (x - bx) + (y - by) * (y - by);
                        if (r2 is 0 or > 9) continue;
                        for (int a = Start[cell]; a < Start[cell] + Count[cell]; a++)
                        {
                            if (FlatFloorZ[b] - FlatFloorZ[a] is <= 72 or > 380 || !Safe(a)) continue;
                            Vector3 launch = Anchor(a);
                            if (landing.Z - launch.Z is <= 72 or > 380) continue;
                            float horizDist = new Vector2(landing.X - launch.X, landing.Y - launch.Y).Length();
                            if (horizDist > 96) continue;
                            Vector3 top = new(launch.X, launch.Y, landing.Z + 2);
                            if (!IsHullSweepClear(trace, field.LethalHurtBoxes, launch, top)
                                || !IsHullSweepClear(trace, field.LethalHurtBoxes, top, landing)) continue;
                            var floor = trace.Trace(launch, Vector3.Zero, Vector3.Zero,
                                launch - Vector3.UnitZ * (OriginAboveFloor + 4), MoveFilter.WorldOnly, StaticPlayerTraceMover);
                            if (floor.StartSolid || floor.Fraction >= 1 || floor.PlaneNormal.Z < 0.7f
                                || (floor.DpHitContents & SuperContents.Solid) == 0
                                || (floor.DpHitQ3SurfaceFlags & Q3SurfaceFlags.Sky) != 0) continue;
                            if (!edges.TryGetValue(b, out var incoming)) edges.Add(b, incoming = new());
                            incoming.Add((a, 1.35f * (landing.Z - launch.Z) + 3f * horizDist + 140f));
                        }
                    }
                }
                return _climbs = edges;
            }

            bool FlatNeighbor(int x, int y, int b)
            {
                if ((uint)x >= field.Width || (uint)y >= field.Height) return false;
                int cell = y * field.Width + x;
                for (int i = Start[cell]; i < Start[cell] + Count[cell]; i++)
                    if (MathF.Abs(SettledFloorZ[i] - SettledFloorZ[b]) <= 18 && field.SpanAt(i).Has(NavContent.Standable))
                        return true;
                return false;
            }

            bool Safe(int i) => field.SpanAt(i).Has(NavContent.Standable)
                && !field.SpanAt(i).Has(NavContent.Harmful | NavContent.Lethal | NavContent.Void | NavContent.Water)
                && field.SpanAt(i).Clearance >= 72;
            Vector3 Anchor(int i) => new(FlatWorldX[i], FlatWorldY[i], SettledFloorZ[i] + OriginAboveFloor + 1);
        }
    }

    private bool[]? _blasterSteps;
    internal bool AllowsBlasterClimb => _blasterSteps != null;

    public bool InspectImmediateBlasterClimb(Vector3 origin, out Vector3 launchPos,
        out Vector3 targetPos, out float heightDelta)
    {
        launchPos = targetPos = default;
        heightDelta = 0;
        if (_blasterSteps == null || !TryResolveSpanIndex(origin, out int a)) return false;
        for (int step = 0; step <= 5; step++)
        {
            int b = _nextSpan[a];
            if (b < 0 || IsWarpEdge(a, b)) break;
            if (_blasterSteps[a])
            {
                TryGetSpanPosition(a, out launchPos, out _);
                TryGetSpanPosition(b, out targetPos, out _);
                heightDelta = targetPos.Z - launchPos.Z;
                return true;
            }
            a = b;
        }
        return false;
    }
}
