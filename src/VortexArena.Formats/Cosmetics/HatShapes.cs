using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Formats.Cosmetics;

/// <summary>
/// The shapes of <see cref="PlayerCosmetics.Hats"/>, cut to a measured head. Lengths are in units of half the head's
/// width, turns are 0 at the face and a quarter at the model's left, heights count from the hat's band.
/// </summary>
public static class HatShapes
{
    private const int Sides = HeadFit.Around;

    // Hats that leave the crown bare or only sit on it. All others must cover the head.
    private static bool Open(string slug) => slug is "halo" or "headphones" or "horns" or "party";

    /// <summary>Whether a hat has to enclose the skull above its band.</summary>
    public static bool Covers(CosmeticItem hat) => !Open(hat.Slug);

    /// <summary>Make a hat for a head. A covering hat that would let the skull show through anywhere is cut larger until
    /// it does not, so no head is too odd to wear one.</summary>
    public static CosmeticMesh Build(CosmeticItem hat, HeadFit head)
    {
        float scale = 1;
        for (int attempt = 0; ; attempt++)
        {
            var cut = new Cut(head, scale);
            Shape(hat.Slug, cut);
            if (!Covers(hat) || attempt == 4)
                return cut.Mesh;
            float tight = Tightness(cut.Mesh, head);
            if (tight <= 1)
                return cut.Mesh;
            scale *= tight + .01f;
        }
    }

    /// <summary>The largest factor by which a point of the head lies further out than the hat over it: at most 1 when
    /// nothing shows through.</summary>
    public static float Tightness(CosmeticMesh hat, HeadFit head)
    {
        var lining = new Forge.ForgeHat.Lining(hat.Points.ToArray(), hat.Faces.ToArray(), head.Center);
        float worst = 0;
        // Points close to each other give the same answer.
        var seen = new HashSet<(int, int, int)>();
        foreach (Vector3 p in head.Surface)
        {
            Vector3 d = p - head.Center;
            if (!seen.Add(((int)MathF.Floor(d.X * 2.5f), (int)MathF.Floor(d.Y * 2.5f), (int)MathF.Floor(d.Z * 2.5f))))
                continue;
            float far = d.Length();
            // Below this the band ends, and the forehead goes on.
            if (d.Z < head.Radius * .3f || far < .5f)
                continue;
            float shell = lining.Outside(d / far);
            if (shell > 0)
                worst = MathF.Max(worst, (far + .04f) / shell);
        }
        return worst;
    }

    private static void Shape(string slug, Cut c)
    {
        switch (slug)
        {
            case "santa": Santa(c); break;
            case "crown": Crown(c); break;
            case "tophat": TopHat(c); break;
            case "wizard": Wizard(c); break;
            case "viking": Viking(c); break;
            case "cowboy": Cowboy(c); break;
            case "beanie": Beanie(c); break;
            case "cap": Cap(c); break;
            case "kabuto": Kabuto(c); break;
            case "halo": Halo(c); break;
            case "tricorn": Tricorn(c); break;
            case "beret": Beret(c); break;
            case "headphones": Headphones(c); break;
            case "jester": Jester(c); break;
            case "cone": Cone(c); break;
            case "chef": Chef(c); break;
            case "party": Party(c); break;
            case "fez": Fez(c); break;
            case "sombrero": Sombrero(c); break;
            case "propeller": Propeller(c); break;
            case "hardhat": HardHat(c); break;
            case "horns": Horns(c); break;
            case "mortarboard": Mortarboard(c); break;
            case "straw": Straw(c); break;
            default: throw new ArgumentException("No such hat: " + slug, nameof(slug));
        }
    }

    // ------------------------------------------------------------------------------------------------ the hats

    private static void Santa(Cut c)
    {
        c.Wall(Swatch.RedFelt, (1.02f, .1f), (1.02f, .45f), (.95f, .8f), (.76f, 1.12f, 0, .08f), (.5f, 1.38f, .06f, .26f),
            (.32f, 1.46f, .16f, .55f), (.22f, 1.3f, .3f, .85f), (.14f, 1.0f, .42f, 1.05f), (.08f, .7f, .5f, 1.14f));
        c.Roll(Swatch.WhiteFur, 1.03f, .06f, .2f, .17f);
        c.Ball(c.At(.52f, 1.17f, .56f), .2f, Swatch.WhiteFur, 12);
    }

