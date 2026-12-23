using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Godot;
using VortexArena.Game.Legacy;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Recorded matches. The game plays Xonotic's demo files but does not record its own yet, so this page is only offered
/// when there are files to play (<see cref="Any"/>).
/// </summary>
public sealed partial class DemosPage : VxPage
{
    private const float ListW = 1380f, SideW = 560f;
    private sealed record Demo(string Path, string Name, string Map, DateTime? When, long Bytes);

    private static bool? _any;
    static DemosPage() => MenuState.ContentRescanned += () => _any = null;

    /// <summary>True when there is a demo to play, which is when the page is listed under Media.</summary>
    public static bool Any => MenuState.Vfs is not null && (_any ??= MenuDataBridge.Files.Find("demos/", ".dem").Any());

    public override string Shot => "media";
    public override bool ShowsFirst => true;

    private List<Demo> _all = new(), _list = new();
    private VxTable _table = null!;
    private Control _detail = null!;
    private string _search = "", _selected = "";
    private int _sort = 2;
    private bool _down = true;

    protected override void Build()
    {
        _all = MenuDataBridge.Files.Find("demos/", ".dem").Select(Parse).ToList();
        _table = new VxTable(66f)
        {
            Columns = new VxTable.Column[] { new(Localization.Tr("Demo"), 0f, -1, 1), new(Localization.Tr("Recorded"), 300f, -1, 2), new(Localization.Tr("Size"), 120f, 1, 3) },
            Cell = PaintCell, SortKey = _sort, SortDown = _down, Empty = Localization.Tr("Nothing matches"),
            OnSelect = i => { _selected = _list[i].Path; ShowDetail(); },
            OnActivate = i => Play(_list[i], false),
            OnSort = k => { (_down, _sort) = (k == _sort ? !_down : k != 1, k); Fill(); },
        };
        First = _table;
        Area(Vx.Pad(_table, 24f, 0f, 0f, 0f), 0f, Top, null, Bottom, w: Mathf.Min(ListW, Wide - SideW - 96f));
        AddChild(_detail = Vx.Col(0f).At(null, null, 48f, Bottom + 36f, w: SideW));
        Fill();
    }

    private static Demo Parse(string path)
    {
        string name = MenuColorCodes.Strip(path["demos/".Length..^".dem".Length]), file = Path.GetFileName(name);
        // Xonotic names its own recordings by the time and the map: 2026-12-20_21-45_stormkeep.
        Match m = Regex.Match(file, @"^(\d{4}-\d\d-\d\d)_(\d\d-\d\d)(?:-\d\d)?_(.+)$");
        DateTime? when = null;
        long bytes = 0;
        if (MenuState.Vfs?.TryResolveDiskPath(path) is { } disk && File.Exists(disk))
        {
            var f = new FileInfo(disk);
            (when, bytes) = (f.LastWriteTime, f.Length);
        }
        if (m.Success && DateTime.TryParseExact(m.Groups[1].Value + m.Groups[2].Value, "yyyy-MM-ddHH-mm", null, System.Globalization.DateTimeStyles.None, out DateTime t)) when = t;
        string map = m.Success ? m.Groups[3].Value : "";
        return new Demo(path, map.Length > 0 ? VxServers.MapTitle(map) : name, map, when, bytes);
    }

