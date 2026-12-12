using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    private readonly record struct Panel(InterpretedSurfaceRun Run, int Slot, Vector3 Center, Vector3 Right,
        Vector3 Up, float Width, float Height, float Depth);

    // Intersect a row with both ends of the inset band in the local plane of a convex brush
    // winding. A sloped edge reduces the available width. Never bridge distinct windings or holes.
    private static IEnumerable<Panel> PanelSites(InterpretedSurfaceRun run, DecorKitRule rule)
    {
        if (run.IsPatch || run.Class == SurfaceClass.Step || run.Area < 2400) yield break;
        Vector3 n = run.Normal;
        bool wall = run.Class == SurfaceClass.Wall;
        bool floor = n.Z > .45f;
        float depth = MathF.Min(rule.ReliefDepth, floor ? .84f : wall ? 7.5f : 6f);
        Vector3 r = Vector3.Normalize(Vector3.Cross(MathF.Abs(n.Z) > .995f ? Vector3.UnitY : Vector3.UnitZ, n));
        Vector3 u = Vector3.Normalize(Vector3.Cross(n, r));
        int slot = 0;
        foreach (var winding in run.Polygons)
        {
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
                    yield return new(run, slot++, center, r, u, width, height, depth);
                }
            }
        }
    }

    private static void ApplyPanels(RoomSolveContext ctx, DecorKitRule rule, List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (rule.Kind != DecorKitRuleKind.Module || !DecorKitGeometry.IsPanel(rule.ProfileOrModuleId)) return;
        // Stable per-room quotas keep incremental solves identical to a full solve. Prioritize
        // locations near playable air over distant scenery, then interleave rows and surfaces.
        int budget = 2 + 3200 * surfaces.Count / Math.Max(1, sampler.Map.Surfaces.Count);
        var candidates = new List<(float Score, Panel Site)>();
        var grid = sampler.Map.Voxels;
        foreach (var run in surfaces)
        {
            if (ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(run.DominantMaterial)
                && !VmapBrush.IsToolMaterial(run.DominantMaterial)) continue;
            foreach (var p in PanelSites(run, rule))
            {
                if (!grid.TryGetCell(p.Center + run.Normal * Math.Max(12, grid.CellSize * .75f), out var air) || air.InLiquid) continue;
                float cost = Math.Min(500, air.FloorHeight) * .003f + (run.Normal.Z > .45f ? .7f : 0)
                    + DecorDeterministicHash.UnitFloat(ctx.Seed, run.Id, $"panel{p.Slot}");
                candidates.Add((cost, p));
            }
        }

        foreach (var (_, p) in candidates.OrderBy(c => c.Score))
        {
            var run = p.Run;
            var n = run.Normal;
            var center = p.Center;
            // Test the perimeter as well as the centre against intersecting brushes, recessed
            // trim and other layers. The fairness pass additionally checks door and route volumes.
            bool Supported(float x, float y) => sampler.HasBacking(center + p.Right * (p.Width * x)
                + p.Up * (p.Height * y), n, p.Depth + 2);
            if (!Supported(0,0) || !Supported(-.49f,-.49f) || !Supported(.49f,-.49f)
                || !Supported(-.49f,.49f) || !Supported(.49f,.49f)
                || !Supported(-.49f,0) || !Supported(.49f,0) || !Supported(0,-.49f) || !Supported(0,.49f)) continue;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "panel", run.Id, rule.ProfileOrModuleId,
                rule.Kind, subSlot: "face", slotIndex: p.Slot);
            // Reserve the slot before the density roll so raising Detail never evicts another panel.
            if (--budget < 0 && !overrides.ByAnchor.ContainsKey(anchor.AnchorKey)) continue;
            float density = n.Z > .45f ? .44f : n.Z < -.45f ? .82f : 1;
            if (!EvaluateCandidateDecision(ctx, rule, anchor, center, masks, overrides, out var ov,
                out string profile, out bool pinned, out bool swapped, density)) continue;
            if (!DecorKitGeometry.IsPanel(profile)) profile = rule.ProfileOrModuleId;
            var role = n.Z > .45f ? SurfaceRole.FloorTrim : rule.MaterialRole;
            ResolvePieceMaterial(ctx, role, out var mat, out var grade);
            var spec = new DecorModuleSpec(center - p.Up * (.5f * p.Height), p.Right, p.Up, n,
                p.Width, p.Height, p.Depth, p.Depth, 4, ResolveUvScale(ctx, role),
                DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, anchor.AnchorKey));
            var mesh = DecorKitGeometry.GenerateModule(profile, spec, mat, grade);
            for (int i = 0; i < mesh.Colors.Count; i++)
                if (mesh.Colors[i].W == 0) mesh.Colors[i] = new(rule.LightColor, 0);
            FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, swapped, mesh, center, n, pieces, lights);
        }
    }
}
