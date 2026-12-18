using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Transparent cutout frame hosting the live 3D scene viewport inside <see cref="EditorRadiantLayout"/>
/// (backlog R1). Draws only its opaque title bar and a crisp 1px outer frame so the main 3D renderer
/// shines cleanly through with zero extra 3D render passes.
/// </summary>
public sealed partial class RadiantCameraPaneFrame : Control
{
    public const float BaseHeaderHeight = EditorOrthoCanvas.BaseHeaderHeight;

    private readonly HeaderBar _header;
    private float _hudScale = 1f;
    private bool _isMaximized;
    private bool _rmbFlying;
    private RadiantLayoutPreset _preset = RadiantLayoutPreset.Quad2x2;

    public RadiantCameraPaneFrame()
    {
        Name = "RadiantCameraPane";
        ClipContents = true;
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(180f, 120f);

        _header = new HeaderBar(this)
        {
            Name = "CameraPaneHeader",
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            OffsetLeft = 0f,
            OffsetRight = 0f,
            OffsetTop = 0f,
            OffsetBottom = BaseHeaderHeight,
            MouseFilter = MouseFilterEnum.Stop,
        };
        AddChild(_header);

        Resized += QueueRedraw;
    }

    public float HeaderHeightPx => BaseHeaderHeight * _hudScale;

    /// <summary>Raised when the user double-clicks the header or clicks the Max/Restore chip.</summary>
    public event Action<RadiantPaneId>? MaximizeToggleRequested;

