using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Scoring;
using VortexArena.Engine.Simulation;
using VortexArena.Common.Services;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;
using Face = VortexArena.Game.Menu.Vortex.Vx.Face;

namespace VortexArena.Game.Hud;

/// <summary>
/// The Vortex look of the scoreboard (<c>hud_panel_scoreboard_style vortex</c>). It shows the rows, columns, teams
/// and statistics the classic look in ScoreboardPanel.cs shows, on one compact sheet that leaves the fight visible
/// around it. Everything on the sheet is measured once, when something on it changes (<see cref="EnsureSheet"/>);
/// drawing only places it.
/// </summary>
public partial class ScoreboardPanel
{
    private const string Prefix = "hud_panel_scoreboard_";

    private static void RegisterVortexDefaults(CvarService c)
    {
        c.Register(Prefix + "style", "vortex", CvarFlags.Save, "how the scoreboard looks: \"vortex\", or \"classic\" for Xonotic's");
        c.Register(Prefix + "textsize", "100", CvarFlags.Save, "size of the text on the Vortex scoreboard, in percent (70 to 140)");
        c.Register(Prefix + "maxwidth", "0.6", CvarFlags.Save, "widest the Vortex scoreboard gets, as a share of the screen (0.4 to 0.95); columns that do not fit move to a line under your own row");
        c.Register(Prefix + "align", "0", CvarFlags.Save, "where the Vortex scoreboard stands: 0 = in the middle for teams and at the left otherwise, so the crosshair stays free, 1 = left, 2 = middle, 3 = right");
        c.Register(Prefix + "opacity", "0.88", CvarFlags.Save, "how solid the Vortex scoreboard's background is, from 0.3 to 1");
        c.Register(Prefix + "country", "1", CvarFlags.Save, "the country of players who chose to show one (cl_country): 0 = do not show it, 1 = flag before the name, 2 = flag after the name, 3 = flag and letters before the name, 4 = letters only");
        c.Register(Prefix + "details", "1", CvarFlags.Save, "show accuracy and picked-up items on the Vortex scoreboard when there is room for them (S switches this while the scoreboard has the keyboard)");
    }

