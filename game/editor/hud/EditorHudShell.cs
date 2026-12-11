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

    /// <summary>Cvar: contextual hint strip display mode (0 = Always, 1 = UntilLearned, 2 = Never; default 1).</summary>
    public const string CvarHintsMode = "cl_editor_hints_mode";

    /// <summary>Cvar: serialized per-hint usage counts for <see cref="EditorHintsDisplayMode.UntilLearned"/> persistence.</summary>
    public const string CvarHintsLearned = "cl_editor_hints_learned";

    private readonly List<EditorHudPanel> _panels = new();

    private Control _root = null!;
    private EditorCrosshairLabel _crosshairLabel = null!;
    private EditorHintStrip _hintStrip = null!;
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
    private bool _cursorBannerRaisedForHints;
    private float _hudScale = 1f;
    private string? _lastSyncedLearnedCvar;
    private bool _hasCrosshairCacheKey;
    private CrosshairCacheKey _lastCrosshairCacheKey;
    private bool _wasSnapInvertedWhileDragging;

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

    /// <summary>All registered <see cref="EditorHudPanel"/> instances hosted in this shell.</summary>
    public IReadOnlyList<EditorHudPanel> Panels => _panels;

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
        cvars.Register(CvarHintsMode, "1", CvarFlags.Save);
        cvars.Register(CvarHintsLearned, "", CvarFlags.Save);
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

        interp.RegisterCommand("editor_hints_reset", _ =>
        {
            EditorHudShell? shell = shellResolver();
            if (shell is not null)
                shell.ResetLearnedHints(Menu.MenuState.Cvars);
            else
                Menu.MenuState.Cvars?.Set(CvarHintsLearned, string.Empty);

            Log.Info("editor hints: learned progress reset");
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
            _crosshairLabel.ApplyHudScale(_hudScale);
            _hintStrip.ApplyHudScale(_hudScale);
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
            _crosshairLabel.Clear();
            _hintStrip.Clear();
            _hasCrosshairCacheKey = false;
            _wasSnapInvertedWhileDragging = false;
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

        if (!IsEditorSession || !IsEditing || controller is null || _suppressCursorPill)
        {
            _crosshairLabel.Clear();
            _hintStrip.Clear();
            _hasCrosshairCacheKey = false;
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

        bool raiseForHints = _hintStrip is not null && _hintStrip.Visible;
        if (raiseForHints != _cursorBannerRaisedForHints)
        {
            _cursorBannerRaisedForHints = raiseForHints;
            ApplyCursorBannerOffset();
        }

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

        _crosshairLabel = new EditorCrosshairLabel();
        _crosshairLabel.ApplyHudScale(_hudScale);
        _root.AddChild(_crosshairLabel);

        _hintStrip = new EditorHintStrip();
        _hintStrip.ApplyHudScale(_hudScale);
        _root.AddChild(_hintStrip);

        BuildCursorBanner();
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
        int basePx = _cursorBannerRaisedForHints ? 80 : 46;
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
