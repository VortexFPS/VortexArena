using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Net;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Signing in to a player account. It happens in the browser; this page shows the code that proves the browser and the game
/// belong together, and leaves by itself once the browser has confirmed it.
/// </summary>
public sealed partial class SignInPage : VxPage
{
    private const float PanelW = 720f;
    private AccountView _shown = new(AccountState.Off);
    private int _seen = -1;
    private bool _steam;

    public override string Shot => "friends";

    protected override void Build()
    {
        AccountDesk desk = PlayerAccount.Desk;
        _seen = desk.Revision;
        _shown = desk.View;
        bool waiting = _shown.State is AccountState.Starting or AccountState.Waiting;

        VBoxContainer col = Vx.Col(10f, Vx.T("Sign in", Vx.Face.Display, 38f),
            Vx.Pad(Vx.T("An account keeps your friends, events and pickup matches with you on any computer. Your settings and matches work without one.", Vx.Face.Body, 20f, wrap: true), 0f, 0f, 0f, 16f));
        VxItem vortex = Way("emblem", "Vortex account", "Opens your browser. The game never sees your password.", true, waiting, () => Start(false));
        VxItem steam = Way(null, "Steam", "Signs you in through Steam, in your browser.", false, waiting, () => Start(true));
        VxItem none = Way(null, "Play without an account", "Servers, bots and quick play. You can sign in later.", false, false, () => { desk.CancelSignIn(); Host.Go("home"); });
        foreach (VxItem way in new[] { vortex, steam, none }) col.AddChild(way);
        First = waiting ? none : vortex;

        if (_shown.Problem is { } problem)
            col.AddChild(Vx.Pad(Vx.T(problem, Vx.Face.Body, 19f, Vx.Cyan, wrap: true), 0f, 14f, 0f, 0f));
        if (waiting)
        {
            col.AddChild(Vx.Pad(VxPanel.Heading("Waiting for your browser", null, out _), 0f, 22f, 0f, 0f));
            if (_shown.SignIn is { } asked)
            {
                Label hint = Vx.Data($"{Localization.Tr("Check that your browser shows the same code, or type it on your phone at")} {asked.TypePage}", Vx.Face.Body, 18f, Vx.Muted, wrap: true);
                hint.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                col.AddChild(Vx.Row(28f, Vx.Data(asked.UserCode, Vx.Face.Display, 48f), hint));
                First = new VxButton("Open the browser again", VxButton.Kind.Plain, 2, () => Open(asked));
            }
            HBoxContainer buttons = Vx.Row(10f, First == none ? null : First, new VxButton("Cancel", VxButton.Kind.Plain, 2, desk.CancelSignIn));
            col.AddChild(Vx.Pad(buttons, 0f, 14f, 0f, 0f));
        }

        var centre = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore }.At(0f, SingleTop, 0f, Bottom);
        var panel = new VxPanel(fill: Vx.Side, pad: 48f) { CustomMinimumSize = new Vector2(Vx.F(PanelW), 0f) };
        panel.Body.AddChild(Vx.Pad(col, 0f, 16f, 0f, 20f));
        centre.AddChild(panel);
        AddChild(centre);
    }

    private void Start(bool steam)
    {
        _steam = steam;
        PlayerAccount.Desk.SignIn(steam, url => Callable.From(() =>
        {
            if (IsInstanceValid(this) && IsInstanceValid(Host))
                Host.ConfirmExternalLink(url, PlayerAccount.Browse);
        }).CallDeferred());
    }

    private void Open(AccountSignIn asked) =>
        Host.ConfirmExternalLink(_steam ? $"{_shown.Server}/account/steam?next={Uri.EscapeDataString(asked.Page[_shown.Server.Length..])}" : asked.Page, PlayerAccount.Browse);

    private static VxItem Way(string? icon, string title, string note, bool primary, bool off, Action press)
    {
        (title, note) = (Localization.Tr(title), Localization.Tr(note));
        return new VxItem(0f, 84f, x =>
        {
            bool blue = primary && !x.Disabled;
            Color fill = blue ? Vx.Blue : Vx.Light(x.Disabled ? 0.05f : x.Hot ? 0.24f : 0.13f);
            if (blue && x.Hot) fill = fill.Lightened(0.18f);
            Vx.Cut(x.GetCanvasItem(), x.Box, fill, Vx.F(14));
            Color ink = blue ? Vx.OnBlue : x.Text;
            float at = Vx.F(24), room = x.Size.X - Vx.F(48);
            if (icon is not null && Vx.Svg(icon, 40f) is { } pic)
            {
                x.Icon(pic, at, x.Size.Y * 0.5f, 40f, ink);
                (at, room) = (at + Vx.F(60), room - Vx.F(60));
            }
            x.Put(at, x.Size.Y * 0.5f - Vx.F(15), title, Vx.Face.Display, 21f, ink, room);
            x.Put(at, x.Size.Y * 0.5f + Vx.F(16), note, Vx.Face.Body, 18f, blue ? Vx.OnBlue : x.Dim, room);
        }, press) { Disabled = off };
    }

    public override void Tick(double delta)
    {
        AccountDesk desk = PlayerAccount.Desk;
        if (desk.Revision == _seen) return;
        _seen = desk.Revision;
        AccountView now = desk.View;
        if (now.State is AccountState.SignedIn or AccountState.Off)
        {
            Stale = true;
            Host.Go(now.State == AccountState.Off ? "home" : "account");
            return;
        }
        if (now with { Busy = _shown.Busy } == _shown) return;
        bool had = GetViewport().GuiGetFocusOwner() is { } f && IsAncestorOf(f);
        Rebuild();
        if (had) First?.GrabFocus();
    }

    public override void Enter() => Tick(0);
    public override bool Back()
    {
        if (_shown.State is not (AccountState.Starting or AccountState.Waiting)) return false;
        PlayerAccount.Desk.CancelSignIn();
        return true;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("Esc", "Back") };
}
