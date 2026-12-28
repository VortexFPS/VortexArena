using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Cosmetics;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Vfs;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Hats and capes: the catalog, the way a choice travels, how they sit on every model, and the cloth.</summary>
[Collection("GlobalState")]
public class PlayerCosmeticsTests
{
    private const float Frame = 1 / 60f;

    private static VirtualFileSystem Files()
    {
        var vfs = new VirtualFileSystem();
        Assert.True(vfs.Mount(Path.Combine(TestPaths.Data, "core.pk3dir")));
        return vfs;
    }

    private static IqmData Stock(VirtualFileSystem files, string name) =>
        IqmReader.Read(files.ReadBytes("models/player/" + name + ".iqm"));

    public static TheoryData<string> StockModels =>
        ["erebus", "gak", "gakmasked", "ignis", "ignismasked", "megaerebus", "nyx", "pyria", "seraphina", "seraphinamasked", "umbra"];

    public static TheoryData<int> CapeIds => [.. PlayerCosmetics.Capes.Select(c => (int)c.Id)];

    // ---- The catalog and the choice ----

    [Fact]
    public void CatalogNumbersAndNamesAreFixed()
    {
        // Numbers travel over the network and names are saved in settings: add at the end, never renumber.
        Assert.Equal(
            ["santa", "crown", "tophat", "wizard", "viking", "cowboy", "beanie", "cap", "kabuto", "halo", "tricorn", "beret",
                "headphones", "jester", "cone", "chef", "party", "fez", "sombrero", "propeller", "hardhat", "horns", "mortarboard", "straw"],
            PlayerCosmetics.Hats.Select(h => h.Slug));
        Assert.Equal(["classic", "battle", "mantle", "twintail", "cyber", "hooded"], PlayerCosmetics.Capes.Select(c => c.Slug));
        foreach (var list in new[] { PlayerCosmetics.Hats, PlayerCosmetics.Capes })
        {
            Assert.Equal(Enumerable.Range(1, list.Count), list.Select(i => (int)i.Id));
            Assert.Equal(list.Count, list.Select(i => i.Name).Distinct().Count());
            Assert.All(list, i => Assert.Matches("^[a-z]+$", i.Slug));
        }
        Assert.All(PlayerCosmetics.Hats, h => Assert.Same(h, PlayerCosmetics.Hat(PlayerCosmetics.HatId(h.Slug.ToUpperInvariant()))));
        Assert.All(PlayerCosmetics.Capes, c => Assert.Same(c, PlayerCosmetics.Cape(PlayerCosmetics.CapeId(c.Slug))));
        // What a newer server may send, and nothing at all.
        Assert.Null(PlayerCosmetics.Hat(0));
        Assert.Null(PlayerCosmetics.Hat(255));
        Assert.Null(PlayerCosmetics.Cape(0));
        Assert.Null(PlayerCosmetics.Cape(255));
    }

    [Theory]
    [InlineData("santa", "cyber", "player_cosmetics santa cyber")]
    [InlineData("SANTA", "", "player_cosmetics santa none")]
    [InlineData(null, "off", "player_cosmetics none none")]
    [InlineData("santa; rcon quit", "cyber\nkill", "player_cosmetics none none")]
    public void AChoiceBecomesACommandOfKnownNamesOnly(string? hat, string? cape, string command) =>
        Assert.Equal(command, PlayerCosmetics.ChoiceCommand(hat, cape));

    [Fact]
    public void AChoiceSurvivesTheWireAndCostsNothingWhileItStays()
    {
        var nothing = NetEntityState.Empty(9);
        var worn = nothing;
        (worn.Hat, worn.Cape) = (24, 6);
        Assert.Equal(EntityField.Cosmetics, NetEntityState.Diff(nothing, worn));
        var got = Send(nothing, worn);
        Assert.Equal((24, 6), (got.Hat, got.Cape));
        Assert.Equal(EntityField.None, NetEntityState.Diff(got, worn));
        // Taking them off is a change like any other.
        got = Send(worn, nothing);
        Assert.Equal((0, 0), (got.Hat, got.Cape));

        static NetEntityState Send(NetEntityState from, NetEntityState to)
        {
            var w = new BitWriter();
            EntityStateCodec.WriteDelta(w, from, to);
            var r = new BitReader(w.WrittenSpan);
            var result = EntityStateCodec.ReadDelta(ref r, from);
            Assert.False(r.BadRead);
            return result;
        }
    }

