namespace FacadeLab;

// Some stringers mask an unbroken vertical wall. Infer the walking line only
// from a run of adjacent, equally spaced treads. The wall stays closed below it.
sealed record FlightFit(Vector3 Up, float Start, float End, float Base, float Top, float Left, float Right)
{
    public static List<FlightFit> Read(DecorMapInventory inventory, HashSet<int> risers)
    {
        var floors = inventory.Faces.Where(f => f.Model == 0 && f.Role == "Floor" &&
            f.Geometry == BspFaceType.Flat && f.Max.Z - f.Min.Z < .001f).ToArray();
        var marks = Paving.Flights(floors);
        // A solid staircase can be a stack of boxes with each front running
        // from the bottom of the flight to its tread. Reserve those tall
        // fronts before the wall union. Short risers already use the toe tint.
        var fronts = inventory.Faces.Where(f => f.Model == 0 && f.Role == "Wall" &&
            f.Max.Z - f.Min.Z >= 24).ToLookup(f => f.Max.Z);
        foreach (var floor in floors)
        {
            if (!marks.TryGetValue(floor.Index, out var up)) continue;
            foreach (var face in fronts[floor.Max.Z])
                if (IsFront(up, floor.Min, floor.Max, face.Min, face.Max)) risers.Add(face.Index);
        }
        var flights = new List<FlightFit>();
        foreach (var group in floors.Where(f => marks.ContainsKey(f.Index)).GroupBy(f =>
        {
            var u = marks[f.Index];
            var n = Vector3.Cross(u, Vector3.UnitZ);
            var a = Vector3.Dot(f.Min,n);
            var b = Vector3.Dot(f.Max,n);
            return (u, l: Math.Min(a,b), r: Math.Max(a,b));
        }))
        {
            var (u,l,r) = group.Key;
            var points = group.Select(f => new Vector2(Vector3.Dot(u, (f.Min + f.Max) * .5f), f.Min.Z))
                .OrderBy(p => p.X).ToList();
            for (int j = 0; j + 2 < points.Count; j++)
            {
                var d = points[j+1] - points[j];
                if (d.X is < 8 or > 40 || d.Y is < 4 or > 20) continue;
                int k = j + 1;
                while (k+1 < points.Count && Vector2.DistanceSquared(points[k+1]-points[k], d) < .01f) k++;
                if (k - j < 2) continue;
                // Follow nosings, one half pitch downhill from the centres.
                var shift = new Vector2(d.X * .5f, 0);
                var first = points[j] - d - shift;
                var last = points[k] - shift;
                flights.Add(new(u,first.X,last.X,first.Y,last.Y,l,r));
                j = k;
            }
        }
        return flights;
    }

    public static bool IsFront(Vector3 up, Vector3 lo, Vector3 hi, Vector3 a, Vector3 b)
    {
        var across = Vector3.Abs(Vector3.Cross(up, Vector3.UnitZ));
        float edge = Math.Min(Vector3.Dot(up,lo), Vector3.Dot(up,hi));
        return Math.Abs(hi.Z - b.Z) < .01f &&
            Math.Abs(Vector3.Dot(a,up) - edge) < .01f && Math.Abs(Vector3.Dot(b,up) - edge) < .01f &&
            Vector3.Dot(a - lo,across) >= -.01f && Vector3.Dot(b - hi,across) <= .01f;
    }

    public Elevation? Fit(Elevation e)
    {
        if (e.Nodes.Count != 2 || e.Nodes[0].Foot != e.Nodes[1].Foot || e.Length < 72) return null;
        float dir = Vector3.Dot(e.Wall.U, Up);
        if (Math.Abs(dir) < .99999f) return null;
        var offset = dir > 0 ? Left : -Right;
        if (offset - e.Wall.D / 16f is < -.01f or > 18) return null;
        var a = e.Nodes[0];
        var b = e.Nodes[1];
        float lo = Math.Min(a.X * dir, b.X * dir), hi = Math.Max(a.X * dir, b.X * dir);
        if (Math.Min(hi, End) - Math.Max(lo, Start) < 48 || Math.Abs(a.Foot - Base) > 1 ||
            hi > End + 32 || lo < Start - 32) return null;
        var stations = new SortedSet<float> { a.X, b.X };
        foreach (float x in new[] { Start * dir, End * dir })
            if (x > a.X && x < b.X) stations.Add(x);
        var path = new List<Station>();
        foreach (float x in stations)
        {
            float t = Math.Clamp((x * dir - Start) / (End - Start), 0, 1);
            var s = a.To(b,x) with { Foot = Math.Max(a.Foot, Base + (Top - Base) * t) };
            if (s.Height < 68) return null;
            path.Add(s);
        }
        return new(e.Wall, path);
    }
}
