using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// "Call a vote", over the quick menu: the server's own board of tiles in two columns, a picker for the tiles that ask for
/// a map, a mode, a player, a team or a number, and above them the vote that is running, which can be answered from here.
/// What is on the board and what it may do is the server's (<see cref="VoteMenu"/>); where it stands is <see cref="VoteBoard"/>'s.
/// </summary>
public sealed partial class VxVoteBoard : VxPanel
{
    private enum Step { Board, Pick, Confirm }

    private const float TwoColumns = 1040f, OneColumn = 620f, Gutter = 16f, TileGap = 8f;
    private const double LookEvery = 0.2;

    private readonly IVoteSource _source;
    private readonly Action _close, _called;
    private readonly float _room;               // height left for the tiles, in design units
    private VoteMenu _menu;
    private VoteMenuState? _state;
    private VoteStatus _vote;
    private VoteBoard _board = null!;
    private Step _step;
    private VoteTile? _tile;
    private int _index = -1;
    private string _value = "", _picked = "", _find = "";
    private float _number;
    private IReadOnlyList<VotePlayer> _players = [];
    private double _look;

    private readonly VxItem _head, _hints;
    private readonly VoteBannerBox _banner;
    private readonly VBoxContainer _content = Vx.Col(0f);
    private readonly VxButton _back;
    private readonly Dictionary<int, VxItem> _tiles = new();
    private readonly List<(VxItem Item, string Map, string Search)> _maps = new();
    private Control? _first;

    /// <param name="window">The window's size in pixels.</param>
    /// <param name="close">Leave the board.</param>
    /// <param name="called">A vote was asked for: back to the match, where it is shown.</param>
    public VxVoteBoard(IVoteSource source, Vector2 window, Action close, Action called) : base(gap: 0f, fill: Vx.Solid, corner: 18f, pad: 0f)
    {
        _source = source;
        _close = close;
        _called = called;
        _menu = source.Menu;
        _state = source.State;
        _vote = source.Vote;
        // The heading, the banner and the line at the bottom keep their place in a low window; the tiles scroll.
        _room = Mathf.Max(200f, window.Y / Vx.S - 330f);

        _banner = new VoteBannerBox(Answer) { Visible = _vote.Active };
        _banner.Set(_vote, source.Now);
        _head = new VxItem(0f, 72f, PaintHead) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore };
        _hints = new VxItem(0f, 44f, PaintHints) { FocusMode = FocusModeEnum.None, MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _back = new VxButton("Close", VxButton.Kind.Plain, 3, () => { if (!Back()) _close(); }, 120f);
        Body.AddChild(_head);
        Body.AddChild(_banner);
        Body.AddChild(Vx.Pad(_content, 24f, 14f, 24f, 18f));
        Body.AddChild(Vx.Rule());
        Body.AddChild(Vx.Pad(Vx.Row(16f, _hints, _back), 24f, 8f, 24f, 10f));
    }

    public override void _Ready() => ShowBoard(focus: true);

    /// <summary>One step back. False when this is the board already.</summary>
    public bool Back()
    {
        switch (_step)
        {
            case Step.Confirm when _tile is { Input: not VoteInput.None } tile: Pick(tile, _index); return true;
            case Step.Confirm or Step.Pick: ShowBoard(focus: true); return true;
            default: return false;
        }
    }

    private void Answer(string choice)
    {
        _source.Answer(choice);
        _look = LookEvery;
    }

