using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    private readonly record struct Panel(InterpretedSurfaceRun Run, int Slot, Vector3 Center, Vector3 Right,
        Vector3 Up, float Width, float Height, float Depth, int Bays = 1, int Winding = 0, bool Focal = false);

    // Intersect a row with both ends of the inset band in the local plane of a convex brush
    // winding. A sloped edge reduces the available width. Never bridge distinct windings or holes.
    private static IEnumerable<Panel> PanelSites(RoomSolveContext ctx, InterpretedSurfaceRun run, DecorKitRule rule)
    {
        if (run.IsPatch || run.Class == SurfaceClass.Step || run.Area < 2400) yield break;
        Vector3 n = run.Normal;
        bool wall = run.Class == SurfaceClass.Wall;
        bool floor = n.Z > .45f;
        float depth = MathF.Min(rule.ReliefDepth, floor ? .84f : wall ? 7.5f : 6f);
        Vector3 r = Vector3.Normalize(Vector3.Cross(MathF.Abs(n.Z) > .995f ? Vector3.UnitY : Vector3.UnitZ, n));
        Vector3 u = Vector3.Normalize(Vector3.Cross(n, r));
        int slot = 0;
        int polygon = 0;
        foreach (var winding in run.Polygons)
        {
            polygon++;
            if (winding.Length < 3) continue;
            var origin = winding[0];
            var poly = new Vector2[winding.Length];
            for (int i = 0; i < poly.Length; i++)
            {
                var v = winding[i] - origin;
                poly[i] = new(Vector3.Dot(v, r), Vector3.Dot(v, u));
            }
            float bottom = poly.Min(v => v.Y) + (wall ? 15 : 5);
            float top = poly.Max(v => v.Y) - (wall ? 18 : 5);
            float minH = 42f;
            if (top - bottom < minH) continue;
            float targetHeight = Math.Max(72, rule.Height) * (floor ? 1.5f : 1);
            int rows = Math.Clamp((int)MathF.Round((top - bottom) / targetHeight), 1, 16);
            float step = (top - bottom) / rows;
            float height = Math.Min(step - 2, targetHeight * 1.5f);
            for (int row = 0; row < rows; row++)
            {
                float y = bottom + step * (row + .5f);
                float lo = float.NegativeInfinity, hi = float.PositiveInfinity;
                foreach (float cut in new[] { y - height * .5f, y + height * .5f })
                {
                    float left = float.PositiveInfinity, right = float.NegativeInfinity;
                    for (int i = 0; i < poly.Length; i++)
                    {
                        var a = poly[i];
                        var b = poly[(i + 1) % poly.Length];
                        if (MathF.Abs(b.Y - a.Y) < .0001f || (cut - a.Y) * (cut - b.Y) > 0) continue;
                        float x = a.X + (b.X - a.X) * ((cut - a.Y) / (b.Y - a.Y));
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                    }
                    lo = Math.Max(lo, left + 6);
                    hi = Math.Min(hi, right - 6);
                }
                if (wall && ctx.FittedEnds.TryGetValue((run.Id, true), out var start))
                    lo = Math.Max(lo, Vector3.Dot(start - origin, r) + 6);
                if (wall && ctx.FittedEnds.TryGetValue((run.Id, false), out var end))
                    hi = Math.Min(hi, Vector3.Dot(end - origin, r) - 6);
                float minWidth = Math.Max(36, rule.MinSpan);
                if (hi - lo < minWidth) continue;
                float targetWidth = Math.Max(64, rule.Width) * (floor ? 1.5f : 1);
                int cols = Math.Clamp((int)MathF.Round((hi - lo) / targetWidth), 1, 24);
                float pitch = (hi - lo) / cols;
                float width = Math.Min(pitch - 3, targetWidth * 1.5f);
                if (width < minWidth - 3 || (rule.MaxSpan > 0 && width > rule.MaxSpan)) continue;
                for (int col = 0; col < cols; col++)
                {
                    Vector3 center = origin + r * (lo + pitch * (col + .5f)) + u * y;
                    yield return new(run, slot++, center, r, u, width, height, depth, Winding: polygon);
                }
            }
        }
    }

    // The existing panel slots are conservative rectangles on convex windings. Reclaim
    // only their known edge insets (1.5 per panel and 6 per winding), never an air gap.
    private static IEnumerable<Panel> AssemblePanels(IEnumerable<Panel> sites, RoomSolveContext ctx, DecorKitRule rule,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides)
    {
        var walls = new List<Panel>();
        foreach (var p in sites)
        {
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", p.Run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: "face", slotIndex: p.Slot);
            if (p.Run.Class == SurfaceClass.Wall && Math.Abs(p.Run.Normal.Z) < .00001f
                && p.Height >= 68 && p.Width >= 58 && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)
                && EvaluateNoDecorationMask(masks, p.Center, ctx.Room.Key) < .35f)
                walls.Add(p);
            else yield return p;
        }
        static int Snap(float x) => (int)MathF.Round(x * 32);
        foreach (var row in walls.GroupBy(p => (Snap(p.Center.Z), Snap(p.Height), Snap(p.Run.Normal.X * 1024),
            Snap(p.Run.Normal.Y * 1024), Snap(Vector3.Dot(p.Run.Normal, p.Center)), p.Run.DominantMaterial)))
        {
            var sorted = row.OrderBy(p => Vector3.Dot(p.Center, p.Right)).ToArray();
            for (int i = 0; i < sorted.Length;)
            {
                var first = sorted[i];
                var last = first;
                int j = i + 1;
                float span = first.Width;
                int limit = 2 + (int)(DecorDeterministicHash.UnitFloat(ctx.Room.Id, first.Run.Id, $"span{first.Slot}") * 3);
                if (sorted.Length - i == 3) limit = 3;
                while (j < sorted.Length && j - i < limit)
                {
                    var next = sorted[j];
                    float gap = Vector3.Dot(next.Center - last.Center, first.Right) - (last.Width + next.Width) * .5f;
                    float allowance = last.Run == next.Run && last.Winding == next.Winding ? 3 : 15;
                    if (gap < 0 || gap > allowance + .015f || span + gap + next.Width > 680
                        || (rule.MaxSpan > 0 && span + gap + next.Width > rule.MaxSpan)) break;
                    var joint = last.Center + first.Right * ((last.Width + gap) * .5f);
                    bool Valid(Vector3 point) => sampler.HasBacking(point, first.Run.Normal, first.Depth + 2)
                        && EvaluateNoDecorationMask(masks, point, ctx.Room.Key) < .35f;
                    var dy = first.Up * (.48f * first.Height);
                    if (!Valid(joint) || !Valid(joint + dy) || !Valid(joint - dy)) break;
                    span += gap + next.Width;
                    last = next;
                    j++;
                }
                yield return first with
                {
                    Center = first.Center + first.Right * ((span - first.Width) * .5f),
                    Width = span,
                    Bays = j - i
                };
                i = j;
            }
        }
    }

    // Composition follows assembly. Reserve whole elevations before the density roll so
    // Detail can reveal more landmarks without shuffling the ones already present.
    private static IEnumerable<Panel> ComposeElevations(IEnumerable<Panel> assembled, RoomSolveContext ctx,
        DecorKitRule rule, DecorFieldSampler sampler, OverrideIndex overrides)
    {
        var candidates = new List<(Panel Site, float Priority, bool Explicit)>();
        var selected = new List<Panel>();
        var flights = sampler.Map.Features.Where(f => f.Kind == InterpretedFeatureKind.Stairs &&
            !f.Ignored && f.RoomId == ctx.Room.Id && f.StepCount >= 3).ToArray();
        foreach (var p in assembled)
        {
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", p.Run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: p.Bays > 1 ? "arcade" : "face", slotIndex: p.Slot);
            bool edited = overrides.ByAnchor.ContainsKey(anchor.AnchorKey);
            // Floor plates compete with pickups. Ceiling medallions compete with the light kit.
            if (!edited && (p.Run.Class != SurfaceClass.Wall || p.Width < 78 || p.Height < 86 ||
                MathF.Abs(p.Run.Normal.Z) > .01f || p.Width > p.Height * 4.3f)) continue;
            if (!sampler.Map.Voxels.TryGetCell(p.Center + p.Run.Normal *
                Math.Max(12, sampler.Map.Voxels.CellSize * .75f), out var air) && !edited) continue;
            // Leave one player width beside a stair flight clear through the rise.
            // A screen mounted behind a stair stringer can otherwise look half buried.
            if (!edited && flights.Length != 0)
            {
                var extent = Vector3.Abs(p.Right) * (p.Width * .5f) + Vector3.UnitZ * (p.Height * .5f)
                    + new Vector3(32, 32, 0);
                var front = p.Center + p.Run.Normal * p.Depth;
                Vector3 lo = Vector3.Min(p.Center, front) - extent, hi = Vector3.Max(p.Center, front) + extent;
                if (flights.Any(f => lo.X < f.BoundsMax.X && lo.Y < f.BoundsMax.Y && lo.Z < f.BoundsMax.Z &&
                    hi.X > f.BoundsMin.X && hi.Y > f.BoundsMin.Y && hi.Z > f.BoundsMin.Z)) continue;
            }
            // Prefer broad upper fields above the local floor, including raised walkways.
            float score = Math.Min(p.Width, 380) * Math.Min(p.Height, 200);
            score *= air.FloorHeight < 86 ? .42f : air.FloorHeight > 380 ? .72f : 1;
            score *= .91f + .18f * DecorDeterministicHash.UnitFloat(ctx.Seed, p.Run.Id, $"field{p.Slot}");
            // An edit forces eligibility, while the original priority still determines
            // the motif. Pinning a focal screen must not turn it into a side screen.
            candidates.Add((p, score, edited));
        }
        foreach (var (p, _, edited) in candidates.OrderByDescending(c => c.Priority))
        {
            bool Crowds(Panel other)
            {
                float dot = Vector3.Dot(other.Run.Normal, p.Run.Normal);
                if (dot < -.5f) return false;
                var delta = other.Center - p.Center;
                if (dot < .99f || Math.Abs(Vector3.Dot(delta, p.Run.Normal)) > 16)
                    return delta.LengthSquared() < 224 * 224;
                float gap = Math.Abs(Vector3.Dot(delta, p.Right)) - .5f * (p.Width + other.Width);
                // Allow independent fields across a doorway-sized break in the source.
                float separation = p.Run == other.Run ? 160 : 88;
                return gap < separation && Math.Abs(delta.Z) < 360;
            }
            if (!edited && selected.Any(Crowds)) continue;
            // Keep one signature per neighbourhood. Flanking screens retain the same
            // proportions and materials, without another glowing badge or medallion.
            bool focal = (p.Bays > 1 || p.Width > 115) &&
                !selected.Any(s => s.Focal && Vector3.DistanceSquared(p.Center, s.Center) < 610 * 610);
            var field = p with { Focal = focal };
            selected.Add(field);
            yield return field;
        }
    }

    private static void ApplyPanels(RoomSolveContext ctx, DecorKitRule rule, List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (rule.Kind != DecorKitRuleKind.Module || !DecorKitGeometry.IsPanel(rule.ProfileOrModuleId)) return;
        ApplyWallReturns(ctx, rule, surfaces, sampler, masks, overrides, pieces, lights);
        // Stable per-room quotas keep incremental solves identical to a full solve. Prioritize
        // locations near playable air over distant scenery, then interleave rows and surfaces.
        int budget = 2 + 3200 * surfaces.Count / Math.Max(1, sampler.Map.Surfaces.Count);
        var candidates = new List<(float Score, Panel Site)>();
        var grid = sampler.Map.Voxels;
        foreach (var run in surfaces)
        {
            if (ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(run.DominantMaterial)
                && !VmapBrush.IsToolMaterial(run.DominantMaterial)) continue;
            if (run.Class != SurfaceClass.Wall && overrides.ByAnchor.Count == 0) continue;
            foreach (var p in PanelSites(ctx, run, rule))
            {
                if (!grid.TryGetCell(p.Center + run.Normal * Math.Max(12, grid.CellSize * .75f), out var air) || air.InLiquid) continue;
                float cost = Math.Min(500, air.FloorHeight) * .003f + (run.Normal.Z > .45f ? .7f : 0)
                    + DecorDeterministicHash.UnitFloat(ctx.Seed, run.Id, $"panel{p.Slot}");
                candidates.Add((cost, p));
            }
        }

        var fixtures = pieces.Where(p => p.RoomId == ctx.Room.Id && p.TargetClass is
            DecorTargetClass.WallBay or DecorTargetClass.Doorway or DecorTargetClass.Window
            && !p.IsSoft).ToArray();
        var funded = new List<Panel>();
        foreach (var (_, p) in candidates.OrderBy(c => c.Score))
        {
            var run = p.Run;
            var n = run.Normal;
            var center = p.Center;
            // Test the perimeter as well as the centre against intersecting brushes, recessed
            // trim and other layers. The fairness pass additionally checks door and route volumes.
            bool Supported(float x, float y) => sampler.HasBacking(center + p.Right * (p.Width * x)
                + p.Up * (p.Height * y), n, p.Depth + 2);
            if (!Supported(0, 0) || !Supported(-.49f, -.49f) || !Supported(.49f, -.49f)
                || !Supported(-.49f, .49f) || !Supported(.49f, .49f)
                || !Supported(-.49f, 0) || !Supported(.49f, 0) || !Supported(0, -.49f) || !Supported(0, .49f)) continue;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: "face", slotIndex: p.Slot);
            if (run.Class == SurfaceClass.Wall && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey))
            {
                bool Conflicts(DecorSolvedPiece item)
                {
                    if (Vector3.Dot(item.AnchorNormal, n) < .999f) return false;
                    var delta = (item.BoundsMax + item.BoundsMin) * .5f - center;
                    var half = (item.BoundsMax - item.BoundsMin) * .5f;
                    bool Overlaps(Vector3 axis, float extent) => Math.Abs(Vector3.Dot(delta, axis))
                        < extent + Vector3.Dot(half, Vector3.Abs(axis)) - .15f;
                    return Overlaps(n, p.Depth) && Overlaps(p.Right, p.Width * .5f) && Overlaps(p.Up, p.Height * .5f);
                }
                if (fixtures.Any(Conflicts)) continue;
            }
            // Reserve the slot before the density roll so raising Detail never evicts another panel.
            if (--budget < 0 && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)
                && !overrides.ByAnchor.ContainsKey((anchor with { SubSlot = "arcade" }).AnchorKey)) continue;
            funded.Add(p);
        }

        var assembled = AssemblePanels(funded, ctx, rule, sampler, masks, overrides);
        foreach (var p in ComposeElevations(assembled, ctx, rule, sampler, overrides))
        {
            var run = p.Run;
            var n = run.Normal;
            var center = p.Center;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", run.Id, rule.ProfileOrModuleId, rule.Kind,
                subSlot: p.Bays > 1 ? "arcade" : "face", slotIndex: p.Slot);
            float density = n.Z > .45f ? .44f : n.Z < -.45f ? .82f : 1;
            if (!EvaluateCandidateDecision(ctx, rule, anchor, center, masks, overrides, out var ov,
                out string profile, out bool pinned, out bool swapped, density)) continue;
            if (!DecorKitGeometry.IsPanel(profile)) profile = rule.ProfileOrModuleId;
            var role = n.Z > .45f ? SurfaceRole.FloorTrim : rule.MaterialRole;
            ResolvePieceMaterial(ctx, role, out var mat, out var grade);
            var spec = new DecorModuleSpec(center - p.Up * (.5f * p.Height), p.Right, p.Up, n,
                p.Width, p.Height, p.Depth, p.Depth, 4, ResolveUvScale(ctx, role),
                DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, anchor.AnchorKey));
            var mesh = run.Class == SurfaceClass.Wall && !swapped &&
                ((ctx.Theme.Id == "dojo" && profile == "lattice") ||
                 (ctx.Theme.Id == "canopy_lab" && profile == "carapace"))
                ? DecorKitGeometry.GenerateFeatureScreen(profile, spec, mat, grade, p.Focal)
                : p.Bays > 1 ? DecorKitGeometry.GenerateArcade(profile, spec, p.Bays, mat, grade)
                : DecorKitGeometry.GenerateModule(profile, spec, mat, grade);
            for (int i = 0; i < mesh.Colors.Count; i++)
                if (mesh.Colors[i].W == 0) mesh.Colors[i] = new(rule.LightColor, 0);
            FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, swapped, mesh, center, n, pieces, lights);
        }
    }
}
