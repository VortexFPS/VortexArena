using System.Numerics;
using VortexArena.Formats.Vmap;

namespace VortexArena.Decor;

public static partial class DecorSolver
{
    /// <summary>One fitted length of base, coping or service moulding, before its mesh is made.</summary>
    private sealed class TrimPart
    {
        public required TrimLine Line { get; init; }
        public required RoomSolveContext Ctx { get; init; }
        public required DecorKitRule Rule { get; init; }
        /// <summary>Both ends of the lower edge of the section, on the wall.</summary>
        public Vector3 A, B;
        public float Height, Relief;
        public string Slot = string.Empty;
        public TrimPart? Prev, Next;
        /// <summary>The end was cut away for a doorway or a pickup.</summary>
        public bool CutA, CutB;
        /// <summary>The end turns back into the wall instead of showing a sawn face.</summary>
        public bool ReturnA, ReturnB;
        public DecorPieceAnchorId Anchor;
        public DecorPieceOverride? Override;
        public string Profile = string.Empty;
        public bool Pinned, Swapped;
        /// <summary>The room that sets the material of the whole circuit.</summary>
        public required RoomSolveContext Owner;
        public float Offset, Scale;

        public Vector3 Normal => Line.Normal;
        public float Length => Vector3.Distance(A, B);
        public Vector3 Along => Vector3.Normalize(B - A);
        public WallStrip Strip => new(A, B, Normal, Height, Relief, Anchor, Override, Profile, Pinned, Swapped);
    }

    /// <summary>
    /// Every moulding of a map, laid out in one go. A base or a coping is a property of a whole building, so whether
    /// it is there, how tall it is and what it is made of are settled per connected circuit and never per wall.
    /// </summary>
    private sealed class TrimPlan
    {
        private const float LowFoot = 14, Crown = 18;
        /// <summary>What is left of an edge up to this length follows the rest of it, as long as the moulding fits.</summary>
        private const float Remnant = 96;

        private readonly record struct Span(TrimLine Line, float From, float To, bool Strong)
        {
            public float Length => To - From;
        }
        private sealed record Chain(List<Span> Spans, bool Closed)
        {
            public float Length => Spans.Sum(s => s.Length);
            public float Strong => Spans.Sum(s => s.Strong ? s.Length : 0);
        }

        private readonly DecorFieldSampler _fields;
        private readonly Dictionary<int, RoomSolveContext> _rooms;
        private readonly IReadOnlyList<DecorPaintedMaskChannel> _masks;
        private readonly OverrideIndex _overrides;
        private readonly IReadOnlyList<InterpretedFeature> _doorways;
        private readonly InterpretedEntityAttachment[] _entities;
        private readonly InterpretedFeature[] _pillars;
        private readonly Dictionary<(int Room, string Rule), List<TrimPart>> _parts = new();
        private readonly Dictionary<int, (float Foot, float Head)> _reserved = new();
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private readonly Dictionary<TrimLine, List<TrimPart>> _feet = new(), _rails = new();
        private readonly Dictionary<int, List<TrimPart>> _crowns = new();
        private readonly HashSet<TrimLine> _shafts = [];

        public TrimPlan(DecorFieldSampler fields, IEnumerable<RoomSolveContext> rooms, IReadOnlyList<DecorPaintedMaskChannel> masks,
            OverrideIndex overrides, IReadOnlyList<InterpretedFeature> doorways)
        {
            _fields = fields;
            _rooms = rooms.ToDictionary(r => r.Room.Id);
            _masks = masks;
            _overrides = overrides;
            _doorways = doorways;
            _entities = fields.Map.Entities.Where(DecorFairnessChecker.NeedsClearance).ToArray();
            _pillars = fields.Map.Features.Where(f => f.Kind == InterpretedFeatureKind.Pillar && !f.Ignored).ToArray();
            foreach (var theme in _rooms.Values.GroupBy(r => r.Theme.Id).OrderBy(g => g.Key, StringComparer.Ordinal))
            foreach (var target in new[] { DecorTargetClass.WallFoot, DecorTargetClass.WallHead })
            {
                var pack = theme.First().Theme;
                var rules = pack.KitRules.Where(r => r.Kind == DecorKitRuleKind.Sweep && r.TargetClass == target)
                    .OrderBy(r => Services(r.ProfileOrModuleId)).ThenByDescending(r => r.Height)
                    .ThenBy(r => r.RuleId, StringComparer.Ordinal).ToArray();
                if (rules.Length > 0) Layout(pack.Id, target == DecorTargetClass.WallHead, rules);
            }
        }

        /// <summary>Pipes and cables run beside a moulding. They never replace one.</summary>
        private static bool Services(string profile) => profile is "pipe_single" or "pipe_twin" or "cable_bundle" or "rail_bar";

        public IReadOnlyList<TrimPart> For(int room, DecorKitRule rule) =>
            _parts.TryGetValue((room, rule.RuleId), out var parts) ? parts : [];

