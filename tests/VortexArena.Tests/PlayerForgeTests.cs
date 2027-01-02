using System.Numerics;
using VortexArena.Common.Math;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public class PlayerForgeTests
{
    private static VirtualFileSystem Files()
    {
        var vfs = new VirtualFileSystem();
        Assert.True(vfs.Mount(Path.Combine(TestPaths.Data, "core.pk3dir")));
        return vfs;
    }

    [Fact]
    public void AllPresetsAndWardrobeEntriesAreBoundToTheCombatRig()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        foreach (var d in catalog.Presets.Values)
        {
            if (catalog.Roster.ContainsKey(d.Name))
                Assert.True(
                    files.Exists(
                        "forge/portraits/" + d.Name.ToLowerInvariant().Replace(' ', '_') + ".webp"
                    ),
                    d.Name
                );
            var copy = catalog.Decode(d.Encode());
            var layers = forge.Dress(copy);
            var mesh = forge.Assemble(layers, l => l.Texture);
            Assert.All(mesh.Positions, p =>
                Assert.True(float.IsFinite(p.LengthSquared()) && p.Length() < 100, d.Name + " " + p)
            );
            Assert.All(mesh.Normals!, p => Assert.InRange(p.Length(), .999f, 1.001f));
            Assert.All(mesh.Tangents!, p => Assert.True(float.IsFinite(p.Length())));
            foreach (string side in new[] { "_L", "_R" })
            foreach (string joint in new[] { "foot", "lowerleg", "toe" })
                Assert.Contains(
                    (byte)Array.FindIndex(mesh.Joints, b => b.Name == joint + side),
                    mesh.BlendIndexes!
                );
        }
        var assets = System.Text.Json.JsonSerializer.Deserialize<
            Dictionary<string, List<string[]>>
        >(files.ReadBytes("forge/wardrobe.json"))!;
        foreach (var (slot, items) in assets)
        foreach (var item in items)
        {
            string id = item[0];
            if (slot != "Body")
                Assert.True(files.Exists($"forge/{id.Split("__")[0]}.webp"), id);
            if (slot is "Skin" or "Iris")
                continue;
            var p = ForgePart.Read(files.ReadBytes($"forge/{id}.vxp"), forge.Rig.Joints.Length);
            Assert.NotEmpty(p.Faces);
            Assert.All(p.Weights.Chunk(4), w => Assert.Equal(255, w.Sum(b => (int)b)));
        }
    }

    [Fact]
    public void ArmourPiecesComeOffOneByOneAndGiveTheClothBack()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        Assert.Contains("meridian", catalog.Kits.Keys);
        foreach (var d in catalog.Presets.Values.Where(d => !d.Human))
        {
            var full = forge.Dress(d);
            Assert.Equal(
                ForgeKit.Slots.Where(slot => d.Pick(slot) != "").Append("Undersuit").Order(),
                full.Select(l => l.Slot).Except(ForgeKit.Extras).Distinct().Order()
            );
            int cloth = Cloth(full);
            foreach (string slot in ForgeKit.Slots)
            {
                var bare = d.Copy();
                bare.Parts.Remove(slot);
                var layers = forge.Dress(bare);
                Assert.DoesNotContain(layers, l => l.Slot == slot);
                Assert.True(Cloth(layers) >= cloth, d.Name + " " + slot);
            }
            var none = d.Copy();
            foreach (string slot in ForgeKit.Slots)
                none.Parts.Remove(slot);
            Assert.True(Cloth(forge.Dress(none)) > cloth, d.Name);
        }

        static int Cloth(List<ForgeLayer> layers) =>
            layers.Where(l => l.Slot == "Undersuit").Sum(l => l.Part.Faces.Length);
    }

    [Fact]
    public void OutfitFilesHoldWhatTheShaderAndTheRigNeed()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        int joints = new ForgeMesh(files).Rig.Joints.Length;
        foreach (var (id, info) in catalog.Kits)
        {
            Assert.All(info.Look.Keys, m => Assert.Contains(m, ForgeLook.Materials));
            if (info.Class == ForgeCatalog.Gear)
            {
                // Gear has a page of its own, one file for both bodies and a place where it rests on an outfit.
                Assert.Equal(["male", "female"], info.Frames);
                Assert.NotEmpty(info.Seats!);
                var gear = ForgeKit.Read(Open(id), joints, Open);
                Assert.NotEmpty(gear.Pieces);
                Assert.All(ForgeMaps.Tags, tag => Assert.Contains(tag, gear.Pictures.Keys));
                Assert.All(gear.Pieces, p => Assert.Equal(info.Slot, ForgeKit.Extras[p.Slot]));
                Assert.All(gear.Pieces, p => InTile(p, ForgeKit.ExtraTiles[p.Slot]));
                continue;
            }
            foreach (string frame in info.Frames)
            {
                string name = $"forge/{id}_{frame[0]}";
                var armour = ForgeKit.Read(files.ReadBytes(name + ".vfk"), joints, Open);
                // A bare head is worn over another kit's suit and brings the colours of its skin and hair.
                bool head = info.Class == ForgeCatalog.Head;
                if (head)
                {
                    Assert.Contains("TINT", armour.Pictures.Keys);
                    Assert.All(armour.Pieces, p => Assert.Equal("Helmet", ForgeKit.Slots[p.Slot]));
                }
                var suit = ForgeKit.Read(
                    files.ReadBytes((head ? $"forge/meridian_{frame[0]}" : name) + "_suit.vfk"),
                    joints,
                    Open
                );
                Assert.All(ForgeMaps.Tags, tag => Assert.Contains(tag, armour.Pictures.Keys));
                Assert.All(ForgeMaps.Tags, tag => Assert.Contains(tag, suit.Pictures.Keys));
                Assert.Equal(joints, suit.Pose.Length);
                int vertices = suit.Pieces.Sum(p => p.Part.Points.Length);
                Assert.Equal(vertices, armour.Cover.Length);
                Assert.All(armour.Grip.SelectMany(g => g), h => Assert.True(h.Vertex < vertices));
                // Every plate paints only its own slot's rectangle, so that kits can be mixed.
                Assert.All(armour.Pieces, p => InTile(p, ForgeKit.Tiles[p.Slot]));
            }
        }

        static void InTile(ForgePiece piece, (int X, int Y, int Width, int Height) tile)
        {
            Assert.All(piece.Part.Uv, uv =>
            {
                Assert.InRange(uv.X * 2048, tile.X, tile.X + tile.Width);
                Assert.InRange(uv.Y * 2048, tile.Y, tile.Y + tile.Height);
            });
            Assert.All(piece.Part.Weights.Chunk(4), v => Assert.Equal(255, v.Sum(b => (int)b)));
            Assert.Equal(2, piece.Part.Coarse.Length);
        }
        byte[] Open(string name) => files.ReadBytes($"forge/{name}.vfk");
        byte[] damaged = files.ReadBytes("forge/meridian_m.vfk")[..5000];
        Assert.Throws<InvalidDataException>(() => ForgeKit.Read(damaged, joints));
        Assert.Throws<InvalidDataException>(() => ForgeKit.Read("no outfit"u8.ToArray(), joints));
    }

    [Fact]
    public void ArmourMountsKeepTheirShapeThroughClipsBlendsAndAim()
    {
        using var files = Files();
        var rig = new ForgeMesh(files).Rig;
        byte[] Open(string name) => files.ReadBytes($"forge/{name}.vfk");
        int Bone(string name) => Array.FindIndex(rig.Joints, j => j.Name == name);
        // Every plate over the waist hangs on one joint, and each on the one that its place between hips and chest asks for.
        var plates = new Dictionary<string, string[]>
        {
            ["meridian"] = ["abdomen_0", "abdomen_1", "abdomen_2", "abdomen_3"],
            ["ranger"] = ["abdomen_plate"],
            ["relay"] = ["abdomen_0", "abdomen_1", "abdomen_2"],
            ["zenith"] = ["abdomen_plate", "abdomen_tail", "abdomen_lame0", "abdomen_lame1", "abdomen_lame2", "abdomen_foot", "abdomen_rib0", "abdomen_tie"],
            ["vesper"] = ["abdomen_lame0", "abdomen_lame1", "abdomen_spear", "abdomen_bone"],
            ["cipher"] = ["abdomen_front0", "abdomen_front1", "abdomen_front2", "abdomen_lame0", "abdomen_lame1", "abdomen_lame2", "abdomen_claw"],
            ["wisp"] = ["abdomen_lame0", "abdomen_lame1", "abdomen_lame2", "abdomen_ram0_L", "abdomen_ram0_R", "abdomen_ram1_L", "abdomen_ram1_R"],
        };
        var mounts = new HashSet<int>();
        int cores = 0;
        foreach (var (outfit, names) in plates)
        {
            string[] bodies = [.. new[] { outfit + "_m", outfit + "_f" }.Where(id => files.Exists($"forge/{id}.vfk"))];
            Assert.NotEmpty(bodies);
            foreach (string id in bodies)
            {
                var pieces = ForgeKit.Read(Open(id), rig.Joints.Length, Open).Pieces;
                foreach (string name in names)
                {
                    var part = Assert.Single(pieces, p => p.Name == name).Part;
                    int bone = part.Bones[0];
                    Assert.Matches("^(spine|strut)", rig.Joints[bone].Name);
                    mounts.Add(bone + 1);
                    for (int i = 0; i < part.Points.Length; i++)
                        Assert.True(part.Bones[4 * i] == bone && part.Weights[4 * i] == 255, $"{id}: {name} bends");
                }
                // What is left of the middle is rubber and leather, which bends all the way from the hips to the chest.
                foreach (var soft in pieces.Where(p => p.Name == "abdomen"))
                {
                    cores++;
                    Assert.True(soft.Part.Bones.Where((_, i) => soft.Part.Weights[i] > 0).Distinct().Count() > 4, id);
                }
            }
        }
        Assert.True(cores > 0);
        foreach (string name in new[] { "spine_high", "spine_chest", "spine_upper", "spine_middle", "spine_low", "spine_base", "strut_front_L", "strut_front_R", "strut_back_L", "strut_back_R" })
        {
            Assert.True(Bone(name) >= 0, name);
            mounts.Add(Bone(name) + 1);
        }
        var model = new IqmSkeletalModel(rig);
        var mgr = new SkeletonManager();
        var info = ModelInfoParser.Parse(files.ReadText(ForgeMesh.Donor + "_0.txt"));
        var cfg = PlayerSkeletonConfig.FromModelInfo(info, mgr, mgr.Create(model));
        var player = new PlayerSkeleton(mgr, model, cfg);
        for (int i = 0; i < rig.Frames.Length; i++)
        {
            var clip = new SkeletonAnim(i);
            player.FromLayers(clip, clip, 0, i < 56);
            Check();
            var upper = new SkeletonAnim(i, (i + 1) % rig.Frames.Length, lerp: .5f);
            player.FromLayers(new SkeletonAnim(400 + i % 20), upper, i % 2 == 0 ? 90 : -90, false, new Vector3(6, 0, -8));
            Check();
        }
        void Check()
        {
            foreach (int bone in mounts)
            {
                var m = player.GetBoneAbs(bone);
                Assert.InRange(m.Fwd.LengthSquared(), .999f, 1.001f);
                Assert.InRange(m.Left.LengthSquared(), .999f, 1.001f);
                Assert.InRange(m.Up.LengthSquared(), .999f, 1.001f);
                Assert.InRange(Vector3.Dot(Vector3.Cross(m.Fwd, m.Left), m.Up), .999f, 1.001f);
                Assert.True(float.IsFinite(m.Origin.LengthSquared()));
            }
        }
    }

    [Fact]
    public void TheGamePlacesMountsWhereTheClipsHaveThem()
    {
        // Clips carry the mounts as kit/torso.py worked them out. In poses made in code PlayerMounts does it, from the
        // same table; if one of the two changes alone, plates jump when a character starts to fall.
        using var files = Files();
        var rig = new ForgeMesh(files).Rig;
        var model = new IqmSkeletalModel(rig);
        var mounts = PlayerMounts.Of(model);
        Assert.Equal(4, mounts.Struts.Length);
        Assert.True(mounts.Hinges.Length >= 6);
        var bones = mounts.Hinges.Select(m => m.Bone).Concat(mounts.Struts.Select(s => s.Bone)).ToArray();
        var pose = new BoneMatrix[model.BoneCount];
        for (int f = 0; f < rig.Frames.Length; f += 3)
        {
            for (int b = 0; b < pose.Length; b++)
            {
                var local = model.FrameRelative(f, b);
                pose[b] = model.BoneParent(b) < 0 ? local : BoneMatrix.Concat(pose[model.BoneParent(b)], local);
            }
            var baked = pose.ToArray();
            mounts.Follow(pose);
            foreach (int b in bones)
            {
                string where = $"frame {f}, {model.BoneName(b)}";
                Assert.True((pose[b].Origin - baked[b].Origin).Length() < .05f, where);
                Assert.True(Vector3.Dot(pose[b].Up, baked[b].Up) > .999f && Vector3.Dot(pose[b].Fwd, baked[b].Fwd) > .999f, where);
            }
        }
    }

    [Fact]
    public void RefittedOutfitsKeepTheLayoutOfThePicturesTheyBorrow()
    {
        // An outfit made for the other body has no pictures of its own (kit/refit.py). When the first one is baked
        // again without a new refit, the colours land in the wrong places and the armour looks like torn camouflage.
        using var files = Files();
        int joints = new ForgeMesh(files).Rig.Joints.Length;
        var kits = new ForgeCatalog(files)
            .Kits.Where(k => k.Value.Frames.Length == 2 && k.Value.Class != ForgeCatalog.Gear)
            .Select(k => k.Key).ToArray();
        Assert.NotEmpty(kits);
        foreach (string id in kits)
        foreach (string part in new[] { "", "_suit" })
        {
            var man = Layout($"{id}_m{part}");
            var woman = Layout($"{id}_f{part}");
            Assert.Equal(man.Keys.Order(), woman.Keys.Order());
            Assert.All(man, p => Assert.True(p.Value.SequenceEqual(woman[p.Key]), $"{id}{part}: refit {p.Key}"));
        }

        Dictionary<string, System.Numerics.Vector2[]> Layout(string name) =>
            ForgeKit.Read(Open(name), joints, Open).Pieces.ToDictionary(p => p.Name, p => p.Part.Uv[..Outer(p.Part)]);
        // Each body has its own lining (kit/lining.py): vertices at the end that repeat earlier ones facing the other way.
        static int Outer(ForgePart part)
        {
            var first = new Dictionary<(Vector3, System.Numerics.Vector2, Vector3), int>();
            for (int i = 0; i < part.Points.Length; i++)
                first.TryAdd((part.Points[i], part.Uv[i], Vector3.Zero - part.Normals[i]), i);
            int n = part.Points.Length;
            while (n > 0 && first.TryGetValue((part.Points[n - 1], part.Uv[n - 1], part.Normals[n - 1]), out int twin) && twin < n - 1)
                n--;
            return n;
        }
        byte[] Open(string name) => files.ReadBytes($"forge/{name}.vfk");
    }

    [Fact]
    public void NoOutfitGoesWithoutHandsFeetOrThePlatesItsGarmentNeeds()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        foreach (string suit in catalog.Items["Undersuit"].Select(i => i[0]))
        foreach (string frame in catalog.Kits[suit].Frames)
        {
            var d = catalog.Presets["Meridian"].Copy();
            d.Parts["Body"] = frame;
            foreach (string slot in ForgeKit.Slots.Append("Undersuit"))
                d.Parts[slot] = suit;
            foreach (string slot in ForgeKit.Slots.Where(s => !ForgeCatalog.Required(s)))
                catalog.Select(d, slot, "");
            var worn = ForgeKit.Slots.Where(s => d.Pick(s) != "").ToArray();
            Assert.Equal(ForgeKit.Slots.Where(s => catalog.Needs(d, s)), worn);
            Assert.Contains("Boots", worn);
            Assert.Contains("Gauntlets", worn);
            Assert.Equal(worn.Append("Undersuit").Order(), forge.Dress(d).Select(l => l.Slot).Distinct().Order());
            // A recipe from elsewhere gets back what it lacks.
            d.Parts.Remove("Boots");
            d.Hidden.Add("Gauntlets");
            var copy = catalog.Decode(d.Encode());
            Assert.Equal(suit, copy.Pick("Boots"));
            Assert.Equal(suit, copy.Pick("Gauntlets"));
        }
    }

    [Fact]
    public void BareHeadsFitOneBodyAndComeWithColoursToChoose()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var heads = catalog.Kits.Where(k => k.Value.Class == ForgeCatalog.Head).Select(k => k.Key).ToArray();
        Assert.NotEmpty(heads);
        foreach (string slot in ForgeKit.Slots.Where(s => s != "Helmet"))
            Assert.DoesNotContain(catalog.Items[slot], i => heads.Contains(i[0]));
        foreach (string id in heads)
        {
            var d = catalog.Presets.Values.First(p => p.Pick("Helmet") == id);
            Assert.True(catalog.Bare(d), d.Name);
            Assert.True(catalog.Fits(d, "Helmet", id), d.Name);
            Assert.Equal(id, catalog.Decode(d.Encode()).Pick("Helmet"));
            // The same head on the other body is refused, in the list and in a recipe.
            var other = d.Copy();
            other.Parts["Body"] = d.Parts.GetValueOrDefault("Body") == "female" ? "" : "female";
            Assert.False(catalog.Fits(other, "Helmet", id), d.Name);
        }
        Assert.False(catalog.Bare(catalog.Presets["Meridian"]));
    }

    [Fact]
    public void GearRestsOnEveryOutfitAndMakesRoomForItself()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        var gear = catalog.Kits.Where(k => k.Value.Class == ForgeCatalog.Gear).ToArray();
        Assert.NotEmpty(gear);
        foreach (var (id, info) in gear)
            Assert.Contains(catalog.Presets.Values, d => !d.Human && catalog.Fits(d, info.Slot, id));
        foreach (var (id, info) in gear)
        foreach (var preset in catalog.Presets.Values.Where(d => !d.Human && catalog.Fits(d, info.Slot, id)))
        {
            var d = preset.Copy();
            catalog.Select(d, info.Slot, id);
            Assert.Equal(id, catalog.Decode(d.Encode()).Pick(info.Slot));
            var worn = forge.Dress(d).Where(l => l.Slot == info.Slot).ToArray();
            Assert.NotEmpty(worn);
            // It may move from where it was sculpted to where the outfit's surface is, and no further than it says.
            var loose = ForgeKit.Read(files.ReadBytes($"forge/{id}.vfk"), forge.Rig.Joints.Length);
            float most = info.Seats!.Max(s => s.Most) + .01f;
            foreach (var layer in worn)
            {
                float moved = loose
                    .Pieces.Where(p => p.Part.Points.Length == layer.Part.Points.Length)
                    .Min(p => Vector3.Distance(p.Part.Points[0], layer.Part.Points[0]));
                Assert.True(moved <= most, $"{d.Name} {id} {moved}");
            }
        }
        var bag = catalog.Presets["Meridian"].Copy();
        foreach (var (first, second) in new[] { ("Back", "Wings"), ("Belt kit", "Tail") })
        {
            catalog.Select(bag, first, "x");
            catalog.Select(bag, second, "y");
            Assert.Equal(("", "y"), (bag.Pick(first), bag.Pick(second)));
            catalog.Select(bag, first, "x");
            Assert.Equal(("x", ""), (bag.Pick(first), bag.Pick(second)));
        }
    }

    [Fact]
    public void AChosenColourReplacesThePresetsColoursForSinglePartsItCovers()
    {
        var d = new ForgeDesign
        {
            Colors = new()
            {
                ["Coat"] = "111111",
                ["Arms Coat"] = "222222",
                ["Helmet mark"] = "333333",
                ["coat3"] = "444444",
                ["Arms Accent"] = "555555",
                ["Helmet leather"] = "666666",
            },
        };
        d.Dye("Coat", "abcdef");
        Assert.Equal(["Arms Accent", "Coat", "Helmet leather"], d.Colors.Keys.Order());
        Assert.Equal("abcdef", d.Colors["Coat"]);
        d.Dye("Coat", null);
        Assert.Equal(["Arms Accent", "Helmet leather"], d.Colors.Keys.Order());
        // Every material belongs to one colour of the player, except those that nobody may repaint.
        Assert.Equal(
            ForgeLook.Materials.Except(["rubber", "void", "eye"]).Order(),
            ForgeLook.Covers.Values.SelectMany(m => m).Order()
        );
    }

    [Fact]
    public void ABorrowedPieceShowsItsOwnPaintAndTakesItsOwnColour()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var d = catalog.Presets["Cipher"].Copy();
        string red = ForgeLook.Factory(catalog.Kits, d, "Shins")!;
        d.Parts["Shins"] = "drifter";
        string khaki = ForgeLook.Factory(catalog.Kits, d, "Shins")!;
        Assert.NotEqual(red, khaki);
        Assert.Equal(red, ForgeLook.Factory(catalog.Kits, d, "Thighs"));
        d.Dye("Shins", "20c020");
        Assert.Equal(khaki, ForgeLook.Factory(catalog.Kits, d, "Shins"));
        Vector3 Coat(string slot) =>
            ForgeLook.Inks(catalog.Kits[d.Parts[slot]], d, slot)[Array.IndexOf(ForgeLook.Materials, "coat")].Color;
        Assert.True(Coat("Shins").Y > 5 * Coat("Shins").X);
        Assert.False(Coat("Thighs").Y > Coat("Thighs").X);
        Assert.Null(ForgeLook.Factory(catalog.Kits, d, "Coat"));
        Assert.Null(ForgeLook.Factory(catalog.Kits, catalog.Presets[ForgeCatalog.Civilian], "Top"));
    }

    [Fact]
    public void UnderwearIsAGarmentWithStrapsAndEvenHems()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        var d = catalog.Presets[ForgeCatalog.Civilian].Copy();
        Assert.Equal("shoes05", d.Pick("Shoes"));
        foreach (string slot in new[] { "Top", "Bottom", "Shoes", "Socks" })
            d.Parts.Remove(slot);
        var layers = forge.Dress(d);
        var top = layers.Single(l => l.Slot == "Under top").Part;
        var shorts = layers.Single(l => l.Slot == "Under bottom").Part;
        var skin = layers.Single(l => l.Slot == "Skin").Part;
        Assert.True(top.Points.Max(p => p.Z) > 27, "no straps");
        // They meet all around the waist, and nothing of the body shows between them.
        Assert.InRange(top.Points.Min(p => p.Z) - shorts.Points.Max(p => p.Z), -.6f, .6f);
        for (int i = 0; i < skin.Faces.Length; i += 3)
        {
            var c = (skin.Points[skin.Faces[i]] + skin.Points[skin.Faces[i + 1]] + skin.Points[skin.Faces[i + 2]]) / 3;
            Assert.False(Math.Abs(c.X) < 5 && c.Z is > 3 and < 19, "bare at " + c);
        }
        foreach (var part in new[] { top, shorts, skin })
        {
            Assert.All(part.Points, p => Assert.True(float.IsFinite(p.LengthSquared())));
            Assert.All(part.Weights.Chunk(4), w => Assert.Equal(255, w.Sum(b => b)));
        }
    }

    [Fact]
    public void StubbleGrowsOnTheHeadOnly()
    {
        using var files = Files();
        var body = ForgePart.Read(files.ReadBytes("forge/human.vxp"), new ForgeMesh(files).Rig.Joints.Length);
        int head = 0;
        for (int i = 0; i < body.Points.Length; i++)
        {
            if (!ForgeLook.Head(body.Uv[i].X, body.Uv[i].Y))
                continue;
            head++;
            Assert.True(body.Points[i].Z > 30 && Math.Abs(body.Points[i].X) < 4, "not on the head: " + body.Points[i]);
        }
        Assert.InRange(head, 3000, 3400);
    }

    [Fact]
    public void ThingsThatLookAlikeAreOfferedOnce()
    {
        using var files = Files();
        var wardrobe = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string[]>>>(files.ReadBytes("forge/wardrobe.json"))!;
        string[] jeans = wardrobe["Bottom"].Where(i => i[0].StartsWith("male_casualsuit")).Where(i => !ForgeCatalog.Twin(i)).Select(i => i[0]).ToArray();
        Assert.Contains("male_casualsuit06__bottom", jeans);
        Assert.DoesNotContain("male_casualsuit03__bottom", jeans);
    }

    [Fact]
    public void PeopleWearAnOutfitOfTheRosterInTheirOwnColours()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var people = catalog.Roster.Where(r => r.Value.Group == "Without a helmet").Select(r => catalog.Presets[r.Key]).ToArray();
        Assert.Equal(catalog.Kits.Values.Count(k => k.Class == ForgeCatalog.Head), people.Length);
        Assert.Equal(people.Length, people.Select(d => d.Pick("Chest") + d.Pick("Body") + d.Colors["Coat"]).Distinct().Count());
        foreach (var d in people)
        foreach (string slot in ForgeKit.Slots.Where(s => s != "Helmet"))
        {
            var inks = ForgeLook.Inks(catalog.Kits[d.Pick(slot)], d, slot);
            Assert.Equal(ForgeLook.Linear(d.Colors["Coat"]), Ink(inks, "coat").Color);
            Assert.Equal(ForgeLook.Linear(d.Colors["Accent"]), Ink(inks, "accent").Color);
        }
    }

    [Fact]
    public void TeamColoursReachThePanelsAndLeaveTheRestAlone()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var d = catalog.Presets["Meridian"].Copy();
        d.Parts["Team coverage"] = ForgeLook.Classic;
        Assert.Equal((4, 4, 3, 2, 1), Teams("Chest"));
        d.Team.Remove("Panels");
        Assert.Equal((0, 0, 0, 2, 1), Teams("Chest"));
        d.Team = ["Chest"];
        Assert.Equal((2, 0, 2, 0, 0), Teams("Chest"));
        Assert.Equal((0, 0, 0, 0, 0), Teams("Arms"));
        d.Team = ["Whole outfit", "Panels"];
        Assert.Equal((2, 4, 2, 0, 0), Teams("Arms"));

        (int, int, int, int, int) Teams(string slot)
        {
            var inks = ForgeLook.Inks(catalog.Kits["meridian"], d, slot);
            // Cloth, metal and skin always keep their own colours.
            foreach (string m in new[] { "suit", "metal", "steel", "rubber", "skin", "hair", "visor", "print" })
                Assert.Equal(0, Ink(inks, m).Team);
            return (
                Ink(inks, "coat").Team,
                Ink(inks, "coat3").Team,
                Ink(inks, "mark").Team,
                Ink(inks, "accent").Team,
                Ink(inks, "glow").Team
            );
        }
    }

    [Fact]
    public void TeamSchemesGiveWholePiecesOneTone()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var d = catalog.Presets["Meridian"].Copy();
        Assert.Equal(ForgeLook.Coverages.Select(c => c.Name), catalog.Items["Team coverage"].Select(x => x[0]));
        string[] own = ["skin", "hair", "eye", "iris", "glow", "void", "print"];
        var shown = new Dictionary<string, (int Inks, float Light)>();
        foreach (var (name, _) in ForgeLook.Coverages)
        {
            catalog.Select(d, "Team coverage", name);
            Assert.Equal(name, ForgeLook.Coverage(catalog.Decode(d.Encode())));
            foreach (string slot in ForgeKit.Slots.Append("Undersuit"))
            {
                var inks = ForgeLook.Inks(catalog.Kits["meridian"], d, slot);
                // A plate is never half in one tone and half in another: that is what made a team look scattered.
                Assert.Equal(Ink(inks, "coat").Band, Ink(inks, "mark").Band);
                Assert.All(own, m => Assert.Equal(0, Ink(inks, m).Band));
                // Bare metal keeps a figure from becoming one flat blot, whatever the team.
                Assert.Equal(name == ForgeLook.Classic ? 0 : 1, Ink(inks, "metal").Band);
                var (count, light) = shown.GetValueOrDefault(name);
                var team = inks.Where(i => i.Band > 1).ToArray();
                shown[name] = (count + team.Length, light + team.Sum(i => ForgeLook.Level(i.Band)));
            }
        }
        Assert.Equal(0, shown[ForgeLook.Classic].Inks);
        foreach (var (less, more) in new[] { ("Plates", "Bold"), ("Bold", "Full") })
            Assert.True(shown[less].Inks <= shown[more].Inks && shown[less].Light < shown[more].Light, more);
        // Three tones color more of the figure than one does, with less light.
        Assert.True(shown["Three-tone"].Inks > shown["Plates"].Inks && shown["Three-tone"].Light < shown["Bold"].Light);
        // Without the panels' signal nobody asked for a scheme.
        d.Team.Remove("Panels");
        Assert.All(ForgeLook.Inks(catalog.Kits["meridian"], d, "Chest"), i => Assert.Equal(0, i.Band));
        Assert.Equal("Three-tone", ForgeLook.Coverage(new ForgeDesign()));
        foreach (var (name, _) in ForgeLook.Coverages)
            Assert.Equal(name == ForgeLook.Classic ? 0 : 4, ForgeLook.Worn(name, "Top"));
        Assert.Equal(0, ForgeLook.Worn("Full", "Hair"));
    }

    [Fact]
    public void ThreeTonesRunFromTheHeadDown()
    {
        Assert.Equal(4, ForgeLook.Band("Three-tone", "coat", "Helmet"));
        Assert.Equal(4, ForgeLook.Band("Three-tone", "coat3", "Helmet"));
        Assert.Equal(4, ForgeLook.Band("Three-tone", "coat", "Chest"));
        Assert.Equal(2, ForgeLook.Band("Three-tone", "coat3", "Chest"));
        Assert.Equal(3, ForgeLook.Band("Three-tone", "coat", "Thighs"));
        Assert.Equal(2, ForgeLook.Band("Three-tone", "suit", "Undersuit"));
        Assert.Equal(2, ForgeLook.Band("Three-tone", "nylon", "Waist"));
        Assert.Equal(1, ForgeLook.Band("Three-tone", "metal", "Waist"));
    }

    private static ForgeInk Ink(ForgeInk[] inks, string material) =>
        inks[Array.IndexOf(ForgeLook.Materials, material)];

    [Fact]
    public void SeparateOutfitsMorphWithoutChangingCachedGeometry()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        var d = catalog.Presets[ForgeCatalog.Civilian].Copy();
        catalog.Select(d, "Bottom", "female_casualsuit01__bottom");
        catalog.Select(d, "Top", "male_casualsuit02__top");
        Assert.Empty(d.Pick("Suit"));
        var original = forge.Dress(d);
        var shirt = original.Single(l => l.Slot == "Top");
        Assert.Equal("male_casualsuit02", shirt.Texture);
        d.Shape["Weight"] = 80;
        var fitted = forge.Dress(d);
        Assert.NotEqual(shirt.Part.Points, fitted.Single(l => l.Slot == "Top").Part.Points);
        d.Shape["Weight"] = 0;
        Assert.Equal(shirt.Part.Points, forge.Dress(d).Single(l => l.Slot == "Top").Part.Points);
        d.Hidden.Add("Top");
        var visible = forge.Dress(d);
        Assert.DoesNotContain(visible, l => l.Slot == "Top");
        Assert.Contains(visible, l => l.Slot == "Under top");
        catalog.Select(d, "Suit", "male_worksuit01");
        Assert.False(d.Parts.ContainsKey("Top"));
        Assert.False(d.Parts.ContainsKey("Bottom"));
    }

    [Fact]
    public void EveryPresetComesBackFromItsRecipeWithTheSameParts()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        foreach (var d in catalog.Presets.Values)
        {
            Assert.All(d.Parts, p => Assert.True(p.Value.Length > 0, d.Name + " " + p.Key));
            var copy = catalog.Decode(d.Encode());
            Assert.Equal(d.Parts.OrderBy(p => p.Key), copy.Parts.OrderBy(p => p.Key));
            Assert.Equal(d.Colors.OrderBy(p => p.Key), copy.Colors.OrderBy(p => p.Key));
            Assert.Equal(d.Encode(), copy.Encode());
        }
        // Each emblem in the list is one that can be painted, the first of them under its own name.
        Assert.Equal(ForgeDecal.Emblems, catalog.Items["Badge"].Select(i => i[0]));
        Assert.Equal("Delta", catalog.Items["Badge"][0][1]);
    }

    [Fact]
    public void AnotherBodyLeavesNothingInTheRecipeThatItCannotWear()
    {
        using var files = Files();
        var catalog = new ForgeCatalog(files);
        foreach (var preset in catalog.Presets.Values)
        foreach (string body in catalog.Items["Body"].Select(i => i[0]))
        foreach (string print in catalog.Items["Badge"].Select(i => i[0]))
        {
            var d = preset.Copy();
            if (catalog.Fits(d, "Badge", print))
                catalog.Select(d, "Badge", print);
            catalog.Select(d, "Body", body);
            Assert.Equal(body, catalog.Decode(d.Encode()).Pick("Body"));
        }
    }

    [Fact]
    public void PartsThatShareTexelsAlwaysPlaceThemTheSameWay()
    {
        // The left and the right part of a tile lie on one another; the later of the two says where a texel is.
        static ForgePart Flat(float x) =>
            new([new(x, 0, 0), new(x, 1, 0), new(x, 0, 1)], [new(0, 0), new(1, 0), new(0, 1)], new byte[12], new byte[12], [0, 1, 2]);
        var tile = Enumerable.Range(1, 40).Select(i => Flat(i)).ToArray();
        for (int i = 0; i < 20; i++)
            Assert.Equal([40f], ForgeLook.Places(64, [tile]).Select(p => p.X).Where(x => x != 0).Distinct());
    }

    [Fact]
    public void RecipeCannotNameAFileOrInjectAModelDirective()
    {
        using var files = Files();
        var c = new ForgeCatalog(files);
        var d = c.Presets[ForgeCatalog.Civilian];
        d.Parts["Hair"] = "../../config";
        Assert.Throws<FormatException>(() => c.Decode(d.Encode()));
        d.Name = "test\nhidden";
        Assert.Throws<InvalidDataException>(() => ForgeExport.Description(files, d));
    }

    [Theory]
    [InlineData("Meridian")]
    [InlineData(ForgeCatalog.Civilian)]
    public void MountedPackReplaysStockRigAndSidecars(string preset)
    {
        using var files = Files();
        var c = new ForgeCatalog(files);
        var forge = new ForgeMesh(files);
        var design = c.Presets[preset];
        design.Parts["Moves"] = "Quick"; // the armoured ones stand as the rig does
        var layers = forge.Dress(design);
        var levels = Enumerable
            .Range(0, 3)
            .Select(i => forge.Assemble(layers, l => l.Texture, design.Pick("Moves"), i))
            .ToArray();
        var mesh = levels[0];
        string temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pk3");
        const string stem = "models/player/forge_test";
        try
        {
            using (var file = File.Create(temp))
                ForgeExport.Pack(file, files, forge, levels, design, stem, [], []);
            using var mounted = new VirtualFileSystem();
            Assert.True(mounted.Mount(temp));
            Assert.Equal(preset, c.Decode(mounted.ReadText(stem + ".forge")).Name);
            var groups = FrameGroups.Parse(mounted.ReadText(stem + ".iqm.framegroups"));
            Assert.Equal(143, groups[7].FirstFrame);
            Assert.Contains("bone_weapon bip01 r hand", mounted.ReadText(stem + ".iqm_0.txt"));
            int last = int.MaxValue;
            string[]? surfaces = null; // the game swaps the versions in place, so all have the same
            foreach (string suffix in new[] { "", "_lod1", "_lod2" })
            {
                var result = IqmReader.Read(mounted.ReadBytes(stem + suffix + ".iqm"));
                Assert.Equal(forge.Rig.Joints, result.Joints);
                string[] own = Array.ConvertAll(result.Meshes, m => m.Material);
                Assert.Equal(surfaces ??= own, own);
                Assert.Equal(740, result.Frames.Length);
                Assert.Equal(forge.Rig.Frames[403].Bones, result.Frames[403].Bones);
                Assert.NotEqual(forge.Rig.Frames[386].Bones, result.Frames[386].Bones);
                int head = Array.FindIndex(result.Joints, b => b.Name == "head");
                Assert.True(
                    Math.Abs(
                        Quaternion.Dot(
                            mesh.Frames[160].Bones[head].Rotate,
                            result.Frames[160].Bones[head].Rotate
                        )
                    ) > .999f
                );
                Assert.True(result.Triangles.Length < last);
                last = result.Triangles.Length;
                Assert.Equal(740, result.Bounds!.Length);
                Assert.Equal(ForgeMesh.Signature, result.Comment);
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    [Fact]
    public void ServerOnlyAcceptsInstalledCharactersAndHonorsForceModel()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil" };
        world.Boot("dm");
        const string id = "0123456789abcd";
        const string path = "models/player/forge_" + id + ".iqm";
        var player = new Player { PlayerId = 1, NetName = "Test" };
        void Send(string arg) =>
            world.Commands.Execute("forge_model " + arg, isServerConsole: false, caller: player);
        Send(id);
        Assert.Empty(player.ForgeModel);
        world.PlayerAssetExists = name => name.StartsWith(path, StringComparison.Ordinal);
        Send("../../autoexec");
        Send(id + "0");
        Send("fedcba98765432");
        Assert.Empty(player.ForgeModel);
        Send(id);
        Assert.Equal(path, player.ForgeModel);
        SpawnSystem.ApplyPlayerModel(player);
        Assert.Equal(path, player.Model);
        string previous = Api.Cvars.GetString("sv_defaultcharacter");
        try
        {
            Api.Cvars.Set("sv_defaultcharacter", "1");
            SpawnSystem.ApplyPlayerModel(player);
            Assert.Equal(SpawnSystem.DefaultPlayerModel, player.Model);
        }
        finally
        {
            Api.Cvars.Set("sv_defaultcharacter", previous);
        }
        Send("off");
        Assert.Empty(player.ForgeModel);
    }

    [Fact]
    public void ImportedSkinAlignsTheArmsAndFoldsFingerWeightsIntoTheHand()
    {
        using var files = Files();
        var rig = new ForgeMesh(files).Rig;
        ForgeJoint[] joints =
        [
            new("mixamorig:Hips", -1, new(0, 1, 0)),
            new("head", 0, new(0, 1.7f, 0)),
            new("leftUpperLeg", 0, new(.1f, 1, 0)),
            new("leftLowerLeg", 2, new(.1f, .5f, 0)),
            new("leftFoot", 3, new(.1f, .1f, 0)),
            new("rightUpperLeg", 0, new(-.1f, 1, 0)),
            new("rightLowerLeg", 5, new(-.1f, .5f, 0)),
            new("rightFoot", 6, new(-.1f, .1f, 0)),
            new("leftUpperArm", 0, new(.2f, 1.5f, 0)),
            new("leftLowerArm", 8, new(.42f, 1.28f, 0)),
            new("leftHand", 9, new(.64f, 1.06f, 0)),
            new("rightUpperArm", 0, new(-.2f, 1.5f, 0)),
            new("rightLowerArm", 11, new(-.42f, 1.28f, 0)),
            new("rightHand", 12, new(-.64f, 1.06f, 0)),
            new("unmapped finger", 10, new(.7f, 1.02f, 0)),
        ];
        var skin = new ForgeBinding(
            joints,
            [10, 14, 9, 0, 13, 0, 0, 0],
            [.35f, .4f, .25f, 0, 1, 0, 0, 0]
        );
        var part = new ForgePart(
            [joints[10].Position, joints[13].Position],
            new Vector2[2],
            new byte[8],
            new byte[8],
            []
        );
        Assert.True(skin.TryBind(part, rig));
        Assert.Equal("hand_L", rig.Joints[part.Bones[0]].Name);
        Assert.Equal("forearm_L", rig.Joints[part.Bones[1]].Name);
        Assert.Equal("hand_R", rig.Joints[part.Bones[4]].Name);
        Assert.Equal(new byte[] { 191, 64, 0, 0, 255, 0, 0, 0 }, part.Weights);
        Assert.InRange(part.Points[0].X, 22, 32);
        Assert.InRange(part.Points[1].X, -32, -22);
        // Other tools put the side at the end: "lowerleg_l" is not a "leg" that starts with an l.
        for (int i = 0; i < joints.Length; i++)
            foreach (string side in new[] { "left", "right" })
                if (joints[i].Name.StartsWith(side))
                    joints[i] = joints[i] with { Name = $"{joints[i].Name[side.Length..].ToLowerInvariant()}_{side[0]}" };
        var again = part with { Points = [joints[10].Position, joints[13].Position], Bones = new byte[8], Weights = new byte[8] };
        Assert.True(skin.TryBind(again, rig));
        Assert.Equal(part.Bones, again.Bones);
        Assert.Equal(part.Points, again.Points);
        var before = part.Points.ToArray();
        joints[4] = joints[4] with { Name = "unknown" };
        Assert.False(skin.TryBind(part, rig));
        Assert.Equal(before, part.Points);
    }

    [Fact]
    public void AutoFitRejectsInvalidInputAndWeightsTheLimbs()
    {
        using var files = Files();
        var rig = new ForgeMesh(files).Rig;
        Vector3[] pts =
        [
            new(-32, 50, 0),
            new(32, 50, 0),
            new(0, 66, 0),
            new(-3, 0, 4),
            new(3, 0, 4),
        ];
        var part = new ForgePart(
            pts,
            new Vector2[5],
            new byte[20],
            new byte[20],
            [0, 1, 2, 3, 4, 2]
        );
        List<ForgeLayer> layers = [new("Surface 1", "cloth", part)];
        ForgeFit.Bind(layers, rig);
        Assert.All(part.Weights.Chunk(4), v => Assert.Equal(255, v.Sum(x => (int)x)));
        Assert.Equal("hand_L", rig.Joints[part.Bones[5]].Name);
        Assert.Equal("toe_R", rig.Joints[part.Bones[13]].Name);
        pts[0] = new(float.NaN, 0, 0);
        Assert.Throws<InvalidDataException>(() => ForgeFit.Bind(layers, rig));
    }
}
