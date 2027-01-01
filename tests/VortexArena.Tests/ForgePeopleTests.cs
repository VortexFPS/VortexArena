using VortexArena.Formats.Forge;
using VortexArena.Formats.Vfs;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The steps of making a person: ready-made builds, faces and outfits, starting a step again, and chance.</summary>
[Collection("GlobalState")]
public sealed class ForgePeopleTests : IDisposable
{
    private readonly VirtualFileSystem _files = new();
    private readonly ForgeCatalog _catalog;
    private readonly ForgePeople _people;

    public ForgePeopleTests()
    {
        _files.Mount(Path.Combine(TestPaths.Data, "core.pk3dir"));
        _catalog = new ForgeCatalog(_files);
        _people = new ForgePeople(_files, _catalog);
    }

    public void Dispose() => _files.Dispose();

    private static string Code(ForgeDesign d) => d.Encode();

    // What a design holds has to be there, fit, and survive being sent to other players.
    private void Sound(ForgeDesign d)
    {
        Assert.True(d.Human);
        foreach (var (slot, id) in d.Parts)
        {
            Assert.Contains(_catalog.Items[slot], o => o[0] == id);
            Assert.True(_catalog.Fits(d, slot, id), $"{slot} {id}");
        }
        Assert.False(d.Parts.ContainsKey("Suit") && (d.Parts.ContainsKey("Top") || d.Parts.ContainsKey("Bottom")));
        Assert.All(d.Shape.Values, v => Assert.InRange(v, -100, 100));
        Assert.Equal(Code(d), Code(_catalog.Decode(Code(d))));
    }

    [Theory]
    [InlineData(ForgePeople.Body, 5)]
    [InlineData(ForgePeople.Face, 8)]
    [InlineData(ForgePeople.Outfit, 6)]
    public void EveryFrameHasReadyMadeThingsThatAreWornAsTheyAre(string step, int atLeast)
    {
        foreach (bool man in new[] { false, true })
        {
            var all = _people.Ready(step).Where(r => r.Man == man).ToList();
            Assert.True(all.Count >= atLeast);
            Assert.Equal(all.Count, all.Select(r => r.Name).Distinct().Count());
            var codes = new HashSet<string>();
            var d = _catalog.Everyday(man).Copy();
            foreach (var ready in all)
            {
                _people.Wear(d, step, ready);
                Sound(d);
                Assert.True(_people.Wears(d, step, ready), ready.Name);
                Assert.Single(all, r => _people.Wears(d, step, r));
                Assert.Equal(man, ForgePeople.Man(d));
                codes.Add(Code(d));
            }
            Assert.Equal(all.Count, codes.Count);
        }
    }

    [Fact]
    public void AnOutfitTakesAlongWhatTheLastOneBroughtButNotWhatThePlayerPutOn()
    {
        var d = _catalog.Everyday(false).Copy();
        ForgeReady Set(string name) => _people.Outfits.First(o => !o.Man && o.Name == name);
        _people.Wear(d, ForgePeople.Outfit, Set("Tactical"));
        Assert.NotEqual("", d.Pick("Back"));
        _people.Wear(d, ForgePeople.Outfit, Set("Casual"));
        Assert.Equal("", d.Pick("Back"));
        _catalog.Select(d, "Hat", "jujube_newsboy_cap");
        _people.Wear(d, ForgePeople.Outfit, Set("Office"));
        Assert.Equal("jujube_newsboy_cap", d.Pick("Hat"));
    }

    [Fact]
    public void TheShapeOfAFaceLeavesSkinEyesAndHairAlone()
    {
        var d = _catalog.Everyday(true).Copy();
        var parts = d.Parts.ToDictionary();
        var face = _people.Faces.First(f => f.Man && f.Name == "Viktor");
        _people.Wear(d, ForgePeople.Face, face, true);
        Assert.Equal(parts, d.Parts);
        Assert.Equal(face.Shape!["Nose"], d.Shape["Nose"]);
        Assert.True(_people.Wears(d, ForgePeople.Face, face, true));
        Assert.False(_people.Wears(d, ForgePeople.Face, face));
    }

