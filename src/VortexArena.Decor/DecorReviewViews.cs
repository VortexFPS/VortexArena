using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

/// <summary>A reproducible inspection camera, in map coordinates, tied to its inferred feature.</summary>
public readonly record struct DecorReviewView(string Kind, string Source, Vector3 Eye, Vector3 Target);

public static class DecorReviewViews
{
    /// <summary>Find a grounded camera looking at one of the larger debris
    /// clusters so reviewers can check contact, scale and material response.</summary>
    public static DecorReviewView? Scatter(DecorFieldSampler fields, DecorSolution solved)
    {
        var surfaces = fields.Map.Surfaces.ToDictionary(s => s.Id);
        var curves = PatchIndex(fields);
        foreach (var piece in solved.Pieces.Where(p => DecorKitGeometry.IsScatterProp(p.ProfileOrModuleId))
                     .OrderByDescending(p => p.Mesh.Indices.Count).ThenBy(p => p.PieceId,StringComparer.Ordinal))
        {
            if (!DecorPieceAnchorId.TryParse(piece.PieceId,out var id) ||
                !surfaces.TryGetValue(id.AnchorIndex,out var wall)) continue;
            var target = (piece.BoundsMin + piece.BoundsMax)*.5f + Vector3.UnitZ;
            var probe = target + wall.Normal * 46 + Vector3.UnitZ * 52;
            if (!fields.TryCameraEye(probe,out var eye) || eye.Z - target.Z < 24) continue;
            Vector3 side = Vector3.Cross(wall.Normal, Vector3.UnitZ);
            bool Clear(Vector3 point)
            {
                var delta = point - eye;
                return fields.ClearCamera(eye, Vector3.Normalize(delta), delta.Length())
                    && !VmapPicking.IsOccluded(curves, eye, point);
            }
            // A single centre ray can slip through a hairline gap between pipes.
            if (Clear(target) && Clear(target - side * 26) && Clear(target + side * 26) &&
                !VmapPicking.IsOccluded(curves, eye - side * 20, eye + side * 20))
                return new DecorReviewView("litter",piece.PieceId,eye,target);
        }
        return null;
    }

    private static VmapPickIndex PatchIndex(DecorFieldSampler fields)
    {
        // Patches (e.g. the pipes in Nexball Arena) can obscure a view without blocking
        // movement. Reuse the editor's tessellated picking geometry for these rays only.
        var curves = new VmapPickIndex();
        var patchDoc = new VmapDocument();
        patchDoc.Patches.AddRange(fields.Patches.Values);
        curves.EnsureBuilt(patchDoc, 0);
        return curves;
    }

