// The "Over time" tab of the Sky and Weather panel: a list of weathers that the map runs through again and again.
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Atmosphere;

internal sealed partial class AtmoCyclePage : VBoxContainer
{
    private const float ShortStep = 5f, LongStep = 600f, NewStep = 60f, LongFade = 120f;

    private readonly Label _intro, _pickHead, _hint;
    private readonly HFlowContainer _ready = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly HFlowContainer _presets = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly VBoxContainer _list = new() { MouseFilter = MouseFilterEnum.Ignore }, _content = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly HBoxContainer _fadeRow = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly HFlowContainer _actions = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly Label _fadeName, _fadeValue;
    private readonly HSlider _fade;
    private readonly EditorHudButton _add, _hold, _remove;
    private readonly List<(EditorHudButton Button, string Id)> _choices = new();
    private readonly List<EditorHudButton> _readyButtons = new();

    private readonly List<WeatherCycle.Step> _steps = new();
    private float _seconds = WeatherCycle.DefaultFade, _scale = 1f;
    private string _text = "\0";
    private int _selected;
    private bool _holding;

    /// <summary>Show one weather for now, or null to show the cycle again.</summary>
    public event Action<string?>? Previewed;

    /// <summary>The new cycle for the map. Empty removes it.</summary>
    public event Action<string>? Committed;

    public AtmoCyclePage()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        AddChild(scroll);
        _content.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scroll.AddChild(_content);

        _intro = Text("The map runs through these weathers in a loop. All players see the same weather at the same time. Start from one of these:");
        _content.AddChild(_ready);
        foreach (ReadyCycle c in ReadyCycles.All)
        {
            var b = new EditorHudButton(c.Title, compact: true) { TooltipText = c.Help };
            b.Pressed += () => Commit(c.Text);
            _ready.AddChild(b);
            _readyButtons.Add(b);
        }
        _content.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
        _content.AddChild(_list);

        _fadeName = new Label { Text = "Each change takes", MouseFilter = MouseFilterEnum.Ignore };
        _fadeValue = new Label { HorizontalAlignment = HorizontalAlignment.Right, MouseFilter = MouseFilterEnum.Ignore };
        _fade = Slider(0f, LongFade, v =>
        {
            _seconds = v;
            _fadeValue.Text = Clock(v);
        });
        _fadeRow.AddChild(_fadeName);
        _fadeRow.AddChild(_fade);
        _fadeRow.AddChild(_fadeValue);
        _content.AddChild(_fadeRow);

