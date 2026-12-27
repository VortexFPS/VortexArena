using System;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Input;
using VortexArena.Common.Menu;
using VortexArena.Engine.Console;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Picking a team over the running match: a ribbon with the score along the top, and one row of banners along the bottom
/// with auto-join in the middle and the teams to its sides. Everything between stays clear, so the match can be watched
/// while choosing. One key press is enough for each choice. The rules, the keys and the places are in
/// <see cref="TeamSelectModel"/>; this draws them and sends the commands.
/// </summary>
public sealed partial class VxTeamSelect : MenuScreen, ISelfFramedDialog
{
    private Control _root = null!;
    private Vector2 _window;
    private float _sizeSetting;
    private TeamSelectModel _model = null!;
    private TeamSelectLayout _layout = null!;
    private VxItem? _auto;
    private double _look, _refusedFor;
    private string _refusal = "";
    private bool _done;
    private (string Teams, string Spectate) _built;     // what decides the boxes, as they stand now

    /// <summary>The team selection in the style the player picked.</summary>
    public static MenuScreen Create() => Vx.Enabled ? new VxTeamSelect() : new DialogTeamSelect();

    protected override void BuildUi()
    {
        Name = "VxTeamSelect";
        MouseFilter = MouseFilterEnum.Stop;
        _root = new Control { Name = "Pixels", MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_root);
        Build();
        Resized += Build;
        if (Vx.KeyNav) Callable.From(FocusAuto).CallDeferred();
    }

    private static TeamSelectModel Now() => new(MenuCommand.Match?.Invoke() ?? new MatchSnapshot(), Localization.Tr);

    private static (string, string) Boxes(TeamSelectModel m) => (string.Join(",", m.Teams.Select(t => t.Id)), m.SpectateLabel);

    private void Build()
    {
        _window = VortexMenu.FitPixels(this, _root);
        _sizeSetting = MenuState.Cvars.GetFloat(Vx.SizeCvar);
        _model = Now();
        _built = Boxes(_model);
        _layout = TeamSelectModel.Layout(_window.X, _window.Y, Vx.S, _model.Teams.Count);
        foreach (Node n in _root.GetChildren()) { _root.RemoveChild(n); n.QueueFree(); }
        _root.Theme = Vx.Theme;

        Place(new VxItem(0f, 0f, PaintRibbon), _layout.Ribbon, passive: true);
        Place(new VxItem(0f, 0f, PaintPrompt), _layout.Prompt, passive: true);
        // Left to right, so that the arrow keys and Tab go the way the banners stand.
        int left = TeamSelectModel.OnLeft(_model.Teams.Count);
        for (int i = 0; i < left; i++) AddTeam(i);
        _auto = Place(new VxItem(0f, 0f, PaintAuto, () => Choose(new TeamChoice(TeamChoiceKind.Auto))), _layout.Auto);
        for (int i = left; i < _model.Teams.Count; i++) AddTeam(i);

        HBoxContainer hints = Vx.Row(12f, Vx.Spring(),
            Hint("S", "X360_Y", () => _model.SpectateLabel, new TeamChoice(TeamChoiceKind.Spectate)),
            Hint("Esc", GamepadKeys.B, () => Localization.Tr("Back"), new TeamChoice(TeamChoiceKind.Close)), Vx.Spring());
        hints.Position = new Vector2(Mathf.Round(_layout.Hints.X), Mathf.Round(_layout.Hints.Y));
        hints.Size = new Vector2(_layout.Hints.W, _layout.Hints.H);
        _root.AddChild(hints);
    }

    private VxItem Place(VxItem item, TeamBox box, bool passive = false)
    {
        item.Position = new Vector2(Mathf.Round(box.X), Mathf.Round(box.Y));
        item.Size = new Vector2(Mathf.Round(box.W), Mathf.Round(box.H));
        if (passive) (item.FocusMode, item.MouseFilter) = (FocusModeEnum.None, MouseFilterEnum.Ignore);
        _root.AddChild(item);
        return item;
    }

