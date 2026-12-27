using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;
using Face = VortexArena.Game.Menu.Vortex.Vx.Face;

namespace VortexArena.Game.Hud;

/// <summary>
/// The vote for the next map (or mode) after a match, HUD panel <c>mapvote</c>: a card with a picture for each map, and
/// buttons for "again", "random" and "don't care". It takes the place of QC's <c>MapVote_Draw</c> and answers the same
/// keys. The server decides everything on it (<see cref="MapVoteBallot"/>); where things stand and what the words say
/// comes from <see cref="MapVoteBoard"/> and <see cref="MapVoteText"/>.
/// </summary>
public partial class MapVotePanel : HudPanel
{
    /// <summary>How one choice is shown: its name, a line about it, its picture, and the mode's name and icon.</summary>
    public readonly record struct Look(string Title, string Text = "", string Picture = "", string Mode = "", Texture2D? ModeIcon = null);

    private MapVoteBallot _ballot = MapVoteBallot.None;
    private IReadOnlyList<Look> _looks = [];
    private MapVoteBoard? _board;
    private Vector2 _boardFor;
    private int _boardChoices = -1;

    /// <summary>The server's clock, which the ballot's times are on.</summary>
    public double Now { get; set; }

    /// <summary>The choice under the pointer or the arrow keys, or -1.</summary>
    public int Selection { get; private set; } = -1;

    /// <summary>What just ended, for the line under the title.</summary>
    public string Result { get; set; } = "";

    /// <summary>The name of a player by network id, for the voters on a card.</summary>
    public Func<int, string>? NameOf { get; set; }

    /// <summary>Sends a choice (by its place on the ballot) to the server.</summary>
    public Action<int>? CastChoice { get; set; }

    private double _clock, _decidedAt, _shownAt;
    private float _longest;
    private int _second = -1, _runoff = -1, _firstDigit;
    private bool _moving;
    private float[] _fill = [];
    private float _u = 1f;

    public override bool IsDynamic => true;
    public override bool HasVisibleContent => Visible;
    public override bool NeedsRedraw() => false;        // DriveFrame asks when something on it changed

    /// <summary>QC <c>MapVote_Draw_Export</c>: how thick the border around the own vote and the selected card is.</summary>
    public static void RegisterDefaults(CvarService c) =>
        c.Register("hud_panel_mapvote_highlight_border", "1", VortexArena.Common.Services.CvarFlags.Save);

    private float Border()
    {
        float b = GlobalF("hud_panel_mapvote_highlight_border", 1f);
        return float.IsFinite(b) && b > 0f ? Mathf.Clamp(Mathf.Round(b * _u * 1.6f), 1f, 32f) : 0f;
    }

    /// <summary>Put a ballot on the panel. <paramref name="looks"/> has one entry for each of its choices.</summary>
    public void Show(MapVoteBallot ballot, IReadOnlyList<Look> looks)
    {
        if (!ReferenceEquals(ballot, _ballot))
        {
            bool fresh = !_ballot.Showing || !SameChoices(_ballot, ballot);
            if (fresh)
            {
                Selection = -1;
                _firstDigit = 0;
                _fill = new float[ballot.Choices.Count];
                _shownAt = _clock;
            }
            if (fresh || ballot.EndTime != _ballot.EndTime || ballot.Phase != _ballot.Phase) _longest = 0f;
            if (ballot.Phase == MapVotePhase.Decided && (fresh || _ballot.Phase != MapVotePhase.Decided)) _decidedAt = _clock;
            _ballot = ballot;
            if (!MapVoteBoard.Open(ballot, Selection)) Selection = -1;
            QueueRedraw();
        }
        if (!ReferenceEquals(looks, _looks)) { _looks = looks; QueueRedraw(); }
        if (!Visible) { Visible = true; QueueRedraw(); }
    }

    public void Clear()
    {
        Visible = false;
        _ballot = MapVoteBallot.None;
        _looks = [];
        _board = null;
        Selection = -1;
    }