        /// <summary>The base moulding along one wall edge.</summary>
        public IReadOnlyList<TrimPart> Foot(TrimLine line) => _feet.TryGetValue(line, out var parts) ? parts : [];
        /// <summary>The wainscot above the base of one wall edge.</summary>
        public IReadOnlyList<TrimPart> Rail(TrimLine line) => _rails.TryGetValue(line, out var parts) ? parts : [];
        /// <summary>Every coping and frieze on one wall.</summary>
        public IReadOnlyList<TrimPart> Crowns(int run) => _crowns.TryGetValue(run, out var parts) ? parts : [];
        public IEnumerable<TrimPart> AllCrowns => _crowns.Values.SelectMany(c => c);
        /// <summary>The edge belongs to a free-standing column.</summary>
        public bool OnShaft(TrimLine line) => _shafts.Contains(line);

        /// <summary>Wall height taken by the mouldings at the bottom and the top of one wall.</summary>
        public (float Foot, float Head) Reserved(int run) => _reserved.GetValueOrDefault(run);

        // ---- Which edges carry a moulding -----------------------------------------------------

        private void Layout(string theme, bool head, DecorKitRule[] rules)
        {
            var main = rules[0];
            var lines = _fields.TrimLines.Where(l => l.Head == head && !l.Run.Ignored && !l.Run.IsNatural && _rooms.TryGetValue(l.RoomId, out var ctx)
                && ctx.Theme.Id == theme && !IsLayerHidden(ctx.HiddenLayers, main.Kind)
                && (Edited || ComputeMonotonicKeepProbability(ctx, main, 1) > .001f)).ToArray();
            var kept = new List<(Chain Chain, float Height, float Relief)>();
            float relief = Math.Min(main.ReliefDepth, 8);
            var bridges = head ? [] : Bridges(lines);
            if (head)
            {
                float height = Math.Min(main.Height, Crown);
                foreach (var chain in Chains(lines, (l, clear) => HeadClass(l, clear, height)))
                    if (KeepHead(chain)) kept.Add((chain, height, relief));
                // A low platform gets a slim nosing in place of a full coping.
                var used = kept.SelectMany(k => k.Chain.Spans).Select(s => s.Line).ToHashSet();
                foreach (var chain in Chains(lines.Where(l => !used.Contains(l)).ToArray(), NosingClass))
                    if (chain.Length >= 96 && chain.Spans.Any(s => s.Length >= 48))
                        kept.Add((chain, Math.Min(5, height), Math.Min(2, relief)));
            }
            else
            {
                foreach (var chain in Merge(Chains(lines, (l, clear) => FootClass(l, clear, Math.Min(LowFoot, main.Height), bridges),
                    (l, clear) => l.Edge == TrimEdge.Underside && !l.Opening && clear >= Math.Min(LowFoot, main.Height) + 3)
                    .Where(c => KeepFoot(c, relief)).ToList()))
                {
                    // A few low sills on the way do not take the height from the base of a whole room.
                    bool full = chain.Spans.All(s => s.Line.Edge != TrimEdge.Underside && ClearIn(s) >= main.Height + (s.Strong ? main.Height : 3));
                    kept.Add((chain, full ? main.Height : Math.Min(LowFoot, main.Height), relief));
                }
            }
            var order = head ? null : OrderRule(_rooms.Values.First(r => r.Theme.Id == theme).Theme);
            foreach (var (chain, height, depth) in kept)
            {
                bool on = Keeps(chain, main);
                if (!on && !Edited) continue;
                var parts = Fit(chain, main, height, depth, 0, string.Empty, on);
                foreach (var p in parts) Reserve(p, height);
                if ((on || parts.Count > 0) && Shaft(chain, out _)) _shafts.UnionWith(chain.Spans.Select(s => s.Line));
                if (!head) Index(_feet, parts);
                // An order brings a rail of its own.
                if (order != null) Wainscot(chain, order, height, on);
                else for (int i = 1; i < rules.Length && height > 6; i++) Accompany(chain, rules[i], height, i, on);
            }
            if (order != null) Plinths(lines.Where(l => l.Edge == TrimEdge.Ledge && !_feet.ContainsKey(l)).ToArray(), order);
        }

        // Where the floor in front of a wall narrows to a ledge for a few steps, the base still has room to stand on it.
        private static HashSet<TrimLine> Bridges(TrimLine[] lines)
        {
            var bridges = new HashSet<TrimLine>();
            var seen = new HashSet<TrimLine>();
            foreach (var line in lines)
            {
                if (line.Edge != TrimEdge.Ledge || !seen.Add(line)) continue;
                var first = line;
                while (first.Prev is { Edge: TrimEdge.Ledge } p && p != line) first = p;
                var ledge = new List<TrimLine>();
                var last = first;
                for (TrimLine? at = first; at is { Edge: TrimEdge.Ledge } && (at != first || ledge.Count == 0); at = at.Next) { ledge.Add(at); last = at; }
                seen.UnionWith(ledge);
                bool left = first.Prev is { Edge: TrimEdge.Floor }, right = last.Next is { Edge: TrimEdge.Floor };
                if (!(left && right) && !(left && last.Next == null && last.StopB == TrimStop.Butt) && !(right && first.Prev == null && first.StopA == TrimStop.Butt)) continue;
                if (ledge.Sum(l => l.Length) <= 256 && ledge.All(l => l.Shelf >= 6)) bridges.UnionWith(ledge);
            }
            // A floor that tapers off beside a slanting wall gives out a hand's breadth before the corner. The base goes on to the end.
            foreach (var line in lines.Where(l => l.Edge == TrimEdge.Floor))
            {
                Carry(line, l => l.Next);
                Carry(line, l => l.Prev);
            }
            return bridges;

            void Carry(TrimLine floor, Func<TrimLine, TrimLine?> step)
            {
                var tail = new List<TrimLine>();
                float length = 0;
                for (var at = step(floor); at is { Edge: TrimEdge.Ledge, Shelf: >= 6 } && !tail.Contains(at); at = step(at))
                {
                    if ((length += at.Length) > Remnant) return;
                    tail.Add(at);
                }
                bridges.UnionWith(tail);
            }
        }

