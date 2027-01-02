using System.Text.Json;
using System.Text.RegularExpressions;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

/// <summary>Only catalog IDs travel in a recipe. Imported geometry stays local to the editor.</summary>
public sealed class ForgeDesign
{
    public string Name { get; set; } = "Meridian";
    public Dictionary<string, string> Parts { get; set; } = [];
    public Dictionary<string, string> Colors { get; set; } = [];
    public Dictionary<string, int> Shape { get; set; } = [];
    public HashSet<string> Team { get; set; } = ["Accents", "Lights", "Panels"];
    public HashSet<string> Hidden { get; set; } = [];
    public HashSet<string> Locked { get; set; } = [];

    public string Pick(string slot) =>
        Hidden.Contains(slot) ? "" : Parts.GetValueOrDefault(slot, "");

    /// <summary>Paints a part of the outfit, or gives it back its own colour. Colours of a preset for single slots
    /// and materials that this key covers go, or they would hide the choice.</summary>
    public void Dye(string key, string? color)
    {
        if (ForgeLook.Covers.TryGetValue(key, out string[]? covered))
            foreach (string old in Colors.Keys.ToArray())
            {
                string last = old[(old.LastIndexOf(' ') + 1)..];
                if (last == key || covered.Contains(last))
                    Colors.Remove(old);
            }
        if (color == null)
            Colors.Remove(key);
        else
            Colors[key] = color;
    }

    public float Amount(string key) => Shape.GetValueOrDefault(key) * .01f;

    public bool Human => Pick("Body") == "human";

    public const string Prefix = "VF2-";

    public string Encode() =>
        Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));

    public ForgeDesign Copy() =>
        new()
        {
            Name = Name,
            Parts = new(Parts),
            Colors = new(Colors),
            Shape = new(Shape),
            Team = new(Team),
            Hidden = new(Hidden),
            Locked = new(Locked),
        };
}

public sealed class ForgeCatalog
{
    public static readonly string[] Physique =
    [
        "Build",
        "Weight",
        "Muscle",
        "Belly",
        "Chest",
        "Seat",
        "Height",
        "Head",
        "Hands",
        "Feet",
        "Age",
    ];
    public static readonly string[] Face =
    [
        "Nose",
        "Nose width",
        "Nose tip",
        "Eyes",
        "Lips",
        "Mouth",
        "Cheeks",
        "Jaw",
        "Chin",
        "Ears",
        "Ear tips",
    ];
    public static readonly string[] Finish =
    [
        "Width",
        "Bulk",
        "Waist",
        "Thighs",
        "Helmet size",
        "Wear",
        "Seed",
    ];
    /// <summary>Poses a character can take in front of the player, in the customiser and in its portrait.</summary>
    public static readonly string[] Stances = ["Ready", "Planted", "Coiled", "Easy", "Proud", "Exact"];
    public static readonly string[] Signals = ["Accents", "Lights", "Panels", "Whole outfit", "Badge"];

    /// <summary>The parts of an outfit a paint scheme colours, in the order of its colours.</summary>
    public static readonly string[] Schemed = ["Coat", "Trim", "Accent", "Lights", "Undersuit", "Webbing"];

    /// <summary>Colours that go together. Cloth and webbing stay dark, so that the plates stand out from them.</summary>
    public static readonly (string Name, string[] Colors)[] Schemes =
    [
        ("Arctic", ["d6d3c9", "8f959c", "b8322b", "9fe3ff", "2a2d33", "4a4d52"]),
        ("Nightfall", ["23262b", "3a3f46", "2b6f78", "4fe0e6", "1c1d20", "2a2c30"]),
        ("Woodland", ["4c5a3c", "6a5c43", "c98a1c", "b6e34a", "2b2c27", "4a4235"]),
        ("Dune", ["b89f78", "7c6a50", "a8451f", "ffb347", "37322b", "5a4d3c"]),
        ("Ember", ["2a2a2d", "4a4b50", "d2561c", "ff7a2c", "1f1f21", "33302e"]),
        ("Cobalt", ["2f5690", "a9b4c2", "e0a52a", "7fd0ff", "26282d", "3b3d42"]),
        ("Royal", ["e4dfd2", "5a2f8f", "c99a3c", "c79bff", "26242b", "4a4440"]),
        ("Crimson", ["8f1f24", "2a2b30", "d8d2c4", "ff5a4a", "1f2023", "34322f"]),
        ("Jade", ["1f6b5c", "c9c2ae", "d98a2b", "7dffcf", "242829", "4b463b"]),
        ("Black & gold", ["2b2d33", "4a4c54", "d2a24c", "ffd27a", "1d1e21", "35322d"]),
        ("Foundry", ["b8641f", "3c3f3a", "e0c04a", "ffc24a", "2f3a44", "3b3a36"]),
        ("Glacier", ["8fa9b8", "e6e8e8", "1f3f5a", "a8f0ff", "2a3138", "475058"]),
    ];

