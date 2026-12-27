using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Legacy.XonStat;

namespace VortexArena.Game.Menu.Vortex;

// What each view of the XonStat browser looks like. Every list is rows of VxItem: one click, or Enter, opens a row.
public partial class XonStatBrowser
{
    private static readonly Color PinkTeam = new("ff7ad1"), Silver = new("cfd8e3"), Bronze = new("d9935a");

    private void Fill(XonStatView view)
    {
        if (view.Absence != XonStatAbsence.None) { Welcome(view.Absence); return; }
        if (view.Data is null)
        {
            // A failure is told in the banner above.
            if (view.Load != XonStatLoad.Failed) Add(Message(view.Load == XonStatLoad.Loading ? "Asking XonStat…" : "Press Refresh to load."));
            return;
        }
        switch (view.Kind)
        {
            case XonStatViewKind.MyStats or XonStatViewKind.PlayerDetail when view.As<XonStatPlayerProfile>() is { } p: Profile(p); break;
            case XonStatViewKind.GameDetail when view.As<XonStatGameDetail>() is { } g: Match(g); break;
            case XonStatViewKind.Players: Players(view); break;
            case XonStatViewKind.Rankings: Rankings(view); break;
            case XonStatViewKind.Servers: Servers(view); break;
            case XonStatViewKind.Maps: Maps(view); break;
            default: Add(Matches(view.Rows<XonStatGameSummary>(), null, Emptiness(view, "No matches here."))); break;
        }
    }

    private void Add(Control c) => _body.AddChild(c);

    private static string Emptiness(XonStatView view, string text) => view.Page > 1 ? "That was the last page." : text;

    private static Control Message(string text) => Vx.Pad(Vx.T(text, Vx.Face.Medium, 21f, Vx.Muted, wrap: true), 8f, 40f, 8f, 40f);

    // ------------------------------------------------------------------------------------------------- lists

    /// <param name="Width">Design units, or 0 to share what is left over.</param>
    private sealed record Column<T>(string Title, float Width, int Align, Action<VxItem, T, Rect2> Paint);

    private static Column<T> Words<T>(string title, float width, Func<T, string> text, int align = 1, Func<T, Color>? ink = null) =>
        new(title, width, align, (x, row, r) => x.Put(r.Position.X, r.GetCenter().Y, text(row), Vx.Face.Semi, 19f, ink?.Invoke(row) ?? Vx.Frost, r.Size.X, align));

    private static Column<T> Names<T>(string title, Func<T, string> name) =>
        new(title, 0f, -1, (x, row, r) => Nick(x, r.Position.X, r.GetCenter().Y, name(row), 20f, r.Size.X));

    private static Column<T> Modes<T>(string title, float width, Func<T, string> code) => new(title, width, -1, (x, row, r) =>
    {
        x.Icon(Vx.ModeIcon(code(row)), r.Position.X, r.GetCenter().Y, 22f, Vx.Frost);
        float at = Vx.F(30f);
        x.Put(r.Position.X + at, r.GetCenter().Y, Localization.Tr(XonStatText.GametypeDisplayName(code(row))), Vx.Face.Semi, 19f, Vx.Frost, r.Size.X - at);
    });

