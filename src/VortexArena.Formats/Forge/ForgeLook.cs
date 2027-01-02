using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

/// <summary>How one material of an outfit looks: display colour, roughness, metalness.</summary>
public sealed record ForgeMatter(string Color, float Rough, float Metal);

/// <summary>What tools/playerforge says about a kit in forge/kits.json.</summary>
/// <param name="Slot">Gear: the only slot it goes in.</param>
/// <param name="Seats">Gear: where its pieces touch the outfit.</param>
/// <param name="Face">Gear: made for a bare face, not for a helmet.</param>
/// <param name="Yields">Names of pieces that make room, by the slot of the gear that takes their place,
/// or under "Head" when a bare head does.</param>
/// <param name="Needs">Slots that may not be empty over this outfit's garment.</param>
/// <param name="Emblems">Where a painted emblem goes, by the body the outfit is worn on.</param>
public sealed record ForgeKitInfo(
    string Title,
    string Class,
    string[] Frames,
    Dictionary<string, ForgeMatter> Look,
    string Slot = "",
    ForgeSeat[]? Seats = null,
    bool Face = false,
    Dictionary<string, string[]>? Yields = null,
    string[]? Needs = null,
    Dictionary<string, ForgeSpot[]>? Emblems = null
);

/// <summary>Where a piece of gear touches what is under it, in the rig's bind pose. The piece moves along
/// <paramref name="Out"/> until it rests there.</summary>
/// <param name="Piece">What the names of the pieces start with that move together.</param>
/// <param name="Side">And how they end: _L, _R or nothing.</param>
/// <param name="At">The middle of the footprint, where the piece was made to touch.</param>
/// <param name="Out">Away from the body, of length one.</param>
/// <param name="Reach">Radius of the footprint.</param>
/// <param name="Rest">Which part of the footprint has to touch: 0 comes to lie on the highest point, 1 sinks to the
/// lowest.</param>
/// <param name="Most">How far the piece may move at most, either way.</param>
public sealed record ForgeSeat(
    string Piece,
    string Side,
    float[] At,
    float[] Out,
    float Reach,
    float Rest,
    float Most
);

/// <summary>Decoded surface pictures of one texture, all of the same square size.</summary>
public sealed class ForgeMaps(int size)
{
    public readonly int Size = size;
    public readonly byte[] X = Fill(size, 128),
        Y = Fill(size, 128),
        Shade = Fill(size, 255),
        Edge = Fill(size, 128),
        Bulge = Fill(size, 128);

    /// <summary>Material of each texel, at the full size or at twice that.</summary>
    public byte[] Slot = new byte[size * size];

    /// <summary>Where a texel of <see cref="Slot"/> lies across a border: the material that fills the rest of it, times
    /// nine, plus how many of its sixteen parts that one has (1 to 8). Null in files from before there were any.</summary>
    public byte[]? Seam;

    /// <summary>The second material of a border texel and the sixteenths it fills.</summary>
    public (byte Slot, int Share) Beyond(int at) =>
        Seam == null ? default : ((byte)(Seam[at] / 9), Seam[at] % 9);

    /// <summary>The normals at twice the size, for close views: the wall of a groove is one texel wide in the others.</summary>
    public byte[]? FineX,
        FineY;

    /// <summary>The texels a surface really uses, without the edges bled around them. Null: not known.</summary>
    public bool[]? Covered;

    /// <summary>Which palette paints a texel: armour slots can come from different kits.</summary>
    public readonly byte[] Owner = new byte[size * size];

    /// <summary>For a bare head, how skin, eyes and hair vary in colour over the helmet's tile. Five planes: red,
    /// green and blue, each the root of half a multiplier in linear light; how much of a texel hairs cover; and how
    /// light those hairs are, stored like the colours.</summary>
    public byte[]? Tint;

    /// <summary>The colour variation at a texel; white where there is none.</summary>
    public Vector3 Stain(int x, int y)
    {
        var (_, _, width, height) = ForgeKit.Tiles[0];
        if (Tint == null || x >= width || y >= height)
            return Vector3.One;
        int at = y * width + x,
            plane = width * height;
        float r = Tint[at] / 255f,
            g = Tint[at + plane] / 255f,
            b = Tint[at + 2 * plane] / 255f;
        return new Vector3(r * r, g * g, b * b) * 2;
    }

    /// <summary>Hairs over the skin at a texel: the share they cover and the lightness of their colour.</summary>
    public (float Cover, float Tone) Strand(int x, int y)
    {
        var (_, _, width, height) = ForgeKit.Tiles[0];
        if (Tint == null || x >= width || y >= height)
            return (0, 1);
        int at = (3 * height + y) * width + x;
        float tone = Tint[at + width * height] / 255f;
        return (Tint[at] / 255f, tone * tone * 2);
    }

    public static readonly string[] Tags = ["NRMX", "NRMY", "SHAD", "EDGE", "BULG", "SLOT", "SEAM"];

    /// <summary>The pictures a file has of these.</summary>
    public static (string Tag, int Side, byte[] Grey)[] Decode(
        Dictionary<string, byte[]> pictures,
        Func<byte[], (int Size, byte[] Grey)> decode
    ) =>
        Tags.Where(pictures.ContainsKey)
            .AsParallel()
            .Select(tag =>
            {
                var (side, grey) = decode(pictures[tag]);
                return (tag, side, grey);
            })
            .ToArray();

    public byte[] this[string tag] =>
        tag switch
        {
            "NRMX" => X,
            "NRMY" => Y,
            "SHAD" => Shade,
            "EDGE" => Edge,
            "BULG" => Bulge,
            "SEAM" => Seam ??= new byte[Slot.Length],
            _ => Slot,
        };

    /// <summary>One tile of a picture that is as large as these maps, or twice that.</summary>
    public void Take(string tag, byte[] grey, int side, (int X, int Y, int Width, int Height) tile)
    {
        int k = side / Size;
        bool relief = tag is "NRMX" or "NRMY";
        if (side != k * Size || (tag is "SLOT" or "SEAM" ? k != 2 : k != 1 && !(relief && k == 2)))
            throw new InvalidDataException("The armour pictures have an unknown size.");
        var (x, y, width, height) = tile;
        if (!relief)
        {
            for (int row = y * k; row < (y + height) * k; row++)
                Array.Copy(grey, row * side + x * k, this[tag], row * side + x * k, width * k);
            return;
        }
        byte[] fine = tag == "NRMX" ? FineX ??= Fill(2 * Size, 128) : FineY ??= Fill(2 * Size, 128),
            plain = this[tag];
        int most = side - 1;
        Parallel.For(
            y,
            y + height,
            row =>
            {
                for (int i = x; i < x + width; i++)
                {
                    if (k == 1)
                    {
                        byte v = plain[row * Size + i] = grey[row * side + i];
                        for (int c = 0; c < 4; c++)
                            fine[(2 * row + c / 2) * 2 * Size + 2 * i + c % 2] = v;
                        continue;
                    }
                    int sum = 0;
                    for (int b = 0; b < 4; b++)
                    for (int a = 0; a < 4; a++)
                    {
                        byte v = grey[Math.Clamp(2 * row + b - 1, 0, most) * side + Math.Clamp(2 * i + a - 1, 0, most)];
                        sum += v * (a is 1 or 2 ? 3 : 1) * (b is 1 or 2 ? 3 : 1);
                        if (a is 1 or 2 && b is 1 or 2)
                            fine[(2 * row + b - 1) * side + 2 * i + a - 1] = v;
                    }
                    plain[row * Size + i] = (byte)((sum + 32) / 64);
                }
            }
        );
    }

    private static byte[] Fill(int size, byte value)
    {
        var a = new byte[size * size];
        Array.Fill(a, value);
        return a;
    }
}

/// <summary>The finished pictures of one material.</summary>
public sealed record ForgePicture(
    int Size,
    byte[] Albedo,
    byte[] Normal,
    byte[] Orm,
    byte[]? Glow,
    byte[]? Shirt,
    byte[]? Pants,
    byte[]? Marks,
    byte[]? Levels = null
);

/// <summary>One material slot after the player's choices: linear colour and surface numbers.</summary>
public struct ForgeInk
{
    public Vector3 Color;
    public float Rough,
        Metal,
        Glow;
    public byte Detail;

    /// <summary>0 keeps its own colour, 1 takes the shirt colour, 2 takes the pants colour, 3 takes the team's
    /// colour in team play and keeps its own otherwise, 4 only leans to the team's hue then.</summary>
    public byte Team;

    /// <summary>What it is in the outfit's team scheme (<see cref="ForgeLook.Band"/>): 0 keeps its own look in team
    /// play, 1 goes graphite, 2, 3 and 4 take a dark, a middle and the full tone of the team's colour.</summary>
    public byte Band;
    public bool Coat,
        Cloth;

    /// <summary>An emblem can be painted on it.</summary>
    public bool Paint;