    private static bool SameChoices(MapVoteBallot a, MapVoteBallot b)
    {
        if (a.Gametype != b.Gametype || a.Choices.Count != b.Choices.Count) return false;
        for (int i = 0; i < a.Choices.Count; i++)
        {
            MapVoteChoice x = a.Choices[i], y = b.Choices[i];
            // The name of "random" is filled in when it is drawn.
            if (x.Kind != y.Kind || (x.Kind != MapVoteKind.Random && x.Name != y.Name)) return false;
        }
        return true;
    }

    public override void DriveFrame(double delta)
    {
        if (double.IsFinite(delta) && delta > 0.0) _clock += delta;
        if (!Visible || !_ballot.Showing) return;

        float left = Left();
        _longest = Mathf.Max(_longest, left);
        bool moving = _clock - _decidedAt < 0.8 && _ballot.Phase == MapVotePhase.Decided || _clock - _shownAt < 0.3;
        for (int i = 0; i < _fill.Length && i < _ballot.Choices.Count; i++)
        {
            float to = MapVoteBoard.Fill(_ballot, i);
            if (Mathf.Abs(_fill[i] - to) < 0.002f) { _fill[i] = to; continue; }
            _fill[i] = Mathf.Lerp(_fill[i], to, 1f - Mathf.Exp(-10f * (float)Math.Clamp(delta, 0.0, 0.1)));
            moving = true;
        }
        // The ring moves in steps too small to see, eight in a second; the rest changes with the seconds.
        int second = (int)(left * 8f), runoff = VoteBoard.Seconds(_ballot.ReduceTime, (float)Now);
        if (moving || _moving || second != _second || runoff != _runoff) QueueRedraw();
        (_moving, _second, _runoff) = (moving, second, runoff);
    }

    private float Left() => _ballot.EndTime > 0f && double.IsFinite(Now) ? Mathf.Max(0f, _ballot.EndTime - (float)Now) : 0f;

    private MapVoteBoard Board()
    {
        if (_board is null || _boardFor != Size2 || _boardChoices != _ballot.Choices.Count)
        {
            _board = new MapVoteBoard(_ballot.Choices, Size2.X, Size2.Y);
            _boardFor = Size2;
            _boardChoices = _ballot.Choices.Count;
        }
        return _board;
    }

    // ---------------------------------------------------------------------------------------------- drawing

    private float Px(float units) => Mathf.Round(units * _u);
    // The kit sizes text in the menu's units; this screen has a scale of its own.
    private float Wide(string text, Face face, float units) => Vx.Width(text, face, units * _u / Vx.S);
    private float Put(float x, float cy, string text, Face face, float units, Color color, float room = -1f, int align = -1) =>
        Vx.Text(this, x, cy, text, face, units * _u / Vx.S, color, room, align);

    private static Rect2 R(BoardRect r) => new(Mathf.Round(r.X), Mathf.Round(r.Y), Mathf.Round(r.W), Mathf.Round(r.H));

    protected override void DrawPanel()
    {
        if (!_ballot.Showing || _ballot.Choices.Count == 0) return;
        MapVoteBoard board = Board();
        _u = board.Unit;
        bool decided = _ballot.Phase == MapVotePhase.Decided && _ballot.Winner >= 0;
        float reveal = decided ? Mathf.SmoothStep(0f, 1f, Mathf.Clamp((float)(_clock - _decidedAt) / 0.6f, 0f, 1f)) : 0f;

        DrawRect(new Rect2(Vector2.Zero, Size2), Vx.A(Vx.Ink, 0.62f));
        DrawRect(R(board.Sheet), Vx.A(Vx.Solid, 0.82f));
        DrawHeading(R(board.Heading));
        for (int i = 0; i < _ballot.Choices.Count; i++)
        {
            if (decided && i == _ballot.Winner && reveal >= 1f) continue;
            float alpha = decided && i != _ballot.Winner ? 1f - 0.8f * reveal : 1f;
            Rect2 place = R(board.Place(i));
            if (_ballot.Choices[i].Kind == MapVoteKind.Map) DrawCard(i, place, alpha); else DrawButton(i, place, alpha);
        }
        if (decided) DrawWinner(board, reveal);
    }