    private bool VortexStyle => !string.Equals(CvarStr("style"), "classic", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the rest of the HUD may stay up around the board. After the match only the result matters.</summary>
    public bool LeavesRoom => VortexStyle && !MatchIntermission;

    // ------------------------------------------------------------------------------------------- what is fed

    private int _dataVersion;

    private void DataChanged()
    {
        _dataVersion++;
        QueueRedraw();
    }

    private int _clockSeconds = -1;
    private bool _clockRemaining;
    private string _clockText = "", _clockNote = "";

    /// <summary>The match clock: whole seconds left (<paramref name="remaining"/>) or played, and what is special
    /// about this stretch ("Warmup", "Overtime"). The host calls it every frame while the board is up.</summary>
    public void SetClock(int seconds, bool remaining, string note)
    {
        if (seconds == _clockSeconds && remaining == _clockRemaining && note == _clockNote) return;
        _clockSeconds = seconds;
        _clockRemaining = remaining;
        _clockNote = note;
        _clockText = $"{seconds / 60}:{seconds % 60:00}";
        if (VortexStyle) QueueRedraw();
    }

    private int _respawnShown;

    // The countdown shows tenths at most, so it is drawn when that figure changes and not every frame.
    private void RedrawForRespawn()
    {
        int step = RespawnStat == 0f ? 0
            : HashCode.Combine(RespawnStat, Mathf.CeilToInt((Mathf.Abs(RespawnStat) - RespawnServerTime) * Mathf.Pow(10f, RespawnDecimals())) is var n && n > 0 ? n : 0);
        if (step == _respawnShown) return;
        _respawnShown = step;
        QueueRedraw();
    }

    // -------------------------------------------------------------------------------------------- the sheet

    private readonly record struct Part(string Text, Color OnDark, Color OnLight, float X);

    private sealed class RowView
    {
        public ScoreRow Row;
        public Part[] Name = Array.Empty<Part>();
        public string Rank = "";
        public string[] Text = Array.Empty<string>();
        public Color[] OnDark = Array.Empty<Color>(), OnLight = Array.Empty<Color>();
        public float[] Width = Array.Empty<float>();
    }

    private sealed class Table
    {
        public int Team, First, Shown, Offset;
        public readonly List<RowView> Rows = new();
        public Vector2 At;
        public float Height;
        public int BestScore;
        public string Name = "", Score = "", Players = "";
    }

    private readonly record struct Col(int Index, float Right, string Title, bool Main);
    private readonly record struct Block(float Height, Action<float, float> Draw);
    private readonly record struct Cell(object What, string Text, Color Color, float X, int Line);
    private enum Hit { Row, Team, Watch, Tell, Kick, Columns, PerRound, Details, Join, Close }

    private readonly record struct SheetKey(Vector2 View, int Data, int Config, int Layout, string Spec, int Ui, int Player, int Team, int Panel,
        int RankStart, bool Over, bool Warmup, bool Dead, string Map, string Next, int Limit, int Lead, int Minutes, int Monsters, int Killed, int Secrets, int Found, string Language);

    private SheetKey _sheetKey;
    private Rect2 _sheet;
    private float _u = 1f;              // pixels per design unit (a 1080-high screen at 100 %)
    private float _rowPx, _tableW, _headPx, _titlePx, _stripPx, _leadPx;
    private int _across, _stripLines;
    private readonly List<Table> _tables = new();
    private readonly List<Col> _cols = new();
    private readonly List<int> _left = new();       // columns that did not fit, shown under one row
    private readonly List<(string Title, string Text, float X, int Line)> _strip = new();
    private RowView? _stripRow;
    private float _nameRoom, _standingExtra;
    private float _countryLeft, _countryRight;      // room kept free for countries, at either end of the names
    private readonly List<Block> _blocks = new();
    private readonly List<(Rect2 Area, Hit Kind, int Id)> _hits = new();
    private Vector2 _pointer = new(-1f, -1f);    // screen position; the hit list changes under it as scores move
    private bool Hot(Rect2 area) => WantsCursor && area.HasPoint(_pointer - Position);
    private string _title = "", _subtitle = "", _standing = "", _standingNote = "";
    private bool _won;
    private Texture2D? _banner;

    private float Px(float units) => Mathf.Round(units * _u);
    private float Hair => Mathf.Max(1f, Mathf.Round(_u));

    // The kit sizes text in the menu's units; the scoreboard has a scale of its own.
    private float Wide(string text, Face face, float units) => Vx.Width(text, face, units * _u / Vx.S);
    private float Put(float x, float cy, string text, Face face, float units, Color color, float room = -1f, int align = -1) =>
        Vx.Text(this, x, cy, text, face, units * _u / Vx.S, color, room, align);
    private void PutRight(float right, float cy, string text, Face face, float units, Color color) =>
        Put(right - Wide(text, face, units), cy, text, face, units, color);

    private Rect2 VortexGeometry(Vector2 view)
    {
        EnsureSheet(view);
        return _sheet;
    }

    private void EnsureSheet(Vector2 view)
    {
        EnsureColumns();
        var key = new SheetKey(view, _dataVersion, ConfigVersion, GameScores.LayoutGeneration, _columnSpec, UiDisabling ? 0 : UiMode, SelectedPlayerNetId,
            SelectedTeam, SelectedPanel, RankingsStartColumn, MatchIntermission, MatchWarmup, RespawnStat != 0f, MapName, NextMap, FragLimit, LeadLimit,
            TimeLimitMinutes, MonstersTotal, MonstersKilled, SecretsTotal, SecretsFound, Localization.CurrentLanguage);
        if (key == _sheetKey) return;
        using var _ = Prof.Sample("scoreboard");
        _sheetKey = key;
        BuildSheet(view);
    }

    private void BuildSheet(Vector2 view)
    {
        float size = Mathf.Clamp(CvarF("textsize", 100f), 70f, 140f) / 100f;
        // Below about 780 lines the text would drop under 11 pixels: it stops shrinking there and columns make room.
        _u = Mathf.Max(view.Y / 1080f, 0.72f) * size;

        _banner = Vx.MapPicture(MapName);
        BuildTables(view);
        BuildHeader();

        bool picking = _sheetKey.Ui == 2, browsing = _sheetKey.Ui == 1;
        float share = Mathf.Clamp(CvarF("maxheight", 0.6f), 0.3f, 1f);
        if (_sheetKey.Ui != 0 || MatchIntermission) share = Mathf.Max(share, 0.8f);
        float top = Mathf.Max(GlobalF("con_notify", 0f) * GlobalF("con_notifysize", 8f), Mathf.Round(view.Y * 0.045f));
        float cap = Mathf.Min(view.Y * share, view.Y - top - Px(16));

        _headPx = TeamPlay ? Px(58) : 0f;
        _titlePx = Px(30);
        _stripPx = _stripLines * Px(28) + (_stripLines > 0 ? Px(8) : 0f);
        // In a split free-for-all the standing line has room for the local overflow stats.
        // Keep them under the row when browsing other players or when the text needs more room.
        _standingExtra = 0f;
        if (!browsing && !picking && _standing.Length > 0 && _across > 1 && _stripLines == 1 && _stripRow?.Row.IsLocal == true)
        {
            var last = _strip[^1];
            float used = last.X + Wide(last.Title, Face.Medium, 19) + Px(7) + Wide(last.Text, Face.Bold, 20);
            float room = 2f * _tableW + Px(Gap) - used - Px(14);
            if (room >= Wide(_standing, Face.Bold, 22) + Wide(_standingNote, Face.Medium, 21) + Px(38))
            {
                _standingExtra = room;
                _stripPx = 0f;
            }
        }
        float fixedPx = Px(HeaderUnits) + (_standing.Length > 0 ? Px(42) : 0f) + Px(8);
        int bands = Math.Max(1, (_tables.Count + _across - 1) / _across);
        fixedPx += bands * (_headPx + _titlePx) + (bands - 1) * Px(10) + _stripPx + _leadPx;

        Span<int> counts = stackalloc int[_tables.Count];
        for (int i = 0; i < counts.Length; i++) counts[i] = Math.Max(1, _tables[i].Rows.Count);

        // The statistics are the first to go: a row of figures nobody needs in a fight is not worth unreadable names.
        bool details = !picking && CvarF("details", 1f) != 0f;
        float row = 0f;
        int most = 0;
        for (int attempt = details ? 0 : 1; attempt < 2; attempt++)
        {
            BuildBlocks(attempt == 0, browsing, picking);
            float blocks = 0f;
            foreach (Block b in _blocks) blocks += b.Height;
            (row, most) = ScoreboardFit.Rows(counts, _across, cap - fixedPx - blocks, Px(attempt == 0 ? 25 : 22), Px(36));
            fixedPx += attempt == 1 || most == int.MaxValue ? blocks : 0f;
            if (most == int.MaxValue) break;
        }
        int align = (int)CvarF("align", 0f);
        if (align is < 1 or > 3) align = TeamPlay || MatchIntermission || _across > 1 ? 2 : 1;
        if (align == 2 && !picking && !browsing && !MatchIntermission)
        {
            float room = view.Y * 0.47f - top - fixedPx;
            row = ScoreboardFit.AboveAim(row, Px(22), room, ScoreboardFit.Stacked(counts, _across, most));
        }
        _rowPx = row;

        float y = Px(HeaderUnits) + (_standing.Length > 0 ? Px(42) : 0f);
        for (int i = 0; i < _tables.Count; i += _across)
        {
            float tallest = 0f;
            for (int k = i; k < Math.Min(i + _across, _tables.Count); k++)
            {
                Table t = _tables[k];
                int focus = t.Rows.FindIndex(r => _sheetKey.Ui == 1 && r.Row.NetId == SelectedPlayerNetId);
                if (focus < 0) focus = t.Rows.FindIndex(r => r.Row.IsLocal);
                (t.First, t.Shown) = ScoreboardFit.Window(t.Rows.Count, Math.Min(most, Math.Max(1, t.Rows.Count)), focus);
                t.At = new Vector2(Px(Side) + (k - i) * (_tableW + Px(Gap)), y);
                int lines = Math.Max(1, t.Shown < t.Rows.Count ? t.Shown + 1 : t.Shown);
                t.Height = _headPx + _titlePx + lines * _rowPx + (HasLeader(t) ? _leadPx : 0f) + (_stripRow is not null && t.Rows.Contains(_stripRow) ? _stripPx : 0f);
                tallest = Mathf.Max(tallest, t.Height);
            }
            y += tallest + Px(10);
        }
        y -= Px(2);
        foreach (Block b in _blocks) y += b.Height;

        float width = _across * _tableW + (_across - 1) * Px(Gap) + 2f * Px(Side);
        float x = align switch { 1 => Px(40), 3 => view.X - width - Px(40), _ => (view.X - width) * 0.5f };
        if (MatchIntermission) top = Mathf.Max(top, (view.Y - y) * 0.35f);
        _sheet = new Rect2(Mathf.Round(Mathf.Max(0f, x)), Mathf.Round(top), width, y);
    }

    private const float HeaderUnits = 92f, Side = 22f, Gap = 26f;

    // ---------------------------------------------------------------------------------------- players, columns

    /// <summary>The teams in the order their tables stand. Two teams keep their sides for the whole match.</summary>
    private List<int> VortexTeams()
    {
        List<int> teams = SortedTeams();
        if (teams.Count == 2) teams.Sort((a, b) => Array.IndexOf(Teams.All, a).CompareTo(Array.IndexOf(Teams.All, b)));
        return teams;
    }

    private void BuildTables(Vector2 view)
    {
        _tables.Clear();
        _cols.Clear();
        _left.Clear();
        _strip.Clear();

        float widest = view.X * Mathf.Clamp(CvarF("maxwidth", 0.6f), 0.4f, 0.95f);
        int half = 0;
        if (TeamPlay)
        {
            foreach (int team in VortexTeams()) _tables.Add(new Table { Team = team });
            foreach (ScoreRow r in _rows) if (r.Team == Teams.None) { _tables.Add(new Table()); break; }
        }
        else
        {
            _tables.Add(new Table());
            // A long free-for-all list is folded into two columns before its rows get small.
            if (_rows.Count > 16 && widest >= 2f * Px(420) + Px(Gap + 2 * Side))
            {
                half = (_rows.Count + 1) / 2;
                _tables.Add(new Table { Offset = half });
            }
        }
        if (_tables.Count == 0) _tables.Add(new Table());

        int n = _columns.Count;
        float[] width = new float[n];
        bool[] shown = new bool[n];
        int[] priority = new int[n];
        float nameWide = 0f;
        for (int i = 0; i < _rows.Count; i++)
        {
            RowView v = View(_rows[i], out float name);
            nameWide = Mathf.Max(nameWide, name);
            Table t = _tables[half > 0 && i >= half ? 1 : 0];
            if (TeamPlay)
                foreach (Table any in _tables) if (any.Team == v.Row.Team) { t = any; break; }
            t.Rows.Add(v);
            if (GameScores.Primary is { } metric && (metric.Flags & (ScoreFlags.Time | ScoreFlags.Rank | ScoreFlags.LowerIsBetter)) == 0 && v.Row.Columns is not null)
                t.BestScore = Math.Max(t.BestScore, v.Row.Col(metric));
            v.Rank = (t.Rows.Count + t.Offset).ToString();
            for (int c = 0; c < n; c++)
            {
                width[c] = Mathf.Max(width[c], v.Width[c]);
                shown[c] |= v.Text[c].Length > 0;
            }
        }

        for (int c = 0; c < n; c++)
        {
            Column col = _columns[c];
            bool main = ReferenceEquals(col.Field, GameScores.Primary) && col.Field is not null;
            priority[c] = Priority(col, c);
            // A column in which nobody has anything to show takes no room (packet loss, flags dropped).
            if (col.Kind is ColumnKind.Name or ColumnKind.Separator || !shown[c] && !main) width[c] = -1f;
            else width[c] = Mathf.Max(Mathf.Max(width[c], Wide("00", Face.Semi, 24)), Wide(TitleOf(col), Face.Medium, 18)) + Px(18);
        }

        float usable = widest - 2f * Px(Side);
        _across = ScoreboardFit.Across(_tables.Count, usable, Px(400));
        if (_across == 1 && !(TeamPlay && _tables.Count > 1)) usable = Mathf.Min(usable, Px(900));
        float most = (usable - (_across - 1) * Px(Gap)) / _across;
        float gutter = Px(34), all = 0f;
        foreach (float w in width) all += Mathf.Max(0f, w);
        float country = CountryRoom(Px(17), Px(8), t => Wide(t, Face.Semi, 18));
        (_countryLeft, _countryRight) = CountryMode == CountryLook.After ? (0f, country) : (country, 0f);
        float nameRoom = Mathf.Clamp(nameWide + Px(20), Px(190), Px(300)) + country;
        _tableW = Mathf.Round(Mathf.Clamp(gutter + nameRoom + all, Mathf.Min(most, Px(TeamPlay ? 470 : 620)), most));

        Span<bool> keep = stackalloc bool[n];
        float used = ScoreboardFit.KeepColumns(width, priority, _tableW - gutter - Mathf.Min(nameRoom, Px(190) + country), keep);
        _nameRoom = _tableW - gutter - used - Px(8);
        float right = _tableW - Px(10);
        for (int pass = 0; pass < 2; pass++)      // the main score closes the row whatever the column list says
            for (int c = n - 1; c >= 0; c--)
            {
                bool main = _columns[c].Field is not null && ReferenceEquals(_columns[c].Field, GameScores.Primary);
                if (!keep[c] || main != (pass == 0)) continue;
                _cols.Add(new Col(c, right, TitleOf(_columns[c]), main));
                right -= width[c];
            }
        for (int c = 0; c < n; c++) if (width[c] >= 0f && !keep[c]) _left.Add(c);

        BuildStrip();
        // Two halves of one free-for-all share a single scale.
        if (!TeamPlay && _tables.Count == 2)
            _tables[1].BestScore = _tables[0].BestScore = Math.Max(_tables[0].BestScore, _tables[1].BestScore);
        _leadPx = 0f;
        foreach (Table t in _tables) if (HasLeader(t)) _leadPx = Px(12);
    }

    /// <summary>Free for all: the first row stands out once somebody has scored.</summary>
    private bool HasLeader(Table t) => !TeamPlay && t.Offset == 0 && t.Rows.Count > 1 && t.First == 0
        && GameScores.Primary is { } p && t.Rows[0].Row.Columns is not null && t.Rows[0].Row.Col(p) != 0;

    private RowView View(in ScoreRow r, out float nameWidth)
    {
        int n = _columns.Count;
        var v = new RowView { Row = r, Text = new string[n], OnDark = new Color[n], OnLight = new Color[n], Width = new float[n] };
        nameWidth = 0f;
        for (int c = 0; c < n; c++)
        {
            Column col = _columns[c];
            FieldText f = GetField(r, col);
            if (col.Kind == ColumnKind.Name)
            {
                v.Name = Parts(f.Text, Face.Semi, 24, out nameWidth);
                v.Text[c] = "";
                continue;
            }
            bool main = ReferenceEquals(col.Field, GameScores.Primary) && col.Field is not null;
            string text = col.Kind == ColumnKind.Ping && r.Ping <= 0
                ? r.IsLocal ? "–" : r.Ping < 0 ? Localization.Tr("bot") : f.Text
                : f.Text.Replace(" k", "k");
            (v.OnDark[c], v.OnLight[c]) = col.Kind == ColumnKind.Ping ? PingTone(r.Ping) : Tone(f.Color, main || text != "0");
            v.Text[c] = text;
            v.Width[c] = Wide(text, main ? Face.Bold : Face.Semi, main ? 29 : 24);
        }
        return v;
    }

    private Part[] Parts(string text, Face face, float units, out float width)
    {
        List<HudText.Run> runs = HudText.Parse(text, Vx.Frost);
        var parts = new Part[runs.Count];
        width = 0f;
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = new Part(runs[i].Text, Lift(runs[i].Color), Sink(runs[i].Color), width);
            width += Wide(runs[i].Text, face, units);
        }
        return parts;
    }