    /// <summary>Raised when the user clicks the layout preset chip in the camera header.</summary>
    public event Action? CyclePresetRequested;

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        _header.OffsetBottom = HeaderHeightPx;
        _header.QueueRedraw();
        QueueRedraw();
    }

    public void SetState(RadiantLayoutPreset preset, bool isMaximized, bool rmbFlying)
    {
        if (_preset == preset && _isMaximized == isMaximized && _rmbFlying == rmbFlying)
            return;
        _preset = preset;
        _isMaximized = isMaximized;
        _rmbFlying = rmbFlying;
        _header.QueueRedraw();
        QueueRedraw();
    }

    public void SetInteractive(bool interactive)
        => _header.MouseFilter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;

    /// <summary>
    /// True when <paramref name="globalPoint"/> falls inside the transparent 3D viewport cutout below
    /// the camera pane's header bar — where holding RMB activates temporary 3D mouse-look and WASD fly.
    /// </summary>
    public bool IsPointInCameraInterior(Vector2 globalPoint)
    {
        if (!IsVisibleInTree())
            return false;
        Rect2 r = GetGlobalRect();
        if (!r.HasPoint(globalPoint))
            return false;
        return globalPoint.Y >= r.Position.Y + HeaderHeightPx;
    }

    public bool IsPointInHeader(Vector2 globalPoint)
    {
        if (!IsVisibleInTree())
            return false;
        Rect2 r = GetGlobalRect();
        return r.HasPoint(globalPoint) && globalPoint.Y < r.Position.Y + HeaderHeightPx;
    }

    public override void _Draw()
    {
        if (Size.X < 4f || Size.Y < 4f)
            return;

        Color border = _rmbFlying ? EditorHudPalette.Accent : EditorHudPalette.BorderBright;
        DrawRect(new Rect2(0.5f, 0.5f, Size.X - 1f, Size.Y - 1f), border, filled: false, width: _rmbFlying ? 2f : 1f);
    }

    private sealed partial class HeaderBar : Control
    {
        private readonly RadiantCameraPaneFrame _owner;
        private bool _hovered;
        private Vector2 _mousePos;
        private Rect2 _presetChipRect;
        private Rect2 _maxChipRect;

        public HeaderBar(RadiantCameraPaneFrame owner)
        {
            _owner = owner;
            MouseEntered += () => { _hovered = true; QueueRedraw(); };
            MouseExited += () => { _hovered = false; MouseDefaultCursorShape = CursorShape.Arrow; QueueRedraw(); };
            Resized += QueueRedraw;
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (@event is InputEventMouseMotion mm)
            {
                _mousePos = mm.Position;
                MouseDefaultCursorShape = _presetChipRect.HasPoint(mm.Position) || _maxChipRect.HasPoint(mm.Position)
                    ? CursorShape.PointingHand
                    : CursorShape.Arrow;
                QueueRedraw();
                return;
            }

            if (@event is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed)
            {
                if (_presetChipRect.HasPoint(mb.Position))
                {
                    _owner.CyclePresetRequested?.Invoke();
                    AcceptEvent();
                    return;
                }
                if (_maxChipRect.HasPoint(mb.Position) || mb.DoubleClick)
                {
                    _owner.MaximizeToggleRequested?.Invoke(RadiantPaneId.Camera);
                    AcceptEvent();
                    return;
                }
                AcceptEvent();
            }
        }

        public override void _Draw()
        {
            float s = _owner._hudScale;
            float h = Size.Y;
            Font? bodyFont = EditorHudStyle.BodyFont;
            Font? boldFont = EditorHudStyle.BoldFont ?? bodyFont;

            Color bg = _owner._rmbFlying
                ? EditorHudPalette.SurfaceHeader.Lerp(EditorHudPalette.Accent, 0.22f)
                : (_hovered || _owner._isMaximized ? EditorHudPalette.SurfaceHeader.Lightened(0.06f) : EditorHudPalette.SurfaceHeader);
            DrawRect(new Rect2(Vector2.Zero, Size), bg, filled: true);
            DrawLine(new Vector2(0f, h - 0.5f), new Vector2(Size.X, h - 0.5f), EditorHudPalette.Border, 1f);

            int titlePx = EditorHudStyle.Px(11f, s);
            int metaPx = EditorHudStyle.Px(10f, s);
            float baseline = h * 0.5f + titlePx * 0.34f;
            float x = 8f * s;

            if (boldFont is not null)
            {
                const string title = "Camera (3D)";
                DrawString(boldFont, new Vector2(x, baseline), title, HorizontalAlignment.Left, -1f, titlePx, EditorHudPalette.Bright);
                x += boldFont.GetStringSize(title, HorizontalAlignment.Left, -1f, titlePx).X + 10f * s;
            }

            if (bodyFont is not null)
            {
                float rightX = Size.X - 6f * s;

                // [Max] / [Restore] chip (measure right chips first so left text never collides with them)
                string maxLabel = _owner._isMaximized ? "Restore" : "Max";
                Vector2 ms = bodyFont.GetStringSize(maxLabel, HorizontalAlignment.Left, -1f, metaPx);
                float mw = ms.X + 10f * s;
                float ch = h - 6f * s;
                _maxChipRect = new Rect2(rightX - mw, 3f * s, mw, ch);
                bool maxHot = _hovered && _maxChipRect.HasPoint(_mousePos);
                DrawRect(_maxChipRect, maxHot || _owner._isMaximized ? EditorHudPalette.AccentSoft : EditorHudPalette.ButtonBg, filled: true);
                DrawRect(_maxChipRect, maxHot || _owner._isMaximized ? EditorHudPalette.AccentBorder : EditorHudPalette.Border, filled: false, width: 1f);
                DrawString(bodyFont, new Vector2(_maxChipRect.Position.X + 5f * s, baseline), maxLabel, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.Text);
                rightX = _maxChipRect.Position.X - 6f * s;

                // Layout preset quick-cycle chip
                string presetLabel = RadiantLayoutPresetInfo.Label(_owner._preset);
                Vector2 ps = bodyFont.GetStringSize(presetLabel, HorizontalAlignment.Left, -1f, metaPx);
                float pw = ps.X + 10f * s;
                _presetChipRect = new Rect2(rightX - pw, 3f * s, pw, ch);
                bool presetHot = _hovered && _presetChipRect.HasPoint(_mousePos);
                DrawRect(_presetChipRect, presetHot ? EditorHudPalette.AccentSoft : EditorHudPalette.ButtonBg, filled: true);
                DrawRect(_presetChipRect, presetHot ? EditorHudPalette.AccentBorder : EditorHudPalette.Border, filled: false, width: 1f);
                DrawString(bodyFont, new Vector2(_presetChipRect.Position.X + 5f * s, baseline), presetLabel, HorizontalAlignment.Left, -1f, metaPx, EditorHudPalette.Text);
                rightX = _presetChipRect.Position.X - 8f * s;

                string hint = _owner._rmbFlying ? "Flying (release RMB)" : "Hold RMB to look · WASD";
                Color hintCol = _owner._rmbFlying ? EditorHudPalette.Accent : EditorHudPalette.DimText;
                float avail = rightX - x;
                if (avail > 80f * s)
                    DrawString(bodyFont, new Vector2(x, baseline), hint, HorizontalAlignment.Left, avail, metaPx, hintCol);
            }
        }
    }
}