    private void DrawHeading(Rect2 r)
    {
        Tr(MapVoteText.Title(_ballot, _ballot.Turn > 0 ? Localization.Tr(Teams.Name(_ballot.Turn)) : ""), out string title);
        Tr(MapVoteText.Rule(_ballot), out string rule);
        Tr(MapVoteText.Turnout(_ballot), out string turnout);
        Tr(MapVoteText.Runoff(_ballot, (float)Now), out string runoff);
        float cy = r.Position.Y + r.Size.Y * 0.40f, right = r.End.X;
        float left = Left();
        if (_ballot.EndTime > 0f && _ballot.Phase != MapVotePhase.Decided)
        {
            float d = Px(58);
            DrawRing(new Vector2(right - d * 0.5f, cy), d * 0.5f, left);
            right -= d + Px(14);
        }
        float notes = Mathf.Max(Wide(turnout, Face.Bold, 16f), Wide(runoff, Face.Medium, 16f));
        if (notes > 0f)
        {
            bool both = turnout.Length > 0 && runoff.Length > 0;
            if (turnout.Length > 0) Put(right - notes, cy - (both ? Px(10) : 0f), turnout, Face.Bold, 16f, Vx.White, notes + 1f, 1);
            if (runoff.Length > 0) Put(right - notes, cy + (both ? Px(10) : 0f), runoff, Face.Medium, 16f, Vx.Amber, notes + 1f, 1);
            right -= notes + Px(18);
        }
        string below = rule.Length > 0 ? rule : Result;
        float room = Mathf.Max(0f, right - r.Position.X);
        Color accent = _ballot.Phase == MapVotePhase.Ban ? TeamInk(_ballot.Turn) : Vx.Blue;
        Put(r.Position.X, cy - (below.Length > 0 ? Px(14) : 0f), title, Face.Display, 27f, Vx.White, room);
        if (below.Length == 0) return;
        float s = Px(8);
        DrawRect(new Rect2(r.Position.X, Mathf.Round(cy + Px(18) - s * 0.5f), s, s), accent);
        Put(r.Position.X + s + Px(9), cy + Px(18), below, Face.Semi, 17f, Vx.ChipText, room - s - Px(9));
    }

    private static void Tr(MapVoteLine line, out string text) => text = line.Text.Length == 0 ? "" : line.Fill(Localization.Tr);

    private void DrawRing(Vector2 centre, float radius, float left)
    {
        float w = Mathf.Max(2f, Px(4));
        Color c = left <= 5f ? Vx.Red : Vx.Blue;
        DrawArc(centre, radius - w * 0.5f, 0f, Mathf.Tau, 48, Vx.Light(0.2f), w, true);
        float part = MapVoteBoard.Ring(left, _longest);
        if (part > 0.001f) DrawArc(centre, radius - w * 0.5f, -Mathf.Pi * 0.5f, -Mathf.Pi * 0.5f + Mathf.Tau * part, 48, c, w, true);
        Put(centre.X - radius, centre.Y, Mathf.CeilToInt(left).ToString(System.Globalization.CultureInfo.InvariantCulture), Face.Display, 19f, Vx.White, radius * 2f, 0);
    }

    private static Color TeamInk(int team) => team switch
    {
        Teams.Red => Vx.Red,
        Teams.Blue => Vx.BlueTeam,
        Teams.Yellow => Vx.Amber,
        Teams.Pink => new Color("ff7ac8"),
        _ => Vx.Blue,
    };

    private Look LookOf(int i) => i < _looks.Count ? _looks[i] : new Look(_ballot.Choices[i].Name);