        private static void Index(Dictionary<TrimLine, List<TrimPart>> index, List<TrimPart> parts)
        {
            foreach (var p in parts)
            {
                if (!index.TryGetValue(p.Line, out var list)) index[p.Line] = list = [];
                list.Add(p);
            }
        }

        // Where the map has a baseboard of its own, that is the plinth, and the rail finishes it at the height it has elsewhere.
        // A wall above a string course gets the cap of the rail alone.
        private void Plinths(TrimLine[] ledges, DecorKitRule order)
        {
            float Tall(TrimLine l) => Math.Max(DecorKitGeometry.RailCap, order.Height - l.Plinth);
            // The floor below may step. The rail keeps the height that suits most of its length.
            foreach (var course in Chains(ledges, (l, clear) => Class(l, clear, DecorKitGeometry.RailCap)))
            foreach (var chain in Chains([.. course.Spans.Select(s => s.Line).Distinct()], (l, clear) => Class(l, clear, Common(course))))
            {
                float height = Common(course);
                if (!Answers(course, chain) || IsLayerHidden(Owner(chain).HiddenLayers, order.Kind) || Shaft(chain, out _)) continue;
                bool on = Keeps(chain, order);
                if (!on && !Edited) continue;
                bool butted = !chain.Closed && chain.Spans[0].Line.StopA == TrimStop.Butt && chain.Spans[^1].Line.StopB == TrimStop.Butt;
                if (chain.Strong < chain.Length * .4f || chain.Length < (butted ? 48 : 96)) continue;
                var parts = Fit(chain, RailRule(order), height, 4, 0, "rail", on);
                foreach (var p in parts) Reserve(p, height);
                Index(_rails, parts);
            }
            float Common(Chain c) => c.Spans.GroupBy(s => MathF.Round(Tall(s.Line) * 2) * .5f).OrderByDescending(g => g.Sum(s => s.Length)).ThenBy(g => g.Key).First().Key;
            static int Class(TrimLine l, float clear, float height)
            {
                var d = l.B - l.A;
                if (Math.Abs(d.Z) > MathF.Sqrt(d.X * d.X + d.Y * d.Y) * .8f) return 0;
                return clear >= height + 40 ? 2 : clear >= height + 14 ? 1 : 0;
            }
        }

        // A doorway parts the edge of one wall into several chains, and each of them only answers for its own rail.
        private static bool Answers(Chain chain, Chain rail) =>
            rail.Spans.Any(s => chain.Spans.Any(c => c.Line == s.Line && c.From < s.To - .5f && c.To > s.From + .5f));

        // A wainscot stands on the base and follows it round the room, wherever there is wall enough above the rail.
        private void Wainscot(Chain chain, DecorKitRule order, float foot, bool on)
        {
            var lead = Owner(chain);
            if (order.Height < foot + 12 || IsLayerHidden(lead.HiddenLayers, order.Kind) || Shaft(chain, out _)) return;
            on &= Keeps(chain, order);
            if (!on && !Edited) return;
            var lines = chain.Spans.Select(s => s.Line).Distinct().ToArray();
            foreach (var part in Chains(lines, Class))
            {
                if (!Answers(chain, part)) continue;
                bool butted = !part.Closed && part.Spans[0].Line.StopA == TrimStop.Butt && part.Spans[^1].Line.StopB == TrimStop.Butt;
                if (part.Strong < part.Length * .4f || part.Length < (butted ? 48 : 96)) continue;
                var parts = Fit(part, RailRule(order), order.Height - foot, 4, foot, "rail", on);
                foreach (var p in parts) Reserve(p, order.Height);
                Index(_rails, parts);
            }
            int Class(TrimLine l, float clear)
            {
                var d = l.B - l.A;
                if (l.Edge == TrimEdge.Underside || Math.Abs(d.Z) > MathF.Sqrt(d.X * d.X + d.Y * d.Y) * .8f) return 0;
                return clear >= order.Height + 40 ? 2 : clear >= order.Height + 14 ? 1 : 0;
            }
        }

