using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Docked live Map Problems panel displaying <see cref="VmapMapChecker"/> diagnostics grouped and sorted
/// by severity (Errors, Warnings, Info) with severity filter chips, a Refresh action, and click-to-fly +
/// select on every row (backlog T10, overhaul plan §9).
///
/// Extends <see cref="EditorHudPanel"/> so cursor-mode interactivity, HUD scaling, high-contrast styling,
/// collapse/close header buttons, and hit-testing stay unified with the rest of the editor shell.
/// Zero <c>_Process</c> overhead and zero raw string-keyed Godot calls.
/// </summary>
public sealed partial class EditorProblemsPanel : EditorHudPanel
{
    public const float BaseWidthPx = 380f;
    public const float BaseListHeightPx = 240f;
    public const float RightMarginPx = 10f;
    public const float BottomOffsetPx = 40f;

    private const int MaxRenderedRows = 128;

    private enum SeverityFilter
    {
        All,
        Errors,
        Warnings,
        Info,
    }

    private readonly bool _initialized;

    private readonly HBoxContainer _toolbarRow;
    private readonly EditorHudButton _filterAllBtn;
    private readonly EditorHudButton _filterErrBtn;
    private readonly EditorHudButton _filterWarnBtn;
    private readonly EditorHudButton _filterInfoBtn;
    private readonly EditorHudButton _refreshBtn;

    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _listBox;
    private readonly Label _emptyLabel;
    private readonly List<Control> _dynamicNodes = new();

    private IReadOnlyList<MapCheckIssue> _issues = Array.Empty<MapCheckIssue>();
    private SeverityFilter _filter = SeverityFilter.All;
    private int _errorCount;
    private int _warningCount;
    private int _infoCount;

