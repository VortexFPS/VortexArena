using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Input;
using VortexArena.Common.Menu;
using VortexArena.Legacy.XonStat;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class MenuQuickChangesTests
{
    private static readonly string[] ExpectedHiddenNetNames =
    {
        "as",      // Assault
        "mayhem",  // Mayhem
        "tmayhem", // Team Mayhem
        "ka",      // Keepaway
        "tka",     // Team Keepaway
        "kh",      // Key Hunt
        "ons",     // Onslaught
        "rc",      // Combat Race (formerly Race)
        "surv",    // Survival
    };

    private static readonly string[] ExpectedVisibleNetNames =
    {
        "ca",
        "ctf",
        "cts",       // Race (formerly Race CTS)
        "dm",
        "dom",
        "duel",
        "editor",
        "freezetag",
        "inv",
        "lms",
        "nb",
        "tdm",
    };

    // ------------------------------------------------------------------------------- #7: gamemode visibility & renames

    [Fact]
    public void GameModes_RenameRaceCtsAndRace_AndHideExactNineModesInMenu()
    {
        GameRegistries.Bootstrap();

        // Renames
        GameType? cts = GameTypes.ByName("cts");
        GameType? rc = GameTypes.ByName("rc");
        Assert.NotNull(cts);
        Assert.NotNull(rc);
        Assert.Equal("Race", cts!.DisplayName);
        Assert.False(cts.IsHiddenInMenu);
        Assert.True(GameTypes.IsVisibleInMenu("cts"));
        Assert.False(GameTypes.IsHidden("cts"));

        Assert.Equal("Combat Race", rc!.DisplayName);
        Assert.True(rc.IsHiddenInMenu);
        Assert.False(GameTypes.IsVisibleInMenu("rc"));
        Assert.True(GameTypes.IsHidden("rc"));

        // XonStat display names match the rename
        Assert.Equal("Race", XonStatText.GametypeDisplayName("cts"));
        Assert.Equal("Combat Race", XonStatText.GametypeDisplayName("rc"));
        Assert.Equal("Combat Race", XonStatText.GametypeDisplayName("race"));

        // All 9 hidden modes remain registered (gameplay & console commands intact) but hidden from menus
        foreach (string net in ExpectedHiddenNetNames)
        {
            GameType? gt = GameTypes.ByName(net);
            Assert.NotNull(gt);
            Assert.True(gt!.IsHiddenInMenu, $"Expected gametype '{net}' ({gt.DisplayName}) to be hidden in menus.");
            Assert.True(GameTypes.IsHidden(net));
            Assert.False(GameTypes.IsVisibleInMenu(net));
        }

        // All visible modes remain visible in menus
        foreach (string net in ExpectedVisibleNetNames)
        {
            GameType? gt = GameTypes.ByName(net);
            Assert.NotNull(gt);
            Assert.False(gt!.IsHiddenInMenu, $"Expected gametype '{net}' ({gt.DisplayName}) to be visible in menus.");
            Assert.False(GameTypes.IsHidden(net));
            Assert.True(GameTypes.IsVisibleInMenu(net));
        }

        // Exact partition check across the full registry
        var actualHidden = GameTypes.All.Where(g => g.IsHiddenInMenu).Select(g => g.NetName).OrderBy(x => x).ToArray();
        Assert.Equal(ExpectedHiddenNetNames.OrderBy(x => x).ToArray(), actualHidden);

        var menuVisible = GameTypes.MenuVisible.Select(g => g.NetName).OrderBy(x => x).ToArray();
        Assert.Equal(ExpectedVisibleNetNames.OrderBy(x => x).ToArray(), menuVisible);
    }

    [Fact]
    public void DefaultGametypeVoteOptions_ContainNoHiddenModes()
    {
        GameRegistries.Bootstrap();
        string defaultVoteOptions = Cvars.Defaults.First(d => d.Name == "sv_vote_gametype_options").DefaultValue;
        Assert.False(string.IsNullOrWhiteSpace(defaultVoteOptions));
        foreach (string option in defaultVoteOptions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(GameTypes.IsVisibleInMenu(option), $"Default sv_vote_gametype_options contains hidden/unknown mode '{option}'.");
    }

    // ------------------------------------------------------------------------------- #33: default bind preset

    [Fact]
    public void DefaultBindPreset_BindsWeaponWheelToE_AndLastWeaponToQ_WithoutConflicts()
    {
        KeybindPresets.Preset vortex = KeybindPresets.ResolveOrDefault(KeybindPresets.DefaultId);
        Assert.Equal("+weapon_wheel", vortex.Overrides["E"]);
        Assert.Equal("+weapon_last_or_hook", vortex.Overrides["Q"]);

        // No duplicate command conflicts with F (+use), G (weapon_drop), etc.
        var binds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["E"] = "+hook",
            ["Q"] = "weapon_last",
            ["Z"] = "messagemode2",
            ["Y"] = "messagemode2",
            ["T"] = "messagemode",
            ["F"] = "+use",
            ["G"] = "weapon_drop",
            ["SHIFT"] = "+crouch",
        };
        KeybindPresets.ApplyOverrides(vortex, (k, cmd) => binds[k] = cmd, k => binds.Remove(k));

        Assert.Equal("+weapon_wheel", binds["E"]);
        Assert.Equal("+weapon_last_or_hook", binds["Q"]);
        Assert.Equal("+use", binds["F"]);
        Assert.Equal("weapon_drop", binds["G"]);
        Assert.Equal(KeybindPresets.DefaultId, KeybindPresets.Detect(k => binds.GetValueOrDefault(k) ?? ""));
    }

    // ------------------------------------------------------------------------------- #47: external link confirmation

    [Theory]
    [InlineData("https://github.com/VortexFPS/VortexArena/releases/tag/v0.2.0", true)]
    [InlineData("https://discord.gg/HnK4KfuQ2q", true)]
    [InlineData("https://www.gnu.org/licenses/gpl-3.0.html", true)]
    [InlineData("http://localhost:8080/account", true)]
    [InlineData("/home/player/.local/share/VortexArena/screenshots", false)]
    [InlineData(@"C:\Users\Player\XonData\screenshots", false)]
    [InlineData("file:///tmp/test.txt", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ExternalLinkGuard_IdentifiesOnlyExternalWebUrls(string target, bool expected)
    {
        Assert.Equal(expected, ExternalLinkGuard.IsExternalWebUrl(target));
    }

    [Fact]
    public void ExternalLinkGate_ConfirmAndCancelSemantics_AndLocalPathPassthrough()
    {
        var opened = new List<string>();
        var gate = new ExternalLinkGate();

        // External URL stages a confirmation prompt and does NOT open immediately.
        const string releaseUrl = "https://github.com/VortexFPS/VortexArena/releases/tag/v0.2.0";
        Assert.True(gate.RequestOpen(releaseUrl, opened.Add));
        Assert.Empty(opened);
        Assert.NotNull(gate.Pending);
        Assert.Equal("Open External Link?", gate.Pending!.Title);
        Assert.Contains("Vortex Arena", gate.Pending.Body);
        Assert.Equal(releaseUrl, gate.Pending.Url);
        Assert.Equal("Open Link", gate.Pending.OpenLabel);
        Assert.Equal("Cancel", gate.Pending.CancelLabel);

        // Cancel (or Escape) clears pending without opening anything.
        Assert.True(gate.Cancel());
        Assert.Null(gate.Pending);
        Assert.Empty(opened);
        Assert.False(gate.Confirm(opened.Add));
        Assert.Empty(opened);

        // Confirm opens exact URL once and clears pending.
        Assert.True(gate.RequestOpen(releaseUrl, opened.Add));
        Assert.True(gate.Confirm(opened.Add));
        Assert.Single(opened, releaseUrl);
        Assert.Null(gate.Pending);
        Assert.False(gate.Confirm(opened.Add));
        Assert.Single(opened);

        // Local filesystem folder is NOT blocked by the external-link prompt.
        opened.Clear();
        const string localFolder = "/home/player/XonData/screenshots";
        Assert.False(gate.RequestOpen(localFolder, opened.Add));
        Assert.Null(gate.Pending);
        Assert.Single(opened, localFolder);
    }

    [Fact]
    public void MenuExternalLinkButtons_RouteThroughConfirmation_AndLocalFolderStaysDirect()
    {
        string homePage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/HomePage.cs"));
        string creditsPage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/CreditsPage.cs"));
        string vortexMenu = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/VortexMenu.cs"));
        string accountPage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/AccountPage.cs"));
        string signInPage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/SignInPage.cs"));
        string disclaimer = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/dialogs/DialogDisclaimer.cs"));
        string screenshotsPage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/ScreenshotsPage.cs"));

        // External web buttons route through confirmation dialogs, not direct OS.ShellOpen calls.
        Assert.Contains("Host.ConfirmExternalLink(top.Url)", homePage);
        Assert.DoesNotContain("OS.ShellOpen", homePage);

        Assert.Contains("Host.ConfirmExternalLink(\"https://www.gnu.org/licenses/gpl-3.0.html\")", creditsPage);
        Assert.DoesNotContain("OS.ShellOpen", creditsPage);

        Assert.Contains("ConfirmExternalLink(\"https://discord.gg/HnK4KfuQ2q\")", vortexMenu);
        Assert.Contains("ConfirmExternalLink(\"https://discord.gg/BVHvsefBqp\")", vortexMenu);

        Assert.Contains("Host.ConfirmExternalLink(_shown.Server + path", accountPage);
        Assert.Contains("Host.ConfirmExternalLink(", signInPage);
        Assert.Contains("DialogExternalLinkConfirm", disclaimer);

        // Local folder action in ScreenshotsPage remains direct (unblocked).
        Assert.Contains("OS.ShellOpen(Folder)", screenshotsPage);
    }

    // ------------------------------------------------------------------------------- #51: remove "Earlier releases"

    [Fact]
    public void HomePage_DoesNotContainEarlierReleasesPanel()
    {
        string homePage = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game/menu/vortex/HomePage.cs"));
        Assert.DoesNotContain("Earlier releases", homePage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("What changed", homePage);
    }
}
