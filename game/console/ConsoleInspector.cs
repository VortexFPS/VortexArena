using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Client;

namespace VortexArena.Game.Console;

/// <summary>
/// The console's live inspector: frame times, the connection, and cvars to edit in place. It is its own node so
/// that it can stop entirely: unless the console is down and the pane showing, its <c>_Process</c> does not run.
/// </summary>
public partial class ConsoleInspector : Control
{
    private const int MaxCvarRows = 60;
    private const int GraphFrames = 160;
    private const float GraphTopMs = 50f;
    private const float TargetMs = 1000f / 60f;

    private readonly ConsoleInspectorState _state = new();
    private readonly ConsoleRateMeter _rates = new();
    private readonly Button[] _tabs = new Button[3];
    private readonly List<CvarRow> _rows = new();
    private readonly List<string> _listed = new();

    private Control _canvas = null!;
    private Control _cvarPage = null!;
    private LineEdit _filter = null!;
    private Label _filterCount = null!;
    private VBoxContainer _rowBox = null!;

    private Font? _font;
    private int _px;
    private float _lineHeight = 16f;
    private ConsoleLiveStats _stats = ConsoleLiveStats.None;
    private bool _listDirty = true;

    /// <summary>Filled by the overlay, one sample a frame while the console is open.</summary>
    public ConsoleFrameStats Frames { get; init; } = new();

    public Func<ConsoleLiveStats>? Stats;
    public CvarService? Cvars;

    /// <summary>Runs a console line, as if it had been typed.</summary>
    public Action<string>? Run;

    /// <summary>Editing is over; the input line wants the keyboard back.</summary>
    public Action? DoneEditing;

    private sealed record CvarRow(string Name, Label Label, Control Editor, Button Reset);

    public override void _Ready()
    {
        SetProcess(false);
        Visible = false;
        ClipContents = true;
        MouseFilter = MouseFilterEnum.Stop;

        // A plain Control passes no minimum size up, so nothing in here can make the console wider or taller.
        var column = new VBoxContainer { Name = "Column" };
        column.SetAnchorsPreset(LayoutPreset.FullRect);
        column.AddThemeConstantOverride("separation", 3);
        AddChild(column);

        var tabs = new HBoxContainer { Name = "Tabs" };
        tabs.AddThemeConstantOverride("separation", 2);
        column.AddChild(tabs);
        string[] captions = { "Perf", "Net", "Cvars" };
        for (int i = 0; i < captions.Length; i++)
        {
            var tab = (ConsoleInspectorTab)i;
            Button button = ConsoleLook.Style(new Button { Text = captions[i], ToggleMode = true, SizeFlagsHorizontal = SizeFlags.ExpandFill });
            button.Pressed += () => Select(tab);
            tabs.AddChild(button);
            _tabs[i] = button;
        }

        _canvas = new Control { Name = "Readings", SizeFlagsVertical = SizeFlags.ExpandFill, ClipContents = true, MouseFilter = MouseFilterEnum.Pass };
        _canvas.Draw += DrawReadings;
        column.AddChild(_canvas);

        _cvarPage = new Control { Name = "Cvars", SizeFlagsVertical = SizeFlags.ExpandFill, ClipContents = true, MouseFilter = MouseFilterEnum.Pass };
        column.AddChild(_cvarPage);
        var page = new VBoxContainer();
        page.SetAnchorsPreset(LayoutPreset.FullRect);
        page.AddThemeConstantOverride("separation", 2);
        _cvarPage.AddChild(page);
        _filter = ConsoleLook.Style(new LineEdit { Name = "CvarFilter", PlaceholderText = "Find a cvar" });
        _filter.TextChanged += _ => { _listDirty = true; };
        _filter.TextSubmitted += _ => DoneEditing?.Invoke();
        page.AddChild(_filter);
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        page.AddChild(scroll);
        _rowBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _rowBox.AddThemeConstantOverride("separation", 1);
        scroll.AddChild(_rowBox);
        _filterCount = new Label { ClipText = true };
        _filterCount.AddThemeColorOverride("font_color", ConsoleLook.Dim);
        page.AddChild(_filterCount);

        Select(ConsoleInspectorTab.Perf);
    }

