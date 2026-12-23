using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Every server, with filters for what people pick a server by: mode, rules and mods, how full it is, how far
/// away. The panel on the right says what joining the selected one means before you do it.</summary>
public sealed partial class ServersPage : VxPage
{
    /// <summary>Address to select when the page next opens.</summary>
    public static string? SelectNext;

    private const int ByName = 1, ByRules = 2, ByMode = 3, ByMap = 4, ByPlayers = 5, ByPing = 6;
    private const string FullCvar = "menu_slist_showfull", EmptyCvar = "menu_slist_showempty", PingCvar = "menu_slist_maxping";
    private const float PingTop = 400f;

    public override string Shot => "servers";
    // An empty set filters nothing: ticking a box narrows the list to it.
    private readonly HashSet<string> _modes = new(StringComparer.OrdinalIgnoreCase), _mods = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<VxServers.Code> _codes = new();
    private readonly List<ServerEntry> _list = new();
    private string _search = "", _selected = "", _shownDetail = "";
    private bool _favorites, _allModes;
    private int _sort = ByPlayers, _servers = -1;
    private bool _down = true;
    private double _since;
    private VxTable _table = null!;
    private VBoxContainer _filters = null!;
    private Control _detail = null!;
    private Label _foot = null!;
    private LineEdit? _box;
    private string _filterShape = "";

    private float SideW => Wide < 2200f ? 460f : 560f;

    protected override void Build()
    {
        _filters = Vx.Col(0f);
        Area(Vx.Scroll(Vx.Pad(_filters, 48f, 20f, 20f, 20f)), 0f, Top, null, Bottom, w: 300f, fill: Vx.Side);

        bool wide = Wide >= 2400f;
        var cols = new List<VxTable.Column> { new("", 46f), new("", 46f), new(Localization.Tr("Server"), 0f, -1, ByName), new(Localization.Tr("Rules"), 200f, -1, ByRules) };
        if (wide) cols.Add(new(Localization.Tr("Mode"), 176f, -1, ByMode));
        cols.Add(new(Localization.Tr("Map"), wide ? 230f : 200f, -1, ByMap));
        cols.Add(new(Localization.Tr("Players"), 150f, -1, ByPlayers));
        cols.Add(new(Localization.Tr("Ping"), 78f, 1, ByPing));
        _table = new VxTable(50f)
        {
            Columns = cols.ToArray(), Cell = PaintCell, ActionColumn = 0, SortKey = _sort, SortDown = _down,
            OnSelect = i => { _selected = _list[i].Address; ShowDetail(); },
            OnActivate = i => VxServers.Join(Host, _list[i].Address),
            OnCellPress = (i, _) => Favorite(_list[i]),
            OnSort = SortBy,
        };
        First = _table;
        _foot = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted);
        Area(Vx.Col(0f, _table, Vx.Pad(_foot, 16f, 10f, 0f, 12f)), 300f, Top, SideW, Bottom);
        Area(_detail = new Control { MouseFilter = MouseFilterEnum.Ignore }, null, Top, 0f, Bottom, w: SideW, fill: Vx.Side);