    private static void Crown(Cut c)
    {
        const int points = 8;
        float Up(int j) => .62f + .42f * MathF.Pow(MathF.Abs(MathF.Cos(j * MathF.PI * points / Sides)), 1.4f);
        c.Wall(Swatch.Gold, (1.04f, -.06f), (1.04f, .3f));
        var low = c.Row(1.04f, .3f);
        var high = c.Row(j => 1.18f, j => Up(j));
        c.Mesh.Loft([low, high], Swatch.Gold);
        c.Mesh.Loft([c.Row(j => 1.14f, j => Up(j)), c.Row(1.0f, .3f)], Swatch.Gold);
        c.Mesh.Loft([high, c.Row(j => 1.14f, j => Up(j))], Swatch.Gold);
        c.Dome(Swatch.Velvet, 0, .03f);
        c.Roll(Swatch.Gold, 1.05f, -.04f, .06f, .07f);
        c.Roll(Swatch.Gold, 1.05f, .3f, .05f, .05f);
        for (int k = 0; k < points; k++)
        {
            float turn = k * MathF.Tau / points;
            c.Ball(c.On(turn, 1.17f, 1.1f), .1f, Swatch.Silver, 8);
            c.Ball(c.On(turn, 1.07f, .13f), .09f, k % 2 == 0 ? Swatch.DevilRed : Swatch.Emerald, 8);
        }
    }

    private static void TopHat(Cut c)
    {
        Func<int, float> curl = j => .16f * MathF.Pow(MathF.Abs(MathF.Sin(Cut.Turn(j))), 2) - .02f;
        c.Brim(Swatch.BlackSilk, 1.62f, curl, .05f);
        c.Wall(Swatch.RedRibbon, (1.045f, .0f), (1.035f, .34f));
        c.Wall(Swatch.BlackSilk, (1.02f, .0f), (1.0f, .8f), (1.04f, 1.4f), (1.1f, 1.85f));
        c.Lid(Swatch.BlackSilk, 1.1f, 1.85f);
    }

    private static void Wizard(Cut c)
    {
        c.Brim(Swatch.Midnight, 1.85f, j => .1f * MathF.Sin(Cut.Turn(j) * 3) - .06f, .05f);
        c.Wall(Swatch.Midnight, (1.04f, 0), (1.0f, .5f), (.86f, 1f), (.66f, 1.5f), (.48f, 1.95f, 0, .06f), (.33f, 2.35f, .03f, .2f),
            (.2f, 2.65f, .07f, .42f), (.1f, 2.8f, .1f, .68f), (0, 2.82f, .12f, .88f));
        c.Wall(Swatch.Gold, (1.07f, .02f), (1.055f, .3f));
        c.Mesh.Box(c.On(0, 1.1f, .16f), c.Out(0) * .04f * c.R, c.Side(0) * .16f * c.R, Vector3.UnitZ * .16f * c.R, Swatch.Silver);
        foreach (var (turn, k, z, size) in new[]
                 { (.55f, .97f, .72f, .2f), (-.5f, .8f, 1.2f, .22f), (1.9f, .92f, .85f, .2f), (-1.8f, .95f, .75f, .24f), (2.9f, .8f, 1.25f, .2f), (.4f, .56f, 1.75f, .15f) })
            c.Mesh.Star(c.On(turn, k + .05f, z), c.Out(turn) + new Vector3(0, 0, .4f), size * c.R, Swatch.StarYellow);
    }

    private static void Viking(Cut c)
    {
        c.Dome(Swatch.Iron, 0, .05f);
        c.Wall(Swatch.Gold, (1.05f, -.12f), (1.07f, .0f), (1.06f, .22f), (1.0f, .24f));
        c.Meridian(Swatch.Gold, 0, .1f, .07f);
        c.Meridian(Swatch.Gold, MathF.PI / 2, .1f, .07f);
        for (int k = 0; k < 12; k++)
            c.Ball(c.On((k + .5f) * MathF.Tau / 12, 1.08f, .06f), .06f, Swatch.Iron, 6);
        // The guard over the nose.
        c.Mesh.Box(c.On(0, 1.12f, -.22f), c.Out(0) * .04f * c.R, c.Side(0) * .1f * c.R, Vector3.UnitZ * .3f * c.R, Swatch.Gold);
        foreach (float s in new[] { 1f, -1f })
        {
            float turn = s * MathF.PI / 2;
            Vector3 root = c.On(turn, 1.0f, .42f), o = c.Out(turn) * c.R, up = Vector3.UnitZ * c.R, back = Vector3.UnitY * c.R;
            var path = Cut.Curve(root, root + o * .55f + up * .02f, root + o * .95f + up * .35f - back * .05f, root + o * 1.0f + up * 1.05f - back * .2f);
            c.Mesh.Tube(path[..8], t => c.R * float.Lerp(.27f, .13f, t), Swatch.Horn, 10);
            c.Mesh.Tube(path[7..], t => c.R * float.Lerp(.135f, .012f, t), Swatch.HornTip, 10);
            c.Mesh.Tube([root + o * .02f, root + o * .14f], _ => c.R * .33f, Swatch.Gold, 12);
        }
    }