    public void SetFont(Font font, int px)
    {
        _font = font;
        _px = px;
        _lineHeight = MathF.Ceiling(ConsoleLook.LineHeight(font, px)) + 1f;
        foreach (Button tab in _tabs)
            ConsoleLook.SetFont(tab, font, px);
        ConsoleLook.SetFont(_filter, font, px);
        ConsoleLook.SetFont(_filterCount, font, px);
        foreach (CvarRow row in _rows)
            SetRowFont(row);
    }

    /// <summary>Start or stop the pane. The only place its <c>_Process</c> is switched.</summary>
    public void Refresh(bool consoleOpen, bool shown)
    {
        if (Visible != shown)
            Visible = shown;
        if (!_state.Update(consoleOpen, shown))
            return;
        SetProcess(_state.IsActive);
        _rates.Reset();
        _listDirty = true;
    }

    /// <summary>A cvar changed somewhere, so the list of changed ones may be another now. Any thread may say so.</summary>
    public void MarkCvarsChanged() => _listDirty = true;

    private void Select(ConsoleInspectorTab tab)
    {
        _state.Select(tab);
        for (int i = 0; i < _tabs.Length; i++)
            _tabs[i].SetPressedNoSignal(i == (int)tab);
        _canvas.Visible = tab != ConsoleInspectorTab.Cvars;
        _cvarPage.Visible = tab == ConsoleInspectorTab.Cvars;
        _canvas.QueueRedraw();
    }

    public override void _Process(double delta)
    {
        using var _scope = Prof.Sample("console.inspector");
        double now = Time.GetTicksUsec() / 1e6; // capture-audit: dev console inspector refresh cadence; console is closed during capture
        if (!_state.Tick(now))
            return;
        if (_state.Tab == ConsoleInspectorTab.Cvars)
        {
            UpdateCvars();
            return;
        }
        _stats = Stats?.Invoke() ?? ConsoleLiveStats.None;
        _rates.Update(now, _stats.BytesIn, _stats.BytesOut);
        _canvas.QueueRedraw();
    }

    // ---------------------------------------------------------------------------------------------
    //  Perf and Net: the chosen one first, the other below it when there is room
    // ---------------------------------------------------------------------------------------------

    private void DrawReadings()
    {
        if (_font is null)
            return;
        float height = _canvas.Size.Y, perf = _lineHeight * 7.5f + 12f, net = _lineHeight * 7f + 12f;
        bool both = height >= perf + net + 4f;
        if (_state.Tab == ConsoleInspectorTab.Perf)
        {
            DrawPerf(0f, both ? perf : height);
            if (both)
                DrawNet(perf + 4f, net);
        }
        else
        {
            DrawNet(0f, both ? net : height);
            if (both)
                DrawPerf(net + 4f, perf);
        }
    }