        // A second course follows the first at a distance, on tall walls only and not on every circuit.
        private void Accompany(Chain chain, DecorKitRule rule, float primary, int order, bool on)
        {
            bool head = chain.Spans[0].Line.Head, service = Services(rule.ProfileOrModuleId);
            float need = head ? 176 : 144;
            var lead = Owner(chain);
            if (IsLayerHidden(lead.HiddenLayers, rule.Kind)) return;
            on &= Keeps(chain, rule) && DecorDeterministicHash.UnitFloat(lead.Seed, chain.Spans[0].Line.Run.Id, "course:" + rule.RuleId) <= (service ? .62f : .8f);
            if (!on && !Edited) return;
            float height = Math.Min(rule.Height, head ? Crown : 16), relief = Math.Min(rule.ReliefDepth, 8);
            float gap = service ? 4 : 22;
            var piece = new List<Span>();
            void Flush()
            {
                if (piece.Sum(s => s.Length) >= 128)
                {
                    bool closed = chain.Closed && piece.Count == chain.Spans.Count;
                    foreach (var p in Fit(new([.. piece], closed), rule, height, relief, primary + gap, head ? "frieze" : "dado", on))
                        Reserve(p, primary + gap + height);
                }
                piece.Clear();
            }
            foreach (var s in chain.Spans)
            {
                if (ClearIn(s) < need || s.Line.Raking || s.Line.Edge is TrimEdge.Underside || (s.Line.Patch > 0 && service && height > 14)) Flush();
                else piece.Add(s);
            }
            Flush();
        }

        private void Reserve(TrimPart p, float height)
        {
            var (foot, head) = _reserved.GetValueOrDefault(p.Line.Run.Id);
            _reserved[p.Line.Run.Id] = p.Line.Head ? (foot, Math.Max(head, height)) : (Math.Max(foot, height), head);
        }

        private static float ClearIn(Span s)
        {
            float min = float.MaxValue;
            foreach (var c in s.Line.Clear)
                if (Math.Min(c.End, s.To) - Math.Max(c.Start, s.From) > .5f) min = Math.Min(min, Math.Min(c.ClearStart, c.ClearEnd));
            return min == float.MaxValue ? s.Line.MinClear : min;
        }

        // 0 leaves the edge bare, 1 carries a moulding on from its neighbours, 2 asks for one by itself.
        private static int FootClass(TrimLine l, float clear, float low, HashSet<TrimLine> bridges)
        {
            var d = l.B - l.A;
            float slope = Math.Abs(d.Z) / Math.Max(.1f, MathF.Sqrt(d.X * d.X + d.Y * d.Y));
            if (l.Edge == TrimEdge.Ledge) return bridges.Contains(l) && clear >= low + 3 ? 1 : 0;
            // A thin slab is finished by its coping alone. A second moulding under it only makes it look heavier.
            if (l.Edge == TrimEdge.Underside) return l.Opening || slope > .7f || clear < 56 ? 0 : clear >= 72 ? 2 : 1;
            return slope > 1.05f || clear < low + 3 ? 0 : clear >= 48 ? 2 : 1;
        }

        private static int HeadClass(TrimLine l, float clear, float height)
        {
            var d = l.B - l.A;
            if (Math.Abs(d.Z) > MathF.Sqrt(d.X * d.X + d.Y * d.Y) * 1.05f) return 0;
            if (l.Edge == TrimEdge.Ceiling) return clear >= 72 ? 2 : clear >= height + 3 ? 1 : 0;
            if (l.Opening && l.Length < 96) return 0;
            return clear >= 64 || (clear >= 28 && l.Drop >= 72) ? 2 : clear >= height + 3 ? 1 : 0;
        }

        private static int NosingClass(TrimLine l, float clear) => l.Edge == TrimEdge.Coping && !l.Opening && !l.Raking && clear >= 20 ? 2 : 0;

        private static List<Chain> Chains(TrimLine[] lines, Func<TrimLine, float, int> classify, Func<TrimLine, float, bool>? fits = null)
        {
            var spans = new Dictionary<TrimLine, List<Span>>();
            foreach (var l in lines)
            {
                var list = new List<Span>();
                int last = 0;
                var kinds = l.Clear.Select(c => classify(l, Math.Min(c.ClearStart, c.ClearEnd))).ToArray();
                if (fits != null) Remnants(l, kinds, fits);
                for (int i = 0; i < kinds.Length; i++)
                {
                    var c = l.Clear[i];
                    int kind = kinds[i];
                    if (kind == 0) { if (c.End - c.Start > .5f) last = 0; continue; }
                    if (last > 0 && list.Count > 0) list[^1] = list[^1] with { To = c.End, Strong = list[^1].Strong || kind == 2 };
                    else list.Add(new(l, c.Start, c.End, kind == 2));
                    last = kind;
                }
                list.RemoveAll(s => s.Length < 1);
                if (list.Count > 0) spans[l] = list;
            }
            Span? Before(Span s) => s.From < .6f && s.Line.Prev is { } p && Alike(p, s.Line) && spans.TryGetValue(p, out var at)
                && at[^1].To > p.Length - .6f ? at[^1] : null;
            Span? After(Span s) => s.To > s.Line.Length - .6f && s.Line.Next is { } n && Alike(n, s.Line) && spans.TryGetValue(n, out var at)
                && at[0].From < .6f ? at[0] : null;
            var chains = new List<Chain>();
            var seen = new HashSet<Span>();
            foreach (var first in lines.Where(spans.ContainsKey).SelectMany(l => spans[l]))
            {
                if (seen.Contains(first)) continue;
                var start = first;
                bool closed = false;
                var back = new HashSet<Span> { first };
                while (Before(start) is { } prev)
                {
                    if (!back.Add(prev)) { closed = prev == first; break; }
                    start = prev;
                }
                if (closed) start = first;
                var chain = new List<Span>();
                for (Span? s = start; s is { } at && seen.Add(at); s = After(at)) chain.Add(at);
                chains.Add(new(chain, closed));
            }
            return chains;
        }