    private static void Cowboy(Cut c)
    {
        c.Brim(Swatch.Leather, 1.95f, j => .62f * MathF.Pow(MathF.Abs(MathF.Sin(Cut.Turn(j))), 3) - .12f, .06f);
        float Pinch(int j) => MathF.Pow(MathF.Abs(MathF.Cos(Cut.Turn(j))), 2);
        c.Mesh.Loft([
            c.Row(1.03f, -.02f), c.Row(1.0f, .4f), c.Row(.97f, .85f), c.Row(j => .92f, j => 1.18f), c.Row(j => .8f, j => 1.38f - .08f * Pinch(j)),
            c.Row(j => .55f, j => 1.42f - .16f * Pinch(j)), c.Row(j => .25f, j => 1.3f - .06f * Pinch(j)), c.Row(j => 0, j => 1.22f),
        ], Swatch.Leather);
        c.Wall(Swatch.DarkLeather, (1.06f, -.02f), (1.045f, .24f));
        c.Mesh.Star(c.On(0, 1.1f, .12f), c.Out(0), .16f * c.R, Swatch.Silver);
    }

    private static void Beanie(Cut c)
    {
        c.Dome(Swatch.Player, 0, .07f);
        c.Wall(Swatch.PlayerDark, (1.02f, -.14f), (1.1f, -.12f), (1.13f, .08f), (1.1f, .3f), (1.02f, .32f));
        c.Ball(c.Crown(.2f), .26f, Swatch.PlayerLight, 12);
    }

    private static void Cap(Cut c)
    {
        c.Dome(Swatch.Player, -.06f, .04f);
        c.Meridian(Swatch.PlayerDark, 0, .02f, .02f);
        c.Meridian(Swatch.PlayerDark, MathF.PI / 3, .02f, .02f);
        c.Meridian(Swatch.PlayerDark, -MathF.PI / 3, .02f, .02f);
        c.Ball(c.Crown(.05f), .09f, Swatch.PlayerDark, 8);
        c.Visor(Swatch.PlayerDark, 1.0f, 1.05f, -.04f, .28f);
    }

    private static void Kabuto(Cut c)
    {
        c.Dome(Swatch.BlackLacquer, 0, .06f);
        for (int k = 0; k < 5; k++)
            c.Meridian(k == 0 ? Swatch.Gold : Swatch.BlackLacquer, k * MathF.PI / 5, .05f, k == 0 ? .06f : .035f);
        c.Ball(c.Crown(.06f), new Vector3(.18f, .18f, .1f), Swatch.Gold, 10);
        c.Wall(Swatch.Gold, (1.06f, -.1f), (1.09f, 0), (1.05f, .12f));
        // The neck guard: plates that hang behind the ears, each a little wider than the one above.
        for (int k = 0; k < 4; k++)
        {
            float z = -.06f - k * .25f, r = 1.1f + k * .13f;
            Swatch s = k % 2 == 0 ? Swatch.RedLacquer : Swatch.BlackLacquer;
            c.Skirt(s, 1.15f, r, z, r + .17f, z - .27f);
            c.Skirt(Swatch.Gold, 1.15f, r + .17f, z - .25f, r + .18f, z - .3f);
        }
        c.Visor(Swatch.BlackLacquer, .42f, 1.0f, .0f, .1f);
        foreach (float s in new[] { 1f, -1f })
        {
            // Turned-back wings at the temples, and the two blades of the crest.
            Vector3 wing = c.On(s * 1.1f, 1.22f, -.08f);
            c.Mesh.Box(wing, c.Out(s * .7f) * .035f * c.R, c.Side(s * .7f) * .2f * c.R, Vector3.UnitZ * .22f * c.R, Swatch.RedLacquer);
            Vector3 root = c.On(s * .1f, 1.12f, .1f), x = Vector3.UnitX * (s * c.R), up = Vector3.UnitZ * c.R, front = -Vector3.UnitY * c.R;
            c.Mesh.Tube(Cut.Curve(root, root + x * .45f + up * .3f + front * .12f, root + x * .95f + up * .95f + front * .1f, root + x * .72f + up * 1.75f),
                t => c.R * .13f * MathF.Sqrt(MathF.Max(1 - t, .02f)), Swatch.Gold, 8, flat: .28f, flatTowards: Vector3.UnitY);
        }
        c.Ball(c.On(0, 1.14f, .16f), new Vector3(.2f, .07f, .2f), Swatch.Gold, 12);
    }

    private static void Halo(Cut c)
    {
        var path = Enumerable.Range(0, 32).Select(i => i * MathF.Tau / 32)
            .Select(a => c.At(MathF.Sin(a) * .8f, .12f - MathF.Cos(a) * .8f, c.Top + .55f + .08f * MathF.Cos(a))).ToArray();
        c.Mesh.Tube(path, _ => c.R * .075f, Swatch.Halo, 8, closed: true);
    }

