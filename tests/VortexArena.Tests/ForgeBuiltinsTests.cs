using System.Numerics;
using System.Text;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The Player Forge characters that come with the game: names, and the files made for them in memory.</summary>
public class ForgeBuiltinsTests
{
    private static VirtualFileSystem Files()
    {
        var vfs = new VirtualFileSystem();
        Assert.True(vfs.Mount(TestPaths.CorePk3Dir));
        return vfs;
    }

    /// <summary>A flat picture of the right size: the game's decoder is Godot's, which tests do not have.</summary>
    private static (int Size, byte[] Grey) Flat(byte[] file)
    {
        int w, h;
        if (file[0] == 'R')
        {
            string kind = Encoding.ASCII.GetString(file, 12, 4);
            uint bits = BitConverter.ToUInt32(file, 21);
            (w, h) = kind switch
            {
                "VP8X" => (1 + (file[24] | file[25] << 8 | file[26] << 16), 1 + (file[27] | file[28] << 8 | file[29] << 16)),
                "VP8L" => (1 + (int)(bits & 0x3fff), 1 + (int)(bits >> 14 & 0x3fff)),
                _ => ((file[26] | file[27] << 8) & 0x3fff, (file[28] | file[29] << 8) & 0x3fff),
            };
        }
        else
        {
            int i = 2;
            while (file[i + 1] is < 0xC0 or > 0xC2)
                i += 2 + (file[i + 2] << 8 | file[i + 3]);
            (w, h) = (file[i + 7] << 8 | file[i + 8], file[i + 5] << 8 | file[i + 6]);
        }
        return (w, new byte[w * h]);
    }

