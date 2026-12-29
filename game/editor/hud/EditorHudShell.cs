using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Decor;
using VortexArena.Game.Editor.Blocks;
using VortexArena.Game.Editor.Radiant;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Root <see cref="CanvasLayer"/> host for the Control-based map editor HUD (backlog H1/H2).
///
/// Sits on <see cref="DefaultLayer"/> (layer 7: above <c>FullHud</c> layer 4, <c>NetHud</c> layer 5, and
/// <c>ModLayer</c> layer 6; below <c>MenuLayer</c> layer 10, chat layer 90, loading layer 100, and the
/// developer console layer 128). Driven directly from <c>NetGame</c>'s existing editor-HUD sync loop via
/// <see cref="SyncState"/> and <see cref="SyncBarData"/> — zero extra per-frame <c>_Process</c> overhead.
///
/// Owns <see cref="EditorCursorState"/> for Tab cursor mode + temporary RMB viewport look, manages all
/// registered <see cref="EditorHudPanel"/> instances (including the docked <see cref="TopBar"/> and
/// <see cref="StatusBar"/>), tracks the active <see cref="EditorWorkspace"/>, and displays both a minimal
/// click-through cursor-mode indicator pill above the status bar and transient status toasts beneath the
/// top bar.
/// </summary>
public sealed partial class EditorHudShell : CanvasLayer
{
    /// <summary>CanvasLayer z-index: above match HUD (4–6), cleanly below pause/main menus (10) and console (128).</summary>
    public const int DefaultLayer = 7;

    /// <summary>Cvar: when non-zero, cursor mode is hold-Tab instead of toggle-Tab (default 0 = toggle).</summary>
    public const string CvarCursorHold = "cl_editor_cursor_hold";

    /// <summary>Cvar: uniform scale multiplier for the editor Control HUD (0.75–1.75, default 1).</summary>
    public const string CvarHudScale = "cl_editor_hud_scale";

    /// <summary>Cvar: show the 1-line tool description callout beside the active tool on the rail (default 1).</summary>
    public const string CvarRailDesc = "cl_editor_rail_desc";

    /// <summary>Cvar: show bot navigation links while working with the Waypoint tool (default 1).</summary>
    public const string CvarWaypointLinks = "cl_editor_waypoint_links";

    /// <summary>Cvar: contextual hint strip display mode (0 = Always, 1 = UntilLearned, 2 = Never; default 1).</summary>
    public const string CvarHintsMode = "cl_editor_hints_mode";

    /// <summary>Cvar: serialized per-hint usage counts for <see cref="EditorHintsDisplayMode.UntilLearned"/> persistence.</summary>
    public const string CvarHintsLearned = "cl_editor_hints_learned";

    /// <summary>Cvar: enable the radial tool wheel on Q (default 1 = enabled).</summary>
    public const string CvarWheelEnabled = "cl_editor_wheel_enabled";

    /// <summary>Cvar: when non-zero, Q toggles the tool wheel instead of hold-to-open (default 0 = hold).</summary>
    public const string CvarWheelToggle = "cl_editor_wheel_toggle";

    /// <summary>Cvar: selection bounding-box size label visibility (0 = never, 1 = while dragging, 2 = always; default 2).</summary>
    public const string CvarSizeLabels = "cl_editor_size_labels";

    /// <summary>Cvar: editor measurement units (0 = game units 'u', 1 = metres 'm' at 32u = 1m; default 0).</summary>
    public const string CvarUnits = "cl_editor_units";

    /// <summary>Cvar: use colour-blind safe axis triad on handles and the orientation tripod (default 0).</summary>
    public const string CvarColorblindAxes = "cl_editor_colorblind_axes";

    /// <summary>Cvar: show the H10 player-size wireframe &amp; eye-height scale ghost (default 0).</summary>
    public const string CvarPlayerGhost = "cl_editor_player_ghost";

    /// <summary>Cvar: show the H10 ledge reachability overlay tinted by step/jump/crouch-jump height (default 0).</summary>
    public const string CvarReachOverlay = "cl_editor_reach_overlay";

    /// <summary>Cvar: first-run editor tour completion flag (0 = show tour on first entry, 1 = dismissed; default 0).</summary>
    public const string CvarTourDone = "cl_editor_tour_done";

    private readonly List<EditorHudPanel> _panels = new();
    private readonly HashSet<EditorWorkspace> _loadedWorkspaces = new()
    {
        EditorWorkspace.Blocks,
        EditorWorkspace.Fly,
        EditorWorkspace.Radiant,
        EditorWorkspace.Decorate,
        EditorWorkspace.Play,
    };

    private Control _root = null!;
    private EditorGizmoOverlay _gizmoOverlay = null!;
    private EditorRadiantWorkspace? _radiantWorkspace;
    private EditorBlocksWorkspace? _blocksWorkspace;
    private EditorDecorateWorkspace? _decorateWorkspace;
    private EditorTopBar _topBar = null!;
    private EditorStatusBar _statusBar = null!;
    private EditorInspectorPanel? _inspector;
    private EditorShapeBuilderCard? _shapeBuilderCard;
    private EditorFilterPanel? _filterPanel;
    private Atmosphere.EditorAtmospherePanel? _atmospherePanel;
    private EditorCrosshairLabel _crosshairLabel = null!;
    private EditorHintStrip _hintStrip = null!;
    private EditorSettingsDialog? _settingsDialog;
    private EditorToolWheel? _toolWheel;
    private EditorContextMenu? _contextMenu;
    private EditorCommandFinder? _commandFinder;
    private EditorFindReplaceDialog? _findReplaceDialog;
    private EditorBrowserDialog? _browserDialog;
    private EditorProblemsPanel? _problemsPanel;
    private EditorToastStack _toastStack = null!;
    private readonly JobBadge _skyJob = new("Sky");
    private readonly JobBadge _decorJob = new("Decorating");

    // Driven by the editor's existing sync. Keep the timers independent when a sky edit
    // also starts a decoration bake. Only touch label layout when something changes.
    private sealed class JobBadge(string title)
    {
        private Label? _label;
        private long _start, _lastTenth;
        private string? _lastStage;
        private float _scale;