    private static void Tricorn(Cut c)
    {
        // Corners over the two shoulders and the back; the broad side faces forward.
        float Corner(int j) => MathF.Pow(.5f - .5f * MathF.Cos(3 * Cut.Turn(j)), 1.5f);
        Vector3[] low = c.Row(j => 1.03f, j => 0f), rim = c.Row(j => 1.26f + .62f * Corner(j), j => .74f - .5f * Corner(j)),
            bend = c.Row(j => 1.2f + .2f * Corner(j), j => .04f + .08f * Corner(j)), within = c.Row(j => 1.22f + .6f * Corner(j), j => .76f - .5f * Corner(j)),
            root = c.Row(j => 1.14f + .2f * Corner(j), j => .12f + .08f * Corner(j)), wall = c.Row(j => 1.0f, j => .1f);
        c.Mesh.Loft([low, bend, rim], Swatch.BlackSilk);
        c.Mesh.Loft([within, root, wall], Swatch.BlackSilk);
        c.Mesh.Tube(rim, _ => c.R * .045f, Swatch.Gold, 6, closed: true);
        c.Wall(Swatch.BlackSilk, (1.03f, 0), (1.01f, .45f), (.95f, .85f), (.78f, 1.14f), (.45f, 1.3f), (0, 1.34f));
        Vector3 face = c.On(0, 1.29f, .46f), o = c.Out(0) * c.R;
        c.Ball(face, new Vector3(.2f, .08f, .18f), Swatch.Bone, 12);
        c.Mesh.Box(face - Vector3.UnitZ * .19f * c.R, Vector3.UnitX * .1f * c.R, o * .05f, Vector3.UnitZ * .07f * c.R, Swatch.Bone);
        foreach (float s in new[] { 1f, -1f })
        {
            c.Ball(face + o * .06f + Vector3.UnitX * (s * .08f * c.R), .055f, Swatch.Rubber, 8);
            Vector3 low2 = face + new Vector3(s * -.28f, 0, -.32f) * c.R, high = face + new Vector3(s * .28f, 0, -.08f) * c.R;
            c.Mesh.Tube([low2 - o * .01f, high - o * .01f], _ => c.R * .035f, Swatch.Bone, 6);
        }
    }

    private static void Beret(Cut c)
    {
        c.Wall(Swatch.Rubber, (1.0f, -.06f), (1.05f, -.04f), (1.05f, .12f), (1.02f, .14f));
        c.Wall(Swatch.Beret, (1.03f, .1f), (1.22f, .24f, .05f, .02f), (1.42f, .45f, .16f, .06f), (1.42f, .66f, .2f, .08f), (1.25f, .9f, .16f, .08f),
            (.85f, 1.1f, .1f, .05f), (.4f, 1.2f, .04f, .02f), (0, 1.22f, 0, 0));
        c.Mesh.Tube([c.At(0, 0, 1.18f), c.At(.02f, .02f, 1.38f)], _ => c.R * .045f, Swatch.Beret, 6);
    }

    private static void Headphones(Cut c)
    {
        var arc = new List<Vector3>();
        for (int i = 0; i <= 20; i++)
        {
            // From the left ear over the crown to the right one.
            float a = float.Lerp(-.5f, MathF.PI + .5f, i / 20f), up = a <= MathF.PI / 2 ? a : MathF.PI - a;
            arc.Add(c.Surface(a <= MathF.PI / 2 ? MathF.PI / 2 : -MathF.PI / 2, up, .1f, MathF.Max(1.12f * MathF.Cos(up), 0)));
        }
        c.Mesh.Tube(arc, _ => c.R * .11f, Swatch.Plastic, 8, flat: 1.6f, flatTowards: Vector3.UnitY);
        c.Mesh.Tube(arc.GetRange(6, 9), _ => c.R * .13f, Swatch.PlayerDark, 8, flat: 1.7f, flatTowards: Vector3.UnitY);
        foreach (float s in new[] { 1f, -1f })
        {
            Vector3 ear = c.Surface(s * MathF.PI / 2, -.5f, 0, 1.0f), o = Vector3.UnitX * (s * c.R);
            c.Mesh.Tube([ear - o * .06f, ear + o * .12f], _ => c.R * .44f, Swatch.Rubber, 16);
            c.Mesh.Tube([ear + o * .1f, ear + o * .3f], t => c.R * float.Lerp(.42f, .36f, t), Swatch.Plastic, 16);
            c.Mesh.Tube([ear + o * .29f, ear + o * .33f], _ => c.R * .26f, Swatch.PlayerGlow, 16);
            c.Mesh.Tube([ear + o * .32f, ear + o * .35f], _ => c.R * .17f, Swatch.Plastic, 16);
        }
    }

    private static void Jester(Cut c)
    {
        Func<int, Swatch> half = j => j < Sides / 2 ? Swatch.Purple : Swatch.Yellow;
        c.Mesh.Loft([c.Row(1.03f, 0), c.Row(1.05f, .4f), c.Row(1.0f, .75f), c.Row(.75f, 1.06f), c.Row(.4f, 1.22f), c.Row(0, 1.26f)], Swatch.Purple, paint: half);
        c.Roll(Swatch.Teal, 1.05f, 0, .11f, .1f);
        void Point(Vector3 root, Vector3 over, Vector3 beyond, Vector3 tip, Swatch s)
        {
            c.Mesh.Tube(Cut.Curve(root, over, beyond, tip), t => c.R * float.Lerp(.56f, .07f, MathF.Pow(t, .8f)), s, 12);
            c.Ball(tip, .15f, Swatch.Gold, 10);
        }
        Point(c.At(.35f, 0, .72f), c.At(.95f, 0, 1.75f), c.At(1.75f, -.05f, 1.55f), c.At(1.85f, -.1f, .62f), Swatch.Yellow);
        Point(c.At(-.35f, 0, .72f), c.At(-.95f, 0, 1.75f), c.At(-1.75f, -.05f, 1.55f), c.At(-1.85f, -.1f, .62f), Swatch.Purple);
        Point(c.At(0, .3f, .75f), c.At(0, .8f, 1.85f), c.At(0, 1.7f, 1.65f), c.At(0, 1.85f, .7f), Swatch.Teal);
        for (int k = 0; k < 8; k++)
            c.Ball(c.On((k + .5f) * MathF.Tau / 8, 1.17f, -.02f), .08f, Swatch.Gold, 8);
    }

