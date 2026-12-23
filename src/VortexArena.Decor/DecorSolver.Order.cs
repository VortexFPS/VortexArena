using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    /// <summary>The rail that belongs to a wall order. Themes only name the order.</summary>
    private static DecorKitRule RailRule(DecorKitRule order) => new()
    {
        RuleId = order.RuleId + "_rail",
        Kind = DecorKitRuleKind.Sweep,
        TargetClass = DecorTargetClass.WallField,
        ProfileOrModuleId = DecorKitGeometry.WainscotProfile,
        MaterialRole = order.MaterialRole,
        SecondaryRole = order.SecondaryRole,
        ReliefDepth = 4,
        Width = order.Width,
        Height = order.Height,
        DensityWeight = order.DensityWeight,
        ScaleDial = order.ScaleDial,
        DialSensitivity = order.DialSensitivity,
        PlainReason = order.PlainReason,
    };

    /// <summary>What stops one stretch of wall.</summary>
    private enum Stop
    {
        /// <summary>The wall turns towards the viewer or runs into something. The field stops short of it.</summary>
        Inner,
        /// <summary>The wall turns away.</summary>
        Corner,
        /// <summary>A door, a window or a screen, or a lower ceiling beside a higher one.</summary>
        Opening,
        /// <summary>A pier of the neighbouring stretch already stands here.</summary>
        Shared,
        /// <summary>The same wall goes on in another district.</summary>
        Seam,
    }

    /// <summary>One uninterrupted stretch of wall under one ceiling height.</summary>
    private sealed class Bank
    {
        public required Elevation Wall { get; init; }
        public required float From, To;
        public Stop A, B;
        /// <summary>The part of the wall that is free, above its foot.</summary>
        public float Low, High;
        /// <summary>Mean height. The head may be an arch or a slope.</summary>
        public float Mean;
        /// <summary>Something else fills the wall above or below, or the head of it.</summary>
        public bool Capped;
        /// <summary>Rise of the foot along a flight of stairs or a ramp.</summary>
        public float Slope;
        /// <summary>Half width of a pier that wraps the corner at either end.</summary>
        public float TurnA, TurnB;
        public float Half;
        public readonly List<Bay> Bays = [];
        public readonly List<Pier> Piers = [];
        public float Length => To - From;
        public float Clear => Capped ? High - Low : Math.Max(High, Mean);
        /// <summary>Piers carry a ceiling from a floor. A low wall, or one that hangs over a chamfer or an opening, has fields only.</summary>
        public bool Columns => !Capped && !Wall.Hung && Clear >= 72;
    }

    private sealed record Bay(float From, float To, int Motif, RoomSolveContext Ctx)
    {
        public bool Accent { get; set; }
        /// <summary>The field carries the emblem of its motif, and not only the panelling.</summary>
        public bool Figure { get; set; }
        /// <summary>Something else fills the field above the rail.</summary>
        public bool Taken { get; set; }
        public float Centre => (From + To) * .5f;
        public float Width => To - From;
    }

    private sealed record Pier(float At, float Half, float Relief, OrderLevels Levels, RoomSolveContext Ctx, InterpretedSurfaceRun Run)
    {
        public (Vector3 Along, Vector3 Normal)? Turn { get; init; }
        public bool Lit { get; set; }
    }

    /// <summary>One panel on a leaning wall. Heights count from <see cref="Origin"/>, and the wall moves out by <see cref="Lean"/> per unit of height.</summary>
    private sealed record Slant(InterpretedSurfaceRun Run, RoomSolveContext Ctx, Vector3 Origin, Vector3 Along, Vector3 Normal, float Lean,
        float From, float To, OrderLevels Levels, Vector2[]? Outline, int Motif);

    /// <summary>
    /// Every wall edge that follows on from the last in one plane or round one curve, across material seams, rooms and stairs.
    /// Distances run along the plan of the wall. Heights are measured from <see cref="Origin"/> or from the foot at one place.
    /// </summary>
    private sealed class Elevation
    {
        public required RoomSolveContext Lead { get; init; }
        public required DecorKitRule Rule { get; init; }
        public int District { get; init; }
        public required Vector3 Origin { get; init; }
        public readonly List<(TrimLine Line, float Start, RoomSolveContext Ctx)> Lines = [];
        public readonly List<TrimPart> Crowns = [];
        public readonly List<Bank> Banks = [];
        public float Length { get; private set; }
        public bool Curved { get; private set; }
        /// <summary>There is no floor or ledge under the wall.</summary>
        public bool Hung => Lines[0].Line.Edge is TrimEdge.Underside or TrimEdge.Field;
        /// <summary>Piers stand on the baseboard and never over its edge.</summary>
        public float PierRelief => Lines[0].Line.Edge == TrimEdge.Ledge ? Math.Min(6, Lines.Min(l => l.Line.Shelf) + 1) : 6;

        private static float Plan(TrimLine l) => Vector2.Distance(new(l.A.X, l.A.Y), new(l.B.X, l.B.Y));
        private static Vector3 Level(Vector3 v) => Vector3.Normalize(v with { Z = 0 });

        public void Add(TrimLine line, RoomSolveContext ctx)
        {
            if (Lines.Count > 0 && Vector3.Dot(Lines[^1].Line.Normal, line.Normal) < .9999f) Curved = true;
            Lines.Add((line, Length, ctx));
            Length += Plan(line);
            _heights = null;
        }

        public (TrimLine Line, float Start, RoomSolveContext Ctx) Under(float t)
        {
            var found = Lines[0];
            foreach (var l in Lines) if (l.Start <= t + .01f) found = l;
            return found;
        }

        public (Vector3 Along, Vector3 Normal) Frame(float t)
        {
            var line = Under(t).Line;
            return (Level(line.B - line.A), line.Normal);
        }

        /// <summary>A point of the wall at the height of <see cref="Origin"/>.</summary>
        public Vector3 At(float t)
        {
            var (line, start, _) = Curved ? Under(t) : Lines[0];
            return (line.A + Level(line.B - line.A) * (t - start)) with { Z = Origin.Z };
        }

        /// <summary>Height of the foot of the wall.</summary>
        public float Foot(float t)
        {
            var (line, start, _) = Under(t);
            float length = Plan(line);
            return (length < .01f ? line.A.Z : line.A.Z + (line.B.Z - line.A.Z) * Math.Clamp((t - start) / length, 0, 1)) - Origin.Z;
        }

        public float Slope(float t)
        {
            var line = Under(t).Line;
            return line.Raking ? (line.B.Z - line.A.Z) / Math.Max(.01f, Plan(line)) : 0;
        }

        /// <summary>Where a point lies along the wall and how far it stands out from it.</summary>
        public (float T, float Out) Project(Vector3 p)
        {
            if (!Curved)
            {
                var d = p - Lines[0].Line.A;
                return (Vector3.Dot(d, Level(Lines[0].Line.B - Lines[0].Line.A)), Vector3.Dot(d, Lines[0].Line.Normal));
            }
            float best = float.MaxValue;
            (float, float) found = default;
            foreach (var (line, start, _) in Lines)
            {
                var along = Level(line.B - line.A);
                float t = Math.Clamp(Vector3.Dot(p - line.A, along), 0, Plan(line)), off = Vector3.Dot(p - line.A, line.Normal);
                float gap = Vector3.DistanceSquared((line.A + along * t) with { Z = 0 }, p with { Z = 0 });
                if (gap < best) (best, found) = (gap, (start + t, off));
            }
            return found;
        }

        /// <summary>
        /// The visible heights of the wall in order, in plan distances. Kept as a list on purpose: with a lazy
        /// sequence here, the .NET 10.0.15 runtime crashed in <c>OrderPlan.Turn</c> once that method had become hot
        /// (null reference or access violation, never with <c>DOTNET_TieredPGO=0</c>).
        /// </summary>
        public List<(float From, float To, float ClearA, float ClearB, float Slope)> Heights()
        {
            if (_heights is { } known) return known;
            var all = new List<(float, float, float, float, float)>();
            foreach (var (line, start, _) in Lines)
            {
                float scale = Plan(line) / Math.Max(.01f, line.Length), slope = line.Raking ? (line.B.Z - line.A.Z) / Math.Max(.01f, Plan(line)) : 0;
                foreach (var c in line.Clear) all.Add((start + c.Start * scale, start + c.End * scale, c.ClearStart, c.ClearEnd, slope));
            }
            return _heights = all;
        }
        private List<(float From, float To, float ClearA, float ClearB, float Slope)>? _heights;

        /// <summary>Height of the foot and the head of the wall at one place.</summary>
        public (float Foot, float Head) Reach(float t)
        {
            foreach (var (a, b, ca, cb, _) in Heights())
                if (t >= a - .01f && t <= b + .01f && b > a)
                    return (Foot(t), Foot(t) + ca + (cb - ca) * Math.Clamp((t - a) / (b - a), 0, 1));
            return (Foot(t), Foot(t));
        }

        /// <summary>Least height of visible wall over one stretch.</summary>
        public float Clear(float from, float to)
        {
            float min = float.MaxValue;
            foreach (var (a, b, ca, cb, _) in Heights())
            {
                float lo = Math.Max(from, a), hi = Math.Min(to, b);
                if (hi - lo < Math.Min(.5f, (to - from) * .5f)) continue;
                float At(float t) => b - a < .001f ? ca : ca + (cb - ca) * (t - a) / (b - a);
                min = Math.Min(min, Math.Min(At(lo), At(hi)));
            }
            return min == float.MaxValue ? 0 : min;
        }

        /// <summary>The outline of a curved wall in plan, for bending flat work onto it.</summary>
        public (float T, Vector3 P, Vector3 Normal)[] Path() =>
            [.. Lines.Select(l => (l.Start, l.Line.A with { Z = 0 }, l.Line.Normal)), (Length, Lines[^1].Line.B with { Z = 0 }, Lines[^1].Line.Normal)];
    }

    /// <summary>
    /// Sets out whole walls. Each elevation is measured between its corners and openings, divided into an odd number of
    /// equal bays, and given piers, a wainscot and one panel per bay. Nothing is placed by chance, so a wall is either
    /// dressed from end to end or left alone.
    /// </summary>
    private sealed class OrderPlan
    {
        private const float Least = 40;
        private readonly DecorFieldSampler _fields;
        private readonly TrimPlan _trim;
        public readonly List<Elevation> Walls = [];
        public readonly List<Slant> Slants = [];
        /// <summary>Where a lamp hangs on a plaque of its own, for the whole map.</summary>
        public readonly List<Vector3> Plaques = [];

        public OrderPlan(DecorFieldSampler fields, IReadOnlyList<RoomSolveContext> rooms, TrimPlan trim, IReadOnlyList<DecorSolvedPiece> pieces,
            IReadOnlyList<InterpretedFeature> doorways)
        {
            _fields = fields;
            _trim = trim;
            Collect(rooms);
            Crown();
            Divide(pieces, doorways);
            Settle();
            Turn();
            foreach (var wall in Walls)
                foreach (var bank in wall.Banks) SetOut(bank);
            Thin();
            Accents();
            Lean(rooms);
        }

        // ---- Walls --------------------------------------------------------------------------------

        private void Collect(IReadOnlyList<RoomSolveContext> rooms)
        {
            var contexts = rooms.Where(HasOrder).ToDictionary(r => r.Room.Id);
            var lines = _fields.TrimLines.Where(l => l.Edge is TrimEdge.Floor or TrimEdge.Ledge or TrimEdge.Underside).Concat(_fields.FieldLines)
                .Where(l => l.Length > .5f && !(l.Patch > 0 && l.Raking) && !l.Run.Ignored && !l.Run.IsNatural && contexts.TryGetValue(l.RoomId, out var ctx) && !_trim.OnShaft(l)
                && Math.Abs(l.A.Z - l.B.Z) < l.Length * (l.Edge == TrimEdge.Field ? .9f : .7f)
                && !(ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(l.Run.DominantMaterial) && !VmapBrush.IsToolMaterial(l.Run.DominantMaterial)))
                .ToArray();
            var usable = lines.ToHashSet();
            bool Follows(TrimLine a, TrimLine b) => usable.Contains(a) && usable.Contains(b) && a.Edge == b.Edge && a.Patch > 0 == b.Patch > 0
                && Vector3.Dot(a.Normal, b.Normal) > (a.Patch > 0 ? .7f : .9999f)
                && Math.Abs(a.B.Z - b.A.Z) < .5f && contexts[a.RoomId].Theme == contexts[b.RoomId].Theme
                && contexts[a.RoomId].DistrictOf(a.Run) == contexts[b.RoomId].DistrictOf(b.Run);
            var done = new HashSet<TrimLine>();
            foreach (var l in lines.OrderBy(l => l.Prev is { } p && Follows(p, l)).ThenBy(l => l.Id))
            {
                if (done.Contains(l)) continue;
                var ctx = contexts[l.RoomId];
                var wall = new Elevation { Lead = ctx, Rule = OrderRule(ctx.Theme)!, District = ctx.DistrictOf(l.Run), Origin = l.A };
                for (var at = l; at != null && done.Add(at); at = at.Next is { } n && Follows(at, n) ? n : null) wall.Add(at, contexts[at.RoomId]);
                if (wall.Curved)
                {
                    // A tight curve is a column or a nosing, and flat panels do not belong on it.
                    float turn = 0;
                    for (int i = 1; i < wall.Lines.Count; i++)
                        turn += MathF.Acos(Math.Clamp(Vector3.Dot(wall.Lines[i - 1].Line.Normal, wall.Lines[i].Line.Normal), -1, 1));
                    if (wall.Length < 72 || wall.Length < turn * 56) continue;
                }
                if (wall.Length > 6) Walls.Add(wall);
            }
        }

        // The coping of a wall may lie on another face than its foot, above a change of material.
        private void Crown()
        {
            static (int, int, int) Plane(Vector3 n, Vector3 p, int nudge) =>
                ((int)MathF.Round(n.X * 64), (int)MathF.Round(n.Y * 64), (int)MathF.Round(Vector3.Dot(n, p) * .5f) + nudge);
            var flat = _trim.AllCrowns.Where(p => p.Line.Patch == 0).ToLookup(p => Plane(p.Normal, p.A, 0));
            foreach (var wall in Walls)
            {
                if (wall.Curved || wall.Lines[0].Line.Patch > 0)
                {
                    foreach (int run in wall.Lines.Select(l => l.Line.Run.Id).Distinct()) wall.Crowns.AddRange(_trim.Crowns(run));
                    continue;
                }
                for (int k = -1; k <= 1; k++)
                    foreach (var p in flat[Plane(wall.Lines[0].Line.Normal, wall.Origin, k)])
                    {
                        var (a, off) = wall.Project(p.A);
                        float b = wall.Project(p.B).T;
                        if (Math.Abs(off) < 1.5f && Math.Max(a, b) > 0 && Math.Min(a, b) < wall.Length) wall.Crowns.Add(p);
                    }
            }
        }

        private void Divide(IReadOnlyList<DecorSolvedPiece> pieces, IReadOnlyList<InterpretedFeature> doorways)
        {
            // Frames, tracery and screens keep the wall behind them to themselves.
            var fixtures = pieces.Where(p => !p.IsSoft && p.TargetClass is DecorTargetClass.Doorway or DecorTargetClass.Window or DecorTargetClass.Panel
                && p.Mesh.Vertices.Count > 0).ToArray();
            foreach (var wall in Walls)
            {
                // Break where the head of the wall jumps, where it comes down too low or where a flight of stairs begins. An arched
                // or sloping head carries on, and so does a foot that follows rough ground.
                var spans = new List<Span>();
                float foot = 0, head = 0;
                foreach (var (a, b, ca, cb, slope) in wall.Heights())
                {
                    if (b - a < .01f) continue;
                    float cut = ca < Least != cb < Least ? a + (b - a) * (Least - ca) / (cb - ca) : b;
                    for (int part = 0; part < (cut < b ? 2 : 1); part++)
                    {
                        float x0 = part == 0 ? a : cut, x1 = part == 0 ? cut : b;
                        float c0 = ca + (cb - ca) * (x0 - a) / (b - a), c1 = ca + (cb - ca) * (x1 - a) / (b - a);
                        bool dead = c0 + c1 < Least * 2;
                        // The foot is read just inside the stretch, since lines may meet in a step.
                        float f0 = wall.Foot(Math.Min(x0 + .02f, x1)), f1 = f0 + slope * (x1 - x0), area = (c0 + c1) * .5f * (x1 - x0);
                        bool level = spans.Count > 0 && Math.Abs(foot - f0) < 8 && Math.Abs(head - f0 - c0) < 8;
                        if (spans.Count > 0 && spans[^1] is var last && last.Dead == dead && (dead || level && (wall.Hung || Math.Abs(last.Slope - slope) < .02f)))
                            spans[^1] = last with
                            {
                                To = x1, Low = Math.Min(last.Low, Math.Min(c0, c1)), Area = last.Area + area,
                                Slope = Math.Abs(last.Slope - slope) < .02f ? last.Slope : 0,
                            };
                        else spans.Add(new(x0, x1, Math.Min(c0, c1), slope, area, dead, spans.Count > 0 && !level));
                        (foot, head) = (f1, f1 + c1);
                    }
                }
                if (!spans.Any(s => !s.Dead)) continue;
                var blocks = Blocks(wall, fixtures, doorways);
                for (int i = 0; i < spans.Count; i++)
                {
                    var s = spans[i];
                    if (s.Dead) continue;
                    // The pier stands under the lower head, where it seems to carry something, beside an opening too low to dress, or as
                    // the newel of a flight of stairs.
                    Stop Edge(int next)
                    {
                        if (next < 0 || next >= spans.Count) return Stop.Inner;
                        var n = spans[next];
                        if (n.Dead) return (next > i ? n : s).Jump ? Stop.Opening : Stop.Shared;
                        if (Math.Abs(n.Slope - s.Slope) > .02f) return s.Slope == 0 ? Stop.Opening : Stop.Shared;
                        return n.Low > s.Low ? Stop.Opening : Stop.Shared;
                    }
                    Stop first = i == 0 ? End(wall, true) : Edge(i - 1), final = i == spans.Count - 1 ? End(wall, false) : Edge(i + 1);
                    foreach (var bank in Free(wall, s, blocks, first, final)) wall.Banks.Add(bank);
                }
            }
        }

        /// <summary>
        /// One part of a wall may be reached from its floor and again from an edge halfway up, where two brushes share a plane.
        /// The larger stretch keeps it, and the other one stops beside it.
        /// </summary>
        private void Settle()
        {
            foreach (var plane in Walls.Where(w => !w.Curved && w.Lines[0].Line.Patch == 0 && w.Banks.Count > 0).GroupBy(w =>
            {
                Vector3 n = w.Lines[0].Line.Normal;
                return ((int)MathF.Round(n.X * 64), (int)MathF.Round(n.Y * 64));
            }))
            {
                if (plane.Skip(1).FirstOrDefault() == null) continue;
                var kept = new List<Bank>();
                foreach (var bank in plane.SelectMany(w => w.Banks).OrderByDescending(b => b.Length * b.Clear).ThenBy(b => b.Wall.Lines[0].Line.Id).ToArray())
                {
                    foreach (var other in kept)
                    {
                        if (other.Wall == bank.Wall || Math.Abs(bank.Wall.Project(other.Wall.Origin).Out) > 1.5f) continue;
                        float a = bank.Wall.Project(other.Wall.At(other.From)).T, b = bank.Wall.Project(other.Wall.At(other.To)).T;
                        float lo = Math.Max(bank.From, Math.Min(a, b)), hi = Math.Min(bank.To, Math.Max(a, b));
                        if (hi - lo < 2) continue;
                        float middle = (lo + hi) * .5f;
                        var (z0, z1) = Heights(bank, middle);
                        var (o0, o1) = Heights(other, other.Wall.Project(bank.Wall.At(middle)).T);
                        if (Math.Min(z1, o1) - Math.Max(z0, o0) < 8) continue;
                        if (lo - bank.From >= bank.To - hi) (bank.To, bank.B) = (lo, Stop.Shared);
                        else (bank.From, bank.A) = (hi, Stop.Shared);
                        if (bank.Length < 1) break;
                    }
                    if (bank.Length < 1) bank.Wall.Banks.Remove(bank);
                    else kept.Add(bank);
                }
            }

            static (float Low, float High) Heights(Bank b, float t)
            {
                float foot = b.Wall.Origin.Z + b.Wall.Foot(t);
                return (foot + b.Low, foot + Math.Max(b.High, b.Capped ? 0 : b.Mean));
            }
        }

        private readonly record struct Span(float From, float To, float Low, float Slope, float Area, bool Dead, bool Jump);

        // What the frames and screens on one stretch leave free: the wall beside them, below them or above them.
        private static IEnumerable<Bank> Free(Elevation wall, Span s,
            List<(float Lo, float Hi, float Bottom, float Top)> blocks, Stop first, Stop final)
        {
            var near = blocks.Where(k => k.Hi > s.From + .5f && k.Lo < s.To - .5f).ToArray();
            var cuts = new List<float> { s.From, s.To };
            foreach (var k in near) cuts.AddRange(new[] { k.Lo, k.Hi }.Where(t => t > s.From + .5f && t < s.To - .5f));
            cuts.Sort();
            var parts = new List<(float From, float To, float Low, float High)>();
            for (int i = 1; i < cuts.Count; i++)
            {
                float a = cuts[i - 1], b = cuts[i], low = 0, high = s.Low;
                if (b - a < .1f) continue;
                float ground = wall.Foot((a + b) * .5f), rise = Math.Abs(s.Slope) * (b - a) * .5f;
                foreach (var k in near)
                {
                    if (k.Hi < a + .5f || k.Lo > b - .5f) continue;
                    float bottom = k.Bottom - ground - rise, top = k.Top - ground + rise;
                    if (bottom >= high - 6 || top <= low + 6) continue;
                    float under = bottom - low, over = high - top;
                    if (under >= 60 && under >= over) high = bottom - 4;
                    else if (s.Slope == 0 && over >= (wall.Hung ? Least + 3 : 75)) low = top + 3;
                    else high = low;
                }
                if (parts.Count > 0 && Math.Abs(parts[^1].Low - low) < 1 && Math.Abs(parts[^1].High - high) < 1) parts[^1] = parts[^1] with { To = b };
                else parts.Add((a, b, low, high));
            }
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p.High - p.Low < Least || p.To - p.From < 1) continue;
                bool Whole(int k) => parts[k].Low == 0 && parts[k].High == s.Low;
                Stop Beside(int k) => parts[k].High - parts[k].Low < Least || Whole(i) ? Stop.Opening : Stop.Shared;
                yield return new()
                {
                    Wall = wall, From = p.From, To = p.To, Low = p.Low, High = p.High, Mean = s.Area / (s.To - s.From), Slope = s.Slope, Capped = !Whole(i),
                    A = i == 0 ? first : Beside(i - 1), B = i == parts.Count - 1 ? final : Beside(i + 1),
                };
            }
        }

        private static Stop End(Elevation wall, bool start)
        {
            var line = start ? wall.Lines[0].Line : wall.Lines[^1].Line;
            var next = start ? line.Prev : line.Next;
            if (next == null) return (start ? line.StopA : line.StopB) == TrimStop.Free ? Stop.Corner : Stop.Inner;
            // One pier covers the joint of two walls that hardly turn.
            if (Vector3.Dot(next.Normal, line.Normal) > .92f) return Stop.Seam;
            float turn = Vector3.Dot(next.Normal, wall.Frame(start ? 0 : wall.Length).Along) * (start ? -1 : 1);
            return turn > .1f ? Stop.Corner : Stop.Inner;
        }

        private static List<(float Lo, float Hi, float Bottom, float Top)> Blocks(Elevation wall, DecorSolvedPiece[] fixtures, IReadOnlyList<InterpretedFeature> doorways)
        {
            var found = new List<(float Lo, float Hi, float Bottom, float Top)>();
            float z = wall.Origin.Z, floor = 0, tall = 0;
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            foreach (var (line, _, _) in wall.Lines)
            {
                lo = Vector3.Min(lo, Vector3.Min(line.A, line.B));
                hi = Vector3.Max(hi, Vector3.Max(line.A, line.B));
                floor = Math.Min(floor, Math.Min(line.A.Z, line.B.Z) - z);
                foreach (var c in line.Clear) tall = Math.Max(tall, Math.Max(line.A.Z, line.B.Z) - z + Math.Max(c.ClearStart, c.ClearEnd));
            }
            lo -= new Vector3(10, 10, 0);
            hi += new Vector3(10, 10, 0);
            foreach (var p in fixtures)
            {
                if (p.BoundsMin.X > hi.X || p.BoundsMin.Y > hi.Y || p.BoundsMax.X < lo.X || p.BoundsMax.Y < lo.Y
                    || p.BoundsMin.Z > z + tall - 4 || p.BoundsMax.Z < z + floor + 6) continue;
                float t0 = float.MaxValue, t1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
                foreach (var v in p.Mesh.Vertices)
                {
                    var (t, off) = wall.Project(v);
                    if (off is < -1.5f or > 12) continue;
                    t0 = Math.Min(t0, t);
                    t1 = Math.Max(t1, t);
                    z0 = Math.Min(z0, v.Z);
                    z1 = Math.Max(z1, v.Z);
                }
                if (t1 - t0 < 1 || t1 < 1 || t0 > wall.Length - 1) continue;
                float air = p.TargetClass == DecorTargetClass.Panel ? 4 : 1;
                found.Add((t0 - air, t1 + air, z0 - z, z1 - z));
            }
            // Nothing may reach into the clear width of a doorway.
            if (wall.Curved) return found;
            var (along, normal) = wall.Frame(0);
            foreach (var d in doorways)
            {
                if (d.ClearMin.X > hi.X || d.ClearMin.Y > hi.Y || d.ClearMax.X < lo.X || d.ClearMax.Y < lo.Y || d.ClearMin.Z > z + tall || d.ClearMax.Z < z + floor) continue;
                Vector3 mid = (d.ClearMin + d.ClearMax) * .5f, half = (d.ClearMax - d.ClearMin) * .5f;
                var (t, off) = wall.Project(mid);
                float width = Math.Abs(along.X) * half.X + Math.Abs(along.Y) * half.Y, depth = Math.Abs(normal.X) * half.X + Math.Abs(normal.Y) * half.Y;
                if (off - depth > 6.5f || off + depth < .2f || t + width < 0 || t - width > wall.Length) continue;
                found.Add((t - width - .5f, t + width + .5f, d.ClearMin.Z - z, d.ClearMax.Z - z));
            }
            return found;
        }

        // ---- Corners --------------------------------------------------------------------------------

        // One pier wraps an outside corner. Two that meet there edge to edge look like a mistake.
        private void Turn()
        {
            var starts = Walls.ToDictionary(w => w.Lines[0].Line);
            foreach (var wall in Walls)
            {
                var line = wall.Lines[^1].Line;
                if (line.Next is not { } n || !starts.TryGetValue(n, out var next) || next.Rule != wall.Rule) continue;
                if (CornerBank(wall, true) is not { } a || CornerBank(next, false) is not { } b) continue;
                var frame = next.Frame(0);
                float dot = Vector3.Dot(line.Normal, frame.Normal);
                if (dot is > .92f or < -.35f || Math.Abs(line.B.Z - n.A.Z) > .5f) continue;
                float ca = wall.Clear(Math.Max(0, wall.Length - 12), wall.Length), cb = next.Clear(0, Math.Min(12, next.Length));
                if (Math.Abs(ca - cb) > 8) continue;
                float half = Math.Min(HalfOf(a) * 1.15f, Math.Min(a.Length, b.Length) * (Math.Min(a.Length, b.Length) < 36 ? .5f : .34f));
                if (half < 3.4f) continue;
                a.TurnB = half;
                b.TurnA = half;
                float at = wall.Length;
                a.Piers.Add(new(at, half, wall.PierRelief, Levels(a, Math.Max(a.From, at - half * 2), at), wall.Lines[^1].Ctx, line.Run) { Turn = frame });
            }
        }

        /// <summary>The stretch with piers that reaches the outside corner at an end of the wall.</summary>
        private static Bank? CornerBank(Elevation wall, bool last)
        {
            foreach (var bank in wall.Banks)
            {
                bool there = last ? bank.B == Stop.Corner && bank.To > wall.Length - 1 : bank.A == Stop.Corner && bank.From < 1;
                if (there) return bank.Columns && bank.Slope == 0 ? bank : null;
            }
            return null;
        }

        private static float HalfOf(Bank b) => b.Columns ? Math.Clamp(5.2f + (b.Clear - 96) * .024f, 5.2f, 11) : 2.4f;

        // ---- Bays -----------------------------------------------------------------------------------

        private void SetOut(Bank bank)
        {
            var wall = bank.Wall;
            float clear = bank.Clear;
            float half = bank.Half = HalfOf(bank);
            float from = bank.From, to = bank.To;
            var district = wall.Lead.District(wall.District);
            float pitch = wall.Rule.Width * (district?.Bays ?? 1) * Math.Clamp(MathF.Sqrt(clear / 192), .8f, 1.5f);

            // Ends first. A stretch that is too short keeps only the piers that wrap a corner.
            bool Wants(Stop s) => bank.Columns && s is Stop.Opening or Stop.Corner;
            bool endA = bank.TurnA == 0 && Wants(bank.A), endB = bank.TurnB == 0 && Wants(bank.B);
            float free = bank.Length - bank.TurnA - bank.TurnB - (bank.A == Stop.Seam ? half : 0) - (bank.B == Stop.Seam ? half : 0);
            int ends = (endA ? 1 : 0) + (endB ? 1 : 0);
            if (free - ends * 2 * half < 52) endA = endB = false;
            if (bank.TurnA > 0) from += bank.TurnA;
            else if (bank.A == Stop.Seam) from += half;
            else if (endA) { AddPier(from + half); from += 2 * half; }
            if (bank.TurnB > 0) to -= bank.TurnB;
            else if (bank.B == Stop.Seam) { AddPier(to); to -= half; }
            else if (endB) { AddPier(to - half); to -= 2 * half; }

            float width = to - from;
            if (width < 26) return;
            int n = Math.Max(1, (int)MathF.Round(width / pitch));
            float Each(int k) => (width - (k - 1) * 2 * half) / k;
            // An odd number of bays puts a panel on the axis and not a pier.
            if (n % 2 == 0)
            {
                if (Each(n + 1) >= pitch * .70f) n++;
                else if (Each(n - 1) <= pitch * 1.42f) n--;
            }
            while (n > 1 && Each(n) < 56) n--;
            int motif = clear < 72 || bank.Slope != 0 ? -1 : district?.Motif ?? 0;
            float centre = n >= 3 && n % 2 == 1 && bank.Slope == 0 ? 1.26f : 1;
            float unit = (width - (n - 1) * 2 * half) / (n - 1 + centre);
            float x = from;
            for (int i = 0; i < n; i++)
            {
                float w = i == n / 2 && centre > 1 ? unit * centre : unit;
                // Long walls breathe: every second field stays plain, and the pattern is symmetrical about the axis.
                bool plain = w < 56 || (n >= 4 && Math.Abs(i - (n - 1) * .5f) % 2 >= 1 && n % 2 == 1) || (n >= 4 && n % 2 == 0 && i % 2 == 1);
                bank.Bays.Add(new(x, x + w, plain ? -1 : motif, wall.Under(x + w * .5f).Ctx));
                x += w;
                if (i == n - 1) break;
                AddPier(x + half, true);
                x += 2 * half;
            }
            bank.Piers.Sort((a, b) => a.At.CompareTo(b.At));

            void AddPier(float at, bool inner = false)
            {
                if (!bank.Columns) return;
                var (line, _, ctx) = wall.Under(Math.Clamp(at, 0, wall.Length - .5f));
                var levels = Levels(bank, Math.Max(bank.From, at - half), Math.Min(bank.To, at + half));
                if (levels.Top > 56) bank.Piers.Add(new(at, half, wall.PierRelief, levels, ctx, line.Run) { Lit = inner });
            }
        }

        // Stairs and small steps split a wall into short stretches, and each may ask for a pier at its end. Of piers that
        // would stand inside one another only the one on the longest stretch is built, and the fields beside it close up.
        private void Thin()
        {
            var kept = new List<(Pier Pier, Bank Bank, Vector3 At, Vector3 Normal, float Low, float High)>();
            foreach (var bank in Walls.SelectMany(w => w.Banks).Where(b => b.Piers.Count > 0).OrderByDescending(b => b.Length).ThenBy(b => b.Wall.Lines[0].Line.Id).ToArray())
            {
                foreach (var pier in bank.Piers.OrderBy(p => p.Turn == null).ToArray())
                {
                    float t = Math.Clamp(pier.At, 0, bank.Wall.Length);
                    var at = bank.Wall.At(t);
                    var normal = bank.Wall.Frame(t).Normal;
                    float foot = bank.Wall.Origin.Z + bank.Wall.Foot(t), high = foot + bank.Clear;
                    var twin = kept.FirstOrDefault(k => k.Bank != bank && Vector3.Dot(k.Normal, normal) > .98f && Math.Abs(Vector3.Dot(k.At - at, normal)) < 3
                        && Vector2.Distance(new(k.At.X, k.At.Y), new(at.X, at.Y)) < (k.Pier.Half + pier.Half) * .9f && k.Low < high - 16 && foot < k.High - 16);
                    if (twin.Pier == null || pier.Turn != null)
                    {
                        kept.Add((pier, bank, at, normal, foot, high));
                        continue;
                    }
                    bank.Piers.Remove(pier);
                    float other = bank.Wall.Project(twin.At).T;
                    for (int i = 0; i < bank.Bays.Count; i++)
                    {
                        var bay = bank.Bays[i];
                        if (Math.Abs(bay.From - pier.At - pier.Half) < .5f) bank.Bays[i] = bay with { From = Math.Clamp(other + twin.Pier.Half, bank.From, bay.To - 8) };
                        else if (Math.Abs(pier.At - pier.Half - bay.To) < .5f) bank.Bays[i] = bay with { To = Math.Clamp(other - twin.Pier.Half, bay.From + 8, bank.To) };
                    }
                }
            }
        }

        /// <summary>
        /// Reads the heights of base, rail and coping that were actually built on one stretch of wall, measured from its foot at the
        /// middle of the stretch. <paramref name="top"/> is the height of the wall there where the head of it slopes.
        /// </summary>
        public OrderLevels Levels(Bank bank, float from, float to, float? top = null)
        {
            var wall = bank.Wall;
            float mid = Math.Clamp((from + to) * .5f, bank.From + .05f, Math.Max(bank.From + .05f, bank.To - .05f));
            float z = wall.Origin.Z + wall.Foot(mid);
            float clear = top ?? wall.Clear(from, to);
            if (bank.Capped) clear = Math.Min(clear, bank.High);
            float foot = bank.Low, rail = 0, head = clear;
            // Share of the stretch that one moulding covers, and its lower edge at the middle.
            (float Share, float Z) Over(TrimPart p)
            {
                float a = wall.Project(p.A).T, b = wall.Project(p.B).T;
                float k = Math.Abs(b - a) < .01f ? 0 : Math.Clamp((mid - a) / (b - a), 0, 1);
                return (Math.Min(Math.Max(a, b), to) - Math.Max(Math.Min(a, b), from), p.A.Z + (p.B.Z - p.A.Z) * k - z);
            }
            if (bank.Low == 0)
                foreach (var (line, start, _) in wall.Lines)
                {
                    if (start > to || start + Vector3.Distance(line.A, line.B) < from) continue;
                    foreach (var p in _trim.Foot(line)) if (Over(p).Share > 0) foot = Math.Max(foot, p.Height);
                    foreach (var p in _trim.Rail(line)) if (Over(p) is var (share, low) && share > (to - from) * .3f) rail = Math.Max(rail, low + p.Height);
                }
            if (!bank.Capped || bank.High > clear - 8)
                foreach (var p in wall.Crowns)
                {
                    var (share, low) = Over(p);
                    if (share < Math.Min(8, (to - from) * .2f)) continue;
                    // Only a coping that finishes this storey counts. The wall may carry others above and below.
                    if (low + p.Height > clear + 12 || low < clear * .5f) continue;
                    head = Math.Min(head, Math.Max(low, clear - 56));
                }
            return new(bank.Low, foot, rail, head, clear - .06f);
        }

        /// <summary>
        /// The levels of one bay, the slopes of its foot and its head, and the outline of the field where either is not straight.
        /// Heights count from the foot of the wall at the middle of the bay.
        /// </summary>
        public (OrderLevels Levels, float Rise, float Pitch, Vector2[]? Outline) Field(Bank bank, float from, float to)
        {
            var wall = bank.Wall;
            if (bank.Capped) return (Levels(bank, from, to), bank.Slope, 0, null);
            float mid = (from + to) * .5f, ground = wall.Foot(mid), width = to - from;
            int n = Math.Clamp((int)(width / 4), 8, 96);
            var foot = new float[n + 1];
            var head = new float[n + 1];
            float At(int i) => from + width * i / n;
            for (int i = 0; i <= n; i++)
            {
                var (lo, hi) = wall.Reach(Math.Clamp(At(i), bank.From + .05f, bank.To - .05f));
                (foot[i], head[i]) = (lo - ground, hi - ground);
            }
            // Slope of an edge, zero if it is all but level, or nothing if it is not one straight line.
            float? Straight(float[] edge)
            {
                if (edge.Max() - edge.Min() < 5) return 0;
                for (int i = 0; i <= n; i++) if (Math.Abs(edge[i] - (edge[0] + (edge[n] - edge[0]) * i / n)) > 1.5f) return null;
                return (edge[n] - edge[0]) / width;
            }
            float? rise = Straight(foot), pitch = Straight(head);
            if (rise is { } a && pitch is { } b) return (Levels(bank, from, to, b != 0 || a != 0 ? head[n / 2] : null), a, b, null);
            var levels = Levels(bank, from, to, head[n / 2]);
            // Rough ground gets a level sill where the wall is tall enough for one.
            float highest = foot.Max();
            if (rise == null && head.Min() - highest > 56) Array.Fill(foot, highest);
            float side = Math.Clamp(width * .06f, 4, 9), gap = Math.Clamp((levels.Head - levels.Sill) * .06f, 4, 10);
            float down = levels.Top - levels.Head + gap, up = levels.Sill + gap;
            var low = new List<Vector2>();
            var high = new List<Vector2>();
            int first = -1, count = 0;
            for (int i = 0, start = 0; i <= n + 1; i++)
            {
                bool open = i <= n && At(i) >= from + side - .1f && At(i) <= to - side + .1f && head[i] - down - foot[i] - up >= 18;
                if (open) continue;
                if (i - start > count) (first, count) = (start, i - start);
                start = i + 1;
            }
            if (count * width / n < 18) return (levels, 0, 0, []);
            for (int i = first; i < first + count; i++)
            {
                // The neighbours count too, so that no corner of the outline cuts across the edge of the wall.
                float lo = foot[i], hi = head[i];
                for (int k = Math.Max(0, i - 1); k <= Math.Min(n, i + 1); k++) (lo, hi) = (Math.Max(lo, foot[k] - 2), Math.Min(hi, head[k] + 2));
                low.Add(new(At(i), lo + up));
                high.Add(new(At(i), hi - down));
            }
            var outline = Simplify(low);
            var top = Simplify(high);
            top.Reverse();
            outline.AddRange(top);
            // No joiner would frame the outline of a cliff.
            return (levels, 0, 0, outline.Count > 14 ? [] : [.. outline]);
        }

        // Douglas-Peucker. What is left has no corners that a frame could not turn.
        private static List<Vector2> Simplify(List<Vector2> path)
        {
            var kept = new List<Vector2> { path[0] };
            void Split(int a, int b)
            {
                int worst = -1;
                float most = 1.6f;
                for (int i = a + 1; i < b; i++)
                {
                    float off = Math.Abs(path[i].Y - (path[a].Y + (path[b].Y - path[a].Y) * (path[i].X - path[a].X) / (path[b].X - path[a].X)));
                    if (off > most) (worst, most) = (i, off);
                }
                if (worst < 0) { kept.Add(path[b]); return; }
                Split(a, worst);
                Split(worst, b);
            }
            if (path.Count > 1) Split(0, path.Count - 1);
            return kept;
        }

        // ---- Leaning walls --------------------------------------------------------------------------

        // Battered walls and chamfers. They carry no mouldings, so each face is one elevation of its own.
        private void Lean(IReadOnlyList<RoomSolveContext> rooms)
        {
            var contexts = rooms.Where(HasOrder).ToDictionary(r => r.Room.Id);
            foreach (var run in _fields.Map.Surfaces)
            {
                if (run.Class != SurfaceClass.Wall || run.IsPatch || run.Ignored || run.IsNatural || Math.Abs(run.Normal.Z) is < .001f or > .75f || run.Polygons.Count == 0
                    || !contexts.TryGetValue(run.RoomId, out var ctx) || (ctx.KeepCustomTextures && !string.IsNullOrWhiteSpace(run.DominantMaterial)
                    && !VmapBrush.IsToolMaterial(run.DominantMaterial))) continue;
                var n = Vector3.Normalize(run.Normal);
                var normal = Vector3.Normalize(n with { Z = 0 });
                var along = Vector3.Cross(Vector3.UnitZ, normal);
                float lean = -n.Z / MathF.Sqrt(1 - n.Z * n.Z);
                float low = run.Polygons.Min(p => p.Min(v => v.Z)), t0 = run.Polygons.Min(p => p.Min(v => Vector3.Dot(v, along)));
                float width = run.Polygons.Max(p => p.Max(v => Vector3.Dot(v, along))) - t0;
                if (width < 28) continue;
                // The foot of the plane, straight below its lowest point.
                var origin = along * t0 + normal * (Vector3.Dot(run.Polygons[0][0], normal) - lean * (run.Polygons[0][0].Z - low)) + Vector3.UnitZ * low;
                int count = Math.Clamp((int)(width / 4), 8, 256);
                float step = width / count;
                var foot = new float[count + 1];
                var head = new float[count + 1];
                for (int i = 0; i <= count; i++)
                {
                    float t = Math.Clamp(i * step, .05f, width - .05f), lo = float.MaxValue, hi = float.MinValue;
                    foreach (var poly in run.Polygons)
                        for (int k = 0; k < poly.Length; k++)
                        {
                            var (a, b) = (poly[k], poly[(k + 1) % poly.Length]);
                            float ta = Vector3.Dot(a, along) - t0 - t, tb = Vector3.Dot(b, along) - t0 - t;
                            if (ta > 0 == tb > 0) continue;
                            float z = a.Z + (b.Z - a.Z) * ta / (ta - tb) - low;
                            (lo, hi) = (Math.Min(lo, z), Math.Max(hi, z));
                        }
                    // Something may stand against the wall or bury the foot of it.
                    bool Open(float z) => !_fields.Occupied(origin + along * t + Vector3.UnitZ * z + normal * (lean * z + 2.5f));
                    while (hi - lo >= Least && !Open(lo + 3)) lo += 4;
                    while (hi - lo >= Least && !Open(hi - 3)) hi -= 4;
                    if (hi - lo >= Least && Open((lo + hi) * .5f)) (foot[i], head[i]) = (lo, hi);
                }
                // A face of a boulder leans as well. A battered wall stands on a level foot or ends in a level head, and is nearly a rectangle.
                float area = 0, tall = head.Max() - foot.Where((_, i) => head[i] > 0).DefaultIfEmpty(0).Min();
                for (int i = 0; i <= count; i++) area += (head[i] - foot[i]) * step;
                if (tall < Least || area < width * tall * .62f || !(Level(foot) || Level(head))) continue;
                bool Level(float[] edge)
                {
                    var on = Enumerable.Range(0, count + 1).Where(i => head[i] > foot[i]).Select(i => edge[i]).Order().ToArray();
                    float middle = on[on.Length / 2];
                    return on.Count(v => Math.Abs(v - middle) < 3) >= on.Length * .72f;
                }
                var district = ctx.District(ctx.DistrictOf(run));
                for (int i = 0, start = -1; i <= count + 1; i++)
                {
                    bool open = i <= count && head[i] > foot[i];
                    if (open && start >= 0 && Math.Abs(head[i] - head[i - 1]) < 12 && Math.Abs(foot[i] - foot[i - 1]) < 12) continue;
                    if (start >= 0 && i - 1 > start) Lay(start, i - 1);
                    start = open ? i : -1;
                }

                void Lay(int first, int last)
                {
                    float a = first * step, b = last * step, clear = Enumerable.Range(first, last - first + 1).Average(i => head[i] - foot[i]);
                    if (b - a < 28 || clear < Least) return;
                    float pitch = OrderRule(ctx.Theme)!.Width * (district?.Bays ?? 1) * Math.Clamp(MathF.Sqrt(clear / 192), .8f, 1.5f), gap = 4.8f;
                    int n = Math.Max(1, (int)MathF.Round((b - a) / pitch));
                    if (n % 2 == 0) n += (b - a) / (n + 1) >= pitch * .7f ? 1 : -1;
                    float each = (b - a - (n - 1) * gap) / n;
                    for (int k = 0; k < n; k++)
                    {
                        float from = a + k * (each + gap), to = from + each;
                        int i0 = Math.Max(first, (int)MathF.Ceiling(from / step - .01f)), i1 = Math.Min(last, (int)MathF.Floor(to / step + .01f));
                        if (i1 - i0 < 2) continue;
                        var span = Enumerable.Range(i0, i1 - i0 + 1).ToArray();
                        float lo = span.Max(i => foot[i]), hi = span.Min(i => head[i]);
                        bool even = lo - span.Min(i => foot[i]) < 5 && span.Max(i => head[i]) - hi < 5 && hi - lo >= Least;
                        Vector2[]? outline = null;
                        if (!even)
                        {
                            float side = Math.Clamp(each * .06f, 4, 9);
                            var inner = span.Where(i => i * step >= from + side - .1f && i * step <= to - side + .1f && head[i] - foot[i] >= 30).ToArray();
                            if (inner.Length < 3 || inner[^1] - inner[0] != inner.Length - 1) continue;
                            var under = Simplify([.. inner.Select(i => new Vector2(i * step, foot[i] + 6))]);
                            var over = Simplify([.. inner.Select(i => new Vector2(i * step, head[i] - 6))]);
                            over.Reverse();
                            outline = [.. under, .. over];
                            (lo, hi) = (span.Min(i => foot[i]), span.Max(i => head[i]));
                        }
                        Slants.Add(new(run, ctx, origin, along, normal, lean, from, to, new(lo, lo, 0, hi, hi - .06f), outline,
                            even && hi - lo >= 72 && (n < 4 || k % 2 == 0) ? district?.Motif ?? 0 : -1));
                    }
                }
            }
        }

        // ---- Accents --------------------------------------------------------------------------------

        // The strong colour marks the axis of the longest walls of a room and nothing else.
        private void Accents()
        {
            // One centrepiece at a time. A second one in view makes both of them wallpaper.
            const float apart = 620;
            var taken = new List<Vector3>();
            foreach (var room in Walls.SelectMany(w => w.Banks).Where(b => b.Bays.Count > 0).GroupBy(b => b.Bays[b.Bays.Count / 2].Ctx.Room.Id))
            {
                int left = Math.Clamp(1 + (int)(room.First().Bays[0].Ctx.Room.FootprintArea / 300_000), 2, 5);
                foreach (var bank in room.OrderByDescending(b => b.Length).ThenBy(b => b.Wall.Lines[0].Line.Id))
                {
                    if (left == 0 || !bank.Columns || bank.Slope != 0 || bank.Bays.Count % 2 == 0 || bank.Length < 200) continue;
                    var bay = bank.Bays[bank.Bays.Count / 2];
                    if (bay.Width < 84) continue;
                    var at = Middle(bank, bay);
                    if (taken.Any(t => Vector3.DistanceSquared(t, at) < apart * apart)) continue;
                    taken.Add(at);
                    bay.Accent = true;
                    left--;
                }
            }
            Figures(taken);
        }

        // Where the field itself hangs. Two storeys of one wall share a foot, and that foot may lie far below both.
        private static Vector3 Middle(Bank bank, Bay bay)
            => bank.Wall.At(bay.Centre) + Vector3.UnitZ * (bank.Wall.Foot(bay.Centre) + (bank.Low + bank.Clear) * .5f);

        // The emblem of a motif follows the same rule at a smaller scale: on the axis of a wall, a few to a room, never two close
        // together. The panelling goes on without it everywhere else.
        private void Figures(List<Vector3> centrepieces)
        {
            const float apart = 512;
            var taken = new List<Vector3>(centrepieces);
            foreach (var room in Walls.SelectMany(w => w.Banks).Where(b => b.Bays.Count % 2 == 1).GroupBy(b => b.Bays[b.Bays.Count / 2].Ctx.Room.Id))
            {
                int left = Math.Clamp(1 + (int)(room.First().Bays[0].Ctx.Room.FootprintArea / 200_000), 1, 6);
                foreach (var bank in room.OrderByDescending(b => b.Length).ThenBy(b => b.Wall.Lines[0].Line.Id))
                {
                    if (left == 0) break;
                    var bay = bank.Bays[bank.Bays.Count / 2];
                    if (bay.Motif < 0 || bay.Accent || bay.Taken || bay.Width < 64 || bank.Length < 112) continue;
                    var at = Middle(bank, bay);
                    if (taken.Any(t => Vector3.DistanceSquared(t, at) < apart * apart)) continue;
                    taken.Add(at);
                    bay.Figure = true;
                    left--;
                }
            }
        }
    }

    /// <summary>Builds the members of every elevation, and mounts the wall lamps and fittings on their grid.</summary>
    private static void ApplyOrders(DecorFieldSampler sampler, IReadOnlyList<RoomSolveContext> rooms, TrimPlan trim,
        IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides, IReadOnlyList<InterpretedFeature> doorways, IReadOnlyList<DecorSolvedPiece> built,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights, int? onlyRoom = null)
    {
        if (!rooms.Any(HasOrder)) return;
        var plan = new OrderPlan(sampler, rooms, trim, built, doorways);
        var slots = new Dictionary<(int, int, string), int>();
        int Next(int room, int run, string slot)
        {
            int i = slots.GetValueOrDefault((room, run, slot));
            slots[(room, run, slot)] = i + 1;
            return i;
        }
        bool Dressed(RoomSolveContext ctx, DecorKitRule rule, int run) => ComputeMonotonicKeepProbability(ctx, rule, 1) is var keep && (keep >= .999f ||
            DecorDeterministicHash.UnitFloat(ctx.Seed, run, "order:" + rule.RuleId) < keep);
        var torches = built.Where(p => p.TargetClass == DecorTargetClass.Pillar && p.LayerKind == DecorKitRuleKind.LightFixture && !p.IsPinned).ToList();
        foreach (var wall in plan.Walls)
        {
            if (!Dressed(wall.Lead, wall.Rule, wall.Lines[0].Line.Run.Id)) continue;
            var fittings = new List<Fitting>();
            foreach (var bank in wall.Banks)
            {
                SeatTorches(bank, torches, pieces, lights);
                MountFittings(bank, plan, sampler, fittings);
            }
            foreach (var bank in wall.Banks)
            {
                foreach (var p in bank.Piers)
                {
                    int slot = Next(p.Ctx.Room.Id, p.Run.Id, "pier");
                    if (onlyRoom is { } room && room != p.Ctx.Room.Id) continue;
                    var foot = wall.At(p.At) + Vector3.UnitZ * wall.Foot(Math.Clamp(p.At, bank.From + .05f, bank.To - .05f));
                    var (along, normal) = wall.Frame(Math.Min(p.At, wall.Length - .05f));
                    Emit(p.Ctx, wall.Rule, wall.District, false, p.Run, "pier", slot, foot, normal, (profile, material, grade, uv, paint) => DecorKitGeometry.GeneratePier(profile,
                        foot, along, normal, p.Half, p.Relief, p.Levels, paint, p.Lit, material, grade, uv, p.Turn));
                }
                foreach (var b in bank.Bays)
                {
                    var run = wall.Under(b.Centre).Line.Run;
                    string part = b.Accent && !b.Taken ? "crest" : "bay";
                    int slot = Next(b.Ctx.Room.Id, run.Id, part);
                    if (onlyRoom is { } room && room != b.Ctx.Room.Id) continue;
                    var (levels, rise, pitch, outline) = plan.Field(bank, b.From, b.To);
                    float ground = wall.Foot(b.Centre);
                    // Curved walls are drawn flat and then bent.
                    var (along, normal) = wall.Frame(wall.Curved ? 0 : b.Centre);
                    var origin = (wall.Curved ? Vector3.Zero : wall.At(0)) with { Z = wall.Origin.Z + ground };
                    var field = Emit(b.Ctx, wall.Rule, wall.District, wall.Curved, run, part, slot, wall.At(b.Centre) + Vector3.UnitZ * (ground + levels.Sill), wall.Frame(b.Centre).Normal, (profile, material, grade, uv, paint) =>
                    {
                        var mesh = DecorKitGeometry.GenerateBay(profile, origin, along, normal, b.From, b.To, 3, levels, paint,
                            b.Taken ? -1 : b.Motif, b.Accent && !b.Taken, material, grade, uv, rise, pitch, outline,
                            b.Ctx.Theme.CrestStyle, DecorDeterministicHash.DerivePieceSeed(b.Ctx.MapSeed, run.Id, "crest"), b.Figure);
                        return wall.Curved ? DecorKitGeometry.Bend(mesh, along, normal, wall.Path()) : mesh;
                    });
                    if (field != null) field.Emblem = b.Figure && !b.Taken;
                }
            }
            foreach (var f in fittings)
                if (onlyRoom is not { } only || only == f.Ctx.Room.Id) Mount(f, wall, Next(f.Ctx.Room.Id, wall.Under(f.At).Line.Run.Id, f.Rule.ProfileOrModuleId));
        }

        foreach (var s in plan.Slants)
        {
            if (OrderRule(s.Ctx.Theme) is not { } rule || !Dressed(s.Ctx, rule, s.Run.Id)) continue;
            int slot = Next(s.Ctx.Room.Id, s.Run.Id, "bay");
            if (onlyRoom is { } room && room != s.Ctx.Room.Id) continue;
            float middle = (s.Levels.Base + s.Levels.Top) * .5f;
            Emit(s.Ctx, rule, s.Ctx.DistrictOf(s.Run), true, s.Run, "bay", slot, s.Origin + s.Along * ((s.From + s.To) * .5f) + Vector3.UnitZ * middle + s.Normal * (s.Lean * middle), s.Run.Normal,
                (profile, material, grade, uv, paint) => DecorKitGeometry.Lean(DecorKitGeometry.GenerateBay(profile, s.Origin, s.Along, s.Normal, s.From, s.To, 3, s.Levels, paint,
                    s.Motif, false, material, grade, uv, outline: s.Outline, figure: false), s.Normal, s.Lean, s.Origin.Z));
        }

        // A piece on a bent or leaning wall does not lie in one upright plane, so its relief has to be stated.
        DecorSolvedPiece? Emit(RoomSolveContext ctx, DecorKitRule rule, int district, bool shaped, InterpretedSurfaceRun run, string part, int slot, Vector3 at, Vector3 normal,
            Func<string, string, DecorColorGrade, float, OrderPaint, DecorMeshData> make)
        {
            var anchor = DecorPieceAnchorId.Create(ctx.Room.Id, "wallrun", run.Id, rule.ProfileOrModuleId, rule.Kind, part, slot);
            if (!EvaluateCandidateDecision(ctx, rule, anchor, at, masks, overrides, out var edit, out var profile, out bool pinned, out bool swapped, connected: true)) return null;
            if (!DecorKitGeometry.IsOrder(profile)) (profile, swapped) = (rule.ProfileOrModuleId, false);
            ResolvePieceMaterial(ctx, rule.MaterialRole, out string material, out var grade);
            var piece = FinalizeAndAddPiece(ctx, rule, anchor, profile, edit, pinned, swapped,
                DecorKitGeometry.DropSlivers(make(profile, material, grade, ResolveUvScale(ctx, rule.MaterialRole), PaintOf(ctx.District(district)))),
                at, normal, pieces, lights, district);
            if (piece != null && shaped) piece.Relief = 4;
            return piece;
        }

        void Mount(Fitting f, Elevation wall, int slot)
        {
            var rule = f.Rule;
            var (along, normal) = wall.Frame(f.At);
            var at = wall.At(f.At) + Vector3.UnitZ * (wall.Foot(f.At) + f.Height) + normal * f.Out;
            var anchor = DecorPieceAnchorId.Create(f.Ctx.Room.Id, "wallrun", wall.Under(f.At).Line.Run.Id, rule.ProfileOrModuleId, rule.Kind, "mount", slot);
            if (!EvaluateCandidateDecision(f.Ctx, rule, anchor, at, masks, overrides, out var edit, out var profile, out bool pinned, out bool swapped, connected: true)) return;
            int seed = DecorDeterministicHash.DerivePieceSeed(f.Ctx.Seed, f.Ctx.Room.Id, rule.RuleId);
            ResolvePieceMaterial(f.Ctx, rule.MaterialRole, out string material, out var grade);
            DecorMeshData mesh;
            // A pillar in front of this wall can already carry a light.
            if (rule.Kind == DecorKitRuleKind.LightFixture && pieces.Any(p => p.EmitsLight && p.LayerKind == DecorKitRuleKind.LightFixture && Vector3.DistanceSquared(p.AnchorPos, at) < 64 * 64)) return;
            if (rule.Kind == DecorKitRuleKind.Module)
            {
                if (!DecorKitGeometry.IsKnownModule(profile)) profile = rule.ProfileOrModuleId;
                mesh = DecorKitGeometry.GenerateModule(profile, new(at, along, Vector3.UnitZ, normal, f.Width, f.Tall, Math.Min(8, rule.ReliefDepth),
                    Math.Min(8, rule.ReliefDepth), f.Width, ResolveUvScale(f.Ctx, rule.MaterialRole), seed), material, grade);
            }
            else
            {
                if (!DecorKitGeometry.IsKnownProp(profile)) profile = rule.ProfileOrModuleId;
                mesh = DecorKitGeometry.IsWallLamp(profile)
                    ? DecorKitGeometry.GenerateWallLamp(profile, f.Ctx.Theme.LampStyle, at, normal, f.Scale, f.Panel, material, grade, seed + slot)
                    : DecorKitGeometry.GenerateProp(profile, at, normal, Vector3.UnitZ, ComputePropScale(f.Ctx, rule, profile), seed, material, grade);
            }
            FinalizeAndAddPiece(f.Ctx, rule, anchor, profile, edit, pinned, swapped, mesh, at, normal, pieces, lights, wall.District);
        }
    }

    /// <summary>A lamp, a gauge or a niche that has a place in the setting out of the wall.</summary>
    private sealed record Fitting(DecorKitRule Rule, RoomSolveContext Ctx, float At, float Height, float Out, float Width = 0, float Tall = 0,
        float Scale = 1, bool Panel = false);

    // A torch on a free-standing pillar hangs on a plain field. What looks like a pillar may be a stretch of a longer
    // wall. There the torch would hang in front of a field or a crest, and the piers carry the lamps already.
    private static void SeatTorches(Bank bank, List<DecorSolvedPiece> torches, List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        var wall = bank.Wall;
        if (wall.Curved || torches.Count == 0) return;
        var (along, normal) = wall.Frame(bank.From);
        for (int i = torches.Count - 1; i >= 0; i--)
        {
            var torch = torches[i];
            var d = torch.AnchorPos - wall.At(0);
            float t = Vector3.Dot(d, along), z = torch.AnchorPos.Z - wall.Origin.Z - wall.Foot(Math.Clamp(t, bank.From + .05f, bank.To - .05f));
            if (Vector3.Dot(torch.AnchorNormal, normal) < .99f || MathF.Abs(Vector3.Dot(d, normal)) > 14 || t < bank.From - 4 || t > bank.To + 4 ||
                z < bank.Low || z > bank.Low + bank.Clear) continue;
            if (bank.Bays.Count == 1 && bank.Length <= 144) bank.Bays[0].Taken = true;
            else
            {
                pieces.Remove(torch);
                lights.RemoveAll(l => l.SourcePieceId == torch.PieceId);
            }
            torches.RemoveAt(i);
        }
    }

    private static void MountFittings(Bank bank, OrderPlan plan, DecorFieldSampler sampler, List<Fitting> fittings)
    {
        if (bank.Bays.Count == 0 || !bank.Columns || bank.Slope != 0) return;
        var wall = bank.Wall;
        var ctx = bank.Bays[bank.Bays.Count / 2].Ctx;
        var rules = ctx.Theme.KitRules.Where(r => r.TargetClass == DecorTargetClass.WallBay && !IsLayerHidden(ctx.HiddenLayers, r.Kind)
            && ComputeMonotonicKeepProbability(ctx, r, 1) > .001f).OrderBy(r => r.RuleId, StringComparer.Ordinal).ToArray();
        int district = wall.District;
        float clear = wall.Clear(bank.From, bank.To);

        // One kind of lamp to a district, on alternate piers, all at one height.
        // A torch made for free-standing pillars also belongs on the piers of a wall.
        var lamps = ctx.Theme.KitRules.Where(r => r.Kind == DecorKitRuleKind.LightFixture && r.TargetClass is DecorTargetClass.WallBay or DecorTargetClass.Pillar
            && DecorKitGeometry.IsWallLamp(r.ProfileOrModuleId) && !IsLayerHidden(ctx.HiddenLayers, r.Kind) && ComputeMonotonicKeepProbability(ctx, r, 1) > .001f)
            .OrderBy(r => r.RuleId, StringComparer.Ordinal).ToArray();
        if (lamps.Length > 0 && clear >= 104)
        {
            var lamp = lamps[district % lamps.Length];
            float height = Math.Clamp(clear * .58f, 84, 132);
            var inner = bank.Piers.Where(p => p.Lit).ToArray();
            if (inner.Length > 0)
            {
                // Lamps flank the middle bay, then skip a pier at a time towards the ends.
                float middle = (bank.From + bank.To) * .5f;
                var side = inner.Where(p => p.At > middle - .5f).OrderBy(p => p.At).ToArray();
                for (int i = 0; i < side.Length; i += 2)
                {
                    foreach (var p in inner.Where(p => Math.Abs(Math.Abs(p.At - middle) - Math.Abs(side[i].At - middle)) < 1))
                        fittings.Add(new(lamp, p.Ctx, p.At, height, p.Relief - .4f, Scale: Math.Clamp(p.Half / 7, .85f, 1.3f)));
                }
            }
            else if (bank.Length >= 104 && !bank.Bays[0].Accent && !bank.Bays[0].Taken)
            {
                var bay = bank.Bays[0];
                var field = plan.Levels(bank, bay.From, bay.To);
                float room = field.Head - field.Sill, scale = Math.Clamp(Math.Min((bay.Width - 24) / 44, (room - 14) / 68), .6f, 1.7f);
                // A plaque is a feature. A row of them in one view is a pattern nobody meant.
                var place = wall.At(bay.Centre) + Vector3.UnitZ * wall.Foot(bay.Centre);
                if (room >= 56 && plan.Plaques.All(p => Vector2.DistanceSquared(new(p.X, p.Y), new(place.X, place.Y)) > 480 * 480 || MathF.Abs(p.Z - place.Z) > 224))
                {
                    plan.Plaques.Add(place);
                    bay.Taken = true;
                    fittings.Add(new(lamp, ctx, bay.Centre, room > 170 ? Math.Max(height, field.Sill + 40 * scale) : (field.Sill + field.Head) * .5f, 1.2f, Scale: scale, Panel: true));
                }
            }
        }
        // The middle bay of a long wall carries the centrepiece of the theme. Now and then a loose fitting takes its place.
        var centre = bank.Bays[bank.Bays.Count / 2];
        var props = rules.Where(r => r.Kind == DecorKitRuleKind.Prop).ToArray();
        if (!centre.Accent || centre.Taken) return;
        var levels = plan.Levels(bank, centre.From, centre.To);
        float open = levels.Head - levels.Sill;
        float roll = DecorDeterministicHash.UnitFloat(ctx.MapSeed, wall.Lines[0].Line.Run.Id, "axis");
        if (props.Length > 0 && open >= 72 && roll < .3f)
        {
            var prop = props[(district + wall.Lines[0].Line.RoomId) % props.Length];
            if (prop.ProfileOrModuleId == "wall_banner" && open < 120) return;
            centre.Taken = true;
            fittings.Add(new(prop, ctx, centre.Centre, prop.ProfileOrModuleId == "wall_banner" ? levels.Head - 14 : levels.Sill + open * .5f, 1.2f));
        }
    }
}