    public EditorProblemsPanel()
    {
        PanelId = "editor.problems";
        Name = "EditorProblemsPanel";
        Visible = false;

        AnchorLeft = 1f;
        AnchorRight = 1f;
        AnchorTop = 1f;
        AnchorBottom = 1f;
        GrowHorizontal = GrowDirection.Begin;
        GrowVertical = GrowDirection.Begin;

        ConfigureHeader("Map Problems", EditorIconId.StatusWarning, collapsible: true, closable: true, onClose: Close);
        SetRaised(true);

        // ---- Filter chips + Refresh toolbar ----
        _toolbarRow = new HBoxContainer
        {
            Name = "FilterToolbar",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_toolbarRow);

        _filterAllBtn = MakeFilterButton("All", SeverityFilter.All, "Show all map problems");
        _toolbarRow.AddChild(_filterAllBtn);

        _filterErrBtn = MakeFilterButton("Err 0", SeverityFilter.Errors, "Show errors only");
        _toolbarRow.AddChild(_filterErrBtn);

        _filterWarnBtn = MakeFilterButton("Warn 0", SeverityFilter.Warnings, "Show warnings only");
        _toolbarRow.AddChild(_filterWarnBtn);

        _filterInfoBtn = MakeFilterButton("Info 0", SeverityFilter.Info, "Show informational notices only");
        _toolbarRow.AddChild(_filterInfoBtn);

        var spacer = new Control
        {
            Name = "Spacer",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _toolbarRow.AddChild(spacer);

        _refreshBtn = new EditorHudButton(label: "Refresh", icon: EditorIconId.ActionSearch, compact: true, scale: HudScale)
        {
            Name = "RefreshButton",
            TooltipText = "Re-run live map checker (editor_check_map)",
        };
        _refreshBtn.Pressed += () => RefreshRequested?.Invoke();
        _toolbarRow.AddChild(_refreshBtn);

        // ---- Scrollable issue list ----
        _scroll = new ScrollContainer
        {
            Name = "ProblemsScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        Body.AddChild(_scroll);

        _listBox = new VBoxContainer
        {
            Name = "ProblemsList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_listBox);

        _emptyLabel = new Label
        {
            Name = "EmptyLabel",
            Text = "No problems found",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _listBox.AddChild(_emptyLabel);

        _initialized = true;
        UpdateFilterButtonStates();
        ApplyPanelChrome();
    }

    /// <summary>True while the Problems panel is open.</summary>
    public bool IsOpen => Visible;

    /// <summary>Total issues currently displayed in the panel.</summary>
    public int IssueCount => _issues.Count;

    /// <summary>Error-severity issues currently in the panel.</summary>
    public int ErrorCount => _errorCount;

    /// <summary>Raised when the user clicks the Refresh button.</summary>
    public event Action? RefreshRequested;

    /// <summary>Raised when the user clicks an issue row to fly to and select its offending object.</summary>
    public event Action<MapCheckIssue>? IssueSelected;

    /// <summary>Raised whenever the panel opens or closes.</summary>
    public event Action<bool>? OpenChanged;

    private bool _rowsDirty;

    /// <summary>Show the panel and expand it if collapsed.</summary>
    public void Open()
    {
        bool wasVisible = Visible;
        Visible = true;
        if (IsCollapsed)
            SetCollapsed(false);
        if (_rowsDirty)
        {
            _rowsDirty = false;
            RebuildRows();
        }
        if (!wasVisible)
            OpenChanged?.Invoke(true);
    }

    /// <summary>Hide the panel.</summary>
    public void Close()
    {
        if (!Visible)
            return;
        Visible = false;
        OpenChanged?.Invoke(false);
    }

    /// <summary>Toggle panel visibility.</summary>
    public void Toggle()
    {
        if (Visible)
            Close();
        else
            Open();
    }

    /// <summary>Replace the displayed issue list and rebuild rows cleanly.</summary>
    public void SetIssues(IReadOnlyList<MapCheckIssue> issues)
    {
        _issues = issues ?? Array.Empty<MapCheckIssue>();
        VmapMapChecker.CountBySeverity(_issues, out _errorCount, out _warningCount, out _infoCount);

        _filterAllBtn.SetLabel(string.Create(CultureInfo.InvariantCulture, $"All ({_issues.Count})"));
        _filterErrBtn.SetLabel(string.Create(CultureInfo.InvariantCulture, $"Err ({_errorCount})"));
        _filterWarnBtn.SetLabel(string.Create(CultureInfo.InvariantCulture, $"Warn ({_warningCount})"));
        _filterInfoBtn.SetLabel(string.Create(CultureInfo.InvariantCulture, $"Info ({_infoCount})"));

        SetHeaderTitle(_issues.Count == 0
            ? "Map Problems — Clean"
            : string.Create(CultureInfo.InvariantCulture, $"Map Problems ({_issues.Count})"));

        if (Visible)
        {
            _rowsDirty = false;
            RebuildRows();
        }
        else
        {
            _rowsDirty = true;
        }
    }

    private EditorHudButton MakeFilterButton(string label, SeverityFilter filter, string tooltip)
    {
        var btn = new EditorHudButton(label: label, icon: null, compact: true, scale: HudScale)
        {
            TooltipText = tooltip,
            IsActive = _filter == filter,
        };
        btn.Pressed += () => SetFilter(filter);
        return btn;
    }

    private void SetFilter(SeverityFilter filter)
    {
        if (_filter == filter)
            return;
        _filter = filter;
        UpdateFilterButtonStates();
        if (Visible)
        {
            _rowsDirty = false;
            RebuildRows();
        }
        else
        {
            _rowsDirty = true;
        }
    }

    private void UpdateFilterButtonStates()
    {
        _filterAllBtn.IsActive = _filter == SeverityFilter.All;
        _filterErrBtn.IsActive = _filter == SeverityFilter.Errors;
        _filterWarnBtn.IsActive = _filter == SeverityFilter.Warnings;
        _filterInfoBtn.IsActive = _filter == SeverityFilter.Info;
    }

    private void RebuildRows()
    {
        for (int i = 0; i < _dynamicNodes.Count; i++)
        {
            Control node = _dynamicNodes[i];
            if (node.GetParent() == _listBox)
                _listBox.RemoveChild(node);
            node.QueueFree();
        }
        _dynamicNodes.Clear();

        int rendered = 0;
        MapCheckSeverity? currentGroup = null;

        for (int i = 0; i < _issues.Count; i++)
        {
            MapCheckIssue issue = _issues[i];
            if (!MatchesFilter(issue.Severity))
                continue;

            if (rendered >= MaxRenderedRows)
                break;

            if (_filter == SeverityFilter.All && currentGroup != issue.Severity)
            {
                currentGroup = issue.Severity;
                Label groupHeader = BuildGroupHeader(issue.Severity);
                _listBox.AddChild(groupHeader);
                _dynamicNodes.Add(groupHeader);
            }

            Control row = BuildIssueRow(issue);
            _listBox.AddChild(row);
            _dynamicNodes.Add(row);
            rendered++;
        }

        _emptyLabel.Visible = rendered == 0;
        if (rendered == 0)
        {
            _emptyLabel.Text = _issues.Count == 0
                ? "No problems found — map looks clean"
                : "No problems match this severity filter";
            _emptyLabel.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                _issues.Count == 0 ? EditorHudPalette.Good : EditorHudPalette.DimText);
        }

        SyncInteractivity();
    }

    private bool MatchesFilter(MapCheckSeverity severity) => _filter switch
    {
        SeverityFilter.Errors => severity == MapCheckSeverity.Error,
        SeverityFilter.Warnings => severity == MapCheckSeverity.Warning,
        SeverityFilter.Info => severity == MapCheckSeverity.Info,
        _ => true,
    };

    private Label BuildGroupHeader(MapCheckSeverity severity)
    {
        (string text, Color color) = severity switch
        {
            MapCheckSeverity.Error => (string.Create(CultureInfo.InvariantCulture, $"ERRORS ({_errorCount})"), EditorHudPalette.Bad),
            MapCheckSeverity.Warning => (string.Create(CultureInfo.InvariantCulture, $"WARNINGS ({_warningCount})"), EditorHudPalette.Warn),
            _ => (string.Create(CultureInfo.InvariantCulture, $"INFO ({_infoCount})"), EditorHudPalette.Info),
        };

        var header = new Label
        {
            Text = text,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        header.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, HudScale));
        header.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        if (EditorHudStyle.BoldFont is { } bold)
            header.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return header;
    }

    private Control BuildIssueRow(MapCheckIssue issue)
    {
        (EditorIconId iconId, Color accent) = issue.Severity switch
        {
            MapCheckSeverity.Error => (EditorIconId.StatusError, EditorHudPalette.Bad),
            MapCheckSeverity.Warning => (EditorIconId.StatusWarning, EditorHudPalette.Warn),
            _ => (EditorIconId.ToolMeasure, EditorHudPalette.Info),
        };

        var btn = new Button
        {
            Text = string.Empty,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = $"{issue.Detail}\nClick to fly here ({issue.WorldPos.X:0}, {issue.WorldPos.Y:0}, {issue.WorldPos.Z:0})",
        };

        int padH = EditorHudStyle.Px(6, HudScale);
        int padV = EditorHudStyle.Px(4, HudScale);
        var margin = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, padH);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, padH);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, padV);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, padV);
        btn.AddChild(margin);

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, HudScale));
        margin.AddChild(row);

        var icon = new EditorIconRect(iconId, EditorHudStyle.Px(13, HudScale), accent)
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        row.AddChild(icon);

        var textCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        textCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 1);
        row.AddChild(textCol);

        var titleLbl = new Label
        {
            Text = issue.Title,
            ClipText = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        titleLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, HudScale));
        titleLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        textCol.AddChild(titleLbl);

        var detailLbl = new Label
        {
            Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{VmapMapChecker.CategoryLabel(issue.Category)} · ({issue.WorldPos.X:0}, {issue.WorldPos.Y:0}, {issue.WorldPos.Z:0})"),
            ClipText = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        detailLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, HudScale));
        detailLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        textCol.AddChild(detailLbl);

        btn.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(38, HudScale));
        btn.Pressed += () => IssueSelected?.Invoke(issue);
        return btn;
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        float w = EditorHudStyle.Px(BaseWidthPx, s);
        float rightMargin = EditorHudStyle.Px(RightMarginPx, s);
        float bottomOffset = EditorHudStyle.Px(BottomOffsetPx, s);

        CustomMinimumSize = new Vector2(w, 0f);
        OffsetRight = -rightMargin;
        OffsetLeft = -(rightMargin + w);
        OffsetBottom = -bottomOffset;

        _toolbarRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _listBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _scroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(BaseListHeightPx, s));

        _filterAllBtn.HudScale = s;
        _filterErrBtn.HudScale = s;
        _filterWarnBtn.HudScale = s;
        _filterInfoBtn.HudScale = s;
        _refreshBtn.HudScale = s;

        _emptyLabel.AddThemeFontSizeOverride(
            EditorHudStyle.PropFontSize,
            EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));

        if (_issues.Count > 0)
            RebuildRows();
    }
}
