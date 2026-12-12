using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Console;
using VortexArena.Game.Menu;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Unified Map Editor Settings modal dialog (backlog S1 &amp; S4, overhaul plan §10, mockup 11).
///
/// Built on <see cref="EditorHudStyle"/> and <see cref="MenuSkin"/>, auto-generating every setting row
/// from <see cref="EditorCvarRegistry"/> across all 13 <see cref="EditorSettingsPage"/>s, with:
/// <list type="bullet">
///   <item>Live cross-page search with per-page match badges.</item>
///   <item>Immediate application to <see cref="MenuState.Cvars"/> (no Apply button to forget).</item>
///   <item>Controls &amp; keys page: 3-preset cards (<c>Vortex</c>, <c>NetRadiant classic</c>,
///         <c>Block builder</c>) and an interactive per-workspace keybind table with click-to-rebind
///         capture and non-silent conflict warning banner (Swap / Replace / Cancel).</item>
///   <item>Help &amp; hints page: Reset learned hints (<c>editor_hints_reset</c>) and Replay first-run tour
///         (<c>editor_tour</c>).</item>
///   <item>Accessibility page: live preview of HUD scale, high contrast, alternative X/Y/Z axis colours,
///         reduced motion, and hold-vs-toggle cursor behaviour.</item>
///   <item>Right-hand Help pane displaying plain title, full explanation, exact <c>cl_editor_*</c> cvar
///         name, current/default value, and one-click reset.</item>
///   <item>Deterministic JSON Export / validated Import setup drawer backed by
///         <see cref="EditorSetupSerializer"/>.</item>
/// </list>
/// Fully event-driven: zero <c>_Process</c> nodes and zero <c>XG0001</c> string-keyed Godot calls.
/// </summary>
public sealed partial class EditorSettingsDialog : Control
{
    public const float BaseWindowWidth = 1200f;
    public const float BaseWindowHeight = 720f;
    private const float ViewportMarginPx = 22f;
    private const string SetupFileName = "editor-setup.json";

    private static readonly EditorWorkspace[] TableWorkspaces =
    {
        EditorWorkspace.Fly,
        EditorWorkspace.Radiant,
        EditorWorkspace.Blocks,
        EditorWorkspace.Decorate,
    };

    private readonly ColorRect _backdrop;
    private readonly PanelContainer _window;
    private readonly VBoxContainer _windowBox;

    // Header
    private readonly PanelContainer _headerBar;
    private readonly HBoxContainer _headerRow;
    private readonly EditorIconRect _headerIcon;
    private readonly Label _headerTitle;
    private readonly LineEdit _searchEdit;
    private readonly Label _autoSaveHint;
    private readonly EditorHudButton _exportBtn;
    private readonly EditorHudButton _importBtn;
    private readonly EditorHudButton _resetPageBtn;
    private readonly EditorHudButton _closeBtn;

    // Body (3 columns)
    private readonly HBoxContainer _bodyRow;
    private readonly ScrollContainer _navScroll;
    private readonly VBoxContainer _navList;
    private readonly Dictionary<EditorSettingsPage, NavPageRow> _navRows = new();

    private readonly VBoxContainer _centerColumn;
    private readonly ScrollContainer _centerScroll;
    private readonly VBoxContainer _centerContent;

    // Inline export/import drawer inside center column
    private readonly PanelContainer _transferPanel;
    private readonly Label _transferTitle;
    private readonly Label _transferSubtitle;
    private readonly TextEdit _transferText;
    private readonly Label _transferStatus;
    private readonly HBoxContainer _transferActions;
    private readonly EditorHudButton _transferPrimaryBtn;
    private readonly EditorHudButton _transferFileBtn;
    private readonly EditorHudButton _transferBackBtn;
    private bool _transferOpen;
    private bool _transferIsImport;

    // Right column (Help pane)
    private readonly PanelContainer _helpPanel;
    private readonly ScrollContainer _helpScroll;
    private readonly VBoxContainer _helpBox;
    private readonly Label _helpTitle;
    private readonly Label _helpBody;
    private readonly PanelContainer _helpCodeBox;
    private readonly Label _helpCvarLabel;
    private readonly Label _helpValueLabel;
    private readonly EditorHudButton _helpResetBtn;
    private readonly PanelContainer _helpNoteBox;
    private readonly Label _helpNoteLabel;

    // Footer
    private readonly PanelContainer _footerBar;
    private readonly HBoxContainer _footerRow;
    private readonly EditorHudButton _footerResetPageBtn;
    private readonly EditorHudButton _footerResetAllBtn;
    private readonly Label _footerHintLabel;

    // Active state & widget bindings
    private readonly List<CvarControlBinding> _activeBindings = new();
    private readonly List<KeyCellBinding> _keyCells = new();
    private readonly Dictionary<EditorKeyPreset, PanelContainer> _presetCards = new();
    private PanelContainer? _conflictBanner;
    private Label? _conflictBannerLabel;
    private EditorHudButton? _conflictSwapBtn;
    private Label? _bindStatusLabel;

    // Live accessibility preview refs (rebuilt only while Accessibility page is shown)
    private PanelContainer? _a11yPreviewCard;
    private Label? _a11yPreviewMeta;
    private EditorHudChip? _a11yAxisX;
    private EditorHudChip? _a11yAxisY;
    private EditorHudChip? _a11yAxisZ;

    private EditorSettingsPage _activePage = EditorSettingsPage.General;
    private string _searchQuery = string.Empty;
    private EditorCvarSpec? _focusedCvar;
    private float _hudScale = 1f;
    private bool _isOpen;
    private bool _syncingControls;
    private bool _cvarsSubscribed;
    private bool _bindsSubscribed;
    private bool _confirmResetAll;
    private bool _viewportHooked;

    // Key capture & conflict state
    private bool _capturingKey;
    private EditorWorkspace _captureWorkspace;
    private string _captureCommand = string.Empty;
    private Button? _captureButton;
    private EditorBindConflict? _pendingConflict;
    private string _lastBindStatus = string.Empty;

    public EditorSettingsDialog()
    {
        Name = "EditorSettingsDialog";
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // Full-viewport translucent modal backdrop
        _backdrop = new ColorRect
        {
            Name = "Backdrop",
            Color = new Color(0.02f, 0.03f, 0.05f, 0.62f),
            MouseFilter = MouseFilterEnum.Stop,
        };
        _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_backdrop);

        // Centered modal window
        _window = new PanelContainer
        {
            Name = "SettingsWindow",
            MouseFilter = MouseFilterEnum.Stop,
            ClipContents = true,
        };
        AddChild(_window);

