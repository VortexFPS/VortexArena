using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Full-width docked top strip of the map-editor HUD shell (backlog H2, overhaul plan §5, mockup 1).
///
/// Hosts:
/// <list type="bullet">
///   <item>Left: workspace segmented tabs (<c>Blocks [F5]</c>, <c>Fly [F6]</c>, <c>Radiant [F7]</c>,
///         <c>Decorate [F8]</c>, <c>Play [F9]</c>) with icons, live <see cref="Vmap.EditorBinds"/> key
///         badges, and orange active highlight.</item>
///   <item>Center: map filename + unsaved indicator (<c>stormkeep.vmap *</c>), compact amber <c>WIP</c>
///         badge, and critical safety alert chips (region filter, hidden brushes/groups, original BSP
///         comparison) carried over from the retired legacy <c>EditorPanel</c>.</item>
///   <item>Right: map-checker Problems chip (hook for T10), Co-editors presence chip (when &gt;1 editor
///         connected), <c>Find [F1]</c> button (hook for H8), and Settings gear button <c>[F10]</c>
///         (hook for S1).</item>
/// </list>
/// Every text/tone update is change-gated to avoid per-frame Godot layout churn.
/// </summary>
public sealed partial class EditorTopBar : EditorHudPanel
{
    /// <summary>Logical base height in pixels at <c>cl_editor_hud_scale 1</c> (matching <c>.topbar</c> in <c>mock.css</c>).</summary>
    public const float BaseHeight = 44f;

    private readonly bool _initialized;

    private readonly HBoxContainer _row;
    private readonly HBoxContainer _tabsRow;
    private readonly Dictionary<EditorWorkspace, EditorHudButton> _tabButtons = new();
    private readonly VSeparator _leftDivider;

    private readonly Panel _dirtyDot;
    private readonly Label _mapTitleLabel;
    private readonly EditorHudChip _wipChip;
    private readonly EditorHudChip _regionChip;
    private readonly EditorHudChip _hiddenChip;
    private readonly EditorHudChip _bspChip;

    private readonly EditorHudChip _problemsChip;
    private readonly EditorHudChip _coEditorsChip;
    private readonly EditorHudButton _importButton;
    private readonly EditorHudButton _findButton;
    private readonly EditorHudButton _atmosphereButton;
    private readonly EditorHudButton _settingsButton;

    private EditorWorkspace _activeWorkspace = EditorWorkspaceInfo.DefaultWorkspace;

    // Change-gated display caches
    private string _cachedMapTitle = string.Empty;
    private bool _cachedDirty;
    private bool _cachedShowWip = true;
    private bool _cachedHasRegion;
    private string _cachedHiddenText = string.Empty;
    private bool _cachedShowingBsp;
    private string _cachedProblemsText = "No problems";
    private EditorTone _cachedProblemsTone = EditorTone.Good;
    private EditorIconId _cachedProblemsIcon = EditorIconId.StatusOk;
    private string _cachedCoEditorsText = string.Empty;