    /// <summary>A list with a header. <paramref name="press"/> says what a row opens, or null for a row that opens nothing.</summary>
    private static Control List<T>(IReadOnlyList<T> rows, Func<T, Action?> press, string empty, params Column<T>?[] columns)
    {
        if (rows.Count == 0) return Message(empty);
        Column<T>[] cols = columns.OfType<Column<T>>().ToArray();
        string[] titles = cols.Select(c => c.Title.Length > 0 ? Localization.Tr(c.Title) : "").ToArray();
        VBoxContainer list = Vx.Col(0f);
        var head = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34f)), MouseFilter = MouseFilterEnum.Ignore };
        head.Draw += () =>
        {
            for (int i = 0; i < cols.Length; i++)
            {
                Rect2 r = CellBox(cols, i, head.Size);
                Vx.Text(head, r.Position.X, r.GetCenter().Y, titles[i], Vx.Face.Semi, 17f, Vx.Muted, r.Size.X, cols[i].Align);
            }
            head.DrawRect(new Rect2(0f, head.Size.Y - 1f, head.Size.X, 1f), Vx.Light(0.25f));
        };
        list.AddChild(head);
        foreach (T row in rows)
        {
            Action? open = press(row);
            var item = new VxItem(0f, 42f, x =>
            {
                x.RowBack();
                for (int i = 0; i < cols.Length; i++) cols[i].Paint(x, row, CellBox(cols, i, x.Size));
            }, open);
            if (open is null)
            {
                item.FocusMode = FocusModeEnum.None;
                item.MouseFilter = MouseFilterEnum.Ignore;
            }
            list.AddChild(item);
        }
        return list;
    }

    private static Rect2 CellBox<T>(Column<T>[] cols, int at, Vector2 size)
    {
        float taken = 0f, x = 0f, pad = Vx.F(8f);
        int open = 0;
        foreach (Column<T> c in cols) { taken += Vx.F(c.Width); if (c.Width <= 0f) open++; }
        float share = open > 0 ? Mathf.Max(0f, size.X - taken) / open : 0f;
        for (int i = 0; i < at; i++) x += cols[i].Width <= 0f ? share : Vx.F(cols[i].Width);
        float w = cols[at].Width <= 0f ? share : Vx.F(cols[at].Width);
        return new Rect2(Mathf.Round(x + pad), 0f, Mathf.Max(0f, Mathf.Round(w - pad * 2f)), size.Y);
    }

    /// <summary>A name in the colours its owner gave it, lightened where they would vanish into the dark panel.</summary>
    private static float Nick(CanvasItem on, float x, float cy, string nick, float size, float width)
    {
        if (XonStatText.StripColors(nick).Trim().Length == 0) nick = Localization.Tr("Unnamed");
        float start = x, end = x + width;
        foreach ((string text, Color ink) in MenuColorCodes.Segments(nick, Vx.Frost))
        {
            if (x >= end) break;
            float light = ink.Luminance;
            x += Vx.Text(on, x, cy, text, Vx.Face.Bold, size, light < 0.35f ? ink.Lerp(Colors.White, 0.5f - light) : ink, end - x);
        }
        return x - start;
    }

    private static string MatchTitle(string gametype, string map)
    {
        string mode = Localization.Tr(XonStatText.GametypeDisplayName(gametype));
        return map.Length > 0 ? string.Format(Localization.Tr("{0} on {1}"), mode, map) : mode;
    }

    private Action? ToPlayer(int? id, string nick) => id is > 0 ? () => Go(() => _state.PushPlayer(id.Value, nick)) : null;

    private Action ToMatches(string? gametype, int? player, int? map, int? server, string title) => () => Go(() => _state.PushFilteredGames(gametype, player, map, server, title));

    /// <param name="nick">Whose matches they are, to say "Won"; null for a list that is nobody's in particular.</param>
    private Control Matches(IReadOnlyList<XonStatGameSummary> games, string? nick, string empty)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return List(games, g => g.GameId > 0 ? () => Go(() => _state.PushGame(g.GameId, MatchTitle(g.Gametype, g.MapName))) : null, empty,
            Modes<XonStatGameSummary>("Mode", 190f, g => g.Gametype),
            Words<XonStatGameSummary>("Map", 0f, g => g.MapName, -1),
            Words<XonStatGameSummary>("Server", 0f, g => XonStatText.StripColors(g.ServerName), -1, _ => Vx.ChipText),
            nick is null ? Words<XonStatGameSummary>("Players", 84f, g => g.PlayerCount > 0 ? XonStatFormat.Count(g.PlayerCount) : XonStatFormat.Nothing)
                : Words<XonStatGameSummary>("Result", 170f, g => XonStatFormat.Result(g, nick).Text, -1, g => XonStatFormat.Result(g, nick).Won ? Vx.Green : Vx.ChipText),
            Words<XonStatGameSummary>("Length", 100f, g => XonStatFormat.Duration(g.DurationSeconds)),
            Words<XonStatGameSummary>("Played", 116f, g => XonStatFormat.Ago(g.StartDt, now), ink: _ => Vx.Muted));
    }

    private void Players(XonStatView view) => Add(List(view.Rows<XonStatPlayerSummary>(), p => ToPlayer(p.PlayerId, p.Nick), Emptiness(view, "Nobody by that name."),
        Words<XonStatPlayerSummary>("ID", 100f, p => p.PlayerId > 0 ? $"#{p.PlayerId}" : XonStatFormat.Nothing, -1, _ => Vx.Muted),
        Names<XonStatPlayerSummary>("Player", p => p.Nick),
        Words<XonStatPlayerSummary>("Elo", 90f, p => XonStatFormat.Rating(p.Elo ?? p.Glicko)),
        Words<XonStatPlayerSummary>("Games", 100f, p => p.Games > 0 ? XonStatFormat.Count(p.Games) : XonStatFormat.Nothing),
        Words<XonStatPlayerSummary>("Wins", 90f, p => XonStatFormat.WinPct(p.WinPct, p.Games)),
        Words<XonStatPlayerSummary>("Joined", 130f, p => XonStatFormat.Date(p.JoinedDate), ink: _ => Vx.Muted)));

    private void Rankings(XonStatView view)
    {
        int more = view.RankOffset;
        Add(List(view.Rows<XonStatPlayerSummary>(), p => ToPlayer(p.PlayerId, p.Nick), Emptiness(view, "Nobody is ranked in this mode yet."),
            Words<XonStatPlayerSummary>("Rank", 84f, p => XonStatFormat.Rank(p.Rank + more), -1, p => (p.Rank + more) switch { 1 => Vx.Amber, 2 => Silver, 3 => Bronze, _ => Vx.Muted }),
            Names<XonStatPlayerSummary>("Player", p => p.Nick),
            Words<XonStatPlayerSummary>("Elo", 90f, p => XonStatFormat.Rating(p.Elo ?? p.Glicko)),
            Words<XonStatPlayerSummary>("Games", 96f, p => p.Games > 0 ? XonStatFormat.Count(p.Games) : XonStatFormat.Nothing),
            Words<XonStatPlayerSummary>("Wins", 96f, p => p.Games > 0 ? XonStatFormat.Count(p.Wins) : XonStatFormat.Nothing),
            Words<XonStatPlayerSummary>("Win rate", 100f, p => XonStatFormat.WinPct(p.WinPct, p.Games)),
            Words<XonStatPlayerSummary>("K/D", 84f, p => XonStatFormat.KdRatio(p.Kills, p.Deaths, p.Kdr))));
    }

    private void Servers(XonStatView view)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Add(List(view.Rows<XonStatServerSummary>(), s => s.ServerId > 0 ? ToMatches(null, null, null, s.ServerId, s.StrippedName) : null, Emptiness(view, "XonStat lists no servers."),
            Names<XonStatServerSummary>("Server", s => s.Name),
            Words<XonStatServerSummary>("Matches", 120f, s => XonStatFormat.Count(s.GameCount)),
            Words<XonStatServerSummary>("Active players", 150f, s => XonStatFormat.Count(s.PlayerCount)),
            Words<XonStatServerSummary>("Last match", 130f, s => XonStatFormat.Ago(s.LastActive, now), ink: _ => Vx.Muted)));
    }

    private void Maps(XonStatView view)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Add(List(view.Rows<XonStatMapSummary>(), m => m.MapId > 0 ? ToMatches(null, null, m.MapId, null, m.Name) : null, Emptiness(view, "XonStat lists no maps."),
            Words<XonStatMapSummary>("Map", 0f, m => m.Name, -1),
            Words<XonStatMapSummary>("Matches", 120f, m => XonStatFormat.Count(m.GameCount)),
            Words<XonStatMapSummary>("Mostly played", 230f, m => string.IsNullOrEmpty(m.TopGametype) ? XonStatFormat.Nothing : Localization.Tr(XonStatText.GametypeDisplayName(m.TopGametype))),
            Words<XonStatMapSummary>("Last match", 130f, m => XonStatFormat.Ago(m.LastPlayed, now), ink: _ => Vx.Muted)));
    }

    // --------------------------------------------------------------------------------------------- a player

    private void Profile(XonStatPlayerProfile p)
    {
        string facts = string.Join("   ", new[]
        {
            p.PlayerId > 0 ? $"XonStat #{p.PlayerId}" : "",
            p.JoinedDate is null ? "" : string.Format(Localization.Tr("Joined {0}"), XonStatFormat.Date(p.JoinedDate)),
        }.Where(s => s.Length > 0));
        string active = Localization.Tr(p.ActiveInd ? "Active" : "Inactive");
        var name = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(74f)), SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        name.Draw += () =>
        {
            float chip = VxPaint.ChipWidth(active), w = Nick(name, 0f, Vx.F(24f), p.Nick, 34f, name.Size.X - chip - Vx.F(14f));
            VxPaint.Chip(name, w + Vx.F(14f), Vx.F(24f), active, p.ActiveInd ? VxPaint.Tone.Green : VxPaint.Tone.Plain);
            Vx.Text(name, 0f, Vx.F(58f), facts, Vx.Face.Medium, 19f, Vx.Muted, name.Size.X);
        };
        Add(Panel(Vx.Row(16f, name, p.PlayerId > 0 ? new VxButton("All matches", VxButton.Kind.Plain, 2, ToMatches(null, p.PlayerId, null, null, Localization.Tr("All matches"))) : null), 22f, 14f));

        var tiles = new GridContainer { Columns = _broad ? 6 : 3, MouseFilter = MouseFilterEnum.Ignore };
        tiles.AddThemeConstantOverride("h_separation", Vx.P(10f));
        tiles.AddThemeConstantOverride("v_separation", Vx.P(10f));
        foreach (XonStatTile tile in XonStatFormat.Tiles(p)) tiles.AddChild(Tile(tile));
        Add(tiles);

        Control ratings = Ratings(p), weapons = Weapons(p);
        ratings.SizeFlagsHorizontal = weapons.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        ratings.SizeFlagsStretchRatio = 1.7f;
        Add(_broad ? Vx.Row(14f, ratings, weapons) : Vx.Col(14f, ratings, weapons));

        var recent = new VxPanel("Recent matches", null, 0f, Vx.Side);
        recent.Body.AddChild(Matches(p.RecentGames, p.Nick, "No recent matches."));
        Add(recent);
    }

    private static Control Tile(XonStatTile t)
    {
        string label = Localization.Tr(t.Label);
        var c = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(104f)), SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        c.Draw += () =>
        {
            Vx.Cut(c.GetCanvasItem(), new Rect2(Vector2.Zero, c.Size), Vx.Side, Vx.F(12f));
            c.DrawRect(new Rect2(0f, 0f, Vx.F(34f), Vx.L(3f)), Vx.Blue);
            float x = Vx.F(16f), w = c.Size.X - x * 2f;
            Vx.Text(c, x, Vx.F(22f), label, Vx.Face.Medium, 18f, Vx.Muted, w);
            Vx.Text(c, x, Vx.F(53f), t.Value, Vx.Face.Display, 30f, Vx.Frost, w);
            Vx.Text(c, x, Vx.F(84f), t.Detail, Vx.Face.Medium, 17f, Vx.ChipText, w);
        };
        return c;
    }

    private Control Ratings(XonStatPlayerProfile p)
    {
        var panel = new VxPanel("Modes", null, 0f, Vx.Side);
        bool glicko = p.Gametypes.Any(g => g.Glicko is not null);
        panel.Body.AddChild(List(p.Gametypes,
            // Pressing a mode lists this player's matches in it.
            g => p.PlayerId > 0 && XonStatBrowserState.NormalizeGametype(g.Gametype) != XonStatBrowserState.AllGametypes
                ? ToMatches(g.Gametype, p.PlayerId, null, null, $"{p.StrippedNick}: {Localization.Tr(XonStatText.GametypeDisplayName(g.Gametype))}") : null,
            "No modes played yet.",
            Modes<XonStatGametypeStats>("Mode", 0f, g => g.Gametype),
            Words<XonStatGametypeStats>("Elo", 72f, g => XonStatFormat.Rating(g.Elo), ink: _ => Vx.Cyan),
            glicko ? Words<XonStatGametypeStats>("Glicko", 78f, g => XonStatFormat.Rating(g.Glicko)) : null,
            Words<XonStatGametypeStats>("Rank", _broad ? 84f : 150f, g => XonStatFormat.Rank(g.Rank, _broad ? null : g.RankMax)),
            Words<XonStatGametypeStats>("Games", 80f, g => XonStatFormat.Count(g.Games)),
            Words<XonStatGametypeStats>("Wins", 80f, g => XonStatFormat.WinPct(g.WinPct, g.Games)),
            Words<XonStatGametypeStats>("K/D", 70f, g => XonStatFormat.KdRatio(g.Kills, g.Deaths, g.Kdr)),
            Words<XonStatGametypeStats>("Favorite map", 136f, g => string.IsNullOrEmpty(g.FavoriteMap) ? XonStatFormat.Nothing : g.FavoriteMap, -1, _ => Vx.ChipText)));
        return panel;
    }

    private static Control Weapons(XonStatPlayerProfile p)
    {
        var panel = new VxPanel("Weapons", "Accuracy and frags", 0f, Vx.Side);
        IReadOnlyList<XonStatWeaponStats> weapons = XonStatFormat.SortWeapons(p.Weapons);
        if (weapons.Count == 0) panel.Body.AddChild(Message("No weapon statistics."));
        foreach (XonStatWeaponStats w in weapons)
        {
            string name = Localization.Tr(XonStatFormat.WeaponName(w)), accuracy = XonStatFormat.Accuracy(w.AccuracyPct), frags = XonStatFormat.Count(w.Frags);
            float fill = XonStatFormat.AccuracyFill(w.AccuracyPct);
            var row = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(36f)), MouseFilter = MouseFilterEnum.Ignore };
            row.Draw += () =>
            {
                float cy = row.Size.Y * 0.5f, left = Vx.F(150f), right = Vx.F(160f), h = Vx.F(10f), wide = Mathf.Max(0f, row.Size.X - left - right);
                Vx.Text(row, 0f, cy, name, Vx.Face.Semi, 19f, Vx.Frost, left - Vx.F(10f));
                var track = new Rect2(left, Mathf.Round(cy - h * 0.5f), wide, h);
                row.DrawRect(track, Vx.Light(0.10f));
                if (fill > 0f) row.DrawRect(new Rect2(track.Position, new Vector2(Mathf.Max(Vx.L(2f), Mathf.Round(wide * fill)), h)), Vx.Blue);
                Vx.Text(row, left + wide, cy, accuracy, Vx.Face.Semi, 18f, Vx.Frost, Vx.F(78f), 1);
                Vx.Text(row, left + wide + Vx.F(78f), cy, frags, Vx.Face.Semi, 18f, Vx.Muted, right - Vx.F(78f), 1);
            };
            panel.Body.AddChild(row);
        }
        return panel;
    }

    // ---------------------------------------------------------------------------------------------- a match

    private static Color TeamInk(int team) => XonStatText.TeamDisplayName(team) switch { "Red" => Vx.Red, "Blue" => Vx.BlueTeam, "Yellow" => Vx.Amber, "Pink" => PinkTeam, _ => Vx.Muted };

    private void Match(XonStatGameDetail g)
    {
        string title = MatchTitle(g.Gametype, g.MapName), server = XonStatText.StripColors(g.ServerName);
        string facts = string.Join("   ", new[]
        {
            XonStatFormat.DateAndTime(g.StartDt), XonStatFormat.Duration(g.DurationSeconds),
            g.PlayerCount > 0 ? $"{XonStatFormat.Count(g.PlayerCount)} {Localization.Tr(g.PlayerCount == 1 ? "player" : "players")}" : XonStatFormat.Nothing,
        }.Where(s => s != XonStatFormat.Nothing));
        Texture2D? picture = Vx.MapPicture(g.MapName);
        var head = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(112f)), SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        head.Draw += () =>
        {
            var pic = new Rect2(0f, 0f, Vx.F(190f), head.Size.Y);
            VxPaint.Cover(head, picture, pic);
            float x = pic.End.X + Vx.F(20f), w = head.Size.X - x;
            Vx.Text(head, x, Vx.F(24f), title, Vx.Face.Display, 27f, Vx.Frost, w);
            Vx.Text(head, x, Vx.F(58f), server, Vx.Face.Semi, 20f, Vx.ChipText, w);
            Vx.Text(head, x, Vx.F(88f), facts, Vx.Face.Medium, 19f, Vx.Muted, w);
        };
        VBoxContainer more = Vx.Col(8f,
            g.MapId is > 0 ? new VxButton("Matches on this map", VxButton.Kind.Plain, 3, ToMatches(null, null, g.MapId, null, g.MapName)) { SizeFlagsHorizontal = SizeFlags.Fill } : null,
            g.ServerId is > 0 ? new VxButton("Matches on this server", VxButton.Kind.Plain, 3, ToMatches(null, null, null, g.ServerId, server)) { SizeFlagsHorizontal = SizeFlags.Fill } : null);
        more.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        Add(Panel(Vx.Row(20f, head, more), 18f, 16f));

        bool teams = XonStatFormat.IsTeamGame(g);
        if (teams && g.TeamScores.Count > 0)
        {
            HBoxContainer banners = Vx.Row(10f);
            foreach (XonStatGameTeamScore t in g.TeamScores.OrderByDescending(t => t.Score)) banners.AddChild(TeamBanner(t));
            Add(banners);
        }

        IReadOnlyList<XonStatGamePlayerRow> board = XonStatFormat.Scoreboard(g);
        var rows = board.Select((p, i) => (P: p, Place: p.Rank is > 0 ? p.Rank.Value : i + 1)).ToArray();
        // A column nobody has a number for is left out.
        bool accuracy = board.Any(p => XonStatFormat.Accuracy(p) is not null), elo = board.Any(p => p.EloBefore is not null), delta = board.Any(p => p.EloDelta is not null);
        var panel = new VxPanel("Scoreboard", null, 0f, Vx.Side);
        panel.Body.AddChild(List(rows, r => ToPlayer(r.P.PlayerId, r.P.Nick), "XonStat has no scoreboard for this match.",
            Words<(XonStatGamePlayerRow P, int Place)>("#", 48f, r => r.Place.ToString(), -1, _ => Vx.Muted),
            Names<(XonStatGamePlayerRow P, int Place)>("Player", r => r.P.Nick),
            teams ? new("Team", 92f, -1, (x, r, box) =>
            {
                if (r.P.Team <= 0) return;
                float s = Vx.F(12f);
                x.DrawRect(new Rect2(box.Position.X, Mathf.Round(box.GetCenter().Y - s * 0.5f), s, s), TeamInk(r.P.Team));
                x.Put(box.Position.X + s + Vx.F(7f), box.GetCenter().Y, Localization.Tr(XonStatText.TeamDisplayName(r.P.Team)), Vx.Face.Semi, 18f, TeamInk(r.P.Team), box.Size.X - s - Vx.F(7f));
            }) : null,
            Words<(XonStatGamePlayerRow P, int Place)>("Score", 76f, r => XonStatFormat.Count(r.P.Score)),
            Words<(XonStatGamePlayerRow P, int Place)>("Kills", 68f, r => XonStatFormat.Count(r.P.Kills)),
            Words<(XonStatGamePlayerRow P, int Place)>("Deaths", 78f, r => XonStatFormat.Count(r.P.Deaths)),
            Words<(XonStatGamePlayerRow P, int Place)>("K/D", 70f, r => XonStatFormat.KdRatio(r.P.Kills, r.P.Deaths)),
            accuracy ? Words<(XonStatGamePlayerRow P, int Place)>("Accuracy", 92f, r => XonStatFormat.Accuracy(XonStatFormat.Accuracy(r.P))) : null,
            elo ? Words<(XonStatGamePlayerRow P, int Place)>("Elo", 72f, r => XonStatFormat.Rating(r.P.EloBefore)) : null,
            delta ? Words<(XonStatGamePlayerRow P, int Place)>("+/-", 76f, r => XonStatFormat.EloDelta(r.P.EloDelta), ink: r => XonStatFormat.EloDeltaSign(r.P.EloDelta) switch { > 0 => Vx.Green, < 0 => Vx.Red, _ => Vx.Muted }) : null,
            Words<(XonStatGamePlayerRow P, int Place)>("Alive", 92f, r => XonStatFormat.Duration(r.P.AliveTimeSeconds), ink: _ => Vx.Muted)));
        Add(panel);
    }

    private static Control TeamBanner(XonStatGameTeamScore t)
    {
        Color ink = TeamInk(t.Team);
        string name = Localization.Tr(t.TeamName.Length > 0 ? t.TeamName : XonStatText.TeamDisplayName(t.Team)), score = XonStatFormat.Count(t.Score);
        string detail = t.Caps is { } caps ? $"{caps} {Localization.Tr("captures")}" : t.Rounds is { } rounds ? $"{rounds} {Localization.Tr("rounds")}" : "";
        var c = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(64f)), SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        c.Draw += () =>
        {
            Vx.Cut(c.GetCanvasItem(), new Rect2(Vector2.Zero, c.Size), Vx.A(ink, 0.18f), Vx.F(12f));
            c.DrawRect(new Rect2(0f, 0f, Vx.F(5f), c.Size.Y), ink);
            float cy = c.Size.Y * 0.5f, x = Vx.F(20f), sw = Vx.Width(score, Vx.Face.Display, 32f);
            x += Vx.Text(c, x, cy, name, Vx.Face.Display, 21f, ink, Mathf.Max(0f, c.Size.X - x - sw - Vx.F(32f))) + Vx.F(12f);
            Vx.Text(c, x, cy, detail, Vx.Face.Medium, 18f, Vx.ChipText, Mathf.Max(0f, c.Size.X - x - sw - Vx.F(32f)));
            Vx.Text(c, c.Size.X - sw - Vx.F(20f), cy, score, Vx.Face.Display, 32f, Vx.Frost);
        };
        return c;
    }

    // ----------------------------------------------------------------------------------------- nothing yet

    private void Welcome(XonStatAbsence why)
    {
        bool noKey = why == XonStatAbsence.NoIdentity;
        var card = new VxPanel(noKey ? "Your matches, recorded" : "No matches recorded yet", null, 14f, Vx.Side, pad: 28f);
        card.Body.AddChild(Vx.T(noKey
            ? "Xonotic servers recognize you by a key kept on this computer, and XonStat files your matches under it. Create a key, or import the one you already use in Xonotic to see its record here."
            : "XonStat does not know this key yet. Play a match on a Xonotic server that reports to XonStat and it will appear here. If you have played before, import the key you used then.",
            Vx.Face.Body, 19f, Vx.ChipText, wrap: true));
        card.Body.AddChild(Vx.Row(12f,
            noKey ? new VxButton("Generate key", VxButton.Kind.Primary, 2, GenerateKey) : null,
            new VxButton("Import key", VxButton.Kind.Plain, 2, () => { Say(""); ShowImport(true); }),
            new VxButton("Find players", VxButton.Kind.Plain, 2, () => Go(() => { _state.SwitchTab(XonStatTab.Players); return true; })),
            new VxButton("See rankings", VxButton.Kind.Plain, 2, () => Go(() => { _state.SwitchTab(XonStatTab.Rankings); return true; }))));
        Add(card);
    }
}