    private void DrawPerf(float top, float height)
    {
        (float fps, float mean, float worst, float low) = Frames.Summarise();
        float y = Card(top, height, "Frame time");
        Row(ref y, "FPS", fps > 0f ? Num(fps, "0") : "-", FpsColor(fps));
        Row(ref y, "Frame", Frames.Count > 0 ? $"{Num(Frames.LastMs, "0.0")} ms, avg {Num(mean, "0.0")}" : "-", ConsoleLook.Text);
        Row(ref y, "1% low", low > 0f ? $"{Num(low, "0")} fps, worst {Num(worst, "0.0")} ms" : "-", FpsColor(low));
        Row(ref y, "Hitches", FrameProfiler.Instance is { } profiler
            ? profiler.SessionHitchCount.ToString(CultureInfo.InvariantCulture) : "-", ConsoleLook.Text);

        // The last frames, newest at the right, with the 60 fps line across.
        var graph = new Rect2(6f, y + 2f, _canvas.Size.X - 12f, top + height - y - 8f);
        if (graph.Size.Y < 8f || graph.Size.X < 20f)
            return;
        _canvas.DrawRect(graph, new Color(0f, 0f, 0f, 0.3f));
        int shown = Math.Min(Math.Min(GraphFrames, Frames.Count), (int)graph.Size.X);
        float step = graph.Size.X / Math.Min(GraphFrames, (int)graph.Size.X);
        for (int age = 0; age < shown; age++)
        {
            float ms = Frames.At(age);
            float bar = Math.Clamp(ms / GraphTopMs, 0.02f, 1f) * graph.Size.Y;
            _canvas.DrawRect(new Rect2(graph.End.X - (age + 1) * step, graph.End.Y - bar, Math.Max(1f, step - 0.5f), bar),
                new Color(ms > TargetMs * 2f ? ConsoleLook.Bad : ms > TargetMs * 1.1f ? ConsoleLook.Warn : ConsoleLook.Good, 0.8f));
        }
        float line = graph.End.Y - TargetMs / GraphTopMs * graph.Size.Y;
        _canvas.DrawRect(new Rect2(graph.Position.X, line, graph.Size.X, 1f), new Color(ConsoleLook.Text, 0.35f));
    }

    private void DrawNet(float top, float height)
    {
        float y = Card(top, height, "Network");
        if (!_stats.InMatch)
        {
            Row(ref y, "Not in a match", "", ConsoleLook.Dim);
            return;
        }
        Row(ref y, "Ping", _stats.PingMs >= 0 ? $"{_stats.PingMs.ToString(CultureInfo.InvariantCulture)} ms" : "-",
            _stats.PingMs > 150 ? ConsoleLook.Bad : _stats.PingMs > 80 ? ConsoleLook.Warn : ConsoleLook.Text);
        Row(ref y, "Loss", _stats.LossPercent >= 0f ? Num(_stats.LossPercent, "0.0") + " %" : "-",
            _stats.LossPercent > 5f ? ConsoleLook.Bad : _stats.LossPercent > 1f ? ConsoleLook.Warn : ConsoleLook.Text);
        Row(ref y, "In / out", _rates.InKbps >= 0
            ? $"{Num((float)_rates.InKbps, "0")} / {Num((float)_rates.OutKbps, "0")} kbps" : "-", ConsoleLook.Text);
        Row(ref y, "Server", _stats.Server.Length > 0 ? _stats.Server : "-", ConsoleLook.Text);
        Row(ref y, "Map", _stats.Map.Length > 0 ? _stats.Map : "-", ConsoleLook.Text);
        Row(ref y, "Mode", _stats.Mode.Length > 0 ? _stats.Mode : "-", ConsoleLook.Text);
    }

    private float Card(float top, float height, string title)
    {
        var box = new Rect2(0f, top, _canvas.Size.X, height);
        _canvas.DrawRect(box, ConsoleLook.Card);
        _canvas.DrawRect(new Rect2(0.5f, top + 0.5f, box.Size.X - 1f, height - 1f), new Color(ConsoleLook.Border, 0.4f), filled: false);
        Put(title, 6f, top + 3f, ConsoleLook.Accent, box.Size.X - 12f);
        return top + 3f + _lineHeight;
    }

    private void Row(ref float y, string name, string value, Color color)
    {
        float label = _font!.GetStringSize("In / out  ", HorizontalAlignment.Left, -1, _px).X;
        Put(name, 6f, y, ConsoleLook.Dim, value.Length == 0 ? _canvas.Size.X - 12f : label);
        Put(value, 6f + label, y, color, _canvas.Size.X - 12f - label);
        y += _lineHeight;
    }

    private void Put(string text, float x, float y, Color color, float width)
    {
        float character = Math.Max(1f, _font!.GetStringSize("0", HorizontalAlignment.Left, -1, _px).X);
        text = ConsoleLook.Clip(text, (int)(width / character));
        if (text.Length > 0)
            _canvas.DrawString(_font, new Vector2(x, y + ConsoleLook.Baseline(_font, _px, _lineHeight)), text,
                HorizontalAlignment.Left, -1, _px, color);
    }