    // Search on both sides of a feature. Validate the eye and the ray against the original brush
    // planes as well as the adaptive grid. A large grid cell can straddle a wall or a stair riser.
    public static IReadOnlyList<DecorReviewView> Select(DecorFieldSampler fields)
    {
        var map = fields.Map;
        var grid = map.Voxels;
        var result = new List<DecorReviewView>(4);
        var up = Vector3.UnitZ;
        var curves = PatchIndex(fields);
        Vector3[] clearance = [Vector3.UnitX, Vector3.UnitY, up];

        bool Valid(Vector3 p, Vector3 target)
        {
            var delta = target - p;
            float length = delta.Length();
            if (length <= 64 || MathF.Abs(delta.Z) >= 0.55f * length ||
                !grid.TryGetCell(p, out var air) || air.InLiquid || air.ClearanceHeight < 56 ||
                !fields.ClearCamera(p, delta / length, length)) return false;
            if (curves.Patches.Count == 0) return true;
            if (VmapPicking.IsOccluded(curves, p, target)) return false;
            foreach (var axis in clearance)
                if (VmapPicking.IsOccluded(curves, p - axis * 21, p + axis * 21)) return false;
            return true;
        }

        bool Add(string kind, string source, Vector3 target, Vector3 direction, float standOff, InterpretedFeature? door = null)
        {
            direction.Z = 0;
            if (direction.LengthSquared() < 0.1f) return false;
            direction = Vector3.Normalize(direction);
            var side = Vector3.Cross(direction, up);
            foreach (float d in new[] { standOff, standOff * .7f, standOff * 1.35f, 80 })
            foreach (float shift in new[] { .16f, -.16f, 0 })
            foreach (float dz in new[] { 10f, 46f, -24f, 80f })
            {
                var probe = target + (direction + side * shift) * d + up * dz;
                if (!grid.TryGetCell(probe, out var air) || air.InLiquid || air.FloorHeight > 184 ||
                    !fields.TryCameraEye(probe, out var eye) || !Valid(eye, target)) continue;
                if ((kind is "door" or "passage") && (VmapPicking.IsOccluded(curves, eye, target - 44 * direction) ||
                    fields.BlocksLight(target, -direction, 44))) continue;
                if (door != null)
                {
                    // Avoid keyhole views where the centre ray misses an obstruction but a
                    // jamb or lintel would disappear behind a foreground column or curve.
                    bool Visible(float x, float z)
                    {
                        var corner = door.Center + side*(door.Width*x) + up*(door.Height*z);
                        var ray = corner-eye;
                        return !fields.BlocksLight(eye, Vector3.Normalize(ray), ray.Length())
                            && !VmapPicking.IsOccluded(curves,eye,corner);
                    }
                    if (!Visible(-.42f,.41f) || !Visible(.42f,.41f)
                        || !Visible(-.42f,-.4f) || !Visible(.42f,-.4f)) continue;
                }
                result.Add(new(kind, source, eye, target));
                return true;
            }
            return false;
        }

        var spawns = map.Entities.Where(e => e.Kind == GameplayEntityKind.Spawn).Select(e => e.RoomId).ToHashSet();
        var doors = map.Features.Where(f => f.Kind == InterpretedFeatureKind.Doorway && !f.Ignored)
            .OrderByDescending(f => spawns.Contains(f.RoomId) || spawns.Contains(f.SecondaryRoomId))
            .ThenByDescending(f => f.Confidence).ThenBy(f => MathF.Abs(f.Width - 112)).ThenBy(f => f.Id).ToArray();
        foreach (var feature in doors)
        {
            var target = (feature.ClearMin + feature.ClearMax) * .5f;
            target.Z = feature.ClearMin.Z + Math.Clamp(feature.Height * .4f, 30, 56);
            float distance = Math.Clamp(feature.Width * 1.25f, 110, 210);
            if ((fields.TryDoorMount(feature, feature.FacingNormal, out _) &&
                 Add("door", $"feature {feature.Id}", target, feature.FacingNormal, distance, feature)) ||
                (fields.TryDoorMount(feature, -feature.FacingNormal, out _) &&
                 Add("door", $"feature {feature.Id}", target, -feature.FacingNormal, distance, feature))) break;
        }
        if (result.Count == 0)
        {
            foreach (var door in map.Features.Where(f => f.Kind == InterpretedFeatureKind.Passage && !f.Ignored))
            {
                var target = door.Center with { Z = door.ClearMin.Z + 38 };
                if (Add("passage", $"feature {door.Id}", target, door.FacingNormal, 148) ||
                    Add("passage", $"feature {door.Id}", target, -door.FacingNormal, 148)) break;
            }
        }
        foreach (var f in map.Features.Where(f => f.Kind == InterpretedFeatureKind.Stairs && !f.Ignored)
            .OrderByDescending(f => spawns.Contains(f.RoomId)).ThenByDescending(f => f.Confidence).ThenBy(f => MathF.Abs(f.StepCount - 9)).ThenBy(f => f.Id))
        {
            // Two adjacent platform edges are enough for a step feature. A stair review
            // needs a supported flight near its centre, with three distinct levels.
            if (f.StepCount < 3 || f.StepRun < 6 || f.Width < 32) continue;
            bool flight = true;
            for (int j = -1; j <= 1; j++)
            {
                float level = (f.StepCount - 1) / 2 + j;
                var tread = f.Center + f.FacingNormal * (f.StepRun * (level + .5f) - f.Depth * .5f);
                tread.Z = f.BoundsMin.Z + level * f.StepRise;
                if (!fields.HasTread(tread, Math.Clamp(.45f * f.StepRise, 1, 7))) flight = false;
            }
            if (!flight) continue;
            var target = f.Center + up * 14;
            float distance = Math.Clamp(f.Depth * .5f + 98, 116, 285);
            if (Add("stairs", $"feature {f.Id}", target, -f.FacingNormal, distance) ||
                Add("stairs", $"feature {f.Id}", target, f.FacingNormal, distance)) break;
        }

        // Match supported strip endpoints rather than the AABB corners of diagonal walls.
        var edges = new Dictionary<(int, int), List<(Vector3 Point, InterpretedSurfaceRun Run)>>();
        foreach (var wall in map.Surfaces.Where(w => !w.Ignored && w.Class == SurfaceClass.Wall && w.Height >= 64)
            .OrderByDescending(w => spawns.Contains(w.RoomId)).ThenByDescending(w => Math.Min(w.Area, 64000)).ThenBy(w => w.Id))
        {
            foreach (var (a,b) in DecorWallLayout.Strips(wall, wall.BoundsMin.Z + 24, 32))
            {
                if (Vector3.DistanceSquared(a,b) < 48 * 48) continue;
                foreach (var p in new[] { a, b })
                {
                    var key = ((int)MathF.Round(p.X), (int)MathF.Round(p.Y));
                    if (!edges.TryGetValue(key, out var others)) edges.Add(key, others = []);
                    foreach (var (q, run) in others)
                    {
                        if (MathF.Abs(Vector3.Dot(run.Normal, wall.Normal)) > .6f) continue;
                        float z = Math.Max(p.Z, q.Z) + 16;
                        if (z + 16 > Math.Min(run.BoundsMax.Z, wall.BoundsMax.Z)) continue;
                        var dir = run.Normal + wall.Normal;
                        if (Add("corner", $"walls {wall.Id} and {run.Id}", (p with { Z = z }) + dir * 5, dir, 126))
                            goto found;
                    }
                    others.Add((p, wall));
                }
            }
        }
        // Brush shells often run through the intersecting wall by a brush thickness.
        // In that case only one end lies on the junction. Resolve the T against the
        // other supported spans, checking the actual height and the open quadrant.
        foreach (var (p, wall) in edges.Values.SelectMany(e => e).Take(512))
        {
            var target = p + up * 16;
            foreach (var run in map.Surfaces)
            {
                if (run.Ignored || run.Class != SurfaceClass.Wall || run.IsPatch ||
                    MathF.Abs(Vector3.Dot(wall.Normal, run.Normal)) > .6f ||
                    MathF.Abs(Vector3.Dot(p - run.FootStart, run.Normal)) > .5f ||
                    target.Z - 12 < run.BoundsMin.Z || target.Z + 12 > run.BoundsMax.Z) continue;
                bool covered = DecorWallLayout.Strips(run, target.Z - 12, 24)
                    .Any(s => Vector3.Dot(s.A - target, s.B - target) <= 0);
                if (!covered) continue;
                var dir = wall.Normal + run.Normal;
                if (Add("corner", $"walls {wall.Id} and {run.Id}", target + dir * 5, dir, 126)) goto found;
            }
        }
        found:
        // A room's geometric centroid may be inside a pillar or in a void. Prefer open air near
        // its plan centre with a supported floor. Look along the longest available diagonal.
        var rooms = map.Rooms.Where(r => !r.Ignored).OrderByDescending(r => spawns.Contains(r.Id)).ThenByDescending(r => r.FootprintArea)
            .ThenBy(r => r.Id).Take(32).ToDictionary(r => r.Id);
        // Keep one candidate per quadrant. The best cell by brush clearance alone
        // can be inside a curved pipe or on the wrong side of a patch.
        var candidates = new Dictionary<(int Room, int Quadrant), (float Cost, VoxelCoord Cell)>();
        foreach (var (c, air) in grid.Cells)
        {
            if (air.InLiquid || air.ClearanceHeight < 64 || air.FloorHeight > 48 + grid.CellSize * .5f ||
                air.FloorHeight <= 48 - grid.CellSize * .5f || !rooms.TryGetValue(air.RoomId, out var r)) continue;
            var p = grid.VoxelCenter(c);
            float cost = (p - r.Center).Length() - Math.Min(128, air.WallDistance) * 1.5f;
            var key = (r.Id, (p.X < r.Center.X ? 1 : 0) + (p.Y < r.Center.Y ? 2 : 0));
            if (!candidates.TryGetValue(key, out var old) || cost < old.Cost || (cost == old.Cost && c.CompareTo(old.Cell) < 0))
                candidates[key] = (cost, c);
        }
        // When every central cell is obstructed, work back from each room's centre
        // towards a known playable spawn. A stacked room can have several floors.
        IEnumerable<(int Room, Vector3 Point)> RoomProbes()
        {
            foreach (var r in rooms.Values)
            foreach (var best in candidates.Where(c => c.Key.Room == r.Id).Select(c => c.Value)
                         .OrderBy(c => c.Cost).ThenBy(c => c.Cell))
                yield return (r.Id, grid.VoxelCenter(best.Cell));

            foreach (var spawn in map.Entities.Where(e => e.Kind == GameplayEntityKind.Spawn).OrderBy(e => e.EntityId))
            {
                if (!rooms.TryGetValue(spawn.RoomId, out var room)) continue;
                var center = room.Center with { Z = spawn.Origin.Z };
                foreach (float t in new[] { 0f, .33f, .67f, 1f })
                {
                    var point = Vector3.Lerp(center, spawn.Origin, t);
                    if (grid.TryGetCell(point, out var cell) && cell.RoomId == room.Id)
                        yield return (room.Id, point);
                }
            }
        }

        DecorReviewView? fallback = null;
        foreach (var (roomId, point) in RoomProbes())
        {
            if (!fields.TryCameraEye(point, out var eye)) continue;
            float score = 0;
            Vector3 focus = default;
            // A steeper angle can find the floor of a large arena with no close walls.
            for (int i = 0; i < 40; i++)
            {
                if (i == 20 && score > 0) break;
                float angle = (i + .5f) * MathF.Tau / 20;
                var look = Vector3.Normalize(new Vector3(MathF.Cos(angle), MathF.Sin(angle), i < 20 ? -.055f : -.21f));
                if (!fields.TryRoomSightline(eye, look, out var target) || !Valid(eye, target)) continue;
                float distance = Vector3.Distance(eye, target);
                // Avoid selecting a tunnel seen through a narrow gap as the room overview.
                float depth = Math.Min(distance * .65f, 140);
                var side = Vector3.Cross(look, up) * .68f;
                bool open = true;
                foreach (var ray in new[] { look + side, look - side })
                    if (fields.BlocksLight(eye, Vector3.Normalize(ray), depth * ray.Length()) ||
                        VmapPicking.IsOccluded(curves, eye, eye + ray * depth)) open = false;
                if (!open)
                {
                    fallback ??= new("room", $"room {roomId}", eye, target);
                    continue;
                }
                float value = Math.Min(distance, 520) - Math.Max(0, distance - 520) * .43f;
                if (value <= score) continue;
                score = value;
                focus = target;
            }
            if (score <= 0) continue;
            result.Add(new("room", $"room {roomId}", eye, focus));
            return result;
        }
        if (fallback.HasValue) result.Add(fallback.Value);
        return result;
    }
}
