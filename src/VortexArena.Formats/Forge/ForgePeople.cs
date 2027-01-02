using System.Text.Json;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

/// <summary>Something ready-made for a person of the everyday wardrobe: a build, a face or a set of clothes. It only names
/// items and sliders that the player can also set one by one.</summary>
/// <param name="Man">Whether it was made for the masculine frame. Both can be given to everybody.</param>
public sealed record ForgeReady(
    string Name,
    bool Man,
    Dictionary<string, string>? Parts,
    Dictionary<string, string>? Colors,
    Dictionary<string, int>? Shape
);

/// <summary>The steps of making a person: what each one covers, what is ready-made for it (<c>forge/people.json</c>),
/// and how to start it again or leave it to chance.</summary>
public sealed class ForgePeople
{
    private sealed record Contents(
        List<ForgeReady> Bodies,
        List<ForgeReady> Faces,
        List<ForgeReady> Outfits,
        List<string> KeepColor,
        Dictionary<string, string> Titles
    );

    public const string Body = "Body",
        Face = "Face",
        Hair = "Hair",
        Outfit = "Outfit",
        Gear = "Gear",
        Colors = "Colors";

    /// <summary>In the order in which a person is made.</summary>
    public static readonly string[] Steps = [Body, Face, Hair, Outfit, Gear, Colors];

    /// <summary>The everyday range of skin, light to dark. Any other color can be mixed.</summary>
    public static readonly (string Name, string Hex)[] SkinTones =
    [
        ("Porcelain", "e3b9a2"),
        ("Fair", "d6a68c"),
        ("Light", "cb987b"),
        ("Beige", "c48f78"),
        ("Honey", "c39272"),
        ("Olive", "b08a63"),
        ("Tan", "b07a58"),
        ("Bronze", "9a6a4e"),
        ("Chestnut", "80543c"),
        ("Brown", "6b4431"),
        ("Deep", "523325"),
        ("Ebony", "3b251c"),
    ];

    /// <summary>Hair as it grows, then as it is dyed.</summary>
    public static readonly (string Name, string Hex)[] HairColors =
    [
        ("Black", "17110e"),
        ("Dark brown", "2a1a14"),
        ("Brown", "46301f"),
        ("Light brown", "6b4a2f"),
        ("Auburn", "5a2414"),
        ("Red", "7a3314"),
        ("Dark blond", "8a6a3e"),
        ("Blond", "a98850"),
        ("Platinum", "b9ae98"),
        ("Grey", "6a6764"),
        ("White", "a8a49e"),
        ("Crimson", "7a1020"),
        ("Pink", "a8456e"),
        ("Violet", "4c2a72"),
        ("Blue", "1f4480"),
        ("Green", "1f5c3a"),
    ];
    private const int Grown = 11;

    /// <summary>What the eyes of the wardrobe look like from a step away.</summary>
    public static readonly (string Id, string Hex)[] Eyes =
    [
        ("eye_brown", "4a2c17"),
        ("eye_brownlight", "7d5430"),
        ("eye_green", "56713f"),
        ("eye_bluegreen", "3f7477"),
        ("eye_deepblue", "27458a"),
        ("eye_blue", "4274a8"),
        ("eye_lightblue", "7aa9cc"),
        ("eye_ice", "b3cddb"),
        ("eye_grey", "7f8a90"),
    ];

    /// <summary>Cloth that goes with everything, and a few colors to stand out.</summary>
    public static readonly string[] Cloth =
    [
        "e6e1d6", "9a9a98", "5b6068", "33373e", "1f2024", "6e5a44", "8a6f4d", "b89f78",
        "56604c", "2f4f45", "2f5690", "27374f", "7a3b34", "8f1f24", "c9702f", "c79a2e",
    ];