    /// <summary>What the outfit files offer: id, title and factory paint of every kit.</summary>
    public readonly Dictionary<string, ForgeKitInfo> Kits;
    public readonly Dictionary<string, List<string[]>> Items;

    /// <summary>The class of kits that are a person's head: worn in place of a helmet, made for one body.</summary>
    public const string Head = "Head";

    /// <summary>The class of kits that go on top of an outfit, one slot each.</summary>
    public const string Gear = "Gear";
    public readonly Dictionary<string, ForgeDesign> Presets = [];

    /// <summary>The characters offered to choose from: the group they are shown in and what they are.</summary>
    public readonly Dictionary<string, (string Group, string Role)> Roster = [];

    /// <summary>The preset made to be seen: pale plates that take a forced colour nearly everywhere. A choice for how
    /// other players are drawn, so it is a preset but not on the roster.</summary>
    public const string HighVis = "High-Vis";

    /// <summary>Where the wardrobe of everyday clothes starts.</summary>
    public const string Civilian = "Civilian";
    public static readonly string[] Categories =
    [
        "Roster",
        "Body",
        "Face & hair",
        "Outfit",
        "Equipment",
        "Fantasy",
        "Armor",
        "Team",
    ];
    public readonly Dictionary<string, string[]> Sections = new()
    {
        ["Body"] = ["Body", "Skin", "Moves", "Stance"],
        ["Face & hair"] = ["Iris", "Hair", "Brows", "Lashes", "Beard", "Teeth"],
        ["Outfit"] = ["Suit", "Top", "Bottom", "Shoes", "Under top", "Under bottom", "Socks"],
        ["Equipment"] =
        [
            "Hat",
            "Glasses",
            "Visor",
            "Mask",
            "Gloves",
            "Earrings",
            "Neck",
            "Wrist",
            "Belt kit",
            "Knee pads",
            "Back",
        ],
        ["Fantasy"] =
        [
            "Ear gear",
            "Horns",
            "Wings",
            "Tail",
            "Cyber arm",
            "Cyber legs",
            "Markings",
        ],
        ["Armor"] = ["Undersuit", .. ForgeKit.Slots],
        ["Team"] = ["Team coverage", .. Signals, "Badge place"],
    };