    private static void Cone(Cut c)
    {
        float Square(int j) => 1.42f / MathF.Max(MathF.Abs(MathF.Sin(Cut.Turn(j))), MathF.Abs(MathF.Cos(Cut.Turn(j))));
        var under = c.Row(1.05f, -.04f);
        Vector3[] low = c.Plain(Square, _ => -.04f), high = c.Plain(j => Square(j) * .98f, _ => .12f);
        c.Mesh.Loft([under, low], Swatch.Rubber);
        c.Mesh.Loft([low, high], Swatch.Rubber);
        c.Mesh.Loft([high, c.Row(1.1f, .12f)], Swatch.Rubber);
        float At(float z) => 1.14f - .36f * z;
        c.Wall(Swatch.SafetyOrange, (At(0), .1f), (At(.55f), .55f));
        c.Wall(Swatch.Reflective, (At(.55f), .55f), (At(1.05f), 1.05f));
        c.Wall(Swatch.SafetyOrange, (At(1.05f), 1.05f), (At(1.6f), 1.6f));
        c.Wall(Swatch.Reflective, (At(1.6f), 1.6f), (At(1.95f), 1.95f));
        c.Wall(Swatch.SafetyOrange, (At(1.95f), 1.95f), (At(2.6f), 2.6f));
        c.Lid(Swatch.Rubber, At(2.6f), 2.6f);
    }

    private static void Chef(Cut c)
    {
        c.Wall(Swatch.Starch, (1.03f, -.08f), (1.04f, .7f));
        float Fold(int j) => 1 + .05f * MathF.Cos(Cut.Turn(j) * 12);
        c.Mesh.Loft([
            c.Row(1.03f, .66f), c.Row(j => 1.3f * Fold(j), _ => .86f), c.Row(j => 1.52f * Fold(j), _ => 1.18f), c.Row(j => 1.5f * Fold(j), _ => 1.5f),
            c.Row(j => 1.2f * Fold(j), _ => 1.78f), c.Row(j => .7f * Fold(j), _ => 1.9f), c.Row(0, 1.88f),
        ], Swatch.Starch);
    }

    private static void Party(Cut c)
    {
        // It is far too small and stands on top of the head.
        float foot = c.Top * .8f, tall = 1.55f, wide = .66f;
        Vector3 lean = new(.12f, .02f, 1);
        Vector3[] Row(float t) => Enumerable.Range(0, 24).Select(j => j * MathF.Tau / 24)
            .Select(a => c.At(lean.X * t * tall + MathF.Sin(a) * wide * (1 - t), lean.Y * t * tall - MathF.Cos(a) * wide * (1 - t), foot + t * tall)).ToArray();
        Swatch[] bands = [Swatch.Pink, Swatch.Yellow, Swatch.Blue, Swatch.Pink, Swatch.Yellow, Swatch.Blue];
        for (int i = 0; i < bands.Length; i++)
            c.Mesh.Loft([Row(i / 6f), Row((i + 1) / 6f * .999f)], bands[i]);
        c.Ball(c.At(lean.X * tall, lean.Y * tall, foot + tall), .17f, Swatch.WhiteFur, 10);
    }

    private static void Fez(Cut c)
    {
        c.Wall(Swatch.Fez, (1.02f, .02f), (1.04f, .04f), (.98f, .5f), (.92f, 1f), (.86f, 1.36f));
        c.Lid(Swatch.Fez, .86f, 1.36f);
        c.Ball(c.At(0, 0, 1.38f), .07f, Swatch.BlackSilk, 8);
        var cord = Cut.Curve(c.At(0, 0, 1.4f), c.At(.45f, .3f, 1.5f), c.At(.95f, .5f, 1.42f), c.At(.98f, .52f, .95f));
        c.Mesh.Tube(cord, _ => c.R * .03f, Swatch.BlackSilk, 6);
        c.Mesh.Tube([c.At(.98f, .52f, .98f), c.At(.98f, .52f, .5f)], t => c.R * float.Lerp(.05f, .11f, t), Swatch.BlackSilk, 8);
    }