    private void DrawCard(int i, Rect2 r, float alpha)
    {
        MapVoteChoice c = _ballot.Choices[i];
        Look look = LookOf(i);
        bool gone = c.State != MapVoteChoiceState.Open, own = _ballot.Own == i, hot = Selection == i;
        if (gone) alpha *= 0.32f;
        float bar = Mathf.Min(Px(46), Mathf.Round(r.Size.Y * 0.36f)), cut = Px(12);
        var picture = new Rect2(r.Position, new Vector2(r.Size.X, r.Size.Y - bar));
        var name = new Rect2(r.Position.X, r.End.Y - bar, r.Size.X, bar);
        DrawPicture(look, picture, alpha);

        float top = r.Position.Y + Px(23);
        KeyCap(r.Position.X + Px(9), top, MapVoteBoard.KeyOf(i), alpha);
        float right = r.End.X - Px(8);
        if (gone) right -= Chip(right, top, Localization.Tr(c.State == MapVoteChoiceState.Banned ? "Banned" : "Out"), null, Vx.Red, 1f) + Px(5);
        // In a mode vote the card itself is the mode.
        if (look.Mode.Length > 0 && !_ballot.Gametype) right -= Chip(right, top, look.Mode, look.ModeIcon, Vx.Frost, alpha) + Px(5);
        if (c.Suggester.Length > 0 && right - r.Position.X > Px(170))
            Chip(right, top, string.Format(Localization.Tr("Suggested by {0}"), HudText.Strip(c.Suggester)), null, Vx.ChipText, alpha, right - r.Position.X - Px(50));

        string voters = Voters(c);
        if (voters.Length > 0 && picture.Size.Y > Px(76)) ChipLeft(r.Position.X + Px(8), picture.End.Y - Px(16), voters, alpha, r.Size.X - Px(16));
        else if (look.Text.Length > 0 && _ballot.Detail && picture.Size.Y > Px(70)) ChipLeft(r.Position.X + Px(8), picture.End.Y - Px(16), look.Text, alpha, r.Size.X - Px(16));

        DrawBar(i, name, look.Title, alpha, cut, 23f);
        DrawFrame(r, own, hot, alpha);
    }

    private void DrawPicture(Look look, Rect2 r, float alpha)
    {
        var tint = new Color(1f, 1f, 1f, alpha);
        if (_ballot.Gametype)
        {
            Texture2D? gtex = look.Picture.Length > 0 ? TextureCache.Get(look.Picture) : null;
            DrawRect(r, new Color(Vx.Side, alpha));
            Texture2D? icon = look.ModeIcon ?? gtex;
            if (icon is null || icon.GetWidth() == 0) return;
            float k = r.Size.Y * 0.62f / Mathf.Max(icon.GetWidth(), icon.GetHeight());
            var size = new Vector2(icon.GetWidth() * k, icon.GetHeight() * k);
            DrawTextureRect(icon, new Rect2((r.Position + (r.Size - size) * 0.5f).Round(), size), false,
                look.ModeIcon is null ? tint : Vx.A(Vx.Blue, alpha));
            return;
        }
        if (look.Picture.Length > 0 && Common.Menu.MapPreviewPaths.IsWide(look.Picture))
        {
            // A ballot of 1080p pictures decoded in one frame would freeze it, so these come in from other threads.
            Texture2D? wide = Menu.Vortex.Vx.LaterSmall(look.Picture);
            if (wide is null)
            {
                Menu.Vortex.Vx.LoadNextPictureKey();
                DrawRect(r, new Color(Vx.Side, alpha));
                QueueRedraw();
                return;
            }
            VxPaint.Cover(this, wide, r, tint);
            return;
        }
        Texture2D? tex = look.Picture.Length > 0 ? TextureCache.Get(look.Picture) : null;
        VxPaint.Cover(this, tex ?? MenuSkin.SkinImage("nopreview_map"), r, tint);
    }

