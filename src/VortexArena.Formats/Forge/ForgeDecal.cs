using System.Numerics;

namespace VortexArena.Formats.Forge;

/// <summary>Where an outfit takes a painted emblem, in the rig's bind pose.</summary>
/// <param name="Place">Chest, Shoulders or Arms.</param>
/// <param name="Side">_L, _R or nothing.</param>
/// <param name="At">The middle, on the plate.</param>
/// <param name="Out">The way the plate faces there, of length one.</param>
/// <param name="Up">The upper edge of the emblem, at right angles to that.</param>
/// <param name="Size">Half its width.</param>
public sealed record ForgeSpot(string Place, string Side, float[] At, float[] Out, float[] Up, float Size);

/// <summary>The emblem and the face paint of a design: how much of each texel they cover, and their colours.</summary>
public sealed class ForgeStencil
{
    public byte[]? Emblem { get; init; }
    public byte[]? Face { get; init; }
    public Vector3 Color { get; init; }
    public Vector3 FaceColor { get; init; }
    public float FaceGlow { get; init; }

    /// <summary>The emblem takes the player's shirt colour.</summary>
    public bool Team { get; init; }

    /// <summary>The paint of the emblem on one material: print on cloth, spray paint on plates. Null: none sticks
    /// to it.</summary>
    public ForgeInk? On(in ForgeInk ground) =>
        ground.Paint
            ? ground with
            {
                Color = Color,
                Rough = ground.Cloth ? ground.Rough : Math.Max(ground.Rough, .42f),
                Team = (byte)(Team ? 1 : 0),
            }
            : null;
}

/// <summary>
/// Emblems and face paint: flat shapes drawn from outlines, thrown onto the plates or the face like a stencil.
/// The result says how much of each texel is covered; <see cref="ForgeLook.Paint"/> lays the paint there, so an
/// emblem chips, scratches and gets dirty with the plate under it.
/// </summary>
public static class ForgeDecal
{
    /// <summary>Emblems by name. The outlines fill a square from -1 to 1, up is up.</summary>
    public static readonly string[] Emblems =
    [
        "On",
        "Rescue",
        "Warden",
        "Pulsar",
        "Arrow",
        "Crown",
        "Twin bars",
        "Chevrons",
        "Vanguard",
        "Star",
        "Wings",
        "Bolt",
        "Hazard",
        "Number",
    ];
    public static readonly string[] Places = ["Shoulders", "Arms", "Chest and shoulders", "All plates"];
    public static readonly string[] FacePaints = ["War paint", "Circuit", "Stripe", "Bandit", "Fangs"];

    /// <summary>What a design paints over the plates and the face, or null for nothing.</summary>
    /// <param name="inks">By slot, then material: an emblem without a colour of its own stands out from the coat.</param>
    public static ForgeStencil? Of(ForgeSheet outfit, IReadOnlyDictionary<string, ForgeKitInfo> kits, ForgeInk[][] inks, ForgeDesign d, bool female, int size)
    {
        byte[]? emblem = Emblem(outfit, [.. outfit.Ids.Select(id => kits.GetValueOrDefault(id))], d, female, size),
            face = outfit.Kits[0] != null && kits.GetValueOrDefault(outfit.Ids[0])?.Class == ForgeCatalog.Head ? Face(outfit, d, female, size) : null;
        if (emblem == null && face == null)
            return null;
        string paint = d.Pick("Markings");
        return new()
        {
            Emblem = emblem,
            Face = face,
            Color = d.Colors.TryGetValue("Badge", out var own) ? ForgeLook.Linear(own) : inks[Array.IndexOf(ForgeKit.Slots, "Chest")][0].Color.Y > .3f ? new(.02f, .021f, .024f) : new(.72f, .72f, .69f),
            Team = d.Team.Contains("Badge"),
            FaceColor = ForgeLook.Linear(d.Colors.GetValueOrDefault("Markings") ?? (paint == "Circuit" ? "38b8e8" : "24262a")),
            FaceGlow = paint == "Circuit" ? .5f : 0,
        };
    }