    private static void Sombrero(Cut c)
    {
        c.Brim(Swatch.Straw, 2.75f, _ => .52f, .06f, dip: -.12f);
        c.Mesh.Tube(c.Plain(_ => 2.78f, _ => .54f), _ => c.R * .06f, Swatch.Embroidery, 6, closed: true);
        c.Wall(Swatch.Embroidery, (1.06f, -.02f), (1.05f, .28f));
        c.Wall(Swatch.Straw, (1.03f, 0), (.98f, .5f), (.86f, 1.0f), (.68f, 1.5f), (.5f, 1.85f), (.28f, 2.02f), (0, 2.06f));
        c.Wall(Swatch.Teal, (.9f, 1.0f), (.85f, 1.18f));
        for (int k = 0; k < 20; k++)
        {
            float a = k * MathF.Tau / 20;
            c.Ball(c.At(MathF.Sin(a) * 2.8f, -MathF.Cos(a) * 2.8f, .4f), .1f, k % 2 == 0 ? Swatch.Embroidery : Swatch.Teal, 6);
        }
    }

    private static void Propeller(Cut c)
    {
        Swatch[] wedges = [Swatch.RedRibbon, Swatch.Yellow, Swatch.Blue, Swatch.Yellow, Swatch.RedRibbon, Swatch.Yellow, Swatch.Blue, Swatch.Yellow];
        c.Dome(Swatch.Yellow, -.04f, .04f, j => wedges[j * wedges.Length / Sides]);
        c.Visor(Swatch.Blue, .6f, .95f, -.02f, .2f);
        Vector3 hub = c.Crown(.42f);
        c.Mesh.Tube([c.Crown(0), hub], _ => c.R * .035f, Swatch.Silver, 6);
        c.Ball(hub, .09f, Swatch.RedLacquer, 8);
        foreach (float s in new[] { 1f, -1f })
            c.Mesh.Box(hub + new Vector3(.5f * s, .1f * s, 0) * c.R, new Vector3(.42f, .08f, 0) * c.R, new Vector3(-.02f, .13f, .07f * s) * c.R,
                new Vector3(0, -.01f * s, .015f) * c.R, Swatch.RedLacquer);
    }

    private static void HardHat(Cut c)
    {
        c.Dome(Swatch.HardHat, 0, .1f);
        c.Meridian(Swatch.HardHat, 0, .1f, .11f);
        c.Meridian(Swatch.HardHat, .42f, .1f, .06f);
        c.Meridian(Swatch.HardHat, -.42f, .1f, .06f);
        c.Brim(Swatch.HardHat, 1.24f, _ => -.03f, .05f);
        c.Visor(Swatch.HardHat, .42f, 1.1f, -.02f, .06f);
        c.Mesh.Box(c.On(0, 1.13f, .4f), c.Out(0) * .05f * c.R, c.Side(0) * .2f * c.R, Vector3.UnitZ * .15f * c.R, Swatch.PlayerGlow);
    }

    private static void Horns(Cut c)
    {
        foreach (float s in new[] { 1f, -1f })
        {
            Vector3 root = c.Surface(s * .62f, .72f, -.12f), x = Vector3.UnitX * (s * c.R), up = Vector3.UnitZ * c.R, front = -Vector3.UnitY * c.R;
            c.Mesh.Tube(Cut.Curve(root, root + x * .32f + up * .35f + front * .22f, root + x * .5f + up * .8f + front * .15f, root + x * .2f + up * 1.2f - front * .1f),
                t => c.R * .22f * (1 - t * .95f), Swatch.DevilRed, 10);
            c.Mesh.Tube([root, root + (x * .32f + up * .35f + front * .22f) * .32f], t => c.R * float.Lerp(.29f, .22f, t), Swatch.Rubber, 10);
        }
    }

    private static void Mortarboard(Cut c)
    {
        c.Dome(Swatch.BlackSilk, -.02f, .04f);
        c.Wall(Swatch.BlackSilk, (1.02f, -.05f), (1.03f, .5f));
        float z = c.Top + .16f;
        // One corner points forward, and the front is a little lower.
        Vector3 a = new Vector3(1.22f, -1.22f, -.05f) * c.R, b = new Vector3(1.22f, 1.22f, .05f) * c.R;
        c.Mesh.Box(c.At(0, .05f, z), a, b, Vector3.UnitZ * (.045f * c.R), Swatch.BlackSilk);
        c.Ball(c.At(0, .05f, z + .06f), .08f, Swatch.Gold, 8);
        c.Mesh.Tube(Cut.Curve(c.At(0, .05f, z + .08f), c.At(.6f, -.25f, z + .1f), c.At(1.35f, -.55f, z + .12f), c.At(1.5f, -.6f, z - .35f)), _ => c.R * .03f, Swatch.Gold, 6);
        c.Mesh.Tube([c.At(1.5f, -.6f, z - .32f), c.At(1.5f, -.6f, z - .85f)], t => c.R * float.Lerp(.05f, .11f, t), Swatch.Gold, 8);
    }