    /// <summary>What a slider runs between, in the player's words.</summary>
    public static (string Name, string Low, string High) Words(string slider) =>
        slider switch
        {
            "Build" => ("Frame", "Feminine", "Masculine"),
            "Weight" => ("Weight", "Light", "Heavy"),
            "Muscle" => ("Muscle", "Soft", "Strong"),
            "Height" => ("Height", "Short", "Tall"),
            "Age" => ("Age", "Young", "Old"),
            "Belly" => ("Belly", "Flat", "Round"),
            "Chest" => ("Chest", "Small", "Large"),
            "Seat" => ("Hips", "Narrow", "Wide"),
            "Head" => ("Head", "Small", "Large"),
            "Hands" => ("Hands", "Small", "Large"),
            "Feet" => ("Feet", "Small", "Large"),
            "Jaw" => ("Jaw", "Narrow", "Wide"),
            "Chin" => ("Chin", "Soft", "Strong"),
            "Cheeks" => ("Cheeks", "Hollow", "Full"),
            "Eyes" => ("Eyes", "Small", "Large"),
            "Nose" => ("Nose", "Flat", "Long"),
            "Nose width" => ("Nose width", "Narrow", "Wide"),
            "Nose tip" => ("Nose tip", "Down", "Up"),
            "Lips" => ("Lips", "Thin", "Full"),
            "Mouth" => ("Mouth", "Narrow", "Wide"),
            "Ears" => ("Ears", "Small", "Large"),
            "Ear tips" => ("Ears stand", "Close", "Out"),
            "Number" => ("Number", "", ""),
            _ => (slider, "Less", "More"),
        };

    /// <summary>The sliders a step shows at once, and those it keeps folded.</summary>
    public static (string[] Main, string[] Fine) Sliders(string step) =>
        step switch
        {
            Body => (["Build", "Weight", "Muscle", "Height", "Age"], ["Belly", "Chest", "Seat", "Head", "Hands", "Feet"]),
            Face => (["Jaw", "Chin", "Cheeks", "Eyes", "Nose", "Lips"], ["Nose width", "Nose tip", "Mouth", "Ears", "Ear tips"]),
            _ => ([], []),
        };

    public static string[] Slots(string step) =>
        step switch
        {
            Body => ["Skin", "Moves", "Stance"],
            Face => ["Iris", "Brows", "Lashes", "Teeth", "Markings"],
            Hair => ["Hair", "Beard"],
            Outfit => ["Top", "Bottom", "Suit", "Shoes", "Under top", "Under bottom", "Socks"],
            Gear =>
            [
                "Hat", "Glasses", "Visor", "Mask", "Earrings", "Neck", "Gloves", "Wrist", "Knee pads", "Belt kit", "Back",
                "Horns", "Ear gear", "Wings", "Tail", "Cyber arm", "Cyber legs",
            ],
            Colors => ["Pattern", "Finish", "Badge"],
            _ => [],
        };

    public readonly IReadOnlyList<ForgeReady> Bodies,
        Faces,
        Outfits;

    /// <summary>Hair whose picture is black in one place and bright in another: another color turns it into patches.</summary>
    public readonly IReadOnlySet<string> KeepColor;
    private readonly Dictionary<string, string> _titles;
    private readonly ForgeCatalog _catalog;

    public ForgePeople(VirtualFileSystem files, ForgeCatalog catalog)
    {
        var all = JsonSerializer.Deserialize<Contents>(files.ReadBytes("forge/people.json"))!;
        (Bodies, Faces, Outfits) = (all.Bodies, all.Faces, all.Outfits);
        KeepColor = all.KeepColor.ToHashSet();
        _titles = all.Titles;
        _catalog = catalog;
    }

    /// <summary>What to call an item of the catalog: the wardrobe's own titles are the file names of its makers.</summary>
    public string Title(string[] item) => _titles.GetValueOrDefault(item[0], item[1]);

    public IReadOnlyList<ForgeReady> Ready(string step) =>
        step switch
        {
            Body => Bodies,
            Face => Faces,
            Outfit => Outfits,
            _ => [],
        };

    public static bool Man(ForgeDesign d) => d.Amount("Build") > 0;

    // What a ready-made thing replaces. Everything else of the design stays.
    private static (string[] Slots, string[] Sliders) Covers(string step, bool shapeOnly)
    {
        var (main, fine) = Sliders(step);
        return step switch
        {
            Body => ([], [.. main.Where(s => s is not "Age"), .. fine]),
            Face => (shapeOnly ? [] : ["Skin", "Iris", "Brows", "Lashes", "Hair", "Beard"], [.. main, .. fine, .. shapeOnly ? Array.Empty<string>() : ["Age"]]),
            // Gear that the set names comes with it; what the player put on for themselves stays.
            Outfit => (["Top", "Bottom", "Suit", "Shoes"], []),
            _ => ([], []),
        };
    }

