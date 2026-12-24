using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Every track in the game, the player's own playlist for the menu, and the controls of what is playing.</summary>
public sealed partial class MusicPage : VxPage
{
    private const float ListW = 1080f, SideW = 560f;
    public override string Shot => "media";
    public override bool ShowsFirst => true;

    private VxTable _table = null!;
    private VxPanel _panel = null!;
    private VBoxContainer _rows = null!;
    private Control _now = null!, _bar = null!;
    private VxButton _pause = null!, _prev = null!, _next = null!;
    private Label? _count;
    private string _selected = "", _shown = "?";
    private int _tracks = -1;
    private double _second = -1.0;

    protected override void Build()
    {
        _table = new VxTable(50f)
        {
            Columns = new VxTable.Column[] { new("", 56f), new(Localization.Tr("Track"), 0f), new(Localization.Tr("By"), 260f), new(Localization.Tr("Length"), 96f, 1), new("", 170f, 1) },
            Cell = PaintCell, ActionColumn = 4,
            OnSelect = i => { _selected = VxTracks.All[i].Name; Host.RefreshHints(); },
            OnActivate = i => Play(VxTracks.All[i].Name),
            OnCellPress = (i, _) => ToggleListed(VxTracks.All[i].Name),
            Empty = Localization.Tr("No music is installed"),
        };
        First = _table;
        float list = Mathf.Min(ListW, Wide - SideW - 72f), left = Mid(list + 24f + SideW);
        Area(Vx.Pad(_table, 24f, 0f, 0f, 0f), left, Top, null, Bottom, w: list);

        _panel = new VxPanel("Your playlist", "").At(left + list + 24f, Top + 24f, null, null, w: SideW);
        AddChild(_panel);
        _panel.Body.AddChild(_rows = Vx.Col(0f));
        _panel.Body.AddChild(Vx.Pad(Vx.Row(16f, Vx.T("Random order", Vx.Face.Semi, 19f).Clip(),
            new VxSegment(new[] { "Off", "On" }, MenuState.Cvars.GetFloat(VxMusic.RandomCvar) != 0f ? 1 : 0, i => VxServers.Save(VxMusic.RandomCvar, i.ToString()))), 0f, 14f, 0f, 16f));
        _panel.Body.AddChild(Vx.Rule());
        _now = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(66)), MouseFilter = MouseFilterEnum.Ignore };
        _now.Draw += PaintNow;
        _bar = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(30)), MouseFilter = MouseFilterEnum.Ignore };
        _bar.Draw += () =>
        {
            float gap = Vx.F(3);
            VxBlocks.Paint(_bar, 0f, Vx.F(12), (_bar.Size.X - 19f * gap) / 20f, gap, VxMusic.Instance is { Length: > 0.0 } m ? (float)(m.Position / m.Length) : 0f, Vx.Frost);
        };
        _panel.Body.AddChild(Vx.Pad(_now, 0f, 12f, 0f, 0f));
        _panel.Body.AddChild(_bar);
        _prev = new VxButton("Previous", VxButton.Kind.Plain, 2, () => VxMusic.Instance?.Skip(-1)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _pause = new VxButton("Pause", VxButton.Kind.Primary, 2, () => VxMusic.Instance?.TogglePause()) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _next = new VxButton("Next", VxButton.Kind.Plain, 2, () => VxMusic.Instance?.Skip(1)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _panel.Body.AddChild(Vx.Pad(Vx.Row(10f, _prev, _pause, _next), 0f, 10f, 0f, 0f));

        _tracks = -1;
        _shown = "?";
        Tick(0.0);
    }

    // ------------------------------------------------------------------------------------------------ actions

    private static void Play(string track)
    {
        int at = VxMusic.List().IndexOf(track);
        if (at >= 0) VxMusic.Instance?.PlayAt(at);
        else VxMusic.Instance?.PlayOnce(track);
    }

    private void ToggleListed(string track)
    {
        int at = VxMusic.List().IndexOf(track);
        if (at >= 0) Remove(at);
        else Store(VxMusic.List().Append(track));
    }

    private void Remove(int at)
    {
        List<string> list = VxMusic.List();
        if (at < 0 || at >= list.Count) return;
        list.RemoveAt(at);
        if (VxMusic.At > at) VxMusic.Set(VxMusic.CurrentCvar, (VxMusic.At - 1).ToString());
        if (list.Count == 0) VxMusic.Set(VxMusic.IndexCvar, "-1");
        Store(list);
    }

    private void Store(IEnumerable<string> list)
    {
        VxServers.Save(VxMusic.ListCvar, string.Join(' ', list));
        Tick(0.0);
        _table.QueueRedraw();
    }

    // --------------------------------------------------------------------------------------------- every frame

    public override void Tick(double delta)
    {
        if (_tracks != VxTracks.Revision)
        {
            _tracks = VxTracks.Revision;
            IReadOnlyList<VxTracks.Entry> all = VxTracks.All;
            _table.Count = all.Count;
            int at = all.ToList().FindIndex(t => t.Name == _selected);
            if (at < 0 && all.Count > 0) { at = 0; _selected = all[0].Name; }
            _table.Selected = at;
            if (_count is not null && IsInstanceValid(_count)) _count.Text = CountText();
            _shown = "?";
        }
        VxMusic? m = VxMusic.Instance;
        string shape = $"{string.Join(' ', VxMusic.List())}|{VxMusic.At}|{m?.Track}|{m?.Paused}|{m?.FromList}|{VxMusic.MenuTrack}";
        if (shape != _shown)
        {
            _shown = shape;
            FillList();
            _pause.Caption = Localization.Tr(m?.Paused == true ? "Play" : "Pause");
            _pause.Disabled = m is null || m.Track.Length == 0;
            _prev.Disabled = _next.Disabled = m is null || VxMusic.List().Count == 0;
            foreach (VxButton b in new[] { _prev, _pause, _next }) b.QueueRedraw();
            _table.QueueRedraw();
            _now.QueueRedraw();
            Host.RefreshHints();
        }
        double second = Math.Floor(m?.Position ?? 0.0);
        if (second == _second) return;
        _second = second;
        _now.QueueRedraw();
        _bar.QueueRedraw();
    }

    private void FillList()
    {
        // The row that had the keyboard is about to go; its neighbour takes over.
        int focus = GetViewport()?.GuiGetFocusOwner() is VxItem f && _rows.IsAncestorOf(f) ? f.GetParent().GetIndex() : -1;
        foreach (Node n in _rows.GetChildren()) { _rows.RemoveChild(n); n.QueueFree(); }
        List<string> list = VxMusic.List();
        if (list.Count == 0)
        {
            _panel.Note = "";
            _rows.AddChild(Vx.T("Add tracks from the list to make a playlist. Until then the menu plays its own track.", Vx.Face.Body, 18f, Vx.ChipText, wrap: true));
            return;
        }
        double all = list.Sum(n => VxTracks.Find(n)?.Seconds ?? 0.0);
        _panel.Note = $"{list.Count} {Localization.Tr(list.Count == 1 ? "track" : "tracks")}" + (all > 0.0 ? $", {Math.Max(1, (int)Math.Round(all / 60.0))} {Localization.Tr("minutes")}" : "");
        Container into = _rows;
        int fit = Math.Max(3, (int)((High - Top - Bottom - 470f) / 42f));
        if (list.Count > fit)
        {
            var inner = Vx.Col(0f);
            ScrollContainer s = Vx.Scroll(inner);
            s.CustomMinimumSize = new Vector2(0f, Vx.F(42f * fit));
            _rows.AddChild(s);
            into = inner;
        }
        bool on = VxMusic.Instance?.FromList == true;
        for (int i = 0; i < list.Count; i++)
        {
            int at = i;
            VxTracks.Entry? t = VxTracks.Find(list[i]);
            string title = t?.Title ?? list[i], length = t is { Seconds: > 0.0 } ? VxTracks.Clock(t.Seconds) : "";
            bool playing = on && at == VxMusic.At;
            var row = new VxItem(0f, 42f, x =>
            {
                x.RowBack();
                float cy = x.Size.Y * 0.5f;
                if (playing) Triangle(x, Vx.F(17), cy, x.Text == Vx.Ink ? Vx.Ink : Vx.Cyan);
                else x.Put(0f, cy, (at + 1).ToString(), Vx.Face.Semi, 19f, x.Dim, Vx.F(34), 0);
                x.Put(Vx.F(44), cy, title, playing ? Vx.Face.Bold : Vx.Face.Semi, 20f, null, x.Size.X - Vx.F(124));
                x.Put(0f, cy, length, Vx.Face.Semi, 19f, x.Dim, x.Size.X - Vx.F(10), 1);
            }, () => VxMusic.Instance?.PlayAt(at)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            var off = new VxItem(38f, 42f, x =>
            {
                x.RowBack();
                Vector2 c = x.Size * 0.5f;
                float s = Vx.F(6);
                Color ink = x.Hot ? Vx.Frost : Vx.Muted;
                x.DrawLine(c - new Vector2(s, s), c + new Vector2(s, s), ink, Vx.L(2.2f), true);
                x.DrawLine(c + new Vector2(-s, s), c + new Vector2(s, -s), ink, Vx.L(2.2f), true);
            }, () => Remove(at)) { TooltipText = Localization.Tr("Take it off the playlist") };
            into.AddChild(Vx.Row(0f, row, off));
        }
        if (focus >= 0 && into.GetChildCount() > 0)
            Callable.From(() => { if (IsInstanceValid(into) && into.IsInsideTree()) into.GetChild(Math.Min(focus, into.GetChildCount() - 1)).GetChild<Control>(0).GrabFocus(); }).CallDeferred();
    }

    // ---------------------------------------------------------------------------------------------- painting

    private static void Triangle(CanvasItem on, float x, float cy, Color c)
    {
        float s = Vx.F(7);
        on.DrawColoredPolygon(new[] { new Vector2(x - s * 0.8f, cy - s), new Vector2(x + s, cy), new Vector2(x - s * 0.8f, cy + s) }, c);
    }

    private void PaintNow()
    {
        VxMusic? m = VxMusic.Instance;
        string track = m?.Track ?? "";
        VxTracks.Entry? t = track.Length > 0 ? VxTracks.Find(track) : null;
        float w = _now.Size.X;
        if (track.Length == 0) { Vx.Text(_now, 0f, Vx.F(20), Localization.Tr("Nothing is playing"), Vx.Face.Bold, 22f, Vx.Muted, w); return; }
        string clock = $"{VxTracks.Clock(m!.Position)} / {VxTracks.Clock(m.Length > 0.0 ? m.Length : t?.Seconds ?? 0.0)}";
        Vx.Text(_now, 0f, Vx.F(18), t?.Title ?? track, Vx.Face.Bold, 22f, Vx.Frost, w - Vx.F(130));
        Vx.Text(_now, 0f, Vx.F(18), clock, Vx.Face.Semi, 19f, Vx.Muted, w, 1);
        string by = t is { Artist.Length: > 0 } ? t.Artist : "";
        string from = m.FromList ? "" : track == VxMusic.MenuTrack ? Localization.Tr("Menu music") : "";
        Vx.Text(_now, 0f, Vx.F(46), by.Length > 0 && from.Length > 0 ? $"{by}, {from}" : by + from, Vx.Face.Medium, 19f, Vx.Muted, w);
    }

    private void PaintCell(VxTable t, int row, int col, Rect2 r, bool sel)
    {
        if (row >= VxTracks.All.Count) return;
        VxTracks.Entry e = VxTracks.All[row];
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Vx.F(10), w = r.Size.X - Vx.F(20);
        Color ink = sel ? Vx.Ink : Vx.Frost, dim = sel ? Vx.MutedInk : Vx.Muted;
        switch (col)
        {
            case 0:
                if (VxMusic.Instance is { Paused: false } m && m.Track == e.Name) Triangle(t, r.GetCenter().X, cy, sel ? Vx.Ink : Vx.Cyan);
                else Vx.Text(t, x, cy, (row + 1).ToString(), Vx.Face.Semi, 19f, dim, w, 0);
                break;
            case 1:
                bool menu = e.Name == VxMusic.MenuTrack;
                string tag = Localization.Tr("Menu music");
                float chip = menu ? VxPaint.ChipWidth(tag) + Vx.F(14) : 0f;
                float used = Vx.Text(t, x, cy, e.Title, Vx.Face.Bold, 21f, ink, w - chip);
                if (menu) VxPaint.Chip(t, x + used + Vx.F(14), cy, tag, VxPaint.Tone.Cyan, sel);
                break;
            case 2: Vx.Text(t, x, cy, e.Artist, Vx.Face.Semi, 20f, dim, w); break;
            case 3: if (e.Seconds > 0.0) Vx.Text(t, x, cy, VxTracks.Clock(e.Seconds), Vx.Face.Semi, 20f, dim, w, 1); break;
            case 4:
                bool listed = VxMusic.List().Contains(e.Name);
                Vx.Text(t, x, cy, Localization.Tr(listed ? "In playlist" : "Add"), Vx.Face.Semi, 20f, listed ? dim : sel ? Vx.Ink : Vx.ChipText, w - Vx.F(8), 1);
                break;
        }
    }

    // -------------------------------------------------------------------------------------------------- keys

    protected override bool Shortcut(Key key)
    {
        if (_selected.Length == 0) return false;
        if (key == Key.A) { ToggleListed(_selected); return true; }
        if (key == Key.M) { VxServers.Save(VxMusic.MenuTrackCvar, _selected); return true; }
        return false;
    }

    private static string CountText() => $"{VxTracks.All.Count} {Localization.Tr("tracks in the game")}";
    public override Control BarTools() => _count = Vx.Data(CountText(), Vx.Face.Semi, 20f, Vx.Muted);

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[]
        { ("Enter", "Play"), ("A", VxMusic.List().Contains(_selected) ? "Remove from playlist" : "Add to playlist"), ("M", "Use as menu music"), ("Esc", "Home") };
    public override string Status() => Localization.Tr(VortexMenu.InMatch ? "Plays while you are in the menu, not during a match" : "Plays while you are in the menu");
}