    private void Fill()
    {
        IEnumerable<Demo> some = _all.Where(d => _search.Length == 0 || d.Path.Contains(_search, StringComparison.OrdinalIgnoreCase) || d.Name.Contains(_search, StringComparison.OrdinalIgnoreCase));
        some = _sort switch { 1 => some.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase), 3 => some.OrderBy(d => d.Bytes), _ => some.OrderBy(d => d.When ?? DateTime.MinValue) };
        _list = _down ? some.Reverse().ToList() : some.ToList();
        (_table.SortKey, _table.SortDown) = (_sort, _down);
        _table.Count = _list.Count;
        int at = _list.FindIndex(d => d.Path == _selected);
        if (at < 0 && _list.Count > 0) { at = 0; _selected = _list[0].Path; }
        _table.Selected = at;
        ShowDetail();
    }

    private static string Weight(long b) => b <= 0 ? "" : b < 1 << 20 ? $"{Math.Max(1, b >> 10)} KB" : $"{b / 1048576.0:0.0} MB";
    private static string Date(DateTime? t) => t?.ToString("MMMM d, yyyy, h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-US")) ?? "";

    private void ShowDetail()
    {
        foreach (Node n in _detail.GetChildren()) { _detail.RemoveChild(n); n.QueueFree(); }
        int at = _table.Selected;
        if (at < 0 || at >= _list.Count) return;
        Demo d = _list[at];
        var p = new VxPanel(gap: 12f);
        p.Body.AddChild(Vx.Data(d.Name, Vx.Face.Display, 27f).Clip());
        if (Vx.MapPicture(d.Map) is { } pic) p.Body.AddChild(Vx.Picture(pic, 0f, 230f, cover: true));
        p.Body.AddChild(Vx.Data(string.Join(", ", new[] { Date(d.When), Weight(d.Bytes) }.Where(s => s.Length > 0)), Vx.Face.Semi, 20f, Vx.Muted));
        if (LegacyData.IsConfigured(MenuState.Cvars))
            p.Body.AddChild(Vx.Pad(Vx.Row(10f,
                new VxButton("Play demo", VxButton.Kind.Primary, 2, () => Play(d, false)) { SizeFlagsHorizontal = SizeFlags.ExpandFill },
                new VxButton("Benchmark", VxButton.Kind.Plain, 2, () => Play(d, true)) { TooltipText = Localization.Tr("Play it as fast as this computer can, and count the frames"), SizeFlagsHorizontal = SizeFlags.ExpandFill }), 0f, 8f, 0f, 0f));
        else
            p.Body.AddChild(Vx.T("Playing Xonotic demos needs Xonotic's own data files, and the game has not found any.", Vx.Face.Body, 18f, Vx.ChipText, wrap: true));
        _detail.AddChild(p);
    }

    private void Play(Demo d, bool timing)
    {
        if (!LegacyData.IsConfigured(MenuState.Cvars)) return;
        void Start() => MenuCommand.PlayDemo?.Invoke(d.Path, timing);
        if (VortexMenu.InMatch) Host.Ask("Leave this match?", "Playing a demo ends the match you are in.", ("Leave and play", Start), ("Stay", () => { }));
        else Start();
    }

    private void PaintCell(VxTable t, int row, int col, Rect2 r, bool sel)
    {
        if (row >= _list.Count) return;
        Demo d = _list[row];
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Vx.F(10), w = r.Size.X - Vx.F(20);
        Color ink = sel ? Vx.Ink : Vx.Frost, dim = sel ? Vx.MutedInk : Vx.Muted;
        switch (col)
        {
            case 0:
                var box = new Rect2(x, Mathf.Round(cy - Vx.F(25)), Vx.F(84), Vx.F(50));
                t.DrawRect(box, Vx.A(dim, 0.2f));
                if (Vx.MapThumb(d.Map) is { } pic) VxPaint.Cover(t, pic, box);
                Vx.Text(t, x + Vx.F(100), cy, d.Name, Vx.Face.Bold, 21f, ink, w - Vx.F(100));
                break;
            case 1: Vx.Text(t, x, cy, Date(d.When), Vx.Face.Semi, 20f, dim, w); break;
            case 2: Vx.Text(t, x, cy, Weight(d.Bytes), Vx.Face.Semi, 20f, dim, w, 1); break;
        }
    }

    public override void PictureLoaded() => _table.QueueRedraw();
    public override Control BarTools() => VxControl.Search(_search, "Map or file name", 300f, t => { _search = t; Fill(); });

    protected override bool Shortcut(Key key)
    {
        if (key != Key.B || _table.Selected < 0 || _table.Selected >= _list.Count) return false;
        Play(_list[_table.Selected], true);
        return true;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Play"), ("B", "Benchmark"), ("Esc", "Home") };
    public override string Status() => $"{_all.Count} {Localization.Tr(_all.Count == 1 ? "demo" : "demos")}";
}
