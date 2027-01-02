using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Server.Bot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Host a match on this computer: the mode, the map to start on and those that follow, and the rules. Every choice is
/// one of the game's own variables, the same ones the classic menu and a server config set.
/// </summary>
public sealed partial class HostPage : VxPage
{
    private const string ModeCvar = "menu_host_mode", MapCvar = "menu_host_map";
    private const float SideW = 330f, MatchW = 560f, TileW = 250f;

    /// <summary>A rule that is either on or off. <paramref name="Arena"/> ones hand out the weapons, so only one can be on.</summary>
    private sealed record Rule(string Name, string Cvar, string Help, string On = "1", string Off = "0", bool Arena = false, bool Needs = false);

    private static readonly Rule[] Rules =
    {
        new("Grapple", "g_grappling_hook", "Everyone has a grappling hook on its own key."),
        new("Buffs", "g_buffs", "Pickups that give a lasting power, on maps with room for them.", "1", "-1"),
        new("InstaGib", "g_instagib", "One weapon, and every hit kills.", Arena: true),
        new("Overkill", "g_overkill", "Everyone spawns with a full set of fast, strong weapons."),
        new("NIX", "g_nix", "Everyone has the same weapon, and it changes every so often.", Arena: true),
        new("New toys", "g_new_toys", "Lets maps swap in the newer, odder weapons.", Needs: true),
        new("Low gravity", "sv_gravity", "Everything falls much slower than usual.", "200", "730"),
        new("Dodging", "g_dodging", "Tap a direction twice to dash that way."),
        new("Vampire", "g_vampire", "Damage you deal comes back to you as health.", Needs: true),
        new("Rocket flying", "g_rocket_flying", "Rockets can be set off at once, for big jumps in mid-air.", Needs: true),
        new("Jetpack", "g_jetpack", "Everyone spawns with a jetpack."),
        new("Weapons stay", "g_weapon_stay", "Picking a weapon up leaves it there for the next player.", Needs: true),
    };