        public void Sync(Control parent, float scale, string? stage, long start = 0)
        {
            if (stage == null)
            {
                if (_lastStage != null) _label!.Visible = false;
                _lastStage = null;
                return;
            }
            long now = System.Environment.TickCount64;
            if (_lastStage == null || start != 0) _start = start == 0 ? now : start;
            long tenth = (now - _start) / 100;
            if (_label == null)
            {
                _label = new Label
                {
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                    SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
                };
                parent.AddChild(_label);
            }
            if (_scale != scale)
            {
                _scale = scale;
                _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(14, scale));
                _label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
                _label.AddThemeStyleboxOverride("normal", EditorHudStyle.MakeChipBox(EditorHudPalette.Info, scale));
            }
            if (_lastStage == stage && _lastTenth == tenth) return;
            _lastStage = stage;
            _lastTenth = tenth;
            _label.Text = $"{title}   ·   {stage}   ·   {tenth / 600}:{tenth / 10 % 60:00}.{tenth % 10}";
            _label.Visible = true;
        }
    }

    private VBoxContainer _jobs = null!;

    internal void SyncGeneration(bool building)
    {
        var atmosphere = Atmosphere.AtmosphereHost.Current;
        if (IsEditing && atmosphere?.TakeSkyWarning() is { } warning)
            ShowStatusToast(warning, EditorTone.Warn);
        var (stage, started) = atmosphere?.SkyProgress ?? default;
        string? decor = _decorateWorkspace?.GenerationStage ?? (building ? "Applying details" : null);
        _skyJob.Sync(_jobs, _hudScale, stage, started);
        _decorJob.Sync(_jobs, _hudScale, decor);
        _jobs.Visible = _hudPanelsVisible && IsEditing && (stage != null || decor != null);
    }
    private EditorTourCard _tourCard = null!;
    private CenterContainer _cursorBannerAnchor = null!;
    private PanelContainer _cursorBanner = null!;
    private HBoxContainer _cursorBannerRow = null!;
    private EditorIconRect _cursorBannerIcon = null!;
    private Label _cursorBannerTitle = null!;
    private EditorInputCombo _cursorBannerToggleCombo = null!;
    private Label _cursorBannerToggleLabel = null!;
    private EditorInputCombo _cursorBannerPeekCombo = null!;
    private Label _cursorBannerPeekLabel = null!;

    private Action<string>? _commandSink;
    private Func<IVmapOp, bool>? _applyInspectorOp;
    private Action? _focusSelectionCallback;
    private Func<Vmap.EditorController?>? _controllerProvider;
    private Action<System.Numerics.Vector3, System.Numerics.Vector3>? _flyToCallback;
    private Action? _shapeBuilderCommitCallback;
    private Action? _shapeBuilderCancelCallback;
    private EditorWorkspace _activeEditWorkspace = EditorWorkspaceInfo.DefaultWorkspace;
    private bool _built;
    private bool _suppressCursorPill;
    private bool _cursorBannerRaisedForHints;
    private float _hudScale = 1f;
    private bool _highContrast;
    private bool _altAxisColors;
    private bool _hudPanelsVisible = true;
    private string? _lastSyncedPresetCvar;
    private string? _lastSyncedLearnedCvar;
    private string? _lastSyncedTourDoneCvar;
    private bool _hasCrosshairCacheKey;
    private CrosshairCacheKey _lastCrosshairCacheKey;
    private bool _wasSnapInvertedWhileDragging;
    private bool _hasInspectorCache;
    private VmapDocument? _lastInspectorDoc;
    private int _lastInspectorGeomVersion;
    private int _lastInspectorSelCount;
    private int _lastInspectorSelHash;
    private bool _lastInspectorTexLock;
    private const ulong MapCheckDebounceMs = 600;
    private VmapDocument? _lastCheckedDoc;
    private int _lastCheckedGeomVersion = -1;
    private uint _lastCheckedBlockVersion = uint.MaxValue;
    private VmapMapCheckJob? _mapCheckJob;
    private VmapMapCheckJob.IncrementalCapture? _mapCheckCapture;
    private VmapDocument? _mapCheckJobDoc;
    private int _mapCheckJobGeomVersion = -1;
    private uint _mapCheckJobBlockVersion = uint.MaxValue;
    private ulong _mapCheckDueMs;
    private bool _mapCheckDirty;
    private bool _mapCheckBackoff;
    private bool _mapCheckLogOnComplete;
    private IReadOnlyList<MapCheckIssue> _cachedProblems = Array.Empty<MapCheckIssue>();
    private int _cachedProblemCount;
    private int _cachedErrorCount;
    private bool _problemsPanelWantedOpen;

    public EditorHudShell()
    {
        Layer = DefaultLayer;
        Visible = false;
        Cursor.StateChanged += OnCursorStateChanged;
    }

    /// <summary>Pure cursor-mode state machine (Tab toggle/hold + temporary RMB look).</summary>
    public EditorCursorState Cursor { get; } = new();

    /// <summary>Contextual hint catalog and per-action learned tracker (backlog H5).</summary>
    public EditorHintTracker Hints { get; } = new();

    /// <summary>First-run tour state model (backlog H10).</summary>
    public EditorTourModel Tour { get; } = new(active: false);

    /// <summary>Click-through gizmo read-out &amp; orientation tripod overlay (backlog H9/H10).</summary>
    public EditorGizmoOverlay GizmoOverlay
    {
        get
        {
            EnsureBuilt();
            return _gizmoOverlay;
        }
    }

    /// <summary>Four-view Radiant workspace container (backlog R1–R3, plug-in dock slots for R4–R7).</summary>
    public EditorRadiantWorkspace RadiantWorkspace
    {
        get
        {
            EnsureBuilt();
            return EnsureRadiantWorkspace();
        }
    }

    /// <summary>True while editing inside the Radiant workspace.</summary>
    public bool IsRadiantActive => IsEditorSession && IsEditing && ActiveWorkspace == EditorWorkspace.Radiant;

    /// <summary>Blocks workspace container (backlog K4–K8: hotbar, shape strip, crosshair, palette, saved builds).</summary>
    public EditorBlocksWorkspace BlocksWorkspace
    {
        get
        {
            EnsureBuilt();
            return EnsureBlocksWorkspace();
        }
    }

    /// <summary>True while editing inside the Blocks workspace.</summary>
    public bool IsBlocksActive => IsEditorSession && IsEditing && ActiveWorkspace == EditorWorkspace.Blocks;

    /// <summary>True while the K5 Block Palette (<c>E</c>) modal is open.</summary>
    public bool IsBlocksPaletteOpen => _built && _blocksWorkspace is { IsPaletteOpen: true };

    /// <summary>Decorate workspace container (backlog D10, D15, D16, D3, D21: Steps 1–4 + Style Editor).</summary>
    public EditorDecorateWorkspace DecorateWorkspace
    {
        get
        {
            EnsureBuilt();
            return EnsureDecorateWorkspace();
        }
    }

    /// <summary>True while editing inside the Decorate workspace (<c>F8</c>).</summary>
    public bool IsDecorateActive => IsEditorSession && IsEditing && ActiveWorkspace == EditorWorkspace.Decorate;

    /// <summary>True when the lazy <see cref="DecorateWorkspace"/> has been constructed.</summary>
    public bool HasDecorateWorkspace => _decorateWorkspace is not null;

    /// <summary>True while the browser/properties/gallery dialog is open without eagerly constructing it.</summary>
    public bool IsBrowserDialogOpen => _built && _browserDialog is { IsOpen: true };

    /// <summary>Lazy thumbnail cache supplier wired into <see cref="BrowserDialog"/> and <see cref="RadiantWorkspace"/>
    /// only when either is first constructed.</summary>
    public Func<VortexArena.Game.Hud.EditorThumbnailCache>? ThumbnailsProvider { get; set; }

    /// <summary>Callback invoked once when the lazy <see cref="DecorateWorkspace"/> is first constructed.</summary>
    public Action<EditorDecorateWorkspace>? OnDecorateWorkspaceCreated { get; set; }

    /// <summary>Close the browser dialog if it has already been constructed and is open.</summary>
    public void CloseBrowserDialogIfOpen()
    {
        if (_browserDialog is { IsOpen: true })
            _browserDialog.Close();
    }

    /// <summary>Sync <see cref="EditorBrowserDialog.IsEditorSession"/> only if the dialog is already constructed.</summary>
    public void SyncBrowserDialogSession(bool isEditorSession)
    {
        if (_browserDialog is not null)
            _browserDialog.IsEditorSession = isEditorSession;
    }

    /// <summary>True while the D21 Style Editor panel inside Decorate is open.</summary>
    public bool IsDecorateStyleEditorOpen => _built && _decorateWorkspace is { IsStyleEditorOpen: true };

    /// <summary>Stacked confirmation toast list (backlog H10).</summary>
    public EditorToastStack ToastStack
    {
        get
        {
            EnsureBuilt();
            return _toastStack;
        }
    }

    /// <summary>Dismissible bottom-right first-run tour card (backlog H10).</summary>
    public EditorTourCard TourCard
    {
        get
        {
            EnsureBuilt();
            return _tourCard;
        }
    }

    /// <summary>Click-through crosshair readout overlay (backlog H5, replacing legacy <c>EditorActionPanel</c>).</summary>
    public EditorCrosshairLabel CrosshairLabel
    {
        get
        {
            EnsureBuilt();
            return _crosshairLabel;
        }
    }

    /// <summary>Click-through bottom-center contextual hint strip (backlog H5).</summary>
    public EditorHintStrip HintStrip
    {
        get
        {
            EnsureBuilt();
            return _hintStrip;
        }
    }

    /// <summary>Full-rect Control root carrying the scaled editor <see cref="Theme"/>.</summary>
    public Control Root
    {
        get
        {
            EnsureBuilt();
            return _root;
        }
    }

    /// <summary>Full-width docked top bar (workspace tabs, map name, safety alerts, utility hooks).</summary>
    public EditorTopBar TopBar
    {
        get
        {
            EnsureBuilt();
            return _topBar;
        }
    }

    /// <summary>Full-width docked bottom status bar (grid, align, snap, selection, coords, lighting, undo, save).</summary>
    public EditorStatusBar StatusBar
    {
        get
        {
            EnsureBuilt();
            return _statusBar;
        }
    }

    /// <summary>Modal Map Editor Settings dialog (backlog S1 &amp; S4).</summary>
    public EditorSettingsDialog SettingsDialog
    {
        get
        {
            EnsureBuilt();
            return EnsureSettingsDialog();
        }
    }

    /// <summary>True while the Editor Settings dialog is open.</summary>
    public bool IsSettingsOpen => _built && _settingsDialog is { IsOpen: true };

    /// <summary>Right-docked collapsible Inspector panel for the active selection (backlog H4).</summary>
    public EditorInspectorPanel Inspector
    {
        get
        {
            EnsureBuilt();
            return EnsureInspector();
        }
    }

    /// <summary>Floating Shape Builder parameter card (backlog T11 &amp; T12, mockup 3-D).</summary>
    public EditorShapeBuilderCard ShapeBuilderCard
    {
        get
        {
            EnsureBuilt();
            return EnsureShapeBuilderCard();
        }
    }

    /// <summary>Kind-level visibility filter panel toggled via <c>editor_filter</c> (backlog T14).</summary>
    public EditorFilterPanel FilterPanel
    {
        get
        {
            EnsureBuilt();
            return EnsureFilterPanel();
        }
    }

    /// <summary>Reads a file of the game's data for the sky pictures. Set before the shell is built.</summary>
    public Func<string, byte[]?>? ReadGameFile { get; set; }

    /// <summary>The Sky and Weather panel, opened with <c>editor_atmosphere</c>.</summary>
    public Atmosphere.EditorAtmospherePanel AtmospherePanel
    {
        get
        {
            EnsureBuilt();
            return EnsureAtmospherePanel();
        }
    }

    /// <summary>Toggle the T14 visibility filter panel open or closed.</summary>
    public void ToggleFilterPanel()
    {
        EnsureBuilt();
        if (_filterPanel is { IsOpen: true })
        {
            _filterPanel.Toggle();
            return;
        }
        EditorFilterPanel panel = EnsureFilterPanel();
        panel.Sync(_controllerProvider?.Invoke()?.Visibility, shellActive: IsEditorSession && IsEditing && !_suppressCursorPill, hudPanelsVisible: _hudPanelsVisible);
        panel.Toggle();
    }

    /// <summary>Explicitly open or close the T14 visibility filter panel.</summary>
    public void SetFilterPanelOpen(bool open)
    {
        EnsureBuilt();
        if (!open)
        {
            _filterPanel?.SetOpen(false);
            return;
        }
        EditorFilterPanel panel = EnsureFilterPanel();
        panel.Sync(_controllerProvider?.Invoke()?.Visibility, shellActive: IsEditorSession && IsEditing && !_suppressCursorPill, hudPanelsVisible: _hudPanelsVisible);
        panel.SetOpen(true);
    }
    /// <summary>Centered radial tool &amp; mode wheel overlay (backlog H6).</summary>
    public EditorToolWheel ToolWheel
    {
        get
        {
            EnsureBuilt();
            return EnsureToolWheel();
        }
    }

    /// <summary>Control-based cascading right-click context menu (backlog H7, replacing legacy <c>EditorMenuPanel</c>).</summary>
    public EditorContextMenu ContextMenu
    {
        get
        {
            EnsureBuilt();
            return EnsureContextMenu();
        }
    }

    /// <summary>Centered modal Command Finder (<c>F1</c> / <c>editor_find</c>, backlog H8).</summary>
    public EditorCommandFinder CommandFinder
    {
        get
        {
            EnsureBuilt();
            return EnsureCommandFinder();
        }
    }

    /// <summary>Floating Find &amp; Replace dialog (<c>editor_find_replace</c>, backlog T8).</summary>
    public EditorFindReplaceDialog FindReplaceDialog
    {
        get
        {
            EnsureBuilt();
            return EnsureFindReplaceDialog();
        }
    }

    /// <summary>Control-based modal browser, property grid, and T6 thumbnail gallery (decision O6-B).</summary>
    public EditorBrowserDialog BrowserDialog
    {
        get
        {
            EnsureBuilt();
            return EnsureBrowserDialog();
        }
    }

    /// <summary>Docked live Map Problems panel (<c>editor_check_map</c> / top-bar Problems chip, backlog T10).</summary>
    public EditorProblemsPanel ProblemsPanel
    {
        get
        {
            EnsureBuilt();
            return EnsureProblemsPanel();
        }
    }

    /// <summary>Latest cached total issue count from <see cref="SyncMapChecker"/> (backlog T10).</summary>
    public int CachedProblemCount => _cachedProblemCount;

    /// <summary>Latest cached error-severity issue count from <see cref="SyncMapChecker"/> (backlog T10).</summary>
    public int CachedErrorCount => _cachedErrorCount;

    /// <summary>Latest cached <see cref="MapCheckIssue"/> list from <see cref="SyncMapChecker"/> (backlog T10).</summary>
    public IReadOnlyList<MapCheckIssue> CachedProblems => _cachedProblems;

    /// <summary>True while any modal editor overlay (<see cref="ToolWheel"/>, <see cref="ContextMenu"/>, <see cref="CommandFinder"/>, <see cref="FindReplaceDialog"/>, <see cref="BrowserDialog"/>, Blocks Palette, or Decorate Style Editor) is open.</summary>
    public bool IsAnyOverlayOpen
        => _built && (_toolWheel is { IsOpen: true }
                      || _contextMenu is { IsOpen: true }
                      || _commandFinder is { IsOpen: true }
                      || _findReplaceDialog is { IsOpen: true }
                      || _browserDialog is { IsOpen: true }
                      || _blocksWorkspace is { IsPaletteOpen: true }
                      || _decorateWorkspace is { IsStyleEditorOpen: true });

    /// <summary>Optional provider returning <c>(ActiveTool, ActiveMode, AlignGridSize)</c> for <c>editor_wheel</c>.</summary>
    public Func<(EditorTool Tool, ToolMode Mode, float AlignGridSize)>? ToolWheelStateProvider { get; set; }
    /// <summary>
    /// Active workspace. Reports <see cref="EditorWorkspace.Play"/> while playtesting inside an editor
    /// session, and the active edit workspace (<c>Blocks</c>, <c>Fly</c>, <c>Radiant</c>, or <c>Decorate</c>)
    /// while free-flying in EDIT.
    /// </summary>
    public EditorWorkspace ActiveWorkspace
        => IsEditorSession && !IsEditing ? EditorWorkspace.Play : _activeEditWorkspace;

    /// <summary>Console command sink routed from <c>NetGame</c> for clickable bar buttons and playtest toggle.</summary>
    public Action<string>? CommandSink
    {
        get => _commandSink;
        set
        {
            _commandSink = value;
            if (_built)
            {
                _topBar.CommandSink = value;
                _statusBar.CommandSink = value;
                if (_settingsDialog is not null) _settingsDialog.CommandSink = value;
                if (_toolWheel is not null) _toolWheel.CommandSink = DispatchCommand;
                if (_contextMenu is not null) _contextMenu.CommandSink = DispatchCommand;
                if (_commandFinder is not null) _commandFinder.CommandSink = DispatchCommand;
                if (_browserDialog is not null) _browserDialog.CommandSink = DispatchCommand;
                if (_blocksWorkspace is not null) _blocksWorkspace.CommandSink = DispatchCommand;
                if (_decorateWorkspace is not null) _decorateWorkspace.CommandSink = DispatchCommand;
            }
        }
    }

    /// <summary>
    /// Callback wired by the host (<c>NetGame</c>) to apply undoable Inspector edits through
    /// <c>EditorController.CommitOp</c> and refresh the rendered editor world.
    /// </summary>
    public Func<IVmapOp, bool>? ApplyInspectorOp
    {
        get => _applyInspectorOp;
        set
        {
            _applyInspectorOp = value;
            if (_built)
            {
                if (_inspector is not null) _inspector.ApplyOpSink = DispatchInspectorOp;
                if (_findReplaceDialog is not null) _findReplaceDialog.ApplyOpSink = DispatchInspectorOp;
                if (_radiantWorkspace is not null) _radiantWorkspace.CommitOpSink = DispatchInspectorOp;
                if (_decorateWorkspace is not null) _decorateWorkspace.ApplyOpSink = DispatchInspectorOp;
            }
        }
    }

    /// <summary>Provider returning the active <see cref="Vmap.EditorController"/> for Find &amp; Replace and Problems fly/select.</summary>
    public Func<Vmap.EditorController?>? ControllerProvider
    {
        get => _controllerProvider;
        set
        {
            _controllerProvider = value;
            if (_built)
            {
                if (_findReplaceDialog is not null) _findReplaceDialog.ControllerProvider = value;
                if (_radiantWorkspace is not null) _radiantWorkspace.ControllerProvider = value;
            }
        }
    }

    /// <summary>Callback flying the free-fly camera to <c>(focusPos, lookAtPos)</c> (backlog T8/T10).</summary>
    public Action<System.Numerics.Vector3, System.Numerics.Vector3>? FlyToCallback
    {
        get => _flyToCallback;
        set
        {
            _flyToCallback = value;
            if (_built)
            {
                if (_findReplaceDialog is not null) _findReplaceDialog.FlyToCallback = value;
                if (_radiantWorkspace is not null) _radiantWorkspace.FlyToCallback = value;
                if (_decorateWorkspace is not null) _decorateWorkspace.FlyToCallback = value;
            }
        }
    }

    /// <summary>Callback wired by the host to frame the camera onto the current selection.</summary>
    public Action? FocusSelectionCallback
    {
        get => _focusSelectionCallback;
        set
        {
            _focusSelectionCallback = value;
            if (_built && _inspector is not null)
                _inspector.FocusSelectionCallback = DispatchFocusSelection;
        }
    }

    /// <summary>Callback wired by the host to commit the active Shape Builder preview and refresh the world.</summary>
    public Action? ShapeBuilderCommitCallback
    {
        get => _shapeBuilderCommitCallback;
        set
        {
            _shapeBuilderCommitCallback = value;
            if (_built && _shapeBuilderCard is not null)
                _shapeBuilderCard.CommitRequested = value;
        }
    }

    /// <summary>Callback wired by the host to cancel the active Shape Builder preview.</summary>
    public Action? ShapeBuilderCancelCallback
    {
        get => _shapeBuilderCancelCallback;
        set
        {
            _shapeBuilderCancelCallback = value;
            if (_built && _shapeBuilderCard is not null)
                _shapeBuilderCard.CancelRequested = value;
        }
    }

    /// <summary>True when a text-entry control inside the HUD shell (such as an Inspector, Find &amp; Replace, Shape Builder, or Browser Dialog field) holds focus.</summary>
    public bool HasTextInputFocus =>
        _built && ((_inspector is { HasTextInputFocus: true })
                   || (_findReplaceDialog is { HasTextInputFocus: true })
                   || (_browserDialog is { HasTextInputFocus: true })
                   || (_shapeBuilderCard is { HasTextInputFocus: true })
                   || (_radiantWorkspace is { HasTextInputFocus: true })
                   || (_blocksWorkspace is { HasTextInputFocus: true })
                   || (_decorateWorkspace is { HasTextInputFocus: true })
                   || (IsInsideTree()
                       && GetViewport()?.GuiGetFocusOwner() is LineEdit or TextEdit
                       && _root.IsAncestorOf(GetViewport()!.GuiGetFocusOwner()!)));

    /// <summary>All registered <see cref="EditorHudPanel"/> instances hosted in this shell.</summary>
    public IReadOnlyList<EditorHudPanel> Panels => _panels;

    /// <summary>Vertical left-docked tool rail panel (backlog H3).</summary>
    public EditorToolRail? ToolRail { get; private set; }

    /// <summary>Horizontal contextual option bar panel docked below the top bar (backlog H3).</summary>
    public EditorOptionBar? OptionBar { get; private set; }

    /// <summary>Callback wired by the host to clear placed measurement points for <c>editor_measure clear</c>.</summary>
    public Action? ClearMeasureCallback { get; set; }

    /// <summary>Current clamped editor HUD scale (<see cref="CvarHudScale"/>).</summary>
    public float HudScale => _hudScale;

    /// <summary>True while the current match is running the map-editor gametype.</summary>
    public bool IsEditorSession { get; private set; }

    /// <summary>True while the local mapper is free-flying in EDIT (false in PLAYTEST).</summary>
    public bool IsEditing { get; private set; }

    /// <summary>True when cursor mode (or a free-cursor workspace like Radiant) frees the mouse pointer right now.</summary>
    public bool PointerVisible => IsEditorSession && IsEditing && Cursor.PointerVisible;

    /// <summary>True while cursor mode (or a temporary RMB peek from cursor mode) is active.</summary>
    public bool IsCursorSessionActive => IsEditorSession && IsEditing && Cursor.IsCursorSessionActive;

    /// <summary>Raised whenever cursor visibility or temporary-look state transitions.</summary>
    public event Action? CursorStateChanged;

    /// <summary>Raised whenever any modal overlay (<see cref="ToolWheel"/>, <see cref="ContextMenu"/>, <see cref="CommandFinder"/>) opens or closes.</summary>
    public event Action? OverlayStateChanged;

    /// <summary>Raised whenever <see cref="SetWorkspace"/> changes the active workspace.</summary>
    public event Action<EditorWorkspace>? WorkspaceChanged;

    /// <summary>Raised whenever the Editor Settings modal opens or closes.</summary>
    public event Action<bool>? SettingsStateChanged;

    /// <summary>Open the Editor Settings modal dialog (optionally targeting a specific page).</summary>
    public void OpenSettings(EditorSettingsPage? page = null)
    {
        EnsureBuilt();
        EnsureSettingsDialog().Open(page);
    }

    /// <summary>Close the Editor Settings modal dialog if open.</summary>
    public void CloseSettings()
    {
        if (!_built || _settingsDialog is null)
            return;
        _settingsDialog.Close();
    }

    /// <summary>Toggle the Editor Settings modal dialog open or closed.</summary>
    public void ToggleSettings()
    {
        EnsureBuilt();
        EnsureSettingsDialog().Toggle();
    }

    /// <summary>Route Escape to the Editor Settings dialog when open. Returns true if consumed.</summary>
    public bool HandleSettingsEscape()
        => _built && _settingsDialog is not null && _settingsDialog.HandleEscape();

    /// <summary>Register persisted editor HUD cvars and every missing <see cref="EditorCvarRegistry"/> entry at boot.</summary>
    public static void RegisterDefaults(CvarService cvars)
    {
        ArgumentNullException.ThrowIfNull(cvars);
        cvars.Register(CvarCursorHold, "0", CvarFlags.Save);
        cvars.Register(CvarHudScale, "1", CvarFlags.Save);
        // O4-B: defaults to "blocks" now that Blocks (K1-K8) is shipped and loaded.
        cvars.Register(EditorWorkspaceInfo.CvarDefaultWorkspace, EditorWorkspaceInfo.DefaultWorkspaceValue, CvarFlags.Save);
        cvars.Register(CvarRailDesc, "1", CvarFlags.Save);
        cvars.Register(CvarWaypointLinks, "1", CvarFlags.Save);
        cvars.Register(CvarHintsMode, "1", CvarFlags.Save);
        cvars.Register(CvarHintsLearned, "", CvarFlags.Save);
        cvars.Register(CvarWheelEnabled, "1", CvarFlags.Save);
        cvars.Register(CvarWheelToggle, "0", CvarFlags.Save);
        cvars.Register(CvarSizeLabels, "2", CvarFlags.Save);
        cvars.Register(CvarUnits, "0", CvarFlags.Save);
        cvars.Register(CvarColorblindAxes, "0", CvarFlags.Save);
        cvars.Register(CvarPlayerGhost, "0", CvarFlags.Save);
        cvars.Register(CvarReachOverlay, "0", CvarFlags.Save);
        cvars.Register(CvarTourDone, "0", CvarFlags.Save);

        // S2 unified registry: register every remaining cl_editor_* cvar and attach help descriptions for all of them.
        IReadOnlyList<EditorCvarSpec> all = EditorCvarRegistry.All;
        for (int i = 0; i < all.Count; i++)
        {
            EditorCvarSpec spec = all[i];
            cvars.Register(spec.Name, spec.DefaultValue, spec.Persist ? CvarFlags.Save : CvarFlags.None, spec.Help);
        }
    }

    /// <summary>
    /// Register the <c>editor_cursor [0|1|toggle]</c> and
    /// <c>editor_workspace &lt;blocks|fly|radiant|decorate|play&gt;</c> console/bind commands.
    /// </summary>
    public static void RegisterCommands(ConfigInterpreter interp, Func<EditorHudShell?> shellResolver)
    {
        ArgumentNullException.ThrowIfNull(interp);
        ArgumentNullException.ThrowIfNull(shellResolver);

        interp.RegisterCommand("editor_cursor", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_cursor: available only while free-flying in the map editor");
                return;
            }

            if (argv.Count <= 1 || string.Equals(argv[1], "toggle", StringComparison.OrdinalIgnoreCase))
            {
                shell.SetCursorFree(!shell.Cursor.CursorFree);
                Log.Info($"editor cursor: {(shell.Cursor.PointerVisible ? "free" : "mouse-look")}");
                return;
            }

            string arg = argv[1].ToLowerInvariant();
            if (arg is "1" or "on" or "true" or "free")
            {
                shell.SetCursorFree(true);
                Log.Info("editor cursor: free");
                return;
            }

            if (arg is "0" or "off" or "false" or "look")
            {
                shell.SetCursorFree(false);
                Log.Info("editor cursor: mouse-look");
                return;
            }

            Log.Help("usage: editor_cursor [0|1|toggle]");
        });

        interp.RegisterCommand("editor_workspace", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession)
            {
                Log.Info("editor_workspace: available only in the map editor");
                return;
            }

            if (argv.Count <= 1)
            {
                Log.Info($"editor workspace: {EditorWorkspaceInfo.Label(shell.ActiveWorkspace)}");
                Log.Help("usage: editor_workspace <blocks|fly|radiant|decorate|play>");
                return;
            }

            if (!EditorWorkspaceInfo.TryParse(argv[1], out EditorWorkspace target))
            {
                Log.Help($"editor_workspace: unknown workspace '{argv[1]}' (use: blocks, fly, radiant, decorate, play)");
                return;
            }

            shell.SetWorkspace(target);
        });

        interp.RegisterCommand("editor_measure", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_measure: available only while free-flying in the map editor");
                return;
            }

            string verb = argv.Count > 1 ? argv[1].ToLowerInvariant() : "clear";
            if (verb is "clear" or "reset" or "cancel")
            {
                shell.ClearMeasureCallback?.Invoke();
                Log.Info("editor: cleared measure points");
                return;
            }

            Log.Help("usage: editor_measure clear");
        });

        interp.RegisterCommand("editor_hints_reset", _ =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is not null)
                shell.ResetLearnedHints(Menu.MenuState.Cvars);
            else
                Menu.MenuState.Cvars?.Set(CvarHintsLearned, string.Empty);

            Log.Info("editor hints: learned progress reset");
        });

        interp.RegisterCommand("editor_settings", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession)
            {
                Menu.MenuCommand.OpenDialogOverlay?.Invoke("EditorSettings");
                return;
            }

            if (argv.Count > 1)
            {
                string verb = argv[1].Trim().ToLowerInvariant();
                if (verb is "close" or "hide" or "0" or "off")
                {
                    shell.CloseSettings();
                    return;
                }
                if (verb is "open" or "show" or "1" or "on")
                {
                    shell.OpenSettings();
                    return;
                }
                if (EditorSettingsPageInfo.TryParse(argv[1], out EditorSettingsPage targetPage))
                {
                    shell.OpenSettings(targetPage);
                    return;
                }
            }

            shell.ToggleSettings();
        });

        interp.RegisterCommand("editor_wheel", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_wheel: available only while free-flying in the map editor");
                return;
            }

            if (Menu.MenuState.Cvars is { } cv
                && !string.IsNullOrWhiteSpace(cv.GetString(CvarWheelEnabled))
                && cv.GetFloat(CvarWheelEnabled) == 0f)
            {
                Log.Info("editor_wheel: disabled (cl_editor_wheel_enabled 0)");
                return;
            }

            string verb = argv.Count > 1 ? argv[1].ToLowerInvariant() : "toggle";
            if (verb is "close" or "cancel" or "0" or "off")
            {
                shell.ToolWheel.Cancel();
                return;
            }

            if (verb is "commit")
            {
                shell.ToolWheel.CommitAndClose();
                return;
            }

            if (shell.ToolWheel.IsOpen && verb is "toggle")
            {
                shell.ToolWheel.CommitAndClose();
                return;
            }

            shell.OpenToolWheel(toggleMode: true);
        });

        interp.RegisterCommand("editor_find", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_find: available only while free-flying in the map editor");
                return;
            }

            if (argv.Count > 1)
            {
                string verb = argv[1].Trim().ToLowerInvariant();
                if (argv.Count == 2 && verb is "close" or "hide" or "0" or "off")
                {
                    shell.CloseCommandFinder();
                    return;
                }
                if (argv.Count == 2 && verb is "open" or "show" or "1" or "on")
                {
                    shell.OpenCommandFinder();
                    return;
                }
                if (argv.Count == 2 && verb is "toggle")
                {
                    shell.ToggleCommandFinder();
                    return;
                }

                string query = string.Join(' ', argv.Skip(1));
                shell.OpenCommandFinder(query);
            }
            else
            {
                shell.ToggleCommandFinder();
            }
        });

        interp.RegisterCommand("editor_find_replace", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_find_replace: available only while free-flying in the map editor");
                return;
            }

            string arg = argv.Count > 1 ? argv[1].Trim().ToLowerInvariant() : string.Empty;
            if (arg is "close" or "hide" or "0" or "off")
                shell.CloseFindReplace();
            else
                shell.ToggleFindReplace(arg.Length > 0 ? arg : null);
        });

        interp.RegisterCommand("editor_check_map", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_check_map: available only while free-flying in the map editor");
                return;
            }

            string verb = argv.Count > 1 ? argv[1].Trim().ToLowerInvariant() : "toggle";
            if (verb is "close" or "hide" or "0" or "off")
            {
                shell.CloseProblemsPanel();
                return;
            }

            if (verb is "refresh" or "run" or "open" or "show" or "1" or "on")
            {
                shell.ForceRefreshMapCheck(logSummary: true);
                shell.OpenProblemsPanel();
                return;
            }

            if (shell.ProblemsPanel.IsOpen)
            {
                shell.CloseProblemsPanel();
            }
            else
            {
                shell.ForceRefreshMapCheck(logSummary: true);
                shell.OpenProblemsPanel();
            }
        });

        interp.RegisterCommand("editor_tour", argv =>
        {
            EditorHudShell? shell = shellResolver();
            string arg = argv.Count > 1 ? argv[1].ToLowerInvariant() : "replay";
            if (arg is "0" or "off" or "dismiss" or "done" or "hide")
            {
                if (shell is not null)
                    shell.DismissTour(Menu.MenuState.Cvars);
                else
                    Menu.MenuState.Cvars?.Set(CvarTourDone, "1");
                Log.Info("editor tour: dismissed");
                return;
            }

            if (shell is not null)
            {
                shell.CloseSettings();
                shell.RestartTour(Menu.MenuState.Cvars);
            }
            else
            {
                Menu.MenuState.Cvars?.Set(CvarTourDone, "0");
            }

            Log.Info("editor tour: replaying first-run tour");
        });

        interp.RegisterCommand("editor_decorate", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession)
            {
                Log.Info("editor_decorate: available only in the map editor");
                return;
            }

            shell.SetWorkspace(EditorWorkspace.Decorate);
            if (argv.Count > 2 && string.Equals(argv[1], "apply", StringComparison.OrdinalIgnoreCase))
            {
                string? variant = argv.Count > 3 ? argv[3] : null;
                if (shell.DecorateWorkspace.TrySelectTheme(argv[2], variant))
                    shell.DecorateWorkspace.SetStep(VortexArena.Decor.DecorateStep.Style);
            }
            else if (argv.Count > 1)
            {
                shell.DecorateWorkspace.TrySetStepFromToken(argv[1]);
            }
        });

        interp.RegisterCommand("editor_atmosphere", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_atmosphere: available only while editing in the map editor");
                return;
            }

            string verb = argv.Count > 1 ? argv[1].Trim().ToLowerInvariant() : "toggle";
            if (verb is "toggle")
                shell.AtmospherePanel.SetOpen(!shell.AtmospherePanel.IsOpen);
            else if (verb is "close" or "0")
                shell.AtmospherePanel.SetOpen(false);
            else if (argv.Count > 2 && verb is ("sky" or "weather"))
            {
                if (!shell.AtmospherePanel.Use(verb, string.Join(' ', System.Linq.Enumerable.Skip(argv, 2))))
                    Log.Info($"editor_atmosphere: no {verb} preset called '{argv[2]}'");
            }
            else if (!shell.AtmospherePanel.OpenTab(verb))
                Log.Info("editor_atmosphere [sky | weather | time | close], editor_atmosphere sky|weather <preset> [key=value ...]");
        }, "Open the sky and weather panel of the map editor");

        interp.RegisterCommand("editor_style_editor", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsEditorSession || !shell.IsEditing)
            {
                Log.Info("editor_style_editor: available only while editing in the map editor");
                return;
            }

            string verb = argv.Count > 1 ? argv[1].Trim().ToLowerInvariant() : "toggle";
            if (verb is "close" or "hide" or "0" or "off")
            {
                shell.DecorateWorkspace.CloseStyleEditor();
                return;
            }

            if (shell.ActiveWorkspace != EditorWorkspace.Decorate)
                shell.SetWorkspace(EditorWorkspace.Decorate);

            if (verb is "open" or "show" or "1" or "on")
                shell.DecorateWorkspace.OpenStyleEditor();
            else
                shell.DecorateWorkspace.ToggleStyleEditor();

            if (shell.DecorateWorkspace.IsStyleEditorOpen && !shell.PointerVisible)
                shell.SetCursorFree(true);
        });

        interp.RegisterCommand("editor_decor_compare", argv =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsDecorateActive)
                return;

            string verb = argv.Count > 1 ? argv[1].Trim().ToLowerInvariant() : "toggle";
            if (verb is "split" or "wipe")
                shell.DecorateWorkspace.ToggleSplitCompare();
            else if (verb is "1" or "on" or "original")
                shell.DecorateWorkspace.SetHoldCompareOriginal(true);
            else if (verb is "0" or "off" or "decorated")
                shell.DecorateWorkspace.SetHoldCompareOriginal(false);
            else
                shell.DecorateWorkspace.SetHoldCompareOriginal(!shell.DecorateWorkspace.State.HoldCompareOriginal);
        });

        interp.RegisterCommand("editor_decor_reroll", _ =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsDecorateActive)
                return;
            shell.DecorateWorkspace.RerollActiveSeed();
        });

        interp.RegisterCommand("editor_decor_pin", _ =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is null || !shell.IsDecorateActive)
                return;
            shell.DecorateWorkspace.TogglePinSelectedPiece();
        });
    }

    public override void _Ready()
    {
        EnsureBuilt();
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        RefreshPanelInteractivity();
        UpdateCursorBanner();
    }

    public override void _ExitTree()
    {
        CancelMapCheckJob();
        VmapMapCheckJob.ClearPools();
        Cursor.StateChanged -= OnCursorStateChanged;
        base._ExitTree();
    }

    /// <summary>Mark a workspace implementation as loaded so switching to it skips placeholder toasts.</summary>
    public void MarkWorkspaceLoaded(EditorWorkspace workspace, bool loaded = true)
    {
        if (loaded)
            _loadedWorkspaces.Add(workspace);
        else
            _loadedWorkspaces.Remove(workspace);
    }

    /// <summary>True when a workspace's dedicated UI/tooling has registered itself as loaded.</summary>
    public bool IsWorkspaceLoaded(EditorWorkspace workspace) => _loadedWorkspaces.Contains(workspace);

    /// <summary>
    /// Switch to <paramref name="workspace"/>.
    /// <see cref="EditorWorkspace.Play"/> invokes <c>editor_playtest</c>; the four edit workspaces update
    /// <see cref="ActiveWorkspace"/>, sync <see cref="EditorCursorState.WorkspaceForcesFreeCursor"/>, and
    /// display a concise status toast when a workspace's dedicated panel is not loaded yet.
    /// </summary>
    public bool SetWorkspace(EditorWorkspace workspace, bool showToast = true)
    {
        EnsureBuilt();

        if (workspace == EditorWorkspace.Play)
        {
            Log.Info("editor workspace: Play (toggling playtest)");
            _commandSink?.Invoke("editor_playtest");
            WorkspaceChanged?.Invoke(EditorWorkspace.Play);
            return true;
        }

        bool returningFromPlaytest = IsEditorSession && !IsEditing;
        bool changed = _activeEditWorkspace != workspace;
        if (changed && IsEditorSession && IsEditing)
            FreeCursorForDecorate(workspace == EditorWorkspace.Decorate);
        _activeEditWorkspace = workspace;
        _topBar.SetActiveWorkspace(workspace);
        Vmap.EditorBinds.ActiveWorkspace = ActiveWorkspace;

        if (IsEditorSession && IsEditing)
            Cursor.WorkspaceForcesFreeCursor = EditorWorkspaceInfo.ForcesFreeCursor(workspace);
        else if (returningFromPlaytest)
            _commandSink?.Invoke("editor_playtest");

        UpdateWorkspaceChromeVisibility();

        if (showToast)
        {
            if (!_loadedWorkspaces.Contains(workspace))
            {
                string message = workspace switch
                {
                    EditorWorkspace.Blocks => "Blocks workspace active — block layer & hotbar coming in Phase 3",
                    EditorWorkspace.Radiant => "Radiant workspace active — free cursor on (four-view panes coming in Phase 2)",
                    EditorWorkspace.Decorate => "Decorate workspace active — style gallery coming in Phase 5",
                    _ => $"{EditorWorkspaceInfo.Label(workspace)} workspace active",
                };
                ShowStatusToast(message, EditorTone.Info);
            }
            else
            {
                HideStatusToast();
            }
        }

        if (changed)
        {
            Log.Info($"editor workspace: {EditorWorkspaceInfo.Label(workspace)}");
            WorkspaceChanged?.Invoke(workspace);
        }

        return true;
    }

    /// <summary>
    /// Decorations are picked with a visible pointer, so entering Decorate frees it. Tab still takes it back. Leaving
    /// returns the pointer to how the other workspace had it.
    /// </summary>
    private void FreeCursorForDecorate(bool entering)
    {
        bool leaving = !entering && _activeEditWorkspace == EditorWorkspace.Decorate;
        if (entering) _cursorFreeOutsideDecorate = Cursor.CursorFree;
        if (entering || leaving) Cursor.SetCursorFree(entering || _cursorFreeOutsideDecorate);
    }

    private bool _cursorFreeOutsideDecorate;

    /// <summary>Display a transient click-through confirmation toast in the stacked toast list beneath <see cref="TopBar"/>.</summary>
    public void ShowStatusToast(
        string message,
        EditorTone tone = EditorTone.Info,
        double durationSeconds = 3.5,
        EditorIconId? icon = null)
    {
        EnsureBuilt();
        if (string.IsNullOrWhiteSpace(message))
            return;

        _toastStack.Push(message, tone, durationSeconds, icon);
        _toastStack.Visible = Visible && _toastStack.ActiveCount > 0;
    }

    /// <summary>Dismiss all active confirmation toasts immediately.</summary>
    public void HideStatusToast()
    {
        if (_built)
            _toastStack.Clear();
    }

    /// <summary>Replay the H10 first-run tour from step 0 and clear <see cref="CvarTourDone"/>.</summary>
    public void RestartTour(CvarService? cvars = null)
    {
        EnsureBuilt();
        CvarService? target = cvars ?? Menu.MenuState.Cvars;
        if (target is not null)
        {
            _lastSyncedTourDoneCvar = "0";
            target.Set(CvarTourDone, "0");
        }
        _tourCard.RestartTour();
        _tourCard.SyncVisibility(IsEditorSession && IsEditing, _suppressCursorPill, PointerVisible);
    }

    /// <summary>Dismiss the H10 first-run tour and persist <c>cl_editor_tour_done 1</c>.</summary>
    public void DismissTour(CvarService? cvars = null)
    {
        EnsureBuilt();
        CvarService? target = cvars ?? Menu.MenuState.Cvars;
        if (target is not null)
        {
            _lastSyncedTourDoneCvar = "1";
            target.Set(CvarTourDone, "1");
        }
        _tourCard.DismissTour();
    }

    /// <summary>Register a panel with the shell so its scale, hit-testing, and interactivity stay in sync.</summary>
    public void AddPanel(EditorHudPanel panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        EnsureBuilt();

        if (!_panels.Contains(panel))
            _panels.Add(panel);

        if (panel.GetParent() is null)
            _root.AddChild(panel);

        panel.ApplyHudScale(_hudScale);
        panel.SetInteractive(PointerVisible);
    }

    /// <summary>Unregister and detach a previously added panel.</summary>
    public void RemovePanel(EditorHudPanel panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        _panels.Remove(panel);
        if (_built && panel.GetParent() == _root)
            _root.RemoveChild(panel);
    }

    /// <summary>True when <paramref name="screenPos"/> lies inside any visible registered editor panel.</summary>
    public bool IsPointOverPanel(Vector2 screenPos)
    {
        if (!Visible)
            return false;

        for (int i = 0; i < _panels.Count; i++)
        {
            EditorHudPanel panel = _panels[i];
            if (GodotObject.IsInstanceValid(panel) && panel.ContainsPoint(screenPos))
                return true;
        }

        if (_built && _radiantWorkspace is { Visible: true } && _radiantWorkspace.IsPointOverInteractiveChrome(screenPos))
            return true;

        if (_built && _blocksWorkspace is { Visible: true } && _blocksWorkspace.IsPointOverInteractiveChrome(screenPos))
            return true;

        if (_built && _decorateWorkspace is { Visible: true } && _decorateWorkspace.IsPointOverInteractiveChrome(screenPos))
            return true;

        return false;
    }

    /// <summary>
    /// Feed live editor session state from <c>NetGame</c>'s existing per-frame update path.
    /// Automatically hides the shell and resets cursor mode whenever leaving EDIT (e.g. entering PLAYTEST),
    /// initializes the default workspace on session entry (O4-B), and expires transient status toasts.
    /// </summary>
    public void SyncState(
        bool isEditorSession,
        bool isEditing,
        float hudScale,
        bool holdToFree,
        bool modalOpen = false,
        string? defaultWorkspaceCvar = null)
    {
        EnsureBuilt();

        Cursor.HoldToFree = holdToFree;

        Vector2 vpSize = GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        float clampedScale = EditorHudStyle.FitScaleForViewport(hudScale, vpSize);
        bool highContrast = Menu.MenuState.Cvars is { } ac && ac.Has(EditorCvarRegistry.CvarHighContrast)
            && ac.GetFloat(EditorCvarRegistry.CvarHighContrast) != 0f;
        bool altAxis = Menu.MenuState.Cvars is { } ax && ax.Has(EditorCvarRegistry.CvarAltAxisColors)
            && ax.GetFloat(EditorCvarRegistry.CvarAltAxisColors) != 0f;
        bool hudVisible = Menu.MenuState.Cvars is not { } hv || !hv.Has(EditorCvarRegistry.CvarHudVisible)
            || hv.GetFloat(EditorCvarRegistry.CvarHudVisible) != 0f;

        if (Menu.MenuState.Cvars is { } kp && kp.Has(EditorCvarRegistry.CvarKeyPreset))
        {
            string rawPreset = kp.GetString(EditorCvarRegistry.CvarKeyPreset);
            if (!string.Equals(rawPreset, _lastSyncedPresetCvar, StringComparison.OrdinalIgnoreCase))
            {
                _lastSyncedPresetCvar = rawPreset;
                if (EditorKeyPresets.TryParse(rawPreset, out EditorKeyPreset parsedPreset)
                    && Vmap.EditorBinds.ActivePreset != parsedPreset)
                {
                    Vmap.EditorBinds.ApplyPreset(parsedPreset);
                }
            }
        }

        bool contrastChanged = highContrast != _highContrast || altAxis != _altAxisColors;
        if (contrastChanged)
        {
            _highContrast = highContrast;
            _altAxisColors = altAxis;
            EditorHudPalette.HighContrast = highContrast;
            EditorHudPalette.AltAxisColors = altAxis;
        }

        if (contrastChanged || MathF.Abs(clampedScale - _hudScale) >= 0.005f)
        {
            _hudScale = clampedScale;
            _root.Theme = EditorHudStyle.GetTheme(_hudScale);
            StyleCursorBanner();
            _toastStack.ApplyHudScale(_hudScale);
            _crosshairLabel.ApplyHudScale(_hudScale);
            _hintStrip.ApplyHudScale(_hudScale);
            _settingsDialog?.ApplyHudScale(_hudScale, forceRefresh: contrastChanged);
            _toolWheel?.ApplyHudScale(_hudScale);
            _contextMenu?.ApplyHudScale(_hudScale);
            _commandFinder?.ApplyHudScale(_hudScale);
            _findReplaceDialog?.ApplyHudScale(_hudScale);
            if (_radiantWorkspace is not null)
            {
                _radiantWorkspace.ApplyHudScale(_hudScale);
                if (contrastChanged)
                    _radiantWorkspace.RefreshChrome();
            }
            if (_blocksWorkspace is not null)
            {
                _blocksWorkspace.ApplyHudScale(_hudScale);
                if (contrastChanged)
                    _blocksWorkspace.RefreshChrome();
            }
            if (_decorateWorkspace is not null)
            {
                _decorateWorkspace.ApplyHudScale(_hudScale);
                if (contrastChanged)
                    _decorateWorkspace.RefreshChrome();
            }
            _browserDialog?.ApplyHudScale(_hudScale);
            for (int i = 0; i < _panels.Count; i++)
            {
                if (GodotObject.IsInstanceValid(_panels[i]))
                {
                    _panels[i].ApplyHudScale(_hudScale);
                    if (contrastChanged)
                        _panels[i].RefreshChrome();
                }
            }
        }

        if (hudVisible != _hudPanelsVisible)
        {
            _hudPanelsVisible = hudVisible;
            UpdateWorkspaceChromeVisibility();
        }

        bool wasEditorSession = IsEditorSession;
        bool wasActive = IsEditorSession && IsEditing;
        bool active = isEditorSession && isEditing;
        bool effectiveModal = modalOpen || IsAnyOverlayOpen;
        bool bannerSuppressedChanged = _suppressCursorPill != effectiveModal;

        IsEditorSession = isEditorSession;
        IsEditing = isEditing;
        _suppressCursorPill = effectiveModal;

        // First entry into an editor session: pick initial workspace from cl_editor_workspace_default (O4-B).
        if (!wasEditorSession && isEditorSession)
        {
            EditorWorkspace initial = EditorWorkspaceInfo.ResolveInitialWorkspace(
                defaultWorkspaceCvar,
                blocksAvailable: _loadedWorkspaces.Contains(EditorWorkspace.Blocks));
            _activeEditWorkspace = initial;
            _topBar.SetActiveWorkspace(initial);
            Vmap.EditorBinds.ActiveWorkspace = ActiveWorkspace;
        }

        if (!active)
        {
            if (IsSettingsOpen)
                CloseSettings();
            CloseAllOverlays();
            if (wasActive || Cursor.IsCursorSessionActive)
                Cursor.Reset();
            if (Visible)
                Visible = false;
            if (_toastStack.Visible)
                _toastStack.Visible = false;
            _gizmoOverlay.Clear();
            if (_mapCheckJob is not null || _mapCheckCapture is not null)
                _mapCheckDirty = true;
            _mapCheckLogOnComplete = false;
            _mapCheckBackoff = false;
            CancelMapCheckJob();
            _radiantWorkspace?.Sync(
                visible: false,
                controller: null,
                cvars: null,
                rmbFlying: false,
                hasCamera: false,
                cameraPosQuake: System.Numerics.Vector3.Zero,
                cameraForwardQuake: System.Numerics.Vector3.UnitX,
                cameraRightQuake: -System.Numerics.Vector3.UnitY,
                cameraUpQuake: System.Numerics.Vector3.UnitZ,
                cameraFovDeg: 90f);
            _blocksWorkspace?.Sync(
                visible: false,
                controller: null,
                cvars: null,
                camera: null,
                overlaySuppressed: true);
            _decorateWorkspace?.Sync(
                visible: false,
                controller: null,
                cvars: null,
                camera: null);
            _crosshairLabel.Clear();
            _hintStrip.Clear();
            _inspector?.Clear();
            _shapeBuilderCard?.Clear();
            _filterPanel?.Sync(null, shellActive: false, hudPanelsVisible: false);
            _atmospherePanel?.Sync(null, show: false);
            _tourCard.SyncVisibility(shellActive: false, suppressed: true, pointerVisible: false);
            _hasCrosshairCacheKey = false;
            _hasInspectorCache = false;
            _lastInspectorDoc = null;
            _wasSnapInvertedWhileDragging = false;
            Vmap.EditorBinds.ActiveWorkspace = ActiveWorkspace;
            UpdateCursorBanner();
            return;
        }

        if (!Visible)
            Visible = true;

        // Entering EDIT (or returning from PLAYTEST): restore active tab and workspace cursor rule.
        if (!wasActive)
        {
            _topBar.SetActiveWorkspace(_activeEditWorkspace);
            Vmap.EditorBinds.ActiveWorkspace = ActiveWorkspace;
            Cursor.WorkspaceForcesFreeCursor = EditorWorkspaceInfo.ForcesFreeCursor(_activeEditWorkspace);
            FreeCursorForDecorate(_activeEditWorkspace == EditorWorkspace.Decorate);
        }

        if (!wasActive || bannerSuppressedChanged)
        {
            UpdateWorkspaceChromeVisibility();
            RefreshPanelInteractivity();
            UpdateCursorBanner();
        }

        _toastStack.Tick(Time.GetTicksMsec(), Visible);
        float jobTop = IsDecorateActive ? EditorDecorateWorkspace.StepPanelTopOffsetPx + 6f : EditorTopBar.BaseHeight + 44f;
        _jobs.OffsetTop = EditorHudStyle.Px(jobTop, _hudScale)
            + (_toastStack.Visible ? _toastStack.Size.Y + 4 : 0);
        _tourCard.UpdateLayout(vpSize, IsBlocksActive);
        _tourCard.SyncVisibility(active, _suppressCursorPill, PointerVisible);

        if (_browserDialog is { IsOpen: true })
        {
            int thumbSize = 96;
            int thumbCache = 512;
            if (Menu.MenuState.Cvars is { } tc)
            {
                if (!string.IsNullOrWhiteSpace(tc.GetString("cl_editor_thumb_size")))
                    thumbSize = (int)tc.GetFloat("cl_editor_thumb_size");
                if (!string.IsNullOrWhiteSpace(tc.GetString("cl_editor_thumb_cache")))
                    thumbCache = (int)tc.GetFloat("cl_editor_thumb_cache");
            }
            _browserDialog.SyncThumbnails(thumbSize, thumbCache);
        }
    }

    /// <summary>Feed live bar data into <see cref="TopBar"/> and <see cref="StatusBar"/> (change-gated).</summary>
    public void SyncHudData(in EditorStatusSnapshot snapshot)
    {
        EnsureBuilt();
        _topBar.Sync(in snapshot);
        _statusBar.Sync(in snapshot);
    }

    /// <summary>Alias for <see cref="SyncHudData"/> used by <c>NetGame</c>'s per-frame editor sync loop.</summary>
    public void SyncBarData(in EditorStatusSnapshot snapshot) => SyncHudData(in snapshot);

    /// <summary>
    /// Incrementally feed active tool, mode, and contextual tool settings into the H3 Tool Rail and Option Bar.
    /// Zero work on steady frames when <paramref name="state"/> is unchanged.
    /// </summary>
    public void SyncToolState(in EditorToolHudSnapshot state)
    {
        EnsureBuilt();
        bool flyActive = !IsRadiantActive && !IsBlocksActive && !IsDecorateActive;
        if (flyActive)
        {
            ToolRail?.Sync(state.ActiveTool, state.ShowRailDescription);
            OptionBar?.Sync(in state);
        }
        else if (ToolRail is not null && ToolRail.DescriptionPanel.Visible)
        {
            ToolRail.DescriptionPanel.Visible = false;
        }
        if (_toolWheel is { IsOpen: true })
            _toolWheel.UpdateAlignGridSize(state.AlignStepSize);
    }

    /// <summary>Open the radial tool wheel (closing any competing overlay).</summary>
    public void OpenToolWheel(bool toggleMode)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_contextMenu is { IsOpen: true }) _contextMenu.Close();
        if (_commandFinder is { IsOpen: true }) _commandFinder.Close();
        if (_findReplaceDialog is { IsOpen: true }) _findReplaceDialog.Close();
        if (_browserDialog is { IsOpen: true }) _browserDialog.Close();

        (EditorTool tool, ToolMode mode, float gridSize) = ToolWheelStateProvider?.Invoke()
            ?? (ToolRail?.ActiveTool ?? EditorTool.Select, OptionBar?.ActiveMode ?? ToolMode.Object, 16f);
        EnsureToolWheel().Open(tool, mode, toggleMode, gridSize);
    }

    /// <summary>Open or toggle the cascading right-click context menu at <paramref name="anchor"/>.</summary>
    public void ToggleContextMenu(Vector2 anchor)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_contextMenu is { IsOpen: true })
        {
            _contextMenu.Close();
            return;
        }

        if (_toolWheel is { IsOpen: true }) _toolWheel.Cancel();
        if (_commandFinder is { IsOpen: true }) _commandFinder.Close();
        if (_findReplaceDialog is { IsOpen: true }) _findReplaceDialog.Close();
        if (_browserDialog is { IsOpen: true }) _browserDialog.Close();
        EnsureContextMenu().Open(anchor);
    }

    /// <summary>Open the modal Command Finder (<c>F1</c> / <c>editor_find</c>).</summary>
    public void OpenCommandFinder(string? initialQuery = null)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_toolWheel is { IsOpen: true }) _toolWheel.Cancel();
        if (_contextMenu is { IsOpen: true }) _contextMenu.Close();
        if (_findReplaceDialog is { IsOpen: true }) _findReplaceDialog.Close();
        if (_browserDialog is { IsOpen: true }) _browserDialog.Close();
        EnsureCommandFinder().Open(initialQuery);
    }

    /// <summary>Close the modal Command Finder if open.</summary>
    public void CloseCommandFinder()
    {
        if (_commandFinder is { IsOpen: true })
            _commandFinder.Close();
    }

    /// <summary>Toggle the modal Command Finder open or closed.</summary>
    public void ToggleCommandFinder(string? initialQuery = null)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_commandFinder is { IsOpen: true })
            _commandFinder.Close();
        else
            OpenCommandFinder(initialQuery);
    }

    /// <summary>Open the Find &amp; Replace dialog (<c>editor_find_replace</c>, backlog T8).</summary>
    public void OpenFindReplace(string? initialTab = null)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_toolWheel is { IsOpen: true }) _toolWheel.Cancel();
        if (_contextMenu is { IsOpen: true }) _contextMenu.Close();
        if (_commandFinder is { IsOpen: true }) _commandFinder.Close();
        if (_findReplaceDialog is { IsOpen: true }) _findReplaceDialog.Close();
        if (_browserDialog is { IsOpen: true }) _browserDialog.Close();
        EnsureFindReplaceDialog().Open(initialTab);
    }

    /// <summary>Close the Find &amp; Replace dialog.</summary>
    public void CloseFindReplace()
    {
        if (!_built || _findReplaceDialog is null)
            return;
        _findReplaceDialog.Close();
    }

    /// <summary>Toggle the Find &amp; Replace dialog open or closed.</summary>
    public void ToggleFindReplace(string? initialTab = null)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_findReplaceDialog is { IsOpen: true } && string.IsNullOrWhiteSpace(initialTab))
            _findReplaceDialog.Close();
        else
            OpenFindReplace(initialTab);
    }

    /// <summary>Open the docked live Map Problems panel (backlog T10).</summary>
    public void OpenProblemsPanel()
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        _problemsPanelWantedOpen = true;
        EnsureProblemsPanel().Open();
        if (!PointerVisible)
            SetCursorFree(true);
    }

    /// <summary>Close the docked live Map Problems panel (backlog T10).</summary>
    public void CloseProblemsPanel()
    {
        _problemsPanelWantedOpen = false;
        if (_built)
            _problemsPanel?.Close();
    }

    /// <summary>Toggle the docked live Map Problems panel (backlog T10).</summary>
    public void ToggleProblemsPanel()
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing)
            return;

        if (_problemsPanel is { IsOpen: true })
            CloseProblemsPanel();
        else
        {
            if (_mapCheckDirty || _lastCheckedDoc is null)
                ForceRefreshMapCheck(logSummary: false);
            OpenProblemsPanel();
        }
    }

    /// <summary>
    /// Refresh the T10 live map checker whenever the edited document or
    /// <see cref="Vmap.EditorController.GeometryVersion"/> changes. Large maps are debounced and checked on a
    /// background worker so brush edits never freeze the editor; steady frames do zero work.
    /// </summary>
    public void SyncMapChecker(Vmap.EditorController? controller, bool force = false, bool logSummary = false)
    {
        EnsureBuilt();
        if (!IsEditorSession || !IsEditing || controller is not { Document: { } doc })
        {
            CancelMapCheckJob();
            _mapCheckDirty = false;
            _mapCheckBackoff = false;
            _mapCheckLogOnComplete = false;
            if (_lastCheckedDoc is not null)
            {
                _lastCheckedDoc = null;
                _lastCheckedGeomVersion = -1;
                _lastCheckedBlockVersion = uint.MaxValue;
                _cachedProblems = Array.Empty<MapCheckIssue>();
                _cachedProblemCount = 0;
                _cachedErrorCount = 0;
                _problemsPanel?.SetIssues(_cachedProblems);
            }
            return;
        }

        int geomVer = controller.GeometryVersion;
        uint blockVer = doc.Blocks.BlockVersion;

        // Collect a finished background check before checking for new edits so a completed run still publishes.
        if (_mapCheckJob is { IsCompleted: true } finished)
        {
            bool sameVersion = ReferenceEquals(doc, _mapCheckJobDoc)
                && geomVer == _mapCheckJobGeomVersion
                && blockVer == _mapCheckJobBlockVersion;
            _mapCheckJob = null;
            _mapCheckJobDoc = null;
            try
            {
                if (finished.TryTake(out IReadOnlyList<MapCheckIssue> issues, documentUnchanged: sameVersion) && sameVersion)
                {
                    ApplyMapCheckResult(issues);
                    _mapCheckDirty = false;
                    if (_mapCheckLogOnComplete)
                    {
                        _mapCheckLogOnComplete = false;
                        LogMapCheckSummary();
                    }
                }
            }
            catch (Exception ex)
            {
                _mapCheckDirty = true;
                _mapCheckBackoff = true;
                _mapCheckDueMs = Godot.Time.GetTicksMsec() + 1000UL;
                Log.Warn($"editor map check worker failed; retrying in 1s: {ex.Message}");
            }
        }

        bool changed = !ReferenceEquals(doc, _lastCheckedDoc)
            || geomVer != _lastCheckedGeomVersion
            || blockVer != _lastCheckedBlockVersion;

        if (changed)
        {
            _lastCheckedDoc = doc;
            _lastCheckedGeomVersion = geomVer;
            _lastCheckedBlockVersion = blockVer;
            CancelMapCheckJob();
            _mapCheckDirty = true;
            _mapCheckBackoff = false;
            ulong debounceMs = doc.Brushes.Count >= 16384 && (_problemsPanel is null || !_problemsPanel.Visible)
                ? 2000UL
                : MapCheckDebounceMs;
            _mapCheckDueMs = Godot.Time.GetTicksMsec() + debounceMs;

            if (_findReplaceDialog is { IsOpen: true })
                _findReplaceDialog.RefreshLive();
        }

        if (force)
        {
            if (logSummary)
                _mapCheckLogOnComplete = true;
            _mapCheckBackoff = false;

            try
            {
                if (!VmapMapCheckJob.ShouldRunInBackground(doc))
                {
                    CancelMapCheckJob();
                    ApplyMapCheckResult(VmapMapChecker.Check(doc, controller.Defs));
                    _mapCheckDirty = false;
                    if (_mapCheckLogOnComplete)
                    {
                        _mapCheckLogOnComplete = false;
                        LogMapCheckSummary();
                    }
                    return;
                }

                // Already checking this exact revision in the background — let it finish and log if asked.
                if (_mapCheckJob is not null
                    && ReferenceEquals(doc, _mapCheckJobDoc)
                    && geomVer == _mapCheckJobGeomVersion
                    && blockVer == _mapCheckJobBlockVersion)
                    return;

                StartMapCheckJob(doc, controller.Defs, geomVer, blockVer);
            }
            catch (Exception ex)
            {
                CancelMapCheckJob();
                _mapCheckDirty = true;
                _mapCheckBackoff = true;
                _mapCheckDueMs = Godot.Time.GetTicksMsec() + 1000UL;
                Log.Warn($"editor map check refresh failed; retrying in 1s: {ex.Message}");
            }
            return;
        }

        if (!_mapCheckDirty || _mapCheckJob is not null)
            return;

        if (!VmapMapCheckJob.ShouldRunInBackground(doc))
        {
            if (_mapCheckBackoff && Godot.Time.GetTicksMsec() < _mapCheckDueMs)
                return;
            try
            {
                ApplyMapCheckResult(VmapMapChecker.Check(doc, controller.Defs));
                _mapCheckDirty = false;
                _mapCheckBackoff = false;
                if (_mapCheckLogOnComplete)
                {
                    _mapCheckLogOnComplete = false;
                    LogMapCheckSummary();
                }
            }
            catch (Exception ex)
            {
                CancelMapCheckJob();
                _mapCheckDirty = true;
                _mapCheckBackoff = true;
                _mapCheckDueMs = Godot.Time.GetTicksMsec() + 1000UL;
                Log.Warn($"editor map check failed; retrying in 1s: {ex.Message}");
            }
            return;
        }

        if (Godot.Time.GetTicksMsec() >= _mapCheckDueMs)
        {
            try
            {
                if (doc.Brushes.Count >= VmapMapCheckJob.IncrementalCaptureBrushThreshold)
                {
                    _mapCheckCapture ??= new VmapMapCheckJob.IncrementalCapture(doc);
                    if (_mapCheckCapture.Step(4096, maxMillis: 1.5))
                    {
                        VmapMapCheckJob.IncrementalCapture ready = _mapCheckCapture;
                        _mapCheckCapture = null;
                        _mapCheckBackoff = false;
                        StartMapCheckJobFromCapture(ready, doc, controller.Defs, geomVer, blockVer);
                    }
                }
                else
                {
                    _mapCheckBackoff = false;
                    StartMapCheckJob(doc, controller.Defs, geomVer, blockVer);
                }
            }
            catch (Exception ex)
            {
                CancelMapCheckJob();
                _mapCheckDirty = true;
                _mapCheckBackoff = true;
                _mapCheckDueMs = Godot.Time.GetTicksMsec() + 1000UL;
                Log.Warn($"editor map check failed; retrying in 1s: {ex.Message}");
            }
        }
    }

    private void StartMapCheckJob(VmapDocument doc, EntityDefs? defs, int geomVer, uint blockVer)
    {
        CancelMapCheckJob();
        _mapCheckJobDoc = doc;
        _mapCheckJobGeomVersion = geomVer;
        _mapCheckJobBlockVersion = blockVer;
        _mapCheckJob = new VmapMapCheckJob(doc, defs);
    }

    private void StartMapCheckJobFromCapture(
        VmapMapCheckJob.IncrementalCapture capture, VmapDocument doc, EntityDefs? defs, int geomVer, uint blockVer)
    {
        try
        {
            CancelMapCheckJob();
            _mapCheckJobDoc = doc;
            _mapCheckJobGeomVersion = geomVer;
            _mapCheckJobBlockVersion = blockVer;
            _mapCheckJob = new VmapMapCheckJob(capture, defs);
        }
        catch
        {
            capture.Cancel();
            throw;
        }
    }

    private void CancelMapCheckJob()
    {
        if (_mapCheckCapture is not null)
        {
            _mapCheckCapture.Cancel();
            _mapCheckCapture = null;
        }
        if (_mapCheckJob is not null)
        {
            _mapCheckJob.Cancel();
            _mapCheckJob = null;
        }
        _mapCheckJobDoc = null;
        _mapCheckJobGeomVersion = -1;
        _mapCheckJobBlockVersion = uint.MaxValue;
    }

    private void ApplyMapCheckResult(IReadOnlyList<MapCheckIssue> issues)
    {
        _cachedProblems = issues;
        VmapMapChecker.CountBySeverity(_cachedProblems, out _cachedErrorCount, out _, out _);
        _cachedProblemCount = _cachedProblems.Count;
        _problemsPanel?.SetIssues(_cachedProblems);
    }

    private void LogMapCheckSummary()
    {
        VmapMapChecker.CountBySeverity(_cachedProblems, out int errs, out int warns, out int infos);
        Log.Info($"editor map check: {_cachedProblemCount} problem(s) ({errs} error(s), {warns} warning(s), {infos} info)");
    }

    /// <summary>Force an immediate map check right now (used by Refresh button and <c>editor_check_map</c>).</summary>
    public void ForceRefreshMapCheck(bool logSummary = false)
    {
        Vmap.EditorController? controller = _controllerProvider?.Invoke();
        SyncMapChecker(controller, force: true, logSummary: logSummary);
    }

    /// <summary>
    /// Handle the Escape release edge from <c>NetGame.HandleHudOverlayEscape</c>: cancels active bind capture
    /// or closes whichever modal editor overlay is open without letting Escape reach the pause menu.
    /// </summary>
    public bool HandleEscape()
    {
        if (!_built)
            return false;

        if (_commandFinder is { IsOpen: true })
        {
            if (_commandFinder.IsCapturingBind)
                _commandFinder.CancelBindCapture();
            else
                _commandFinder.Close();
            return true;
        }

        if (_browserDialog is { IsOpen: true } && _browserDialog.HandleEscape())
            return true;

        if (_findReplaceDialog is { IsOpen: true })
        {
            _findReplaceDialog.Close();
            return true;
        }

        if (_contextMenu is { IsOpen: true })
        {
            _contextMenu.Close();
            return true;
        }

        if (_toolWheel is { IsOpen: true })
        {
            _toolWheel.Cancel();
            return true;
        }

        if (_blocksWorkspace is { IsPaletteOpen: true })
        {
            _blocksWorkspace.ClosePalette();
            return true;
        }

        if (_decorateWorkspace is { IsStyleEditorOpen: true })
        {
            _decorateWorkspace.CloseStyleEditor();
            return true;
        }

        if (_atmospherePanel is { IsOpen: true, Visible: true })
        {
            _atmospherePanel.SetOpen(false);
            return true;
        }

        if (IsDecorateActive && _decorateWorkspace is not null && _decorateWorkspace.HandleEscape())
            return true;

        if (IsBlocksActive && _controllerProvider?.Invoke() is { } blkEd && blkEd.CancelBlocksInteraction(this))
            return true;

        if (IsRadiantActive && _radiantWorkspace is not null
            && (_radiantWorkspace.Interaction.DragMode != RadiantDragMode.None
                || _radiantWorkspace.Interaction.ClipPoints.Count > 0))
        {
            if (_radiantWorkspace.Interaction.DragMode != RadiantDragMode.None)
                _radiantWorkspace.Interaction.CancelDrag();
            else
                _radiantWorkspace.Interaction.ClearClipPoints();
            _radiantWorkspace.Layout.QueueRedrawAll();
            return true;
        }

        return false;
    }

    /// <summary>Close all open modal editor overlays cleanly (e.g. when leaving EDIT or pausing).</summary>
    public void CloseAllOverlays()
    {
        if (!_built)
            return;

        if (_toolWheel is { IsOpen: true }) _toolWheel.Cancel();
        if (_contextMenu is { IsOpen: true }) _contextMenu.Close();
        if (_commandFinder is { IsOpen: true }) _commandFinder.Close();
        if (_findReplaceDialog is { IsOpen: true }) _findReplaceDialog.Close();
        if (_browserDialog is { IsOpen: true }) _browserDialog.Close();
        if (_blocksWorkspace is { IsPaletteOpen: true }) _blocksWorkspace.ClosePalette();
        if (_decorateWorkspace is { IsStyleEditorOpen: true }) _decorateWorkspace.CloseStyleEditor();
    }

    /// <summary>
    /// Incrementally synchronize the H4 collapsible Inspector panel from the live
    /// <see cref="Vmap.EditorController"/>. Change-gated on document identity, <c>GeometryVersion</c>,
    /// selection identity hash, and texture-lock flag so steady frames do zero winding recomputation.
    /// </summary>
    public void SyncInspector(Vmap.EditorController? controller)
    {
        EnsureBuilt();

        if (!IsEditorSession || !IsEditing || _suppressCursorPill
            || controller is not { Document: { } doc, Session: { } session })
        {
            _inspector?.Clear();
            _filterPanel?.Sync(controller?.Visibility, shellActive: false, hudPanelsVisible: _hudPanelsVisible);
            _atmospherePanel?.Sync(null, show: false);
            _hasInspectorCache = false;
            _lastInspectorDoc = null;
            return;
        }

        _filterPanel?.Sync(controller.Visibility, shellActive: true, hudPanelsVisible: _hudPanelsVisible);
        _atmospherePanel?.Sync(doc, show: _hudPanelsVisible);

        if (IsRadiantActive || IsBlocksActive || IsDecorateActive)
        {
            _inspector?.Clear();
            _hasInspectorCache = false;
            return;
        }

        IReadOnlyList<VmapSelection> selection = session.Selection;
        int selCount = selection.Count;
        int selHash = ComputeSelectionHash(selection);
        int geomVer = controller.GeometryVersion;
        bool texLock = controller.TextureLock;

        if (_hasInspectorCache
            && ReferenceEquals(doc, _lastInspectorDoc)
            && geomVer == _lastInspectorGeomVersion
            && selCount == _lastInspectorSelCount
            && selHash == _lastInspectorSelHash
            && texLock == _lastInspectorTexLock)
        {
            return;
        }

        _hasInspectorCache = true;
        _lastInspectorDoc = doc;
        _lastInspectorGeomVersion = geomVer;
        _lastInspectorSelCount = selCount;
        _lastInspectorSelHash = selHash;
        _lastInspectorTexLock = texLock;

        if (selCount == 0 && _inspector is null)
            return;

        EditorInspectorSnapshot snapshot = EditorInspectorModel.BuildSnapshot(doc, selection, controller.Defs);
        EnsureInspector().Sync(in snapshot, doc, selection, controller.Defs, texLock);
    }

    /// <summary>
    /// Directly synchronize the H4 collapsible Inspector panel from an explicit document and selection list.
    /// </summary>
    public void SyncInspector(
        VmapDocument? doc,
        IReadOnlyList<VmapSelection>? selection,
        EntityDefs? defs = null,
        bool textureLock = true)
    {
        EnsureBuilt();
        _hasInspectorCache = false;
        _lastInspectorDoc = doc;

        if (!IsEditorSession || !IsEditing || _suppressCursorPill || doc is null || selection is null)
        {
            _inspector?.Clear();
            return;
        }

        if (selection.Count == 0 && _inspector is null)
            return;

        EditorInspectorSnapshot snapshot = EditorInspectorModel.BuildSnapshot(doc, selection, defs);
        EnsureInspector().Sync(in snapshot, doc, selection, defs, textureLock);
    }

    /// <summary>
    /// Synchronize the T11/T12 Shape Builder card from <see cref="Vmap.EditorController.ShapeBuilder"/>.
    /// Change-gated on <see cref="ShapeBuilderSession.Version"/> with zero per-frame <c>_Process</c> nodes.
    /// </summary>
    public void SyncShapeBuilder(Vmap.EditorController? controller)
    {
        EnsureBuilt();

        if (!IsEditorSession || !IsEditing || _suppressCursorPill || !_hudPanelsVisible || IsAnyOverlayOpen
            || IsBlocksActive || IsDecorateActive || controller is null)
        {
            _shapeBuilderCard?.Clear();
            return;
        }

        if (!controller.ShapeBuilder.IsActive && _shapeBuilderCard is null)
            return;

        EnsureShapeBuilderCard().Sync(controller.ShapeBuilder, _inspector is { Visible: true });
    }
    /// <summary>Route the cursor-mode key (<c>Tab</c>) into <see cref="Cursor"/> while editing.</summary>
    public bool HandleTabKey(bool pressed)
    {
        if (!IsEditorSession || !IsEditing)
            return false;
        return Cursor.OnTabKey(pressed);
    }

    /// <summary>Route RMB press/release into <see cref="Cursor"/> for temporary viewport look.</summary>
    public bool HandleRightMouse(bool pressed, bool pointerOverUi)
    {
        if (!IsEditorSession || !IsEditing)
            return false;
        return Cursor.OnRightMouse(pressed, pointerOverUi);
    }

    /// <summary>Explicitly free or recapture the cursor while editing (used by <c>editor_cursor</c>).</summary>
    public bool SetCursorFree(bool free)
    {
        if (!IsEditorSession || !IsEditing)
            return false;
        return Cursor.SetCursorFree(free);
    }

    /// <summary>End temporary RMB look if focus was lost or RMB is no longer held.</summary>
    public bool EndTemporaryLook() => Cursor.EndTemporaryLook();

    /// <summary>
    /// Synchronize the H5 crosshair readout card and bottom-center contextual hint strip from the live
    /// <see cref="Vmap.EditorController"/> and cvar store. Performs value-type change detection first so
    /// steady frames allocate zero strings and trigger zero Godot redraws.
    /// </summary>
    public void SyncCrosshairAndHints(
        Vmap.EditorController? controller,
        CvarService? cvars = null,
        string? explicitRefusal = null)
    {
        EnsureBuilt();

        if (!IsEditorSession || !IsEditing || controller is null || _suppressCursorPill || !_hudPanelsVisible || IsAnyOverlayOpen || IsRadiantActive || IsBlocksActive || IsDecorateActive)
        {
            _crosshairLabel.Clear();
            _hintStrip.Clear();
            _inspector?.Clear();
            _hasCrosshairCacheKey = false;
            _hasInspectorCache = false;
            _lastInspectorDoc = null;
            _wasSnapInvertedWhileDragging = false;
            UpdateCursorBanner();
            return;
        }

        if (cvars is not null)
        {
            Hints.DisplayMode = EditorHintTracker.ParseDisplayMode(cvars.GetString(CvarHintsMode));

            string persisted = cvars.GetString(CvarHintsLearned);
            if (!string.Equals(persisted, _lastSyncedLearnedCvar, StringComparison.Ordinal))
            {
                _lastSyncedLearnedCvar = persisted;
                Hints.Deserialize(persisted);
            }
        }

        // Edge-detect Ctrl snap inversion during an active drag to teach/fade the snap_invert hint.
        bool snapInvertActive = controller.IsDragging && controller.SnapInverted;
        if (snapInvertActive && !_wasSnapInvertedWhileDragging)
            RecordHintUse("snap_invert", cvars);
        _wasSnapInvertedWhileDragging = snapInvertActive;

        CrosshairCacheKey key = BuildCrosshairCacheKey(controller, PointerVisible, explicitRefusal);
        if (!_hasCrosshairCacheKey || !key.Equals(_lastCrosshairCacheKey))
        {
            _lastCrosshairCacheKey = key;
            _hasCrosshairCacheKey = true;

            EditorCrosshairInput input = BuildCrosshairInput(controller, PointerVisible, explicitRefusal);
            EditorCrosshairData formatted = EditorCrosshairFormatter.Format(in input);
            _crosshairLabel.Apply(in formatted);
        }

        int selectionCount = controller.Session?.Selection.Count ?? 0;
        EditorHintState hintState = EditorHintTracker.ResolveState(
            controller.Tool,
            controller.Mode,
            controller.IsDragging,
            PointerVisible,
            controller.HoverHandle.HasValue,
            controller.IsPainting,
            selectionCount);

        _hintStrip.Sync(Hints, hintState, suppressed: _suppressCursorPill);
        UpdateCursorBanner();
    }

    /// <summary>
    /// Synchronize the H9/H10 click-through gizmo overlay (size labels, live drag delta/snap/typed pills,
    /// bottom-left 3D orientation tripod) and first-run tour cvar state (<c>cl_editor_tour_done</c>).
    /// </summary>
    public void SyncGizmoOverlay(Vmap.EditorController? controller, CvarService? cvars = null)
    {
        EnsureBuilt();

        bool active = IsEditorSession && IsEditing && !IsRadiantActive;
        if (!active)
        {
            _gizmoOverlay.Clear();
            _tourCard.SyncVisibility(shellActive: IsEditorSession && IsEditing && !IsRadiantActive, suppressed: true, pointerVisible: false);
            return;
        }

        EditorSizeLabelMode sizeMode = EditorSizeLabelMode.Always;
        EditorUnitMode unitMode = EditorUnitMode.GameUnits;
        bool colorblindAxes = false;

        if (cvars is not null)
        {
            sizeMode = EditorDragReadoutModel.ParseSizeLabelMode(cvars.GetString(CvarSizeLabels));
            unitMode = EditorDragReadoutModel.ParseUnitMode(cvars.GetString(CvarUnits));
            string rawCb = cvars.GetString(CvarColorblindAxes);
            colorblindAxes = !string.IsNullOrWhiteSpace(rawCb) && cvars.GetFloat(CvarColorblindAxes) != 0f;

            string tourDone = cvars.GetString(CvarTourDone);
            if (!string.Equals(tourDone, _lastSyncedTourDoneCvar, StringComparison.Ordinal))
            {
                _lastSyncedTourDoneCvar = tourDone;
                bool done = !string.IsNullOrWhiteSpace(tourDone) && cvars.GetFloat(CvarTourDone) != 0f;
                if (done)
                    Tour.Dismiss();
                else
                    _tourCard.RestartTour();
            }
        }

        _gizmoOverlay.Sync(
            controller,
            ActiveWorkspace,
            sizeMode,
            unitMode,
            colorblindAxes,
            _suppressCursorPill,
            _hudScale);
        _tourCard.SyncVisibility(active, _suppressCursorPill, PointerVisible);
    }

    /// <summary>
    /// Incrementally synchronize the Phase 2 Radiant multi-pane workspace (R1–R3) from the live
    /// <see cref="Vmap.EditorController"/>, cvar store, and 3D camera. Zero <c>_Process</c> overhead.
    /// </summary>
    public void SyncRadiantWorkspace(Vmap.EditorController? controller, CvarService? cvars, Camera3D? camera)
    {
        EnsureBuilt();

        bool show = IsRadiantActive && _hudPanelsVisible;
        if (!show && _radiantWorkspace is null)
            return;

        bool hasCam = camera is not null && GodotObject.IsInstanceValid(camera);
        System.Numerics.Vector3 camPos = System.Numerics.Vector3.Zero;
        System.Numerics.Vector3 camFwd = System.Numerics.Vector3.UnitX;
        System.Numerics.Vector3 camRight = -System.Numerics.Vector3.UnitY;
        System.Numerics.Vector3 camUp = System.Numerics.Vector3.UnitZ;
        float camFov = 90f;

        if (hasCam)
        {
            Transform3D xf = camera!.GlobalTransform;
            camPos = Coords.ToQuake(xf.Origin);
            camFwd = Coords.ToQuake(-xf.Basis.Z);
            camRight = Coords.ToQuake(xf.Basis.X);
            camUp = Coords.ToQuake(xf.Basis.Y);
            camFov = camera.Fov;
        }

        EnsureRadiantWorkspace().Sync(
            visible: show,
            controller: controller,
            cvars: cvars,
            rmbFlying: Cursor.TemporaryLookHeld,
            hasCamera: hasCam,
            cameraPosQuake: camPos,
            cameraForwardQuake: camFwd,
            cameraRightQuake: camRight,
            cameraUpQuake: camUp,
            cameraFovDeg: camFov);
    }

    /// <summary>
    /// Incrementally synchronize the Phase 3 Blocks workspace (K4–K8) from the live
    /// <see cref="Vmap.EditorController"/>, cvar store, and 3D camera. Zero <c>_Process</c> overhead.
    /// </summary>
    public void SyncBlocksWorkspace(Vmap.EditorController? controller, CvarService? cvars, Camera3D? camera)
    {
        EnsureBuilt();

        bool show = IsBlocksActive && _hudPanelsVisible;
        if (!show && _blocksWorkspace is null)
            return;
        EditorBlocksWorkspace blocksWs = EnsureBlocksWorkspace();
        bool suppressed = _suppressCursorPill && !blocksWs.IsPaletteOpen;
        blocksWs.Sync(
            visible: show,
            controller: controller,
            cvars: cvars,
            camera: camera,
            overlaySuppressed: suppressed);
    }

    /// <summary>
    /// Incrementally synchronize the Phase 4 Decorate workspace (Steps 1–4 + D21 Style Editor) from the live
    /// <see cref="Vmap.EditorController"/>, cvar store, and 3D camera. Zero <c>_Process</c> overhead.
    /// </summary>
    public void SyncDecorateWorkspace(Vmap.EditorController? controller, CvarService? cvars, Camera3D? camera)
    {
        EnsureBuilt();

        bool show = IsDecorateActive && _hudPanelsVisible;
        if (!show && _decorateWorkspace is null)
            return;
        EnsureDecorateWorkspace().Sync(
            visible: show,
            controller: controller,
            cvars: cvars,
            camera: camera);
    }

    /// <summary>Route Radiant-specific keys (2D clip commit Enter/Ctrl+Enter/Shift+Enter, Escape cancel) while Radiant is active.</summary>
    public bool HandleRadiantKey(InputEventKey key, Vmap.EditorController? controller)
        => _built && IsRadiantActive && _radiantWorkspace is not null && _radiantWorkspace.HandleKey(key, controller);

    /// <summary>Record one use of <paramref name="hintId"/> and persist learned counts when needed.</summary>
    public void RecordHintUse(string hintId, CvarService? cvars = null)
    {
        Hints.RecordUse(hintId);
        if (!Hints.PersistenceDirty)
            return;

        CvarService? target = cvars ?? Menu.MenuState.Cvars;
        if (target is not null)
        {
            string serialized = Hints.Serialize();
            _lastSyncedLearnedCvar = serialized;
            target.Set(CvarHintsLearned, serialized);
        }
        Hints.ClearPersistenceDirty();
    }

    /// <summary>Reset all learned hint progress and clear <see cref="CvarHintsLearned"/>.</summary>
    public void ResetLearnedHints(CvarService? cvars = null)
    {
        Hints.ResetLearned();
        CvarService? target = cvars ?? Menu.MenuState.Cvars;
        if (target is not null)
        {
            _lastSyncedLearnedCvar = string.Empty;
            target.Set(CvarHintsLearned, string.Empty);
        }
        Hints.ClearPersistenceDirty();
    }

    private void OnCursorStateChanged()
    {
        RefreshPanelInteractivity();
        if (!PointerVisible)
            ReleaseShellFocus();
        UpdateCursorBanner();
        CursorStateChanged?.Invoke();
    }

    private void RefreshPanelInteractivity()
    {
        bool clickable = PointerVisible;
        if (_built)
        {
            _radiantWorkspace?.SetInteractive(clickable);
            _blocksWorkspace?.SetInteractive(clickable);
            _decorateWorkspace?.SetInteractive(clickable);
        }
        for (int i = _panels.Count - 1; i >= 0; i--)
        {
            EditorHudPanel panel = _panels[i];
            if (!GodotObject.IsInstanceValid(panel))
            {
                _panels.RemoveAt(i);
                continue;
            }
            panel.SetInteractive(clickable);
        }
    }

    private void ReleaseShellFocus()
    {
        if (!_built || !IsInsideTree())
            return;

        Viewport? vp = GetViewport();
        if (vp?.GuiGetFocusOwner() is Control focused && _root.IsAncestorOf(focused))
            vp.GuiReleaseFocus();
    }

    private void UpdateCursorBanner()
    {
        if (!_built)
            return;

        bool raiseForHints = _hintStrip is not null && _hintStrip.Visible || IsDecorateActive && DecorateWorkspace.ShowsHints;
        if (raiseForHints != _cursorBannerRaisedForHints)
        {
            _cursorBannerRaisedForHints = raiseForHints;
            ApplyCursorBannerOffset();
        }

        _cursorBannerAnchor.Visible = PointerVisible && !_suppressCursorPill && !IsAnyOverlayOpen && !IsRadiantActive;
    }

    private void UpdateWorkspaceChromeVisibility()
    {
        if (!_built)
            return;

        bool radiant = IsRadiantActive;
        bool blocks = IsBlocksActive;
        bool decorate = IsDecorateActive;
        bool hideFlyChrome = radiant || blocks || decorate;
        for (int i = 0; i < _panels.Count; i++)
        {
            EditorHudPanel panel = _panels[i];
            if (!GodotObject.IsInstanceValid(panel))
                continue;

            if (_problemsPanel is not null && ReferenceEquals(panel, _problemsPanel))
            {
                panel.Visible = _hudPanelsVisible && _problemsPanelWantedOpen;
            }
            else if (_filterPanel is not null && ReferenceEquals(panel, _filterPanel))
            {
                panel.Visible = _hudPanelsVisible && _filterPanel.IsOpen;
            }
            else if (_atmospherePanel is not null && ReferenceEquals(panel, _atmospherePanel))
            {
                panel.Visible = _hudPanelsVisible && _atmospherePanel.IsOpen;
            }
            else if (_shapeBuilderCard is not null && ReferenceEquals(panel, _shapeBuilderCard))
            {
                panel.Visible = _hudPanelsVisible && !hideFlyChrome && _shapeBuilderCard.IsCardActive;
            }
            else if (ReferenceEquals(panel, _topBar))
            {
                panel.Visible = _hudPanelsVisible;
            }
            else if (ReferenceEquals(panel, _statusBar))
            {
                // Radiant owns its own single full-width bottom status bar (Mockup 04); hide the shared bar there.
                panel.Visible = _hudPanelsVisible && !radiant;
            }
            else if (ReferenceEquals(panel, ToolRail)
                     || (ToolRail is not null && ReferenceEquals(panel, ToolRail.DescriptionPanel))
                     || ReferenceEquals(panel, OptionBar)
                     || (_inspector is not null && ReferenceEquals(panel, _inspector))
                     || ReferenceEquals(panel, _tourCard))
            {
                panel.Visible = _hudPanelsVisible && !hideFlyChrome;
            }
            else
            {
                panel.Visible = _hudPanelsVisible;
            }
        }

        if (radiant)
            EnsureRadiantWorkspace();
        if (blocks)
            EnsureBlocksWorkspace();
        if (decorate)
            EnsureDecorateWorkspace();

        if (_radiantWorkspace is not null && GodotObject.IsInstanceValid(_radiantWorkspace))
        {
            bool showRadiant = _hudPanelsVisible && radiant;
            _radiantWorkspace.Visible = showRadiant;
            if (!showRadiant)
                _radiantWorkspace.CancelPendingWork();
        }
        if (_blocksWorkspace is not null && GodotObject.IsInstanceValid(_blocksWorkspace))
            _blocksWorkspace.Visible = _hudPanelsVisible && blocks;
        if (_decorateWorkspace is not null && GodotObject.IsInstanceValid(_decorateWorkspace))
            _decorateWorkspace.Visible = _hudPanelsVisible && decorate;

        if (hideFlyChrome)
        {
            if (radiant || decorate || blocks)
                _gizmoOverlay.Clear();
            _crosshairLabel.Clear();
            _hintStrip.Clear();
        }

        if (!blocks && _blocksWorkspace is not null && _blocksWorkspace.IsPaletteOpen)
            _blocksWorkspace.ClosePalette();
        if (_decorateWorkspace is not null)
        {
            if (!decorate)
                _decorateWorkspace.Sync(visible: false, controller: null, cvars: null, camera: null);
            else
                _decorateWorkspace.Sync(visible: _hudPanelsVisible, controller: _controllerProvider?.Invoke(), cvars: Menu.MenuState.Cvars, camera: null);
        }

        UpdateCursorBanner();
    }

    private void EnsureBuilt()
    {
        if (_built)
            return;
        _built = true;

        _root = new Control
        {
            Name = "EditorHudRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Theme = EditorHudStyle.GetTheme(_hudScale),
        };
        _root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);
        EditorIconAtlas.EnsureAttached(_root);

        _gizmoOverlay = new EditorGizmoOverlay();
        _root.AddChild(_gizmoOverlay);

        // Workspaces (_radiantWorkspace, _blocksWorkspace, _decorateWorkspace) and heavy modal dialogs
        // (_settingsDialog, _findReplaceDialog, _browserDialog) are constructed lazily on first access so
        // frame 1 of an editor session avoids instantiating ~2,000 hidden Controls.

        BuildDockedBars();

        _crosshairLabel = new EditorCrosshairLabel();
        _crosshairLabel.ApplyHudScale(_hudScale);
        _root.AddChild(_crosshairLabel);

        _hintStrip = new EditorHintStrip();
        _hintStrip.ApplyHudScale(_hudScale);
        _root.AddChild(_hintStrip);
        BuildCursorBanner();
        BuildToolPanels();
        _tourCard = new EditorTourCard(Tour, OnTourCardDismissed);
        AddPanel(_tourCard);

        _toastStack = new EditorToastStack();
        _toastStack.ApplyHudScale(_hudScale);
        _root.AddChild(_toastStack);
        _jobs = new VBoxContainer
        {
            Name = "GenerationProgress", Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorRight = 1f, GrowVertical = Control.GrowDirection.End, ZIndex = 20,
        };
        _root.AddChild(_jobs);
    }

    private EditorRadiantWorkspace EnsureRadiantWorkspace()
    {
        if (_radiantWorkspace is not null)
            return _radiantWorkspace;
        _radiantWorkspace = new EditorRadiantWorkspace
        {
            ControllerProvider = _controllerProvider,
            CommitOpSink = DispatchInspectorOp,
            CommandSink = DispatchCommand,
            FlyToCallback = _flyToCallback,
            Thumbnails = _browserDialog?.Thumbnails ?? ThumbnailsProvider?.Invoke(),
        };
        _radiantWorkspace.ApplyHudScale(_hudScale);
        _radiantWorkspace.SetInteractive(PointerVisible);
        _root.AddChild(_radiantWorkspace);
        _root.MoveChild(_radiantWorkspace, 1);
        return _radiantWorkspace;
    }

    private EditorBlocksWorkspace EnsureBlocksWorkspace()
    {
        if (_blocksWorkspace is not null)
            return _blocksWorkspace;
        _blocksWorkspace = new EditorBlocksWorkspace
        {
            CommandSink = DispatchCommand,
        };
        _blocksWorkspace.ApplyHudScale(_hudScale);
        _blocksWorkspace.SetInteractive(PointerVisible);
        _blocksWorkspace.PaletteOpenChanged += _ => OnOverlayStateChanged();
        _root.AddChild(_blocksWorkspace);
        _root.MoveChild(_blocksWorkspace, 1);
        return _blocksWorkspace;
    }

    private EditorDecorateWorkspace EnsureDecorateWorkspace()
    {
        if (_decorateWorkspace is not null)
            return _decorateWorkspace;
        _decorateWorkspace = new EditorDecorateWorkspace
        {
            CommandSink = DispatchCommand,
            ApplyOpSink = DispatchInspectorOp,
            FlyToCallback = _flyToCallback,
            ToastCallback = (msg, tone) => ShowStatusToast(msg, tone),
        };
        _decorateWorkspace.ApplyHudScale(_hudScale);
        _decorateWorkspace.SetInteractive(PointerVisible);
        _decorateWorkspace.StyleEditorOpenChanged += _ => OnOverlayStateChanged();
        _root.AddChild(_decorateWorkspace);
        _root.MoveChild(_decorateWorkspace, 1);
        OnDecorateWorkspaceCreated?.Invoke(_decorateWorkspace);
        return _decorateWorkspace;
    }

    private EditorSettingsDialog EnsureSettingsDialog()
    {
        if (_settingsDialog is not null)
            return _settingsDialog;
        _settingsDialog = new EditorSettingsDialog
        {
            CommandSink = _commandSink,
        };
        _settingsDialog.ApplyHudScale(_hudScale);
        _settingsDialog.OpenChanged += open => SettingsStateChanged?.Invoke(open);
        _root.AddChild(_settingsDialog);
        return _settingsDialog;
    }

    private EditorFindReplaceDialog EnsureFindReplaceDialog()
    {
        if (_findReplaceDialog is not null)
            return _findReplaceDialog;
        _findReplaceDialog = new EditorFindReplaceDialog
        {
            ControllerProvider = _controllerProvider,
            ApplyOpSink = DispatchInspectorOp,
            FlyToCallback = _flyToCallback,
            ToastCallback = (msg, tone) => ShowStatusToast(msg, tone),
        };
        _findReplaceDialog.ApplyHudScale(_hudScale);
        _findReplaceDialog.StateChanged += OnOverlayStateChanged;
        _root.AddChild(_findReplaceDialog);
        return _findReplaceDialog;
    }

    private EditorBrowserDialog EnsureBrowserDialog()
    {
        if (_browserDialog is not null)
            return _browserDialog;
        _browserDialog = new EditorBrowserDialog
        {
            CommandSink = DispatchCommand,
            IsEditorSession = IsEditorSession,
            Thumbnails = _radiantWorkspace?.Thumbnails ?? ThumbnailsProvider?.Invoke(),
        };
        _browserDialog.ApplyHudScale(_hudScale);
        _browserDialog.StateChanged += OnOverlayStateChanged;
        _root.AddChild(_browserDialog);
        if (_radiantWorkspace is not null && _radiantWorkspace.Thumbnails is null)
            _radiantWorkspace.Thumbnails = _browserDialog.Thumbnails;
        return _browserDialog;
    }

    private void OnTourCardDismissed()
    {
        _lastSyncedTourDoneCvar = "1";
        Menu.MenuState.Cvars?.Set(CvarTourDone, "1");
    }

    private void AddDockedPanel(EditorHudPanel panel)
    {
        AddPanel(panel);
        // Keep lazily-constructed docked tool panels in their original Z-order layer strictly beneath
        // _toastStack and any modal dialogs/overlays.
        if (_toastStack is not null && GodotObject.IsInstanceValid(_toastStack) && panel.GetParent() == _root)
            _root.MoveChild(panel, _toastStack.GetIndex());
    }

    private EditorToolWheel EnsureToolWheel()
    {
        if (_toolWheel is not null)
            return _toolWheel;
        _toolWheel = new EditorToolWheel
        {
            CommandSink = DispatchCommand,
        };
        _toolWheel.ApplyHudScale(_hudScale);
        _toolWheel.StateChanged += OnOverlayStateChanged;
        _root.AddChild(_toolWheel);
        return _toolWheel;
    }

    private EditorContextMenu EnsureContextMenu()
    {
        if (_contextMenu is not null)
            return _contextMenu;
        _contextMenu = new EditorContextMenu
        {
            CommandSink = DispatchCommand,
        };
        _contextMenu.ApplyHudScale(_hudScale);
        _contextMenu.StateChanged += OnOverlayStateChanged;
        _root.AddChild(_contextMenu);
        return _contextMenu;
    }

    private EditorCommandFinder EnsureCommandFinder()
    {
        if (_commandFinder is not null)
            return _commandFinder;
        _commandFinder = new EditorCommandFinder
        {
            CommandSink = DispatchCommand,
        };
        _commandFinder.ApplyHudScale(_hudScale);
        _commandFinder.StateChanged += OnOverlayStateChanged;
        _commandFinder.BindAssigned += OnCommandFinderBindAssigned;
        _root.AddChild(_commandFinder);
        return _commandFinder;
    }

    private EditorInspectorPanel EnsureInspector()
    {
        if (_inspector is not null)
            return _inspector;
        _inspector = new EditorInspectorPanel(DispatchCommand, DispatchInspectorOp, DispatchFocusSelection)
        {
            Name = "EditorInspectorPanel",
        };
        AddDockedPanel(_inspector);
        return _inspector;
    }

    private EditorProblemsPanel EnsureProblemsPanel()
    {
        if (_problemsPanel is not null)
            return _problemsPanel;
        _problemsPanel = new EditorProblemsPanel();
        _problemsPanel.RefreshRequested += () => ForceRefreshMapCheck(logSummary: true);
        _problemsPanel.IssueSelected += OnProblemIssueSelected;
        _problemsPanel.OpenChanged += open => _problemsPanelWantedOpen = open;
        AddDockedPanel(_problemsPanel);
        _problemsPanel.SetIssues(_cachedProblems);
        return _problemsPanel;
    }

    private EditorShapeBuilderCard EnsureShapeBuilderCard()
    {
        if (_shapeBuilderCard is not null)
            return _shapeBuilderCard;
        _shapeBuilderCard = new EditorShapeBuilderCard(_shapeBuilderCommitCallback, _shapeBuilderCancelCallback)
        {
            Name = "EditorShapeBuilderCard",
        };
        AddDockedPanel(_shapeBuilderCard);
        return _shapeBuilderCard;
    }

    private EditorFilterPanel EnsureFilterPanel()
    {
        if (_filterPanel is not null)
            return _filterPanel;
        _filterPanel = new EditorFilterPanel(DispatchCommand)
        {
            Name = "EditorFilterPanel",
        };
        AddDockedPanel(_filterPanel);
        _filterPanel.Visible = false;
        return _filterPanel;
    }

    private Atmosphere.EditorAtmospherePanel EnsureAtmospherePanel()
    {
        if (_atmospherePanel is not null)
            return _atmospherePanel;
        _atmospherePanel = new Atmosphere.EditorAtmospherePanel(path => ReadGameFile?.Invoke(path)) { Name = "EditorAtmospherePanel" };
        _atmospherePanel.OpenChanged += open =>
        {
            _topBar.SetAtmosphereOpen(open);
            _decorateWorkspace?.SetAtmosphereOpen(open);
            if (open && !PointerVisible)
                SetCursorFree(true);
        };
        AddDockedPanel(_atmospherePanel);
        _atmospherePanel.Visible = false;
        if (IsEditorSession && IsEditing && _controllerProvider?.Invoke()?.Document is { } doc)
            _atmospherePanel.Sync(doc, show: _hudPanelsVisible);
        return _atmospherePanel;
    }

    private void OnOverlayStateChanged()
    {
        if (IsAnyOverlayOpen)
        {
            _crosshairLabel.Clear();
            _hintStrip.Clear();
            _hasCrosshairCacheKey = false;
        }
        UpdateCursorBanner();
        OverlayStateChanged?.Invoke();
    }

    private void OnCommandFinderBindAssigned(string keyName, EditorCommandEntry entry, bool bound)
    {
        if (bound)
        {
            string pretty = EditorGlyphParser.FormatKeyLabel(keyName);
            ShowStatusToast($"Bound [{pretty}] to {entry.Title}", EditorTone.Good, durationSeconds: 2.5);
        }
        else if (!string.IsNullOrEmpty(keyName))
        {
            string pretty = EditorGlyphParser.FormatKeyLabel(keyName);
            ShowStatusToast($"Unbound [{pretty}] from {entry.Title}", EditorTone.Info, durationSeconds: 2.5);
        }
    }

    private void BuildDockedBars()
    {
        _topBar = new EditorTopBar
        {
            CommandSink = _commandSink,
            UnhandledHookFallback = msg => ShowStatusToast(msg, EditorTone.Info),
        };
        _topBar.WorkspaceRequested += OnTopBarWorkspaceRequested;
        _topBar.SettingsRequested += ToggleSettings;
        _topBar.CommandFinderRequested += () => ToggleCommandFinder();
        _topBar.ProblemsClicked += ToggleProblemsPanel;
        AddPanel(_topBar);

        _statusBar = new EditorStatusBar
        {
            CommandSink = _commandSink,
        };
        AddPanel(_statusBar);
    }

    private void OnTopBarWorkspaceRequested(EditorWorkspace workspace)
    {
        if (_commandSink is not null)
            _commandSink(EditorWorkspaceInfo.Command(workspace));
        else
            SetWorkspace(workspace);
    }

    private void BuildToolPanels()
    {
        OptionBar = new EditorOptionBar(DispatchCommand) { Name = "EditorOptionBar" };
        AddPanel(OptionBar);

        ToolRail = new EditorToolRail(DispatchCommand) { Name = "EditorToolRail" };
        AddPanel(ToolRail);
        AddPanel(ToolRail.DescriptionPanel);
        // Inspector, ProblemsPanel, ShapeBuilderCard, FilterPanel, AtmospherePanel, ToolWheel,
        // ContextMenu, and CommandFinder are constructed lazily on first use (Ensure*()) so editor boot
        // avoids creating thousands of hidden Controls and ticking hidden LineEdits.
    }

    private void OnProblemIssueSelected(MapCheckIssue issue)
    {
        Vmap.EditorController? controller = _controllerProvider?.Invoke();
        if (controller is not null)
        {
            if (issue.RelatedEntityId is { } eid)
                controller.SetSelection(new[] { VmapSelection.OfEntity(eid) }, $"Problem: {issue.Title}");
            else if (issue.RelatedBrushId is { } bid && issue.RelatedFaceIndex is { } fi)
                controller.SetSelection(new[] { VmapSelection.OfFace(bid, fi) }, $"Problem: {issue.Title}");
            else if (issue.RelatedBrushId is { } bidOnly)
                controller.SetSelection(new[] { VmapSelection.OfBrush(bidOnly) }, $"Problem: {issue.Title}");
            else if (issue.RelatedPatchId is { } pid)
                controller.SetSelection(new[] { VmapSelection.OfPatch(pid) }, $"Problem: {issue.Title}");
        }

        _flyToCallback?.Invoke(issue.FocusTargetPos, issue.WorldPos);
        EditorTone tone = issue.Severity switch
        {
            MapCheckSeverity.Error => EditorTone.Bad,
            MapCheckSeverity.Warning => EditorTone.Warn,
            _ => EditorTone.Info,
        };
        ShowStatusToast(issue.Title, tone, durationSeconds: 3.0);
    }

    private void DispatchCommand(string command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            CommandSink?.Invoke(command);
    }

    private bool DispatchInspectorOp(IVmapOp op)
    {
        bool applied = _applyInspectorOp?.Invoke(op) == true;
        if (applied)
            _hasInspectorCache = false;
        return applied;
    }

    private void DispatchFocusSelection()
    {
        if (IsRadiantActive && _radiantWorkspace is not null)
            _radiantWorkspace.FrameSelection(_controllerProvider?.Invoke());
        if (_focusSelectionCallback is not null)
            _focusSelectionCallback.Invoke();
        else
            DispatchCommand("editor_camera frame");
    }

    private static int ComputeSelectionHash(IReadOnlyList<VmapSelection> selection)
    {
        var hc = new HashCode();
        hc.Add(selection.Count);
        for (int i = 0; i < selection.Count; i++)
        {
            VmapSelection s = selection[i];
            hc.Add(s.Kind);
            hc.Add(s.BrushId);
            hc.Add(s.FaceIndex);
            hc.Add(s.PatchId);
            hc.Add(s.EntityId);
        }
        return hc.ToHashCode();
    }

    private void BuildCursorBanner()
    {
        // Bottom-center indicator pill, raised cleanly above EditorStatusBar.
        _cursorBannerAnchor = new CenterContainer
        {
            Name = "CursorModeBannerAnchor",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowVertical = Control.GrowDirection.Begin,
        };
        _root.AddChild(_cursorBannerAnchor);

        _cursorBanner = new PanelContainer
        {
            Name = "CursorModeBanner",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _cursorBannerAnchor.AddChild(_cursorBanner);

        _cursorBannerRow = new HBoxContainer
        {
            Name = "Row",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _cursorBanner.AddChild(_cursorBannerRow);

        _cursorBannerIcon = new EditorIconRect(EditorIconId.CursorFree, 14f, EditorHudPalette.Accent);
        _cursorBannerRow.AddChild(_cursorBannerIcon);

        _cursorBannerTitle = new Label
        {
            Text = "Cursor free",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _cursorBannerRow.AddChild(_cursorBannerTitle);

        _cursorBannerRow.AddChild(MakeBannerDivider());

        _cursorBannerToggleCombo = new EditorInputCombo();
        _cursorBannerToggleCombo.SetBoundCommand("editor_cursor");
        _cursorBannerRow.AddChild(_cursorBannerToggleCombo);

        _cursorBannerToggleLabel = new Label
        {
            Text = "Look",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _cursorBannerRow.AddChild(_cursorBannerToggleLabel);

        _cursorBannerRow.AddChild(MakeBannerDivider());

        _cursorBannerPeekCombo = new EditorInputCombo("Hold RMB");
        _cursorBannerRow.AddChild(_cursorBannerPeekCombo);

        _cursorBannerPeekLabel = new Label
        {
            Text = "Peek",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _cursorBannerRow.AddChild(_cursorBannerPeekLabel);

        StyleCursorBanner();
    }

    private void StyleCursorBanner()
    {
        if (!_built)
            return;

        ApplyCursorBannerOffset();

        _cursorBanner.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakeChipBox(EditorHudPalette.Accent, _hudScale, filled: false));

        _cursorBannerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(7, _hudScale));
        _cursorBannerIcon.IconSize = EditorHudStyle.Px(14, _hudScale);

        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        _cursorBannerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _cursorBannerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _cursorBannerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _cursorBannerToggleCombo.HudScale = _hudScale;
        _cursorBannerToggleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _cursorBannerToggleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _cursorBannerPeekCombo.HudScale = _hudScale;
        _cursorBannerPeekLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _cursorBannerPeekLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private void ApplyCursorBannerOffset()
    {
        float basePx = EditorStatusBar.BaseHeight + (_cursorBannerRaisedForHints ? 52f : 12f);
        int bottomOffset = EditorHudStyle.Px(basePx, _hudScale);
        _cursorBannerAnchor.OffsetTop = -bottomOffset;
        _cursorBannerAnchor.OffsetBottom = -bottomOffset;
        _cursorBannerAnchor.OffsetLeft = 0f;
        _cursorBannerAnchor.OffsetRight = 0f;
    }

    private static CrosshairCacheKey BuildCrosshairCacheKey(
        Vmap.EditorController c,
        bool cursorFree,
        string? explicitRefusal)
    {
        IReadOnlyList<VmapSelection>? sel = c.Session?.Selection;
        int selCount = sel?.Count ?? 0;
        VmapSelection firstSel = selCount > 0 ? sel![0] : VmapSelection.None;
        bool selMixed = false;
        if (selCount > 1)
        {
            VmapSelectionKind firstKind = firstSel.Kind;
            for (int i = 1; i < selCount; i++)
            {
                if (sel![i].Kind != firstKind)
                {
                    selMixed = true;
                    break;
                }
            }
        }

        VmapPickResult hover = c.Hover;
        int hoverDistRounded = hover.Hit && float.IsFinite(hover.Distance) ? (int)MathF.Round(hover.Distance) : 0;
        EditorHandle? h = c.HoverHandle;

        return new CrosshairCacheKey(
            c.Tool,
            c.Mode,
            hover.Hit,
            hover.Selection.Kind,
            hover.Selection.BrushId,
            hover.Selection.FaceIndex,
            hover.Selection.PatchId,
            hover.Selection.EntityId,
            hoverDistRounded,
            h.HasValue,
            h?.Kind ?? HandleKind.MoveAxis,
            h?.Axis ?? System.Numerics.Vector3.Zero,
            h?.Axis2 ?? System.Numerics.Vector3.Zero,
            selCount,
            selMixed,
            firstSel.Kind,
            firstSel.BrushId,
            firstSel.FaceIndex,
            firstSel.PatchId,
            firstSel.EntityId,
            c.IsDragging,
            c.DragDelta,
            c.DragAngle,
            c.DragScale,
            c.DragAxis,
            c.DragSnap.Snapped,
            c.DragSnap.TargetKind,
            c.SnapInverted,
            c.IsPainting,
            c.PaintChannel,
            c.Clipboard.IsEmpty,
            c.Clipboard.Count,
            c.HasPickedShader,
            c.PickedMaterial,
            c.ClipPoints.Count,
            c.ClipPointsNeeded,
            c.ClipKeep,
            c.MeasurePoints.Count,
            cursorFree,
            explicitRefusal);
    }

    private static EditorCrosshairInput BuildCrosshairInput(
        Vmap.EditorController c,
        bool cursorFree,
        string? explicitRefusal)
    {
        VmapDocument? doc = c.Document;
        VmapPickResult hover = c.Hover;
        string hoverSubject = string.Empty;
        if (hover.Hit && !hover.Selection.IsEmpty)
        {
            string? entLabel = hover.Selection.Kind == VmapSelectionKind.Entity
                ? DescribeEntityLabel(doc, hover.Selection.EntityId)
                : null;
            hoverSubject = EditorCrosshairFormatter.FormatSelectionSubject(hover.Selection, entLabel);
        }

        IReadOnlyList<VmapSelection>? sel = c.Session?.Selection;
        int selCount = sel?.Count ?? 0;
        string selSubject = selCount > 0
            ? EditorCrosshairFormatter.FormatSelectionSummary(sel!, id => DescribeEntityLabel(doc, id))
            : string.Empty;

        EditorHandle? h = c.HoverHandle;
        string clipboardSummary = c.Mode == ToolMode.Paste && !c.Clipboard.IsEmpty
            ? c.Clipboard.Describe()
            : string.Empty;
        string measureSummary = c.Tool == EditorTool.Measure && c.MeasurePoints.Count > 0
            ? c.MeasureReadout()
            : string.Empty;

        return new EditorCrosshairInput
        {
            Tool = c.Tool,
            Mode = c.Mode,
            HoverHit = hover.Hit,
            HoverKind = hover.Selection.Kind,
            HoverSubject = hoverSubject,
            HoverDistance = hover.Hit ? hover.Distance : 0f,
            HasHoverHandle = h.HasValue,
            HoverHandleKind = h?.Kind ?? HandleKind.MoveAxis,
            HoverHandleAxis = h?.Axis ?? System.Numerics.Vector3.Zero,
            HoverHandleAxis2 = h?.Axis2 ?? System.Numerics.Vector3.Zero,
            SelectionCount = selCount,
            SelectionSubject = selSubject,
            IsDragging = c.IsDragging,
            DragDelta = c.DragDelta,
            DragAngle = c.DragAngle,
            DragScale = c.DragScale,
            DragAxis = c.DragAxis,
            DragSnapped = c.DragSnap.Snapped,
            DragSnapKind = c.DragSnap.TargetKind,
            SnapInverted = c.SnapInverted,
            IsPainting = c.IsPainting,
            PaintChannel = c.PaintChannel,
            ClipboardEmpty = c.Clipboard.IsEmpty,
            ClipboardSummary = clipboardSummary,
            HasPickedShader = c.HasPickedShader,
            PickedShader = c.PickedMaterial,
            ClipPointCount = c.ClipPoints.Count,
            ClipPointsNeeded = c.ClipPointsNeeded,
            ClipKeep = c.ClipKeep,
            MeasureSummary = measureSummary,
            CursorFree = cursorFree,
            Refusal = explicitRefusal,
        };
    }

    private static string DescribeEntityLabel(VmapDocument? doc, int entityId)
    {
        if (doc?.FindEntity(entityId) is not { } e)
            return $"Entity #{entityId}";

        string targetName = e.Fields.TryGetValue("targetname", out string? t) && t.Length > 0
            ? $" \"{t}\""
            : string.Empty;
        return string.IsNullOrEmpty(e.ClassName)
            ? $"Entity #{entityId}{targetName}"
            : $"{e.ClassName}{targetName}";
    }

    private readonly record struct CrosshairCacheKey(
        EditorTool Tool,
        ToolMode Mode,
        bool HoverHit,
        VmapSelectionKind HoverKind,
        int HoverBrushId,
        int HoverFaceIndex,
        int HoverPatchId,
        int HoverEntityId,
        int HoverDistanceRounded,
        bool HasHoverHandle,
        HandleKind HoverHandleKind,
        System.Numerics.Vector3 HoverHandleAxis,
        System.Numerics.Vector3 HoverHandleAxis2,
        int SelectionCount,
        bool SelectionMixed,
        VmapSelectionKind FirstSelKind,
        int FirstSelBrushId,
        int FirstSelFaceIndex,
        int FirstSelPatchId,
        int FirstSelEntityId,
        bool IsDragging,
        System.Numerics.Vector3 DragDelta,
        float DragAngle,
        System.Numerics.Vector3 DragScale,
        System.Numerics.Vector3 DragAxis,
        bool DragSnapped,
        VmapSelectionKind DragSnapKind,
        bool SnapInverted,
        bool IsPainting,
        int PaintChannel,
        bool ClipboardEmpty,
        int ClipboardCount,
        bool HasPickedShader,
        string PickedMaterial,
        int ClipPointCount,
        int ClipPointsNeeded,
        ClipKeep ClipKeep,
        int MeasurePointCount,
        bool CursorFree,
        string? ExplicitRefusal);

    private static VSeparator MakeBannerDivider() => new()
    {
        MouseFilter = Control.MouseFilterEnum.Ignore,
        CustomMinimumSize = new Vector2(1f, 12f),
        SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
    };
}
