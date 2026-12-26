using System;
using Godot;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The menu over a running match (Escape): one dark column on the left, so the match stays visible beside it. It offers
/// what the classic <see cref="PauseMenu"/> offers, through the same commands; Join, Spectate, Quick menu and Leave
/// close the menu, the others open over it.
/// </summary>
public sealed partial class VxPauseMenu : MenuScreen, IPauseMenu
{
    private Control _root = null!;
    private Vector2 _window;
    private float _sizeSetting;
    private bool _campaign;
    private Control? _first, _overlay;
    private bool _swallowEscape;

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

    private static bool Campaign => MenuState.Cvars.GetFloat("g_campaign") != 0f;

    private void Build()
    {
        _window = VortexMenu.FitPixels(this, _root);
        _sizeSetting = MenuState.Cvars.GetFloat(Vx.SizeCvar);
        _campaign = Campaign;
        _overlay = null;
        foreach (Node n in _root.GetChildren()) { _root.RemoveChild(n); n.QueueFree(); }
        _root.Theme = Vx.Theme;

        var shade = new ColorRect { Color = Vx.A(Vx.Ink, 0.35f), MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
        _root.AddChild(shade);
        var side = new PanelContainer { MouseFilter = MouseFilterEnum.Stop }.At(0f, 0f, null, 0f, w: 470f);
        side.AddThemeStyleboxOverride("panel", new CutBox { Fill = Vx.Side });
        _root.AddChild(side);

        VBoxContainer col = Vx.Col(0f);
        side.AddChild(Vx.Scroll(Vx.Pad(col, 48f, 44f, 40f, 40f)));

        Texture2D? emblem = Vx.Svg("emblem", 40f), word = Vx.Svg("wordmark", 34f);
        var brand = new VxItem(0f, 48f, x =>
        {
            float ew = emblem?.GetWidth() ?? 0f;
            if (emblem is not null) x.DrawTexture(emblem, new Vector2(0f, Mathf.Round((x.Size.Y - emblem.GetHeight()) * 0.5f)));
            if (word is not null) x.DrawTexture(word, new Vector2(ew + Vx.F(12), Mathf.Round((x.Size.Y - word.GetHeight()) * 0.5f)));
        }) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
        col.AddChild(brand);
        col.AddChild(Vx.Gap(h: 34f));

        _first = Line(col, "Resume", () => Menu?.RequestResume(), main: true);
        if (_campaign) Line(col, "Restart level", Closing("resetmatch"));
        else Line(col, "Join the match", Closing("join"));
        Line(col, "Spectate", Closing("spec"));
        Line(col, "Quick menu", Closing("quickmenu"));
        Rule(col);
        Line(col, "Settings", () => MenuCommand.Run("menu_cmd directmenu settings"));
        Line(col, "Controls", () => MenuCommand.Run("menu_cmd directmenu inputsettings"));
        Line(col, "Player profile", () => MenuCommand.Run("menu_cmd directmenu profile"));
        Line(col, "Servers", () => MenuCommand.Run("menu_cmd directmenu servers"));
        Line(col, "Bot brain", () => MenuCommand.Run("menu_cmd directmenu BotPolicies"));
        Line(col, "Guide", () => MenuCommand.Run("menu_cmd directmenu guide"));
        Line(col, "Main menu", () => MenuCommand.Run("menu_cmd nexposee"));
        Rule(col);
        Line(col, _campaign ? "Leave the campaign" : "Leave the match", () => Menu?.RequestDisconnect());
        Line(col, "Quit the game", AskQuit);
    }

    private Action Closing(string command) => () => { MenuCommand.Run(command); Menu?.RequestResume(); };

    private static VxItem Line(Container col, string text, Action press, bool main = false)
    {
        string label = Localization.Tr(text);
        var it = new VxItem(0f, main ? 54f : 44f, x =>
        {
            if (main)
            {
                Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? Vx.Blue.Lightened(0.18f) : Vx.Blue, Vx.F(13));
                x.Put(Vx.F(20), x.Size.Y * 0.5f, label, Vx.Face.Display, 21f, Vx.OnBlue);
                return;
            }
            if (x.Hot)
            {
                x.DrawRect(x.Box, Vx.Light(0.12f));
                x.DrawRect(new Rect2(0f, 0f, Vx.L(4), x.Size.Y), Vx.Blue);
            }
            x.Put(Vx.F(20), x.Size.Y * 0.5f, label, Vx.Face.Semi, 24f, x.Hot ? Vx.White : Vx.ChipText);
        }, press) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        col.AddChild(it);
        if (main) col.AddChild(Vx.Gap(h: 12f));
        return it;
    }

    private static void Rule(Container col) =>
        col.AddChild(Vx.Pad(new ColorRect { Color = Vx.Line, CustomMinimumSize = new Vector2(0f, 1f), MouseFilter = MouseFilterEnum.Ignore }, 0f, 14f, 0f, 14f));

    public void AskQuit()
    {
        CloseOverlay();
        (VxPanel panel, Control calm) = VortexMenu.Question(VortexMenu.QuitTitle, null, CloseOverlay, VortexMenu.QuitAnswers);
        _root.AddChild(_overlay = VortexMenu.Veil(panel));
        Callable.From(() => { if (IsInstanceValid(calm)) calm.GrabFocus(); }).CallDeferred();
    }

    private void CloseOverlay()
    {
        if (_overlay is null) return;
        _overlay.QueueFree();
        _overlay = null;
        if (Vx.KeyNav) FocusFirst();
    }

    private void FocusFirst()
    {
        if (IsInstanceValid(this) && _first is not null && IsInstanceValid(_first) && _first.IsVisibleInTree()) _first.GrabFocus();
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree()) return;
        using var _ = Prof.Sample("vortexmenu");
        // The settings page opened from here can change the menu size; a map change can end a campaign.
        if (_sizeSetting != MenuState.Cvars.GetFloat(Vx.SizeCvar) || _campaign != Campaign)
            Build();
    }

    private bool OnTop => Menu is null || ReferenceEquals(Menu.Current, this);

    public override void _Input(InputEvent e)
    {
        if (!OnTop || !IsVisibleInTree() || VortexArena.Game.Console.ConsoleState.IsOpen) return;
        if (e is InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.B })
        {
            GetViewport().SetInputAsHandled();
            if (_overlay is not null) CloseOverlay(); else Menu?.RequestResume();
            return;
        }
        // The question owns Escape, both halves of it: the shell closes the menu on the release.
        if (e is InputEventKey { Keycode: Godot.Key.Escape, Echo: false } esc)
        {
            if (esc.Pressed && _overlay is not null) { CloseOverlay(); _swallowEscape = true; GetViewport().SetInputAsHandled(); }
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
