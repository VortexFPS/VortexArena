using Godot;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Game.Menu;

/// <summary>
/// Development-release disclaimer — the modal shown over the main menu on a plain launch, telling the player
/// this is a work-in-progress build and pointing them at the Discord servers for bug reports and community.
///
/// PORT-ONLY (no Base counterpart): Xonotic ships release builds and has no such dialog. Gated on
/// <c>cl_startup_disclaimer</c> (default 1, <see cref="VortexArena.Common.Services.CvarFlags.Save"/>): the
/// "Don't show this again" checkbox writes 0 and OK persists it, so the next launch skips straight to the menu.
/// Re-enable from the console with <c>set cl_startup_disclaimer 1</c>.
///
/// Pushed by <see cref="Shell"/> on the plain-menu boot path only — a <c>--map</c>/<c>--host</c>/<c>--connect</c>
/// boot, the model viewer and the dev <c>--menu-screen</c> route all bypass it, so automation and CI never
/// have to dismiss it. Reachable on demand for screenshots via <c>--menu-screen disclaimer</c>.
///
/// <see cref="ISelfFramedDialog"/>: it draws its own dim backdrop + centered panel, so
/// MenuRoot skips the outer frame rather than nesting a panel in a panel.
/// </summary>
public partial class DialogDisclaimer : MenuScreen, ISelfFramedDialog
{
    // Bug reports / support, and the general community server. Shown as buttons (keyboard-navigable, themed)
    // with the raw URL beneath each so it can still be copied by hand when OS.ShellOpen has no browser to hand
    // (headless, or a Linux box without xdg-open).
    private const string SupportUrl = "https://discord.gg/HnK4KfuQ2q";
    private const string CommunityUrl = "https://discord.gg/BVHvsefBqp";

    protected override void BuildUi()
    {
        Name = "DialogDisclaimer";

        // --- Self-drawn modal frame: dim backdrop, then a centered panel (the self-framed
        // branch, which is the port's established "modal over the menu" shape). ---
        var dim = new ColorRect
        {
            Color = new Color(0, 0, 0, 0.55f),
            MouseFilter = MouseFilterEnum.Stop,
        };
        dim.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(dim);

        var center = new CenterContainer();
        center.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(center);

        var panel = new PanelContainer();
        center.AddChild(panel);

        var margin = new MarginContainer();
        foreach (string side in new[] { "margin_left", "margin_right", "margin_top", "margin_bottom" })
            margin.AddThemeConstantOverride(side, 28);
        panel.AddChild(margin);

        var column = new VBoxContainer { CustomMinimumSize = new Vector2(620, 0) };
        column.AddThemeConstantOverride("separation", 14);
        margin.AddChild(column);

        // --- Heading ---
        column.AddChild(MakeTitle("Development Release"));

        var intro = Wrap(MakeLabel("This is a development build of Vortex Arena, not a finished game."));
        column.AddChild(intro);

        column.AddChild(Ui.Spacer());

        // --- What to expect ---
        column.AddChild(Bullet("This is a work in progress — expect rough edges."));
        column.AddChild(Bullet("Some features are incomplete, and some may be broken outright."));
        column.AddChild(Bullet("Performance, balance, and content all still change between builds."));
        column.AddChild(Bullet("If you run into something broken, please report it on our Discord."));

        column.AddChild(Ui.Spacer());

        // --- Discord ---
        column.AddChild(MakeHeader("Join us on Discord"));
        column.AddChild(Wrap(MakeLabel(
            "Bug reports and support go to the first server; general chat, news and finding games happen on the second.")));

        column.AddChild(LinkRow("Support server — report a bug or get help", SupportUrl));
        column.AddChild(LinkRow("Community server — chat and find games", CommunityUrl));

        column.AddChild(Ui.Spacer());

        // --- Dismiss ---
        // INVERTED cvar binding: the checkbox is the negative of the cvar, so checking it ("don't show this
        // again") writes cl_startup_disclaimer 0 and unchecking restores 1. CvarCheckBox matches `on` by exact
        // string when it isn't "1", which is exactly the "0"/"1" pair below, and marks the cvar archived on
        // every write — OK then flushes it to config.cfg.
        column.AddChild(Widgets.CheckBox("cl_startup_disclaimer", "Don't show this again",
            "Skip this notice on future launches (console: set cl_startup_disclaimer 1 to restore it)",
            on: "0", off: "1"));

        var ok = MakeButton("OK", OnOk);
        ok.Name = "DisclaimerOK";
        column.AddChild(MakeButtonBar(ok));
        // Escape is inert at the main menu (Shell ignores it outside a match), so OK is the only way out —
        // focus it so Enter/gamepad-A dismisses without reaching for the mouse.
        Menu?.FocusOnOpen(ok);
    }

    /// <summary>A "• text" list item: an untranslated bullet glyph beside a wrapped, translated body label.</summary>
    private static HBoxContainer Bullet(string text)
    {
        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);

        var glyph = new Label { Text = "•", VerticalAlignment = VerticalAlignment.Top };
        glyph.AddThemeColorOverride("font_color", Accent);
        row.AddChild(glyph);

        row.AddChild(Wrap(MakeLabel(text)));
        return row;
    }

    /// <summary>
    /// A Discord entry: a themed button that opens the invite, inset from the dialog's text column so it reads
    /// as an action rather than as another full-width block.
    ///
    /// <para>The raw <c>discord.gg/…</c> URL used to be printed under each button as a copy-by-hand fallback.
    /// It is gone: two lines of unreadable invite code in the middle of the dialog cost more than they bought,
    /// and the destination is still visible on hover (the tooltip) for anyone who wants to check it before
    /// clicking.</para>
    /// </summary>
    private MarginContainer LinkRow(string label, string url)
    {
        // Inset both sides so the buttons stay centred in the column with air around them.
        var inset = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        inset.AddThemeConstantOverride("margin_left", 90);
        inset.AddThemeConstantOverride("margin_right", 90);

        var button = MakeButton(label, () => ConfirmOpenUrl(url));
        button.TooltipText = url;   // the destination, on demand, without spending a line on it
        button.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        inset.AddChild(button);

        return inset;
    }

    private void ConfirmOpenUrl(string url)
    {
        if (Menu is not null)
            Menu.Push(new DialogExternalLinkConfirm(url, OpenUrl));
        else
            OpenUrl(url);
    }

    /// <summary>Hand the invite to the OS browser. Logged so a failure to launch one is visible in the console.</summary>
    private static void OpenUrl(string url)
    {
        Log.Info($"[menu] opening {url}");
        Error err = OS.ShellOpen(url);
        if (err != Error.Ok)
            Log.Warn($"[menu] could not open {url} ({err}) — copy the address from the dialog instead.");
    }

    /// <summary>Let a body label wrap inside the fixed-width modal column instead of stretching it.</summary>
    private static Label Wrap(Label label)
    {
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        return label;
    }

    // The checkbox already wrote (and archived) the cvar; persist it so the choice survives the process.
    // SaveUserConfig no-ops under the automation guards (--no-save-config / --quit-after-seconds / …), so a
    // CI run that dismisses this dialog never leaves the flag behind.
    private void OnOk()
    {
        MenuState.SaveUserConfig();
        GoBack();
    }
}