    // Player colours were chosen for a black console: dark ones are lifted for the sheet, light ones sunk for the
    // white row that is your own.
    private static Color Lift(Color c)
    {
        float l = c.Luminance;
        return l >= 0.42f ? new Color(c.R, c.G, c.B) : new Color(c.R, c.G, c.B).Lerp(Colors.White, (0.42f - l) / (1f - l));
    }

    private static Color Sink(Color c)
    {
        if (c.S < 0.15f) return Vx.Ink;
        float l = c.Luminance;
        return l <= 0.3f ? new Color(c.R, c.G, c.B) : new Color(c.R * 0.3f / l, c.G * 0.3f / l, c.B * 0.3f / l);
    }

    private static readonly Color DarkRed = new("b3261e"), DarkGreen = new("12733f"), DarkAmber = new("8a5200");

    private (Color, Color) PingTone(int ping) =>
        ping <= 0 || ping < CvarF("ping_medium", 80f) ? (Vx.Muted, Vx.MutedInk)
        : ping < CvarF("ping_high", 200f) ? (Vx.Amber, DarkAmber) : (Vx.Red, DarkRed);

    // The classic colours, in the kit's shades. A zero steps back so the figures that say something stand out.
    private static (Color, Color) Tone(Color c, bool strong) =>
        c.R > 0.9f && c.G < 0.6f ? (Vx.Red, DarkRed)
        : c.G > 0.9f && c.R < 0.1f && c.B < 0.1f ? (Vx.Green, DarkGreen)
        : strong ? (Vx.Frost, Vx.Ink) : (Vx.A(Vx.Muted, 0.75f), Vx.MutedInk);

    private static int Priority(in Column c, int index)
    {
        if (c.Field is { } f)
        {
            if (ReferenceEquals(f, GameScores.Primary)) return 0;
            if (ReferenceEquals(f, GameScores.Secondary)) return 1;
            return f.Name switch
            {
                "KILLS" => 3, "DEATHS" => 4, "DMG" => 60, "DMGTAKEN" => 61, "TEAMKILLS" => 62, "SUICIDES" => 63, "SKILL" => 64, "FPS" => 65,
                _ => 10 + index,
            };
        }
        return c.Kind switch { ColumnKind.Ping => 2, ColumnKind.Frags => 3, ColumnKind.Pl => 5, _ => 55 };
    }

    private static string TitleOf(in Column c) => Localization.Tr((c.Field?.Label ?? c.Title) switch
    {
        "Pl" => "Loss %",
        "dmg" => "Damage",
        "dmgtaken" => "Taken",
        "teamkills" => "Team kills",
        "fckills" => "Carrier kills",
        "kckills" => "Carrier kills",
        "bckills" => "Carrier kills",
        "bctime" => "Ball time",
        "captime" => "Best cap",
        "fps" => "FPS",
        { Length: > 0 } s => char.ToUpperInvariant(s[0]) + s[1..],
        _ => "",
    });

