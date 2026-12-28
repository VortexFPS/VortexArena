using System.Text.Json;
using VortexArena.Common.Config;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Vfs;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>What players and bots look like who have chosen nothing, and the lists of models to choose from.</summary>
[Collection("GlobalState")]
public class PlayerModelDefaultsTests
{
    private static string? Disk(string path)
    {
        string full = Path.Combine(TestPaths.CorePk3Dir, path);
        return File.Exists(full) ? File.ReadAllText(full) : null;
    }

    private static GameWorld World()
    {
        var world = new GameWorld(new CollisionWorld()) { MapName = "boil", ConfigReader = Disk };
        world.Boot("dm");
        return world;
    }

    [Fact]
    public void TheShippedConfigsDefaultToAForgeCharacter()
    {
        var cvars = new CvarService();
        ConfigLoader.LoadServerConfig(cvars, Disk);
        Assert.Equal(ForgeModels.Default, SpawnSystem.DefaultPlayerModel);
        Assert.Equal(ForgeModels.Default, cvars.GetString("sv_defaultplayermodel"));
        cvars.Register("_cl_playermodel", ""); // the client does; a config sets only what exists
        ConfigLoader.Load(cvars, Disk, ConfigLoader.CommonEntry, ConfigLoader.VortexCommonEntry);
        Assert.Equal(ForgeModels.Default, cvars.GetString("_cl_playermodel"));

        using JsonDocument stage = JsonDocument.Parse(Disk("menu/stage.json")!);
        string text = stage.RootElement.GetRawText();
        Assert.Contains("\"forge/meridian\"", text);
        Assert.DoesNotContain("erebus", text);
    }

