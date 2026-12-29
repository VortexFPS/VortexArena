using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Console;

namespace VortexArena.Game.Console;

/// <summary>
/// What surrounds the console's text: the completion drawer above the input line, the filter rail on the right,
/// the inspector beside it, and the strip of watches and macros. All of it is driven from the overlay's
/// <c>_Process</c>, which only runs while the console is open (the inspector has its own, which stops as well).
/// </summary>
public partial class ConsoleOverlay
{
    private const double WatchSeconds = 0.1;
    private const double FilterDelaySeconds = 0.12;
    private const int RailColumns = 11;

    /// <summary>The running match's connection and player, for the inspector and the watch strip.</summary>
    internal Func<ConsoleLiveStats>? LiveStats { get; init; }

    // Every line, whatever the filter hides, and which line each paragraph on screen came from.
    private readonly ConsoleLineStore _store = new(8192);
    private readonly ConsoleFilter _filter = new();
    private readonly ConsoleParagraphMap _paragraphs = new();
    private int _stampMode;
    private int _hits;                           // lines the filter shows
    private long _heldId;                        // the line a frozen view is held on, across rebuilds; 0 = none
    private long _frozenAtId;                    // the newest line when the view froze
    private long _renderedThrough;               // the newest log entry the last full render included
    private bool _executing;                     // a line typed here is running now, on the main thread

    private CompletionDrawer? _drawer;
    private ConsoleDrawerView _drawerView = null!;
    private Control _inputRow = null!;
    private Control _outputArea = null!;
    private bool _drawerEnabled = true;
    private int _drawerCaret;                    // where the caret was when the drawer was last brought up to date
    private string? _ownText;                    // what this code last put in the line, so it is not taken for typing

    private ScrollContainer _rail = null!;
    private readonly List<(ConsoleChannel? Channel, ConsolePill Pill)> _pills = new();
    private LineEdit _search = null!;
    private Label _hitLabel = null!;
    private Button _timeButton = null!;
    private Button _inspectorButton = null!;
    private double _filterDue = double.PositiveInfinity;

    private ConsoleInspector _inspector = null!;
    private bool _inspectorWanted;
    private ConsoleWatchBar _watchBar = null!;
    private bool _watchBarEnabled = true;
    private readonly ConsoleThrottle _watchThrottle = new(WatchSeconds);
    private readonly ConsoleFrameStats _frames = new();
    private double _lastFrameAt;

    private volatile bool _panelCvarsDirty = true;

    // =============================================================================================
    //  building
    // =============================================================================================