    // The columns without room, for one player: the one picked with the keyboard or mouse, otherwise yourself.
    private void BuildStrip()
    {
        _stripRow = null;
        _stripLines = 0;
        if (_left.Count == 0 || _sheetKey.Ui == 2) return;
        foreach (Table t in _tables)
            foreach (RowView v in t.Rows)
                if (v.Row.IsLocal && _stripRow is null || _sheetKey.Ui == 1 && v.Row.NetId == SelectedPlayerNetId && SelectedPlayerNetId >= 0) _stripRow = v;
        if (_stripRow is null) return;
        float x = Px(34), room = _tableW - Px(10);
        int line = 0;
        foreach (int c in _left)
        {
            string title = TitleOf(_columns[c]), text = _stripRow.Text[c].Length > 0 ? _stripRow.Text[c] : "0";
            float w = Wide(title, Face.Medium, 19) + Px(7) + Wide(text, Face.Bold, 20);
            if (x + w > room && x > Px(34)) { x = Px(34); line++; }
            _strip.Add((title, text, x, line));
            x += w + Px(22);
        }
        _stripLines = line + 1;
    }

    // ------------------------------------------------------------------------------------------------- header

    /// <summary>Who won, once the match is over and this look has been drawn; otherwise empty.</summary>
    public string ResultText { get; private set; } = "";

    private void BuildHeader()
    {
        _won = false;
        ResultText = "";
        _standing = _standingNote = "";
        string mode = GametypeName.Length > 0 ? GametypeName : Title;
        _title = _sheetKey.Ui == 2 ? Localization.Tr("Choose a team") : Localization.Tr(mode);

        var sub = new List<string>();
        if (MatchIntermission || _sheetKey.Ui == 2) sub.Add(Localization.Tr(mode));
        if (MapName.Length > 0) sub.Add(MapInfoCache.Catalog is { } maps && maps.IsLoaded(MapName) && maps.Get(MapName).Title is { Length: > 0 } t ? t : MapName);
        if (!HideLimits && FragLimit > 0) sub.Add(string.Format(Localization.Tr("First to {0}"), HudText.Strip(FraglimitDraw(FragLimit, false))));
        if (!HideLimits && LeadLimit > 0 && (LeadLimit < FragLimit || FragLimit <= 0))
            sub.Add(string.Format(Localization.Tr(LeadAndFragLimit && FragLimit > 0 ? "and a lead of {0}" : "or a lead of {0}"), HudText.Strip(FraglimitDraw(LeadLimit, true)).TrimStart('+')));
        if (TimeLimitMinutes > 0) sub.Add(string.Format(Localization.Tr("{0} minutes"), TimeLimitMinutes));
        if (!Campaign && _rows.Count > 0)
            sub.Add(MaxPlayerCount > 0 ? string.Format(Localization.Tr("{0} of {1} players"), _rows.Count, MaxPlayerCount) : string.Format(Localization.Tr("{0} players"), _rows.Count));
        if (NextMap.Length > 0) sub.Add(string.Format(Localization.Tr("Next: {0}"), NextMap));
        _subtitle = string.Join("   ·   ", sub);

        ScoreField? key = GameScores.Primary;
        if (TeamPlay)
        {
            foreach (Table t in _tables)
            {
                t.Name = t.Team == Teams.None ? Localization.Tr("No team") : Localization.Tr(Teams.Name(t.Team));
                t.Score = t.Team == Teams.None ? "" : GameScores.ScoreString(GameScores.TeamFlagsPrimary, _teamScores.TryGetValue(t.Team, out int s) ? s : 0);
                if (t.Score.Length == 0 && t.Team != Teams.None) t.Score = "0";
                t.Players = string.Format(Localization.Tr(t.Rows.Count == 1 ? "{0} player" : "{0} players"), t.Rows.Count);
            }
            List<int> order = SortedTeams();
            if (order.Count == 0) return;
            int ahead = order.Count < 2 ? 0 : _teamScores.GetValueOrDefault(order[0]) - _teamScores.GetValueOrDefault(order[1]);
            if (ahead > 0 && (GameScores.TeamFlagsPrimary & (ScoreFlags.Time | ScoreFlags.LowerIsBetter)) == 0)
                foreach (Table t in _tables)
                    if (t.Team == order[0]) t.Players += "   ·   " + string.Format(Localization.Tr(MatchIntermission ? "won by {0}" : "leads by {0}"), ahead);
            if (!MatchIntermission) return;
            _won = order.Count < 2 || _teamScores.GetValueOrDefault(order[0]) != _teamScores.GetValueOrDefault(order[1]);
            _title = ResultText = _won ? string.Format(Localization.Tr("{0} team wins"), Localization.Tr(Teams.Name(order[0]))) : Localization.Tr("Draw");
            return;
        }

        int me = _rows.FindIndex(r => r.IsLocal);
        if (_rows.Count < 2 || key is null || _rows[0].Columns is null) return;
        bool counts = (key.Flags & (ScoreFlags.Time | ScoreFlags.Rank | ScoreFlags.LowerIsBetter)) == 0;
        int best = _rows[0].Col(key), second = _rows[1].Col(key);
        if (MatchIntermission)
        {
            _won = !counts || best != second;
            _title = ResultText = !_won ? Localization.Tr("Draw") : me == 0 ? Localization.Tr("You win") : string.Format(Localization.Tr("{0} wins"), HudText.Strip(_rows[0].Name));
        }
        if (me < 0 || best == 0) return;
        _standing = string.Format(Localization.Tr("You are {0} of {1}"), Ordinal(me + 1), _rows.Count);
        if (!counts) return;
        _standingNote = me > 0
            ? best == _rows[me].Col(key) ? Localization.Tr("level with the leader") : string.Format(Localization.Tr("{0} behind {1}"), best - _rows[me].Col(key), HudText.Strip(_rows[0].Name))
            : best == second ? string.Format(Localization.Tr("level with {0}"), HudText.Strip(_rows[1].Name)) : string.Format(Localization.Tr("{0} ahead of {1}"), best - second, HudText.Strip(_rows[1].Name));
    }

    // ----------------------------------------------------------------------------------- under the tables