        // A few steps where the wall is lower than it should be do not part an edge, nor end it just before a corner.
        private static void Remnants(TrimLine line, int[] kinds, Func<TrimLine, float, bool> fits)
        {
            if (!kinds.Any(k => k > 0)) return;
            for (int from = 0; from < kinds.Length; from++)
            {
                if (kinds[from] > 0) continue;
                int to = from;
                while (to + 1 < kinds.Length && kinds[to + 1] == 0) to++;
                var gap = line.Clear.Skip(from).Take(to - from + 1).ToArray();
                if (gap[^1].End - gap[0].Start <= Remnant && gap.All(c => fits(line, Math.Min(c.ClearStart, c.ClearEnd)))) Array.Fill(kinds, 1, from, gap.Length);
                from = to;
            }
        }

        // A base that turns into the edge of a deck at the same level is one moulding once both are wanted.
        private static List<Chain> Merge(List<Chain> chains)
        {
            var starts = chains.Where(c => !c.Closed && c.Spans[0].From < .6f).ToDictionary(c => c.Spans[0].Line);
            Chain? Follow(Chain c) => c.Spans[^1] is var s && s.To > s.Line.Length - .6f && s.Line.Next is { } n
                && starts.TryGetValue(n, out var next) ? next : null;
            var follows = new Dictionary<Chain, Chain>(ReferenceEqualityComparer.Instance);
            var preceded = new HashSet<Chain>(ReferenceEqualityComparer.Instance);
            foreach (var c in chains)
                if (!c.Closed && Follow(c) is { } next) { follows[c] = next; preceded.Add(next); }
            var merged = new List<Chain>();
            var seen = new HashSet<Chain>(ReferenceEqualityComparer.Instance);
            foreach (var first in chains.OrderBy(preceded.Contains))
            {
                if (!seen.Add(first)) continue;
                var spans = new List<Span>(first.Spans);
                var at = first;
                while (follows.TryGetValue(at, out var next) && seen.Add(next))
                {
                    spans.AddRange(next.Spans);
                    at = next;
                }
                merged.Add(new(spans, first.Closed || (at != first && follows.TryGetValue(at, out var back) && back == first)));
            }
            return merged;
        }

        // The base of a storey and the edge of a suspended deck are different members.
        private static bool Alike(TrimLine a, TrimLine b) => a.Head || a.Edge == TrimEdge.Underside == (b.Edge == TrimEdge.Underside);

        private bool KeepFoot(Chain c, float relief)
        {
            float length = c.Length;
            if (c.Spans[0].Line.Edge == TrimEdge.Underside)
            {
                if (c.Closed) return length >= 192;
                // The head of an opening, or a beam between two walls, is a lintel and not a deck.
                bool flat = c.Spans.All(s => Vector3.Dot(s.Line.Normal, c.Spans[0].Line.Normal) > .999f);
                if (flat && (c.Spans.Any(s => s.Line.Raking) || (length < 256 && c.Spans[0].Line.StopA != TrimStop.Free &&
                    c.Spans[^1].Line.StopB != TrimStop.Free))) return false;
                return length >= 128;
            }
            if (c.Strong < length * .3f) return false;
            if (Shaft(c, out bool crate)) return !crate;
            bool butted = !c.Closed && c.Spans[0].Line.StopA == TrimStop.Butt && c.Spans[^1].Line.StopB == TrimStop.Butt;
            return length >= (butted ? Math.Max(20, relief * 3) : 64);
        }

        private bool KeepHead(Chain c)
        {
            float length = c.Length;
            if (c.Strong < length * .35f) return false;
            if (Shaft(c, out bool crate)) return !crate;
            bool butted = !c.Closed && c.Spans[0].Line.StopA == TrimStop.Butt && c.Spans[^1].Line.StopB == TrimStop.Butt;
            return length >= (butted ? 48 : 96);
        }

        // A closed circuit that turns outward goes round a free-standing solid: a column or a box.
        private bool Shaft(Chain c, out bool crate)
        {
            crate = false;
            if (!c.Closed || c.Length >= 400) return false;
            float turn = 0;
            for (int i = 0; i < c.Spans.Count; i++)
                turn += Vector3.Dot(c.Spans[(i + 1) % c.Spans.Count].Line.Normal, c.Spans[i].Line.Along);
            if (turn <= 0) return false;
            float clear = c.Spans.Min(ClearIn);
            var lead = Owner(c);
            var mid = c.Spans.Aggregate(Vector3.Zero, (v, s) => v + (s.Line.A + s.Line.B) * (.5f / c.Spans.Count));
            // Themes with a base and a capital of their own dress their columns themselves.
            bool dressed = lead.Theme.KitRules.Any(r => r.TargetClass == DecorTargetClass.Pillar && r.Kind == DecorKitRuleKind.Module) &&
                _pillars.Any(p => mid.X > p.BoundsMin.X && mid.X < p.BoundsMax.X && mid.Y > p.BoundsMin.Y && mid.Y < p.BoundsMax.Y
                    && mid.Z > p.BoundsMin.Z - 4 && mid.Z < p.BoundsMax.Z + 4);
            crate = dressed || clear < 96 || c.Length < 128;
            return true;
        }

