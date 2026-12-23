using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    /// <summary>One lamp: where it meets the ceiling, how it hangs, which way the ceiling runs and how much height is below.</summary>
    private readonly record struct Lamp(Vector3 At, LampForm Form, float Drop, Vector3 Along, InterpretedSurfaceRun Run, float Clear);

    /// <summary>A theme with districts has a drawn ceiling, and its lamps are set out on the pattern of that ceiling.</summary>
    private static bool HasLampPlan(RoomSolveContext ctx, DecorKitRule rule)
        => rule.Kind == DecorKitRuleKind.LightFixture && ctx.Theme.Districts.Count > 0;

    /// <summary>
    /// Lights whole ceilings. All pieces of one ceiling count as one, across rooms and materials. Lamps stand in the
    /// middle of coffers or panels or under beams, in even rows from the middle of the space outwards, and always a
    /// fair distance from the walls. A space too narrow for the pattern gets a row along its middle.
    /// </summary>
    private static void HangLamps(InterpretedMap map, DecorFieldSampler sampler, IReadOnlyList<RoomSolveContext> contexts, DecorFloorPlan? plan,
        IReadOnlyDictionary<int, DecorPlanFrame> frames, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights, int? onlyRoom = null)
    {
        if (plan == null) return;
        var rooms = contexts.ToDictionary(c => c.Room.Id);
        var ceilings = map.Surfaces.Where(r => r.Class == SurfaceClass.Ceiling && frames.TryGetValue(r.Id, out var f) && f.Valid && rooms.ContainsKey(r.RoomId))
            .GroupBy(r => (Frame: frames[r.Id], Z: MathF.Round(r.BoundsMin.Z))).OrderByDescending(g => g.Sum(r => r.Area)).ThenBy(g => g.Min(r => r.Id));
        var slots = new Dictionary<int, int>();
        // The widest ceiling gets its even rows first. The smaller ones around it take account of those.
        var hung = new List<Vector3>();
        foreach (var ceiling in ceilings)
        {
            var runs = ceiling.OrderBy(r => r.Id).ToArray();
            var lead = rooms[runs[0].RoomId];
            if (lead.Theme.KitRules.FirstOrDefault(r => r.TargetClass == DecorTargetClass.CeilingCenter && HasLampPlan(lead, r)) is not { } rule) continue;
            foreach (var lamp in SetOutLamps(runs, ceiling.Key.Frame, plan, sampler, lead, rule, hung))
            {
                var ctx = rooms[lamp.Run.RoomId];
                int slot = slots.GetValueOrDefault(lamp.Run.Id);
                slots[lamp.Run.Id] = slot + 1;
                if (onlyRoom is { } only && only != ctx.Room.Id) continue;
                var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "ceilingcenter", lamp.Run.Id, rule.ProfileOrModuleId, rule.Kind, slotIndex: slot);
                if (!EvaluateCandidateDecision(ctx, rule, anchor, lamp.At, masks, overrides, out var edit, out var profile, out bool pinned, out bool swapped, 1.6f)) continue;
                ResolvePieceMaterial(ctx, rule.MaterialRole, out string material, out var grade);
                bool own = profile == "ceiling_pendant" || !DecorKitGeometry.IsKnownProp(profile);
                if (own) profile = "ceiling_pendant";
                var mesh = own ? DecorKitGeometry.GenerateLamp(ctx.Theme.LampStyle, lamp.Form, lamp.At, lamp.Along, lamp.Drop, material, grade)
                    : DecorKitGeometry.GenerateProp(profile, lamp.At, -Vector3.UnitZ, lamp.Along, ComputePropScale(ctx, rule, profile),
                        DecorDeterministicHash.DerivePieceSeed(ctx.Seed, ctx.Room.Id, anchor.AnchorKey), material, grade, fixtureTheme: ctx.Theme.Joinery);
                // Lamps further apart, or higher up, have to carry further: to the floor halfway to the next one and beyond.
                float reach = 1.75f * new Vector2(lamp.Clear - lamp.Drop, LampPitch(ctx.Theme.LampStyle, lamp.Clear) * .5f).Length();
                reach = Math.Clamp(reach, rule.LightRadius, Math.Max(rule.LightRadius, 680));
                FinalizeAndAddPiece(ctx, rule, anchor, profile, edit, pinned, swapped, mesh, lamp.At, -Vector3.UnitZ, pieces, lights, reach: reach);
            }
        }
    }

    /// <summary>Distance between lamps under a ceiling of this height.</summary>
    private static float LampPitch(string theme, float clear)
        => DecorKitGeometry.LampIsPanel(theme) ? 236 : Math.Clamp(clear * 1.25f, 250, 520);

    private static List<Lamp> SetOutLamps(InterpretedSurfaceRun[] runs, DecorPlanFrame frame, DecorFloorPlan plan, DecorFieldSampler sampler,
        RoomSolveContext ctx, DecorKitRule rule, List<Vector3> hung)
    {
        string theme = ctx.Theme.LampStyle;
        bool panels = DecorKitGeometry.LampIsPanel(theme);
        // Lamps hang from beams, and lie in coffers and panels.
        Vector2 cell = ctx.District(ctx.DistrictOf(runs[0]))?.Soffit switch
        {
            DecorPaving.Panel => new(120, 60),
            DecorPaving.Board => new(144, 72),
            _ => new(128, 128),
        };
        var (sin, cos) = MathF.SinCos(frame.Angle);
        Vector3 ax = new(cos, sin, 0), ay = new(-sin, cos, 0);
        float z = runs[0].BoundsMin.Z;
        Vector3 At(float a, float b) => new Vector3(frame.Centre, z) + ax * a + ay * b;
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        foreach (var v in runs.SelectMany(r => r.Polygons).SelectMany(p => p))
        {
            var q = frame.At(v);
            low = Vector2.Min(low, new(q.Z, q.W));
            high = Vector2.Max(high, new(q.Z, q.W));
        }

        var found = new List<Lamp>();
        var heights = new Dictionary<Vector3, float>();
        // Free height under a point of the ceiling, or nothing where the ceiling is hidden, too low or beside a wall.
        float Clear(Vector3 p)
        {
            if (heights.TryGetValue(p, out float known)) return known;
            float clear = 0;
            if (sampler.HasBacking(p, -Vector3.UnitZ))
                // The underside of a platform over the void has no floor to light, and nobody who could look up at it. No lamp
                // reaches a floor more than twelve hundred units below either.
                clear = sampler.TraceRay(p - Vector3.UnitZ, -Vector3.UnitZ, 4096, out float fall, out bool sky, out _) && !sky && fall < 1200 ? fall + 1 : 0;
            return heights[p] = clear;
        }
        bool Free(Vector3 p, float radius, float depth)
        {
            for (int i = 0; i < 8; i++)
            {
                var (s, c) = MathF.SinCos(MathF.Tau * i / 8);
                var o = p + new Vector3(c * radius, s * radius, 0);
                if (sampler.Occupied(o - Vector3.UnitZ * 3) || (depth > 8 && sampler.BlocksLight(o - Vector3.UnitZ * 3, -Vector3.UnitZ, depth))) return false;
                // The whole foot of a fitting has to rest on the ceiling.
                if (!sampler.HasBacking(p + new Vector3(c, s, 0) * Math.Min(radius, 14), -Vector3.UnitZ)) return false;
            }
            return true;
        }
        // Lamps in the next room don't light this one.
        bool Near(Vector3 p, float reach)
        {
            return found.Any(l => Close(l.At, reach)) || hung.Any(l => Close(l, reach * .6f));
            bool Close(Vector3 l, float within)
            {
                float d = Vector3.Distance(l, p);
                return d < Math.Min(within, 112) || d < within && !sampler.BlocksLight(p - Vector3.UnitZ * 20, (l - p) / d, d);
            }
        }
        float Pitch(float clear) => LampPitch(theme, clear);
        bool Try(Vector3 p, float half, bool grand, float stretch = 1)
        {
            float clear = Clear(p);
            if (clear < 100) return false;
            bool hall = grand && half > 118 && clear >= (panels ? 260 : 300);
            var form = hall ? LampForm.Grand : panels || clear < 196 ? LampForm.Flush : LampForm.Pendant;
            float body = form switch { LampForm.Grand => 62, LampForm.Pendant => 38, _ => 14 };
            // A lamp hangs in the upper part of the space, well above every head and sight line.
            float drop = form == LampForm.Flush ? 0 : Math.Clamp((clear - 176) * (form == LampForm.Grand ? .42f : .34f), 0, form == LampForm.Grand ? 260 : 130);
            drop = MathF.Round(Math.Min(drop, clear - body - 128) / 4) * 4;
            if (drop < 0 || !Free(p, DecorKitGeometry.LampRadius(theme, form), drop + body)) return hall && Try(p, half, false, stretch);
            if (Near(p, Pitch(clear) * stretch)) return false;
            if (Holder(p) is not { } run) return false;
            found.Add(new(p, form, drop, ax, run, clear));
            return true;
        }
        InterpretedSurfaceRun? Holder(Vector3 p) => runs.FirstOrDefault(r => r.Polygons.Any(poly => Within(poly, p)));

        // Rows from the middle outwards. Whole multiples of the spacing go first, so that a clear hall gets an even grid.
        var sites = new List<(int X, int Y, Vector3 P, float Half)>();
        for (int y = (int)MathF.Ceiling(low.Y / cell.Y); y * cell.Y <= high.Y; y++)
        for (int x = (int)MathF.Ceiling(low.X / cell.X); x * cell.X <= high.X; x++)
        {
            var p = At(x * cell.X, y * cell.Y);
            var (edge, half) = plan.Sample(frame, p);
            if (half >= 40 && edge >= half * .62f) sites.Add((x, y, p, half));
        }
        if (sites.Count > 0)
        {
            float pitch = Pitch(sites.Average(s => Clear(s.P)));
            int nx = Math.Max(1, (int)MathF.Round(pitch / cell.X)), ny = Math.Max(1, (int)MathF.Round(pitch / cell.Y));
            foreach (var pass in sites.GroupBy(s => (s.X % nx == 0 ? 0 : 1) + (s.Y % ny == 0 ? 0 : 1)).OrderBy(g => g.Key))
                foreach (var s in pass.OrderBy(s => Vector2.DistanceSquared(default, new(s.X * cell.X, s.Y * cell.Y))).ThenBy(s => s.Y).ThenBy(s => s.X))
                    Try(s.P, s.Half, s is { X: 0, Y: 0 }, pass.Key == 0 ? .8f : 1);
        }

        // What is left over: passages and corners that the pattern misses. Their lamps follow the middle line.
        var spare = new List<(Vector3 P, float Half, float Off)>();
        for (float b = MathF.Floor(low.Y / 16) * 16; b <= high.Y; b += 16)
        for (float a = MathF.Floor(low.X / 16) * 16; a <= high.X; a += 16)
        {
            var p = At(a, b);
            var (edge, half) = plan.Sample(frame, p);
            if (half >= 26 && edge >= half - 5) spare.Add((p, half, half - edge));
        }
        foreach (var s in spare.OrderByDescending(s => MathF.Round(s.Half / 8)).ThenBy(s => s.Off > 4).ThenBy(s => Vector2.DistanceSquared(new(s.P.X, s.P.Y), frame.Centre)))
            Try(s.P, s.Half, false, 1.25f);
        hung.AddRange(found.Select(l => l.At));
        return found;

        static bool Within(Vector3[] poly, Vector3 p)
        {
            bool inside = false;
            for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
                if (poly[i].Y > p.Y != poly[j].Y > p.Y && p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
            return inside;
        }
    }
}
