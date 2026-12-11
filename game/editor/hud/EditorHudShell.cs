using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Config;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Root <see cref="CanvasLayer"/> host for the Control-based map editor HUD (backlog H1).
///
/// Sits on <see cref="DefaultLayer"/> (layer 7: above <c>FullHud</c> layer 4, <c>NetHud</c> layer 5, and
/// <c>ModLayer</c> layer 6; below <c>MenuLayer</c> layer 10, chat layer 90, loading layer 100, and the
/// developer console layer 128). Driven directly from <c>NetGame</c>'s existing editor-HUD sync loop via
/// <see cref="SyncState"/> — zero extra per-frame <c>_Process</c> overhead.
///
/// Owns <see cref="EditorCursorState"/> for Tab cursor mode + temporary RMB viewport look, manages all
/// registered <see cref="EditorHudPanel"/> instances (toggling their interactivity cleanly on cursor-mode
/// edges), and displays a minimal click-through cursor-mode indicator pill while the cursor is free.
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

    private readonly List<EditorHudPanel> _panels = new();

    private Control _root = null!;
    private CenterContainer _cursorBannerAnchor = null!;
    private PanelContainer _cursorBanner = null!;
    private HBoxContainer _cursorBannerRow = null!;
    private EditorIconRect _cursorBannerIcon = null!;
    private Label _cursorBannerTitle = null!;
    private EditorInputCombo _cursorBannerToggleCombo = null!;
    private Label _cursorBannerToggleLabel = null!;
    private EditorInputCombo _cursorBannerPeekCombo = null!;
    private Label _cursorBannerPeekLabel = null!;

    private bool _built;
    private bool _suppressCursorPill;
    private float _hudScale = 1f;

    public EditorHudShell()
    {
        Layer = DefaultLayer;
        Visible = false;
        Cursor.StateChanged += OnCursorStateChanged;
    }

    /// <summary>Pure cursor-mode state machine (Tab toggle/hold + temporary RMB look).</summary>
    public EditorCursorState Cursor { get; } = new();

    /// <summary>Full-rect Control root carrying the scaled editor <see cref="Theme"/>.</summary>
    public Control Root
    {
        get
        {
            EnsureBuilt();
            return _root;
        }
    }

    /// <summary>All registered <see cref="EditorHudPanel"/> instances hosted in this shell.</summary>
    public IReadOnlyList<EditorHudPanel> Panels => _panels;

    /// <summary>Vertical left-docked tool rail panel (backlog H3).</summary>
    public EditorToolRail? ToolRail { get; private set; }

    /// <summary>Horizontal contextual option bar panel docked below the top bar (backlog H3).</summary>
    public EditorOptionBar? OptionBar { get; private set; }

    /// <summary>Console command sink used by clickable HUD panels (e.g. <c>editor_tool</c>, <c>editor_mode</c>).</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Callback wired by the host to clear placed measurement points for <c>editor_measure clear</c>.</summary>
    public Action? ClearMeasureCallback { get; set; }

    /// <summary>Current clamped editor HUD scale (<see cref="CvarHudScale"/>).</summary>
    public float HudScale => _hudScale;

    /// <summary>True while the current match is running the map-editor gametype.</summary>
    public bool IsEditorSession { get; private set; }

    /// <summary>True while the local mapper is free-flying in EDIT (false in PLAYTEST).</summary>
    public bool IsEditing { get; private set; }

    /// <summary>True when cursor mode is freeing the mouse pointer right now.</summary>
    public bool PointerVisible => IsEditorSession && IsEditing && Cursor.PointerVisible;

    /// <summary>True while cursor mode (or a temporary RMB peek from cursor mode) is active.</summary>
    public bool IsCursorSessionActive => IsEditorSession && IsEditing && Cursor.IsCursorSessionActive;

    /// <summary>Raised whenever cursor visibility or temporary-look state transitions.</summary>
    public event Action? CursorStateChanged;

    /// <summary>Register persisted editor HUD cvars at boot.</summary>
    public static void RegisterDefaults(CvarService cvars)
    {
        ArgumentNullException.ThrowIfNull(cvars);
        cvars.Register(CvarCursorHold, "0", CvarFlags.Save);
        cvars.Register(CvarHudScale, "1", CvarFlags.Save);
        cvars.Register(CvarRailDesc, "1", CvarFlags.Save);
        cvars.Register(CvarWaypointLinks, "1", CvarFlags.Save);
    }

    /// <summary>Register the <c>editor_cursor [0|1|toggle]</c> console/bind command.</summary>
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
        Cursor.StateChanged -= OnCursorStateChanged;
        base._ExitTree();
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
        return false;
    }

    /// <summary>
    /// Feed live editor session state from <c>NetGame</c>'s existing per-frame update path.
    /// Automatically hides the shell and resets cursor mode whenever leaving EDIT (e.g. entering PLAYTEST).
    /// </summary>
    public void SyncState(
        bool isEditorSession,
        bool isEditing,
        float hudScale,
        bool holdToFree,
        bool modalOpen = false)
    {
        EnsureBuilt();

        Cursor.HoldToFree = holdToFree;

        float clampedScale = EditorHudStyle.ClampScale(hudScale);
        if (MathF.Abs(clampedScale - _hudScale) >= 0.005f)
        {
            _hudScale = clampedScale;
            _root.Theme = EditorHudStyle.GetTheme(_hudScale);
            StyleCursorBanner();
            for (int i = 0; i < _panels.Count; i++)
            {
                if (GodotObject.IsInstanceValid(_panels[i]))
                    _panels[i].ApplyHudScale(_hudScale);
            }
        }

        bool wasActive = IsEditorSession && IsEditing;
        bool active = isEditorSession && isEditing;
        bool bannerSuppressedChanged = _suppressCursorPill != modalOpen;

        IsEditorSession = isEditorSession;
        IsEditing = isEditing;
        _suppressCursorPill = modalOpen;

        if (!active)
        {
            if (wasActive || Cursor.IsCursorSessionActive)
                Cursor.Reset();
            if (Visible)
                Visible = false;
            UpdateCursorBanner();
            return;
        }

        if (!Visible)
            Visible = true;

        if (!wasActive || bannerSuppressedChanged)
        {
            RefreshPanelInteractivity();
            UpdateCursorBanner();
        }
    }

    /// <summary>
    /// Incrementally feed active tool, mode, and contextual tool settings into the H3 Tool Rail and Option Bar.
    /// Zero work on steady frames when <paramref name="state"/> is unchanged.
    /// </summary>
    public void SyncToolState(in EditorToolHudSnapshot state)
    {
        EnsureBuilt();
        ToolRail?.Sync(state.ActiveTool, state.ShowRailDescription);
        OptionBar?.Sync(in state);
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

        _cursorBannerAnchor.Visible = PointerVisible && !_suppressCursorPill;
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

        BuildCursorBanner();
        BuildToolPanels();
    }

    private void BuildToolPanels()
    {
        OptionBar = new EditorOptionBar(DispatchCommand) { Name = "EditorOptionBar" };
        AddPanel(OptionBar);

        ToolRail = new EditorToolRail(DispatchCommand) { Name = "EditorToolRail" };
        AddPanel(ToolRail);
        AddPanel(ToolRail.DescriptionPanel);
    }

    private void DispatchCommand(string command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            CommandSink?.Invoke(command);
    }

    private void BuildCursorBanner()
    {
        // Bottom-center indicator pill, raised above where H2's bottom status bar will dock.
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

        int bottomOffset = EditorHudStyle.Px(46, _hudScale);
        _cursorBannerAnchor.OffsetTop = -bottomOffset;
        _cursorBannerAnchor.OffsetBottom = -bottomOffset;
        _cursorBannerAnchor.OffsetLeft = 0f;
        _cursorBannerAnchor.OffsetRight = 0f;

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

    private static VSeparator MakeBannerDivider() => new()
    {
        MouseFilter = Control.MouseFilterEnum.Ignore,
        CustomMinimumSize = new Vector2(1f, 12f),
        SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
    };
}
