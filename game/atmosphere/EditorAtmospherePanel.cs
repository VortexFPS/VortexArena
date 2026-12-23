// The map editor's Sky and Weather panel. It is the same panel in every workspace, Decorate included.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Atmosphere;

/// <summary>
/// Reads the three worldspawn keys of <see cref="AtmoKeys"/> from the open map and writes them back as undoable
/// edits. What a slider shows while it moves goes to <see cref="PreviewSky"/> and <see cref="PreviewWeather"/>.
/// </summary>
public sealed partial class EditorAtmospherePanel : EditorHudPanel
{
    private const float WidthPx = 392f, LeftPx = 74f, TopPx = 92f, BottomPx = 44f;
    private const string SkyTab = "sky", WeatherTab = "weather", TimeTab = "time";

    private readonly EditorSegmentedControl? _tabs;
    private readonly AtmoPage _sky = null!, _weather = null!;
    private readonly AtmoCyclePage _time = null!;
    private readonly AtmoThumbs _thumbs = null!;
    private readonly Label _note = null!;
    private bool _open, _cycling;
    private string _tab = SkyTab;

    public EditorAtmospherePanel() : this(_ => null)
    {
    }

    /// <param name="read">Reads a file of the game's data. It is called from another thread.</param>
    public EditorAtmospherePanel(Func<string, byte[]?> read)
    {
        PanelId = "atmosphere_panel";
        Visible = false;
        SetRaised(true);
        ConfigureHeader("Sky & Weather", EditorIconId.SkyWeather, collapsible: false, closable: true, onClose: () => SetOpen(false));

        _thumbs = new AtmoThumbs(read);
        _tabs = new EditorSegmentedControl();
        _tabs.SetItems([new EditorSegmentItem(SkyTab, "Sky"), new EditorSegmentItem(WeatherTab, "Weather"), new EditorSegmentItem(TimeTab, "Weather over time")]);
        _tabs.SelectionChanged += ShowTab;
        Body.AddChild(_tabs);
        _note = new Label
        {
            Text = "The weather of this map changes over time. A preset you choose here replaces that.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            Visible = false,
        };
        Body.AddChild(_note);

        _sky = new AtmoPage("sky", AtmoCatalog.Skies, new AtmoMyPresets("skies", AtmoCatalog.Skies), _thumbs, columns: 2);
        _sky.Previewed += text => PreviewSky = text;
        _sky.Committed += text => Write((AtmoKeys.Sky, text));
        _weather = new AtmoPage("weather", AtmoCatalog.Weathers, new AtmoMyPresets("weather", AtmoCatalog.Weathers), null, columns: 2);
        _weather.Previewed += text => PreviewWeather = text;
        _weather.Committed += text =>
        {
            if (_cycling)
                Write((AtmoKeys.Weather, text), (AtmoKeys.Cycle, ""));
            else
                Write((AtmoKeys.Weather, text));
        };
        _time = new AtmoCyclePage();
        _time.Previewed += text => PreviewWeather = text;
        _time.Committed += text => Write((AtmoKeys.Cycle, text));
        Body.AddChild(_sky);
        Body.AddChild(_weather);
        Body.AddChild(_time);
        ShowTab(SkyTab);
        ApplyPanelChrome();
    }

    /// <summary>Applies an edit to the open map. Set by the host.</summary>
    public Func<IVmapOp, bool>? CommitOp { get; set; }

    /// <summary>The sky to show in place of the map's while a slider moves, or null.</summary>
    public string? PreviewSky { get; private set; }

    /// <summary>The weather to show in place of the map's, or null.</summary>
    public string? PreviewWeather { get; private set; }

    public bool IsOpen => _open;

    public event Action<bool>? OpenChanged;

    public void SetOpen(bool open)
    {
        if (_open == open)
            return;
        _open = open;
        if (!open)
            Visible = false;
        PreviewSky = PreviewWeather = null;
        if (open)
            _time.Tell();
        OpenChanged?.Invoke(open);
    }

    /// <summary>Open the panel on a tab: sky, weather or time.</summary>
    public bool OpenTab(string tab)
    {
        if (tab is not (SkyTab or WeatherTab or TimeTab))
            return false;
        ShowTab(tab);
        SetOpen(true);
        return true;
    }

    /// <summary>Give the map a sky or a weather by the name of its preset.</summary>
    public bool Use(string tab, string text) => tab switch
    {
        SkyTab => _sky.Use(text),
        WeatherTab => _weather.Use(text),
        _ => false,
    };

    private void ShowTab(string tab)
    {
        _tab = tab;
        PreviewSky = PreviewWeather = null;
        _tabs!.Select(tab);
        _sky.Visible = tab == SkyTab;
        _weather.Visible = tab == WeatherTab;
        _time.Visible = tab == TimeTab;
        _time.Tell();
    }

    private VmapEntity? _world;

    private void Write(params ReadOnlySpan<(string Key, string Value)> keys)
    {
        PreviewSky = PreviewWeather = null;
        if (_world is null || CommitOp is null)
            return;
        var ops = new List<IVmapOp>();
        foreach ((string key, string value) in keys)
            ops.Add(new SetEntityKeyOp(_world.Id, key, value));
        CommitOp(ops.Count == 1 ? ops[0] : new CompositeVmapOp("Change weather", ops));
    }

    /// <summary>Follow the open map. Called every frame; does nothing while the panel is closed.</summary>
    public void Sync(VmapDocument? doc, bool show)
    {
        bool want = show && _open && doc is not null;
        _world = doc?.Worldspawn();
        if (Visible != want)
            Visible = want;
        if (!want)
        {
            PreviewSky = PreviewWeather = null;
            return;
        }
        if (_tab == SkyTab)
        {
            _thumbs.Update();
            _sky.Show(Value(AtmoKeys.Sky));
            return;
        }
        string cycle = Value(AtmoKeys.Cycle);
        _cycling = cycle.Length > 0;
        _note.Visible = _cycling && _tab == WeatherTab;
        if (_tab == WeatherTab)
            _weather.Show(Value(AtmoKeys.Weather));
        else
            _time.Show(cycle);
    }

    private string Value(string key) => _world?.Fields.GetValueOrDefault(key) ?? "";

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (_tabs is null || _time is null)
            return;
        float s = HudScale;
        AnchorLeft = AnchorRight = AnchorTop = 0f;
        AnchorBottom = 1f;
        OffsetLeft = EditorHudStyle.Px(LeftPx, s);
        OffsetRight = OffsetLeft + EditorHudStyle.Px(WidthPx, s);
        OffsetTop = EditorHudStyle.Px(TopPx, s);
        OffsetBottom = -EditorHudStyle.Px(BottomPx, s);
        CustomMinimumSize = new Vector2(EditorHudStyle.Px(WidthPx, s), 0f);
        _tabs.HudScale = s;
        _note.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        _note.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Accent);
        _sky.ApplyScale(s);
        _weather.ApplyScale(s);
        _time.ApplyScale(s);
    }
}