/// <summary>
/// Resizable multi-pane Radiant layout hosting the 3D <see cref="CameraPane"/> cutout plus up to three
/// flat <see cref="EditorOrthoCanvas"/> views (Top XY, Front XZ, Side YZ) via Godot
/// <see cref="HSplitContainer"/> and <see cref="VSplitContainer"/> dividers (backlog R1).
///
/// Supports <c>cl_editor_radiant_layout</c> (<c>quad</c>, <c>camera_focus</c>/<c>large_cam</c>,
/// <c>split</c>/<c>single_ortho</c>) and double-click header maximize/restore. Zero <c>_Process</c> nodes.
/// </summary>
public sealed partial class EditorRadiantLayout : Control
{
    private readonly HSplitContainer _mainHSplit;
    private readonly VSplitContainer _leftVSplit;
    private readonly VSplitContainer _rightVSplit;
    private readonly Control _maximizedHost;
    private readonly EditorOrthoCanvas[] _orthoPanes;

    private bool _needsInitialSplitOffsets = true;
    private float _hudScale = 1f;

    public EditorRadiantLayout(
        EditorRadiantInteraction interaction,
        RadiantDocumentRenderCache renderCache)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(renderCache);

        Name = "EditorRadiantLayout";
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;

        CameraPane = new RadiantCameraPaneFrame();
        TopPane = new EditorOrthoCanvas(RadiantPaneAxis.TopXY, interaction, renderCache);
        FrontPane = new EditorOrthoCanvas(RadiantPaneAxis.FrontXZ, interaction, renderCache);
        SidePane = new EditorOrthoCanvas(RadiantPaneAxis.SideYZ, interaction, renderCache);
        _orthoPanes = new[] { TopPane, FrontPane, SidePane };

        CameraPane.MaximizeToggleRequested += OnPaneMaximizeToggle;
        CameraPane.CyclePresetRequested += OnCyclePresetRequested;

        for (int i = 0; i < _orthoPanes.Length; i++)
        {
            _orthoPanes[i].MaximizeToggleRequested += OnPaneMaximizeToggle;
            _orthoPanes[i].CycleAxisRequested += OnCycleSingleOrthoAxis;
            _orthoPanes[i].AllPanesRedrawRequested = QueueRedrawAll;
        }

