namespace FacadeLab;

// Compilers may discard hidden faces of solid brushes. A collision hit alone
// would let an entire elevation hang in the sky (Runningman, brush 272 face 0).
sealed class VisibleWalls
{
    readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C, Vector3 Normal)
    {
        public bool Contains(Vector3 p, Vector3 n)
        {
            if (Vector3.Dot(n, Normal) < .99999f || Math.Abs(Vector3.Dot(p - A, Normal)) > .125f) return false;
            var ab = B - A;
            var ac = C - A;
            float area = Vector3.Dot(Vector3.Cross(ab, ac), Normal);
            if (Math.Abs(area) < 1e-5f) return false;
            float u = Vector3.Dot(Vector3.Cross(p - A, ac), Normal) / area;
            float v = Vector3.Dot(Vector3.Cross(ab, p - A), Normal) / area;
            return u >= -1e-5f && v >= -1e-5f && u + v <= 1.00001f;
        }
    }

    readonly Dictionary<(int, int, int), List<Triangle>> bins = [];
    static int Bin(float f) => (int)Math.Floor(f / 128);

    public VisibleWalls(BspData bsp, DecorMapInventory inventory)
    {
        foreach (var face in inventory.Faces.Where(f => f.Model == 0 && f.Role == "Wall"))
        {
            var f = bsp.Faces[face.Index];
            BspVertex V(int i) => bsp.Vertices[f.FirstVertex + bsp.Triangles[f.FirstIndex + i]];
            for (int j = 0; j < f.IndexCount; j += 3)
            {
                var a = V(j);
                var b = V(j + 1);
                var c = V(j + 2);
                var normal = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
                if (normal.LengthSquared() < 1e-8f) continue;
                normal = Vector3.Normalize(normal);
                if (Vector3.Dot(normal, a.Normal + b.Normal + c.Normal) < 0) normal = -normal;
                var tri = new Triangle(a.Position, b.Position, c.Position, normal);
                var lo = Vector3.Min(tri.A, Vector3.Min(tri.B, tri.C)) - new Vector3(.15f);
                var hi = Vector3.Max(tri.A, Vector3.Max(tri.B, tri.C)) + new Vector3(.15f);
                for (int x = Bin(lo.X); x <= Bin(hi.X); x++)
                for (int y = Bin(lo.Y); y <= Bin(hi.Y); y++)
                for (int z = Bin(lo.Z); z <= Bin(hi.Z); z++)
                {
                    if (!bins.TryGetValue((x,y,z), out var list)) bins[(x,y,z)] = list = [];
                    list.Add(tri);
                }
            }
        }
    }

    bool Supported(Vector3 p, Vector3 n)
    {
        if (bins.TryGetValue((Bin(p.X), Bin(p.Y), Bin(p.Z)), out var list))
            foreach (var tri in list)
                if (tri.Contains(p, n)) return true;
        return false;
    }

    public bool Covers(Wall wall, Vector3 center)
    {
        for (int x = -1; x <= 1; x++)
        for (int y = -1; y <= 1; y++)
            if (!Supported(center + (wall.U * x + Vector3.UnitZ * y) * 7.9f, wall.N)) return false;
        return true;
    }
}
