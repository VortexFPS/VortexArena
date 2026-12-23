using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Godot;
using VortexArena.Game.Legacy;
using VortexArena.Net.Demo;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Recorded matches: the game's own recordings (<see cref="Net.DemoFiles"/>), and Xonotic's demo files for those who
/// have its data. A recording only plays in the version of the game that made it; the others are listed, dimmed.
/// </summary>
public sealed partial class DemosPage : VxPage
{
    private const float ListW = 1380f, SideW = 560f;
    private sealed record Demo(string Path, string Name, string Map, DateTime? When, long Bytes)
    {
        public bool Ours, Auto, Playable = true;
        public string Mode = "";
        public float Seconds;
        public IReadOnlyList<string> Players = Array.Empty<string>();
    }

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
        Read();
        _table = new VxTable(66f)
        {
            Columns = new VxTable.Column[] { new(Localization.Tr("Demo"), 0f, -1, 1), new(Localization.Tr("Recorded"), 300f, -1, 2), new(Localization.Tr("Length"), 100f, 1, 4), new(Localization.Tr("Size"), 120f, 1, 3) },
            Cell = PaintCell, SortKey = _sort, SortDown = _down, Empty = Localization.Tr(_all.Count == 0 ? "No recordings yet. Play a match on this computer and it appears here." : "Nothing matches"),
            OnSelect = i => { _selected = _list[i].Path; ShowDetail(); },
            OnActivate = i => Play(_list[i], false),
            OnSort = k => { (_down, _sort) = (k == _sort ? !_down : k != 1, k); Fill(); },
        };
        First = _table;
        float list = Mathf.Min(ListW, Wide - SideW - 72f), left = Mid(list + 24f + SideW);
        Area(Vx.Pad(_table, 24f, 0f, 0f, 0f), left, Top, null, Bottom, w: list);
        AddChild(_detail = Vx.Col(0f).At(left + list + 24f, Top + 24f, null, null, w: SideW));
        Fill();
    }

    public override void Enter()
    {
        // A match played since the page was last open has left a new recording.
        if (_table is null || _all.Count(d => d.Ours) == Net.DemoFiles.All().Count()) return;
        Read();
        Fill();
    }

    private void Read()
    {
        _all = MenuState.Vfs is null ? new() : MenuDataBridge.Files.Find("demos/", ".dem").Select(Parse).ToList();
        VortexArena.Common.GameInit.PrewarmCatalogs();   // the version check below hashes these lists
        foreach (string file in Net.DemoFiles.All())
            if (Own(file) is { } d) _all.Add(d);
    }

    private static Demo? Own(string file)
    {
        try
        {
            DemoHeaderInfo h = DemoFormat.ReadHeader(file);
            string map = Path.GetFileNameWithoutExtension(h.MapName);
            return new Demo(file, VxServers.MapTitle(map), map, DateTimeOffset.FromUnixTimeMilliseconds(h.StartWallclockUnixMs).LocalDateTime, new FileInfo(file).Length)
            {
                Ours = true, Auto = Net.DemoFiles.IsAuto(file), Playable = h.BuildParity == Net.NetProtocol.BuildParity(),
                Mode = VxServers.ModeName(h.Gametype), Seconds = h.DurationSeconds, Players = h.Roster.Select(r => MenuColorCodes.Strip(r.Name)).Where(n => n.Length > 0).Distinct().ToList(),
            };
        }
        // Damaged, or the match being recorded right now.
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { return null; }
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
        IEnumerable<Demo> some = _all.Where(d => _search.Length == 0 || d.Path.Contains(_search, StringComparison.OrdinalIgnoreCase) || d.Name.Contains(_search, StringComparison.OrdinalIgnoreCase) || d.Mode.Contains(_search, StringComparison.OrdinalIgnoreCase) || d.Players.Any(n => n.Contains(_search, StringComparison.OrdinalIgnoreCase)));
        some = _sort switch { 1 => some.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase), 3 => some.OrderBy(d => d.Bytes), 4 => some.OrderBy(d => d.Seconds), _ => some.OrderBy(d => d.When ?? DateTime.MinValue) };
        _list = _down ? some.Reverse().ToList() : some.ToList();
        (_table.SortKey, _table.SortDown) = (_sort, _down);
        _table.Count = _list.Count;
        int at = _list.FindIndex(d => d.Path == _selected);
        if (at < 0 && _list.Count > 0) { at = 0; _selected = _list[0].Path; }
        _table.Selected = at;
        ShowDetail();
    }

    private static string Weight(long b) => b <= 0 ? "" : b < 1 << 20 ? $"{Math.Max(1, b >> 10)} KB" : $"{b / 1048576.0:0.0} MB";
    private static string Length(float s) => s <= 0f ? "" : $"{(int)s / 60}:{(int)s % 60:00}";
    private static string Date(DateTime? t) => t?.ToString("MMMM d, yyyy, h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-US")) ?? "";

    private void ShowDetail()
    {
        foreach (Node n in _detail.GetChildren()) { _detail.RemoveChild(n); n.QueueFree(); }
        int at = _table.Selected;
        if (at >= 0 && at < _list.Count) Describe(_list[at]);
        var rec = new VxPanel(gap: 8f, accent: false);
        rec.Body.AddChild(new VxCheck("Record my matches", MenuState.Cvars.GetFloat(Net.DemoFiles.AutoCvar) != 0f, on => VxServers.Save(Net.DemoFiles.AutoCvar, on ? "1" : "0")));
        rec.Body.AddChild(Vx.Data(string.Format(Localization.Tr("Matches played or hosted on this computer. The newest {0} stay; keep one to save it for good."), (int)MenuState.Cvars.GetFloat(Net.DemoFiles.KeepCvar)), Vx.Face.Body, 17f, Vx.Muted, wrap: true));
        _detail.AddChild(rec);
    }

    private void Describe(Demo d)
    {
        var p = new VxPanel(gap: 12f);
        p.Body.AddChild(Vx.Data(d.Name, Vx.Face.Display, 27f).Clip());
        if (Vx.MapPicture(d.Map) is { } pic) p.Body.AddChild(Vx.Picture(pic, 0f, 230f, cover: true));
        p.Body.AddChild(Vx.Data(string.Join(", ", new[] { d.Mode, Date(d.When), Length(d.Seconds), Weight(d.Bytes) }.Where(s => s.Length > 0)), Vx.Face.Semi, 20f, Vx.Muted, wrap: true));
        if (d.Players.Count > 0) p.Body.AddChild(Vx.Data(string.Join(", ", d.Players), Vx.Face.Semi, 19f, Vx.ChipText, wrap: true));
        if (d.Ours) Own(p, d);
        else if (LegacyData.IsConfigured(MenuState.Cvars))
            p.Body.AddChild(Vx.Pad(Vx.Row(10f,
                new VxButton("Play demo", VxButton.Kind.Primary, 2, () => Play(d, false)) { SizeFlagsHorizontal = SizeFlags.ExpandFill },
                new VxButton("Benchmark", VxButton.Kind.Plain, 2, () => Play(d, true)) { TooltipText = Localization.Tr("Play it as fast as this computer can, and count the frames"), SizeFlagsHorizontal = SizeFlags.ExpandFill }), 0f, 8f, 0f, 0f));
        else
            p.Body.AddChild(Vx.T("Playing Xonotic demos needs Xonotic's own data files, and the game has not found any.", Vx.Face.Body, 18f, Vx.ChipText, wrap: true));
        _detail.AddChild(p);
        _detail.AddChild(Vx.Gap(h: 12f));
    }

    private void Own(VxPanel p, Demo d)
    {
        if (!d.Playable) p.Body.AddChild(Vx.T("Another version of the game recorded this match, so this version cannot play it.", Vx.Face.Body, 18f, Vx.Amber, wrap: true));
        var row = Vx.Row(10f, new VxButton("Watch", VxButton.Kind.Primary, 2, () => Play(d, false)) { Disabled = !d.Playable, SizeFlagsHorizontal = SizeFlags.ExpandFill });
        if (d.Auto) row.AddChild(new VxButton("Keep", VxButton.Kind.Plain, 2, () => { if (Net.DemoFiles.Keep(d.Path) is { } to) _selected = to; Read(); Fill(); }) { TooltipText = Localization.Tr("Save this recording, so it is not deleted when newer ones arrive") });
        row.AddChild(new VxButton("Delete", VxButton.Kind.Plain, 2, () => Host.Ask("Delete this recording?", null, ("Delete", () => { try { File.Delete(d.Path); } catch (IOException) { } Read(); Fill(); }), ("Cancel", () => { }))));
        p.Body.AddChild(Vx.Pad(row, 0f, 8f, 0f, 0f));
    }

    private void Play(Demo d, bool timing)
    {
        if (d.Ours ? !d.Playable : !LegacyData.IsConfigured(MenuState.Cvars)) return;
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
        if (!d.Playable) (ink, dim) = (Vx.A(ink, 0.6f), Vx.A(dim, 0.6f));
        switch (col)
        {
            case 0:
                var box = new Rect2(x, Mathf.Round(cy - Vx.F(25)), Vx.F(84), Vx.F(50));
                t.DrawRect(box, Vx.A(dim, 0.2f));
                if (Vx.MapThumb(d.Map) is { } pic) VxPaint.Cover(t, pic, box);
                float nw = Vx.Text(t, x + Vx.F(100), cy, d.Name, Vx.Face.Bold, 21f, ink, w - Vx.F(100));
                string note = !d.Playable ? Localization.Tr("Other version") : d.Ours ? d.Mode : "Xonotic";
                Vx.Text(t, x + Vx.F(116) + nw, cy, note, Vx.Face.Semi, 19f, dim, w - Vx.F(116) - nw);
                break;
            case 1: Vx.Text(t, x, cy, Date(d.When), Vx.Face.Semi, 20f, dim, w); break;
            case 2: Vx.Text(t, x, cy, Length(d.Seconds), Vx.Face.Semi, 20f, dim, w, 1); break;
            case 3: Vx.Text(t, x, cy, Weight(d.Bytes), Vx.Face.Semi, 20f, dim, w, 1); break;
        }
    }

    public override void PictureLoaded() => _table.QueueRedraw();
    public override Control BarTools() => VxControl.Search(_search, "Map or file name", 300f, t => { _search = t; Fill(); });

    protected override bool Shortcut(Key key)
    {
        if (key != Key.B || _table.Selected < 0 || _table.Selected >= _list.Count || _list[_table.Selected].Ours) return false;
        Play(_list[_table.Selected], true);
        return true;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Play"), ("Esc", "Home") };
    public override string Status() => $"{_all.Count} {Localization.Tr(_all.Count == 1 ? "demo" : "demos")}";
}