    private void BuildBlocks(bool details, bool browsing, bool picking)
    {
        _blocks.Clear();
        float room = _across * _tableW + (_across - 1) * Px(Gap);
        if (picking) { AddHints(room, true); return; }

        if (details)
        {
            var weapons = new List<Cell>();
            var items = new List<Cell>();
            string average = "";
            if (GameScores.Gametype is not ("rc" or "cts" or "nb") && !MatchWarmup && CvarF("accuracy", 1f) != 0f)
            {
                FindAccuracy(out bool have, out int avg);
                bool plain = CvarF("accuracy_nocolors", 0f) != 0f;
                if (have)
                {
                    average = $"{avg}%";
                    foreach ((Weapon wep, int pct) in _accCells) if (pct >= 0) weapons.Add(new Cell(wep, $"{pct}%", plain ? Vx.Frost : Lift(GetAccuracyColor(pct)), 0f, 0));
                    foreach ((Weapon wep, int pct) in _accCells) if (pct < 0) weapons.Add(new Cell(wep, "", Vx.Frost, 0f, 0));
                }
            }
            if (GameScores.Gametype is not ("rc" or "cts" or "nb" or "inv") && !MatchWarmup && CvarF("itemstats", 1f) != 0f)
            {
                FindItems();
                foreach ((string icon, int count) in _itemCells) items.Add(new Cell(icon, count.ToString(), Vx.Frost, 0f, 0));
            }
            // Side by side under two tables, one above the other under one.
            bool beside = _across == 2 && weapons.Count > 0 && items.Count > 0;
            float half = beside ? _tableW : room;
            int a = Flow(weapons, half, Localization.Tr("Accuracy"), average), b = Flow(items, half, Localization.Tr("Picked up"), "");
            if (beside)
            {
                int lines = Math.Max(a, b);
                _blocks.Add(new Block(lines * Px(38) + Px(12), (x, y) =>
                {
                    DrawCells(weapons, x, y, half, Localization.Tr("Accuracy"), average);
                    DrawCells(items, x + half + Px(Gap), y, half, Localization.Tr("Picked up"), "");
                }));
            }
            else
            {
                if (a > 0) _blocks.Add(new Block(a * Px(38) + Px(12), (x, y) => DrawCells(weapons, x, y, half, Localization.Tr("Accuracy"), average)));
                if (b > 0) _blocks.Add(new Block(b * Px(38) + Px(12), (x, y) => DrawCells(items, x, y, half, Localization.Tr("Picked up"), "")));
            }
        }

        int spectators = (int)Mathf.Clamp(CvarF("spectators_position", 1f), 0f, 3f);
        if (spectators <= 1) AddSpectators(room);
        AddSpeedAward(room);
        AddRankings(room);
        if (spectators == 2) AddSpectators(room);
        AddMapStats();
        if (spectators == 3) AddSpectators(room);
        if (RespawnStat != 0f && !MatchIntermission) _blocks.Add(new Block(Px(48), DrawRespawnBand));
        if (browsing) AddHints(room, false);
        _blocks.Add(new Block(Px(12), static (_, _) => { }));
    }

    private float LabelRoom(string label, string more) => Mathf.Max(Px(112), Wide(label, Face.Medium, 19) + Px(8) + (more.Length > 0 ? Wide(more, Face.Bold, 20) + Px(16) : Px(8)));

    // Places pictures with a figure behind them from left to right. Returns how many lines they take.
    private int Flow(List<Cell> cells, float room, string label, string more)
    {
        if (cells.Count == 0) return 0;
        float left = LabelRoom(label, more), x = left;
        int line = 0, kept = 0;
        for (int i = 0; i < cells.Count; i++)
        {
            float w = Px(30) + (cells[i].Text.Length > 0 ? Px(5) + Wide(cells[i].Text, Face.Semi, 21) + Px(16) : Px(8));
            if (x + w - Px(12) > room && x > left)
            {
                if (cells[i].Text.Length == 0) break;   // weapons never fired only fill up the line
                x = left;
                line++;
            }
            cells[i] = cells[i] with { X = x, Line = line };
            kept = i + 1;
            x += w;
        }
        cells.RemoveRange(kept, cells.Count - kept);
        return line + 1;
    }

    private void DrawCells(List<Cell> cells, float x, float y, float room, string label, string more)
    {
        if (cells.Count == 0) return;
        DrawRect(new Rect2(x, y + Px(5), room, Hair), Vx.Line);
        float cy = y + Px(12) + Px(19);
        float w = Put(x, cy, label, Face.Medium, 19, Vx.Muted);
        if (more.Length > 0) Put(x + w + Px(8), cy, more, Face.Bold, 20, Vx.Frost);
        foreach (Cell c in cells)
        {
            float at = cy + c.Line * Px(38);
            var box = new Rect2(x + c.X, at - Px(15), Px(30), Px(30));
            if (c.What is Weapon wep) DrawWeaponIcon(wep, box, c.Text.Length > 0 ? 1f : 0.28f);
            else DrawItemIcon((string)c.What, box, Colors.White);
            Put(box.End.X + Px(5), at, c.Text, Face.Semi, 21, c.Color);
        }
    }

    private void AddSpectators(float room)
    {
        if (_spectators.Count == 0) return;
        string label = string.Format(Localization.Tr("Watching ({0})"), _spectators.Count);
        float x = Wide(label, Face.Medium, 19) + Px(16), end = room - Px(60);
        var names = new List<(Part[] Name, string Ping, Color Tone, bool Ignored, string Country, float X, float NameX)>();
        int missing = 0;
        foreach (SpectatorRow s in _spectators)
        {
            Part[] name = Parts(s.Name, Face.Semi, 20, out float w);
            string ping = SpectatorsShowPing() && s.Ping >= 0 ? s.Ping == 0 ? "N/A" : s.Ping.ToString() : "";
            float flag = CountryWidth(s.Country, Px(14), Px(6), t => Wide(t, Face.Semi, 16));
            float before = (s.Ignored ? Px(22) : 0f) + flag, after = ping.Length > 0 ? Px(6) + Wide(ping, Face.Medium, 18) : 0f;
            if (missing > 0 || x + before + w + after > end && names.Count > 0) { missing++; continue; }
            names.Add((name, ping, PingTone(s.Ping).Item1, s.Ignored, s.Country, x + flag, x + before));
            x += before + w + after + Px(20);
        }
        _blocks.Add(new Block(Px(38), (left, y) =>
        {
            float cy = y + Px(21);
            DrawRect(new Rect2(left, y + Px(2), room, Hair), Vx.Line);
            Put(left, cy, label, Face.Medium, 19, Vx.Muted);
            foreach (var n in names)
            {
                DrawCountry(n.Country, left + n.X - CountryWidth(n.Country, Px(14), Px(6), t => Wide(t, Face.Semi, 16)), cy, Px(14), 1f,
                    (at, mid, letters) => Put(at, mid, letters, Face.Semi, 16, Vx.Muted));
                if (n.Ignored) DrawMark("gfx/scoreboard/player_ignored", left + n.X, cy, 18, Vx.Frost);
                float at = left + n.NameX;
                foreach (Part p in n.Name) at = left + n.NameX + p.X + Put(left + n.NameX + p.X, cy, p.Text, Face.Semi, 20, p.OnDark);
                if (n.Ping.Length > 0) Put(at + Px(6), cy, n.Ping, Face.Medium, 18, n.Tone);
            }
            if (missing > 0) PutRight(left + room, cy, $"+{missing}", Face.Bold, 19, Vx.Muted);
        }));
    }

    private void AddSpeedAward(float room)
    {
        if (GameScores.Gametype is not ("rc" or "cts") || _speedAwardBest == 0) return;
        int unit = (int)GlobalF("hud_speed_unit", 1f);
        string Speed(int v) => $"{(int)(v * SpeedUnitFactor(unit))} {SpeedUnitLabel(unit)}";
        string text = (_speedAward != 0 ? string.Format(Localization.Tr("Fastest now: {0} by {1}"), Speed(_speedAward), HudText.Strip(_speedAwardHolder)) + "      " : "")
            + string.Format(Localization.Tr("Fastest ever: {0} by {1}"), Speed(_speedAwardBest), HudText.Strip(_speedAwardBestHolder));
        _blocks.Add(new Block(Px(34), (x, y) => Put(x, y + Px(19), text, Face.Semi, 20, Vx.Frost, room)));
    }

    private void AddMapStats()
    {
        string text = "";
        if (MonstersTotal > 0) text = $"{Localization.Tr("Monsters killed:")} {MonstersKilled}/{MonstersTotal}";
        if (SecretsTotal > 0) text += $"{(text.Length > 0 ? "      " : "")}{Localization.Tr("Secrets found:")} {SecretsFound}/{SecretsTotal}";
        if (text.Length > 0) _blocks.Add(new Block(Px(34), (x, y) => Put(x, y + Px(19), text, Face.Semi, 20, Vx.Frost)));
    }

