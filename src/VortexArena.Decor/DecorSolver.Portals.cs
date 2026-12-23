using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public sealed partial class DecorFieldSampler
{
    // A faceted arch can fall entirely inside one room. Its passage must pass
    // the same standing player hull and step checks as a rectangular doorway.
    internal bool TraversableArch(Vector3 threshold, Vector3 normal) =>
        HasTread(threshold, 2) && HasRoute(threshold, normal, 32);
}

public static partial class DecorSolver
{
    private static void ApplyPortalFrames(RoomSolveContext ctx, DecorKitRule rule,
        List<InterpretedSurfaceRun> walls, List<InterpretedFeature> features,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (rule.Kind != DecorKitRuleKind.Module || rule.ReliefDepth < 1) return;
        foreach (var wall in walls)
        {
            if (wall.Height < 96 || wall.SpanLength < 96 || wall.Polygons.Count < 3 ||
                Math.Abs(wall.Normal.Z) > .001f) continue;
            var bases = DecorWallLayout.Strips(wall, wall.FootStart.Z, 4);
            var n = wall.Normal;
            var right = Vector3.Cross(Vector3.UnitZ, n);
            for (int i = 1; i < bases.Count; i++)
            {
                var start = bases[i-1].B;
                var end = bases[i].A;
                float gap = Vector3.Dot(end - start, right);
                if (gap is < 64 or > 320 || !SpanFits(gap, rule)) continue;
                var threshold = (start + end) * .5f;
                if (features.Any(f => f.Kind == InterpretedFeatureKind.Doorway &&
                    Vector3.Distance(f.Center with { Z = f.ClearMin.Z }, threshold) < Math.Max(f.Depth, 32))) continue;
                var path = TraceArch(wall, start, end, right, sampler);
                if (path == null) continue;
                var crown = threshold with { Z = path.Max(p => p.Z) };
                if (crown.Z - threshold.Z < Math.Max(76, rule.MinHeightAboveFloor) ||
                    crown.Z - threshold.Z > 256 || !sampler.TraversableArch(threshold, n)) continue;
                var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "wallrun", wall.Id, rule.ProfileOrModuleId,
                    rule.Kind, "portal", i - 1);
                if (!EvaluateCandidateDecision(ctx, rule, anchor, crown, masks, overrides,
                    out var ov, out string profile, out bool pinned, out bool swapped)) continue;

                // Land on the actual skirting. Its relief may already turn the
                // corner into the passage. A cleared sill starts at the floor.
                float Base(Vector3 p)
                {
                    float z = p.Z;
                    foreach (var piece in pieces)
                        if (piece.TargetClass == DecorTargetClass.WallFoot &&
                            Math.Abs(piece.BoundsMin.Z - p.Z) < .1f &&
                            Vector3.DistanceSquared(p, Vector3.Clamp(p, piece.BoundsMin, piece.BoundsMax)) < .1f)
                            z = Math.Max(z, piece.BoundsMax.Z);
                    return z;
                }
                path[0] = start with { Z = Base(start) };
                path[^1] = end with { Z = Base(end) };
                if (path[1].Z - path[0].Z < 6 || path[^2].Z - path[^1].Z < 6) continue;
                float depth = Math.Min(rule.ReliefDepth, 8);
                var miters = new Vector3[path.Count];
                for (int k = 0; k < path.Count; k++)
                {
                    Vector3 Out(int j) => Vector3.Normalize(Vector3.Cross(n, path[j+1] - path[j]));
                    var a = Out(Math.Max(0, k-1));
                    var b = Out(Math.Min(k, path.Count-2));
                    miters[k] = (a + b) / (1 + Vector3.Dot(a, b));
                }
                bool Fits(float width)
                {
                    for (int j = 1; j < path.Count; j++)
                    {
                        int count = (int)MathF.Ceiling(Vector3.Distance(path[j-1], path[j]) / 8);
                        for (int k = 0; k <= count; k++)
                        {
                            var t = (float)k / count;
                            var p = Vector3.Lerp(path[j-1], path[j], t);
                            var m = Vector3.Lerp(miters[j-1], miters[j], t);
                            for (int s = 0; s <= 2; s++)
                            {
                                var probe = p + m * (1 + width * s * .5f);
                                if (!sampler.HasBacking(probe, n, depth + 1) ||
                                    (!pinned && EvaluateNoDecorationMask(masks, probe, ctx.Room.Key) >= .35f)) return false;
                            }
                        }
                    }
                    return true;
                }
                float width = Math.Min(14, gap * .1f);
                while (width >= 6 && !Fits(width)) width -= 2;
                if (width < 6) continue;
                ResolvePieceMaterial(ctx, rule.MaterialRole, out string material, out DecorColorGrade grade);
                // An architrave on the front face alone vanishes from the
                // reverse angle. Check the thickness of every real jamb and
                // soffit before wrapping a thin contrasting lining inside.
                float reveal = 0;
                if (!swapped && ctx.Theme.Joinery is "dojo" or "cathedral" or "canopy_lab")
                {
                    for (float back = 2; back <= 20; back += 2)
                    {
                        bool seated = true;
                        for (int k = 1; k < path.Count && seated; k++)
                        {
                            var span = path[k]-path[k-1];
                            var inward = Vector3.Normalize(Vector3.Cross(span,n));
                            int stations = Math.Max(2,(int)MathF.Ceiling(span.Length()/6));
                            for (int j=0; j<stations; j++)
                            {
                                var p = path[k-1]+span*((j+.5f)/stations)-back*n;
                                if (sampler.HasBacking(p,inward) &&
                                    (pinned || EvaluateNoDecorationMask(masks,p,ctx.Room.Key) < .35f)) continue;
                                seated = false;
                                break;
                            }
                        }
                        if (!seated) break;
                        reveal = back;
                    }
                }
                var mesh = DecorKitGeometry.GeneratePortal(profile, threshold, right, n, path, miters, width,
                    depth, ResolveUvScale(ctx, rule.MaterialRole), material, grade,swapped ? "" : ctx.Theme.Joinery, reveal);
                var frame = FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, swapped, mesh, crown, n, pieces, lights);
                if (frame != null && reveal >= 8 && (ov == null ||
                    (ov.NudgeOffset == Vector3.Zero && Math.Abs(ov.YawOffsetDeg) <= .001f)))
                    frame.PortalReveal = new(gap*.5f, crown.Z-Math.Max(path[0].Z,path[^1].Z), reveal);
            }
        }
    }

    // Follow one unambiguous, convex run of exposed brush edges from left
    // jamb to right jamb. An opening between disconnected panels has no crown.
    private static List<Vector3>? TraceArch(InterpretedSurfaceRun wall, Vector3 start, Vector3 end,
        Vector3 right, DecorFieldSampler sampler)
    {
        var path = new List<Vector3> { start };
        var n = wall.Normal;
        Vector3 previous = Vector3.UnitZ;
        bool faceted = false;
        while (path.Count < 20)
        {
            var p = path[^1];
            Vector3? next = null;
            foreach (var poly in wall.Polygons)
            for (int j = 0; j < poly.Length; j++)
            {
                if (Vector3.DistanceSquared(poly[j], p) > .01f) continue;
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    var q = poly[(j + sign + poly.Length) % poly.Length];
                    if (Vector3.DistanceSquared(q, p) < 16 || q.Z < start.Z - .05f ||
                        Vector3.Dot(q-end, right) > .05f || Vector3.Dot(q-p, right) < -.05f) continue;
                    var t = Vector3.Normalize(q-p);
                    if (Vector3.Dot(t, previous) < -.001f || t.Z > previous.Z + .001f) continue;
                    var side = Vector3.Cross(n, t) * 2;
                    var mid = (p+q) * .5f;
                    if (!sampler.HasBacking(mid + side, n) || sampler.HasBacking(mid - side, n)) continue;
                    if (next.HasValue && Vector3.DistanceSquared(next.Value, q) > .01f) return null;
                    next = q;
                }
            }
            if (next is not { } point) return null;
            previous = Vector3.Normalize(point-p);
            if (path.Count == 1 && previous.Z < .999f) return null;
            if (Math.Abs(previous.Z) is > .01f and < .999f) faceted = true;
            path.Add(point);
            if (Vector3.DistanceSquared(point, end) < .01f)
                return faceted && previous.Z < -.999f ? path : null;
        }
        return null;
    }
}