        private RoomSolveContext Owner(Chain c) => _rooms[c.Spans.GroupBy(s => s.Line.RoomId)
            .OrderByDescending(g => g.Sum(s => s.Length)).ThenBy(g => g.Key).First().Key];

        // The density dial removes complete circuits, so it can never leave a hole in one.
        private bool Keeps(Chain c, DecorKitRule rule)
        {
            var lead = Owner(c);
            float keep = ComputeMonotonicKeepProbability(lead, rule, 1);
            if (keep >= .999f) return true;
            var first = c.Spans.MinBy(s => s.Line.Id).Line;
            return keep > .001f && DecorDeterministicHash.UnitFloat(lead.Seed, first.Run.Id, $"trim:{first.Edge}:{rule.RuleId}") < keep;
        }

        // ---- Cutting it to length ---------------------------------------------------------------

        /// <summary>A circuit that the dials leave out keeps the lengths somebody pinned, and its other edits still find their place.</summary>
        private bool Edited => _overrides.Exact.Count > 0;

        private List<TrimPart> Fit(Chain chain, DecorKitRule rule, float height, float relief, float offset, string course, bool on)
        {
            var lead = Owner(chain);
            var parts = new List<TrimPart>();
            var ends = new List<(TrimPart? First, TrimPart? Last)>();
            foreach (var span in chain.Spans)
            {
                var line = span.Line;
                var along = line.Along;
                var lift = Vector3.UnitZ * (line.Head ? -height - offset : offset);
                Vector3 a = line.A + along * span.From + lift, b = line.A + along * Math.Min(span.To, line.Length) + lift;
                if (span.To > line.Length - .6f) b = line.B + lift;
                TrimPart? first = null, last = null;
                foreach (var (from, to) in Cut(a, b, line.Normal, relief, height))
                {
                    var part = new TrimPart { Line = line, Ctx = _rooms[line.RoomId], Rule = rule, Owner = lead, A = from, B = to,
                        Height = height, Relief = relief, CutA = Vector3.DistanceSquared(from, a) > .01f, CutB = Vector3.DistanceSquared(to, b) > .01f };
                    part.Slot = Slot(line, course);
                    parts.Add(part);
                    first ??= part;
                    last = part;
                }
                ends.Add((first, last));
            }
            for (int i = 0; i < ends.Count; i++)
            {
                if (i + 1 == ends.Count && !chain.Closed) break;
                var left = ends[i].Last;
                var right = ends[(i + 1) % ends.Count].First;
                if (left == null || right == null || left.CutB || right.CutA || (left == right && ends.Count == 1)) continue;
                left.Next = right;
                right.Prev = left;
            }
            Name(parts, rule);
            // Edits and painted masks still address single lengths.
            foreach (var p in parts)
                if (!EvaluateCandidateDecision(p.Ctx, rule, p.Anchor, (p.A + p.B) * .5f, _masks, _overrides,
                    out p.Override, out p.Profile, out p.Pinned, out p.Swapped, connected: true) || !(on || p.Pinned)) p.Profile = string.Empty;
                else if (!DecorKitGeometry.IsKnownSweepProfile(p.Profile)) p.Profile = rule.ProfileOrModuleId;
            // A sliver that wraps round a corner and stops is worse than an end at the corner itself.
            bool Stub(TrimPart p) => p.Override == null && p.Length < Math.Max(12, relief * 2 + 2) && (p.Prev == null) != (p.Next == null)
                && Vector3.Dot(p.Normal, (p.Prev ?? p.Next)!.Normal) < .9f && !(p.Prev == null ? Buried(p, p.A, -p.Along) : Buried(p, p.B, p.Along));
            bool Remove(TrimPart p)
            {
                if (p.Profile.Length > 0 && !Stub(p) && (p.Override != null || p.Length >= Math.Max(6, relief) || (p.Prev != null && p.Next != null))) return false;
                if (p.Prev is { } l) { l.Next = null; l.CutB = true; }
                if (p.Next is { } r) { r.Prev = null; r.CutA = true; }
                p.Prev = p.Next = null;
                return true;
            }
            while (parts.RemoveAll(p => Remove(p)) > 0) { }
            // What is left between two cuts may be too short to read as a moulding.
            var seen = new HashSet<TrimPart>();
            foreach (var p in parts.ToArray())
            {
                if (!seen.Add(p)) continue;
                var circuit = Circuit(p, out bool closed);
                seen.UnionWith(circuit);
                float length = circuit.Sum(s => s.Length);
                if (length < Math.Max(20, relief * 3) && circuit.All(s => s.Override == null)) { parts.RemoveAll(circuit.Contains); continue; }
                float scale = ResolveUvScale(lead, rule.MaterialRole);
                if (closed) scale = Math.Max(1, MathF.Round(length * scale)) / length;
                float run = 0;
                foreach (var s in circuit)
                {
                    s.Scale = scale;
                    s.Offset = run;
                    run += s.Length;
                }
            }
            foreach (var p in parts)
            {
                p.ReturnA = p.Override == null && p.Prev == null && !Buried(p, p.A, -p.Along);
                p.ReturnB = p.Override == null && p.Next == null && !Buried(p, p.B, p.Along);
                // Too short to turn at both ends without folding over itself.
                if (p.Length < relief * ((p.ReturnA ? 1 : 0) + (p.ReturnB ? 1 : 0)) + 2) p.ReturnA = p.ReturnB = false;
            }
            foreach (var p in parts)
            {
                var key = (p.Ctx.Room.Id, rule.RuleId);
                if (!_parts.TryGetValue(key, out var list)) _parts[key] = list = [];
                list.Add(p);
                if (!p.Line.Head) continue;
                if (!_crowns.TryGetValue(p.Line.Run.Id, out var crown)) _crowns[p.Line.Run.Id] = crown = [];
                crown.Add(p);
            }
            return parts;
        }

