using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    // Cast from above the tallest fragment. A buried probe returns distance zero,
    // an exposed edge misses, and a sloped or stepped surface fails the height test.
    internal bool HasLevelSeat(Vector3 p) =>
        TraceRay(p + Vector3.UnitZ * 8, -Vector3.UnitZ, 8.05f, out float depth, out bool sky, out bool glass)
        && MathF.Abs(8 - depth) <= .04f && !sky && !glass;
}

public static partial class DecorSolver
{
    private static bool IsScatterRule(DecorKitRule rule) =>
        rule.TargetClass == DecorTargetClass.FloorMargin && rule.Kind == DecorKitRuleKind.Prop
        && DecorKitGeometry.IsScatterProp(rule.ProfileOrModuleId);

    private static void ApplyScatter(InterpretedMap map, RoomSolveContext ctx, DecorKitRule rule,
        List<InterpretedSurfaceRun> walls, List<InterpretedSurfaceRun> surfaces,
        List<InterpretedFeature> features, DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks,
        OverrideIndex overrides, List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        bool planting = rule.Kind == DecorKitRuleKind.FoliageCluster;
        bool greenhouse = planting && ctx.Theme.Joinery == "canopy_lab";
        bool autumn = rule.ProfileOrModuleId == "autumn_drift";
        if ((ctx.Clutter == 0 && rule.ScaleDial == DecorDialKind.Clutter
            && overrides.Exact.Count == 0)) return;
        var floors = surfaces.Where(s => !s.IsPatch && s.Class == SurfaceClass.Floor &&
            s.Normal.Z > .99999f && s.BoundsMax.Z - s.BoundsMin.Z < .05f).ToArray();
        var avoid = features.Where(f => f.Kind is InterpretedFeatureKind.Stairs or InterpretedFeatureKind.Ramp
            or InterpretedFeatureKind.Passage).ToArray();
        var occupied = pieces.Where(p => p.RoomId == ctx.Room.Id &&
            p.TargetClass is DecorTargetClass.FloorMargin or DecorTargetClass.Alcove or DecorTargetClass.Pillar).ToList();
        int budget = Math.Clamp((int)(ctx.Room.FootprintArea / 35000) + 4, 4, 40);
        int used = planting ? 0 : occupied.Count(p => DecorKitGeometry.IsScatterProp(p.ProfileOrModuleId));
        var checkedSeats = new HashSet<Vector3>();

        // At the foot of a broad slope a stair stringer, rail or solid curb
        // catches debris. Keep it entirely on the level outsides of the ramp.
        if (!planting)
        {
            foreach (var ramp in surfaces)
            {
                if (ramp.IsPatch || ramp.Class != SurfaceClass.Slope || ramp.Normal.Z is < .62f or > .96f
                    || ramp.BoundsMax.Z - ramp.BoundsMin.Z < 40) continue;
                var downhill = Vector3.Normalize(new Vector3(ramp.Normal.X, ramp.Normal.Y, 0));
                int edge = 0;
                foreach (var poly in ramp.Polygons)
                for (int k = 0; k < poly.Length; k++)
                {
                    var start = poly[k];
                    var end = poly[(k + 1) % poly.Length];
                    if (MathF.Abs(start.Z - ramp.BoundsMin.Z) > .05f || MathF.Abs(end.Z - start.Z) > .05f
                        || Vector3.Distance(start, end) < 100) continue;
                    var along = Vector3.Normalize(end - start);
                    for (int side = 0; side < 2; side++)
                    {
                        var corner = side == 0 ? start : end;
                        corner.Z = ramp.BoundsMin.Z;
                        var inward = side == 0 ? along : -along;
                        if (!sampler.HasBacking(corner - inward * 6 + Vector3.UnitZ * 6, downhill)) continue;
                        var key = DecorPieceAnchorId.Create(ctx.Room.Id, "floormargin", ramp.Id,
                            rule.ProfileOrModuleId, rule.Kind, $"toe:{edge}", side);
                        Place(key, corner + inward * 6 + downhill * 13, downhill, 43, 5, true);
                    }
                    edge++;
                }
            }
        }
        if (ctx.Room.Role == RoomRole.Corridor) return;

        // Include upper galleries that meet an otherwise continuous wall.
        foreach (var wall in walls)
        {
            if (wall.Height < 48 || MathF.Abs(wall.Normal.Z) > .001f || wall.SpanLength < rule.MinSpan) continue;
            var strips = DecorWallLayout.Strips(wall, wall.FootStart.Z, 28);
            strips.AddRange(DecorWallLayout.LandingStrips(wall, floors, 28));
            int deckEdge = strips.Count;
            if (autumn || greenhouse)
            {
                // Wind catches leaves and seeds on exposed parapets. Measure
                // the supporting band below, then test the upper deck behind it.
                float top = wall.HeadStart.Z;
                foreach (var (a, b) in DecorWallLayout.Strips(wall, top - 24, 24))
                    strips.Add((a with { Z = top }, b with { Z = top }));
            }
            var forward = Vector3.Normalize(new Vector3(wall.Normal.X, wall.Normal.Y, 0));
            for (int edge = 0; edge < strips.Count; edge++)
            {
                bool deck = edge >= deckEdge;
                var (a, b) = strips[edge];
                float span = Vector3.Distance(a, b);
                if (!SpanFits(span, rule) || span < 56) continue;
                int count = Math.Clamp((int)(span / MathF.Max(96, rule.Spacing)), 1, 10);
                float pitch = span / count;
                float width = Math.Clamp(greenhouse ? 192 : planting ? 154 : rule.Width * 1.22f, 48, MathF.Min(192, pitch - 8));
                for (int slot = 0; slot < count; slot++)
                {
                    var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "floormargin", wall.Id,
                        rule.ProfileOrModuleId, rule.Kind, deck && planting ? $"crest:{edge - deckEdge}" :
                            deck ? $"drift:{edge - deckEdge}" :
                            planting ? $"growth:{edge}" : $"scatter:{edge}", slot);
                    if (used >= budget && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)) continue;
                    float t = DecorDeterministicHash.UnitFloat(0, ctx.Room.Id, anchor.AnchorKey);
                    // Accumulation favours sheltered returns over the middle of a run.
                    if (slot == 0 && t <= .5f) t = t * t;
                    if (slot == count - 1 && t > .5f) t = 1 - (1 - t) * (1 - t);
                    float x = slot * pitch + width * .5f + t * (pitch - width);
                    var seam = Vector3.Lerp(a, b, x / span);
                    if (!sampler.HasBacking(seam + Vector3.UnitZ * (deck ? -19 : 19), forward)) continue;
                    var inward = deck ? -forward : forward;
                    var center = seam + inward * (autumn ? 37 : greenhouse ? 25 : 21);
                    if (deck && !sampler.HasLevelSeat(center)) continue;
                    // Leave occasional clean stretches even on long uninterrupted walls.
                    float sheltered = Math.Min(x, span - x) < 98 ? 1.55f : .94f;
                    float boost = planting ? sheltered * (.67f / MathF.Max(.13f, rule.DensityWeight))
                        : sheltered * (.65f + ctx.Wear * .55f);
                    if (greenhouse) boost *= 1.23f;
                    Place(anchor, center, inward, width, deck ? boost * 1.75f : boost, false, deck);
                }
            }
        }

        void Place(DecorPieceAnchorId anchor, Vector3 center, Vector3 forward, float width, float boost,
            bool toe, bool deck = false)
        {
            if (used >= budget && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)) return;
            var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitZ));
            if (!EvaluateCandidateDecision(ctx, rule, anchor, center, masks, overrides,
                out var ov, out string profile, out bool pinned, out bool swapped,
                densityBoost: boost)) return;
            if (planting ? profile is not ("moss_clump" or "fern_cluster" or "grass_tuft" or "spore_cluster")
                : !DecorKitGeometry.IsScatterProp(profile)) return;

            var yaw = Matrix4x4.CreateRotationZ((ov?.YawOffsetDeg ?? 0) * (MathF.PI / 180));
            Vector3 Edited(Vector3 point) => ov == null ? point :
                center + Vector3.TransformNormal(point - center, yaw) + ov.NudgeOffset;
            bool Supported(Vector3 point, float radius)
            {
                // FinalizeAndAddPiece applies this same edit to the accepted mesh.
                point = Edited(point);
                if (!pinned && EvaluateNoDecorationMask(masks, point, ctx.Room.Key) >= .35f) return false;
                var low = point - new Vector3(radius, radius, 1);
                var high = point + new Vector3(radius, radius, 8);
                foreach (var f in avoid)
                {
                    if (toe && f.Kind == InterpretedFeatureKind.Ramp) continue;
                    // A stair box can include flat ground beyond its highest
                    // tread. Only flat leaves on a verified parapet may use it.
                    if (deck && profile == "autumn_drift" && f.Kind == InterpretedFeatureKind.Stairs &&
                        f.BoundsMax.Z <= point.Z + .04f) continue;
                    if (Intersects(low, high, f.BoundsMin, f.BoundsMax)) return false;
                }
                foreach (var p in occupied)
                    if (Intersects(low, high, p.BoundsMin, p.BoundsMax)) return false;
                // A circumscribed square also covers lobes between the cardinal directions.
                return sampler.HasLevelSeat(point)
                    && sampler.HasLevelSeat(point + (right + forward) * radius)
                    && sampler.HasLevelSeat(point - (right + forward) * radius)
                    && sampler.HasLevelSeat(point + (right - forward) * radius)
                    && sampler.HasLevelSeat(point - (right - forward) * radius);
            }

            int seed = DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, anchor.AnchorKey);
            ResolvePieceMaterial(ctx, rule.MaterialRole, out string mat, out var grade);
            var mesh = profile == "moss_clump"
                ? DecorKitGeometry.GenerateThicket(center, forward, width, seed, mat, grade, Supported)
                : planting ? DecorKitGeometry.GenerateProp(profile, center, forward, Vector3.UnitZ,
                    seed: seed, materialName: mat, colorGrade: grade)
                : DecorKitGeometry.GenerateScatter(profile, center, forward, width, seed, mat, grade, Supported, ctx.Theme.Joinery);
            if (mesh.IsEmpty) return;
            // Very narrow channels between coplanar brushes can fit between
            // the coarse probes. Confirm the actual footprint before shipping it.
            checkedSeats.Clear();
            bool seated = true;
            foreach (var vertex in mesh.Vertices)
            {
                var floor = Edited(new Vector3(vertex.X, vertex.Y, center.Z));
                if (!checkedSeats.Add(floor)) continue;
                if (!pinned && masks.Count > 0 && EvaluateNoDecorationMask(masks, floor, ctx.Room.Key) >= .35f)
                    return;
                if (sampler.HasLevelSeat(floor) && (!planting ||
                    sampler.AvailableRise(floor + Vector3.UnitZ * .1f, 36) > 34)) continue;
                seated = false;
                break;
            }
            if (!seated) return;
            if (planting)
            {
                foreach (var ent in map.Entities)
                {
                    if (ent.ClearanceRadius <= 0 || ent.Kind == GameplayEntityKind.Light) continue;
                    var nearest = Vector3.Clamp(ent.Origin, mesh.BoundsMin, mesh.BoundsMax);
                    if (Vector3.Distance(nearest, ent.Origin) < ent.ClearanceRadius) return;
                }
            }
            var piece = FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, swapped, mesh,
                center, Vector3.UnitZ, pieces, lights);
            if (piece == null) return;
            occupied.Add(piece);
            used++;
        }

        static bool Intersects(Vector3 low, Vector3 high, Vector3 min, Vector3 max) =>
            low.X <= max.X && high.X >= min.X && low.Y <= max.Y && high.Y >= min.Y &&
            low.Z <= max.Z && high.Z >= min.Z;
    }
}