    private void AddTeam(int at)
    {
        int team = _model.Teams[at].Id;
        Place(new VxItem(0f, 0f, x => PaintTeam(x, team), () => Choose(new TeamChoice(TeamChoiceKind.Team, team))), _layout.Teams[at]);
    }

    private VxItem Hint(string key, string pad, Func<string> text, TeamChoice choice)
    {
        string Cap() => Vx.OnPad ? BindHints.Label(pad) : key;
        const float size = 19f;
        return new VxItem(0f, 40f, x =>
        {
            float cy = x.Size.Y * 0.5f;
            Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? Vx.A(Vx.Ink.Lerp(Vx.Blue, 0.35f), 0.92f) : Vx.A(Vx.Ink, 0.66f), Vx.F(9));
            float cap = VxPaint.KeyCap(x, Vx.F(12), cy, Cap(), 17f);
            x.Put(Vx.F(12 + 10) + cap, cy, text(), Vx.Face.Semi, size, x.Hot ? Vx.White : Vx.ChipText);
        }, () => Choose(choice))
        {
            CustomMinimumSize = new Vector2(Mathf.Max(Vx.F(25), Vx.Width(Cap(), Vx.Face.Semi, 17f) + Vx.F(14)) + Vx.Width(text(), Vx.Face.Semi, size) + Vx.F(12 + 10 + 16), Vx.F(40)),
        };
    }

    // ----------------------------------------------------------------------------------------------- painting

    private static string PlayerCount(int players) => players == 1 ? Localization.Tr("1 player") : string.Format(Localization.Tr("{0} players"), players);
    private static Color Ground(Color tone, float share, float alpha) => Vx.A(Vx.Ink.Lerp(tone, share), alpha);

    private void PaintRibbon(VxItem x)
    {
        Vector2 zero = new(_layout.Ribbon.X, _layout.Ribbon.Y);
        Rect2 In(TeamBox b) => new((new Vector2(b.X, b.Y) - zero).Round(), new Vector2(Mathf.Ceil(b.W), Mathf.Round(b.H)));
        Rect2 mid = In(_layout.RibbonCentre);
        x.DrawRect(x.Box, Vx.A(Vx.Ink, 0.6f));
        int left = TeamSelectModel.OnLeft(_model.Teams.Count);
        for (int i = 0; i < _model.Teams.Count && i < _layout.RibbonTeams.Count; i++)
        {
            MatchTeam team = _model.Teams[i];
            Color tone = VxPaint.TeamTone(team.Id);
            Rect2 r = In(_layout.RibbonTeams[i]);
            bool before = i < left;     // left of the clock: the score is on the right, next to it
            x.DrawRect(r, Vx.A(tone, team.Id == _model.Match.LocalTeam ? 0.34f : 0.2f));
            x.DrawRect(new Rect2(r.Position.X, r.End.Y - Vx.L(3), r.Size.X, Vx.L(3)), tone);
            float pad = Vx.F(14), cy = r.GetCenter().Y;
            string score = team.Score?.ToString() ?? "";
            float sw = score.Length > 0 ? Vx.Width(score, Vx.Face.Display, 36f) + pad : 0f;
            if (score.Length > 0)
                x.Put(before ? r.End.X - sw : r.Position.X + pad, cy, score, Vx.Face.Display, 36f, Vx.White);
            float room = Mathf.Max(0f, r.Size.X - sw - pad * 2f), from = before ? r.Position.X + pad : r.Position.X + sw + pad;
            string name = Localization.Tr(Teams.Name(team.Id)), count = PlayerCount(team.Players);
            if (team.PingMs >= 0) count += $" · {team.PingMs} ms";
            float mark = Vx.F(26), nw = Mathf.Min(Vx.Width(name, Vx.Face.Bold, 21f), Mathf.Max(0f, room - mark));
            float start = before ? from : from + room - nw - mark;
            VxPaint.TeamMark(x, team.Id, new Vector2(start + Vx.F(9), cy - Vx.F(13)), Vx.F(9), tone);
            x.Put(start + mark, cy - Vx.F(13), name, Vx.Face.Bold, 21f, Vx.White, nw + 1f);
            x.Put(from, cy + Vx.F(13), count, Vx.Face.Semi, 18f, Vx.ChipText, room, before ? -1 : 1);
        }
        x.DrawRect(mid, Vx.A(Vx.Ink, 0.82f));
        x.DrawRect(new Rect2(mid.Position.X, mid.End.Y - Vx.L(3), mid.Size.X, Vx.L(3)), Vx.Blue);
        MatchSnapshot at = _model.Match;
        string clock = MatchSnapshot.Clock(at.ClockSeconds), balance = _model.Balance;
        string where = string.Join(", ", new[] { VxServers.ModeShort(at.Gametype), VxServers.MapTitle(at.Map) }.Where(s => s.Length > 0));
        if (at.Warmup) clock = clock.Length > 0 ? $"{Localization.Tr("Warmup")} {clock}" : Localization.Tr("Warmup");
        float width = mid.Size.X - Vx.F(16), l = mid.Position.X + Vx.F(8);
        x.Put(l, mid.Position.Y + Vx.F(18), clock.Length > 0 ? clock : where, Vx.Face.Display, 25f, Vx.White, width, 0);
        if (clock.Length > 0) x.Put(l, mid.Position.Y + Vx.F(40), where, Vx.Face.Semi, 17f, Vx.ChipText, width, 0);
        x.Put(l, mid.Position.Y + Vx.F(58), balance, Vx.Face.Semi, 15f, at.TeamsLocked ? Vx.Amber : Vx.Muted, width, 0);
    }

    private void PaintPrompt(VxItem x)
    {
        bool refused = _refusedFor > 0;
        string text = refused ? _refusal : _model.Prompt;
        float cy = x.Size.Y * 0.5f, w = Mathf.Min(Vx.Width(text, Vx.Face.Semi, 21f) + Vx.F(32), x.Size.X);
        // The match is bright in places: the words bring their own dark ground.
        x.DrawRect(new Rect2(Mathf.Round((x.Size.X - w) * 0.5f), 0f, w, x.Size.Y), Vx.A(Vx.Ink, refused ? 0.85f : 0.55f));
        x.Put(Vx.F(16), cy, text, Vx.Face.Semi, 21f, refused ? Vx.Amber : Vx.Frost, x.Size.X - Vx.F(32), 0);
    }

    private void PaintAuto(VxItem x)
    {
        bool closed = _model.AutoRefusal.Length > 0;
        Color fill = closed ? Ground(Vx.Muted, 0.25f, 0.88f) : x.Down ? Vx.Blue.Darkened(0.15f) : x.Hot ? Vx.Blue.Lightened(0.18f) : Vx.Blue;
        Color ink = closed ? Vx.Muted : Vx.OnBlue;
        float cut = Vx.F(18);
        Vx.Cut(x.GetCanvasItem(), x.Box, closed ? Vx.Light(0.3f) : Vx.White, cut);
        Vx.Cut(x.GetCanvasItem(), x.Box.Grow(-Vx.L(3)), new Color(fill, 1f), cut);
        string label = Localization.Tr(_model.Teams.Count == 0 ? "Join" : "Auto-join"), key = Vx.OnPad ? BindHints.Label(GamepadKeys.A) : Localization.Tr("Space");
        float cap = Mathf.Max(Vx.F(28), Vx.Width(key, Vx.Face.Semi, 20f) + Vx.F(14)), gap = Vx.F(14);
        float text = Mathf.Min(Vx.Width(label, Vx.Face.Display, 34f), x.Size.X - cap - gap - Vx.F(24));
        float left = Mathf.Round((x.Size.X - cap - gap - text) * 0.5f), upper = x.Size.Y * 0.36f;
        // On the bright ground the cap is drawn in the ink of the words.
        var r = new Rect2(left, Mathf.Round(upper - Vx.F(14)), cap, Vx.F(28));
        Vx.Outline(x, r, ink, Vx.L(1.5f));
        x.Put(left, upper, key, Vx.Face.Semi, 20f, ink, cap, 0);
        x.Put(left + cap + gap, upper, label, Vx.Face.Display, 34f, ink, text + 1f);
        x.Put(Vx.F(12), x.Size.Y * 0.72f, _model.AutoStatus, Vx.Face.Semi, 21f, ink, x.Size.X - Vx.F(24), 0);
    }

    private void PaintTeam(VxItem x, int id)
    {
        if (_model.Teams.FirstOrDefault(t => t.Id == id) is not { } team) return;
        TeamGate gate = _model.Gate(id);
        bool blocked = TeamSelectModel.Blocks(gate);
        Color tone = VxPaint.TeamTone(id), edge = blocked ? Vx.A(tone, 0.45f) : tone, ink = blocked ? Vx.Muted : Vx.White;
        x.DrawRect(x.Box, Ground(tone, blocked ? 0.1f : x.Down ? 0.5f : x.Hot ? 0.42f : 0.24f, 0.84f));
        x.DrawRect(new Rect2(0f, 0f, x.Size.X, Vx.L(4)), edge);
        if (gate == TeamGate.Current || (x.Hot && !blocked)) Vx.Outline(x, x.Box, edge, Vx.L(2));

        float pad = Vx.F(16), left = pad, end = x.Size.X - pad, first = Mathf.Round(x.Size.Y * 0.29f);
        if (!Vx.OnPad) left += VxPaint.KeyCap(x, left, first, _model.KeyOf(id), 19f) + Vx.F(12);
        VxPaint.TeamMark(x, id, new Vector2(left + Vx.F(10), first), Vx.F(10), edge);
        left += Vx.F(30);
        string score = team.Score?.ToString() ?? "";
        float cw = score.Length > 0 ? Vx.Width(score, Vx.Face.Display, 27f) : 0f;
        if (cw > 0f) x.Put(end - cw, first, score, Vx.Face.Display, 27f, ink);
        x.Put(left, first, Localization.Tr(Teams.Name(id)), Vx.Face.Display, 27f, ink, Mathf.Max(0f, end - cw - Vx.F(10) - left));

        float second = Mathf.Round(x.Size.Y * 0.59f), at = pad;
        if (blocked)
        {
            Lock(x, new Vector2(at + Vx.F(8), second), Vx.Amber);
            at += Vx.F(24);
        }
        Color say = blocked || gate == TeamGate.Uneven ? Vx.Amber : gate == TeamGate.Current ? Vx.Cyan : Vx.Frost;
        string count = PlayerCount(team.Players);
        float nw = Vx.Width(count, Vx.Face.Semi, 18f);
        x.Put(end - nw, second, count, Vx.Face.Semi, 18f, Vx.ChipText);
        x.Put(at, second, _model.Status(id), Vx.Face.Semi, 20f, say, Mathf.Max(0f, end - nw - Vx.F(10) - at));

        float third = Mathf.Round(x.Size.Y * 0.83f);
        string ping = team.PingMs >= 0 ? $"{team.PingMs} ms" : "";
        float pw = ping.Length > 0 ? Vx.Width(ping, Vx.Face.Medium, 17f) : 0f;
        if (pw > 0f) x.Put(end - pw, third, ping, Vx.Face.Medium, 17f, Vx.ChipText);
        string top = team.Players == 0 ? Localization.Tr("Nobody yet") : TeamSelectModel.TopPlayers(team);
        x.Put(pad, third, top, Vx.Face.Medium, 17f, Vx.ChipText, Mathf.Max(0f, end - pw - Vx.F(10) - pad));
    }

    private static void Lock(CanvasItem on, Vector2 c, Color tone)
    {
        float w = Vx.F(13), h = Vx.F(10);
        on.DrawRect(new Rect2((c - new Vector2(w * 0.5f, 0f)).Round(), w, h), tone);
        on.DrawArc(c, w * 0.32f, Mathf.Pi, Mathf.Tau, 12, tone, Vx.L(2), true);
    }

    // ------------------------------------------------------------------------------------------------ choosing

    private void Choose(TeamChoice choice)
    {
        if (_done) return;
        // The match may have changed since the last look: decide on what is true now.
        _model = Now();
        TeamSelectResult result = _model.Choose(choice);
        if (!result.Accepted)
        {
            (_refusal, _refusedFor) = (result.Refusal, 2.5);
            Redraw(_root);
            return;
        }
        _done = true;       // the screen fades out after this, and must not answer a second press
        if (result.Command.Length > 0)
        {
            MenuCommand.Run(result.Command);
            Menu?.RequestResume();
        }
        // Without a choice, back to where it was opened from. From the match itself that is the match.
        else Menu?.Pop();
    }

    public override void _Input(InputEvent e)
    {
        if (_done || !IsVisibleInTree() || Menu is { IsOpen: false } || (Menu is not null && !ReferenceEquals(Menu.Current, this)) || VortexArena.Game.Console.ConsoleState.IsOpen) return;
        if (e is InputEventJoypadButton { Pressed: true, ButtonIndex: JoyButton.B or JoyButton.Y } pad)
        {
            GetViewport().SetInputAsHandled();
            Choose(new TeamChoice(pad.ButtonIndex == JoyButton.B ? TeamChoiceKind.Close : TeamChoiceKind.Spectate));
            return;
        }
        if (e is InputEventKey { Pressed: true, Echo: false, CtrlPressed: false, AltPressed: false, MetaPressed: false } key && CharOf(key.Keycode) is var c and not '\0')
        {
            // Enter presses what the arrow keys went to, as everywhere in the menu.
            bool onItem = c == '\r' && Vx.KeyNav && GetViewport().GuiGetFocusOwner() is VxItem on && IsAncestorOf(on);
            if (!onItem && _model.ForKey(c) is { } choice)
            {
                GetViewport().SetInputAsHandled();
                Choose(choice);
                return;
            }
        }
        if (Vx.NavFrom(e, GetViewport()) is not { } now || now == Vx.KeyNav) return;
        Vx.KeyNav = now;
        Control? f = GetViewport().GuiGetFocusOwner();
        f?.QueueRedraw();
        if (!now || (f is not null && IsAncestorOf(f))) return;
        FocusAuto();
        GetViewport().SetInputAsHandled();      // the first press only shows where the keyboard is
    }

    // Escape is not here: the shell has it in a match, acts on its release, and closes this screen as it does every other.
    private static char CharOf(Key key) => key switch
    {
        Key.Space => ' ', Key.Enter or Key.KpEnter => '\r', Key.S => 's',
        >= Key.Key1 and <= Key.Key5 => (char)('1' + (key - Key.Key1)),
        >= Key.Kp1 and <= Key.Kp5 => (char)('1' + (key - Key.Kp1)),
        _ => '\0',
    };

    private void FocusAuto()
    {
        if (IsInstanceValid(this) && _auto is not null && IsInstanceValid(_auto) && _auto.IsVisibleInTree()) _auto.GrabFocus();
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree() || _done) return;
        using var _ = Prof.Sample("vortexmenu");
        if (_refusedFor > 0 && (_refusedFor -= delta) <= 0) Redraw(_root);
        if ((_look += delta) < 0.25) return;
        _look = 0;
        TeamSelectModel now = Now();
        // Scores and counts are only drawn again; other teams, or another word on a button, need other boxes.
        bool same = _sizeSetting == MenuState.Cvars.GetFloat(Vx.SizeCvar) && Boxes(now) == _built;
        _model = now;
        if (same) { Redraw(_root); return; }
        Build();
        if (Vx.KeyNav) Callable.From(FocusAuto).CallDeferred();
    }

    private static void Redraw(Node under)
    {
        foreach (Node n in under.GetChildren())
        {
            (n as VxItem)?.QueueRedraw();
            Redraw(n);
        }
    }
}