    public override void _Input(InputEvent e)
    {
        if (!IsVisibleInTree() || !_vote.Active || VortexArena.Game.Console.ConsoleState.IsOpen
            || e is not InputEventKey { Pressed: true, Echo: false } key) return;
        string? choice = key.Keycode switch { Godot.Key.F1 => "yes", Godot.Key.F2 => "no", Godot.Key.F3 => "abstain", _ => null };
        if (choice is null) return;
        GetViewport().SetInputAsHandled();
        MenuSounds.Click();
        Answer(choice);
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree()) return;
        using var _ = Prof.Sample("vortexmenu");
        if (_maps.Count > 0 && Vx.LoadNextPicture())
            foreach (var (item, _, _) in _maps) if (item.Visible) item.QueueRedraw();
        if ((_look += delta) < LookEvery) return;
        _look = 0;
        Look();
    }

    /// <summary>Take in what the server has said since.</summary>
    private void Look()
    {
        VoteStatus vote = _source.Vote;
        _banner.Set(vote, _source.Now);
        if (_banner.Visible != vote.Active)
        {
            bool had = GetViewport().GuiGetFocusOwner() is { } focused && _banner.IsAncestorOf(focused);
            _banner.Visible = vote.Active;
            if (had) Focus(_first);
        }
        _vote = vote;

        VoteMenu menu = _source.Menu;
        VoteMenuState? state = _source.State;
        bool other = !ReferenceEquals(menu, _menu), hidden = !other && !SameShown(state, _state);
        _menu = menu;
        _state = state;
        // A new menu may not have the tile that was being filled in, so it starts again from the board.
        if (other || (hidden && _step == Step.Board)) { ShowBoard(focus: true); return; }
        if (_step == Step.Board) MarkTiles();
        else if (_step == Step.Pick && _tile?.Input == VoteInput.Player && !_source.Players.SequenceEqual(_players)) Pick(_tile, _index);
    }

    private static bool SameShown(VoteMenuState? a, VoteMenuState? b)
    {
        int n = Math.Max(a?.Tiles.Count ?? 0, b?.Tiles.Count ?? 0);
        for (int i = 0; i < n; i++)
            if (Hidden(a, i) != Hidden(b, i)) return false;
        return true;
        static bool Hidden(VoteMenuState? s, int i) => s is not null && i < s.Tiles.Count && s.Tiles[i].Status == VoteTileStatus.Hidden;
    }

    private void Clear(Step step)
    {
        _step = step;
        _tiles.Clear();
        _maps.Clear();
        _first = null;
        foreach (Node n in _content.GetChildren()) { _content.RemoveChild(n); n.QueueFree(); }
        _back.Caption = Localization.Tr(step == Step.Board ? "Close" : "Back");
        _head.QueueRedraw();
        _hints.QueueRedraw();
    }

    private void Focus(Control? to)
    {
        if (to is not null) Callable.From(() => { if (IsInstanceValid(to) && to.IsVisibleInTree()) to.GrabFocus(); }).CallDeferred();
    }

    // ----------------------------------------------------------------------------------------------- the board

    private void ShowBoard(bool focus)
    {
        int before = _index;
        Clear(Step.Board);
        _tile = null;
        _value = _picked = _find = "";
        _board = new VoteBoard(_menu, _state);
        CustomMinimumSize = new Vector2(Vx.F(_board.Columns.Count > 1 ? TwoColumns : OneColumn), 0f);
        if (_board.Columns.Count == 0)
        {
            _content.AddChild(Vx.Pad(Vx.T("This server has nothing to vote for.", Vx.Face.Semi, 20f, Vx.Muted), 0f, 20f, 0f, 20f));
            _first = _back;
            if (focus) Focus(_back);
            return;
        }
        HBoxContainer columns = Vx.Row(Gutter);
        float tallest = 0f;
        foreach (IReadOnlyList<VoteBoard.Section> column in _board.Columns)
        {
            VBoxContainer col = Vx.Col(0f);
            col.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            col.SizeFlagsStretchRatio = 1f;
            float high = 0f;
            foreach (VoteBoard.Section section in column)
            {
                Label heading = Vx.T(section.Label, Vx.Face.Display, 19f, Vx.Frost);
                heading.CustomMinimumSize = new Vector2(0f, Vx.F(VoteBoard.HeadingHigh));
                heading.VerticalAlignment = VerticalAlignment.Center;
                col.AddChild(heading);
                foreach (VoteBoard.Slot slot in section.Slots)
                {
                    VxItem tile = Tile(slot);
                    _tiles[slot.Index] = tile;
                    col.AddChild(tile);
                    col.AddChild(Vx.Gap(h: TileGap));
                }
                col.AddChild(Vx.Gap(h: VoteBoard.SectionGap));
                high += VoteBoard.High(section);
            }
            tallest = Mathf.Max(tallest, high);
            columns.AddChild(col);
        }
        ScrollContainer scroll = Vx.Scroll(columns);
        scroll.CustomMinimumSize = new Vector2(0f, Vx.F(Mathf.Min(tallest, _room)));
        _content.AddChild(scroll);
        foreach ((int index, VxItem tile) in _tiles)
        {
            Lead(tile, index, 0, -1, (t, p) => t.FocusNeighborTop = p);
            Lead(tile, index, 0, 1, (t, p) => t.FocusNeighborBottom = p);
            Lead(tile, index, -1, 0, (t, p) => t.FocusNeighborLeft = p);
            Lead(tile, index, 1, 0, (t, p) => t.FocusNeighborRight = p);
        }
        MarkTiles();
        _first = _tiles.TryGetValue(before, out VxItem? had) ? had : _tiles.GetValueOrDefault(_board.First);
        if (focus) Focus(_first);
    }

    // At the top and bottom edge the arrow leaves the board, for the banner's answers and the button below.
    private void Lead(VxItem tile, int from, int right, int down, Action<VxItem, NodePath> set)
    {
        int to = _board.Move(from, right, down);
        if (to == from ? right != 0 : _tiles.ContainsKey(to)) set(tile, tile.GetPathTo(_tiles[to]));
    }

    private VoteTileState StateAt(int index)
    {
        VoteTileState state = VoteBoard.StateOf(_menu, _state, index, _source.Now);
        // A server without a menu does not say what is in the way; one vote at a time holds everywhere.
        return state.Status == VoteTileStatus.Ready && _vote.Active ? VoteTileState.Refused(Localization.Tr("When this vote is over")) : state;
    }

    private void MarkTiles()
    {
        foreach ((int index, VxItem tile) in _tiles)
        {
            tile.Disabled = StateAt(index).Status != VoteTileStatus.Ready;
            tile.QueueRedraw();
        }
    }

    private VxItem Tile(VoteBoard.Slot slot)
    {
        VoteTile tile = slot.Tile;
        string label = Localization.Tr(tile.Label), text = Localization.Tr(tile.Text);
        return new VxItem(0f, VoteBoard.TileHigh - TileGap, x =>
        {
            VoteTileState state = StateAt(slot.Index);
            string below = state.Status switch
            {
                VoteTileStatus.Waiting => string.Format(Localization.Tr("Again in %s").Replace("%s", "{0}"), VoteBoard.Clock(state.Until, _source.Now)),
                VoteTileStatus.NotAllowed => Localization.Tr(state.Reason),
                _ => text,
            };
            bool off = x.Disabled, hot = x.Hot;
            Vx.Cut(x.GetCanvasItem(), x.Box, off ? Vx.Light(0.05f) : hot ? Vx.Frost : Vx.Light(0.1f), Vx.F(11));
            if (hot) x.DrawRect(new Rect2(0f, 0f, Vx.L(5), x.Size.Y), Vx.Blue);
            Color ink = off ? Vx.A(Vx.Muted, 0.6f) : hot ? Vx.Ink : Vx.White, dim = off ? Vx.A(state.Status == VoteTileStatus.Waiting ? Vx.Amber : Vx.Muted, 0.75f) : hot ? Vx.MutedInk : Vx.Muted;
            float cy = x.Size.Y * 0.5f, left = Vx.F(66), end = x.Size.X - Vx.F(tile.Input == VoteInput.None ? 14 : 38);
            VoteIcons.Draw(x, tile.Icon, Vx.F(17), cy, 34f, off ? Vx.A(Vx.Muted, 0.45f) : hot ? Vx.Ink : Vx.Blue);
            x.Put(left, below.Length > 0 ? cy - Vx.F(11) : cy, label, Vx.Face.Bold, 21f, ink, end - left);
            if (below.Length > 0) x.Put(left, cy + Vx.F(12), below, Vx.Face.Semi, 17f, dim, end - left);
            if (tile.Input != VoteInput.None) Vx.Chevron(x, new Vector2(x.Size.X - Vx.F(22), cy), Vx.F(12), 1, dim);
        }, () => Choose(tile, slot.Index)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
    }

    // ---------------------------------------------------------------------------------- from a tile to the vote

    private void Choose(VoteTile tile, int index)
    {
        (_tile, _index, _value, _picked) = (tile, index, "", "");
        if (tile.Input != VoteInput.None)
        {
            if (tile.Input == VoteInput.Number) _number = VoteBoard.NumberStart(tile);
            Pick(tile, index);
        }
        else if (tile.Confirm) Confirm(tile);
        else Send(tile);
    }

    private void Chosen(VoteTile tile, string value, string shown)
    {
        (_value, _picked) = (value, shown);
        if (tile.Confirm) Confirm(tile); else Send(tile);
    }

    private void Send(VoteTile tile)
    {
        // A vote may have begun while this one was being filled in: the board says what it is waiting for.
        if (StateAt(_index).Status != VoteTileStatus.Ready || !_source.Call(tile, _value)) { ShowBoard(focus: true); return; }
        _called();
    }

    private void Confirm(VoteTile tile)
    {
        Clear(Step.Confirm);
        string text = Localization.Tr(tile.Text);
        VBoxContainer col = Vx.Col(6f, Vx.T("Call this vote?", Vx.Face.Semi, 20f, Vx.Muted),
            Vx.Data(_picked.Length > 0 ? $"{Localization.Tr(tile.Label)}: {_picked}" : Localization.Tr(tile.Label), Vx.Face.Display, 28f, Vx.White).Clip());
        if (text.Length > 0) col.AddChild(Vx.Data(text, Vx.Face.Semi, 20f, Vx.ChipText).Clip());
        var call = new VxButton("Call vote", VxButton.Kind.Primary, 2, () => Send(tile), 200f);
        col.AddChild(Vx.Pad(Vx.Row(10f, call), 0f, 18f, 0f, 4f));
        _content.AddChild(Vx.Pad(col, 0f, 12f, 0f, 8f));
        Focus(_first = call);
    }

    private void Pick(VoteTile tile, int index)
    {
        Clear(Step.Pick);
        (_tile, _index) = (tile, index);
        switch (tile.Input)
        {
            case VoteInput.Map: PickMap(tile); break;
            case VoteInput.Mode:
                List(tile, _menu.Modes.Select(m => (m.Id, Localization.Tr(m.Label), m.Id, (Color?)null, true)), "This server lists no modes.");
                break;
            case VoteInput.Player:
                _players = _source.Players;
                // A name with a quote in it cannot be told to a server that is only told names.
                List(tile, _players.OrderBy(p => p.Spectator).ThenBy(p => p.Team).Select(p => (p.Value, MenuColorCodes.Strip(p.Name),
                        p.Spectator ? "spectator" : "player", (Color?)TeamInk(p.Team), tile.Command.Length == 0 || VoteBoard.FallbackCommand(tile, p.Value) is not null)),
                    "Nobody is here.");
                break;
            case VoteInput.Team:
                List(tile, (_source.Teams.Count > 0 ? _source.Teams : [Teams.Red, Teams.Blue])
                    .Select(t => (Teams.Name(t).ToLowerInvariant(), Localization.Tr(Teams.Name(t)), "team", (Color?)TeamInk(t), true)), "This match has no teams.");
                break;
            default: PickNumber(tile); break;
        }
    }

    private static Color TeamInk(int team) => team switch
    {
        Teams.Red => Vx.Red, Teams.Blue => Vx.BlueTeam, Teams.Yellow => Vx.Amber, Teams.Pink => new Color("ff8ad8"), _ => Vx.Muted,
    };

    private void PickMap(VoteTile tile)
    {
        const int across = 4;
        const float gap = 10f, shot = 124f, cap = 38f;
        string playing = MenuCommand.MatchInfo?.Invoke().Map ?? "";
        LineEdit find = VxControl.Search(_find, "Find a map", 360f, Filter);
        find.TextSubmitted += _ => _maps.FirstOrDefault(m => m.Item.Visible).Item?.Press();
        _content.AddChild(Vx.Pad(find, 0f, 0f, 0f, 12f));

        var grid = new GridContainer { Columns = across, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(gap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(gap));
        foreach ((string map, string title) in _menu.Maps.Select(m => (m, VxServers.MapTitle(m))).OrderBy(m => m.Item2, StringComparer.CurrentCultureIgnoreCase))
        {
            string name = title.Length > 0 ? title : map;
            bool here = map.Equals(playing, StringComparison.OrdinalIgnoreCase);
            var card = new VxItem(0f, shot + cap, x =>
            {
                float top = x.Size.Y - Vx.F(cap), cy = top + Vx.F(cap) * 0.5f;
                x.Cover(Vx.MapThumb(map), new Rect2(0f, 0f, x.Size.X, top), x.Hot ? Colors.White : new Color(0.84f, 0.84f, 0.84f));
                if (here) VxPaint.Chip(x, Vx.F(8), Vx.F(20), Localization.Tr("Playing now"), VxPaint.Tone.Blue, 16f);
                Vx.Cut(x.GetCanvasItem(), new Rect2(0f, top, x.Size.X, Vx.F(cap)), x.Hot ? Vx.Frost : Vx.Light(0.12f), Vx.F(11));
                if (x.Hot) x.DrawRect(new Rect2(0f, top, Vx.L(5), Vx.F(cap)), Vx.Blue);
                x.Put(Vx.F(14), cy, name, Vx.Face.Bold, 19f, x.Hot ? Vx.Ink : Vx.White, x.Size.X - Vx.F(28));
            }, () => Chosen(tile, map, name)) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            _maps.Add((card, map, name + " " + map));
            grid.AddChild(card);
        }
        if (_maps.Count == 0) _content.AddChild(Vx.T("This server lists no maps.", Vx.Face.Semi, 20f, Vx.Muted));
        else
        {
            ScrollContainer scroll = Vx.Scroll(grid);
            scroll.CustomMinimumSize = new Vector2(0f, Vx.F(Mathf.Min(_room - 50f, 3 * (shot + cap) + 2 * gap)));
            _content.AddChild(scroll);
        }
        Filter(_find);
        // Typing finds a map at once; a gamepad has nothing to type with.
        Focus(_first = Vx.OnPad && _maps.FirstOrDefault(m => m.Item.Visible).Item is { } card1 ? card1 : find);
    }

    private void Filter(string text)
    {
        _find = text;
        foreach (var (item, _, search) in _maps) item.Visible = search.Contains(text, StringComparison.CurrentCultureIgnoreCase);
    }

    private void List(VoteTile tile, IEnumerable<(string Value, string Name, string Icon, Color? Tint, bool Can)> rows, string none)
    {
        var grid = new GridContainer { Columns = 2, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(Gutter));
        grid.AddThemeConstantOverride("v_separation", Vx.P(TileGap));
        int n = 0;
        foreach ((string value, string name, string icon, Color? tint, bool can) in rows)
        {
            var row = new VxItem(0f, 48f, x =>
            {
                float cy = x.Size.Y * 0.5f;
                bool hot = x.Hot;
                Vx.Cut(x.GetCanvasItem(), x.Box, x.Disabled ? Vx.Light(0.05f) : hot ? Vx.Frost : Vx.Light(0.1f), Vx.F(11));
                if (hot || tint is not null) x.DrawRect(new Rect2(0f, 0f, Vx.L(5), x.Size.Y), tint ?? Vx.Blue);
                float left = Vx.F(20);
                if (tint is null) { VoteIcons.Draw(x, icon, left, cy, 28f, hot ? Vx.Ink : Vx.Blue); left += Vx.F(40); }
                float end = x.Size.X - Vx.F(14);
                if (icon == "spectator")
                {
                    string watching = Localization.Tr("Watching");
                    end -= Vx.Width(watching, Vx.Face.Semi, 17f);
                    x.Put(end, cy, watching, Vx.Face.Semi, 17f, hot ? Vx.MutedInk : Vx.Muted);
                    end -= Vx.F(10);
                }
                x.Put(left, cy, name, Vx.Face.Bold, 21f, x.Disabled ? Vx.A(Vx.Muted, 0.6f) : hot ? Vx.Ink : Vx.White, end - left);
            }, () => Chosen(tile, value, name)) { SizeFlagsHorizontal = SizeFlags.ExpandFill, Disabled = !can };
            grid.AddChild(row);
            if (can) _first ??= row;
            n++;
        }
        if (n == 0) { _content.AddChild(Vx.Pad(Vx.T(none, Vx.Face.Semi, 20f, Vx.Muted), 0f, 16f, 0f, 16f)); _first = _back; }
        else
        {
            ScrollContainer scroll = Vx.Scroll(grid);
            scroll.CustomMinimumSize = new Vector2(0f, Vx.F(Mathf.Min(_room, (n + 1) / 2 * (48f + TileGap))));
            _content.AddChild(scroll);
        }
        Focus(_first);
    }

    private void PickNumber(VoteTile tile)
    {
        var call = new VxButton("Call vote", VxButton.Kind.Primary, 2, () => Chosen(tile, VoteBoard.Number(_number), VoteBoard.Number(_number)), 200f);
        VxNumberBox box = null!;
        void By(int steps) { _number = VoteBoard.StepNumber(tile, _number, steps); box.QueueRedraw(); }
        box = new VxNumberBox(() => VoteBoard.Number(_number), By) { OnPress = call.Press };
        string range = $"{VoteBoard.Number(tile.Min)} – {VoteBoard.Number(tile.Max)}";
        _content.AddChild(Vx.Pad(Vx.Row(10f,
            new VxButton("−", VxButton.Kind.Plain, 1, () => By(-1), 64f, translate: false), box,
            new VxButton("+", VxButton.Kind.Plain, 1, () => By(1), 64f, translate: false),
            Vx.Gap(w: 6f), Vx.Data(range, Vx.Face.Semi, 20f, Vx.Muted), Vx.Spring(), call), 0f, 14f, 0f, 14f));
        Focus(_first = box);
    }

    // ------------------------------------------------------------------------------------ heading and key hints

    private void PaintHead(VxItem x)
    {
        float cy = x.Size.Y * 0.5f, left = Vx.F(24), end = x.Size.X - Vx.F(24);
        string server = _menu.Title, title = Localization.Tr(_step == Step.Board || _tile is null ? "Call a vote" : _tile.Label);
        float w = Mathf.Min(Vx.Width(server, Vx.Face.Semi, 20f), x.Size.X * 0.4f);
        if (server.Length > 0) x.Put(end - w, cy, server, Vx.Face.Semi, 20f, Vx.Muted, w, 1);
        if (_step != Step.Board && _tile is not null)
        {
            VoteIcons.Draw(x, _tile.Icon, left, cy, 32f, Vx.Blue);
            left += Vx.F(46);
        }
        x.Put(left, cy, title, Vx.Face.Display, 28f, Vx.White, end - w - Vx.F(20) - left);
        x.DrawRect(new Rect2(0f, x.Size.Y - 1f, x.Size.X, 1f), Vx.Line);
    }

    private void PaintHints(VxItem x)
    {
        if (!VortexArena.Engine.Console.BindHints.Shown) return;
        float at = 0f, cy = x.Size.Y * 0.5f;
        string enter = _step == Step.Board || (_step == Step.Pick && _tile is { Confirm: true }) ? "Choose" : "Call vote";
        foreach ((string key, string text) in new[] { ("Arrows", "Move"), ("Enter", enter), ("Esc", _step == Step.Board ? "Close" : "Back") })
        {
            string cap = Vx.OnPad ? key switch
            {
                "Enter" => VortexArena.Engine.Console.BindHints.Label(VortexArena.Common.Input.GamepadKeys.A),
                "Esc" => VortexArena.Engine.Console.BindHints.Label(VortexArena.Common.Input.GamepadKeys.B),
                _ => Localization.Tr("D-pad"),
            } : Localization.Tr(key);
            at += VxPaint.KeyCap(x, at, cy, cap, 17f) + Vx.F(8);
            at += x.Put(at, cy, Localization.Tr(text), Vx.Face.Semi, 18f, Vx.Muted) + Vx.F(22);
        }
    }
}

/// <summary>A number the arrow keys change; Enter takes it.</summary>
public sealed partial class VxNumberBox : VxItem
{
    private readonly Func<string> _text;
    private readonly Action<int> _by;

    public VxNumberBox(Func<string> text, Action<int> by) : base(150f, 54f)
    {
        _text = text;
        _by = by;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
    }

    protected override void Key(InputEvent e)
    {
        int by = VxKey.Is(e, VxKey.Left, echo: true) ? -1 : VxKey.Is(e, VxKey.Right, echo: true) ? 1
            : VxKey.Is(e, VxKey.PageDown, echo: true) ? -10 : VxKey.Is(e, VxKey.PageUp, echo: true) ? 10
            : e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelUp } ? 1
            : e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelDown } ? -1 : 0;
        if (by == 0) return;
        AcceptEvent();
        _by(by);
    }

    protected override void Paint()
    {
        DrawRect(Box, Vx.Light(Hot ? 0.16f : 0.09f));
        DrawRect(new Rect2(0f, Size.Y - Vx.L(2), Size.X, Vx.L(2)), Vx.Blue);
        Put(0f, Size.Y * 0.5f, _text(), Vx.Face.Display, 30f, Vx.White, Size.X, 0);
    }
}

