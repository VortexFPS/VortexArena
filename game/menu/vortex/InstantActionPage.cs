using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Instant action: a ten minute match against bots with one press. The modes and the bots' skill can be narrowed, and
/// the maps it draws from are shown, each of which can also be picked by hand.
/// </summary>
public sealed partial class InstantActionPage : VxPage
{
    private const string ModesCvar = "menu_instant_modes";
    private const float AreaW = 1340f, Gap = 12f, CaptionH = 38f;
    private static readonly string[] Modes = { "dm", "ctf", "tdm", "ca", "freezetag", "kh", "lms", "dom", "ons", "as" };

    public override string Shot => "single";
    private HashSet<string> _modes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Map, string Title)> _maps = new();
    private readonly List<VxItem> _modeTiles = new();
    private GridContainer _grid = null!;
    private Label _picked = null!, _mapNote = null!, _what = null!;
    private VxButton _go = null!;
    private VxSettingRow _skill = null!, _brain = null!, _model = null!;
    private int _policyRev = -1;
    private double _since;
    private bool _reading;

    protected override void Build()
    {
        _modes = new(MenuState.Cvars.GetString(ModesCvar).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(m => Modes.Contains(m)), StringComparer.OrdinalIgnoreCase);
        float inner = AreaW - 96f;
        VBoxContainer col = Vx.Col(0f, VxPanel.Heading("Modes", "", out _picked));
        var modes = new GridContainer { Columns = 5, MouseFilter = MouseFilterEnum.Ignore };
        modes.AddThemeConstantOverride("h_separation", Vx.P(9));
        modes.AddThemeConstantOverride("v_separation", Vx.P(9));
        _modeTiles.Clear();
        foreach (string m in Modes)
        {
            string mode = m, name = VxServers.ModeName(m);
            var t = new VxItem((inner - 36f) / 5f, 58f, x => PaintMode(x, mode, name)) { Selected = _modes.Contains(m), TooltipText = GameTypes.ByName(m)?.MenuSummary ?? "" };
            t.OnPress = () => Toggle(t, mode);
            _modeTiles.Add(t);
            modes.AddChild(t);
        }
        col.AddChild(modes);
        col.AddChild(Vx.Gap(h: 16f));
        _skill = new VxSettingRow(Host, VxSetting.Choice("Bot skill", "skill", "How good the bots are.",
            CreateGameScreen.BotSkillNames.Select((s, i) => (s, i.ToString())).ToArray()), _ => { }, RefreshBotRows, 0f, 0f, 320f);
        _brain = new VxSettingRow(Host, BotBrainPage.BrainChoiceSetting(), _ => { }, RefreshBotRows, 0f, 0f, 320f);
        _model = new VxSettingRow(Host, BotBrainPage.ModelPickerSetting(Host), _ => { }, RefreshBotRows, 0f, 0f, 360f);
        BotBrainPage.EnsureCatalogLoaded();
        _policyRev = BotBrainPage.CatalogRevision;
        col.AddChild(_skill);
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
        ScrollContainer scroll = Vx.Scroll(Vx.Pad(_grid, 0f, 0f, 0f, 20f));
        col.AddChild(scroll);
        Area(Vx.Pad(col, 48f, 24f, 48f, 0f), Mid(AreaW), Top, null, Bottom, w: AreaW);
        Fill();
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

    private IReadOnlyCollection<string> Playing => _modes.Count > 0 ? _modes : Modes;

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
        float w = (AreaW - 96f - 5f * Gap - 10f) / 6f;
        foreach ((string map, string title) in _maps)
            _grid.AddChild(new VxItem(w, Mathf.Round(w * 0.56f) + CaptionH, x => PaintMap(x, map, title), () => Play(map)));

        _picked.Text = _modes.Count == 0 ? Localization.Tr("Any of them") : $"{_modes.Count} {Localization.Tr("picked")}";
        _mapNote.Text = _reading ? Localization.Tr("Reading the maps") : $"{_maps.Count} {Localization.Tr(_maps.Count == 1 ? "map" : "maps")}";
        int lo = Playing.Min(m => SingleplayerScreen.InstantRange(m).Min), hi = Playing.Max(m => SingleplayerScreen.InstantRange(m).Max);
        _what.Text = _reading ? "" : _maps.Count == 0 ? Localization.Tr("None of the maps installed here suit bots in the modes you picked.")
            : string.Format(Localization.Tr("Ten minutes against bots on one of these maps, {0} to {1} players in all."), lo, hi);
        _go.Disabled = !_reading && _maps.Count == 0;
        _go.QueueRedraw();
    }

    public override void PictureLoaded() { foreach (Node n in _grid.GetChildren()) (n as Control)?.QueueRedraw(); }

    private void PaintMode(VxItem x, string mode, string name)
    {
        Vx.Cut(x.GetCanvasItem(), x.Box, x.Selected ? Vx.Frost : Vx.Light(x.Hot ? 0.18f : 0.09f), Vx.F(11));
        float cy = x.Size.Y * 0.5f;
        x.Icon(Vx.ModeIcon(mode), Vx.F(10), cy, 26f);
        x.Put(Vx.F(44), cy, name, Vx.Face.Semi, 19f, null, x.Size.X - Vx.F(44 + 32));
        x.Tick(x.Size.X - Vx.F(26), cy, x.Selected);
    }

    private static void PaintMap(VxItem x, string map, string title)
    {
        float cap = Vx.F(CaptionH), top = x.Size.Y - cap;
        x.Cover(Vx.MapThumb(map), new Rect2(0f, 0f, x.Size.X, top), x.Hot ? Colors.White : new Color(0.86f, 0.86f, 0.86f));
        Vx.Cut(x.GetCanvasItem(), new Rect2(0f, top, x.Size.X, cap), x.Hot ? Vx.Blue : new Color("1b212a"), Vx.F(11));
        x.Put(Vx.F(12), top + cap * 0.5f, title, Vx.Face.Semi, 18f, x.Hot ? Vx.OnBlue : Vx.Frost, x.Size.X - Vx.F(24));
    }

    public override IReadOnlyList<(string Key, string Text)> Hints() => new[] { ("Enter", "Select"), ("Q", "Previous tab"), ("E", "Next tab"), ("Esc", "Home") };
}
