using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Conductor.Protocol;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Net;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>Every server, with filters for what people pick a server by: mode, rules and mods, how full it is, how far
/// away. Matches with people in them come first and get a picture; the empty servers follow as plain lines. The panel on
/// the right says what joining the selected one means before you do it.</summary>
public sealed partial class ServersPage : VxPage
{
    /// <summary>Address to select when the page next opens.</summary>
    public static string? SelectNext;

    private const int ByName = 1, ByRules = 2, ByMap = 4, ByPlayers = 5, ByPing = 6;
    private const string FullCvar = "menu_slist_showfull", EmptyCvar = "menu_slist_showempty", PingCvar = "menu_slist_maxping";
    private const float PingTop = 400f;

    private static readonly ServerGameFilter[] GameFilters =
    {
        ServerGameFilter.All,
        ServerGameFilter.VortexArena,
        ServerGameFilter.Xonotic,
        ServerGameFilter.Rexuiz,
    };

    public override string Shot => "servers";
    // An empty set filters nothing: ticking a box narrows the list to it.
    private readonly HashSet<string> _modes = new(StringComparer.OrdinalIgnoreCase), _mods = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<VxServers.Code> _codes = new();
    private readonly List<ServerEntry> _list = new();
    // What the table shows: a server, or for null the heading of the part that follows.
    private readonly List<ServerEntry?> _lines = new();
    private readonly Dictionary<int, (string Title, int Count, bool Accent)> _headings = new();
    private readonly List<VxItem> _gamePills = new();
    private readonly int[] _gameCounts = new int[GameFilters.Length];
    private ServerGameFilter _gameFilter = ServerGameFilter.All;
    private string _search = "", _selected = "", _shownDetail = "";
    private bool _favorites, _peopled, _allModes, _customSort;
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
        _table = new VxTable(50f)
        {
            Columns = new VxTable.Column[]
            {
                new("", 58f), new("", 164f), new(Localization.Tr("Server"), 0f, -1, ByName), new(Localization.Tr("Rules"), wide ? 230f : 200f, -1, ByRules),
                new(Localization.Tr("Map"), wide ? 220f : 180f, -1, ByMap), new(Localization.Tr("Players"), wide ? 220f : 190f, -1, ByPlayers), new(Localization.Tr("Ping"), 116f, 1, ByPing),
            },
            Cell = PaintCell, ActionColumn = 0, SortKey = _sort, SortDown = _down,
            RowUnits = i => _lines[i] is not { } s ? 58f : Lively(s) ? 92f : 50f, IsHeading = i => _lines[i] is null, Heading = PaintHeading,
            OnSelect = i => { _selected = _lines[i]!.Address; ShowDetail(); },
            OnActivate = i => VxServers.Join(Host, _lines[i]!.Address),
            OnCellPress = (i, _) => Favorite(_lines[i]!),
            OnSort = SortBy,
        };
        First = _table;
        Control gameBar = BuildGameBar();
        _foot = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted);
        Area(Vx.Col(0f, gameBar, _table, Vx.Pad(_foot, 16f, 10f, 0f, 12f)), 300f, Top, SideW, Bottom);
        Area(_detail = new Control { MouseFilter = MouseFilterEnum.Ignore }, null, Top, 0f, Bottom, w: SideW, fill: Vx.Side);

        _servers = -1;
        _filterShape = _shownDetail = "";
        Refill();
    }

    private Control BuildGameBar()
    {
        _gamePills.Clear();
        HBoxContainer row = Vx.Row(6f);
        for (int i = 0; i < GameFilters.Length; i++)
        {
            int idx = i;
            ServerGameFilter filter = GameFilters[i];
            string label = Localization.Tr(VxServers.GameFilterLabel(filter));
            string iconSlug = VxServers.GameFilterIconSlug(filter);
            var pill = new VxItem(0f, 36f, x => PaintGamePill(x, idx, label, iconSlug), () => SelectGameFilter(filter))
            {
                Selected = filter == _gameFilter,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            pill.CustomMinimumSize = new Vector2(MeasureGamePill(idx, label, iconSlug), Vx.F(36f));
            _gamePills.Add(pill);
            row.AddChild(pill);
        }
        return Vx.Pad(row, 16f, 10f, 16f, 10f);
    }

    private float MeasureGamePill(int idx, string label, string iconSlug)
    {
        float w = Vx.F(28f) + Vx.Width(label, Vx.Face.Semi, 18f);
        if (iconSlug.Length > 0 && Vx.GameIcon(iconSlug) is not null)
            w += Vx.F(26f);
        if (_gameCounts[0] > 0)
            w += Vx.F(8f) + Vx.Width(_gameCounts[idx].ToString(CultureInfo.InvariantCulture), Vx.Face.Medium, 17f);
        return w;
    }

    private void PaintGamePill(VxItem x, int idx, string label, string iconSlug)
    {
        x.DrawRect(x.Box, x.Selected ? (Vx.Look == Vx.Finish.Slipstream ? Vx.Frost : Vx.Blue) : Vx.Light(x.Hot ? 0.2f : 0.09f));
        float cy = x.Size.Y * 0.5f;
        Texture2D? icon = iconSlug.Length > 0 ? Vx.GameIcon(iconSlug) : null;
        string count = _gameCounts[0] > 0 ? _gameCounts[idx].ToString(CultureInfo.InvariantCulture) : "";
        float iconW = icon is not null ? Vx.F(26f) : 0f;
        float labelW = Vx.Width(label, Vx.Face.Semi, 18f);
        float countW = count.Length > 0 ? Vx.F(8f) + Vx.Width(count, Vx.Face.Medium, 17f) : 0f;
        float left = Mathf.Round((x.Size.X - (iconW + labelW + countW)) * 0.5f);
        if (icon is not null)
        {
            float s = Vx.F(18f);
            x.DrawTextureRect(icon, new Rect2(left, Mathf.Round(cy - s * 0.5f), s, s), false, Colors.White);
            left += iconW;
        }
        left += x.Put(left, cy, label, Vx.Face.Semi, 18f);
        if (count.Length > 0)
            x.Put(left + Vx.F(8f), cy, count, Vx.Face.Medium, 17f, x.Dim);
    }

    private void SelectGameFilter(ServerGameFilter filter)
    {
        if (_gameFilter == filter) return;
        _gameFilter = filter;
        for (int i = 0; i < _gamePills.Count; i++)
            _gamePills[i].Selected = GameFilters[i] == _gameFilter;
        Refill();
    }

    private void UpdateGamePillCounts()
    {
        int all = 0, vortex = 0, xonotic = 0, rexuiz = 0;
        foreach (ServerEntry s in VxServers.Known())
        {
            all++;
            if (VxServers.MatchesGameFilter(s, ServerGameFilter.VortexArena)) vortex++;
            else if (VxServers.MatchesGameFilter(s, ServerGameFilter.Xonotic)) xonotic++;
            else if (VxServers.MatchesGameFilter(s, ServerGameFilter.Rexuiz)) rexuiz++;
        }
        int[] next = { all, vortex, xonotic, rexuiz };
        bool changed = false;
        for (int i = 0; i < next.Length; i++)
        {
            if (_gameCounts[i] != next[i]) { _gameCounts[i] = next[i]; changed = true; }
        }
        if (!changed) return;
        for (int i = 0; i < _gamePills.Count; i++)
        {
            string label = Localization.Tr(VxServers.GameFilterLabel(GameFilters[i]));
            string iconSlug = VxServers.GameFilterIconSlug(GameFilters[i]);
            _gamePills[i].CustomMinimumSize = new Vector2(MeasureGamePill(i, label, iconSlug), Vx.F(36f));
            _gamePills[i].QueueRedraw();
        }
    }

    public override Control BarTools()
    {
        _box = VxControl.Search(_search, "Server, map, player or address", 330f, null);
        _box.TextChanged += t => { _search = t.Trim(); Refill(); };
        _box.TextSubmitted += _ => { if (LooksLikeAddress) VxServers.Join(Host, _search); else _table.GrabFocus(); };
        return Vx.Row(12f, new VxSegment(new[] { "All servers", "People playing", "Favorites" }, _favorites ? 2 : _peopled ? 1 : 0, i => { (_peopled, _favorites) = (i == 1, i == 2); Refill(); }, pad: 14f) { SizeFlagsVertical = SizeFlags.ShrinkCenter }, _box);
    }

    public override void Enter()
    {
        VxServers.Refresh();
        if (SelectNext is not { } at) return;
        SelectNext = null;
        // The server asked for has to be in the list, whatever the filters were left on.
        _modes.Clear(); _mods.Clear(); _codes.Clear();
        _gameFilter = ServerGameFilter.All;
        for (int i = 0; i < _gamePills.Count; i++)
            _gamePills[i].Selected = GameFilters[i] == _gameFilter;
        (_favorites, _peopled, _search, _selected, _filterShape) = (false, false, "", at, "");
        Host.RefreshBar();
        if (_box is not null) _box.Text = "";
        Refill();
        int row = _lines.FindIndex(s => s is not null && (s.Address == at || s.AlternateAddress == at));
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
        if (!VxServers.MatchesGameFilter(s, _gameFilter)) return false;
        if (_favorites && !s.Favorite || _peopled && s.Humans < 1) return false;
        if (_modes.Count > 0 && !_modes.Contains(Mode(s))) return false;
        if (_codes.Count > 0 && !_codes.Contains(VxServers.CodeOf(s))) return false;
        if (_mods.Count > 0 && !_mods.Contains(VxServers.ModOf(s))) return false;
        bool keep = s.Favorite || s.IsLan;      // your own picks are never hidden for being empty, full or far
        if (!keep && s.Humans < 1 && MenuState.Cvars.GetFloat(EmptyCvar) == 0f) return false;
        if (!keep && s.FreeSlots < 1 && MenuState.Cvars.GetFloat(FullCvar) == 0f) return false;
        float most = MenuState.Cvars.GetFloat(PingCvar);
        if (!keep && most > 0f && s.Ping > most) return false;
        return _search.Length == 0 || Has(s.Name) || Has(s.Map) || Has(VxServers.MapTitle(s.Map)) || Has(VxServers.ModeName(s.Gametype)) || Has(s.PlayerNames) || Has(s.Address) || Has(s.AlternateAddress);
        bool Has(string text) => text.Length > 0 && MenuColorCodes.Strip(text).Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private static ServerSortColumn SortColumnOf(int key) => key switch
    {
        ByName => ServerSortColumn.Name,
        ByRules => ServerSortColumn.Rules,
        ByMap => ServerSortColumn.Map,
        ByPing => ServerSortColumn.Ping,
        _ => ServerSortColumn.Players,
    };

    private void Refill()
    {
        _servers = VxServers.Revision;
        UpdateGamePillCounts();
        BuildFilters();
        _list.Clear();
        foreach (ServerEntry s in VxServers.Known()) if (Fits(s)) _list.Add(s);

        ServerSortColumn sortCol = SortColumnOf(_sort);
        bool vortexFirst = !_customSort;
        _list.Sort((a, b) => VxServers.CompareServers(a, b, sortCol, _down, vortexFirst));

        _lines.Clear();
        _headings.Clear();
        void AddSection(string title, List<ServerEntry> rows, bool accent)
        {
            if (rows.Count == 0) return;
            _headings[_lines.Count] = (title, rows.Count, accent);
            _lines.Add(null);
            _lines.AddRange(rows);
        }

        if (vortexFirst && _gameFilter == ServerGameFilter.All)
        {
            List<ServerEntry> vortex = _list.Where(VxServers.IsVortex).ToList();
            List<ServerEntry> other = _list.Where(s => !VxServers.IsVortex(s)).ToList();
            if (vortex.Count > 0 && other.Count > 0)
            {
                AddSection("Vortex Arena", vortex, accent: true);
                AddSection("People playing", other.Where(Lively).ToList(), accent: true);
                AddSection("Waiting for players", other.Where(s => !Lively(s)).ToList(), accent: false);
            }
            else
            {
                AddSection("People playing", _list.Where(Lively).ToList(), accent: true);
                AddSection("Waiting for players", _list.Where(s => !Lively(s)).ToList(), accent: false);
            }
        }
        else
        {
            AddSection("People playing", _list.Where(Lively).ToList(), accent: true);
            AddSection("Waiting for players", _list.Where(s => !Lively(s)).ToList(), accent: false);
        }

        _table.Count = _lines.Count;
        int at = _lines.FindIndex(s => s is not null && (s.Address == _selected || s.AlternateAddress == _selected));
        if (at >= 0) _selected = _lines[at]!.Address;
        else if (_lines.Count > 1) { at = 1; _selected = _lines[1]!.Address; }
        _table.Selected = at;
        _table.Empty = _list.Count > 0 ? "" : LooksLikeAddress ? Localization.Tr("Press Enter to join this address") : VxServers.Totals().Servers == 0 ? VxServers.TotalsText()
            : _favorites ? Localization.Tr("No favorites yet. Click a star, or press F on a server.")
            : _peopled ? Localization.Tr("Nobody is on a server right now. An empty server fills up when somebody waits on it.") : Localization.Tr("No server fits these filters");
        Foot();
        ShowDetail();
    }

    /// <summary>Somebody is there: worth a picture and a row of its own size.</summary>
    private static bool Lively(ServerEntry s) => s.Queried && s.Humans > 0;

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
        if (_customSort && _sort == key) _down = !_down;
        else if (!_customSort && key == ByPlayers) (_customSort, _down) = (true, false);
        else (_customSort, _sort, _down) = (true, key, key == ByPlayers);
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
            if (!s.Queried || !VxServers.MatchesGameFilter(s, _gameFilter)) continue;
            modes[Mode(s)] = modes.GetValueOrDefault(Mode(s)) + 1;
            VxServers.Code c = VxServers.CodeOf(s);
            codes[c] = codes.GetValueOrDefault(c) + 1;
            if (VxServers.ModOf(s) is { Length: > 0 } m) mods[m] = mods.GetValueOrDefault(m) + 1;
            if (s.FreeSlots < 1) full++;
            if (s.Humans < 1) empty++;
        }
        foreach (string m in _modes) modes.TryAdd(m, 0);
        foreach (string m in _mods) mods.TryAdd(m, 0);
        List<string> modeRows = modes.Keys.Where(m => VxServers.ModeName(m).Length > 0 && Vx.ModeIcon(m) is not null && !GameTypes.IsHidden(m)).OrderByDescending(m => modes[m]).ThenBy(m => m).ToList();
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
        string now = s is null ? "-" : $"{s.Address}|{s.Name}|{s.Map}|{s.Gametype}|{s.Players}|{s.Bots}|{s.MaxPlayers}|{s.Ping / 5}|{s.Favorite}|{s.PlayerNames}|{s.Roster.Count}|{s.Region}|{s.PasswordProtected}|{s.Game}|{s.Queried}";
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
        Label name = Vx.Data(VxServers.Name(s), Vx.Face.Display, 27f, Vx.Frost, wrap: true);
        name.MaxLinesVisible = 2;
        col.AddChild(name);
        string mode = VxServers.ModeName(s.Gametype);
        string what = mode.Length > 0 && title.Length > 0 ? string.Format(Localization.Tr("{0} on {1}"), mode, title) : mode + title;
        if (what.Length > 0) col.AddChild(Line(what, Vx.Face.BodyBold, 19f, 34f, Vx.ChipText));
        col.AddChild(Vx.Gap(h: 14f));
        if (s.Queried)
        {
            // How full it is, in one look: a block for every place.
            col.AddChild(new Control { CustomMinimumSize = new Vector2(0f, Vx.F(84)), MouseFilter = MouseFilterEnum.Ignore }.With(c => c.Draw += () =>
            {
                float big = Vx.Text(c, 0f, Vx.F(24), s.Humans.ToString(), Vx.Face.Display, 40f, s.Humans > 0 ? Vx.Frost : Vx.Muted);
                string bots = s.Bots > 0 ? $", {s.Bots} {Localization.Tr(s.Bots == 1 ? "bot" : "bots")}" : "";
                Vx.Text(c, big + Vx.F(12), Vx.F(28), Localization.Tr(s.Humans == 1 ? "player" : "players") + bots, Vx.Face.Semi, 20f, Vx.ChipText);
                Vx.Text(c, 0f, Vx.F(28), s.FreeSlots < 1 ? Localization.Tr("Full") : $"{s.FreeSlots} {Localization.Tr("places free")}", Vx.Face.Semi, 20f, s.FreeSlots < 1 ? Vx.Amber : Vx.Muted, c.Size.X, 1);
                Places(c, new Rect2(0f, Vx.F(54), c.Size.X, Vx.F(14)), s, Vx.Frost, Mathf.Clamp(s.MaxPlayers, 1, 40));
            }));
            col.AddChild(Vx.Gap(h: 6f));
        }

        var facts = new List<(string, string)>();
        if (s.Queried)
        {
            facts.Add(("Ping", s.Ping < 0 ? Localization.Tr("No answer") : $"{s.Ping} ms"));
            if (s.Region.Length > 0) facts.Add(("Region", s.Region));
            if (s.PasswordProtected) facts.Add(("Password", Localization.Tr("Required")));
            if (s.HasPlayerStats) facts.Add(("Player stats", Localization.Tr("Recorded")));
            if (s.IsVortexArena && s.Version.Length > 0) facts.Add(("Version", s.Version));
            if (s.Map.Length > 0)
            {
                bool installed = MenuState.Vfs is { } v && (v.Exists($"maps/{s.Map}.bsp") || v.Exists($"maps/{s.Map}.vmap"));
                string mapState = installed ? "Installed" : (s.IsVortexArena ? "Not installed" : "Downloads on joining");
                facts.Add(("Map file", Localization.Tr(mapState)));
            }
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

        string rules = s.IsRexuiz ? "This server runs Rexuiz. The game joins it through legacy compatibility mode."
            : s.IsIncompatibleXonotic ? "This server runs Xonotic's own code. The game joins it through its Xonotic mode, which needs Xonotic's data files."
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
        if (s.Roster.Count > 0)
        {
            col.AddChild(Vx.Gap(h: 22f));
            col.AddChild(VxPanel.Heading("Playing now", s.Roster.Count.ToString(CultureInfo.InvariantCulture), out _, 19f));
            var grid = new GridContainer { Columns = 2, MouseFilter = MouseFilterEnum.Ignore };
            grid.AddThemeConstantOverride("h_separation", Vx.P(18));
            grid.AddThemeConstantOverride("v_separation", 0);
            foreach (ServerPlayer p in s.Roster.Take(32))
            {
                string cleanName = MenuColorCodes.Strip(p.Name).Trim();
                if (cleanName.Length == 0) cleanName = p.Name;
                bool isBot = p.Bot == true;
                string label = isBot ? $"{cleanName} ({Localization.Tr("bot")})" : cleanName;
                string scoreText = p.Score.HasValue ? p.Score.Value.ToString(CultureInfo.InvariantCulture) : "";
                Color nameColor = isBot ? Vx.Muted : Vx.Frost;
                Control cell = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34f)), MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill }
                    .With(l => l.Draw += () =>
                    {
                        float cy = l.Size.Y * 0.5f;
                        float scoreW = scoreText.Length > 0 ? Vx.Width(scoreText, Vx.Face.Semi, 18f) + Vx.F(10f) : 0f;
                        Vx.Text(l, 0f, cy, label, Vx.Face.Semi, 19f, nameColor, Math.Max(0f, l.Size.X - scoreW));
                        if (scoreText.Length > 0)
                            Vx.Text(l, 0f, cy, scoreText, Vx.Face.Semi, 18f, Vx.Muted, l.Size.X, 1);
                        l.DrawRect(new Rect2(0f, l.Size.Y - 1f, l.Size.X, 1f), Vx.Light(0.1f));
                    });
                grid.AddChild(cell);
            }
            col.AddChild(grid);
        }
        else
        {
            string[] names = MenuColorCodes.Strip(s.PlayerNames).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (names.Length > 0)
            {
                col.AddChild(Vx.Gap(h: 22f));
                col.AddChild(VxPanel.Heading("Playing now", names.Length.ToString(), out _, 19f));
                var grid = new GridContainer { Columns = 2, MouseFilter = MouseFilterEnum.Ignore };
                grid.AddThemeConstantOverride("h_separation", Vx.P(18));
                grid.AddThemeConstantOverride("v_separation", 0);
                foreach (string n in names.Take(32))
                {
                    Control cell = Line(n, Vx.Face.Semi, 20f, 34f, Vx.Frost);
                    cell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                    cell.Draw += () => cell.DrawRect(new Rect2(0f, cell.Size.Y - 1f, cell.Size.X, 1f), Vx.Light(0.1f));
                    grid.AddChild(cell);
                }
                col.AddChild(grid);
            }
        }
        _detail.AddChild(Vx.Scroll(col).At(pad, 150f, pad, 54f + 26f + 20f));

        string at = s.Address;
        var join = new VxButton("Join", VxButton.Kind.Primary, 1, () => VxServers.Join(Host, at)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        HBoxContainer buttons = Vx.Row(9f, join,
            Tall(new VxButton(s.Favorite ? "Unfavorite" : "Favorite", VxButton.Kind.Plain, 2, () => { if (VxServers.Browser.FindByAddress(at) is { } e) Favorite(e); })),
            Tall(new VxButton("Info", VxButton.Kind.Plain, 2, () => VxServerInfoOverlay.Open(Host, at, () => { _shownDetail = ""; Refill(); }))));
        _detail.AddChild(buttons.At(pad, null, pad, 26f, h: 54f));

        static VxButton Tall(VxButton b) { b.CustomMinimumSize = new Vector2(b.CustomMinimumSize.X, Vx.F(54)); return b; }
        Control Line(string text, Vx.Face face, float size, float h, Color c) => new Control { CustomMinimumSize = new Vector2(0f, Vx.F(h)), MouseFilter = MouseFilterEnum.Ignore }
            .With(l => l.Draw += () => Vx.Text(l, 0f, l.Size.Y * 0.5f, text, face, size, c, l.Size.X));
    }

    // ----------------------------------------------------------------------------------------------- painting

    private void PaintHeading(VxTable t, int row, Rect2 r)
    {
        if (!_headings.TryGetValue(row, out var h)) return;
        float cy = r.End.Y - Vx.F(22), x = r.Position.X + Vx.F(20);
        x += Vx.Text(t, x, cy, Localization.Tr(h.Title), Vx.Face.Display, 20f, h.Accent ? Vx.Frost : Vx.ChipText) + Vx.F(12);
        x += Vx.Text(t, x, cy, h.Count.ToString(), Vx.Face.Semi, 19f, Vx.Muted) + Vx.F(16);
        t.DrawRect(new Rect2(x, Mathf.Round(cy), Mathf.Max(0f, r.End.X - x), 1f), h.Accent ? Vx.A(Vx.Blue, 0.55f) : Vx.Light(0.12f));
    }

    /// <summary>One block for every place, or for every few on a large server: people, then bots, then free places.</summary>
    private static void Places(CanvasItem on, Rect2 r, ServerEntry s, Color ink, int blocks)
    {
        int most = Math.Max(1, s.MaxPlayers), people = s.Humans == 0 ? 0 : Mathf.Clamp(Mathf.RoundToInt((float)blocks * s.Humans / most), 1, blocks),
            bots = Mathf.Clamp(Mathf.RoundToInt((float)blocks * s.Players / most), people, blocks);
        float gap = Vx.L(2), w = (r.Size.X + gap) / blocks;
        Color live = s.FreeSlots < 1 ? Vx.Amber : Vx.Blue;
        for (int i = 0; i < blocks; i++)
        {
            float a = Mathf.Round(r.Position.X + i * w), b = Mathf.Round(r.Position.X + (i + 1) * w - gap);
            on.DrawRect(new Rect2(a, r.Position.Y, Mathf.Max(1f, b - a), r.Size.Y), i < people ? live : Vx.A(ink, i < bots ? 0.45f : 0.16f));
        }
    }

    /// <summary>Four bars, as a phone shows its signal: more of them is a shorter way there.</summary>
    private static void Signal(CanvasItem on, float x, float cy, int ping, Color ink)
    {
        int bars = ping < 0 ? 0 : ping < 50 ? 4 : ping < 100 ? 3 : ping < 180 ? 2 : 1;
        for (int i = 0; i < 4; i++)
        {
            float h = Vx.F(6 + i * 4), w = Vx.F(4);
            on.DrawRect(new Rect2(x + i * (w + Vx.L(2)), Mathf.Round(cy + Vx.F(9) - h), w, h), i < bars ? VxServers.PingColor(ping) : Vx.A(ink, 0.2f));
        }
    }

    private void PaintCell(VxTable t, int row, int col, Rect2 r)
    {
        if (row >= _lines.Count || _lines[row] is not { } s) return;
        bool big = Lively(s);
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Vx.F(10), w = r.Size.X - Vx.F(20), up = cy - Vx.F(14), down = cy + Vx.F(16);
        // The picked row is dark like the others, so its text only gets brighter: a small or silent server's name too.
        bool picked = row == t.Selected;
        Color ink = picked || s.Queried ? Vx.Frost : Vx.Muted, dim = picked ? Vx.ChipText : Vx.Muted, plain = big || picked ? ink : Vx.ChipText;
        switch (col)
        {
            case 0: Vx.Star(t, new Vector2(r.Position.X + Vx.F(31), cy), 19f, s.Favorite, s.Favorite ? Vx.Amber : Vx.A(dim, 0.7f)); break;
            case 1:
                Texture2D? icon = Vx.ModeIcon(s.Gametype);
                if (!big)
                {
                    if (icon is not null) t.DrawTextureRect(icon, new Rect2(Mathf.Round(r.End.X - Vx.F(44)), Mathf.Round(cy - Vx.F(14)), Vx.F(28), Vx.F(28)), false, Vx.A(ink, 0.75f));
                    break;
                }
                var pic = new Rect2(r.Position.X, r.Position.Y + Vx.F(6), r.Size.X - Vx.F(8), r.Size.Y - Vx.F(12));
                Texture2D? thumb = Vx.MapThumb(s.Map);
                if (thumb is null && icon is not null)
                {
                    // The map is not here: its mode says more than an empty frame.
                    t.DrawRect(pic, new Color("141a22"));
                    float side = Vx.F(48);
                    t.DrawTextureRect(icon, new Rect2((pic.GetCenter() - new Vector2(side, side) * 0.5f).Round(), new Vector2(side, side)), false, Vx.A(Vx.Frost, 0.85f));
                    break;
                }
                VxPaint.Cover(t, thumb, pic);
                if (icon is null) break;
                var tab = new Rect2(pic.Position.X, pic.End.Y - Vx.F(34), Vx.F(34), Vx.F(34));
                t.DrawRect(tab, Vx.A(Vx.Ink, 0.85f));
                t.DrawTextureRect(icon, tab.Grow(-Vx.F(5)), false, Vx.Frost);
                break;
            case 2:
            {
                // TODO: Revisit richer game differentiation (Vortex Arena vs Xonotic vs Rexuiz) in the server list later.
                float nameX = x, nameW = w;
                Texture2D? gameIcon = s.Queried
                    ? Vx.GameIcon(s.Game.Length > 0 ? s.Game : (s.IsVortexArena ? "vortex" : "xonotic"))
                    : null;
                if (gameIcon is not null)
                {
                    float iconSize = Vx.F(big ? 24f : 22f);
                    float iconCy = big ? up : cy;
                    t.DrawTextureRect(gameIcon, new Rect2(Mathf.Round(x), Mathf.Round(iconCy - iconSize * 0.5f), iconSize, iconSize), false, Colors.White);
                    float shift = iconSize + Vx.F(8f);
                    nameX += shift;
                    nameW = Math.Max(0f, nameW - shift);
                }
                Vx.Text(t, nameX, big ? up : cy, VxServers.Name(s), big ? Vx.Face.Bold : Vx.Face.Semi, big ? 23f : 20f, plain, nameW);
                if (big) Vx.Text(t, nameX, down, VxServers.ModeName(s.Gametype), Vx.Face.Semi, 19f, dim, nameW);
                break;
            }
            case 3:
                foreach ((string text, VxPaint.Tone tone) in VxServers.Chips(s))
                {
                    if (x + VxPaint.ChipWidth(text) > r.End.X) break;
                    x += VxPaint.Chip(t, x, cy, text, tone) + Vx.F(6);
                }
                break;
            case 4: Vx.Text(t, x, cy, VxServers.MapTitle(s.Map), Vx.Face.Semi, 20f, plain, w); break;
            case 5:
                if (!s.Queried) break;
                if (!big) { Vx.Text(t, x, cy, s.PlayersText, Vx.Face.Semi, 20f, dim, w); break; }
                float n = Vx.Text(t, x, up, s.Humans.ToString(), Vx.Face.Bold, 25f, ink);
                n += Vx.Text(t, x + n, up, $"/{s.MaxPlayers}", Vx.Face.Semi, 20f, dim);
                if (s.Bots > 0) Vx.Text(t, x + n + Vx.F(12), up, $"+{s.Bots} {Localization.Tr(s.Bots == 1 ? "bot" : "bots")}", Vx.Face.Medium, 18f, dim, w - n - Vx.F(12));
                Places(t, new Rect2(x, Mathf.Round(down - Vx.F(6)), w, Vx.F(12)), s, ink, 16);
                break;
            case 6:
                Vx.Text(t, x, cy, s.PingText, Vx.Face.Semi, big ? 22f : 20f, VxServers.PingColor(s.Ping), w - Vx.F(34), 1);
                Signal(t, r.End.X - Vx.F(36), cy, s.Ping, ink);
                break;
        }
    }

    // -------------------------------------------------------------------------------------------------- keys

    protected override bool Shortcut(Key key)
    {
        switch (key)
        {
            case Key.F when _table.Selected >= 0 && _table.Selected < _lines.Count && _lines[_table.Selected] is { } on: Favorite(on); return true;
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