/// <summary>The running vote: who wants what, how it stands, how long it has, and the answers.</summary>
public sealed partial class VoteBannerBox : PanelContainer
{
    private VoteStatus _vote = VoteStatus.None;
    private float _now;
    private readonly VxItem _line, _bar, _yes, _no, _abstain, _stop;

    public VoteBannerBox(Action<string> answer)
    {
        MouseFilter = MouseFilterEnum.Stop;
        AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Light(0.06f), Bar = Vx.Amber, ContentMarginLeft = Vx.F(24), ContentMarginRight = Vx.F(24), ContentMarginTop = Vx.F(8), ContentMarginBottom = Vx.F(12),
        });
        _line = Still(new VxItem(0f, 40f, PaintLine));
        _bar = Still(new VxItem(120f, 38f, PaintBar));
        _yes = Choice("F1", "Yes", 1, () => _vote.Yes, Vx.Green, () => answer("yes"));
        _no = Choice("F2", "No", -1, () => _vote.No, Vx.Red, () => answer("no"));
        _abstain = Choice("F3", "Abstain", -2, () => _vote.Abstained, Vx.Muted, () => answer("abstain"));
        _stop = new VxButton("Stop the vote", VxButton.Kind.Plain, 3, () => answer("stop")) { Visible = false };
        AddChild(Vx.Col(4f, _line, Vx.Row(12f, _yes, _bar, _no, _abstain, _stop)));
    }

    private static VxItem Still(VxItem item)
    {
        item.FocusMode = FocusModeEnum.None;
        item.MouseFilter = MouseFilterEnum.Ignore;
        item.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        return item;
    }

    public void Set(VoteStatus vote, float now)
    {
        bool clock = VoteBoard.Seconds(vote.EndTime, now) != VoteBoard.Seconds(_vote.EndTime, _now);
        _now = now;
        if (!vote.SameAs(_vote))
        {
            _vote = vote;
            _stop.Visible = vote.CanStop;
            _bar.QueueRedraw();
            _yes.QueueRedraw();
            _no.QueueRedraw();
            _abstain.QueueRedraw();
            clock = true;
        }
        if (clock) _line.QueueRedraw();
    }

    private void PaintLine(VxItem x)
    {
        float cy = x.Size.Y * 0.5f, end = x.Size.X, left = 0f;
        // A stock server does not say when the vote ends.
        if (_vote.EndTime > 0f)
        {
            string clock = VoteBoard.Clock(_vote.EndTime, _now);
            end -= Vx.Width(clock, Vx.Face.Display, 24f);
            x.Put(end, cy, clock, Vx.Face.Display, 24f, VoteBoard.Seconds(_vote.EndTime, _now) <= 5 ? Vx.Amber : Vx.White);
            end -= Vx.F(18);
        }
        string passes = VoteBanner.StillNeeded(_vote) == 0 ? "" : string.Format(Localization.Tr("%s passes it now").Replace("%s", "{0}"), _vote.Needed);
        if (passes.Length > 0)
        {
            end -= Vx.Width(passes, Vx.Face.Semi, 18f);
            x.Put(end, cy, passes, Vx.Face.Semi, 18f, Vx.Muted);
            end -= Vx.F(18);
        }
        string label = MenuColorCodes.Strip(_vote.Label), caller = MenuColorCodes.Strip(_vote.Caller);
        if (caller.Length > 0)
        {
            left += x.Put(left, cy, caller, Vx.Face.Bold, 21f, Vx.White, Mathf.Max(0f, (end - left) * 0.4f)) + Vx.F(7);
            left += x.Put(left, cy, Localization.Tr("wants:"), Vx.Face.Semi, 21f, Vx.Muted) + Vx.F(7);
        }
        x.Put(left, cy, label, Vx.Face.Bold, 21f, Vx.White, Mathf.Max(0f, end - left));
    }

    private void PaintBar(VxItem x)
    {
        VoteBanner.Part[] parts = VoteBanner.Segments(_vote);
        float gap = Vx.L(2), h = Vx.F(12), y = Mathf.Round((x.Size.Y - h) * 0.5f), w = (x.Size.X + gap) / parts.Length;
        for (int i = 0; i < parts.Length; i++)
        {
            float from = Mathf.Round(i * w), to = Mathf.Round((i + 1) * w - gap);
            x.DrawRect(new Rect2(from, y, Mathf.Max(1f, to - from), h), parts[i] switch { VoteBanner.Part.Yes => Vx.Green, VoteBanner.Part.No => Vx.Red, _ => Vx.Light(0.16f) });
        }
        if (_vote.Needed <= 0) return;
        float at = Mathf.Clamp(Mathf.Round(VoteBanner.Quorum(_vote) * x.Size.X - gap * 0.5f), 0f, x.Size.X - Vx.L(3));
        x.DrawRect(new Rect2(at - Vx.L(1), y - Vx.F(5), Vx.L(3), h + Vx.F(10)), Vx.White);
    }

    private VxItem Choice(string key, string text, int own, Func<int> count, Color ink, Action press)
    {
        string label = Localization.Tr(text);
        float Wide() => Vx.F(14) + Mathf.Max(Vx.F(25), Vx.Width(key, Vx.Face.Semi, 17f) + Vx.F(14)) + Vx.F(9) + Vx.Width(label + " 00", Vx.Face.Bold, 20f) + Vx.F(12);
        var item = new VxItem(0f, 38f, x =>
        {
            bool mine = _vote.Own == own;
            float cy = x.Size.Y * 0.5f, at = Vx.F(10);
            x.DrawRect(x.Box, Vx.A(ink, mine ? 0.32f : x.Hot ? 0.24f : 0.1f));
            if (mine) Vx.Outline(x, x.Box, ink, Vx.L(2));
            at += VxPaint.KeyCap(x, at, cy, key, 17f) + Vx.F(9);
            x.Put(at, cy, $"{label} {count()}", Vx.Face.Bold, 20f, mine || x.Hot ? Vx.White : ink, x.Size.X - at - Vx.F(4));
        }, press) { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        item.CustomMinimumSize = new Vector2(Wide(), Vx.F(38));
        return item;
    }
}

/// <summary>The pictures a tile can name: this menu's own (gfx/vortex/vote), a mode's, or a weapon's. Any other name draws
/// a ballot box.</summary>
public static class VoteIcons
{
    public static void Draw(VxItem x, string name, float left, float cy, float size, Color tint)
    {
        (Texture2D? picture, bool coloured) = Find(name, size);
        x.Icon(picture, left, cy, size, coloured ? new Color(1f, 1f, 1f, tint.A) : tint);
    }

    private static (Texture2D? Picture, bool Coloured) Find(string name, float size)
    {
        // The name comes from the server and becomes a file name here.
        if (VoteMenuLimits.IsId(name))
        {
            if (Vx.Svg("vote/" + name, size) is { } own) return (own, false);
            if (Vx.ModeIcon(name == "ft" ? "freezetag" : name) is { } mode) return (mode, false);
            if (name.StartsWith("weapon", StringComparison.Ordinal)
                && (MenuSkin.Image("gfx/hud/luma/" + name) ?? MenuSkin.Image("gfx/hud/default/" + name)) is { } weapon) return (weapon, true);
        }
        return (Vx.Svg("vote/vote", size), false);
    }
}