    /// <summary>The inspector and the rail, to the right of the text.</summary>
    private void BuildSidePanels(HBoxContainer row)
    {
        _inspector = new ConsoleInspector { Name = "ConsoleInspector", Frames = _frames };
        _inspector.DoneEditing = () => _input.GrabFocus();
        row.AddChild(_inspector);

        // A scroll container without visible bars: in a console too low for the rail the wheel reaches the rest,
        // and the rail never makes the console taller.
        _rail = new ScrollContainer
        {
            Name = "ConsoleRail",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.ShowNever,
        };
        row.AddChild(_rail);
        var column = new VBoxContainer { Name = "Column", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        column.AddThemeConstantOverride("separation", 2);
        _rail.AddChild(column);

        AddPill(null, "Show every line");
        foreach (ConsoleChannel channel in ConsoleChannels.Filterable)
            AddPill(channel, channel switch
            {
                ConsoleChannel.Chat => "Show only what players say",
                ConsoleChannel.Net => "Show only network messages",
                ConsoleChannel.Perf => "Show only performance messages",
                ConsoleChannel.Errors => "Show only warnings and errors",
                _ => "Show only messages of the stock Xonotic compatibility mode",
            });

        _search = ConsoleLook.Style(new LineEdit
        {
            Name = "ConsoleSearch", PlaceholderText = "Filter",
            TooltipText = "Show only lines holding these words (Ctrl+F; Escape clears)",
        });
        _search.TextChanged += _ => _filterDue = Time.GetTicksUsec() / 1e6 + FilterDelaySeconds; // capture-audit: dev console search debounce; console is closed during capture
        _search.TextSubmitted += _ =>
        {
            ApplyFilter(_filter.Channel);
            _input.GrabFocus();
        };
        column.AddChild(_search);
        _hitLabel = new Label { Visible = false, ClipText = true };
        _hitLabel.AddThemeColorOverride("font_color", ConsoleLook.Dim);
        column.AddChild(_hitLabel);

        _timeButton = MakeButton("ConsoleTime", "Time", "Show when each line arrived: off, seconds, milliseconds",
            () => _cvars?.Set("con_timestamps", ConsoleTimestamps.Next(_stampMode).ToString()));
        _timeButton.ToggleMode = true;
        column.AddChild(_timeButton);
        _inspectorButton = MakeButton("ConsoleInspectorToggle", "Inspector",
            "Live frame times, network and cvars (Ctrl+I)", ToggleInspector);
        _inspectorButton.ToggleMode = true;
        column.AddChild(_inspectorButton);

        void AddPill(ConsoleChannel? channel, string tooltip)
        {
            ConsolePill pill = ConsoleLook.Style(new ConsolePill
            {
                Name = "Pill" + ConsoleChannels.Label(channel), Text = ConsoleChannels.Label(channel), Dot = ConsoleLook.Channel(channel),
                TooltipText = tooltip, ToggleMode = true, ButtonPressed = channel is null, Alignment = HorizontalAlignment.Left,
            });
            foreach (string state in new[] { "normal", "hover", "pressed", "hover_pressed" })
                pill.GetThemeStylebox(state).ContentMarginLeft = 17f;      // room for the dot
            pill.Pressed += () => ApplyFilter(channel);
            _buttons.Add(pill);
            _pills.Add((channel, pill));
            column.AddChild(pill);
        }
    }

    private void BuildDrawer()
    {
        _drawerView = new ConsoleDrawerView { Name = "ConsoleDrawer" };
        _drawerView.Picked = index =>
        {
            TakeFromDrawer(_drawer?.Accept(index));
            _input.GrabFocus();
        };
        _panel.AddChild(_drawerView);               // after the rows, so it floats over them
        _input.TextChanged += _ => OnInputTyped();
    }

    private void BuildWatchBar(Control rows)
    {
        _watchBar = new ConsoleWatchBar { Name = "ConsoleWatchBar" };
        _watchBar.RunMacro = macro => RunLine(macro.Body);
        _watchBar.EditMacro = macro =>
        {
            SetInputText($"macro {macro.Name} \"{macro.Body.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "$$")}\"");
            _input.GrabFocus();
        };
        rows.AddChild(_watchBar);
    }

    /// <summary>Hand the panels what only exists after <see cref="Initialize"/>.</summary>
    private void WirePanels()
    {
        _drawer = new CompletionDrawer(_commands!.Completion);
        _inspector.Cvars = _cvars;
        _inspector.Stats = LiveStats;
        _inspector.Run = RunLine;
        _panelCvarsDirty = true;
    }

    // =============================================================================================
    //  per frame, while open
    // =============================================================================================

    private void OpenPanels()
    {
        _frames.Clear();
        _lastFrameAt = 0;
        _watchThrottle.Reset();
        _drawer?.Close();
        ApplyPanelCvars();
        _inspector.Refresh(consoleOpen: true, _inspectorWanted && _inspector.CustomMinimumSize.X > 0f);
    }

    private void ClosePanels()
    {
        _drawer?.Close();
        _drawerView.Visible = false;
        _inspector.Refresh(consoleOpen: false, _inspector.Visible);
        if (_search.Text.Length > 0)
        {
            _search.Text = "";
            ApplyFilter(_filter.Channel);
        }
        _store.MarkSeen(null);
    }

    private void UpdatePanels()
    {
        // Measured rather than taken from _Process, whose delta slowmo scales.
        double now = Time.GetTicksUsec() / 1e6; // capture-audit: dev console frame-time monitor; console is closed during capture
        if (_lastFrameAt > 0)
            _frames.Add((now - _lastFrameAt) * 1000.0);
        _lastFrameAt = now;

        if (_panelCvarsDirty)
            ApplyPanelCvars();
        if (now >= _filterDue)
            ApplyFilter(_filter.Channel);
        UpdateRail();

        if (_drawer is { } drawer)
        {
            if (drawer.IsOpen && _input.CaretColumn != _drawerCaret)
                RefreshDrawer();                    // the caret walked into another word
            _drawerView.Place(drawer, DrawerArea());
        }

        if (_commands is { } commands && _watchBar.Refresh(commands.Pins, _watchBarEnabled) && _watchThrottle.Due(now)
            && commands.Pins.Watches.Count > 0)
            _watchBar.UpdateValues(LiveStats?.Invoke() ?? ConsoleLiveStats.None, _frames.Summarise().Fps);
    }

    private void ApplyPanelCvars()
    {
        _panelCvarsDirty = false;
        _drawerEnabled = CvarOr("con_autocomplete_drawer", 1f) != 0f;
        if (!_drawerEnabled)
            _drawer?.Close();
        _watchBarEnabled = CvarOr("con_watchbar", 1f) != 0f;

        int stamps = Math.Clamp((int)CvarOr("con_timestamps", 0f), ConsoleTimestamps.Off, ConsoleTimestamps.Milliseconds);
        _timeButton.SetPressedNoSignal(stamps != ConsoleTimestamps.Off);
        _timeButton.Text = stamps switch
        {
            ConsoleTimestamps.Seconds => "Time s",
            ConsoleTimestamps.Milliseconds => "Time ms",
            _ => "Time",
        };
        if (stamps != _stampMode)
        {
            _stampMode = stamps;
            RebuildView();
        }

        bool inspector = CvarOr("con_inspector", 0f) != 0f;
        _inspectorButton.SetPressedNoSignal(inspector);
        if (inspector != _inspectorWanted)
        {
            _inspectorWanted = inspector;
            RefreshStyle(force: true);
        }
    }

    private void ToggleInspector()
    {
        _cvars?.Set("con_inspector", _inspectorWanted ? "0" : "1");
        _panelCvarsDirty = true;
    }

    /// <summary>Sizes and fonts of the panels. Returns how many pixels they take from the text's width.</summary>
    private float StylePanels(Font font, int px, float charWidth, float consoleWidth)
    {
        float rail = MathF.Ceiling(charWidth * RailColumns + 14f);
        if (consoleWidth < rail * 4f)
            rail = 0f;                              // a very narrow window keeps its width for the text
        _rail.Visible = rail > 0f;
        _rail.CustomMinimumSize = new Vector2(rail, 0f);
        float inspector = _inspectorWanted ? ConsoleInspectorState.Width(consoleWidth - rail, charWidth) : 0f;
        _inspector.CustomMinimumSize = new Vector2(inspector, 0f);
        _inspector.Refresh(IsOpen, inspector > 0f);

        ConsoleLook.SetFont(_search, font, px);
        ConsoleLook.SetFont(_hitLabel, font, px);
        _inspector.SetFont(font, px);
        _watchBar.SetFont(font, px);
        _drawerView.SetFont(font, px, charWidth);
        return (rail > 0f ? rail + SideGap : 0f) + (inspector > 0f ? inspector + SideGap : 0f);
    }

    private const float SideGap = 6f;

    // =============================================================================================
    //  the filter rail
    // =============================================================================================

    private void ApplyFilter(ConsoleChannel? channel)
    {
        _filterDue = double.PositiveInfinity;
        foreach ((ConsoleChannel? own, ConsolePill pill) in _pills)
            pill.SetPressedNoSignal(own == channel);
        if (_filter.Set(channel, _search.Text, _store.LastId))
            RebuildView();
        if (_filter.Words.Count == 0)
            _store.MarkSeen(channel);
    }

    private void UpdateRail()
    {
        foreach ((ConsoleChannel? channel, ConsolePill pill) in _pills)
            if (channel is { } one)
                pill.Badge = ConsoleChannels.Badge(_store.Unread(one));
        bool searching = _filter.Words.Count > 0;
        if (_hitLabel.Visible != searching)
            _hitLabel.Visible = searching;
        if (searching)
        {
            string text = _hits == 1 ? "1 line" : $"{_hits} lines";
            if (_hitLabel.Text != text)
                _hitLabel.Text = text;
        }
    }

    /// <summary>The text box other than the input line that has the keyboard: the filter, or a cvar in the inspector.</summary>
    private LineEdit? OtherEditor()
        => GetViewport().GuiGetFocusOwner() is LineEdit edit && edit != _input && _panel.IsAncestorOf(edit) ? edit : null;

    /// <summary>Escape in one of those: the filter is cleared, a cvar keeps its value, and typing goes on in the input line.</summary>
    private void LeaveEditor(LineEdit editor)
    {
        if (editor == _search && _search.Text.Length > 0)
        {
            _search.Text = "";
            ApplyFilter(_filter.Channel);
        }
        _input.GrabFocus();
    }

    // =============================================================================================
    //  lines
    // =============================================================================================

    /// <summary>Keep a line, count it, and show it if the filter does.</summary>
    private void AddLine(in LogEntry entry, string rendered, bool isReply, bool live)
    {
        bool watching = IsOpen && !_scroll.IsFrozen;
        ConsoleChannel channel = ConsoleChannels.Classify(entry);
        // Lines from before the console was ever opened are only worth a badge when they are errors.
        bool seen = !live || watching && (isReply || _filter.Words.Count == 0 && (_filter.Channel ?? channel) == channel);
        ConsoleLine line = _store.Add(entry.TimeUtc, channel, entry.Level, rendered, isReply, seen);
        if (seen && watching && _filter.Channel == channel)
            _store.MarkSeen(channel);          // Errors too, once it is the channel being watched
        if (!live || !_filter.Shows(line))
            return;
        _hits++;
        AppendLine(line);
    }

    private string Markup(ConsoleLine line)
    {
        // Balance every [color] tag within its own paragraph before appending so Godot 4.6.x's
        // RemoveParagraph(0) never has to reparent nested items out of an open cross-paragraph ItemColor
        // (which strands siblings via subitems.clear() and leaks RichTextLabel::Item RIDs at exit).
        string text = Log.BalanceColorTagsPerLine(LiftColors(Log.ToBBCode(line.Level, line.Text)));
        text = ConsoleLineMarkup.Highlight(text, _filter.Words);
        return _stampMode == ConsoleTimestamps.Off
            ? text
            : $"[color=#7088a8]{ConsoleTimestamps.Format(line.TimeUtc.ToLocalTime(), _stampMode)}[/color] {text}";
    }

    private void AppendLine(ConsoleLine line)
    {
        if (_exiting || _output == null || !GodotObject.IsInstanceValid(_output))
            return; // a deferred log line raced node teardown
        string text = Markup(line);
        int paragraphs = text.AsSpan().Count('\n') + 1;
        _output.AppendText(text + "\n");
        _paragraphs.Append(line.Id, paragraphs);
        _scroll.OnAppended(paragraphs);
        TrimScrollback();
    }

    /// <summary>
    /// Put the stored lines on screen again after the filter or the timestamps changed. A view that was frozen
    /// stays on the line it was on, or on the next one still shown; one that was following goes on following.
    /// </summary>
    private void RebuildView()
    {
        if (_exiting || _output == null || !GodotObject.IsInstanceValid(_output))
            return;
        VScrollBar bar = _output.GetVScrollBar();
        if (_scroll.IsFrozen && _heldId == 0)
            _heldId = _paragraphs.IdAt(ConsoleScrollState.FirstVisibleLine(_output.GetParagraphCount(), bar.Value,
                line => _output.GetParagraphOffset(line)));

        List<ConsoleLine> lines = _store.Select(_filter, int.MaxValue);
        _hits = lines.Count;
        var text = new System.Text.StringBuilder();
        _movingScroll = true;
        _output.Clear();
        _paragraphs.Clear();
        for (int i = Math.Max(0, lines.Count - MaxParagraphs); i < lines.Count; i++)
        {
            string line = Markup(lines[i]);
            text.Append(line).Append('\n');
            _paragraphs.Append(lines[i].Id, line.AsSpan().Count('\n') + 1);
        }
        _output.AppendText(text.ToString());

        if (_heldId != 0 && _paragraphs.Count > 0)
        {
            _output.GetContentHeight();             // lays the text out now, so the scrollbar has its new range
            double target = _output.GetParagraphOffset(_paragraphs.ParagraphFor(_heldId));
            if (target < bar.MaxValue - bar.Page - LineHeight * 0.5)
            {
                _output.ScrollFollowing = false;
                bar.Value = target;
                _scroll.Hold(_paragraphs.CountAfter(_frozenAtId));
                _movingScroll = false;
                return;
            }
        }
        _movingScroll = false;
        // Everything fits, or the place is at the end now. _heldId is kept, so going back to All returns to it.
        FollowNow();
    }

    // =============================================================================================
    //  the drawer
    // =============================================================================================

    /// <summary>The space above the input line the drawer may cover: the text's width, or the console's when that
    /// is too narrow for its columns.</summary>
    private Rect2 DrawerArea()
    {
        Vector2 at = _inputRow.GlobalPosition - _panel.GlobalPosition;
        float width = _outputArea.Size.X >= _drawerView.UsefulWidth ? _outputArea.Size.X : _inputRow.Size.X;
        return new Rect2(at.X, 2f, width, at.Y - 4f);
    }

    private void OnInputTyped()
    {
        // Godot reports a change at the end of the frame, by when this code may have replaced the text itself.
        if (_input.Text == _ownText)
            return;
        _ownText = null;
        RefreshDrawer();
    }

    private void RefreshDrawer()
    {
        if (!_drawerEnabled || _drawer is null)
            return;
        _drawer.OnTyped(_input.Text, _input.CaretColumn);
        _drawerCaret = _input.CaretColumn;
    }

    /// <summary>Put a suggestion that was picked into the line, and offer what can follow it.</summary>
    private void TakeFromDrawer((string Line, int Caret)? pick)
    {
        if (pick is not { } line)
            return;
        PutText(line.Line, line.Caret);
        RefreshDrawer();
    }

    /// <summary>The keys that mean something else while the drawer is open. False leaves the key to the usual map,
    /// so with the drawer closed Up and Down walk the history as always.</summary>
    private bool HandleDrawerKey(InputEventKey k, bool plain)
    {
        if (!_drawerEnabled || _drawer is not { } drawer)
            return false;
        switch (k.Keycode)
        {
            case Key.Tab or Key.Backtab when !k.CtrlPressed && !k.AltPressed:
            {
                (string Line, int Caret)? line = drawer.Tab(_input.Text, _input.CaretColumn, k.ShiftPressed || k.Keycode == Key.Backtab);
                if (line is null)
                    _drawerCaret = _input.CaretColumn;
                else if (drawer.IsOpen)
                    PutText(line.Value.Line, line.Value.Caret);     // stepping through: the list stays as it is
                else
                    TakeFromDrawer(line);
                return true;
            }
            case Key.Up or Key.Down when plain:
                return drawer.Move(k.Keycode == Key.Up ? -1 : 1);
            case Key.Enter or Key.KpEnter when plain && drawer.Navigated:
                TakeFromDrawer(drawer.Accept());
                return true;
            case Key.Right when plain && drawer.IsOpen && _input.CaretColumn >= _input.Text.Length && !_input.HasSelection():
                // The faint text after the caret is what Right visibly offers, unless a line was chosen.
                if (!drawer.Navigated && AcceptGhost())
                    RefreshDrawer();
                else
                    TakeFromDrawer(drawer.Accept());
                return true;
        }
        return false;
    }

    /// <summary>Set the line from code, so that it is not taken for something typed.</summary>
    private void PutText(string text, int caret)
    {
        _ownText = text;
        _input.Text = text;
        _input.CaretColumn = Math.Clamp(caret, 0, text.Length);
        _drawerCaret = _input.CaretColumn;
    }

    // =============================================================================================
    //  running lines
    // =============================================================================================

    /// <summary>Run a line the player did not type but asked for: a macro button, or an edit in the inspector.</summary>
    private void RunLine(string line)
    {
        FollowOutput();
        Execute(line);
    }

    /// <summary>Echo a line as DP does (<c>]command</c>) and interpret it. Whatever it prints meanwhile counts as
    /// its reply, which a filter does not hide.</summary>
    private void Execute(string line, Action? echoed = null)
    {
        bool outer = _executing;
        _executing = true;
        try
        {
            // Through the log rather than straight to the view, so it survives a rebuild and is in `condump`.
            // Dim, so that what was typed does not compete with what came back.
            Print("^5]^8" + Redact(line));
            echoed?.Invoke();
            if (_interp == null)
                Print("console not initialised");
            else
                _interp.ExecuteLine(line);
        }
        catch (Exception ex)
        {
            Log.Severe($"error: {ex.Message}");
        }
        finally
        {
            _executing = outer;
        }
    }
}
