namespace FacadeLab;

// Local facade coordinates: right, up, relief. Shared spring line, stepped end
// piers, glazed blind arches and a continuous brass tide mark across the wall.
sealed class Observatory(SpanSite site, bool accent = true, bool dense = false)
{
    static readonly Vector4 Limestone = new(.93f, .80f, .59f, 1);
    static readonly Vector4 Bronze = new(.69f, .39f, .18f, 1);
    static readonly Vector4 Gold = new(1, .74f, .34f, 1);
    static readonly Vector4 Glaze = new(.095f, .31f, .36f, 1);
    static readonly Vector4 Inlay = new(.40f, .88f, .82f, 1);
    static readonly Vector4 Shale = new(.135f, .19f, .23f, 1);
    static readonly Vector4 Stone = new(.59f, .62f, .58f, 1);
    static readonly Vector4 Patina = new(.36f, .49f, .49f, 1);
    readonly DecorMeshData mesh = new() { MaterialName = "lab/observatory" };
    readonly float w = site.Width - 8, h = site.Height - 8;
    readonly Vector3 origin = site.Wall.Point(site.Left + 4, site.Bottom + 4);
    readonly Vector3 u = site.Wall.U, n = site.Wall.N;

    void Face(Vector3 a, Vector3 b, Vector3 c, Vector3? d, Vector4 color)
    {
        Vector3 ToWorld(Vector3 v) => u * v.X + Vector3.UnitZ * v.Y + n * v.Z;
        var normal = ToWorld(Vector3.Normalize(Vector3.Cross(b - a, c - a)));
        int start = mesh.VertexCount;
        void Vertex(Vector3 v)
        {
            mesh.Vertices.Add(origin + ToWorld(v));
            mesh.Uvs.Add(new(v.X / 64, v.Y / 64));
            mesh.Normals.Add(normal);
            mesh.Colors.Add(color);
        }
        Vertex(a);
        Vertex(b);
        Vertex(c);
        mesh.Indices.Add(start);
        mesh.Indices.Add(start + 2);
        mesh.Indices.Add(start + 1);
        if (d.HasValue)
        {
            Vertex(d.Value);
            mesh.Indices.Add(start);
            mesh.Indices.Add(start + 3);
            mesh.Indices.Add(start + 2);
        }
    }

    // A rectangular course with four bevels. Its back is buried in the previous layer.
    void Course(float x, float y, float width, float height, float back, float front, float bevel, Vector4 col)
    {
        float r = x + width, t = y + height;
        Vector3 a = new(x, y, back), b = new(r, y, back), c = new(r, t, back), d = new(x, t, back);
        Vector3 e = new(x + bevel, y + bevel, front), f = new(r - bevel, y + bevel, front);
        Vector3 g = new(r - bevel, t - bevel, front), i = new(x + bevel, t - bevel, front);
        Face(e, f, g, i, col);
        Face(a, b, f, e, col);
        Face(b, c, g, f, col);
        Face(c, d, i, g, col);
        Face(d, a, e, i, col);
    }

    void Line(Vector2 a, Vector2 b, float radius, float depth, Vector4 color)
    {
        var t = Vector2.Normalize(b - a);
        var off = new Vector2(-t.Y, t.X) * radius;
        Face(new(a - off, depth), new(b - off, depth), new(b + off, depth), new(a + off, depth), color);
    }

    static Vector2 Polar(int i, int steps) => new(MathF.Cos(i * MathF.PI / steps), MathF.Sin(i * MathF.PI / steps));