    public ForgeCatalog(VirtualFileSystem vfs)
    {
        Items = JsonSerializer.Deserialize<Dictionary<string, List<string[]>>>(
            vfs.ReadBytes("forge/wardrobe.json")
        )!;
        foreach (string slot in Items.Keys.ToArray())
            Items[slot] = [.. Items[slot].OrderBy(Spare)];
        Kits = ForgeLook.ReadKits(vfs);
        Items["Body"].Insert(0, ["male", "Male"]);
        Items["Body"].Insert(1, ["female", "Female"]);
        // A bare head only goes where a helmet would.
        foreach (string slot in ForgeKit.Slots.Append("Undersuit"))
            Items[slot] = Kits.Where(k => k.Value.Class != Gear && (k.Value.Class != Head || slot == "Helmet"))
                .OrderBy(k => k.Value.Class == Head)
                .Select(k => new[] { k.Key, k.Value.Title })
                .ToList();
        Suit("Meridian", "Assault", "meridian", "male", "");
        Suit(
            "Solstice",
            "Vanguard",
            "meridian",
            "female",
            "Loose",
            ("Coat", "c9ccd0"),
            ("Accent", "96232a"),
            ("Arms Coat", "96232a"),
            ("Waist Coat", "2a467c"),
            ("Gauntlets Coat", "2a467c"),
            ("Boots Coat", "2a467c"),
            ("Knees accent", "2a467c"),
            ("Helmet coat2", "8d9197"),
            ("print", "2b2f38"),
            ("Undersuit", "43464c"),
            ("Chest print", "c9ccd0"),
            ("nylon", "3c3e43")
        );
        Suit("Relay", "Android", "relay", "male", "Heavy", ("Coat", "c8922a"), ("coat3", "33363c"), ("Accent", "2f3339"), ("Gauntlets accent", "c8922a"), ("Lights", "ff9a2e"));
        Suit("Ranger", "Field scout", "ranger", "male", "Loose");
        Suit(
            "Pathfinder",
            "Tracker",
            "ranger",
            "female",
            "Quick",
            ("Coat", "bba993"),
            ("Accent", "d0662a"),
            ("Knees accent", "45423e"),
            ("Undersuit", "434140"),
            ("nylon", "4d4945"),
            ("Helmet suit", "8a6a4e"),
            ("Helmet coat3", "141518"),
            ("Chest print", "bba993")
        );
        Suit("Wisp", "Scout", "wisp", "female", "Quick");
        Suit("Zenith", "Interceptor", "zenith", "male", "");
        Suit("Vesper", "Duelist", "vesper", "female", "Loose");
        Suit("Regent", "Sentinel", "vesper", "male", "Heavy", ("Coat", "646873"), ("Trim", "7a1c29"), ("Accent", "d2a24c"), ("coat3", "3a3b45"));
        Suit("Cipher", "Synthetic", "cipher", "female", "Quick");
        Suit("Drifter", "Wanderer", "drifter", "male", "", ("Coat", "8f6f45"), ("Undersuit", "3b3831"), ("Trim", "7c2c21"));
        Suit(
            "Nomad",
            "Courier",
            "drifter",
            "female",
            "Quick",
            ("Coat", "4b5a5c"),
            ("Trim", "59452f"),
            ("coat3", "8d8a80"),
            ("Accent", "d9a02c"),
            ("Undersuit", "3a3732"),
            ("leather", "3a2a22")
        );
        // Lacquer and pearl: chips and streaks spoil them long before they make them look used.
        foreach (string clean in new[] { "Vesper", "Regent", "Cipher" })
            if (Presets.TryGetValue(clean, out var polished))
                polished.Shape["Wear"] = 14;
        // The suit is cut on one body each for men and women. These have a build of their own.
        Build("Relay", ("Waist", -100));
        Build("Zenith", ("Waist", -75));
        Build("Vesper", ("Waist", -85));
        Build("Cipher", ("Waist", -60));
        Build("Regent", ("Waist", -50));
        Build("Solstice", ("Waist", -90), ("Bulk", -45));
        if (Presets.TryGetValue("Solstice", out var marked))
            (marked.Parts["Badge"], marked.Parts["Badge place"]) = ("Chevrons", "All plates");
        Build("Pathfinder", ("Waist", -55), ("Bulk", -25));
        Build("Wisp", ("Waist", -35), ("Thighs", -80));
        Person("Trooper", "Infantry", "Meridian", "trooper", ("Coat", "4a5140"), ("Accent", "a8502c"), ("Chest print", "4a5140"));
        Person(
            "Veteran",
            "Marksman",
            "Ranger",
            "veteran",
            ("Coat", "6a6f76"),
            ("Chest print", "6a6f76"),
            ("Accent", "7c2f2a"),
            ("Hair", "a39c93"),
            ("Skin", "c48f78"),
            ("Iris", "7f8d8c")
        );
        Person(
            "Raider",
            "Breacher",
            "Zenith",
            "raider",
            ("Coat", "24262a"),
            ("Accent", "a3231c"),
            ("Hair", "7a2418"),
            ("Skin", "9a6a4e"),
            ("Iris", "8a6a34")
        );
        Person(
            "Scout",
            "Recon",
            "Pathfinder",
            "scout",
            ("Coat", "7f8468"),
            ("Chest print", "7f8468"),
            ("Accent", "3f6f73"),
            ("Hair", "2a1a14"),
            ("Skin", "b98462"),
            ("Iris", "5f4a2e")
        );
        Person(
            "Pilot",
            "Aviator",
            "Vesper",
            "pilot",
            ("Coat", "c9ccd0"),
            ("Trim", "27374f"),
            ("Accent", "c4572b"),
            ("Hair", "a17d4e"),
            ("Skin", "d0a088"),
            ("Iris", "6d8691")
        );
        Person(
            "Engineer",
            "Demolition",
            "Wisp",
            "engineer",
            ("Coat", "c08a2c"),
            ("Accent", "4a5056"),
            ("Hair", "1b1412"),
            ("Skin", "80543c"),
            ("Iris", "4a3222")
        );
        Person(
            "Commander",
            "Officer",
            "Vesper",
            "commander",
            ("Coat", "3f5a4c"),
            ("Trim", "2d3136"),
            ("Accent", "c29a45"),
            ("Hair", "6a6764"),
            ("Skin", "946548"),
            ("Iris", "4f3826")
        );
        Person(
            "Gunner",
            "Heavy weapons",
            "Meridian",
            "gunner",
            ("Coat", "5e241f"),
            ("Accent", "d8cfb8"),
            ("Chest print", "5e241f"),
            ("Hair", "1c1411"),
            ("Skin", "8b5c41"),
            ("Iris", "3f2b1d")
        );
        Person(
            "Smuggler",
            "Freelance",
            "Drifter",
            "smuggler",
            ("Coat", "30343a"),
            ("Trim", "6e4a28"),
            ("coat3", "71706a"),
            ("Accent", "3f7d86"),
            ("Undersuit", "57503f"),
            ("Hair", "17110e"),
            ("Skin", "c39272"),
            ("Iris", "5d4a33")
        );
        Mix(
            "Bulwark",
            "Heavy",
            "Meridian",
            [("Shoulders", "zenith"), ("Arms", "relay"), ("Knees", "relay"), ("Boots", "relay"), ("Back", "back_reactor"), ("Moves", "Heavy")],
            [("Coat", "8d8a80"), ("Accent", "c98a1c"), ("Undersuit", "3a3d40"), ("Visor", "c23a1e"), ("Chest print", "8d8a80")],
            [("Bulk", 70), ("Width", 40)],
            "Hazard",
            "Chest and shoulders"
        );
        Mix(
            "Specter",
            "Infiltrator",
            "Pathfinder",
            [
                ("Helmet", "scout"),
                ("Visor", "visor_specter"),
                ("Mask", "mask_respirator"),
                ("Shoulders", "wisp"),
                ("Arms", "cipher"),
                ("Shins", "cipher"),
                ("Boots", "cipher"),
            ],
            [
                ("Coat", "23262b"),
                ("Accent", "2b6f78"),
                ("Trim", "3a3f46"),
                ("Undersuit", "2c2e33"),
                ("Webbing", "2a2c30"),
                ("Hair", "17130f"),
                ("Skin", "b98462"),
            ]
        );
        Mix(
            "Lynx",
            "Hunter",
            "Cipher",
            [("Ear gear", "ears_lynx"), ("Tail", "tail_spine"), ("Shoulders", "vesper"), ("Shins", "vesper")],
            [("Coat", "2b2d33"), ("Trim", "d9a441"), ("Accent", "d9a441"), ("Lights", "ffb347")]
        );
        Mix(
            "Seraph",
            "Ascendant",
            "Regent",
            [("Wings", "wings_solar"), ("Moves", "Loose")],
            [("Coat", "e4dfd2"), ("Trim", "2a4f96"), ("Accent", "c99a3c"), ("coat3", "c9ccd4"), ("Lights", "ffd98a")]
        );
        Mix(
            "Harrier",
            "Raptor",
            "Zenith",
            [("Wings", "wings_kestrel"), ("Moves", "Quick")],
            [("Coat", "5a5f66"), ("Accent", "b2301f"), ("Trim", "8f9094"), ("coat3", "3a3d42"), ("Visor", "2b2d31")]
        );
        Mix(
            "Medic",
            "Rescue",
            "Nomad",
            [("Belt kit", "kit_medic")],
            [
                ("Coat", "c9c5b8"),
                ("Trim", "8e2a24"),
                ("coat3", "d6d3c9"),
                ("Accent", "b8322b"),
                ("Undersuit", "33393f"),
                ("Webbing", "3d3f42"),
                ("leather", "2c2a29"),
                ("Badge", "b8322b"),
            ],
            [],
            "Rescue",
            "Chest and shoulders"
        );
        Mix(
            "Mechanic",
            "Support",
            "Drifter",
            [("Helmet", "trooper"), ("Visor", "visor_pilot"), ("Mask", "mask_respirator"), ("Belt kit", "kit_utility"), ("Moves", "Loose")],
            [
                ("Coat", "9c5420"),
                ("Trim", "3c3f3a"),
                ("coat3", "c8a23a"),
                ("Accent", "e0c04a"),
                ("Undersuit", "35424f"),
                ("leather", "2a2320"),
                ("Skin", "7b5038"),
                ("Hair", "17110d"),
            ],
            [("Number", 42)],
            "Number",
            "Shoulders"
        );
        Mix(
            "Marshal",
            "Bounty hunter",
            "Drifter",
            [("Helmet", "ranger"), ("Back", "back_scabbard"), ("Moves", "Loose")],
            [("Coat", "6b4a30"), ("Trim", "8e2f24"), ("coat3", "3a3c40"), ("Accent", "b08a3e"), ("Undersuit", "4a4238"), ("leather", "4a3020"), ("Helmet suit", "5a2a20")]
        );
        Mix(
            "Outrider",
            "Messenger",
            "Nomad",
            [("Helmet", "wisp"), ("Back", "back_radio")],
            [("Coat", "7a3a22"), ("Trim", "2b2a28"), ("coat3", "c2b89f"), ("Accent", "2f8f8a"), ("Undersuit", "3b3a34")]
        );
        Visible();
        Add("Moves", "Quick", "Heavy", "Loose");
        Add("Stance", Stances);
        // The stencilled serial belongs to the outfit's own character; these two carry a number instead.
        foreach (var (name, number) in new[] { ("Trooper", 23), ("Gunner", 8) })
            if (Presets.TryGetValue(name, out var numbered))
                (numbered.Parts["Badge"], numbered.Shape["Number"]) = ("Number", number);
        // Side by side in the roster they should not all stand like the same person.
        foreach (
            var (stance, names) in new[]
            {
                ("Planted", "Regent Raider Gunner Bulwark"),
                ("Coiled", "Pathfinder Wisp Scout Specter Lynx Harrier"),
                ("Easy", "Ranger Solstice Nomad Veteran Engineer Smuggler Mechanic Outrider"),
                ("Ready", "Medic"),
                ("Proud", "Vesper Pilot Seraph Marshal Commander"),
                ("Exact", "Relay Cipher"),
            }
        )
        foreach (string name in names.Split(' '))
            if (Presets.TryGetValue(name, out var posed))
                posed.Parts["Stance"] = stance;
        foreach (string slot in Signals)
            Add(slot, "On");
        Add("Badge", ForgeDecal.Emblems);
        Items["Badge"][0][1] = "Delta";
        Add("Badge place", ForgeDecal.Places);
        Add(
            "Pattern",
            "Herringbone",
            "Carbon",
            "Digital camo",
            "Tiger stripe",
            "Pinstripe",
            "Honeycomb",
            "Woodland camo",
            "Splinter",
            "Racing stripe"
        );
        Items["Team coverage"] = ForgeLook.Coverages.Select(x => new[] { x.Name, x.Name }).ToList();
        Add("Finish", "Matte", "Satin", "Lacquer", "Brushed metal");
        Add("Under top", "Training", "Long sleeve", "High collar");
        Add("Under bottom", "Sprint", "Cycling", "Leggings");
        Add("Socks", "Ankle", "Crew", "High");
        Add("Cyber arm", "Left", "Right", "Both");
        Add("Cyber legs", "Left", "Right", "Both");
        Add("Markings", ForgeDecal.FacePaints);
        Add("Knee pads", "Steel", "Guard");
        Add("Earrings", "Hoops", "Studs");
        Add("Neck", "Choker", "Collar");
        Add("Wrist", "Band", "Gauntlet");
        foreach (string slot in ForgeKit.Extras)
            Items[slot] =
            [
                .. Items.GetValueOrDefault(slot, []), // everyday clothes have masks of their own
                .. Kits.Where(k => k.Value.Slot == slot).Select(k => new[] { k.Key, k.Value.Title }),
            ];
        foreach (string slot in Signals)
        foreach (ForgeDesign d in Presets.Values)
            if (d.Team.Contains(slot))
                d.Parts[slot] = "On";

        void Add(string slot, params string[] values) =>
            Items[slot] = values.Select(x => new[] { x, x }).ToList();
        void Suit(
            string name,
            string role,
            string kit,
            string body,
            string moves,
            params (string, string)[] paint
        )
        {
            if (!Kits.TryGetValue(kit, out var info) || !info.Frames.Contains(body))
                return;
            var d = new ForgeDesign
            {
                Name = name,
                Parts =
                {
                    ["Body"] = body,
                    ["Undersuit"] = kit,
                },
                Shape = { ["Wear"] = 40 },
            };
            if (moves != "")
                d.Parts["Moves"] = moves;
            foreach (string slot in ForgeKit.Slots)
                d.Parts[slot] = kit;
            foreach (var (key, color) in paint)
                d.Colors[key] = color;
            Offer(d, "Outfits", role);
        }
        // Clean, pale and broad: the player's or a forced colour covers the plates, the lights take the other one.
        void Visible()
        {
            if (!Presets.TryGetValue("Meridian", out var source))
                return;
            var d = source.Copy();
            d.Name = HighVis;
            foreach (var (key, color) in new[]
            {
                ("Coat", "f0f2f4"), ("Trim", "d4d8dc"), ("Accent", "ffffff"), ("coat3", "c4c9ce"), ("Undersuit", "8d9399"),
                ("Webbing", "6d737a"), ("Visor", "ffffff"), ("Lights", "ffffff"),
            })
                d.Colors[key] = color;
            (d.Shape["Wear"], d.Shape["Bulk"], d.Shape["Width"]) = (0, 25, 15);
            d.Parts["Finish"] = "Matte";
            d.Team.Add("Whole outfit");
            Presets.Add(d.Name, d);
        }
        void Offer(ForgeDesign d, string group, string role)
        {
            Presets.Add(d.Name, d);
            Roster.Add(d.Name, (group, role));
        }
        void Build(string name, params (string, int)[] sliders)
        {
            if (Presets.TryGetValue(name, out var d))
                foreach (var (key, amount) in sliders)
                    d.Shape[key] = amount;
        }
        // Somebody without a helmet, in an outfit of the roster.
        void Person(string name, string role, string outfit, string head, params (string, string)[] paint)
        {
            if (!Presets.TryGetValue(outfit, out var source) || !Fits(source, "Helmet", head) || !Kits.ContainsKey(head))
                return;
            var d = source.Copy();
            d.Name = name;
            d.Parts["Helmet"] = head;
            foreach (var (key, color) in paint)
                d.Dye(key, color); // the outfit's own exceptions would clash with it
            Offer(d, "Without a helmet", role);
        }
        // A trade of its own, put together from the plates and gear of several outfits.
        void Mix(
            string name,
            string role,
            string outfit,
            (string, string)[] parts,
            (string, string)[] paint,
            (string, int)[]? sliders = null,
            string badge = "",
            string place = ""
        )
        {
            if (!Presets.TryGetValue(outfit, out var source))
                return;
            var d = source.Copy();
            d.Name = name;
            d.Parts.Remove("Badge");
            d.Parts.Remove("Badge place");
            foreach (var (slot, id) in parts)
            {
                if (slot != "Moves" && (!Kits.ContainsKey(id) || !Fits(d, slot, id)))
                    return;
                Select(d, slot, id);
            }
            foreach (var (key, color) in paint)
                d.Dye(key, color);
            foreach (var (key, amount) in sliders ?? [])
                d.Shape[key] = amount;
            if (badge != "")
                d.Parts["Badge"] = badge;
            if (place != "")
                d.Parts["Badge place"] = place;
            Offer(d, "Specialists", role);
        }
        // Everyday clothes for her and for him.
        var civilian = new ForgeDesign
        {
            Name = Civilian,
            Shape = { ["Build"] = -85 },
            Parts =
            {
                ["Body"] = "human",
                ["Skin"] = "skin17",
                ["Iris"] = "eye_grey",
                ["Hair"] = "ponytail01",
                ["Lashes"] = "eyelashes01",
                ["Brows"] = "eyebrow004",
                ["Top"] = "female_casualsuit01__top",
                ["Bottom"] = "female_casualsuit01__bottom",
                ["Shoes"] = "shoes05",
                ["Socks"] = "Crew",
                ["Moves"] = "Quick",
                ["Under top"] = "Training",
                ["Under bottom"] = "Sprint",
            },
            Colors =
            {
                ["Top"] = "7a3b34",
                ["Under top"] = ForgeLook.Shirt,
                ["Under bottom"] = ForgeLook.Shorts,
            },
        };
        foreach (string slot in Signals.Where(civilian.Team.Contains))
            civilian.Parts[slot] = "On";
        civilian.Parts["Stance"] = "Easy"; // somebody in a T-shirt does not wait for a fight with empty hands
        Presets.Add(Civilian, civilian);
        _him = civilian.Copy();
        _him.Shape["Build"] = 90;
        _him.Shape["Muscle"] = 25;
        _him.Shape["Jaw"] = 30;
        foreach (
            var (slot, id) in new[]
            {
                ("Skin", "skin20"),
                ("Iris", "eye_blue"),
                ("Hair", "short04"),
                ("Top", "male_casualsuit06__top"),
                ("Bottom", "male_casualsuit06__bottom"),
                ("Shoes", "shoes06"),
            }
        )
            _him.Parts[slot] = id;
        _him.Parts.Remove("Moves");
        _him.Colors["Top"] = "56604c";
    }

