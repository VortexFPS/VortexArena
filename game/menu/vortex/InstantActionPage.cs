using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;
using VortexArena.Server.Bot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Instant action: a ten minute match against bots with one press. The modes and the bots' skill can be narrowed, and
/// the maps it draws from are shown, each of which can also be picked by hand.
/// </summary>
public sealed partial class InstantActionPage : VxPage
{
    private const string ModesCvar = "menu_instant_modes";
    private const float AreaW = 1340f, Gap = 12f, CaptionH = 38f;
    private static readonly string[] CandidateModes = { "dm", "ctf", "tdm", "ca", "freezetag", "kh", "lms", "dom", "ons", "as" };
    private static string[] VisibleModes() => CandidateModes.Where(GameTypes.IsVisibleInMenu).ToArray();

    public override string Shot => "single";
    private HashSet<string> _modes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Map, string Title)> _maps = new();
    private readonly List<VxItem> _modeTiles = new();
    private readonly Dictionary<string, VxItem> _mapTiles = new(StringComparer.OrdinalIgnoreCase);
    private GridContainer _grid = null!;
    private ScrollContainer _scroll = null!;
    private Label _picked = null!, _mapNote = null!, _what = null!;
    private VxButton _go = null!;
    private VxSettingRow _skill = null!, _tactics = null!, _weapon = null!, _movement = null!, _brain = null!, _model = null!;
    private int _policyRev = -1;
    private double _since;
    private bool _reading;

    protected override void Build()
    {
        string[] visibleModes = VisibleModes();
        _modes = new(MenuState.Cvars.GetString(ModesCvar).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(m => visibleModes.Contains(m, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
        float inner = AreaW - 96f;
        VBoxContainer col = Vx.Col(0f, VxPanel.Heading("Modes", "", out _picked));
        int cols = Math.Min(5, Math.Max(1, visibleModes.Length));
        var modes = new GridContainer { Columns = cols, MouseFilter = MouseFilterEnum.Ignore };
        modes.AddThemeConstantOverride("h_separation", Vx.P(9));
        modes.AddThemeConstantOverride("v_separation", Vx.P(9));
        _modeTiles.Clear();
        foreach (string m in visibleModes)
        {
            string mode = m, name = VxServers.ModeName(m);
            var t = new VxItem((inner - 9f * (cols - 1)) / cols, 58f, x => PaintMode(x, mode, name)) { Selected = _modes.Contains(m), TooltipText = GametypeCatalog.For(m)?.Summary ?? GameTypes.ByName(m)?.MenuSummary ?? "" };
            t.OnPress = () => Toggle(t, mode);
            _modeTiles.Add(t);
            modes.AddChild(t);
        }
        col.AddChild(modes);
        col.AddChild(Vx.Gap(h: 16f));
        _skill = new VxSettingRow(Host, VxSetting.Choice("Bot skill", "skill", "Overall bot difficulty preset (used when per-axis settings are Auto).",
            CreateGameScreen.BotSkillNames.Select((s, i) => (s, i.ToString())).ToArray()), _ => { }, RefreshBotRows, 0f, 0f, 320f);
        _tactics = new VxSettingRow(Host, VxSetting.Choice("Tactics", BotDifficultyProfile.TacticsCvar,
            "Decision making, CTF team coordination, and Duel item timing.", BotDifficultyProfile.TacticsChoices), _ => { }, RefreshBotRows, 0f, 0f, 240f);
        _weapon = new VxSettingRow(Host, VxSetting.Choice("Weapon skill", BotDifficultyProfile.WeaponCvar,
            "Aim accuracy, weapon choice, combos, and ammo tracking.", BotDifficultyProfile.WeaponChoices), _ => { }, RefreshBotRows, 0f, 0f, 260f);
        _movement = new VxSettingRow(Host, VxSetting.Choice("Movement", BotDifficultyProfile.MovementCvar,
            "Bunnyhop speed and air-strafe mastery.", BotDifficultyProfile.MovementChoices), _ => { }, RefreshBotRows, 0f, 0f, 260f);
        _brain = new VxSettingRow(Host, BotBrainPage.BrainChoiceSetting(), _ => { }, RefreshBotRows, 0f, 0f, 320f);
        _model = new VxSettingRow(Host, BotBrainPage.ModelPickerSetting(Host), _ => { }, RefreshBotRows, 0f, 0f, 360f);
        BotBrainPage.EnsureCatalogLoaded();
        _policyRev = BotBrainPage.CatalogRevision;
        col.AddChild(_skill);
        col.AddChild(Vx.Row(20f, _tactics, _weapon, _movement));
        col.AddChild(Vx.Row(28f, _brain, _model));
        col.AddChild(Vx.Gap(h: 18f));

        _go = new VxButton("Play now", VxButton.Kind.Primary, 1, () => Play(null), 280f);
        First = _go;
        _what = Vx.Data("", Vx.Face.Body, 19f, Vx.ChipText, wrap: true);
        _what.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        col.AddChild(Vx.Row(24f, _go, VortexMenu.InMatch ? new VxButton("Leave match", VxButton.Kind.Plain, 1, () => MenuCommand.Run("disconnect")) : null, _what));
        col.AddChild(Vx.Gap(h: 26f));

        col.AddChild(VxPanel.Heading("Or pick the map", "", out _mapNote));
        _grid = new GridContainer { Columns = 6, MouseFilter = MouseFilterEnum.Ignore };
        _grid.AddThemeConstantOverride("h_separation", Vx.P(Gap));
        _grid.AddThemeConstantOverride("v_separation", Vx.P(Gap));
        _scroll = Vx.Scroll(Vx.Pad(_grid, 0f, 0f, 0f, 20f));
        _scroll.GetVScrollBar().ValueChanged += _ => RedrawMapTiles();
        _scroll.Resized += RedrawMapTiles;
        col.AddChild(_scroll);
        Area(Vx.Pad(col, 48f, 24f, 48f, 0f), Mid(AreaW), Top, null, Bottom, w: AreaW);
        Fill();
    }

    private void RedrawMapTiles()
    {
        if (!IsInstanceValid(_grid)) return;
        foreach (VxItem tile in _mapTiles.Values)
            if (IsInstanceValid(tile))
                tile.QueueRedraw();
    }

    public override void Enter()
    {
        MenuState.ContentRescanned -= Fill;
        MenuState.ContentRescanned += Fill;
        BotBrainPage.EnsureCatalogLoaded();
        _policyRev = BotBrainPage.CatalogRevision;
        RefreshBotRows();
    }

    public override void Tick(double delta)
    {
        if ((_since += delta) < 0.3) return;
        _since = 0.0;
        if (_policyRev == BotBrainPage.CatalogRevision) return;
        _policyRev = BotBrainPage.CatalogRevision;
        RefreshBotRows();
    }

    private void RefreshBotRows()
    {
        _skill.Refresh();
        _tactics.Refresh();
        _weapon.Refresh();
        _movement.Refresh();
        _brain.Refresh();
        _model.Refresh();
    }
    public override void Leave() => MenuState.ContentRescanned -= Fill;
    public override void _ExitTree() => MenuState.ContentRescanned -= Fill;

    private void Toggle(VxItem x, string mode)
    {
        if (!_modes.Remove(mode)) _modes.Add(mode);
        x.Selected = _modes.Contains(mode);
        VxServers.Save(ModesCvar, string.Join(' ', _modes));
        foreach (VxItem t in _modeTiles) t.QueueRedraw();
        Fill();
    }

    private IReadOnlyCollection<string> Playing => _modes.Count > 0 ? _modes : VisibleModes();

    private void Play(string? map)
    {
        if (!SingleplayerScreen.StartInstantAction(_modes.Count > 0 ? _modes : null, map))
            Host.Ask("No map for that", "None of the maps installed here suit bots in the modes you picked.", ("OK", () => { }));
    }

    private void Fill()
    {
        if (!IsInstanceValid(_grid)) return;
        _maps.Clear();
        _reading = !VxMaps.Ready(this, Fill);
        if (!_reading)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string mode in Playing)
                foreach (string map in SingleplayerScreen.InstantMaps(mode))
                    if (seen.Add(map)) _maps.Add((map, VxServers.MapTitle(map)));
            _maps.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
        }
        foreach (Node n in _grid.GetChildren()) { _grid.RemoveChild(n); n.QueueFree(); }
        _mapTiles.Clear();
        float w = (AreaW - 96f - 5f * Gap - 10f) / 6f;
        foreach ((string map, string title) in _maps)
        {
            string capMap = map, capTitle = title;
            var tile = new VxItem(w, Mathf.Round(w * 0.56f) + CaptionH, x => PaintMap(x, capMap, capTitle), () => Play(capMap));
            _mapTiles[Vx.ThumbKey(capMap)] = tile;
            _grid.AddChild(tile);
        }

        _picked.Text = _modes.Count == 0 ? Localization.Tr("Any of them") : $"{_modes.Count} {Localization.Tr("picked")}";
        _mapNote.Text = _reading ? Localization.Tr("Reading the maps") : $"{_maps.Count} {Localization.Tr(_maps.Count == 1 ? "map" : "maps")}";
        int lo = Playing.Min(m => SingleplayerScreen.InstantRange(m).Min), hi = Playing.Max(m => SingleplayerScreen.InstantRange(m).Max);
        _what.Text = _reading ? "" : _maps.Count == 0 ? Localization.Tr("None of the maps installed here suit bots in the modes you picked.")
            : string.Format(Localization.Tr("Ten minutes against bots on one of these maps, {0} to {1} players in all."), lo, hi);
        _go.Disabled = !_reading && _maps.Count == 0;
        _go.QueueRedraw();
    }

    public override void PictureLoaded() { foreach (Node n in _grid.GetChildren()) (n as Control)?.QueueRedraw(); }
    public override void PictureLoaded(string image)
    {
        if (_mapTiles.TryGetValue(image, out VxItem? tile) && IsInstanceValid(tile))
            tile.QueueRedraw();
    }

    private void PaintMode(VxItem x, string mode, string name)
    {
        Vx.Cut(x.GetCanvasItem(), x.Box, x.Selected ? Vx.Frost : Vx.Light(x.Hot ? 0.18f : 0.09f), Vx.F(11));
        float cy = x.Size.Y * 0.5f;
        x.Icon(Vx.ModeIcon(mode), Vx.F(10), cy, 26f);
        x.Put(Vx.F(44), cy, name, Vx.Face.Semi, 19f, null, x.Size.X - Vx.F(44 + 32));
        x.Tick(x.Size.X - Vx.F(26), cy, x.Selected);
    }

    private void PaintMap(VxItem x, string map, string title)
    {
        // Skip drawing and off-thread screenshot decoding for tiles strictly outside the scroll viewport
        // (+ 1.5 tile rows prefetch buffer so scrolling stays instantaneous with zero visual change).
        if (IsInstanceValid(_scroll) && _scroll.Size.Y > 1f)
        {
            float viewTop = _scroll.ScrollVertical;
            float viewBot = viewTop + _scroll.Size.Y;
            float tileTop = x.Position.Y;
            float tileBot = tileTop + x.Size.Y;
            float prefetch = MathF.Max(x.Size.Y * 1.5f, 160f);
            if (tileBot < viewTop - prefetch || tileTop > viewBot + prefetch)
                return;
        }
        float cap = Vx.F(CaptionH), top = x.Size.Y - cap;
        x.Cover(Vx.MapThumb(map), new Rect2(0f, 0f, x.Size.X, top), x.Hot ? Colors.White : new Color(0.86f, 0.86f, 0.86f));
        Vx.Cut(x.GetCanvasItem(), new Rect2(0f, top, x.Size.X, cap), x.Hot ? Vx.Blue : new Color("1b212a"), Vx.F(11));
        x.Put(Vx.F(12), top + cap * 0.5f, title, Vx.Face.Semi, 18f, x.Hot ? Vx.OnBlue : Vx.Frost, x.Size.X - Vx.F(24));
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", "Home") };
}
