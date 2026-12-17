using System;
using Godot;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Hud;

/// <summary>
/// [T63·P2] Demo-replay time-control bar (demo-replay-and-spectator.md §9): a bottom-of-screen strip with a
/// draggable scrub slider, rewind, play/pause, a speed selector, and a time readout over an
/// <see cref="IReplayTimeline"/> (the local single-viewer case). Visible only in a replay.
///
/// <para>[T76] Everything it does is a console command. Keys come from the replay key layer
/// (<see cref="ReplayKeyLayer"/>, edited with <c>demo_bind</c>/<c>demo_unbind</c>: P pause, [ ] slower/faster,
/// comma/period step one tick, R rewind, PgUp/PgDn ±5 s, Home to the start) and the buttons run the same
/// commands, so anything the bar can do a cfg, an alias or a <c>demo_at</c> script can do too. Only the scrub
/// slider talks to the timeline directly (one seek per drag event; routing that through the console would print a
/// line per pixel). The old bar's defects are gone with it: its controls no longer take keyboard focus (a clicked
/// slider used to eat the arrow keys and step 0.001 s per press), and its own speed index no longer disagrees with
/// a speed set from the console.</para>
/// </summary>
public partial class ReplayControlBar : Control
{
    /// <summary>The timeline this bar shows and scrubs. Set by the host before the node enters the tree.</summary>
    public IReplayTimeline? Timeline { get; set; }

    /// <summary>The replay key layer (host-owned so <c>demo_bind</c> edits the same table). Null = no keys.</summary>
    public ReplayKeyLayer? Keys { get; set; }

    /// <summary>Runs a console command line (host: the shared interpreter's ExecuteLine, so aliases work).</summary>
    public Action<string>? RunCommand { get; set; }

    /// <summary>[T75] The camera-path editor's key layer (<c>campath_bind</c>), consulted before <see cref="Keys"/> while
    /// <see cref="EditorOpen"/> says the editor is open, and never otherwise.</summary>
    public ReplayKeyLayer? EditorKeys { get; set; }

    public Func<bool>? EditorOpen { get; set; }

    /// <summary>[T75] Where the scrub slider is on screen: the editor's keyframe strip sits on it.</summary>
    public Rect2 ScrubGlobalRect => _scrub is not null && IsInsideTree() && Visible ? _scrub.GetGlobalRect() : default;

    private HSlider _scrub = null!;
    private Label _time = null!;
    private Label _speed = null!;
    private Button _playPause = null!;
    private bool _syncing;        // guard: distinguish our programmatic slider writes from a user drag

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always; // keep scrubbing alive even when the tree is paused (Esc menu)
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;  // the root is click-through; only the panel below captures the mouse

        var panel = new PanelContainer
        {
            // a centred strip ~12 px off the bottom
            AnchorLeft = 0.5f, AnchorRight = 0.5f, AnchorTop = 1f, AnchorBottom = 1f,
            OffsetLeft = -460, OffsetRight = 460, OffsetTop = -64, OffsetBottom = -12,
            MouseFilter = MouseFilterEnum.Stop,
        };
        var bg = new StyleBoxFlat { BgColor = new Color(0f, 0f, 0f, 0.55f), CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6 };
        bg.SetContentMarginAll(8);
        panel.AddThemeStyleboxOverride("panel", bg);
        AddChild(panel);

        var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);
        panel.AddChild(row);

        _time = new Label { Text = "0:00 / 0:00", CustomMinimumSize = new Vector2(120, 0), VerticalAlignment = VerticalAlignment.Center };
        row.AddChild(_time);

        // FocusMode None: a clicked slider used to keep keyboard focus, so the arrow keys moved it by its Step
        // (0.001 s) instead of reaching the binds — the "slider steals the arrows" defect.
        _scrub = new HSlider
        {
            MinValue = 0, MaxValue = 1, Step = 0.01, SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter, FocusMode = FocusModeEnum.None,
        };
        _scrub.ValueChanged += OnScrubChanged;
        row.AddChild(_scrub);

        row.AddChild(MakeButton("◀◀", "demo_speed -1", "Rewind"));
        _playPause = MakeButton("❚❚", "demo_pause", "Play / Pause");
        row.AddChild(_playPause);
        row.AddChild(MakeButton("«", "demo_slower", "Slower"));
        _speed = new Label { Text = "1×", CustomMinimumSize = new Vector2(56, 0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        row.AddChild(_speed);
        row.AddChild(MakeButton("»", "demo_faster", "Faster"));

        Visible = Timeline is not null;
    }

    private Button MakeButton(string text, string command, string tooltip)
    {
        var b = new Button
        {
            Text = text, TooltipText = $"{tooltip} ({command})", CustomMinimumSize = new Vector2(44, 36),
            FocusMode = FocusModeEnum.None, // never hold keyboard focus (Space/Enter would re-press it)
        };
        b.Pressed += () => RunCommand?.Invoke(command);
        return b;
    }

    public override void _Process(double delta)
    {
        if (Timeline is not { } timeline) return;
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("replay.bar"); // house rule: per-frame node → scoped

        double dur = Math.Max(0.001, timeline.Duration);
        double now = timeline.Time;
        _syncing = true;
        if (Math.Abs(_scrub.MaxValue - dur) > 1e-6) _scrub.MaxValue = dur;
        _scrub.Value = Math.Clamp(now, 0, dur);
        _syncing = false;

        _time.Text = $"{Fmt(now)} / {Fmt(timeline.Duration)}";
        _speed.Text = SpeedText(timeline);
        _playPause.Text = timeline.Paused ? "▶" : "❚❚";
    }

    private void OnScrubChanged(double value)
    {
        if (_syncing || Timeline is null) return; // ignore our own _Process writes — only react to user drags
        Timeline.Seek(value);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (Timeline is null || Keys is null || RunCommand is null) return;
        if (@event is not InputEventKey { Pressed: true, Echo: false } k) return;
        if (VortexArena.Game.Console.ConsoleState.IsOpen || ChatPrompt.IsOpen) return;
        string? typed = k.Unicode > 32 ? char.ConvertFromUtf32((int)k.Unicode) : null;
        string? key = VortexArena.Game.Console.BindInput.EventKey(k);
        string? command = (EditorOpen?.Invoke() == true ? EditorKeys?.Lookup(key, typed) : null) ?? Keys.Lookup(key, typed);
        if (command is null) return; // not a replay key: the normal binds get it (free-fly WASD, arrows, F…)
        RunCommand(command);
        GetViewport().SetInputAsHandled();
    }

    /// <summary>"❚❚" paused, "◀1×" rewinding, "2×" forward. [T76] The timeline flips a rewind that reaches the
    /// start to paused-forward, so this no longer sticks on "◀1×" over a frozen first frame.</summary>
    internal static string SpeedText(IReplayTimeline timeline)
    {
        if (timeline.Paused) return "❚❚";
        float speed = timeline.Speed;
        if (speed < 0f) return $"◀{(-speed):0.##}×";
        return $"{speed:0.##}×";
    }

    private static string Fmt(double seconds)
    {
        if (!(seconds > 0)) seconds = 0;
        int total = (int)seconds;
        return $"{total / 60}:{total % 60:00}";
    }
}