    private readonly ForgeDesign _him;

    /// <summary>Everyday clothes to start with, for a man's or a woman's build.</summary>
    public ForgeDesign Everyday(bool man) => man ? _him : Presets[Civilian];

    /// <summary>Whether an item of the wardrobe is one to offer last and to leave out of a random design: a costume, or
    /// cruder than the others (tools/playerforge/wardrobe/spare.txt says why).</summary>
    public static bool Spare(string[] item) => item.Length > 2;

    /// <summary>Whether an item looks the same as another one, and is only there for designs that already wear it.</summary>
    public static bool Twin(string[] item) => item.Length > 2 && item[2] == "twin";

    /// <summary>Whether something from the wardrobe was cut for this build. All of it can be worn by everybody.</summary>
    public static bool CutFor(ForgeDesign d, string id)
    {
        bool hers = id.StartsWith("female_", StringComparison.Ordinal) || id.Contains("_female", StringComparison.Ordinal),
            his = !hers && (id.StartsWith("male_", StringComparison.Ordinal) || id.Contains("_male", StringComparison.Ordinal));
        return !d.Human || (d.Amount("Build") < 0 ? !his : !hers);
    }

    public static bool Required(string slot) =>
        slot
            is "Body"
                or "Skin"
                or "Iris"
                or "Helmet"
                or "Undersuit"
                or "Under top"
                or "Under bottom";

