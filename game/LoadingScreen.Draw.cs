using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Loading;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;

namespace VortexArena.Game;

// How the loading screen looks. Two controls: the picture, painted once, and the board with everything that changes.
public sealed partial class LoadingScreen
{
    private const float Edge = 60f, BarHeight = 6f;

    private Control? _board;
    private LoadingStyle _style;
    private LoadingBackdrop? _backdrop;
    private (string Map, LoadingStyle Style)? _pictureOf;
    private VirtualFileSystem? _alsoIn;

    private string _title = "", _mode = "", _author = "", _goal = "";
    private Texture2D? _icon;
    private int _tipShown = -1;
    private float _tipAlpha = 1f;
    private string _tipText = "";

    private void Build()
    {
        foreach (Node n in GetChildren()) { RemoveChild(n); n.QueueFree(); }
        Vector2 window = GetViewportRect().Size;
        Vx.Fit(window);
        Theme = Vx.Theme;
        _style = LoadingStyles.Current(MenuState.Cvars);
        FindPicture();
        if (_tipShown < 0) (_tipShown, _tipText) = (_firstTip, FillTip(Tips[_firstTip]));

        _mode = VxServers.ModeName(_gametype);
        _title = VxServers.MapTitle(_map);
        if (_title.Length == 0) (_title, _mode) = (_mode.Length > 0 ? _mode : Localization.Tr("Loading"), "");
        _icon = _gametype.Length > 0 ? Vx.ModeIcon(_gametype) : null;
        _goal = Goals.GetValueOrDefault(_gametype == "freezetag" ? "ft" : _gametype, "") is { Length: > 0 } goal ? Localization.Tr(goal) : "";
        string author = _map.Length > 0 && MenuState.Vfs is { } vfs && vfs.Exists($"maps/{_map}.mapinfo") ? MenuColorCodes.Strip(MapInfoCache.Get(_map).Author).Trim() : "";
        _author = author.Length > 0 && author[0] != '<' ? Localization.Tr("Map by {0}").Replace("{0}", author) : "";

        var back = new Control { MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
        back.Draw += () => PaintBackdrop(back);
        AddChild(back);
        Control board = _board = new Control { MouseFilter = MouseFilterEnum.Ignore }.At(0f, 0f, 0f, 0f);
        board.Draw += () =>
        {
            if (_style == LoadingStyle.MinimalEsportsFrame) PaintFrame(board);
            else PaintCard(board);
        };
        AddChild(board);
        if (CancelRequested is not null)
        {
            string esc = Localization.Tr("Esc"), label = Localization.Tr(CancelLabel);
            // Never takes the focus: a stray Enter or Space while waiting must not throw the match away.
            var cancel = new VxItem(0f, 0f, x =>
            {
                float cy = x.Size.Y * 0.5f, key = VxPaint.KeyCap(x, 0f, cy, esc);
                Vx.Text(x, key + Vx.F(12), cy, label, Vx.Face.Semi, 21f, x.Hot ? Vx.Cyan : Vx.Frost);
            }, Cancel) { FocusMode = FocusModeEnum.None };
            float wide = Mathf.Max(Vx.F(27), Vx.Width(esc, Vx.Face.Semi, 19f) + Vx.F(14)) + Vx.F(16) + Vx.Width(label, Vx.Face.Semi, 21f);
            AddChild(cancel.At(null, _style == LoadingStyle.MinimalEsportsFrame ? 118f : 44f, Edge, null, w: wide / Vx.S, h: 48f));
        }
    }

    // The picture belongs to this screen (LoadingBackdrop): the one before it is freed as soon as it is replaced.
    private void FindPicture()
    {
        if (_pictureOf == (_map, _style)) return;
        _pictureOf = (_map, _style);
        LoadingBackdrop? before = _backdrop;
        _backdrop = LoadingBackdrop.Load(_map, _style, _alsoIn);
        before?.Dispose();
    }

    // ------------------------------------------------------------------------------------------------- backdrop

    private void PaintBackdrop(Control on)
    {
        var all = new Rect2(Vector2.Zero, on.Size);
        on.DrawRect(all, Vx.Ink);
        bool card = _style == LoadingStyle.TacticalMatchCard;
        if ((card ? _backdrop?.Frosted : _backdrop?.Sharp) is { } picture)
        {
            (float x, float y, float w, float h) = MapPreview.Cover(picture.GetWidth(), picture.GetHeight(), all.Size.X, all.Size.Y);
            on.DrawTextureRectRegion(picture, all, new Rect2(x, y, w, h), card ? new Color(0.5f, 0.52f, 0.58f) : Colors.White);
        }
        else PaintNoPicture(on, all);

        if (card)
        {
            Vx.GradientFill(on, all, Vx.A(Vx.Ink, 0.35f), Vx.A(Vx.Ink, 0.72f), vertical: true);
            return;
        }
        // Only behind the text in the corners; the middle stays as the map maker took it.
        float top = Mathf.Min(Vx.F(230), all.Size.Y * 0.25f), low = Mathf.Min(Vx.F(260), all.Size.Y * 0.3f);
        Vx.GradientFill(on, new Rect2(0f, 0f, all.Size.X, top), Vx.A(Vx.Ink, 0.72f), Vx.A(Vx.Ink, 0f), vertical: true);
        Vx.GradientFill(on, new Rect2(0f, all.Size.Y - low, all.Size.X, low), Vx.A(Vx.Ink, 0f), Vx.A(Vx.Ink, 0.85f), vertical: true);
    }

    // A map without a picture: the colors of the menu, two slanted beams of light and the emblem.
    private static void PaintNoPicture(Control on, Rect2 all)
    {
        Vx.GradientFill(on, all, Vx.Ink.Lerp(Vx.Blue, 0.16f), Vx.Ink.Darkened(0.35f), vertical: true);
        float w = all.Size.X, h = all.Size.Y, lean = h * 0.5f;
        void Beam(float x, float wide, Color c) => on.DrawPolygon(
            new[] { new Vector2(x + lean, 0f), new Vector2(x + lean + wide, 0f), new Vector2(x + wide, h), new Vector2(x, h) },
            new[] { c, c, Vx.A(c, 0f), Vx.A(c, 0f) });
        Beam(w * 0.08f, w * 0.2f, Vx.A(Vx.Blue, 0.10f));
        Beam(w * 0.58f, w * 0.12f, Vx.A(Vx.Cyan, 0.07f));
        if (Vx.Svg("emblem", h / Vx.S * 0.52f) is { } emblem)
            on.DrawTexture(emblem, ((all.Size - emblem.GetSize()) * 0.5f).Round(), new Color(1f, 1f, 1f, 0.10f));
    }

    // ------------------------------------------------------------------------------------------ style 0: match card

    private void PaintCard(Control on)
    {
        float wide = on.Size.X, high = on.Size.Y / Vx.S, middle = wide * 0.5f;
        float inner = Mathf.Min(Vx.F(1400), wide - Vx.F(2f * Edge)), left = Mathf.Round((wide - inner) * 0.5f);
        // A low window has no room for the emblem above the band.
        bool low = high < 1080f;
        float band = low ? 110f : high * 0.25f;
        if (!low && Vx.Svg("emblem", 96f) is { } emblem)
            on.DrawTexture(emblem, new Vector2(middle - emblem.GetWidth() * 0.5f, Vx.F(band * 0.5f) - emblem.GetHeight() * 0.5f).Round());

        const float Head = 290f, DrawerHeight = 158f;
        float ease = _drawer * _drawer * (3f - 2f * _drawer), y = Vx.F(band), head = Vx.F(Head), drawer = Mathf.Round(Vx.F(DrawerHeight) * ease);
        on.DrawRect(new Rect2(0f, y, wide, head + drawer), Vx.A(Vx.Ink, 0.66f));
        FadingLine(on, new Rect2(wide * 0.1f, y - Vx.L(2), wide * 0.8f, Vx.L(3)), Vx.Cyan);
        Vx.GradientFill(on, new Rect2(0f, y + Vx.L(2), wide, Vx.F(46)), Vx.A(Vx.Blue, 0.10f), Vx.A(Vx.Blue, 0f), vertical: true);
        on.DrawRect(new Rect2(0f, y + head + drawer - 1f, wide, 1f), Vx.Line);

        // The picture once more, sharp, beside the names.
        float x = left;
        if (_backdrop?.Card is { } card)
        {
            float ph = head - Vx.F(72), pw = Mathf.Round(ph * MapPreview.Wide);
            var at = new Rect2(left, y + Vx.F(36), pw, ph);
            (float cx, float cy, float cw, float ch) = MapPreview.Cover(card.GetWidth(), card.GetHeight(), pw, ph);
            on.DrawTextureRectRegion(card, at, new Rect2(cx, cy, cw, ch));
            Vx.Outline(on, at, Vx.Light(0.35f), 1f);
            x += pw + Vx.F(48);
        }
        float room = left + inner - x, line = y + Vx.F(64);
        if (_mode.Length > 0)
        {
            float dx = 0f;
            if (_icon is not null)
            {
                float size = Vx.F(36);
                on.DrawTextureRect(_icon, new Rect2(x, Mathf.Round(line - size * 0.5f), size, size), false, Vx.Cyan);
                dx = size + Vx.F(14);
            }
            Vx.Text(on, x + dx, line, _mode, Vx.Face.Display, 25f, Vx.Cyan, room - dx);
        }
        float titleSize = 68f;
        while (titleSize > 40f && Vx.Width(_title, Vx.Face.Display, titleSize) > room) titleSize -= 4f;
        Vx.Text(on, x, y + Vx.F(133), _title, Vx.Face.Display, titleSize, Vx.Frost, room);
        Vx.Text(on, x, y + Vx.F(199), string.Join("  ·  ", new[] { _server, ServerNote, _author }.Where(s => s.Length > 0)), Vx.Face.Semi, 23f, Vx.ChipText, room);
        Vx.Text(on, x, y + Vx.F(241), _goal, Vx.Face.Body, 20f, Vx.Muted, room);

        if (_drawer > 0f && _download is { } d)
            PaintDownloadCard(on, new Rect2(left, y + head - Vx.F(10), inner, Vx.F(DrawerHeight - 18)), d, Mathf.Clamp((_drawer - 0.45f) / 0.55f, 0f, 1f));

        y += head + drawer + Vx.F(low ? 48 : 72);
        PaintSteps(on, middle, y, Mathf.Min(inner, Vx.F(1080)));
        y += Vx.F(low ? 104 : 128);
        Vx.Text(on, 0f, y, Percent, Vx.Face.Display, 46f, Vx.Frost, wide, 0);
        y += Vx.F(48);
        Vx.Text(on, left, y, Localization.Tr(_status), Vx.Face.Semi, 23f, Vx.ChipText, inner, 0);
        y += Vx.F(36);
        float bar = Mathf.Min(inner, Vx.F(820));
        PaintBar(on, new Rect2(Mathf.Round(middle - bar * 0.5f), y, bar, Vx.L(BarHeight)), _shown, tip: false);

        List<string> tip = Wrap(_tipText, Vx.Face.Body, 21f, inner - Vx.F(80));
        string mark = Localization.Tr("Tip");
        float markWide = Vx.Width(mark, Vx.Face.Display, 21f) + Vx.F(16), textWide = tip.Max(t => Vx.Width(t, Vx.Face.Body, 21f));
        float tx = middle - (markWide + textWide) * 0.5f, ty = on.Size.Y - Vx.F(low ? 40 : 76) - Vx.F(30) * (tip.Count - 1);
        Vx.Text(on, tx, ty, mark, Vx.Face.Display, 21f, Vx.Cyan);
        foreach (string t in tip)
        {
            Vx.Text(on, tx + markWide, ty, t, Vx.Face.Body, 21f, Vx.A(Vx.ChipText, _tipAlpha));
            ty += Vx.F(30);
        }
    }

    private void PaintDownloadCard(Control on, Rect2 box, LoadingDownloadState d, float show)
    {
        if (show <= 0f) return;
        on.DrawRect(box, Vx.Light(0.07f * show));
        on.DrawRect(new Rect2(box.Position, new Vector2(Vx.L(4), box.Size.Y)), Vx.A(Vx.Cyan, show));
        float pad = Vx.F(28), x = box.Position.X + pad, end = box.End.X - pad, cy = box.Position.Y + Vx.F(36);

        x += Badge(on, x, cy, Localization.Tr(LoadingDownloadKinds.Badge(d.Kind)), 18f, show) + Vx.F(18);
        string counter = LoadingDownloadFormat.Counter(d, Localization.Tr(LoadingDownloadFormat.CounterTemplate));
        float counterWide = Vx.Width(counter, Vx.Face.Semi, 21f);
        Vx.Text(on, end - counterWide, cy, counter, Vx.Face.Semi, 21f, Vx.A(Vx.ChipText, show));
        Vx.Text(on, x, cy, d.FileName, Vx.Face.Semi, 25f, Vx.A(Vx.Frost, show), end - counterWide - Vx.F(24) - x);

        x = box.Position.X + pad;
        PaintBar(on, new Rect2(x, box.Position.Y + Vx.F(66), end - x, Vx.L(8)), d.Fraction, tip: false, show);

        cy = box.Position.Y + Vx.F(106);
        string left = LoadingDownloadFormat.TimeLeft(d, Localization.Tr(LoadingDownloadFormat.LeftTemplate)), speed = LoadingDownloadFormat.Speed(d.BytesPerSecond);
        x += Vx.Text(on, x, cy, LoadingDownloadFormat.Progress(d), Vx.Face.Semi, 21f, Vx.A(Vx.Frost, show)) + Vx.F(32);
        if (speed.Length > 0) x += Vx.Text(on, x, cy, speed, Vx.Face.Semi, 21f, Vx.A(Vx.Cyan, show)) + Vx.F(32);
        if (left.Length > 0) x += Vx.Text(on, x, cy, left, Vx.Face.Semi, 21f, Vx.A(Vx.ChipText, show)) + Vx.F(32);
        string from = d.SourceUrlOrServer.Length > 0 ? Localization.Tr("From {0}").Replace("{0}", d.SourceUrlOrServer) : "";
        Vx.Text(on, x, cy, string.Join("  ·  ", new[] { d.StatusText, from }.Where(s => s.Length > 0)), Vx.Face.Semi, 20f, Vx.A(Vx.Muted, show), end - x, 1);
    }

    private void PaintSteps(Control on, float middle, float cy, float wide)
    {
        IReadOnlyList<LoadingStage> steps = _stages.Shown;
        float gap = steps.Count > 1 ? wide / (steps.Count - 1 + 0.4f) : 0f, first = middle - gap * (steps.Count - 1) * 0.5f, r = Vx.F(17);
        for (int i = 0; i < steps.Count; i++)
        {
            LoadingStageState state = _stages.StateOf(steps[i]);
            var c = new Vector2(Mathf.Round(first + gap * i), cy);
            if (i + 1 < steps.Count)
            {
                float a = c.X + r + Vx.F(12), b = Mathf.Round(first + gap * (i + 1)) - r - Vx.F(12), h = Vx.L(3);
                float done = state switch { LoadingStageState.Done => 1f, LoadingStageState.Current => StepFraction, _ => 0f };
                on.DrawRect(new Rect2(a, cy - h * 0.5f, b - a, h), Vx.Light(0.2f));
                on.DrawRect(new Rect2(a, cy - h * 0.5f, (b - a) * done, h), Vx.Cyan);
            }
            Color ink = Vx.Muted;
            switch (state)
            {
                case LoadingStageState.Done:
                    on.DrawCircle(c, r, Vx.Cyan, true, -1f, true);
                    on.DrawPolyline(new[] { c + new Vector2(-0.42f, 0.02f) * r, c + new Vector2(-0.1f, 0.34f) * r, c + new Vector2(0.44f, -0.32f) * r }, Vx.Ink, Vx.L(4), true);
                    ink = Vx.Cyan;
                    break;
                case LoadingStageState.Current:
                    for (int glow = 3; glow > 0; glow--) on.DrawCircle(c, r + Vx.F(5 * glow), Vx.A(Vx.Cyan, 0.07f), true, -1f, true);
                    on.DrawCircle(c, r, Vx.A(Vx.Ink, 0.8f), true, -1f, true);
                    on.DrawArc(c, r, 0f, Mathf.Tau, 48, Vx.A(Vx.Cyan, 0.35f), Vx.L(3), true);
                    on.DrawArc(c, r, -Mathf.Pi * 0.5f, -Mathf.Pi * 0.5f + Mathf.Tau * Mathf.Max(0.04f, StepFraction), 48, Vx.Cyan, Vx.L(4), true);
                    ink = Vx.Frost;
                    break;
                default:
                    on.DrawCircle(c, r, Vx.A(Vx.Ink, 0.6f), true, -1f, true);
                    on.DrawArc(c, r, 0f, Mathf.Tau, 48, Vx.Light(0.3f), Vx.L(2), true);
                    break;
            }
            Vx.Text(on, c.X - gap * 0.5f, cy + Vx.F(48), Localization.Tr(LoadingStageTracker.Label(steps[i])), Vx.Face.Semi, 22f, ink, gap, 0);
        }
    }

    // How far the step in progress is: a file that is arriving tells it exactly, the rest is what BeginStage expects.
    private float StepFraction => _downloadOpen && _download is { } d ? d.Fraction
        : _animating && _stageTargetProgress > _stageStartProgress ? Mathf.Clamp((_shown - _stageStartProgress) / (_stageTargetProgress - _stageStartProgress), 0f, 1f) : 0f;

    // --------------------------------------------------------------------------------------- style 1: minimal frame

    private void PaintFrame(Control on)
    {
        float wide = on.Size.X, high = on.Size.Y, edge = Vx.F(Edge), chip = PaintServerChip(on, wide - edge, Vx.F(80));

        float x = edge, cy = Vx.F(100), room = chip - Vx.F(40);
        if (_icon is not null)
        {
            float size = Vx.F(92), pad = Vx.F(16);
            var tile = new Rect2(x, cy - size * 0.5f, size, size);
            on.DrawRect(tile, Vx.Blue);
            on.DrawTextureRect(_icon, tile.Grow(-pad), false, Vx.OnBlue);
            x += size + Vx.F(24);
        }
        string below = string.Join("  ·  ", new[] { _mode, _author }.Where(s => s.Length > 0));
        Vx.Text(on, x, below.Length > 0 ? cy - Vx.F(20) : cy, _title, Vx.Face.Display, 50f, Vx.Frost, room - x);
        Vx.Text(on, x, cy + Vx.F(31), below, Vx.Face.Semi, 23f, Vx.ChipText, room - x);

        // The bottom line: a tip on the left, what is happening on the right, and all along the edge how far it is.
        float line = high - Vx.F(58), right = wide - edge;
        float percent = Vx.Width("100%", Vx.Face.Display, 28f);
        Vx.Text(on, right - percent, line, Percent, Vx.Face.Display, 28f, Vx.Frost, percent, 1);
        string status = Vx.Shorten(Localization.Tr(_status), Vx.Face.Semi, 21f, wide * 0.3f);
        float statusWide = Vx.Width(status, Vx.Face.Semi, 21f), statusAt = right - percent - Vx.F(18) - statusWide;
        Vx.Text(on, statusAt, line, status, Vx.Face.Semi, 21f, Vx.ChipText);

        if (_drawer > 0f && _download is { } d)
        {
            string left = LoadingDownloadFormat.TimeLeft(d, Localization.Tr(LoadingDownloadFormat.LeftTemplate));
            string rest = string.Join("  ·  ", new[]
            {
                LoadingDownloadFormat.Counter(d, Localization.Tr(LoadingDownloadFormat.CounterTemplate)), LoadingDownloadFormat.Progress(d),
                LoadingDownloadFormat.Speed(d.BytesPerSecond), left,
            }.Where(s => s.Length > 0));
            float restWide = Vx.Width(rest, Vx.Face.Semi, 21f), up = line - Vx.F(44);
            Vx.Text(on, right - restWide, up, rest, Vx.Face.Semi, 21f, Vx.A(Vx.Cyan, _drawer));
            float nameRoom = wide * 0.35f;
            Vx.Text(on, right - restWide - Vx.F(24) - nameRoom, up, d.FileName, Vx.Face.Semi, 21f, Vx.A(Vx.Frost, _drawer), nameRoom, 1);
        }

        string mark = Localization.Tr("Tip");
        x = edge + Vx.Width(mark, Vx.Face.Display, 21f) + Vx.F(18);
        List<string> tip = Wrap(_tipText, Vx.Face.Body, 21f, Mathf.Max(Vx.F(400), wide * 0.58f - x));
        float ty = line - Vx.F(30) * (tip.Count - 1);
        Vx.Text(on, edge, ty, mark, Vx.Face.Display, 21f, Vx.Cyan);
        foreach (string t in tip)
        {
            Vx.Text(on, x, ty, t, Vx.Face.Body, 21f, Vx.A(Vx.Frost, _tipAlpha));
            ty += Vx.F(30);
        }
        float h = Vx.L(BarHeight);
        PaintBar(on, new Rect2(0f, high - h, wide, h), _shown, tip: true);
    }

    // The server and how it stands with it, right-aligned. What is being downloaded comes first in it. Returns its left end.
    private float PaintServerChip(Control on, float right, float cy)
    {
        bool remote = _stages.Shown.Contains(LoadingStage.Connect) || Connected;
        string name = _server.Length > 0 ? _server : Localization.Tr(remote ? "Server" : "Local match");
        string state = !remote ? "" : !Connected ? Localization.Tr("Connecting")
            : Ping >= 0 ? Localization.Tr("Connected") + $", {Ping} ms" : Localization.Tr("Connected");
        name = Vx.Shorten(name, Vx.Face.Semi, 21f, Vx.F(420));
        float pad = Vx.F(20), dot = Vx.F(12), gap = Vx.F(14), h = Vx.F(56);
        float nameWide = Vx.Width(name, Vx.Face.Semi, 21f), stateWide = state.Length > 0 ? Vx.Width(state, Vx.Face.Semi, 20f) + 2f * gap + 1f : 0f;
        float wide = pad + dot + gap + nameWide + stateWide + pad;

        string badge = "";
        float badgeWide = 0f;
        if (_drawer > 0f && _download is { } d)
        {
            badge = Localization.Tr(LoadingDownloadKinds.Badge(d.Kind)) + (d.HasTotal ? $"  {Mathf.FloorToInt(d.Fraction * 100f)}%" : "");
            badgeWide = (Vx.Width(badge, Vx.Face.Semi, 18f) + Vx.F(24) + gap) * _drawer;
        }
        float x = right - wide - badgeWide, left = x;
        Vx.Cut(on.GetCanvasItem(), new Rect2(x, cy - h * 0.5f, wide + badgeWide, h), Vx.A(Vx.Ink, 0.82f), Vx.F(12));
        if (badge.Length > 0)
        {
            float shown = Mathf.Clamp((_drawer - 0.5f) * 2f, 0f, 1f);
            if (shown > 0f) Badge(on, x + gap, cy, badge, 18f, shown, _download!.Fraction);
            x += badgeWide;
        }
        x += pad;
        on.DrawCircle(new Vector2(x + dot * 0.5f, cy), dot * 0.5f, !remote || Connected ? Vx.Green : Vx.Amber, true, -1f, true);
        x += dot + gap;
        Vx.Text(on, x, cy, name, Vx.Face.Semi, 21f, Vx.Frost);
        if (state.Length > 0)
        {
            x += nameWide + gap;
            on.DrawRect(new Rect2(Mathf.Round(x), cy - Vx.F(13), 1f, Vx.F(26)), Vx.Light(0.3f));
            Vx.Text(on, x + 1f + gap, cy, state, Vx.Face.Semi, 20f, Vx.ChipText);
        }
        return left;
    }

    // --------------------------------------------------------------------------------------------------- pieces

    private string Percent => $"{Mathf.RoundToInt(_shown * 100f)}%";

    /// <summary>A tag in the accent color, optionally filled from the left as far as <paramref name="filled"/>. Returns its width.</summary>
    private static float Badge(Control on, float x, float cy, string text, float size, float show, float filled = 0f)
    {
        float w = Vx.Width(text, Vx.Face.Semi, size) + Vx.F(24), h = Vx.F(size + 14f);
        var box = new Rect2(Mathf.Round(x), Mathf.Round(cy - h * 0.5f), w, h);
        on.DrawRect(box, Vx.A(Vx.Cyan, 0.16f * show));
        if (filled > 0f) on.DrawRect(new Rect2(box.Position, new Vector2(w * filled, h)), Vx.A(Vx.Cyan, 0.22f * show));
        Vx.Outline(on, box, Vx.A(Vx.Cyan, 0.6f * show), 1f);
        Vx.Text(on, box.Position.X, cy, text, Vx.Face.Semi, size, Vx.A(Vx.Cyan, show), w, 0);
        return w;
    }

    private static void PaintBar(Control on, Rect2 r, float fraction, bool tip, float show = 1f)
    {
        on.DrawRect(r, Vx.Light(0.17f * show));
        float w = Mathf.Round(r.Size.X * Mathf.Clamp(fraction, 0f, 1f));
        if (w <= 0f) return;
        var done = new Rect2(r.Position, new Vector2(w, r.Size.Y));
        // The glow: light that falls off above and below the bar.
        float glow = Vx.F(14);
        Vx.GradientFill(on, new Rect2(r.Position.X, r.Position.Y - glow, w, glow), Vx.A(Vx.Cyan, 0f), Vx.A(Vx.Cyan, 0.22f * show), vertical: true);
        Vx.GradientFill(on, new Rect2(r.Position.X, r.End.Y, w, glow), Vx.A(Vx.Cyan, 0.22f * show), Vx.A(Vx.Cyan, 0f), vertical: true);
        Vx.GradientFill(on, done, Vx.A(Vx.Blue, show), Vx.A(Vx.Cyan, show));
        if (tip) on.DrawRect(new Rect2(done.End.X - Vx.L(3), r.Position.Y - Vx.F(6), Vx.L(3), r.Size.Y + Vx.F(6)), Vx.A(Vx.White, show));
    }

    private static void FadingLine(Control on, Rect2 r, Color c)
    {
        float half = r.Size.X * 0.5f;
        Vx.GradientFill(on, new Rect2(r.Position, new Vector2(half, r.Size.Y)), Vx.A(c, 0f), c);
        Vx.GradientFill(on, new Rect2(r.Position.X + half, r.Position.Y, half, r.Size.Y), c, Vx.A(c, 0f));
    }

    private (string Text, int Size, int Width) _wrapOf;
    private List<string> _wrapped = new() { "" };

    /// <summary>The text on one line, or on two when it is too long; the second is shortened if it still does not fit.</summary>
    private List<string> Wrap(string text, Vx.Face face, float size, float width)
    {
        var of = (text, Vx.P(size), (int)width);
        if (_wrapOf == of) return _wrapped;
        _wrapOf = of;
        if (Vx.Width(text, face, size) <= width) return _wrapped = new() { text };
        int cut = text.Length;
        do cut = text.LastIndexOf(' ', cut - 1);
        while (cut > 0 && Vx.Width(text[..cut], face, size) > width);
        return _wrapped = cut <= 0
            ? new() { Vx.Shorten(text, face, size, width) }
            : new() { text[..cut], Vx.Shorten(text[(cut + 1)..], face, size, width) };
    }
}