    /// <summary>How much of each texel the chosen emblem covers (0 to 255), or null without one.</summary>
    public static byte[]? Emblem(ForgeSheet outfit, ForgeKitInfo?[] kits, ForgeDesign d, bool female, int size)
    {
        string name = d.Pick("Badge");
        if (d.Human || !Emblems.Contains(name))
            return null;
        string place = d.Pick("Badge place");
        // Both sides share their texels, so a number would read backwards on one of them.
        bool chest = name == "Number" || place is not ("Shoulders" or "Arms"),
            shoulders = name != "Number" && place is "Shoulders" or "Chest and shoulders" or "All plates",
            arms = name != "Number" && place is "Arms" or "All plates";
        var shape = Shape(name, d.Shape.GetValueOrDefault("Number"));
        byte[]? cover = null;
        for (int slot = 0; slot < outfit.Kits.Length; slot++)
        {
            if (outfit.Kits[slot] is not { } kit || kits[slot]?.Emblems?.GetValueOrDefault(female ? "female" : "male") is not { } spots)
                continue;
            foreach (var spot in spots)
            {
                if (ForgeKit.Slots[slot] != spot.Place || !(spot.Place == "Chest" ? chest : spot.Place == "Shoulders" ? shoulders : arms))
                    continue;
                cover ??= new byte[size * size];
                var middle = new Vector3(spot.At[0], spot.At[1], spot.At[2]);
                foreach (var piece in kit.Pieces)
                    if (piece.Slot == slot && piece.Name.EndsWith(spot.Side))
                        Throw(piece.Part, cover, size, middle, new(spot.Out[0], spot.Out[1], spot.Out[2]), new(spot.Up[0], spot.Up[1], spot.Up[2]), spot.Size, spot.Side == "_R", shape);
            }
        }
        return cover;
    }

    /// <summary>The same for paint on a bare face.</summary>
    public static byte[]? Face(ForgeSheet outfit, ForgeDesign d, bool female, int size)
    {
        string name = d.Pick("Markings");
        if (d.Human || !FacePaints.Contains(name) || outfit.Kits[0] is not { } kit)
            return null;
        var cover = new byte[size * size];
        // One unit is the distance from the middle of the face to an eye.
        float eye = female ? 1.35f : 1.32f,
            z = female ? 34.48f : 34.36f;
        var shape = Shape(name, 0);
        foreach (var piece in kit.Pieces)
            if (piece.Slot == 0)
                Throw(piece.Part, cover, size, new(0, -4.1f, z), -Vector3.UnitY, Vector3.UnitZ, eye, false, shape, 4);
        return cover;
    }

