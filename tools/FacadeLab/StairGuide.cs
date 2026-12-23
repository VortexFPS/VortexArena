namespace FacadeLab;

// Read the nosing where the tread actually reaches a side wall. Left and
// right edges are independent, so a splayed flight needs no fictitious wall.
static class StairGuide
{
    readonly record struct Nose(Vector3 Up, Vector3 Side, float Edge, float Along, float Z);

    public static List<FlightFit> Read(BspData bsp, DecorMapInventory inventory)
    {
        var nosings = new HashSet<Nose>();
        foreach (var face in inventory.Faces)
        {
            if (face.Model != 0 || face.Role != "Floor" || face.Geometry != BspFaceType.Flat) continue;
            var size = face.Max-face.Min;
            if (size.Z > .001f || Math.Min(size.X,size.Y) is < 8 or > 56 || Math.Max(size.X,size.Y) < 48) continue;
            var f = bsp.Faces[face.Index];
            var axis = size.X < size.Y ? Vector3.UnitX : Vector3.UnitY;
            foreach (var up in new[] { axis,-axis })
            foreach (var side in new[] { Vector3.Cross(up,Vector3.UnitZ), Vector3.Cross(Vector3.UnitZ,up) })
            {
                float edge = Math.Max(Vector3.Dot(face.Min,side), Vector3.Dot(face.Max,side));
                float start = float.PositiveInfinity, end = float.NegativeInfinity;
                for (int i=0; i<f.VertexCount; i++)
                {
                    var p = bsp.Vertices[f.FirstVertex+i].Position;
                    if (Math.Abs(Vector3.Dot(p,side)-edge) > .01f) continue;
                    float x = Vector3.Dot(p,up);
                    start = Math.Min(start,x);
                    end = Math.Max(end,x);
                }
                if (end-start >= 6) nosings.Add(new(up,side,edge,start,face.Max.Z));
            }
        }
        var result = new List<FlightFit>();
        foreach (var group in nosings.GroupBy(p => (p.Up,p.Side,p.Edge)))
        {
            var candidates = group.OrderBy(p => p.Along).ThenBy(p => p.Z).ToArray();
            var points = candidates.ToHashSet();
            foreach (var p in candidates)
            foreach (var q in candidates)
            {
                float run = q.Along-p.Along, rise = q.Z-p.Z;
                if (run is < 8 or > 40 || rise is < 4 or > 20 || rise/run > 1) continue;
                Nose Step(int i) => p with { Along=p.Along+i*run, Z=p.Z+i*rise };
                if (points.Contains(Step(-1)) || !points.Contains(Step(2))) continue;
                if (candidates.Any(r => r.Along > p.Along && r.Along < q.Along && r.Z > p.Z && r.Z < q.Z)) continue;
                int n = 2;
                while (points.Contains(Step(n+1))) n++;
                var high = Step(n);
                var low = Step(-1);
                bool right = Vector3.Dot(p.Side,Vector3.Cross(p.Up,Vector3.UnitZ)) > 0;
                // The unused side is intentionally outside any wall fit.
                result.Add(new(p.Up,low.Along,high.Along,low.Z,high.Z,
                    right ? float.PositiveInfinity : -p.Edge, right ? p.Edge : float.NegativeInfinity));
            }
        }
        return result;
    }

    public static Elevation? Follow(Elevation e, FlightFit flight)
    {
        float dir = Vector3.Dot(e.Wall.U, flight.Up);
        if (Math.Abs(dir) < .99999f) return null;
        var offset = dir > 0 ? flight.Left : -flight.Right;
        if (offset - e.Wall.D / 16f is < -.01f or > 18) return null;
        var begin = e.Nodes[0];
        var end = e.Nodes[^1];
        float lo = Math.Min(begin.X*dir, end.X*dir), hi = Math.Max(begin.X*dir, end.X*dir);
        if (Math.Min(hi,flight.End)-Math.Max(lo,flight.Start) < 32 || hi > flight.End+40) return null;
        if (Math.Abs(e.Nodes.Min(p => p.Foot)-flight.Base) > 1) return null;
        var marks = new SortedSet<float>(e.Nodes.Select(p => p.X));
        foreach (float x in new[] { flight.Start*dir,flight.End*dir })
            if (x > begin.X && x < end.X) marks.Add(x);
        var nodes = new List<Station>();
        int i = 1;
        foreach (float x in marks)
        {
            while (x > e.Nodes[i].X) i++;
            var a = e.Nodes[i-1];
            var b = e.Nodes[i];
            var s = x==a.X ? a : x==b.X ? b : a.To(b,x);
            float t = Math.Clamp((x*dir-flight.Start)/(flight.End-flight.Start),0,1);
            float z = flight.Base + (flight.Top-flight.Base)*t;
            if (z > s.Head+.001f) return null;
            nodes.Add(s with { Foot = Math.Clamp(z,s.Foot,s.Head) });
        }
        return new(e.Wall,nodes);
    }
}
