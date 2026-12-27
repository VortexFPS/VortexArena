using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Top-level Radiant workspace host mounted in <see cref="EditorHudShell"/> when
/// <see cref="EditorHudShell.ActiveWorkspace"/> is <see cref="EditorWorkspace.Radiant"/>
/// (overhaul plan §7, mockup 4, backlog R1–R3).
///
/// Hosts <see cref="Layout"/> (resizable Camera + Top/Front/Side panes) alongside explicit dock slots
/// (<see cref="SetTopChrome"/>, <see cref="SetLeftDock"/>, <see cref="SetRightDock"/>,
/// <see cref="SetStatusStrip"/>) so Phase 2 Wave 4 panels (R4–R7) mount cleanly without structural churn.
///
/// Zero <c>_Process</c> nodes: synchronized incrementally from <see cref="EditorHudShell.SyncRadiant"/>.
/// </summary>
public sealed partial class EditorRadiantWorkspace : Control
{
    public const float BaseStatusStripHeight = 24f;

    private readonly VBoxContainer _outer;
    private readonly Control _topChromeSlot;
    private readonly HBoxContainer _middleRow;
    private readonly Control _leftDockSlot;
    private readonly Control _rightDockSlot;
    private readonly Control _statusStripSlot;

    // Built-in default self-explaining status strip (R3/R7 fallback until/unless replaced via SetStatusStrip).
    private readonly PanelContainer _defaultStatusPanel;
    private readonly HBoxContainer _defaultStatusRow;
    private readonly Panel _statusToneDot;
    private readonly Label _statusTextLabel;
    private readonly Label _statusShortcutLabel;

    private Control? _customTopChrome;
    private Control? _customLeftDock;
    private Control? _customRightDock;
    private Control? _customStatusStrip;

    private Func<EditorController?>? _controllerProvider;
    private Func<IVmapOp, bool>? _commitOpSink;

    private float _hudScale = 1f;
    private bool _centeredOnce;
    private VmapDocument? _lastDoc;
    private int _lastGeomVersion = -1;
    private int _lastVisVersion = -1;
    private int _lastSelHash;
    private string? _lastLayoutCvar;
    private bool _lastRmbFlying;
    private RadiantCanvasViewState _lastViewState;
    private bool _hasViewState;

