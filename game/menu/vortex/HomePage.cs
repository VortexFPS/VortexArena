using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>The first thing on screen: the logo over the scene, until any button is pressed.</summary>
public sealed partial class TitlePage : VxPage
{
    public override string Shot => "title";
    private Control _prompt = null!;
    private ColorRect? _black;
    private Label _online = null!;
    private string _lastOnline = "";
    private double _time;

    /// <summary>"0.2.0 alpha", or "Development build 1a2b3c4d" for one made from source.</summary>
    public static string VersionText()
    {
        string v = BuildInfo.Version;
        int plus = v.IndexOf('+');
        string sha = plus > 0 ? v[(plus + 1)..] : "";
        if (plus > 0) v = v[..plus];
        return v.StartsWith("0.0.0", StringComparison.Ordinal) ? $"{Localization.Tr("Development build")} {sha}".TrimEnd() : $"{Localization.Tr("Version")} {v.Replace('-', ' ')}";
    }

    protected override void Build()
    {
        // The logo keeps its share of the screen whatever the menu size is.
        float u = High / 1080f;
        AddChild(new Shade { Left = 0.72f }.At(0f, 0f, 0f, 0f));
        foreach (bool top in new[] { true, false })
            AddChild(new ColorRect { Color = Vx.Ink, MouseFilter = MouseFilterEnum.Ignore }.At(0f, top ? 0f : null, 0f, top ? null : 0f, h: 64f * u));
        Texture2D? emblem = Vx.Svg("emblem", 112f * u), word = Vx.Svg("wordmark", 138f * u);
        if (emblem is not null) AddChild(new TextureRect { Texture = emblem, MouseFilter = MouseFilterEnum.Ignore }.At(120f * u, 348f * u, null, null, 112f * u, 112f * u));
        if (word is not null) AddChild(new TextureRect { Texture = word, MouseFilter = MouseFilterEnum.Ignore }.At(120f * u, 510f * u, null, null, 700f * u, 138f * u));

        HBoxContainer row = Vx.Row(20f * u, new ColorRect { Color = Vx.Blue, CustomMinimumSize = new Vector2(Vx.F(44f * u), Vx.F(4f * u)), SizeFlagsVertical = SizeFlags.ShrinkCenter },
            Vx.T("Press any button", Vx.Face.Display, 31f * u));
        AddChild(_prompt = row.At(120f * u, 730f * u, null, null, 600f * u, 44f * u));

        _lastOnline = VxServers.TotalsText();
        _online = Vx.Data(_lastOnline, Vx.Face.Medium, 21f * u, Vx.Muted);
        AddChild(Vx.Row(34f * u, Vx.Data(VersionText(), Vx.Face.Semi, 21f * u), _online).At(120f * u, null, 120f * u, 0f, h: 64f * u));
        if (_time <= 0.0)
            AddChild(_black = new ColorRect { Color = Colors.Black, MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f));
    }

    public override void Enter()
    {
        VxServers.Refresh();
        VxNews.Start();
    }

    public override void Tick(double delta)
    {
        _time += Math.Min(delta, 0.05);
        VxServers.Poll();
        string online = VxServers.TotalsText();
        if (!ReferenceEquals(online, _lastOnline) && online != _lastOnline)
        {
            _lastOnline = online;
            _online.Text = online;
        }
        _prompt.Modulate = new Color(1f, 1f, 1f, _time < 1.2 ? 0f : 0.72f + 0.28f * Mathf.Sin((float)(_time - 1.2) * 2.4f));
        if (_black is null) return;
        float a = 1f - Mathf.SmoothStep(0.15f, 1.1f, (float)_time);
        _black.Modulate = new Color(1f, 1f, 1f, a);
        if (a <= 0f) { _black.QueueFree(); _black = null; }
    }

    public override bool Back() { Host.AskQuit(); return true; }
}

/// <summary>Darkens the sides of the scene so text over it can be read, and leaves the middle alone.</summary>
public sealed partial class Shade : Control
{
    public float Left = 0.5f, Right;
    public Shade() => MouseFilter = MouseFilterEnum.Ignore;