    [Fact]
    public void EveryPresetHasOneNameAndTheListInCommonMatchesTheCatalog()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files)!;
        var presets = new ForgeCatalog(files).Presets;

        Assert.True(builtins.All.Count >= 31);
        // A server without the Forge data goes by ForgeModels.Slugs alone, so the two must not drift apart.
        Assert.Equal(ForgeModels.Slugs, builtins.All.Select(c => c.Slug));
        Assert.Equal(
            presets.Keys.Where(n => n != ForgeCatalog.Civilian).Order(StringComparer.Ordinal),
            builtins.All.Select(c => c.Design.Name).Order(StringComparer.Ordinal)
        );
        foreach (var c in builtins.All)
        {
            Assert.Equal("models/player/forge/" + c.Slug + ".iqm", c.ModelPath);
            Assert.Equal(c.Slug, ForgeBuiltins.SlugOf(c.ModelPath));
            Assert.Equal(c.Slug, ForgeBuiltins.Slug(c.Name));
            Assert.Same(c, builtins.Find(c.Slug));
            Assert.Same(c, builtins.Find(c.ModelPath));
            Assert.True(SpawnSystem.IsForgeModel(c.ModelPath));
            Assert.True(SpawnSystem.IsBuiltinForgeModel(c.ModelPath));
            Assert.False(string.IsNullOrWhiteSpace(c.Name));
            Assert.False(string.IsNullOrWhiteSpace(c.Category));
            Assert.False(string.IsNullOrWhiteSpace(c.Summary));
        }
        Assert.Equal(ForgeModels.HighVis, Assert.Single(builtins.All, c => c.IsHighVis).Slug);
    }

    [Fact]
    public void EveryCharacterHasAPortraitOfTheSameKind()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files)!;
        Assert.Contains(builtins.All, c => c.IsHighVis);
        foreach (var c in builtins.All)
        {
            Assert.Equal("forge/portraits/" + c.Slug + ".webp", c.Portrait);
            Assert.True(File.Exists(Path.Combine(TestPaths.CorePk3Dir, c.Portrait!)), c.Slug);
            byte[] webp = files.ReadBytes(c.Portrait!);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(webp, 0, 4));
            // The extended header: the only one that can say a lossy picture has a clear background.
            Assert.Equal("WEBPVP8X", Encoding.ASCII.GetString(webp, 8, 8));
            Assert.True((webp[20] & 0x10) != 0, c.Slug + " has no transparency");
            Assert.Equal((288, 288 * 288), (Flat(webp).Size, Flat(webp).Grey.Length));
        }
    }

    [Theory]
    [InlineData("models/player/erebus.iqm")]
    [InlineData("models/player/forge/nobody.iqm")]
    [InlineData("models/player/forge/meridian.md3")]
    [InlineData("models/player/forge/meridian_lod1.iqm")]
    [InlineData("models/player/forge/../erebus.iqm")]
    [InlineData("models/player/forge_0123456789abcg.iqm")]
    [InlineData("models/player/forge_0123.iqm")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherPathsAreNotForgeModels(string? path)
    {
        Assert.False(SpawnSystem.IsForgeModel(path));
        Assert.Null(ForgeModels.IdOf(path));
    }

    [Fact]
    public void IdsOfTheForgeModelCommandGoBothWays()
    {
        const string pack = "models/player/forge_0123456789abcd.iqm";
        Assert.True(SpawnSystem.IsForgeModel(pack));
        Assert.False(SpawnSystem.IsBuiltinForgeModel(pack));
        Assert.Equal("0123456789abcd", ForgeModels.IdOf(pack));
        Assert.Equal(pack, ForgeModels.FromId("0123456789abcd"));
        Assert.Equal("models/player/forge/vesper.iqm", ForgeModels.FromId("vesper"));
        Assert.Null(ForgeModels.FromId("../../autoexec"));
        Assert.Null(ForgeModels.FromId("nobody"));
        Assert.Null(ForgeModels.FromId(""));
    }

    [Fact]
    public void EveryCharacterLoadsLikeAnInstalledModel()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files, Flat)!;
        foreach (var c in builtins.All)
        {
            string path = c.ModelPath, stem = path[..^4];
            int last = int.MaxValue;
            string[]? surfaces = null;
            foreach (string level in new[] { "", "_lod1", "_lod2" })
            {
                Assert.True(files.Exists(stem + level + ".iqm"), c.Slug + level);
                var model = IqmReader.Read(files.ReadBytes(stem + level + ".iqm"));
                Assert.Equal(740, model.Frames.Length);
                Assert.True(model.Triangles.Length < last, c.Slug + level);
                last = model.Triangles.Length;
                // The game swaps the levels in place, so they have the same surfaces.
                string[] own = Array.ConvertAll(model.Meshes, m => m.Material);
                Assert.Equal(surfaces ??= own, own);
                foreach (string material in own)
                {
                    Assert.True(files.ResolveImage(material) != null, c.Slug + ": " + material);
                    Assert.True(files.ResolveImage(material + "_norm") != null, c.Slug + ": " + material);
                }
            }

            // A person of ordinary size, in the hull all players have.
            (Vector3 min, Vector3 max) = builtins.Bounds(path);
            Assert.InRange(max.Z - min.Z, 55f, 90f);
            Assert.InRange(max.X - min.X, 8f, 90f);
            Assert.InRange(max.Y - min.Y, 8f, 90f);

            var groups = FrameGroups.Parse(files.ReadText(path + ".framegroups"));
            Assert.Equal(groups.Count, builtins.Groups(c.Slug).Count);
            Assert.True(groups.Count > 20, c.Slug);
            Assert.All(groups, g => Assert.InRange(g.FirstFrame, 0, 739));
            Assert.Contains("bone_weapon bip01 r hand", files.ReadText(path + "_0.txt"));
            Assert.True(files.Exists(path + "_0.sounds"));
        }
    }

    [Fact]
    public void AModelIsKeptAndMadeAgainTheSame()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files)!;
        byte[] first = builtins.Iqm("meridian");
        Assert.Same(first, builtins.Iqm("models/player/forge/meridian.iqm"));
        Assert.Same(builtins.Meshes("meridian"), builtins.Meshes("meridian"));
        Assert.Equal(first, ForgeBuiltins.Attach(Files())!.Iqm("meridian"));
        // The recipe it was made from is still whole: others make the same model from it.
        Assert.Equal(new ForgeCatalog(files).Presets["Meridian"].Encode(), builtins.Find("meridian")!.Design.Encode());
    }

    [Fact]
    public void TexturesArePaintedWhenTheyAreRead()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files, Flat)!;
        string material = builtins.Material(ForgeModels.HighVis, ForgeMesh.Armor);
        int size = 0;
        foreach (string suffix in new[] { "", "_norm", "_glow", "_shirt", "_pants" })
        {
            string? path = files.ResolveImage(material + suffix);
            Assert.True(path != null, material + suffix);
            byte[] tga = files.ReadBytes(path!);
            int width = tga[12] | tga[13] << 8;
            Assert.Equal(18 + width * (tga[14] | tga[15] << 8) * (tga[16] / 8), tga.Length);
            size = Math.Max(size, width);
        }
        Assert.True(size >= 256);
        // Two characters never share a sheet.
        Assert.Equal(
            builtins.All.Count,
            builtins.All.Select(c => builtins.Material(c.Slug, ForgeMesh.Armor)).Distinct().Count()
        );
    }

    [Fact]
    public void DistinctSheetsPaintSafelyInParallel()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files, Flat)!;
        string[] paths = new[]
        {
            builtins.Material("meridian", ForgeMesh.Armor),
            builtins.Material("ranger", ForgeMesh.Armor),
            builtins.Material("meridian", ForgeMesh.Garment),
        }
        .SelectMany(m => new[] { m + ".tga", m + "_norm.tga", m + "_orm.tga" })
        .ToArray();

        var results = new byte[paths.Length][];
        System.Threading.Tasks.Parallel.For(0, paths.Length, i =>
        {
            results[i] = files.ReadBytes(paths[i]);
        });
        for (int i = 0; i < results.Length; i++)
            Assert.True(results[i].Length >= 18 + 3, paths[i]);
    }

    [Fact]
    public void AnUnknownCharacterIsAMissingFile()
    {
        using var files = Files();
        var builtins = ForgeBuiltins.Attach(files)!;
        Assert.False(files.Exists("models/player/forge/nobody.iqm"));
        Assert.Null(builtins.Find("nobody"));
        Assert.Null(builtins.Find(null));
        Assert.ThrowsAny<Exception>(() => builtins.Iqm("nobody"));
    }

    [Fact]
    public void WithoutTheForgeDataNothingIsOffered()
    {
        using var empty = new VirtualFileSystem();
        Assert.Null(ForgeBuiltins.Of(empty));
        Assert.Null(ForgeBuiltins.Attach(empty));
        Assert.False(empty.Exists(ForgeModels.Default));
        Assert.Empty(PlayerModelFiles.Forge(empty));
        Assert.Empty(PlayerModelFiles.Legacy(empty));
    }
}
