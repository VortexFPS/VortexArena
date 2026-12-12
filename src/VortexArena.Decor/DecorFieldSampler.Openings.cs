using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Framework;
using VortexArena.Common.Physics;
using VortexArena.Engine.Collision;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    private static readonly Vector3 StandingSize = SpawnSystem.PlayerMaxs - SpawnSystem.PlayerMins;

    private bool SolidFace(Vector3 p, Vector3 dir, float range, out float distance)
        => TraceRay(p, dir, range, out distance, out bool sky, out bool glass) && !sky && !glass && distance > .05f;

    // A visible opening and a traversable opening answer different questions. Use the
    // game's collision world (including curved patch slabs, blocks and invisible clips)
    // for movement and visible brush faces only for the frame. Moving models are excluded.
    private readonly Lazy<TraceService> _routeWorld;
    private readonly Entity _walker = new() { DpHitContentsMask = SuperContents.Solid | SuperContents.PlayerClip | SuperContents.Sky };

    private bool HullClear(Vector3 a, Vector3 b)
    {
        var lift = Vector3.UnitZ * (.04f - SpawnSystem.PlayerMins.Z);
        var hit = _routeWorld.Value.Trace(a + lift, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
            b + lift, MoveFilter.WorldOnly, _walker);
        return !hit.StartSolid && !hit.AllSolid && hit.Fraction >= 1;
    }

    private bool HasRoute(Vector3 floor, Vector3 direction, float depth)
    {
        // Include the landings, and step up before moving horizontally. A straight ray
        // through an opening can't rule out a drop, low overhang, or off-centre clip.
        float step = MovementParameters.Defaults.StepHeight;
        float reach = Math.Clamp(depth * .5f + 36, 52, 132);
        int count = (int)MathF.Ceiling(reach / 14);
        foreach (float side in new[] { -1f, 1f })
        {
            var prev = floor;
            for (int i = 1; i <= count; i++)
            {
                var probe = floor + direction * (side * reach * i / count);
                probe.Z = prev.Z + step + 1;
                var hit = _routeWorld.Value.Trace(probe, Vector3.Zero, Vector3.Zero,
                    probe - Vector3.UnitZ * (step * 2 + 1), MoveFilter.WorldOnly, _walker);
                if (hit.StartSolid || hit.Fraction >= 1 || hit.PlaneNormal.Z < MapInterpreter.MinWalkableNormalZ) return false;
                var next = hit.EndPos;
                float top = Math.Max(prev.Z, next.Z);
                var lower = prev.Z < next.Z ? prev : next;
                if (!HullClear(prev with { Z = top }, next with { Z = top })
                    || (top - lower.Z > .01f && !HullClear(lower, lower with { Z = top }))) return false;
                prev = next;
            }
        }
        return true;
    }

    // Probe the inside silhouette AND the load-bearing face. An uninterrupted ceiling
    // over a corridor has no forward-facing header at the plane of the jambs.
    private bool FrameFace(InterpretedFeature door, Vector3 normal, out Vector3 mount)
    {
        var floor = door.Center with { Z = door.ClearMin.Z };
        mount = floor;
        var side = Vector3.Cross(Vector3.UnitZ, normal);
        float radius = Math.Clamp(door.Depth * .5f + 44, 60, 148);
        float depth = -1;
        bool Backed(float x, float z)
        {
            var p = floor + side * x + Vector3.UnitZ * z;
            if (!SolidFace(p + normal * radius, -normal, radius + 8, out float t)
                || (depth >= 0 && MathF.Abs(t - depth) > 1)) return false;
            depth = t;
            return true;
        }

        float half = door.Width * .5f;
        float frame = Math.Clamp(door.Width * .14f, 8, 20);
        foreach (float sign in new[] { -1f, 1f })
        {
            foreach (float z in new[] { .12f, .48f, .86f })
            {
                var p = floor + Vector3.UnitZ * (door.Height * z);
                if (!SolidFace(p, side * sign, half + 2, out float edge) || MathF.Abs(edge - half) > 2
                    || !Backed(sign * (half + frame * .72f), door.Height * z)) return false;
            }
        }
        foreach (float x in new[] { -.84f, -.42f, 0, .42f, .84f })
        {
            var p = floor + side * (half * x) + Vector3.UnitZ * 32;
            if (!SolidFace(p, Vector3.UnitZ, door.Height - 30, out float header)
                || MathF.Abs(header + 32 - door.Height) > 2 || !Backed(half * x, door.Height + frame * .68f)) return false;
        }
        mount = floor + normal * (radius - depth + .2f);
        return true;
    }

    internal bool TryDoorMount(InterpretedFeature door, Vector3 normal, out Vector3 mount)
    {
        mount = (door.Center with { Z = door.ClearMin.Z }) + normal * (.5f * door.Depth + .25f);
        if (door.FromBlockLayer) return true;
        if (door.Kind != InterpretedFeatureKind.Doorway || MathF.Abs(normal.Z) > .01f
            || door.Width < StandingSize.X || door.Height < StandingSize.Z) return false;
        return FrameFace(door, normal, out mount)
            && HasRoute(door.Center with { Z = door.ClearMin.Z }, normal, door.Depth);
    }

    private InterpretedFeature? Measure(Vector3 probe, Vector3 normal, float depth, int id, string key,
        int room, int other, out bool traversable, bool requireFrame = false)
    {
        traversable = false;
        if (MathF.Abs(normal.Z) > .01f || normal.LengthSquared() < .99f
            || !SolidFace(probe, -Vector3.UnitZ, 258, out float down)) return null;
        var floor = probe - Vector3.UnitZ * down;
        var side = Vector3.Cross(Vector3.UnitZ, normal);
        var middle = floor + Vector3.UnitZ * 36;
        if (!SolidFace(middle, side, 254, out float right)
            || !SolidFace(middle, -side, 254, out float left)
            || right + left is < 32 or > 256
            || !SolidFace(middle, Vector3.UnitZ, 220, out float up) || up + 36 < StandingSize.Z)
        {
            traversable = !requireFrame && HasRoute(floor, normal, depth);
            return null;
        }
        float width = left + right, height = up + 36;
        var origin = floor + side * ((right - left) * .5f);
        InterpretedFeature Opening()
        {
            var half = (Vector3.Abs(side) * width + Vector3.Abs(normal) * depth) * .5f;
            var lo = origin - half;
            var hi = origin + half + Vector3.UnitZ * height;
            return new InterpretedFeature
            {
                Id = id,
                TargetKey = key,
                Kind = InterpretedFeatureKind.Doorway,
                Confidence = .99f,
                RoomId = room,
                SecondaryRoomId = other,
                BoundsMin = lo,
                BoundsMax = hi,
                ClearMin = lo,
                ClearMax = hi,
                FacingNormal = normal,
                TangentRight = side,
                Width = width,
                Height = height,
                Depth = depth
            };
        }
        var measured = Opening();
        bool front = FrameFace(measured, normal, out var faceA);
        bool back = FrameFace(measured, -normal, out var faceB);
        bool frame = front || back;
        if (front && back)
        {
            // Geoplanetary builds a 64-unit-deep opening out of 16, 32 and 16 unit
            // slabs. Use both support planes, excluding the mount's anti-flicker bias.
            // Confirm a continuous soffit and matching sides before joining the slices.
            float fullDepth = Vector3.Dot(faceA - faceB, normal) - .4f;
            if (fullDepth > depth + .5f && fullDepth <= 144 && Continuous())
            {
                depth = fullDepth;
                origin = (faceA + faceB) * .5f;
                measured = Opening();
            }
            bool Continuous()
            {
                for (float t = 1; t < fullDepth; t += 4)
                {
                    var p = faceB + normal * (.2f + t) + Vector3.UnitZ * 32;
                    if (!SolidFace(p, Vector3.UnitZ, height, out float h) || Math.Abs(h + 32 - height) > 1
                        || !SolidFace(p, side, width, out float x) || Math.Abs(x - width * .5f) > 1
                        || !SolidFace(p, -side, width, out float y) || Math.Abs(y - width * .5f) > 1) return false;
                }
                return true;
            }
        }
        traversable = (frame || !requireFrame) && HasRoute(origin, normal, depth);
        return traversable && frame ? measured : null;
    }

    internal void ClassifyOpenings(List<InterpretedFeature> features, List<InterpretedSurfaceRun> surfaces)
    {
        // Room segmentation supplies candidates, not proof. Keep a non-frameable route
        // in the fairness and trim exclusion lists. Never rename a saved correction key.
        for (int i = 0; i < features.Count; i++)
        {
            var f = features[i];
            if (f.Kind != InterpretedFeatureKind.Doorway || f.FromBlockLayer) continue;
            var p = f.Center with { Z = f.ClearMin.Z + 38 };
            var door = Measure(p, f.FacingNormal, f.Depth, f.Id, f.TargetKey, f.RoomId, f.SecondaryRoomId, out bool route);
            if (door != null) features[i] = door;
            else f.Kind = route ? InterpretedFeatureKind.Passage : InterpretedFeatureKind.BlockedOpening;
        }

        // A lintel inside one watershed room has no portal. Test both axes of each
        // plausible underside, including diagonal walls, and deduplicate split faces.
        var openings = features.Where(f => f.Kind is InterpretedFeatureKind.Doorway or InterpretedFeatureKind.Passage).ToList();
        foreach (var run in surfaces)
        {
            if (run.Normal.Z > -.99999f || run.RoomId == 0) continue;
            for (int polygon = 0; polygon < run.Polygons.Count; polygon++)
            {
                var poly = run.Polygons[polygon];
                if (poly.Length < 3) continue;
                Vector3 axis = default;
                for (int i = 0; i < poly.Length; i++)
                {
                    var edge = poly[(i + 1) % poly.Length] - poly[i];
                    edge.Z = 0;
                    if (edge.LengthSquared() > axis.LengthSquared()) axis = edge;
                }
                if (axis.LengthSquared() < 32 * 32) continue;
                axis = Vector3.Normalize(axis);
                foreach (var n in new[] { Vector3.Cross(Vector3.UnitZ, axis), axis })
                {
                    var side = Vector3.Cross(n, Vector3.UnitZ);
                    float a = poly.Min(p => Vector3.Dot(p, n)), b = poly.Max(p => Vector3.Dot(p, n));
                    float l = poly.Min(p => Vector3.Dot(p, side)), r = poly.Max(p => Vector3.Dot(p, side));
                    if (b - a is < 5 or > 144 || r - l is < 32 or > 512) continue;
                    var probe = n * ((a + b) * .5f) + side * ((l + r) * .5f) + Vector3.UnitZ * (poly[0].Z - 4);
                    if (!SolidFace(probe, -Vector3.UnitZ, 252, out float distance) || distance < StandingSize.Z - 4) continue;
                    var mid = probe - Vector3.UnitZ * (distance - 36);
                    int room = _map.Voxels.FindRoomIdNear(mid - n * ((b - a) * .5f + 32));
                    int other = _map.Voxels.FindRoomIdNear(mid + n * ((b - a) * .5f + 32));
                    if (room == 0 || other == 0) continue;
                    var measured = Measure(probe, n, b - a, features.Count + 1, $"feature:lintel:{run.Id}:{polygon}",
                        room, other == room ? 0 : other, out _, requireFrame: true);
                    if (measured == null || openings.Any(o => o.Kind == InterpretedFeatureKind.Doorway &&
                        Vector3.Distance(o.Center, measured.Center) < Math.Max(24, measured.Depth * .6f))) continue;
                    features.Add(measured);
                    openings.Add(measured);
                    break;
                }
            }
        }
    }
}
