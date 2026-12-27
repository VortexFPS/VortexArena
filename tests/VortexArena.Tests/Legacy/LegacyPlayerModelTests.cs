using System;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Menu;
using Xunit;

namespace VortexArena.Tests.Legacy;

/// <summary>
/// Stock Xonotic servers do not have Player Forge characters: there <c>_cl_legacy_playermodel</c> stands in for one,
/// and choosing a model there leaves the Forge character alone.
/// </summary>
public sealed class LegacyPlayerModelTests
{
    private const string Nyx = "models/player/nyx.iqm", Erebus = "models/player/erebus.iqm", Umbra = "models/player/umbra.iqm";

    private static CvarService Player(string model, string legacy = Nyx, string legacySkin = "1")
    {
        CvarService player = new();
        player.Register("_cl_playermodel", ForgeModels.Default);
        player.Register("_cl_playerskin", "0");
        player.Register("_cl_legacy_playermodel", Erebus);
        player.Register("_cl_legacy_playerskin", "0");
        player.Set("_cl_playermodel", model);
        player.Set("_cl_legacy_playermodel", legacy);
        player.Set("_cl_legacy_playerskin", legacySkin);
        return player;
    }

    [Theory]
    [InlineData("models/player/forge/meridian.iqm", Nyx, Nyx, "1")]
    [InlineData("models/player/forge_0123456789abcd.iqm", Nyx, Nyx, "1")]
    [InlineData("", Nyx, Nyx, "1")]
    [InlineData(Umbra, Nyx, Umbra, "0")]
    [InlineData("models/player/forge/meridian.iqm", "", Erebus, "1")]
    [InlineData("models/player/forge/meridian.iqm", "models/player/forge/vesper.iqm", Erebus, "1")]
    public void AForgeCharacterIsReplacedAndAStockModelIsNot(string own, string legacy, string model, string skin) =>
        Assert.Equal((model, skin), LegacyPlayerCvars.Appearance(Player(own, legacy)));

    [Fact]
    public void LiveChangesReachTheSessionUnderBothNames()
    {
        CvarService player = Player("models/player/forge/vesper.iqm"), session = new();
        CsqcEngineCvars.Register(session);
        using IDisposable names = LegacyConsole.BindVirtualCvars(session);
        LegacyPlayerCvars.CopyAppearance(player, session);
        using LegacyCvarSync sync = new(player, session, _ => { });
        void Shows(string model, string skin)
        {
            Assert.Equal(model, session.GetString("_cl_playermodel"));
            Assert.Equal(model, session.GetString("playermodel"));
            Assert.Equal(skin, session.GetString("_cl_playerskin"));
            Assert.Equal(skin, session.GetString("playerskin"));
        }

        Shows(Nyx, "1");
        player.Set("_cl_legacy_playermodel", Umbra);
        player.Set("_cl_legacy_playerskin", "2");
        Shows(Umbra, "2");
        player.Set("_cl_playermodel", "models/player/forge/cipher.iqm"); // another character: the same stand-in
        Shows(Umbra, "2");
        player.Set("_cl_playermodel", Nyx);
        Shows(Nyx, "0");
        player.Set("_cl_playermodel", ForgeModels.Default);
        Shows(Umbra, "2");
    }

    [Fact]
    public void AModelChosenInTheSessionIsKeptForStockServersOnly()
    {
        CvarService player = Player("models/player/forge/vesper.iqm"), session = new();
        CsqcEngineCvars.Register(session);
        using IDisposable names = LegacyConsole.BindVirtualCvars(session);
        LegacyPlayerCvars.CopyAppearance(player, session);
        using LegacyCvarSync sync = new(player, session, _ => { });

        session.Set("playermodel", Umbra);
        session.Set("playerskin", "2");
        Assert.Equal("models/player/forge/vesper.iqm", player.GetString("_cl_playermodel"));
        Assert.Equal("0", player.GetString("_cl_playerskin"));
        Assert.Equal(Umbra, player.GetString("_cl_legacy_playermodel"));
        Assert.Equal("2", player.GetString("_cl_legacy_playerskin"));

        player.Set("_cl_playermodel", Nyx); // a stock model of one's own is what both menus change
        session.Set("playermodel", Erebus);
        Assert.Equal(Erebus, player.GetString("_cl_playermodel"));
        Assert.Equal(Umbra, player.GetString("_cl_legacy_playermodel"));
    }
}
