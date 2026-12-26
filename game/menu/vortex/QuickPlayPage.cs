using System;
using System.Collections.Generic;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Quick play: tick the modes you would play and press one button. It joins the best server that fits, and when none
/// does it offers the same modes against bots, so the button always leads to a match.
/// </summary>
public sealed partial class QuickPlayPage : VxPage
{
    private static readonly string[] Modes = { "ctf", "dm", "freezetag", "tdm", "ca", "duel", "kh", "dom", "nb", "cts", "ka", "lms" };
    private static readonly float[] Pings = { 60f, 120f, 200f, 0f };

    public override string Shot => "play";
    private List<ServerEntry> _fit = new();
    private readonly Dictionary<string, int> _playing = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VxItem> _rows = new();
    private HashSet<string> _modes = new(StringComparer.OrdinalIgnoreCase);
    private Control _hero = null!;
    private VxButton _go = null!;
    private Label _picked = null!, _open = null!, _hint = null!;
    private int _servers = -1;
    private double _since;

    protected override void Build()
    {
        _modes = VxServers.QuickModes();
        float total = Mathf.Min(Wide - 96f, 2140f), left = Mid(total);
        float results = Mathf.Round(total * 0.56f), preferences = total - results - 20f;
        float available = High - Top - Bottom;
        float hero = Mathf.Clamp(available * 0.43f, 300f, 540f);
        var col = Vx.Col(0f);
        _hero = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(hero)), MouseFilter = MouseFilterEnum.Ignore, ClipContents = true };
        _hero.Draw += PaintHero;
        _go = new VxButton("Find match", VxButton.Kind.Primary, 1, Find, 250f);
        _hero.AddChild(_go.At(36f, null, null, 34f, 290f, 58f));
        col.AddChild(_hero);
        First = _go;

        var filters = Vx.Col(0f);
        filters.AddChild(VxPanel.Heading("Game modes", "", out _picked, 28f));
        var grid = new GridContainer { Columns = 2, MouseFilter = MouseFilterEnum.Ignore };
        float tile = Mathf.Clamp((available - 440f) / 6f, 70f, 124f);
        grid.AddThemeConstantOverride("h_separation", Vx.P(9));
        grid.AddThemeConstantOverride("v_separation", Vx.P(9));
        foreach (string m in Modes)
        {
            string mode = m, name = VxServers.ModeName(m);
            grid.AddChild(new VxItem(0f, tile, x => PaintMode(x, mode, name)) { Selected = _modes.Contains(m), SizeFlagsHorizontal = SizeFlags.ExpandFill }.With(x => x.OnPress = () => Toggle(x, mode)));
        }
        filters.AddChild(grid);
        filters.AddChild(Vx.Gap(h: 34f));
        filters.AddChild(VxPanel.Heading("Match preferences", null, out _, 24f));
        int ping = Array.IndexOf(Pings, MenuState.Cvars.GetFloat(VxServers.PingCvar));
        var choices = new GridContainer { Columns = 2 };
        choices.AddThemeConstantOverride("h_separation", Vx.P(24));
        choices.AddThemeConstantOverride("v_separation", Vx.P(20));
        choices.AddChild(Choice("Maximum ping (ms)", new[] { "60", "120", "200", "Any" }, ping, i => VxServers.Save(VxServers.PingCvar, ((int)Pings[i]).ToString())));
        choices.AddChild(Choice("Rules", new[] { "Stock only", "Allow mods" }, On(VxServers.StockCvar) ? 0 : 1, i => VxServers.Save(VxServers.StockCvar, i == 0 ? "1" : "0")));
        choices.AddChild(Choice("Bot-only matches", new[] { "Include", "Skip" }, On(VxServers.BotsCvar) ? 0 : 1, i => VxServers.Save(VxServers.BotsCvar, i == 0 ? "1" : "0")));
        choices.AddChild(Choice("Servers", new[] { "All", "Vortex only" }, On(VxServers.XonoticCvar) ? 0 : 1, i => VxServers.Save(VxServers.XonoticCvar, i == 0 ? "1" : "0")));
        filters.AddChild(choices);

        var servers = Vx.Col(0f, VxPanel.Heading("Matching servers", "", out _open, 25f));
        _rows.Clear();
        int most = Mathf.Clamp((int)((available - hero - 154f) / 64f), 3, 10);
        for (int i = 0; i < most; i++)
        {
            int at = i;
            var row = new VxItem(0f, 64f, x => PaintServer(x, at), () => { if (at < _fit.Count) VxServers.Join(Host, _fit[at].Address); });
            _rows.Add(row);
            servers.AddChild(row);
        }
        servers.AddChild(Vx.Pad(_hint = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 18f, 0f, 18f));
        col.AddChild(Vx.Pad(servers, 32f, 28f, 32f, 0f));
        Area(Vx.Scroll(col), left, Top, null, Bottom, w: results);
        Area(Vx.Scroll(Vx.Pad(filters, 32f, 32f, 32f, 30f)), left + results + 20f, Top, null, Bottom, w: preferences, fill: Vx.Side);
        _servers = -1;
        Update();
    }

    private static bool On(string cvar) => MenuState.Cvars.GetFloat(cvar) != 0f;

    private Control Choice(string label, string[] options, int at, Action<int> set) =>
        Vx.Col(8f, Vx.T(label, Vx.Face.Medium, 18f, Vx.Muted), new VxSegment(options, at, i => { set(i); Update(); }, stretch: true)).With(c => c.SizeFlagsHorizontal = SizeFlags.ExpandFill);

    private void Toggle(VxItem x, string mode)
    {
        if (!_modes.Remove(mode)) _modes.Add(mode);
        x.Selected = _modes.Contains(mode);
        VxServers.SetQuickModes(_modes);
        Update();
    }

    private void Find()
    {
        if (_fit.Count > 0) { VxServers.Join(Host, _fit[0].Address); return; }
        if (_modes.Count > 0 && !SingleplayerScreen.StartInstantAction(_modes))
            Host.Ask("No map for that", "None of the maps installed here suit bots in the modes you picked.", ("OK", () => { }));
    }

    public override void Enter() => VxServers.Refresh();

    public override void Tick(double delta)
    {
        VxServers.Poll();
        if ((_since += delta) < 0.4) return;
        _since = 0.0;
        if (_servers != VxServers.Revision) Update();
    }

    public override void PictureLoaded() { foreach (VxItem r in _rows) r.QueueRedraw(); }

    private void Update()
    {
        _servers = VxServers.Revision;
        _fit = VxServers.Fitting();
        _playing.Clear();
        foreach (ServerEntry s in VxServers.Known())
        {
            string m = s.Gametype == "ft" ? "freezetag" : s.Gametype;
            _playing[m] = _playing.GetValueOrDefault(m) + s.Humans;
        }
        _picked.Text = _modes.Count == 0 ? Localization.Tr("None picked") : $"{_modes.Count} {Localization.Tr("picked")}";
        _open.Text = $"{_fit.Count} {Localization.Tr("open now")}";
        for (int i = 0; i < _rows.Count; i++) { _rows[i].Visible = i < _fit.Count; _rows[i].QueueRedraw(); }
        _hint.Text = Localization.Tr(_modes.Count == 0 ? "Pick at least one mode."
            : _fit.Count == 0 ? "Nobody is playing those modes within your limits right now. Pick more modes, or play the same ones against bots."
            : "Find match joins the first server. More players and lower ping move a server up the list.");
        _go.Caption = Localization.Tr(_fit.Count > 0 ? "Find match" : "Play with bots");
        _go.Disabled = _modes.Count == 0;
        _go.QueueRedraw();
        _hero.QueueRedraw();
        foreach (Node n in FindChildren("*", "GridContainer", true, false))
            foreach (Node c in n.GetChildren()) (c as Control)?.QueueRedraw();
        Host.RefreshHints();
    }

    // ----------------------------------------------------------------------------------------------- painting

    private void PaintHero()
    {
        var r = new Rect2(Vector2.Zero, _hero.Size);
        ServerEntry? best = _fit.Count > 0 ? _fit[0] : null;
        string mode = best is not null ? best.Gametype : "";
        VxPaint.Cover(_hero, (best is not null ? Vx.MapPicture(best.Map) : null) ?? MenuSkin.Image("menu/stage/pickup"), r);
        Vx.GradientFill(_hero, r, Vx.A(Vx.Ink, 0.15f), Vx.A(Vx.Ink, 0.99f), vertical: true);
        Vx.GradientFill(_hero, r, Vx.A(Vx.Ink, 0.64f), Vx.A(Vx.Ink, 0f));
        float x = Vx.F(36), w = r.Size.X - x * 2, y = r.End.Y - Vx.F(132);
        string title = best is not null ? VxServers.ModeName(mode) : _modes.Count == 0 ? Localization.Tr("Pick a game mode") : Localization.Tr("Practice with bots");
        string line = best is not null ? VxServers.Name(best)
            : _modes.Count == 0 ? Localization.Tr("Select the modes you want to play.") : Localization.Tr("Start a local match with your selected modes.");
        if (best is not null)
        {
            float cy = y - Vx.F(119);
            if (Vx.ModeIcon(mode) is { } icon)
                _hero.DrawTextureRect(icon, new Rect2(x, cy - Vx.F(20), Vx.F(40), Vx.F(40)), false, Vx.Cyan);
            string details = $"{VxServers.MapTitle(best.Map)}    /    {best.PlayersText}    /    {best.PingText} ms";
            Vx.Text(_hero, x + Vx.F(54), cy, details, Vx.Face.Bold, 25f, Vx.Cyan, w - Vx.F(54));
        }
        Vx.Text(_hero, x, y - Vx.F(58), title, Vx.Face.Display, 48f, Vx.Frost, w);
        Vx.Text(_hero, x, y, line, Vx.Face.Body, 21f, Vx.ChipText, w);
        Vx.GradientFill(_hero, new Rect2(0, r.End.Y - Vx.L(4), r.Size.X, Vx.L(4)), Vx.Blue, Vx.A(Vx.Cyan, 0.15f));
    }

    private void PaintMode(VxItem x, string mode, string name)
    {
        int n = _playing.GetValueOrDefault(mode);
        if (x.Selected) Vx.PaintSelection(x, x.Box);
        else if (Vx.Look == Vx.Finish.Aurora)
        {
            Vx.GradientFill(x, x.Box, Vx.A(Vx.Blue, x.Hot ? 0.25f : 0.12f), Vx.Light(0.03f));
            x.DrawRect(x.Box.Grow(-0.5f), Vx.Light(x.Hot ? 0.46f : 0.17f), false);
        }
        else Vx.Cut(x.GetCanvasItem(), x.Box, Vx.Light(x.Hot ? 0.18f : 0.06f), Vx.F(11));
        Color ink = x.Selected ? Vx.SelectionText : x.Hot || n > 0 ? Vx.Frost : Vx.ChipText;
        float cy = x.Size.Y * 0.5f, left = Vx.F(82), w = x.Size.X - left - Vx.F(52);
        if (Vx.Look == Vx.Finish.Afterburn)
        {
            x.DrawColoredPolygon(new[] { Vector2.Zero, new Vector2(Vx.F(86), 0f), new Vector2(Vx.F(62), x.Size.Y), new Vector2(0f, x.Size.Y) },
                x.Selected ? Vx.A(Vx.Ink, 0.15f) : Vx.Light(0.08f));
        }
        else if (Vx.Look == Vx.Finish.Aurora)
            x.DrawCircle(new Vector2(Vx.F(41), cy), Vx.F(29), Vx.A(x.Selected ? Vx.Cyan : Vx.Blue, 0.16f), true, -1, true);
        x.Icon(Vx.ModeIcon(mode), Vx.F(18), cy, 46f, x.Selected || x.Hot ? ink : Vx.Muted);
        x.Put(left, cy - Vx.F(13), name, Vx.Face.Bold, 24f, ink, w);
        x.Put(left, cy + Vx.F(15), n == 0 ? Localization.Tr("No players") : $"{n} {Localization.Tr("playing")}", Vx.Face.Semi, 18f,
            x.Selected ? Vx.A(ink, 0.78f) : n > 0 ? Vx.Green : Vx.Muted, w);
        float right = x.Size.X - Vx.F(34);
        if (!x.Selected) x.Tick(right, cy, false);
        else
        {
            x.DrawPolyline(new[] { new Vector2(right, cy), new Vector2(right + Vx.F(6), cy + Vx.F(6)), new Vector2(right + Vx.F(18), cy - Vx.F(8)) }, ink, Vx.L(3), true);
        }
    }

    private void PaintServer(VxItem x, int i)
    {
        if (i >= _fit.Count) return;
        ServerEntry s = _fit[i];
        x.RowBack();
        if (i == 0) x.DrawRect(x.Box, Vx.A(Vx.Blue, 0.12f));
        float cy = x.Size.Y * 0.5f, end = x.Size.X, map = end - Vx.F(620);
        x.Icon(Vx.ModeIcon(s.Gametype), Vx.F(4), cy, 26f);
        x.Put(Vx.F(48), cy, VxServers.Name(s), Vx.Face.Bold, 20f, null, map - Vx.F(62));
        if (Vx.MapThumb(s.Map) is { } shot) x.Cover(shot, new Rect2(map, Mathf.Round(cy - Vx.F(16)), Vx.F(52), Vx.F(32)));
        x.Put(map + Vx.F(64), cy, VxServers.MapTitle(s.Map), Vx.Face.Semi, 20f, null, Vx.F(215));
        VxPaint.Players(x, end - Vx.F(325), cy, s, Vx.Frost);
        x.Put(end - Vx.F(170), cy, $"{s.PingText} ms", Vx.Face.Semi, 20f, VxServers.PingColor(s.Ping));
        var b = new Rect2(end - Vx.F(74), Mathf.Round(cy - Vx.F(15)), Vx.F(70), Vx.F(30));
        Vx.Cut(x.GetCanvasItem(), b, x.Hot ? Vx.Blue : Vx.Button, Vx.F(8));
        x.Put(b.Position.X, cy, Localization.Tr("Join"), Vx.Face.Display, 17f, x.Hot ? Vx.OnBlue : Vx.Frost, b.Size.X, 0);
    }

    protected override bool Shortcut(Key key)
    {
        if (key != Key.F5) return false;
        VxServers.Refresh(true);
        return true;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("F5", "Refresh"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", "Home") };
    public override string Status() => VxServers.TotalsText();
}