        _servers = -1;
        _filterShape = _shownDetail = "";
        Refill();
    }

    public override Control BarTools()
    {
        _box = VxControl.Search(_search, "Server, map, player or address", 330f, null);
        _box.TextChanged += t => { _search = t.Trim(); Refill(); };
        _box.TextSubmitted += _ => { if (LooksLikeAddress) VxServers.Join(Host, _search); else _table.GrabFocus(); };
        return Vx.Row(12f, new VxSegment(new[] { "All servers", "Favorites" }, _favorites ? 1 : 0, i => { _favorites = i == 1; Refill(); }, pad: 14f) { SizeFlagsVertical = SizeFlags.ShrinkCenter }, _box);
    }

    public override void Enter()
    {
        VxServers.Refresh();
        if (SelectNext is not { } at) return;
        SelectNext = null;
        // The server asked for has to be in the list, whatever the filters were left on.
        _modes.Clear(); _mods.Clear(); _codes.Clear();
        (_favorites, _search, _selected, _filterShape) = (false, "", at, "");
        if (_box is not null) _box.Text = "";
        Refill();
        int row = _list.FindIndex(s => s.Address == at);
        if (row >= 0) _table.Select(row);
    }

    public override void Tick(double delta)
    {
        VxServers.Poll();
        if ((_since += delta) < 0.5) return;
        _since = 0.0;
        if (_servers != VxServers.Revision) Refill(); else Foot();
    }

    public override void PictureLoaded() => _table.QueueRedraw();

    // ----------------------------------------------------------------------------------------------- the list

    private static string Mode(ServerEntry s) => s.Gametype == "ft" ? "freezetag" : s.Gametype;
    private bool LooksLikeAddress => _search.Length > 6 && !_search.Contains(' ') && (_search.Count(c => c == '.') == 3 && _search.All(c => char.IsAsciiDigit(c) || c is '.' or ':') || _search.StartsWith('[') || _search.Contains('.') && _search.Contains(':'));

    private bool Fits(ServerEntry s)
    {
        if (_favorites && !s.Favorite) return false;
        if (_modes.Count > 0 && !_modes.Contains(Mode(s))) return false;
        if (_codes.Count > 0 && !_codes.Contains(VxServers.CodeOf(s))) return false;
        if (_mods.Count > 0 && !_mods.Contains(VxServers.ModOf(s))) return false;
        bool keep = s.Favorite || s.IsLan;      // your own picks are never hidden for being empty, full or far
        if (!keep && s.Humans < 1 && MenuState.Cvars.GetFloat(EmptyCvar) == 0f) return false;
        if (!keep && s.FreeSlots < 1 && MenuState.Cvars.GetFloat(FullCvar) == 0f) return false;
        float most = MenuState.Cvars.GetFloat(PingCvar);
        if (!keep && most > 0f && s.Ping > most) return false;
        return _search.Length == 0 || Has(s.Name) || Has(s.Map) || Has(VxServers.MapTitle(s.Map)) || Has(VxServers.ModeName(s.Gametype)) || Has(s.PlayerNames) || Has(s.Address);
        bool Has(string text) => MenuColorCodes.Strip(text).Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private void Refill()
    {
        _servers = VxServers.Revision;
        BuildFilters();
        _list.Clear();
        foreach (ServerEntry s in VxServers.Known()) if (Fits(s)) _list.Add(s);
        int dir = _down ? -1 : 1;
        _list.Sort((a, b) =>
        {
            int c = _sort switch
            {
                ByName => string.Compare(VxServers.Name(a), VxServers.Name(b), StringComparison.OrdinalIgnoreCase),
                ByRules => string.Compare(Rules(a), Rules(b), StringComparison.OrdinalIgnoreCase),
                ByMode => string.Compare(VxServers.ModeName(a.Gametype), VxServers.ModeName(b.Gametype), StringComparison.OrdinalIgnoreCase),
                ByMap => string.Compare(VxServers.MapTitle(a.Map), VxServers.MapTitle(b.Map), StringComparison.OrdinalIgnoreCase),
                ByPing => 0,
                _ => a.Humans.CompareTo(b.Humans),
            } * dir;
            // Ties, and the ping column itself, go by ping; a server that never answered is always last.
            if (c != 0) return c;
            c = (a.Ping < 0 ? 1 : 0) - (b.Ping < 0 ? 1 : 0);
            if (c != 0) return c;
            c = a.Ping.CompareTo(b.Ping) * (_sort == ByPing ? dir : 1);
            return c != 0 ? c : string.CompareOrdinal(a.Address, b.Address);
        });
        _table.Count = _list.Count;
        int at = _list.FindIndex(s => s.Address == _selected);
        if (at < 0 && _list.Count > 0) { at = 0; _selected = _list[0].Address; }
        _table.Selected = at;
        _table.Empty = _list.Count > 0 ? "" : LooksLikeAddress ? Localization.Tr("Press Enter to join this address") : VxServers.Totals().Servers == 0 ? VxServers.TotalsText()
            : _favorites ? Localization.Tr("No favorites yet. Click a star, or press F on a server.") : Localization.Tr("No server fits these filters");
        Foot();
        ShowDetail();
    }

    private static string Rules(ServerEntry s) { foreach ((string t, _) in VxServers.Chips(s)) return t; return ""; }

    private void Foot()
    {
        int all = VxServers.Known().Count();
        ulong ago = (Time.GetTicksMsec() - VxServers.AskedAt) / 1000;
        string when = ago < 5 ? Localization.Tr("Checked just now") : ago < 60 ? Localization.Tr("Checked %d seconds ago").Replace("%d", (ago / 5 * 5).ToString()) : Localization.Tr("Checked %d minutes ago").Replace("%d", (ago / 60).ToString());
        string text = all == 0 ? "" : _list.Count == all ? $"{Localization.Tr("All %d servers shown").Replace("%d", all.ToString())}. {when}" : $"{Localization.Tr("%d of %s servers shown").Replace("%d", _list.Count.ToString()).Replace("%s", all.ToString())}. {when}";
        if (_foot.Text != text) _foot.Text = text;
    }

    private void SortBy(int key)
    {
        if (_sort == key) _down = !_down; else (_sort, _down) = (key, key == ByPlayers);
        (_table.SortKey, _table.SortDown) = (_sort, _down);
        Refill();
    }

    private void Favorite(ServerEntry s)
    {
        VxServers.Browser.ToggleFavorite(s.Address);
        _shownDetail = "";
        Refill();
    }

    // ----------------------------------------------------------------------------------------------- filters

    /// <summary>The filter column. It is only laid out anew when its rows change; otherwise the counts are updated.</summary>
    private void BuildFilters()
    {
        var modes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var codes = new Dictionary<VxServers.Code, int>();
        var mods = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int full = 0, empty = 0;
        foreach (ServerEntry s in VxServers.Known())
        {
            if (!s.Queried) continue;
            modes[Mode(s)] = modes.GetValueOrDefault(Mode(s)) + 1;
            VxServers.Code c = VxServers.CodeOf(s);
            codes[c] = codes.GetValueOrDefault(c) + 1;
            if (VxServers.ModOf(s) is { Length: > 0 } m) mods[m] = mods.GetValueOrDefault(m) + 1;
            if (s.FreeSlots < 1) full++;
            if (s.Humans < 1) empty++;
        }
        foreach (string m in _modes) modes.TryAdd(m, 0);
        foreach (string m in _mods) mods.TryAdd(m, 0);
        List<string> modeRows = modes.Keys.Where(m => VxServers.ModeName(m).Length > 0 && Vx.ModeIcon(m) is not null).OrderByDescending(m => modes[m]).ThenBy(m => m).ToList();
        int more = _allModes ? 0 : Math.Max(0, modeRows.Count - 8);
        if (more > 0) modeRows = modeRows.Take(8).Union(modeRows.Where(_modes.Contains)).ToList();
        List<string> modRows = mods.Keys.OrderByDescending(m => mods[m]).ThenBy(m => m).Take(7).Union(_mods).ToList();
        var codeRows = new[] { VxServers.Code.Stock, VxServers.Code.Changed, VxServers.Code.Mod, VxServers.Code.Xonotic }.Where(c => codes.ContainsKey(c) || _codes.Contains(c)).ToList();

        string shape = string.Join('|', modeRows) + "/" + more + "/" + string.Join('|', codeRows) + "/" + string.Join('|', modRows) + "/" + (_modes.Count > 0) + (_codes.Count > 0) + (_mods.Count > 0);
        if (shape != _filterShape)
        {
            bool focus = GetViewport()?.GuiGetFocusOwner() is { } f && _filters.IsAncestorOf(f);
            int index = focus ? _filters.GetChildren().IndexOf(GetViewport().GuiGetFocusOwner()) : -1;
            _filterShape = shape;
            foreach (Node n in _filters.GetChildren()) { _filters.RemoveChild(n); n.QueueFree(); }
            Head("Mode", _modes.Count > 0, _modes.Clear);
            foreach (string m in modeRows)
                _filters.AddChild(new VxCheck(VxServers.ModeShort(m), _modes.Contains(m), on => Tick(_modes, m, on), Vx.ModeIcon(m), translate: false) { Name = "m_" + m });
            if (more > 0)
                _filters.AddChild(new VxItem(0f, 31f, x => x.Put(0f, x.Size.Y * 0.5f, $"{more} {Localization.Tr("more modes")}", Vx.Face.Medium, 19f, x.Hot ? Vx.Frost : Vx.Muted), () => { _allModes = true; Refill(); }));
            if (codeRows.Count > 0)
            {
                Head("Game code", _codes.Count > 0, _codes.Clear);
                foreach (VxServers.Code c in codeRows)
                    _filters.AddChild(new VxCheck(c switch { VxServers.Code.Stock => "Stock rules", VxServers.Code.Changed => "Changed rules", VxServers.Code.Mod => "Mods", _ => "Xonotic servers" }, _codes.Contains(c), on => Tick(_codes, c, on)) { Name = "c_" + c });
            }
            if (modRows.Count > 0)
            {
                Head("Rules used", _mods.Count > 0, _mods.Clear);
                foreach (string m in modRows)
                    _filters.AddChild(new VxCheck(m, _mods.Contains(m), on => Tick(_mods, m, on), translate: false) { Name = "r_" + _filters.GetChildCount(), Count = mods[m].ToString() });
            }
            Head("Show", false, null);
            foreach ((string text, string cvar, string name) in new[] { ("Full servers", FullCvar, "full"), ("Empty servers", EmptyCvar, "empty") })
                _filters.AddChild(new VxCheck(text, MenuState.Cvars.GetFloat(cvar) != 0f, on => { VxServers.Save(cvar, on ? "1" : "0"); Refill(); }) { Name = name });
            _filters.AddChild(Vx.Gap(h: 18f));
            float ping = MenuState.Cvars.GetFloat(PingCvar);
            _filters.AddChild(new VxBlocks("Highest ping", ping <= 0f ? PingTop : ping, 20f, PingTop, 20f, v => v >= PingTop ? Localization.Tr("Any") : $"{v:0} ms", v => { VxServers.Save(PingCvar, v >= PingTop ? "0" : v.ToString("0")); Refill(); }));
            if (index >= 0 && index < _filters.GetChildCount() && _filters.GetChild(index) is Control { FocusMode: FocusModeEnum.All } again) again.GrabFocus();
        }
        foreach (Node n in _filters.GetChildren())
        {
            if (n is not VxCheck c) continue;
            string name = c.Name;
            string count = name == "full" ? full.ToString() : name == "empty" ? empty.ToString()
                : name.StartsWith("m_", StringComparison.Ordinal) ? modes.GetValueOrDefault(name[2..]).ToString()
                : name.StartsWith("c_", StringComparison.Ordinal) ? codes.GetValueOrDefault(Enum.Parse<VxServers.Code>(name[2..])).ToString() : c.Count;
            if (c.Count == count) continue;
            c.Count = count;
            c.QueueRedraw();
        }

        void Head(string text, bool any, Action? clear)
        {
            if (_filters.GetChildCount() > 0) _filters.AddChild(Vx.Gap(h: 16f));
            HBoxContainer row = Vx.Row(0f, Vx.T(text, Vx.Face.Display, 18f), Vx.Spring());
            row.CustomMinimumSize = new Vector2(0f, Vx.F(32));
            if (any && clear is not null)
            {
                string label = Localization.Tr("Clear");
                var x = new VxItem(0f, 28f, i => i.Put(0f, i.Size.Y * 0.5f, label, Vx.Face.Semi, 18f, i.Hot ? Vx.Frost : Vx.Blue), () => { clear(); Refill(); });
                x.CustomMinimumSize = new Vector2(Vx.Width(label, Vx.Face.Semi, 18f), Vx.F(28));
                row.AddChild(x);
            }
            _filters.AddChild(row);
        }
    }

    private void Tick<T>(HashSet<T> set, T item, bool on)
    {
        if (on) set.Add(item); else set.Remove(item);
        Refill();
    }

    // ------------------------------------------------------------------------------------------------ detail

    private void ShowDetail()
    {
        ServerEntry? s = _list.Find(e => e.Address == _selected);
        string now = s is null ? "-" : $"{s.Address}|{s.Name}|{s.Map}|{s.Gametype}|{s.Players}|{s.Bots}|{s.MaxPlayers}|{s.Ping / 5}|{s.Favorite}|{s.PlayerNames}|{s.Queried}";
        if (now == _shownDetail) return;
        _shownDetail = now;
        foreach (Node n in _detail.GetChildren()) { _detail.RemoveChild(n); n.QueueFree(); }
        if (s is null) return;

        float pad = 28f, w = SideW - pad * 2f;
        var pic = new Control { MouseFilter = MouseFilterEnum.Ignore, ClipContents = true }.At(0f, 0f, 0f, null, h: 210f);
        Texture2D? map = Vx.MapPicture(s.Map);
        pic.Draw += () =>
        {
            var r = new Rect2(Vector2.Zero, pic.Size);
            VxPaint.Cover(pic, map, r);
            Color clear = new(Vx.Side, 0f), full = new(Vx.Side, 1f);
            float mid = r.Size.Y * 0.4f;
            pic.DrawPolygon(new Vector2[] { new(0f, mid), new(r.End.X, mid), r.End, new(0f, r.End.Y) }, new[] { clear, clear, full, full });
        };
        _detail.AddChild(pic);

        VBoxContainer col = Vx.Col(0f);
        string title = VxServers.MapTitle(s.Map);
        col.AddChild(Line(title.Length > 0 ? title : VxServers.Name(s), Vx.Face.Display, 31f, 42f, Vx.Frost));
        col.AddChild(Line(VxServers.Name(s), Vx.Face.BodyBold, 19f, 28f, Vx.Frost));
        string mode = VxServers.ModeName(s.Gametype);
        if (mode.Length > 0) col.AddChild(Line(mode, Vx.Face.Body, 18f, 28f, Vx.Muted));
        col.AddChild(Vx.Gap(h: 12f));

        var facts = new List<(string, string)>();
        if (s.Queried)
        {
            facts.Add(("Players", s.Bots > 0 ? $"{s.Humans}, {Localization.Tr("and")} {s.Bots} {Localization.Tr(s.Bots == 1 ? "bot" : "bots")}" : s.Humans.ToString()));
            facts.Add(("Free slots", s.FreeSlots.ToString()));
            facts.Add(("Ping", s.Ping < 0 ? Localization.Tr("No answer") : $"{s.Ping} ms"));
            if (s.HasPlayerStats) facts.Add(("Player stats", Localization.Tr("Recorded")));
            if (s.IsVortexArena && s.Version.Length > 0) facts.Add(("Version", s.Version));
            if (s.Map.Length > 0) facts.Add(("Map file", Localization.Tr(MenuState.Vfs is { } v && (v.Exists($"maps/{s.Map}.bsp") || v.Exists($"maps/{s.Map}.vmap")) ? "Installed" : "Downloads on joining")));
        }
        facts.Add(("Address", s.Address));
        foreach ((string k, string v) in facts)
        {
            string label = Localization.Tr(k), value = v;
            col.AddChild(new Control { CustomMinimumSize = new Vector2(0f, Vx.F(38)), MouseFilter = MouseFilterEnum.Ignore }.With(c => c.Draw += () =>
            {
                float cy = c.Size.Y * 0.5f, lw = Vx.F(150);
                c.DrawRect(new Rect2(0f, 0f, c.Size.X, 1f), Vx.Light(0.12f));
                Vx.Text(c, 0f, cy, label, Vx.Face.Medium, 19f, Vx.Muted, lw);
                Vx.Text(c, lw, cy, value, Vx.Face.Semi, 20f, Vx.Frost, c.Size.X - lw, 1);
            }));
        }

        string rules = s.IsIncompatibleXonotic ? "This server runs Xonotic's own code. The game joins it through its Xonotic mode, which needs Xonotic's data files."
            : VxServers.ModOf(s).Length > 0 ? "This server plays by its own rules, so weapons, movement and scoring can differ from the normal game."
            : s.PureAvailable && !s.Pure ? "The server's owner has changed some of the normal settings." : "";
        List<(string Text, VxPaint.Tone Tone)> chips = VxServers.Chips(s).ToList();
        if (s.Queried && chips.Count > 0)
        {
            col.AddChild(Vx.Gap(h: 22f));
            col.AddChild(VxPanel.Heading("Rules", null, out _, 19f));
            col.AddChild(new Control { CustomMinimumSize = new Vector2(0f, Vx.F(28)), MouseFilter = MouseFilterEnum.Ignore }.With(c => c.Draw += () =>
            {
                float x = 0f;
                foreach ((string t, VxPaint.Tone tone) in chips) x += VxPaint.Chip(c, x, c.Size.Y * 0.5f, t, tone, size: 18f) + Vx.F(8);
            }));
            if (rules.Length > 0) col.AddChild(Vx.Pad(Vx.T(rules, Vx.Face.Body, 18f, Vx.ChipText, wrap: true), 0f, 12f, 0f, 0f));
        }
        string[] names = MenuColorCodes.Strip(s.PlayerNames).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length > 0)
        {
            col.AddChild(Vx.Gap(h: 22f));
            col.AddChild(VxPanel.Heading("Playing now", names.Length.ToString(), out _, 19f));
            foreach (string n in names.Take(24)) col.AddChild(Line(n, Vx.Face.Semi, 20f, 32f, Vx.Frost));
        }
        _detail.AddChild(Vx.Scroll(col).At(pad, 150f, pad, 54f + 26f + 20f));

        string at = s.Address;
        var join = new VxButton("Join", VxButton.Kind.Primary, 1, () => VxServers.Join(Host, at)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        HBoxContainer buttons = Vx.Row(9f, join,
            Tall(new VxButton(s.Favorite ? "Unfavorite" : "Favorite", VxButton.Kind.Plain, 2, () => { if (VxServers.Browser.FindByAddress(at) is { } e) Favorite(e); })),
            Tall(new VxButton("Info", VxButton.Kind.Plain, 2, () => Host.Menu?.Push(new DialogServerInfo(at)))));
        _detail.AddChild(buttons.At(pad, null, pad, 26f, h: 54f));

        static VxButton Tall(VxButton b) { b.CustomMinimumSize = new Vector2(b.CustomMinimumSize.X, Vx.F(54)); return b; }
        Control Line(string text, Vx.Face face, float size, float h, Color c) => new Control { CustomMinimumSize = new Vector2(0f, Vx.F(h)), MouseFilter = MouseFilterEnum.Ignore }
            .With(l => l.Draw += () => Vx.Text(l, 0f, l.Size.Y * 0.5f, text, face, size, c, l.Size.X));
    }

    // ----------------------------------------------------------------------------------------------- painting

    private void PaintCell(VxTable t, int row, int col, Rect2 r, bool sel)
    {
        if (row >= _list.Count) return;
        ServerEntry s = _list[row];
        if (t.Columns.Length < 8 && col >= 4) col++;       // the narrow layout has no mode column
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Vx.F(10), w = r.Size.X - Vx.F(20);
        Color ink = sel ? Vx.Ink : s.Queried ? Vx.Frost : Vx.Muted, dim = sel ? Vx.MutedInk : Vx.Muted;
        switch (col)
        {
            case 0: Vx.Star(t, new Vector2(r.Position.X + Vx.F(27), cy), 19f, s.Favorite, s.Favorite ? sel ? new Color("b27600") : Vx.Amber : Vx.A(dim, 0.7f)); break;
            case 1:
                if (Vx.ModeIcon(s.Gametype) is { } icon) t.DrawTextureRect(icon, new Rect2(Mathf.Round(r.Position.X + Vx.F(6)), Mathf.Round(cy - Vx.F(14)), Vx.F(28), Vx.F(28)), false, ink);
                break;
            case 2: Vx.Text(t, x, cy, VxServers.Name(s), Vx.Face.Bold, 20f, ink, w); break;
            case 3:
                foreach ((string text, VxPaint.Tone tone) in VxServers.Chips(s))
                {
                    if (x + VxPaint.ChipWidth(text) > r.End.X) break;
                    x += VxPaint.Chip(t, x, cy, text, tone, sel) + Vx.F(6);
                }
                break;
            case 4: Vx.Text(t, x, cy, VxServers.ModeName(s.Gametype), Vx.Face.Semi, 20f, dim, w); break;
            case 5:
                if (s.Map.Length == 0) break;
                if (Vx.MapThumb(s.Map) is { } shot) VxPaint.Cover(t, shot, new Rect2(x, Mathf.Round(cy - Vx.F(18)), Vx.F(58), Vx.F(36)));
                Vx.Text(t, x + Vx.F(70), cy, VxServers.MapTitle(s.Map), Vx.Face.Semi, 20f, ink, w - Vx.F(70));
                break;
            case 6: if (s.Queried) VxPaint.Players(t, x, cy, s, ink); break;
            case 7: Vx.Text(t, x, cy, s.PingText, Vx.Face.Semi, 20f, VxServers.PingColor(s.Ping, sel), w, 1); break;
        }
    }

    // -------------------------------------------------------------------------------------------------- keys

    protected override bool Shortcut(Key key)
    {
        switch (key)
        {
            case Key.F when _table.Selected >= 0 && _table.Selected < _list.Count: Favorite(_list[_table.Selected]); return true;
            case Key.Slash: _box?.GrabFocus(); _box?.SelectAll(); return true;
            case Key.F5: VxServers.Refresh(true); return true;
        }
        return false;
    }

    public override bool Back()
    {
        if (_box?.HasFocus() == true) { _box.ReleaseFocus(); _table.GrabFocus(); return true; }
        if (_search.Length == 0) return false;
        _search = "";
        if (_box is not null) _box.Text = "";
        Refill();
        return true;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Join"), ("F", "Favorite"), ("/", "Search"), ("F5", "Refresh"), ("Esc", "Home") };
    public override string Status() => VxServers.TotalsText();
}