    void Bay(float left, float width, char type)
    {
        float x = left + width * .5f, r = width * .5f - 6;
        float rise = Math.Min(r * .94f, (h - 22) * .50f), spring = h - 12 - rise;
        Vector2 center = new(x, spring);
        bool glazed = dense || (accent && type is 'D' or 'A');
        var field = glazed ? Glaze : type == 'R' ? Stone : Patina;
        var metal = glazed ? Gold : Limestone;
        Face(new(x - r, 10, 1.1f), new(x + r, 10, 1.1f), new(x + r, spring, 1.1f),
            new(x - r, spring, 1.1f), field);
        int steps = type == 'A' ? 14 : 10;
        for (int i = 0; i < steps; i++)
        {
            var a = Polar(i, steps);
            var b = Polar(i + 1, steps);
            Vector2 outer = new(r, rise), inner = outer - new Vector2(3);
            Face(new(center, 1.1f), new(center + a * outer, 1.1f), new(center + b * outer, 1.1f), null, field);
            Face(new(center + a * outer, 1.2f), new(center + b * outer, 1.2f),
                new(center + b * inner, 3.5f), new(center + a * inner, 3.5f), Limestone);
            if (type == 'F' || type == 'A')
                Line(center, center + a * (inner - Vector2.One), .65f, 1.6f, metal);
        }
        if (type is 'D' or 'A' || dense && type == 'F')
        {
            float radius = Math.Min(spring - 11, Math.Min(r - 5, rise - 5)) * (type == 'F' ? .39f : .78f);
            for (int i = 0; i < 16; i++)
            {
                var a = Polar(i, 8);
                var b = Polar(i + 1, 8);
                Face(new(center, 2.1f), new(center + a * radius, 2.1f), new(center + b * radius, 2.1f), null, glazed ? Shale : Patina);
                Face(new(center + a * radius, 2.2f), new(center + b * radius, 2.2f),
                    new(center + b * (radius - 1.7f), 3.6f), new(center + a * (radius - 1.7f), 3.6f), metal);
                var p = center + a * radius * (i % 4 == 0 ? .83f : i % 2 == 0 ? .55f : .21f);
                var q = center + b * radius * (i % 4 == 3 ? .83f : i % 2 == 1 ? .55f : .21f);
                Face(new(center, 3.7f), new(p, 3.7f), new(q, 3.7f), null, i % 2 == 0 ? Inlay : Limestone);
            }
        }
        if (type == 'R')
        {
            for (int i = -1; i <= 1; i++)
                Course(x + i * r * .41f - 1.7f, 11, 3.4f, spring - 12 + rise * (i == 0 ? .77f : .51f),
                    1.1f, 3, .9f, dense ? i == 0 ? Gold : Inlay : Limestone);
        }
        else if (glazed)
        {
            float y = 10 + (spring - 10) * .25f;
            float dy = (spring - 10) * .09f;
            for (int j = 0; j < 2; j++)
            for (int i = -2; i < 2; i++)
            {
                Vector2 Wave(int k) => new(x + k * r * .42f, y + dy * (2 * j + Math.Abs(k % 2)));
                Line(Wave(i), Wave(i + 1), .62f, 1.85f, Inlay);
            }
        }
        else if (type == 'F')
        {
            Course(x - r, spring - 1.5f, 2 * r, 3, 1.1f, 3, .65f, metal);
            for (int i = -1; i <= 1; i++)
                Course(x + (i - .45f) * r * .55f, 11, r * .495f, spring - 13, 1.1f, 2.4f, 1, Stone);
        }
        Course(x - 3, h - 16, 6, 10, 1, 4.5f, 1.1f, metal);
    }

    void Pier(float x, bool end)
    {
        float radius = end ? 4 : 3;
        Course(x - radius, 6, 2 * radius, h - 12, .8f, 4.5f, 1.3f, Limestone);
        Course(x - radius, 7, 2 * radius, 6, 3, 5.5f, .85f, Bronze);
        Course(x - radius, h - 14, 2 * radius, 6, 3, 5.5f, .85f, Gold);
    }

    public DecorSolvedPiece Build(string word)
    {
        Course(0, 0, w, h, 0, 1, 1, dense ? Shale : Stone);
        Course(0, 0, w, 9, 1, 4, 1.4f, Bronze);
        Course(0, h - 9, w, 9, 1, 5, 1.5f, Limestone);
        Course(1, 6, w - 2, 3, 3, 6, .7f, dense || accent ? Gold : Limestone);
        Course(1, h - 7, w - 2, 3, 4, 6, .7f, Bronze);
        float pitch = (w - 8) / word.Length;
        Pier(4, true);
        for (int i = 0; i < word.Length;)
        {
            int bays = word[i] == 'A' ? 2 : 1;
            Bay(4 + i * pitch, bays * pitch, word[i]);
            i += bays;
            Pier(4 + i * pitch, i == word.Length);
        }
        mesh.RecalculateBounds();
        return new DecorSolvedPiece
        {
            AnchorKey = site.Key, PieceId = site.Key + "/" + word, RoomId = site.Room,
            LayerKind = DecorKitRuleKind.Module, TargetClass = DecorTargetClass.Panel,
            ProfileOrModuleId = "observatory", AnchorPos = site.Center, AnchorNormal = n,
            Mesh = mesh, BoundsMin = mesh.BoundsMin, BoundsMax = mesh.BoundsMax
        };
    }
}
