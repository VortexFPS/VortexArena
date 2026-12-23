using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    private readonly record struct ReturnFace(InterpretedSurfaceRun Run, Vector3 Point, Vector3 Along);

    // A brush commonly extends one wall thickness behind its neighbour. Intersect
    // the two actual planes before fitting horizontal trim, panels or corner guards.
    // A long, exposed tail is never cut to make a synthetic joint.
    private static void FitWallEnds(RoomSolveContext ctx, List<InterpretedSurfaceRun> walls, DecorFieldSampler sampler)
    {
        var bins = new Dictionary<(int, int), List<ReturnFace>>();
        foreach (var wall in walls)
        {
            if (Math.Abs(wall.Normal.Z) > .00001f || wall.SpanLength < 24 || wall.Height < 60) continue;
            Vector3 t = Vector3.Normalize(wall.FootEnd - wall.FootStart);
            Visit(new(wall, wall.FootStart, t));
            Visit(new(wall, wall.FootEnd, -t));
        }

        void Visit(ReturnFace a)
        {
            int x = (int)MathF.Floor(a.Point.X / 128);
            int y = (int)MathF.Floor(a.Point.Y / 128);
            for (int i = x - 1; i <= x + 1; i++)
                for (int j = y - 1; j <= y + 1; j++)
                {
                    if (!bins.TryGetValue((i, j), out var group)) continue;
                    foreach (var b in group)
                    {
                        if (Math.Abs(Vector3.Dot(a.Run.Normal, b.Run.Normal)) > .42f) continue;
                        if (Math.Abs(a.Point.Z - b.Point.Z) > .1f || Math.Abs(a.Run.Height - b.Run.Height) > .1f) continue;
                        float ta = Vector3.Dot(a.Along, b.Run.Normal);
                        float tb = Vector3.Dot(b.Along, a.Run.Normal);
                        if (ta < .8f || tb < .8f) continue;
                        float da = Vector3.Dot(b.Point - a.Point, b.Run.Normal) / ta;
                        float db = Vector3.Dot(a.Point - b.Point, a.Run.Normal) / tb;
                        if (da < -.01f || db < -.01f || da + db < .1f
                            || da > Math.Min(64, a.Run.SpanLength * .4f) || db > Math.Min(64, b.Run.SpanLength * .4f)) continue;
                        if (!Concealed(a, da) || !Concealed(b, db)) continue;
                        var corner = (a.Point + a.Along * da + b.Point + b.Along * db) * .5f;
                        void Save(ReturnFace f)
                        {
                            var key = (f.Run.Id, f.Run.FootStart == f.Point);
                            // Several crossing walls can share a column. Ambiguity keeps the original end.
                            if (!ctx.FittedEnds.TryAdd(key, corner)) ctx.FittedEnds[key] = f.Point;
                        }
                        Save(a);
                        Save(b);
                    }
                }
            if (!bins.TryGetValue((x, y), out var bucket)) bins[(x, y)] = bucket = new();
            bucket.Add(a);
        }

        bool Concealed(ReturnFace f, float depth)
        {
            if (depth <= .1f) return true;
            for (int i = 0; i < 3; i++)
            {
                var p = f.Point + Vector3.UnitZ * (f.Run.Height * (.05f + .45f * i));
                if (sampler.HasBacking(p + f.Along * (depth * .5f), f.Run.Normal, 2)
                    || !sampler.HasBacking(p + f.Along * (depth + 5), f.Run.Normal, 2)) return false;
            }
            return true;
        }
    }

    private static IEnumerable<(Vector3 A, Vector3 B)> FittedStrips(RoomSolveContext ctx,
        InterpretedSurfaceRun run, float z, float height)
    {
        foreach (var (a, b) in DecorWallLayout.Strips(run, z, height))
        {
            var left = ctx.FittedEnds.TryGetValue((run.Id, true), out var start)
                && Vector3.DistanceSquared(a, run.FootStart with { Z = z }) < .01f ? start with { Z = z } : a;
            var right = ctx.FittedEnds.TryGetValue((run.Id, false), out var end)
                && Vector3.DistanceSquared(b, run.FootEnd with { Z = z }) < .01f ? end with { Z = z } : b;
            if (Vector3.Dot(right - left, b - a) > 0) yield return (left, right);
        }
    }

    // A vertical return is shared by two supported faces. Hash endpoints once per room,
    // then intersect the usable heights. Reject T junctions and short, oblique slivers.
    private static void ApplyWallReturns(RoomSolveContext ctx, DecorKitRule rule, List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (rule.ReliefDepth < 2 || ctx.Theme.KitRules.Any(r => r.TargetClass == DecorTargetClass.CornerEdge)) return;
        var joints = new Dictionary<(int, int), List<ReturnFace>>();
        foreach (var run in surfaces)
        {
            if (run.Class != SurfaceClass.Wall || run.IsPatch || Math.Abs(run.Normal.Z) > .00001f
                || run.Height < 60 || run.SpanLength < 24 || run.Polygons.Count == 0) continue;
            if (ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(run.DominantMaterial)
                && !VmapBrush.IsToolMaterial(run.DominantMaterial)) continue;
            var t = run.FootEnd - run.FootStart;
            t.Z = 0;
            if (t.LengthSquared() < 24 * 24) continue;
            t = Vector3.Normalize(t);
            void Add(Vector3 point, Vector3 along)
            {
                var key = ((int)MathF.Round(point.X * 8), (int)MathF.Round(point.Y * 8));
                if (!joints.TryGetValue(key, out var list)) joints[key] = list = new();
                list.Add(new(run, point, along));
            }
            Add(ctx.FittedEnds.GetValueOrDefault((run.Id, true), run.FootStart), t);
            Add(ctx.FittedEnds.GetValueOrDefault((run.Id, false), run.FootEnd), -t);
        }
        if (joints.Count == 0) return;

        // Fit the shoe and crown against the actual trim interval, including shortened
        // mouldings. A doorway cut can split a run so use only the strip at this end.
        var strips = new Dictionary<int, List<DecorSolvedPiece>>();
        for (int i = pieces.Count - 1; i >= 0 && pieces[i].RoomId == ctx.Room.Id; i--)
        {
            var p = pieces[i];
            if (p.LayerKind != DecorKitRuleKind.Sweep || p.TargetClass is not
                (DecorTargetClass.WallFoot or DecorTargetClass.WallHead)
                || !DecorPieceAnchorId.TryParse(p.PieceId, out var key)) continue;
            if (!strips.TryGetValue(key.AnchorIndex, out var group)) strips[key.AnchorIndex] = group = new();
            group.Add(p);
        }
        ResolvePieceMaterial(ctx, rule.MaterialRole, out var mat, out var grade);
        foreach (var list in joints.Values)
        {
            if (list.Count != 2) continue;
            var a = list[0];
            var b = list[1];
            float dot = Vector3.Dot(a.Run.Normal, b.Run.Normal);
            if (MathF.Abs(dot) > .42f) continue;
            float side = Vector3.Dot(a.Along, b.Run.Normal);
            if (side * Vector3.Dot(b.Along, a.Run.Normal) < .75f) continue;
            float bottom = Math.Max(a.Run.BoundsMin.Z, b.Run.BoundsMin.Z);
            float top = Math.Min(a.Run.BoundsMax.Z, b.Run.BoundsMax.Z);
            var point = (a.Point + b.Point) * .5f;
            void Trim(ReturnFace face)
            {
                if (!strips.TryGetValue(face.Run.Id, out var group)) return;
                foreach (var s in group)
                {
                    if (point.X < s.BoundsMin.X - .25f || point.X > s.BoundsMax.X + .25f
                        || point.Y < s.BoundsMin.Y - .25f || point.Y > s.BoundsMax.Y + .25f) continue;
                    if (s.TargetClass == DecorTargetClass.WallFoot) bottom = Math.Max(bottom, s.BoundsMax.Z);
                    else top = Math.Min(top, s.BoundsMin.Z);
                }
            }
            Trim(a);
            Trim(b);
            if (top - bottom < 44) continue;
            var upright = Vector3.UnitZ * (top - bottom);
            var start = point with { Z = bottom };
            var mid = start + upright * .5f;
            var n = Vector3.Normalize(a.Run.Normal + b.Run.Normal);
            bool Supported(ReturnFace face)
            {
                bool Reaches(Vector3 end) => Vector3.DistanceSquared(end, start) < .04f;
                if (!FittedStrips(ctx, face.Run, bottom, top - bottom).Any(s =>
                    (Reaches(s.A) || Reaches(s.B)) && Vector3.DistanceSquared(s.A, s.B) >= 64)) return false;
                for (int i = 0; i < 5; i++)
                {
                    var sample = start + upright * (.05f + i * .225f) + face.Along * 4.9f;
                    if (!sampler.HasBacking(sample, face.Run.Normal, 2.4f)
                        || EvaluateNoDecorationMask(masks, sample, ctx.Room.Key) >= .35f) return false;
                }
                return true;
            }
            if (!Supported(a) || !Supported(b)) continue;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "wallrun", a.Run.Id, rule.ProfileOrModuleId,
                rule.Kind, "return", b.Run.Id);
            if (!EvaluateCandidateDecision(ctx, rule, anchor, mid, masks, overrides,
                out var ov, out string profile, out bool pinned, out bool swapped)) continue;
            var mesh = DecorKitGeometry.GenerateReturn(start, upright, a.Run.Normal, b.Run.Normal,
                a.Along, b.Along, side > 0, profile, ResolveUvScale(ctx, rule.MaterialRole), mat, grade);
            // Anchor the relief measurement at the back of the wrap for both corner senses.
            float back = mesh.Vertices.Min(v => Vector3.Dot(v - mid, n));
            FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, swapped, mesh, mid + n * back, n, pieces, lights);
        }
    }
}