    /// <summary>The dark inside of slots and seams.</summary>
    public bool Hollow;

    /// <summary>Skin, eyes and hair: never chipped, scratched or dusty.</summary>
    public bool Alive;
}

/// <summary>
/// Paints an outfit: baked shape pictures plus the chosen palette, pattern, finish and wear become albedo,
/// normal, occlusion-roughness-metal and team mask textures. Everything that varies over the surface is
/// evaluated at the texel's place on the body, so paint, dirt and camouflage run across texture seams.
/// </summary>
public static class ForgeLook
{
    public static readonly string[] Materials =
    [
        "coat",
        "coat2",
        "accent",
        "metal",
        "steel",
        "rubber",
        "nylon",
        "leather",
        "visor",
        "glow",
        "suit",
        "skin",
        "coat3",
        "void",
        "mark",
        "print",
        "eye",
        "iris",
        "hair",
    ];

    /// <summary>The materials that each of the player's colours paints. A design may also name one of these
    /// materials itself, alone or behind a slot ("Helmet leather"); that wins.</summary>
    public static readonly Dictionary<string, string[]> Covers = new()
    {
        ["Coat"] = ["coat", "coat3", "mark"],
        ["Trim"] = ["coat2", "print"],
        ["Accent"] = ["accent"],
        ["Metal"] = ["metal", "steel"],
        ["Undersuit"] = ["suit"],
        ["Webbing"] = ["nylon", "leather"],
        ["Visor"] = ["visor"],
        ["Lights"] = ["glow"],
        ["Skin"] = ["skin"],
        ["Iris"] = ["iris"],
        ["Hair"] = ["hair"],
    };

    private static readonly int Glass = Array.IndexOf(Materials, "visor"),
        Lights = Array.IndexOf(Materials, "glow"),
        Skin = Array.IndexOf(Materials, "skin"),
        Hair = Array.IndexOf(Materials, "hair");

    // Tiles of the detail texture: paint, cast metal, brushed metal, rubber, webbing, leather, weave, skin.
    // Eight means none, nine the wet surface of an eye.
    private static readonly byte[] Details = [0, 0, 0, 1, 2, 3, 4, 5, 8, 8, 6, 7, 0, 0, 0, 0, 9, 9, 8];

    public static Dictionary<string, ForgeKitInfo> ReadKits(VirtualFileSystem files) =>
        JsonSerializer.Deserialize<Dictionary<string, ForgeKitInfo>>(
            files.ReadBytes("forge/kits.json"),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        )!;

    /// <summary>The palette of one kit with the design's colours, finish and team choices applied.</summary>
    public static ForgeInk[] Inks(ForgeKitInfo kit, ForgeDesign d, string slot)
    {
        var inks = new ForgeInk[Materials.Length];
        string coverage = d.Team.Contains("Panels") ? Coverage(d) : "";
        // Own colour of this slot first, then the outfit's.
        Vector3? Chosen(string key) =>
            d.Colors.TryGetValue(slot + " " + key, out var own) ? Linear(own)
            : d.Colors.TryGetValue(key, out var all) ? Linear(all)
            : null;
        // A piece that was painted by itself keeps that paint on all of its plates.
        Vector3? alone = !Covers.ContainsKey(slot) && d.Colors.TryGetValue(slot, out var piece) ? Linear(piece) : null,
            coat = alone ?? Chosen("Coat"),
            trim = Chosen("Trim");
        Vector3 Own(string m) => Linear(kit.Look[m].Color);
        for (int i = 0; i < inks.Length; i++)
        {
            string m = Materials[i];
            // The inside of slots, vents and bolt holes; plates that show the team are painted like the others.
            if (!kit.Look.TryGetValue(m == "mark" ? "coat" : m, out var matter))
                matter = m switch
                {
                    "void" => new("0B0C0E", .92f, 0),
                    "print" => new("D6D6D2", .55f, 0),
                    "skin" => new("C08E72", .5f, 0),
                    "eye" => new("E6E0D8", .12f, 0),
                    "iris" => new("6B7F86", .1f, 0),
                    "hair" => new("2A211C", .62f, 0),
                    _ => new("808080", .6f, 0),
                };
            ref var ink = ref inks[i];
            ink.Color = Linear(matter.Color);
            ink.Rough = matter.Rough;
            ink.Metal = matter.Metal;
            ink.Detail = Details[i];
            ink.Coat = m is "coat" or "coat2" or "coat3" or "mark" && ink.Metal < .5f;
            // Clothing is made of the same materials as armour, only dull: heavy cloth, or waxed and leathery below that.
            bool soft = (ink.Coat || m == "accent") && ink.Metal <= 0 && ink.Rough >= .68f;
            if (soft)
                ink.Detail = (byte)(ink.Rough >= .8f ? 6 : 5);
            ink.Cloth = soft || m is "suit" or "nylon";
            ink.Paint = m is "coat" or "coat2" or "coat3" or "mark" or "accent" && ink.Metal < .5f;
            ink.Hollow = m == "void";
            ink.Alive = m is "skin" or "eye" or "iris" or "hair";
            ink.Glow = m == "glow" ? 1 : 0;
            Vector3? pick = (alone != null && m is ("coat" or "coat3" or "mark") ? null : Chosen(m)) ?? m switch
            {
                "coat" or "mark" => coat,
                // The darker panels keep their distance from the main paint.
                "coat3" when coat is { } c => Darker(c, Own("coat3"), Own("coat")),
                "coat2" or "print" => trim,
                "accent" => Chosen("Accent"),
                "metal" or "steel" => Chosen("Metal") is { } c
                    ? c * (m == "steel" ? 1.6f : .6f)
                    : null,
                "suit" => Chosen("Undersuit"),
                "nylon" or "leather" => Chosen("Webbing"),
                "visor" => Chosen("Visor"),
                "glow" => Chosen("Lights"),
                "skin" => Chosen("Skin"),
                "iris" => Chosen("Iris"),
                "hair" => Chosen("Hair"),
                _ => null,
            };
            if (pick is { } p)
                ink.Color = Vector3.Clamp(p, new(.004f), new(.95f));
            switch (d.Pick("Finish"))
            {
                case "Matte" when !soft && (ink.Coat || m == "accent"):
                    ink.Rough = .74f;
                    break;
                case "Satin" when !soft && (ink.Coat || m == "accent"):
                    ink.Rough = .36f;
                    break;
                case "Lacquer" when !soft && (ink.Coat || m == "accent"):
                    ink.Rough = .16f;
                    ink.Detail = 8;
                    break;
                case "Brushed metal" when ink.Coat && !soft:
                    ink.Rough = .34f;
                    ink.Metal = 1;
                    ink.Color = Vector3.Lerp(ink.Color, new(.42f), .35f);
                    ink.Detail = 2;
                    break;
            }
            if (m == "accent" && d.Team.Contains("Accents"))
                ink.Team = 2;
            if (m == "glow" && d.Team.Contains("Lights"))
                ink.Team = 1;
            if (m is "coat" or "mark" && (d.Team.Contains("Whole outfit") || d.Team.Contains(slot)))
                ink.Team = 2;
            else if (coverage == Classic)
                ink.Team = (byte)(m == "mark" ? 3 : m is "coat" or "coat3" ? 4 : ink.Team);
            ink.Band = Band(coverage, m, slot);
            // A blue face plate on a red player would speak for the other side. Gold and smoke favour nobody.
            if (m == "visor" && coverage is not ("" or Classic) && !(ink.Color.X >= ink.Color.Y && ink.Color.Y >= ink.Color.Z))
                ink.Band = 1;
        }
        return inks;
    }

    /// <summary>The main paint of a worn piece of armor or gear while nobody painted that piece by itself: the outfit's
    /// paint where it has one, or what the piece came with. Null for anything that is not made of plates.</summary>
    public static string? Factory(IReadOnlyDictionary<string, ForgeKitInfo> kits, ForgeDesign d, string slot)
    {
        bool gear = ForgeKit.Extras.Contains(slot);
        if (Covers.ContainsKey(slot) || !gear && !ForgeKit.Slots.Contains(slot) || !kits.TryGetValue(d.Parts.GetValueOrDefault(slot, ""), out var kit))
            return null;
        // Gear takes after the chest plate, see GearLook.
        if (gear && !d.Human && (kits.TryGetValue(d.Pick("Chest"), out var host) || kits.TryGetValue(d.Pick("Undersuit"), out host)))
            kit = host;
        var own = d.Copy();
        own.Colors.Remove(slot);
        var paint = Inks(kit, own, slot)[Array.IndexOf(Materials, "coat")].Color;
        static string Hex(float c) =>
            ((int)MathF.Round(255 * Math.Clamp(c <= .0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - .055f, 0, 1))).ToString("x2");
        return Hex(paint.X) + Hex(paint.Y) + Hex(paint.Z);
    }

