using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Net;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The country a player can choose to show: what counts as one, who gets to know it, and how it travels.</summary>
[Collection("GlobalState")]
public class CountryTests
{
    [Theory]
    [InlineData("de", "de")]
    [InlineData(" DE ", "de")]
    [InlineData("GB-ENG", "gb-eng")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("none", "")]
    [InlineData("zz", "")]
    [InlineData("../../icon", "")]
    public void Normalize_KeepsOnlyListedCodes(string? given, string code) => Assert.Equal(code, Countries.Normalize(given));

    [Fact]
    public void EveryCountryHasAPicture_AndEveryPictureACountry()
    {
        string folder = Path.Combine(TestPaths.RepoRoot, "data", "core.pk3dir", "gfx", "flags");
        Assert.Equal(Countries.All.Select(c => c.Code).Order(), Directory.GetFiles(folder, "*.png").Select(f => Path.GetFileNameWithoutExtension(f)!).Order());
    }

    [Fact]
    public void Client_SendsItsCountryOnlyWhenAllowed()
    {
        Assert.Equal("se", Countries.Outgoing("SE", allowed: true));
        // Never empty: the client skips empty values, and the server would go on showing the old one.
        Assert.Equal(Countries.None, Countries.Outgoing("SE", allowed: false));
        Assert.Equal(Countries.None, Countries.Outgoing("", allowed: true));
    }

    [Fact]
    public void Server_KeepsTheCountryUntilThePlayerTakesItBack()
    {
        var previous = Api.Services;
        try
        {
            var world = new GameWorld(new CollisionWorld()) { MapName = "stormkeep" };
            world.Boot("dm");
            var player = new Player { Flags = EntFlags.Client };
            void Send(string value) => world.Commands.Execute($"sentcvar cl_country {value}", isServerConsole: false, caller: player);

            Assert.Equal("", world.Commands.CountryOf(player));
            Send("FI");
            Assert.Equal("fi", world.Commands.CountryOf(player));

            world.Services.Cvars.Set("sv_country_flags", "0");
            Assert.Equal("", world.Commands.CountryOf(player));
            world.Services.Cvars.Set("sv_country_flags", "1");

            Send(Countries.None);
            Assert.Equal("", world.Commands.CountryOf(player));
            Send("../secret");
            Assert.Equal("", world.Commands.CountryOf(player));
        }
        finally
        {
            Api.Services = previous;
        }
    }

    [Fact]
    public void ScoreboardRow_CarriesTheCountry_AndDropsOneThatIsNotListed()
    {
        ScoreRowWire Row(int id, string country) => new(id, System.Array.Empty<int>(), $"player{id}", country: country);
        var w = new BitWriter(512);
        ScoreboardBlock.Serialize(w, new[] { Row(1, "gb-wls"), Row(2, ""), Row(3, "../../x") }, new List<(int, int)>());
        var r = new BitReader(w.WrittenSpan.ToArray());
        ScoreboardWire? board = ScoreboardBlock.Deserialize(ref r);

        Assert.NotNull(board);
        Assert.Equal(new[] { "gb-wls", "", "" }, board.Rows.Select(row => row.Country));
        Assert.Equal(new[] { "player1", "player2", "player3" }, board.Rows.Select(row => row.Name));
    }
}