    // Draws the shape, seen along `away`, into the texels of the triangles that face that way.
    private static void Throw(
        ForgePart part,
        byte[] cover,
        int size,
        Vector3 middle,
        Vector3 away,
        Vector3 up,
        float half,
        bool mirror,
        Func<Vector2, float> shape,
        float room = 1.15f
    )
    {
        var right = Vector3.Cross(up, away) * (mirror ? -1 : 1);
        for (int f = 0; f < part.Faces.Length; f += 3)
        {
            int i = part.Faces[f],
                j = part.Faces[f + 1],
                k = part.Faces[f + 2];
            Vector3 p = part.Points[i] - middle,
                q = part.Points[j] - middle,
                r = part.Points[k] - middle;
            float high = Math.Max(Vector3.Dot(p, away), Math.Max(Vector3.Dot(q, away), Vector3.Dot(r, away)));
            if (high < -half * 1.6f || high > half * 1.2f)
                continue;
            Vector2 Seen(Vector3 v) => new Vector2(Vector3.Dot(v, right), Vector3.Dot(v, up)) / half;
            Vector2 a = Seen(p),
                b = Seen(q),
                c = Seen(r);
            var least = Vector2.Min(a, Vector2.Min(b, c));
            var most = Vector2.Max(a, Vector2.Max(b, c));
            if (least.X > room || least.Y > room || most.X < -room || most.Y < -room)
                continue;
            if (Vector3.Dot(Normal(part, i) + Normal(part, j) + Normal(part, k), away) < 1.0f)
                continue;
            Vector2 s = part.Uv[i] * size - new Vector2(.5f),
                t = part.Uv[j] * size - new Vector2(.5f),
                u = part.Uv[k] * size - new Vector2(.5f);
            float area = (t.X - s.X) * (u.Y - s.Y) - (t.Y - s.Y) * (u.X - s.X);
            if (Math.Abs(area) < 1e-9f)
                continue;
            // How far the shape's plane moves from one texel to the next.
            float seen = Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)),
                texel = Math.Max(MathF.Sqrt(seen / Math.Abs(area)), 1e-5f);
            int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(s.X, Math.Min(t.X, u.X)))),
                x1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(s.X, Math.Max(t.X, u.X)))),
                y0 = Math.Max(0, (int)MathF.Floor(Math.Min(s.Y, Math.Min(t.Y, u.Y)))),
                y1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(s.Y, Math.Max(t.Y, u.Y))));
            // Along the rims of an island the picture goes on for a texel or two, or a hairline would show there.
            float spare = 2.5f * MathF.Sqrt(Math.Max(Vector2.DistanceSquared(s, t), Math.Max(Vector2.DistanceSquared(t, u), Vector2.DistanceSquared(u, s)))) / Math.Abs(area);
            spare = Math.Min(spare, .5f);
            for (int y = Math.Max(0, y0 - 2); y <= Math.Min(size - 1, y1 + 2); y++)
            for (int x = Math.Max(0, x0 - 2); x <= Math.Min(size - 1, x1 + 2); x++)
            {
                float v = ((x - s.X) * (u.Y - s.Y) - (y - s.Y) * (u.X - s.X)) / area,
                    w = ((t.X - s.X) * (y - s.Y) - (t.Y - s.Y) * (x - s.X)) / area,
                    m = 1 - v - w;
                if (m < -spare || v < -spare || w < -spare)
                    continue;
                float full = Math.Clamp(.5f - shape(a * m + b * v + c * w) / texel, 0, 1);
                if (full <= 0)
                    continue;
                ref byte to = ref cover[y * size + x];
                to = Math.Max(to, (byte)(full * 255));
            }
        }
    }

    private static Vector3 Normal(ForgePart part, int i) =>
        part.Normals is { Length: > 0 } own ? own[i] : Vector3.Zero;

    // ---- outlines ----------------------------------------------------------------------------------------------

    // Distance to a shape: negative inside.
    private static Func<Vector2, float> Shape(string name, int number)
    {
        Vector2[][] all = name switch
        {
            // A delta with its own shadow cut out of it.
            "On" => [P(0, .95f, .95f, -.75f, 0, -.35f, -.95f, -.75f)],
            "Rescue" => [P(-.3f, .95f, .3f, .95f, .3f, .3f, .95f, .3f, .95f, -.3f, .3f, -.3f, .3f, -.95f, -.3f, -.95f, -.3f, -.3f, -.95f, -.3f, -.95f, .3f, -.3f, .3f)],
            "Warden" =>
            [
                // The rim of a shield, half and half, round a blade.
                P(-.06f, .95f, -.82f, .7f, -.82f, -.1f, -.06f, -.98f, -.06f, -.72f, -.62f, -.02f, -.62f, .55f, -.06f, .73f),
                P(.06f, .95f, .82f, .7f, .82f, -.1f, .06f, -.98f, .06f, -.72f, .62f, -.02f, .62f, .55f, .06f, .73f),
                P(0, .58f, .2f, .3f, .2f, -.12f, 0, -.52f, -.2f, -.12f, -.2f, .3f),
            ],
            "Pulsar" => Rays(),
            "Arrow" =>
            [
                P(0, .98f, .85f, .1f, .42f, .1f, 0, .53f, -.42f, .1f, -.85f, .1f),
                P(-.17f, .16f, 0, .34f, .17f, .16f, .17f, -.95f, 0, -.78f, -.17f, -.95f),
            ],
            "Crown" =>
            [
                P(-.95f, .55f, -.45f, .08f, 0, .8f, .45f, .08f, .95f, .55f, .74f, -.42f, -.74f, -.42f),
                P(-.74f, -.54f, .74f, -.54f, .68f, -.8f, -.68f, -.8f),
            ],
            "Twin bars" =>
            [
                P(-.72f, -.85f, -.28f, -.85f, -.02f, .85f, -.46f, .85f),
                P(.02f, -.85f, .46f, -.85f, .72f, .85f, .28f, .85f),
            ],
            "Chevrons" => [V(.62f), V(-.02f)],
            "Vanguard" =>
            [
                P(0, .98f, .30f, .66f, 0, .34f, -.30f, .66f),
                V(.32f, .92f, .30f),
                V(-.24f, .92f, .30f),
            ],
            "Star" => [Star(5, 1, .42f)],
            "Wings" => Wings(),
            "Bolt" => [P(.28f, 1, -.62f, -.12f, -.08f, -.12f, -.3f, -1, .62f, .2f, .08f, .2f)],
            "Hazard" => Enumerable.Range(0, 4).Select(i => P(-1 + i * .52f, -.36f, -.74f + i * .52f, -.36f, -.38f + i * .52f, .36f, -.64f + i * .52f, .36f)).ToArray(),
            "Number" => Digits(Math.Abs(number) % 100),
            // Faces: 1 is the distance to an eye.
            "War paint" => Twice(P(.42f, -.42f, 1.75f, -.28f, 2.35f, .1f, 2.3f, -.22f, 1.7f, -.68f, .5f, -.72f), P(.52f, -.92f, 1.55f, -.86f, 2.15f, -.52f, 2.05f, -.84f, 1.5f, -1.2f, .62f, -1.18f)),
            "Circuit" => Circuit(),
            "Stripe" => [P(.62f, 3.4f, 1.3f, 3.4f, 1.3f, -2.7f, .62f, -2.7f)],
            "Bandit" => [P(-3.2f, .62f, -.5f, .52f, 0, .36f, .5f, .52f, 3.2f, .62f, 3.2f, -.5f, 1.2f, -.62f, .4f, -.5f, 0, -.3f, -.4f, -.5f, -1.2f, -.62f, -3.2f, -.5f)],
            "Fangs" => Twice(P(.7f, -.55f, 1.32f, -.55f, 1.06f, -2.6f), P(1.5f, -.5f, 1.95f, -.42f, 1.72f, -1.75f)),
            _ => [],
        };
        var holes = name == "Pulsar" ? .2f : 0;
        return p =>
        {
            float near = float.MaxValue;
            foreach (var outline in all)
                near = Math.Min(near, Distance(outline, p));
            return holes > 0 ? Math.Max(near, holes - p.Length()) : near;
        };
    }

    private static Vector2[] P(params float[] xy)
    {
        var points = new Vector2[xy.Length / 2];
        for (int i = 0; i < points.Length; i++)
            points[i] = new(xy[2 * i], xy[2 * i + 1]);
        return points;
    }

    // An angle that points down, its lower tip a little more than its own width under `top`.
    private static Vector2[] V(float top, float wide = .92f, float thick = .40f) =>
        P(-wide, top, 0, top - wide * .78f, wide, top, wide, top - thick, 0, top - thick - wide * .78f, -wide, top - thick);

    private static Vector2[][] Twice(params Vector2[][] left) =>
        [.. left, .. left.Select(o => o.Select(p => new Vector2(-p.X, p.Y)).ToArray())];

    private static Vector2[] Star(int points, float outer, float inner) =>
        Enumerable
            .Range(0, 2 * points)
            .Select(i =>
            {
                float angle = MathF.PI * i / points,
                    r = i % 2 == 0 ? outer : inner;
                return new Vector2(MathF.Sin(angle), MathF.Cos(angle)) * r;
            })
            .ToArray();

    private static Vector2[][] Rays() =>
        Enumerable
            .Range(0, 8)
            .Select(i =>
            {
                float angle = MathF.PI * i / 4;
                Vector2 way = new(MathF.Sin(angle), MathF.Cos(angle)),
                    side = new(way.Y, -way.X);
                float far = i % 2 == 0 ? 1 : .68f;
                return new[] { way * .1f + side * .15f, way * far, way * .1f - side * .15f };
            })
            .ToArray();

    private static Vector2[][] Wings() =>
        [
            P(0, .42f, .17f, .05f, 0, -.62f, -.17f, .05f),
            .. Twice(
                P(.24f, .1f, .5f, .3f, 1.0f, .52f, .92f, .26f, .52f, .08f, .22f, -.08f),
                P(.2f, -.16f, .5f, .0f, .84f, .15f, .76f, -.1f, .48f, -.2f, .16f, -.33f),
                P(.13f, -.41f, .42f, -.27f, .66f, -.19f, .56f, -.42f, .36f, -.47f, .09f, -.57f)
            ),
        ];

    private static Vector2[][] Circuit()
    {
        const float w = .07f;
        Vector2[] Line(float x1, float y1, float x2, float y2)
        {
            Vector2 a = new(x1, y1),
                b = new(x2, y2),
                along = Vector2.Normalize(b - a) * w,
                side = new(-along.Y, along.X);
            return [a - along + side, b + along + side, b + along - side, a - along - side];
        }
        Vector2[] Node(float x, float y) => P(x - .17f, y, x, y + .17f, x + .17f, y, x, y - .17f);
        return
        [
            Line(1.0f, 3.2f, 1.0f, 1.7f), Line(1.0f, 1.7f, 1.75f, 1.05f), Node(1.75f, 1.05f),
            Line(1.35f, 3.0f, 1.35f, 2.05f), Line(1.35f, 2.05f, 2.3f, 1.3f), Line(2.3f, 1.3f, 2.3f, .1f), Node(2.3f, .1f),
            Line(1.0f, -.75f, 1.0f, -1.5f), Line(1.0f, -1.5f, 1.65f, -2.1f), Line(1.65f, -2.1f, 1.65f, -3.2f), Node(1.0f, -.75f),
            Line(1.5f, -.7f, 1.5f, -1.2f), Line(1.5f, -1.2f, 2.15f, -1.75f), Node(1.5f, -.7f), Node(2.15f, -1.75f),
        ];
    }

    // Two stencilled digits of seven strokes with cut corners, a gap where strokes meet.
    private static Vector2[][] Digits(int number)
    {
        int[] lit = [0x77, 0x24, 0x5D, 0x6D, 0x2E, 0x6B, 0x7B, 0x25, 0x7F, 0x6F];
        var all = new List<Vector2[]>();
        for (int digit = 0; digit < 2; digit++)
        {
            int strokes = lit[digit == 0 ? number / 10 : number % 10];
            float middle = digit == 0 ? -.5f : .5f;
            const float w = .40f,
                h = .88f,
                t = .24f,
                gap = .035f,
                cut = .12f;
            void Add(params float[] xy)
            {
                var o = P(xy);
                for (int i = 0; i < o.Length; i++)
                    o[i].X += middle;
                all.Add(o);
            }
            if ((strokes & 1) != 0)
                Add(-w + cut, h, w - cut, h, w - gap, h - cut + gap, w - gap, h - t, -w + gap, h - t, -w + gap, h - cut + gap);
            if ((strokes & 8) != 0)
                Add(-w + t + gap, t / 2, w - t - gap, t / 2, w - t - gap, -t / 2, -w + t + gap, -t / 2);
            if ((strokes & 64) != 0)
                Add(-w + cut, -h, w - cut, -h, w - gap, -h + cut - gap, w - gap, -h + t, -w + gap, -h + t, -w + gap, -h + cut - gap);
            foreach (var (bit, side, end) in new[] { (2, -1, 1), (4, 1, 1), (16, -1, -1), (32, 1, -1) })
                if ((strokes & bit) != 0)
                    Add(side * w, end * gap, side * (w - t), end * gap, side * (w - t), end * (h - t - gap), side * w, end * (h - t - gap));
        }
        return [.. all];
    }

    // To a closed outline, negative inside.
    private static float Distance(Vector2[] o, Vector2 p)
    {
        float near = Vector2.DistanceSquared(p, o[0]);
        bool inside = false;
        for (int i = 0, j = o.Length - 1; i < o.Length; j = i++)
        {
            Vector2 e = o[j] - o[i],
                w = p - o[i],
                b = w - e * Math.Clamp(Vector2.Dot(w, e) / Vector2.Dot(e, e), 0, 1);
            near = Math.Min(near, b.LengthSquared());
            if (o[i].Y > p.Y != o[j].Y > p.Y && p.X < (o[j].X - o[i].X) * (p.Y - o[i].Y) / (o[j].Y - o[i].Y) + o[i].X)
                inside = !inside;
        }
        return (inside ? -1 : 1) * MathF.Sqrt(near);
    }
}