    private void DrawBar(int i, Rect2 r, string title, float alpha, float cut, float size)
    {
        MapVoteChoice c = _ballot.Choices[i];
        bool own = _ballot.Own == i, leads = MapVoteBoard.Leads(_ballot, i);
        Vx.Cut(GetCanvasItem(), r, own ? Vx.A(Vx.White, alpha) : Vx.A(new Color(Vx.Side, 0.96f), alpha), cut);
        float fill = i < _fill.Length ? Mathf.Round(r.Size.X * _fill[i]) : 0f;
        if (fill >= 1f)
        {
            Color ink = own ? Vx.Blue.Lerp(Vx.White, 0.4f) : Vx.A(Vx.Blue, 0.42f);
            // A full bar has the card's cut corner too.
            if (fill > r.Size.X - cut) Vx.Cut(GetCanvasItem(), r, Vx.A(ink, alpha), cut);
            else DrawRect(new Rect2(r.Position, new Vector2(fill, r.Size.Y)), Vx.A(ink, alpha));
        }
        float cy = r.Position.Y + r.Size.Y * 0.5f, x = r.Position.X + Px(12), right = r.End.X - Px(16);
        Color text = Vx.A(own ? Vx.Ink : Vx.White, alpha);
        if (_ballot.Detail || c.Votes > 0)
        {
            string count = Count(c);
            float w = Wide(count, Face.Display, size + 2f);
            Put(right - w, cy, count, Face.Display, size + 2f, leads && !own ? Vx.A(Vx.Cyan, alpha) : text);
            right -= w + Px(10);
        }
        string mine = own ? "✓ " + Localization.Tr(_ballot.Phase == MapVotePhase.Ban ? "Your ban" : "Your vote") : "";
        float room = Mathf.Max(0f, right - x), mineW = mine.Length > 0 ? Wide(mine, Face.Bold, 16f) + Px(12) : 0f;
        if (mineW > room * 0.6f) mineW = 0f;
        float drawn = Put(x, cy, title, Face.Display, size, text, room - mineW);
        if (mineW > 0f) Put(x + drawn + Px(12), cy, mine, Face.Bold, 16f, text);
    }

    // With weighted votes the total is what decides, so that is what the card shows.
    private string Count(MapVoteChoice c) => _ballot.Style == MapVoteStyle.Weighted && _ballot.Phase != MapVotePhase.Ban && c.Kind != MapVoteKind.Abstain
        ? c.Weight.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
        : c.Votes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void DrawFrame(Rect2 r, bool own, bool hot, float alpha)
    {
        float b = Border();
        if (b <= 0f || (!own && !hot)) return;
        DrawRect(r.Grow(b * 0.5f), Vx.A(hot ? Vx.White : Vx.Blue, alpha), false, b);
    }

    private void DrawButton(int i, Rect2 r, float alpha)
    {
        MapVoteChoice c = _ballot.Choices[i];
        bool own = _ballot.Own == i, hot = Selection == i, open = MapVoteBoard.Open(_ballot, i) || own || _ballot.Phase == MapVotePhase.Decided;
        if (!open) alpha *= 0.4f;
        Vx.Cut(GetCanvasItem(), r, Vx.A(own ? Vx.White : Vx.Light(hot ? 0.26f : 0.15f), alpha), Px(10));
        float fill = i < _fill.Length ? Mathf.Round((r.Size.X - Px(10)) * _fill[i]) : 0f;
        if (fill >= 1f) DrawRect(new Rect2(r.Position, new Vector2(fill, r.Size.Y)), Vx.A(own ? Vx.Blue.Lerp(Vx.White, 0.4f) : Vx.A(Vx.Blue, 0.42f), alpha));
        string label = (own ? "✓ " : "") + LookOf(i).Title, count = _ballot.Detail ? Count(c) : "";
        float cap = CapWidth(MapVoteBoard.KeyOf(i)), countW = Wide(count, Face.Bold, 17f), gaps = Px(9) * (count.Length > 0 ? 2f : 1f);
        float room = r.Size.X - Px(24) - cap - countW - gaps, labelW = Mathf.Min(room, Wide(label, Face.Semi, 17f));
        float x = r.Position.X + (r.Size.X - cap - labelW - countW - gaps) * 0.5f, cy = r.Position.Y + r.Size.Y * 0.5f;
        Color text = Vx.A(own ? Vx.Ink : Vx.White, alpha);
        KeyCap(x, cy, MapVoteBoard.KeyOf(i), alpha, own);
        Put(x + cap + Px(9), cy, label, Face.Semi, 17f, text, labelW + 1f);
        if (count.Length > 0) Put(x + cap + Px(9) + labelW + Px(9), cy, count, Face.Bold, 17f, text);
        DrawFrame(r, own, hot, alpha);
    }