    private void AddRankings(float room)
    {
        if (!ShowsRankings()) return;
        int columns = Math.Clamp((int)(room / Px(300)), 1, _rankings.Count);
        int rows = Math.Min(GameScores.Gametype == "ctf" ? 3 : 8, (_rankings.Count + columns - 1) / columns);
        (_rankingsColumns, _rankingsRows) = (columns, rows);
        RankingsStartColumn = Math.Min(RankingsStartColumn, Math.Max(0, (_rankings.Count + rows - 1) / rows - columns));
        int first = RankingsStartColumn * rows;
        float cellW = room / columns;
        string me = HudText.Strip(RankingsSelfName), title = Localization.Tr(GameScores.Gametype == "ctf" ? "Fastest captures" : "Best times");
        var cells = new List<(string Rank, Color Tone, string Time, Part[] Name, bool Mine)>();
        for (int i = first; i < Math.Min(_rankings.Count, first + rows * columns); i++)
        {
            (int time, string holder) = _rankings[i];
            Color tone = i switch { 0 => Vx.Amber, 1 => new Color("c9d2da"), 2 => new Color("e09a63"), _ => Vx.Muted };
            cells.Add((Ordinal(i + 1), tone, GameScores.TimeEncodedToString(time, compact: false), Parts(holder, Face.Semi, 21, out _), me.Length > 0 && HudText.Strip(holder) == me));
        }
        bool focus = _sheetKey.Ui == 1 && SelectedPanel == PanelRankings;
        string where = _rankings.Count > rows * columns ? $"{first + 1}–{first + cells.Count} / {_rankings.Count}" : "";
        _blocks.Add(new Block(Px(38) + rows * Px(28), (x, y) =>
        {
            DrawRect(new Rect2(x, y + Px(2), room, focus ? Hair * 2f : Hair), focus ? Vx.Blue : Vx.Line);
            Put(x, y + Px(20), title, Face.Medium, 19, Vx.Muted);
            PutRight(x + room, y + Px(20), where, Face.Medium, 18, Vx.Muted);
            for (int i = 0; i < cells.Count; i++)
            {
                var c = cells[i];
                float cx = x + i / rows * cellW, cy = y + Px(36) + (i % rows + 0.5f) * Px(28);
                if (c.Mine) DrawRect(new Rect2(cx, cy - Px(14), cellW - Px(12), Px(28)), Vx.Frost);
                Put(cx + Px(6), cy, c.Rank, Face.Bold, 20, c.Mine ? Vx.Ink : c.Tone);
                PutRight(cx + Px(136), cy, c.Time, Face.Semi, 21, c.Mine ? Vx.Ink : Vx.Frost);
                PutName(c.Name, cx + Px(150), cy, 21, cellW - Px(168), c.Mine, 1f);
            }
        }));
    }

    private void DrawRespawnBand(float x, float y)
    {
        string text = RespawnText(RespawnStat);
        float w = _sheet.Size.X - 2f * Px(Side);
        DrawRect(new Rect2(x, y + Px(6), w, Px(36)), Vx.A(Vx.Blue, 0.24f));
        if (text.Length == 0) return;
        Part[] parts = Parts(text, Face.Semi, 23, out float wide);
        PutName(parts, x + (w - wide) * 0.5f, y + Px(24), 23, w, false, 1f);
    }

    // ----------------------------------------------------------------------------------------- keys and mouse

    private void AddHints(float room, bool picking)
    {
        var hints = new List<(string Key, string Text, Hit Kind, float X, float W, int Line)>();
        float x = 0f;
        int line = 0;
        void Add(string key, string text, Hit kind)
        {
            text = Localization.Tr(text);
            float w = Wide(key, Face.Semi, 18) + Px(12) + Px(8) + Wide(text, Face.Semi, 20) + Px(14);
            if (x + w > room && x > 0f) { x = 0f; line++; }
            hints.Add((key, text, kind, x, w, line));
            x += w + Px(8);
        }
        if (picking) Add("Space", SelectedTeam == 0 ? "Join any team" : "Join this team", Hit.Join);
        else
        {
            if (SelectedPlayerNetId >= 0)
            {
                Add("Enter", "Watch", Hit.Watch);
                Add("Ctrl T", "Message", Hit.Tell);
                Add("Ctrl K", "Vote to kick", Hit.Kick);
            }
            Add("Ctrl C", "Columns", Hit.Columns);
            Add("Ctrl R", ScoresPerRound() ? "Totals" : "Per round", Hit.PerRound);
            Add("S", CvarF("details", 1f) != 0f ? "Hide statistics" : "Show statistics", Hit.Details);
        }
        Add("Esc", "Close", Hit.Close);
        _blocks.Add(new Block((line + 1) * Px(42) + Px(10), (left, y) =>
        {
            DrawRect(new Rect2(left, y + Px(4), room, Hair), Vx.Line);
            foreach (var h in hints)
            {
                var box = new Rect2(left + h.X, y + Px(12) + h.Line * Px(42), h.W, Px(34));
                bool hot = Hot(box);
                _hits.Add((box, h.Kind, 0));
                Vx.Cut(GetCanvasItem(), box, hot ? Vx.Blue : Vx.Fill, Px(9));
                float cy = box.GetCenter().Y, kw = Wide(h.Key, Face.Semi, 18) + Px(12);
                DrawRect(new Rect2(box.Position.X + Px(6), cy - Px(12), kw, Px(24)).Grow(-0.5f), hot ? Vx.OnBlue : Vx.Light(0.5f), false, Hair);
                Put(box.Position.X + Px(6), cy, h.Key, Face.Semi, 18, hot ? Vx.OnBlue : Vx.Frost, kw, 0);
                Put(box.Position.X + Px(6) + kw + Px(8), cy, h.Text, Face.Semi, 20, hot ? Vx.OnBlue : Vx.Frost);
            }
        }));
    }

    /// <summary>True while the board wants a mouse pointer (the classic look is keyboard only, as in Xonotic).</summary>
    public bool WantsCursor => UiInputActive && VortexStyle;

