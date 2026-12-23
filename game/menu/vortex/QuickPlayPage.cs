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
    private Control _hero = null!, _find = null!;
    private VxButton _go = null!;
    private Label _picked = null!, _open = null!, _hint = null!;
    private int _servers = -1;
    private double _since;

    protected override void Build()
    {
        _modes = VxServers.QuickModes();
        VBoxContainer col = Vx.Col(0f);
        float width = 1200f - 96f, hero = Mathf.Clamp(High - 1000f, 210f, 440f);

        // ---- what the button would do right now
        _hero = new Control { CustomMinimumSize = new Vector2(Vx.F(width), Vx.F(hero)), MouseFilter = MouseFilterEnum.Ignore, ClipContents = true };
        _hero.Draw += PaintHero;
        _go = new VxButton("Find match", VxButton.Kind.Primary, 1, Find, 250f);
        _hero.AddChild(_find = _go.At(28f, null, null, 26f, 250f, 54f));
        col.AddChild(_hero);
        First = _go;

        col.AddChild(Vx.Gap(h: 26f));
        col.AddChild(VxPanel.Heading("Modes you would play", "", out _picked));
        var grid = new GridContainer { Columns = 4, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(9));
        grid.AddThemeConstantOverride("v_separation", Vx.P(9));
        foreach (string m in Modes)
        {
            string mode = m, name = VxServers.ModeName(m);
            grid.AddChild(new VxItem((width - 27f) / 4f, 66f, x => PaintMode(x, mode, name)) { Selected = _modes.Contains(m), SizeFlagsHorizontal = SizeFlags.ExpandFill }.With(x => x.OnPress = () => Toggle(x, mode)));
        }
        col.AddChild(grid);

        col.AddChild(Vx.Gap(h: 22f));
        int ping = Array.IndexOf(Pings, MenuState.Cvars.GetFloat(VxServers.PingCvar));
        col.AddChild(Vx.Row(44f,
            Choice("Highest ping", new[] { "60", "120", "200", "Any" }, ping, i => VxServers.Save(VxServers.PingCvar, ((int)Pings[i]).ToString())),
            Choice("Rules", new[] { "Stock only", "Allow mods" }, On(VxServers.StockCvar) ? 0 : 1, i => VxServers.Save(VxServers.StockCvar, i == 0 ? "1" : "0")),
            Choice("Only bots there", new[] { "Fine", "Skip" }, On(VxServers.BotsCvar) ? 0 : 1, i => VxServers.Save(VxServers.BotsCvar, i == 0 ? "1" : "0")),
            Choice("Servers", new[] { "All", "Vortex only" }, On(VxServers.XonoticCvar) ? 0 : 1, i => VxServers.Save(VxServers.XonoticCvar, i == 0 ? "1" : "0"))));

        col.AddChild(Vx.Gap(h: 24f));
        col.AddChild(VxPanel.Heading("Servers that fit", "", out _open));
        _rows.Clear();
        int most = Mathf.Clamp((int)((High - 178f - hero - 560f) / 48f), 3, 8);
        for (int i = 0; i < most; i++)
        {
            int at = i;
            var row = new VxItem(width, 46f, x => PaintServer(x, at), () => { if (at < _fit.Count) VxServers.Join(Host, _fit[at].Address); });
            _rows.Add(row);
            col.AddChild(row);
        }
        col.AddChild(Vx.Pad(_hint = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 16f, 0f, 24f));

        Area(Vx.Scroll(Vx.Pad(col, 48f, 28f, 48f, 0f)), Mid(1200f), Top, null, Bottom, w: 1200f);
        _servers = -1;
        Update();
    }

    private static bool On(string cvar) => MenuState.Cvars.GetFloat(cvar) != 0f;

    private Control Choice(string label, string[] options, int at, Action<int> set) =>
        Vx.Col(8f, Vx.T(label, Vx.Face.Medium, 18f, Vx.Muted), new VxSegment(options, at, i => { set(i); Update(); }));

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
            : "Find match joins the first of these. The fullest server with a short way there comes first.");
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
        VxPaint.Cover(_hero, (best is not null ? Vx.MapPicture(best.Map) : null) ?? MenuSkin.Image("maps/stormkeep") ?? MenuSkin.Image("menu/stage/play"), r);
        // Dark to the left, where the text is; the picture is left alone on the right.
        Color ink = Vx.A(Vx.Ink, 0.93f), clear = Vx.A(Vx.Ink, 0.15f);
        _hero.DrawPolygon(new Vector2[] { r.Position, new(r.End.X, 0f), r.End, new(0f, r.End.Y) }, new[] { ink, clear, clear, ink });

        float x = Vx.F(28), base_ = r.End.Y - Vx.F(26 + 54 + 26);      // everything sits above the button
        bool room = r.Size.Y > Vx.F(200);
        var tags = new List<(string, VxPaint.Tone)>();
        if (best is not null)
        {
            int lo = int.MaxValue, hi = 0;
            foreach (ServerEntry s in _fit)
            {
                if (s.Gametype != mode) continue;
                (lo, hi) = (Math.Min(lo, s.Ping), Math.Max(hi, s.Ping));
                string map = VxServers.MapTitle(s.Map);
                if (tags.Count < 3 && map.Length > 0 && !tags.Contains((map, VxPaint.Tone.Plain))) tags.Add((map, VxPaint.Tone.Plain));
            }
            tags.Add((lo == hi ? $"{lo} ms" : $"{lo} {Localization.Tr("to")} {hi} ms", hi < 100 ? VxPaint.Tone.Green : VxPaint.Tone.Amber));
        }
        if (room && tags.Count > 0)
        {
            float tx = x;
            foreach ((string text, VxPaint.Tone tone) in tags) tx += VxPaint.Chip(_hero, tx, base_, text, tone, size: 18f) + Vx.F(9);
            base_ -= Vx.F(46);
        }
        float left = x + Vx.F(76);
        string title = best is not null ? VxServers.ModeName(mode) : _modes.Count == 0 ? Localization.Tr("What would you play?") : Localization.Tr("No open match fits");
        string line = best is not null ? $"{VxServers.Name(best)}, {best.Humans} {Localization.Tr("of")} {best.MaxPlayers} {Localization.Tr("playing")}"
            : _modes.Count == 0 ? Localization.Tr("Pick your modes below.") : VxServers.Totals().Servers == 0 ? VxServers.TotalsText() : Localization.Tr("You can start one with bots straight away.");
        Texture2D? icon = Vx.ModeIcon(best is not null ? mode : "dm");
        if (icon is not null)
        {
            float s = Vx.F(58);
            _hero.DrawTextureRect(icon, new Rect2(x, Mathf.Round(base_ - Vx.F(22) - s * 0.5f), s, s), false, Vx.Frost);
        }
        Vx.Text(_hero, left, base_ - Vx.F(40), title, Vx.Face.Display, 35f, Vx.Frost, r.Size.X - left - x);
        Vx.Text(_hero, left, base_, line, Vx.Face.Body, 19f, Vx.Frost, r.Size.X - left - x);
    }

    private void PaintMode(VxItem x, string mode, string name)
    {
        int n = _playing.GetValueOrDefault(mode);
        Vx.Cut(x.GetCanvasItem(), x.Box, x.Selected ? Vx.Frost : Vx.Light(x.Hot ? 0.18f : 0.09f), Vx.F(11));
        bool faint = n == 0 && !x.Selected && !x.Hot;
        Color ink = faint ? Vx.Muted : x.Text;
        float cy = x.Size.Y * 0.5f, left = Vx.F(60), w = x.Size.X - left - Vx.F(46);
        x.Icon(Vx.ModeIcon(mode), Vx.F(15), cy, 32f, ink);
        x.Put(left, cy - Vx.F(12), name, Vx.Face.Bold, 19f, ink, w);
        x.Put(left, cy + Vx.F(12), n == 0 ? Localization.Tr("Nobody now") : $"{n} {Localization.Tr("playing")}", Vx.Face.Semi, 18f, x.Dim, w);
        x.Tick(x.Size.X - Vx.F(34), cy, x.Selected);
    }

    private void PaintServer(VxItem x, int i)
    {
        if (i >= _fit.Count) return;
        ServerEntry s = _fit[i];
        x.RowBack();
        float cy = x.Size.Y * 0.5f, end = x.Size.X, map = end - Vx.F(585);
        x.Icon(Vx.ModeIcon(s.Gametype), Vx.F(4), cy, 26f);
        x.Put(Vx.F(48), cy, VxServers.Name(s), Vx.Face.Bold, 20f, null, map - Vx.F(62));
        if (Vx.MapThumb(s.Map) is { } shot) x.Cover(shot, new Rect2(map, Mathf.Round(cy - Vx.F(16)), Vx.F(52), Vx.F(32)));
        x.Put(map + Vx.F(64), cy, VxServers.MapTitle(s.Map), Vx.Face.Semi, 20f, null, Vx.F(180));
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