    /// <summary>The winner grows from its place to the middle, picture and all.</summary>
    private void DrawWinner(MapVoteBoard board, float reveal)
    {
        int i = _ballot.Winner;
        Look look = LookOf(i);
        Rect2 from = R(board.Place(i)), sheet = R(board.Sheet);
        float w = sheet.Size.X * 0.78f, h = Mathf.Min(w * 0.62f, sheet.Size.Y * 0.62f);
        var to = new Rect2(sheet.Position + (sheet.Size - new Vector2(w, h)) * 0.5f, new Vector2(w, h));
        var r = new Rect2(from.Position.Lerp(to.Position, reveal).Round(), from.Size.Lerp(to.Size, reveal).Round());
        float bar = Mathf.Min(Px(62), r.Size.Y * 0.5f);
        DrawPicture(look, new Rect2(r.Position, new Vector2(r.Size.X, r.Size.Y - bar)), 1f);
        if (look.Mode.Length > 0 && !_ballot.Gametype) Chip(r.End.X - Px(10), r.Position.Y + Px(24), look.Mode, look.ModeIcon, Vx.Frost, 1f);
        var name = new Rect2(r.Position.X, r.End.Y - bar, r.Size.X, bar);
        Vx.Cut(GetCanvasItem(), name, Vx.Blue, Px(14));
        Put(name.Position.X + Px(18), name.GetCenter().Y, look.Title, Face.Display, 29f, Vx.OnBlue, name.Size.X - Px(36));
        DrawRect(r.Grow(1f), Vx.Blue, false, Mathf.Max(1f, Px(2)));
    }

    private string Voters(MapVoteChoice c)
    {
        if (c.Voters.Count == 0 || NameOf is null) return "";
        const int most = 3;
        var names = new List<string>();
        foreach (int id in c.Voters)
        {
            string name = HudText.Strip(NameOf(id)).Trim();
            if (name.Length > 0 && names.Count < most) names.Add(name);
        }
        int more = c.Voters.Count - names.Count;
        string list = string.Join(", ", names);
        return more <= 0 || names.Count == 0 ? list : $"{list} +{more}";
    }

    private float CapWidth(string key) => Mathf.Max(Px(27), Wide(key, Face.Semi, 17f) + Px(14));

    private void KeyCap(float x, float cy, string key, float alpha, bool onLight = false)
    {
        float w = CapWidth(key), h = Px(27);
        var r = new Rect2(Mathf.Round(x), Mathf.Round(cy - h * 0.5f), w, h);
        if (!onLight) DrawRect(r, Vx.A(new Color(Vx.Ink, 0.72f), alpha));
        DrawRect(r.Grow(-0.5f), Vx.A(onLight ? Vx.MutedInk : Vx.White, alpha * 0.85f), false, Mathf.Max(1f, Px(1.4f)));
        Put(r.Position.X, cy, key, Face.Semi, 17f, Vx.A(onLight ? Vx.Ink : Vx.White, alpha), w, 0);
    }