    /// <summary>Mouse for the interactive board, in screen coordinates. A click picks a player or a team, a double
    /// click watches the player; the wheel moves the pick.</summary>
    public void UiMouse(InputEvent e)
    {
        if (!WantsCursor || e is not InputEventMouse m) return;
        int before = Under(_pointer), over = Under(m.Position);
        _pointer = m.Position;
        if (over != before) QueueRedraw();
        if (e is not InputEventMouseButton { Pressed: true } b) return;
        if (b.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
        {
            MoveSelection(b.ButtonIndex == MouseButton.WheelUp ? -1 : +1);
            return;
        }
        if (b.ButtonIndex != MouseButton.Left || over < 0) return;
        (_, Hit kind, int id) = _hits[over];
        switch (kind)
        {
            case Hit.Row:
                SelectedPanel = PanelScoreboard;
                SelectedPlayerNetId = id;
                if (b.DoubleClick) Activate(false);
                break;
            case Hit.Team: SelectedTeam = id; Activate(false); break;
            case Hit.Join: Activate(false); break;
            case Hit.Watch: UiHandleKey(Key.Enter, false, false); break;
            case Hit.Tell: UiHandleKey(Key.T, false, true); break;
            case Hit.Kick: UiHandleKey(Key.K, false, true); break;
            case Hit.Columns: UiHandleKey(Key.C, false, true); break;
            case Hit.PerRound: UiHandleKey(Key.R, false, true); break;
            case Hit.Details: ToggleDetails(); break;
            case Hit.Close: UiDisable(); break;
        }
        QueueRedraw();
    }

    private int Under(Vector2 screen)
    {
        for (int i = 0; i < _hits.Count; i++) if (_hits[i].Area.HasPoint(screen - Position)) return i;
        return -1;
    }

    private void ToggleDetails()
    {
        MenuState.Cvars.Set(Prefix + "details", CvarF("details", 1f) != 0f ? "0" : "1");
        QueueRedraw();
    }

    // Up and down follow the tables as they stand on the sheet, one after the other; past either end nothing is picked.
    private void MoveVortexSelection(int dir)
    {
        int count = 0, at = -1;
        foreach (Table t in _tables)
            foreach (RowView v in t.Rows) { if (v.Row.NetId == SelectedPlayerNetId) at = count; count++; }
        if (count == 0) return;
        int next = at < 0 ? dir > 0 ? 0 : count - 1 : at + dir;
        SelectedPlayerNetId = -1;
        foreach (Table t in _tables)
            foreach (RowView v in t.Rows) if (next-- == 0) SelectedPlayerNetId = v.Row.NetId;
        QueueRedraw();
    }

    private void StepAcross(int dir)
    {
        if (UiMode == 2) { MoveSelection(dir); return; }
        for (int i = 0; i < _tables.Count; i++)
        {
            int row = _tables[i].Rows.FindIndex(v => v.Row.NetId == SelectedPlayerNetId);
            if (row < 0) continue;
            int to = i + dir;
            if (to >= 0 && to < _tables.Count && _tables[to].Rows.Count > 0)
                SelectedPlayerNetId = _tables[to].Rows[Math.Min(row, _tables[to].Rows.Count - 1)].Row.NetId;
            return;
        }
    }

    // --------------------------------------------------------------------------------------------- drawing

    private void DrawVortex(float fade)
    {
        EnsureSheet(GetViewportRect().Size);
        using var _ = Prof.Sample("scoreboard");
        SelfModulate = new Color(1f, 1f, 1f, fade);
        _hits.Clear();
        // The sheet can have been measured again since the panel was placed.
        Vector2 o = _sheet.Position - Position;
        DrawnRect = _sheet;

        Color back = new(Vx.Pane.R, Vx.Pane.G, Vx.Pane.B, Mathf.Clamp(CvarF("opacity", 0.88f), 0.3f, 1f));
        Vx.Cut(GetCanvasItem(), new Rect2(o, _sheet.Size), back, Px(22));
        var header = new Rect2(o, new Vector2(_sheet.Size.X, Px(HeaderUnits)));
        DrawRect(header, Vx.A(Vx.Ink, 0.68f));
        if (_banner is not null)
        {
            var crop = new Rect2(o.X + header.Size.X * 0.32f, o.Y, header.Size.X * 0.68f, header.Size.Y);
            VxPaint.Cover(this, _banner, crop, new Color(1f, 1f, 1f, 0.55f));
            Vx.GradientFill(this, crop, Vx.Ink, Vx.A(Vx.Ink, 0.20f));
            Vx.GradientFill(this, crop, Vx.A(Vx.Ink, 0.10f), Vx.A(Vx.Ink, 0.9f), vertical: true);
        }
        Vx.GradientFill(this, new Rect2(o, new Vector2(header.Size.X, Mathf.Max(2f, Px(3)))), Vx.Blue, Vx.Cyan);

        DrawHeader(o);
        foreach (Table t in _tables) DrawTable(t, o + t.At);

        float y = o.Y + _sheet.Size.Y;
        foreach (Block b in _blocks) y -= b.Height;
        foreach (Block b in _blocks)
        {
            b.Draw(o.X + Px(Side), y);
            y += b.Height;
        }
    }

    private void DrawHeader(Vector2 o)
    {
        float x = o.X + Px(Side), right = o.X + _sheet.Size.X - Px(Side), clock = 0f;
        if (!MatchIntermission && _clockSeconds >= 0)
        {
            Color c = _clockRemaining && _clockSeconds < 60 ? Vx.Red : _clockRemaining && _clockSeconds < 300 ? Vx.Amber : Vx.Frost;
            string note = Localization.Tr(_clockNote.Length > 0 ? _clockNote : _clockRemaining ? "Time left" : "Played");
            clock = Mathf.Max(Wide(_clockText, Face.Display, 40), Wide(note, Face.Medium, 19)) + Px(24);
            var clockBox = new Rect2(right - clock + Px(10), o.Y + Px(9), clock + Px(6), Px(75));
            Vx.Cut(GetCanvasItem(), clockBox, Vx.A(Vx.Ink, 0.82f), Px(12));
            DrawRect(new Rect2(clockBox.Position, new Vector2(Px(3), clockBox.Size.Y)), c == Vx.Frost ? Vx.Cyan : c);
            PutRight(right, o.Y + Px(38), _clockText, Face.Display, 40, c);
            PutRight(right, o.Y + Px(71), note, Face.Medium, 19, _clockNote.Length > 0 ? Vx.Amber : Vx.Muted);
        }
        if (Vx.ModeIcon(GameScores.Gametype) is { } icon)
        {
            DrawTextureRect(icon, new Rect2(x, o.Y + Px(19), Px(54), Px(54)), false, Vx.Cyan);
            x += Px(70);
        }
        float room = right - x - clock;
        Put(x, o.Y + Px(35), _title, Face.Display, 32, _won ? Vx.Amber : Vx.Frost, room);
        Put(x, o.Y + Px(69), _subtitle, Face.Semi, 20, Vx.ChipText, room);

        if (_standing.Length == 0) return;
        var band = new Rect2(o.X + Px(Side), o.Y + Px(HeaderUnits), _sheet.Size.X - 2f * Px(Side), Px(36));
        Vx.GradientFill(this, band, Vx.A(Vx.Blue, 0.29f), Vx.A(Vx.Blue, 0.04f));
        DrawRect(new Rect2(band.Position, new Vector2(Px(4), band.Size.Y)), Vx.Cyan);
        float w = Put(band.Position.X + Px(12), band.GetCenter().Y, _standing, Face.Bold, 22, Vx.Frost);
        Put(band.Position.X + Px(12) + w + Px(14), band.GetCenter().Y, _standingNote, Face.Medium, 21, Vx.ChipText, band.Size.X - w - Px(38));
        if (_standingExtra > 0f) DrawStrip(band.Position.X + _standingExtra, band.Position.Y, false);
    }

    private static Color TeamTone(int team) => VxPaint.TeamTone(team);
    private void DrawTeamMark(int team, Vector2 c, float r, Color tone) => VxPaint.TeamMark(this, team, c, r, tone);

    private void DrawTable(Table t, Vector2 at)
    {
        float y = at.Y;
        if (_headPx > 0f)
        {
            Color tone = TeamTone(t.Team);
            var head = new Rect2(at, new Vector2(_tableW, _headPx - Px(4)));
            bool picking = _sheetKey.Ui == 2 && t.Team != Teams.None;
            bool hot = picking && Hot(new Rect2(at, new Vector2(_tableW, t.Height)));
            if (picking) _hits.Add((new Rect2(at, new Vector2(_tableW, t.Height)), Hit.Team, t.Team));
            if (picking && (SelectedTeam == t.Team || hot))
            {
                DrawRect(new Rect2(at, new Vector2(_tableW, t.Height)), Vx.A(tone, 0.14f));
                DrawRect(new Rect2(at, new Vector2(_tableW, t.Height)), Vx.Frost, false, Mathf.Max(2f, Px(2)));
            }
            Vx.GradientFill(this, head, Vx.A(tone, 0.34f), Vx.A(tone, 0.07f));
            DrawRect(new Rect2(at, new Vector2(_tableW, Mathf.Max(2f, Px(3)))), tone);
            float cy = head.GetCenter().Y + Px(1);
            DrawTeamMark(t.Team, new Vector2(at.X + Px(24), cy), Px(11), tone);
            float scoreWidth = t.Score.Length == 0 ? 0f : Mathf.Min(_tableW * 0.54f, Mathf.Max(Px(88), Wide(t.Score, Face.Display, 38) + Px(38)));
            if (scoreWidth > 0f)
            {
                float edge = head.End.X - scoreWidth;
                DrawColoredPolygon(new[] { new Vector2(edge, head.End.Y), new Vector2(edge + Px(16), at.Y),
                    new Vector2(head.End.X, at.Y), head.End }, tone);
                Put(edge + Px(12), cy, t.Score, Face.Display, 38, new Color("08101b"), scoreWidth - Px(16), 0);
            }
            float x = at.X + Px(46), room = head.End.X - scoreWidth - x - Px(8);
            x += Put(x, cy, t.Name, Face.Display, 25, Vx.Frost, Mathf.Max(0f, room)) + Px(14);
            Put(x, cy + Px(1), t.Players, Face.Semi, 19, Vx.ChipText, Mathf.Max(0f, head.End.X - scoreWidth - x - Px(6)));
            y += _headPx;
        }

        float ty = y + _titlePx * 0.5f;
        DrawRect(new Rect2(at.X, y, _tableW, _titlePx), Vx.Light(0.06f));
        foreach (Col c in _cols) PutRight(at.X + c.Right, ty, c.Title, Face.Medium, 18, c.Main ? Vx.Cyan : Vx.ChipText);
        Put(at.X, ty, "#", Face.Medium, 18, Vx.Muted, Px(34), 0);
        Put(at.X + Px(34), ty, Localization.Tr("Name"), Face.Medium, 18, Vx.Muted);
        y += _titlePx;

        for (int i = t.First; i < t.First + t.Shown; i++) DrawPlayer(t, i, at.X, ref y);
        if (t.Rows.Count == 0) Put(at.X + Px(34), y + _rowPx * 0.5f, Localization.Tr("Nobody yet"), Face.Medium, 21, Vx.Muted);
        if (t.Shown < t.Rows.Count)
            Put(at.X + Px(34), y + _rowPx * 0.5f, string.Format(Localization.Tr("and {0} more"), t.Rows.Count - t.Shown), Face.Medium, 19, Vx.Muted);
    }

    private void DrawPlayer(Table t, int i, float x, ref float y)
    {
        RowView v = t.Rows[i];
        bool leader = i == 0 && HasLeader(t);
        bool picked = _sheetKey.Ui == 1 && SelectedPlayerNetId >= 0 && v.Row.NetId == SelectedPlayerNetId;
        bool light = v.Row.IsLocal && !picked;
        float h = _rowPx + (leader ? _leadPx : 0f), cy = y + h * 0.5f;
        var box = new Rect2(x, y, _tableW, h);
        if (_sheetKey.Ui == 1)
        {
            if (Hot(box) && !picked && !light) DrawRect(box, Vx.Light(0.14f));
            _hits.Add((box, Hit.Row, v.Row.NetId));
        }
        Color accent = t.Team == Teams.None ? Vx.Cyan : TeamTone(t.Team);
        if (picked) DrawRect(box, Vx.A(Vx.Blue, 0.40f));
        else if (light)
        {
            Vx.Cut(GetCanvasItem(), box, Vx.Frost, Px(8));
            DrawRect(new Rect2(x, y, Px(5), h), accent);
        }
        else if (leader) Vx.GradientFill(this, box, Vx.A(Vx.Amber, 0.22f), Vx.A(Vx.Amber, 0.04f));
        else if ((i & 1) != 0) DrawRect(box, Vx.Light(0.045f));
        if (leader) DrawRect(new Rect2(x, y, Mathf.Max(3f, Px(4)), h), Vx.Amber);
        if (!light && !picked) DrawRect(new Rect2(x, y + h - Hair, _tableW, Hair), Vx.Light(0.08f));

        // Text follows the row down as rows shrink.
        float k = Mathf.Min(1f, _rowPx / Px(32)), alpha = v.Row.Eliminated ? 0.5f : 1f;
        Color ink = light ? Vx.Ink : Vx.Frost, soft = light ? Vx.MutedInk : Vx.Muted;
        Put(x, cy, v.Rank, leader ? Face.Bold : Face.Medium, (leader ? 25 : 20) * k, leader && !light ? Vx.Amber : Vx.A(soft, alpha), Px(34), 0);

        float nx = x + Px(34), end = nx + _nameRoom - _countryRight;
        DrawCountry(v.Row.Country, _countryRight > 0f ? end + Px(8) : nx, cy, Px(17) * k, alpha,
            (at, mid, letters) => Put(at, mid, letters, Face.Semi, 18 * k, Vx.A(soft, alpha)));
        nx += _countryLeft;
        if (v.Row.Eliminated) nx += DrawMark($"gfx/hud/{HudSkin.SkinName}/notify_death", nx, cy, 20 * k, ink);
        if (v.Row.HandicapLevel != 0)
        {
            float level = (16f - v.Row.HandicapLevel) / 15f;
            nx += DrawMark("gfx/scoreboard/player_handicap", nx, cy, 20 * k, light ? DarkRed : new Color(1f, level, level));
        }
        if (v.Row.Ignored) nx += DrawMark("gfx/scoreboard/player_ignored", nx, cy, 20 * k, ink);
        PutName(v.Name, nx, cy, (leader ? 26 : 24) * k, end - nx, light, alpha);

        foreach (Col c in _cols)
        {
            Color tone = light ? v.OnLight[c.Index] : v.OnDark[c.Index];
            if (c.Main && t.BestScore > 0 && GameScores.Primary is { } metric && v.Row.Columns is not null)
            {
                float fraction = Mathf.Clamp(v.Row.Col(metric) / (float)t.BestScore, 0f, 1f);
                float width = Px(28) * fraction;
                if (width > 0f) DrawRect(new Rect2(x + c.Right - width, y + h - 2f * Hair, width, 2f * Hair),
                    light ? Vx.Ink : leader ? Vx.Amber : accent);
            }
            if (picked && !c.Main) tone = Vx.Frost;
            if (c.Main && leader && !light) tone = Vx.Amber;
            PutRight(x + c.Right, cy, v.Text[c.Index], c.Main ? Face.Bold : Face.Semi, (c.Main ? leader ? 33 : 29 : 24) * k, Vx.A(tone, alpha));
        }
        y += h;

        if (v != _stripRow || _standingExtra > 0f) return;
        DrawRect(new Rect2(x, y, _tableW, _stripPx), light ? Vx.A(Vx.Frost, 0.8f) : Vx.A(Vx.Blue, 0.3f));
        DrawStrip(x, y, light);
        y += _stripPx;
    }

    private void DrawStrip(float x, float y, bool light)
    {
        foreach ((string title, string text, float sx, int line) in _strip)
        {
            float sy = y + Px(4) + (line + 0.5f) * Px(28);
            float w = Put(x + sx, sy, title, Face.Medium, 19, light ? Vx.MutedInk : Vx.Muted);
            Put(x + sx + w + Px(7), sy, text, Face.Bold, 20, light ? Vx.Ink : Vx.Frost);
        }
    }

    // A name in its colours, cut off with "…" where the room ends. Positions were measured at 24 units.
    private void PutName(Part[] parts, float x, float cy, float units, float room, bool light, float alpha)
    {
        float at = 0f;
        foreach (Part p in parts)
        {
            float left = room - at;
            if (left <= 1f) return;
            float w = Put(x + at, cy, p.Text, Face.Semi, units, Vx.A(light ? p.OnLight : p.OnDark, alpha), left);
            if (Wide(p.Text, Face.Semi, units) > left) return;
            at += w;
        }
    }

    private float DrawMark(string image, float x, float cy, float units, Color tint)
    {
        float s = Px(units);
        if (TextureCache.Get(image) is { } icon) DrawTextureRect(icon, FitAspect(icon, new Rect2(x, cy - s * 0.5f, s, s)), false, tint);
        else Put(x, cy, "×", Face.Bold, units, tint, s, 0);
        return s + Px(6);
    }
}