    /// <summary>Gives the person a ready-made build, face or outfit. Locked slots keep what they have.</summary>
    /// <param name="shapeOnly">Of a face only its form, not its skin, eyes and hair.</param>
    public void Wear(ForgeDesign d, string step, ForgeReady ready, bool shapeOnly = false)
    {
        var (slots, sliders) = Covers(step, shapeOnly);
        foreach (string key in sliders)
        {
            d.Shape.Remove(key);
            if (ready.Shape?.TryGetValue(key, out int amount) == true)
                d.Shape[key] = amount;
        }
        if (step == Outfit)
        {
            // What an earlier set brought along goes with it.
            foreach (var other in Outfits)
                if (other != ready && Wears(d, step, other))
                    slots = [.. slots, .. other.Parts!.Keys.Except(slots)];
            slots = [.. slots, .. ready.Parts!.Keys.Except(slots)];
            // A suit and a top exclude each other: one that is locked keeps the other away.
            if (d.Locked.Contains("Suit") && d.Pick("Suit") != "")
                slots = [.. slots.Except(["Top", "Bottom"])];
            if (d.Locked.Contains("Top") && d.Pick("Top") != "" || d.Locked.Contains("Bottom") && d.Pick("Bottom") != "")
                slots = [.. slots.Except(["Suit"])];
        }
        foreach (string slot in slots.Where(s => !d.Locked.Contains(s)))
        {
            string id = ready.Parts?.GetValueOrDefault(slot, "") ?? "";
            if (id == "" && _catalog.Needs(d, slot))
                continue;
            if (id != "" || d.Parts.ContainsKey(slot))
                _catalog.Select(d, slot, id);
            d.Dye(slot, ready.Colors?.GetValueOrDefault(slot));
        }
    }

    /// <summary>Whether the person has just this, as it was made.</summary>
    public bool Wears(ForgeDesign d, string step, ForgeReady ready, bool shapeOnly = false)
    {
        var (slots, sliders) = Covers(step, shapeOnly);
        return sliders.All(k => d.Shape.GetValueOrDefault(k) == (ready.Shape?.GetValueOrDefault(k) ?? 0))
            && slots.Union(shapeOnly ? [] : ready.Parts?.Keys.ToArray() ?? [])
                .All(s => d.Parts.GetValueOrDefault(s, "") == (ready.Parts?.GetValueOrDefault(s, "") ?? ""));
    }

    /// <summary>Changes between the feminine and the masculine frame. Skin of the same age and origin and everyday clothes
    /// of the other cut follow; what fits both stays.</summary>
    public void Frame(ForgeDesign d, bool man)
    {
        if (Man(d) == man)
            return;
        var (was, now) = (_catalog.Everyday(!man), _catalog.Everyday(man));
        int build = Math.Abs(d.Shape.GetValueOrDefault("Build"));
        d.Shape["Build"] = (build < 40 ? 85 : build) * (man ? 1 : -1);
        foreach (string key in new[] { "Muscle", "Jaw" })
            d.Shape[key] = Math.Clamp(d.Shape.GetValueOrDefault(key) + now.Shape.GetValueOrDefault(key) - was.Shape.GetValueOrDefault(key), -100, 100);
        if (!d.Locked.Contains("Skin") && Twin(d.Pick("Skin")) is { } skin)
            d.Parts["Skin"] = skin;
        if (!man && !d.Locked.Contains("Beard"))
            _catalog.Select(d, "Beard", "");
        foreach (string slot in new[] { "Hair", "Top", "Bottom", "Suit", "Shoes" })
        {
            string id = d.Pick(slot);
            if (id == "" || d.Locked.Contains(slot) || (id != was.Pick(slot) && ForgeCatalog.CutFor(d, id)))
                continue;
            if (slot == "Suit")
                foreach (string half in new[] { "Top", "Bottom" })
                {
                    _catalog.Select(d, half, now.Pick(half));
                    d.Dye(half, now.Colors.GetValueOrDefault(half));
                }
            else
            {
                _catalog.Select(d, slot, now.Pick(slot));
                if (slot != "Hair")
                    d.Dye(slot, now.Colors.GetValueOrDefault(slot));
            }
        }
    }