    /// <summary>Whether a place on a skin picture is the head. An armpit, a hip, a leg, a hand and a forearm come close
    /// to it there, and no stubble belongs on those.</summary>
    public static bool Head(float u, float v)
    {
        // Both halves of the head are alike.
        float side = Math.Abs(v - .517f);
        return side < .34f && u > .64f && u > 2.5f * side - .0025f && (u > .66f || side is > .05f and < .18f);
    }

    /// <summary>Underwear that nobody has colored: a light grey shirt over slate shorts.</summary>
    public const string Shirt = "a3a8ae",
        Shorts = "4d5868";

    public const string Classic = "Classic";

    /// <summary>How much of an outfit shows its team, and in how many tones. The names are what designs store; the
    /// shares are measured from pictures of the finished characters.</summary>
    public static readonly (string Name, string Says)[] Coverages =
    [
        (Classic, "Stencilled panels; the rest only leans to the team's hue"),
        ("Plates", "About half: armor in the team's color, everything else graphite"),
        ("Three-tone", "Bright head and chest, middle limbs, dark suit and straps, graphite joints"),
        ("Bold", "About three quarters: bright armor over a darker team suit"),
        ("Full", "Nearly everything, for the highest visibility"),
    ];

    public static string Coverage(ForgeDesign d) => d.Pick("Team coverage") is { Length: > 0 } own ? own : "Three-tone";

    /// <summary>The place of one material in a team scheme (see <see cref="ForgeInk.Band"/>). Whole pieces take one
    /// tone, never single panels, so that a figure reads as one colour from far away.</summary>
    public static byte Band(string coverage, string material, string slot)
    {
        const byte graphite = 1, dark = 2, middle = 3, bright = 4;
        bool plate = material is "coat" or "mark", strap = material is "nylon" or "leather",
            gear = strap || material is "metal" or "steel" or "rubber";
        bool end = slot is "Gauntlets" or "Boots";
        plate |= material == "coat3" && slot == "Helmet"; // a hood is the head, and the head is what people look for
        if (!plate && !gear && material is not ("coat2" or "coat3" or "accent" or "suit"))
            return 0; // glass, lamps, prints and whatever is alive
        return coverage switch
        {
            "Plates" => plate || material is "coat2" or "accent" ? bright : graphite,
            "Three-tone" => material switch
            {
                _ when strap => dark,
                _ when gear => graphite,
                "accent" => bright,
                _ when plate && slot == "Helmet" => bright,
                "suit" or "coat3" => dark,
                _ when end => dark,
                "coat2" => middle,
                _ => slot is "Arms" or "Waist" or "Thighs" or "Knees" or "Shins" ? middle : bright,
            },
            "Bold" => material switch
            {
                _ when strap => dark,
                _ when gear => graphite,
                _ when plate => bright,
                "suit" or "coat3" => middle,
                _ => bright,
            },
            "Full" => material switch
            {
                _ when strap => middle,
                _ when gear => graphite,
                _ => bright,
            },
            _ => 0,
        };
    }

    /// <summary>The same for everyday clothes, which have no materials, only places on the body.</summary>
    public static byte Worn(string coverage, string slot)
    {
        bool top = slot is "Top" or "Suit" or "Hat", bottom = slot == "Bottom";
        bool under = slot is "Under top" or "Under bottom" or "Socks", end = slot is "Shoes" or "Gloves" or "Knee pads";
        if (!top && !bottom && !under && !end)
            return 0;
        return coverage switch
        {
            "Plates" => (byte)(top ? 4 : 1),
            "Three-tone" => (byte)(top ? 4 : bottom ? 3 : slot == "Knee pads" ? 1 : 2),
            "Bold" => (byte)(top ? 4 : end ? 1 : 3),
            "Full" => (byte)(end ? 3 : 4),
            _ => 0,
        };
    }

    /// <summary>How light each tone is, as a share of the team's colour in linear light.</summary>
    public static float Level(byte band) => band switch { 4 => .88f, 3 => .36f, 2 => .12f, _ => .3f };

    /// <summary>The palettes of one sheet (<see cref="ForgeMesh.Armor"/>, <see cref="ForgeMesh.Garment"/> or
    /// <see cref="ForgeMesh.Gear"/>), one for each of its slots.</summary>
    public static ForgeInk[][] Inks(
        string sheet,
        ForgeOutfit? outfit,
        ForgeSheet gear,
        IReadOnlyDictionary<string, ForgeKitInfo> kits,
        ForgeDesign d
    )
    {
        if (sheet == ForgeMesh.Garment)
            return [Inks(kits[outfit!.SuitId], d, "Undersuit")];
        ForgeInk[][] Of(ForgeSheet s, string? all) =>
            s.Ids.Select((id, slot) =>
                    Inks(
                        kits[all ?? (id.Length > 0 ? id : outfit?.SuitId ?? s.Ids.First(x => x.Length > 0))],
                        d,
                        s.Slots[slot]
                    )
                )
                .ToArray();
        return sheet == ForgeMesh.Gear ? Of(gear, GearLook(outfit)) : Of(outfit!.Plates, null);
    }

    /// <summary>Gear takes after the outfit it is worn with: the paint of its chest plate, or of the garment.</summary>
    public static string? GearLook(ForgeOutfit? outfit) =>
        outfit == null ? null
        : outfit.Ids[1].Length > 0 ? outfit.Ids[1]
        : outfit.SuitId;

    /// <summary>The two masks of a picture as one: red always takes the player's colour, green only when it is a
    /// team's, and blue is how light the team's colour is there (see ForgeSkinShader). Null when the picture has neither.</summary>
    public static byte[]? PantsAndMarks(ForgePicture p)
    {
        if (p.Pants == null && p.Marks == null)
            return null;
        var both = new byte[p.Size * p.Size * 3];
        for (int i = 0; i < p.Size * p.Size; i++)
            (both[3 * i], both[3 * i + 1], both[3 * i + 2]) = (p.Pants?[i] ?? 0, p.Marks?[i] ?? 0, p.Levels?[i] ?? 0);
        return both;
    }

    private static readonly Vector3 Luma = new(.3f, .55f, .15f);

    private static Vector3 Darker(Vector3 chosen, Vector3 dark, Vector3 main)
    {
        float Light(Vector3 c) => .2126f * c.X + .7152f * c.Y + .0722f * c.Z;
        return chosen * Math.Clamp(Light(dark) / Math.Max(Light(main), 1e-4f), .25f, 1.6f);
    }

    public static float Linear(float c) =>
        c <= .04045f ? c / 12.92f : MathF.Pow((c + .055f) / 1.055f, 2.4f);

    public static Vector3 Linear(string hex) =>
        new(
            Linear(Convert.ToInt32(hex[..2], 16) / 255f),
            Linear(Convert.ToInt32(hex[2..4], 16) / 255f),
            Linear(Convert.ToInt32(hex[4..6], 16) / 255f)
        );

    // Linear light to display bytes; the curve is steep near black, so the table is indexed by square root.
    private static readonly byte[] Display = Enumerable
        .Range(0, 4097)
        .Select(i =>
        {
            float c = i / 4096f;
            c *= c;
            c = c <= .0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - .055f;
            return (byte)MathF.Round(c * 255);
        })
        .ToArray();

    private static byte Show(float c) => Display[(int)(MathF.Sqrt(Math.Clamp(c, 0, 1)) * 4096)];