    private static void Straw(Cut c)
    {
        const int bands = 8;
        const float wide = 2.15f, tall = 1.62f, low = -.12f;
        for (int i = 0; i < bands; i++)
        {
            float a = i / (float)bands, b = (i + 1) / (float)bands;
            c.Mesh.Loft([c.Plain(_ => wide * (1 - a), _ => low + tall * a), c.Plain(_ => wide * (1 - b), _ => low + tall * b)], i % 2 == 0 ? Swatch.Straw : Swatch.StrawDark);
        }
        c.Mesh.Loft([c.Plain(_ => 0, _ => low + tall - .08f), c.Plain(_ => wide * .98f, _ => low - .03f)], Swatch.StrawDark);
        c.Mesh.Tube(c.Plain(_ => wide, _ => low - .01f), _ => c.R * .035f, Swatch.StrawDark, 6, closed: true);
    }

    // ------------------------------------------------------------------------------------------------ the tools

    /// <summary>A head seen as a tailor sees it. <c>R</c> is the unit; walls follow the head's outline.</summary>
    private sealed class Cut(HeadFit head, float scale)
    {
        public readonly CosmeticMesh Mesh = new();
        public readonly float R = head.Radius * scale, Top = head.Top;

        public static float Turn(int column) => column * MathF.Tau / Sides;

        /// <summary>A place by side (the model's left), back and height.</summary>
        public Vector3 At(float left, float back, float z) => head.Center + new Vector3(left, back, z) * R;

        public Vector3 Out(float turn) => new(MathF.Sin(turn), -MathF.Cos(turn), 0);
        public Vector3 Side(float turn) => new(MathF.Cos(turn), MathF.Sin(turn), 0);

        /// <summary>A place on a wall that stands <paramref name="k"/> times as far out as the head.</summary>
        public Vector3 On(float turn, float k, float z) =>
            head.Center + Out(turn) * (head.Ring((turn % MathF.Tau + MathF.Tau) % MathF.Tau) * scale * k) + Vector3.UnitZ * (z * R);

        public Vector3[] Row(float k, float z) => Row(_ => k, _ => z);

        public Vector3[] Row(Func<int, float> k, Func<int, float> z)
        {
            var row = new Vector3[Sides];
            for (int j = 0; j < Sides; j++)
                row[j] = On(Turn(j), k(j), z(j));
            return row;
        }

        /// <summary>A row that is round whatever the head looks like.</summary>
        public Vector3[] Plain(Func<int, float> r, Func<int, float> z)
        {
            var row = new Vector3[Sides];
            for (int j = 0; j < Sides; j++)
                row[j] = head.Center + Out(Turn(j)) * (r(j) * R) + Vector3.UnitZ * (z(j) * R);
            return row;
        }

        /// <summary>A wall through rows of width and height.</summary>
        public void Wall(Swatch s, params (float K, float Z)[] rows) => Mesh.Loft(rows.Select(r => Row(r.K, r.Z)).ToArray(), s);

        /// <summary>The same with each row moved to the left and back.</summary>
        public void Wall(Swatch s, (float K, float Z) first, (float K, float Z) second, (float K, float Z) third, params (float K, float Z, float Left, float Back)[] more)
            => Lean(s, [(first.K, first.Z, 0, 0), (second.K, second.Z, 0, 0), (third.K, third.Z, 0, 0), .. more]);

        public void Wall(Swatch s, (float K, float Z) first, params (float K, float Z, float Left, float Back)[] more) =>
            Lean(s, [(first.K, first.Z, 0, 0), .. more]);

        public void Wall(Swatch s, (float K, float Z) first, (float K, float Z) second, (float K, float Z) third, (float K, float Z) fourth,
            params (float K, float Z, float Left, float Back)[] more) =>
            Lean(s, [(first.K, first.Z, 0, 0), (second.K, second.Z, 0, 0), (third.K, third.Z, 0, 0), (fourth.K, fourth.Z, 0, 0), .. more]);

        private void Lean(Swatch s, (float K, float Z, float Left, float Back)[] rows) =>
            Mesh.Loft(rows.Select(r => Row(r.K, r.Z).Select(p => p + new Vector3(r.Left, r.Back, 0) * R).ToArray()).ToArray(), s);

        /// <summary>A flat top.</summary>
        public void Lid(Swatch s, float k, float z) => Mesh.Loft([Row(k, z), Row(0, z)], s);

        /// <summary>A padded band.</summary>
        public void Roll(Swatch s, float k, float z, float high, float thick)
        {
            var rows = new List<Vector3[]>();
            for (int i = 0; i <= 8; i++)
            {
                float a = MathF.PI * (i / 8f * 1.3f - .65f);
                rows.Add(Row(k - .02f + thick * MathF.Max(MathF.Cos(a), -.2f), z + high * MathF.Sin(a)));
            }
            Mesh.Loft(rows, s);
        }

        /// <summary>A cap lying over the head from a height above the band up to the crown.</summary>
        public void Dome(Swatch s, float from, float thick, Func<int, Swatch>? paint = null)
        {
            var rows = new List<Vector3[]>();
            const int tall = 9;
            // A hem turned inwards hides the edge.
            rows.Add(Ring(from - .03f, thick - .1f));
            for (int i = 0; i <= tall; i++)
                rows.Add(Ring(float.Lerp(from, MathF.PI / 2, i / (float)tall), thick));
            Mesh.Loft(rows, s, paint: paint);
            Vector3[] Ring(float up, float t) => Enumerable.Range(0, Sides).Select(j => Surface(Turn(j), up, t)).ToArray();
        }