    [Fact]
    public void ChanceAndResetKeepWhatIsLockedAndAlwaysGiveAWholePerson()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            var rng = new Random(seed);
            bool man = seed % 2 == 0;
            var d = _catalog.Everyday(man).Copy();
            string[] held = ["Hair", "Top", "Shoes", "Skin"];
            if (seed % 3 == 0)
                d.Locked = [.. held];
            var before = held.Select(d.Pick).ToArray();
            foreach (string step in ForgePeople.Steps.OrderBy(_ => rng.Next()))
            {
                _people.Randomize(d, step, rng);
                Sound(d);
                Assert.Equal(man, ForgePeople.Man(d));
            }
            var other = d.Copy();
            _people.Randomize(other, rng);
            Sound(other);
            if (seed % 3 == 0)
            {
                Assert.Equal(before, held.Select(d.Pick));
                Assert.Equal(before, held.Select(other.Pick));
            }
            foreach (string step in ForgePeople.Steps)
                _people.Reset(d, step);
            Sound(d);
            d.Locked.Clear();
            foreach (string step in ForgePeople.Steps)
                _people.Reset(d, step);
            var everyday = _catalog.Everyday(man);
            Assert.Equal(everyday.Parts, d.Parts);
            Assert.Equal(everyday.Colors, d.Colors);
            Assert.Equal(everyday.Shape, d.Shape);
            Assert.Equal(everyday.Team, d.Team);
        }
    }

    [Fact]
    public void ChangingTheFrameAndBackKeepsAWholePerson()
    {
        foreach (var start in _people.Outfits)
        {
            var d = _catalog.Everyday(start.Man).Copy();
            _people.Wear(d, ForgePeople.Outfit, start);
            foreach (bool man in new[] { !start.Man, start.Man })
            {
                _people.Frame(d, man);
                Assert.Equal(man, ForgePeople.Man(d));
                Assert.True(_people.SkinFor(man, _catalog.Items["Skin"].First(s => s[0] == d.Pick("Skin"))));
                Sound(d);
            }
        }
        var everyday = _catalog.Everyday(false).Copy();
        _people.Frame(everyday, true);
        Assert.Equal(_catalog.Everyday(true).Pick("Top"), everyday.Pick("Top"));
    }

    [Fact]
    public void EveryStepNamesSlotsAndSlidersThatExistAndAllOfThemAreReachable()
    {
        var slots = ForgePeople.Steps.SelectMany(ForgePeople.Slots).ToList();
        Assert.Equal(slots.Count, slots.Distinct().Count());
        Assert.All(slots, s => Assert.True(_catalog.Items.ContainsKey(s), s));
        var sliders = ForgePeople.Steps.SelectMany(s => ForgePeople.Sliders(s).Main.Concat(ForgePeople.Sliders(s).Fine)).ToList();
        Assert.Equal(ForgeCatalog.Physique.Concat(ForgeCatalog.Face).Order(), sliders.Order());
        Assert.All(ForgePeople.Eyes, e => Assert.Contains(_catalog.Items["Iris"], o => o[0] == e.Id));
        Assert.All(_people.KeepColor, id => Assert.Contains(_catalog.Items["Hair"], o => o[0] == id));
    }

    /// <summary>tools/playerforge/thumbs.py has to be run again when something is added.</summary>
    [Fact]
    public void EverythingToChooseHasAPicture()
    {
        string Name(string group, string item) =>
            "forge/thumbs/" + System.Text.RegularExpressions.Regex.Replace((group + "_" + item).ToLowerInvariant(), "[^a-z0-9]+", "_") + ".webp";
        string[] words = ["Iris", "Teeth", "Moves", "Stance", "Pattern", "Finish", "Badge"];
        var wanted = ForgePeople.Steps.SelectMany(ForgePeople.Slots).Except(words).Concat(ForgeKit.Slots).Append("Undersuit")
            .SelectMany(slot => _catalog.Items[slot].Select(o => Name(slot, o[0])))
            .Concat(new[] { ("Bodies", _people.Bodies), ("Faces", _people.Faces), ("Outfits", _people.Outfits) }
                .SelectMany(g => g.Item2.Select(r => Name(g.Item1, (r.Man ? "m_" : "f_") + r.Name))));
        Assert.Empty(wanted.Where(p => !_files.Exists(p)));
    }
}