        _windowBox = new VBoxContainer
        {
            Name = "WindowBox",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _windowBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        _window.AddChild(_windowBox);

        // ---- Header bar ----
        _headerBar = new PanelContainer
        {
            Name = "HeaderBar",
            MouseFilter = MouseFilterEnum.Stop,
        };
        _windowBox.AddChild(_headerBar);

        _headerRow = new HBoxContainer
        {
            Name = "HeaderRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerBar.AddChild(_headerRow);

        _headerIcon = new EditorIconRect(EditorIconId.ActionSettings, 16f, EditorHudPalette.Bright);
        _headerRow.AddChild(_headerIcon);

        _headerTitle = new Label
        {
            Name = "Title",
            Text = "Editor Settings",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_headerTitle);

        _searchEdit = new LineEdit
        {
            Name = "SearchBox",
            PlaceholderText = "Search settings — \"snap\", \"autosave\", \"bake\"...",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _searchEdit.TextChanged += OnSearchChanged;
        _headerRow.AddChild(_searchEdit);

        _autoSaveHint = new Label
        {
            Name = "AutoSaveHint",
            Text = "Changes apply at once and are remembered",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_autoSaveHint);

        _exportBtn = new EditorHudButton("Export my setup", EditorIconId.ActionSave, compact: true, scale: _hudScale)
        {
            Name = "ExportButton",
            TooltipText = "Export all editor settings and workspace keybinds as JSON",
        };
        _exportBtn.Pressed += OpenExportDrawer;

        _importBtn = new EditorHudButton("Import…", EditorIconId.ModePaste, compact: true, scale: _hudScale)
        {
            Name = "ImportButton",
            TooltipText = "Import an exported JSON editor setup",
        };
        _importBtn.Pressed += OpenImportDrawer;

        _resetPageBtn = new EditorHudButton("Reset page", EditorIconId.ActionUndo, compact: true, scale: _hudScale)
        {
            Name = "ResetPageButton",
            Visible = false,
            TooltipText = "Restore every setting on the current page to its shipped default",
        };
        _resetPageBtn.Pressed += ResetCurrentPage;

        _closeBtn = new EditorHudButton("Close", EditorIconId.Close, keyHint: "Esc", compact: true, scale: _hudScale)
        {
            Name = "CloseButton",
            Role = EditorButtonRole.Ghost,
            TooltipText = "Close Editor Settings (Esc)",
        };
        _closeBtn.Pressed += Close;
        _headerRow.AddChild(_closeBtn);

        // ---- Three-column body ----
        _bodyRow = new HBoxContainer
        {
            Name = "BodyColumns",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _bodyRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        _windowBox.AddChild(_bodyRow);

        // Left column: 13 pages grouped like Mockup 11
        _navScroll = new ScrollContainer
        {
            Name = "NavScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _bodyRow.AddChild(_navScroll);

        _navList = new VBoxContainer
        {
            Name = "NavList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _navScroll.AddChild(_navList);
        BuildNavigationSidebar();

        _bodyRow.AddChild(new VSeparator { MouseFilter = MouseFilterEnum.Ignore });

        // Center column: scrollable page settings OR export/import drawer
        _centerColumn = new VBoxContainer
        {
            Name = "CenterColumn",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _bodyRow.AddChild(_centerColumn);

        _centerScroll = new ScrollContainer
        {
            Name = "CenterScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _centerColumn.AddChild(_centerScroll);

        _centerContent = new VBoxContainer
        {
            Name = "CenterContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _centerScroll.AddChild(_centerContent);

        // Export / Import drawer (swaps with _centerScroll when active)
        _transferPanel = new PanelContainer
        {
            Name = "TransferDrawer",
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _centerColumn.AddChild(_transferPanel);

        var transferBox = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        transferBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 8);
        _transferPanel.AddChild(transferBox);

        _transferTitle = new Label { Text = "Export setup" };
        transferBox.AddChild(_transferTitle);

        _transferSubtitle = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        transferBox.AddChild(_transferSubtitle);

        _transferText = new TextEdit
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            WrapMode = TextEdit.LineWrappingMode.None,
            ScrollSmooth = true,
        };
        transferBox.AddChild(_transferText);

        _transferStatus = new Label
        {
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        transferBox.AddChild(_transferStatus);

        _transferActions = new HBoxContainer();
        transferBox.AddChild(_transferActions);

        _transferPrimaryBtn = new EditorHudButton("Copy JSON", EditorIconId.ActionCopy, compact: true, scale: _hudScale);
        _transferPrimaryBtn.Pressed += OnTransferPrimaryAction;
        _transferActions.AddChild(_transferPrimaryBtn);

        _transferFileBtn = new EditorHudButton("Save file", EditorIconId.ActionSave, compact: true, scale: _hudScale);
        _transferFileBtn.Pressed += OnTransferFileAction;
        _transferActions.AddChild(_transferFileBtn);

        _transferActions.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _transferBackBtn = new EditorHudButton("Back to settings", EditorIconId.Close, compact: true, scale: _hudScale);
        _transferBackBtn.Pressed += CloseTransferDrawer;
        _transferActions.AddChild(_transferBackBtn);

        _bodyRow.AddChild(new VSeparator { MouseFilter = MouseFilterEnum.Ignore });

        // Right column: Help pane
        _helpPanel = new PanelContainer
        {
            Name = "HelpPane",
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _bodyRow.AddChild(_helpPanel);

        _helpScroll = new ScrollContainer
        {
            Name = "HelpScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _helpPanel.AddChild(_helpScroll);

        _helpBox = new VBoxContainer
        {
            Name = "HelpBox",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _helpScroll.AddChild(_helpBox);

        _helpTitle = new Label
        {
            Name = "HelpTitle",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _helpBox.AddChild(_helpTitle);

        _helpBody = new Label
        {
            Name = "HelpBody",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _helpBox.AddChild(_helpBody);

        _helpCodeBox = new PanelContainer
        {
            Name = "HelpCodeBox",
            Visible = false,
        };
        _helpBox.AddChild(_helpCodeBox);

        var codeStack = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        codeStack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 4);
        _helpCodeBox.AddChild(codeStack);

        _helpCvarLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.Arbitrary,
        };
        codeStack.AddChild(_helpCvarLabel);

        _helpValueLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        codeStack.AddChild(_helpValueLabel);

        _helpResetBtn = new EditorHudButton("Reset to default", EditorIconId.ActionUndo, compact: true, scale: _hudScale)
        {
            Visible = false,
        };
        _helpResetBtn.Pressed += ResetFocusedCvar;
        _helpBox.AddChild(_helpResetBtn);

        _helpNoteBox = new PanelContainer
        {
            Name = "HelpNoteBox",
            Visible = true,
        };
        _helpBox.AddChild(_helpNoteBox);

        _helpNoteLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _helpNoteBox.AddChild(_helpNoteLabel);

        // Mockup 11: Export / Import buttons live neatly at the bottom of the right aside column.
        _helpBox.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
        var asideTransferRow = new HBoxContainer { Name = "AsideTransferRow", MouseFilter = MouseFilterEnum.Ignore };
        asideTransferRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 8);
        asideTransferRow.AddChild(_exportBtn);
        asideTransferRow.AddChild(_importBtn);
        _helpBox.AddChild(asideTransferRow);

        // ---- Footer bar ----
        _footerBar = new PanelContainer
        {
            Name = "FooterBar",
            MouseFilter = MouseFilterEnum.Stop,
        };
        _windowBox.AddChild(_footerBar);

        _footerRow = new HBoxContainer
        {
            Name = "FooterRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _footerBar.AddChild(_footerRow);

        _footerResetPageBtn = new EditorHudButton("Reset this page", EditorIconId.ActionUndo, compact: true, scale: _hudScale);
        _footerResetPageBtn.Pressed += ResetCurrentPage;
        _footerRow.AddChild(_footerResetPageBtn);

        _footerResetAllBtn = new EditorHudButton("Reset everything…", icon: null, compact: true, scale: _hudScale)
        {
            Role = EditorButtonRole.Ghost,
        };
        _footerResetAllBtn.Pressed += OnResetEverythingPressed;
        _footerRow.AddChild(_footerResetAllBtn);

        _footerRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

        _footerHintLabel = new Label
        {
            Text = "Open anytime: F10, top-bar gear, or Settings › Game › Map Editor",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _footerRow.AddChild(_footerHintLabel);

        ApplyChrome();
    }

    /// <summary>True while the settings dialog is visible.</summary>
    public bool IsOpen => _isOpen;

    /// <summary>True while waiting for the mapper to press a key to rebind an action.</summary>
    public bool IsCapturingKey => _capturingKey;

    /// <summary>Currently selected settings page.</summary>
    public EditorSettingsPage ActivePage => _activePage;

    /// <summary>Console command sink for action buttons (<c>editor_hints_reset</c>, <c>editor_tour</c>).</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Raised whenever the dialog opens or closes.</summary>
    public event Action<bool>? OpenChanged;

    /// <summary>Raised when the user requests to close the dialog (used when embedded in <c>DialogEditorSettings</c>).</summary>
    public event Action? CloseRequested;

    public override void _Ready()
    {
        base._Ready();
        Resized += LayoutModalWindow;
        HookViewportResize(true);
        LayoutModalWindow();
    }

    public override void _ExitTree()
    {
        Resized -= LayoutModalWindow;
        HookViewportResize(false);
        SetSubscriptions(false);
        base._ExitTree();
    }

    public override void _Input(InputEvent @event)
    {
        if (!_isOpen || !_capturingKey)
            return;

        if (@event is InputEventKey key)
        {
            GetViewport()?.SetInputAsHandled();
            if (!key.Pressed || key.Echo)
                return;

            // Wait for the main key when only a modifier is pressed.
            if (key.Keycode is Key.Shift or Key.Ctrl or Key.Alt or Key.Meta)
                return;

            if (key.Keycode == Key.Escape)
            {
                CancelKeyCapture("Rebind cancelled.");
                return;
            }

            if (key.Keycode == Key.Backspace && !key.CtrlPressed && !key.AltPressed && !key.ShiftPressed)
            {
                EditorWorkspace ws = _captureWorkspace;
                string cmd = _captureCommand;
                CancelKeyCapture(null);
                EditorBinds.UnbindCommandForWorkspace(ws, cmd);
                _lastBindStatus = $"Cleared binding for {EditorKeyPresets.DescribeCommand(cmd)} in {EditorWorkspaceInfo.Label(ws)}.";
                RefreshKeyTableVisuals();
                return;
            }

            string? captured = FormatCapturedKey(key);
            if (string.IsNullOrEmpty(captured))
                return;

            CompleteKeyCapture(captured);
            return;
        }

        if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right })
        {
            GetViewport()?.SetInputAsHandled();
            CancelKeyCapture("Rebind cancelled.");
        }
    }

    /// <summary>Open the settings dialog, optionally jumping directly to <paramref name="initialPage"/>.</summary>
    public void Open(EditorSettingsPage? initialPage = null)
    {
        if (initialPage.HasValue)
        {
            _activePage = initialPage.Value;
            if (_searchQuery.Length > 0)
            {
                _searchQuery = string.Empty;
                _searchEdit.Text = string.Empty;
            }
        }

        _confirmResetAll = false;
        _footerResetAllBtn.SetLabel("Reset everything…");
        _pendingConflict = null;
        CancelKeyCapture(null);
        CloseTransferDrawer();

        bool wasOpen = _isOpen;
        _isOpen = true;
        Visible = true;
        SetSubscriptions(true);

        ApplyChrome();
        LayoutModalWindow();
        UpdateNavSelection();
        RebuildCenterContent();
        ShowPageHelp(_activePage);

        if (!wasOpen)
            OpenChanged?.Invoke(true);
    }

    /// <summary>Close the settings dialog and archive user config changes.</summary>
    public void Close()
    {
        if (!_isOpen)
        {
            CloseRequested?.Invoke();
            return;
        }

        CancelKeyCapture(null);
        _pendingConflict = null;
        _confirmResetAll = false;
        _footerResetAllBtn.SetLabel("Reset everything…");
        _isOpen = false;
        Visible = false;
        SetSubscriptions(false);
        MenuState.SaveUserConfig();
        OpenChanged?.Invoke(false);
        CloseRequested?.Invoke();
    }

    /// <summary>Toggle open/closed state.</summary>
    public void Toggle()
    {
        if (_isOpen)
            Close();
        else
            Open();
    }

    /// <summary>
    /// Handle <c>Esc</c> cleanly: cancels active key capture, closes Export/Import drawer, dismisses a
    /// conflict banner, or closes the dialog. Returns true if consumed.
    /// </summary>
    public bool HandleEscape()
    {
        if (!_isOpen)
            return false;

        if (_capturingKey)
        {
            CancelKeyCapture("Rebind cancelled.");
            return true;
        }

        if (_transferOpen)
        {
            CloseTransferDrawer();
            return true;
        }

        if (_pendingConflict.HasValue)
        {
            _pendingConflict = null;
            _lastBindStatus = "Conflict resolution cancelled.";
            RefreshKeyTableVisuals();
            return true;
        }

        Close();
        return true;
    }

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> or high-contrast visual update.</summary>
    public void ApplyHudScale(float scale, bool forceRefresh = false)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (!forceRefresh && MathF.Abs(clamped - _hudScale) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyChrome();
        LayoutModalWindow();
        if (_isOpen)
            RebuildCenterContent();
    }

    private void HookViewportResize(bool hook)
    {
        if (hook == _viewportHooked)
            return;
        Viewport? vp = GetViewport();
        if (vp is null)
            return;

        if (hook)
            vp.SizeChanged += LayoutModalWindow;
        else
            vp.SizeChanged -= LayoutModalWindow;
        _viewportHooked = hook;
    }

    private void SetSubscriptions(bool subscribe)
    {
        if (subscribe != _cvarsSubscribed)
        {
            if (subscribe)
                MenuState.Cvars.Changed += OnExternalCvarChanged;
            else
                MenuState.Cvars.Changed -= OnExternalCvarChanged;
            _cvarsSubscribed = subscribe;
        }

        if (subscribe != _bindsSubscribed)
        {
            if (subscribe)
                EditorBinds.Changed += OnExternalBindsChanged;
            else
                EditorBinds.Changed -= OnExternalBindsChanged;
            _bindsSubscribed = subscribe;
        }
    }

    private void LayoutModalWindow()
    {
        Vector2 hostSize = Size.X > 64f && Size.Y > 64f
            ? Size
            : (GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f));
        if (hostSize.X <= 64f || hostSize.Y <= 64f)
            hostSize = new Vector2(1280f, 720f);

        float maxW = MathF.Max(600f, hostSize.X - ViewportMarginPx * 2f);
        float maxH = MathF.Max(420f, hostSize.Y - ViewportMarginPx * 2f);
        float targetW = MathF.Min(maxW, BaseWindowWidth * _hudScale);
        float targetH = MathF.Min(maxH, BaseWindowHeight * _hudScale);

        _window.AnchorLeft = 0.5f;
        _window.AnchorRight = 0.5f;
        _window.AnchorTop = 0.5f;
        _window.AnchorBottom = 0.5f;
        _window.OffsetLeft = -targetW * 0.5f;
        _window.OffsetRight = targetW * 0.5f;
        _window.OffsetTop = -targetH * 0.5f;
        _window.OffsetBottom = targetH * 0.5f;
    }

    private void ApplyChrome()
    {
        float s = _hudScale;
        Theme = EditorHudStyle.GetTheme(s);

        var winBox = EditorHudStyle.MakePanelBox(s, raised: true, padH: 0f, padV: 0f);
        winBox.BgColor = new Color(8f / 255f, 13f / 255f, 23f / 255f, 0.97f);
        _window.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, winBox);

        var headerBox = new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            BorderColor = EditorHudPalette.Border,
            BorderWidthBottom = 1,
            ContentMarginLeft = EditorHudStyle.Px(16, s),
            ContentMarginRight = EditorHudStyle.Px(16, s),
            ContentMarginTop = EditorHudStyle.Px(11, s),
            ContentMarginBottom = EditorHudStyle.Px(11, s),
        };
        _headerBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, headerBox);
        _headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(12, s));
        _headerIcon.IconSize = EditorHudStyle.Px(20, s);

        _headerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(17, s));
        _headerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _headerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _searchEdit.CustomMinimumSize = new Vector2(EditorHudStyle.Px(240, s), EditorHudStyle.Px(28, s));

        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        _autoSaveHint.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11.5f, s));
        _autoSaveHint.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _exportBtn.HudScale = s;
        _importBtn.HudScale = s;
        _resetPageBtn.HudScale = s;
        _closeBtn.HudScale = s;

        _navScroll.CustomMinimumSize = new Vector2(EditorHudStyle.Px(216, s), 0f);
        _navList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
        foreach (NavPageRow row in _navRows.Values)
            row.ApplyScale(s);

        _centerContent.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));

        _transferPanel.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakePanelBox(s, raised: false, padH: 14f, padV: 12f));
        _transferTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(15, s));
        _transferTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } boldT)
            _transferTitle.AddThemeFontOverride(EditorHudStyle.PropFont, boldT);
        _transferSubtitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _transferSubtitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _transferPrimaryBtn.HudScale = s;
        _transferFileBtn.HudScale = s;
        _transferBackBtn.HudScale = s;

        _helpPanel.CustomMinimumSize = new Vector2(EditorHudStyle.Px(268, s), 0f);
        _helpPanel.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            MakeSubtleSideBox(s));
        _helpBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));

        _helpTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(13, s));
        _helpTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } boldH)
            _helpTitle.AddThemeFontOverride(EditorHudStyle.PropFont, boldH);

        _helpBody.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _helpBody.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _helpCodeBox.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeWellBox(s, padH: 8f, padV: 7f));
        _helpCvarLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, s));
        _helpCvarLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
        if (EditorHudStyle.MonoFont is { } mono)
        {
            _helpCvarLabel.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
            _helpValueLabel.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
        }
        _helpValueLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, s));
        _helpValueLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _helpResetBtn.HudScale = s;

        // Clean plain amber note matching Mockup 11 (no heavy orange box border).
        var noteBox = new StyleBoxEmpty
        {
            ContentMarginTop = EditorHudStyle.Px(4, s),
            ContentMarginBottom = EditorHudStyle.Px(4, s),
        };
        _helpNoteBox.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, noteBox);
        _helpNoteLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11.5f, s));
        _helpNoteLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Warn);

        var footerBox = new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            BorderColor = EditorHudPalette.Border,
            BorderWidthTop = 1,
            ContentMarginLeft = EditorHudStyle.Px(16, s),
            ContentMarginRight = EditorHudStyle.Px(16, s),
            ContentMarginTop = EditorHudStyle.Px(9, s),
            ContentMarginBottom = EditorHudStyle.Px(9, s),
        };
        _footerBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, footerBox);
        _footerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(10, s));
        _footerResetPageBtn.HudScale = s;
        _footerResetAllBtn.HudScale = s;
        _footerHintLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11.5f, s));
        _footerHintLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    // =========================================================================
    //  Left navigation sidebar
    // =========================================================================

    private void BuildNavigationSidebar()
    {
        var pad = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        pad.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, 8);
        pad.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, 8);
        pad.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, 8);
        pad.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, 8);
        _navList.AddChild(pad);

        var list = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        list.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 3);
        pad.AddChild(list);

        EditorSettingsPageGroup? lastGroup = null;
        for (int i = 0; i < EditorSettingsPageInfo.All.Count; i++)
        {
            EditorSettingsPage page = EditorSettingsPageInfo.All[i];
            EditorSettingsPageGroup group = EditorSettingsPageInfo.Group(page);
            if (lastGroup.HasValue && group != lastGroup.Value)
            {
                string heading = group == EditorSettingsPageGroup.Workspaces ? "WORKSPACES" : "MORE";
                list.AddChild(MakeSidebarGroupLabel(heading));
            }
            lastGroup = group;

            EditorSettingsPage captured = page;
            var navRow = new NavPageRow(
                page,
                () => SelectPage(captured),
                _hudScale);
            list.AddChild(navRow.Root);
            _navRows[page] = navRow;
        }
    }

    private void SelectPage(EditorSettingsPage page)
    {
        CloseTransferDrawer();
        CancelKeyCapture(null);
        _pendingConflict = null;
        _activePage = page;

        // Selecting a page while searching jumps straight to that page and clears the search filter.
        if (_searchQuery.Length > 0)
        {
            _searchQuery = string.Empty;
            _searchEdit.Text = string.Empty;
        }

        UpdateNavSelection();
        RebuildCenterContent();
        ShowPageHelp(page);
    }

    private void UpdateNavSelection()
    {
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);
        Dictionary<EditorSettingsPage, int>? matchCounts = searching
            ? EditorCvarRegistry.CountMatchesByPage(_searchQuery)
            : null;

        foreach ((EditorSettingsPage page, NavPageRow row) in _navRows)
        {
            int count = matchCounts is not null && matchCounts.TryGetValue(page, out int c) ? c : -1;
            row.SetState(active: !searching && page == _activePage, matchCount: count);
        }
    }

    private void OnSearchChanged(string text)
    {
        CloseTransferDrawer();
        CancelKeyCapture(null);
        _searchQuery = text?.Trim() ?? string.Empty;
        UpdateNavSelection();
        RebuildCenterContent();
    }

    // =========================================================================
    //  Center content generation (auto-generated from EditorCvarRegistry + special pages)
    // =========================================================================

    private void RebuildCenterContent()
    {
        _activeBindings.Clear();
        _keyCells.Clear();
        _presetCards.Clear();
        _conflictBanner = null;
        _conflictBannerLabel = null;
        _conflictSwapBtn = null;
        _bindStatusLabel = null;
        _a11yPreviewCard = null;
        _a11yPreviewMeta = null;
        _a11yAxisX = null;
        _a11yAxisY = null;
        _a11yAxisZ = null;

        while (_centerContent.GetChildCount() > 0)
        {
            Node child = _centerContent.GetChild(0);
            _centerContent.RemoveChild(child);
            child.QueueFree();
        }

        var margin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        int padPx = EditorHudStyle.Px(14, _hudScale);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, padPx);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, padPx);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, padPx);
        margin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, padPx);
        _centerContent.AddChild(margin);

        var stack = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        stack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, _hudScale));
        margin.AddChild(stack);

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            BuildSearchResultsView(stack);
            return;
        }

        // Page header
        stack.AddChild(MakeSectionHeader(EditorSettingsPageInfo.Label(_activePage).ToUpperInvariant()));

        // Controls page: 3-card preset selector at the top (Mockup 11)
        if (_activePage == EditorSettingsPage.Controls)
            BuildKeyPresetCards(stack);

        // Auto-generated cvar rows for the active page
        IReadOnlyList<EditorCvarSpec> specs = EditorCvarRegistry.ForPage(_activePage);
        for (int i = 0; i < specs.Count; i++)
            stack.AddChild(BuildCvarRow(specs[i]));

        // Special per-page sections
        switch (_activePage)
        {
            case EditorSettingsPage.Controls:
                BuildKeybindTableSection(stack);
                break;

            case EditorSettingsPage.Help:
                BuildHelpActionsSection(stack);
                break;

            case EditorSettingsPage.Accessibility:
                BuildAccessibilityExtrasSection(stack);
                break;
        }
    }

    private void BuildSearchResultsView(VBoxContainer stack)
    {
        IReadOnlyList<EditorCvarSpec> matches = EditorCvarRegistry.Search(_searchQuery);
        stack.AddChild(MakeSectionHeader(
            $"SEARCH RESULTS FOR \"{_searchQuery.ToUpperInvariant()}\" · {matches.Count} MATCH{(matches.Count == 1 ? "" : "ES")}"));

        if (matches.Count == 0)
        {
            var empty = new Label
            {
                Text = "No editor settings matched your search. Try a cvar name (e.g. cl_editor_grid) or a keyword like \"snap\", \"bake\", or \"scale\".",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
            };
            empty.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            stack.AddChild(empty);
            return;
        }

        EditorSettingsPage? currentGroup = null;
        for (int i = 0; i < matches.Count; i++)
        {
            EditorCvarSpec spec = matches[i];
            if (!currentGroup.HasValue || currentGroup.Value != spec.Page)
            {
                currentGroup = spec.Page;
                stack.AddChild(MakeSubgroupLabel(EditorSettingsPageInfo.Label(spec.Page)));
            }
            stack.AddChild(BuildCvarRow(spec));
        }

        ShowCvarHelp(matches[0]);
    }

    // ---- Auto-generated cvar row ----

    private Control BuildCvarRow(EditorCvarSpec spec)
    {
        var card = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Pass,
        };
        card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: false, _hudScale));

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(12, _hudScale));
        card.AddChild(row);

        var textCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        textCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, _hudScale));
        row.AddChild(textCol);

        var title = new Label
        {
            Text = spec.Label,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        title.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale));
        title.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        textCol.AddChild(title);

        var subtitle = new Label
        {
            Text = ShortenSubtitle(spec.Help),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        subtitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, _hudScale));
        subtitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        textCol.AddChild(subtitle);

        Control widget = BuildCvarWidget(spec);
        widget.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        row.AddChild(widget);

        card.MouseEntered += () =>
        {
            card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: true, _hudScale));
            ShowCvarHelp(spec);
        };
        card.MouseExited += () =>
        {
            card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: false, _hudScale));
        };

        return card;
    }

    private Control BuildCvarWidget(EditorCvarSpec spec)
    {
        switch (spec.ControlKind)
        {
            case EditorCvarControlKind.Toggle:
                return BuildToggleWidget(spec);

            case EditorCvarControlKind.Slider:
                return BuildSliderWidget(spec);

            case EditorCvarControlKind.IntStepper:
                return BuildStepperWidget(spec);

            case EditorCvarControlKind.Choice:
                return BuildChoiceWidget(spec);

            case EditorCvarControlKind.Text:
            default:
                return BuildTextWidget(spec);
        }
    }

    private Control BuildToggleWidget(EditorCvarSpec spec)
    {
        var toggle = new CheckButton
        {
            FocusMode = FocusModeEnum.Click,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };

        void Sync()
        {
            bool on = ReadFloat(spec) != 0f;
            toggle.SetPressedNoSignal(on);
            toggle.Text = on ? "On" : "Off";
        }

        Sync();
        toggle.Toggled += pressed =>
        {
            if (_syncingControls) return;
            toggle.Text = pressed ? "On" : "Off";
            WriteCvar(spec, pressed ? "1" : "0");
            ShowCvarHelp(spec);
        };
        toggle.FocusEntered += () => ShowCvarHelp(spec);

        _activeBindings.Add(new CvarControlBinding(spec, Sync));
        return toggle;
    }

    private Control BuildSliderWidget(EditorCvarSpec spec)
    {
        var box = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, _hudScale));

        var slider = new HSlider
        {
            MinValue = spec.Min,
            MaxValue = spec.Max,
            Step = spec.Step > 0f ? spec.Step : 0.01f,
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(148, _hudScale), EditorHudStyle.Px(20, _hudScale)),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        box.AddChild(slider);

        var readout = new Label
        {
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(58, _hudScale), 0f),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        readout.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
        readout.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        box.AddChild(readout);

        void Sync()
        {
            float v = Math.Clamp(ReadFloat(spec), spec.Min, spec.Max);
            slider.SetValueNoSignal(v);
            readout.Text = FormatNumericDisplay(spec, v);
        }

        Sync();
        slider.ValueChanged += val =>
        {
            if (_syncingControls) return;
            float fv = (float)val;
            readout.Text = FormatNumericDisplay(spec, fv);
            WriteCvar(spec, FormatNumericCvar(fv));
            ShowCvarHelp(spec);
        };
        slider.FocusEntered += () => ShowCvarHelp(spec);

        _activeBindings.Add(new CvarControlBinding(spec, Sync));
        return box;
    }

    private Control BuildStepperWidget(EditorCvarSpec spec)
    {
        var box = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, _hudScale));

        float step = spec.Step > 0f ? spec.Step : 1f;
        var decBtn = new Button
        {
            Text = "−",
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(26, _hudScale), EditorHudStyle.Px(24, _hudScale)),
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        var valLabel = new Label
        {
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(56, _hudScale), 0f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        valLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        var incBtn = new Button
        {
            Text = "+",
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(26, _hudScale), EditorHudStyle.Px(24, _hudScale)),
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };

        box.AddChild(decBtn);
        box.AddChild(valLabel);
        box.AddChild(incBtn);

        void Sync()
        {
            float cur = Math.Clamp(ReadFloat(spec), spec.Min, spec.Max);
            valLabel.Text = FormatNumericDisplay(spec, cur);
            decBtn.Disabled = cur <= spec.Min + 1e-4f;
            incBtn.Disabled = cur >= spec.Max - 1e-4f;
        }

        void StepBy(float delta)
        {
            float cur = Math.Clamp(ReadFloat(spec), spec.Min, spec.Max);
            float next = Math.Clamp(MathF.Round((cur + delta) / step) * step, spec.Min, spec.Max);
            WriteCvar(spec, FormatNumericCvar(next));
            Sync();
            ShowCvarHelp(spec);
        }

        Sync();
        decBtn.Pressed += () => StepBy(-step);
        incBtn.Pressed += () => StepBy(+step);

        _activeBindings.Add(new CvarControlBinding(spec, Sync));
        return box;
    }

    private Control BuildChoiceWidget(EditorCvarSpec spec)
    {
        IReadOnlyList<EditorCvarChoice> choices = spec.Choices ?? Array.Empty<EditorCvarChoice>();
        if (choices.Count <= 4)
        {
            var seg = new EditorSegmentedControl { HudScale = _hudScale };
            var items = new List<EditorSegmentItem>(choices.Count);
            for (int i = 0; i < choices.Count; i++)
                items.Add(new EditorSegmentItem(choices[i].Value, choices[i].Label));
            seg.SetItems(items);

            void Sync()
            {
                string cur = ReadString(spec);
                string matched = FindMatchingChoiceValue(choices, cur) ?? spec.DefaultValue;
                seg.Select(matched, notify: false);
            }

            Sync();
            seg.SelectionChanged += selected =>
            {
                if (_syncingControls) return;
                WriteCvar(spec, selected);
                ShowCvarHelp(spec);
            };

            _activeBindings.Add(new CvarControlBinding(spec, Sync));
            return seg;
        }

        var opt = new OptionButton
        {
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(140, _hudScale), EditorHudStyle.Px(26, _hudScale)),
            FocusMode = FocusModeEnum.Click,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        for (int i = 0; i < choices.Count; i++)
            opt.AddItem(choices[i].Label, i);

        void SyncOption()
        {
            string cur = ReadString(spec);
            int idx = FindMatchingChoiceIndex(choices, cur);
            if (idx < 0) idx = FindMatchingChoiceIndex(choices, spec.DefaultValue);
            if (idx >= 0 && opt.Selected != idx)
                opt.Select(idx);
        }

        SyncOption();
        opt.ItemSelected += index =>
        {
            if (_syncingControls) return;
            int idx = (int)index;
            if (idx >= 0 && idx < choices.Count)
            {
                WriteCvar(spec, choices[idx].Value);
                ShowCvarHelp(spec);
            }
        };
        opt.FocusEntered += () => ShowCvarHelp(spec);

        _activeBindings.Add(new CvarControlBinding(spec, SyncOption));
        return opt;
    }

    private Control BuildTextWidget(EditorCvarSpec spec)
    {
        var edit = new LineEdit
        {
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(180, _hudScale), EditorHudStyle.Px(26, _hudScale)),
            PlaceholderText = string.IsNullOrEmpty(spec.DefaultValue) ? "(empty)" : spec.DefaultValue,
        };

        void Sync()
        {
            string cur = ReadString(spec);
            if (!string.Equals(edit.Text, cur, StringComparison.Ordinal))
                edit.Text = cur;
        }

        Sync();
        edit.TextSubmitted += txt =>
        {
            if (_syncingControls) return;
            if (spec.TryValidateValue(txt, out _))
                WriteCvar(spec, txt);
            ShowCvarHelp(spec);
        };
        edit.FocusExited += () =>
        {
            if (_syncingControls) return;
            if (spec.TryValidateValue(edit.Text, out _))
                WriteCvar(spec, edit.Text);
        };
        edit.FocusEntered += () => ShowCvarHelp(spec);

        _activeBindings.Add(new CvarControlBinding(spec, Sync));
        return edit;
    }

    // =========================================================================
    //  Controls & keys special sections: 3-preset cards + Per-workspace Keybind Table
    // =========================================================================

    private void BuildKeyPresetCards(VBoxContainer stack)
    {
        stack.AddChild(MakeSubgroupLabel("KEY LAYOUT — PICK THE ONE YOUR HANDS ALREADY KNOW"));

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, _hudScale));
        stack.AddChild(row);

        foreach (EditorKeyPresetDescriptor desc in EditorKeyPresets.Presets)
        {
            EditorKeyPresetDescriptor captured = desc;
            bool active = EditorBinds.ActivePreset == desc.Preset;

            var card = new PanelContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Stop,
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakePresetCardBox(active, _hudScale));

            var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            vbox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, _hudScale));
            card.AddChild(vbox);

            var titleRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            titleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
            titleRow.AddChild(new EditorIconRect(desc.Icon, EditorHudStyle.Px(14, _hudScale),
                active ? EditorHudPalette.Accent : EditorHudPalette.Bright));

            var nameLbl = new Label
            {
                Text = desc.Label,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            nameLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale));
            nameLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
            if (EditorHudStyle.BoldFont is { } bold)
                nameLbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
            titleRow.AddChild(nameLbl);
            vbox.AddChild(titleRow);

            var descLbl = new Label
            {
                Text = desc.Description,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = MouseFilterEnum.Ignore,
                SizeFlagsVertical = SizeFlags.ExpandFill,
            };
            descLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, _hudScale));
            descLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            vbox.AddChild(descLbl);

            var keysRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            keysRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, _hudScale));
            for (int k = 0; k < desc.PreviewKeys.Count; k++)
                keysRow.AddChild(new EditorKeyCap(desc.PreviewKeys[k], _hudScale * 0.92f));
            vbox.AddChild(keysRow);

            card.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                {
                    ApplyPresetSelection(captured.Preset);
                    card.AcceptEvent();
                }
            };
            card.MouseEntered += () => ShowPresetHelp(captured);

            _presetCards[desc.Preset] = card;
            row.AddChild(card);
        }
    }

    private void ApplyPresetSelection(EditorKeyPreset preset)
    {
        CancelKeyCapture(null);
        _pendingConflict = null;
        EditorBinds.ApplyPreset(preset);
        if (EditorCvarRegistry.TryGet(EditorCvarRegistry.CvarKeyPreset, out EditorCvarSpec spec))
            WriteCvar(spec, EditorKeyPresets.Token(preset), applyPresetSideEffect: false);

        _lastBindStatus = $"Applied {EditorKeyPresets.Label(preset)} key layout across all workspaces.";
        RefreshPresetCards();
        RefreshKeyTableVisuals();
        ShowPresetHelp(EditorKeyPresets.GetDescriptor(preset));
    }

    private void RefreshPresetCards()
    {
        foreach ((EditorKeyPreset preset, PanelContainer card) in _presetCards)
        {
            if (GodotObject.IsInstanceValid(card))
                card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakePresetCardBox(EditorBinds.ActivePreset == preset, _hudScale));
        }
    }

    private void BuildKeybindTableSection(VBoxContainer stack)
    {
        stack.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
        stack.AddChild(MakeSubgroupLabel("KEYS · CLICK ANY CELL TO REBIND · EACH WORKSPACE HAS ITS OWN LAYER"));

        // Inline conflict warning banner (hidden until a conflict occurs)
        _conflictBanner = new PanelContainer
        {
            Name = "BindConflictBanner",
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _conflictBanner.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakeChipBox(EditorHudPalette.Warn, _hudScale, filled: true));
        stack.AddChild(_conflictBanner);

        var bannerBox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        bannerBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
        _conflictBanner.AddChild(bannerBox);

        var bannerTop = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        bannerTop.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
        bannerTop.AddChild(new EditorIconRect(EditorIconId.StatusWarning, EditorHudStyle.Px(14, _hudScale), EditorHudPalette.Warn));
        _conflictBannerLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _conflictBannerLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
        _conflictBannerLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        bannerTop.AddChild(_conflictBannerLabel);
        bannerBox.AddChild(bannerTop);

        var bannerBtns = new HBoxContainer();
        bannerBtns.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
        _conflictSwapBtn = new EditorHudButton("Swap keys", EditorIconId.ActionRedo, compact: true, scale: _hudScale);
        _conflictSwapBtn.Pressed += () => ResolvePendingConflict(EditorBindConflictResolution.Swap);
        bannerBtns.AddChild(_conflictSwapBtn);

        var replaceBtn = new EditorHudButton("Replace (unbind old)", EditorIconId.ActionSettings, compact: true, scale: _hudScale);
        replaceBtn.Pressed += () => ResolvePendingConflict(EditorBindConflictResolution.Replace);
        bannerBtns.AddChild(replaceBtn);

        var cancelBtn = new EditorHudButton("Cancel", EditorIconId.Close, compact: true, scale: _hudScale);
        cancelBtn.Pressed += () => ResolvePendingConflict(EditorBindConflictResolution.Cancel);
        bannerBtns.AddChild(cancelBtn);
        bannerBox.AddChild(bannerBtns);

        // Bind audit/status feedback label
        _bindStatusLabel = new Label
        {
            Text = _lastBindStatus,
            Visible = _lastBindStatus.Length > 0,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _bindStatusLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, _hudScale));
        _bindStatusLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Good);
        stack.AddChild(_bindStatusLabel);

        // Table header row: Action | Fly | Radiant | Blocks | Decorate
        var header = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        header.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
        var actHdr = MakeColumnHeader("ACTION");
        actHdr.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        header.AddChild(actHdr);
        int cellW = EditorHudStyle.Px(76, _hudScale);
        for (int w = 0; w < TableWorkspaces.Length; w++)
        {
            Label wsHdr = MakeColumnHeader(EditorWorkspaceInfo.Label(TableWorkspaces[w]).ToUpperInvariant());
            wsHdr.CustomMinimumSize = new Vector2(cellW, 0f);
            wsHdr.HorizontalAlignment = HorizontalAlignment.Center;
            header.AddChild(wsHdr);
        }
        stack.AddChild(header);

        // Action rows grouped by category
        string? lastCategory = null;
        for (int i = 0; i < EditorKeyPresets.Actions.Count; i++)
        {
            EditorBindActionSpec action = EditorKeyPresets.Actions[i];
            if (!string.Equals(lastCategory, action.Category, StringComparison.Ordinal))
            {
                lastCategory = action.Category;
                stack.AddChild(MakeSubgroupLabel(action.Category.ToUpperInvariant()));
            }

            var rowPanel = new PanelContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Pass,
            };
            rowPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: false, _hudScale));

            var row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
            rowPanel.AddChild(row);

            row.AddChild(new EditorIconRect(action.Icon, EditorHudStyle.Px(13, _hudScale), EditorHudPalette.DimText));

            var label = new Label
            {
                Text = action.Label,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
            label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            row.AddChild(label);

            for (int w = 0; w < TableWorkspaces.Length; w++)
            {
                EditorWorkspace ws = TableWorkspaces[w];
                var keyBtn = new Button
                {
                    CustomMinimumSize = new Vector2(cellW, EditorHudStyle.Px(24, _hudScale)),
                    FocusMode = FocusModeEnum.None,
                    MouseDefaultCursorShape = CursorShape.PointingHand,
                    ClipText = true,
                };
                keyBtn.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _hudScale));
                keyBtn.Pressed += () => BeginKeyCapture(ws, action, keyBtn);
                keyBtn.MouseEntered += () => ShowActionHelp(action, ws);
                row.AddChild(keyBtn);

                _keyCells.Add(new KeyCellBinding(ws, action.Command, keyBtn));
            }

            rowPanel.MouseEntered += () =>
            {
                rowPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: true, _hudScale));
                ShowActionHelp(action, EditorBinds.ActiveWorkspace);
            };
            rowPanel.MouseExited += () =>
            {
                rowPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: false, _hudScale));
            };

            stack.AddChild(rowPanel);
        }

        RefreshKeyTableVisuals();
    }

    private void BeginKeyCapture(EditorWorkspace workspace, EditorBindActionSpec action, Button button)
    {
        CancelKeyCapture(null);
        _pendingConflict = null;

        _capturingKey = true;
        _captureWorkspace = workspace;
        _captureCommand = action.Command;
        _captureButton = button;

        button.Text = "press a key…";
        button.AddThemeStyleboxOverride(
            EditorHudStyle.PropNormal,
            EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Active, _hudScale, padH: 4f, padV: 2f));
        button.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);

        _helpTitle.Text = $"{action.Label} · {EditorWorkspaceInfo.Label(workspace)}";
        _helpBody.Text = "Press the key you want (with optional Ctrl / Shift / Alt). Esc cancels, Backspace clears this binding.";
        _helpCodeBox.Visible = true;
        _helpCvarLabel.Text = action.Command;
        _helpValueLabel.Text = $"Current key: {EditorBinds.KeyLabelForWorkspace(workspace, action.Command)}";
        _helpResetBtn.Visible = false;
        _helpNoteBox.Visible = true;
        _helpNoteLabel.Text = "If a key is already used in this workspace, you are told what it does now and asked whether to Swap or Replace. Nothing is silently unbound.";
    }

    private void CancelKeyCapture(string? status)
    {
        _capturingKey = false;
        _captureCommand = string.Empty;
        _captureButton = null;
        if (!string.IsNullOrEmpty(status))
            _lastBindStatus = status;
        RefreshKeyTableVisuals();
    }

    private void CompleteKeyCapture(string normalizedKey)
    {
        EditorWorkspace ws = _captureWorkspace;
        string cmd = _captureCommand;
        _capturingKey = false;
        _captureCommand = string.Empty;
        _captureButton = null;

        EditorBindConflict? conflict = EditorBinds.FindConflict(ws, normalizedKey, cmd);
        if (conflict.HasValue)
        {
            _pendingConflict = conflict;
            _lastBindStatus = string.Empty;
            RefreshKeyTableVisuals();
            ShowConflictHelp(conflict.Value);
            return;
        }

        EditorRebindResult result = EditorBinds.RebindForWorkspace(ws, normalizedKey, cmd, EditorBindConflictResolution.Replace);
        _lastBindStatus = result.Summary;
        RefreshKeyTableVisuals();
    }

    private void ResolvePendingConflict(EditorBindConflictResolution resolution)
    {
        if (_pendingConflict is not { } c)
            return;

        _pendingConflict = null;
        EditorRebindResult result = EditorBinds.RebindForWorkspace(c.Workspace, c.Key, c.NewCommand, resolution);
        _lastBindStatus = result.Summary;
        RefreshKeyTableVisuals();
    }

    private void RefreshKeyTableVisuals()
    {
        if (_conflictBanner is not null && GodotObject.IsInstanceValid(_conflictBanner))
        {
            bool hasConflict = _pendingConflict.HasValue;
            _conflictBanner.Visible = hasConflict;
            if (hasConflict && _conflictBannerLabel is not null)
            {
                EditorBindConflict c = _pendingConflict!.Value;
                _conflictBannerLabel.Text = c.Describe();
                if (_conflictSwapBtn is not null)
                {
                    bool canTrueSwap = !string.IsNullOrEmpty(c.PreviousKeyForNewCommand);
                    _conflictSwapBtn.SetLabel(canTrueSwap
                        ? $"Swap with [{EditorGlyphParser.FormatKeyLabel(c.PreviousKeyForNewCommand)}]"
                        : "Swap (unbind old)");
                }
            }
        }

        if (_bindStatusLabel is not null && GodotObject.IsInstanceValid(_bindStatusLabel))
        {
            _bindStatusLabel.Visible = _lastBindStatus.Length > 0;
            _bindStatusLabel.Text = _lastBindStatus;
        }

        for (int i = 0; i < _keyCells.Count; i++)
        {
            KeyCellBinding cell = _keyCells[i];
            if (!GodotObject.IsInstanceValid(cell.Button))
                continue;

            if (_capturingKey && ReferenceEquals(cell.Button, _captureButton))
                continue;

            string? rawKey = EditorBinds.RawKeyForWorkspace(cell.Workspace, cell.Command);
            bool bound = !string.IsNullOrEmpty(rawKey);
            cell.Button.Text = bound ? FormatKeyComboDisplay(rawKey!) : "—";
            cell.Button.AddThemeStyleboxOverride(
                EditorHudStyle.PropNormal,
                EditorHudStyle.MakeKeyCapBox(_hudScale, unbound: !bound));
            cell.Button.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                bound ? EditorHudPalette.Bright : EditorHudPalette.FaintText);
        }
    }

    // =========================================================================
    //  Help & hints special actions (S4)
    // =========================================================================

    private void BuildHelpActionsSection(VBoxContainer stack)
    {
        stack.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
        stack.AddChild(MakeSubgroupLabel("HINTS & GUIDED TOUR"));

        var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, MakeRowCardBox(hovered: false, _hudScale));
        stack.AddChild(card);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(10, _hudScale));
        card.AddChild(row);

        var resetHintsBtn = new EditorHudButton("Reset learned hints", EditorIconId.ActionUndo, compact: false, scale: _hudScale)
        {
            TooltipText = "Clear learned hint counts so every contextual hint reappears (editor_hints_reset)",
        };
        resetHintsBtn.Pressed += () =>
        {
            RunCommand("editor_hints_reset");
            MenuState.Cvars.Set(EditorHudShell.CvarHintsLearned, string.Empty);
            MenuState.Cvars.MarkArchived(EditorHudShell.CvarHintsLearned);
            ShowInfoHelp("Learned hints reset", "All contextual input hint usage counts were cleared (editor_hints_reset). Hints will reappear in the viewport strip until learned again.");
        };
        row.AddChild(resetHintsBtn);

        var tourBtn = new EditorHudButton("Replay first-run tour", EditorIconId.WorkspacePlay, compact: false, scale: _hudScale)
        {
            TooltipText = "Replay the guided map-editor first-run tour (editor_tour)",
        };
        tourBtn.Pressed += () =>
        {
            RunCommand("editor_tour");
            ShowInfoHelp("First-run tour", "Triggered editor_tour to walk through workspaces, cursor mode (Tab), tool rail, and playtest (F9).");
        };
        row.AddChild(tourBtn);
    }

    // =========================================================================
    //  Accessibility live preview & hold-vs-toggle section (S4)
    // =========================================================================

    private void BuildAccessibilityExtrasSection(VBoxContainer stack)
    {
        // Surface hold-vs-toggle right on Accessibility too, bound live to cl_editor_cursor_hold
        if (EditorCvarRegistry.TryGet(EditorHudShell.CvarCursorHold, out EditorCvarSpec holdSpec))
        {
            stack.AddChild(MakeSubgroupLabel("HOLD VS TOGGLE INPUTS"));
            stack.AddChild(BuildCvarRow(holdSpec));
        }

        stack.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
        stack.AddChild(MakeSubgroupLabel("LIVE ACCESSIBILITY PREVIEW"));

        _a11yPreviewCard = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddChild(_a11yPreviewCard);

        var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, _hudScale));
        _a11yPreviewCard.AddChild(vbox);

        _a11yPreviewMeta = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        vbox.AddChild(_a11yPreviewMeta);

        var chipRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        chipRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
        _a11yAxisX = new EditorHudChip("X Axis", EditorTone.Bad, scale: _hudScale);
        _a11yAxisY = new EditorHudChip("Y Axis", EditorTone.Good, scale: _hudScale);
        _a11yAxisZ = new EditorHudChip("Z Axis", EditorTone.Info, scale: _hudScale);
        chipRow.AddChild(_a11yAxisX);
        chipRow.AddChild(_a11yAxisY);
        chipRow.AddChild(_a11yAxisZ);
        vbox.AddChild(chipRow);

        RefreshAccessibilityPreview();
    }

    private void RefreshAccessibilityPreview()
    {
        if (_a11yPreviewCard is null || !GodotObject.IsInstanceValid(_a11yPreviewCard))
            return;

        float scale = EditorHudStyle.ClampScale(MenuState.Cvars.GetFloat(EditorHudShell.CvarHudScale) is > 0f and var sc ? sc : 1f);
        bool highContrast = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarHighContrast) != 0f;
        bool altAxis = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarAltAxisColors) != 0f;
        bool reduceMotion = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarReduceMotion) != 0f;
        bool holdCursor = MenuState.Cvars.GetFloat(EditorHudShell.CvarCursorHold) != 0f;

        _a11yPreviewCard.AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakePanelBox(_hudScale, raised: highContrast, padH: 10f, padV: 8f));

        if (_a11yPreviewMeta is not null)
        {
            _a11yPreviewMeta.Text =
                $"Scale: {scale.ToString("0.00", CultureInfo.InvariantCulture)}×  ·  "
                + $"Contrast: {(highContrast ? "High" : "Standard")}  ·  "
                + $"Motion: {(reduceMotion ? "Reduced" : "Standard")}  ·  "
                + $"Cursor key: {(holdCursor ? "Hold" : "Toggle")}  ·  "
                + $"Axes: {(altAxis ? "Alternative (colour-blind safe)" : "RGB standard")}";
            _a11yPreviewMeta.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
            _a11yPreviewMeta.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        }

        if (_a11yAxisX is not null)
            _a11yAxisX.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeChipBox(EditorHudPalette.AxisX, _hudScale, filled: true));
        if (_a11yAxisY is not null)
            _a11yAxisY.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeChipBox(EditorHudPalette.AxisY, _hudScale, filled: true));
        if (_a11yAxisZ is not null)
            _a11yAxisZ.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeChipBox(EditorHudPalette.AxisZ, _hudScale, filled: true));
    }

    // =========================================================================
    //  Right-hand Help pane
    // =========================================================================

    private void ShowPageHelp(EditorSettingsPage page)
    {
        _focusedCvar = null;
        _helpTitle.Text = EditorSettingsPageInfo.Label(page);
        _helpBody.Text = EditorSettingsPageInfo.Description(page);
        _helpCodeBox.Visible = false;
        _helpResetBtn.Visible = false;
        _helpNoteBox.Visible = true;
        _helpNoteLabel.Text = page == EditorSettingsPage.Controls
            ? "If a key is already used in a workspace, you are told what it does now and asked to Swap or Replace. Nothing is silently unbound."
            : "Hover or focus any setting to inspect its exact cl_editor_* console variable and default value. Changes apply immediately.";
    }

    private void ShowCvarHelp(EditorCvarSpec spec)
    {
        _focusedCvar = spec;
        _helpTitle.Text = spec.Label;
        _helpBody.Text = spec.Help;
        _helpCodeBox.Visible = true;

        string current = ReadString(spec);
        string rangePart = spec.ControlKind is EditorCvarControlKind.Slider or EditorCvarControlKind.IntStepper
            ? $"\nRange: {FormatNumericCvar(spec.Min)} .. {FormatNumericCvar(spec.Max)}"
            : string.Empty;

        _helpCvarLabel.Text = $"{spec.Name} {QuoteIfNeeded(current)}";
        _helpValueLabel.Text = $"Default: {QuoteIfNeeded(spec.DefaultValue)}{rangePart}";
        _helpResetBtn.Visible = !string.Equals(current, spec.DefaultValue, StringComparison.OrdinalIgnoreCase);

        _helpNoteBox.Visible = true;
        _helpNoteLabel.Text = "Every setting here is an ordinary console variable so configs, scripts, and the command finder all stay in sync.";
    }

    private void ShowPresetHelp(EditorKeyPresetDescriptor desc)
    {
        _focusedCvar = null;
        _helpTitle.Text = $"{desc.Label} preset";
        _helpBody.Text = desc.Description;
        _helpCodeBox.Visible = true;
        _helpCvarLabel.Text = $"editor_bind preset {desc.Token}";
        _helpValueLabel.Text = $"{EditorCvarRegistry.CvarKeyPreset} \"{desc.Token}\"";
        _helpResetBtn.Visible = false;
        _helpNoteBox.Visible = true;
        _helpNoteLabel.Text = "Switching a preset rebuilds per-workspace bind layers cleanly. Export your setup first if you want to keep custom rebinds.";
    }

    private void ShowActionHelp(EditorBindActionSpec action, EditorWorkspace ws)
    {
        _focusedCvar = null;
        _helpTitle.Text = $"{action.Label} · {EditorWorkspaceInfo.Label(ws)}";
        _helpBody.Text = action.Description;
        _helpCodeBox.Visible = true;
        _helpCvarLabel.Text = action.Command;
        _helpValueLabel.Text =
            $"Fly: {EditorBinds.KeyLabelForWorkspace(EditorWorkspace.Fly, action.Command)}  ·  "
            + $"Radiant: {EditorBinds.KeyLabelForWorkspace(EditorWorkspace.Radiant, action.Command)}\n"
            + $"Blocks: {EditorBinds.KeyLabelForWorkspace(EditorWorkspace.Blocks, action.Command)}  ·  "
            + $"Decorate: {EditorBinds.KeyLabelForWorkspace(EditorWorkspace.Decorate, action.Command)}";
        _helpResetBtn.Visible = false;
        _helpNoteBox.Visible = true;
        _helpNoteLabel.Text = "Click any workspace cell to capture a new key. Esc cancels; Backspace clears the binding.";
    }

    private void ShowConflictHelp(EditorBindConflict conflict)
    {
        _focusedCvar = null;
        _helpTitle.Text = "Keybind conflict";
        _helpBody.Text = conflict.Describe();
        _helpCodeBox.Visible = true;
        _helpCvarLabel.Text = $"Existing: {conflict.ExistingCommand}";
        _helpValueLabel.Text = $"Requested: {conflict.NewCommand}";
        _helpResetBtn.Visible = false;
        _helpNoteBox.Visible = true;
        _helpNoteLabel.Text = "Pick Swap keys, Replace (unbind old), or Cancel in the amber banner above the key table.";
    }

    private void ShowInfoHelp(string title, string body)
    {
        _focusedCvar = null;
        _helpTitle.Text = title;
        _helpBody.Text = body;
        _helpCodeBox.Visible = false;
        _helpResetBtn.Visible = false;
        _helpNoteBox.Visible = false;
    }

    private void ResetFocusedCvar()
    {
        if (_focusedCvar is not { } spec)
            return;
        WriteCvar(spec, spec.DefaultValue);
        ShowCvarHelp(spec);
    }

    // =========================================================================
    //  Export / Import setup drawer (S4)
    // =========================================================================

    private void OpenExportDrawer()
    {
        CancelKeyCapture(null);
        _transferOpen = true;
        _transferIsImport = false;
        _centerScroll.Visible = false;
        _transferPanel.Visible = true;

        _transferTitle.Text = "Export editor setup";
        _transferSubtitle.Text = "Deterministic JSON snapshot of all registered cl_editor_* cvars, key layout preset, and per-workspace keybinds.";
        _transferText.Editable = false;
        _transferText.Text = EditorSetupSerializer.Export(
            name => MenuState.Cvars.Has(name) ? MenuState.Cvars.GetString(name) : null,
            EditorBinds.ExportWorkspaceBinds(),
            EditorBinds.ActivePreset);

        _transferPrimaryBtn.SetLabel("Copy JSON");
        _transferFileBtn.SetLabel($"Save {SetupFileName}");
        SetTransferStatus(null, isError: false);
    }

    private void OpenImportDrawer()
    {
        CancelKeyCapture(null);
        _transferOpen = true;
        _transferIsImport = true;
        _centerScroll.Visible = false;
        _transferPanel.Visible = true;

        _transferTitle.Text = "Import editor setup";
        _transferSubtitle.Text = "Paste a previously exported JSON setup or load editor-setup.json. Every cvar and bind is validated strictly before applying.";
        _transferText.Editable = true;
        _transferText.Text = string.Empty;

        _transferPrimaryBtn.SetLabel("Apply setup");
        _transferFileBtn.SetLabel($"Load {SetupFileName}");
        SetTransferStatus(null, isError: false);
    }

    private void CloseTransferDrawer()
    {
        _transferOpen = false;
        _transferPanel.Visible = false;
        _centerScroll.Visible = true;
    }

    private void OnTransferPrimaryAction()
    {
        if (!_transferIsImport)
        {
            DisplayServer.ClipboardSet(_transferText.Text);
            SetTransferStatus("Copied setup JSON to clipboard.", isError: false);
            return;
        }

        string raw = _transferText.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            string clip = DisplayServer.ClipboardGet();
            if (!string.IsNullOrWhiteSpace(clip))
            {
                _transferText.Text = clip;
                raw = clip;
            }
        }

        if (!EditorSetupSerializer.Import(
                raw,
                out Dictionary<string, string> cvars,
                out Dictionary<EditorWorkspace, Dictionary<string, string>> binds,
                out EditorKeyPreset preset,
                out string? error))
        {
            SetTransferStatus($"Import rejected: {error}", isError: true);
            return;
        }

        _syncingControls = true;
        try
        {
            foreach ((string name, string value) in cvars)
            {
                MenuState.Cvars.Set(name, value);
                if (EditorCvarRegistry.TryGet(name, out EditorCvarSpec spec) && spec.Persist)
                    MenuState.Cvars.MarkArchived(name);
            }
        }
        finally
        {
            _syncingControls = false;
        }

        EditorBinds.ImportWorkspaceBinds(binds, preset);
        ApplyLiveAccessibilityCvars();
        MenuState.SaveUserConfig();

        SetTransferStatus($"Imported {cvars.Count} settings and {binds.Count} workspace bind layers ({EditorKeyPresets.Label(preset)}).", isError: false);
        RebuildCenterContent();
        RefreshAllBindings();
    }

    private void OnTransferFileAction()
    {
        string path = Path.Combine(VmapService.EditorOutputDirectory(), SetupFileName);
        if (!_transferIsImport)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, _transferText.Text);
                SetTransferStatus($"Saved setup to {path}", isError: false);
                Log.Info($"editor settings: exported setup to {path}");
            }
            catch (Exception ex)
            {
                SetTransferStatus($"Could not save file: {ex.Message}", isError: true);
            }
            return;
        }

        try
        {
            if (!File.Exists(path))
            {
                SetTransferStatus($"No saved setup found at {path}", isError: true);
                return;
            }
            _transferText.Text = File.ReadAllText(path);
            SetTransferStatus($"Loaded {path} — click Apply setup to validate and apply.", isError: false);
        }
        catch (Exception ex)
        {
            SetTransferStatus($"Could not read file: {ex.Message}", isError: true);
        }
    }

    private void SetTransferStatus(string? message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _transferStatus.Visible = false;
            return;
        }

        _transferStatus.Visible = true;
        _transferStatus.Text = message;
        _transferStatus.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            isError ? EditorHudPalette.Bad : EditorHudPalette.Good);
    }

    // =========================================================================
    //  Reset actions & cvar persistence helpers
    // =========================================================================

    private void ResetCurrentPage()
    {
        CancelKeyCapture(null);
        _pendingConflict = null;

        IReadOnlyList<EditorCvarSpec> specs = EditorCvarRegistry.ForPage(_activePage);
        for (int i = 0; i < specs.Count; i++)
            WriteCvar(specs[i], specs[i].DefaultValue);

        if (_activePage == EditorSettingsPage.Controls)
        {
            EditorBinds.Reset();
            _lastBindStatus = "Reset all workspace keybinds to Vortex defaults.";
            RefreshPresetCards();
            RefreshKeyTableVisuals();
        }

        RefreshAllBindings();
        ShowInfoHelp($"Reset {EditorSettingsPageInfo.Label(_activePage)}", $"Restored {specs.Count} setting(s) on this page to their shipped defaults.");
    }

    private void OnResetEverythingPressed()
    {
        if (!_confirmResetAll)
        {
            _confirmResetAll = true;
            _footerResetAllBtn.SetLabel("Confirm reset all?");
            ShowInfoHelp("Confirm reset everything", "Click \"Confirm reset all?\" once more to restore every editor cvar across all 13 pages and reset all workspace keybinds to Vortex defaults.");
            return;
        }

        _confirmResetAll = false;
        _footerResetAllBtn.SetLabel("Reset everything…");
        CancelKeyCapture(null);
        _pendingConflict = null;

        for (int i = 0; i < EditorCvarRegistry.All.Count; i++)
            WriteCvar(EditorCvarRegistry.All[i], EditorCvarRegistry.All[i].DefaultValue, applyPresetSideEffect: false);

        EditorBinds.Reset();
        ApplyLiveAccessibilityCvars();
        RefreshAllBindings();
        RefreshPresetCards();
        RefreshKeyTableVisuals();
        ShowInfoHelp("All editor settings reset", $"Restored all {EditorCvarRegistry.All.Count} editor settings and workspace keybinds to shipped defaults.");
    }

    private void WriteCvar(EditorCvarSpec spec, string value, bool applyPresetSideEffect = true)
    {
        _syncingControls = true;
        try
        {
            MenuState.Cvars.Set(spec.Name, value);
            if (spec.Persist)
                MenuState.Cvars.MarkArchived(spec.Name);

            // Keep legacy cl_editor_autosave and cl_editor_autosave_interval synchronized.
            if (string.Equals(spec.Name, EditorCvarRegistry.CvarAutosaveInterval, StringComparison.OrdinalIgnoreCase))
            {
                MenuState.Cvars.Set("cl_editor_autosave", value);
                MenuState.Cvars.MarkArchived("cl_editor_autosave");
            }
            else if (string.Equals(spec.Name, "cl_editor_autosave", StringComparison.OrdinalIgnoreCase))
            {
                MenuState.Cvars.Set(EditorCvarRegistry.CvarAutosaveInterval, value);
                MenuState.Cvars.MarkArchived(EditorCvarRegistry.CvarAutosaveInterval);
            }

            if (applyPresetSideEffect
                && string.Equals(spec.Name, EditorCvarRegistry.CvarKeyPreset, StringComparison.OrdinalIgnoreCase)
                && EditorKeyPresets.TryParse(value, out EditorKeyPreset parsedPreset))
            {
                EditorBinds.ApplyPreset(parsedPreset);
                RefreshPresetCards();
                RefreshKeyTableVisuals();
            }
        }
        finally
        {
            _syncingControls = false;
        }

        if (spec.Name is EditorHudShell.CvarHudScale
            or EditorCvarRegistry.CvarHighContrast
            or EditorCvarRegistry.CvarAltAxisColors
            or EditorCvarRegistry.CvarReduceMotion
            or EditorHudShell.CvarCursorHold)
        {
            ApplyLiveAccessibilityCvars();
        }
    }

    private void ApplyLiveAccessibilityCvars()
    {
        bool hc = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarHighContrast) != 0f;
        bool altAxis = MenuState.Cvars.GetFloat(EditorCvarRegistry.CvarAltAxisColors) != 0f;
        bool visualChanged = EditorHudPalette.HighContrast != hc || EditorHudPalette.AltAxisColors != altAxis;
        EditorHudPalette.HighContrast = hc;
        EditorHudPalette.AltAxisColors = altAxis;

        float rawScale = MenuState.Cvars.Has(EditorHudShell.CvarHudScale)
            ? MenuState.Cvars.GetFloat(EditorHudShell.CvarHudScale)
            : 1f;
        float clampedScale = EditorHudStyle.ClampScale(rawScale);
        if (visualChanged || MathF.Abs(clampedScale - _hudScale) >= 0.005f)
        {
            _hudScale = clampedScale;
            ApplyChrome();
            LayoutModalWindow();
        }

        RefreshAccessibilityPreview();
    }

    private void OnExternalCvarChanged(string name)
    {
        if (_syncingControls || !_isOpen)
            return;

        _syncingControls = true;
        try
        {
            for (int i = 0; i < _activeBindings.Count; i++)
            {
                if (string.Equals(_activeBindings[i].Spec.Name, name, StringComparison.OrdinalIgnoreCase))
                    _activeBindings[i].Refresh();
            }
        }
        finally
        {
            _syncingControls = false;
        }

        if (_focusedCvar is not null && string.Equals(_focusedCvar.Name, name, StringComparison.OrdinalIgnoreCase))
            ShowCvarHelp(_focusedCvar);

        if (name is EditorHudShell.CvarHudScale
            or EditorCvarRegistry.CvarHighContrast
            or EditorCvarRegistry.CvarAltAxisColors
            or EditorCvarRegistry.CvarReduceMotion
            or EditorHudShell.CvarCursorHold)
        {
            ApplyLiveAccessibilityCvars();
        }
    }

    private void OnExternalBindsChanged()
    {
        if (!_isOpen)
            return;
        RefreshPresetCards();
        RefreshKeyTableVisuals();
    }

    private void RefreshAllBindings()
    {
        _syncingControls = true;
        try
        {
            for (int i = 0; i < _activeBindings.Count; i++)
                _activeBindings[i].Refresh();
        }
        finally
        {
            _syncingControls = false;
        }
        RefreshAccessibilityPreview();
    }

    private void RunCommand(string command)
    {
        if (CommandSink is not null)
            CommandSink(command);
        else
            MenuState.Interp?.ExecuteLine(command);
    }

    // =========================================================================
    //  Formatting & styling helpers
    // =========================================================================

    private static string ReadString(EditorCvarSpec spec)
        => MenuState.Cvars.Has(spec.Name) ? MenuState.Cvars.GetString(spec.Name) : spec.DefaultValue;

    private static float ReadFloat(EditorCvarSpec spec)
    {
        string raw = ReadString(spec);
        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && float.IsFinite(parsed))
            return parsed;
        return float.TryParse(spec.DefaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float def) ? def : 0f;
    }

    private static string FormatNumericCvar(float value)
    {
        if (MathF.Abs(value) < 1e-5f) value = 0f;
        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string FormatNumericDisplay(EditorCvarSpec spec, float value)
    {
        string num = FormatNumericCvar(value);
        return string.IsNullOrEmpty(spec.Unit) ? num : $"{num}{spec.Unit}";
    }

    private static string QuoteIfNeeded(string s)
        => string.IsNullOrEmpty(s) || s.Contains(' ') ? $"\"{s}\"" : s;

    private static string ShortenSubtitle(string help)
    {
        if (help.Length <= 115)
            return help;
        int dot = help.IndexOf(". ", StringComparison.Ordinal);
        if (dot > 20 && dot <= 120)
            return help[..(dot + 1)];
        return help[..112].TrimEnd() + "…";
    }

    private static string? FindMatchingChoiceValue(IReadOnlyList<EditorCvarChoice> choices, string raw)
    {
        int idx = FindMatchingChoiceIndex(choices, raw);
        return idx >= 0 ? choices[idx].Value : null;
    }

    private static int FindMatchingChoiceIndex(IReadOnlyList<EditorCvarChoice> choices, string raw)
    {
        for (int i = 0; i < choices.Count; i++)
        {
            if (string.Equals(choices[i].Value, raw, StringComparison.OrdinalIgnoreCase))
                return i;
            if (float.TryParse(choices[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float cv)
                && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float rv)
                && MathF.Abs(cv - rv) <= 1e-4f)
                return i;
        }
        return -1;
    }

    private static string? FormatCapturedKey(InputEventKey key)
    {
        string? rawMain = BindInput.EventKey(key);
        if (string.IsNullOrWhiteSpace(rawMain))
            return null;

        string main = EditorKeyPresets.NormalizeKey(rawMain);
        if (main.Length == 0)
            return null;

        string combo = string.Empty;
        if (key.CtrlPressed) combo += "ctrl+";
        if (key.AltPressed) combo += "alt+";
        if (key.ShiftPressed) combo += "shift+";
        combo += main;
        return EditorKeyPresets.NormalizeKey(combo);
    }

    private static string FormatKeyComboDisplay(string normalizedKey)
    {
        IReadOnlyList<EditorInputGlyph> glyphs = EditorGlyphParser.Parse(normalizedKey);
        if (glyphs.Count == 0)
            return EditorGlyphParser.FormatKeyLabel(normalizedKey);

        string s = string.Empty;
        for (int i = 0; i < glyphs.Count; i++)
            s += glyphs[i].Label;
        return s;
    }

    private Label MakeSectionHeader(string text)
    {
        var lbl = new Label { Text = text.ToUpperInvariant(), MouseFilter = MouseFilterEnum.Ignore };
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, _hudScale));
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return lbl;
    }

    private Label MakeSubgroupLabel(string text)
    {
        var lbl = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, _hudScale));
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return lbl;
    }

    private Label MakeSidebarGroupLabel(string text)
    {
        var lbl = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(10, _hudScale));
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return lbl;
    }

    private Label MakeColumnHeader(string text)
    {
        var lbl = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(10, _hudScale));
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return lbl;
    }

    private static StyleBoxFlat MakeSubtleSideBox(float scale)
    {
        int pad = EditorHudStyle.Px(14, scale);
        return new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            ContentMarginLeft = pad,
            ContentMarginRight = pad,
            ContentMarginTop = pad,
            ContentMarginBottom = pad,
        };
    }

    private static StyleBoxFlat MakeRowCardBox(bool hovered, float scale)
    {
        // Mockup 11 .opt rows: flat borderless rows separated by subtle 1px bottom hairlines.
        int padH = EditorHudStyle.Px(6, scale);
        int padV = EditorHudStyle.Px(7, scale);
        return new StyleBoxFlat
        {
            BgColor = hovered ? new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.05f) : Colors.Transparent,
            BorderColor = EditorHudPalette.RowDivider,
            BorderWidthBottom = 1,
            BorderWidthTop = 0,
            BorderWidthLeft = 0,
            BorderWidthRight = 0,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            AntiAliasing = false,
        };
    }

    private static StyleBoxFlat MakePresetCardBox(bool active, float scale)
    {
        int padH = EditorHudStyle.Px(11, scale);
        int padV = EditorHudStyle.Px(10, scale);
        var sb = new StyleBoxFlat
        {
            BgColor = active ? EditorHudPalette.AccentSoft : new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.05f),
            BorderColor = active ? EditorHudPalette.Accent : EditorHudPalette.Border,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(active ? 2 : 1);
        sb.SetCornerRadiusAll(EditorHudStyle.Px(4, scale));
        return sb;
    }

    // ---- Internal helper records ----

    private readonly record struct CvarControlBinding(EditorCvarSpec Spec, Action Refresh);

    private readonly record struct KeyCellBinding(EditorWorkspace Workspace, string Command, Button Button);

    private sealed class NavPageRow
    {
        private readonly EditorSettingsPage _page;
        private readonly Button _button;
        private readonly HBoxContainer _row;
        private readonly EditorIconRect _icon;
        private readonly Label _label;
        private readonly Label _badge;
        private bool _active;
        private int _matchCount = -1;
        private float _scale;

        public NavPageRow(EditorSettingsPage page, Action onSelected, float scale)
        {
            _page = page;
            _scale = scale;

            _button = new Button
            {
                Text = string.Empty,
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = CursorShape.PointingHand,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
            };
            _button.Pressed += onSelected;

            var margin = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
            margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            margin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, 8);
            margin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, 8);
            margin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, 4);
            margin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, 4);
            _button.AddChild(margin);

            _row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 7);
            margin.AddChild(_row);

            _icon = new EditorIconRect(EditorSettingsPageInfo.Icon(page), 13f, EditorHudPalette.DimText);
            _row.AddChild(_icon);

            _label = new Label
            {
                Text = EditorSettingsPageInfo.Label(page),
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _row.AddChild(_label);

            _badge = new Label
            {
                Visible = false,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _row.AddChild(_badge);

            ApplyScale(scale);
        }

        public Control Root => _button;

        public void SetState(bool active, int matchCount)
        {
            _active = active;
            _matchCount = matchCount;
            ApplyVisuals();
        }

        public void ApplyScale(float scale)
        {
            _scale = scale;
            _button.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(31, scale));
            _icon.IconSize = EditorHudStyle.Px(14, scale);
            _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, scale));
            _badge.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, scale));
            ApplyVisuals();
        }

        private void ApplyVisuals()
        {
            // Mockup 11 .nav > div: borderless flat row, active row uses deep blue #17427a + #4aa8ff outline.
            EditorButtonVisualState normal = _active ? EditorButtonVisualState.NavActive : EditorButtonVisualState.Flat;
            EditorButtonVisualState hover = _active ? EditorButtonVisualState.NavActiveHover : EditorButtonVisualState.FlatHover;
            _button.AddThemeStyleboxOverride(EditorHudStyle.PropNormal, EditorHudStyle.MakeButtonBox(normal, _scale, 0f, 0f));
            _button.AddThemeStyleboxOverride(EditorHudStyle.PropHover, EditorHudStyle.MakeButtonBox(hover, _scale, 0f, 0f));
            _button.AddThemeStyleboxOverride(EditorHudStyle.PropPressed, EditorHudStyle.MakeButtonBox(EditorButtonVisualState.NavActive, _scale, 0f, 0f));

            bool zeroSearchMatch = _matchCount == 0;
            _icon.IconColor = _active
                ? EditorHudPalette.Bright
                : (zeroSearchMatch ? EditorHudPalette.FaintText : EditorHudPalette.DimText);
            _label.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                _active ? EditorHudPalette.Bright : (zeroSearchMatch ? EditorHudPalette.FaintText : EditorHudPalette.DimText));

            if (_matchCount >= 0)
            {
                _badge.Visible = true;
                _badge.Text = _matchCount.ToString(CultureInfo.InvariantCulture);
                _badge.AddThemeColorOverride(
                    EditorHudStyle.PropFontColor,
                    _matchCount > 0 ? EditorHudPalette.Info : EditorHudPalette.FaintText);
            }
            else
            {
                _badge.Visible = false;
            }
        }
    }
}