    public EditorRadiantWorkspace()
    {
        Name = "EditorRadiantWorkspace";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 1f;
        OffsetLeft = 0f;
        OffsetRight = 0f;

        Interaction = new EditorRadiantInteraction();
        RenderCache = new RadiantDocumentRenderCache();
        Layout = new EditorRadiantLayout(Interaction, RenderCache);
        Layout.PresetChanged += OnLayoutPresetChanged;

        for (int i = 0; i < Layout.OrthoPanes.Count; i++)
            Layout.OrthoPanes[i].StatusChanged += OnStatusChanged;

        _outer = new VBoxContainer
        {
            Name = "RadiantOuter",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _outer.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _outer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        AddChild(_outer);

        _topChromeSlot = new VBoxContainer
        {
            Name = "TopChromeSlot",
            Visible = false,
            MouseFilter = MouseFilterEnum.Stop,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _outer.AddChild(_topChromeSlot);

        _middleRow = new HBoxContainer
        {
            Name = "MiddleRow",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _middleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        _outer.AddChild(_middleRow);

        _leftDockSlot = new VBoxContainer
        {
            Name = "LeftDockSlot",
            Visible = false,
            MouseFilter = MouseFilterEnum.Stop,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _middleRow.AddChild(_leftDockSlot);

        _middleRow.AddChild(Layout);

        _rightDockSlot = new VBoxContainer
        {
            Name = "RightDockSlot",
            Visible = false,
            MouseFilter = MouseFilterEnum.Stop,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _middleRow.AddChild(_rightDockSlot);

        _statusStripSlot = new VBoxContainer
        {
            Name = "StatusStripSlot",
            MouseFilter = MouseFilterEnum.Stop,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _outer.AddChild(_statusStripSlot);

        _defaultStatusPanel = new PanelContainer
        {
            Name = "DefaultRadiantStatusStrip",
            MouseFilter = MouseFilterEnum.Stop,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _statusStripSlot.AddChild(_defaultStatusPanel);

        _defaultStatusRow = new HBoxContainer
        {
            Name = "StatusRow",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _defaultStatusPanel.AddChild(_defaultStatusRow);

        _statusToneDot = new Panel
        {
            Name = "StatusDot",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _defaultStatusRow.AddChild(_statusToneDot);

        _statusTextLabel = new Label
        {
            Name = "StatusMessage",
            Text = RadiantActionStatus.Idle.Message,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _defaultStatusRow.AddChild(_statusTextLabel);

        _statusShortcutLabel = new Label
        {
            Name = "StatusHint",
            Text = "Double-click pane header to maximize · RMB drag pans · Scroll zooms",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _defaultStatusRow.AddChild(_statusShortcutLabel);

        ApplyChrome();
        ApplyStatusDisplay(RadiantActionStatus.Idle);
        InitDockedPanels();
    }

    /// <summary>Shared Godot-free 2D NetRadiant interaction controller.</summary>
    public EditorRadiantInteraction Interaction { get; }

    /// <summary>Shared cached brush/patch/link geometry for the active document.</summary>
    public RadiantDocumentRenderCache RenderCache { get; }

    /// <summary>Resizable split layout hosting Camera + Top/Front/Side panes.</summary>
    public EditorRadiantLayout Layout { get; }

    /// <summary>Raised whenever <see cref="EditorRadiantInteraction.LastStatus"/> updates.</summary>
    public event Action<RadiantActionStatus>? StatusChanged;

    /// <summary>Provider returning the active <see cref="EditorController"/>.</summary>
    public Func<EditorController?>? ControllerProvider
    {
        get => _controllerProvider;
        set
        {
            _controllerProvider = value;
            for (int i = 0; i < Layout.OrthoPanes.Count; i++)
                Layout.OrthoPanes[i].ControllerProvider = value;
        }
    }

    /// <summary>Callback routing committed ops through <c>EditorController.CommitOp</c> + world refresh.</summary>
    public Func<IVmapOp, bool>? CommitOpSink
    {
        get => _commitOpSink;
        set
        {
            _commitOpSink = value;
            for (int i = 0; i < Layout.OrthoPanes.Count; i++)
                Layout.OrthoPanes[i].CommitOpSink = value;
            ForwardDockedCommitSink(value);
        }
    }

    // =========================================================================
    //  Dock & Chrome Slot API (plug-in points for Wave 4 R4–R7 panels)
    // =========================================================================

    /// <summary>Mount (or clear when null) the R4 menu bar &amp; toolbar chrome above the split panes.</summary>
    public void SetTopChrome(Control? control)
        => ReplaceSlotChild(_topChromeSlot, ref _customTopChrome, control, hideWhenEmpty: true);

    /// <summary>Mount (or clear when null) an optional left dock panel beside the split panes (e.g. R5 entity list).</summary>
    public void SetLeftDock(Control? control)
        => ReplaceSlotChild(_leftDockSlot, ref _customLeftDock, control, hideWhenEmpty: true);

    /// <summary>Mount (or clear when null) the R5/R6 right dock panel (entity / surface / texture browser).</summary>
    public void SetRightDock(Control? control)
        => ReplaceSlotChild(_rightDockSlot, ref _customRightDock, control, hideWhenEmpty: true);

    /// <summary>
    /// Mount a custom R7 status strip at the bottom of the workspace, or pass null to restore the
    /// built-in self-explaining Radiant status strip.
    /// </summary>
    public void SetStatusStrip(Control? control)
    {
        if (_customStatusStrip is not null && GodotObject.IsInstanceValid(_customStatusStrip))
        {
            if (_customStatusStrip.GetParent() == _statusStripSlot)
                _statusStripSlot.RemoveChild(_customStatusStrip);
        }

        _customStatusStrip = control;
        if (control is not null)
        {
            _defaultStatusPanel.Visible = false;
            if (control.GetParent() is Node prevParent)
                prevParent.RemoveChild(control);
            _statusStripSlot.AddChild(control);
        }
        else
        {
            _defaultStatusPanel.Visible = true;
        }
    }

    // =========================================================================
    //  Scale, Interactivity & Hit-Testing
    // =========================================================================

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        ApplyChrome();
        Layout.ApplyHudScale(_hudScale);
        ApplyDockedPanelsScale(_hudScale);
    }

    public void RefreshChrome()
    {
        ApplyChrome();
        Layout.QueueRedrawAll();
        RefreshDockedPanelsChrome();
    }

    public void SetInteractive(bool interactive)
    {
        Layout.SetInteractive(interactive);
        MouseFilterEnum filter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        _topChromeSlot.MouseFilter = filter;
        _leftDockSlot.MouseFilter = filter;
        _rightDockSlot.MouseFilter = filter;
        _statusStripSlot.MouseFilter = filter;
        _defaultStatusPanel.MouseFilter = filter;
    }

    /// <summary>
    /// True when <paramref name="globalPoint"/> hits an interactive part of the Radiant workspace (an
    /// ortho pane, camera header bar, dock panel, top chrome, or status strip), and FALSE inside the
    /// transparent 3D camera viewport cutout so holding RMB there starts temporary 3D fly/look.
    /// </summary>
    public bool IsPointOverInteractiveChrome(Vector2 globalPoint)
    {
        if (!IsVisibleInTree())
            return false;

        if (_topChromeSlot.Visible && _topChromeSlot.GetGlobalRect().HasPoint(globalPoint))
            return true;
        if (_leftDockSlot.Visible && _leftDockSlot.GetGlobalRect().HasPoint(globalPoint))
            return true;
        if (_rightDockSlot.Visible && _rightDockSlot.GetGlobalRect().HasPoint(globalPoint))
            return true;
        if (_statusStripSlot.Visible && _statusStripSlot.GetGlobalRect().HasPoint(globalPoint))
            return true;

        if (Layout.IsPointInCameraInterior(globalPoint))
            return false;

        return Layout.IsPointOverOpaquePane(globalPoint);
    }

    // =========================================================================
    //  Keyboard handling for 2D clip commit & drag cancel
    // =========================================================================

    /// <summary>
    /// Handle Radiant flat-view keyboard actions while the Radiant workspace is active:
    /// <c>Enter</c> / <c>Ctrl+Enter</c> / <c>Shift+Enter</c> commit pending 2D clip points;
    /// <c>Escape</c> cancels an active 2D drag or clears pending 2D clip points.
    /// </summary>
    public bool HandleKey(InputEventKey key, EditorController? controller)
    {
        if (!Visible || controller is not { Session: { } session } || !key.Pressed || key.Echo)
            return false;

        if (key.Keycode is Key.Enter or Key.KpEnter && Interaction.HasPendingClip)
        {
            ClipKeep keep = key.ShiftPressed
                ? ClipKeep.Both
                : key.CtrlPressed
                    ? ClipKeep.Front
                    : ClipKeep.Back;

            RadiantInteractionResult res = Interaction.CommitClip(session, keep, CommitOpSink);
            if (res.SelectionChanged)
                controller.NotifySelectionChangedExternal();
            OnStatusChanged(res.Status);
            Layout.QueueRedrawAll();
            return true;
        }

        if (key.Keycode == Key.Escape)
        {
            if (Interaction.DragMode != RadiantDragMode.None)
            {
                RadiantActionStatus cancelled = Interaction.CancelDrag();
                OnStatusChanged(cancelled);
                Layout.QueueRedrawAll();
                return true;
            }

            if (Interaction.ClipPoints.Count > 0)
            {
                Interaction.ClearClipPoints();
                OnStatusChanged(Interaction.LastStatus);
                Layout.QueueRedrawAll();
                return true;
            }
        }

        return false;
    }

    /// <summary>Frame every orthographic pane on the current selection (if any).</summary>
    public bool FrameSelection(EditorController? controller)
    {
        if (controller is null || !controller.TryGetSelectionBounds(out NVec3 mins, out NVec3 maxs))
            return false;
        Layout.FrameBounds(mins, maxs);
        return true;
    }

    // =========================================================================
    //  Change-gated per-frame sync (driven by EditorHudShell.SyncRadiant)
    // =========================================================================

    /// <summary>Cancel any active drag and release in-flight Radiant capture/worker state immediately.</summary>
    public void CancelPendingWork()
    {
        if (Interaction.DragMode != RadiantDragMode.None)
            Interaction.CancelDrag();
        RenderCache.CancelPending();
    }

    public void Sync(
        bool visible,
        EditorController? controller,
        CvarService? cvars,
        bool rmbFlying,
        bool hasCamera,
        NVec3 cameraPosQuake,
        NVec3 cameraForwardQuake,
        NVec3 cameraRightQuake,
        NVec3 cameraUpQuake,
        float cameraFovDeg)
    {
        if (!visible)
        {
            if (Visible)
                Visible = false;
            // Always release any in-flight partial capture chunks or background worker when Radiant is hidden,
            // even if EditorHudShell already toggled Visible directly before Sync ran.
            CancelPendingWork();
            return;
        }

        if (!Visible)
        {
            Visible = true;
            if (!_centeredOnce && hasCamera)
            {
                _centeredOnce = true;
                Layout.CenterAllOn(cameraPosQuake);
            }
        }

        // 1) Sync layout preset & interaction cvars
        if (cvars is not null)
        {
            string rawLayout = cvars.GetString(EditorCvarRegistry.CvarRadiantLayout);
            if (!string.Equals(rawLayout, _lastLayoutCvar, StringComparison.OrdinalIgnoreCase))
            {
                _lastLayoutCvar = rawLayout;
                Layout.SetPreset(RadiantLayoutPresetInfo.ParseOrDefault(rawLayout));
            }

            Interaction.ClassicShiftClick = CvarFloat(cvars, EditorCvarRegistry.CvarRadiantClassicClick, 0f) != 0f;
            Interaction.GridSnapEnabled = CvarFloat(cvars, EditorGrid.CvarSnapEnabled, 1f) != 0f;
            Interaction.SnapGridSize = MathF.Max(1f, CvarFloat(cvars, EditorGrid.CvarSnapSize, 16f));
            Interaction.GroupSelectEnabled = CvarFloat(cvars, EditorController.CvarGroupSelect, 1f) != 0f;
            Interaction.UnitMode = EditorDragReadoutModel.ParseUnitMode(cvars.GetString(EditorHudShell.CvarUnits));
        }

        if (controller is not null)
        {
            Interaction.ActiveTool = controller.Tool;
            Interaction.ActiveMode = controller.Mode;
            Interaction.TextureLock = controller.TextureLock;
            Interaction.ClipKeep = controller.ClipKeep;
            if (!string.IsNullOrWhiteSpace(controller.PickedMaterial))
                Interaction.ActiveMaterial = controller.PickedMaterial;
        }

        // 2) Refresh shared 3D geometry & link cache only when document or GeometryVersion changes
        VmapDocument? doc = controller?.Document;
        int geomVer = controller?.GeometryVersion ?? -1;
        int visVer = controller?.Visibility.Version ?? -1;
        bool cacheUpdated = RenderCache.EnsureFresh(doc, geomVer, controller?.Visibility);

        if (!ReferenceEquals(doc, _lastDoc) && doc is not null && hasCamera)
        {
            _centeredOnce = true;
            Layout.CenterAllOn(cameraPosQuake);
        }

        int selHash = ComputeSelectionHash(controller?.Session?.Selection);
        bool docOrSelChanged = cacheUpdated
            || !ReferenceEquals(doc, _lastDoc)
            || geomVer != _lastGeomVersion
            || visVer != _lastVisVersion
            || selHash != _lastSelHash;

        _lastDoc = doc;
        _lastGeomVersion = geomVer;
        _lastVisVersion = visVer;
        _lastSelHash = selHash;

        // 3) Build compact view state snapshot and redraw only on actual change
        bool colorblind = cvars is not null && CvarFloat(cvars, EditorHudShell.CvarColorblindAxes, 0f) != 0f;
        var nextViewState = new RadiantCanvasViewState
        {
            VisualGridSize = cvars is not null ? MathF.Max(1f, CvarFloat(cvars, EditorGrid.CvarSize, 64f)) : 64f,
            GridMajorInterval = cvars is not null ? Math.Clamp((int)MathF.Round(CvarFloat(cvars, EditorGrid.CvarMajorEvery, 8f)), 2, 32) : 8,
            WireAlpha = cvars is not null ? Math.Clamp(CvarFloat(cvars, EditorOrthoView.CvarWireAlpha, 0.72f), 0.15f, 1f) : 0.72f,
            UnitMode = Interaction.UnitMode,
            SizeLabelMode = cvars is not null
                ? EditorDragReadoutModel.ParseSizeLabelMode(cvars.GetString(EditorHudShell.CvarSizeLabels))
                : EditorSizeLabelMode.Always,
            ShowEntityLinks = cvars is null || CvarFloat(cvars, EditorController.CvarEntityLinks, 1f) != 0f,
            ShowJumpPadArcs = cvars is null || CvarFloat(cvars, EditorController.CvarJumpPadArcs, 1f) != 0f,
            ColorblindAxes = colorblind,
            ShowPlainEntityLabels = cvars is null || !string.Equals(cvars.GetString(EditorCvarRegistry.CvarEntityLabels), "technical", StringComparison.OrdinalIgnoreCase),
            HasCamera = hasCamera,
            CameraPosQuake = Quantize(cameraPosQuake, 0.25f),
            CameraForwardQuake = Quantize(cameraForwardQuake, 0.002f),
            CameraRightQuake = Quantize(cameraRightQuake, 0.002f),
            CameraUpQuake = Quantize(cameraUpQuake, 0.002f),
            CameraFovDeg = MathF.Round(cameraFovDeg, 1),
        };

        if (docOrSelChanged || !_hasViewState || !nextViewState.Equals(_lastViewState) || rmbFlying != _lastRmbFlying)
        {
            _hasViewState = true;
            _lastViewState = nextViewState;
            _lastRmbFlying = rmbFlying;
            Layout.ApplyViewState(in nextViewState, rmbFlying);
        }

        SyncDockedPanels(controller, cvars);
    }

    private void OnLayoutPresetChanged(RadiantLayoutPreset preset)
    {
        string token = RadiantLayoutPresetInfo.Token(preset);
        _lastLayoutCvar = token;
        Menu.MenuState.Cvars?.Set(EditorCvarRegistry.CvarRadiantLayout, token);
        OnStatusChanged(new RadiantActionStatus(
            $"Radiant layout: {RadiantLayoutPresetInfo.Label(preset)}",
            EditorStatusTone.Info));
    }

    private void OnStatusChanged(RadiantActionStatus status)
    {
        ApplyStatusDisplay(status);
        if (status.IsRefusal)
            _radiantStatusBar?.SetRefusal(status.Message);
        else
            _radiantStatusBar?.ClearRefusal();
        StatusChanged?.Invoke(status);
    }

    private void ApplyStatusDisplay(RadiantActionStatus status)
    {
        _statusTextLabel.Text = string.IsNullOrWhiteSpace(status.Message)
            ? RadiantActionStatus.Idle.Message
            : status.Message;

        Color toneColor = EditorHudPalette.ForTone(EditorHudPalette.FromStatusTone(status.Tone));
        Color textColor = status.IsRefusal ? EditorHudPalette.Bad : EditorHudPalette.Bright;
        _statusTextLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, textColor);

        var dotBox = new StyleBoxFlat { BgColor = toneColor, AntiAliasing = true };
        dotBox.SetCornerRadiusAll(EditorHudStyle.Px(4, _hudScale));
        _statusToneDot.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, dotBox);
    }

    private void ApplyChrome()
    {
        OffsetTop = EditorHudStyle.Px(EditorTopBar.BaseHeight, _hudScale);
        OffsetBottom = -EditorHudStyle.Px(EditorStatusBar.BaseHeight, _hudScale);

        int stripHeight = EditorHudStyle.Px(BaseStatusStripHeight, _hudScale);
        _defaultStatusPanel.CustomMinimumSize = new Vector2(0f, stripHeight);

        var stripBox = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.SurfaceHeader,
            BorderColor = EditorHudPalette.Border,
            BorderWidthTop = 1,
            ContentMarginLeft = EditorHudStyle.Px(8, _hudScale),
            ContentMarginRight = EditorHudStyle.Px(8, _hudScale),
            ContentMarginTop = EditorHudStyle.Px(2, _hudScale),
            ContentMarginBottom = EditorHudStyle.Px(2, _hudScale),
        };
        _defaultStatusPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, stripBox);
        _defaultStatusRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, _hudScale));

        int dotPx = EditorHudStyle.Px(7, _hudScale);
        _statusToneDot.CustomMinimumSize = new Vector2(dotPx, dotPx);

        int fontSize = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        _statusTextLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontSize);
        _statusShortcutLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11f, _hudScale));
        _statusShortcutLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
    }

    private static void ReplaceSlotChild(Control slot, ref Control? current, Control? next, bool hideWhenEmpty)
    {
        if (current is not null && GodotObject.IsInstanceValid(current) && current.GetParent() == slot)
            slot.RemoveChild(current);

        current = next;
        if (next is not null)
        {
            if (next.GetParent() is Node prevParent)
                prevParent.RemoveChild(next);
            slot.AddChild(next);
            slot.Visible = true;
        }
        else if (hideWhenEmpty)
        {
            slot.Visible = false;
        }
    }

    public override void _ExitTree()
    {
        RenderCache.Clear();
        RadiantDocumentRenderCache.ClearPools();
        EditorOrthoCanvas.ClearStaticSegmentPool();
    }

    private static float CvarFloat(CvarService cvars, string name, float fallback)
    {
        string raw = cvars.GetString(name);
        return string.IsNullOrWhiteSpace(raw) ? fallback : cvars.GetFloat(name);
    }

    private static NVec3 Quantize(NVec3 v, float step)
        => new(MathF.Round(v.X / step) * step, MathF.Round(v.Y / step) * step, MathF.Round(v.Z / step) * step);

    private static int ComputeSelectionHash(IReadOnlyList<VmapSelection>? selection)
    {
        if (selection is null || selection.Count == 0)
            return 0;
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
}