    public override void _Draw()
    {
        Color c = new(6 / 255f, 8 / 255f, 12 / 255f);
        Span(0f, 0.42f, Left, 0f, c);
        Span(0.70f, 1f, 0f, Right, c);
    }

    private static readonly Vector2[] s_spanPts = new Vector2[4];
    private static readonly Color[] s_spanCols = new Color[4];

    private void Span(float x0, float x1, float a0, float a1, Color c)
    {
        if (a0 <= 0f && a1 <= 0f) return;
        Vector2 s = Size;
        s_spanPts[0] = new Vector2(s.X * x0, 0f);
        s_spanPts[1] = new Vector2(s.X * x1, 0f);
        s_spanPts[2] = new Vector2(s.X * x1, s.Y);
        s_spanPts[3] = new Vector2(s.X * x0, s.Y);
        Color c0 = Vx.A(c, a0), c1 = Vx.A(c, a1);
        s_spanCols[0] = c0; s_spanCols[1] = c1; s_spanCols[2] = c1; s_spanCols[3] = c0;
        DrawPolygon(s_spanPts, s_spanCols);
    }
}

/// <summary>Home: the newest release and the way back into a match on the left, who is playing right now on the right,
/// and the scene left clear in the middle.</summary>
public sealed partial class HomePage : VxPage
{
    public override string Shot => "home";
    private readonly List<ServerEntry> _busy = new();
    private VxServerRows _rows = null!;
    private VBoxContainer _left = null!;
    private VxPanel _playing = null!;
    private Control _slot = null!, _play = null!;
    private VxItem _rejoin = null!, _quick = null!;
    private Label _none = null!;
    private ServerEntry? _last, _live;
    private int _fit, _servers = -1, _news = -1;
    private double _since;

    protected override void Build()
    {
        AddChild(new Shade { Left = 0.5f, Right = 0.5f }.At(0f, 0f, 0f, 0f));
        AddChild(_left = Vx.Col(18f).At(48f, VortexMenu.TopBar + 32f, null, null, 500f));
        BuildNews();

        _rejoin = new VxItem(500f, 88f, PaintRejoin, () => { if (_last is { } s) VxServers.Join(Host, s.Address); });
        _quick = new VxItem(330f, 88f, PaintQuick, () => Host.Go("multiplayer/quickplay"));
        AddChild(_play = Vx.Row(10f, _rejoin, _quick).At(48f, null, null, Bottom + 8f, h: 88f));
        First = _quick;

        VBoxContainer right = Vx.Col(18f).At(null, VortexMenu.TopBar + 32f, 48f, null, 430f);
        AddChild(right);
        _playing = new VxPanel("Playing now", "");
        right.AddChild(_playing);
        _rows = new VxServerRows(() => _busy, a => VxServers.Join(Host, a), Host.RefreshHints);
        int most = Math.Clamp((int)((High - 760f) / 60f), 3, 7);
        for (int i = 0; i < most; i++) _playing.Body.AddChild(_rows.Add(60f, PaintServer));
        _playing.Body.AddChild(_none = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted, wrap: true));
        var all = new VxButton("All servers", VxButton.Kind.Plain, 3, () => Host.Go("multiplayer/servers")) { SizeFlagsHorizontal = SizeFlags.ShrinkBegin };
        _playing.Body.AddChild(Vx.Pad(all, 0f, 14f, 0f, 0f));