    [Fact]
    public void AllEighteenBotsAreDressedAndNoTwoAlike()
    {
        string[][] rows = Disk("bots.txt")!.Split('\n')
            .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith("//"))
            .Select(l => l.Split('\t')).ToArray();
        Assert.Equal(18, rows.Length);
        string[] models = rows.Select(r => "models/player/" + r[1] + ".iqm").ToArray();
        Assert.All(models, m => Assert.True(SpawnSystem.IsBuiltinForgeModel(m), m));
        Assert.Equal(18, models.Distinct().Count());
        Assert.DoesNotContain(ForgeModels.PathOf(ForgeModels.HighVis), models);
        // The menu paints this list ahead of the first match.
        Assert.Equal(models.Order(), ForgeModels.BotSlugs.Select(ForgeModels.PathOf).Order());
        Assert.Equal(models.Order(), World().Bots.CandidateModelPaths().Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BotsWearForgeCharactersWithAndWithoutBotsTxt(bool file)
    {
        var world = new GameWorld(new CollisionWorld())
        {
            MapName = "boil",
            ConfigReader = path => path == "bots.txt" && !file ? null : Disk(path),
        };
        world.Boot("dm");
        Assert.All(world.Bots.CandidateModelPaths(), m => Assert.True(SpawnSystem.IsBuiltinForgeModel(m), m));
        Assert.NotEmpty(world.Bots.CandidateModelPaths());
        foreach (string? name in new[] { null, null, "Somebody" })
        {
            Player bot = world.Bots.AddBot(name)!.Bot;
            SpawnSystem.ApplyPlayerModel(bot);
            Assert.True(SpawnSystem.IsBuiltinForgeModel(bot.Model), bot.NetName + ": " + bot.Model);
        }
    }

    [Fact]
    public void AServerWithoutTheForgeDataStillAcceptsBuiltinsAndAsksForPacks()
    {
        GameWorld world = World();
        world.PlayerAssetExists = _ => false;
        var player = new Player { PlayerId = 1, NetName = "Test" };
        void Send(string line) => world.Commands.Execute(line, isServerConsole: false, caller: player);

        foreach (string slug in ForgeModels.Slugs)
        {
            Send("forge_model " + slug);
            Assert.Equal(ForgeModels.PathOf(slug), player.ForgeModel);
            SpawnSystem.ApplyPlayerModel(player);
            Assert.Equal(ForgeModels.PathOf(slug), player.Model);
            Assert.Equal(0f, (float)player.Skin);
        }
        Send("forge_model nobody");
        Send("forge_model 0123456789abcd");
        Assert.Equal(ForgeModels.PathOf(ForgeModels.Slugs[^1]), player.ForgeModel);
        Send("forge_model off");
        Assert.Empty(player.ForgeModel);
    }

    [Fact]
    public void AStockModelIsStillAChoice()
    {
        GameWorld world = World();
        string previous = Api.Cvars.GetString("sv_defaultcharacter");
        try
        {
            Api.Cvars.Set("sv_defaultcharacter", "0");
            world.PlayerAssetExists = path => path.StartsWith("models/player/erebus.iqm", StringComparison.Ordinal);
            var player = new Player { PlayerId = 1, NetName = "Test" };
            SpawnSystem.ApplyPlayerModel(player);
            Assert.Equal(ForgeModels.Default, player.Model);
            world.Commands.Execute("playermodel erebus", isServerConsole: false, caller: player);
            SpawnSystem.ApplyPlayerModel(player);
            Assert.Equal("models/player/erebus.iqm", player.Model);
            world.Commands.Execute("playermodel models/player/forge/vesper.iqm", isServerConsole: false, caller: player);
            SpawnSystem.ApplyPlayerModel(player);
            Assert.Equal("models/player/forge/vesper.iqm", player.Model);
        }
        finally
        {
            Api.Cvars.Set("sv_defaultcharacter", previous);
        }
    }

    [Theory]
    [InlineData("models/player/nyx.iqm", 1, "models/player/nyx.iqm", 1)]
    [InlineData("models/player/forge/vesper.iqm", 1, "models/player/forge/vesper.iqm", 0)]
    [InlineData("", 0, ForgeModels.Default, 0)]
    [InlineData("models/player/nyx.iqm; kill", 0, ForgeModels.Default, 0)]
    public void TheCharacterSavedInTheProfileReachesTheServer(string saved, int skin, string worn, int wornSkin)
    {
        GameWorld world = World();
        world.PlayerAssetExists = _ => true;
        string previous = Api.Cvars.GetString("sv_defaultcharacter");
        try
        {
            Api.Cvars.Set("sv_defaultcharacter", "0");
            var player = new Player { PlayerId = 1, NetName = "Test" };
            foreach (string command in ForgeModels.ChoiceCommands(saved, skin))
                world.Commands.Execute(command, isServerConsole: false, caller: player);
            SpawnSystem.ApplyPlayerModel(player);
            Assert.Equal(worn, player.Model);
            Assert.Equal(wornSkin, (int)player.Skin);
        }
        finally
        {
            Api.Cvars.Set("sv_defaultcharacter", previous);
        }
    }

    [Fact]
    public void ForgeAndLegacyModelsAreSeparateLists()
    {
        // Two small packs beside the real data: an exported character and a stock model with a hidden skin.
        string root = Path.Combine(Path.GetTempPath(), "va-models-" + Guid.NewGuid().ToString("N"));
        string players = Path.Combine(root, "models", "player");
        Directory.CreateDirectory(players);
        try
        {
            File.WriteAllText(Path.Combine(players, "forge_0123456789abcd.iqm_0.txt"), "name My Own\nspecies human\n");
            File.WriteAllText(Path.Combine(players, "teststock.iqm_0.txt"), "name Stock\nspecies human\n");
            File.WriteAllText(Path.Combine(players, "teststock.iqm_1.txt"), "name Secret\nspecies human\nhidden 1\n");
            using var files = new VirtualFileSystem();
            Assert.True(files.Mount(TestPaths.CorePk3Dir));
            Assert.True(files.Mount(root));
            ForgeBuiltins.Attach(files);

            List<PlayerModelFile> forge = PlayerModelFiles.Forge(files), legacy = PlayerModelFiles.Legacy(files);
            Assert.Equal(ForgeModels.Slugs, forge.Take(ForgeModels.Slugs.Count).Select(m => m.Builtin!.Slug));
            PlayerModelFile own = Assert.Single(forge.Skip(ForgeModels.Slugs.Count), m => m.Name == "My Own");
            Assert.True(own is { IsForge: true, IsCustom: true, Builtin: null });
            Assert.All(forge, m => Assert.True(m.IsForge));

            Assert.All(legacy, m => Assert.False(m.IsForge));
            Assert.Contains(legacy, m => m is { Model: "models/player/teststock.iqm", Skin: 0, Name: "Stock" });
            Assert.DoesNotContain(legacy, m => m.Name == "Secret");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