        /// <summary>A place on a cap: a direction from the middle of the skull, and how far above the head.</summary>
        public Vector3 Surface(float turn, float up, float above, float outAtLeast = 0)
        {
            turn = (turn % MathF.Tau + MathF.Tau) % MathF.Tau;
            float far = head.Reach(turn, up) * scale + above * R;
            float flat = MathF.Max(far * MathF.Cos(up), outAtLeast * R);
            return head.Center + Out(turn) * flat + Vector3.UnitZ * (far * MathF.Sin(up));
        }

        public Vector3 Crown(float above) => Surface(0, MathF.PI / 2, above);

        public void Ball(Vector3 center, float radius, Swatch s, int sides) => Mesh.Ball(center, radius * R, s, sides);
        public void Ball(Vector3 center, Vector3 radius, Swatch s, int sides) => Mesh.Ball(center, radius * R, s, sides);

        /// <summary>A rib from the band over the crown to the other side.</summary>
        public void Meridian(Swatch s, float turn, float above, float thick)
        {
            var path = new List<Vector3>();
            for (int i = 0; i <= 16; i++)
            {
                float a = MathF.PI * i / 16;
                path.Add(a <= MathF.PI / 2 ? Surface(turn, a, above - thick * .35f) : Surface(turn + MathF.PI, MathF.PI - a, above - thick * .35f));
            }
            Mesh.Tube(path, _ => thick * R, s, 6);
        }

        /// <summary>A brim all the way around, level with the band and bent to <paramref name="z"/> at its edge.</summary>
        public void Brim(Swatch s, float wide, Func<int, float> z, float thick, float dip = 0)
        {
            Vector3[] Ring(float t, float up) => Enumerable.Range(0, Sides).Select(j =>
            {
                Vector3 near = On(Turn(j), .98f, 0), far = head.Center + Out(Turn(j)) * (wide * R);
                Vector3 p = Vector3.Lerp(near, far, t);
                return p with { Z = head.Center.Z + (z(j) * t * t + dip * MathF.Sin(t * MathF.PI) + up) * R };
            }).ToArray();
            float half = thick / 2;
            Mesh.Loft([Ring(0, -half), Ring(.35f, -half), Ring(.7f, -half), Ring(1, -half)], s);
            Mesh.Loft([Ring(1, -half), Ring(1, half)], s);
            Mesh.Loft([Ring(1, half), Ring(.7f, half), Ring(.35f, half), Ring(0, half)], s);
        }

        /// <summary>A peak over the eyes, bent down at its sides.</summary>
        public void Visor(Swatch s, float length, float half, float z, float bend)
        {
            const int across = 17;
            Vector3[] Ring(float t, float up)
            {
                var row = new Vector3[across];
                for (int j = 0; j < across; j++)
                {
                    float side = j / (across - 1f) * 2 - 1, turn = side * half;
                    Vector3 near = On(turn, 1.0f, z);
                    // The edge is a flat curve in front, not a ring around the head.
                    float reach = length * MathF.Sqrt(MathF.Max(1 - side * side, 0));
                    Vector3 p = near + (Out(turn) * .35f + Out(0) * .65f) * (reach * t * R);
                    row[j] = p + Vector3.UnitZ * ((up - bend * side * side * (.35f + .65f * t) - .08f * t) * R);
                }
                return row;
            }
            const float thin = .03f;
            Mesh.Loft([Ring(0, -thin), Ring(.5f, -thin), Ring(1, -thin)], s, closed: false);
            Mesh.Loft([Ring(1, -thin), Ring(1, thin)], s, closed: false);
            Mesh.Loft([Ring(1, thin), Ring(.5f, thin), Ring(0, thin)], s, closed: false);
        }

        /// <summary>A plate that hangs around the back from ear to ear.</summary>
        public void Skirt(Swatch s, float from, float k0, float z0, float k1, float z1)
        {
            const int across = 25;
            Vector3[] Arc(float k, float z) => Enumerable.Range(0, across)
                .Select(j => On(float.Lerp(from, MathF.Tau - from, j / (across - 1f)), k, z)).ToArray();
            Mesh.Loft([Arc(k1, z1), Arc(k0, z0)], s, closed: false);
            Mesh.Loft([Arc(k0 - .02f, z0), Arc(k1 - .02f, z1)], s, closed: false);
        }

        /// <summary>Sixteen points along a cubic curve.</summary>
        public static Vector3[] Curve(Vector3 a, Vector3 b, Vector3 c, Vector3 d) => Enumerable.Range(0, 16).Select(i =>
        {
            float t = i / 15f, u = 1 - t;
            return a * (u * u * u) + b * (3 * u * u * t) + c * (3 * u * t * t) + d * (t * t * t);
        }).ToArray();
    }
}