        AddChild(_slot = Vx.Col(0f).At(null, null, 48f, Bottom + 8f, 430f));
        _servers = -1;
        UpdateServers();
    }

    public override void Enter()
    {
        VxServers.Refresh();
        VxNews.Start();
    }

    public override void Tick(double delta)
    {
        VxServers.Poll();
        _since += delta;
        if (_since < 0.4) return;
        _since = 0.0;
        if (_servers != VxServers.Revision) UpdateServers();
        if (_news != VxNews.Revision) BuildNews();
    }

    // ------------------------------------------------------------------------------------------------ release

    private void BuildNews()
    {
        _news = VxNews.Revision;
        foreach (Node n in _left.GetChildren()) { _left.RemoveChild(n); n.QueueFree(); }
        IReadOnlyList<VxNews.Item> items = VxNews.Items;
        if (items.Count == 0)
            return;
        VxNews.Item top = items[0];
        var panel = new VxPanel(pad: 0f);
        var pic = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(180f)), MouseFilter = MouseFilterEnum.Ignore, ClipContents = true };
        Texture2D? art = NewsArt();
        pic.Draw += () =>
        {
            var box = new Rect2(0f, Vx.L(3), pic.Size.X, pic.Size.Y - Vx.L(3));
            VxPaint.Cover(pic, art, box);
            float mid = box.Position.Y + box.Size.Y * 0.35f;
            Color clear = new(Vx.Pane, 0f), full = new(Vx.Pane, 1f);
            pic.DrawPolygon(new Vector2[] { new(0f, mid), new(box.End.X, mid), box.End, new(0f, box.End.Y) }, new[] { clear, clear, full, full });
        };
        panel.Body.AddChild(pic);

        bool isNew = DateTime.UtcNow - top.When < TimeSpan.FromDays(14);
        var tag = new Control { CustomMinimumSize = new Vector2(VxPaint.ChipWidth(Localization.Tr(isNew ? "New release" : "Latest release")), Vx.F(26)), MouseFilter = MouseFilterEnum.Ignore };
        tag.Draw += () => VxPaint.Chip(tag, 0f, tag.Size.Y * 0.5f, Localization.Tr(isNew ? "New release" : "Latest release"), VxPaint.Tone.Cyan);
        VBoxContainer text = Vx.Col(12f, Vx.Row(12f, tag, Vx.Data(VxNews.Day(top.When), Vx.Face.Body, 18f, Vx.Muted)),
            Vx.Data($"{top.Version} {Localization.Tr("is out")}", Vx.Face.Display, 29f));
        int shown = 0;
        foreach (string p in top.Points)
        {
            if (shown++ == 3) break;
            text.AddChild(Vx.Data(p, Vx.Face.Body, 18f, Vx.ChipText, wrap: true));
        }
        if (shown == 0 && top.Intro.Length > 0) text.AddChild(Vx.Data(top.Intro.Length > 220 ? top.Intro[..220].TrimEnd() + "…" : top.Intro, Vx.Face.Body, 18f, Vx.ChipText, wrap: true));
        if (top.Url.Length > 0)
            text.AddChild(Vx.Pad(new VxButton("What changed", VxButton.Kind.Plain, 2, () => OS.ShellOpen(top.Url), 160f)
                { SizeFlagsHorizontal = SizeFlags.ShrinkBegin, TooltipText = Localization.Tr("Opens the release page in your web browser") }, 0f, 6f, 0f, 0f));
        panel.Body.AddChild(Vx.Pad(text, 24f, 0f, 24f, 22f));
        _left.AddChild(panel);

        if (items.Count < 2 || High < 960f) return;
        var older = new VxPanel("Earlier releases");
        for (int i = 1; i < Math.Min(items.Count, 5); i++)
        {
            VxNews.Item it = items[i];
            string line = it.Points.Count > 0 ? it.Points[0] : it.Intro;
            older.Body.AddChild(new VxItem(0f, 46f, x =>
            {
                x.RowBack();
                float cy = x.Size.Y * 0.5f, a = Vx.F(96), b = Vx.F(120);
                x.Put(0f, cy, VxNews.Day(it.When), Vx.Face.Medium, 18f, Vx.Muted, a);
                x.Put(a, cy, it.Version, Vx.Face.Semi, 19f, Vx.Frost, b - Vx.F(10));
                x.Put(a + b, cy, line, Vx.Face.Body, 17f, Vx.ChipText, x.Size.X - a - b);
            }, () => { if (it.Url.Length > 0) OS.ShellOpen(it.Url); }));
        }
        _left.AddChild(older);
    }

    private static Texture2D? NewsArt() => MenuSkin.Image("menu/stage/media") ?? MenuSkin.Image("maps/stormkeep");

    // ------------------------------------------------------------------------------------------------ servers

    private void UpdateServers()
    {
        _servers = VxServers.Revision;
        _last = VxServers.Last();
        _live = VxServers.Busiest();
        _fit = VxServers.Fitting().Count;
        _rejoin.Visible = _last is not null;
        _rejoin.QueueRedraw();
        _quick.QueueRedraw();

        _busy.Clear();
        foreach (ServerEntry s in VxServers.Known())
            if (s.Queried && (s.Humans > 0 || s.Favorite) && s != _live) _busy.Add(s);
        _busy.Sort((a, b) => a.Favorite != b.Favorite && (a.Humans > 0) == (b.Humans > 0) ? (a.Favorite ? -1 : 1) : a.Humans != b.Humans ? b.Humans - a.Humans : a.Ping - b.Ping);
        _rows.Sync();
        (int n, int players) = VxServers.Totals();
        _playing.Note = n > 0 ? $"{players} {Localization.Tr(players == 1 ? "player" : "players")}" : "";
        _none.Visible = _busy.Count == 0;
        _none.Text = n == 0 ? VxServers.TotalsText() : Localization.Tr(_live is null ? "Nobody is on a server right now." : "Everyone online is in the match below.");
        BuildSlot();
        Host.RefreshHints();
    }

    /// <summary>The one panel that changes: the busiest match when there is one, otherwise a match with bots.</summary>
    private void BuildSlot()
    {
        foreach (Node n in _slot.GetChildren()) { _slot.RemoveChild(n); n.QueueFree(); }
        VxPanel p;
        if (_live is { } s)
        {
            p = new VxPanel("Busiest match", $"{s.Humans} {Localization.Tr("playing")}");
            var info = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(84f)), MouseFilter = MouseFilterEnum.Ignore };
            Texture2D? map = Vx.MapPicture(s.Map);
            info.Draw += () =>
            {
                float w = Vx.F(150), x = w + Vx.F(16), rest = info.Size.X - x;
                VxPaint.Cover(info, map, new Rect2(0f, 0f, w, info.Size.Y));
                Vx.Text(info, x, Vx.F(14), VxServers.Name(s), Vx.Face.Bold, 21f, Vx.Frost, rest);
                Vx.Text(info, x, Vx.F(42), VxServers.ModeName(s.Gametype), Vx.Face.Semi, 19f, Vx.ChipText, rest);
                Vx.Text(info, x, Vx.F(69), $"{VxServers.MapTitle(s.Map)}, {s.Humans} {Localization.Tr("of")} {s.MaxPlayers}, {s.PingText} ms", Vx.Face.Body, 17f, Vx.Muted, rest);
            };
            p.Body.AddChild(info);
            var join = new VxButton("Join", VxButton.Kind.Primary, 2, () => VxServers.Join(Host, s.Address)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            var look = new VxButton("Details", VxButton.Kind.Plain, 2, () => { ServersPage.SelectNext = s.Address; Host.Go("multiplayer/servers"); });
            p.Body.AddChild(Vx.Pad(Vx.Row(8f, join, look), 0f, 16f, 0f, 0f));
        }
        else
        {
            p = new VxPanel("Play with bots");
            p.Body.AddChild(Vx.T("A quick match on this computer, with as many bots as the map wants.", Vx.Face.Body, 18f, Vx.ChipText, wrap: true));
            p.Body.AddChild(Vx.Pad(new VxButton("Instant action", VxButton.Kind.Plain, 2, () => Host.Go("singleplayer/instantaction")) { SizeFlagsHorizontal = SizeFlags.ShrinkBegin }, 0f, 14f, 0f, 0f));
        }
        _slot.AddChild(p);
    }

    private static void PaintServer(VxItem x, ServerEntry s)
    {
        float cy = x.Size.Y * 0.5f, left = Vx.F(50), end = x.Size.X - Vx.F(8);
        x.Icon(Vx.ModeIcon(s.Gametype), Vx.F(10), cy, 30f, x.Selected ? Vx.Frost : Vx.ChipText);
        string count = $"{s.Humans}/{s.MaxPlayers}";
        float cw = x.Selected ? VxServerRows.JoinWidth : Vx.Width(count, Vx.Face.Semi, 20f);
        float w = end - left - cw - Vx.F(12);
        float name = x.Put(left, cy - Vx.F(12), VxServers.Name(s), Vx.Face.Bold, 21f, Vx.Frost, w - (s.Favorite ? Vx.F(24) : 0f));
        if (s.Favorite) Vx.Star(x, new Vector2(left + name + Vx.F(14), cy - Vx.F(12)), 15f, true, Vx.Amber);
        string line = $"{VxServers.MapTitle(s.Map)}, {s.PingText} ms";
        x.Put(left, cy + Vx.F(13), x.Selected ? $"{count}, {line}" : line, Vx.Face.Body, 17f, x.Selected ? Vx.ChipText : Vx.Muted, w);
        if (x.Selected) VxServerRows.PaintJoin(x, end);
        else x.Put(end - cw, cy, count, Vx.Face.Semi, 20f, Vx.Frost);
    }

    private void PaintRejoin(VxItem x)
    {
        if (_last is not { } s) return;
        // A dark ground tinted with the finish's accent, never the accent itself: names with Quake letters are drawn by
        // the game's own text, which outlines every letter in black, and dark ink inside a black outline is a smudge.
        s_card.Fill = new Color(Vx.Solid, 1f).Lerp(new Color(Vx.Blue, 1f), x.Hot ? 0.24f : 0.13f);
        s_card.Edge = Vx.A(Vx.Blue, x.Hot ? 1f : 0.7f);
        s_card.Bar = Vx.Blue;
        x.DrawStyleBox(s_card, x.Box);
        float cy = x.Size.Y * 0.5f, left = Vx.F(26 + 46 + 20), chevron = Vx.F(34);
        x.Icon(Vx.ModeIcon(s.Gametype), Vx.F(26), cy, 46f, Vx.Blue);
        x.Put(left, cy - Vx.F(15), Localization.Tr("Rejoin match"), Vx.Face.Display, 24f, Vx.Frost);
        float room = x.Size.X - left - chevron - Vx.F(10);
        string rest = $"{VxServers.MapTitle(s.Map)}, {s.Humans} {Localization.Tr("of")} {s.MaxPlayers}";
        float restW = Mathf.Min(Vx.Width(rest, Vx.Face.Body, 18f), room * 0.5f), gap = Vx.F(12);
        float name = x.Put(left, cy + Vx.F(17), VxServers.Name(s), Vx.Face.Bold, 20f, Vx.White, room - restW - gap);
        x.Put(left + name + gap, cy + Vx.F(17), rest, Vx.Face.Body, 18f, Vx.ChipText, room - name - gap);
        Vx.Chevron(x, new Vector2(x.Size.X - chevron, cy), 18f, 1, Vx.Blue);
    }

    private static readonly CutBox s_card = new() { Corner = 14f };

    private void PaintQuick(VxItem x)
    {
        bool main = _last is null;       // with nothing to go back to, this is the button to press
        Color fill = main ? Vx.Blue : Vx.Pane, ink = main ? Vx.OnBlue : Vx.Frost;
        Vx.Cut(x.GetCanvasItem(), x.Box, x.Hot ? fill.Lightened(0.18f) : fill, Vx.F(14));
        float cy = x.Size.Y * 0.5f, left = Vx.F(22 + 38 + 18);
        x.Icon(Vx.ModeIcon("dm"), Vx.F(22), cy, 38f, ink);
        x.Put(left, cy - Vx.F(13), Localization.Tr("Quick play"), Vx.Face.Display, 21f, ink);
        string text = _fit == 0 ? Localization.Tr("Pick your modes") : $"{_fit} {Localization.Tr(_fit == 1 ? "match fits you" : "matches fit you")}";
        x.Put(left, cy + Vx.F(16), text, Vx.Face.Body, 18f, main ? Vx.OnBlue : Vx.Muted, x.Size.X - left - Vx.F(14));
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", _rows?.Any == true ? "Join" : "Select"), ("Q", "Previous tab"), ("E", "Next tab"), ("~", "Console"), ("Esc", "Quit") };
    public override string Status() => VxServers.TotalsText();
}