    private static string Num(float value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    private static Color FpsColor(float fps)
        => fps <= 0f ? ConsoleLook.Dim : fps < 30f ? ConsoleLook.Bad : fps < 55f ? ConsoleLook.Warn : ConsoleLook.Good;

    // ---------------------------------------------------------------------------------------------
    //  Cvars
    // ---------------------------------------------------------------------------------------------

    private void UpdateCvars()
    {
        if (Cvars is not { } cvars)
            return;
        // Rows are not replaced under somebody typing into one of them.
        if (_listDirty && !_rows.Exists(r => r.Editor.HasFocus()))
        {
            _listDirty = false;
            List<string> names = ConsoleQuickCvars.Select(cvars, _filter.Text, MaxCvarRows, out int total);
            _filterCount.Text = total > names.Count ? $"{names.Count} of {total}" : $"{total} cvars";
            if (!names.SequenceEqual(_listed))
                RebuildRows(cvars, names);
        }
        foreach (CvarRow row in _rows)
        {
            string value = cvars.GetString(row.Name);
            bool modified = cvars.IsModified(row.Name);
            if (row.Editor is LineEdit edit)
            {
                if (!edit.HasFocus() && edit.Text != value)
                    edit.Text = value;
            }
            else if (row.Editor is Button button && button.Text != value)
            {
                button.Text = value;
            }
            if (row.Reset.Visible != modified || row.Label.SelfModulate == default)
            {
                row.Reset.Visible = modified;
                row.Label.SelfModulate = modified ? ConsoleLook.Good : ConsoleLook.Text;
            }
        }
    }

    private void RebuildRows(CvarService cvars, List<string> names)
    {
        foreach (Node child in _rowBox.GetChildren())
        {
            _rowBox.RemoveChild(child);
            child.QueueFree();
        }
        _rows.Clear();
        _listed.Clear();
        _listed.AddRange(names);
        foreach (string name in names)
        {
            var line = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            line.AddThemeConstantOverride("separation", 3);
            _rowBox.AddChild(line);
            var label = new Label
            {
                Text = name, ClipText = true, SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.7f,
                TooltipText = name + "\n" + Log.StripColors(cvars.GetDescription(name)), MouseFilter = MouseFilterEnum.Pass,
                SelfModulate = default,          // coloured by the first update
            };
            line.AddChild(label);

            Control editor;
            if (!ConsoleQuickCvars.IsReadOnly(cvars, name) && ConsoleQuickCvars.IsSwitch(cvars, name))
            {
                Button flip = ConsoleLook.Style(new Button { TooltipText = "Switch between 0 and 1" });
                flip.Pressed += () => Set(name, cvars.GetString(name) == "0" ? "1" : "0");
                editor = flip;
            }
            else
            {
                LineEdit edit = ConsoleLook.Style(new LineEdit { Editable = !ConsoleQuickCvars.IsReadOnly(cvars, name) });
                edit.TextSubmitted += text =>
                {
                    Set(name, text);
                    DoneEditing?.Invoke();
                };
                // Left without Enter: put back what the cvar really holds.
                edit.FocusExited += () => edit.Text = cvars.GetString(name);
                editor = edit;
            }
            editor.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            line.AddChild(editor);

            Button reset = ConsoleLook.Style(new Button { Text = "×", Visible = false, TooltipText = "Back to the default" });
            reset.Pressed += () => Set(name, cvars.GetDefault(name));
            line.AddChild(reset);

            var row = new CvarRow(name, label, editor, reset);
            _rows.Add(row);
            SetRowFont(row);
        }
    }

    private void Set(string name, string value)
    {
        if (Cvars?.GetString(name) != value)
            Run?.Invoke(ConsoleQuickCvars.SetCommand(name, value));
    }

    private void SetRowFont(CvarRow row)
    {
        if (_font is null)
            return;
        ConsoleLook.SetFont(row.Label, _font, _px);
        ConsoleLook.SetFont(row.Editor, _font, _px);
        ConsoleLook.SetFont(row.Reset, _font, _px);
    }
}