    public EditorTopBar()
    {
        PanelId = "topbar";
        Name = "EditorTopBar";
        ClipContents = true;

        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        OffsetLeft = 0f;
        OffsetRight = 0f;
        OffsetTop = 0f;
        GrowHorizontal = GrowDirection.End;
        GrowVertical = GrowDirection.End;

        _row = new HBoxContainer
        {
            Name = "TopBarRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        Body.SizeFlagsVertical = SizeFlags.ExpandFill;
        Body.AddChild(_row);

        // ---- Left: Workspace flat full-height tabs (.ws > div) ----
        _tabsRow = new HBoxContainer
        {
            Name = "WorkspaceTabs",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.AddChild(_tabsRow);

        foreach (EditorWorkspace ws in EditorWorkspaceInfo.All)
        {
            EditorWorkspace target = ws;
            EditorWorkspaceDescriptor desc = EditorWorkspaceInfo.Get(ws);
            var btn = new EditorHudButton(
                label: desc.Label,
                icon: desc.Icon,
                keyHint: null,
                compact: true,
                scale: HudScale)
            {
                Name = $"Tab_{desc.Label}",
                Role = EditorButtonRole.TopTab,
                TooltipText = $"{desc.Description} ({desc.Command})",
                IsActive = ws == _activeWorkspace,
                SizeFlagsVertical = SizeFlags.ExpandFill,
            };
            btn.SetBoundCommand(desc.Command);
            btn.Pressed += () => WorkspaceRequested?.Invoke(target);
            _tabsRow.AddChild(btn);
            _tabButtons[ws] = btn;
        }

        _leftDivider = MakeDivider();
        _row.AddChild(_leftDivider);

        // ---- Center: Map title + unsaved dot + WIP badge + safety alert chips ----
        _dirtyDot = new Panel
        {
            Name = "DirtyDot",
            Visible = false,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.AddChild(_dirtyDot);

        _mapTitleLabel = new Label
        {
            Name = "MapTitle",
            Text = "untitled.vmap",
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(48f, 0f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _cachedMapTitle = _mapTitleLabel.Text;
        _row.AddChild(_mapTitleLabel);

        _wipChip = new EditorHudChip(
            text: "WIP",
            tone: EditorTone.Warn,
            icon: null,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "WipBadge",
            TooltipText = "Work in progress — the map editor is under active development",
            Visible = true,
        };
        _row.AddChild(_wipChip);

        _regionChip = new EditorHudChip(
            text: "REGION",
            tone: EditorTone.Warn,
            icon: EditorIconId.StatusWarning,
            onClick: () => RunCommand("editor_region off"),
            filled: true,
            scale: HudScale)
        {
            Name = "RegionAlert",
            TooltipText = "Region filter active — outside brushes are hidden. Click to clear (editor_region off)",
            Visible = false,
        };
        _row.AddChild(_regionChip);

        _hiddenChip = new EditorHudChip(
            text: string.Empty,
            tone: EditorTone.Warn,
            icon: EditorIconId.ActionHide,
            onClick: () => RunCommand("editor_hide show"),
            filled: false,
            scale: HudScale)
        {
            Name = "HiddenAlert",
            TooltipText = "Hidden brushes or groups — click to show all (editor_hide show)",
            Visible = false,
        };
        _row.AddChild(_hiddenChip);

        _bspChip = new EditorHudChip(
            text: "ORIGINAL BSP",
            tone: EditorTone.Warn,
            icon: EditorIconId.StatusWarning,
            onClick: () => RunCommand("editor_show_bsp"),
            filled: true,
            scale: HudScale)
        {
            Name = "BspCompareAlert",
            TooltipText = "Viewing original compiled BSP — edits do not draw here. Click to return (editor_show_bsp)",
            Visible = false,
        };
        _row.AddChild(_bspChip);

        // Flexible spacer pushes the right utility group to the right edge.
        var spacer = new Control
        {
            Name = "Spacer",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.AddChild(spacer);

        // ---- Right: Problems, Co-editors, Find [F1], Settings [F10] ----
        _problemsChip = new EditorHudChip(
            text: _cachedProblemsText,
            tone: _cachedProblemsTone,
            icon: _cachedProblemsIcon,
            onClick: OnProblemsClicked,
            filled: false,
            scale: HudScale)
        {
            Name = "ProblemsChip",
            TooltipText = "Live map checker summary — click to toggle Problems panel (editor_check_map)",
        };
        _row.AddChild(_problemsChip);

        _coEditorsChip = new EditorHudChip(
            text: string.Empty,
            tone: EditorTone.Info,
            icon: null,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "CoEditorsChip",
            TooltipText = "Co-editors connected to this editing session",
            Visible = false,
        };
        _row.AddChild(_coEditorsChip);

        _importButton = new EditorHudButton("Import…", EditorIconId.ActionSearch, compact: true, scale: HudScale)
        {
            Name = "ImportButton",
            TooltipText = "Browse and Import a Radiant .map file as an editable copy",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _importButton.Pressed += () => RunCommand("editor_import");
        _row.AddChild(_importButton);

        _findButton = new EditorHudButton(
            label: "Find a command",
            icon: EditorIconId.ActionSearch,
            keyHint: null,
            compact: true,
            scale: HudScale)
        {
            Name = "FindButton",
            Role = EditorButtonRole.Ghost,
            TooltipText = "Find any tool, command, or setting (editor_find)",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _findButton.SetBoundCommand("editor_find");
        _findButton.Pressed += OnCommandFinderPressed;
        _row.AddChild(_findButton);

        _atmosphereButton = new EditorHudButton("Sky", EditorIconId.SkyWeather, compact: true, scale: HudScale)
        {
            Name = "AtmosphereButton",
            TooltipText = "Sky and weather of this map (editor_atmosphere)",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _atmosphereButton.Pressed += () => CommandSink?.Invoke("editor_atmosphere");
        _row.AddChild(_atmosphereButton);

        _settingsButton = new EditorHudButton(
            label: "Editor settings",
            icon: EditorIconId.ActionSettings,
            keyHint: null,
            compact: true,
            scale: HudScale)
        {
            Name = "SettingsButton",
            Role = EditorButtonRole.Ghost,
            TooltipText = "Editor settings — F10 (editor_settings)",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _settingsButton.Pressed += OnSettingsPressed;
        _row.AddChild(_settingsButton);

        _initialized = true;
        ApplyPanelChrome();
    }

    /// <summary>Console command sink for clickable warning chips (region/hidden/BSP).</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Light the Sky button while its panel is open.</summary>
    public void SetAtmosphereOpen(bool open) => _atmosphereButton.IsActive = open;

    /// <summary>Currently highlighted workspace tab.</summary>
    public EditorWorkspace ActiveWorkspace => _activeWorkspace;

    /// <summary>Raised when the user clicks a workspace tab in cursor mode.</summary>
    public event Action<EditorWorkspace>? WorkspaceRequested;

    /// <summary>Raised when the user clicks the Problems chip (hook for T10).</summary>
    public event Action? ProblemsClicked;

    /// <summary>Raised when the user clicks the <c>Find [F1]</c> button (hook for H8).</summary>
    public event Action? CommandFinderRequested;

    /// <summary>Raised when the user clicks the Settings gear button <c>[F10]</c> (hook for S1).</summary>
    public event Action? SettingsRequested;

    /// <summary>Optional fallback toast callback when an unattached hook (T10/H8/S1) is clicked.</summary>
    internal Action<string>? UnhandledHookFallback { get; set; }

    private void OnProblemsClicked()
    {
        if (ProblemsClicked is not null)
            ProblemsClicked.Invoke();
        else
            UnhandledHookFallback?.Invoke("Map checker list coming in T10");
    }

    private void OnCommandFinderPressed()
    {
        if (CommandFinderRequested is not null)
            CommandFinderRequested.Invoke();
        else
            UnhandledHookFallback?.Invoke("Command finder (F1) coming in H8");
    }

    private void OnSettingsPressed()
    {
        if (SettingsRequested is not null)
            SettingsRequested.Invoke();
        else
            UnhandledHookFallback?.Invoke("Editor settings (F10) coming in S1");
    }

    /// <summary>Update the active orange tab highlight without invoking <see cref="WorkspaceRequested"/>.</summary>
    public void SetActiveWorkspace(EditorWorkspace workspace)
    {
        if (_activeWorkspace == workspace)
            return;
        _activeWorkspace = workspace;
        foreach ((EditorWorkspace ws, EditorHudButton btn) in _tabButtons)
            btn.IsActive = ws == _activeWorkspace;
    }

    /// <summary>
    /// Synchronize top-bar labels, badges, and safety alert chips from <paramref name="snapshot"/>.
    /// Each control is updated only when its formatted value changes.
    /// </summary>
    public void Sync(in EditorStatusSnapshot snapshot)
    {
        string mapTitle = EditorStatusFormatter.FormatMapTitle(snapshot.MapName, snapshot.IsDirty);
        if (!string.Equals(mapTitle, _cachedMapTitle, StringComparison.Ordinal))
        {
            _cachedMapTitle = mapTitle;
            _mapTitleLabel.Text = mapTitle;
        }

        if (snapshot.IsDirty != _cachedDirty)
        {
            _cachedDirty = snapshot.IsDirty;
            _dirtyDot.Visible = _cachedDirty;
            _mapTitleLabel.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                _cachedDirty ? EditorHudPalette.Bright : EditorHudPalette.Text);
        }

        if (snapshot.ShowWipBadge != _cachedShowWip)
        {
            _cachedShowWip = snapshot.ShowWipBadge;
            _wipChip.Visible = _cachedShowWip;
        }

        if (snapshot.HasRegion != _cachedHasRegion)
        {
            _cachedHasRegion = snapshot.HasRegion;
            _regionChip.Visible = _cachedHasRegion;
        }

        string hiddenText = EditorStatusFormatter.FormatHiddenAlert(snapshot.HiddenBrushCount, snapshot.HiddenGroupCount);
        if (!string.Equals(hiddenText, _cachedHiddenText, StringComparison.Ordinal))
        {
            _cachedHiddenText = hiddenText;
            bool showHidden = hiddenText.Length > 0;
            _hiddenChip.Visible = showHidden;
            if (showHidden)
                _hiddenChip.SetText(hiddenText);
        }

        if (snapshot.ShowingBsp != _cachedShowingBsp)
        {
            _cachedShowingBsp = snapshot.ShowingBsp;
            _bspChip.Visible = _cachedShowingBsp;
        }

        EditorFormattedChip problems = EditorStatusFormatter.FormatProblems(snapshot.ProblemCount, snapshot.ErrorCount);
        EditorTone problemsTone = EditorHudPalette.FromStatusTone(problems.Tone);
        EditorIconId problemsIcon = problems.Tone switch
        {
            EditorStatusTone.Bad => EditorIconId.StatusError,
            EditorStatusTone.Warn => EditorIconId.StatusWarning,
            _ => EditorIconId.StatusOk,
        };
        if (!string.Equals(problems.Text, _cachedProblemsText, StringComparison.Ordinal))
        {
            _cachedProblemsText = problems.Text;
            _problemsChip.SetText(problems.Text);
        }
        if (problemsTone != _cachedProblemsTone)
        {
            _cachedProblemsTone = problemsTone;
            _problemsChip.SetTone(problemsTone, filled: problemsTone == EditorTone.Bad);
        }
        if (problemsIcon != _cachedProblemsIcon)
        {
            _cachedProblemsIcon = problemsIcon;
            _problemsChip.SetIcon(problemsIcon);
        }

        string coEditors = EditorStatusFormatter.FormatCoEditors(snapshot.CoEditorCount);
        if (!string.Equals(coEditors, _cachedCoEditorsText, StringComparison.Ordinal))
        {
            _cachedCoEditorsText = coEditors;
            bool showCo = coEditors.Length > 0;
            _coEditorsChip.Visible = showCo;
            if (showCo)
                _coEditorsChip.SetText(coEditors);
        }
    }

    protected override void ApplyPanelChrome()
    {
        if (!_initialized)
            return;

        float s = HudScale;
        int height = EditorHudStyle.Px(BaseHeight, s);
        CustomMinimumSize = new Vector2(0f, height);
        OffsetBottom = height;

        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeDockedBarBox(topEdge: true, s));
        SetBodyPadding(EditorHudStyle.Px(12, s), 0);
        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);

        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _tabsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);

        foreach (EditorHudButton btn in _tabButtons.Values)
            btn.HudScale = s;

        int dotPx = EditorHudStyle.Px(8, s);
        _dirtyDot.CustomMinimumSize = new Vector2(dotPx, dotPx);
        var dotBox = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.Warn,
            AntiAliasing = true,
        };
        dotBox.SetCornerRadiusAll(Math.Max(1, dotPx / 2));
        _dirtyDot.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, dotBox);

        _mapTitleLabel.AddThemeFontSizeOverride(
            EditorHudStyle.PropFontSize,
            EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s));
        _mapTitleLabel.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            _cachedDirty ? EditorHudPalette.Bright : EditorHudPalette.Text);
        if (EditorHudStyle.BoldFont is { } bold)
            _mapTitleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _leftDivider.CustomMinimumSize = new Vector2(1f, EditorHudStyle.Px(24, s));

        _wipChip.Flat = true;
        _wipChip.HudScale = s;
        _regionChip.HudScale = s;
        _hiddenChip.HudScale = s;
        _bspChip.HudScale = s;
        _problemsChip.HudScale = s;
        _coEditorsChip.HudScale = s;
        _importButton.HudScale = s;
        _findButton.HudScale = s;
        _atmosphereButton.HudScale = s;
        _settingsButton.HudScale = s;
    }

    private void RunCommand(string command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            CommandSink?.Invoke(command);
    }

    private static VSeparator MakeDivider() => new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        CustomMinimumSize = new Vector2(1f, 18f),
        SizeFlagsVertical = SizeFlags.ShrinkCenter,
    };
}
