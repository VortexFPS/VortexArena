using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    // Floor infills around a quadratic bend need not be collision brushes.
    // Trace straight decks first, then use the actual tessellation of nearby
    // horizontal patches. A patch's bounding box alone also covers air.
    private sealed class DeckSupport(DecorFieldSampler sampler, List<InterpretedSurfaceRun> surfaces)
    {
        private readonly InterpretedSurfaceRun[] _floors = surfaces.Where(s =>
            s.Class is SurfaceClass.Floor or SurfaceClass.Slope && s.Normal.Z > .7f &&
            (!s.IsPatch || s.BoundsMax.Z - s.BoundsMin.Z < .05f)).ToArray();
        private readonly Dictionary<int, List<(Vector2 A, Vector2 B, Vector2 C)>> _triangles = new();

        public bool Under(Vector3 point)
        {
            if (sampler.HasBacking(point, Vector3.UnitZ, 8)) return true;
            var p = new Vector2(point.X, point.Y);
            foreach (var face in _floors)
            {
                if (Vector3.DistanceSquared(point, Vector3.Clamp(point, face.BoundsMin, face.BoundsMax)) > .04f) continue;
                if (!face.IsPatch)
                {
                    // An embedded bolt, stop or wedge can obscure the upward ray.
                    // Continue under it only on a real, coplanar floor polygon.
                    foreach (var poly in face.Polygons)
                    {
                        if (poly.Length < 3 || Math.Abs(Vector3.Dot(point - poly[0], face.Normal)) > .08f) continue;
                        float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
                        for (int j = 0; j < poly.Length; j++)
                        {
                            var a = poly[j] - point;
                            var b = poly[(j+1) % poly.Length] - point;
                            float d = a.X * b.Y - b.X * a.Y;
                            lo = Math.Min(lo, d);
                            hi = Math.Max(hi, d);
                        }
                        if (lo >= -.01f || hi <= .01f) return true;
                    }
                    continue;
                }
                int id = face.SourceFaces[0].FaceIndex;
                if (!_triangles.TryGetValue(id, out var tris))
                {
                    if (!sampler.Patches.TryGetValue(id, out var patch)) continue;
                    var doc = new VmapDocument();
                    doc.Patches.Add(patch);
                    _triangles[id] = tris = [];
                    foreach (var grid in VmapGeometryBuilder.BuildSurfaces(doc))
                    {
                        Vector2 At(int i)
                        {
                            var v = grid.Positions[grid.Indices[i]];
                            return new(v.X, v.Y);
                        }
                        for (int j = 0; j < grid.Indices.Count; j += 3)
                        {
                            var a = At(j);
                            var b = At(j+1);
                            var c = At(j+2);
                            if (Math.Abs(Cross(b-a, c-a)) > .001f) tris.Add((a, b, c));
                        }
                    }
                }
                foreach (var (a, b, c) in tris)
                {
                    float u = Cross(b-a, p-a), v = Cross(c-b, p-b), w = Cross(a-c, p-c);
                    if ((u >= -.01f && v >= -.01f && w >= -.01f) ||
                        (u <= .01f && v <= .01f && w <= .01f)) return true;
                }
            }
            return false;
        }

        private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    }

    private static DecorPieceAnchorId Inlay(DecorPieceAnchorId anchor) =>
        anchor with { SubSlot = "inlay_" + anchor.SubSlot };

    private static void AddDeckInlay(RoomSolveContext ctx, DecorKitRule rule, WallStrip strip,
        Vector3 a, Vector3 b, WallStrip? prev, WallStrip? next, float offset, float scale, DeckSupport decks,
        string material, DecorColorGrade grade, IReadOnlyList<DecorPaintedMaskChannel> masks,
        OverrideIndex overrides, List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        var n = strip.Normal;
        float width = Math.Clamp(strip.Relief * 1.6f, 6, 12);
        // Share both the miter and width at a joint. Narrow short returns locally
        // so that the inward offset never crosses itself.
        Vector3 Inward(WallStrip? neighbour)
        {
            if (neighbour == null) return -n * width;
            var m = (n + neighbour.Normal) / (1 + Vector3.Dot(n, neighbour.Normal));
            float side = MathF.Sqrt(Math.Max(0, m.LengthSquared() - 1));
            float length = Math.Min(Vector3.Distance(strip.A, strip.B), Vector3.Distance(neighbour.A, neighbour.B));
            return -m * Math.Min(width, .44f * length / Math.Max(.01f, side));
        }
        a.Z += strip.Height;
        b.Z += strip.Height;
        var u = Inward(prev);
        var v = Inward(next);
        int count = Math.Clamp((int)MathF.Ceiling(Vector3.Distance(a, b) / 16), 2, 256);
        for (int i = 0; i < count; i++)
        {
            float t = (i + .5f) / count;
            var edge = Vector3.Lerp(a, b, t);
            var inward = Vector3.Lerp(u, v, t);
            if (!decks.Under(edge + inward * .2f) || !decks.Under(edge + inward * .98f)) return;
        }
        var anchor = Inlay(strip.Anchor);
        var center = (a + b) * .5f + (u + v) * .25f;
        if (!EvaluateCandidateDecision(ctx, rule, anchor, center, masks, overrides, out var ov,
            out string profile, out bool pinned, out bool swapped, connected: true)) return;
        var normal = Vector3.Normalize(Vector3.Cross(n, b - a));
        var mesh = DecorKitGeometry.DeckInlay(a, b, u, v, normal, offset, scale, material, grade);
        var piece = FinalizeAndAddPiece(ctx, rule, anchor, profile, ov, pinned, swapped, mesh,
            center, normal, pieces, lights);
        if (piece == null) return;
        // Keep the visible side independent of an inlay blocked by a pickup.
        // The return, however, needs all its chords and both adjoining caps.
        if (strip.RoundSupports is not { } supports)
        {
            piece.RoundSupports = [strip.Anchor.PieceId];
            return;
        }
        var needed = new List<string>(supports);
        foreach (var id in supports)
            if (DecorPieceAnchorId.TryParse(id, out var support)) needed.Add(Inlay(support).PieceId);
        piece.RoundSupports = needed.ToArray();
    }
}
