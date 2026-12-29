using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Menu;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The quick menu over a running match (Escape): one panel in the middle of the window, with the match dimmed around it.
/// On top is where you are (map, mode, playing or watching), below it what can be done about it. Which entries there are
/// is decided by <see cref="PauseMenuItems"/>; they run the same commands as the classic <see cref="PauseMenu"/>.
/// </summary>
public sealed partial class VxPauseMenu : MenuScreen, IPauseMenu
{
    private const float Wide = 680f, Head = 132f;

    private Control _root = null!;
    private Vector2 _window;
    private float _sizeSetting;
    private Shown _shown;
    private double _look;
    private Control? _first, _overlay, _before;
    private VxVoteBoard? _board;
    private bool _swallowEscape;

    /// <summary>Everything on the menu that can change while it is open.</summary>
    private readonly record struct Shown(PauseMenuState State, string Map, string Gametype, string Server);

    /// <summary>The in-match menu in the style the player picked.</summary>
    public static MenuScreen Create() => Vx.Enabled ? new VxPauseMenu() : new PauseMenu();

    protected override void BuildUi()
    {
        Name = "VxPauseMenu";
        MouseFilter = MouseFilterEnum.Stop;
        _root = new Control { Name = "Pixels", MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_root);
        Build();
        Resized += Build;
        if (Vx.KeyNav) Callable.From(FocusFirst).CallDeferred();
    }

    private static Shown Now()
    {
        (string map, string gametype, string server) = MenuCommand.MatchInfo?.Invoke() ?? ("", "", "");
        return new Shown(new PauseMenuState(
            Campaign: MenuState.Cvars.GetFloat("g_campaign") != 0f,
            Spectating: MenuCommand.IsSpectating?.Invoke() == true,
            Teamplay: MenuCommand.IsTeamplay?.Invoke() == true,
            Warmup: MenuCommand.IsWarmup?.Invoke() == true,
            Recording: MenuCommand.IsRecording?.Invoke() == true,
            CanVote: MenuCommand.Votes?.Invoke() is not null), map, gametype, server);
    }

