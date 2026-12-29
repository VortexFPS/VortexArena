using System.Linq;
using VortexArena.Common.Menu;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Which entries the quick menu (Escape in a match) has, and what Escape opens.</summary>
public class PauseMenuItemsTests
{
    private static PauseMenuAction[] Actions(bool campaign = false, bool spectating = false, bool teamplay = false, bool warmup = false, bool recording = false) =>
        PauseMenuItems.For(new PauseMenuState(campaign, spectating, teamplay, warmup, recording)).Select(i => i.Action).ToArray();

    [Fact]
    public void Playing_HasSpectateAndNoJoin()
    {
        PauseMenuAction[] a = Actions();
        Assert.Contains(PauseMenuAction.Spectate, a);
        Assert.DoesNotContain(PauseMenuAction.Join, a);
    }

    [Fact]
    public void Spectating_HasJoinAndNoSpectate()
    {
        PauseMenuAction[] a = Actions(spectating: true, warmup: true);
        Assert.Contains(PauseMenuAction.Join, a);
        Assert.DoesNotContain(PauseMenuAction.Spectate, a);
        Assert.DoesNotContain(PauseMenuAction.Ready, a);
    }

    [Fact]
    public void ChangeTeamOnlyWithTeams_ReadyOnlyInWarmup()
    {
        Assert.DoesNotContain(PauseMenuAction.ChangeTeam, Actions());
        Assert.Contains(PauseMenuAction.ChangeTeam, Actions(teamplay: true));
        Assert.DoesNotContain(PauseMenuAction.Ready, Actions());
        Assert.Contains(PauseMenuAction.Ready, Actions(warmup: true));
    }

    [Fact]
    public void Campaign_RestartsInsteadOfVoting()
    {
        PauseMenuAction[] a = Actions(campaign: true, warmup: true);
        Assert.Contains(PauseMenuAction.RestartLevel, a);
        Assert.DoesNotContain(PauseMenuAction.CallVote, a);
        Assert.DoesNotContain(PauseMenuAction.Ready, a);
        Assert.DoesNotContain(PauseMenuAction.RestartLevel, Actions());
        Assert.Contains(PauseMenuAction.CallVote, Actions());
    }

    [Fact]
    public void Recording_OnlyResumesInTheMatchGroup() =>
        Assert.Equal(PauseMenuAction.Resume, PauseMenuItems.For(new PauseMenuState(false, true, true, true, true))
            .Single(i => i.Group == PauseMenuGroup.Match).Action);

    [Fact]
    public void CallVote_IsDisabledBeforeServerAcceptsPlayer()
    {
        PauseMenuItem beforeAccept = Assert.Single(
            PauseMenuItems.For(new PauseMenuState(false, false, false, false, false, CanVote: false)),
            i => i.Action == PauseMenuAction.CallVote);
        Assert.False(beforeAccept.Enabled);

        PauseMenuItem accepted = Assert.Single(
            PauseMenuItems.For(new PauseMenuState(false, false, false, false, false, CanVote: true)),
            i => i.Action == PauseMenuAction.CallVote);
        Assert.True(accepted.Enabled);
    }

    [Fact]
    public void EveryState_HasTheWaysOut_AndNoRetiredEntries()
    {
        for (int bits = 0; bits < 32; bits++)
        {
            var items = PauseMenuItems.For(new PauseMenuState((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0, (bits & 16) != 0));
            Assert.Equal(PauseMenuAction.Resume, items[0].Action);
            Assert.Equal(items.Count, items.Select(i => i.Action).Distinct().Count());
            foreach (PauseMenuAction way in new[] { PauseMenuAction.Settings, PauseMenuAction.MainMenu, PauseMenuAction.Leave, PauseMenuAction.Quit })
                Assert.Contains(items, i => i.Action == way);
            foreach (string gone in new[] { "Quick menu", "Guide", "Bot brain" })
                Assert.DoesNotContain(items, i => i.Label.Contains(gone, System.StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Badge_SaysWhatThePlayerDoes()
    {
        Assert.Equal("Playing", new PauseMenuState(false, false, false, false, false).Badge);
        Assert.Equal("Spectating", new PauseMenuState(false, true, false, false, false).Badge);
        Assert.Equal("Campaign", new PauseMenuState(true, false, false, false, false).Badge);
        Assert.Equal("Recording", new PauseMenuState(false, true, false, false, true).Badge);
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(1f, true)]
    [InlineData(float.NaN, false)]
    public void Escape_OpensTheQuickMenuUnlessSwitched(float value, bool mainMenu)
    {
        Assert.Equal("menu_escape_opens_main_menu", EscapeInMatch.Cvar);
        Assert.Equal(mainMenu, EscapeInMatch.OpensMainMenu(value));
    }
}