    /// <summary>A small dark tag that ends at <paramref name="right"/>. Returns its width.</summary>
    private float Chip(float right, float cy, string text, Texture2D? icon, Color ink, float alpha, float most = float.MaxValue)
    {
        float pad = Px(8), s = icon is null ? 0f : Px(18), between = icon is null ? 0f : Px(6), h = Px(27);
        float textW = Mathf.Min(Wide(text, Face.Semi, 15.5f), most - pad * 2f - s - between);
        if (textW <= 0f) return 0f;
        float w = textW + pad * 2f + s + between, x = Mathf.Round(right - w);
        DrawRect(new Rect2(x, Mathf.Round(cy - h * 0.5f), w, h), Vx.A(new Color(Vx.Ink, 0.78f), alpha));
        if (icon is not null && icon.GetWidth() > 0)
        {
            float k = s / Mathf.Max(icon.GetWidth(), icon.GetHeight());
            var size = new Vector2(icon.GetWidth() * k, icon.GetHeight() * k);
            DrawTextureRect(icon, new Rect2(new Vector2(x + pad + (s - size.X) * 0.5f, cy - size.Y * 0.5f).Round(), size), false, Vx.A(ink, alpha));
        }
        Put(x + pad + s + between, cy, text, Face.Semi, 15.5f, Vx.A(ink, alpha), textW + 1f);
        return w;
    }

    private void ChipLeft(float x, float cy, string text, float alpha, float most)
    {
        float w = Mathf.Min(Wide(text, Face.Semi, 14.5f) + Px(14), most), h = Px(22);
        DrawRect(new Rect2(x, Mathf.Round(cy - h * 0.5f), w, h), Vx.A(new Color(Vx.Ink, 0.72f), alpha));
        Put(x + Px(7), cy, text, Face.Semi, 14.5f, Vx.A(Vx.ChipText, alpha), w - Px(14) + 1f);
    }

    // ------------------------------------------------------------------------------------------------ input

    private void Choose(int choice)
    {
        if (MapVoteBoard.Open(_ballot, choice)) CastChoice?.Invoke(choice);
    }

    private void Select(int choice)
    {
        if (choice == Selection) return;
        Selection = choice;
        QueueRedraw();
    }

    /// <summary>
    /// QC <c>MapVote_InputEvent</c>: arrows move the selection, Enter and Space vote for it, a number votes at once, and
    /// Ctrl with two digits reaches the choices after the tenth. True when the key was for the vote.
    /// </summary>
    public bool HandleVoteKey(Key key, bool ctrl)
    {
        if (!Visible || !_ballot.Showing) return false;
        if (_ballot.Phase == MapVotePhase.Decided) return true;     // nothing more to choose, but the keys stay ours
        switch (key)
        {
            case Key.Right: Select(Board().Move(_ballot, Selection, 1, 0)); return true;
            case Key.Left: Select(Board().Move(_ballot, Selection, -1, 0)); return true;
            case Key.Down: Select(Board().Move(_ballot, Selection, 0, 1)); return true;
            case Key.Up: Select(Board().Move(_ballot, Selection, 0, -1)); return true;
            case Key.Enter or Key.KpEnter or Key.Space: Choose(Selection); return true;
        }
        int digit = key switch
        {
            >= Key.Key0 and <= Key.Key9 => (int)(key - Key.Key0),
            >= Key.Kp0 and <= Key.Kp9 => (int)(key - Key.Kp0),
            _ => -1,
        };
        if (digit < 0) return false;
        int number = digit == 0 ? 10 : digit;
        if (ctrl)
        {
            if (_firstDigit == 0) { _firstDigit = digit; return true; }
            number = _firstDigit * 10 + digit;
            _firstDigit = 0;
        }
        Choose(number - 1);
        return true;
    }

    /// <summary>A left click in panel coordinates: votes for what is under it.</summary>
    public bool HandleVoteClick(Vector2 at)
    {
        if (!Visible || !_ballot.Showing || _ballot.Phase == MapVotePhase.Decided) return false;
        int hit = Board().At(at.X, at.Y);
        if (!MapVoteBoard.Open(_ballot, hit)) return false;
        Select(hit);
        Choose(hit);
        return true;
    }

    /// <summary>The pointer moves the selection without voting.</summary>
    public void HandleVoteHover(Vector2 at)
    {
        if (!Visible || !_ballot.Showing || _ballot.Phase == MapVotePhase.Decided) return;
        int hit = Board().At(at.X, at.Y);
        Select(MapVoteBoard.Open(_ballot, hit) ? hit : -1);
    }
}