    /// <summary>Whether the design cannot do without something in this slot. A sculpted body has no hands or feet
    /// under its gloves and boots, and some garments were made to be seen under their own plates only.</summary>
    public bool Needs(ForgeDesign d, string slot) =>
        Required(slot)
        || !d.Human
            && (
                slot is "Gauntlets" or "Boots"
                || Kits.TryGetValue(d.Parts.GetValueOrDefault("Undersuit", ""), out var suit)
                    && suit.Needs?.Contains(slot) == true
            );

    // Puts the outfit's own piece where a design may not be without one.
    private void Complete(ForgeDesign d)
    {
        if (d.Human || !d.Parts.TryGetValue("Undersuit", out string? suit))
            return;
        foreach (string slot in ForgeKit.Slots)
            if (Needs(d, slot))
            {
                d.Hidden.Remove(slot);
                d.Parts.TryAdd(slot, suit);
            }
    }

    /// <summary>Whether this item goes with the body and helmet the design has: some kits were made for one body
    /// only, some gear for a bare face.</summary>
    public bool Fits(ForgeDesign d, string slot, string id)
    {
        if (Kits.TryGetValue(id, out var kit) && kit.Class == Gear)
            return kit.Slot == slot && (!kit.Face || d.Human || Bare(d));
        // The human wardrobe only knows the first few, as a pin and as stripes over the face.
        if (d.Human)
            return slot switch
            {
                "Badge" => Array.IndexOf(ForgeDecal.Emblems, id) < 7,
                "Markings" => Array.IndexOf(ForgeDecal.FacePaints, id) < 3,
                _ => true,
            };
        if (slot == "Undersuit" || ForgeKit.Slots.Contains(slot))
            return kit == null
                || kit.Frames.Contains(d.Parts.GetValueOrDefault("Body") == "female" ? "female" : "male");
        return !ForgeKit.Extras.Contains(slot);
    }

