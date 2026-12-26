namespace FacadeLab;

// A crown and a plinth have separate continuations. Endpoint positions come
// from the compiled skin. Equal plane keys alone cannot establish adjacency.
sealed class JoinPlan
{
    public sealed class End(Elevation run, bool last, Vector3 xy, float depth)
    {
        public readonly Elevation Run = run;
        public readonly bool Last = last;
        public readonly Vector3 XY = xy;
        public readonly float Depth = depth;
        public Station At => Last ? Run.Nodes[^1] : Run.Nodes[0];
        public float Reserve => Math.Abs(At.X - (Last ? Run.Nodes[^2] : Run.Nodes[1]).X);
        public Joint? Lower, Upper;
        public bool Active => Run.Length >= 12 && Run.Nodes.Max(a => a.Height) >= 32;
        public bool Supports(bool top) => Active && At.Height >= (top ? 32 : 16);
    }

    // Each point on this line is exactly d units behind BOTH host planes.
    public sealed record Joint(End From, End To, bool Top, Vector3 Bisector, float Limit)
    {
        public float Dot => Vector3.Dot(From.Run.Wall.N, To.Run.Wall.N);
        public Vector3 Offset(float depth) => From.XY - Bisector * Math.Min(depth, Limit);
    }

    public sealed record Span(Elevation Original, Elevation Run, End Start, End Finish, float Depth)
    {
        public bool Fitted => Original != Run;
    }

    public readonly List<Span> Spans = [];
    public readonly List<Joint> Joints = [];
    public int Ambiguous, Unsupported;
    public readonly Dictionary<(Wall Plane, float X), Vector3> Anchors;

    public JoinPlan(IEnumerable<Elevation> runs, List<FlightFit> flights,
        Dictionary<(Wall Plane, float X), Vector3> anchors, TraceService? world)
    {
        Anchors = anchors;
        var support = world == null ? null : new Reveals(world, false);
        foreach (var original in runs)
        {
            var fits = flights.Select(f => StairGuide.Follow(original, f)).OfType<Elevation>().ToArray();
            var run = fits.Length == 1 ? fits[0] : original;
            // Probe the whole original wall. The newly exposed band can
            // approach a wedge of zero height where the stair meets a slab.
            float depth = run.Length >= 48 && run.Nodes.Max(p => p.Height) >= 56 ?
                support?.Backing(original, 8) ?? 8 : 0;
            End Port(bool last)
            {
                float x = last ? run.Nodes[^1].X : run.Nodes[0].X;
                Vector3 xy = anchors.GetValueOrDefault((run.Wall, x), run.Wall.Point(x, 0));
                return new(run, last, xy, depth);
            }
            Spans.Add(new(original, run, Port(false), Port(true), depth));
        }

        var ends = Spans.SelectMany(s => new[] { s.Start, s.Finish }).Where(e => e.Active);
        foreach (var group in ends.GroupBy(e => e.XY))
        foreach (bool top in new[] { false, true })
        foreach (var level in group.Where(e => e.Supports(top)).GroupBy(e => top ? e.At.Head : e.At.Foot))
        {
            // Reject forks, even when the closest angle looks attractive.
            var pair = level.OrderByDescending(e => e.Last).ToArray();
            if (pair.Length < 2) continue;
            if (pair.Length != 2 || !pair[0].Last || pair[1].Last) { Ambiguous++; continue; }
            End a = pair[0], b = pair[1];
            Vector3 n = a.Run.Wall.N, m = b.Run.Wall.N;
            float dot = Vector3.Dot(n,m);
            if (dot < -.42f) { Unsupported++; continue; }
            var axis = (n + m) / (1 + dot);
            // Limit the mitre before either adjacent segment can turn back.
            float tangent = Math.Abs(Vector3.Dot(axis, a.Run.Wall.U));
            float reach = Math.Min(4, Math.Min(a.Reserve,b.Reserve)) * .45f;
            float limit = Math.Min(Math.Min(a.Depth,b.Depth), reach / Math.Max(.001f,tangent));
            if (Vector3.Cross(n,m).Z > .001f) limit = 0; // preserve exterior silhouette
            if (world != null && limit > 0)
            {
                for (int i = 1; i <= 3; i++)
                {
                    var p = a.XY - axis * (limit + .25f) + Vector3.UnitZ * (level.Key + (top ? -4 : 4) * i);
                    if ((world.PointContents(p) & SuperContents.Solid) == 0) { limit = 0; break; }
                }
            }
            var joint = new Joint(a,b,top,axis,limit);
            if (top) a.Upper = b.Upper = joint;
            else a.Lower = b.Lower = joint;
            Joints.Add(joint);
        }
    }

    public static void Test()
    {
        var left = new Elevation(new(65536,0,0), [new(-128,0,160), new(0,0,160)]);
        Elevation Next(Wall w, float foot, float head) => new(w, [new(0,foot,head),new(128,foot,head)]);
        JoinPlan Try(params Elevation[] rest) => new([left, ..rest], [], [], null);
        var turn = Next(new(0,65536,0),0,160);
        foreach (var wall in new[] { turn.Wall, new Wall(0,-65536,0), new Wall(46341,-46341,0) })
        {
            var p = Try(Next(wall,0,160));
            Checks.Require(p.Joints.Count == 2, "missing mitre");
            foreach (var j in p.Joints)
            {
                if (wall == turn.Wall)
                    Checks.Require(j.Offset(1) == Vector3.Zero, "recess on exterior silhouette");
                else
                    foreach (var normal in new[] { wall.N, left.Wall.N })
                        Checks.Require(Math.Abs(Vector3.Dot(j.Offset(1),normal) + 1) < .0001f, "mitre depth");
                Checks.Require(j.Offset(0) == Vector3.Zero, "open corner");
            }
            foreach (string style in new[] { "tide", "basalt", "porcelain" })
            {
                var casing = new Casing(p, style);
                casing.Build();
                Checks.Require(casing.Edges == 28 && casing.Caps == 4, "return or paired edge count");
            }
        }
        Checks.Require(!Try(Next(turn.Wall,0,80)).Joints.Single().Top, "lost plinth at soffit");
        Checks.Require(Try(Next(turn.Wall,32,160)).Joints.Single().Top, "lost crown above step");
        Checks.Require(Try(turn,turn).Joints.Count == 0 && Try(Next(new(-65536,0,0),0,160)).Joints.Count == 0 &&
            Try(Next(new(0,65536,1),0,160)).Joints.Count == 0, "bridged gap, fork or reverse");
        // Two halves of one stair wall. Changing the soffit may disconnect
        // the crown but must leave the toe and the other elevation unchanged.
        var flight = new FlightFit(Vector3.UnitY, -128, 128, 0, 128, 0, 120);
        JoinPlan Climb(float h) => new([left, Next(left.Wall,0,h)], [flight], [], null);
        var high = Climb(160);
        var low = Climb(128);
        Checks.Require(high.Joints.Count == 2 && low.Joints.Count == 1 &&
            low.Spans[0].Run.Nodes.SequenceEqual(high.Spans[0].Run.Nodes) &&
            low.Joints[0].From.At.Foot == 64 && !low.Joints[0].Top, "stair edit affected adjacent band");
        new Casing(low,"tide").Build();
        Checks.Require(!Climb(127).Spans[1].Fitted && StairGuide.Follow(left,flight with { Left = 20 }) == null,
            "crossed low soffit or missing side");
        var conflict = new JoinPlan([left], [flight,flight with { Top = 120 }], [], null);
        Checks.Require(!conflict.Spans[0].Fitted, "ambiguous stair fit");
    }
}