    /// <summary>Where on the resting body each texel lies. Texels outside every island hold the nearest one.</summary>
    /// <param name="tiles">The parts by their tile of the picture. Left and right parts share texels, so those of one
    /// tile take turns: the last one says where a texel lies, every time.</param>
    public static Vector3[] Places(int size, IEnumerable<IEnumerable<ForgePart>> tiles, bool[]? covered = null)
    {
        var places = new Vector3[size * size];
        var known = covered ?? new bool[size * size];
        Parallel.ForEach(
            tiles,
            tile =>
            {
                foreach (var p in tile)
                for (int f = 0; f < p.Faces.Length; f += 3)
                {
                    int i = p.Faces[f],
                        j = p.Faces[f + 1],
                        k = p.Faces[f + 2];
                    Vector2 a = p.Uv[i] * size - new Vector2(.5f),
                        b = p.Uv[j] * size - new Vector2(.5f),
                        c = p.Uv[k] * size - new Vector2(.5f);
                    float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                    if (Math.Abs(area) < 1e-9f)
                        continue;
                    int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))),
                        x1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X)))),
                        y0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))),
                        y1 = Math.Min(size - 1, (int)MathF.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
                    for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float v = ((x - a.X) * (c.Y - a.Y) - (y - a.Y) * (c.X - a.X)) / area,
                            w = ((b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X)) / area,
                            u = 1 - v - w;
                        if (u < -.02f || v < -.02f || w < -.02f)
                            continue;
                        places[y * size + x] = p.Points[i] * u + p.Points[j] * v + p.Points[k] * w;
                        known[y * size + x] = true;
                    }
                }
            }
        );
        // Bleed outwards a few texels for the smaller mipmaps. Those texels show nothing by themselves.
        if (covered != null)
            known = (bool[])known.Clone();
        for (int round = 0; round < 6; round++)
        {
            var before = (bool[])known.Clone();
            Parallel.For(
                0,
                size,
                y =>
                {
                    for (int x = 0; x < size; x++)
                    {
                        int at = y * size + x;
                        if (before[at])
                            continue;
                        int from =
                            x > 0 && before[at - 1] ? at - 1
                            : x < size - 1 && before[at + 1] ? at + 1
                            : y > 0 && before[at - size] ? at - size
                            : y < size - 1 && before[at + size] ? at + size
                            : -1;
                        if (from < 0)
                            continue;
                        places[at] = places[from];
                        known[at] = true;
                    }
                }
            );
        }
        return places;
    }

    // Arms rest along X in the bind pose. Turned down at the shoulder, "up the limb" is Z everywhere, so
    // stripes and rain marks cross an arm the way they cross a leg.
    private static ForgePart Standing(ForgePart part)
    {
        var points = new Vector3[part.Points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var v = part.Points[i];
            float out_ = Math.Abs(v.X),
                t = Math.Clamp((out_ - 6) / 5, 0, 1),
                angle = t * t * (3 - 2 * t) * 1.4f * MathF.Sign(v.X);
            if (v.Z < 14 || t == 0)
                points[i] = v;
            else
            {
                var pivot = new Vector3(MathF.CopySign(7, v.X), 0, 26);
                points[i] = pivot + Vector3.Transform(v - pivot, Quaternion.CreateFromAxisAngle(Vector3.UnitY, angle));
            }
        }
        return part with { Points = points };
    }

    /// <summary>The surface of the plates or the gear a design wears: each slot's tile comes from the kit that
    /// fills it.</summary>
    public static (ForgeMaps Maps, Vector3[] Places) Sheet(
        ForgeSheet outfit,
        Func<byte[], (int Size, byte[] Grey)> decode
    )
    {
        const int size = 2048;
        var maps = new ForgeMaps(size) { Slot = new byte[4 * size * size] };
        foreach (var kit in outfit.Kits.OfType<ForgeKit>().Distinct())
        foreach (var (tag, side, grey) in ForgeMaps.Decode(kit.Pictures, decode))
            for (int slot = 0; slot < outfit.Kits.Length; slot++)
                if (outfit.Kits[slot] == kit)
                    maps.Take(tag, grey, side, outfit.Tiles[slot]);
        if (outfit.Kits[0]?.Pictures.GetValueOrDefault("TINT") is { } tint)
        {
            var (_, _, width, height) = outfit.Tiles[0];
            (_, maps.Tint) = decode(tint);
            if (maps.Tint.Length != 5 * width * height)
                throw new InvalidDataException("The colours of a head have an unknown size.");
        }
        for (int slot = 0; slot < outfit.Tiles.Length; slot++)
        {
            var (x, y, width, height) = outfit.Tiles[slot];
            for (int row = y; row < y + height; row++)
                Array.Fill(maps.Owner, (byte)slot, row * size + x, width);
        }
        return (
            maps,
            Places(
                size,
                outfit.Kits.Select(
                    (kit, slot) => kit?.Pieces.Where(p => p.Slot == slot).Select(p => Standing(p.Part)) ?? []
                ),
                maps.Covered = new bool[size * size]
            )
        );
    }

    /// <summary>The surface of the garment, darkened where the worn plates keep light away from it.</summary>
    public static (ForgeMaps Maps, Vector3[] Places) Garment(
        ForgeOutfit outfit,
        Func<byte[], (int Size, byte[] Grey)> decode
    )
    {
        var pictures = ForgeMaps.Decode(outfit.Suit.Pictures, decode);
        int size = pictures.First(p => p.Tag == "NRMX").Side;
        var maps = new ForgeMaps(size);
        foreach (var (tag, n, grey) in pictures)
        {
            if (n != size)
                throw new InvalidDataException("The garment pictures differ in size.");
            else
                grey.CopyTo(maps[tag], 0);
        }
        for (int slot = 0; slot < outfit.Kits.Length; slot++)
        {
            if (outfit.Kits[slot]?.Pictures.GetValueOrDefault("OVER") is not { } packed)
                continue;
            var (tile, over) = decode(packed);
            int first = slot * tile * tile;
            Parallel.For(
                0,
                size,
                y =>
                {
                    float v = Math.Clamp((y + .5f) * tile / size - .5f, 0, tile - 1.001f);
                    int j = (int)v;
                    for (int x = 0; x < size; x++)
                    {
                        float u = Math.Clamp((x + .5f) * tile / size - .5f, 0, tile - 1.001f);
                        int i = (int)u,
                            at = first + j * tile + i;
                        float a = over[at] + (over[at + 1] - over[at]) * (u - i),
                            b = over[at + tile] + (over[at + tile + 1] - over[at + tile]) * (u - i);
                        maps.Shade[y * size + x] = (byte)(maps.Shade[y * size + x] * (a + (b - a) * (v - j)) / 255);
                    }
                }
            );
        }
        // Both halves of the body share the texture; the left one says where each texel lies.
        return (maps, Places(size, [[Standing(outfit.Suit.Pieces[0].Part)]]));
    }

    // What one material looks like at one texel, in linear light.
    private struct Dab
    {
        public Vector3 Color,
            Glow;
        public float Rough,
            Metal,
            Shirt,
            Pants,
            Mark,
            Level,
            Shade,
            Depth;
        public byte Detail;

        /// <summary>This look with another one over a share of it.</summary>
        public readonly Dab With(in Dab over, float cover)
        {
            var both = this;
            both.Color = Vector3.Lerp(Color, over.Color, cover);
            both.Glow = Vector3.Lerp(Glow, over.Glow, cover);
            both.Rough += (over.Rough - Rough) * cover;
            both.Metal += (over.Metal - Metal) * cover;
            both.Shirt += (over.Shirt - Shirt) * cover;
            both.Pants += (over.Pants - Pants) * cover;
            both.Mark += (over.Mark - Mark) * cover;
            both.Level += (over.Level - Level) * cover;
            both.Shade += (over.Shade - Shade) * cover;
            both.Depth += (over.Depth - Depth) * cover;
            if (cover > .5f)
                both.Detail = over.Detail;
            return both;
        }

        /// <summary>The same place with hairs over it, covering a share of the texel.</summary>
        public readonly Dab Under(ForgeInk hair, float cover, float tone)
        {
            var both = this;
            both.Color = Vector3.Lerp(Color, hair.Color * tone, cover);
            both.Rough += (hair.Rough - Rough) * cover;
            both.Glow *= 1 - cover; // painted signs shine on the face, not through the hair
            if (cover > .5f)
                both.Detail = hair.Detail;
            return both;
        }
    }

    private static float Step(float x, float a, float b)
    {
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Paint one texture. <paramref name="inks"/> is indexed by <see cref="ForgeMaps.Owner"/>, then material.
    /// <paramref name="large"/> paints at the size of the material picture, twice that of the others, for close views:
    /// everything drawn by rule (lettering, wear, scratches) comes out twice as sharp. Its normals have two channels
    /// only, and it has no lights. <paramref name="stencils"/>: emblems and face paint.</summary>
    public static ForgePicture Paint(
        ForgeMaps maps,
        Vector3[] places,
        ForgeInk[][] inks,
        ForgeDesign d,
        bool large = false,
        CancellationToken stop = default,
        ForgeStencil? stencils = null
    )
    {
        int from = maps.Size,
            fine = maps.Slot.Length == 4 * from * from ? 2 : 1,
            scale = large ? fine : 1,
            size = from * scale;
        // Each texel looks at the materials around it with these weights, from this many before it.
        ReadOnlyMemory<int> tent =
            fine == 1 ? new[] { 1 }
            : large ? new[] { 1, 2, 1 }
            : new[] { 1, 3, 3, 1 };
        int before = fine == 1 ? 0 : 1;
        byte[] albedo = new byte[size * size * 3],
            normal = new byte[size * size * (large ? 2 : 3)],
            orm = new byte[size * size * 4],
            glow = large ? [] : new byte[size * size * 3],
            shirt = new byte[size * size],
            pants = new byte[size * size],
            marks = new byte[size * size],
            levels = new byte[size * size];
        // How far paint is worn away at each texel, for the relief of chips and scratches.
        var depth = new float[size * size];
        var glass = new bool[size * size];
        var lamps = Lamps(maps, places);
        var look = new Finish(Math.Clamp(d.Amount("Wear"), 0, 1), Marks(d), d.Pick("Pattern"));
        bool anyGlow = false,
            anyShirt = false,
            anyPants = false,
            anyMarks = false,
            anyLevels = false;
        Parallel.For(
            0,
            size,
            new ParallelOptions { CancellationToken = stop },
            y =>
            {
                Span<byte> met = stackalloc byte[32];
                Span<int> share = stackalloc int[32];
                var weigh = tent.Span;
                for (int x = 0; x < size; x++)
                {
                    int at = y * size + x,
                        kinds = 0,
                        all = 0,
                        emblem = 0,
                        mask = 0;
                    // Materials come at twice the size: where several meet around one texel, their looks are mixed,
                    // softly enough that slanted lettering has no steps.
                    for (int j = 0; j < weigh.Length; j++)
                    for (int k = 0; k < weigh.Length; k++)
                    {
                        int row = (large ? y : y * fine) + j - before,
                            column = (large ? x : x * fine) + k - before;
                        if (row < 0 || column < 0 || row >= from * fine || column >= from * fine)
                            continue;
                        int there = row * from * fine + column,
                            much = weigh[j] * weigh[k];
                        // A texel on a border holds two of them.
                        var (other, part) = maps.Beyond(there);
                        for (int half = 0; half < (part > 0 ? 2 : 1); half++)
                        {
                            byte slot = half == 0 ? maps.Slot[there] : other;
                            int i = 0;
                            while (i < kinds && met[i] != slot)
                                i++;
                            if (i == kinds)
                            {
                                met[kinds] = slot;
                                share[kinds++] = 0;
                            }
                            share[i] += much * (half == 0 ? 16 - part : part);
                        }
                        all += 16 * much;
                        if (stencils?.Emblem is { } drawn)
                            emblem += drawn[there] * much;
                        if (stencils?.Face is { } painted)
                            mask += painted[there] * much;
                    }
                    var here = scale == 1 ? new Spot(maps, places, x, y) : Spot.Between(maps, places, x, y);
                    var palette = inks[here.Owner];
                    float lamp = lamps?[(large ? y : y * fine) * from * fine + (large ? x : x * fine)] ?? 0;
                    Dab dab = default;
                    int most = 0;
                    for (int i = 0; i < kinds; i++)
                    {
                        var one = look.Dab(
                            palette[Math.Min(met[i], Materials.Length - 1)],
                            here.Place,
                            here.Stain,
                            here.Shade,
                            here.Edge,
                            here.Bulge,
                            lamp
                        );
                        if (emblem > 0 && stencils!.On(palette[Math.Min(met[i], Materials.Length - 1)]) is { } print)
                        {
                            var over = look.Dab(print, here.Place, here.Stain, here.Shade, here.Edge, here.Bulge, lamp);
                            one = one.With(over, emblem * 16f / (255f * all));
                        }
                        if (mask > 0 && met[i] == Skin)
                            one = one.With(look.Smear(one, stencils!, here.Place), mask * 16f / (255f * all));
                        if (here.Cover > .01f && met[i] == Skin)
                            one = one.Under(palette[Hair], here.Cover, here.Tone);
                        if (kinds == 1)
                        {
                            dab = one;
                            break;
                        }
                        float f = share[i] / (float)all;
                        dab.Color += one.Color * f;
                        dab.Glow += one.Glow * f;
                        dab.Rough += one.Rough * f;
                        dab.Metal += one.Metal * f;
                        dab.Shirt += one.Shirt * f;
                        dab.Pants += one.Pants * f;
                        dab.Mark += one.Mark * f;
                        dab.Level += one.Level * f;
                        dab.Shade += one.Shade * f;
                        dab.Depth += one.Depth * f;
                        if (share[i] > most)
                            (most, dab.Detail) = (share[i], one.Detail);
                    }
                    // A lamp lights up what lies around it.
                    if (lamp < 0 && palette[Lights] is { Team: not 1 } bulb)
                        dab.Glow += (dab.Color * 1.6f + new Vector3(.05f)) * bulb.Color * MathF.Exp(lamp * .13f) * .8f;
                    albedo[3 * at] = Show(dab.Color.X);
                    albedo[3 * at + 1] = Show(dab.Color.Y);
                    albedo[3 * at + 2] = Show(dab.Color.Z);
                    if (dab.Shirt > 0)
                    {
                        shirt[at] = (byte)(Math.Min(dab.Shirt, 1) * 255);
                        anyShirt = true;
                    }
                    if (dab.Pants > 0)
                    {
                        pants[at] = (byte)(Math.Min(dab.Pants, 1) * 255);
                        anyPants = true;
                    }
                    if (dab.Mark > 0)
                    {
                        marks[at] = (byte)(Math.Min(dab.Mark, 1) * 255);
                        anyMarks = true;
                    }
                    if (dab.Level > 0)
                    {
                        // By square root, for the dark tones; zero would say that the picture has no levels.
                        levels[at] = (byte)Math.Clamp(MathF.Sqrt(Math.Min(dab.Level, 1)) * 255, 8, 255);
                        anyLevels = true;
                    }
                    orm[4 * at] = (byte)(Math.Clamp(dab.Shade, 0, 1) * 255);
                    orm[4 * at + 1] = (byte)(Math.Clamp(dab.Rough, .04f, 1) * 255);
                    orm[4 * at + 2] = (byte)(Math.Clamp(dab.Metal, 0, 1) * 255);
                    orm[4 * at + 3] = (byte)Math.Min(dab.Detail * 28 + 14, 254);
                    depth[at] = dab.Depth;
                    glass[at] = dab.Detail == 8 && dab.Metal > .5f;
                    if (!large && dab.Glow != Vector3.Zero)
                    {
                        glow[3 * at] = Show(dab.Glow.X);
                        glow[3 * at + 1] = Show(dab.Glow.Y);
                        glow[3 * at + 2] = Show(dab.Glow.Z);
                        anyGlow = true;
                    }
                }
            }
        );
        Bend(maps, places, scale, depth, glass, normal);
        return new(
            size,
            albedo,
            normal,
            orm,
            anyGlow ? glow : null,
            anyShirt ? shirt : null,
            anyPants ? pants : null,
            anyMarks ? marks : null,
            anyLevels ? levels : null
        );
    }

    /// <summary>Where scratches and stains fall: elsewhere on every outfit, and at the player's choice.</summary>
    private static int Marks(ForgeDesign d)
    {
        int sum = 17;
        foreach (char c in d.Pick("Chest") + d.Pick("Helmet") + d.Pick("Suit"))
            sum = (sum * 31 + c) % 100_003;
        return sum + d.Shape.GetValueOrDefault("Seed") * 7919;
    }

    /// <summary>What the baked pictures say about one texel.</summary>
    private readonly struct Spot
    {
        public readonly Vector3 Place,
            Stain = Vector3.One;
        public readonly float Shade,
            Edge,
            Bulge,
            Cover,
            Tone = 1;
        public readonly byte Owner;

        public Spot(ForgeMaps maps, Vector3[] places, int x, int y)
        {
            int at = y * maps.Size + x;
            Place = places[at];
            Shade = maps.Shade[at] / 255f;
            Edge = (maps.Edge[at] - 128) / 127f;
            Bulge = (maps.Bulge[at] - 128) / 127f;
            Owner = maps.Owner[at];
            if (maps.Tint == null)
                return;
            Stain = maps.Stain(x, y);
            (Cover, Tone) = maps.Strand(x, y);
        }

        private Spot(in Spot a, in Spot b, float f)
        {
            Place = Vector3.Lerp(a.Place, b.Place, f);
            Stain = Vector3.Lerp(a.Stain, b.Stain, f);
            Shade = a.Shade + (b.Shade - a.Shade) * f;
            Edge = a.Edge + (b.Edge - a.Edge) * f;
            Bulge = a.Bulge + (b.Bulge - a.Bulge) * f;
            Cover = a.Cover + (b.Cover - a.Cover) * f;
            Tone = a.Tone + (b.Tone - a.Tone) * f;
            Owner = a.Owner;
        }

        /// <summary>At twice the size, between the four texels around. Neighbours in the picture that are not
        /// neighbours on the body do not count.</summary>
        public static Spot Between(ForgeMaps maps, Vector3[] places, int x, int y)
        {
            int size = maps.Size,
                i = x >> 1,
                j = y >> 1,
                right = Math.Clamp(i + 2 * (x & 1) - 1, 0, size - 1),
                under = Math.Clamp(j + 2 * (y & 1) - 1, 0, size - 1);
            var own = new Spot(maps, places, i, j);
            bool Beside(int column, int row) =>
                maps.Owner[row * size + column] == own.Owner
                && Vector3.DistanceSquared(places[row * size + column], own.Place) < .04f;
            bool across = Beside(right, j),
                along = Beside(i, under);
            var near = across ? new Spot(own, new Spot(maps, places, right, j), .25f) : own;
            if (!along)
                return near;
            var far = new Spot(maps, places, i, under);
            if (across && Beside(right, under))
                far = new Spot(far, new Spot(maps, places, right, under), .25f);
            return new Spot(near, far, .25f);
        }
    }

    private static void Bend(ForgeMaps maps, Vector3[] places, int scale, float[] depth, bool[] glass, byte[] normal)
    {
        int size = maps.Size * scale,
            channels = normal.Length / size / size;
        byte[] tiltX = scale == 1 ? maps.X : maps.FineX!,
            tiltY = scale == 1 ? maps.Y : maps.FineY!;
        int Coarse(int x, int y) => y / scale * maps.Size + x / scale;
        Parallel.For(
            0,
            size,
            y =>
            {
                for (int x = 0; x < size; x++)
                {
                    int at = y * size + x;
                    float nx,
                        ny,
                        dither = 0;
                    if (glass[at])
                    {
                        (nx, ny) = Polished(x, y);
                        dither = 1;
                    }
                    else
                    {
                        // Slope of the worn surface between neighbours that touch on the body too.
                        float Slope(int x0, int y0, int x1, int y1) =>
                            Vector3.DistanceSquared(places[Coarse(x0, y0)], places[Coarse(x1, y1)]) < .04f
                                ? (depth[y1 * size + x1] - depth[y0 * size + x0]) * scale
                                : 0;
                        nx = (tiltX[at] - 128) / 127f + Relief * Slope(Math.Max(x - 1, 0), y, Math.Min(x + 1, size - 1), y);
                        ny = (tiltY[at] - 128) / 127f + Relief * Slope(x, Math.Max(y - 1, 0), x, Math.Min(y + 1, size - 1));
                    }
                    float flat = nx * nx + ny * ny;
                    if (flat > .9f)
                    {
                        float fit = MathF.Sqrt(.9f / flat);
                        (nx, ny, flat) = (nx * fit, ny * fit, .9f);
                    }
                    // What the last bit of a mirror's normal cannot hold is spread as fine noise.
                    normal[channels * at] = (byte)(128.5f + 127 * nx + dither * (Hash(x, y, 0, 5) - .5f));
                    normal[channels * at + 1] = (byte)(128.5f + 127 * ny + dither * (Hash(x, y, 1, 5) - .5f));
                    if (channels == 3)
                        normal[3 * at + 2] = (byte)MathF.Round(128 + 127 * MathF.Sqrt(1 - flat));
                }
            }
        );

        // A mirror shows every step of a stored normal as a jag in the reflected horizon. Its normals are averaged
        // over a few texels.
        (float X, float Y) Polished(int x, int y)
        {
            int reach = 6 * scale,
                n = 0;
            float a = 0,
                b = 0;
            byte owner = maps.Owner[Coarse(x, y)];
            for (int j = Math.Max(0, y - reach); j <= Math.Min(size - 1, y + reach); j += scale)
            for (int i = Math.Max(0, x - reach); i <= Math.Min(size - 1, x + reach); i += scale)
            {
                int k = j * size + i;
                if (!glass[k] || maps.Owner[Coarse(i, j)] != owner)
                    continue;
                a += tiltX[k];
                b += tiltY[k];
                n++;
            }
            return ((a / n - 128) / 127f, (b / n - 128) / 127f);
        }
    }

    // How far lamps and glass reach around each texel of the material picture. Inside one: 0 at its rim to 1 in its
    // middle. Outside a lamp: minus the distance to it in texels, as far as its light falls. Null where there is neither.
    private static float[]? Lamps(ForgeMaps maps, Vector3[] places)
    {
        const int falls = 30;
        byte[] slot = maps.Slot;
        int side = (int)MathF.Round(MathF.Sqrt(slot.Length)),
            k = side / maps.Size;
        bool Inside(int at) => slot[at] == Lights || slot[at] == Glass;
        int Home(int at) => at / side / k * maps.Size + at % side / k;
        Vector3 Place(int at) => places[Home(at)];
        // Beside an island lies the bled edge of the next one, often of another material: that is a cut, not a rim.
        bool Seen(int at) => maps.Covered is not { } covered || covered[Home(at)];
        var lit = new List<int>();
        for (int at = 0; at < slot.Length; at++)
            if (Inside(at))
                lit.Add(at);
        if (lit.Count == 0)
            return null;
        // Neighbours in the picture that are not neighbours on the body do not count: a lamp goes on across a cut.
        IEnumerable<int> Around(int at)
        {
            int x = at % side,
                y = at / side;
            for (int j = Math.Max(0, y - 1); j <= Math.Min(side - 1, y + 1); j++)
            for (int i = Math.Max(0, x - 1); i <= Math.Min(side - 1, x + 1); i++)
            {
                int to = j * side + i;
                if (to != at && Seen(to) && Vector3.DistanceSquared(Place(at), Place(to)) < .04f)
                    yield return to;
            }
        }
        var far = new Dictionary<int, (float Far, int From)>();
        // From the rims in both directions, ring by ring; every texel remembers the point of the rim it was reached from.
        var ring = new List<int>();
        foreach (int at in lit)
            foreach (int to in Around(at).Where(to => slot[to] != slot[at]))
            {
                far.TryAdd(at, (.5f, to));
                ring.Add(at);
                if (slot[at] == Lights && !Inside(to) && far.TryAdd(to, (.5f, at)))
                    ring.Add(to);
            }
        while (ring.Count > 0)
        {
            var next = new List<int>();
            foreach (int at in ring)
            {
                var (_, from) = far[at];
                foreach (int to in Around(at))
                {
                    if (Inside(at) ? slot[to] != slot[at] : Inside(to))
                        continue;
                    float dx = to % side - from % side,
                        dy = to / side - from / side,
                        d = MathF.Sqrt(dx * dx + dy * dy) - .5f;
                    if (!Inside(to) && d > falls || far.TryGetValue(to, out var old) && old.Far <= d + .01f)
                        continue;
                    far[to] = (d, from);
                    next.Add(to);
                }
            }
            ring = next;
        }
        var result = new float[slot.Length];
        foreach (var (at, (d, _)) in far)
            if (!Inside(at))
                result[at] = -d;
        // Each lamp is measured by its own widest place.
        var seen = new HashSet<int>();
        foreach (int first in lit)
        {
            if (!seen.Add(first))
                continue;
            var one = new List<int> { first };
            for (int i = 0; i < one.Count; i++)
                foreach (int to in Around(one[i]))
                    if (slot[to] == slot[first] && seen.Add(to))
                        one.Add(to);
            float widest = Math.Max(one.Max(at => far.GetValueOrDefault(at).Far), 3);
            foreach (int at in one)
                result[at] = far.TryGetValue(at, out var d) ? d.Far / widest : 1;
        }
        return result;
    }

    // How steep the side of a chip through the paint looks.
    private const float Relief = .55f;

    private readonly struct Finish(float wear, int seed, string pattern)
    {
        /// <summary>Sprayed plates: rubbed pale along their outer corners, chipped to bare metal there, scratched.</summary>
        private (Vector3 Color, float Rough, float Metal, float Bare) Paint(
            ref Dab dab,
            Vector3 color,
            float rough,
            float metal,
            Vector3 p,
            float shade,
            float edge,
            float bulge
        )
        {
            // Water and hands leave long soft marks down a plate; broad corners bleach, hollows stay deep.
            // Fresh paint shows little of it.
            float used = .25f + 1.1f * wear,
                run = Fbm(new Vector3(p.X * 1.9f, p.Y * 1.9f, p.Z * .22f), seed + 61) - .5f;
            color *= 1 + .42f * used * run + .26f * Math.Clamp(bulge, -.8f, .8f);
            rough += .07f * run;
            // Soft stains, and grime that has crept out of the joints between plates.
            float stain = Step(Fbm(p * .75f, seed + 67), .52f, .70f),
                wash = Step(-bulge + .25f * (Noise(p * 3.1f, seed + 69) - .5f), .06f, .55f);
            color *= (1 - .16f * used * stain) * (1 - .38f * wash);
            rough += .10f * used * stain + .12f * used * wash;
            if (wear <= 0)
                return (color, rough, metal, 0);
            float light = color.X * .2126f + color.Y * .7152f + color.Z * .0722f,
                fine = Noise(p * 3.7f, seed + 7) - .5f,
                patch = Fbm(p * .55f, seed + 5) - .5f,
                along = patch * .6f + fine * .20f;
            // The outer corners of whole plates rub against the world. The lips of grooves and seams sit lower and
            // show a hair's breadth here and there; small parts are all corner and keep their paint.
            float corner = Step(bulge, .16f, .34f) * (1 - Step(bulge, .54f, .72f)),
                open = Step(shade, .30f, .60f),
                start = .54f - .24f * corner - .14f * (wear - .4f),
                rub = Step(edge + along, start, start + .10f) * open;
            var pale = Vector3.Lerp(color * 1.9f, new Vector3(1.03f, 1, .95f) * (.15f + light * .6f), .5f);
            color = Vector3.Lerp(color, pale, Math.Max(rub * (.35f + .45f * corner), .16f * Step(edge, .12f, .4f) * open));
            rough += .05f * rub;
            // Where it has rubbed longest the metal shows: small, clean-edged and bright, right on the corner.
            float chip = edge * .9f + along * 1.15f + .10f * corner - (.62f - .42f * wear) - .5f * (1 - open) - .3f * (1 - corner),
                rim = Step(chip, -.02f, .03f),
                bed = Step(chip, .05f, .10f);
            float mark = Scratch(p, seed + 31, Math.Clamp(.10f + .5f * wear + patch, 0, .85f));
            var primer = Vector3.Lerp(new(.36f, .35f, .32f), color, .25f);
            // Light paint is scuffed grey along its corners instead: a dull film, never a hole.
            float fair = Step(light, .14f, .26f),
                scuff = fair * Step(Fbm(new Vector3(p.X + .5f * p.Z, p.Y, p.Z * .45f - .3f * p.X) * 1.15f, seed + 91) + .10f * fine + .30f * Step(edge, .04f, .26f) * corner, .80f, .92f);
            color = Vector3.Lerp(color, primer, rim * (.55f - .35f * fair));
            color = Vector3.Lerp(color, color * .30f + new Vector3(.030f, .028f, .026f), scuff * .55f);
            rough += .14f * scuff;
            color = Vector3.Lerp(color, new(.27f, .275f, .285f), bed * .9f);
            float cut = Step(mark, .85f, 1.1f);
            color = Vector3.Lerp(color, Vector3.Lerp(color, primer, .72f), Math.Min(mark, 1) * .5f * (1 - bed));
            color = Vector3.Lerp(color, new(.05f, .05f, .05f), cut * .35f * (1 - bed));
            rough += (.56f - rough) * rim * .6f;
            rough += (.36f - rough) * bed;
            metal += (.92f - metal) * bed;
            dab.Depth = Math.Max(Math.Max(rim * .30f + bed * .55f, scuff * .12f), mark * .22f);
            return (color, rough, metal, Math.Max(rim, Math.Max(rub * .85f, mark * .7f)));
        }

        /// <summary>Grease paint on skin: thinner here and there, and the skin's own drawing shows through.</summary>
        public Dab Smear(in Dab skin, ForgeStencil paint, Vector3 p)
        {
            float thin = Step(Fbm(new Vector3(p.X * 2.4f, p.Y * 2.4f, p.Z * 5.5f), seed + 101), .30f, .52f),
                light = skin.Color.X * .3f + skin.Color.Y * .5f + skin.Color.Z * .2f;
            var over = skin;
            over.Color = Vector3.Lerp(skin.Color, paint.FaceColor * (.55f + 1.4f * Math.Min(light, .5f)), .62f + .32f * thin);
            over.Glow = paint.FaceColor * paint.FaceGlow;
            over.Rough = Math.Max(skin.Rough, .5f);
            over.Metal = skin.Metal * .3f;
            return over;
        }

        /// <summary>One material at one place on the body. <paramref name="edge"/> is positive on narrow ridges and
        /// negative in grooves, <paramref name="bulge"/> the same for broader shapes. On skin and eyes the first is
        /// how much duller or oilier a place is, the second how much light comes through, and
        /// <paramref name="stain"/> the variation in colour. <paramref name="lamp"/>: see <see cref="Lamps"/>.</summary>
        public Dab Dab(in ForgeInk ink, Vector3 p, Vector3 stain, float shade, float edge, float bulge, float lamp)
        {
            var dab = new Dab { Color = ink.Color, Rough = ink.Rough, Metal = ink.Metal, Detail = ink.Detail, Shade = shade };
            if (ink.Alive)
            {
                dab.Color = Vector3.Min(ink.Color * stain, new(.92f));
                dab.Rough = Math.Clamp(ink.Rough + .35f * edge, .06f, .95f);
                // Living matter is no metal: the shader reads this channel as thinness where it finds skin.
                dab.Metal = ink.Detail == 7 ? Math.Clamp(bulge, 0, 1) : 0;
                return dab;
            }
            if (ink.Glow > 0)
            {
                // Hot in the middle, deep in colour towards the rim.
                float seen = .7f + .3f * shade,
                    hot = Step(lamp, .35f, 1);
                var body = ink.Team == 1 ? new Vector3(.8f) : ink.Color;
                dab.Glow = Vector3.Lerp(body * (.22f + .6f * Step(lamp, 0, .55f)), Vector3.Lerp(body, Vector3.One, .25f), hot) * seen;
                dab.Shirt = ink.Team == 1 ? 1 : 0;
                dab.Color *= ink.Team == 1 ? 0 : .3f;
                // Lamps sit behind polished glass.
                dab.Rough = Math.Min(dab.Rough, .16f);
                return dab;
            }
            if (ink.Detail == 8 && ink.Metal > .5f)
            {
                // A mirror shows its surroundings even in a recess, or a visor would turn black under its brow.
                dab.Shade = MathF.Pow(shade, .3f);
                // Glass is seated in its frame: a dark line runs round it.
                dab.Color *= .35f + .65f * Step(lamp, 0, .22f);
                if (ink.Band == 1)
                    (dab.Mark, dab.Level) = (.5f, Level(1));
                return dab;
            }
            if (ink.Hollow)
            {
                dab.Shade = Math.Min(shade, .3f);
                return dab;
            }
            Vector3 color = ink.Cloth ? Vector3.Min(ink.Color * stain, new(.92f)) : ink.Color;
            float rough = ink.Rough,
                metal = ink.Metal,
                bare = 0;
            float ridge = Step(edge, .10f, .36f),
                groove = Step(-edge, .06f, .42f);
            float cloud = Fbm(p * .2f, seed) - .5f,
                grain = Fbm(p * 1.3f, seed + 11) - .5f;
            if (pattern != "" && (ink.Coat || ink.Cloth))
                color *= Pattern(pattern, p, seed);
            // Broad, faint drift in tone: sun, handling, uneven spraying.
            color *= 1 + (cloud * .30f + grain * .14f) * (.35f + 1.2f * wear);
            color = Vector3.Lerp(color, new Vector3(color.X * 1.06f, color.Y, color.Z * .92f), Math.Clamp(cloud * 3, -1, 1) * .5f);
            rough += cloud * .18f + grain * .10f;
            if (ink.Cloth || ink.Detail is 3 or 5)
            {
                // Soft goods fade a little where folds and rims rub, and take a shine there.
                color *= 1 + .08f * ridge + .5f * Math.Clamp(bulge, -.8f, 1);
                // Woven piping stays dull: a thin bead that shone would look like wire.
                rough = ink.Cloth
                    ? Math.Max(rough - .06f * Math.Clamp(bulge, 0, 1), .76f)
                    : Math.Max(rough + .12f * ridge - .08f * Math.Clamp(bulge, 0, 1), ink.Detail == 5 ? .5f : 0);
            }
            else if (metal > .5f)
            {
                // Blackened metal is polished bright along its corners, never in the middle of a face.
                float rub = Step(edge * (1 + (grain + cloud) * 1.5f), .10f, .4f) * (.5f + .5f * wear);
                float mark = wear > 0 ? Scratch(p, seed + 71, .35f + .4f * wear) : 0;
                rub = Math.Max(rub, mark * .7f);
                // Steel comes up grey; gold and brass keep their colour.
                float hue = Step(1 - Math.Min(color.X, Math.Min(color.Y, color.Z)) / Math.Max(Math.Max(color.X, Math.Max(color.Y, color.Z)), 1e-3f), .3f, .6f);
                var bright = Vector3.Lerp(Vector3.Max(color * 1.8f, new(.36f, .355f, .345f)), Vector3.Min(color * 1.45f, new(.95f)), hue);
                color = Vector3.Lerp(color, bright, Math.Clamp(rub, 0, 1) * .75f);
                rough -= .14f * rub;
                dab.Depth = mark * .2f;
            }
            else
                (color, rough, metal, bare) = Paint(ref dab, color, rough, metal, p, shade, edge, bulge);
            // Plates are pressed and hammered, never quite flat, so a highlight breaks up as it runs over them.
            if (!ink.Cloth && (ink.Coat || ink.Metal > .5f || ink.Detail == 0))
                dab.Depth -= (Noise(p * .55f, seed + 83) - .5f) * .8f + (Noise(p * 1.7f, seed + 87) - .5f) * .12f;
            // Dust and grease gather in grooves and wherever little light gets in; more of it near the ground.
            float low = Step(-p.Z, 8, 27);
            float dirt = groove * .95f + (1 - shade) * .4f - .10f - .3f * ridge;
            // Its rim is ragged, but clean open ground stays clean.
            dirt = Math.Clamp(dirt + grain * Math.Clamp(dirt * 3, 0, .6f), 0, 1);
            dirt *= .6f + .4f * wear;
            color = Vector3.Lerp(color, color * .35f + new Vector3(.0045f, .0045f, .0045f), dirt * .9f);
            rough += (.82f - rough) * dirt * .8f;
            metal *= 1 - .3f * dirt;
            float dust = low * (.04f + .2f * wear) * Math.Clamp(.45f + grain * 1.6f + cloud, 0, 1);
            color = Vector3.Lerp(color, new(.070f, .071f, .073f), dust);
            rough += (.88f - rough) * dust;
            metal *= 1 - .6f * dust;
            if (ink.Band != 0)
            {
                // Team paint wears like the paint it stands for: folds, dirt, patterns and rubbed edges show in it.
                float own = Vector3.Dot(color, Luma) / Math.Max(Vector3.Dot(ink.Color, Luma), .004f);
                dab.Mark = ink.Band == 1 ? .5f : 1 - .5f * bare;
                dab.Level = Level(ink.Band) * (ink.Band == 1 ? 1 : Math.Clamp(MathF.Pow(own, .8f), .12f, 1.2f));
            }
            if (ink.Team != 0)
            {
                // The game adds the player's colour times this mask, so the paint itself goes black here.
                float tone = Math.Clamp((1 - bare) * (1 - .8f * dirt) * (1 - dust) * (1 + .5f * cloud + .25f * ridge), 0, 1);
                if (ink.Team >= 3)
                    dab.Mark = ink.Team == 3 ? .5f + .5f * tone : .5f * tone;
                else
                {
                    dab.Pants = tone * .8f;
                    // What is left of the paint keeps no hue: orange under a blue team would show as purple.
                    color = Vector3.Lerp(new(Vector3.Dot(color, Luma)), color, bare) * (1 - tone);
                }
            }
            dab.Color = color;
            dab.Rough = rough;
            dab.Metal = metal;
            return dab;
        }
    }

    /// <summary>Thin straight marks: planes through random points, each seen only within a short way of its point.
    /// Returns how deep the mark is, 0 to 1.</summary>
    private static float Scratch(Vector3 p, int seed, float often)
    {
        const float cell = 3.2f;
        var q = p / cell;
        int x = (int)MathF.Floor(q.X - .5f),
            y = (int)MathF.Floor(q.Y - .5f),
            z = (int)MathF.Floor(q.Z - .5f);
        float deep = 0;
        for (int i = x; i < x + 2; i++)
        for (int j = y; j < y + 2; j++)
        for (int k = z; k < z + 2; k++)
        {
            float luck = Hash(i, j, k, seed);
            if (luck > often)
                continue;
            float a = Hash(i, j, k, seed + 1),
                b = Hash(i, j, k, seed + 2),
                c = Hash(i, j, k, seed + 3);
            var off = q - new Vector3(i + .25f + .5f * a, j + .25f + .5f * b, k + .25f + .5f * c);
            float reach = .25f + .5f * c * c,
                far = off.Length() / reach;
            if (far >= 1)
                continue;
            float turn = a * MathF.Tau,
                lift = b * 2 - 1,
                flat = MathF.Sqrt(1 - lift * lift);
            var across = new Vector3(flat * MathF.Cos(turn), flat * MathF.Sin(turn), lift);
            // Whatever scraped along left two to four lines side by side: slightly bent, thinner towards the ends.
            float line = (Vector3.Dot(off, across) + (Vector3.Dot(off, off) - .1f) * .10f) * cell;
            int lines = 2 + (int)(luck / often * 2.99f);
            for (int m = 0; m < lines; m++)
            {
                float own = Hash(i, j, k, seed + 4 + m),
                    end = far / (.45f + .55f * own);
                if (end >= 1)
                    continue;
                float d = MathF.Abs(line - m * (.06f + .10f * b) - .05f * own),
                    width = (.007f + .011f * own) * (1 - end * end);
                // At least two texels across, or a slanting line would break up into beads.
                deep = Math.Max(deep, Step(width - d, -.036f, .024f) * (1 - end) * (.6f + .9f * own));
            }
        }
        return Math.Min(deep, 1);
    }

    /// <summary>Brightness of a printed pattern at a place on the body.</summary>
    private static float Pattern(string name, Vector3 p, int seed)
    {
        // Flat patterns wrap around the body like cloth around a tube.
        float a = MathF.Atan2(p.X, -p.Y + 2) * 9,
            b = p.Z;
        switch (name)
        {
            case "Digital camo":
            {
                var q = new Vector3(MathF.Floor(p.X * 2.2f), MathF.Floor(p.Y * 2.2f), MathF.Floor(p.Z * 2.2f)) / 2.2f;
                float n = Fbm(q * .42f, seed + 41);
                return n > .58f ? 1.55f
                    : n > .47f ? 1
                    : n > .38f ? .6f
                    : .34f;
            }
            case "Woodland camo":
            {
                float n = Fbm(p * .3f, seed + 43),
                    m = Fbm(p * .34f, seed + 47);
                return n > .57f ? .42f
                    : m > .56f ? 1.6f
                    : m < .4f ? .7f
                    : 1;
            }
            case "Tiger stripe":
                return MathF.Sin(b * 1.9f + 3.2f * Fbm(p * .33f, seed + 53) * MathF.PI + p.X * .35f) > .38f ? .38f : 1;
            case "Carbon":
            {
                int i = (int)MathF.Floor(a * 5),
                    j = (int)MathF.Floor(b * 5);
                return ((i + j) & 3) < 2 ? .72f : 1.12f;
            }
            case "Herringbone":
            {
                float column = MathF.Floor(a * .9f);
                float v = (((int)column & 1) == 0 ? a : -a) + b;
                return MathF.Floor(v * 3.2f) % 2 == 0 ? .78f : 1.08f;
            }
            case "Pinstripe":
                return a * 1.4f - MathF.Floor(a * 1.4f) < .09f ? 2.2f : 1;
            case "Honeycomb":
                return Hex(a * .8f, b * .8f) ? .5f : 1;
            case "Racing stripe":
                return MathF.Abs(MathF.Abs(p.X) - .95f) < .5f ? 3.2f : 1;
            case "Splinter":
            {
                var q = new Vector3(p.X + p.Z * .6f, p.Y, p.Z - p.X * .4f) * .3f;
                float n = Cells(q, seed + 59);
                return n > .72f ? 1.6f
                    : n > .4f ? 1
                    : .5f;
            }
            default:
                return 1;
        }
    }

    private static bool Hex(float x, float y)
    {
        x -= MathF.Floor(x);
        y /= 1.732f;
        y -= MathF.Floor(y);
        y *= 1.732f;
        float Edge(float a, float b)
        {
            a = MathF.Abs(a);
            b = MathF.Abs(b);
            return Math.Max(a, a * .5f + b * .866f);
        }
        float best = Math.Min(
            Math.Min(Edge(x, y), Edge(x - 1, y)),
            Math.Min(Edge(x - .5f, y - .866f), Math.Min(Edge(x, y - 1.732f), Edge(x - 1, y - 1.732f)))
        );
        return best > .44f;
    }

    private static float Cells(Vector3 p, int seed)
    {
        int x = (int)MathF.Floor(p.X),
            y = (int)MathF.Floor(p.Y),
            z = (int)MathF.Floor(p.Z);
        float best = 9,
            value = 0;
        for (int i = -1; i <= 1; i++)
        for (int j = -1; j <= 1; j++)
        for (int k = -1; k <= 1; k++)
        {
            var q = new Vector3(
                x + i + Hash(x + i, y + j, z + k, seed),
                y + j + Hash(x + i, y + j, z + k, seed + 1),
                z + k + Hash(x + i, y + j, z + k, seed + 2)
            );
            float far = Vector3.DistanceSquared(p, q);
            if (far < best)
            {
                best = far;
                value = Hash(x + i, y + j, z + k, seed + 3);
            }
        }
        return value;
    }

    private static float Hash(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 1440662683 + seed * 1274126177);
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 0xffffff) / 16777216f;
        }
    }

    private static float Noise(Vector3 p, int seed)
    {
        int x = (int)MathF.Floor(p.X),
            y = (int)MathF.Floor(p.Y),
            z = (int)MathF.Floor(p.Z);
        float u = p.X - x,
            v = p.Y - y,
            w = p.Z - z;
        u = u * u * (3 - 2 * u);
        v = v * v * (3 - 2 * v);
        w = w * w * (3 - 2 * w);
        float Row(int j, int k)
        {
            float a = Hash(x, y + j, z + k, seed);
            return a + (Hash(x + 1, y + j, z + k, seed) - a) * u;
        }
        float low = Row(0, 0),
            high = Row(0, 1);
        low += (Row(1, 0) - low) * v;
        high += (Row(1, 1) - high) * v;
        return low + (high - low) * w;
    }

    private static float Fbm(Vector3 p, int seed) =>
        Noise(p, seed) * .54f + Noise(p * 2.03f, seed + 1) * .28f + Noise(p * 4.1f, seed + 2) * .18f;
}