        private static List<TrimPart> Circuit(TrimPart p, out bool closed)
        {
            var first = p;
            while (first.Prev is { } prev && prev != p) first = prev;
            closed = first.Prev != null;
            if (closed) first = p;
            var list = new List<TrimPart>();
            for (TrimPart? at = first; at != null && (list.Count == 0 || at != first); at = at.Next) list.Add(at);
            return list;
        }

        private static string Slot(TrimLine l, string course)
        {
            if (course.Length > 0) return course;
            float at = Math.Min(l.A.Z, l.B.Z);
            if (l.Head) return l.Raking ? "ramp" : Math.Abs(at - l.Run.HeadStart.Z) < 1 ? "head" : "ledge";
            if (l.Edge == TrimEdge.Underside) return Math.Abs(at - l.Run.FootStart.Z) < 1 ? "foot" : "soffit";
            return l.Raking ? "rake" : Math.Abs(at - l.Run.FootStart.Z) < 1 ? "foot" : "landing";
        }

        private void Name(List<TrimPart> parts, DecorKitRule rule)
        {
            foreach (var group in parts.GroupBy(p => (p.Line.RoomId, p.Line.Run.Id, p.Line.Patch, p.Slot)))
            {
                var list = group.ToArray();
                for (int i = 0; i < list.Length; i++)
                {
                    var line = list[i].Line;
                    int? index = line.Patch > 0 ? line.Chord : list.Length > 1 ? i : null;
                    while (true)
                    {
                        var anchor = line.Patch > 0
                            ? DecorPieceAnchorId.Create(line.RoomId, "patch", line.Patch, rule.ProfileOrModuleId, rule.Kind,
                                list[i].Slot is "ramp" or "ledge" ? "head" : list[i].Slot, index)
                            : DecorPieceAnchorId.Create(line.RoomId, "wallrun", line.Run.Id, rule.ProfileOrModuleId, rule.Kind, list[i].Slot, index);
                        list[i].Anchor = anchor;
                        if (_ids.Add(anchor.PieceId)) break;
                        index = (index ?? 0) + 1;
                    }
                }
            }
        }

        // The full section has to disappear into the obstacle. Half of it showing beside a thin post needs a return.
        private bool Buried(TrimPart p, Vector3 end, Vector3 outward)
        {
            var q = end + outward * 1.2f;
            foreach (float z in new[] { .15f, .85f })
                if (!_fields.Occupied(q + p.Normal * (p.Relief - .4f) + Vector3.UnitZ * (p.Height * z))) return false;
            return true;
        }

        private IEnumerable<(Vector3 A, Vector3 B)> Cut(Vector3 a, Vector3 b, Vector3 normal, float relief, float height)
        {
            foreach (var (from, to) in ClipPolylineAroundDoorways(a, b, normal, relief, height, _doorways))
            {
                var spans = new List<(float From, float To)> { (0, Vector3.Distance(from, to)) };
                var along = Vector3.Normalize(to - from);
                foreach (var e in _entities)
                {
                    float z = Math.Min(from.Z, to.Z);
                    if (z > e.Origin.Z + 72 || Math.Max(from.Z, to.Z) + height < e.Origin.Z - 24) continue;
                    if (DecorFairnessChecker.PickupSpan(e, from, normal, along, relief) is not { } hole) continue;
                    for (int i = spans.Count - 1; i >= 0; i--)
                    {
                        var s = spans[i];
                        if (hole.To + 1 <= s.From || hole.From - 1 >= s.To) continue;
                        spans.RemoveAt(i);
                        if (s.To > hole.To + 1) spans.Insert(i, (hole.To + 1, s.To));
                        if (s.From < hole.From - 1) spans.Insert(i, (s.From, hole.From - 1));
                    }
                }
                foreach (var s in spans)
                    yield return (from + along * s.From, s.To >= Vector3.Distance(from, to) - .001f ? to : from + along * s.To);
            }
        }
    }