    // "Young Asian Female" and "Young Asian Male" are one skin on two people.
    private string? Twin(string skin)
    {
        string title = _catalog.Items["Skin"].FirstOrDefault(s => s[0] == skin)?[1] ?? "";
        string other = title.EndsWith(" Female", StringComparison.Ordinal) ? title[..^7] + " Male"
            : title.EndsWith(" Male", StringComparison.Ordinal) ? title[..^5] + " Female"
            : "";
        return _catalog.Items["Skin"].FirstOrDefault(s => s[1] == other)?[0];
    }

    /// <summary>Whether a skin was painted for this frame.</summary>
    public bool SkinFor(bool man, string[] skin) => skin[1].EndsWith(man ? " Male" : " Female", StringComparison.Ordinal);

    /// <summary>Starts a step again from the everyday person. Locked slots stay.</summary>
    public void Reset(ForgeDesign d, string step)
    {
        var baseline = _catalog.Everyday(Man(d));
        var (main, fine) = Sliders(step);
        foreach (string key in main.Concat(fine))
            if (baseline.Shape.TryGetValue(key, out int amount))
                d.Shape[key] = amount;
            else
                d.Shape.Remove(key);
        foreach (string slot in Slots(step).Where(s => !d.Locked.Contains(s)))
        {
            // Putting nothing on must not take the other half off.
            string id = baseline.Pick(slot);
            if (id == "" ? d.Parts.ContainsKey(slot) : d.Pick(slot) != id)
                _catalog.Select(d, slot, id);
            d.Dye(slot, baseline.Colors.GetValueOrDefault(slot));
        }
        if (step != Colors)
            return;
        foreach (string key in d.Colors.Keys.ToArray())
            if (!d.Locked.Contains(key))
                d.Dye(key, baseline.Colors.GetValueOrDefault(key));
        d.Team = [.. baseline.Team.Union(d.Team.Where(d.Locked.Contains))];
        foreach (string signal in ForgeCatalog.Signals.Where(s => s != "Badge" && !d.Locked.Contains(s)))
            _catalog.Select(d, signal, baseline.Team.Contains(signal) ? "On" : "");
        d.Hidden.RemoveWhere(s => !d.Locked.Contains(s));
    }

    /// <summary>Somebody else altogether, except for the name and what is locked. Most carry no gear.</summary>
    public void Randomize(ForgeDesign d, Random rng)
    {
        Frame(d, rng.Next(2) == 0);
        foreach (string step in new[] { Body, Face, Hair, Outfit })
            Randomize(d, step, rng);
        if (rng.Next(3) == 0)
            Randomize(d, Gear, rng);
        else
            foreach (string slot in Slots(Gear).Where(s => d.Parts.ContainsKey(s) && !d.Locked.Contains(s)))
                _catalog.Select(d, slot, "");
    }