        _content.AddChild(_actions);
        _add = Button("Add weather", "Add a step after the selected one.", Add);
        _hold = Button("Hold selected", "Keep the selected weather on screen while you look at it.", () => Hold(!_holding));
        _remove = Button("Remove all", "The map keeps one weather, from the Weather tab.", () => Commit(""));
        _pickHead = Text("Weather of the selected step:");
        _content.AddChild(_presets);
        foreach (AtmoPreset p in AtmoCatalog.Weathers.Presets)
        {
            var b = new EditorHudButton(p.Title, compact: true) { TooltipText = p.Help };
            b.Pressed += () => Pick(p.Id);
            _presets.AddChild(b);
            _choices.Add((b, p.Id));
        }
        _hint = Text("To change the weather at an event instead, place a target_weather entity and fire it from a button or a trigger.");
    }

    private Label Text(string text)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = MouseFilterEnum.Ignore };
        _content.AddChild(label);
        return label;
    }

    private EditorHudButton Button(string label, string tip, Action run)
    {
        var b = new EditorHudButton(label, compact: true) { TooltipText = tip };
        b.Pressed += run;
        _actions.AddChild(b);
        return b;
    }

    private HSlider Slider(float min, float max, Action<float> move)
    {
        var s = new HSlider
        {
            MinValue = min, MaxValue = max, Step = 5f, FocusMode = FocusModeEnum.None, Scrollable = false, AllowGreater = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        bool dragging = false;
        s.DragStarted += () => dragging = true;
        s.DragEnded += changed =>
        {
            dragging = false;
            if (changed)
                Store();
        };
        s.ValueChanged += v =>
        {
            move((float)v);
            if (!dragging)
                Store();
        };
        return s;
    }

    private static string Clock(float seconds) => seconds < 60f ? $"{seconds:0} s" : $"{(int)seconds / 60}:{(int)seconds % 60:00}";

    // ---- the list ----------------------------------------------------------------------------------------------

    public void Show(string text)
    {
        if (text == _text)
            return;
        _text = text;
        _steps.Clear();
        _seconds = WeatherCycle.DefaultFade;
        if (WeatherCycle.Parse(text) is { } cycle)
        {
            _steps.AddRange(cycle.Steps);
            _seconds = cycle.Fade;
        }
        _selected = Math.Clamp(_selected, 0, Math.Max(_steps.Count - 1, 0));
        Rebuild();
    }

    private void Rebuild()
    {
        foreach (Node old in _list.GetChildren())
        {
            _list.RemoveChild(old);
            old.QueueFree();
        }
        for (int i = 0; i < _steps.Count; i++)
        {
            int at = i;
            WeatherCycle.Step step = _steps[i];
            var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _scale));
            var name = new EditorHudButton($"{i + 1}. {AtmoCatalog.Weathers.Find(step.PresetId)?.Title ?? step.PresetId}", compact: true, scale: _scale)
            {
                CustomMinimumSize = new Vector2(EditorHudStyle.Px(140, _scale), 0f),
                ContentAlignment = AlignmentMode.Begin,
                IsActive = i == _selected,
                TooltipText = "Select this step.",
            };
            name.Pressed += () => Select(at);
            var value = new Label
            {
                Text = Clock(step.Seconds),
                HorizontalAlignment = HorizontalAlignment.Right,
                CustomMinimumSize = new Vector2(EditorHudStyle.Px(48, _scale), 0f),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            Small(value, EditorHudPalette.DimText);
            HSlider time = Slider(ShortStep, LongStep, v =>
            {
                _steps[at] = _steps[at] with { Seconds = v };
                value.Text = Clock(v);
            });
            time.TooltipText = "How long this weather lasts.";
            time.SetValueNoSignal(step.Seconds);
            var gone = new EditorHudButton(null, EditorIconId.Close, compact: true, scale: _scale) { TooltipText = "Remove this step." };
            gone.Pressed += () =>
            {
                _steps.RemoveAt(at);
                Store();
            };
            row.AddChild(name);
            row.AddChild(time);
            row.AddChild(value);
            row.AddChild(gone);
            _list.AddChild(row);
        }
        bool any = _steps.Count > 0;
        _fade.SetValueNoSignal(_seconds);
        _fadeValue.Text = Clock(_seconds);
        _fadeRow.Visible = _hold.Visible = _remove.Visible = _pickHead.Visible = _presets.Visible = any;
        _add.Disabled = _steps.Count >= WeatherCycle.MaxSteps;
        if (!any)
            _holding = false;
        foreach ((EditorHudButton b, string id) in _choices)
            b.IsActive = any && id == _steps[_selected].PresetId;
        Tell();
    }

    private void Select(int at)
    {
        _selected = at;
        Rebuild();
    }

    private void Add()
    {
        int at = _steps.Count == 0 ? 0 : _selected + 1;
        _steps.Insert(at, new WeatherCycle.Step(_steps.Count == 0 ? "clear" : "rain", NewStep));
        _selected = at;
        Store();
    }

    private void Pick(string id)
    {
        if (_selected >= _steps.Count)
            return;
        _steps[_selected] = _steps[_selected] with { PresetId = id };
        Store();
    }

    private void Store() => Commit(_steps.Count == 0 ? "" : new WeatherCycle(_steps.ToArray(), _seconds).ToString());

    private void Commit(string text)
    {
        Committed?.Invoke(text);
        // Read it back from the map in the next frame, also when the map refused the change.
        _text = "\0";
    }

    private void Hold(bool on)
    {
        _holding = on && _steps.Count > 0;
        Tell();
    }

    /// <summary>Tell the scene what to show. Also called when this tab opens.</summary>
    public void Tell()
    {
        _hold.IsActive = _holding;
        if (IsVisibleInTree())
            Previewed?.Invoke(_holding && _selected < _steps.Count ? _steps[_selected].PresetId : null);
    }

    private void Small(Label l, Color color)
    {
        l.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _scale));
        l.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
    }

    public void ApplyScale(float scale)
    {
        _scale = scale;
        _content.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, scale));
        foreach (Label l in new[] { _intro, _pickHead, _hint, _fadeValue })
            Small(l, EditorHudPalette.DimText);
        Small(_fadeName, EditorHudPalette.Text);
        _fadeName.CustomMinimumSize = new Vector2(EditorHudStyle.Px(140, scale), 0f);
        _fadeValue.CustomMinimumSize = new Vector2(EditorHudStyle.Px(48, scale), 0f);
        foreach (EditorHudButton b in _choices.Select(c => c.Button).Concat(_readyButtons).Concat([_add, _hold, _remove]))
            b.HudScale = scale;
        Rebuild();
    }
}
