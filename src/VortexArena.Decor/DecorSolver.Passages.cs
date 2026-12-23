using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    /// <summary>
    /// Looks for ground that no lamp and no sky reaches: tunnels under a sloped roof, low passages, dead ends. Each of these
    /// places gets a lamp of its theme, flat on an even ceiling, or else on the nearest upright wall.
    /// </summary>
    private static void LightPassages(InterpretedMap map, DecorFieldSampler sampler, IReadOnlyList<RoomSolveContext> contexts,
        IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides, List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights, int? onlyRoom = null)
    {
        const float Grid = 80, Eye = 44;
        var rooms = contexts.Where(c => c.Theme.Districts.Count > 0).ToDictionary(c => c.Room.Id);
        var dark = new Dictionary<(int X, int Y, int Z), (Vector3 P, float Clear, InterpretedSurfaceRun Run)>();
        foreach (var run in map.Surfaces.OrderBy(r => r.Id))
        {
            if (run.Normal.Z < MapInterpreter.MinWalkableNormalZ || run.IsPatch || run.Area < 2048 || !rooms.ContainsKey(run.RoomId)
                || onlyRoom is { } only && run.RoomId != only) continue;
            for (float y = MathF.Ceiling(run.BoundsMin.Y / Grid - .5f) * Grid + Grid / 2; y < run.BoundsMax.Y; y += Grid)
            for (float x = MathF.Ceiling(run.BoundsMin.X / Grid - .5f) * Grid + Grid / 2; x < run.BoundsMax.X; x += Grid)
            {
                var poly = run.Polygons.FirstOrDefault(q => Over(q, x, y));
                if (poly == null) continue;
                float z = poly[0].Z - ((x - poly[0].X) * run.Normal.X + (y - poly[0].Y) * run.Normal.Y) / run.Normal.Z;
                var p = new Vector3(x, y, z);
                if (!map.Voxels.IsPlayableAir(map.Voxels.WorldToVoxel(p + Vector3.UnitZ * Eye)) || sampler.Occupied(p + Vector3.UnitZ * 4) || !sampler.TraceRay(p + Vector3.UnitZ, Vector3.UnitZ, 2048, out float rise, out bool sky, out _) || sky || rise is < 71 or > 480) continue;
                dark[((int)MathF.Floor(x / Grid), (int)MathF.Floor(y / Grid), (int)MathF.Floor(z / 48))] = (p + Vector3.UnitZ * Eye, rise + 1, run);
            }
        }
        foreach (var light in lights) Reach(light.Position, light.Radius);
        if (dark.Count == 0) return;

        var slots = new Dictionary<int, int>();
        // The middle of the darkest areas first. One dark patch behind a crate needs no lamp.
        int Around(Vector3 p) => dark.Values.Count(d => Vector3.DistanceSquared(d.P, p) < 200 * 200 && !sampler.BlocksLight(p, Vector3.Normalize(d.P - p + Vector3.UnitX * .01f), MathF.Max(1, Vector3.Distance(d.P, p))));
        foreach (var (key, _) in dark.Select(d => (d.Key, Count: Around(d.Value.P))).Where(d => d.Count >= 3).OrderByDescending(d => d.Count).ThenBy(d => d.Key).ToArray())
        {
            if (!dark.TryGetValue(key, out var spot) || Around(spot.P) < 3) continue;
            var ctx = rooms[spot.Run.RoomId];
            var piece = Overhead(ctx, spot.P - Vector3.UnitZ * Eye, spot.Clear, spot.Run) ?? Beside(ctx, spot.P - Vector3.UnitZ * Eye, spot.Clear, spot.Run);
            if (piece == null) continue;
            var lamp = lights[^1];
            Reach(lamp.Position, lamp.Radius);
            dark.Remove(key);
        }

        void Reach(Vector3 at, float radius)
        {
            foreach (var (key, d) in dark.ToArray())
            {
                float far = Vector3.Distance(at, d.P);
                if (far < radius * .72f && (far < 8 || !sampler.BlocksLight(d.P, (at - d.P) / far, far))) dark.Remove(key);
            }
        }

        DecorSolvedPiece? Overhead(RoomSolveContext ctx, Vector3 ground, float clear, InterpretedSurfaceRun run)
        {
            if (clear < 92 || ctx.Theme.KitRules.FirstOrDefault(r => r.TargetClass == DecorTargetClass.CeilingCenter && HasLampPlan(ctx, r)) is not { } rule) return null;
            // A light panel is a long rectangle. Every other flat fitting is round.
            float radius = DecorKitGeometry.LampRadius(ctx.Theme.LampStyle, LampForm.Flush), broad = DecorKitGeometry.LampIsPanel(ctx.Theme.LampStyle) ? 23 : radius;
            // Stand in the middle of the passage, or where the ceiling between its ribs and beams is even.
            var middle = Centred(ground + Vector3.UnitZ * (clear - 12));
            var along = Run(middle);
            var side = new Vector3(-along.Y, along.X, 0);
            foreach (float across in new[] { 0f, 24, -24 })
            foreach (float on in new[] { 0f, 28, -28, 56, -56 })
            {
                var from = (middle + along * on + side * across) with { Z = ground.Z + Eye };
                if (Slope(from) is not { } seat || seat.At.Z - ground.Z < 92) continue;
                var x = Vector3.Normalize(along - seat.Up * Vector3.Dot(along, seat.Up));
                var y = Vector3.Cross(seat.Up, x);
                // Under the crown of a shallow vault, the sides of the ceiling come down a little over the edge of the plate.
                bool even = true;
                for (int i = 0; i < 8 && even; i++)
                {
                    var (s, c) = MathF.SinCos(MathF.Tau * i / 8);
                    if (broad < radius) (s, c) = (MathF.Sign(MathF.Round(s, 3)), MathF.Sign(MathF.Round(c, 3)));
                    even = sampler.HasBacking(seat.At + x * (c * radius) + y * (s * broad), -seat.Up, 4, 2.4f);
                }
                if (!even || DecorFairnessChecker.Crowds(map, seat.At - new Vector3(radius, radius, 20), seat.At + new Vector3(radius, radius, 0))) continue;
                if (Put(ctx, rule, run, seat.At, -seat.Up, clear, "ceiling_pendant", (material, grade, _) =>
                    DecorKitGeometry.GenerateLamp(ctx.Theme.LampStyle, LampForm.Flush, seat.At, along, 0, material, grade, seat.Up)) is { } lamp) return lamp;
            }
            return null;
        }

        // The ceiling above a point, and the direction into it. A ceiling steeper than 45 degrees is a wall.
        (Vector3 At, Vector3 Up)? Slope(Vector3 p)
        {
            Span<float> h = stackalloc float[3];
            for (int i = 0; i < 3; i++)
            {
                var q = p + (i == 1 ? Vector3.UnitX : i == 2 ? Vector3.UnitY : Vector3.Zero) * 6;
                if (!sampler.TraceRay(q, Vector3.UnitZ, 480, out h[i], out bool sky, out bool glass) || sky || glass) return null;
            }
            var up = Vector3.Normalize(new Vector3((h[0] - h[1]) / 6, (h[0] - h[2]) / 6, 1));
            return up.Z < .7f ? null : (p + Vector3.UnitZ * h[0], up);
        }

        DecorSolvedPiece? Beside(RoomSolveContext ctx, Vector3 ground, float clear, InterpretedSurfaceRun run)
        {
            var lamps = ctx.Theme.KitRules.Where(r => r.Kind == DecorKitRuleKind.LightFixture && r.TargetClass is DecorTargetClass.WallBay or DecorTargetClass.Pillar
                && DecorKitGeometry.IsWallLamp(r.ProfileOrModuleId)).OrderBy(r => r.RuleId, StringComparer.Ordinal).ToArray();
            if (lamps.Length == 0) return null;
            var rule = lamps[ctx.DistrictOf(run) % lamps.Length];
            float height = Math.Clamp(clear * .62f, 56, 104);
            var eye = ground + Vector3.UnitZ * height;
            (float Far, Vector3 At, Vector3 Normal)? best = null;
            for (int i = 0; i < 8; i++)
            {
                var (s, c) = MathF.SinCos(MathF.Tau * i / 8);
                var n = new Vector3(-c, -s, 0);
                if (!sampler.TraceRay(eye, -n, 320, out float far, out bool sky, out bool glass) || sky || glass || far < 20 || best is { } b && b.Far <= far) continue;
                var at = eye - n * far;
                // The plate of the lamp needs an even wall behind it.
                var side = new Vector3(-n.Y, n.X, 0);
                if (new[] { (0f, 0f), (10, 0), (-10, 0), (0, 18), (0, -18) }.All(o => sampler.HasBacking(at + side * o.Item1 + Vector3.UnitZ * o.Item2, n, 1.5f)
                    && !sampler.Occupied(at + side * o.Item1 + Vector3.UnitZ * o.Item2 + n * 6)) && !Crowds(at, n)) best = (far, at, n);
            }
            if (best is not { } wall) return null;
            // Where the wall is set out in bays, the lamp takes its place on the nearest pier, or in the middle of a bay.
            var across = new Vector3(-wall.Normal.Y, wall.Normal.X, 0);
            var host = pieces.Where(p => p.TargetClass == DecorTargetClass.WallField && Math.Abs(Vector3.Dot(p.AnchorPos - wall.At, wall.Normal)) < 8 && Vector3.Dot(p.AnchorNormal, wall.Normal) > .99f
                    && p.AnchorPos.Z < wall.At.Z + 8 && p.BoundsMax.Z > wall.At.Z)
                .Select(p => (Piece: p, Off: Vector3.Dot(p.AnchorPos - wall.At, across), Pier: p.AnchorKey.Contains(":pier:", StringComparison.Ordinal)))
                .Where(p => Math.Abs(p.Off) < (p.Pier ? 150 : 90)).OrderBy(p => p.Pier ? 0 : 1).ThenBy(p => Math.Abs(p.Off)).FirstOrDefault();
            if (host.Piece is { } h && sampler.HasBacking(wall.At + across * host.Off, wall.Normal, 1.5f) && !Crowds(wall.At + across * host.Off, wall.Normal))
                wall.At += across * host.Off + wall.Normal * (host.Pier ? h.Mesh.Vertices.Max(v => Vector3.Dot(v - wall.At, wall.Normal)) - .4f : 1.2f);
            return Put(ctx, rule, run, wall.At, wall.Normal, height, rule.ProfileOrModuleId, (material, grade, seed) =>
                DecorKitGeometry.GenerateWallLamp(rule.ProfileOrModuleId, ctx.Theme.LampStyle, wall.At, wall.Normal, .85f, false, material, grade, seed));
        }

        // A wall lamp reaches some 20 units into the room and hangs from 24 below to 18 above its plate.
        bool Crowds(Vector3 at, Vector3 n)
        {
            Vector3 a = at, b = at + n * 22, r = new(10 * MathF.Abs(n.Y), 10 * MathF.Abs(n.X), 0);
            return DecorFairnessChecker.Crowds(map, Vector3.Min(a, b) - r - Vector3.UnitZ * 26, Vector3.Max(a, b) + r + Vector3.UnitZ * 20);
        }

        DecorSolvedPiece? Put(RoomSolveContext ctx, DecorKitRule rule, InterpretedSurfaceRun run, Vector3 at, Vector3 normal, float height, string profile, Func<string, DecorColorGrade, int, DecorMeshData> make)
        {
            var glow = at + normal * 14;
            if (lights.Any(l => Vector3.Distance(l.Position, glow) is var gap && gap < 144 && (gap < 8 || !sampler.BlocksLight(glow, (l.Position - glow) / gap, gap)))) return null;
            int slot = slots[run.Id] = slots.GetValueOrDefault(run.Id) + 1;
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "passage", run.Id, rule.ProfileOrModuleId, rule.Kind, slotIndex: slot - 1);
            if (!EvaluateCandidateDecision(ctx, rule, anchor, at, masks, overrides, out var edit, out _, out bool pinned, out _, connected: true)) return null;
            ResolvePieceMaterial(ctx, rule.MaterialRole, out string material, out var grade);
            int before = lights.Count;
            var piece = FinalizeAndAddPiece(ctx, rule, anchor, profile, edit, pinned, false, make(material, grade, DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, rule.RuleId) + slot),
                at, normal, pieces, lights, ctx.DistrictOf(run), Math.Clamp(1.9f * height, Math.Max(rule.LightRadius, 300), 680));
            return lights.Count > before ? piece : null;
        }

        // Moves a point to the middle between the walls on both sides.
        Vector3 Centred(Vector3 p)
        {
            foreach (var d in new[] { Vector3.UnitX, Vector3.UnitY })
            {
                float a = Far(p, d), b = Far(p, -d);
                if (a + b < 360) p += d * ((a - b) * .5f);
            }
            return p;
        }
        Vector3 Run(Vector3 p) => Far(p, Vector3.UnitX) + Far(p, -Vector3.UnitX) >= Far(p, Vector3.UnitY) + Far(p, -Vector3.UnitY) ? Vector3.UnitX : Vector3.UnitY;
        float Far(Vector3 p, Vector3 d) => sampler.TraceRay(p, d, 400, out float far, out _, out _) ? far : 400;

        static bool Over(Vector3[] poly, float x, float y)
        {
            bool inside = false;
            for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
                if (poly[i].Y > y != poly[j].Y > y && x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
            return inside;
        }
    }
}