    /// <summary>Whether the design shows a face: then skin, hair and eyes have colours to choose.</summary>
    public bool Bare(ForgeDesign d) =>
        !d.Human && Kits.TryGetValue(d.Pick("Helmet"), out var kit) && kit.Class == Head;

    public void Select(ForgeDesign d, string slot, string id)
    {
        d.Hidden.Remove(slot);
        if (id.Length == 0)
            d.Parts.Remove(slot);
        else
        {
            if (slot == "Suit")
            {
                d.Parts.Remove("Top");
                d.Parts.Remove("Bottom");
            }
            if (slot is "Top" or "Bottom")
                d.Parts.Remove("Suit");
            if (slot is "Back" or "Wings") // both hang on the shoulder blades
                d.Parts.Remove(slot == "Back" ? "Wings" : "Back");
            if (slot is "Tail" or "Belt kit") // both sit in the small of the back
                d.Parts.Remove(slot == "Tail" ? "Belt kit" : "Tail");
            d.Parts[slot] = id;
        }
        if (slot == "Body" && id == "human")
        {
            d.Parts.TryAdd("Skin", "skin17");
            d.Parts.TryAdd("Iris", "eye_grey");
            d.Parts.TryAdd("Under top", "Training");
            d.Parts.TryAdd("Under bottom", "Sprint");
        }
        else if (slot == "Body")
        {
            string kit = d.Parts.GetValueOrDefault("Undersuit", "meridian");
            d.Parts.TryAdd("Undersuit", kit);
            d.Parts.TryAdd("Helmet", kit);
            // What was only made for the other body makes way for the outfit's own piece.
            foreach (string worn in ForgeKit.Slots.Append("Undersuit"))
                if (d.Parts.TryGetValue(worn, out string? part) && !Fits(d, worn, part))
                    d.Parts[worn] = Fits(d, worn, kit) ? kit : "meridian";
        }
        if (slot is "Body" or "Helmet")
            foreach (string extra in ForgeKit.Extras)
                if (d.Parts.TryGetValue(extra, out string? worn) && !Fits(d, extra, worn))
                    d.Parts.Remove(extra);
        if (slot == "Body")
            foreach (string print in new[] { "Badge", "Markings" })
                if (d.Parts.TryGetValue(print, out string? worn) && !Fits(d, print, worn))
                {
                    d.Parts.Remove(print);
                    d.Team.Remove(print);
                }
        if (Signals.Contains(slot))
        {
            if (id == "")
                d.Team.Remove(slot);
            else
                d.Team.Add(slot);
        }
        Complete(d);
    }