        _mainHSplit = new HSplitContainer
        {
            Name = "MainHSplit",
            MouseFilter = MouseFilterEnum.Pass,
            DraggerVisibility = SplitContainer.DraggerVisibilityEnum.Visible,
        };
        _mainHSplit.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_mainHSplit);

        _leftVSplit = new VSplitContainer
        {
            Name = "LeftVSplit",
            MouseFilter = MouseFilterEnum.Pass,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            DraggerVisibility = SplitContainer.DraggerVisibilityEnum.Visible,
        };

        _rightVSplit = new VSplitContainer
        {
            Name = "RightVSplit",
            MouseFilter = MouseFilterEnum.Pass,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            DraggerVisibility = SplitContainer.DraggerVisibilityEnum.Visible,
        };

        _maximizedHost = new Control
        {
            Name = "MaximizedPaneHost",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _maximizedHost.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_maximizedHost);

        Resized += OnLayoutResized;
        RebuildLayout();
    }

    public RadiantLayoutState LayoutState { get; } = new();
    public RadiantCameraPaneFrame CameraPane { get; }
    public EditorOrthoCanvas TopPane { get; }
    public EditorOrthoCanvas FrontPane { get; }
    public EditorOrthoCanvas SidePane { get; }
    public IReadOnlyList<EditorOrthoCanvas> OrthoPanes => _orthoPanes;

    /// <summary>Raised when the user requests cycling the layout preset from the camera header chip.</summary>
    public event Action<RadiantLayoutPreset>? PresetChanged;

    /// <summary>Raised when maximize/restore or axis cycling updates the pane layout.</summary>
    public event Action? LayoutChanged;

    public bool SetPreset(RadiantLayoutPreset preset)
    {
        if (!LayoutState.SetPreset(preset))
            return false;
        _needsInitialSplitOffsets = true;
        RebuildLayout();
        LayoutChanged?.Invoke();
        return true;
    }

    public bool ToggleMaximize(RadiantPaneId pane)
    {
        bool maximized = LayoutState.ToggleMaximize(pane);
        RebuildLayout();
        LayoutChanged?.Invoke();
        return maximized;
    }

    public void RestoreLayout()
    {
        if (!LayoutState.IsMaximized)
            return;
        LayoutState.Restore();
        RebuildLayout();
        LayoutChanged?.Invoke();
    }

    public RadiantPaneAxis CycleSingleOrthoAxis()
    {
        RadiantPaneAxis next = LayoutState.CycleSingleOrthoAxis();
        RebuildLayout();
        LayoutChanged?.Invoke();
        return next;
    }

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        CameraPane.ApplyHudScale(_hudScale);
        for (int i = 0; i < _orthoPanes.Length; i++)
            _orthoPanes[i].ApplyHudScale(_hudScale);
    }

    public void ApplyViewState(in RadiantCanvasViewState state, bool rmbFlying)
    {
        CameraPane.SetState(LayoutState.Preset, LayoutState.MaximizedPane == RadiantPaneId.Camera, rmbFlying);
        for (int i = 0; i < _orthoPanes.Length; i++)
            _orthoPanes[i].ApplyViewState(in state);
    }

    public void SetInteractive(bool interactive)
    {
        CameraPane.SetInteractive(interactive);
        for (int i = 0; i < _orthoPanes.Length; i++)
            _orthoPanes[i].SetInteractive(interactive);
    }

    public void QueueRedrawAll()
    {
        CameraPane.QueueRedraw();
        for (int i = 0; i < _orthoPanes.Length; i++)
            _orthoPanes[i].QueueRedraw();
    }

    /// <summary>Center and zoom every orthographic pane onto <paramref name="mins"/>..<paramref name="maxs"/>.</summary>
    public void FrameBounds(NVec3 mins, NVec3 maxs)
    {
        for (int i = 0; i < _orthoPanes.Length; i++)
        {
            EditorOrthoCanvas pane = _orthoPanes[i];
            Rect2D rect = pane.CanvasRect;
            if (!rect.IsValid)
                rect = new Rect2D(0f, 0f, 512f, 320f);
            pane.Viewport.FrameBounds(mins, maxs, rect);
            pane.QueueRedraw();
        }
    }

    /// <summary>Center every orthographic pane onto <paramref name="worldPos"/> without changing zoom.</summary>
    public void CenterAllOn(NVec3 worldPos)
    {
        for (int i = 0; i < _orthoPanes.Length; i++)
        {
            EditorOrthoCanvas pane = _orthoPanes[i];
            pane.Viewport.Center = RadiantPaneAxisInfo.Project2D(pane.Viewport.Axis, worldPos);
            pane.QueueRedraw();
        }
    }

    /// <summary>True when <paramref name="globalPoint"/> falls inside the live 3D camera pane cutout.</summary>
    public bool IsPointInCameraInterior(Vector2 globalPoint)
        => LayoutState.IsPaneVisible(RadiantPaneId.Camera) && CameraPane.IsPointInCameraInterior(globalPoint);

    /// <summary>True when <paramref name="globalPoint"/> hits an opaque ortho pane or camera header chrome.</summary>
    public bool IsPointOverOpaquePane(Vector2 globalPoint)
    {
        if (!IsVisibleInTree())
            return false;

        if (LayoutState.IsPaneVisible(RadiantPaneId.Camera) && CameraPane.IsPointInHeader(globalPoint))
            return true;

        for (int i = 0; i < _orthoPanes.Length; i++)
        {
            EditorOrthoCanvas pane = _orthoPanes[i];
            if (pane.IsVisibleInTree() && pane.GetGlobalRect().HasPoint(globalPoint))
                return true;
        }

        return false;
    }

    private void OnPaneMaximizeToggle(RadiantPaneId pane)
        => ToggleMaximize(pane);

    private void OnCycleSingleOrthoAxis()
        => CycleSingleOrthoAxis();

    private void OnCyclePresetRequested()
    {
        RadiantLayoutPreset next = LayoutState.Preset switch
        {
            RadiantLayoutPreset.Quad2x2 => RadiantLayoutPreset.LargeCamera,
            RadiantLayoutPreset.LargeCamera => RadiantLayoutPreset.SingleOrtho,
            _ => RadiantLayoutPreset.Quad2x2,
        };
        SetPreset(next);
        PresetChanged?.Invoke(next);
    }

    private void OnLayoutResized()
    {
        if (_needsInitialSplitOffsets && Size.X > 64f && Size.Y > 64f)
            ApplySplitOffsets();
    }

    private void RebuildLayout()
    {
        Detach(CameraPane);
        Detach(TopPane);
        Detach(FrontPane);
        Detach(SidePane);
        Detach(_leftVSplit);
        Detach(_rightVSplit);

        bool singleMode = LayoutState.Preset == RadiantLayoutPreset.SingleOrtho;

        if (LayoutState.MaximizedPane is { } maxPane)
        {
            _mainHSplit.Visible = false;
            _maximizedHost.Visible = true;

            Control target = ResolvePaneControl(maxPane);
            target.Visible = true;
            _maximizedHost.AddChild(target);
            target.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }
        else
        {
            _maximizedHost.Visible = false;
            _mainHSplit.Visible = true;

            CameraPane.Visible = true;
            switch (LayoutState.Preset)
            {
                case RadiantLayoutPreset.Quad2x2:
                    TopPane.Visible = true;
                    FrontPane.Visible = true;
                    SidePane.Visible = true;

                    _mainHSplit.AddChild(_leftVSplit);
                    _mainHSplit.AddChild(_rightVSplit);
                    _leftVSplit.AddChild(CameraPane);
                    _leftVSplit.AddChild(FrontPane);
                    _rightVSplit.AddChild(TopPane);
                    _rightVSplit.AddChild(SidePane);
                    break;

                case RadiantLayoutPreset.LargeCamera:
                    TopPane.Visible = true;
                    FrontPane.Visible = true;
                    SidePane.Visible = false;

                    _mainHSplit.AddChild(CameraPane);
                    _mainHSplit.AddChild(_rightVSplit);
                    _rightVSplit.AddChild(TopPane);
                    _rightVSplit.AddChild(FrontPane);
                    break;

                case RadiantLayoutPreset.SingleOrtho:
                    TopPane.Visible = LayoutState.SingleOrthoAxis == RadiantPaneAxis.TopXY;
                    FrontPane.Visible = LayoutState.SingleOrthoAxis == RadiantPaneAxis.FrontXZ;
                    SidePane.Visible = LayoutState.SingleOrthoAxis == RadiantPaneAxis.SideYZ;

                    Control activeOrtho = ResolvePaneControl(RadiantPaneAxisInfo.ToPaneId(LayoutState.SingleOrthoAxis));
                    _mainHSplit.AddChild(CameraPane);
                    _mainHSplit.AddChild(activeOrtho);
                    break;
            }

            if (Size.X > 64f && Size.Y > 64f)
                ApplySplitOffsets();
        }

        CameraPane.SetState(LayoutState.Preset, LayoutState.MaximizedPane == RadiantPaneId.Camera, rmbFlying: false);
        for (int i = 0; i < _orthoPanes.Length; i++)
        {
            EditorOrthoCanvas pane = _orthoPanes[i];
            pane.SetHeaderFlags(singleMode, LayoutState.MaximizedPane == pane.PaneId);
        }

        QueueRedrawAll();
    }

    private void ApplySplitOffsets()
    {
        _needsInitialSplitOffsets = false;
        // SplitContainer.SplitOffsets[0] is relative to the equal-split midpoint in Godot 4.6.
        float hBias = (LayoutState.HorizontalSplitRatio - 0.5f) * Size.X;
        _mainHSplit.SplitOffsets = new[] { (int)MathF.Round(hBias) };
        _leftVSplit.SplitOffsets = new[] { (int)MathF.Round((LayoutState.LeftVerticalSplitRatio - 0.5f) * Size.Y) };
        _rightVSplit.SplitOffsets = new[] { (int)MathF.Round((LayoutState.RightVerticalSplitRatio - 0.5f) * Size.Y) };
    }

    private Control ResolvePaneControl(RadiantPaneId pane) => pane switch
    {
        RadiantPaneId.Camera => CameraPane,
        RadiantPaneId.TopXY => TopPane,
        RadiantPaneId.FrontXZ => FrontPane,
        _ => SidePane,
    };

    private static void Detach(Control ctrl)
    {
        if (ctrl.GetParent() is Node parent)
            parent.RemoveChild(ctrl);
    }
}
