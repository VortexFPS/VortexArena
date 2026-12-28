using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Net;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>The signed-in player's account: how it is connected and where it is signed in. What needs a password or a second
/// thought is done on the account server's own pages, in the browser.</summary>
public sealed partial class AccountPage : VxPage
{
    private const float PageW = 1000f;
    private AccountView _shown = new(AccountState.Off);
    private int _seen = -1;

    public override string Shot => "friends";

    protected override void Build()
    {
        AccountDesk desk = PlayerAccount.Desk;
        _seen = desk.Revision;
        _shown = desk.View;
        AccountProfile? me = _shown.Profile;

        VBoxContainer col = Vx.Col(0f, Vx.Data(_shown.Name.Length > 0 ? _shown.Name : Localization.Tr("Account"), Vx.Face.Display, 38f));
        var rename = new VxButton("Change name", VxButton.Kind.Plain, 2, () => Page("/account/name"));
        First = rename;
        col.AddChild(Vx.Pad(Vx.Row(10f, rename, new VxButton("Sign out", VxButton.Kind.Plain, 2, desk.SignOut)), 0f, 14f, 0f, 30f));
        if (_shown.Problem is { } problem)
            col.AddChild(Vx.Pad(Vx.Row(14f, Vx.T(problem, Vx.Face.Body, 19f, Vx.Cyan), new VxButton("Try again", VxButton.Kind.Plain, 3, desk.Refresh)), 0f, 0f, 0f, 24f));

        if (me is not null)
        {
            if (me.Ban is { } ban)
            {
                string until = ban.Until is { } end ? $"{Localization.Tr("until")} {VxNews.Day(end.UtcDateTime)}" : Localization.Tr("for good");
                Label why = Vx.Data($"{Localization.Tr("This account is banned")} {until}: {ban.Reason}", Vx.Face.BodyBold, 19f, Vx.Cyan, wrap: true);
                col.AddChild(Vx.Pad(why, 0f, 0f, 0f, 24f));
            }
            col.AddChild(VxPanel.Heading("Connected", null, out _));
            string mail = Localization.Tr(!me.HasPassword ? "No password is set: you sign in through Steam." : me.EmailConfirmed ? "Email confirmed." : "Email not confirmed yet.");
            if (me.HasPassword) mail += " " + Localization.Tr(me.TwoStep ? "Two-step sign-in is on." : "Two-step sign-in is off.");
            Line(col, "Vortex account", mail, new VxButton("Manage in browser", VxButton.Kind.Plain, 3, () => Page("/account")));
            Line(col, "Steam", me.SteamConnectedAt is { } since ? $"{Localization.Tr("Connected:")} {VxNews.Day(since.UtcDateTime)}" : Localization.Tr("Not connected"),
                new VxButton(me.SteamConnectedAt is null ? "Connect in browser" : "Manage in browser", VxButton.Kind.Plain, 3, () => Page("/account")));
            string? key = PlayerAccount.KeyFingerprint;
            bool linked = me.Keys.Any(k => k.Fingerprint == key);
            Line(col, "Player key on this computer", Localization.Tr(key is null ? "The file with the key cannot be read." : "Servers know you by this key. It keeps your old stats and bans with you."),
                key is null ? null : linked ? Chip("Linked") : new VxButton("Link", VxButton.Kind.Primary, 3, AskLink));

            col.AddChild(Vx.Gap(h: 30f));
            int n = me.Sessions.Count;
            col.AddChild(VxPanel.Heading("Signed in on", $"{n} {Localization.Tr(n == 1 ? "place" : "places")}", out _));
            foreach (AccountSessionInfo s in me.Sessions.OrderByDescending(s => s.Current).ThenByDescending(s => s.LastUsedAt))
            {
                AccountSessionInfo it = s;
                string where = s.Kind == "web" ? "" : Localization.Tr("Game") + (s.Platform is { Length: > 0 } p ? $" ({p}). " : ". ");
                Line(col, s.Current ? Localization.Tr("This computer") : s.Name, $"{where}{Localization.Tr("Last used:")} {VxNews.Day(s.LastUsedAt.UtcDateTime)}",
                    new VxButton("Sign out", VxButton.Kind.Plain, 3, () => { if (it.Current) desk.SignOut(); else desk.EndSession(it.Id); }), translate: false);
            }
        }
        col.AddChild(Vx.Pad(Vx.Row(10f, new VxButton("Download my data", VxButton.Kind.Plain, 2, () => Page("/account/download")),
            new VxButton("Delete my account", VxButton.Kind.Plain, 2, () => Page("/account/delete")),
            Vx.Pad(Vx.T("Both open in your browser.", Vx.Face.Body, 18f, Vx.Muted), 10f, 0f, 0f, 0f)), 0f, 26f, 0f, 0f));

        float w = Mathf.Min(PageW, Wide - 60f);
        Area(Vx.Scroll(Vx.Pad(col, 48f, 36f, 48f, 24f)), (Wide - w) * 0.5f, SingleTop, null, Bottom, w: w, fill: Vx.Side);
    }

    private static void Line(VBoxContainer col, string title, string note, Control? end, bool translate = true)
    {
        VBoxContainer text = Vx.Col(2f, translate ? Vx.T(title, Vx.Face.Semi, 21f) : Vx.Data(title, Vx.Face.Semi, 21f).Clip(), Vx.Data(note, Vx.Face.Body, 18f, Vx.Muted, wrap: true));
        text.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        col.AddChild(Vx.Pad(Vx.Row(20f, text, end), 0f, 9f, 0f, 9f));
        col.AddChild(Vx.Rule());
    }

    private static Control Chip(string text)
    {
        text = Localization.Tr(text);
        var tag = new Control { CustomMinimumSize = new Vector2(VxPaint.ChipWidth(text), Vx.F(26)), SizeFlagsVertical = SizeFlags.ShrinkCenter, MouseFilter = MouseFilterEnum.Ignore };
        tag.Draw += () => VxPaint.Chip(tag, 0f, tag.Size.Y * 0.5f, text, VxPaint.Tone.Green);
        return tag;
    }

    private void Page(string path) => Host.ConfirmExternalLink(_shown.Server + path, PlayerAccount.Browse);

    private void AskLink() => Host.Ask("Link this computer's player key?",
        "Servers know you by this key. Its statistics then belong to your account, and so do its bans. A key can belong to one account only.",
        ("Link", () => PlayerAccount.Desk.LinkKey(PlayerAccount.Key)), ("Not now", () => { }));

    public override void Enter()
    {
        PlayerAccount.Desk.Refresh(); // the player may come back from changing something in the browser
        Tick(0);
    }

    public override void Tick(double delta)
    {
        AccountDesk desk = PlayerAccount.Desk;
        if (desk.Revision == _seen) return;
        _seen = desk.Revision;
        AccountView now = desk.View;
        if (now.State != AccountState.SignedIn)
        {
            Stale = true;
            Host.Go(now.State == AccountState.Off ? "home" : "signin");
            return;
        }
        if (now with { Busy = _shown.Busy } == _shown) return;
        bool had = GetViewport().GuiGetFocusOwner() is { } f && IsAncestorOf(f);
        Rebuild();
        if (had) First?.GrabFocus();
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", VortexMenu.InMatch ? "Back to the match" : "Home") };
    public override string Status() => PlayerAccount.Desk.View.Busy ? Localization.Tr("Asking the account server") : $"{Localization.Tr("Signed in as")} {_shown.Name}";
}