    private void Build()
    {
        _window = VortexMenu.FitPixels(this, _root);
        _sizeSetting = MenuState.Cvars.GetFloat(Vx.SizeCvar);
        _shown = Now();
        _overlay = _before = null;
        _board = null;
        foreach (Node n in _root.GetChildren()) { _root.RemoveChild(n); n.QueueFree(); }
        _root.Theme = Vx.Theme;
        _root.AddChild(new ColorRect { Color = Vx.A(Vx.Ink, 0.45f), MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f));

        var panel = new PanelContainer { MouseFilter = MouseFilterEnum.Stop, CustomMinimumSize = new Vector2(Mathf.Min(Vx.F(Wide), _window.X), 0f) };
        panel.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Solid, Corner = 18f, Edge = Vx.Light(0.16f) });

        VBoxContainer col = Vx.Col(0f);
        IReadOnlyList<PauseMenuItem> items = PauseMenuItems.For(_shown.State);
        bool begun = false;
        foreach (PauseMenuGroup group in Enum.GetValues<PauseMenuGroup>())
        {
            List<PauseMenuItem> own = items.Where(i => i.Group == group).ToList();
            if (own.Count == 0) continue;
            if (begun) Rule(col);
            begun = true;
            if (own[0].Action == PauseMenuAction.Resume)
            {
                _first = Line(own[0].Label, () => Menu?.RequestResume(), main: true);
                col.AddChild(_first);
                if (own.Count > 1) col.AddChild(Vx.Gap(h: 10f));
                own.RemoveAt(0);
            }
            // Two beside each other; one left over takes the whole width.
            for (int i = 0; i < own.Count; i += 2)
            {
                if (i > 0) col.AddChild(Vx.Gap(h: 8f));
                col.AddChild(Vx.Row(8f,
                    Line(own[i].Label, Doing(own[i]), enabled: own[i].Enabled),
                    i + 1 < own.Count ? Line(own[i + 1].Label, Doing(own[i + 1]), enabled: own[i + 1].Enabled) : null));
            }
        }
        panel.AddChild(Vx.Col(0f, Header(), Vx.Pad(col, 28f, 24f, 28f, 28f)));

        // In the middle; in a window too low for it, it scrolls.
        var centre = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsVertical = SizeFlags.ExpandFill };
        centre.AddChild(panel);
        _root.AddChild(Vx.Scroll(centre).At(0f, 0f, 0f, 0f));
    }

    private Control Header()
    {
        Shown at = _shown;
        Texture2D? picture = Vx.MapPicture(at.Map), icon = at.Gametype.Length > 0 ? Vx.ModeIcon(at.Gametype) : null;
        string mode = VxServers.ModeName(at.Gametype), title = VxServers.MapTitle(at.Map);
        if (title.Length == 0) (title, mode) = (mode.Length > 0 ? mode : Localization.Tr("In a match"), "");
        string below = string.Join(", ", new[] { mode, at.Server }.Where(x => x.Length > 0)), badge = Localization.Tr(at.State.Badge);
        VxPaint.Tone tone = at.State.Recording || at.State.Campaign ? VxPaint.Tone.Cyan : at.State.Spectating ? VxPaint.Tone.Amber : VxPaint.Tone.Green;
        return new VxItem(0f, Head, x =>
        {
            float end = x.Size.X - Vx.F(28), left = Vx.F(28), cy = x.Size.Y * 0.5f;
            if (picture is not null)
            {
                VxPaint.Cover(x, picture, x.Box);
                Vx.GradientFill(x, x.Box, Vx.A(Vx.Ink, 0.94f), Vx.A(Vx.Ink, 0.55f));
            }
            else x.DrawRect(x.Box, Vx.Light(0.05f));
            x.DrawRect(new Rect2(0f, 0f, x.Size.X, Vx.L(4)), Vx.Blue);
            x.DrawRect(new Rect2(0f, x.Size.Y - 1f, x.Size.X, 1f), Vx.Line);
            if (icon is not null)
            {
                x.Icon(icon, left, cy, 56f, Vx.Frost);
                left += Vx.F(56 + 20);
            }
            float chip = VxPaint.ChipWidth(badge, 18f);
            VxPaint.Chip(x, end - chip, cy, badge, tone, size: 18f);
            float room = end - chip - Vx.F(20) - left;
            x.Put(left, below.Length > 0 ? cy - Vx.F(16) : cy, title, Vx.Face.Display, 34f, Vx.White, room);
            if (below.Length > 0) x.Put(left, cy + Vx.F(21), below, Vx.Face.Semi, 20f, Vx.ChipText, room);
        }) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
    }

    private Action Doing(PauseMenuItem item) => item.Action switch
    {
        PauseMenuAction.CallVote => AskVote,
        PauseMenuAction.Leave => () => Menu?.RequestDisconnect(),
        PauseMenuAction.Quit => AskQuit,
        _ => () => { MenuCommand.Run(item.Command); if (item.Closes) Menu?.RequestResume(); },
    };

    private static VxItem Line(string text, Action press, bool main = false, bool enabled = true)
    {
        string label = Localization.Tr(text);
        var item = new VxItem(0f, main ? 56f : 48f, x =>
        {
            float cy = x.Size.Y * 0.5f;
            if (main)
            {
                Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? Vx.Blue.Lightened(0.18f) : Vx.Blue, Vx.F(13));
                x.Put(0f, cy, label, Vx.Face.Display, 23f, Vx.OnBlue, x.Size.X, 0);
                return;
            }
            if (!enabled)
            {
                x.DrawRect(x.Box, Vx.Light(0.03f));
                x.Put(Vx.F(20), cy, label, Vx.Face.Semi, 21f, Vx.A(Vx.Muted, 0.55f), x.Size.X - Vx.F(30));
                return;
            }
            x.DrawRect(x.Box, Vx.Light(x.Down ? 0.2f : x.Hot ? 0.15f : 0.07f));
            if (x.Hot) x.DrawRect(new Rect2(0f, 0f, Vx.L(4), x.Size.Y), Vx.Blue);
            x.Put(Vx.F(20), cy, label, Vx.Face.Semi, 21f, x.Hot ? Vx.White : Vx.ChipText, x.Size.X - Vx.F(30));
        }, enabled ? press : null) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        if (!enabled)
        {
            item.FocusMode = FocusModeEnum.None;
            item.MouseFilter = MouseFilterEnum.Ignore;
        }
        return item;
    }

    private static void Rule(Container col) =>
        col.AddChild(Vx.Pad(new ColorRect { Color = Vx.Line, CustomMinimumSize = new Vector2(0f, 1f), MouseFilter = MouseFilterEnum.Ignore }, 0f, 16f, 0f, 16f));

    // --------------------------------------------------------------------------------- questions over the menu

    public void AskQuit()
    {
        (VxPanel panel, Control calm) = VortexMenu.Question(VortexMenu.QuitTitle, null, CloseOverlay, VortexMenu.QuitAnswers);
        Overlay(panel, calm);
    }

    private void AskVote()
    {
        if (MenuCommand.Votes?.Invoke() is not { } votes) return;
        var board = new VxVoteBoard(votes, _window, CloseOverlay, () =>
        {
            CloseOverlay();
            Menu?.RequestResume();
        });
        Overlay(board, null);
        _board = board;
    }

    private void Overlay(VxPanel panel, Control? focus)
    {
        CloseOverlay();
        _before = GetViewport().GuiGetFocusOwner();
        _root.AddChild(_overlay = VortexMenu.Veil(panel));
        if (focus is not null) Callable.From(() => { if (IsInstanceValid(focus) && focus.IsInsideTree()) focus.GrabFocus(); }).CallDeferred();
    }

    private void CloseOverlay()
    {
        if (_overlay is null) return;
        _overlay.QueueFree();
        _overlay = null;
        _board = null;
        if (!Vx.KeyNav) return;
        if (_before is not null && IsInstanceValid(_before) && _before.IsVisibleInTree()) _before.GrabFocus();
        else FocusFirst();
    }

    private void FocusFirst()
    {
        if (IsInstanceValid(this) && _first is not null && IsInstanceValid(_first) && _first.IsVisibleInTree()) _first.GrabFocus();
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree()) return;
        using var _ = Prof.Sample("vortexmenu");
        // The settings page opened from here can change the menu size.
        if (_sizeSetting != MenuState.Cvars.GetFloat(Vx.SizeCvar)) { Again(); return; }
        // The match goes on: it can begin, change its map, or take the player in. An open question is left alone.
        if ((_look += delta) < 0.25 || _overlay is not null) return;
        _look = 0;
        if (_shown != Now()) Again();
    }

    private void Again()
    {
        Build();
        if (Vx.KeyNav && OnTop) Callable.From(FocusFirst).CallDeferred();
    }

    private bool OnTop => Menu is null || ReferenceEquals(Menu.Current, this);

    public override void _Input(InputEvent e)
    {
        if (!OnTop || !IsVisibleInTree() || VortexArena.Game.Console.ConsoleState.IsOpen) return;
        if (e is InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.B })
        {
            GetViewport().SetInputAsHandled();
            if (_overlay is null) Menu?.RequestResume(); else if (_board?.Back() != true) CloseOverlay();
            return;
        }
        // The question owns Escape, both halves of it: the shell closes the menu on the release.
        if (e is InputEventKey { Keycode: Godot.Key.Escape, Echo: false } esc)
        {
            if (esc.Pressed && _overlay is not null) { if (_board?.Back() != true) CloseOverlay(); _swallowEscape = true; GetViewport().SetInputAsHandled(); }
            else if (!esc.Pressed && _swallowEscape) { _swallowEscape = false; GetViewport().SetInputAsHandled(); }
        }
        if (Vx.NavFrom(e, GetViewport()) is not { } now || now == Vx.KeyNav) return;
        Vx.KeyNav = now;
        Control? f = GetViewport().GuiGetFocusOwner();
        f?.QueueRedraw();
        if (!now || (f is not null && IsAncestorOf(f))) return;
        FocusFirst();
        GetViewport().SetInputAsHandled();      // the first press only shows where the keyboard is
    }
}