    // An outside corner may always be mitred. Inside one, a length shorter than the section has no room for the cut.
    private static Vector3 MiterOut(TrimPart left, TrimPart right)
    {
        float dot = Vector3.Dot(left.Normal, right.Normal);
        if (dot > .9999f || dot < -.7f) return Vector3.Zero;
        bool outside = Vector3.Dot(right.Normal, left.Along) > 0;
        var m = (left.Normal + right.Normal) / (1 + dot);
        if (!outside && (m - left.Normal).Length() * left.Relief > Math.Min(left.Length, right.Length) * .5f) return Vector3.Zero;
        return m;
    }

    private static void ApplyTrim(RoomSolveContext ctx, DecorKitRule rule, TrimPlan plan, List<InterpretedSurfaceRun> surfaces,
        DecorFieldSampler sampler, IReadOnlyList<DecorPaintedMaskChannel> masks, OverrideIndex overrides,
        List<DecorSolvedPiece> pieces, List<DecorSolvedLight> lights)
    {
        if (rule.Kind != DecorKitRuleKind.Sweep) return;
        var decks = rule.TargetClass == DecorTargetClass.WallHead ? new DeckSupport(sampler, surfaces) : null;
        foreach (var p in plan.For(ctx.Room.Id, rule).OrderBy(p => p.Line.Id))
        {
            static bool Joins(TrimPart? a, TrimPart? b) => a != null && b != null && a.Override == null && b.Override == null
                && a.Profile == b.Profile;
            var prev = Joins(p.Prev, p) ? p.Prev : null;
            var next = Joins(p, p.Next) ? p.Next : null;
            Vector3? Out(TrimPart left, TrimPart right)
            {
                var m = MiterOut(left, right);
                return m == Vector3.Zero ? null : m;
            }
            ResolvePieceMaterial(p.Owner, rule.MaterialRole, out string material, out var grade);
            Vector3? startOut = prev == null ? null : Out(prev, p), endOut = next == null ? null : Out(p, next);
            // A wainscot is painted by its own room. The other mouldings share the finish of the whole circuit.
            var mesh = p.Profile == DecorKitGeometry.WainscotProfile && OrderRule(ctx.Theme) is { } order
                ? DecorKitGeometry.GenerateSweep(DecorKitGeometry.WainscotSection(order.ProfileOrModuleId, p.Height, PaintOf(ctx.District(ctx.DistrictOf(p.Line.Run)))), p.A, p.B, p.Normal,
                    p.Height, material, grade, p.Scale, p.Offset, p.Line.Raking, startOut, endOut, p.ReturnA, p.ReturnB)
                : DecorKitGeometry.GenerateSweep(p.Profile, [p.A, p.B], p.Normal, p.Relief, p.Height, material, grade,
                    uvScale: p.Scale, profileUpHint: Vector3.UnitZ, textureOffset: p.Offset, verticalSection: p.Line.Raking,
                    startOut: startOut, endOut: endOut, returnStart: p.ReturnA, returnEnd: p.ReturnB, skirt: p.Line.Riser);
            if (p.Line.Patch != 0) DecorKitGeometry.RoundSweep(mesh, p.A, p.B, p.Normal, Facing(p, prev), Facing(p, next));
            var piece = FinalizeAndAddPiece(ctx, rule, p.Anchor, p.Profile, p.Override, p.Pinned, p.Swapped, mesh,
                (p.A + p.B) * .5f, p.Normal, pieces, lights, ctx.DistrictOf(p.Line.Run));
            if (piece == null) continue;
            var supports = Supports(p, prev, next);
            piece.RoundSupports = supports;
            if (p.Override != null) continue;
            piece.Trim = new(p.A, p.B, p.Normal, p.Height, p.Relief, p.Profile, p.Line.Head, material, grade, p.Scale, p.Offset,
                prev?.Normal, next?.Normal) { ReturnStart = p.ReturnA, ReturnEnd = p.ReturnB };
            if (decks != null && p.Slot != "frieze")
                AddDeckInlay(ctx, rule, p.Strip with { RoundSupports = supports }, p.A, p.B, prev?.Strip, next?.Strip, p.Offset, p.Scale, decks,
                    material, grade, masks, overrides, pieces, lights);
        }
    }

    // Which way a chord of a round faces where it meets the next one. It takes over the direction of a straight wall there.
    private static Vector3 Facing(TrimPart chord, TrimPart? beside) =>
        beside == null || Vector3.Dot(chord.Normal, beside.Normal) < .8f ? chord.Normal
        : beside.Line.Patch == 0 ? beside.Normal : Vector3.Normalize(chord.Normal + beside.Normal);

    // One missing chord would leave a gap in a bend, so all chords of a round stand or fall together.
    private static string[]? Supports(TrimPart p, TrimPart? prev, TrimPart? next)
    {
        if (p.Line.Patch == 0) return null;
        var ids = new List<string> { p.Anchor.PieceId };
        for (var at = prev; at != null && at != p && ids.Count < 128; at = at.Prev)
        {
            ids.Add(at.Anchor.PieceId);
            if (at.Line.Patch != p.Line.Patch) break;
        }
        for (var at = next; at != null && at != p && ids.Count < 128; at = at.Next)
        {
            ids.Add(at.Anchor.PieceId);
            if (at.Line.Patch != p.Line.Patch) break;
        }
        return [.. ids];
    }
}
