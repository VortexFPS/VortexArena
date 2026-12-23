using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Hud;

/// <summary>
/// [T63·P2] Demo-replay time-control bar (demo-replay-and-spectator.md §9): a bottom-of-screen strip with a
/// draggable scrub slider, rewind, play/pause, a speed selector, and a time readout over an
/// <see cref="IReplayTimeline"/> (the local single-viewer case). Visible only in a replay.
///
/// <para>[T76] Everything it does is a console command. Keys come from the replay key layer
/// (<see cref="ReplayKeyLayer"/>, edited with <c>demo_bind</c>/<c>demo_unbind</c>: Space/P pause, -/+ slower/faster,
/// comma/period step one tick, R rewind, PgUp/PgDn ±5 s, Home to the start) and the buttons run the same
/// commands, so anything the bar can do a cfg, an alias or a <c>demo_at</c> script can do too. Only the scrub
/// slider talks to the timeline directly (one seek per drag event; routing that through the console would print a
/// line per pixel). The old bar's defects are gone with it: its controls no longer take keyboard focus (a clicked
/// slider used to eat the arrow keys and step 0.001 s per press), and its own speed index no longer disagrees with
/// a speed set from the console.</para>
///
/// <para>[T80] A remote relay viewer gets the same bar over a <see cref="VortexArena.Net.Relay.RelayTimelineProxy"/>:
/// a timeline that is a moving window (<see cref="IReplayLiveWindow"/>) rather than <c>[0, Duration]</c>. The scrub then
/// spans what the relay holds (buffer start to live edge), a LIVE button runs <c>demo_live</c> and lights while the
/// viewer follows the live picture, the time readout says how far behind live the viewer is, and the marker ticks
/// (<see cref="IReplayTimelineMarks"/>) are drawn over the slider. The bar stays hidden until the relay has sent the
/// window. A local replay's timeline implements neither interface and its bar is unchanged.</para>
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

    /// <summary>True while the HUD's health/ammo strip is up (following a player): the bar then sits above it.</summary>
    public Func<bool>? AboveHud { get; set; }

    // ---- [match events] the event strip above the bar (the 2026-12-21 round) ------------------------------------

    /// <summary>The host's filter (shared with <c>demo_events</c>). Null = no event strip.</summary>
    public ReplayEventFilter? EventFilter { get; set; }

    /// <summary>The followed player (replay id, 0 in free flight) and the team the strip is seen from.</summary>
    public Func<(int Followed, int Team)>? EventPerspective { get; set; }

    /// <summary>The kind mask (<see cref="ReplayEventFilter.KindMask"/>) from <c>cl_replay_events_hide</c>.</summary>
    public Func<uint>? EventKindMask { get; set; }

    /// <summary>Show or hide one kind (writes <c>cl_replay_events_hide</c>).</summary>
    public Action<MatchEventKind, bool>? SetEventKindShown { get; set; }

    /// <summary><c>cl_replay_events</c>: the strip at all (the perf A/B switch, and for people who want a bare bar).</summary>
    public Func<bool>? ShowEvents { get; set; }

    /// <summary>Player name and team for a replay id (the scoreboard's rows).</summary>
    public Func<int, (string Name, int Team)?>? PlayerInfo { get; set; }

    /// <summary>The players the filter list offers.</summary>
    public Func<IEnumerable<(int Id, string Name, int Team)>>? EventPlayers { get; set; }

    /// <summary>True while the cursor is free over the replay (Tab held).</summary>
    public Func<bool>? Pointing { get; set; }

    /// <summary>[match events] Whether other players' actions (enemies' pickups, joins, leaves) show beside the watched
    /// player's events, and the switch for it
    /// (the filter list's checkbox; <c>cl_replay_events_others</c>).</summary>
    public Func<bool>? ShowOthers { get; set; }
    public Action<bool>? SetShowOthers { get; set; }

    /// <summary>[match events] Whether global events the watched player is not part of show, and its switch
    /// (<c>cl_replay_events_global</c>).</summary>
    public Func<bool>? ShowGlobal { get; set; }
    public Action<bool>? SetShowGlobal { get; set; }

    private ReplayEventStrip? _strip;
    private ReplayEventFilterPopup? _eventPopup;
    private Button? _eventsButton;

    private PanelContainer _panel = null!;
    private HSlider _scrub = null!;
    private Label _time = null!;
    private Label _speed = null!;
    private Button _playPause = null!;
    private Button _live = null!;
    private MarkTicks _ticks = null!;
    private bool _syncing;        // guard: distinguish our programmatic slider writes from a user drag

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always; // keep scrubbing alive even when the tree is paused (Esc menu)
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect); // anchors alone keep the 0x0 rect: everything below lands off screen
        MouseFilter = MouseFilterEnum.Ignore;  // the root is click-through; only the panel below captures the mouse

        var panel = _panel = new PanelContainer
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
        // [T80] Marker ticks over the slider: drawn by a click-through child, so the slider still gets every drag.
        // Behind the slider (ShowBehindParent), so the grabber is drawn over a tick rather than under it.
        _ticks = new MarkTicks { MouseFilter = MouseFilterEnum.Ignore, ShowBehindParent = true };
        _ticks.SetAnchorsPreset(LayoutPreset.FullRect);
        _scrub.AddChild(_ticks);

        row.AddChild(MakeButton("◀◀", "demo_speed -1", "Rewind"));
        _playPause = MakeButton("❚❚", "demo_pause", "Play / Pause");
        row.AddChild(_playPause);
        row.AddChild(MakeButton("«", "demo_slower", "Slower"));
        _speed = new Label { Text = "1×", CustomMinimumSize = new Vector2(56, 0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        row.AddChild(_speed);
        row.AddChild(MakeButton("»", "demo_faster", "Faster"));
        // [T80] Back to the live picture: a relay viewer's only (a local replay has no live edge).
        _live = MakeButton("LIVE", "demo_live", "Go live");
        _live.CustomMinimumSize = new Vector2(64, 36);
        _live.Visible = Timeline is IReplayLiveWindow;
        row.AddChild(_live);

        // [match events] The strip above the bar, and the button that opens its filter list.
        if (EventFilter is not null)
        {
            _strip = new ReplayEventStrip
            {
                Name = "EventStrip", PlayerInfo = PlayerInfo, Pointing = Pointing,
                Seek = t => RunCommand?.Invoke(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"demo_seek {t:0.###}")),
                Follow = id => RunCommand?.Invoke(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"camera_follow {id}")),
            };
            AddChild(_strip);
            _eventsButton = MakeButton("☰", "", "Event filter");
            _eventsButton.TooltipText = "Which events show above the bar (demo_events)";
            _eventsButton.Visible = false;
            _eventsButton.Pressed += OpenEventFilter;
            row.AddChild(_eventsButton);
            _eventPopup = new ReplayEventFilterPopup
            {
                Name = "EventFilter", Filter = EventFilter, Players = EventPlayers, SetKindShown = SetEventKindShown,
                Others = ShowOthers, SetOthers = SetShowOthers, Global = ShowGlobal, SetGlobal = SetShowGlobal,
                KindShown = k => ((EventKindMask?.Invoke() ?? ReplayEventFilter.AllKinds) & ReplayEventFilter.Bit(k)) != 0,
            };
            AddChild(_eventPopup);
        }

        Visible = Timeline is not null && WindowReady(Timeline);
    }

    /// <summary>[T80] A live window shows nothing until its bounds are known (a relay viewer before the first state).</summary>
    private static bool WindowReady(IReplayTimeline timeline) => timeline is not IReplayLiveWindow w || w.WindowKnown;

    private Button MakeButton(string text, string command, string tooltip)
    {
        var b = new Button
        {
            Text = text, TooltipText = $"{tooltip} ({command})", CustomMinimumSize = new Vector2(44, 36),
            FocusMode = FocusModeEnum.None, // never hold keyboard focus (Space/Enter would re-press it)
        };
        if (command.Length > 0)
            b.Pressed += () => RunCommand?.Invoke(command);
        return b;
    }

    public override void _Process(double delta)
    {
        if (Timeline is not { } timeline) return;
        if (!ProcessBar(timeline, out bool hasEvents, out double lo, out double hi))
            return;
        // [match events] Its own top-level scope (FrameProfiler.TopLevelNodeScopes), after replay.bar's has closed, so
        // the strip is its own line and counted once.
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("replay.events");
        UpdateEventStrip(timeline, hasEvents, lo, hi);
    }

    /// <summary>The bar itself (slider, readouts, ticks), under <c>replay.bar</c>. False while the window is unknown.</summary>
    private bool ProcessBar(IReplayTimeline timeline, out bool hasEvents, out double lo, out double hi)
    {
        using var _scope = VortexArena.Game.Client.FrameProfiler.Scope("replay.bar"); // house rule: per-frame node → scoped
        hasEvents = false;
        lo = hi = 0;

        bool ready = WindowReady(timeline);
        if (Visible != ready) Visible = ready;
        if (!ready) return false;

        float anchor = AboveHud?.Invoke() == true ? 0.87f : 1f; // the strip starts at 0.87 of the screen's height
        if (_panel.AnchorTop != anchor)
        {
            _panel.AnchorTop = _panel.AnchorBottom = anchor;
            (_panel.OffsetTop, _panel.OffsetBottom) = anchor < 1f ? (-56f, -4f) : (-64f, -12f);
        }

        double now = timeline.Time;
        (lo, hi) = ReplayBarLayout.ScrubRange(timeline);
        _syncing = true;
        if (Math.Abs(_scrub.MinValue - lo) > 1e-6) _scrub.MinValue = lo;
        if (Math.Abs(_scrub.MaxValue - hi) > 1e-6) _scrub.MaxValue = hi;
        _scrub.Value = Math.Clamp(now, lo, hi);
        _syncing = false;

        _time.Text = ReplayBarLayout.TimeText(timeline);
        _speed.Text = SpeedText(timeline);
        _playPause.Text = timeline.Paused ? "▶" : "❚❚";
        if (timeline is IReplayLiveWindow window)
        {
            // Lit while following the live picture; dimmed (and clickable) while behind it.
            _live.Modulate = window.AtLiveEdge ? new Color(1f, 0.35f, 0.3f) : new Color(0.75f, 0.75f, 0.75f, 0.8f);
        }
        hasEvents = timeline is IReplayMatchEvents { MatchEvents.Count: > 0 };
        _ticks.AutoTicks = !hasEvents || _strip is null; // the strip replaces the anonymous automatic ticks
        if (timeline is IReplayTimelineMarks marks)
            _ticks.SetMarks(marks, lo, hi, GrabberInset());
        return true;
    }

    /// <summary>[match events] Place the strip over the slider's span, just above the panel, and hand it this frame's
    /// inputs (it does nothing unless one of them changed).</summary>
    private void UpdateEventStrip(IReplayTimeline timeline, bool hasEvents, double lo, double hi)
    {
        if (_strip is null || EventFilter is null)
            return;
        if (_eventsButton is not null && _eventsButton.Visible != hasEvents)
            _eventsButton.Visible = hasEvents;
        bool show = hasEvents && ShowEvents?.Invoke() != false;
        if (_strip.Visible != show)
            _strip.Visible = show;
        if (!show)
            return;
        Rect2 scrub = _scrub.GetGlobalRect();
        Vector2 origin = GetGlobalRect().Position;
        float panelTop = _panel.GetGlobalRect().Position.Y - origin.Y;
        float h = ReplayEventStrip.StripHeight;
        var pos = new Vector2(scrub.Position.X - origin.X, panelTop - h - 2f);
        if (_strip.Position != pos) _strip.Position = pos;
        var size = new Vector2(scrub.Size.X, h);
        if (_strip.Size != size) _strip.Size = size;
        float lineDrop = scrub.Position.Y - origin.Y + scrub.Size.Y * 0.5f - (pos.Y + h);
        (int followed, int team) = EventPerspective?.Invoke() ?? (0, 0);
        EventFilter.SetPerspective(followed, team, EventKindMask?.Invoke() ?? ReplayEventFilter.AllKinds,
            ShowOthers?.Invoke() ?? false, ShowGlobal?.Invoke() ?? false);
        _strip.Refresh(timeline as IReplayMatchEvents, EventFilter, lo, hi, GrabberInset(), lineDrop);
    }

    private void OpenEventFilter()
    {
        if (_eventPopup is null || _eventsButton is null || Timeline is not IReplayMatchEvents ev)
            return;
        _eventPopup.Open(ev.MatchEvents, _eventsButton.GetGlobalRect());
    }

    /// <summary>[T80] Where on the slider the grabber's centre can go: Godot moves it over [w/2, width - w/2] for a
    /// grabber icon w wide (unless the theme centres it on the ends), so a tick drawn on the full width would sit up to
    /// half a grabber away from the grabber showing the same instant.</summary>
    private float GrabberInset()
        => _scrub.GetThemeConstant(CenterGrabberName) != 0 ? 0f : (_scrub.GetThemeIcon(GrabberName)?.GetWidth() ?? 0) * 0.5f;

    // Built once: a string argument becomes a new StringName on every call, and the event strip asks every frame.
    private static readonly StringName CenterGrabberName = "center_grabber";
    private static readonly StringName GrabberName = "grabber";

    private void OnScrubChanged(double value)
    {
        if (_syncing || Timeline is null) return; // ignore our own _Process writes — only react to user drags
        // [T80] On a relay the right end is "live": the slider's max is last frame's edge and its value is rounded
        // to the step, so compare against the slider itself, with a couple of pixels' slack.
        double pixel = (_scrub.MaxValue - _scrub.MinValue) / Math.Max(1f, _scrub.Size.X);
        Timeline.Seek(ReplayBarLayout.ScrubTarget(Timeline, value, _scrub.MaxValue, Math.Max(_scrub.Step, 2 * pixel)));
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (Timeline is null || Keys is null || RunCommand is null || !Visible) return; // [T80] hidden = no keys
        if (@event is not InputEventKey { Pressed: true, Echo: false } k) return;
        if (VortexArena.Game.Console.ConsoleState.IsOpen || ChatPrompt.IsOpen) return;
        string? typed = k.Unicode > 32 ? char.ConvertFromUtf32((int)k.Unicode) : null;
        string? key = VortexArena.Game.Console.BindInput.EventKey(k);
        // The keypad's + and - type the same character as the main keys, so either spelling finds its bind.
        string? command = (EditorOpen?.Invoke() == true ? EditorKeys?.Lookup(key, typed) : null) ?? Keys.Lookup(key, typed);
        if (command is null) return; // not a replay key: the normal binds get it (free-fly WASD, arrows, F…)
        RunCommand(command);
        GetViewport().SetInputAsHandled();
    }

    /// <summary>"◀1×" rewinding, "2×" forward; the speed play resumes at while paused (the play button says paused). [T76] The timeline flips a rewind that reaches the
    /// start to paused-forward, so this no longer sticks on "◀1×" over a frozen first frame.</summary>
    internal static string SpeedText(IReplayTimeline timeline)
    {
        float speed = timeline.Speed;
        if (speed < 0f) return $"◀{(-speed):0.##}×";
        return $"{speed:0.##}×";
    }

    /// <summary>[T80] Marker ticks over the scrub slider: bookmarks tall and gold, automatic marks (kills, flag events,
    /// rounds) short and pale. Redrawn only when the list or the slider's span moved by a pixel's worth.</summary>
    private sealed partial class MarkTicks : Control
    {
        private IReplayTimelineMarks? _marks;
        private int _version = -1;
        private bool _autoTicks = true;

        /// <summary>[match events] Draw the automatic (kill/flag/round) ticks. Off when the event strip shows those
        /// moments with icons; bookmarks always draw.</summary>
        public bool AutoTicks
        {
            get => _autoTicks;
            set
            {
                if (_autoTicks == value) return;
                _autoTicks = value;
                QueueRedraw();
            }
        }
        private double _lo, _hi;
        private float _inset;

        public void SetMarks(IReplayTimelineMarks marks, double lo, double hi, float inset)
        {
            double pixel = (hi - lo) / Math.Max(1f, Size.X);
            if (ReferenceEquals(marks, _marks) && marks.MarksVersion == _version
                && Math.Abs(lo - _lo) < pixel && Math.Abs(hi - _hi) < pixel && inset == _inset)
                return;
            _marks = marks;
            _version = marks.MarksVersion;
            _lo = lo;
            _hi = hi;
            _inset = inset;
            QueueRedraw();
        }

        public override void _Draw()
        {
            if (_marks is null || !(_hi > _lo)) return;
            float h = Size.Y, span = Math.Max(0f, Size.X - 2f * _inset);
            foreach ((double seconds, VortexArena.Net.Demo.DemoMarkerSource source) in _marks.Marks)
            {
                if (seconds < _lo || seconds > _hi) continue;
                float x = _inset + (float)((seconds - _lo) / (_hi - _lo) * span);
                bool user = source == VortexArena.Net.Demo.DemoMarkerSource.User;
                if (!user && !_autoTicks) continue;
                float len = user ? h : h * 0.5f;
                DrawLine(new Vector2(x, (h - len) * 0.5f), new Vector2(x, (h + len) * 0.5f),
                    user ? new Color(1f, 0.82f, 0.3f) : new Color(1f, 1f, 1f, 0.45f), user ? 2f : 1f);
            }
        }
    }
}