    [Fact]
    public void TheServerTakesValidChoicesAndABodyKeepsThem()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil" };
        world.Boot("dm");
        try
        {
            Player player = world.Clients.ClientConnect(isBot: true).Player;
            void Say(string line) => world.Commands.Execute(line, isServerConsole: false, caller: player);

            Say(PlayerCosmetics.ChoiceCommand("wizard", "mantle"));
            Assert.Equal((4, 3), (player.CosmeticHat, player.CosmeticCape));
            // Anything else leaves the choice as it was.
            foreach (string bad in new[] { "", " wizard", " bucket classic", " santa rug", " santa classic extra" })
                Say(PlayerCosmetics.Command + bad);
            Assert.Equal((4, 3), (player.CosmeticHat, player.CosmeticCape));

            Entity body = Assert.IsType<Entity>(PlayerBody.Copy(player, Vector3.Zero));
            Assert.Equal((4, 3), (body.CosmeticHat, body.CosmeticCape));
            Say(PlayerCosmetics.ChoiceCommand("none", "none"));
            Assert.Equal((0, 0), (player.CosmeticHat, player.CosmeticCape));
            Assert.Equal((4, 3), (body.CosmeticHat, body.CosmeticCape));
        }
        finally
        {
            world.Shutdown();
        }
    }

    // ---- Hats ----

    [Theory]
    [MemberData(nameof(StockModels))]
    public void EveryHatSitsOnTopOfEveryStockHead(string model)
    {
        using var files = Files();
        HatsFit(Stock(files, model), model);
    }

    [Theory]
    [InlineData("Bulwark")]
    [InlineData("Meridian")]
    [InlineData("Seraph")]
    [InlineData(ForgeCatalog.Civilian)]
    public void EveryHatSitsOnTopOfForgeHeads(string preset)
    {
        using var files = Files();
        var forge = new ForgeMesh(files);
        HatsFit(forge.Assemble(forge.Dress(new ForgeCatalog(files).Presets[preset]), l => l.Texture), preset);
    }

    private static void HatsFit(IqmData body, string name)
    {
        HeadFit head = Assert.IsType<HeadFit>(HeadFit.Measure(body));
        Assert.Contains("head", body.Joints[head.Joint].Name, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(head.Radius, 2, 8);
        foreach (CosmeticItem hat in PlayerCosmetics.Hats)
        {
            string what = hat.Slug + " on " + name;
            CosmeticMesh mesh = HatShapes.Build(hat, head);
            Sound(mesh, what);
            Assert.InRange(mesh.Faces.Count / 3, 50, 6000);
            // Beside the head's own middle, not off to a side or down at the chest.
            Vector3 low = mesh.Points.Aggregate(Vector3.Min), high = mesh.Points.Aggregate(Vector3.Max);
            Assert.True(high.Z > head.Top, what + " ends below the top of the head");
            Assert.True(low.Z > head.Center.Z - 2.5f * head.Radius, what + " hangs too low");
            Assert.True(MathF.Abs((low.X + high.X) / 2 - head.Center.X) < head.Radius, what + " is off centre");
            Assert.True((high - low).Length() < 12 * head.Radius, what + " is too large");
            if (HatShapes.Covers(hat))
            {
                float tight = HatShapes.Tightness(mesh, head);
                Assert.True(tight is > .5f and <= 1.001f, $"{what}: the head reaches {tight:0.000} of the way out");
            }
        }
    }

    private static void Sound(CosmeticMesh mesh, string what)
    {
        Assert.Equal(mesh.Points.Count, mesh.Normals.Count);
        Assert.Equal(mesh.Points.Count, mesh.Uv.Count);
        Assert.Equal(0, mesh.Faces.Count % 3);
        Assert.True(mesh.Points.TrueForAll(p => float.IsFinite(p.LengthSquared())), what + " has a broken point");
        Assert.True(mesh.Normals.TrueForAll(n => MathF.Abs(n.Length() - 1) < .01f), what + " has a broken normal");
        Assert.True(mesh.Uv.TrueForAll(t => t is { X: >= 0 and <= 1, Y: >= 0 and <= 1 }), what + " is painted outside its picture");
        Assert.True(mesh.Faces.TrueForAll(i => i >= 0 && i < mesh.Points.Count), what + " has a broken face");
    }

    [Theory]
    [InlineData("joepal_xmas_cap")]
    [InlineData("jujube_newsboy_cap")]
    [InlineData("aethelraed_unraed_cloche_hat")]
    public void NoHairStandsOutOfAWardrobeHat(string hat)
    {
        using var files = Files();
        var forge = new ForgeMesh(files);
        var design = new ForgeCatalog(files).Presets[ForgeCatalog.Civilian];
        design.Parts["Hat"] = hat;
        float raised = design.Amount("Height") * 2.2f;
        Vector3 center = ForgeHat.HeadCenter + new Vector3(0, 0, raised);
        // The largest, the longest and the shortest.
        foreach (string hair in new[] { "afro01", "long01", "cortu_shaggy_green_hair", "elvs_reverse_french_braid_bun", "short01" })
        {
            design.Parts["Hair"] = hair;
            var layers = forge.Dress(design);
            var lining = new ForgeHat.Lining(Assert.Single(layers, l => l.Slot == "Hat").Part, center);
            foreach (var layer in layers.Where(l => l.Slot == "Hair"))
            foreach (int i in layer.Part.Faces)
            {
                Vector3 v = layer.Part.Points[i] - center;
                if (v.Z < 0 || v.Length() < 1.5f)
                    continue;
                float shell = lining.Outside(Vector3.Normalize(v));
                Assert.True(shell == 0 || v.Length() < shell, $"{hair} stands {v.Length() - shell:0.00} out of {hat}");
            }
        }
    }

    [Fact]
    public void ACharacterMadeWithAHatSaysSo()
    {
        using var files = Files();
        var forge = new ForgeMesh(files);
        var design = new ForgeCatalog(files).Presets[ForgeCatalog.Civilian];
        design.Parts.Remove("Hat");
        Assert.Equal(ForgeMesh.Signature, forge.Assemble(forge.Dress(design), l => l.Texture).Comment);
        design.Parts["Hat"] = "joepal_xmas_cap";
        Assert.Equal(ForgeMesh.Signature + ForgeMesh.Hatted, forge.Assemble(forge.Dress(design), l => l.Texture).Comment);
    }

    // ---- Capes ----

    [Theory]
    [MemberData(nameof(StockModels))]
    public void EveryCapeIsCutForEveryStockModel(string model)
    {
        using var files = Files();
        CapeFit fit = Assert.IsType<CapeFit>(CapeFit.Measure(Stock(files, model)));
        foreach (CosmeticItem cape in PlayerCosmetics.Capes)
        {
            CapeCut cut = CapeCut.Of(cape.Id);
            CapeSkin skin = CapeShapes.Build(cape.Id, fit);
            Sound(skin.Mesh, cape.Slug + " on " + model);
            Assert.Equal(skin.Mesh.Points.Count * 4, skin.Bones.Count);
            Assert.Equal(skin.Bones.Count, skin.Weights.Count);
            for (int i = 0; i < skin.Weights.Count; i += 4)
                Assert.Equal(1, skin.Weights[i] + skin.Weights[i + 1] + skin.Weights[i + 2] + skin.Weights[i + 3], 3);
            Assert.All(skin.Weights, w => Assert.InRange(w, 0, 1.0001f));
            // From the shoulders to somewhere between the knees and the ground.
            Assert.InRange(CapeCloth.Length(fit, cut), 25, 70);
            Assert.InRange(cut.Length, .7f, .95f);
        }
    }

    [Fact]
    public void PicturesOfHatsAndCapesAreComplete()
    {
        foreach (var image in PlayerCosmetics.Capes.Select(c => CapePaint.Paint(c.Id)).Append(CosmeticPalette.Paint()))
        {
            Assert.Equal(image.Width * image.Height * 4, image.Albedo.Length);
            Assert.Equal(image.Albedo.Length, image.Tint.Length);
            Assert.Contains(image.Albedo, b => b != 0);
        }
    }

    /// <summary>One cape on erebus, who stands as in the bind pose and is moved about as a whole.</summary>
    private sealed class Wearer
    {
        public readonly CapeFit Fit;
        public readonly CapeCut Cut;
        public readonly CapeCloth Cloth;
        public readonly IqmData Body;
        public Vector3 At = new(1000, -500, 200);
        public float Angle, Floor = float.NegativeInfinity;
        private readonly Matrix4x4[] _skins = new Matrix4x4[13];

        public Wearer(int cape, string model = "erebus")
        {
            using var files = Files();
            Body = Stock(files, model);
            Fit = CapeFit.Measure(Body)!;
            Cut = CapeCut.Of(cape);
            Cloth = new CapeCloth(Fit, Cut);
            Go(0, default);
        }

        /// <summary>The way they face.</summary>
        public Vector3 Forward => Vector3.TransformNormal(-Vector3.UnitY, Matrix4x4.CreateRotationZ(Angle));

        public void Go(float dt, Vector3 velocity, float turn = 0, bool coarse = false)
        {
            At += velocity * dt;
            Angle += turn * dt;
            Array.Fill(_skins, Matrix4x4.CreateRotationZ(Angle) * Matrix4x4.CreateTranslation(At));
            Cloth.Advance(_skins, dt, float.IsFinite(Floor) ? Floor : At.Z - 25, coarse);
        }

        /// <summary>Relative to the wearer, who faces -Y.</summary>
        public Vector3[] Nodes() => Enumerable.Range(0, Cloth.Nodes)
            .Select(i => Vector3.Transform(Cloth.Node(i) + Cloth.Origin - At, Matrix4x4.CreateRotationZ(-Angle))).ToArray();

        public Vector3 Hem()
        {
            Vector3[] nodes = Nodes();
            return nodes[^Cut.Columns..].Aggregate(Vector3.Add) / Cut.Columns;
        }

        public Vector3[] Run(float seconds, Vector3 velocity, float dt = Frame, float turn = 0)
        {
            for (float t = 0; t < seconds; t += dt)
                Go(dt, velocity, turn);
            return Nodes();
        }

        /// <summary>How far the cloth is from what cloth can do: finite, no longer than it was cut, above the floor.</summary>
        public void Check(string when)
        {
            Vector3[] nodes = Nodes();
            float length = CapeCloth.Length(Fit, Cut);
            for (int i = 0; i < nodes.Length; i++)
            {
                Assert.True(float.IsFinite(nodes[i].LengthSquared()), when + ": broken");
                Assert.True(nodes[i].Z > -25.1f, when + ": below the floor");
                float far = Vector3.Distance(nodes[i], nodes[i % Cut.Columns]);
                Assert.True(far < length * 1.35f, $"{when}: {far:0.0} long, cut {length:0.0}");
            }
            // A crossed or flipped frame would tear the mesh.
            var frames = new Matrix4x4[nodes.Length];
            Cloth.Frames(frames);
            Assert.All(frames, f => Assert.InRange(f.GetDeterminant(), .99f, 1.01f));
        }

        /// <summary>The most any node lies inside the model's own back, taken from its vertices and not from the fit.</summary>
        public float Sunk()
        {
            float worst = 0;
            foreach (Vector3 n in Nodes().Skip(Cut.Columns))
            {
                if (MathF.Abs(n.X) > 5 || n.Z < 0)
                    continue;
                foreach (Vector3 p in Body.Positions)
                    if (MathF.Abs(p.X - n.X) < .7f && MathF.Abs(p.Z - n.Z) < .7f)
                        worst = MathF.Max(worst, p.Y - n.Y);
            }
            return worst;
        }
    }

    [Theory]
    [MemberData(nameof(CapeIds))]
    public void ACapeSettlesAndHangsStill(int cape)
    {
        var w = new Wearer(cape);
        w.Run(3, default);
        Vector3[] before = w.Nodes();
        float moved = 0;
        for (int i = 0; i < 60; i++)
        {
            w.Go(Frame, default);
            moved = MathF.Max(moved, w.Nodes().Zip(before, Vector3.Distance).Max());
        }
        Assert.True(moved < .5f, $"still moves {moved:0.00} after three seconds");
        w.Check("at rest");
        // It hangs down the back rather than standing off it.
        Vector3 hem = w.Hem(), top = w.Nodes()[..w.Cut.Columns].Aggregate(Vector3.Add) / w.Cut.Columns;
        Assert.InRange(top.Z - hem.Z, .85f * CapeCloth.Length(w.Fit, w.Cut), 1.2f * CapeCloth.Length(w.Fit, w.Cut));
        Assert.InRange(hem.Y - top.Y, -4, 12);
        Assert.InRange(MathF.Abs(hem.X), 0, 1.5f);
    }

    [Theory]
    [MemberData(nameof(CapeIds))]
    public void RunningLiftsACapeButItKeepsItsWeight(int cape)
    {
        var w = new Wearer(cape);
        w.Run(2, default);
        Vector3 rest = w.Hem();
        w.Run(2, w.Forward * 360);
        Vector3 run = w.Hem();
        w.Check("running");
        Assert.True(run.Y > rest.Y + 4, "a run does not move it");
        float drop = w.Fit.Hang(0).Z - run.Z;
        Assert.True(drop > .5f * CapeCloth.Length(w.Fit, w.Cut), $"flies like paper: only {drop:0.0} below the shoulders");
        // It falls back when the run ends.
        w.Run(2, default);
        Assert.True(Vector3.Distance(rest, w.Hem()) < 2.5f, "does not come to rest again");
    }

    [Theory]
    [MemberData(nameof(StockModels))]
    public void ACapeStaysOutOfTheBack(string model)
    {
        var w = new Wearer(1, model);
        w.Run(1, default);
        Assert.InRange(w.Sunk(), 0, .1f);
        float worst = 0;
        void For(float seconds, Vector3 velocity, float turn = 0)
        {
            for (float t = 0; t < seconds; t += Frame)
            {
                w.Go(Frame, velocity, turn);
                worst = MathF.Max(worst, w.Sunk());
            }
        }
        For(1, w.Forward * -360);                       // backwards, which presses it on
        For(.4f, w.Forward * -360 + Vector3.UnitZ * 270); // a jump
        For(.6f, new Vector3(0, 0, -500));
        For(1, default, 12);                            // spinning
        For(.5f, w.Forward * -900);
        w.Check("after moving about");
        Assert.True(worst < .3f, $"sinks {worst:0.00} into the back");
    }

    [Theory]
    [MemberData(nameof(CapeIds))]
    public void SpeedInsideTheClothIsLimited(int cape)
    {
        var w = new Wearer(cape);
        w.Run(.5f, default);
        var random = new Random(5);
        Vector3[] last = w.Nodes().Select(n => n).ToArray();
        for (int i = 0; i < 400; i++)
        {
            // Rocket jumps in random directions, without turning.
            Vector3 v = new Vector3(random.NextSingle() - .5f, random.NextSingle() - .5f, random.NextSingle() - .5f) * 4000;
            for (int k = 0; k < 4; k++)
            {
                w.Go(Frame, v);
                Vector3[] now = w.Nodes();
                // Pushing out of the body may add a little to what the speed limit allows.
                float fastest = now.Zip(last, Vector3.Distance).Max() / Frame;
                Assert.True(fastest < CapeCloth.MaxSpeed * 1.6f, $"a node moved at {fastest:0}");
                last = now;
            }
            w.Check("thrown about");
        }
    }

    [Fact]
    public void ATeleportHangsTheClothAnew()
    {
        var w = new Wearer(1);
        w.Run(2, default);
        Vector3[] rest = w.Nodes(), fresh = new Wearer(1).Nodes();
        void Anew()
        {
            Assert.InRange(fresh.Zip(w.Nodes(), Vector3.Distance).Max(), 0, .1f);
            w.Check("hung anew");
            w.Run(1, w.Forward * 400);
            Assert.True(fresh.Zip(w.Nodes(), Vector3.Distance).Max() > 10);
        }
        // How it is hung is close to how it comes to rest, so nobody sees it drop into place.
        Assert.InRange(fresh.Zip(rest, Vector3.Distance).Max(), 0, 10);
        w.Run(1, w.Forward * 400);
        // Far away and facing elsewhere within one frame: hanging at once, not streaming across the map.
        w.At += new Vector3(3000, 2000, -400);
        w.Angle += 2;
        w.Go(Frame, default);
        Anew();
        // A short teleport is one too: nobody covers 140 units in a frame.
        w.At.X += 140;
        w.Go(Frame, default);
        Anew();
        // So is a respawn after a gap in which nobody saw the wearer.
        w.Go(1, default);
        Anew();
    }

    [Theory]
    [InlineData(30)]
    [InlineData(144)]
    [InlineData(1000)]
    public void FrameRateDoesNotChangeTheCloth(int rate)
    {
        Wearer a = new(1), b = new(1);
        a.Run(3, a.Forward * 300, 1 / 60f);
        b.Run(3, b.Forward * 300, 1f / rate);
        b.Check(rate + " frames a second");
        Assert.True(Vector3.Distance(a.Hem(), b.Hem()) < 5, $"{a.Hem()} at 60, {b.Hem()} at {rate}");
    }

    [Fact]
    public void SlowMotionPausesAndHitchesAreCalm()
    {
        var w = new Wearer(1);
        w.Run(1, default);
        // slowmo 0.1 at 60 frames: most frames pass without a step, and what is drawn still moves evenly.
        Vector3 last = w.Hem();
        float most = 0;
        for (int i = 0; i < 600; i++)
        {
            w.Go(Frame * .1f, w.Forward * 360);
            most = MathF.Max(most, Vector3.Distance(last, w.Hem()));
            last = w.Hem();
        }
        w.Check("slow motion");
        Assert.True(most < 1.5f, $"jumps {most:0.00} in one slow frame");
        // Stopped time changes nothing, and neither does a broken clock.
        Vector3[] still = w.Nodes();
        w.Go(0, default);
        w.Go(-1, default);
        w.Go(float.Epsilon, default);
        Assert.True(still.Zip(w.Nodes(), Vector3.Distance).Max() < .01f);
        w.Cloth.Advance(new Matrix4x4[13].Select(_ => Matrix4x4.CreateTranslation(w.At)).ToArray(), float.NaN, 0);
        Assert.True(still.Zip(w.Nodes(), Vector3.Distance).Max() < .01f);
        // Fast motion and long frames.
        foreach (float dt in new[] { .05f, .1f, .2f, .24f, .001f, .3f, 5, .016f })
        {
            for (int i = 0; i < 20; i++)
                w.Go(dt, w.Forward * 360);
            w.Check($"frames of {dt} s");
        }
    }

    [Fact]
    public void AFlickOfTheMouseDoesNotWindTheCapeRoundTheBody()
    {
        var w = new Wearer(1);
        w.Run(1, default);
        var random = new Random(3);
        for (int i = 0; i < 60; i++)
        {
            // Half a turn within two frames, then a moment of rest.
            float turn = (random.Next(2) * 2 - 1) * MathF.PI / (2 * Frame);
            for (int k = 0; k < 14; k++)
            {
                w.Go(Frame, w.Forward * 300, k < 2 ? turn : 0);
                Assert.True(w.Hem().Y > 0, "the hem came round to the front");
            }
            w.Check("turning");
        }
    }

    [Fact]
    public void TheFloorHoldsTheHemUp()
    {
        var w = new Wearer(3);
        w.Run(1, default);
        // Crouched: the ground comes twenty units nearer.
        w.Floor = w.At.Z - 5;
        w.Run(1, default);
        Assert.All(w.Nodes().Skip(w.Cut.Columns), n => Assert.True(n.Z > -5.1f));
        w.Check("on the floor");
    }

    [Fact]
    public void ADistantCapeMovesLikeANearOne()
    {
        Wearer near = new(1), far = new(1);
        for (int i = 0; i < 180; i++)
        {
            near.Go(Frame, near.Forward * 300);
            far.Go(Frame, far.Forward * 300, coarse: true);
        }
        far.Check("coarse");
        Assert.True(Vector3.Distance(near.Hem(), far.Hem()) < 6, $"{near.Hem()} near, {far.Hem()} far");
    }
}