    public ForgeDesign Decode(string code)
    {
        if (code.Length > 16384 || !code.StartsWith(ForgeDesign.Prefix, StringComparison.Ordinal))
            throw new FormatException();
        var d = JsonSerializer.Deserialize<ForgeDesign>(Convert.FromBase64String(code[4..]));
        if (
            d
                is not {
                    Name.Length: > 0 and <= 24,
                    Parts: not null,
                    Shape: not null,
                    Team: not null,
                    Hidden: not null,
                    Locked: not null,
                    Colors: not null
                }
            || d.Name.Any(char.IsControl)
            || !d.Parts.TryGetValue("Body", out string? body)
            || body != "human" && !(d.Parts.ContainsKey("Undersuit") && d.Parts.ContainsKey("Helmet"))
            || d.Parts.Any(kv =>
                !Items.TryGetValue(kv.Key, out var list) || !list.Any(x => x[0] == kv.Value)
            )
            || d.Parts.Any(kv => !Fits(d, kv.Key, kv.Value))
            || d.Hidden.Any(Required)
            || d.Shape.Any(kv => kv.Value is < -100 or > 100)
            || d.Colors.Any(kv =>
                kv.Value is null || !Regex.IsMatch(kv.Value, @"\A[0-9a-fA-F]{6}\z")
            )
            || d.Team.Concat(d.Hidden).Concat(d.Locked).Any(x => x is null || !Items.ContainsKey(x))
        )
            throw new FormatException();
        Complete(d);
        return d;
    }
}