    /// <summary>Leaves one step to chance, within what goes together. Locked slots stay.</summary>
    public void Randomize(ForgeDesign d, string step, Random rng)
    {
        bool man = Man(d);
        T Any<T>(IReadOnlyList<T> from) => from[rng.Next(from.Count)];
        bool Free(string slot) => !d.Locked.Contains(slot);
        void Play(string key, int by) => d.Shape[key] = Math.Clamp(d.Shape.GetValueOrDefault(key) + rng.Next(-by, by + 1), -100, 100);
        void Put(string slot, string id)
        {
            if (id == "" ? d.Parts.ContainsKey(slot) : true)
                _catalog.Select(d, slot, id);
        }
        string Choose(string slot)
        {
            var good = _catalog
                .Items[slot]
                .Where(o => _catalog.Fits(d, slot, o[0]) && !ForgeCatalog.Spare(o) && ForgeCatalog.CutFor(d, o[0]))
                .ToList();
            return good.Count > 0 ? Any(good)[0] : "";
        }
        switch (step)
        {
            case Body:
                Wear(d, Body, Any(Bodies.Where(b => b.Man == man).ToList()));
                foreach (string key in Covers(Body, false).Sliders)
                    Play(key, key is "Build" ? 6 : key is "Head" or "Hands" or "Feet" ? 10 : 15);
                Play("Height", 45);
                d.Shape["Build"] = Math.Abs(d.Shape["Build"]) * (man ? 1 : -1);
                foreach (string slot in new[] { "Moves", "Stance" })
                    if (Free(slot))
                        Put(slot, rng.Next(3) == 0 ? "" : Choose(slot));
                break;
            case Face:
                // The form lies between two faces that look right, so it does too.
                var kin = Faces.Where(f => f.Man == man).ToList();
                var (one, two) = (Any(kin), Any(kin));
                float share = rng.NextSingle();
                foreach (string key in Covers(Face, true).Sliders)
                {
                    float a = one.Shape?.GetValueOrDefault(key) ?? 0,
                        b = two.Shape?.GetValueOrDefault(key) ?? 0;
                    d.Shape[key] = (int)(a + (b - a) * share);
                    Play(key, 14);
                }
                // Skin comes with its color and the age that is painted into it.
                if (Free("Skin"))
                {
                    d.Parts["Skin"] = one.Parts!["Skin"];
                    d.Dye("Skin", one.Colors?.GetValueOrDefault("Skin"));
                    d.Shape["Age"] = one.Shape?.GetValueOrDefault("Age") ?? 0;
                }
                foreach (string slot in new[] { "Iris", "Brows", "Lashes" })
                    if (Free(slot))
                    {
                        Put(slot, slot == "Lashes" && man ? "" : Choose(slot));
                        d.Dye(slot, null);
                    }
                break;
            case Hair:
                if (Free("Hair"))
                {
                    var styles = _catalog.Items["Hair"].Where(o => !ForgeCatalog.Spare(o) && (!man || Faces.Any(f => f.Man && f.Parts!.GetValueOrDefault("Hair") == o[0]))).ToList();
                    Put("Hair", Any(styles)[0]);
                    d.Dye("Hair", KeepColor.Contains(d.Pick("Hair")) ? null : Any(HairColors.Take(rng.Next(5) == 0 ? HairColors.Length : Grown).ToList()).Hex);
                }
                if (Free("Beard"))
                {
                    Put("Beard", man && rng.Next(5) < 2 ? Choose("Beard") : "");
                    d.Dye("Beard", null);
                }
                break;
            case Outfit:
                // Now and then a set as it is; mostly pieces of two that were made to go with much.
                Wear(d, Outfit, Any(Outfits.Where(o => o.Man == man).ToList()));
                if (rng.Next(4) > 0)
                    foreach (string slot in new[] { "Top", "Bottom", "Shoes" })
                        if (Free(slot) && (slot == "Shoes" || d.Pick("Suit") == "") && rng.Next(2) == 0)
                            Put(slot, Choose(slot));
                foreach (string slot in new[] { "Top", "Bottom", "Suit" })
                    if (Free(slot) && d.Pick(slot) != "")
                        d.Dye(slot, rng.Next(3) == 0 ? null : Any(Cloth));
                break;
            case Gear:
                foreach (string slot in Slots(Gear).Where(Free))
                    Put(slot, "");
                foreach (string slot in Slots(Gear).Where(s => Free(s) && s is not ("Horns" or "Ear gear" or "Wings" or "Tail")).OrderBy(_ => rng.Next()).Take(rng.Next(1, 5)))
                    if (!(slot is "Glasses" or "Visor" or "Mask" && (d.Pick("Glasses") + d.Pick("Visor") + d.Pick("Mask")) != ""))
                        Put(slot, Choose(slot));
                break;
            case Colors:
                foreach (string slot in new[] { "Top", "Bottom", "Suit", "Shoes", "Gloves", "Hat" })
                    if (Free(slot) && d.Pick(slot) != "")
                        d.Dye(slot, Any(slot is "Top" or "Suit" ? Cloth : Cloth.Take(10).ToArray()));
                if (Free("Pattern"))
                    Put("Pattern", rng.Next(4) == 0 ? Choose("Pattern") : "");
                if (Free("Finish"))
                    Put("Finish", rng.Next(4) == 0 ? Choose("Finish") : "");
                break;
        }
    }
}