    public override string Shot => "play";
    private string _mode = "dm", _map = "", _search = "";
    private HashSet<string> _list = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Map, string Title)> _maps = new();
    private bool _loading;
    private readonly GametypeSpotlight _spot = new();
    private VxModeCard _card = null!;
    private VBoxContainer _match = null!;
    private Label _mapNote = null!, _ruleNote = null!, _foot = null!, _joinHint = null!;
    private GridContainer _grid = null!;
    private VxButton _go = null!;
    private readonly List<VxSettingRow> _rows = new();
    private readonly List<VxItem> _chips = new();
    private string _state = "";
    private int _policyRev = -1;
    private double _since;

    protected override void Build()
    {
        if (MenuState.Cvars.GetString(ModeCvar) is { Length: > 0 } mode && GameTypes.IsVisibleInMenu(mode)) _mode = mode;
        if (_map.Length == 0) _map = MenuState.Cvars.GetString(MapCvar);
        _list = CreateGameScreen.MaplistSet();

        // ---- the mode
        VBoxContainer modes = Vx.Col(0f, Vx.Pad(VxPanel.Heading("Mode", "", out _), 48f, 0f, 24f, 0f));
        foreach (GameType gt in Modes())
        {
            string id = gt.NetName, name = VxServers.ModeName(id);
            var row = new VxItem(0f, 44f, x =>
            {
                x.RowBack(line: false);
                x.Icon(Vx.ModeIcon(id) ?? Vx.ModeIcon("dm"), Vx.F(48), x.Size.Y * 0.5f, 26f);
                x.Put(Vx.F(88), x.Size.Y * 0.5f, name, Vx.Face.Semi, 20f, null, x.Size.X - Vx.F(98));
            }) { Selected = id == _mode };
            row.OnPress = () => PickMode(row, id);
            // The card follows the pointer and the keyboard, so a mode can be read about without choosing it.
            row.MouseEntered += () => { _spot.Hover(id, true); ShowMode(); };
            row.MouseExited += () => { _spot.Hover(id, false); ShowMode(); };
            row.FocusEntered += () => { if (Vx.KeyNav) { _spot.Focus(id, true); ShowMode(); } };
            row.FocusExited += () => { _spot.Focus(id, false); ShowMode(); };
            modes.AddChild(row);
            if (id == _mode) First = row;
        }
        // The card has the height of the longest text, so nothing moves under the pointer while it changes. In a window too
        // low for both, the list and the card each scroll.
        MarginContainer listed = Vx.Pad(modes, 0f, 24f, 0f, 12f);
        float room = Vx.F(High - Top - Bottom), under = Vx.F(24), list = listed.GetCombinedMinimumSize().Y;
        _card = new VxModeCard(Modes().Select(GametypeCatalog.Of), SideW - 20f);
        float card = Mathf.Min(_card.Tallest, Mathf.Max(room - under - list, (room - under) * 0.45f));
        ScrollContainer top = Vx.Scroll(listed), bottom = _card.InScroll(card);
        top.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        top.CustomMinimumSize = new Vector2(0f, Mathf.Max(0f, Mathf.Floor(Mathf.Min(list, room - under - card))));
        Area(Vx.Col(0f, top, Vx.Pad(bottom, 10f, 0f, 10f, 0f)), 0f, Top, null, Bottom, w: SideW, fill: Vx.Side);
        _spot.Choose(_mode);
        ShowMode();

        // ---- the maps
        _grid = new GridContainer { MouseFilter = MouseFilterEnum.Ignore };
        _grid.AddThemeConstantOverride("h_separation", Vx.P(12));
        _grid.AddThemeConstantOverride("v_separation", Vx.P(12));
        var tools = Vx.Row(9f,
            new VxButton("Add all", VxButton.Kind.Plain, 3, () => AddAll(true)),
            new VxButton("Remove all", VxButton.Kind.Plain, 3, () => AddAll(false)),
            _foot = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted).Clip());
        _foot.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        var maps = Vx.Col(0f, VxPanel.Heading("Maps", "", out _mapNote), Vx.Scroll(_grid), Vx.Pad(tools, 0f, 14f, 0f, 18f));
        maps.GetChild<Control>(1).SizeFlagsVertical = SizeFlags.ExpandFill;
        AddChild(Vx.Pad(maps, 28f, 24f, 28f, 0f).At(SideW, Top, MatchW, Bottom));

        // ---- the match
        _match = Vx.Col(0f);
        BuildMatch();
        VBoxContainer side = Vx.Col(0f, Vx.Scroll(_match));
        side.GetChild<Control>(0).SizeFlagsVertical = SizeFlags.ExpandFill;
        _go = new VxButton("Start match", VxButton.Kind.Primary, 1, Start) { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        side.AddChild(Vx.Pad(Vx.Row(9f, _go, VortexMenu.InMatch ? new VxButton("Leave match", VxButton.Kind.Plain, 1, () => MenuCommand.Run("disconnect")) : null), 0f, 18f, 0f, 22f));
        Area(Vx.Pad(side, 28f, 24f, 28f, 0f), null, Top, 0f, Bottom, w: MatchW);
        Fill();
    }

    private static IEnumerable<GameType> Modes()
    {
        string[] first = CreateGameScreen.DefaultGametypeOrder;
        int Rank(GameType g) { int i = Array.FindIndex(first, n => n.Equals(g.NetName, StringComparison.OrdinalIgnoreCase)); return i < 0 ? int.MaxValue : i; }
        return GameTypes.MenuVisible.OrderBy(Rank).ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase);
    }

    public override Control BarTools() => VxControl.Search(_search, "Find a map", 260f, t => { _search = t; Fill(); });

    // ------------------------------------------------------------------------------------------------- match

    private void BuildMatch()
    {
        foreach (Node n in _match.GetChildren()) { _match.RemoveChild(n); n.QueueFree(); }
        _rows.Clear();
        _chips.Clear();
        _match.AddChild(VxPanel.Heading("Match", "", out _));

        static IEnumerable<(string, string)> Range(int a, int b, int step, string unit = "")
        {
            for (int i = a; i <= b; i += step) yield return (unit.Length == 0 ? i.ToString() : $"{i} {Localization.Tr(unit)}", i.ToString());
        }
        void Step(string label, string cvar, IEnumerable<(string, string)> options, string help = "") =>
            Row(VxSetting.Choice(label, cvar, help, options.ToArray()));

        Step("Player slots", "menu_maxplayers", Range(1, CreateGameScreen.MenuMaxSlots, 1), "The most players the match will take, you and the bots included.");
        Step("Number of bots", "bot_number", Range(0, CreateGameScreen.MenuMaxSlots - 1, 1), "Bots leave to make room as players join.");
        Step("Bot skill", "skill", CreateGameScreen.BotSkillNames.Select((s, i) => (s, i.ToString())), "Overall bot difficulty preset (used when per-axis settings are Auto).");
        Step("Tactics", BotDifficultyProfile.TacticsCvar, BotDifficultyProfile.TacticsChoices, "Decision making, CTF roles, human role detection, and Duel item timing.");
        Step("Weapon skill", BotDifficultyProfile.WeaponCvar, BotDifficultyProfile.WeaponChoices, "Aim precision, tracking speed, weapon selection, combos, and ammo tracking.");
        Step("Movement", BotDifficultyProfile.MovementCvar, BotDifficultyProfile.MovementChoices, "Bunnyhop speed, strafejumping, and corner air-control.");
        Row(BotBrainPage.BrainChoiceSetting());
        Row(BotBrainPage.ModelPickerSetting(Host));
        BotBrainPage.EnsureCatalogLoaded();
        _policyRev = BotBrainPage.CatalogRevision;
        Step("Time limit", "timelimit_override", new[] { ("Set by the map", "-1") }.Concat(Range(1, 10, 1, "min")).Concat(Range(15, 30, 5, "min")).Concat(Range(40, 60, 10, "min")).Append(("None", "0")));
        CreateGameScreen.ModeMenu cfg = CreateGameScreen.ModeMenus.TryGetValue(_mode, out CreateGameScreen.ModeMenu? m) ? m! : new("Frag limit:", "fraglimit_override", 5, 100, 5, null);
        if (cfg.FragCvar.Length > 0)
            Step(Localization.Tr(cfg.FragLabel).TrimEnd(':', ' '), cfg.FragCvar, new[] { ("Set by the map", "-1") }.Concat(Range((int)cfg.Min, (int)cfg.Max, (int)cfg.Step)).Append(("None", "0")), cfg.Tooltip);
        if (cfg.TeamsCvar is { } teams)
            Step("Teams", teams, new[] { ("Set by the map", "0"), ("2 teams", "2"), ("3 teams", "3"), ("4 teams", "4") });

        _match.AddChild(Vx.Gap(h: 26f));
        _match.AddChild(VxPanel.Heading("Who can join", "", out _));
        _match.AddChild(new VxSegment(new[] { "Anyone", "Only people with the address" }, VxSetting.Num("sv_public") > 0f ? 0 : 1, i => { VxServers.Save("sv_public", i == 0 ? "1" : "0"); JoinHint(); }));
        _match.AddChild(Vx.Pad(_joinHint = Vx.Data("", Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 12f, 0f, 0f));
        JoinHint();

        _match.AddChild(Vx.Gap(h: 26f));
        _match.AddChild(VxPanel.Heading("Rules", "", out _ruleNote));
        var flow = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        flow.AddThemeConstantOverride("h_separation", Vx.P(7));
        flow.AddThemeConstantOverride("v_separation", Vx.P(7));
        foreach (Rule rule in Rules)
        {
            Rule r = rule;
            string name = Localization.Tr(r.Name);
            var chip = new VxItem(0f, 33f, x =>
            {
                x.DrawRect(x.Box, x.Selected ? Vx.Frost : Vx.Light(x.Disabled ? 0.05f : x.Hot ? 0.24f : 0.13f));
                x.Put(0f, x.Size.Y * 0.5f, name, Vx.Face.Semi, 18f, null, x.Size.X, 0);
            }, () => Turn(r)) { TooltipText = Localization.Tr(r.Help) };
            chip.CustomMinimumSize = new Vector2(Vx.Width(name, Vx.Face.Semi, 18f) + Vx.F(24), Vx.F(33));
            _chips.Add(chip);
            flow.AddChild(chip);
        }
        _match.AddChild(flow);
        _match.AddChild(Vx.Pad(Vx.Row(0f, new VxButton("Every rule and weapon arena", VxButton.Kind.Plain, 3, () => VxMutatorsOverlay.Open(Host, () => { ShowRules(); Fill(); }))), 0f, 14f, 0f, 20f));
        ShowRules();
    }

    private void Row(VxSetting it)
    {
        var row = new VxSettingRow(Host, it, _ => { }, Told, 0f, 0f, 308f) { TooltipText = Localization.Tr(it.Help) };
        _rows.Add(row);
        _match.AddChild(row);
    }

    private void Told()
    {
        foreach (VxSettingRow r in _rows) r.Refresh();
        Host.RefreshHints();
    }

    private void JoinHint()
    {
        int port = (int)VxSetting.Num("port");
        _joinHint.Text = (VxSetting.Num("sv_public") > 0f ? Localization.Tr("The match is listed for everyone.") : Localization.Tr("The match is not listed anywhere."))
            + " " + string.Format(Localization.Tr("Players outside your home can only reach it if your router sends UDP port {0} to this computer."), port > 0 ? port : 26000);
    }

    // ------------------------------------------------------------------------------------------------- rules

    private static float DefaultGravity()
        => float.TryParse(MenuState.Cvars.GetDefault("sv_gravity"), System.Globalization.NumberStyles.Float,
               System.Globalization.CultureInfo.InvariantCulture, out float g) && g > 0f ? g : 730f;

    private static string DefaultGravityString()
        => MenuState.Cvars.GetDefault("sv_gravity") is { Length: > 0 } def ? def : "730";

    private static bool IsOn(Rule r)
        => r.Cvar == "sv_gravity" ? VxSetting.Num(r.Cvar) is float g && g > 0f && g < DefaultGravity() : VxSetting.Num(r.Cvar) > 0f;

    private static void Turn(Rule r, bool on)
    {
        string value = on ? r.On : (r.Cvar == "sv_gravity" ? DefaultGravityString() : r.Off);
        MenuState.Cvars.Set(r.Cvar, value);
        MenuState.Cvars.MarkArchived(r.Cvar);
    }

    private void Turn(Rule r)
    {
        bool on = !IsOn(r);
        if (on && r.Arena)
        {
            // Only one rule can decide which weapons there are.
            DialogMutatorsArenaRadio.ResetArenaCvars();
        }
        Turn(r, on);
        ShowRules();
    }

    private static string RuleState()
    {
        var c = MenuState.Cvars;
        return string.Join('|', Rules.Select(r => c.GetString(r.Cvar))) + "|" + c.GetString("g_weaponarena") + "|" + c.GetString("g_balance_blaster_weaponstartoverride")
            + "|" + c.GetString("bot_neural") + "|" + c.GetString("bot_neural_weights");
    }

    private void ShowRules()
    {
        _state = RuleState();
        int changed = 0;
        bool arena = VxSetting.Num("g_instagib") != 0f;
        for (int i = 0; i < Rules.Length; i++)
        {
            Rule r = Rules[i];
            bool on = IsOn(r), usual = r.Cvar == "g_new_toys";
            _chips[i].Disabled = r.Needs && (arena || r.Cvar == "g_new_toys" && VxSetting.Num("g_overkill") != 0f);
            _chips[i].Selected = on && !_chips[i].Disabled;
            _chips[i].QueueRedraw();
            if (!_chips[i].Disabled && on != usual) changed++;
        }
        string given = MenuState.Cvars.GetString("g_weaponarena");
        if (given.Length > 0 && given != "0") changed++;
        _ruleNote.Text = changed == 0 ? Localization.Tr("Usual rules") : $"{changed} {Localization.Tr("changed")}";
    }

    // -------------------------------------------------------------------------------------------------- maps

    private void PickMode(VxItem row, string mode)
    {
        if (mode == _mode) return;
        _mode = mode;
        VxServers.Save(ModeCvar, mode);
        foreach (Node n in row.GetParent().GetChildren()) if (n is VxItem x) x.Selected = ReferenceEquals(x, row);
        _spot.Choose(mode);
        ShowMode();
        BuildMatch();
        Fill();
    }

    private void ShowMode()
    {
        if (IsInstanceValid(_card) && GameTypes.ByName(_spot.Shown) is { } mode) _card.Show(GametypeCatalog.Of(mode));
    }

    /// <summary>The maps this mode can be played on. What a map supports is read from its files, which takes a moment
    /// the first time, so that happens off to the side.</summary>
    private void Fill()
    {
        if (_loading || _grid is null || !IsInstanceValid(_grid)) return;
        IReadOnlyList<string> all = MapList.Available();
        var catalog = MapInfoCache.Catalog;
        _maps.Clear();
        if (!VxMaps.Ready(this, () => { _loading = false; Fill(); }))
        {
            _loading = true;
            Show_();
            return;
        }
        foreach (string map in all)
        {
            var info = catalog.Get(map);
            if (!info.CanList(MenuState.Cvars, inMenu: true) || !MapInfoCache.Supports(info, _mode, MenuState.Cvars)) continue;
            string title = VxServers.MapTitle(map);
            if (_search.Length > 0 && !map.Contains(_search, StringComparison.OrdinalIgnoreCase) && !title.Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
            _maps.Add((map, title));
        }
        _maps.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
        if (_maps.Count > 0 && !_maps.Exists(m => m.Map.Equals(_map, StringComparison.OrdinalIgnoreCase))) _map = _maps[0].Map;
        Show_();
    }

    private void Show_()
    {
        foreach (Node n in _grid.GetChildren()) { _grid.RemoveChild(n); n.QueueFree(); }
        float room = Wide - SideW - MatchW - 56f - 12f;
        int cols = Mathf.Max(1, (int)((room + 12f) / (TileW + 12f)));
        _grid.Columns = cols;
        float w = (room - (cols - 1) * 12f) / cols;
        foreach ((string map, string title) in _maps)
        {
            var tile = new MapTile(this, map, title, w) { Selected = map.Equals(_map, StringComparison.OrdinalIgnoreCase) };
            _grid.AddChild(tile);
        }
        if (_maps.Count == 0)
        {
            Label none = Vx.T(_loading ? "Reading the maps" : _search.Length > 0 ? "No map by that name plays this mode." : "None of the maps installed here play this mode.", Vx.Face.Medium, 20f, Vx.Muted);
            _grid.AddChild(Vx.Pad(none, 0f, 30f, 0f, 0f));
        }
        Notes();
    }

    private void Notes()
    {
        int n = Listed;
        _mapNote.Text = _maps.Count == 0 ? "" : $"{n} {Localization.Tr("of")} {_maps.Count} {Localization.Tr("ticked")}";
        string first = _maps.Find(m => m.Map.Equals(_map, StringComparison.OrdinalIgnoreCase)).Title ?? "";
        _foot.Text = first.Length == 0 ? "" : string.Format(Localization.Tr(n == 0 ? "Starts on {0}, and stays there." : "Starts on {0}, then plays the ticked maps in a random order."), first);
        _go.Disabled = _maps.Count == 0;
        _go.QueueRedraw();
    }

    private int Listed => _maps.Count(m => _list.Contains(m.Map));

    private void StartOn(string map)
    {
        _map = map;
        VxServers.Save(MapCvar, map);
        foreach (Node n in _grid.GetChildren()) if (n is MapTile t) t.Selected = t.Map == map;
        Notes();
    }

    private void Tick(string map)
    {
        if (_loading) return;
        if (!_list.Remove(map)) _list.Add(map);
        CreateGameScreen.SaveMaplist(_list);
        foreach (Node n in _grid.GetChildren()) (n as Control)?.QueueRedraw();
        Notes();
    }

    private void AddAll(bool add)
    {
        if (_loading) return;
        foreach ((string map, _) in _maps) if (add) _list.Add(map); else _list.Remove(map);
        CreateGameScreen.SaveMaplist(_list);
        foreach (Node n in _grid.GetChildren()) (n as Control)?.QueueRedraw();
        Notes();
    }

    private void Start()
    {
        if (_loading || _maps.Count == 0) return;
        MenuState.SaveUserConfig();
        CreateGameScreen.StartMatch(_mode, _map);
    }

    public override void _EnterTree() => MenuState.ContentRescanned += Rescanned;
    public override void _ExitTree() => MenuState.ContentRescanned -= Rescanned;
    private void Rescanned() { VxServers.ForgetTitles(); Fill(); }

    public override void PictureLoaded() { foreach (Node n in _grid.GetChildren()) (n as Control)?.QueueRedraw(); }

    public override void Enter()
    {
        BotBrainPage.EnsureCatalogLoaded();
        _policyRev = BotBrainPage.CatalogRevision;
        foreach (VxSettingRow r in _rows) r.Refresh();
    }

    public override void Tick(double delta)
    {
        // The full rules dialog, Bot brain page, or the console may have changed what the chips and rows show.
        if ((_since += delta) < 0.3) return;
        _since = 0.0;
        if (_policyRev != BotBrainPage.CatalogRevision)
        {
            _policyRev = BotBrainPage.CatalogRevision;
            foreach (VxSettingRow r in _rows) r.Refresh();
        }
        if (RuleState() == _state) return;
        ShowRules();
        Fill();
    }

    protected override bool Shortcut(Key key)
    {
        switch (key)
        {
            case Key.R when GetViewport().GuiGetFocusOwner() is MapTile t && IsAncestorOf(t): Tick(t.Map); return true;
            case Key.R when _map.Length > 0: Tick(_map); return true;
            case Key.S: Start(); return true;
        }
        return false;
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("S", "Start match"), ("Enter", "Start on this map"), ("R", "Tick or untick the map"), ("Esc", "Home") };

    public override string Status()
    {
        int bots = (int)VxSetting.Num("bot_number"), n = Listed;
        return $"{VxServers.ModeName(_mode)}, {n} {Localization.Tr(n == 1 ? "map" : "maps")}, {bots} {Localization.Tr(bots == 1 ? "bot" : "bots")}";
    }

    /// <summary>A map: its picture and title, and a box in the corner that puts it in the list or takes it out.</summary>
    private sealed partial class MapTile : VxItem
    {
        public string Map { get; }
        private readonly HostPage _page;
        private readonly string _title;

        public MapTile(HostPage page, string map, string title, float w) : base(w, 158f)
        {
            (_page, Map, _title) = (page, map, title);
            OnPress = () => _page.StartOn(map);
            OnDouble = () => { _page.StartOn(map); _page.Start(); };
        }

        private Rect2 Corner => new(Size.X - Vx.F(48), Size.Y - Vx.F(40), Vx.F(48), Vx.F(40));

        public override void _GuiInput(InputEvent e)
        {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } b && Corner.HasPoint(b.Position))
            {
                AcceptEvent();
                if (b.Pressed) _page.Tick(Map);
                return;
            }
            base._GuiInput(e);
        }

        protected override void Paint()
        {
            float cap = Vx.F(40), top = Size.Y - cap;
            Cover(Vx.MapThumb(Map), new Rect2(0f, 0f, Size.X, top), Hot || Selected ? Colors.White : new Color(0.86f, 0.86f, 0.86f));
            var strip = new Rect2(0f, top, Size.X, cap);
            if (Selected)
            {
                PickedBack(strip);
                Vx.Outline(this, new Rect2(0f, 0f, Size.X, top), Vx.Blue, Vx.L(2));
            }
            else
            {
                Vx.Cut(GetCanvasItem(), strip, Hot ? new Color("2b333e") : new Color("1b212a"), Vx.F(11));
            }
            float cy = top + cap * 0.5f;
            Put(Vx.F(12), cy, _title, Vx.Face.Semi, 19f, null, Size.X - Vx.F(12 + 48));
            Tick(Size.X - Vx.F(36), cy, _page._list.Contains(Map));
        }
    }
}
